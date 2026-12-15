using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// <see cref="FileDownloadJob"/>'s resumable mode against a real HTTP peer — the
/// same approach as <see cref="JobUploadGuardTests"/> and for the same reason:
/// everything that can go wrong here lives between the job and the transport
/// (which header goes out, what the handler writes to the file, what a status
/// means for the bytes already on disk), and that is exactly what a job double
/// would replace. <see cref="LoopbackRangeServer"/> is a one-thread responder on
/// 127.0.0.1 that serves byte arrays, honours (or pointedly ignores)
/// <c>Range</c>, and can drop the connection mid-body. Nothing leaves the machine.
///
/// <para><b>The failure every test here is some face of:</b> a resumed download
/// that ends up the right length and the wrong content. <c>DownloadHandlerFile</c>
/// in append mode writes whatever body arrives onto the end of the partial — a
/// whole file from a server that ignored <c>Range</c>, a 503's HTML, a 416's
/// message — so "append and hope" silently corrupts the one thing the feature
/// exists to deliver, and only a hash at the very end would notice.</para>
///
/// <para>The non-resumable default is pinned too: it must be the job it always
/// was, byte for byte, since every job file already on a user's disk is one.</para>
/// </summary>
public class FileDownloadResumeTests
{
    string tempRoot;
    GameObject host;
    JobQueue queue;
    LoopbackRangeServer server;
    DiagController savedDiagController;
    JobResult? result;
    byte[] content;
    string dest;

    string Partial => dest + ".partial";

    [SetUp]
    public void SetUp()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "mv-resume-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        JobQueue.TestRootOverride = tempRoot;
        JobQueue.Instance = null;
        host = new GameObject("JobServices-resume-test");
        queue = host.AddComponent<JobQueue>();
        queue.IsOnlineOverride = () => true;

        // No recorder: the queue's Diag.Event calls are no-ops.
        savedDiagController = Diag.Controller;
        Diag.Controller = null;

