using System;
using System.Collections.Generic;
using System.IO;
using MergulhoVirtual.UI;
using NUnit.Framework;

/// <summary>
/// <see cref="UiServiceAdapters.DiagnosticsAdapter"/> — the only place the UI
/// layer's <see cref="IDiagnostics"/> is mapped onto the static
/// <see cref="Diag"/> facade. The adapter is a pass-through, so what is pinned
/// here is that each member reaches the RIGHT entry point (a real controller
/// sits behind the facade and its effects are read back), that the status
/// mirror copies every field, and that the subscription to the static
/// <see cref="Diag.Changed"/> event is dropped on Dispose.
///
/// The recorder itself is covered by <see cref="DiagnosticsTests"/>; this
/// mirrors just enough of its fixture — a temp folder, an in-memory prefs
/// store, no worker thread, no job queue — to stand one up.
/// </summary>
public class DiagnosticsAdapterTests
{
    sealed class MemoryPrefs : IDiagPrefs
    {
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>();

        public string GetString(string key, string fallback) =>
            Values.TryGetValue(key, out string value) ? value : fallback;

        public void SetString(string key, string value) => Values[key] = value;
    }

    /// <summary>A screenshot source that writes a few bytes, or reports failure
    /// the way a phone with no GPU capture would.</summary>
    sealed class FakeCapturer : IDiagScreenCapturer
    {
        public bool Succeed = true;

        public void Capture(string destPath, Action<bool> done)
        {
            if (Succeed) File.WriteAllBytes(destPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            done(Succeed);
        }
    }

    string tempRoot;
    string diagRoot;
    MemoryPrefs prefs;
    FakeCapturer capturer;
    DiagController controller;
    DiagController savedController;
    UiServiceAdapters.DiagnosticsAdapter adapter;

    [SetUp]
    public void SetUp()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "mv-diag-adapter-tests-" + Guid.NewGuid().ToString("N"));
        diagRoot = Path.Combine(tempRoot, "diagnostics");
        Directory.CreateDirectory(diagRoot);

        prefs = new MemoryPrefs();
        capturer = new FakeCapturer();
        savedController = Diag.Controller;
        Diag.Controller = null;
        DiagnosticsBuild.OverrideForTests = null;

        controller = new DiagController(new DiagController.Options
        {
            Root = diagRoot,
            ShareDirectory = Path.Combine(tempRoot, "share"),
            UseWorker = false,
            Prefs = prefs,
            Header = new DiagHeader { AppVersion = "0.1.0", Device = "Test Device" },
            Queue = null, // no uploads: nothing here needs the job queue
            UploadUrl = "http://127.0.0.1:1/api/v1/diagnostics",
            Capturer = capturer,
            PlatformShare = path => new DiagShareResult(true, "content://fake/1"),
        });
        controller.Start();
        controller.Tick();
        Diag.Controller = controller;

