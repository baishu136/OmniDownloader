"""跨平台共享的验证策略、PO Token 缓存、JS 运行时发现与安全 URL 校验。

设计原则：
- 默认零常驻服务、零重量级依赖；
- 复用 yt-dlp 官方 JS Challenge 与 PO Token Provider 框架；
- 严禁硬编码易失效令牌或默认向第三方发送会话凭据；
- 所有敏感值仅驻留进程内存，绝不写入日志或错误文本。
"""
from __future__ import annotations

import ipaddress
import os
from pathlib import Path
import shutil
import socket
import sys
import threading
import time
from typing import Dict, List, Optional, Tuple
from urllib.parse import urlsplit

import requests

from engine.media_errors import code as classify_error, sanitize

# YouTube 官方客户端兼容性矩阵：
# 严格按 yt-dlp SUPPORTS_COOKIES 划分，禁止把 Cookie 传给不支持 Cookie 的客户端。
YOUTUBE_ANON_CLIENT_PLANS: Tuple[Tuple[str, ...], ...] = (
    (),  # 默认策略（跟随 yt-dlp / 热更新内置默认）
    ("tv_samsung", "visionos", "web"),
    ("android_vr", "web_safari"),
    ("mweb", "web"),
)

YOUTUBE_AUTH_CLIENT_PLANS: Tuple[Tuple[str, ...], ...] = (
    (),  # 默认策略
    ("web_embedded", "tv_samsung", "web"),
    ("tv_downgraded", "web"),
    ("web_safari", "web"),
)

# 已知不接受 Cookie 的 YouTube 客户端，防止误配导致 yt-dlp 警告或请求失败
YOUTUBE_COOKIELESS_CLIENTS = frozenset({"android", "android_vr", "ios", "visionos", "tv_simply"})

# PO Token 用途（对齐 yt-dlp PoTokenContext）
PO_TOKEN_CONTEXTS = ("gvs", "player", "subs")

# 遇到以下错误时允许放弃当前直连回退到 yt-dlp；反之严禁盲目重试
NON_FALLBACK_ERROR_CODES = frozenset({
    "AUTH_REQUIRED",
    "CHALLENGE_REQUIRED",
    "RATE_LIMITED",
    "ACCESS_DENIED",
    "CONTENT_UNAVAILABLE",
    "MEDIA_ID_MISMATCH",
    "NO_MEDIA",
    "PREVIEW_ONLY",
    "COOKIE_INVALID",
    "DEPENDENCY_MISSING",
})


class TokenCache:
    """线程安全内存令牌缓存：按作用域隔离并支持 TTL 过期与主动失效刷新。"""

    def __init__(self, max_entries: int = 128) -> None:
        self._lock = threading.Lock()
        self._items: Dict[str, Tuple[float, object]] = {}
        self._max_entries = max(16, int(max_entries))

    def get(self, key: str) -> Optional[object]:
        now = time.monotonic()
        with self._lock:
            entry = self._items.get(key)
            if entry is None:
                return None
            expires_at, value = entry
            if expires_at <= now:
                self._items.pop(key, None)
                return None
            return value

    def set(self, key: str, value: object, ttl_seconds: float) -> None:
        ttl = max(1.0, float(ttl_seconds))
        expires_at = time.monotonic() + ttl
        with self._lock:
            if len(self._items) >= self._max_entries:
                now = time.monotonic()
                expired = [k for k, (exp, _) in self._items.items() if exp <= now]
                for k in expired:
                    self._items.pop(k, None)
                if len(self._items) >= self._max_entries:
                    oldest_key = min(self._items, key=lambda k: self._items[k][0])
                    self._items.pop(oldest_key, None)
            self._items[key] = (expires_at, value)

    def invalidate(self, key: Optional[str] = None, prefix: str = "") -> None:
        with self._lock:
            if key is not None:
                self._items.pop(key, None)
            elif prefix:
                for k in [k for k in self._items if k.startswith(prefix)]:
                    self._items.pop(k, None)
            else:
                self._items.clear()


# 全局内存令牌缓存（仅保存运行态公开/临时令牌，如 B站 WBI 公钥、buvid、PO Token 探测状态）
token_cache = TokenCache()


def discover_js_runtimes(base_dir: Optional[Path] = None, state_dir: Optional[Path] = None) -> Dict[str, Dict[str, str]]:
    """按优先级自动探测可用的 JavaScript 运行时，覆盖打包内置与系统 PATH（短缓存避免反复扫描磁盘）。"""
    from engine.engine_override import resolve_deno_path

    cache_key = f"js_runtimes|{base_dir or ''}|{state_dir or ''}|{os.environ.get('PATH', '')}"
    cached = token_cache.get(cache_key)
    if isinstance(cached, dict):
        return {k: dict(v) for k, v in cached.items()}

    found: Dict[str, Dict[str, str]] = {}
    deno = resolve_deno_path(base_dir, state_dir)
    if deno is not None:
        found["deno"] = {"path": str(deno)}
    else:
        sys_deno = shutil.which("deno")
        if sys_deno:
            found["deno"] = {"path": sys_deno}

    for name, bins in (("node", ("node", "node.exe")), ("bun", ("bun", "bun.exe")), ("quickjs", ("qjs", "qjs.exe"))):
        for binary in bins:
            resolved = shutil.which(binary)
            if resolved:
                found[name] = {"path": resolved}
                break
    token_cache.set(cache_key, found, ttl_seconds=60.0)
    return {k: dict(v) for k, v in found.items()}


