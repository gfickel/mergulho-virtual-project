using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// HTTP GET → file, with an optional SHA-256 check and an atomic finalize.
///
/// <para><b>Two modes, and the default is the one that has always shipped.</b>
/// With <see cref="Resumable"/> false every attempt starts from byte 0 and
/// overwrites <c>&lt;DestPath&gt;.partial</c> — right for a small file. With it
/// true the <c>.partial</c> survives a failed attempt and the next one asks the
/// server for the rest (<c>Range: bytes=N-</c>), which is what a 100 MB video on
/// an island connection needs: without it a link that drops every few minutes
/// never finishes anything.</para>
///
/// <para><b>The destination only ever exists complete.</b> Bytes land in the
/// <c>.partial</c>; the rename onto <see cref="DestPath"/> happens after the size
/// and hash checks. A caller may therefore treat "the file exists" as "the file
/// is whole and verified" — the article-media feature does exactly that.</para>
///
/// <para><b>Every serialized field below was ADDED, none renamed</b> — a job file
/// written by an older build reads the new ones as false/0/null, which is the
/// non-resumable priority-0 job it always was.</para>
/// </summary>
public class FileDownloadJob : Job
{
    /// <summary>The <see cref="Job.Type"/> discriminator, so callers can filter
    /// <see cref="JobQueue.ListPending"/> without repeating the string.</summary>
    public const string JobType = "FileDownload";

    public string Url;
    public string DestPath;
    public string ExpectedSha256;

    // ---- Added for resumable downloads (article media) -----------------------

    /// <summary>
    /// Keep the <c>.partial</c> across attempts and continue it with a
    /// <c>Range</c> request. Off by default: see the class remarks.
    /// </summary>
    public bool Resumable;

    /// <summary>
    /// The file's exact size when the caller knows it (0 = unknown). Only read
    /// when <see cref="Resumable"/>: it lets an attempt skip the request when the
    /// <c>.partial</c> is already whole (the app was killed between the last byte
    /// and the rename), sizes the request's hard cap, and catches a body that
    /// ended short or ran long before the hash has to.
    /// </summary>
    public long ExpectedBytes;

    /// <summary>
    /// What <see cref="Priority"/> reports. 0 keeps the job among the ones a user
    /// is waiting on; a bulk background download goes below that so it can never
    /// be picked ahead of a due sighting upload (the queue runs ONE job at a time).
    /// </summary>
    public int QueuePriority;

    /// <summary>
    /// Free-form tag naming the feature that enqueued the job, so that feature can
    /// find, dedupe and purge ITS downloads without touching anybody else's
    /// (<see cref="JobQueue.PurgeFailed{T}"/>, <see cref="JobQueue.CancelPending{T}"/>).
    /// Null for an untagged job.
    /// </summary>
    public string Owner;

    /// <summary>
    /// How many attempts have ended in a hash mismatch. A resumable job gives up
    /// (<see cref="JobResult.PermanentFailure"/>) at <see cref="MaxShaMismatches"/>:
    /// a mismatch after a complete, clean download means the hosted object is not
    /// the one the caller described, and retrying that for ever re-downloads the
    /// whole file on every backoff rung — an hourly 100 MB on mobile data.
    /// </summary>
    public int ShaMismatches;

    /// <summary>See <see cref="ShaMismatches"/>. Two, not one, because the first
    /// mismatch can still be a corrupted transfer.</summary>
    internal const int MaxShaMismatches = 2;

    /// <summary>Files at least this big are hashed on a worker thread — see
    /// <see cref="Verify"/>.</summary>
    internal const long BackgroundHashThresholdBytes = 1024 * 1024;

    public override string Type => JobType;

    public override int Priority => QueuePriority;

    [Serializable]
    private struct Data
    {
        public string url;
        public string destPath;
        public string expectedSha256;
        // Added — see the class remarks. Absent in an older file → false/0/null.
        public bool resumable;
        public long expectedBytes;
        public int priority;
        public string owner;
        public int shaMismatches;
    }

