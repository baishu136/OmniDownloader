"""Tests for Reddit image/gallery extraction and link identity."""
import json
from types import SimpleNamespace

import pytest
import requests

from engine import reddit_images as reddit


class MediaError(RuntimeError):
    def __init__(self, code, message):
        self.code = code
        super().__init__(f'[{code}] {message}')


def resource(url, post_id, platform, width=0, height=0, original=False, identifier=None):
    return {
        'id': f'{post_id}:{identifier}',
        'url': url,
        'width': int(width or 0),
        'height': int(height or 0),
        'original': bool(original),
        'watermark': 'SERVER_ORIGINAL' if original else 'UNCONFIRMED',
        'headers': {'Referer': 'https://www.reddit.com/'},
    }


POST_ID = '1abc2de'


@pytest.mark.parametrize('url,expected', [
    (f'https://www.reddit.com/r/pics/comments/{POST_ID}/title_slug/', POST_ID),
    (f'https://old.reddit.com/r/wallpapers/comments/{POST_ID}/', POST_ID),
    (f'https://www.reddit.com/comments/{POST_ID}', POST_ID),
    (f'https://www.reddit.com/user/alice/comments/{POST_ID}/note/', POST_ID),
    (f'https://www.reddit.com/gallery/{POST_ID}', POST_ID),
    (f'https://redd.it/{POST_ID}', POST_ID),
])
def test_reddit_link_identity(url, expected):
    assert reddit.parse_post_id(url) == expected


@pytest.mark.parametrize('url', [
    'https://www.reddit.com/r/pics/',
    'https://www.reddit.com/user/alice/',
    'https://www.reddit.com/r/pics/s/shareToken99',
    f'https://v.redd.it/{POST_ID}',
    f'https://i.redd.it/{POST_ID}.jpg',
    f'https://reddit.com.evil.invalid/comments/{POST_ID}',
    f'https://user:pass@www.reddit.com/comments/{POST_ID}',
    f'https://www.reddit.com:8443/comments/{POST_ID}',
])
def test_reddit_rejects_listings_video_hosts_and_foreign_urls(url):
    assert reddit.parse_post_id(url) == ''


def test_reddit_share_url_detection():
    assert reddit.is_share_url(f'https://redd.it/{POST_ID}')
    assert reddit.is_share_url('https://www.reddit.com/r/pics/s/shareToken99')
    assert not reddit.is_share_url(f'https://www.reddit.com/r/pics/comments/{POST_ID}/')
    assert not reddit.is_share_url('https://i.redd.it/photo.jpg')
    assert not reddit.is_share_url('https://v.redd.it/video123')


def test_gallery_preserves_order_exact_urls_and_dimensions():
    payload = [{
        'data': {
            'children': [{
                'data': {
                    'id': POST_ID,
                    'title': 'Multi &amp; Gallery',
                    'author': 'photographer',
                    'permalink': f'/r/pics/comments/{POST_ID}/multi_gallery/',
                    'is_gallery': True,
                    'gallery_data': {'items': [{'media_id': 'm2'}, {'media_id': 'm1'}]},
                    'media_metadata': {
                        'm1': {'status': 'valid', 'e': 'Image', 's': {'x': 1200, 'y': 1600, 'u': 'https://preview.redd.it/one.jpg?width=1200&amp;s=KEEP1'}},
                        'm2': {'status': 'valid', 'e': 'Image', 's': {'x': 2400, 'y': 1350, 'u': 'https://preview.redd.it/two.png?width=2400&amp;s=KEEP2'}},
                    },
                }
            }]
        }
    }]
    canonical, identifier, title, author, images = reddit.images_from_post_listing(
        payload, POST_ID, resource=resource, MediaError=MediaError
    )
    assert canonical == f'https://www.reddit.com/r/pics/comments/{POST_ID}/multi_gallery/'
    assert identifier == POST_ID
    assert title == 'Multi & Gallery'
    assert author == 'photographer'
    assert [(img['id'], img['width'], img['height']) for img in images] == [
        (f'{POST_ID}:m2', 2400, 1350),
        (f'{POST_ID}:m1', 1200, 1600),
    ]
    assert images[0]['url'] == 'https://preview.redd.it/two.png?width=2400&s=KEEP2'
    assert images[0]['headers']['Referer'] == 'https://www.reddit.com/'


