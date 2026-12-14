#!/usr/bin/env python3
"""Summarise field-diagnostics sessions pulled from the bucket.

The tester build of the app records diagnostics on the phone and uploads them
through POST /api/v1/diagnostics to

    gs://avistamentos/diagnostics/<install_id>/<session_id>/<name>

`make diag-pull` mirrors that prefix into .diagnostics/ and runs this script;
`make diag-summary` runs it on what is already there.

Besides the counts it prints, per session, when the build recorded them: the
navigation hitches ("nav" events — per destination route the first visit apart
from the repeat visits), the display mode/peak refresh rate ("display") and how
long pausing/resuming the AR session took ("ar_session").

Files it understands, per session folder:

    part-NNN.jsonl.gz   gzip of JSON Lines; every line has "t" (seconds since
                        session start) and "k" (kind): hdr | log | ev | ar | stat
    part-NNN.jsonl      the same, un-gzipped (a part from a crashed session);
                        its last line may be cut off mid-object
    shot-*.jpg          tester report screenshots   (listed only)
    exit-*.bin          raw Android exit traces     (listed only)

It is deliberately tolerant: a truncated gzip stream, a half-written last line,
unknown kinds, junk lines and a missing header are skipped and COUNTED, never
fatal — a session that died badly is exactly the one worth reading.

Besides the text report on stdout it writes the merged, un-gzipped log of each
session to <session folder>/session.jsonl (valid lines only, part order), so it
can be grepped / fed to jq.

Stdlib only, no venv — same rule as the other tools/ scripts.

Usage:
    python3 tools/diag/summarize.py <folder> [--session ID] [--errors]

    --session ID   only sessions whose id equals or starts with ID
    --errors       also print every error/exception line in full, with stack traces

Exits 0 normally (also when the folder holds no sessions yet), 1 when
--session matched nothing, 2 when the folder does not exist.
"""

import argparse
import json
import math
import os
import re
import statistics
import sys
import zlib
from collections import Counter
from datetime import datetime, timedelta, timezone
from pathlib import Path

PART_RE = re.compile(r"^part-(\d+)\.jsonl(\.gz)?$")
SHOT_RE = re.compile(r"^shot-.*\.jpe?g$", re.IGNORECASE)
EXIT_RE = re.compile(r"^exit-.*\.bin$", re.IGNORECASE)
MERGED_NAME = "session.jsonl"

TOP_MESSAGES = 5
MESSAGE_WIDTH = 160
FIELD_WIDTH = 200
# Two consecutive "ar" samples further apart than this are a break in the
# trace (AR paused / app backgrounded), not AR time.
AR_GAP_S = 1.0
AR_NOMINAL_DT = 0.1  # 10 Hz

LEVEL_NAMES = {"I": "info", "W": "warning", "E": "error", "X": "exception"}


# --- low-level readers -------------------------------------------------------


def gunzip_tolerant(raw):
    """Decompress gzip bytes, salvaging what a truncated/corrupt stream allows.

    Returns (data, damaged). Handles concatenated gzip members (a writer that
    flushes by closing and re-opening the stream produces those).
    """
    out = bytearray()
    damaged = False
    pos = 0
    while pos < len(raw):
        decomp = zlib.decompressobj(wbits=31)
        try:
            # Feed in slices so everything before a corrupt block is kept.
            while pos < len(raw) and not decomp.eof:
                chunk = raw[pos:pos + 16384]
                out += decomp.decompress(chunk)
                pos += len(chunk)
        except zlib.error:
            damaged = True
            break
        if not decomp.eof:
            damaged = True  # stream ends before the gzip trailer
            break
        pos -= len(decomp.unused_data)
        if raw[pos:pos + 2] != b"\x1f\x8b":
            break  # end of data, or trailing garbage after a complete member
    return bytes(out), damaged


