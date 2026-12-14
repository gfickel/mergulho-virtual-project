using System;

/// <summary>What the tester-report UI shows about the recorder. A snapshot;
/// read a fresh one after <see cref="Diag.Changed"/>.</summary>
public readonly struct DiagStatus
{
    /// <summary>False in a build without diagnostics: every other field is then
    /// empty/zero and the UI should not offer the feature at all.</summary>
    public readonly bool Recording;

    public readonly string SessionId;
    public readonly string InstallId;
    public readonly string TesterName;

    /// <summary>Closed files (log parts, screenshots, exit traces) with no
    /// <c>.sent</c> marker yet.</summary>
    public readonly int FilesWaiting;

    /// <summary>Closed files that have been uploaded and are still on disk.</summary>
    public readonly int FilesSent;

    /// <summary>Size of the whole <c>diagnostics/</c> folder.</summary>
    public readonly long BytesOnDisk;

    /// <summary>Upload jobs sitting in the job queue right now (at most 10).</summary>
    public readonly int JobsQueued;

    /// <summary>The most recent upload attempt that got an answer or gave up,
    /// e.g. <c>"201 part-003.jsonl.gz"</c>, <c>"404 part-000.jsonl.gz"</c>,
    /// <c>"no_connection part-001.jsonl.gz"</c>. Empty when nothing was ever tried.
    /// Survives a restart.</summary>
    public readonly string LastUploadResult;

    /// <summary>Whether that attempt succeeded.</summary>
    public readonly bool LastUploadOk;

    /// <summary>When it happened (UTC); <see cref="DateTime.MinValue"/> = never.</summary>
    public readonly DateTime LastUploadUtc;

    /// <summary>True between <see cref="Diag.BeginReport"/>'s callback and
    /// <see cref="Diag.SubmitReport"/> / <see cref="Diag.CancelReport"/>.</summary>
    public readonly bool ReportOpen;

    /// <summary>
    /// True when the server refused diagnostics outright — 404 (the endpoint is
    /// not deployed yet), or 401/403 after a token refresh — and automatic
    /// uploads are therefore suspended until the next <see cref="Diag.SendNow"/>
    /// or app start. When this is true the share fallback
    /// (<see cref="Diag.ShareArchive"/>) is the way to get the data out.
    /// </summary>
    public readonly bool UploadsSuspended;

    internal DiagStatus(bool recording, string sessionId, string installId, string testerName,
        int filesWaiting, int filesSent, long bytesOnDisk, int jobsQueued,
        string lastUploadResult, bool lastUploadOk, DateTime lastUploadUtc, bool reportOpen,
        bool uploadsSuspended)
    {
        UploadsSuspended = uploadsSuspended;
        Recording = recording;
        SessionId = sessionId ?? "";
        InstallId = installId ?? "";
        TesterName = testerName ?? "";
        FilesWaiting = filesWaiting;
        FilesSent = filesSent;
        BytesOnDisk = bytesOnDisk;
        JobsQueued = jobsQueued;
        LastUploadResult = lastUploadResult ?? "";
        LastUploadOk = lastUploadOk;
        LastUploadUtc = lastUploadUtc;
        ReportOpen = reportOpen;
    }
}

/// <summary>
/// The static front door of the field "flight recorder". See CLAUDE.md, "Field
/// diagnostics (tester builds)".
///
/// <para><b>Every member is safe to call always.</b> In a build without
/// diagnostics (<see cref="DiagnosticsBuild.Enabled"/> false), before the
/// recorder has started, and in EditMode tests, each one returns at once having
/// done nothing: no file, no allocation worth the name. Call sites therefore
/// never need an <c>#if</c> or a null check.</para>
///
/// <para><b>Threads.</b> <see cref="Event(string)"/> and its overloads may be
/// called from any thread. Everything else — <see cref="TesterName"/>, the
/// report trio, <see cref="SendNow"/>, <see cref="RotateNow"/>,
/// <see cref="ShareArchive"/>, <see cref="GetStatus"/> — is main-thread only,
/// and every callback and <see cref="Changed"/> is raised on the main thread.</para>
///
/// <para><b>What must never be passed in:</b> App Check tokens, auth headers,
/// e-mail addresses, the sighting form's personal fields. Pass names of things
/// and numbers.</para>
/// </summary>
public static class Diag
{
    /// <summary>The live recorder. Set by <see cref="DiagRecorder"/>; EditMode
    /// tests set their own and put null back.</summary>
    internal static DiagController Controller;

