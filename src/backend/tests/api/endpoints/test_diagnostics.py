"""POST /api/v1/diagnostics — field-diagnostics uploads from tester builds.

Most tests let the real `services.storage.upload_bytes` run against a tmp
directory (the conftest forces BACKEND_DEBUG=1, i.e. the on-disk substitute for
the bucket), so they also prove the nested `diagnostics/<install>/<session>/`
directories get created in debug mode.
"""

import logging

import pytest
from unittest.mock import patch
from httpx import AsyncClient

from api import app_check, multipart
from api.endpoints import diagnostics_api


URL = "/api/v1/diagnostics"
INSTALL = "inst_0123-abcdef"
SESSION = "sess_20261126-0001"
FIELDS = {"install_id": INSTALL, "session_id": SESSION, "name": "part-000.jsonl.gz"}
BLOB = f"diagnostics/{INSTALL}/{SESSION}/part-000.jsonl.gz"


@pytest.fixture
def local_bucket(tmp_path):
    """Point the debug-mode bucket substitute at a throwaway directory."""
    with patch("services.storage.LOCAL_STORAGE_DIR", tmp_path):
        yield tmp_path


@pytest.fixture
def mock_upload():
    with patch("api.endpoints.diagnostics_api.upload_bytes") as mock:
        yield mock


@pytest.fixture
def small_limit(monkeypatch):
    """Shrink the size limit so oversize paths don't need 25 MB bodies."""
    monkeypatch.setattr(diagnostics_api, "MAX_FILE_BYTES", 1000)
    monkeypatch.setattr(diagnostics_api, "_BODY_OVERHEAD_BYTES", 2000)


def _file(data: bytes = b"\x1f\x8b-fake-gzip-bytes", content_type="application/gzip"):
    return {"file": ("part-000.jsonl.gz", data, content_type)}


def _raw_multipart(fields: dict, file_bytes: bytes, file_headers: str = ""):
    """Hand-built multipart body, for shapes httpx's encoder won't produce."""
    boundary = "testboundary123"
    out = b""
    for key, value in fields.items():
        out += (
            f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'
        ).encode()
    out += (
        f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="f.bin"\r\n'
        f"{file_headers}\r\n"
    ).encode()
    out += file_bytes + f"\r\n--{boundary}--\r\n".encode()
    return out, {"Content-Type": f"multipart/form-data; boundary={boundary}"}


# --- happy path -------------------------------------------------------------


@pytest.mark.asyncio
async def test_upload_writes_blob(async_client: AsyncClient, local_bucket):
    payload = b"\x1f\x8b\x08\x00binary\x00\xff payload"

    response = await async_client.post(
        URL,
        data={**FIELDS, "tester": "Ana", "app_version": "1.4.0"},
        files=_file(payload),
    )

    assert response.status_code == 201
    assert response.json() == {"blob": BLOB, "bytes": len(payload)}
    # Nested directories are created under the debug-mode local bucket.
    assert (local_bucket / BLOB).read_bytes() == payload
    assert [p for p in local_bucket.rglob("*") if p.is_file()] == [local_bucket / BLOB]


@pytest.mark.asyncio
async def test_reupload_overwrites(async_client: AsyncClient, local_bucket):
    first = await async_client.post(URL, data=FIELDS, files=_file(b"first version, longer"))
    second = await async_client.post(URL, data=FIELDS, files=_file(b"second"))

    assert first.status_code == 201
    assert second.status_code == 201
    assert second.json() == {"blob": BLOB, "bytes": 6}
    assert (local_bucket / BLOB).read_bytes() == b"second"


@pytest.mark.asyncio
async def test_other_file_names_land_side_by_side(async_client: AsyncClient, local_bucket):
    for name in ("part-001.jsonl", "shot-0001.jpg", "exit-1.bin"):
        response = await async_client.post(
            URL, data={**FIELDS, "name": name}, files=_file(b"x")
        )
        assert response.status_code == 201, name
        assert response.json()["blob"] == f"diagnostics/{INSTALL}/{SESSION}/{name}"
    session_dir = local_bucket / "diagnostics" / INSTALL / SESSION
    assert sorted(p.name for p in session_dir.iterdir()) == [
        "exit-1.bin", "part-001.jsonl", "shot-0001.jpg",
    ]


@pytest.mark.asyncio
async def test_content_type_passed_through(async_client: AsyncClient, mock_upload):
    response = await async_client.post(
        URL, data={**FIELDS, "name": "shot-1.jpg"}, files=_file(b"jpeg", "image/jpeg")
    )

    assert response.status_code == 201
    mock_upload.assert_called_once_with(
        f"diagnostics/{INSTALL}/{SESSION}/shot-1.jpg", b"jpeg", "image/jpeg"
    )


@pytest.mark.asyncio
async def test_content_type_defaults_to_octet_stream(async_client: AsyncClient, mock_upload):
    body, headers = _raw_multipart(FIELDS, b"raw-bytes")  # file part has no Content-Type

    response = await async_client.post(URL, content=body, headers=headers)

    assert response.status_code == 201
    mock_upload.assert_called_once_with(BLOB, b"raw-bytes", "application/octet-stream")


