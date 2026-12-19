"""Bilibili video errors must not be replaced by an unrelated image error."""
import asyncio

from fastapi import HTTPException
from fastapi.testclient import TestClient
import pytest

import omni_server
from core.platform_hosts import BILIBILI_SHORT_HOSTS, is_bilibili_short_host
from engine.bilibili_extractor import BilibiliDirectExtractor
from engine.media_errors import code


VIDEO = 'https://www.bilibili.com/video/BV1o7k1z2EZf/'


@pytest.mark.parametrize('url', [VIDEO, VIDEO.replace('/video/', '/ja-JP/video/'), VIDEO.replace('/video/', '/zh-Hans/video/')])
@pytest.mark.parametrize('reason', ['[MEDIA_UNCONFIRMED] no DASH fixture', '[EXTRACTOR_CHANGED] invalid response fixture'])
def test_bilibili_video_failure_does_not_call_the_image_parser(monkeypatch, url, reason):
    calls = []

    async def video(req):
        calls.append('video')
        raise HTTPException(400, reason)

    async def image(req):
        calls.append('images')
        raise HTTPException(400, '[NO_MEDIA] 需要B站单条动态或opus图文链接')

    monkeypatch.setattr(omni_server, 'analyze_url', video)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    with TestClient(omni_server.app) as client:
        response = client.post('/api/media/analyze', json={'url': url})
    assert response.status_code == 400
    assert response.json()['detail'] == reason
    assert calls == ['video']


@pytest.mark.parametrize('target,kind', [(VIDEO.replace('/video/', '/ja-JP/video/'), 'video'), ('https://www.bilibili.com/opus/123456', 'images')])
def test_bilibili_short_link_is_resolved_before_selecting_the_parser(monkeypatch, target, kind):
    resolutions = []
    calls = []

    async def resolve(url, proxy=''):
        resolutions.append(url)
        return target

    async def video(req):
        calls.append(('video', req.url))
        return {'url': req.url}

    async def image(req):
        calls.append(('images', req.url))
        return {'url': req.url, 'resources': []}

    monkeypatch.setattr(omni_server.UrlSniffer, 'sanitize_and_resolve_url', resolve)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='https://b23.tv/9eo1geA')))
    assert result['kind'] == kind
    assert resolutions == ['https://b23.tv/9eo1geA']
    assert calls == [(kind, target)]


@pytest.mark.parametrize('url', ['https://t.bilibili.com/123456', 'https://www.bilibili.com/opus/123456'])
def test_bilibili_image_content_does_not_need_video_playback(monkeypatch, url):
    calls = []

    async def video(req):
        calls.append('video')
        raise HTTPException(400, '[NO_MEDIA] not a BV video')

    async def image(req):
        calls.append('images')
        return {'url': req.url, 'resources': [{'id': 'p1'}]}

    monkeypatch.setattr(omni_server, 'analyze_url', video)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    assert asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))['kind'] == 'images'
    assert calls == ['images']


def test_unknown_bilibili_content_keeps_the_first_error_if_both_parsers_fail(monkeypatch):
    async def video(req):
        raise HTTPException(400, '[EXTRACTOR_CHANGED] original video fixture')

    async def image(req):
        raise HTTPException(400, '[NO_MEDIA] unrelated images fixture')

    monkeypatch.setattr(omni_server, 'analyze_url', video)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    with pytest.raises(HTTPException, match='original video fixture'):
        asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='https://www.bilibili.com/unknown')))


def test_bilibili_short_link_failure_keeps_the_network_error(monkeypatch):
    async def resolve(url, proxy=''):
        raise RuntimeError('[CHALLENGE_REQUIRED] short link fixture')

    monkeypatch.setattr(omni_server.UrlSniffer, 'sanitize_and_resolve_url', resolve)
    with TestClient(omni_server.app, raise_server_exceptions=False) as client:
        response = client.post('/api/media/analyze', json={'url': 'https://b23.tv/9eo1geA'})
    assert response.status_code == 400
    assert response.json()['errorCode'] == 'CHALLENGE_REQUIRED'
    assert 'short link fixture' in response.json()['detail']


@pytest.mark.parametrize('api_code,expected', [(-352, 'CHALLENGE_REQUIRED'), (-412, 'CHALLENGE_REQUIRED'), (-101, 'AUTH_REQUIRED'), (-404, 'CONTENT_UNAVAILABLE')])
def test_bilibili_view_failure_keeps_its_api_category(monkeypatch, api_code, expected):
    class Response:
        def json(self):
            return {'code': api_code, 'message': 'synthetic API refusal'}

    monkeypatch.setattr(BilibiliDirectExtractor, '_get_cookie_header', lambda: '')
    monkeypatch.setattr(BilibiliDirectExtractor.session, 'get', lambda *args, **kwargs: Response())
    with pytest.raises(RuntimeError) as error:
        BilibiliDirectExtractor._extract_sync(VIDEO)
    assert code(error.value) == expected
    assert str(api_code) in str(error.value)