    /// <summary>
    /// True when this build records diagnostics AND the recorder is running. The
    /// UI should show the report entry point only when this is true.
    /// </summary>
    public static bool IsRecording => Controller != null && DiagnosticsBuild.Enabled;

    /// <summary>
    /// Something <see cref="GetStatus"/> reports has changed: a file was closed,
    /// uploaded or failed; a report was begun, submitted or cancelled; the tester
    /// name changed. Main thread. Not raised more than once per frame.
    /// </summary>
    public static event Action Changed;

    internal static void RaiseChanged()
    {
        Action handler = Changed;
        if (handler == null) return;
        foreach (Delegate d in handler.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch (Exception e) { UnityEngine.Debug.LogException(e); }
        }
    }

    /// <summary>
    /// Who is holding the phone, as they typed it. Persisted (PlayerPrefs),
    /// trimmed to 80 characters. Setting it writes a <c>tester</c> event and is
    /// used in every later <c>hdr</c> line and upload. Empty when not recording.
    /// </summary>
    public static string TesterName
    {
        get => IsRecording ? Controller.TesterName : "";
        set { if (IsRecording) Controller.TesterName = value; }
    }

    /// <summary>Current session id, or "" when not recording.</summary>
    public static string SessionId => IsRecording ? Controller.SessionId : "";

    /// <summary>This install's id, or "" when not recording.</summary>
    public static string InstallId => IsRecording ? Controller.InstallId : "";

    // ---------------------------------------------------------------- events

