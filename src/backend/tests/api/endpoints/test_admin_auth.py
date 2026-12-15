"""In-app gate for the admin HTML routes (api.admin_auth).

conftest sets BACKEND_DEBUG=1, which bypasses both checks; these tests patch
config.DEBUG_MODE off to exercise the prod path. Signing certs come from a
locally generated RSA key through a patched _fetch_certs, so nothing touches
the network.
"""

import json
import re
import time
from pathlib import Path
from unittest.mock import MagicMock, patch

import jwt
import pytest
from cryptography.hazmat.primitives.asymmetric import rsa
from httpx import AsyncClient

from api import admin_auth

TEAM = admin_auth.DEFAULT_TEAM_DOMAIN
AUD = admin_auth.DEFAULT_AUD
KID = "test-kid-1"

_PRIVATE_KEY = rsa.generate_private_key(public_exponent=65537, key_size=2048)
_OTHER_KEY = rsa.generate_private_key(public_exponent=65537, key_size=2048)


def _jwks(private_key=_PRIVATE_KEY, kid=KID):
    jwk = json.loads(jwt.algorithms.RSAAlgorithm.to_jwk(private_key.public_key()))
    jwk.update({"kid": kid, "alg": "RS256", "use": "sig"})
    return {"keys": [jwk]}


def _token(
    *, key=_PRIVATE_KEY, kid=KID, aud=AUD, iss=f"https://{TEAM}", exp_in=600, **extra
):
    now = int(time.time())
    claims = {
        "aud": [aud],
        "iss": iss,
        "iat": now,
        "nbf": now,
        "exp": now + exp_in,
        "email": "operator@example.com",
        "sub": "user-1",
        **extra,
    }
    return jwt.encode(claims, key, algorithm="RS256", headers={"kid": kid})


@pytest.fixture(autouse=True)
def _fresh_cert_cache():
    admin_auth._cert_cache.reset()
    yield
    admin_auth._cert_cache.reset()


@pytest.fixture
def prod_mode():
    with patch("config.DEBUG_MODE", False):
        yield


@pytest.fixture
def certs(prod_mode):
    """Prod mode with the cert endpoint answering our test JWKS."""
    with patch.object(admin_auth, "_fetch_certs", return_value=_jwks()) as fetch:
        yield fetch


@pytest.fixture
def list_services():
    with patch(
        "api.endpoints.avistamentos_admin.query_avistamentos",
        return_value=([], 1, 10, False),
    ), patch("api.endpoints.avistamentos_admin.count_avistamentos", return_value=0), patch(
        "api.endpoints.avistamentos_admin.list_distinct_filter_values",
        return_value={"beaches": [], "species": []},
    ):
        yield


# --------------------------------------------------------------------- Access JWT


@pytest.mark.asyncio
async def test_valid_header_token_is_accepted(async_client: AsyncClient, certs, list_services):
    r = await async_client.get(
        "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token()}
    )
    assert r.status_code == 200


@pytest.mark.asyncio
async def test_valid_cookie_token_is_accepted(async_client: AsyncClient, certs, list_services):
    async_client.cookies.set("CF_Authorization", _token())
    try:
        r = await async_client.get("/avistamentos")
    finally:
        async_client.cookies.clear()
    assert r.status_code == 200


@pytest.mark.asyncio
async def test_missing_token_is_403(async_client: AsyncClient, certs, list_services):
    r = await async_client.get("/avistamentos")
    assert r.status_code == 403
    certs.assert_not_called()  # rejected before any cert fetch


@pytest.mark.asyncio
async def test_telemetria_is_gated_too(async_client: AsyncClient, certs):
    r = await async_client.get("/telemetria/count")
    assert r.status_code == 403


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "token_kwargs",
    [
        {"aud": "some-other-application-aud"},
        {"iss": "https://evil.cloudflareaccess.com"},
        {"exp_in": -3600},  # well past the 60 s leeway
        {"key": _OTHER_KEY},  # bad signature: signed by a key not in the JWKS
    ],
    ids=["wrong-aud", "wrong-iss", "expired", "bad-signature"],
)
async def test_invalid_tokens_are_403(
    async_client: AsyncClient, certs, list_services, token_kwargs
):
    r = await async_client.get(
        "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token(**token_kwargs)}
    )
    assert r.status_code == 403


