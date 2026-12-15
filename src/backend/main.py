import asyncio
import logging
from contextlib import asynccontextmanager

from fastapi import FastAPI
from fastapi.staticfiles import StaticFiles

from api import app_check
from api.api import admin_router, api_router
from config import (
    DEBUG_MODE,
    INSTAGRAM_CACHE_DIR,
    LOCAL_STORAGE_DIR,
    LOCAL_STORAGE_URL_PREFIX,
    ROUTER_MODE,
)

# Without this, app loggers have no handler and INFO lines (e.g. the Instagram
# fetch job's "cached latest post") never reach journald — only WARNING+ leak
# out via Python's last-resort handler. Uvicorn's own loggers don't propagate,
# so this adds no duplicate access/error lines.
logging.basicConfig(level=logging.INFO)
# httpx logs every request line at INFO, full URL included — and the Instagram
# Graph calls carry `access_token=` in the query string. Keep that out of the log.
logging.getLogger("httpx").setLevel(logging.WARNING)
logging.getLogger("httpcore").setLevel(logging.WARNING)

logger = logging.getLogger("backend.startup")


@asynccontextmanager
async def lifespan(_app: FastAPI):
    if DEBUG_MODE:
        # Seed sample avistamentos so the web UI has data on a fresh emulator.
        # Wrapped so an unreachable emulator surfaces as a warning, not a crash.
        try:
            from scripts.seed_debug_data import seed_avistamentos
            seed_avistamentos()
        except Exception as e:
            logger.warning("Debug seed skipped: %s", e)
        # Same deal for the Instagram widget: a placeholder latest_post so the
        # Unity editor flow renders without real Instagram credentials.
        try:
            from scripts.seed_debug_data import seed_instagram_post
            seed_instagram_post()
        except Exception as e:
            logger.warning("Instagram debug seed skipped: %s", e)

    background_tasks: list[asyncio.Task] = []
    if ROUTER_MODE in ("api", "both") and not DEBUG_MODE:
        # App Check: a project id tokens can never match must stop the service
        # here, not answer every /api/v1 request with 401 (the app drops a
        # sighting after its second 401).
        app_check.validate_config()
        # Best-effort JWKS download in the background, so the first request
        # doesn't wait for it. A failure is only logged — verification retries
        # on demand and answers 503 until keys arrive.
        background_tasks.append(
            asyncio.create_task(asyncio.to_thread(app_check.warm_up))
        )

    # Instagram polling + token refresh run as plain asyncio tasks — single
    # process, single uvicorn worker (see CLAUDE.md), so no external scheduler.
    # Only started alongside the api router, which is what serves the data.
    if ROUTER_MODE in ("api", "both"):
        from services.instagram import instagram_fetch_loop, instagram_refresh_loop
        background_tasks += [
            asyncio.create_task(instagram_fetch_loop()),
            asyncio.create_task(instagram_refresh_loop()),
        ]

    yield

    for task in background_tasks:
        task.cancel()
    if background_tasks:
        await asyncio.gather(*background_tasks, return_exceptions=True)


def docs_settings(debug: bool) -> dict:
    """The interactive docs and the OpenAPI schema list every route, admin
    ones included; serve them only to local debug, never on the public host."""
    if debug:
        return {"docs_url": "/docs", "redoc_url": "/redoc", "openapi_url": "/openapi.json"}
    return {"docs_url": None, "redoc_url": None, "openapi_url": None}


app = FastAPI(lifespan=lifespan, **docs_settings(DEBUG_MODE))

app.mount("/static", StaticFiles(directory="static"), name="static")

# The Instagram image cache is read by /api/v1/latest-post/image via
# FileResponse (not a StaticFiles mount), but the fetch job and the debug seed
# both want the directory to exist up front.
INSTAGRAM_CACHE_DIR.mkdir(parents=True, exist_ok=True)

if DEBUG_MODE:
    # StaticFiles fails at import if the directory doesn't exist yet.
    LOCAL_STORAGE_DIR.mkdir(parents=True, exist_ok=True)
    app.mount(
        LOCAL_STORAGE_URL_PREFIX,
        StaticFiles(directory=str(LOCAL_STORAGE_DIR)),
        name="local_storage",
    )

if ROUTER_MODE in ("api", "both"):
    app.include_router(api_router)
if ROUTER_MODE in ("admin", "both"):
    app.include_router(admin_router)
