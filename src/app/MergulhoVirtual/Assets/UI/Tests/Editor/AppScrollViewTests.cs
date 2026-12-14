using NUnit.Framework;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// <see cref="AppScrollView"/> exists for two one-line fixes, and both read as
    /// tidy-up bait to anyone who meets them without the reason. These tests name
    /// what regresses if either line goes, so the failure explains itself.
    /// </summary>
    public class AppScrollViewTests
    {
        static readonly ScrollViewMode[] AllModes =
        {
            ScrollViewMode.Vertical,
            ScrollViewMode.Horizontal,
            ScrollViewMode.VerticalAndHorizontal,
        };

        const string WhyOne =
            "The fling is advanced from a scheduled callback whose gate has no phase " +
            "accumulator — it restarts its clock on each actual fire — so a 16 ms interval " +
            "is satisfied in whole frames: at 90 Hz the 11.1 ms frame is 'too early' and " +
            "the fling advances every SECOND frame, i.e. 45 Hz, on exactly the phones " +
            "ScreenManager pins to their 90 Hz panel rate. 1 ms fires on every panel tick " +
            "at any refresh rate and costs nothing idle (the animation self-pauses at zero " +
            "velocity), so this must stay 1.";

        [Test]
        public void FlingInterval_IsOneMs_SoNo90HzFrameIsEverTooEarlyToAdvanceTheFling()
        {
            Assert.That(new AppScrollView().elasticAnimationIntervalMs, Is.EqualTo(1L),
                "parameterless constructor. " + WhyOne);

            foreach (var mode in AllModes)
            {
                Assert.That(new AppScrollView(mode).elasticAnimationIntervalMs, Is.EqualTo(1L),
                    $"AppScrollView({mode}). " + WhyOne);
            }
        }

        [Test]
        public void StockScrollView_StillDefaultsToSixteenMs_WhichIsTheDefectBeingOverridden()
        {
            // The premise of the override, pinned: if a Unity upgrade ever fixes the
            // cadence upstream this fails, and the override can be reconsidered rather
            // than carried forever on a stale reading of the engine.
            Assert.That(new ScrollView().elasticAnimationIntervalMs, Is.EqualTo(16L),
                "UnityEngine.UIElements.ScrollView's own default");
        }

        [Test]
        public void OnlyTheFlingCadenceIsChanged_NotTheDecelerationLaw()
        {
            // The deceleration law is time-correct as shipped; changing any of these is a
            // separate by-feel decision. Compared against a stock ScrollView rather than
            // literals so a Unity default change does not read as a regression here.
            var stock = new ScrollView();
            var app = new AppScrollView();

            Assert.That(app.scrollDecelerationRate, Is.EqualTo(stock.scrollDecelerationRate));
            Assert.That(app.elasticity, Is.EqualTo(stock.elasticity));
            Assert.That(app.touchScrollBehavior, Is.EqualTo(stock.touchScrollBehavior));
            Assert.That(app.nestedInteractionKind, Is.EqualTo(stock.nestedInteractionKind));
        }

        [Test]
        public void ScrollersAreHiddenOnEveryConstructor_BecauseUssCannotReachAnInlineStyle()
        {
            // The other reason this subclass exists: ScrollView writes the scrollers'
            // `display` as an INLINE style every layout pass, which beats any stylesheet.
            var parameterless = new AppScrollView();
            Assert.That(parameterless.verticalScrollerVisibility, Is.EqualTo(ScrollerVisibility.Hidden));
            Assert.That(parameterless.horizontalScrollerVisibility, Is.EqualTo(ScrollerVisibility.Hidden));
            Assert.That(parameterless.mode, Is.EqualTo(ScrollViewMode.Vertical),
                "the parameterless constructor is the vertical one");

            foreach (var mode in AllModes)
            {
                var view = new AppScrollView(mode);
                Assert.That(view.verticalScrollerVisibility, Is.EqualTo(ScrollerVisibility.Hidden), mode.ToString());
                Assert.That(view.horizontalScrollerVisibility, Is.EqualTo(ScrollerVisibility.Hidden), mode.ToString());
                Assert.That(view.mode, Is.EqualTo(mode));
            }
        }
    }
}
