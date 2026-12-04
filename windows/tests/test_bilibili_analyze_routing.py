"""Bilibili video errors must not be replaced by an unrelated image error."""
import asyncio

from fastapi import HTTPException
from fastapi.testclient import TestClient
import pytest

import omni_server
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
