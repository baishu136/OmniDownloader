"""定向回归测试：覆盖本次全端缺陷整改的核心修复点。"""

from __future__ import annotations

import asyncio
import sys
import typing
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import pytest
from fastapi.testclient import TestClient

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
TOOLS_DIR = ROOT / "tools"
for p in (str(WIN_DIR), str(SHARED_PY), str(TOOLS_DIR)):
    if p not in sys.path:
        sys.path.insert(0, p)


def test_output_helper_type_hints_resolve_cleanly():
    from core.rules import output_helper

    hints = typing.get_type_hints(output_helper.resolve_task_export_target)
    assert "task" in hints


def test_shared_media_resolver_content_id_new_patterns():
    from omni_shared_core.media_resolver import content_id

    assert content_id("https://www.instagram.com/reels/C8AbCdEf123/", "Instagram") == "C8AbCdEf123"
    assert content_id("https://www.kuaishou.com/short-video/3x_abc-999", "快手") == "3x_abc-999"
    assert content_id("https://www.iesdouyin.com/share/slides/7412345678901234567/", "抖音") == "7412345678901234567"
    assert content_id("https://www.douyin.com/?item_ids=7412345678901234567", "抖音") == "7412345678901234567"
    assert content_id("https://www.tiktok.com/share/video/7412345678901234567", "TikTok") == "7412345678901234567"


def test_kuaishou_init_state_fallback_and_id_guard():
    from engine import kuaishou

    html = """
    <html><script>
    window.INIT_STATE = {
      "tusiji": {
        "photo": {
          "photoId": "3x_target-01",
          "caption": "快手测试",
          "duration": 12000,
          "mainMvUrls": [{"url": "https://cdn.kuaishou.com/video/3x_target-01.mp4"}]
        }
      }
    };
    </script></html>
    """
    res = kuaishou.parse_page(html, "https://www.kuaishou.com/short-video/3x_target-01")
    assert res["id"] == "3x_target-01"
    assert res["formats"][0]["url"] == "https://cdn.kuaishou.com/video/3x_target-01.mp4"

    with pytest.raises(RuntimeError, match="MEDIA_ID_MISMATCH"):
        kuaishou.parse_page(html, "https://www.kuaishou.com/short-video/3x_other-99")


def test_url_sniffer_early_stops_on_douyin_redirect_with_id():
    from engine.url_sniffer import UrlSniffer

    calls = []

    class FakeResp:
        def __init__(self, code, loc=""):
            self.status_code = code
            self.headers = {"Location": loc} if loc else {}
            self.url = ""

        def close(self):
            pass

    class FakeSession:
        def get(self, url, **kwargs):
            calls.append(url)
            return FakeResp(302, "https://www.iesdouyin.com/share/video/7412345678901234567/?region=CN")

    with patch("engine.platforms.http", return_value=FakeSession()):
        resolved = asyncio.run(UrlSniffer.sanitize_and_resolve_url("https://v.douyin.com/7x9Mabc/"))

    assert "7412345678901234567" in resolved
    # 见目标作品 ID 即早停，绝不再发第 2 跳请求
    assert len(calls) == 1


def test_ffmpeg_helper_remux_container_respects_faststart_and_falls_back(tmp_path):
    from engine.ffmpeg_helper import FFmpegHelper

    src = tmp_path / "in.mp4"
    src.write_bytes(b"0000")
    out_webm = tmp_path / "out.webm"

    invoked = []

    async def fake_run(args):
        invoked.append(args)
        # 模拟前 2 次 copy 失败，第 3 次 VP9/Opus 转码成功
        return len(invoked) == 3

    with patch.object(FFmpegHelper, "_run_command", side_effect=fake_run):
        ok = asyncio.run(FFmpegHelper.remux_container(str(src), str(out_webm)))

    assert ok is True
    assert len(invoked) == 3
    assert all("-movflags" not in cmd for cmd in invoked)
    assert "libvpx-vp9" in invoked[2]


