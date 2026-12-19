import json
from types import SimpleNamespace
from fastapi.testclient import TestClient


def test_size_helper_exact_approx_and_unknown():
    from engine.size_helper import resolve_format_size_fields, format_size_text

    assert resolve_format_size_fields(exact_bytes=10485760) == (10485760, "exact", "10.0 MB")
    assert resolve_format_size_fields(approx_bytes=2097152) == (2097152, "approx", "约 2.0 MB")
    b, src, txt = resolve_format_size_fields(bitrate_bps=8_000_000, duration_sec=60)
    assert src == "approx"
    assert b == 60_000_000
    assert txt.startswith("约 ")
    assert resolve_format_size_fields() == (None, "unknown", "")
    assert format_size_text(0) == ""


def test_bilibili_collection_scales_episode_sizes_by_duration():
    from core.models import FormatOption
    from engine.bilibili_extractor import collection_items

    data = {
        "pages": [
            {"page": 1, "cid": 1001, "part": "Short", "duration": 60},
            {"page": 2, "cid": 1002, "part": "Long", "duration": 600},
        ]
    }
    raw_v = [{"id": 80, "codecid": 12, "width": 1920, "height": 1080, "codecs": "hev1.1", "bandwidth": 4_000_000, "frame_rate": "60/1"}]
    raw_a = [{"id": 30280, "codecs": "mp4a.40.2", "bandwidth": 128_000}]
    children = collection_items(
        data,
        "BV1xx411c7mD",
        "owner",
        "https://i0.hdslb.com/a.jpg",
        [FormatOption(formatId="80-12", resolutionLabel="1080p")],
        {"id": "", "name": "", "checkedAt": 0},
        raw_video_streams=raw_v,
        raw_audio_streams=raw_a,
    )
    assert len(children) == 2
    f1 = children[0].available_video_formats[0]
    f2 = children[1].available_video_formats[0]
    assert f1.size_bytes == 30_000_000
    assert f1.size_source == "approx"
    assert f1.audio_size_bytes == 960_000
    assert f2.size_bytes == 300_000_000
    assert f2.audio_size_bytes == 9_600_000


def test_probe_size_uses_head_and_range_without_downloading(monkeypatch):
    import omni_server
    from engine.platforms import PlatformEngine
    from core.models import FormatOption
    from engine import size_helper

    size_helper._PROBE_CACHE.clear()
    calls = []

    def fake_head(url, headers=None, proxies=None, timeout=3.5, allow_redirects=True):
        calls.append(("HEAD", url))
        return SimpleNamespace(status_code=405, headers={})

    class FakeResp:
        status_code = 206
        headers = {"Content-Range": "bytes 0-0/98765432"}

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

    def fake_get(url, headers=None, proxies=None, timeout=3.5, stream=True, allow_redirects=True):
        calls.append(("GET", url, headers.get("Range")))
        assert stream is True
        return FakeResp()

    monkeypatch.setattr(size_helper.requests, "head", fake_head)
    monkeypatch.setattr(size_helper.requests, "get", fake_get)

    url = "https://www.douyin.com/video/7000000000000000000"
    PlatformEngine._sources[url] = {
        "formats": [FormatOption(formatId="dy_test1", resolutionLabel="1080p", width=1920, height=1080)],
        "urls": ["https://cdn.example.test/video.mp4"],
        "site": "抖音",
        "frames": [],
    }
    try:
        client = TestClient(omni_server.app)
        resp = client.post("/api/media/probe-size", json={
            "url": url,
            "formatId": "dy_test1",
            "downloadType": "VIDEO_WITH_AUDIO",
        })
        assert resp.status_code == 200
        payload = resp.json()
        assert payload["sizeBytes"] == 98765432
        assert payload["sizeSource"] == "exact"
        assert calls[0][0] == "HEAD"
        assert calls[1] == ("GET", "https://cdn.example.test/video.mp4", "bytes=0-0")
    finally:
        PlatformEngine._sources.pop(url, None)
