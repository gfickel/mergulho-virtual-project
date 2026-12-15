"""Unity-bound avistamentos endpoints.

Mounted under /api/v1 by api.api, so every route here inherits the
router-level App Check gate. Returns JSON only — no content negotiation.
"""

import datetime
import os
import re
from typing import Optional

from fastapi import APIRouter, HTTPException, Request
from fastapi.responses import JSONResponse
from starlette.concurrency import run_in_threadpool
from starlette.datastructures import UploadFile

from api.multipart import parse_capped_multipart
from database import db
from services.avistamentos import count_avistamentos
from services.image_processing import ImageDecodeError, resize_image_preserving_exif
from services.storage import upload_bytes


router = APIRouter()


# Bucket layout for app-submitted sightings:
#   originals/<registro>.<ext>  — raw bytes from the device, EXIF intact
#   imagens/<registro>.jpg      — display variant, max 1600 px, JPEG q85, EXIF preserved
_ALLOWED_EXTS = {".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif"}

# The Idempotency-Key becomes the Firestore doc id and the blob name, so it
# must be a single slash-free path component ("a/b" is an invalid document
# path, "a/b/c" addresses a nested document). The app sends 32-char hex GUIDs.
_IDEMPOTENCY_KEY_RE = re.compile(r"[A-Za-z0-9_-]{8,64}")

# Hard cap on the uploaded photo. The app's stated limit is 20 MB; the extra
# headroom keeps a slightly-over original from being rejected server-side.
MAX_PHOTO_BYTES = 30 * 1024 * 1024
# Room for the multipart boundaries + the small text fields (beach, notes...)
# that travel with the photo. The whole body is capped at MAX_PHOTO_BYTES +
# this; the photo part itself is then checked exactly.
_BODY_OVERHEAD_BYTES = 64 * 1024

# Fernando de Noronha is UTC-2 all year (no DST), so a fixed offset is exact
# and avoids depending on tzdata being installed.
_NORONHA_TZ = datetime.timezone(datetime.timedelta(hours=-2))


def _too_large() -> HTTPException:
    return HTTPException(status_code=413, detail="photo is too large")


def _text_field(form, name: str) -> Optional[str]:
    value = form.get(name)
    return value if isinstance(value, str) else None


@router.post("/avistamentos", status_code=201)
async def create_avistamento(request: Request):
    """
    App-side sighting submission. Multipart form-data:
      - photo: image file (JPEG/PNG/WebP/HEIC)
      - beach, timestamp (RFC3339), species_guess, notes (form fields)
      - Idempotency-Key header: required, used as the Firestore doc id and bucket key

    Idempotent: a retry with the same Idempotency-Key returns 200 and the existing doc
    instead of creating a duplicate. The app's JobQueue uses one stable key per submission.

    The body is parsed here (api.multipart) rather than through File()/Form()
    parameters: FastAPI parses declared form bodies *before* resolving
    dependencies, which would read a whole unauthenticated upload before the
    App Check gate could reject it. Async only for that parsing — Firestore,
    GCS and Pillow are blocking, so they run in the threadpool (_store_sighting).
    """
    idempotency_key = request.headers.get("Idempotency-Key")
    if not idempotency_key:
        raise HTTPException(status_code=400, detail="Idempotency-Key header is required")
    if not _IDEMPOTENCY_KEY_RE.fullmatch(idempotency_key):
        raise HTTPException(
            status_code=400,
            detail="Idempotency-Key must match [A-Za-z0-9_-]{8,64}",
        )

    form = await parse_capped_multipart(
        request,
        max_body_bytes=MAX_PHOTO_BYTES + _BODY_OVERHEAD_BYTES,
        too_large=_too_large(),
        max_files=1,
        max_fields=16,
    )
    try:
        photo = form.get("photo")
        timestamp = _text_field(form, "timestamp")
        missing = [
            name
            for name, ok in (("photo", isinstance(photo, UploadFile)), ("timestamp", bool(timestamp)))
            if not ok
        ]
        if missing:
            # Same status FastAPI's own validation gave a missing File()/Form().
            raise HTTPException(
                status_code=422, detail=f"missing required field(s): {', '.join(missing)}"
            )
        if (photo.size or 0) > MAX_PHOTO_BYTES:
            raise _too_large()
        # Bounded so the cap still holds if the parser didn't report a size.
        raw = await photo.read(MAX_PHOTO_BYTES + 1)
        filename = photo.filename
        content_type = photo.content_type
        beach = _text_field(form, "beach")
        species_guess = _text_field(form, "species_guess")
        notes = _text_field(form, "notes")
    finally:
        await form.close()

    return await run_in_threadpool(
        _store_sighting,
        registro=idempotency_key,
        raw=raw,
        filename=filename,
        content_type=content_type,
        timestamp=timestamp,
        beach=beach,
        species_guess=species_guess,
        notes=notes,
    )


