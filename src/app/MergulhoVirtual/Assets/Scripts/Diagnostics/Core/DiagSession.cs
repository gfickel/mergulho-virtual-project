using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

/// <summary>
/// What goes into the <c>hdr</c> line that opens every part. Filled in once on
/// the main thread at startup; only <see cref="Tester"/> changes afterwards.
/// </summary>
internal sealed class DiagHeader
{
    public string SessionId = "";
    public string InstallId = "";
    public string AppVersion = "";
    public string Git = "unknown";
    public string BuiltUtc = "";
    public string Device = "";
    public string Os = "";
    public string Build = "";
    public string Unity = "";
    public string Gpu = "";
    public int RamMb;
    public string Screen = "";
    public string Locale = "";
    public string Platform = "";

    /// <summary>ARCore app version (Android only); omitted when empty.</summary>
    public string ArCore = "";

    /// <summary>Read by the writer thread when it opens a part.</summary>
    public volatile string Tester = "";
}

/// <summary>
/// One recording session: turns lines into <c>part-NNN.jsonl</c> files in a
/// session folder, and closed parts into <c>part-NNN.jsonl.gz</c>.
///
/// <para><b>Threads.</b> Producers — any thread, including Unity's log callback
/// — only append to an in-memory <see cref="StringBuilder"/> under
/// <see cref="gate"/>; they never touch a file. A dedicated writer thread wakes
/// about once a second (immediately after an error line), swaps that builder
/// for a spare, and writes the full one to disk outside the producers' lock.
/// So the cost of recording on the main thread is the string appends and
/// nothing else, and a native crash loses at most the last second. The same
/// thread gzips closed parts and runs whatever is <see cref="Post"/>ed to it
/// (the startup sweep, retention, the share archive), in order.</para>
///
/// <para><b><see cref="Rotate"/> and <see cref="FlushNow"/> are synchronous</b>
/// on the caller's thread — they are for the moments when "within a second" is
/// not good enough: the app being backgrounded (Android may kill it right
/// after) and a tester report.</para>
///
/// <para><b>Parts.</b> A part is opened lazily by the first flush that has
/// something to write, and always starts with a fresh <c>hdr</c>. It is closed
/// when it passes <see cref="MaxPartBytes"/> or on <see cref="Rotate"/>, and
/// numbered 000, 001, … with no holes.</para>
///
/// <para><b>Time.</b> <c>t</c> is seconds since the session started, from a
/// <see cref="Stopwatch"/>: monotonic, unaffected by <c>Time.timeScale</c>, and
/// — unlike <c>Time.realtimeSinceStartupAsDouble</c> — readable from any
/// thread, which the log callback needs.</para>
///
/// No UnityEngine: EditMode tests run it with <c>useWorker: false</c>, where
/// nothing happens until the test calls <see cref="FlushNow"/> or
/// <see cref="Rotate"/> and gzip runs inline.
/// </summary>
internal sealed class DiagSession : DiagLogLimiter.ISink, IDisposable
{
    public const int DefaultMaxPartBytes = 2 * 1024 * 1024;

    /// <summary>Producers start dropping lines once this much is waiting to be
    /// written (the disk is full or the writer is wedged). Bounds memory.</summary>
    const int MaxBufferedChars = 1024 * 1024;

    const int FlushIntervalMs = 1000;
    const double HeartbeatIntervalSeconds = 10;
    const int MaxConsecutiveIoErrors = 10;

    /// <summary>Scope returned by <see cref="Line"/>; disposing it ends the line
    /// and releases the buffer lock.</summary>
    public readonly struct LineScope : IDisposable
    {
        readonly DiagSession session;

        internal LineScope(DiagSession session)
        {
            this.session = session;
        }

        public DiagJsonWriter W => session.writer;

        public void Dispose() => session.EndLine();
    }

    public string SessionId => header.SessionId;
    public string SessionDirectory => directory;
    public int MaxPartBytes = DefaultMaxPartBytes;

