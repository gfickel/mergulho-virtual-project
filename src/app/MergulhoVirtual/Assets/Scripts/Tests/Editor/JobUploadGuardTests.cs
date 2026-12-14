using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;

/// <summary>
/// The upload jobs against a real HTTP peer: what they do when the App Check
/// token cannot be had, when a "success" is not the backend's, when the file is
/// empty, and what <see cref="Job.Send"/> reports about a request.
///
/// <para><b>Why these do not use the TestJob double.</b> Every defect covered
/// here lives between the job and the transport — whether a request goes out at
/// all, with which header, and how the answer is read — which is exactly the
/// part <c>JobQueueTests.TestJob</c> replaces. So the real jobs run against
/// <see cref="LoopbackServer"/>, a one-thread HTTP responder on 127.0.0.1 that
/// counts the requests it receives and answers with whatever the test set.
/// Nothing leaves the machine.</para>
///
/// <para>The fixture runs with <see cref="AppCheckTokenProvider.SendWithoutTokenOnFault"/>
/// FALSE — a player's value, not the editor's — because the player behaviour is
/// what is under test. The one test of the editor behaviour sets it back.</para>
/// </summary>
public class JobUploadGuardTests
{
    const string CreatedBody = "{\"registro\":\"abc\",\"status\":\"created\",\"avistamento\":{}}";
    const string ReplayBody = "{\"registro\":\"abc\",\"status\":\"already_exists\",\"avistamento\":{}}";
    const string DiagnosticsBody = "{\"blob\":\"diagnostics/i/s/part-000.jsonl.gz\",\"bytes\":4}";
    const string HtmlBody = "<!DOCTYPE html>\r\n<html>\n<head><title>Wi-Fi login</title></head>\n" +
                            "<body>Sign in to continue. Padding so the body is well past eighty characters.</body></html>";

    string tempRoot;
    GameObject host;
    JobQueue queue;
    LoopbackServer server;
    bool savedSendWithoutTokenOnFault;
    float savedTokenWaitTimeout;
    DiagController savedDiagController;
    JobResult? result;

    [SetUp]
    public void SetUp()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "mv-jobguard-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        JobQueue.TestRootOverride = tempRoot;
        JobQueue.Instance = null;
        host = new GameObject("JobServices-guard-test");
        queue = host.AddComponent<JobQueue>();
        queue.IsOnlineOverride = () => true;

        savedTokenWaitTimeout = ReportSightingJob.TokenWaitTimeoutSeconds;
        savedSendWithoutTokenOnFault = AppCheckTokenProvider.SendWithoutTokenOnFault;
        AppCheckTokenProvider.SendWithoutTokenOnFault = false;
        AppCheckTokenProvider.TokenOverride = _ => Task.FromResult("test-token");

        // No recorder: Diag.UploadsSuspended reads false and NoteUploadResult is a no-op.
        savedDiagController = Diag.Controller;
        Diag.Controller = null;

