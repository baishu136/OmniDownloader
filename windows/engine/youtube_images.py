"""目标绑定的 YouTube 社区图文帖解析器（/post/<id> 与 /community?lb=<id>）。

仅提取 `ytInitialData` 中与目标 `postId` 严格匹配的贴文图片，不误采视频或频道头像。
"""
import html
import json
import re
from urllib.parse import parse_qs, urlsplit

import requests


_POST_PATH_RE = re.compile(r'^/post/([A-Za-z0-9_-]{8,64})$')
_YT_INITIAL_DATA_RE = re.compile(r'(?:window\[[\'"]ytInitialData[\'"]\]|var\s+ytInitialData)\s*=\s*')


def _youtube_parts(url):
    if not isinstance(url, str):
        return None
    try:
        parts = urlsplit(url.strip())
    except ValueError:
        return None
    host = (parts.hostname or '').lower()
    if parts.scheme not in ('http', 'https') or parts.username or parts.password:
        return None
    if parts.port not in (None, 80, 443):
        return None
    if not (host == 'youtube.com' or host.endswith('.youtube.com')):
        return None
    return parts


def parse_post_id(url):
    """提取 YouTube 社区动态 ID；普通视频、Shorts 与播单链接返回空字符串。"""
    parts = _youtube_parts(url)
    if parts is None:
        return ''
    path = parts.path.rstrip('/')
    match = _POST_PATH_RE.fullmatch(path)
    if match:
        return match[1]
    if path.endswith('/community') or path == '/community' or path.endswith('/posts'):
        lb = (parse_qs(parts.query).get('lb') or [''])[0].strip()
        if re.fullmatch(r'[A-Za-z0-9_-]{8,64}', lb):
            return lb
    return ''


def _extract_initial_data(html_text, MediaError):
    match = _YT_INITIAL_DATA_RE.search(html_text or '')
    if not match:
        raise MediaError('EXTRACTOR_CHANGED', '未从 YouTube 社区页面读取到贴文状态数据')
    decoder = json.JSONDecoder()
    try:
        data, _ = decoder.raw_decode(html_text, match.end())
    except (ValueError, TypeError) as error:
        raise MediaError('EXTRACTOR_CHANGED', 'YouTube 社区页面状态数据解析失败') from error
    if not isinstance(data, dict):
        raise MediaError('EXTRACTOR_CHANGED', 'YouTube 社区状态数据格式无效')
    return data


def _find_target_post(node, requested_id, depth=0):
    if depth > 40:
        return None
    if isinstance(node, dict):
        for key in ('backstagePostRenderer', 'sharedPostRenderer'):
            renderer = node.get(key)
            if isinstance(renderer, dict) and str(renderer.get('postId') or '').strip() == requested_id:
                return renderer
        for child in node.values():
            found = _find_target_post(child, requested_id, depth + 1)
            if found is not None:
                return found
    elif isinstance(node, list):
        for child in node:
            found = _find_target_post(child, requested_id, depth + 1)
            if found is not None:
                return found
    return None


def _runs_text(obj):
    if not isinstance(obj, dict):
        return ''
    if isinstance(obj.get('simpleText'), str):
        return obj['simpleText'].strip()
    runs = obj.get('runs')
    if isinstance(runs, list):
        return ''.join(str(r.get('text') or '') for r in runs if isinstance(r, dict)).strip()
    return ''


def _dimension(value):
    try:
        num = int(value or 0)
        return num if 0 < num <= 100000 else 0
    except (TypeError, ValueError, OverflowError):
        return 0


def _pick_thumbnail(image_renderer):
    if not isinstance(image_renderer, dict):
        return '', 0, 0
    thumbs = ((image_renderer.get('image') or {}).get('thumbnails') or [])
    candidates = []
    for idx, item in enumerate(thumbs):
        if not isinstance(item, dict):
            continue
        url = str(item.get('url') or '').strip()
        if url.startswith('//'):
            url = 'https:' + url
        try:
            parts = urlsplit(url)
        except ValueError:
            continue
        if parts.scheme not in ('http', 'https') or not parts.hostname or parts.username or parts.password:
            continue
        width = _dimension(item.get('width'))
        height = _dimension(item.get('height'))
        candidates.append((width * height, idx, url, width, height))
    if not candidates:
        return '', 0, 0
    _, _, best_url, best_w, best_h = max(candidates, key=lambda c: c[:2])
    return best_url, best_w, best_h


