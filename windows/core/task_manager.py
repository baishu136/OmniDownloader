"""
OmniDownloader 任务调度与状态管理器 (Windows 移植版)
提供任务队列调度、并发控制、断点持久化、实时事件推流与取消支持
"""

import os
import sys
import re
import json
import uuid
import time
import asyncio
import traceback
import subprocess
from contextlib import asynccontextmanager
from pathlib import Path
import shutil
from typing import Dict, List, Optional, Callable, Set
from collections import OrderedDict

from core.models import DownloadTask, TaskStatus, DownloadType, AudioFormat
from core.config import config
from core.session_store import protect
from core.deferred_writer import DeferredSnapshotWriter
from engine.url_sniffer import UrlSniffer
from engine.bilibili_extractor import BilibiliDirectExtractor
from engine.domestic_extractor import DomesticDirectExtractor
from engine.tiktok_extractor import TikTokDirectExtractor
from engine.ytdlp_engine import YtDlpEngine
from engine.ffmpeg_helper import (
    attempt_context,
    attempt_validator_context,
    cancel_context,
)

TASKS_STORAGE_FILE = Path(os.environ["OMNI_STATE_DIR"]) / "tasks.json" if os.environ.get("OMNI_STATE_DIR") else (Path(os.environ.get("LOCALAPPDATA", Path.home())) / "OmniDownloader" / "tasks.json" if getattr(sys, "frozen", False) else Path(__file__).parent.parent / "tasks.json")

_FINISHED_STATUSES = {TaskStatus.COMPLETED, TaskStatus.FAILED, TaskStatus.CANCELLED}
_ACTIVE_STATUSES = {TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING, TaskStatus.WAITING_FOR_AUTH}


class _DynamicSemaphore:
    """支持在线调整并发上限，并在排队期间可由取消事件立即唤醒退出的信号量。"""

    def __init__(self, limit: int = 3):
        self._limit = max(1, min(10, int(limit or 3)))
        self._in_flight = 0
        self._cond = asyncio.Condition()

    @property
    def limit(self) -> int:
        return self._limit

    @property
    def in_flight(self) -> int:
        return self._in_flight

    async def set_limit(self, new_limit: int) -> int:
        clamped = max(1, min(10, int(new_limit)))
        async with self._cond:
            self._limit = clamped
            self._cond.notify_all()
        return clamped

    async def acquire(self, cancel_ev: Optional[asyncio.Event] = None) -> bool:
        async with self._cond:
            while self._in_flight >= self._limit:
                if cancel_ev is not None and cancel_ev.is_set():
                    return False
                wait_task = asyncio.create_task(self._cond.wait())
                if cancel_ev is None:
                    try:
                        await wait_task
                    except BaseException:
                        wait_task.cancel()
                        raise
                else:
                    cancel_task = asyncio.create_task(cancel_ev.wait())
                    try:
                        done, pending = await asyncio.wait(
                            {wait_task, cancel_task},
                            return_when=asyncio.FIRST_COMPLETED,
                        )
                    except BaseException:
                        wait_task.cancel()
                        cancel_task.cancel()
                        self._cond.notify(1)
                        raise
                    for p in pending:
                        p.cancel()
                    if pending:
                        await asyncio.gather(*pending, return_exceptions=True)
                    if cancel_task in done or cancel_ev.is_set():
                        # 若等待唤醒与取消同时命中，顺延唤醒下一排队任务以防遗漏
                        if wait_task in done:
                            self._cond.notify(1)
                        return False
            if cancel_ev is not None and cancel_ev.is_set():
                return False
            self._in_flight += 1
            return True

    async def release_async(self) -> None:
        async with self._cond:
            if self._in_flight > 0:
                self._in_flight -= 1
            self._cond.notify(1)

    @asynccontextmanager
    async def slot(self, cancel_ev: Optional[asyncio.Event] = None):
        acquired = await self.acquire(cancel_ev)
        try:
            yield acquired
        finally:
            if acquired:
                await self.release_async()

    async def __aenter__(self):
        await self.acquire(None)
        return self

    async def __aexit__(self, exc_type, exc, tb):
        await self.release_async()


class _SseQueue(asyncio.Queue):
    """Pack consecutive enqueue events per listener, keeping the wire format unchanged."""
    _tail = None

    def append_pending(self, payload):
        if self._tail is None or len(self._tail) >= 32:
            return False
        self._tail.append(payload)
        return True

    def put_nowait(self, item):
        super().put_nowait(item)
        self._tail = item if isinstance(item, list) else None

    def get_nowait(self):
        item = super().get_nowait()
        if self._tail is item:
            self._tail = None
        return item


