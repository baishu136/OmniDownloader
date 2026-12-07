import json
from types import SimpleNamespace

import pytest

from engine.media_resolver import MediaError
from engine.tiktok_images import resolve_tiktok_images


POST_ID = '7412345678901234567'
POST_URL = f'https://www.tiktok.com/@fixture/photo/{POST_ID}'


def script(value, identifier='__UNIVERSAL_DATA_FOR_REHYDRATION__'):
    return f'<script type="application/json" id="{identifier}">{json.dumps(value)}</script>'


def universal(item, **status):
    return {'__DEFAULT_SCOPE__': {'webapp.video-detail': {'itemInfo': {'itemStruct': item}, **status}}}


def photo(url='https://p16.tiktokcdn.test/post/one.webp?sign=KEEP%2FEXACT&expires=42', **values):
    return {'imageWidth': 1200, 'imageHeight': 1600, 'imageURL': {'urlList': [url]}, **values}


def item(images=None, **values):
    return {'id': POST_ID, 'desc': 'target photo post', 'author': {'nickname': 'target author'},
            'imagePost': {'images': images if images is not None else [photo()]}, **values}


def resource(url, post_id, platform, width, height, original, **kwargs):
    return {'id': post_id + ':' + kwargs['identifier'], 'url': url, 'platform': platform,
            'width': width, 'height': height, 'original': original,
            'headers': {'Referer': 'https://www.tiktok.com/'}}


def resolve(body, requested=POST_URL, resolved=POST_URL, client=None):
    calls = []
    client = client or object()

    def page(actual_client, actual_url):
        calls.append((actual_client, actual_url))
        return SimpleNamespace(url=resolved, text=body)

    result = resolve_tiktok_images(client, requested, page=page, resource=resource, MediaError=MediaError)
    assert calls == [(client, requested)]
    return result


def test_universal_photo_preserves_signed_source_dimensions_and_request_session():
    session = SimpleNamespace(headers={'User-Agent': 'existing'}, cookies='scoped-cookie', proxies={'https': 'existing'})
    result = resolve(script(universal(item())), requested=POST_URL + '?share_token=one',
                     resolved=POST_URL + '?share_token=two', client=session)
    assert result[:4] == (POST_URL, POST_ID, 'target photo post', 'target author')
    image = result[-1][0]
    assert image['url'] == 'https://p16.tiktokcdn.test/post/one.webp?sign=KEEP%2FEXACT&expires=42'
    assert (image['width'], image['height']) == (1200, 1600)
    assert not image['original'] and image['watermark'] == 'PLATFORM_SOURCE'
    assert image['headers']['Referer'] == 'https://www.tiktok.com/'
    assert session.headers == {'User-Agent': 'existing'} and session.cookies == 'scoped-cookie'


@pytest.mark.parametrize('identifier', ['SIGI_STATE', 'sigi-persisted-data'])
def test_sigi_uses_exact_item_key_not_recommendation(identifier):
    target = item(author='author-id')
    state = {'ItemModule': {'other-id': item([photo('https://cdn.test/recommend.jpg')]), POST_ID: target},
             'UserModule': {'users': {'author-id': {'nickname': 'SIGI author'}}}}
    result = resolve(script(state, identifier))
    assert result[3] == 'SIGI author'
    assert len(result[-1]) == 1 and 'recommend' not in result[-1][0]['url']


def test_sigi_item_key_is_authoritative_when_id_field_is_absent():
    target = item()
    target.pop('id')
    assert resolve(script({'ItemModule': {POST_ID: target}}, 'SIGI_STATE'))[1] == POST_ID


@pytest.mark.parametrize('requested', [
    'https://vm.tiktok.com/ZFixture/', 'https://vt.tiktok.com/ZFixture/', 'https://www.tiktok.com/t/ZFixture/'
])
def test_official_short_link_must_resolve_to_target_post(requested):
    assert resolve(script(universal(item())), requested=requested)[0] == POST_URL


