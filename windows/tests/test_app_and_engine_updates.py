import hashlib
import io
import zipfile
from fastapi.testclient import TestClient
from engine import engine_override, engine_updater, service_features
from omni_server import app


def _build_wheel_bytes(files: dict[str, str]) -> tuple[bytes, str]:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as zf:
        for name, content in files.items():
            zf.writestr(name, content)
    data = buf.getvalue()
    return data, hashlib.sha256(data).hexdigest()


def test_winui_update_selection_and_sha256_parsing(monkeypatch):
    monkeypatch.setattr("engine.service_features.VERSION", "1.7.65")
    releases = [
        {
            "tag_name": "v1.7.66",
            "draft": False,
            "prerelease": False,
            "body": "### 新特性\n- 自动更新",
            "published_at": "2026-12-06T00:00:00Z",
            "html_url": "https://github.com/baishu136/OmniDownloader/releases/tag/v1.7.66",
            "assets": [
                {
                    "name": "OmniDownloader_Web-1.7.66.zip",
                    "browser_download_url": "https://github.com/baishu136/OmniDownloader/releases/download/v1.7.66/OmniDownloader_Web-1.7.66.zip",
                    "size": 1000,
                },
                {
                    "name": "OmniDownloader-1.7.66-Windows-x64.zip",
                    "browser_download_url": "https://github.com/baishu136/OmniDownloader/releases/download/v1.7.66/OmniDownloader-1.7.66-Windows-x64.zip",
                    "size": 98765432,
                },
                {
                    "name": "SHA256SUMS-1.7.66.txt",
                    "browser_download_url": "https://github.com/baishu136/OmniDownloader/releases/download/v1.7.66/SHA256SUMS-1.7.66.txt",
                    "size": 120,
                },
            ],
        }
    ]

    web_res = service_features.select_update(releases, target="web")
    assert web_res is not None and web_res["version"] == "1.7.66"

    winui_res = service_features.select_update(releases, target="winui", current_version="1.7.65")
    assert winui_res is not None
    assert winui_res["version"] == "1.7.66"
    assert winui_res["assetName"] == "OmniDownloader-1.7.66-Windows-x64.zip"
    assert winui_res["sha256Url"].endswith("SHA256SUMS-1.7.66.txt")
    assert service_features.select_update(releases, target="winui", current_version="1.7.66") is None


def test_winui_version_restart_does_not_offer_legacy_build():
    def release(version):
        name = f"OmniDownloader-{version}-Windows-x64.zip"
        url = f"https://github.com/baishu136/OmniDownloader/releases/download/v{version}/{name}"
        return {"tag_name": f"v{version}", "assets": [{"name": name, "browser_download_url": url}]}

    history = [release("1.0.0"), release("1.7.65")]
    assert service_features.select_update(history, "winui", "1.0.0") is None
    history.insert(0, release("1.0.1"))
    assert service_features.select_update(history, "winui", "1.0.0")["version"] == "1.0.1"
    assert service_features.select_update(history, "winui", "1.0.1") is None


def test_engine_override_activation_and_auto_rollback(tmp_path, monkeypatch):
    pkg = tmp_path / "engine_override" / "versions" / "9999.01.01+1.0.0" / "packages"
    (pkg / "yt_dlp").mkdir(parents=True)
    (pkg / "yt_dlp" / "__init__.py").write_text("BROKEN =", encoding="utf-8")

    engine_override.write_override_manifest(
        {"status": "active", "yt_dlp": "9999.01.01", "packagesDir": str(pkg)},
        state_dir=tmp_path,
    )
    # 损坏的覆盖包在激活阶段即被发现：自动回退（无 previous 时回退出内置版）并拉黑坏版本
    import sys
    saved_engine_modules = {k: v for k, v in list(sys.modules.items()) if k == "yt_dlp" or k.startswith(("yt_dlp.", "yt_dlp_ejs"))}
    activated = engine_override.activate_engine_override(state_dir=tmp_path, force_in_test=True)
    assert activated is None
    assert engine_override.read_override_manifest(state_dir=tmp_path)["status"] == "failed"
    assert "9999.01.01" in engine_override.read_bad_versions(state_dir=tmp_path)
    assert str(pkg.resolve()) not in sys.path
    assert not any(isinstance(f, engine_override._OverrideMetaPathFinder) for f in sys.meta_path)
    sys.modules.update(saved_engine_modules)


