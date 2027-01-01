"""New photo platforms use the existing analysis, session and export pipeline."""
import asyncio
from types import SimpleNamespace

import pytest
from fastapi import HTTPException

import omni_server
from engine import media_resolver as media
from engine.url_sniffer import UrlSniffer


@pytest.mark.parametrize('url', [
    'https://weibo.com/1234567890/N4xlMvjhI',
    'https://m.weibo.cn/detail/4910815147462302',
    'https://www.tiktok.com/@creator/photo/7412345678901234567',
])
def test_photo_post_analysis_does_not_require_video(monkeypatch, url):
    calls = []

    async def image(req):
        calls.append(('images', req.url))
        return {'url': req.url, 'resources': [{'id': 'photo'}]}

    async def video(req):
        pytest.fail('A photo post must not be sent to the video parser first')

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))
    assert result['kind'] == 'images'
    assert calls == [('images', url)]


@pytest.mark.parametrize('short,target', [
    ('https://t.cn/fixture', 'https://m.weibo.cn/detail/4910815147462302'),
    ('https://vm.tiktok.com/fixture/', 'https://www.tiktok.com/@creator/photo/7412345678901234567'),
    ('https://vt.tiktok.com/fixture/', 'https://www.tiktok.com/@creator/photo/7412345678901234567'),
    ('https://www.tiktok.com/t/fixture/', 'https://www.tiktok.com/@creator/photo/7412345678901234567'),
])
def test_share_links_choose_photo_parser_after_resolution(monkeypatch, short, target):
    calls = []

    async def resolve(url, proxy=''):
        assert url == short
        return target

    async def image(req):
        calls.append(req.url)
        return {'url': req.url}

    monkeypatch.setattr(UrlSniffer, 'sanitize_and_resolve_url', resolve)
    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='分享 ' + short + ' 图片')))
    assert result['kind'] == 'images' and calls == [target]


@pytest.mark.parametrize('reason', ['AUTH_REQUIRED', 'CHALLENGE_REQUIRED', 'ACCESS_DENIED'])
def test_photo_authentication_failures_are_not_hidden_by_video_fallback(monkeypatch, reason):
    async def image(req):
        raise HTTPException(400, f'[{reason}] photo fixture')

    async def video(req):
        pytest.fail('Authentication/permission errors must be preserved')

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    with pytest.raises(HTTPException, match=reason):
        asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='https://weibo.com/123/N4xlMvjhI')))


def test_explicit_tiktok_photo_never_becomes_a_slideshow_video(monkeypatch):
    async def image(req):
        raise HTTPException(400, '[NO_MEDIA] no attached photo')

    async def video(req):
        pytest.fail('Explicit /photo/ links cannot silently export a video')

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    with pytest.raises(HTTPException, match='no attached photo'):
        asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(
            url='https://www.tiktok.com/@creator/photo/7412345678901234567')))


def test_weibo_video_only_post_retains_video_download(monkeypatch):
    calls = []

    async def image(req):
        calls.append('images')
        raise HTTPException(400, '[NO_MEDIA] video-only status')

    async def video(req):
        calls.append('video')
        return {'url': req.url}

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url='https://weibo.com/123/N4xlMvjhI')))
    assert result['kind'] == 'video' and calls == ['images', 'video']


@pytest.mark.parametrize('url', [
    'https://weibo.com/tv/show/1034:12345678',
    'https://video.weibo.com/show?fid=1034:12345678',
])
def test_weibo_explicit_video_links_remain_video_first(monkeypatch, url):
    async def video(req):
        return {'url': req.url}

    async def image(req):
        pytest.fail('Video pages do not enter the photo parser')

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    assert asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))['kind'] == 'video'


@pytest.mark.parametrize('short,target', [
    ('https://t.cn/fixture', 'https://weibo.com/123/N4xlMvjhI'),
    ('https://vm.tiktok.com/fixture', 'https://www.tiktok.com/@creator/photo/7412345678901234567'),
    ('https://www.tiktok.com/t/fixture/', 'https://www.tiktok.com/@creator/photo/7412345678901234567'),
    ('https://t.cn/legacy', 'https://weibo.cn/comment/FBqgOmDxO'),
])
def test_short_link_does_not_fetch_anonymous_target_html(monkeypatch, short, target):
    import engine.platforms
    calls = []

    class Response:
        status_code = 302
        headers = {'Location': target}
        def close(self):
            calls.append('closed')

    class Client:
        def get(self, url, **kwargs):
            assert url == short
            assert kwargs['allow_redirects'] is False and kwargs['stream'] is True
            calls.append(url)
            return Response()

    monkeypatch.setattr(engine.platforms, 'http', lambda _: Client())
    resolved = asyncio.run(UrlSniffer.sanitize_and_resolve_url(short))
    assert resolved == engine.platforms.normalize(target)
    assert calls == [short, 'closed']