@pytest.mark.asyncio
async def test_logs_one_info_line_without_contents(
    async_client: AsyncClient, mock_upload, caplog
):
    caplog.set_level(logging.INFO, logger="backend.diagnostics")
    secret = b"SECRET-FILE-CONTENTS"

    response = await async_client.post(
        URL,
        # Newlines must not be able to forge a second log line.
        data={**FIELDS, "tester": "  Ana\nMaria  ", "app_version": "1.4.0"},
        files=_file(secret),
    )

    assert response.status_code == 201
    records = [r for r in caplog.records if r.name == "backend.diagnostics"]
    assert len(records) == 1
    line = records[0].getMessage()
    assert records[0].levelno == logging.INFO
    for expected in (INSTALL, SESSION, "part-000.jsonl.gz", f"bytes={len(secret)}", "Ana Maria"):
        assert expected in line
    assert "\n" not in line
    assert secret.decode() not in line


@pytest.mark.asyncio
async def test_optional_fields_are_truncated_not_rejected(
    async_client: AsyncClient, mock_upload, caplog
):
    caplog.set_level(logging.INFO, logger="backend.diagnostics")

    response = await async_client.post(
        URL,
        data={**FIELDS, "tester": "  " + "t" * 200, "app_version": "v" * 200},
        files=_file(),
    )

    assert response.status_code == 201
    (record,) = [r for r in caplog.records if r.name == "backend.diagnostics"]
    line = record.getMessage()
    assert "t" * 80 in line and "t" * 81 not in line
    assert "v" * 40 in line and "v" * 41 not in line


# --- validation -------------------------------------------------------------


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "overrides, detail_fragment",
    [
        ({"install_id": None}, "install_id is required"),
        ({"install_id": ""}, "install_id is required"),
        ({"install_id": "short"}, "install_id must match"),
        ({"install_id": "a" * 65}, "install_id must match"),
        ({"install_id": "abcd/efgh1234"}, "install_id must match"),
        ({"install_id": "../../etc/passwd"}, "install_id must match"),
        ({"install_id": "abcdefgh\n"}, "install_id must match"),
        ({"session_id": None}, "session_id is required"),
        ({"session_id": "short"}, "session_id must match"),
        ({"session_id": "has space 123"}, "session_id must match"),
        ({"session_id": "abcd.efgh.1234"}, "session_id must match"),
        ({"name": None}, "name is required"),
        ({"name": "sub/part-000.jsonl.gz"}, "name must match"),
        ({"name": "sub\\part-000.jsonl.gz"}, "name must match"),
        ({"name": "/etc/passwd"}, "name must match"),
        ({"name": "part..jsonl"}, "name must match"),
        ({"name": ".."}, "name must match"),
        ({"name": ".hidden"}, "name must match"),
        ({"name": "-leading-dash"}, "name must match"),
        ({"name": "a" * 81}, "name must match"),
        ({"name": "part 000.jsonl"}, "name must match"),
    ],
)
async def test_invalid_fields_rejected(
    async_client: AsyncClient, mock_upload, overrides, detail_fragment
):
    data = {**FIELDS, **overrides}
    data = {k: v for k, v in data.items() if v is not None}

    response = await async_client.post(URL, data=data, files=_file())

    assert response.status_code == 400
    detail = response.json()["detail"]
    assert detail_fragment in detail
    # The offending value is never echoed back (the 2-char ".." case is
    # excluded only because the fixed message itself mentions '..').
    for value in overrides.values():
        if value and value != "..":
            assert value not in detail
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_name_at_max_length_accepted(async_client: AsyncClient, mock_upload):
    name = "a" * 80
    response = await async_client.post(URL, data={**FIELDS, "name": name}, files=_file())
    assert response.status_code == 201
    assert response.json()["blob"].endswith("/" + name)


@pytest.mark.asyncio
async def test_missing_file_rejected(async_client: AsyncClient, mock_upload):
    # `files` with a plain (None-filename) entry forces multipart without a file part.
    response = await async_client.post(
        URL, files={k: (None, v) for k, v in FIELDS.items()}
    )
    assert response.status_code == 400
    assert response.json()["detail"] == "file part is required"
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_file_sent_as_plain_field_rejected(async_client: AsyncClient, mock_upload):
    response = await async_client.post(
        URL, files={**{k: (None, v) for k, v in FIELDS.items()}, "file": (None, "text")}
    )
    assert response.status_code == 400
    assert response.json()["detail"] == "file part is required"
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_empty_file_rejected(async_client: AsyncClient, mock_upload):
    response = await async_client.post(URL, data=FIELDS, files=_file(b""))
    assert response.status_code == 400
    assert response.json()["detail"] == "file is empty"
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_two_file_parts_rejected(async_client: AsyncClient, mock_upload):
    response = await async_client.post(
        URL,
        data=FIELDS,
        files=[("file", ("a.bin", b"a")), ("file", ("b.bin", b"b"))],
    )
    assert response.status_code == 400
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_non_multipart_body_rejected(async_client: AsyncClient, mock_upload):
    response = await async_client.post(URL, json=FIELDS)
    assert response.status_code == 400
    assert response.json()["detail"] == "body must be multipart/form-data"

    response = await async_client.post(URL, data=FIELDS)  # urlencoded
    assert response.status_code == 400
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_malformed_multipart_rejected(async_client: AsyncClient, mock_upload):
    response = await async_client.post(
        URL, content=b"garbage", headers={"Content-Type": "multipart/form-data"}
    )
    assert response.status_code == 400  # no boundary
    mock_upload.assert_not_called()


