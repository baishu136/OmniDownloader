"""跨端统一错误脱敏、错误码归类、四位数字码映射与回退边界。"""

from __future__ import annotations

import re
from typing import Any, Optional

_NETSCAPE_COOKIE_ROW = re.compile(
    r"(?im)((?:#HttpOnly_)?\.?[a-z0-9_-]+(?:\.[a-z0-9_-]+)*(?:\t|\\t)(?:TRUE|FALSE)(?:\t|\\t)[^\r\n]*?(?:\t|\\t)(?:TRUE|FALSE)(?:\t|\\t)[0-9]*(?:\t|\\t)[^\r\n]*?(?:\t|\\t))[^\r\n]*"
)
_HEADER_SECRET = re.compile(
    r"(?i)\b(cookie|cookie2|set-cookie|authorization|proxy-authorization|x-api-key|x-csrf-token|x-guest-token|x-ig-app-id|x-twitch-integrity|client-integrity)\s*:\s*[^\r\n]+"
)
_QUERY_SECRET = re.compile(
    r"(?i)([?&](?:[^=&\s]*(?:token|po_token|pot|visitor_data|sign|signature|secret|auth|key|sessdata|bili_jct|dedeuserid|buvid3|buvid4|w_rid|wts|x-bogus|a_bogus|mstoken|xsec_token|expire|passToken)[^=&\s]*)=)[^&\s#]+"
)
_COOKIE_KV_SECRET = re.compile(
    r"(?i)\b(sessdata|bili_jct|dedeuserid|buvid3|buvid4|sapisid|__secure-1psid|__secure-3psid|__secure-1papisid|__secure-3papisid|login_info|auth_token|auth-token|ct0|sessionid|sessionid_ss|web_session|c_user|xs|sub|phpsessid|passToken|kuaishou\.server\.web_st|kuaishou\.server\.webday7_st|reddit_session|po_token|pot|visitor_data|x-bogus|a_bogus|mstoken|xsec_token|user_pkey|pkey)=([^;\s&\"']+)"
)

DEFAULT_NON_FALLBACK_CODES = frozenset({
    "AUTH_REQUIRED",
    "CHALLENGE_REQUIRED",
    "ACCESS_DENIED",
    "RATE_LIMITED",
    "CONTENT_UNAVAILABLE",
    "NO_MEDIA",
    "NETWORK_ERROR",
    "PROXY_ERROR",
    "CANCELLED",
})

DEFAULT_NUMERIC_CODES = {
    "EXPORT_FAILED": 5001,
    "PREVIEW_ONLY": 2003,
    "MEDIA_ID_MISMATCH": 2004,
    "MEDIA_UNCONFIRMED": 2004,
    "BROWSER_ASSIST_REQUIRED": 2002,
    "ACCESS_DENIED": 2003,
    "ACCESS_UNCONFIRMED": 2003,
    "AUTH_REQUIRED": 2002,
    "TOKEN_MISSING": 2002,
    "COOKIE_INVALID": 5010,
    "CHALLENGE_REQUIRED": 2002,
    "RATE_LIMITED": 2003,
    "PROXY_ERROR": 1004,
    "NETWORK_ERROR": 1003,
    "SOURCE_EXPIRED": 1003,
    "QUALITY_UNAVAILABLE": 2006,
    "NO_MEDIA": 2004,
    "CONTENT_UNAVAILABLE": 2004,
    "DEPENDENCY_MISSING": 4003,
    "ENGINE_UNAVAILABLE": 4003,
    "POSTPROCESS_FAILED": 2006,
    "PLUGIN_ERROR": 3011,
    "CANCELLED": 2006,
    "EXTRACTOR_CHANGED": 2006,
    "UNKNOWN": 5099,
}

