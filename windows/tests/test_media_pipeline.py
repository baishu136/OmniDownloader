"""Exercise real HTTP transfers and bundled FFmpeg, without platform accounts."""
import asyncio
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import threading
import time
import uuid

import pytest

from core.config import config
from core.models import DownloadTask, DownloadType, QualitySelection
from engine.ffmpeg_helper import get_ffmpeg_path
from engine.media_verifier import probe
from engine.ytdlp_engine import YtDlpEngine


def test_gif_conversion_uses_content_and_validates_frames(media_server, tmp_path):
    from engine.ffmpeg_helper import FFmpegHelper
    from engine.gif_media import inspect_gif, verify_gif
    source = media_server[1] / 'fixture.mp4'
    disguised = tmp_path / 'renamed.gif'
    disguised.write_bytes(source.read_bytes())
    assert inspect_gif(disguised) is None
    with pytest.raises(RuntimeError, match='POSTPROCESS_FAILED'): verify_gif(disguised)
    output = tmp_path / 'converted.gif'
    assert asyncio.run(FFmpegHelper.convert_to_gif(str(disguised), str(output)))
    verify_gif(output)
    assert inspect_gif(output)['frames'] > 1
    assert inspect_gif(output)['durationMs'] >= 800
    assert output.read_bytes()[:6] in (b'GIF87a', b'GIF89a')
    assert disguised.read_bytes() == source.read_bytes()
    assert not asyncio.run(FFmpegHelper.convert_to_gif(str(disguised), str(disguised)))
    copy = tmp_path / 'copy.gif'
    assert asyncio.run(FFmpegHelper.convert_to_gif(str(output), str(copy)))
    assert copy.read_bytes() == output.read_bytes()
    copy.write_bytes(copy.read_bytes()[:-1])
    assert inspect_gif(copy) is None


def test_gif_cached_mp4_is_converted_before_export(media_server, monkeypatch, tmp_path):
    import json
    from engine.gif_media import verify_gif
    task = DownloadTask(id='gif-cache-test', url=media_server[0], title='cached', downloadType=DownloadType.GIF)
    work = tmp_path / 'work'; work.mkdir()
    cached = work / 'old-result.mp4'; cached.write_bytes((media_server[1] / 'fixture.mp4').read_bytes())
    (work / 'ready.json').write_text(json.dumps({'signature': YtDlpEngine.signature(task), 'file': cached.name}))
    monkeypatch.setattr(YtDlpEngine, 'workspace', lambda _: work)
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'export'))
    result = YtDlpEngine._download_sync(task, lambda *args: None, threading.Event())
    assert Path(result).suffix == '.gif'
    verify_gif(result)


@pytest.mark.parametrize('kind', [DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY])
def test_gif_named_mp4_is_encoded_as_real_mp4_on_cached_export(tmp_path, monkeypatch, kind):
    import json
    from engine.gif_media import inspect_gif
    source = Path(__file__).resolve().parents[2] / 'app/src/androidTest/assets/animated.gif'
    task = DownloadTask(id='gif-to-video', url='https://example.test/animation', title='animation', downloadType=kind)
    work = tmp_path / 'work'; work.mkdir()
    cached = work / 'wrong-extension.mp4'; cached.write_bytes(source.read_bytes())
    assert inspect_gif(cached)['frames'] == 2
    (work / 'ready.json').write_text(json.dumps({'signature': YtDlpEngine.signature(task), 'file': cached.name}))
    monkeypatch.setattr(YtDlpEngine, 'workspace', lambda _: work)
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'export'))
    result = Path(YtDlpEngine._download_sync(task, lambda *args: None, threading.Event()))
    assert result.suffix == '.mp4' and result.read_bytes()[4:8] == b'ftyp'
    assert inspect_gif(result) is None
    actual = probe(result)
    assert actual['width'] == 16 and actual['height'] == 16 and actual['duration'] > 0


@pytest.fixture
def media_server(tmp_path):
    exe = get_ffmpeg_path()
    subprocess.run([exe, '-y', '-f', 'lavfi', '-i', 'color=c=blue:s=320x180:r=25',
                    '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=44100',
                    '-t', '1', '-c:v', 'libx264', '-bf', '0', '-pix_fmt', 'yuv420p', '-c:a', 'aac',
                    str(tmp_path / 'fixture.mp4')], check=True, capture_output=True)
    class Handler(SimpleHTTPRequestHandler):
        def log_message(self, *args): pass
    server = ThreadingHTTPServer(('127.0.0.1', 0), partial(Handler, directory=str(tmp_path)))
    worker = threading.Thread(target=server.serve_forever, daemon=True); worker.start()
    yield f'http://127.0.0.1:{server.server_port}/fixture.mp4', tmp_path
    server.shutdown(); server.server_close(); worker.join(timeout=3)


