using System;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// What the field "flight recorder" has on the phone and how its uploads are
    /// going — the engine-free mirror of Assembly-CSharp's <c>DiagStatus</c>, read
    /// by the tester report sheet's status line. A snapshot: read a fresh one
    /// after <see cref="IDiagnostics.Changed"/>.
    /// </summary>
    public struct DiagnosticsStatus
    {
        /// <summary>Closed files (log parts, screenshots) not uploaded yet.</summary>
        public int FilesWaiting;

        /// <summary>Closed files already uploaded and still on the phone.</summary>
        public int FilesSent;

        /// <summary>Size of the whole diagnostics folder.</summary>
        public long BytesOnDisk;

        /// <summary>Upload jobs sitting in the job queue right now.</summary>
        public int JobsQueued;

        /// <summary>Whether the most recent upload attempt succeeded. Meaningless
        /// while <see cref="HasUploadAttempt"/> is false.</summary>
        public bool LastUploadOk;

        /// <summary>When the most recent upload attempt ended (UTC);
        /// <see cref="DateTime.MinValue"/> = nothing was ever tried.</summary>
        public DateTime LastUploadUtc;

        /// <summary>
        /// The server refused diagnostics outright, so automatic uploads are off
        /// until the next <see cref="IDiagnostics.SendNow"/> or app start. The
        /// share fallback is then the way to get the data out.
        /// </summary>
        public bool UploadsSuspended;

        /// <summary>False until some upload has been attempted, on this run or an
        /// earlier one.</summary>
        public bool HasUploadAttempt => LastUploadUtc > DateTime.MinValue;
    }

    /// <summary>
    /// The tester-build problem reporter, as the UI layer sees it. The recorder
    /// itself — the log, the screenshot, the upload queue, the share sheet —
    /// stays in Assembly-CSharp behind the static <c>Diag</c> facade; this is the
    /// part a button and a sheet need.
    ///
    /// <para><b>Tester builds only.</b> In a Play Store build
    /// <see cref="IsAvailable"/> is false and the composition root does not
    /// construct the reporter UI at all. Every member is still safe to call.</para>
    ///
    /// <para><b>Nothing here blocks or reports an infrastructure outcome.</b> A
    /// report is on disk when <see cref="SubmitReport"/> returns and goes out
    /// whenever the phone has a connection; the UI closes at once and never waits
    /// on the queue or the network.</para>
    /// </summary>
    public interface IDiagnostics
    {
        /// <summary>True when this build records diagnostics and the recorder is
        /// running. The report entry point is shown only then.</summary>
        bool IsAvailable { get; }

        /// <summary>Who is holding the phone, as they typed it. Persisted by the
        /// implementation; "" when never set.</summary>
        string TesterName { get; set; }

        /// <summary>
        /// Step 1 of a report: captures the frame on screen NOW, then calls
        /// <paramref name="onReady"/> with the screenshot's path, or null when
        /// none could be taken. <b>The dialog must be opened from that callback
        /// and not before</b>, or it ends up in the picture.
        ///
        /// <para>Returns false, and never calls <paramref name="onReady"/>, when
        /// the recorder is off or an earlier capture is still in flight.</para>
        /// </summary>
        bool BeginReport(Action<string> onReady);

        /// <summary>Step 2: files the report with the tester's note. Returns at
        /// once; the upload is background work.</summary>
        void SubmitReport(string note);

        /// <summary>Step 2, the other way: discards the pending screenshot.
        /// Harmless when no report is open.</summary>
        void CancelReport();

        /// <summary>A fresh snapshot for the status line. Cheap to call.</summary>
        DiagnosticsStatus GetStatus();

        /// <summary>"Send what you have." Fire-and-forget: progress shows up as
        /// <see cref="Changed"/> + <see cref="GetStatus"/>.</summary>
        void SendNow();

        /// <summary>
        /// Builds an archive of the recordings and hands it to the system share
        /// sheet. <paramref name="done"/> is called exactly once: <c>(true, …)</c>
        /// when the share sheet was opened, <c>(false, reason)</c> otherwise. The
        /// reason is a developer's string, never shown to the tester. Building
        /// takes a second or two, so the callback may arrive later — or
        /// immediately, from inside this call, when there is nothing to do.
        /// </summary>
        void ShareArchive(Action<bool, string> done);

        /// <summary>Something <see cref="GetStatus"/> reports has changed.</summary>
        event Action Changed;
    }
}
