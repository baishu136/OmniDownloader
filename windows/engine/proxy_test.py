"""One-shot proxy connectivity probes.

The test uses the requested proxy (or the saved route when omitted by the
caller), never modifies configuration, never sends cookies/authorization, and
classifies timeout, DNS, connection, proxy authentication, TLS and target
service failures with elapsed time. Results mask proxy credentials.
"""
from __future__ import annotations

import asyncio
from dataclasses import dataclass
import re
import socket
import time
from typing import Any, Dict, List, Optional, Sequence
from urllib.parse import urlsplit, urlunsplit

import requests

UA = "Mozilla/5.0 OmniDownloader-Connectivity"
DEFAULT_ENDPOINTS: List[Dict[str, str]] = [
    {"name": "国内站点", "url": "https://www.bilibili.com/", "platform": "国内站点"},
    {"name": "国际站点", "url": "https://www.gstatic.com/generate_204", "platform": "国际站点"},
    {"name": "X", "url": "https://x.com/", "platform": "X (Twitter)"},
    {"name": "Pixiv", "url": "https://www.pixiv.net/", "platform": "Pixiv"},
]


class ProxyConfigError(ValueError):
    pass


@dataclass(frozen=True)
class ProxyConfig:
    scheme: str
    host: str
    port: int
    userinfo: str
    normalized: str
    masked: str


def mask_proxy(text: str) -> str:
    raw = str(text or "").strip()
    if not raw:
        return ""
    try:
        parts = urlsplit(raw if "://" in raw else "http://" + raw)
        if parts.username is not None or parts.password is not None:
            host = parts.hostname or ""
            if ":" in host and not host.startswith("["):
                host = f"[{host}]"
            netloc = f"***@{host}" + (f":{parts.port}" if parts.port else "")
            return urlunsplit((parts.scheme, netloc, "", "", ""))
    except Exception:
        return "***"
    return raw


def parse_proxy(input_text: str) -> Optional[ProxyConfig]:
    text = str(input_text or "").strip()
    if not text:
        return None
    if any(char.isspace() for char in text):
        raise ProxyConfigError("代理地址中不能包含空格")
    try:
        parts = urlsplit(text if "://" in text else "http://" + text)
        port_value = parts.port
    except ValueError:
        raise ProxyConfigError("代理地址格式不正确，请输入主机和端口") from None
    scheme_raw = (parts.scheme or "").lower()
    if scheme_raw not in ("http", "https", "socks", "socks5", "socks5h"):
        raise ProxyConfigError("代理协议仅支持 HTTP、HTTPS 和 SOCKS5")
    if parts.path not in ("", "/") or parts.query or parts.fragment:
        raise ProxyConfigError("代理地址不能包含路径、查询参数或片段")
    if any(ord(char) < 0x20 for char in text):
        raise ProxyConfigError("代理地址包含无效控制字符")
    host = (parts.hostname or "").strip().lower()
    if not host:
        raise ProxyConfigError("请填写有效的代理主机地址；IPv6 地址需使用方括号")
    if not re.fullmatch(r"[a-z0-9._-]+|\[[0-9a-f:.]+\]|[0-9a-f:.]+", host):
        raise ProxyConfigError("代理主机地址格式无效")
    default_port = {"http": 8080, "https": 443, "socks": 1080, "socks5": 1080, "socks5h": 1080}[scheme_raw]
    port = default_port if port_value is None else int(port_value)
    if not 1 <= port <= 65535:
        raise ProxyConfigError("代理端口必须在 1–65535 之间")
    display_scheme = "socks5h" if scheme_raw in ("socks", "socks5", "socks5h") else scheme_raw
    host_display = f"[{host}]" if ":" in host and not host.startswith("[") else host
    userinfo = ""
    if parts.username is not None:
        userinfo = parts.netloc.rsplit("@", 1)[0]
    authority = f"{host_display}:{port}"
    normalized = urlunsplit((display_scheme, authority, "", "", ""))
    if userinfo:
        normalized = urlunsplit((display_scheme, f"{userinfo}@{host_display}:{port}", "", "", ""))
    masked = urlunsplit((display_scheme, (f"***@{host_display}:{port}" if userinfo else f"{host_display}:{port}"), "", "", ""))
    return ProxyConfig(scheme=display_scheme, host=host, port=port, userinfo=userinfo,
                       normalized=normalized, masked=masked)


def _result(name: str, reachable: bool, code: str, message: str, elapsed_ms: int, *, platform: str = "") -> dict:
    return {"name": name, "platform": platform or name, "reachable": bool(reachable),
            "code": code, "message": message, "elapsedMs": max(0, int(elapsed_ms))}