def _store_sighting(
    *,
    registro: str,
    raw: bytes,
    filename: Optional[str],
    content_type: Optional[str],
    timestamp: str,
    beach: Optional[str],
    species_guess: Optional[str],
    notes: Optional[str],
) -> JSONResponse:
    """Blocking half of create_avistamento (Firestore, Pillow, GCS)."""
    doc_ref = db.collection("avistamentos").document(registro)
    existing = doc_ref.get()
    if existing.exists:
        return JSONResponse(
            {"registro": registro, "status": "already_exists", "avistamento": existing.to_dict()},
            status_code=200,
        )

    try:
        dt = datetime.datetime.fromisoformat(timestamp.replace("Z", "+00:00"))
    except ValueError:
        raise HTTPException(status_code=400, detail="timestamp must be ISO 8601 / RFC 3339")

    if len(raw) > MAX_PHOTO_BYTES:
        raise _too_large()
    if not raw:
        raise HTTPException(status_code=400, detail="photo is empty")

    try:
        display_bytes = resize_image_preserving_exif(raw, max_dim=1600, quality=85)
    except ImageDecodeError as e:
        raise HTTPException(status_code=415, detail=f"unsupported image format: {e}")

    ext = os.path.splitext(filename or "")[1].lower()
    if ext not in _ALLOWED_EXTS:
        ext = ".jpg"

    upload_bytes(
        f"originals/{registro}{ext}",
        raw,
        content_type or "application/octet-stream",
    )
    upload_bytes(f"imagens/{registro}.jpg", display_bytes, "image/jpeg")

    # The app sends a UTC instant; the calendar date of a sighting is the
    # island's, not UTC's (22:30 on the 13th in Noronha is already the 14th in
    # UTC). A naive timestamp carries no offset to convert from — keep it as is.
    local_dt = dt.astimezone(_NORONHA_TZ) if dt.utcoffset() is not None else dt

    avistamento = {
        "registro": registro,
        "local": beach or "",
        "data_hora_iso": dt.isoformat(),
        "dia_registro": str(local_dt.day),
        "mes_registro": str(local_dt.month),
        "ano_registro": str(local_dt.year),
        "nome_popular": species_guess or "",
        "observacao": notes or "",
        "modo_registro": "app",
    }
    doc_ref.set(avistamento)

    return JSONResponse(
        {"registro": registro, "status": "created", "avistamento": avistamento},
        status_code=201,
    )


@router.get("/avistamentos/count")
def get_avistamentos_count(
    dia_registro: Optional[int] = None,
    mes_registro: Optional[int] = None,
    ano_registro: Optional[int] = None,
):
    """Total sighting count, optionally filtered by date. Used by the AR HUD."""
    total = count_avistamentos(
        dia_registro=dia_registro,
        mes_registro=mes_registro,
        ano_registro=ano_registro,
    )
    return JSONResponse({"count": total})
