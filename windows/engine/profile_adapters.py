"""Network adapters for unified profile parsing.

X uses the same pinned gallery-dl extractor and one-page parser contract as the
Android client, wrapped in the shared X request guard. Pixiv uses guarded JSON
requests with strict identity validation and bounded pair concurrency for page
metadata. Both adapters return plain ImagePost models consumed by the profile
service and existing image download pipeline.
"""
from __future__ import annotations

import asyncio
import http.cookiejar
import json
import re
import threading
import time
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence
from urllib.parse import quote, urlsplit

from core.profile_models import ImagePost, ProfileError
from engine.profile_inputs import (
    PLATFORM_PIXIV,
    PLATFORM_X,
    merge_pixiv_artwork,
    pixiv_artist_index,
    pixiv_artist_resources,
    x_profile_page_parse,
)
from engine.request_guard import GuardedHttp, MetadataCache, PlatformRequestGuard, x_host_kind

_GALLERY_LOCK = threading.Lock()


def _load_cookie_jar(cookie_file: Optional[str]) -> Optional[http.cookiejar.MozillaCookieJar]:
    if not cookie_file:
        return None
    jar = http.cookiejar.MozillaCookieJar()
    try:
        jar.load(cookie_file, ignore_discard=True, ignore_expires=True)
    except (OSError, http.cookiejar.LoadError, ValueError):
        raise ProfileError("COOKIE_INVALID", "会话文件无法读取，请重新登录或导入 Cookie") from None
    return jar


def _x_cookies(cookie_file: Optional[str]) -> Dict[str, str]:
    cookies: Dict[str, str] = {}
    if cookie_file:
        jar = _load_cookie_jar(cookie_file)
        assert jar is not None
        for row in jar:
            if row.domain.lstrip(".") in ("twitter.com", "x.com") and row.path == "/" and \
                    row.name in ("auth_token", "ct0"):
                cookies[row.name] = row.value
        if not cookies.get("auth_token"):
            raise ProfileError("AUTH_REQUIRED", "已导入的 X Cookie 未包含有效登录会话，请更新账号中的 X Cookie")
    return cookies


def _pixiv_cookie_header(cookie_file: Optional[str]) -> str:
    if not cookie_file:
        return ""
    jar = _load_cookie_jar(cookie_file)
    assert jar is not None
    now = time.time()
    values: List[str] = []
    for row in jar:
        domain = row.domain.lstrip(".").lower()
        if not (domain == "pixiv.net" or domain.endswith(".pixiv.net")):
            continue
        if row.expires and row.expires < now:
            continue
        if row.secure and False:
            continue
        values.append(f"{row.name}={row.value}")
    return "; ".join(values)


def _x_raise_blocked(guard: PlatformRequestGuard, lane: str) -> None:
    _, blocked = guard._reserve(lane)
    if blocked is not None:
        raise guard._cooldown_error(blocked, lane=lane)
    raise ProfileError("RATE_LIMITED", guard.cooldown_message(0, "RATE_LIMITED"), lane=lane)


def _inspect_x_response(guard: PlatformRequestGuard, response: Any, lane: str = "api") -> None:
    status = int(getattr(response, "status_code", 0))
    headers = {str(k).lower(): str(v) for k, v in dict(getattr(response, "headers", {}) or {}).items()}
    location = headers.get("location", "")
    login = 300 <= status < 400 and any(part in location for part in ("/i/flow/login", "/account/access"))
    retry_after = headers.get("retry-after")
    reset_at = headers.get("x-rate-limit-reset")
    blocked = False
    if status == 429 or (lane == "api" and status in (401, 403)) or login or (status == 503 and retry_after is not None):
        guard.block(401 if login else status, retry_after, False, reset_at)
        blocked = True
    elif lane == "api" and 200 <= status < 300 and headers.get("x-rate-limit-remaining") == "0":
        guard.block(429, retry_after, False, reset_at)
        blocked = True
    if not blocked and lane == "api":
        content_type = headers.get("content-type", "").lower()
        if "json" in content_type or "html" in content_type:
            try:
                raw = bytes(response.content)[:65536]
                text = raw.decode("utf-8", "replace")
            except Exception:
                text = ""
            codes = set()
            if "json" in content_type and text:
                try:
                    root = json.loads(text)
                    if isinstance(root, dict):
                        for item in root.get("errors") or []:
                            if isinstance(item, dict) and str(item.get("code", "")).isdigit():
                                codes.add(int(item["code"]))
                except Exception:
                    pass
            challenge = "html" in content_type and any(marker in text.lower() for marker in (
                "cf-chl-", "challenge-platform", "verify you are human", "complete a security check"))
            detected = 429 if 88 in codes else 401 if codes & {32, 64, 89, 326} else 0
            if challenge or detected:
                guard.block(detected, retry_after, challenge, reset_at)
                blocked = True
    if blocked:
        _x_raise_blocked(guard, lane)