@pytest.mark.asyncio
async def test_garbage_and_hs256_tokens_are_403(async_client: AsyncClient, certs):
    hs = jwt.encode({"aud": [AUD]}, "secret", algorithm="HS256", headers={"kid": KID})
    for bad in ("not-a-jwt", hs):
        r = await async_client.get(
            "/avistamentos", headers={"Cf-Access-Jwt-Assertion": bad}
        )
        assert r.status_code == 403


@pytest.mark.asyncio
async def test_cold_cache_fetch_failure_is_503(async_client: AsyncClient, prod_mode):
    with patch.object(admin_auth, "_fetch_certs", side_effect=OSError("down")):
        r = await async_client.get(
            "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token()}
        )
    assert r.status_code == 503


@pytest.mark.asyncio
async def test_cached_keys_survive_a_failed_refresh(
    async_client: AsyncClient, prod_mode, list_services
):
    with patch.object(admin_auth, "_fetch_certs", return_value=_jwks()):
        ok = await async_client.get(
            "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token()}
        )
    assert ok.status_code == 200

    # Force a refresh attempt (unknown kid, throttle expired) that fails:
    # the known key must still verify afterwards.
    admin_auth._cert_cache._attempted_at = 0.0
    with patch.object(admin_auth, "_fetch_certs", side_effect=OSError("down")):
        unknown = await async_client.get(
            "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token(kid="nope")}
        )
        again = await async_client.get(
            "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token()}
        )
    assert unknown.status_code == 403
    assert again.status_code == 200


@pytest.mark.asyncio
async def test_unknown_kid_refetch_is_throttled(async_client: AsyncClient, certs):
    for i in range(5):
        r = await async_client.get(
            "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token(kid=f"forged-{i}")}
        )
        assert r.status_code == 403
    # One fetch to fill the cold cache; the forged kids don't trigger more.
    assert certs.call_count == 1


@pytest.mark.asyncio
async def test_debug_mode_bypasses_access(async_client: AsyncClient, list_services):
    # conftest's BACKEND_DEBUG=1 is in effect: no token, still 200.
    with patch.object(admin_auth, "_fetch_certs") as fetch:
        r = await async_client.get("/avistamentos")
    assert r.status_code == 200
    fetch.assert_not_called()


@pytest.mark.asyncio
async def test_verify_off_env_is_an_emergency_bypass(
    async_client: AsyncClient, prod_mode, list_services, monkeypatch
):
    monkeypatch.setenv("CF_ACCESS_VERIFY", "off")
    r = await async_client.get("/avistamentos")
    assert r.status_code == 200


@pytest.mark.asyncio
async def test_aud_env_override(async_client: AsyncClient, certs, list_services, monkeypatch):
    monkeypatch.setenv("CF_ACCESS_AUD", "first-app, second-app")
    r = await async_client.get(
        "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token(aud="second-app")}
    )
    assert r.status_code == 200
    r = await async_client.get(
        "/avistamentos", headers={"Cf-Access-Jwt-Assertion": _token()}  # default AUD
    )
    assert r.status_code == 403


@pytest.mark.asyncio
async def test_index_page_is_not_gated(async_client: AsyncClient, certs):
    r = await async_client.get("/")
    assert r.status_code == 200
    certs.assert_not_called()


@pytest.mark.asyncio
async def test_api_v1_does_not_use_access_gate(async_client: AsyncClient, prod_mode):
    # /api/v1 is App Check's job: no Access token needed, App Check answers 401.
    with patch.object(admin_auth, "_fetch_certs") as fetch:
        r = await async_client.get("/api/v1/avistamentos/count")
    assert r.status_code == 401
    fetch.assert_not_called()


# ----------------------------------------------------------------------- CSRF


@pytest.fixture
def existing_doc():
    with patch("api.endpoints.avistamentos_admin.db") as mock_db, patch(
        "api.endpoints.avistamentos_admin.invalidate_cache"
    ):
        doc_ref = MagicMock()
        doc_ref.get.return_value.exists = True
        mock_db.collection.return_value.document.return_value = doc_ref
        yield doc_ref