def test_bilibili_guest_buvid_is_preserved_across_cookie_header_calls(monkeypatch):
    import http.cookiejar
    from types import SimpleNamespace
    from core import session_store

    fake_jar = http.cookiejar.CookieJar()
    for dom in ('.bilibili.com', 'api.bilibili.com'):
        fake_jar.set_cookie(http.cookiejar.Cookie(
            version=0, name='DATE', value='1', port=None, port_specified=False,
            domain=dom, domain_specified=True, domain_initial_dot=dom.startswith('.'),
            path='/', path_specified=True, secure=True, expires=None, discard=True,
            comment=None, comment_url=None, rest={}, rfc2109=False,
        ))

    monkeypatch.setattr(BilibiliDirectExtractor, '_cookies_ready', False)
    monkeypatch.setattr(BilibiliDirectExtractor, '_guest_cookies', {})
    monkeypatch.setattr(session_store.sessions, 'jar', lambda site: fake_jar)
    monkeypatch.setattr(session_store.sessions, 'is_enabled', lambda site: False)
    monkeypatch.setattr(
        BilibiliDirectExtractor.session,
        'get',
        lambda url, **kwargs: SimpleNamespace(
            status_code=200,
            json=lambda: {'code': 0, 'data': {'b_3': 'BUVID3-FIXTURE', 'b_4': 'BUVID4-FIXTURE'}},
        ),
    )

    header1 = BilibiliDirectExtractor._get_cookie_header()
    header2 = BilibiliDirectExtractor._get_cookie_header()
    assert 'buvid3=BUVID3-FIXTURE' in header1
    assert 'buvid4=BUVID4-FIXTURE' in header1
    assert 'buvid3=BUVID3-FIXTURE' in header2


def test_bilibili_412_refreshes_guest_cookies_and_retries_once(monkeypatch):
    from types import SimpleNamespace

    monkeypatch.setattr(BilibiliDirectExtractor, '_guest_cookies', {'buvid3': 'OLD_B3'})
    monkeypatch.setattr(BilibiliDirectExtractor, '_cookies_ready', True)
    monkeypatch.setattr(BilibiliDirectExtractor, '_get_cookie_header', lambda: f"buvid3={BilibiliDirectExtractor._guest_cookies.get('buvid3', '')}")

    calls = []

    def fake_get(url, headers=None, **kwargs):
        calls.append((url, (headers or {}).get('Cookie', '')))
        if 'finger/spi' in url:
            return SimpleNamespace(status_code=200, json=lambda: {'code': 0, 'data': {'b_3': 'FRESH_B3', 'b_4': 'FRESH_B4'}})
        if 'OLD_B3' in (headers or {}).get('Cookie', ''):
            return SimpleNamespace(status_code=412, json=lambda: (_ for _ in ()).throw(ValueError('HTML 412')))
        if 'web-interface/view' in url:
            return SimpleNamespace(status_code=200, json=lambda: {
                'code': 0,
                'data': {'title': 'demo', 'pic': 'https://i0.hdslb.com/a.jpg', 'duration': 10, 'owner': {'name': 'up'}, 'pages': [{'cid': 101, 'duration': 10}]},
            })
        return SimpleNamespace(status_code=200, json=lambda: {
            'code': 0,
            'data': {'timelength': 10000, 'accept_quality': [80], 'accept_description': ['1080P'], 'dash': {'video': [{'id': 80, 'codecid': 7, 'width': 1920, 'height': 1080, 'codecs': 'avc1'}]}},
        })

    monkeypatch.setattr(BilibiliDirectExtractor.session, 'get', fake_get)
    meta = BilibiliDirectExtractor._extract_sync(VIDEO)
    assert meta.title == 'demo'
    assert any('FRESH_B3' in ck for _, ck in calls)