def test_video_to_photo_redirect_keeps_same_identity():
    result = resolve(script(universal(item())), requested=POST_URL.replace('/photo/', '/video/'))
    assert result[0] == POST_URL


@pytest.mark.parametrize('resolved', [
    POST_URL.replace(POST_ID, '9999999999999999999'), 'https://example.test/post/' + POST_ID,
    'https://www.tiktok.com/@fixture', 'https://www.tiktok.com.evil.test/@fixture/photo/' + POST_ID
])
def test_redirect_cannot_replace_requested_identity(resolved):
    with pytest.raises(MediaError, match='MEDIA_ID_MISMATCH'):
        resolve(script(universal(item())), resolved=resolved)


@pytest.mark.parametrize('requested', [
    'https://www.tiktok.com/@fixture', 'https://www.tiktok.com/', 'file:///post',
    'https://www.tiktok.com.evil.test/@fixture/photo/' + POST_ID,
    'https://user:password@www.tiktok.com/@fixture/photo/' + POST_ID,
    'https://www.tiktok.com:1234/@fixture/photo/' + POST_ID,
])
def test_non_post_or_untrusted_urls_are_not_fetched(requested):
    def forbidden(*args):
        pytest.fail('Invalid target must not reach HTTP')
    with pytest.raises(MediaError, match='NO_MEDIA'):
        resolve_tiktok_images(object(), requested, page=forbidden, resource=resource, MediaError=MediaError)


def test_largest_declared_rendition_without_url_rewrite():
    target = photo(imageURL={'urlList': ['https://cdn.test/one-small.jpg?sig=small'], 'width': 600, 'height': 800},
                   displayImage={'urlList': ['https://cdn.test/one-large.webp?sig=KEEP%2FALL'], 'width': 1800, 'height': 2400})
    image = resolve(script(universal(item([target]))))[-1][0]
    assert image['url'] == 'https://cdn.test/one-large.webp?sig=KEEP%2FALL'
    assert (image['width'], image['height']) == (1800, 2400)


def test_partial_dimensions_do_not_invent_a_mixed_resolution():
    target = photo(imageURL={'urlList': ['https://cdn.test/partial.jpg'], 'width': 640})
    image = resolve(script(universal(item([target]))))[-1][0]
    assert (image['width'], image['height']) == (640, 0)


def test_mixed_entries_preserve_photo_order_and_dedupe_without_video_covers():
    first = 'https://cdn.test/a/one.jpg?sign=first'
    second = 'https://cdn.test/b/two.jpg'
    images = [photo(first), {'video': {'cover': 'https://cdn.test/video-cover.jpg'},
                           'displayImage': {'urlList': ['https://cdn.test/video-display.jpg']}},
              photo(second), photo(first.replace('sign=first', 'sign=rotated'))]
    result = resolve(script(universal(item(images, video={'cover': 'https://cdn.test/post-cover.jpg'}))))
    assert [image['url'] for image in result[-1]] == [first, second]


def test_distinct_images_with_same_basename_are_not_deduped():
    result = resolve(script(universal(item([photo('https://cdn.test/a/image.jpg'), photo('https://cdn.test/b/image.jpg')]))))
    assert len(result[-1]) == 2 and result[-1][0]['id'] != result[-1][1]['id']


def test_stable_resource_id_does_not_depend_on_expiring_query():
    old = resolve(script(universal(item([photo('https://cdn.test/one.jpg?sign=old')]))))[-1][0]
    refreshed = resolve(script(universal(item([photo('https://cdn.test/one.jpg?sign=new')]))))[-1][0]
    assert old['id'] == refreshed['id']
    assert 'sign=' not in old['id']


@pytest.mark.parametrize('image', [
    {'thumbnail': {'urlList': ['https://cdn.test/thumb.jpg']}},
    {'imageURL': {'urlList': ['file:///secret', 'https://user:password@cdn.test/image.jpg']}},
    {'imageURL': {'urlList': ['https://cdn.test/image.jpg\nHeader: bad']}},
    None, 'wrong type',
])
def test_invalid_or_thumbnail_only_entries_are_not_exported(image):
    with pytest.raises(MediaError, match='NO_MEDIA'):
        resolve(script(universal(item([image]))))


