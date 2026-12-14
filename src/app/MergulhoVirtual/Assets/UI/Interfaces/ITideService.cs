using System;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// Tide state derived from the DHN table. Mirror of Assembly-CSharp's
    /// TideSnapshot, kept engine-free for ViewModel tests.
    /// </summary>
    public struct TideData
    {
        public bool Valid;
        public float CurrentHeightM;

        /// <summary>True while the tide is heading for its next HIGH: decided from the
        /// published extrema (the next high comes before the next low), not from two
        /// hourly samples, which disagreed with the next event for the rest of the hour
        /// after every extremum.</summary>
        public bool Rising;

        /// <summary>Next DHN high-tide event (UTC); DateTime.MinValue = unknown.</summary>
        public DateTime NextHighAtUtc;
        public float NextHighM;

        /// <summary>Next DHN low-tide event (UTC); DateTime.MinValue = unknown.</summary>
        public DateTime NextLowAtUtc;
        public float NextLowM;

        /// <summary>Exactly 24 hourly heights starting at WindowStartUtc (sparkline window).</summary>
        public float[] Next24hHeights;
        public DateTime WindowStartUtc;
    }

    public interface ITideService
    {
        /// <summary>Latest tide state; Valid == false when tide data is unavailable.</summary>
        TideData Current { get; }

        event Action<TideData> Changed;
    }
}
