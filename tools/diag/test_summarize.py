#!/usr/bin/env python3
"""Tests for tools/diag/summarize.py. Stdlib only:

    python3 tools/diag/test_summarize.py
"""

import contextlib
import gzip
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import summarize  # noqa: E402

INSTALL = "inst_0123-abcdef"
SESSION = "sess_20261126-0001"


def hdr(part, t=0.0, **extra):
    line = {
        "t": t, "k": "hdr", "session_id": SESSION, "install_id": INSTALL,
        "tester": "Ana", "app_version": "1.4.0", "git": "59b85ed",
        "device": "Pixel 7", "os": "Android 14",
        # .NET round-trip format: 7 fractional digits + Z.
        "utc": "2026-11-26T14:03:11.1234567Z", "part": part, "extra_field": [1, 2],
    }
    line.update(extra)
    return line


def jsonl(lines):
    return "".join(json.dumps(line) + "\n" for line in lines)


def part0_lines():
    lines = [hdr(0)]
    lines += [
        {"t": 0.5, "k": "ev", "name": "route", "to": "home"},
        {"t": 1.0, "k": "ev", "name": "view_mode", "mode": "ar"},
        {"t": 1.1, "k": "ev", "name": "ar_state", "state": "SessionTracking"},
        {"t": 2.0, "k": "log", "lvl": "I", "msg": "hello"},
        {"t": 2.5, "k": "log", "lvl": "W", "msg": "careful"},
        {"t": 3.0, "k": "log", "lvl": "W", "msg": "careful again", "n": 3},
        {"t": 4.0, "k": "log", "lvl": "E", "msg": "Upload failed: timeout", "n": 4},
        {"t": 5.0, "k": "log", "lvl": "E", "msg": "Upload failed: timeout"},
        {"t": 6.0, "k": "log", "lvl": "X",
         "msg": "NullReferenceException: Object reference not set\nsecond line",
         "st": "at Foo.Bar () [0x00000]\nat Baz.Qux () [0x00010]"},
        {"t": 7.0, "k": "ev", "name": "report", "note": "shark floats above the horizon",
         "shot": "shot-0001.jpg"},
        {"t": 8.0, "k": "mystery", "anything": True},      # unknown kind
        {"t": 9.0, "k": "stat", "fps": 30.0, "worst_ms": 40, "mem_mb": 512, "batt": 0.9},
        {"t": 19.0, "k": "stat", "fps": 20.0, "worst_ms": 120, "mem_mb": 640, "batt": 0.8,
         "lat": -3.85, "lon": -32.42, "acc": 6.0, "sea": True},
    ]
    # 10 Hz pose trace, t = 10.0 .. 14.9, walking 3 m along +x then 4 m up +y
    # relative to the first sample -> excursion 5 m at the end.
    for i in range(50):
        f = i / 49.0
        lines.append({"t": round(10.0 + i * 0.1, 3), "k": "ar",
                      "p": [1.0 + 3.0 * f, 2.0 + 4.0 * f, 3.0], "q": [0, 0, 0, 1],
                      "g": [0, 0, 0, 1], "a": [0, -9.8, 0], "ts": 2})
    return lines


def part2_plain_text():
    """Crashed-session part: un-gzipped, junk in the middle, last line cut off."""
    good = [
        hdr(2, t=60.0),
        {"t": 61.0, "k": "ev", "name": "view_mode", "mode": "map"},
        {"t": 62.0, "k": "ev", "name": "ar_state", "state": "SessionInitializing"},
        {"t": 63.0, "k": "ev", "name": "exit_info", "reason": "CRASH_NATIVE", "pss_kb": 812000},
        {"t": 64.0, "k": "log", "lvl": "E", "msg": "Shader compile failed"},
        {"t": 65.0, "k": "stat", "fps": 10.0},
    ]
    text = jsonl(good[:3])
    text += "this is not json\n"
    text += "[1, 2, 3]\n"                 # valid JSON, not an object
    text += '{"t": 62.5, "no_kind": 1}\n'  # object without "k"
    text += "\n"                            # blank lines are not errors
    text += jsonl(good[3:])
    text += '{"t": 66.0, "k": "log", "lvl": "X", "msg": "cut off mid-wri'  # no newline
    return text


