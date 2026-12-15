"""Firebase App Check token verification, without firebase_admin.

firebase_admin's ``app_check.verify_token`` is built on PyJWT's ``PyJWKClient``,
which has three properties that hurt on a single-worker, 1 GB VM:

  - Any token whose ``kid`` is not in the cached key set (a forged token can
    name any ``kid``, or none) forces a fresh HTTPS download of Google's JWKS —
    one outbound request per forged token, each holding a threadpool thread
    for up to 30 s.
  - A failed download *empties* the cache, so every legitimate request after
    it also has to go to the network.
  - Failures that say nothing about the token (a truncated or non-JSON JWKS
    response, a missing project id) come out as the same ValueError as a bad
    signature, which the dependency could only map to 401 — and the app
    permanently drops a sighting after its second 401.

This module performs the same checks firebase_admin 7.1.0 does (header
``typ == "JWT"`` and ``alg == "RS256"``, RS256 signature against
https://firebaseappcheck.googleapis.com/v1/jwks, ``aud`` is a list containing
``projects/<project id>``, ``iss`` starts with the App Check issuer, ``sub`` is
a non-empty string) plus ``exp`` required and a small clock-skew leeway, and
splits failures into two kinds:

  - :class:`TokenRejected` — the token itself is bad → 401.
  - :class:`KeysUnavailable` — we could not get the signing keys needed to
    judge it → 503 (the app retries 5xx).

Key cache (:class:`JwksCache`): keeps the last good key set (a failed download
never wipes it), refreshes it after 6 h, downloads at most one at a time, and
re-downloads for an unknown ``kid`` at most once every 5 minutes — so a flood
of forged tokens costs one outbound request per 5 minutes, not one each.
"""

from __future__ import annotations

import json
import logging
import re
import threading
import time
import urllib.request
from typing import Any, Callable, Dict, Optional

import jwt

import config  # live-readable so tests can monkey-patch GCP_PROJECT_ID

logger = logging.getLogger("backend.auth")

JWKS_URL = "https://firebaseappcheck.googleapis.com/v1/jwks"
ISSUER_PREFIX = "https://firebaseappcheck.googleapis.com/"

# Same lifetime firebase_admin gives its JWKS cache.
JWKS_TTL_SECONDS = 6 * 60 * 60
# An unknown kid may trigger a re-download at most this often.
UNKNOWN_KID_REFRESH_INTERVAL_SECONDS = 5 * 60
# After a failed download (cold or stale cache), wait this long before trying
# again; requests in between are answered from what we have, or 503.
RETRY_AFTER_FAILURE_SECONDS = 30
# Short: a hung download holds a threadpool thread for this long.
FETCH_TIMEOUT_SECONDS = 8
# The JWKS document is ~2 KB; refuse to buffer anything absurd.
MAX_JWKS_BYTES = 1024 * 1024
# Clock skew tolerated on exp / iat / nbf. PyJWT >= 2.10 rejects an `iat` in
# the future with zero leeway by default, so a VM clock a second behind
# Google's would otherwise reject freshly minted tokens.
LEEWAY_SECONDS = 60
# App Check tokens are ~1 KB. Anything far bigger is not one.
MAX_TOKEN_CHARS = 8 * 1024

_KID_RE = re.compile(r"[A-Za-z0-9_-]{1,128}")
_PROJECT_ID_RE = re.compile(r"[a-z][a-z0-9-]{4,28}[a-z0-9]")


class TokenRejected(Exception):
    """The token is not a valid App Check token for this project → 401."""


class KeysUnavailable(Exception):
    """The signing keys needed to judge the token can't be obtained → 503."""


def validate_config() -> None:
    """Fail fast on a project id App Check tokens could never match.

    Called from main.py's lifespan when the api router is served outside
    debug mode, so a misconfiguration stops the service at boot instead of
    answering every request with 401.
    """
    project_id = config.GCP_PROJECT_ID
    if not isinstance(project_id, str) or not _PROJECT_ID_RE.fullmatch(project_id):
        raise RuntimeError(
            f"config.GCP_PROJECT_ID is not a valid GCP project id: {project_id!r} "
            "(set GOOGLE_CLOUD_PROJECT or fix the default in config.py)"
        )


