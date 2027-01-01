"""Shared Android/Windows resolver. Only resources belonging to one requested post.

Android runs this module in the bundled Python interpreter; Windows imports it.
Cookie files are scoped CookieJars, and are never included in the returned manifest.
"""
import argparse
import hashlib
import html
import http.cookiejar
import json
from pathlib import Path
import re
import sys
import time
from urllib.parse import parse_qs, unquote, urlencode, urljoin, urlsplit, urlunsplit
import zipfile
from concurrent.futures import ThreadPoolExecutor

import requests
from urllib3.exceptions import HTTPError as Urllib3HttpError


class _NoopGuardError(RuntimeError):
    code = 'RATE_LIMITED'


class _NoopPixivGuard:
    @staticmethod
    def attach(client, retry):
        return None

    @staticmethod
    def cached_page(client, url):
        return None

    @staticmethod
    def cache_page(client, url, response):
        return None


class _NoopXGuard:
    GuardError = _NoopGuardError

    @staticmethod
    def install():
        return None


def _discover_guards():
    pg, xg = _NoopPixivGuard, _NoopXGuard
    try:
        import omni_pixiv_guard as _pg
        pg = _pg
    except Exception:
        pass
    try:
        import omni_x_guard as _xg
        xg = _xg
    except Exception:
        pass
    return pg, xg


pixiv_guard, x_guard = _discover_guards()
x_guard.install()


def configure_guards(pixiv=None, x=None):
    # 允许宿主（如 Android）注入跨进程请求保护钩子。
    global pixiv_guard, x_guard
    if pixiv is not None:
        pixiv_guard = pixiv
    if x is not None:
        x_guard = x
        if hasattr(x_guard, 'install'):
            x_guard.install()


try:
    from core.platform_hosts import BILIBILI_SHORT_HOSTS, is_bilibili_short_host
except Exception:
    from .specs import SpecStore as _SpecStore
    from .registry import PlatformRegistry as _PlatformRegistry, normalize_host as _normalize_host
    _reg = _PlatformRegistry(_SpecStore())
    BILIBILI_SHORT_HOSTS = _reg.bilibili_short_hosts()
    def is_bilibili_short_host(host):
        value = _normalize_host(host)
        return bool(value) and any(value == d or value.endswith('.' + d) for d in BILIBILI_SHORT_HOSTS)

UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36'
DOMAINS = {'抖音': ('douyin.com', 'iesdouyin.com'), '小红书': ('xiaohongshu.com', 'xhslink.cn', 'xhslink.com'),
           'Pixiv': ('pixiv.net',), 'X (Twitter)': ('x.com', 'twitter.com'), 'Pinterest': ('pinterest.com', 'pin.it'),
           '快手': ('kuaishou.com', 'chenzhongtech.com'),
           '哔哩哔哩': ('bilibili.com', *sorted(BILIBILI_SHORT_HOSTS)),
           'Instagram': ('instagram.com', 'instagr.am'), 'Facebook': ('facebook.com', 'fb.watch', 'fb.me'),
           '微博': ('weibo.com', 'weibo.cn'), 'TikTok': ('tiktok.com',),
           'Reddit': ('reddit.com', 'redd.it', 'i.redd.it'), 'YouTube': ('youtube.com', 'youtu.be'),
           '小黑盒': ('xiaoheihe.cn', 'heybox.cn')}
MAX_IMAGES = 200


class MediaError(RuntimeError):
    def __init__(self, code, message):
        self.code = code
        super().__init__(f'[{code}] {message}')


def session(cookie_file=None, proxy=''):
    client = requests.Session()
    # 显式指定代理时隔离环境变量；留空时跟随系统/环境代理（与配置说明及主页解析客户端一致）。
    client.trust_env = not bool(str(proxy or '').strip())
    from requests.adapters import HTTPAdapter
    from urllib3.util.retry import Retry
    retry = Retry(total=2, connect=2, read=1, status=1, backoff_factor=.4,
                  status_forcelist=(502, 503, 504), allowed_methods=frozenset(('GET', 'HEAD')))
    client.mount('https://', HTTPAdapter(max_retries=retry))
    client.mount('http://', HTTPAdapter(max_retries=retry))
    pixiv_guard.attach(client, retry)
    client.headers['User-Agent'] = UA
    if cookie_file:
        jar = http.cookiejar.MozillaCookieJar(cookie_file)
        jar.load(ignore_discard=True, ignore_expires=True)
        for item in list(jar):
            if item.expires == 0: item.expires = None
            elif item.is_expired(): jar.clear(item.domain, item.path, item.name)
        client.cookies.update(jar)
    if proxy:
        # Resolve destination names through SOCKS5, consistently with the app's
        # saved canonical socks5h URL. Do not patch global socket behavior.
        parts = urlsplit(proxy)
        if parts.scheme.lower() in ('socks', 'socks5'):
            proxy = urlunsplit(('socks5h', parts.netloc, parts.path, parts.query, parts.fragment))
        client.proxies.update(http=proxy, https=proxy)
    return client


def check_response(response):
    status = response.status_code
    if status == 429: raise MediaError('RATE_LIMITED', '平台请求受限，请稍后重试')
    if status in (401, 403): raise MediaError('AUTH_REQUIRED', f'平台要求有效会话或人工验证（HTTP {status}）')
    if status in (404, 410): raise MediaError('CONTENT_UNAVAILABLE', '目标内容不可用')
    response.raise_for_status()


def page(client, url):
    cached = pixiv_guard.cached_page(client, url)
    if cached is not None: return cached
    for attempt in range(2):
        try:
            response = client.get(url, timeout=(12, 25), stream=True)
            break
        except requests.exceptions.SSLError:
            if attempt >= 1:
                raise
            time.sleep(0.4)
    check_response(response)
    data = bytearray()
    for chunk in response.iter_content(65536):
        data.extend(chunk)
        if len(data) > 12 * 1024 * 1024:
            response.close(); raise MediaError('EXTRACTOR_CHANGED', '页面超过单作品解析限制')
    response._content = bytes(data)
    path = urlsplit(response.url).path.lower()
    if '_$jsvmprt' in response.text and 'byted_acrawler' in response.text:
        raise MediaError('CHALLENGE_REQUIRED', '抖音返回浏览器验证页，请先在平台页面完成验证并更新会话')
    if any(word in path for word in ('/captcha', '/challenge', '/verify')):
        raise MediaError('CHALLENGE_REQUIRED', '请在平台页面完成人工验证')
    if '/login' in path: raise MediaError('AUTH_REQUIRED', '请登录对应平台后重新解析原链接')
    pixiv_guard.cache_page(client, url, response)
    return response


def embedded_json(text, marker):
    match = re.search(marker, text)
    if not match: return None
    start = text.find('{', match.end())
    if start < 0: return None
    try: return json.JSONDecoder().raw_decode(text[start:])[0]
    except ValueError: return None


def embedded_js(text, marker):
    match = re.search(marker, text)
    if not match: return None
    end = text.find('</script>', match.end())
    source = text[match.end():end if end >= 0 else None].strip()
    if len(source) > 4 * 1024 * 1024: raise MediaError('EXTRACTOR_CHANGED', '页面状态超过解析限制')
    from yt_dlp.utils import js_to_json
    try: return json.JSONDecoder().raw_decode(js_to_json(source))[0]
    except (ValueError, TypeError): return None


def find_object(value, identifier, keys):
    if isinstance(value, dict):
        if any(str(value.get(key, '')) == identifier for key in keys): return value
        for child in value.values():
            match = find_object(child, identifier, keys)
            if match is not None: return match
    elif isinstance(value, list):
        for child in value:
            match = find_object(child, identifier, keys)
            if match is not None: return match
    return None


def content_id(url, platform):
    parsed = urlsplit(url)
    path = parsed.path
    if platform == '微博':
        from engine.weibo_images import parse_post_id
        return parse_post_id(url) or ''
    if platform == 'Reddit':
        from engine.reddit_images import parse_post_id
        return parse_post_id(url) or ''
    if platform == 'YouTube':
        from engine.youtube_images import parse_post_id
        return parse_post_id(url) or ''
    if platform == '小黑盒':
        from engine.heybox_images import parse_post_id
        return parse_post_id(url) or ''
    if platform == 'Facebook':
        query = parse_qs(parsed.query)
        for key in ('fbid', 'story_fbid', 'set'):
            val = (query.get(key) or [''])[0].strip()
            if val:
                cleaned = re.sub(r'[^A-Za-z0-9_.-]+', '_', val).strip('_')
                if cleaned:
                    return cleaned
        for pat in (r'/permalink/(\d+)', r'/posts/(pfbid[A-Za-z0-9]+|\d+)', r'/photos/[^/]+/(\d+)',
                    r'/share/p/([A-Za-z0-9_-]+)', r'/share/([A-Za-z0-9_-]+)', r'/(\d{8,})/?$'):
            match = re.search(pat, path)
            if match:
                return match[1]
        return ''
    if platform == '哔哩哔哩':
        match = re.search(r'/(?:opus|dynamic)/(\d+)', path)
        if match:
            return match[1]
        if (parsed.hostname or '').lower() == 't.bilibili.com':
            match = re.search(r'/(\d+)', path)
            if match:
                return match[1]
        return ''
    pattern = {'抖音': r'/(?:share/)?(?:video|note|slides|share_video|shipin)/(\d+)', 'Pixiv': r'/artworks/(\d+)',
               '小红书': r'/(?:explore|discovery/item|item)/([a-zA-Z0-9]+)',
               'X (Twitter)': r'/status/(\d+)', 'Pinterest': r'/pin/(?:[^/]*--)?(\d+)',
               '快手': r'/(?:short-video|photo)/([A-Za-z0-9_-]+)',
               'Instagram': r'/(?:p|reels?|tv)/([A-Za-z0-9_-]+)',
               'TikTok': r'/(?:@[^/]+/|share/)(?:photo|video)/(\d+)(?:/|$)'}.get(platform)
    if not pattern:
        return ''
    match = re.search(pattern, path)
    if match: return match[1]
    if platform == '抖音':
        qs = parse_qs(parsed.query)
        for key in ('modal_id', 'item_ids', 'aweme_id', 'mix_id'):
            vals = qs.get(key)
            if vals and vals[0]:
                return vals[0]
        return ''
    return ''



def resource(url, post_id, platform, width=0, height=0, original=False, identifier=None):
    if not isinstance(url, str) or urlsplit(url).scheme not in ('http', 'https'): return None
    path = urlsplit(url).path
    suffix = path.rsplit('/', 1)[-1].split('!')[0].split('~')[0]
    identity = identifier or hashlib.sha256(suffix.encode()).hexdigest()[:20]
    referer = {'Pixiv': 'https://www.pixiv.net/', '小红书': 'https://www.xiaohongshu.com/',
               '抖音': 'https://www.douyin.com/', 'X (Twitter)': 'https://x.com/', 'Pinterest': 'https://www.pinterest.com/',
               '快手': 'https://www.kuaishou.com/', '哔哩哔哩': 'https://www.bilibili.com/',
               'Instagram': 'https://www.instagram.com/', 'Facebook': 'https://www.facebook.com/',
               '微博': 'https://weibo.com/', 'TikTok': 'https://www.tiktok.com/',
               'Reddit': 'https://www.reddit.com/', 'YouTube': 'https://www.youtube.com/',
               '小黑盒': 'https://www.xiaoheihe.cn/'}[platform]
    return {'id': f'{post_id}:{identity}', 'url': url, 'width': int(width or 0), 'height': int(height or 0),
            'original': bool(original), 'watermark': 'SERVER_ORIGINAL' if original else 'UNCONFIRMED', 'headers': {'Referer': referer}}


def choose_image(image):
    for key in ('original', 'urlOriginal', 'originalUrl', 'original_url'):
        value = image.get(key)
        if isinstance(value, dict): value = value.get('url')
        if isinstance(value, str) and value.startswith(('https://', 'http://')): return value, True
    infos = image.get('infoList') or []
    for item in infos:
        if item.get('imageScene') in ('ORIGINAL', 'WB_ORIGINAL') and item.get('url'): return item['url'], True
    for key in ('urlDefault', 'url', 'urlPre'):
        value = image.get(key)
        if isinstance(value, str) and value.startswith(('https://', 'http://')): return value, False
    urls = image.get('url_list') or image.get('urlList') or []
    return (urls[0], False) if urls else ('', False)


def xhs_original_image_url(image):
    """Request the same note-bound asset without H5 watermark/style processing."""
    def asset(value):
        return value if isinstance(value, str) and len(value) <= 512 and re.fullmatch(
            r'(?:[A-Za-z0-9_-]+/){0,7}[A-Za-z0-9_-]{16,160}', value) else ''
    token = asset(image.get('fileId'))
    if not token:
        sources = [image.get(k) for k in ('url', 'urlDefault', 'urlPre')]
        sources += [item.get('url') for item in image.get('infoList') or [] if isinstance(item, dict)]
        for source in sources:
            if not isinstance(source, str): continue
            try: parts = urlsplit(source)
            except ValueError: continue
            host = (parts.hostname or '').lower()
            if parts.scheme not in ('http', 'https') or parts.username or parts.password: continue
            if host == 'ci.xiaohongshu.com':
                # Already an asset-source URL: keep its exact format and query.
                return source
            if not (host.startswith('sns-webpic-') and host.endswith('.xhscdn.com')): continue
            token = asset(parts.path.rsplit('/', 1)[-1].split('!', 1)[0])
            if token: break
    return f'https://ci.xiaohongshu.com/{token}?imageView2/format/jpg' if token else None


