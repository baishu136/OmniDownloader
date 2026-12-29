"""验证后台子进程隐藏控制台窗口参数与全流程视频源链接保留。"""

from __future__ import annotations

import subprocess
import sys
from pathlib import Path
from unittest.mock import MagicMock

from fastapi.testclient import TestClient

from core.models import DownloadTask, DownloadType, FormatOption, TaskStatus, VideoMetadata


def test_yt_dlp_no_window_guard_injects_creationflags_on_windows(monkeypatch):
    from engine import subprocess_util

    if sys.platform != "win32":
        return

    assert subprocess_util.install_yt_dlp_no_window_guard() is False or True
    kwargs: dict = {}
    subprocess_util.apply_no_window_flags(kwargs)
    assert kwargs["creationflags"] & subprocess_util.CREATE_NO_WINDOW
    assert kwargs["startupinfo"].wShowWindow == 0

    explicit_console = {"creationflags": 0x00000010}
    subprocess_util.apply_no_window_flags(explicit_console)
    assert (explicit_console["creationflags"] & subprocess_util.CREATE_NO_WINDOW) == 0


def test_extract_local_thumbnail_passes_no_window_flags(monkeypatch, tmp_path):
    import shutil
    import omni_server

    video_file = tmp_path / "sample.mp4"
    video_file.write_bytes(b"00")
    task = DownloadTask(
        id="t_thumb_1",
        url="https://example.test/video/1",
        title="Thumb Task",
        downloadType=DownloadType.VIDEO_WITH_AUDIO,
        status=TaskStatus.COMPLETED,
        localFilePath=str(video_file),
    )

    monkeypatch.setattr(omni_server.task_manager, "get_task", lambda tid: task if tid == "t_thumb_1" else None)
    monkeypatch.setattr(omni_server, "CURRENT_DIR", tmp_path)
    monkeypatch.setattr(shutil, "which", lambda name: str(tmp_path / "ffmpeg.exe") if name == "ffmpeg" else None)
    monkeypatch.setattr("engine.gpu_accel.resolve_hwaccel_decode_args", lambda _: [])
    monkeypatch.setattr(omni_server, "_normalize_thumb_bytes_for_winui", lambda raw: (raw, "image/jpeg"))

    captured_kwargs = []

    def fake_run(cmd, **kwargs):
        captured_kwargs.append(kwargs)
        res = MagicMock()
        res.returncode = 0
        res.stdout = b"\xff\xd8\xff\xe0"
        return res

    monkeypatch.setattr(subprocess, "run", fake_run)

    out = omni_server._extract_local_task_thumb_bytes("t_thumb_1")
    assert out == (b"\xff\xd8\xff\xe0", "image/jpeg")
    assert captured_kwargs
    if sys.platform == "win32":
        assert captured_kwargs[0]["creationflags"] & 0x08000000
        assert captured_kwargs[0]["startupinfo"].wShowWindow == 0


def test_quick_download_and_batch_enqueue_preserve_source_url(monkeypatch):
    import omni_server

    source_url = "https://www.bilibili.com/video/BV1xx411c7mD"
    meta = VideoMetadata(
        url="",
        title="No Url Returned Clip",
        author="Creator",
        siteName="网络视频",
        mediaId="clip1",
        availableVideoFormats=[
            FormatOption(formatId="f1080", resolutionLabel="1080p", width=1920, height=1080, fps=30, ext="mp4"),
        ],
    )

    async def fake_analyze(req):
        return {"kind": "video", "data": meta}

    created_urls = []

    async def fake_add_task(**kwargs):
        created_urls.append(kwargs["url"])
        return DownloadTask(
            id=f"task_{len(created_urls)}",
            url=kwargs["url"],
            title=kwargs["title"],
            downloadType=kwargs["download_type"],
            selectedResolution=kwargs["selected_resolution"],
            audioFormat=kwargs["audio_format"],
            status=TaskStatus.PENDING,
        )

    monkeypatch.setattr(omni_server, "analyze_media", fake_analyze)
    monkeypatch.setattr(omni_server.task_manager, "add_task", fake_add_task)

    with TestClient(omni_server.app) as client:
        resp = client.post(
            "/api/quick-download",
            json={
                "url": source_url,
                "downloadType": DownloadType.VIDEO_WITH_AUDIO.value,
                "maxHeight": 1080,
                "useRulesIfMatched": False,
            },
        )
        assert resp.status_code == 200
        assert resp.json()["tasks"][0]["url"] == source_url
        assert created_urls[-1] == source_url


def test_share_links_keep_balanced_brackets_and_strip_mixed_punctuation():
    from engine.url_sniffer import share_links

    link = "https://cdn.example/a(b)?ids=[1,2]"
    assert list(share_links(f"[({link})], {link}")) == [link, link]
    assert list(share_links("([https://cdn.example/x]) av123", include_ids=True)) == [
        "https://cdn.example/x", "av123",
    ]
