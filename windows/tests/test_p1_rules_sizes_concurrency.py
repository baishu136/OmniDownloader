"""P1 规则执行拦阻、体积元数据清单屏蔽/按需补查与并发在线限流孤立测试。"""
import asyncio
from collections import OrderedDict
import pytest
from fastapi.testclient import TestClient

from core.models import DownloadTask, DownloadType, FormatOption, TaskStatus, VideoMetadata
from core.rules import DownloadRule, RuleTrigger
from core.task_manager import TaskManager, _DynamicSemaphore


def test_rule_engine_rejects_disabled_or_missing_specific_rule_in_live_execution(tmp_path, monkeypatch):
    import core.config as cfg_mod
    import core.rules.store as rs_mod
    from core.rules.engine import RuleEngine

    monkeypatch.setattr(cfg_mod, "CONFIG_FILE", tmp_path / "config.json")
    store = rs_mod.RuleStore()
    disabled_rule = DownloadRule(id="r_disabled", name="禁用测试规则", enabled=False)
    store.upsert_rule(disabled_rule)
    monkeypatch.setattr("core.rules.engine.rule_store", store)

    async def fake_analyze(_url):
        return {
            "kind": "video",
            "data": VideoMetadata(
                url="https://example.test/v1",
                title="Demo",
                siteName="YouTube",
                durationText="01:00",
                availableVideoFormats=[],
            ),
        }

    async def run():
        # 1) 真实下载模式（dry_run=False）：禁用的规则禁止强制执行
        live_res = await RuleEngine.evaluate_url(
            "https://example.test/v1",
            trigger=RuleTrigger.MANUAL,
            analyze_media_fn=fake_analyze,
            rule_id="r_disabled",
            rule_mode="specific",
            dry_run=False,
        )
        assert live_res["matched"] is False
        assert live_res.get("blockedByRuleState") is True
        assert "已禁用" in live_res["reason"]

        # 2) 不存在的规则 ID：直接拒绝
        missing_res = await RuleEngine.evaluate_url(
            "https://example.test/v1",
            trigger=RuleTrigger.MANUAL,
            analyze_media_fn=fake_analyze,
            rule_id="r_not_exists",
            rule_mode="specific",
            dry_run=False,
        )
        assert missing_res["matched"] is False
        assert "未找到指定规则" in missing_res["reason"]

        # 3) 仅规则页预览测试模式（dry_run=True）仍保留草稿预览可用性
        dry_res = await RuleEngine.evaluate_url(
            "https://example.test/v1",
            trigger=RuleTrigger.MANUAL,
            analyze_media_fn=fake_analyze,
            rule_id="r_disabled",
            rule_mode="specific",
            dry_run=True,
        )
        assert dry_res["matched"] is True

    asyncio.run(run())


def test_size_helper_blocks_segmented_manifests_and_content_types(monkeypatch):
    from engine.size_helper import is_segmented_stream, probe_remote_content_length, _PROBE_CACHE

    _PROBE_CACHE.clear()
    assert is_segmented_stream("https://cdn.test/live/playlist.m3u8?token=1")
    assert is_segmented_stream("https://cdn.test/stream/manifest.mpd")
    assert is_segmented_stream("https://cdn.test/video/seg", protocol="m3u8_native")
    assert not is_segmented_stream("https://cdn.test/media/video.mp4", protocol="https")

    called = {"count": 0}

    class FakeResp:
        def __init__(self, status_code=200, headers=None, url="https://cdn.test/file"):
            self.status_code = status_code
            self.headers = headers or {}
            self.url = url
        def __enter__(self): return self
        def __exit__(self, *a): pass

    def fake_head(url, **kwargs):
        called["count"] += 1
        return FakeResp(200, {"Content-Length": "4321", "Content-Type": "application/vnd.apple.mpegurl"}, url)

    monkeypatch.setattr("engine.size_helper.requests.head", fake_head)
    monkeypatch.setattr("engine.size_helper.requests.get", fake_head)

    # URL 扩展名拦截：根本不发 HEAD 请求
    sz, src = probe_remote_content_length("https://cdn.test/hls/master.m3u8")
    assert (sz, src) == (None, "unknown")
    assert called["count"] == 0

    # 无后缀 URL 返回清单 Content-Type：必须在拿到头后拒绝把 4321 当成精确视频长度
    sz2, src2 = probe_remote_content_length("https://cdn.test/stream/12345")
    assert (sz2, src2) == (None, "unknown")
    assert called["count"] == 1


