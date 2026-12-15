#!/usr/bin/env python3
"""Publish and verify the downloadable article media (photos + videos).

`tools/build_articles.py` is the OFFLINE half: it hashes what is in
content/articles/media/ into the committed lock content/articles/media.json and
emits every referenced entry (id, bucket object, sha256, bytes) into
articles.json. This script is the NETWORK half, kept in its own file so that
`make articles` / `make articles-check` cannot reach the network by accident:

    python3 tools/articles_media.py check              # make articles-media-check
    python3 tools/articles_media.py publish            # make articles-publish
    python3 tools/articles_media.py publish --dry-run  # make articles-publish DRY_RUN=1
    python3 tools/articles_media.py --self-test        # no network, no gcloud

`check` — the pre-release gate. Reads articles.json (i.e. exactly what the APK
will carry) and sends one HTTP HEAD per `media[]` entry to
`mediaBaseUrl + object`: the answer must be 200 with a Content-Length equal to
the recorded `bytes`. No gcloud, no credentials, no writes. Non-zero exit and a
list of the offenders on any mismatch — an APK must never point at a missing
object, because on the phone that is a download that fails forever.

`publish` — uploads every lock entry whose file is on this machine and whose
object is not in the bucket yet (`gcloud storage cp --no-clobber`, with a
one-year immutable Cache-Control: object names are content-addressed, so the
bytes behind a URL never change), then runs the same verification. It never
overwrites and never deletes: an object, once published, is referenced by APKs
already in the field.

Stdlib only, no venv — same constraint as the rest of tools/.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import json
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any, Callable, Dict, List, NamedTuple, Optional, Tuple

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_articles as ba  # noqa: E402  (the lock format and MEDIA_BASE_URL live there)

# Content-addressed names never change meaning, so a client may cache forever.
CACHE_CONTROL = "public, max-age=31536000, immutable"

CONTENT_TYPES = {
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".png": "image/png",
    ".mp4": "video/mp4",
}

# `publish` shells out to gcloud, so it needs a gs:// destination. It is derived
# from the ONE hosting constant (build_articles.MEDIA_BASE_URL) rather than kept
# as a second one that could drift. If hosting moves off GCS, `publish` says so
# and stops; `check` is plain HTTP and keeps working unchanged.
GCS_PUBLIC_URL_RE = re.compile(r"^https://storage\.googleapis\.com/([a-z0-9][a-z0-9._-]*)/(.*)$")

HTTP_TIMEOUT_SECONDS = 30
HTTP_ATTEMPTS = 3
HTTP_WORKERS = 8
USER_AGENT = "articles-media-check/1 (python-urllib)"


class Head(NamedTuple):
    """The part of a HEAD response the checks need. `status` 0 = no response."""

    status: int
    length: Optional[int]
    error: str = ""


HeadFn = Callable[[str], Head]


def http_head(url: str) -> Head:
    """One HEAD request, retried on a network error or a 5xx."""
    last = Head(0, None, "no attempt made")
    for _ in range(HTTP_ATTEMPTS):
        request = urllib.request.Request(url, method="HEAD", headers={"User-Agent": USER_AGENT})
        try:
            with urllib.request.urlopen(request, timeout=HTTP_TIMEOUT_SECONDS) as response:
                raw = response.headers.get("Content-Length")
                length = int(raw) if raw and raw.isdigit() else None
                return Head(response.status, length)
        except urllib.error.HTTPError as exc:
            last = Head(exc.code, None)
            if exc.code < 500:
                return last
        except (urllib.error.URLError, OSError) as exc:
            last = Head(0, None, str(getattr(exc, "reason", exc)))
    return last


def gs_url_for(base_url: str, obj: str) -> Optional[str]:
    """gs://bucket/path for a public-GCS base URL, None for any other host."""
    m = GCS_PUBLIC_URL_RE.match(base_url)
    if not m:
        return None
    return f"gs://{m.group(1)}/{m.group(2)}{obj}"


def upload_command(local: Path, gs_url: str) -> List[str]:
    return [
        "gcloud",
        "storage",
        "cp",
        "--no-clobber",
        f"--cache-control={CACHE_CONTROL}",
        f"--content-type={CONTENT_TYPES[local.suffix.lower()]}",
        str(local),
        gs_url,
    ]


