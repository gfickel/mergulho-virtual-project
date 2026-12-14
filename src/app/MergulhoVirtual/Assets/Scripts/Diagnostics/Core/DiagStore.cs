using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

/// <summary>One uploadable file in the diagnostics folder.</summary>
internal sealed class DiagFile
{
    public string SessionId;
    public string Name;
    public string Path;
    public long Bytes;

    public string JobId => DiagNames.JobIdFor(SessionId, Name);
}

/// <summary>What <see cref="DiagStore.PlanRetention"/> needs to know about a session.</summary>
internal struct DiagSessionInfo
{
    public string Id;
    public long Bytes;

    /// <summary>Every uploadable file has its <c>.sent</c> marker and no
    /// un-gzipped part is left.</summary>
    public bool AllSent;

    public bool IsCurrent;
}

/// <summary>The previous run's heartbeat (<c>diagnostics/last.json</c>).</summary>
internal sealed class DiagHeartbeat
{
    public string SessionId;
    public double T;
    public bool Foreground;
    public string Utc;
}

/// <summary>
/// Everything the recorder does to the <c>diagnostics/</c> folder that is not
/// "append to the open part": sweeping crashed sessions, gzip, <c>.sent</c>
/// markers, the pending-upload list, retention and the share archive.
///
/// <para><b>The file system is the source of truth.</b> A file is uploaded
/// when a sibling <c>&lt;name&gt;.sent</c> exists; it is closed when its name
/// says so (<see cref="DiagNames.IsUploadable"/>). Nothing here keeps state in
/// memory, so a kill at any point costs nothing: the next start reads the same
/// folder and carries on.</para>
///
/// System.IO only — no UnityEngine — so EditMode tests run it against a temp
/// directory, and the recorder may call it from its worker thread.
/// </summary>
internal static class DiagStore
{
    public const long DefaultRetentionBytes = 150L * 1024 * 1024;
    public const long DefaultArchiveCapBytes = 40L * 1024 * 1024;

    /// <summary>The backend refuses anything larger (HTTP 413).</summary>
    public const long MaxUploadBytes = 25L * 1024 * 1024;

    // ------------------------------------------------------------- sessions