def test_engine_override_meta_path_precedes_frozen_finder(tmp_path, monkeypatch):
    pkg = tmp_path / "engine_override" / "versions" / "2099.02.02" / "packages"
    (pkg / "yt_dlp").mkdir(parents=True)
    (pkg / "yt_dlp" / "__init__.py").write_text("YoutubeDL = object\nfrom . import version\n", encoding="utf-8")
    (pkg / "yt_dlp" / "version.py").write_text("__version__ = '2099.02.02'\n", encoding="utf-8")
    (pkg / "yt_dlp-2099.02.02.dist-info").mkdir(parents=True)
    (pkg / "yt_dlp-2099.02.02.dist-info" / "METADATA").write_text("Metadata-Version: 2.1\nName: yt-dlp\nVersion: 2099.02.02\n", encoding="utf-8")
    engine_override.write_override_manifest(
        {"status": "active", "yt_dlp": "2099.02.02", "packagesDir": str(pkg)},
        state_dir=tmp_path,
    )

    class BlockingFrozenFinder:
        def find_spec(self, fullname, path=None, target=None):
            if fullname == "yt_dlp":
                raise AssertionError("BlockingFrozenFinder must not intercept before _OverrideMetaPathFinder")
            return None
        def find_distributions(self, context=None):
            return ()

    import importlib.metadata
    import sys
    for k in [m for m in sys.modules if m == "yt_dlp" or m.startswith("yt_dlp.")]:
        monkeypatch.delitem(sys.modules, k, raising=False)
    monkeypatch.setattr(sys, "meta_path", [BlockingFrozenFinder(), *sys.meta_path])
    monkeypatch.setattr(sys, "path", list(sys.path))

    saved_engine_modules = {k: v for k, v in list(sys.modules.items()) if k == "yt_dlp" or k.startswith(("yt_dlp.", "yt_dlp_ejs"))}
    try:
        activated = engine_override.activate_engine_override(state_dir=tmp_path, force_in_test=True)
        assert activated == str(pkg.resolve())
        ver = engine_override.verify_override_or_rollback(state_dir=tmp_path)
        assert ver == "2099.02.02"
        assert importlib.metadata.version("yt-dlp") == "2099.02.02"
        assert engine_override.get_installed_package_version("yt-dlp") == "2099.02.02"
    finally:
        # 激活现在会真正导入覆盖包：清理时同时移除查找器、sys.path 与模块缓存，避免污染后续用例
        engine_override._deactivate_override()
        for k in [m for m in sys.modules if m == "yt_dlp" or m.startswith("yt_dlp.")]:
            sys.modules.pop(k, None)