def fetch_jwks() -> Dict[str, Any]:
    """Download and parse Google's App Check JWKS document."""
    request = urllib.request.Request(
        JWKS_URL, headers={"User-Agent": "mergulho-virtual-backend"}
    )
    with urllib.request.urlopen(request, timeout=FETCH_TIMEOUT_SECONDS) as response:
        status = getattr(response, "status", 200)
        if status != 200:
            raise OSError(f"JWKS endpoint answered HTTP {status}")
        body = response.read(MAX_JWKS_BYTES + 1)
    if len(body) > MAX_JWKS_BYTES:
        raise ValueError("JWKS document is too large")
    data = json.loads(body)
    if not isinstance(data, dict):
        raise ValueError("JWKS document is not a JSON object")
    return data


def _signing_keys(data: Dict[str, Any]) -> Dict[str, jwt.PyJWK]:
    """kid → key for every usable RSA signing key in a JWKS document."""
    keys: Dict[str, jwt.PyJWK] = {}
    for entry in data.get("keys") or []:
        if not isinstance(entry, dict):
            continue
        try:
            key = jwt.PyJWK(entry)
        except Exception:
            continue  # unsupported key type / malformed entry: skip just this one
        if key.key_id and key.public_key_use in ("sig", None):
            keys[key.key_id] = key
    if not keys:
        raise ValueError("JWKS document contains no usable signing keys")
    return keys


