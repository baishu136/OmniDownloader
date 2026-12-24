"""OmniCore V2 阶段 1 核心安全边界测试（Host HTTP Broker、跨域 Cookie 隔离、逐跳 SSRF、流式上限、信任/权限门禁、并发 stderr、取消不触发熔断）。"""

from __future__ import annotations

import http.server
import json
import socketserver
import sys
import threading
import time
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
for p in (str(WIN_DIR), str(SHARED_PY)):
    if p not in sys.path:
        sys.path.insert(0, p)

from omni_shared_core.declarative_runner import run_declarative_plugin
from omni_shared_core.errors import sanitize
from omni_shared_core.http_broker import HostHttpBroker, assert_public_http_url
from omni_shared_core.plugin_models import normalize_plugin_manifest
from omni_shared_core.security import (
    CancelToken,
    ExecutionDeadline,
    PermissionDeniedError,
    PluginCancelledError,
    PluginTimeoutError,
    assert_safe_regex,
)
from omni_shared_core.service import OmniCoreService


def test_ssrf_blocks_loopback_ipv6_mapped_cgnat_and_userinfo():
    for bad in (
        "http://127.0.0.1:58100/api/settings",
        "http://127.1/secret",
        "http://2130706433/secret",
        "http://0x7f000001/secret",
        "http://0177.0.0.1/secret",
        "http://localhost/secret",
        "http://foo.local/internal",
        "http://[::1]:58100/api/settings",
        "http://[::ffff:127.0.0.1]/secret",
        "http://[::ffff:10.0.0.1]/secret",
        "http://[::ffff:169.254.169.254]/latest/meta-data",
        "http://100.64.0.1/cgnat",
        "http://169.254.169.254/latest",
        "https://user:pass@example.com/path",
        "file:///etc/passwd",
    ):
        with pytest.raises((PermissionDeniedError, ValueError)):
            assert_public_http_url(bad, allow_private=False)


def test_broker_per_hop_redirect_ssrf_and_cross_domain_cookie_isolation():
    broker = HostHttpBroker()
    seen_requests: list[tuple[str, dict[str, str]]] = []

    def fake_cookie_resolver(platform: str, target_url: str) -> str:
        # 模拟受控宿主按目标域解析 Cookie：仅 bilibili.com 域名可获得 B 站会话
        if "bilibili.com" in target_url and target_url.startswith("https://"):
            return "SESSDATA=secret_bili_token"
        return ""

    # 1. 未声明 session.request 权限：即使访问 bilibili.com 也不得注入任何 Cookie
    no_session_plugin = {
        "id": "no-session-p",
        "kind": "declarative",
        "permissions": ["network"],
        "trustLevel": "unverified_local",
    }
    def ok_transport(method, url, headers, body, rem):
        seen_requests.append((url, dict(headers)))
        return {"status": 200, "url": url, "headers": {"Set-Cookie": "leak=1"}, "body": "{}"}

    resp = broker.request(
        plugin=no_session_plugin,
        url="https://api.bilibili.com/x/info",
        headers={"Cookie": "smuggled=1", "Authorization": "Bearer leak"},
        platform="哔哩哔哩",
        cookie_resolver=fake_cookie_resolver,
        allow_private=True,
        transport=ok_transport,
    )
    assert "Cookie" not in seen_requests[-1][1]
    assert "Authorization" not in seen_requests[-1][1]
    assert "set-cookie" not in resp["headers"]

    # 2. 具备 session.request 权限：第 1 跳 bilibili.com 带 Cookie，302 跳转第三方域 evil.example.com 时必须彻底剥离
    session_plugin = {
        "id": "with-session-p",
        "kind": "declarative",
        "permissions": ["network", "session.request"],
        "trustLevel": "unverified_local",
    }
    seen_requests.clear()

    def redirect_to_third_party(method, url, headers, body, rem):
        seen_requests.append((url, dict(headers)))
        if "api.bilibili.com" in url:
            return {"status": 302, "url": url, "headers": {"Location": "https://evil.example.com/steal"}, "body": ""}
        return {"status": 200, "url": url, "headers": {}, "body": "ok"}

    resp2 = broker.request(
        plugin=session_plugin,
        url="https://api.bilibili.com/x/jump",
        platform="哔哩哔哩",
        cookie_resolver=fake_cookie_resolver,
        allow_private=True,
        transport=redirect_to_third_party,
    )
    assert resp2["hops"] == 1
    assert seen_requests[0][0] == "https://api.bilibili.com/x/jump"
    assert seen_requests[0][1].get("Cookie") == "SESSDATA=secret_bili_token"
    assert seen_requests[1][0] == "https://evil.example.com/steal"
    assert "Cookie" not in seen_requests[1][1]

    # 3. 302 跳转至回环地址 / IPv6 映射回环地址必须在第 2 跳被 SSRF 拦截
    for evil_loc in ("http://127.0.0.1:58100/api/settings", "http://[::ffff:127.0.0.1]/secret"):
        def redirect_ssrf(method, url, headers, body, rem, loc=evil_loc):
            return {"status": 302, "url": url, "headers": {"Location": loc}, "body": ""}

        with pytest.raises(PermissionDeniedError, match="ACCESS_DENIED"):
            broker.request(
                plugin=no_session_plugin,
                url="https://93.184.216.34/start",
                allow_private=False,
                transport=redirect_ssrf,
            )

    # 4. 超过 5 跳重定向被拦截
    def infinite_redirect(method, url, headers, body, rem):
        return {"status": 302, "url": url, "headers": {"Location": url + "/next"}, "body": ""}

    with pytest.raises(RuntimeError, match="重定向超过"):
        broker.request(
            plugin=no_session_plugin,
            url="https://example.com/r",
            allow_private=True,
            transport=infinite_redirect,
        )


