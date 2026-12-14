using System;
using System.Collections.Generic;
using MergulhoVirtual.DesignSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI.Navigation
{
    /// <summary>
    /// One bottom-bar destination: the route it navigates to plus how the bar
    /// presents it. Icon names come from the shipped Material Symbols subset
    /// (tools/design_system/material_symbols_icons.txt); an empty icon renders
    /// nothing (see <see cref="AppTabs"/> for the Avistamentos placeholder).
    /// </summary>
    public readonly struct RouterTab
    {
        public readonly string Route;
        public readonly string Icon;
        public readonly string Label;

        public RouterTab(string route, string icon, string label)
        {
            Route = route ?? "";
            Icon = icon ?? "";
            Label = label ?? "";
        }
    }

    /// <summary>The V2 bottom bar, in order (DESIGN_IMPLEMENTATION.md §4).</summary>
    public static class AppTabs
    {
        /// <remarks>
        /// Mergulho is `filter_center_focus` (an AR focus frame), NOT `landscape`
        /// (mountains) — V2's Flaticon glyph is the focus bracket, and the mountains
        /// read as scenery on a diving tab.
        ///
        /// <para>Avistamentos renders
        /// <see cref="AppIcons.AvistamentosPlaceholder"/> — the SAME stand-in as the
        /// Início feature tile, because the real asset is a custom shark fin that is
        /// still owed (Decision D7). An empty icon here made the tab read as broken;
        /// see the TODO on that constant before changing it.</para>
        /// </remarks>
        public static readonly IReadOnlyList<RouterTab> Default = new[]
        {
            new RouterTab(AppRoutes.Home,         "home",                "Início"),
            new RouterTab(AppRoutes.Mergulho,     "filter_center_focus", "Mergulho"),
            new RouterTab(AppRoutes.Praias,       "location_on",         "Praias"),
            new RouterTab(AppRoutes.Avistamentos, AppIcons.AvistamentosPlaceholder, "Avistamentos"),
        };
    }

    /// <summary>What <see cref="MdRouter.HandleSystemBack"/> did with a press.</summary>
    public enum SystemBackResult
    {
        /// <summary>The router navigated; the press is spent.</summary>
        Handled,

        /// <summary>
        /// Nothing was left to go back to — the start destination's root is
        /// showing. The host is expected to leave the app.
        /// </summary>
        LeaveApp,
    }

    /// <summary>
    /// App shell: a screen container stacked above a persistent
    /// <see cref="MdNavigationBar"/>. Owns which <see cref="IAppScreen"/> is
    /// visible, the sub-screen back stack, and edge-inset forwarding.
    ///
    /// <para>Two kinds of navigation:</para>
    /// <list type="bullet">
    /// <item><b><see cref="Navigate"/></b> — a bottom-bar destination. Clears the
    /// back stack and moves the bar's selection.</item>
    /// <item><b><see cref="Push"/></b> / <b><see cref="Back"/></b> — a sub-screen
    /// (Praia detalhe, SOS, Espécie…). The bar keeps the <i>originating</i> tab
    /// selected: sub-screens have no tab of their own. (The SOS frame in Figma
    /// shows Praias highlighted — that is a copy-paste artifact, §8.6.)</item>
    /// </list>
    ///
    /// <para>Screens are registered once and kept alive; switching toggles
    /// <c>display</c>, so per-visit work belongs in
    /// <see cref="IAppScreen.OnEnter"/>/<see cref="IAppScreen.OnExit"/>. Exactly
    /// one screen is visible at a time, and the outgoing screen's
    /// <c>OnExit</c> always runs before the incoming screen's <c>OnEnter</c>.</para>
    ///
    /// <para><b><see cref="Back"/> returns to where the user was, not to the top.</b>
    /// Every screen resets its scroll offset in <c>OnEnter</c> — right for a fresh
    /// visit, wrong for a return: scrolling a beach page down to its species card,
    /// opening the species and coming back used to land on the hero photo. The
    /// router therefore remembers the outgoing screen's scroll offset on
    /// <see cref="Push"/> and re-applies it after that screen's <c>OnEnter</c> on
    /// <see cref="Back"/> (see <see cref="RestoreScroll"/>). It lives here, not in
    /// the screens, so they stay router-agnostic: a screen cannot tell a return from
    /// a first visit and does not need to. <see cref="Navigate"/> and
    /// <see cref="Push"/> still open at the top.</para>
    ///
    /// <para>Layout is set inline rather than in USS because it is pure flex
    /// plumbing with no colors — nothing here needs a design token, and it keeps
    /// the router free of a stylesheet the host would have to load.</para>
    /// </summary>
    public sealed class MdRouter : VisualElement
    {
        public const string UssClassName = "mv-router";
        public const string ScreensUssClassName = "mv-router__screens";

        readonly Dictionary<string, IAppScreen> screens = new Dictionary<string, IAppScreen>();
        readonly List<RouterTab> tabs = new List<RouterTab>();
        readonly List<string> backStack = new List<string>();

        /// <summary>
        /// Parallel to <see cref="backStack"/>, entry for entry: the scroll offset
        /// the screen at that depth had when it was pushed away from, or null when
        /// it has no <see cref="ScrollView"/> to restore. <b>Every operation that
        /// adds to, removes from or clears <see cref="backStack"/> must do the same
        /// here</b> — the two are only ever touched together, in
        /// <see cref="Navigate"/>, <see cref="Push"/> and <see cref="Back"/>.
        /// </summary>
        readonly List<Vector2?> backStackScroll = new List<Vector2?>();

        // The deferred half of a scroll restore — see RestoreScroll. The callback is
        // held as one delegate instance so the unregister is certain to name the same
        // one the register did.
        readonly EventCallback<GeometryChangedEvent> onRestoreGeometryChanged;
        ScrollView pendingRestoreScroll;
        Vector2 pendingRestoreOffset;
        Vector2 pendingRestoreBaseline;

        readonly VisualElement screenContainer;
        readonly MdNavigationBar navBar;

        string current;
        string currentTab;
        bool suppressNavEvent;
        bool navBarVisible = true;
        float insetTop, insetLeft, insetRight, insetBottom;

        /// <summary>Raised after the visible screen changed, with the new route key.</summary>
        public event Action<string> RouteChanged;

        /// <summary>Route key of the visible screen, or null before the first navigation.</summary>
        public string Current => current;

        /// <summary>Route key of the bottom-bar destination whose stack we are in, or null.</summary>
        public string CurrentTab => currentTab;

        /// <summary>Depth of the sub-screen back stack; 0 at a tab root.</summary>
        public int StackDepth => backStack.Count;

        public bool CanGoBack => backStack.Count > 0;

        public VisualElement ScreenContainer => screenContainer;

        public MdNavigationBar NavigationBar => navBar;

        public IReadOnlyList<RouterTab> Tabs => tabs;

        public MdRouter()
        {
            onRestoreGeometryChanged = OnRestoreGeometryChanged;

            AddToClassList(UssClassName);
            // Transparent, non-pickable shell: where no screen paints, taps fall
            // through to the uGUI canvas underneath (the AR HUD still lives there).
            pickingMode = PickingMode.Ignore;
            style.flexGrow = 1f;

            screenContainer = new VisualElement { name = "screens", pickingMode = PickingMode.Ignore };
            screenContainer.AddToClassList(ScreensUssClassName);
            screenContainer.style.flexGrow = 1f;
            Add(screenContainer);

            navBar = new MdNavigationBar { name = "nav-bar" };
            navBar.style.flexShrink = 0f;
            navBar.SelectionChanged += OnNavSelectionChanged;
            Add(navBar);
        }

        // ---- Destinations ---------------------------------------------------

        /// <summary>
        /// Replaces the bottom-bar destinations. Call before or after
        /// <see cref="Register"/> — a destination whose route has no registered
        /// screen simply refuses to activate (and the bar snaps back).
        /// </summary>
        public void SetTabs(IReadOnlyList<RouterTab> newTabs)
        {
            tabs.Clear();
            var destinations = new List<MdNavDestination>();
            if (newTabs != null)
            {
                for (int i = 0; i < newTabs.Count; i++)
                {
                    tabs.Add(newTabs[i]);
                    destinations.Add(new MdNavDestination(newTabs[i].Icon, newTabs[i].Label));
                }
            }

            suppressNavEvent = true;
            navBar.SelectedIndex = -1;
            navBar.SetDestinations(destinations);
            suppressNavEvent = false;

            SyncTabSelection();
        }

        /// <summary>
        /// When false the bar is hidden and the full bottom safe-area inset is
        /// forwarded to the screen instead of being absorbed by the bar.
        /// </summary>
        public bool NavigationBarVisible
        {
            get => navBarVisible;
            set
            {
                if (navBarVisible == value) return;
                navBarVisible = value;
                navBar.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                SetEdgeInsets(insetTop, insetLeft, insetRight, insetBottom);
            }
        }

        // ---- Registration ---------------------------------------------------

        /// <summary>
        /// Adds a screen under its <see cref="IAppScreen.Key"/>. The screen's root
        /// is parented into the container hidden; the router never constructs a
        /// screen, the host composition root does.
        /// </summary>
        public void Register(IAppScreen screen)
        {
            if (screen == null) throw new ArgumentNullException(nameof(screen));
            if (string.IsNullOrEmpty(screen.Key))
                throw new ArgumentException("IAppScreen.Key must be a non-empty route key.", nameof(screen));
            if (screens.ContainsKey(screen.Key))
                throw new ArgumentException($"A screen is already registered for route '{screen.Key}'.", nameof(screen));

            screens.Add(screen.Key, screen);

            var root = screen.Root;
            if (root != null)
            {
                root.style.display = DisplayStyle.None;
                root.style.flexGrow = 1f;
                screenContainer.Add(root);
            }
        }

        public bool IsRegistered(string key) => key != null && screens.ContainsKey(key);

        // ---- Navigation -----------------------------------------------------

        /// <summary>
        /// Shows a top-level route and clears the back stack. Returns false (and
        /// changes nothing) when no screen is registered for <paramref name="key"/>
        /// — that is the normal state for a route whose screen has not landed yet.
        /// Navigating to the already-current route only drops the back stack.
        /// </summary>
        public bool Navigate(string key)
        {
            if (!IsRegistered(key))
            {
                UnityEngine.Debug.LogWarning($"[MdRouter] No screen registered for route '{key}' — navigation ignored.");
                return false;
            }

            backStack.Clear();
            backStackScroll.Clear();
            if (IndexOfTab(key) >= 0) currentTab = key;
            Activate(key);
            return true;
        }

        /// <summary>
        /// Shows a sub-screen and remembers where we came from. The bar keeps the
        /// originating tab selected. Returns false for an unregistered route or a
        /// push onto the current screen.
        /// </summary>
        public bool Push(string key)
        {
            if (!IsRegistered(key))
            {
                UnityEngine.Debug.LogWarning($"[MdRouter] No screen registered for route '{key}' — push ignored.");
                return false;
            }
            if (key == current) return false;

            if (current != null)
            {
                backStack.Add(current);
                // Read BEFORE Activate hides the screen and before anything else gets
                // a chance to move it: this is the last moment the offset is known to
                // be what the user was looking at.
                backStackScroll.Add(MainScrollOf(screens[current])?.scrollOffset);
            }
            Activate(key);
            return true;
        }

        /// <summary>
        /// Pops the back stack and puts the screen back at the scroll offset it was
        /// left at. Returns false and does nothing when the stack is empty — this
        /// is the in-app back arrow's operation; what Android's system Back button
        /// does on top of it is <see cref="HandleSystemBack"/>.
        /// </summary>
        public bool Back()
        {
            if (backStack.Count == 0) return false;

            int last = backStack.Count - 1;
            string key = backStack[last];
            Vector2? savedScroll = backStackScroll[last];
            backStack.RemoveAt(last);
            backStackScroll.RemoveAt(last);

            if (!IsRegistered(key)) return false;
            if (IndexOfTab(key) >= 0) currentTab = key;
            Activate(key);
            // After Activate, i.e. after the screen's OnEnter has reset its offset to
            // the top. The `current == key` check covers a RouteChanged subscriber
            // that navigated again from inside Activate.
            if (savedScroll.HasValue && current == key) RestoreScroll(screens[key], savedScroll.Value);
            return true;
        }

        /// <summary>
        /// Android's system Back button, as far as the router is concerned (the
        /// host has already given the keyboard and any open modal their turn).
        /// The platform convention for an app with a bottom bar:
        /// <list type="number">
        /// <item>on a sub-screen, pop it — the same thing its own back arrow does,
        /// scroll restore included;</item>
        /// <item>on the root of any other destination, go to the <b>start
        /// destination</b> (the first tab — Início);</item>
        /// <item>on the start destination's root, report
        /// <see cref="SystemBackResult.LeaveApp"/> and change nothing. Leaving is
        /// the host's job: the router is plain UI code and knows no Activity.</item>
        /// </list>
        ///
        /// <para>Step 2 is one hop, not a walk back through every tab visited:
        /// <see cref="Navigate"/> clears the stack, so bottom-bar taps never pile up
        /// history, and Back from anywhere is at most "pop, pop, home, out".</para>
        /// </summary>
        public SystemBackResult HandleSystemBack()
        {
            if (Back()) return SystemBackResult.Handled;

            string start = tabs.Count > 0 ? tabs[0].Route : null;
            if (start != null && current != start && IsRegistered(start))
            {
                Navigate(start);
                return SystemBackResult.Handled;
            }
            return SystemBackResult.LeaveApp;
        }

        // ---- Scroll restore on Back -------------------------------------------

        /// <summary>True while a <see cref="Back"/> is still waiting for the layout
        /// pass that lets it re-apply the saved offset. Test seam.</summary>
        internal bool HasPendingScrollRestore => pendingRestoreScroll != null;

        /// <summary>
        /// The screen's main scroll view: the first <see cref="ScrollView"/> under
        /// its root, depth-first, which is the page-level one on every screen (a
        /// nested carousel comes later in that order). Null for a screen that does
        /// not scroll — the AR HUD, a wrapped uGUI panel — which then simply has
        /// nothing saved and nothing restored.
        /// </summary>
        static ScrollView MainScrollOf(IAppScreen screen) => screen?.Root?.Q<ScrollView>();

        /// <summary>
        /// Re-applies <paramref name="offset"/> to the screen <see cref="Back"/> just
        /// returned to. Twice, because the first write is made against a scroll range
        /// that is not the real one yet:
        ///
        /// <para><b>Immediately.</b> This is the only half that can run without a
        /// panel, and on a panel it usually sticks: a hidden screen's scroll view keeps
        /// a range — just not a correct one. While the screen is <c>display: none</c>
        /// its viewport and content are laid out at zero, and the range the scroll
        /// view last computed from that is stale (measured on 6000.3.14f1: the content
        /// height minus a zero viewport, i.e. larger than the real range). <c>OnEnter</c>
        /// may also have rebuilt the content since (the article reader re-renders its
        /// body).</para>
        ///
        /// <para><b>Again on the scroll content's next <see cref="GeometryChangedEvent"/></b>
        /// — the write made against the real range. That range only exists after the
        /// first layout pass that follows the screen being shown again, and UI Toolkit
        /// dispatches a geometry event (zero rect → real rect) to every newly displayed
        /// element with a listener on exactly that pass: in the same frame as the
        /// <see cref="Back"/>, <i>before</i> it is painted, so the page reappears at
        /// the saved position rather than flashing somewhere else first. The scroll
        /// view's own handler for the same event was registered first (in its
        /// constructor) and has already refreshed the range by the time ours runs.
        /// (Both points — one event, same frame, range already refreshed — were
        /// observed on a headless PlayMode panel; the router itself has no panel
        /// test, see <c>MdRouterTests</c>.)</para>
        ///
        /// <para><b>Why the event and not <c>schedule.Execute</c>.</b> A scheduled
        /// callback runs on the next scheduler tick, which is not ordered against
        /// layout: it can fire before the pass that rebuilds the range (and be
        /// clamped against the stale one) or a frame after it (a visible jump). The
        /// geometry event is caused by the thing being waited for.</para>
        ///
        /// <para><b>It cannot fire late or fight the user.</b> It is one-shot; any
        /// navigation cancels it (<see cref="Activate"/>); and it is skipped if the
        /// offset is no longer what the immediate write left behind. That means
        /// something else has moved the page since — the user's finger, the screen
        /// itself, or the scroll view clamping the immediate write because the
        /// content came back shorter — and that newer position wins.</para>
        /// </summary>
        void RestoreScroll(IAppScreen screen, Vector2 offset)
        {
            CancelPendingScrollRestore();

            var scroll = MainScrollOf(screen);
            if (scroll == null) return;

            scroll.scrollOffset = offset;

            pendingRestoreScroll = scroll;
            pendingRestoreOffset = offset;
            pendingRestoreBaseline = scroll.scrollOffset;   // what the write actually left (it clamps)
            scroll.contentContainer.RegisterCallback(onRestoreGeometryChanged);
        }

        void OnRestoreGeometryChanged(GeometryChangedEvent evt)
        {
            // A zero-height rect is the notification that the content was HIDDEN, not
            // the layout being waited for; applying now would spend the one shot on a
            // range computed from nothing. Keep waiting — a navigation cancels it
            // either way.
            if (!(evt.newRect.height > 0f)) return;

            var scroll = pendingRestoreScroll;
            var offset = pendingRestoreOffset;
            var baseline = pendingRestoreBaseline;
            CancelPendingScrollRestore();
            if (scroll == null) return;

            if (scroll.scrollOffset != baseline) return;   // moved since — leave it where it is
            scroll.scrollOffset = offset;
        }

        void CancelPendingScrollRestore()
        {
            if (pendingRestoreScroll == null) return;
            pendingRestoreScroll.contentContainer.UnregisterCallback(onRestoreGeometryChanged);
            pendingRestoreScroll = null;
        }

        // ---- Insets ---------------------------------------------------------

        /// <summary>
        /// Edge insets in panel units, pushed down from the host.
        ///
        /// <para>Top/left/right are the safe area and go straight to the active
        /// screen. The bottom inset is absorbed by the bar as padding while the
        /// bar is visible — V2's 34dp "home indicator" strip below the 64dp tab
        /// row IS this padding, not a drawn element (§4), so MdNavigationBar.uss
        /// must style the row only and never bake that strip in. Screens then get
        /// bottom = 0: they are laid out above the bar, so they have nothing to
        /// reserve.</para>
        /// </summary>
        public void SetEdgeInsets(float top, float left, float right, float bottom)
        {
            insetTop = top;
            insetLeft = left;
            insetRight = right;
            insetBottom = bottom;

            navBar.style.paddingBottom = navBarVisible ? bottom : 0f;

            if (current != null && screens.TryGetValue(current, out var screen)) ApplyInsets(screen);
        }

        void ApplyInsets(IAppScreen screen) =>
            screen.SetEdgeInsets(insetTop, insetLeft, insetRight, navBarVisible ? 0f : insetBottom);

        // ---- Internals ------------------------------------------------------

        void Activate(string key)
        {
            if (current == key)
            {
                SyncTabSelection();
                return;
            }

            // The visible screen is changing, so a restore still waiting on the
            // screen being left must not fire once the user has moved on.
            CancelPendingScrollRestore();

            IAppScreen previous = null;
            if (current != null) screens.TryGetValue(current, out previous);
            var next = screens[key];

            if (previous != null)
            {
                SetScreenVisible(previous, false);
                previous.OnExit();
            }

            current = key;
            SetScreenVisible(next, true);
            ApplyInsets(next);
            next.OnEnter();

            SyncTabSelection();
            RouteChanged?.Invoke(current);
        }

        static void SetScreenVisible(IAppScreen screen, bool visible)
        {
            var root = screen.Root;
            if (root != null) root.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        int IndexOfTab(string route)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].Route == route) return i;
            }
            return -1;
        }

        void SyncTabSelection()
        {
            int index = currentTab != null ? IndexOfTab(currentTab) : -1;
            if (navBar.SelectedIndex == index) return;
            suppressNavEvent = true;
            navBar.SelectedIndex = index;
            suppressNavEvent = false;
        }

        void OnNavSelectionChanged(int index)
        {
            if (suppressNavEvent) return;
            if (index < 0 || index >= tabs.Count) return;

            // A tap on a destination with no screen yet must not leave the bar
            // highlighting a route we did not go to.
            if (!Navigate(tabs[index].Route)) SyncTabSelection();
        }
    }
}
