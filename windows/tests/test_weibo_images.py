import json
from types import SimpleNamespace

import pytest
import requests

from engine import weibo_images as weibo
from engine.media_resolver import MediaError


MID = '4910815147462302'
BID = 'N4xlMvjhI'
URL = f'https://weibo.com/7827771738/{BID}'


def resource(url, post_id, platform, width=0, height=0, original=False, identifier=None):
    return {'id': f'{post_id}:{identifier}', 'url': url, 'platform': platform,
            'width': width, 'height': height, 'original': original,
            'watermark': 'SERVER_ORIGINAL' if original else 'UNCONFIRMED',
            'headers': {'Referer': 'https://weibo.com/'}}


def extract(payload, identifier=MID):
    return weibo.images_from_status(payload, identifier, resource=resource, MediaError=MediaError)


def status(**kwargs):
    return {'id': int(MID), 'mid': MID, 'mblogid': BID, 'text_raw': '正文 & 图片',
            'user': {'screen_name': '发布者', 'avatar_large': 'https://images.invalid/avatar.jpg'}, **kwargs}


def picture(pid='one', **kwargs):
    return {'pid': pid, 'large': {'url': f'https://wx1.sinaimg.cn/large/{pid}.jpg', 'width': 2000, 'height': 3000}, **kwargs}


@pytest.mark.parametrize('url,expected', [
    (URL, MID),
    (f'https://www.weibo.com/7827771738/{MID}?from=share', MID),
    (f'https://m.weibo.cn/status/{BID}', MID),
    (f'https://m.weibo.cn/detail/{MID}', MID),
    ('https://weibo.cn/comment/FBqgOmDxO', '4189191225395228'),
    (f'https://weibo.com/detail/{BID}', MID),
    (f'https://m.weibo.cn/statuses/show?id={BID}', MID),
])
def test_weibo_link_identity(url, expected):
    assert weibo.parse_post_id(url) == expected


@pytest.mark.parametrize('url', [
    'https://weibo.com/u/7827771738', 'https://weibo.com/7827771738',
    'https://weibo.com/tv/show/1034:abcdef', 'https://weibo.com.evil.invalid/1/' + BID,
    'https://evilweibo.com/1/' + BID, 'https://user:pass@weibo.com/1/' + BID,
    'file:///1/' + BID, 'https://m.weibo.cn/detail/0', 'https://weibo.com/?id=' + MID,
])
def test_weibo_rejects_profiles_aggregate_and_foreign_urls(url):
    assert weibo.parse_post_id(url) == ''


def test_desktop_picture_order_original_and_no_recommendations():
    signed = 'https://wx4.sinaimg.cn/large/two.png?sign=Keep%2FExact&expires=123'
    payload = status(pic_ids=['two', 'one'], pic_infos={
        'one': picture('one'),
        'two': picture('two', original={'url': signed, 'width': 4096, 'height': 2731}),
        'not-attached': picture('not-attached')},
        retweeted_status={'id': '999', 'pics': [picture('retweet')]},
        recommendations=[{'id': MID, 'pics': [picture('recommendation')]}])
    canonical, identifier, title, author, images = extract(payload)
    assert canonical == f'https://m.weibo.cn/detail/{MID}'
    assert identifier == MID and title == '正文 & 图片' and author == '发布者'
    assert [image['id'] for image in images] == [MID + ':two', MID + ':one']
    assert images[0]['url'] == signed
    assert images[0]['original'] and images[0]['watermark'] == 'SERVER_ORIGINAL'
    assert (images[0]['width'], images[0]['height']) == (4096, 2731)
    assert all(image['headers'] == {'Referer': 'https://weibo.com/'} for image in images)


def test_mobile_picture_metadata_and_html_title():
    payload = {'ok': 1, 'data': status(text_raw='', text='第一行<br>第二行 &amp; 照片', pics=[
        {'pid': 'one', 'url': 'https://wx1.sinaimg.cn/bmiddle/one.jpg',
         'large': {'url': 'https://wx1.sinaimg.cn/large/one.jpg', 'geo': {'width': 4000, 'height': 6000}}}])}
    images = extract(payload)[4]
    assert extract(payload)[2] == '第一行 第二行 & 照片'
    assert (images[0]['width'], images[0]['height']) == (4000, 6000)


