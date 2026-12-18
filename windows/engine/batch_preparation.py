"""Memory-only batch metadata prefetch with per-platform admission.

This is the Windows counterpart of the Android BatchPreparation helper:
at most two links resolve concurrently, links from the same platform are
serialized through a per-platform lock so waiting links cannot starve another
platform, entries expire after a short TTL, and removed/re-added links receive
fresh tokens so late uncooperative resolution results can never be submitted.
"""
from __future__ import annotations

import asyncio
import time
import uuid
from typing import Any, Awaitable, Callable, Dict, Optional, Set


class BatchLinkRemoved(RuntimeError):
    """The link was removed or replaced while being prepared."""


Status = str  # WAITING | RESOLVING | READY | FAILED | CANCELLED


class Prepared:
    __slots__ = ("url", "token", "value")

    def __init__(self, url: str, token: str, value: Any):
        self.url = url
        self.token = token
        self.value = value


class _Entry:
    __slots__ = ("key", "token", "work", "ready_at", "status", "note")

    def __init__(self, key: str, token: str):
        self.key = key
        self.token = token
        self.work: Optional[asyncio.Task] = None
        self.ready_at: Optional[float] = None
        self.status = "WAITING"
        self.note = "等待提前解析"


class BatchPreparation:
    def __init__(self, resolve: Callable[[str, str], Awaitable[Any]], *,
                 scope_key: Callable[[str], str] | None = None,
                 cancel_process: Callable[[str], None] | None = None,
                 on_active: Callable[[str, bool], None] | None = None,
                 describe: Callable[[Any], str] | None = None,
                 clock_ms: Callable[[], float] | None = None,
                 ttl_ms: float = 30_000,
                 max_entries: int = 2):
        self._resolve = resolve
        self._scope_key = scope_key or (lambda _url: "")
        self._cancel_process = cancel_process or (lambda _token: None)
        self._on_active = on_active or (lambda _token, _active: None)
        self._describe = describe or (lambda _value: "已解析")
        self._clock = clock_ms or (lambda: time.monotonic() * 1000)
        self.ttl_ms = float(ttl_ms)
        self.max_entries = max(1, int(max_entries))
        self._entries: Dict[str, _Entry] = {}
        self._desired: Set[str] = set()
        self._platform_locks: Dict[str, asyncio.Lock] = {}
        self._semaphore = asyncio.Semaphore(self.max_entries)
        self._closed = False
        self._states: Dict[str, dict] = {}

    # -- internal helpers ------------------------------------------------
    @staticmethod
    def _group(url: str) -> str:
        try:
            from engine.platforms import platform as site_platform
            site = site_platform(url)
            if site and site != "网络视频":
                return site
        except Exception:
            pass
        try:
            from urllib.parse import urlsplit
            return (urlsplit(url).hostname or url).lower()
        except Exception:
            return url

    def _lock_for(self, group: str) -> asyncio.Lock:
        lock = self._platform_locks.get(group)
        if lock is None:
            lock = asyncio.Lock()
            self._platform_locks[group] = lock
        return lock

    def _is_current(self, url: str, token: str) -> bool:
        entry = self._entries.get(url)
        return url in self._desired and entry is not None and entry.token == token and \
            entry.key == self._scope_key(url)

    def _set_state(self, url: str, entry: _Entry, status: Status, note: str) -> None:
        entry.status = status
        entry.note = note
        if self._entries.get(url) is entry and url in self._desired:
            self._states[url] = {"status": status, "note": note}

    def _retire(self, url: str) -> None:
        entry = self._entries.pop(url, None)
        self._states.pop(url, None)
        if entry is not None:
            task = entry.work
            if task is not None and not task.done():
                task.cancel()
            try:
                self._cancel_process(entry.token)
            except Exception:
                pass

    def _create(self, url: str, key: str) -> _Entry:
        entry = _Entry(key, f"batch-prepare-{uuid.uuid4().hex}")
        group = self._group(url)
        platform_lock = self._lock_for(group)
        self._entries[url] = entry
        self._states[url] = {"status": "WAITING", "note": "等待提前解析"}

        async def work():
            try:
                # Acquire the platform lock before the global permit so waiting
                # links from one platform cannot occupy both prefetch slots.
                async with platform_lock:
                    async with self._semaphore:
                        if not self._is_current(url, entry.token):
                            raise BatchLinkRemoved("链接已移除，解析结果已丢弃")
                        self._set_state(url, entry, "RESOLVING", "正在提前解析…")
                        self._on_active(entry.token, True)
                        try:
                            result = await self._resolve(url, entry.token)
                            if not self._is_current(url, entry.token):
                                raise BatchLinkRemoved("链接已移除，解析结果已丢弃")
                            entry.ready_at = self._clock()
                            self._set_state(url, entry, "READY", self._describe(result))
                            return result
                        finally:
                            self._on_active(entry.token, False)
            except asyncio.CancelledError:
                if self._entries.get(url) is entry:
                    self._set_state(url, entry, "CANCELLED", "预解析已停止")
                raise
            except BatchLinkRemoved:
                raise
            except Exception as error:
                if self._entries.get(url) is entry:
                    from engine.media_errors import sanitize
                    note = sanitize(str(error))[:180] or "预解析失败，可重试"
                    self._set_state(url, entry, "FAILED", note)
                raise

        entry.work = asyncio.create_task(work(), name=f"batch-prepare-{url[:40]}")
        # Prevent "Task exception was never retrieved" if nobody awaits a failed prefetch.
        def consume(done: asyncio.Task):
            if not done.cancelled():
                try:
                    done.exception()
                except Exception:
                    pass
        entry.work.add_done_callback(consume)
        return entry

    # -- public API ------------------------------------------------------
    @property
    def states(self) -> Dict[str, dict]:
        return dict(self._states)

    def sync(self, urls: list[str], assigned: Optional[Set[str]] = None) -> None:
        if self._closed:
            return
        assigned = assigned or set()
        self._desired = set(urls)
        for url in list(self._entries.keys()):
            entry = self._entries[url]
            if url not in self._desired or url in assigned or entry.key != self._scope_key(url):
                self._retire(url)
        for url in urls:
            if url in assigned or url in self._entries:
                continue
            self._create(url, self._scope_key(url))

    async def await_url(self, url: str) -> Prepared:
        if url not in self._desired:
            raise BatchLinkRemoved("链接已移除，解析结果已丢弃")
        old = self._entries.get(url)
        expired = old is not None and old.ready_at is not None and (self._clock() - old.ready_at) >= self.ttl_ms
        failed = old is not None and old.work is not None and old.work.done() and \
            not old.work.cancelled() and old.work.exception() is not None
        if old is None or old.key != self._scope_key(url) or expired or failed or \
                (old.work is not None and old.work.cancelled()):
            self._retire(url)
            old = self._create(url, self._scope_key(url))
        try:
            result = await old.work
        except asyncio.CancelledError:
            current = asyncio.current_task()
            if current is not None and current.cancelling():
                raise
            if not self._is_current(url, old.token):
                raise BatchLinkRemoved("链接已移除，解析结果已丢弃")
            raise
        if not self._is_current(url, old.token):
            raise BatchLinkRemoved("链接已移除，解析结果已丢弃")
        return Prepared(url, old.token, result)

    def with_current(self, prepared: Prepared, action: Callable[[], Any]) -> Any:
        if not self._is_current(prepared.url, prepared.token):
            raise BatchLinkRemoved("链接已移除，解析结果已丢弃")
        return action()

    def is_current(self, url: str, token: str) -> bool:
        return self._is_current(url, token)

    def remove(self, urls: Set[str]) -> None:
        self._desired -= set(urls)
        for url in list(urls):
            self._retire(url)

    def stop(self) -> None:
        for entry in self._entries.values():
            if entry.work is not None and not entry.work.done():
                entry.work.cancel()
                try:
                    self._cancel_process(entry.token)
                except Exception:
                    pass
        for url, entry in self._entries.items():
            if entry.work is not None and entry.work.done():
                self._states[url] = {"status": "CANCELLED", "note": "预解析已停止"}

    def close(self) -> None:
        self._closed = True
        self._desired = set()
        for url in list(self._entries.keys()):
            self._retire(url)
        self._entries.clear()
        self._states.clear()
