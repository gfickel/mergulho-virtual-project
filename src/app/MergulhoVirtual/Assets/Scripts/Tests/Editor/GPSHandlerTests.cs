using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// <see cref="GPSHandler"/>'s manual beach override, the only part of it that
/// runs without a location service. EditMode never calls <c>Start</c>, so
/// <c>gpsOk</c> is whatever the test sets — which is exactly the variable the
/// "Automático (GPS)" bug turned on.
/// </summary>
public class GPSHandlerTests
{
    GameObject host;
    GPSHandler gps;
    List<string> places;

    [SetUp]
    public void SetUp()
    {
        // Inactive, so neither Start (a coroutine that touches the debug label)
        // nor Update can run.
        host = new GameObject("LocationServices (test)");
        host.SetActive(false);
        gps = host.AddComponent<GPSHandler>();
        places = new List<string>();
        gps.PlaceChanged += places.Add;
    }

    [TearDown]
    public void TearDown()
    {
        if (host != null) Object.DestroyImmediate(host);
    }

    [Test]
    public void ClearOverride_WithoutAFix_BecomesNoBeach()
    {
        gps.gpsOk = false;
        gps.SetBeachOverride("Praia do Sancho");
        Assert.That(gps.CurrentPlaceName, Is.EqualTo("Praia do Sancho"));

        gps.ClearBeachOverride();

        Assert.That(gps.CurrentPlaceName, Is.Null,
            "with no fix nothing would ever replace the manual beach");
        Assert.That(places, Is.EqualTo(new[] { "Praia do Sancho", null }));
    }

    [Test]
    public void ClearOverride_WithAFix_LeavesThePlaceForTheNextUpdate()
    {
        gps.gpsOk = true;
        gps.SetBeachOverride("Praia do Sancho");

        gps.ClearBeachOverride();

        // Unchanged behaviour: Update() re-resolves from the fix on the next
        // frame; clearing must not flash "no beach" in between.
        Assert.That(gps.CurrentPlaceName, Is.EqualTo("Praia do Sancho"));
        Assert.That(places, Is.EqualTo(new[] { "Praia do Sancho" }));
    }

    [Test]
    public void ClearOverride_WithoutAFix_ThenANewOverride_IsReportedAgain()
    {
        gps.gpsOk = false;
        gps.SetBeachOverride("Praia do Sancho");
        gps.ClearBeachOverride();

        // The same beach picked again must be a change, not deduplicated away.
        gps.SetBeachOverride("Praia do Sancho");

        Assert.That(gps.CurrentPlaceName, Is.EqualTo("Praia do Sancho"));
        Assert.That(places, Is.EqualTo(new[] { "Praia do Sancho", null, "Praia do Sancho" }));
    }
}
