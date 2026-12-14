using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace MergulhoVirtual.DesignSystem
{
    /// <summary>
    /// The shared overlay layer for popups (menus, and later dialogs and
    /// snackbars): a full-document, hit-transparent element kept as the LAST
    /// child of the UIDocument root so popups draw above every screen.
    /// Created on demand from any attached element. Its geometry is inline
    /// (not USS) so it works on themeless panels (tests) too.
    /// </summary>
    public static class MdOverlay
    {
        public const string LayerClassName = "md-overlay-layer";

        public static VisualElement EnsureLayer(VisualElement context)
        {
            if (context.panel == null)
                throw new InvalidOperationException("MdOverlay.EnsureLayer needs an element attached to a panel.");

            // The UIDocument root is the ancestor whose parent is the panel's
            // internal visual-tree root (which itself has no parent).
            var docRoot = context;
            while (docRoot.hierarchy.parent != null && docRoot.hierarchy.parent.hierarchy.parent != null)
                docRoot = docRoot.hierarchy.parent;

            VisualElement layer = null;
            foreach (var child in docRoot.Children())
            {
                if (child.ClassListContains(LayerClassName))
                {
                    layer = child;
                    break;
                }
            }
            if (layer == null)
            {
                layer = new VisualElement { name = "md-overlay-layer", pickingMode = PickingMode.Ignore };
                layer.AddToClassList(LayerClassName);
                FillParent(layer);
                docRoot.Add(layer);
            }
            layer.BringToFront();
            return layer;
        }

        internal static void FillParent(VisualElement element)
        {
            element.style.position = Position.Absolute;
            element.style.left = 0;
            element.style.top = 0;
            element.style.right = 0;
            element.style.bottom = 0;
        }

        // ---- Back-dismissal -------------------------------------------------

        readonly struct Modal
        {
            public readonly Func<bool> IsLive;
            public readonly Action Close;

            public Modal(Func<bool> isLive, Action close)
            {
                IsLive = isLive;
                Close = close;
            }
        }

        // Open modals, oldest first. Static like the layer lookup above: there is
        // one answer to "what is the topmost thing on screen" per app, and the
        // host that asks (Android's Back button) has no element to start from.
        static readonly List<Modal> modals = new List<Modal>();

        /// <summary>Number of registered modals, live or not. Test seam.</summary>
        internal static int ModalCount => modals.Count;

        /// <summary>
        /// Called by a modal (menu, dialog, bottom sheet) when it is shown, so the
        /// system Back button can dismiss it. <paramref name="close"/> must be the
        /// same delegate later passed to <see cref="UnregisterModal"/>, and must do
        /// what a tap on the modal's scrim does.
        ///
        /// <para><paramref name="isLive"/> answers "is this modal still on a
        /// panel". It exists because a modal can disappear without closing: the
        /// host rebuilds its visual tree (UIDocument tears it down on deactivate)
        /// and the overlay layer goes with it, no <c>Close()</c> called. Such an
        /// entry must be skipped — and dropped — rather than swallow a Back press
        /// to dismiss something nobody can see.</para>
        /// </summary>
        internal static void RegisterModal(Func<bool> isLive, Action close)
        {
            if (close == null) return;
            modals.Add(new Modal(isLive, close));
        }

        /// <summary>Called by a modal when it closes, however it closed.</summary>
        internal static void UnregisterModal(Action close)
        {
            for (int i = modals.Count - 1; i >= 0; i--)
            {
                if (modals[i].Close == close)
                {
                    modals.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// Closes the most recently opened modal that is still on screen, exactly
        /// as a tap on its scrim would. Returns false when there is none — the
        /// caller then does whatever Back means with nothing in the way.
        ///
        /// <para>One modal per call: a menu opened from inside a sheet takes one
        /// press, the sheet a second.</para>
        /// </summary>
        public static bool DismissTopmost()
        {
            while (modals.Count > 0)
            {
                var top = modals[modals.Count - 1];
                // Removed BEFORE Close runs, so the Close → UnregisterModal call
                // finds nothing and a Close that throws cannot leave the entry
                // behind to be retried on every later press.
                modals.RemoveAt(modals.Count - 1);
                if (top.IsLive != null && !top.IsLive()) continue;
                top.Close();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// M3 menu: a popup list anchored to an element, shown on the overlay
    /// layer over a transparent tap-to-dismiss scrim. Opens below the anchor
    /// (above when there's no room), at least as wide as the anchor, clamped
    /// to the panel. Selecting an item invokes the callback and closes;
    /// tapping outside closes without selecting. One-shot: Open() per showing.
    /// A list taller than the popup opens scrolled so the selected row is in
    /// view (see <see cref="RevealSelected"/>).
    /// </summary>
    public sealed class MdMenu
    {
        public const string UssClassName = "md-menu";
        public const string ScrimClassName = "md-menu__scrim";
        public const string ScrollClassName = "md-menu__scroll";
        public const string ItemClassName = "md-menu__item";
        public const string ItemLabelClassName = "md-menu__item-label";
        public const string ItemSelectedClassName = "md-menu__item--selected";

        const float AnchorGap = 4f;

        readonly VisualElement _layer;
        readonly VisualElement _scrim;
        readonly VisualElement _menu;
        readonly ScrollView _scroll;
        readonly VisualElement _selectedItem;
        readonly Rect _anchorRect;
        bool _closed;
        bool _selectionRevealed;

        /// <summary>Raised exactly once, on any dismissal (selection or scrim).</summary>
        public event Action Closed;

        /// <summary>The popup element — exposed for tests and positioning checks.</summary>
        public VisualElement Root => _menu;

        public static MdMenu Open(VisualElement anchor, IReadOnlyList<string> items,
            int selectedIndex, Action<int> onSelect) =>
            new MdMenu(anchor, items, selectedIndex, onSelect);

        MdMenu(VisualElement anchor, IReadOnlyList<string> items, int selectedIndex, Action<int> onSelect)
        {
            _layer = MdOverlay.EnsureLayer(anchor);
            _anchorRect = anchor.worldBound;

            _scrim = new VisualElement { name = "scrim" };
            _scrim.AddToClassList(ScrimClassName);
            MdOverlay.FillParent(_scrim);
            _scrim.AddManipulator(new Clickable(Close));

            _menu = new VisualElement { name = "menu" };
            _menu.AddToClassList(UssClassName);
            _menu.style.position = Position.Absolute;
            _menu.style.minWidth = _anchorRect.width;
            // Hidden until positioned, so it doesn't flash at (0,0) for a frame.
            _menu.style.visibility = Visibility.Hidden;

            var scroll = _scroll = CreateItemScroll();
            for (int i = 0; i < items.Count; i++)
            {
                int index = i;
                var item = new VisualElement { name = $"item-{i}" };
                item.AddToClassList(ItemClassName);
                if (i == selectedIndex)
                {
                    item.AddToClassList(ItemSelectedClassName);
                    _selectedItem = item;
                }

                var stateLayer = new VisualElement { name = "state-layer", pickingMode = PickingMode.Ignore };
                stateLayer.AddToClassList("md-state-layer");
                item.Add(stateLayer);

                var label = new Label(items[i]) { pickingMode = PickingMode.Ignore };
                label.AddToClassList(ItemLabelClassName);
                item.Add(label);

                item.AddManipulator(new Clickable(() =>
                {
                    onSelect?.Invoke(index);
                    Close();
                }));
                scroll.Add(item);
            }
            _menu.Add(scroll);

            _layer.Add(_scrim);
            _layer.Add(_menu);
            _menu.RegisterCallback<GeometryChangedEvent>(_ => Reposition());
            MdOverlay.RegisterModal(IsOnPanel, Close);
        }

        /// <summary>
        /// The popup's scrolling item container — the ONE place it is constructed.
        /// Factored out of the constructor because <see cref="Open"/> needs an anchor
        /// already attached to a panel and EditMode has none, so this is the seam its
        /// regression test can reach (same internal-test-seam pattern as the rest of
        /// the design system).
        /// </summary>
        internal static ScrollView CreateItemScroll()
        {
            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.AddToClassList(ScrollClassName);
            // 1 ms, not the stock 16: the fling's scheduled callback has no phase
            // accumulator, so a 16 ms gate skips every other frame at 90 Hz and the
            // list coasts at 45 Hz — and the beach picker's 18 entries are genuinely
            // flingable. Free when idle: the animation self-pauses at zero velocity.
            scroll.elasticAnimationIntervalMs = 1;
            return scroll;
        }

        void Reposition()
        {
            var bounds = _layer.contentRect;
            float width = _menu.resolvedStyle.width;
            float height = _menu.resolvedStyle.height;
            float left = Mathf.Clamp(_anchorRect.xMin, 0f, Mathf.Max(0f, bounds.width - width));
            float top = _anchorRect.yMax + AnchorGap;
            if (top + height > bounds.height)
                top = Mathf.Max(0f, _anchorRect.yMin - height - AnchorGap);
            _menu.style.left = left;
            _menu.style.top = top;
            // Before the popup becomes visible, so it never shows the top of the list
            // for a frame and then jumps.
            RevealSelected();
            _menu.style.visibility = Visibility.Visible;
        }

        /// <summary>
        /// Opens the list scrolled to the current selection. With 18 beaches and
        /// about 5.6 rows visible, a selection from the seventh row on was below the
        /// fold when the menu opened at the top — so the menu appeared to have no
        /// selection at all, which is the one thing
        /// <see cref="ItemSelectedClassName"/> exists to show.
        ///
        /// <para><b>Once.</b> <see cref="Reposition"/> runs on every geometry change
        /// of the popup (including the one its own <c>left</c>/<c>top</c> write
        /// causes), and from the second call on the list belongs to the user: it
        /// must not be yanked back to the selection while they scroll. The flag is
        /// only set once the scroll view has real geometry, so a first pass that
        /// arrives before layout does not spend it.</para>
        ///
        /// <para><b>Why not <c>ScrollView.ScrollTo</c>.</b> It is the obvious call
        /// and it does not stop when it returns: whenever the panel is dirty — which
        /// it always is inside a geometry callback — it also schedules itself to
        /// repeat on every scheduler tick <i>until the panel is clean at that
        /// tick</i> (<c>StartDeferredScrollTo</c> … <c>Until(!panel.isDirty)</c>),
        /// re-scrolling the item into view each time. Anything that leaves the panel
        /// dirty when that tick runs — a spinner, a playing video's progress tick, a
        /// drag on this very list — keeps the loop alive, and for as long as it lives
        /// the selected row cannot be scrolled out of view. (Read from the engine
        /// source, not reproduced.) One explicit offset write has no afterlife. It
        /// also lets the row be centred, which shows there are rows on both sides;
        /// <c>ScrollTo</c> would park it flush against the bottom edge.</para>
        /// </summary>
        void RevealSelected()
        {
            if (_selectionRevealed || _selectedItem == null)
                return;

            // Rows are direct children of the scroll view's content container, so
            // layout.y is already in content coordinates.
            var item = _selectedItem.layout;
            float viewport = _scroll.contentViewport.layout.height;
            float content = _scroll.contentContainer.layout.height;
            if (!TryGetRevealOffset(item.y, item.height, viewport, content, _scroll.scrollOffset.y,
                    out float offset))
                return;

            _selectionRevealed = true;
            _scroll.scrollOffset = new Vector2(_scroll.scrollOffset.x, offset);
        }

        /// <summary>
        /// The vertical scroll offset that brings a row into view, as pure
        /// arithmetic so EditMode can pin it (there is no layout without a panel,
        /// and <see cref="Open"/> needs one).
        ///
        /// <para>Returns <b>false</b> when the geometry is not usable yet — a NaN or
        /// non-positive size, which is what every <c>layout</c> reads before the
        /// first pass — so the caller can try again on the next reposition instead
        /// of deciding on garbage. Otherwise <paramref name="offset"/> is:</para>
        /// <list type="bullet">
        /// <item><paramref name="currentOffset"/>, unchanged, when the row is
        /// already wholly visible (a short list, or a selection near the top:
        /// nothing moves);</item>
        /// <item>else the offset that <b>centres</b> the row in the viewport,
        /// clamped to the scrollable range, so the first and last rows stop at the
        /// list's own ends rather than leaving a gap.</item>
        /// </list>
        /// </summary>
        internal static bool TryGetRevealOffset(
            float itemTop, float itemHeight, float viewportHeight, float contentHeight,
            float currentOffset, out float offset)
        {
            offset = currentOffset;
            if (float.IsNaN(itemTop) || float.IsNaN(itemHeight) || float.IsNaN(viewportHeight)
                || float.IsNaN(contentHeight) || float.IsNaN(currentOffset))
                return false;
            if (itemHeight <= 0f || viewportHeight <= 0f || contentHeight <= 0f)
                return false;

            float itemBottom = itemTop + itemHeight;
            bool visible = itemTop >= currentOffset && itemBottom <= currentOffset + viewportHeight;
            if (visible)
                return true;

            float max = Mathf.Max(0f, contentHeight - viewportHeight);
            float centred = itemTop + itemHeight * 0.5f - viewportHeight * 0.5f;
            offset = Mathf.Clamp(centred, 0f, max);
            return true;
        }

        bool IsOnPanel() => _scrim.panel != null;

        public void Close()
        {
            if (_closed)
                return;
            _closed = true;
            MdOverlay.UnregisterModal(Close);
            _scrim.RemoveFromHierarchy();
            _menu.RemoveFromHierarchy();
            Closed?.Invoke();
        }
    }
}
