"""单元测试：平台验证策略、PO Token 上下文/缓存、JS 运行时发现、EJS 配套校验、SSRF 防护、Cookie 合并与脱敏。"""
from pathlib import Path
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from engine import auth_policy, media_errors
from core import custom_cookies


def test_youtube_client_cookie_matching_and_po_token_contexts():
    # 无 Cookie 时允许包含 android_vr / visionos，并正确绑定 gvs / player / subs PO Token
    args_anon = auth_policy.build_youtube_extractor_args(
        ("android_vr", "web"),
        has_cookies=False,
        po_tokens={"gvs": "GVS_TOK", "player": "PLY_TOK", "subs": "SUB_TOK"},
        pot_provider={"mode": "http", "baseUrl": "http://127.0.0.1:4416"},
    )
    assert args_anon["youtube"]["player_client"] == ["android_vr", "web"]
    po = args_anon["youtube"]["po_token"]
    assert "android_vr.gvs+GVS_TOK" in po
    assert "web.player+PLY_TOK" in po
    assert "web.subs+SUB_TOK" in po
    assert args_anon["youtubepot-bgutilhttp"]["base_url"] == ["http://127.0.0.1:4416"]

    # 有 Cookie 时禁止把 Cookie 传给无 Cookie 能力的客户端
    args_auth = auth_policy.build_youtube_extractor_args(
        ("android", "visionos", "web_embedded", "web"),
        has_cookies=True,
        po_tokens={"gvs": "GVS_TOK", "subs": "SUB_TOK"},
    )
    assert args_auth["youtube"]["player_client"] == ["web_embedded", "web"]
    assert all("android" not in item and "visionos" not in item for item in args_auth["youtube"]["po_token"])


def test_token_cache_ttl_and_invalidation():
    cache = auth_policy.TokenCache(max_entries=16)
    cache.set("k1", "v1", ttl_seconds=1.2)
    assert cache.get("k1") == "v1"
    cache.invalidate("k1")
    assert cache.get("k1") is None

    cache.set("pref:a", 1, ttl_seconds=5)
    cache.set("pref:b", 2, ttl_seconds=5)
    cache.set("other", 3, ttl_seconds=5)
    cache.invalidate(prefix="pref:")
    assert cache.get("pref:a") is None and cache.get("pref:b") is None
    assert cache.get("other") == 3

    cache.set("exp", "soon", ttl_seconds=1.0)
    time.sleep(1.05)
    assert cache.get("exp") is None


def test_discover_js_runtimes_finds_deno_and_system_node():
    runtimes = auth_policy.discover_js_runtimes(Path(__file__).resolve().parents[1])
    assert "deno" in runtimes
    assert Path(runtimes["deno"]["path"]).is_file()


def test_loopback_pot_guard_blocks_external_hosts():
    assert auth_policy.is_loopback_http_url("http://127.0.0.1:4416")
    assert auth_policy.is_loopback_http_url("http://localhost:4416")
    assert not auth_policy.is_loopback_http_url("https://evil.example.com:4416")
    assert not auth_policy.is_loopback_http_url("http://169.254.169.254/")


def test_validate_public_http_url_blocks_ssrf_targets():
    for bad in (
        "file:///etc/passwd",
        "http://127.0.0.1:8080/",
        "http://localhost/admin",
        "http://192.168.1.1/",
        "http://10.0.0.1/",
        "http://169.254.169.254/latest/meta-data/",
        "https://user:pass@example.com/",
    ):
        try:
            auth_policy.validate_public_http_url(bad, allow_resolve=False)
            assert False, f"should block {bad}"
        except ValueError:
            pass
    assert auth_policy.validate_public_http_url("https://example.com/a", allow_resolve=False) == "https://example.com/a"


def test_error_classification_and_sanitization():
    assert media_errors.code("ERROR: PO Token is required for GVS") == "TOKEN_MISSING"
    assert media_errors.code("No supported JavaScript runtime could be found") == "DEPENDENCY_MISSING"
    assert media_errors.code("Failed to connect via SOCKS proxy") == "PROXY_ERROR"
    assert media_errors.code("Sign in to confirm you're not a bot") == "CHALLENGE_REQUIRED"
    assert media_errors.code("ERROR: invalid Netscape format cookies file") == "COOKIE_INVALID"
    assert auth_policy.should_retry_youtube_client("ERROR: [youtube] jNQXAC9IVRw: No video formats found!")
    assert auth_policy.should_retry_youtube_client("n challenge solving failed")

    dirty = (
        "Cookie: SESSDATA=secret1; auth_token=secret2; ct0=secret3; po_token=secret4\n"
        "https://example.com/v?po_token=p1&x-bogus=xb1&a_bogus=ab1&mstoken=mt1&ok=1\n"
        ".youtube.com\tTRUE\t/\tTRUE\t4102444800\tSAPISID\tsapisid_secret"
    )
    clean = media_errors.sanitize(dirty)
    for secret in ("secret1", "secret2", "secret3", "secret4", "p1", "xb1", "ab1", "mt1", "sapisid_secret"):
        assert secret not in clean, f"leaked {secret} in {clean}"
    assert "ok=1" in clean