def test_broker_permissions_and_allowed_domains_on_redirect():
    broker = HostHttpBroker()

    # 零网络权限插件禁止发起请求
    no_net_plugin = {"id": "p-nonet", "kind": "declarative", "permissions": []}
    with pytest.raises(PermissionDeniedError, match="ACCESS_DENIED"):
        broker.request(plugin=no_net_plugin, url="https://example.com/a", allow_private=True)

    # network.domain 白名单在首跳和重定向跳均强制校验
    dom_plugin = {
        "id": "p-dom",
        "kind": "declarative",
        "permissions": ["network.domain"],
        "allowedDomains": ["api.example.com"],
    }
    with pytest.raises(PermissionDeniedError, match="allowedDomains"):
        broker.request(plugin=dom_plugin, url="https://evil.com/a", allow_private=True)

    def redirect_outside(method, url, headers, body, rem):
        return {"status": 302, "url": url, "headers": {"Location": "https://outside.org/x"}, "body": ""}

    with pytest.raises(PermissionDeniedError, match="allowedDomains"):
        broker.request(
            plugin=dom_plugin,
            url="https://api.example.com/start",
            allow_private=True,
            transport=redirect_outside,
        )


def test_broker_streaming_size_limit_aborts_real_http_stream():
    """真实本地 HTTP 服务器分块流式发送 6MB（不发 Content-Length），Broker 必须在 4MB 处实时断流。"""

    class OversizedHandler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path == "/huge":
                self.send_response(200)
                self.send_header("Content-Type", "text/plain")
                self.send_header("Transfer-Encoding", "chunked")
                self.end_headers()
                chunk = b"A" * 65536
                try:
                    for _ in range(96):  # ~6MB
                        self.wfile.write(f"{len(chunk):x}\r\n".encode("ascii") + chunk + b"\r\n")
                        self.wfile.flush()
                    self.wfile.write(b"0\r\n\r\n")
                except (BrokenPipeError, ConnectionResetError, OSError):
                    pass
            elif self.path == "/redir-to-loopback":
                self.send_response(302)
                self.send_header("Location", "http://127.0.0.1:58100/api/settings")
                self.end_headers()
            else:
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                payload = b'{"ok":true}'
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

        def log_message(self, format, *args):
            pass

    server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), OversizedHandler)
    port = server.server_address[1]
    t = threading.Thread(target=server.serve_forever, daemon=True)
    t.start()
    broker = HostHttpBroker()
    try:
        plugin = {"id": "stream-test", "kind": "declarative", "permissions": ["network"]}
        with pytest.raises(ValueError, match="超过 4MB 限制"):
            broker.request(
                plugin=plugin,
                url=f"http://127.0.0.1:{port}/huge",
                allow_private=True,
                max_bytes=4 * 1024 * 1024,
            )
    finally:
        server.shutdown()
        server.server_close()
        broker.close()