def choose_xhs_image(image):
    source, original = choose_image(image)
    if original:
        clean = xhs_original_image_url({'url': source})
        return (clean, False) if clean and clean != source else (source, True)
    clean = xhs_original_image_url(image)
    if not clean and xhs_styled_preview(source):
        raise MediaError('MEDIA_UNCONFIRMED', '未能从小红书预览地址定位标准图片源，请重新解析')
    return clean or source, False


def xhs_styled_preview(source):
    try:
        parts = urlsplit(source)
        host = (parts.hostname or '').lower()
        return host.startswith('sns-webpic-') and host.endswith('.xhscdn.com') and '!' in parts.path
    except (ValueError, TypeError): return False


def find_douyin_item(value, identifier, depth=0):
    if depth > 25: return None
    if isinstance(value, dict):
        images = value.get('images') or (value.get('image_post_info') or {}).get('images')
        video = value.get('video') or {}
        playable = any(isinstance(address, dict) and address.get('url_list')
                       for key, address in video.items() if key.startswith('play_addr'))
        if str(value.get('aweme_id', value.get('awemeId', ''))) == identifier and (images or playable): return value
        children = value.values()
    elif isinstance(value, list): children = value
    else: return None
    for child in children:
        match = find_douyin_item(child, identifier, depth + 1)
        if match is not None: return match
    return None


_DOUYIN_UNAVAILABLE_REASONS = {
    'status_audit_not_pass', 'status_deleted', 'not_exist', 'delete', 'deleted',
    'status_self_see', 'status_reviewing', 'status_private', 'private', 'filter_delete',
}


def douyin_filter_reason(data, identifier):
    """识别抖音 SSR/detail 中明确标明作品下架、审核未通过或仅自己可见的 filter_list / filter_detail。"""
    if not isinstance(data, dict):
        return ''
    stack = [data]
    visited = 0
    while stack and visited < 512:
        node = stack.pop()
        visited += 1
        if isinstance(node, dict):
            fd = node.get('filter_detail')
            if isinstance(fd, dict):
                aid = str(fd.get('aweme_id') or fd.get('awemeId') or '')
                reason = str(fd.get('filter_reason') or '').strip()
                if reason and (not aid or aid == identifier):
                    return reason
            fl = node.get('filter_list')
            if isinstance(fl, list):
                for entry in fl:
                    if isinstance(entry, dict):
                        aid = str(entry.get('aweme_id') or entry.get('awemeId') or '')
                        reason = str(entry.get('filter_reason') or '').strip()
                        if reason and (not aid or aid == identifier):
                            return reason
            for v in node.values():
                if isinstance(v, (dict, list)):
                    stack.append(v)
        elif isinstance(node, list):
            for v in node:
                if isinstance(v, (dict, list)):
                    stack.append(v)
    return ''


def douyin_page_item(response, identifier):
    if content_id(response.url, '抖音') != identifier:
        raise MediaError('MEDIA_ID_MISMATCH', '抖音跳转到了其他作品')
    data = embedded_js(response.text, r'(?:window\.)?_ROUTER_DATA\s*=')
    if data is None:
        match = re.search(r'<script[^>]+id=["\']RENDER_DATA["\'][^>]*>(.*?)</script>', response.text, re.S)
        if match:
            try: data = json.loads(unquote(html.unescape(match[1])))
            except ValueError: pass
    item = find_douyin_item(data, identifier)
    if item is None:
        reason = douyin_filter_reason(data, identifier)
        if reason in _DOUYIN_UNAVAILABLE_REASONS:
            raise MediaError('CONTENT_UNAVAILABLE', f'该抖音作品不可访问或已下架（{reason}）')
    return item


def douyin_target(client, url):
    client.headers['User-Agent'] = 'Mozilla/5.0 (iPhone; CPU iPhone OS 16_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.6 Mobile/15E148 Safari/604.1'
    client.headers['Referer'] = 'https://www.douyin.com/'
    requested = content_id(url, '抖音')
    # Desktop canonical URLs do not redirect to the public mobile SSR endpoint.
    if requested and (urlsplit(url).hostname or '').endswith('douyin.com'):
        kind = 'note' if '/note/' in url else 'video'
        url = f'https://www.iesdouyin.com/share/{kind}/{requested}/'
    response = page(client, url)
    identifier = content_id(response.url, '抖音')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '分享页未返回目标抖音作品ID')
    if requested and requested != identifier: raise MediaError('MEDIA_ID_MISMATCH', '抖音跳转到了其他作品')
    item = douyin_page_item(response, identifier)
    if item is None:
        # Photo shares may use /video/ in public SSR even when their desktop
        # target is /note/. Inspect one alternate first-party route, same ID.
        alternate = 'video' if '/note/' in response.url else 'note'
        candidate = page(client, f'https://www.iesdouyin.com/share/{alternate}/{identifier}/')
        item = douyin_page_item(candidate, identifier)
        if item is not None: response = candidate
    # A target-specific web detail request can expose additional bitrate renditions.
    # The old feed endpoint returns random recommended posts and is never used.
    try:
        if item and (item.get('images') or (item.get('image_post_info') or {}).get('images')):
            return response.url, identifier, item
        detail = client.get('https://www.douyin.com/aweme/v1/web/aweme/detail/',
                            params={'aid': '6383', 'device_platform': 'webapp', 'aweme_id': identifier},
                            headers={'User-Agent': UA}, timeout=(10, 15))
        if detail.status_code == 200:
            target = find_douyin_item(detail.json().get('aweme_detail'), identifier)
            if target:
                if item and item.get('video'):
                    target.setdefault('video', {}).setdefault('bit_rate', []).extend((item.get('video') or {}).get('bit_rate') or [])
                item = target
    except (requests.RequestException, ValueError): pass
    if item is None: raise MediaError('BROWSER_ASSIST_REQUIRED', '抖音分享页未返回完整详情，正在切换自动页面探测')
    return response.url, identifier, item


def resolve_douyin(client, url):
    canonical, identifier, item = douyin_target(client, url)
    return douyin_images_from_item(item, canonical, identifier)


def douyin_images_from_item(item, canonical, identifier):
    if str(item.get('aweme_id', item.get('awemeId', ''))) != identifier:
        raise MediaError('MEDIA_ID_MISMATCH', '浏览器响应不属于目标抖音作品')
    images = item.get('images') or (item.get('image_post_info') or {}).get('images') or []
    if not images: raise MediaError('NO_MEDIA', '该作品不是可导出的图文内容，请使用视频页')
    resources = [resource(choose_image(image)[0], identifier, '抖音', image.get('width'), image.get('height'),
                          choose_image(image)[1], image.get('uri')) for image in images]
    return canonical, identifier, item.get('desc') or identifier, (item.get('author') or {}).get('nickname') or '', resources


def xhs_target(client, url):
    # Share tokens are served by the mobile content page; desktop navigation may
    # redirect even a public share to /login. This does not bypass login challenges.
    client.headers['User-Agent'] = 'Mozilla/5.0 (iPhone; CPU iPhone OS 16_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.6 Mobile/15E148 Safari/604.1'
    client.headers['Referer'] = 'https://www.xiaohongshu.com/'
    parts = urlsplit(url)
    if parts.path == '/login':
        target = (parse_qs(parts.query).get('redirectPath') or [''])[0]
        if target.startswith('/') and not target.startswith('//'): target = urljoin('https://www.xiaohongshu.com/', target)
        if not (urlsplit(target).hostname or '').endswith('.xiaohongshu.com'): raise MediaError('AUTH_REQUIRED', '登录包装缺少合法笔记地址')
        url = target
    requested_id = content_id(url, '小红书')
    response = page(client, url)
    identifier = content_id(response.url, '小红书')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '分享页未返回目标笔记ID')
    if requested_id and requested_id != identifier: raise MediaError('MEDIA_ID_MISMATCH', '分享页跳转到了其他笔记')
    # Convert JavaScript literals to JSON without evaluation or greedy HTML regex.
    # raw_decode reads one object, leaving following script assignments untouched.
    match = re.search(r'window\.__INITIAL_STATE__\s*=', response.text)
    state = None
    if match:
        from yt_dlp.utils import js_to_json
        end = response.text.find('</script>', match.end())
        payload = response.text[match.end():end if end >= 0 else None].strip()
        if len(payload) <= 4 * 1024 * 1024:
            try: state = json.JSONDecoder().raw_decode(js_to_json(payload))[0]
            except (ValueError, TypeError): pass
    if not isinstance(state, dict): raise MediaError('EXTRACTOR_CHANGED', '未能读取小红书笔记状态')
    detail = ((state or {}).get('note') or {}).get('noteDetailMap', {}).get(identifier) or {}
    legacy = detail.get('note') or detail
    mobile = ((state.get('noteData') or {}).get('data') or {}).get('noteData')
    note = None
    for candidate in (legacy, mobile):
        if not isinstance(candidate, dict) or not candidate: continue
        actual_id = candidate.get('noteId') or candidate.get('note_id')
        if actual_id == identifier or (candidate is legacy and not actual_id):
            note = candidate; break
    if not note: raise MediaError('MEDIA_ID_MISMATCH', '页面未包含目标笔记，拒绝使用推荐内容')
    return response.url, identifier, note


def resolve_xhs(client, url):
    canonical, identifier, note = xhs_target(client, url)
    if note.get('type') == 'video': raise MediaError('NO_MEDIA', '这是视频笔记，图文页不把视频封面当图文')
    resources = []
    for image in note.get('imageList') or []:
        source, original = choose_xhs_image(image)
        selected = resource(source, identifier, '小红书', image.get('width'), image.get('height'), original, image.get('fileId'))
        if selected and not original and (urlsplit(source).hostname or '').lower() == 'ci.xiaohongshu.com':
            selected['watermark'] = 'PLATFORM_SOURCE'
        resources.append(selected)
    # H5 image URLs can be smaller than the upload dimensions in page metadata.
    pending = [r for r in resources if r and not r['original']]
    def confirm(image):
        dimensions = probe_image_dimensions(client, image['url'], image['headers'])
        image['width'], image['height'] = dimensions or (0, 0)
    with ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(confirm, pending[:30]))
    for image in pending[30:]: image['width'] = image['height'] = 0
    return canonical, identifier, note.get('title') or note.get('desc') or identifier, (note.get('user') or {}).get('nickname') or '', resources


def image_dimensions(data):
    if data.startswith(b'\x89PNG\r\n\x1a\n') and len(data) >= 24:
        return int.from_bytes(data[16:20], 'big'), int.from_bytes(data[20:24], 'big')
    if data[:6] in (b'GIF87a', b'GIF89a') and len(data) >= 10:
        return int.from_bytes(data[6:8], 'little'), int.from_bytes(data[8:10], 'little')
    if data[:4] == b'RIFF' and data[8:12] == b'WEBP':
        if data[12:16] == b'VP8X' and len(data) >= 30:
            return 1 + int.from_bytes(data[24:27], 'little'), 1 + int.from_bytes(data[27:30], 'little')
        if data[12:16] == b'VP8 ' and len(data) >= 30 and data[23:26] == b'\x9d\x01\x2a':
            return int.from_bytes(data[26:28], 'little') & 0x3fff, int.from_bytes(data[28:30], 'little') & 0x3fff
        if data[12:16] == b'VP8L' and len(data) >= 25 and data[20] == 0x2f:
            bits = int.from_bytes(data[21:25], 'little')
            return (bits & 0x3fff) + 1, ((bits >> 14) & 0x3fff) + 1
    if data[:2] == b'\xff\xd8':
        at = 2
        while at + 4 <= len(data):
            if data[at] != 0xff: return None
            while at < len(data) and data[at] == 0xff: at += 1
            if at >= len(data): return None
            marker = data[at]; at += 1
            if marker in (0xd8, 0xd9) or 0xd0 <= marker <= 0xd7: continue
            if at + 2 > len(data): return None
            size = int.from_bytes(data[at:at+2], 'big')
            if size < 2 or at + size > len(data): return None
            if marker in (0xc0,0xc1,0xc2,0xc3,0xc5,0xc6,0xc7,0xc9,0xca,0xcb,0xcd,0xce,0xcf) and size >= 7:
                return int.from_bytes(data[at+5:at+7], 'big'), int.from_bytes(data[at+3:at+5], 'big')
            at += size
    return None


def probe_image_dimensions(client, url, headers):
    # Isolated per-worker sessions avoid sharing mutable cookie state.
    with requests.Session() as probe:
        probe.trust_env = client.trust_env
        probe.headers.update(client.headers); probe.proxies.update(client.proxies)
        probe.cookies.update(client.cookies)
        try:
            with probe.get(url, headers={**headers, 'Range': 'bytes=0-65535', 'Accept-Encoding': 'identity'},
                           timeout=(4, 5), stream=True) as response:
                if response.status_code not in (200, 206): return None
                dimensions = image_dimensions(response.raw.read(65536, decode_content=True))
                return dimensions if dimensions and all(0 < n <= 100000 for n in dimensions) else None
        except (requests.RequestException, Urllib3HttpError, OSError, ValueError): return None


