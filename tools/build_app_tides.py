#!/usr/bin/env python3
"""Build the app-consumed hourly tide JSON from the parsed DHN ground-truth events.

Pipeline:
    parse_dhn_tide_table.py  : PDF → tools/dhn_tides_<year>.json (events)
    build_app_tides.py       : events → src/.../Resources/tides_noronha.json (hourly)

Heights in the produced JSON are LAT (chart datum) — same convention as the
official Brazilian Navy table, which is what local users expect to see (all
positive, "0 m" = lowest astronomical tide). The published `Nível Médio` for
Bahia de Santo Antônio is 1.28 m above LAT — rendered as a dashed reference
line in the sparkline.

Interpolation: cosine fit between adjacent (HHMM, height) extrema. Standard
tide-curve interpolation: smooth, derivative=0 at peaks (so peaks stay peaks
under hourly resampling), midpoint = mean of the two extrema.

Year boundaries: each DHN PDF is one calendar year. To produce a smooth curve
through the first Jan 1 00:00 UTC and the last Dec 31 23:00 UTC, we
mirror-extrapolate a single half-cycle off each end (synthetic event of opposite
extreme at the same half-period as the first/last observed gap). The first ~6 h
and last ~6 h of the table are therefore approximate; everything between is
anchored to real DHN extrema.

Several years: pass (or just leave in tools/) one events file per consecutive
year and they are merged into ONE continuous table, with real extrema on both
sides of each New Year instead of an extrapolated seam. This is what keeps a
build made in December working in January: the app stops showing tides at the
table's `valid_until`, so the table must already hold next year's data by the
time the last build of the year ships. TideService needs no change for a longer
table (it reads only `start_date` and the array length).

USAGE:
  ./build_app_tides.py [events.json ...] [-o output.json]
  Defaults: events = every tools/dhn_tides_<year>.json, in year order
            output = src/app/MergulhoVirtual/Assets/Resources/tides_noronha.json
"""
import argparse
import json
import math
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path

LOCAL_TZ = timezone(timedelta(hours=-2))  # Fernando de Noronha = UTC-2 (no DST)
SAMPLES_PER_DAY = 24
STATION = "Fernando de Noronha"
LAT, LON = -3.85, -32.44


def load_events(events_paths):
    """Returns (first_year, last_year, [(utc_datetime, height_lat_m), ...]) sorted
    by time, merged from one events file per calendar year. The years must be
    consecutive: a gap would be bridged by a months-long cosine and shipped as
    if it were data."""
    events = []
    years = set()
    for events_path in events_paths:
        raw = json.loads(Path(events_path).read_text())
        file_years = set()
        for date_iso, day_events in raw.items():
            y, m, d = (int(x) for x in date_iso.split("-"))
            file_years.add(y)
            for hhmm, h in day_events:
                local = datetime(y, m, d, int(hhmm[:2]), int(hhmm[2:]), tzinfo=LOCAL_TZ)
                events.append((local.astimezone(timezone.utc), float(h)))
        if len(file_years) != 1:
            raise RuntimeError(f"{events_path}: expected one year per file, got {sorted(file_years)}")
        (year,) = file_years
        if year in years:
            raise RuntimeError(f"{events_path}: year {year} was already loaded from another file")
        years.add(year)
    ordered = sorted(years)
    if ordered != list(range(ordered[0], ordered[-1] + 1)):
        raise RuntimeError(f"event files must cover consecutive years, got {ordered}")
    events.sort()
    return ordered[0], ordered[-1], events


def label_kinds(events):
    """For each event, decide H or L by comparing to its neighbors. DHN events
    strictly alternate, so we tag from the first event using sign-of-derivative
    and verify the alternation downstream."""
    kinds = []
    for i, (_t, h) in enumerate(events):
        prev_h = events[i - 1][1] if i > 0 else None
        next_h = events[i + 1][1] if i < len(events) - 1 else None
        if prev_h is not None and next_h is not None:
            kinds.append("H" if h > prev_h and h > next_h else "L")
        elif prev_h is not None:
            kinds.append("H" if h > prev_h else "L")
        elif next_h is not None:
            kinds.append("H" if h > next_h else "L")
        else:
            kinds.append("?")
    # Sanity: events should strictly alternate H/L within a day; warn if not.
    for i in range(1, len(kinds)):
        if kinds[i] == kinds[i - 1]:
            print(f"WARN: consecutive {kinds[i]} at {events[i - 1][0]} → {events[i][0]} "
                  f"(h={events[i - 1][1]:.2f} → {events[i][1]:.2f})", file=sys.stderr)
    return kinds