def test_engine_updater_installs_verified_wheel_and_defers_when_busy(tmp_path, monkeypatch):
    ytdlp_bytes, ytdlp_sha = _build_wheel_bytes({
        "yt_dlp/__init__.py": "YoutubeDL = object\n",
        "yt_dlp/version.py": "__version__ = '2027.01.02'\n",
        "yt_dlp-2027.01.02.dist-info/METADATA": "Name: yt-dlp\nVersion: 2027.01.02\n",
    })
    ejs_bytes, ejs_sha = _build_wheel_bytes({
        "yt_dlp_ejs/__init__.py": "__version__ = '0.9.1'\n",
        "yt_dlp_ejs-0.9.1.dist-info/METADATA": "Name: yt-dlp-ejs\nVersion: 0.9.1\n",
    })

    pypi_map = {
        "yt-dlp": {
            "info": {"version": "2027.01.02", "requires_python": ">=3.10"},
            "releases": {
                "2027.01.02": [
                    {
                        "filename": "yt_dlp-2027.01.02-py3-none-any.whl",
                        "url": "https://files.pythonhosted.org/packages/yt_dlp-2027.01.02-py3-none-any.whl",
                        "digests": {"sha256": ytdlp_sha},
                        "size": len(ytdlp_bytes),
                        "yanked": False,
                    }
                ]
            },
        },
        "yt-dlp-ejs": {
            "info": {"version": "0.9.1", "requires_python": ">=3.10"},
            "releases": {
                "0.9.1": [
                    {
                        "filename": "yt_dlp_ejs-0.9.1-py3-none-any.whl",
                        "url": "https://files.pythonhosted.org/packages/yt_dlp_ejs-0.9.1-py3-none-any.whl",
                        "digests": {"sha256": ejs_sha},
                        "size": len(ejs_bytes),
                        "yanked": False,
                    }
                ]
            },
        },
    }

    class FakeResp:
        def __init__(self, json_data=None, raw_bytes=b""):
            self._json = json_data
            self._raw = raw_bytes
        def raise_for_status(self): pass
        def json(self): return self._json
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def iter_content(self, chunk_size=65536):
            yield self._raw

    def fake_get(url, **kwargs):
        if url.endswith("/yt-dlp/json"):
            return FakeResp(json_data=pypi_map["yt-dlp"])
        if url.endswith("/yt-dlp-ejs/json"):
            return FakeResp(json_data=pypi_map["yt-dlp-ejs"])
        if url.endswith("yt_dlp-2027.01.02-py3-none-any.whl"):
            return FakeResp(raw_bytes=ytdlp_bytes)
        if url.endswith("yt_dlp_ejs-0.9.1-py3-none-any.whl"):
            return FakeResp(raw_bytes=ejs_bytes)
        raise AssertionError(f"Unexpected URL {url}")

    monkeypatch.setattr(engine_updater.requests, "get", fake_get)
    engine_updater._check_cache.clear()

    # 1. 有活动任务时仅下载并暂存 staged.json，不覆盖 active.json
    busy_res = engine_updater.apply_engine_update(check_active_fn=lambda: True, state_dir=tmp_path)
    assert busy_res["status"] == "deferred_active_tasks"
    assert busy_res["restartRequired"] is False
    assert engine_override.read_override_manifest(tmp_path, "staged.json")["yt_dlp"] == "2027.01.02"

    # 2. 空闲时升级并标记待重启激活
    idle_res = engine_updater.apply_engine_update(check_active_fn=lambda: False, state_dir=tmp_path)
    assert idle_res["status"] == "ready_to_restart"
    assert idle_res["restartRequired"] is True
    active = engine_override.read_override_manifest(tmp_path, "active.json")
    assert active["status"] == "active"
    assert active["yt_dlp"] == "2027.01.02"

    # 3. 回滚禁用覆盖包
    rb = engine_updater.rollback_engine_override(state_dir=tmp_path)
    assert rb["status"] == "rolled_back"
    assert engine_override.read_override_manifest(tmp_path, "active.json")["status"] == "disabled"


def test_engine_update_routes_check_and_auth(monkeypatch):
    monkeypatch.setattr(
        "engine.engine_updater.check_engine_updates",
        lambda **kwargs: {
            "currentYtDlp": "2026.10.26",
            "latestYtDlp": "2026.12.05",
            "currentEjs": "0.8.0",
            "latestEjs": "0.8.0",
            "ytDlpUpdateAvailable": True,
            "ejsUpdateAvailable": False,
            "updateAvailable": True,
            "hasActiveTasks": False,
            "isUpdating": False,
            "activeOverrideVersion": "",
            "stagedVersion": "",
            "overrideStatus": "none",
            "lastCheckedAt": "2026-12-05T14:00:00Z",
            "lastError": "",
        },
    )
    with TestClient(app) as client:
        r = client.get("/api/engine/updates?force=true")
        assert r.status_code == 200
        assert r.json()["latestYtDlp"] == "2026.12.05"
        assert client.post("/api/engine/updates/apply", headers={"Origin": "https://untrusted.test"}).status_code == 403


def _fake_http(monkeypatch, routes):
    class FakeResp:
        def __init__(self, json_data=None, raw_bytes=b"", text=""):
            self._json = json_data
            self._raw = raw_bytes
            self.text = text

        def raise_for_status(self):
            pass

        def json(self):
            return self._json

        def __enter__(self):
            return self

        def __exit__(self, *args):
            pass

        def iter_content(self, chunk_size=65536):
            yield self._raw

    def fake_get(url, **kwargs):
        for suffix, payload in routes.items():
            if suffix in url:
                kind, value = payload
                if kind == "json":
                    return FakeResp(json_data=value)
                if kind == "text":
                    return FakeResp(text=value)
                return FakeResp(raw_bytes=value)
        raise AssertionError(f"Unexpected URL {url}")

    monkeypatch.setattr(engine_updater.requests, "get", fake_get)


