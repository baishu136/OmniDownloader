"""Reddit 官方嵌入页视频回退提取器。

当 Reddit .json API 因代理/数据中心 IP 封锁返回 403（Your IP address is unable to access the Reddit API）时，
通过官方公开嵌入页（embed.reddit.com）与 oEmbed 端点提取 v.redd.it HLS 流与 packaged-media.redd.it MP4 直链。
"""

from __future__ import annotations

import html
import json
import re
import urllib.request
from urllib.parse import quote, urlsplit

import requests as std_requests
import yt_dlp

_REDDIT_COMMENT_RE = re.compile(
    r"^/(?P<prefix>r|u|user)/(?P<sub_name>[^/]+)/comments/(?P<post_id>[A-Za-z0-9]+)(?:/(?P<slug>[^/?#]+))?",
    re.I,
)
_BARE_COMMENT_RE = re.compile(r"^/(?:comments/)?(?P<post_id>[A-Za-z0-9]{5,12})(?:/|$)", re.I)
_PLAYER_TAG_RE = re.compile(r"<shreddit-player(?:-2)?\b[^>]*>", re.I | re.S)
_ATTR_SRC_RE = re.compile(r'\bsrc="([^"]+)"', re.I)
_ATTR_POSTER_RE = re.compile(r'\bposter="([^"]+)"', re.I)
_PACKAGED_MEDIA_RE = re.compile(r'packaged-media-json="([^"]+)"', re.I)
_OEMBED_TITLE_RE = re.compile(r'<a\s+href="https?://[^"]*reddit\.com/[^"]*"[^>]*>([^<]+)</a>', re.I)
_AUTHOR_HREF_RE = re.compile(r"/user/([A-Za-z0-9_-]+)/", re.I)
_BROWSER_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36"
)


def is_reddit_api_blocked(message: str) -> bool:
    lower = str(message or "").lower()
    return any(
        needle in lower
        for needle in (
            "unable to access the reddit api",
            "your ip address is unable to access",
            "blocked by network security",
            "account authentication is required",
            "http error 403",
        )
    )


def _proxies(proxy: str) -> dict[str, str] | None:
    p = (proxy or "").strip()
    if p:
        return {"http": p, "https": p}
    # libcurl/curl_cffi 在 Windows 上不会自动读取系统代理注册表，需显式透传系统代理
    sys_proxies = urllib.request.getproxies()
    https_p = (sys_proxies.get("https") or sys_proxies.get("http") or "").strip()
    http_p = (sys_proxies.get("http") or https_p).strip()
    return {"http": http_p, "https": https_p} if https_p else None


def extract_reddit_post_ref(url: str) -> tuple[str, str, str]:
    """返回 (prefix_and_sub, post_id, canonical_url)。例如 ('r/TopologyAI', '1ywebfw', 'https://www.reddit.com/r/TopologyAI/comments/1ywebfw/')。"""
    parts = urlsplit((url or "").strip())
    host = (parts.hostname or "").lower()
    path = parts.path or ""
    m = _REDDIT_COMMENT_RE.match(path)
    if m:
        prefix = m.group("prefix").lower()
        sub = m.group("sub_name")
        pid = m.group("post_id")
        slug = m.group("slug") or ""
        canonical = f"https://www.reddit.com/{prefix}/{sub}/comments/{pid}/{slug + '/' if slug else ''}"
        return f"{prefix}/{sub}", pid, canonical
    if host == "redd.it":
        bm = _BARE_COMMENT_RE.match(path)
        if bm:
            pid = bm.group("post_id")
            return "", pid, f"https://www.reddit.com/comments/{pid}/"
    return "", "", url


def _fetch_oembed(url: str, proxy: str = "") -> dict[str, str]:
    try:
        resp = std_requests.get(
            f"https://www.reddit.com/oembed?url={quote(url, safe='')}",
            headers={"User-Agent": _BROWSER_UA, "Accept": "application/json"},
            proxies=_proxies(proxy),
            timeout=10,
        )
        if resp.status_code != 200:
            return {}
        data = resp.json()
        embed_html = str(data.get("html") or "")
        title_m = _OEMBED_TITLE_RE.search(embed_html)
        href_m = re.search(r'href="(https?://(?:www\.)?reddit\.com/[^"]+)"', embed_html, re.I)
        return {
            "title": html.unescape(title_m.group(1)).strip() if title_m else "",
            "author": str(data.get("author_name") or "").strip(),
            "canonical_url": html.unescape(href_m.group(1)).strip() if href_m else "",
        }
    except Exception:
        return {}


def _fetch_embed_html(embed_url: str, proxy: str = "") -> str:
    headers = {
        "Referer": "https://www.reddit.com/",
        "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        "Accept-Language": "en-US,en;q=0.9",
    }
    proxies = _proxies(proxy)
    try:
        from curl_cffi import requests as cffi_requests

        last_status = 0
        for profile in ("chrome124", "safari17_0"):
            resp = cffi_requests.get(
                embed_url,
                headers=headers,
                proxies=proxies,
                timeout=15,
                impersonate=profile,
            )
            last_status = resp.status_code
            if resp.status_code == 200 and ("shreddit-player" in resp.text or "packaged-media-json" in resp.text):
                return resp.text
        if last_status == 403:
            raise RuntimeError("[ACCESS_DENIED] Reddit 官方嵌入页同样拒绝当前 IP 访问，请切换代理节点或登录后重试")
    except ImportError:
        pass

    resp = std_requests.get(
        embed_url,
        headers={**headers, "User-Agent": _BROWSER_UA},
        proxies=proxies,
        timeout=15,
    )
    if resp.status_code == 200 and ("shreddit-player" in resp.text or "packaged-media-json" in resp.text):
        return resp.text
    raise RuntimeError(f"[ACCESS_DENIED] Reddit 限制了当前 IP 访问（HTTP {resp.status_code}），请切换代理节点或登录后重试")


