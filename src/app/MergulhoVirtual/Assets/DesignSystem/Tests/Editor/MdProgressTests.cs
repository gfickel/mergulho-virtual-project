using NUnit.Framework;
using UnityEngine.UIElements;

namespace MergulhoVirtual.DesignSystem.Tests
{
    public class MdProgressTests
    {
        // ---- Linear -------------------------------------------------------

        [Test]
        public void Linear_Hierarchy_HasIndicator()
        {
            var progress = new MdLinearProgress();
            Assert.That(progress.Q<VisualElement>(className: MdLinearProgress.IndicatorClassName), Is.Not.Null);
            Assert.That(progress.pickingMode, Is.EqualTo(PickingMode.Ignore), "not interactive");
        }

        [Test]
        public void Linear_Value_ClampsAndSetsIndicatorWidth()
        {
            var progress = new MdLinearProgress { Value = 0.7f };
            var indicator = progress.Q<VisualElement>(className: MdLinearProgress.IndicatorClassName);
            Assert.That(progress.Value, Is.EqualTo(0.7f).Within(1e-5));
            Assert.That(indicator.style.width.value.unit, Is.EqualTo(LengthUnit.Percent));
            Assert.That(indicator.style.width.value.value, Is.EqualTo(70f).Within(1e-3));

            progress.Value = 1.5f;
            Assert.That(progress.Value, Is.EqualTo(1f));
            Assert.That(indicator.style.width.value.value, Is.EqualTo(100f).Within(1e-3));

            progress.Value = -2f;
            Assert.That(progress.Value, Is.Zero);
            Assert.That(indicator.style.width.value.value, Is.Zero);
        }

        [Test]
        public void Linear_Indeterminate_TogglesClassAndRestoresValueOnExit()
        {
            var progress = new MdLinearProgress { Value = 0.4f };
            Assert.That(progress.ClassListContains(MdLinearProgress.IndeterminateClassName), Is.False);

            progress.Indeterminate = true;
            Assert.That(progress.ClassListContains(MdLinearProgress.IndeterminateClassName));

            progress.Indeterminate = false;
            Assert.That(progress.ClassListContains(MdLinearProgress.IndeterminateClassName), Is.False);
            var indicator = progress.Q<VisualElement>(className: MdLinearProgress.IndicatorClassName);
            Assert.That(indicator.style.width.value.value, Is.EqualTo(40f).Within(1e-3),
                "leaving indeterminate re-applies the determinate value");
        }

        // ---- Circular -----------------------------------------------------

        [Test]
        public void Circular_Hierarchy_HasTrackUnderIndicator()
        {
            var progress = new MdCircularProgress();
            var track = progress.Q<VisualElement>(className: MdCircularProgress.TrackClassName);
            var indicator = progress.Q<VisualElement>(className: MdCircularProgress.IndicatorClassName);
            Assert.That(track, Is.Not.Null);
            Assert.That(indicator, Is.Not.Null);
            Assert.That(progress.IndexOf(track), Is.LessThan(progress.IndexOf(indicator)),
                "track renders under the indicator");
            Assert.That(progress.pickingMode, Is.EqualTo(PickingMode.Ignore), "not interactive");
        }

        [Test]
        public void Circular_Value_ClampsAndSetsSweep()
        {
            var progress = new MdCircularProgress { Value = 0.25f };
            var indicator = (MdCircularProgress.Arc)progress.Q<VisualElement>(
                className: MdCircularProgress.IndicatorClassName);
            Assert.That(indicator.SweepAngle, Is.EqualTo(90f).Within(1e-3));

            progress.Value = 2f;
            Assert.That(progress.Value, Is.EqualTo(1f));
            Assert.That(indicator.SweepAngle, Is.EqualTo(360f).Within(1e-3));

            progress.Value = -1f;
            Assert.That(indicator.SweepAngle, Is.Zero);
        }

        [Test]
        public void Circular_Track_IsFullCircle()
        {
            var progress = new MdCircularProgress();
            var track = (MdCircularProgress.Arc)progress.Q<VisualElement>(
                className: MdCircularProgress.TrackClassName);
            Assert.That(track.SweepAngle, Is.EqualTo(360f));
        }

        [Test]
        public void Circular_Indeterminate_TogglesClassAndRestoresValueOnExit()
        {
            var progress = new MdCircularProgress { Value = 0.5f };
            progress.Indeterminate = true;
            Assert.That(progress.ClassListContains(MdCircularProgress.IndeterminateClassName));

            progress.Indeterminate = false;
            var indicator = (MdCircularProgress.Arc)progress.Q<VisualElement>(
                className: MdCircularProgress.IndicatorClassName);
            Assert.That(indicator.SweepAngle, Is.EqualTo(180f).Within(1e-3),
                "leaving indeterminate re-applies the determinate value");
        }