def test_mixed_posts_use_picture_entities_only_in_author_order():
    payload = status(pic_ids=['one', 'two'], pic_infos={'one': picture('one'), 'two': picture('two')},
        mix_media_info={'items': [
            {'type': 'video', 'data': {'pid': 'cover', 'url': 'https://images.invalid/video-cover.jpg'}},
            {'type': 'pic', 'data': {'pid': 'two'}},
            {'type': 'pic', 'data': {'pid': 'one'}},
            {'type': 'pic', 'data': {'pid': 'two'}},
        ]})
    assert [image['id'] for image in extract(payload)[4]] == [MID + ':two', MID + ':one']


def test_live_photo_uses_attached_still_without_exporting_motion_or_poster():
    payload = status(mix_media_info={'items': [
        {'type': 'livephoto', 'data': {'pid': 'live', 'url': 'https://video.weibo.com/motion.mov',
            'cover': 'https://images.invalid/video-poster.jpg',
            'pic_info': {'original': {'url': 'https://wx1.sinaimg.cn/large/live.jpg', 'width': 3000, 'height': 4000}}}},
        {'type': 'video', 'data': picture('video-cover')},
    ]})
    images = extract(payload)[4]
    assert len(images) == 1 and images[0]['id'] == MID + ':live'
    assert images[0]['url'] == 'https://wx1.sinaimg.cn/large/live.jpg'


def test_live_photo_can_use_same_pid_picture_info():
    payload = status(pic_infos={'live': picture('live')}, mix_media_info={'items': [
        {'type': 'livephoto', 'data': {'pid': 'live', 'url': 'https://video.weibo.com/motion.mov'}}]})
    assert extract(payload)[4][0]['url'] == 'https://wx1.sinaimg.cn/large/live.jpg'


def test_live_photo_motion_url_alone_is_not_a_picture():
    payload = status(mix_media_info={'items': [
        {'type': 'livephoto', 'data': {'pid': 'live', 'url': 'https://video.weibo.com/motion.mov',
            'cover': 'https://images.invalid/video-poster.jpg'}}]})
    with pytest.raises(MediaError, match='MEDIA_UNCONFIRMED'):
        extract(payload)


@pytest.mark.parametrize('extra', [
    {'page_info': {'page_pic': {'url': 'https://images.invalid/video-cover.jpg'}}},
    {'retweeted_status': {'id': '999', 'pics': [picture('retweet')]}},
    {'mix_media_info': {'items': [{'type': 'video', 'data': picture('cover')}]}},
])
def test_video_covers_and_retweeted_images_are_not_body_pictures(extra):
    with pytest.raises(MediaError, match='NO_MEDIA'):
        extract(status(**extra))


@pytest.mark.parametrize('payload', [
    {'id': '999', 'pics': [picture()]},
    status(mid='999', pics=[picture()]),
    {'recommend': status(pics=[picture()])},
    {'data': {'cards': [status(pics=[picture()])]}}
])
def test_only_exact_status_identity_is_accepted(payload):
    with pytest.raises(MediaError, match='MEDIA_ID_MISMATCH'):
        extract(payload)


@pytest.mark.parametrize('payload,code', [
    ({'ok': 0, 'msg': '请先登录'}, 'AUTH_REQUIRED'),
    ({'error_code': 21327, 'error': 'expired'}, 'AUTH_REQUIRED'),
    ({'error_code': 10023, 'error': 'limit'}, 'RATE_LIMITED'),
    ({'ok': 0, 'msg': '请求过于频繁'}, 'RATE_LIMITED'),
    ({'error_code': 20112, 'error': 'status missing'}, 'CONTENT_UNAVAILABLE'),
    ({'ok': 0, 'msg': '微博已被删除'}, 'CONTENT_UNAVAILABLE'),
])
def test_platform_errors_remain_actionable(payload, code):
    with pytest.raises(MediaError, match=code):
        extract(payload)


def test_signed_preview_is_never_rewritten_or_claimed_as_original():
    source = 'https://wx1.sinaimg.cn/mw690/one.jpg?signature=Keep%2FPath&x=1'
    image = extract(status(pics=[{'pid': 'one', 'url': source, 'width': 690, 'height': 800}]))[4][0]
    assert image['url'] == source
    assert not image['original'] and image['watermark'] == 'PLATFORM_SOURCE'
    assert image['width'] == 690


