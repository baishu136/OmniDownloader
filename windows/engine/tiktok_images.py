"""Target-bound TikTok photo posts from the platform's embedded page state.

The caller owns HTTP sessions, login cookies, proxy policy and MediaError. No
third-party service or video thumbnail is used as a substitute for photo data.
"""
import hashlib
import json
import re
from html.parser import HTMLParser
from urllib.parse import urlsplit, urlunsplit


_POST_PATH = re.compile(r'^/(?:@[^/]+|share)/(?:photo|video)/(\d+)/?$')
_STATE_IDS = {'__UNIVERSAL_DATA_FOR_REHYDRATION__', 'SIGI_STATE', 'sigi-persisted-data'}


def _tiktok_url(url):
    if not isinstance(url, str):
        return None
    try:
        parsed = urlsplit(url)
        host = (parsed.hostname or '').lower()
        if (parsed.scheme not in ('http', 'https') or parsed.username or parsed.password
                or not (host == 'tiktok.com' or host.endswith('.tiktok.com'))):
            return None
        if parsed.port not in (None, 80, 443):
            return None
        return parsed
    except ValueError:
        return None


def _post_id(parsed):
    match = _POST_PATH.fullmatch(parsed.path)
    return match[1] if match else ''


def _states(text, MediaError):
    class StateScripts(HTMLParser):
        def __init__(self):
            super().__init__(convert_charrefs=False)
            self.kind = None
            self.parts = []
            self.size = 0
            self.blocks = []

        def handle_starttag(self, tag, attrs):
            if tag != 'script':
                return
            identifier = dict(attrs).get('id')
            self.kind = identifier if identifier in _STATE_IDS else None
            self.parts, self.size = [], 0

        def handle_data(self, data):
            if self.kind is not None:
                self.size += len(data)
                if self.size > 4 * 1024 * 1024:
                    raise MediaError('EXTRACTOR_CHANGED', 'TikTok 页面作品状态超过解析限制')
                self.parts.append(data)

        def handle_endtag(self, tag):
            if tag == 'script' and self.kind is not None:
                self.blocks.append((self.kind, ''.join(self.parts)))
                self.kind, self.parts = None, []

    parser = StateScripts()
    parser.feed(text)
    for identifier, raw in parser.blocks:
        try:
            value = json.loads(raw)
        except (TypeError, ValueError):
            continue
        if isinstance(value, dict):
            yield identifier, value


def _detail_status(detail, MediaError):
    status = detail.get('statusCode', 0)
    if status in (0, '0', None):
        return
    if str(status) in ('10216', '10222'):
        raise MediaError('AUTH_REQUIRED', '该 TikTok 作品需要有权限的登录会话，请在「设置 → 账号」登录后重试')
    if str(status) == '10204':
        raise MediaError('ACCESS_DENIED', 'TikTok 拒绝当前网络访问，请检查代理或稍后重试')
    message = str(detail.get('statusMsg') or '').lower()
    if any(word in message for word in ('captcha', 'verify', 'challenge')):
        raise MediaError('CHALLENGE_REQUIRED', '请在 TikTok 页面完成验证后更新会话')
    if any(word in message for word in ('login', 'log in', 'private')):
        raise MediaError('AUTH_REQUIRED', 'TikTok 要求有效登录会话后查看该作品')
    raise MediaError('CONTENT_UNAVAILABLE', f'TikTok 未提供目标作品（状态 {status}）')


def _target(states, identifier, MediaError):
    # Only the detail object or the exact ItemModule key proves ownership. A
    # recursive search could accidentally return tracking or recommendation data.
    for kind, state in states:
        if kind != '__UNIVERSAL_DATA_FOR_REHYDRATION__':
            continue
        scope = state.get('__DEFAULT_SCOPE__')
        if not isinstance(scope, dict):
            continue
        for name in ('webapp.video-detail', 'webapp.photo-detail'):
            detail = scope.get(name)
            if not isinstance(detail, dict):
                continue
            _detail_status(detail, MediaError)
            info = detail.get('itemInfo')
            item = info.get('itemStruct') if isinstance(info, dict) else None
            if isinstance(item, dict) and item:
                if str(item.get('id') or '') != identifier:
                    raise MediaError('MEDIA_ID_MISMATCH', 'TikTok 页面作品与请求地址不一致，拒绝推荐内容')
                return item, {}
    for kind, state in states:
        if kind not in ('SIGI_STATE', 'sigi-persisted-data'):
            continue
        module = state.get('ItemModule')
        item = module.get(identifier) if isinstance(module, dict) else None
        if isinstance(item, dict):
            if item.get('id') is not None and str(item['id']) != identifier:
                raise MediaError('MEDIA_ID_MISMATCH', 'TikTok 作品状态标识与请求地址不一致')
            users = state.get('UserModule')
            return item, users.get('users', {}) if isinstance(users, dict) else {}
    raise MediaError('EXTRACTOR_CHANGED', 'TikTok 页面没有目标作品详情，请在浏览器验证并更新会话后重试')


def _dimension(value):
    try:
        number = int(value)
        return number if 0 < number <= 100000 else 0
    except (TypeError, ValueError, OverflowError):
        return 0


def _image_url(value):
    if not isinstance(value, str) or not value or len(value) > 16384 or re.search(r'[\s\x00-\x1f]', value):
        return ''
    if value.startswith('//'):
        value = 'https:' + value
    try:
        parsed = urlsplit(value)
        if parsed.scheme in ('http', 'https') and parsed.hostname and not parsed.username and not parsed.password:
            return value
    except ValueError:
        pass
    return ''


