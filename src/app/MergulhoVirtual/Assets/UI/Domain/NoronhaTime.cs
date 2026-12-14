using System;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// Fernando de Noronha wall-clock time, for the things that are island-local
    /// by nature — tide times above all.
    ///
    /// <para><b>Why not the device's zone.</b> The ViewModels' default converter is
    /// <c>d =&gt; d.ToLocalTime()</c>, i.e. the PHONE's zone. A phone still on
    /// Brasília time — someone planning from the mainland, or one that did not
    /// switch on arrival — therefore showed every tide time an hour early, with
    /// nothing on screen saying which zone it was. A tide table is read against the
    /// clock on the island; the composition root passes this converter to the
    /// ViewModels that render one.</para>
    ///
    /// <para><b>A fixed offset is exact, not an approximation.</b> The archipelago is
    /// UTC-2 all year with no daylight saving, so there is no rule to look up and no
    /// dependency on the device carrying the "America/Noronha" tz entry.</para>
    ///
    /// <para>NOT for timestamps of the user's own actions ("Hoje, 9:32" on a
    /// sighting report): those are correctly the phone's clock.</para>
    /// </summary>
    public static class NoronhaTime
    {
        /// <summary>UTC-2, all year.</summary>
        public static readonly TimeSpan UtcOffset = TimeSpan.FromHours(-2);

        /// <summary>
        /// The island wall-clock time of the instant <paramref name="utc"/>.
        ///
        /// <para>The result's <see cref="DateTime.Kind"/> is
        /// <see cref="DateTimeKind.Unspecified"/> on purpose: it is neither UTC nor
        /// the device's local time, and either label would invite a second,
        /// wrong conversion downstream.</para>
        ///
        /// <para>Input kinds: <c>Utc</c> is taken as is. <c>Unspecified</c> is
        /// treated as UTC — that is the contract of every field this is fed
        /// (<c>NextHighAtUtc</c>, <c>WindowStartUtc</c>…), and it is also what the
        /// <c>ToLocalTime()</c> this replaces assumes. <c>Local</c> is a real instant
        /// in the device's zone, so it is converted to UTC first rather than having
        /// its digits reinterpreted.</para>
        ///
        /// <para>Never throws: an instant within two hours of
        /// <see cref="DateTime.MinValue"/> (the "no event" sentinel) clamps to
        /// MinValue instead of underflowing, as <c>ToLocalTime()</c> does.</para>
        /// </summary>
        public static DateTime FromUtc(DateTime utc)
        {
            if (utc.Kind == DateTimeKind.Local) utc = utc.ToUniversalTime();

            long ticks = utc.Ticks + UtcOffset.Ticks;
            if (ticks < DateTime.MinValue.Ticks) ticks = DateTime.MinValue.Ticks;
            return new DateTime(ticks, DateTimeKind.Unspecified);
        }
    }
}
