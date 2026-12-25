"""解析路由：可配置主/备解析器、不可回退错误边界与短时熔断保护。

设计要点：
- 主解析器命中业务/风控错误（AUTH_REQUIRED / CHALLENGE_REQUIRED / ACCESS_DENIED / RATE_LIMITED /
  CONTENT_UNAVAILABLE / NO_MEDIA 及网络超时）时直接向上抛错，禁止盲目切备用；
- 仅结构变化 / 提取失败 / 空媒体等可回退错误才降级到备用解析器；
- 同一 (site, resolver) 10 分钟内连续 3 次可回退失败后，15 分钟内优先改用备用解析器；
- 用户手动切换 primary_parser 时熔断表立即清空。
"""
from __future__ import annotations

import time
from typing import Awaitable, Callable, Optional

from engine.media_errors import code as error_code, sanitize

# 不可回退：账号/验证/权限/限流/内容不存在/无媒体，以及网络与代理类异常
NON_FALLBACK_ERROR_CODES = {
    "AUTH_REQUIRED",
    "CHALLENGE_REQUIRED",
    "ACCESS_DENIED",
    "RATE_LIMITED",
    "CONTENT_UNAVAILABLE",
    "NO_MEDIA",
    "NETWORK_ERROR",
    "PROXY_ERROR",
    "CANCELLED",
}

# 可回退：解析结构变化、媒体未确认、画质不可用等
FALLBACK_ERROR_CODES = {
    "EXTRACTOR_CHANGED",
    "MEDIA_UNCONFIRMED",
    "MEDIA_ID_MISMATCH",
    "QUALITY_UNAVAILABLE",
    "BROWSER_ASSIST_REQUIRED",
}

PARSER_MODES = ("smart", "native", "ytdlp")

DOMESTIC_SITES = {"抖音", "小红书", "快手", "小黑盒", "Pixiv", "哔哩哔哩", "TikTok"}
BREAKER_WINDOW_SEC = 600.0
BREAKER_THRESHOLD = 3
BREAKER_OPEN_SEC = 900.0


class ParserRouteError(RuntimeError):
    """路由彻底失败：携带最后一次错误与命中的解析器名称，便于上层生成明确提示。"""

    def __init__(self, message: str, *, resolver: str, attempts: list[tuple[str, str, str]]):
        super().__init__(message)
        self.resolver = resolver
        self.attempts = attempts


_failures: dict[tuple[str, str], list[float]] = {}
_open_until: dict[tuple[str, str], float] = {}


def reset_breakers() -> None:
    """切换 primary_parser 或测试重置时清空熔断表。"""
    _failures.clear()
    _open_until.clear()


def normalize_mode(mode: Optional[str]) -> str:
    value = str(mode or "").strip().lower()
    return value if value in PARSER_MODES else "smart"


def is_fallback_eligible(exc: BaseException) -> bool:
    """仅在可回退错误时才允许降级到备用解析器。"""
    if isinstance(exc, (TimeoutError, ConnectionError)):
        return False
    err_code = error_code(exc)
    if err_code in NON_FALLBACK_ERROR_CODES:
        return False
    return True


def _breaker_key(site: str, resolver: str) -> tuple[str, str]:
    return (str(site or ""), str(resolver or ""))


def breaker_open(site: str, resolver: str, now: Optional[float] = None) -> bool:
    key = _breaker_key(site, resolver)
    until = _open_until.get(key)
    if until is None:
        return False
    if (now or time.monotonic()) >= until:
        _open_until.pop(key, None)
        _failures.pop(key, None)
        return False
    return True


def record_failure(site: str, resolver: str, now: Optional[float] = None) -> None:
    key = _breaker_key(site, resolver)
    stamp = now or time.monotonic()
    window = [t for t in _failures.get(key, []) if stamp - t <= BREAKER_WINDOW_SEC]
    window.append(stamp)
    _failures[key] = window
    if len(window) >= BREAKER_THRESHOLD:
        _open_until[key] = stamp + BREAKER_OPEN_SEC


def record_success(site: str, resolver: str) -> None:
    key = _breaker_key(site, resolver)
    _failures.pop(key, None)
    _open_until.pop(key, None)


ResolverFn = Callable[[str, str], Awaitable[object]]


class Resolver:
    def __init__(self, name: str, supports: Callable[[str, str], bool], extract: ResolverFn, *, native: bool):
        self.name = name
        self.supports = supports
        self.extract = extract
        self.native = native


