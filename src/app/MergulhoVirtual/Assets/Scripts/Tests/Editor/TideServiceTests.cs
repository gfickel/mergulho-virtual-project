using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// <see cref="TideService"/> — the two things a user can read wrongly off the
/// tide row: which way the water is going, and whether the reading is current.
///
/// The service is driven through its two internal seams,
/// <c>LoadFromJson</c> and <c>EmitForCurrentHour(now, force)</c>, with a small
/// hand-written table and an explicit clock; EditMode never calls
/// <c>Start</c>/<c>Update</c>, so nothing here reads the real clock or the
/// shipped year of data.
/// </summary>
public class TideServiceTests
{
    static readonly DateTime TableStart = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    const int TableHours = 48;

    GameObject host;
    TideService service;
    List<TideSnapshot> emitted;
    List<string> warnings;

    [SetUp]
    public void SetUp()
    {
        host = new GameObject("TideServices (test)");
        host.SetActive(false);
        service = host.AddComponent<TideService>();
        emitted = new List<TideSnapshot>();
        warnings = new List<string>();
        service.TideChanged += emitted.Add;
        Application.logMessageReceived += OnLog;
    }

    [TearDown]
    public void TearDown()
    {
        Application.logMessageReceived -= OnLog;
        if (host != null) UnityEngine.Object.DestroyImmediate(host);
    }

    void OnLog(string message, string stackTrace, LogType type)
    {
        if (type == LogType.Warning && message.StartsWith("TideService:", StringComparison.Ordinal))
            warnings.Add(message);
    }

    /// <summary>
    /// 48 hourly samples from 2026-03-01T00:00Z. Heights climb all the way to
    /// 13:00 and fall afterwards, so the on-the-hour comparison says "rising"
    /// for the whole 12:00 hour — while the published high is at 12:30.
    /// </summary>
    static string TableJson()
    {
        var heights = new string[TableHours];
        for (int i = 0; i < TableHours; i++)
        {
            float h = i <= 13 ? 1.0f + 0.1f * i : 2.3f - 0.1f * (i - 13);
            heights[i] = h.ToString("0.00", CultureInfo.InvariantCulture);
        }
        return "{\"start_date\":\"2026-03-01\",\"heights_m\":[" + string.Join(",", heights) + "]," +
               "\"events\":[" +
               "{\"utc\":\"2026-03-01T12:30:00Z\",\"h\":2.2,\"k\":\"H\"}," +
               "{\"utc\":\"2026-03-01T18:40:00Z\",\"h\":0.4,\"k\":\"L\"}," +
               "{\"utc\":\"2026-03-02T00:50:00Z\",\"h\":2.1,\"k\":\"H\"}" +
               "]}";
    }

    static DateTime At(int day, int hour, int minute) =>
        new DateTime(2026, 3, day, hour, minute, 0, DateTimeKind.Utc);

    // ---- IsRising: the four cases ------------------------------------------

    [Test]
    public void IsRising_BothEventsKnown_HighFirst_IsRising()
    {
        // The sample comparison is passed as the opposite answer on purpose:
        // with events available it must not be consulted.
        Assert.That(TideService.IsRising(true, At(1, 12, 30), true, At(1, 18, 40), sampleRising: false), Is.True);
    }

    [Test]
    public void IsRising_BothEventsKnown_LowFirst_IsFalling()
    {
        Assert.That(TideService.IsRising(true, At(2, 0, 50), true, At(1, 18, 40), sampleRising: true), Is.False);
    }

    [Test]
    public void IsRising_OnlyOneEventKnown_FollowsItsKind()
    {
        Assert.That(TideService.IsRising(true, At(1, 12, 30), false, DateTime.MinValue, sampleRising: false),
            Is.True, "only a high ahead: heading up to it");
        Assert.That(TideService.IsRising(false, DateTime.MinValue, true, At(1, 18, 40), sampleRising: true),
            Is.False, "only a low ahead: heading down to it");
    }

    [Test]
    public void IsRising_NoEventKnown_FallsBackToTheSampleComparison()
    {
        Assert.That(TideService.IsRising(false, DateTime.MinValue, false, DateTime.MinValue, sampleRising: true), Is.True);
        Assert.That(TideService.IsRising(false, DateTime.MinValue, false, DateTime.MinValue, sampleRising: false), Is.False);
    }

    // ---- Direction across an extremum --------------------------------------

