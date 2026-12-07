"""Tests for YouTube Community photo post extraction and target identity."""
import json
from types import SimpleNamespace

import pytest
import requests

from engine import youtube_images as yt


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
        'headers': {'Referer': 'https://www.youtube.com/'},
    }


POST_ID = 'UgkxTestCommunityPost12345'


@pytest.mark.parametrize('url,expected', [
    (f'https://www.youtube.com/post/{POST_ID}', POST_ID),
    (f'https://m.youtube.com/post/{POST_ID}/', POST_ID),
    (f'https://www.youtube.com/@creator/community?lb={POST_ID}', POST_ID),
    (f'https://www.youtube.com/channel/UC123456/community?lb={POST_ID}', POST_ID),
])
def test_youtube_post_id_matching(url, expected):
    assert yt.parse_post_id(url) == expected


@pytest.mark.parametrize('url', [
    'https://www.youtube.com/watch?v=dQw4w9WgXcQ',
    'https://youtu.be/dQw4w9WgXcQ',
    'https://www.youtube.com/shorts/abcdefghijk',
    'https://www.youtube.com/@creator/community',
    f'https://youtube.com.evil.invalid/post/{POST_ID}',
    f'https://user:pass@www.youtube.com/post/{POST_ID}',
])
def test_youtube_rejects_videos_feeds_and_foreign_domains(url):
    assert yt.parse_post_id(url) == ''


def test_youtube_multi_image_community_post_picks_largest_renditions_in_order():
    initial = {
        'contents': {
            'twoColumnBrowseResultsRenderer': {
                'tabs': [{
                    'tabRenderer': {
                        'content': {
                            'sectionListRenderer': {
                                'contents': [{
                                    'itemSectionRenderer': {
                                        'contents': [{
                                            'backstagePostThreadRenderer': {
                                                'post': {
                                                    'backstagePostRenderer': {
                                                        'postId': 'OTHER_FEED_POST_999',
                                                        'backstageAttachment': {
                                                            'backstageImageRenderer': {'image': {'thumbnails': [{'url': 'https://yt3.ggpht.com/wrong.jpg', 'width': 9999, 'height': 9999}]}}
                                                        }
                                                    }
                                                }
                                            }
                                        }, {
                                            'backstagePostThreadRenderer': {
                                                'post': {
                                                    'backstagePostRenderer': {
                                                        'postId': POST_ID,
                                                        'authorText': {'runs': [{'text': 'Creator Name'}]},
                                                        'contentText': {'runs': [{'text': 'Hello '}, {'text': 'Community!'}]},
                                                        'backstageAttachment': {
                                                            'postMultiImageRenderer': {
                                                                'images': [
                                                                    {'backstageImageRenderer': {'image': {'thumbnails': [
                                                                        {'url': 'https://yt3.ggpht.com/p1_small', 'width': 320, 'height': 320},
                                                                        {'url': 'https://yt3.ggpht.com/p1_full', 'width': 1600, 'height': 1200},
                                                                    ]}}},
                                                                    {'backstageImageRenderer': {'image': {'thumbnails': [
                                                                        {'url': '//yt3.ggpht.com/p2_full', 'width': 1080, 'height': 1350},
                                                                    ]}}},
                                                                ]
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }]
                                    }
                                }]
                            }
                        }
                    }
                }]
            }
        }
    }
    html_page = f'<html><script>var ytInitialData = {json.dumps(initial)};</script></html>'

    def page(_client, _url):
        return SimpleNamespace(url=f'https://www.youtube.com/post/{POST_ID}', text=html_page)

    canonical, cid, title, author, images = yt.resolve_youtube_images(
        SimpleNamespace(headers={}), f'https://www.youtube.com/@creator/community?lb={POST_ID}',
        page=page, resource=resource, MediaError=MediaError
    )
    assert canonical == f'https://www.youtube.com/post/{POST_ID}'
    assert cid == POST_ID and title == 'Hello Community!' and author == 'Creator Name'
    assert [(img['url'], img['width'], img['height']) for img in images] == [
        ('https://yt3.ggpht.com/p1_full', 1600, 1200),
        ('https://yt3.ggpht.com/p2_full', 1080, 1350),
    ]
    assert all(img['watermark'] == 'PLATFORM_SOURCE' for img in images)


def test_youtube_rejects_video_attachment_text_only_and_login_gate():
    video_data = {'backstagePostRenderer': {'postId': POST_ID, 'backstageAttachment': {'videoRenderer': {'videoId': 'abc'}}}}
    with pytest.raises(MediaError, match='NO_MEDIA'):
        yt.images_from_initial_data(video_data, POST_ID, resource=resource, MediaError=MediaError)

    text_only = {'backstagePostRenderer': {'postId': POST_ID, 'contentText': {'simpleText': 'Just text'}}}
    with pytest.raises(MediaError, match='NO_MEDIA'):
        yt.images_from_initial_data(text_only, POST_ID, resource=resource, MediaError=MediaError)

    wrong_post = {'backstagePostRenderer': {'postId': 'DIFFERENT_ID', 'backstageAttachment': {'backstageImageRenderer': {'image': {'thumbnails': [{'url': 'https://yt3.ggpht.com/x', 'width': 100, 'height': 100}]}}}}}
    with pytest.raises(MediaError, match='CONTENT_UNAVAILABLE'):
        yt.images_from_initial_data(wrong_post, POST_ID, resource=resource, MediaError=MediaError)

    def consent_page(_client, _url):
        return SimpleNamespace(url='https://consent.youtube.com/m?continue=...', text='')

    with pytest.raises(MediaError, match='AUTH_REQUIRED'):
        yt.resolve_youtube_images(SimpleNamespace(headers={}), f'https://www.youtube.com/post/{POST_ID}',
                                  page=consent_page, resource=resource, MediaError=MediaError)
