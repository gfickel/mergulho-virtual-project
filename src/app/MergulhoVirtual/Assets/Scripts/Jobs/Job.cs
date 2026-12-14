using System;
using System.Collections;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

public enum JobResult
{
    Success,
    TransientFailure,
    PermanentFailure,
}

public abstract class Job
{
    public string Id { get; internal set; }
    public int AttemptCount { get; internal set; }
    public DateTime NextAttemptAtUtc { get; internal set; }
    public DateTime CreatedAtUtc { get; internal set; }
    public string LastError { get; internal set; }

    /// <summary>
    /// Whether the last failure was the network failing rather than the server
    /// answering. Set by the job itself (a <see cref="UnityWebRequest.Result.ConnectionError"/>
    /// or a <see cref="Send"/> watchdog abort) immediately before it returns
    /// <see cref="JobResult.TransientFailure"/>, and cleared for every other
    /// transient — a 5xx, a 408/429, or an exception thrown out of Execute.
    ///
    /// <para><b>Why the queue needs to know.</b> The two failures deserve very
    /// different patience. A server that is 500ing has earned an escalating
    /// backoff, all the way to the hour-long rung. A dead uplink has not: it is
    /// not the server's fault, it usually clears in seconds, and burning the
    /// escalating schedule on it parks the job an hour out over something the user
    /// fixed by walking back into Wi-Fi. <see cref="JobQueue"/> therefore runs a
    /// separate, gentler schedule for these, and is allowed to pull a job of this
    /// kind forward the moment connectivity returns or the app is relaunched.
    /// Neither is safe to do for a server-side failure.</para>
    /// </summary>
    public bool LastFailureWasNetwork { get; internal set; }

    /// <summary>
    /// How many server-side transient failures this job has taken, i.e. the index
    /// into the queue's escalating backoff schedule. Kept separate from
    /// <see cref="AttemptCount"/> because that one also counts network failures,
    /// which must not push a job up the escalating rungs.
    /// </summary>
    public int BackoffStep { get; internal set; }

    /// <summary>
    /// How many network failures this job has taken since its last server-side
    /// failure, i.e. the index into the queue's gentler network schedule. Reset
    /// whenever a server actually answers, and whenever the queue pulls the job
    /// forward on connectivity returning.
    /// </summary>
    public int NetworkFailureStep { get; internal set; }

    public abstract string Type { get; }

    public virtual bool RequiresNetwork => true;

    /// <summary>
    /// Which due job the queue runs first: the highest priority wins, FIFO among
    /// equals. Everything a user is waiting on stays at 0; background housekeeping
    /// (<see cref="DiagnosticsUploadJob"/>) goes below it, so a backlog of
    /// diagnostics can never sit in front of a sighting upload. It decides only
    /// which job STARTS next — a job already running is never interrupted.
    /// </summary>
    public virtual int Priority => 0;

    public abstract IEnumerator Execute(Action<JobResult> setResult);

    protected internal abstract string SerializeData();
    protected internal abstract void DeserializeData(string data);

    /// <summary>
    /// What a non-success HTTP status means for a job that authenticates with an
    /// App Check token, shared by <see cref="ReportSightingJob"/> and
    /// <see cref="DiagnosticsUploadJob"/> so the two cannot drift apart.
    ///
    /// <para>The first 401 is almost always a token that aged past its hour while
    /// the job waited: it is transient and sets <paramref name="tokenRefreshAttempted"/>,
    /// which the job persists and passes to the next attempt as
    /// <c>forceRefresh</c>. A 401 after that means a freshly minted token was
    /// refused — permanent. 5xx, 408, 429 and "no status at all" are transient;
    /// every other status is permanent.</para>
    ///
    /// <para>Keyed on the flag and NOT on <see cref="AttemptCount"/>, which also
    /// counts connection errors — see <see cref="ReportSightingJob.TokenRefreshAttempted"/>.</para>
    /// </summary>
    protected internal static JobResult ClassifyHttpFailure(long responseCode, ref bool tokenRefreshAttempted)
    {
        if (responseCode == 401)
        {
            if (tokenRefreshAttempted) return JobResult.PermanentFailure;
            tokenRefreshAttempted = true;
            return JobResult.TransientFailure;
        }

        if (responseCode >= 500 || responseCode == 408 || responseCode == 429 || responseCode == 0)
            return JobResult.TransientFailure;

        return JobResult.PermanentFailure;
    }

