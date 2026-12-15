#!/usr/bin/env python3
"""Build src/app/MergulhoVirtual/Assets/Resources/articles.json from content/articles/*.md.

The app ships NO Markdown parser. This script IS the renderer: it parses the
constrained authoring subset at BUILD time and emits typed block JSON that
`ArticleLibrary` reads with `JsonUtility`. Malformed authoring therefore fails
HERE — on a developer's machine, with a file name and a line number — instead of
on a phone at a beach. See docs/educational-content-options.md §6.1 and §13.

It also maintains the DOWNLOADABLE-MEDIA lock: photos and videos dropped in
content/articles/media/ are hashed into content/articles/media.json (committed;
the binaries are git-ignored and live in a public bucket), and every entry an
article references is emitted into articles.json with its size and SHA-256 so
the app can download and verify it after install. Uploading is NOT done here —
this script never touches the network; see tools/articles_media.py.

Usage:
    python3 tools/build_articles.py              # build and write (make articles)
    python3 tools/build_articles.py --check      # validate only, write nothing (CI)
    python3 tools/build_articles.py --verbose    # per-article block counts
    python3 tools/build_articles.py --self-test  # parser/escaping assertions + the media
                                                 # lock end to end in a temp dir (offline)

Stdlib only — no PyYAML, no Markdown library, no venv (same constraint as
tools/generate_firestore_indexes.py). Never opens Unity; safe with the Editor
open, though Unity will reimport articles.json the next time it has focus.

Determinism is a requirement, not a nicety: files are visited in sorted order,
field order is explicit, and an unchanged corpus rewrites nothing at all (the
write is skipped when the bytes match), so `make articles` twice in a row
produces a byte-identical file and no spurious Unity reimport.
"""

from __future__ import annotations

import argparse
import contextlib
import hashlib
import io
import json
import re
import shutil
import sys
import tempfile
import unicodedata
import uuid
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

# ---------------------------------------------------------------------------
# Paths
# ---------------------------------------------------------------------------

REPO_ROOT = Path(__file__).resolve().parents[1]
CONTENT_DIR = REPO_ROOT / "content" / "articles"
CONTENT_IMAGES_DIR = CONTENT_DIR / "images"
# Downloadable media: the binaries (git-ignored) and their committed lock file.
# Both are derived from the content dir so a test can point the build at a temp tree.
MEDIA_DIR_NAME = "media"
MEDIA_LOCK_NAME = "media.json"

UNITY_RESOURCES = REPO_ROOT / "src" / "app" / "MergulhoVirtual" / "Assets" / "Resources"
OUTPUT_JSON = UNITY_RESOURCES / "articles.json"
ARTICLE_IMAGES_DIR = UNITY_RESOURCES / "Articles"
ANIMALS_DIR = UNITY_RESOURCES / "Animals"
PLACES_JSON = UNITY_RESOURCES / "places.json"

# Cloned (with a fresh GUID) so a file this script installs imports with the
# right settings without anyone opening the Editor — the populate_animals.py
# trick. Any existing .meta of the right kind works as the template.
SPRITE_META_TEMPLATE = ANIMALS_DIR / "tiger_shark.jpg.meta"       # TextureImporter, Sprite
TEXTASSET_META_TEMPLATE = UNITY_RESOURCES / "beaches_content.json.meta"  # TextScriptImporter
FOLDER_META_TEMPLATE = UNITY_RESOURCES / "Animals.meta"           # DefaultImporter, folderAsset

# ---------------------------------------------------------------------------
# The declarative half — the authoring vocabulary, all in one place
# ---------------------------------------------------------------------------

SCHEMA_VERSION = 1
GENERATED_NOTE = (
    "tools/build_articles.py — do not hand-edit; "
    "edit content/articles/*.md and run `make articles`"
)

# --- Downloadable media ----------------------------------------------------
#
# THE hosting constant. Download URL = MEDIA_BASE_URL + entry["object"]. It is
# emitted into articles.json as `mediaBaseUrl` and baked into every downloadable
# video block's `url`, so moving the files (another bucket, Cloudflare R2, …) is:
# copy the objects keeping their paths, edit this one line, `make articles`,
# `make articles-media-check`. Must be https:// and end with "/".
MEDIA_BASE_URL = "https://storage.googleapis.com/conteudos-educacionais/"

# An article references a downloadable file as `media/<file name>`; anything else
# keeps its old meaning (a bundled Resources path, or an https:// stream URL).
MEDIA_REF_PREFIX = "media/"

# Extension -> kind. This is the whole set the app can use: its image decoder
# reads JPEG and PNG and nothing else, and its video player is fed MP4.
MEDIA_KINDS = {".jpg": "image", ".jpeg": "image", ".png": "image", ".mp4": "video"}

MEDIA_LOCK_SCHEMA_VERSION = 1
MEDIA_LOCK_NOTE = (
    "Lock file for content/articles/media/ — maintained by `make articles` "
    "(tools/build_articles.py). The binaries are git-ignored and live in the "
    "bucket; this file is what gets committed. `object` is the only field meant "
    "to be edited by hand (it is kept for as long as `sha256` still matches)."
)
MEDIA_ENTRY_FIELDS = ("id", "kind", "object", "sha256", "bytes")

# New entries are content-addressed: articles/<first 16 hex of sha256>/<file name>.
# A replaced file therefore gets a NEW url and the old object stays valid for
# every APK already in the field that points at it.
MEDIA_OBJECT_PREFIX = "articles"
MEDIA_OBJECT_HASH_CHARS = 16

# The id is the file name. Lowercase ASCII only: it ends up in a URL and as a
# file name in the app's download cache, and a case-insensitive filesystem
# (Windows, macOS) would otherwise let `Foto.jpg` and `foto.jpg` collide.
MEDIA_ID_RE = re.compile(r"^[a-z0-9][a-z0-9._-]*$")
# `object` may be hand-edited, so it is checked too: URL-safe characters only,
# so MEDIA_BASE_URL + object is always a URL that needs no percent-encoding.
MEDIA_OBJECT_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*(/[A-Za-z0-9][A-Za-z0-9._-]*)*$")
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")

# The app decodes a downloaded photo into a texture at full size, so the long
# edge is capped (hard error); the byte size is only a download-cost smell.
MAX_IMAGE_EDGE_PX = 2048
LARGE_IMAGE_BYTES = 1_500_000

# Files that may sit in content/articles/media/ without being media.
MEDIA_DIR_IGNORED = {"README.md", "Thumbs.db"}

# Front matter. `id`/`title`/`summary`/`category` are required; the rest optional.
# Unknown keys are a hard ERROR: front matter is strictly typed, and a typo'd
# key (`titel:`) must fail loudly rather than silently drop the value.
FRONT_MATTER_REQUIRED = ("id", "title", "summary", "category")
FRONT_MATTER_OPTIONAL = ("hero", "heroCredit", "order", "updated")
FRONT_MATTER_KEYS = FRONT_MATTER_REQUIRED + FRONT_MATTER_OPTIONAL

DEFAULT_ORDER = 1000

CALLOUT_TONES = ("info", "warning", "success", "error")

# `@name[arg]` and `@name[arg](url)`. The registry is the whole directive
# vocabulary — anything else is an "unknown directive" error.
DIRECTIVES = {
    "especie": {"takes_url": False},
    "praia": {"takes_url": False},
    "video": {"takes_url": True},
}

# Resources.Load<Sprite> resolves without an extension, so the build has to try
# each importable extension to confirm the asset exists on disk.
IMAGE_EXTENSIONS = (".jpg", ".jpeg", ".png")

# The complete DTO field union from the contract, in emission order. A block
# dict may only contain keys from this tuple, and always emits them in this
# order, so the JSON is stable across runs and across Python versions.
BLOCK_FIELD_ORDER = (
    "type",
    "level",
    "text",
    "items",
    "tone",
    "attribution",
    "src",
    "caption",
    "credit",
    "url",
    "title",
    "key",
    "name",
    # Last on purpose: a block that uses no downloadable media serialises
    # exactly as it did before the field existed.
    "media",
)

ARTICLE_FIELD_ORDER = (
    "id",
    "title",
    "summary",
    "category",
    "heroImage",
    "heroMedia",
    "heroCredit",
    "order",
    "updated",
    "wordCount",
    "blocks",
)

# Warnings only — these are style smells, not malformed input.
LONG_PARAGRAPH_CHARS = 1200

# The whole of the escaping rule: an author's `<` is emitted as this exact
# sequence. See `escape_text` for why it is `<noparse>` per character and why
# `&` and `>` need nothing at all.
ESCAPED_LT = "<noparse><</noparse>"

# Emitted text may contain these tags and nothing else — plus `ESCAPED_LT`,
# which is an opening tag, a bare `<` and a closing tag that only mean anything
# together, so `check_emitted_tags` consumes it as one unit. Asserted after
# generation, which is the last line of defence against an escaping bug shipping
# a live tag into UI Toolkit's rich-text generator.
ALLOWED_TAG_RE = re.compile(r'</?b>|</?i>|</?u>|</a>|<a href="https://[^\s"<>]*">')

# UI Toolkit's `<a href>`/`<link>` tags carry a 256-character limit
# (docs/educational-content-options.md §"What UI Toolkit rich text can and
# cannot do"). Past it the tag is silently truncated, so reject at build time.
MAX_LINK_HREF_CHARS = 256

ID_RE = re.compile(r"^[a-z0-9]+(-[a-z0-9]+)*$")
ISO_DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
# Deliberately narrow: no quotes, no angle brackets, no whitespace, so a URL can
# never break out of the `href="…"` attribute we build around it.
URL_RE = re.compile(r"^https://[^\s\"'<>()]+$")

FRONT_MATTER_FENCE = "---"
FM_LINE_RE = re.compile(r"^([A-Za-z][A-Za-z0-9_]*)\s*:\s*(.*)$")

HEADING_RE = re.compile(r"^(#{1,6})\s*(.*)$")
CALLOUT_RE = re.compile(r"^>\s*\[!([A-Za-z]+)\]\s*(.*)$")
QUOTE_RE = re.compile(r"^>\s?(.*)$")
ATTRIBUTION_RE = re.compile(r"^\s*(?:—|–|--)\s*(.+)$")
BULLET_RE = re.compile(r"^[-*]\s+(.+)$")
NUMBERED_RE = re.compile(r"^\d+[.)]\s+(.+)$")
IMAGE_RE = re.compile(r'^!\[(.*)\]\(\s*([^\s)]+?)(?:\s+"([^"]*)")?\s*\)$')
DIRECTIVE_RE = re.compile(r"^@([A-Za-z]+)\[(.*?)\](?:\((.*?)\))?$")
HRULE_RE = re.compile(r"^(?:-{3,}|\*{3,}|_{3,})$")
COMMENT_OPEN_RE = re.compile(r"^\s*<!--")

INLINE_LINK_RE = re.compile(r"\[([^\]\n]+)\]\(([^)\s]*)\)")
BOLD_RE = re.compile(r"\*\*(?=\S)(.+?)(?<=\S)\*\*", re.S)
ITALIC_STAR_RE = re.compile(r"(?<!\*)\*(?=\S)([^*\n]+?)(?<=\S)\*(?!\*)")
ITALIC_UNDER_RE = re.compile(r"(?<![A-Za-z0-9_])_(?=\S)([^_\n]+?)(?<=\S)_(?![A-Za-z0-9_])")

# Placeholder sentinel for link extraction. Control characters are stripped from
# every source file on read, so this byte cannot occur in author text.
SENTINEL = "\x00"
SENTINEL_RE = re.compile(r"\x00(\d+)\x00")


# ---------------------------------------------------------------------------
# Diagnostics
# ---------------------------------------------------------------------------


def shown_path(path: Path) -> str:
    """Repo-relative when the path is inside the repo, as given otherwise."""
    try:
        return str(path.relative_to(REPO_ROOT))
    except ValueError:
        return str(path)


