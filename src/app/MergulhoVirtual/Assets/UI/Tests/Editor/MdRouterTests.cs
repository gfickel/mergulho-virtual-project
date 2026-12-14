using System;
using System.Collections.Generic;
using MergulhoVirtual.UI.Navigation;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// MdRouter is plain C# over UIElements — no MonoBehaviour, no scene — so the
    /// whole navigation contract (register / navigate / push / back, OnEnter ↔
    /// OnExit ordering, which tab the bar highlights, inset forwarding) is
    /// exercised in EditMode.
    /// </summary>
    public class MdRouterTests
    {
        sealed class FakeScreen : IAppScreen
        {
            readonly List<string> log;

            public string Key { get; }
            public VisualElement Root { get; }
            public int EnterCount, ExitCount;
            public float Top, Left, Right, Bottom;
            public int InsetCalls;

            public FakeScreen(string key, List<string> log = null)
            {
                Key = key;
                this.log = log;
                Root = new VisualElement { name = key };
            }

            public void OnEnter() { EnterCount++; log?.Add("enter:" + Key); }
            public void OnExit() { ExitCount++; log?.Add("exit:" + Key); }

            public void SetEdgeInsets(float top, float left, float right, float bottom)
            {
                Top = top; Left = left; Right = right; Bottom = bottom;
                InsetCalls++;
            }
        }

        /// <summary>
        /// A screen shaped like the real ones where scrolling is concerned: it owns a
        /// page-level <see cref="ScrollView"/> under its root and <b>resets it to the
        /// top in <c>OnEnter</c></b>, exactly as every shipped screen does. That reset
        /// is the point — a restore that ran before it would be wiped, so these tests
        /// only pass if the router re-applies the offset AFTER the screen has entered.
        /// </summary>
        sealed class ScrollingScreen : IAppScreen
        {
            public string Key { get; }
            public VisualElement Root { get; }
            public readonly ScrollView Scroll;
            public int EnterCount;

            public ScrollingScreen(string key)
            {
                Key = key;
                Root = new VisualElement { name = key };
                // Not the first child, and with a second scroll view nested inside it:
                // the router must find the page-level one, as on Praia detalhe (whose
                // page scroll contains a horizontal chip scroller and a carousel).
                Root.Add(new VisualElement { name = "header" });
                Scroll = new ScrollView { name = "page" };
                Scroll.Add(new ScrollView(ScrollViewMode.Horizontal) { name = "nested" });
                Root.Add(Scroll);
            }

            public float OffsetY
            {
                get => Scroll.scrollOffset.y;
                set => Scroll.scrollOffset = new Vector2(0f, value);
            }

            public void OnEnter()
            {
                EnterCount++;
                Scroll.scrollOffset = Vector2.zero;
            }

            public void OnExit() { }
            public void SetEdgeInsets(float top, float left, float right, float bottom) { }
        }

        MdRouter router;
        List<string> log;
        FakeScreen home, mergulho, praias, detalhe;
        List<string> routeEvents;

        [SetUp]
        public void SetUp()
        {
            log = new List<string>();
            routeEvents = new List<string>();
            router = new MdRouter();
            router.SetTabs(AppTabs.Default);
            router.RouteChanged += r => routeEvents.Add(r);

            home = new FakeScreen(AppRoutes.Home, log);
            mergulho = new FakeScreen(AppRoutes.Mergulho, log);
            praias = new FakeScreen(AppRoutes.Praias, log);
            detalhe = new FakeScreen(AppRoutes.PraiaDetalhe, log);
        }

        void RegisterAll()
        {
            router.Register(home);
            router.Register(mergulho);
            router.Register(praias);
            router.Register(detalhe);
        }

        static DisplayStyle Display(FakeScreen s) => s.Root.style.display.value;

        // ---- Registration ---------------------------------------------------

        [Test]
        public void Register_ParentsTheScreenHiddenAndDoesNotEnterIt()
        {
            router.Register(home);

            Assert.IsTrue(router.IsRegistered(AppRoutes.Home));
            Assert.AreSame(router.ScreenContainer, home.Root.parent);
            Assert.AreEqual(DisplayStyle.None, Display(home));
            Assert.AreEqual(0, home.EnterCount);
            Assert.IsNull(router.Current);
        }

        [Test]
        public void Register_RejectsDuplicateRouteKeys()
        {
            router.Register(home);
            Assert.Throws<ArgumentException>(() => router.Register(new FakeScreen(AppRoutes.Home)));
        }

        [Test]
        public void Register_RejectsNullAndEmptyKeys()
        {
            Assert.Throws<ArgumentNullException>(() => router.Register(null));
            Assert.Throws<ArgumentException>(() => router.Register(new FakeScreen("")));
        }

        // ---- Navigate -------------------------------------------------------

        [Test]
        public void Navigate_ShowsExactlyOneScreenAndRaisesRouteChanged()
        {
            RegisterAll();

            Assert.IsTrue(router.Navigate(AppRoutes.Praias));

            Assert.AreEqual(AppRoutes.Praias, router.Current);
            Assert.AreEqual(DisplayStyle.Flex, Display(praias));
            Assert.AreEqual(DisplayStyle.None, Display(home));
            Assert.AreEqual(DisplayStyle.None, Display(mergulho));
            CollectionAssert.AreEqual(new[] { AppRoutes.Praias }, routeEvents);
        }

        [Test]
        public void Navigate_CallsOnExitBeforeOnEnter()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Home);
            log.Clear();

            router.Navigate(AppRoutes.Praias);

            CollectionAssert.AreEqual(new[] { "exit:" + AppRoutes.Home, "enter:" + AppRoutes.Praias }, log);
        }

        [Test]
        public void Navigate_ToUnregisteredRoute_IsIgnored()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Home);
            log.Clear();
            routeEvents.Clear();

            Assert.IsFalse(router.Navigate(AppRoutes.Sos));

            Assert.AreEqual(AppRoutes.Home, router.Current);
            CollectionAssert.IsEmpty(log);
            CollectionAssert.IsEmpty(routeEvents);
        }

        [Test]
        public void Navigate_ToCurrentRoute_DoesNotReEnter()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Home);
            log.Clear();
            routeEvents.Clear();

            Assert.IsTrue(router.Navigate(AppRoutes.Home));

            Assert.AreEqual(1, home.EnterCount);
            CollectionAssert.IsEmpty(log);
            CollectionAssert.IsEmpty(routeEvents);
        }

        [Test]
        public void Navigate_SelectsTheMatchingBottomBarDestination()
        {
            RegisterAll();

            router.Navigate(AppRoutes.Home);
            Assert.AreEqual(0, router.NavigationBar.SelectedIndex);

            router.Navigate(AppRoutes.Praias);
            Assert.AreEqual(2, router.NavigationBar.SelectedIndex);
            Assert.AreEqual(AppRoutes.Praias, router.CurrentTab);
        }

        // ---- Push / Back ----------------------------------------------------

        [Test]
        public void Push_KeepsTheOriginatingTabSelected()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);

            Assert.IsTrue(router.Push(AppRoutes.PraiaDetalhe));

            Assert.AreEqual(AppRoutes.PraiaDetalhe, router.Current);
            Assert.AreEqual(AppRoutes.Praias, router.CurrentTab);
            // Praias is index 2 — the sub-screen must NOT move or clear the pill.
            Assert.AreEqual(2, router.NavigationBar.SelectedIndex);
            Assert.AreEqual(1, router.StackDepth);
            Assert.IsTrue(router.CanGoBack);
        }

        [Test]
        public void Push_CallsOnExitBeforeOnEnterAndShowsOnlyTheSubScreen()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            log.Clear();

            router.Push(AppRoutes.PraiaDetalhe);

            CollectionAssert.AreEqual(
                new[] { "exit:" + AppRoutes.Praias, "enter:" + AppRoutes.PraiaDetalhe }, log);
            Assert.AreEqual(DisplayStyle.Flex, Display(detalhe));
            Assert.AreEqual(DisplayStyle.None, Display(praias));
        }

        [Test]
        public void Back_ReturnsToTheOriginAndEmptiesTheStack()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);
            log.Clear();

            Assert.IsTrue(router.Back());

            CollectionAssert.AreEqual(
                new[] { "exit:" + AppRoutes.PraiaDetalhe, "enter:" + AppRoutes.Praias }, log);
            Assert.AreEqual(AppRoutes.Praias, router.Current);
            Assert.AreEqual(0, router.StackDepth);
            Assert.IsFalse(router.CanGoBack);
            Assert.AreEqual(2, router.NavigationBar.SelectedIndex);
        }

        [Test]
        public void Back_OnAnEmptyStack_IsANoOp()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            log.Clear();
            routeEvents.Clear();

            Assert.IsFalse(router.Back());

            Assert.AreEqual(AppRoutes.Praias, router.Current);
            CollectionAssert.IsEmpty(log);
            CollectionAssert.IsEmpty(routeEvents);
        }

        [Test]
        public void Back_BeforeAnyNavigation_IsANoOp()
        {
            RegisterAll();
            Assert.IsFalse(router.Back());
            Assert.IsNull(router.Current);
        }

        // ---- System Back (Android) -------------------------------------------

        [Test]
        public void SystemBack_OnASubScreen_PopsItLikeTheBackArrow()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);

            Assert.AreEqual(SystemBackResult.Handled, router.HandleSystemBack());

            Assert.AreEqual(AppRoutes.Praias, router.Current);
            Assert.AreEqual(0, router.StackDepth);
            Assert.AreEqual(2, router.NavigationBar.SelectedIndex, "still on the Praias tab");
        }

        [Test]
        public void SystemBack_OnAnotherTabsRoot_GoesToTheStartDestination()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            log.Clear();

            Assert.AreEqual(SystemBackResult.Handled, router.HandleSystemBack());

            Assert.AreEqual(AppRoutes.Home, router.Current);
            Assert.AreEqual(AppRoutes.Home, router.CurrentTab);
            Assert.AreEqual(0, router.NavigationBar.SelectedIndex, "the bar follows");
            CollectionAssert.AreEqual(
                new[] { "exit:" + AppRoutes.Praias, "enter:" + AppRoutes.Home }, log);
        }

        [Test]
        public void SystemBack_OnTheStartDestination_AsksToLeaveAndChangesNothing()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Home);
            log.Clear();
            routeEvents.Clear();

            Assert.AreEqual(SystemBackResult.LeaveApp, router.HandleSystemBack());

            Assert.AreEqual(AppRoutes.Home, router.Current);
            CollectionAssert.IsEmpty(log);
            CollectionAssert.IsEmpty(routeEvents);
        }

        /// <summary>
        /// The whole walk out of the app from two levels deep on a non-start tab:
        /// pop, pop, home, out — never a tour of the tabs visited on the way in.
        /// </summary>
        [Test]
        public void SystemBack_WalksOut_PopThenHomeThenLeave()
        {
            RegisterAll();
            var especie = new FakeScreen(AppRoutes.Especie, log);
            router.Register(especie);
            router.Navigate(AppRoutes.Mergulho);
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);
            router.Push(AppRoutes.Especie);

            Assert.AreEqual(SystemBackResult.Handled, router.HandleSystemBack());
            Assert.AreEqual(AppRoutes.PraiaDetalhe, router.Current);
            Assert.AreEqual(SystemBackResult.Handled, router.HandleSystemBack());
            Assert.AreEqual(AppRoutes.Praias, router.Current);
            Assert.AreEqual(SystemBackResult.Handled, router.HandleSystemBack());
            Assert.AreEqual(AppRoutes.Home, router.Current, "not Mergulho: tab taps leave no history");
            Assert.AreEqual(SystemBackResult.LeaveApp, router.HandleSystemBack());
            Assert.AreEqual(AppRoutes.Home, router.Current);
        }

        /// <summary>A sub-screen reached with no stack under it (Navigate, not Push)
        /// still has somewhere to go: the start destination.</summary>
        [Test]
        public void SystemBack_OnASubScreenWithAnEmptyStack_GoesToTheStartDestination()
        {
            RegisterAll();
            router.Navigate(AppRoutes.PraiaDetalhe);

            Assert.AreEqual(SystemBackResult.Handled, router.HandleSystemBack());
            Assert.AreEqual(AppRoutes.Home, router.Current);
        }

        [Test]
        public void SystemBack_WithNoStartScreenRegistered_AsksToLeave()
        {
            router.Register(praias);
            router.Navigate(AppRoutes.Praias);

            Assert.AreEqual(SystemBackResult.LeaveApp, router.HandleSystemBack());
            Assert.AreEqual(AppRoutes.Praias, router.Current);
        }

        [Test]
        public void SystemBack_BeforeAnyNavigation_AsksToLeave()
        {
            Assert.AreEqual(SystemBackResult.LeaveApp, router.HandleSystemBack());
            Assert.IsNull(router.Current);
        }

        [Test]
        public void Navigate_ClearsAPendingBackStack()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);

            router.Navigate(AppRoutes.Home);

            Assert.AreEqual(0, router.StackDepth);
            Assert.IsFalse(router.Back());
            Assert.AreEqual(AppRoutes.Home, router.Current);
        }

        [Test]
        public void Push_OntoTheCurrentScreen_IsIgnored()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);

            Assert.IsFalse(router.Push(AppRoutes.Praias));
            Assert.AreEqual(0, router.StackDepth);
        }

        // ---- Bottom bar taps -------------------------------------------------

        [Test]
        public void TappingADestination_NavigatesToItsRoute()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Home);

            // What MdNavigationBar's Clickable does on tap.
            router.NavigationBar.SelectedIndex = 1;

            Assert.AreEqual(AppRoutes.Mergulho, router.Current);
            Assert.AreEqual(AppRoutes.Mergulho, router.CurrentTab);
        }

        [Test]
        public void TappingADestinationWithNoScreen_SnapsTheBarBack()
        {
            // Home deliberately not registered — the state before HomeScreen lands.
            router.Register(mergulho);
            router.Register(praias);
            router.Navigate(AppRoutes.Praias);

            router.NavigationBar.SelectedIndex = 0; // Início

            Assert.AreEqual(AppRoutes.Praias, router.Current);
            Assert.AreEqual(2, router.NavigationBar.SelectedIndex);
        }

        [Test]
        public void TappingADestinationWhileOnASubScreen_LeavesTheSubScreen()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);

            router.NavigationBar.SelectedIndex = 1;

            Assert.AreEqual(AppRoutes.Mergulho, router.Current);
            Assert.AreEqual(0, router.StackDepth);
        }

        // ---- Edge insets -----------------------------------------------------

        [Test]
        public void EdgeInsets_ReachTheActiveScreenWithTheBarAbsorbingTheBottom()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);

            router.SetEdgeInsets(52f, 4f, 6f, 34f);

            Assert.AreEqual(52f, praias.Top);
            Assert.AreEqual(4f, praias.Left);
            Assert.AreEqual(6f, praias.Right);
            // The bar sits below the screen, so the screen reserves nothing.
            Assert.AreEqual(0f, praias.Bottom);
            Assert.AreEqual(34f, router.NavigationBar.style.paddingBottom.value.value);
        }

        [Test]
        public void EdgeInsets_AreReappliedToEachScreenOnEntry()
        {
            RegisterAll();
            router.SetEdgeInsets(52f, 0f, 0f, 34f);

            router.Navigate(AppRoutes.Home);
            Assert.AreEqual(52f, home.Top);

            router.Navigate(AppRoutes.Praias);
            Assert.AreEqual(52f, praias.Top);
        }

        [Test]
        public void EdgeInsets_GoToTheScreenWhenTheBarIsHidden()
        {
            RegisterAll();
            router.Navigate(AppRoutes.Praias);
            router.SetEdgeInsets(52f, 0f, 0f, 34f);

            router.NavigationBarVisible = false;

            Assert.AreEqual(34f, praias.Bottom);
            Assert.AreEqual(DisplayStyle.None, router.NavigationBar.style.display.value);
        }

        // ---- Scroll position across Push / Back -----------------------------
        //
        // What these can and cannot prove. EditMode has no panel, so there is no
        // layout pass: a ScrollView's range is still its constructor default (0 …
        // int.MaxValue) and an offset written to it simply sticks. These tests
        // therefore pin the BOOKKEEPING (which offset is saved for which stack entry,
        // and when it is dropped) and the IMMEDIATE application after OnEnter. The
        // deferred half — re-applying on the first GeometryChangedEvent after the
        // screen is shown again, i.e. against the real scroll range rather than the
        // stale one a hidden screen carries — is only observable with a real panel;
        // here it is reduced to "is one pending, and is it cancelled when it should
        // be" (MdRouter.HasPendingScrollRestore). There is no PlayMode assembly for
        // the UI layer, so that half is verified on a device, not in this suite.

        ScrollingScreen scrollHome, scrollPraias, scrollDetalhe, scrollEspecie;

        void RegisterScrolling()
        {
            scrollHome = new ScrollingScreen(AppRoutes.Home);
            scrollPraias = new ScrollingScreen(AppRoutes.Praias);
            scrollDetalhe = new ScrollingScreen(AppRoutes.PraiaDetalhe);
            scrollEspecie = new ScrollingScreen(AppRoutes.Especie);
            router.Register(scrollHome);
            router.Register(scrollPraias);
            router.Register(scrollDetalhe);
            router.Register(scrollEspecie);
        }

        [Test]
        public void Back_RestoresTheScrollOffsetTheScreenWasLeftAt()
        {
            RegisterScrolling();
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);
            scrollDetalhe.OffsetY = 640f;            // scrolled down to the species card

            router.Push(AppRoutes.Especie);
            Assert.IsTrue(router.Back());

            Assert.AreEqual(2, scrollDetalhe.EnterCount, "Back re-enters the screen like any visit…");
            Assert.AreEqual(640f, scrollDetalhe.OffsetY, "…and the router puts the page back afterwards");
            Assert.AreEqual(0f, scrollDetalhe.Scroll.Q<ScrollView>("nested").scrollOffset.x,
                "only the page-level scroll view is restored");
        }

        [Test]
        public void Push_StillOpensTheScreenAtTheTop()
        {
            RegisterScrolling();
            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);
            scrollDetalhe.OffsetY = 300f;
            router.Push(AppRoutes.Especie);
            scrollEspecie.OffsetY = 500f;
            router.Back();                           // detalhe, restored to 300
            Assert.AreEqual(300f, scrollDetalhe.OffsetY);

            router.Push(AppRoutes.Especie);          // a fresh visit, not a return

            Assert.AreEqual(0f, scrollEspecie.OffsetY, "a pushed screen starts at the top, as before");
        }

        [Test]
        public void Navigate_DoesNotRestore_AndDropsWhatWasSaved()
        {
            RegisterScrolling();
            router.Navigate(AppRoutes.Home);
            scrollHome.OffsetY = 420f;
            router.Push(AppRoutes.PraiaDetalhe);     // saves Home @ 420
            scrollDetalhe.OffsetY = 150f;

            router.Navigate(AppRoutes.Praias);       // a tab: the stack and its offsets go
            Assert.AreEqual(0, router.StackDepth);
            Assert.IsFalse(router.Back(), "nothing to return to");

            router.Navigate(AppRoutes.Home);
            Assert.AreEqual(0f, scrollHome.OffsetY, "a tab destination opens at the top");

            // A stale entry must not resurface on a later, unrelated stack either.
            router.Push(AppRoutes.PraiaDetalhe);     // saves Home @ 0 this time
            router.Back();
            Assert.AreEqual(0f, scrollHome.OffsetY, "the 420 saved before Navigate is gone, not reused");
        }

        [Test]
        public void TwoLevelsDeep_EachLevelGetsItsOwnOffsetBack()
        {
            RegisterScrolling();
            router.Navigate(AppRoutes.Home);
            scrollHome.OffsetY = 111f;
            router.Push(AppRoutes.PraiaDetalhe);
            scrollDetalhe.OffsetY = 222f;
            router.Push(AppRoutes.Especie);
            scrollEspecie.OffsetY = 333f;
            Assert.AreEqual(2, router.StackDepth);

            router.Back();
            Assert.AreEqual(AppRoutes.PraiaDetalhe, router.Current);
            Assert.AreEqual(222f, scrollDetalhe.OffsetY);

            router.Back();
            Assert.AreEqual(AppRoutes.Home, router.Current);
            Assert.AreEqual(111f, scrollHome.OffsetY);
            Assert.AreEqual(0, router.StackDepth);
        }

        [Test]
        public void ScreensWithoutAScrollView_AreSkippedWithoutThrowing()
        {
            // `home`/`detalhe` are FakeScreens with an empty root — the shape of the AR
            // HUD and of a wrapped uGUI panel. Mixed with a scrolling screen so both
            // directions are covered: pushed away FROM one, and returned TO one.
            router.Register(home);
            router.Register(detalhe);
            var especie = new ScrollingScreen(AppRoutes.Especie);
            router.Register(especie);

            router.Navigate(AppRoutes.Home);
            Assert.DoesNotThrow(() => router.Push(AppRoutes.PraiaDetalhe), "no scroll view to save");
            Assert.DoesNotThrow(() => router.Push(AppRoutes.Especie));
            especie.OffsetY = 90f;

            Assert.DoesNotThrow(() => router.Back(), "no scroll view to restore");
            Assert.AreEqual(AppRoutes.PraiaDetalhe, router.Current);
            Assert.IsFalse(router.HasPendingScrollRestore);

            Assert.DoesNotThrow(() => router.Back());
            Assert.AreEqual(AppRoutes.Home, router.Current);
            Assert.AreEqual(0, router.StackDepth);
        }

        [Test]
        public void TheDeferredRestore_IsPendingAfterBack_AndCancelledByAnyNavigation()
        {
            RegisterScrolling();
            router.Navigate(AppRoutes.Praias);
            scrollPraias.OffsetY = 200f;
            router.Push(AppRoutes.PraiaDetalhe);
            Assert.IsFalse(router.HasPendingScrollRestore, "a Push restores nothing");

            router.Back();
            Assert.IsTrue(router.HasPendingScrollRestore,
                "waiting for the layout pass that makes the scroll range real again");

            // The user moves on before that pass arrives: the restore must not fire
            // later against a screen that is no longer the one on show.
            router.Push(AppRoutes.PraiaDetalhe);
            Assert.IsFalse(router.HasPendingScrollRestore, "cancelled by Push");

            router.Back();
            Assert.IsTrue(router.HasPendingScrollRestore);
            router.Navigate(AppRoutes.Home);
            Assert.IsFalse(router.HasPendingScrollRestore, "cancelled by Navigate");

            router.Navigate(AppRoutes.Praias);
            router.Push(AppRoutes.PraiaDetalhe);
            router.Push(AppRoutes.Especie);
            router.Back();
            Assert.IsTrue(router.HasPendingScrollRestore);
            router.Back();
            Assert.IsTrue(router.HasPendingScrollRestore, "replaced by the next Back's own restore");
            router.Navigate(AppRoutes.Home);
            Assert.IsFalse(router.HasPendingScrollRestore);
        }
    }
}
