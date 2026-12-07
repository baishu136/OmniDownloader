"""Resolve only the requested Weibo status's attached pictures.

The caller owns sessions, cookies, proxies and error types. ``fetch_status`` may
reuse yt-dlp's existing first-party visitor handling; it receives a numeric mid
and must return the official statuses/show payload (or raise MediaError).
"""
import html
import json
import re
from urllib.parse import parse_qs, urlencode, urlsplit, urlunsplit

import requests


_BASE62 = '0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ'
_ID_KEYS = ('id', 'idstr', 'id_str', 'mid', 'mblogid', 'bid')
_PREVIEW = re.compile(r'^/(?:thumbnail|bmiddle|small|square|thumb\d+|mw\d+|orj\d+|wap\d+|cmw\d+)/')
_LIVE_TYPES = ('livephoto', 'live_photo')


def _numeric_id(value):
    token = str(value or '')
    if not re.fullmatch(r'[A-Za-z0-9]{1,24}', token):
        return ''
    if token.isdigit():
        return str(int(token)) if int(token) else ''
    chunks = []
    while token:
        part, token = token[-4:], token[:-4]
        number = 0
        for character in part:
            number = number * 62 + _BASE62.index(character)
        if number > 9999999:
            return ''
        chunks.append(str(number))
    result = chunks[-1] + ''.join(part.zfill(7) for part in reversed(chunks[:-1]))
    return result if len(result) <= 24 and int(result) else ''


def parse_post_id(url):
    """Return the numeric mid for supported desktop, mobile and legacy links."""
    try:
        parts = urlsplit(url)
    except (TypeError, ValueError):
        return ''
    host = (parts.hostname or '').lower()
    if parts.scheme not in ('https', 'http') or parts.username or parts.password:
        return ''
    if not any(host == domain or host.endswith('.' + domain) for domain in ('weibo.com', 'weibo.cn')):
        return ''
    path = parts.path.rstrip('/')
    match = re.fullmatch(r'/(?:status|detail|comment)/([A-Za-z0-9]+)', path)
    if not match:
        match = re.fullmatch(r'/\d+/([A-Za-z0-9]+)', path)
    if match:
        return _numeric_id(match[1])
    if path in ('/statuses/show', '/ajax/statuses/show'):
        return _numeric_id((parse_qs(parts.query).get('id') or [''])[0])
    return ''


def _status(payload, requested_id, MediaError):
    if not isinstance(payload, dict):
        raise MediaError('EXTRACTOR_CHANGED', '微博没有返回可识别的正文详情')
    error = str(payload.get('msg') or payload.get('message') or payload.get('error') or '')
    code = str(payload.get('error_code') or payload.get('errno') or '')
    if payload.get('ok') == 0 or payload.get('success') is False or payload.get('error_code') or payload.get('error'):
        if code in ('21301', '21314', '21315', '21327', '100001') or any(word in error.lower() for word in ('登录', '登陆', 'login', 'cookie', '身份', '会话')):
            raise MediaError('AUTH_REQUIRED', '微博要求有效登录会话，请更新微博登录状态后重试')
        if code in ('10023', '10024', '10025') or any(word in error for word in ('频繁', '频次', '限流')):
            raise MediaError('RATE_LIMITED', '微博请求过于频繁，请稍后重试')
        if code in ('20101', '20112', '20134') or any(word in error for word in ('不存在', '删除', '不可见', '无权限', '查看权限')):
            raise MediaError('CONTENT_UNAVAILABLE', '该微博已删除、不可见或当前会话没有查看权限')
        raise MediaError('EXTRACTOR_CHANGED', '微博没有返回正文详情，请稍后更新会话重试')
    candidate = payload.get('data') if isinstance(payload.get('data'), dict) else payload
    identifiers = [_numeric_id(candidate[key]) for key in _ID_KEYS if candidate.get(key) is not None]
    # Do not traverse recommendations, retweeted_status, cards or other nested
    # objects to find a convenient status containing images.
    if not identifiers or any(identifier != requested_id for identifier in identifiers):
        raise MediaError('MEDIA_ID_MISMATCH', '微博响应不属于目标正文，拒绝使用其他微博的图片')
    return candidate


def _dimension(value):
    try:
        result = int(value or 0)
        return result if 0 <= result <= 1000000 else 0
    except (TypeError, ValueError, OverflowError):
        return 0


