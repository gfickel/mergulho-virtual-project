using System;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// State of the tester-build problem reporter: the floating button, the
    /// report sheet it opens and the "Diagnóstico" status under it. Plain C#, no
    /// UnityEngine, same contract as every other ViewModel here.
    ///
    /// <para><b>Tester-only tooling, outside the V2 design.</b> It exists while
    /// <see cref="IDiagnostics.IsAvailable"/> is true — a tester build — and the
    /// composition root does not construct it otherwise.</para>
    ///
    /// <para><b>The flow is three states and the order is load-bearing.</b></para>
    /// <list type="number">
    /// <item><see cref="BeginReport"/> asks the recorder to capture the screen
    /// and sets <see cref="IsCapturing"/> — the button is disabled, so a second
    /// tap cannot start a second capture. <b>Nothing opens yet</b>: a sheet opened
    /// here would be in the screenshot.</item>
    /// <item>The recorder's callback sets <see cref="IsOpen"/>. Only then does the
    /// view put the sheet up.</item>
    /// <item><see cref="Submit"/> or <see cref="Cancel"/> closes it again.</item>
    /// </list>
    ///
    /// <para><b>Submit is fire-and-forget.</b> It saves the name, files the
    /// report, closes and asks for a snackbar, in one call. It never looks at
    /// the upload queue or the network: the report is on the phone when
    /// <see cref="IDiagnostics.SubmitReport"/> returns, and that is the only
    /// thing the tester needs to hear.</para>
    /// </summary>
    public sealed class DiagnosticsReportViewModel : IDisposable
    {
        readonly IDiagnostics diagnostics;
        readonly Func<DateTime> utcNow;
        readonly Func<DateTime, DateTime> toLocalTime;

        string note = "";
        string testerName = "";
        int captureToken;
        bool disposed;

        /// <summary>Raised when anything the view paints may have changed: the
        /// button's busy state, the sheet opening or closing, the share button,
        /// the status line. Not raised for keystrokes.</summary>
        public event Action Changed;

        /// <summary>The view should show this text as a snackbar.</summary>
        public event Action<string> MessageRequested;

        public DiagnosticsReportViewModel(
            IDiagnostics diagnostics,
            Func<DateTime> utcNow = null,
            Func<DateTime, DateTime> toLocalTime = null)
        {
            this.diagnostics = diagnostics;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.toLocalTime = toLocalTime ?? (d => d.ToLocalTime());
            if (this.diagnostics != null) this.diagnostics.Changed += OnDiagnosticsChanged;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (diagnostics != null) diagnostics.Changed -= OnDiagnosticsChanged;
        }

        // ---- Availability + flow state ---------------------------------------

        /// <summary>False in a Play Store build (or with no recorder at all): the
        /// view then adds nothing to the tree.</summary>
        public bool IsAvailable => diagnostics != null && diagnostics.IsAvailable;

        /// <summary>Between the button tap and the recorder's callback. The
        /// button is disabled for exactly this long.</summary>
        public bool IsCapturing { get; private set; }

        /// <summary>The sheet is up.</summary>
        public bool IsOpen { get; private set; }

        /// <summary>Whether the open report carries a screenshot.</summary>
        public bool HasScreenshot { get; private set; }

        /// <summary>The share archive is being built.</summary>
        public bool IsSharing { get; private set; }

        /// <summary>
        /// True when the sheet shows the name FIELD rather than the one-line
        /// summary: no name is saved yet, or the tester asked to change it.
        /// </summary>
        public bool IsEditingName { get; private set; }

        // ---- Form ------------------------------------------------------------

        /// <summary>What the tester typed. Free text, optional. Setting it raises
        /// nothing — the field is its own display.</summary>
        public string Note
        {
            get => note;
            set => note = value ?? "";
        }

        /// <summary>The name in the field; pre-filled from the saved one each time
        /// the sheet opens, saved back on <see cref="Submit"/>.</summary>
        public string TesterName
        {
            get => testerName;
            set => testerName = value ?? "";
        }

        // ---- Copy (all of it through DiagnosticsFormatter) ---------------------

        public string ButtonLabel => DiagnosticsFormatter.Title;
        public string TitleText => DiagnosticsFormatter.Title;
        public string NoteLabel => DiagnosticsFormatter.NoteLabel;
        public string NameLabel => DiagnosticsFormatter.NameLabel;
        public string ChangeNameLabel => DiagnosticsFormatter.ChangeNameLabel;
        public string SubmitLabel => DiagnosticsFormatter.SubmitLabel;
        public string CancelLabel => DiagnosticsFormatter.CancelLabel;
        public string SectionTitle => DiagnosticsFormatter.SectionTitle;
        public string SendNowLabel => DiagnosticsFormatter.SendNowLabel;
        public int MaxNoteLength => DiagnosticsFormatter.MaxNoteLength;
        public int MaxNameLength => DiagnosticsFormatter.MaxNameLength;

        /// <summary>"Seu nome: Ana" — null while the field is shown instead.</summary>
        public string NameSummaryText =>
            IsEditingName ? null : DiagnosticsFormatter.NameSummary(testerName);

        public string ScreenshotText => HasScreenshot
            ? DiagnosticsFormatter.ScreenshotIncluded
            : DiagnosticsFormatter.ScreenshotMissing;

        public string ShareLabel => IsSharing
            ? DiagnosticsFormatter.SharingLabel
            : DiagnosticsFormatter.ShareLabel;

        /// <summary>One line about what is waiting on the phone and how the last
        /// upload went. Reads a fresh snapshot every time.</summary>
        public string StatusText => diagnostics == null
            ? DiagnosticsFormatter.NothingToSend
            : DiagnosticsFormatter.StatusLine(diagnostics.GetStatus(), utcNow(), toLocalTime);

        // ---- Report flow -----------------------------------------------------

        /// <summary>
        /// The button was tapped. Returns true when a capture was started. A tap
        /// while one is in flight, or while the sheet is up, is ignored — and so
        /// is one the recorder refuses, which leaves the button enabled and
        /// nothing open.
        /// </summary>
        public bool BeginReport()
        {
            if (disposed || !IsAvailable || IsCapturing || IsOpen) return false;

            IsCapturing = true;
            int token = ++captureToken;
            bool started = diagnostics.BeginReport(path => OnCaptureReady(token, path));
            if (!started)
            {
                IsCapturing = false;
                return false;
            }

            // The real recorder answers a frame or two later; a fake may answer
            // from inside the call, in which case the sheet is already open and
            // OnCaptureReady has raised Changed itself.
            if (IsCapturing) Changed?.Invoke();
            return true;
        }

        void OnCaptureReady(int token, string screenshotPath)
        {
            if (disposed || token != captureToken || !IsCapturing)
            {
                // Nobody is waiting for this one any more: do not leave its
                // screenshot pending on disk.
                diagnostics.CancelReport();
                return;
            }

            IsCapturing = false;
            IsOpen = true;
            HasScreenshot = !string.IsNullOrEmpty(screenshotPath);
            note = "";
            testerName = DiagnosticsFormatter.NormalizeName(diagnostics.TesterName);
            IsEditingName = testerName.Length == 0;
            Changed?.Invoke();
        }

        /// <summary>The "Alterar" button beside the name summary: show the field.</summary>
        public void EditName()
        {
            if (!IsOpen || IsEditingName) return;
            IsEditingName = true;
            Changed?.Invoke();
        }

        /// <summary>
        /// "Enviar". Saves the name, files the report with the trimmed note,
        /// closes the sheet and asks for the confirmation snackbar — all at once,
        /// whatever the network or the upload queue are doing.
        /// </summary>
        public void Submit()
        {
            if (!IsOpen) return;

            diagnostics.TesterName = DiagnosticsFormatter.NormalizeName(testerName);
            diagnostics.SubmitReport(DiagnosticsFormatter.NormalizeNote(note));

            Close();
            MessageRequested?.Invoke(DiagnosticsFormatter.SubmittedMessage);
        }

        /// <summary>"Cancelar", a tap on the scrim, or the system back button:
        /// discards the report and its screenshot. Idempotent.</summary>
        public void Cancel()
        {
            if (!IsOpen) return;
            diagnostics.CancelReport();
            Close();
        }

        void Close()
        {
            IsOpen = false;
            HasScreenshot = false;
            IsEditingName = false;
            note = "";
            Changed?.Invoke();
        }

        // ---- "Diagnóstico" area ------------------------------------------------

        /// <summary>"Enviar agora". Fire-and-forget; the status line is the
        /// feedback, through the recorder's own change event.</summary>
        public void SendNow()
        {
            if (!IsAvailable) return;
            diagnostics.SendNow();
        }

        /// <summary>
        /// "Compartilhar arquivo". Busy until the recorder answers; a failure asks
        /// for a snackbar, a success asks for nothing — the system share sheet
        /// that just opened is the feedback. A tap while busy is ignored.
        /// </summary>
        public void Share()
        {
            if (disposed || !IsAvailable || IsSharing) return;

            // Set before the call: the recorder may answer from inside it.
            IsSharing = true;
            Changed?.Invoke();
            diagnostics.ShareArchive(OnShareDone);
        }

        void OnShareDone(bool ok, string _)
        {
            if (!IsSharing) return;
            IsSharing = false;
            if (disposed) return;
            Changed?.Invoke();
            if (!ok) MessageRequested?.Invoke(DiagnosticsFormatter.ShareFailedMessage);
        }

        /// <summary>The recorder's numbers moved. Only worth a repaint while the
        /// sheet — the one place they are shown — is up.</summary>
        void OnDiagnosticsChanged()
        {
            if (disposed || !IsOpen) return;
            Changed?.Invoke();
        }
    }
}
