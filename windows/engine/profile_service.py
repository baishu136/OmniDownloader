"""Unified profile parsing lifecycle service.

Parsing jobs are separate from download tasks. They persist confirmed results
and pagination cursors, emit incremental SSE updates, honor cancellation,
recover interrupted runs after restart and convert selected resources into
existing DownloadTask entries. X and Pixiv share one job model while their
network adapters and request guards remain platform isolated.
"""
from __future__ import annotations

import asyncio
import contextlib
import copy
import hashlib
import json
import os
from pathlib import Path
import threading
import time
from typing import Any, Callable, Dict, List, Optional, Sequence
from urllib.parse import quote, urlsplit, urlunsplit
import uuid

from core.config import CONFIG_FILE, config
from core.custom_cookies import (
    cookie_file_for,
    custom_cookie_generation,
    custom_cookies,
    temp_cookie_file,
)
from core.profile_models import (
    ImagePost,
    ProfileError,
    ProfileParseJob,
    ProfileParseRequest,
    ProfileDownloadRequest,
)
from core.session_store import DOMAINS as SESSION_DOMAINS, protect, sessions
from core.deferred_writer import DeferredSnapshotWriter
from engine.media_errors import sanitize
from engine.profile_inputs import (
    PLATFORM_PIXIV,
    PLATFORM_X,
    detect_profile,
    merge_pixiv_artwork,
    merge_x_page,
    pixiv_artist_task_specs,
    x_profile_handle,
    x_profile_task_specs,
    _pixiv_artworks,
    _x_artworks,
)
from engine.profile_adapters import (
    PixivArtistClient,
    fetch_pixiv_works_pair,
    fetch_x_profile_page,
)
from engine.request_guard import guard_registry

PROFILE_STORE_FILE = CONFIG_FILE.parent / (os.environ.get("OMNI_PROFILE_STORE_NAME") or "profiles.bin")
RESULT_CACHE_TTL_SECONDS = 600.0
RESPONSE_UPDATE_INTERVAL = 0.12
MAX_JOBS = 30


def mask_proxy_url(proxy: str) -> str:
    """Never expose proxy credentials in API responses or persisted metadata."""
    text = str(proxy or "").strip()
    if not text:
        return ""
    try:
        parts = urlsplit(text if "://" in text else "http://" + text)
        if parts.username is not None or parts.password is not None:
            host = parts.hostname or ""
            if ":" in host and not host.startswith("["):
                host = f"[{host}]"
            netloc = f"***@{host}" + (f":{parts.port}" if parts.port else "")
            return urlunsplit((parts.scheme, netloc, "", "", ""))
    except Exception:
        return "***"
    return text


def _preview_proxy_url(resource, platform: str) -> str:
    target = resource.preview_url or resource.url
    if not target:
        return ""
    if target.startswith("/api/"):
        return target
    return f"/api/media/thumb?url={quote(target, safe='')}&platform={quote(platform, safe='')}"