def _image_url(value):
    if not isinstance(value, str):
        return ''
    if value.startswith('//'):
        value = 'https:' + value
    try:
        parts = urlsplit(value)
        return value if parts.scheme in ('https', 'http') and parts.hostname and not parts.username and not parts.password else ''
    except ValueError:
        return ''


def _choose_image(info):
    """Choose the largest declared picture, retaining known original animation."""
    candidates = []
    for priority, key in enumerate(('original', 'original_pic', 'original_url', 'largest', 'large', 'mw2000', 'bmiddle', 'url', 'thumbnail')):
        item = info.get(key)
        # Root dimensions describe root `url`, not an independent string-valued
        # original or alternate rendition.
        metadata = item if isinstance(item, dict) else info if key == 'url' else {}
        source = _image_url(item.get('url') if isinstance(item, dict) else item)
        if not source:
            continue
        geo = metadata.get('geo') if isinstance(metadata.get('geo'), dict) else {}
        width = _dimension(metadata.get('width') or geo.get('width'))
        height = _dimension(metadata.get('height') or geo.get('height'))
        declared_original = key in ('original', 'original_pic', 'original_url')
        parts = urlsplit(source)
        constrained = bool((parts.hostname or '').lower().endswith('.sinaimg.cn') and _PREVIEW.match(parts.path))
        original = declared_original and not constrained
        kind = str(metadata.get('format') or metadata.get('mime_type') or metadata.get('mime') or '').lower()
        gif = parts.path.lower().endswith('.gif') or kind in ('gif', 'image/gif')
        candidates.append((width * height, declared_original, -priority, source, width, height, original, gif, constrained))
    if not candidates:
        return '', 0, 0, False
    # A larger JPEG can be a still preview of an original animated GIF. Keep
    # animation rather than replacing the work with its larger-looking poster.
    if any(candidate[1] and candidate[7] for candidate in candidates):
        candidates = [candidate for candidate in candidates if candidate[7]]
    # An `original` key pointing at a constrained template is not an original
    # tie-break: prefer an equally sized, explicitly supplied unscaled rendition.
    _, _, _, source, width, height, original, _, constrained = max(
        candidates, key=lambda candidate: (candidate[0], candidate[6], not candidate[8], candidate[2]))
    parts = urlsplit(source)
    # Unsigned Sina renditions share a stable asset filename. Query parameters
    # can sign the path, so parameterized URLs are retained exactly as supplied.
    if constrained and not parts.query and not parts.fragment:
        source = urlunsplit((parts.scheme, parts.netloc, _PREVIEW.sub('/large/', parts.path, count=1), '', ''))
        width = height = 0  # Preview dimensions do not describe the new rendition.
    return source, width, height, original


def _picture_entries(status):
    infos = status.get('pic_infos') if isinstance(status.get('pic_infos'), dict) else {}
    mobile = status.get('pics') if isinstance(status.get('pics'), list) else []
    by_pid = {str(item.get('pid') or item.get('pic_id')): item for item in mobile if isinstance(item, dict) and (item.get('pid') or item.get('pic_id'))}
    mix = status.get('mix_media_info') or {}
    items = mix.get('items') if isinstance(mix, dict) else None
    if isinstance(items, list) and items:
        # Mixed posts contain videos and their cover URLs too. Only explicit pic
        # entities belong to the image manifest, in their published order.
        result = []
        for item in items:
            if not isinstance(item, dict) or item.get('type') not in ('pic', 'image', 'photo', *_LIVE_TYPES):
                continue
            data = item.get('data')
            if not isinstance(data, dict):
                continue
            pid = str(data.get('pid') or data.get('pic_id') or '')
            if item.get('type') in _LIVE_TYPES:
                pid, data = _live_picture(data, pid)
            metadata = {**by_pid.get(pid, {}), **(infos.get(pid) if isinstance(infos.get(pid), dict) else {}), **data}
            result.append((pid, metadata))
        return result
    pic_ids = status.get('pic_ids')
    if isinstance(pic_ids, list) and pic_ids:
        return [(str(pid), {**by_pid.get(str(pid), {}), **(infos.get(str(pid)) if isinstance(infos.get(str(pid)), dict) else {})}) for pid in pic_ids]
    if mobile:
        result = []
        for item in mobile:
            if not isinstance(item, dict) or item.get('type') in ('video', 'live_video'):
                continue
            pid = str(item.get('pid') or item.get('pic_id') or '')
            if item.get('type') in _LIVE_TYPES:
                pid, item = _live_picture(item, pid)
            result.append((pid, item))
        return result
    # Desktop payloads can omit pic_ids while retaining their ordered map.
    return [(str(pid), item) for pid, item in infos.items() if isinstance(item, dict)]