def mp4_dimensions(data):
    def children(start, end):
        offset = start
        while offset + 8 <= end:
            size = int.from_bytes(data[offset:offset + 4], 'big')
            if size < 8 or size > end - offset: return None
            limit = offset + size; kind = data[offset + 4:offset + 8]
            if kind in (b'moov', b'trak'):
                value = children(offset + 8, limit)
                if value: return value
            elif kind == b'tkhd' and size >= 92:
                w = int.from_bytes(data[limit - 8:limit - 4], 'big') >> 16
                h = int.from_bytes(data[limit - 4:limit], 'big') >> 16
                if 0 < w <= 32768 and 0 < h <= 32768: return w, h
            offset = limit
    position = 4
    while True:
        position = data.find(b'moov', position)
        if position < 0: return None
        start = position - 4; size = int.from_bytes(data[start:position], 'big')
        if size >= 8 and start + size <= len(data):
            value = children(start, start + size)
            if value: return value
        position += 4


def sparse_mp4_dimensions(read_at):
    visited = 0
    def walk(offset, limit=None, depth=0):
        nonlocal visited
        if depth > 3: return None
        while visited < 128 and (limit is None or offset <= limit - 8):
            visited += 1
            header = read_at(offset, 16)
            if header is None or len(header) != 16: return None
            size, kind = int.from_bytes(header[:4], 'big'), header[4:8]
            header_size = 16 if size == 1 else 8
            if size == 1: size = int.from_bytes(header[8:16], 'big')
            if size == 0: size = limit - offset if limit is not None else 0
            end = offset + size
            if size < header_size or end > 2**63 - 1 or (limit is not None and end > limit): return None
            if kind in (b'moov', b'trak'):
                found = walk(offset + header_size, end, depth + 1)
                if found: return found
            elif kind == b'tkhd':
                version = read_at(offset + header_size, 1)
                minimum = {b'\0': 84, b'\1': 96}.get(version)
                if minimum is not None and size - header_size >= minimum:
                    fields = read_at(end - 8, 8)
                    if fields is None: return None
                    width = int.from_bytes(fields[:4], 'big') >> 16
                    height = int.from_bytes(fields[4:], 'big') >> 16
                    if 0 < width <= 32768 and 0 < height <= 32768: return width, height
            offset = end
        return None
    return walk(0)


def probe_original_mp4_info(client, url):
    """快速探测 MP4 真实宽高与精确字节大小（128KB 首块、低延迟上限）。"""
    deadline, blocks, total, requests_made = time.monotonic() + 4.5, {}, None, 0
    chunk_size = 131072
    with requests.Session() as probe:
        probe.headers.update({k: v for k, v in client.headers.items() if k.lower() not in ('cookie', 'authorization')})
        probe.proxies.update(client.proxies)
        probe.verify, probe.trust_env = client.verify, client.trust_env
        def block(start, retry=True):
            nonlocal total, requests_made
            if len(blocks) >= 5 or start < 0 or (total is not None and start >= total): return None
            remaining = deadline - time.monotonic()
            if remaining <= 0 or requests_made >= 6: return None
            requests_made += 1
            try:
                with probe.get(url, headers={'Range': f'bytes={start}-{start + chunk_size - 1}', 'Accept-Encoding': 'identity'},
                               stream=True, timeout=(min(2.5, remaining), min(2.5, remaining))) as response:
                    # One transient retry within the same deadline and request budget.
                    if retry and response.status_code in (502, 503, 504) and not response.headers.get('Retry-After'):
                        response.close()
                        return block(start, retry=False)
                    if response.status_code == 206:
                        match = re.fullmatch(r'bytes (\d+)-(\d+)/(\d+|\*)', response.headers.get('Content-Range', ''))
                        if not match: return None
                        a, b = int(match[1]), int(match[2])
                        length = int(match[3]) if match[3] != '*' else None
                        if a != start or b < a or b - a >= chunk_size or (length is not None and (b >= length or total not in (None, length))): return None
                        if length is not None: total = length
                    elif response.status_code == 200 and start == 0:
                        length = response.headers.get('Content-Length', '')
                        if length.isdigit(): total = int(length)
                    else: return None
                    data = response.raw.read(chunk_size, decode_content=False)
                    if not data: return None
                    blocks[start] = data
                    return data
            except (requests.Timeout, requests.ConnectionError):
                return block(start, retry=False) if retry else None
            except (requests.RequestException, Urllib3HttpError, OSError):
                return None
        def read_at(offset, count):
            if offset < 0 or not 1 <= count <= 16: return None
            output = bytearray()
            while len(output) < count:
                at = offset + len(output)
                cached = next(((a, data) for a, data in blocks.items() if a <= at < a + len(data)), None)
                start, data = cached if cached else (at, block(at))
                if not data: return None
                size = min(count - len(output), len(data) - (at - start))
                if size <= 0: return None
                output.extend(data[at - start:at - start + size])
            return bytes(output)
        dims = sparse_mp4_dimensions(read_at)
        return {'width': dims[0] if dims else 0, 'height': dims[1] if dims else 0, 'sizeBytes': total}


def probe_original_mp4(client, url):
    info = probe_original_mp4_info(client, url)
    return (info['width'], info['height']) if info['width'] and info['height'] else None


def xhs_video_formats(note, client=None):
    if note.get('type') == 'normal': raise MediaError('NO_MEDIA', '这是图文笔记，请使用图文下载页')
    video = note.get('video') or {}; streams = (video.get('media') or {}).get('stream') or {}
    formats = []
    for codec, entries in streams.items():
        for entry in entries if isinstance(entries, list) else [entries] if isinstance(entries, dict) else []:
            for source in [entry.get('masterUrl')] + (entry.get('backupUrls') or []):
                if not isinstance(source, str) or urlsplit(source).scheme not in ('http', 'https'): continue
                formats.append(dict(format_id=source, url=source, width=int(entry.get('width') or 0), height=int(entry.get('height') or 0),
                                    vcodec=codec, acodec='unknown', fps=int(entry.get('fps') or 0), note=entry.get('qualityType') or codec))
    origin = (video.get('consumer') or {}).get('originVideoKey') or ''
    if client is not None and re.fullmatch(r'[a-zA-Z0-9_/-]+(?:\.[a-zA-Z0-9]+)?', origin) and '..' not in origin:
        source = 'https://sns-video-bd.xhscdn.com/' + origin
        dimensions = probe_original_mp4(client, source)
        if dimensions:
            formats.append(dict(format_id=source, url=source, width=dimensions[0], height=dimensions[1], fps=0,
                                vcodec='unknown', acodec='unknown', note='平台原始视频源 · 已探测尺寸'))
        else:
            formats.append(dict(format_id=source, url=source, width=0, height=0, fps=0, vcodec='unknown',
                                acodec='unknown', format_note='原始源（尺寸待确认）'))
    return formats


def resolve_pixiv(client, url):
    identifier = content_id(url, 'Pixiv')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '需要单个Pixiv作品链接')
    client.headers['Referer'] = f'https://www.pixiv.net/artworks/{identifier}'
    detail = page(client, f'https://www.pixiv.net/ajax/illust/{identifier}').json()
    if detail.get('error'): raise MediaError('CONTENT_UNAVAILABLE', 'Pixiv作品当前不可访问，请验证会话和作品权限')
    data = detail.get('body') or {}
    if str(data.get('id')) != identifier: raise MediaError('MEDIA_ID_MISMATCH', 'Pixiv响应作品ID不匹配')
    if data.get('illustType') == 2: raise MediaError('NO_MEDIA', '这是Ugoira动图，请使用视频页')
    reply = page(client, f'https://www.pixiv.net/ajax/illust/{identifier}/pages').json()
    if reply.get('error'): raise MediaError('AUTH_REQUIRED', '当前会话无法取得原图列表')
    pages = reply.get('body') or []
    resources = [resource((image.get('urls') or {}).get('original'), identifier, 'Pixiv', image.get('width'), image.get('height'), True, f'p{index}') for index, image in enumerate(pages)]
    for item, image in zip(resources, pages):
        if item: item['previewUrl'] = (image.get('urls') or {}).get('small') or (image.get('urls') or {}).get('regular') or ''
    return url, identifier, data.get('title') or identifier, data.get('userName') or '', resources


def kuaishou_cache_photo_id(key):
    # This is the platform's serialized SSR cache key, not executable JavaScript.
    unescaped = re.sub(r'\\u([0-9a-fA-F]{4})', lambda m: chr(int(m[1], 16)), key)
    decoded = ''.join(chr(ord(c) - 1) for c in unescaped if ord(c) > 0)
    value = re.search(r'(?:^|-)photoId-tusjoh\.([^-]+)', decoded)
    return ''.join(chr(ord(c) - 1) for c in value[1]) if value else ''


def kuaishou_atlas(text, url):
    identifier = content_id(url, '快手')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '快手分享页缺少作品ID')
    data = embedded_js(text, r'(?:window\.)?INIT_STATE\s*=') or {}
    numeric = (parse_qs(urlsplit(url).query).get('shareObjectId') or [''])[0]
    for key, value in data.items():
        if not isinstance(value, dict) or not isinstance(value.get('photo'), dict): continue
        photo, atlas = value['photo'], value.get('atlas') or {}
        eid = kuaishou_cache_photo_id(key)
        if eid != identifier: continue
        if numeric and str(photo.get('photoId')) != numeric:
            raise MediaError('MEDIA_ID_MISMATCH', '快手图文响应与分享作品ID不一致')
        resources = []
        cdns = [i.get('cdn', '') for i in atlas.get('cdnList') or []] + (atlas.get('cdn') or [])
        host = next((h for h in cdns if re.fullmatch(r'[a-zA-Z0-9.-]+', h) and h.endswith(('.yximgs.com', '.kwaicdn.com', '.kwimgs.com'))), '')
        for index, source in enumerate(atlas.get('list') or []):
            if not isinstance(source, str): continue
            if source.startswith('/') and host: source = 'https://' + host + source
            size = (atlas.get('size') or [])[index] if index < len(atlas.get('size') or []) else {}
            resources.append(resource(source, identifier, '快手', size.get('w'), size.get('h'), True, f'p{index}'))
        if not resources: raise MediaError('NO_MEDIA', '目标快手作品没有图集，请使用视频下载')
        return url, identifier, photo.get('caption') or identifier, photo.get('userName') or '', resources
    raise MediaError('BROWSER_ASSIST_REQUIRED', '快手静态页未返回目标图集详情，正在切换自动页面探测')


def resolve_kuaishou_images(client, url):
    requested = content_id(url, '快手')
    if requested and not (urlsplit(url).hostname or '').endswith('chenzhongtech.com'):
        url = f'https://www.kuaishou.com/fw/photo/{requested}'
    response = page(client, url)
    host = urlsplit(response.url).hostname or ''
    if not any(host == d or host.endswith('.' + d) for d in DOMAINS['快手']):
        raise MediaError('MEDIA_ID_MISMATCH', '快手分享链接跳转到了非平台页面')
    actual = content_id(response.url, '快手')
    if requested and actual != requested: raise MediaError('MEDIA_ID_MISMATCH', '快手分享页跳转到了其他作品')
    return kuaishou_atlas(response.text, response.url)


def bilibili_dynamic_images(data, identifier, url):
    if data.get('code') != 0:
        code = 'AUTH_REQUIRED' if data.get('code') in (-101, -403) else 'CONTENT_UNAVAILABLE'
        raise MediaError(code, 'B站动态暂不可访问，请确认链接及会话权限')
    item = (data.get('data') or {}).get('item') or {}
    if str(item.get('id_str')) != identifier: raise MediaError('MEDIA_ID_MISMATCH', 'B站动态ID不匹配')
    modules = item.get('modules') or {}
    dynamic = modules.get('module_dynamic') or {}
    major = dynamic.get('major') or {}
    # Never pull forwarded originals, recommendations, avatars or video covers.
    if item.get('type') == 'DYNAMIC_TYPE_FORWARD': raise MediaError('NO_MEDIA', '转发动态请使用原动态链接')
    pictures = (major.get('draw') or {}).get('items') or (major.get('opus') or {}).get('pics') or []
    resources = [resource(p.get('src') or p.get('url'), identifier, '哔哩哔哩', p.get('width'), p.get('height'), True, f'p{i}') for i, p in enumerate(pictures)]
    title = ((dynamic.get('desc') or {}).get('text') or ((major.get('opus') or {}).get('summary') or {}).get('text') or f'B站动态 {identifier}')
    return url, identifier, title, (modules.get('module_author') or {}).get('name') or '', resources


def resolve_bilibili_images(client, url):
    response = page(client, url) if is_bilibili_short_host(urlsplit(url).hostname) else None
    canonical = response.url if response is not None else url
    identifier = content_id(canonical, '哔哩哔哩')
    if not identifier: raise MediaError('NO_MEDIA', '需要B站单条动态或opus图文链接')
    client.headers['Referer'] = 'https://www.bilibili.com/'
    data = page(client, f'https://api.bilibili.com/x/polymer/web-dynamic/v1/detail?id={identifier}').json()
    values = bilibili_dynamic_images(data, identifier, canonical)
    if not any(values[-1]):
        response = page(client, f'https://www.bilibili.com/opus/{identifier}')
        state = embedded_js(response.text, r'(?:window\.)?__INITIAL_STATE__\s*=')
        if not isinstance(state, dict): raise MediaError('EXTRACTOR_CHANGED', 'B站未返回可识别的图文正文')
        return bilibili_opus_images(state, identifier, canonical)
    return values


