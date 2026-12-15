"""Real-bytes tests for the image pipeline — no mocks.

EXIF preservation is the whole point of the photo path (the backend extracts
GPS/timestamp/camera from it), so these tests build actual JPEGs with Pillow
and assert the metadata survives the resize round-trip.
"""

import io

import pytest
from PIL import Image

from services.image_processing import ImageDecodeError, resize_image_preserving_exif


def make_jpeg(width: int, height: int, exif: Image.Exif = None, icc: bytes = None) -> bytes:
    img = Image.new("RGB", (width, height), color=(20, 80, 160))
    buf = io.BytesIO()
    kwargs = {"format": "JPEG"}
    if exif is not None:
        kwargs["exif"] = exif
    if icc is not None:
        kwargs["icc_profile"] = icc
    img.save(buf, **kwargs)
    return buf.getvalue()


def test_downscales_longest_side_to_max_dim():
    out = resize_image_preserving_exif(make_jpeg(3200, 1600), max_dim=1600)
    img = Image.open(io.BytesIO(out))
    assert img.format == "JPEG"
    assert img.size == (1600, 800)


def test_does_not_upscale_small_images():
    out = resize_image_preserving_exif(make_jpeg(800, 400), max_dim=1600)
    img = Image.open(io.BytesIO(out))
    assert img.size == (800, 400)


def test_preserves_exif_through_resize():
    exif = Image.Exif()
    exif[271] = "TestCam"                  # Make
    exif[272] = "Model X"                  # Model
    exif[306] = "2026:06:01 12:00:00"      # DateTime
    exif[274] = 6                          # Orientation (rotate 90 CW)

    out = resize_image_preserving_exif(make_jpeg(3200, 1600, exif=exif), max_dim=1600)

    out_exif = Image.open(io.BytesIO(out)).getexif()
    assert out_exif[271] == "TestCam"
    assert out_exif[272] == "Model X"
    assert out_exif[306] == "2026:06:01 12:00:00"
    # Orientation must carry through untouched — the pipeline never rotates
    # pixels, viewers apply the tag themselves.
    assert out_exif[274] == 6


def test_preserves_icc_profile_through_resize():
    icc = b"fake-icc-profile-bytes-for-roundtrip-test"
    out = resize_image_preserving_exif(make_jpeg(100, 100, icc=icc), max_dim=1600)
    assert Image.open(io.BytesIO(out)).info.get("icc_profile") == icc


def test_converts_rgba_png_to_rgb_jpeg():
    img = Image.new("RGBA", (200, 100), color=(255, 0, 0, 128))
    buf = io.BytesIO()
    img.save(buf, format="PNG")

    out = resize_image_preserving_exif(buf.getvalue(), max_dim=1600)
    out_img = Image.open(io.BytesIO(out))
    assert out_img.format == "JPEG"
    assert out_img.mode == "RGB"


def test_grayscale_passes_through_as_jpeg():
    img = Image.new("L", (200, 100), color=128)
    buf = io.BytesIO()
    img.save(buf, format="JPEG")

    out = resize_image_preserving_exif(buf.getvalue(), max_dim=1600)
    assert Image.open(io.BytesIO(out)).format == "JPEG"


def test_corrupt_bytes_raise_decode_error():
    with pytest.raises(ImageDecodeError):
        resize_image_preserving_exif(b"definitely not an image")


def test_empty_bytes_raise_decode_error():
    with pytest.raises(ImageDecodeError):
        resize_image_preserving_exif(b"")


def test_truncated_jpeg_raises_decode_error():
    # A real JPEG header with the body chopped off — Pillow opens it but
    # fails on load(); the pipeline must still surface ImageDecodeError.
    data = make_jpeg(400, 400)[:60]
    with pytest.raises(ImageDecodeError):
        resize_image_preserving_exif(data)


def test_decompression_bomb_raises_decode_error(monkeypatch):
    # DecompressionBombError subclasses Exception (not OSError), so it used to
    # escape as a 500. Lower Pillow's limit instead of building a huge image:
    # 400x400 is over twice the limit, which is what turns the warning into
    # the error.
    monkeypatch.setattr(Image, "MAX_IMAGE_PIXELS", 100)
    with pytest.raises(ImageDecodeError):
        resize_image_preserving_exif(make_jpeg(400, 400))


