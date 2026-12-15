# Mídia baixável dos artigos

Photos and videos the app **downloads after install** instead of carrying inside the APK. Drop a
`.jpg` / `.jpeg` / `.png` photo or an `.mp4` video here and reference it from an article **with its
extension**:

```
hero: media/capa.jpg                         ← front matter: a downloadable cover
![Legenda](media/foto.jpg "Foto: Autor / Licença (Fonte)")
@video[Título](media/clip.mp4)
```

**The files in this folder are git-ignored** — only this README is tracked. The bytes live in the
public bucket; what the repo commits is the lock file next door, [`../media.json`](../media.json),
which `make articles` maintains (one entry per file: `id`, `kind`, bucket `object`, `sha256`,
`bytes`). So a clone has no binaries and still builds: an entry whose file is absent is trusted as
written.

The loop:

1. Drop the file here. Names are lowercase ASCII (`a-z 0-9 . _ -`); the file name is the media id.
2. `make articles` — hashes it, adds/updates its `media.json` entry, rebuilds `articles.json`.
3. `make articles-publish` — uploads what the bucket does not have yet, then checks every
   referenced file over HTTP. (`make articles-media-check` is that check alone.)
4. Commit the `.md`, `media.json` and `articles.json`. **Never the binary.**

Limits, checked from the file's own bytes: a photo must really be a JPEG or a PNG (a renamed WebP
or HEIC is rejected — the app cannot decode it) and at most **2048 px** on its long edge; over
1.5 MB is a warning. A video must be an `.mp4`.

Replacing a file is safe: the new bytes get a new content-addressed bucket path, and the old object
stays where it is for the APKs already installed. **Do not delete objects from the bucket** for the
same reason.

Photos that should ship *inside* the APK (visible with no download) do not belong here: use
[`../images/`](../images/), or reference `Beaches/<nome>` / `Animals/<nome>` directly.

⚠️ Every image needs a credit line in the article that uses it —
`Foto: Autor / Licença (Fonte)`. That is a licence condition, not a caption style.