def read_part(path):
    """Read one part file -> dict(records, bad, truncated_tail, damaged_gzip, gzipped).

    `records` is a list of (obj, raw_line). The gzip magic is sniffed rather
    than trusted from the extension.
    """
    info = {"records": [], "bad": 0, "truncated_tail": False,
            "damaged_gzip": False, "gzipped": False, "unreadable": False}
    try:
        raw = path.read_bytes()
    except OSError:
        info["unreadable"] = True
        return info
    if raw[:2] == b"\x1f\x8b":
        info["gzipped"] = True
        raw, info["damaged_gzip"] = gunzip_tolerant(raw)
    text = raw.decode("utf-8", errors="replace")
    lines = text.split("\n")
    ends_with_newline = text.endswith("\n")
    last_index = len(lines) - 1
    for i, line in enumerate(lines):
        line = line.strip()
        if not line:
            continue
        try:
            obj = json.loads(line)
        except ValueError:
            obj = None
        if not isinstance(obj, dict) or not isinstance(obj.get("k"), str):
            if i == last_index and not ends_with_newline:
                info["truncated_tail"] = True
            else:
                info["bad"] += 1
            continue
        info["records"].append((obj, line))
    return info


# --- small value helpers -----------------------------------------------------


def num(value):
    """A finite float, or None for anything else (bools, strings, NaN...)."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    value = float(value)
    return value if math.isfinite(value) else None


def vec3(value):
    if not isinstance(value, (list, tuple)) or len(value) < 3:
        return None
    xyz = [num(c) for c in value[:3]]
    return None if None in xyz else xyz


def parse_utc(value):
    """ISO-8601 -> aware datetime, or None. Accepts 'Z' and 7-digit fractions (.NET)."""
    if not isinstance(value, str):
        return None
    s = value.strip()
    if s.endswith(("Z", "z")):
        s = s[:-1] + "+00:00"
    s = re.sub(r"(\.\d{6})\d+", r"\1", s)
    try:
        dt = datetime.fromisoformat(s)
    except ValueError:
        return None
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt.astimezone(timezone.utc)


def fmt_offset(t):
    if t is None:
        return "+??:??"
    sign = "-" if t < 0 else "+"
    t = abs(t)
    minutes, seconds = divmod(t, 60.0)
    hours, minutes = divmod(int(minutes), 60)
    if hours:
        return "%s%d:%02d:%04.1f" % (sign, hours, minutes, seconds)
    return "%s%02d:%04.1f" % (sign, minutes, seconds)


def fmt_duration(seconds):
    if seconds is None:
        return "?"
    seconds = int(round(max(0.0, seconds)))
    hours, rest = divmod(seconds, 3600)
    minutes, secs = divmod(rest, 60)
    if hours:
        return "%dh%02dm%02ds" % (hours, minutes, secs)
    if minutes:
        return "%dm%02ds" % (minutes, secs)
    return "%ds" % secs


def clip(text, width):
    text = str(text)
    return text if len(text) <= width else text[:width - 1] + "…"


def one_line(text, width):
    return clip(" ".join(str(text).split()), width)


def text_of(value):
    return value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)


def first_of(obj, keys):
    for key in keys:
        if key in obj and obj[key] not in (None, ""):
            return obj[key]
    return None


def extra_fields(obj, skip):
    """'k=v k=v' for every field of an event not in `skip`."""
    parts = []
    for key, value in obj.items():
        if key in skip:
            continue
        parts.append("%s=%s" % (key, one_line(text_of(value), FIELD_WIDTH)))
    return " ".join(parts)


def event_value(obj):
    """Best guess at the payload of a single-valued event (view_mode, ar_state...)."""
    value = first_of(obj, ("mode", "state", "value", "to", "v", "val"))
    if value is None:
        for key, candidate in obj.items():
            if key not in ("t", "k", "name"):
                value = candidate
                break
    return "?" if value is None else one_line(text_of(value), 40)


def route_name(obj):
    """The destination of a "route" / "nav" event, as a printable string."""
    to = obj.get("to")
    return one_line(text_of(to), 40) if to not in (None, "") else "?"


def fmt_runs(indices):
    """[0,1,2,5] -> '000-002, 005'."""
    runs = []
    for i in indices:
        if runs and i == runs[-1][1] + 1:
            runs[-1][1] = i
        else:
            runs.append([i, i])
    return ", ".join("%03d" % a if a == b else "%03d-%03d" % (a, b) for a, b in runs)


# --- one session -------------------------------------------------------------


class Session:
    def __init__(self, directory, root):
        self.dir = directory
        self.session_id = directory.name
        self.install_id = directory.parent.name if directory != root else "?"
        self.hdr = {}
        self.part_indices = []
        self.missing_parts = []
        self.duplicate_parts = []
        self.plain_parts = 0
        self.damaged_gzip = 0
        self.truncated_tails = 0
        self.unreadable_parts = 0
        self.parts_without_hdr = 0
        self.bad_lines = 0
        self.no_time = 0
        self.records = []           # (obj, raw_line) in part order
        self.kind_counts = Counter()
        self.unknown_kinds = Counter()
        self.level_counts = Counter()
        self.log_lines = 0
        self.message_counts = Counter()   # (lvl, first line of msg) -> n
        self.error_records = []
        self.event_counts = Counter()
        self.reports = []
        self.exit_infos = []
        self.view_modes = []
        self.ar_state_changes = 0
        self.ar_states = []
        self.route_visits = Counter()     # "route" events per destination so far
        self.nav = {}                     # destination -> {"first": ms|None, "rest": [ms]}
        self.nav_events = 0
        self.displays = []                # (t, obj) "display" events
        self.ar_session_ms = {}           # "on"/"off" -> [ms] ("ar_session" events)
        self.ar_samples = 0
        self.ar_seconds = 0.0
        self.ar_excursion = None
        self.ar_raw_samples = 0
        self.tracking_states = Counter()
        self.fps = []
        self.worst_ms = None
        self.mem_mb = None
        self.batt = []
        self.start = None
        self.start_raw = None
        self.max_t = None
        self.shots = []
        self.exits = []
        self.other_files = []
        self.merged_lines = None

    # -- loading --

    def load(self):
        candidates = {}
        try:
            entries = sorted(self.dir.iterdir())
        except OSError:
            entries = []
        for entry in entries:
            if not entry.is_file():
                continue
            match = PART_RE.match(entry.name)
            if match:
                candidates.setdefault(int(match.group(1)), []).append(entry)
            elif SHOT_RE.match(entry.name):
                self.shots.append(entry)
            elif EXIT_RE.match(entry.name):
                self.exits.append(entry)
            elif entry.name != MERGED_NAME:
                self.other_files.append(entry)

        for index in sorted(candidates):
            # part-N.jsonl and part-N.jsonl.gz can both exist (crash mid-gzip,
            # then a re-upload): keep whichever yields more usable lines.
            infos = [read_part(path) for path in candidates[index]]
            if len(infos) > 1:
                self.duplicate_parts.append(index)
            info = max(infos, key=lambda i: len(i["records"]))
            self.part_indices.append(index)
            self.unreadable_parts += info["unreadable"]
            self.plain_parts += (not info["gzipped"]) and not info["unreadable"]
            self.damaged_gzip += info["damaged_gzip"]
            self.truncated_tails += info["truncated_tail"]
            self.bad_lines += info["bad"]
            records = info["records"]
            if not records or records[0][0].get("k") != "hdr":
                self.parts_without_hdr += 1
            self.records.extend(records)

        if self.part_indices:
            have = set(self.part_indices)
            self.missing_parts = [
                i for i in range(min(have), max(have) + 1) if i not in have
            ]
        self._digest()

    def _digest(self):
        first_pos = None
        last_ar_t = None
        for obj, _raw in self.records:
            kind = obj["k"]
            t = num(obj.get("t"))
            if t is None:
                self.no_time += 1
            elif self.max_t is None or t > self.max_t:
                self.max_t = t
            self.kind_counts[kind] += 1

            if kind == "hdr":
                # Earliest header wins; later parts only fill in blanks.
                for key, value in obj.items():
                    if key not in self.hdr and value not in (None, ""):
                        self.hdr[key] = value
                if self.start is None:
                    utc = parse_utc(obj.get("utc"))
                    if utc is not None:
                        self.start = utc - timedelta(seconds=t or 0.0)
                    elif self.start_raw is None and obj.get("utc"):
                        self.start_raw = one_line(text_of(obj["utc"]), 40)
            elif kind == "log":
                self.log_lines += 1
                lvl = obj.get("lvl")
                lvl = lvl if isinstance(lvl, str) else "?"
                repeat = num(obj.get("n"))
                repeat = int(repeat) if repeat and repeat >= 1 else 1
                self.level_counts[lvl] += repeat
                if lvl in ("E", "X"):
                    msg = text_of(obj.get("msg", ""))
                    head = msg.strip().split("\n", 1)[0] if msg.strip() else "(no message)"
                    self.message_counts[(lvl, clip(head, MESSAGE_WIDTH))] += repeat
                    self.error_records.append((t, lvl, repeat, obj))
            elif kind == "ev":
                name = obj.get("name")
                name = name if isinstance(name, str) else "?"
                self.event_counts[name] += 1
                if name == "report":
                    self.reports.append((t, obj))
                elif name == "exit_info":
                    self.exit_infos.append((t, obj))
                elif name == "view_mode":
                    mode = event_value(obj)
                    if mode not in self.view_modes:
                        self.view_modes.append(mode)
                elif name == "ar_state":
                    self.ar_state_changes += 1
                    state = event_value(obj)
                    if state not in self.ar_states:
                        self.ar_states.append(state)
                elif name == "route":
                    self.route_visits[route_name(obj)] += 1
                elif name == "nav":
                    self._digest_nav(obj)
                elif name == "display":
                    self.displays.append((t, obj))
                elif name == "ar_session":
                    ms = num(obj.get("ms"))
                    if ms is not None:
                        key = "on" if obj.get("on") is True else "off"
                        self.ar_session_ms.setdefault(key, []).append(ms)
            elif kind == "ar":
                self.ar_samples += 1
                if t is not None:
                    if last_ar_t is not None and 0 < t - last_ar_t <= AR_GAP_S:
                        self.ar_seconds += t - last_ar_t
                    else:
                        self.ar_seconds += AR_NOMINAL_DT  # first sample of a run
                    last_ar_t = t
                # In the sea-locked view the camera position `p` is pinned to zero;
                # ARCore's own estimate is in `rp`. Prefer it when present.
                pos = vec3(obj.get("rp"))
                if pos is not None:
                    self.ar_raw_samples += 1
                else:
                    pos = vec3(obj.get("p"))
                if pos is not None:
                    if first_pos is None:
                        first_pos = pos
                        self.ar_excursion = 0.0
                    else:
                        dist = math.sqrt(sum((a - b) ** 2 for a, b in zip(pos, first_pos)))
                        if dist > self.ar_excursion:
                            self.ar_excursion = dist
                ts = obj.get("ts")
                if ts is not None:
                    self.tracking_states[one_line(text_of(ts), 12)] += 1
            elif kind == "stat":
                fps = num(obj.get("fps"))
                if fps is not None:
                    self.fps.append(fps)
                worst = num(obj.get("worst_ms"))
                if worst is not None and (self.worst_ms is None or worst > self.worst_ms):
                    self.worst_ms = worst
                mem = num(obj.get("mem_mb"))
                if mem is not None and (self.mem_mb is None or mem > self.mem_mb):
                    self.mem_mb = mem
                batt = num(obj.get("batt"))
                if batt is not None:
                    self.batt.append(batt)
            else:
                self.unknown_kinds[one_line(kind, 20)] += 1

        # Folder names are authoritative (the backend validated them). Only a
        # session folder passed directly has no parent to name the install.
        if self.install_id == "?" and isinstance(self.hdr.get("install_id"), str):
            self.install_id = one_line(self.hdr["install_id"], 64)

    def _digest_nav(self, obj):
        """One "nav" event: the hitch of a navigation = its longest frame.

        The first visit to a route builds the screen and is expected to be
        slower, so it is kept apart from the repeat visits. A "route" event is
        written when the navigation happens and the "nav" event three frames
        later, so the visit this event belongs to is already counted: it is
        the first one when the count is 1. The route the app STARTED on has a
        "route" event but no "nav", so its first "nav" is correctly a repeat.
        """
        hitch = num(obj.get("max_ms"))
        if hitch is None:
            frames = [num(obj.get(key)) for key in ("f1_ms", "f2_ms", "f3_ms")]
            frames = [f for f in frames if f is not None]
            if not frames:
                return
            hitch = max(frames)
        self.nav_events += 1
        route = route_name(obj)
        entry = self.nav.setdefault(route, {"first": None, "rest": []})
        is_first = (self.route_visits[route] <= 1
                    and entry["first"] is None and not entry["rest"])
        if is_first:
            entry["first"] = hitch
        else:
            entry["rest"].append(hitch)

    # -- output --

    def write_merged(self):
        """Write session.jsonl (valid lines, part order). Returns an error string or None."""
        if not self.records:
            return None
        payload = "".join(raw + "\n" for _obj, raw in self.records)
        target = self.dir / MERGED_NAME
        try:
            if target.is_file() and target.read_text(encoding="utf-8", errors="replace") == payload:
                self.merged_lines = len(self.records)
                return None
            tmp = self.dir / (MERGED_NAME + ".tmp")
            tmp.write_text(payload, encoding="utf-8")
            os.replace(str(tmp), str(target))
        except OSError as e:
            return "could not write %s: %s" % (target, e)
        self.merged_lines = len(self.records)
        return None

    @property
    def tester(self):
        value = self.hdr.get("tester")
        return one_line(text_of(value), 80) if value not in (None, "") else "(unnamed)"

    def hdr_text(self, key, default="?"):
        value = self.hdr.get(key)
        return one_line(text_of(value), 80) if value not in (None, "") else default

    def sort_key(self):
        if self.start is not None:
            return (0, self.start.timestamp(), self.session_id)
        return (1, 0.0, self.start_raw or self.session_id)

    def render(self, show_errors):
        out = []
        add = out.append
        add("--- session %s ---" % self.session_id)
        add("  folder      %s" % self.dir)
        add("  tester      %s" % self.tester)
        add("  device      %s · %s" % (self.hdr_text("device"), self.hdr_text("os")))
        add("  app         %s (git %s)" % (self.hdr_text("app_version"), self.hdr_text("git")))
        if self.start is not None:
            start = self.start.strftime("%Y-%m-%d %H:%M:%S UTC")
        else:
            start = "%s (unparsed)" % self.start_raw if self.start_raw else "?"
        add("  start       %s   duration %s" % (start, fmt_duration(self.max_t)))

        # parts
        if self.part_indices:
            line = "%d found: %s" % (len(self.part_indices), fmt_runs(self.part_indices))
            if self.missing_parts:
                line += "   !! GAP — missing: %s" % fmt_runs(self.missing_parts)
            if min(self.part_indices) > 1:
                line += "   !! first part is %03d" % min(self.part_indices)
        else:
            line = "NONE (no part-*.jsonl[.gz] in this folder)"
        add("  parts       %s" % line)
        notes = []
        for count, label in (
            (self.plain_parts, "un-gzipped part(s) (crashed session?)"),
            (self.truncated_tails, "truncated last line(s)"),
            (self.damaged_gzip, "truncated/corrupt gzip stream(s)"),
            (self.unreadable_parts, "unreadable part(s)"),
            (self.parts_without_hdr, "part(s) without a hdr line"),
            (len(self.duplicate_parts), "part(s) present both gzipped and plain"),
            (self.bad_lines, "bad line(s) skipped"),
            (self.no_time, "line(s) without a usable t"),
        ):
            if count:
                notes.append("%d %s" % (count, label))
        if self.unknown_kinds:
            notes.append("unknown kinds: " + ", ".join(
                "%s×%d" % kv for kv in self.unknown_kinds.most_common()))
        if notes:
            add("              " + "; ".join(notes))

        # log
        add("  log         %d line(s) · %d warning(s) · %d error(s) · %d exception(s)" % (
            self.log_lines, self.level_counts["W"], self.level_counts["E"], self.level_counts["X"]))
        if self.message_counts:
            add("  top errors  (%d distinct)" % len(self.message_counts))
            for (lvl, msg), count in self.message_counts.most_common(TOP_MESSAGES):
                add("      %5d× [%s] %s" % (count, lvl, msg))

        # events
        if self.event_counts:
            add("  events      " + ", ".join(
                "%s×%d" % kv for kv in self.event_counts.most_common()))
        add("  reports     %d" % len(self.reports))
        shot_names = {p.name for p in self.shots}
        for t, obj in self.reports:
            note = first_of(obj, ("note", "text", "msg", "comment"))
            shot = first_of(obj, ("shot", "screenshot", "file", "image"))
            line = "      %s  " % fmt_offset(t)
            line += '"%s"' % one_line(text_of(note), FIELD_WIDTH) if note is not None else "(no note)"
            if shot is not None:
                shot = one_line(text_of(shot), 100)
                line += "  [%s%s]" % (shot, "" if shot in shot_names else " — NOT in folder")
            else:
                line += "  [no screenshot]"
            rest = extra_fields(obj, ("t", "k", "name", "note", "text", "msg", "comment",
                                      "shot", "screenshot", "file", "image"))
            if rest:
                line += "  " + rest
            add(line)
        add("  exit_info   %d" % len(self.exit_infos))
        for t, obj in self.exit_infos:
            add("      %s  %s" % (fmt_offset(t), extra_fields(obj, ("t", "k", "name")) or "(no fields)"))

        # AR
        if self.ar_samples:
            line = "%.1f s of samples (%d)" % (self.ar_seconds, self.ar_samples)
        else:
            line = "no ar samples"
        line += " · view modes: %s" % (", ".join(self.view_modes) or "none recorded")
        line += " · ar_state changes: %d" % self.ar_state_changes
        if self.ar_states:
            line += " (%s)" % ", ".join(self.ar_states)
        if self.ar_excursion is not None:
            line += " · max excursion %.2f m" % self.ar_excursion
            line += " (%d of %d samples carry raw ARCore position)" % (
                self.ar_raw_samples, self.ar_samples)
        add("  ar          %s" % line)
        if self.tracking_states:
            total = sum(self.tracking_states.values())
            add("              tracking state: " + ", ".join(
                "%s=%.0f%%" % (state, 100.0 * count / total)
                for state, count in self.tracking_states.most_common()))

        # perf
        if self.fps:
            line = "min %.1f · avg %.1f (%d stat samples)" % (
                min(self.fps), sum(self.fps) / len(self.fps), len(self.fps))
        else:
            line = "no stat samples"
        if self.worst_ms is not None:
            line += " · worst frame %.0f ms" % self.worst_ms
        if self.mem_mb is not None:
            line += " · mem max %.0f MB" % self.mem_mb
        if self.batt:
            line += " · batt %g→%g" % (self.batt[0], self.batt[-1])
        add("  fps         %s" % line)

        # navigation hitches
        if self.nav:
            add("  nav         %d navigation(s) · hitch = longest of the 3 frames after a route change (ms)"
                % self.nav_events)
            width = max(len(route) for route in self.nav)
            for route, entry in self.nav.items():
                rest = entry["rest"]
                count = len(rest) + (entry["first"] is not None)
                parts = []
                if entry["first"] is not None:
                    parts.append("first visit %.1f" % entry["first"])
                if rest:
                    parts.append("%s: median %.1f · max %.1f" % (
                        "repeat visits" if entry["first"] is not None else "visits",
                        statistics.median(rest), max(rest)))
                add("      %-*s  ×%-3d %s" % (width, route, count, " · ".join(parts)))

        # display + AR session toggles
        for t, obj in self.displays:
            add("  display     %s  %s" % (
                fmt_offset(t), extra_fields(obj, ("t", "k", "name")) or "(no fields)"))
        if self.ar_session_ms:
            add("  ar_session  " + " · ".join(
                "%s ×%d: median %.1f ms, max %.1f ms" % (
                    key, len(values), statistics.median(values), max(values))
                for key, values in sorted(self.ar_session_ms.items(), reverse=True)))

        # files
        for label, paths in (("shots", self.shots), ("exit traces", self.exits),
                             ("other files", self.other_files)):
            if paths:
                add("  %-11s %s" % (label, ", ".join(
                    "%s (%s)" % (p.name, fmt_size(p)) for p in paths)))
        if self.merged_lines is not None:
            add("  merged      %s (%d lines)" % (self.dir / MERGED_NAME, self.merged_lines))

        if show_errors:
            add("  errors/exceptions in full (%d):" % len(self.error_records))
            for t, lvl, repeat, obj in self.error_records:
                times = " ×%d" % repeat if repeat > 1 else ""
                msg = text_of(obj.get("msg", "")).rstrip() or "(no message)"
                lines = msg.split("\n")
                add("    %s [%s]%s %s" % (fmt_offset(t), lvl, times, lines[0]))
                for extra in lines[1:]:
                    add("        " + extra)
                stack = obj.get("st")
                if stack not in (None, ""):
                    for frame in text_of(stack).rstrip().split("\n"):
                        add("          " + frame)
        return "\n".join(out)


def fmt_size(path):
    try:
        size = path.stat().st_size
    except OSError:
        return "?"
    if size >= 1024 * 1024:
        return "%.1f MB" % (size / (1024.0 * 1024.0))
    if size >= 1024:
        return "%.0f kB" % (size / 1024.0)
    return "%d B" % size


# --- discovery + report ------------------------------------------------------


def find_session_dirs(root):
    found = []
    for dirpath, dirnames, filenames in os.walk(str(root)):
        dirnames.sort()
        if any(PART_RE.match(f) or SHOT_RE.match(f) or EXIT_RE.match(f) for f in filenames):
            found.append(Path(dirpath))
    return found


def load_sessions(root, session_filter=None):
    root = Path(root)
    sessions = []
    for directory in find_session_dirs(root):
        if session_filter and not directory.name.startswith(session_filter):
            continue
        session = Session(directory, root)
        session.load()
        sessions.append(session)
    return sessions


def build_report(sessions, show_errors=False, write_merged=True):
    """Return the full plain-text report for already-loaded sessions."""
    warnings = []
    if write_merged:
        for session in sessions:
            error = session.write_merged()
            if error:
                warnings.append(error)

    groups = {}
    for session in sessions:
        groups.setdefault(session.install_id, []).append(session)
    for members in groups.values():
        members.sort(key=Session.sort_key)
    ordered = sorted(groups.items(), key=lambda kv: (kv[1][0].sort_key(), kv[0]))

    out = ["%d session(s) from %d install(s)" % (len(sessions), len(groups))]
    for install_id, members in ordered:
        testers = []
        for session in members:
            if session.tester not in testers:
                testers.append(session.tester)
        out.append("")
        out.append("=" * 78)
        out.append("install %s · tester: %s · %d session(s)" % (
            install_id, ", ".join(testers), len(members)))
        out.append("=" * 78)
        for session in members:
            out.append("")
            out.append(session.render(show_errors))
    for warning in warnings:
        out.append("")
        out.append("WARNING: " + warning)
    return "\n".join(out) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Summarise field-diagnostics sessions (see the module docstring).")
    parser.add_argument("folder", help="folder holding <install_id>/<session_id>/ subfolders "
                                       "(e.g. .diagnostics), or a single session folder")
    parser.add_argument("--session", metavar="ID",
                        help="only sessions whose id equals or starts with ID")
    parser.add_argument("--errors", action="store_true",
                        help="print every error/exception line in full, with stack traces")
    args = parser.parse_args(argv)

    root = Path(args.folder)
    if not root.is_dir():
        print("diag: %s is not a folder — run `make diag-pull` first." % root, file=sys.stderr)
        return 2

    sessions = load_sessions(root, args.session)
    if not sessions:
        if args.session:
            print("diag: no session matching %r under %s" % (args.session, root), file=sys.stderr)
            return 1
        print("diag: no sessions under %s yet." % root)
        return 0

    sys.stdout.write(build_report(sessions, show_errors=args.errors))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except BrokenPipeError:  # `| head`
        sys.exit(0)
