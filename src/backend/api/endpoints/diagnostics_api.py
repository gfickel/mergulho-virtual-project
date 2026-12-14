"""Field-diagnostics upload endpoint (tester builds only).

Mounted under /api/v1 by api.api, so it inherits the router-level App Check
dependency. A tester build of the app records diagnostic files on the phone
(gzipped JSON Lines parts, report screenshots, raw Android exit traces) and
posts them here one file at a time.

Bucket layout:
    diagnostics/<install_id>/<session_id>/<name>

Re-uploading the same (install_id, session_id, name) overwrites the blob —
that is the whole idempotency story: no Idempotency-Key header, no Firestore
document. Pull the data back with `make diag-pull` (see CLAUDE.md).
"""

import logging
import re

from fastapi import APIRouter, HTTPException, Request
from fastapi.responses import JSONResponse
from starlette.concurrency import run_in_threadpool
from starlette.datastructures import UploadFile
from starlette.formparsers import MultiPartException, MultiPartParser

from services.storage import upload_bytes


logger = logging.getLogger("backend.diagnostics")

router = APIRouter()


MAX_FILE_BYTES = 25 * 1024 * 1024
# Room for the multipart boundaries + the handful of small form fields that
# travel with the file. The whole request body is capped at
# MAX_FILE_BYTES + this; the file part itself is then checked exactly.
_BODY_OVERHEAD_BYTES = 64 * 1024

_ID_RE = re.compile(r"[A-Za-z0-9_-]{8,64}")
_NAME_RE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,79}")
_TESTER_MAX = 80
_APP_VERSION_MAX = 40


class _BodyTooLarge(MultiPartException):
    """Raised from the capped stream.

    Subclasses MultiPartException on purpose: that is the one exception
    MultiPartParser.parse() catches to close its spooled temp files before
    re-raising, so bailing out mid-body leaks nothing.
    """

    def __init__(self) -> None:
        super().__init__("body too large")


def _too_large() -> HTTPException:
    return HTTPException(
        status_code=413,
        detail=f"file exceeds the {MAX_FILE_BYTES // (1024 * 1024)} MB limit",
    )


async def _capped_stream(request: Request, limit: int):
    """Yield the request body, bailing out as soon as it passes `limit` bytes.

    Covers the case the Content-Length pre-check cannot: a chunked upload
    with no declared length.
    """
    seen = 0
    async for chunk in request.stream():
        seen += len(chunk)
        if seen > limit:
            raise _BodyTooLarge()
        yield chunk


def _clean_text(value, max_len: int) -> str:
    """Optional free-text field -> single line, stripped, truncated."""
    if not isinstance(value, str):
        return ""
    # Collapse all whitespace (incl. newlines) and drop other control chars so
    # the value is safe to put on a log line.
    value = " ".join(value.split())
    value = "".join(ch for ch in value if ch.isprintable())
    return value[:max_len].strip()


def _required_id(form, field: str) -> str:
    value = form.get(field)
    if not isinstance(value, str) or not value:
        raise HTTPException(status_code=400, detail=f"{field} is required")
    if not _ID_RE.fullmatch(value):
        raise HTTPException(
            status_code=400,
            detail=f"{field} must match ^[A-Za-z0-9_-]{{8,64}}$",
        )
    return value


def _required_name(form) -> str:
    value = form.get("name")
    if not isinstance(value, str) or not value:
        raise HTTPException(status_code=400, detail="name is required")
    if ".." in value or not _NAME_RE.fullmatch(value):
        raise HTTPException(
            status_code=400,
            detail=(
                "name must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$ "
                "and must not contain '..'"
            ),
        )
    return value


@router.post("/diagnostics", status_code=201)
async def upload_diagnostic(request: Request):
    """
    Store one diagnostic file. Multipart form-data:
      - file: the raw bytes (required, non-empty, <= 25 MB)
      - install_id, session_id: ^[A-Za-z0-9_-]{8,64}$ (required)
      - name: ^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$, no '..' (required)
      - tester (<= 80 chars), app_version (<= 40 chars): optional, truncated

    201 {"blob": "diagnostics/<install_id>/<session_id>/<name>", "bytes": n};
    400 on any validation failure; 413 when the file is over the limit.

    The body is parsed here rather than through File()/Form() parameters so
    that (a) App Check runs before a single body byte is read — FastAPI parses
    declared form bodies *before* resolving dependencies — and (b) the upload
    is cut off at the size limit instead of being spooled to disk in full.
    """
    content_type = request.headers.get("content-type", "")
    if not content_type.lower().startswith("multipart/form-data"):
        raise HTTPException(status_code=400, detail="body must be multipart/form-data")

    body_limit = MAX_FILE_BYTES + _BODY_OVERHEAD_BYTES
    declared = request.headers.get("content-length", "")
    if declared.isdigit() and int(declared) > body_limit:
        raise _too_large()

    parser = MultiPartParser(
        request.headers,
        _capped_stream(request, body_limit),
        max_files=1,
        max_fields=16,
    )
    try:
        form = await parser.parse()
    except _BodyTooLarge:
        raise _too_large()
    except MultiPartException as e:
        raise HTTPException(status_code=400, detail=f"invalid multipart body: {e.message}")
    except Exception as e:
        # python-multipart's own parse errors are not wrapped by Starlette.
        logger.warning("diagnostics multipart parse failed: %s", type(e).__name__)
        raise HTTPException(status_code=400, detail="malformed multipart body")

    try:
        install_id = _required_id(form, "install_id")
        session_id = _required_id(form, "session_id")
        name = _required_name(form)
        tester = _clean_text(form.get("tester"), _TESTER_MAX)
        app_version = _clean_text(form.get("app_version"), _APP_VERSION_MAX)

        upload = form.get("file")
        if not isinstance(upload, UploadFile):
            raise HTTPException(status_code=400, detail="file part is required")
        if (upload.size or 0) > MAX_FILE_BYTES:
            raise _too_large()
        data = await upload.read()
        if not data:
            raise HTTPException(status_code=400, detail="file is empty")
        file_content_type = upload.content_type or "application/octet-stream"
    finally:
        await form.close()

    # Every path component was validated against a slash-free allow-list above.
    blob_name = f"diagnostics/{install_id}/{session_id}/{name}"
    # upload_bytes is a blocking GCS call; keep the single worker's event loop
    # free while a multi-MB part goes up.
    await run_in_threadpool(upload_bytes, blob_name, data, file_content_type)

    logger.info(
        "diagnostics stored install_id=%s session_id=%s name=%s bytes=%d tester=%r app_version=%r",
        install_id, session_id, name, len(data), tester, app_version,
    )
    return JSONResponse({"blob": blob_name, "bytes": len(data)}, status_code=201)
