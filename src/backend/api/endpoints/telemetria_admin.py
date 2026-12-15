"""Operator-facing telemetria endpoints (HTML).

Mounted with no prefix by api.api. In prod the single uvicorn process on the
GCE VM serves these behind the Cloudflare Tunnel, and Cloudflare Access gates
/telemetria* at the edge (App Check only covers /api/v1).

Dates: telemetry rows store `date` as Unix epoch seconds. Operators think in
Fernando de Noronha calendar days, so a YYYY-MM-DD filter means that island
day and rows are displayed in island time — the same convention as the
avistamentos' dia/mes/ano fields.
"""

from datetime import datetime, timedelta, timezone
from typing import Optional

from fastapi import APIRouter, Request
from fastapi.responses import JSONResponse

from config import templates
from services.telemetria import build_telemetria_url, count_telemetria, query_telemetria


router = APIRouter()

# Fernando de Noronha is UTC-2 all year (no DST), so a fixed offset is exact
# and avoids depending on tzdata being installed on the VM.
NORONHA_TZ = timezone(timedelta(hours=-2))


def _parse_date_param(date_str: Optional[str], is_end: bool = False) -> Optional[int]:
    """Accept either a numeric epoch timestamp or a YYYY-MM-DD Noronha day.

    A day starts at 00:00:00 island time; with ``is_end`` it ends at 23:59:59
    island time (inclusive — `date` is whole seconds). Numeric input passes
    through untouched. Anything else is ignored (no filter).
    """
    if not date_str or not date_str.strip():
        return None
    date_str = date_str.strip()
    try:
        return int(date_str)
    except ValueError:
        pass
    try:
        dt = datetime.strptime(date_str, "%Y-%m-%d").replace(tzinfo=NORONHA_TZ)
    except ValueError:
        return None
    if is_end:
        dt = dt.replace(hour=23, minute=59, second=59)
    return int(dt.timestamp())


def _format_date(value) -> str:
    """Epoch seconds -> 'DD/MM/YYYY HH:MM' in Noronha time."""
    try:
        return datetime.fromtimestamp(value, tz=NORONHA_TZ).strftime("%d/%m/%Y %H:%M")
    except (ValueError, TypeError, OverflowError, OSError):
        return str(value)


# Plain `def` (not `async def`): both handlers only make blocking Firestore
# calls, so FastAPI runs them in its threadpool, off the event loop.
@router.get("/telemetria")
def list_telemetria(
    request: Request,
    page: int = 1,
    page_size: int = 10,
    oid: Optional[str] = None,
    date_start: Optional[str] = None,
    date_end: Optional[str] = None,
):
    """Paginated HTML list of telemetry rows."""
    d_start = _parse_date_param(date_start)
    d_end = _parse_date_param(date_end, is_end=True)

    if oid is not None and not oid.strip():
        oid = None

    items, page, page_size, has_more = query_telemetria(
        page=page,
        page_size=page_size,
        oid=oid,
        date_start=d_start,
        date_end=d_end,
    )

    for item in items:
        item["date_str"] = _format_date(item["date"]) if item.get("date") else ""

    next_page = page + 1 if has_more else None
    prev_page = page - 1 if page > 1 else None

    next_page_url = (
        build_telemetria_url(next_page, page_size, oid, date_start, date_end)
        if next_page
        else None
    )
    prev_page_url = (
        build_telemetria_url(prev_page, page_size, oid, date_start, date_end)
        if prev_page
        else None
    )

    return templates.TemplateResponse(
        "telemetria/list.html",
        {
            "request": request,
            "items": items,
            "page": page,
            "page_size": page_size,
            "next_page_url": next_page_url,
            "prev_page_url": prev_page_url,
            "oid": oid,
            "date_start": date_start,
            "date_end": date_end,
        },
    )


@router.get("/telemetria/count")
def get_telemetria_count(
    oid: Optional[str] = None,
    date_start: Optional[str] = None,
    date_end: Optional[str] = None,
):
    """JSON count for dashboard widgets."""
    d_start = _parse_date_param(date_start)
    d_end = _parse_date_param(date_end, is_end=True)
    if oid is not None and not oid.strip():
        oid = None
    total = count_telemetria(oid=oid, date_start=d_start, date_end=d_end)
    return JSONResponse({"count": total})
