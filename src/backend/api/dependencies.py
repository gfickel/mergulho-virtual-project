"""FastAPI dependencies wired by the api router.

`verify_app_check` is attached to every route under /api/v1 so the Unity
client must carry a valid Firebase App Check token to call the backend. Tokens
are short-lived (default 1h) and bound to a real install of the signed APK on a
non-tampered device — App Check is the canonical defense for *unauthenticated*
public mobile apps, where any static API key baked into the APK would be
extracted within minutes. The verification itself lives in api.app_check.

Status codes matter to the client: the app retries a 5xx, but treats a second
401 as "this token will never be accepted" and drops the sighting. So 401 is
reserved for a token that was actually judged and found bad; anything that
stopped us from judging it is a 503.

Routes that take a request body must not declare it as File()/Form()/Body()
parameters: FastAPI parses those *before* resolving dependencies, so the
upload would be read in full before this gate runs. They take `Request` and
parse the body themselves (see api.multipart); a test pins this.

In debug mode (BACKEND_DEBUG=1) this short-circuits to allow the LAN dev
backend to keep accepting unauthenticated requests from the Unity editor and
test client.
"""

import logging
from typing import Optional

from fastapi import Header, HTTPException, status

import config  # live-readable so tests can monkey-patch DEBUG_MODE
from api import app_check

logger = logging.getLogger("backend.auth")


def verify_app_check(
    x_firebase_appcheck: Optional[str] = Header(default=None, alias="X-Firebase-AppCheck"),
) -> None:
    """Reject the request unless it carries a valid App Check token.

    Plain ``def`` on purpose: verification can block on the JWKS HTTPS fetch,
    so FastAPI runs this dependency in its threadpool, off the event loop.
    """
    if config.DEBUG_MODE:
        return

    if not x_firebase_appcheck:
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail="Missing X-Firebase-AppCheck header",
        )

    # Log lines carry the exception class and our own message — never the
    # token (none of app_check's messages include it).
    try:
        app_check.verify_token(x_firebase_appcheck)
    except app_check.TokenRejected as e:
        logger.warning("App Check token rejected: %s", e)
        raise HTTPException(
            status_code=status.HTTP_401_UNAUTHORIZED,
            detail="Invalid App Check token",
        )
    except app_check.KeysUnavailable as e:
        logger.error("App Check verification unavailable: %s", e)
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="App Check verification temporarily unavailable",
        )
    except Exception as e:
        # A bug or an environment problem, not a verdict on the token.
        logger.error(
            "App Check verification crashed (%s: %s)", type(e).__name__, e
        )
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="App Check verification temporarily unavailable",
        )
