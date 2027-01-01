"""28 平台实测问题定向回归测试。"""

from __future__ import annotations

import asyncio
import json
import sys
import threading
import time
from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest
from fastapi.testclient import TestClient

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
for p in (str(WIN_DIR), str(SHARED_PY)):
    if p not in sys.path:
        sys.path.insert(0, p)


def test_youku_6004_classified_as_access_denied():
    from omni_shared_core.errors import code, numeric_code

    msg = "ERROR: [youku] XNjUwNDkyNjc3Ng: Youku server reported error -6004: 该账号检测到有可疑违规、侵权等行为，已限制播放"
    assert code(msg) == "ACCESS_DENIED"
    assert numeric_code(msg) == 2003
    catalog = json.loads((ROOT / "shared" / "omni_core" / "specs" / "error_catalog.json").read_text(encoding="utf-8"))
    assert "-6004" in catalog["errors"]["ACCESS_DENIED"]["matchers"]


def test_pinterest_story_pin_video_rejected_by_image_resolver(monkeypatch):
    from omni_shared_core import media_resolver

    fake_pin = {
        "data": {
            "id": "1026257833823499538",
            "videos": None,
            "story_pin_data": {
                "pages": [
                    {
                        "blocks": [
                            {"block_type": 3, "video": {"video_list": {"V_HLSV3_MOBILE": {"url": "https://v1.pinimg.com/v.m3u8"}}}}
                        ]
                    }
                ]
            },
            "images": {"orig": {"url": "https://i.pinimg.com/cover.jpg", "width": 1200, "height": 2133}},
        }
    }
    assert media_resolver._pinterest_has_video(fake_pin["data"]) is True
    assert media_resolver._pinterest_has_video({"images": {"orig": {}}}) is False

    fake_resp = MagicMock(url="https://www.pinterest.com/pin/1026257833823499538/")
    fake_ie = MagicMock()
    fake_ie._call_api.return_value = fake_pin
    fake_ydl = MagicMock()
    fake_ydl.__enter__.return_value = fake_ydl
    fake_ydl.get_info_extractor.return_value = fake_ie

    monkeypatch.setattr(media_resolver, "session", lambda *a, **kw: MagicMock())
    monkeypatch.setattr(media_resolver, "page", lambda *a, **kw: fake_resp)
    with patch("yt_dlp.YoutubeDL", return_value=fake_ydl):
        with pytest.raises(media_resolver.MediaError) as exc_info:
            media_resolver.resolve_pinterest("https://pin.it/6XELwiFIT", None, "")
    assert "NO_MEDIA" in str(exc_info.value) or exc_info.value.code == "NO_MEDIA"


def test_has_video_and_metadata_filter_scrubber_images():
    from engine.service_features import has_video
    from engine.ytdlp_engine import YtDlpEngine

    scrubber = {"format_id": "scrubber_hd", "url": "https://example.com/s.jpg", "ext": "jpg", "width": 320, "height": 180}
    real = {"format_id": "mp4_1080p", "url": "https://example.com/v.mp4", "ext": "mp4", "width": 1920, "height": 1080, "vcodec": "avc1"}
    assert has_video(scrubber) is False
    assert has_video(real) is True

    meta = YtDlpEngine._metadata({"id": "w1", "formats": [scrubber, real]}, "https://weibo.com/1/abc", "微博")
    assert [f.format_id for f in meta.available_video_formats] == ["mp4_1080p"]


def test_douyin_hdr_detection_and_unknown_codec_dedup():
    from omni_shared_core.media_resolver import douyin_video_formats

    item = {
        "video": {
            "bit_rate": [
                {
                    "gear_name": "4k_hdr",
                    "bit_rate": 8000000,
                    "FPS": 30,
                    "HDR_type": "2",
                    "HDR_bit": "10",
                    "is_h265": 1,
                    "play_addr": {
                        "uri": "v1",
                        "width": 3840,
                        "height": 2160,
                        "data_size": 100000,
                        "url_list": ["https://v3.douyinvod.com/hdr.mp4"],
                    },
                },
                {
                    "gear_name": "normal_1080",
                    "bit_rate": 2000000,
                    "FPS": 30,
                    "is_h265": 0,
                    "play_addr": {
                        "uri": "v2",
                        "width": 1920,
                        "height": 1080,
                        "data_size": 50000,
                        "url_list": ["https://v3.douyinvod.com/1080_h264.mp4"],
                    },
                },
            ],
            "play_addr": {
                "uri": "v2_dup",
                "width": 1920,
                "height": 1080,
                "data_size": 50000,
                "url_list": ["https://v3.douyinvod.com/1080_unknown.mp4"],
            },
        }
    }
    fmts = douyin_video_formats(item)
    assert len(fmts) == 2
    assert fmts[0]["dynamicRange"] == "HDR10"
    assert fmts[1]["vcodec"] == "h264"


