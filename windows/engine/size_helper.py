"""格式字节体积估算、格式化与按需轻量 HTTP 探测助手。"""

from __future__ import annotations

import threading
import time
from typing import Any, Dict, Optional, Tuple
from urllib.parse import urlsplit

import requests

from core.config import config

_PROBE_LOCK = threading.Lock()
_PROBE_CACHE: Dict[Tuple[str, str], Tuple[float, Optional[int], str]] = {}
_PROBE_TTL_SEC = 300.0
_MAX_PROBE_CACHE = 512


def format_size_text(size_bytes: Optional[int], approx: bool = False) -> str:
    """将字节大小格式化为可读文本，估算结果带「约」前缀。"""
    if not size_bytes or size_bytes <= 0:
        return ""
    if size_bytes >= 1024 * 1024 * 1024:
        body = f"{size_bytes / (1024 * 1024 * 1024):.2f} GB"
    elif size_bytes >= 1024 * 1024:
        body = f"{size_bytes / (1024 * 1024):.1f} MB"
    elif size_bytes >= 1024:
        body = f"{round(size_bytes / 1024)} KB"
    else:
        body = f"{int(size_bytes)} B"
    return f"约 {body}" if approx else body


def resolve_format_size_fields(
    exact_bytes: Any = None,
    approx_bytes: Any = None,
    bitrate_bps: Any = 0,
    bitrate_kbps: Any = 0,
    duration_sec: Any = 0,
) -> Tuple[Optional[int], str, str]:
    """依次按精确字节、yt-dlp 估算字节、码率×时长推算体积及来源。"""
    try:
        exact_val = int(float(exact_bytes or 0))
    except (TypeError, ValueError):
        exact_val = 0
    if exact_val > 0:
        return exact_val, "exact", format_size_text(exact_val, approx=False)

    try:
        approx_val = int(float(approx_bytes or 0))
    except (TypeError, ValueError):
        approx_val = 0
    if approx_val > 0:
        return approx_val, "approx", format_size_text(approx_val, approx=True)

    try:
        bps = float(bitrate_bps or 0)
    except (TypeError, ValueError):
        bps = 0.0
    if bps <= 0:
        try:
            kbps = float(bitrate_kbps or 0)
            bps = kbps * 1000.0 if kbps > 0 else 0.0
        except (TypeError, ValueError):
            bps = 0.0

    try:
        dur = float(duration_sec or 0)
    except (TypeError, ValueError):
        dur = 0.0

    if bps > 0 and dur > 0:
        est = max(1, int(round(bps * dur / 8.0)))
        return est, "approx", format_size_text(est, approx=True)

    return None, "unknown", ""


def _normalized_proxy() -> Dict[str, str]:
    proxy = (config.proxy_url or "").strip()
    if not proxy:
        return {}
    parts = urlsplit(proxy)
    if parts.scheme.lower() in ("socks", "socks5"):
        proxy = f"socks5h://{parts.netloc}{parts.path}"
    return {"http": proxy, "https": proxy}


_SEGMENTED_PROTOCOLS = {"m3u8", "m3u8_native", "http_dash_segments", "dash", "hls", "f4m", "ism"}
_SEGMENTED_CONTENT_HINTS = (
    "mpegurl",
    "dash+xml",
    "f4m+xml",
    "text/html",
    "text/plain",
    "application/json",
    "application/xml",
    "text/xml",
)


def is_segmented_stream(url: str = "", protocol: str = "", ext: str = "", content_type: str = "") -> bool:
    """判定流是否为分段播放清单/动态切片或非单文件网页响应，禁止将其 HTTP 长度当作媒体大小。"""
    clean_url = (url or "").strip()
    proto = (protocol or "").strip().lower()
    extension = (ext or "").strip().lower().lstrip(".")
    ct = (content_type or "").strip().lower()

    if proto in _SEGMENTED_PROTOCOLS:
        return True
    if extension in ("m3u8", "mpd"):
        return True
    if ct and any(hint in ct for hint in _SEGMENTED_CONTENT_HINTS):
        return True
    if clean_url:
        try:
            path_lower = (urlsplit(clean_url).path or "").lower()
            if path_lower.endswith((".m3u8", ".mpd", ".f4m", ".ism")) or "/manifest" in path_lower:
                return True
        except Exception:
            pass
    return False


def _parse_content_range_total(header_value: str) -> Optional[int]:
    if not header_value or "/" not in header_value:
        return None
    tail = header_value.rsplit("/", 1)[-1].strip()
    if tail.isdigit():
        val = int(tail)
        return val if val > 0 else None
    return None


def probe_remote_content_length(
    stream_url: str,
    headers: Optional[Dict[str, str]] = None,
    timeout: float = 3.5,
    cache_key_extra: str = "",
    protocol: str = "",
    ext: str = "",
) -> Tuple[Optional[int], str]:
    """仅对单条已选中可信单文件流做轻量 HEAD / bytes=0-0 长度探测（不下载正文、屏蔽分段流清单）。"""
    clean_url = (stream_url or "").strip()
    if not clean_url or not (clean_url.startswith("http://") or clean_url.startswith("https://")):
        return None, "unknown"
    if is_segmented_stream(clean_url, protocol=protocol, ext=ext):
        return None, "unknown"

    cache_key = (clean_url, cache_key_extra)
    now = time.monotonic()
    with _PROBE_LOCK:
        cached = _PROBE_CACHE.get(cache_key)
        if cached and now - cached[0] < _PROBE_TTL_SEC:
            return cached[1], cached[2]

    req_headers = dict(headers or {})
    req_headers.setdefault("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36")
    proxies = _normalized_proxy() or None

    size_val: Optional[int] = None
    source = "unknown"
    try:
        resp = requests.head(clean_url, headers=req_headers, proxies=proxies, timeout=timeout, allow_redirects=True)
        resp_ct = resp.headers.get("Content-Type", "")
        resp_url = str(getattr(resp, "url", "") or clean_url)
        if is_segmented_stream(resp_url, protocol=protocol, ext=ext, content_type=resp_ct):
            size_val, source = None, "unknown"
        else:
            cl = resp.headers.get("Content-Length", "").strip()
            if resp.status_code < 400 and cl.isdigit() and int(cl) > 0:
                size_val = int(cl)
                source = "exact"
            else:
                range_headers = dict(req_headers)
                range_headers["Range"] = "bytes=0-0"
                with requests.get(
                    clean_url,
                    headers=range_headers,
                    proxies=proxies,
                    timeout=timeout,
                    stream=True,
                    allow_redirects=True,
                ) as r_get:
                    r_ct = r_get.headers.get("Content-Type", "")
                    r_url = str(getattr(r_get, "url", "") or clean_url)
                    if r_get.status_code < 400 and not is_segmented_stream(r_url, protocol=protocol, ext=ext, content_type=r_ct):
                        cr_total = _parse_content_range_total(r_get.headers.get("Content-Range", ""))
                        if cr_total:
                            size_val = cr_total
                            source = "exact"
                        else:
                            cl2 = r_get.headers.get("Content-Length", "").strip()
                            if cl2.isdigit() and int(cl2) > 1:
                                size_val = int(cl2)
                                source = "exact"
    except Exception:
        size_val = None
        source = "unknown"

    with _PROBE_LOCK:
        if len(_PROBE_CACHE) >= _MAX_PROBE_CACHE:
            _PROBE_CACHE.clear()
        _PROBE_CACHE[cache_key] = (now, size_val, source)
    return size_val, source