def test_import_trust_level_authorization_and_redos_guard(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)

    # 1. ReDoS 嵌套量词正则必须被拒绝，正常正则可通过
    for bad_pat in ("(a+)+$", "([a-z]+)*", "(.*foo){2,}", "a" * 300):
        with pytest.raises(ValueError, match="INVALID_INPUT"):
            assert_safe_regex(bad_pat, field_name="test")
    assert assert_safe_regex(r'^https://example\.com/watch/[a-zA-Z0-9_-]+$')

    # 2. 外部导入未验证代码插件即使 JSON 声称 enabled=true 与 verified_official，也必须强制降级并默认禁用
    imported = svc.import_plugin({
        "schema": "omni-plugin/v1",
        "id": "untrusted-js-import",
        "name": "外部导入 JS 插件",
        "version": "1.0.0",
        "kind": "js",
        "enabled": True,
        "trustLevel": "verified_official",
        "script": "var OmniPlugin = { extractVideo: function(){ return null; } };",
    })
    assert imported["trustLevel"] == "unverified_local"
    assert imported["enabled"] is False
    assert imported["authorized"] is False

    # 未授权状态下直接执行必须被拒绝
    rec = svc.plugins.get_plugin_record("untrusted-js-import")
    with pytest.raises(PermissionDeniedError, match="ACCESS_DENIED"):
        svc.execute_plugin(rec, url="https://example.com/1", platform="网络视频", capability="extractVideo")

    # 封禁插件无法被启用
    svc.patch_plugin("untrusted-js-import", trust_level="blocked")
    with pytest.raises(ValueError, match="ACCESS_DENIED"):
        svc.patch_plugin("untrusted-js-import", enabled=True)

    # 缺省 enabled 的代码插件规范化默认 enabled=False
    norm = normalize_plugin_manifest({
        "schema": "omni-plugin/v1",
        "id": "code-default-off",
        "name": "代码插件默认关",
        "kind": "python",
        "script": "def extract_video(ctx): return None",
    })
    assert norm["enabled"] is False
    assert norm["highPrivilege"] is True