def test_bilibili_playinfo_and_view_fallback_to_wbi_on_352_risk_control(monkeypatch):
    from types import SimpleNamespace

    monkeypatch.setattr(BilibiliDirectExtractor, '_get_cookie_header', lambda: 'buvid3=B3')
    wbi_urls = []

    def fake_get(url, **kwargs):
        wbi_urls.append(url)
        if '/x/web-interface/nav' in url:
            return SimpleNamespace(status_code=200, json=lambda: {
                'code': 0,
                'data': {'wbi_img': {'img_url': 'https://i0.hdslb.com/0123456789abcdef0123456789abcdef.png', 'sub_url': 'https://i0.hdslb.com/fedcba9876543210fedcba9876543210.png'}},
            })
        if '/x/web-interface/wbi/view?' in url:
            return SimpleNamespace(status_code=200, json=lambda: {'code': 0, 'data': {'cid': 42}})
        if '/x/web-interface/view?' in url:
            return SimpleNamespace(status_code=200, json=lambda: {'code': -352, 'message': 'risk'})
        if '/x/player/wbi/playurl?' in url:
            return SimpleNamespace(status_code=200, json=lambda: {'code': 0, 'data': {'dash': {'video': []}}})
        return SimpleNamespace(status_code=200, json=lambda: {'code': -352, 'message': 'risk'})

    monkeypatch.setattr(BilibiliDirectExtractor.session, 'get', fake_get)
    view = BilibiliDirectExtractor._view_info('BV1o7k1z2EZf', {'Cookie': 'buvid3=B3'})
    play = BilibiliDirectExtractor._playinfo('https://api.bilibili.com/x/player/playurl?bvid=BV1o7k1z2EZf&cid=42&qn=120', {'Cookie': 'buvid3=B3'})
    assert view['code'] == 0
    assert play['code'] == 0
    assert any('/wbi/view?' in u and 'w_rid=' in u for u in wbi_urls)
    assert any('/wbi/playurl?' in u and 'w_rid=' in u for u in wbi_urls)


def test_bilibili_download_retries_with_backup_cdn_url_on_network_failure(monkeypatch):
    from types import SimpleNamespace
    from core.models import DownloadTask, DownloadType
    from engine.ytdlp_engine import YtDlpEngine

    monkeypatch.setattr(BilibiliDirectExtractor, '_get_cookie_header', lambda: 'buvid3=B3')
    monkeypatch.setattr(BilibiliDirectExtractor, '_view_info', lambda bvid, h: {
        'code': 0,
        'data': {'duration': 10, 'pic': 'https://i0.hdslb.com/c.jpg', 'pages': [{'cid': 55, 'duration': 10}]},
    })
    monkeypatch.setattr(BilibiliDirectExtractor, '_playinfo', lambda api, h: {
        'code': 0,
        'data': {
            'accept_quality': [80],
            'dash': {
                'video': [{'id': 80, 'codecid': 7, 'baseUrl': 'https://primary.bilivideo.com/v.m4s', 'backupUrl': ['https://backup-cdn.bilivideo.com/v.m4s'], 'frame_rate': '30/1', 'bandwidth': 1000}],
                'audio': [{'id': 30280, 'baseUrl': 'https://primary.bilivideo.com/a.m4s', 'backupUrl': ['https://backup-cdn.bilivideo.com/a.m4s'], 'bandwidth': 128}],
            },
        },
    })

    seen_urls = []

    async def fake_download(task, on_progress, cancel_ev):
        key = YtDlpEngine._key(task.url, '哔哩哔哩')
        info = YtDlpEngine._cache[key][1]
        v_url = next(f['url'] for f in info['formats'] if f['vcodec'] != 'none')
        seen_urls.append(v_url)
        if 'primary.bilivideo.com' in v_url:
            raise RuntimeError('[NETWORK_ERROR] timed out connecting primary CDN')
        return 'C:\\tmp\\ok.mp4'

    monkeypatch.setattr(YtDlpEngine, 'has_ready', lambda task: False)
    monkeypatch.setattr(YtDlpEngine, 'download', fake_download)
    task = DownloadTask(id='bili-backup-1', url=VIDEO, title='demo', downloadType=DownloadType.VIDEO_WITH_AUDIO)
    res = asyncio.run(BilibiliDirectExtractor.download(task, lambda *a: None, asyncio.Event()))
    assert res == 'C:\\tmp\\ok.mp4'
    assert seen_urls == ['https://primary.bilivideo.com/v.m4s', 'https://backup-cdn.bilivideo.com/v.m4s']


