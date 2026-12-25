"""声明式 JSON 提取器执行引擎（三端语义一致，接入统一 Host HTTP Broker 与正则回溯保护）。"""

from __future__ import annotations

import json
import re
import time
from typing import Any, Callable, Optional
from urllib.parse import quote, urlsplit

from .errors import sanitize
from .http_broker import (
    DEFAULT_UA,
    MAX_RESPONSE_BYTES,
    HostHttpBroker,
    assert_public_http_url,
    get_default_http_broker,
)
from .security import (
    MAX_REGEX_SCAN_CHARS,
    CancelToken,
    ExecutionDeadline,
    assert_plugin_authorized,
    assert_safe_regex,
    host_matches_domain,
)


def _get_dot_path(data: Any, path: str) -> Any:
    if not path:
        return None
    cur = data
    for part in path.split("."):
        if cur is None:
            return None
        if isinstance(cur, list):
            try:
                cur = cur[int(part)]
            except (ValueError, IndexError):
                return None
        elif isinstance(cur, dict):
            cur = cur.get(part)
        else:
            return None
    return cur


def _first_regex(text: str, pattern: str) -> str:
    if not pattern:
        return ""
    safe_pat = assert_safe_regex(pattern, field_name="declarative.regex")
    m = re.search(safe_pat, text[:MAX_REGEX_SCAN_CHARS], re.IGNORECASE | re.DOTALL)
    if not m:
        return ""
    return (m.group(1) if m.groups() else m.group(0)).strip()


def _render_template(template: str, ctx: dict[str, Any]) -> str:
    url = str(ctx.get("url") or "")
    return (
        template.replace("{url}", url)
        .replace("{encodedUrl}", quote(url, safe=""))
        .replace("{contentId}", str(ctx.get("contentId") or ""))
        .replace("{platform}", str(ctx.get("platform") or ""))
    )


def _guess_ext(url: str, default_ext: str = "mp4") -> str:
    path = urlsplit(url).path.lower()
    for ext in ("m3u8", "webm", "mp4", "mov", "m4v", "gif", "mp3", "m4a", "flac", "opus"):
        if path.endswith("." + ext):
            return ext
    return default_ext


def _legacy_cookie_resolver(origin_url: str, cookie_header: str, *, allow_private: bool) -> Optional[Callable[[str, str], str]]:
    """兼容旧调用签名：仅当目标跳与初始 URL 同域且使用 HTTPS（或测试 allow_private）时返回，禁止跨域泄露。"""
    if not cookie_header:
        return None
    origin_host = (urlsplit(origin_url).hostname or "").lower()

    def _resolve(_platform: str, target_url: str) -> str:
        parsed = urlsplit(target_url)
        if not allow_private and parsed.scheme != "https":
            return ""
        target_host = (parsed.hostname or "").lower()
        if origin_host and target_host and host_matches_domain(target_host, origin_host):
            return cookie_header
        return ""

    return _resolve