def bilibili_opus_images(state, identifier, url):
    detail = state.get('detail') or {}
    if str(state.get('id')) != identifier or str(detail.get('id_str')) != identifier:
        raise MediaError('MEDIA_ID_MISMATCH', 'B站opus正文与目标动态ID不一致')
    resources = []; title = (detail.get('basic') or {}).get('title') or identifier; author = ''
    for module in detail.get('modules') or []:
        if module.get('module_blocked') or module.get('module_paywall'):
            raise MediaError('ACCESS_DENIED', '该B站图文要求对应账户权限，未取得完整正文')
        author = (module.get('module_author') or {}).get('name') or author
        for paragraph in (module.get('module_content') or {}).get('paragraphs') or []:
            for image in (paragraph.get('pic') or {}).get('pics') or []:
                resources.append(resource(image.get('url'), identifier, '哔哩哔哩', image.get('width'), image.get('height'), True, f'p{len(resources)}'))
    return url, identifier, title, author, resources


def ydl_options(cookie_file, proxy):
    import os
    options = {'quiet': True, 'no_warnings': False, 'socket_timeout': 20, 'extractor_retries': 1}
    if cookie_file: options['cookiefile'] = cookie_file
    if proxy: options['proxy'] = proxy
    qjs = os.environ.get('OMNI_QJS_PATH', '').strip()
    if qjs and os.path.isfile(qjs):
        options['js_runtimes'] = {'quickjs': {'path': qjs}}
    return options


def twitter_status(url, cookie_file=None, proxy='', public_only=False):
    import yt_dlp
    identifier = content_id(url, 'X (Twitter)')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '需要单条X帖子链接')
    hard_stop_words = (
        'private', 'protected', 'suspended', 'login required', 'not authorized',
        'could not authenticate', '[rate_limited]', '[auth_required]', '[challenge_required]',
        '429', 'rate limit', 'certificate_verify_failed', 'certificate verify failed',
    )
    def verify_status_id(status):
        actual = str((status.get('id_str') or status.get('id')) or '').strip() if isinstance(status, dict) else ''
        if actual.isascii() and actual.isdigit():
            if actual != identifier:
                raise MediaError('MEDIA_ID_MISMATCH', '接口明确返回其他帖子，已拒绝使用')
            return True
        return False

    if not public_only:
        with yt_dlp.YoutubeDL(ydl_options(cookie_file, proxy)) as engine:
            extractor = engine.get_info_extractor('Twitter')
            extractor.initialize()
            status = extractor._extract_status(identifier)
            if verify_status_id(status):
                return status, 'graphql', identifier
            raise MediaError('MEDIA_UNCONFIRMED', 'X 接口未返回可确认的帖子ID，请重试或验证会话')

    # Public, cookie-free Guest GraphQL endpoint. syndication.twimg.com now returns
    # HTTP 403 globally, so real yt-dlp extractors must avoid poisoning the X guard.
    public_options = dict(ydl_options(None, proxy), socket_timeout=12, extractor_retries=0)
    with yt_dlp.YoutubeDL(public_options) as engine:
        extractor = engine.get_info_extractor('Twitter')
        if hasattr(extractor, 'initialize') and hasattr(extractor, '_extract_status'):
            extractor.initialize()
            for attempt in range(2):
                try:
                    status = extractor._extract_status(identifier)
                except MediaError:
                    raise
                except Exception as error:
                    message = str(error).lower()
                    denied = (any(word in message for word in hard_stop_words)
                              or bool(re.search(r'\b(?:401|403|404)\b', message)))
                    transient = not denied and any(word in message for word in (
                        'unexpected_eof', 'unexpected eof', 'eof occurred', 'connection reset',
                        'connection aborted', 'remote end closed', 'server disconnected', 'timed out', 'timeout'))
                    if not transient: raise
                    if attempt:
                        raise MediaError('NETWORK_ERROR', 'X公开媒体接口连接连续中断，请检查代理节点到 x.com 的连接后重试') from None
                    time.sleep(.4)
                    continue
                if verify_status_id(status):
                    status['_omni_media'] = (status.get('extended_entities') or {}).get('media') or []
                    return status, 'public_graphql', identifier
                if attempt:
                    raise MediaError('MEDIA_UNCONFIRMED', '官方公开接口未返回可确认的帖子ID，请重试或验证会话')
                time.sleep(.4)
        token = extractor._generate_syndication_token(identifier)
        for attempt in range(2):
            headers = {'User-Agent': 'Googlebot'}
            if attempt: headers['Cache-Control'] = 'no-cache'
            try:
                status = extractor._download_json('https://cdn.syndication.twimg.com/tweet-result', identifier,
                    headers=headers, query={'id': identifier, 'token': token})
            except Exception as error:
                message = str(error).lower()
                denied = ('certificate_verify_failed' in message or 'certificate verify failed' in message
                          or re.search(r'\b(?:401|403|404|429)\b', message))
                transient = not denied and any(word in message for word in (
                    'unexpected_eof', 'unexpected eof', 'eof occurred', 'connection reset',
                    'connection aborted', 'remote end closed', 'server disconnected', 'timed out', 'timeout'))
                if not transient: raise
                if attempt:
                    raise MediaError('NETWORK_ERROR', 'X公开媒体接口连接连续中断，请检查代理节点到 cdn.syndication.twimg.com 的连接后重试') from None
                time.sleep(.4)
                continue
            if verify_status_id(status):
                break
            if attempt:
                raise MediaError('MEDIA_UNCONFIRMED', '官方公开接口未返回可确认的帖子ID，请重试或验证会话')
    status['_omni_media'] = status.get('mediaDetails') or []
    return status, 'public_syndication', identifier


def resolve_twitter_images(url, cookie_file, proxy):
    status, route, identifier = twitter_status(url, cookie_file, proxy)
    media = status.get('_omni_media') or (status.get('extended_entities') or {}).get('media') or []
    resources = []
    for item in media:
        if item.get('type') != 'photo': continue
        source = item.get('media_url_https') or item.get('media_url')
        if not source: continue
        parts = urlsplit(source)
        query = parse_qs(parts.query); query['name'] = ['orig']
        source = urlunsplit(parts._replace(query=urlencode(query, doseq=True)))
        size = item.get('original_info') or {}
        resources.append(resource(source, identifier, 'X (Twitter)', size.get('width'), size.get('height'), True, str(item.get('id_str') or item.get('media_key') or parts.path)))
    if not resources: raise MediaError('NO_MEDIA', '目标帖子没有自己的图片；视频和引用帖不作为图片替代')
    return url, identifier, status.get('full_text') or status.get('text') or identifier, (status.get('user') or {}).get('name') or '', resources, route


def x_profile_handle(url):
    try:
        parts = urlsplit(url)
        port = parts.port
    except ValueError: return ''
    if parts.scheme not in ('https', 'http') or parts.hostname not in ('x.com', 'www.x.com', 'mobile.x.com', 'twitter.com', 'www.twitter.com', 'mobile.twitter.com') or parts.username or port:
        return ''
    match = re.fullmatch(r'/([A-Za-z0-9_]{1,15})(?:/media)?/?', parts.path)
    reserved = {'home', 'explore', 'search', 'settings', 'messages', 'notifications', 'i', 'intent', 'share', 'login', 'logout', 'signup', 'tos', 'privacy', 'compose', 'account'}
    return match[1] if match and match[1].lower() not in reserved else ''


def x_profile_page(data, handle, user_id, cursor=''):
    """Read only the requested user's timeline slots, never recurse into quotes/cards."""
    result = ((data.get('data') or {}).get('user') or {}).get('result') or {}
    if result.get('rest_id') and result['rest_id'] != user_id:
        raise MediaError('MEDIA_ID_MISMATCH', '主页响应返回了其他用户')
    if result.get('__typename') in ('UserUnavailable', 'UserTombstone'):
        raise MediaError('ACCESS_DENIED', '当前会话无法访问该博主主页')
    timeline = (result.get('timeline') or result.get('timeline_v2') or {}).get('timeline') or {}
    instructions = timeline.get('instructions')
    if not isinstance(instructions, list) or not instructions:
        raise MediaError('EXTRACTOR_CHANGED', '主页未返回可确认的时间线，未标记为解析完成')
    entries = []; ended = False; recognized = False; page_entries = False
    for instruction in instructions:
        kind = instruction.get('type')
        if kind == 'TimelineTerminateTimeline' and instruction.get('direction') == 'Bottom': ended = True
        if kind in ('TimelineAddEntries', 'TimelineAddToModule'):
            values = instruction.get('entries' if kind == 'TimelineAddEntries' else 'moduleItems')
            if not isinstance(values, list): raise MediaError('EXTRACTOR_CHANGED', '主页分页缺少有效条目列表')
            entries.extend(values); recognized = True; page_entries = True
        elif kind in ('TimelinePinEntry', 'TimelineReplaceEntry'):
            entries.append(instruction.get('entry') or {}); recognized = True
    if not recognized and not ended:
        raise MediaError('EXTRACTOR_CHANGED', '主页时间线结构无法识别')
    resources = []; seen = set(); next_cursor = ''
    slots = list(entries)
    for entry in slots:
        content = entry.get('content') or entry.get('item') or {}
        if content.get('cursorType') == 'Bottom' or entry.get('entryId', '').startswith('cursor-bottom-'):
            next_cursor = content.get('value') or ''; continue
        if content.get('promotedMetadata'): continue
        # Media grids wrap individual tweets in one timeline module.
        slots.extend(content.get('items') or [])
        item = content.get('itemContent') or {}
        if item.get('promotedMetadata'): continue
        tweet = (item.get('tweet_results') or {}).get('result') or {}
        if tweet.get('__typename') == 'TweetWithVisibilityResults': tweet = tweet.get('tweet') or {}
        legacy = tweet.get('legacy') or {}
        identifier = tweet.get('rest_id') or legacy.get('id_str') or ''
        if not re.fullmatch(r'[0-9]+', identifier): continue
        if legacy.get('id_str') and legacy['id_str'] != identifier:
            raise MediaError('MEDIA_ID_MISMATCH', '帖子身份字段相互冲突')
        owner = ((tweet.get('core') or {}).get('user_results') or {}).get('result') or {}
        owner_id = owner.get('rest_id') or ''
        legacy_id = legacy.get('user_id_str') or ''
        if not (owner_id or legacy_id) or any(value and value != user_id for value in (owner_id, legacy_id)): continue
        if legacy.get('retweeted_status_id_str') or legacy.get('retweeted_status_result'): continue
        for photo in (legacy.get('extended_entities') or {}).get('media') or []:
            if photo.get('type') != 'photo': continue
            if photo.get('source_status_id_str') and photo['source_status_id_str'] != identifier: continue
            source = photo.get('media_url_https') or ''
            parts = urlsplit(source)
            if parts.scheme != 'https' or parts.hostname != 'pbs.twimg.com' or not parts.path.startswith('/media/') or parts.username or parts.port: continue
            base, dot, extension = parts.path.rpartition('.')
            if dot and extension.lower() in ('jpg', 'jpeg', 'png', 'webp'):
                source = urlunsplit(('https', 'pbs.twimg.com', base, urlencode({'format': extension.lower(), 'name': 'orig'}), ''))
            else:
                fmt = (parse_qs(parts.query).get('format') or ['jpg'])[0]
                if fmt not in ('jpg', 'jpeg', 'png', 'webp'): continue
                source = urlunsplit(('https', 'pbs.twimg.com', parts.path, urlencode({'format': fmt, 'name': 'orig'}), ''))
            if source in seen: continue
            seen.add(source)
            size = photo.get('original_info') or {}
            value = resource(source, identifier, 'X (Twitter)', size.get('width'), size.get('height'), True,
                             str(photo.get('id_str') or photo.get('media_key') or parts.path))
            resources.append(value)
    if next_cursor and next_cursor == cursor and not ended:
        raise MediaError('MEDIA_UNCONFIRMED', '主页分页游标未前进，请稍后继续解析')
    if not next_cursor and not ended and not page_entries:
        raise MediaError('MEDIA_UNCONFIRMED', '主页未确认末页，请稍后继续解析')
    return {'platform': 'X (Twitter)', 'url': f'https://x.com/{handle}', 'contentId': f'x-profile-{user_id}',
            'title': f'@{handle} 的图片', 'author': handle, 'resources': resources, 'route': 'x_profile',
            'profileUserId': user_id, 'profileCursor': '' if ended else next_cursor,
            'profileComplete': ended or not next_cursor}