def test_single_image_and_crosspost_extraction():
    payload = [{
        'data': {
            'children': [{
                'data': {
                    'id': POST_ID,
                    'title': 'Single Image',
                    'author': 'poster',
                    'post_hint': 'image',
                    'url_overridden_by_dest': 'https://i.redd.it/direct123.jpg',
                    'preview': {'images': [{'source': {'url': 'https://preview.redd.it/p.jpg?s=1', 'width': 1920, 'height': 1080}}]},
                }
            }]
        }
    }]
    _, _, _, _, images = reddit.images_from_post_listing(payload, POST_ID, resource=resource, MediaError=MediaError)
    assert len(images) == 1
    assert images[0]['url'] == 'https://i.redd.it/direct123.jpg'
    assert (images[0]['width'], images[0]['height']) == (1920, 1080)


def test_rejects_mismatched_id_video_and_incomplete_gallery():
    wrong = [{'data': {'children': [{'data': {'id': 'other99', 'post_hint': 'image', 'url': 'https://i.redd.it/a.jpg'}}]}}]
    with pytest.raises(MediaError, match='MEDIA_ID_MISMATCH'):
        reddit.images_from_post_listing(wrong, POST_ID, resource=resource, MediaError=MediaError)

    video = [{'data': {'children': [{'data': {'id': POST_ID, 'is_video': True, 'media': {'reddit_video': {'fallback_url': 'https://v.redd.it/x'}}}}]}}]
    with pytest.raises(MediaError, match='NO_MEDIA'):
        reddit.images_from_post_listing(video, POST_ID, resource=resource, MediaError=MediaError)

    incomplete = [{'data': {'children': [{'data': {
        'id': POST_ID,
        'is_gallery': True,
        'gallery_data': {'items': [{'media_id': 'ok'}, {'media_id': 'broken'}]},
        'media_metadata': {
            'ok': {'status': 'valid', 'e': 'Image', 's': {'x': 800, 'y': 600, 'u': 'https://preview.redd.it/ok.jpg'}},
            'broken': {'status': 'failed', 'e': 'Image'},
        },
    }}]}}]
    with pytest.raises(MediaError, match='MEDIA_UNCONFIRMED'):
        reddit.images_from_post_listing(incomplete, POST_ID, resource=resource, MediaError=MediaError)


def test_resolve_reddit_share_and_http_errors():
    calls = []

    def page(client, url):
        calls.append(url)
        if '/s/' in url:
            return SimpleNamespace(url=f'https://www.reddit.com/r/pics/comments/{POST_ID}/resolved/', text='')
        return SimpleNamespace(
            url=url,
            text=json.dumps([{'data': {'children': [{'data': {
                'id': POST_ID, 'title': 'From Share', 'author': 'u1', 'post_hint': 'image',
                'url_overridden_by_dest': 'https://i.redd.it/shared.png',
            }}]}}]),
        )

    client = SimpleNamespace(headers={})
    canonical, cid, title, _, images = reddit.resolve_reddit_images(
        client, 'https://www.reddit.com/r/pics/s/shareToken', page=page, resource=resource, MediaError=MediaError
    )
    assert cid == POST_ID and title == 'From Share' and len(images) == 1
    assert calls[1] == f'https://www.reddit.com/comments/{POST_ID}.json?raw_json=1'

    def failing_page(status, content_type='application/json'):
        def _inner(_client, _url):
            resp = SimpleNamespace(status_code=status, headers={'Content-Type': content_type})
            raise requests.HTTPError(response=resp)
        return _inner

    with pytest.raises(MediaError, match='AUTH_REQUIRED'):
        reddit.resolve_reddit_images(SimpleNamespace(headers={}), f'https://www.reddit.com/comments/{POST_ID}',
                                     page=failing_page(403), resource=resource, MediaError=MediaError)
    with pytest.raises(MediaError, match='匿名 JSON 请求'):
        reddit.resolve_reddit_images(SimpleNamespace(headers={}), f'https://www.reddit.com/comments/{POST_ID}',
                                     page=failing_page(403, 'text/html'), resource=resource, MediaError=MediaError)
    with pytest.raises(MediaError, match='RATE_LIMITED'):
        reddit.resolve_reddit_images(SimpleNamespace(headers={}), f'https://www.reddit.com/comments/{POST_ID}',
                                     page=failing_page(429), resource=resource, MediaError=MediaError)
