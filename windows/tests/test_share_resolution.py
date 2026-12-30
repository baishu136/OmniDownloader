"""No real network, browser, credentials or download files needed."""
import asyncio
from types import SimpleNamespace

import pytest
from fastapi import HTTPException

import omni_server
from core.batch_manager import links
from engine import platforms
from engine.bilibili_extractor import BilibiliDirectExtractor as Bili
from engine.url_sniffer import UrlSniffer as Sniffer

BV = 'BV1xx411c7mD'
VIDEO = f'https://www.bilibili.com/video/{BV}'


def test_skip_broken_shares_and_preserve_json_escaped_target():
    target = 'https://cdn.example/a/b?url=https://video.example/a%2Fb&sig=a+b%3D'
    text = 'https:///bad https://[ https://a.example:99999/foo ' + target.replace('/', r'\/')
    assert Sniffer.extract_url(text) == target
    assert links(text + '\u00a0' + target) == [target]
    assert Sniffer.extract_url('https://] https://?q=1') is None


def test_share_single_batch_and_nested_query():
    first = 'https://example.org/go?url=https://cdn.example/a(b)?token=a%3Db+c'
    second = 'https://b23.tv/demo'
    text = '复制「' + first.replace('https:', 'https\\:', 1) + second + '」，打开'
    assert Sniffer.extract_url(text) == first
    assert links(text) == [first, second]
    assert links('「https://b23.tv/de\u200bmo」复制 ' + second) == [second]
    assert links('av123 AV123') == ['av123']
    assert platforms.normalize('AV123').endswith('/video/av123')


@pytest.mark.parametrize('url', [
    'https://example.com/watch?file=movie.mp4',
    'https://example.com/?next=https://video.twimg.com/x',
    'https://notgooglevideo.com/videoplayback',
    'https://video.twimg.com.fake.example/video',
    'https://video.twimg.com/api/extract?file=movie.webm',
    'https://example.org/page#foo.m3u8',
    'file:///abc.mp4',
])
def test_page_not_direct(url):
    assert not Sniffer.is_direct_media_url(url)
    assert not Sniffer.is_m3u8_url(url)


def test_direct_media_and_hls():
    assert Sniffer.is_direct_media_url('https://cdn.example/clip.WEBM#t=1')
    assert Sniffer.is_direct_media_url('https://rr.example.googlevideo.com/videoplayback?foo')
    assert Sniffer.is_m3u8_url('https://example.com/movie.M3U8#t=2')
    assert Sniffer.is_m3u8_url('https://example.com/file?format=m3u8')
    assert not Sniffer.is_m3u8_url('https://example.com/?otherformat=m3u8x')


def fake_redirect(monkeypatch, target):
    calls = []

    def get(url, **kwargs):
        calls.append(url)
        return SimpleNamespace(status_code=302, headers={'Location': target}, close=lambda: None)

    monkeypatch.setattr(platforms, 'http', lambda _: SimpleNamespace(get=get))
    return calls


@pytest.mark.parametrize('host', ['www.b23.tv', 'bili2233.cn'])
def test_short_to_bili_stops_at_first_confirmed_part(monkeypatch, host):
    short = f'https://{host}/fixture'
    target = VIDEO + '?p=2'
    calls = fake_redirect(monkeypatch, target)
    assert asyncio.run(Sniffer.sanitize_and_resolve_url(short)) == target
    assert calls == [short]


def test_loop_and_bad_login_are_actionable_errors(monkeypatch):
    short = 'https://v.douyin.com/loop'
    calls = fake_redirect(monkeypatch, short)
    with pytest.raises(HTTPException) as exc:
        asyncio.run(omni_server.analyze_url(omni_server.AnalyzeRequest(url=short)))
    assert exc.value.status_code == 400 and 'NETWORK_ERROR' in exc.value.detail
    assert calls == [short]
    with pytest.raises(HTTPException) as exc:
        asyncio.run(omni_server.analyze_url(omni_server.AnalyzeRequest(url='https://www.xiaohongshu.com/login')))
    assert exc.value.status_code == 400 and 'AUTH_REQUIRED' in exc.value.detail