def resolve_x_profile_page(url, cookie_file=None, proxy='', cursor='', expected_user=''):
    handle = x_profile_handle(url)
    if not handle: raise MediaError('NO_MEDIA', '请输入有效的 X 博主主页链接')
    if len(cursor) > 4096 or (expected_user and not re.fullmatch(r'[0-9]+', expected_user)):
        raise MediaError('MEDIA_ID_MISMATCH', '主页分页参数无效')
    from gallery_dl import config, extractor, exception
    config.clear()
    config.set(('cache',), 'file', ':memory:')
    cookies = {}
    if cookie_file:
        try:
            client = session(cookie_file)
            try:
                # The adapter addresses .x.com. Normalize only this platform's
                # root login cookies; never import credentials for other hosts.
                for domain in ('twitter.com', 'x.com'):
                    for row in client.cookies:
                        if row.domain.lstrip('.') == domain and row.path == '/' and row.name in ('auth_token', 'ct0'):
                            cookies[row.name] = row.value
            finally: client.close()
        except Exception as error:
            raise MediaError('COOKIE_INVALID', 'X 会话文件无法读取，请重新导入') from error
        if not cookies.get('auth_token'):
            raise MediaError('AUTH_REQUIRED', '已导入的 X Cookie 未包含有效登录会话，请重新导入')
    options = {'cookies': cookies, 'cookies-update': False, 'proxy': proxy or None,
               'timeout': 20, 'retries': 0, 'ratelimit': 'abort', 'input': False,
               'videos': False, 'previews': False, 'cards': False, 'articles': False,
               'retweets': False, 'quoted': False, 'ads': False, 'limit': 50}
    for key, value in options.items(): config.set(('extractor', 'twitter'), key, value)
    engine = extractor.find(f'https://x.com/{handle}/media?filter=photos')
    calls = 0
    try:
        engine.initialize()
        type(engine.api).client_transaction = None
        request = engine.request
        def bounded_request(*args, **kwargs):
            nonlocal calls
            calls += 1
            if calls > 8: raise MediaError('NETWORK_ERROR', '主页单页请求预算已用尽，请重试')
            response = request(*args, **kwargs)
            if response.status_code in (404, 410) and '/graphql/' in str(args[0] if args else kwargs.get('url', '')):
                if not engine.cookies.get('auth_token', domain='.x.com'):
                    raise MediaError('AUTH_REQUIRED', 'X 主页分页需要有效会话，请在设置—账号中导入 X Cookie 后重试')
                raise MediaError('EXTRACTOR_CHANGED', 'X 主页接口暂不可用，未将本次解析标记为完成')
            check_response(response)
            if len(response.content) > 12 * 1024 * 1024: raise MediaError('EXTRACTOR_CHANGED', '主页单页响应过大')
            return response
        engine.request = bounded_request
        # Subsequent pages belong to the numeric user verified on the first page.
        # x_profile_page checks both the timeline and the owner of each post.
        if cursor and expected_user:
            identifier = expected_user
        else:
            user = engine.api.user_by_screen_name(handle)
            if user.get('__typename') in ('UserUnavailable', 'UserTombstone'):
                raise MediaError('CONTENT_UNAVAILABLE', '该 X 主页已不可用或当前会话无权访问')
            identifier = user.get('rest_id') or ''
            actual = (user.get('core') or {}).get('screen_name') or (user.get('legacy') or {}).get('screen_name') or ''
            if not re.fullmatch(r'[0-9]+', identifier) or actual.lower() != handle.lower() or (expected_user and identifier != expected_user):
                raise MediaError('MEDIA_ID_MISMATCH', '主页用户与请求博主不一致，请重新解析')
        engine.api._user_id = lambda value: identifier
        # Use the pinned adapter's operation/features and transaction signing,
        # but own one-page parsing and completion semantics in this application.
        def one_page(endpoint, variables, **kwargs):
            if cursor: variables['cursor'] = cursor
            params = {'variables': json.dumps(variables), 'features': json.dumps(engine.api.features_pagination),
                      'fieldToggles': json.dumps(engine.api.field_toggles)}
            return engine.api._call(endpoint, params)
        engine.api._pagination_tweets = one_page
        return x_profile_page(engine.api.user_media_photos(handle), handle, identifier, cursor)
    except MediaError: raise
    except (exception.AuthRequired, exception.AuthenticationError, exception.AuthorizationError) as error:
        raise MediaError('AUTH_REQUIRED', 'X 主页分页需要有效会话，请在设置—账号中导入 X Cookie 后重试') from error
    except Exception as error:
        text = str(error).lower()
        if isinstance(error,x_guard.GuardError): raise MediaError(error.code,str(error)) from error
        if any(word in text for word in ('rate limit', '429')): code = 'RATE_LIMITED'
        elif any(word in text for word in ('login', 'authenticat', 'not authorized', '403', '401')): code = 'AUTH_REQUIRED'
        elif isinstance(error, requests.RequestException): code = 'NETWORK_ERROR'
        else: code = 'EXTRACTOR_CHANGED'
        raise MediaError(code, 'X 主页暂时无法读取，请检查会话与网络后继续解析') from error
    finally:
        if engine.session: engine.session.close()


def _pinterest_has_video(data):
    """同时检测普通 video_list 与 Idea/Story Pin 内的嵌套视频块，避免漏抓视频并误返回封面。"""
    if (data.get('videos') or {}).get('video_list'):
        return True
    for page_data in (data.get('story_pin_data') or {}).get('pages') or []:
        if (page_data.get('video') or {}).get('video_list'):
            return True
        if any((block.get('video') or {}).get('video_list') for block in page_data.get('blocks') or []):
            return True
    return False


def resolve_pinterest(url, cookie_file, proxy):
    import yt_dlp
    client = session(cookie_file, proxy)
    response = page(client, url)
    identifier = content_id(response.url, 'Pinterest')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '短链接未定位到单个Pin')
    with yt_dlp.YoutubeDL(ydl_options(cookie_file, proxy)) as engine:
        extractor = engine.get_info_extractor('Pinterest')
        data = extractor._call_api('Pin', identifier, {'id': identifier, 'field_set_key': 'detailed'}).get('data') or {}
    if str(data.get('id')) != identifier: raise MediaError('MEDIA_ID_MISMATCH', 'Pin响应ID不匹配')
    if _pinterest_has_video(data): raise MediaError('NO_MEDIA', '这是视频Pin，请使用视频页')
    image = (data.get('images') or {}).get('orig') or {}
    resources = [resource(image.get('url'), identifier, 'Pinterest', image.get('width'), image.get('height'), True, 'original')]
    return response.url, identifier, data.get('title') or data.get('grid_title') or identifier, (data.get('closeup_attribution') or {}).get('full_name') or '', resources


_META_DOC_HEADERS = {
    'Accept': 'text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8',
    'Accept-Language': 'en-US,en;q=0.9',
    'Sec-Fetch-Dest': 'document',
    'Sec-Fetch-Mode': 'navigate',
    'Sec-Fetch-Site': 'none',
    'Upgrade-Insecure-Requests': '1',
}


def _meta_html_page(client, url, site_label):
    """请求 Instagram/Facebook 页面 HTML，保留体积上限、防登录墙与验证检测。"""
    response = client.get(url, headers=_META_DOC_HEADERS, timeout=(12, 25), stream=True, allow_redirects=True)
    check_response(response)
    data = bytearray()
    for chunk in response.iter_content(65536):
        data.extend(chunk)
        if len(data) > 16 * 1024 * 1024:
            response.close()
            raise MediaError('EXTRACTOR_CHANGED', f'{site_label} 页面超过单作品解析上限')
    response._content = bytes(data)
    parts = urlsplit(response.url)
    path = parts.path.lower()
    if any(word in path for word in ('/captcha', '/challenge', '/verify')):
        raise MediaError('CHALLENGE_REQUIRED', f'{site_label} 触发安全验证，请在浏览器完成验证后导出会话重试')
    if path.startswith('/login') or path.startswith('/accounts/login'):
        raise MediaError('AUTH_REQUIRED', f'{site_label} 需要登录后查看该内容，请在「设置 → 账号」登录或导入 Cookie')
    return response


def _extract_json_scripts(html_text):
    """提取页面内嵌的 application/json 数据块。"""
    blocks = []
    for match in re.finditer(r'<script[^>]*type=["\']application/json["\'][^>]*>(.*?)</script>', html_text, re.S | re.I):
        raw = match.group(1).strip()
        if not raw:
            continue
        try:
            blocks.append(json.loads(raw))
        except ValueError:
            continue
    return blocks


def _extract_meta_tags(html_text):
    """提取 HTML OpenGraph / Twitter meta 字段。"""
    metas = {}
    for match in re.finditer(r'<meta[^>]+(?:property|name)=["\']([^"\']+)["\'][^>]+content=["\']([^"\']*)["\']', html_text, re.I):
        metas.setdefault(match.group(1).lower(), []).append(html.unescape(match.group(2)))
    for match in re.finditer(r'<meta[^>]+content=["\']([^"\']*)["\'][^>]+(?:property|name)=["\']([^"\']+)["\']', html_text, re.I):
        metas.setdefault(match.group(2).lower(), []).append(html.unescape(match.group(1)))
    return metas


def _ig_pick_image(node):
    """从 Instagram 单个媒体节点选取未裁切的最高清图片 URL 与原始宽高。"""
    default_w = int(node.get('original_width') or (node.get('dimensions') or {}).get('width') or 0)
    default_h = int(node.get('original_height') or (node.get('dimensions') or {}).get('height') or 0)
    candidates = ((node.get('image_versions2') or {}).get('candidates') or [])
    valid = []
    for index, cand in enumerate(candidates):
        if not isinstance(cand, dict):
            continue
        src = html.unescape(str(cand.get('url') or '').strip())
        if urlsplit(src).scheme not in ('http', 'https'):
            continue
        cw = int(cand.get('width') or 0)
        ch = int(cand.get('height') or 0)
        stp = (parse_qs(urlsplit(src).query).get('stp') or [''])[0]
        # Instagram 未登录 SSR 会将原尺寸图放在最前并省略 candidate 宽高，降采样副本则带有 s1080x1080/p1080x1080/c... 标记
        is_downscaled = bool(re.search(r'(?:^|_)[sp]\d+x\d+|^c\d+\.\d+', stp))
        valid.append((cw * ch, 0 if is_downscaled else 1, -index, src, cw or default_w, ch or default_h))
    if valid:
        valid.sort(reverse=True)
        _, _, _, best_url, bw, bh = valid[0]
        return best_url, bw, bh

    resources = node.get('display_resources') or []
    best_res = None
    best_area = -1
    for item in resources:
        if not isinstance(item, dict):
            continue
        src = html.unescape(str(item.get('src') or '').strip())
        if urlsplit(src).scheme not in ('http', 'https'):
            continue
        rw = int(item.get('config_width') or 0)
        rh = int(item.get('config_height') or 0)
        if rw * rh > best_area:
            best_area = rw * rh
            best_res = (src, rw, rh)
    if best_res:
        return best_res

    display_url = html.unescape(str(node.get('display_url') or '').strip())
    if urlsplit(display_url).scheme in ('http', 'https'):
        return display_url, default_w, default_h
    return '', 0, 0


def _ig_pick_preview(node, best_url):
    """从 Instagram 候选图中选取保持原比例的低分辨率预览图（不裁切），绝不覆盖原图 url。"""
    best_file = urlsplit(best_url).path.rsplit('/', 1)[-1]
    candidates = ((node.get('image_versions2') or {}).get('candidates') or [])
    scored = []
    for index, cand in enumerate(candidates):
        if not isinstance(cand, dict):
            continue
        src = html.unescape(str(cand.get('url') or '').strip())
        parts = urlsplit(src)
        if parts.scheme != 'https' or src == best_url:
            continue
        if best_file and parts.path.rsplit('/', 1)[-1] != best_file:
            continue
        stp = (parse_qs(parts.query).get('stp') or [''])[0]
        # 跳过方形裁切缩略图（c0.358...），优先等比缩放的 p640 / p720 / p480 / p320
        if re.search(r'(?:^|_)c\d+\.\d+', stp):
            continue
        match = re.search(r'(?:^|_)([ps])(\d+)x(\d+)(?:_|$)', stp)
        if not match:
            cw = int(cand.get('width') or 0)
            ch = int(cand.get('height') or 0)
            edge = max(cw, ch)
            if 240 <= edge <= 750:
                scored.append((0, abs(edge - 640), index, src))
            continue
        mode, mw, mh = match.group(1), int(match.group(2)), int(match.group(3))
        edge = max(mw, mh)
        if 240 <= edge <= 1080:
            # 优先等比模式 'p'，目标尺寸最接近 640px
            scored.append((0 if mode == 'p' else 1, abs(edge - 640), index, src))
    if scored:
        scored.sort()
        return scored[0][3]

    resources = node.get('display_resources') or []
    fallback = []
    for index, item in enumerate(resources):
        if not isinstance(item, dict):
            continue
        src = html.unescape(str(item.get('src') or '').strip())
        parts = urlsplit(src)
        if parts.scheme != 'https' or src == best_url:
            continue
        if best_file and parts.path.rsplit('/', 1)[-1] != best_file:
            continue
        edge = max(int(item.get('config_width') or 0), int(item.get('config_height') or 0))
        if 240 <= edge <= 750:
            fallback.append((abs(edge - 640), index, src))
    if fallback:
        fallback.sort()
        return fallback[0][2]
    return ''


def _find_ig_media_node(scripts, shortcode):
    """在 Instagram 页面 JSON 载荷中精确匹配目标帖子对象，避免误抓作者主页时间线其它作品。"""
    skip_keys = {'polaris_ordered_timeline_connection', 'related_topic_pills', 'edge_web_feed_timeline', 'clips_user'}
    gated = False

    def search(obj):
        nonlocal gated
        if isinstance(obj, dict):
            if 'xig_polaris_media' in obj:
                container = obj.get('xig_polaris_media')
                if isinstance(container, dict):
                    if 'if_not_gated_logged_out' in container:
                        inner = container.get('if_not_gated_logged_out')
                        if inner is None:
                            gated = True
                        elif isinstance(inner, dict) and (not shortcode or inner.get('code') == shortcode):
                            return inner
                    elif not shortcode or container.get('code') == shortcode:
                        return container
            if 'xdt_api__v1__media__shortcode__web_info' in obj:
                web_info = obj.get('xdt_api__v1__media__shortcode__web_info')
                if isinstance(web_info, dict):
                    for item in web_info.get('items') or []:
                        if isinstance(item, dict) and (not shortcode or item.get('code') == shortcode):
                            return item
            for key in ('xdt_shortcode_media', 'shortcode_media'):
                node = obj.get(key)
                if isinstance(node, dict) and (not shortcode or node.get('shortcode') == shortcode or node.get('code') == shortcode):
                    return node
            for k, v in obj.items():
                if k in skip_keys:
                    continue
                found = search(v)
                if found is not None:
                    return found
        elif isinstance(obj, list):
            for child in obj:
                found = search(child)
                if found is not None:
                    return found
        return None

    for script in scripts:
        matched = search(script)
        if matched is not None:
            return matched, gated
    return None, gated