def seed(url):
    info = {'id': 'fixture', 'title': 'fixture', 'extractor': 'Fixture', 'duration': 1,
            'formats': [{'format_id': 'source', 'url': url, 'ext': 'mp4', 'protocol': 'http',
                         'width': 320, 'height': 180, 'vcodec': 'avc1', 'acodec': 'mp4a'}]}
    YtDlpEngine._cache[YtDlpEngine._key(url, '未知平台')] = (time.monotonic(), info)
    # UrlSniffer's exact current generic label is intentionally discovered here.
    from engine.url_sniffer import UrlSniffer
    YtDlpEngine._cache[YtDlpEngine._key(url, UrlSniffer.identify_site(url))] = (time.monotonic(), info)


@pytest.mark.parametrize('kind,audio', [(DownloadType.VIDEO_WITH_AUDIO, True), (DownloadType.VIDEO_ONLY, False)])
def test_http_download_and_actual_output(media_server, monkeypatch, kind, audio):
    url, directory = media_server
    monkeypatch.setattr(config, 'download_dir', str(directory / 'exports'))
    seed(url)
    task = DownloadTask(id=uuid.uuid4().hex, url=url, title='real transfer', downloadType=kind,
                        selectedVideoFormatId='source', qualitySelection=QualitySelection(mode='EXACT_FORMAT'))
    result = asyncio.run(YtDlpEngine.download(task, lambda *a: None, asyncio.Event()))
    actual = probe(result)
    assert (actual['width'], actual['height'], actual['audio']) == (320, 180, audio)
    assert abs(actual['duration'] - 1) < .2


def test_export_failure_reuses_verified_output(media_server, monkeypatch):
    import shutil
    url, directory = media_server
    monkeypatch.setattr(config, 'download_dir', str(directory / 'exports'))
    seed(url)
    task = DownloadTask(id=uuid.uuid4().hex, url=url, title='retry', downloadType=DownloadType.VIDEO_WITH_AUDIO,
                        selectedVideoFormatId='source')
    original = shutil.copy2
    with monkeypatch.context() as patch:
        patch.setattr(shutil, 'copy2', lambda *a, **k: (_ for _ in ()).throw(OSError('fixture denied')))
        with pytest.raises(RuntimeError, match='EXPORT_FAILED'):
            asyncio.run(YtDlpEngine.download(task, lambda *a: None, asyncio.Event()))
    # A retry must not re-extract or redownload anything, even with the cache gone.
    YtDlpEngine._cache.clear()
    with monkeypatch.context() as patch:
        patch.setattr(YtDlpEngine, '_resolve', lambda *a: (_ for _ in ()).throw(AssertionError('must not parse again')))
        result = asyncio.run(YtDlpEngine.download(task, lambda *a: None, asyncio.Event()))
    assert Path(result).stat().st_size > 0


def test_uncached_direct_media_uses_real_generic_extractor(media_server, monkeypatch):
    url, directory = media_server
    monkeypatch.setattr(config, 'download_dir', str(directory / 'exports'))
    YtDlpEngine._cache.clear()
    task = DownloadTask(id=uuid.uuid4().hex, url=url, title='direct', downloadType=DownloadType.VIDEO_WITH_AUDIO)
    result = asyncio.run(YtDlpEngine.download(task, lambda *a: None, asyncio.Event()))
    assert probe(result)['audio']


def test_unknown_audio_metadata_does_not_reject_a_real_silent_loop(media_server, monkeypatch):
    from engine.url_sniffer import UrlSniffer
    url, directory = media_server
    silent = directory / 'silent.mp4'
    subprocess.run([get_ffmpeg_path(), '-y', '-i', str(directory / 'fixture.mp4'), '-an', '-c:v', 'copy', str(silent)], check=True, capture_output=True)
    silent.replace(directory / 'fixture.mp4')
    monkeypatch.setattr(config, 'download_dir', str(directory / 'silent-export'))
    info = {'id':'loop','title':'loop','extractor':'Fixture','duration':1,
            'formats':[{'format_id':'http','url':url,'ext':'mp4','protocol':'http','width':0,'height':0,'vcodec':None,'acodec':None}]}
    YtDlpEngine._cache[YtDlpEngine._key(url, UrlSniffer.identify_site(url))] = (time.monotonic(), info)
    task=DownloadTask(id=uuid.uuid4().hex,url=url,title='silent loop',downloadType=DownloadType.VIDEO_WITH_AUDIO,selectedVideoFormatId='http')
    result=asyncio.run(YtDlpEngine.download(task,lambda *a:None,asyncio.Event()))
    actual=probe(result)
    assert actual['width']==320 and not actual['audio']


