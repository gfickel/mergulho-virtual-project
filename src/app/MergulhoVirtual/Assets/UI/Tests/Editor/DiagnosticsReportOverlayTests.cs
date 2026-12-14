using System;
using System.Linq;
using System.Reflection;
using MergulhoVirtual.DesignSystem;
using MergulhoVirtual.UI.Navigation;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// The tester-build "Reportar problema" layer. Two kinds of thing are pinned.
    ///
    /// <para><b>Structure that a screenshot cannot show.</b> The layer sits above
    /// every screen and the navigation bar, so one pickable element too many
    /// swallows taps app-wide, and a layer left in flex flow pushes the bar off
    /// screen. Same reasoning as <see cref="MergulhoScreenTests"/>'s pickability
    /// guard, with the whole app at stake instead of one HUD.</para>
    ///
    /// <para><b>The flow, through the real controls.</b> EditMode has no panel,
    /// so a <c>Clickable</c> cannot be driven with a pointer event; these tests
    /// raise the DS components' own <c>Clicked</c> events instead (see
    /// <see cref="Click"/>), which runs the handlers the view actually wired —
    /// a button wired to the wrong ViewModel method fails here. With no panel the
    /// sheet is a standalone <see cref="MdBottomSheet"/> rather than one on the
    /// overlay layer; everything inside it is built by the same code.</para>
    /// </summary>
    public class DiagnosticsReportOverlayTests
    {
        static readonly DateTime Now = new DateTime(2026, 11, 26, 16, 40, 0, DateTimeKind.Utc);

        static DateTime ToLocal(DateTime utc) => utc.AddHours(-2);

        FakeDiagnostics diag;
        DiagnosticsReportViewModel vm;

        [SetUp]
        public void SetUp()
        {
            diag = new FakeDiagnostics();
            vm = new DiagnosticsReportViewModel(diag, () => Now, ToLocal);
        }

        DiagnosticsReportOverlay NewOverlay() => new DiagnosticsReportOverlay(vm);

        /// <summary>
        /// A tap. <c>MdButton</c> / <c>MdIconButton</c> declare <c>Clicked</c> as a
        /// field-like event, whose backing delegate is a private field of the same
        /// name; invoking it runs exactly what a real click runs. A disabled
        /// element raises no click, and neither does this.
        /// </summary>
        static void Click(VisualElement control)
        {
            Assert.That(control, Is.Not.Null, "the control to tap is not in the tree");
            if (!control.enabledSelf) return;

            FieldInfo field = control.GetType().GetField("Clicked", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null,
                $"{control.GetType().Name}.Clicked is no longer a field-like event — update this helper");
            ((Action)field.GetValue(control))?.Invoke();
        }

        DiagnosticsReportOverlay OpenedOverlay(string screenshot = "/diag/shot.jpg.pending")
        {
            var overlay = NewOverlay();
            Click(overlay.Button);
            diag.CompleteCapture(screenshot);
            Assert.That(overlay.Sheet, Is.Not.Null, "the sheet should be open");
            return overlay;
        }

        static T In<T>(DiagnosticsReportOverlay overlay, string className) where T : VisualElement
        {
            var found = overlay.Sheet.Q<T>(className: className);
            Assert.That(found, Is.Not.Null, $"no {typeof(T).Name} with class '{className}' in the sheet");
            return found;
        }

        static bool Shown(VisualElement element) => element.style.display.value != DisplayStyle.None;

        // ---- Availability ----------------------------------------------------

        [Test]
        public void WithNoRecorder_NothingIsAddedToTheTree()
        {
            diag.Available = false;

            var overlay = NewOverlay();

            Assert.That(overlay.childCount, Is.EqualTo(0));
            Assert.That(overlay.Button, Is.Null);
            Assert.That(overlay.Q<MdIconButton>(), Is.Null);
            Assert.That(overlay.Query<VisualElement>().ToList().Count(e => e.pickingMode == PickingMode.Position),
                Is.EqualTo(0), "not even the empty layer takes a tap");
            Assert.That(overlay.HandleBackPressed(), Is.False);
        }

        [Test]
        public void WithARecorder_ThereIsExactlyOneButton()
        {
            var overlay = NewOverlay();

            Assert.That(overlay.childCount, Is.EqualTo(1));
            Assert.That(overlay.Button, Is.Not.Null);
            Assert.That(overlay.Button.Icon, Is.EqualTo("bug_report"));
            Assert.That(MdIconGlyphs.Map.ContainsKey(DiagnosticsReportOverlay.ButtonIcon), Is.True,
                "the glyph must be in the shipped subset or the button renders empty");
            Assert.That(overlay.Button.tooltip, Is.EqualTo("Reportar problema"));
            Assert.That(overlay.Button.ClassListContains(DiagnosticsReportOverlay.ButtonClassName), Is.True);
            Assert.That(overlay.Sheet, Is.Null);
        }

        // ---- Structure -------------------------------------------------------

        /// <summary>
        /// The pickability guard. This layer covers the whole shell, navigation
        /// bar included, so ANY pickable element in it besides the button eats
        /// taps on every screen — invisibly, because the layer is transparent.
        /// The walk covers the whole tree, so something added later fails here
        /// without this test having to know its name.
        /// </summary>
        [Test]
        public void OnlyTheButtonIsPickable()
        {
            var overlay = NewOverlay();

            Assert.That(overlay.pickingMode, Is.EqualTo(PickingMode.Ignore),
                "the layer spans the screen; it must never take a tap itself");
            Assert.That(overlay.Button.pickingMode, Is.EqualTo(PickingMode.Position),
                "the button has to be tappable");

            var strays = overlay.Query<VisualElement>().ToList()
                .Where(e => e.pickingMode == PickingMode.Position)
                .Where(e => e != overlay.Button)
                .Select(e => $"{e.GetType().Name} '{e.name}' [{string.Join(" ", e.GetClasses())}]")
                .ToList();
            Assert.That(strays, Is.Empty, "pickable elements other than the button");
        }

        /// <summary>
        /// Inline, not USS, on purpose: if the stylesheet ever fails to load the
        /// layer must still be out of flex flow. In flow it would be a third
        /// child of the router's column and take space from the screens and the
        /// navigation bar.
        /// </summary>
        [Test]
        public void TheLayerIsOutOfFlow_AndFillsItsParent()
        {
            var overlay = NewOverlay();

            Assert.That(overlay.style.position.value, Is.EqualTo(Position.Absolute));
            Assert.That(overlay.style.left.value.value, Is.EqualTo(0f));
            Assert.That(overlay.style.top.value.value, Is.EqualTo(0f));
            Assert.That(overlay.style.right.value.value, Is.EqualTo(0f));
            Assert.That(overlay.style.bottom.value.value, Is.EqualTo(0f));
        }

        [Test]
        public void ItIsNotAScreen()
        {
            // An IAppScreen would be auto-discovered by the screenshot harness and
            // could be registered on the router under a route. This is a layer.
            Assert.That(NewOverlay(), Is.Not.InstanceOf<IAppScreen>());
        }

        [Test]
        public void SideInsets_NarrowTheLayer_SoTheButtonClearsACutOut()
        {
            var overlay = NewOverlay();

            overlay.SetEdgeInsets(47f, 12f, 30f, 34f);

            Assert.That(overlay.style.left.value.value, Is.EqualTo(12f));
            Assert.That(overlay.style.right.value.value, Is.EqualTo(30f));
            Assert.That(overlay.style.top.value.value, Is.EqualTo(0f), "the top inset is the sheet's, not the layer's");
        }

        [Test]
        public void TheStylesheet_IsWhereTheHostLoadsItFrom()
        {
            // AppUiHost does Resources.Load with this name. A rename or a move out
            // of a Resources folder would leave a tester build with an unstyled
            // button and nothing but one log line to say so.
            var sheet = Resources.Load<StyleSheet>(DiagnosticsReportOverlay.StyleSheetResource);
            Assert.That(sheet, Is.Not.Null);
        }

        // ---- Tap → capture → sheet --------------------------------------------

        [Test]
        public void ATap_StartsOneCapture_DisablesTheButton_AndOpensNothing()
        {
            var overlay = NewOverlay();

            Click(overlay.Button);

            Assert.That(diag.BeginCalls, Is.EqualTo(1));
            Assert.That(overlay.Button.enabledSelf, Is.False, "busy until the recorder answers");
            Assert.That(overlay.Sheet, Is.Null, "the sheet must not be in its own screenshot");
        }

        [Test]
        public void ASecondTapWhileBusy_StartsNothing()
        {
            var overlay = NewOverlay();
            Click(overlay.Button);

            Click(overlay.Button);

            Assert.That(diag.BeginCalls, Is.EqualTo(1));
        }

        [Test]
        public void ARefusedBegin_LeavesTheButtonEnabled_AndOpensNothing()
        {
            diag.AcceptBegin = false;
            var overlay = NewOverlay();

            Click(overlay.Button);

            Assert.That(diag.BeginCalls, Is.EqualTo(1));
            Assert.That(overlay.Button.enabledSelf, Is.True);
            Assert.That(overlay.Sheet, Is.Null);
        }

        [Test]
        public void TheCallback_OpensTheSheet_AndReEnablesTheButton()
        {
            var overlay = NewOverlay();
            Click(overlay.Button);

            diag.CompleteCapture("/diag/shot.jpg.pending");

            Assert.That(overlay.Sheet, Is.Not.Null);
            Assert.That(overlay.Sheet.ClassListContains(DiagnosticsReportOverlay.SheetClassName), Is.True);
            Assert.That(overlay.Sheet.ShowHandle, Is.False, "the handle promises a drag that is not implemented");
            Assert.That(overlay.Button.enabledSelf, Is.True);
            Assert.That(overlay.Sheet.Q<Label>(className: "mv-diag-sheet__title").text, Is.EqualTo("Reportar problema"));
        }

        [Test]
        public void TheSheet_SaysAScreenshotIsIncluded()
        {
            var overlay = OpenedOverlay("/diag/shot.jpg.pending");

            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.ScreenshotClassName).text,
                Is.EqualTo("Captura de tela incluída"));
        }

        [Test]
        public void TheSheet_SaysWhenThereIsNoScreenshot()
        {
            var overlay = OpenedOverlay(screenshot: null);

            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.ScreenshotClassName).text,
                Is.EqualTo("Sem captura de tela"));
        }

        [Test]
        public void TheNoteField_IsMultiLine_Optional_AndCappedAtAThousand()
        {
            var overlay = OpenedOverlay();
            var note = In<MdTextField>(overlay, DiagnosticsReportOverlay.NoteClassName);

            Assert.That(note.LabelText, Is.EqualTo("O que aconteceu?"));
            Assert.That(note.Value, Is.EqualTo(""));
            var input = note.Q<TextField>();
            Assert.That(input.multiline, Is.True);
            Assert.That(input.maxLength, Is.EqualTo(1000));
        }

        // ---- The name --------------------------------------------------------

        [Test]
        public void WithNoSavedName_TheNameFieldIsShown()
        {
            var overlay = OpenedOverlay();
            var field = In<MdTextField>(overlay, DiagnosticsReportOverlay.NameClassName);

            Assert.That(Shown(field), Is.True);
            Assert.That(field.LabelText, Is.EqualTo("Seu nome"));
            Assert.That(field.Value, Is.EqualTo(""));
            Assert.That(field.Q<TextField>().maxLength, Is.EqualTo(80));
            Assert.That(Shown(overlay.Sheet.Q(className: "mv-diag-sheet__name-row")), Is.False);
        }

        [Test]
        public void WithASavedName_ItIsOneLine_AndTheFieldIsHiddenButPreFilled()
        {
            diag.SeedName("Ana Souza");

            var overlay = OpenedOverlay();

            Assert.That(Shown(overlay.Sheet.Q(className: "mv-diag-sheet__name-row")), Is.True);
            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.NameSummaryClassName).text,
                Is.EqualTo("Seu nome: Ana Souza"));
            var field = In<MdTextField>(overlay, DiagnosticsReportOverlay.NameClassName);
            Assert.That(Shown(field), Is.False);
            Assert.That(field.Value, Is.EqualTo("Ana Souza"));
        }

        [Test]
        public void Alterar_SwapsTheLineForTheField()
        {
            diag.SeedName("Ana Souza");
            var overlay = OpenedOverlay();
            var sheetBefore = overlay.Sheet;

            Click(overlay.Sheet.Q<MdButton>(className: "mv-diag-sheet__name-change"));

            Assert.That(Shown(overlay.Sheet.Q(className: "mv-diag-sheet__name-row")), Is.False);
            var field = In<MdTextField>(overlay, DiagnosticsReportOverlay.NameClassName);
            Assert.That(Shown(field), Is.True);
            Assert.That(field.Value, Is.EqualTo("Ana Souza"), "still there to edit");
            Assert.That(overlay.Sheet, Is.SameAs(sheetBefore), "a repaint must not rebuild the sheet under the user");
        }

        // ---- Enviar ----------------------------------------------------------

        [Test]
        public void Enviar_SavesTheName_SubmitsTheTrimmedNote_Closes_AndShowsTheSnackbarText()
        {
            var overlay = OpenedOverlay();
            In<MdTextField>(overlay, DiagnosticsReportOverlay.NoteClassName).Value = "  o tubarão sumiu \n";
            In<MdTextField>(overlay, DiagnosticsReportOverlay.NameClassName).Value = " Ana Souza ";

            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.SubmitClassName));

            Assert.That(diag.NamesSaved, Is.EqualTo(new[] { "Ana Souza" }));
            Assert.That(diag.Submitted, Is.EqualTo(new[] { "o tubarão sumiu" }));
            Assert.That(diag.CancelCalls, Is.EqualTo(0));
            Assert.That(overlay.Sheet, Is.Null, "closed immediately — fire-and-forget");
            Assert.That(vm.IsOpen, Is.False);
            Assert.That(overlay.LastMessage, Is.EqualTo("Registro salvo. Será enviado quando houver conexão."));
            Assert.That(overlay.Button.enabledSelf, Is.True, "ready for the next report");
        }

        [Test]
        public void Enviar_WithASavedNameAndNothingTyped_IsTwoTapsInTotal()
        {
            diag.SeedName("Ana");
            var overlay = NewOverlay();

            Click(overlay.Button);                                   // tap 1
            diag.CompleteCapture("/diag/shot.jpg.pending");
            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.SubmitClassName));   // tap 2

            Assert.That(diag.Submitted, Is.EqualTo(new[] { "" }));
            Assert.That(diag.NamesSaved, Is.EqualTo(new[] { "Ana" }));
            Assert.That(overlay.Sheet, Is.Null);
        }

        [Test]
        public void TheSubmitButton_IsThePrimaryAction_AndCancelIsNot()
        {
            var overlay = OpenedOverlay();

            var submit = In<MdButton>(overlay, DiagnosticsReportOverlay.SubmitClassName);
            var cancel = In<MdButton>(overlay, DiagnosticsReportOverlay.CancelClassName);
            Assert.That(submit.Text, Is.EqualTo("Enviar"));
            Assert.That(submit.Variant, Is.EqualTo(MdButtonVariant.Filled));
            Assert.That(cancel.Text, Is.EqualTo("Cancelar"));
            Assert.That(cancel.Variant, Is.EqualTo(MdButtonVariant.Text));
        }

        [Test]
        public void ASecondReport_GetsAFreshSheet()
        {
            var overlay = OpenedOverlay();
            In<MdTextField>(overlay, DiagnosticsReportOverlay.NoteClassName).Value = "primeiro";
            In<MdTextField>(overlay, DiagnosticsReportOverlay.NameClassName).Value = "Ana";
            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.SubmitClassName));

            Click(overlay.Button);
            diag.CompleteCapture(null);

            Assert.That(In<MdTextField>(overlay, DiagnosticsReportOverlay.NoteClassName).Value, Is.EqualTo(""));
            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.NameSummaryClassName).text,
                Is.EqualTo("Seu nome: Ana"));
        }

        // ---- Cancel: button, scrim, back ---------------------------------------

        [Test]
        public void Cancelar_CancelsTheReport_AndClosesWithoutAMessage()
        {
            var overlay = OpenedOverlay();
            In<MdTextField>(overlay, DiagnosticsReportOverlay.NoteClassName).Value = "deixa";

            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.CancelClassName));

            Assert.That(diag.CancelCalls, Is.EqualTo(1));
            Assert.That(diag.Submitted, Is.Empty);
            Assert.That(overlay.Sheet, Is.Null);
            Assert.That(overlay.LastMessage, Is.Null);
        }

        [Test]
        public void DismissingTheSheet_CancelsTheReport()
        {
            // What a tap on the scrim does: MdBottomSheet closes itself and raises
            // Closed, with the ViewModel still believing the sheet is open.
            var overlay = OpenedOverlay();

            overlay.Sheet.Close();

            Assert.That(diag.CancelCalls, Is.EqualTo(1));
            Assert.That(vm.IsOpen, Is.False);
            Assert.That(overlay.Sheet, Is.Null);
        }

        [Test]
        public void Back_ClosesTheSheet_AndCancelsTheReport()
        {
            var overlay = OpenedOverlay();

            Assert.That(overlay.HandleBackPressed(), Is.True, "consumed: the host must not also act on it");

            Assert.That(diag.CancelCalls, Is.EqualTo(1));
            Assert.That(overlay.Sheet, Is.Null);
        }

        [Test]
        public void Back_WithNoSheet_IsNotConsumed()
        {
            var overlay = NewOverlay();

            Assert.That(overlay.HandleBackPressed(), Is.False);
            Assert.That(diag.CancelCalls, Is.EqualTo(0));

            Click(overlay.Button); // capturing, still nothing to close
            Assert.That(overlay.HandleBackPressed(), Is.False);
        }

        // ---- Diagnóstico -------------------------------------------------------

        [Test]
        public void TheStatusLine_ShowsWhatIsWaiting()
        {
            diag.Status = new DiagnosticsStatus { FilesWaiting = 3 };

            var overlay = OpenedOverlay();

            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.StatusClassName).text,
                Is.EqualTo("3 arquivos aguardando envio · Nenhum envio ainda"));
        }

        [Test]
        public void AServiceChange_RefreshesTheStatusLine_WhileTheSheetIsOpen()
        {
            diag.Status = new DiagnosticsStatus { FilesWaiting = 3 };
            var overlay = OpenedOverlay();
            var sheetBefore = overlay.Sheet;
            var note = In<MdTextField>(overlay, DiagnosticsReportOverlay.NoteClassName);
            note.Value = "digitando";

            diag.Status = new DiagnosticsStatus
            {
                FilesSent = 3,
                LastUploadOk = true,
                LastUploadUtc = new DateTime(2026, 11, 26, 16, 32, 0, DateTimeKind.Utc),
            };
            diag.RaiseChanged();

            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.StatusClassName).text,
                Is.EqualTo("Tudo enviado · Último envio: 14:32"));
            Assert.That(overlay.Sheet, Is.SameAs(sheetBefore));
            Assert.That(note.Value, Is.EqualTo("digitando"), "a refresh must not wipe what is being typed");
        }

        [Test]
        public void AServiceChange_AfterTheSheetClosed_DoesNotThrow()
        {
            var overlay = OpenedOverlay();
            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.CancelClassName));

            Assert.DoesNotThrow(diag.RaiseChanged);
            Assert.That(overlay.Sheet, Is.Null);
        }

        [Test]
        public void SuspendedUploads_PointAtTheShareButton()
        {
            diag.Status = new DiagnosticsStatus { UploadsSuspended = true, FilesWaiting = 5 };

            var overlay = OpenedOverlay();

            Assert.That(In<Label>(overlay, DiagnosticsReportOverlay.StatusClassName).text,
                Is.EqualTo("Envio automático indisponível — use Compartilhar"));
        }

        [Test]
        public void EnviarAgora_AsksTheRecorderToSend_AndKeepsTheSheetOpen()
        {
            var overlay = OpenedOverlay();
            var sendNow = In<MdButton>(overlay, DiagnosticsReportOverlay.SendNowClassName);
            Assert.That(sendNow.Text, Is.EqualTo("Enviar agora"));
            Assert.That(sendNow.Variant, Is.EqualTo(MdButtonVariant.Text), "lower emphasis than Enviar");

            Click(sendNow);

            Assert.That(diag.SendNowCalls, Is.EqualTo(1));
            Assert.That(overlay.Sheet, Is.Not.Null);
        }

        [Test]
        public void Compartilhar_IsBusyWhileTheArchiveIsBuilt_AndIgnoresASecondTap()
        {
            var overlay = OpenedOverlay();
            var share = In<MdButton>(overlay, DiagnosticsReportOverlay.ShareClassName);
            Assert.That(share.Text, Is.EqualTo("Compartilhar arquivo"));

            Click(share);

            Assert.That(diag.ShareCalls, Is.EqualTo(1));
            Assert.That(share.enabledSelf, Is.False);
            Assert.That(share.Text, Is.EqualTo("Preparando arquivo…"));

            Click(share);
            Assert.That(diag.ShareCalls, Is.EqualTo(1));
        }

        [Test]
        public void Compartilhar_Failure_RestoresTheButton_AndShowsTheSnackbarText()
        {
            var overlay = OpenedOverlay();
            var share = In<MdButton>(overlay, DiagnosticsReportOverlay.ShareClassName);
            Click(share);

            diag.CompleteShare(false, "IOException: no space left");

            Assert.That(share.enabledSelf, Is.True);
            Assert.That(share.Text, Is.EqualTo("Compartilhar arquivo"));
            Assert.That(overlay.LastMessage, Is.EqualTo("Não foi possível compartilhar o arquivo."));
            Assert.That(overlay.Sheet, Is.Not.Null, "the sheet stays: the tester can try again");
        }

        [Test]
        public void Compartilhar_Success_RestoresTheButton_AndShowsNothing()
        {
            var overlay = OpenedOverlay();
            var share = In<MdButton>(overlay, DiagnosticsReportOverlay.ShareClassName);
            Click(share);

            diag.CompleteShare(true, "content://fake/1");

            Assert.That(share.enabledSelf, Is.True);
            Assert.That(share.Text, Is.EqualTo("Compartilhar arquivo"));
            Assert.That(overlay.LastMessage, Is.Null, "the system share sheet is the feedback");
        }

        [Test]
        public void Compartilhar_AnsweringAfterTheSheetClosed_DoesNotThrow()
        {
            var overlay = OpenedOverlay();
            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.ShareClassName));
            Click(In<MdButton>(overlay, DiagnosticsReportOverlay.CancelClassName));

            Assert.DoesNotThrow(() => diag.CompleteShare(false));
            Assert.That(overlay.LastMessage, Is.EqualTo(DiagnosticsFormatter.ShareFailedMessage));
        }

        // ---- Sheet geometry ----------------------------------------------------

        [Test]
        public void TheSheet_StopsUnderTheStatusBar_AndPadsAboveTheHomeIndicator()
        {
            var overlay = NewOverlay();
            overlay.SetEdgeInsets(47f, 0f, 0f, 34f);

            Click(overlay.Button);
            diag.CompleteCapture(null);

            Assert.That(overlay.Sheet.style.marginTop.value.value, Is.EqualTo(47f + 24f));
            Assert.That(overlay.Sheet.Q(className: "mv-diag-sheet__footer").style.paddingBottom.value.value,
                Is.EqualTo(34f));

            // …and follows a later inset change (rotation, a preset switch).
            overlay.SetEdgeInsets(24f, 0f, 0f, 0f);
            Assert.That(overlay.Sheet.style.marginTop.value.value, Is.EqualTo(24f + 24f));
            Assert.That(overlay.Sheet.Q(className: "mv-diag-sheet__footer").style.paddingBottom.value.value,
                Is.EqualTo(0f));
        }

        [Test]
        public void InsideTheSheet_OnlyControlsArePickable()
        {
            // The sheet's own surface blocks taps (that is MdBottomSheet's job).
            // Inside it, a pickable layout box would sit on top of a field or a
            // button and steal its tap.
            var overlay = OpenedOverlay();

            var strays = overlay.Sheet.Query<VisualElement>(className: null).ToList()
                .Where(e => e.GetClasses().Any(c => c.StartsWith("mv-diag-sheet__", StringComparison.Ordinal)))
                .Where(e => !(e is MdButton) && !(e is MdTextField))
                .Where(e => e.pickingMode == PickingMode.Position)
                .Select(e => $"{e.GetType().Name} [{string.Join(" ", e.GetClasses())}]")
                .ToList();
            Assert.That(strays, Is.Empty);
        }
    }
}
