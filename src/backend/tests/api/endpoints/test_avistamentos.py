import pytest
from unittest.mock import MagicMock, patch
from httpx import AsyncClient


@pytest.mark.asyncio
async def test_list_avistamentos_html(async_client: AsyncClient, mock_admin_list_services):
    mock_admin_list_services.return_value = ([], 1, 10, False)

    response = await async_client.get("/avistamentos")

    assert response.status_code == 200
    assert "text/html" in response.headers["content-type"]


@pytest.mark.asyncio
async def test_list_avistamentos_has_no_dead_new_link(
    async_client: AsyncClient, mock_admin_list_services
):
    # No route serves /avistamentos/new (it used to fall through to
    # /avistamentos/{registro} and show a raw JSON 404).
    response = await async_client.get("/avistamentos")

    assert response.status_code == 200
    assert "/avistamentos/new" not in response.text
    assert "Novo avistamento" not in response.text


async def _get_list_page(async_client: AsyncClient, url: str, total: int, n_items: int):
    """GET the HTML list with count=total and a full/partial page of n_items.

    query_avistamentos' own has_more is forced to True on purpose: the handler
    must not trust it (a full page says nothing about a next one).
    """
    items = [{"registro": f"r{i:03d}", "nome_popular": "Tubarão"} for i in range(n_items)]

    def fake_query(page, page_size, **_filters):
        return [dict(i) for i in items], page, page_size, True

    with patch(
        "api.endpoints.avistamentos_admin.query_avistamentos", side_effect=fake_query
    ), patch(
        "api.endpoints.avistamentos_admin.count_avistamentos", return_value=total
    ), patch(
        "api.endpoints.avistamentos_admin.list_distinct_filter_values",
        return_value={"beaches": [], "species": []},
    ):
        return await async_client.get(url)


@pytest.mark.asyncio
async def test_list_avistamentos_no_next_link_on_full_last_page(async_client: AsyncClient):
    # Exactly 20 records, page size 10: page 2 is full AND last.
    response = await _get_list_page(
        async_client, "/avistamentos?page=2&page_size=10", total=20, n_items=10
    )

    assert response.status_code == 200
    assert "page=3" not in response.text
    assert "page=1&amp;page_size=10" in response.text  # "Anterior" still there


@pytest.mark.asyncio
async def test_list_avistamentos_next_link_when_more_pages(async_client: AsyncClient):
    response = await _get_list_page(
        async_client, "/avistamentos?page=1&page_size=10", total=20, n_items=10
    )

    assert response.status_code == 200
    assert "page=2&amp;page_size=10" in response.text


@pytest.mark.asyncio
async def test_create_avistamento(async_client: AsyncClient, mock_api_db):
    # Idempotency-Key not yet present in Firestore → endpoint creates the doc.
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch(
        "api.endpoints.avistamentos_api.resize_image_preserving_exif",
        return_value=b"resized",
    ), patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-001"},
            data={
                "timestamp": "2026-05-11T12:00:00Z",
                "beach": "Baía do Sancho",
                "species_guess": "Tubarão-martelo",
                "notes": "Two sharks circling",
            },
            files={"photo": ("photo.jpg", b"fake-jpeg-bytes", "image/jpeg")},
        )

    assert response.status_code == 201
    body = response.json()
    assert body["status"] == "created"
    assert body["registro"] == "test-key-001"
    assert body["avistamento"]["modo_registro"] == "app"
    # The blob keys are load-bearing: view/list pages sign imagens/<registro>.jpg.
    assert mock_upload.call_count == 2
    original_call, display_call = mock_upload.call_args_list
    assert original_call.args[0] == "originals/test-key-001.jpg"
    assert original_call.args[1] == b"fake-jpeg-bytes"  # raw bytes, EXIF intact
    assert display_call.args[0] == "imagens/test-key-001.jpg"
    assert display_call.args[1] == b"resized"
    assert display_call.args[2] == "image/jpeg"
    mock_doc_ref.set.assert_called_once()


@pytest.mark.asyncio
async def test_create_avistamento_unknown_extension_falls_back_to_jpg(
    async_client: AsyncClient, mock_api_db
):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch(
        "api.endpoints.avistamentos_api.resize_image_preserving_exif",
        return_value=b"resized",
    ), patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-ext"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.bmp", b"fake", "image/bmp")},
        )

    assert response.status_code == 201
    assert mock_upload.call_args_list[0].args[0] == "originals/test-key-ext.jpg"


