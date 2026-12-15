"""App Check gating on /api/v1/* — api.app_check + api.dependencies.

The conftest sets BACKEND_DEBUG=1, so by default the gate is bypassed and the
endpoint tests don't have to send a header. These tests turn config.DEBUG_MODE
off and run the real verifier against tokens signed with a throwaway RSA key,
served through a fake JWKS fetch on a fake clock.
"""

import base64
import json
import threading
import time
from unittest.mock import patch

import jwt
import pytest
from cryptography.hazmat.primitives.asymmetric import rsa
from fastapi.routing import APIRoute
from httpx import AsyncClient

import config
from api import app_check, multipart
from main import app

PROJECT = config.GCP_PROJECT_ID
KID = "test-kid-1"
URL = "/api/v1/avistamentos/count"


def _rsa_key():
    return rsa.generate_private_key(public_exponent=65537, key_size=2048)


SIGNING_KEY = _rsa_key()
OTHER_KEY = _rsa_key()


def _jwk(private_key, kid):
    jwk = json.loads(jwt.algorithms.RSAAlgorithm.to_jwk(private_key.public_key()))
    jwk.update({"kid": kid, "use": "sig", "alg": "RS256"})
    return jwk


JWKS = {"keys": [_jwk(SIGNING_KEY, KID)]}


def make_token(
    *,
    key=SIGNING_KEY,
    kid=KID,
    alg="RS256",
    typ="JWT",
    aud=None,
    iss="https://firebaseappcheck.googleapis.com/863458035684",
    sub="1:863458035684:android:abc",
    iat_offset=0,
    exp_offset=3600,
    drop=(),
):
    now = int(time.time())
    claims = {
        "aud": aud if aud is not None else [f"projects/863458035684", f"projects/{PROJECT}"],
        "iss": iss,
        "sub": sub,
        "iat": now + iat_offset,
        "exp": now + exp_offset,
    }
    for name in drop:
        claims.pop(name)
    headers = {"typ": typ}
    if kid is not None:
        headers["kid"] = kid
    return jwt.encode(claims, key, algorithm=alg, headers=headers)


class FakeClock:
    def __init__(self):
        self.now = 1000.0

    def __call__(self):
        return self.now


class FakeFetch:
    """Counts calls; returns `jwks` or raises `error`."""

    def __init__(self, jwks=JWKS):
        self.jwks = jwks
        self.error = None
        self.calls = 0

    def __call__(self):
        self.calls += 1
        if self.error is not None:
            raise self.error
        return self.jwks


@pytest.fixture
def clock():
    return FakeClock()


@pytest.fixture
def fetch():
    return FakeFetch()


@pytest.fixture
def prod(monkeypatch, clock, fetch):
    """Debug bypass off, a fresh key cache wired to the fake fetch + clock."""
    monkeypatch.setattr(config, "DEBUG_MODE", False)
    monkeypatch.setattr(app_check, "_cache", app_check.JwksCache(fetch=fetch, clock=clock))
    with patch("api.endpoints.avistamentos_api.count_avistamentos", return_value=7):
        yield


async def _get(client, token=None):
    headers = {"X-Firebase-AppCheck": token} if token is not None else {}
    return await client.get(URL, headers=headers)


# --- accept / reject ------------------------------------------------------


@pytest.mark.asyncio
async def test_valid_token_is_accepted(async_client: AsyncClient, prod, fetch):
    response = await _get(async_client, make_token())
    assert response.status_code == 200
    assert response.json() == {"count": 7}
    assert fetch.calls == 1


@pytest.mark.asyncio
async def test_missing_header_is_401_without_touching_keys(
    async_client: AsyncClient, prod, fetch
):
    response = await _get(async_client)
    assert response.status_code == 401
    assert "X-Firebase-AppCheck" in response.json()["detail"]
    assert fetch.calls == 0


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "token",
    [
        "not-a-real-token",
        "a.b.c",
        "a.b",
        "x" * (app_check.MAX_TOKEN_CHARS + 1),
        "eyJhbGciOiJSUzI1NiJ9.e30.sig",  # header with no typ / kid
    ],
)
async def test_malformed_token_is_401_without_network(
    async_client: AsyncClient, prod, fetch, token
):
    response = await _get(async_client, token)
    assert response.status_code == 401
    assert response.json()["detail"] == "Invalid App Check token"
    assert fetch.calls == 0


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "kwargs",
    [
        {"alg": "HS256", "key": "shared-secret-shared-secret-shared"},
        {"alg": "RS512"},
        {"typ": "JWS"},
        {"kid": None},
        {"kid": "../../etc/passwd"},
    ],
)
async def test_wrong_header_is_401_without_network(
    async_client: AsyncClient, prod, fetch, kwargs
):
    response = await _get(async_client, make_token(**kwargs))
    assert response.status_code == 401
    assert fetch.calls == 0


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "kwargs",
    [
        {"key": OTHER_KEY},  # bad signature
        {"aud": ["projects/some-other-project"]},
        {"aud": f"projects/{PROJECT}"},  # aud must be a list
        {"iss": "https://evil.example.com/"},
        {"sub": ""},
        {"exp_offset": -3600},  # expired well past the leeway
        {"drop": ("exp",)},
        {"iat_offset": 3600},  # issued an hour in the future
    ],
)
async def test_bad_claims_or_signature_are_401(async_client: AsyncClient, prod, kwargs):
    response = await _get(async_client, make_token(**kwargs))
    assert response.status_code == 401
    assert response.json()["detail"] == "Invalid App Check token"


