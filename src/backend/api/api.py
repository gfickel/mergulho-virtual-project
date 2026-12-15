"""Two-router layout for client-vs-admin separation.

- api_router (/api/v1/*): Unity-bound JSON endpoints, gated by Firebase App
  Check (api.dependencies.verify_app_check).
- admin_router (no prefix): operator HTML endpoints. In prod Cloudflare
  Access gates /avistamentos* and /telemetria* at the edge, and the same
  Access JWT is verified again here (api.admin_auth.verify_cloudflare_access).
  The landing page GET / is not covered by Access and stays open; it serves
  no data.

Production is one GCE e2-micro VM running a single uvicorn process with
ROUTER_MODE=both behind a Cloudflare Tunnel, so both routers share one
process. Their (method, path) pairs don't overlap: the app router owns
/api/v1/*, admin owns / plus /avistamentos* and /telemetria*.
"""

from fastapi import APIRouter, Depends, Request
from fastapi.responses import HTMLResponse

from api.admin_auth import verify_cloudflare_access
from api.dependencies import verify_app_check
from api.endpoints import (
    avistamentos_admin,
    avistamentos_api,
    diagnostics_api,
    instagram_api,
    telemetria_admin,
)
from config import templates


api_router = APIRouter(prefix="/api/v1", dependencies=[Depends(verify_app_check)])
api_router.include_router(avistamentos_api.router, tags=["avistamentos"])
api_router.include_router(instagram_api.router, tags=["instagram"])
api_router.include_router(diagnostics_api.router, tags=["diagnostics"])


admin_router = APIRouter()
admin_router.include_router(
    avistamentos_admin.router,
    tags=["avistamentos"],
    dependencies=[Depends(verify_cloudflare_access)],
)
admin_router.include_router(
    telemetria_admin.router,
    tags=["telemetria"],
    dependencies=[Depends(verify_cloudflare_access)],
)


@admin_router.get("/", response_class=HTMLResponse)
def index(request: Request):
    return templates.TemplateResponse("index.html", {"request": request})