def _image_source(image):
    if not isinstance(image, dict):
        return None
    if image.get('video') and not any(image.get(key) for key in ('imageURL', 'imageUrl', 'image_url')):
        return None
    default_width = _dimension(image.get('imageWidth') or image.get('width'))
    default_height = _dimension(image.get('imageHeight') or image.get('height'))
    candidates = []
    # imageURL is the photo source. displayImage is an alternate photo rendition;
    # cover/thumbnail and nested video objects are deliberately never considered.
    for priority, key in enumerate(('imageURL', 'imageUrl', 'image_url', 'displayImage', 'display_image')):
        address = image.get(key)
        variants = address if isinstance(address, list) else [address]
        for variant in variants:
            if not isinstance(variant, dict):
                continue
            width = _dimension(variant.get('width') or variant.get('imageWidth'))
            height = _dimension(variant.get('height') or variant.get('imageHeight'))
            if not width and not height:
                width, height = default_width, default_height
            urls = variant.get('urlList') or variant.get('url_list') or []
            if isinstance(urls, str):
                urls = [urls]
            if not isinstance(urls, list):
                continue
            for url in urls:
                source = _image_url(url)
                if source:
                    identity = image.get('imageId') or variant.get('uri') or image.get('uri') or urlsplit(source).path
                    candidates.append((width * height, -priority, source, width, height, str(identity)))
                    break  # URL lists are CDN alternatives for the same rendition.
    return max(candidates, key=lambda value: value[:2]) if candidates else None


def resolve_tiktok_images(client, url, *, page, resource, MediaError):
    requested = _tiktok_url(url)
    if requested is None:
        raise MediaError('NO_MEDIA', '需要有效的 TikTok 单条图文作品链接')
    requested_id = _post_id(requested)
    short = (requested.hostname or '').lower() in ('vm.tiktok.com', 'vt.tiktok.com') or requested.path.startswith('/t/')
    if not requested_id and not short:
        raise MediaError('NO_MEDIA', '请提供 TikTok 单条 photo/video 作品或分享短链接')
    response = page(client, url)
    resolved = _tiktok_url(response.url)
    if resolved is None:
        raise MediaError('MEDIA_ID_MISMATCH', 'TikTok 分享链接跳转到其他平台，拒绝提取')
    path = resolved.path.lower()
    if any(part in path for part in ('/captcha', '/challenge', '/verify')):
        raise MediaError('CHALLENGE_REQUIRED', '请在 TikTok 页面完成验证后更新会话')
    if path.startswith('/login'):
        raise MediaError('AUTH_REQUIRED', 'TikTok 要求登录后查看该作品')
    identifier = _post_id(resolved)
    if not identifier or (requested_id and requested_id != identifier):
        raise MediaError('MEDIA_ID_MISMATCH', 'TikTok 分享地址未定位到相同的单条作品')
    canonical = urlunsplit(('https', 'www.tiktok.com', resolved.path.rstrip('/'), '', ''))
    if re.search(r'<script\b[^>]*\bid=[\'\"]cs[\'\"]', response.text, re.I) or '_wafchallengeid' in response.text:
        raise MediaError('CHALLENGE_REQUIRED', 'TikTok 返回浏览器验证页，请完成验证并更新会话')
    item, users = _target(list(_states(response.text, MediaError)), identifier, MediaError)
    post = item.get('imagePost')
    images = post.get('images') if isinstance(post, dict) else None
    if not isinstance(images, list) or not images:
        if item.get('isContentClassified') or item.get('privateItem'):
            raise MediaError('AUTH_REQUIRED', '该 TikTok 作品未向当前会话开放，请使用有权限的账号登录')
        raise MediaError('NO_MEDIA', '这是视频作品或目标作品没有图片列表，请使用视频下载')
    if len(images) > 200:
        raise MediaError('NO_MEDIA', '单条 TikTok 作品的图片数超过当前处理上限')
    resources, seen, incomplete = [], set(), False
    for image in images:
        selected = _image_source(image)
        if not selected:
            # A photo manifest must not silently omit an unavailable image.
            if isinstance(image, dict) and image.get('video') and not any(image.get(key) for key in ('imageURL', 'imageUrl', 'image_url')):
                continue
            incomplete = True
            continue
        _, _, source, width, height, identity = selected
        stable_id = hashlib.sha256(identity.encode()).hexdigest()[:20]
        if stable_id in seen:
            continue
        seen.add(stable_id)
        value = resource(source, identifier, 'TikTok', width, height, False, identifier=stable_id)
        if value:
            # The page supplies a rendition, not proof of camera-original bytes.
            value['watermark'] = 'PLATFORM_SOURCE'
            resources.append(value)
    if not resources:
        raise MediaError('NO_MEDIA', '目标 TikTok 图文没有可确认的图片资源，未使用封面替代')
    if incomplete:
        raise MediaError('MEDIA_UNCONFIRMED', 'TikTok 部分正文图片详情不完整，请重新解析')
    author = item.get('author')
    if isinstance(author, str):
        author = users.get(author, {}) if isinstance(users, dict) else {}
    author = author if isinstance(author, dict) else {}
    title = item.get('desc') or item.get('title')
    return canonical, identifier, title if isinstance(title, str) else identifier, str(author.get('nickname') or author.get('uniqueId') or ''), resources
