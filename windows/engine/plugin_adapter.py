"""Windows 端插件结果适配与受控 Cookie 头构造（遵循平台 Cookie 禁用门控）。"""

from __future__ import annotations

from typing import Any

from core.models import FormatOption, VideoMetadata
from core.session_store import DOMAINS as SESSION_DOMAINS, sessions


def _cookie_path_matches(req_path: str, cookie_path: str) -> bool:
    """RFC 6265 §5.1.4 路径匹配：禁止 /api 误匹配 /apiv2。"""
    cpath = cookie_path or "/"
    rpath = req_path or "/"
    if rpath == cpath:
        return True
    if cpath.endswith("/"):
        return rpath.startswith(cpath)
    return rpath.startswith(cpath + "/")


def scoped_cookie_header(platform: str, url: str) -> str:
    """按实际目标 URL 域名、RFC 6265 路径、安全协议与有效期生成受控 Cookie 请求头。

    安全边界：
    - 当解析上下文属于已知平台时，严禁向不属于该平台声明域名的第三方主机返回任何内置或自定义 Cookie；
    - 无论入参平台为何，若目标主机命中任一用户已禁用 Cookie 的内置平台，均彻底阻断内置与自定义 Cookie；
    - Secure Cookie 仅限 https 协议，严格检查 RFC 6265 路径边界与过期时间。
    """
    try:
        import time
        from urllib.parse import urlsplit
        from core.custom_cookies import cookie_jar_for_url

        parsed = urlsplit(str(url or "").strip())
        scheme = (parsed.scheme or "").lower()
        host = (parsed.hostname or "").lower().rstrip(".")
        req_path = parsed.path or "/"
        if scheme not in ("http", "https") or not host:
            return ""
        now = time.time()

        def _host_in(domains) -> bool:
            for d in domains:
                dom = d.lstrip(".").lower().rstrip(".")
                if host == dom or host.endswith("." + dom):
                    return True
            return False

        def _cookie_matches(c) -> bool:
            dom = (getattr(c, "domain", "") or "").lstrip(".").lower().rstrip(".")
            if not dom:
                return False
            if getattr(c, "domain_specified", True):
                if not (host == dom or host.endswith("." + dom)):
                    return False
            else:
                if host != dom:
                    return False
            if getattr(c, "secure", False) and scheme != "https":
                return False
            if not _cookie_path_matches(req_path, getattr(c, "path", "/") or "/"):
                return False
            expires = getattr(c, "expires", None)
            if expires is not None and expires > 0 and expires <= now:
                return False
            return True

        # 1. 全局平台禁用门控：只要目标主机归属任意已禁用内置平台，绝不发放任何内置或自定义 Cookie
        matched_platform = None
        for pname, pdomains in SESSION_DOMAINS.items():
            if _host_in(pdomains):
                matched_platform = pname
                if not sessions.is_enabled(pname):
                    return ""
                break

        # 2. 同平台上下文严格隔离：已知平台上下文禁止跨站获取其他站点 Cookie（含自定义 Cookie）
        if platform in SESSION_DOMAINS:
            if not _host_in(SESSION_DOMAINS[platform]):
                return ""
            if not sessions.is_enabled(platform):
                return ""

        pairs: dict[str, str] = {}
        active_platform = platform if platform in SESSION_DOMAINS else matched_platform
        if active_platform is not None and sessions.is_enabled(active_platform):
            for c in sessions.jar(active_platform):
                if _cookie_matches(c):
                    pairs[c.name] = c.value

        for c in cookie_jar_for_url(url):
            if _cookie_matches(c) and c.name not in pairs:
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