        server = new LoopbackServer();
        result = null;
    }

    [TearDown]
    public void TearDown()
    {
        server?.Dispose();
        if (host != null) UnityEngine.Object.DestroyImmediate(host);
        JobQueue.Instance = null;
        JobQueue.TestRootOverride = null;
        // Process-wide statics: leaving any of them set would leak into every
        // later test in the run.
        AppCheckTokenProvider.TokenOverride = null;
        AppCheckTokenProvider.SendWithoutTokenOnFault = savedSendWithoutTokenOnFault;
        ReportSightingJob.TokenWaitTimeoutSeconds = savedTokenWaitTimeout;
        Diag.Controller = savedDiagController;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
        catch { }
    }

    // ---------- fixture helpers ----------

    ReportSightingJob NewSightingJob(byte[] photo = null)
    {
        string imagePath = Path.Combine(tempRoot, "photo.jpg");
        File.WriteAllBytes(imagePath, photo ?? new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        return new ReportSightingJob
        {
            Id = "sighting",
            Url = server.Url("/api/v1/avistamentos"),
            ImagePath = imagePath,
            MimeType = "image/jpeg",
            BeachName = "Sueste",
            IdempotencyKey = "abc",
        };
    }

    DiagnosticsUploadJob NewDiagnosticsJob(byte[] content = null)
    {
        string filePath = Path.Combine(tempRoot, "part-000.jsonl.gz");
        File.WriteAllBytes(filePath, content ?? new byte[] { 0x1F, 0x8B, 0x08, 0x00 });
        return new DiagnosticsUploadJob
        {
            Id = "diag",
            Url = server.Url(DiagnosticsUploadJob.EndpointPath),
            FilePath = filePath,
            Name = "part-000.jsonl.gz",
            InstallId = "0123456789abcdef0123456789abcdef",
            SessionId = "20200101T000000Z-aaaaaa",
        };
    }

    /// <summary>Runs one attempt of <paramref name="job"/> outside the queue and
    /// leaves what it reported in <see cref="result"/>.</summary>
    IEnumerator Execute(Job job)
    {
        result = null;
        return Flatten(job.Execute(r => result = r));
    }

    /// <summary>Runs a coroutine and the coroutines it yields (Job.Send), one
    /// step per MoveNext, so the test runner only ever sees <c>yield return null</c>.</summary>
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

    static Task<string> FaultedToken(Exception e)
    {
        var source = new TaskCompletionSource<string>();
        source.SetException(e);
        return source.Task;
    }

    static Task<string> CanceledToken()
    {
        var source = new TaskCompletionSource<string>();
        source.SetCanceled();
        return source.Task;
    }

    // ---------- 1. a failed token fetch is not a rejected token ----------

    /// <summary>
    /// The island scenario: the app was opened with no signal, so Firebase cannot
    /// mint a token. Sending anyway got a 401 "missing header" from prod, and two
    /// of those filed the sighting as permanently failed.
    /// </summary>
    [UnityTest]
    public IEnumerator ReportSightingJob_AFaultedTokenFetchSendsNothingAndIsAConnectivityTransient()
    {
        AppCheckTokenProvider.TokenOverride =
            _ => FaultedToken(new InvalidOperationException("SECRET server said: quota exceeded for project 42"));
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.AreEqual(0, server.Requests, "the photo must not be uploaded into a certain 401");
        Assert.IsTrue(job.LastFailureWasNetwork, "the gentle schedule, pulled forward when signal returns");
        Assert.IsFalse(job.TokenRefreshAttempted, "no token was rejected, so the one 401 retry is not spent");
        Assert.AreEqual("app check token unavailable: InvalidOperationException", job.LastError,
            "the exception's type only — its message can quote a server response");
        Assert.IsTrue(File.Exists(job.ImagePath));
    }

    [UnityTest]
    public IEnumerator ReportSightingJob_ACanceledTokenFetchIsTreatedLikeAFaultedOne()
    {
        AppCheckTokenProvider.TokenOverride = _ => CanceledToken();
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.AreEqual(0, server.Requests);
        Assert.IsTrue(job.LastFailureWasNetwork);
        Assert.IsFalse(job.TokenRefreshAttempted);
        Assert.AreEqual("app check token unavailable: TaskCanceledException", job.LastError);
    }

    /// <summary>
    /// The same thing through the queue, for as many attempts as it takes to have
    /// failed permanently under the old behaviour (two): the sighting is still
    /// pending, nothing is in failed/, and it is on the connectivity schedule.
    /// </summary>
    [UnityTest]
    public IEnumerator ReportSightingJob_RepeatedTokenFaultsNeverFailTheSightingPermanently()
    {
        AppCheckTokenProvider.TokenOverride = _ => FaultedToken(new TimeoutException("no network"));
        ReportSightingJob job = NewSightingJob();
        Assert.IsTrue(queue.Enqueue(job));

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            job.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(-1);
            yield return queue.RunOnceForTests();
            Assert.AreEqual(attempt, job.AttemptCount, "the attempt ran");
        }

        Assert.AreEqual(1, queue.PendingCount, "still queued");
        Assert.AreEqual(0, queue.ListFailed(ReportSightingJob.JobType).Count, "and not shown as Falhou");
        Assert.AreEqual(0, server.Requests);
        Assert.AreEqual(0, job.BackoffStep, "the server-side schedule is untouched");
        Assert.AreEqual(3, job.NetworkFailureStep);
        Assert.IsFalse(job.TokenRefreshAttempted);
    }

    /// <summary>
    /// The editor default. Firebase compiled in with no debug token configured
    /// faults every fetch, and that setup works against a LAN BACKEND_DEBUG
    /// backend only because the header-less request still goes out.
    /// </summary>
    [UnityTest]
    public IEnumerator ReportSightingJob_WithTheEditorFlagAFaultedTokenFetchStillSendsWithoutTheHeader()
    {
        AppCheckTokenProvider.SendWithoutTokenOnFault = true;
        AppCheckTokenProvider.TokenOverride = _ => FaultedToken(new InvalidOperationException("no debug token"));
        server.Respond(201, "application/json", CreatedBody);
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(1, server.Requests, "sent, as before");
        Assert.IsFalse(server.LastRequestHasHeader("X-Firebase-AppCheck"));
        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
    }

    /// <summary>
    /// Firebase not compiled in: the fetch completes normally with no token. That
    /// is the supported local-backend workflow and must keep sending, in a player
    /// too.
    /// </summary>
    [UnityTest]
    public IEnumerator ReportSightingJob_ATokenFetchThatCompletesWithNullStillSendsWithoutTheHeader()
    {
        AppCheckTokenProvider.TokenOverride = _ => Task.FromResult<string>(null);
        server.Respond(201, "application/json", CreatedBody);
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(1, server.Requests);
        Assert.IsFalse(server.LastRequestHasHeader("X-Firebase-AppCheck"));
        Assert.IsTrue(server.LastRequestHasHeader("Idempotency-Key"), "sanity: the header probe does see headers");
        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
    }

    [UnityTest]
    public IEnumerator DiagnosticsUploadJob_AFaultedTokenFetchSendsNothingAndIsAConnectivityTransient()
    {
        AppCheckTokenProvider.TokenOverride = _ => FaultedToken(new InvalidOperationException("SECRET detail"));
        DiagnosticsUploadJob job = NewDiagnosticsJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.AreEqual(0, server.Requests);
        Assert.IsTrue(job.LastFailureWasNetwork);
        Assert.IsFalse(job.TokenRefreshAttempted);
        Assert.AreEqual("app check token unavailable: InvalidOperationException", job.LastError);
        Assert.IsFalse(DiagStore.IsSent(job.FilePath));
    }

    [UnityTest]
    public IEnumerator DiagnosticsUploadJob_WithTheEditorFlagAFaultedTokenFetchStillSends()
    {
        AppCheckTokenProvider.SendWithoutTokenOnFault = true;
        AppCheckTokenProvider.TokenOverride = _ => FaultedToken(new InvalidOperationException("no debug token"));
        server.Respond(201, "application/json", DiagnosticsBody);
        DiagnosticsUploadJob job = NewDiagnosticsJob();

        yield return Execute(job);

        Assert.AreEqual(1, server.Requests);
        Assert.IsFalse(server.LastRequestHasHeader("X-Firebase-AppCheck"));
        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
    }

    // ---------- 2. Job.Send: a finished request is not an aborted one ----------

    /// <summary>
    /// The user submits, switches apps and comes back ten minutes later. The frame
    /// Send was parked in has "lasted" ten minutes: the request completed during
    /// it AND both watchdog clocks ran out during it. Reproduced by not resuming
    /// Send until the request is done and a (tiny) hard cap has long passed.
    /// </summary>
    [UnityTest]
    public IEnumerator Send_ARequestThatFinishedWhileBothClocksRanOutIsNotReportedAsAborted()
    {
        server.Respond(201, "application/json", CreatedBody);
        using (UnityWebRequest req = UnityWebRequest.Get(server.Url("/probe")))
        {
            // (int)0.05f == 0, which UnityWebRequest.timeout reads as "no
            // timeout", so the transport's own deadline stays out of the way.
            var probe = new SendProbeJob { Request = req, StallSeconds = 0.05f, HardCapSeconds = 0.05f };
            IEnumerator run = Flatten(probe.Execute(_ => { }));

            Assert.IsTrue(run.MoveNext(), "Send is parked on its first yield with the request in flight");

            float sentAt = Time.realtimeSinceStartup;
            while ((!req.isDone || Time.realtimeSinceStartup - sentAt < 0.25f) &&
                   Time.realtimeSinceStartup - sentAt < 20f)
                yield return null;
            Assert.IsTrue(req.isDone, "precondition: the request completed while Send was not being pumped");

            while (run.MoveNext()) yield return null;

            Assert.IsTrue(probe.Finished);
            Assert.IsFalse(probe.Aborted,
                "a completed request must be handed back as completed, whatever the clocks say: " + probe.Reason);
            Assert.AreEqual(201, req.responseCode);
        }
    }

    // ---------- 4. the photo's hard cap scales with its size ----------

    [Test]
    public void ReportSightingJob_TheHardCapIsTenMinutesAndGrowsWithThePhoto()
    {
        Assert.AreEqual(600f, ReportSightingJob.HardCapSecondsFor(0));
        Assert.AreEqual(600f, ReportSightingJob.HardCapSecondsFor(300 * 1024), "a typical phone photo");
        Assert.AreEqual(600f, ReportSightingJob.HardCapSecondsFor(600 * 4096), "the crossover");

        // The case that could never complete: ~800 s at 10 kB/s, cut off at 600.
        Assert.Greater(ReportSightingJob.HardCapSecondsFor(8 * 1024 * 1024), 8 * 1024 * 1024 / 10240f);

        float largest = ReportSightingJob.HardCapSecondsFor(20 * 1024 * 1024);
        Assert.AreEqual(5120f, largest, 0.5f, "20 MB, the form's limit: ~85 minutes");

        float extreme = ReportSightingJob.HardCapSecondsFor(int.MaxValue);
        Assert.IsFalse(float.IsInfinity(extreme) || float.IsNaN(extreme), "Send casts it to int for req.timeout");
        Assert.Greater((int)extreme, 0);
    }

    // ---------- 5. only the backend's own answer counts as uploaded ----------

    [UnityTest]
    public IEnumerator ReportSightingJob_A201WithTheBackendsBodySucceedsAndDeletesThePhoto()
    {
        server.Respond(201, "application/json", CreatedBody);
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.AreEqual(1, server.Requests);
        Assert.IsTrue(server.LastRequestHasHeader("X-Firebase-AppCheck"), "the token went out with it");
        Assert.IsFalse(File.Exists(job.ImagePath), "the photo is the job's to delete once the backend has it");
    }

    [UnityTest]
    public IEnumerator ReportSightingJob_A200IdempotentReplaySucceeds()
    {
        server.Respond(200, "application/json", ReplayBody);
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.IsFalse(File.Exists(job.ImagePath));
    }

    /// <summary>
    /// A captive portal, or a page reached through a redirect from something in
    /// front of the backend. UnityWebRequest calls it Success; the photo used to
    /// be deleted on the strength of it.
    /// </summary>
    [UnityTest]
    public IEnumerator ReportSightingJob_A200HtmlPageIsTransientAndKeepsThePhoto()
    {
        server.Respond(200, "text/html", HtmlBody);
        ReportSightingJob job = NewSightingJob();

        yield return Execute(job);

        Assert.AreEqual(1, server.Requests, "precondition: the page really was served");
        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.IsTrue(File.Exists(job.ImagePath), "the only copy of the sighting is still on disk");
        Assert.IsFalse(job.LastFailureWasNetwork, "something answered, so the server schedule");
        Assert.IsFalse(job.TokenRefreshAttempted);
        StringAssert.StartsWith("unexpected response: 200 <!DOCTYPE html>", job.LastError);
        Assert.IsFalse(job.LastError.Contains("\n") || job.LastError.Contains("\r"), "one line");
        Assert.LessOrEqual(job.LastError.Length, "unexpected response: 200 ".Length + 80);
    }

    [Test]
    public void ReportSightingJob_OnlyA200Or201CarryingRegistroIsAccepted()
    {
        Assert.IsTrue(ReportSightingJob.IsAcceptedResponse(201, CreatedBody));
        Assert.IsTrue(ReportSightingJob.IsAcceptedResponse(200, ReplayBody));

        Assert.IsFalse(ReportSightingJob.IsAcceptedResponse(200, HtmlBody));
        Assert.IsFalse(ReportSightingJob.IsAcceptedResponse(201, ""));
        Assert.IsFalse(ReportSightingJob.IsAcceptedResponse(201, null));
        Assert.IsFalse(ReportSightingJob.IsAcceptedResponse(200, "{\"count\":3}"), "another endpoint's JSON");
        Assert.IsFalse(ReportSightingJob.IsAcceptedResponse(202, CreatedBody), "not a status the endpoint has");
        Assert.IsFalse(ReportSightingJob.IsAcceptedResponse(204, CreatedBody));
    }

    [UnityTest]
    public IEnumerator DiagnosticsUploadJob_A201WithTheBackendsBodyMarksTheFileSent()
    {
        server.Respond(201, "application/json", DiagnosticsBody);
        DiagnosticsUploadJob job = NewDiagnosticsJob();

        yield return Execute(job);

        Assert.AreEqual(JobResult.Success, result, "LastError: " + job.LastError);
        Assert.IsTrue(DiagStore.IsSent(job.FilePath));
        Assert.IsTrue(File.Exists(job.FilePath), "the data file is never deleted by the job");
    }

    /// <summary>A <c>.sent</c> marker is for ever — the recorder never queues a
    /// marked file again — so a portal's 200 must not write one.</summary>
    [UnityTest]
    public IEnumerator DiagnosticsUploadJob_A200HtmlPageDoesNotMarkTheFileSent()
    {
        server.Respond(200, "text/html", HtmlBody);
        DiagnosticsUploadJob job = NewDiagnosticsJob();

        yield return Execute(job);

        Assert.AreEqual(1, server.Requests, "precondition: the page really was served");
        Assert.AreEqual(JobResult.TransientFailure, result);
        Assert.IsFalse(DiagStore.IsSent(job.FilePath));
        Assert.IsFalse(job.LastFailureWasNetwork);
        StringAssert.StartsWith("unexpected response: 200 <!DOCTYPE html>", job.LastError);
    }

    [Test]
    public void DiagnosticsUploadJob_OnlyA201CarryingBlobIsAccepted()
    {
        Assert.IsTrue(DiagnosticsUploadJob.IsAcceptedResponse(201, DiagnosticsBody));

        Assert.IsFalse(DiagnosticsUploadJob.IsAcceptedResponse(200, DiagnosticsBody), "the endpoint has no 200");
        Assert.IsFalse(DiagnosticsUploadJob.IsAcceptedResponse(201, HtmlBody));
        Assert.IsFalse(DiagnosticsUploadJob.IsAcceptedResponse(201, CreatedBody), "the sighting endpoint's JSON");
        Assert.IsFalse(DiagnosticsUploadJob.IsAcceptedResponse(201, null));

        var job = NewDiagnosticsJob();
        Assert.AreEqual(JobResult.TransientFailure, job.CompleteResponse(204, ""));
        Assert.IsFalse(DiagStore.IsSent(job.FilePath));
        Assert.AreEqual("unexpected response: 204", job.LastError);
    }

    // ---------- 6. a zero-byte payload can never succeed ----------

    [UnityTest]
    public IEnumerator ReportSightingJob_AnEmptyPhotoIsAPermanentFailureNotAnHourlyRetry()
    {
        ReportSightingJob job = NewSightingJob(photo: new byte[0]);

        yield return Execute(job);

        Assert.AreEqual(JobResult.PermanentFailure, result);
        Assert.AreEqual("file is empty", job.LastError);
        Assert.IsFalse(job.LastFailureWasNetwork);
        Assert.AreEqual(0, server.Requests);
    }

    [UnityTest]
    public IEnumerator DiagnosticsUploadJob_AnEmptyFileIsAPermanentFailureNotAnHourlyRetry()
    {
        DiagnosticsUploadJob job = NewDiagnosticsJob(content: new byte[0]);

        yield return Execute(job);

        Assert.AreEqual(JobResult.PermanentFailure, result);
        Assert.AreEqual("file is empty", job.LastError);
        Assert.IsFalse(job.LastFailureWasNetwork);
        Assert.AreEqual(0, server.Requests);
        Assert.IsFalse(DiagStore.IsSent(job.FilePath));
    }

    // ---------- test doubles ----------

    /// <summary>Exposes the protected <see cref="Job.Send"/> so a test can hand
    /// it a request and read what it decided.</summary>
    sealed class SendProbeJob : Job
    {
        public UnityWebRequest Request;
        public float StallSeconds = 45f;
        public float HardCapSeconds = 300f;
        public bool Finished;
        public bool Aborted;
        public string Reason;

        public override string Type => "SendProbe";

        public override IEnumerator Execute(Action<JobResult> setResult)
        {
            var outcome = new RequestOutcome();
            yield return Send(Request, outcome, StallSeconds, HardCapSeconds);
            Aborted = outcome.Aborted;
            Reason = outcome.Reason;
            Finished = true;
            setResult(outcome.Aborted ? JobResult.TransientFailure : JobResult.Success);
        }

        protected internal override string SerializeData() => "{}";
        protected internal override void DeserializeData(string data) { }
    }

    /// <summary>
    /// A minimal HTTP/1.1 responder on 127.0.0.1: one thread, one request per
    /// connection, the same canned answer for every request. It exists so a test
    /// can see whether a job sent anything and with which headers, and can choose
    /// the status and body the job gets back.
    /// </summary>
    sealed class LoopbackServer : IDisposable
    {
        readonly TcpListener listener;
        readonly Thread thread;
        readonly object gate = new object();
        volatile bool stopped;
        int requests;
        string lastHead = "";
        int status = 201;
        string contentType = "application/json";
        string body = "{}";

        public LoopbackServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(Serve) { IsBackground = true, Name = "mv-test-loopback-http" };
            thread.Start();
        }

        public int Port { get; }

        public string Url(string path) => "http://127.0.0.1:" + Port + path;

        /// <summary>How many requests have arrived (counted once the request
        /// line and headers are in).</summary>
        public int Requests => Volatile.Read(ref requests);

        public void Respond(int withStatus, string withContentType, string withBody)
        {
            lock (gate)
            {
                status = withStatus;
                contentType = withContentType;
                body = withBody;
            }
        }

        public bool LastRequestHasHeader(string name)
        {
            string head;
            lock (gate) head = lastHead;
            return head.IndexOf("\r\n" + name + ":", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void Dispose()
        {
            stopped = true;
            try { listener.Stop(); } catch { }
            thread.Join(2000);
        }

        void Serve()
        {
            // Polls rather than blocking in Accept, so Dispose never depends on
            // how the runtime unblocks a pending accept.
            while (!stopped)
            {
                try
                {
                    if (!listener.Pending()) { Thread.Sleep(2); continue; }
                    using (TcpClient client = listener.AcceptTcpClient()) Handle(client);
                }
                catch (Exception)
                {
                    // A client that went away mid-request, or the listener being
                    // stopped under us: neither is this server's problem.
                }
            }
        }

        void Handle(TcpClient client)
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            NetworkStream stream = client.GetStream();

            var received = new List<byte>();
            var buffer = new byte[16 * 1024];
            int headEnd = -1;
            while (headEnd < 0)
            {
                int n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) return;
                for (int i = 0; i < n; i++) received.Add(buffer[i]);
                headEnd = IndexOfBlankLine(received);
            }

            string head = Encoding.ASCII.GetString(received.ToArray(), 0, headEnd);
            int answerStatus;
            string answerType, answerBody;
            lock (gate)
            {
                lastHead = head;
                answerStatus = status;
                answerType = contentType;
                answerBody = body;
            }
            Interlocked.Increment(ref requests);

            if (head.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                Write(stream, "HTTP/1.1 100 Continue\r\n\r\n");

            // Drain the body before answering, so closing the socket afterwards
            // cannot reset a client that is still writing.
            long remaining = ContentLength(head) - (received.Count - (headEnd + 4));
            while (remaining > 0)
            {
                int n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                remaining -= n;
            }

            byte[] payload = Encoding.UTF8.GetBytes(answerBody ?? "");
            Write(stream,
                "HTTP/1.1 " + answerStatus + (answerStatus == 201 ? " Created" : " OK") + "\r\n" +
                "Content-Type: " + answerType + "\r\n" +
                "Content-Length: " + payload.Length + "\r\n" +
                "Connection: close\r\n\r\n");
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        static void Write(NetworkStream stream, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        static int IndexOfBlankLine(List<byte> bytes)
        {
            for (int i = 0; i + 3 < bytes.Count; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        static long ContentLength(string head)
        {
            const string key = "\r\ncontent-length:";
            int at = head.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return 0;
            int from = at + key.Length;
            int to = head.IndexOf("\r\n", from, StringComparison.Ordinal);
            string value = to < 0 ? head.Substring(from) : head.Substring(from, to - from);
            return long.TryParse(value.Trim(), out long length) ? length : 0;
        }
    }
}