def _live_picture(data, pid):
    # A live photo's motion URL and video poster are not its still picture.
    # Reuse explicit picture renditions or nested picture metadata only.
    picture = next((data[key] for key in ('pic_info', 'pic', 'picture', 'image') if isinstance(data.get(key), dict)), {})
    pid = str(picture.get('pid') or picture.get('pic_id') or pid)
    info = {key: data[key] for key in ('original', 'original_pic', 'original_url', 'largest', 'large', 'mw2000', 'bmiddle') if key in data}
    source = _image_url(data.get('url'))
    if pid and source:
        parts = urlsplit(source)
        if (parts.hostname or '').lower().endswith('.sinaimg.cn') and re.search(r'\.(?:jpe?g|png|gif|webp|avif)$', parts.path, re.I):
            info['url'] = source
    return pid, {**info, **picture}


def images_from_status(payload, requested_id, *, resource, MediaError):
    """Validate one status and return the shared resolver's five-value result."""
    requested_id = _numeric_id(requested_id)
    if not requested_id:
        raise MediaError('NO_MEDIA', '请提供微博单条正文链接')
    status = _status(payload, requested_id, MediaError)
    entries = _picture_entries(status)
    if not entries:
        raise MediaError('NO_MEDIA', '该微博没有可导出的正文图片，请使用视频下载')
    if len(entries) > 200:
        raise MediaError('NO_MEDIA', '单条微博的图片数超过当前处理上限')
    images, seen = [], set()
    for pid, info in entries:
        source, width, height, original = _choose_image(info)
        if not source:
            raise MediaError('MEDIA_UNCONFIRMED', '微博正文图片详情不完整，请更新会话后重新解析')
        identity = pid or urlsplit(source).path.rsplit('/', 1)[-1]
        if identity in seen:
            continue
        seen.add(identity)
        image = resource(source, requested_id, '微博', width, height, original, identity)
        if not image:
            raise MediaError('MEDIA_UNCONFIRMED', '微博没有返回有效的正文图片地址')
        if not original:
            image['watermark'] = 'PLATFORM_SOURCE'
        images.append(image)
    text = status.get('text_raw')
    title = str(text) if text else html.unescape(re.sub(r'<[^>]*>', ' ', str(status.get('text') or requested_id)))
    title = re.sub(r'\s+', ' ', title).strip() or requested_id
    user = status.get('user') if isinstance(status.get('user'), dict) else {}
    author = html.unescape(str(user.get('screen_name') or ''))
    return 'https://m.weibo.cn/detail/' + requested_id, requested_id, title, author, images


def resolve_weibo_images(client, url, *, page, resource, MediaError, fetch_status=None):
    identifier = parse_post_id(url)
    if not identifier:
        raise MediaError('NO_MEDIA', '请提供微博单条正文链接，暂不支持用户主页或视频聚合页')
    if fetch_status is not None:
        return images_from_status(fetch_status(identifier), identifier, resource=resource, MediaError=MediaError)

    client.headers['Referer'] = 'https://weibo.com/'
    errors = []
    for endpoint in ('https://weibo.com/ajax/statuses/show', 'https://m.weibo.cn/statuses/show'):
        try:
            response = page(client, endpoint + '?' + urlencode({'id': identifier}))
            final = urlsplit(response.url)
            if 'passport.weibo.' in (final.hostname or '') or '/login' in final.path or 'Sina Visitor System' in response.text:
                raise MediaError('AUTH_REQUIRED', '微博要求登录或访客验证，请更新微博登录状态后重试')
            try:
                payload = json.loads(response.text)
            except (ValueError, TypeError):
                raise MediaError('EXTRACTOR_CHANGED', '微博接口没有返回可识别的正文详情')
            return images_from_status(payload, identifier, resource=resource, MediaError=MediaError)
        except MediaError as error:
            if error.code not in ('AUTH_REQUIRED', 'EXTRACTOR_CHANGED'):
                raise
            errors.append(error)
        except requests.RequestException:
            errors.append(MediaError('NETWORK_ERROR', '微博请求失败，请检查网络或代理后重试'))
    raise next((error for error in errors if error.code == 'AUTH_REQUIRED'), errors[-1])