def resolve_instagram_images(client, url):
    """解析 Instagram 单图与多图轮播（Carousel）图文帖子。"""
    if urlsplit(url).hostname and urlsplit(url).hostname.lower().endswith('instagr.am'):
        response = _meta_html_page(client, url, 'Instagram')
        shortcode = content_id(response.url, 'Instagram')
    else:
        shortcode = content_id(url, 'Instagram')
        if not shortcode:
            raise MediaError('NO_MEDIA', '未能识别有效的 Instagram 帖子编号')
        path_lower = urlsplit(url).path.lower()
        target_url = f'https://www.instagram.com/p/{shortcode}/' if '/p/' in path_lower or ('/reel/' not in path_lower and '/tv/' not in path_lower) else url
        response = _meta_html_page(client, target_url, 'Instagram')
        shortcode = content_id(response.url, 'Instagram') or shortcode

    if not shortcode:
        raise MediaError('NO_MEDIA', '未能识别有效的 Instagram 帖子编号')

    scripts = _extract_json_scripts(response.text)
    metas = _extract_meta_tags(response.text)
    node, is_gated = _find_ig_media_node(scripts, shortcode)
    if node is None:
        resp_path = urlsplit(response.url).path.lower()
        sample_html = response.text[:16000].lower()
        login_wall = is_gated or resp_path.startswith('/accounts/login') or resp_path.startswith('/login') or any(
            marker in sample_html for marker in (
                'loginpage', 'login_form', 'loginandsignuppage',
                'accounts/login/?next=', 'log in to continue', '"require_login":true',
            )
        )
        if login_wall:
            raise MediaError('AUTH_REQUIRED', 'Instagram 该内容需要登录后查看，请在「设置 → 账号」登录 Instagram 或导入 Cookie')
        raise MediaError('EXTRACTOR_CHANGED', '未从 Instagram 页面解析出帖子媒体结构，请稍后重试或导入账号 Cookie')

    canonical = f'https://www.instagram.com/p/{shortcode}/'
    user_obj = node.get('user') or node.get('owner') or {}
    author = str(user_obj.get('username') or user_obj.get('full_name') or '').strip()
    caption_obj = node.get('caption')
    caption_text = caption_obj.get('text', '') if isinstance(caption_obj, dict) else ''
    if not caption_text:
        edges = ((node.get('edge_media_to_caption') or {}).get('edges') or [])
        if edges and isinstance(edges[0], dict):
            caption_text = ((edges[0].get('node') or {}).get('text') or '')
    title = (caption_text or node.get('accessibility_caption') or (metas.get('og:title') or [''])[0] or shortcode).strip().splitlines()[0]

    carousel = node.get('carousel_media')
    if not carousel and isinstance(node.get('edge_sidecar_to_children'), dict):
        carousel = [edge.get('node') for edge in (node['edge_sidecar_to_children'].get('edges') or []) if isinstance(edge, dict) and edge.get('node')]

    resources = []
    if isinstance(carousel, list) and carousel:
        video_count = 0
        for idx, slide in enumerate(carousel):
            if not isinstance(slide, dict):
                continue
            if slide.get('media_type') == 2 or slide.get('is_video') is True or slide.get('__typename') in ('XIGPolarisVideoMedia', 'GraphVideo'):
                video_count += 1
                continue
            img_url, width, height = _ig_pick_image(slide)
            if img_url:
                slide_id = str(slide.get('pk') or slide.get('id') or f'{shortcode}_{idx + 1}')
                item = resource(img_url, shortcode, 'Instagram', width, height, True, identifier=slide_id)
                if item:
                    preview_url = _ig_pick_preview(slide, img_url)
                    if preview_url:
                        item['previewUrl'] = preview_url
                    resources.append(item)
        if not resources and video_count:
            raise MediaError('NO_MEDIA', '该 Instagram 帖子仅包含视频，请使用视频解析下载')
    else:
        if node.get('media_type') == 2 or node.get('is_video') is True or node.get('__typename') in ('XIGPolarisVideoMedia', 'GraphVideo'):
            raise MediaError('NO_MEDIA', '该 Instagram 帖子是视频内容，请使用视频解析下载')
        img_url, width, height = _ig_pick_image(node)
        if img_url:
            item = resource(img_url, shortcode, 'Instagram', width, height, True, identifier=str(node.get('pk') or shortcode))
            if item:
                preview_url = _ig_pick_preview(node, img_url)
                if preview_url:
                    item['previewUrl'] = preview_url
                resources.append(item)

    if not resources:
        raise MediaError('NO_MEDIA', '目标 Instagram 帖子没有可下载的图片资源')
    return canonical, shortcode, title, author, resources


def _fb_best_media_image(media_dict):
    """从 Facebook Photo 媒体对象中提取最高分辨率的图片直链与宽高。"""
    if not isinstance(media_dict, dict):
        return '', 0, 0
    best = ('', 0, 0)
    best_area = -1
    for key in ('viewer_image', 'photo_image', 'image'):
        cand = media_dict.get(key)
        if not isinstance(cand, dict):
            continue
        uri = html.unescape(str(cand.get('uri') or cand.get('url') or '').strip())
        if urlsplit(uri).scheme not in ('http', 'https'):
            continue
        w = int(cand.get('width') or 0)
        h = int(cand.get('height') or 0)
        area = w * h
        if area > best_area or (area == best_area and not best[0]):
            best_area = area
            best = (uri, w, h)
    return best


def _extract_fb_album_edges(scripts):
    """从 Facebook /media/set/ 页面提取按相册顺序排列的全部 Photo 节点。"""
    ordered = []

    def walk(obj):
        if isinstance(obj, dict):
            for key in ('album', 'mediaset'):
                container = obj.get(key)
                if isinstance(container, dict) and isinstance(container.get('media'), dict):
                    edges = container['media'].get('edges') or []
                    if edges:
                        ordered.append(edges)
            for k, v in obj.items():
                if k in ('creation_story', 'actors', 'owner'):
                    continue
                walk(v)
        elif isinstance(obj, list):
            for item in obj:
                walk(item)

    for script in scripts:
        walk(script)
    photos = []
    seen = set()
    for edges in ordered:
        for edge in edges:
            node = edge.get('node') if isinstance(edge, dict) else None
            if not isinstance(node, dict):
                continue
            if node.get('__typename') not in (None, 'Photo') or node.get('is_playable'):
                continue
            pid = str(node.get('id') or '').strip()
            uri, w, h = _fb_best_media_image(node)
            if not uri:
                continue
            key = pid or uri
            if key not in seen:
                seen.add(key)
                photos.append((key, uri, w, h))
    return photos


def _find_fb_story_candidates(scripts, target_fbid=''):
    """提取 Facebook 目标贴文对象及附加图片（单图 / 多图相册 / 独立 photo 页）。"""
    stories = []
    photo_fallback = []

    def walk(obj):
        if isinstance(obj, dict):
            result_data = (obj.get('result') or {}).get('data') if isinstance(obj.get('result'), dict) else None
            if isinstance(result_data, dict):
                for key in ('node_v2', 'node'):
                    node = result_data.get(key)
                    if isinstance(node, dict) and ('attachments' in node or 'comet_sections' in node):
                        stories.append(node)
                curr = result_data.get('currMedia')
                if isinstance(curr, dict):
                    uri, w, h = _fb_best_media_image(curr)
                    if uri:
                        pid = str(curr.get('id') or target_fbid or hashlib.sha256(uri.encode()).hexdigest()[:16])
                        photo_fallback.append((pid, uri, w, h))
            if target_fbid and str(obj.get('id') or '') == target_fbid and obj.get('__typename') == 'Photo':
                uri, w, h = _fb_best_media_image(obj)
                if uri:
                    photo_fallback.append((target_fbid, uri, w, h))
            for v in obj.values():
                walk(v)
        elif isinstance(obj, list):
            for child in obj:
                walk(child)

    for script in scripts:
        walk(script)
    return stories, photo_fallback


def resolve_facebook_images(client, url):
    """解析 Facebook 图文帖子与多图相册（自动补全 5 张以上的完整相册图片）。"""
    response = _meta_html_page(client, url, 'Facebook')
    scripts = _extract_json_scripts(response.text)
    metas = _extract_meta_tags(response.text)

    og_url = (metas.get('og:url') or [''])[0].strip()
    canonical = og_url if urlsplit(og_url).scheme in ('http', 'https') and 'facebook.com' in (urlsplit(og_url).hostname or '').lower() else response.url
    target_fbid = (parse_qs(urlsplit(response.url).query).get('fbid') or parse_qs(urlsplit(url).query).get('fbid') or [''])[0].strip()
    post_id = content_id(canonical, 'Facebook') or content_id(response.url, 'Facebook') or content_id(url, 'Facebook') or hashlib.sha256(canonical.encode()).hexdigest()[:16]

    stories, photo_fallback = _find_fb_story_candidates(scripts, target_fbid=target_fbid)

    author = ''
    title = ''
    photos_by_id = {}
    ordered_ids = []
    expected_count = 0
    set_urls = []
    has_video_only = False

    def register_photo(pid, uri, w, h):
        if not uri:
            return
        key = str(pid or hashlib.sha256(uri.encode()).hexdigest()[:16])
        area = int(w or 0) * int(h or 0)
        prev = photos_by_id.get(key)
        if prev is None:
            photos_by_id[key] = (uri, int(w or 0), int(h or 0))
            ordered_ids.append(key)
        elif area > prev[1] * prev[2]:
            photos_by_id[key] = (uri, int(w or 0), int(h or 0))

    def collect_attachments(att_list):
        nonlocal expected_count, has_video_only
        for att_wrap in att_list or []:
            if not isinstance(att_wrap, dict):
                continue
            styles = att_wrap.get('styles') or {}
            att = styles.get('attachment') if isinstance(styles, dict) else att_wrap
            if not isinstance(att, dict):
                att = att_wrap
            sub = att.get('all_subattachments')
            if isinstance(sub, dict):
                expected_count = max(expected_count, int(sub.get('count') or 0))
                cand_set_url = att.get('url') or ''
                token = str(att.get('mediaset_token') or '').strip()
                if not cand_set_url and token and token.startswith(('pcb.', 'pb.', 'a.')):
                    cand_set_url = f'https://www.facebook.com/media/set/?set={token}&type=1'
                if cand_set_url and cand_set_url not in set_urls and '/media/set/' in cand_set_url:
                    set_urls.append(html.unescape(cand_set_url))
                for node_wrap in sub.get('nodes') or []:
                    media = node_wrap.get('media') if isinstance(node_wrap, dict) else None
                    if not isinstance(media, dict):
                        continue
                    if media.get('is_playable') or media.get('__typename') == 'Video':
                        has_video_only = True
                        continue
                    if media.get('__typename') not in (None, 'Photo'):
                        continue
                    uri, w, h = _fb_best_media_image(media)
                    if uri:
                        register_photo(media.get('id'), uri, w, h)
            else:
                media = att.get('media')
                if isinstance(media, dict):
                    if media.get('is_playable') or media.get('__typename') == 'Video':
                        has_video_only = True
                    elif media.get('__typename') in (None, 'Photo'):
                        uri, w, h = _fb_best_media_image(media)
                        if uri:
                            register_photo(media.get('id'), uri, w, h)

    def extract_text_and_actor(story_obj):
        nonlocal author, title
        if not isinstance(story_obj, dict):
            return
        if not author:
            for actor in story_obj.get('actors') or []:
                if isinstance(actor, dict) and actor.get('name'):
                    author = str(actor['name']).strip()
                    break
        if not title:
            msg = story_obj.get('message')
            if isinstance(msg, dict) and msg.get('text'):
                title = str(msg['text']).strip()

    for story in stories:
        extract_text_and_actor(story)
        collect_attachments(story.get('attachments'))
        comet = (story.get('comet_sections') or {}).get('content') or {}
        inner_story = comet.get('story') if isinstance(comet, dict) else None
        if isinstance(inner_story, dict):
            extract_text_and_actor(inner_story)
            collect_attachments(inner_story.get('attachments'))
            msg_sec = ((inner_story.get('comet_sections') or {}).get('message') or {}).get('story')
            extract_text_and_actor(msg_sec)

    # 若帖子超过 5 张图片，SSR 首屏仅返回前 5 张，需请求相册集页面 /media/set/?set=pcb.... 补全全部高清图片
    if set_urls and (not ordered_ids or (expected_count and len(ordered_ids) < expected_count)):
        try:
            set_resp = _meta_html_page(client, set_urls[0], 'Facebook')
            album_photos = _extract_fb_album_edges(_extract_json_scripts(set_resp.text))
            if album_photos:
                for pid, uri, w, h in album_photos:
                    register_photo(pid, uri, w, h)
                # 以完整相册顺序重排并保留每张图片的最高分辨率地址
                album_ids = [pid for pid, _, _, _ in album_photos if pid in photos_by_id]
                rest_ids = [pid for pid in ordered_ids if pid not in set(album_ids)]
                ordered_ids = album_ids + rest_ids
        except MediaError:
            if not ordered_ids:
                raise
        except Exception:
            pass

    if not ordered_ids and photo_fallback:
        for pid, uri, w, h in photo_fallback:
            register_photo(pid, uri, w, h)

    # 若页面未返回 /media/set/，但本身是一个 /media/set/?set=... 链接
    if not ordered_ids and '/media/set/' in urlsplit(response.url).path.lower():
        for pid, uri, w, h in _extract_fb_album_edges(scripts):
            register_photo(pid, uri, w, h)

    if not ordered_ids:
        if has_video_only:
            raise MediaError('NO_MEDIA', '该 Facebook 帖子为视频内容，请使用视频解析下载')
        if not stories and not photo_fallback:
            lower_html = response.text[:12000].lower()
            if 'login_form' in lower_html or 'checkpoint' in lower_html or "isn't available right now" in response.text.lower():
                raise MediaError('AUTH_REQUIRED', '无法读取该 Facebook 帖子，可能需要登录账号或在「设置 → 账号」导入 Facebook Cookie')
        raise MediaError('NO_MEDIA', '目标 Facebook 帖子没有可下载的图片资源')

    if not author:
        og_title = (metas.get('og:title') or [''])[0].strip()
        if '|' in og_title:
            author = og_title.split('|', 1)[0].strip()
    if not title:
        raw_desc = (metas.get('og:description') or metas.get('description') or [''])[0].strip()
        og_title = (metas.get('og:title') or [''])[0].strip()
        title = raw_desc or (og_title.split('|', 1)[-1].strip() if '|' in og_title else og_title) or post_id
    title = title.strip().splitlines()[0]

    resources = []
    for pid in ordered_ids:
        uri, w, h = photos_by_id[pid]
        item = resource(uri, post_id, 'Facebook', w, h, True, identifier=pid)
        if item:
            resources.append(item)

    if not resources:
        raise MediaError('NO_MEDIA', '目标 Facebook 帖子没有可确认的图片资源')
    return canonical, post_id, title, author, resources