    public override IEnumerator Execute(Action<JobResult> setResult)
    {
        string partial = DestPath + ".partial";
        long have = 0;

        try
        {
            string dir = Path.GetDirectoryName(DestPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            if (!Resumable)
            {
                if (File.Exists(partial))
                    File.Delete(partial);
            }
            else if (File.Exists(partial))
            {
                have = new FileInfo(partial).Length;
                // Longer than the whole file can never be a prefix of it.
                if (ExpectedBytes > 0 && have > ExpectedBytes)
                {
                    File.Delete(partial);
                    have = 0;
                }
            }
        }
        catch (Exception e)
        {
            LastError = "prep: " + e.Message;
            LastFailureWasNetwork = false; // local disk, not the radio
            setResult(JobResult.TransientFailure);
            yield break;
        }

        // A .partial that already holds every byte: the previous run died between
        // the last byte and the rename. Asking the server for `bytes=N-` of an
        // N-byte object would only buy a 416.
        bool fetched = Resumable && ExpectedBytes > 0 && have == ExpectedBytes;

        // At most two requests per attempt: the second only when the server
        // answered a ranged request with the whole file (see below).
        for (int pass = 0; !fetched && pass < 2; pass++)
        {
            bool ranged = have > 0;
            bool aborted;
            string abortReason;
            UnityWebRequest.Result requestResult;
            long code;
            string error;
            string contentRange;

            using (var req = UnityWebRequest.Get(Url))
            {
                // removeFileOnAbort is what makes a non-resumable abort leave
                // nothing behind, and what a resumable one must NOT do: the bytes
                // already on disk are the whole point.
                req.downloadHandler = new DownloadHandlerFile(partial, ranged) { removeFileOnAbort = !Resumable };
                if (ranged)
                    req.SetRequestHeader("Range", "bytes=" + have.ToString(CultureInfo.InvariantCulture) + "-");

                // Never a bare SendWebRequest(): with no timeout, a half-open socket
                // holds the queue's single execution slot forever. See Job.Send. A
                // download that keeps delivering bytes is never interrupted — only one
                // that has stopped delivering them.
                var outcome = new RequestOutcome();
                if (Resumable)
                    yield return Send(req, outcome, stallSeconds: 45f,
                        hardCapSeconds: HardCapSecondsFor(ExpectedBytes - have));
                else
                    yield return Send(req, outcome);

                aborted = outcome.Aborted;
                abortReason = outcome.Reason;
                requestResult = req.result;
                code = req.responseCode;
                error = req.error;
                contentRange = ranged ? req.GetResponseHeader("Content-Range") : null;
            }
            // The request is disposed from here on, which is what closes the file:
            // its length is not trustworthy before this line.

            if (Resumable)
            {
                // ⚠️ DownloadHandlerFile writes WHATEVER body arrives — a 503's HTML,
                // a 404's XML, a captive portal's login page — and in append mode it
                // writes it onto the end of the good prefix. (Measured, not assumed:
                // with this block disabled a 20000-byte partial came back 20078 bytes
                // long after one 503.) The next attempt would
                // then resume from a longer, poisoned file and only the hash would
                // notice, after downloading the rest. So unless the status says the
                // body was the bytes asked for, the file goes back to the length it
                // had before this request.
                bool bodyIsOurs = ranged
                    ? code == 206 && ContentRangeStartsAt(contentRange, have)
                    : code == 200;
                if (!bodyIsOurs && !TryRestorePartial(partial, have))
                {
                    LastError = "could not restore the partial file";
                    LastFailureWasNetwork = false; // local disk, not the radio
                    setResult(JobResult.TransientFailure);
                    yield break;
                }
            }

            if (aborted)
            {
                LastError = "watchdog: " + abortReason;
                LastFailureWasNetwork = true;
                setResult(JobResult.TransientFailure);
                yield break;
            }

            if (ranged && code == 200)
            {
                // The server ignored Range and sent the file from byte 0. Appended
                // to the prefix that is a corrupt file of exactly the wrong length,
                // which is why it was truncated away above; and the prefix itself is
                // no use against a server that will not resume, so it goes too.
                TryDelete(partial);
                have = 0;
                if (requestResult == UnityWebRequest.Result.Success)
                    continue; // once more, from byte 0, with no Range header
            }

            if (ranged && code == 416)
            {
                // "Nothing at or past that offset": the prefix is at least as long
                // as the object. Whether it IS the object only the hash can say, so
                // it is put to the hash; with no hash to ask there is no honest way
                // to call the file complete, and the next attempt starts clean.
                if (string.IsNullOrEmpty(ExpectedSha256))
                {
                    TryDelete(partial);
                    LastError = "416 with nothing to verify the partial against";
                    LastFailureWasNetwork = false;
                    setResult(JobResult.TransientFailure);
                    yield break;
                }
                fetched = true;
                break;
            }

            if (requestResult != UnityWebRequest.Result.Success)
            {
                LastError = $"{(int)code} {error}";
                // Belt and braces for a transfer cut off mid-body. On the editor's
                // transport that arrives as a ConnectionError ("Curl error 18"), which
                // the first clause already covers — measured. But the status line was
                // a perfectly good 200/206, so a transport that reported it as a DATA
                // error instead would fall to the status rules below and be filed as
                // PERMANENT: one dropped connection would end a resumable download
                // for good. So in resumable mode anything that is not the server's own
                // error status is the connection's doing. (The default mode keeps the
                // rule it shipped with.)
                if (requestResult == UnityWebRequest.Result.ConnectionError
                    || (Resumable && requestResult != UnityWebRequest.Result.ProtocolError))
                {
                    // The radio, not the server.
                    LastFailureWasNetwork = true;
                    setResult(JobResult.TransientFailure);
                }
                else
                {
                    // A server answered, whatever it said.
                    LastFailureWasNetwork = false;
                    if (code >= 500 || code == 408 || code == 429 || code == 0)
                        setResult(JobResult.TransientFailure);
                    else
                        setResult(JobResult.PermanentFailure);
                }
                yield break;
            }

            if (ranged && !ContentRangeStartsAt(contentRange, have))
            {
                // A 206 for some other range. Already truncated away above.
                LastError = "unexpected Content-Range: " + (contentRange ?? "(none)");
                LastFailureWasNetwork = false;
                setResult(JobResult.TransientFailure);
                yield break;
            }

            fetched = true;
        }

        if (!fetched)
        {
            // Two requests, and the second one was not usable either.
            LastError = "the server ignored the Range header";
            LastFailureWasNetwork = false;
            setResult(JobResult.TransientFailure);
            yield break;
        }

        if (Resumable && ExpectedBytes > 0)
        {
            long length;
            try { length = File.Exists(partial) ? new FileInfo(partial).Length : 0; }
            catch (Exception e)
            {
                LastError = "stat: " + e.Message;
                LastFailureWasNetwork = false;
                setResult(JobResult.TransientFailure);
                yield break;
            }
            if (length != ExpectedBytes)
            {
                // Short: keep it, the next attempt asks for the rest. Long: it can
                // never become the file, so it goes.
                if (length > ExpectedBytes) TryDelete(partial);
                LastError = $"size mismatch (got {length}, expected {ExpectedBytes})";
                LastFailureWasNetwork = false;
                setResult(JobResult.TransientFailure);
                yield break;
            }
        }

        if (!string.IsNullOrEmpty(ExpectedSha256))
        {
            var verification = new Verification();
            yield return Verify(partial, verification);

            if (verification.Error != null)
            {
                LastError = "hash: " + verification.Error;
                LastFailureWasNetwork = false; // local disk, not the radio
                setResult(JobResult.TransientFailure);
                yield break;
            }
            if (!string.Equals(verification.Actual, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                LastError = $"sha256 mismatch (got {verification.Actual})";
                // Deleted in both modes, and in resumable mode it is load-bearing:
                // a kept .partial would be "resumed" from its full length for ever.
                TryDelete(partial);
                ShaMismatches++;
                // A truncated or corrupted body: the bytes arrived, so this is not
                // a connectivity problem and must not get the gentle schedule.
                LastFailureWasNetwork = false;
                setResult(Resumable && ShaMismatches >= MaxShaMismatches
                    ? JobResult.PermanentFailure
                    : JobResult.TransientFailure);
                yield break;
            }
        }

        try
        {
            // The same one-operation overwrite JobQueue.WriteJob uses, deliberately
            // spelled the same way: Delete-then-Move leaves a window with neither
            // file, and having two different answers to "overwrite a file atomically"
            // three files apart is how the wrong one gets copied into the next job
            // type. File.Move's overwrite overload does not exist in the netstandard
            // 2.1 surface Unity 6000.3 compiles and runs against; File.Replace with a
            // null backup is a bare rename(2) on both runtimes we ship, and needs the
            // destination to exist — which a first download is not.
            if (File.Exists(DestPath)) File.Replace(partial, DestPath, null);
            else File.Move(partial, DestPath);
        }
        catch (Exception e)
        {
            LastError = "finalize: " + e.Message;
            LastFailureWasNetwork = false; // local disk, not the radio
            setResult(JobResult.TransientFailure);
            yield break;
        }

        LastFailureWasNetwork = false;
        setResult(JobResult.Success);
    }

    /// <summary>
    /// The hard cap for a resumable request of <paramref name="remainingBytes"/>:
    /// ten minutes, or the time the transfer takes at ~4 KB/s, whichever is longer
    /// — the same floor <see cref="ReportSightingJob.HardCapSecondsFor"/> gives an
    /// upload, and for the same reason. It is the backstop behind the 45 s STALL
    /// watchdog, not a deadline: a transfer that is still moving bytes must not be
    /// cut off for being slow. (Hitting it costs a resumable job little anyway —
    /// the bytes stay and the next attempt continues from them.)
    /// </summary>
    internal static float HardCapSecondsFor(long remainingBytes)
    {
        if (remainingBytes <= 0) return 600f;
        return Mathf.Max(600f, remainingBytes / 4096f);
    }

    /// <summary>
    /// Whether a <c>Content-Range</c> header ("bytes 1000-4999/5000") says the body
    /// begins at <paramref name="offset"/>. A missing or unreadable header is a no:
    /// appending a range that starts anywhere else produces a file that is the
    /// right length and the wrong content.
    /// </summary>
    internal static bool ContentRangeStartsAt(string header, long offset)
    {
        if (string.IsNullOrWhiteSpace(header)) return false;
        string value = header.Trim();
        const string unit = "bytes";
        if (!value.StartsWith(unit, StringComparison.OrdinalIgnoreCase)) return false;
        value = value.Substring(unit.Length).TrimStart(' ', '=');
        int dash = value.IndexOf('-');
        if (dash <= 0) return false;
        return long.TryParse(value.Substring(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out long start)
               && start == offset;
    }

    /// <summary>Puts the <c>.partial</c> back to the <paramref name="length"/> it
    /// had before a request whose body was not the bytes asked for.</summary>
    static bool TryRestorePartial(string partial, long length)
    {
        try
        {
            if (!File.Exists(partial)) return true;
            if (length <= 0)
            {
                File.Delete(partial);
                return true;
            }
            using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Write))
            {
                if (stream.Length > length) stream.SetLength(length);
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    sealed class Verification
    {
        public string Actual;
        public string Error;
    }

    /// <summary>
    /// Hashes the downloaded file. A small one is hashed where it stands, as it
    /// always was; a large one goes to a worker thread, because SHA-256 over a
    /// 100 MB video is on the order of a second of main thread on a phone — a
    /// visible freeze in the AR view the user is probably in while the download
    /// runs behind it.
    /// </summary>
    static IEnumerator Verify(string path, Verification verification)
    {
        long length;
        try { length = new FileInfo(path).Length; }
        catch (Exception e)
        {
            verification.Error = e.Message;
            yield break;
        }

        if (length < BackgroundHashThresholdBytes)
        {
            try { verification.Actual = ComputeSha256(path); }
            catch (Exception e) { verification.Error = e.Message; }
            yield break;
        }

        Task<string> task = Task.Run(() => ComputeSha256(path));
        while (!task.IsCompleted) yield return null;

        if (task.Status == TaskStatus.RanToCompletion) verification.Actual = task.Result;
        else verification.Error = task.Exception?.GetBaseException().Message ?? "hash task did not complete";
    }

    private static string ComputeSha256(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
        {
            byte[] hash = sha.ComputeHash(stream);
            var sb = new System.Text.StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    protected internal override string SerializeData()
    {
        return JsonUtility.ToJson(new Data
        {
            url = Url,
            destPath = DestPath,
            expectedSha256 = ExpectedSha256,
            resumable = Resumable,
            expectedBytes = ExpectedBytes,
            priority = QueuePriority,
            owner = Owner,
            shaMismatches = ShaMismatches,
        });
    }

    protected internal override void DeserializeData(string data)
    {
        var d = JsonUtility.FromJson<Data>(data);
        Url = d.url;
        DestPath = d.destPath;
        ExpectedSha256 = d.expectedSha256;
        Resumable = d.resumable;
        ExpectedBytes = d.expectedBytes;
        QueuePriority = d.priority;
        // JsonUtility writes a null string as "" and reads it back as ""; one
        // "absent" for callers to test.
        Owner = string.IsNullOrEmpty(d.owner) ? null : d.owner;
        ShaMismatches = d.shaMismatches;
    }
}
