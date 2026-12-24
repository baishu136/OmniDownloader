"""声明式 JSON 提取器执行引擎（三端语义一致，带 SSRF 防护与凭据隔离）。"""

from __future__ import annotations

import ipaddress
import json
import re
import socket
import time
from typing import Any, Callable, Optional
from urllib.parse import quote, urlsplit

import requests

from .errors import sanitize

MAX_RESPONSE_BYTES = 4 * 1024 * 1024
DEFAULT_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)


def assert_public_http_url(url: str, *, allow_private: bool = False) -> str:
    """阻止非 HTTP(S) 协议及私网/回环 SSRF 探测。"""
    parsed = urlsplit(str(url or "").strip())
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise ValueError("[INVALID_INPUT] 仅支持有效的 HTTP/HTTPS 链接")
    if allow_private:
        return url
    host = parsed.hostname.strip().lower().rstrip(".")
    if host in ("localhost", "localhost.localdomain") or host.endswith(".local"):
        raise ValueError("[ACCESS_DENIED] 插件禁止访问本地或内网地址")
    try:
        ip = ipaddress.ip_address(host)
        if ip.is_private or ip.is_loopback or ip.is_link_local or ip.is_reserved or ip.is_multicast:
            raise ValueError("[ACCESS_DENIED] 插件禁止访问私网 IP")
        return url
    except ValueError as err:
        if "[ACCESS_DENIED]" in str(err):
            raise
    try:
        infos = socket.getaddrinfo(host, parsed.port or (443 if parsed.scheme == "https" else 80), type=socket.SOCK_STREAM)
        for info in infos:
            ip_str = info[4][0]
            ip = ipaddress.ip_address(ip_str)
            if ip.is_private or ip.is_loopback or ip.is_link_local or ip.is_reserved or ip.is_multicast:
                raise ValueError("[ACCESS_DENIED] 插件目标域名解析到私网地址")
    except ValueError:
        raise
    except OSError:
        # 代理场景下本地 DNS 可能不可达，交由外层 HTTP 代理处理
        pass
    return url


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
    m = re.search(pattern, text, re.IGNORECASE | re.DOTALL)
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


def run_declarative_plugin(
    plugin: dict[str, Any],
    *,
    url: str,
    platform: str,
    capability: str,
    content_id: str = "",
    proxy: str = "",
    cookie_header: str = "",
    timeout_sec: float = 15.0,
    allow_private: bool = False,
    http_get: Optional[Callable[..., Any]] = None,
) -> Optional[dict[str, Any]]:
    """执行声明式插件，返回标准化视频或图文结果；未命中时返回 None。"""
    decl = plugin.get("declarative") or {}
    mode = str(decl.get("mode") or "direct_url").lower()
    config = plugin.get("config") or {}
    default_ext = str(decl.get("defaultExt") or "mp4")

    if mode == "direct_url":
        if capability != "extractVideo":
            return None
        assert_public_http_url(url, allow_private=allow_private)
        ext = _guess_ext(url, default_ext)
        name_part = urlsplit(url).path.rsplit("/", 1)[-1] or "media"
        prefix = str(config.get("defaultTitlePrefix") or "").strip()
        title = f"{prefix} · {name_part}" if prefix else name_part
        headers = dict(decl.get("headers") or {})
        if config.get("customReferer"):
            headers["Referer"] = str(config["customReferer"])
        return {
            "kind": "video",
            "title": title[:240],
            "author": str(plugin.get("name") or ""),
            "thumbnailUrl": "",
            "platform": platform or "网络视频",
            "url": url,
            "duration": 0,
            "formats": [
                {
                    "formatId": f"plugin-{plugin['id']}-direct",
                    "qualityLabel": "直链原画",
                    "ext": ext,
                    "url": url,
                    "hasAudio": ext != "gif",
                    "hasVideo": True,
                    "httpHeaders": headers,
                }
            ],
            "pluginId": plugin["id"],
        }

    ctx = {"url": url, "platform": platform, "contentId": content_id}
    req_url = _render_template(str(decl.get("requestUrl") or "{url}"), ctx)
    assert_public_http_url(req_url, allow_private=allow_private)

    headers = {"User-Agent": DEFAULT_UA}
    for k, v in (decl.get("headers") or {}).items():
        headers[str(k)] = _render_template(str(v), ctx)
    if cookie_header:
        headers["Cookie"] = cookie_header

    method = str(decl.get("method") or "GET").upper()
    if http_get is not None:
        resp_status, resp_text = http_get(req_url, method=method, headers=headers, timeout=timeout_sec)
    else:
        sess = requests.Session()
        sess.trust_env = False
        if proxy:
            sess.proxies = {"http": proxy, "https": proxy}
        try:
            res = sess.request(method, req_url, headers=headers, timeout=(min(10.0, timeout_sec), timeout_sec), stream=True)
            resp_status = res.status_code
            chunks = bytearray()
            for chunk in res.iter_content(65536):
                chunks.extend(chunk)
                if len(chunks) > MAX_RESPONSE_BYTES:
                    raise ValueError("[PLUGIN_ERROR] 声明式插件响应体超过 4MB 限制")
            resp_text = chunks.decode(res.encoding or "utf-8", errors="replace")
        finally:
            sess.close()

    if resp_status >= 400:
        raise RuntimeError(f"[PLUGIN_ERROR] 声明式插件请求失败 HTTP {resp_status}: {sanitize(req_url)}")

    if mode == "http_json":
        payload = json.loads(resp_text)
        title = str(_get_dot_path(payload, str(decl.get("titlePath") or "")) or url)[:240]
        author = str(_get_dot_path(payload, str(decl.get("authorPath") or "")) or "")
        thumb = str(_get_dot_path(payload, str(decl.get("thumbnailPath") or "")) or "")

        if capability == "extractImages":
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
        return {
            "kind": "video",
            "title": title,
            "author": author,
            "thumbnailUrl": thumb,
            "platform": platform or "网络视频",
            "url": url,
            "duration": 0,
            "formats": [
                {
                    "formatId": f"plugin-{plugin['id']}-json",
                    "qualityLabel": "插件解析",
                    "ext": _guess_ext(media_url, default_ext),
                    "url": media_url,
                    "hasAudio": True,
                    "hasVideo": True,
                    "httpHeaders": dict(decl.get("headers") or {}),
                }
            ],
            "pluginId": plugin["id"],
        }

    # mode == "http_html"
    title = (_first_regex(resp_text, str(decl.get("titleRegex") or "")) or url)[:240]
    author = _first_regex(resp_text, str(decl.get("authorRegex") or ""))
    thumb = _first_regex(resp_text, str(decl.get("thumbnailRegex") or ""))

    if capability == "extractImages":
        img_pat = str(decl.get("imageUrlRegex") or "").strip()
        if not img_pat:
            return None
        matches = re.findall(img_pat, resp_text, re.IGNORECASE)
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
    return {
        "kind": "video",
        "title": title,
        "author": author,
        "thumbnailUrl": thumb,
        "platform": platform or "网络视频",
        "url": url,
        "duration": 0,
        "formats": [
            {
                "formatId": f"plugin-{plugin['id']}-html",
                "qualityLabel": "插件解析",
                "ext": _guess_ext(media_url, default_ext),
                "url": media_url,
                "hasAudio": True,
                "hasVideo": True,
                "httpHeaders": dict(decl.get("headers") or {}),
            }
        ],
        "pluginId": plugin["id"],
    }