def resolve_weibo_images(client, url, cookie_file=None, proxy=''):
    from engine.weibo_images import resolve_weibo_images as resolve_post
    from engine.media_errors import code, sanitize
    import yt_dlp

    # Reuse the pinned extractor's first-party guest/session handling. Only the
    # requested status is fetched; photo extraction validates its identity below.
    try:
        with yt_dlp.YoutubeDL(ydl_options(cookie_file, proxy)) as engine:
            extractor = engine.get_info_extractor('Weibo')

            def fetch_status(identifier):
                return extractor._weibo_download_json(
                    'https://weibo.com/ajax/statuses/show', identifier, query={'id': identifier})

            return resolve_post(client, url, page=page, resource=resource, MediaError=MediaError,
                                fetch_status=fetch_status)
    except Exception as error:
        # yt-dlp's private interface can change independently of the bundled
        # resolver. Retry the same post through both first-party endpoints.
        try:
            return resolve_post(client, url, page=page, resource=resource, MediaError=MediaError)
        except Exception:
            category = code(error)
            status = getattr(getattr(error, 'cause', error), 'status', None)
            http_error = re.search(r'\bHTTP(?: Error)?\s*:?\s*(401|403|429)\b', str(error), re.I)
            status = int(http_error[1]) if http_error else status
            if status in (401, 403): category = 'AUTH_REQUIRED'
            elif status == 429: category = 'RATE_LIMITED'
            if category in ('AUTH_REQUIRED', 'RATE_LIMITED'):
                raise MediaError(category, '微博图文解析失败：' + sanitize(error)) from error
            raise




def resolve_images(url, platform, cookie_file=None, proxy=''):
    if platform not in DOMAINS: raise MediaError('NO_MEDIA', '图文页支持抖音、快手、B站动态、Pixiv、小红书、X、Pinterest、Instagram、Facebook、微博、TikTok、Reddit、YouTube 社区与小黑盒')
    client = session(cookie_file, proxy)
    try:
        route = 'native'
        if platform == 'Pixiv': values = resolve_pixiv(client, url)
        elif platform == '抖音': values = resolve_douyin(client, url)
        elif platform == '小红书': values = resolve_xhs(client, url)
        elif platform == 'Pinterest': values = resolve_pinterest(url, cookie_file, proxy)
        elif platform == '快手': values = resolve_kuaishou_images(client, url)
        elif platform == '哔哩哔哩': values = resolve_bilibili_images(client, url)
        elif platform == 'Instagram': values = resolve_instagram_images(client, url)
        elif platform == 'Facebook': values = resolve_facebook_images(client, url)
        elif platform in ('微博', 'TikTok', 'Reddit', 'YouTube', '小黑盒'):
            if platform == '微博':
                values = resolve_weibo_images(client, url, cookie_file, proxy)
            elif platform == 'TikTok':
                from engine.tiktok_images import resolve_tiktok_images
                values = resolve_tiktok_images(client, url, page=page, resource=resource, MediaError=MediaError)
            elif platform == 'Reddit':
                from engine.reddit_images import resolve_reddit_images
                values = resolve_reddit_images(client, url, page=page, resource=resource, MediaError=MediaError)
            elif platform == 'YouTube':
                from engine.youtube_images import resolve_youtube_images
                values = resolve_youtube_images(client, url, page=page, resource=resource, MediaError=MediaError)
            else:
                from engine.heybox_images import resolve_heybox_images
                values = resolve_heybox_images(client, url, page=page, resource=resource, MediaError=MediaError)
        else:
            values = resolve_twitter_images(url, cookie_file, proxy)
            route = values[-1]; values = values[:-1]
        canonical, identifier, title, author, images = values
        seen = set(); resources = []
        for item in images:
            if item and item['id'] not in seen: seen.add(item['id']); resources.append(item)
        if not resources: raise MediaError('NO_MEDIA', '目标作品没有可确认的图片资源')
        if len(resources) > MAX_IMAGES: raise MediaError('NO_MEDIA', '单作品图片数超过当前处理上限')
        return {'platform': platform, 'url': canonical, 'contentId': identifier, 'contentKind': 'IMAGE_POST',
                'title': title[:240], 'author': author, 'resources': resources, 'route': route, 'resolvedAt': int(time.time() * 1000)}
    finally:
        client.close()


def _douyin_playback_url(url):
    """将抖音旧分享页带水印地址 /aweme/v1/playwm/ 规范化为无水印 /aweme/v1/play/。"""
    try:
        parts = urlsplit(url)
        host = (parts.hostname or '').lower()
        if parts.scheme in ('https', 'http') and host == 'aweme.snssdk.com' and parts.path == '/aweme/v1/playwm/' and 'video_id=' in parts.query:
            return url.replace('/aweme/v1/playwm/', '/aweme/v1/play/', 1)
    except ValueError:
        pass
    return url


def douyin_video_formats(item):
    video = item.get('video') or {}
    variants = [(rate.get(key) or {}, rate.get('gear_name') or rate.get('gearName') or '', rate.get('bit_rate') or rate.get('bitRate') or 0, rate)
                for rate in (video.get('bit_rate') or video.get('bitRateList') or [])
                if isinstance(rate, dict)
                for key in ('play_addr', 'play_addr_265', 'play_addr_h264', 'play_addr_h265', 'playAddr', 'playAddrH264', 'playAddrH265')]
    variants += [(video.get(key) or {}, key, 0, {}) for key in ('play_addr', 'play_addr_h264', 'play_addr_265', 'play_addr_h265', 'playAddr')]
    formats, seen, seen_uri = [], set(), set()
    for address, name, bitrate, rate in variants:
        if not isinstance(address, dict): continue
        raw_urls = [u for u in (address.get('url_list') or address.get('urlList') or []) if isinstance(u, str) and urlsplit(u).scheme in ('https', 'http')]
        if not raw_urls: continue
        # 同一 play_addr.uri 下通常给出多个 CDN 镜像，优先选直连 CDN 域名避免重复档位
        raw_urls.sort(key=lambda u: (0 if any(d in (urlsplit(u).hostname or '').lower() for d in ('douyinvod.com', 'bytecdn', 'zjcdn')) else 1))
        uri_key = str(address.get('uri') or '').strip()
        w = int(address.get('width') or 0)
        h = int(address.get('height') or 0)
        fps = int(rate.get('FPS') or rate.get('fps') or 0)
        is_h265 = rate.get('is_h265') if 'is_h265' in rate else rate.get('isH265')
        codec = str(address.get('codec_type') or address.get('codecType') or rate.get('codec_type') or rate.get('codecType') or '').strip()
        if not codec:
            if is_h265 == 1 or '265' in str(name).lower() or 'hevc' in str(name).lower(): codec = 'hevc'
            elif is_h265 == 0 or '264' in str(name).lower(): codec = 'h264'
            else: codec = 'unknown'
        data_size = int(address.get('data_size') or address.get('dataSize') or 0)
        kbps = (float(bitrate or 0) / 1000.0) if bitrate else 0.0
        dyn = str(address.get('dynamic_range') or address.get('dynamicRange') or rate.get('dynamic_range') or '').strip()
        if not dyn:
            # 抖音 HDR 信息通常在 rate.HDR_type / is_hdr / gear_name 中标记（非 play_addr.dynamic_range）
            hdr_type = str(rate.get('HDR_type') or rate.get('hdr_type') or address.get('hdr_type') or '').strip()
            hdr_bit = str(rate.get('HDR_bit') or rate.get('hdr_bit') or '').strip()
            gear_l = str(name or '').lower()
            if rate.get('is_hdr') in (1, True) or hdr_type in ('1', '2', 'hlg', 'HDR', 'HLG', 'dv', 'dolby_vision') or 'hdr' in gear_l:
                dyn = 'Dolby Vision' if ('dv' in hdr_type.lower() or 'dolby' in gear_l) else ('HLG' if 'hlg' in hdr_type.lower() else ('HDR10' if hdr_bit == '10' else 'HDR'))
        picked = False
        for raw_url in raw_urls:
            url = _douyin_playback_url(raw_url)
            if url in seen: continue
            if uri_key:
                dedup = (uri_key, w, h, codec)
                if dedup in seen_uri: break
                seen_uri.add(dedup)
            seen.add(url)
            formats.append(dict(format_id=url, url=url, ext='mp4', vcodec=codec, acodec='unknown',
                                width=w, height=h, fps=fps, tbr=kbps, bitrateKbps=kbps,
                                sizeBytes=data_size if data_size > 0 else None,
                                dynamicRange=dyn, format_note=name,
                                http_headers={'Referer': 'https://www.douyin.com/'}))
            picked = True
            if uri_key: break
    # 剔除与已知编码流同分辨率同体积的 unknown 编码兜底重复项
    known_keys = {(f['width'], f['height'], f['sizeBytes']) for f in formats if f['vcodec'] != 'unknown' and f['width'] and f['height'] and f['sizeBytes']}
    formats = [f for f in formats if not (f['vcodec'] == 'unknown' and (f['width'], f['height'], f['sizeBytes']) in known_keys)]
    return sorted(formats, key=lambda f: (f['width'] * f['height'], f['tbr'], f['fps']), reverse=True)


def resolve_site_video(url, platform, cookie_file=None, proxy=''):
    with session(cookie_file, proxy) as client:
        if platform == '小红书':
            canonical, identifier, note = xhs_target(client, url)
            formats = xhs_video_formats(note, client)
            if not formats: raise MediaError('MEDIA_UNCONFIRMED', '目标笔记未提供视频流')
            video = note.get('video') or {}
            streams = (video.get('media') or {}).get('stream') or {}
            duration = max((entry.get('duration') or 0 for entries in streams.values()
                            for entry in (entries if isinstance(entries, list) else [entries]) if isinstance(entry, dict)), default=0)
            warning = '原始视频源暂未确认尺寸，当前列表不代表该作品的最高画质。' if any(f.get('format_note') == '原始源（尺寸待确认）' for f in formats) else ''
            return dict(id=identifier, title=note.get('title') or note.get('desc') or identifier,
                        uploader=(note.get('user') or {}).get('nickname') or '', webpage_url=canonical,
                        thumbnail=choose_xhs_image((note.get('imageList') or [{}])[0])[0],
                        duration=duration / 1000, formats=formats, extractor='OmniXiaohongshu', quality_warning=warning,
                        http_headers={'Referer': 'https://www.xiaohongshu.com/', 'User-Agent': client.headers['User-Agent']})
        if platform == '抖音':
            canonical, identifier, item = douyin_target(client, url)
            if item.get('images') or (item.get('image_post_info') or {}).get('images'):
                raise MediaError('NO_MEDIA', '这是图文作品，请使用图文下载页')
            formats = douyin_video_formats(item)
            if not formats: raise MediaError('MEDIA_UNCONFIRMED', '目标作品未提供视频流，正在切换自动页面探测')
            return dict(id=identifier, title=item.get('desc') or identifier, uploader=(item.get('author') or {}).get('nickname') or '',
                        webpage_url=canonical, duration=(item.get('duration') or (item.get('video') or {}).get('duration') or 0) / 1000,
                        formats=formats, extractor='OmniDouyin')
        if platform == 'Pinterest':
            return pinterest_video(client, url, cookie_file, proxy)
    raise MediaError('NO_MEDIA', '该平台没有专用视频解析器')