def test_custom_cookie_auth_keys_aligned():
    assert ("sessionid",) in custom_cookies.AUTH_KEY_GROUPS["抖音"]
    assert all("ttwid" not in group for group in custom_cookies.AUTH_KEY_GROUPS["抖音"])
    assert ("SAPISID", "__Secure-3PSID") in custom_cookies.AUTH_KEY_GROUPS["YouTube"]


def test_ejs_compatibility_check():
    import yt_dlp
    import yt_dlp_ejs
    ok, detail = auth_policy.check_ejs_compatibility(yt_dlp, yt_dlp_ejs)
    assert ok, detail

    class FakeEjs:
        __version__ = "0.0.1"
    bad_ok, bad_detail = auth_policy.check_ejs_compatibility(yt_dlp, FakeEjs)
    assert not bad_ok and "mismatch" in bad_detail


def test_cookie_file_for_fallback_to_custom_when_builtin_empty(monkeypatch):
    from core import session_store
    import contextlib

    with tempfile.TemporaryDirectory() as tmp:
        custom_store = custom_cookies.CustomCookieStore(Path(tmp))
        future = int(time.time()) + 3600 * 24
        text = f"# Netscape HTTP Cookie File\n.twitch.tv\tTRUE\t/\tTRUE\t{future}\tauth-token\tFIXTURE_TOK\n"
        custom_store.add(name="Twitch", url="https://www.twitch.tv/", content=text)

        @contextlib.contextmanager
        def empty_builtin(_site):
            yield None

        monkeypatch.setattr(session_store.sessions, "cookie_file", empty_builtin)
        with custom_cookies.cookie_file_for("Twitch", "https://www.twitch.tv/somechannel", store=custom_store) as path:
            assert path is not None
            content = Path(path).read_text("utf-8")
            assert content.count("# Netscape HTTP Cookie File") == 1
            assert "auth-token\tFIXTURE_TOK" in content


def test_disabled_platform_session_blocks_builtin_and_custom_cookies(monkeypatch):
    from core import session_store
    from core.session_store import SessionStore
    from engine import platforms as platforms_mod
    from engine.bilibili_extractor import BilibiliDirectExtractor

    with tempfile.TemporaryDirectory() as tmp:
        sess_store = SessionStore(tmp)
        custom_store = custom_cookies.CustomCookieStore(Path(tmp))
        future = int(time.time()) + 3600 * 24

        bili_text = f"# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t{future}\tSESSDATA\tBILI_BUILTIN\n"
        bili_custom = f"# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t{future}\tSESSDATA\tBILI_CUSTOM\n"
        sess_store.import_text("哔哩哔哩", bili_text)
        custom_store.add(name="BiliCustom", url="https://www.bilibili.com/", content=bili_custom)
        sess_store.set_enabled("哔哩哔哩", False)

        monkeypatch.setattr(session_store, "sessions", sess_store)
        monkeypatch.setattr(platforms_mod, "sessions", sess_store)
        monkeypatch.setattr(custom_cookies, "custom_cookies", custom_store)

        with custom_cookies.cookie_file_for("哔哩哔哩", "https://www.bilibili.com/video/BV1", store=custom_store) as path:
            assert path is None

        sess = platforms_mod.http("哔哩哔哩", "https://www.bilibili.com/video/BV1")
        try:
            assert not any(c.name == "SESSDATA" for c in sess.cookies)
        finally:
            sess.close()

        monkeypatch.setattr(BilibiliDirectExtractor, "_ensure_cookies", classmethod(lambda cls, force_refresh=False: None))
        header = BilibiliDirectExtractor._get_cookie_header()
        assert "SESSDATA=" not in header
        assert "BILI_BUILTIN" not in header and "BILI_CUSTOM" not in header


def test_js_runtime_and_public_dns_caching(monkeypatch):
    calls = []
    orig_which = auth_policy.shutil.which

    def counting_which(cmd):
        calls.append(cmd)
        return orig_which(cmd)

    auth_policy.token_cache.invalidate(prefix="js_runtimes|")
    monkeypatch.setattr(auth_policy.shutil, "which", counting_which)
    first = auth_policy.discover_js_runtimes()
    count_after_first = len(calls)
    second = auth_policy.discover_js_runtimes()
    assert first == second
    assert len(calls) == count_after_first and count_after_first > 0

    dns_calls = []

    def fake_getaddrinfo(host, port, type=0):
        dns_calls.append((host, port))
        return [(2, 1, 6, "", ("93.184.216.34", port))]

    auth_policy.token_cache.invalidate(prefix="public_dns_ok|")
    monkeypatch.setattr(auth_policy.socket, "getaddrinfo", fake_getaddrinfo)
    assert auth_policy.validate_public_http_url("https://cache-test.example/a.jpg") == "https://cache-test.example/a.jpg"
    assert auth_policy.validate_public_http_url("https://cache-test.example/b.jpg") == "https://cache-test.example/b.jpg"
    assert len(dns_calls) == 1
