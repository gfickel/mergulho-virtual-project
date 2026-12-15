"""In-app checks for the operator (admin) HTML routes.

Cloudflare Access already gates ``/avistamentos*`` and ``/telemetria*`` at the
edge. These dependencies are defense in depth, so that a request reaching
uvicorn without going through Access (a tunnel/Access misconfiguration, a
local process or SSRF hitting 127.0.0.1:8000) is refused:

- ``verify_cloudflare_access``: every request must carry a Cloudflare Access
  JWT. Cloudflare adds it to each proxied request as the
  ``Cf-Access-Jwt-Assertion`` header; the ``CF_Authorization`` cookie is the
  fallback. The token is checked against the team's signing certs: RS256,
  ``aud`` = the Access application's AUD tag, ``iss`` = the team domain, and
  ``exp``.
- ``verify_same_origin``: CSRF guard for the state-changing admin POSTs
  (edit, delete). The browser automatically attaches the Access cookie to
  cross-site requests, so Access alone doesn't stop a forged form post.

Both are skipped when ``config.DEBUG_MODE`` is on, like App Check, because
local dev has no Cloudflare in front of it.

Settings come from env vars, read on every call:
  CF_ACCESS_TEAM_DOMAIN  default mergulhovirtual.cloudflareaccess.com
  CF_ACCESS_AUD          default: the AUD tag of the operator Access app.
                         Comma-separate several if more apps are added.
  CF_ACCESS_VERIFY       "off" turns the JWT check off. This is an emergency
                         rollback only; the CSRF check stays on.
"""

from __future__ import annotations

import json
import logging
import os
import threading
import time
import urllib.request
from typing import Any, Dict, Optional
from urllib.parse import urlsplit

import jwt
from fastapi import HTTPException, Request, status

import config  # live-readable so tests can monkey-patch DEBUG_MODE

logger = logging.getLogger("backend.admin_auth")

DEFAULT_TEAM_DOMAIN = "mergulhovirtual.cloudflareaccess.com"
DEFAULT_AUD = "98505fcb7df9d24c4ef04dde905404a975345a6f87b851eb8dec74f3cb4df71b"

ACCESS_JWT_HEADER = "Cf-Access-Jwt-Assertion"
ACCESS_COOKIE = "CF_Authorization"

# Allowed clock skew between Cloudflare and the VM when checking exp/iat/nbf.
_LEEWAY_SECONDS = 60
_CERTS_TIMEOUT_SECONDS = 5
# Cached certs are re-fetched after this long even if every kid still
# matches, so a key Cloudflare has revoked stops being accepted.
_CERTS_MAX_AGE_SECONDS = 6 * 60 * 60
# Minimum gap between two fetches. Stops a stream of tokens with a made-up
# `kid` from turning every request into an outbound HTTPS call.
_MIN_REFETCH_INTERVAL_SECONDS = 60


def _team_domain() -> str:
    domain = os.getenv("CF_ACCESS_TEAM_DOMAIN", DEFAULT_TEAM_DOMAIN).strip()
    # Accept either the bare host or a full URL.
    return domain.removeprefix("https://").removeprefix("http://").rstrip("/")


def _audiences() -> list[str]:
    raw = os.getenv("CF_ACCESS_AUD", DEFAULT_AUD)
    return [a.strip() for a in raw.split(",") if a.strip()]


def _verification_enabled() -> bool:
    return os.getenv("CF_ACCESS_VERIFY", "on").strip().lower() not in (
        "0", "off", "false", "no",
    )


class CertsUnavailable(Exception):
    """No signing certs could be obtained and none are cached."""


def _fetch_certs(team_domain: str) -> Dict[str, Any]:
    """GET https://<team>/cdn-cgi/access/certs → the JWKS document."""
    req = urllib.request.Request(
        f"https://{team_domain}/cdn-cgi/access/certs",
        headers={"User-Agent": "mergulho-backend"},
    )
    with urllib.request.urlopen(req, timeout=_CERTS_TIMEOUT_SECONDS) as resp:
        return json.load(resp)