@pytest.mark.asyncio
async def test_create_avistamento_idempotent(async_client: AsyncClient, mock_api_db):
    # Existing doc with same Idempotency-Key → endpoint returns 200 + existing payload.
    mock_doc_ref = MagicMock()
    existing = mock_doc_ref.get.return_value
    existing.exists = True
    existing.to_dict.return_value = {"registro": "test-key-002", "modo_registro": "app"}
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-002"},
        data={"timestamp": "2026-05-11T12:00:00Z"},
        files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
    )

    assert response.status_code == 200
    assert response.json()["status"] == "already_exists"
    mock_doc_ref.set.assert_not_called()


@pytest.mark.asyncio
async def test_create_avistamento_missing_idempotency_key(async_client: AsyncClient):
    response = await async_client.post(
        "/api/v1/avistamentos",
        data={"timestamp": "2026-05-11T12:00:00Z"},
        files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
    )
    assert response.status_code == 400


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "bad_key",
    [
        "a/b",                 # invalid Firestore document path → used to 500
        "abcd1234/efgh5678",   # long enough, still has a slash
        "a/b/c",               # would address a nested document
        "x" * 65,              # over-long
        "short",               # under 8 chars
        "has space 123",
        "dots.are.not.ok",
    ],
)
async def test_create_avistamento_rejects_malformed_idempotency_key(
    async_client: AsyncClient, mock_api_db, bad_key
):
    with patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": bad_key},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
        )

    assert response.status_code == 400
    assert "Idempotency-Key" in response.json()["detail"]
    # Rejected before Firestore or the bucket is touched at all.
    mock_api_db.collection.assert_not_called()
    mock_upload.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "good_key",
    [
        "0123456789abcdef0123456789ABCDEF",  # what the app sends: 32-hex GUID
        "x" * 64,                            # upper length bound
        "ab_cd-12",                          # lower length bound, _ and -
    ],
)
async def test_create_avistamento_accepts_well_formed_idempotency_key(
    async_client: AsyncClient, mock_api_db, good_key
):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch(
        "api.endpoints.avistamentos_api.resize_image_preserving_exif",
        return_value=b"resized",
    ), patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": good_key},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
        )

    assert response.status_code == 201
    assert response.json()["registro"] == good_key
    mock_api_db.collection.return_value.document.assert_called_once_with(good_key)
    assert mock_upload.call_args_list[1].args[0] == f"imagens/{good_key}.jpg"


@pytest.mark.asyncio
async def test_create_avistamento_photo_too_large(
    async_client: AsyncClient, mock_api_db, monkeypatch
):
    from api.endpoints import avistamentos_api

    # The real cap is 30 MB (the app's own limit is 20 MB).
    assert avistamentos_api.MAX_PHOTO_BYTES == 30 * 1024 * 1024
    # Shrink it so the test doesn't have to push 30 MB through the stack.
    monkeypatch.setattr(avistamentos_api, "MAX_PHOTO_BYTES", 1024)

    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-413"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"x" * 1025, "image/jpeg")},
        )

    assert response.status_code == 413
    mock_upload.assert_not_called()
    mock_doc_ref.set.assert_not_called()


@pytest.mark.asyncio
async def test_create_avistamento_photo_at_the_limit_is_accepted(
    async_client: AsyncClient, mock_api_db, monkeypatch
):
    from api.endpoints import avistamentos_api

    monkeypatch.setattr(avistamentos_api, "MAX_PHOTO_BYTES", 1024)

    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch(
        "api.endpoints.avistamentos_api.resize_image_preserving_exif",
        return_value=b"resized",
    ), patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-fits"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"x" * 1024, "image/jpeg")},
        )

    assert response.status_code == 201
    assert mock_upload.call_args_list[0].args[1] == b"x" * 1024  # nothing truncated


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "timestamp, expected_date, expected_iso",
    [
        # 22:30 on the 13th in Noronha (UTC-2) is already the 14th in UTC.
        ("2026-12-14T00:30:00Z", ("13", "12", "2026"), "2026-12-14T00:30:00+00:00"),
        # New Year's Eve, 23:59:59 island time.
        ("2027-01-01T01:59:59Z", ("31", "12", "2026"), "2027-01-01T01:59:59+00:00"),
        # Midday UTC: same calendar day on the island.
        ("2026-05-11T12:00:00Z", ("11", "5", "2026"), "2026-05-11T12:00:00+00:00"),
        # Naive timestamp: no offset to convert from, taken as is.
        ("2026-12-14T00:30:00", ("14", "12", "2026"), "2026-12-14T00:30:00"),
    ],
)
async def test_create_avistamento_date_fields_use_island_time(
    async_client: AsyncClient, mock_api_db, timestamp, expected_date, expected_iso
):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch(
        "api.endpoints.avistamentos_api.resize_image_preserving_exif",
        return_value=b"resized",
    ), patch("api.endpoints.avistamentos_api.upload_bytes"):
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-date"},
            data={"timestamp": timestamp},
            files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
        )

    assert response.status_code == 201
    stored = mock_doc_ref.set.call_args.args[0]
    assert (
        stored["dia_registro"],
        stored["mes_registro"],
        stored["ano_registro"],
    ) == expected_date
    # The stored instant itself is not shifted.
    assert stored["data_hora_iso"] == expected_iso
    assert response.json()["avistamento"] == stored


