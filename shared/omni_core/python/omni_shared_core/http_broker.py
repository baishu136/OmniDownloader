"""统一 Host HTTP Broker（Python / Windows / Android Python 共用）。

安全边界：
- 强制校验插件权限（network / network.domain / session.request）与 allowedDomains；
- 禁用自动重定向，手工逐跳（≤5 跳）重验协议、内嵌凭据、DNS/IPv4/IPv6-mapped SSRF；
- 仅在具备 session.request 权限时，按每一跳实际目标 URL 动态解析受控 Cookie，
  严禁跨域名转发 Cookie 或 Authorization；
- 复用有界无 Cookie 连接池，流式限流响应体大小（超限立即断流），完整继承执行期限与取消令牌。
"""

from __future__ import annotations

import http.cookiejar
import ipaddress
import socket
import threading
from collections import OrderedDict
from typing import Any, Callable, Optional
from urllib.parse import urljoin, urlsplit

import requests
from requests.adapters import HTTPAdapter

from .errors import sanitize
from .security import (
    CancelToken,
    ExecutionDeadline,
    PermissionDeniedError,
    PluginCancelledError,
    PluginTimeoutError,
    assert_plugin_authorized,
    effective_permissions,
    host_matches_domain,
    normalize_allowed_domains,
)

MAX_RESPONSE_BYTES = 4 * 1024 * 1024
MAX_REDIRECT_HOPS = 5
_CGNAT_NET = ipaddress.ip_network("100.64.0.0/10")
_REDIRECT_STATUSES = frozenset({301, 302, 303, 307, 308})
_FORBIDDEN_REQ_HEADERS = frozenset({"cookie", "cookie2", "authorization", "proxy-authorization", "host"})
DEFAULT_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)


class _RejectAllCookies(http.cookiejar.DefaultCookiePolicy):
    """彻底禁止复用 Session 缓存任何服务端 Set-Cookie，防止跨请求或跨插件凭据串流。"""

    def set_ok(self, cookie, request):  # type: ignore[override]
        return False

    def return_ok(self, cookie, request):  # type: ignore[override]
        return False


def _is_non_public_ip(ip_obj: ipaddress.IPv4Address | ipaddress.IPv6Address) -> bool:
    if isinstance(ip_obj, ipaddress.IPv6Address):
        if ip_obj.ipv4_mapped is not None:
            return _is_non_public_ip(ip_obj.ipv4_mapped)
        if ip_obj.sixtofour is not None and _is_non_public_ip(ip_obj.sixtofour):
            return True
        if ip_obj.teredo is not None:
            server_ip, client_ip = ip_obj.teredo
            if _is_non_public_ip(server_ip) or _is_non_public_ip(client_ip):
                return True
    if isinstance(ip_obj, ipaddress.IPv4Address) and ip_obj in _CGNAT_NET:
        return True
    return bool(
        ip_obj.is_private
        or ip_obj.is_loopback
        or ip_obj.is_link_local
        or ip_obj.is_reserved
        or ip_obj.is_multicast
        or ip_obj.is_unspecified
    )


def assert_public_http_url(url: str, *, allow_private: bool = False) -> str:
    """校验 HTTP(S) 协议、禁止内嵌凭据、阻止本地/私网/IPv6 映射/DNS 解析内网地址。"""
    cleaned = str(url or "").strip()
    parsed = urlsplit(cleaned)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise ValueError("[INVALID_INPUT] 仅支持有效的 HTTP/HTTPS 链接")
    if parsed.username is not None or parsed.password is not None:
        raise PermissionDeniedError("[ACCESS_DENIED] 插件禁止访问包含内嵌账号密码的 URL")
    if allow_private:
        return cleaned

    host = parsed.hostname.strip().lower().rstrip(".")
    if (
        host in ("localhost", "localhost.localdomain")
        or host.endswith(".local")
        or host.endswith(".localhost")
        or host.endswith(".internal")
    ):
        raise PermissionDeniedError("[ACCESS_DENIED] 插件禁止访问本地或内网地址")

    try:
        ip_literal = ipaddress.ip_address(host)
    except ValueError:
        ip_literal = None

    # 补充 socket.inet_aton 校验，拦截 127.1 / 2130706433 / 0x7f000001 / 0177.0.0.1 等非标准 IPv4 字面量
    if ip_literal is None:
        try:
            packed_v4 = socket.inet_aton(host)
            ip_literal = ipaddress.IPv4Address(packed_v4)
        except OSError:
            ip_literal = None

    if ip_literal is not None:
        if _is_non_public_ip(ip_literal):
            raise PermissionDeniedError("[ACCESS_DENIED] 插件禁止访问私网或回环 IP")
        return cleaned

    try:
        infos = socket.getaddrinfo(
            host,
            parsed.port or (443 if parsed.scheme == "https" else 80),
            type=socket.SOCK_STREAM,
        )
        for info in infos:
            ip_str = str(info[4][0]).split("%", 1)[0]
            ip_obj = ipaddress.ip_address(ip_str)
            if _is_non_public_ip(ip_obj):
                raise PermissionDeniedError("[ACCESS_DENIED] 插件目标域名解析到私网或回环地址")
    except PermissionDeniedError:
        raise
    except OSError:
        # 代理或离线测试环境本地 DNS 可能不可达，交由外层代理或传输层处理
        pass
    return cleaned