class _CertCache:
    """Thread-safe kid → public key cache.

    The last good key set is kept when a fetch fails. Fetches are rate-limited
    to one per _MIN_REFETCH_INTERVAL_SECONDS, whatever triggered them.
    """

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._keys: Dict[str, Any] = {}
        self._team: Optional[str] = None
        self._fetched_at = 0.0  # last successful fetch
        self._attempted_at = 0.0  # last attempt, successful or not

    def reset(self) -> None:
        with self._lock:
            self._keys = {}
            self._team = None
            self._fetched_at = 0.0
            self._attempted_at = 0.0

    def _refresh_locked(self, team: str) -> None:
        self._attempted_at = time.monotonic()
        try:
            doc = _fetch_certs(team)
            keys = {}
            for jwk in doc.get("keys", []):
                kid = jwk.get("kid")
                if kid:
                    keys[kid] = jwt.PyJWK.from_dict(jwk, algorithm="RS256").key
        except Exception as e:  # network, JSON, malformed JWK
            logger.warning(
                "Cloudflare Access certs fetch failed (%s); %s",
                type(e).__name__,
                "keeping cached keys" if self._keys else "no keys cached",
            )
            return
        if not keys:
            logger.warning("Cloudflare Access certs response had no usable keys")
            return
        self._keys = keys
        self._team = team
        self._fetched_at = time.monotonic()

    def get_key(self, kid: Optional[str]) -> Any:
        """The public key for ``kid``, or None if kid is unknown.

        :raises CertsUnavailable: no key set is cached and a fetch is
            failing or rate-limited.
        """
        team = _team_domain()
        with self._lock:
            if self._team is not None and self._team != team:
                # The team domain changed via env; drop the old team's keys.
                self._keys, self._team, self._fetched_at = {}, None, 0.0

            now = time.monotonic()
            stale = not self._keys or now - self._fetched_at > _CERTS_MAX_AGE_SECONDS
            unknown = kid is not None and kid not in self._keys
            may_fetch = now - self._attempted_at >= _MIN_REFETCH_INTERVAL_SECONDS
            # The lock is held during the fetch so concurrent misses share
            # one fetch. The fetch is bounded by a short timeout.
            if (stale or unknown) and may_fetch:
                self._refresh_locked(team)

            if not self._keys:
                raise CertsUnavailable()
            return self._keys.get(kid) if kid else None


_cert_cache = _CertCache()


def _forbidden(reason: str) -> HTTPException:
    logger.warning("Cloudflare Access check failed: %s", reason)
    return HTTPException(status_code=status.HTTP_403_FORBIDDEN, detail="Forbidden")


def verify_cloudflare_access(request: Request) -> None:
    """Reject the request unless it carries a valid Cloudflare Access JWT.

    Plain ``def`` on purpose: a cert fetch blocks, so FastAPI runs this in its
    threadpool instead of on the event loop.
    """
    if config.DEBUG_MODE or not _verification_enabled():
        return

    token = request.headers.get(ACCESS_JWT_HEADER) or request.cookies.get(ACCESS_COOKIE)
    if not token:
        raise _forbidden("no Access token")

    try:
        header = jwt.get_unverified_header(token)
    except jwt.PyJWTError:
        raise _forbidden("malformed token")
    if header.get("alg") != "RS256":
        raise _forbidden("unexpected alg")

    try:
        key = _cert_cache.get_key(header.get("kid"))
    except CertsUnavailable:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="Access verification temporarily unavailable",
        )
    if key is None:
        raise _forbidden("unknown signing key")

    team = _team_domain()
    try:
        claims = jwt.decode(
            token,
            key,
            algorithms=["RS256"],
            audience=_audiences(),
            issuer=f"https://{team}",
            leeway=_LEEWAY_SECONDS,
            options={"require": ["exp", "iss", "aud"]},
        )
    except jwt.PyJWTError as e:
        # The exception class names the failed check (aud, iss, expiry,
        # signature). The token itself is never logged.
        raise _forbidden(type(e).__name__)

    # Lets handlers or logs say who did what.
    request.state.access_email = claims.get("email")
    logger.debug("Cloudflare Access OK: %s", claims.get("email"))


def _host_of(url: str) -> Optional[str]:
    try:
        parts = urlsplit(url)
    except ValueError:
        return None
    return parts.netloc.lower() or None


def verify_same_origin(request: Request) -> None:
    """CSRF guard for admin POSTs: the request must come from our own pages.

    If the browser sent ``Sec-Fetch-Site`` it must be ``same-origin``.
    Otherwise ``Origin``, or ``Referer`` when Origin is missing, must name the
    request's own ``Host``. A request with none of the three headers is
    refused. Only the host is compared, not the scheme: behind the tunnel
    uvicorn sees plain http while the browser's Origin is https.
    """
    if config.DEBUG_MODE:
        return

    fetch_site = request.headers.get("sec-fetch-site")
    if fetch_site is not None:
        if fetch_site.lower() == "same-origin":
            return
        raise _forbidden(f"cross-site POST (Sec-Fetch-Site={fetch_site!r})")

    host = (request.headers.get("host") or "").lower()
    source = request.headers.get("origin") or request.headers.get("referer")
    if not source or source == "null":
        raise _forbidden("POST without Sec-Fetch-Site/Origin/Referer")
    if not host or _host_of(source) != host:
        raise _forbidden("cross-origin POST")
