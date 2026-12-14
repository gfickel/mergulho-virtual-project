using System;
using MergulhoVirtual.DesignSystem;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// The tester-build "Reportar problema" affordance: one small button floating
    /// over EVERY screen, and the sheet it opens.
    ///
    /// <para><b>NOT IN THE V2 FIGMA — tester-only tooling outside the design.</b>
    /// It exists only in a build that records field diagnostics
    /// (<see cref="IDiagnostics.IsAvailable"/>; see CLAUDE.md, "Field diagnostics
    /// (tester builds)"). A Play Store build never constructs it, so nothing here
    /// is a design decision the designer has to restyle — but nothing here may
    /// leak into a screen either.</para>
    ///
    /// <para><b>It is not a screen.</b> It does not implement <c>IAppScreen</c>
    /// and has no route: the host parents it into the router as an absolutely
    /// positioned layer above the screens and the navigation bar, so it survives
    /// every navigation. The layer itself is transparent and
    /// <see cref="PickingMode.Ignore"/> — the button is the ONLY thing in it that
    /// takes a tap, which is what keeps the AR scene, every screen and the bar
    /// tappable underneath.</para>
    ///
    /// <para><b>Where the button sits.</b> On the right edge, 36% of the way
    /// down. That band is the one place free on every screen at every supported
    /// size: below the Mergulho control strip (back button, beach pill, "Andar
    /// livre" chip — 208dp), above its species card, clear of the navigation bar,
    /// the Praia detalhe SOS pill (bottom-left) and both safe-area edges. Over a
    /// scrolling page it covers a thumb-sized patch of the right gutter, which
    /// scrolls out from under it.</para>
    ///
    /// <para><b>The sheet opens from the ViewModel's state, never from the tap.</b>
    /// The recorder photographs the screen first and answers a frame or two
    /// later; <see cref="DiagnosticsReportViewModel.IsOpen"/> turns true only
    /// then, so the sheet is never in its own screenshot.</para>
    ///
    /// <para><b>The sheet is tall on purpose.</b> It reaches up to just under the
    /// status bar and puts the two text fields and the Enviar/Cancelar row at its
    /// TOP, with "Diagnóstico" pinned to the bottom. Nothing in this app moves a
    /// field out of the on-screen keyboard's way, so the fields are simply placed
    /// where a keyboard never reaches; a content-height sheet docked at the
    /// bottom would put them exactly under it.</para>
    /// </summary>
    public sealed class DiagnosticsReportOverlay : VisualElement
    {
        public const string UssClassName = "mv-diag-overlay";
        public const string ButtonClassName = "mv-diag-overlay__button";
        public const string SheetClassName = "mv-diag-sheet";
        public const string NoteClassName = "mv-diag-sheet__note";
        public const string NameClassName = "mv-diag-sheet__name";
        public const string NameSummaryClassName = "mv-diag-sheet__name-summary";
        public const string ScreenshotClassName = "mv-diag-sheet__shot-label";
        public const string StatusClassName = "mv-diag-sheet__status";
        public const string SubmitClassName = "mv-diag-sheet__submit";
        public const string CancelClassName = "mv-diag-sheet__cancel";
        public const string SendNowClassName = "mv-diag-sheet__send-now";
        public const string ShareClassName = "mv-diag-sheet__share";

        /// <summary>
        /// <c>Resources</c> name of this view's stylesheet. It is loaded by the
        /// host from Resources rather than listed in
        /// <c>AppUiBuilder.ScreenStylePaths</c>, deliberately: that list is
        /// serialized into MainScene, and a tester-only layer must not need the
        /// scene rewired to appear.
        /// </summary>
        public const string StyleSheetResource = "DiagnosticsReportOverlay";

        /// <summary>The Material Symbols glyph on the button.</summary>
        public const string ButtonIcon = "bug_report";

        /// <summary>Gap left between the status bar and the sheet's top edge, so a
        /// strip of scrim stays visible (and tappable) above it.</summary>
        const float SheetTopGap = 24f;

        readonly DiagnosticsReportViewModel vm;
        readonly MdIconButton button;

        MdBottomSheet sheet;
        MdTextField noteField;
        MdTextField nameField;
        VisualElement nameSummaryRow;
        Label nameSummaryLabel;
        MdIcon screenshotIcon;
        Label screenshotLabel;
        Label statusLabel;
        MdButton shareButton;
        VisualElement footer;

        float insetTop, insetBottom;
        bool subscribed;

        /// <summary>The floating button, or null when the service is unavailable.</summary>
        public MdIconButton Button => button;

        /// <summary>The open sheet, or null while it is closed.</summary>
        public MdBottomSheet Sheet => sheet;

        /// <summary>The last text a snackbar was requested for. Kept so the view's
        /// reaction is observable without a panel (EditMode tests).</summary>
        internal string LastMessage { get; private set; }

        public DiagnosticsReportOverlay(DiagnosticsReportViewModel viewModel)
        {
            vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

            AddToClassList(UssClassName);
            // Inline, like MdRouter's own plumbing: this layer must be out of flex
            // flow and hit-transparent even if its stylesheet never loads — a
            // flow-positioned, pickable full-size element here would push the
            // navigation bar off screen and swallow every tap in the app.
            pickingMode = PickingMode.Ignore;
            style.position = Position.Absolute;
            style.left = 0f;
            style.top = 0f;
            style.right = 0f;
            style.bottom = 0f;

            // No recorder, no affordance: the tree stays empty.
            if (!vm.IsAvailable) return;

            button = new MdIconButton { Icon = ButtonIcon, tooltip = vm.ButtonLabel };
            button.AddToClassList(ButtonClassName);
            button.Clicked += OnButtonClicked;
            Add(button);

            Subscribe();
            RegisterCallback<AttachToPanelEvent>(_ => Subscribe());
            RegisterCallback<DetachFromPanelEvent>(_ => OnDetached());
            Render();
        }

        // ---- Host-facing API ---------------------------------------------------

        /// <summary>
        /// Safe-area insets in panel units, pushed down by the host like a
        /// screen's. Left/right narrow the layer so the button clears a side
        /// cut-out; top and bottom are the sheet's: it stops under the status bar
        /// and pads its last row above the home indicator.
        /// </summary>
        public void SetEdgeInsets(float top, float left, float right, float bottom)
        {
            insetTop = Sanitize(top);
            insetBottom = Sanitize(bottom);
            style.left = Sanitize(left);
            style.right = Sanitize(right);
            ApplySheetInsets();
        }

        /// <summary>
        /// The system back button (Android) was pressed. Returns true when the
        /// press was consumed — the sheet was up and is now closed, its report
        /// cancelled — so the host does nothing else with it.
        /// </summary>
        public bool HandleBackPressed()
        {
            if (!vm.IsOpen) return false;
            vm.Cancel();
            return true;
        }

        // ---- Subscriptions -----------------------------------------------------

        void Subscribe()
        {
            if (subscribed || button == null) return;
            vm.Changed += Render;
            vm.MessageRequested += OnMessageRequested;
            subscribed = true;
        }

        void OnDetached()
        {
            // The shell is being torn down (UIDocument does that on deactivate)
            // and the overlay layer with it. A report left open would keep its
            // screenshot pending behind a sheet nobody can see — cancel it while
            // still subscribed, so the sheet is closed through the normal path.
            if (vm.IsOpen) vm.Cancel();

            if (!subscribed) return;
            vm.Changed -= Render;
            vm.MessageRequested -= OnMessageRequested;
            subscribed = false;
        }

        // ---- Button ------------------------------------------------------------

        void OnButtonClicked() => vm.BeginReport();

        // ---- Rendering ---------------------------------------------------------

        void Render()
        {
            if (button == null) return;

            // Busy = disabled. The capture takes a frame or two; a second tap in
            // that window must not start a second one.
            button.SetEnabled(!vm.IsCapturing);

            if (vm.IsOpen && sheet == null) OpenSheet();
            else if (!vm.IsOpen && sheet != null) CloseSheet();

            if (sheet != null) RenderSheet();
        }

        void RenderSheet()
        {
            string summary = vm.NameSummaryText;
            bool showSummary = summary != null;
            nameSummaryLabel.text = summary ?? "";
            // The summary and the field share one fixed-height slot (see the
            // stylesheet), so swapping them moves nothing below.
            nameSummaryRow.style.display = showSummary ? DisplayStyle.Flex : DisplayStyle.None;
            nameField.style.display = showSummary ? DisplayStyle.None : DisplayStyle.Flex;

            screenshotIcon.Icon = vm.HasScreenshot ? "check_circle" : "info";
            screenshotLabel.text = vm.ScreenshotText;

            statusLabel.text = vm.StatusText;

            shareButton.Text = vm.ShareLabel;
            shareButton.SetEnabled(!vm.IsSharing);
        }

        // ---- Sheet -------------------------------------------------------------

        void OpenSheet()
        {
            // Without a panel (EditMode tests) there is no overlay layer to show
            // on; MdBottomSheet is constructible standalone for exactly that, and
            // everything below is the same either way.
            var opened = panel != null ? MdBottomSheet.Open(this) : new MdBottomSheet();
            opened.AddToClassList(SheetClassName);
            // The handle promises a drag the component does not implement, and
            // this sheet is already as tall as it gets.
            opened.ShowHandle = false;
            opened.Closed += () => OnSheetClosed(opened);
            opened.RegisterCallback<PointerDownEvent>(OnSheetPointerDown);
            sheet = opened;

            BuildSheet(opened);
            ApplySheetInsets();
        }

        /// <summary>
        /// The sheet went away. Either this view closed it (the ViewModel already
        /// says closed, and <see cref="sheet"/> was cleared first) or the user
        /// tapped the scrim, which is a cancel like any other.
        /// </summary>
        void OnSheetClosed(MdBottomSheet closed)
        {
            if (sheet != closed) return;
            ForgetSheet();
            vm.Cancel();
        }

        void CloseSheet()
        {
            var closing = sheet;
            ForgetSheet();
            closing.Close();
        }

        void ForgetSheet()
        {
            sheet = null;
            noteField = null;
            nameField = null;
            nameSummaryRow = null;
            nameSummaryLabel = null;
            screenshotIcon = null;
            screenshotLabel = null;
            statusLabel = null;
            shareButton = null;
            footer = null;
        }

        void ApplySheetInsets()
        {
            if (sheet == null) return;
            // The sheet grows to fill its bottom-docked holder (flex-grow in the
            // stylesheet); the top margin is what stops it under the status bar.
            sheet.style.marginTop = insetTop + SheetTopGap;
            if (footer != null) footer.style.paddingBottom = insetBottom;
        }

        void BuildSheet(MdBottomSheet target)
        {
            var body = new VisualElement { pickingMode = PickingMode.Ignore };
            body.AddToClassList("mv-diag-sheet__body");
            target.Add(body);

            var title = new Label(vm.TitleText) { pickingMode = PickingMode.Ignore };
            title.AddToClassList("md-typescale-title-large");
            title.AddToClassList("mv-diag-sheet__title");
            body.Add(title);

            // ---- What happened (optional, multi-line) ----
            noteField = new MdTextField { Variant = MdTextFieldVariant.Outlined, LabelText = vm.NoteLabel };
            noteField.AddToClassList("mv-diag-sheet__field");
            noteField.AddToClassList(NoteClassName);
            // MdTextField has no multi-line or length API of its own; both are
            // properties of the Unity TextField it wraps.
            var noteInput = noteField.Q<TextField>();
            noteInput.multiline = true;
            noteInput.maxLength = vm.MaxNoteLength;
            noteField.ValueChanged += value => vm.Note = value;
            body.Add(noteField);

            // ---- Who (one slot: the saved name as a line, or the field) ----
            var nameSlot = new VisualElement { pickingMode = PickingMode.Ignore };
            nameSlot.AddToClassList("mv-diag-sheet__name-slot");
            body.Add(nameSlot);

            nameSummaryRow = new VisualElement { pickingMode = PickingMode.Ignore };
            nameSummaryRow.AddToClassList("mv-diag-sheet__name-row");
            nameSlot.Add(nameSummaryRow);

            nameSummaryLabel = new Label { pickingMode = PickingMode.Ignore };
            nameSummaryLabel.AddToClassList("md-typescale-body-large");
            nameSummaryLabel.AddToClassList(NameSummaryClassName);
            nameSummaryRow.Add(nameSummaryLabel);

            var changeName = new MdButton { Variant = MdButtonVariant.Text, Text = vm.ChangeNameLabel };
            changeName.AddToClassList("mv-diag-sheet__name-change");
            changeName.Clicked += OnChangeNameClicked;
            nameSummaryRow.Add(changeName);

            nameField = new MdTextField { Variant = MdTextFieldVariant.Outlined, LabelText = vm.NameLabel };
            nameField.AddToClassList("mv-diag-sheet__field");
            nameField.AddToClassList(NameClassName);
            nameField.Q<TextField>().maxLength = vm.MaxNameLength;
            // Pre-fill before listening: the ViewModel already holds this value.
            nameField.Value = vm.TesterName;
            nameField.ValueChanged += value => vm.TesterName = value;
            nameSlot.Add(nameField);

            // ---- Screenshot line ----
            var shotRow = new VisualElement { pickingMode = PickingMode.Ignore };
            shotRow.AddToClassList("mv-diag-sheet__shot");
            body.Add(shotRow);

            screenshotIcon = new MdIcon();
            screenshotIcon.AddToClassList("mv-diag-sheet__shot-icon");
            shotRow.Add(screenshotIcon);

            screenshotLabel = new Label { pickingMode = PickingMode.Ignore };
            screenshotLabel.AddToClassList("md-typescale-body-medium");
            screenshotLabel.AddToClassList(ScreenshotClassName);
            shotRow.Add(screenshotLabel);

            // ---- Cancelar / Enviar ----
            var actions = new VisualElement { pickingMode = PickingMode.Ignore };
            actions.AddToClassList("mv-diag-sheet__actions");
            body.Add(actions);

            var cancel = new MdButton { Variant = MdButtonVariant.Text, Text = vm.CancelLabel };
            cancel.AddToClassList(CancelClassName);
            cancel.Clicked += vm.Cancel;
            actions.Add(cancel);

            var submit = new MdButton { Variant = MdButtonVariant.Filled, Text = vm.SubmitLabel };
            submit.AddToClassList(SubmitClassName);
            submit.Clicked += vm.Submit;
            actions.Add(submit);

            // Everything above stays at the top of the sheet; the diagnostics
            // block below is pinned to its bottom.
            var spacer = new VisualElement { pickingMode = PickingMode.Ignore };
            spacer.AddToClassList("mv-diag-sheet__spacer");
            body.Add(spacer);

            // ---- Diagnóstico (lower emphasis) ----
            footer = new VisualElement { pickingMode = PickingMode.Ignore };
            footer.AddToClassList("mv-diag-sheet__footer");
            body.Add(footer);

            var section = new Label(vm.SectionTitle) { pickingMode = PickingMode.Ignore };
            section.AddToClassList("md-typescale-label-medium");
            section.AddToClassList("mv-diag-sheet__section");
            footer.Add(section);

            statusLabel = new Label { pickingMode = PickingMode.Ignore };
            statusLabel.AddToClassList("md-typescale-body-small");
            statusLabel.AddToClassList(StatusClassName);
            footer.Add(statusLabel);

            var tools = new VisualElement { pickingMode = PickingMode.Ignore };
            tools.AddToClassList("mv-diag-sheet__tools");
            footer.Add(tools);

            var sendNow = new MdButton { Variant = MdButtonVariant.Text, Text = vm.SendNowLabel };
            sendNow.AddToClassList(SendNowClassName);
            sendNow.Clicked += vm.SendNow;
            tools.Add(sendNow);

            shareButton = new MdButton { Variant = MdButtonVariant.Text, Text = vm.ShareLabel };
            shareButton.AddToClassList(ShareClassName);
            shareButton.Clicked += vm.Share;
            tools.Add(shareButton);
        }

        /// <summary>
        /// A tap on the sheet outside a text field takes focus off the field, which
        /// is what puts the on-screen keyboard away. Done here explicitly because
        /// nothing else in the sheet's blank areas is focusable, so without it the
        /// only ways to dismiss the keyboard would be the keyboard's own controls
        /// — and the system Back button, which Unity may treat as cancelling the edit.
        /// </summary>
        void OnSheetPointerDown(PointerDownEvent evt)
        {
            if (panel == null) return;
            if (!(panel.focusController?.focusedElement is VisualElement focused)) return;
            if (!IsInsideTextField(focused)) return;                  // nothing being typed
            if (IsInsideTextField(evt.target as VisualElement)) return; // a tap INTO a field
            focused.Blur();
        }

        static bool IsInsideTextField(VisualElement element)
        {
            for (var e = element; e != null; e = e.hierarchy.parent)
            {
                if (e is MdTextField) return true;
            }
            return false;
        }

        void OnChangeNameClicked()
        {
            vm.EditName();
            // Straight into typing: "Alterar" means the keyboard, not a second tap.
            if (panel != null && nameField != null) nameField.Q<TextField>()?.Focus();
        }

        // ---- Snackbar ----------------------------------------------------------

        void OnMessageRequested(string message)
        {
            LastMessage = message;
            if (panel == null || string.IsNullOrEmpty(message)) return;

            var snackbar = MdSnackbar.Show(this, message);

            // MdSnackbar docks at the bottom of the whole panel. Raise it clear of
            // what is down there: the "Diagnóstico" block while the sheet is up
            // (so a share failure does not land on the button that caused it),
            // the navigation bar otherwise.
            VisualElement clear = sheet != null ? footer : panel.visualTree.Q<MdNavigationBar>();
            if (clear == null || clear.resolvedStyle.display == DisplayStyle.None) return;
            float lift = panel.visualTree.worldBound.yMax - clear.worldBound.yMin;
            if (!float.IsNaN(lift) && lift > 0f) snackbar.style.bottom = lift;
        }

        static float Sanitize(float inset) => float.IsNaN(inset) || inset < 0f ? 0f : inset;
    }
}
