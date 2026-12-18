"""Integrity verification for downloaded image files."""
from __future__ import annotations

from pathlib import Path

from engine.gif_media import inspect_gif, verify_gif


def verify_image_file(path: str | Path, *, max_pixels: int = 250_000_000) -> dict:
    """Validate magic bytes and fully decode the image with Pillow when present.

    Returns basic format/dimension metadata. Raises RuntimeError with the shared
    POSTPROCESS_FAILED code so the task error classifier stays consistent.
    """
    target = Path(path)
    if not target.is_file() or target.stat().st_size <= 0:
        raise RuntimeError("[POSTPROCESS_FAILED] 图片成品为空")
    gif = inspect_gif(target)
    if gif is not None:
        verify_gif(target)
        return {"format": "GIF", "width": gif.get("width", 0), "height": gif.get("height", 0), "frames": gif.get("frames", 0)}
    try:
        from PIL import Image
        with Image.open(target) as image:
            fmt = image.format or ""
            width, height = image.size
            if width <= 0 or height <= 0:
                raise ValueError("empty dimensions")
            if width * height > max_pixels:
                raise ValueError("image dimensions exceed limit")
        with Image.open(target) as image:
            image.verify()
        with Image.open(target) as image:
            image.load()
        return {"format": fmt, "width": width, "height": height}
    except ImportError:
        raise RuntimeError("[POSTPROCESS_FAILED] 缺少图片完整性校验组件")
    except Exception as error:
        raise RuntimeError(f"[POSTPROCESS_FAILED] 图片内容无效或不完整：{type(error).__name__}") from error