def megabytes(n: int) -> str:
    return f"{n / 1e6:.1f} MB"


# ---------------------------------------------------------------------------
# Verification — what `check` is, and the last step of `publish`
# ---------------------------------------------------------------------------


def head_problem(entry: Dict[str, Any], head: Head) -> Optional[str]:
    """Why this response does not prove the object is the recorded file."""
    if head.status == 0:
        return f"no response ({head.error or 'network error'})"
    if head.status != 200:
        return f"HTTP {head.status}" + (" — the object is not in the bucket" if head.status == 404 else "")
    if head.length is None:
        return "HTTP 200 but no Content-Length to compare"
    if head.length != entry["bytes"]:
        return (
            f"Content-Length is {head.length}, the lock says {entry['bytes']} bytes "
            f"— a different file is published at this path"
        )
    return None


def verify(
    entries: List[Dict[str, Any]], base_url: str, head: HeadFn
) -> List[Tuple[Dict[str, Any], str, Optional[str]]]:
    """(entry, url, problem or None) per entry, in the order given."""
    urls = [base_url + e["object"] for e in entries]
    with concurrent.futures.ThreadPoolExecutor(max_workers=HTTP_WORKERS) as pool:
        heads = list(pool.map(head, urls))
    return [(e, u, head_problem(e, h)) for e, u, h in zip(entries, urls, heads)]


def load_manifest(articles_json: Path) -> Tuple[Optional[str], List[Dict[str, Any]], List[str]]:
    """(mediaBaseUrl, media[], problems) from the generated articles.json —
    the file the APK ships, so this is the list the phone will actually use."""
    shown = ba.shown_path(articles_json)
    if not articles_json.is_file():
        return None, [], [f"{shown} does not exist — run `make articles` first"]
    try:
        data = json.loads(articles_json.read_text(encoding="utf-8"))
    except ValueError as exc:
        return None, [], [f"{shown} is not valid JSON ({exc}) — run `make articles`"]
    base = data.get("mediaBaseUrl") if isinstance(data, dict) else None
    media = data.get("media") if isinstance(data, dict) else None
    if not isinstance(base, str) or not base.startswith("https://") or not base.endswith("/"):
        return None, [], [
            f"{shown} has no usable `mediaBaseUrl` — it predates downloadable media; "
            f"run `make articles`"
        ]
    if not isinstance(media, list):
        return None, [], [f"{shown} has no `media` array — run `make articles`"]
    problems = []
    for i, raw in enumerate(media):
        problem = ba.media_entry_problem(raw)
        if problem:
            problems.append(f"{shown} media[{i}]: {problem}")
    return base, ([] if problems else media), problems


def report_verification(results: List[Tuple[Dict[str, Any], str, Optional[str]]]) -> List[str]:
    """Print one line per entry; return the failure lines."""
    failures: List[str] = []
    for entry, url, problem in results:
        if problem is None:
            print(f"  ok    {entry['id']}  ({entry['bytes']} bytes)  {url}")
        else:
            line = f"{entry['id']}: {problem}  [{url}]"
            failures.append(line)
            print(f"  FAIL  {line}")
    return failures


def run_check(articles_json: Path, head: HeadFn = http_head, label: str = "articles-media-check") -> int:
    base, media, problems = load_manifest(articles_json)
    if problems or base is None:
        for p in problems:
            print(f"  ERROR: {p}", file=sys.stderr)
        print(f"{label} FAILED — could not read the media list.", file=sys.stderr)
        return 1
    if not media:
        print(f"{label} OK — articles.json references no downloadable media")
        return 0
    failures = report_verification(verify(media, base, head))
    total = sum(e["bytes"] for e in media)
    if failures:
        print(
            f"\n{label} FAILED — {len(failures)} of {len(media)} downloadable "
            f"file(s) are missing or wrong at {base}:",
            file=sys.stderr,
        )
        for line in failures:
            print(f"  - {line}", file=sys.stderr)
        print(
            "An APK built from this tree would point at them. Run `make "
            "articles-publish` on the machine that has the files in "
            "content/articles/media/.",
            file=sys.stderr,
        )
        return 1
    print(f"{label} OK — {len(media)} file(s), {megabytes(total)}, all present at {base}")
    return 0


