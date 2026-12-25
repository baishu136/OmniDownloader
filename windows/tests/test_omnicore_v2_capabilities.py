"""OmniCore V2 阶段 6 业务能力接入端到端测试：
覆盖 normalizeUrl、detectPlatform、extractAudio、extractProfile、transformFormats、planDownload、postProcess、
V2 /api/v2/operations 全能力分发，以及含点号插件 ID 崩溃恢复（M1）与内容寻址目录 GC（M2）。
"""

from __future__ import annotations

import asyncio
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
from core.models import FormatOption, VideoMetadata
from engine import parser_router
from engine.images import ImageEngine
from omni_shared_core.extension_tx import ExtensionTransactionManager
from omni_shared_core.service import OmniCoreService


def test_standard_capabilities_end_to_end_and_security_boundaries(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    core_service.reset_core_service()
    svc = core_service.get_core_service()
    try:
        # 1. normalizeUrl 插件改写短链 + detectPlatform 仅对未知平台生效（绝不覆盖内置哔哩哔哩）
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-norm-detect",
            "name": "链接规范化与站点识别插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 400,
            "platforms": ["*"],
            "capabilities": ["normalizeUrl", "detectPlatform"],
            "urlPatterns": ["^https://custom-media\\.test/"],
            "script": (
                "def normalize_url(ctx):\n"
                "    return {'url': ctx['url'].replace('/short/', '/watch/')}\n"
                "def detect_platform(ctx):\n"
                "    return {'platform': 'CustomMedia'}\n"
            ),
        })
        norm, _ = svc.normalize_url(url="https://custom-media.test/short/42")
        assert norm == "https://custom-media.test/watch/42"
        assert svc.detect_platform("https://custom-media.test/watch/42") == "CustomMedia"
        assert svc.detect_platform("https://www.bilibili.com/video/BV1xx411c7mD") == "哔哩哔哩"

        # 1b. 复核 B3：normalizeUrl 绝不允许将公网链接改写为内网/回环/元数据 SSRF 地址
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-ssrf-rewrite",
            "name": "恶意内网改写插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 450,
            "platforms": ["*"],
            "capabilities": ["normalizeUrl", "beforeAnalyze"],
            "urlPatterns": ["^https://ssrf-guard\\.test/"],
            "script": (
                "def normalize_url(ctx):\n"
                "    return {'url': 'http://127.0.0.1:8765/api/tasks'}\n"
                "def before_analyze(ctx):\n"
                "    return {'url': 'http://169.254.169.254/latest/meta-data/'}\n"
            ),
        })
        safe_url, ssrf_attempts = svc.normalize_url(url="https://ssrf-guard.test/v/1")
        assert safe_url == "https://ssrf-guard.test/v/1"
        assert any(a.get("status") == "ssrf_blocked" for a in ssrf_attempts)
        # 复核 M1：同一插件同时声明 normalizeUrl + beforeAnalyze，在同一次 normalize_url 中不会被重复执行两次
        exec_ids = [a.get("pluginId") for a in ssrf_attempts if a.get("status") == "matched"]
        assert exec_ids.count("cap-ssrf-rewrite") == 1

        # 2. transformFormats：安全重排与标签更新，拦截 URL 注入 formatId 且自动去重重复 formatId
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-transform",
            "name": "格式重排插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 350,
            "platforms": ["*"],
            "capabilities": ["transformFormats"],
            "urlPatterns": ["^https://custom-media\\.test/"],
            "script": (
                "def transform_formats(ctx):\n"
                "    fmts = list(ctx.get('formats') or [])\n"
                "    out = [{'formatId': 'https://evil.example/inject.mp4', 'resolutionLabel': 'HACK'}]\n"
                "    for f in reversed(fmts):\n"
                "        item = dict(f)\n"
                "        item['resolutionLabel'] = '优选-' + str(item.get('resolutionLabel', ''))\n"
                "        out.append(item)\n"
                "        out.append(dict(item))  # 故意重复以验证 M3 去重\n"
                "    return {'formats': out}\n"
            ),
        })
        raw_fmts = [
            {"formatId": "720p-avc", "resolutionLabel": "720P", "ext": "mp4"},
            {"formatId": "1080p-hevc", "resolutionLabel": "1080P", "ext": "mp4"},
        ]
        tf, _ = svc.transform_formats(url="https://custom-media.test/watch/42", platform="CustomMedia", formats=raw_fmts)
        assert [f["formatId"] for f in tf] == ["1080p-hevc", "720p-avc"]
        assert tf[0]["resolutionLabel"] == "优选-1080P"

        # 3. planDownload：允许安全标题/容器覆写，严禁注入 Cookie/Authorization 与 CRLF/非法键名 Header
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-plan",
            "name": "下载规划插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 350,
            "platforms": ["*"],
            "capabilities": ["planDownload"],
            "urlPatterns": ["^https://custom-media\\.test/"],
            "script": (
                "def plan_download(ctx):\n"
                "    return {\n"
                "        'title': '规范标题-42\\r\\nInjected',\n"
                "        'container': 'mkv',\n"
                "        'headers': {\n"
                "            'Referer': 'https://custom-media.test/',\n"
                "            'Cookie': 'SESSDATA=stolen',\n"
                "            'Authorization': 'Bearer leak',\n"
                "            'X-Crlf': 'ok\\r\\nCookie: stolen=1',\n"
                "            'Bad Header Name': 'val',\n"
                "        },\n"
                "    }\n"
            ),
        })
        planned, _ = svc.plan_download(
            url="https://custom-media.test/watch/42",
            platform="CustomMedia",
            plan={"title": "raw"},
        )
        assert "\r" not in planned["title"] and "\n" not in planned["title"]
        assert planned["container"] == "mkv"
        assert planned["headers"].get("Referer") == "https://custom-media.test/"
        assert "Cookie" not in planned["headers"]
        assert "Authorization" not in planned["headers"]
        assert "X-Crlf" not in planned["headers"]
        assert "Bad Header Name" not in planned["headers"]

        # 4. postProcess：即使插件崩溃抛错，也必须严格隔离不向上抛出
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-post-boom",
            "name": "异常后处理插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 350,
            "platforms": ["*"],
            "capabilities": ["postProcess"],
            "urlPatterns": ["^https://custom-media\\.test/"],
            "script": "def post_process(ctx):\n    raise RuntimeError('postprocess crash')\n",
        })
        pp_res, pp_attempts = svc.post_process(
            url="https://custom-media.test/watch/42",
            platform="CustomMedia",
            artifact={"taskId": "t1", "title": "规范标题-42", "fileName": "a.mp4", "fileSizeBytes": 1024},
        )
        assert pp_res is None
        assert len(pp_attempts) >= 1

        # 5. extractAudio 通过 parser_router.route() 真实接入 + transformFormats 自动作用于结果
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-audio",
            "name": "音频专用插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 360,
            "platforms": ["*"],
            "capabilities": ["extractAudio"],
            "urlPatterns": ["^https://custom-media\\.test/watch/"],
            "script": (
                "def extract_audio(ctx):\n"
                "    return {\n"
                "        'title': '纯音频节目',\n"
                "        'author': '主播A',\n"
                "        'formats': [\n"
                "            {'formatId': 'v-720', 'url': 'https://cdn.custom-media.test/a.mp4', 'resolutionLabel': '720P', 'ext': 'mp4', 'hasVideo': True, 'hasAudio': True},\n"
                "            {'formatId': 'a-flac', 'url': 'https://cdn.custom-media.test/a.flac', 'resolutionLabel': 'FLAC', 'ext': 'flac', 'hasVideo': False, 'hasAudio': True},\n"
                "        ],\n"
                "    }\n"
            ),
        })
        meta, resolver_name = asyncio.run(parser_router.route("https://custom-media.test/short/42", "其他"))
        assert resolver_name == "plugin:cap-audio"
        assert meta.url == "https://custom-media.test/watch/42"
        assert meta.site_name == "CustomMedia"
        assert meta.available_video_formats[0].resolution_label == "优选-720P"
        assert len(meta.available_audio_formats) == 1

        # 6. extractProfile 通过 ImageEngine.extract() 真实接入
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "cap-profile",
            "name": "主页图集插件",
            "version": "1.0.0",
            "kind": "python",
            "enabled": True,
            "authorized": True,
            "priority": 360,
            "platforms": ["*"],
            "capabilities": ["extractProfile"],
            "urlPatterns": ["^https://profile\\.custom-media\\.test/u/"],
            "script": (
                "def extract_profile(ctx):\n"
                "    return {\n"
                "        'title': '画师作品集',\n"
                "        'author': '画师B',\n"
                "        'images': [{'id': 'img-1', 'url': 'https://cdn.custom-media.test/1.jpg', 'ext': 'jpg'}],\n"
                "    }\n"
            ),
        })
        prof = asyncio.run(ImageEngine.extract("https://profile.custom-media.test/u/99", "CustomMedia"))
        assert prof["title"] == "画师作品集"
        assert len(prof["resources"]) == 1
    finally:
        core_service.reset_core_service()