def test_largest_declared_rendition_beats_smaller_original_label():
    small = 'https://wx1.sinaimg.cn/orj1080/one.jpg?sign=small%2FEXACT'
    large = 'https://wx1.sinaimg.cn/large/one.jpg?sign=large%2FEXACT'
    image = extract(status(pics=[picture('one',
        original={'url': small, 'width': 1080, 'height': 720},
        largest={'url': large, 'width': 6000, 'height': 4000})]))[4][0]
    assert image['url'] == large
    assert (image['width'], image['height']) == (6000, 4000)
    assert not image['original'] and image['watermark'] == 'PLATFORM_SOURCE'


def test_original_is_tiebreak_for_equal_declared_dimensions():
    original = 'https://wx1.sinaimg.cn/large/one.jpg?sign=original%2FEXACT'
    image = extract(status(pics=[picture('one',
        original={'url': original, 'width': 3000, 'height': 2000},
        largest={'url': 'https://wx1.sinaimg.cn/large/one.webp?sign=other', 'width': 3000, 'height': 2000})]))[4][0]
    assert image['url'] == original and image['original']


def test_equal_size_constrained_original_prefers_declared_unscaled_largest():
    source = 'https://wx1.sinaimg.cn/large/one.jpg?sign=Largest%2FExact'
    image = extract(status(pics=[picture('one',
        large={},
        original={'url': 'https://wx1.sinaimg.cn/orj1080/one.jpg?sign=Original%2FExact', 'width': 1334, 'height': 750},
        largest={'url': source, 'width': 1334, 'height': 750})]))[4][0]
    assert image['url'] == source and not image['original']
    assert (image['width'], image['height']) == (1334, 750)


@pytest.mark.parametrize('key', ['original', 'original_pic', 'original_url'])
def test_string_original_does_not_borrow_root_preview_dimensions(key):
    source = 'https://wx1.sinaimg.cn/large/one.jpg?sign=Keep%2FExact'
    image = extract(status(pics=[{'pid': 'one', key: source, 'width': 120, 'height': 90}]))[4][0]
    assert image['url'] == source
    assert image['width'] == image['height'] == 0


@pytest.mark.parametrize('template', ['orj1080', 'mw2000', 'thumb180', 'thumbnail'])
def test_constrained_original_key_does_not_claim_confirmed_original(template):
    source = f'https://wx1.sinaimg.cn/{template}/one.jpg?sign=Keep%2FExact'
    image = extract(status(pics=[{'pid': 'one', 'original': {'url': source, 'width': 1080, 'height': 720}}]))[4][0]
    assert image['url'] == source
    assert not image['original'] and image['watermark'] == 'PLATFORM_SOURCE'


def test_original_animated_gif_is_kept_over_larger_still_preview():
    original = 'https://wx1.sinaimg.cn/large/animated.gif?sign=Original%2FExact'
    image = extract(status(pics=[picture('animation',
        original={'url': original, 'width': 800, 'height': 600},
        largest={'url': 'https://wx1.sinaimg.cn/large/still.jpg', 'width': 4000, 'height': 3000})]))[4][0]
    assert image['url'] == original and image['original']
    assert (image['width'], image['height']) == (800, 600)


def test_string_original_gif_keeps_animation_without_inventing_dimensions():
    original = 'https://wx1.sinaimg.cn/large/animated.gif?sign=Original%2FExact'
    image = extract(status(pics=[picture('animation', original_pic=original, width=100, height=100,
        largest={'url': 'https://wx1.sinaimg.cn/large/still.jpg', 'width': 4000, 'height': 3000})]))[4][0]
    assert image['url'] == original and image['width'] == image['height'] == 0


def test_known_gif_can_choose_larger_gif_rendition_without_becoming_jpeg():
    image = extract(status(pics=[picture('animation',
        original={'url': 'https://wx1.sinaimg.cn/large/animated.gif', 'width': 400, 'height': 300},
        largest={'url': 'https://wx1.sinaimg.cn/large/animated-large.gif?sign=EXACT', 'width': 1200, 'height': 900})]))[4][0]
    assert image['url'].endswith('animated-large.gif?sign=EXACT')
    assert (image['width'], image['height']) == (1200, 900)


def test_unsigned_sina_preview_promotes_same_asset_preserving_extension():
    image = extract(status(pics=[{'pid': 'one', 'url': 'https://wx1.sinaimg.cn/orj360/one.gif', 'width': 360, 'height': 400}]))[4][0]
    assert image['url'] == 'https://wx1.sinaimg.cn/large/one.gif'
    assert image['width'] == image['height'] == 0
    assert not image['original']


