using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MergulhoVirtual.UI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// <see cref="UiServiceAdapters.ArticleMediaAdapter"/> — the articles' downloadable
/// photos and videos — over a real <see cref="JobQueue"/> on a temp directory.
///
/// <para>Three things are pinned here, and none of them shows on a screen:</para>
/// <list type="number">
/// <item><b>The disk is the state.</b> "Downloaded" is a file existing under its
/// hash, so every state below is produced by putting files and jobs where a real
/// run would leave them — never by setting a flag.</item>
/// <item><b>What it enqueues.</b> One resumable, low-priority, owner-tagged job per
/// missing file, photos before videos and small before large, never twice — and
/// after a download was given up on, asking again re-queues ITS failures and
/// leaves another feature's alone.</item>
/// <item><b>Who owns a decoded photo.</b> Decoded once, on request, cached, and
/// destroyed on release — including one whose decode was still in flight.</item>
/// </list>
///
/// <para>Most tests never run a job: what the adapter must get right is what it
/// puts in the queue and what it reads back. The two that do run them go through
/// <see cref="LoopbackRangeServer"/>.</para>
/// </summary>
public class ArticleMediaAdapterTests
{
    string tempRoot;
    string mediaRoot;
    GameObject host;
    JobQueue queue;
    LoopbackRangeServer server;
    DiagController savedDiagController;
    FakeDecoder decoder;
    UiServiceAdapters.ArticleMediaAdapter adapter;
    int changes;

    static readonly byte[] PhotoA = Bytes(3000, 1);
    static readonly byte[] PhotoB = Bytes(1200, 2);
    static readonly byte[] ClipSmall = Bytes(9000, 3);
    static readonly byte[] ClipBig = Bytes(20000, 4);

    [SetUp]
    public void SetUp()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "mv-article-media-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        mediaRoot = Path.Combine(tempRoot, "article_media");
        JobQueue.TestRootOverride = tempRoot;
        JobQueue.Instance = null;
        host = new GameObject("JobServices-article-media-test");
        queue = host.AddComponent<JobQueue>();
        queue.IsOnlineOverride = () => true;

        savedDiagController = Diag.Controller;
        Diag.Controller = null;

        server = new LoopbackRangeServer(new byte[0]);
        server.Add("/images/a.jpg", PhotoA);
        server.Add("/images/b.png", PhotoB);
        server.Add("/videos/small.mp4", ClipSmall);
        server.Add("/videos/big.mp4", ClipBig);