    [Test]
    public void Direction_FlipsAtTheExtremum_NotAtTheEndOfTheHour()
    {
        Assert.That(service.LoadFromJson(TableJson()), Is.True);

        service.EmitForCurrentHour(At(1, 12, 10), force: true);
        Assert.That(service.CurrentTide.valid, Is.True);
        Assert.That(service.CurrentTide.rising, Is.True);
        Assert.That(service.CurrentTide.nextHighAt, Is.EqualTo(At(1, 12, 30)));

        // Four minutes after the high, still inside the 12:00 hour, where the
        // next hourly sample is still higher than this one.
        service.EmitForCurrentHour(At(1, 12, 34), force: false);

        Assert.That(emitted.Count, Is.EqualTo(2), "a passed event re-emits within the same hour");
        Assert.That(service.CurrentTide.rising, Is.False,
            "the water is falling towards the 18:40 low — not rising towards tomorrow's high");
        Assert.That(service.CurrentTide.nextLowAt, Is.EqualTo(At(1, 18, 40)));
        Assert.That(service.CurrentTide.nextHighAt, Is.EqualTo(At(2, 0, 50)));
    }

    [Test]
    public void Direction_AfterTheLastEvent_UsesTheSamples()
    {
        Assert.That(service.LoadFromJson(TableJson()), Is.True);

        // 02:00 on day two: every event is in the past; the samples are falling.
        service.EmitForCurrentHour(At(2, 2, 0), force: true);

        Assert.That(service.CurrentTide.valid, Is.True);
        Assert.That(service.CurrentTide.nextHighAt, Is.EqualTo(DateTime.MinValue));
        Assert.That(service.CurrentTide.nextLowAt, Is.EqualTo(DateTime.MinValue));
        Assert.That(service.CurrentTide.rising, Is.False);
    }

    // ---- End of the table ---------------------------------------------------

    [Test]
    public void ClockPastTheTable_RetractsTheSnapshot_AndWarnsOnce()
    {
        Assert.That(service.LoadFromJson(TableJson()), Is.True);
        DateTime tableEnd = TableStart.AddHours(TableHours);

        service.EmitForCurrentHour(tableEnd.AddMinutes(-30), force: true);
        Assert.That(service.CurrentTide.valid, Is.True);
        Assert.That(emitted.Count, Is.EqualTo(1));

        service.EmitForCurrentHour(tableEnd.AddMinutes(5), force: false);

        Assert.That(service.CurrentTide.valid, Is.False, "the last hour must not stay on screen as if current");
        Assert.That(emitted.Count, Is.EqualTo(2));
        Assert.That(emitted[1].valid, Is.False);
        Assert.That(warnings.Count, Is.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("2026-03-01T00:00Z").And.Contain("2026-03-03T00:00Z"),
            "the warning names the table's range");

        // Every later poll: no second event, no second warning.
        service.EmitForCurrentHour(tableEnd.AddMinutes(6), force: false);
        service.EmitForCurrentHour(tableEnd.AddHours(30), force: false);
        Assert.That(emitted.Count, Is.EqualTo(2));
        Assert.That(warnings.Count, Is.EqualTo(1));
    }

    [Test]
    public void ClockOutsideTheTableFromTheStart_WarnsOnce_AndEmitsNothing()
    {
        Assert.That(service.LoadFromJson(TableJson()), Is.True);

        service.EmitForCurrentHour(TableStart.AddHours(-1), force: true);
        service.EmitForCurrentHour(TableStart.AddMinutes(-30), force: false);

        Assert.That(emitted, Is.Empty, "there was no valid snapshot to retract");
        Assert.That(warnings.Count, Is.EqualTo(1));
    }

    [Test]
    public void ClockBackInsideTheTable_EmitsAgain()
    {
        Assert.That(service.LoadFromJson(TableJson()), Is.True);
        DateTime tableEnd = TableStart.AddHours(TableHours);

        service.EmitForCurrentHour(tableEnd.AddMinutes(-30), force: true);
        service.EmitForCurrentHour(tableEnd.AddMinutes(5), force: false);
        // Same hour as the first emit: the retraction must not leave it "already emitted".
        service.EmitForCurrentHour(tableEnd.AddMinutes(-20), force: false);

        Assert.That(emitted.Count, Is.EqualTo(3));
        Assert.That(service.CurrentTide.valid, Is.True);
    }

    [Test]
    public void TableThatFailedToLoad_DoesNotAlsoWarnAboutItsRange()
    {
        LogAssert.Expect(LogType.Error, new Regex(".*is empty or malformed.*"));
        Assert.That(service.LoadFromJson("{}"), Is.False);

        service.EmitForCurrentHour(At(1, 12, 0), force: true);

        Assert.That(emitted, Is.Empty);
        Assert.That(warnings, Is.Empty, "the load failure already logged an error");
    }
}