@pytest.mark.asyncio
async def test_create_avistamento_decompression_bomb_is_415(
    async_client: AsyncClient, mock_api_db, monkeypatch
):
    # Real bytes through the real Pillow pipeline: a valid image over Pillow's
    # pixel limit must be a permanent 415, not a 500 the app retries forever.
    import io
    from PIL import Image

    buf = io.BytesIO()
    Image.new("RGB", (400, 400)).save(buf, format="JPEG")
    monkeypatch.setattr(Image, "MAX_IMAGE_PIXELS", 100)

    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-bomb"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", buf.getvalue(), "image/jpeg")},
        )

    assert response.status_code == 415
    mock_upload.assert_not_called()
    mock_doc_ref.set.assert_not_called()


@pytest.mark.asyncio
async def test_create_avistamento_invalid_timestamp(async_client: AsyncClient, mock_api_db):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-ts"},
        data={"timestamp": "11/05/2026 12:00"},
        files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
    )
    assert response.status_code == 400
    assert "timestamp" in response.json()["detail"]


@pytest.mark.asyncio
async def test_create_avistamento_empty_photo(async_client: AsyncClient, mock_api_db):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-empty"},
        data={"timestamp": "2026-05-11T12:00:00Z"},
        files={"photo": ("photo.jpg", b"", "image/jpeg")},
    )
    assert response.status_code == 400
    assert response.json()["detail"] == "photo is empty"


@pytest.mark.asyncio
async def test_create_avistamento_missing_photo(async_client: AsyncClient):
    # Multipart body with a file part under the wrong name: no photo at all.
    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-nophoto"},
        data={"timestamp": "2026-05-11T12:00:00Z"},
        files={"other": ("x.jpg", b"fake", "image/jpeg")},
    )
    assert response.status_code == 422
    assert "photo" in response.json()["detail"]


@pytest.mark.asyncio
async def test_create_avistamento_missing_timestamp(async_client: AsyncClient):
    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-nots"},
        files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
    )
    assert response.status_code == 422
    assert "timestamp" in response.json()["detail"]


@pytest.mark.asyncio
async def test_create_avistamento_photo_sent_as_text_field_is_missing(
    async_client: AsyncClient,
):
    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-textphoto"},
        data={"timestamp": "2026-05-11T12:00:00Z", "photo": "not-a-file"},
        files={"other": ("x.jpg", b"fake", "image/jpeg")},
    )
    assert response.status_code == 422


@pytest.mark.asyncio
async def test_create_avistamento_non_multipart_body_rejected(async_client: AsyncClient):
    response = await async_client.post(
        "/api/v1/avistamentos",
        headers={"Idempotency-Key": "test-key-urlenc"},
        data={"timestamp": "2026-05-11T12:00:00Z"},
    )
    assert response.status_code == 400
    assert "multipart" in response.json()["detail"]