        content = MakeContent(48 * 1024);
        server = new LoopbackRangeServer(content);
        dest = Path.Combine(tempRoot, "media", "file.bin");
        result = null;
    }

    [TearDown]
    public void TearDown()
    {
        server?.Dispose();
        if (host != null) UnityEngine.Object.DestroyImmediate(host);
        JobQueue.Instance = null;
        JobQueue.TestRootOverride = null;
        Diag.Controller = savedDiagController;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
        catch { }
    }

    // ---------- fixture helpers ----------

    /// <summary>Deterministic, non-repeating bytes: a prefix of this is never
    /// accidentally equal to some other slice of it.</summary>
    static byte[] MakeContent(int length)
    {
        var bytes = new byte[length];
        uint state = 0x9E3779B9;
        for (int i = 0; i < length; i++)
        {
            state = state * 1664525u + 1013904223u;
            bytes[i] = (byte)(state >> 24);
        }
        return bytes;
    }

    static string Sha256(byte[] bytes)
    {
        using (var sha = SHA256.Create())
        {
            var sb = new StringBuilder(64);
            foreach (byte b in sha.ComputeHash(bytes)) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    FileDownloadJob NewJob(bool resumable = true, bool knowsSize = true)
    {
        return new FileDownloadJob
        {
            Id = "download",
            Url = server.Url("/media/file.bin"),
            DestPath = dest,
            ExpectedSha256 = Sha256(content),
            Resumable = resumable,
            ExpectedBytes = resumable && knowsSize ? content.Length : 0,
        };
    }

    void WritePartial(byte[] bytes, int count)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest));
        var prefix = new byte[count];
        Array.Copy(bytes, prefix, count);
        File.WriteAllBytes(Partial, prefix);
    }

    /// <summary>Runs one attempt of <paramref name="job"/> outside the queue and
    /// leaves what it reported in <see cref="result"/>.</summary>
    IEnumerator Execute(Job job)
    {
        result = null;
        return Flatten(job.Execute(r => result = r));
    }

    /// <summary>Runs a coroutine and the coroutines it yields (Job.Send, the hash
    /// wait), one step per MoveNext.</summary>
    static IEnumerator Flatten(IEnumerator root)
    {
        var stack = new Stack<IEnumerator>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            IEnumerator top = stack.Peek();
            if (!top.MoveNext()) { stack.Pop(); continue; }
            if (top.Current is IEnumerator nested) stack.Push(nested);
            else yield return null;
        }
    }

    void AssertDownloaded(string because = null)
    {
        Assert.IsTrue(File.Exists(dest), "the destination exists" + (because != null ? " — " + because : ""));
        CollectionAssert.AreEqual(content, File.ReadAllBytes(dest), "and is the served file, byte for byte");
        Assert.IsFalse(File.Exists(Partial), "the .partial was renamed, not copied");
    }

    // ---------- 1. a fresh download ----------

    [UnityTest]
    public IEnumerator Resumable_AFreshDownloadSendsNoRangeAndFinalizesTheFile()
    {
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(1, server.Requests);
        Assert.IsNull(server.RangeOf(0), "nothing on disk, so nothing to resume from");
        AssertDownloaded();
    }

    // ---------- 2. resume ----------

    [UnityTest]
    public IEnumerator Resumable_APartialOnDiskIsContinuedWithARangeRequest()
    {
        const int have = 20000;
        WritePartial(content, have);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(1, server.Requests);
        Assert.AreEqual("bytes=" + have + "-", server.RangeOf(0));
        Assert.AreEqual(content.Length - have, server.BodyBytesSent, "only the missing tail crossed the wire");
        AssertDownloaded();
    }

    /// <summary>
    /// The island scenario end to end: the link drops mid-file, the bytes that
    /// arrived stay, and the next attempt asks for the rest.
    /// </summary>
    [UnityTest]
    public IEnumerator Resumable_ADroppedConnectionKeepsWhatArrivedAndTheNextAttemptResumes()
    {
        const int cutAt = 16000;
        server.DropAfter(cutAt);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result, "LastError: " + job.LastError);
        Assert.IsTrue(job.LastFailureWasNetwork,
            "a transfer cut short is the connection's fault: the gentle schedule, pulled forward when signal returns");
        Assert.IsFalse(File.Exists(dest), "an incomplete file never appears under the final name");
        Assert.IsTrue(File.Exists(Partial), "the bytes that arrived are kept");
        byte[] kept = File.ReadAllBytes(Partial);
        Assert.Greater(kept.Length, 0);
        Assert.LessOrEqual(kept.Length, cutAt);
        for (int i = 0; i < kept.Length; i++)
        {
            if (kept[i] != content[i]) Assert.Fail("the kept bytes are not a prefix of the file (first difference at " + i + ")");
        }

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(2, server.Requests);
        Assert.AreEqual("bytes=" + kept.Length + "-", server.RangeOf(1), "resumed from exactly what was on disk");
        AssertDownloaded();
    }

    // ---------- 3. a server that ignores Range ----------

    /// <summary>
    /// The silent-corruption case: asked for the tail, the server sends the whole
    /// file with a 200. Appended, that is prefix + whole file. The job must notice
    /// from the status alone and start over.
    /// </summary>
    [UnityTest]
    public IEnumerator Resumable_A200ToARangedRequestRestartsFromByteZero()
    {
        const int have = 20000;
        WritePartial(content, have);
        server.HonourRange = false;
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(2, server.Requests, "the ranged request, then one more from byte zero");
        Assert.AreEqual("bytes=" + have + "-", server.RangeOf(0));
        Assert.IsNull(server.RangeOf(1), "the second request asks for the whole file");
        AssertDownloaded("not prefix + whole file");
    }

    /// <summary>Without a known size or a hash nothing downstream would catch the
    /// doubled file — the status check has to be enough on its own.</summary>
    [UnityTest]
    public IEnumerator Resumable_A200ToARangedRequestIsCaughtEvenWithNoHashAndNoSize()
    {
        WritePartial(content, 20000);
        server.HonourRange = false;
        FileDownloadJob job = NewJob(knowsSize: false);
        job.ExpectedSha256 = null;

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        AssertDownloaded();
    }

    // ---------- 4. 416 and a partial that is already whole ----------

    [UnityTest]
    public IEnumerator Resumable_AWholePartialOfKnownSizeIsFinalizedWithoutARequest()
    {
        WritePartial(content, content.Length);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(0, server.Requests, "every byte is already here: the app died between the last one and the rename");
        AssertDownloaded();
    }

    [UnityTest]
    public IEnumerator Resumable_A416ForAWholePartialIsVerifiedAndFinalized()
    {
        WritePartial(content, content.Length);
        FileDownloadJob job = NewJob(knowsSize: false);

        yield return Execute(job);

        Assert.AreEqual(1, server.Requests);
        Assert.AreEqual("bytes=" + content.Length + "-", server.RangeOf(0));
        Assert.AreEqual(416, server.StatusOf(0), "precondition: the server did answer 416");
        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        AssertDownloaded("the 416's own body must not have been appended");
    }

    [UnityTest]
    public IEnumerator Resumable_A416ForAPartialThatIsNotTheFileDeletesItSoTheNextAttemptStartsClean()
    {
        // Right length, wrong bytes.
        WritePartial(Reverse(content), content.Length);
        FileDownloadJob job = NewJob(knowsSize: false);

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        StringAssert.StartsWith("sha256 mismatch", job.LastError);
        Assert.IsFalse(File.Exists(Partial));
        Assert.IsFalse(File.Exists(dest));

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.IsNull(server.RangeOf(1), "clean slate: no Range");
        AssertDownloaded();
    }

    [UnityTest]
    public IEnumerator Resumable_A416WithNothingToVerifyAgainstDiscardsThePartial()
    {
        WritePartial(content, content.Length);
        FileDownloadJob job = NewJob(knowsSize: false);
        job.ExpectedSha256 = null;

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result,
            "with no hash and no size there is no honest way to call the partial complete");
        Assert.IsFalse(job.LastFailureWasNetwork);
        Assert.IsFalse(File.Exists(Partial));
        Assert.IsFalse(File.Exists(dest));
    }

    // ---------- 5. hash mismatch ----------

    [UnityTest]
    public IEnumerator Resumable_AHashMismatchDeletesThePartialAndTheSecondOneIsPermanent()
    {
        FileDownloadJob job = NewJob();
        job.ExpectedSha256 = new string('a', 64);

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        StringAssert.StartsWith("sha256 mismatch", job.LastError);
        Assert.IsFalse(job.LastFailureWasNetwork, "the bytes arrived; this is not a connectivity problem");
        Assert.IsFalse(File.Exists(Partial),
            "a kept partial would be 'resumed' from its full length for ever");
        Assert.IsFalse(File.Exists(dest), "an unverified file never appears under the final name");
        Assert.AreEqual(1, job.ShaMismatches);

        yield return Execute(job);

        Assert.AreEqual(2, server.Requests, "the second attempt downloaded from byte zero");
        Assert.IsNull(server.RangeOf(1));
        Assert.AreEqual(JobResult.PermanentFailure, result,
            "two clean downloads that do not match: the hosted file is not the one described, " +
            "and retrying re-downloads all of it on every rung");
        Assert.IsFalse(File.Exists(Partial));
    }

    [UnityTest]
    public IEnumerator NonResumable_AHashMismatchStaysTransientAsItAlwaysWas()
    {
        FileDownloadJob job = NewJob(resumable: false);
        job.ExpectedSha256 = new string('a', 64);

        yield return Execute(job);
        Assert.AreEqual(JobResult.TransientFailure, result);
        yield return Execute(job);
        Assert.AreEqual(JobResult.TransientFailure, result);
        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result, "the default mode's behaviour is unchanged");
        Assert.IsFalse(File.Exists(dest));
    }

    // ---------- 6. an error body must not poison the partial ----------

    /// <summary>
    /// DownloadHandlerFile writes whatever body arrives. A 503 page appended to a
    /// good prefix makes the next attempt resume from a longer, wrong file.
    /// </summary>
    [UnityTest]
    public IEnumerator Resumable_AnErrorResponsesBodyIsNotAppendedToThePartial()
    {
        const int have = 20000;
        WritePartial(content, have);
        server.ForceStatus(503);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.IsFalse(job.LastFailureWasNetwork, "a server answered: the escalating schedule");
        Assert.AreEqual(have, new FileInfo(Partial).Length, "the partial is exactly what it was");

        server.ForceStatus(0);
        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual("bytes=" + have + "-", server.RangeOf(1), "and the good prefix was still usable");
        AssertDownloaded();
    }

    [UnityTest]
    public IEnumerator Resumable_AnErrorOnAFreshDownloadLeavesNoPartialToResumeFrom()
    {
        server.ForceStatus(503);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.IsFalse(File.Exists(Partial), "the error page is not the first bytes of the file");

        server.ForceStatus(0);
        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.IsNull(server.RangeOf(1));
        AssertDownloaded();
    }

    [UnityTest]
    public IEnumerator Resumable_A404IsAPermanentFailure()
    {
        server.ForceStatus(404);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.PermanentFailure, result);
        Assert.IsFalse(File.Exists(Partial));
        Assert.IsFalse(File.Exists(dest));
    }

    /// <summary>A partial longer than the file can never be a prefix of it.</summary>
    [UnityTest]
    public IEnumerator Resumable_APartialLongerThanTheFileIsDiscardedBeforeAsking()
    {
        WritePartial(MakeContent(content.Length + 500), content.Length + 500); // any bytes; only the length matters
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.IsNull(server.RangeOf(0), "started over rather than asking for bytes past the end");
        AssertDownloaded();
    }

    // ---------- 7. the default mode is the job it always was ----------

    [UnityTest]
    public IEnumerator NonResumable_AStalePartialIsOverwrittenAndNoRangeIsSent()
    {
        WritePartial(Reverse(content), 20000);
        FileDownloadJob job = NewJob(resumable: false);

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(1, server.Requests);
        Assert.IsNull(server.RangeOf(0), "the default mode never resumes");
        AssertDownloaded();
    }

    // ---------- 8. a large file is hashed off the main thread ----------

    [UnityTest]
    public IEnumerator Resumable_AFileOverTheThresholdIsVerifiedOnAWorkerThread()
    {
        content = MakeContent((int)FileDownloadJob.BackgroundHashThresholdBytes + 300 * 1024);
        server.Dispose();
        server = new LoopbackRangeServer(content);
        FileDownloadJob job = NewJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        AssertDownloaded();
    }

    // ---------- 9. pure helpers ----------

    [Test]
    public void TheHardCapIsTenMinutesAndGrowsWithWhatIsLeftToFetch()
    {
        Assert.AreEqual(600f, FileDownloadJob.HardCapSecondsFor(0), "unknown size");
        Assert.AreEqual(600f, FileDownloadJob.HardCapSecondsFor(-5));
        Assert.AreEqual(600f, FileDownloadJob.HardCapSecondsFor(2 * 1024 * 1024), "a photo");
        Assert.AreEqual(600f, FileDownloadJob.HardCapSecondsFor(600L * 4096), "the crossover");

        // 120 MB at 10 kB/s is ~3.4 hours; a flat ten minutes would restart it for ever.
        long video = 120L * 1024 * 1024;
        Assert.Greater(FileDownloadJob.HardCapSecondsFor(video), video / 10240f);
        Assert.AreEqual(video / 4096f, FileDownloadJob.HardCapSecondsFor(video), 1f);

        float extreme = FileDownloadJob.HardCapSecondsFor(long.MaxValue);
        Assert.IsFalse(float.IsInfinity(extreme) || float.IsNaN(extreme));
    }

    [Test]
    public void ContentRangeMustStartAtTheOffsetThatWasAskedFor()
    {
        Assert.IsTrue(FileDownloadJob.ContentRangeStartsAt("bytes 1000-4999/5000", 1000));
        Assert.IsTrue(FileDownloadJob.ContentRangeStartsAt("  Bytes 1000-4999/*  ", 1000));
        Assert.IsTrue(FileDownloadJob.ContentRangeStartsAt("bytes 0-9/10", 0));

        Assert.IsFalse(FileDownloadJob.ContentRangeStartsAt("bytes 0-4999/5000", 1000), "the whole file, labelled as a range");
        Assert.IsFalse(FileDownloadJob.ContentRangeStartsAt("bytes 100-4999/5000", 1000));
        Assert.IsFalse(FileDownloadJob.ContentRangeStartsAt("bytes */5000", 1000), "the 416 form");
        Assert.IsFalse(FileDownloadJob.ContentRangeStartsAt(null, 1000), "no header is not a yes");
        Assert.IsFalse(FileDownloadJob.ContentRangeStartsAt("", 1000));
        Assert.IsFalse(FileDownloadJob.ContentRangeStartsAt("items 1000-4999/5000", 1000));
    }

    // ---------- 10. persistence: add-only ----------

    /// <summary>The exact payload the shipped build writes — three fields. A job
    /// queued by it must load as the non-resumable, priority-0 job it was.</summary>
    [Test]
    public void AJobFileFromBeforeResumeExistedStillDeserializes()
    {
        const string oldPayload =
            "{\"url\":\"https://cdn.example.com/a.jpg\",\"destPath\":\"/data/a.jpg\",\"expectedSha256\":\"abc123\"}";
        var job = new FileDownloadJob();

        job.DeserializeData(oldPayload);

        Assert.AreEqual("https://cdn.example.com/a.jpg", job.Url);
        Assert.AreEqual("/data/a.jpg", job.DestPath);
        Assert.AreEqual("abc123", job.ExpectedSha256);
        Assert.IsFalse(job.Resumable);
        Assert.AreEqual(0L, job.ExpectedBytes);
        Assert.AreEqual(0, job.QueuePriority);
        Assert.AreEqual(0, job.Priority, "still among the jobs a user is waiting on");
        Assert.IsNull(job.Owner);
        Assert.AreEqual(0, job.ShaMismatches);
    }

    [Test]
    public void AnOldEnvelopeOnDiskLoadsThroughTheQueue()
    {
        queue.EnsureInitialized();
        var envelope = new JobEnvelope
        {
            type = "FileDownload",
            id = "old-job",
            attemptCount = 0,
            nextAttemptAtUtcTicks = DateTime.UtcNow.Ticks,
            createdAtUtcTicks = DateTime.UtcNow.Ticks,
            data = "{\"url\":\"https://cdn.example.com/a.jpg\",\"destPath\":\"/data/a.jpg\",\"expectedSha256\":\"abc123\"}",
        };
        File.WriteAllText(Path.Combine(queue.PendingDirForTests, "old-job.json"), JsonUtility.ToJson(envelope));

        queue.LoadPendingFromDisk();

        Assert.AreEqual(1, queue.PendingCount);
        var job = queue.ListPending(FileDownloadJob.JobType)[0].Snapshot<FileDownloadJob>();
        Assert.IsNotNull(job);
        Assert.AreEqual("/data/a.jpg", job.DestPath);
        Assert.IsFalse(job.Resumable);
        Assert.AreEqual(0, job.Priority);
    }

    [Test]
    public void TheNewFieldsRoundTrip()
    {
        var original = new FileDownloadJob
        {
            Url = "https://cdn.example.com/v.mp4",
            DestPath = "/data/v.mp4",
            ExpectedSha256 = new string('b', 64),
            Resumable = true,
            ExpectedBytes = 5L * 1024 * 1024 * 1024, // past int range on purpose
            QueuePriority = -5,
            Owner = "article-media",
            ShaMismatches = 1,
        };
        var copy = new FileDownloadJob();

        copy.DeserializeData(original.SerializeData());

        Assert.IsTrue(copy.Resumable);
        Assert.AreEqual(original.ExpectedBytes, copy.ExpectedBytes);
        Assert.AreEqual(-5, copy.Priority);
        Assert.AreEqual("article-media", copy.Owner);
        Assert.AreEqual(1, copy.ShaMismatches);
    }

    /// <summary>The slot these downloads are meant for: under everything a user is
    /// waiting on, over the diagnostics backlog.</summary>
    [Test]
    public void AQueuePriorityBetweenUserJobsAndDiagnosticsOrdersAsIntended()
    {
        var download = new FileDownloadJob { QueuePriority = -5 };

        Assert.Less(download.Priority, new ReportSightingJob().Priority);
        Assert.Less(download.Priority, new HttpPostJob().Priority);
        Assert.Greater(download.Priority, new DiagnosticsUploadJob().Priority);
    }

    // ---------- 11. the queue's two per-owner operations ----------

    [UnityTest]
    public IEnumerator PurgeFailed_WithAPredicateRemovesOnlyTheMatchingOwnersJobs()
    {
        server.ForceStatus(404);
        var mine = NewJob();
        mine.Id = "mine";
        mine.Owner = "article-media";
        var theirs = NewJob();
        theirs.Id = "theirs";
        theirs.DestPath = Path.Combine(tempRoot, "other", "file.bin");
        theirs.Owner = null;
        Assert.IsTrue(queue.Enqueue(mine));
        Assert.IsTrue(queue.Enqueue(theirs));
        yield return queue.RunOnceForTests();
        yield return queue.RunOnceForTests();
        Assert.AreEqual(2, queue.ListFailed(FileDownloadJob.JobType).Count, "precondition: both were given up on");

        int removed = queue.PurgeFailed<FileDownloadJob>(job => job.Owner == "article-media");

        Assert.AreEqual(1, removed);
        var left = queue.ListFailed(FileDownloadJob.JobType);
        Assert.AreEqual(1, left.Count);
        Assert.AreEqual("theirs", left[0].Id, "another feature's failed download is not this one's to delete");
    }

    [Test]
    public void CancelPending_WithdrawsTheMatchingJobsFromMemoryAndDisk()
    {
        var stale = NewJob();
        stale.Id = "stale";
        stale.Owner = "article-media";
        var kept = NewJob();
        kept.Id = "kept";
        kept.Owner = "article-media";
        kept.DestPath = Path.Combine(tempRoot, "media", "kept.bin");
        Assert.IsTrue(queue.Enqueue(stale));
        Assert.IsTrue(queue.Enqueue(kept));

        int removed = queue.CancelPending<FileDownloadJob>(job => job.DestPath == dest);

        Assert.AreEqual(1, removed);
        Assert.AreEqual(1, queue.PendingCount);
        Assert.AreEqual("kept", queue.ListPending()[0].Id);
        Assert.IsFalse(File.Exists(Path.Combine(queue.PendingDirForTests, "stale.json")),
            "or the next launch would load it straight back");
        Assert.IsTrue(File.Exists(Path.Combine(queue.PendingDirForTests, "kept.json")));
    }

    static byte[] Reverse(byte[] bytes)
    {
        var copy = (byte[])bytes.Clone();
        Array.Reverse(copy);
        return copy;
    }
}