class Diagnostics:
    """Collects every problem instead of stopping at the first one — a single
    run should tell the author everything that is wrong with their file."""

    def __init__(self) -> None:
        self.errors: List[str] = []
        self.warnings: List[str] = []

    def error(self, path: Optional[Path], line: Optional[int], message: str) -> None:
        self.errors.append(self._fmt(path, line, message))

    def warn(self, path: Optional[Path], line: Optional[int], message: str) -> None:
        self.warnings.append(self._fmt(path, line, message))

    @staticmethod
    def _fmt(path: Optional[Path], line: Optional[int], message: str) -> str:
        if path is None:
            return message
        shown = shown_path(path)
        where = f"{shown}:{line}" if line else f"{shown}"
        return f"{where}: {message}"

    @property
    def ok(self) -> bool:
        return not self.errors

    def report(self) -> None:
        for w in self.warnings:
            print(f"  warning: {w}", file=sys.stderr)
        for e in self.errors:
            print(f"  ERROR:   {e}", file=sys.stderr)


# ---------------------------------------------------------------------------
# Inline formatting — escaping FIRST, then our own tags
# ---------------------------------------------------------------------------


def escape_text(raw: str) -> str:
    """Neutralise the ONE character that could otherwise become markup: `<`.

    This runs BEFORE any of our tags are inserted, so an author typing `<b>` or
    `<color=red>` gets literal text, never a tag the UI Toolkit rich-text
    generator would honour.

    **Why this is not HTML escaping.** UI Toolkit's text generator does not
    decode named HTML entities, so `&amp;` renders as the five literal
    characters `&amp;` — verified in a render, not assumed. The old rule escaped
    `&`, `<` and `>`, and two thirds of it were both wrong on screen and
    unnecessary: the only character that can open a tag is `<`; `&` and `>` are
    inert on their own and are emitted literally.

    `<` is wrapped in `<noparse>…</noparse>` — a tag Unity 6000.3's supported
    table lists (docs/educational-content-options.md) which suspends tag parsing
    for its contents. Wrapping is **per character**, which is what makes it
    provably injection-proof: an author typing `</noparse>` yields
    `<noparse><</noparse>/noparse>`, whose noparse region holds exactly one `<`,
    so the rest is literal text and nothing can escape the region.
    """
    return raw.replace("<", ESCAPED_LT)


def render_inline(
    raw: str, diag: Diagnostics, path: Path, line: int
) -> str:
    """escape → extract links → emphasis → restore links.

    Links are pulled out to sentinels before emphasis runs, because a URL may
    legitimately contain `_` or `*` (`.../a_b_c.mp4`) and the emphasis regexes
    would otherwise mangle the href.
    """
    text = escape_text(raw)

    stash: List[str] = []

    def take_link(m: "re.Match[str]") -> str:
        label, url = m.group(1), m.group(2)
        if not URL_RE.match(url):
            diag.error(
                path,
                line,
                f"link URL must be an https:// URL with no spaces or quotes: {url!r}",
            )
            # Keep the label so the rest of the line still validates.
            stash.append(apply_emphasis(label))
            return f"{SENTINEL}{len(stash) - 1}{SENTINEL}"
        if len(url) > MAX_LINK_HREF_CHARS:
            diag.error(
                path,
                line,
                f"link URL is {len(url)} characters — UI Toolkit truncates an "
                f"<a href> past {MAX_LINK_HREF_CHARS}, which would ship a link "
                f"that opens the wrong page. Shorten it: {url!r}",
            )
            stash.append(apply_emphasis(label))
            return f"{SENTINEL}{len(stash) - 1}{SENTINEL}"
        # `<u>` around the visible text, because an `<a href>` span gets NO
        # visual treatment of its own — no colour, no underline — and USS cannot
        # reach inside one, so without this the reader cannot tell the words are
        # tappable (verified in a render). `<u>` is a supported tag and carries
        # no colour, so it does not smuggle a literal past the token-discipline
        # rule the way `<color=…>` would.
        stash.append(f'<a href="{url}"><u>{apply_emphasis(label)}</u></a>')
        return f"{SENTINEL}{len(stash) - 1}{SENTINEL}"

    text = INLINE_LINK_RE.sub(take_link, text)
    text = apply_emphasis(text)
    text = SENTINEL_RE.sub(lambda m: stash[int(m.group(1))], text)
    return text


def apply_emphasis(text: str) -> str:
    """`**bold**` then `*italic*` / `_italic_`. Bold must run first or its inner
    asterisks get eaten by the italic pattern."""
    text = BOLD_RE.sub(lambda m: f"<b>{m.group(1)}</b>", text)
    text = ITALIC_STAR_RE.sub(lambda m: f"<i>{m.group(1)}</i>", text)
    text = ITALIC_UNDER_RE.sub(lambda m: f"<i>{m.group(1)}</i>", text)
    return text


def plain_text(rendered: str) -> str:
    """Strip our own tags and undo the escaping, for word counting.

    The escaped `<` has to be taken out of the way FIRST: to a `<[^>]*>` regex
    `<noparse><</noparse>` looks like two tags, so stripping before unescaping
    eats the author's character, and unescaping before stripping hands the
    stripper a bare `<` to pair with the next `>` in the sentence. `\x01` is safe
    as the guard for the same reason SENTINEL is: `read_lines` strips every
    control character from every source file.
    """
    guarded = rendered.replace(ESCAPED_LT, "\x01")
    bare = re.sub(r"<[^>]*>", "", guarded)
    return bare.replace("\x01", "<")


def check_emitted_tags(value: str, diag: Diagnostics, path: Path, where: str) -> None:
    """Assert every `<` in an emitted string is one we put there.

    The invariant, stated exactly: a `<` may only begin one of our own tags
    (`<b> <i> <u> <a href="https://…">` and their closers) or the escape
    sequence `ESCAPED_LT`. Anything else is a raw author character that reached
    the output, i.e. an escaping regression.

    This is a left-to-right scan rather than a `finditer` over `<[^>]*>` because
    neither half of the rule survives that regex: `ESCAPED_LT` reads to it as two
    separate tags that are only legal together, and a bare `<` with no `>`
    after it — the most dangerous case, since it opens a tag the generator will
    hunt a closer for — matches nothing at all and would have passed silently.
    """
    i, n = 0, len(value)
    while i < n:
        if value[i] != "<":
            i += 1
            continue
        if value.startswith(ESCAPED_LT, i):
            i += len(ESCAPED_LT)
            continue
        m = ALLOWED_TAG_RE.match(value, i)
        if m:
            i = m.end()
            continue
        end = value.find(">", i)
        shown = value[i : end + 1] if end >= 0 else value[i : i + 32]
        diag.error(
            path,
            None,
            f"internal: disallowed markup {shown!r} in emitted {where} "
            f"— escaping regression, do not ship",
        )
        i += 1


# ---------------------------------------------------------------------------
# Reading and front matter
# ---------------------------------------------------------------------------


def read_lines(path: Path) -> List[str]:
    """Read a source file as a list of lines with control characters removed.

    Stripping Cc (minus tab) keeps the SENTINEL byte impossible in author text,
    and normalises CRLF away so the block parser only ever sees `\\n`.
    """
    raw = path.read_text(encoding="utf-8")
    raw = raw.replace("\r\n", "\n").replace("\r", "\n")
    cleaned = "".join(
        ch for ch in raw if ch == "\n" or ch == "\t" or unicodedata.category(ch) != "Cc"
    )
    return cleaned.split("\n")


def strip_quotes(value: str) -> str:
    value = value.strip()
    if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
        return value[1:-1]
    return value


def parse_front_matter(
    lines: List[str], diag: Diagnostics, path: Path
) -> Tuple[Dict[str, str], int]:
    """Line-based `key: value` front matter between `---` fences.

    Returns (values, first body line index). An unterminated block is a hard
    error — without it the whole article would silently become front matter.

    Blank lines and HTML comment blocks are allowed BEFORE the opening fence, so
    an authoring note (`<!-- CONTEÚDO DE EXEMPLO -->`) can sit at the very top of
    the file where a reader will actually see it.
    """
    open_at = 0
    while open_at < len(lines):
        stripped = lines[open_at].strip()
        if not stripped:
            open_at += 1
            continue
        if COMMENT_OPEN_RE.match(lines[open_at]):
            while open_at < len(lines) and "-->" not in lines[open_at]:
                open_at += 1
            open_at += 1
            continue
        break

    if open_at >= len(lines) or lines[open_at].strip() != FRONT_MATTER_FENCE:
        diag.error(
            path,
            open_at + 1,
            "missing front matter — the file must open with a `---` line "
            "(HTML comments and blank lines may precede it)",
        )
        return {}, 0

    values: Dict[str, str] = {}
    for i in range(open_at + 1, len(lines)):
        line = lines[i]
        if line.strip() == FRONT_MATTER_FENCE:
            return values, i + 1
        if not line.strip():
            continue
        m = FM_LINE_RE.match(line)
        if not m:
            diag.error(
                path, i + 1, f"front matter must be `key: value`, got {line.strip()!r}"
            )
            continue
        key, value = m.group(1), strip_quotes(m.group(2))
        if key not in FRONT_MATTER_KEYS:
            diag.error(
                path,
                i + 1,
                f"unknown front-matter key {key!r} — allowed: "
                f"{', '.join(FRONT_MATTER_KEYS)}",
            )
            continue
        if key in values:
            diag.error(path, i + 1, f"front-matter key {key!r} appears twice")
            continue
        values[key] = value

    diag.error(
        path,
        len(lines),
        "unterminated front matter — no closing `---` line was found",
    )
    return values, len(lines)


# ---------------------------------------------------------------------------
# Image / reference resolution
# ---------------------------------------------------------------------------


class ResourceIndex:
    """Knows what `Resources.Load` will find, and what the beach/species keys are."""

    def __init__(
        self,
        diag: Diagnostics,
        images_dir: Path = CONTENT_IMAGES_DIR,
        media: Optional["MediaLibrary"] = None,
    ) -> None:
        self.diag = diag
        self.species_keys = self._load_species_keys()
        self.beach_names = self._load_beach_names()
        # Images the author dropped in content/articles/images/ count as
        # resolvable even in --check mode, where nothing is copied yet.
        self.pending_images = self._scan_pending_images(images_dir)
        # Downloadable media (`media/<file>` references). Always present, so a
        # parser never has to ask whether the feature is "on": with no lock and
        # no folder it is simply empty and every media/ reference is unresolved.
        self.media = media if media is not None else MediaLibrary.empty(diag)

    @staticmethod
    def _load_species_keys() -> set:
        if not ANIMALS_DIR.is_dir():
            return set()
        return {p.stem for p in sorted(ANIMALS_DIR.glob("*.asset"))}

    def _load_beach_names(self) -> set:
        if not PLACES_JSON.is_file():
            self.diag.warn(None, None, f"{PLACES_JSON} not found — @praia[] unchecked")
            return set()
        try:
            data = json.loads(PLACES_JSON.read_text(encoding="utf-8"))
        except Exception as exc:  # pragma: no cover - corrupt repo state
            self.diag.warn(None, None, f"could not read places.json ({exc})")
            return set()
        # places.json is a bare top-level array; `name` is the machine key
        # (NOT displayName — the resolver, the spawner and the backend all key
        # on `name`, so an article must reference that spelling).
        return {str(p.get("name", "")) for p in data if p.get("name")}

    @staticmethod
    def _scan_pending_images(images_dir: Path) -> Dict[str, Path]:
        if not images_dir.is_dir():
            return {}
        found: Dict[str, Path] = {}
        for p in sorted(images_dir.iterdir()):
            if p.is_file() and p.suffix.lower() in IMAGE_EXTENSIONS:
                found[p.stem] = p
        return found

    def sprite_exists(self, src: str) -> bool:
        """`src` is a Resources path without extension, e.g. Beaches/praia_do_sancho."""
        if not src or src.startswith("/") or ".." in src.split("/"):
            return False
        candidate = UNITY_RESOURCES / src
        for ext in IMAGE_EXTENSIONS:
            if candidate.with_suffix(ext).is_file():
                return True
        # Not installed yet, but the author has the file staged for install.
        head, _, tail = src.rpartition("/")
        return head == "Articles" and tail in self.pending_images


