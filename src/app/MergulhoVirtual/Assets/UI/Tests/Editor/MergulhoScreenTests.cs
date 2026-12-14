using System;
using System.Collections.Generic;
using System.Linq;
using MergulhoVirtual.DesignSystem;
using MergulhoVirtual.UI.Navigation;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// MergulhoScreen is a HUD over a live camera, and the two things that make it
    /// one are structural, not visual: nothing but its real surfaces may be
    /// pickable (or taps never reach the animals behind it), and nothing may paint
    /// a page background. Both are one careless line away from breaking and
    /// neither shows up in a screenshot, so they are pinned here.
    ///
    /// <para>The rest is the card's own behaviour — opened by a tap, closed by the
    /// ⨯, with the rows nobody has authored simply absent. As in
    /// <see cref="ReportScreenTests"/>, taps are expressed as ViewModel calls:
    /// EditMode has no panel, so a <c>Clickable</c> cannot be driven with a
    /// synthetic pointer event.</para>
    ///
    /// <para>The view-mode chip ("Andar livre") has its own section at the end.
    /// Its tap goes through <c>MergulhoScreen.TapViewModeChipForTests</c>, the
    /// real handler, for the same no-panel reason.</para>
    /// </summary>
    public class MergulhoScreenTests
    {
        static readonly DateTime Now = new DateTime(2026, 9, 15, 17, 30, 0, DateTimeKind.Utc);

        // ---- Fakes (mirrors of the other suites' — each set stays free to serve
        // its own purpose, the same reason the shot fixtures are mirrored) -------

        sealed class FakeCatalog : IBeachCatalog
        {
            public IReadOnlyList<BeachInfo> Beaches { get; set; } = new List<BeachInfo>
            {
                new BeachInfo { Name = "Sueste Beach", DisplayName = "Baía do Sueste" },
                new BeachInfo { Name = "Praia do Sancho" },
            };
        }

        sealed class FakeContent : IBeachContent
        {
            public BeachContent ForBeach(string beachName) => BeachContent.EmptyFor(beachName);

            public bool TryGetContent(string beachName, out BeachContent content)
            {
                content = BeachContent.EmptyFor(beachName);
                return false;
            }
        }

        sealed class FakeSpecies : ISpeciesCatalog
        {
            public List<SpeciesInfo> Items = new List<SpeciesInfo>
            {
                new SpeciesInfo { Key = "tiger_shark", DisplayName = "Tubarão-tigre", Binomial = "Galeocerdo cuvier" },
            };

            public IReadOnlyList<SpeciesInfo> Species => Items;

            public SpeciesInfo Find(string key)
            {
                foreach (var item in Items) if (item.Key == key) return item;
                return null;
            }
        }

        sealed class FakeTides : ITideService
        {
            public TideData Current { get; set; }
#pragma warning disable 67
            public event Action<TideData> Changed;
#pragma warning restore 67
        }

        sealed class FakeConditions : IConditionsService
        {
            public ConditionsData Current { get; set; }
            public bool LastFetchFailed { get; set; }
            public bool IsFetching { get; set; }
            public int RefreshCalls;
            public void Refresh() => RefreshCalls++;
#pragma warning disable 67
            public event Action<ConditionsData> Changed;
#pragma warning restore 67
        }

        sealed class FakeOverride : IBeachOverride
        {
            public string LastSet;
            public void SetOverride(string beachName) => LastSet = beachName;
            public void ClearOverride() => LastSet = null;
        }

        sealed class FakeActiveBeach : IActiveBeach
        {
            public string ActiveBeachKey { get; private set; }
#pragma warning disable 67
            public event Action<string> ActiveBeachChanged;
#pragma warning restore 67
            public FakeActiveBeach(string initial) => ActiveBeachKey = initial;
        }

        sealed class FakeArSelection : IArSelection
        {
            public bool Listening;
            public event Action<string> SpeciesSelected;
            public void SetListening(bool listening) => Listening = listening;
            public void Tap(string key) => SpeciesSelected?.Invoke(key);
        }

        /// <summary>
        /// The AR side of the view-mode toggle. Like the real controller it raises
        /// <see cref="Changed"/> only for a real change, whoever asked.
        /// </summary>
        sealed class FakeArViewMode : IArViewMode
        {
            public bool FreeWalk { get; private set; }
            public int SetCalls;
            public event Action Changed;

            public FakeArViewMode(bool initial = false) => FreeWalk = initial;

            public void SetFreeWalk(bool value)
            {
                SetCalls++;
                if (FreeWalk == value) return;
                FreeWalk = value;
                Changed?.Invoke();
            }
        }

        /// <summary>
        /// The AR side of the "Chamar tubarões" chip: counts the calls and
        /// answers whatever <see cref="Answer"/> says.
        /// </summary>
        sealed class FakeArAnimalCall : IArAnimalCall
        {
            public bool Answer = true;
            public int Calls;

            public bool CallAnimals()
            {
                Calls++;
                return Answer;
            }
        }

        FakeSpecies species;
        FakeArSelection ar;
        FakeArViewMode viewMode;
        FakeArAnimalCall animalCall;
        MergulhoViewModel vm;
        PraiasViewModel praias;

        /// <param name="withViewMode">False builds the ViewModel with no
        /// <see cref="IArViewMode"/> at all — a scene without the controller.</param>
        /// <param name="withCall">False builds it with no
        /// <see cref="IArAnimalCall"/> — a scene without the spawner.</param>
        MergulhoScreen NewScreen(string activeBeach = "Sueste Beach",
            bool withViewMode = true, bool freeWalk = false, bool withCall = true)
        {
            species = new FakeSpecies();
            ar = new FakeArSelection();
            viewMode = withViewMode ? new FakeArViewMode(freeWalk) : null;
            animalCall = withCall ? new FakeArAnimalCall() : null;
            vm = new MergulhoViewModel(species, ar, viewMode, animalCall);

            var catalog = new FakeCatalog();
            var detail = new BeachDetailViewModel(catalog, new FakeContent(), species, new FakeTides(),
                utcNow: () => Now, toLocalTime: d => d);
            var beaches = new BeachesViewModel(catalog, new FakeConditions(), new FakeTides(), new FakeOverride(),
                utcNow: () => Now, toLocalTime: d => d);
            praias = new PraiasViewModel(detail, beaches, new FakeActiveBeach(activeBeach));

            return new MergulhoScreen(vm, praias);
        }

        static VisualElement Card(MergulhoScreen screen) => screen.Q(className: "mv-mergulho__card");

        static MdChip ViewModeChip(MergulhoScreen screen) =>
            screen.Q<MdChip>(className: MergulhoScreen.ViewModeChipClassName);

        static MdChip CallChip(MergulhoScreen screen) =>
            screen.Q<MdChip>(className: MergulhoScreen.CallChipClassName);

        // ---- The HUD contract ------------------------------------------------

        [Test]
        public void Key_IsTheMergulhoRoute()
        {
            Assert.That(NewScreen().Key, Is.EqualTo(AppRoutes.Mergulho));
        }

        /// <summary>
        /// The whole reason this screen can sit on top of the AR scene. Anything
        /// pickable outside the real surfaces swallows a tap meant for an animal —
        /// invisibly, because the element is transparent.
        ///
        /// <para>The surfaces are the card, the hero's back button and beach pill,
        /// and the two chips under them. The last assertion walks the WHOLE tree, so a
        /// pickable element added anywhere else fails here without this test
        /// having to know its name.</para>
        /// </summary>
        [Test]
        public void OnlyTheCardAndTheHeroControls_ArePickable()
        {
            var screen = NewScreen();

            Assert.That(screen.pickingMode, Is.EqualTo(PickingMode.Ignore));
            Assert.That(screen.Q(className: "mv-mergulho__hero").pickingMode, Is.EqualTo(PickingMode.Ignore),
                "the hero is a strip of mostly empty space over the camera");
            Assert.That(screen.Q(className: "mv-mergulho__dock").pickingMode, Is.EqualTo(PickingMode.Ignore),
                "the dock is the whole middle of the screen");
            Assert.That(screen.Q(className: MergulhoScreen.ViewModeRowClassName).pickingMode,
                Is.EqualTo(PickingMode.Ignore),
                "the chips' row spans the screen width; only the chips in it may take a tap");

            // The card itself must NOT be ignored: a tap that lands on it must not
            // also reach the animal behind it.
            Assert.That(Card(screen).pickingMode, Is.EqualTo(PickingMode.Position));
            Assert.That(ViewModeChip(screen).pickingMode, Is.EqualTo(PickingMode.Position));
            Assert.That(CallChip(screen).pickingMode, Is.EqualTo(PickingMode.Position));

            var surfaces = new[]
            {
                Card(screen),
                screen.Q(className: MvHeroHeader.BackClassName),
                screen.Q(className: MvHeroHeader.SelectorClassName),
                CallChip(screen),
                ViewModeChip(screen),
            };
            Assert.That(surfaces, Has.None.Null);

            var strays = screen.Query<VisualElement>().ToList()
                .Where(e => e.pickingMode == PickingMode.Position)
                .Where(e => !surfaces.Any(surface => surface == e || surface.Contains(e)))
                .Select(e => $"{e.GetType().Name} '{e.name}' [{string.Join(" ", e.GetClasses())}]")
                .ToList();
            Assert.That(strays, Is.Empty,
                "pickable elements outside the card, the hero controls and the two chips");
        }

        /// <summary>
        /// Every other screen wraps its content in an opaque page surface (the
        /// `__content` container that takes the safe-area padding and paints the
        /// background). This one must not have one at all, or the camera feed is
        /// covered by a flat colour — so its children are exactly the control strip
        /// and the dock, with nothing in between.
        /// </summary>
        [Test]
        public void ThereIsNoOpaquePageContainer()
        {
            var screen = NewScreen();
            var children = screen.Children().ToList();

            Assert.That(children.Count, Is.EqualTo(2));
            Assert.That(children[0].ClassListContains("mv-mergulho__hero"), Is.True);
            Assert.That(children[1].ClassListContains("mv-mergulho__dock"), Is.True);
        }

        [Test]
        public void TheHeroShowsTheActiveBeach_AndOffersTheSelector()
        {
            var screen = NewScreen();
            var hero = screen.Q<MvHeroHeader>();

            Assert.That(hero, Is.Not.Null);
            Assert.That(hero.ShowSelector, Is.True);
            Assert.That(hero.ShowBackButton, Is.True, "Tela 8 draws a back arrow even on a tab root");
            Assert.That(hero.SelectorText, Is.EqualTo("Baía do Sueste"),
                "the pill shows the displayName, never the machine key");
        }

        [Test]
        public void TheHeroFallsBackToTheSelectorCallToAction_WhenNoBeachIsResolved()
        {
            var screen = NewScreen(activeBeach: null);
            Assert.That(screen.Q<MvHeroHeader>().SelectorText, Is.EqualTo(PraiasViewModel.ChooseBeachLabel));
        }

        // ---- The species card ------------------------------------------------

        [Test]
        public void TheCardIsHidden_UntilSomethingIsTapped()
        {
            var screen = NewScreen();
            Assert.That(Card(screen).style.display.value, Is.EqualTo(DisplayStyle.None));
        }

        [Test]
        public void ATap_ShowsTheNameAndBinomial()
        {
            var screen = NewScreen();
            screen.OnEnter();

            ar.Tap("tiger_shark");

            Assert.That(Card(screen).style.display.value, Is.EqualTo(DisplayStyle.Flex));
            Assert.That(screen.Q<Label>(className: "mv-mergulho__title").text, Is.EqualTo("Tubarão-tigre"));
            var binomial = screen.Q<Label>(className: "mv-mergulho__binomial");
            Assert.That(binomial.text, Is.EqualTo("Galeocerdo cuvier"));
            Assert.That(binomial.style.display.value, Is.EqualTo(DisplayStyle.Flex));
        }

        [Test]
        public void TheRuleAndTheSpecTable_AreAbsentWhenNothingIsAuthored()
        {
            var screen = NewScreen();
            screen.OnEnter();

            ar.Tap("tiger_shark");

            // The state of every species today: name + binomial, nothing else — and
            // NOT a divider hanging over an empty block.
            Assert.That(screen.Q(className: "mv-mergulho__rule").style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(screen.Q(className: "mv-mergulho__specs").style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(screen.Query(className: "mv-mergulho__spec").ToList(), Is.Empty);
        }

        [Test]
        public void AuthoredSpecs_RenderOneRowEach_LabelAndValue()
        {
            var screen = NewScreen();
            species.Items[0].ApproximateSize = "3 a 4 metros";
            species.Items[0].Behaviour = "Solitário e noturno";
            screen.OnEnter();

            ar.Tap("tiger_shark");

            var rows = screen.Query(className: "mv-mergulho__spec").ToList();
            Assert.That(rows.Count, Is.EqualTo(2));
            Assert.That(screen.Q(className: "mv-mergulho__rule").style.display.value, Is.EqualTo(DisplayStyle.Flex));

            var labels = screen.Query<Label>(className: "mv-mergulho__spec-label").ToList().Select(l => l.text).ToList();
            var values = screen.Query<Label>(className: "mv-mergulho__spec-value").ToList().Select(l => l.text).ToList();
            Assert.That(labels, Is.EqualTo(new[] { SpeciesCardFormatter.SizeLabel, SpeciesCardFormatter.BehaviourLabel }));
            Assert.That(values, Is.EqualTo(new[] { "3 a 4 metros", "Solitário e noturno" }));

            // USS has no `gap`, so every row but the first carries the 10dp margin.
            Assert.That(rows[0].ClassListContains("mv-mergulho__spec--gutter"), Is.False);
            Assert.That(rows[1].ClassListContains("mv-mergulho__spec--gutter"), Is.True);
        }

        [Test]
        public void TheCloseButton_DismissesTheCard()
        {
            var screen = NewScreen();
            screen.OnEnter();
            ar.Tap("tiger_shark");

            // The handler is vm.CloseCard; EditMode cannot synthesise the tap.
            vm.CloseCard();

            Assert.That(Card(screen).style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(screen.Q<MdIconButton>(className: "mv-mergulho__close"), Is.Not.Null,
                "the card's only dismiss affordance must exist — a miss does not close it");
        }

        // ---- Route lifecycle -------------------------------------------------

        [Test]
        public void EnteringAndLeaving_TogglesTheArHitSource()
        {
            var screen = NewScreen();

            screen.OnEnter();
            Assert.That(ar.Listening, Is.True);

            screen.OnExit();
            Assert.That(ar.Listening, Is.False, "the raycaster must not fire from the other three tabs");
        }

        [Test]
        public void LeavingTheRoute_ClosesTheCard()
        {
            var screen = NewScreen();
            screen.OnEnter();
            ar.Tap("tiger_shark");

            screen.OnExit();

            Assert.That(Card(screen).style.display.value, Is.EqualTo(DisplayStyle.None));
        }

        /// <summary>
        /// The back arrow exists and is visible. What it DOES is the host's call
        /// (pop, else leave AR for Início) — the screen only raises
        /// <see cref="MergulhoScreen.BackRequested"/>, and driving the click needs
        /// a panel, so this is the presence half.
        /// </summary>
        [Test]
        public void TheBackButtonExists_AndIsVisible()
        {
            var screen = NewScreen();
            var back = screen.Q<MdIconButton>(className: MvHeroHeader.BackClassName);

            Assert.That(back, Is.Not.Null);
            Assert.That(back.style.display.value, Is.EqualTo(DisplayStyle.Flex));
        }

        // ---- Insets ----------------------------------------------------------

        /// <summary>
        /// The top inset goes to the hero's controls plane, NOT to a content
        /// container — there is no page surface to pad here, and the camera is
        /// meant to run under the status bar.
        /// </summary>
        [Test]
        public void TheTopInset_PadsTheControlsOnly()
        {
            var screen = NewScreen();
            screen.SetEdgeInsets(47f, 0f, 0f, 34f);

            Assert.That(screen.Q<MvHeroHeader>().TopInset, Is.EqualTo(47f));
            Assert.That(screen.style.paddingTop.keyword, Is.EqualTo(StyleKeyword.Null));
            Assert.That(screen.style.paddingBottom.value.value, Is.EqualTo(34f));
        }

        // ---- The view-mode chip ("Andar livre") ------------------------------

        [Test]
        public void TheViewModeChip_IsLabelledByTheFormatter_AndStartsUnselected()
        {
            var screen = NewScreen();
            var chip = ViewModeChip(screen);

            Assert.That(chip, Is.Not.Null);
            Assert.That(chip.Text, Is.EqualTo(ArViewModeFormatter.ToggleLabel));
            Assert.That(chip.Selected, Is.False, "the steady mode is the default");
            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.Flex));
        }

        [Test]
        public void TheViewModeChip_ReflectsAModeThatWasAlreadyOn()
        {
            // The choice is persisted, so the app can start in free walk.
            var screen = NewScreen(freeWalk: true);
            Assert.That(ViewModeChip(screen).Selected, Is.True);
        }

        /// <summary>
        /// The chip sits in the hero's controls plane, right after the top row.
        /// That plane is what the status-bar inset pads, so being inside it is
        /// what keeps the chip clear of a notch — and it is the one place this
        /// screen reaches into the component, so a restructured MvHeroHeader has
        /// to fail here rather than misplace the chip silently.
        /// </summary>
        [Test]
        public void TheViewModeChip_LivesInTheHerosControlsPlane_UnderTheTopRow()
        {
            var screen = NewScreen();
            var foreground = screen.Q(className: MvHeroHeader.ForegroundClassName);
            var topRow = screen.Q(className: MvHeroHeader.TopRowClassName);
            var row = screen.Q(className: MergulhoScreen.ViewModeRowClassName);

            Assert.That(row.parent, Is.SameAs(foreground));
            Assert.That(foreground.IndexOf(row), Is.GreaterThan(foreground.IndexOf(topRow)));
            Assert.That(ViewModeChip(screen).parent, Is.SameAs(row));
        }

        [Test]
        public void TappingTheViewModeChip_SwitchesTheArSide_AndSelectsTheChip()
        {
            var screen = NewScreen();
            screen.OnEnter();

            screen.TapViewModeChipForTests();

            Assert.That(viewMode.FreeWalk, Is.True, "the tap must reach the AR side");
            Assert.That(ViewModeChip(screen).Selected, Is.True);

            screen.TapViewModeChipForTests();

            Assert.That(viewMode.FreeWalk, Is.False);
            Assert.That(ViewModeChip(screen).Selected, Is.False);
        }

        /// <summary>
        /// A filter chip flips its own Selected when tapped, before the handler
        /// runs. The handler must then paint the chip from the ViewModel, so the
        /// two end up agreeing whichever one moved first.
        /// </summary>
        [Test]
        public void AfterARealTap_TheChipAgreesWithTheArSide()
        {
            var screen = NewScreen();
            screen.OnEnter();
            var chip = ViewModeChip(screen);

            chip.Selected = true;              // what the chip does to itself on a tap
            screen.TapViewModeChipForTests();  // then its Clicked handler

            Assert.That(viewMode.FreeWalk, Is.True);
            Assert.That(chip.Selected, Is.True);
        }

        [Test]
        public void AModeChangedElsewhere_RepaintsTheChip()
        {
            var screen = NewScreen();
            screen.OnEnter();

            viewMode.SetFreeWalk(true); // not through this screen

            Assert.That(ViewModeChip(screen).Selected, Is.True);
        }

        [Test]
        public void TheViewModeChip_CatchesUpOnEnter_WithAChangeMadeWhileHidden()
        {
            var screen = NewScreen();
            screen.OnEnter();
            screen.OnExit();

            viewMode.SetFreeWalk(true); // the screen is unsubscribed here

            screen.OnEnter();
            Assert.That(ViewModeChip(screen).Selected, Is.True);
        }

        /// <summary>
        /// No <see cref="IArViewMode"/> (a scene without the controller): the
        /// screen still builds and the chip is HIDDEN, not disabled — a control
        /// that cannot change anything is noise over the camera.
        /// </summary>
        [Test]
        public void WithNoViewModeService_TheScreenBuilds_AndTheChipIsHidden()
        {
            MergulhoScreen screen = null;
            Assert.DoesNotThrow(() => screen = NewScreen(withViewMode: false));
            var chip = ViewModeChip(screen);

            Assert.That(chip, Is.Not.Null);
            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.None));

            Assert.DoesNotThrow(() => screen.OnEnter());
            Assert.DoesNotThrow(() => screen.TapViewModeChipForTests());
            Assert.That(chip.Selected, Is.False);
            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.None));
        }

        // ---- The call chip ("Chamar tubarões") -------------------------------

        [Test]
        public void TheCallChip_IsAnAssistChip_LabelledByTheFormatter()
        {
            var screen = NewScreen();
            var chip = CallChip(screen);

            Assert.That(chip, Is.Not.Null);
            Assert.That(chip.Text, Is.EqualTo(ArAnimalCallFormatter.CallLabel));
            Assert.That(chip.Kind, Is.EqualTo(MdChipKind.Assist), "an action, not a toggle");
            Assert.That(chip.Icon, Is.Empty, "no glyph in the subset font reads as 'summon'");
            Assert.That(chip.Selected, Is.False);
            Assert.That(chip.pickingMode, Is.EqualTo(PickingMode.Position));
            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.Flex));
        }

        /// <summary>
        /// Same row as the view-mode chip and BEFORE it, so the row reads
        /// [Chamar tubarões] [Andar livre] from the left. The 8dp between them is
        /// the modifier class, on because both chips are showing.
        /// </summary>
        [Test]
        public void TheCallChip_SharesTheRow_AndComesBeforeTheViewModeChip()
        {
            var screen = NewScreen();
            var row = screen.Q(className: MergulhoScreen.ViewModeRowClassName);
            var call = CallChip(screen);

            Assert.That(call.parent, Is.SameAs(row));
            Assert.That(row.IndexOf(call), Is.LessThan(row.IndexOf(ViewModeChip(screen))));
            Assert.That(call.ClassListContains(MergulhoScreen.CallChipSpacedClassName), Is.True);
        }

        [Test]
        public void TappingTheCallChip_ReachesTheArSide_OncePerTap()
        {
            var screen = NewScreen();
            screen.OnEnter();

            screen.TapCallChipForTests();
            Assert.That(animalCall.Calls, Is.EqualTo(1));

            screen.TapCallChipForTests();
            Assert.That(animalCall.Calls, Is.EqualTo(2), "calling again brings them in front again");
        }

        /// <summary>
        /// The call is an action with no state of its own: whatever the AR side
        /// answers, the chip stays unselected, the view-mode chip is untouched
        /// and an open card stays open.
        /// </summary>
        [Test]
        public void ACall_NeverSelectsTheChip_AndLeavesTheRestOfTheHudAlone()
        {
            var screen = NewScreen();
            screen.OnEnter();
            ar.Tap("tiger_shark");
            Assert.That(vm.HasSelection, Is.True, "precondition: the fake catalog knows the species");

            screen.TapCallChipForTests();
            animalCall.Answer = false; // nothing to bring this time
            screen.TapCallChipForTests();

            Assert.That(CallChip(screen).Selected, Is.False);
            Assert.That(ViewModeChip(screen).Selected, Is.False);
            Assert.That(viewMode.SetCalls, Is.EqualTo(0));
            Assert.That(vm.HasSelection, Is.True);
            Assert.That(Card(screen).style.display.value, Is.EqualTo(DisplayStyle.Flex));
        }

        /// <summary>
        /// No <see cref="IArAnimalCall"/> (a scene without the spawner): the
        /// screen still builds and the chip is HIDDEN, not disabled, exactly like
        /// the view-mode chip without its service.
        /// </summary>
        [Test]
        public void WithNoCallService_TheScreenBuilds_AndTheCallChipIsHidden()
        {
            MergulhoScreen screen = null;
            Assert.DoesNotThrow(() => screen = NewScreen(withCall: false));
            var chip = CallChip(screen);

            Assert.That(chip, Is.Not.Null);
            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(ViewModeChip(screen).style.display.value, Is.EqualTo(DisplayStyle.Flex),
                "the two chips hide independently");

            Assert.DoesNotThrow(() => screen.OnEnter());
            Assert.DoesNotThrow(() => screen.TapCallChipForTests());
            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.None));
        }

        /// <summary>
        /// The 8dp between the chips is a margin on the call chip. Alone in the
        /// row (no view-mode chip) it must not carry it, or it would sit 8dp off
        /// the gutter the beach pill above it is on.
        /// </summary>
        [Test]
        public void ALoneCallChip_CarriesNoSpacingMargin()
        {
            var screen = NewScreen(withViewMode: false);
            var chip = CallChip(screen);

            Assert.That(chip.style.display.value, Is.EqualTo(DisplayStyle.Flex));
            Assert.That(chip.ClassListContains(MergulhoScreen.CallChipSpacedClassName), Is.False);
            Assert.That(ViewModeChip(screen).style.display.value, Is.EqualTo(DisplayStyle.None));
        }
    }
}