    /// <summary>Session folder names under <paramref name="root"/>, oldest first.</summary>
    public static List<string> ListSessions(string root)
    {
        var result = new List<string>();
        if (!Directory.Exists(root)) return result;
        foreach (string dir in Directory.GetDirectories(root))
        {
            string name = Path.GetFileName(dir);
            if (DiagNames.IsValidId(name)) result.Add(name);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    // ---------------------------------------------------------------- gzip

    /// <summary>
    /// Gzips <paramref name="plainPath"/> to <c>&lt;plainPath&gt;.gz</c> and
    /// returns that path. The plain file is deleted only after the gzip is
    /// completely written, closed and renamed into place — a kill at any earlier
    /// point leaves the plain file, which the next start's sweep picks up again.
    /// </summary>
    public static string GzipFile(string plainPath)
    {
        string gzPath = plainPath + ".gz";
        string tmpPath = gzPath + DiagNames.TempSuffix;

        using (var input = new FileStream(plainPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var gzip = new GZipStream(output, System.IO.Compression.CompressionLevel.Fastest))
        {
            input.CopyTo(gzip, 64 * 1024);
        }

        // No File.Move(src, dst, overwrite) on this runtime — see JobQueue.WriteJob.
        if (File.Exists(gzPath)) File.Replace(tmpPath, gzPath, null);
        else File.Move(tmpPath, gzPath);

        File.Delete(plainPath);
        return gzPath;
    }

    /// <summary>
    /// Startup sweep of every session except <paramref name="currentSessionId"/>:
    /// a plain <c>part-*.jsonl</c> still lying there belongs to a run that died
    /// (or was killed while backgrounded), so it is gzipped and from then on is an
    /// ordinary closed part. Half-written <c>.tmp</c> files and screenshots of
    /// reports that were never submitted are removed. Returns the number of parts
    /// gzipped. Never throws; a file that cannot be handled is left for next time.
    /// </summary>
    public static int SweepCrashedSessions(string root, string currentSessionId)
    {
        int gzipped = 0;
        foreach (string session in ListSessions(root))
        {
            if (session == currentSessionId) continue;
            string dir = Path.Combine(root, session);
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                try
                {
                    if (name.EndsWith(DiagNames.TempSuffix, StringComparison.Ordinal) ||
                        name.EndsWith(DiagNames.PendingSuffix, StringComparison.Ordinal))
                    {
                        File.Delete(path);
                    }
                    else if (DiagNames.IsPlainPart(name))
                    {
                        if (new FileInfo(path).Length == 0) File.Delete(path);
                        else
                        {
                            GzipFile(path);
                            gzipped++;
                        }
                    }
                }
                catch
                {
                    // Left as it is; the next start tries again.
                }
            }
        }
        return gzipped;
    }

    // -------------------------------------------------------- sent markers

    public static string SentMarkerPath(string filePath) => filePath + DiagNames.SentSuffix;

    public static bool IsSent(string filePath) => File.Exists(SentMarkerPath(filePath));

    /// <summary>Writes the <c>.sent</c> marker for an uploaded file.</summary>
    public static void MarkSent(string filePath, DateTime utc, long httpStatus)
    {
        File.WriteAllText(SentMarkerPath(filePath),
            DiagNames.IsoUtc(utc) + " " + httpStatus.ToString(CultureInfo.InvariantCulture) + "\n");
    }

    /// <summary>
    /// Every closed file with no <c>.sent</c> marker, oldest session first and,
    /// inside a session, by name (exit traces, then parts in order, then
    /// screenshots). The open part of the current session is not in the list —
    /// its name is not an uploadable one until it has been closed and gzipped.
    /// </summary>
    public static List<DiagFile> ListUnsent(string root)
    {
        var result = new List<DiagFile>();
        foreach (string session in ListSessions(root))
        {
            string dir = Path.Combine(root, session);
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }
            Array.Sort(files, StringComparer.Ordinal);

            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                if (!DiagNames.IsUploadable(name)) continue;
                if (File.Exists(SentMarkerPath(path))) continue;
                long bytes;
                try { bytes = new FileInfo(path).Length; }
                catch { continue; }
                result.Add(new DiagFile { SessionId = session, Name = name, Path = path, Bytes = bytes });
            }
        }
        return result;
    }

    /// <summary>Counts for the status display. One pass over the folder.</summary>
    public static void Count(string root, out int waiting, out int sent, out long totalBytes)
    {
        waiting = 0;
        sent = 0;
        totalBytes = 0;
        if (!Directory.Exists(root)) return;

        foreach (string session in ListSessions(root))
        {
            string[] files;
            try { files = Directory.GetFiles(Path.Combine(root, session)); }
            catch { continue; }

            foreach (string path in files)
            {
                try { totalBytes += new FileInfo(path).Length; }
                catch { }

                string name = Path.GetFileName(path);
                if (!DiagNames.IsUploadable(name)) continue;
                if (File.Exists(SentMarkerPath(path))) sent++;
                else waiting++;
            }
        }
    }

    // ------------------------------------------------------------ retention

    public static List<DiagSessionInfo> DescribeSessions(string root, string currentSessionId)
    {
        var result = new List<DiagSessionInfo>();
        foreach (string session in ListSessions(root))
        {
            var info = new DiagSessionInfo { Id = session, IsCurrent = session == currentSessionId, AllSent = true };
            string[] files;
            try { files = Directory.GetFiles(Path.Combine(root, session)); }
            catch { continue; }

            foreach (string path in files)
            {
                try { info.Bytes += new FileInfo(path).Length; }
                catch { }

                string name = Path.GetFileName(path);
                if (DiagNames.IsPlainPart(name)) info.AllSent = false;
                else if (DiagNames.IsUploadable(name) && !File.Exists(SentMarkerPath(path))) info.AllSent = false;
            }
            result.Add(info);
        }
        return result;
    }