class JwksCache:
    """Thread-safe App Check signing-key cache (see the module docstring).

    ``fetch`` returns a parsed JWKS dict or raises; ``clock`` is monotonic
    seconds. Both are injectable for tests.
    """

    def __init__(
        self,
        fetch: Callable[[], Dict[str, Any]],
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._fetch = fetch
        self._clock = clock
        self._state_lock = threading.Lock()  # guards the fields below; never held across I/O
        self._fetch_lock = threading.Lock()  # held for the duration of one download
        self._keys: Dict[str, jwt.PyJWK] = {}
        self._fetched_at: Optional[float] = None  # last SUCCESSFUL download
        self._last_attempt: Optional[float] = None  # last download started

    # -- helpers (call with _state_lock held) ------------------------------

    def _is_fresh(self, now: float) -> bool:
        return self._fetched_at is not None and now - self._fetched_at < JWKS_TTL_SECONDS

    def _may_fetch(self, now: float, kid_known: bool) -> bool:
        if self._last_attempt is None:
            return True
        since = now - self._last_attempt
        if not self._keys or not self._is_fresh(now):
            return since >= RETRY_AFTER_FAILURE_SECONDS
        if kid_known:
            return False
        return since >= UNKNOWN_KID_REFRESH_INTERVAL_SECONDS

    # -- public -------------------------------------------------------------

    def refresh(self) -> bool:
        """Download the key set now. Returns True on success; never raises.

        A failure leaves the previous key set in place.
        """
        with self._fetch_lock:
            with self._state_lock:
                self._last_attempt = self._clock()
            return self._download_locked()

    def _download_locked(self) -> bool:
        """One download. Caller holds _fetch_lock (and not _state_lock)."""
        try:
            keys = _signing_keys(self._fetch())
        except Exception as e:
            logger.warning(
                "App Check JWKS download failed (%s: %s) — keeping %s",
                type(e).__name__, e,
                "the cached keys" if self._keys else "no keys (cache is cold)",
            )
            return False
        with self._state_lock:
            self._keys = keys
            self._fetched_at = self._clock()
        logger.info("App Check JWKS refreshed (%d signing keys)", len(keys))
        return True

    def get_key(self, kid: str) -> jwt.PyJWK:
        """The signing key for ``kid``.

        :raises TokenRejected: an up-to-date key set has no such kid.
        :raises KeysUnavailable: we can't tell — no keys at all, or the kid is
            unknown and the key set could not be confirmed current.
        """
        now = self._clock()
        with self._state_lock:
            key = self._keys.get(kid)
            if key is not None and self._is_fresh(now):
                return key  # fast path: no I/O, no waiting
            # Take the download lock *before* publishing the attempt, so any
            # request that sees the new _last_attempt also sees a download in
            # flight and waits for it. Non-blocking: lock order is always
            # state -> fetch here, and fetch -> state only in the downloader.
            fetch = self._may_fetch(now, kid_known=key is not None) and (
                self._fetch_lock.acquire(blocking=False)
            )
            if fetch:
                self._last_attempt = now

        if fetch:
            try:
                self._download_locked()
            finally:
                self._fetch_lock.release()
        elif self._fetch_lock.locked():
            # Another thread's download is in flight — wait for its result
            # rather than answering from a key set it is about to replace.
            with self._fetch_lock:
                pass

        now = self._clock()
        with self._state_lock:
            key = self._keys.get(kid)
            if key is not None:
                # Possibly from a stale set whose refresh failed: still a
                # genuine Google key, and better than failing every request.
                return key
            if not self._keys:
                raise KeysUnavailable("no App Check signing keys available")
            if (
                self._fetched_at is not None
                and now - self._fetched_at < UNKNOWN_KID_REFRESH_INTERVAL_SECONDS
            ):
                raise TokenRejected(f"unknown signing key id {kid!r}")
            raise KeysUnavailable(
                "unknown signing key id and the key set could not be refreshed"
            )


_cache = JwksCache(fetch=lambda: fetch_jwks())


def warm_up() -> bool:
    """Best-effort first download, so the first real request needn't wait."""
    return _cache.refresh()


def verify_token(token: str) -> Dict[str, Any]:
    """Verify an App Check token and return its claims.

    :raises TokenRejected: the token is not valid for this project.
    :raises KeysUnavailable: the signing keys could not be obtained.
    """
    if not isinstance(token, str) or not token:
        raise TokenRejected("token is empty")
    if len(token) > MAX_TOKEN_CHARS:
        raise TokenRejected("token is too long")
    if token.count(".") != 2:
        raise TokenRejected("token is not a three-segment JWT")

    # Cheap checks first: none of these touch the network.
    try:
        header = jwt.get_unverified_header(token)
    except jwt.InvalidTokenError as e:
        raise TokenRejected(f"undecodable header: {e}") from e
    if header.get("typ") != "JWT":
        raise TokenRejected("incorrect typ header")
    if header.get("alg") != "RS256":
        raise TokenRejected("incorrect alg header")
    kid = header.get("kid")
    if not isinstance(kid, str) or not _KID_RE.fullmatch(kid):
        raise TokenRejected("missing or malformed kid header")

    signing_key = _cache.get_key(kid)

    scoped_project_id = f"projects/{config.GCP_PROJECT_ID}"
    try:
        payload = jwt.decode(
            token,
            signing_key.key,
            algorithms=["RS256"],
            audience=scoped_project_id,
            leeway=LEEWAY_SECONDS,
            options={"require": ["exp"]},
        )
    except jwt.InvalidTokenError as e:
        raise TokenRejected(f"{type(e).__name__}: {e}") from e

    audience = payload.get("aud")
    if not isinstance(audience, list) or scoped_project_id not in audience:
        raise TokenRejected("incorrect aud claim")
    issuer = payload.get("iss")
    if not isinstance(issuer, str) or not issuer.startswith(ISSUER_PREFIX):
        raise TokenRejected("incorrect iss claim")
    subject = payload.get("sub")
    if not isinstance(subject, str) or not subject:
        raise TokenRejected("missing sub claim")

    payload["app_id"] = subject
    return payload
