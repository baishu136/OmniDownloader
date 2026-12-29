"""Cross-process, platform-isolated request budgets and metadata cache.

Every request lane (API vs media) has its own pacing gap and all lanes share
one platform-wide cooldown. Cooldowns and warning acknowledgement state are
persisted atomically under the application state directory, so restarting the
client never resets a platform's rate-limit budget. X and Pixiv have entirely
separate files and locks; a cooldown on one platform never blocks the other.
"""
from __future__ import annotations

import asyncio
from dataclasses import dataclass
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
import hashlib
import json
import os
from pathlib import Path
import threading
import time
from typing import Any, Callable, Dict, Optional
from urllib.parse import urlsplit
import uuid

import requests

from core.profile_models import ProfileError
from core.session_store import atomic_write, file_lock

BASE_COOLDOWN_MS = 15 * 60 * 1000
MAX_COOLDOWN_MS = 7 * 24 * 60 * 60 * 1000
STATE_VERSION = 2


@dataclass(frozen=True)
class RequestGuardPolicy:
    id: str
    label: str
    api_gap_ms: int = 2000
    media_gap_ms: int = 1000
    image_gap_ms: int = 1000
    global_gap_ms: int = 500
    default_cooldown_ms: int = BASE_COOLDOWN_MS


PIXIV_POLICY = RequestGuardPolicy("pixiv", "Pixiv", api_gap_ms=2000, media_gap_ms=1000,
                                  image_gap_ms=1000, global_gap_ms=500)
X_POLICY = RequestGuardPolicy("x", "X", api_gap_ms=2000, media_gap_ms=250,
                              image_gap_ms=1000, global_gap_ms=250)


def parse_retry_after(value: Optional[str], now_ms: Optional[int] = None) -> int:
    """Return Retry-After delay in milliseconds (seconds or HTTP-date)."""
    text = str(value or "").strip()
    if not text:
        return 0
    import re
    if re.fullmatch(r'-?\d+', text):
        seconds = int(text)
        if seconds >= 0:
            return min(seconds, 24 * 3600) * 1000
        return 0
    try:
        target = parsedate_to_datetime(text)
        if target.tzinfo is None:
            target = target.replace(tzinfo=timezone.utc)
        now = now_ms if now_ms is not None else int(time.time() * 1000)
        return max(0, int(target.timestamp() * 1000) - now)
    except (TypeError, ValueError, OverflowError, IndexError):
        return 0


def _host_of(url_or_host: str) -> str:
    if "://" in url_or_host:
        return (urlsplit(url_or_host).hostname or "").lower()
    return url_or_host.lower()


def x_host_kind(url_or_host: str) -> Optional[str]:
    host = _host_of(url_or_host)
    if host == "x.com" or host.endswith(".x.com") or host == "twitter.com" or host.endswith(".twitter.com") \
            or host == "t.co" or host == "syndication.twimg.com" or host.endswith(".syndication.twimg.com"):
        return "api"
    if host == "pbs.twimg.com":
        return "image"
    if host == "twimg.com" or host.endswith(".twimg.com"):
        return "media"
    return None


def pixiv_host_kind(url_or_host: str) -> Optional[str]:
    host = _host_of(url_or_host)
    if host == "pixiv.net" or host.endswith(".pixiv.net"):
        return "api"
    if host == "pximg.net" or host.endswith(".pximg.net"):
        return "media"
    return None


