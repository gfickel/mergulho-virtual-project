"""Stage 2: App Check gating on /api/v1/*.

The conftest sets BACKEND_DEBUG=1, so by default the gate is bypassed and the
existing endpoint tests don't have to send a header. These tests toggle
config.DEBUG_MODE off to exercise the prod gate path.
"""

import pytest
from unittest.mock import patch
from httpx import AsyncClient


@pytest.fixture
def prod_mode_no_app_check_init():
    """Disable debug bypass without actually initializing firebase_admin."""
    with patch("config.DEBUG_MODE", False), patch(
        "api.dependencies._ensure_firebase_initialized"
    ) as mock_init:
        yield mock_init


@pytest.mark.asyncio
async def test_api_v1_rejects_missing_header(
    async_client: AsyncClient, prod_mode_no_app_check_init
):
    response = await async_client.get("/api/v1/avistamentos/count")
    assert response.status_code == 401
    assert "X-Firebase-AppCheck" in response.json()["detail"]
    # Should fail before firebase_admin is ever touched.
    prod_mode_no_app_check_init.assert_not_called()


@pytest.mark.asyncio
async def test_api_v1_rejects_invalid_token(
    async_client: AsyncClient, prod_mode_no_app_check_init
):
    with patch("firebase_admin.app_check.verify_token", side_effect=ValueError("bad sig")):
        response = await async_client.get(
            "/api/v1/avistamentos/count",
            headers={"X-Firebase-AppCheck": "not-a-real-token"},
        )
    assert response.status_code == 401
    assert response.json()["detail"] == "Invalid App Check token"


@pytest.mark.asyncio
async def test_api_v1_accepts_valid_token(
    async_client: AsyncClient, prod_mode_no_app_check_init
):
    with patch("firebase_admin.app_check.verify_token", return_value={"app_id": "fake"}), patch(
        "api.endpoints.avistamentos_api.count_avistamentos", return_value=7
    ):
        response = await async_client.get(
            "/api/v1/avistamentos/count",
            headers={"X-Firebase-AppCheck": "valid-token"},
        )
    assert response.status_code == 200
    assert response.json() == {"count": 7}


@pytest.mark.asyncio
async def test_api_v1_jwks_fetch_outage_is_503_not_401(
    async_client: AsyncClient, prod_mode_no_app_check_init
):
    """Failing to download the App Check signing keys says nothing about the
    token. The app treats 401 as "token is bad" (one retry, then it drops the
    sighting) and 5xx as "try again later" — so this must be a 503."""
    from jwt.exceptions import PyJWKClientConnectionError

    with patch(
        "firebase_admin.app_check.verify_token",
        side_effect=PyJWKClientConnectionError(
            'Fail to fetch data from the url, err: "<urlopen error timed out>"'
        ),
    ):
        response = await async_client.get(
            "/api/v1/avistamentos/count",
            headers={"X-Firebase-AppCheck": "probably-valid-token"},
        )
    assert response.status_code == 503
    assert "temporarily unavailable" in response.json()["detail"]


@pytest.mark.asyncio
async def test_api_v1_other_jwk_client_errors_stay_401(
    async_client: AsyncClient, prod_mode_no_app_check_init
):
    # e.g. "Unable to find a signing key that matches <kid>": the keys were
    # fetched fine and the token's kid isn't among them — that IS a bad token.
    from jwt.exceptions import PyJWKClientError

    with patch(
        "firebase_admin.app_check.verify_token",
        side_effect=PyJWKClientError("Unable to find a signing key"),
    ):
        response = await async_client.get(
            "/api/v1/avistamentos/count",
            headers={"X-Firebase-AppCheck": "forged-token"},
        )
    assert response.status_code == 401


@pytest.mark.asyncio
async def test_admin_routes_ignore_app_check_header(
    async_client: AsyncClient, mock_admin_list_services, prod_mode_no_app_check_init
):
    """Admin routes are protected by IAP at the infra layer, not App Check.

    Runs with the debug bypass OFF (in debug mode nothing is gated, so the
    assertion would be vacuous): with no header at all, the admin route still
    answers while an /api/v1 route is rejected.
    """
    admin = await async_client.get("/avistamentos")
    assert admin.status_code == 200

    api = await async_client.get("/api/v1/avistamentos/count")
    assert api.status_code == 401

    # Neither request got as far as touching firebase_admin.
    prod_mode_no_app_check_init.assert_not_called()
