"""Cover-only jobs transfer actual images instead of skipping them as video."""
import asyncio
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import io
from pathlib import Path
import threading
import uuid

from PIL import Image
import pytest

from core.config import config
from core.models import DownloadTask, DownloadType
from engine.media_errors import code
from engine.ytdlp_engine import YtDlpEngine


@pytest.fixture
def cover_server(tmp_path):
    image = io.BytesIO()
    Image.new('RGB', (48, 32), (24, 112, 208)).save(image, format='PNG')
    payload = image.getvalue()
    (tmp_path / 'cover.png').write_bytes(payload)
    (tmp_path / 'renamed.jpg').write_bytes(payload)
    (tmp_path / 'truncated.png').write_bytes(payload[:-8])
    (tmp_path / 'wrong.jpg').write_text('<html>not an image</html>', encoding='utf-8')
    requests = []

    class Handler(SimpleHTTPRequestHandler):
        def do_GET(self):
            requests.append(self.path)
            if self.path == '/large.png':
                self.send_response(200)
                self.send_header('Content-Length', str(11 * 1024 * 1024))
                self.end_headers()
                return
            return super().do_GET()

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(('127.0.0.1', 0), partial(Handler, directory=str(tmp_path)))
    worker = threading.Thread(target=server.serve_forever, daemon=True)
    worker.start()
    yield f'http://127.0.0.1:{server.server_port}', payload, requests
    server.shutdown()
    server.server_close()
    worker.join(timeout=3)


def cover_task(url):
    return DownloadTask(id=uuid.uuid4().hex, url=url, thumbnailUrl=url,
                        title='cover-only fixture', downloadType=DownloadType.COVER)


@pytest.mark.parametrize('page_url', [False, True])
def test_direct_cover_download_preserves_image_without_video_extraction(cover_server, tmp_path, monkeypatch, page_url):
    base, payload, requests = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/cover.png')
    if page_url:
        task.url = base + '/unused-video-page'
    result = Path(asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event())))
    assert result.suffix == '.png'
    assert result.read_bytes() == payload
    with Image.open(result) as image:
        assert image.size == (48, 32)
    assert requests == ['/cover.png']
    assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()


def test_cover_http_error_remains_content_error_not_missing_video(cover_server, tmp_path, monkeypatch):
    base, _, _ = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/missing.png')
    with pytest.raises(Exception) as caught:
        asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event()))
    assert code(caught.value) == 'CONTENT_UNAVAILABLE'
    assert '引擎未返回已完成媒体文件' not in str(caught.value)
    assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()
    assert not list((tmp_path / 'exports').rglob('*'))


def test_html_disguised_as_cover_is_not_exported(cover_server, tmp_path, monkeypatch):
    base, _, _ = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/wrong.jpg')
    with pytest.raises(RuntimeError, match='封面.*图片'):
        asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event()))
    assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()
    assert not list((tmp_path / 'exports').rglob('*'))


def test_cancelled_cover_does_not_start_http_or_leave_ready_file(cover_server, tmp_path, monkeypatch):
    base, _, requests = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/cover.png')
    cancel = asyncio.Event()
    cancel.set()
    with pytest.raises(RuntimeError, match='CANCELLED'):
        asyncio.run(YtDlpEngine.download(task, lambda *args: None, cancel))
    assert requests == []
    assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()


def test_cover_export_retry_reuses_verified_image(cover_server, tmp_path, monkeypatch):
    import shutil
    base, payload, requests = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/cover.png')
    with monkeypatch.context() as patch:
        patch.setattr(shutil, 'copy2', lambda *a, **k: (_ for _ in ()).throw(OSError('fixture export denied')))
        with pytest.raises(RuntimeError, match='EXPORT_FAILED'):
            asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event()))
    assert (YtDlpEngine.workspace(task) / 'ready.json').exists()
    before = list(requests)
    result = Path(asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event())))
    assert result.read_bytes() == payload
    assert requests == before


def test_cover_extension_is_taken_from_actual_image_bytes(cover_server, tmp_path, monkeypatch):
    base, payload, _ = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/renamed.jpg')
    result = Path(asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event())))
    assert result.suffix == '.png'
    assert result.read_bytes() == payload


@pytest.mark.parametrize('name,expected', [('truncated.png', '封面.*图片'), ('large.png', '10MB')])
def test_invalid_cover_payload_is_not_cached_or_exported(cover_server, tmp_path, monkeypatch, name, expected):
    base, _, _ = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/' + name)
    with pytest.raises(RuntimeError, match=expected):
        asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event()))
    assert not list(YtDlpEngine.workspace(task).glob('*.part'))
    assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()
    assert not list((tmp_path / 'exports').rglob('*'))