def classify_exception(error: BaseException, *, via_proxy: bool) -> tuple[str, str]:
    text = f"{type(error).__name__}: {error}".lower()
    if isinstance(error, (requests.exceptions.Timeout, socket.timeout, TimeoutError)) or \
            any(word in text for word in ("timed out", "timeout", "read timed out", "connect timeout")):
        return "TIMEOUT", "连接超时"
    if any(word in text for word in ("407", "proxy authentication required", "proxy auth", "authenticate")):
        return "PROXY_AUTH", "代理需要认证"
    if any(word in text for word in ("certificate_verify_failed", "certificate verify failed", "sslerror",
                                     "ssl:", "tls", "ssl handshake", "wrong version number")):
        return "TLS", "TLS 握手或证书验证失败"
    if any(word in text for word in ("name resolution", "nameresolutionerror", "failed to resolve",
                                     "getaddrinfo", "nodename nor servname", "unknown host", "temporary failure in name resolution")):
        return "DNS", "代理域名解析失败" if via_proxy else "域名解析失败"
    if any(word in text for word in ("connection refused", "actively refused", "10061", "econnrefused",
                                     "failed to establish a new connection", "newconnectionerror",
                                     "unable to connect to proxy", "connection reset", "10054",
                                     "remote end closed", "remotedisconnected")):
        if via_proxy:
            return "PROXY_UNREACHABLE", "连接被拒绝或代理未启动"
        return "CONNECTION_REFUSED", "连接被拒绝，目标服务未响应"
    if "socks" in text:
        return "PROXY_ERROR", "SOCKS 代理连接失败"
    if "proxy" in text:
        return "PROXY_ERROR", "代理连接失败"
    return "NETWORK", "网络连接失败"


def probe_endpoint(name: str, url: str, proxy_url: str, *, platform: str = "",
                   timeout: tuple[float, float] = (6.0, 6.0),
                   cancel_event=None, session_factory=None) -> dict:
    started = time.perf_counter()
    if cancel_event is not None and cancel_event.is_set():
        return _result(name, False, "CANCELLED", "已取消测试", 0, platform=platform)
    session = None
    try:
        session = session_factory() if session_factory is not None else requests.Session()
        session.trust_env = False
        session.cookies.clear()
        session.max_redirects = 0
        session.headers.clear()
        session.headers.update({"User-Agent": UA, "Accept": "*/*"})
        if proxy_url:
            session.proxies = {"http": proxy_url, "https": proxy_url}
        else:
            session.proxies = {}
        response = session.head(url, allow_redirects=False, timeout=timeout, stream=True)
        try:
            status = int(response.status_code)
        finally:
            response.close()
        elapsed = (time.perf_counter() - started) * 1000
        if cancel_event is not None and cancel_event.is_set():
            return _result(name, False, "CANCELLED", "已取消测试", elapsed, platform=platform)
        if status == 407:
            return _result(name, False, "PROXY_AUTH", "代理需要认证", elapsed, platform=platform)
        if 200 <= status < 400:
            return _result(name, True, "CONNECTED", "连接成功", elapsed, platform=platform)
        return _result(name, False, "TARGET_SERVICE", f"已连接，站点返回 HTTP {status}", elapsed, platform=platform)
    except BaseException as error:
        elapsed = (time.perf_counter() - started) * 1000
        if isinstance(error, asyncio.CancelledError):
            raise
        code, message = classify_exception(error, via_proxy=bool(proxy_url))
        return _result(name, False, code, message, elapsed, platform=platform)
    finally:
        if session is not None:
            try:
                session.close()
            except Exception:
                pass


async def test_proxy(proxy_input: Optional[str], *, endpoints: Optional[Sequence[Any]] = None,
                     cancel_event: Optional[asyncio.Event] = None,
                     timeout: tuple[float, float] = (6.0, 6.0),
                     session_factory=None) -> dict:
    started = time.perf_counter()
    config = parse_proxy(proxy_input or "")
    proxy_url = config.normalized if config else ""
    selected = list(endpoints) if endpoints is not None else list(DEFAULT_ENDPOINTS)
    normalized_endpoints: List[Dict[str, str]] = []
    for index, item in enumerate(selected):
        if isinstance(item, dict):
            name = str(item.get("name") or f"测试站点 {index + 1}")
            url = str(item.get("url") or "")
            platform = str(item.get("platform") or name)
        else:
            name, url = str(item[0]), str(item[1])
            platform = name
        if not url.startswith(("http://", "https://")):
            raise ProxyConfigError("测试站点地址无效")
        normalized_endpoints.append({"name": name, "url": url, "platform": platform})
    thread_cancel = None
    if cancel_event is not None:
        import threading
        thread_cancel = threading.Event()
    tasks = [
        asyncio.create_task(asyncio.to_thread(
            probe_endpoint, item["name"], item["url"], proxy_url, platform=item["platform"],
            timeout=timeout, cancel_event=thread_cancel, session_factory=session_factory))
        for item in normalized_endpoints
    ]
    try:
        results = await asyncio.gather(*tasks)
    except asyncio.CancelledError:
        if cancel_event is not None:
            cancel_event.set()
        if thread_cancel is not None:
            thread_cancel.set()
        for task in tasks:
            if not task.done():
                task.cancel()
        raise
    elapsed = (time.perf_counter() - started) * 1000
    return {
        "valid": True,
        "proxy": config.masked if config else "",
        "direct": config is None,
        "elapsedMs": max(0, int(elapsed)),
        "results": results,
        "allReachable": all(item["reachable"] for item in results),
    }