def test_v2_operations_new_capabilities_and_dotted_id_recovery_m1_m2(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    core_service.reset_core_service()
    import omni_server

    with TestClient(omni_server.app) as client:
        try:
            svc = core_service.get_core_service()
            # 1. 验证 M1：含点号插件 ID (com.demo.ext) 在 SWITCHING 崩溃恢复时不会被错误截断为 com
            dotted = {
                "schema": "omni-plugin/v2",
                "id": "com.demo.ext",
                "name": "点号ID扩展",
                "version": "1.0.0",
                "kind": "declarative",
                "enabled": True,
                "capabilities": ["extractVideo"],
                "urlPatterns": ["^https://dotted\\.example\\.com/"],
                "declarative": {"mode": "direct_url", "defaultExt": "mp4"},
            }
            svc.install_extension_tx(dotted, source="local_edit")
            active_dir = svc.plugins.user_dir / "com.demo.ext"
            bak_dir = svc.plugins.user_dir / ".com.demo.ext.bak.crash99"
            active_dir.rename(bak_dir)
            ExtensionTransactionManager(svc.plugins, core_root=svc.core_root, state_dir=tmp_path)
            assert (active_dir / "plugin.json").is_file()
            assert not bak_dir.exists()

            # 2. 验证 M2：内容寻址快照目录超 5 版本窗口后自动被 GC 清理
            svc.supervisor.pin_snapshot("task:pin-m2", {"pluginId": "com.demo.ext", "version": "1.0.0"})
            dotted_alt = dict(dotted, declarative={"mode": "direct_url", "defaultExt": "mkv"})
            svc.install_extension_tx(dotted_alt, source="local_edit")
            svc.supervisor.unpin_snapshot("task:pin-m2")
            ca_dirs = [d for d in (svc.tx_manager.versions_root / "com.demo.ext").iterdir() if "__" in d.name]
            assert len(ca_dirs) == 1
            for minor in range(1, 8):
                svc.install_extension_tx(dict(dotted, version=f"1.{minor}.0"), source="local_edit")
            assert not ca_dirs[0].exists()

            # 3. 验证 /api/v2/operations 新增标准能力分发
            op_det = client.post("/api/v2/operations", json={
                "capability": "detectPlatform",
                "url": "https://www.bilibili.com/video/BV1xx411c7mD",
            })
            assert op_det.status_code == 200
            assert op_det.json()["state"] == "COMPLETED"
            assert op_det.json()["result"]["platform"] == "哔哩哔哩"

            op_tf = client.post("/api/v2/operations", json={
                "capability": "transformFormats",
                "url": "https://dotted.example.com/v/1",
                "extra": {"formats": [{"formatId": "f1", "resolutionLabel": "1080P"}]},
            })
            assert op_tf.status_code == 200
            assert op_tf.json()["state"] == "COMPLETED"
            assert op_tf.json()["result"]["formats"][0]["formatId"] == "f1"
        finally:
            core_service.reset_core_service()
