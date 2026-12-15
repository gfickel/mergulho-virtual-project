import io
from typing import Optional, Tuple

from PIL import Image, UnidentifiedImageError

# Optional HEIC/HEIF support — iOS gallery often returns HEIC. If the wheel
# isn't installed, HEIC inputs surface as UnidentifiedImageError to the caller.
try:
    import pillow_heif  # type: ignore
    pillow_heif.register_heif_opener()
except ImportError:
    pass


class ImageDecodeError(Exception):
    """Raised when the input bytes can't be decoded by Pillow."""


def _thumbnail_size(size: Tuple[int, int], max_dim: int) -> Tuple[int, int]:
    """The size ``Image.thumbnail((max_dim, max_dim))`` will produce for ``size``
    (aspect ratio kept, never upscaled, each side at least 1 px)."""
    width, height = size
    longest = max(width, height)
    if longest <= max_dim:
        return width, height
    scale = max_dim / longest
    return max(1, round(width * scale)), max(1, round(height * scale))


def resize_image_preserving_exif(
    data: bytes,
    max_dim: int = 1600,
    quality: int = 85,
) -> bytes:
    """
    Decode an image, downscale so the longest side is at most ``max_dim`` pixels,
    and re-encode as JPEG with the original EXIF + ICC profile carried through.

    The EXIF block is passed back to ``Image.save`` as raw bytes — Pillow doesn't
    re-interpret it, so GPS, DateTimeOriginal, camera model, and the orientation
    tag survive unchanged. The orientation tag's pixel dimensions become slightly
    stale after resize, but no viewer reads those — they read the actual JPEG
    SOF marker. Same story for the embedded thumbnail.

    Only downscales: if the image is already within ``max_dim`` it's still
    re-encoded (so the output is consistent JPEG).

    If the EXIF block is too large for a JPEG (> 64 KB) it is dropped and the
    image is still returned.

    :raises ImageDecodeError: Pillow couldn't open the bytes (HEIC without
        pillow-heif, corrupt file, unsupported format, decompression bomb).
    """
    try:
        img = Image.open(io.BytesIO(data))
        # Must come before load(): JPEGs then decode straight at a reduced
        # 1/2, 1/4 or 1/8 scale (libjpeg's DCT scaling) instead of at full
        # resolution. A 50 MP phone photo otherwise costs ~150 MB of RGB
        # pixels (~265 MB peak with the resample) — on the 1 GB e2-micro a
        # couple of concurrent uploads could get the process OOM-killed.
        # Pillow picks the largest reduction that still leaves the image at
        # least as big as the requested size, so thumbnail() below still
        # resamples down from >= the target. No-op for non-JPEG formats.
        # Mode None: keep the file's own mode (L / RGB / CMYK all stay valid).
        img.draft(None, _thumbnail_size(img.size, max_dim))
        img.load()
    except (
        UnidentifiedImageError,
        OSError,
        # Pixel count over Pillow's safety limit. Subclasses Exception, not
        # OSError, so it has to be listed explicitly.
        Image.DecompressionBombError,
        # Malformed files surface from the format plugins as these two.
        ValueError,
        SyntaxError,
    ) as e:
        raise ImageDecodeError(str(e)) from e

    exif: Optional[bytes] = img.info.get("exif")
    icc: Optional[bytes] = img.info.get("icc_profile")

    # JPEG can't store alpha or palette modes; flatten to RGB.
    if img.mode not in ("RGB", "L"):
        img = img.convert("RGB")

    img.thumbnail((max_dim, max_dim), Image.Resampling.LANCZOS)

    out = io.BytesIO()
    save_kwargs = {"format": "JPEG", "quality": quality, "optimize": True}
    if exif:
        save_kwargs["exif"] = exif
    if icc:
        save_kwargs["icc_profile"] = icc
    try:
        img.save(out, **save_kwargs)
    except ValueError:
        if "exif" not in save_kwargs:
            raise
        # JPEG holds EXIF in one APP1 segment (max 64 KB); Pillow raises
        # ValueError("EXIF data is too long") for a bigger block (possible from
        # HEIC/PNG/WebP sources). Retry once without it rather than failing the
        # upload — the untouched original, EXIF intact, is stored separately.
        del save_kwargs["exif"]
        out = io.BytesIO()
        img.save(out, **save_kwargs)
    return out.getvalue()