def test_tiktok_video_permalink_keeps_id_without_share_tracking_or_head(monkeypatch):
    from urllib.parse import parse_qs, urlsplit
    import engine.tiktok_extractor as tiktok
    adapter = tiktok.TikTokDirectExtractor
    assert not adapter.is_supported('https://example.org/?url=tiktok.com')
    target = 'https://www.tiktok.com/@creator/video/7412345678901234567'
    monkeypatch.setattr(tiktok.requests, 'head', lambda *a, **kw: pytest.fail('unexpected HEAD'))

    def fake_get(url, **kwargs):
        assert parse_qs(urlsplit(url).query)['url'] == [target]
        return SimpleNamespace(json=lambda: {'code': 0, 'data': {'play': 'https://cdn.example/video.mp4'}})

    monkeypatch.setattr(tiktok.requests, 'get', fake_get)
    assert adapter._extract_sync(target + '?sender_device=pc&web_id=123').site_name == 'TikTok'


def test_tiktok_video_adapter_recognizes_photo_payload_before_music_url(monkeypatch):
    from engine.tiktok_extractor import TikTokDirectExtractor
    import engine.tiktok_extractor as tiktok
    url = 'https://www.tiktok.com/@creator/video/7412345678901234567'
    monkeypatch.setattr(tiktok.requests, 'head', lambda *a, **kw: SimpleNamespace(url=url))
    monkeypatch.setattr(tiktok.requests, 'get', lambda *a, **kw: SimpleNamespace(json=lambda: {
        'code': 0, 'data': {'images': ['https://image.example.invalid/photo.jpg'],
                             'play': 'https://audio.example.invalid/music.mp3'}}))
    with pytest.raises(RuntimeError, match=r'\[NO_MEDIA\]'):
        TikTokDirectExtractor._extract_sync(url)


def test_weibo_resolver_reuses_scoped_cookie_proxy_and_guest_extractor(monkeypatch):
    import yt_dlp
    options = []
    calls = []

    class Extractor:
        def _weibo_download_json(self, url, identifier, query):
            calls.append((url, identifier, query))
            return {'idstr': identifier, 'text_raw': 'fixture', 'pic_ids': ['photo'],
                    'pic_infos': {'photo': {'original': {'url': 'https://wx1.sinaimg.cn/large/photo.jpg?sign=EXACT'}}}}

    class Engine:
        def __init__(self, opts): options.append(opts)
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def get_info_extractor(self, name):
            assert name == 'Weibo'
            return Extractor()

    client = SimpleNamespace(close=lambda: calls.append('session-closed'))
    monkeypatch.setattr(yt_dlp, 'YoutubeDL', Engine)
    monkeypatch.setattr(media, 'session', lambda *args: client)
    post = media.resolve_images('https://weibo.com/123/N4xlMvjhI', '微博', 'scoped-cookie.txt', 'socks5h://127.0.0.1:1080')
    assert options[0]['cookiefile'] == 'scoped-cookie.txt'
    assert options[0]['proxy'] == 'socks5h://127.0.0.1:1080'
    assert calls == [('https://weibo.com/ajax/statuses/show', '4910815147462302', {'id': '4910815147462302'}), 'session-closed']
    assert post['resources'][0]['url'].endswith('?sign=EXACT')
    assert post['resources'][0]['headers']['Referer'] == 'https://weibo.com/'


def test_tiktok_thumbnail_uses_its_own_referer():
    from engine.thumbnail import resolve_thumb_platform_and_headers
    platform, headers = resolve_thumb_platform_and_headers('https://p16-sign.tiktokcdn.com/photo.jpg')
    assert platform == 'TikTok' and headers['Referer'] == 'https://www.tiktok.com/'
    assert resolve_thumb_platform_and_headers('https://p16.byteimg.com/photo.jpg', 'TikTok')[1]['Referer'] == headers['Referer']


