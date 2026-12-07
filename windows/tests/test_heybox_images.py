"""Tests for Xiaoheihe (Heybox) photo post extraction and fallback boundaries."""
import json
from types import SimpleNamespace

import pytest

from engine import heybox_images as heybox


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
        'headers': {'Referer': 'https://www.xiaoheihe.cn/'},
    }


LINK_ID = '987654321'


@pytest.mark.parametrize('url,expected', [
    (f'https://www.xiaoheihe.cn/app/bbs/link/{LINK_ID}', LINK_ID),
    (f'https://api.xiaoheihe.cn/maxnews/app/share/detail?link_id={LINK_ID}', LINK_ID),
    (f'https://www.heybox.cn/bbs/link/{LINK_ID}/', LINK_ID),
])
def test_heybox_link_id_extraction(url, expected):
    assert heybox.parse_post_id(url) == expected


@pytest.mark.parametrize('url', [
    'https://www.xiaoheihe.cn/',
    f'https://xiaoheihe.cn.evil.invalid/app/bbs/link/{LINK_ID}',
    f'https://user:pass@www.xiaoheihe.cn/app/bbs/link/{LINK_ID}',
])
def test_heybox_rejects_foreign_and_non_post_urls(url):
    assert heybox.parse_post_id(url) == ''


def test_heybox_ssr_state_extracts_ordered_images_and_skips_ui_icons():
    state = {
        'post': {
            'link_id': LINK_ID,
            'title': '艾尔登法环截图合集',
            'user': {'username': '褪色者'},
            'text_list': [
                {'type': 'text', 'text': '第一段'},
                {'type': 'img', 'url': 'https://imgheybox.max-c.com/oa/pic1.jpg', 'width': 1920, 'height': 1080},
                {'type': 'img', 'url': 'https://imgheybox.max-c.com/static/avatar.png'},
            ],
            'imgs': ['https://imgheybox.max-c.com/oa/pic2.png'],
        }
    }
    html_text = f'<html><script>window.__INITIAL_STATE__ = {json.dumps(state)};</script></html>'
    canonical, pid, title, author, images = heybox.images_from_heybox_response(
        html_text, f'https://www.xiaoheihe.cn/app/bbs/link/{LINK_ID}', LINK_ID, resource=resource, MediaError=MediaError
    )
    assert canonical == f'https://www.xiaoheihe.cn/app/bbs/link/{LINK_ID}'
    assert pid == LINK_ID and title == '艾尔登法环截图合集' and author == '褪色者'
    assert [img['url'] for img in images] == [
        'https://imgheybox.max-c.com/oa/pic2.png',
        'https://imgheybox.max-c.com/oa/pic1.jpg',
    ]


def test_heybox_video_and_spa_empty_preserve_expected_error_codes():
    video_html = '<html><body><video src="https://video.max-c.com/a.mp4"></video></body></html>'
    with pytest.raises(MediaError, match='NO_MEDIA'):
        heybox.images_from_heybox_response(
            video_html, f'https://www.xiaoheihe.cn/app/bbs/link/{LINK_ID}', LINK_ID, resource=resource, MediaError=MediaError
        )

    spa_html = '<html><head><title>小黑盒</title></head><body><img src="https://static.max-c.com/assets/logo.png"><div id="app"></div></body></html>'
    with pytest.raises(MediaError, match='BROWSER_ASSIST_REQUIRED'):
        heybox.images_from_heybox_response(
            spa_html, f'https://www.xiaoheihe.cn/app/bbs/link/{LINK_ID}', LINK_ID, resource=resource, MediaError=MediaError
        )

    with pytest.raises(MediaError, match='AUTH_REQUIRED'):
        heybox.images_from_heybox_response(
            '', 'https://www.xiaoheihe.cn/login', LINK_ID, resource=resource, MediaError=MediaError
        )