    /// <summary>Writes an <c>ev</c> line: <c>{"t":…,"k":"ev","name":name}</c>.</summary>
    public static void Event(string name)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name);
    }

    /// <summary>An event with one key→value pair. Values convert implicitly from
    /// string, float, double, int, long and bool — no boxing, no array.</summary>
    public static void Event(string name, string k1, DiagValue v1)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1);
    }

    public static void Event(string name, string k1, DiagValue v1, string k2, DiagValue v2)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1, k2, v2);
    }

    public static void Event(string name, string k1, DiagValue v1, string k2, DiagValue v2,
        string k3, DiagValue v3)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1, k2, v2, k3, v3);
    }

    public static void Event(string name, string k1, DiagValue v1, string k2, DiagValue v2,
        string k3, DiagValue v3, string k4, DiagValue v4)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1, k2, v2, k3, v3, k4, v4);
    }

    public static void Event(string name, string k1, DiagValue v1, string k2, DiagValue v2,
        string k3, DiagValue v3, string k4, DiagValue v4, string k5, DiagValue v5)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1, k2, v2, k3, v3, k4, v4, k5, v5);
    }

    public static void Event(string name, string k1, DiagValue v1, string k2, DiagValue v2,
        string k3, DiagValue v3, string k4, DiagValue v4, string k5, DiagValue v5,
        string k6, DiagValue v6)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1, k2, v2, k3, v3, k4, v4, k5, v5, k6, v6);
    }

    /// <summary>The wide form, up to ten pairs, for the one event that needs it
    /// (<c>ar_fps</c>). A pair whose KEY is null is left out of the line, which
    /// is how a caller writes an optional field.</summary>
    public static void Event(string name, string k1, DiagValue v1, string k2, DiagValue v2,
        string k3, DiagValue v3, string k4, DiagValue v4, string k5, DiagValue v5,
        string k6, DiagValue v6, string k7, DiagValue v7, string k8, DiagValue v8,
        string k9 = null, DiagValue v9 = default, string k10 = null, DiagValue v10 = default)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event(name, k1, v1, k2, v2, k3, v3, k4, v4, k5, v5, k6, v6, k7, v7, k8, v8, k9, v9, k10, v10);
    }

    /// <summary>
    /// The UI router moved to <paramref name="route"/>: writes a <c>route</c>
    /// event and remembers the route for the next tester report. Main thread.
    /// </summary>
    public static void NoteRoute(string route)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.NoteRoute(route);
    }

    /// <summary>
    /// A request to OUR backend failed: writes an <c>http_fail</c> event with the
    /// path and the status and nothing else. Pass the path only
    /// (<c>"/api/v1/latest-post"</c>) — never a full URL with a query string,
    /// never a header. <paramref name="status"/> 0 means no HTTP answer at all.
    /// </summary>
    public static void HttpFailure(string path, long status, string error)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.Event("http_fail", "path", path, "status", status, "err", error ?? "");
    }

    /// <summary>Called by <see cref="DiagnosticsUploadJob"/> after an attempt.
    /// <paramref name="status"/> 0 = no HTTP answer; <paramref name="result"/> is
    /// what the job is about to report to the queue.</summary>
    internal static void NoteUploadResult(string fileName, long status, JobResult result)
    {
        DiagController c = Controller;
        if (c == null || !DiagnosticsBuild.Enabled) return;
        c.NoteUploadResult(fileName, status, result);
    }

    /// <summary>True while the server is known to be refusing diagnostics (see
    /// <see cref="DiagStatus.UploadsSuspended"/>). Read by the upload job so the
    /// ones already queued stop without spending an upload each.</summary>
    internal static bool UploadsSuspended
    {
        get
        {
            DiagController c = Controller;
            return c != null && c.UploadsSuspended;
        }
    }

    // --------------------------------------------------------------- control

    /// <summary>
    /// Closes the current log part now (it is then gzipped in the background and
    /// becomes uploadable); the next line opens the next part. Main thread.
    /// </summary>
    public static void RotateNow()
    {
        if (IsRecording) Controller.RotateNow();
    }

    /// <summary>
    /// "Send what you have": closes the current part and queues an upload job
    /// for every closed file that has not been uploaded (at most 10 at a time,
    /// oldest first, topped up as they finish). Fire-and-forget — it never
    /// blocks and never reports failure; watch <see cref="Changed"/> /
    /// <see cref="GetStatus"/> for progress. Main thread.
    /// </summary>
    public static void SendNow()
    {
        if (IsRecording) Controller.SendNow();
    }

    // ---------------------------------------------------------------- report

    /// <summary>
    /// Step 1 of a tester report: captures the frame currently on screen (AR
    /// camera image included) and then calls <paramref name="onReady"/> — on the
    /// main thread, one or two frames later — with the absolute path of the
    /// screenshot (a JPEG, long side ≤ 1280), or null when no screenshot could be
    /// taken (no GPU, capture failed). <b>Open the report dialog from the
    /// callback, not before</b>, so the dialog is not in the picture.
    ///
    /// <para>Returns false — and never calls <paramref name="onReady"/> — when
    /// not recording or while an earlier capture is still in flight. A report
    /// already open is cancelled first.</para>
    /// </summary>
    public static bool BeginReport(Action<string> onReady)
    {
        return IsRecording && Controller.BeginReport(onReady);
    }

    /// <summary>
    /// Step 2: files the report. Writes a <c>report</c> event (note ≤ 1000
    /// characters, the screenshot's file name, the current route, view mode and
    /// AR tracking state), forces it to disk, then does <see cref="SendNow"/>.
    /// Works without a preceding <see cref="BeginReport"/> (no screenshot).
    /// Returns at once; the upload is background work. Main thread.
    /// </summary>
    public static void SubmitReport(string note)
    {
        if (IsRecording) Controller.SubmitReport(note);
    }

    /// <summary>Step 2, the other way: deletes the pending screenshot and writes
    /// a <c>report_cancelled</c> event. Harmless when no report is open.</summary>
    public static void CancelReport()
    {
        if (IsRecording) Controller.CancelReport();
    }

    // ---------------------------------------------------------------- status

    /// <summary>Numbers for the report dialog. Cheap to call repeatedly: the
    /// folder is re-scanned only after something changed. Main thread.</summary>
    public static DiagStatus GetStatus()
    {
        return IsRecording ? Controller.GetStatus() : default;
    }

    // ----------------------------------------------------------------- share

    /// <summary>
    /// The fallback for when uploads cannot get out: zips the diagnostics folder
    /// (current part closed first; newest sessions first, about 40 MB at most)
    /// and hands it to the system share sheet. On Android the zip is also left in
    /// the phone's <c>Download/MergulhoVirtual</c> folder. In the editor and on
    /// desktop the zip is just written and its path reported.
    ///
    /// <para><paramref name="done"/> is called once, on the main thread:
    /// <c>(true, pathOrUri)</c> when the archive was built and (on Android) the
    /// share sheet was opened — NOT when the user actually sent it, which the OS
    /// does not report — or <c>(false, reason)</c>. Called at once with
    /// <c>(false, …)</c> when not recording. Building the zip is background work,
    /// so the callback can arrive a second or two later.</para>
    /// </summary>
    public static void ShareArchive(Action<bool, string> done)
    {
        if (IsRecording) Controller.ShareArchive(done);
        else done?.Invoke(false, "diagnostics are not enabled in this build");
    }
}