        adapter = new UiServiceAdapters.DiagnosticsAdapter();
    }

    [TearDown]
    public void TearDown()
    {
        adapter?.Dispose();
        Diag.Controller = savedController;
        DiagnosticsBuild.OverrideForTests = null;
        try { controller?.Dispose(); } catch { }
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
        catch { }
    }

    // ---- Availability --------------------------------------------------------

    [Test]
    public void IsAvailable_FollowsTheRecorder()
    {
        Assert.That(adapter.IsAvailable, Is.True);

        DiagnosticsBuild.OverrideForTests = false; // a Play Store build
        Assert.That(adapter.IsAvailable, Is.False);

        DiagnosticsBuild.OverrideForTests = null;
        Diag.Controller = null;                    // the recorder never started
        Assert.That(adapter.IsAvailable, Is.False);
    }

    [Test]
    public void WithNoRecorder_EveryMemberIsSurvivable()
    {
        Diag.Controller = null;

        Assert.That(adapter.TesterName, Is.EqualTo(""));
        Assert.DoesNotThrow(() => adapter.TesterName = "ninguém");
        Assert.That(adapter.BeginReport(_ => Assert.Fail("must not be called")), Is.False);
        Assert.DoesNotThrow(() => adapter.SubmitReport("nota"));
        Assert.DoesNotThrow(adapter.CancelReport);
        Assert.DoesNotThrow(adapter.SendNow);

        DiagnosticsStatus status = adapter.GetStatus();
        Assert.That(status.FilesWaiting, Is.EqualTo(0));
        Assert.That(status.HasUploadAttempt, Is.False);
        Assert.That(status.UploadsSuspended, Is.False);

        bool? shared = null;
        adapter.ShareArchive((ok, _) => shared = ok);
        Assert.That(shared, Is.EqualTo(false), "the share callback is still answered, with a refusal");
    }

    // ---- Tester name ---------------------------------------------------------

    [Test]
    public void TesterName_IsReadFromAndSavedToTheRecorder()
    {
        Assert.That(adapter.TesterName, Is.EqualTo(""));

        adapter.TesterName = "  Ana Souza ";

        Assert.That(controller.TesterName, Is.EqualTo("Ana Souza"), "the recorder trims it");
        Assert.That(adapter.TesterName, Is.EqualTo("Ana Souza"));
        Assert.That(prefs.Values[DiagController.PrefTester], Is.EqualTo("Ana Souza"), "and persists it");
    }

    // ---- Report flow ---------------------------------------------------------

    [Test]
    public void BeginReport_AnswersFromThePump_WithTheScreenshotPath()
    {
        string received = "unset";

        Assert.That(adapter.BeginReport(path => received = path), Is.True);
        Assert.That(received, Is.EqualTo("unset"), "never from inside the call — the dialog opens a frame later");
        Assert.That(adapter.BeginReport(_ => { }), Is.False, "a second begin while the capture is in flight is refused");

        controller.Tick();

        Assert.That(received, Does.EndWith(".jpg.pending"));
        Assert.That(File.Exists(received), Is.True);
    }

    [Test]
    public void BeginReport_WithoutAScreenshot_AnswersNull()
    {
        capturer.Succeed = false;
        string received = "unset";

        Assert.That(adapter.BeginReport(path => received = path), Is.True);
        controller.Tick();

        Assert.That(received, Is.Null);
    }

    [Test]
    public void SubmitReport_FilesTheNote_AndKeepsTheScreenshot()
    {
        string pending = null;
        adapter.BeginReport(path => pending = path);
        controller.Tick();

        adapter.SubmitReport("o tubarão atravessou a areia");
        controller.Tick();

        Assert.That(File.Exists(pending), Is.False, "the pending screenshot was promoted");
        Assert.That(Directory.GetFiles(controller.Session.SessionDirectory, "shot-*.jpg").Length, Is.EqualTo(1));
        Assert.That(controller.GetStatus().ReportOpen, Is.False);
        Assert.That(ReadSessionText(), Does.Contain("\"name\":\"report\",\"note\":\"o tubarão atravessou a areia\""));
    }

    [Test]
    public void CancelReport_DiscardsTheScreenshot()
    {
        string pending = null;
        adapter.BeginReport(path => pending = path);
        controller.Tick();
        Assert.That(File.Exists(pending), Is.True);

        adapter.CancelReport();

        Assert.That(File.Exists(pending), Is.False);
        Assert.That(Directory.GetFiles(controller.Session.SessionDirectory, "shot-*.jpg"), Is.Empty);
        Assert.That(controller.GetStatus().ReportOpen, Is.False);
    }

    // ---- Status --------------------------------------------------------------

    [Test]
    public void GetStatus_MirrorsTheRecordersNumbers()
    {
        DiagnosticsStatus before = adapter.GetStatus();
        Assert.That(before.FilesWaiting, Is.EqualTo(0));
        Assert.That(before.HasUploadAttempt, Is.False, "DateTime.MinValue = never");

        // One closed part waiting, and one upload attempt that failed.
        controller.Event("something");
        controller.RotateNow();
        Diag.NoteUploadResult("part-000.jsonl.gz", 500, JobResult.TransientFailure);

        DiagStatus source = controller.GetStatus();
        DiagnosticsStatus mirrored = adapter.GetStatus();

        Assert.That(source.FilesWaiting, Is.EqualTo(1), "precondition: the recorder sees the closed part");
        Assert.That(mirrored.FilesWaiting, Is.EqualTo(source.FilesWaiting));
        Assert.That(mirrored.FilesSent, Is.EqualTo(source.FilesSent));
        Assert.That(mirrored.BytesOnDisk, Is.EqualTo(source.BytesOnDisk));
        Assert.That(mirrored.BytesOnDisk, Is.GreaterThan(0));
        Assert.That(mirrored.JobsQueued, Is.EqualTo(source.JobsQueued));
        Assert.That(mirrored.LastUploadOk, Is.False);
        Assert.That(mirrored.LastUploadUtc, Is.EqualTo(source.LastUploadUtc));
        Assert.That(mirrored.HasUploadAttempt, Is.True);
        Assert.That(mirrored.UploadsSuspended, Is.EqualTo(source.UploadsSuspended));
    }

    [Test]
    public void GetStatus_CarriesTheSuspendedFlag()
    {
        Assert.That(adapter.GetStatus().UploadsSuspended, Is.False);

        // A permanent 404: the endpoint is not deployed, uploads disarm.
        Diag.NoteUploadResult("part-000.jsonl.gz", 404, JobResult.PermanentFailure);

        Assert.That(controller.GetStatus().UploadsSuspended, Is.True, "precondition");
        Assert.That(adapter.GetStatus().UploadsSuspended, Is.True);
    }

    // ---- Tools ---------------------------------------------------------------

    [Test]
    public void SendNow_ClosesTheCurrentPart_SoItCanGoOut()
    {
        controller.Event("something");
        Assert.That(adapter.GetStatus().FilesWaiting, Is.EqualTo(0));

        adapter.SendNow();
        controller.Tick();

        Assert.That(adapter.GetStatus().FilesWaiting, Is.EqualTo(1));
    }

    [Test]
    public void ShareArchive_AnswersOnce_FromThePump()
    {
        controller.Event("something");
        int calls = 0;
        bool? ok = null;
        string message = null;

        adapter.ShareArchive((success, text) =>
        {
            calls++;
            ok = success;
            message = text;
        });
        Assert.That(calls, Is.EqualTo(0), "building the archive is not synchronous");

        controller.Tick();
        controller.Tick();

        Assert.That(calls, Is.EqualTo(1));
        Assert.That(ok, Is.EqualTo(true));
        Assert.That(message, Is.EqualTo("content://fake/1"));
    }

    // ---- Changed -------------------------------------------------------------

    [Test]
    public void Changed_FollowsTheRecordersEvent()
    {
        int changed = 0;
        adapter.Changed += () => changed++;

        adapter.TesterName = "Ana";
        Assert.That(changed, Is.EqualTo(0), "raised from the pump, at most once a frame");

        controller.Tick();
        Assert.That(changed, Is.EqualTo(1));

        controller.Tick();
        Assert.That(changed, Is.EqualTo(1), "nothing new, nothing raised");
    }

    [Test]
    public void Dispose_StopsForwarding_AndIsIdempotent()
    {
        int changed = 0;
        adapter.Changed += () => changed++;

        adapter.Dispose();
        adapter.Dispose();
        adapter.TesterName = "Ana";
        controller.Tick();

        Assert.That(changed, Is.EqualTo(0));
    }

    // ---- Helpers -------------------------------------------------------------

    /// <summary>Everything the session has written so far, as text.</summary>
    string ReadSessionText()
    {
        controller.Session.FlushNow();
        var text = new System.Text.StringBuilder();
        foreach (string file in Directory.GetFiles(controller.Session.SessionDirectory, "part-*.jsonl*"))
        {
            if (file.EndsWith(".sent", StringComparison.Ordinal)) continue;
            if (file.EndsWith(".gz", StringComparison.Ordinal))
            {
                using (var stream = File.OpenRead(file))
                using (var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress))
                using (var reader = new StreamReader(gzip))
                    text.Append(reader.ReadToEnd());
            }
            else
            {
                // The open part is held by the writer; share the handle.
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                    text.Append(reader.ReadToEnd());
            }
        }
        return text.ToString();
    }
}
