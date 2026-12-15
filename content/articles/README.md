# Artigos educativos — como escrever um

One file per article. `make articles` parses them and writes
`src/app/MergulhoVirtual/Assets/Resources/articles.json`, which is the **only** thing the app
reads — no Markdown parser ships in the APK. Fuller guide: [docs/articles-authoring.md](../../docs/articles-authoring.md).

> ⚠️ **The four `.md` files here are placeholder content written by an implementer, not by a
> biologist.** They exist so every block type has a test case and the screens have something real
> to render. They contain no statistics, no dates, no species-identification claims and no
> safety/first-aid instructions, deliberately. **Replace them with reviewed text before release.**

## Three steps

1. Copy any existing file to `content/articles/<slug>.md` and edit the front matter + body.
2. `make articles` — it validates everything and writes the JSON. Errors name the file and line.
3. Commit the `.md` **and** the regenerated `articles.json` (+ its `.meta` on the first run) —
   and `media.json` if you added downloadable photos or videos (never the binaries themselves).

## Front matter

Required: `id` (kebab-case, the stable key — normally the file name), `title`, `summary` (one
sentence), `category` (free pt-BR text, groups the index). Optional: `hero` (a Resources sprite
path, or `media/<arquivo>.jpg` for a downloadable cover), `heroCredit`, `order` (int, ascending,
default 1000), `updated` (`YYYY-MM-DD`).
**Any other key is an error** — front matter is strictly typed, so typos fail loudly.
HTML comments (`<!-- … -->`) may sit above the opening `---` and are never emitted.

## Body syntax

| Write this | You get |
|---|---|
| `## Texto` / `### Texto` | a heading (level 2 / 3). A single `#` is an **error** — the title is front matter. |
| prose separated by blank lines | a paragraph |
| `- item` or `* item` runs | a bullet list |
| `1. item` runs | a numbered list |
| `> [!info] Texto` (`warning`, `success`, `error`) | a coloured callout |
| `> Texto` then optionally `> — Autor` | a pull quote (+ attribution) |
| `![Legenda](Beaches/praia_do_sancho "Foto: Autor / Licença (Fonte)")` | an image shipped inside the APK; legenda and crédito may be empty (`![]( … "")`) |
| `![Legenda](media/foto.jpg "Foto: Autor / Licença (Fonte)")` | an image the app **downloads** after install |
| `@video[Título](https://…)` | a tap-to-play video card (streaming only) |
| `@video[Título](media/clip.mp4)` | a video card the app can also **download** for offline viewing |
| `@especie[tiger_shark]` | a species card that opens the Espécie screen |
| `@praia[Sueste Beach]` | a beach card that opens the Praia screen |
| `**negrito**`, `*itálico*`, `[texto](https://…)` | inline, inside prose / headings / list items / callouts / quotes |

Directives and images must be **alone on their line**. An author's `<` is neutralised, so typing
`<b>` shows up as the literal text `<b>` — only `<b> <i> <u> <a href>` can ever reach the renderer.
You do **not** need to avoid `&` or `>`; they are written through untouched.

## The keys you cannot invent

- **Species** — exactly these five: `hammerhead`, `tiger_shark`, `lemon_shark`, `nurse_shark`,
  `reef_shark` (the `.asset` names in `Assets/Resources/Animals/`).
- **Beaches** — the `name` field of `Assets/Resources/places.json`, **not** `displayName`. Several
  differ: it is `Sueste Beach`, not `Baía do Sueste`. List them with
  `python3 -c "import json;[print(p['name']) for p in json.load(open('src/app/MergulhoVirtual/Assets/Resources/places.json'))]"`.
- **Images** — `Resources.Load` paths **without an extension**, e.g. `Beaches/praia_do_sancho` or
  `Animals/hammerhead`. Your own photos go in `images/` here; see that folder's README.
- **Downloadable media** — `media/<file name>` **with its extension**, naming a file you dropped in
  `media/` (or one already listed in `media.json`). See below.

## Downloadable photos and videos

Anything referenced as `media/…` is **not** shipped in the APK: the app downloads it after install.
Use it for videos and for photos that are not essential offline.

1. Drop the file in [`media/`](media/) — `.jpg` / `.jpeg` / `.png` or `.mp4`, lowercase ASCII name
   (`a-z 0-9 . _ -`). The folder is git-ignored; the binary never goes into git.
2. Reference it (`hero: media/capa.jpg`, `![…](media/foto.jpg "…")`, `@video[…](media/clip.mp4)`)
   and run `make articles`. It hashes the file into [`media.json`](media.json) — the committed
   lock (`id`, `kind`, bucket `object`, `sha256`, `bytes`) — and rebuilds `articles.json`.
3. `make articles-publish` uploads what the bucket does not have yet and verifies every referenced
   file over HTTP. Commit the `.md`, `media.json` and `articles.json`.

A photo must really be a JPEG or PNG and at most **2048 px** on its long edge (hard errors); over
1.5 MB is a warning. Using an `.mp4` where a photo goes, or the reverse, is an error. On a machine
that does not have the binaries everything still builds — an entry in `media.json` is trusted.
Details, including how an entry can point at a file that is already in the bucket:
[docs/articles-authoring.md](../../docs/articles-authoring.md#downloadable-media).

## Commands

- `make articles` — build and write. `make articles VERBOSE=1` adds per-article block counts.
- `make articles-check` — validate only, write nothing, non-zero exit on any error (CI / pre-commit).
  Also fails when `articles.json` or `media.json` is out of date. Offline.
- `make articles-publish` — upload new files from `media/` to the bucket (needs `gcloud`), then
  verify. `DRY_RUN=1` shows what it would do.
- `make articles-media-check` — check over HTTP that every downloadable file an article uses is in
  the bucket with the right size. Run it before a release build.
- `python3 tools/build_articles.py --self-test` — the parser's escaping assertions and the media
  lock rules (temp dirs, offline). `python3 tools/articles_media.py --self-test` — the publish /
  verify logic against a fake bucket.