@pytest.mark.parametrize('status,category', [(401, 'AUTH_REQUIRED'), (403, 'AUTH_REQUIRED'), (429, 'RATE_LIMITED')])
def test_weibo_transport_errors_preserve_authentication_and_rate_limits(monkeypatch, status, category):
    import yt_dlp

    class Extractor:
        def _weibo_download_json(self, *args, **kwargs):
            raise RuntimeError(f'HTTP Error {status}: fixture')

    class Engine:
        def __init__(self, opts): pass
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def get_info_extractor(self, name): return Extractor()

    monkeypatch.setattr(yt_dlp, 'YoutubeDL', Engine)
    with pytest.raises(media.MediaError, match=category):
        media.resolve_weibo_images(object(), 'https://weibo.com/123/N4xlMvjhI')


@pytest.mark.parametrize('url', [
    'https://www.reddit.com/gallery/1abc2de',
    'https://www.reddit.com/r/pics/comments/1abc2de/sample/',
    'https://www.youtube.com/post/UgkxTestCommunityPost12345',
    'https://www.youtube.com/@creator/community?lb=UgkxTestCommunityPost12345',
    'https://www.xiaoheihe.cn/app/bbs/link/987654321',
])
def test_reddit_youtube_and_heybox_photo_urls_route_to_image_parser_first(monkeypatch, url):
    calls = []

    async def image(req):
        calls.append(req.url)
        return {'url': req.url, 'resources': [{'id': 'p0'}]}

    async def video(req):
        pytest.fail('Photo URL should try image parser before video fallback')

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    res = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))
    assert res['kind'] == 'images' and calls == [url]


@pytest.mark.parametrize('url', [
    'https://www.youtube.com/watch?v=dQw4w9WgXcQ',
    'https://youtu.be/dQw4w9WgXcQ',
    'https://www.youtube.com/shorts/abcdefghijk',
    'https://v.redd.it/video999',
])
def test_regular_youtube_and_vreddit_stay_video_only(monkeypatch, url):
    async def image(req):
        pytest.fail('Regular YouTube and v.redd.it links must not invoke image parser')

    async def video(req):
        return {'url': req.url}

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    assert asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))['kind'] == 'video'


def test_reddit_and_heybox_video_posts_fall_back_to_video_when_image_returns_no_media(monkeypatch):
    for url in ('https://www.reddit.com/r/videos/comments/1abc2de/vid/', 'https://www.xiaoheihe.cn/app/bbs/link/987654321'):
        calls = []

        async def image(req):
            calls.append('images')
            raise HTTPException(400, '[NO_MEDIA] video post')

        async def video(req):
            calls.append('video')
            return {'url': req.url}

        monkeypatch.setattr(omni_server, 'analyze_image_post', image)
        monkeypatch.setattr(omni_server, 'analyze_url', video)
        res = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))
        assert res['kind'] == 'video' and calls == ['images', 'video']


def test_tiktok_video_url_with_photo_payload_propagates_no_media_to_image_parser(monkeypatch):
    from engine.tiktok_extractor import TikTokDirectExtractor
    import engine.tiktok_extractor as tiktok
    url = 'https://www.tiktok.com/@creator/video/7412345678901234567'
    monkeypatch.setattr(tiktok.requests, 'head', lambda *a, **kw: SimpleNamespace(url=url))
    monkeypatch.setattr(tiktok.requests, 'get', lambda *a, **kw: SimpleNamespace(json=lambda: {
        'code': 0, 'data': {'images': ['https://p16.tiktokcdn.test/photo.jpg'], 'play': 'https://audio.test/bgm.mp3'}}))

    async def image(req):
        return {'url': req.url, 'platform': 'TikTok', 'resources': [{'id': 'p0'}]}

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    result = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(url=url)))
    assert result['kind'] == 'images' and result['data']['platform'] == 'TikTok'