def _bounded_x_response(guard: PlatformRequestGuard, response: Any, *, graphql: bool, has_auth_token: bool,
                        lane: str = "api") -> None:
    _inspect_x_response(guard, response, lane)
    status = int(getattr(response, "status_code", 0))
    if status in (404, 410) and graphql:
        if not has_auth_token:
            raise ProfileError("AUTH_REQUIRED", "X 主页分页需要有效会话，请在设置中登录 X 或更新 X Cookie 后重试")
        raise ProfileError("EXTRACTOR_CHANGED", "X 主页接口内容不可用，未将该结果视为空页面")
    if status == 429:
        raise ProfileError("RATE_LIMITED", "X 平台请求受限，请稍后重试")
    if status in (401, 403):
        raise ProfileError("AUTH_REQUIRED", "X 要求有效会话或人工验证")
    if status in (404, 410):
        raise ProfileError("CONTENT_UNAVAILABLE", "目标内容不可用")
    if status >= 400:
        raise ProfileError("NETWORK_ERROR", f"X 平台返回 HTTP {status}")
    try:
        size = len(response.content)
    except Exception:
        size = 0
    if size > 12 * 1024 * 1024:
        raise ProfileError("EXTRACTOR_CHANGED", "主页分页响应过大")


def fetch_x_profile_page(handle: str, *, cursor: str = "", expected_user: str = "",
                         cookie_file: Optional[str] = None, proxy: str = "",
                         guard: Optional[PlatformRequestGuard] = None,
                         cancel_event: Optional[threading.Event] = None) -> ImagePost:
    """Fetch one confirmed page of an X profile's photo timeline."""
    if not handle or not re.fullmatch(r"[A-Za-z0-9_]{1,15}", handle):
        raise ProfileError("NO_MEDIA", "需要有效的 X 用户主页链接")
    if len(cursor or "") > 4096 or (expected_user and not re.fullmatch(r"[0-9]+", expected_user)):
        raise ProfileError("MEDIA_ID_MISMATCH", "主页分页参数无效")
    if guard is None:
        raise ProfileError("ENGINE_UNAVAILABLE", "X 请求保护尚未初始化")
    cookies = _x_cookies(cookie_file)
    try:
        from gallery_dl import config, extractor, exception
    except ImportError:
        raise ProfileError("ENGINE_UNAVAILABLE", "缺少 gallery-dl 解析组件，无法读取 X 主页") from None

    with _GALLERY_LOCK:
        config.clear()
        config.set(("cache",), "file", ":memory:")
        options = {
            "cookies": cookies, "cookies-update": False, "proxy": proxy or None,
            "timeout": 20, "retries": 0, "ratelimit": "abort", "input": False,
            "videos": False, "previews": False, "cards": False, "articles": False,
            "retweets": False, "quoted": False, "ads": False, "limit": 50,
        }
        for key, value in options.items():
            config.set(("extractor", "twitter"), key, value)
        engine = extractor.find(f"https://x.com/{handle}/media?filter=photos")
        if engine is None:
            raise ProfileError("ENGINE_UNAVAILABLE", "gallery-dl 未找到 X 主页提取器")
        calls = 0
        try:
            engine.initialize()
            try:
                type(engine.api).client_transaction = None
            except Exception:
                pass
            request = engine.request

            def bounded_request(*args, **kwargs):
                nonlocal calls
                if cancel_event is not None and cancel_event.is_set():
                    raise ProfileError("CANCELLED", "用户取消")
                calls += 1
                if calls > 8:
                    raise ProfileError("NETWORK_ERROR", "主页分页超过预期请求数量，已停止本次解析")
                guard.acquire("api", cancel_event)
                response = request(*args, **kwargs)
                url_text = str(args[0] if args else kwargs.get("url", ""))
                try:
                    _bounded_x_response(guard, response, graphql="/graphql/" in url_text,
                                        has_auth_token=bool(cookies.get("auth_token")))
                except BaseException:
                    try:
                        response.close()
                    except Exception:
                        pass
                    raise
                return response

            engine.request = bounded_request
            user = engine.api.user_by_screen_name(handle)
            if not isinstance(user, dict):
                raise ProfileError("EXTRACTOR_CHANGED", "X 未返回用户信息")
            if user.get("__typename") in ("UserUnavailable", "UserTombstone"):
                raise ProfileError("CONTENT_UNAVAILABLE", "该 X 用户已不可用或当前会话无权访问")
            identifier = str(user.get("rest_id") or "")
            actual = str(((user.get("core") or {}).get("screen_name") if isinstance(user.get("core"), dict) else "")
                         or ((user.get("legacy") or {}).get("screen_name") if isinstance(user.get("legacy"), dict) else ""))
            if not re.fullmatch(r"[0-9]+", identifier) or actual.lower() != handle.lower() or \
                    (expected_user and identifier != expected_user):
                raise ProfileError("MEDIA_ID_MISMATCH", "主页用户身份与请求不一致，请重新解析")
            try:
                engine.api._user_id = lambda value: identifier
            except Exception:
                pass

            def one_page(endpoint, variables, **kwargs):
                if cursor:
                    variables["cursor"] = cursor
                params = {
                    "variables": json.dumps(variables),
                    "features": json.dumps(engine.api.features_pagination),
                    "fieldToggles": json.dumps(engine.api.field_toggles),
                }
                return engine.api._call(endpoint, params)

            try:
                engine.api._pagination_tweets = one_page
            except Exception:
                pass
            raw_page = engine.api.user_media_photos(handle)
            page = x_profile_page_parse(raw_page, handle, identifier, cursor)
            if not page.avatar_url:
                avatar = ""
                legacy = user.get("legacy") if isinstance(user.get("legacy"), dict) else {}
                avatar = str(legacy.get("profile_image_url_https") or "")
                if not avatar and isinstance(user.get("avatar"), dict):
                    avatar = str(user["avatar"].get("image_url") or "")
                if avatar.startswith("https://pbs.twimg.com/"):
                    page.avatar_url = avatar
            display = str(((user.get("core") or {}).get("name") if isinstance(user.get("core"), dict) else "")
                          or ((user.get("legacy") or {}).get("name") if isinstance(user.get("legacy"), dict) else ""))
            if display:
                page.extra["displayName"] = display
            return page
        except ProfileError:
            raise
        except Exception as error:
            # Authentication exceptions from gallery-dl use specific classes.
            names = {cls.__name__ for cls in type(error).__mro__}
            if any(name in names for name in ("AuthRequired", "AuthenticationError", "AuthorizationError")):
                raise ProfileError("AUTH_REQUIRED", "X 主页解析需要有效会话，请在设置中登录 X 或更新 X Cookie 后重试") from None
            text = str(error).lower()
            if "guard" in text and ("rate" in text or "429" in text):
                raise ProfileError("RATE_LIMITED", "X 平台请求受限，请稍后重试") from None
            if any(word in text for word in ("rate limit", "429")):
                raise ProfileError("RATE_LIMITED", "X 平台请求受限，请稍后重试") from None
            if any(word in text for word in ("login", "authenticat", "not authorized", "403", "401")):
                raise ProfileError("AUTH_REQUIRED", "X 主页解析需要有效会话，请在设置中登录 X 或更新 X Cookie 后重试") from None
            import requests
            if isinstance(error, requests.RequestException):
                raise ProfileError("NETWORK_ERROR", "X 主页请求网络连接失败或超时") from None
            raise ProfileError("EXTRACTOR_CHANGED", "X 主页暂时无法读取，请更新会话或稍后重试") from None
        finally:
            session = getattr(engine, "session", None)
            if session is not None:
                try:
                    session.close()
                except Exception:
                    pass


