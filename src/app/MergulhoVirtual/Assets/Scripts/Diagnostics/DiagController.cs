using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using UnityEngine;

/// <summary>Small persistent key→string store. PlayerPrefs in the app, a
/// dictionary in tests (so they leave the developer's PlayerPrefs alone).</summary>
internal interface IDiagPrefs
{
    string GetString(string key, string fallback);
    void SetString(string key, string value);
}

/// <summary>Takes the report screenshot. The recorder MonoBehaviour implements
/// it with a coroutine; tests substitute one that has no GPU.</summary>
internal interface IDiagScreenCapturer
{
    /// <summary>Writes a JPEG to <paramref name="destPath"/> and then calls
    /// <paramref name="done"/> on the main thread with whether it worked.</summary>
    void Capture(string destPath, Action<bool> done);
}

internal struct DiagShareResult
{
    public bool Ok;
    public string Message;

    public DiagShareResult(bool ok, string message)
    {
        Ok = ok;
        Message = message;
    }
}

/// <summary>
/// The recorder's brain, as a plain class: owns the <see cref="DiagSession"/>,
/// decides what gets uploaded when, runs the tester-report flow, retention and
/// the share archive. <see cref="DiagRecorder"/> is the thin MonoBehaviour that
/// feeds it Unity's events and samples; <see cref="Diag"/> is the static façade
/// in front of it.
///
/// <para>Kept free of MonoBehaviour plumbing so EditMode tests can construct one
/// against a temp directory, with no writer thread
/// (<see cref="Options.UseWorker"/> false), an in-memory prefs store and a fake
/// screenshot source, and drive it by calling <see cref="Tick"/>.</para>
///
/// <para><b>Threads.</b> Everything public is main-thread only except
/// <see cref="Event"/>, which is thread-safe. Work that happens on the session's
/// writer thread comes back through <see cref="RunOnMain"/> and is executed by
/// the next <see cref="Tick"/>.</para>
///
/// <para><b>Uploads.</b> The folder is the source of truth (see
/// <see cref="DiagStore"/>). <see cref="ScanUploads"/> queues a
/// <see cref="DiagnosticsUploadJob"/> for unsent closed files, oldest first,
/// never holding more than <see cref="MaxQueuedJobs"/> in the job queue so
/// diagnostics cannot crowd out sighting uploads (the queue's cap is 100). It
/// runs when armed: a few seconds after start and on every resume (mobile
/// only), on <see cref="SendNow"/>, and again each time one of its jobs
/// finishes. A file whose job failed permanently in this run is not re-queued
/// until the next start or the next <see cref="SendNow"/> — otherwise the top-up
/// would retry it for ever. And when the failure says the SERVER is refusing
/// diagnostics altogether (404 before the endpoint exists, 401/403 after a token
/// refresh) the whole thing disarms, so a tester's data plan is not spent
/// uploading file after file into the same refusal.</para>
/// </summary>
internal sealed class DiagController : IDisposable
{
    public sealed class Options
    {
        /// <summary>The <c>diagnostics/</c> folder.</summary>
        public string Root;

        /// <summary>Where share archives are written. Outside <see cref="Root"/>,
        /// so an archive never contains (or counts against) an older one.</summary>
        public string ShareDirectory;

        public bool UseWorker = true;
        public IDiagPrefs Prefs;
        public DiagHeader Header;

        /// <summary>Returns the job queue; null (or a null result) = no uploads.</summary>
        public Func<JobQueue> Queue;

        public string UploadUrl;
        public IDiagScreenCapturer Capturer;

        /// <summary>Hands a finished zip to the platform (share sheet). Null =
        /// report the path as it is.</summary>
        public Func<string, DiagShareResult> PlatformShare;

        /// <summary>Queue uploads without being asked: after start and on resume.
        /// On for phones; off in the editor and on desktop, where only an explicit
        /// <see cref="SendNow"/> uploads.</summary>
        public bool AutoUpload;

        public int MaxPartBytes = DiagSession.DefaultMaxPartBytes;
        public long RetentionBytes = DiagStore.DefaultRetentionBytes;
        public long ArchiveCapBytes = DiagStore.DefaultArchiveCapBytes;
        public Func<DateTime> UtcNow;
    }

    public const string PrefTester = "diag_tester_name";
    public const string PrefInstallId = "diag_install_id";
    public const string PrefLastUpload = "diag_last_upload";
    public const string PrefExitTimestamp = "diag_exit_ts";