# ---------------------------------------------------------------------------
# Publishing
# ---------------------------------------------------------------------------


class Upload(NamedTuple):
    entry: Dict[str, Any]
    local: Path
    gs_url: str


def plan_publish(
    lock: Dict[str, Dict[str, Any]],
    local: Dict[str, Path],
    base_url: str,
    head: HeadFn,
) -> Tuple[List[Upload], List[str], List[str]]:
    """(uploads, already-published ids, problems) — decided before anything is
    sent, so one bad file stops the run with the bucket untouched."""
    uploads: List[Upload] = []
    published: List[str] = []
    problems: List[str] = []

    candidates: List[Tuple[Dict[str, Any], Path]] = []
    for name in sorted(local):
        path = local[name]
        entry = lock.get(name)
        if entry is None:
            problems.append(
                f"{name}: in content/articles/media/ but not in media.json — run "
                f"`make articles` first (it creates the lock entry)"
            )
            continue
        sha, size = ba.hash_file(path)
        if sha != entry["sha256"] or size != entry["bytes"]:
            problems.append(
                f"{name}: the local file no longer matches its media.json entry — "
                f"run `make articles` first (it gives changed bytes a new object)"
            )
            continue
        candidates.append((entry, path))

    with concurrent.futures.ThreadPoolExecutor(max_workers=HTTP_WORKERS) as pool:
        heads = list(pool.map(head, [base_url + e["object"] for e, _ in candidates]))

    for (entry, path), response in zip(candidates, heads):
        name, url = entry["id"], base_url + entry["object"]
        if response.status == 404:
            gs_url = gs_url_for(base_url, entry["object"])
            if gs_url is None:
                problems.append(f"{name}: {base_url} is not a Google Cloud Storage URL")
            else:
                uploads.append(Upload(entry, path, gs_url))
        elif response.status == 200 and response.length == entry["bytes"]:
            published.append(name)
        elif response.status == 200:
            problems.append(
                f"{name}: an object of {response.length} bytes already exists at "
                f"{url}, but the lock says {entry['bytes']} — refusing to overwrite "
                f"it (an installed APK may point there). Fix the entry's `object` "
                f"in media.json"
            )
        else:
            reason = f"HTTP {response.status}" if response.status else (response.error or "network error")
            problems.append(f"{name}: could not tell whether {url} exists ({reason})")
    return uploads, published, problems


def run_gcloud(command: List[str]) -> int:
    """The real uploader. gcloud's own progress output goes straight through."""
    return subprocess.run(command).returncode