def test_engine_nightly_channel_and_sha2_sums(tmp_path, monkeypatch):
    ytdlp_bytes, ytdlp_sha = _build_wheel_bytes({
        "yt_dlp/__init__.py": "YoutubeDL = object\n",
        "yt_dlp/version.py": "__version__ = '2027.03.01.010203'\n",
        "yt_dlp-2027.03.01.010203.dist-info/METADATA": "Name: yt-dlp\nVersion: 2027.03.01.010203\n",
    })
    ejs_bytes, ejs_sha = _build_wheel_bytes({
        "yt_dlp_ejs/__init__.py": "__version__ = '0.9.1'\n",
        "yt_dlp_ejs-0.9.1.dist-info/METADATA": "Name: yt-dlp-ejs\nVersion: 0.9.1\n",
    })
    nightly_asset = "yt_dlp-2027.03.01.010203-py3-none-any.whl"
    stable_info = {
        "info": {"version": "2026.12.01", "requires_python": ">=3.10"},
        "releases": {
            "2026.12.01": [
                {
                    "filename": "yt_dlp-2026.12.01-py3-none-any.whl",
                    "url": "https://files.pythonhosted.org/packages/yt_dlp-2026.12.01-py3-none-any.whl",
                    "digests": {"sha256": ytdlp_sha},
                    "size": len(ytdlp_bytes),
                    "yanked": False,
                }
            ]
        },
    }
    ejs_info = {
        "info": {"version": "0.9.1", "requires_python": ">=3.10"},
        "releases": {
            "0.9.1": [
                {
                    "filename": "yt_dlp_ejs-0.9.1-py3-none-any.whl",
                    "url": "https://files.pythonhosted.org/packages/yt_dlp_ejs-0.9.1-py3-none-any.whl",
                    "digests": {"sha256": ejs_sha},
                    "size": len(ejs_bytes),
                    "yanked": False,
                }
            ]
        },
    }
    nightly_release = {
        "tag_name": "2027.03.01.010203",
        "assets": [
            {
                "name": nightly_asset,
                "browser_download_url": f"https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/download/2027.03.01.010203/{nightly_asset}",
                "size": len(ytdlp_bytes),
            },
            {
                "name": "SHA2-256SUMS",
                "browser_download_url": "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/download/2027.03.01.010203/SHA2-256SUMS",
                "size": 200,
            },
        ],
    }

    _fake_http(
        monkeypatch,
        {
            "api.github.com/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest": ("json", nightly_release),
            "SHA2-256SUMS": ("text", f"{ytdlp_sha}  {nightly_asset}\n"),
            "/yt-dlp-ejs/json": ("json", ejs_info),
            "/yt-dlp/json": ("json", stable_info),
            nightly_asset: ("bytes", ytdlp_bytes),
            "yt_dlp_ejs-0.9.1-py3-none-any.whl": ("bytes", ejs_bytes),
        },
    )
    monkeypatch.setattr(engine_updater, "_smoke_test_staging", lambda *_a, **_k: (True, ""))
    engine_updater._check_cache.clear()

    nightly = engine_updater.check_engine_updates(state_dir=tmp_path, force=True, channel="nightly")
    assert nightly["channel"] == "nightly"
    assert nightly["latestYtDlp"] == "2027.03.01.010203"
    assert nightly["ytDlpWheel"]["sha256"] == ytdlp_sha
    assert nightly["updateAvailable"] is True

    applied = engine_updater.apply_engine_update(check_active_fn=lambda: False, state_dir=tmp_path, channel="nightly")
    assert applied["status"] == "ready_to_restart"
    assert applied["channel"] == "nightly"
    active = engine_override.read_override_manifest(tmp_path, "active.json")
    assert active["channel"] == "nightly"

    # 切回 stable：即使版本号更旧也视为显式通道切换，可回退安装
    engine_updater._check_cache.clear()
    stable = engine_updater.check_engine_updates(state_dir=tmp_path, force=True, channel="stable")
    assert stable["channel"] == "stable"
    assert stable["channelSwitched"] is True
    assert stable["ytDlpUpdateAvailable"] is True

    # 坏版本黑名单：命中后不再提示该版本
    engine_updater.mark_bad_version("2027.03.01.010203", "boom", tmp_path)
    engine_updater._check_cache.clear()
    blocked = engine_updater.check_engine_updates(state_dir=tmp_path, force=True, channel="nightly")
    assert blocked["blacklisted"] is True
    assert blocked["ytDlpUpdateAvailable"] is False