def build_session(root):
    session_dir = Path(root) / INSTALL / SESSION
    session_dir.mkdir(parents=True)
    with gzip.open(session_dir / "part-000.jsonl.gz", "wt", encoding="utf-8") as f:
        f.write(jsonl(part0_lines()))
    # part-001 is deliberately absent -> a gap.
    (session_dir / "part-002.jsonl").write_text(part2_plain_text(), encoding="utf-8")
    (session_dir / "shot-0001.jpg").write_bytes(b"\xff\xd8fake-jpeg")
    (session_dir / "exit-1.bin").write_bytes(b"\x00\x01\x02")
    return session_dir


def run_main(*argv):
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = summarize.main(list(argv))
    return code, out.getvalue(), err.getvalue()


class SummarizeTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        self.addCleanup(self._tmp.cleanup)

    def load_one(self):
        (session,) = summarize.load_sessions(self.root)
        return session

    def test_counts(self):
        build_session(self.root)
        s = self.load_one()

        self.assertEqual(s.install_id, INSTALL)
        self.assertEqual(s.session_id, SESSION)
        self.assertEqual(s.tester, "Ana")
        self.assertEqual(s.part_indices, [0, 2])
        self.assertEqual(s.missing_parts, [1])
        self.assertEqual(s.plain_parts, 1)
        self.assertEqual(s.truncated_tails, 1)
        self.assertEqual(s.bad_lines, 3)           # junk, non-object, object without k
        self.assertEqual(s.damaged_gzip, 0)
        self.assertEqual(s.parts_without_hdr, 0)
        self.assertEqual(dict(s.unknown_kinds), {"mystery": 1})

        # Repeat counts ("n") are honoured: W = 1 + 3, E = 4 + 1 + 1.
        self.assertEqual(s.level_counts["W"], 4)
        self.assertEqual(s.level_counts["E"], 6)
        self.assertEqual(s.level_counts["X"], 1)   # the truncated X line is not counted
        self.assertEqual(s.log_lines, 7)
        self.assertEqual(s.message_counts.most_common(1),
                         [(("E", "Upload failed: timeout"), 5)])
        self.assertEqual(len(s.message_counts), 3)

        self.assertEqual(len(s.reports), 1)
        self.assertEqual(len(s.exit_infos), 1)
        self.assertEqual(s.view_modes, ["ar", "map"])
        self.assertEqual(s.ar_state_changes, 2)

        self.assertEqual(s.ar_samples, 50)
        self.assertAlmostEqual(s.ar_seconds, 5.0, places=2)
        self.assertAlmostEqual(s.ar_excursion, 5.0, places=6)
        self.assertEqual(dict(s.tracking_states), {"2": 50})

        self.assertEqual(min(s.fps), 10.0)
        self.assertAlmostEqual(sum(s.fps) / len(s.fps), 20.0)
        self.assertEqual(s.worst_ms, 120)
        self.assertAlmostEqual(s.max_t, 65.0)
        self.assertEqual(s.start.strftime("%Y-%m-%d %H:%M:%S"), "2026-11-26 14:03:11")
        self.assertEqual([p.name for p in s.shots], ["shot-0001.jpg"])
        self.assertEqual([p.name for p in s.exits], ["exit-1.bin"])

    def test_report_text_and_merged_log(self):
        session_dir = build_session(self.root)
        code, out, _err = run_main(str(self.root))

        self.assertEqual(code, 0)
        for expected in (
            "1 session(s) from 1 install(s)",
            "install %s · tester: Ana" % INSTALL,
            "Pixel 7 · Android 14",
            "1.4.0 (git 59b85ed)",
            "2026-11-26 14:03:11 UTC",
            "duration 1m05s",
            "2 found: 000, 002",
            "missing: 001",
            "4 warning(s) · 6 error(s) · 1 exception(s)",
            "5× [E] Upload failed: timeout",
            "[X] NullReferenceException: Object reference not set",
            '"shark floats above the horizon"  [shot-0001.jpg]',
            "reason=CRASH_NATIVE",
            "view modes: ar, map",
            "ar_state changes: 2",
            "max excursion 5.00 m",
            "min 10.0 · avg 20.0",
            "exit-1.bin",
        ):
            self.assertIn(expected, out)
        self.assertNotIn("NOT in folder", out)
        # Stack traces are --errors only.
        self.assertNotIn("at Foo.Bar", out)

        merged = (session_dir / "session.jsonl").read_text(encoding="utf-8").splitlines()
        objects = [json.loads(line) for line in merged]   # every line is valid JSON
        self.assertEqual(len(objects), len(part0_lines()) + 6)
        self.assertEqual(objects[0]["k"], "hdr")
        self.assertEqual([o["part"] for o in objects if o["k"] == "hdr"], [0, 2])
        self.assertEqual([o["t"] for o in objects][-1], 65.0)

        # A second run must not count session.jsonl as input, nor change it.
        code, out2, _err = run_main(str(self.root))
        self.assertEqual(code, 0)
        self.assertEqual(out2, out)
        self.assertEqual(
            (session_dir / "session.jsonl").read_text(encoding="utf-8").splitlines(), merged)

    def test_errors_flag_prints_stack_traces(self):
        build_session(self.root)
        code, out, _err = run_main(str(self.root), "--errors")
        self.assertEqual(code, 0)
        self.assertIn("errors/exceptions in full (4)", out)
        self.assertIn("[E] ×4 Upload failed: timeout", out)
        self.assertIn("second line", out)
        self.assertIn("at Foo.Bar () [0x00000]", out)
        self.assertIn("at Baz.Qux () [0x00010]", out)
        self.assertIn("Shader compile failed", out)

    def test_session_filter(self):
        build_session(self.root)
        other = self.root / "inst_other-000001" / "sess_zzzzzzzz"
        other.mkdir(parents=True)
        with gzip.open(other / "part-000.jsonl.gz", "wt", encoding="utf-8") as f:
            f.write(jsonl([hdr(0, tester="Bia", utc="2026-11-25T09:00:00Z"),
                           {"t": 1, "k": "log", "lvl": "I", "msg": "x"}]))

        code, out, _err = run_main(str(self.root))
        self.assertEqual(code, 0)
        self.assertIn("2 session(s) from 2 install(s)", out)
        # Installs are ordered by their earliest session: Bia (25th) before Ana (26th).
        self.assertLess(out.index("tester: Bia"), out.index("tester: Ana"))

        code, out, _err = run_main(str(self.root), "--session", SESSION)
        self.assertEqual(code, 0)
        self.assertIn("1 session(s) from 1 install(s)", out)
        self.assertNotIn("Bia", out)

        code, out, _err = run_main(str(self.root), "--session", "sess_zzz")  # prefix
        self.assertEqual(code, 0)
        self.assertIn("tester: Bia", out)

        code, out, err = run_main(str(self.root), "--session", "nope")
        self.assertEqual(code, 1)
        self.assertIn("no session matching", err)

    def test_damaged_input_never_crashes(self):
        d = self.root / INSTALL / "sess_damaged0"
        d.mkdir(parents=True)
        whole = gzip.compress(jsonl(part0_lines()).encode("utf-8"))
        # Truncated gzip stream (upload of a file still being written).
        (d / "part-000.jsonl.gz").write_bytes(whole[: len(whole) // 2])
        # Not gzip at all despite the extension, and no header.
        (d / "part-001.jsonl.gz").write_text(
            '{"t": 1, "k": "log", "lvl": "E", "msg": 12345, "n": "many"}\n'
            '{"t": "soon", "k": "ar", "p": "nowhere", "ts": null}\n'
            '{"t": 2, "k": "ar", "p": [1, "x", NaN]}\n'
            '{"t": 3, "k": "stat", "fps": "fast", "batt": null}\n'
            '{"t": 4, "k": "ev"}\n'
            '{"t": 5, "k": "ev", "name": "report"}\n'
            '{"t": 6, "k": "hdr", "utc": "yesterday-ish", "tester": 7}\n',
            encoding="utf-8")
        # Gzipped data under the plain extension, two concatenated members.
        (d / "part-002.jsonl").write_bytes(
            gzip.compress(jsonl([hdr(2, t=30.0)]).encode())
            + gzip.compress(jsonl([{"t": 31, "k": "log", "lvl": "W", "msg": "m2"}]).encode()))
        (d / "part-003.jsonl").write_bytes(b"\xff\xfe\x00binary garbage\n\x00\x00")
        (d / "part-004.jsonl").write_bytes(b"")
        # Header-less folder holding only a screenshot.
        lonely = self.root / INSTALL / "sess_onlyshot"
        lonely.mkdir()
        (lonely / "shot-1.jpg").write_bytes(b"x")

        code, out, _err = run_main(str(self.root), "--errors")

        self.assertEqual(code, 0)
        self.assertIn("2 session(s) from 1 install(s)", out)
        by_id = {s.session_id: s for s in summarize.load_sessions(self.root)}
        damaged = by_id["sess_damaged0"]
        self.assertEqual(damaged.part_indices, [0, 1, 2, 3, 4])
        self.assertEqual(damaged.damaged_gzip, 1)
        self.assertGreaterEqual(damaged.parts_without_hdr, 3)
        self.assertEqual(damaged.level_counts["W"] >= 1, True)   # second gzip member was read
        self.assertIn("m2", (d / "session.jsonl").read_text(encoding="utf-8"))
        lonely_session = by_id["sess_onlyshot"]
        self.assertEqual(lonely_session.part_indices, [])
        self.assertIn("NONE (no part-*.jsonl[.gz] in this folder)", out)
        self.assertFalse((lonely / "session.jsonl").exists())

    def write_session(self, lines, session="sess_nav00001"):
        d = self.root / INSTALL / session
        d.mkdir(parents=True)
        with gzip.open(d / "part-000.jsonl.gz", "wt", encoding="utf-8") as f:
            f.write(jsonl(lines))
        return d

    def test_navigation_hitches_display_and_ar_session(self):
        def nav(t, to, f1, f2, f3):
            # The app writes "route" when the navigation happens and "nav" three
            # frames later.
            return [
                {"t": t, "k": "ev", "name": "route", "to": to},
                {"t": t + 0.05, "k": "ev", "name": "nav", "to": to,
                 "f1_ms": f1, "f2_ms": f2, "f3_ms": f3, "max_ms": max(f1, f2, f3)},
            ]

        lines = [hdr(0)]
        lines += [
            {"t": 0.2, "k": "ev", "name": "display", "hz": 60.0, "peak": 120, "modes": 14},
            {"t": 0.5, "k": "ev", "name": "route", "to": "home"},   # start route: no nav
            {"t": 1.0, "k": "ev", "name": "ar_session", "on": False, "ms": 12.5},
        ]
        lines += nav(10.0, "praias", 212.0, 30.0, 16.0)      # first visit
        lines += nav(20.0, "home", 40.0, 16.0, 16.0)          # back to the start route: a repeat
        lines += nav(30.0, "praias", 20.0, 38.0, 16.0)
        lines += nav(40.0, "home", 16.0, 16.0, 25.0)
        lines += nav(50.0, "praias", 41.0, 16.0, 16.0)
        lines += nav(60.0, "home", 60.0, 16.0, 16.0)
        lines += nav(70.0, "praias", 16.0, 16.0, 36.0)
        lines += [
            {"t": 80.0, "k": "ev", "name": "ar_session", "on": True, "ms": 180.0},
            {"t": 80.0, "k": "ev", "name": "route", "to": "mergulho"},
            {"t": 80.1, "k": "ev", "name": "nav", "to": "mergulho",
             "f1_ms": 480.2, "f2_ms": 33.0, "f3_ms": 33.0, "max_ms": 480.2},
            {"t": 90.0, "k": "ev", "name": "ar_session", "on": False, "ms": 20.5},
            {"t": 95.0, "k": "ev", "name": "display", "hz": 120.0, "peak": 120, "modes": 14},
            {"t": 96.0, "k": "ev", "name": "ar_session", "on": True, "ms": 60.0},
            {"t": 97.0, "k": "ev", "name": "ar_session", "on": True, "ms": 90.0},
        ]
        self.write_session(lines)
        s = self.load_one()

        self.assertEqual(s.nav_events, 8)
        self.assertEqual(s.nav["praias"]["first"], 212.0)
        self.assertEqual(s.nav["praias"]["rest"], [38.0, 41.0, 36.0])
        # The app started on "home", so its first nav event is already a repeat visit.
        self.assertIsNone(s.nav["home"]["first"])
        self.assertEqual(s.nav["home"]["rest"], [40.0, 25.0, 60.0])
        self.assertEqual(s.nav["mergulho"], {"first": 480.2, "rest": []})
        self.assertEqual(len(s.displays), 2)
        self.assertEqual(s.ar_session_ms, {"off": [12.5, 20.5], "on": [180.0, 60.0, 90.0]})

        code, out, _err = run_main(str(self.root))
        self.assertEqual(code, 0)
        for expected in (
            "8 navigation(s)",
            "praias    ×4   first visit 212.0 · repeat visits: median 38.0 · max 41.0",
            "home      ×3   visits: median 40.0 · max 60.0",
            "mergulho  ×1   first visit 480.2",
            "display     +00:00.2  hz=60.0 peak=120 modes=14",
            "display     +01:35.0  hz=120.0 peak=120 modes=14",
            "ar_session  on ×3: median 90.0 ms, max 180.0 ms · off ×2: median 16.5 ms, max 20.5 ms",
        ):
            self.assertIn(expected, out)

    def test_navigation_block_is_absent_from_older_sessions_and_survives_junk(self):
        build_session(self.root)
        _code, out, _err = run_main(str(self.root))
        for absent in ("navigation(s)", "  display ", "  ar_session "):
            self.assertNotIn(absent, out)

        self.write_session([
            hdr(0),
            {"t": 1, "k": "ev", "name": "nav"},                                   # no fields at all
            {"t": 2, "k": "ev", "name": "nav", "to": "praias", "max_ms": "slow"},  # no usable number
            {"t": 3, "k": "ev", "name": "nav", "to": 7, "f1_ms": 10, "f2_ms": None, "f3_ms": 30},
            {"t": 4, "k": "ev", "name": "nav", "max_ms": 55.5},                   # no route
            {"t": 5, "k": "ev", "name": "display"},
            {"t": 6, "k": "ev", "name": "ar_session", "on": "yes", "ms": 5},
            {"t": 7, "k": "ev", "name": "ar_session", "on": True},
            {"t": 8, "k": "ev", "name": "route"},
        ], session="sess_navjunk0")
        by_id = {s.session_id: s for s in summarize.load_sessions(self.root)}
        junk = by_id["sess_navjunk0"]
        self.assertEqual(junk.nav_events, 2)
        # max_ms missing -> the longest of the frames that are there.
        self.assertEqual(junk.nav["7"], {"first": 30.0, "rest": []})
        self.assertEqual(junk.nav["?"], {"first": 55.5, "rest": []})
        self.assertEqual(junk.ar_session_ms, {"off": [5.0]})
        code, out, _err = run_main(str(self.root), "--session", "sess_navjunk0")
        self.assertEqual(code, 0)
        self.assertIn("2 navigation(s)", out)
        self.assertIn("(no fields)", out)

    def test_gunzip_tolerant(self):
        payload = b"line one\n" * 5000
        whole = gzip.compress(payload)
        self.assertEqual(summarize.gunzip_tolerant(whole), (payload, False))
        self.assertEqual(summarize.gunzip_tolerant(whole + whole), (payload * 2, False))
        data, damaged = summarize.gunzip_tolerant(whole[:-20])
        self.assertTrue(damaged)
        self.assertTrue(payload.startswith(data))
        self.assertGreater(len(data), 0)

    def test_single_session_folder_and_empty_and_missing(self):
        session_dir = build_session(self.root)
        # Pointing straight at one session folder takes the install from the header.
        code, out, _err = run_main(str(session_dir))
        self.assertEqual(code, 0)
        self.assertIn("install %s" % INSTALL, out)

        empty = self.root / "empty"
        empty.mkdir()
        code, out, _err = run_main(str(empty))
        self.assertEqual(code, 0)
        self.assertIn("no sessions", out)

        code, _out, err = run_main(str(self.root / "does-not-exist"))
        self.assertEqual(code, 2)
        self.assertIn("make diag-pull", err)


if __name__ == "__main__":
    unittest.main()