def test_unrelated_host_is_not_rewritten():
    source = 'https://cdn.example.invalid/bmiddle/one.jpg'
    assert extract(status(pics=[{'pid': 'one', 'url': source}]))[4][0]['url'] == source


def test_unconfirmed_or_unsafe_declared_image_fails_instead_of_silent_partial_list():
    for source in ('', 'file:///secret', 'https://user:password@wx1.sinaimg.cn/large/one.jpg'):
        with pytest.raises(MediaError, match='MEDIA_UNCONFIRMED'):
            extract(status(pics=[picture('good'), {'pid': 'bad', 'url': source}]))


def test_existing_ytdlp_status_callback_receives_mid_and_still_validates_identity():
    requested = []
    def fetch(identifier):
        requested.append(identifier)
        return status(pics=[picture()])
    def no_page(*args):
        pytest.fail('Provided official metadata callback must avoid duplicate native requests')
    images = weibo.resolve_weibo_images(SimpleNamespace(headers={}), URL, page=no_page,
        resource=resource, MediaError=MediaError, fetch_status=fetch)[4]
    assert requested == [MID] and len(images) == 1
    with pytest.raises(MediaError, match='MEDIA_ID_MISMATCH'):
        weibo.resolve_weibo_images(None, URL, page=no_page, resource=resource, MediaError=MediaError,
            fetch_status=lambda identifier: {'id': '999', 'pics': [picture()]})


def test_callback_error_is_not_replaced_by_fake_media_or_native_retry():
    def fetch(identifier):
        raise MediaError('AUTH_REQUIRED', '有效会话必需')
    with pytest.raises(MediaError, match='AUTH_REQUIRED'):
        weibo.resolve_weibo_images(None, URL, page=None, resource=resource, MediaError=MediaError, fetch_status=fetch)


def test_native_route_tries_mobile_session_after_desktop_visitor():
    calls = []
    def page(client, url):
        calls.append(url)
        if len(calls) == 1:
            return SimpleNamespace(url='https://passport.weibo.com/visitor/visitor', text='Sina Visitor System')
        return SimpleNamespace(url=url, text=json.dumps({'ok': 1, 'data': status(pics=[picture()])}))
    client = SimpleNamespace(headers={})
    assert len(weibo.resolve_weibo_images(client, URL, page=page, resource=resource, MediaError=MediaError)[4]) == 1
    assert calls == [f'https://weibo.com/ajax/statuses/show?id={MID}', f'https://m.weibo.cn/statuses/show?id={MID}']
    assert client.headers['Referer'] == 'https://weibo.com/'


def test_native_route_preserves_login_and_rate_limit_error_classes():
    def login(*args):
        return SimpleNamespace(url='https://visitor.passport.weibo.cn/visitor/visitor', text='Sina Visitor System')
    with pytest.raises(MediaError, match='AUTH_REQUIRED'):
        weibo.resolve_weibo_images(SimpleNamespace(headers={}), URL, page=login, resource=resource, MediaError=MediaError)
    calls = []
    def rate(*args):
        calls.append(True)
        raise MediaError('RATE_LIMITED', '限制')
    with pytest.raises(MediaError, match='RATE_LIMITED'):
        weibo.resolve_weibo_images(SimpleNamespace(headers={}), URL, page=rate, resource=resource, MediaError=MediaError)
    assert calls == [True]


def test_native_transport_fallback_is_bounded():
    calls = []
    def page(client, url):
        calls.append(url)
        if len(calls) == 1:
            raise requests.ConnectionError('fixture')
        return SimpleNamespace(url=url, text=json.dumps(status(pics=[picture()])))
    assert len(weibo.resolve_weibo_images(SimpleNamespace(headers={}), URL, page=page, resource=resource, MediaError=MediaError)[4]) == 1
    assert len(calls) == 2


def test_native_transport_errors_are_network_errors():
    def page(*args):
        raise requests.ConnectionError('fixture')
    with pytest.raises(MediaError, match='NETWORK_ERROR'):
        weibo.resolve_weibo_images(SimpleNamespace(headers={}), URL, page=page, resource=resource, MediaError=MediaError)


def test_maximum_post_size_remains_bounded():
    with pytest.raises(MediaError, match='NO_MEDIA'):
        extract(status(pics=[picture(str(i)) for i in range(201)]))