def is_loopback_http_url(url: str) -> bool:
    """仅允许回环地址的本地 PO Token Provider，防止默认向外部服务发送请求或会话。"""
    try:
        parts = urlsplit(str(url or "").strip())
    except ValueError:
        return False
    if parts.scheme not in ("http", "https") or not parts.hostname:
        return False
    host = parts.hostname.lower()
    if host == "localhost":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def read_configured_po_tokens() -> Dict[str, str]:
    """读取用户显式通过环境变量提供的 YouTube PO Token（按 gvs / player / subs 区分）。"""
    tokens: Dict[str, str] = {}
    shared = os.environ.get("OMNI_YT_PO_TOKEN", "").strip()
    if shared:
        tokens["gvs"] = shared
    for ctx in PO_TOKEN_CONTEXTS:
        val = os.environ.get(f"OMNI_YT_PO_TOKEN_{ctx.upper()}", "").strip()
        if val:
            tokens[ctx] = val
    return tokens


def detect_local_pot_provider(force_refresh: bool = False) -> Dict[str, object]:
    """短缓存探测本地已部署的兼容 bgutil PO Token Provider（HTTP 或脚本模式）。

    不启动常驻服务、不向任何公网地址发送请求。
    """
    cache_key = "yt_pot_provider_probe"
    if not force_refresh:
        cached = token_cache.get(cache_key)
        if isinstance(cached, dict):
            return dict(cached)

    result: Dict[str, object] = {"mode": "none", "baseUrl": "", "scriptPath": ""}

    # 1. 优先检查用户显式指定的本地回环 HTTP Provider
    env_url = os.environ.get("OMNI_YT_POT_HTTP_URL", "").strip()
    candidates = [env_url] if env_url else ["http://127.0.0.1:4416"]
    for base in candidates:
        if not is_loopback_http_url(base):
            continue
        try:
            resp = requests.get(f"{base.rstrip('/')}/ping", timeout=0.15, allow_redirects=False)
            if resp.status_code < 500 and (
                "bgutil" in (resp.text or "").lower() or "server_uptime" in (resp.text or "").lower() or resp.status_code == 200
            ):
                result = {"mode": "http", "baseUrl": base.rstrip("/"), "scriptPath": ""}
                break
        except requests.RequestException:
            continue

    # 2. 其次检查本机已安装的 bgutil 脚本模式（无需常驻进程）
    if result["mode"] == "none":
        script_candidates: List[Path] = []
        env_script = os.environ.get("OMNI_YT_POT_SCRIPT_PATH", "").strip()
        if env_script:
            script_candidates.append(Path(env_script))
        home = Path.home()
        for rel in (
            home / "bgutil-ytdlp-pot-provider" / "server" / "build" / "generate_once.js",
            home / "bgutil-ytdlp-pot-provider" / "server" / "src" / "generate_once.ts",
        ):
            script_candidates.append(rel)
        for path in script_candidates:
            if path.is_file():
                result = {"mode": "script", "baseUrl": "", "scriptPath": str(path)}
                break

    # 未检测到本地 Provider 时使用更长的负缓存 TTL，避免反复触发回环超时拖慢解析
    ttl = 30.0 if result["mode"] != "none" else 120.0
    token_cache.set(cache_key, result, ttl_seconds=ttl)
    return dict(result)


def build_youtube_extractor_args(
    client_plan: Tuple[str, ...] = (),
    *,
    has_cookies: bool = False,
    po_tokens: Optional[Dict[str, str]] = None,
    pot_provider: Optional[Dict[str, object]] = None,
    visitor_data: str = "",
) -> Dict[str, Dict[str, List[str]]]:
    """生成严格匹配 Cookie 能力与 PO Token 上下文（GVS/Player/Subs）的 yt-dlp extractor_args。"""
    youtube_args: Dict[str, List[str]] = {}
    safe_clients = [
        c for c in client_plan
        if c and (not has_cookies or c not in YOUTUBE_COOKIELESS_CLIENTS)
    ]
    if safe_clients:
        youtube_args["player_client"] = safe_clients

    tokens = po_tokens or {}
    po_items: List[str] = []
    # 如果显式指定了客户端列表，为每个兼容客户端绑定对应上下文的 PO Token；
    # 默认客户端时按 web 绑定，兼容 yt-dlp 官方语法 <client>.<context>+<token>。
    target_clients = safe_clients or (["web_embedded", "web"] if has_cookies else ["web", "mweb"])
    for ctx in PO_TOKEN_CONTEXTS:
        tok = (tokens.get(ctx) or "").strip()
        if not tok:
            continue
        for client in target_clients:
            if has_cookies and client in YOUTUBE_COOKIELESS_CLIENTS:
                continue
            po_items.append(f"{client}.{ctx}+{tok}")
    if po_items:
        youtube_args["po_token"] = po_items
    if visitor_data.strip():
        youtube_args["visitor_data"] = [visitor_data.strip()]

    args: Dict[str, Dict[str, List[str]]] = {}
    if youtube_args:
        args["youtube"] = youtube_args

    provider = pot_provider or {}
    if provider.get("mode") == "http" and provider.get("baseUrl"):
        args["youtubepot-bgutilhttp"] = {"base_url": [str(provider["baseUrl"])]}
    elif provider.get("mode") == "script" and provider.get("scriptPath"):
        args["youtubepot-bgutilscript"] = {"script_path": [str(provider["scriptPath"])]}
    return args