@pytest.mark.asyncio
async def test_create_avistamento_body_over_cap_refused_before_parsing(
    async_client: AsyncClient, monkeypatch
):
    from api import multipart
    from api.endpoints import avistamentos_api

    monkeypatch.setattr(avistamentos_api, "MAX_PHOTO_BYTES", 1024)
    monkeypatch.setattr(avistamentos_api, "_BODY_OVERHEAD_BYTES", 1024)
    with patch.object(multipart, "MultiPartParser") as parser, patch(
        "api.endpoints.avistamentos_api.upload_bytes"
    ) as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-bigbody"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"x" * 5000, "image/jpeg")},
        )
    assert response.status_code == 413
    parser.assert_not_called()
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_create_avistamento_blocking_work_runs_off_the_event_loop(
    async_client: AsyncClient, mock_api_db
):
    import threading

    loop_thread = threading.get_ident()
    seen = {}
    mock_doc_ref = MagicMock()
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    def fake_get():
        seen["get"] = threading.get_ident()
        return MagicMock(exists=False)

    def fake_resize(*_a, **_k):
        seen["resize"] = threading.get_ident()
        return b"resized"

    def fake_upload(*_a, **_k):
        seen["upload"] = threading.get_ident()

    mock_doc_ref.get.side_effect = fake_get
    with patch(
        "api.endpoints.avistamentos_api.resize_image_preserving_exif", side_effect=fake_resize
    ), patch("api.endpoints.avistamentos_api.upload_bytes", side_effect=fake_upload):
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-thread"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"fake", "image/jpeg")},
        )

    assert response.status_code == 201
    assert seen and all(t != loop_thread for t in seen.values())


@pytest.mark.asyncio
async def test_create_avistamento_undecodable_image(async_client: AsyncClient, mock_api_db):
    # Real bytes through the real Pillow pipeline — not a mock. Garbage that
    # isn't an image must surface as 415, and nothing may be uploaded.
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_api_db.collection.return_value.document.return_value = mock_doc_ref

    with patch("api.endpoints.avistamentos_api.upload_bytes") as mock_upload:
        response = await async_client.post(
            "/api/v1/avistamentos",
            headers={"Idempotency-Key": "test-key-415"},
            data={"timestamp": "2026-05-11T12:00:00Z"},
            files={"photo": ("photo.jpg", b"definitely not an image", "image/jpeg")},
        )

    assert response.status_code == 415
    mock_upload.assert_not_called()
    mock_doc_ref.set.assert_not_called()


@pytest.mark.asyncio
async def test_read_avistamento_html(async_client: AsyncClient, mock_admin_db):
    registro_id = "123"
    mock_doc = MagicMock()
    mock_doc.exists = True
    mock_doc.to_dict.return_value = {"registro": registro_id, "nome_popular": "Tubarão"}
    mock_admin_db.collection.return_value.document.return_value.get.return_value = mock_doc

    response = await async_client.get(f"/avistamentos/{registro_id}")

    assert response.status_code == 200
    assert "text/html" in response.headers["content-type"]
    # The image URL is signed blindly, so a record without a photo must fall
    # back to the placeholder instead of a broken image: the <img> removes
    # itself on error and the placeholder is already in the page.
    assert 'onerror="this.parentElement.remove()"' in response.text
    assert "photo-card__placeholder" in response.text


@pytest.mark.asyncio
async def test_read_avistamento_not_found(async_client: AsyncClient, mock_admin_db):
    mock_doc = MagicMock()
    mock_doc.exists = False
    mock_admin_db.collection.return_value.document.return_value.get.return_value = mock_doc

    response = await async_client.get("/avistamentos/999")
    assert response.status_code == 404


@pytest.mark.asyncio
async def test_edit_avistamento_form(async_client: AsyncClient, mock_admin_db):
    mock_doc = MagicMock()
    mock_doc.exists = True
    mock_doc.to_dict.return_value = {"registro": "123", "nome_popular": "Tubarão"}
    mock_admin_db.collection.return_value.document.return_value.get.return_value = mock_doc

    response = await async_client.get("/avistamentos/123/edit")

    assert response.status_code == 200
    assert "text/html" in response.headers["content-type"]


@pytest.mark.asyncio
async def test_edit_avistamento_form_not_found(async_client: AsyncClient, mock_admin_db):
    mock_doc = MagicMock()
    mock_doc.exists = False
    mock_admin_db.collection.return_value.document.return_value.get.return_value = mock_doc

    response = await async_client.get("/avistamentos/999/edit")
    assert response.status_code == 404


@pytest.fixture
def mock_invalidate_cache():
    with patch("api.endpoints.avistamentos_admin.invalidate_cache") as mock:
        yield mock