def test_media_verifier_wraps_ffprobe_error_and_handles_sar(tmp_path):
    from engine import media_verifier

    dummy = tmp_path / "clip.mp4"
    dummy.write_bytes(b"1234")

    # 1) ffprobe 返回无效 JSON 必须规范化为 [POSTPROCESS_FAILED]
    bad = MagicMock(returncode=1, stdout=b"")
    with patch("engine.media_verifier.get_ffmpeg_path", return_value=None), \
         patch("engine.media_verifier.shutil.which", return_value="ffprobe"), \
         patch("engine.media_verifier.subprocess.run", return_value=bad):
        with pytest.raises(RuntimeError, match="POSTPROCESS_FAILED"):
            media_verifier.probe(dummy)

    # 2) 非 1:1 SAR 视频（例如 1440x1080 SAR 4:3 -> 1920x1080 显示尺寸）不应被误杀
    sar_json = (
        b'{"streams":[{"codec_type":"video","width":1440,"height":1080,"sample_aspect_ratio":"4:3"},'
        b'{"codec_type":"audio"}], "format":{"duration":"10.0"}}'
    )
    good = MagicMock(returncode=0, stdout=sar_json)
    with patch("engine.media_verifier.get_ffmpeg_path", return_value=None), \
         patch("engine.media_verifier.shutil.which", return_value="ffprobe"), \
         patch("engine.media_verifier.subprocess.run", return_value=good):
        info = media_verifier.verify(dummy, selected={"width": 1920, "height": 1080}, duration=10.0, require_audio=True)
        assert info["display_width"] == 1920
        assert info["audio"] is True


def test_omni_server_remote_client_blocked_and_settings_dir_atomic():
    import omni_server
    from core.config import config

    client = TestClient(omni_server.app, base_url="http://192.168.1.10:58000")
    assert client.delete("/api/tasks/nonexistent?deleteFile=true").status_code == 403
    assert client.post("/api/open-folder").status_code == 403
    assert client.post("/api/relay-sites", json={"name": "evil", "url": "https://example.com"}).status_code == 403
    assert client.post("/api/system/activate-page").status_code == 403
    assert client.get("/api/media/thumb?url=https://example.com/a.jpg").status_code == 403

    # /api/settings 传入非法相对路径时返回 400 且绝不污染内存 config.download_dir
    local_client = TestClient(omni_server.app)
    orig_dir = config.download_dir
    resp = local_client.post("/api/settings", json={"downloadDir": "relative/bad/path"})
    assert resp.status_code == 400
    assert config.download_dir == orig_dir


def test_audit_localization_passes_with_zero_errors():
    import audit_localization

    report = audit_localization.audit()
    assert report["errors"] == []
    # 验证占位符顺序检测能捕获 %s/%d 反转
    assert audit_localization._ordered_placeholders("确定删除合集「%s」的全部 %d 条任务记录？") == ["%s", "%d"]
    assert audit_localization._ordered_placeholders('Delete all %d task records in collection "%s"?') == ["%d", "%s"]


def test_api_sessions_surfaces_source_expired_without_leaking_cookie_values(tmp_path, monkeypatch):
    import core.session_store as session_store_mod
    import omni_server

    store = session_store_mod.SessionStore(directory=tmp_path)
    monkeypatch.setattr(session_store_mod, "sessions", store)
    monkeypatch.setattr(session_store_mod, "protect", lambda data, decrypt=False: data)

    client = TestClient(omni_server.app)
    valid_pixiv = "# Netscape HTTP Cookie File\n.pixiv.net\tTRUE\t/\tTRUE\t0\tPHPSESSID\tsuper_secret_token_123\n"
    first = client.post("/api/sessions", json={"platform": "Pixiv", "cookies": valid_pixiv, "expectedGeneration": "0:0"})
    assert first.status_code == 200
    assert first.json()["state"] == "IMPORTED"

    # 使用已过期的 generation 重试时，后端必须透传 [SOURCE_EXPIRED] 而不是掩盖为文件格式错误，且不得泄露 Cookie 值
    stale = client.post("/api/sessions", json={"platform": "Pixiv", "cookies": valid_pixiv, "expectedGeneration": "0:0"})
    assert stale.status_code == 400
    detail = stale.json()["detail"]
    assert detail.startswith("[SOURCE_EXPIRED]")
    assert "super_secret_token_123" not in detail

    # 非法格式仍返回脱敏错误提示
    bad = client.post("/api/sessions", json={"platform": "Pixiv", "cookies": "invalid_secret_cookie_xyz"})
    assert bad.status_code == 400
    assert "invalid_secret_cookie_xyz" not in bad.json()["detail"]