def test_xhs_relative_wrapper_preserves_signature():
    url = 'https://www.xiaohongshu.com/login?redirectPath=%2Fexplore%2Fabc%3Fxsec_token%3Da%253Db+c'
    assert platforms.normalize(url) == 'https://www.xiaohongshu.com/explore/abc?xsec_token=a%3Db+c'


@pytest.fixture
def bili_api(monkeypatch):
    calls = []
    data = dict(bvid=BV, aid=123, cid=11, duration=30, pages=[
        dict(cid=11, duration=10), dict(cid=22, duration=20)])
    monkeypatch.setattr(Bili, '_get_cookie_header', lambda: '')
    monkeypatch.setattr(Bili, '_view_info', lambda *args: dict(code=0, data=data))
    monkeypatch.setattr(Bili, '_verify_account', lambda *args: dict(verified=False, id='', name='', checkedAt=0))
    monkeypatch.setattr(Bili, '_expand', lambda response, *args: response)
    monkeypatch.setattr(Bili, '_probe_sources', {})

    def play(url, headers):
        calls.append(url)
        video = dict(id=80, codecid=7, width=1920, height=1080, baseUrl='https://example.com/v.m4s')
        return dict(code=0, data=dict(dash=dict(video=[video], audio=[])))

    monkeypatch.setattr(Bili, '_playinfo', play)
    return calls


@pytest.mark.parametrize('page', ['0', '-1', '3', '2a', ''])
def test_invalid_bili_page_never_requests_another_part(bili_api, page):
    url = VIDEO + '?p=' + page
    with pytest.raises(ValueError, match='CONTENT_UNAVAILABLE'):
        Bili._extract_sync(url)
    assert Bili.probe_part_streams(url) is None
    assert not bili_api


def test_bili_av_and_page_share_identity_with_probe(bili_api):
    url = 'https://www.bilibili.com/video/av123?page=2'
    meta = Bili._extract_sync(url)
    assert meta.url == VIDEO + '?p=2'
    assert meta.media_id == BV + ':22' and meta.expected_duration_ms == 20000
    assert Bili.probe_part_streams(url)
    assert len(bili_api) == 2
    assert all('bvid=' + BV + '&cid=22&' in api for api in bili_api)
    assert not Bili.extract_bvid('https://www.bilibili.com/other?codec=av01')
    assert Bili.extract_bvid('https://www.bilibili.com/festival/abc?bvid=' + BV) == BV


def test_short_link_chooses_photo_parser_once(monkeypatch):
    target = 'https://www.iesdouyin.com/share/note/12345678/'
    calls = fake_redirect(monkeypatch, target)

    async def images(req):
        return req.url

    monkeypatch.setattr(omni_server, 'analyze_image_post', images)
    short = 'https://v.douyin.com/demo'
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=short)))
    assert result == {'kind': 'images', 'data': target}
    assert calls == [short]


def test_pin_image_first_and_video_fallback(monkeypatch):
    calls = []

    async def images(req):
        calls.append('images')
        raise HTTPException(400, '[NO_MEDIA] video pin')

    async def video(req):
        calls.append('video')
        return req.url

    monkeypatch.setattr(omni_server, 'analyze_image_post', images)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    url = 'https://www.pinterest.com/pin/1234567/'
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))
    assert result == {'kind': 'video', 'data': url}
    assert calls == ['images', 'video']


def test_direct_url_does_not_confuse_access_token_with_relay():
    import base64
    payload = base64.urlsafe_b64encode(b'{"url":"https://example.org/other.mp4"}').decode().rstrip('=')
    url = f'https://cdn.example/movie.webm?xsec_token=eyJ.{payload}.x'
    result = asyncio.run(omni_server.analyze_url(omni_server.AnalyzeRequest(url=url)))
    assert result.url == url
    assert result.available_video_formats[0].ext == 'webm'
    assert Sniffer.unpack_direct_media_url(url.replace('xsec_token', 'token'))[0] == 'https://example.org/other.mp4'