def test_engine_smoke_failure_keeps_active_and_blacklists(tmp_path, monkeypatch):
    ytdlp_bytes, ytdlp_sha = _build_wheel_bytes({
        "yt_dlp/__init__.py": "YoutubeDL = object\n",
        "yt_dlp/version.py": "__version__ = '2027.04.04'\n",
        "yt_dlp-2027.04.04.dist-info/METADATA": "Name: yt-dlp\nVersion: 2027.04.04\n",
    })
    ejs_bytes, ejs_sha = _build_wheel_bytes({
        "yt_dlp_ejs/__init__.py": "__version__ = '0.9.2'\n",
        "yt_dlp_ejs-0.9.2.dist-info/METADATA": "Name: yt-dlp-ejs\nVersion: 0.9.2\n",
    })
    _fake_http(
        monkeypatch,
        {
            "/yt-dlp/json": ("json", {
                "info": {"version": "2027.04.04", "requires_python": ">=3.10"},
                "releases": {"2027.04.04": [{
                    "filename": "yt_dlp-2027.04.04-py3-none-any.whl",
                    "url": "https://files.pythonhosted.org/packages/yt_dlp-2027.04.04-py3-none-any.whl",
                    "digests": {"sha256": ytdlp_sha},
                    "size": len(ytdlp_bytes),
                    "yanked": False,
                }]},
            }),
            "/yt-dlp-ejs/json": ("json", {
                "info": {"version": "0.9.2", "requires_python": ">=3.10"},
                "releases": {"0.9.2": [{
                    "filename": "yt_dlp_ejs-0.9.2-py3-none-any.whl",
                    "url": "https://files.pythonhosted.org/packages/yt_dlp_ejs-0.9.2-py3-none-any.whl",
                    "digests": {"sha256": ejs_sha},
                    "size": len(ejs_bytes),
                    "yanked": False,
                }]},
            }),
            "yt_dlp-2027.04.04-py3-none-any.whl": ("bytes", ytdlp_bytes),
            "yt_dlp_ejs-0.9.2-py3-none-any.whl": ("bytes", ejs_bytes),
        },
    )
    monkeypatch.setattr(engine_updater, "_smoke_test_staging", lambda *_a, **_k: (False, "import failed"))
    engine_updater._check_cache.clear()

    import pytest
    with pytest.raises(ValueError, match="引擎自检失败"):
        engine_updater.apply_engine_update(check_active_fn=lambda: False, state_dir=tmp_path)

    assert engine_override.read_override_manifest(tmp_path, "active.json") == {}
    bad = engine_updater.read_bad_versions(tmp_path)
    assert "2027.04.04" in bad
    assert "import failed" in bad["2027.04.04"]["reason"]


def test_engine_override_rolls_back_to_previous_slot(tmp_path, monkeypatch):
    import sys

    good = tmp_path / "engine_override" / "versions" / "2099.05.05" / "packages"
    (good / "yt_dlp").mkdir(parents=True)
    (good / "yt_dlp" / "__init__.py").write_text("YoutubeDL = object\nfrom . import version\n", encoding="utf-8")
    (good / "yt_dlp" / "version.py").write_text("__version__ = '2099.05.05'\n", encoding="utf-8")
    engine_override.write_override_manifest(
        {"status": "active", "yt_dlp": "2099.05.05", "packagesDir": str(good)},
        state_dir=tmp_path,
        filename="previous.json",
    )

    broken = tmp_path / "engine_override" / "versions" / "2099.06.06" / "packages"
    (broken / "yt_dlp").mkdir(parents=True)
    (broken / "yt_dlp" / "__init__.py").write_text("BROKEN =", encoding="utf-8")
    engine_override.write_override_manifest(
        {"status": "active", "yt_dlp": "2099.06.06", "packagesDir": str(broken)},
        state_dir=tmp_path,
    )

    saved_engine_modules = {k: v for k, v in list(sys.modules.items()) if k == "yt_dlp" or k.startswith(("yt_dlp.", "yt_dlp_ejs"))}
    try:
        activated = engine_override.activate_engine_override(state_dir=tmp_path, force_in_test=True)
        assert activated == str(good.resolve())
        active = engine_override.read_override_manifest(tmp_path, "active.json")
        assert active["yt_dlp"] == "2099.05.05"
        assert engine_override.read_bad_versions(tmp_path)["2099.06.06"]["reason"]
    finally:
        engine_override._deactivate_override()
        for k in [m for m in sys.modules if m == "yt_dlp" or m.startswith("yt_dlp.")]:
            sys.modules.pop(k, None)
        sys.modules.update(saved_engine_modules)