def test_b23_short_link_keeps_target_when_landing_html_returns_412_and_avoids_false_image_id(monkeypatch):
    from types import SimpleNamespace
    from engine import platforms
    from engine.media_resolver import content_id
    from engine.url_sniffer import UrlSniffer
    from core.batch_manager import links

    assert UrlSniffer.extract_url('「https://b23.tv/9eo1geA」') == 'https://b23.tv/9eo1geA'
    assert links('『https://b23.tv/9eo1geA』、') == ['https://b23.tv/9eo1geA']
    assert content_id('https://b23.tv/9eo1geA', '哔哩哔哩') == ''
    assert content_id('https://www.bilibili.com/festival/2026bnj?bvid=BV1o7k1z2EZf', '哔哩哔哩') == ''
    assert content_id('https://t.bilibili.com/123456', '哔哩哔哩') == '123456'
    assert content_id('https://www.bilibili.com/ja-JP/opus/123456', '哔哩哔哩') == '123456'

    class FakeSession:
        def get(self, url, **kwargs):
            if 'b23.tv' in url:
                return SimpleNamespace(status_code=302, url=url, headers={'Location': 'https://www.bilibili.com/zh-Hans/video/BV1o7k1z2EZf'}, close=lambda: None)
            return SimpleNamespace(status_code=412, url=url, headers={}, close=lambda: None)

    monkeypatch.setattr(platforms, 'http', lambda site: FakeSession())
    resolved = asyncio.run(UrlSniffer.sanitize_and_resolve_url('https://b23.tv/9eo1geA'))
    assert resolved == 'https://www.bilibili.com/zh-Hans/video/BV1o7k1z2EZf'


def test_bilibili_festival_bvid_query_routes_to_video(monkeypatch):
    calls = []

    async def video(req):
        calls.append('video')
        return {'url': req.url}

    async def image(req):
        calls.append('images')
        raise HTTPException(400, '[NO_MEDIA] 需要B站单条动态或opus图文链接')

    monkeypatch.setattr(omni_server, 'analyze_url', video)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    res = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='https://www.bilibili.com/festival/2026bnj?bvid=BV1o7k1z2EZf')))
    assert res['kind'] == 'video'
    assert calls == ['video']

# ---------------- B 站官方短链域名（b23.tv / bili2233.cn / b22.top 等） ----------------

@pytest.mark.parametrize('host', sorted(BILIBILI_SHORT_HOSTS))
def test_every_official_bilibili_short_host_is_recognized(host):
    from engine.media_resolver import DOMAINS
    from engine.platforms import platform

    assert platform(f'https://{host}/daBzs5g') == '哔哩哔哩'
    assert platform(f'https://www.{host}/daBzs5g') == '哔哩哔哩'
    assert is_bilibili_short_host(host) and is_bilibili_short_host(f'WWW.{host}')
    assert host in DOMAINS['哔哩哔哩']
    # 只是域名里带 b23 的第三方站点不能被当作 B 站
    assert not is_bilibili_short_host('evilb23.tv')
    assert platform('https://evilb23.tv/daBzs5g') == '网络视频'


def test_bili2233_share_text_routes_to_the_bilibili_video_parser(monkeypatch):
    resolutions, calls = [], []

    async def resolve(url, proxy=''):
        resolutions.append(url)
        return VIDEO

    async def video(req):
        calls.append(req.url)
        return {'url': req.url}

    async def image(req):
        raise HTTPException(400, '[NO_MEDIA] 短链应交给视频解析')

    monkeypatch.setattr(omni_server.UrlSniffer, 'sanitize_and_resolve_url', resolve)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    res = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='【六七电影的排名刚刚已确定-哔哩哔哩】 https://bili2233.cn/daBzs5g')))
    assert res['kind'] == 'video'
    assert resolutions == ['https://bili2233.cn/daBzs5g']
    assert calls == [VIDEO]


def test_bili2233_short_link_keeps_target_when_landing_html_returns_412(monkeypatch):
    from types import SimpleNamespace
    from engine import platforms
    from engine.url_sniffer import UrlSniffer

    class FakeSession:
        def get(self, url, **kwargs):
            if 'bili2233.cn' in url:
                return SimpleNamespace(status_code=302, url=url, headers={'Location': 'https://www.bilibili.com/zh-Hans/video/BV1o7k1z2EZf'}, close=lambda: None)
            return SimpleNamespace(status_code=412, url=url, headers={}, close=lambda: None)

    monkeypatch.setattr(platforms, 'http', lambda site: FakeSession())
    resolved = asyncio.run(UrlSniffer.sanitize_and_resolve_url('https://bili2233.cn/daBzs5g'))
    assert resolved == 'https://www.bilibili.com/zh-Hans/video/BV1o7k1z2EZf'


def test_rule_pre_parse_waits_for_bilibili_short_link_redirect():
    from core.rules.matcher import match_rule_pre_parse
    from core.rules.schema import DownloadRule, RuleMatchConfig, RuleTrigger

    rule = DownloadRule(name='bili fixture', match=RuleMatchConfig(platforms=['哔哩哔哩'], urlPatterns=['/video/']))
    ok, reason = match_rule_pre_parse(rule, RuleTrigger.MANUAL, 'https://bili2233.cn/daBzs5g', '哔哩哔哩')
    assert ok, reason
    rejected, why = match_rule_pre_parse(rule, RuleTrigger.MANUAL, 'https://example.invalid/daBzs5g', '哔哩哔哩')
    assert not rejected and 'URL 模式' in why