class ProfileService:
    def __init__(self, store_file: Optional[Path] = None):
        self.path = Path(store_file) if store_file else PROFILE_STORE_FILE
        self.jobs: Dict[str, ProfileParseJob] = {}
        self.workers: Dict[str, asyncio.Task] = {}
        self.cancel_events: Dict[str, asyncio.Event] = {}
        self._last_emit: Dict[str, float] = {}
        self._lock = threading.RLock()
        self.load_error = ""
        self._preserve_corrupt_source = False
        self._writer = DeferredSnapshotWriter(self._write_snapshot)
        self.x_page_loader: Callable[..., Any] = fetch_x_profile_page
        self.page_delay = 0.4
        self.pixiv_client_factory: Callable[..., Any] = self._default_pixiv_client
        self._load_persisted_jobs()

    def _default_pixiv_client(self, user_id: str, **kwargs):
        return PixivArtistClient(user_id, **kwargs)

    # ------------------------------------------------------------------
    # Persistence
    # ------------------------------------------------------------------
    def _serializable_jobs(self) -> dict:
        with self._lock:
            jobs = []
            for job in self.jobs.values():
                data = job.model_dump(by_alias=False)
                data.pop("submissions", None)
                data["proxy_url"] = mask_proxy_url(job.proxy_url)
                jobs.append(data)
            return {"version": 1, "jobs": jobs}

    def _snapshot(self) -> dict:
        # Build the copy on the event loop before handing it to the writer.
        return copy.deepcopy(self._serializable_jobs())

    def _load_persisted_jobs(self) -> None:
        self.path = self.path
        if not self.path.exists():
            return
        try:
            raw = self.path.read_bytes()
            text = protect(raw, decrypt=True).decode("utf-8")
            parsed = json.loads(text)
            if not isinstance(parsed, dict) or not isinstance(parsed.get("jobs"), list):
                raise ValueError("invalid profile store")
        except Exception as error:
            self.load_error = f"主页解析存档读取失败（{type(error).__name__}），已保留原文件"
            self._preserve_corrupt_source = True
            self.jobs = {}
            return
        loaded: Dict[str, ProfileParseJob] = {}
        for item in parsed.get("jobs", []):
            if not isinstance(item, dict):
                continue
            try:
                job = ProfileParseJob.model_validate(item)
            except Exception:
                continue
            job.running = False
            if job.status in ("queued", "resolving"):
                job.status = "waiting"
                job.state_detail = "上次解析已中断，已保留确认结果，可继续解析"
                job.error_code = "RECOVERED"
                job.error_message = ""
                job.waiting_reason = "RECOVERED"
                job.can_resume = True
                job.resumable = True
            loaded[job.id] = job
        # Keep the newest jobs bounded but never drop the newest completed cache.
        ordered = sorted(loaded.values(), key=lambda j: j.created_at, reverse=True)[:MAX_JOBS]
        self.jobs = {job.id: job for job in ordered}

    def _write_snapshot(self, snapshot: dict) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        data = json.dumps(snapshot, ensure_ascii=False).encode("utf-8")
        encrypted = protect(data)
        temporary = self.path.with_name(self.path.name + f".{uuid.uuid4().hex}.tmp")
        try:
            temporary.write_bytes(encrypted)
            os.replace(temporary, self.path)
        finally:
            temporary.unlink(missing_ok=True)

    def _save(self) -> None:
        snapshot = self._snapshot()
        self._writer.request(lambda snap=snapshot: snap)

    async def flush(self) -> None:
        await self._writer.flush()

    async def shutdown(self) -> None:
        tasks = list(self.workers.values())
        for job_id, task in list(self.workers.items()):
            event = self.cancel_events.get(job_id)
            if event is not None:
                event.set()
            task.cancel()
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)
        self._save()
        try:
            await self.flush()
        except Exception:
            pass

    # ------------------------------------------------------------------
    # Scope / cookies / protection helpers
    # ------------------------------------------------------------------
    @staticmethod
    def _platform_for_route(route: str) -> str:
        return "x" if route == "x_profile" else "pixiv"

    @staticmethod
    def _site_for_route(route: str) -> str:
        return PLATFORM_X if route == "x_profile" else PLATFORM_PIXIV

    def _current_proxy(self) -> str:
        return str(getattr(config, "proxy_url", "") or "")

    def scope_key(self, route: str, url: str, account_id: str, proxy: str) -> str:
        site = self._site_for_route(route)
        generation = sessions.status(site)["generation"] if site in SESSION_DOMAINS else "none:0"
        account = str(account_id or "").strip()
        if account:
            entry = custom_cookies.get(account)
            custom = f"account:{account}:{(entry or {}).get('updated_at', 'missing')}:{custom_cookies.revision()}"
        else:
            custom = f"auto:{custom_cookie_generation(url)}:{custom_cookies.revision()}"
        material = f"{site}|{generation}|{custom}|{account}|{proxy or ''}"
        return hashlib.sha256(material.encode("utf-8")).hexdigest()

    def _scope_check(self, job: ProfileParseJob) -> None:
        if job.account_id:
            entry = custom_cookies.get(job.account_id)
            if not entry:
                raise ProfileError("AUTH_REQUIRED", "所选账号的 Cookie 档案不存在或已删除，请重新解析")
            if not entry.get("enabled"):
                raise ProfileError("AUTH_REQUIRED", "所选账号的 Cookie 档案已停用，请启用后重新解析")
        current = self.scope_key(job.route, job.canonical_url, job.account_id, self._current_proxy())
        if job.scope_key and current != job.scope_key:
            raise ProfileError("AUTH_REQUIRED", "账号会话或网络设置已改变，请重新解析该主页")

    @contextlib.contextmanager
    def _cookie_context(self, job: ProfileParseJob):
        site = self._site_for_route(job.route)
        if job.account_id:
            entry = custom_cookies.get(job.account_id)
            if not entry or not entry.get("enabled"):
                raise ProfileError("AUTH_REQUIRED", "所选账号的 Cookie 档案不可用")
            try:
                content = custom_cookies.content(job.account_id)
            except Exception:
                raise ProfileError("AUTH_REQUIRED", "所选账号的 Cookie 档案无法读取") from None
            path = temp_cookie_file(content, sessions.directory)
            try:
                yield path
            finally:
                Path(path).unlink(missing_ok=True)
            return
        with cookie_file_for(site, job.canonical_url) as path:
            yield path

    def _platform_protection(self, route: str) -> dict:
        platform_id = self._platform_for_route(route)
        try:
            guard = guard_registry.guard(platform_id)
            status = guard.status()
            return {"status": status, "warning": guard.warning()}
        except Exception:
            return {}

    def _public_job(self, job: ProfileParseJob) -> dict:
        data = job.model_dump(by_alias=True)
        data.pop("submissions", None)
        data.pop("scopeKey", None)
        data["proxyUrl"] = mask_proxy_url(job.proxy_url)
        data["protection"] = self._platform_protection(job.route)
        platform = self._site_for_route(job.route)
        by_id = {resource.id: resource for resource in job.resources}
        resources = []
        for item in data.get("resources", []):
            source = by_id.get(item.get("id", ""))
            if source is not None:
                item["previewUrl"] = _preview_proxy_url(source, platform)
            resources.append(item)
        data["resources"] = resources
        data["totalResources"] = len(resources)
        return data

    def public_job(self, job_id: str) -> dict:
        job = self.jobs.get(job_id)
        if job is None:
            raise KeyError(job_id)
        return self._public_job(job)

    def list_jobs(self) -> List[dict]:
        jobs = sorted(self.jobs.values(), key=lambda j: j.created_at, reverse=True)
        return [self._public_job(job) for job in jobs]

    def get_job(self, job_id: str) -> Optional[dict]:
        job = self.jobs.get(job_id)
        return self._public_job(job) if job else None

    def guard_statuses(self) -> List[dict]:
        statuses = []
        for item in guard_registry.statuses():
            platform_id = item["id"]
            guard = guard_registry.guard(platform_id)
            statuses.append({"status": item, "warning": guard.warning()})
        return statuses

    def acknowledge_guard(self, platform: str, warning_id: str) -> dict:
        platform_id = "x" if str(platform).lower() in ("x", "twitter", "x (twitter)") else "pixiv"
        guard = guard_registry.guard(platform_id)
        acknowledged = guard.acknowledge(str(warning_id or ""))
        return {"platform": platform_id, "acknowledged": acknowledged, "status": guard.status(),
                "warning": guard.warning()}

    # ------------------------------------------------------------------
    # Job creation / dedupe / workers
    # ------------------------------------------------------------------
    def _match_cached_job(self, canonical: str, scope: str, route: str, idempotency_key: str) -> Optional[ProfileParseJob]:
        now = time.time() * 1000
        for job in sorted(self.jobs.values(), key=lambda j: j.created_at, reverse=True):
            if idempotency_key and job.idempotency_key == idempotency_key:
                return job
            if job.canonical_url.lower() != canonical.lower() or (job.scope_key and job.scope_key != scope):
                continue
            if job.route != route:
                continue
            if job.status in ("queued", "resolving", "waiting", "partial"):
                return job
            if job.status == "completed" and now - job.updated_at <= RESULT_CACHE_TTL_SECONDS * 1000:
                return job
        return None

    async def create_job(self, req: ProfileParseRequest) -> dict:
        raw = (req.url or "").strip()
        if not raw:
            raise ProfileError("NO_MEDIA", "请输入 X 用户主页或 Pixiv 画师链接")
        from engine.url_sniffer import UrlSniffer
        candidate = UrlSniffer.extract_url(raw) or raw
        detected = detect_profile(candidate)
        if detected is None:
            raise ProfileError("NO_MEDIA", "不是受支持的 X 用户主页或 Pixiv 画师链接")
        route, identity = detected
        canonical = f"https://x.com/{identity}" if route == "x_profile" else f"https://www.pixiv.net/users/{identity}"
        account_id = str(req.account_id or "").strip()
        if account_id and custom_cookies.get(account_id) is None:
            raise ProfileError("AUTH_REQUIRED", "所选账号的 Cookie 档案不存在，请重新选择")
        proxy = self._current_proxy()
        scope = self.scope_key(route, canonical, account_id, proxy)
        idem = str(req.idempotency_key or "").strip()
        existing = self._match_cached_job(canonical, scope, route, idem)
        if existing is not None:
            return self._public_job(existing)
        job = ProfileParseJob(
            id=uuid.uuid4().hex[:12],
            url=raw,
            canonical_url=canonical,
            platform=self._site_for_route(route),
            route=route,
            status="queued",
            state_detail="等待解析",
            title=f"@{identity} 的图片" if route == "x_profile" else f"Pixiv {identity} 的作品",
            author=identity if route == "x_profile" else "",
            profile_user_id="",
            profile_handle=identity if route == "x_profile" else "",
            account_id=account_id,
            account_scope=f"custom:{account_id}" if account_id else "default",
            scope_key=scope,
            proxy_url=mask_proxy_url(proxy),
            page_limit=req.page_limit,
            idempotency_key=idem,
            can_resume=True,
            resumable=True,
        )
        if route == "x_profile":
            job.profile_user_id = ""
            job.profile_handle = identity
        if route == "pixiv_artist":
            job.profile_user_id = identity
            job.artist_artwork_ids = []
            job.artist_offset = 0
            job.artist_complete = False
            job.complete = False
            job.title = f"Pixiv {identity} 的作品"
        self.jobs[job.id] = job
        self._trim_jobs()
        self._save()
        self._ensure_worker(job.id)
        job.running = True
        await self._emit(job, force=True)
        return self._public_job(job)

    def _trim_jobs(self) -> None:
        if len(self.jobs) <= MAX_JOBS:
            return
        active = set(self.workers.keys())
        removable = sorted(
            (job for job in self.jobs.values() if job.id not in active and job.status in ("completed", "cancelled", "failed", "partial")),
            key=lambda j: j.updated_at,
        )
        for job in removable:
            if len(self.jobs) <= MAX_JOBS:
                break
            self.jobs.pop(job.id, None)

    def _ensure_worker(self, job_id: str) -> None:
        existing = self.workers.get(job_id)
        if existing is not None and not existing.done():
            return
        cancel_event = asyncio.Event()
        self.cancel_events[job_id] = cancel_event
        task = asyncio.create_task(self._run_job(job_id, cancel_event), name=f"profile-{job_id}")

        def finished(done: asyncio.Task):
            if self.workers.get(job_id) is done:
                self.workers.pop(job_id, None)
            if self.cancel_events.get(job_id) is cancel_event:
                self.cancel_events.pop(job_id, None)
            if not done.cancelled():
                try:
                    done.exception()
                except Exception:
                    pass

        self.workers[job_id] = task
        task.add_done_callback(finished)

    async def _emit(self, job: ProfileParseJob, *, force: bool = False) -> None:
        now = time.monotonic()
        if not force and now - self._last_emit.get(job.id, 0.0) < RESPONSE_UPDATE_INTERVAL:
            return
        self._last_emit[job.id] = now
        self._save()
        try:
            from core.task_manager import task_manager
            await task_manager.broadcast_event({"type": "profile_update", "job": self._public_job(job)})
        except Exception:
            pass

    def _job_post(self, job: ProfileParseJob) -> ImagePost:
        if job.route == "x_profile":
            return ImagePost(
                platform=PLATFORM_X,
                url=job.canonical_url,
                contentId=f"x-profile-{job.profile_user_id}",
                title=job.title,
                author=job.author,
                avatar_url=job.avatar_url,
                description=job.description,
                resources=job.resources,
                artworks=job.artworks,
                route="x_profile",
                profileUserId=job.profile_user_id,
                profileCursor=job.cursor,
                profileComplete=job.complete,
            )
        return ImagePost(
            platform=PLATFORM_PIXIV,
            url=job.canonical_url,
            contentId=f"pixiv-user-{job.profile_user_id}",
            title=job.title,
            author=job.author,
            avatar_url=job.avatar_url,
            description=job.description,
            resources=job.resources,
            artworks=job.artworks,
            route="pixiv_artist",
            artistUserId=job.profile_user_id,
            artistArtworkIds=job.artist_artwork_ids,
            artistOffset=job.artist_offset,
            artistComplete=job.artist_complete,
        )

    # ------------------------------------------------------------------
    # Job execution
    # ------------------------------------------------------------------
    async def _run_job(self, job_id: str, cancel_event: asyncio.Event) -> None:
        job = self.jobs.get(job_id)
        if job is None:
            return
        job.attempt += 1
        my_attempt = job.attempt
        job.running = True
        job.status = "resolving"
        job.state_detail = "正在继续解析…" if (job.resources or job.artist_offset or job.cursor) else "正在解析主页…"
        job.error_code = ""
        job.error_message = ""
        job.waiting_reason = ""
        job.wait_until = 0
        job.warning_id = ""
        job.protection = self._platform_protection(job.route)
        await self._emit(job, force=True)
        try:
            await self._run_route(job, job_id, my_attempt, cancel_event)
        except asyncio.CancelledError:
            if self.jobs.get(job_id) is job and job.attempt == my_attempt and job.status != "cancelled":
                job.running = False
                job.status = "waiting"
                job.state_detail = "解析已中断，已保留确认结果，可继续解析"
                job.error_code = "RECOVERED"
                job.error_message = ""
                job.waiting_reason = "RECOVERED"
                job.can_resume = True
                job.resumable = True
                job.protection = self._platform_protection(job.route)
                self._save()
                try:
                    await asyncio.shield(self._emit(job, force=True))
                except Exception:
                    pass
            raise
        except ProfileError as error:
            if self.jobs.get(job_id) is not job or job.attempt != my_attempt:
                return
            await self._handle_error(job, error)
        except Exception as error:
            if self.jobs.get(job_id) is not job or job.attempt != my_attempt:
                return
            from engine.media_errors import code as media_code
            code = media_code(str(error))
            error_obj = ProfileError(code if code else "EXTRACTOR_CHANGED", sanitize(error)[:400])
            await self._handle_error(job, error_obj)

    async def _handle_error(self, job: ProfileParseJob, error: ProfileError) -> None:
        message = sanitize(error.safe_message if hasattr(error, "safe_message") else str(error))[:400]
        job.running = False
        code = error.code or "EXTRACTOR_CHANGED"
        job.error_code = code
        job.error_message = message
        job.protection = self._platform_protection(job.route)
        guard = guard_registry.guard(self._platform_for_route(job.route))
        guard_status = guard.status()
        if code == "CANCELLED":
            job.status = "cancelled"
            job.state_detail = "已停止解析，已保留确认结果，可继续解析"
            job.waiting_reason = ""
            job.can_resume = True
            job.resumable = True
        elif code in ("RATE_LIMITED", "AUTH_REQUIRED", "CHALLENGE_REQUIRED"):
            job.status = "waiting"
            job.state_detail = message
            job.waiting_reason = code
            job.wait_until = int(error.wait_until or guard_status.get("cooldownUntil") or 0)
            job.warning_id = str(error.warning_id or guard_status.get("warningId") or "")
            job.can_resume = True
            job.resumable = True
        else:
            job.status = "failed"
            job.state_detail = message
            job.waiting_reason = ""
            job.wait_until = 0
            job.can_resume = True
            job.resumable = bool(job.resources or job.cursor or job.artist_offset or job.artist_artwork_ids or not job.resources)
        job.updated_at = int(time.time() * 1000)
        self._save()
        await self._emit(job, force=True)

    async def _run_route(self, job: ProfileParseJob, job_id: str, my_attempt: int,
                         cancel_event: asyncio.Event) -> None:
        self._scope_check(job)
        with self._cookie_context(job) as cookie_file:
            if job.route == "x_profile":
                await self._run_x(job, job_id, my_attempt, cancel_event, cookie_file)
            elif job.route == "pixiv_artist":
                client = None
                try:
                    client = self.pixiv_client_factory(
                        job.profile_user_id,
                        cookie_file=cookie_file,
                        proxy=self._current_proxy(),
                        guard=guard_registry.guard("pixiv"),
                        cancel_event=threading.Event(),
                        cache=guard_registry.metadata_cache,
                    )
                    # The adapter uses a threading.Event; mirror asyncio cancellation into it.
                    async def mirror_cancel():
                        try:
                            await cancel_event.wait()
                            if hasattr(client.http, "cancel_event") and client.http.cancel_event is not None:
                                client.http.cancel_event.set()
                        except asyncio.CancelledError:
                            if hasattr(client.http, "cancel_event") and client.http.cancel_event is not None:
                                client.http.cancel_event.set()
                    mirror = asyncio.create_task(mirror_cancel())
                    try:
                        await self._run_pixiv(job, job_id, my_attempt, cancel_event, client)
                    finally:
                        mirror.cancel()
                        try:
                            await mirror
                        except (asyncio.CancelledError, Exception):
                            pass
                finally:
                    if client is not None:
                        try:
                            client.close()
                        except Exception:
                            pass
            else:
                raise ProfileError("NO_MEDIA", "不支持的主页解析类型")

    def _ensure_current(self, job_id: str, my_attempt: int, cancel_event: asyncio.Event) -> ProfileParseJob:
        if cancel_event.is_set():
            raise asyncio.CancelledError()
        job = self.jobs.get(job_id)
        if job is None or job.attempt != my_attempt:
            raise asyncio.CancelledError()
        if job.status == "cancelled":
            raise asyncio.CancelledError()
        return job

    async def _run_x(self, job: ProfileParseJob, job_id: str, my_attempt: int,
                     cancel_event: asyncio.Event, cookie_file: Optional[str]) -> None:
        handle = x_profile_handle(job.canonical_url) or job.profile_handle
        if not handle:
            raise ProfileError("MEDIA_ID_MISMATCH", "主页链接无效")
        previous: Optional[ImagePost] = self._job_post(job) if job.profile_user_id else None
        seen_cursors = set()
        pages_this_run = 0
        guard = guard_registry.guard("x")
        cancel_thread = threading.Event()
        while pages_this_run < max(1, min(100, int(job.page_limit or 100))):
            self._ensure_current(job_id, my_attempt, cancel_event)
            cursor = previous.profile_cursor if previous is not None else ""
            expected_user = previous.profile_user_id if previous is not None else ""
            if cursor in seen_cursors:
                raise ProfileError("MEDIA_UNCONFIRMED", "主页分页重复，请稍后继续")
            seen_cursors.add(cursor)
            if cancel_event.is_set():
                cancel_thread.set()
            page = await asyncio.to_thread(
                self.x_page_loader, handle,
                cursor=cursor, expected_user=expected_user,
                cookie_file=cookie_file, proxy=self._current_proxy(),
                guard=guard, cancel_event=cancel_thread,
            )
            if isinstance(page, dict):
                page = ImagePost.model_validate(page)
            self._ensure_current(job_id, my_attempt, cancel_event)
            self._scope_check(job)
            merged = merge_x_page(previous, page)
            previous = merged
            pages_this_run += 1
            job.title = merged.title
            job.author = merged.author
            job.avatar_url = merged.avatar_url
            job.description = merged.description
            job.profile_user_id = merged.profile_user_id
            job.profile_handle = handle
            job.cursor = merged.profile_cursor
            job.complete = merged.profile_complete
            job.resources = merged.resources
            job.artworks = merged.artworks
            job.processed_works = len(merged.artworks)
            job.total_works = len(merged.artworks)
            job.total_resources = len(merged.resources)
            job.page_count = int(job.page_count or 0) + 1
            job.updated_at = int(time.time() * 1000)
            if merged.profile_complete:
                job.running = False
                job.status = "completed"
                job.progress = 100.0
                job.state_detail = "主页解析完成"
                job.error_code = ""
                job.error_message = ""
                job.can_resume = False
                job.resumable = False
            else:
                job.status = "partial"
                job.progress = min(92.0, 10.0 + 4.0 * job.page_count)
                job.state_detail = f"已加载 {len(merged.resources)} 张图片，正在继续…"
                job.can_resume = True
                job.resumable = True
            await self._emit(job, force=merged.profile_complete)
            if merged.profile_complete:
                return
            try:
                await asyncio.wait_for(cancel_event.wait(), timeout=max(0.0, float(self.page_delay)))
                raise asyncio.CancelledError()
            except asyncio.TimeoutError:
                pass
        self._ensure_current(job_id, my_attempt, cancel_event)
        job.running = False
        job.status = "partial"
        job.state_detail = f"已解析部分主页（{len(job.resources)} 张图片），可继续解析"
        job.can_resume = True
        job.resumable = True
        job.updated_at = int(time.time() * 1000)
        await self._emit(job, force=True)

    async def _run_pixiv(self, job: ProfileParseJob, job_id: str, my_attempt: int,
                         cancel_event: asyncio.Event, client) -> None:
        if not job.artist_artwork_ids and job.artist_offset == 0 and not job.resources:
            base = await asyncio.to_thread(client.profile_and_index)
            if isinstance(base, dict):
                base = ImagePost.model_validate(base)
            self._ensure_current(job_id, my_attempt, cancel_event)
            self._scope_check(job)
            if base.artist_user_id != job.profile_user_id:
                raise ProfileError("MEDIA_ID_MISMATCH", "返回了其他画师")
            job.title = base.title
            job.author = base.author
            job.avatar_url = base.avatar_url
            job.description = base.description
            job.artist_artwork_ids = list(base.artist_artwork_ids)
            job.artist_offset = 0
            job.artist_complete = len(job.artist_artwork_ids) == 0
            job.complete = job.artist_complete
            job.total_works = len(job.artist_artwork_ids)
            job.processed_works = 0
            job.total_resources = 0
            job.resources = []
            job.artworks = []
            job.progress = 100.0 if job.complete else 0.0
            job.updated_at = int(time.time() * 1000)
            if job.complete:
                job.running = False
                job.status = "completed"
                job.state_detail = "画师没有可分页导出的插画作品"
                job.can_resume = False
                job.resumable = False
                await self._emit(job, force=True)
                return
            job.status = "partial"
            job.state_detail = f"已索引 {job.total_works} 个作品，正在解析图片页…"
            job.can_resume = True
            await self._emit(job, force=True)
        current = self._job_post(job)
        remaining = list(current.artist_artwork_ids[current.artist_offset: current.artist_offset + 100])
        if not remaining:
            job.running = False
            current.artist_complete = current.artist_offset >= len(current.artist_artwork_ids)
            job.artist_complete = current.artist_complete
            job.complete = current.artist_complete
            job.status = "completed" if current.artist_complete else "partial"
            job.progress = 100.0 if current.artist_complete else job.progress
            job.can_resume = not current.artist_complete
            job.resumable = not current.artist_complete
            job.state_detail = "画师解析完成" if current.artist_complete else "已解析部分作品，可继续解析"
            job.updated_at = int(time.time() * 1000)
            await self._emit(job, force=True)
            return
        for batch_start in range(0, len(remaining), 20):
            self._ensure_current(job_id, my_attempt, cancel_event)
            self._scope_check(job)
            batch = remaining[batch_start: batch_start + 20]
            summaries = await asyncio.to_thread(client.works_batch, batch)
            self._ensure_current(job_id, my_attempt, cancel_event)
            self._scope_check(job)
            for pair_start in range(0, len(summaries), 2):
                self._ensure_current(job_id, my_attempt, cancel_event)
                pair = list(summaries[pair_start: pair_start + 2])
                try:
                    results = await fetch_pixiv_works_pair(client, pair)
                except Exception as error:
                    if isinstance(error, ProfileError):
                        raise
                    from engine.media_errors import code as media_code
                    raise ProfileError(media_code(str(error)) or "EXTRACTOR_CHANGED", sanitize(error)[:300]) from error
                self._ensure_current(job_id, my_attempt, cancel_event)
                self._scope_check(job)
                for artwork_id, resources in results:
                    self._ensure_current(job_id, my_attempt, cancel_event)
                    merged = merge_pixiv_artwork(current, artwork_id, resources)
                    current = merged
                    job.title = merged.title
                    job.author = merged.author
                    job.avatar_url = merged.avatar_url
                    job.description = merged.description
                    job.artist_artwork_ids = merged.artist_artwork_ids
                    job.artist_offset = merged.artist_offset
                    job.artist_complete = merged.artist_complete
                    job.complete = merged.artist_complete
                    job.resources = merged.resources
                    job.artworks = merged.artworks
                    job.total_works = len(merged.artist_artwork_ids)
                    job.processed_works = merged.artist_offset
                    job.total_resources = len(merged.resources)
                    job.page_count = int(job.page_count or 0) + 1
                    job.progress = (merged.artist_offset / max(1, job.total_works)) * 100.0
                    job.updated_at = int(time.time() * 1000)
                    if merged.artist_complete:
                        job.running = False
                        job.status = "completed"
                        job.progress = 100.0
                        job.state_detail = "画师解析完成"
                        job.error_code = ""
                        job.error_message = ""
                        job.can_resume = False
                        job.resumable = False
                    else:
                        job.status = "partial"
                        job.state_detail = f"已解析 {job.processed_works} / {job.total_works} 个作品"
                        job.can_resume = True
                        job.resumable = True
                    await self._emit(job, force=merged.artist_complete)
                await asyncio.sleep(0)
        if job.artist_offset < len(job.artist_artwork_ids):
            job.running = False
            job.status = "partial"
            job.state_detail = f"已解析 {job.processed_works} / {job.total_works} 个作品，可继续解析"
            job.can_resume = True
            job.resumable = True
            job.updated_at = int(time.time() * 1000)
            await self._emit(job, force=True)

    # ------------------------------------------------------------------
    # Control endpoints
    # ------------------------------------------------------------------
    async def cancel_job(self, job_id: str) -> dict:
        job = self.jobs.get(job_id)
        if job is None:
            raise KeyError(job_id)
        job.running = False
        job.status = "cancelled"
        job.state_detail = "已停止解析，已保留确认结果，可继续解析"
        job.error_code = ""
        job.error_message = ""
        job.waiting_reason = ""
        job.wait_until = 0
        job.can_resume = True
        job.resumable = True
        job.updated_at = int(time.time() * 1000)
        event = self.cancel_events.get(job_id)
        if event is not None:
            event.set()
        worker = self.workers.get(job_id)
        if worker is not None and not worker.done():
            worker.cancel()
        self._save()
        await self._emit(job, force=True)
        return self._public_job(job)

    async def resume_job(self, job_id: str) -> dict:
        job = self.jobs.get(job_id)
        if job is None:
            raise KeyError(job_id)
        worker = self.workers.get(job_id)
        if worker is not None and not worker.done():
            if job.status in ("queued", "resolving"):
                return self._public_job(job)
            event = self.cancel_events.get(job_id)
            if event is not None:
                event.set()
            worker.cancel()
            try:
                await asyncio.wait_for(asyncio.shield(worker), timeout=0.1)
            except BaseException:
                pass
        if job.status == "completed" and job.complete:
            return self._public_job(job)
        if job.route == "pixiv_artist" and job.artist_artwork_ids and job.artist_offset >= len(job.artist_artwork_ids):
            job.status = "completed"
            job.complete = True
            job.progress = 100.0
            return self._public_job(job)
        if job.route == "x_profile" and job.complete:
            job.status = "completed"
            job.progress = 100.0
            return self._public_job(job)
        job.running = True
        job.status = "queued"
        job.state_detail = "等待继续解析"
        job.error_code = ""
        job.error_message = ""
        job.waiting_reason = ""
        job.wait_until = 0
        job.warning_id = ""
        job.can_resume = True
        job.updated_at = int(time.time() * 1000)
        self._save()
        self._ensure_worker(job_id)
        return self._public_job(job)

    async def wait_for_job(self, job_id: str, timeout: float = 120.0) -> dict:
        """Await a parse run until it reaches a non-running state (bounded)."""
        deadline = time.monotonic() + max(0.1, float(timeout))
        while True:
            job = self.jobs.get(job_id)
            if job is None:
                raise ProfileError("CONTENT_UNAVAILABLE", "主页解析任务不存在")
            worker = self.workers.get(job_id)
            if not job.running and (worker is None or worker.done()):
                return self._public_job(job)
            if time.monotonic() >= deadline:
                raise ProfileError("NETWORK_ERROR", "主页解析超时，请稍后继续")
            await asyncio.sleep(0.1)

    async def delete_job(self, job_id: str) -> bool:
        job = self.jobs.pop(job_id, None)
        if job is None:
            return False
        event = self.cancel_events.get(job_id)
        if event is not None:
            event.set()
        worker = self.workers.get(job_id)
        if worker is not None and not worker.done():
            worker.cancel()
        self._save()
        return True

    async def clear_jobs(self) -> int:
        for job_id in list(self.jobs):
            event = self.cancel_events.get(job_id)
            if event is not None:
                event.set()
            worker = self.workers.get(job_id)
            if worker is not None and not worker.done():
                worker.cancel()
        count = len(self.jobs)
        self.jobs.clear()
        self._save()
        return count

    # ------------------------------------------------------------------
    # Convert selection into regular download tasks
    # ------------------------------------------------------------------
    async def create_download_tasks(self, job_id: str, req: ProfileDownloadRequest) -> dict:
        job = self.jobs.get(job_id)
        if job is None:
            raise KeyError(job_id)
        selected_ids = [str(item) for item in (req.selected_ids or []) if str(item)]
        if not selected_ids:
            raise ProfileError("NO_MEDIA", "请先选择要下载的图片或作品")
        if len(selected_ids) > 5000:
            raise ProfileError("NO_MEDIA", "所选资源数量超过当前上限")
        post = self._job_post(job)
        prefix_material = f"{job.id}|{req.archive}|{req.animation_format}|{','.join(sorted(set(selected_ids)))}"
        prefix = f"{job.id}-{hashlib.sha256(prefix_material.encode()).hexdigest()[:8]}"
        if job.route == "x_profile":
            specs = x_profile_task_specs(post, selected_ids, bool(req.archive), prefix=prefix,
                                         client_source=req.client_source or "winui")
        elif job.route == "pixiv_artist":
            specs = pixiv_artist_task_specs(post, selected_ids, bool(req.archive),
                                            animation_format=req.animation_format, prefix=prefix,
                                            client_source=req.client_source or "winui")
        else:
            raise ProfileError("NO_MEDIA", "当前解析结果不支持提交下载")
        idempotency_key = str(req.idempotency_key or "").strip() or hashlib.sha256(prefix_material.encode()).hexdigest()
        existing_ids = job.submissions.get(idempotency_key)
        if existing_ids:
            from core.task_manager import task_manager
            existing = [task_manager.get_task(tid) for tid in existing_ids]
            if existing and all(task is not None for task in existing):
                return {
                    "status": "success",
                    "idempotent": True,
                    "jobId": job.id,
                    "taskIds": list(existing_ids),
                    "count": len(existing_ids),
                    "tasks": [task.model_dump(by_alias=True) for task in existing if task is not None],
                }
        from core.task_manager import task_manager
        if not job.account_id:
            # 默认会话下将已确认的作品原图快照交给 ImageEngine，避免紧接提交下载时重复请求平台 API。
            try:
                from engine.images import ImageEngine
                from engine.profile_inputs import pixiv_artist_posts, x_profile_posts
                if job.route == "pixiv_artist":
                    from core.models import DownloadType
                    wanted_artworks = {
                        str(spec.get("media_id") or "")
                        for spec in specs
                        if spec.get("download_type") in (DownloadType.IMAGE, DownloadType.IMAGE_ZIP)
                    }
                    for source in pixiv_artist_posts(post):
                        if source.content_id in wanted_artworks:
                            ImageEngine.remember(source.public_dict())
                elif job.route == "x_profile":
                    wanted_tweets = {str(spec.get("media_id") or "") for spec in specs}
                    for source in x_profile_posts(post):
                        if source.content_id in wanted_tweets:
                            ImageEngine.remember(source.public_dict())
            except Exception:
                pass
        created = []
        task_ids = []
        for spec in specs:
            spec = dict(spec)
            task = await task_manager.add_task(
                url=spec.get("url", ""),
                title=spec.get("title", ""),
                download_type=spec.get("download_type"),
                selected_resolution=spec.get("selected_resolution", ""),
                audio_format=spec.get("audio_format"),
                thumbnail_url=spec.get("thumbnail_url", ""),
                author=spec.get("author", ""),
                collection_id=spec.get("collection_id"),
                collection_title=spec.get("collection_title"),
                episode_index=int(spec.get("episode_index") or 0),
                episode_total=int(spec.get("episode_total") or 0),
                selected_video_format_id=spec.get("selected_video_format_id", ""),
                media_id=spec.get("media_id", ""),
                image_platform=spec.get("image_platform", ""),
                selected_image_ids=spec.get("selected_image_ids", []),
                client_source=spec.get("client_source", "winui"),
                duplicate_policy=str(req.duplicate_policy or "rename"),
                task_id=spec.get("task_id", ""),
                schema_version=int(spec.get("schema_version") or 3),
            ) if spec.get("audio_format") is not None else await _add_task_without_audio(task_manager, spec, req, job)
            if task is None:
                continue
            created.append(task)
            task_ids.append(task.id)
        job.submissions[idempotency_key] = task_ids
        job.updated_at = int(time.time() * 1000)
        self._save()
        return {
            "status": "success",
            "idempotent": False,
            "jobId": job.id,
            "taskIds": task_ids,
            "count": len(task_ids),
            "tasks": [task.model_dump(by_alias=True) for task in created],
        }


