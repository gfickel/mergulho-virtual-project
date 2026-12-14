using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// A recorder that does what the tests tell it. Shared by
    /// <see cref="DiagnosticsReportViewModelTests"/> and
    /// <see cref="DiagnosticsReportOverlayTests"/>.
    ///
    /// <para>Like the real one it answers <see cref="BeginReport"/> and
    /// <see cref="ShareArchive"/> LATER by default — the test completes them by
    /// hand — because "nothing opens until the callback" is the behaviour worth
    /// pinning. The two <c>…Immediately</c> switches answer from inside the call
    /// instead, which the real recorder also does on its refusal paths.</para>
    /// </summary>
    internal sealed class FakeDiagnostics : IDiagnostics
    {
        public bool Available = true;
        public bool AcceptBegin = true;
        public bool AnswerBeginImmediately;
        public string ImmediateScreenshot = "/diag/shot-143200-1.jpg.pending";
        public bool AnswerShareImmediately;
        public bool ImmediateShareOk;
        public DiagnosticsStatus Status;

        public int BeginCalls;
        public int CancelCalls;
        public int SendNowCalls;
        public int ShareCalls;
        public readonly List<string> Submitted = new List<string>();
        public readonly List<string> NamesSaved = new List<string>();
        /// <summary>Calls in order, to pin "the name is saved BEFORE the report is
        /// filed" (the report's header line carries the name).</summary>
        public readonly List<string> Log = new List<string>();

        string testerName = "";
        Action<string> pendingReady;
        Action<bool, string> pendingShare;

        public event Action Changed;

        public bool IsAvailable => Available;

        public string TesterName
        {
            get => testerName;
            set
            {
                testerName = value ?? "";
                NamesSaved.Add(testerName);
                Log.Add("name");
            }
        }

        /// <summary>Seeds the saved name without counting as a save.</summary>
        public void SeedName(string name) => testerName = name ?? "";

        public bool CaptureInFlight => pendingReady != null;
        public bool ShareInFlight => pendingShare != null;
        public int ChangedSubscribers => Changed == null ? 0 : Changed.GetInvocationList().Length;

        public bool BeginReport(Action<string> onReady)
        {
            BeginCalls++;
            if (!Available || !AcceptBegin || pendingReady != null) return false;
            if (AnswerBeginImmediately)
            {
                onReady(ImmediateScreenshot);
                return true;
            }
            pendingReady = onReady;
            return true;
        }

        /// <summary>The recorder's callback, a frame or two later.</summary>
        public void CompleteCapture(string screenshotPath)
        {
            Action<string> ready = pendingReady;
            pendingReady = null;
            ready(screenshotPath);
        }

        public void SubmitReport(string note)
        {
            Submitted.Add(note);
            Log.Add("submit");
        }

        public void CancelReport()
        {
            CancelCalls++;
            Log.Add("cancel");
        }

        public DiagnosticsStatus GetStatus() => Status;

        public void SendNow() => SendNowCalls++;

        public void ShareArchive(Action<bool, string> done)
        {
            ShareCalls++;
            if (AnswerShareImmediately)
            {
                done(ImmediateShareOk, ImmediateShareOk ? "content://fake/1" : "nothing to share yet");
                return;
            }
            pendingShare = done;
        }

        public void CompleteShare(bool ok, string message = "")
        {
            Action<bool, string> done = pendingShare;
            pendingShare = null;
            done(ok, message);
        }

        public void RaiseChanged() => Changed?.Invoke();
    }

    /// <summary>
    /// The tester report flow, without a view: tap → capture → sheet → submit or
    /// cancel, plus the "Diagnóstico" tools. The order of those states is the
    /// whole feature (a sheet opened before the screenshot is IN the screenshot),
    /// so each transition is pinned on its own.
    /// </summary>
    public class DiagnosticsReportViewModelTests
    {
        static readonly DateTime Now = new DateTime(2026, 11, 26, 16, 40, 0, DateTimeKind.Utc);

        /// <summary>Fernando de Noronha, UTC−2, as a fixed offset.</summary>
        static DateTime ToLocal(DateTime utc) => utc.AddHours(-2);

        FakeDiagnostics diag;
        DiagnosticsReportViewModel vm;
        int changed;
        List<string> messages;

        [SetUp]
        public void SetUp()
        {
            diag = new FakeDiagnostics();
            messages = new List<string>();
            changed = 0;
            vm = NewViewModel(diag);
        }

        DiagnosticsReportViewModel NewViewModel(IDiagnostics service)
        {
            var created = new DiagnosticsReportViewModel(service, () => Now, ToLocal);
            created.Changed += () => changed++;
            created.MessageRequested += messages.Add;
            return created;
        }

        void OpenSheet(string screenshot = "/diag/shot.jpg.pending")
        {
            Assert.That(vm.BeginReport(), Is.True);
            diag.CompleteCapture(screenshot);
        }

        // ---- Availability ----------------------------------------------------

        [Test]
        public void WithNoRecorder_NothingIsAvailable_AndATapDoesNothing()
        {
            diag.Available = false;

            Assert.That(vm.IsAvailable, Is.False);
            Assert.That(vm.BeginReport(), Is.False);
            Assert.That(diag.BeginCalls, Is.EqualTo(0), "the recorder is not even asked");
            Assert.That(vm.IsCapturing, Is.False);
            Assert.That(vm.IsOpen, Is.False);
        }

        [Test]
        public void ANullService_IsSurvivable()
        {
            var orphan = new DiagnosticsReportViewModel(null, () => Now, ToLocal);

            Assert.That(orphan.IsAvailable, Is.False);
            Assert.That(orphan.BeginReport(), Is.False);
            Assert.DoesNotThrow(orphan.Cancel);
            Assert.DoesNotThrow(orphan.Submit);
            Assert.DoesNotThrow(orphan.SendNow);
            Assert.DoesNotThrow(orphan.Share);
            Assert.That(orphan.StatusText, Is.EqualTo(DiagnosticsFormatter.NothingToSend));
            Assert.DoesNotThrow(orphan.Dispose);
        }

        // ---- Tap → capture → open --------------------------------------------

        [Test]
        public void ATap_StartsOneCapture_AndOpensNothingYet()
        {
            Assert.That(vm.BeginReport(), Is.True);

            Assert.That(diag.BeginCalls, Is.EqualTo(1));
            Assert.That(vm.IsCapturing, Is.True, "the button is busy until the recorder answers");
            Assert.That(vm.IsOpen, Is.False, "a sheet opened now would be in the screenshot");
            Assert.That(changed, Is.EqualTo(1));
        }

        [Test]
        public void ASecondTapWhileCapturing_IsIgnored()
        {
            vm.BeginReport();

            Assert.That(vm.BeginReport(), Is.False);
            Assert.That(diag.BeginCalls, Is.EqualTo(1), "one tap, one capture");
        }

        [Test]
        public void TheCallback_OpensTheSheet_WithAScreenshot()
        {
            vm.BeginReport();
            diag.CompleteCapture("/diag/shot-143200-1.jpg.pending");

            Assert.That(vm.IsCapturing, Is.False);
            Assert.That(vm.IsOpen, Is.True);
            Assert.That(vm.HasScreenshot, Is.True);
            Assert.That(vm.ScreenshotText, Is.EqualTo("Captura de tela incluída"));
            Assert.That(changed, Is.EqualTo(2), "busy, then open");
        }

        [Test]
        public void TheCallback_OpensTheSheet_WithoutAScreenshot()
        {
            vm.BeginReport();
            diag.CompleteCapture(null);

            Assert.That(vm.IsOpen, Is.True, "no screenshot is still a report");
            Assert.That(vm.HasScreenshot, Is.False);
            Assert.That(vm.ScreenshotText, Is.EqualTo("Sem captura de tela"));
        }

        [Test]
        public void ARecorderThatAnswersFromInsideTheCall_StillOpensTheSheetOnce()
        {
            diag.AnswerBeginImmediately = true;

            Assert.That(vm.BeginReport(), Is.True);

            Assert.That(vm.IsCapturing, Is.False);
            Assert.That(vm.IsOpen, Is.True);
            Assert.That(changed, Is.EqualTo(1), "one repaint, already open — no busy frame after the fact");
        }

        [Test]
        public void ARefusedBegin_LeavesTheButtonEnabled_AndOpensNothing()
        {
            diag.AcceptBegin = false;

            Assert.That(vm.BeginReport(), Is.False);

            Assert.That(diag.BeginCalls, Is.EqualTo(1));
            Assert.That(vm.IsCapturing, Is.False);
            Assert.That(vm.IsOpen, Is.False);
            Assert.That(changed, Is.EqualTo(0), "nothing changed, so nothing to repaint");

            diag.AcceptBegin = true;
            Assert.That(vm.BeginReport(), Is.True, "and the next tap works");
        }

        [Test]
        public void ATapWhileTheSheetIsOpen_IsIgnored()
        {
            OpenSheet();

            Assert.That(vm.BeginReport(), Is.False);
            Assert.That(diag.BeginCalls, Is.EqualTo(1));
        }

        // ---- The name --------------------------------------------------------

        [Test]
        public void WithNoSavedName_TheFieldIsShown_Empty()
        {
            OpenSheet();

            Assert.That(vm.TesterName, Is.EqualTo(""));
            Assert.That(vm.IsEditingName, Is.True);
            Assert.That(vm.NameSummaryText, Is.Null, "null hides the summary line");
        }

        [Test]
        public void WithASavedName_ItIsPreFilled_AndShownAsOneLine()
        {
            diag.SeedName("Ana Souza");

            OpenSheet();

            Assert.That(vm.TesterName, Is.EqualTo("Ana Souza"));
            Assert.That(vm.IsEditingName, Is.False, "repeat reports do not ask again");
            Assert.That(vm.NameSummaryText, Is.EqualTo("Seu nome: Ana Souza"));
        }

        [Test]
        public void EditName_SwapsTheSummaryForTheField_KeepingTheName()
        {
            diag.SeedName("Ana Souza");
            OpenSheet();
            changed = 0;

            vm.EditName();

            Assert.That(vm.IsEditingName, Is.True);
            Assert.That(vm.NameSummaryText, Is.Null);
            Assert.That(vm.TesterName, Is.EqualTo("Ana Souza"), "still editable, not cleared");
            Assert.That(changed, Is.EqualTo(1));

            vm.EditName();
            Assert.That(changed, Is.EqualTo(1), "idempotent");
        }

        [Test]
        public void Typing_RaisesNothing()
        {
            OpenSheet();
            changed = 0;

            vm.Note = "o tubarão";
            vm.TesterName = "Ana";

            Assert.That(changed, Is.EqualTo(0), "a repaint per keystroke would fight the field");
        }

        // ---- Submit ----------------------------------------------------------

        [Test]
        public void Submit_SavesTheName_FilesTheTrimmedNote_Closes_AndConfirms()
        {
            OpenSheet();
            vm.TesterName = "  Ana Souza ";
            vm.Note = "  o tubarão atravessou a areia \n";

            vm.Submit();

            Assert.That(diag.NamesSaved, Is.EqualTo(new[] { "Ana Souza" }));
            Assert.That(diag.Submitted, Is.EqualTo(new[] { "o tubarão atravessou a areia" }));
            Assert.That(diag.Log, Is.EqualTo(new[] { "name", "submit" }),
                "the name goes in first, so the report is filed under it");
            Assert.That(diag.CancelCalls, Is.EqualTo(0));
            Assert.That(vm.IsOpen, Is.False, "closed at once — nothing waits on the upload");
            Assert.That(messages, Is.EqualTo(new[] { "Registro salvo. Será enviado quando houver conexão." }));
        }

        [Test]
        public void Submit_WithNothingTyped_StillFilesAReport()
        {
            diag.SeedName("Ana");
            OpenSheet();

            vm.Submit();

            Assert.That(diag.Submitted, Is.EqualTo(new[] { "" }), "the note is optional");
            Assert.That(diag.NamesSaved, Is.EqualTo(new[] { "Ana" }));
            Assert.That(messages.Count, Is.EqualTo(1));
        }

        [Test]
        public void Submit_CapsTheNoteAtAThousandCharacters()
        {
            OpenSheet();
            vm.Note = new string('n', 3000);

            vm.Submit();

            Assert.That(diag.Submitted[0].Length, Is.EqualTo(1000));
        }

        [Test]
        public void Submit_WhenNothingIsOpen_DoesNothing()
        {
            vm.Submit();

            Assert.That(diag.Submitted, Is.Empty);
            Assert.That(diag.NamesSaved, Is.Empty);
            Assert.That(messages, Is.Empty);
        }

        [Test]
        public void TheNextReport_StartsWithAnEmptyNote_AndTheNameJustSaved()
        {
            OpenSheet();
            vm.TesterName = "Ana";
            vm.Note = "primeiro";
            vm.Submit();

            OpenSheet();

            Assert.That(vm.Note, Is.EqualTo(""));
            Assert.That(vm.TesterName, Is.EqualTo("Ana"));
            Assert.That(vm.IsEditingName, Is.False, "two taps from here: the button, then Enviar");
        }

        // ---- Cancel ----------------------------------------------------------

        [Test]
        public void Cancel_DiscardsTheReport_AndCloses_WithoutAMessage()
        {
            OpenSheet();
            vm.Note = "deixa pra lá";

            vm.Cancel();

            Assert.That(diag.CancelCalls, Is.EqualTo(1));
            Assert.That(diag.Submitted, Is.Empty);
            Assert.That(diag.NamesSaved, Is.Empty, "a cancelled report does not save the name either");
            Assert.That(vm.IsOpen, Is.False);
            Assert.That(messages, Is.Empty);

            vm.Cancel();
            Assert.That(diag.CancelCalls, Is.EqualTo(1), "idempotent");
        }

        // ---- Status line -----------------------------------------------------

        [Test]
        public void StatusText_ReadsAFreshSnapshot_ThroughTheFormatter()
        {
            diag.Status = new DiagnosticsStatus { FilesWaiting = 3 };
            Assert.That(vm.StatusText, Is.EqualTo("3 arquivos aguardando envio · Nenhum envio ainda"));

            diag.Status = new DiagnosticsStatus
            {
                FilesSent = 4,
                LastUploadOk = true,
                LastUploadUtc = new DateTime(2026, 11, 26, 16, 32, 0, DateTimeKind.Utc),
            };
            Assert.That(vm.StatusText, Is.EqualTo("Tudo enviado · Último envio: 14:32"),
                "in the phone's time (UTC−2 here), not UTC");
        }

        [Test]
        public void AServiceChange_RepaintsWhileTheSheetIsOpen_AndOnlyThen()
        {
            diag.RaiseChanged();
            Assert.That(changed, Is.EqualTo(0), "closed: nothing shows the numbers");

            OpenSheet();
            changed = 0;
            diag.RaiseChanged();
            Assert.That(changed, Is.EqualTo(1));

            vm.Cancel();
            changed = 0;
            Assert.DoesNotThrow(diag.RaiseChanged);
            Assert.That(changed, Is.EqualTo(0));
        }

        // ---- Diagnóstico tools ------------------------------------------------

        [Test]
        public void SendNow_IsPassedStraightThrough()
        {
            OpenSheet();

            vm.SendNow();

            Assert.That(diag.SendNowCalls, Is.EqualTo(1));
            Assert.That(vm.IsOpen, Is.True, "it does not close the sheet");
            Assert.That(messages, Is.Empty);
        }

        [Test]
        public void Share_IsBusyUntilTheRecorderAnswers_AndIgnoresASecondTap()
        {
            OpenSheet();
            changed = 0;

            vm.Share();

            Assert.That(vm.IsSharing, Is.True);
            Assert.That(vm.ShareLabel, Is.EqualTo("Preparando arquivo…"));
            Assert.That(changed, Is.EqualTo(1));

            vm.Share();
            Assert.That(diag.ShareCalls, Is.EqualTo(1));
        }

        [Test]
        public void Share_Success_ClearsTheBusyState_AndSaysNothing()
        {
            OpenSheet();
            vm.Share();

            diag.CompleteShare(true, "content://fake/1");

            Assert.That(vm.IsSharing, Is.False);
            Assert.That(vm.ShareLabel, Is.EqualTo("Compartilhar arquivo"));
            Assert.That(messages, Is.Empty, "the system share sheet is the feedback");
        }

        [Test]
        public void Share_Failure_ClearsTheBusyState_AndAsksForASnackbar()
        {
            OpenSheet();
            vm.Share();

            diag.CompleteShare(false, "IOException: disk full");

            Assert.That(vm.IsSharing, Is.False);
            Assert.That(messages, Is.EqualTo(new[] { "Não foi possível compartilhar o arquivo." }),
                "the recorder's reason is a developer's string and is not shown");
        }

        [Test]
        public void Share_ARefusalFromInsideTheCall_DoesNotLeaveTheButtonBusy()
        {
            diag.AnswerShareImmediately = true;
            diag.ImmediateShareOk = false;
            OpenSheet();

            vm.Share();

            Assert.That(vm.IsSharing, Is.False);
            Assert.That(messages.Count, Is.EqualTo(1));
        }

        [Test]
        public void Share_AnsweringAfterTheSheetClosed_StillReportsAFailure()
        {
            OpenSheet();
            vm.Share();
            vm.Cancel();

            Assert.DoesNotThrow(() => diag.CompleteShare(false));

            Assert.That(vm.IsSharing, Is.False);
            Assert.That(messages, Is.EqualTo(new[] { DiagnosticsFormatter.ShareFailedMessage }));
        }

        // ---- Lifetime --------------------------------------------------------

        [Test]
        public void Dispose_Unsubscribes_AndIsIdempotent()
        {
            Assert.That(diag.ChangedSubscribers, Is.EqualTo(1));

            vm.Dispose();
            vm.Dispose();

            Assert.That(diag.ChangedSubscribers, Is.EqualTo(0));
        }

        [Test]
        public void ACaptureThatAnswersAfterDispose_IsDiscarded_NotOpened()
        {
            vm.BeginReport();
            vm.Dispose();
            changed = 0;

            diag.CompleteCapture("/diag/shot.jpg.pending");

            Assert.That(vm.IsOpen, Is.False);
            Assert.That(diag.CancelCalls, Is.EqualTo(1), "its screenshot is not left pending on disk");
            Assert.That(changed, Is.EqualTo(0));
        }
    }
}
