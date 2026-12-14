using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI; // Required for Button component
using UnityEngine.Android;

using TMPro;
using System;

public class GPSHandler : MonoBehaviour
{
    public TextMeshProUGUI debugTxt;

    [Tooltip("Resolve to a beach when the GPS point is within this many meters of the " +
             "beach outline (0 if standing inside it). Larger = more forgiving of GPS " +
             "drift and coastline imprecision, but more likely to name an adjacent beach.")]
    [SerializeField] float beachBufferMeters = 50f;

    public bool gpsOk = false;

    public string CurrentPlaceName { get; private set; }
    public event Action<string> PlaceChanged;

    GPSLocation currLoc = new GPSLocation();
    string overrideBeach;
    string lastEmittedPlace;

    // Timestamp of the fix Update() last resolved. Seeded below zero so the
    // first pass always runs, including under the constant-timestamp stub.
    double lastFixTimestamp = -1.0;

    // Set by SetBeachOverride/ClearBeachOverride so the next Update() does its
    // pass once even though no new fix has arrived.
    bool placeDirty;

    // Next Time.unscaledTime at which Update() may read Input.location.status
    // while waiting for a late fix — see PollForLateFix.
    float nextLocationStatusCheck;

    // Set once Start() has made its own Input.location.Start() call, so the
    // focus handler below can only ever RE-start the service, never race Start().
    bool locationStartAttempted;


    // Start is called once before the first execution of Update after the MonoBehaviour is created
    IEnumerator Start()
    {
       if (!Input.location.isEnabledByUser)
       {
           Debug.Log("Location not enabled on device");
           debugTxt.text = "Location not enabled on device";
       }

       #if UNITY_ANDROID
       if (!Permission.HasUserAuthorizedPermission(Permission.FineLocation))
        {
            Permission.RequestUserPermission(Permission.FineLocation);
            Permission.RequestUserPermission(Permission.CoarseLocation);
        }
        #endif
       Input.location.Start();
       locationStartAttempted = true;

       int maxWait = 20;

       while (Input.location.status == LocationServiceStatus.Initializing && maxWait > 0)
       {
           yield return new WaitForSeconds(1);
           maxWait--;
       }

       if (maxWait < 1)
       {
           Debug.Log("Timed out");
           debugTxt.text += "\nTimed Out";
           yield break;
       }

       if (Input.location.status == LocationServiceStatus.Failed)
       {
           Debug.LogError("Unable to determine device location");
           debugTxt.text += "\nUnable to determine device location";
           yield break;
       }
       else
       {
           currLoc = GetLocation();
           Debug.Log("Location " + currLoc.latitude + " " + currLoc.longitude);
           debugTxt.text += "\nLat:" + currLoc.latitude + "\nLon:" + currLoc.longitude;
           gpsOk = true;

       }

    }

    GPSLocation GetLocation()
    {
    // Stubbed coordinate, arguments are (longitude, latitude) — lon->x, lat->y is the
    // project-wide convention (ReverseGeocoding, places.json). Do not swap them.
    // (-3.85, -32.44) sits inside Praia da Cacimba do Padre's OSM outline, so the app
    // boots into a real beach instead of the null-beach state.
    // UNITY_STANDALONE is included for the Windows review build: there Input.location
    // never leaves Initializing, so Start() burns its 20 s timeout, gpsOk stays false
    // and CurrentPlaceName is null. That is a supported state, but not the one a
    // designer reviewing the screens should land in.
    #if UNITY_EDITOR || UNITY_STANDALONE
        return new GPSLocation(-32.44f, -3.85f);
    #else
        return new GPSLocation(Input.location.lastData.longitude, Input.location.lastData.latitude);
    #endif
    }

    // Timestamp of the fix GetLocation() would return, so Update() can skip the
    // whole geocode + label pass on the frames where it has not refreshed.
    // Stubbed on the same platforms GetLocation() stubs: there Input.location is
    // never running, and a constant 0 against the -1 seed resolves the place
    // exactly once at startup, which is what the editor needs.
    double FixTimestamp()
    {
    #if UNITY_EDITOR || UNITY_STANDALONE
        return 0.0;
    #else
        return Input.location.lastData.timestamp;
    #endif
    }


    // True where Input.location is the real source of fixes; false on exactly the
    // platforms GetLocation()/FixTimestamp() stub. A property rather than a
    // second #if around its callers, so the device-only recovery code below is
    // still compiled (though never run) by the editor and the EditMode suite.
    static bool UsesRealLocationService
    {
        get
        {
        #if UNITY_EDITOR || UNITY_STANDALONE
            return false;
        #else
            return true;
        #endif
        }
    }

    static bool LocationPermissionGranted()
    {
    #if UNITY_ANDROID
        // Either is enough for Input.location to deliver fixes; Start() asks for both.
        return Permission.HasUserAuthorizedPermission(Permission.FineLocation)
            || Permission.HasUserAuthorizedPermission(Permission.CoarseLocation);
    #else
        return Input.location.isEnabledByUser;
    #endif
    }