def build_resolvers() -> list[Resolver]:
    """按需导入各解析器，避免循环依赖影响服务启动。"""
    from engine.bilibili_extractor import BilibiliDirectExtractor
    from engine.domestic_extractor import DomesticDirectExtractor
    from engine.platforms import PlatformEngine
    from engine.tiktok_extractor import TikTokDirectExtractor
    from engine.ytdlp_engine import YtDlpEngine

    def platform_extract(url: str, site: str):
        return PlatformEngine.extract(url, site)

    def bilibili_extract(url: str, site: str):
        return BilibiliDirectExtractor.extract(url)

    def domestic_extract(url: str, site: str):
        return DomesticDirectExtractor.extract(url, site)

    def tiktok_extract(url: str, site: str):
        return TikTokDirectExtractor.extract(url)

    def ytdlp_extract(url: str, site: str):
        return YtDlpEngine.extract(url, site)

    return [
        Resolver(
            "platform",
            lambda url, site: site in ("抖音", "小红书", "快手", "小黑盒", "Pixiv"),
            platform_extract,
            native=True,
        ),
        Resolver("bilibili", lambda url, site: site == "哔哩哔哩", bilibili_extract, native=True),
        Resolver(
            "domestic",
            lambda url, site: bool(DomesticDirectExtractor.is_supported(site)),
            domestic_extract,
            native=True,
        ),
        Resolver(
            "tiktok",
            lambda url, site: site == "TikTok" or bool(TikTokDirectExtractor.is_supported(url)),
            tiktok_extract,
            native=True,
        ),
        Resolver("ytdlp", lambda url, site: True, ytdlp_extract, native=False),
    ]


def _native_first_sites(site: str) -> bool:
    return site in DOMESTIC_SITES


def _builtin_enabled(name: str) -> bool:
    try:
        from core.core_service import get_core_service

        return get_core_service().plugins.is_resolver_enabled(name)
    except Exception:
        return True


def _builtin_priority(name: str, default: int = 100) -> int:
    try:
        from core.core_service import get_core_service

        return get_core_service().plugins.resolver_priority(name, default)
    except Exception:
        return default


def resolve_order(site: str, url: str, mode: str, resolvers: Optional[list[Resolver]] = None) -> list[Resolver]:
    """按 primary_parser 与统一核心插件/解析器配置计算本次应尝试的解析器顺序（已合并熔断状态）。"""
    mode = normalize_mode(mode)
    using_default = resolvers is None
    pool = resolvers if resolvers is not None else build_resolvers()
    if using_default:
        enabled_pool = [r for r in pool if _builtin_enabled(r.name)]
        if enabled_pool:
            pool = enabled_pool
    native = [r for r in pool if r.native and r.supports(url, site)]
    fallback = [r for r in pool if not r.native]
    if using_default:
        native.sort(key=lambda r: -_builtin_priority(r.name, 100))

    if mode == "native":
        primary, secondary = native, fallback
    elif mode == "ytdlp":
        # 图文/混合帖优先原生仍更稳妥，但视频类链接统一先走 yt-dlp
        primary, secondary = fallback, native
    else:  # smart
        if _native_first_sites(site):
            primary, secondary = native, fallback
        else:
            primary, secondary = fallback, native

    ordered = primary + secondary
    if not ordered:
        ordered = pool

    # 熔断：主解析器短时间内连续可回退失败时，优先改用备用解析器
    if len(ordered) > 1 and breaker_open(site, ordered[0].name):
        head, tail = ordered[0], ordered[1:]
        ordered = tail + [head]
    return ordered


def _apply_meta_url(meta: object, url: str) -> object:
    try:
        if not str(getattr(meta, "url", "") or "").strip():
            meta.url = url
    except Exception:
        pass
    return meta


def _apply_transform_formats(meta: object, url: str, site: str, core_svc, cookie_header_fn) -> object:
    """将统一核心 transformFormats 能力接入解析产物（兼容内置与插件解析结果，异常安全回退保留原格式）。"""
    try:
        from core.config import config

        vfmts = list(getattr(meta, "available_video_formats", None) or [])
        if not vfmts:
            return meta
        serialized = [
            {
                "formatId": f.format_id,
                "resolutionLabel": f.resolution_label,
                "ext": f.ext,
                "width": f.width,
                "height": f.height,
                "fps": f.fps,
                "vcodec": f.vcodec,
                "acodec": f.acodec,
                "dynamicRange": f.dynamic_range,
                "note": f.note,
                "sizeBytes": f.size_bytes,
            }
            for f in vfmts
        ]
        transformed, _ = core_svc.transform_formats(
            url=url,
            platform=site,
            formats=serialized,
            proxy=config.proxy_url,
            cookie_header_fn=cookie_header_fn,
        )
        if transformed:
            by_id = {f.format_id: f for f in vfmts}
            rebuilt = []
            for item in transformed:
                orig = by_id.get(str(item.get("formatId") or ""))
                if orig is None:
                    continue
                updates = {}
                if item.get("resolutionLabel"):
                    updates["resolution_label"] = str(item["resolutionLabel"])
                if item.get("note") is not None:
                    updates["note"] = str(item["note"])
                if item.get("dynamicRange") is not None:
                    updates["dynamic_range"] = str(item["dynamicRange"])
                rebuilt.append(orig.model_copy(update=updates) if updates else orig)
            if rebuilt:
                meta.available_video_formats = rebuilt
    except Exception:
        pass
    return meta