class HostHttpBroker:
    """统一宿主 HTTP 代理：权限控制、逐跳重定向 SSRF/Cookie 隔离、有界连接池与流式限流。"""

    def __init__(self, *, max_pool_sessions: int = 8):
        self._max_pool_sessions = max(1, int(max_pool_sessions))
        self._lock = threading.Lock()
        self._sessions: OrderedDict[str, requests.Session] = OrderedDict()

    def _get_session(self, proxy: str) -> requests.Session:
        key = str(proxy or "").strip()
        with self._lock:
            existing = self._sessions.get(key)
            if existing is not None:
                self._sessions.move_to_end(key)
                return existing
            sess = requests.Session()
            sess.trust_env = False
            sess.cookies.set_policy(_RejectAllCookies())
            adapter = HTTPAdapter(pool_connections=4, pool_maxsize=8, max_retries=0)
            sess.mount("http://", adapter)
            sess.mount("https://", adapter)
            if key:
                sess.proxies = {"http": key, "https": key}
            self._sessions[key] = sess
            while len(self._sessions) > self._max_pool_sessions:
                _, evicted = self._sessions.popitem(last=False)
                try:
                    evicted.close()
                except Exception:
                    pass
            return sess

    def close(self) -> None:
        with self._lock:
            for sess in self._sessions.values():
                try:
                    sess.close()
                except Exception:
                    pass
            self._sessions.clear()

    def request(
        self,
        *,
        plugin: dict[str, Any],
        url: str,
        method: str = "GET",
        headers: Optional[dict[str, Any]] = None,
        body: Any = None,
        platform: str = "",
        proxy: str = "",
        cookie_resolver: Optional[Callable[[str, str], str]] = None,
        deadline: Optional[ExecutionDeadline] = None,
        cancel_token: Optional[CancelToken] = None,
        allow_private: bool = False,
        max_bytes: int = MAX_RESPONSE_BYTES,
        max_redirects: int = MAX_REDIRECT_HOPS,
        transport: Optional[Callable[[str, str, dict[str, str], Any, float], dict[str, Any]]] = None,
    ) -> dict[str, Any]:
        assert_plugin_authorized(plugin)
        pid = str(plugin.get("id") or "unknown")
        perms = effective_permissions(plugin)
        has_network = "network" in perms
        has_domain_net = "network.domain" in perms
        if not has_network and not has_domain_net:
            raise PermissionDeniedError(f"[ACCESS_DENIED] 插件 {pid} 未声明 network 权限，禁止发起网络请求")

        allowed_domains = normalize_allowed_domains(plugin)
        if has_domain_net and not has_network and not allowed_domains:
            raise PermissionDeniedError(f"[ACCESS_DENIED] 插件 {pid} 使用 network.domain 权限但未配置 allowedDomains")

        can_use_session = "session.request" in perms
        current_method = str(method or "GET").strip().upper()
        if current_method not in ("GET", "POST", "HEAD"):
            raise ValueError(f"[INVALID_INPUT] 不支持的 HTTP 方法: {current_method}")

        base_headers: dict[str, str] = {}
        for k, v in (headers or {}).items():
            key_str = str(k).strip()
            if not key_str or key_str.lower() in _FORBIDDEN_REQ_HEADERS:
                continue
            base_headers[key_str] = str(v)

        current_url = str(url or "").strip()
        current_body = body

        for hop in range(max_redirects + 1):
            if deadline is not None:
                rem_sec = deadline.check(cancel_token, label=f"plugin:{pid}")
            else:
                if cancel_token is not None:
                    cancel_token.raise_if_cancelled()
                rem_sec = 15.0

            current_url = assert_public_http_url(current_url, allow_private=allow_private)
            hop_host = (urlsplit(current_url).hostname or "").lower()
            if allowed_domains and not any(host_matches_domain(hop_host, dom) for dom in allowed_domains):
                raise PermissionDeniedError(
                    f"[ACCESS_DENIED] 插件 {pid} 目标域名 {hop_host} 不在 allowedDomains 许可范围内"
                )

            hop_headers = {"User-Agent": DEFAULT_UA, **base_headers}
            # 仅在插件获得 session.request 权限时，按当前跳真实目标 URL 动态解析受控 Cookie
            if can_use_session and cookie_resolver is not None:
                scoped_cookie = str(cookie_resolver(platform, current_url) or "").strip()
                if scoped_cookie:
                    hop_headers["Cookie"] = scoped_cookie

            if transport is not None:
                raw_resp = transport(current_method, current_url, hop_headers, current_body, rem_sec)
                status = int(raw_resp.get("status", 200))
                resp_headers = {str(k).lower(): str(v) for k, v in (raw_resp.get("headers") or {}).items()}
                location = resp_headers.get("location", "").strip()
                if status in _REDIRECT_STATUSES and location:
                    if hop >= max_redirects:
                        raise RuntimeError(f"[PLUGIN_ERROR] 插件 {pid} 重定向超过 {max_redirects} 跳上限")
                    current_url = urljoin(current_url, location)
                    if status == 303 or (status in (301, 302) and current_method == "POST"):
                        current_method = "GET"
                        current_body = None
                    continue
                body_text = str(raw_resp.get("body") or "")
                if len(body_text.encode("utf-8")) > max_bytes:
                    raise ValueError(f"[PLUGIN_ERROR] 插件响应体超过 {max_bytes // (1024 * 1024)}MB 限制")
                safe_headers = {k: v for k, v in resp_headers.items() if k not in ("set-cookie", "set-cookie2")}
                return {
                    "status": status,
                    "url": str(raw_resp.get("url") or current_url),
                    "headers": safe_headers,
                    "body": body_text,
                    "hops": hop,
                }

            sess = self._get_session(proxy)
            conn_timeout = min(10.0, max(0.2, rem_sec))
            read_timeout = max(0.2, rem_sec)
            res: Optional[requests.Response] = None
            unregister = lambda: None
            try:
                res = sess.request(
                    current_method,
                    current_url,
                    headers=hop_headers,
                    data=current_body,
                    timeout=(conn_timeout, read_timeout),
                    stream=True,
                    allow_redirects=False,
                )
                if cancel_token is not None:
                    active_res = res
                    unregister = cancel_token.register(lambda: active_res.close())
                    cancel_token.raise_if_cancelled()

                status = int(res.status_code)
                resp_headers = {k.lower(): v for k, v in res.headers.items()}
                location = resp_headers.get("location", "").strip()
                if status in _REDIRECT_STATUSES and location:
                    res.close()
                    if hop >= max_redirects:
                        raise RuntimeError(f"[PLUGIN_ERROR] 插件 {pid} 重定向超过 {max_redirects} 跳上限")
                    current_url = urljoin(current_url, location)
                    if status == 303 or (status in (301, 302) and current_method == "POST"):
                        current_method = "GET"
                        current_body = None
                    continue

                # 预检 Content-Length 避免无谓下载明显超限的响应
                cl_raw = resp_headers.get("content-length", "").strip()
                if cl_raw.isdigit() and int(cl_raw) > max_bytes:
                    res.close()
                    raise ValueError(f"[PLUGIN_ERROR] 插件响应体超过 {max_bytes // (1024 * 1024)}MB 限制")

                chunks = bytearray()
                for chunk in res.iter_content(65536):
                    if cancel_token is not None:
                        cancel_token.raise_if_cancelled()
                    if deadline is not None:
                        deadline.check(cancel_token, label=f"plugin:{pid}")
                    if not chunk:
                        continue
                    if len(chunks) + len(chunk) > max_bytes:
                        res.close()
                        raise ValueError(f"[PLUGIN_ERROR] 插件响应体超过 {max_bytes // (1024 * 1024)}MB 限制")
                    chunks.extend(chunk)

                safe_headers = {k: v for k, v in resp_headers.items() if k not in ("set-cookie", "set-cookie2")}
                return {
                    "status": status,
                    "url": current_url,
                    "headers": safe_headers,
                    "body": chunks.decode(res.encoding or "utf-8", errors="replace"),
                    "hops": hop,
                }
            except (PluginCancelledError, PluginTimeoutError, PermissionDeniedError, ValueError):
                raise
            except requests.Timeout as exc:
                if cancel_token is not None and cancel_token.is_cancelled:
                    raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}") from exc
                raise PluginTimeoutError(f"[PLUGIN_ERROR] 插件网络请求超时: {sanitize(exc)}") from exc
            except requests.RequestException as exc:
                if cancel_token is not None and cancel_token.is_cancelled:
                    raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}") from exc
                raise RuntimeError(f"[NETWORK_ERROR] 插件网络请求失败: {sanitize(exc)}") from exc
            finally:
                unregister()
                if res is not None:
                    try:
                        res.close()
                    except Exception:
                        pass

        raise RuntimeError(f"[PLUGIN_ERROR] 插件 {pid} 重定向超过 {max_redirects} 跳上限")


_default_broker_lock = threading.Lock()
_default_broker: Optional[HostHttpBroker] = None


def get_default_http_broker() -> HostHttpBroker:
    global _default_broker
    with _default_broker_lock:
        if _default_broker is None:
            _default_broker = HostHttpBroker()
        return _default_broker