def run_publish(
    content_dir: Path,
    articles_json: Path,
    dry_run: bool,
    head: HeadFn = http_head,
    runner: Callable[[List[str]], int] = run_gcloud,
    base_url: str = ba.MEDIA_BASE_URL,
) -> int:
    if gs_url_for(base_url, "") is None:
        print(
            f"articles-publish FAILED — MEDIA_BASE_URL ({base_url}) is not a "
            f"https://storage.googleapis.com/<bucket>/ URL, and this target only "
            f"knows how to upload with gcloud. Upload the files to the new host "
            f"keeping each entry's `object` path, then run `make articles-media-check`.",
            file=sys.stderr,
        )
        return 1

    diag = ba.Diagnostics()
    lock = ba.load_media_lock(content_dir / ba.MEDIA_LOCK_NAME, diag)
    local = ba.scan_media_dir(content_dir / ba.MEDIA_DIR_NAME, diag)
    if not diag.ok:
        diag.report()
        print("articles-publish FAILED — fix the above (see `make articles`); nothing uploaded.", file=sys.stderr)
        return 1

    # The article list the verification step uses must describe THIS lock, or
    # the run would upload one thing and vouch for another.
    base, manifest, problems = load_manifest(articles_json)
    if base is not None and base != base_url:
        problems.append(
            f"{ba.shown_path(articles_json)} was built with mediaBaseUrl {base}, "
            f"but build_articles.py now says {base_url} — run `make articles`"
        )
    for entry in manifest:
        if lock.get(entry["id"]) != entry:
            problems.append(
                f"{entry['id']}: articles.json and media.json disagree — run `make articles`"
            )

    uploads, published, plan_problems = plan_publish(lock, local, base_url, head)
    problems += plan_problems
    if problems:
        for p in problems:
            print(f"  ERROR: {p}", file=sys.stderr)
        print(f"\narticles-publish FAILED — {len(problems)} problem(s); nothing uploaded.", file=sys.stderr)
        return 1

    absent = sorted(set(lock) - set(local))
    print(
        f"{len(lock)} lock entr{'y' if len(lock) == 1 else 'ies'}: "
        f"{len(uploads)} to upload, {len(published)} already in the bucket, "
        f"{len(absent)} with no local file (trusted; verified below if referenced)"
    )

    if dry_run:
        for up in uploads:
            print(f"  would upload  {up.entry['id']}  ({megabytes(up.entry['bytes'])})  ->  {up.gs_url}")
            print(f"      {' '.join(upload_command(up.local, up.gs_url))}")
        print("articles-publish DRY RUN — nothing uploaded, verification skipped.")
        return 0

    failed: List[str] = []
    if uploads:
        if runner is run_gcloud and shutil.which("gcloud") is None:
            print("articles-publish FAILED — `gcloud` is not on PATH; nothing uploaded.", file=sys.stderr)
            return 1
        for up in uploads:
            print(f"  upload  {up.entry['id']}  ({megabytes(up.entry['bytes'])})  ->  {up.gs_url}")
            sys.stdout.flush()
            if runner(upload_command(up.local, up.gs_url)) != 0:
                failed.append(up.entry["id"])
                print(f"  FAIL  {up.entry['id']}: gcloud exited non-zero", file=sys.stderr)

    print("Verifying every file an article references:")
    rc = run_check(articles_json, head, label="articles-publish")
    if failed:
        print(f"articles-publish FAILED — upload failed for: {', '.join(failed)}", file=sys.stderr)
        return 1
    return rc


# ---------------------------------------------------------------------------
# Self-test — fake HEAD responses, a fake gcloud, temp dirs. No network.
# ---------------------------------------------------------------------------