def test_cover_cancelled_during_transfer_is_not_cached(cover_server, tmp_path, monkeypatch):
    base, _, _ = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = cover_task(base + '/cover.png')
    cancel = asyncio.Event()
    with pytest.raises(RuntimeError, match='CANCELLED'):
        asyncio.run(YtDlpEngine.download(task, lambda *args: cancel.set(), cancel))
    assert not list(YtDlpEngine.workspace(task).glob('*.part'))
    assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()


@pytest.mark.parametrize('name', ['cover.png', 'wrong.jpg', 'missing.png'])
def test_cover_video_metadata_fallback_also_validates_image(cover_server, tmp_path, monkeypatch, name):
    base, payload, requests = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    task = DownloadTask(id=uuid.uuid4().hex, url=base + '/video-page', title='metadata cover',
                        downloadType=DownloadType.COVER)
    monkeypatch.setattr(YtDlpEngine, '_resolve', lambda *args: {
        'id': 'fixture', 'title': 'fixture', 'thumbnail': base + '/' + name,
        'extractor': 'Fixture', 'formats': [{'format_id': 'http', 'url': base + '/unused-video.mp4',
                                           'ext': 'mp4', 'vcodec': 'avc1', 'acodec': 'mp4a'}]})
    if name == 'cover.png':
        result = Path(asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event())))
        assert result.read_bytes() == payload
    else:
        with pytest.raises(RuntimeError, match='封面.*图片|目标内容不可用'):
            asyncio.run(YtDlpEngine.download(task, lambda *args: None, asyncio.Event()))
        assert not (YtDlpEngine.workspace(task) / 'ready.json').exists()
        assert not list((tmp_path / 'exports').rglob('*'))
    assert '/unused-video.mp4' not in requests


@pytest.mark.parametrize('page_url', [
    'https://www.bilibili.com/video/BV1o7k1z2EZf/',
    'https://www.douyin.com/video/1234567890',
    'https://www.tiktok.com/@fixture/video/1234567890',
    'https://www.youtube.com/watch?v=cover-fixture',
    'https://example.test/video-page',
])
def test_selected_cover_dispatch_does_not_require_video_access(cover_server, tmp_path, monkeypatch, page_url):
    from collections import OrderedDict
    from core.models import TaskStatus
    from core.task_manager import TaskManager
    from engine.bilibili_extractor import BilibiliDirectExtractor
    from engine.domestic_extractor import DomesticDirectExtractor
    from engine.platforms import PlatformEngine
    from engine.tiktok_extractor import TikTokDirectExtractor

    base, payload, requests = cover_server
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'exports'))
    video_attempts = []

    async def must_not_download_video(*args, **kwargs):
        video_attempts.append(True)
        raise RuntimeError('A selected cover must not require video parsing or playback access')

    for engine in (BilibiliDirectExtractor, DomesticDirectExtractor, PlatformEngine, TikTokDirectExtractor):
        monkeypatch.setattr(engine, 'download', must_not_download_video)

    task = cover_task(base + '/cover.png')
    task.url = page_url

    async def scenario():
        # Exercise the real dispatcher without mutating the singleton's queue,
        # persistence writer or dedup index used by other application tests.
        manager = object.__new__(TaskManager)
        manager.tasks = OrderedDict([(task.id, task)])
        manager.cancel_events = {task.id: asyncio.Event()}
        manager.listeners = set()
        manager.semaphore = asyncio.Semaphore(1)
        manager._save_persisted_tasks = lambda: None
        manager._register_task_in_dedup_index = lambda *args, **kwargs: None
        await manager._process_task(task.id)

    asyncio.run(scenario())
    assert task.status == TaskStatus.COMPLETED, task.error_message
    assert video_attempts == []
    assert Path(task.local_file_path).read_bytes() == payload
    assert requests == ['/cover.png']


def test_bilibili_parts_keep_the_official_cover_instead_of_preview_frames():
    from engine.bilibili_extractor import collection_items
    pages = [{'page': number, 'cid': number, 'part': f'part {number}', 'duration': 1,
              'first_frame': f'https://i0.hdslb.com/bfs/storyff/preview-{number}.jpg'}
             for number in (1, 2)]
    children = collection_items({'pages': pages}, 'BV1o7k1z2EZf', 'fixture',
                                '//i0.hdslb.com/bfs/archive/official.jpg', [],
                                {'id': '', 'name': '', 'checkedAt': 0})
    assert len(children) == 2
    assert all(child.thumbnail_url == 'https://i0.hdslb.com/bfs/archive/official.jpg' for child in children)