# --- size limit -------------------------------------------------------------


@pytest.mark.asyncio
async def test_oversize_rejected_from_content_length(
    async_client: AsyncClient, mock_upload, small_limit
):
    # Body is past MAX_FILE_BYTES + overhead -> refused before parsing.
    with patch.object(multipart, "MultiPartParser") as parser:
        response = await async_client.post(URL, data=FIELDS, files=_file(b"x" * 5000))

    assert response.status_code == 413
    assert "limit" in response.json()["detail"]
    parser.assert_not_called()
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_oversize_file_within_body_slack_rejected(
    async_client: AsyncClient, mock_upload, small_limit
):
    # One byte over the file limit, but the whole body still fits the
    # Content-Length allowance -> caught by the exact per-file check.
    response = await async_client.post(URL, data=FIELDS, files=_file(b"x" * 1001))
    assert response.status_code == 413
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_file_exactly_at_limit_accepted(
    async_client: AsyncClient, mock_upload, small_limit
):
    response = await async_client.post(URL, data=FIELDS, files=_file(b"x" * 1000))
    assert response.status_code == 201
    assert response.json()["bytes"] == 1000


@pytest.mark.asyncio
async def test_oversize_chunked_body_is_cut_off_mid_stream(
    async_client: AsyncClient, mock_upload, small_limit
):
    """No Content-Length (chunked): the stream cap must stop the read early."""
    body, headers = _raw_multipart(FIELDS, b"x" * 50_000)
    sent = []

    async def chunks():
        for i in range(0, len(body), 500):
            sent.append(i)
            yield body[i:i + 500]

    response = await async_client.post(URL, content=chunks(), headers=headers)

    assert response.status_code == 413
    # 50 kB body in 500-byte chunks = 100+ chunks; the cap (3000 bytes here)
    # must have stopped pulling long before the end.
    assert 0 < len(sent) < 20
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_real_limit_is_25_mb(async_client: AsyncClient, mock_upload):
    assert diagnostics_api.MAX_FILE_BYTES == 25 * 1024 * 1024

    at_limit = await async_client.post(
        URL, data=FIELDS, files=_file(b"\0" * diagnostics_api.MAX_FILE_BYTES)
    )
    assert at_limit.status_code == 201
    assert at_limit.json()["bytes"] == 25 * 1024 * 1024

    mock_upload.reset_mock()
    over = await async_client.post(
        URL, data=FIELDS, files=_file(b"\0" * (diagnostics_api.MAX_FILE_BYTES + 1))
    )
    assert over.status_code == 413
    mock_upload.assert_not_called()


# --- App Check gate (same shape as test_app_check.py) -----------------------


@pytest.fixture
def prod_mode_verifier():
    """Debug bypass off; the token verifier itself is a mock (its own logic
    is covered by test_app_check.py)."""
    with patch("config.DEBUG_MODE", False), patch.object(
        app_check, "verify_token"
    ) as verify:
        yield verify


@pytest.mark.asyncio
async def test_diagnostics_rejects_missing_app_check_header(
    async_client: AsyncClient, prod_mode_verifier, mock_upload
):
    # The gate must fire before the body is even parsed.
    with patch.object(multipart, "MultiPartParser") as parser:
        response = await async_client.post(URL, data=FIELDS, files=_file())

    assert response.status_code == 401
    assert "X-Firebase-AppCheck" in response.json()["detail"]
    prod_mode_verifier.assert_not_called()
    parser.assert_not_called()
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_diagnostics_rejects_invalid_app_check_token(
    async_client: AsyncClient, prod_mode_verifier, mock_upload
):
    prod_mode_verifier.side_effect = app_check.TokenRejected("bad sig")
    with patch.object(multipart, "MultiPartParser") as parser:
        response = await async_client.post(
            URL,
            data=FIELDS,
            files=_file(),
            headers={"X-Firebase-AppCheck": "not-a-real-token"},
        )
    assert response.status_code == 401
    assert response.json()["detail"] == "Invalid App Check token"
    parser.assert_not_called()
    mock_upload.assert_not_called()


@pytest.mark.asyncio
async def test_diagnostics_accepts_valid_app_check_token(
    async_client: AsyncClient, prod_mode_verifier, mock_upload
):
    prod_mode_verifier.return_value = {"app_id": "fake"}
    response = await async_client.post(
        URL,
        data=FIELDS,
        files=_file(b"ok"),
        headers={"X-Firebase-AppCheck": "valid-token"},
    )
    assert response.status_code == 201
    mock_upload.assert_called_once_with(BLOB, b"ok", "application/gzip")