def test_parser_router_modes_and_fallback_boundaries(monkeypatch):
    import asyncio
    from engine import parser_router as pr

    calls: list[str] = []

    async def native_ok(url, site):
        calls.append("native")
        return type("Meta", (), {"url": ""})()

    async def ytdlp_ok(url, site):
        calls.append("ytdlp")
        return type("Meta", (), {"url": ""})()

    def make_resolvers(native_extract, ytdlp_extract):
        return [
            pr.Resolver("native", lambda url, site: True, native_extract, native=True),
            pr.Resolver("ytdlp", lambda url, site: True, ytdlp_extract, native=False),
        ]

    pr.reset_breakers()
    # smart：国内站点原生优先，海外站点 yt-dlp 优先
    order_domestic = [r.name for r in pr.resolve_order("哔哩哔哩", "https://www.bilibili.com/video/BV1", "smart", make_resolvers(native_ok, ytdlp_ok))]
    order_overseas = [r.name for r in pr.resolve_order("YouTube", "https://youtu.be/x", "smart", make_resolvers(native_ok, ytdlp_ok))]
    assert order_domestic == ["native", "ytdlp"]
    assert order_overseas == ["ytdlp", "native"]
    assert [r.name for r in pr.resolve_order("YouTube", "u", "native", make_resolvers(native_ok, ytdlp_ok))] == ["native", "ytdlp"]
    assert [r.name for r in pr.resolve_order("哔哩哔哩", "u", "ytdlp", make_resolvers(native_ok, ytdlp_ok))] == ["ytdlp", "native"]

    # 不可回退错误：AUTH_REQUIRED 直接抛出，不调用备用解析器
    async def native_auth(url, site):
        calls.clear()
        raise RuntimeError("[AUTH_REQUIRED] 需要登录")

    pr.reset_breakers()
    try:
        asyncio.run(pr.route("https://www.bilibili.com/video/BV1", "哔哩哔哩", "native", resolvers=make_resolvers(native_auth, ytdlp_ok)))
        raise AssertionError("AUTH_REQUIRED 不应回退")
    except RuntimeError as exc:
        assert "AUTH_REQUIRED" in str(exc)
    assert "ytdlp" not in calls

    # 可回退错误：EXTRACTOR_CHANGED 正常降级到备用解析器
    async def native_changed(url, site):
        calls.clear()
        calls.append("native")
        raise RuntimeError("[EXTRACTOR_CHANGED] 结构变化")

    pr.reset_breakers()
    async def ytdlp_record(url, site):
        calls.append("ytdlp")
        return type("Meta", (), {"url": ""})()

    meta, resolver = asyncio.run(pr.route("https://www.bilibili.com/video/BV1", "哔哩哔哩", "native", resolvers=make_resolvers(native_changed, ytdlp_record)))
    assert resolver == "ytdlp"
    assert calls == ["native", "ytdlp"]

    # 连续 3 次可回退失败后熔断，优先改用备用解析器
    pr.reset_breakers()
    for _ in range(pr.BREAKER_THRESHOLD):
        asyncio.run(pr.route("https://www.bilibili.com/video/BV1", "哔哩哔哩", "native", resolvers=make_resolvers(native_changed, ytdlp_record)))
    assert pr.breaker_open("哔哩哔哩", "native") is True
    order_after = [r.name for r in pr.resolve_order("哔哩哔哩", "u", "native", make_resolvers(native_changed, ytdlp_record))]
    assert order_after[0] == "ytdlp"

    pr.reset_breakers()
    assert pr.breaker_open("哔哩哔哩", "native") is False