    /// <summary>
    /// Why a job must not send its request given how its App Check token fetch
    /// ended, or null when it may go ahead. Shared by <see cref="ReportSightingJob"/>
    /// and <see cref="DiagnosticsUploadJob"/> for the same reason as
    /// <see cref="ClassifyHttpFailure"/>. Call it only once the task has completed.
    ///
    /// <para><b>A fetch that FAILED is not a token the server refused.</b> Sending
    /// anyway uploads the whole file with no header, prod answers 401 "missing
    /// header", and <see cref="ClassifyHttpFailure"/> cannot tell that from "token
    /// rejected" — so two attempts made while Firebase could not mint a token (the
    /// app was launched with no signal, say) filed a perfectly good sighting as
    /// permanently failed. The caller reports the returned reason as a
    /// connectivity transient instead and leaves its 401 bookkeeping alone.</para>
    ///
    /// <para>A task that ran to completion with a null token is a different thing
    /// and is always allowed through: that is Firebase not being compiled in, the
    /// supported way to run against a BACKEND_DEBUG backend.</para>
    ///
    /// <para>Only the exception's type name is reported, never its message, which
    /// can quote a server response.</para>
    /// </summary>
    protected internal static string TokenUnavailableReason(Task tokenTask)
    {
        if (tokenTask.Status == TaskStatus.RanToCompletion) return null;
        if (AppCheckTokenProvider.SendWithoutTokenOnFault) return null;

        // Reading Exception also marks it observed, so the failed fetch cannot
        // resurface later as an unobserved-task error.
        Exception cause = tokenTask.Exception?.GetBaseException();
        return "app check token unavailable: " +
               (cause != null ? cause.GetType().Name : nameof(TaskCanceledException));
    }

    /// <summary>
    /// <see cref="Job.LastError"/> text for a response that came back as an HTTP
    /// success but is not what the endpoint answers — the status plus the start of
    /// the body on one line, which is normally enough to recognise a captive
    /// portal or a proxy's error page.
    /// </summary>
    protected internal static string DescribeUnexpectedResponse(long responseCode, string body)
    {
        const int maxBodyChars = 80;
        string head = body ?? "";
        if (head.Length > maxBodyChars) head = head.Substring(0, maxBodyChars);
        head = head.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return $"unexpected response: {responseCode} {head}".TrimEnd();
    }

    /// <summary>
    /// What <see cref="Send"/> decided about a request, read by the caller before
    /// it looks at <see cref="UnityWebRequest.result"/> — an aborted request reports
    /// itself as an ordinary connection error, which would otherwise be
    /// indistinguishable from the radio genuinely dropping.
    /// </summary>
    protected sealed class RequestOutcome
    {
        /// <summary>True when the watchdog gave up and called <c>Abort()</c>, or
        /// when the request could not be started at all — either way there is no
        /// server answer in <see cref="UnityWebRequest.result"/> to read.</summary>
        public bool Aborted;

        /// <summary>Human-readable reason, suitable for <see cref="Job.LastError"/>.</summary>
        public string Reason;
    }