    /// <summary>Most diagnostics jobs allowed in the job queue at once.</summary>
    public const int MaxQueuedJobs = 10;

    public const int MaxNoteChars = 1000;
    public const int MaxTesterChars = 80;

    const double StartupScanDelaySeconds = 8;
    const double ResumeScanDelaySeconds = 3;
    const double TopUpDelaySeconds = 0.5;
    const double BacklogRetrySeconds = 60;

    readonly Options options;
    readonly IDiagPrefs prefs;
    readonly Func<DateTime> utcNow;
    readonly DiagHeader header;
    readonly string root;

    DiagSession session;

    // Context for the report event; kept current by DiagRecorder.
    public string Route = "";
    public int ViewMode = -1;
    public int ArState = -1;

    // main-thread dispatch
    readonly object mainLock = new object();
    readonly List<Action> mainQueue = new List<Action>();
    readonly List<Action> mainRunning = new List<Action>();
    int mainQueued;

    // uploads
    readonly HashSet<string> blocked = new HashSet<string>();
    JobQueue hookedQueue;
    bool armed;
    bool backlog;

    /// <summary>The server refused diagnostics outright this run; see
    /// <see cref="NoteUploadResult"/>.</summary>
    bool uploadsSuspended;
    double scanAt = -1;

    // status
    bool statusDirty = true;
    bool changedPending;
    DiagStatus cachedStatus;
    string lastUploadResult = "";
    bool lastUploadOk;
    DateTime lastUploadUtc = DateTime.MinValue;

    // report
    bool captureInFlight;
    bool reportOpen;
    string pendingShotName;
    string pendingShotPath;
    int shotCounter;

    bool shareInFlight;
    string testerName = "";

    public DiagController(Options options)
    {
        this.options = options;
        prefs = options.Prefs;
        utcNow = options.UtcNow ?? (() => DateTime.UtcNow);
        header = options.Header ?? new DiagHeader();
        root = options.Root;
    }

    public DiagSession Session => session;
    public string SessionId => header.SessionId;
    public string InstallId => header.InstallId;
    public IDiagPrefs Prefs => prefs;
    public string Root => root;
    internal bool Armed => armed;
    internal bool UploadsSuspended => uploadsSuspended;

    // ------------------------------------------------------------- lifetime

    /// <summary>Creates the session folder and starts recording. Main thread.</summary>
    public void Start()
    {
        Directory.CreateDirectory(root);

        string installId = prefs.GetString(PrefInstallId, "");
        if (!DiagNames.IsValidId(installId))
        {
            installId = Guid.NewGuid().ToString("N");
            prefs.SetString(PrefInstallId, installId);
        }
        header.InstallId = installId;

        testerName = CleanTester(prefs.GetString(PrefTester, ""));
        header.Tester = testerName;

        LoadLastUpload();

        // How the PREVIOUS run ended, read before this run overwrites last.json.
        DiagHeartbeat previous = DiagStore.ReadHeartbeat(root);
        double previousLastT = 0;
        if (previous != null)
        {
            previousLastT = previous.T;
            string leftover = NewestPlainPart(Path.Combine(root, previous.SessionId));
            if (leftover != null && DiagStore.TryReadLastT(leftover, out double tailT) && tailT > previousLastT)
                previousLastT = tailT;
        }

        header.SessionId = DiagNames.NewSessionId(utcNow(), new System.Random().Next());
        session = new DiagSession(root, header, options.UseWorker)
        {
            MaxPartBytes = options.MaxPartBytes,
            UtcNow = utcNow,
        };
        session.PartClosed += OnPartClosed;
        session.WriteHeartbeat();

        if (previous != null)
        {
            session.Event("prev_session", "id", previous.SessionId, "last_t", previousLastT,
                "fg", previous.Foreground, "utc", previous.Utc);
        }

        session.Post(StartupSweep);
    }

