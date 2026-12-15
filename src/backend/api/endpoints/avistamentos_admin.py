"""Operator-facing avistamentos endpoints (HTML).

Mounted with no prefix by api.api. Cloudflare Access gates /avistamentos* at
the edge. api.api also attaches verify_cloudflare_access to every route here,
so the Access JWT is checked again in-process. The two POST routes add a
same-origin (CSRF) check on top.
"""

from datetime import datetime
from typing import Annotated, Any, Dict, Optional

from fastapi import APIRouter, Depends, HTTPException, Request
from fastapi.responses import RedirectResponse
from pydantic import BeforeValidator
from starlette.concurrency import run_in_threadpool

from api.admin_auth import verify_same_origin
from config import templates
from database import db
from services.avistamentos import (
    build_avistamentos_url,
    count_avistamentos,
    query_avistamentos,
)
from services.filter_options import invalidate_cache, list_distinct_filter_values
from services.storage import find_video_blob, generate_signed_url


router = APIRouter()


# The HTML filter form submits empty strings for blank number inputs
# (e.g. ?dia_registro=&mes_registro=); without this coercion FastAPI rejects
# them with int_parsing errors instead of treating them as "no filter."
OptionalIntFromForm = Annotated[
    Optional[int],
    BeforeValidator(lambda v: None if v == "" else v),
]

# Same coercion for select fields that submit "" when "Todos" is picked.
OptionalStrFromForm = Annotated[
    Optional[str],
    BeforeValidator(lambda v: None if v == "" else v),
]


# Free-text inputs of templates/avistamentos/edit.html (type="text" / "url"
# and the textarea). A blank submitted for one of these is the operator
# clearing the field, so it is written as "". Every other input on that form
# is a <select> or a number input, where a blank is skipped instead: the
# browser submits "" whenever the stored value can't be shown by the control
# (e.g. modo_registro="app" is not among the options), and writing that back
# would wipe data the operator never touched. `registro` and `concatenado`
# are readonly and deliberately not listed.
_FREE_TEXT_FIELDS = frozenset(
    {
        "nome_popular",
        "nome_cientifico",
        "local",
        "observador",
        "responsavel_anotacao",
        "operadora_empresa_foto",
        "link_instagram",
        "outra_ID",
        "observacao",
    }
)


# Every editable input of templates/avistamentos/edit.html, i.e. the only
# keys update_avistamento_form will write. Anything else in the POST body is
# ignored, so a crafted form can't add arbitrary fields. Dotted keys are
# ignored too, because Firestore's update() would read "a.b" as a nested
# field path. `registro` and `concatenado` are readonly in the form and left
# out on purpose.
# tests/api/endpoints/test_admin_auth.py checks this list against the template.
_EDITABLE_FIELDS = _FREE_TEXT_FIELDS | frozenset(
    {
        "quantidade",
        "sexo",
        "tamanho_estimado",
        "dia_registro",
        "mes_registro",
        "ano_registro",
        "classificacao_observador",
        "comportamento",
        "interacao",
        "modo_registro",
        "dia_anotacao",
        "mes_anotacao",
        "ano_anotacao",
        "recebido_por",
    }
)


