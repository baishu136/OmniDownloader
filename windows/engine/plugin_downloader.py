"""Windows 端插件解析媒体真实下载执行器（消费 SourceRefStore，支持失效自动刷新、FFmpeg 混流/转码、产物校验与取消清理）。"""

from __future__ import annotations

import asyncio
import os
import shutil
from pathlib import Path
from typing import Any, Callable, Optional
from urllib.parse import urljoin

import requests

from core.config import config
from core.models import DownloadTask, DownloadType, TaskStatus
from engine.ffmpeg_helper import (
    FFmpegHelper,
    is_current_attempt_active,
    task_partial_suffix,
)
from engine.media_errors import sanitize
from engine.ytdlp_engine import YtDlpEngine, clean_media_title

_REDIRECT_STATUSES = frozenset({301, 302, 303, 307, 308})
_MAX_REDIRECTS = 5
_DEFAULT_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)


def _refresh_plugin_source(
    task: DownloadTask,
    core_svc,
    *,
    allow_private: bool = False,
    cancel_token=None,
):
    """当 sourceRef 缺失或过期时，按刷新配方或任务原链接重新调用插件获取最新直链。"""
    from engine.plugin_adapter import plugin_video_to_metadata, scoped_cookie_header

    recipe = core_svc.source_refs.peek_refresh_recipe(task.source_ref) if task.source_ref else None
    original_url = str((recipe or {}).get("originalUrl") or task.url or "").strip()
    platform = str((recipe or {}).get("platform") or "").strip() or core_svc.registry.detect_platform(original_url)
    wanted_fmt = str((recipe or {}).get("formatId") or task.selected_video_format_id or "").strip()

    plugin_res, plugin_id, _ = core_svc.run_plugins_for(
        url=original_url,
        platform=platform,
        capability="extractVideo",
        proxy=config.proxy_url,
        cookie_header_fn=scoped_cookie_header,
        allow_private=allow_private,
        cancel_token=cancel_token,
    )
    if not (isinstance(plugin_res, dict) and plugin_id):
        plugin_res, plugin_id, _ = core_svc.extract_audio(
            url=original_url,
            platform=platform,
            proxy=config.proxy_url,
            cookie_header_fn=scoped_cookie_header,
            allow_private=allow_private,
            cancel_token=cancel_token,
        )
    if cancel_token is not None and cancel_token.is_cancelled:
        raise RuntimeError("[CANCELLED] 用户取消")
    if not isinstance(plugin_res, dict) or not plugin_id:
        raise RuntimeError("[SOURCE_EXPIRED] 插件媒体来源已失效且未能重新解析")

    rec = core_svc.plugins.get_plugin_record(plugin_id) or {}
    meta = plugin_video_to_metadata(
        plugin_res,
        original_url,
        platform,
        source_store=core_svc.source_refs,
        plugin_version=str(rec.get("version") or ""),
    )
    all_formats = list(meta.available_video_formats) + list(meta.available_audio_formats)
    chosen = next((f for f in all_formats if wanted_fmt and f.format_id == wanted_fmt), None)
    if chosen is None and all_formats:
        chosen = all_formats[0]
    if chosen is None or not chosen.source_ref:
        raise RuntimeError("[SOURCE_EXPIRED] 重新解析未返回可用媒体来源")
    task.source_ref = chosen.source_ref
    resolved = core_svc.source_refs.resolve(chosen.source_ref)
    if resolved is None:
        raise RuntimeError("[SOURCE_EXPIRED] 刷新后的媒体来源不可用")
    return resolved


