using System;
using System.Globalization;
using System.Text;

/// <summary>
/// Every name the recorder puts on disk or on the wire, and the rules for
/// recognising them again: session ids, part / screenshot / exit-trace file
/// names, the upload job id, and the Android exit-reason table.
///
/// The validity checks mirror the backend's regexes for
/// <c>POST /api/v1/diagnostics</c> (<c>install_id</c> / <c>session_id</c>:
/// <c>^[A-Za-z0-9_-]{8,64}$</c>; <c>name</c>:
/// <c>^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$</c>) so nothing is ever queued that the
/// server is certain to reject.
/// </summary>
internal static class DiagNames
{
    public const string PartPrefix = "part-";
    public const string PlainPartSuffix = ".jsonl";
    public const string ClosedPartSuffix = ".jsonl.gz";
    public const string SentSuffix = ".sent";
    public const string TempSuffix = ".tmp";

    /// <summary>A screenshot captured for a report the tester has not submitted
    /// yet. Not uploadable under this name; renamed on submit, deleted on cancel
    /// and by the startup sweep.</summary>
    public const string PendingSuffix = ".pending";

    public const string HeartbeatFile = "last.json";
    public const string JobIdPrefix = "diag_";

    /// <summary><c>yyyyMMddTHHmmssZ-&lt;6 hex&gt;</c>. The timestamp prefix makes
    /// ordinal order chronological order.</summary>
    public static string NewSessionId(DateTime utc, int random24)
    {
        return utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" +
               (random24 & 0xFFFFFF).ToString("x6", CultureInfo.InvariantCulture);
    }

    public static string PartName(int index) =>
        PartPrefix + index.ToString("D3", CultureInfo.InvariantCulture) + PlainPartSuffix;

    public static string ShotName(DateTime utc, int n) =>
        "shot-" + utc.ToString("HHmmss", CultureInfo.InvariantCulture) + "-" +
        n.ToString(CultureInfo.InvariantCulture) + ".jpg";

    public static string ExitTraceName(long timestampMs) =>
        "exit-" + timestampMs.ToString(CultureInfo.InvariantCulture) + ".bin";

    /// <summary>An open or leftover un-gzipped part: <c>part-NNN.jsonl</c>.</summary>
    public static bool IsPlainPart(string name) =>
        name != null && name.StartsWith(PartPrefix, StringComparison.Ordinal) &&
        name.EndsWith(PlainPartSuffix, StringComparison.Ordinal);

    /// <summary>A closed part: <c>part-NNN.jsonl.gz</c>.</summary>
    public static bool IsClosedPart(string name) =>
        name != null && name.StartsWith(PartPrefix, StringComparison.Ordinal) &&
        name.EndsWith(ClosedPartSuffix, StringComparison.Ordinal);

