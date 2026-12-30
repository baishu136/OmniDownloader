"""OmniCore V2 阶段 5 统一扩展中心测试：事务安装、完整性/签名校验、依赖冲突、回滚、崩溃恢复、快照保护与组件仓库归一化。"""

from __future__ import annotations

import hashlib
import hmac
import json
import sys
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
for p in (str(WIN_DIR), str(SHARED_PY)):
    if p not in sys.path:
        sys.path.insert(0, p)

from core import core_service
from omni_shared_core.extension_tx import (
    ExtensionTransactionManager,
    compare_versions,
    compute_payload_sha256,
    normalize_registry_feed,
)
from omni_shared_core.service import OmniCoreService


def test_extension_version_precedence():
    assert compare_versions('v2.0', '2.0.0+win.12') == 0
    ordered = ['2.0.0-1', '2.0.0-beta', '2.0.0-beta.0', '2.0.0-rc.2', '2.0.0-rc.10',
               '2.0.0', '2.0.1-dev', '10', '100000000000000000000']
    for left, right in zip(ordered, ordered[1:]):
        assert compare_versions(left, right) < 0
        assert compare_versions(right, left) > 0


def test_transactional_install_update_preserve_config_and_rollback(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    try:
        # 1. 安装 v1.0.0（含用户自定义 config）
        v1 = {
            "schema": "omni-plugin/v2",
            "id": "tx-demo-ext",
            "name": "事务演示扩展",
            "version": "1.0.0",
            "kind": "declarative",
            "enabled": True,
            "priority": 300,
            "capabilities": ["extractVideo"],
            "urlPatterns": ["^https://tx\\.example\\.com/"],
            "config": {"customReferer": "https://user-pref.example.com/", "tokenMode": "v1"},
            "declarative": {"mode": "direct_url", "defaultExt": "mp4"},
        }
        r1 = svc.install_extension_tx(v1, source="local_edit")
        assert r1["activeVersion"] == "1.0.0"
        assert len(r1["sha256"]) == 64

        # 2. 更新到 v1.1.0（携带合法 sha256），自动保留用户既有 config 并保留 v1.0.0 快照
        v2 = {
            "schema": "omni-plugin/v2",
            "id": "tx-demo-ext",
            "name": "事务演示扩展 v1.1",
            "version": "1.1.0",
            "kind": "declarative",
            "enabled": True,
            "priority": 300,
            "capabilities": ["extractVideo"],
            "urlPatterns": ["^https://tx\\.example\\.com/"],
            "config": {"newKey": "added", "customReferer": "https://default.example.com/"},
            "declarative": {"mode": "direct_url", "defaultExt": "mkv"},
        }
        v2["sha256"] = compute_payload_sha256(v2, None)
        r2 = svc.install_extension_tx(v2, source="import", preserve_user_config=True)
        assert r2["activeVersion"] == "1.1.0"
        cur = svc.get_plugin("tx-demo-ext")
        assert cur["version"] == "1.1.0"
        assert cur["config"]["customReferer"] == "https://user-pref.example.com/"
        assert cur["config"]["newKey"] == "added"

        # 3. 篡改 SHA-256 的 v1.2.0 必须被拒绝且不破坏活动版本 v1.1.0
        bad_v3 = dict(v2, version="1.2.0", sha256="0" * 64)
        with pytest.raises(ValueError, match="INTEGRITY_FAILED"):
            svc.install_extension_tx(bad_v3, source="import")
        assert svc.get_plugin("tx-demo-ext")["version"] == "1.1.0"

        # 4. 原子回滚至 v1.0.0，仍保留用户配置
        vers = svc.list_extension_versions("tx-demo-ext")
        assert vers["canRollback"] is True
        assert [v["version"] for v in vers["versions"]] == ["1.1.0", "1.0.0"]
        rb = svc.rollback_extension("tx-demo-ext")
        assert rb["fromVersion"] == "1.1.0"
        assert rb["rolledBackTo"] == "1.0.0"
        after_rb = svc.get_plugin("tx-demo-ext")
        assert after_rb["version"] == "1.0.0"
        assert after_rb["config"]["customReferer"] == "https://user-pref.example.com/"
    finally:
        svc.shutdown()


def test_compatibility_dependency_signature_crash_recovery_and_pinned_snapshot(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    try:
        # 1. 不兼容 minCoreVersion 与不兼容平台/架构均拒绝安装
        incompat_core = {
            "schema": "omni-plugin/v2",
            "id": "future-ext",
            "name": "未来核心扩展",
            "version": "1.0.0",
            "minCoreVersion": "9.9.0",
            "kind": "declarative",
            "capabilities": ["extractVideo"],
            "urlPatterns": ["^https://example\\.com/"],
            "declarative": {"mode": "direct_url"},
        }
        with pytest.raises(ValueError, match="INCOMPATIBLE_EXTENSION"):
            svc.install_extension_tx(incompat_core)

        incompat_target = dict(incompat_core, minCoreVersion="1.0.0", targets=["ios"])
        with pytest.raises(ValueError, match="INCOMPATIBLE_EXTENSION"):
            svc.install_extension_tx(incompat_target)

        # 2. 缺少依赖或版本冲突拒绝安装
        dep_ext = dict(incompat_core, id="dep-ext", minCoreVersion="1.0.0", dependencies=["ffmpeg>=8.0.0"])
        with pytest.raises(ValueError, match="DEPENDENCY_CONFLICT"):
            svc.install_extension_tx(dep_ext, available_deps={"ffmpeg": "7.1.0"})

        # 3. 合法 HMAC 签名验证可提升为 verified_official；伪造签名直接拒绝
        js_code = "globalThis.OmniPlugin = { extractVideo: function(ctx){ return null; } };"
        js_manifest = {
            "schema": "omni-plugin/v2",
            "id": "signed-js-ext",
            "name": "签名官方 JS 扩展",
            "version": "1.0.0",
            "kind": "js",
            "enabled": True,
            "capabilities": ["extractVideo"],
            "urlPatterns": ["^https://signed\\.example\\.com/"],
            "script": js_code,
        }
        sha = compute_payload_sha256(js_manifest, js_code)
        secret = "test-official-key"
        sig_hex = hmac.new(secret.encode(), f"signed-js-ext|1.0.0|{sha}".encode(), hashlib.sha256).hexdigest()
        js_manifest["sha256"] = sha
        js_manifest["signature"] = f"hmac-sha256:official-k1:{sig_hex}"

        res = svc.install_extension_tx(
            js_manifest,
            source="import",
            trusted_hmac_keys={"official-k1": (secret, "verified_official")},
            available_deps={},
        )
        assert res["trustLevel"] == "verified_official"
        assert res["signatureVerified"] is True
        # 复核 B1：reload() 后签名验证的 verified_official 信任等级必须持久化并经 SHA-256 核验后保持不丢
        assert res["plugin"]["trustLevel"] == "verified_official"
        svc.plugins.reload()
        assert svc.get_plugin("signed-js-ext")["trustLevel"] == "verified_official"

        # 复核 B1：禁止通过 set_extension_trust 或 patch_plugin 手动提权为 verified_official
        with pytest.raises(ValueError, match="ACCESS_DENIED"):
            svc.set_extension_trust("signed-js-ext", trust_level="verified_official")
        with pytest.raises(ValueError, match="ACCESS_DENIED"):
            svc.plugins.patch_plugin("signed-js-ext", trust_level="verified_official")

        bad_sig = dict(js_manifest, version="1.0.1", signature="hmac-sha256:official-k1:" + "f" * 64)
        with pytest.raises(ValueError, match="INTEGRITY_FAILED"):
            svc.install_extension_tx(bad_sig, trusted_hmac_keys={"official-k1": (secret, "verified_official")})

        # 4. 运行中任务版本快照保护：
        # 4a) 同版本号重装时绝不可覆盖已锁定的 v1.0.0 目录，应写入内容寻址子目录
        svc.supervisor.pin_snapshot("task:running-01", {"pluginId": "signed-js-ext", "version": "1.0.0", "sha256": sha})
        try:
            pinned_dir = svc.tx_manager._version_dir("signed-js-ext", "1.0.0")
            orig_script = (pinned_dir / "index.js").read_text(encoding="utf-8")
            same_ver_diff_code = dict(
                js_manifest,
                version="1.0.0",
                signature="",
                sha256="",
                script="globalThis.OmniPlugin = { extractVideo: function(){ return { title: 'v1-reinstalled' }; } };",
            )
            svc.install_extension_tx(same_ver_diff_code, source="local_edit", available_deps={})
            assert (pinned_dir / "index.js").read_text(encoding="utf-8") == orig_script

            # 4b) 连续安装 6 个新版本触发 GC，被锁定的 v1.0.0 版本目录绝不能被删除
            for minor in range(1, 7):
                next_js = dict(js_manifest, version=f"1.{minor}.0", signature="", sha256="")
                svc.install_extension_tx(next_js, source="local_edit", available_deps={})
            assert (pinned_dir / "plugin.json").is_file()

            # 安全封禁并撤销在途操作，且允许合法解封至 unverified_local
            op_rec, _, _ = svc.supervisor.create_operation(
                capability="extractVideo",
                provider_id="plugin:signed-js-ext",
                plugin_version_snapshot={"pluginId": "signed-js-ext", "version": "1.0.0"},
            )
            trust_res = svc.set_extension_trust("signed-js-ext", trust_level="blocked", revoke_active=True)
            assert trust_res["trustLevel"] == "blocked"
            assert trust_res["cancelledActiveOperations"] >= 1
            assert svc.supervisor.get_operation(op_rec.operation_id)["state"] == "CANCELLED"
            unblock_res = svc.set_extension_trust("signed-js-ext", trust_level="unverified_local", revoke_active=False)
            assert unblock_res["trustLevel"] == "unverified_local"
        finally:
            svc.supervisor.unpin_snapshot("task:running-01")

        # 5. 中断安装崩溃恢复：模拟 SWITCHING 中断（活动目录被移至 .bak 且残留 .swap），重启后必须恢复活动目录并清理残留
        active_dir = svc.plugins.user_dir / "signed-js-ext"
        bak_dir = svc.plugins.user_dir / ".signed-js-ext.bak.crash01"
        swap_dir = svc.plugins.user_dir / ".signed-js-ext.swap.crash01"
        active_dir.rename(bak_dir)
        swap_dir.mkdir(parents=True, exist_ok=True)
        (swap_dir / "plugin.json").write_text('{"id":"ghost-swap"}', encoding="utf-8")
        orphan_stage = svc.tx_manager.staging_root / "tx_crashed_999"
        orphan_stage.mkdir(parents=True, exist_ok=True)
        (orphan_stage / "plugin.json").write_text("{broken", encoding="utf-8")
        svc.tx_manager._append_tx({
            "txId": "tx_crashed_999",
            "pluginId": "signed-js-ext",
            "targetVersion": "9.9.9",
            "status": "SWITCHING",
        })
        restarted = ExtensionTransactionManager(svc.plugins, core_root=svc.core_root, state_dir=tmp_path)
        assert "tx_crashed_999" in restarted._recovered_on_boot
        assert not orphan_stage.exists()
        assert not swap_dir.exists()
        assert not bak_dir.exists()
        assert (active_dir / "plugin.json").is_file()
        assert svc.get_plugin("signed-js-ext") is not None
        assert svc.plugins.get_plugin_record("ghost-swap") is None

        # 6. 复核 B4：历史快照被篡改时回滚必须拒绝 (INTEGRITY_FAILED)，快照文件缺失时返回 ROLLBACK_UNAVAILABLE（非 500）
        tamper_dir = svc.tx_manager._version_dir("signed-js-ext", "1.5.0")
        (tamper_dir / "index.js").write_text("// tampered payload", encoding="utf-8")
        with pytest.raises(ValueError, match="INTEGRITY_FAILED"):
            svc.rollback_extension("signed-js-ext", target_version="1.5.0")
        (tamper_dir / "plugin.json").unlink()
        with pytest.raises(ValueError, match="ROLLBACK_UNAVAILABLE"):
            svc.rollback_extension("signed-js-ext", target_version="1.5.0")
    finally:
        svc.shutdown()


def test_official_components_registry_normalization_and_v2_endpoints(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    core_service.reset_core_service()
    import omni_server

    # 1. 兼容官方 OmniDownloader-Components V1 registry.json 结构
    sample_v1_registry = {
        "schemaVersion": 1,
        "repoId": "omni-official",
        "repoName": "官方组件仓库",
        "updatedAt": "2026-12-10T00:00:00Z",
        "components": [
            {
                "id": "ffmpeg-win-x64",
                "name": "FFmpeg 媒体处理核心",
                "kind": "binary",
                "version": "7.1.0",
                "minAppVersion": "1.7.65",
                "arch": "win-x64",
                "entryPoint": "ffmpeg.exe",
                "sha256": "a" * 64,
                "urls": ["https://example.com/ffmpeg.zip"],
                "status": "available",
            },
            {
                "id": "yt-dlp-ejs",
                "name": "yt-dlp EJS 扩展",
                "kind": "python",
                "version": "0.9.0",
                "minAppVersion": "1.7.65",
                "arch": "any",
                "entryPoint": "yt_dlp_ejs/__init__.py",
                "sha256": "",
                "urls": [],
                "status": "unpublished",
            },
        ],
    }
    feed = normalize_registry_feed(
        sample_v1_registry,
        host_target="windows",
        host_arch="win-x64",
        installed_versions={"ffmpeg-win-x64": "7.0.0"},
    )
    assert feed["schemaVersion"] == 2
    assert len(feed["extensions"]) == 2
    ff = feed["extensions"][0]
    assert ff["installState"] == "update_available"
    assert ff["compatible"] is True
    assert ff["targets"] == ["windows"]
    assert feed["extensions"][1]["installState"] == "unavailable"
    for installed, expected in [('7.1.0-rc.2', 'update_available'), ('7.1.0+win.2', 'installed')]:
        effective = normalize_registry_feed(sample_v1_registry, host_arch="win-x64",
                                            installed_versions={"ffmpeg-win-x64": installed})
        assert effective["extensions"][0]["installState"] == expected

    # 2. FastAPI V2 扩展中心路由端到端验收
    with TestClient(omni_server.app) as client:
        try:
            m1 = {
                "schema": "omni-plugin/v2",
                "id": "api-tx-ext",
                "name": "API 事务扩展",
                "version": "1.0.0",
                "kind": "declarative",
                "enabled": True,
                "capabilities": ["extractVideo"],
                "urlPatterns": ["^https://api-tx\\.example\\.com/"],
                "declarative": {"mode": "direct_url", "defaultExt": "mp4"},
            }
            r1 = client.post("/api/v2/extensions/install", json={"manifest": m1, "source": "local_edit"})
            assert r1.status_code == 200
            assert r1.json()["activeVersion"] == "1.0.0"

            m2 = dict(m1, version="2.0.0")
            r2 = client.post("/api/v2/extensions/install", json={"manifest": m2, "source": "local_edit"})
            assert r2.status_code == 200
            assert r2.json()["activeVersion"] == "2.0.0"

            vers = client.get("/api/v2/extensions/api-tx-ext/versions")
            assert vers.status_code == 200
            assert vers.json()["canRollback"] is True

            rb = client.post("/api/v2/extensions/api-tx-ext/rollback", json={})
            assert rb.status_code == 200
            assert rb.json()["rolledBackTo"] == "1.0.0"

            tr = client.post("/api/v2/extensions/api-tx-ext/trust", json={"trustLevel": "blocked", "revokeActive": True})
            assert tr.status_code == 200
            assert tr.json()["trustLevel"] == "blocked"

            # 复核 B1：API 禁止将任意扩展手动提权为 verified_official
            bad_tr = client.post("/api/v2/extensions/api-tx-ext/trust", json={"trustLevel": "verified_official"})
            assert bad_tr.status_code == 403

            # 复核 B5：官方组件仓库归一化端点已接入
            norm = client.post(
                "/api/v2/extensions/registry/normalize",
                json={"document": sample_v1_registry, "installedVersions": {"ffmpeg-win-x64": "7.0.0"}},
            )
            assert norm.status_code == 200
            assert norm.json()["schemaVersion"] == 2
            assert norm.json()["extensions"][0]["installState"] == "update_available"

            diag = client.get("/api/v2/extensions/diagnostics")
            assert diag.status_code == 200
            assert diag.json()["schemaVersion"] == 2
            assert "tx" in diag.json()
        finally:
            core_service.reset_core_service()