def test_tiktok_does_not_hardcode_1080p_without_dimensions(monkeypatch):
    from engine import tiktok_extractor

    fake_api = MagicMock()
    fake_api.json.return_value = {
        "code": 0,
        "data": {"title": "clip", "author": {"nickname": "u"}, "duration": 10, "hdplay": "https://cdn.example/v.mp4"},
    }
    monkeypatch.setattr(tiktok_extractor.requests, "get", lambda *a, **kw: fake_api)
    meta = asyncio.run(tiktok_extractor.TikTokDirectExtractor.extract("https://www.tiktok.com/@a/video/123"))
    assert "1080P" not in meta.available_video_formats[0].resolution_label
    assert meta.available_video_formats[0].width == 0


def test_bilibili_dynamic_range_labels():
    from engine.bilibili_extractor import _build_bili_video_formats

    fmts = _build_bili_video_formats(
        [
            {"id": 126, "codecid": 12, "width": 3840, "height": 2160, "frame_rate": "60", "codecs": "dvh1", "bandwidth": 10000000},
            {"id": 125, "codecid": 12, "width": 3840, "height": 2160, "frame_rate": "60", "codecs": "hev1", "bandwidth": 9000000},
            {"id": 80, "codecid": 7, "width": 1920, "height": 1080, "frame_rate": "30", "codecs": "avc1", "bandwidth": 3000000},
        ],
        duration_sec=100,
        audio_formats=[],
    )
    by_id = {f.format_id: f for f in fmts}
    assert by_id["126-12"].dynamic_range == "Dolby Vision"
    assert by_id["125-12"].dynamic_range == "HDR"
    assert by_id["80-7"].dynamic_range == ""


def test_kuaishou_dedups_duplicate_mirror_format_ids(monkeypatch):
    from engine import platforms, kuaishou

    dup_info = {
        "id": "3xqg6a7hgbpczzc",
        "title": "ks",
        "thumbnail": "",
        "duration_ms": 10000,
        "formats": [
            {"url": "https://v1.kwaicdn.com/a/b.mp4?k=1", "width": 720, "height": 800, "fps": 30, "vcodec": "h264"},
            {"url": "https://v1.kwaicdn.com/a/b.mp4?k=2", "width": 720, "height": 800, "fps": 30, "vcodec": "h264"},
            {"url": "https://v2.kwaicdn.com/a/c.mp4?k=3", "width": 720, "height": 800, "fps": 30, "vcodec": "h264"},
        ],
    }
    monkeypatch.setattr(platforms, "page", lambda *a, **kw: MagicMock(text="<html></html>", url="https://www.kuaishou.com/short-video/3xqg6a7hgbpczzc"))
    monkeypatch.setattr(kuaishou, "parse_page", lambda *a, **kw: dup_info)
    meta = platforms.PlatformEngine._extract("https://www.kuaishou.com/short-video/3xqg6a7hgbpczzc", "快手")
    ids = [f.format_id for f in meta.available_video_formats]
    assert len(ids) == 2
    assert len(set(ids)) == 2


def test_analyze_media_preserves_first_error_when_fallback_unconfirmed(monkeypatch):
    import omni_server
    from fastapi import HTTPException

    async def fail_video(req):
        raise HTTPException(400, "[MEDIA_UNCONFIRMED] 视频源暂不可用")

    async def fail_images(req):
        raise HTTPException(400, "[NO_MEDIA] 自动页面探测未发现可导出的图片资源")

    monkeypatch.setattr(omni_server, "analyze_url", fail_video)
    monkeypatch.setattr(omni_server, "analyze_image_post", fail_images)
    client = TestClient(omni_server.app)
    resp = client.post("/api/media/analyze", json={"url": "https://www.instagram.com/reel/Dfl0uBRs4Lp/"})
    assert resp.status_code == 400
    assert "MEDIA_UNCONFIRMED" in resp.json()["errorCode"]
    assert "视频源暂不可用" in resp.json()["detail"]


def test_ytdlp_cancelable_worker_kills_hung_subprocess_quickly():
    from engine.ytdlp_engine import YtDlpEngine

    cancel = asyncio.Event()
    script = [sys.executable, "-c", "import time; time.sleep(30)"]

    def trigger_cancel():
        time.sleep(0.25)
        cancel.set()

    with patch.object(YtDlpEngine, "_worker_command", return_value=script):
        t = threading.Thread(target=trigger_cancel, daemon=True)
        t.start()
        t0 = time.monotonic()
        with pytest.raises(RuntimeError, match="CANCELLED"):
            YtDlpEngine._execute_download_cancelable(
                opts={},
                download_info={},
                hook=lambda _: None,
                post_hook=lambda _: None,
                cancel_event=cancel,
            )
        elapsed = time.monotonic() - t0
    assert elapsed < 3.0