def test_images_analyze_endpoint_resolves_short_links_and_supports_non_cookie_platforms(monkeypatch):
    from engine.images import ImageEngine

    async def fake_resolve(url, proxy=''):
        assert url == 'https://t.cn/short123'
        return 'https://m.weibo.cn/detail/4910815147462302'

    called = []

    async def fake_extract(url, plat):
        called.append((url, plat))
        return {'platform': plat, 'url': url, 'contentId': '4910815147462302', 'title': 'ok',
                'resources': [{'id': 'p0', 'url': 'https://wx1.sinaimg.cn/large/a.jpg', 'headers': {'Referer': 'https://weibo.com/'}}]}

    monkeypatch.setattr(UrlSniffer, 'sanitize_and_resolve_url', fake_resolve)
    monkeypatch.setattr(ImageEngine, 'extract', staticmethod(fake_extract))
    resp = asyncio.run(omni_server.analyze_image_post(omni_server.AnalyzeRequest(url='https://t.cn/short123')))
    assert called == [('https://m.weibo.cn/detail/4910815147462302', '微博')]
    assert resp['resources'][0]['previewUrl'].startswith('/api/images/preview/')

    # Platforms outside session_store.DOMAINS (Reddit / Pinterest) must safely cache without ValueError
    ImageEngine.remember({'platform': 'Reddit', 'url': 'https://www.reddit.com/gallery/1abc2de', 'resources': []})
    ImageEngine.remember({'platform': 'Pinterest', 'url': 'https://www.pinterest.com/pin/123/', 'resources': []})


def test_new_platform_thumbnails_preserve_expected_referers():
    from engine.thumbnail import resolve_thumb_platform_and_headers
    assert resolve_thumb_platform_and_headers('https://preview.redd.it/x.jpg') == (
        'Reddit', {'Accept': 'image/jpeg,image/png,image/gif,image/webp,*/*;q=0.8', 'Referer': 'https://www.reddit.com/'})
    assert resolve_thumb_platform_and_headers('https://yt3.ggpht.com/p.jpg', 'YouTube') == (
        'YouTube', {'Accept': 'image/jpeg,image/png,image/gif,image/webp,*/*;q=0.8', 'Referer': 'https://www.youtube.com/'})
    assert resolve_thumb_platform_and_headers('https://imgheybox.max-c.com/p.jpg', '小黑盒') == (
        '小黑盒', {'Accept': 'image/jpeg,image/png,image/gif,image/webp,*/*;q=0.8', 'Referer': 'https://www.xiaoheihe.cn/'})


def test_reddit_json_403_falls_back_to_video_parser_without_breaking_auth_errors(monkeypatch):
    calls = []

    async def image(req):
        calls.append('images')
        raise HTTPException(400, '[AUTH_REQUIRED] Reddit 拒绝了当前匿名 JSON 请求')

    async def video(req):
        calls.append('video')
        return {'url': req.url, 'extractor': 'Reddit'}

    monkeypatch.setattr(omni_server, 'analyze_image_post', image)
    monkeypatch.setattr(omni_server, 'analyze_url', video)
    res = asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(
        url='https://www.reddit.com/r/videos/comments/1abc2de/vid/')))
    assert res['kind'] == 'video' and calls == ['images', 'video']

    async def video_auth(req):
        raise HTTPException(400, '[AUTH_REQUIRED] login needed')

    monkeypatch.setattr(omni_server, 'analyze_url', video_auth)
    with pytest.raises(HTTPException, match='AUTH_REQUIRED'):
        asyncio.run(omni_server.analyze_media(omni_server.AnalyzeRequest(
            url='https://www.reddit.com/r/videos/comments/1abc2de/vid/')))


def test_instagram_template_login_word_reports_extractor_changed(monkeypatch):
    fake_resp = SimpleNamespace(
        url='https://www.instagram.com/p/C12345/',
        text='<html><head><title>Post</title><script>var nav="login_btn";</script></head><body></body></html>',
    )
    monkeypatch.setattr(media, '_meta_html_page', lambda *a, **k: fake_resp)
    with pytest.raises(media.MediaError) as err:
        media.resolve_instagram_images(object(), 'https://www.instagram.com/p/C12345/')
    assert err.value.code == 'EXTRACTOR_CHANGED'

    gated_resp = SimpleNamespace(
        url='https://www.instagram.com/accounts/login/?next=/p/C12345/',
        text='<html><body>login</body></html>',
    )
    monkeypatch.setattr(media, '_meta_html_page', lambda *a, **k: gated_resp)
    with pytest.raises(media.MediaError) as err2:
        media.resolve_instagram_images(object(), 'https://www.instagram.com/p/C12345/')
    assert err2.value.code == 'AUTH_REQUIRED'