    /// <summary>
    /// A file that is complete and worth uploading: a closed part, a submitted
    /// screenshot, or an exit trace. Everything else in a session folder
    /// (the open part, <c>.sent</c> markers, <c>.tmp</c>, <c>.pending</c>) is not.
    /// </summary>
    public static bool IsUploadable(string name)
    {
        if (!IsValidUploadName(name)) return false;
        if (IsClosedPart(name)) return true;
        if (name.StartsWith("shot-", StringComparison.Ordinal) && name.EndsWith(".jpg", StringComparison.Ordinal)) return true;
        if (name.StartsWith("exit-", StringComparison.Ordinal) && name.EndsWith(".bin", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>The number in <c>part-NNN.jsonl[.gz]</c>, or -1.</summary>
    public static int PartIndex(string name)
    {
        if (name == null || !name.StartsWith(PartPrefix, StringComparison.Ordinal)) return -1;
        int i = PartPrefix.Length;
        int value = 0;
        int digits = 0;
        while (i < name.Length && name[i] >= '0' && name[i] <= '9' && digits < 9)
        {
            value = value * 10 + (name[i] - '0');
            i++;
            digits++;
        }
        return digits == 0 ? -1 : value;
    }

    /// <summary><c>^[A-Za-z0-9_-]{8,64}$</c></summary>
    public static bool IsValidId(string id)
    {
        if (id == null || id.Length < 8 || id.Length > 64) return false;
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            if (!(IsAsciiAlnum(c) || c == '_' || c == '-')) return false;
        }
        return true;
    }

    /// <summary><c>^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$</c></summary>
    public static bool IsValidUploadName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 80) return false;
        if (!IsAsciiAlnum(name[0])) return false;
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!(IsAsciiAlnum(c) || c == '.' || c == '_' || c == '-')) return false;
        }
        return true;
    }

    static bool IsAsciiAlnum(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

    /// <summary>
    /// The job id for uploading one file. Deterministic, so the same file can
    /// never be queued twice (the queue stores a job as <c>&lt;id&gt;.json</c>)
    /// and "is a job already pending for this file?" is an id lookup.
    /// </summary>
    public static string JobIdFor(string sessionId, string fileName) =>
        JobIdPrefix + sessionId + "_" + fileName;

    public static bool IsDiagnosticsJobId(string jobId) =>
        jobId != null && jobId.StartsWith(JobIdPrefix, StringComparison.Ordinal);

    public static string MimeFor(string fileName)
    {
        if (fileName.EndsWith(".gz", StringComparison.Ordinal)) return "application/gzip";
        if (fileName.EndsWith(".jpg", StringComparison.Ordinal)) return "image/jpeg";
        return "application/octet-stream";
    }

    /// <summary>
    /// <c>android.app.ApplicationExitInfo.REASON_*</c> as its constant name
    /// (without the prefix). Unknown values come back as <c>REASON_&lt;n&gt;</c>
    /// so a constant added by a future Android version is still readable.
    /// </summary>
    public static string ExitReasonName(int reason)
    {
        switch (reason)
        {
            case 0: return "UNKNOWN";
            case 1: return "EXIT_SELF";
            case 2: return "SIGNALED";
            case 3: return "LOW_MEMORY";
            case 4: return "CRASH";
            case 5: return "CRASH_NATIVE";
            case 6: return "ANR";
            case 7: return "INITIALIZATION_FAILURE";
            case 8: return "PERMISSION_CHANGE";
            case 9: return "EXCESSIVE_RESOURCE_USAGE";
            case 10: return "USER_REQUESTED";
            case 11: return "USER_STOPPED";
            case 12: return "DEPENDENCY_DIED";
            case 13: return "OTHER";
            case 14: return "FREEZER";
            case 15: return "PACKAGE_STATE_CHANGE";
            case 16: return "PACKAGE_UPDATED";
            default: return "REASON_" + reason.ToString(CultureInfo.InvariantCulture);
        }
    }

    public const int ExitReasonCrashNative = 5;
    public const int ExitReasonAnr = 6;

    public static string IsoUtc(DateTime utc) =>
        utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Defence in depth for the log stream: masks anything shaped like a JWT
    /// (an App Check token is one) or an e-mail address. Nothing in the app is
    /// known to log either; this is for the line somebody adds next year.
    /// Returns the same instance when there is nothing to mask, so the common
    /// case allocates nothing.
    /// </summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        bool maybeToken = text.IndexOf("eyJ", StringComparison.Ordinal) >= 0;
        bool maybeEmail = text.IndexOf('@') > 0;
        if (!maybeToken && !maybeEmail) return text;

        StringBuilder sb = null;
        int copied = 0;
        int i = 0;
        while (i < text.Length)
        {
            int start = -1, end = -1;
            string mask = null;

            if (maybeToken && text[i] == 'e' && string.CompareOrdinal(text, i, "eyJ", 0, 3) == 0)
            {
                int j = i;
                while (j < text.Length && IsTokenChar(text[j])) j++;
                if (j - i >= 40)
                {
                    start = i;
                    end = j;
                    mask = "<token>";
                }
            }
            else if (maybeEmail && text[i] == '@' && i > 0)
            {
                int left = i;
                while (left > 0 && IsEmailLocalChar(text[left - 1])) left--;
                int right = i + 1;
                while (right < text.Length && (IsAsciiAlnum(text[right]) || text[right] == '.' || text[right] == '-'))
                    right++;
                // A sentence's own full stop is not part of the host.
                while (right > i + 1 && (text[right - 1] == '.' || text[right - 1] == '-')) right--;
                int lastDot = right - 1;
                while (lastDot > i && text[lastDot] != '.') lastDot--;

                // The last label must be letters only ("…@host.dev"). That is what
                // tells an address from a package path such as
                // "com.unity.xr.arfoundation@6.3.4", which editor stack traces carry.
                bool alphaTld = lastDot > i + 1 && right - lastDot - 1 >= 2;
                for (int k = lastDot + 1; alphaTld && k < right; k++)
                {
                    char c = text[k];
                    if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) alphaTld = false;
                }

                if (left < i && alphaTld && left >= copied)
                {
                    start = left;
                    end = right;
                    mask = "<email>";
                }
            }

            if (start < 0)
            {
                i++;
                continue;
            }

            if (sb == null) sb = new StringBuilder(text.Length);
            sb.Append(text, copied, start - copied);
            sb.Append(mask);
            copied = end;
            i = end;
        }

        if (sb == null) return text;
        sb.Append(text, copied, text.Length - copied);
        return sb.ToString();
    }

    static bool IsTokenChar(char c) => IsAsciiAlnum(c) || c == '_' || c == '-' || c == '.';

    static bool IsEmailLocalChar(char c) => IsAsciiAlnum(c) || c == '.' || c == '_' || c == '-' || c == '+';
}