def self_test() -> int:
    import contextlib
    import hashlib
    import io

    failures: List[str] = []

    def eq(got: Any, want: Any, label: str) -> None:
        if got != want:
            failures.append(f"{label}\n      got:  {got!r}\n      want: {want!r}")

    base = "https://storage.googleapis.com/some-bucket/"
    eq(gs_url_for(base, "articles/ab/x.mp4"), "gs://some-bucket/articles/ab/x.mp4", "gs:// URL from the public base")
    eq(gs_url_for("https://storage.googleapis.com/b/prefix/", "x.jpg"), "gs://b/prefix/x.jpg", "a base URL with a path prefix")
    eq(gs_url_for("https://media.example.org/", "x.jpg"), None, "a non-GCS host has no gs:// URL")
    eq(gs_url_for(ba.MEDIA_BASE_URL, "") is not None, True, "the configured MEDIA_BASE_URL is publishable")

    cmd = upload_command(Path("/m/clip.mp4"), "gs://b/articles/ab/clip.mp4")
    eq(cmd[:3], ["gcloud", "storage", "cp"], "upload uses gcloud storage cp")
    eq("--no-clobber" in cmd, True, "upload never clobbers")
    eq(f"--cache-control={CACHE_CONTROL}" in cmd, True, "upload sets the immutable Cache-Control")
    eq("--content-type=video/mp4" in cmd, True, "upload sets the content type")
    eq(cmd[-2:], ["/m/clip.mp4", "gs://b/articles/ab/clip.mp4"], "upload source and destination")

    entry = {"id": "x.mp4", "kind": "video", "object": "articles/ab/x.mp4", "sha256": "0" * 64, "bytes": 10}
    eq(head_problem(entry, Head(200, 10)), None, "200 + matching length passes")
    for bad in (Head(404, None), Head(403, None), Head(200, 9), Head(200, None), Head(0, None, "timed out"), Head(503, None)):
        if head_problem(entry, bad) is None:
            failures.append(f"head_problem should reject {bad!r}")

    def entry_for(name: str, data: bytes, obj: Optional[str] = None) -> Dict[str, Any]:
        sha = hashlib.sha256(data).hexdigest()
        return {
            "id": name,
            "kind": ba.media_kind_for(name),
            "object": obj or ba.default_media_object(sha, name),
            "sha256": sha,
            "bytes": len(data),
        }

    def quiet(fn: Callable[[], int]) -> Tuple[int, str]:
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            rc = fn()
        return rc, out.getvalue() + err.getvalue()

    with tempfile.TemporaryDirectory(prefix="articles-media-selftest-") as tmp_name:
        tmp = Path(tmp_name)
        content = tmp / "content"
        media_dir = content / ba.MEDIA_DIR_NAME
        media_dir.mkdir(parents=True)
        files = {"novo.mp4": b"new video", "ja.png": b"already there", "torto.jpg": b"wrong size up there"}
        for name, data in files.items():
            (media_dir / name).write_bytes(data)
        lock = {name: entry_for(name, data) for name, data in files.items()}
        lock["ja.png"] = entry_for("ja.png", files["ja.png"], obj="imagens/ja.png")  # sticky object
        lock["ausente.mp4"] = entry_for("ausente.mp4", b"not on this machine")
        local = {name: media_dir / name for name in files}

        bucket: Dict[str, Head] = {
            base + "imagens/ja.png": Head(200, len(files["ja.png"])),
            base + lock["torto.jpg"]["object"]: Head(200, 3),
            base + lock["ausente.mp4"]["object"]: Head(200, lock["ausente.mp4"]["bytes"]),
        }
        asked: List[str] = []

        def fake_head(url: str) -> Head:
            asked.append(url)
            return bucket.get(url, Head(404, None))

        # Planning: one upload, one skip, one refusal.
        uploads, published, problems = plan_publish(lock, local, base, fake_head)
        eq([u.entry["id"] for u in uploads], ["novo.mp4"], "plan: only the object missing from the bucket is uploaded")
        eq(uploads[0].gs_url if uploads else None, "gs://some-bucket/" + lock["novo.mp4"]["object"], "plan: upload destination")
        eq(published, ["ja.png"], "plan: an object already there (sticky path) is skipped")
        eq(len(problems) == 1 and "torto.jpg" in problems[0] and "refusing to overwrite" in problems[0], True,
           f"plan: a different-sized object at the path is a refusal, not an overwrite ({problems})")
        eq(any("ausente" in u for u in asked), False, "plan: an entry with no local file is not probed for upload")

        # Stale inputs stop the plan before any network decision is acted on.
        (media_dir / "solto.png").write_bytes(b"no lock entry")
        (media_dir / "novo.mp4").write_bytes(b"edited after make articles")
        _, _, problems = plan_publish(lock, {**local, "solto.png": media_dir / "solto.png"}, base, fake_head)
        eq(sorted(p.split(":")[0] for p in problems), ["novo.mp4", "solto.png", "torto.jpg"],
           "plan: an unlocked file and a changed file are both reported")
        (media_dir / "solto.png").unlink()
        (media_dir / "novo.mp4").write_bytes(files["novo.mp4"])
        _, _, problems = plan_publish(lock, local, base, lambda url: Head(0, None, "unreachable"))
        eq(len(problems), 3, "plan: no response is a problem, never read as 'not there, upload'")

        # End to end with a fake gcloud that "uploads" into the fake bucket.
        del lock["torto.jpg"]
        (media_dir / "torto.jpg").unlink()
        (content / ba.MEDIA_LOCK_NAME).write_text(ba.serialize_media_lock(lock), encoding="utf-8")
        articles_json = tmp / "articles.json"
        referenced = [lock[n] for n in ("ausente.mp4", "novo.mp4")]
        articles_json.write_text(
            json.dumps({"schemaVersion": 1, "mediaBaseUrl": base, "media": referenced, "articles": []}),
            encoding="utf-8",
        )
        ran: List[List[str]] = []

        def fake_gcloud(command: List[str]) -> int:
            ran.append(command)
            dest = command[-1].replace("gs://some-bucket/", base)
            bucket[dest] = Head(200, Path(command[-2]).stat().st_size)
            return 0

        rc, log = quiet(lambda: run_check(articles_json, fake_head))
        eq(rc, 1, f"check fails while a referenced file is not published ({log.strip()})")
        eq("novo.mp4" in log and "404" in log, True, "check names the missing file and the status")

        rc, log = quiet(lambda: run_publish(content, articles_json, True, fake_head, fake_gcloud, base))
        eq((rc, ran), (0, []), f"dry run uploads nothing ({log.strip()})")
        eq("would upload  novo.mp4" in log, True, "dry run lists what it would upload")

        rc, log = quiet(lambda: run_publish(content, articles_json, False, fake_head, fake_gcloud, base))
        eq(rc, 0, f"publish succeeds ({log.strip()})")
        eq([c[-1] for c in ran], ["gs://some-bucket/" + lock["novo.mp4"]["object"]], "publish uploads exactly the missing object")
        rc, log = quiet(lambda: run_check(articles_json, fake_head))
        eq(rc, 0, f"check passes after publishing ({log.strip()})")

        ran.clear()
        rc, log = quiet(lambda: run_publish(content, articles_json, False, fake_head, fake_gcloud, base))
        eq((rc, ran), (0, []), "a second publish is a no-op")

        # A failed upload is a failure even though gcloud is the one that said so.
        (media_dir / "outro.png").write_bytes(b"another")
        lock["outro.png"] = entry_for("outro.png", b"another")
        (content / ba.MEDIA_LOCK_NAME).write_text(ba.serialize_media_lock(lock), encoding="utf-8")
        rc, log = quiet(lambda: run_publish(content, articles_json, False, fake_head, lambda c: 1, base))
        eq(rc, 1, "publish fails when gcloud fails")

        # articles.json out of step with the lock: refuse before uploading.
        stale = dict(lock["novo.mp4"], object="articles/0000000000000000/novo.mp4")
        articles_json.write_text(
            json.dumps({"schemaVersion": 1, "mediaBaseUrl": base, "media": [stale], "articles": []}),
            encoding="utf-8",
        )
        ran.clear()
        rc, log = quiet(lambda: run_publish(content, articles_json, False, fake_head, fake_gcloud, base))
        eq((rc, ran), (1, []), "publish refuses when articles.json and media.json disagree")

        # A host that is not GCS: publish explains, check still works.
        rc, log = quiet(lambda: run_publish(content, articles_json, False, fake_head, fake_gcloud, "https://media.example.org/"))
        eq((rc, ran), (1, []), "publish refuses a non-GCS base URL instead of guessing")

        # An articles.json from before the feature has no media list to vouch for.
        articles_json.write_text(json.dumps({"schemaVersion": 1, "articles": []}), encoding="utf-8")
        eq(quiet(lambda: run_check(articles_json, fake_head))[0], 1, "check fails on an articles.json without mediaBaseUrl")
        articles_json.write_text(json.dumps({"schemaVersion": 1, "mediaBaseUrl": base, "media": [], "articles": []}), encoding="utf-8")
        eq(quiet(lambda: run_check(articles_json, fake_head))[0], 0, "check passes when nothing is downloadable")

    if failures:
        print("self-test FAILED:", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1
    print("self-test OK — publish planning, upload command, HEAD verification (no network)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(
        description="Publish / verify the downloadable article media listed in articles.json"
    )
    ap.add_argument("command", nargs="?", choices=("check", "publish"))
    ap.add_argument(
        "--dry-run",
        action="store_true",
        help="publish: show what would be uploaded, upload nothing",
    )
    ap.add_argument(
        "--self-test",
        action="store_true",
        help="run the offline assertions (fake HTTP, fake gcloud) and exit",
    )
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if args.command == "check":
        return run_check(ba.OUTPUT_JSON)
    if args.command == "publish":
        return run_publish(ba.CONTENT_DIR, ba.OUTPUT_JSON, args.dry_run)
    ap.error("expected `check`, `publish` or --self-test")
    return 2


if __name__ == "__main__":
    sys.exit(main())
