# Authoring educational articles

"Show the educational material" is three independent decisions —
**authoring** (where does the biologist type?), **transport** (how does it reach the phone and stay
there offline?) and **rendering** (how does it appear?) — and
[educational-content-options.md](educational-content-options.md) §2 insists on deciding them
separately. This document covers the **authoring** front door that shipped first: Markdown files in
the repo, parsed at build time. The rendering answer (native UI Toolkit screens over typed block
JSON) and the transport answer (bundled in `Resources`) are §13's recommendation, and neither is
affected if the front door is later replaced.

One part of the transport answer is split in two: **article text is always bundled in the APK, but
photos and videos may be downloaded after install** from a public bucket. The build half of that —
the folder, the lock file, what lands in `articles.json`, the publish and verify targets — is
[Downloadable media](#downloadable-media) below.

## The pipeline

```
content/articles/*.md          ← the maintainer edits these (one file per article)
content/articles/images/*.jpg  ← optional: photos BUNDLED in the APK
content/articles/media/*       ← optional: photos + videos DOWNLOADED after install (git-ignored)
content/articles/media.json    ← the committed lock for media/: id, bucket object, sha256, bytes
        │
        │  make articles   →  tools/build_articles.py   (Python 3, stdlib only, no venv, OFFLINE)
        │                     • parses the constrained Markdown subset
        │                     • validates every reference (species, beach, image, media, URL)
        │                     • neutralises author `<`, then inserts only <b> <i> <u> <a href>
        │                     • installs staged photos + a Sprite .meta
        │                     • hashes the files present in media/ into media.json
        ▼
src/app/MergulhoVirtual/Assets/Resources/articles.json   ← GENERATED, never hand-edited
src/app/MergulhoVirtual/Assets/Resources/Articles/*.jpg  ← installed (bundled) photos
        │
        │  Resources.Load  +  JsonUtility
        ▼
ArticleLibrary  →  ArticleCatalogAdapter (IArticleCatalog)  →  ArticlesViewModel / ArticleViewModel
        ▼
ArticlesScreen (index)  ·  ArticleScreen (one article)

                    — and, separately, over the network —

content/articles/media/*  ──  make articles-publish  ──▶  gs://conteudos-educacionais/<object>
                              (tools/articles_media.py: gcloud storage cp, never overwrites)
articles.json media[]     ──  make articles-media-check ─▶ HTTP HEAD on mediaBaseUrl + object
                              (200 + Content-Length == bytes; the pre-release gate)
```

**No Markdown parser ships in the APK.** The build step *is* the renderer; the app only ever reads
one typed JSON file with `JsonUtility`, the same forgiving-loader pattern as `beaches_content.json`.
That is [§6.1](educational-content-options.md#61-parse-at-build-time-ship-typed-json)'s whole
argument, and the operative half of it is the second benefit: **malformed authoring fails in CI
rather than on a phone at a beach.**

## Block schema

`articles.json` is a top-level **object** (`JsonUtility` cannot read a top-level array) with
`schemaVersion`, a `_generated` banner, `mediaBaseUrl`, `media[]` (the downloadable files — see
[Downloadable media](#downloadable-media)) and `articles[]`. Each article carries `id`, `title`,
`summary`, `category`, `order`, `wordCount`, `blocks[]`, plus `heroImage` **or** `heroMedia`,
`heroCredit` and `updated` when present. Every block is a **flat struct with a string discriminator** — the `JobEnvelope`
pattern — because `JsonUtility` cannot do polymorphism. Unused fields are omitted and land as C#
defaults.

| Authored | Emitted block |
|---|---|
| `## Texto` / `### Texto` | `{"type":"heading","level":2\|3,"text":"…"}` |
| prose between blank lines | `{"type":"paragraph","text":"…"}` |
| `- item` / `* item` runs | `{"type":"bulletList","items":["…"]}` |
| `1. item` runs | `{"type":"numberedList","items":["…"]}` |
| `> [!info\|warning\|success\|error] Texto` | `{"type":"callout","text":"…","tone":"info"}` |
| `> Texto` (+ `> — Autor`) | `{"type":"quote","text":"…","attribution":"…"}` |
| `![Legenda](Pasta/arquivo "Crédito")` | `{"type":"image","src":"…","caption":"…","credit":"…"}` — bundled |
| `![Legenda](media/foto.jpg "Crédito")` | `{"type":"image","caption":"…","credit":"…","media":"foto.jpg"}` — downloadable, **no `src`** |
| `@video[Título](https://…)` | `{"type":"video","url":"…","title":"…"}` — stream-only |
| `@video[Título](media/clip.mp4)` | `{"type":"video","url":"<mediaBaseUrl + object>","title":"…","media":"clip.mp4"}` — downloadable; `url` still streams |
| `@especie[tiger_shark]` | `{"type":"speciesRef","key":"tiger_shark"}` |
| `@praia[Sueste Beach]` | `{"type":"beachRef","name":"Sueste Beach"}` |

The complete field union, and nothing else: `type`, `level`, `text`, `items`, `tone`,
`attribution`, `src`, `caption`, `credit`, `url`, `title`, `key`, `name`, `media`. Fields are
emitted in that order so the file is byte-stable across runs. `media` is **last on purpose**: a
block that uses no downloadable file serialises exactly as it did before the field existed
(`--self-test` pins that against a golden string).

Front matter `hero:` follows the same split: a Resources path (`hero: Animals/tiger_shark`) is
emitted as `heroImage`; `hero: media/capa.jpg` is emitted as **`heroMedia`** (the media id) and
`heroImage` is then omitted. `heroCredit` is unaffected.

### Escaping — the load-bearing part

**Only `<` is touched, and it is not HTML-escaped.** UI Toolkit's text generator decodes no named
HTML entities, so `&amp;` renders as the five literal characters `&amp;` — this was measured from a
render, not assumed. The only character that can open a tag is `<`; `&` and `>` are inert on their
own and are emitted exactly as the author typed them.

Each author `<` is emitted as `<noparse><</noparse>` — a supported Unity 6000.3 tag that suspends
tag parsing for its contents — which renders a visible `<` that cannot open anything. Wrapping is
**per character**, and that is what makes it provably injection-proof: an author typing `</noparse>`
becomes `<noparse><</noparse>/noparse>`, whose noparse region holds exactly one `<`, so the rest is
literal text and nothing can escape the region. This all runs **before** any of our tags are
inserted; links are then pulled out to sentinels before the emphasis regexes run, because a URL may
legitimately contain `_` or `*`.

The only tags that may appear in the output are `<b>`, `<i>`, `<u>` and `<a href="https://…">`.
**The build asserts this on every emitted string** with a left-to-right scan: every `<` must begin
one of those tags or the exact escape sequence, and nothing else — which also catches a bare `<`
with no `>` after it, the most dangerous case and the one a `<[^>]*>` regex cannot see.
`tools/build_articles.py --self-test` pins the behaviour in memory, including a literal
`Foto: <autor> / <licença> (<fonte>)`, which is exactly the repo's credit convention and therefore
the realistic way an author produces angle brackets.

**Links are underlined, and that is the whole of their visual treatment.** An `<a href>` span gets
no colour and no underline of its own, and USS cannot reach inside one — so an un-underlined link
reads as ordinary prose and the reader cannot tell it is tappable. The emitter therefore writes
`<a href="…"><u>texto</u></a>`. `<u>` carries no colour, so it does not smuggle a literal past the
token-discipline rule the way `<color=…>` would. A URL longer than **256 characters** is a hard
error: UI Toolkit truncates `<a>`/`<link>` there silently, which would ship a link that opens the
wrong page.

Front-matter prose (`title`, `summary`, `category`, `heroCredit`) goes through the same
neutralisation, for uniformity and because a UI Toolkit `Label` parses rich text by default. It is
**not** marked up — inline `**bold**` and links are confined to body blocks.

## Validation — what each error means

Every one of these is a hard error naming the file and the line; nothing is written until they are
all gone (`make articles` refuses to write, exactly like `make articles-check`).

| Error | Why it is an error |
|---|---|
| missing/empty `id`, `title`, `summary`, `category` | the index cannot render a card without them |
| unknown front-matter key | front matter is strictly typed, so `titel:` fails loudly instead of silently dropping the title |
| `id` not kebab-case, or duplicated | `id` is the stable route key; a collision would make one article unreachable |
| a level-1 `#` heading in the body | the title comes from front matter; two H1s is a structural mistake |
| a heading deeper than `###` | there is no block for level 4+ |
| unknown `@directive[…]`, or one not alone on its line | a typo'd directive would otherwise be emitted as literal prose |
| `image`/`hero` `src` that resolves to no file | `Resources.Load` returns null silently on device — the classic "blank card, no error" failure |
| a `media/<name>` reference with no `media.json` entry and no file in `media/` | there would be nothing to download — the same blank card, one network round-trip later |
| a `media/` reference of the wrong kind (an `.mp4` in `![]()` or `hero:`, a photo in `@video`) | the app would hand a video to the image decoder, or the reverse |
| a photo in `media/` that is not really a JPEG or PNG (magic bytes, not the extension), or whose content disagrees with its extension | the app's image decoder reads those two formats and nothing else; a renamed WebP/HEIC uploads fine and then never displays |
| a photo in `media/` over **2048 px** on its long edge | it is decoded at full size on a phone; resize it and rebuild |
| a file in `media/` with another extension, or a name that is not lowercase `a-z 0-9 . _ -` | the file name is the media id, a URL segment and a file name on the device |
| a malformed `media.json` (bad JSON, unknown/missing field, duplicate id, non-URL-safe `object`) | it is the only record of where the published bytes live — never silently discarded |
| `@especie[key]` with no `Animals/<key>.asset` | `SpeciesCatalogAdapter` logs nothing for a key it does not have; the card just never appears |
| `@praia[name]` not an exact `places.json` `name` | **`name`, not `displayName`** — the resolver, the spawner and the backend all key on `name`, and several differ (`Sueste Beach` vs `Baía do Sueste`) |
| a `@video` or inline-link URL that is not `https://` | keeps `javascript:` and friends out of `<a href>`, and cleartext HTTP off Android |
| an inline-link URL over 256 characters | UI Toolkit truncates `<a>`/`<link>` there silently, so the link would open the wrong page |
| unterminated front matter | otherwise the whole article silently becomes front matter |
| `---` used as a horizontal rule | not in the block vocabulary; use a `##` heading |
| an unknown callout tone | only `info`, `warning`, `success`, `error` have a style |

Warnings (build still succeeds): an article with no body blocks, a paragraph over 1200 characters,
an `updated` that is not `YYYY-MM-DD`, an `id` that differs from the file name, a downloadable
photo over 1.5 MB, a `media.json` entry no article references (kept in the lock, **not** emitted
into `articles.json`), an `.mp4` that does not start with an MP4 `ftyp` box.

`make articles-check` has two more ways to fail on a tree whose sources are valid, both meaning
"you forgot to run `make articles`": `articles.json` does not match the sources, or `media.json`
does not match the files in `media/`. It writes nothing and never touches the network.

## Installing an article's own photos

Drop the file in `content/articles/images/` and reference it as `Articles/<name>` (no extension).
`make articles` copies it to `Assets/Resources/Articles/` and, **when no `.meta` exists yet**,
clones one from `Animals/tiger_shark.jpg.meta` with a fresh 32-hex GUID — the
`tools/populate_animals.py` trick — so Unity imports it as a **Sprite** with no Editor trip. The
folder's own `Articles.meta` is cloned from `Animals.meta` the same way.

Caveats, all deliberate:

- An existing `.meta` is **never** clobbered: once Unity has seen the file, that `.meta` is
  Unity-managed and its GUID is referenced elsewhere.
- A byte-identical destination is left alone, so a no-op build triggers no Unity reimport.
- `make articles-check` copies nothing but still treats a staged file as resolvable, so CI passes
  before the install has happened.
- The four placeholder articles deliberately do **not** use this path — they reuse photos already
  imported under `Beaches/` and `Animals/`, so the mechanism is exercised by its own test rather
  than by committed binaries.

## Downloadable media

Photos and videos that the app downloads **after** install, so the APK does not carry them. Text is
never downloaded: an article always opens, and its downloadable figures fill in when their files
arrive. There is **no remote manifest** — the build records every downloadable file's size and
SHA-256 inside `articles.json`, and the app fetches each file from a public bucket and verifies it.

### Three places, three jobs

| Where | What | In git? |
|---|---|---|
| `content/articles/media/` | the binaries: `.jpg` / `.jpeg` / `.png` photos, `.mp4` videos | **no** — git-ignored (the plan is ~100 items / ~10 GB) |
| `content/articles/media.json` | the **lock**: one entry per file — `id` (the file name), `kind` (`image` \| `video`), `object` (path inside the bucket), `sha256`, `bytes` | yes |
| `gs://conteudos-educacionais/` | the home of the bytes; public at `https://storage.googleapis.com/conteudos-educacionais/` | — |

### What `make articles` does with them

For every file **present** in `media/` it hashes the bytes and adds or updates the lock entry:

- **New file** → `object` is `articles/<first 16 hex of sha256>/<file name>`. The path is
  content-addressed, so a *replaced* file gets a new URL and the old object stays valid for every
  APK already installed that points at it.
- **Same SHA-256 as the lock entry** → the entry's `object` is kept untouched, whatever it says
  (the *sticky* rule). That is how an entry can point at an object that already lives elsewhere in
  the bucket: build once, edit `object` by hand, and it survives every rebuild. The first video
  does exactly this (`tubarao-limao.mp4` → `videos/reelsvideo.io_1780764982422.mp4`).
- **Different SHA-256** → `object` is recomputed to a fresh content-addressed path.

An entry whose file is **absent** is trusted exactly as written, so a clone without the binaries
(CI, another developer) builds the same `articles.json` byte for byte. Nothing removes an entry
automatically: to retire one, delete it from `media.json` (and delete the file). The lock is sorted
by id with a fixed field order, and — like `articles.json` — is not written while any error stands
and not rewritten when nothing changed.

`object` is the only field meant to be edited by hand. It must be a bucket path of URL-safe
characters with no leading slash; the build rejects anything else.

### What lands in `articles.json`

```json
"mediaBaseUrl": "https://storage.googleapis.com/conteudos-educacionais/",
"media": [
  {"id": "tubarao-limao.mp4", "kind": "video",
   "object": "videos/reelsvideo.io_1780764982422.mp4",
   "sha256": "<64 lowercase hex>", "bytes": 2921398}
]
```

- **Download URL = `mediaBaseUrl` + `object`.** `mediaBaseUrl` always ends with `/`.
- `media[]` holds **only the entries some article references**, sorted by `id`; it is `[]` when
  there are none. The lock may hold more.
- An article refers to a file by **id**: `heroMedia` on the article, `media` on an image or video
  block. A downloadable video block also carries the full `url`, so it can stream before (or
  without) the download.
- `schemaVersion` stays `1`: the change is purely additive, and an older reader ignores keys it
  does not know.

**Moving the files to another host** (another bucket, Cloudflare R2) is one constant:
`MEDIA_BASE_URL` in `tools/build_articles.py`. Copy the objects keeping their paths, edit it,
`make articles`, `make articles-media-check`. Only `make articles-publish` is GCS-specific (it
derives the `gs://` destination from that same constant and refuses a non-GCS URL rather than
guessing).

### Publishing

```
make articles                 # offline: hash, update media.json, rebuild articles.json
make articles-publish         # network: upload what the bucket lacks, then verify
make articles-media-check     # network, read-only: the verification alone
```

- **`make articles-publish`** (`tools/articles_media.py publish`) uploads every lock entry whose
  file is on this machine and whose object is not in the bucket yet, with
  `gcloud storage cp --no-clobber` and `Cache-Control: public, max-age=31536000, immutable`
  (names are content-addressed, so the bytes behind a URL never change). It then verifies **every
  entry an article references**. It never overwrites and never deletes. It refuses to start —
  nothing uploaded — if a file in `media/` has no lock entry or no longer matches it (run
  `make articles` first), if `articles.json` and `media.json` disagree, or if an object of a
  *different size* already sits at an entry's path. `make articles-publish DRY_RUN=1` prints the
  plan and the exact `gcloud` commands and uploads nothing. Needs an authenticated `gcloud`.
- **`make articles-media-check`** (`tools/articles_media.py check`) is the **pre-release gate**:
  one HTTP `HEAD` per `media[]` entry of `articles.json` — i.e. exactly what the APK carries — and
  each must answer `200` with a `Content-Length` equal to `bytes`. No `gcloud`, no credentials, no
  writes. Non-zero exit and a list of offenders otherwise. Run it before building a release APK: a
  missing object is, on the phone, a download that fails forever.

`python3 tools/articles_media.py --self-test` exercises the planning, the upload command and the
verification against fake HTTP responses and a fake `gcloud` — no network.

### Rules of thumb

- **Commit `media.json` with the `.md` and `articles.json`. Never commit a binary** (the folder is
  git-ignored precisely so that cannot happen by accident).
- **Never delete or overwrite an object in the bucket.** An installed APK has its URL, size and
  hash baked in. Replace a file by dropping the new bytes under the same name and rebuilding — it
  gets a new object.
- A photo that must be visible with no connection at all belongs in `images/` (bundled), not here.
- Hashing reads every file in `media/` on each `make articles` / `make articles-check`. That is
  instant today and will be tens of seconds at ~10 GB; a machine that only edits text can simply
  not have the binaries.

## Later: Google Docs

This Markdown front door is not the intended long-term authoring surface.
[educational-content-options.md](educational-content-options.md) §7Ⓐ recommends **Google Docs with
an Apps Script "Publicar" button**: the biologist writes in the tool they would use anyway,
`InlineImage.getBlob()` hands over real image bytes with `getAltDescription()` as the caption/credit
channel, and one `UrlFetchApp` multipart POST delivers the article plus every photo. It is roughly
80 lines of Apps Script and needs no OAuth verification (a service account, plus `@OnlyCurrentDoc`).

The reason it costs no app release to switch: **it lands on this same `articles.json`.** The block
schema above is the contract, the app reads nothing else, and §9.1's rule — the app must never talk
to a CMS directly — means the ingest is always ours. So the front door can become Google Docs, or
Pages CMS, or a Sanity project, and the only thing that changes is who writes the JSON. Whatever
replaces `build_articles.py` must keep two properties: the same escaping discipline (neutralise
author `<` first, emit only `<b> <i> <u> <a href>`) and the same reference validation, because both exist to stop bad
content reaching a phone where nobody can debug it.

## See also

- [content/articles/README.md](../content/articles/README.md) — the short how-to for authors.
- [content/articles/media/README.md](../content/articles/media/README.md) — the downloadable-media
  folder's own note.
- [educational-content-options.md](educational-content-options.md) §2, §6.1, §7Ⓐ, §13.
- `docs/beaches-content-todo.md` — the sibling content backlog, and the evidence behind this
  project's standing rule that **a blank beats an invention**.
