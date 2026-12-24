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


def plugin_video_to_metadata(
    result: dict[str, Any],
    fallback_url: str,
    fallback_site: str,
    *,
    source_store=None,
    plugin_version: str = "",
) -> VideoMetadata:
    """将统一核心插件返回的视频字典规范化为 V2 媒体来源模型并转换为 Windows VideoMetadata。

    修复说明（R-04）：
    - 严格映射到 models.py 真实字段（size_bytes / size_source / approximate_size / is_video_only /
      is_audio_only / duration_text / expected_duration_ms / source_ref / provider_id）；
    - 绝不将原始媒体直链写入 format_id，直链与请求头统一托管至 SourceRefStore。
    """
    from core.core_service import get_core_service
    from omni_shared_core.source_refs import format_size_text, normalize_plugin_media_v2

    store = source_store if source_store is not None else get_core_service().source_refs
    plugin_id = str(result.get("pluginId") or "custom").strip()
    v2 = normalize_plugin_media_v2(
        result,
        plugin_id=plugin_id,
        plugin_version=plugin_version,
        original_url=fallback_url,
        platform=fallback_site,
        source_store=store,
    )

    video_options: list[FormatOption] = []
    audio_options: list[FormatOption] = []
    for fmt in v2.get("formats") or []:
        has_video = bool(fmt.get("hasVideo", True))
        has_audio = bool(fmt.get("hasAudio", True))
        size_bytes = fmt.get("sizeBytes")
        opt = FormatOption(
            format_id=str(fmt["formatId"]),
            resolution_label=str(fmt.get("qualityLabel") or "默认"),
            ext=str(fmt.get("container") or "mp4"),
            width=int(fmt.get("width") or 0),
            height=int(fmt.get("height") or 0),
            fps=int(fmt.get("fps") or 0),
            approximate_size=format_size_text(size_bytes),
            size_bytes=size_bytes,
            size_source=str(fmt.get("sizeSource") or ("exact" if size_bytes else "unknown")),
            is_video_only=has_video and not has_audio,
            is_audio_only=has_audio and not has_video,
            note=str(fmt.get("note") or f"插件: {plugin_id}"),
            vcodec=str(fmt.get("vcodec") or ""),
            acodec=str(fmt.get("acodec") or ""),
            dynamic_range=str(fmt.get("dynamicRange") or ""),
            video_bitrate_kbps=float(fmt.get("bitrateKbps") or 0),
            source_ref=str(fmt.get("sourceRef") or ""),
            audio_source_ref=str(fmt.get("audioSourceRef") or ""),
        )
        if opt.is_audio_only:
            audio_options.append(opt)
        else:
            video_options.append(opt)

    if not video_options and not audio_options:
        raise RuntimeError("[NO_MEDIA] 插件未返回任何可用格式")

    return VideoMetadata(
        url=str(v2.get("url") or fallback_url),
        title=str(v2.get("title") or fallback_url)[:240],
        author=str(v2.get("author") or ""),
        duration_text=str(v2.get("durationText") or ""),
        thumbnail_url=str(v2.get("thumbnailUrl") or ""),
        site_name=str(v2.get("platform") or fallback_site or "网络视频"),
        is_gif=bool(v2.get("isGif", False)),
        media_id=str(v2.get("mediaId") or ""),
        provider_id=str(v2.get("providerId") or f"plugin:{plugin_id}"),
        expected_duration_ms=int(v2.get("durationMs") or 0),
        available_video_formats=video_options,
        available_audio_formats=audio_options,
    )