def test_douyin_formats_extract_hd_datasize_fps_and_dedup_mirrors():
    from omni_shared_core import media_resolver

    item = {
        "aweme_id": "7567352444847574309",
        "video": {
            "bit_rate": [
                {
                    "gear_name": "normal_1080_0",
                    "bit_rate": 4_800_000,
                    "FPS": 60,
                    "is_h265": 1,
                    "play_addr": {
                        "uri": "v0200fg10000hd1080",
                        "width": 1080,
                        "height": 1920,
                        "data_size": 24_500_000,
                        "url_list": [
                            "https://www.douyin.com/aweme/v1/play/?video_id=v0200fg10000hd1080",
                            "https://v26-web.douyinvod.com/abc/hd1080.mp4",
                            "https://v3-web.douyinvod.com/def/hd1080.mp4",
                        ],
                    },
                },
                {
                    "gear_name": "normal_720_0",
                    "bit_rate": 1_800_000,
                    "fps": 30,
                    "is_h265": 0,
                    "play_addr": {
                        "uri": "v0200fg10000sd720",
                        "width": 720,
                        "height": 1280,
                        "data_size": 9_100_000,
                        "url_list": [
                            "https://aweme.snssdk.com/aweme/v1/playwm/?video_id=v0200fg10000sd720&ratio=720p&line=0",
                        ],
                    },
                },
            ]
        },
    }
    formats = media_resolver.douyin_video_formats(item)
    assert len(formats) == 2  # 同 uri 多 CDN 镜像去重
    top, low = formats[0], formats[1]
    assert (top["width"], top["height"]) == (1080, 1920)
    assert top["fps"] == 60
    assert top["vcodec"] == "hevc"
    assert top["sizeBytes"] == 24_500_000
    assert top["bitrateKbps"] == 4800.0
    assert "douyinvod.com" in top["url"]  # 优先直连 CDN
    assert "/aweme/v1/play/" in low["url"] and "playwm" not in low["url"]


def test_auto_browser_crawler_and_fast_exact_probe_size(monkeypatch):
    import omni_server
    from engine import auto_browser_crawler, automatic_douyin, platforms, size_helper

    # target-capture.js 脚本可定位且包含 self.__pace_f 与 CDP 注入钩子
    script = automatic_douyin.load_capture_script()
    assert "__pace_f" in script
    assert "__omniInjectJson" in script

    # 模拟小黑盒无头自动探测返回高清流并写入 PlatformEngine._sources
    def fake_capture_page(url, site, identity, original_scope, mode="video", cancel=None, budget=12):
        return (
            {
                "id": "123456",
                "title": "小黑盒自动探测视频",
                "uploader": "tester",
                "thumbnail": "",
                "duration": 30.0,
                "formats": [
                    {
                        "url": "https://cdn.xiaoheihe.cn/v1080.mp4",
                        "width": 1920,
                        "height": 1080,
                        "fps": 60,
                        "vcodec": "h264",
                        "bitrateKbps": 4000.0,
                        "sizeBytes": 15_000_000,
                    }
                ],
            },
            "FOUND",
        )

    monkeypatch.setattr(auto_browser_crawler, "capture_page", fake_capture_page)
    monkeypatch.setenv("OMNI_AUTOMATIC_BROWSER", "on")
    url = "https://www.xiaoheihe.cn/app/bbs/link/123456"
    meta = auto_browser_crawler.crawl_video_metadata(url, "小黑盒")
    assert meta.available_video_formats[0].width == 1920
    assert meta.available_video_formats[0].size_bytes == 15_000_000
    assert meta.available_video_formats[0].size_source == "exact"

    # 已有 exact sizeBytes 时 /api/media/probe-size 必须零网络请求直接秒返
    def fail_network(*args, **kwargs):
        raise AssertionError("should not issue network probe when exact size is cached")

    monkeypatch.setattr(size_helper, "probe_remote_content_length", fail_network)
    client = TestClient(omni_server.app)
    resp = client.post(
        "/api/media/probe-size",
        json={"url": url, "formatId": meta.available_video_formats[0].format_id, "downloadType": "VIDEO_WITH_AUDIO"},
    )
    assert resp.status_code == 200
    assert resp.json()["sizeBytes"] == 15_000_000
    assert resp.json()["sizeSource"] == "exact"
    platforms.PlatformEngine._sources.pop(url, None)


def test_douyin_filter_reason_returns_content_unavailable_not_2002():
    from types import SimpleNamespace
    from omni_shared_core import media_resolver
    from engine import automatic_douyin

    cid = "7722746809915402737"
    fake_html = (
        '<script>window._ROUTER_DATA={"loaderData":{"note_(id)/page":'
        '{"item_list":[],"filter_list":[{"aweme_id":"7722746809915402737","filter_reason":"status_audit_not_pass"}]}}}</script>'
    )
    resp = SimpleNamespace(url=f"https://www.iesdouyin.com/share/note/{cid}/", text=fake_html)
    with pytest.raises(media_resolver.MediaError) as exc_info:
        media_resolver.douyin_page_item(resp, cid)
    assert exc_info.value.code == "CONTENT_UNAVAILABLE"

    # CDP 直接解析 aweme/detail 返回 filter_detail 时也立即识别为 CONTENT_UNAVAILABLE
    detail_json = '{"aweme_detail":null,"filter_detail":{"aweme_id":"7722746809915402737","filter_reason":"status_audit_not_pass"}}'
    obj, status = automatic_douyin._parse_douyin_detail_payload(detail_json, cid, "video")
    assert obj is None
    assert status == ("CONTENT_UNAVAILABLE", "status_audit_not_pass")