_FALLBACK_MATCH_RULES = (
    (("invalid netscape format", "does not look like a netscape", "failed to load cookies", "cookieloaderror", "http.cookiejar.loaderror"), "COOKIE_INVALID"),
    (("isn't available to everyone", "can't be seen by certain audiences", "not available to everyone",
      "unable to access the reddit api", "your ip address is unable to access", "blocked by network security",
      "your account does not have access", "does not have access to this",
      "vod_manifest_restricted", "unauthorized_entitlements",
      "this video is available to this channel's members",
      "-6004", "可疑违规", "已限制播放"), "ACCESS_DENIED"),
    (("tunnel connection failed", "unable to connect to proxy", "proxyerror", "https proxy", "socks proxy", "socks5", "proxy authentication"), "PROXY_ERROR"),
    (("no video could be found", "there is no video in this post"), "MEDIA_UNCONFIRMED"),
    (("no supported javascript runtime", "ejs is not installed", "yt-dlp-ejs", "javascript runtime", "module not found", "no module named", "ffmpeg not found"), "DEPENDENCY_MISSING"),
    (("po token", "po_token", "client-integrity", "client integrity", "guest token", "gvs token", "sabr"), "TOKEN_MISSING"),
    (("not a bot", "captcha", "challenge", "precondition failed", "412 client error", "verify you are human"), "CHALLENGE_REQUIRED"),
    (("login", "log in", "logged into", "sign in", "authentication", "cookies are needed", "http error 401"), "AUTH_REQUIRED"),
    (("429", "rate limit", "too many requests"), "RATE_LIMITED"),
    (("requested format",), "QUALITY_UNAVAILABLE"),
    (("timeout", "timed out", "connection", "proxy", "unexpected_eof", "unexpected eof", "eof occurred", "server disconnected"), "NETWORK_ERROR"),
    (("deleted", "unavailable", "404", "private video"), "CONTENT_UNAVAILABLE"),
    (("open failed: enoent", "no such file or directory", "filenotfounderror", "enoent",
      "winerror 2", "winerror 3", "winerror 5", "winerror 32", "winerror 112", "winerror 206",
      "no space left on device", "enospc", "permission denied", "read-only file system", "file name too long",
      "系统找不到指定", "拒绝访问", "磁盘空间不足", "文件名或扩展名太长"), "EXPORT_FAILED"),
)


def sanitize(text: Any) -> str:
    """脱敏 Cookie、Token、URL 凭据与敏感请求头，防止日志和 UI 泄露。"""
    value = str(text or "")
    value = _NETSCAPE_COOKIE_ROW.sub(r"\1***", value)
    value = _HEADER_SECRET.sub(r"\1: ***", value)
    value = re.sub(r"(?i)(https?://)[^/\s@]+@", r"\1***@", value)
    value = _QUERY_SECRET.sub(r"\1***", value)
    return _COOKIE_KV_SECRET.sub(r"\1=***", value)


def code(text: Any, *, catalog: Optional[dict[str, Any]] = None) -> str:
    """按统一规则将异常或错误文案归类为标准字符串错误码。"""
    raw = str(text or "")
    match = re.search(r"\[([A-Z_]+)\]", raw)
    if match:
        return match[1]
    lower = raw.lower()
    for needles, err_code in _FALLBACK_MATCH_RULES:
        if any(needle in lower for needle in needles):
            return err_code
    if catalog and isinstance(catalog.get("errors"), dict):
        for err_code, meta in catalog["errors"].items():
            matchers = (meta or {}).get("matchers") or []
            if any(str(m).lower() in lower for m in matchers if m):
                return str(err_code)
    return "EXTRACTOR_CHANGED"


def numeric_code(text_or_code: Any, *, catalog: Optional[dict[str, Any]] = None) -> int:
    """映射到对齐 Windows OmniErrorCatalog / Android MediaErrors 的四位数字码。"""
    raw = str(text_or_code or "").strip()
    err_code = raw if raw in DEFAULT_NUMERIC_CODES else code(raw, catalog=catalog)
    if catalog and isinstance(catalog.get("errors"), dict):
        entry = catalog["errors"].get(err_code)
        if isinstance(entry, dict) and isinstance(entry.get("numericCode"), int):
            return entry["numericCode"]
    return DEFAULT_NUMERIC_CODES.get(err_code, 5099)


def non_fallback_codes(catalog: Optional[dict[str, Any]] = None) -> frozenset[str]:
    if catalog and isinstance(catalog.get("nonFallbackCodes"), list):
        return frozenset(str(c) for c in catalog["nonFallbackCodes"] if c)
    return DEFAULT_NON_FALLBACK_CODES


def is_fallback_eligible(exc_or_code: Any, *, catalog: Optional[dict[str, Any]] = None) -> bool:
    if isinstance(exc_or_code, (TimeoutError, ConnectionError)):
        return False
    err_code = str(exc_or_code) if isinstance(exc_or_code, str) and exc_or_code.isupper() else code(exc_or_code, catalog=catalog)
    return err_code not in non_fallback_codes(catalog)