async def _refresh_plugin_source_cancellable(
    task: DownloadTask,
    core_svc,
    cancel_ev: asyncio.Event,
    *,
    allow_private: bool = False,
):
    """在后台线程刷新媒体来源的同时，将 asyncio.Event 取消信号实时桥接到 CancelToken。"""
    from omni_shared_core.security import CancelToken

    tok = CancelToken()
    if cancel_ev.is_set() or not is_current_attempt_active():
        tok.cancel("用户取消")
        raise asyncio.CancelledError()

    async def _watch_cancel():
        while not tok.is_cancelled:
            if cancel_ev.is_set() or not is_current_attempt_active():
                tok.cancel("用户取消")
                return
            await asyncio.sleep(0.05)

    watcher = asyncio.create_task(_watch_cancel())
    try:
        res = await asyncio.to_thread(
            _refresh_plugin_source,
            task,
            core_svc,
            allow_private=allow_private,
            cancel_token=tok,
        )
        if cancel_ev.is_set() or tok.is_cancelled or not is_current_attempt_active():
            raise asyncio.CancelledError()
        return res
    finally:
        watcher.cancel()
        try:
            await watcher
        except asyncio.CancelledError:
            pass


def _stream_download_file(
    *,
    url: str,
    headers: dict[str, str],
    dest_path: Path,
    cancel_ev: asyncio.Event,
    on_progress: Callable[[float, str, str, TaskStatus], None],
    progress_start: float = 0.0,
    progress_span: float = 85.0,
    allow_private: bool = False,
) -> Path:
    """带逐跳 SSRF 校验、取消即时中断与进度汇报的流式文件下载。"""
    from omni_shared_core.http_broker import assert_public_http_url

    current_url = str(url or "").strip()
    sess = requests.Session()
    sess.trust_env = False
    if config.proxy_url:
        sess.proxies = {"http": config.proxy_url, "https": config.proxy_url}

    clean_headers = {"User-Agent": _DEFAULT_UA}
    for k, v in (headers or {}).items():
        if str(k).strip().lower() not in ("host",):
            clean_headers[str(k)] = str(v)

    partial = dest_path.with_name(dest_path.name + ".downloading")
    try:
        for hop in range(_MAX_REDIRECTS + 1):
            if cancel_ev.is_set() or not is_current_attempt_active():
                raise RuntimeError("[CANCELLED] 用户取消")
            current_url = assert_public_http_url(current_url, allow_private=allow_private)
            req_headers = dict(clean_headers)
            if hop > 0:
                # 重定向跳不转发敏感认证头
                for hk in list(req_headers.keys()):
                    if hk.lower() in ("cookie", "authorization", "proxy-authorization"):
                        req_headers.pop(hk, None)

            with sess.get(
                current_url,
                headers=req_headers,
                stream=True,
                timeout=(15, 60),
                allow_redirects=False,
            ) as res:
                if res.status_code in _REDIRECT_STATUSES and res.headers.get("Location"):
                    if hop >= _MAX_REDIRECTS:
                        raise RuntimeError("[NETWORK_ERROR] 媒体直链重定向次数超过上限")
                    current_url = urljoin(current_url, res.headers["Location"])
                    continue
                if res.status_code in (401, 403, 410):
                    raise RuntimeError(f"[SOURCE_EXPIRED] 媒体直链已失效 HTTP {res.status_code}")
                if res.status_code >= 400:
                    raise RuntimeError(f"[NETWORK_ERROR] 媒体直链下载失败 HTTP {res.status_code}")

                total_bytes = int(res.headers.get("Content-Length") or 0)
                downloaded = 0
                dest_path.parent.mkdir(parents=True, exist_ok=True)
                with partial.open("wb") as out:
                    for chunk in res.iter_content(chunk_size=131072):
                        if cancel_ev.is_set() or not is_current_attempt_active():
                            raise RuntimeError("[CANCELLED] 用户取消")
                        if not chunk:
                            continue
                        out.write(chunk)
                        downloaded += len(chunk)
                        if total_bytes > 0:
                            pct = progress_start + min(1.0, downloaded / total_bytes) * progress_span
                        else:
                            pct = min(progress_start + progress_span * 0.9, progress_start + 15.0)
                        on_progress(pct, "", "正在下载插件媒体", TaskStatus.DOWNLOADING)

                if downloaded <= 0:
                    raise RuntimeError("[NO_MEDIA] 下载到的媒体文件为空")
                partial.replace(dest_path)
                return dest_path
        raise RuntimeError("[NETWORK_ERROR] 媒体直链重定向次数超过上限")
    except Exception:
        partial.unlink(missing_ok=True)
        raise
    finally:
        sess.close()


