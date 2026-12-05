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


def test_engine_override_activation_and_auto_rollback(tmp_path, monkeypatch):
    pkg = tmp_path / "engine_override" / "versions" / "9999.01.01+1.0.0" / "packages"
    (pkg / "yt_dlp").mkdir(parents=True)
    (pkg / "yt_dlp" / "__init__.py").write_text("BROKEN =", encoding="utf-8")

    engine_override.write_override_manifest(
        {"status": "active", "yt_dlp": "9999.01.01", "packagesDir": str(pkg)},
        state_dir=tmp_path,
    )
    activated = engine_override.activate_engine_override(state_dir=tmp_path, force_in_test=True)
    assert activated == str(pkg.resolve())
    # 损坏的覆盖包应当触发自动回退并将状态记为 failed
    import sys
    for k in [m for m in sys.modules if m == "yt_dlp" or m.startswith("yt_dlp.")]:
        monkeypatch.delitem(sys.modules, k, raising=False)
    res = engine_override.verify_override_or_rollback(state_dir=tmp_path)
    assert res is None
    assert engine_override.read_override_manifest(state_dir=tmp_path)["status"] == "failed"
    assert str(pkg.resolve()) not in sys.path
    assert not any(isinstance(f, engine_override._OverrideMetaPathFinder) for f in sys.meta_path)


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

    try:
        activated = engine_override.activate_engine_override(state_dir=tmp_path, force_in_test=True)
        assert activated == str(pkg.resolve())
        ver = engine_override.verify_override_or_rollback(state_dir=tmp_path)
        assert ver == "2099.02.02"
        assert importlib.metadata.version("yt-dlp") == "2099.02.02"
        assert engine_override.get_installed_package_version("yt-dlp") == "2099.02.02"
    finally:
        engine_override._remove_override_finders()
        engine_override._activated_dir = None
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