    /// <summary>Raised with the <c>.gz</c> path once a closed part has been
    /// gzipped — on the writer thread, or inline without one.</summary>
    public event Action<string> PartClosed;

    /// <summary>Whether the app is in the foreground; recorded in the heartbeat.</summary>
    public volatile bool Foreground = true;

    /// <summary>Wall clock, replaceable by tests.</summary>
    public Func<DateTime> UtcNow = () => DateTime.UtcNow;

    /// <summary>Session clock, replaceable by tests. Null = the stopwatch.</summary>
    public Func<double> ClockOverride;

    readonly object gate = new object();     // buffer, limiter, writer
    readonly object ioLock = new object();   // the open file
    readonly object workLock = new object(); // the posted-work queue
    readonly object heartbeatLock = new object();

    readonly string root;
    readonly string directory;
    readonly DiagHeader header;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly DiagLogLimiter limiter = new DiagLogLimiter();
    readonly DiagJsonWriter writer;
    readonly StringBuilder scratch = new StringBuilder(256);
    readonly StringBuilder headerBuilder = new StringBuilder(512);
    readonly Queue<Action> work = new Queue<Action>();
    readonly UTF8Encoding utf8 = new UTF8Encoding(false);

    StringBuilder front = new StringBuilder(32 * 1024);
    StringBuilder back = new StringBuilder(32 * 1024);
    double frontFirstT = -1;
    bool lineToScratch;
    int overflowDropped;

    FileStream stream;
    string openPartPath;
    int nextPartIndex;
    long partBytes;
    char[] charBuffer = new char[32 * 1024];
    byte[] byteBuffer = new byte[64 * 1024];
    int consecutiveIoErrors;
    volatile bool faulted;

    Thread worker;
    AutoResetEvent wake;
    volatile bool stopping;
    double lastHeartbeatT = double.NegativeInfinity;
    bool disposed;

    /// <param name="root">The <c>diagnostics/</c> folder (holds <c>last.json</c>).</param>
    /// <param name="useWorker">False = no thread; the caller flushes. For tests.</param>
    public DiagSession(string root, DiagHeader header, bool useWorker)
    {
        this.root = root;
        this.header = header;
        directory = Path.Combine(root, header.SessionId);
        Directory.CreateDirectory(directory);
        writer = new DiagJsonWriter(front);

        if (useWorker)
        {
            wake = new AutoResetEvent(false);
            worker = new Thread(WorkerLoop) { IsBackground = true, Name = "DiagWriter" };
            worker.Start();
        }
    }

    /// <summary>Seconds since the session started.</summary>
    public double Now => ClockOverride != null ? ClockOverride() : clock.Elapsed.TotalSeconds;

    /// <summary>Number of the part that is open, or that the next line will open.</summary>
    public int CurrentPartIndex
    {
        get { lock (ioLock) return nextPartIndex; }
    }

    /// <summary>True once repeated IO failures made the session give up writing.</summary>
    public bool Faulted => faulted;

    // ------------------------------------------------------------ producers

    /// <summary>
    /// Starts a line of kind <paramref name="kind"/> and returns a scope whose
    /// <see cref="LineScope.W"/> appends its members. Always <c>using</c> it.
    /// Callable from any thread; read whatever the line needs BEFORE opening it,
    /// so the lock is held only for the appends.
    /// </summary>
    public LineScope Line(string kind)
    {
        Monitor.Enter(gate);
        if (faulted || front.Length > MaxBufferedChars)
        {
            // Write into a scratch builder that is thrown away, so the caller's
            // appends stay valid and nothing grows.
            lineToScratch = true;
            overflowDropped++;
            scratch.Clear();
            writer.Buffer = scratch;
        }
        else if (front.Length == 0)
        {
            frontFirstT = Now;
        }
        writer.BeginLine(Now, kind);
        return new LineScope(this);
    }