@pytest.mark.parametrize("exc", [ValueError("bad chunk"), SyntaxError("broken file")])
def test_malformed_file_errors_from_plugins_raise_decode_error(monkeypatch, exc):
    # Format plugins report some malformed files as ValueError / SyntaxError
    # rather than OSError; both must still surface as ImageDecodeError.
    def boom(*args, **kwargs):
        raise exc

    monkeypatch.setattr(Image, "open", boom)
    with pytest.raises(ImageDecodeError):
        resize_image_preserving_exif(b"irrelevant")


def test_oversized_exif_is_dropped_instead_of_failing():
    # JPEG can't hold more than 64 KB of EXIF, but PNG/WebP/HEIC sources can
    # carry more. Real bytes: a PNG whose EXIF block is ~70 KB.
    exif = Image.Exif()
    exif[271] = "TestCam"
    exif[270] = "x" * 70_000               # ImageDescription
    buf = io.BytesIO()
    Image.new("RGB", (200, 100), color=(20, 80, 160)).save(buf, format="PNG", exif=exif)
    source = Image.open(io.BytesIO(buf.getvalue()))
    assert len(source.info["exif"]) > 65_535  # precondition: really too long

    out = resize_image_preserving_exif(buf.getvalue(), max_dim=1600)

    out_img = Image.open(io.BytesIO(out))
    assert out_img.format == "JPEG"
    assert out_img.size == (200, 100)
    assert "exif" not in out_img.info


def test_save_error_unrelated_to_exif_still_propagates(monkeypatch):
    # The retry is one attempt without EXIF, not a blanket swallow: if the
    # second save fails too, the error must come out.
    calls = []

    def always_fails(self, fp, **kwargs):
        calls.append("exif" in kwargs)
        raise ValueError("something else entirely")

    exif = Image.Exif()
    exif[271] = "TestCam"
    data = make_jpeg(100, 100, exif=exif)
    monkeypatch.setattr(Image.Image, "save", always_fails)

    with pytest.raises(ValueError):
        resize_image_preserving_exif(data)
    assert calls == [True, False]  # with EXIF, then exactly one retry without


# --- Reduced-scale JPEG decoding (draft mode) --------------------------------
# A full-resolution decode of a 50 MP phone photo costs ~150 MB of pixels on a
# 1 GB VM. The resize must ask libjpeg for a DCT-scaled decode instead.


def _decoded_size_seen_by_thumbnail(data: bytes, max_dim: int):
    """Run the resize and return the pixel size the image had when thumbnail()
    got it — i.e. the size it was actually decoded at."""
    from unittest.mock import patch

    seen = {}
    original = Image.Image.thumbnail

    def spy(self, *args, **kwargs):
        seen["size"] = self.size
        return original(self, *args, **kwargs)

    with patch.object(Image.Image, "thumbnail", spy):
        out = resize_image_preserving_exif(data, max_dim=max_dim)
    return seen["size"], out


def test_large_jpeg_is_decoded_at_reduced_scale():
    decoded, out = _decoded_size_seen_by_thumbnail(make_jpeg(6400, 4800), max_dim=1600)
    # 1/4 scale is the biggest reduction that keeps it >= the 1600x1200 target.
    assert decoded == (1600, 1200)
    assert Image.open(io.BytesIO(out)).size == (1600, 1200)


def test_reduced_decode_never_drops_below_target():
    # 5000x3000 -> target 1600x960: 1/4 would give 1250x750 (too small), so the
    # decoder must stop at 1/2 and leave the final step to the resampler.
    decoded, out = _decoded_size_seen_by_thumbnail(make_jpeg(5000, 3000), max_dim=1600)
    assert decoded == (2500, 1500)
    assert Image.open(io.BytesIO(out)).size == (1600, 960)


def test_large_jpeg_keeps_exif_through_reduced_decode():
    exif = Image.Exif()
    exif[0x0110] = "Pixel 9 Pro"   # Model
    exif[0x0132] = "2026:05:10 07:30:00"  # DateTime
    out = resize_image_preserving_exif(make_jpeg(6400, 4800, exif=exif), max_dim=1600)
    got = Image.open(io.BytesIO(out)).getexif()
    assert got[0x0110] == "Pixel 9 Pro"
    assert got[0x0132] == "2026:05:10 07:30:00"


@pytest.mark.parametrize("mode", ["L", "CMYK"])
def test_non_rgb_jpegs_still_resize(mode):
    buf = io.BytesIO()
    Image.new(mode, (4000, 2000)).save(buf, format="JPEG")
    out = resize_image_preserving_exif(buf.getvalue(), max_dim=1600)
    img = Image.open(io.BytesIO(out))
    assert img.size == (1600, 800)
    assert img.mode in ("L", "RGB")
