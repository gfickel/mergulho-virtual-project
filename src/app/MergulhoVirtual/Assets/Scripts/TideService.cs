using System;
using System.Globalization;
using UnityEngine;

[Serializable]
public struct TideSnapshot
{
    public float currentHeightM;
    public bool rising;            // true while heading for the next HIGH — see TideService.IsRising
    public DateTime nextHighAt;
    public float nextHighM;
    public DateTime nextLowAt;
    public float nextLowM;
    public float[] next24hHeights; // exactly 24 floats — sparkline window
    public DateTime windowStart;   // anchor for next24hHeights[0]
    public bool valid;
}

public class TideService : MonoBehaviour
{
    [SerializeField] string resourceName = "tides_noronha";
    [SerializeField] float pollIntervalSeconds = 60f;

    public TideSnapshot CurrentTide { get; private set; }
    public event Action<TideSnapshot> TideChanged;

    TidesData data;
    DateTime startUtc;
    int lastEmittedHourIdx = -1;
    float pollTimer;

    // The "clock is outside the table" warning is logged once per session, not
    // on every poll for as long as the condition lasts.
    bool warnedOutsideTable;

    void Start()
    {
        if (!Load()) return;
        EmitForCurrentHour(DateTime.UtcNow, force: true);
    }

    void Update()
    {
        if (data == null) return;
        pollTimer += Time.unscaledDeltaTime;
        if (pollTimer < pollIntervalSeconds) return;
        pollTimer = 0f;
        EmitForCurrentHour(DateTime.UtcNow, force: false);
    }

    bool Load()
    {
        var asset = Resources.Load<TextAsset>(resourceName);
        if (asset == null)
        {
            Debug.LogWarning(
                $"TideService: Resources/{resourceName}.json not found. " +
                "Run tools/parse_dhn_tide_table.py then tools/build_app_tides.py " +
                "to produce it. Tide data will be unavailable until then.");
            return false;
        }

        return LoadFromJson(asset.text);
    }

    // Split from Load() so an EditMode test can feed a small hand-written table
    // instead of the shipped year.
    internal bool LoadFromJson(string json)
    {
        try
        {
            data = JsonUtility.FromJson<TidesData>(json);
        }
        catch (Exception e)
        {
            Debug.LogError($"TideService: failed to parse {resourceName}.json — {e.Message}");
            return false;
        }

        if (data == null || data.heights_m == null || data.heights_m.Length == 0)
        {
            Debug.LogError($"TideService: {resourceName}.json is empty or malformed.");
            data = null;
            return false;
        }

        if (!DateTime.TryParseExact(data.start_date, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out startUtc))
        {
            Debug.LogError($"TideService: invalid start_date '{data.start_date}'.");
            data = null;
            return false;
        }
        startUtc = DateTime.SpecifyKind(startUtc.Date, DateTimeKind.Utc);
        return true;
    }

    // The clock is a parameter (rather than DateTime.UtcNow read in here and
    // again in Compute) so a test can walk a session across an extremum or past
    // the end of the table.
    internal void EmitForCurrentHour(DateTime now, bool force)
    {
        int idx = HourIndex(now);
        if (idx < 0)
        {
            InvalidateOutsideTable(now);
            return;
        }

        // Re-emit when the cached next-high/low has passed, otherwise users see
        // a "próxima baixa 12:40" label five minutes after that's already happened.
        bool eventsStale = CurrentTide.valid && (
            (CurrentTide.nextHighAt != DateTime.MinValue && CurrentTide.nextHighAt <= now) ||
            (CurrentTide.nextLowAt  != DateTime.MinValue && CurrentTide.nextLowAt  <= now));

        if (!force && idx == lastEmittedHourIdx && !eventsStale) return;

        lastEmittedHourIdx = idx;
        CurrentTide = Compute(idx, now);
        TideChanged?.Invoke(CurrentTide);
    }

    // The clock is outside the bundled table — in practice, past its end: the
    // table covers one calendar year. Returning quietly here left the last
    // hour's snapshot on screen as if it were current, for as long as the
    // session lasted. An invalid snapshot is what every consumer already
    // renders as "no tide data" (they all test `valid` first).
    void InvalidateOutsideTable(DateTime now)
    {
        // A table that failed to load has already logged its own error.
        if (data == null) return;

        if (!warnedOutsideTable)
        {
            warnedOutsideTable = true;
            DateTime endUtc = startUtc.AddHours(data.heights_m.Length);
            Debug.LogWarning(string.Format(CultureInfo.InvariantCulture,
                "TideService: the clock ({0:yyyy-MM-ddTHH:mm}Z) is outside the bundled tide table " +
                "({1:yyyy-MM-ddTHH:mm}Z to {2:yyyy-MM-ddTHH:mm}Z). Tide data is unavailable until " +
                "Resources/{3}.json is regenerated for the new year " +
                "(tools/parse_dhn_tide_table.py, then tools/build_app_tides.py).",
                now, startUtc, endUtc, resourceName));
        }

        if (!CurrentTide.valid) return; // nothing stale on screen to retract

        // -1 so that a clock that comes back into range re-emits whatever hour
        // it lands on, including the one that was showing before.
        lastEmittedHourIdx = -1;
        CurrentTide = default;
        TideChanged?.Invoke(CurrentTide);
    }