# Handlers below are plain `def` (not `async def`) wherever they never await:
# Firestore, GCS and URL signing are blocking calls, and FastAPI runs sync
# handlers in its threadpool instead of on the single worker's event loop.
@router.get("/avistamentos")
def list_avistamentos(
    request: Request,
    page: int = 1,
    page_size: int = 10,
    dia_registro: OptionalIntFromForm = None,
    mes_registro: OptionalIntFromForm = None,
    ano_registro: OptionalIntFromForm = None,
    local: OptionalStrFromForm = None,
    nome_popular: OptionalStrFromForm = None,
):
    """Paginated HTML list of avistamentos with filter form."""
    filter_kwargs = dict(
        dia_registro=dia_registro,
        mes_registro=mes_registro,
        ano_registro=ano_registro,
        local=local,
        nome_popular=nome_popular,
    )
    total = count_avistamentos(**filter_kwargs)
    # Clamp page_size up front so total_pages matches what query_avistamentos
    # will actually use (it also clamps page_size to [1, 100] internally).
    page_size = max(min(page_size, 100), 1)
    total_pages = max(1, (total + page_size - 1) // page_size)
    page = max(1, min(page, total_pages))

    # has_more is ignored here: "a full page came back" can't tell a full last
    # page from one with more behind it. total_pages can (see next_page below).
    items, page, page_size, _has_more = query_avistamentos(
        page=page,
        page_size=page_size,
        **filter_kwargs,
    )

    # Signed-URL generation is NOT local on the VM: there is no private key, so
    # each URL is signed through the IAM `signBlob` API — one HTTPS call per row
    # (see services.storage._get_signing_credentials).
    # <img onerror> in the template falls back when the object is missing.
    for a in items:
        try:
            a["image_url"] = generate_signed_url(f"imagens/{a['registro']}.jpg")
        except Exception:
            a["image_url"] = None

    next_page = page + 1 if page < total_pages else None
    prev_page = page - 1 if page > 1 else None

    next_page_url = (
        build_avistamentos_url(next_page, page_size, **filter_kwargs)
        if next_page
        else None
    )
    prev_page_url = (
        build_avistamentos_url(prev_page, page_size, **filter_kwargs)
        if prev_page
        else None
    )

    distinct = list_distinct_filter_values()

    return templates.TemplateResponse(
        "avistamentos/list.html",
        {
            "request": request,
            "items": items,
            "page": page,
            "page_size": page_size,
            "next_page_url": next_page_url,
            "prev_page_url": prev_page_url,
            "total": total,
            "total_pages": total_pages,
            "dia_registro": dia_registro,
            "mes_registro": mes_registro,
            "ano_registro": ano_registro,
            "local": local,
            "nome_popular": nome_popular,
            # Newest-first list for the Ano dropdown. Static range keeps this
            # cheap; Firestore has no efficient distinct-year aggregation and
            # the operator UI doesn't need it to be data-derived.
            "year_options": list(range(datetime.now().year, 1999, -1)),
            "beach_options": distinct["beaches"],
            "species_options": distinct["species"],
        },
    )


@router.get("/avistamentos/{registro}")
def read_avistamento(request: Request, registro: str):
    """HTML detail page for a single avistamento."""
    doc_ref = db.collection("avistamentos").document(registro)
    doc = doc_ref.get()

    if not doc.exists:
        raise HTTPException(status_code=404, detail="Avistamento não encontrado")

    avistamento = doc.to_dict()

    image_filename = f"imagens/{registro}.jpg"
    try:
        image_url = generate_signed_url(image_filename)
    except Exception as e:
        print(f"Erro ao gerar URL assinada: {e}")
        image_url = None

    # Some registros are videos instead of photos,
    # stored by convention at videos/<registro>.<ext>.
    video_url = None
    try:
        video_blob = find_video_blob(registro)
        if video_blob:
            video_url = generate_signed_url(video_blob)
    except Exception as e:
        print(f"Erro ao gerar URL assinada do vídeo: {e}")

    return templates.TemplateResponse(
        request=request,
        name="avistamentos/view.html",
        context={
            "request": request,
            "registro": registro,
            "avistamento": avistamento,
            "image_url": image_url,
            "video_url": video_url,
        },
    )


@router.get("/avistamentos/{registro}/edit")
def edit_avistamento_form(request: Request, registro: str):
    """HTML edit form for a single avistamento."""
    doc_ref = db.collection("avistamentos").document(registro)
    doc = doc_ref.get()

    if not doc.exists:
        raise HTTPException(status_code=404, detail="Avistamento não encontrado")

    avistamento = doc.to_dict()

    return templates.TemplateResponse(
        request=request,
        name="avistamentos/edit.html",
        context={"request": request, "registro": registro, "avistamento": avistamento},
    )


@router.post("/avistamentos/{registro}", dependencies=[Depends(verify_same_origin)])
async def update_avistamento_form(registro: str, request: Request):
    """Form submit from edit.html. Redirects back to the view page.

    Stays async because it awaits ``request.form()``; the blocking Firestore
    calls go through the threadpool so they don't stall the event loop.
    """
    doc_ref = db.collection("avistamentos").document(registro)
    doc = await run_in_threadpool(doc_ref.get)

    if not doc.exists:
        raise HTTPException(status_code=404, detail="Avistamento não encontrado")

    form_data = await request.form()
    update_data: Dict[str, Any] = {}
    for key, value in form_data.items():
        # Only fields the edit form renders (never registro/concatenado, never
        # a dotted path), and skip the "None" sentinel and non-text parts.
        if key not in _EDITABLE_FIELDS or not isinstance(value, str) or value == "None":
            continue
        if value:
            update_data[key] = value
        elif key in _FREE_TEXT_FIELDS:
            # Blank free-text input = the operator cleared it. Blank selects
            # (and anything else) are skipped — see _FREE_TEXT_FIELDS.
            update_data[key] = ""

    if update_data:
        await run_in_threadpool(doc_ref.update, update_data)
        # An edit can introduce or retire a local / nome_popular value.
        invalidate_cache()

    return RedirectResponse(url=f"/avistamentos/{registro}", status_code=303)


@router.post(
    "/avistamentos/{registro}/delete", dependencies=[Depends(verify_same_origin)]
)
def delete_avistamento_form(registro: str):
    """Form submit from the view page's danger zone. Redirects to the list."""
    doc_ref = db.collection("avistamentos").document(registro)
    doc = doc_ref.get()

    if not doc.exists:
        raise HTTPException(status_code=404, detail="Avistamento não encontrado")

    doc_ref.delete()
    # The deleted record may have been the last one with its local / nome_popular.
    invalidate_cache()

    return RedirectResponse(url="/avistamentos", status_code=303)