@pytest.mark.asyncio
async def test_small_clock_skew_is_tolerated(async_client: AsyncClient, prod):
    # VM clock a few seconds behind Google's: iat is "in the future". PyJWT's
    # default zero leeway would reject this freshly minted token.
    response = await _get(async_client, make_token(iat_offset=5))
    assert response.status_code == 200
    # And one that expired a moment ago.
    response = await _get(async_client, make_token(exp_offset=-5))
    assert response.status_code == 200


# --- key cache: throttling and failure modes -------------------------------


@pytest.mark.asyncio
async def test_forged_kid_refetch_is_throttled(
    async_client: AsyncClient, prod, fetch, clock
):
    good = make_token()
    assert (await _get(async_client, good)).status_code == 200
    assert fetch.calls == 1

    # Keys downloaded a moment ago are current: an unknown kid is simply
    # bogus, no re-download needed.
    forged = make_token(kid="attacker-kid")
    assert (await _get(async_client, forged)).status_code == 401
    assert fetch.calls == 1

    # First unknown kid after a quiet period: one re-download, then 401.
    clock.now += app_check.UNKNOWN_KID_REFRESH_INTERVAL_SECONDS
    assert (await _get(async_client, forged)).status_code == 401
    assert fetch.calls == 2

    # A flood within the throttle window costs no network at all.
    for i in range(20):
        response = await _get(async_client, make_token(kid=f"attacker-{i}"))
        assert response.status_code == 401
    assert fetch.calls == 2

    # Legit traffic is unaffected.
    assert (await _get(async_client, good)).status_code == 200

    # After the window, one more download is allowed.
    clock.now += app_check.UNKNOWN_KID_REFRESH_INTERVAL_SECONDS
    assert (await _get(async_client, forged)).status_code == 401
    assert fetch.calls == 3


@pytest.mark.asyncio
async def test_rotated_key_is_picked_up(async_client: AsyncClient, prod, fetch, clock):
    assert (await _get(async_client, make_token())).status_code == 200
    clock.now += app_check.UNKNOWN_KID_REFRESH_INTERVAL_SECONDS
    fetch.jwks = {"keys": [_jwk(SIGNING_KEY, KID), _jwk(OTHER_KEY, "new-kid")]}
    response = await _get(async_client, make_token(key=OTHER_KEY, kid="new-kid"))
    assert response.status_code == 200
    assert fetch.calls == 2


@pytest.mark.asyncio
async def test_failed_refresh_keeps_serving_cached_keys(
    async_client: AsyncClient, prod, fetch, clock
):
    assert (await _get(async_client, make_token())).status_code == 200

    # Cache goes stale and Google is unreachable: the old keys still verify.
    clock.now += app_check.JWKS_TTL_SECONDS + 1
    fetch.error = OSError("network is unreachable")
    assert (await _get(async_client, make_token())).status_code == 200
    assert fetch.calls == 2
    # ...and the next request doesn't retry immediately.
    assert (await _get(async_client, make_token())).status_code == 200
    assert fetch.calls == 2


@pytest.mark.asyncio
async def test_failed_refresh_never_wipes_the_cache(
    async_client: AsyncClient, prod, fetch, clock
):
    assert (await _get(async_client, make_token())).status_code == 200
    clock.now += app_check.UNKNOWN_KID_REFRESH_INTERVAL_SECONDS
    fetch.error = ValueError("Expecting value: line 1 column 1")
    # Forged kid triggers a refresh that fails...
    response = await _get(async_client, make_token(kid="attacker-kid"))
    # ...we could not confirm the kid is bogus, so: try again later.
    assert response.status_code == 503
    # Legit tokens keep working off the cached keys, with no new download.
    assert (await _get(async_client, make_token())).status_code == 200
    assert fetch.calls == 2


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "error, jwks",
    [
        (OSError("timed out"), JWKS),
        (None, {"keys": []}),  # no signing keys
        (None, {"keys": [{"kty": "RSA", "kid": "broken"}]}),  # unusable key
        (ValueError("Expecting value"), JWKS),  # non-JSON body
    ],
)
async def test_cold_cache_fetch_failure_is_503(
    async_client: AsyncClient, prod, fetch, clock, error, jwks
):
    fetch.error = error
    fetch.jwks = jwks
    response = await _get(async_client, make_token())
    assert response.status_code == 503
    assert "temporarily unavailable" in response.json()["detail"]
    assert fetch.calls == 1

    # Retries are throttled too: a flood during an outage doesn't hammer Google.
    assert (await _get(async_client, make_token())).status_code == 503
    assert fetch.calls == 1

    # Once the retry window passes and Google is back, tokens verify again.
    clock.now += app_check.RETRY_AFTER_FAILURE_SECONDS
    fetch.error = None
    fetch.jwks = JWKS
    assert (await _get(async_client, make_token())).status_code == 200
    assert fetch.calls == 2