def job_resources_lookup(job: ProfileParseJob, resource_id: str):
    for resource in job.resources:
        if resource.id == resource_id:
            return resource
    from core.profile_models import ProfileResource
    return ProfileResource(id=resource_id, url="")


async def _add_task_without_audio(task_manager, spec: dict, req: ProfileDownloadRequest, job: ProfileParseJob):
    return await task_manager.add_task(
        url=spec.get("url", ""),
        title=spec.get("title", ""),
        download_type=spec.get("download_type"),
        selected_resolution=spec.get("selected_resolution", ""),
        thumbnail_url=spec.get("thumbnail_url", ""),
        author=spec.get("author", ""),
        collection_id=spec.get("collection_id"),
        collection_title=spec.get("collection_title"),
        episode_index=int(spec.get("episode_index") or 0),
        episode_total=int(spec.get("episode_total") or 0),
        selected_video_format_id=spec.get("selected_video_format_id", ""),
        media_id=spec.get("media_id", ""),
        image_platform=spec.get("image_platform", ""),
        selected_image_ids=spec.get("selected_image_ids", []),
        client_source=spec.get("client_source", "winui"),
        duplicate_policy=str(req.duplicate_policy or "rename"),
        task_id=spec.get("task_id", ""),
        schema_version=int(spec.get("schema_version") or 3),
    )


profile_service = ProfileService()
