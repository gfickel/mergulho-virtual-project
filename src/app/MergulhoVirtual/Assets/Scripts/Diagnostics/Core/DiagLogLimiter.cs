using System;

/// <summary>
/// Flood control for the Unity log stream: collapses consecutive identical
/// messages and enforces a budget, so an exception thrown every frame cannot
/// fill the disk.
///
/// <para><b>Collapsing.</b> The first occurrence of a message is written at
/// once (an error must reach the file immediately, not when the next different
/// message happens to arrive). Identical messages that follow are only counted,
/// and written as ONE more line carrying <c>n</c> when a different message
/// arrives or about a second has passed. So every <c>log</c> line stands for
/// <c>n</c> occurrences (1 when <c>n</c> is absent), and a 30 fps exception
/// becomes one line per second instead of thirty.</para>
///
/// <para><b>Budget.</b> Two token buckets, both must have room: lines
/// (<see cref="LinesPerSecond"/> sustained, <see cref="BurstLines"/> burst) and
/// characters (<see cref="CharsPerSecond"/>, <see cref="BurstChars"/>) — the
/// second because thirty 6 kB stack traces a second is still 650 MB an hour.
/// What does not fit is counted and reported as one
/// <c>{"k":"ev","name":"log_dropped","count":N}</c> line as soon as there is
/// room again.</para>
///
/// Pure logic: time comes in as a parameter and output goes to an
/// <see cref="ISink"/>, so EditMode tests drive it directly. Not thread-safe;
/// <see cref="DiagSession"/> calls it under its buffer lock.
/// </summary>
internal sealed class DiagLogLimiter
{
    public interface ISink
    {
        /// <summary><paramref name="n"/> is how many occurrences the line stands
        /// for; <paramref name="stackTrace"/> is null for a repeat line.</summary>
        void WriteLog(char level, string message, string stackTrace, int n);

        void WriteLogDropped(int count);
    }

    public const int MaxMessageChars = 2000;
    public const int MaxStackChars = 4000;

    /// <summary>Fixed per-line overhead charged against the character budget
    /// (the JSON scaffolding around the message).</summary>
    const int LineOverheadChars = 40;

    /// <summary>Counted repeats are written out once this old, even if the same
    /// message is still arriving.</summary>
    public double RepeatFlushSeconds = 1.0;

    public double LinesPerSecond = 30;
    public double BurstLines = 150;
    public double CharsPerSecond = 8000;
    public double BurstChars = 200000;

    double lineTokens;
    double charTokens;
    double lastRefill;
    bool started;

    string lastMessage;
    char lastLevel;
    bool hasLast;
    int repeats;
    double repeatsSince;

    int dropped;

    /// <summary>Lines dropped and not yet reported through the sink.</summary>
    public int PendingDropped => dropped;

    /// <summary>Feed one log message.</summary>
    public void Offer(double now, char level, string message, string stackTrace, ISink sink)
    {
        if (message == null) message = "";
        Refill(now);

        if (hasLast && level == lastLevel && string.Equals(message, lastMessage, StringComparison.Ordinal))
        {
            if (repeats == 0) repeatsSince = now;
            repeats++;
            return;
        }

        FlushRepeats(sink);

        hasLast = true;
        lastMessage = message;
        lastLevel = level;
        Emit(level, message, stackTrace, 1, sink);
    }

    /// <summary>
    /// Call about once a second even when no log arrives: writes out counted
    /// repeats that are old enough, and the dropped marker once there is room.
    /// </summary>
    public void Tick(double now, ISink sink)
    {
        Refill(now);
        if (repeats > 0 && now - repeatsSince >= RepeatFlushSeconds) FlushRepeats(sink);
        if (dropped > 0 && lineTokens >= 1) ReportDropped(sink);
    }

    /// <summary>Writes whatever is still being held back (counted repeats, the
    /// dropped marker) regardless of age or budget. For the last flush before a
    /// part is closed.</summary>
    public void Drain(ISink sink)
    {
        if (repeats > 0)
        {
            int n = repeats;
            repeats = 0;
            ReportDropped(sink);
            sink.WriteLog(lastLevel, lastMessage, null, n);
        }
        ReportDropped(sink);
    }

    void FlushRepeats(ISink sink)
    {
        if (repeats == 0) return;
        int n = repeats;
        repeats = 0;
        // No stack trace on a repeat line: the first occurrence carried it.
        Emit(lastLevel, lastMessage, null, n, sink);
    }

    void Emit(char level, string message, string stackTrace, int n, ISink sink)
    {
        int cost = LineOverheadChars + Math.Min(message.Length, MaxMessageChars);
        if (stackTrace != null) cost += Math.Min(stackTrace.Length, MaxStackChars);

        if (lineTokens < 1 || charTokens < cost)
        {
            dropped += n;
            return;
        }

        lineTokens -= 1;
        charTokens -= cost;
        ReportDropped(sink);
        sink.WriteLog(level, message, stackTrace, n);
    }

    void ReportDropped(ISink sink)
    {
        if (dropped == 0) return;
        int count = dropped;
        dropped = 0;
        sink.WriteLogDropped(count);
    }

    void Refill(double now)
    {
        if (!started)
        {
            started = true;
            lastRefill = now;
            lineTokens = BurstLines;
            charTokens = BurstChars;
            return;
        }

        double elapsed = now - lastRefill;
        if (elapsed <= 0) return;
        lastRefill = now;
        lineTokens = Math.Min(BurstLines, lineTokens + elapsed * LinesPerSecond);
        charTokens = Math.Min(BurstChars, charTokens + elapsed * CharsPerSecond);
    }
}
