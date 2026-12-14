using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// <see cref="ConditionsService"/> — the parts that can be reached without a
/// network: which hour of an Open-Meteo response is "now", and what the service
/// holds the moment the active beach changes.
///
/// The beach-change tests go through <c>ShowCachedOrClear</c>, the state
/// transition <c>OnPlaceChanged</c> delegates to, rather than through
/// <c>OnPlaceChanged</c> itself: that one starts the fetch coroutine, whose first
/// step sends two real requests. So what is pinned here is the transition, and
/// the fact that <c>OnPlaceChanged</c> calls it is covered by reading.
/// </summary>
public class ConditionsServiceTests
{
    // ---- CurrentHourIndex ---------------------------------------------------

    /// <summary>The 24 labels Open-Meteo returns for one day with timezone=GMT.</summary>
    static string[] HourLabels()
    {
        var labels = new string[24];
        for (int h = 0; h < 24; h++) labels[h] = "2026-12-13T" + h.ToString("00") + ":00";
        return labels;
    }

    [Test]
    public void CurrentHourIndex_MatchesUtcLabelsAgainstUtcNow()
    {
        // Passes on a machine in any time zone: neither side is ever read as local.
        var now = new DateTime(2026, 12, 13, 15, 20, 0, DateTimeKind.Utc);
        Assert.That(ConditionsService.CurrentHourIndex(HourLabels(), now), Is.EqualTo(15));
    }

    [Test]
    public void CurrentHourIndex_PicksTheNearestLabel()
    {
        Assert.That(ConditionsService.CurrentHourIndex(
            HourLabels(), new DateTime(2026, 12, 13, 15, 40, 0, DateTimeKind.Utc)), Is.EqualTo(16));
        Assert.That(ConditionsService.CurrentHourIndex(
            HourLabels(), new DateTime(2026, 12, 13, 0, 5, 0, DateTimeKind.Utc)), Is.EqualTo(0));
        // Past the last label there is no later one to be nearer to.
        Assert.That(ConditionsService.CurrentHourIndex(
            HourLabels(), new DateTime(2026, 12, 13, 23, 50, 0, DateTimeKind.Utc)), Is.EqualTo(23));
    }

    [Test]
    public void CurrentHourIndex_ALocalNowIsConvertedNotReinterpreted()
    {
        // The same instant, expressed in whatever zone this machine is in.
        DateTime localNow = new DateTime(2026, 12, 13, 15, 20, 0, DateTimeKind.Utc).ToLocalTime();
        Assert.That(ConditionsService.CurrentHourIndex(HourLabels(), localNow), Is.EqualTo(15));
    }

    [Test]
    public void CurrentHourIndex_NoUsableLabels_IsMinusOne()
    {
        var now = new DateTime(2026, 12, 13, 15, 20, 0, DateTimeKind.Utc);
        Assert.That(ConditionsService.CurrentHourIndex(null, now), Is.EqualTo(-1));
        Assert.That(ConditionsService.CurrentHourIndex(new string[0], now), Is.EqualTo(-1));
        Assert.That(ConditionsService.CurrentHourIndex(new[] { "not a time", "" }, now), Is.EqualTo(-1));
    }

    [Test]
    public void CurrentHourIndex_SkipsUnparseableLabels()
    {
        var now = new DateTime(2026, 12, 13, 15, 20, 0, DateTimeKind.Utc);
        var labels = new[] { "garbage", "2026-12-13T14:00", "2026-12-13T15:00", "2026-12-13T16:00" };
        Assert.That(ConditionsService.CurrentHourIndex(labels, now), Is.EqualTo(2));
    }

    // ---- Beach change -------------------------------------------------------

    GameObject host;
    ConditionsService service;
    List<ConditionsSnapshot> conditionsEvents;
    int fetchStateEvents;

    [SetUp]
    public void SetUp()
    {
        // Inactive, so no lifecycle method can run and start a fetch.
        host = new GameObject("ConditionsServices (test)");
        host.SetActive(false);
        service = host.AddComponent<ConditionsService>();
        conditionsEvents = new List<ConditionsSnapshot>();
        fetchStateEvents = 0;
        service.ConditionsChanged += conditionsEvents.Add;
        service.FetchStateChanged += () => fetchStateEvents++;
    }

    [TearDown]
    public void TearDown()
    {
        if (host != null) UnityEngine.Object.DestroyImmediate(host);
    }

    static ConditionsSnapshot Snapshot(string beach) => new ConditionsSnapshot
    {
        beachName = beach,
        fetchedAtTicksUtc = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc).Ticks,
        hasWaveHeight = true,
        waveHeightM = 1.2f,
    };

    [Test]
    public void BeachChange_WithACachedSnapshot_ShowsIt()
    {
        var sancho = Snapshot("Praia do Sancho");

        service.ShowCachedOrClear(sancho);

        Assert.That(service.CurrentConditions, Is.SameAs(sancho));
        Assert.That(conditionsEvents, Is.EqualTo(new[] { sancho }));
    }

    [Test]
    public void BeachChange_WithNothingCached_ClearsThePreviousBeach_AndNotifies()
    {
        service.ShowCachedOrClear(Snapshot("Praia do Sancho"));
        conditionsEvents.Clear();

        service.ShowCachedOrClear(null);

        Assert.That(service.CurrentConditions, Is.Null,
            "the previous beach's conditions must not stay up under the new one");
        Assert.That(conditionsEvents.Count, Is.EqualTo(1));
        Assert.That(conditionsEvents[0], Is.Null);
    }

    [Test]
    public void BeachChange_DoesNotCarryThePreviousBeachsFailure()
    {
        service.ShowCachedOrClear(Snapshot("Praia do Sancho"));
        service.SetFetchState(false, true);
        Assert.That(service.LastFetchFailed, Is.True);

        // What a consumer would see at each notification: null + failed is the
        // pair it renders as an error, and it must never be exposed here.
        bool sawNullWithFailure = false;
        Action check = () =>
        {
            if (service.CurrentConditions == null && service.LastFetchFailed) sawNullWithFailure = true;
        };
        service.FetchStateChanged += check;
        service.ConditionsChanged += _ => check();
        fetchStateEvents = 0;

        service.ShowCachedOrClear(null);

        Assert.That(service.LastFetchFailed, Is.False);
        Assert.That(service.IsFetching, Is.False);
        Assert.That(fetchStateEvents, Is.EqualTo(1));
        Assert.That(sawNullWithFailure, Is.False);
    }

    [Test]
    public void NothingBefore_NothingNow_IsNotAnnounced()
    {
        service.ShowCachedOrClear(null);

        Assert.That(service.CurrentConditions, Is.Null);
        Assert.That(conditionsEvents, Is.Empty);
        Assert.That(fetchStateEvents, Is.EqualTo(0));
    }
}