        // ---- Animation cadence ----------------------------------------------

        const string WhyOne =
            "The indeterminate animation is advanced from schedule.Execute(...).Every(n), " +
            "whose gate has no phase accumulator — it restarts its clock on each actual " +
            "fire — so a 16 ms interval is satisfied only in whole frames: at 90 Hz the " +
            "11.1 ms frame is 'too early' and the indicator advances every SECOND frame, " +
            "i.e. 45 Hz, on exactly the phones the app pins to their 90 Hz panel rate. " +
            "1 ms fires on every panel tick at any refresh rate; the tick is driven by " +
            "elapsed time, so the animation's speed does not change. Same reasoning as " +
            "MdMenu.CreateItemScroll and AppScrollView.";

        [Test]
        public void AnimationInterval_IsOneMs_SoNo90HzFrameIsEverTooEarlyToAdvanceIt()
        {
            Assert.That(MdLinearProgress.AnimIntervalMs, Is.EqualTo(1L), "linear. " + WhyOne);
            Assert.That(MdCircularProgress.AnimIntervalMs, Is.EqualTo(1L), "circular. " + WhyOne);
        }

        /// <summary>A tick <paramref name="ms"/> long, as the scheduler would hand it over.</summary>
        static TimerState Tick(long ms) => new TimerState { start = 1000, now = 1000 + ms };

        static MdCircularProgress.Arc IndicatorOf(MdCircularProgress progress) =>
            (MdCircularProgress.Arc)progress.Q<VisualElement>(className: MdCircularProgress.IndicatorClassName);

        [Test]
        public void Circular_Tick_AdvancesByElapsedTime_NotByTickCount()
        {
            // The property that makes the 1 ms interval safe: one 100 ms tick and ten
            // 10 ms ticks land the arc in the same place.
            var once = new MdCircularProgress { Indeterminate = true };
            var many = new MdCircularProgress { Indeterminate = true };

            once.OnAnimTick(Tick(100));
            for (int i = 0; i < 10; i++) many.OnAnimTick(Tick(10));

            Assert.That(IndicatorOf(many).StartAngle, Is.EqualTo(IndicatorOf(once).StartAngle).Within(1e-2));
            Assert.That(IndicatorOf(many).SweepAngle, Is.EqualTo(IndicatorOf(once).SweepAngle).Within(1e-2));
            Assert.That(IndicatorOf(once).StartAngle, Is.Not.EqualTo(-90f), "and it did move");
        }

        /// <summary>
        /// The video cards on Espécie and Conteúdo keep an indeterminate spinner in the
        /// tree with <c>display: none</c> for most of its life. A hidden spinner must not
        /// go on repainting every frame — and now that it ticks every frame rather than
        /// every 16 ms, that matters more, not less.
        /// </summary>
        [Test]
        public void Circular_Tick_DoesNothingWhileTheElementIsNotDisplayed()
        {
            var progress = new MdCircularProgress { Indeterminate = true };
            var indicator = IndicatorOf(progress);
            float startBefore = indicator.StartAngle;
            float sweepBefore = indicator.SweepAngle;

            progress.style.display = DisplayStyle.None;
            progress.OnAnimTick(Tick(100));

            Assert.That(indicator.StartAngle, Is.EqualTo(startBefore), "hidden: the arc is not advanced");
            Assert.That(indicator.SweepAngle, Is.EqualTo(sweepBefore));

            progress.style.display = DisplayStyle.Flex;
            progress.OnAnimTick(Tick(100));

            Assert.That(indicator.StartAngle, Is.Not.EqualTo(startBefore), "shown again: it animates");
        }

        [Test]
        public void Linear_Tick_DoesNothingWhileTheElementIsNotDisplayed()
        {
            var progress = new MdLinearProgress { Indeterminate = true };
            var indicator = progress.Q<VisualElement>(className: MdLinearProgress.IndicatorClassName);
            float widthBefore = indicator.style.width.value.value;

            progress.style.display = DisplayStyle.None;
            progress.OnAnimTick(Tick(300));
            Assert.That(indicator.style.width.value.value, Is.EqualTo(widthBefore), "hidden: no style writes");

            progress.style.display = DisplayStyle.Flex;
            progress.OnAnimTick(Tick(300));
            Assert.That(indicator.style.width.value.value, Is.Not.EqualTo(widthBefore), "shown again: it sweeps");
        }
    }
}