class PluginDownloader:
    """消费 SourceRefStore 执行插件解析媒体的真实下载、封装、校验与原子导出。"""

    @staticmethod
    async def download(
        task: DownloadTask,
        on_progress: Callable[[float, str, str, TaskStatus], None],
        cancel_ev: asyncio.Event,
        *,
        allow_private: bool = False,
    ) -> str:
        from core.core_service import get_core_service

        core_svc = get_core_service()
        workspace = YtDlpEngine.workspace(task)
        workspace.mkdir(parents=True, exist_ok=True)

        # 锁定运行中任务的插件版本快照（阶段 5 扩展热更新/卸载时保护运行中任务）
        provider_id = str(task.provider_id or "")
        snapshot_owner = f"task:{task.id}"
        if provider_id.startswith("plugin:"):
            pid = provider_id.split(":", 1)[1]
            rec = core_svc.plugins.get_plugin_record(pid)
            if rec:
                snap = core_svc.supervisor.capture_plugin_snapshot(rec)
                task.plugin_version_snapshot = snap
                core_svc.supervisor.pin_snapshot(snapshot_owner, snap)

        try:
            source_rec = core_svc.source_refs.resolve(task.source_ref) if task.source_ref else None
            if source_rec is None:
                on_progress(2.0, "", "媒体来源已过期，正在通过插件刷新", TaskStatus.DOWNLOADING)
                source_rec = await _refresh_plugin_source_cancellable(
                    task, core_svc, cancel_ev, allow_private=allow_private
                )

            ext = (source_rec.container or "mp4").lstrip(".").lower() or "mp4"
            raw_video = workspace / f"plugin_input.{ext}"
            raw_audio = workspace / "plugin_audio.m4a"

            # 首次下载；若直链 401/403/410 过期则自动通过插件刷新重试一次
            try:
                await asyncio.to_thread(
                    _stream_download_file,
                    url=source_rec.media_url,
                    headers=source_rec.headers,
                    dest_path=raw_video,
                    cancel_ev=cancel_ev,
                    on_progress=on_progress,
                    progress_start=5.0,
                    progress_span=70.0 if source_rec.audio_url else 80.0,
                    allow_private=allow_private,
                )
            except Exception as err:
                if "[SOURCE_EXPIRED]" not in str(err) or cancel_ev.is_set():
                    raise
                on_progress(5.0, "", "媒体直链失效，正在重新解析", TaskStatus.DOWNLOADING)
                source_rec = await _refresh_plugin_source_cancellable(
                    task, core_svc, cancel_ev, allow_private=allow_private
                )
                await asyncio.to_thread(
                    _stream_download_file,
                    url=source_rec.media_url,
                    headers=source_rec.headers,
                    dest_path=raw_video,
                    cancel_ev=cancel_ev,
                    on_progress=on_progress,
                    progress_start=5.0,
                    progress_span=70.0 if source_rec.audio_url else 80.0,
                    allow_private=allow_private,
                )

            if source_rec.audio_url and task.download_type in (DownloadType.VIDEO_WITH_AUDIO, DownloadType.AUDIO_ONLY):
                try:
                    await asyncio.to_thread(
                        _stream_download_file,
                        url=source_rec.audio_url,
                        headers=source_rec.headers,
                        dest_path=raw_audio,
                        cancel_ev=cancel_ev,
                        on_progress=on_progress,
                        progress_start=75.0,
                        progress_span=12.0,
                        allow_private=allow_private,
                    )
                except Exception as err:
                    if "[SOURCE_EXPIRED]" not in str(err) or cancel_ev.is_set():
                        raise
                    on_progress(75.0, "", "音频直链失效，正在重新解析", TaskStatus.DOWNLOADING)
                    source_rec = await _refresh_plugin_source_cancellable(
                        task, core_svc, cancel_ev, allow_private=allow_private
                    )
                    if not source_rec.audio_url:
                        raise RuntimeError("[SOURCE_EXPIRED] 重新解析未返回可用音频直链") from err
                    await asyncio.to_thread(
                        _stream_download_file,
                        url=source_rec.audio_url,
                        headers=source_rec.headers,
                        dest_path=raw_audio,
                        cancel_ev=cancel_ev,
                        on_progress=on_progress,
                        progress_start=75.0,
                        progress_span=12.0,
                        allow_private=allow_private,
                    )

            if cancel_ev.is_set() or not is_current_attempt_active():
                raise asyncio.CancelledError()

            on_progress(90.0, "", "正在封装与校验媒体", TaskStatus.PROCESSING)
            audio_file = raw_audio if raw_audio.is_file() else None
            final_stage = await PluginDownloader._postprocess(task, raw_video, audio_file, workspace)

            # 产物真实校验（非空、有效媒体头/ffprobe 校验；严格校验音频/视频轨完整性）
            expect_audio = bool(
                task.download_type == DownloadType.VIDEO_WITH_AUDIO
                and (audio_file is not None or source_rec.has_audio)
            )
            await asyncio.to_thread(
                PluginDownloader._verify_output,
                final_stage,
                task,
                expect_audio=expect_audio,
            )

            if cancel_ev.is_set() or not is_current_attempt_active():
                raise asyncio.CancelledError()

            on_progress(98.0, "", "正在导出成品", TaskStatus.PROCESSING)
            from core.rules.output_helper import resolve_task_export_target

            destination, dup_action = resolve_task_export_target(
                task,
                clean_media_title(task.title),
                final_stage.suffix,
            )
            if dup_action == "skip":
                return str(destination)

            partial = destination.with_name("." + destination.name + task_partial_suffix(task))
            try:
                destination.parent.mkdir(parents=True, exist_ok=True)
                await asyncio.to_thread(shutil.copyfile, final_stage, partial)
                if final_stage.stat().st_size != partial.stat().st_size:
                    raise OSError("导出文件大小不一致")
                if cancel_ev.is_set() or not is_current_attempt_active():
                    raise asyncio.CancelledError()
                partial.replace(destination)
            except asyncio.CancelledError:
                partial.unlink(missing_ok=True)
                raise
            except OSError as err:
                partial.unlink(missing_ok=True)
                raise RuntimeError(f"[EXPORT_FAILED] 成品导出失败: {sanitize(err)}") from err
            finally:
                partial.unlink(missing_ok=True)

            return str(destination)
        finally:
            core_svc.supervisor.unpin_snapshot(snapshot_owner)
            # 清理临时工作目录（包括取消或成功后的残留）
            shutil.rmtree(workspace, ignore_errors=True)

    @staticmethod
    async def _postprocess(task: DownloadTask, video_path: Path, audio_path: Optional[Path], workspace: Path) -> Path:
        target_container = (
            (task.quality_selection.container if task.quality_selection else "") or video_path.suffix.lstrip(".") or "mp4"
        ).strip().lower()
        if target_container not in ("mp4", "mkv", "webm", "mov", "gif"):
            target_container = "mp4"

        if task.download_type == DownloadType.AUDIO_ONLY:
            aud_ext = task.audio_format.value
            src = audio_path if audio_path is not None else video_path
            out = workspace / f"output.{aud_ext}"
            if FFmpegHelper.is_available():
                ok = await FFmpegHelper.extract_audio(str(src), str(out), aud_ext)
                if not ok or not out.is_file() or out.stat().st_size <= 0:
                    raise RuntimeError(f"[POSTPROCESS_FAILED] FFmpeg 提取 {aud_ext} 音频失败")
                return out
            if src.suffix.lstrip(".").lower() == aud_ext:
                return src
            raise RuntimeError("[ENGINE_UNAVAILABLE] 提取音频需要 FFmpeg 组件")

        if task.download_type == DownloadType.GIF:
            head = video_path.read_bytes()[:6]
            if head in (b"GIF87a", b"GIF89a"):
                out = workspace / "output.gif"
                shutil.copyfile(video_path, out)
                return out
            if FFmpegHelper.is_available():
                out = workspace / "output.gif"
                ok = await FFmpegHelper.convert_to_gif(str(video_path), str(out))
                if not ok or not out.is_file() or out.stat().st_size <= 0:
                    raise RuntimeError("[POSTPROCESS_FAILED] FFmpeg 转换 GIF 动图失败")
                return out
            raise RuntimeError("[ENGINE_UNAVAILABLE] 视频转 GIF 需要 FFmpeg 组件")

        if audio_path is not None and task.download_type == DownloadType.VIDEO_WITH_AUDIO:
            if not FFmpegHelper.is_available():
                raise RuntimeError("[ENGINE_UNAVAILABLE] 音视频混流需要 FFmpeg 组件")
            out = workspace / f"output.{target_container}"
            ok = await FFmpegHelper.merge_video_and_audio(str(video_path), str(audio_path), str(out))
            if not ok or not out.is_file() or out.stat().st_size <= 0:
                raise RuntimeError(f"[POSTPROCESS_FAILED] 音视频混流封装为 {target_container} 失败")
            return out

        if task.download_type == DownloadType.VIDEO_ONLY and FFmpegHelper.is_available():
            out = workspace / f"output_mute.{target_container}"
            ok = await FFmpegHelper.strip_audio(str(video_path), str(out))
            if not ok or not out.is_file() or out.stat().st_size <= 0:
                raise RuntimeError(f"[POSTPROCESS_FAILED] 提取纯画面 ({target_container}) 失败")
            return out

        # 容器一致则直接交付，不一致且 FFmpeg 可用时做无损重封装
        if video_path.suffix.lstrip(".").lower() != target_container and FFmpegHelper.is_available():
            out = workspace / f"output.{target_container}"
            ok = await FFmpegHelper._run_command(["-y", "-i", str(video_path), "-c", "copy", str(out)])
            if not ok or not out.is_file() or out.stat().st_size <= 0:
                raise RuntimeError(f"[POSTPROCESS_FAILED] 重封装为 {target_container} 失败")
            return out

        return video_path

    @staticmethod
    def _verify_output(path: Path, task: DownloadTask, *, expect_audio: bool = False) -> None:
        if not path.is_file() or path.stat().st_size <= 0:
            raise RuntimeError("[POSTPROCESS_FAILED] 插件下载成品为空")
        if task.download_type == DownloadType.GIF:
            head = path.read_bytes()[:6]
            if head not in (b"GIF87a", b"GIF89a"):
                raise RuntimeError("[POSTPROCESS_FAILED] GIF 文件头校验失败")
            return
        if FFmpegHelper.is_available():
            from engine.media_verifier import probe
            try:
                info = probe(path)
            except Exception as err:
                raise RuntimeError(f"[POSTPROCESS_FAILED] 媒体探测失败，输出文件已损坏或非有效媒体: {sanitize(err)}") from err
            if task.download_type == DownloadType.AUDIO_ONLY:
                if not info.get("audio"):
                    raise RuntimeError("[POSTPROCESS_FAILED] 输出文件不包含有效音轨")
            else:
                if int(info.get("width") or 0) <= 0 or int(info.get("height") or 0) <= 0:
                    raise RuntimeError("[POSTPROCESS_FAILED] 输出文件不包含有效视频画面")
                if task.download_type == DownloadType.VIDEO_WITH_AUDIO and expect_audio and not info.get("audio"):
                    raise RuntimeError("[POSTPROCESS_FAILED] 输出视频缺少预期音轨")
        else:
            # 无 FFmpeg 时至少拦截明显文本/HTML/JSON 错误响应页，避免伪造成功
            prefix = path.read_bytes()[:256].lstrip().lower()
            if prefix.startswith((b"<!doctype", b"<html", b"<?xml", b"{")):
                raise RuntimeError("[POSTPROCESS_FAILED] 输出内容为文本或网页错误响应，非有效媒体文件")
