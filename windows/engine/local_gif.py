"""Convert a user-selected local video into a verified GIF through FFmpeg.

The input is copied into per-job temporary storage first (so the user's file
is never modified), progress/cancellation are propagated, output uses an
atomic partial file, and incomplete outputs or temporary inputs are removed on
failure or cancellation.
"""
from __future__ import annotations

import asyncio
import contextlib
import os
from pathlib import Path
import shutil
import threading
import time
import uuid
from typing import Awaitable, Callable, Optional

from core.config import CONFIG_FILE, config
from engine.ffmpeg_helper import FFmpegHelper, cancel_context
from engine.gif_media import verify_gif

MAX_SOURCE_BYTES = 8 * 1024 * 1024 * 1024
_CONVERT_GATE = threading.BoundedSemaphore(2)
_ACTIVE_CANCELS = set()
_ACTIVE_LOCK = threading.Lock()


def cancel_all_local_gif() -> int:
    """Cancel active local GIF conversions during graceful shutdown."""
    with _ACTIVE_LOCK:
        events = list(_ACTIVE_CANCELS)
    for event in events:
        try:
            event.set()
        except Exception:
            pass
    return len(events)


class LocalGifError(RuntimeError):
    def __init__(self, code: str, message: str):
        self.code = code
        super().__init__(f"[{code}] {message}")


def _unique_destination(output_dir: Path, stem: str) -> Path:
    safe = "".join("_" if char in '\\/:*?"<>|' else char for char in stem).strip(". ") or "video"
    safe = safe[:80]
    candidate = output_dir / f"{safe}.gif"
    counter = 1
    while candidate.exists():
        candidate = output_dir / f"{safe} ({counter}).gif"
        counter += 1
    return candidate


def _copy_source(source: Path, destination: Path, cancel_flag, progress=None) -> int:
    total = source.stat().st_size
    copied = 0
    with source.open("rb") as reader, destination.open("wb") as writer:
        while True:
            if cancel_flag.is_set():
                raise LocalGifError("CANCELLED", "已取消本地视频转换")
            chunk = reader.read(262144)
            if not chunk:
                break
            writer.write(chunk)
            copied += len(chunk)
            if progress is not None and total > 0:
                progress(5.0 + 20.0 * min(1.0, copied / total), "正在读取本地视频")
    if copied <= 0:
        raise LocalGifError("NO_MEDIA", "所选视频文件为空")
    return copied


async def convert_local_video_to_gif(source_path: str, *, output_dir: str = "",
                                     max_duration: int = 15,
                                     cancel_event: Optional[asyncio.Event] = None,
                                     progress: Optional[Callable[[float, str], Any]] = None) -> dict:
    if cancel_event is None:
        cancel_event = asyncio.Event()
    source = Path(str(source_path or "").strip()).expanduser()
    if not source.is_absolute():
        raise LocalGifError("NO_MEDIA", "请提供本地视频文件的完整路径")
    try:
        source = source.resolve(strict=True)
    except (OSError, RuntimeError):
        raise LocalGifError("NO_MEDIA", "无法读取所选视频，请重新选择文件") from None
    if not source.is_file():
        raise LocalGifError("NO_MEDIA", "所选路径不是视频文件")
    size = source.stat().st_size
    if size <= 0:
        raise LocalGifError("NO_MEDIA", "所选视频文件为空")
    if size > MAX_SOURCE_BYTES:
        raise LocalGifError("EXPORT_FAILED", "本地视频超过 8GB 转换上限")
    limit = max(1, min(120, int(max_duration or 15)))
    if output_dir:
        target_dir = Path(output_dir).expanduser()
        try:
            target_dir.mkdir(parents=True, exist_ok=True)
            target_dir = target_dir.resolve()
        except OSError as error:
            raise LocalGifError("EXPORT_FAILED", "无法创建 GIF 输出目录") from error
    else:
        target_dir = Path(config.resolve_download_dir("GIF"))
    workspace = CONFIG_FILE.parent / "local_gif" / uuid.uuid4().hex
    input_copy = workspace / "local-source.video"
    output = _unique_destination(target_dir, source.stem)
    partial = target_dir / f".{output.stem}.{uuid.uuid4().hex}.part.gif"
    cancel_flag = threading.Event()
    watcher = None

    async def notify(value: float, text: str) -> None:
        if progress is None:
            return
        try:
            result = progress(value, text)
            if hasattr(result, "__await__"):
                await result
        except Exception:
            pass

    async def mirror_cancel():
        await cancel_event.wait()
        cancel_flag.set()

    gate_acquired = False
    with _ACTIVE_LOCK:
        _ACTIVE_CANCELS.add(cancel_event)
    try:
        while not cancel_event.is_set():
            if await asyncio.to_thread(_CONVERT_GATE.acquire, True, 0.2):
                gate_acquired = True
                break
        if not gate_acquired:
            raise LocalGifError("CANCELLED", "已取消本地视频转换")
        await notify(1.0, "正在读取本地视频")
        if cancel_event.is_set():
            raise LocalGifError("CANCELLED", "已取消本地视频转换")
        workspace.mkdir(parents=True, exist_ok=True)
        await asyncio.to_thread(_copy_source, source, input_copy, cancel_flag, None)
        if cancel_event.is_set() or cancel_flag.is_set():
            raise LocalGifError("CANCELLED", "已取消本地视频转换")
        await notify(28.0, "正在转换 GIF")
        watcher = asyncio.create_task(mirror_cancel())
        token = cancel_context.set(cancel_flag)
        try:
            ok = await FFmpegHelper.convert_to_gif(str(input_copy), str(partial), max_duration=limit)
        finally:
            cancel_context.reset(token)
            watcher.cancel()
            try:
                await watcher
            except (asyncio.CancelledError, Exception):
                pass
        if cancel_event.is_set():
            raise LocalGifError("CANCELLED", "已取消本地视频转换")
        if not ok or not partial.is_file():
            raise LocalGifError("POSTPROCESS_FAILED", "FFmpeg 转换 GIF 失败")
        await asyncio.to_thread(verify_gif, partial)
        if cancel_event.is_set():
            raise LocalGifError("CANCELLED", "已取消本地视频转换")
        target_dir.mkdir(parents=True, exist_ok=True)
        os.replace(partial, output)
        await notify(100.0, "GIF 转换完成")
        return {"status": "success", "path": str(output), "bytes": output.stat().st_size,
                "maxDuration": limit, "source": str(source)}
    except LocalGifError as error:
        if error.code == "CANCELLED":
            partial.unlink(missing_ok=True)
        raise
    except RuntimeError as error:
        partial.unlink(missing_ok=True)
        text = str(error)
        if "CANCELLED" in text or cancel_event.is_set():
            raise LocalGifError("CANCELLED", "已取消本地视频转换") from error
        raise LocalGifError("POSTPROCESS_FAILED", text[:300]) from error
    except Exception as error:
        partial.unlink(missing_ok=True)
        raise LocalGifError("POSTPROCESS_FAILED", f"本地视频转换失败：{type(error).__name__}") from error
    finally:
        with _ACTIVE_LOCK:
            _ACTIVE_CANCELS.discard(cancel_event)
        if gate_acquired:
            try:
                _CONVERT_GATE.release()
            except ValueError:
                pass
        partial.unlink(missing_ok=True)
        try:
            shutil.rmtree(workspace, ignore_errors=True)
        except Exception:
            pass
