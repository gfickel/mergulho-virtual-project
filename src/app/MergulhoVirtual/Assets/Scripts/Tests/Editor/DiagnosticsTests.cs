using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// Tests for the field "flight recorder" (Assets/Scripts/Diagnostics): the JSON
/// writer, the log flood limiter, the session writer (parts, rotation, gzip),
/// the on-disk store (crash sweep, .sent markers, retention, share archive),
/// the upload job and its scheduling, the tester-report flow and the disabled
/// paths.
///
/// EditMode, so nothing here has a writer thread, a GPU, a network or a phone:
/// sessions run with <c>useWorker: false</c> (the test flushes), the screenshot
/// source is a fake, uploads stop at the job's decisions (file missing, already
/// sent, the status classification). Every test works in its own temp folder
/// and with an in-memory prefs store — the developer's persistentDataPath and
/// PlayerPrefs are never touched.
/// </summary>
public class DiagnosticsTests
{
    // =====================================================================
    // Fixture
    // =====================================================================

    string tempRoot;
    string diagRoot;
    GameObject queueHost;
    JobQueue queue;
    MemoryPrefs prefs;
    readonly List<DiagController> controllers = new List<DiagController>();
    readonly List<DiagSession> sessions = new List<DiagSession>();
    CultureInfo savedCulture;
    DiagController savedDiagController;

