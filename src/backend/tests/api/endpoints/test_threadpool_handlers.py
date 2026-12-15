"""Blocking handlers must not run on the event loop.

Production is a single uvicorn worker. An ``async def`` handler that calls the
synchronous Firestore / GCS / Pillow / IAM clients directly stalls every other
request for as long as it runs; a plain ``def`` handler is dispatched to
FastAPI's threadpool instead. These tests pin which is which.
"""

import inspect
import threading

import pytest
from fastapi.routing import APIRoute
from httpx import AsyncClient
from unittest.mock import patch

from api.dependencies import verify_app_check
from main import app


# Handlers that genuinely await (request body parsing) and therefore stay
# async; they push their blocking calls through run_in_threadpool themselves.
# The two /api/v1 upload handlers parse their multipart body by hand
# (api.multipart) so that it happens AFTER the App Check gate — declared
# File()/Form() params would be parsed before it — and hand Firestore / GCS /
# Pillow to the threadpool.
ASYNC_BY_DESIGN = {"update_avistamento_form", "upload_diagnostic", "create_avistamento"}


def _our_routes():
    return [
        r for r in app.routes
        if isinstance(r, APIRoute) and r.endpoint.__module__.startswith("api.")
    ]


def test_sync_only_handlers_are_plain_def():
    routes = _our_routes()
    assert routes, "no application routes found"
    still_async = {
        r.endpoint.__name__
        for r in routes
        if inspect.iscoroutinefunction(r.endpoint)
    }
    assert still_async == ASYNC_BY_DESIGN, (
        "async handlers changed: a handler that never awaits must be a plain "
        "`def`; one that does await belongs in ASYNC_BY_DESIGN and must wrap "
        "its blocking calls in run_in_threadpool"
    )


def test_verify_app_check_is_plain_def():
    # Verification can block on the JWKS HTTPS fetch.
    assert not inspect.iscoroutinefunction(verify_app_check)


@pytest.mark.asyncio
async def test_blocking_service_call_runs_off_the_event_loop(async_client: AsyncClient):
    loop_thread = threading.get_ident()
    seen = {}

    def fake_count(**_kwargs):
        seen["thread"] = threading.get_ident()
        return 1

    with patch("api.endpoints.avistamentos_api.count_avistamentos", side_effect=fake_count):
        response = await async_client.get("/api/v1/avistamentos/count")

    assert response.status_code == 200
    assert seen["thread"] != loop_thread


@pytest.mark.asyncio
async def test_update_form_firestore_calls_run_off_the_event_loop(async_client: AsyncClient):
    loop_thread = threading.get_ident()
    seen = {}

    with patch("api.endpoints.avistamentos_admin.db") as mock_db, patch(
        "api.endpoints.avistamentos_admin.invalidate_cache"
    ):
        doc_ref = mock_db.collection.return_value.document.return_value

        def fake_get():
            seen["get"] = threading.get_ident()
            return type("Snap", (), {"exists": True})()

        def fake_update(_data):
            seen["update"] = threading.get_ident()

        doc_ref.get.side_effect = fake_get
        doc_ref.update.side_effect = fake_update

        response = await async_client.post(
            "/avistamentos/123", data={"nome_popular": "X"}, follow_redirects=False
        )

    assert response.status_code == 303
    assert seen["get"] != loop_thread
    assert seen["update"] != loop_thread