def pinterest_video(client, url, cookie_file=None, proxy=''):
    import yt_dlp
    response = page(client, url)
    identifier = content_id(response.url, 'Pinterest')
    if not identifier: raise MediaError('MEDIA_ID_MISMATCH', '短链接未定位到单个Pin')
    with yt_dlp.YoutubeDL(ydl_options(cookie_file, proxy)) as engine:
        ie = engine.get_info_extractor('Pinterest')
        data = ie._call_api('Pin', identifier, {'id': identifier, 'field_set_key': 'detailed'}).get('data') or {}
        return pinterest_video_data(data, identifier, response.url, ie)


def pinterest_video_data(data, identifier, url, extractor):
    if str(data.get('id')) != identifier: raise MediaError('MEDIA_ID_MISMATCH', 'Pin响应ID不匹配')
    groups = [data.get('videos') or {}]
    for page_data in (data.get('story_pin_data') or {}).get('pages') or []:
        groups.append(page_data.get('video') or {})
        groups.extend(block.get('video') or {} for block in page_data.get('blocks') or [])
    formats, seen, hls_sources = [], set(), []
    for group in groups:
        for key, item in (group.get('video_list') or {}).items():
            source = item.get('url') or ''
            if urlsplit(source).scheme not in ('http', 'https') or source in seen: continue
            seen.add(source)
            fid = 'pin_' + hashlib.sha256(source.encode()).hexdigest()[:16]
            if '.m3u8' in urlsplit(source).path:
                hls_sources.append((fid, item))
            else:
                formats.append(dict(format_id=fid, url=source, width=item.get('width'), height=item.get('height'),
                                    ext='mp4', vcodec='unknown', acodec='unknown'))
    # A manifest failure must not discard independently supplied MP4 renditions.
    errors = []
    for fid, item in hls_sources:
        try:
            parsed = extractor._extract_m3u8_formats(item['url'], identifier, 'mp4', m3u8_id=fid, fatal=True)
            formats.extend(parsed)
        except Exception as error: errors.append(error)
    if not formats:
        if errors: raise MediaError('NETWORK_ERROR', '无法读取Pinterest视频CDN清单，请检查当前网络或代理后重试') from errors[0]
        raise MediaError('NO_MEDIA', '目标Pin未提供视频媒体')
    return dict(id=identifier, title=data.get('title') or data.get('grid_title') or identifier,
                webpage_url=url, extractor='OmniPinterest', formats=formats,
                thumbnail=((data.get('images') or {}).get('orig') or {}).get('url'))


def resolve_x_video(url, cookie_file=None, proxy=''):
    import yt_dlp
    status, route, identifier = twitter_status(url, cookie_file, proxy, public_only=True)
    entries = []
    with yt_dlp.YoutubeDL(ydl_options(None, proxy)) as engine:
        extractor = engine.get_info_extractor('Twitter')
        for index, media in enumerate(status.get('_omni_media') or [], 1):
            if media.get('type') not in ('video', 'animated_gif'): continue
            formats = []
            for variant in (media.get('video_info') or {}).get('variants') or []:
                source = variant.get('url')
                if not source: continue
                if '.m3u8' in source:
                    formats.extend(extractor._extract_m3u8_formats(source, identifier, 'mp4', fatal=False))
                elif variant.get('content_type') == 'video/mp4':
                    size = re.search(r'/(\d+)x(\d+)/', source)
                    formats.append({'format_id': 'http-' + str(variant.get('bitrate') or len(formats)), 'url': source,
                        'width': int(size[1]) if size else 0, 'height': int(size[2]) if size else 0,
                        'ext': 'mp4', 'protocol': 'https', 'vcodec': 'unknown', 'acodec': 'none' if media.get('type') == 'animated_gif' else 'unknown',
                        'http_headers': {'Referer': 'https://x.com/'}})
            if not formats: continue
            media_id = str(media.get('id_str') or media.get('media_key') or '')
            if not media_id:
                match = re.search(r'/(?:ext_tw_video|amplify_video|tweet_video)/(\d+)', formats[0]['url'])
                media_id = match[1] if match else identifier + ':' + str(index)
            entries.append({'id': media_id, 'title': (status.get('full_text') or status.get('text') or identifier)[:160], 'uploader': (status.get('user') or {}).get('name') or '',
                'webpage_url': re.sub(r'/video/\d+', '', urlsplit(url)._replace(query='').geturl()) + f'/video/{index}',
                'formats': formats, 'duration': (media.get('video_info') or {}).get('duration_millis', 0) / 1000,
                '_omni_post_id': identifier, '_omni_route': route, '_omni_is_gif': media.get('type') == 'animated_gif', 'extractor': 'TwitterPublic'})
    if not entries: raise MediaError('MEDIA_UNCONFIRMED', '公开接口未返回目标视频；可能需要有效会话或稍后重试')
    selected = re.search(r'/video/(\d+)', urlsplit(url).path)
    if selected:
        exact = next((entry for entry in entries if entry['webpage_url'].endswith('/video/' + selected[1])), None)
        if exact is None: raise MediaError('MEDIA_ID_MISMATCH', '指定的媒体位置不含视频')
        return exact
    return entries[0] if len(entries) == 1 else {'_type': 'playlist', 'id': identifier, 'title': identifier, 'entries': entries}


def image_extension(prefix):
    if prefix.startswith(b'\xff\xd8\xff'): return 'jpg'
    if prefix.startswith(b'\x89PNG\r\n\x1a\n'): return 'png'
    if prefix[:6] in (b'GIF87a', b'GIF89a'): return 'gif'
    if prefix.startswith(b'RIFF') and prefix[8:12] == b'WEBP': return 'webp'
    if prefix[4:8] == b'ftyp' and any(brand in prefix[8:40] for brand in (b'avif', b'avis')): return 'avif'
    raise MediaError('POSTPROCESS_FAILED', '服务器未返回可确认的原始图片；拒绝保存网页或错误页')


def download_images(url, platform, selected_ids, output, archive=False, cookie_file=None, proxy='', cancel=None, progress=None, post=None):
    """Refresh the SAME post, match selected stable IDs and preserve original bytes."""
    if post is not None and (post.get('url') != url or post.get('platform') != platform):
        raise MediaError('MEDIA_ID_MISMATCH', '图片快照与当前作品不匹配')
    post = post or resolve_images(url, platform, cookie_file, proxy)
    by_id = {item['id']: item for item in post['resources']}
    if not selected_ids or len(set(selected_ids)) != len(selected_ids) or any(i not in by_id for i in selected_ids):
        raise MediaError('MEDIA_ID_MISMATCH', '所选图片在原作品中已不可定位，请重新解析')
    if not archive and len(selected_ids) != 1: raise MediaError('NO_MEDIA', '单图片任务必须只选择一张')
    directory = Path(output); directory.mkdir(parents=True, exist_ok=True)
    client = session(cookie_file, proxy)
    files = []; total = 0
    try:
        for index, identifier in enumerate(selected_ids):
            if cancel and cancel.is_set(): raise MediaError('CANCELLED', '用户取消')
            image = by_id[identifier]
            if platform == '小红书':
                # Plans saved by older versions may still contain H5 preview URLs.
                # Do not silently fall back to those watermarked bytes on failure.
                source = xhs_original_image_url(image)
                if not source and xhs_styled_preview(image['url']):
                    raise MediaError('MEDIA_UNCONFIRMED', '旧任务未能定位标准图片源，请重新解析；未下载水印预览图')
                if source and source != image['url']:
                    image = {**image, 'url': source, 'original': False, 'watermark': 'PLATFORM_SOURCE'}
                    by_id[identifier] = image
            partial = directory / f'image-{index:03}.part'
            size = 0; prefix = bytearray()
            for attempt in range(2):
                size = 0; prefix = bytearray()
                try:
                    with client.get(image['url'], headers=image['headers'], timeout=(12, 30), stream=True) as response:
                        check_response(response)
                        with partial.open('wb') as stream:
                            for chunk in response.iter_content(65536):
                                if cancel and cancel.is_set(): raise MediaError('CANCELLED', '用户取消')
                                size += len(chunk); total += len(chunk)
                                if size > 100 * 1024 * 1024 or total > 1024 * 1024 * 1024:
                                    raise MediaError('POSTPROCESS_FAILED', '图片超过单张100MB或单任务1GB限制')
                                if len(prefix) < 64: prefix.extend(chunk[:64-len(prefix)])
                                stream.write(chunk)
                    break
                except requests.exceptions.SSLError:
                    partial.unlink(missing_ok=True)
                    total -= size
                    if attempt >= 1 or (cancel and cancel.is_set()):
                        raise
                    time.sleep(0.4)
            extension = image_extension(bytes(prefix))
            if size < 16: raise MediaError('POSTPROCESS_FAILED', '原图文件不完整')
            destination = directory / f'{post["contentId"]}_{index + 1:03}.{extension}'
            partial.replace(destination); files.append(destination)
            if progress: progress((index + 1) / len(selected_ids) * 95)
        if archive:
            target = directory / f'{post["contentId"]}_images.zip'
            temporary = target.with_suffix('.zip.part')
            with zipfile.ZipFile(temporary, 'w', zipfile.ZIP_STORED) as bundle:
                for image in files: bundle.write(image, image.name)
                # Portable manifest contains no signed URLs, credentials or share parameters.
                bundle.writestr('manifest.json', json.dumps({'platform': platform, 'contentId': post['contentId'],
                    'images': [{'id': identifier, 'file': path.name, 'bytes': path.stat().st_size,
                                'sha256': hashlib.sha256(path.read_bytes()).hexdigest(), 'source': by_id[identifier]['watermark']}
                               for identifier, path in zip(selected_ids, files)]}, ensure_ascii=False, indent=2))
            with zipfile.ZipFile(temporary) as bundle:
                if bundle.testzip(): raise MediaError('POSTPROCESS_FAILED', '图片归档校验失败')
            temporary.replace(target)
            for image in files: image.unlink()
        else: target = files[0]
        return {'path': str(target), 'bytes': target.stat().st_size, 'count': len(selected_ids), 'contentId': post['contentId']}
    finally:
        client.close()
        for partial in directory.glob('*.part'): partial.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--action', choices=('images', 'images-state', 'x-profile-page', 'x-video', 'site-video', 'probe', 'download-images'), required=True)
    parser.add_argument('--url', default='')
    parser.add_argument('--platform', default='')
    parser.add_argument('--cookies')
    parser.add_argument('--proxy', default='')
    parser.add_argument('--ids', default='[]')
    parser.add_argument('--output')
    parser.add_argument('--archive', action='store_true')
    parser.add_argument('--state-file')
    parser.add_argument('--manifest')
    parser.add_argument('--cursor', default='')
    parser.add_argument('--expected-user', default='')
    args = parser.parse_args()
    try:
        if args.action == 'probe':
            import socks
            result = {'python': sys.version.split()[0], 'requests': requests.__version__, 'socks': socks.__version__}
        elif args.action == 'images': result = resolve_images(args.url, args.platform, args.cookies, args.proxy)
        elif args.action == 'x-profile-page': result = resolve_x_profile_page(args.url, args.cookies, args.proxy, args.cursor, args.expected_user)
        elif args.action == 'download-images':
            post = None
            if args.manifest:
                path = Path(args.manifest)
                if path.stat().st_size > 4 * 1024 * 1024: raise MediaError('EXTRACTOR_CHANGED', '图片快照过大')
                post = json.loads(path.read_text('utf-8'))
            result = download_images(args.url, args.platform, json.loads(args.ids), args.output, args.archive, args.cookies, args.proxy, post=post)
        elif args.action == 'images-state':
            if args.platform != '抖音': raise MediaError('NO_MEDIA', '该平台尚不支持浏览器图文提取')
            path = Path(args.state_file)
            if path.stat().st_size > 4 * 1024 * 1024: raise MediaError('EXTRACTOR_CHANGED', '浏览器作品数据过大')
            canonical, identifier, title, author, images = douyin_images_from_item(json.loads(path.read_text('utf-8')), args.url, content_id(args.url, args.platform))
            images = [r for r in images if r]
            if not images or len(images) > MAX_IMAGES: raise MediaError('NO_MEDIA', '目标作品没有可导出的图片')
            result = dict(platform=args.platform, url=canonical, contentId=identifier, title=title[:240], author=author,
                          resources=images, route='first_party_browser', resolvedAt=int(time.time() * 1000))
        elif args.action == 'site-video': result = resolve_site_video(args.url, args.platform, args.cookies, args.proxy)
        else: result = resolve_x_video(args.url, args.cookies, args.proxy)
        print(json.dumps({'ok': True, 'result': result}, ensure_ascii=False))
    except Exception as error:
        try:
            from .errors import sanitize as _sanitize_err
            err_msg = _sanitize_err(str(error))
        except Exception:
            err_msg = str(error)
        print(json.dumps({'ok': False, 'code': getattr(error, 'code', 'EXTRACTOR_CHANGED'), 'error': err_msg}, ensure_ascii=False))
        return 2
    return 0


if __name__ == '__main__': raise SystemExit(main())