    [SetUp]
    public void SetUp()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "mv-diag-tests-" + Guid.NewGuid().ToString("N"));
        diagRoot = Path.Combine(tempRoot, "diagnostics");
        Directory.CreateDirectory(diagRoot);

        JobQueue.TestRootOverride = tempRoot;
        JobQueue.Instance = null;
        queueHost = new GameObject("JobServices-diag-test");
        queue = queueHost.AddComponent<JobQueue>();
        queue.RegisterType<JobQueueTests.TestJob>();
        queue.IsOnlineOverride = () => true;

        prefs = new MemoryPrefs();
        savedCulture = CultureInfo.CurrentCulture;
        savedDiagController = Diag.Controller;
        Diag.Controller = null;
        DiagnosticsBuild.OverrideForTests = null;
    }

    [TearDown]
    public void TearDown()
    {
        Diag.Controller = savedDiagController;
        DiagnosticsBuild.OverrideForTests = null;
        CultureInfo.CurrentCulture = savedCulture;

        foreach (DiagController c in controllers)
        {
            try { c.Dispose(); } catch { }
        }
        controllers.Clear();
        foreach (DiagSession s in sessions)
        {
            try { s.Dispose(); } catch { }
        }
        sessions.Clear();

        if (queueHost != null) UnityEngine.Object.DestroyImmediate(queueHost);
        JobQueue.Instance = null;
        JobQueue.TestRootOverride = null;
        AppCheckTokenProvider.TokenOverride = null;

        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
        catch { }
    }

    sealed class MemoryPrefs : IDiagPrefs
    {
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>();

        public string GetString(string key, string fallback) =>
            Values.TryGetValue(key, out string value) ? value : fallback;

        public void SetString(string key, string value) => Values[key] = value;
    }

    /// <summary>A screenshot source with no GPU (reports failure) or a fake one
    /// (writes a few bytes).</summary>
    sealed class FakeCapturer : IDiagScreenCapturer
    {
        public bool Succeed;
        public int Calls;

        public void Capture(string destPath, Action<bool> done)
        {
            Calls++;
            if (Succeed) File.WriteAllBytes(destPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            done(Succeed);
        }
    }

    /// <summary>The subset of the line schema the tests read back. JsonUtility
    /// parsing a line is also the proof that the line is valid JSON.</summary>
    [Serializable]
    class Rec
    {
        public double t = -1;
        public string k;
        public string name;
        public string lvl;
        public string msg;
        public string st;
        public int n;
        public int count;
        public int part = -1;
        public string session_id;
        public string install_id;
        public string tester;
        public string utc;
        public string note;
        public string shot;
        public string route;
        public string to;
        public string id;
        public double last_t;
        public bool fg;
        public string reason;
        public string desc;
        public long ts;
        public int vm;
        public float[] p;
        public float[] q;
        public double fps;
        public string value;
        public bool flag;
        public double num;
    }

    DiagHeader NewHeader(string sessionId = null)
    {
        return new DiagHeader
        {
            SessionId = sessionId ?? DiagNames.NewSessionId(DateTime.UtcNow, new System.Random().Next()),
            InstallId = "0123456789abcdef0123456789abcdef",
            AppVersion = "0.1.0",
            Git = "abc1234",
            Device = "Test Device",
            Os = "TestOS 1",
        };
    }

    DiagSession NewSession(string sessionId = null)
    {
        var session = new DiagSession(diagRoot, NewHeader(sessionId), useWorker: false);
        sessions.Add(session);
        return session;
    }

    DiagController NewController(IDiagScreenCapturer capturer = null, bool autoUpload = false,
        Func<string, DiagShareResult> share = null)
    {
        var controller = new DiagController(new DiagController.Options
        {
            Root = diagRoot,
            ShareDirectory = Path.Combine(tempRoot, "share"),
            UseWorker = false,
            Prefs = prefs,
            Header = new DiagHeader { AppVersion = "0.1.0", Device = "Test Device" },
            Queue = () => queue,
            UploadUrl = "http://127.0.0.1:1/api/v1/diagnostics",
            Capturer = capturer,
            PlatformShare = share,
            AutoUpload = autoUpload,
        });
        controllers.Add(controller);
        controller.Start();
        controller.Tick();
        return controller;
    }

    static byte[] ReadAll(string path)
    {
        if (!path.EndsWith(".gz", StringComparison.Ordinal)) return File.ReadAllBytes(path);
        using (var file = File.OpenRead(path))
        using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var memory = new MemoryStream())
        {
            gzip.CopyTo(memory);
            return memory.ToArray();
        }
    }

    static List<string> ReadLines(string path)
    {
        string text = Encoding.UTF8.GetString(ReadAll(path));
        var lines = new List<string>();
        foreach (string line in text.Split('\n'))
            if (line.Length > 0) lines.Add(line);
        return lines;
    }

    static List<Rec> ReadRecords(string path)
    {
        var records = new List<Rec>();
        foreach (string line in ReadLines(path))
        {
            Assert.IsTrue(line.StartsWith("{\"t\":", StringComparison.Ordinal) && line.EndsWith("}", StringComparison.Ordinal),
                "every line is one JSON object that starts with t: " + line);
            records.Add(JsonUtility.FromJson<Rec>(line));
        }
        return records;
    }

    /// <summary>All records of a session, across its parts in order.</summary>
    static List<Rec> ReadSession(string sessionDir)
    {
        string[] files = Directory.GetFiles(sessionDir, "part-*");
        Array.Sort(files, StringComparer.Ordinal);
        var records = new List<Rec>();
        foreach (string file in files)
        {
            if (file.EndsWith(".sent", StringComparison.Ordinal)) continue;
            records.AddRange(ReadRecords(file));
        }
        return records;
    }

    static Rec FindEvent(List<Rec> records, string name) =>
        records.Find(r => r.k == "ev" && r.name == name);

    /// <summary>Writes a fake closed session with <paramref name="parts"/> gzipped parts.</summary>
    string MakeClosedSession(string sessionId, int parts, bool sent = false, int bytesPerPart = 64)
    {
        string dir = Path.Combine(diagRoot, sessionId);
        Directory.CreateDirectory(dir);
        for (int i = 0; i < parts; i++)
        {
            string path = Path.Combine(dir, DiagNames.PartName(i) + ".gz");
            File.WriteAllBytes(path, new byte[bytesPerPart]);
            if (sent) DiagStore.MarkSent(path, DateTime.UtcNow, 201);
        }
        return dir;
    }

    int DiagJobsQueued() => queue.ListPending(DiagnosticsUploadJob.JobType).Count;

    // =====================================================================
    // JSON writer
    // =====================================================================

    [Test]
    public void Json_NumbersUseADotWhateverTheCultureIs()
    {
        CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
        Assert.AreEqual("1,5", (1.5f).ToString(), "premise: pt-BR formats decimals with a comma");

        var sb = new StringBuilder();
        var w = new DiagJsonWriter(sb);
        w.BeginLine(1234.5678, "ar");
        w.Vec3("p", 1.5, -0.25, 1234.56789, 4);
        w.Quat("q", 0.5, -0.5, 0.123456, 1, 5);
        w.Num("fps", 29.97, 1);
        w.Int("big", 1234567);
        w.Int("neg", -42);
        w.Value("v", 0.1f);
        w.Value("i", 7);
        w.Value("b", true);
        w.EndLine();

        string line = sb.ToString();
        Assert.AreEqual(
            "{\"t\":1234.568,\"k\":\"ar\",\"p\":[1.5000,-0.2500,1234.5679],\"q\":[0.50000,-0.50000,0.12346,1.00000]," +
            "\"fps\":30.0,\"big\":1234567,\"neg\":-42,\"v\":0.1000,\"i\":7,\"b\":true}\n", line);

        Rec parsed = JsonUtility.FromJson<Rec>(line);
        Assert.AreEqual(1234.568, parsed.t, 1e-9);
        Assert.AreEqual(3, parsed.p.Length);
        Assert.AreEqual(1234.5679f, parsed.p[2], 1e-3f);
    }

    [Test]
    public void Json_FixedDecimalsHandleZeroPaddingRoundingAndNonFiniteValues()
    {
        string Fixed(double v, int d)
        {
            var sb = new StringBuilder();
            DiagJsonWriter.AppendFixed(sb, v, d);
            return sb.ToString();
        }

        Assert.AreEqual("0.000", Fixed(0, 3));
        Assert.AreEqual("0.005", Fixed(0.005, 3));
        Assert.AreEqual("1.050", Fixed(1.05, 3));
        Assert.AreEqual("-0.0010", Fixed(-0.001, 4));
        Assert.AreEqual("0.0000", Fixed(-0.00001, 4), "a value that rounds to zero carries no minus sign");
        Assert.AreEqual("10", Fixed(9.5, 0));
        Assert.AreEqual("1.00000", Fixed(0.999999, 5));
        Assert.AreEqual("null", Fixed(double.NaN, 3));
        Assert.AreEqual("null", Fixed(double.PositiveInfinity, 3));

        var big = new StringBuilder();
        DiagJsonWriter.AppendLong(big, long.MinValue);
        Assert.AreEqual("-9223372036854775808", big.ToString());
    }

    [Test]
    public void Json_StringsAreEscapedSoALineNeverBreaksAndRoundTrips()
    {
        string nasty = "quote\" backslash\\ newline\n return\r tab\t bell\u0007 nel\u0085 ls\u2028 ps\u2029 ação 🦈";

        var sb = new StringBuilder();
        var w = new DiagJsonWriter(sb);
        w.BeginLine(0, "log");
        w.Str("msg", nasty);
        w.EndLine();
        string line = sb.ToString();

        Assert.AreEqual(1, line.Split('\n').Length - 1, "exactly one newline: the terminator");
        Assert.IsFalse(line.Contains("\r"));
        Assert.IsFalse(line.Contains("\u2028") || line.Contains("\u2029") || line.Contains("\u0085"),
            "characters str.splitlines() breaks on are escaped");
        StringAssert.Contains("\\u0007", line);
        StringAssert.Contains("\\u2028", line);

        Assert.AreEqual(nasty, JsonUtility.FromJson<Rec>(line).msg, "and the parser gets the original back");
    }

    [Test]
    public void Json_LongStringsAreTruncatedWithoutSplittingASurrogatePair()
    {
        var sb = new StringBuilder();
        DiagJsonWriter.AppendEscaped(sb, new string('a', 50), 10);
        Assert.AreEqual(new string('a', 10) + "…", sb.ToString());

        // The shark is two UTF-16 chars; a cut after the first must drop both.
        sb.Clear();
        DiagJsonWriter.AppendEscaped(sb, "ab🦈cd", 3);
        Assert.AreEqual("ab…", sb.ToString());

        sb.Clear();
        DiagJsonWriter.AppendEscaped(sb, null, 10);
        Assert.AreEqual("", sb.ToString());
    }

    // =====================================================================
    // Log limiter
    // =====================================================================

    sealed class RecordingSink : DiagLogLimiter.ISink
    {
        public readonly List<string> Lines = new List<string>();
        public int Occurrences;
        public int Dropped;

        public void WriteLog(char level, string message, string stackTrace, int n)
        {
            Occurrences += n;
            Lines.Add(level + "|" + message + "|" + (stackTrace != null ? "st" : "-") + "|" + n);
        }

        public void WriteLogDropped(int count)
        {
            Dropped += count;
            Lines.Add("dropped|" + count);
        }
    }

    [Test]
    public void Limiter_ConsecutiveIdenticalMessagesCollapseIntoOneLineWithACount()
    {
        var limiter = new DiagLogLimiter();
        var sink = new RecordingSink();

        limiter.Offer(0.00, 'E', "boom", "stack", sink);
        Assert.AreEqual(1, sink.Lines.Count, "the first occurrence is written at once, with its stack");
        Assert.AreEqual("E|boom|st|1", sink.Lines[0]);

        for (int i = 1; i <= 20; i++) limiter.Offer(i * 0.01, 'E', "boom", "stack", sink);
        Assert.AreEqual(1, sink.Lines.Count, "repeats are only counted");

        limiter.Offer(0.5, 'I', "something else", null, sink);
        Assert.AreEqual(3, sink.Lines.Count);
        Assert.AreEqual("E|boom|-|20", sink.Lines[1], "the repeats come out as one line, without the stack, before the new message");
        Assert.AreEqual("I|something else|-|1", sink.Lines[2]);
    }

    [Test]
    public void Limiter_SameTextAtADifferentLevelIsNotARepeat()
    {
        var limiter = new DiagLogLimiter();
        var sink = new RecordingSink();
        limiter.Offer(0, 'W', "same", null, sink);
        limiter.Offer(0.1, 'E', "same", null, sink);
        Assert.AreEqual(2, sink.Lines.Count);
    }

    [Test]
    public void Limiter_APerFrameExceptionBecomesAboutOneLineASecond()
    {
        var limiter = new DiagLogLimiter();
        var sink = new RecordingSink();

        // 60 s of an exception thrown every frame at 30 fps, with the once-a-second
        // tick the session's flush gives it.
        const int frames = 60 * 30;
        double nextTick = 1.0;
        for (int i = 0; i < frames; i++)
        {
            double t = i / 30.0;
            limiter.Offer(t, 'X', "NullReferenceException: per frame", new string('s', 3000), sink);
            if (t >= nextTick)
            {
                limiter.Tick(t, sink);
                nextTick += 1.0;
            }
        }
        limiter.Drain(sink);

        Assert.AreEqual(frames, sink.Occurrences, "nothing is lost: the counts add up to every occurrence");
        Assert.AreEqual(0, sink.Dropped);
        Assert.Less(sink.Lines.Count, 70, "1800 exceptions must not be 1800 lines");
    }

    [Test]
    public void Limiter_OverBudgetLinesAreDroppedAndReportedOnceThereIsRoom()
    {
        var limiter = new DiagLogLimiter { BurstLines = 5, LinesPerSecond = 1 };
        var sink = new RecordingSink();

        for (int i = 0; i < 20; i++) limiter.Offer(0, 'I', "distinct " + i, null, sink);
        Assert.AreEqual(5, sink.Lines.Count, "the burst allowance");
        Assert.AreEqual(15, limiter.PendingDropped);

        limiter.Tick(0.5, sink);
        Assert.AreEqual(5, sink.Lines.Count, "no room yet, so no marker either");

        limiter.Tick(1.5, sink);
        Assert.AreEqual("dropped|15", sink.Lines[5]);
        Assert.AreEqual(0, limiter.PendingDropped);

        limiter.Offer(3.0, 'I', "after", null, sink);
        Assert.AreEqual("I|after|-|1", sink.Lines[6]);
    }

    [Test]
    public void Limiter_TheCharacterBudgetStopsAFloodOfHugeStackTraces()
    {
        var limiter = new DiagLogLimiter { BurstChars = 5000, CharsPerSecond = 100 };
        var sink = new RecordingSink();
        string stack = new string('s', 10000);   // charged at the 4000-char cap

        limiter.Offer(0, 'E', "a", stack, sink);
        limiter.Offer(0, 'E', "b", stack, sink);
        Assert.AreEqual(1, sink.Lines.Count, "the second 4 kB line does not fit in a 5 kB budget");
        Assert.AreEqual(1, limiter.PendingDropped);
    }

    [Test]
    public void Limiter_TickWritesOutRepeatsThatAreOldEnough()
    {
        var limiter = new DiagLogLimiter();
        var sink = new RecordingSink();
        limiter.Offer(0, 'W', "again", null, sink);
        limiter.Offer(0.1, 'W', "again", null, sink);
        limiter.Offer(0.2, 'W', "again", null, sink);

        limiter.Tick(0.5, sink);
        Assert.AreEqual(1, sink.Lines.Count, "too young");
        limiter.Tick(1.2, sink);
        Assert.AreEqual("W|again|-|2", sink.Lines[1]);
    }

    // =====================================================================
    // Session writer: lines, parts, rotation, gzip
    // =====================================================================

    [Test]
    public void Session_EveryPartStartsWithAHeaderAndEveryLineHasTimeAndKind()
    {
        DiagSession session = NewSession();
        double now = 1.0;
        session.ClockOverride = () => now;

        session.Event("first", "value", "x");
        now = 2.5;
        session.Event("second", "num", 1.5, "flag", true);
        session.FlushNow();

        string plain = Path.Combine(session.SessionDirectory, "part-000.jsonl");
        Assert.IsTrue(File.Exists(plain));
        List<Rec> records = ReadRecords(plain);

        Assert.AreEqual(3, records.Count);
        Assert.AreEqual("hdr", records[0].k);
        Assert.AreEqual(session.SessionId, records[0].session_id);
        Assert.AreEqual("0123456789abcdef0123456789abcdef", records[0].install_id);
        Assert.AreEqual(0, records[0].part);
        Assert.IsFalse(string.IsNullOrEmpty(records[0].utc));
        Assert.AreEqual(1.0, records[0].t, 1e-9, "the header takes the time of the first line it precedes");

        Assert.AreEqual("ev", records[1].k);
        Assert.AreEqual("first", records[1].name);
        Assert.AreEqual("x", records[1].value);
        Assert.AreEqual(2.5, records[2].t, 1e-9);
        Assert.AreEqual(1.5, records[2].num, 1e-9);
        Assert.IsTrue(records[2].flag);

        for (int i = 1; i < records.Count; i++)
            Assert.GreaterOrEqual(records[i].t, records[i - 1].t, "t never goes backwards");
    }

    [Test]
    public void Session_WritesCleanJsonUnderPtBr()
    {
        CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
        DiagSession session = NewSession();
        session.ClockOverride = () => 12.3456;

        using (DiagSession.LineScope line = session.Line("ar"))
        {
            line.W.Vec3("p", 0.1234, -1.5, 2.25, 4);
            line.W.Quat("q", 0, 0.7071068, 0, 0.7071068, 5);
        }
        session.Event("placed", "sea", 0.875f, "waited_s", 6.5f);
        session.FlushNow();

        List<string> lines = ReadLines(Path.Combine(session.SessionDirectory, "part-000.jsonl"));
        Assert.AreEqual("{\"t\":12.346,\"k\":\"ar\",\"p\":[0.1234,-1.5000,2.2500],\"q\":[0.00000,0.70711,0.00000,0.70711]}", lines[1]);
        Assert.AreEqual("{\"t\":12.346,\"k\":\"ev\",\"name\":\"placed\",\"sea\":0.8750,\"waited_s\":6.5000}", lines[2]);
    }

    [Test]
    public void Session_RotatesAtTheSizeCapAndNumbersPartsWithoutHoles()
    {
        DiagSession session = NewSession();
        session.MaxPartBytes = 1500;
        var closed = new List<string>();
        session.PartClosed += closed.Add;

        string filler = new string('x', 200);
        for (int i = 0; i < 40; i++)
        {
            session.Event("fill", "value", filler, "num", i);
            session.FlushNow();
        }
        session.Rotate();

        Assert.GreaterOrEqual(closed.Count, 4, "several parts were closed by the cap");
        string[] plain = Directory.GetFiles(session.SessionDirectory, "*.jsonl");
        Assert.AreEqual(0, plain.Length, "a closed part's plain file is gone once its gzip exists");

        int events = 0;
        for (int index = 0; index < closed.Count; index++)
        {
            string expected = Path.Combine(session.SessionDirectory, DiagNames.PartName(index) + ".gz");
            Assert.IsTrue(File.Exists(expected), "parts are numbered 000, 001, … with no holes: " + expected);

            List<Rec> records = ReadRecords(expected);
            Assert.AreEqual("hdr", records[0].k, "every part opens with a fresh header");
            Assert.AreEqual(index, records[0].part);
            Assert.AreEqual(session.SessionId, records[0].session_id);
            for (int i = 1; i < records.Count; i++)
            {
                Assert.AreEqual("ev", records[i].k);
                Assert.AreEqual(events, (int)records[i].num, "no line lost or reordered across the boundary");
                events++;
            }
        }
        Assert.AreEqual(40, events);
    }

    [Test]
    public void Session_GzipOfAClosedPartRoundTripsByteForByte()
    {
        DiagSession session = NewSession();
        for (int i = 0; i < 50; i++) session.Event("line", "value", "ação " + i, "num", i * 0.5);
        session.FlushNow();

        string plain = Path.Combine(session.SessionDirectory, "part-000.jsonl");
        byte[] original = File.ReadAllBytes(plain);
        Assert.Greater(original.Length, 1000);

        Assert.IsTrue(session.Rotate());
        Assert.IsFalse(File.Exists(plain));
        string gz = plain + ".gz";
        Assert.IsTrue(File.Exists(gz));
        Assert.IsFalse(File.Exists(gz + ".tmp"));
        CollectionAssert.AreEqual(original, ReadAll(gz));

        Assert.IsFalse(session.Rotate(), "nothing new was written, so there is nothing to close");
        session.Event("next");
        session.FlushNow();
        Assert.IsTrue(File.Exists(Path.Combine(session.SessionDirectory, "part-001.jsonl")), "the next line opens the next part");
    }

    [Test]
    public void Session_LogLinesCarryLevelStackAndRepeatCount()
    {
        DiagSession session = NewSession();
        double now = 0;
        session.ClockOverride = () => now;

        session.Log('I', "hello", null);
        session.Log('X', "Boom: \"it\" broke\nsecond line", "at Foo.Bar ()\nat Baz ()");
        for (int i = 0; i < 9; i++) session.Log('X', "Boom: \"it\" broke\nsecond line", "at Foo.Bar ()\nat Baz ()");
        now = 5;
        session.Rotate();   // drains the counted repeats into the part

        List<Rec> logs = ReadRecords(Path.Combine(session.SessionDirectory, "part-000.jsonl.gz")).FindAll(r => r.k == "log");
        Assert.AreEqual(3, logs.Count);

        Assert.AreEqual("I", logs[0].lvl);
        Assert.AreEqual("hello", logs[0].msg);
        Assert.IsTrue(string.IsNullOrEmpty(logs[0].st));

        Assert.AreEqual("X", logs[1].lvl);
        Assert.AreEqual("Boom: \"it\" broke\nsecond line", logs[1].msg);
        Assert.AreEqual("at Foo.Bar ()\nat Baz ()", logs[1].st);
        Assert.AreEqual(0, logs[1].n, "n is absent for a single occurrence");

        Assert.AreEqual(9, logs[2].n, "the nine repeats are one line");
        Assert.AreEqual(logs[1].msg, logs[2].msg);
    }

    [Test]
    public void Session_LogMessagesAreTruncatedAndScrubbed()
    {
        DiagSession session = NewSession();
        string token = "eyJ" + new string('a', 60) + "." + new string('b', 40) + "." + new string('c', 20);
        session.Log('W', "token " + token + " for user@example.com", new string('s', 9000));
        session.Log('I', new string('m', 5000), null);
        session.FlushNow();

        List<Rec> logs = ReadRecords(Path.Combine(session.SessionDirectory, "part-000.jsonl")).FindAll(r => r.k == "log");
        Assert.AreEqual("token <token> for <email>", logs[0].msg);
        Assert.AreEqual(DiagLogLimiter.MaxStackChars + 1, logs[0].st.Length, "4000 characters and the ellipsis");
        Assert.AreEqual(DiagLogLimiter.MaxMessageChars + 1, logs[1].msg.Length);
    }

    [Test]
    public void Scrub_LeavesOrdinaryTextAndPackagePathsAlone()
    {
        Assert.AreEqual("plain text", DiagNames.Scrub("plain text"));
        string path = "at Foo () (at ./Library/PackageCache/com.unity.xr.arfoundation@6.3.4/Runtime/X.cs:10)";
        Assert.AreEqual(path, DiagNames.Scrub(path), "a package path is not an e-mail address");
        Assert.AreEqual("short eyJabc stays", DiagNames.Scrub("short eyJabc stays"));
        Assert.AreEqual("mail <email>, twice <email>.", DiagNames.Scrub("mail a.b+c@host.com.br, twice x@y.dev."));
    }

    // =====================================================================
    // Names
    // =====================================================================

    [Test]
    public void Names_MatchTheBackendContract()
    {
        string session = DiagNames.NewSessionId(new DateTime(2026, 11, 26, 14, 5, 9, DateTimeKind.Utc), 0xABCDEF);
        Assert.AreEqual("20261126T140509Z-abcdef", session);
        Assert.IsTrue(DiagNames.IsValidId(session));
        Assert.IsTrue(DiagNames.IsValidId(Guid.NewGuid().ToString("N")));
        Assert.IsFalse(DiagNames.IsValidId("short"));
        Assert.IsFalse(DiagNames.IsValidId("has space in it"));

        Assert.AreEqual("part-000.jsonl", DiagNames.PartName(0));
        Assert.AreEqual("part-012.jsonl", DiagNames.PartName(12));
        Assert.AreEqual(12, DiagNames.PartIndex("part-012.jsonl.gz"));
        Assert.AreEqual("shot-140509-3.jpg", DiagNames.ShotName(new DateTime(2026, 11, 26, 14, 5, 9, DateTimeKind.Utc), 3));

        Assert.IsTrue(DiagNames.IsUploadable("part-000.jsonl.gz"));
        Assert.IsTrue(DiagNames.IsUploadable("shot-140509-3.jpg"));
        Assert.IsTrue(DiagNames.IsUploadable("exit-1732630000000.bin"));
        Assert.IsFalse(DiagNames.IsUploadable("part-000.jsonl"), "an open part is not uploadable");
        Assert.IsFalse(DiagNames.IsUploadable("part-000.jsonl.gz.sent"));
        Assert.IsFalse(DiagNames.IsUploadable("part-000.jsonl.gz.tmp"));
        Assert.IsFalse(DiagNames.IsUploadable("shot-140509-3.jpg.pending"), "a screenshot is not uploadable until the report is submitted");
        Assert.IsFalse(DiagNames.IsUploadable("last.json"));

        Assert.AreEqual("CRASH_NATIVE", DiagNames.ExitReasonName(5));
        Assert.AreEqual("ANR", DiagNames.ExitReasonName(6));
        Assert.AreEqual("LOW_MEMORY", DiagNames.ExitReasonName(3));
        Assert.AreEqual("USER_REQUESTED", DiagNames.ExitReasonName(10));
        Assert.AreEqual("REASON_99", DiagNames.ExitReasonName(99));
    }

    [Test]
    public void BuildInfo_ParsesTheStampAndFallsBackToUnknown()
    {
        BuildInfo stamped = BuildInfo.Parse("git=59b85ed-dirty\nbuilt_utc=2026-11-26T14:00:00Z\n");
        Assert.AreEqual("59b85ed-dirty", stamped.Git);
        Assert.AreEqual("2026-11-26T14:00:00Z", stamped.BuiltUtc);

        Assert.AreEqual("unknown", BuildInfo.Parse("").Git);
        Assert.AreEqual("unknown", BuildInfo.Parse(null).Git);
    }

    // =====================================================================
    // Store: crash sweep, markers, retention, archive
    // =====================================================================

    [Test]
    public void Sweep_GzipsALeftoverPlainPartAndATruncatedLastLineSurvives()
    {
        string dir = Path.Combine(diagRoot, "20200101T000000Z-aaaaaa");
        Directory.CreateDirectory(dir);
        string content =
            "{\"t\":0.000,\"k\":\"hdr\",\"part\":3}\n" +
            "{\"t\":20.250,\"k\":\"ev\",\"name\":\"last complete\"}\n" +
            "{\"t\":20.900,\"k\":\"log\",\"msg\":\"cut off mid-wri";
        string plain = Path.Combine(dir, "part-003.jsonl");
        File.WriteAllText(plain, content);
        File.WriteAllText(Path.Combine(dir, "part-002.jsonl.gz.tmp"), "half a gzip");
        File.WriteAllText(Path.Combine(dir, "shot-120000-1.jpg.pending"), "never submitted");

        Assert.IsTrue(DiagStore.TryReadLastT(plain, out double lastT));
        Assert.AreEqual(20.25, lastT, 1e-9, "the last COMPLETE line, not the cut one");

        // The current session is never swept, even with a plain part in it.
        string current = Path.Combine(diagRoot, "20200202T000000Z-bbbbbb");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(current, "part-000.jsonl"), "open\n");

        Assert.AreEqual(1, DiagStore.SweepCrashedSessions(diagRoot, "20200202T000000Z-bbbbbb"));

        Assert.IsFalse(File.Exists(plain));
        Assert.IsTrue(File.Exists(plain + ".gz"));
        Assert.AreEqual(content, Encoding.UTF8.GetString(ReadAll(plain + ".gz")), "byte for byte, cut line included");
        Assert.IsFalse(File.Exists(Path.Combine(dir, "part-002.jsonl.gz.tmp")));
        Assert.IsFalse(File.Exists(Path.Combine(dir, "shot-120000-1.jpg.pending")));
        Assert.IsTrue(File.Exists(Path.Combine(current, "part-000.jsonl")));

        Assert.AreEqual(0, DiagStore.SweepCrashedSessions(diagRoot, "20200202T000000Z-bbbbbb"), "idempotent");
    }

    [Test]
    public void Store_UnsentListIsOldestFirstAndHonoursSentMarkers()
    {
        string older = MakeClosedSession("20200101T000000Z-aaaaaa", 3);
        string newer = MakeClosedSession("20200102T000000Z-bbbbbb", 2);
        File.WriteAllBytes(Path.Combine(newer, "shot-101010-1.jpg"), new byte[10]);
        File.WriteAllBytes(Path.Combine(newer, "exit-1700000000000.bin"), new byte[10]);
        File.WriteAllText(Path.Combine(newer, "part-002.jsonl"), "still open\n");
        File.WriteAllText(Path.Combine(diagRoot, "last.json"), "{}");

        DiagStore.MarkSent(Path.Combine(older, "part-001.jsonl.gz"), DateTime.UtcNow, 201);

        List<DiagFile> unsent = DiagStore.ListUnsent(diagRoot);
        var names = unsent.ConvertAll(f => f.SessionId.Substring(0, 8) + "/" + f.Name);
        CollectionAssert.AreEqual(new[]
        {
            "20200101/part-000.jsonl.gz",
            "20200101/part-002.jsonl.gz",
            "20200102/exit-1700000000000.bin",
            "20200102/part-000.jsonl.gz",
            "20200102/part-001.jsonl.gz",
            "20200102/shot-101010-1.jpg",
        }, names);

        DiagStore.Count(diagRoot, out int waiting, out int sent, out long bytes);
        Assert.AreEqual(6, waiting);
        Assert.AreEqual(1, sent);
        Assert.Greater(bytes, 0);
    }

    [Test]
    public void Retention_DeletesOldestSentThenOldestUnsentAndNeverTheCurrentSession()
    {
        var sessions = new List<DiagSessionInfo>
        {
            new DiagSessionInfo { Id = "s1-unsent-old", Bytes = 40, AllSent = false },
            new DiagSessionInfo { Id = "s2-sent-old", Bytes = 40, AllSent = true },
            new DiagSessionInfo { Id = "s3-unsent", Bytes = 40, AllSent = false },
            new DiagSessionInfo { Id = "s4-sent", Bytes = 40, AllSent = true },
            new DiagSessionInfo { Id = "s5-current", Bytes = 40, AllSent = false, IsCurrent = true },
        };

        CollectionAssert.IsEmpty(DiagStore.PlanRetention(sessions, 200), "under the cap: nothing goes");
        CollectionAssert.AreEqual(new[] { "s2-sent-old" }, DiagStore.PlanRetention(sessions, 160));
        CollectionAssert.AreEqual(new[] { "s2-sent-old", "s4-sent" }, DiagStore.PlanRetention(sessions, 120));
        CollectionAssert.AreEqual(new[] { "s2-sent-old", "s4-sent", "s1-unsent-old" }, DiagStore.PlanRetention(sessions, 80),
            "sent sessions are exhausted before any unsent one is touched");
        CollectionAssert.AreEqual(new[] { "s2-sent-old", "s4-sent", "s1-unsent-old", "s3-unsent" },
            DiagStore.PlanRetention(sessions, 1), "the current session survives even when it alone is over the cap");
    }

    [Test]
    public void Retention_AppliedToAFolderRemovesWholeSessions()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 2, sent: false, bytesPerPart: 1000);
        MakeClosedSession("20200102T000000Z-bbbbbb", 2, sent: true, bytesPerPart: 1000);
        MakeClosedSession("20200103T000000Z-cccccc", 2, sent: false, bytesPerPart: 1000);

        List<string> deleted = DiagStore.ApplyRetention(diagRoot, "20200103T000000Z-cccccc", 4500);
        CollectionAssert.AreEqual(new[] { "20200102T000000Z-bbbbbb" }, deleted, "the sent one first, although it is not the oldest");
        Assert.IsFalse(Directory.Exists(Path.Combine(diagRoot, "20200102T000000Z-bbbbbb")));
        Assert.IsTrue(Directory.Exists(Path.Combine(diagRoot, "20200101T000000Z-aaaaaa")));
    }

    [Test]
    public void Archive_HoldsNewestSessionsFirstUpToTheCap()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 2, bytesPerPart: 1000);
        string middle = MakeClosedSession("20200102T000000Z-bbbbbb", 2, sent: true, bytesPerPart: 1000);
        string newest = MakeClosedSession("20200103T000000Z-cccccc", 1, bytesPerPart: 1000);
        File.WriteAllText(Path.Combine(newest, "part-001.jsonl"), "{\"t\":1.000,\"k\":\"ev\"}\n");
        File.WriteAllBytes(Path.Combine(newest, "shot-101010-1.jpg"), new byte[100]);
        File.WriteAllText(Path.Combine(newest, "shot-101011-2.jpg.pending"), "not submitted");
        File.WriteAllText(Path.Combine(middle, "junk.tmp"), "tmp");

        string zipPath = Path.Combine(tempRoot, "share", "out.zip");
        int written = DiagStore.BuildArchive(diagRoot, zipPath, capBytes: 4000);

        var entries = new List<string>();
        using (ZipArchive zip = ZipFile.OpenRead(zipPath))
        {
            foreach (ZipArchiveEntry entry in zip.Entries) entries.Add(entry.FullName);

            ZipArchiveEntry plain = zip.GetEntry("20200103T000000Z-cccccc/part-001.jsonl");
            Assert.IsNotNull(plain);
            using (var reader = new StreamReader(plain.Open()))
                Assert.AreEqual("{\"t\":1.000,\"k\":\"ev\"}\n", reader.ReadToEnd(), "content survives the zip");
        }

        Assert.AreEqual(entries.Count, written);
        CollectionAssert.Contains(entries, "20200103T000000Z-cccccc/part-000.jsonl.gz");
        CollectionAssert.Contains(entries, "20200103T000000Z-cccccc/shot-101010-1.jpg");
        CollectionAssert.Contains(entries, "20200102T000000Z-bbbbbb/part-000.jsonl.gz");
        CollectionAssert.Contains(entries, "20200102T000000Z-bbbbbb/part-000.jsonl.gz.sent", "markers go along: they say what already arrived");
        CollectionAssert.DoesNotContain(entries, "20200103T000000Z-cccccc/shot-101011-2.jpg.pending");
        CollectionAssert.DoesNotContain(entries, "20200102T000000Z-bbbbbb/junk.tmp");
        Assert.IsFalse(entries.Exists(e => e.StartsWith("20200101", StringComparison.Ordinal)),
            "the oldest session did not fit under the cap");
    }

    [Test]
    public void Heartbeat_RoundTrips()
    {
        Assert.IsNull(DiagStore.ReadHeartbeat(diagRoot));

        CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
        DiagStore.WriteHeartbeat(diagRoot, "20200101T000000Z-aaaaaa", 123.456, true, new DateTime(2020, 1, 1, 0, 2, 3, DateTimeKind.Utc));
        DiagHeartbeat read = DiagStore.ReadHeartbeat(diagRoot);
        Assert.AreEqual("20200101T000000Z-aaaaaa", read.SessionId);
        Assert.AreEqual(123.456, read.T, 1e-9);
        Assert.IsTrue(read.Foreground);
        Assert.AreEqual("2020-01-01T00:02:03.000Z", read.Utc);

        DiagStore.WriteHeartbeat(diagRoot, "20200101T000000Z-aaaaaa", 200, false, DateTime.UtcNow);
        Assert.IsFalse(DiagStore.ReadHeartbeat(diagRoot).Foreground);
    }

    // =====================================================================
    // Upload job
    // =====================================================================

    [Test]
    public void UploadJob_SerializeDeserializeRoundTrip()
    {
        var job = new DiagnosticsUploadJob
        {
            Url = "https://example.test/api/v1/diagnostics",
            FilePath = "/data/diagnostics/s/part-000.jsonl.gz",
            Name = "part-000.jsonl.gz",
            InstallId = "0123456789abcdef0123456789abcdef",
            SessionId = "20261126T140509Z-abcdef",
            Tester = "Ana \"Aninha\" Souza",
            AppVersion = "0.1.0",
            TokenRefreshAttempted = true,
        };

        var copy = new DiagnosticsUploadJob();
        copy.DeserializeData(job.SerializeData());

        Assert.AreEqual(job.Url, copy.Url);
        Assert.AreEqual(job.FilePath, copy.FilePath);
        Assert.AreEqual(job.Name, copy.Name);
        Assert.AreEqual(job.InstallId, copy.InstallId);
        Assert.AreEqual(job.SessionId, copy.SessionId);
        Assert.AreEqual(job.Tester, copy.Tester);
        Assert.AreEqual(job.AppVersion, copy.AppVersion);
        Assert.IsTrue(copy.TokenRefreshAttempted, "the refresh flag survives an app kill");
        Assert.AreEqual(DiagnosticsUploadJob.JobType, copy.Type);
    }

    [Test]
    public void UploadJob_SurvivesTheQueuesOwnPersistence()
    {
        string session = MakeClosedSession("20200101T000000Z-aaaaaa", 1);
        var job = new DiagnosticsUploadJob
        {
            Id = DiagNames.JobIdFor("20200101T000000Z-aaaaaa", "part-000.jsonl.gz"),
            Url = "http://127.0.0.1:1/x",
            FilePath = Path.Combine(session, "part-000.jsonl.gz"),
            Name = "part-000.jsonl.gz",
            InstallId = "0123456789abcdef0123456789abcdef",
            SessionId = "20200101T000000Z-aaaaaa",
        };
        Assert.IsTrue(queue.Enqueue(job), "the type is registered by the queue itself");

        UnityEngine.Object.DestroyImmediate(queueHost);
        JobQueue.Instance = null;
        queueHost = new GameObject("JobServices-diag-test-2");
        queue = queueHost.AddComponent<JobQueue>();
        queue.IsOnlineOverride = () => true;
        queue.LoadPendingFromDisk();

        IReadOnlyList<JobRecord> pending = queue.ListPending(DiagnosticsUploadJob.JobType);
        Assert.AreEqual(1, pending.Count);
        DiagnosticsUploadJob loaded = pending[0].Snapshot<DiagnosticsUploadJob>();
        Assert.AreEqual(job.FilePath, loaded.FilePath);
        Assert.AreEqual("diag_20200101T000000Z-aaaaaa_part-000.jsonl.gz", loaded.Id);
    }

    [Test]
    public void UploadJob_ClassifiesEveryStatusTheEndpointCanReturn()
    {
        string session = MakeClosedSession("20200101T000000Z-aaaaaa", 1);
        string file = Path.Combine(session, "part-000.jsonl.gz");

        // 201: the marker is written and the job is done.
        var ok = new DiagnosticsUploadJob { FilePath = file };
        Assert.IsFalse(DiagStore.IsSent(file));
        Assert.AreEqual(JobResult.Success, ok.CompleteSuccess(201));
        Assert.IsTrue(DiagStore.IsSent(file), "success is recorded as a sibling .sent marker");
        Assert.IsTrue(File.Exists(file), "and the data file is never deleted by the job");

        var job = new DiagnosticsUploadJob { FilePath = file };
        job.AttemptCount = 7;   // connection errors already burned the counter
        Assert.AreEqual(JobResult.PermanentFailure, job.ClassifyHttpFailure(400), "bad field");
        Assert.AreEqual(JobResult.PermanentFailure, job.ClassifyHttpFailure(404), "endpoint not deployed yet");
        Assert.AreEqual(JobResult.PermanentFailure, job.ClassifyHttpFailure(413), "too large");
        Assert.AreEqual(JobResult.TransientFailure, job.ClassifyHttpFailure(500));
        Assert.AreEqual(JobResult.TransientFailure, job.ClassifyHttpFailure(503));
        Assert.AreEqual(JobResult.TransientFailure, job.ClassifyHttpFailure(429));
        Assert.AreEqual(JobResult.TransientFailure, job.ClassifyHttpFailure(0), "no HTTP answer at all (connection error)");
        Assert.IsFalse(job.TokenRefreshAttempted, "only a 401 touches the refresh flag");

        Assert.AreEqual(JobResult.TransientFailure, job.ClassifyHttpFailure(401), "the first 401 buys a retry with a fresh token");
        Assert.IsTrue(job.TokenRefreshAttempted);
        Assert.AreEqual(JobResult.PermanentFailure, job.ClassifyHttpFailure(401), "a fresh token refused is permanent");
    }

    [Test]
    public void UploadJob_SharesItsRuleWithTheSightingJob()
    {
        foreach (long code in new long[] { 0, 400, 401, 404, 408, 413, 415, 429, 500, 503 })
        {
            var diag = new DiagnosticsUploadJob();
            var sighting = new ReportSightingJob();
            Assert.AreEqual(sighting.ClassifyHttpFailure(code), diag.ClassifyHttpFailure(code), "first " + code);
            Assert.AreEqual(sighting.ClassifyHttpFailure(code), diag.ClassifyHttpFailure(code), "second " + code);
            Assert.AreEqual(sighting.TokenRefreshAttempted, diag.TokenRefreshAttempted);
        }
    }

    [Test]
    public void UploadJob_DerivesItsUrlFromTheSightingUploadUrl()
    {
        Assert.AreEqual("https://mergulhovirtual.dev/api/v1/diagnostics",
            DiagnosticsUploadJob.UrlFromBackendUrl("https://mergulhovirtual.dev/api/v1/avistamentos"));
        Assert.AreEqual("http://192.168.0.10:8000/api/v1/diagnostics",
            DiagnosticsUploadJob.UrlFromBackendUrl("http://192.168.0.10:8000/api/v1/avistamentos"));
        Assert.AreEqual("https://mergulhovirtual.dev/api/v1/diagnostics",
            DiagnosticsUploadJob.UrlFromBackendUrl(UiServiceAdapters.SightingReportsAdapter.DefaultUploadUrl));
    }

    [UnityTest]
    public IEnumerator UploadJob_AMissingFileFailsPermanentlyWithoutTouchingTheNetwork()
    {
        var job = new DiagnosticsUploadJob
        {
            Id = "diag_missing",
            Url = "http://127.0.0.1:1/unreachable",
            FilePath = Path.Combine(diagRoot, "nope", "part-000.jsonl.gz"),
            Name = "part-000.jsonl.gz",
            InstallId = "0123456789abcdef0123456789abcdef",
            SessionId = "20200101T000000Z-aaaaaa",
        };
        Assert.IsTrue(queue.Enqueue(job));
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*permanently failed.*"));
        yield return queue.RunOnceForTests();
        Assert.AreEqual(0, queue.PendingCount);
        Assert.AreEqual(1, queue.ListFailed(DiagnosticsUploadJob.JobType).Count);

        Assert.AreEqual(1, queue.PurgeFailed(DiagnosticsUploadJob.JobType));
        Assert.AreEqual(0, queue.ListFailed(DiagnosticsUploadJob.JobType).Count);
    }

    [UnityTest]
    public IEnumerator UploadJob_AnAlreadySentFileSucceedsWithoutUploadingAgain()
    {
        string session = MakeClosedSession("20200101T000000Z-aaaaaa", 1, sent: true);
        var job = new DiagnosticsUploadJob
        {
            Id = "diag_sent",
            Url = "http://127.0.0.1:1/unreachable",
            FilePath = Path.Combine(session, "part-000.jsonl.gz"),
            Name = "part-000.jsonl.gz",
            InstallId = "0123456789abcdef0123456789abcdef",
            SessionId = "20200101T000000Z-aaaaaa",
        };
        Assert.IsTrue(queue.Enqueue(job));
        yield return queue.RunOnceForTests();
        Assert.AreEqual(0, queue.PendingCount);
        Assert.AreEqual(0, queue.ListFailed().Count);
    }

    [Test]
    public void Queue_PurgeFailedOnlyRemovesTheGivenType()
    {
        queue.EnsureInitialized();
        File.WriteAllText(Path.Combine(queue.FailedDirForTests, "a.json"),
            JsonUtility.ToJson(new JobEnvelope { type = DiagnosticsUploadJob.JobType, id = "a", data = "{}" }));
        File.WriteAllText(Path.Combine(queue.FailedDirForTests, "b.json"),
            JsonUtility.ToJson(new JobEnvelope { type = "TestJob", id = "b", data = "{}" }));

        Assert.AreEqual(1, queue.PurgeFailed(DiagnosticsUploadJob.JobType));
        Assert.IsFalse(File.Exists(Path.Combine(queue.FailedDirForTests, "a.json")));
        Assert.IsTrue(File.Exists(Path.Combine(queue.FailedDirForTests, "b.json")), "a failed sighting is not ours to delete");
    }

    /// <summary>
    /// The starvation guard: a diagnostics job queued FIRST still runs after a
    /// user job queued later, because the queue picks by priority before age.
    /// </summary>
    [UnityTest]
    public IEnumerator Queue_ADueUserJobRunsBeforeAnOlderDiagnosticsJob()
    {
        string session = MakeClosedSession("20200101T000000Z-aaaaaa", 1, sent: true);
        var diag = new DiagnosticsUploadJob
        {
            Id = "diag_first",
            Url = "http://127.0.0.1:1/unreachable",
            FilePath = Path.Combine(session, "part-000.jsonl.gz"),   // already sent: completes without HTTP
            Name = "part-000.jsonl.gz",
            InstallId = "0123456789abcdef0123456789abcdef",
            SessionId = "20200101T000000Z-aaaaaa",
        };
        var user = new JobQueueTests.TestJob { Id = "user-second", NextResult = JobResult.Success };
        Assert.IsTrue(queue.Enqueue(diag));
        Assert.IsTrue(queue.Enqueue(user));

        var order = new List<string>();
        queue.JobCompleted += (id, _) => order.Add(id);

        yield return queue.RunOnceForTests();
        yield return queue.RunOnceForTests();

        CollectionAssert.AreEqual(new[] { "user-second", "diag_first" }, order);
        Assert.Less(new DiagnosticsUploadJob().Priority, new ReportSightingJob().Priority);
    }

    // =====================================================================
    // Upload scheduling
    // =====================================================================

    [Test]
    public void Plan_SkipsPendingAndBlockedFilesAndRespectsTheFreeSlots()
    {
        var unsent = new List<DiagFile>();
        for (int i = 0; i < 6; i++)
            unsent.Add(new DiagFile { SessionId = "20200101T000000Z-aaaaaa", Name = DiagNames.PartName(i) + ".gz", Bytes = 10 });
        unsent.Add(new DiagFile { SessionId = "20200101T000000Z-aaaaaa", Name = "part-006.jsonl.gz", Bytes = DiagStore.MaxUploadBytes + 1 });

        var pending = new HashSet<string> { unsent[0].JobId };
        var blocked = new HashSet<string> { unsent[2].JobId };

        List<DiagFile> plan = DiagController.PlanUploads(unsent, pending, blocked, freeSlots: 3);
        CollectionAssert.AreEqual(new[] { "part-001.jsonl.gz", "part-003.jsonl.gz", "part-004.jsonl.gz" },
            plan.ConvertAll(f => f.Name));

        CollectionAssert.IsEmpty(DiagController.PlanUploads(unsent, pending, blocked, freeSlots: 0));
        Assert.IsFalse(DiagController.PlanUploads(unsent, null, null, 100).Exists(f => f.Name == "part-006.jsonl.gz"),
            "a file over the 25 MB limit is never queued");
    }

    [UnityTest]
    public IEnumerator Scan_KeepsAtMostTenJobsQueuedNeverDuplicatesAndTopsUpAsTheyComplete()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 15);
        DiagController controller = NewController();
        double now = 100;
        controller.Session.ClockOverride = () => now;

        Assert.AreEqual(0, DiagJobsQueued(), "nothing is queued until someone asks (AutoUpload is off here)");
        Assert.AreEqual(0, controller.ScanUploads(), "an unarmed scan does nothing");

        controller.SendNow();
        controller.Tick();
        Assert.AreEqual(DiagController.MaxQueuedJobs, DiagJobsQueued(), "ten, not fifteen");

        // Oldest first.
        IReadOnlyList<JobRecord> pending = queue.ListPending(DiagnosticsUploadJob.JobType);
        Assert.AreEqual("part-000.jsonl.gz", pending[0].Snapshot<DiagnosticsUploadJob>().Name);
        Assert.AreEqual("part-009.jsonl.gz", pending[9].Snapshot<DiagnosticsUploadJob>().Name);
        Assert.AreEqual(controller.InstallId, pending[0].Snapshot<DiagnosticsUploadJob>().InstallId);

        Assert.AreEqual(0, controller.ScanUploads(), "a second scan finds every slot taken and queues no duplicate");
        Assert.AreEqual(DiagController.MaxQueuedJobs, DiagJobsQueued());

        // The first file "uploads": its marker appears and its job completes.
        DiagStore.MarkSent(Path.Combine(diagRoot, "20200101T000000Z-aaaaaa", "part-000.jsonl.gz"), DateTime.UtcNow, 201);
        yield return queue.RunOnceForTests();
        Assert.AreEqual(9, DiagJobsQueued());

        now += 5;   // past the top-up delay
        controller.Tick();
        Assert.AreEqual(DiagController.MaxQueuedJobs, DiagJobsQueued(), "topped up as soon as a slot is free");
        pending = queue.ListPending(DiagnosticsUploadJob.JobType);
        var names = new List<string>();
        foreach (JobRecord record in pending) names.Add(record.Snapshot<DiagnosticsUploadJob>().Name);
        CollectionAssert.Contains(names, "part-010.jsonl.gz");
        CollectionAssert.DoesNotContain(names, "part-000.jsonl.gz", "a sent file is never queued again");
        Assert.AreEqual(names.Count, new HashSet<string>(names).Count, "no file has two jobs");

        DiagStatus status = controller.GetStatus();
        Assert.IsTrue(status.Recording);
        Assert.AreEqual(10, status.JobsQueued);
        Assert.AreEqual(1, status.FilesSent);
        Assert.GreaterOrEqual(status.FilesWaiting, 14);
    }

    [Test]
    public void Scan_AFullQueueIsNotAnErrorJustLater()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 3);
        queue.maxQueueSize = 2;
        Assert.IsTrue(queue.Enqueue(new JobQueueTests.TestJob { Id = "sighting-1" }));
        Assert.IsTrue(queue.Enqueue(new JobQueueTests.TestJob { Id = "sighting-2" }));

        DiagController controller = NewController();
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*max queue size.*"));
        controller.SendNow();
        controller.Tick();

        Assert.AreEqual(0, DiagJobsQueued(), "the user's jobs keep the queue; diagnostics waits");
        Assert.AreEqual(2, queue.PendingCount);
        Assert.GreaterOrEqual(DiagStore.ListUnsent(diagRoot).Count, 3, "and nothing was lost: the files are still there to be found");
    }

    [Test]
    public void Scan_RunsAfterStartWhenAutoUploadIsOn()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 2);
        DiagController controller = NewController(autoUpload: true);
        double now = 0;
        controller.Session.ClockOverride = () => now;
        // Re-arm the timer against the fake clock (Start scheduled it on the real one).
        controller.OnResume();

        controller.Tick();
        Assert.AreEqual(0, DiagJobsQueued(), "not during the startup rush");
        now = 60;
        controller.Tick();
        Assert.AreEqual(2, DiagJobsQueued());
    }

    // =====================================================================
    // Controller: start-up, previous session, tester, status
    // =====================================================================

    [Test]
    public void Start_ReportsHowThePreviousSessionEndedAndClosesWhatItLeftOpen()
    {
        const string crashed = "20200101T000000Z-aaaaaa";
        string dir = Path.Combine(diagRoot, crashed);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "part-000.jsonl"),
            "{\"t\":0.000,\"k\":\"hdr\",\"part\":0}\n{\"t\":31.500,\"k\":\"ev\",\"name\":\"x\"}\n{\"t\":31.9");
        DiagStore.WriteHeartbeat(diagRoot, crashed, 30.0, true, new DateTime(2020, 1, 1, 0, 0, 30, DateTimeKind.Utc));

        DiagController controller = NewController();
        controller.Session.FlushNow();

        Assert.AreNotEqual(crashed, controller.SessionId);
        Assert.IsTrue(DiagNames.IsValidId(controller.SessionId));
        Assert.IsTrue(DiagNames.IsValidId(controller.InstallId));
        Assert.AreEqual(controller.InstallId, prefs.Values[DiagController.PrefInstallId], "generated once and kept");

        List<Rec> records = ReadSession(controller.Session.SessionDirectory);
        Rec previous = FindEvent(records, "prev_session");
        Assert.IsNotNull(previous);
        Assert.AreEqual(crashed, previous.id);
        Assert.AreEqual(31.5, previous.last_t, 1e-6, "the tail of the crashed part is later than its last heartbeat");
        Assert.IsTrue(previous.fg, "it died in the foreground — the crash signal");

        Assert.IsTrue(File.Exists(Path.Combine(dir, "part-000.jsonl.gz")), "the leftover part was closed by the sweep");
        Assert.IsFalse(File.Exists(Path.Combine(dir, "part-000.jsonl")));

        DiagHeartbeat beat = DiagStore.ReadHeartbeat(diagRoot);
        Assert.AreEqual(controller.SessionId, beat.SessionId, "last.json now describes this run");
    }

    [Test]
    public void Start_KeepsTheInstallIdAcrossRuns()
    {
        DiagController first = NewController();
        string install = first.InstallId;
        string session = first.SessionId;
        first.Dispose();
        controllers.Remove(first);

        DiagController second = NewController();
        Assert.AreEqual(install, second.InstallId);
        Assert.AreNotEqual(session, second.SessionId);
    }

    [Test]
    public void TesterName_IsPersistedRecordedAndUsedInLaterHeaders()
    {
        DiagController controller = NewController();
        // A part's header is written when the part is opened, i.e. by the first
        // flush — so open part 000 before the name exists.
        controller.Event("before_name");
        controller.Session.FlushNow();

        int changes = 0;
        Action onChanged = () => changes++;
        Diag.Controller = controller;
        Diag.Changed += onChanged;
        try
        {
            Diag.TesterName = "  Ana Souza  ";
            controller.Tick();
            Assert.AreEqual("Ana Souza", Diag.TesterName);
            Assert.AreEqual("Ana Souza", prefs.Values[DiagController.PrefTester]);
            Assert.AreEqual(1, changes, "Changed is raised from the pump, once");

            Diag.TesterName = "Ana Souza";
            controller.Tick();
            Assert.AreEqual(1, changes, "setting the same name is not a change");

            Diag.TesterName = new string('n', 200);
            Assert.AreEqual(DiagController.MaxTesterChars, Diag.TesterName.Length);
            Diag.TesterName = "Ana Souza";

            controller.RotateNow();
            controller.Event("after");
            controller.Session.FlushNow();
        }
        finally
        {
            Diag.Changed -= onChanged;
        }

        List<Rec> first = ReadRecords(Path.Combine(controller.Session.SessionDirectory, "part-000.jsonl.gz"));
        Assert.AreEqual("", first[0].tester ?? "", "the first header predates the name");
        Assert.IsNotNull(FindEvent(first, "tester"));

        List<Rec> second = ReadRecords(Path.Combine(controller.Session.SessionDirectory, "part-001.jsonl"));
        Assert.AreEqual("hdr", second[0].k);
        Assert.AreEqual("Ana Souza", second[0].tester);
        Assert.AreEqual(1, second[0].part);
    }

    [Test]
    public void PauseClosesThePartSynchronouslyAndResumeStartsTheNext()
    {
        DiagController controller = NewController();
        controller.Event("before_pause");
        controller.OnPause();

        string dir = controller.Session.SessionDirectory;
        List<Rec> closed = ReadRecords(Path.Combine(dir, "part-000.jsonl.gz"));
        Assert.IsNotNull(FindEvent(closed, "before_pause"));
        Rec pause = FindEvent(closed, "pause");
        Assert.IsNotNull(pause, "the pause event is in the part it closes");
        Assert.IsFalse(string.IsNullOrEmpty(pause.utc));
        Assert.IsFalse(DiagStore.ReadHeartbeat(diagRoot).Foreground);

        controller.OnResume();
        controller.Session.FlushNow();
        List<Rec> next = ReadRecords(Path.Combine(dir, "part-001.jsonl"));
        Assert.IsNotNull(FindEvent(next, "resume"));
        Assert.IsTrue(DiagStore.ReadHeartbeat(diagRoot).Foreground);
    }

    [Test]
    public void ExitInfo_IsWrittenWithEveryField()
    {
        DiagController controller = NewController();
        controller.WriteExitInfo("CRASH_NATIVE", "Abort message: 'boom'", 1732630000000L, 100, 250000, 310000, 6, "exit-1732630000000.bin");
        controller.Session.FlushNow();

        Rec info = FindEvent(ReadSession(controller.Session.SessionDirectory), "exit_info");
        Assert.AreEqual("CRASH_NATIVE", info.reason);
        Assert.AreEqual("Abort message: 'boom'", info.desc);
        Assert.AreEqual(1732630000000L, info.ts);
    }

    // =====================================================================
    // Tester report
    // =====================================================================

    [Test]
    public void Report_WithoutAGpuStillWritesTheEventAndSends()
    {
        var capturer = new FakeCapturer { Succeed = false };   // batchmode / no graphics device
        DiagController controller = NewController(capturer);
        controller.Route = "mergulho";
        controller.ViewMode = 1;
        controller.ArState = 5;

        string received = "unset";
        Assert.IsTrue(controller.BeginReport(path => received = path));
        Assert.IsFalse(controller.BeginReport(_ => { }), "a second begin while the capture is in flight is refused");
        Assert.AreEqual("unset", received, "the callback comes from the pump, never from inside BeginReport");

        controller.Tick();
        Assert.IsNull(received, "no screenshot: the dialog opens without one");
        Assert.AreEqual(1, capturer.Calls);
        Assert.IsTrue(controller.GetStatus().ReportOpen);

        controller.SubmitReport("  the shark went through the sand  ");
        controller.Tick();
        Assert.IsFalse(controller.GetStatus().ReportOpen);

        string dir = controller.Session.SessionDirectory;
        string part = Path.Combine(dir, "part-000.jsonl.gz");
        Assert.IsTrue(File.Exists(part), "submitting closes the part so it can go out");
        Rec report = FindEvent(ReadRecords(part), "report");
        Assert.IsNotNull(report);
        Assert.AreEqual("the shark went through the sand", report.note);
        Assert.AreEqual("", report.shot ?? "");
        Assert.AreEqual("mergulho", report.route);
        Assert.AreEqual(1, report.vm);
        Assert.AreEqual(5, report.ts);

        Assert.AreEqual(0, Directory.GetFiles(dir, "shot-*").Length);
        Assert.AreEqual(1, DiagJobsQueued(), "and the report is queued for upload");
        Assert.IsTrue(controller.Armed);
    }

    [Test]
    public void Report_WithAScreenshotNamesItInTheEventAndQueuesBothFiles()
    {
        var capturer = new FakeCapturer { Succeed = true };
        DiagController controller = NewController(capturer);
        string dir = controller.Session.SessionDirectory;

        string pendingPath = null;
        Assert.IsTrue(controller.BeginReport(path => pendingPath = path));
        controller.Tick();
        Assert.IsNotNull(pendingPath);
        Assert.IsTrue(File.Exists(pendingPath));
        StringAssert.EndsWith(".jpg.pending", pendingPath);
        Assert.AreEqual(0, DiagStore.ListUnsent(diagRoot).Count, "a screenshot of an unsubmitted report is not uploadable");

        controller.SubmitReport(new string('n', 3000));
        controller.Tick();

        string[] shots = Directory.GetFiles(dir, "shot-*.jpg");
        Assert.AreEqual(1, shots.Length);
        Assert.IsFalse(File.Exists(pendingPath));

        Rec report = FindEvent(ReadRecords(Path.Combine(dir, "part-000.jsonl.gz")), "report");
        Assert.AreEqual(Path.GetFileName(shots[0]), report.shot);
        Assert.AreEqual(DiagController.MaxNoteChars + 1, report.note.Length, "the note is capped at 1000 characters");

        var queued = new List<string>();
        foreach (JobRecord record in queue.ListPending(DiagnosticsUploadJob.JobType))
            queued.Add(record.Snapshot<DiagnosticsUploadJob>().Name);
        CollectionAssert.AreEquivalent(new[] { "part-000.jsonl.gz", Path.GetFileName(shots[0]) }, queued);
    }

    [Test]
    public void Report_CancelDeletesTheScreenshotAndRecordsIt()
    {
        var capturer = new FakeCapturer { Succeed = true };
        DiagController controller = NewController(capturer);

        string pendingPath = null;
        controller.BeginReport(path => pendingPath = path);
        controller.Tick();
        Assert.IsTrue(File.Exists(pendingPath));

        controller.CancelReport();
        controller.CancelReport();   // harmless twice
        Assert.IsFalse(File.Exists(pendingPath));
        Assert.IsFalse(controller.GetStatus().ReportOpen);

        controller.Session.FlushNow();
        List<Rec> records = ReadSession(controller.Session.SessionDirectory);
        Assert.AreEqual(1, records.FindAll(r => r.k == "ev" && r.name == "report_cancelled").Count);
        Assert.IsNull(FindEvent(records, "report"));
        Assert.AreEqual(0, DiagJobsQueued(), "a cancelled report sends nothing");
    }

    [Test]
    public void Report_WithNoCapturerAtAllBehavesLikeNoScreenshot()
    {
        DiagController controller = NewController(capturer: null);
        string received = "unset";
        Assert.IsTrue(controller.BeginReport(path => received = path));
        controller.Tick();
        Assert.IsNull(received);
        controller.SubmitReport(null);
        Rec report = FindEvent(ReadSession(controller.Session.SessionDirectory), "report");
        Assert.AreEqual("", report.note ?? "");
    }

    // =====================================================================
    // Share archive
    // =====================================================================

    [Test]
    public void Share_BuildsOneZipOfEverythingAndHandsItToThePlatform()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 2);
        string shared = null;
        DiagController controller = NewController(share: path =>
        {
            shared = path;
            return new DiagShareResult(true, "content://fake/1");
        });
        controller.Event("in_current_session");

        bool? ok = null;
        string message = null;
        controller.ShareArchive((success, text) =>
        {
            ok = success;
            message = text;
        });
        Assert.IsNull(ok, "the callback comes from the pump");
        controller.Tick();

        Assert.AreEqual(true, ok);
        Assert.AreEqual("content://fake/1", message);
        Assert.IsNotNull(shared);
        Assert.IsTrue(File.Exists(shared));
        StringAssert.StartsWith(Path.Combine(tempRoot, "share"), shared, "the archive is written OUTSIDE the diagnostics folder");

        var entries = new List<string>();
        using (ZipArchive zip = ZipFile.OpenRead(shared))
            foreach (ZipArchiveEntry entry in zip.Entries) entries.Add(entry.FullName);

        CollectionAssert.Contains(entries, "20200101T000000Z-aaaaaa/part-000.jsonl.gz");
        CollectionAssert.Contains(entries, "20200101T000000Z-aaaaaa/part-001.jsonl.gz");
        CollectionAssert.Contains(entries, controller.SessionId + "/part-000.jsonl.gz",
            "the current session was rotated first, so its part is closed and in the archive");
    }

    [Test]
    public void Share_ReportsAPlatformFailureThroughTheCallback()
    {
        DiagController controller = NewController(share: _ => throw new InvalidOperationException("no share sheet"));
        controller.Event("something");

        bool? ok = null;
        string message = null;
        controller.ShareArchive((success, text) =>
        {
            ok = success;
            message = text;
        });
        controller.Tick();
        Assert.AreEqual(false, ok);
        StringAssert.Contains("no share sheet", message);
    }

    // =====================================================================
    // Disabled build / no recorder
    // =====================================================================

    [Test]
    public void Disabled_EveryEntryPointIsANoOpWhenNoRecorderExists()
    {
        Diag.Controller = null;

        Assert.IsFalse(Diag.IsRecording);
        Assert.DoesNotThrow(() =>
        {
            Diag.Event("nobody home");
            Diag.Event("x", "a", 1, "b", "two", "c", 3f, "d", true, "e", 5L, "f", 6.0);
            Diag.NoteRoute("home");
            Diag.HttpFailure("/api/v1/x", 500, "err");
            Diag.NoteUploadResult("part-000.jsonl.gz", 201, JobResult.Success);
            Diag.RotateNow();
            Diag.SendNow();
            Diag.SubmitReport("note");
            Diag.CancelReport();
            Diag.TesterName = "nobody";
        });
        Assert.AreEqual("", Diag.TesterName);
        Assert.AreEqual("", Diag.SessionId);
        Assert.IsFalse(Diag.BeginReport(_ => Assert.Fail("must not be called")));
        Assert.IsFalse(Diag.GetStatus().Recording);

        bool? shared = null;
        Diag.ShareArchive((ok, _) => shared = ok);
        Assert.AreEqual(false, shared, "the share callback is still answered, with a refusal");

        Assert.AreEqual(0, Directory.GetDirectories(diagRoot).Length, "and nothing was written");
    }

    [Test]
    public void Disabled_TheBuildFlagSilencesALiveRecorder()
    {
        DiagController controller = NewController();
        Diag.Controller = controller;

        Diag.Event("recorded");
        DiagnosticsBuild.OverrideForTests = false;
        Assert.IsFalse(DiagnosticsBuild.Enabled);
        Assert.IsFalse(Diag.IsRecording);

        Diag.Event("not recorded");
        Diag.NoteRoute("nowhere");
        Diag.HttpFailure("/api/v1/x", 500, "err");
        Diag.TesterName = "ignored";
        Diag.SubmitReport("ignored");
        Diag.SendNow();
        Assert.IsFalse(Diag.BeginReport(_ => Assert.Fail("must not be called")));
        Assert.IsFalse(Diag.GetStatus().Recording);
        Assert.AreEqual("", Diag.TesterName);

        DiagnosticsBuild.OverrideForTests = null;
        controller.Session.FlushNow();

        List<Rec> records = ReadSession(controller.Session.SessionDirectory);
        Assert.IsNotNull(FindEvent(records, "recorded"));
        Assert.IsNull(FindEvent(records, "not recorded"));
        Assert.IsNull(FindEvent(records, "route"));
        Assert.IsNull(FindEvent(records, "report"));
        Assert.IsNull(FindEvent(records, "tester"));
        Assert.AreEqual(0, DiagJobsQueued());
        Assert.IsFalse(prefs.Values.ContainsKey(DiagController.PrefTester));
    }

    [Test]
    public void Enabled_IsOnInTheEditor()
    {
        Assert.IsTrue(DiagnosticsBuild.Enabled, "UNITY_EDITOR is one of the three things that switch it on");
    }

    [Test]
    public void Facade_RoutesAndHttpFailuresAreRecordedWithTheAgreedFieldNames()
    {
        DiagController controller = NewController();
        Diag.Controller = controller;

        Diag.NoteRoute("mergulho");
        Diag.HttpFailure("/api/v1/latest-post", 401, "HTTP/1.1 401 Unauthorized");
        Diag.Event("view_mode", "mode", "FreeWalk", "vm", 1, "initial", false);
        Diag.NoteUploadResult("part-000.jsonl.gz", 500, JobResult.TransientFailure);
        controller.Session.FlushNow();

        List<string> lines = ReadLines(Path.Combine(controller.Session.SessionDirectory, "part-000.jsonl"));
        Assert.IsTrue(lines.Exists(l => l.Contains("\"name\":\"route\",\"to\":\"mergulho\"")));
        Assert.IsTrue(lines.Exists(l => l.Contains("\"name\":\"http_fail\",\"path\":\"/api/v1/latest-post\",\"status\":401")));
        Assert.IsTrue(lines.Exists(l => l.Contains("\"name\":\"view_mode\",\"mode\":\"FreeWalk\",\"vm\":1,\"initial\":false")));
        Assert.IsTrue(lines.Exists(l => l.Contains("\"name\":\"upload\",\"file\":\"part-000.jsonl.gz\",\"status\":500,\"ok\":false")));

        Assert.AreEqual("mergulho", controller.Route, "the route is remembered for the next report");
        DiagStatus status = controller.GetStatus();
        Assert.AreEqual("500 part-000.jsonl.gz", status.LastUploadResult);
        Assert.IsFalse(status.LastUploadOk);
        Assert.AreNotEqual(DateTime.MinValue, status.LastUploadUtc);
        Assert.IsFalse(status.UploadsSuspended, "a 5xx is the server having a bad day, not a refusal");
    }

    // =====================================================================
    // Navigation hitch (the `nav` event)
    //
    // DiagRecorder.Step is a private MonoBehaviour method that only runs in a
    // player loop, so these drive the piece it delegates to — DiagNavHitch, one
    // Step per frame — and the controller method that writes the event.
    // =====================================================================

    [Test]
    public void Nav_TheFirstRouteSeenAfterStartup_IsNotANavigation()
    {
        var nav = new DiagNavHitch();

        Assert.IsFalse(nav.Step("", 0.016f, out _), "no route known yet");
        Assert.IsFalse(nav.Step(null, 0.016f, out _));
        for (int i = 0; i < 10; i++)
            Assert.IsFalse(nav.Step("home", 0.5f, out _), "the route the app started on, however slow its first frames");
        Assert.IsFalse(nav.IsCapturing);
    }

    [Test]
    public void Nav_ARouteChange_ReportsTheNextThreeFrames_AndTheirMax()
    {
        var nav = new DiagNavHitch();
        nav.Step("home", 0.016f, out _);

        // The frame the change is noticed in: its delta is the frame BEFORE the
        // navigation, so it is not part of the window.
        Assert.IsFalse(nav.Step("praias", 0.900f, out _));
        Assert.IsTrue(nav.IsCapturing);

        Assert.IsFalse(nav.Step("praias", 0.120f, out _));
        Assert.IsFalse(nav.Step("praias", 0.040f, out _));
        Assert.IsTrue(nav.Step("praias", 0.008f, out DiagNavHitch.Sample sample), "third frame completes the window");

        Assert.AreEqual("praias", sample.To);
        Assert.AreEqual(120.0, sample.Frame1Ms, 1e-3);
        Assert.AreEqual(40.0, sample.Frame2Ms, 1e-3);
        Assert.AreEqual(8.0, sample.Frame3Ms, 1e-3);
        Assert.AreEqual(120.0, sample.MaxMs, 1e-3);

        Assert.IsFalse(nav.IsCapturing);
        Assert.IsFalse(nav.Step("praias", 0.5f, out _), "one event per navigation");
    }

    [Test]
    public void Nav_TheMaxIsWhicheverFrameWasLongest()
    {
        var nav = new DiagNavHitch();
        nav.Step("home", 0.016f, out _);
        nav.Step("mergulho", 0.016f, out _);
        nav.Step("mergulho", 0.010f, out _);
        nav.Step("mergulho", 0.020f, out _);
        Assert.IsTrue(nav.Step("mergulho", 0.250f, out DiagNavHitch.Sample sample));
        Assert.AreEqual(250.0, sample.MaxMs, 1e-3, "a late hitch (texture upload on the third frame) still counts");

        // A zero or negative delta (a clock hiccup) is recorded as 0, not as a negative time.
        nav.Step("home", 0.016f, out _);
        nav.Step("home", 0f, out _);
        nav.Step("home", -1f, out _);
        Assert.IsTrue(nav.Step("home", 0.016f, out sample));
        Assert.AreEqual(0.0, sample.Frame1Ms);
        Assert.AreEqual(0.0, sample.Frame2Ms);
        Assert.AreEqual(16.0, sample.MaxMs, 1e-3);
    }

    [Test]
    public void Nav_ASecondNavigationInsideTheWindow_RestartsItForTheNewDestination()
    {
        var nav = new DiagNavHitch();
        nav.Step("home", 0.016f, out _);
        nav.Step("praias", 0.016f, out _);
        Assert.IsFalse(nav.Step("praias", 0.100f, out _));

        // Two frames in, the user is already somewhere else.
        Assert.IsFalse(nav.Step("praia", 0.200f, out _), "the unfinished window is dropped, not reported");

        Assert.IsFalse(nav.Step("praia", 0.010f, out _));
        Assert.IsFalse(nav.Step("praia", 0.020f, out _));
        Assert.IsTrue(nav.Step("praia", 0.030f, out DiagNavHitch.Sample sample));
        Assert.AreEqual("praia", sample.To);
        Assert.AreEqual(10.0, sample.Frame1Ms, 1e-3, "none of the first navigation's frames leak in");
        Assert.AreEqual(30.0, sample.MaxMs, 1e-3);
    }

    [Test]
    public void Nav_ANavigationNoticedOnTheFrameAWindowCompletes_LosesNeither()
    {
        var nav = new DiagNavHitch();
        nav.Step("home", 0.016f, out _);
        nav.Step("praias", 0.016f, out _);
        nav.Step("praias", 0.100f, out _);
        nav.Step("praias", 0.100f, out _);

        Assert.IsTrue(nav.Step("home", 0.300f, out DiagNavHitch.Sample first), "the third frame still belongs to the first navigation");
        Assert.AreEqual("praias", first.To);
        Assert.AreEqual(300.0, first.MaxMs, 1e-3);
        Assert.IsTrue(nav.IsCapturing, "…and the same frame opens the next window");

        nav.Step("home", 0.010f, out _);
        nav.Step("home", 0.010f, out _);
        Assert.IsTrue(nav.Step("home", 0.010f, out DiagNavHitch.Sample second));
        Assert.AreEqual("home", second.To);
    }

    [Test]
    public void Nav_Cancel_DropsAnOpenWindow_SoTimeInTheBackgroundIsNotAHitch()
    {
        var nav = new DiagNavHitch();
        nav.Step("home", 0.016f, out _);
        nav.Step("praias", 0.016f, out _);
        nav.Step("praias", 0.050f, out _);

        nav.Cancel();   // what the recorder does on resume
        Assert.IsFalse(nav.IsCapturing);
        for (int i = 0; i < 5; i++)
            Assert.IsFalse(nav.Step("praias", i == 0 ? 45f : 0.016f, out _), "nothing is reported for that navigation");

        // The next navigation is measured as usual.
        nav.Step("home", 0.016f, out _);
        nav.Step("home", 0.016f, out _);
        nav.Step("home", 0.016f, out _);
        Assert.IsTrue(nav.Step("home", 0.016f, out DiagNavHitch.Sample sample));
        Assert.AreEqual("home", sample.To);
    }

    [Test]
    public void Nav_ARouteThatGoesMissingAndComesBack_IsNotANavigation()
    {
        var nav = new DiagNavHitch();
        nav.Step("home", 0.016f, out _);
        Assert.IsFalse(nav.Step("", 0.016f, out _));
        Assert.IsFalse(nav.Step(null, 0.016f, out _));
        Assert.IsFalse(nav.Step("home", 0.016f, out _));
        Assert.IsFalse(nav.IsCapturing);
    }

    [Test]
    public void Nav_IsWrittenAsOneEvent_WithTheAgreedFieldNames_AndLeavesTheRestAlone()
    {
        DiagController controller = NewController();
        var nav = new DiagNavHitch();

        // What DiagRecorder.Step does each frame.
        void Frame(float delta)
        {
            if (nav.Step(controller.Route, delta, out DiagNavHitch.Sample sample)) controller.NoteNavHitch(sample);
        }

        Frame(0.016f);                      // before the shell has reported a route
        controller.NoteRoute("home");
        Frame(2.5f);                        // start-up: slow, and not a navigation
        Frame(0.016f);
        controller.NoteRoute("praias");
        Frame(0.016f);
        Frame(0.1234f);
        Frame(0.0167f);
        Frame(0.0083f);
        Frame(0.5f);
        controller.Session.FlushNow();

        List<string> lines = ReadLines(Path.Combine(controller.Session.SessionDirectory, "part-000.jsonl"));
        List<string> navLines = lines.FindAll(l => l.Contains("\"name\":\"nav\""));
        Assert.AreEqual(1, navLines.Count, "one navigation, one event — and none for the first route");
        StringAssert.Contains(
            "\"k\":\"ev\",\"name\":\"nav\",\"to\":\"praias\",\"f1_ms\":123.4,\"f2_ms\":16.7,\"f3_ms\":8.3,\"max_ms\":123.4}",
            navLines[0]);
        Assert.AreEqual("nav", DiagNavHitch.EventName, "tools/diag/summarize.py reads this name");

        // tools/diag/summarize.py parses it; JsonUtility doing so proves it is valid JSON.
        Rec record = ReadRecords(Path.Combine(controller.Session.SessionDirectory, "part-000.jsonl"))
            .Find(r => r.k == "ev" && r.name == "nav");
        Assert.IsNotNull(record);
        Assert.AreEqual("praias", record.to);

        Assert.AreEqual(2, lines.FindAll(l => l.Contains("\"name\":\"route\"")).Count, "the route events are untouched");
    }

    /// <summary>
    /// Until the endpoint is deployed every upload is a 404 — after its whole body
    /// went up. One such answer must stop the queueing for this run, or a tester
    /// on a metered connection pays for every unsent file, at every app start.
    /// </summary>
    [Test]
    public void Scan_AServerThatRefusesDiagnosticsSuspendsUploadsUntilAskedAgain()
    {
        MakeClosedSession("20200101T000000Z-aaaaaa", 15);
        DiagController controller = NewController(autoUpload: true);
        double now = 0;
        controller.Session.ClockOverride = () => now;
        controller.OnResume();
        now = 60;
        controller.Tick();
        Assert.AreEqual(DiagController.MaxQueuedJobs, DiagJobsQueued());

        // The first 401 is transient (token refresh) and suspends nothing.
        controller.NoteUploadResult("part-000.jsonl.gz", 401, JobResult.TransientFailure);
        Assert.IsFalse(controller.GetStatus().UploadsSuspended);
        Assert.IsTrue(controller.Armed);

        controller.NoteUploadResult("part-000.jsonl.gz", 404, JobResult.PermanentFailure);
        Assert.IsTrue(controller.GetStatus().UploadsSuspended);
        Assert.IsFalse(controller.Armed);
        Assert.AreEqual(0, controller.ScanUploads(), "no top-up while suspended");

        controller.OnResume();
        now = 600;
        controller.Tick();
        Assert.IsFalse(controller.Armed, "coming back to the foreground does not re-arm it");

        controller.SendNow();
        Assert.IsTrue(controller.Armed, "an explicit send does");
        Assert.IsFalse(controller.GetStatus().UploadsSuspended);

        Assert.IsNotNull(FindEvent(ReadSession(controller.Session.SessionDirectory), "upload_suspended"));

        // A refusal of one FILE (bad field, too large) suspends nothing.
        controller.NoteUploadResult("part-001.jsonl.gz", 400, JobResult.PermanentFailure);
        controller.NoteUploadResult("part-001.jsonl.gz", 413, JobResult.PermanentFailure);
        Assert.IsFalse(controller.GetStatus().UploadsSuspended);
    }

    [UnityTest]
    public IEnumerator Scan_JobsAlreadyQueuedDrainWithoutTheNetworkOnceUploadsAreSuspended()
    {
        string dir = MakeClosedSession("20200101T000000Z-aaaaaa", 3);
        DiagController controller = NewController();
        Diag.Controller = controller;
        controller.SendNow();
        controller.Tick();
        Assert.AreEqual(3, DiagJobsQueued());

        controller.NoteUploadResult("part-000.jsonl.gz", 404, JobResult.PermanentFailure);
        Assert.IsTrue(Diag.UploadsSuspended);

        for (int i = 0; i < 3; i++)
        {
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*permanently failed.*"));
            // The URL is unreachable; a job that tried it would come back as a
            // transient connection error and stay queued.
            yield return queue.RunOnceForTests();
        }

        Assert.AreEqual(0, queue.PendingCount, "all three gave up at once");
        Assert.AreEqual(0, queue.ListFailed().Count, "and left nothing in jobs/failed/");
        Assert.AreEqual(3, DiagStore.ListUnsent(diagRoot).Count, "the files are untouched and still unsent");
        Assert.AreEqual(0, Directory.GetFiles(dir, "*.sent").Length);

        controller.Tick();
        Assert.AreEqual(0, DiagJobsQueued(), "no top-up while suspended");
    }

    // =====================================================================
    // The writer thread, for real
    // =====================================================================

    /// <summary>
    /// Every other test runs the session without its writer thread. This one runs
    /// it the way the app does: producers on several threads, the writer flushing
    /// underneath them, a synchronous rotation from the "main" thread in the
    /// middle. Every line must arrive exactly once and intact.
    /// </summary>
    [Test]
    public void Worker_ConcurrentProducersLoseNothingAndCorruptNothing()
    {
        var session = new DiagSession(diagRoot, NewHeader(), useWorker: true) { MaxPartBytes = 64 * 1024 };
        sessions.Add(session);

        const int threads = 4;
        const int perThread = 1500;
        var workers = new System.Threading.Thread[threads];
        for (int w = 0; w < threads; w++)
        {
            int id = w;
            workers[w] = new System.Threading.Thread(() =>
            {
                for (int i = 0; i < perThread; i++)
                {
                    session.Event("load", "value", "thread " + id, "num", id * 100000 + i);
                    if (i % 100 == 0) session.Log('E', "error from thread " + id + " #" + i, "stack\nline");
                    if (i % 250 == 0) System.Threading.Thread.Sleep(1);
                }
            });
        }
        foreach (var worker in workers) worker.Start();
        System.Threading.Thread.Sleep(20);
        session.Rotate();          // what OnApplicationPause does, mid-stream
        foreach (var worker in workers) Assert.IsTrue(worker.Join(20000));

        session.Dispose();         // flush, close, gzip
        sessions.Remove(session);

        string[] plain = Directory.GetFiles(session.SessionDirectory, "*.jsonl");
        Assert.AreEqual(0, plain.Length, "a clean shutdown leaves only gzipped parts");

        List<Rec> records = ReadSession(session.SessionDirectory);
        var seen = new HashSet<int>();
        int errors = 0;
        double lastT = -1;
        foreach (Rec record in records)
        {
            if (record.k == "ev" && record.name == "load") Assert.IsTrue(seen.Add((int)record.num), "duplicate line " + record.num);
            if (record.k == "log") errors += record.n > 1 ? record.n : 1;
            if (record.k != "hdr")
            {
                Assert.GreaterOrEqual(record.t, lastT, "t is monotonic in file order, across threads and parts");
                lastT = record.t;
            }
        }
        Assert.AreEqual(threads * perThread, seen.Count, "every event arrived exactly once");
        Assert.AreEqual(threads * (perThread / 100), errors);

        string[] parts = Directory.GetFiles(session.SessionDirectory, "part-*.jsonl.gz");
        Assert.Greater(parts.Length, 2, "the 64 kB cap rotated it several times under load");
        for (int i = 0; i < parts.Length; i++)
            Assert.IsTrue(File.Exists(Path.Combine(session.SessionDirectory, DiagNames.PartName(i) + ".gz")), "no hole at " + i);
    }

    /// <summary>
    /// Not a benchmark with teeth — the bounds are an order of magnitude looser
    /// than what a desktop measures — but it pins the two costs the AR frame
    /// actually pays and prints them: appending one 10 Hz `ar` line (main thread,
    /// every third frame) and a synchronous flush of one second of typical data
    /// (main thread only on pause and on a report; otherwise the writer thread).
    /// </summary>
    [Test]
    public void Cost_AnArLineAndAOneSecondFlushAreCheap()
    {
        DiagSession session = NewSession();
        session.Event("warmup");
        session.FlushNow();

        void WriteArLine(int i)
        {
            using (DiagSession.LineScope line = session.Line("ar"))
            {
                DiagJsonWriter w = line.W;
                w.Vec3("p", 0.0123 + i * 1e-4, 1.4567, -0.0345, 4);
                w.Quat("q", 0.01234, 0.70711, -0.01234, 0.70711, 5);
                w.Vec3("op", 0.1, 1.1176, -0.2, 4);
                w.Quat("g", 0.1, 0.2, 0.3, 0.9, 5);
                w.Vec3("a", 0.01, -0.98, 0.05, 4);
                w.Int("ts", 5);
                w.Int("vm", 0);
                w.Vec3("rp", 0.0321, 0.0012, -0.0456, 4);
            }
        }

        for (int i = 0; i < 2000; i++) WriteArLine(i);   // JIT + buffer growth
        session.FlushNow();

        const int lines = 20000;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < lines; i++) WriteArLine(i);
        watch.Stop();
        double microsPerLine = watch.Elapsed.TotalMilliseconds * 1000.0 / lines;
        session.FlushNow();

        // One second of typical AR-route data: 10 samples, a stat line, five logs.
        double worstFlushMs = 0;
        for (int round = 0; round < 50; round++)
        {
            for (int i = 0; i < 10; i++) WriteArLine(i);
            session.Event("stat_like", "fps", 30.0, "worst_ms", 41.2, "mem_mb", 512.3);
            for (int i = 0; i < 5; i++) session.Log('I', "[SeaDetector] score 0.87 round " + round + " line " + i, null);
            watch.Restart();
            session.FlushNow();
            watch.Stop();
            if (round > 0 && watch.Elapsed.TotalMilliseconds > worstFlushMs) worstFlushMs = watch.Elapsed.TotalMilliseconds;
        }

        Debug.Log($"[DiagCost] ar line append: {microsPerLine:F2} us; worst synchronous flush of 1 s of data: {worstFlushMs:F3} ms");
        Assert.Less(microsPerLine, 100.0, "appending an ar line must be microseconds");
        Assert.Less(worstFlushMs, 50.0, "a one-second flush must be far below a frame");
    }
}