class TaskManager:
    """全局单例任务调度器"""
    _instance = None

    def __new__(cls):
        if cls._instance is None:
            cls._instance = super(TaskManager, cls).__new__(cls)
            cls._instance._init()
        return cls._instance

    def _init(self):
        self.tasks: OrderedDict[str, DownloadTask] = OrderedDict()
        self.cancel_events: Dict[str, asyncio.Event] = {}
        self.running_tasks = {}
        self._download_workers = set()
        self._workers_by_task: Dict[str, Set[asyncio.Task]] = {}
        self._task_generations: Dict[str, int] = {}
        self.listeners: Set[asyncio.Queue] = set()
        self.semaphore = _DynamicSemaphore(config.max_concurrent_tasks)
        self.load_error: Optional[str] = None
        self.quarantined_file: Optional[Path] = None
        self._preserve_corrupt_source: bool = False
        self._load_persisted_tasks()

    def _generations(self) -> Dict[str, int]:
        gens = getattr(self, "_task_generations", None)
        if gens is None:
            gens = {}
            self._task_generations = gens
        return gens

    def _workers_map(self) -> Dict[str, Set[asyncio.Task]]:
        wmap = getattr(self, "_workers_by_task", None)
        if wmap is None:
            wmap = {}
            self._workers_by_task = wmap
        return wmap

    def _load_persisted_tasks(self):
        """恢复本地历史任务，对损坏文件保留原档并按单条容错"""
        if not TASKS_STORAGE_FILE.exists():
            return
        try:
            raw = TASKS_STORAGE_FILE.read_bytes()
            if raw.startswith(b'OMNI3:'):
                data = json.loads(protect(raw[6:], decrypt=True))
            else:
                data = json.loads(raw.decode('utf-8'))
                backup = TASKS_STORAGE_FILE.with_suffix('.pre-v3.bin')
                if not backup.exists():
                    backup.write_bytes(b'OMNI3:' + protect(raw))
        except Exception as e:
            self.load_error = f"读取任务历史异常（{type(e).__name__}: {e}），已保留原文件供恢复"
            self._preserve_corrupt_source = True
            print(f"[TaskManager] {self.load_error}")
            return

        if not isinstance(data, list):
            self.load_error = f"任务历史结构异常（期望 list，实际 {type(data).__name__}），已保留原文件供恢复"
            self._preserve_corrupt_source = True
            print(f"[TaskManager] {self.load_error}")
            return

        skipped = 0
        for item in data:
            try:
                if not isinstance(item, dict):
                    skipped += 1
                    continue
                task = DownloadTask(**item)
                if task.status in [TaskStatus.DOWNLOADING, TaskStatus.PROCESSING, TaskStatus.PENDING]:
                    task.status = TaskStatus.CANCELLED
                    task.error_message = "程序退出已中断"
                self.tasks[task.id] = task
                self._generations().setdefault(task.id, 1)
            except Exception:
                skipped += 1
        if skipped:
            self.load_error = f"任务历史中有 {skipped} 条记录结构异常已隔离跳过，其余记录正常恢复"
            self._preserve_corrupt_source = True
            print(f"[TaskManager] {self.load_error}")

    def _save_persisted_tasks(self):
        """防抖调度任务历史加密落盘（有事件循环时卸载至工作线程合并高频写入，无事件循环时直接同步落盘）。"""
        self.schedule_save(immediate=False)

    def _persistence_writer(self):
        if not hasattr(self, "_history_writer"):
            self._history_writer = DeferredSnapshotWriter(self._write_snapshot_preserving_corrupt, delay=0.55)
        return self._history_writer

    def _backup_corrupt_tasks_source_locked(self) -> None:
        if not getattr(self, "_preserve_corrupt_source", False) or not TASKS_STORAGE_FILE.exists():
            self._preserve_corrupt_source = False
            return
        try:
            stamp = time.strftime("%Y%m%d-%H%M%S")
            candidate = TASKS_STORAGE_FILE.with_name(f"{TASKS_STORAGE_FILE.name}.corrupt.{stamp}.bak")
            suffix = 1
            while candidate.exists():
                candidate = TASKS_STORAGE_FILE.with_name(f"{TASKS_STORAGE_FILE.name}.corrupt.{stamp}.{suffix}.bak")
                suffix += 1
            shutil.copy2(TASKS_STORAGE_FILE, candidate)
            self.quarantined_file = candidate
            self._preserve_corrupt_source = False
        except Exception as exc:
            print(f"[TaskManager] 保留损坏任务原档备份失败: {exc}")

    def _write_snapshot_preserving_corrupt(self, data: list) -> None:
        self._backup_corrupt_tasks_source_locked()
        self._write_persisted_snapshot(data)

    def _history_snapshot(self):
        # 仅对已结束历史保留最近 100 条；活动、排队、处理中及等待授权任务永远不被裁剪
        finished_ids = [
            tid for tid, t in self.tasks.items()
            if t.status in _FINISHED_STATUSES
        ]
        keep_finished = set(finished_ids[-100:])
        return [
            t.model_dump(by_alias=True)
            for tid, t in self.tasks.items()
            if t.status in _ACTIVE_STATUSES or tid in keep_finished
        ]

    async def set_max_concurrent_tasks(self, new_limit: int) -> dict:
        """安全在线更新并发上限：调大立即唤醒等待任务，调小不强杀已运行任务。"""
        clamped = max(1, min(10, int(new_limit)))
        sem = getattr(self, "semaphore", None)
        if hasattr(sem, "set_limit"):
            await sem.set_limit(clamped)
            in_flight = sem.in_flight
            return {
                "appliedImmediately": True,
                "limit": clamped,
                "activeRunningCount": in_flight,
            }
        return {
            "appliedImmediately": False,
            "limit": clamped,
            "activeRunningCount": 0,
        }

    def flush_persisted_tasks_sync(self) -> None:
        writer = self._persistence_writer()
        writer.request(self._history_snapshot)
        writer.flush_sync()

    def schedule_save(self, immediate: bool = False) -> None:
        self._persistence_writer().request(self._history_snapshot, immediate=immediate)

    async def _flush_persisted_tasks_async(self) -> None:
        await self._persistence_writer().flush()

    @staticmethod
    def _write_persisted_snapshot(data: list) -> None:
        encrypted = b"OMNI3:" + protect(json.dumps(data, ensure_ascii=False).encode("utf-8"))
        TASKS_STORAGE_FILE.parent.mkdir(parents=True, exist_ok=True)
        temporary = TASKS_STORAGE_FILE.with_suffix(".tmp")
        temporary.write_bytes(encrypted)
        temporary.replace(TASKS_STORAGE_FILE)

    async def shutdown(self) -> None:
        """关闭前停止活跃下载任务、清理子进程并确保最近记录落盘。"""
        for ev in list(getattr(self, "cancel_events", {}).values()):
            try:
                ev.set()
            except Exception:
                pass
        workers = set(getattr(self, "running_tasks", {}).values()) | set(getattr(self, "_download_workers", set()))
        for wset in self._workers_map().values():
            workers.update(wset)
        running = [worker for worker in workers if not worker.done()]
        for worker in running:
            worker.cancel()
        if running:
            await asyncio.gather(*running, return_exceptions=True)
        self.schedule_save(immediate=True)
        await self._flush_persisted_tasks_async()

    async def register_listener(self, *, pack_pending=False) -> asyncio.Queue:
        """注册 SSE 推流监听器（有界队列防止慢消费端导致内存无限堆积）"""
        q = _SseQueue(maxsize=256) if pack_pending else asyncio.Queue(maxsize=256)
        self.listeners.add(q)
        return q

    def unregister_listener(self, q: asyncio.Queue):
        """注销监听器"""
        self.listeners.discard(q)

    async def broadcast_task_update(self, task: DownloadTask):
        """广播任务状态变更通知"""
        if not self.listeners or self.tasks.get(task.id) is not task:
            return
        payload = {
            "type": "task_update",
            "task": task.model_dump(by_alias=True)
        }
        self._broadcast(payload)

    def _broadcast(self, payload: dict):
        """Bounded slow listeners converge by requesting an authoritative fetch.

        Clearing the backlog removes obsolete progress and preserves a resync
        marker even when a terminal event was among the discarded entries.
        tasks_cleared already means re-fetch in both native and web clients.
        """
        pending = payload.get("type") == "task_update" and payload.get("task", {}).get("status") == TaskStatus.PENDING
        for q in list(self.listeners):
            try:
                pack = pending and isinstance(q, _SseQueue)
                if pack and q.append_pending(payload):
                    continue
                if q.full():
                    while not q.empty():
                        q.get_nowait()
                    q.put_nowait({"type": "tasks_cleared"})
                # Production queues have room for marker + newest event. For
                # a custom size-one queue the resync alone is sufficient.
                if not q.full():
                    q.put_nowait([payload] if pack else payload)
            except Exception:
                self.listeners.discard(q)

    async def broadcast_event(self, payload: dict):
        """Broadcast without allowing one stalled subscriber to block actions."""
        self._broadcast(payload)

    def get_active_client_count(self) -> int:
        """获取当前正在监听 SSE 推流的活跃网页客户端数量"""
        return len(self.listeners)

    def get_all_tasks(self) -> List[DownloadTask]:
        """按倒序返回全部任务（最新的在前面）"""
        return list(reversed(list(self.tasks.values())))

    def get_task(self, task_id: str) -> Optional[DownloadTask]:
        return self.tasks.get(task_id)

    async def add_task(
        self,
        url: str,
        title: str,
        download_type: DownloadType,
        selected_resolution: str = "",
        audio_format: AudioFormat = AudioFormat.MP3,
        thumbnail_url: str = "",
        author: str = "",
        collection_id: Optional[str] = None,
        collection_title: Optional[str] = None,
        episode_index: int = 0,
        episode_total: int = 0,
        quality_selection=None, selected_video_format_id: str = "", media_id: str = "",
        source_ref: str = "", provider_id: str = "",
        image_platform: str = "", selected_image_ids=None,
        client_source: str = "",
        output_dir_override: str = "",
        filename_override: str = "",
        duplicate_policy: str = "rename",
        rule_snapshot=None,
        task_id: str = "",
        schema_version: int = 3,
    ) -> DownloadTask:
        """创建并投递新任务"""
        task_id = str(task_id or "").strip() or str(uuid.uuid4())[:8]
        if task_id in self.tasks:
            # Deterministic/idempotent profile submissions must not overwrite
            # or duplicate an existing task created by an earlier request.
            return self.tasks[task_id]
        # 智能清洗标题，去除推文携带的短链
        clean_t = re.sub(r'https?://\S+', '', title).strip('-_ \t\r\n')
        final_title = clean_t if clean_t else title

        # 统一应用独立「命名规则」（一次性固化文件名并安全消费递增计数器，重下/改规则不影响已有任务）
        resolved_filename = filename_override or ""
        resolved_output_dir = output_dir_override or ""
        if not resolved_filename:
            try:
                from core.naming import naming_engine
                from engine.url_sniffer import UrlSniffer

                site_name = image_platform or UrlSniffer.identify_site(url)
                codec_hint = ""
                if quality_selection is not None:
                    c = str(getattr(quality_selection, "codec_preference", "") or "")
                    codec_hint = "" if c.lower() in ("", "auto") else c.upper()
                ext_hint = (
                    audio_format.value if download_type == DownloadType.AUDIO_ONLY
                    else ("gif" if download_type == DownloadType.GIF
                          else ("jpg" if download_type == DownloadType.COVER
                                else ("zip" if download_type == DownloadType.IMAGE_ZIP
                                      else (getattr(quality_selection, "container", "mp4") if quality_selection else "mp4"))))
                )
                named = naming_engine.resolve(
                    title=final_title,
                    author=author,
                    url=url,
                    platform=site_name,
                    media_id=media_id,
                    download_type=download_type.value if hasattr(download_type, "value") else str(download_type),
                    collection_title=collection_title or "",
                    episode_index=episode_index,
                    episode_total=episode_total,
                    resolution_label=selected_resolution,
                    codec=codec_hint,
                    ext=ext_hint,
                    is_collection=bool(collection_id or collection_title or episode_total > 1),
                    system_fallback=final_title or f"OmniMedia_{task_id}",
                    consume_counter=True,
                )
                resolved_filename = named.get("filename") or ""
                if not resolved_output_dir and named.get("outputDirOverride"):
                    resolved_output_dir = named["outputDirOverride"]
            except Exception as naming_exc:
                print(f"[TaskManager] 应用命名规则失败，已回退系统默认名: {naming_exc}")

        task = DownloadTask(
            id=task_id,
            url=url,
            title=final_title,
            author=author,
            thumbnailUrl=thumbnail_url,
            downloadType=download_type,
            imagePlatform=image_platform, selectedImageIds=selected_image_ids or [],
            selectedResolution=selected_resolution,
            qualitySelection=quality_selection, selectedVideoFormatId=selected_video_format_id, mediaId=media_id,
            sourceRef=source_ref, providerId=provider_id,
            audioFormat=audio_format,
            status=TaskStatus.PENDING,
            collectionId=collection_id,
            collectionTitle=collection_title,
            episodeIndex=episode_index,
            episodeTotal=episode_total,
            clientSource=client_source,
            outputDirOverride=resolved_output_dir,
            filenameOverride=resolved_filename,
            duplicatePolicy=duplicate_policy or "rename",
            ruleSnapshot=rule_snapshot,
            schemaVersion=schema_version,
        )

        self.tasks[task_id] = task
        self._generations()[task_id] = self._generations().get(task_id, 0) + 1
        self.cancel_events[task_id] = asyncio.Event()
        self._save_persisted_tasks()
        self._register_task_in_dedup_index(task, status="QUEUED")
        await self.broadcast_task_update(task)

        # 启动异步下载后台协程
        self._start_download(task_id)
        return task

    def _start_download(self, task_id):
        gen = self._generations().setdefault(task_id, 1)
        tok = attempt_context.set(gen)
        try:
            worker = asyncio.create_task(self._process_task(task_id))
        finally:
            attempt_context.reset(tok)
        self.running_tasks[task_id] = worker
        if not hasattr(self, "_download_workers"):
            self._download_workers = set()
        self._download_workers.add(worker)
        wmap = self._workers_map()
        wmap.setdefault(task_id, set()).add(worker)

        def finished(completed):
            self._download_workers.discard(completed)
            if self.running_tasks.get(task_id) is completed:
                self.running_tasks.pop(task_id, None)
            bucket = wmap.get(task_id)
            if bucket is not None:
                bucket.discard(completed)
                if not bucket:
                    wmap.pop(task_id, None)

        worker.add_done_callback(finished)

    def _register_task_in_dedup_index(self, task: DownloadTask, status: str, local_file_path: str = "") -> None:
        """登记任务到独立跨入口去重索引（包含手动、合集、批量与剪贴板），互不重复触发。"""
        try:
            from core.rules.store import compute_dedup_key, rule_store
            snap = task.rule_snapshot if isinstance(task.rule_snapshot, dict) else None
            dedup_key = str(snap.get("dedupKey") or "") if snap else ""
            platform_name = task.image_platform or UrlSniffer.identify_site(task.url)
            ep_id = (task.media_id or task.url) if task.collection_id else ""
            out_fmt = (
                "zip" if task.download_type == DownloadType.IMAGE_ZIP
                else ("jpg" if task.download_type in (DownloadType.IMAGE, DownloadType.COVER)
                      else ("gif" if task.download_type == DownloadType.GIF
                            else (task.audio_format.value if task.download_type == DownloadType.AUDIO_ONLY
                                  else (task.quality_selection.container if task.quality_selection else "mp4"))))
            )
            q_sig = "best"
            if task.quality_selection:
                qs = task.quality_selection
                q_sig = f"{qs.max_height}p|{qs.codec_preference}|{qs.target_fps}|{qs.dynamic_range_preference}" if qs.max_height else f"best|{qs.codec_preference}|{qs.target_fps}|{qs.dynamic_range_preference}"
            if not dedup_key:
                dedup_key = compute_dedup_key(
                    platform_name,
                    task.media_id or task.url,
                    ep_id,
                    task.download_type.value,
                    q_sig,
                    out_fmt,
                    fallback_url=task.url,
                )
            rule_store.record_dedup_entry(
                dedup_key,
                platform=platform_name,
                media_id=task.media_id or "",
                episode_id=ep_id,
                download_type=task.download_type.value,
                quality_strategy=q_sig,
                output_format=out_fmt,
                title=task.title,
                url=task.url,
                task_id=task.id,
                local_file_path=local_file_path,
                status=status,
            )
        except Exception:
            pass

    def _active_workers_for(self, task_id: str) -> List[asyncio.Task]:
        candidates: Set[asyncio.Task] = set()
        wmap = self._workers_map()
        if task_id in wmap:
            candidates.update(wmap[task_id])
        running = getattr(self, "running_tasks", {}).get(task_id)
        if running is not None:
            candidates.add(running)
        return [w for w in candidates if not w.done()]

    async def _wait_for_task_workers(self, task_ids: List[str], timeout: float = 5.0) -> Set[str]:
        """等待目标任务的运行协程全部结束，返回仍在运行（超时未停）的任务 ID 集合。"""
        by_task: Dict[str, List[asyncio.Task]] = {}
        all_workers: List[asyncio.Task] = []
        for tid in task_ids:
            ws = self._active_workers_for(tid)
            if ws:
                by_task[tid] = ws
                all_workers.extend(ws)
        if all_workers and timeout > 0:
            try:
                await asyncio.wait(all_workers, timeout=timeout)
            except Exception:
                pass
        still_running: Set[str] = set()
        for tid, ws in by_task.items():
            if any(not w.done() for w in ws):
                still_running.add(tid)
        return still_running

    @staticmethod
    def _candidate_part_dirs(task: Optional[DownloadTask]) -> List[Path]:
        dirs: List[Path] = []
        seen: Set[str] = set()

        def add_dir(p: Path) -> None:
            key = str(p)
            if key not in seen:
                seen.add(key)
                dirs.append(p)

        add_dir(Path(config.download_dir))
        if task is not None:
            try:
                typed_dir = Path(config.resolve_download_dir(task.download_type))
                add_dir(typed_dir)
                override = (getattr(task, "output_dir_override", "") or "").strip()
                if override:
                    cand = Path(override)
                    if cand.is_absolute():
                        add_dir(cand)
                    else:
                        add_dir(typed_dir / cand)
                if getattr(task, "local_file_path", ""):
                    lp = Path(task.local_file_path).parent
                    if str(lp):
                        add_dir(lp)
            except Exception:
                pass
        return dirs

    def _cleanup_task_temp_artifacts(
        self,
        task_id: str,
        attempt: Optional[int] = None,
        delete_root: bool = False,
        task: Optional[DownloadTask] = None,
    ) -> int:
        """仅清理明确归属指定任务（或指定轮次）的临时工作目录与 .part 文件，绝不删除正式成品。"""
        cleaned = 0
        state_dir = Path(
            os.environ.get("OMNI_STATE_DIR")
            or (
                Path(os.environ.get("LOCALAPPDATA", Path.home())) / "OmniDownloader"
                if getattr(sys, "frozen", False)
                else Path(__file__).parent.parent
            )
        )
        # 兼容 YtDlpEngine.workspace 与默认测试状态目录定位
        ws_roots = {
            state_dir / "media_tasks" / task_id,
            (Path(os.environ.get("OMNI_STATE_DIR") or Path(os.environ.get("LOCALAPPDATA", Path.home())) / "OmniDownloader")) / "media_tasks" / task_id,
        }
        for ws_root in ws_roots:
            target_ws = ws_root if delete_root else (ws_root / f"attempt_{attempt}" if attempt is not None else None)
            if target_ws is not None and target_ws.exists():
                try:
                    shutil.rmtree(target_ws, ignore_errors=False)
                    cleaned += 1
                except Exception:
                    shutil.rmtree(target_ws, ignore_errors=True)
                if not delete_root:
                    try:
                        if ws_root.is_dir() and not any(ws_root.iterdir()):
                            ws_root.rmdir()
                    except Exception:
                        pass

        staging_dir = Path(config.download_dir) / ".staging"
        if staging_dir.is_dir():
            patterns = (
                [f"domestic_{task_id}*.mp4", f"tiktok_{task_id}*.mp4"]
                if delete_root
                else ([f"domestic_{task_id}_g{attempt}.mp4", f"tiktok_{task_id}_g{attempt}.mp4"] if attempt is not None else [])
            )
            for pat in patterns:
                for p in staging_dir.glob(pat):
                    if p.is_file():
                        try:
                            p.unlink(missing_ok=True)
                            cleaned += 1
                        except Exception:
                            pass

        for directory in self._candidate_part_dirs(task):
            if not directory.is_dir():
                continue
            part_patterns = (
                [f".*.{task_id}.part", f".*.{task_id}.g*.part"]
                if delete_root
                else ([f".*.{task_id}.g{attempt}.part"] if attempt is not None else [])
            )
            for pat in part_patterns:
                for p in directory.glob(pat):
                    if p.is_file() and p.name.startswith(".") and p.name.endswith(".part"):
                        try:
                            p.unlink(missing_ok=True)
                            cleaned += 1
                        except Exception:
                            pass
        return cleaned

    async def retry_task(self, task_id):
        task = self.tasks.get(task_id)
        if not task or task.status not in (TaskStatus.FAILED, TaskStatus.CANCELLED, TaskStatus.WAITING_FOR_AUTH):
            return False

        # 先终止旧轮次（如仍在收敛退出），再递增轮次代数并重置任务字段隔离写回
        prev_ev = self.cancel_events.get(task_id)
        if prev_ev is not None:
            prev_ev.set()
        gens = self._generations()
        gens[task_id] = gens.get(task_id, 1) + 1

        task.status = TaskStatus.PENDING
        task.error_message = ''
        task.error_code = ''
        task.progress = 0.0
        task.speed_text = ''
        task.eta_text = ''
        task.file_size_text = ''
        task.local_file_path = ''
        self.cancel_events[task_id] = asyncio.Event()
        self._register_task_in_dedup_index(task, status="QUEUED")
        self._save_persisted_tasks()
        await self.broadcast_task_update(task)
        self._start_download(task_id)
        return True

    async def cancel_task(self, task_id: str, wait_timeout: float = 0.0) -> bool:
        """取消指定任务"""
        task = self.tasks.get(task_id)
        if not task:
            return False
        if task_id in self.cancel_events:
            self.cancel_events[task_id].set()

        if task.status in [TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING]:
            task.status = TaskStatus.CANCELLED
            task.error_message = "用户主动取消"
            task.speed_text = ""
            task.eta_text = ""
            try:
                from core.rules.store import rule_store
                rule_store.mark_task_inactive(task_id)
            except Exception:
                pass
            self._save_persisted_tasks()
            await self.broadcast_task_update(task)

        if wait_timeout > 0:
            still_running = await self._wait_for_task_workers([task_id], timeout=wait_timeout)
            if task_id not in still_running:
                self._cleanup_task_temp_artifacts(task_id, delete_root=True, task=task)
                return True
            return False
        return True

    async def delete_task(self, task_id: str, delete_file: bool = False, wait_timeout: float = 5.0) -> dict:
        """从记录中删除任务；若要求同时删本地文件，先等待停止并删盘确认成功后才移除记录。"""
        task = self.tasks.get(task_id)
        if not task:
            return {
                "status": "not_found",
                "deleted": False,
                "fileAction": "none",
                "errorCode": "TASK_NOT_FOUND",
                "detail": "任务记录不存在",
            }

        # 先递增代次阻止在途旧轮次继续回写，并确保先停下活跃执行协程
        gens = self._generations()
        gens[task_id] = gens.get(task_id, 1) + 1
        ev = self.cancel_events.get(task_id)
        if ev is not None:
            ev.set()

        still_running = await self._wait_for_task_workers([task_id], timeout=wait_timeout)
        if task_id in still_running:
            if task.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING):
                task.status = TaskStatus.CANCELLED
                task.error_message = "正在停止后台下载，暂未删除"
                task.speed_text = ""
                task.eta_text = ""
                self._save_persisted_tasks()
                await self.broadcast_task_update(task)
            return {
                "status": "timeout",
                "deleted": False,
                "fileAction": "none",
                "errorCode": "STOP_TIMEOUT",
                "detail": "任务仍在停止中，无法安全删除，请稍后再试",
            }

        file_action = "kept"
        detail = "已删除任务记录"
        if delete_file:
            local_path = (task.local_file_path or "").strip()
            if not local_path or not os.path.exists(local_path):
                file_action = "missing"
                detail = "原本地文件已不存在，已移除任务记录"
            else:
                last_exc: Optional[OSError] = None
                removed = False
                for attempt_idx in range(4):
                    try:
                        os.remove(local_path)
                        removed = True
                        break
                    except OSError as exc:
                        last_exc = exc
                        if attempt_idx < 3:
                            await asyncio.sleep(0.06)
                if not removed:
                    win_err = getattr(last_exc, "winerror", None)
                    file_name = Path(local_path).name
                    if win_err in (32, 33):
                        err_code = "FILE_LOCKED"
                        err_msg = f"文件正被其他程序占用，无法删除：{file_name}"
                    elif isinstance(last_exc, PermissionError):
                        err_code = "PERMISSION_DENIED"
                        err_msg = f"没有权限或文件受保护，无法删除：{file_name}"
                    else:
                        err_code = "FILE_DELETE_FAILED"
                        err_msg = f"删除本地文件失败（{file_name}）：{last_exc}"
                    return {
                        "status": "failed",
                        "deleted": False,
                        "fileAction": "failed",
                        "errorCode": err_code,
                        "detail": err_msg,
                    }
                file_action = "deleted"
                detail = "已删除任务及本地文件"

        self.tasks.pop(task_id, None)
        self.cancel_events.pop(task_id, None)
        gens.pop(task_id, None)
        try:
            from core.rules.store import rule_store
            rule_store.mark_task_inactive(task_id)
        except Exception:
            pass
        self._cleanup_task_temp_artifacts(task_id, delete_root=True, task=task)

        self._save_persisted_tasks()
        self._broadcast({"type": "task_deleted", "taskId": task_id})
        return {
            "status": "success",
            "deleted": True,
            "fileAction": file_action,
            "detail": detail,
        }

    async def clear_all_tasks(
        self,
        clear_only_finished: bool = True,
        mode: Optional[str] = None,
        wait_timeout: float = 5.0,
    ) -> dict:
        """按作用域清理记录：finished（仅清已结束）、active（终止未完成并清临时文件）、all（终止未完成并清全部记录，不删已完成本地成品）。"""
        effective_mode = mode if mode in ("finished", "active", "all") else ("finished" if clear_only_finished else "all")
        gens = self._generations()

        target_finished_ids: List[str] = []
        target_active_ids: List[str] = []
        for tid, t in list(self.tasks.items()):
            if t.status in _FINISHED_STATUSES:
                if effective_mode in ("finished", "all"):
                    target_finished_ids.append(tid)
            elif t.status in _ACTIVE_STATUSES:
                if effective_mode in ("active", "all"):
                    target_active_ids.append(tid)

        cancelled_ids: List[str] = []
        cleared_ids: List[str] = []
        timed_out_ids: List[str] = []
        cleaned_temp_count = 0

        # 1. 对目标未完成/等待授权任务先发送取消信号并递增代次，然后真实等待停止
        if target_active_ids:
            for tid in target_active_ids:
                gens[tid] = gens.get(tid, 1) + 1
                ev = self.cancel_events.get(tid)
                if ev is None:
                    ev = asyncio.Event()
                    self.cancel_events[tid] = ev
                ev.set()
            still_running = await self._wait_for_task_workers(target_active_ids, timeout=wait_timeout)
            for tid in target_active_ids:
                t = self.tasks.get(tid)
                if t is None:
                    continue
                if tid in still_running:
                    timed_out_ids.append(tid)
                    t.status = TaskStatus.CANCELLED
                    t.error_message = "正在等待后台下载停止，暂未清理记录"
                    t.speed_text = ""
                    t.eta_text = ""
                    try:
                        from core.rules.store import rule_store
                        rule_store.mark_task_inactive(tid)
                    except Exception:
                        pass
                else:
                    try:
                        from core.rules.store import rule_store
                        rule_store.mark_task_inactive(tid)
                    except Exception:
                        pass
                    self.tasks.pop(tid, None)
                    self.cancel_events.pop(tid, None)
                    gens.pop(tid, None)
                    cleaned_temp_count += self._cleanup_task_temp_artifacts(tid, delete_root=True, task=t)
                    cancelled_ids.append(tid)
                    cleared_ids.append(tid)

        # 2. 对目标已结束记录仅移除记录与残留内部临时目录（绝不删除本地已完成成品）
        if target_finished_ids:
            still_running_finished = await self._wait_for_task_workers(target_finished_ids, timeout=min(0.5, wait_timeout))
            for tid in target_finished_ids:
                t = self.tasks.get(tid)
                if t is None:
                    continue
                if tid in still_running_finished:
                    timed_out_ids.append(tid)
                    continue
                try:
                    from core.rules.store import rule_store
                    rule_store.mark_task_inactive(tid)
                except Exception:
                    pass
                self.tasks.pop(tid, None)
                self.cancel_events.pop(tid, None)
                gens.pop(tid, None)
                cleaned_temp_count += self._cleanup_task_temp_artifacts(tid, delete_root=True, task=t)
                cleared_ids.append(tid)

        if cleared_ids or timed_out_ids:
            self._save_persisted_tasks()
            self._broadcast({"type": "tasks_cleared"})

        if timed_out_ids and not cleared_ids:
            status = "timeout"
            detail = f"{len(timed_out_ids)} 个任务停止超时，已保留记录以防后台继续写入"
        elif timed_out_ids:
            status = "partial"
            detail = f"已清理 {len(cleared_ids)} 项，另有 {len(timed_out_ids)} 个任务停止超时仍保留"
        elif not cleared_ids:
            status = "empty"
            detail = "没有可清理的匹配任务"
        else:
            status = "success"
            detail = (
                f"已终止并清理 {len(cancelled_ids)} 个未完成任务"
                if effective_mode == "active"
                else f"已清除 {len(cleared_ids)} 条任务记录"
            )

        return {
            "status": status,
            "mode": effective_mode,
            "clearedCount": len(cleared_ids),
            "cancelledCount": len(cancelled_ids),
            "cleanedTempCount": cleaned_temp_count,
            "timedOutTaskIds": timed_out_ids,
            "retainedCount": len(self.tasks),
            "detail": detail,
        }

    def open_file_in_explorer(self, task_id: str) -> bool:
        """在 Windows 资源管理器中高亮定位文件"""
        task = self.tasks.get(task_id)
        if not task or not task.local_file_path or not os.path.exists(task.local_file_path):
            return False

        path = str(Path(task.local_file_path).resolve())
        if sys.platform == "win32":
            subprocess.Popen(f'explorer /select,"{path}"')
            return True
        return False

    def open_download_folder(self) -> bool:
        """打开下载主目录"""
        folder = str(Path(config.download_dir).resolve())
        if sys.platform == "win32":
            subprocess.Popen(f'explorer "{folder}"')
            return True
        return False

    async def _process_task(self, task_id: str):
        """单个任务执行协程，按执行轮次与并发信号量隔离状态与临时产物"""
        live_task = self.tasks.get(task_id)
        if not live_task:
            return

        attempt_gen = attempt_context.get()
        if attempt_gen is None:
            attempt_gen = self._generations().setdefault(task_id, 1)

        cancel_ev = self.cancel_events.setdefault(task_id, asyncio.Event())

        def _is_current_attempt() -> bool:
            return (
                self.tasks.get(task_id) is live_task
                and self._generations().get(task_id, attempt_gen) == attempt_gen
            )

        # 使用深拷贝副本隔离底层引擎对任务字段的变更；只有当前最新轮次才允许在事件循环中写回 live_task
        working_task = live_task.model_copy(deep=True)
        try:
            object.__setattr__(working_task, "_attempt_generation", attempt_gen)
        except Exception:
            pass

        sem = self.semaphore
        acquire_ctx = sem.slot(cancel_ev) if hasattr(sem, "slot") else sem

        async with acquire_ctx as slot_acquired:
            if slot_acquired is False or cancel_ev.is_set() or not _is_current_attempt():
                if not _is_current_attempt():
                    self._cleanup_task_temp_artifacts(task_id, attempt=attempt_gen, delete_root=False, task=working_task)
                return

            live_task.status = TaskStatus.DOWNLOADING
            working_task.status = TaskStatus.DOWNLOADING
            await self.broadcast_task_update(live_task)

            loop = asyncio.get_running_loop()
            last_broadcast_time = [0.0]
            last_status = [None]
            last_prog = [-1.0]

            def on_progress(prog: float, speed: str, eta: str, status: TaskStatus):
                if cancel_ev.is_set() or not _is_current_attempt():
                    return
                working_task.progress = prog
                working_task.speed_text = speed
                working_task.eta_text = eta
                working_task.status = status

                now = time.monotonic()
                is_status_changed = status != last_status[0]
                is_prog_effective = abs(prog - last_prog[0]) >= 0.5 or prog >= 100.0

                if is_status_changed or (now - last_broadcast_time[0] >= 0.25 and is_prog_effective):
                    last_broadcast_time[0] = now
                    last_status[0] = status
                    last_prog[0] = prog

                    def _apply_and_broadcast():
                        if cancel_ev.is_set() or not _is_current_attempt() or live_task.status == TaskStatus.CANCELLED:
                            return
                        live_task.progress = prog
                        live_task.speed_text = speed
                        live_task.eta_text = eta
                        live_task.status = status
                        bg = getattr(self, "_bg_broadcast_tasks", None)
                        if bg is None:
                            bg = set()
                            self._bg_broadcast_tasks = bg
                        t = asyncio.create_task(self.broadcast_task_update(live_task))
                        bg.add(t)
                        t.add_done_callback(lambda done: (bg.discard(done), done.exception() if not done.cancelled() else None))

                    try:
                        loop.call_soon_threadsafe(_apply_and_broadcast)
                    except Exception:
                        pass

            cancel_token = cancel_context.set(cancel_ev)
            attempt_tok = attempt_context.set(attempt_gen)
            validator_tok = attempt_validator_context.set(lambda: (not cancel_ev.is_set()) and _is_current_attempt())
            try:
                site = UrlSniffer.identify_site(working_task.url)

                # 阶段 6：planDownload / beforeDownload 标准能力接入（无匹配插件时零开销，仅合入白名单安全字段）
                try:
                    from core.core_service import get_core_service
                    from engine.plugin_adapter import scoped_cookie_header

                    _svc = get_core_service()
                    _planned, _ = await asyncio.to_thread(
                        _svc.plan_download,
                        url=working_task.url,
                        platform=site,
                        plan={
                            "title": working_task.title,
                            "downloadType": working_task.download_type.value,
                            "selectedResolution": working_task.selected_resolution,
                        },
                        proxy=config.proxy_url,
                        cookie_header_fn=scoped_cookie_header,
                    )
                    if isinstance(_planned, dict):
                        new_title = str(_planned.get("title") or _planned.get("filename") or "").strip()
                        if new_title:
                            working_task.title = new_title
                            if _is_current_attempt():
                                live_task.title = new_title
                except Exception:
                    pass

                if working_task.download_type == DownloadType.COVER and working_task.thumbnail_url:
                    # The selected image is sufficient; unavailable video streams
                    # must not prevent saving an already resolved cover.
                    final_path = await YtDlpEngine.download(working_task, on_progress, cancel_ev)
                elif working_task.download_type in (DownloadType.IMAGE, DownloadType.IMAGE_ZIP):
                    from engine.images import ImageEngine
                    final_path = await ImageEngine.download(working_task, on_progress, cancel_ev)
                elif working_task.source_ref or str(working_task.provider_id or "").startswith("plugin:"):
                    from engine.plugin_downloader import PluginDownloader
                    try:
                        final_path = await PluginDownloader.download(working_task, on_progress, cancel_ev)
                    finally:
                        if _is_current_attempt():
                            if working_task.source_ref:
                                live_task.source_ref = working_task.source_ref
                            if working_task.plugin_version_snapshot is not None:
                                live_task.plugin_version_snapshot = working_task.plugin_version_snapshot
                elif site in ("抖音", "小红书", "快手", "小黑盒", "Pixiv") or (
                    str(working_task.selected_video_format_id or working_task.selected_resolution).startswith("auto_")
                    and __import__("engine.platforms", fromlist=["PlatformEngine"]).PlatformEngine.has_snapshot(working_task.url)
                ):
                    from engine.platforms import PlatformEngine
                    final_path = await PlatformEngine.download(working_task, on_progress, cancel_ev)
                elif site == "哔哩哔哩":
                    final_path = await BilibiliDirectExtractor.download(working_task, on_progress, cancel_ev)
                elif DomesticDirectExtractor.is_supported(site) and (working_task.selected_resolution.startswith("http") or working_task.download_type in [DownloadType.AUDIO_ONLY, DownloadType.COVER, DownloadType.VIDEO_WITH_AUDIO]):
                    try:
                        final_path = await DomesticDirectExtractor.download(working_task, on_progress, cancel_ev)
                    except Exception as e:
                        if cancel_ev.is_set() or not _is_current_attempt():
                            raise
                        from engine.auth_policy import NON_FALLBACK_ERROR_CODES
                        from engine.media_errors import code as classify_error, sanitize
                        if classify_error(e) in NON_FALLBACK_ERROR_CODES:
                            raise
                        print(f"[TaskManager] 国内直连下载失败，降级通用引擎: {sanitize(e)}")
                        final_path = await YtDlpEngine.download(working_task, on_progress, cancel_ev)
                elif site == "TikTok" or TikTokDirectExtractor.is_supported(working_task.url):
                    try:
                        final_path = await TikTokDirectExtractor.download(working_task, on_progress, cancel_ev)
                    except Exception as e:
                        if cancel_ev.is_set() or not _is_current_attempt():
                            raise
                        from engine.auth_policy import NON_FALLBACK_ERROR_CODES
                        from engine.media_errors import code as classify_error, sanitize
                        if classify_error(e) in NON_FALLBACK_ERROR_CODES:
                            raise
                        print(f"[TaskManager] TikTok 直连下载失败，降级通用引擎: {sanitize(e)}")
                        final_path = await YtDlpEngine.download(working_task, on_progress, cancel_ev)
                else:
                    final_path = await YtDlpEngine.download(working_task, on_progress, cancel_ev)

                if cancel_ev.is_set() or not _is_current_attempt():
                    raise asyncio.CancelledError()

                live_task.local_file_path = final_path
                live_task.status = TaskStatus.COMPLETED
                live_task.progress = 100.0
                live_task.speed_text = ""
                live_task.eta_text = ""
                live_task.error_message = ""
                live_task.error_code = ""
                if final_path and os.path.exists(final_path):
                    size = os.path.getsize(final_path)
                    live_task.file_size_text = f"{size / (1024 * 1024):.1f} MB"
                    # 阶段 6：postProcess 标准能力接入（失败严格隔离，绝不降级已校验成品的 COMPLETED 状态）
                    try:
                        from core.core_service import get_core_service
                        from engine.plugin_adapter import scoped_cookie_header

                        _pp_svc = get_core_service()
                        await asyncio.to_thread(
                            _pp_svc.post_process,
                            url=working_task.url,
                            platform=site,
                            artifact={
                                "taskId": live_task.id,
                                "title": live_task.title,
                                "platform": site,
                                "downloadType": live_task.download_type.value,
                                "fileName": Path(final_path).name,
                                "fileSizeBytes": size,
                                "extension": Path(final_path).suffix.lstrip("."),
                            },
                            proxy=config.proxy_url,
                            cookie_header_fn=scoped_cookie_header,
                        )
                    except BaseException:
                        pass
                self._register_task_in_dedup_index(live_task, status="COMPLETED", local_file_path=final_path)
            except asyncio.CancelledError:
                if _is_current_attempt():
                    live_task.status = TaskStatus.CANCELLED
                    live_task.error_message = "下载已取消"
                    live_task.speed_text = ""
                    live_task.eta_text = ""
                    try:
                        from core.rules.store import rule_store
                        rule_store.mark_task_inactive(task_id)
                    except Exception:
                        pass
            except Exception as e:
                if not _is_current_attempt():
                    return
                if cancel_ev.is_set():
                    live_task.status = TaskStatus.CANCELLED
                    live_task.error_message = '下载已取消'
                    live_task.error_code = 'CANCELLED'
                    live_task.speed_text = ""
                    live_task.eta_text = ""
                    try:
                        from core.rules.store import rule_store
                        rule_store.mark_task_inactive(task_id)
                    except Exception:
                        pass
                    return
                live_task.status = TaskStatus.FAILED
                live_task.speed_text = ""
                live_task.eta_text = ""
                try:
                    from core.rules.store import rule_store
                    rule_store.mark_task_inactive(task_id)
                except Exception:
                    pass
                from engine.media_errors import sanitize, code
                live_task.error_message = sanitize(e)
                live_task.error_code = code(e)
                if live_task.error_code in ("AUTH_REQUIRED", "CHALLENGE_REQUIRED"):
                    live_task.status = TaskStatus.WAITING_FOR_AUTH
                err_msg = __import__("engine.media_errors", fromlist=["sanitize"]).sanitize(traceback.format_exc())
                print(f"[TaskManager] 任务 {task_id} 执行异常: {err_msg}")
                try:
                    log_file = Path(config.download_dir) / "download_error.log"
                    with open(log_file, "a", encoding="utf-8") as f:
                        f.write(f"\n[{time.strftime('%Y-%m-%d %H:%M:%S')}] Task {task_id} FAILED:\n{err_msg}\n")
                except Exception:
                    pass
            finally:
                attempt_validator_context.reset(validator_tok)
                attempt_context.reset(attempt_tok)
                cancel_context.reset(cancel_token)
                # 清理仅归属本轮次的临时沙盒工作目录（绝不波及并发重试中的新轮次）
                self._cleanup_task_temp_artifacts(task_id, attempt=attempt_gen, delete_root=False, task=working_task)
                if _is_current_attempt():
                    self._save_persisted_tasks()
                    await self.broadcast_task_update(live_task)


task_manager = TaskManager()
