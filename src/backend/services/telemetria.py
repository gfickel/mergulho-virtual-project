from typing import Optional, List, Tuple, Dict, Any, Union
from urllib.parse import urlencode

from google.cloud import firestore
from database import db


def query_telemetria(
    page: int = 1,
    page_size: int = 10,
    oid: Optional[str] = None,
    date_start: Optional[int] = None,
    date_end: Optional[int] = None,
) -> Tuple[List[Dict[str, Any]], int, int, bool]:
    """
    Common function to query telemetry from Firestore with pagination and filters.
    Returns a tuple: (items, page, page_size, has_more)
    """
    # Sanitize parameters
    page = max(page, 1)
    page_size = max(min(page_size, 100), 1)

    offset = (page - 1) * page_size

    query = _build_query(oid, date_start, date_end)

    # Fetch one row past the page: its presence is what says there is a next
    # page. (A full page alone can't — it may be exactly the last one.)
    query = query.offset(offset).limit(page_size + 1)

    docs = query.stream()

    items = [doc.to_dict() for doc in docs]

    has_more = len(items) > page_size
    items = items[:page_size]

    return items, page, page_size, has_more


def build_telemetria_url(
    page: int,
    page_size: int,
    oid: Optional[str] = None,
    date_start: Optional[Union[int, str]] = None,
    date_end: Optional[Union[int, str]] = None,
) -> str:
    """
    Builds the URL for the telemetry list with query parameters.

    Values are URL-encoded: an oid with '&', '#', '+' or spaces would
    otherwise split or truncate the query string. date_start/date_end are
    passed through as the operator typed them (YYYY-MM-DD or an epoch).
    """
    params: List[Tuple[str, str]] = [
        ("page", str(page)),
        ("page_size", str(page_size)),
    ]
    if oid is not None:
        params.append(("oid", oid))
    if date_start is not None:
        params.append(("date_start", str(date_start)))
    if date_end is not None:
        params.append(("date_end", str(date_end)))

    return "/telemetria?" + urlencode(params)


def count_telemetria(
    oid: Optional[str] = None,
    date_start: Optional[int] = None,
    date_end: Optional[int] = None,
) -> int:
    """
    Counts total telemetry records matching filters.
    """
    query = _build_query(oid, date_start, date_end)
    aggregate_query = query.count()
    results = aggregate_query.get()
    return results[0][0].value


def _build_query(
    oid: Optional[str] = None,
    date_start: Optional[int] = None,
    date_end: Optional[int] = None,
):
    """
    Helper to build base query with filters.
    """
    query = db.collection("telemetria").order_by("date")

    # Optional filters
    if oid is not None:
        query = query.where(filter=firestore.FieldFilter("oid", "==", oid))
    
    # Date range filters
    if date_start is not None:
        query = query.where(filter=firestore.FieldFilter("date", ">=", int(date_start)))
    if date_end is not None:
        query = query.where(filter=firestore.FieldFilter("date", "<=", int(date_end)))
        
    return query
