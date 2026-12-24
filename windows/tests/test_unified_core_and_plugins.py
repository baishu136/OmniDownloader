"""统一核心底层服务、共享规范与三层插件引擎集成测试。"""

from __future__ import annotations

import asyncio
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

from omni_shared_core.declarative_runner import assert_public_http_url, run_declarative_plugin
from omni_shared_core.errors import code as err_code, numeric_code, sanitize
from omni_shared_core.host_bridge import PortableKeySecretBox, get_secret_box
from omni_shared_core.service import OmniCoreService


def test_specs_load_edit_validate_and_reset(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    specs = svc.list_specs()
    assert {s["id"] for s in specs} == {"platforms", "error_catalog", "policies"}
    assert svc.registry.platform_order()[:4] == ["YouTube", "TikTok", "Instagram", "X (Twitter)"]
    assert len(svc.registry.all_platforms()) == 22
    assert svc.registry.detect_platform("https://b23.tv/Rz4IMft") == "哔哩哔哩"
    assert svc.registry.is_profile_url("https://space.bilibili.com/1343077114/dynamic")

    # 在线编辑 policies 并验证持久化与重置
    pol = svc.get_spec("policies")["data"]
    pol["limits"]["maxPluginTimeoutMs"] = 9000
    saved = svc.save_spec("policies", pol)
    assert saved["overridden"] is True
    assert svc.get_spec("policies")["data"]["limits"]["maxPluginTimeoutMs"] == 9000

    # 非法值被拦截
    bad = json.loads(json.dumps(pol))
    bad["limits"]["maxPluginTimeoutMs"] = 50
    with pytest.raises(ValueError):
        svc.save_spec("policies", bad)

    reset = svc.reset_spec("policies")
    assert reset["overridden"] is False
    assert reset["data"]["limits"]["maxPluginTimeoutMs"] == 15000


def test_secret_box_and_error_catalog_alignment():
    portable = PortableKeySecretBox(b"unit-test-secret-material")
    raw = b"SESSDATA=secret123; bili_jct=abc"
    enc = portable.protect(raw)
    assert enc != raw and enc.startswith(b"OMNIP1:")
    assert portable.protect(enc, decrypt=True) == raw

    win_box = get_secret_box()
    enc2 = win_box.protect(raw)
    assert win_box.protect(enc2, decrypt=True) == raw

    assert err_code("[RATE_LIMITED] too fast") == "RATE_LIMITED"
    assert numeric_code("PROXY_ERROR") == 1004
    assert numeric_code("PLUGIN_ERROR") == 3011
    assert "secret123" not in sanitize("Cookie: SESSDATA=secret123")


def test_declarative_plugin_and_ssrf_guard():
    with pytest.raises(ValueError, match="ACCESS_DENIED"):
        assert_public_http_url("http://127.0.0.1:58100/api/settings")
    with pytest.raises(ValueError, match="ACCESS_DENIED"):
        assert_public_http_url("http://localhost/secret")

    direct_plugin = {
        "id": "demo-direct",
        "name": "直链插件",
        "kind": "declarative",
        "config": {"defaultTitlePrefix": "测试"},
        "declarative": {"mode": "direct_url", "defaultExt": "mp4"},
    }
    res = run_declarative_plugin(
        direct_plugin,
        url="https://example.com/demo/clip.mp4",
        platform="网络视频",
        capability="extractVideo",
        allow_private=True,
    )
    assert res is not None
    assert res["formats"][0]["url"] == "https://example.com/demo/clip.mp4"
    assert res["formats"][0]["ext"] == "mp4"

    json_plugin = {
        "id": "demo-json",
        "name": "JSON 站点",
        "kind": "declarative",
        "declarative": {
            "mode": "http_json",
            "requestUrl": "https://api.example.com/item?id={contentId}",
            "titlePath": "data.title",
            "mediaUrlPath": "data.video.url",
        },
    }
    res2 = run_declarative_plugin(
        json_plugin,
        url="https://example.com/p/42",
        platform="网络视频",
        capability="extractVideo",
        content_id="42",
        allow_private=True,
        http_get=lambda *a, **kw: (200, json.dumps({"data": {"title": "样例视频", "video": {"url": "https://cdn.example.com/42.mp4"}}})),
    )
    assert res2 is not None
    assert res2["title"] == "样例视频"
    assert res2["formats"][0]["url"] == "https://cdn.example.com/42.mp4"


def test_cross_platform_js_plugin_real_execution(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    engine_kind, engine_path = svc.js_runtime.detect_engine()
    assert engine_path, "本机应检测到 node/deno/qjs 运行时"

    plugin = svc.upsert_plugin({
        "schema": "omni-plugin/v1",
        "id": "test-js-og",
        "name": "JS 真实执行测试",
        "version": "1.0.0",
        "kind": "js",
        "enabled": True,
        "priority": 300,
        "platforms": ["*"],
        "capabilities": ["extractVideo", "extractImages"],
        "urlPatterns": ["^https://example\\.com/watch/"],
        "script": """
var OmniPlugin = {
  extractVideo: function(ctx, omni) {
    var page = omni.http.get(ctx.url, {});
    var v = omni.html.meta(page.body, 'og:video');
    var t = omni.html.meta(page.body, 'og:title');
    var hash = omni.crypto.sha256(ctx.url).slice(0, 8);
    return {
      title: t + ' [' + hash + ']',
      author: 'JSPlugin',
      platform: ctx.platform,
      url: ctx.url,
      formats: [{ formatId: 'js-1080', qualityLabel: '1080p', ext: 'mp4', url: v, hasAudio: true, hasVideo: true }]
    };
  }
};
""",
    })
    assert plugin["id"] == "test-js-og"

    html_doc = '<html><head><meta property="og:title" content="跨端JS解析成功"/><meta property="og:video" content="https://cdn.example.com/hd.mp4"/></head></html>'
    rec = svc.plugins.get_plugin_record("test-js-og")
    out = svc.execute_plugin(
        rec,
        url="https://example.com/watch/abc",
        platform="网络视频",
        capability="extractVideo",
        allow_private=True,
        http_handler=lambda req: {"status": 200, "url": req["url"], "headers": {}, "body": html_doc},
    )
    assert out is not None
    assert "跨端JS解析成功" in out["title"]
    assert out["formats"][0]["url"] == "https://cdn.example.com/hd.mp4"


def test_ytdlp_and_python_plugin_lifecycle(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)

    # 1. yt-dlp 插件自动同步与禁用清理
    svc.upsert_plugin({
        "schema": "omni-plugin/v1",
        "id": "custom-ytdlp-ext",
        "name": "自定义 yt-dlp 插件",
        "version": "1.0.0",
        "kind": "ytdlp",
        "enabled": True,
        "script": "# dummy yt-dlp extractor plugin\nPLUGIN_MARKER = True\n",
    })
    ext_file = svc.ytdlp_bridge.ytdlp_extractor_dir / "omni_p_custom_ytdlp_ext.py"
    assert ext_file.is_file()

    svc.patch_plugin("custom-ytdlp-ext", enabled=False)
    assert not ext_file.exists()

    # 2. Python Omni 插件实时执行与导出可移植性
    svc.upsert_plugin({
        "schema": "omni-plugin/v1",
        "id": "custom-py-hook",
        "name": "自定义 Python 插件",
        "version": "1.0.0",
        "kind": "python",
        "enabled": True,
        "priority": 260,
        "capabilities": ["extractVideo"],
        "urlPatterns": ["^https://py\\.example\\.com/"],
        "script": """
def extract_video(ctx):
    return {
        "title": "Python插件命中:" + ctx["url"],
        "platform": ctx["platform"],
        "url": ctx["url"],
        "formats": [{"formatId": "py-1", "qualityLabel": "原画", "ext": "mp4", "url": "https://cdn.example.com/py.mp4", "hasAudio": True, "hasVideo": True}],
    }
""",
    })
    res, pid, attempts = svc.run_plugins_for(
        url="https://py.example.com/v/1",
        platform="网络视频",
        capability="extractVideo",
    )
    assert pid == "custom-py-hook"
    assert res["title"].startswith("Python插件命中:")
    exported = svc.export_plugin("custom-py-hook")
    assert exported["schema"] == "omni-plugin/v1"
    assert "def extract_video" in exported["script"]


def test_fastapi_core_and_plugins_endpoints(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    from core import core_service
    core_service.reset_core_service()
    import omni_server

    client = TestClient(omni_server.app)
    info = client.get("/api/core/info")
    assert info.status_code == 200
    assert info.json()["specVersion"] == 1
    assert info.json()["platformCount"] == 22

    specs = client.get("/api/core/specs")
    assert specs.status_code == 200
    assert len(specs.json()["specs"]) == 3

    listed = client.get("/api/plugins")
    assert listed.status_code == 200
    body = listed.json()
    assert any(p["id"] == "omni-direct-media" for p in body["plugins"])
    assert any(r["id"] == "builtin:ytdlp" for r in body["builtinResolvers"])

    # 创建声明式插件 -> 干跑测试 -> 启停 -> 导出 -> 删除
    created = client.post("/api/plugins", json={
        "schema": "omni-plugin/v1",
        "id": "api-direct-test",
        "name": "接口测试直链插件",
        "version": "1.0.0",
        "kind": "declarative",
        "enabled": True,
        "priority": 250,
        "capabilities": ["extractVideo"],
        "urlPatterns": ["^https://example\\.com/media/.+\\.mp4$"],
        "declarative": {"mode": "direct_url", "defaultExt": "mp4"},
    })
    assert created.status_code == 200

    tested = client.post("/api/plugins/api-direct-test/test", json={
        "url": "https://example.com/media/sample.mp4",
        "capability": "extractVideo",
    })
    assert tested.status_code == 200
    assert tested.json()["ok"] is True
    assert tested.json()["matched"] is True

    patched = client.patch("/api/plugins/api-direct-test", json={"enabled": False, "priority": 120})
    assert patched.status_code == 200
    assert patched.json()["enabled"] is False
    assert patched.json()["priority"] == 120

    exported = client.get("/api/plugins/api-direct-test/export")
    assert exported.status_code == 200
    assert exported.json()["id"] == "api-direct-test"

    deleted = client.delete("/api/plugins/api-direct-test")
    assert deleted.status_code == 200
    assert deleted.json()["deleted"] is True

    # 还原核心服务单例避免污染其他测试
    core_service.reset_core_service()