def images_from_initial_data(initial_data, requested_id, *, resource, MediaError):
    """从 ytInitialData 精确校验目标动态并提取附图列表。"""
    if not requested_id:
        raise MediaError('NO_MEDIA', '需要有效的 YouTube 社区动态链接')
    post = _find_target_post(initial_data, requested_id)
    if post is None:
        alerts = json.dumps(initial_data.get('alerts') or [], ensure_ascii=False).lower()
        if any(word in alerts for word in ('sign in', 'login', 'members only', '登录', '会员')):
            raise MediaError('AUTH_REQUIRED', '该 YouTube 动态需要登录或频道会员权限访问')
        raise MediaError('CONTENT_UNAVAILABLE', '未在页面中找到目标 YouTube 社区动态，可能已删除或权限受限')

    attachment = post.get('backstageAttachment')
    if not isinstance(attachment, dict) or not attachment:
        raise MediaError('NO_MEDIA', '该 YouTube 社区动态为纯文字帖，不含可下载图片')

    image_renderers = []
    multi = attachment.get('postMultiImageRenderer')
    if isinstance(multi, dict) and isinstance(multi.get('images'), list):
        for entry in multi['images']:
            if isinstance(entry, dict) and isinstance(entry.get('backstageImageRenderer'), dict):
                image_renderers.append(entry['backstageImageRenderer'])
    elif isinstance(attachment.get('backstageImageRenderer'), dict):
        image_renderers.append(attachment['backstageImageRenderer'])

    if not image_renderers:
        if any(key in attachment for key in ('videoRenderer', 'playlistRenderer', 'pollRenderer')):
            raise MediaError('NO_MEDIA', '该 YouTube 动态为视频或投票贴，请使用视频下载')
        raise MediaError('NO_MEDIA', '该 YouTube 社区动态没有可确认的附图资源')
    if len(image_renderers) > 200:
        raise MediaError('NO_MEDIA', '单条动态图片数超过当前处理上限')

    resources, seen = [], set()
    for idx, img_renderer in enumerate(image_renderers):
        img_url, width, height = _pick_thumbnail(img_renderer)
        if not img_url:
            raise MediaError('MEDIA_UNCONFIRMED', 'YouTube 社区图片详情不完整，请稍后重试')
        if img_url in seen:
            continue
        seen.add(img_url)
        item = resource(img_url, requested_id, 'YouTube', width, height, False, identifier=f'p{idx}')
        if item:
            item['watermark'] = 'PLATFORM_SOURCE'
            resources.append(item)

    if not resources:
        raise MediaError('NO_MEDIA', '目标 YouTube 动态未解析出可下载图片')

    title = html.unescape(_runs_text(post.get('contentText')) or f'YouTube 社区动态 {requested_id}').strip()
    author = html.unescape(_runs_text(post.get('authorText'))).strip()
    return f'https://www.youtube.com/post/{requested_id}', requested_id, title, author, resources


def resolve_youtube_images(client, url, *, page, resource, MediaError):
    """在线解析 YouTube 社区图文动态（单图/多图）。"""
    post_id = parse_post_id(url)
    if not post_id:
        raise MediaError('NO_MEDIA', '请提供 YouTube 社区动态链接（/post/ 或 ?lb=）')

    canonical = f'https://www.youtube.com/post/{post_id}'
    client.headers['Referer'] = 'https://www.youtube.com/'
    client.headers['Accept-Language'] = 'en-US,en;q=0.9'
    try:
        response = page(client, canonical)
    except requests.HTTPError as error:
        status = getattr(error.response, 'status_code', None)
        if status in (401, 403):
            raise MediaError('AUTH_REQUIRED', 'YouTube 社区动态需要有效登录会话') from error
        if status == 429:
            raise MediaError('RATE_LIMITED', 'YouTube 请求过于频繁，请稍后重试') from error
        if status == 404:
            raise MediaError('CONTENT_UNAVAILABLE', '目标 YouTube 动态不存在或已删除') from error
        raise
    except requests.RequestException as error:
        raise MediaError('NETWORK_ERROR', 'YouTube 请求失败，请检查网络或代理后重试') from error

    final_parts = _youtube_parts(response.url)
    final_host = (urlsplit(response.url).hostname or '').lower()
    if 'consent.youtube.' in final_host or 'accounts.google.' in final_host or (final_parts and '/servicelogin' in final_parts.path.lower()):
        raise MediaError('AUTH_REQUIRED', 'YouTube 要求验证或登录后访问社区内容')

    data = _extract_initial_data(response.text, MediaError)
    return images_from_initial_data(data, post_id, resource=resource, MediaError=MediaError)