# ---------------------------------------------------------------------------
# Downloadable media — content/articles/media/ + content/articles/media.json
# ---------------------------------------------------------------------------
#
# The binaries are too big for git (the plan is ~100 items / ~10 GB), so the
# bucket is the home of the bytes and the repo holds a LOCK: one entry per file
# with its bucket path, size and SHA-256. Everything here is offline — hashing
# and header parsing only. Uploading and the HTTP check live in
# tools/articles_media.py, so `make articles` / `make articles-check` cannot
# reach the network even by accident.


def media_url(entry: Dict[str, Any]) -> str:
    """The public download (and streaming) URL of a lock entry."""
    return MEDIA_BASE_URL + entry["object"]


def media_kind_for(name: str) -> Optional[str]:
    return MEDIA_KINDS.get(Path(name).suffix.lower())


def default_media_object(sha256: str, name: str) -> str:
    return f"{MEDIA_OBJECT_PREFIX}/{sha256[:MEDIA_OBJECT_HASH_CHARS]}/{name}"


def hash_file(path: Path) -> Tuple[str, int]:
    """(sha256 hex, size in bytes), streamed — a video can be hundreds of MB."""
    digest = hashlib.sha256()
    size = 0
    with open(path, "rb") as fh:
        while True:
            chunk = fh.read(1 << 20)
            if not chunk:
                break
            digest.update(chunk)
            size += len(chunk)
    return digest.hexdigest(), size


PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
JPEG_SOI = b"\xff\xd8"
# SOF0..SOF15 carry the frame size; these three share the 0xCn range but are
# not frame headers (Huffman tables, a reserved JPEG extension, arithmetic
# conditioning), so they must be skipped like any other segment.
JPEG_NOT_SOF = (0xC4, 0xC8, 0xCC)


def read_image_header(path: Path) -> Tuple[str, int, int]:
    """("jpeg" | "png", width, height) read from the file's own bytes.

    Stdlib only, so the header is parsed by hand: a PNG's size is the first
    eight bytes of its mandatory first chunk (IHDR); a JPEG's is in its frame
    header (SOFn), found by walking the marker segments. Raises ValueError with
    an author-readable reason for anything that is not a readable JPEG or PNG —
    the EXTENSION is deliberately not consulted, because a WebP or HEIC renamed
    to `.jpg` uploads fine and then fails to decode on the phone.
    """
    with open(path, "rb") as fh:
        head = fh.read(24)
        if head.startswith(PNG_SIGNATURE):
            if len(head) < 24 or head[12:16] != b"IHDR":
                raise ValueError("it starts like a PNG but has no IHDR header (truncated?)")
            width = int.from_bytes(head[16:20], "big")
            height = int.from_bytes(head[20:24], "big")
            if width <= 0 or height <= 0:
                raise ValueError("the PNG header declares a zero-sized image")
            return "png", width, height
        if not head.startswith(JPEG_SOI):
            raise ValueError("its first bytes are neither a JPEG nor a PNG signature")
        fh.seek(2)
        while True:
            byte = fh.read(1)
            if not byte:
                raise ValueError("it starts like a JPEG but ends before a frame header")
            if byte != b"\xff":
                continue
            marker = fh.read(1)
            while marker == b"\xff":  # fill bytes before a marker are legal
                marker = fh.read(1)
            if not marker:
                raise ValueError("it starts like a JPEG but ends before a frame header")
            code = marker[0]
            if code in (0x00, 0x01, 0xD8) or 0xD0 <= code <= 0xD7:
                continue  # stuffed byte / standalone markers: no length follows
            if code in (0xD9, 0xDA):
                raise ValueError("the JPEG has image data but no frame header")
            raw_len = fh.read(2)
            if len(raw_len) < 2:
                raise ValueError("it starts like a JPEG but ends before a frame header")
            seg_len = int.from_bytes(raw_len, "big")
            if seg_len < 2:
                raise ValueError("the JPEG has a corrupt segment length")
            if 0xC0 <= code <= 0xCF and code not in JPEG_NOT_SOF:
                frame = fh.read(5)  # precision(1) height(2) width(2)
                if len(frame) < 5:
                    raise ValueError("the JPEG frame header is truncated")
                height = int.from_bytes(frame[1:3], "big")
                width = int.from_bytes(frame[3:5], "big")
                if width <= 0 or height <= 0:
                    raise ValueError("the JPEG frame header declares a zero-sized image")
                return "jpeg", width, height
            fh.seek(seg_len - 2, 1)


def suggest_media_name(name: str) -> str:
    """A legal id close to `name`, for the "rename it" error."""
    ascii_name = (
        unicodedata.normalize("NFKD", name).encode("ascii", "ignore").decode("ascii")
    )
    stem, dot, ext = ascii_name.lower().rpartition(".")
    stem = re.sub(r"[^a-z0-9._-]+", "-", stem).strip("-._") or "arquivo"
    return f"{stem}{dot}{ext}"


def scan_media_dir(media_dir: Path, diag: Diagnostics) -> Dict[str, Path]:
    """id (= file name) -> path, for every usable file in content/articles/media/."""
    if not media_dir.is_dir():
        return {}
    found: Dict[str, Path] = {}
    for p in sorted(media_dir.iterdir()):
        name = p.name
        if name.startswith(".") or name in MEDIA_DIR_IGNORED:
            continue
        if p.is_dir():
            diag.warn(
                p, None, "subfolders of media/ are ignored — a media id is a flat file name"
            )
            continue
        if not p.is_file():
            continue
        if media_kind_for(name) is None:
            diag.error(
                p,
                None,
                f"unsupported media type {p.suffix or name!r} — the app can use "
                f".jpg/.jpeg/.png photos and .mp4 videos and nothing else. "
                f"Convert the file, or take it out of this folder",
            )
            continue
        if not MEDIA_ID_RE.match(name):
            diag.error(
                p,
                None,
                f"a media file name must be lowercase ASCII letters, digits, "
                f"`.`, `_` or `-` (it becomes the media id, a URL segment and a "
                f"file name on the phone) — rename it, e.g. to "
                f"{suggest_media_name(name)!r}",
            )
            continue
        found[name] = p
    return found


def media_entry_problem(raw: Any) -> Optional[str]:
    """Why `raw` is not a well-formed lock entry, or None when it is."""
    if not isinstance(raw, dict):
        return "an entry must be a JSON object"
    missing = [k for k in MEDIA_ENTRY_FIELDS if k not in raw]
    if missing:
        return f"missing field(s): {', '.join(missing)}"
    unknown = sorted(set(raw) - set(MEDIA_ENTRY_FIELDS))
    if unknown:
        return f"unknown field(s): {', '.join(unknown)}"
    name = raw["id"]
    if not isinstance(name, str) or not MEDIA_ID_RE.match(name):
        return f"id {name!r} is not a lowercase media file name"
    kind = media_kind_for(name)
    if kind is None:
        return f"id {name!r} must end in {', '.join(sorted(MEDIA_KINDS))}"
    if raw["kind"] != kind:
        return f"{name}: kind {raw['kind']!r} does not match the extension (expected {kind!r})"
    obj = raw["object"]
    if not isinstance(obj, str) or not MEDIA_OBJECT_RE.match(obj):
        return (
            f"{name}: object {obj!r} must be a bucket path of URL-safe characters "
            f"(letters, digits, `.`, `_`, `-`, `/`) with no leading slash"
        )
    if not isinstance(raw["sha256"], str) or not SHA256_RE.match(raw["sha256"]):
        return f"{name}: sha256 must be 64 lowercase hex characters"
    size = raw["bytes"]
    if isinstance(size, bool) or not isinstance(size, int) or size <= 0:
        return f"{name}: bytes must be a positive integer"
    return None