def test_video_and_photo_cover_are_not_photo_content():
    target = item([], video={'cover': 'https://cdn.test/video.jpg'})
    target['imagePost']['cover'] = {'imageURL': {'urlList': ['https://cdn.test/photo-cover.jpg']}}
    with pytest.raises(MediaError, match='NO_MEDIA'):
        resolve(script(universal(target)))


@pytest.mark.parametrize('status,code', [
    (10216, 'AUTH_REQUIRED'), ('10222', 'AUTH_REQUIRED'), (10204, 'ACCESS_DENIED'), (99999, 'CONTENT_UNAVAILABLE')
])
def test_detail_denial_does_not_fall_back_to_sigi_or_recommendations(status, code):
    blocked = script(universal({}, statusCode=status))
    fallback = script({'ItemModule': {POST_ID: item()}}, 'SIGI_STATE')
    with pytest.raises(MediaError, match=code):
        resolve(blocked + fallback)


@pytest.mark.parametrize('flag', ['isContentClassified', 'privateItem'])
def test_classified_or_private_empty_content_requires_authorized_session(flag):
    with pytest.raises(MediaError, match='AUTH_REQUIRED'):
        resolve(script(universal(item([], **{flag: True}))))


@pytest.mark.parametrize('path,code', [('/login', 'AUTH_REQUIRED'), ('/captcha/check', 'CHALLENGE_REQUIRED')])
def test_session_redirects_are_not_media_identity_failures(path, code):
    with pytest.raises(MediaError, match=code):
        resolve('', resolved='https://www.tiktok.com' + path)


def test_wrong_payload_identity_is_rejected_even_with_other_matching_state():
    body = script(universal(item(id='wrong'))) + script({'ItemModule': {POST_ID: item()}}, 'SIGI_STATE')
    with pytest.raises(MediaError, match='MEDIA_ID_MISMATCH'):
        resolve(body)


def test_tracking_only_item_and_data_id_script_are_not_target_state():
    tracking = script({'tracking': universal(item())})
    decoy = script(universal(item())).replace(' id=', ' data-id=')
    with pytest.raises(MediaError, match='EXTRACTOR_CHANGED'):
        resolve(tracking + decoy)


def test_sigi_payload_id_cannot_disagree_with_entity_key():
    with pytest.raises(MediaError, match='MEDIA_ID_MISMATCH'):
        resolve(script({'ItemModule': {POST_ID: item(id='wrong')}}, 'SIGI_STATE'))


@pytest.mark.parametrize('body', ['<html>no state</html>', '<script id="SIGI_STATE">{invalid json</script>',
                                  script({'ItemModule': {'other-id': item()}}, 'SIGI_STATE')])
def test_missing_or_changed_state_never_uses_og_images(body):
    with pytest.raises(MediaError, match='EXTRACTOR_CHANGED'):
        resolve(body + '<meta property="og:image" content="https://cdn.test/cover.jpg">')


def test_state_limit_is_bounded():
    with pytest.raises(MediaError, match='EXTRACTOR_CHANGED'):
        resolve('<script id="SIGI_STATE">' + ' ' * (4 * 1024 * 1024 + 1) + '</script>')


def test_partial_photo_manifest_does_not_silently_drop_a_picture():
    with pytest.raises(MediaError, match='MEDIA_UNCONFIRMED'):
        resolve(script(universal(item([photo(), {'imageURL': {'urlList': []}}]))))


@pytest.mark.parametrize('body', ['<script id="cs"></script>', '<html>_wafchallengeid</html>'])
def test_known_browser_challenge_keeps_its_error_category(body):
    with pytest.raises(MediaError, match='CHALLENGE_REQUIRED'):
        resolve(body)


def test_photo_count_is_bounded_before_resource_creation():
    with pytest.raises(MediaError, match='NO_MEDIA'):
        resolve(script(universal(item([photo()] * 201))))
