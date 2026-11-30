from fastapi.testclient import TestClient
from core.models import DownloadType, FormatOption, VideoMetadata


def test_headless_mode_disables_web_ui_while_keeping_api(monkeypatch):
    import omni_server

    monkeypatch.setenv("OMNI_HEADLESS", "1")
    with TestClient(omni_server.app) as client:
        assert client.get("/").status_code == 404
        assert client.get("/favicon.ico").status_code == 404
        assert client.get("/api/settings").status_code == 200


def test_quick_download_applies_custom_quality_parameters(monkeypatch):
    import omni_server

    meta = VideoMetadata(
        url="https://example.test/watch?v=mini1",
        title="Mini Test Clip",
        author="Creator",
        siteName="网络视频",
        mediaId="mini1",
        availableVideoFormats=[
            FormatOption(formatId="f_4k_av1", resolutionLabel="4K", width=3840, height=2160, fps=60, vcodec="av01.0.08M.08", ext="mp4"),
            FormatOption(formatId="f_1080_h264", resolutionLabel="1080p", width=1920, height=1080, fps=60, vcodec="avc1.64002a", ext="mp4"),
            FormatOption(formatId="f_720_hevc", resolutionLabel="720p", width=1280, height=720, fps=30, vcodec="hev1.1.6.L120", ext="mp4"),
        ],
    )

    async def fake_analyze(req):
        return {"kind": "video", "data": meta}

    captured = {}

    async def fake_add_task(**kwargs):
        captured.update(kwargs)
        from core.models import DownloadTask, TaskStatus
        return DownloadTask(
            id="mini_task_1",
            url=kwargs["url"],
            title=kwargs["title"],
            downloadType=kwargs["download_type"],
            selectedResolution=kwargs["selected_resolution"],
            selectedVideoFormatId=kwargs["selected_video_format_id"],
            qualitySelection=kwargs["quality_selection"],
            audioFormat=kwargs["audio_format"],
            status=TaskStatus.PENDING,
        )

    monkeypatch.setattr(omni_server, "analyze_media", fake_analyze)
    monkeypatch.setattr(omni_server.task_manager, "add_task", fake_add_task)

    with TestClient(omni_server.app) as client:
        resp = client.post(
            "/api/quick-download",
            json={
                "url": "https://example.test/watch?v=mini1",
                "downloadType": DownloadType.VIDEO_WITH_AUDIO.value,
                "maxHeight": 1080,
                "codecPreference": "avc1",
                "container": "mkv",
                "dynamicRangePreference": "auto",
                "allowLowerQuality": True,
                "audioFormat": "flac",
                "useRulesIfMatched": False,
                "clientSource": "winui_mini",
            },
        )
        assert resp.status_code == 200
        body = resp.json()
        assert body["status"] == "queued"
        assert body["count"] == 1
        assert captured["selected_video_format_id"] == "f_1080_h264"
        assert captured["quality_selection"].container == "mkv"
        assert captured["quality_selection"].max_height == 1080
        assert captured["client_source"] == "winui_mini"