class PlatformRequestGuard:
    """Disk-backed sliding request gate.

    ``acquire_async`` waits with cancellation in short asynchronous slices and
    never holds the download concurrency semaphore. A pending platform warning
    blocks new work with a stable error until the user acknowledges it.
    """

    def __init__(self, directory: os.PathLike | str, policy: RequestGuardPolicy,
                 clock_ms: Callable[[], int] | None = None,
                 sleep_fn: Callable[[float], None] | None = None):
        self.directory = Path(directory)
        self.directory.mkdir(parents=True, exist_ok=True)
        self.policy = policy
        self._clock_ms = clock_ms or (lambda: int(time.time() * 1000))
        self._sleep = sleep_fn or time.sleep
        self._lock = threading.RLock()

    @property
    def state_path(self) -> Path:
        return self.directory / f"{self.policy.id}.json"

    @property
    def lock_path(self) -> Path:
        return self.directory / f"{self.policy.id}.lock"

    def _fresh_state(self) -> dict:
        return {
            "policyVersion": STATE_VERSION,
            "until": 0,
            "lastFailure": 0,
            "strikes": 0,
            "reason": "RATE_LIMITED",
            "warningId": "",
            "warningPending": False,
            "next": {},
            "updatedAt": self._clock_ms(),
        }

    def _load_locked(self) -> dict:
        path = self.state_path
        if not path.exists():
            return self._fresh_state()
        try:
            if path.stat().st_size > 8192:
                raise ValueError("state too large")
            parsed = json.loads(path.read_text("utf-8"))
            if not isinstance(parsed, dict):
                raise ValueError("invalid state")
            raw_version = int(parsed.get("policyVersion") or 0)
            state = self._fresh_state()
            state.update(parsed)
            state["policyVersion"] = raw_version
            if not isinstance(state.get("next"), dict):
                state["next"] = {}
            if raw_version < STATE_VERSION:
                old_until = int(state.get("until") or 0)
                last = int(state.get("lastFailure") or state.get("last") or 0)
                strikes = min(3, max(1, int(state.get("strikes") or 1)))
                old_default = BASE_COOLDOWN_MS * (1 << (strikes - 1))
                # Legacy locally invented 15-minute cooldowns become a warning;
                # longer server supplied deadlines are preserved.
                state["until"] = old_until if (last > 0 and old_until - last > old_default) else 0
                if old_until > self._clock_ms():
                    state["warningId"] = uuid.uuid4().hex
                    state["warningPending"] = True
                state["policyVersion"] = STATE_VERSION
            return state
        except Exception:
            # A corrupt/interrupted state must fail closed without inventing a
            # 15-minute deadline. Persist one stable warning on the next write.
            state = self._fresh_state()
            state.update({
                "until": 0,
                "reason": "RATE_LIMITED",
                "warningId": uuid.uuid4().hex,
                "warningPending": True,
                "strikes": 1,
            })
            return state

    def _save_locked(self, state: dict) -> None:
        state["updatedAt"] = self._clock_ms()
        data = json.dumps(state, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        if len(data) > 8192:
            state["next"] = {}
            data = json.dumps(state, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        atomic_write(self.state_path, data)

    def _with_state(self, action: Callable[[dict], Any]) -> Any:
        with self._lock:
            with file_lock(self.lock_path, timeout=5):
                repaired = False
                if self.state_path.exists():
                    try:
                        raw = json.loads(self.state_path.read_text("utf-8"))
                        if not isinstance(raw, dict) or int(raw.get("policyVersion") or 0) < STATE_VERSION:
                            repaired = True
                    except Exception:
                        repaired = True
                state = self._load_locked()
                before = json.dumps(state, sort_keys=True, ensure_ascii=False)
                result = action(state)
                after = json.dumps(state, sort_keys=True, ensure_ascii=False)
                if repaired or after != before:
                    self._save_locked(state)
                return result

    def status(self) -> dict:
        def read(state: dict) -> dict:
            now = self._clock_ms()
            return {
                "id": self.policy.id,
                "label": self.policy.label,
                "policyVersion": STATE_VERSION,
                "cooldownUntil": int(state.get("until") or 0),
                "cooldownRemainingMs": max(0, int(state.get("until") or 0) - now),
                "reason": state.get("reason", "RATE_LIMITED"),
                "warningId": state.get("warningId", ""),
                "warningPending": bool(state.get("warningPending")),
                "strikes": int(state.get("strikes") or 0),
                "lastFailure": int(state.get("lastFailure") or 0),
                "lanes": {lane: max(0, int((state.get("next") or {}).get(lane, 0)) - now)
                          for lane in ("api", "media", "image", "global")},
                "policy": {
                    "apiGapMs": self.policy.api_gap_ms,
                    "mediaGapMs": self.policy.media_gap_ms,
                    "imageGapMs": self.policy.image_gap_ms,
                    "globalGapMs": self.policy.global_gap_ms,
                },
                "updatedAt": int(state.get("updatedAt") or 0),
            }
        return self._with_state(read)

    def warning(self) -> Optional[dict]:
        state = self.status()
        if not state["warningPending"]:
            return None
        return {
            "platform": self.policy.id,
            "label": self.policy.label,
            "warningId": state["warningId"],
            "reason": state["reason"],
            "until": state["cooldownUntil"],
            "message": self.cooldown_message(state["cooldownUntil"], state["reason"]),
        }

    def acknowledge(self, warning_id: str) -> bool:
        def action(state: dict) -> bool:
            if warning_id and state.get("warningId") == warning_id:
                state["warningPending"] = False
                return True
            return False
        return self._with_state(action)

    def cooldown_message(self, until: int, reason: str) -> str:
        remaining = max(0, int(until) - self._clock_ms())
        seconds = (remaining + 999) // 1000
        if remaining > 0 and reason in ("RATE_LIMITED", "CHALLENGE_REQUIRED", "AUTH_REQUIRED"):
            return f"{self.policy.label} 平台要求等待 {seconds} 秒；已解析结果保留"
        return f"{self.policy.label} 返回请求限制或身份验证要求，请查看应用内保护状态后手动重试；已解析结果保留"

    def _reserve(self, kind: str) -> tuple[int, Optional[dict]]:
        def action(state: dict) -> tuple[int, Optional[dict]]:
            now = self._clock_ms()
            until = int(state.get("until") or 0)
            lane = kind if kind in ("api", "media", "image") else "media"
            if state.get("warningPending") or until > now:
                return 0, {"reason": state.get("reason", "RATE_LIMITED"),
                           "until": until, "warningPending": bool(state.get("warningPending")),
                           "warningId": state.get("warningId", "")}
            nxt = state.get("next") or {}
            due = max(int(nxt.get("global") or 0), int(nxt.get(lane) or 0))
            if due > now:
                return due - now, None
            gaps = {
                "api": self.policy.api_gap_ms,
                "media": self.policy.media_gap_ms,
                "image": self.policy.image_gap_ms,
            }
            nxt["global"] = now + self.policy.global_gap_ms
            nxt[lane] = now + gaps.get(lane, self.policy.media_gap_ms)
            state["next"] = nxt
            return 0, None
        return self._with_state(action)

    def acquire(self, kind: str, cancelled: Optional[threading.Event] = None) -> None:
        """Synchronous admission used by worker threads (never downloads)."""
        while True:
            if cancelled is not None and cancelled.is_set():
                raise ProfileError("CANCELLED", "用户取消", lane=kind)
            wait_ms, blocked = self._reserve(kind)
            if blocked is not None:
                raise self._cooldown_error(blocked, lane=kind)
            if wait_ms <= 0:
                return
            if cancelled is not None:
                if cancelled.wait(min(wait_ms, 120) / 1000):
                    raise ProfileError("CANCELLED", "用户取消", lane=kind)
            else:
                self._sleep(min(wait_ms, 120) / 1000)

    async def acquire_async(self, kind: str, cancelled: Optional[asyncio.Event] = None) -> None:
        """Async admission: yields the event loop while waiting for a lane slot."""
        while True:
            if cancelled is not None and cancelled.is_set():
                raise ProfileError("CANCELLED", "用户取消", lane=kind)
            wait_ms, blocked = self._reserve(kind)
            if blocked is not None:
                raise self._cooldown_error(blocked, lane=kind)
            if wait_ms <= 0:
                return
            delay = min(max(wait_ms, 10), 120) / 1000
            if cancelled is not None:
                try:
                    await asyncio.wait_for(cancelled.wait(), timeout=delay)
                    raise ProfileError("CANCELLED", "用户取消", lane=kind)
                except asyncio.TimeoutError:
                    continue
            await asyncio.sleep(delay)

    def _cooldown_error(self, blocked: dict, lane: str = "") -> ProfileError:
        reason = str(blocked.get("reason") or "RATE_LIMITED")
        until = int(blocked.get("until") or 0)
        return ProfileError(reason, self.cooldown_message(until, reason),
                            retry_after=max(0, until - self._clock_ms()) / 1000,
                            wait_until=until, warning_id=str(blocked.get("warningId") or ""),
                            lane=lane)

    def block(self, status: int, retry_after: Optional[str] = None, challenge: bool = False,
              reset_at: Optional[str] = None, now_ms: Optional[int] = None) -> dict:
        """Record a platform-directed cooldown with bounded exponential strikes."""
        def action(state: dict) -> dict:
            now = self._clock_ms() if now_ms is None else int(now_ms)
            last_failure = int(state.get("lastFailure") or 0)
            if last_failure <= 0 or now - last_failure > 24 * 3600 * 1000:
                strikes = 1
            else:
                strikes = min(3, max(1, int(state.get("strikes") or 0) + 1))
            retry_ms = parse_retry_after(retry_after, now)
            reset_ms = 0
            try:
                reset_value = int(float(str(reset_at or "0")))
                if 0 < reset_value <= 10_000_000_000:
                    reset_ms = max(0, reset_value * 1000 - now)
            except (ValueError, TypeError):
                reset_ms = 0
            # A denial without a server deadline blocks through the warning
            # state until explicit acknowledgement; never invent a 15-minute
            # wait locally. Explicit Retry-After/reset values remain bounded.
            duration = max(retry_ms, reset_ms) if (retry_ms > 0 or reset_ms > 0) else 0
            duration = max(0, min(duration, MAX_COOLDOWN_MS))
            until = now + duration
            state["until"] = max(int(state.get("until") or 0), until)
            state["lastFailure"] = now
            state["strikes"] = strikes
            if challenge:
                reason = "CHALLENGE_REQUIRED"
            elif status in (401, 403):
                reason = "AUTH_REQUIRED"
            else:
                reason = "RATE_LIMITED"
            state["reason"] = reason
            state["warningId"] = uuid.uuid4().hex
            state["warningPending"] = True
            return {"until": state["until"], "reason": reason, "strikes": strikes,
                    "warningId": state["warningId"], "durationMs": duration}
        return self._with_state(action)

    def reset_for_tests(self) -> None:
        with self._lock:
            self.state_path.unlink(missing_ok=True)


class MetadataCache:
    """Bounded TTL cache for GET JSON responses kept strictly in memory."""

    def __init__(self, now: Callable[[], float] | None = None, ttl_seconds: float = 180.0,
                 max_entries: int = 128, max_bytes: int = 8 * 1024 * 1024):
        self._now = now or time.monotonic
        self.ttl_seconds = ttl_seconds
        self.max_entries = max_entries
        self.max_bytes = max_bytes
        self._entries: "dict[str, tuple[float, bytes]]" = {}
        self._lock = threading.RLock()
        self.hits = 0
        self.misses = 0

    @staticmethod
    def key(url: str, cookie_header: str = "", proxy: str = "") -> str:
        material = f"{url}\x00{cookie_header}\x00{proxy}".encode("utf-8")
        return hashlib.sha256(material).hexdigest()

    def get(self, key: str) -> Optional[bytes]:
        with self._lock:
            item = self._entries.get(key)
            if item is None:
                self.misses += 1
                return None
            expires, data = item
            if expires <= self._now():
                self._entries.pop(key, None)
                self.misses += 1
                return None
            self._entries.pop(key, None)
            self._entries[key] = (expires, data)
            self.hits += 1
            return data

    def put(self, key: str, body: bytes) -> None:
        if len(body) > self.max_bytes:
            return
        with self._lock:
            self._entries.pop(key, None)
            self._entries[key] = (self._now() + self.ttl_seconds, bytes(body))
            while len(self._entries) > self.max_entries or \
                    sum(len(value[1]) for value in self._entries.values()) > self.max_bytes:
                oldest = next(iter(self._entries), None)
                if oldest is None:
                    break
                self._entries.pop(oldest, None)

    def clear(self) -> None:
        with self._lock:
            self._entries.clear()

    def stats(self) -> dict:
        with self._lock:
            return {"entries": len(self._entries), "bytes": sum(len(v[1]) for v in self._entries.values()),
                    "hits": self.hits, "misses": self.misses, "ttlSeconds": self.ttl_seconds}


class GuardedHttp:
    """Requests-based guarded client for profile adapters.

    Redirect following is managed explicitly so every hop passes through the
    platform gate. Transport retries are disabled; callers may retry a single
    transient failure through ``request(..., retry_transient=True)``.
    """

    MAX_RESPONSE_BYTES = 8 * 1024 * 1024

    def __init__(self, platform: str, guard: PlatformRequestGuard, *,
                 proxy: str = "", headers: Optional[dict] = None,
                 kind_resolver: Callable[[str], Optional[str]] | None = None,
                 cache: Optional[MetadataCache] = None,
                 cancel_event: Optional[threading.Event] = None,
                 transport: Optional[Callable[..., requests.Response]] = None):
        self.platform = platform
        self.guard = guard
        self.proxy = proxy.strip()
        self.headers = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                                     "(KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36"}
        if headers:
            self.headers.update(headers)
        if platform == "x":
            self.kind_resolver = kind_resolver or x_host_kind
        elif platform == "pixiv":
            self.kind_resolver = kind_resolver or pixiv_host_kind
        else:
            self.kind_resolver = kind_resolver or (lambda _url: "api")
        self.cache = cache
        self.cancel_event = cancel_event
        self._transport = transport
        self.session = requests.Session()
        self.session.max_redirects = 0
        from requests.adapters import HTTPAdapter
        adapter = HTTPAdapter(max_retries=0)
        self.session.mount("http://", adapter)
        self.session.mount("https://", adapter)
        if self.proxy:
            normalized = self.proxy
            if normalized.lower().startswith(("socks5://", "socks://")):
                normalized = "socks5h://" + normalized.split("://", 1)[1]
            self.session.proxies.update({"http": normalized, "https": normalized})

    def close(self) -> None:
        try:
            self.session.close()
        except Exception:
            pass

    def _check_cancel(self) -> None:
        if self.cancel_event is not None and self.cancel_event.is_set():
            raise ProfileError("CANCELLED", "用户取消")

    def _inspect_response(self, response, lane: str, data: bytes | None = None) -> None:
        status = response.status_code
        headers = {str(k).lower(): str(v) for k, v in response.headers.items()}
        location = headers.get("location", "")
        login = 300 <= status < 400 and any(part in location for part in (
            "/login", "/i/flow/login", "/account/access", "/captcha", "/challenge"))
        retry_after = headers.get("retry-after")
        reset_at = headers.get("x-rate-limit-reset")
        blocked = False
        host = _host_of(getattr(response, "url", "") or "")
        anonymous_syndication = host == "syndication.twimg.com" or host.endswith(".syndication.twimg.com")
        account_auth_denied = lane == "api" and status in (401, 403) and not anonymous_syndication
        if status == 429 or login or account_auth_denied or (status == 503 and retry_after is not None):
            self.guard.block(401 if login else status, retry_after, False, reset_at)
            blocked = True
        elif lane == "api" and 200 <= status < 300 and headers.get("x-rate-limit-remaining") == "0":
            self.guard.block(429, retry_after, False, reset_at)
            blocked = True
        content_type = headers.get("content-type", "").lower()
        body = data if data is not None else b""
        if not blocked and lane == "api" and body and ("json" in content_type or "html" in content_type):
            text = body[:65536].decode("utf-8", "replace")
            codes = set()
            if "json" in content_type:
                try:
                    root = json.loads(text)
                    if isinstance(root, dict):
                        for error in root.get("errors") or []:
                            if isinstance(error, dict) and str(error.get("code", "")).isdigit():
                                codes.add(int(error["code"]))
                except Exception:
                    pass
            challenge = "html" in content_type and any(marker in text.lower() for marker in (
                "cf-chl-", "challenge-platform", "verify you are human", "complete a security check"))
            detected = 429 if 88 in codes else 401 if codes & {32, 64, 89, 326} else 0
            if challenge or detected:
                self.guard.block(detected, retry_after, challenge, reset_at)
                blocked = True
        if blocked:
            wait_ms, blocked_state = self.guard._reserve(lane)
            if blocked_state is not None:
                raise self.guard._cooldown_error(blocked_state, lane=lane)
            raise ProfileError("RATE_LIMITED", self.guard.cooldown_message(0, "RATE_LIMITED"), lane=lane)

    def request(self, method: str, url: str, *, headers: Optional[dict] = None,
                params: Optional[dict] = None, json_body: object = None,
                timeout: tuple[float, float] = (10.0, 25.0),
                max_bytes: int | None = None, allow_redirects: bool = False,
                retry_transient: bool = False, use_cache: bool = False):
        lane = self.kind_resolver(url)
        if lane is None:
            raise ProfileError("NO_MEDIA", "链接不属于当前平台的请求范围")
        max_size = max_bytes or self.MAX_RESPONSE_BYTES
        attempts = 2 if retry_transient else 1
        last_error: Optional[ProfileError] = None
        for attempt in range(attempts):
            self._check_cancel()
            self.guard.acquire(lane, self.cancel_event)
            current_url = url
            hops = 0
            request_headers = dict(self.headers)
            if headers:
                request_headers.update(headers)
            cookie_header = request_headers.pop("Cookie", "") or request_headers.pop("cookie", "")
            try:
                cache_key = None
                if use_cache and self.cache is not None and method.upper() == "GET" and \
                        self.platform == "pixiv" and urlsplit(current_url).path.startswith("/ajax/"):
                    cache_key = MetadataCache.key(current_url, cookie_header, self.proxy)
                    cached = self.cache.get(cache_key)
                    if cached is not None:
                        response = requests.Response()
                        response.status_code = 200
                        response._content = cached
                        response.headers["Content-Type"] = "application/json"
                        response.url = current_url
                        response.request = requests.Request(method, current_url).prepare()
                        return response
                while True:
                    self._check_cancel()
                    if hops > 0:
                        self.guard.acquire(lane, self.cancel_event)
                    headers_sent = dict(request_headers)
                    if cookie_header:
                        headers_sent["Cookie"] = cookie_header
                    if self._transport is not None:
                        response = self._transport(method, current_url, headers=headers_sent,
                                                   params=params if hops == 0 else None,
                                                   json=json_body if hops == 0 else None,
                                                   timeout=timeout, allow_redirects=False,
                                                   proxies=self.session.proxies or None)
                    else:
                        response = self.session.request(method, current_url, headers=headers_sent,
                                                        params=params if hops == 0 else None,
                                                        json=json_body if hops == 0 else None,
                                                        timeout=timeout, allow_redirects=False,
                                                        stream=True)
                    data = bytearray()
                    try:
                        if response.status_code not in (301, 302, 303, 307, 308):
                            for chunk in response.iter_content(65536):
                                self._check_cancel()
                                data.extend(chunk)
                                if len(data) > max_size:
                                    raise ProfileError("EXTRACTOR_CHANGED", "平台响应超过解析大小限制")
                    finally:
                        response.close()
                    body = bytes(data)
                    response._content = body
                    response.url = current_url
                    self._inspect_response(response, lane, body)
                    status = response.status_code
                    if allow_redirects and status in (301, 302, 303, 307, 308):
                        location = response.headers.get("Location")
                        if location:
                            from urllib.parse import urljoin
                            target = urljoin(current_url, location)
                            if self.kind_resolver(target) is None:
                                raise ProfileError("AUTH_REQUIRED", "平台跳转到了非预期站点，已停止请求")
                            current_url = target
                            hops += 1
                            if hops > 5:
                                raise ProfileError("NETWORK_ERROR", "页面跳转次数过多")
                            if method.upper() == "POST":
                                method = "GET"
                                json_body = None
                            continue
                    if cache_key is not None and status == 200 and "json" in response.headers.get("Content-Type", "").lower():
                        cache_control = response.headers.get("Cache-Control", "").lower()
                        vary = response.headers.get("Vary", "")
                        if "no-store" not in cache_control and vary != "*":
                            try:
                                parsed = json.loads(body.decode("utf-8"))
                                if isinstance(parsed, dict) and not parsed.get("error", True):
                                    self.cache.put(cache_key, body)
                            except Exception:
                                pass
                    return response
            except ProfileError as error:
                last_error = error
                if error.code == "CANCELLED" or error.code in ("AUTH_REQUIRED", "CHALLENGE_REQUIRED", "RATE_LIMITED"):
                    raise
                if attempt + 1 >= attempts:
                    raise
            except requests.RequestException as error:
                text = str(error).lower()
                code = "NETWORK_ERROR"
                if any(word in text for word in ("tunnel connection failed", "proxy", "socks")):
                    code = "PROXY_ERROR"
                last_error = ProfileError(code, "网络连接失败或请求超时")
                if attempt + 1 >= attempts:
                    raise last_error from error
            if attempt + 1 < attempts:
                time.sleep(0.5)
        raise last_error or ProfileError("NETWORK_ERROR", "网络请求失败")

    def get_json(self, url: str, *, headers: Optional[dict] = None, params: Optional[dict] = None,
                 timeout: tuple[float, float] = (10.0, 25.0), retry_transient: bool = False,
                 known_restricted: bool = False, use_cache: bool = False) -> dict:
        response = self.request("GET", url, headers=headers or {"Accept": "application/json"}, params=params,
                                timeout=timeout, retry_transient=retry_transient, use_cache=use_cache,
                                allow_redirects=True)
        status = response.status_code
        if status == 404 and known_restricted:
            raise ProfileError("AUTH_REQUIRED", "已确认作品存在，但当前会话未获准读取受限资源（HTTP 404）；请登录可查看该作品的账号后重试")
        if status in (404, 410):
            raise ProfileError("CONTENT_UNAVAILABLE", f"目标内容不可用（HTTP {status}）")
        if status in (401, 403):
            raise ProfileError("AUTH_REQUIRED", f"平台要求有效会话或权限（HTTP {status}）")
        if status == 429:
            raise ProfileError("RATE_LIMITED", "平台请求受限，请稍后重试")
        if status >= 400:
            raise ProfileError("NETWORK_ERROR", f"平台返回 HTTP {status}")
        try:
            payload = json.loads(response.content.decode("utf-8"))
        except (ValueError, UnicodeError) as error:
            raise ProfileError("EXTRACTOR_CHANGED", "平台响应不是有效 JSON") from error
        if not isinstance(payload, dict):
            raise ProfileError("EXTRACTOR_CHANGED", "平台响应结构无效")
        if payload.get("error") is True:
            message = str(payload.get("message") or "Pixiv 返回错误")[:180]
            raise ProfileError("CONTENT_UNAVAILABLE", message)
        return payload

    def get_bytes(self, url: str, *, headers: Optional[dict] = None,
                  timeout: tuple[float, float] = (10.0, 25.0), retry_transient: bool = True) -> bytes:
        response = self.request("GET", url, headers=headers, timeout=timeout,
                                retry_transient=retry_transient, allow_redirects=True)
        if response.status_code in (401, 403):
            raise ProfileError("AUTH_REQUIRED", f"平台要求有效会话或权限（HTTP {response.status_code}）")
        if response.status_code == 429:
            raise ProfileError("RATE_LIMITED", "平台请求受限，请稍后重试")
        if response.status_code >= 400:
            raise ProfileError("CONTENT_UNAVAILABLE" if response.status_code in (404, 410) else "NETWORK_ERROR",
                               f"平台返回 HTTP {response.status_code}")
        return response.content


class GuardRegistry:
    """Process-wide lazy registry; tests may replace the state directory."""

    def __init__(self):
        self._lock = threading.RLock()
        self._guards: Dict[str, PlatformRequestGuard] = {}
        self._cache = MetadataCache()

    def directory(self) -> Path:
        state_dir = os.environ.get("OMNI_STATE_DIR")
        base = Path(state_dir) if state_dir else (Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "OmniDownloader")
        path = base / "request_guards"
        path.mkdir(parents=True, exist_ok=True)
        return path

    def guard(self, platform: str) -> PlatformRequestGuard:
        key = platform.strip().lower()
        if key in ("x", "twitter", "x (twitter)"):
            key = "x"
        elif key == "pixiv":
            key = "pixiv"
        else:
            raise ValueError("不支持的请求保护平台")
        with self._lock:
            current = self._guards.get(key)
            directory = self.directory()
            if current is not None and current.directory == directory:
                return current
            policy = X_POLICY if key == "x" else PIXIV_POLICY
            fresh = PlatformRequestGuard(directory, policy)
            self._guards[key] = fresh
            return fresh

    @property
    def metadata_cache(self) -> MetadataCache:
        return self._cache

    def statuses(self) -> list[dict]:
        return [self.guard("x").status(), self.guard("pixiv").status()]

    def reset(self) -> None:
        with self._lock:
            self._guards.clear()
            self._cache.clear()


guard_registry = GuardRegistry()