async def route(
    url: str,
    site: str,
    mode: str = "smart",
    *,
    resolvers: Optional[list[Resolver]] = None,
    on_attempt: Optional[Callable[[str, str, float, Optional[BaseException]], None]] = None,
) -> tuple[object, str]:
    """依次尝试启用的插件与内置解析器；不可回退错误立即抛出，可回退错误才继续降级。"""
    mode = normalize_mode(mode)

    # 仅在默认解析链路中接入统一核心插件（单测显式传入自定义 resolvers 时保持纯行为）
    core_svc = None
    scoped_cookie_header = None
    if resolvers is None:
        try:
            import asyncio
            from core.config import config
            from core.core_service import get_core_service
            from engine.plugin_adapter import plugin_video_to_metadata, scoped_cookie_header as _scoped_cookie

            core_svc = get_core_service()
            scoped_cookie_header = _scoped_cookie
            # 1. normalizeUrl / beforeAnalyze 钩子（允许插件改写或标准化 URL）
            url, _ = await asyncio.to_thread(
                core_svc.normalize_url,
                url=url,
                platform=site,
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
            )
            # 1b. detectPlatform 钩子（仅内置未识别时补充自定义站点识别）
            if not site or site in ("网络视频", "未知平台", "其他", "unknown", "other"):
                site = await asyncio.to_thread(
                    core_svc.detect_platform,
                    url,
                    proxy=config.proxy_url,
                    cookie_header_fn=scoped_cookie_header,
                )

            # 2. extractVideo 插件，未命中时尝试 extractAudio 专用插件
            plugin_res, plugin_id, _ = await asyncio.to_thread(
                core_svc.run_plugins_for,
                url=url,
                platform=site,
                capability="extractVideo",
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
            )
            if not (isinstance(plugin_res, dict) and plugin_id):
                plugin_res, plugin_id, _ = await asyncio.to_thread(
                    core_svc.extract_audio,
                    url=url,
                    platform=site,
                    proxy=config.proxy_url,
                    cookie_header_fn=scoped_cookie_header,
                )
            if isinstance(plugin_res, dict) and plugin_id:
                rec = core_svc.plugins.get_plugin_record(plugin_id) or {}
                meta = plugin_video_to_metadata(
                    plugin_res,
                    url,
                    site,
                    source_store=core_svc.source_refs,
                    plugin_version=str(rec.get("version") or ""),
                )
                meta = await asyncio.to_thread(_apply_transform_formats, meta, url, site, core_svc, scoped_cookie_header)
                return _apply_meta_url(meta, url), f"plugin:{plugin_id}"
        except Exception as plugin_exc:
            # 用户主动取消必须向上传播；其余插件异常严格隔离，绝不破坏内置解析链路
            if error_code(plugin_exc) == "CANCELLED":
                raise
            pass

    ordered = resolve_order(site, url, mode, resolvers)
    attempts: list[tuple[str, str, str]] = []
    last_error: Optional[BaseException] = None

    for index, resolver in enumerate(ordered):
        started = time.monotonic()
        try:
            meta = await resolver.extract(url, site)
            record_success(site, resolver.name)
            if on_attempt is not None:
                on_attempt(resolver.name, mode, time.monotonic() - started, None)
            if core_svc is not None and scoped_cookie_header is not None:
                import asyncio
                meta = await asyncio.to_thread(_apply_transform_formats, meta, url, site, core_svc, scoped_cookie_header)
            return _apply_meta_url(meta, url), resolver.name
        except Exception as exc:  # noqa: BLE001 - 需要按错误码决定是否回退
            elapsed = time.monotonic() - started
            err_code = error_code(exc)
            attempts.append((resolver.name, err_code, sanitize(exc)))
            last_error = exc
            if on_attempt is not None:
                on_attempt(resolver.name, mode, elapsed, exc)
            if not is_fallback_eligible(exc):
                raise exc
            record_failure(site, resolver.name)
            if index == len(ordered) - 1:
                break

    # 全平台无头自动探测爬取兜底（仅默认链路且启用自动探测时，取代手动进入浏览器捕获）
    if resolvers is None and last_error is not None and is_fallback_eligible(last_error):
        try:
            import asyncio
            from engine.auto_browser_crawler import crawl_video_metadata, is_enabled as auto_crawl_enabled
            if auto_crawl_enabled():
                auto_meta = await asyncio.to_thread(crawl_video_metadata, url, site)
                if core_svc is not None and scoped_cookie_header is not None:
                    auto_meta = await asyncio.to_thread(_apply_transform_formats, auto_meta, url, site, core_svc, scoped_cookie_header)
                return _apply_meta_url(auto_meta, url), "auto_browser"
        except Exception as auto_exc:
            if error_code(auto_exc) in ("AUTH_REQUIRED", "CHALLENGE_REQUIRED", "CANCELLED"):
                raise auto_exc
            last_error = auto_exc

    message = sanitize(last_error) if last_error is not None else "所有解析器均未返回可用媒体"
    raise ParserRouteError(
        message,
        resolver=attempts[-1][0] if attempts else "",
        attempts=attempts,
    ) from last_error


def can_fallback_hint(exc: BaseException) -> bool:
    return is_fallback_eligible(exc)