class PixivArtistClient:
    """Small guarded client for Pixiv profile/artwork metadata."""

    BASE = "https://www.pixiv.net"

    def __init__(self, user_id: str, *, cookie_file: Optional[str] = None, proxy: str = "",
                 guard: PlatformRequestGuard, cancel_event: Optional[threading.Event] = None,
                 cache: Optional[MetadataCache] = None, transport=None):
        self.user_id = user_id
        self.cookie_header = _pixiv_cookie_header(cookie_file)
        self.http = GuardedHttp(
            "pixiv", guard, proxy=proxy,
            headers={
                "Referer": f"https://www.pixiv.net/users/{user_id}",
                "Accept": "application/json",
                "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                              "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
            },
            cache=cache, cancel_event=cancel_event, transport=transport,
        )

    def close(self) -> None:
        self.http.close()

    def get(self, path: str, *, restricted: bool = False, retry: bool = True) -> dict:
        headers: Dict[str, str] = {}
        if self.cookie_header:
            headers["Cookie"] = self.cookie_header
        return self.http.get_json(self.BASE + path, headers=headers, retry_transient=retry,
                                  known_restricted=restricted, use_cache=True,
                                  timeout=(15.0, 25.0))

    def request_json(self, path: str, *, restricted: bool = False, retry: bool = True) -> dict:
        body = self.get(path, restricted=restricted, retry=retry)
        return body

    def profile_and_index(self) -> ImagePost:
        profile_root = self.get(f"/ajax/user/{self.user_id}?full=1&lang=zh")
        profile = profile_root.get("body")
        if not isinstance(profile, dict):
            raise ProfileError("EXTRACTOR_CHANGED", "画师信息无效")
        if str(profile.get("userId") or "") != self.user_id:
            raise ProfileError("MEDIA_ID_MISMATCH", "返回了其他画师")
        index_root = self.get(f"/ajax/user/{self.user_id}/profile/all?lang=zh")
        index_body = index_root.get("body")
        ids = pixiv_artist_index(index_body if isinstance(index_body, dict) else {})
        name = str(profile.get("name") or "").strip()
        return ImagePost(
            platform=PLATFORM_PIXIV,
            url=f"https://www.pixiv.net/users/{self.user_id}",
            contentId=f"pixiv-user-{self.user_id}",
            title=f"{name or ('Pixiv ' + self.user_id)} 的作品",
            author=name,
            avatar_url=str(profile.get("imageBig") or profile.get("image") or ""),
            description=str(profile.get("comment") or "")[:500],
            route="pixiv_artist",
            artistUserId=self.user_id,
            artistArtworkIds=ids,
            artistOffset=0,
            artistComplete=len(ids) == 0,
        )

    def works_batch(self, ids: Sequence[str]) -> List[dict]:
        if not ids:
            return []
        query = "&".join(f"ids%5B%5D={quote(str(item))}" for item in ids)
        response = self.get(f"/ajax/user/{self.user_id}/profile/illusts?{query}"
                            f"&work_category=illustManga&is_first_page=0&lang=zh")
        body = response.get("body")
        works = body.get("works") if isinstance(body, dict) else None
        if not isinstance(works, dict):
            raise ProfileError("EXTRACTOR_CHANGED", "画师作品列表缺失")
        return [(str(item), works.get(str(item))) for item in ids]

    def load_work_resources(self, artwork_id: str, work: Any) -> List:
        if not isinstance(work, dict):
            raise ProfileError("CONTENT_UNAVAILABLE", f"作品 {artwork_id} 未返回，解析尚未完成")
        if str(work.get("id") or "") != artwork_id or str(work.get("userId") or "") != self.user_id:
            raise ProfileError("MEDIA_ID_MISMATCH", "返回了其他画师作品")
        try:
            illust_type = int(work.get("illustType", -1))
        except (TypeError, ValueError):
            illust_type = -1
        try:
            restricted = int(work.get("xRestrict") or 0) > 0
        except (TypeError, ValueError):
            restricted = False
        endpoint = "ugoira_meta" if illust_type == 2 else "pages"
        root = self.get(f"/ajax/illust/{artwork_id}/{endpoint}?lang=zh", restricted=restricted)
        body = root.get("body")
        if body is None:
            raise ProfileError("EXTRACTOR_CHANGED", "Pixiv 响应缺少正文")
        return pixiv_artist_resources(artwork_id, self.user_id, work, body)


async def fetch_pixiv_works_pair(client: PixivArtistClient, summary: List[tuple[str, Any]]) -> List[tuple[str, List]]:
    """Fetch pages/ugoira metadata for up to two works concurrently, preserving order."""
    if not summary:
        return []
    async def one(item):
        artwork_id, work = item
        return artwork_id, await asyncio.to_thread(client.load_work_resources, artwork_id, work)
    results = await asyncio.gather(*(one(item) for item in summary))
    return list(results)