    /// <summary>
    /// Which sessions to delete so the folder fits in <paramref name="capBytes"/>:
    /// the oldest fully-uploaded sessions first, then the oldest that still hold
    /// unsent data, and never the current one. <paramref name="sessions"/> must be
    /// oldest first (as <see cref="DescribeSessions"/> returns it).
    /// </summary>
    public static List<string> PlanRetention(IReadOnlyList<DiagSessionInfo> sessions, long capBytes)
    {
        var doomed = new List<string>();
        long total = 0;
        for (int i = 0; i < sessions.Count; i++) total += sessions[i].Bytes;
        if (total <= capBytes) return doomed;

        for (int pass = 0; pass < 2 && total > capBytes; pass++)
        {
            bool wantSent = pass == 0;
            for (int i = 0; i < sessions.Count && total > capBytes; i++)
            {
                DiagSessionInfo s = sessions[i];
                if (s.IsCurrent || s.AllSent != wantSent) continue;
                doomed.Add(s.Id);
                total -= s.Bytes;
            }
        }
        return doomed;
    }

    /// <summary>Applies <see cref="PlanRetention"/>. Returns the ids deleted.</summary>
    public static List<string> ApplyRetention(string root, string currentSessionId, long capBytes)
    {
        List<string> doomed = PlanRetention(DescribeSessions(root, currentSessionId), capBytes);
        for (int i = doomed.Count - 1; i >= 0; i--)
        {
            try { Directory.Delete(Path.Combine(root, doomed[i]), recursive: true); }
            catch { doomed.RemoveAt(i); }
        }
        return doomed;
    }

    // -------------------------------------------------------------- archive

