"""Windows 端插件结果适配与受控 Cookie 头构造（遵循平台 Cookie 禁用门控）。"""

from __future__ import annotations

from typing import Any

from core.models import FormatOption, VideoMetadata
from core.session_store import DOMAINS as SESSION_DOMAINS, sessions


def scoped_cookie_header(platform: str, url: str) -> str:
    """仅当该平台会话已启用时返回对应域名的 Cookie 请求头，严格遵循禁用门控。"""
    if platform in SESSION_DOMAINS and not sessions.is_enabled(platform):
        return ""
    try:
        from urllib.parse import urlsplit
        from core.custom_cookies import cookie_jar_for_url

        host = (urlsplit(url).hostname or "").lower()
        pairs: dict[str, str] = {}
        if platform in SESSION_DOMAINS:
            for c in sessions.jar(platform):
                dom = (c.domain or "").lstrip(".").lower()
                if not dom or host == dom or host.endswith("." + dom):
                    pairs[c.name] = c.value
        for c in cookie_jar_for_url(url):
            dom = (c.domain or "").lstrip(".").lower()
            if not dom or host == dom or host.endswith("." + dom):
                pairs[c.name] = c.value
        return "; ".join(f"{k}={v}" for k, v in pairs.items())
    except Exception:
        return ""


def plugin_video_to_metadata(result: dict[str, Any], fallback_url: str, fallback_site: str) -> VideoMetadata:
    """将统一核心插件返回的视频字典转换为 Windows VideoMetadata 模型。"""
    raw_formats = result.get("formats") or []
    options: list[FormatOption] = []
    for idx, fmt in enumerate(raw_formats):
        if not isinstance(fmt, dict):
            continue
        stream_url = str(fmt.get("url") or "").strip()
        fmt_id = stream_url or str(fmt.get("formatId") or f"plugin-{idx}")
        label = str(fmt.get("qualityLabel") or fmt.get("resolutionLabel") or "默认").strip()
        ext = str(fmt.get("ext") or "mp4").strip().lower()
        has_audio = bool(fmt.get("hasAudio", True))
        note = str(fmt.get("note") or f"插件: {result.get('pluginId', 'custom')}").strip()
        options.append(
            FormatOption(
                format_id=fmt_id,
                resolution_label=label,
                ext=ext,
                width=int(fmt.get("width") or 0),
                height=int(fmt.get("height") or 0),
                fps=int(fmt.get("fps") or 0),
                vcodec=str(fmt.get("vcodec") or ""),
                dynamic_range=str(fmt.get("dynamicRange") or "SDR"),
                filesize_bytes=fmt.get("filesizeBytes"),
                has_audio=has_audio,
                note=note,
            )
        )
    if not options:
        raise RuntimeError("[NO_MEDIA] 插件未返回任何可用格式")
    return VideoMetadata(
        url=str(result.get("url") or fallback_url),
        title=str(result.get("title") or fallback_url)[:240],
        author=str(result.get("author") or ""),
        thumbnail_url=str(result.get("thumbnailUrl") or ""),
        duration=int(result.get("duration") or 0),
        site_name=str(result.get("platform") or fallback_site or "网络视频"),
        is_gif=bool(result.get("isGif", False)),
        available_video_formats=options,
    )