def should_retry_youtube_client(error_text: str) -> bool:
    """仅对客户端兼容性/PO Token/Bot-Check/403 类失败切换客户端，避免对 404/私有视频盲目重试。"""
    lower = str(error_text or "").lower()
    err_code = classify_error(error_text)
    if err_code in ("CONTENT_UNAVAILABLE", "MEDIA_ID_MISMATCH", "PROXY_ERROR", "COOKIE_INVALID", "DEPENDENCY_MISSING", "RATE_LIMITED"):
        return False
    return any(needle in lower for needle in (
        "po token",
        "po_token",
        "gvs",
        "sabr",
        "sign in to confirm",
        "http error 403",
        "403 forbidden",
        "requested format is not available",
        "no video formats found",
        "no formats found",
        "n challenge",
        "challenge solving failed",
        "signature solving failed",
        "nsig",
        "signature extraction",
        "bot",
    ))


def check_ejs_compatibility(yt_dlp_mod, ejs_mod=None) -> Tuple[bool, str]:
    """校验 yt-dlp 内置 EJS vendor 版本要求与已安装 yt-dlp-ejs 是否匹配。"""
    try:
        from yt_dlp.extractor.youtube.jsc._builtin.vendor import _info as vendor_info
        expected = str(getattr(vendor_info, "VERSION", "") or "").strip()
    except Exception:
        return True, "vendor_info_unavailable"
    if not expected:
        return True, "no_expected_version"
    try:
        if ejs_mod is None:
            import yt_dlp_ejs as ejs_mod  # type: ignore
        actual = str(getattr(ejs_mod, "__version__", "") or "").strip()
        if not actual:
            import importlib.metadata
            actual = importlib.metadata.version("yt-dlp-ejs")
    except Exception:
        return False, f"missing yt-dlp-ejs (expected {expected})"
    if actual != expected:
        return False, f"yt-dlp-ejs mismatch: installed={actual}, expected={expected}"
    return True, f"ok:{actual}"


def validate_public_http_url(raw_url: str, *, allow_resolve: bool = True) -> str:
    """校验目标 URL 为公网 HTTP(S) 地址，阻断回环/内网/Link-Local/保留地址（防 SSRF）。"""
    clean = str(raw_url or "").strip()
    if clean.startswith("//"):
        clean = "https:" + clean
    parts = urlsplit(clean)
    if parts.scheme.lower() not in ("http", "https") or not parts.hostname:
        raise ValueError("仅支持有效的 HTTP/HTTPS 公网地址")
    if parts.username or parts.password:
        raise ValueError("地址不允许携带内嵌账号密码")
    host = parts.hostname.strip().lower()
    if host in ("localhost", "localhost.localdomain") or host.endswith(".localhost"):
        raise ValueError("禁止访问本地回环地址")

    def _is_forbidden(ip_obj) -> bool:
        return (
            ip_obj.is_private
            or ip_obj.is_loopback
            or ip_obj.is_link_local
            or ip_obj.is_multicast
            or ip_obj.is_reserved
            or ip_obj.is_unspecified
        )

    try:
        ip_val = ipaddress.ip_address(host)
        if _is_forbidden(ip_val):
            raise ValueError("禁止访问内网或保留地址")
        return clean
    except ValueError as exc:
        if "禁止访问" in str(exc):
            raise

    if allow_resolve:
        port = parts.port or (443 if parts.scheme.lower() == "https" else 80)
        dns_cache_key = f"public_dns_ok|{host}|{port}"
        if token_cache.get(dns_cache_key) is True:
            return clean
        try:
            infos = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM)
        except OSError as exc:
            raise ValueError("无法解析目标域名") from exc
        for info in infos:
            addr = info[4][0]
            try:
                if _is_forbidden(ipaddress.ip_address(addr)):
                    raise ValueError("目标域名解析到内网或保留地址")
            except ValueError as exc:
                if "目标域名" in str(exc):
                    raise
        token_cache.set(dns_cache_key, True, ttl_seconds=60.0)
    return clean


def safe_error_text(error: object) -> str:
    return sanitize(str(error or "")).strip()