def test_probe_size_endpoint_handles_approx_override_audio_and_bili_parts(monkeypatch):
    import omni_server
    from engine.ytdlp_engine import YtDlpEngine
    from engine.bilibili_extractor import BilibiliDirectExtractor
    from engine.size_helper import _PROBE_CACHE

    _PROBE_CACHE.clear()
    # 1) yt-dlp 格式仅有 filesize_approx 粗估 + 独立音轨缺失字节：不得跳过探测！
    site_key = YtDlpEngine._key("https://www.youtube.com/watch?v=demo1", "YouTube")
    with YtDlpEngine._lock:
        YtDlpEngine._cache[site_key] = (
            1e12,
            {
                "http_headers": {"User-Agent": "TestUA"},
                "formats": [
                    {
                        "format_id": "137",
                        "url": "https://cdn.example.com/video_1080p.mp4",
                        "protocol": "https",
                        "ext": "mp4",
                        "acodec": "none",
                        "filesize_approx": 99_000_000,
                    },
                    {
                        "format_id": "140",
                        "url": "https://cdn.example.com/audio_128k.m4a",
                        "protocol": "https",
                        "ext": "m4a",
                        "vcodec": "none",
                        "abr": 128,
                    },
                    {
                        "format_id": "hls_1",
                        "url": "https://cdn.example.com/hls/playlist.m3u8",
                        "protocol": "m3u8_native",
                        "ext": "mp4",
                        "acodec": "mp4a.40.2",
                    },
                ],
            },
        )

    def fake_probe(url, headers=None, timeout=3.5, cache_key_extra="", protocol="", ext=""):
        if "video_1080p" in url:
            return 120_000_000, "exact"
        if "audio_128k" in url:
            return 8_500_000, "exact"
        return None, "unknown"

    monkeypatch.setattr("engine.size_helper.probe_remote_content_length", fake_probe)

    # 2) B站切换至未缓存分P（?p=2）时按需触发单个分P流地址补查
    monkeypatch.setattr(
        BilibiliDirectExtractor,
        "probe_part_streams",
        classmethod(lambda cls, u: {
            "headers": {"Referer": u},
            "video": {"80-12": "https://bili.cdn/video_p2.m4s"},
            "audio": {"audio-30280": "https://bili.cdn/audio_p2.m4s"},
        } if "p=2" in u else None),
    )

    def fake_probe_with_bili(url, headers=None, timeout=3.5, cache_key_extra="", protocol="", ext=""):
        if "video_p2" in url:
            return 55_000_000, "exact"
        if "audio_p2" in url:
            return 4_000_000, "exact"
        return fake_probe(url, headers, timeout, cache_key_extra, protocol, ext)

    monkeypatch.setattr("engine.size_helper.probe_remote_content_length", fake_probe_with_bili)

    client = TestClient(omni_server.app)
    res_yt = client.post("/api/media/probe-size", json={
        "url": "https://www.youtube.com/watch?v=demo1",
        "formatId": "137",
        "downloadType": "VIDEO_WITH_AUDIO",
        "audioFormat": "mp3",
        "durationMs": 60000,
    }).json()
    assert res_yt["sizeBytes"] == 120_000_000 and res_yt["sizeSource"] == "exact"
    assert res_yt["audioSizeBytes"] == 8_500_000 and res_yt["audioSizeSource"] == "exact"

    res_hls = client.post("/api/media/probe-size", json={
        "url": "https://www.youtube.com/watch?v=demo1",
        "formatId": "hls_1",
        "downloadType": "VIDEO_WITH_AUDIO",
    }).json()
    assert res_hls["sizeBytes"] is None and res_hls["sizeSource"] == "unknown"

    res_bili_p2 = client.post("/api/media/probe-size", json={
        "url": "https://www.bilibili.com/video/BV1xx411c7mD?p=2",
        "formatId": "80-12",
        "downloadType": "VIDEO_WITH_AUDIO",
    }).json()
    assert res_bili_p2["sizeBytes"] == 55_000_000 and res_bili_p2["audioSizeBytes"] == 4_000_000


def test_dynamic_concurrency_limit_applies_online_without_killing_running_tasks():
    async def scenario():
        sem = _DynamicSemaphore(2)
        started = []
        gates = {i: asyncio.Event() for i in range(5)}
        entered = {i: asyncio.Event() for i in range(5)}

        async def worker(idx):
            async with sem.slot():
                started.append(idx)
                entered[idx].set()
                await gates[idx].wait()

        tasks = [asyncio.create_task(worker(i)) for i in range(5)]
        await asyncio.gather(entered[0].wait(), entered[1].wait())
        await asyncio.sleep(0.02)
        assert sorted(started) == [0, 1] and sem.in_flight == 2

        # 在线调大并发至 4：排队中的第 2、3 号立即补位启动
        await sem.set_limit(4)
        await asyncio.gather(entered[2].wait(), entered[3].wait())
        await asyncio.sleep(0.02)
        assert sorted(started) == [0, 1, 2, 3] and sem.in_flight == 4 and not entered[4].is_set()

        # 在线调小并发至 1：运行中的 4 个绝不被强杀；需等 in_flight 降至 0 后第 4 号才放行
        await sem.set_limit(1)
        assert all(not t.done() for t in tasks[:4])
        gates[0].set(); gates[1].set(); gates[2].set()
        await asyncio.sleep(0.03)
        # 此时仍有第 3 号占着 1 个名额（in_flight == 1 == limit），第 4 号仍不得抢入
        assert not entered[4].is_set() and sem.in_flight == 1

        gates[3].set()
        await entered[4].wait()
        assert sem.in_flight == 1
        gates[4].set()
        await asyncio.gather(*tasks)
        assert sem.in_flight == 0

    asyncio.run(scenario())


def test_settings_endpoint_applies_concurrency_limit_and_validates_range(tmp_path, monkeypatch):
    import omni_server
    import core.config as cfg_mod

    monkeypatch.setattr(cfg_mod, "CONFIG_FILE", tmp_path / "config.json")
    client = TestClient(
        omni_server.app,
        base_url="http://127.0.0.1:58100",
        headers={"Origin": "http://127.0.0.1:58100"},
    )
    res = client.post("/api/settings", json={"maxConcurrentTasks": 5})
    assert res.status_code == 200
    body = res.json()
    assert body["concurrency"]["appliedImmediately"] is True
    assert body["concurrency"]["limit"] == 5
    assert omni_server.task_manager.semaphore.limit == 5

    # 非法越界值直接校验拒绝
    bad = client.post("/api/settings", json={"maxConcurrentTasks": 0})
    assert bad.status_code == 422
