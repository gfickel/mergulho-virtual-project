using NUnit.Framework;
using UnityEngine.UIElements;

namespace MergulhoVirtual.DesignSystem.Tests
{
    /// <summary>
    /// What can be asserted about <see cref="MdMenu"/> with no panel. <c>Open</c> needs
    /// an anchor already attached to one and EditMode has none, so the popup's scroll
    /// view is reached through <see cref="MdMenu.CreateItemScroll"/> — the single place
    /// it is constructed. Positioning and dismissal live in the PlayMode suite.
    /// </summary>
    public class MdMenuTests
    {
        [Test]
        public void FlingInterval_IsOneMs_SoNo90HzFrameIsEverTooEarlyToAdvanceTheFling()
        {
            // A fling is advanced from a scheduled callback whose gate has no phase
            // accumulator (it restarts its clock on each actual fire), so the stock 16 ms
            // is satisfied only in whole frames: at 90 Hz the 11.1 ms frame is "too early"
            // and the list coasts at 45 Hz — half of all presented frames repeat the
            // previous offset. The beach selector on Praias has 18 entries and is
            // genuinely flingable, which is why a menu needs this at all. 1 ms fires on
            // every panel tick at any refresh rate and costs nothing idle, because
            // PostPointerUpAnimation pauses itself as soon as velocity is zero.
            var scroll = MdMenu.CreateItemScroll();
            Assert.That(scroll.elasticAnimationIntervalMs, Is.EqualTo(1L));
            Assert.That(new ScrollView().elasticAnimationIntervalMs, Is.EqualTo(16L),
                "the stock default this overrides — if Unity ever fixes the cadence, revisit");
        }

        [Test]
        public void ItemScroll_IsVerticalAndCarriesTheScrollClass()
        {
            // The rest of what the constructor relies on, so the cadence above is being
            // asserted on the menu's actual list and not on some leftover helper. ⚠️ With
            // no panel the seam cannot prove the constructor still CALLS it — keep
            // CreateItemScroll the only place MdMenu news up a ScrollView.
            var scroll = MdMenu.CreateItemScroll();
            Assert.That(scroll.mode, Is.EqualTo(ScrollViewMode.Vertical));
            Assert.That(scroll.ClassListContains(MdMenu.ScrollClassName));
        }

        // ---- Opening scrolled to the selection -------------------------------
        //
        // The beach picker's real geometry (`.mv-beach-menu` in PraiaDetalheScreen.uss
        // restyles the stock menu): 18 rows of 56dp = 1008dp of content in a popup
        // capped at 332dp, i.e. a 314dp viewport once the 8dp paddings and the 1dp
        // borders come off — about 5.6 rows, so from the seventh row on a selection is
        // entirely below the fold. With no panel there is no layout, so what is pinned
        // here is the ARITHMETIC (MdMenu.TryGetRevealOffset). That MdMenu's first
        // Reposition feeds it the real rows and writes the result to the scroll view,
        // once, is pinned in PlayMode:
        // PointerInteractionTests.MdMenu_OpensScrolledToTheSelection_ThenLeavesTheListToTheUser.

        const float Row = 56f;
        const float Viewport = 314f;
        const float Content = 18 * Row;
        const float MaxOffset = Content - Viewport;

        static float Reveal(int row, float current = 0f)
        {
            Assert.That(
                MdMenu.TryGetRevealOffset(row * Row, Row, Viewport, Content, current, out float offset),
                Is.True, "usable geometry");
            return offset;
        }

        [Test]
        public void RevealOffset_LeavesTheListAlone_WhenTheSelectionIsAlreadyVisible()
        {
            Assert.That(Reveal(0), Is.Zero);
            Assert.That(Reveal(4), Is.Zero, "rows 0-4 are wholly inside the first 314dp");
            Assert.That(Reveal(8, current: 300f), Is.EqualTo(300f),
                "visible at the current offset: nothing moves, wherever the list is");
        }

        [Test]
        public void RevealOffset_CentresASelectionThatIsBelowTheFold()
        {
            // The seventh row is the first one wholly off-screen (it starts at 336dp,
            // past the 314dp viewport); row 12 starts at 672dp. The menu used to open
            // at the top for both, showing no selected row at all.
            Assert.That(Reveal(6), Is.GreaterThan(0f));
            float offset = Reveal(12);

            Assert.That(offset, Is.EqualTo(12 * Row + Row / 2f - Viewport / 2f).Within(1e-3));
            Assert.That(12 * Row, Is.GreaterThanOrEqualTo(offset), "row top is inside the viewport");
            Assert.That(13 * Row, Is.LessThanOrEqualTo(offset + Viewport), "and so is its bottom");
        }

        [Test]
        public void RevealOffset_AlsoMovesForARowThatIsOnlyPartlyVisible()
        {
            // Row 5 spans 280-336dp: its last 22dp are cut off by the 314dp viewport.
            Assert.That(Reveal(5), Is.GreaterThan(0f));
        }

        [Test]
        public void RevealOffset_IsClampedToTheScrollableRange()
        {
            Assert.That(Reveal(17), Is.EqualTo(MaxOffset).Within(1e-3),
                "the last row stops at the end of the list, not past it");
            Assert.That(Reveal(0, current: 400f), Is.Zero,
                "and a row above the viewport near the top stops at 0, not at a negative offset");
        }

        [Test]
        public void RevealOffset_NeverScrollsAListThatFits()
        {
            // Three choices in a 314dp viewport: content < viewport, range is zero.
            Assert.That(MdMenu.TryGetRevealOffset(2 * Row, Row, Viewport, 3 * Row, 0f, out float offset), Is.True);
            Assert.That(offset, Is.Zero);
        }

        [Test]
        public void RevealOffset_RefusesGeometryThatHasNotBeenLaidOutYet()
        {
            // Before the first layout pass every `layout` reads NaN or zero. Returning
            // false (rather than an offset computed from garbage) is what lets MdMenu
            // keep its one shot for the reposition that has real numbers.
            Assert.That(MdMenu.TryGetRevealOffset(float.NaN, Row, Viewport, Content, 0f, out float a), Is.False);
            Assert.That(a, Is.Zero, "offset is left at the current value");
            Assert.That(MdMenu.TryGetRevealOffset(576f, 0f, Viewport, Content, 0f, out _), Is.False, "row not sized");
            Assert.That(MdMenu.TryGetRevealOffset(576f, Row, 0f, Content, 0f, out _), Is.False, "viewport not sized");
            Assert.That(MdMenu.TryGetRevealOffset(576f, Row, float.NaN, Content, 0f, out _), Is.False);
            Assert.That(MdMenu.TryGetRevealOffset(576f, Row, Viewport, 0f, 0f, out _), Is.False, "content not sized");
            Assert.That(MdMenu.TryGetRevealOffset(576f, Row, Viewport, Content, 150f, out float b), Is.True);
            Assert.That(b, Is.Not.EqualTo(150f), "…and with real numbers it answers");
        }
    }
}