    int HourIndex(DateTime utcNow)
    {
        if (data == null) return -1;
        double hours = (utcNow - startUtc).TotalHours;
        int idx = (int)Math.Floor(hours);
        if (idx < 0 || idx >= data.heights_m.Length) return -1;
        return idx;
    }

    TideSnapshot Compute(int idx, DateTime nowUtc)
    {
        var heights = data.heights_m;
        var snap = new TideSnapshot
        {
            valid = true,
            currentHeightM = heights[idx],
            windowStart = startUtc.AddHours(idx),
            next24hHeights = new float[24]
        };

        for (int i = 0; i < 24; i++)
        {
            int j = idx + i;
            snap.next24hHeights[i] = j < heights.Length ? heights[j] : heights[heights.Length - 1];
        }

        // Find next high/low from the original DHN extrema list (preserves the
        // published HH:MM peak times exactly — the hourly heights_m above can
        // only resolve them to HH:00).
        snap.nextHighAt = DateTime.MinValue;
        snap.nextLowAt = DateTime.MinValue;
        bool foundHigh = false, foundLow = false;
        if (data.events != null && data.events.Length > 0)
        {
            foreach (var ev in data.events)
            {
                if (foundHigh && foundLow) break;
                DateTime evUtc;
                if (!DateTime.TryParseExact(ev.utc, "yyyy-MM-ddTHH:mm:ssZ",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out evUtc))
                    continue;
                if (evUtc <= nowUtc) continue;
                if (!foundHigh && ev.k == "H")
                {
                    snap.nextHighAt = DateTime.SpecifyKind(evUtc, DateTimeKind.Utc);
                    snap.nextHighM = ev.h;
                    foundHigh = true;
                }
                else if (!foundLow && ev.k == "L")
                {
                    snap.nextLowAt = DateTime.SpecifyKind(evUtc, DateTimeKind.Utc);
                    snap.nextLowM = ev.h;
                    foundLow = true;
                }
            }
        }

        bool sampleRising = idx + 1 < heights.Length && heights[idx + 1] > heights[idx];
        snap.rising = IsRising(foundHigh, snap.nextHighAt, foundLow, snap.nextLowAt, sampleRising);
        return snap;
    }

    /// <summary>
    /// Whether the tide is rising, decided from the same event list the "next
    /// high / next low" labels come from, so the two can never disagree.
    ///
    /// <para>It used to be the on-the-hour sample comparison alone
    /// (<paramref name="sampleRising"/>), which stays on its old answer until the
    /// hour ends: four minutes after a 12:30 high the card read "subindo, próxima
    /// alta" pointing at the NEXT high, half a day away, while the water fell —
    /// about 56 minutes a day across the shipped table. Whichever extremum comes
    /// first is the one the water is heading for.</para>
    ///
    /// <para>The sample comparison survives only as the fallback for when no
    /// future event exists at all (the last hours of the table, or a table built
    /// without events).</para>
    /// </summary>
    internal static bool IsRising(
        bool hasNextHigh, DateTime nextHighAt, bool hasNextLow, DateTime nextLowAt, bool sampleRising)
    {
        if (hasNextHigh && hasNextLow) return nextHighAt < nextLowAt;
        if (hasNextHigh) return true;
        if (hasNextLow) return false;
        return sampleRising;
    }

    [ContextMenu("Advance 1h (editor test)")]
    void AdvanceOneHourForTesting()
    {
        if (data == null) return;
        lastEmittedHourIdx = (lastEmittedHourIdx + 1) % data.heights_m.Length;
        CurrentTide = Compute(lastEmittedHourIdx, DateTime.UtcNow);
        TideChanged?.Invoke(CurrentTide);
    }

    [Serializable]
    class TidesData
    {
        public string station;
        public double lat;
        public double lon;
        public string generated_at;
        public string valid_until;
        public int samples_per_day;
        public string start_date;
        public float[] heights_m;
        public TideEvent[] events;
    }

    [Serializable]
    class TideEvent
    {
        public string utc;  // ISO 8601, e.g. "2026-05-04T14:40:00Z"
        public float h;     // height in metres (LAT)
        public string k;    // "H" or "L"
    }
}