def _authed(**headers):
    return {"Cf-Access-Jwt-Assertion": _token(), **headers}


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "headers",
    [
        {"Sec-Fetch-Site": "same-origin"},
        {"Origin": "http://test"},
        {"Origin": "https://test"},  # scheme differs behind the tunnel; host matches
        {"Referer": "http://test/avistamentos/123/edit"},
    ],
    ids=["sec-fetch-site", "origin", "origin-https", "referer"],
)
async def test_same_origin_post_passes(async_client: AsyncClient, certs, existing_doc, headers):
    r = await async_client.post(
        "/avistamentos/123/delete", headers=_authed(**headers), follow_redirects=False
    )
    assert r.status_code == 303
    existing_doc.delete.assert_called_once()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "headers",
    [
        {"Sec-Fetch-Site": "cross-site"},
        {"Sec-Fetch-Site": "same-site"},
        # Sec-Fetch-Site wins over a matching Origin.
        {"Sec-Fetch-Site": "cross-site", "Origin": "http://test"},
        {"Origin": "https://evil.example"},
        {"Origin": "null"},
        {"Referer": "https://evil.example/test"},
        {},  # no Sec-Fetch-Site, Origin or Referer at all
    ],
    ids=[
        "cross-site", "same-site", "sfs-beats-origin", "evil-origin",
        "null-origin", "evil-referer", "no-headers",
    ],
)
async def test_cross_origin_or_unknown_post_is_403(
    async_client: AsyncClient, certs, existing_doc, headers
):
    for url in ("/avistamentos/123/delete", "/avistamentos/123"):
        r = await async_client.post(
            url, headers=_authed(**headers), data={"sexo": "M"}, follow_redirects=False
        )
        assert r.status_code == 403
    existing_doc.delete.assert_not_called()
    existing_doc.update.assert_not_called()


@pytest.mark.asyncio
async def test_get_routes_need_no_origin(async_client: AsyncClient, certs, list_services):
    # CSRF applies to POSTs only; a plain navigation carries no Origin.
    r = await async_client.get("/avistamentos", headers=_authed())
    assert r.status_code == 200


# ----------------------------------------------------- edit-form field allow-list


@pytest.mark.asyncio
async def test_edit_ignores_unknown_dotted_and_readonly_keys(
    async_client: AsyncClient, existing_doc
):
    r = await async_client.post(
        "/avistamentos/123",
        data={
            "nome_popular": "Tubarão-limão",
            "sexo": "F",
            "is_admin": "true",            # not on the form
            "foto.url": "https://x",       # dotted → nested field path in Firestore
            "local.extra": "",             # dotted, even when blank
            "concatenado": "forged",       # readonly on the form
            "registro": "other-id",        # readonly on the form
        },
        follow_redirects=False,
    )
    assert r.status_code == 303
    existing_doc.update.assert_called_once_with({"nome_popular": "Tubarão-limão", "sexo": "F"})


@pytest.mark.asyncio
async def test_edit_with_only_foreign_keys_writes_nothing(
    async_client: AsyncClient, existing_doc
):
    r = await async_client.post(
        "/avistamentos/123", data={"evil": "1", "a.b": "2"}, follow_redirects=False
    )
    assert r.status_code == 303
    existing_doc.update.assert_not_called()


def test_editable_fields_match_template():
    """_EDITABLE_FIELDS must list exactly the template's non-readonly inputs."""
    from api.endpoints.avistamentos_admin import _EDITABLE_FIELDS, _FREE_TEXT_FIELDS

    html = (
        Path(__file__).resolve().parents[3] / "templates" / "avistamentos" / "edit.html"
    ).read_text(encoding="utf-8")

    editable, readonly = set(), set()
    for tag in re.findall(r"<(?:input|select|textarea)\b[^>]*>", html):
        m = re.search(r'\bname="([^"]+)"', tag)
        if not m:
            continue
        (readonly if "readonly" in tag else editable).add(m.group(1))

    assert editable == set(_EDITABLE_FIELDS)
    assert readonly == {"registro", "concatenado"}
    assert _FREE_TEXT_FIELDS <= _EDITABLE_FIELDS