    // Start() waits 20 s for the first fix and then gives up, and it was the only
    // writer of gpsOk — so a cold fix that took 25 s (routine on a beach with no
    // mobile data) left the app with no beach until it was killed and relaunched,
    // although the fix arrived seconds later. The service keeps initializing
    // after that coroutine ends; this notices when it gets there, and Update()'s
    // ordinary resolve pass takes over from the next line on.
    // Once a second is plenty for a transition that happens once per session.
    void PollForLateFix()
    {
        if (Time.unscaledTime < nextLocationStatusCheck) return;
        nextLocationStatusCheck = Time.unscaledTime + 1f;

        if (Input.location.status != LocationServiceStatus.Running) return;
        gpsOk = true;
        Debug.Log("GPSHandler: location service is running (after Start() stopped waiting).");
    }

    // Covers the two ways the service can be dead by the time the user has done
    // their part, both of which end with focus returning to the app:
    //  - first launch: Start() calls Input.location.Start() on the line after the
    //    permission request, i.e. while the dialog is still up, so that call can
    //    fail for lack of the permission the user is about to grant;
    //  - location was off (or denied) and the user fixed it in system settings.
    // Only a Stopped/Failed service is restarted — never one that is Initializing
    // or Running — and gpsOk is left to PollForLateFix, which sees it reach Running.
    void OnApplicationFocus(bool hasFocus)
    {
        if (!hasFocus || !UsesRealLocationService || !locationStartAttempted) return;
        if (!LocationPermissionGranted()) return;

        LocationServiceStatus status = Input.location.status;
        if (status != LocationServiceStatus.Stopped && status != LocationServiceStatus.Failed) return;

        Debug.Log("GPSHandler: restarting the location service on focus (was " + status + ").");
        Input.location.Start();
    }

    // Update is called once per frame
    void Update()
    {
        if (!gpsOk && UsesRealLocationService) PollForLateFix();

        if (overrideBeach != null)
        {
            if (placeDirty)
            {
                placeDirty = false;
                if (debugTxt != null) debugTxt.text = "\nLocal: " + overrideBeach + " (manual)";
            }
            return;
        }

        if (gpsOk)
        {
            // Input.location.lastData only refreshes at ~1 Hz, so on every frame
            // in between the geocode (17 polygons, 458 edges, a sqrt per edge)
            // and the debug string recomputed an identical answer and threw it
            // away. placeDirty forces one pass when the override is cleared, so
            // that still takes effect on the next frame rather than the next fix.
            double timestamp = FixTimestamp();
            if (!placeDirty && timestamp <= lastFixTimestamp) return;
            placeDirty = false;
            lastFixTimestamp = timestamp;

            GPSLocation location = GetLocation();
            string placeName = ReverseGeocoding.GetPlaceName(new Vector2(location.longitude, location.latitude), beachBufferMeters);
            debugTxt.text = "\nLat: " + location.latitude + "\nLon: " + location.longitude + "\nLocal: " + placeName;

            currLoc = location;
            UpdatePlace(placeName);
        }

    }

    public void SetBeachOverride(string beachName)
    {
        overrideBeach = beachName;
        placeDirty = true; // repaint the debug label on the next frame
        UpdatePlace(beachName);
    }

    public void ClearBeachOverride()
    {
        overrideBeach = null;
        // Next Update will re-emit from GPS if the resolved beach differs;
        // placeDirty is what makes that the next *frame* rather than the next
        // fix (up to a second away, and never arriving under the editor stub).
        placeDirty = true;

        // Update() only re-resolves while there is a fix. Without one — location
        // denied or timed out, which is exactly when a beach gets picked by hand
        // — nothing would ever replace the manual beach, and the selector would
        // say "Automático (GPS)" over a place that is no longer anyone's answer.
        // No fix and no override is the supported "no beach" state, so say so now.
        // (placeDirty stays set; it is consumed by the first pass if a fix arrives.)
        if (!gpsOk)
        {
            if (debugTxt != null) debugTxt.text = "\nLocal: (sem GPS)";
            UpdatePlace(null);
        }
    }

    void UpdatePlace(string placeName)
    {
        if (placeName == lastEmittedPlace) return;
        lastEmittedPlace = placeName;
        CurrentPlaceName = placeName;
        Diag.Event("beach", "beach", placeName ?? "", "manual", overrideBeach != null);
        PlaceChanged?.Invoke(placeName);
    }

    /// <summary>
    /// The most recent location fix, for read-only consumers (the diagnostics
    /// recorder's <c>stat</c> line). False until the location service has
    /// delivered one. Never starts the service or asks for a permission — it only
    /// reports what <see cref="Start"/> already obtained. Under the editor /
    /// standalone stub it returns the stub coordinate with accuracy 0.
    /// </summary>
    public bool TryGetLastFix(out double latitude, out double longitude, out float accuracyMeters)
    {
        latitude = 0;
        longitude = 0;
        accuracyMeters = 0;
        if (!gpsOk) return false;

    #if UNITY_EDITOR || UNITY_STANDALONE
        GPSLocation stub = GetLocation();
        latitude = stub.latitude;
        longitude = stub.longitude;
        return true;
    #else
        if (Input.location.status != LocationServiceStatus.Running) return false;
        LocationInfo fix = Input.location.lastData;
        latitude = fix.latitude;
        longitude = fix.longitude;
        accuracyMeters = fix.horizontalAccuracy;
        return true;
    #endif
    }
}

public class GPSLocation
{
    public float longitude;
    public float latitude;

    public GPSLocation()
    {
        longitude = 0;
        latitude = 0;
    }

    public GPSLocation(float longitude, float latitude)
    {
        this.longitude = longitude;
        this.latitude = latitude;
    }

    public string getLocData()
    {
        return "Lat: " + latitude + "\nLon: " + longitude;
    }

}