def load_media_lock(lock_path: Path, diag: Diagnostics) -> Dict[str, Dict[str, Any]]:
    """id -> entry from media.json. A missing file is an empty lock; a malformed
    one is a hard error (never silently discarded — it is the only record of
    where the published files live)."""
    if not lock_path.is_file():
        return {}
    try:
        data = json.loads(lock_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        diag.error(lock_path, None, f"not readable as JSON ({exc}) — fix it or restore it from git")
        return {}
    raw_entries = data.get("media") if isinstance(data, dict) else None
    if not isinstance(raw_entries, list):
        diag.error(lock_path, None, "expected a JSON object with a `media` array")
        return {}
    entries: Dict[str, Dict[str, Any]] = {}
    for i, raw in enumerate(raw_entries):
        problem = media_entry_problem(raw)
        if problem:
            diag.error(lock_path, None, f"media[{i}]: {problem}")
            continue
        if raw["id"] in entries:
            diag.error(lock_path, None, f"media[{i}]: duplicate id {raw['id']!r}")
            continue
        entries[raw["id"]] = {k: raw[k] for k in MEDIA_ENTRY_FIELDS}
    return entries


def serialize_media_lock(entries: Dict[str, Dict[str, Any]]) -> str:
    """Sorted by id, fixed field order, LF, trailing newline — byte-stable."""
    payload = {
        "schemaVersion": MEDIA_LOCK_SCHEMA_VERSION,
        "_note": MEDIA_LOCK_NOTE,
        "media": [
            {k: entries[name][k] for k in MEDIA_ENTRY_FIELDS} for name in sorted(entries)
        ],
    }
    return json.dumps(payload, ensure_ascii=False, indent=2, sort_keys=False) + "\n"


class MediaLibrary:
    """The lock, reconciled with whatever binaries this machine happens to have.

    For each file present in content/articles/media/ the entry is (re)computed
    from the bytes. An entry whose file is ABSENT is trusted exactly as written:
    the binaries are git-ignored, so a clone without them — CI, another
    developer — must still build the same articles.json.

    The sticky-object rule: when a file's SHA-256 still matches its lock entry,
    the entry's `object` is kept untouched, whatever it says. That is what lets
    an entry point at an object that already lives elsewhere in the bucket (the
    hand-edited `videos/…` path of the first video). Only a CHANGED hash
    recomputes `object`, to a fresh content-addressed path.
    """

    def __init__(self, content_dir: Optional[Path], diag: Diagnostics) -> None:
        self.diag = diag
        self.referenced: set = set()
        self.changes: List[str] = []
        # ids whose local file already produced an error: references to them
        # stay quiet instead of piling an "unresolved" on top of the real cause.
        self.broken: set = set()
        self.locked: Dict[str, Dict[str, Any]] = {}
        self.local: Dict[str, Path] = {}
        self.entries: Dict[str, Dict[str, Any]] = {}
        self.media_dir: Optional[Path] = None
        self.lock_path: Optional[Path] = None
        if content_dir is None:
            return
        self.media_dir = content_dir / MEDIA_DIR_NAME
        self.lock_path = content_dir / MEDIA_LOCK_NAME
        self.locked = load_media_lock(self.lock_path, diag)
        self.local = scan_media_dir(self.media_dir, diag)
        self.entries = {name: dict(entry) for name, entry in self.locked.items()}
        for name in sorted(self.local):
            self._lock_local_file(name, self.local[name])

    @classmethod
    def empty(cls, diag: Diagnostics) -> "MediaLibrary":
        return cls(None, diag)

    # -- reconciling one local file ----------------------------------------

    def _lock_local_file(self, name: str, path: Path) -> None:
        kind = MEDIA_KINDS[path.suffix.lower()]
        try:
            sha, size = hash_file(path)
        except OSError as exc:
            self.diag.error(path, None, f"could not read the file ({exc})")
            self.broken.add(name)
            return
        if size == 0:
            self.diag.error(path, None, "the file is empty")
            self.broken.add(name)
            return
        if not self._validate_local_file(kind, path, size):
            self.broken.add(name)

        previous = self.locked.get(name)
        if previous is not None and previous["sha256"] == sha:
            obj = previous["object"]  # sticky: same bytes, same home
        else:
            obj = default_media_object(sha, name)
        entry = {"id": name, "kind": kind, "object": obj, "sha256": sha, "bytes": size}
        if previous is None:
            self.changes.append(f"+ {name} (new) -> {obj}")
        elif previous != entry:
            what = "content changed" if previous["sha256"] != sha else "entry corrected"
            self.changes.append(f"~ {name} ({what}) -> {obj}")
        self.entries[name] = entry

    def _validate_local_file(self, kind: str, path: Path, size: int) -> bool:
        """Checks that need the bytes, so they run only where the file is."""
        if kind == "video":
            try:
                with open(path, "rb") as fh:
                    head = fh.read(12)
            except OSError:
                head = b""
            if head[4:8] != b"ftyp":
                self.diag.warn(
                    path,
                    None,
                    "does not start with an MP4 `ftyp` box — check that it is "
                    "really an MP4 (and not, say, a saved error page) before "
                    "publishing it",
                )
            return True

        try:
            fmt, width, height = read_image_header(path)
        except (OSError, ValueError) as exc:
            self.diag.error(
                path,
                None,
                f"not a usable image: {exc}. The app decodes JPEG and PNG only, "
                f"and this check reads the file's bytes, not its extension — "
                f"convert it (WebP, HEIC, AVIF, GIF… will not display)",
            )
            return False
        ok = True
        expected = "png" if path.suffix.lower() == ".png" else "jpeg"
        if fmt != expected:
            right_ext = ".png" if fmt == "png" else ".jpg"
            self.diag.error(
                path,
                None,
                f"the file is a {fmt.upper()} but is named {path.suffix} — rename "
                f"it to {path.stem + right_ext!r} (and update the articles that "
                f"reference it)",
            )
            ok = False
        if max(width, height) > MAX_IMAGE_EDGE_PX:
            self.diag.error(
                path,
                None,
                f"image is {width}x{height} px — the long edge must be at most "
                f"{MAX_IMAGE_EDGE_PX} px (the app decodes it at full size on a "
                f"phone). Resize it and run `make articles` again, e.g. "
                f"`magick {path.name} -resize {MAX_IMAGE_EDGE_PX}x{MAX_IMAGE_EDGE_PX}\\> {path.name}`",
            )
            ok = False
        if size > LARGE_IMAGE_BYTES:
            self.diag.warn(
                path,
                None,
                f"image is {size / 1e6:.1f} MB — over {LARGE_IMAGE_BYTES / 1e6:.1f} MB "
                f"is a slow download on island mobile data; consider a lower "
                f"JPEG quality",
            )
        return ok

    # -- references from articles --------------------------------------------

    def resolve(
        self, ref: str, want_kind: str, path: Path, line: int, what: str
    ) -> Optional[Dict[str, Any]]:
        """The lock entry behind a `media/<name>` reference, or None after
        reporting why there is none. A resolved entry is marked referenced —
        only those are emitted into articles.json."""
        name = ref[len(MEDIA_REF_PREFIX):]
        kind = media_kind_for(name)
        if kind is None or not MEDIA_ID_RE.match(name):
            self.diag.error(
                path,
                line,
                f"{what} {ref!r} is not a media reference — expected "
                f"`media/<file name>` with a lowercase name ending in "
                f"{', '.join(sorted(MEDIA_KINDS))}",
            )
            return None
        if kind != want_kind:
            hint = (
                f"a video goes in `@video[Título]({ref})`"
                if kind == "video"
                else f'a photo goes in `![Legenda]({ref} "Crédito")` or `hero: {ref}`'
            )
            self.diag.error(
                path,
                line,
                f"{what} {ref!r} is {'a video' if kind == 'video' else 'an image'} "
                f"file where {'a video' if want_kind == 'video' else 'an image'} "
                f"is expected — {hint}",
            )
            return None
        if name in self.broken:
            return None
        entry = self.entries.get(name)
        if entry is None:
            self.diag.error(
                path,
                line,
                f"{what} {ref!r} does not resolve: no {name!r} entry in "
                f"content/articles/{MEDIA_LOCK_NAME} and no such file in "
                f"content/articles/{MEDIA_DIR_NAME}/. Drop the file there and "
                f"re-run `make articles`",
            )
            return None
        self.referenced.add(name)
        return entry

    # -- outputs -------------------------------------------------------------

    def referenced_entries(self) -> List[Dict[str, Any]]:
        """What goes into articles.json `media[]`: referenced entries, by id."""
        return [
            {k: self.entries[name][k] for k in MEDIA_ENTRY_FIELDS}
            for name in sorted(self.referenced)
        ]

    def warn_unreferenced(self) -> None:
        for name in sorted(set(self.entries) - self.referenced - self.broken):
            self.diag.warn(
                self.lock_path,
                None,
                f"{name} is not referenced by any article — it stays in the lock "
                f"but is NOT emitted into articles.json (remove the entry, and "
                f"the file, if it is no longer wanted)",
            )

    def lock_text(self) -> str:
        return serialize_media_lock(self.entries)

    def lock_is_current(self) -> bool:
        """True when writing the lock now would change nothing. A lock that does
        not exist is current as long as there is nothing to record."""
        if self.lock_path is None:
            return True
        if not self.lock_path.is_file():
            return not self.entries
        return self.lock_path.read_text(encoding="utf-8") == self.lock_text()

    def write_lock(self) -> bool:
        if self.lock_is_current() or self.lock_path is None:
            return False
        with open(self.lock_path, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(self.lock_text())
        return True


# ---------------------------------------------------------------------------
# Block parsing
# ---------------------------------------------------------------------------


class ArticleParser:
    def __init__(self, path: Path, diag: Diagnostics, index: ResourceIndex) -> None:
        self.path = path
        self.diag = diag
        self.index = index
        self.blocks: List[Dict[str, Any]] = []
        self._para: List[Tuple[int, str]] = []
        self._list_kind: Optional[str] = None
        self._list_items: List[Tuple[int, str]] = []
        self._quote: List[Tuple[int, str]] = []
        self._quote_attribution: Optional[str] = None

    # -- flushing -----------------------------------------------------------

    def _flush_paragraph(self) -> None:
        if not self._para:
            return
        line = self._para[0][0]
        raw = " ".join(t for _, t in self._para).strip()
        self._para = []
        if not raw:
            return
        if len(raw) > LONG_PARAGRAPH_CHARS:
            self.diag.warn(
                self.path,
                line,
                f"paragraph is {len(raw)} characters — consider splitting it "
                f"(over {LONG_PARAGRAPH_CHARS} reads as a wall of text on a phone)",
            )
        self.blocks.append(
            {"type": "paragraph", "text": self._inline(raw, line)}
        )

    def _flush_list(self) -> None:
        if not self._list_items:
            self._list_kind = None
            return
        kind = self._list_kind or "bulletList"
        items = [self._inline(t, ln) for ln, t in self._list_items]
        self._list_items = []
        self._list_kind = None
        self.blocks.append({"type": kind, "items": items})

    def _flush_quote(self) -> None:
        if not self._quote:
            self._quote_attribution = None
            return
        line = self._quote[0][0]
        raw = " ".join(t for _, t in self._quote).strip()
        attribution = self._quote_attribution
        self._quote = []
        self._quote_attribution = None
        if not raw:
            return
        block: Dict[str, Any] = {"type": "quote", "text": self._inline(raw, line)}
        if attribution:
            block["attribution"] = self._inline(attribution, line)
        self.blocks.append(block)

    def _flush_all(self) -> None:
        self._flush_paragraph()
        self._flush_list()
        self._flush_quote()

    def _inline(self, raw: str, line: int) -> str:
        return render_inline(raw, self.diag, self.path, line)

    # -- the line loop ------------------------------------------------------

    def parse(self, lines: List[str], start: int) -> List[Dict[str, Any]]:
        i = start
        n = len(lines)
        while i < n:
            raw_line = lines[i]
            line_no = i + 1
            stripped = raw_line.strip()

            # HTML comments are authoring notes, not content: consumed and never
            # emitted. Only a line that STARTS with `<!--` opens one, so a
            # paragraph that merely mentions `<b>` is untouched.
            if COMMENT_OPEN_RE.match(raw_line):
                self._flush_all()
                while i < n and "-->" not in lines[i]:
                    i += 1
                i += 1
                continue

            if not stripped:
                self._flush_all()
                i += 1
                continue

            if HRULE_RE.match(stripped):
                self.diag.error(
                    self.path,
                    line_no,
                    "horizontal rules are not part of the block vocabulary — "
                    "use a `## Título` heading to separate sections",
                )
                i += 1
                continue

            if stripped.startswith("#"):
                self._flush_all()
                self._parse_heading(stripped, line_no)
                i += 1
                continue

            if stripped.startswith(">"):
                i = self._parse_blockquote(lines, i)
                continue

            if stripped.startswith("@"):
                self._flush_all()
                self._parse_directive(stripped, line_no)
                i += 1
                continue

            if stripped.startswith("!["):
                self._flush_all()
                self._parse_image(stripped, line_no)
                i += 1
                continue

            m = BULLET_RE.match(stripped)
            if m:
                self._flush_paragraph()
                self._flush_quote()
                if self._list_kind and self._list_kind != "bulletList":
                    self._flush_list()
                self._list_kind = "bulletList"
                self._list_items.append((line_no, m.group(1).strip()))
                i += 1
                continue

            m = NUMBERED_RE.match(stripped)
            if m:
                self._flush_paragraph()
                self._flush_quote()
                if self._list_kind and self._list_kind != "numberedList":
                    self._flush_list()
                self._list_kind = "numberedList"
                self._list_items.append((line_no, m.group(1).strip()))
                i += 1
                continue

            # Ordinary prose. An inline image would be silently dropped by the
            # paragraph path, so catch it instead of losing it.
            if "![" in stripped:
                self.diag.error(
                    self.path,
                    line_no,
                    "an image must be alone on its line — "
                    '`![Legenda](Pasta/arquivo "Crédito")`',
                )
                i += 1
                continue
            self._flush_list()
            self._flush_quote()
            self._para.append((line_no, stripped))
            i += 1

        self._flush_all()
        return self.blocks

    # -- individual block kinds --------------------------------------------

    def _parse_heading(self, stripped: str, line_no: int) -> None:
        m = HEADING_RE.match(stripped)
        if not m:
            self.diag.error(self.path, line_no, f"malformed heading {stripped!r}")
            return
        hashes, text = m.group(1), m.group(2).strip()
        level = len(hashes)
        if level == 1:
            self.diag.error(
                self.path,
                line_no,
                "a level-1 `#` heading is not allowed in the body — the article "
                "title comes from the front-matter `title:` key; use `##`",
            )
            return
        if level > 3:
            self.diag.error(
                self.path,
                line_no,
                f"heading level {level} has no block representation — "
                "only `##` (level 2) and `###` (level 3) are supported",
            )
            return
        if not text:
            self.diag.error(self.path, line_no, "heading has no text")
            return
        self.blocks.append(
            {"type": "heading", "level": level, "text": self._inline(text, line_no)}
        )

    def _parse_blockquote(self, lines: List[str], i: int) -> int:
        """A `>` run is either one callout or one quote (+ optional attribution)."""
        self._flush_paragraph()
        self._flush_list()
        first = lines[i].strip()
        line_no = i + 1

        m = CALLOUT_RE.match(first)
        if m:
            tone = m.group(1).lower()
            parts = [m.group(2).strip()] if m.group(2).strip() else []
            j = i + 1
            while j < len(lines) and lines[j].strip().startswith(">"):
                qm = QUOTE_RE.match(lines[j].strip())
                body = qm.group(1).strip() if qm else ""
                if body:
                    parts.append(body)
                j += 1
            if tone not in CALLOUT_TONES:
                self.diag.error(
                    self.path,
                    line_no,
                    f"unknown callout tone {tone!r} — allowed: "
                    f"{', '.join(CALLOUT_TONES)}",
                )
                return j
            text = " ".join(parts).strip()
            if not text:
                self.diag.error(self.path, line_no, "callout has no text")
                return j
            self.blocks.append(
                {
                    "type": "callout",
                    "tone": tone,
                    "text": self._inline(text, line_no),
                }
            )
            return j

        # Plain quote.
        j = i
        while j < len(lines) and lines[j].strip().startswith(">"):
            qm = QUOTE_RE.match(lines[j].strip())
            body = qm.group(1).strip() if qm else ""
            if body:
                am = ATTRIBUTION_RE.match(body)
                if am and self._quote:
                    self._quote_attribution = am.group(1).strip()
                else:
                    self._quote.append((j + 1, body))
            j += 1
        self._flush_quote()
        return j

    def _parse_image(self, stripped: str, line_no: int) -> None:
        m = IMAGE_RE.match(stripped)
        if not m:
            self.diag.error(
                self.path,
                line_no,
                "malformed image — expected "
                '`![Legenda](Pasta/arquivo "Foto: Autor / Licença (Fonte)")`',
            )
            return
        caption, src, credit = m.group(1).strip(), m.group(2).strip(), (m.group(3) or "").strip()
        block: Dict[str, Any]
        if src.startswith(MEDIA_REF_PREFIX):
            # Downloadable photo: identified by its media id, NO `src` — there
            # is nothing in Resources for the app to load.
            entry = self.index.media.resolve(src, "image", self.path, line_no, "image")
            if entry is None:
                return
            block = {"type": "image", "media": entry["id"]}
            if caption:
                block["caption"] = self._inline(caption, line_no)
            if credit:
                block["credit"] = self._inline(credit, line_no)
            self.blocks.append(block)
            return
        if not self.index.sprite_exists(src):
            self.diag.error(
                self.path,
                line_no,
                f"image src {src!r} does not resolve to a file under "
                f"Assets/Resources/ (tried {', '.join(IMAGE_EXTENSIONS)}) — "
                f"paths are Resources.Load paths WITHOUT an extension, e.g. "
                f"Beaches/praia_do_sancho (a downloadable photo is "
                f"`media/<file name with extension>` instead)",
            )
            return
        block = {"type": "image", "src": src}
        if caption:
            block["caption"] = self._inline(caption, line_no)
        if credit:
            block["credit"] = self._inline(credit, line_no)
        self.blocks.append(block)

    def _parse_directive(self, stripped: str, line_no: int) -> None:
        m = DIRECTIVE_RE.match(stripped)
        if not m:
            self.diag.error(
                self.path,
                line_no,
                f"unknown directive {stripped!r} — a directive must be alone on "
                f"its line: @especie[chave], @praia[Nome], "
                f"@video[Título](https://…) or @video[Título](media/arquivo.mp4)",
            )
            return
        name, arg, url = m.group(1).lower(), m.group(2).strip(), m.group(3)
        spec = DIRECTIVES.get(name)
        if spec is None:
            self.diag.error(
                self.path,
                line_no,
                f"unknown directive @{name}[…] — allowed: "
                f"{', '.join('@' + d for d in sorted(DIRECTIVES))}",
            )
            return
        if spec["takes_url"] and url is None:
            self.diag.error(
                self.path,
                line_no,
                f"@{name}[…] needs a (https://…) URL or a (media/arquivo.mp4) "
                f"reference after it",
            )
            return
        if not spec["takes_url"] and url is not None:
            self.diag.error(
                self.path, line_no, f"@{name}[…] does not take a (…) argument"
            )
            return

        if name == "especie":
            if arg not in self.index.species_keys:
                known = ", ".join(sorted(self.index.species_keys)) or "(none found)"
                self.diag.error(
                    self.path,
                    line_no,
                    f"@especie[{arg}] — no AnimalDef at "
                    f"Assets/Resources/Animals/{arg}.asset. Known keys: {known}",
                )
                return
            self.blocks.append({"type": "speciesRef", "key": arg})
            return

        if name == "praia":
            if arg not in self.index.beach_names:
                self.diag.error(
                    self.path,
                    line_no,
                    f"@praia[{arg}] — not an exact `name` in places.json. Note "
                    f"that `name` is the machine key, NOT the pt-BR "
                    f"`displayName` (e.g. `Sueste Beach`, not `Baía do Sueste`)",
                )
                return
            self.blocks.append({"type": "beachRef", "name": arg})
            return

        # @video — either a downloadable file or a stream-only https:// URL.
        target = (url or "").strip()
        if target.startswith(MEDIA_REF_PREFIX):
            entry = self.index.media.resolve(target, "video", self.path, line_no, "@video")
            if entry is None:
                return
            if not arg:
                self.diag.error(self.path, line_no, "@video[…] needs a title")
                return
            # `url` is still emitted — the same object, addressed directly — so
            # the card can stream before (or without) the download; `media` is
            # what tells the app the file is also downloadable.
            self.blocks.append(
                {
                    "type": "video",
                    "url": media_url(entry),
                    "title": self._inline(arg, line_no),
                    "media": entry["id"],
                }
            )
            return
        if not URL_RE.match(url or ""):
            self.diag.error(
                self.path,
                line_no,
                f"@video target must be an https:// URL with no spaces or "
                f"quotes, or a downloadable `media/<arquivo>.mp4`, got {url!r}",
            )
            return
        if not arg:
            self.diag.error(self.path, line_no, "@video[…] needs a title")
            return
        self.blocks.append(
            {"type": "video", "url": url, "title": self._inline(arg, line_no)}
        )


# ---------------------------------------------------------------------------
# Article assembly
# ---------------------------------------------------------------------------


def build_article(
    path: Path, diag: Diagnostics, index: ResourceIndex
) -> Optional[Dict[str, Any]]:
    lines = read_lines(path)
    fm, body_start = parse_front_matter(lines, diag, path)

    for key in FRONT_MATTER_REQUIRED:
        if not fm.get(key, "").strip():
            diag.error(path, 1, f"front matter is missing a non-empty `{key}:`")

    article_id = fm.get("id", "").strip()
    if article_id and not ID_RE.match(article_id):
        diag.error(
            path,
            1,
            f"id {article_id!r} must be kebab-case ASCII "
            f"(^[a-z0-9]+(-[a-z0-9]+)*$)",
        )
    if article_id and article_id != path.stem:
        diag.warn(
            path,
            1,
            f"id {article_id!r} differs from the file name {path.stem!r} — "
            f"keeping them equal makes the corpus easier to navigate",
        )

    order = DEFAULT_ORDER
    if "order" in fm:
        raw_order = fm["order"].strip()
        try:
            order = int(raw_order)
        except ValueError:
            diag.error(path, 1, f"order must be an integer, got {raw_order!r}")

    updated = fm.get("updated", "").strip()
    if updated and not ISO_DATE_RE.match(updated):
        diag.warn(
            path, 1, f"updated {updated!r} is not ISO-8601 (YYYY-MM-DD)"
        )

    hero = fm.get("hero", "").strip()
    hero_media = ""
    if hero.startswith(MEDIA_REF_PREFIX):
        # A downloadable cover: emitted as `heroMedia` (the media id) INSTEAD of
        # `heroImage` — there is no Resources sprite behind it.
        entry = index.media.resolve(hero, "image", path, 1, "hero")
        hero_media = entry["id"] if entry else ""
        hero = ""
    elif hero and not index.sprite_exists(hero):
        diag.error(
            path,
            1,
            f"hero {hero!r} does not resolve to a file under Assets/Resources/ "
            f"(tried {', '.join(IMAGE_EXTENSIONS)}) — a downloadable cover is "
            f"`media/<file name with extension>` instead",
        )
        hero = ""

    blocks = ArticleParser(path, diag, index).parse(lines, body_start)
    if not blocks:
        diag.warn(path, 1, "article has no body blocks — it will render empty")

    words = 0
    for block in blocks:
        for field in ("text", "caption", "credit", "attribution", "title"):
            if field in block:
                words += len(plain_text(str(block[field])).split())
        for item in block.get("items", []):
            words += len(plain_text(item).split())

    if not article_id:
        return None

    # Front-matter prose is escaped but NOT marked up — the contract confines
    # inline markup to body blocks. Escaping still applies: `id` is regex-pinned
    # so it needs none, but a title/summary/category/credit is author text and
    # UI Toolkit `Label`s parse rich text by default.
    article: Dict[str, Any] = {
        "id": article_id,
        "title": escape_text(fm.get("title", "").strip()),
        "summary": escape_text(fm.get("summary", "").strip()),
        "category": escape_text(fm.get("category", "").strip()),
        "order": order,
        "wordCount": words,
        "blocks": [order_block(b) for b in blocks],
    }
    if hero:
        article["heroImage"] = hero
    if hero_media:
        article["heroMedia"] = hero_media
    hero_credit = fm.get("heroCredit", "").strip()
    if hero_credit:
        article["heroCredit"] = escape_text(hero_credit)
    if updated:
        article["updated"] = updated

    # Escaping invariant, checked on everything that reaches the JSON.
    for field in ("title", "summary", "category", "heroCredit"):
        if field in article:
            check_emitted_tags(str(article[field]), diag, path, f"front matter {field}")
    for block in article["blocks"]:
        for key, value in block.items():
            if isinstance(value, str):
                check_emitted_tags(value, diag, path, f"{block['type']}.{key}")
            elif isinstance(value, list):
                for entry in value:
                    check_emitted_tags(str(entry), diag, path, f"{block['type']}.{key}[]")

    return {k: article[k] for k in ARTICLE_FIELD_ORDER if k in article}


def order_block(block: Dict[str, Any]) -> Dict[str, Any]:
    unknown = set(block) - set(BLOCK_FIELD_ORDER)
    if unknown:  # pragma: no cover - guards a coding mistake, not author input
        raise AssertionError(f"block emitted fields outside the DTO union: {unknown}")
    return {k: block[k] for k in BLOCK_FIELD_ORDER if k in block}


# ---------------------------------------------------------------------------
# Image install (content/articles/images → Assets/Resources/Articles)
# ---------------------------------------------------------------------------


def fresh_meta_from(template: Path, dest_meta: Path) -> bool:
    """Clone a .meta with a fresh GUID so Unity imports the new file with the
    template's settings and no Editor trip (the populate_animals.py trick).
    Never clobbers an existing .meta — that one is Unity-managed."""
    if dest_meta.exists():
        return False
    if not template.exists():
        print(
            f"  ! no .meta template at {template}; Unity will generate one on "
            f"next focus",
            file=sys.stderr,
        )
        return False
    text = template.read_text(encoding="utf-8")
    text = re.sub(
        r"^guid: [0-9a-f]{32}", f"guid: {uuid.uuid4().hex}", text, count=1, flags=re.M
    )
    dest_meta.write_text(text, encoding="utf-8")
    return True


def install_images(
    verbose: bool,
    images_dir: Path = CONTENT_IMAGES_DIR,
    dest_dir: Path = ARTICLE_IMAGES_DIR,
) -> List[str]:
    """Copy every staged image into Assets/Resources/Articles/ and give it a
    Sprite .meta. Byte-identical destinations are left alone so Unity does not
    reimport, and so a no-op build really is a no-op."""
    if not images_dir.is_dir():
        return []
    staged = [
        p
        for p in sorted(images_dir.iterdir())
        if p.is_file() and p.suffix.lower() in IMAGE_EXTENSIONS
    ]
    if not staged:
        return []
    dest_dir.mkdir(parents=True, exist_ok=True)
    fresh_meta_from(
        FOLDER_META_TEMPLATE,
        dest_dir.parent / (dest_dir.name + ".meta"),
    )
    actions: List[str] = []
    for src in staged:
        dest = dest_dir / src.name
        if dest.exists() and dest.read_bytes() == src.read_bytes():
            if verbose:
                actions.append(f"  = Articles/{src.name} (unchanged)")
        else:
            shutil.copy2(src, dest)
            actions.append(f"  + Articles/{src.name}")
        if fresh_meta_from(
            SPRITE_META_TEMPLATE, dest.with_suffix(dest.suffix + ".meta")
        ):
            actions.append(f"  + Articles/{src.name}.meta (Sprite, fresh GUID)")
    return actions


# ---------------------------------------------------------------------------
# Build
# ---------------------------------------------------------------------------


def serialize(
    articles: List[Dict[str, Any]], media: Optional[List[Dict[str, Any]]] = None
) -> str:
    # `mediaBaseUrl` + `media` are purely additive (schemaVersion stays 1: an
    # older reader ignores keys it does not know). `media` lists ONLY the
    # entries an article references, sorted by id, and is `[]` when none is.
    payload = {
        "schemaVersion": SCHEMA_VERSION,
        "_generated": GENERATED_NOTE,
        "mediaBaseUrl": MEDIA_BASE_URL,
        "media": list(media or []),
        "articles": articles,
    }
    return json.dumps(payload, ensure_ascii=False, indent=2, sort_keys=False) + "\n"


def build(
    check_only: bool,
    verbose: bool,
    content_dir: Path = CONTENT_DIR,
    output_json: Path = OUTPUT_JSON,
) -> int:
    """`content_dir` / `output_json` default to the real tree; the self-test
    points them at a temp dir so the whole build can be exercised end to end
    without touching content/ or the Unity project."""
    diag = Diagnostics()

    if not content_dir.is_dir():
        print(f"No content directory at {content_dir}", file=sys.stderr)
        return 1

    sources = sorted(p for p in content_dir.glob("*.md") if p.name != "README.md")
    if not sources:
        print(f"No articles found in {content_dir}", file=sys.stderr)
        return 1

    images_dir = content_dir / CONTENT_IMAGES_DIR.name
    installed: List[str] = []
    if not check_only:
        installed = install_images(
            verbose, images_dir, output_json.parent / ARTICLE_IMAGES_DIR.name
        )

    # Hashes whatever binaries are present and reconciles them with the lock —
    # in memory only; nothing is written until the error gate below has passed.
    media = MediaLibrary(content_dir, diag)
    index = ResourceIndex(diag, images_dir, media)

    articles: List[Dict[str, Any]] = []
    seen_ids: Dict[str, Path] = {}
    for path in sources:
        article = build_article(path, diag, index)
        if article is None:
            continue
        aid = article["id"]
        if aid in seen_ids:
            diag.error(
                path,
                1,
                f"duplicate id {aid!r} — already used by "
                f"{shown_path(seen_ids[aid])}",
            )
            continue
        seen_ids[aid] = path
        articles.append(article)

    # Index order is the contract's: order asc, then title.
    articles.sort(key=lambda a: (a["order"], a["title"]))

    media.warn_unreferenced()
    out_shown = shown_path(output_json)
    lock_shown = shown_path(media.lock_path) if media.lock_path else MEDIA_LOCK_NAME

    diag.report()
    if not diag.ok:
        # "nothing written" would be a lie when photos were staged: install_images()
        # deliberately runs BEFORE validation, because an `![](Articles/foo)` can only
        # be checked against a file that is already in Resources. So say what happened.
        staged = (
            f" ({len(installed)} staged photo(s) had already been installed — that step "
            f"runs first so image references can resolve)" if installed else ""
        )
        lock_note = (
            f" {lock_shown} was left untouched too." if not media.lock_is_current() else ""
        )
        print(
            f"\n{len(diag.errors)} error(s) — no articles.json written{staged}. "
            f"Fix the files above and re-run.{lock_note}",
            file=sys.stderr,
        )
        return 1

    media_entries = media.referenced_entries()
    text = serialize(articles, media_entries)
    total_blocks = sum(len(a["blocks"]) for a in articles)
    kinds: Dict[str, int] = {}
    for a in articles:
        for b in a["blocks"]:
            kinds[b["type"]] = kinds.get(b["type"], 0) + 1

    if verbose:
        for a in articles:
            per: Dict[str, int] = {}
            for b in a["blocks"]:
                per[b["type"]] = per.get(b["type"], 0) + 1
            shape = ", ".join(f"{k}×{v}" for k, v in sorted(per.items()))
            print(
                f"  {a['id']:<34} order={a['order']:<5} "
                f"{len(a['blocks']):>3} blocks, {a['wordCount']:>4} words "
                f"[{a['category']}]"
            )
            print(f"      {shape}")

    if check_only:
        stale = not output_json.is_file() or output_json.read_text(
            encoding="utf-8"
        ) != text
        # Same gate, second artifact: the lock is committed and the binaries are
        # not, so "dropped a file in media/, forgot to run `make articles`" would
        # otherwise reach a clone that cannot notice — it has no bytes to hash.
        # Checked first because a stale lock usually explains a stale JSON.
        if not media.lock_is_current():
            pending = "; ".join(media.changes) or "it is not in canonical form"
            print(
                f"articles-check FAILED — the sources are valid "
                f"({len(articles)} article(s), {total_blocks} block(s), "
                f"{len(diag.warnings)} warning(s)), but {lock_shown} does not "
                f"match the files in {MEDIA_DIR_NAME}/ ({pending}). "
                f"Run `make articles` and commit the result.",
                file=sys.stderr,
            )
            return 1
        if stale:
            # --check is the CI / pre-commit gate, and the failure it exists to catch
            # is exactly "edited a .md, forgot to regenerate": the app reads ONLY
            # articles.json, so a tree where the two disagree ships stale text to a
            # phone with nothing in any log to say so. A note that still exits 0 is
            # not a gate, so this is an error.
            print(
                f"articles-check FAILED — the sources are valid "
                f"({len(articles)} article(s), {total_blocks} block(s), "
                f"{len(diag.warnings)} warning(s)), but "
                f"{out_shown} does not match them. "
                f"Run `make articles` and commit the result.",
                file=sys.stderr,
            )
            return 1
        print(
            f"articles-check OK — {len(articles)} article(s), "
            f"{total_blocks} block(s), {len(diag.warnings)} warning(s)"
        )
        return 0

    for line in installed:
        print(line)

    lock_changes = list(media.changes)
    if media.write_lock():
        print(f"  + {lock_shown}")
        for change in lock_changes:
            print(f"      {change}")
    elif media.entries:
        print(f"  = {lock_shown} (unchanged)")

    unchanged = output_json.is_file() and output_json.read_text(encoding="utf-8") == text
    if unchanged:
        print(f"  = {out_shown} (unchanged)")
    else:
        output_json.parent.mkdir(parents=True, exist_ok=True)
        with open(output_json, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(text)
        print(f"  + {out_shown}")
    if fresh_meta_from(
        TEXTASSET_META_TEMPLATE, output_json.with_suffix(output_json.suffix + ".meta")
    ):
        print(f"  + {output_json.name}.meta (TextAsset, fresh GUID)")

    kind_list = ", ".join(f"{k}×{v}" for k, v in sorted(kinds.items()))
    print(
        f"Wrote {len(articles)} article(s), {total_blocks} block(s), "
        f"{len(text.encode('utf-8'))} bytes"
    )
    print(f"  block types: {kind_list}")
    if media.entries:
        total_bytes = sum(e["bytes"] for e in media_entries)
        print(
            f"  downloadable media: {len(media_entries)} referenced "
            f"({total_bytes / 1e6:.1f} MB), {len(media.entries)} in the lock"
        )
    if lock_changes:
        print(
            "  media.json changed — `make articles-publish` uploads the new "
            "file(s); `make articles-media-check` is the pre-release gate"
        )
    if diag.warnings:
        print(f"  {len(diag.warnings)} warning(s) — see above")
    return 0


# ---------------------------------------------------------------------------
# Self-test — the escaping contract in memory, then the media lock in a temp dir
# ---------------------------------------------------------------------------


def self_test() -> int:
    diag = Diagnostics()
    p = Path("selftest.md")
    failures: List[str] = []

    def eq(got: Any, want: Any, label: str) -> None:
        if got != want:
            failures.append(f"{label}\n      got:  {got!r}\n      want: {want!r}")

    # Author angle brackets can never become tags; `&` and `>` are inert and are
    # emitted untouched (UI Toolkit decodes no entities — `&amp;` would print).
    LT = ESCAPED_LT
    eq(
        render_inline('Escreva <b>assim</b> & pronto', diag, p, 1),
        f"Escreva {LT}b>assim{LT}/b> & pronto",
        "escape: author tags are neutralised, `&` is left alone",
    )
    eq(
        render_inline("<color=red>x</color>", diag, p, 1),
        f"{LT}color=red>x{LT}/color>",
        "escape: rich-text tag is neutralised",
    )
    eq(
        render_inline('Foto: <autor> / <licença> (<fonte>)', diag, p, 1),
        f"Foto: {LT}autor> / {LT}licença> ({LT}fonte>)",
        "escape: the repo's credit convention survives as literal text",
    )
    # The injection the per-character wrapping exists to close: the noparse
    # region holds exactly one `<`, so an author's own `</noparse>` cannot end it.
    eq(
        render_inline("</noparse>", diag, p, 1),
        f"{LT}/noparse>",
        "escape: an author cannot close the noparse region",
    )
    # An author who types an entity gets the entity, literally — nothing decodes it.
    eq(render_inline("&lt;", diag, p, 1), "&lt;", "escape: entities are not decoded")
    eq(render_inline("a > b", diag, p, 1), "a > b", "escape: `>` is inert on its own")

    # Our own inline markup.
    eq(
        render_inline("**forte** e *leve* e _também_", diag, p, 1),
        "<b>forte</b> e <i>leve</i> e <i>também</i>",
        "emphasis",
    )
    # `<u>` is the whole of a link's visual treatment: an `<a href>` span gets
    # none of its own and USS cannot reach inside one.
    eq(
        render_inline("[o site](https://mergulhovirtual.dev)", diag, p, 1),
        '<a href="https://mergulhovirtual.dev"><u>o site</u></a>',
        "link is underlined",
    )
    eq(
        render_inline("[**forte**](https://a.dev/x_y_z)", diag, p, 1),
        '<a href="https://a.dev/x_y_z"><u><b>forte</b></u></a>',
        "link label takes emphasis; underscores in the URL are left alone",
    )
    eq(
        render_inline("veja https://a.dev/um_dois_tres agora", diag, p, 1),
        "veja https://a.dev/um_dois_tres agora",
        "bare URL underscores are not italics",
    )

    # A non-https link is an error, not a silent pass-through.
    d2 = Diagnostics()
    render_inline("[x](javascript:alert(1))", d2, p, 1)
    if not d2.errors:
        failures.append("non-https inline link should be an error")

    # So is one past UI Toolkit's 256-character <a href> limit, which truncates
    # silently and would ship a link that opens the wrong page.
    d2b = Diagnostics()
    long_url = "https://a.dev/" + "x" * MAX_LINK_HREF_CHARS
    render_inline(f"[x]({long_url})", d2b, p, 1)
    if not d2b.errors:
        failures.append("an over-long link href should be an error")
    d2c = Diagnostics()
    render_inline("[x](https://a.dev/" + "x" * (MAX_LINK_HREF_CHARS - 15) + ")", d2c, p, 1)
    if d2c.errors:
        failures.append(f"a link href at the limit should pass: {d2c.errors}")

    # The emitted-tag invariant must actually fire on a bad string.
    d3 = Diagnostics()
    check_emitted_tags("<color=red>", d3, p, "test")
    if not d3.errors:
        failures.append("check_emitted_tags should reject <color=red>")
    d4 = Diagnostics()
    check_emitted_tags(
        f'<b>a</b><i>b</i><a href="https://x.dev"><u>c</u></a> {ESCAPED_LT}d> & e > f',
        d4,
        p,
        "test",
    )
    if d4.errors:
        failures.append(
            f"check_emitted_tags should accept the allowed tag set: {d4.errors}"
        )
    # A bare `<` with no `>` after it matches no tag pattern at all — the case
    # the old finditer-based check could not see.
    d4b = Diagnostics()
    check_emitted_tags("a < b", d4b, p, "test")
    if not d4b.errors:
        failures.append("check_emitted_tags should reject an unescaped bare `<`")
    # A lone half of the escape sequence is not the escape sequence.
    d4c = Diagnostics()
    check_emitted_tags("<noparse>x</noparse>", d4c, p, "test")
    if not d4c.errors:
        failures.append("check_emitted_tags should reject a stray <noparse> span")

    # Block parsing, including the comment strip and the level-1 heading error.
    src = [
        "---",
        "id: t",
        "title: T",
        "summary: S",
        "category: C",
        "---",
        "<!-- nota do autor -->",
        "## Dois",
        "### Três",
        "Um parágrafo.",
        "",
        "- a",
        "- b",
        "",
        "1. um",
        "2. dois",
        "",
        "> [!info] Aviso",
        "",
        "> Citação",
        "> — Autor",
        "",
    ]
    d5 = Diagnostics()
    idx = ResourceIndex(d5)
    fm, start = parse_front_matter(src, d5, p)
    blocks = ArticleParser(p, d5, idx).parse(src, start)
    eq(
        [b["type"] for b in blocks],
        [
            "heading",
            "heading",
            "paragraph",
            "bulletList",
            "numberedList",
            "callout",
            "quote",
        ],
        "block sequence",
    )
    eq(blocks[0]["level"], 2, "## is level 2")
    eq(blocks[1]["level"], 3, "### is level 3")
    eq(blocks[5]["tone"], "info", "callout tone")
    eq(blocks[6].get("attribution"), "Autor", "quote attribution")
    if d5.errors:
        failures.append(f"clean source produced errors: {d5.errors}")

    d6 = Diagnostics()
    ArticleParser(p, d6, idx).parse(["# Título"], 0)
    if not d6.errors:
        failures.append("a level-1 heading in the body should be an error")

    d7 = Diagnostics()
    ArticleParser(p, d7, idx).parse(["@peixe[abc]"], 0)
    if not d7.errors:
        failures.append("an unknown directive should be an error")

    d8 = Diagnostics()
    parse_front_matter(["---", "id: x"], d8, p)
    if not d8.errors:
        failures.append("unterminated front matter should be an error")

    d9 = Diagnostics()
    parse_front_matter(["---", "autor: x", "---"], d9, p)
    if not d9.errors:
        failures.append("an unknown front-matter key should be an error")

    self_test_media(failures)

    if failures:
        print("self-test FAILED:", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1
    print(
        "self-test OK — escaping, inline markup, blocks, front matter and "
        "downloadable media (lock, references, validation, --check)"
    )
    return 0


# -- fixtures: the smallest byte strings the validators accept ---------------


def _fake_png(width: int, height: int) -> bytes:
    """Signature + IHDR is all the header parser reads; the rest is padding."""
    ihdr = width.to_bytes(4, "big") + height.to_bytes(4, "big") + b"\x08\x02\x00\x00\x00"
    return PNG_SIGNATURE + (13).to_bytes(4, "big") + b"IHDR" + ihdr + b"\x00" * 4


def _fake_jpeg(width: int, height: int, progressive: bool = False, salt: bytes = b"") -> bytes:
    """SOI, an APP0 and a DHT segment to walk past, then the frame header. The
    DHT (0xC4) sits in the SOF marker range on purpose — mistaking it for a
    frame header is the classic bug in a hand-written JPEG size reader."""
    app0 = b"\xff\xe0" + (16).to_bytes(2, "big") + b"JFIF\x00" + b"\x00" * 9
    dht = b"\xff\xc4" + (6).to_bytes(2, "big") + b"\x7f\x7f\x7f\x7f"
    sof = (
        (b"\xff\xc2" if progressive else b"\xff\xc0")
        + (11).to_bytes(2, "big")
        + b"\x08"
        + height.to_bytes(2, "big")
        + width.to_bytes(2, "big")
        + b"\x01\x01\x11\x00"
    )
    return JPEG_SOI + app0 + dht + sof + b"\xff\xd9" + salt


def _fake_mp4(salt: bytes = b"") -> bytes:
    return (24).to_bytes(4, "big") + b"ftypmp42" + b"\x00" * 12 + salt


def self_test_media(failures: List[str]) -> None:
    """The downloadable-media half, end to end through `build()` in a temp tree.

    Nothing here reads content/articles/ or writes into the Unity project, and
    nothing can reach the network — this module has no code that does.
    """

    def eq(got: Any, want: Any, label: str) -> None:
        if got != want:
            failures.append(f"media: {label}\n      got:  {got!r}\n      want: {want!r}")

    def ok(cond: Any, label: str) -> None:
        if not cond:
            failures.append(f"media: {label}")

    def sha(data: bytes) -> str:
        return hashlib.sha256(data).hexdigest()

    def run(content: Path, out: Path, check: bool = False) -> Tuple[int, str]:
        buf_out, buf_err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(buf_out), contextlib.redirect_stderr(buf_err):
            rc = build(check_only=check, verbose=False, content_dir=content, output_json=out)
        return rc, buf_out.getvalue() + buf_err.getvalue()

    def snapshot(root: Path) -> Dict[str, bytes]:
        return {
            str(f.relative_to(root)): f.read_bytes()
            for f in sorted(root.rglob("*"))
            if f.is_file()
        }

    front = ["---", "id: a", "title: T", "summary: S", "category: C"]

    def article(extra_front: List[str], body: List[str]) -> str:
        return "\n".join(front + extra_front + ["---"] + body) + "\n"

    # -- header parsing, on its own -----------------------------------------
    with tempfile.TemporaryDirectory(prefix="articles-selftest-") as tmp_name:
        tmp = Path(tmp_name)
        (tmp / "a.png").write_bytes(_fake_png(640, 480))
        (tmp / "b.jpg").write_bytes(_fake_jpeg(1024, 768))
        (tmp / "c.jpg").write_bytes(_fake_jpeg(2048, 100, progressive=True))
        (tmp / "d.jpg").write_bytes(b"RIFF\x00\x00\x00\x00WEBPVP8 ")
        (tmp / "e.png").write_bytes(PNG_SIGNATURE + b"\x00" * 4)
        eq(read_image_header(tmp / "a.png"), ("png", 640, 480), "PNG size comes from IHDR")
        eq(
            read_image_header(tmp / "b.jpg"),
            ("jpeg", 1024, 768),
            "JPEG size comes from SOF0, past APP0 and a DHT that is not a frame header",
        )
        eq(read_image_header(tmp / "c.jpg"), ("jpeg", 2048, 100), "progressive JPEG (SOF2)")
        for bad in ("d.jpg", "e.png"):
            try:
                read_image_header(tmp / bad)
                failures.append(f"media: {bad} should not parse as an image")
            except ValueError:
                pass

    eq(MEDIA_BASE_URL.endswith("/") and bool(URL_RE.match(MEDIA_BASE_URL)), True,
       "MEDIA_BASE_URL is https:// and ends with a slash")
    eq(BLOCK_FIELD_ORDER[-1], "media", "`media` stays the LAST block field (existing blocks keep their bytes)")

    # -- byte-identical output for a corpus that uses no media ---------------
    with tempfile.TemporaryDirectory(prefix="articles-selftest-") as tmp_name:
        tmp = Path(tmp_name)
        content, out = tmp / "content", tmp / "out" / "articles.json"
        content.mkdir()
        (content / "a.md").write_text(
            article(
                ["hero: Animals/tiger_shark", "heroCredit: Foto"],
                [
                    "## Dois",
                    "![Legenda](Animals/tiger_shark \"Crédito\")",
                    "@video[Um vídeo](https://example.org/v.mp4)",
                ],
            ),
            encoding="utf-8",
        )
        rc, log = run(content, out)
        eq(rc, 0, f"media-free corpus builds ({log.strip()})")
        if rc == 0:
            # The golden text is what the generator wrote BEFORE downloadable
            # media existed, plus the two top-level keys. Any drift in an
            # existing article's bytes fails here.
            golden = (
                "{\n"
                '  "schemaVersion": 1,\n'
                f'  "_generated": {json.dumps(GENERATED_NOTE, ensure_ascii=False)},\n'
                f'  "mediaBaseUrl": "{MEDIA_BASE_URL}",\n'
                '  "media": [],\n'
                '  "articles": [\n'
                "    {\n"
                '      "id": "a",\n'
                '      "title": "T",\n'
                '      "summary": "S",\n'
                '      "category": "C",\n'
                '      "heroImage": "Animals/tiger_shark",\n'
                '      "heroCredit": "Foto",\n'
                '      "order": 1000,\n'
                '      "wordCount": 5,\n'
                '      "blocks": [\n'
                "        {\n"
                '          "type": "heading",\n'
                '          "level": 2,\n'
                '          "text": "Dois"\n'
                "        },\n"
                "        {\n"
                '          "type": "image",\n'
                '          "src": "Animals/tiger_shark",\n'
                '          "caption": "Legenda",\n'
                '          "credit": "Crédito"\n'
                "        },\n"
                "        {\n"
                '          "type": "video",\n'
                '          "url": "https://example.org/v.mp4",\n'
                '          "title": "Um vídeo"\n'
                "        }\n"
                "      ]\n"
                "    }\n"
                "  ]\n"
                "}\n"
            )
            eq(out.read_text(encoding="utf-8"), golden, "media-free output is byte-identical")
            ok(not (content / MEDIA_LOCK_NAME).exists(), "no lock file is created when there is no media")
            eq(run(content, out, check=True)[0], 0, "--check passes with no lock and no media folder")

    # -- the lock life cycle --------------------------------------------------
    with tempfile.TemporaryDirectory(prefix="articles-selftest-") as tmp_name:
        tmp = Path(tmp_name)
        content, out = tmp / "content", tmp / "out" / "articles.json"
        media_dir, lock = content / MEDIA_DIR_NAME, content / MEDIA_LOCK_NAME
        media_dir.mkdir(parents=True)
        (media_dir / "README.md").write_text("not media\n", encoding="utf-8")
        clip, capa, foto, sobra = _fake_mp4(), _fake_jpeg(1600, 900), _fake_png(2048, 10), _fake_png(8, 8)
        (media_dir / "clip.mp4").write_bytes(clip)
        (media_dir / "capa.jpg").write_bytes(capa)
        (media_dir / "foto.png").write_bytes(foto)
        (media_dir / "sobra.png").write_bytes(sobra)  # locked, referenced by nothing
        (content / "a.md").write_text(
            article(
                ["hero: media/capa.jpg", "heroCredit: Foto"],
                [
                    "![Legenda](media/foto.png \"Crédito\")",
                    "@video[Um vídeo](media/clip.mp4)",
                    "@video[Só streaming](https://example.org/v.mp4)",
                ],
            ),
            encoding="utf-8",
        )

        # 1. Lock creation, content-addressed objects, and what reaches the JSON.
        rc, log = run(content, out)
        eq(rc, 0, f"build with media succeeds ({log.strip()})")
        if rc != 0:
            return
        locked = json.loads(lock.read_text(encoding="utf-8"))["media"]
        eq(
            locked,
            [
                {"id": "capa.jpg", "kind": "image", "object": f"articles/{sha(capa)[:16]}/capa.jpg", "sha256": sha(capa), "bytes": len(capa)},
                {"id": "clip.mp4", "kind": "video", "object": f"articles/{sha(clip)[:16]}/clip.mp4", "sha256": sha(clip), "bytes": len(clip)},
                {"id": "foto.png", "kind": "image", "object": f"articles/{sha(foto)[:16]}/foto.png", "sha256": sha(foto), "bytes": len(foto)},
                {"id": "sobra.png", "kind": "image", "object": f"articles/{sha(sobra)[:16]}/sobra.png", "sha256": sha(sobra), "bytes": len(sobra)},
            ],
            "lock creation: one sorted entry per file, object = articles/<sha16>/<name>",
        )
        eq([list(e) for e in locked], [list(MEDIA_ENTRY_FIELDS)] * 4, "lock entry field order")
        data = json.loads(out.read_text(encoding="utf-8"))
        eq(list(data), ["schemaVersion", "_generated", "mediaBaseUrl", "media", "articles"], "top-level keys")
        eq(data["schemaVersion"], 1, "schemaVersion stays 1")
        eq(data["mediaBaseUrl"], MEDIA_BASE_URL, "mediaBaseUrl")
        eq(data["media"], locked[:3], "media[] = referenced entries only, sorted by id (sobra.png is left out)")
        ok("sobra.png is not referenced by any article" in log, "an unreferenced lock entry is a warning")
        art = data["articles"][0]
        eq(art.get("heroMedia"), "capa.jpg", "hero media is emitted as heroMedia")
        ok("heroImage" not in art, "heroImage is omitted when the cover is downloadable")
        eq(art.get("heroCredit"), "Foto", "heroCredit is unchanged by a downloadable cover")
        eq(
            art["blocks"][0],
            {"type": "image", "caption": "Legenda", "credit": "Crédito", "media": "foto.png"},
            "downloadable image block has `media` and no `src`",
        )
        eq(list(art["blocks"][0]), ["type", "caption", "credit", "media"], "`media` is the last block field")
        eq(
            art["blocks"][1],
            {"type": "video", "url": MEDIA_BASE_URL + locked[1]["object"], "title": "Um vídeo", "media": "clip.mp4"},
            "downloadable video block keeps a streamable url and adds `media`",
        )
        eq(list(art["blocks"][1]), ["type", "url", "title", "media"], "video block field order")
        eq(
            art["blocks"][2],
            {"type": "video", "url": "https://example.org/v.mp4", "title": "Só streaming"},
            "an https:// video is stream-only, exactly as before",
        )
        eq(run(content, out, check=True)[0], 0, "--check passes right after a build")

        # 2. Sticky object: same sha256 -> a hand-edited `object` survives rebuilds.
        edited = lock.read_text(encoding="utf-8").replace(
            f"articles/{sha(clip)[:16]}/clip.mp4", "videos/already-there.mp4"
        )
        lock.write_text(edited, encoding="utf-8")
        rc, log = run(content, out)
        eq(rc, 0, f"rebuild after editing `object` ({log.strip()})")
        eq(lock.read_text(encoding="utf-8"), edited, "sticky rule: the edited lock is left byte-identical")
        data = json.loads(out.read_text(encoding="utf-8"))
        eq(data["media"][1]["object"], "videos/already-there.mp4", "sticky object reaches articles.json")
        eq(
            data["articles"][0]["blocks"][1]["url"],
            MEDIA_BASE_URL + "videos/already-there.mp4",
            "the video url follows the sticky object",
        )
        before = snapshot(tmp)
        rc, log = run(content, out)
        eq((rc, snapshot(tmp)), (0, before), "a second build of an unchanged tree rewrites nothing")

        # 3. --check is the gate for a stale lock, and it is write-free.
        (media_dir / "nova.png").write_bytes(_fake_png(4, 4))
        before = snapshot(tmp)
        rc, log = run(content, out, check=True)
        eq(rc, 1, "--check fails when a file in media/ is not in the lock")
        ok("media.json does not match" in log and "nova.png" in log, f"--check names the stale lock ({log.strip()})")
        eq(snapshot(tmp), before, "--check writes nothing, even when it fails")
        (media_dir / "nova.png").unlink()

        # 4. Changed bytes: a new sha256 recomputes `object` (the sticky path is dropped).
        clip2 = _fake_mp4(b"second cut")
        (media_dir / "clip.mp4").write_bytes(clip2)
        eq(run(content, out, check=True)[0], 1, "--check fails when a media file's bytes changed")
        rc, log = run(content, out)
        eq(rc, 0, f"rebuild after replacing a file ({log.strip()})")
        entry = json.loads(lock.read_text(encoding="utf-8"))["media"][1]
        eq(
            entry,
            {"id": "clip.mp4", "kind": "video", "object": f"articles/{sha(clip2)[:16]}/clip.mp4", "sha256": sha(clip2), "bytes": len(clip2)},
            "sha change: object is recomputed to a fresh content-addressed path",
        )

        # 5. No binaries at all (a fresh clone, CI): the lock is trusted as written.
        lock.write_text(
            lock.read_text(encoding="utf-8").replace(entry["object"], "videos/kept.mp4"),
            encoding="utf-8",
        )
        eq(run(content, out)[0], 0, "rebuild with the sticky object restored")
        shutil.rmtree(media_dir)
        before = snapshot(tmp)
        rc, log = run(content, out, check=True)
        eq(rc, 0, f"--check passes on a machine without the binaries ({log.strip()})")
        rc, log = run(content, out)
        eq((rc, snapshot(tmp)), (0, before), "absent local files: lock and articles.json are reproduced byte for byte")

    # -- errors, each naming a file (and a line where there is one) -----------
    def errors_for(
        md_front: List[str], body: List[str], files: Dict[str, bytes]
    ) -> Tuple[List[str], List[str], bool]:
        """(errors, warnings, anything written?) for one article + media files."""
        with tempfile.TemporaryDirectory(prefix="articles-selftest-") as tmp_name:
            tmp = Path(tmp_name)
            content, out = tmp / "content", tmp / "out" / "articles.json"
            (content / MEDIA_DIR_NAME).mkdir(parents=True)
            for name, data in files.items():
                (content / MEDIA_DIR_NAME / name).write_bytes(data)
            (content / "a.md").write_text(article(md_front, body), encoding="utf-8")
            rc, log = run(content, out)
            lines = [ln.strip() for ln in log.splitlines()]
            errors = [ln for ln in lines if ln.startswith("ERROR:")]
            warnings = [ln for ln in lines if ln.startswith("warning:")]
            wrote = out.exists() or (content / MEDIA_LOCK_NAME).exists()
            eq(rc == 0, not errors, f"exit code matches the error list ({log.strip()})")
            return errors, warnings, wrote

    def one_error(errors: List[str], *needles: str, label: str) -> None:
        if len(errors) != 1 or not all(n in errors[0] for n in needles):
            failures.append(f"media: {label}\n      wanted ONE error containing {needles!r}\n      got: {errors!r}")

    good = {"foto.png": _fake_png(10, 10), "clip.mp4": _fake_mp4()}

    errors, _, wrote = errors_for([], ["Texto.", "", "![x](media/nao-existe.jpg)"], good)
    one_error(errors, "a.md:9", "media/nao-existe.jpg", "does not resolve", label="unresolved image reference names file and line")
    ok(not wrote, "nothing is written (no JSON, no lock) while an error stands")
    errors, _, _ = errors_for([], ["@video[T](media/nao-existe.mp4)"], good)
    one_error(errors, "a.md:7", "media/nao-existe.mp4", "does not resolve", label="unresolved video reference")
    errors, _, _ = errors_for(["hero: media/nao-existe.png"], ["Texto."], good)
    one_error(errors, "a.md:1", "hero", "does not resolve", label="unresolved hero reference")

    errors, _, _ = errors_for([], ["![x](media/clip.mp4)"], good)
    one_error(errors, "a.md:7", "is a video file where an image is expected", label="wrong kind: an .mp4 in ![]()")
    errors, _, _ = errors_for([], ["@video[T](media/foto.png)"], good)
    one_error(errors, "a.md:7", "is an image file where a video is expected", label="wrong kind: a photo in @video")
    errors, _, _ = errors_for(["hero: media/clip.mp4"], ["Texto."], good)
    one_error(errors, "a.md:1", "is a video file where an image is expected", label="wrong kind: an .mp4 as hero")
    errors, _, _ = errors_for([], ["![x](media/foto.webp)"], good)
    one_error(errors, "a.md:7", "is not a media reference", label="a reference with an unsupported extension")

    ref = ["![x](media/foto.jpg)"]
    errors, _, _ = errors_for([], ref, {"foto.jpg": _fake_jpeg(2049, 100)})
    one_error(errors, "foto.jpg", "2049x100", "2048", "Resize", label="an image over 2048 px on the long edge")
    errors, _, _ = errors_for([], ref, {"foto.jpg": _fake_jpeg(100, 2049)})
    one_error(errors, "foto.jpg", "100x2049", label="the long edge is checked, whichever it is")
    errors, _, _ = errors_for([], ref, {"foto.jpg": _fake_jpeg(2048, 2048)})
    eq(errors, [], "exactly 2048 px is allowed")
    errors, _, _ = errors_for([], ref, {"foto.jpg": b"RIFF\x00\x00\x00\x00WEBPVP8 "})
    one_error(errors, "foto.jpg", "not a usable image", "JPEG and PNG only", label="magic bytes: a WebP named .jpg")
    errors, _, _ = errors_for([], ref, {"foto.jpg": _fake_png(10, 10)})
    one_error(errors, "foto.jpg", "is a PNG but is named .jpg", label="magic bytes: a PNG named .jpg")
    errors, _, _ = errors_for([], ["Texto."], {"foto.webp": b"RIFF", "clip.mov": b"x"})
    eq(len(errors), 2, f"unsupported extensions in media/ are errors ({errors})")
    errors, _, _ = errors_for([], ["Texto."], {"Foto Nova.JPG": _fake_jpeg(10, 10)})
    one_error(errors, "Foto Nova.JPG", "'foto-nova.jpg'", label="a file name that cannot be an id suggests a rename")

    errors, warnings, _ = errors_for([], ref, {"foto.jpg": _fake_jpeg(10, 10, salt=b"\x00" * LARGE_IMAGE_BYTES)})
    eq(errors, [], "an image over 1.5 MB still builds")
    ok(len(warnings) == 1 and "MB" in warnings[0], f"…with a size warning ({warnings})")
    errors, warnings, _ = errors_for([], ["@video[T](media/clip.mp4)"], {"clip.mp4": b"<html>404</html>"})
    eq(errors, [], "an .mp4 without an ftyp box still builds")
    ok(len(warnings) == 1 and "ftyp" in warnings[0], f"…with a warning ({warnings})")

    # -- a hand-edited lock is validated, not trusted blindly ------------------
    with tempfile.TemporaryDirectory(prefix="articles-selftest-") as tmp_name:
        tmp = Path(tmp_name)
        good_entry = {"id": "clip.mp4", "kind": "video", "object": "videos/a_b.c-d.mp4", "sha256": "0" * 64, "bytes": 1}
        eq(media_entry_problem(good_entry), None, "a well-formed lock entry")
        for field, value in (
            ("object", "/videos/a.mp4"),
            ("object", "videos/../a.mp4"),
            ("object", "videos/a b.mp4"),
            ("object", "https://example.org/a.mp4"),
            ("kind", "image"),
            ("sha256", "ABC"),
            ("bytes", 0),
            ("bytes", "12"),
            ("id", "Clip.mp4"),
        ):
            ok(media_entry_problem({**good_entry, field: value}), f"lock entry with {field}={value!r} should be rejected")
        ok(media_entry_problem({**good_entry, "url": "x"}), "lock entry with an unknown field should be rejected")
        lock = tmp / MEDIA_LOCK_NAME
        lock.write_text("{ not json", encoding="utf-8")
        d = Diagnostics()
        eq(load_media_lock(lock, d), {}, "a malformed lock loads as empty…")
        ok(d.errors, "…and is a hard error, never silently discarded")
        lock.write_text(json.dumps({"media": [good_entry, good_entry]}), encoding="utf-8")
        d = Diagnostics()
        load_media_lock(lock, d)
        ok(len(d.errors) == 1 and "duplicate id" in d.errors[0], f"a duplicate lock id is an error ({d.errors})")


def main() -> int:
    ap = argparse.ArgumentParser(
        description="Build Assets/Resources/articles.json from content/articles/*.md"
    )
    ap.add_argument(
        "--check",
        action="store_true",
        help="validate only; write nothing, exit non-zero on any error (CI mode)",
    )
    ap.add_argument(
        "--verbose", "-v", action="store_true", help="print per-article block counts"
    )
    ap.add_argument(
        "--self-test",
        action="store_true",
        help="run the in-memory parser/escaping assertions and exit",
    )
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    return build(check_only=args.check, verbose=args.verbose)


if __name__ == "__main__":
    sys.exit(main())