    static string NewestPlainPart(string sessionDir)
    {
        try
        {
            if (!Directory.Exists(sessionDir)) return null;
            string best = null;
            int bestIndex = -1;
            foreach (string path in Directory.GetFiles(sessionDir))
            {
                string name = Path.GetFileName(path);
                if (!DiagNames.IsPlainPart(name)) continue;
                int index = DiagNames.PartIndex(name);
                if (index > bestIndex)
                {
                    bestIndex = index;
                    best = path;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Writer thread: close what earlier runs left open, then make room.</summary>
    void StartupSweep()
    {
        int gzipped = 0;
        int deleted = 0;
        try { gzipped = DiagStore.SweepCrashedSessions(root, header.SessionId); }
        catch { }
        try { deleted = DiagStore.ApplyRetention(root, header.SessionId, options.RetentionBytes).Count; }
        catch { }

        RunOnMain(() =>
        {
            if (gzipped > 0 || deleted > 0)
                session.Event("sweep", "gzipped", gzipped, "sessions_deleted", deleted);
            MarkDirty();
            if (options.AutoUpload)
            {
                armed = true;
                ScheduleScan(StartupScanDelaySeconds);
            }
        });
    }

    /// <summary>Writer thread (or inline): a part has just been gzipped.</summary>
    void OnPartClosed(string gzPath)
    {
        try { DiagStore.ApplyRetention(root, header.SessionId, options.RetentionBytes); }
        catch { }

        RunOnMain(() =>
        {
            MarkDirty();
            if (armed) ScheduleScan(0);
        });
    }

    public void Dispose()
    {
        if (hookedQueue != null) hookedQueue.JobCompleted -= OnJobCompleted;
        hookedQueue = null;
        if (session != null)
        {
            session.PartClosed -= OnPartClosed;
            session.Dispose();
        }
    }

    // ---------------------------------------------------------- main thread

    /// <summary>Queues <paramref name="action"/> for the next <see cref="Tick"/>.
    /// Callable from any thread.</summary>
    public void RunOnMain(Action action)
    {
        lock (mainLock)
        {
            mainQueue.Add(action);
            Interlocked.Increment(ref mainQueued);
        }
    }

    /// <summary>The per-frame pump. Main thread. Costs two comparisons when
    /// there is nothing to do.</summary>
    public void Tick()
    {
        if (Volatile.Read(ref mainQueued) > 0)
        {
            lock (mainLock)
            {
                mainRunning.AddRange(mainQueue);
                mainQueue.Clear();
                Interlocked.Exchange(ref mainQueued, 0);
            }
            for (int i = 0; i < mainRunning.Count; i++)
            {
                try { mainRunning[i](); }
                catch (Exception e) { Debug.LogException(e); }
            }
            mainRunning.Clear();
        }

        if (scanAt >= 0 && session.Now >= scanAt) ScanUploads();

        if (changedPending)
        {
            changedPending = false;
            if (Diag.Controller == this) Diag.RaiseChanged();
        }
    }

    void MarkDirty()
    {
        statusDirty = true;
        changedPending = true;
    }

    // --------------------------------------------------------------- events

    public void Event(string name,
        string k1 = null, DiagValue v1 = default, string k2 = null, DiagValue v2 = default,
        string k3 = null, DiagValue v3 = default, string k4 = null, DiagValue v4 = default,
        string k5 = null, DiagValue v5 = default, string k6 = null, DiagValue v6 = default,
        string k7 = null, DiagValue v7 = default, string k8 = null, DiagValue v8 = default,
        string k9 = null, DiagValue v9 = default, string k10 = null, DiagValue v10 = default)
    {
        session.Event(name, k1, v1, k2, v2, k3, v3, k4, v4, k5, v5, k6, v6, k7, v7, k8, v8, k9, v9, k10, v10);
    }

    public void NoteRoute(string route)
    {
        Route = route ?? "";
        session.Event("route", "to", Route);
    }

    /// <summary>One <c>nav</c> event: the three frames that followed a route
    /// change (see <see cref="DiagNavHitch"/>), in milliseconds, and their max.</summary>
    public void NoteNavHitch(in DiagNavHitch.Sample sample)
    {
        using (DiagSession.LineScope line = session.Line("ev"))
        {
            DiagJsonWriter w = line.W;
            w.Str("name", DiagNavHitch.EventName);
            w.Str("to", sample.To);
            w.Num("f1_ms", sample.Frame1Ms, 1);
            w.Num("f2_ms", sample.Frame2Ms, 1);
            w.Num("f3_ms", sample.Frame3Ms, 1);
            w.Num("max_ms", sample.MaxMs, 1);
        }
    }

    /// <summary>One <c>exit_info</c> event (Android's record of how an earlier
    /// process of this app died).</summary>
    public void WriteExitInfo(string reason, string description, long timestampMs, int importance,
        long pssKb, long rssKb, int status, string traceFile)
    {
        using (DiagSession.LineScope line = session.Line("ev"))
        {
            DiagJsonWriter w = line.W;
            w.Str("name", "exit_info");
            w.Str("reason", reason);
            w.Str("desc", description ?? "", 500);
            w.Int("ts", timestampMs);
            w.Int("importance", importance);
            w.Int("pss_kb", pssKb);
            w.Int("rss_kb", rssKb);
            w.Int("status", status);
            if (!string.IsNullOrEmpty(traceFile)) w.Str("trace", traceFile);
        }
    }

    // --------------------------------------------------------------- tester

    public string TesterName
    {
        get => testerName;
        set
        {
            string cleaned = CleanTester(value);
            if (cleaned == testerName) return;
            testerName = cleaned;
            header.Tester = cleaned;
            prefs.SetString(PrefTester, cleaned);
            session.Event("tester", "tester", cleaned);
            MarkDirty();
        }
    }

    static string CleanTester(string value)
    {
        string cleaned = (value ?? "").Trim();
        return cleaned.Length > MaxTesterChars ? cleaned.Substring(0, MaxTesterChars) : cleaned;
    }

    // ------------------------------------------------------------ lifecycle

    /// <summary>
    /// The app is going to the background. Everything here is synchronous on
    /// purpose: Android may kill the process the moment this returns, so the
    /// part is flushed and closed now, not "within a second".
    /// </summary>
    public void OnPause()
    {
        session.Event("pause", "utc", DiagNames.IsoUtc(utcNow()));
        session.Foreground = false;
        session.Rotate();
        session.WriteHeartbeat();
        MarkDirty();
    }

    public void OnResume()
    {
        session.Foreground = true;
        session.WriteHeartbeat();
        session.Event("resume", "utc", DiagNames.IsoUtc(utcNow()));
        if (options.AutoUpload && !uploadsSuspended)
        {
            armed = true;
            ScheduleScan(ResumeScanDelaySeconds);
        }
    }

    public void RotateNow()
    {
        session.Rotate();
        MarkDirty();
    }

    // -------------------------------------------------------------- uploads

    public void SendNow()
    {
        armed = true;
        uploadsSuspended = false;
        blocked.Clear();
        session.Rotate();        // its gzip finishing schedules another scan
        ScheduleScan(0);
        MarkDirty();
    }

    void ScheduleScan(double delaySeconds)
    {
        double at = session.Now + delaySeconds;
        if (scanAt < 0 || at < scanAt) scanAt = at;
    }

    /// <summary>
    /// Queues upload jobs for unsent closed files, up to the cap. Returns how
    /// many it queued. Main thread.
    /// </summary>
    internal int ScanUploads()
    {
        scanAt = -1;
        backlog = false;
        if (!armed) return 0;

        JobQueue queue = null;
        try { queue = options.Queue?.Invoke(); }
        catch (Exception e) { Debug.LogException(e); }
        if (queue == null || string.IsNullOrEmpty(options.UploadUrl)) return 0;

        if (hookedQueue != queue)
        {
            if (hookedQueue != null) hookedQueue.JobCompleted -= OnJobCompleted;
            hookedQueue = queue;
            hookedQueue.JobCompleted += OnJobCompleted;
        }

        // The folder says what still needs sending; a failed envelope adds nothing.
        queue.PurgeFailed(DiagnosticsUploadJob.JobType);

        IReadOnlyList<JobRecord> pending = queue.ListPending(DiagnosticsUploadJob.JobType);
        var pendingIds = new HashSet<string>();
        for (int i = 0; i < pending.Count; i++) pendingIds.Add(pending[i].Id);

        List<DiagFile> unsent = DiagStore.ListUnsent(root);
        List<DiagFile> plan = PlanUploads(unsent, pendingIds, blocked, MaxQueuedJobs - pending.Count);

        int queued = 0;
        for (int i = 0; i < plan.Count; i++)
        {
            DiagFile file = plan[i];
            var job = new DiagnosticsUploadJob
            {
                Id = file.JobId,
                Url = options.UploadUrl,
                FilePath = file.Path,
                Name = file.Name,
                InstallId = header.InstallId,
                SessionId = file.SessionId,
                Tester = testerName,
                AppVersion = header.AppVersion,
            };
            // False = the queue is full of other people's jobs (sightings). That
            // is not an error here: stop, and try again later.
            if (!queue.Enqueue(job)) break;
            queued++;
        }

        // Anything still waiting that is neither queued nor blocked needs another
        // pass: when a job completes (OnJobCompleted), or failing that on a timer.
        int stillWaiting = 0;
        for (int i = 0; i < unsent.Count; i++)
        {
            string id = unsent[i].JobId;
            if (!pendingIds.Contains(id) && !blocked.Contains(id)) stillWaiting++;
        }
        backlog = stillWaiting > queued;
        if (backlog) ScheduleScan(BacklogRetrySeconds);

        if (queued > 0) MarkDirty();
        return queued;
    }

    /// <summary>
    /// Which files to queue now: in the given (oldest-first) order, skipping any
    /// that already has a job pending or that failed permanently in this run,
    /// and no more than <paramref name="freeSlots"/>. Pure.
    /// </summary>
    internal static List<DiagFile> PlanUploads(IReadOnlyList<DiagFile> unsent, ICollection<string> pendingJobIds,
        ICollection<string> blockedJobIds, int freeSlots)
    {
        var plan = new List<DiagFile>();
        for (int i = 0; i < unsent.Count && plan.Count < freeSlots; i++)
        {
            DiagFile file = unsent[i];
            string id = file.JobId;
            if (pendingJobIds != null && pendingJobIds.Contains(id)) continue;
            if (blockedJobIds != null && blockedJobIds.Contains(id)) continue;
            if (file.Bytes > DiagStore.MaxUploadBytes) continue;
            plan.Add(file);
        }
        return plan;
    }

    void OnJobCompleted(string jobId, JobResult result)
    {
        bool ours = DiagNames.IsDiagnosticsJobId(jobId);
        if (ours)
        {
            if (result == JobResult.PermanentFailure)
            {
                blocked.Add(jobId);
                // The folder already says this file is unsent; the failed envelope
                // (written just before this event) adds nothing and would sit in
                // the sightings feed's way.
                try { hookedQueue?.PurgeFailed(DiagnosticsUploadJob.JobType); }
                catch (Exception) { }
            }
            MarkDirty();
        }
        // Ours finishing frees one of our ten slots; anyone's finishing may have
        // freed room in a queue that was full.
        if (armed && (ours || backlog)) ScheduleScan(TopUpDelaySeconds);
    }

    public void NoteUploadResult(string fileName, long status, JobResult result)
    {
        bool ok = result == JobResult.Success;

        // The server is refusing diagnostics as such, not this file: the endpoint
        // does not exist yet (404), or a freshly refreshed token was rejected
        // (401/403 classified permanent). Every other queued file would get the
        // same answer after uploading its whole body — on a tester's metered,
        // barely-there connection. Stop queueing until someone asks again.
        if (result == JobResult.PermanentFailure && (status == 404 || status == 401 || status == 403))
        {
            if (!uploadsSuspended) session.Event("upload_suspended", "status", status);
            uploadsSuspended = true;
            armed = false;
        }

        lastUploadOk = ok;
        lastUploadUtc = utcNow();
        lastUploadResult = (status > 0 ? status.ToString(CultureInfo.InvariantCulture) : "no_connection") +
                           " " + fileName;
        try
        {
            prefs.SetString(PrefLastUpload,
                lastUploadUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + (ok ? "1" : "0") + "|" + lastUploadResult);
        }
        catch { }

        session.Event("upload", "file", fileName, "status", status, "ok", ok);
        MarkDirty();
    }

    void LoadLastUpload()
    {
        string saved = prefs.GetString(PrefLastUpload, "");
        if (string.IsNullOrEmpty(saved)) return;
        string[] parts = saved.Split(new[] { '|' }, 3);
        if (parts.Length != 3) return;
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks)) return;
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return;
        lastUploadUtc = new DateTime(ticks, DateTimeKind.Utc);
        lastUploadOk = parts[1] == "1";
        lastUploadResult = parts[2];
    }

    // --------------------------------------------------------------- status

    public DiagStatus GetStatus()
    {
        if (!statusDirty) return cachedStatus;

        int waiting = 0, sent = 0;
        long bytes = 0;
        try { DiagStore.Count(root, out waiting, out sent, out bytes); }
        catch { }

        int queued = 0;
        if (hookedQueue != null)
        {
            try { queued = hookedQueue.ListPending(DiagnosticsUploadJob.JobType).Count; }
            catch { }
        }

        cachedStatus = new DiagStatus(true, header.SessionId, header.InstallId, testerName,
            waiting, sent, bytes, queued, lastUploadResult, lastUploadOk, lastUploadUtc, reportOpen,
            uploadsSuspended);
        statusDirty = false;
        return cachedStatus;
    }

    // --------------------------------------------------------------- report

    public bool BeginReport(Action<string> onReady)
    {
        if (captureInFlight) return false;
        if (reportOpen) CancelReport();

        string name = DiagNames.ShotName(utcNow(), ++shotCounter);
        string pendingPath = Path.Combine(session.SessionDirectory, name + DiagNames.PendingSuffix);

        captureInFlight = true;
        if (options.Capturer == null)
        {
            RunOnMain(() => OpenReport(null, null, onReady));
            return true;
        }

        try
        {
            // Always finished through RunOnMain, so the callback arrives from Tick
            // however (and on whatever frame) the capturer reports back.
            options.Capturer.Capture(pendingPath, ok => RunOnMain(() =>
                OpenReport(ok ? name : null, ok ? pendingPath : null, onReady)));
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            RunOnMain(() => OpenReport(null, null, onReady));
        }
        return true;
    }

    void OpenReport(string shotName, string shotPath, Action<string> onReady)
    {
        captureInFlight = false;
        reportOpen = true;
        pendingShotName = shotName;
        pendingShotPath = shotPath;
        session.Event("report_begin", "shot", shotName != null);
        MarkDirty();

        try { onReady?.Invoke(shotPath); }
        catch (Exception e) { Debug.LogException(e); }
    }

    public void SubmitReport(string note)
    {
        string shot = "";
        if (reportOpen && pendingShotPath != null)
        {
            try
            {
                string finalPath = Path.Combine(session.SessionDirectory, pendingShotName);
                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(pendingShotPath, finalPath);
                shot = pendingShotName;
            }
            catch
            {
                TryDelete(pendingShotPath);
            }
        }
        reportOpen = false;
        pendingShotName = null;
        pendingShotPath = null;

        using (DiagSession.LineScope line = session.Line("ev"))
        {
            DiagJsonWriter w = line.W;
            w.Str("name", "report");
            w.Str("note", (note ?? "").Trim(), MaxNoteChars);
            w.Str("shot", shot);
            w.Str("route", Route);
            w.Int("vm", ViewMode);
            w.Int("ts", ArState);
        }

        // On disk before anything else can go wrong; then out.
        session.FlushNow();
        SendNow();
    }

    public void CancelReport()
    {
        if (!reportOpen) return;
        reportOpen = false;
        if (pendingShotPath != null) TryDelete(pendingShotPath);
        pendingShotName = null;
        pendingShotPath = null;
        session.Event("report_cancelled");
        MarkDirty();
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    // ---------------------------------------------------------------- share

    public void ShareArchive(Action<bool, string> done)
    {
        if (shareInFlight)
        {
            done?.Invoke(false, "an archive is already being built");
            return;
        }
        shareInFlight = true;

        string installPrefix = header.InstallId.Length > 8 ? header.InstallId.Substring(0, 8) : header.InstallId;
        string zipName = "mergulho-diag-" + installPrefix + "-" +
                         utcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + ".zip";
        string shareDir = options.ShareDirectory ?? Path.Combine(Path.GetDirectoryName(root) ?? root, "diagnostics-share");
        string zipPath = Path.Combine(shareDir, zipName);

        // Close the current part first so the archive holds everything up to now;
        // the gzip it posts runs on the writer thread BEFORE the archive job below.
        session.Rotate();
        session.Post(() =>
        {
            string error = null;
            int files = 0;
            try
            {
                if (Directory.Exists(shareDir))
                {
                    foreach (string old in Directory.GetFiles(shareDir, "*.zip")) TryDelete(old);
                }
                files = DiagStore.BuildArchive(root, zipPath, options.ArchiveCapBytes);
                if (files == 0) error = "nothing to share yet";
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }

            RunOnMain(() => FinishShare(zipPath, files, error, done));
        });
    }

    void FinishShare(string zipPath, int files, string error, Action<bool, string> done)
    {
        shareInFlight = false;

        var result = new DiagShareResult(false, error);
        if (error == null)
        {
            try
            {
                result = options.PlatformShare != null
                    ? options.PlatformShare(zipPath)
                    : new DiagShareResult(true, zipPath);
            }
            catch (Exception e)
            {
                result = new DiagShareResult(false, e.GetType().Name + ": " + e.Message);
            }
        }

        long bytes = 0;
        try { if (File.Exists(zipPath)) bytes = new FileInfo(zipPath).Length; }
        catch { }
        session.Event("share", "ok", result.Ok, "files", files, "bytes", bytes);
        MarkDirty();

        try { done?.Invoke(result.Ok, result.Message); }
        catch (Exception e) { Debug.LogException(e); }
    }
}