def extend_boundaries(events):
    """Mirror-extrapolate one half-cycle at each end so cosine interp can
    cover the full calendar year. The synthetic event adopts the opposite
    extreme's height and a matching half-period offset."""
    if len(events) < 2:
        raise RuntimeError("need at least 2 events to extrapolate")
    t0, h0 = events[0]
    t1, h1 = events[1]
    events.insert(0, (t0 - (t1 - t0), h1))

    tn, hn = events[-1]
    tnm1, hnm1 = events[-2]
    events.append((tn + (tn - tnm1), hnm1))
    return events


def hourly_heights(events, first_year, last_year):
    """Sample hourly UTC heights from first_year-01-01 00:00 UTC through
    last_year-12-31 23:00 UTC."""
    start = datetime(first_year, 1, 1, 0, 0, tzinfo=timezone.utc)
    end = datetime(last_year, 12, 31, 23, 0, tzinfo=timezone.utc)
    n_hours = int((end - start).total_seconds() / 3600) + 1

    heights = []
    j = 0  # cursor into events; events[j] <= t < events[j+1]
    for k in range(n_hours):
        t = start + timedelta(hours=k)
        while j + 1 < len(events) and events[j + 1][0] <= t:
            j += 1
        if j >= len(events) - 1:
            heights.append(events[-1][1])
            continue
        ta, ha = events[j]
        tb, hb = events[j + 1]
        period_s = (tb - ta).total_seconds()
        if period_s <= 0:
            heights.append(ha)
            continue
        frac = (t - ta).total_seconds() / period_s
        h = (ha + hb) / 2 + (ha - hb) / 2 * math.cos(math.pi * frac)
        heights.append(h)
    return start, heights


def main():
    repo_root = Path(__file__).resolve().parent.parent
    tools_dir = Path(__file__).resolve().parent
    default_out = repo_root / "src/app/MergulhoVirtual/Assets/Resources/tides_noronha.json"

    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("events", nargs="*", type=Path,
                        help="one DHN events JSON per consecutive year "
                             "(default: every tools/dhn_tides_<year>.json)")
    parser.add_argument("-o", "--output", type=Path, default=default_out)
    args = parser.parse_args()

    events_paths = args.events or sorted(tools_dir.glob("dhn_tides_[0-9][0-9][0-9][0-9].json"))
    out_path = args.output

    missing = [p for p in events_paths if not p.exists()]
    if missing or not events_paths:
        for p in missing:
            print(f"ERROR: events JSON not found at {p}", file=sys.stderr)
        if not events_paths:
            print(f"ERROR: no dhn_tides_<year>.json in {tools_dir}", file=sys.stderr)
        print("Run parse_dhn_tide_table.py first.", file=sys.stderr)
        sys.exit(1)

    first_year, last_year, events = load_events(events_paths)
    n_real = len(events)
    kinds = label_kinds(events)  # "H" or "L" per real event, in order
    extended = extend_boundaries(list(events))  # don't mutate `events`; we still need it pristine
    start_utc, heights = hourly_heights(extended, first_year, last_year)
    end_utc = start_utc + timedelta(hours=len(heights))

    out = {
        "station": STATION,
        "lat": LAT,
        "lon": LON,
        "datum": "LAT",
        "nivel_medio_m": 1.28,
        "source": "DHN tide table — cosine-interpolated between official extrema",
        "events_count": n_real,
        "generated_at": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "valid_until": end_utc.strftime("%Y-%m-%dT%H:%M:%SZ"),
        "samples_per_day": SAMPLES_PER_DAY,
        "start_date": start_utc.date().isoformat(),
        "heights_m": [round(h, 4) for h in heights],
        # Original DHN extrema, in UTC. Consumed by TideService for accurate
        # next-high/next-low display (the hourly heights_m above can only resolve
        # peak times to HH:00; the events list preserves the published HH:MM).
        "events": [
            {
                "utc": t.strftime("%Y-%m-%dT%H:%M:%SZ"),
                "h": round(h, 2),
                "k": k,
            }
            for (t, h), k in zip(events, kinds)
        ],
    }

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(out, separators=(",", ":")))
    size_kb = out_path.stat().st_size / 1024
    print(f"Wrote {out_path}")
    print(f"  source       = {', '.join(p.name for p in events_paths)} ({n_real} extrema)")
    print(f"  samples      = {len(heights)} hourly samples")
    print(f"  size         = {size_kb:.1f} KB")
    print(f"  start_date   = {out['start_date']} (UTC)")
    print(f"  valid_until  = {out['valid_until']}")
    print(f"  range_m      = [{min(heights):+.3f}, {max(heights):+.3f}]  (LAT, all positive)")


if __name__ == "__main__":
    main()