    void EndLine()
    {
        writer.EndLine();
        if (lineToScratch)
        {
            lineToScratch = false;
            writer.Buffer = front;
        }
        Monitor.Exit(gate);
    }

    /// <summary>An <c>ev</c> line with up to ten key→value pairs (null keys are skipped).</summary>
    public void Event(string name,
        string k1 = null, DiagValue v1 = default, string k2 = null, DiagValue v2 = default,
        string k3 = null, DiagValue v3 = default, string k4 = null, DiagValue v4 = default,
        string k5 = null, DiagValue v5 = default, string k6 = null, DiagValue v6 = default,
        string k7 = null, DiagValue v7 = default, string k8 = null, DiagValue v8 = default,
        string k9 = null, DiagValue v9 = default, string k10 = null, DiagValue v10 = default)
    {
        using (LineScope line = Line("ev"))
        {
            DiagJsonWriter w = line.W;
            w.Str("name", name);
            w.Value(SafeKey(k1), v1, MaxEventStringChars);
            w.Value(SafeKey(k2), v2, MaxEventStringChars);
            w.Value(SafeKey(k3), v3, MaxEventStringChars);
            w.Value(SafeKey(k4), v4, MaxEventStringChars);
            w.Value(SafeKey(k5), v5, MaxEventStringChars);
            w.Value(SafeKey(k6), v6, MaxEventStringChars);
            w.Value(SafeKey(k7), v7, MaxEventStringChars);
            w.Value(SafeKey(k8), v8, MaxEventStringChars);
            w.Value(SafeKey(k9), v9, MaxEventStringChars);
            w.Value(SafeKey(k10), v10, MaxEventStringChars);
        }
    }

    /// <summary>
    /// <c>t</c>, <c>k</c> and <c>name</c> belong to the line itself. A pair that
    /// reuses one would produce a duplicate JSON key, and a parser keeps the LAST
    /// one — silently renaming the event. Such a key gets a trailing underscore.
    /// </summary>
    static string SafeKey(string key)
    {
        if (key == null) return null;
        if (key == "name") return "name_";
        if (key == "t") return "t_";
        if (key == "k") return "k_";
        return key;
    }

    /// <summary>Longest string value an event may carry.</summary>
    public const int MaxEventStringChars = 1000;

    /// <summary>
    /// One Unity log message. <paramref name="level"/> is I/W/E/X. Goes through
    /// the flood limiter; an error or exception also wakes the writer thread so
    /// it reaches the file at once.
    /// </summary>
    public void Log(char level, string message, string stackTrace)
    {
        lock (gate)
        {
            limiter.Offer(Now, level, message, stackTrace, this);
        }
        if (level == 'E' || level == 'X') RequestFlush();
    }

    void DiagLogLimiter.ISink.WriteLog(char level, string message, string stackTrace, int n)
    {
        // Called by the limiter with `gate` already held (Monitor is re-entrant).
        using (LineScope line = Line("log"))
        {
            DiagJsonWriter w = line.W;
            w.Str("lvl", level == 'W' ? "W" : level == 'E' ? "E" : level == 'X' ? "X" : "I");
            w.Str("msg", DiagNames.Scrub(message), DiagLogLimiter.MaxMessageChars);
            if (!string.IsNullOrEmpty(stackTrace)) w.Str("st", stackTrace, DiagLogLimiter.MaxStackChars);
            if (n > 1) w.Int("n", n);
        }
    }

    void DiagLogLimiter.ISink.WriteLogDropped(int count)
    {
        using (LineScope line = Line("ev"))
        {
            line.W.Str("name", "log_dropped");
            line.W.Int("count", count);
        }
    }

    // ------------------------------------------------------------- flushing