def run_declarative_plugin(
    plugin: dict[str, Any],
    *,
    url: str,
    platform: str,
    capability: str,
    content_id: str = "",
    proxy: str = "",
    cookie_header: str = "",
    cookie_resolver: Optional[Callable[[str, str], str]] = None,
    timeout_sec: float = 15.0,
    deadline: Optional[ExecutionDeadline] = None,
    cancel_token: Optional[CancelToken] = None,
    allow_private: bool = False,
    http_broker: Optional[HostHttpBroker] = None,
    http_get: Optional[Callable[..., Any]] = None,
) -> Optional[dict[str, Any]]:
    """执行声明式插件，返回标准化视频或图文结果；未命中时返回 None。"""
    assert_plugin_authorized(plugin)
    eff_deadline = deadline or ExecutionDeadline(int(max(0.5, timeout_sec) * 1000))
    eff_deadline.check(cancel_token, label=f"plugin:{plugin.get('id')}")

    decl = plugin.get("declarative") or {}
    mode = str(decl.get("mode") or "direct_url").lower()
    config = plugin.get("config") or {}
    default_ext = str(decl.get("defaultExt") or "mp4")

    if mode == "direct_url":
        if capability not in ("extractVideo", "extractAudio"):
            return None
        assert_public_http_url(url, allow_private=allow_private)
        ext = _guess_ext(url, default_ext)
        name_part = urlsplit(url).path.rsplit("/", 1)[-1] or "media"
        prefix = str(config.get("defaultTitlePrefix") or "").strip()
        title = f"{prefix} · {name_part}" if prefix else name_part
        headers = dict(decl.get("headers") or {})
        if config.get("customReferer"):
            headers["Referer"] = str(config["customReferer"])
        is_audio = capability == "extractAudio" or ext in ("mp3", "m4a", "flac", "opus", "wav", "ogg", "aac")
        return {
            "kind": "audio" if is_audio else "video",
            "title": title[:240],
            "author": str(plugin.get("name") or ""),
            "thumbnailUrl": "",
            "platform": platform or "网络视频",
            "url": url,
            "duration": 0,
            "formats": [
                {
                    "formatId": f"plugin-{plugin['id']}-direct",
                    "qualityLabel": "直链音频" if is_audio else "直链原画",
                    "ext": ext,
                    "url": url,
                    "hasAudio": ext != "gif",
                    "hasVideo": not is_audio,
                    "httpHeaders": headers,
                }
            ],
            "pluginId": plugin["id"],
        }

    ctx = {"url": url, "platform": platform, "contentId": content_id}
    req_url = _render_template(str(decl.get("requestUrl") or "{url}"), ctx)
    headers: dict[str, str] = {}
    for k, v in (decl.get("headers") or {}).items():
        headers[str(k)] = _render_template(str(v), ctx)
    method = str(decl.get("method") or "GET").upper()

    eff_resolver = cookie_resolver or _legacy_cookie_resolver(url, cookie_header, allow_private=allow_private)
    broker = http_broker or get_default_http_broker()

    def _compat_transport(m: str, u: str, h: dict[str, str], _body: Any, rem: float) -> dict[str, Any]:
        assert http_get is not None
        status_code, text = http_get(u, method=m, headers=h, timeout=rem)
        return {"status": int(status_code), "url": u, "headers": {}, "body": str(text or "")}

    resp = broker.request(
        plugin=plugin,
        url=req_url,
        method=method,
        headers=headers,
        platform=platform,
        proxy=proxy,
        cookie_resolver=eff_resolver,
        deadline=eff_deadline,
        cancel_token=cancel_token,
        allow_private=allow_private,
        transport=_compat_transport if http_get is not None else None,
    )
    resp_status = int(resp["status"])
    resp_text = str(resp["body"])

    if resp_status >= 400:
        raise RuntimeError(f"[PLUGIN_ERROR] 声明式插件请求失败 HTTP {resp_status}: {sanitize(req_url)}")

    eff_deadline.check(cancel_token, label=f"plugin:{plugin.get('id')}")

    if mode == "http_json":
        payload = json.loads(resp_text)
        title = str(_get_dot_path(payload, str(decl.get("titlePath") or "")) or url)[:240]
        author = str(_get_dot_path(payload, str(decl.get("authorPath") or "")) or "")
        thumb = str(_get_dot_path(payload, str(decl.get("thumbnailPath") or "")) or "")

        if capability in ("extractImages", "extractProfile"):
            raw_imgs = _get_dot_path(payload, str(decl.get("imagesPath") or ""))
            if not isinstance(raw_imgs, list) or not raw_imgs:
                return None
            resources = []
            for idx, item in enumerate(raw_imgs[:200]):
                src = str(item.get("url") if isinstance(item, dict) else item or "").strip()
                if src.startswith(("http://", "https://")):
                    resources.append({
                        "id": f"p{idx + 1}",
                        "url": src,
                        "previewUrl": str(item.get("previewUrl") if isinstance(item, dict) else src) or src,
                        "watermark": "original",
                    })
            if not resources:
                return None
            return {
                "kind": "images",
                "platform": platform or "网络视频",
                "url": url,
                "contentId": content_id or f"decl-{int(time.time())}",
                "title": title,
                "author": author,
                "resources": resources,
                "route": f"plugin:{plugin['id']}",
                "resolvedAt": int(time.time() * 1000),
                "pluginId": plugin["id"],
            }

        media_url = str(_get_dot_path(payload, str(decl.get("mediaUrlPath") or "")) or "").strip()
        if not media_url.startswith(("http://", "https://")):
            return None
        ext = _guess_ext(media_url, default_ext)
        is_audio = capability == "extractAudio" or ext in ("mp3", "m4a", "flac", "opus", "wav", "ogg", "aac")
        return {
            "kind": "audio" if is_audio else "video",
            "title": title,
            "author": author,
            "thumbnailUrl": thumb,
            "platform": platform or "网络视频",
            "url": url,
            "duration": 0,
            "formats": [
                {
                    "formatId": f"plugin-{plugin['id']}-json",
                    "qualityLabel": "插件音频" if is_audio else "插件解析",
                    "ext": ext,
                    "url": media_url,
                    "hasAudio": ext != "gif",
                    "hasVideo": not is_audio,
                    "httpHeaders": dict(decl.get("headers") or {}),
                }
            ],
            "pluginId": plugin["id"],
        }

    # mode == "http_html"
    title = (_first_regex(resp_text, str(decl.get("titleRegex") or "")) or url)[:240]
    author = _first_regex(resp_text, str(decl.get("authorRegex") or ""))
    thumb = _first_regex(resp_text, str(decl.get("thumbnailRegex") or ""))

    if capability in ("extractImages", "extractProfile"):
        img_pat = assert_safe_regex(str(decl.get("imageUrlRegex") or "").strip(), field_name="declarative.imageUrlRegex")
        if not img_pat:
            return None
        matches = re.findall(img_pat, resp_text[:MAX_REGEX_SCAN_CHARS], re.IGNORECASE)
        seen: set[str] = set()
        resources = []
        for idx, m in enumerate(matches[:200]):
            src = (m[0] if isinstance(m, tuple) else m).strip()
            if src.startswith(("http://", "https://")) and src not in seen:
                seen.add(src)
                resources.append({"id": f"p{idx + 1}", "url": src, "previewUrl": src, "watermark": "original"})
        if not resources:
            return None
        return {
            "kind": "images",
            "platform": platform or "网络视频",
            "url": url,
            "contentId": content_id or f"decl-{int(time.time())}",
            "title": title,
            "author": author,
            "resources": resources,
            "route": f"plugin:{plugin['id']}",
            "resolvedAt": int(time.time() * 1000),
            "pluginId": plugin["id"],
        }

    media_url = _first_regex(resp_text, str(decl.get("mediaUrlRegex") or ""))
    if not media_url.startswith(("http://", "https://")):
        return None
    ext = _guess_ext(media_url, default_ext)
    is_audio = capability == "extractAudio" or ext in ("mp3", "m4a", "flac", "opus", "wav", "ogg", "aac")
    return {
        "kind": "audio" if is_audio else "video",
        "title": title,
        "author": author,
        "thumbnailUrl": thumb,
        "platform": platform or "网络视频",
        "url": url,
        "duration": 0,
        "formats": [
            {
                "formatId": f"plugin-{plugin['id']}-html",
                "qualityLabel": "插件音频" if is_audio else "插件解析",
                "ext": ext,
                "url": media_url,
                "hasAudio": ext != "gif",
                "hasVideo": not is_audio,
                "httpHeaders": dict(decl.get("headers") or {}),
            }
        ],
        "pluginId": plugin["id"],
    }
