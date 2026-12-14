using System;
using NUnit.Framework;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// <see cref="NoronhaTime"/> — UTC-2, all year, whatever zone the device (or
    /// the machine running this) is in. Every expectation is an absolute
    /// wall-clock value, so a converter that leaned on the local zone would fail
    /// here on any machine that is not itself on island time.
    /// </summary>
    public class NoronhaTimeTests
    {
        [Test]
        public void FromUtc_IsTwoHoursBehindUtc()
        {
            var utc = new DateTime(2026, 12, 13, 14, 40, 0, DateTimeKind.Utc);
            Assert.That(NoronhaTime.FromUtc(utc), Is.EqualTo(new DateTime(2026, 12, 13, 12, 40, 0)));
        }

        [Test]
        public void FromUtc_CrossesMidnightBackwards()
        {
            var utc = new DateTime(2026, 12, 13, 1, 10, 0, DateTimeKind.Utc);
            Assert.That(NoronhaTime.FromUtc(utc), Is.EqualTo(new DateTime(2026, 12, 12, 23, 10, 0)));
        }

        [Test]
        public void FromUtc_HasNoDaylightSaving()
        {
            // Same offset in the southern summer and winter.
            Assert.That(NoronhaTime.FromUtc(new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc)).Hour, Is.EqualTo(10));
            Assert.That(NoronhaTime.FromUtc(new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc)).Hour, Is.EqualTo(10));
        }

        [Test]
        public void FromUtc_ResultKindIsUnspecified()
        {
            // Neither UTC nor device-local: either label would invite a second conversion.
            var result = NoronhaTime.FromUtc(new DateTime(2026, 12, 13, 14, 40, 0, DateTimeKind.Utc));
            Assert.That(result.Kind, Is.EqualTo(DateTimeKind.Unspecified));
        }

        [Test]
        public void FromUtc_UnspecifiedInput_IsTreatedAsUtc()
        {
            var unspecified = new DateTime(2026, 12, 13, 14, 40, 0, DateTimeKind.Unspecified);
            Assert.That(NoronhaTime.FromUtc(unspecified), Is.EqualTo(new DateTime(2026, 12, 13, 12, 40, 0)));
        }

        [Test]
        public void FromUtc_LocalInput_IsConvertedAsAnInstant()
        {
            // The same instant, expressed in this machine's zone, must give the same answer.
            DateTime local = new DateTime(2026, 12, 13, 14, 40, 0, DateTimeKind.Utc).ToLocalTime();
            Assert.That(local.Kind, Is.EqualTo(DateTimeKind.Local));
            Assert.That(NoronhaTime.FromUtc(local), Is.EqualTo(new DateTime(2026, 12, 13, 12, 40, 0)));
        }

        [Test]
        public void FromUtc_MinValue_ClampsInsteadOfThrowing()
        {
            // DateTime.MinValue is the tide data's "no event" sentinel.
            Assert.That(NoronhaTime.FromUtc(DateTime.MinValue), Is.EqualTo(DateTime.MinValue));
            Assert.That(NoronhaTime.FromUtc(DateTime.MinValue.AddHours(1)), Is.EqualTo(DateTime.MinValue));
        }

        [Test]
        public void TideRow_ReadsInIslandTime()
        {
            // The string the Início card shows, through the converter the app wires in.
            var tide = new TideData
            {
                Valid = true,
                Rising = true,
                NextHighAtUtc = new DateTime(2026, 12, 13, 14, 40, 0, DateTimeKind.Utc),
                NextHighM = 2.2f,
            };
            Assert.That(ConditionsFormatter.Tide(tide, NoronhaTime.FromUtc),
                Is.EqualTo("subindo, próxima alta 12:40 (2.2 m)"));
        }
    }
}