        decoder = new FakeDecoder();
        changes = 0;
    }

    [TearDown]
    public void TearDown()
    {
        adapter?.Dispose();
        adapter = null;
        decoder?.DestroyAll();
        server?.Dispose();
        if (host != null) UnityEngine.Object.DestroyImmediate(host);
        JobQueue.Instance = null;
        JobQueue.TestRootOverride = null;
        Diag.Controller = savedDiagController;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
        catch { }
    }

    // ---------- fixture helpers ----------

    static byte[] Bytes(int length, uint seed)
    {
        var bytes = new byte[length];
        uint state = seed * 2654435761u + 1;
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

    ArticleMediaEntry Entry(string id, ArticleMediaKind kind, string path, byte[] content) =>
        new ArticleMediaEntry
        {
            Id = id,
            Kind = kind,
            Url = server.Url(path),
            Sha256 = Sha256(content),
            Bytes = content.Length,
            Extension = Path.GetExtension(path),
        };

    /// <summary>Two photos and two clips, deliberately listed in the WRONG order for
    /// downloading: big clip first, then the larger photo.</summary>
    List<ArticleMediaEntry> FourFiles() => new List<ArticleMediaEntry>
    {
        Entry("big.mp4", ArticleMediaKind.Video, "/videos/big.mp4", ClipBig),
        Entry("a.jpg", ArticleMediaKind.Image, "/images/a.jpg", PhotoA),
        Entry("small.mp4", ArticleMediaKind.Video, "/videos/small.mp4", ClipSmall),
        Entry("b.png", ArticleMediaKind.Image, "/images/b.png", PhotoB),
    };

    UiServiceAdapters.ArticleMediaAdapter Build(IReadOnlyList<ArticleMediaEntry> media)
    {
        adapter?.Dispose();
        adapter = new UiServiceAdapters.ArticleMediaAdapter(media, mediaRoot, queue, decoder);
        adapter.Changed += () => changes++;
        return adapter;
    }

    string PathOf(ArticleMediaEntry entry) => Path.Combine(mediaRoot, entry.Sha256 + entry.Extension);

    /// <summary>Puts a file where a finished, verified download leaves it.</summary>
    void PutOnDisk(ArticleMediaEntry entry, byte[] content)
    {
        Directory.CreateDirectory(mediaRoot);
        File.WriteAllBytes(PathOf(entry), content);
    }

    List<FileDownloadJob> QueuedDownloads()
    {
        var jobs = new List<FileDownloadJob>();
        foreach (var record in queue.ListPending(FileDownloadJob.JobType))
            jobs.Add(record.Snapshot<FileDownloadJob>());
        return jobs;
    }

    /// <summary>Runs queued jobs until the queue is empty or stops making progress.</summary>
    IEnumerator Drain()
    {
        for (int guard = 0; guard < 20 && queue.PendingCount > 0; guard++)
        {
            foreach (var job in queue.PendingForTests) job.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(-1);
            yield return queue.RunOnceForTests();
        }
    }

    // ---------- 1. the snapshot, from the disk ----------

    [Test]
    public void ALibraryWithNoMediaHasNothingToDownload()
    {
        Build(new List<ArticleMediaEntry>());

        Assert.AreEqual(ArticleMediaState.NothingToDownload, adapter.Status.State);
        Assert.IsFalse(adapter.Status.HasMedia, "the download surface is not drawn at all");

        adapter.DownloadAll();

        Assert.AreEqual(0, queue.PendingCount);
        Assert.AreEqual(0, changes);
    }

    [Test]
    public void ANullMediaListIsTheSameAsAnEmptyOne()
    {
        Build(null);

        Assert.AreEqual(ArticleMediaState.NothingToDownload, adapter.Status.State);
    }

    [Test]
    public void AFreshInstallIsNotStartedAndNothingIsFetched()
    {
        var files = FourFiles();

        Build(files);

        var status = adapter.Status;
        Assert.AreEqual(ArticleMediaState.NotStarted, status.State);
        Assert.AreEqual(4, status.TotalCount);
        Assert.AreEqual(4, status.RemainingCount);
        Assert.AreEqual(PhotoA.Length + PhotoB.Length + ClipSmall.Length + ClipBig.Length, status.TotalBytes);
        Assert.AreEqual(0, status.DownloadedBytes);
        Assert.AreEqual(status.TotalBytes, status.RemainingBytes);
        Assert.IsFalse(status.IsActive);
        Assert.AreEqual(0, queue.PendingCount, "constructing the service downloads nothing");
        Assert.AreEqual(0, server.Requests);
        Assert.IsFalse(adapter.IsAvailable("a.jpg"));
        Assert.IsNull(adapter.LocalPath("a.jpg"));
    }

    [Test]
    public void AFileOnDiskUnderItsHashIsAvailable()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);

        Build(files);

        Assert.IsTrue(adapter.IsAvailable("a.jpg"));
        Assert.AreEqual(PathOf(files[1]), adapter.LocalPath("a.jpg"));
        Assert.IsFalse(adapter.IsAvailable("b.png"));
        Assert.AreEqual(3, adapter.Status.RemainingCount);
        Assert.AreEqual(PhotoA.Length, adapter.Status.DownloadedBytes);
        Assert.AreEqual(ArticleMediaState.NotStarted, adapter.Status.State,
            "some files in, nothing queued and nothing failed: the rest simply has not been asked for");
    }

    [Test]
    public void EverythingOnDiskIsComplete()
    {
        var files = FourFiles();
        PutOnDisk(files[0], ClipBig);
        PutOnDisk(files[1], PhotoA);
        PutOnDisk(files[2], ClipSmall);
        PutOnDisk(files[3], PhotoB);

        Build(files);

        Assert.AreEqual(ArticleMediaState.Complete, adapter.Status.State);
        Assert.AreEqual(0, adapter.Status.RemainingCount);
        Assert.AreEqual(adapter.Status.TotalBytes, adapter.Status.DownloadedBytes);
        Assert.AreEqual(1f, adapter.Status.Fraction);

        adapter.DownloadAll();

        Assert.AreEqual(0, queue.PendingCount, "nothing is missing, so nothing is queued");
    }

    [Test]
    public void UnknownAndBlankIdsAreSimplyNotAvailable()
    {
        Build(FourFiles());

        Assert.IsFalse(adapter.IsAvailable(null));
        Assert.IsFalse(adapter.IsAvailable(""));
        Assert.IsFalse(adapter.IsAvailable("nao-existe.jpg"));
        Assert.IsNull(adapter.LocalPath("nao-existe.jpg"));
        Assert.IsNull(adapter.Image("nao-existe.jpg"));
        Assert.IsNull(adapter.Image(null));
    }

    // ---------- 2. what DownloadAll enqueues ----------

    [Test]
    public void DownloadAll_QueuesOneResumableLowPriorityJobPerMissingFile()
    {
        var files = FourFiles();
        Build(files);

        adapter.DownloadAll();

        var jobs = QueuedDownloads();
        Assert.AreEqual(4, jobs.Count);
        foreach (var job in jobs)
        {
            Assert.IsTrue(job.Resumable, "a video on an island connection has to be able to continue");
            Assert.AreEqual(UiServiceAdapters.ArticleMediaAdapter.JobPriority, job.Priority);
            Assert.AreEqual(UiServiceAdapters.ArticleMediaAdapter.OwnerTag, job.Owner);
            Assert.IsTrue(job.DestPath.StartsWith(mediaRoot, StringComparison.Ordinal));
        }

        var photo = jobs.Find(j => j.Url == files[1].Url);
        Assert.AreEqual(PathOf(files[1]), photo.DestPath, "stored under its hash, with its extension");
        Assert.AreEqual(files[1].Sha256, photo.ExpectedSha256);
        Assert.AreEqual(PhotoA.Length, photo.ExpectedBytes);

        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State);
        Assert.IsTrue(adapter.Status.IsActive);
        Assert.AreEqual(1, changes, "one change for the whole batch");
        Assert.AreEqual(0, server.Requests, "queued, not fetched: the call returns at once");
    }

    [Test]
    public void DownloadAll_QueuesPhotosBeforeVideosAndSmallBeforeLarge()
    {
        var files = FourFiles();
        Build(files);

        adapter.DownloadAll();

        var jobs = QueuedDownloads(); // ListPending is FIFO
        Assert.AreEqual(server.Url("/images/b.png"), jobs[0].Url, "the smaller photo");
        Assert.AreEqual(server.Url("/images/a.jpg"), jobs[1].Url);
        Assert.AreEqual(server.Url("/videos/small.mp4"), jobs[2].Url, "videos only after every photo");
        Assert.AreEqual(server.Url("/videos/big.mp4"), jobs[3].Url);
    }

    [Test]
    public void TheJobsSitBelowUserJobsAndAboveDiagnostics()
    {
        Assert.Less(UiServiceAdapters.ArticleMediaAdapter.JobPriority, new ReportSightingJob().Priority,
            "a sighting upload must never wait behind a video");
        Assert.Greater(UiServiceAdapters.ArticleMediaAdapter.JobPriority, new DiagnosticsUploadJob().Priority);
    }

    [Test]
    public void DownloadAll_CalledAgainWhileQueuedAddsNothing()
    {
        Build(FourFiles());
        adapter.DownloadAll();
        changes = 0;

        adapter.DownloadAll();
        adapter.DownloadAll();

        Assert.AreEqual(4, queue.PendingCount);
        Assert.AreEqual(0, changes, "nothing changed, so nothing is announced");
    }

    [Test]
    public void DownloadAll_SkipsWhatIsAlreadyOnThePhone()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        PutOnDisk(files[0], ClipBig);
        Build(files);

        adapter.DownloadAll();

        var jobs = QueuedDownloads();
        Assert.AreEqual(2, jobs.Count);
        Assert.AreEqual(server.Url("/images/b.png"), jobs[0].Url);
        Assert.AreEqual(server.Url("/videos/small.mp4"), jobs[1].Url);
    }

    [Test]
    public void TwoIdsNamingTheSameBytesAreOneFileAndOneJob()
    {
        var files = new List<ArticleMediaEntry>
        {
            Entry("capa.jpg", ArticleMediaKind.Image, "/images/a.jpg", PhotoA),
            Entry("a-mesma-foto.jpg", ArticleMediaKind.Image, "/images/a.jpg", PhotoA),
        };
        Build(files);

        Assert.AreEqual(1, adapter.Status.TotalCount);
        Assert.AreEqual(PhotoA.Length, adapter.Status.TotalBytes, "the bytes are counted once");

        adapter.DownloadAll();

        Assert.AreEqual(1, queue.PendingCount);

        PutOnDisk(files[0], PhotoA);
        adapter.Refresh();

        Assert.IsTrue(adapter.IsAvailable("capa.jpg"));
        Assert.IsTrue(adapter.IsAvailable("a-mesma-foto.jpg"), "both ids resolve to the one file");
    }

    [Test]
    public void DownloadAll_DoesNotThrowWhenTheQueueIsFull()
    {
        queue.maxQueueSize = 2;
        Build(FourFiles());
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*max queue size.*"));
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*did not take every download.*"));

        Assert.DoesNotThrow(() => adapter.DownloadAll());

        Assert.AreEqual(2, queue.PendingCount, "what fitted is queued; the rest can be asked for again");
        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State);
    }

    // ---------- 3. progress ----------

    [Test]
    public void ProgressCountsWhatHasArrivedOfAFileStillInFlight()
    {
        var files = FourFiles();
        PutOnDisk(files[3], PhotoB);
        Build(files);
        adapter.DownloadAll();
        changes = 0;

        // 5000 of the big clip's 20000 bytes have landed in its .partial.
        File.WriteAllBytes(PathOf(files[0]) + ".partial", new byte[5000]);
        adapter.Refresh();

        Assert.AreEqual(PhotoB.Length + 5000, adapter.Status.DownloadedBytes);
        Assert.AreEqual(3, adapter.Status.RemainingCount, "a partial is progress, not a finished file");
        Assert.IsFalse(adapter.IsAvailable("big.mp4"));
        Assert.AreEqual(1, changes, "the poll found the bytes moved");

        adapter.Refresh();

        Assert.AreEqual(1, changes, "and an unchanged snapshot raises nothing");
    }

    [Test]
    public void AWholePartialNotYetVerifiedIsNotMoreThanTheFile()
    {
        var files = FourFiles();
        Build(files);
        adapter.DownloadAll();

        Directory.CreateDirectory(mediaRoot);
        File.WriteAllBytes(PathOf(files[0]) + ".partial", new byte[ClipBig.Length + 4000]);
        adapter.Refresh();

        Assert.AreEqual(ClipBig.Length, adapter.Status.DownloadedBytes, "clamped to the file's own size");
        Assert.LessOrEqual(adapter.Status.DownloadedBytes, adapter.Status.TotalBytes);
    }

    // ---------- 4. the state, from the queue ----------

    [Test]
    public void OfflineIsWaitingForNetworkAndComingBackIsDownloading()
    {
        bool online = true;
        queue.IsOnlineOverride = () => online;
        Build(FourFiles());
        adapter.DownloadAll();
        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State);
        changes = 0;

        online = false;
        adapter.Refresh();

        Assert.AreEqual(ArticleMediaState.WaitingForNetwork, adapter.Status.State);
        Assert.IsTrue(adapter.Status.IsActive, "still queued, so a visible view still polls");
        Assert.AreEqual(1, changes);

        online = true;
        adapter.Refresh();

        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State);
    }

    /// <summary>
    /// The near-offline case the interface check cannot see: a captive portal, a
    /// dead uplink. Every job has collected a connection error and is parked.
    /// </summary>
    [Test]
    public void EveryJobParkedOnANetworkBackoffIsWaitingForNetwork()
    {
        Build(FourFiles());
        adapter.DownloadAll();
        foreach (var job in queue.PendingForTests)
        {
            job.AttemptCount = 1;
            job.LastFailureWasNetwork = true;
            job.NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(2);
        }

        adapter.Refresh();

        Assert.AreEqual(ArticleMediaState.WaitingForNetwork, adapter.Status.State);

        // One of them comes due: with a single execution slot it is running or about to.
        queue.PendingForTests[0].NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(-1);
        adapter.Refresh();

        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State);
    }

    [Test]
    public void JobsParkedOnAServerErrorAreNotAConnectionProblem()
    {
        Build(FourFiles());
        adapter.DownloadAll();
        foreach (var job in queue.PendingForTests)
        {
            job.AttemptCount = 1;
            job.LastFailureWasNetwork = false; // a 503
            job.NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(10);
        }

        adapter.Refresh();

        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State,
            "telling the user to check their connection would be wrong; it retries by itself");
    }

    // ---------- 5. end to end, through the queue ----------

    [UnityTest]
    public IEnumerator TheQueuedJobsDownloadVerifyAndTheStateBecomesComplete()
    {
        var files = FourFiles();
        Build(files);
        adapter.DownloadAll();
        changes = 0;

        yield return Drain();

        Assert.AreEqual(0, queue.PendingCount);
        Assert.AreEqual(4, server.Requests);
        Assert.AreEqual("/images/b.png", server.PathOf(0), "fetched in the order they were queued");
        Assert.AreEqual("/videos/big.mp4", server.PathOf(3));
        Assert.AreEqual(ArticleMediaState.Complete, adapter.Status.State);
        Assert.AreEqual(4, changes, "one change per file landing — what swaps a placeholder for its photo");
        Assert.IsTrue(adapter.IsAvailable("big.mp4"));
        CollectionAssert.AreEqual(ClipBig, File.ReadAllBytes(adapter.LocalPath("big.mp4")));
        CollectionAssert.AreEqual(PhotoA, File.ReadAllBytes(adapter.LocalPath("a.jpg")));
        Assert.AreEqual(0, Directory.GetFiles(mediaRoot, "*.partial").Length);
    }

    [UnityTest]
    public IEnumerator AGivenUpDownloadIsIncompleteAndAskingAgainRequeuesOnlyOurFailures()
    {
        var files = FourFiles();
        PutOnDisk(files[0], ClipBig);
        PutOnDisk(files[2], ClipSmall);
        PutOnDisk(files[3], PhotoB);
        Build(files);

        // Another feature's download, also about to 404.
        var theirs = new FileDownloadJob
        {
            Id = "theirs",
            Url = server.Url("/elsewhere.bin"),
            DestPath = Path.Combine(tempRoot, "elsewhere", "file.bin"),
        };
        Assert.IsTrue(queue.Enqueue(theirs));

        server.ForceStatus(404);
        adapter.DownloadAll();
        yield return Drain();

        Assert.AreEqual(0, queue.PendingCount);
        Assert.AreEqual(2, queue.ListFailed(FileDownloadJob.JobType).Count, "precondition: both were given up on");
        Assert.AreEqual(ArticleMediaState.Incomplete, adapter.Status.State);
        Assert.IsFalse(adapter.Status.IsActive, "nothing is queued: no polling, and a retry is the user's call");

        server.ForceStatus(0);
        adapter.DownloadAll();

        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State);
        Assert.AreEqual(1, queue.PendingCount, "re-queued");
        var failed = queue.ListFailed(FileDownloadJob.JobType);
        Assert.AreEqual(1, failed.Count);
        Assert.AreEqual("theirs", failed[0].Id, "another feature's failed download is not this one's to delete");

        yield return Drain();

        Assert.AreEqual(ArticleMediaState.Complete, adapter.Status.State);
    }

    // ---------- 6. across a restart ----------

    [Test]
    public void ADownloadQueuedByAPreviousRunIsStillQueuedAfterARestart()
    {
        var files = FourFiles();
        Build(files);
        adapter.DownloadAll();
        adapter.Dispose();
        adapter = null;

        // A new process: a new queue component over the same directory, and a new
        // adapter that is handed nothing but the media table.
        UnityEngine.Object.DestroyImmediate(host);
        JobQueue.Instance = null;
        host = new GameObject("JobServices-article-media-test-2");
        queue = host.AddComponent<JobQueue>();
        queue.IsOnlineOverride = () => true;

        Build(files);

        Assert.AreEqual(4, queue.PendingCount, "constructing the adapter loaded the queue from disk");
        Assert.AreEqual(ArticleMediaState.Downloading, adapter.Status.State,
            "an interrupted download resumes on launch, not on the next visit to the screen");
        Assert.IsTrue(QueuedDownloads()[0].Resumable);
    }

    // ---------- 7. the sweep at construction ----------

    [Test]
    public void ConstructionRemovesFilesNoCurrentEntryNames()
    {
        var files = FourFiles();
        Directory.CreateDirectory(mediaRoot);
        PutOnDisk(files[1], PhotoA);
        string currentPartial = PathOf(files[0]) + ".partial";
        File.WriteAllBytes(currentPartial, new byte[100]);
        string orphan = Path.Combine(mediaRoot, new string('9', 64) + ".jpg");
        string orphanPartial = Path.Combine(mediaRoot, new string('8', 64) + ".mp4.partial");
        File.WriteAllBytes(orphan, new byte[10]);
        File.WriteAllBytes(orphanPartial, new byte[10]);

        Build(files);

        Assert.IsFalse(File.Exists(orphan), "a photo an update replaced is storage nobody will read again");
        Assert.IsFalse(File.Exists(orphanPartial), "nor will anything resume a download of content that is gone");
        Assert.IsTrue(File.Exists(PathOf(files[1])), "a current file stays");
        Assert.IsTrue(File.Exists(currentPartial), "and so does a partial a current entry will resume");
        Assert.AreEqual(100, adapter.Status.DownloadedBytes - PhotoA.Length);
    }

    [Test]
    public void ConstructionWithdrawsOurQueuedDownloadsOfContentThatIsGone()
    {
        var stale = new FileDownloadJob
        {
            Id = "stale",
            Url = server.Url("/videos/old.mp4"),
            DestPath = Path.Combine(mediaRoot, new string('7', 64) + ".mp4"),
            Resumable = true,
            Owner = UiServiceAdapters.ArticleMediaAdapter.OwnerTag,
        };
        var theirs = new FileDownloadJob
        {
            Id = "theirs",
            Url = server.Url("/elsewhere.bin"),
            DestPath = Path.Combine(tempRoot, "elsewhere", "file.bin"),
        };
        Assert.IsTrue(queue.Enqueue(stale));
        Assert.IsTrue(queue.Enqueue(theirs));

        Build(FourFiles());

        var left = queue.ListPending();
        Assert.AreEqual(1, left.Count, "the video the app no longer references is not downloaded after all");
        Assert.AreEqual("theirs", left[0].Id, "another feature's job is untouched");
        Assert.AreEqual(ArticleMediaState.NotStarted, adapter.Status.State);
    }

    // ---------- 8. photos ----------

    [Test]
    public void Image_IsNullAndStartsNothingForAFileThatIsNotOnThePhone()
    {
        Build(FourFiles());

        Assert.IsNull(adapter.Image("a.jpg"));
        Assert.AreEqual(0, decoder.Paths.Count, "there is no file to decode");
    }

    [Test]
    public void Image_DecodesOnceOffTheCallAndRaisesChangedWhenItIsIn()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        Build(files);

        Assert.IsNull(adapter.Image("a.jpg"), "not ready yet: the caller draws its stand-in");
        Assert.IsNull(adapter.Image("a.jpg"));
        Assert.AreEqual(1, decoder.Paths.Count, "asking again while it decodes does not start a second decode");
        Assert.AreEqual(PathOf(files[1]), decoder.Paths[0]);
        Assert.AreEqual(0, changes);

        decoder.CompleteAll();

        Assert.AreEqual(1, changes, "the cue to ask again");
        var texture = adapter.Image("a.jpg");
        Assert.IsNotNull(texture);
        Assert.AreSame(decoder.Made[0], texture);
        Assert.AreSame(texture, adapter.Image("a.jpg"), "cached");
        Assert.AreEqual(1, decoder.Paths.Count);
    }

    [Test]
    public void Image_FromADecoderThatAnswersAtOnceIsReturnedWithoutReentering()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        decoder.Synchronous = true;
        Build(files);

        var texture = adapter.Image("a.jpg");

        Assert.IsNotNull(texture, "handed straight back");
        Assert.AreEqual(0, changes, "raising Changed from inside the caller's own request would re-enter its render");
    }

    [Test]
    public void Image_IsNullForAVideo()
    {
        var files = FourFiles();
        PutOnDisk(files[0], ClipBig);
        Build(files);

        Assert.IsNull(adapter.Image("big.mp4"));
        Assert.AreEqual(0, decoder.Paths.Count, "a clip is never handed to the image decoder");
    }

    [Test]
    public void Image_AFileThatWillNotDecodeIsNotRetriedOnEveryRepaint()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        decoder.Fail = true;
        Build(files);

        adapter.Image("a.jpg");
        decoder.CompleteAll();
        Assert.IsNull(adapter.Image("a.jpg"));
        Assert.IsNull(adapter.Image("a.jpg"));

        Assert.AreEqual(1, decoder.Paths.Count);
        Assert.AreEqual(0, changes, "nothing to repaint");

        adapter.ReleaseImages();
        adapter.Image("a.jpg");

        Assert.AreEqual(2, decoder.Paths.Count, "a release forgets the failure, so re-entering the screen tries again");
    }

    [Test]
    public void ReleaseImages_DestroysTheTexturesAndTheNextRequestDecodesAgain()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        PutOnDisk(files[3], PhotoB);
        Build(files);
        adapter.Image("a.jpg");
        adapter.Image("b.png");
        decoder.CompleteAll();
        Texture2D a = adapter.Image("a.jpg");
        Texture2D b = adapter.Image("b.png");
        Assert.IsNotNull(a);
        Assert.IsNotNull(b);
        changes = 0;

        adapter.ReleaseImages();

        Assert.IsTrue(a == null, "destroyed: a decoded photo is several megabytes of memory nobody else frees");
        Assert.IsTrue(b == null);
        Assert.AreEqual(1, changes);
        Assert.IsNull(adapter.Image("a.jpg"), "decoding again, not handing back a dead texture");
        Assert.AreEqual(3, decoder.Paths.Count);

        adapter.ReleaseImages();
    }

    [Test]
    public void ReleaseImages_WithNothingHeldRaisesNothing()
    {
        Build(FourFiles());

        adapter.ReleaseImages();

        Assert.AreEqual(0, changes);
    }

    /// <summary>The screen left while a photo was still decoding. The texture that
    /// arrives afterwards has no owner — nobody will ask for it and nobody will
    /// release it — so it must not be kept.</summary>
    [Test]
    public void ADecodeThatFinishesAfterTheReleaseIsDestroyedNotCached()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        Build(files);
        adapter.Image("a.jpg");

        adapter.ReleaseImages();
        decoder.CompleteAll();

        Assert.AreEqual(1, decoder.Made.Count);
        Assert.IsTrue(decoder.Made[0] == null, "destroyed on arrival");
        Assert.AreEqual(0, changes);
        Assert.IsNull(adapter.Image("a.jpg"), "and a fresh request starts a fresh decode");
        Assert.AreEqual(2, decoder.Paths.Count);
    }

    [Test]
    public void Dispose_DestroysWhatIsHeldAndUnhooksFromTheQueue()
    {
        var files = FourFiles();
        PutOnDisk(files[1], PhotoA);
        Build(files);
        adapter.Image("a.jpg");
        decoder.CompleteAll();
        Texture2D texture = adapter.Image("a.jpg");

        adapter.Dispose();

        Assert.IsTrue(texture == null);
        Assert.IsNull(adapter.Image("a.jpg"));
        Assert.DoesNotThrow(() => adapter.DownloadAll());
        Assert.AreEqual(0, queue.PendingCount, "a disposed adapter queues nothing");
    }

    // ---------- 9. the real decoder ----------

    /// <summary>
    /// The production decode path, on a real file: off the calling stack, and the
    /// texture comes back the way the adapter's memory budget assumes — not
    /// readable (no second copy of the pixels on the CPU) and with no mip chain.
    /// </summary>
    [UnityTest]
    public IEnumerator FileImageDecoder_DecodesAFileIntoANonReadableTextureWithNoMips()
    {
        var source = new Texture2D(8, 4, TextureFormat.RGBA32, false);
        var pixels = new Color32[8 * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(200, 40, 40, 255);
        source.SetPixels32(pixels);
        source.Apply();
        // A space in the path on purpose: the decoder builds a file:// URI from it.
        string dir = Path.Combine(tempRoot, "with space");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "photo.png");
        File.WriteAllBytes(path, source.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(source);

        Texture2D decoded = null;
        bool done = false;
        new UiServiceAdapters.FileImageDecoder().Decode(path, texture =>
        {
            decoded = texture;
            done = true;
        });
        Assert.IsFalse(done, "the decode does not run on the caller's stack");

        float startedAt = Time.realtimeSinceStartup;
        while (!done && Time.realtimeSinceStartup - startedAt < 20f) yield return null;

        try
        {
            Assert.IsTrue(done, "the decode finished");
            Assert.IsNotNull(decoded);
            Assert.AreEqual(8, decoded.width);
            Assert.AreEqual(4, decoded.height);
            Assert.IsFalse(decoded.isReadable, "no CPU copy is kept");
            Assert.AreEqual(1, decoded.mipmapCount, "no mip chain");
        }
        finally
        {
            if (decoded != null) UnityEngine.Object.DestroyImmediate(decoded);
        }
    }

    [UnityTest]
    public IEnumerator FileImageDecoder_AFileThatIsNotAnImageAnswersNull()
    {
        string path = Path.Combine(tempRoot, "not-a-photo.jpg");
        File.WriteAllBytes(path, Bytes(600, 9));

        Texture2D decoded = null;
        bool done = false;
        new UiServiceAdapters.FileImageDecoder().Decode(path, texture =>
        {
            decoded = texture;
            done = true;
        });
        float startedAt = Time.realtimeSinceStartup;
        while (!done && Time.realtimeSinceStartup - startedAt < 20f) yield return null;

        try
        {
            Assert.IsTrue(done, "the callback always arrives");
            Assert.IsNull(decoded,
                "the request fails with a data-processing error; no stand-in texture is handed back as a photo");
        }
        finally
        {
            if (decoded != null) UnityEngine.Object.DestroyImmediate(decoded);
        }
    }

    // ---------- doubles ----------

    /// <summary>Stands in for the engine's image decoder: remembers what it was
    /// asked for and answers when the test says so (or at once).</summary>
    sealed class FakeDecoder : UiServiceAdapters.IArticleImageDecoder
    {
        public bool Synchronous;
        public bool Fail;
        public readonly List<string> Paths = new List<string>();
        public readonly List<Texture2D> Made = new List<Texture2D>();
        readonly List<Action<Texture2D>> waiting = new List<Action<Texture2D>>();

        public void Decode(string path, Action<Texture2D> done)
        {
            Paths.Add(path);
            if (Synchronous) done(Make());
            else waiting.Add(done);
        }

        public void CompleteAll()
        {
            var callbacks = waiting.ToArray();
            waiting.Clear();
            foreach (var done in callbacks) done(Make());
        }

        Texture2D Make()
        {
            if (Fail) return null;
            var texture = new Texture2D(2, 2);
            Made.Add(texture);
            return texture;
        }

        public void DestroyAll()
        {
            foreach (var texture in Made)
                if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
            Made.Clear();
        }
    }
}
