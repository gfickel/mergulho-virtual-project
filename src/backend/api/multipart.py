"""Size-capped multipart parsing for /api/v1 upload endpoints.

Upload endpoints take ``Request`` and call :func:`parse_capped_multipart`
instead of declaring File()/Form() parameters, for two reasons:

  (a) FastAPI parses declared form bodies *before* resolving dependencies, so
      with File()/Form() an unauthenticated client gets its whole upload read
      and spooled to disk before the App Check gate rejects it. Parsing inside
      the handler happens after the gate.
  (b) The body is cut off as soon as it passes the cap, instead of being
      spooled in full and measured afterwards.
"""

from __future__ import annotations

import logging

from fastapi import HTTPException, Request
from starlette.datastructures import FormData
from starlette.formparsers import MultiPartException, MultiPartParser

logger = logging.getLogger("backend.multipart")


class BodyTooLarge(MultiPartException):
    """Raised from the capped stream.

    Subclasses MultiPartException on purpose: that is the one exception
    MultiPartParser.parse() catches to close its spooled temp files before
    re-raising, so bailing out mid-body leaks nothing.
    """

    def __init__(self) -> None:
        super().__init__("body too large")


async def _capped_stream(request: Request, limit: int):
    """Yield the request body, bailing out as soon as it passes `limit` bytes.

    Covers the case the Content-Length pre-check cannot: a chunked upload
    with no declared length.
    """
    seen = 0
    async for chunk in request.stream():
        seen += len(chunk)
        if seen > limit:
            raise BodyTooLarge()
        yield chunk


async def parse_capped_multipart(
    request: Request,
    *,
    max_body_bytes: int,
    too_large: HTTPException,
    max_files: int = 1,
    max_fields: int = 16,
) -> FormData:
    """Parse a multipart/form-data body of at most ``max_body_bytes``.

    Raises ``too_large`` (normally a 413) when the declared or streamed body
    passes the cap, and a 400 for a non-multipart or malformed body. The
    caller owns the returned form and must ``await form.close()``.
    """
    content_type = request.headers.get("content-type", "")
    if not content_type.lower().startswith("multipart/form-data"):
        raise HTTPException(status_code=400, detail="body must be multipart/form-data")

    declared = request.headers.get("content-length", "")
    if declared.isdigit() and int(declared) > max_body_bytes:
        raise too_large

    parser = MultiPartParser(
        request.headers,
        _capped_stream(request, max_body_bytes),
        max_files=max_files,
        max_fields=max_fields,
    )
    try:
        return await parser.parse()
    except BodyTooLarge:
        raise too_large
    except MultiPartException as e:
        raise HTTPException(status_code=400, detail=f"invalid multipart body: {e.message}")
    except Exception as e:
        # python-multipart's own parse errors are not wrapped by Starlette.
        logger.warning("multipart parse failed: %s", type(e).__name__)
        raise HTTPException(status_code=400, detail="malformed multipart body")