def parse_reddit_embed_html(
    page_html: str,
    post_id: str,
    canonical_url: str,
    *,
    oembed_title: str = "",
    oembed_author: str = "",
) -> dict:
    """从 embed.reddit.com HTML 中提取视频直链、HLS 播放列表与基础元数据。"""
    player_m = _PLAYER_TAG_RE.search(page_html or "")
    player_tag = player_m.group(0) if player_m else ""
    hls_m = _ATTR_SRC_RE.search(player_tag)
    poster_m = _ATTR_POSTER_RE.search(player_tag)
    hls_url = html.unescape(hls_m.group(1)).strip() if hls_m else ""
    thumbnail = html.unescape(poster_m.group(1)).strip() if poster_m else ""

    duration = None
    packaged_formats: list[dict] = []
    pm_m = _PACKAGED_MEDIA_RE.search(page_html or "")
    if pm_m:
        try:
            payload = json.loads(html.unescape(pm_m.group(1)))
            playback = payload.get("playbackMp4s") or {}
            if isinstance(playback.get("duration"), (int, float)):
                duration = float(playback["duration"])
            for idx, perm in enumerate(playback.get("permutations") or []):
                src = perm.get("source") or {}
                src_url = str(src.get("url") or "").strip()
                if not src_url.startswith("https://"):
                    continue
                dims = src.get("dimensions") or {}
                width = int(dims.get("width") or 0) or None
                height = int(dims.get("height") or 0) or None
                bitrate = int(src.get("bitrateBps") or 0)
                tbr = round(bitrate / 1000.0, 2) if bitrate > 0 else None
                codec = str(src.get("videoCodec") or "").strip().lower()
                vcodec = "avc1" if "264" in codec else (codec or "unknown")
                packaged_formats.append(
                    {
                        "format_id": f"packaged-{height or idx}p",
                        "url": src_url,
                        "ext": "mp4",
                        "protocol": "https",
                        "width": width,
                        "height": height,
                        "tbr": tbr,
                        "vcodec": vcodec,
                        "acodec": "unknown",
                        "http_headers": {"Referer": "https://www.reddit.com/"},
                    }
                )
        except Exception:
            pass

    author = oembed_author
    if not author:
        am = _AUTHOR_HREF_RE.search(page_html or "")
        if am:
            author = am.group(1)
    title = oembed_title or post_id or "Reddit Video"
    return {
        "id": post_id or "reddit",
        "title": title,
        "uploader": author,
        "duration": duration,
        "thumbnail": thumbnail,
        "webpage_url": canonical_url,
        "hls_url": hls_url,
        "packaged_formats": packaged_formats,
    }


def _expand_hls_formats(hls_url: str, proxy: str = "") -> list[dict]:
    if not hls_url or "v.redd.it/" not in hls_url:
        return []
    opts = {
        "quiet": True,
        "no_warnings": True,
        "skip_download": True,
        "socket_timeout": 12,
        "retries": 1,
    }
    if proxy:
        opts["proxy"] = proxy.strip()
    try:
        with yt_dlp.YoutubeDL(opts) as ydl:
            info = ydl.extract_info(hls_url, download=False)
            return list((info or {}).get("formats") or [])
    except Exception:
        return []


def resolve_reddit_video(url: str, proxy: str = "") -> dict:
    """使用 Reddit 官方嵌入页与 oEmbed 解析视频信息并返回 yt-dlp 兼容 info dict。"""
    sub_prefix, post_id, canonical_url = extract_reddit_post_ref(url)
    oembed = _fetch_oembed(canonical_url or url, proxy=proxy)
    if (not sub_prefix or not post_id) and oembed.get("canonical_url"):
        sub_prefix, post_id, canonical_url = extract_reddit_post_ref(oembed["canonical_url"])
    if not sub_prefix or not post_id:
        raise RuntimeError("[ACCESS_DENIED] Reddit 限制了当前 IP 访问且无法定位帖子路径，请切换节点或使用完整帖子链接")

    embed_url = f"https://embed.reddit.com/{sub_prefix}/comments/{post_id}/?embed=true"
    page_html = _fetch_embed_html(embed_url, proxy=proxy)
    parsed = parse_reddit_embed_html(
        page_html,
        post_id,
        canonical_url,
        oembed_title=oembed.get("title", ""),
        oembed_author=oembed.get("author", ""),
    )

    hls_formats = _expand_hls_formats(parsed["hls_url"], proxy=proxy)
    packaged = parsed["packaged_formats"]
    has_hls_audio = any(
        (f.get("acodec") not in (None, "none")) and (f.get("vcodec") in (None, "none"))
        for f in hls_formats
    )

    formats: list[dict] = []
    if has_hls_audio:
        # 存在独立音轨时优先提供完整 HLS 音视频轨，确保支持音画混流与仅音频提取
        formats.extend(hls_formats)
        formats.extend(packaged)
    elif packaged:
        # 无独立音轨时 packaged-media 直链 MP4 更快且免分片合并
        for item in packaged:
            item["acodec"] = "none"
        formats.extend(packaged)
        formats.extend(hls_formats)
    else:
        formats.extend(hls_formats)

    if not formats:
        raise RuntimeError("[NO_MEDIA] 该 Reddit 帖子未包含可下载的视频流")

    return {
        "id": parsed["id"],
        "title": parsed["title"],
        "uploader": parsed["uploader"],
        "duration": parsed["duration"],
        "thumbnail": parsed["thumbnail"],
        "webpage_url": parsed["webpage_url"],
        "formats": formats,
        "extractor": "RedditEmbed",
        "_omni_route": "reddit_official_embed",
    }