@pytest.mark.asyncio
async def test_update_avistamento_form(
    async_client: AsyncClient, mock_admin_db, mock_invalidate_cache
):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = True
    mock_admin_db.collection.return_value.document.return_value = mock_doc_ref

    response = await async_client.post(
        "/avistamentos/123",
        data={
            "registro": "123",          # readonly field — must be dropped
            "nome_popular": "Tubarão-tigre",
            "observacao": "",           # blank free text — operator cleared it → ""
            "link_instagram": "",       # same, a type="url" input
            "sexo": "M",                # select with a value — written
            "modo_registro": "",        # blank select — must be dropped (protects
                                        # stored values not among the options, e.g. "app")
            "quantidade": "",           # blank number input — dropped like a select
            "local": "None",            # "None" sentinel — must be dropped
        },
        follow_redirects=False,
    )

    assert response.status_code == 303
    assert response.headers["location"] == "/avistamentos/123"
    mock_doc_ref.update.assert_called_once_with(
        {
            "nome_popular": "Tubarão-tigre",
            "observacao": "",
            "link_instagram": "",
            "sexo": "M",
        }
    )
    # A write can add or retire a filter value — the dropdown cache must go.
    mock_invalidate_cache.assert_called_once_with()


def test_update_avistamento_form_free_text_set_matches_template():
    """_FREE_TEXT_FIELDS is hand-copied from edit.html — fail loudly if the
    template gains or loses a free-text input without the set following."""
    import re
    from pathlib import Path

    from api.endpoints.avistamentos_admin import _FREE_TEXT_FIELDS

    html = (
        Path(__file__).resolve().parents[3] / "templates" / "avistamentos" / "edit.html"
    ).read_text(encoding="utf-8")

    free_text = set()
    for tag in re.findall(r"<input\b[^>]*>", html):
        if "readonly" in tag:
            continue
        if re.search(r'type="(text|url)"', tag):
            free_text.add(re.search(r'name="([^"]+)"', tag).group(1))
    for tag in re.findall(r"<textarea\b[^>]*>", html):
        free_text.add(re.search(r'name="([^"]+)"', tag).group(1))
    selects = {
        re.search(r'name="([^"]+)"', tag).group(1)
        for tag in re.findall(r"<select\b[^>]*>", html)
    }

    assert free_text == set(_FREE_TEXT_FIELDS)
    assert selects and not (selects & _FREE_TEXT_FIELDS)


@pytest.mark.asyncio
async def test_update_avistamento_form_only_blank_selects_writes_nothing(
    async_client: AsyncClient, mock_admin_db, mock_invalidate_cache
):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = True
    mock_admin_db.collection.return_value.document.return_value = mock_doc_ref

    response = await async_client.post(
        "/avistamentos/123",
        data={"registro": "123", "sexo": "", "modo_registro": "", "local": "None"},
        follow_redirects=False,
    )

    assert response.status_code == 303
    mock_doc_ref.update.assert_not_called()
    mock_invalidate_cache.assert_not_called()


@pytest.mark.asyncio
async def test_update_avistamento_form_not_found(async_client: AsyncClient, mock_admin_db):
    mock_doc_ref = MagicMock()
    mock_doc_ref.get.return_value.exists = False
    mock_admin_db.collection.return_value.document.return_value = mock_doc_ref

    response = await async_client.post(
        "/avistamentos/999", data={"nome_popular": "X"}, follow_redirects=False
    )
    assert response.status_code == 404
    mock_doc_ref.update.assert_not_called()


@pytest.mark.asyncio
async def test_delete_avistamento_form(
    async_client: AsyncClient, mock_admin_db, mock_invalidate_cache
):
    registro_id = "123"
    mock_doc = MagicMock()
    mock_doc.exists = True
    mock_admin_db.collection.return_value.document.return_value.get.return_value = mock_doc

    # 303 is a redirect — disable httpx auto-follow so we can assert on it directly.
    response = await async_client.post(
        f"/avistamentos/{registro_id}/delete", follow_redirects=False
    )

    assert response.status_code == 303
    assert response.headers["location"] == "/avistamentos"
    mock_admin_db.collection.return_value.document.return_value.delete.assert_called_once()
    mock_invalidate_cache.assert_called_once_with()


@pytest.mark.asyncio
async def test_delete_avistamento_form_not_found(async_client: AsyncClient, mock_admin_db):
    mock_doc = MagicMock()
    mock_doc.exists = False
    mock_admin_db.collection.return_value.document.return_value.get.return_value = mock_doc

    response = await async_client.post("/avistamentos/999/delete", follow_redirects=False)
    assert response.status_code == 404
    mock_admin_db.collection.return_value.document.return_value.delete.assert_not_called()