    /// <summary>
    /// Builds one zip of the diagnostics folder for the share fallback: entries
    /// are <c>&lt;session&gt;/&lt;file&gt;</c>, newest session first, and whole
    /// sessions are added until the next one would push the payload past
    /// <paramref name="capBytes"/> (the newest session always goes in). Sent
    /// files are included — the archive is the fallback for when uploads did not
    /// arrive, and the <c>.sent</c> markers tell the reader which ones did.
    /// Returns the number of files written.
    /// </summary>
    public static int BuildArchive(string root, string zipPath, long capBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath));
        if (File.Exists(zipPath)) File.Delete(zipPath);

        List<string> sessions = ListSessions(root);
        int written = 0;
        long payload = 0;

        using (var file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            for (int s = sessions.Count - 1; s >= 0; s--)
            {
                string dir = Path.Combine(root, sessions[s]);
                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch { continue; }
                Array.Sort(files, StringComparer.Ordinal);

                long sessionBytes = 0;
                foreach (string path in files)
                {
                    if (!IsArchivable(Path.GetFileName(path))) continue;
                    try { sessionBytes += new FileInfo(path).Length; }
                    catch { }
                }
                if (written > 0 && payload + sessionBytes > capBytes) break;

                foreach (string path in files)
                {
                    string name = Path.GetFileName(path);
                    if (!IsArchivable(name)) continue;

                    // Parts and screenshots are already compressed; deflating
                    // them again costs time and saves nothing.
                    bool compressed = name.EndsWith(".gz", StringComparison.Ordinal) ||
                                      name.EndsWith(".jpg", StringComparison.Ordinal);
                    try
                    {
                        // FileShare.ReadWrite: the current session's open part is
                        // being appended to by the recorder while we read it.
                        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            ZipArchiveEntry entry = zip.CreateEntry(sessions[s] + "/" + name,
                                compressed ? System.IO.Compression.CompressionLevel.NoCompression
                                           : System.IO.Compression.CompressionLevel.Fastest);
                            using (Stream output = entry.Open()) input.CopyTo(output, 64 * 1024);
                        }
                        written++;
                    }
                    catch
                    {
                        // One unreadable file must not cost the whole archive.
                    }
                }
                payload += sessionBytes;
            }
        }
        return written;
    }

    static bool IsArchivable(string name) =>
        !name.EndsWith(DiagNames.TempSuffix, StringComparison.Ordinal) &&
        !name.EndsWith(DiagNames.PendingSuffix, StringComparison.Ordinal);

    // ------------------------------------------------------------ heartbeat

    /// <summary>
    /// Overwrites <c>last.json</c>: which session is running, how far it got and
    /// whether the app was in the foreground. The NEXT start reads it to say how
    /// the previous run ended — on Android a clean quit essentially never
    /// happens, so "last seen in the foreground" is the crash signal.
    /// </summary>
    public static void WriteHeartbeat(string root, string sessionId, double t, bool foreground, DateTime utc)
    {
        var sb = new StringBuilder(160);
        sb.Append("{\"session_id\":\"");
        DiagJsonWriter.AppendEscaped(sb, sessionId, int.MaxValue);
        sb.Append("\",\"t\":");
        DiagJsonWriter.AppendFixed(sb, t, 3);
        sb.Append(",\"fg\":").Append(foreground ? "true" : "false");
        sb.Append(",\"utc\":\"").Append(DiagNames.IsoUtc(utc)).Append("\"}\n");

        string path = Path.Combine(root, DiagNames.HeartbeatFile);
        string tmp = path + DiagNames.TempSuffix;
        File.WriteAllText(tmp, sb.ToString());
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }

    /// <summary>The previous heartbeat, or null when there is none or it cannot be read.</summary>
    public static DiagHeartbeat ReadHeartbeat(string root)
    {
        try
        {
            string path = Path.Combine(root, DiagNames.HeartbeatFile);
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);

            string id = ExtractString(json, "session_id");
            if (string.IsNullOrEmpty(id)) return null;
            ExtractNumber(json, "t", out double t);
            return new DiagHeartbeat
            {
                SessionId = id,
                T = t,
                Foreground = json.IndexOf("\"fg\":true", StringComparison.Ordinal) >= 0,
                Utc = ExtractString(json, "utc") ?? "",
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>t</c> of the last COMPLETE line of a plain part — how far a crashed
    /// session really got, which is later than its last heartbeat. Reads only the
    /// tail of the file; a final line cut off mid-write is skipped.
    /// </summary>
    public static bool TryReadLastT(string plainPartPath, out double t)
    {
        t = 0;
        try
        {
            using (var stream = new FileStream(plainPartPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                const int tail = 16 * 1024;
                long start = Math.Max(0, stream.Length - tail);
                stream.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[(int)(stream.Length - start)];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = stream.Read(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                }

                string text = Encoding.UTF8.GetString(buffer, 0, read);
                int end = text.LastIndexOf('\n');
                while (end > 0)
                {
                    int begin = text.LastIndexOf('\n', end - 1) + 1;
                    string line = text.Substring(begin, end - begin);
                    if (line.StartsWith("{\"t\":", StringComparison.Ordinal) && ExtractNumber(line, "t", out t))
                        return true;
                    end = begin - 1;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>Value of a top-level string member written by this code (no
    /// escapes in the values it is used for). Null when absent.</summary>
    internal static string ExtractString(string json, string key)
    {
        string needle = "\"" + key + "\":\"";
        int start = json.IndexOf(needle, StringComparison.Ordinal);
        if (start < 0) return null;
        start += needle.Length;
        int end = json.IndexOf('"', start);
        return end < 0 ? null : json.Substring(start, end - start);
    }

    internal static bool ExtractNumber(string json, string key, out double value)
    {
        value = 0;
        string needle = "\"" + key + "\":";
        int start = json.IndexOf(needle, StringComparison.Ordinal);
        if (start < 0) return false;
        start += needle.Length;
        int end = start;
        while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '.' || json[end] == '-')) end++;
        return end > start && double.TryParse(json.Substring(start, end - start), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value);
    }
}