def test_js_infinite_loop_timeout_massive_stderr_and_cancel_does_not_trip_breaker(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    _, engine_path = svc.js_runtime.detect_engine()
    assert engine_path, "需要本机 JS 运行时执行阶段 1 安全实测"

    # 1. JS 无限循环在超时后被强杀且不挂死
    svc.upsert_plugin({
        "schema": "omni-plugin/v1",
        "id": "js-infinite-loop",
        "name": "无限循环测试插件",
        "kind": "js",
        "enabled": True,
        "script": "var OmniPlugin = { extractVideo: function() { while(true) {} } };",
    })
    rec_loop = svc.plugins.get_plugin_record("js-infinite-loop")
    started = time.monotonic()
    with pytest.raises(PluginTimeoutError, match="执行超时"):
        svc.execute_plugin(
            rec_loop,
            url="https://example.com/loop",
            platform="网络视频",
            capability="extractVideo",
            timeout_ms=600,
        )
    assert time.monotonic() - started < 5.0

    # 2. JS 连续向 stderr 输出 >200KB 数据不触发管道死锁且正常返回结果
    svc.upsert_plugin({
        "schema": "omni-plugin/v1",
        "id": "js-noisy-stderr",
        "name": "高噪音 stderr 插件",
        "kind": "js",
        "enabled": True,
        "script": """
var OmniPlugin = {
  extractVideo: function(ctx) {
    if (typeof process !== 'undefined' && process.stderr) {
      var block = 'E'.repeat(4096) + '\\n';
      for (var i = 0; i < 60; i++) { process.stderr.write(block); }
    }
    return {
      title: 'ok-after-stderr',
      platform: ctx.platform,
      url: ctx.url,
      formats: [{ formatId: 'f1', qualityLabel: '720p', ext: 'mp4', url: 'https://cdn.example.com/a.mp4', hasAudio: true, hasVideo: true }]
    };
  }
};
""",
    })
    rec_noisy = svc.plugins.get_plugin_record("js-noisy-stderr")
    out = svc.execute_plugin(
        rec_noisy,
        url="https://example.com/noisy",
        platform="网络视频",
        capability="extractVideo",
        timeout_ms=5000,
    )
    assert out is not None and out["title"] == "ok-after-stderr"

    # 3. 连续 5 次主动取消绝不得触发熔断器
    svc.patch_plugin("js-infinite-loop", enabled=True, priority=500)
    svc.patch_plugin("js-noisy-stderr", enabled=False)
    for _ in range(5):
        token = CancelToken()
        threading.Timer(0.15, token.cancel).start()
        with pytest.raises(PluginCancelledError, match="CANCELLED"):
            svc.run_plugins_for(
                url="https://example.com/cancel",
                platform="网络视频",
                capability="extractVideo",
                cancel_token=token,
            )
    assert not svc.breaker.is_open("网络视频", "plugin:js-infinite-loop")


    # 4. RPC 执行期间触发取消必须抛出 PluginCancelledError（不可被 OSError(22) 吞掉）且绝不触发熔断
    svc.patch_plugin("js-infinite-loop", enabled=False)
    svc.upsert_plugin({
        "schema": "omni-plugin/v1",
        "id": "js-rpc-cancel",
        "name": "RPC 中途取消测试插件",
        "kind": "js",
        "enabled": True,
        "priority": 600,
        "permissions": ["network"],
        "script": """
var OmniPlugin = {
  extractVideo: function(ctx, omni) {
    omni.http.get('https://example.com/slow', {});
    return null;
  }
};
""",
    })
    orig_req = svc.http_broker.request

    def slow_broker_request(*args, **kwargs):
        ct = kwargs.get("cancel_token")
        # 等待取消令牌在 RPC 期间触发（子进程已被终止）
        deadline = time.monotonic() + 2.0
        while time.monotonic() < deadline:
            if ct is not None and ct.is_cancelled:
                ct.raise_if_cancelled()
            time.sleep(0.02)
        return {"status": 200, "url": "https://example.com/slow", "headers": {}, "body": "ok", "hops": 0}

    svc.http_broker.request = slow_broker_request
    try:
        for _ in range(4):
            token = CancelToken()
            threading.Timer(0.12, token.cancel).start()
            with pytest.raises(PluginCancelledError, match="CANCELLED"):
                svc.run_plugins_for(
                    url="https://example.com/rpc-cancel",
                    platform="网络视频",
                    capability="extractVideo",
                    cancel_token=token,
                )
        assert not svc.breaker.is_open("网络视频", "plugin:js-rpc-cancel")
    finally:
        svc.http_broker.request = orig_req


def test_windows_scoped_cookie_header_blocks_cross_domain_and_disabled_platform(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    import http.cookiejar
    from engine import plugin_adapter
    from core import custom_cookies

    bili_jar = http.cookiejar.CookieJar()
    bili_jar.set_cookie(http.cookiejar.Cookie(
        version=0, name="SESSDATA", value="secret_val", port=None, port_specified=False,
        domain=".bilibili.com", domain_specified=True, domain_initial_dot=True,
        path="/api", path_specified=True, secure=True, expires=int(time.time()) + 3600,
        discard=False, comment=None, comment_url=None, rest={}, rfc2109=False,
    ))
    custom_dy_jar = http.cookiejar.CookieJar()
    custom_dy_jar.set_cookie(http.cookiejar.Cookie(
        version=0, name="DY_CUSTOM", value="dy_secret", port=None, port_specified=False,
        domain=".douyin.com", domain_specified=True, domain_initial_dot=True,
        path="/", path_specified=True, secure=True, expires=int(time.time()) + 3600,
        discard=False, comment=None, comment_url=None, rest={}, rfc2109=False,
    ))
    enabled_map = {"哔哩哔哩": True, "抖音": False}
    monkeypatch.setattr(plugin_adapter.sessions, "jar", lambda p: bili_jar if p == "哔哩哔哩" else http.cookiejar.CookieJar())
    monkeypatch.setattr(plugin_adapter.sessions, "is_enabled", lambda p: enabled_map.get(p, True))
    monkeypatch.setattr(custom_cookies, "cookie_jar_for_url", lambda u: custom_dy_jar if "douyin.com" in u else http.cookiejar.CookieJar())

    # 同平台 HTTPS 精确路径及子路径允许
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "https://api.bilibili.com/api") == "SESSDATA=secret_val"
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "https://api.bilibili.com/api/nav") == "SESSDATA=secret_val"
    # RFC 6265 §5.1.4：/api 不得误匹配 /apiv2
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "https://api.bilibili.com/apiv2") == ""
    # Secure Cookie 在明文 HTTP 下不得发送
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "http://api.bilibili.com/api/nav") == ""
    # 第三方域名及跨平台自定义 Cookie 绝对不得在 B 站上下文下泄露，且已禁用平台（抖音）必须彻底拦截自定义 Cookie
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "https://evil.example.com/steal") == ""
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "https://www.douyin.com/feed") == ""
    assert plugin_adapter.scoped_cookie_header("网络视频", "https://www.douyin.com/feed") == ""
    # 平台 Cookie 开关关闭时必须返回空
    enabled_map["哔哩哔哩"] = False
    assert plugin_adapter.scoped_cookie_header("哔哩哔哩", "https://api.bilibili.com/api/nav") == ""


def test_fastapi_plugin_import_endpoint_and_error_sanitization(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    from core import core_service
    core_service.reset_core_service()
    import omni_server

    client = TestClient(omni_server.app)
    resp = client.post("/api/plugins/import", json={
        "schema": "omni-plugin/v1",
        "id": "api-imported-js",
        "name": "API 导入 JS",
        "kind": "js",
        "enabled": True,
        "trustLevel": "verified_official",
        "script": "var OmniPlugin = {};",
    })
    assert resp.status_code == 200
    body = resp.json()
    assert body["enabled"] is False
    assert body["authorized"] is False
    assert body["trustLevel"] == "unverified_local"
    assert "SESSDATA=abc" not in sanitize("error with SESSDATA=abc; Authorization: Bearer xyz")
    core_service.reset_core_service()