def test_native_hls_source_enumerates_manifest_before_download(media_server, monkeypatch):
    from core.models import FormatOption
    from core.session_store import sessions
    from engine.platforms import PlatformEngine
    source_url, directory = media_server
    subprocess.run([get_ffmpeg_path(), '-y', '-i', str(directory / 'fixture.mp4'), '-c', 'copy',
                    '-f', 'hls', '-hls_time', '1', str(directory / 'stream.m3u8')], check=True, capture_output=True)
    from core.custom_cookies import custom_cookie_generation
    url = 'https://www.xiaoheihe.cn/app/bbs/link/fixture'
    monkeypatch.setattr(config, 'download_dir', str(directory / 'hls-export'))
    PlatformEngine._sources[url] = {'urls': [source_url.replace('fixture.mp4', 'stream.m3u8')],
        'formats': [FormatOption(formatId='native-source', resolutionLabel='HLS')], 'site': '小黑盒', 'frames': [],
        'id': 'fixture', 'generation': sessions.status('小黑盒')['generation'],
        'scope': (config.proxy_url, custom_cookie_generation(url)), 'created': time.monotonic()}
    task = DownloadTask(id=uuid.uuid4().hex, url=url, title='native-hls', downloadType=DownloadType.VIDEO_WITH_AUDIO,
                        selectedVideoFormatId='native-source', qualitySelection=QualitySelection(mode='EXACT_FORMAT'))
    result = asyncio.run(PlatformEngine.download(task, lambda *a: None, asyncio.Event()))
    assert probe(result)['width'] == 320


def test_real_8k_priority_and_4k_ceiling(media_server, monkeypatch):
    url, directory = media_server
    for name, dimensions in [('4k', '3840x2160'), ('8k', '7680x4320')]:
        subprocess.run([get_ffmpeg_path(), '-y', '-f', 'lavfi', '-i', f'color=c=blue:s={dimensions}:r=1',
                        '-frames:v', '1', '-c:v', 'libx264', '-preset', 'ultrafast', '-threads', '2', '-pix_fmt', 'yuv420p',
                        str(directory / f'{name}.mp4')], check=True, capture_output=True)
    from engine.url_sniffer import UrlSniffer
    info = {'id': 'quality-fixture', 'title': 'quality', 'duration': 1, 'extractor': 'Fixture', 'formats': [
        {'format_id': name, 'width': w, 'height': h, 'vcodec': 'avc1', 'acodec': 'none', 'ext': 'mp4',
         'url': url.replace('fixture.mp4', name + '.mp4')} for name, w, h in [('4k', 3840, 2160), ('8k', 7680, 4320)]]}
    monkeypatch.setattr(config, 'download_dir', str(directory / 'high-resolution'))
    YtDlpEngine._cache[YtDlpEngine._key(url, UrlSniffer.identify_site(url))] = (time.monotonic(), info)
    for policy, dimensions in [(QualitySelection(), (7680, 4320)), (QualitySelection(mode='MAX_HEIGHT', maxHeight=2160), (3840, 2160))]:
        task = DownloadTask(id=uuid.uuid4().hex, url=url, title='quality', downloadType=DownloadType.VIDEO_ONLY, qualitySelection=policy)
        result = asyncio.run(YtDlpEngine.download(task, lambda *a: None, asyncio.Event()))
        actual = probe(result)
        assert (actual['width'], actual['height']) == dimensions


def test_ugoira_variable_delays_and_odd_dimensions(tmp_path):
    from PIL import Image
    from engine.platforms import concat_text
    frames = [{'file': '0.png', 'delay': 80}, {'file': '1.png', 'delay': 230}, {'file': '2.png', 'delay': 390}]
    directory = tmp_path / 'frames'; directory.mkdir()
    for f, color in zip(frames, ['red', 'green', 'blue']): Image.new('RGB', (101, 99), color).save(directory / f['file'])
    concat = tmp_path / 'frames.ffconcat'; concat.write_text(concat_text(frames), encoding='utf-8')
    output = tmp_path / 'ugoira.mp4'
    subprocess.run([get_ffmpeg_path(), '-y', '-safe', '0', '-f', 'concat', '-i', str(concat), '-t', '0.701',
                    '-fps_mode', 'vfr', '-vf', 'pad=ceil(iw/2)*2:ceil(ih/2)*2', '-c:v', 'libx264', '-bf', '0', '-pix_fmt', 'yuv420p', str(output)],
                   check=True, capture_output=True)
    actual = probe(output)
    assert (actual['width'], actual['height']) == (102, 100)
    assert abs(actual['duration'] - .700) < .05


