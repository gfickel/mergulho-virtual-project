import pytest
from unittest.mock import patch
from httpx import AsyncClient


@pytest.fixture
def mock_query_telemetria():
    with patch("api.endpoints.telemetria_admin.query_telemetria") as mock:
        yield mock


@pytest.mark.asyncio
async def test_telemetria_html(async_client: AsyncClient, mock_query_telemetria):
    mock_query_telemetria.return_value = ([], 1, 10, False)

    response = await async_client.get("/telemetria")

    assert response.status_code == 200
    assert "text/html" in response.headers["content-type"]


# --- Dates are Fernando de Noronha calendar days (UTC-2, no DST) -------------

from urllib.parse import parse_qs, urlsplit

from api.endpoints.telemetria_admin import _format_date, _parse_date_param
from services.telemetria import build_telemetria_url

# 2026-05-10 00:00:00 in Noronha == 2026-05-10 02:00:00 UTC.
NORONHA_MAY_10_START = 1778378400


def test_date_filter_start_is_noronha_midnight():
    assert _parse_date_param("2026-05-10") == NORONHA_MAY_10_START


def test_date_filter_end_is_inclusive_end_of_noronha_day():
    assert _parse_date_param("2026-05-10", is_end=True) == NORONHA_MAY_10_START + 86399


def test_numeric_and_blank_and_garbage_date_params():
    assert _parse_date_param("1778378400") == 1778378400  # epoch passes through
    assert _parse_date_param(" 2026-05-10 ") == NORONHA_MAY_10_START
    assert _parse_date_param("") is None
    assert _parse_date_param("   ") is None
    assert _parse_date_param("10/05/2026") is None


def test_display_is_noronha_time():
    # 23:30 on the 9th in Noronha is already 01:30 on the 10th in UTC.
    assert _format_date(NORONHA_MAY_10_START - 30 * 60) == "09/05/2026 23:30"
    assert _format_date("not-a-number") == "not-a-number"


@pytest.mark.asyncio
async def test_list_passes_noronha_bounds_and_renders_noronha_time(
    async_client: AsyncClient, mock_query_telemetria
):
    mock_query_telemetria.return_value = (
        [{"oid": "tag-1", "date": NORONHA_MAY_10_START + 90 * 60}], 1, 10, False
    )
    response = await async_client.get(
        "/telemetria", params={"date_start": "2026-05-10", "date_end": "2026-05-10"}
    )
    assert response.status_code == 200
    kwargs = mock_query_telemetria.call_args.kwargs
    assert kwargs["date_start"] == NORONHA_MAY_10_START
    assert kwargs["date_end"] == NORONHA_MAY_10_START + 86399
    assert "10/05/2026 01:30" in response.text


def test_pagination_url_encodes_values():
    url = build_telemetria_url(2, 10, oid="tag A&B#1+x", date_start="2026-05-10")
    query = parse_qs(urlsplit(url).query)
    assert urlsplit(url).path == "/telemetria"
    assert query == {
        "page": ["2"],
        "page_size": ["10"],
        "oid": ["tag A&B#1+x"],
        "date_start": ["2026-05-10"],
    }


@pytest.mark.asyncio
async def test_next_link_round_trips_an_awkward_oid(
    async_client: AsyncClient, mock_query_telemetria
):
    mock_query_telemetria.return_value = ([], 1, 10, True)
    response = await async_client.get("/telemetria", params={"oid": "a&b c"})
    assert response.status_code == 200
    # Jinja escapes & as &amp; inside the href; the oid itself must be encoded.
    assert "oid=a%26b+c" in response.text
