"""B 站音频（audio/au）解析与路由定向回归测试。"""

from __future__ import annotations

import asyncio
import sys
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
for p in (str(WIN_DIR), str(SHARED_PY)):
    if p not in sys.path:
        sys.path.insert(0, p)


def test_extract_auid_variants():
    from engine.bilibili_extractor import BilibiliDirectExtractor as Bili

    assert Bili.extract_auid("https://m.bilibili.com/audio/au4516013") == "4516013"
    assert Bili.extract_auid("https://www.bilibili.com/audio/au4516013?type=1") == "4516013"
    assert Bili.extract_auid("https://www.bilibili.com/audio/detail?sid=4516013") == "4516013"
    assert Bili.extract_auid("https://www.bilibili.com/video/BV1cw4m1C7Fa") is None
    assert Bili.extract_auid("https://example.com/audio/au4516013") is None


def test_extract_audio_metadata_uses_quality_tiers_and_ignores_bogus_size(monkeypatch):
    from engine.bilibili_extractor import BilibiliDirectExtractor as Bili

    def fake_request_json(url, headers, context, allow_412_refresh=True):
        if "song/info" in url:
            return {
                "code": 0,
                "data": {
                    "id": 4516013,
                    "title": "测试音乐",
                    "author": "测试作者",
                    "cover": "http://i0.hdslb.com/bfs/music/test.jpg",
                    "duration": 115,
                },
            }
        if "api.bilibili.com/audio/music-service-c/url" in url:
            return {
                "code": 0,
                "data": {
                    "sid": 4516013,
                    "type": 2,
                    "size": 150,
                    "cdns": ["https://upos.example/test-320k.m4a"],
                    "qualities": [
                        {"type": 2, "desc": "高品质", "size": 150, "bps": "320kbit/s", "tag": "HQ"},
                        {"type": 1, "desc": "标准", "size": 150, "bps": "192kbit/s", "tag": ""},
                        {"type": 0, "desc": "流畅", "size": 150, "bps": "128kbit/s", "tag": ""},
                    ],
                },
            }
        raise AssertionError(f"unexpected url: {url}")

    monkeypatch.setattr(Bili, "_audio_headers", classmethod(lambda cls, auid: {"Referer": f"https://www.bilibili.com/audio/au{auid}"}))
    monkeypatch.setattr(Bili, "_request_json", classmethod(lambda cls, url, headers, context, allow_412_refresh=True: fake_request_json(url, headers, context, allow_412_refresh)))
    monkeypatch.setattr(Bili, "_verify_account", classmethod(lambda cls, headers: {"id": "", "name": "", "verified": False, "checkedAt": 0}))

    meta = asyncio.run(Bili.extract("https://m.bilibili.com/audio/au4516013"))
    assert meta.url == "https://www.bilibili.com/audio/au4516013"
    assert meta.media_id == "au4516013"
    assert meta.site_name == "哔哩哔哩"
    assert meta.thumbnail_url == "https://i0.hdslb.com/bfs/music/test.jpg"
    assert meta.available_video_formats == []
    assert [f.format_id for f in meta.available_audio_formats] == ["au-q2", "au-q1", "au-q0"]
    assert meta.available_audio_formats[0].ext == "m4a"
    assert meta.available_audio_formats[0].size_bytes > 1_000_000
    assert meta.available_audio_formats[0].size_source != "exact"


def test_analyze_media_routes_bili_audio_to_video_parser(monkeypatch):
    import omni_server
    from fastapi.testclient import TestClient

    seen = []

    async def fake_video(req):
        seen.append(("video", req.url))
        return {"url": req.url, "title": "song", "availableVideoFormats": [], "availableAudioFormats": []}

    async def fake_images(req):
        seen.append(("images", req.url))
        raise AssertionError("images parser must not be called for audio/au")

    monkeypatch.setattr(omni_server, "analyze_url", fake_video)
    monkeypatch.setattr(omni_server, "analyze_image_post", fake_images)
    client = TestClient(omni_server.app)
    resp = client.post("/api/media/analyze", json={"url": "https://m.bilibili.com/audio/au4516013"})
    assert resp.status_code == 200
    assert seen == [("video", "https://m.bilibili.com/audio/au4516013")]