    /// <summary>Asks the writer thread to flush now instead of at its next tick.
    /// Without a writer thread this does nothing.</summary>
    public void RequestFlush()
    {
        AutoResetEvent w = wake;
        if (w != null && !stopping)
        {
            try { w.Set(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Writes everything buffered to the open part, on this thread.</summary>
    public void FlushNow()
    {
        lock (ioLock)
        {
            TryFlushLocked(drainLimiter: false);
        }
    }

    /// <summary>
    /// Flushes on this thread and closes the open part, which is then gzipped
    /// (on the writer thread, or inline without one). The next line opens the
    /// next part. Returns false when there was nothing to close.
    /// </summary>
    public bool Rotate()
    {
        string closed;
        lock (ioLock)
        {
            TryFlushLocked(drainLimiter: true);
            closed = ClosePartLocked();
        }
        if (closed == null) return false;
        Post(() => GzipClosedPart(closed));
        return true;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the writer thread after everything
    /// posted before it (inline without a writer thread). Exceptions are swallowed.
    /// </summary>
    public void Post(Action action)
    {
        if (action == null) return;
        if (worker == null || stopping)
        {
            try { action(); }
            catch { }
            return;
        }
        lock (workLock) work.Enqueue(action);
        RequestFlush();
    }

    /// <summary>Writes <c>last.json</c> now, on this thread.</summary>
    public void WriteHeartbeat()
    {
        try
        {
            // The main thread (pause/resume) and the writer thread (every 10 s)
            // both come through here and share one temp file.
            lock (heartbeatLock)
            {
                double t = Now;
                lastHeartbeatT = t;
                DiagStore.WriteHeartbeat(root, header.SessionId, t, Foreground, UtcNow());
            }
        }
        catch
        {
            // A heartbeat that cannot be written is not worth an error line.
        }
    }

    void TryFlushLocked(bool drainLimiter)
    {
        try
        {
            FlushLocked(drainLimiter);
            consecutiveIoErrors = 0;
        }
        catch
        {
            // Never rethrown and never logged: this runs under Unity's log
            // callback often enough that logging here would feed itself.
            if (++consecutiveIoErrors >= MaxConsecutiveIoErrors) faulted = true;

            // Close the part rather than reuse it: the next flush then opens the
            // NEXT number instead of re-creating (and truncating) this file.
            string closed = ClosePartLocked();
            if (closed != null) Post(() => GzipClosedPart(closed));
        }
    }

    void FlushLocked(bool drainLimiter)
    {
        StringBuilder full;
        double firstT;
        lock (gate)
        {
            if (drainLimiter) limiter.Drain(this);
            else limiter.Tick(Now, this);

            if (overflowDropped > 0 && !faulted && front.Length <= MaxBufferedChars)
            {
                int count = overflowDropped;
                overflowDropped = 0;
                using (LineScope line = Line("ev"))
                {
                    line.W.Str("name", "buffer_dropped");
                    line.W.Int("count", count);
                }
            }

            if (front.Length == 0) return;

            full = front;
            firstT = frontFirstT;
            front = back;
            back = full;
            frontFirstT = -1;
            writer.Buffer = front;
        }

        try
        {
            if (stream == null) OpenPart(firstT);

            int chars = full.Length;
            if (charBuffer.Length < chars) charBuffer = new char[Math.Max(chars, charBuffer.Length * 2)];
            full.CopyTo(0, charBuffer, 0, chars);

            int maxBytes = utf8.GetMaxByteCount(chars);
            if (byteBuffer.Length < maxBytes) byteBuffer = new byte[Math.Max(maxBytes, byteBuffer.Length * 2)];
            int bytes = utf8.GetBytes(charBuffer, 0, chars, byteBuffer, 0);

            stream.Write(byteBuffer, 0, bytes);
            // To the OS, not to the platter: a process that dies (native crash,
            // low-memory kill) keeps what is in the page cache, and an fsync a
            // second would be the one expensive thing in here.
            stream.Flush();
            partBytes += bytes;
        }
        finally
        {
            full.Clear();
        }

        if (partBytes >= MaxPartBytes)
        {
            string closed = ClosePartLocked();
            if (closed != null) Post(() => GzipClosedPart(closed));
        }
    }

    void OpenPart(double firstLineT)
    {
        // An existing file under this number can only be a leftover from a failed
        // open; never append behind someone else's header.
        string path = Path.Combine(directory, DiagNames.PartName(nextPartIndex));
        stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096);
        openPartPath = path;
        partBytes = 0;

        // The header carries the time of the first line it precedes, so `t` stays
        // monotonic across the part boundary, and `utc` is the wall clock of that
        // same instant — the pair is what lets a reader place the session in time.
        double now = Now;
        double t = firstLineT >= 0 && firstLineT < now ? firstLineT : now;
        DateTime utc = UtcNow().AddSeconds(-(now - t));

        headerBuilder.Clear();
        var w = new DiagJsonWriter(headerBuilder);
        w.BeginLine(t, "hdr");
        w.Str("session_id", header.SessionId);
        w.Str("install_id", header.InstallId);
        w.Str("tester", header.Tester, 80);
        w.Str("app_version", header.AppVersion);
        w.Str("git", header.Git);
        w.Str("device", header.Device);
        w.Str("os", header.Os);
        w.Str("utc", DiagNames.IsoUtc(utc));
        w.Int("part", nextPartIndex);
        w.Str("build", header.Build);
        w.Str("unity", header.Unity);
        w.Str("gpu", header.Gpu);
        w.Int("ram_mb", header.RamMb);
        w.Str("screen", header.Screen);
        w.Str("locale", header.Locale);
        w.Str("platform", header.Platform);
        if (!string.IsNullOrEmpty(header.BuiltUtc)) w.Str("built_utc", header.BuiltUtc);
        if (!string.IsNullOrEmpty(header.ArCore)) w.Str("arcore", header.ArCore);
        w.Int("schema", 1);
        w.EndLine();

        byte[] bytes = utf8.GetBytes(headerBuilder.ToString());
        stream.Write(bytes, 0, bytes.Length);
        partBytes += bytes.Length;
    }

    /// <summary>Closes the open part and returns its path; null when none is open.</summary>
    string ClosePartLocked()
    {
        if (stream == null) return null;
        try { stream.Dispose(); }
        catch { }
        stream = null;

        string closed = openPartPath;
        openPartPath = null;
        partBytes = 0;
        nextPartIndex++;
        return closed;
    }

    void GzipClosedPart(string plainPath)
    {
        string gz;
        try { gz = DiagStore.GzipFile(plainPath); }
        catch { return; }   // the plain file stays; the next start's sweep retries

        Action<string> handler = PartClosed;
        if (handler == null) return;
        try { handler(gz); }
        catch { }
    }

    // --------------------------------------------------------------- worker

    void WorkerLoop()
    {
        while (!stopping)
        {
            try { wake.WaitOne(FlushIntervalMs); }
            catch { }
            if (stopping) break;

            lock (ioLock)
            {
                TryFlushLocked(drainLimiter: false);
            }

            DrainWork();

            if (Now - lastHeartbeatT >= HeartbeatIntervalSeconds) WriteHeartbeat();
        }
    }

    void DrainWork()
    {
        while (true)
        {
            Action action;
            lock (workLock)
            {
                if (work.Count == 0) return;
                action = work.Dequeue();
            }
            try { action(); }
            catch { }
        }
    }

    /// <summary>
    /// Stops the writer thread, writes what is buffered and closes (and gzips)
    /// the open part. Called on a clean shutdown — leaving Play mode, a
    /// standalone quit. A killed process simply never gets here, which is what
    /// the startup sweep is for.
    /// </summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        stopping = true;
        if (worker != null)
        {
            try { wake.Set(); }
            catch { }
            if (!worker.Join(3000))
            {
                // Still inside a long gzip or archive; do not fight it for the file.
                return;
            }
            worker = null;
            DrainWork();
            wake.Dispose();
            wake = null;
        }

        Rotate();
        WriteHeartbeat();
    }
}