    /// <summary>
    /// Sends <paramref name="req"/> and aborts it if it stops making progress, or
    /// exceeds a hard cap. Every job type must go through this instead of
    /// <c>yield return req.SendWebRequest()</c>.
    ///
    /// <para><b>The failure this prevents.</b> A bare <c>SendWebRequest()</c> with
    /// no timeout never finishes on a half-open TCP socket — routine on mobile data
    /// when the radio hands off or the carrier NAT drops the flow: the peer never
    /// sends a FIN, so the request neither succeeds nor errors. The queue runs one
    /// job at a time, so that single request leaves <c>running = true</c> forever
    /// and silently stops every other queued job for the life of the process. No
    /// log line, no failed/ file, nothing on screen: the sighting simply never
    /// goes.</para>
    ///
    /// <para><b>Why a stall watchdog and not a flat deadline.</b> A multi-megabyte
    /// original photo over a slow link legitimately takes minutes, and killing it
    /// while it is making progress would turn a slow upload into an upload that
    /// never completes. So the clock that matters is time <em>without</em> bytes
    /// moving, measured on the byte counters rather than the coarse float
    /// <c>uploadProgress</c> (which quantises and can sit still across a genuinely
    /// progressing chunk). <paramref name="hardCapSeconds"/> is the backstop for the
    /// pathological case where bytes trickle forever.</para>
    /// </summary>
    /// <param name="outcome">Filled in by this method; must be non-null.</param>
    /// <param name="stallSeconds">Seconds with no byte moving at all before the
    /// request is abandoned. 45s is well past any plausible server think-time for
    /// these endpoints and well short of a user's patience.</param>
    /// <param name="hardCapSeconds">Total wall-clock ceiling. 300s suits a small
    /// JSON POST; a photo upload passes a larger value.</param>
    protected static IEnumerator Send(UnityWebRequest req, RequestOutcome outcome,
                                      float stallSeconds = 45f, float hardCapSeconds = 300f)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));
        if (outcome == null) throw new ArgumentNullException(nameof(outcome));

        outcome.Aborted = false;
        outcome.Reason = null;

        // A second line of defence, not the primary one: UnityWebRequest's own
        // timeout is enforced by the native transport, so it still fires if this
        // coroutine is starved (a long GC pause, a stalled frame, a scene that
        // stops pumping). It is set to the hard cap rather than the stall window
        // because it cannot tell "slow but progressing" from "wedged".
        req.timeout = (int)hardCapSeconds;

        float startedAt = Time.realtimeSinceStartup;
        float lastProgressAt = startedAt;
        ulong lastBytes = 0;

        // SendWebRequest can throw synchronously (InvalidOperationException for an
        // insecure http:// URL in a non-development build, for one). This method
        // is a nested coroutine that Unity pumps itself, outside the try/catch
        // JobQueue.RunJob puts around the job's own MoveNext — a throw here would
        // terminate the queue's run loop with `running` stuck true. So it is
        // caught here and handed back like any other request that produced no
        // server answer.
        try
        {
            req.SendWebRequest();
        }
        catch (Exception e)
        {
            outcome.Aborted = true;
            outcome.Reason = "send failed: " + e.GetType().Name + ": " + e.Message;
            yield break;
        }

        while (!req.isDone)
        {
            yield return null;

            // Re-checked before the clocks are read, not only at the top of the
            // loop: the frame that just passed can be arbitrarily long. Both clocks
            // keep running while the app is in the background, so a user who
            // submits, switches away and returns ten minutes later resumes here
            // with the upload long finished AND both deadlines long past — and the
            // completed 201 used to be reported as a watchdog abort, uploading the
            // whole photo a second time.
            if (req.isDone) break;

            // realtimeSinceStartup, never Time.time: Time.time is scaled by
            // Time.timeScale, so a paused or slowed game would stretch or freeze
            // the watchdog exactly when a wedged request most needs killing.
            float now = Time.realtimeSinceStartup;
            ulong bytes = req.uploadedBytes + req.downloadedBytes;
            if (bytes > lastBytes)
            {
                lastBytes = bytes;
                lastProgressAt = now;
            }

            if (now - lastProgressAt >= stallSeconds)
            {
                outcome.Aborted = true;
                outcome.Reason = $"stalled {now - lastProgressAt:F0}s with no bytes transferred ({bytes} byte(s) moved)";
            }
            else if (now - startedAt >= hardCapSeconds)
            {
                outcome.Aborted = true;
                outcome.Reason = $"exceeded the {hardCapSeconds:F0}s hard cap ({bytes} byte(s) moved)";
            }

            if (outcome.Aborted)
            {
                req.Abort();
                break;
            }
        }
    }
}

/// <summary>
/// The persisted wrapper around one job: the queue's own bookkeeping plus the
/// job's type-specific payload as a nested JSON string (JsonUtility cannot
/// deserialize polymorphically, hence the discriminator + nested string).
///
/// <para><b>Fields are added here, never renamed or removed.</b> JsonUtility
/// leaves a key it does not find at the field's default, so a job file written by
/// an older build still loads into a newer envelope — every field added since the
/// first release (<c>lastFailureWasNetwork</c>, <c>backoffStep</c>,
/// <c>networkFailureStep</c>) reads back as false/0 from such a file, which is
/// exactly the "never failed yet" state. Rename one and every job already sitting
/// on a user's disk silently loses that value on reload instead.</para>
/// </summary>
[Serializable]
internal struct JobEnvelope
{
    public string type;
    public string id;
    public int attemptCount;
    public long nextAttemptAtUtcTicks;
    public long createdAtUtcTicks;
    public string lastError;
    public string data;

    // ---- Added for the network-vs-server backoff split -----------------------
    public bool lastFailureWasNetwork;
    public int backoffStep;
    public int networkFailureStep;
}
