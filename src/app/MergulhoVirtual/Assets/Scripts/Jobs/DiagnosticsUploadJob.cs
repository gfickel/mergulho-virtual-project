using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Uploads one closed field-diagnostics file (a gzipped log part, a report
/// screenshot or an Android exit trace) to <c>POST /api/v1/diagnostics</c>.
/// See CLAUDE.md, "Field diagnostics (tester builds)".
///
/// <para><b>The file system is the source of truth, not this job.</b> Success is
/// recorded by writing a sibling <c>&lt;file&gt;.sent</c> marker; the data file
/// itself is never deleted here (it feeds the share fallback and is reclaimed by
/// the recorder's retention). A permanent failure — including the 404 every
/// upload gets until the endpoint is deployed — therefore loses nothing: the
/// recorder queues a fresh job for every unmarked file at the next start.</para>
///
/// <para><b>Lowest priority in the queue</b> (<see cref="Priority"/>), so a
/// backlog of these is never picked ahead of a user's sighting upload.</para>
///
/// <para>The App Check handling — bounded token wait, the persisted
/// <see cref="TokenRefreshAttempted"/> flag that buys the first 401 one retry
/// with a fresh token — mirrors <see cref="ReportSightingJob"/>, and the status
/// classification is literally shared (<see cref="Job.ClassifyHttpFailure"/>).
/// The token is only ever put in the request header; it is never logged.</para>
/// </summary>
public class DiagnosticsUploadJob : Job
{
    public const string JobType = "DiagnosticsUpload";

    /// <summary>The endpoint path, appended to the backend base URL.</summary>
    public const string EndpointPath = "/api/v1/diagnostics";

    public string Url;
    public string FilePath;

    /// <summary>Form field <c>name</c>: what the server stores the blob as.</summary>
    public string Name;

    public string InstallId;
    public string SessionId;
    public string Tester;       // optional
    public string AppVersion;   // optional

    /// <summary>Same meaning as <see cref="ReportSightingJob.TokenRefreshAttempted"/>.</summary>
    public bool TokenRefreshAttempted;

    public override string Type => JobType;

    public override int Priority => -10;

    /// <summary>The upload URL for a given sighting-upload URL: same scheme and
    /// host, this endpoint's path — so there is exactly one place that names the
    /// backend host (<c>SightingReportsAdapter.DefaultUploadUrl</c>).</summary>
    public static string UrlFromBackendUrl(string anyBackendUrl)
    {
        if (string.IsNullOrEmpty(anyBackendUrl)) return null;
        int scheme = anyBackendUrl.IndexOf("://", StringComparison.Ordinal);
        int pathStart = anyBackendUrl.IndexOf('/', scheme < 0 ? 0 : scheme + 3);
        string origin = pathStart < 0 ? anyBackendUrl : anyBackendUrl.Substring(0, pathStart);
        return origin + EndpointPath;
    }

    [Serializable]
    private struct Data
    {
        public string url;
        public string filePath;
        public string name;
        public string installId;
        public string sessionId;
        public string tester;
        public string appVersion;
        public bool tokenRefreshAttempted;
    }

    public override IEnumerator Execute(Action<JobResult> setResult)
    {
        if (string.IsNullOrEmpty(FilePath) || !File.Exists(FilePath))
        {
            // Retention reclaimed it, or the tester cleared the app's data.
            LastError = "file missing";
            LastFailureWasNetwork = false;
            setResult(JobResult.PermanentFailure);
            yield break;
        }

        if (DiagStore.IsSent(FilePath))
        {
            // An earlier attempt got through and the app died before the queue
            // could delete this job.
            LastFailureWasNetwork = false;
            setResult(JobResult.Success);
            yield break;
        }

        if (Diag.UploadsSuspended)
        {
            // The server refused diagnostics outright a moment ago (404: endpoint
            // not deployed; 401/403 after a token refresh). The jobs that were
            // already queued behind that one stop here instead of each uploading
            // its whole file into the same answer. Nothing is lost: the file has
            // no .sent marker and is queued again at the next start or SendNow.
            LastError = "uploads suspended: the server refused diagnostics";
            LastFailureWasNetwork = false;
            setResult(JobResult.PermanentFailure);
            yield break;
        }

        byte[] bytes;
        try
        {
            if (new FileInfo(FilePath).Length > DiagStore.MaxUploadBytes)
            {
                LastError = "file exceeds the 25 MB upload limit";
                LastFailureWasNetwork = false;
                setResult(JobResult.PermanentFailure);
                yield break;
            }
            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception e)
        {
            LastError = "read: " + e.Message;
            LastFailureWasNetwork = false; // local disk, not the radio
            setResult(JobResult.TransientFailure);
            yield break;
        }

        if (bytes.Length == 0)
        {
            // MultipartFormFileSection throws on an empty array, which the queue
            // would file as transient and retry hourly for ever — and the endpoint
            // answers 400 "file is empty" anyway. Permanent like the other local
            // exits above: no upload was attempted, so nothing is reported to Diag.
            LastError = "file is empty";
            LastFailureWasNetwork = false;
            setResult(JobResult.PermanentFailure);
            yield break;
        }

        // The file part MUST carry a filename: without one the backend parses it
        // as a text field and answers 400. The server ignores the filename itself
        // and names the blob from the `name` field.
        var form = new List<IMultipartFormSection>
        {
            new MultipartFormFileSection("file", bytes, Name, DiagNames.MimeFor(Name)),
            new MultipartFormDataSection("install_id", InstallId),
            new MultipartFormDataSection("session_id", SessionId),
            new MultipartFormDataSection("name", Name),
        };
        if (!string.IsNullOrEmpty(Tester)) form.Add(new MultipartFormDataSection("tester", Tester));
        if (!string.IsNullOrEmpty(AppVersion)) form.Add(new MultipartFormDataSection("app_version", AppVersion));

        // Token wait: bounded for the same reason as ReportSightingJob's — the
        // queue runs one job at a time, so an unbounded wait here would stop every
        // sighting upload behind it. Shares that job's timeout seam.
        Task<string> tokenTask = AppCheckTokenProvider.GetTokenAsync(forceRefresh: TokenRefreshAttempted);
        float tokenDeadline = Time.realtimeSinceStartup + ReportSightingJob.TokenWaitTimeoutSeconds;
        while (!tokenTask.IsCompleted)
        {
            if (Time.realtimeSinceStartup >= tokenDeadline)
            {
                LastError = $"app check token timed out after {ReportSightingJob.TokenWaitTimeoutSeconds:F0}s";
                LastFailureWasNetwork = true;
                setResult(JobResult.TransientFailure);
                yield break;
            }
            yield return null;
        }

        // A failed fetch does not send — same rule, same reason, as
        // ReportSightingJob: see Job.TokenUnavailableReason. Like the timeout
        // above, no upload was attempted, so nothing is reported to Diag.
        string tokenUnavailable = TokenUnavailableReason(tokenTask);
        if (tokenUnavailable != null)
        {
            LastError = tokenUnavailable;
            LastFailureWasNetwork = true;
            setResult(JobResult.TransientFailure);
            yield break;
        }
        string appCheckToken = tokenTask.Status == TaskStatus.RanToCompletion ? tokenTask.Result : null;

        using (var req = UnityWebRequest.Post(Url, form))
        {
            if (!string.IsNullOrEmpty(appCheckToken))
                req.SetRequestHeader("X-Firebase-AppCheck", appCheckToken);

            // Tighter than the photo upload's cap (600 s and up, scaled to the
            // photo — ReportSightingJob.HardCapSecondsFor): these files are a few hundred
            // kB, and a diagnostics upload must not hold the queue's single slot
            // for long while a sighting waits behind it.
            var outcome = new RequestOutcome();
            yield return Send(req, outcome, stallSeconds: 30f, hardCapSeconds: 180f);

            if (outcome.Aborted)
            {
                LastError = "watchdog: " + outcome.Reason;
                LastFailureWasNetwork = true;
                Diag.NoteUploadResult(Name, 0, JobResult.TransientFailure);
                setResult(JobResult.TransientFailure);
                yield break;
            }

            if (req.result == UnityWebRequest.Result.Success)
            {
                LastFailureWasNetwork = false;
                string body = req.downloadHandler != null ? req.downloadHandler.text : null;
                JobResult result = CompleteResponse(req.responseCode, body);
                Diag.NoteUploadResult(Name, req.responseCode, result);
                setResult(result);
                yield break;
            }

            LastError = $"{(int)req.responseCode} {req.error}";

            if (req.result == UnityWebRequest.Result.ConnectionError)
            {
                LastFailureWasNetwork = true;
                Diag.NoteUploadResult(Name, 0, JobResult.TransientFailure);
                setResult(JobResult.TransientFailure);
                yield break;
            }

            LastFailureWasNetwork = false;
            JobResult verdict = ClassifyHttpFailure(req.responseCode);
            Diag.NoteUploadResult(Name, req.responseCode, verdict);
            setResult(verdict);
        }
    }

    /// <summary>
    /// Whether an HTTP-success response is really the diagnostics endpoint's own.
    /// It has exactly one: <c>201 {"blob": "diagnostics/…", "bytes": n}</c>
    /// (src/backend/api/endpoints/diagnostics_api.py) — a re-upload overwrites
    /// and answers 201 again, so there is no 200 replay as there is for sightings.
    /// </summary>
    internal static bool IsAcceptedResponse(long responseCode, string body)
    {
        return responseCode == 201 &&
               body != null && body.IndexOf("\"blob\"", StringComparison.Ordinal) >= 0;
    }

    /// <summary>
    /// Finishes an attempt the transport reported as an HTTP success. A
    /// <c>.sent</c> marker is for ever — the recorder never queues a marked file
    /// again — so it is written only for a response that is recognisably the
    /// endpoint's (<see cref="IsAcceptedResponse"/>), not for any 2xx: a captive
    /// portal's 200 page would otherwise mark a file sent that no server holds.
    /// Anything else is a transient failure on the server schedule.
    /// </summary>
    internal JobResult CompleteResponse(long responseCode, string body)
    {
        if (!IsAcceptedResponse(responseCode, body))
        {
            LastError = DescribeUnexpectedResponse(responseCode, body);
            LastFailureWasNetwork = false;
            return JobResult.TransientFailure;
        }
        return CompleteSuccess(responseCode);
    }

    /// <summary>
    /// The server accepted the file: write the <c>.sent</c> marker. If the marker
    /// cannot be written the attempt is reported as a transient failure — the
    /// retry re-uploads, which the endpoint treats as an overwrite, and that is
    /// cheaper than a file that looks unsent for ever.
    /// </summary>
    internal JobResult CompleteSuccess(long responseCode)
    {
        try
        {
            DiagStore.MarkSent(FilePath, DateTime.UtcNow, responseCode);
            return JobResult.Success;
        }
        catch (Exception e)
        {
            LastError = "sent marker: " + e.Message;
            LastFailureWasNetwork = false;
            return JobResult.TransientFailure;
        }
    }

    /// <summary>See <see cref="Job.ClassifyHttpFailure"/>. 400 (bad field), 404
    /// (endpoint not deployed yet) and 413 (too large) are all permanent — for
    /// this job, which means "until the recorder queues the file again".</summary>
    internal JobResult ClassifyHttpFailure(long responseCode)
    {
        return Job.ClassifyHttpFailure(responseCode, ref TokenRefreshAttempted);
    }

    protected internal override string SerializeData()
    {
        return JsonUtility.ToJson(new Data
        {
            url = Url,
            filePath = FilePath,
            name = Name,
            installId = InstallId,
            sessionId = SessionId,
            tester = Tester,
            appVersion = AppVersion,
            tokenRefreshAttempted = TokenRefreshAttempted,
        });
    }

    protected internal override void DeserializeData(string data)
    {
        var d = JsonUtility.FromJson<Data>(data);
        Url = d.url;
        FilePath = d.filePath;
        Name = d.name;
        InstallId = d.installId;
        SessionId = d.sessionId;
        Tester = d.tester;
        AppVersion = d.appVersion;
        TokenRefreshAttempted = d.tokenRefreshAttempted;
    }
}