def test_stale_requested_formats_do_not_corrupt_single_format_download(media_server, monkeypatch):
    """回归测试：残留的 requested_formats 不得导致单流下载拼接 URL 引发 404。"""
    from engine.url_sniffer import UrlSniffer
    url, directory = media_server
    monkeypatch.setattr(config, 'download_dir', str(directory / 'stale-export'))
    stale_video = url.replace('fixture.mp4', 'missing-video.m3u8')
    stale_audio = url.replace('fixture.mp4', 'missing-audio.m3u8')
    info = {
        'id': 'x-stale-fixture',
        'title': 'stale fixture',
        'extractor': 'Twitter',
        'duration': 1,
        'format': 'hls-1+hls-audio',
        'format_id': 'hls-1+hls-audio',
        'ext': 'mp4',
        'protocol': 'm3u8_native+m3u8_native',
        'requested_formats': [
            {'format_id': 'hls-1', 'url': stale_video, 'ext': 'mp4', 'protocol': 'm3u8_native', 'vcodec': 'avc1', 'acodec': 'none'},
            {'format_id': 'hls-audio', 'url': stale_audio, 'ext': 'mp4', 'protocol': 'm3u8_native', 'vcodec': 'none', 'acodec': 'mp4a'},
        ],
        'formats': [
            {'format_id': 'http-2176', 'url': url, 'ext': 'mp4', 'protocol': 'https', 'width': 320, 'height': 180, 'vcodec': None, 'acodec': None},
            {'format_id': 'hls-1', 'url': stale_video, 'ext': 'mp4', 'protocol': 'm3u8_native', 'width': 320, 'height': 180, 'vcodec': 'avc1', 'acodec': 'none'},
            {'format_id': 'hls-audio', 'url': stale_audio, 'ext': 'mp4', 'protocol': 'm3u8_native', 'vcodec': 'none', 'acodec': 'mp4a'},
        ],
    }
    YtDlpEngine._cache[YtDlpEngine._key(url, UrlSniffer.identify_site(url))] = (time.monotonic(), info)
    task = DownloadTask(id=uuid.uuid4().hex, url=url, title='stale requested formats', downloadType=DownloadType.VIDEO_WITH_AUDIO)
    result = asyncio.run(YtDlpEngine.download(task, lambda *a: None, asyncio.Event()))
    actual = probe(result)
    assert (actual['width'], actual['height'], actual['audio']) == (320, 180, True)


def test_audio_only_uses_probed_source_audio_duration_when_video_container_has_silent_outro(media_server, monkeypatch, tmp_path):
    """回归测试：视频容器带片尾静音导致源音轨短于视频总时长时，完整转码的纯音频应以源音轨时长通过校验。"""
    from core.models import AudioFormat
    from engine.url_sniffer import UrlSniffer
    url, directory = media_server
    short_audio = directory / 'short_audio.m4a'
    subprocess.run(
        [get_ffmpeg_path(), '-y', '-f', 'lavfi', '-i', 'sine=frequency=440:duration=10', '-c:a', 'aac', str(short_audio)],
        check=True, capture_output=True,
    )
    audio_url = url.replace('fixture.mp4', 'short_audio.m4a')
    monkeypatch.setattr(config, 'download_dir', str(tmp_path / 'audio-out'))
    info = {
        'id': 'bili-silent-outro',
        'title': 'silent outro audio',
        'extractor': 'BilibiliNative',
        'duration': 14.0,  # 视频容器比 10s 音轨长 4s（超过 2s 容差）
        'formats': [
            {'format_id': 'audio-30280', 'url': audio_url, 'ext': 'm4a', 'protocol': 'https', 'vcodec': 'none', 'acodec': 'mp4a.40.2'},
        ],
    }
    YtDlpEngine._cache[YtDlpEngine._key(audio_url, UrlSniffer.identify_site(audio_url))] = (time.monotonic(), info)
    task = DownloadTask(
        id=uuid.uuid4().hex,
        url=audio_url,
        title='silent outro audio',
        downloadType=DownloadType.AUDIO_ONLY,
        audioFormat=AudioFormat.FLAC,
    )
    result = asyncio.run(YtDlpEngine.download(task, lambda *a: None, threading.Event()))
    actual = probe(result)
    assert Path(result).suffix == '.flac'
    assert actual['audio'] is True
    assert abs(actual['duration'] - 10.0) < 0.5