@pytest.mark.asyncio
async def test_unexpected_verifier_error_is_503(async_client: AsyncClient, prod):
    with patch.object(app_check, "verify_token", side_effect=RuntimeError("boom")):
        response = await _get(async_client, "anything")
    assert response.status_code == 503


def test_concurrent_cold_requests_download_once(clock):
    started = threading.Event()
    release = threading.Event()
    calls = []

    def slow_fetch():
        calls.append(1)
        started.set()
        release.wait(5)
        return JWKS

    cache = app_check.JwksCache(fetch=slow_fetch, clock=clock)
    results = []

    def worker():
        results.append(cache.get_key(KID).key_id)

    threads = [threading.Thread(target=worker) for _ in range(8)]
    threads[0].start()
    assert started.wait(5)
    for t in threads[1:]:
        t.start()
    time.sleep(0.05)
    release.set()
    for t in threads:
        t.join(5)

    assert len(calls) == 1
    assert results == [KID] * 8


def test_warm_up_failure_does_not_raise(clock):
    fetch = FakeFetch()
    fetch.error = OSError("no network")
    cache = app_check.JwksCache(fetch=fetch, clock=clock)
    assert cache.refresh() is False
    with pytest.raises(app_check.KeysUnavailable):
        cache.get_key(KID)


def test_validate_config(monkeypatch):
    app_check.validate_config()  # the real default is valid
    for bad in ("", "Not_A_Project", None):
        monkeypatch.setattr(config, "GCP_PROJECT_ID", bad)
        with pytest.raises(RuntimeError):
            app_check.validate_config()


# --- routing ----------------------------------------------------------------


@pytest.mark.asyncio
async def test_admin_routes_do_not_touch_the_verifier(
    async_client: AsyncClient, prod, mock_admin_list_services
):
    """Admin routes are gated by Cloudflare Access, not App Check."""
    overrides = {}
    try:  # the in-app Cloudflare Access check, when present, is not under test here
        from api.admin_auth import verify_cloudflare_access
        overrides[verify_cloudflare_access] = lambda: None
    except ImportError:
        pass
    app.dependency_overrides.update(overrides)
    try:
        with patch.object(app_check, "verify_token") as verify:
            index = await async_client.get("/")
            admin = await async_client.get("/avistamentos")
            api = await _get(async_client)
    finally:
        for dep in overrides:
            app.dependency_overrides.pop(dep, None)

    assert index.status_code == 200
    assert admin.status_code == 200
    assert api.status_code == 401
    verify.assert_not_called()


def _body_params(route: APIRoute):
    return [p.name for p in route.dependant.body_params]


def test_no_api_route_declares_body_params():
    """FastAPI parses File()/Form()/Body() parameters *before* it runs the
    router-level App Check dependency — an unauthenticated upload would be
    read in full before being rejected. /api/v1 routes must take `Request`
    and parse the body themselves (api.multipart), after the gate."""
    api_routes = [
        r for r in app.routes
        if isinstance(r, APIRoute) and r.path.startswith("/api/v1")
    ]
    assert api_routes
    offenders = {r.path: _body_params(r) for r in api_routes if _body_params(r)}
    assert offenders == {}


@pytest.mark.asyncio
async def test_unauthenticated_upload_is_rejected_before_parsing(
    async_client: AsyncClient, prod
):
    with patch.object(multipart, "MultiPartParser") as parser, patch(
        "api.endpoints.avistamentos_api.upload_bytes"
    ) as upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "unauthenticated-1"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"\0" * 100_000, "image/jpeg")},
        )
    assert response.status_code == 401
    parser.assert_not_called()
    upload.assert_not_called()


def test_docs_are_not_served_outside_debug():
    from main import docs_settings

    assert docs_settings(False) == {"docs_url": None, "redoc_url": None, "openapi_url": None}
    assert docs_settings(True)["openapi_url"] == "/openapi.json"
    assert app.docs_url == "/docs"  # tests run the debug build
