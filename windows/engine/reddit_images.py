"""目标绑定的 Reddit 单图与多图相册（Gallery）解析器。

仅提取请求链接对应的目标帖子正文图片，不从推荐流、广告或无关跨站外链抓取资源。
"""
import html
import json
import re
from urllib.parse import urlsplit

import requests


_IMAGE_EXT_RE = re.compile(r'\.(?:jpe?g|png|gif|webp)(?:$|[?#])', re.I)
_IMAGE_HOSTS = ('i.redd.it', 'i.reddituploads.com', 'preview.redd.it')


def _reddit_parts(url):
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
    if not (host == 'reddit.com' or host.endswith('.reddit.com') or host in ('redd.it', 'i.redd.it', 'v.redd.it')):
        return None
    return parts


def parse_post_id(url):
    """从 Reddit 帖子、Gallery 或 redd.it 短链解析严格帖子 ID。"""
    parts = _reddit_parts(url)
    if parts is None:
        return ''
    host = (parts.hostname or '').lower()
    path = parts.path.rstrip('/')
    if host in ('i.redd.it', 'v.redd.it'):
        return ''
    if host == 'redd.it':
        match = re.fullmatch(r'/([A-Za-z0-9]{4,16})', path)
        return match[1] if match else ''
    for pattern in (
        r'^/gallery/([A-Za-z0-9]{4,16})$',
        r'^/(?:r/[^/]+|user/[^/]+|u/[^/]+)?/comments/([A-Za-z0-9]{4,16})(?:/.*)?$',
        r'^/comments/([A-Za-z0-9]{4,16})(?:/.*)?$',
    ):
        match = re.fullmatch(pattern, path)
        if match:
            return match[1]
    return ''


def is_share_url(url):
    """判断是否需要先跟随一次 HTTP 重定向才能取得真实帖子 ID。"""
    parts = _reddit_parts(url)
    if parts is None:
        return False
    host = (parts.hostname or '').lower()
    path = parts.path.lower()
    return host == 'redd.it' or (
        (host == 'reddit.com' or host.endswith('.reddit.com')) and bool(re.search(r'^/(?:r|u|user)/[^/]+/s/[A-Za-z0-9_-]+', path))
    )


def _dimension(value):
    try:
        num = int(value or 0)
        return num if 0 < num <= 100000 else 0
    except (TypeError, ValueError, OverflowError):
        return 0


def _clean_image_url(value):
    if not isinstance(value, str) or not value.strip():
        return ''
    candidate = html.unescape(value.strip())
    if candidate.startswith('//'):
        candidate = 'https:' + candidate
    try:
        parts = urlsplit(candidate)
    except ValueError:
        return ''
    if parts.scheme not in ('http', 'https') or not parts.hostname or parts.username or parts.password:
        return ''
    return candidate


def _is_direct_image_url(url):
    if not url:
        return False
    parts = urlsplit(url)
    host = (parts.hostname or '').lower()
    return _IMAGE_EXT_RE.search(url) is not None or any(host == d or host.endswith('.' + d) for d in _IMAGE_HOSTS)


def _extract_post_dict(payload, requested_id, MediaError):
    if isinstance(payload, dict) and payload.get('error'):
        code = int(payload.get('error') or 0)
        if code in (401, 403):
            raise MediaError('AUTH_REQUIRED', '该 Reddit 社区或帖子需要登录授权访问')
        if code == 429:
            raise MediaError('RATE_LIMITED', 'Reddit 请求过于频繁，请稍后重试')
        if code == 404:
            raise MediaError('CONTENT_UNAVAILABLE', '目标 Reddit 帖子不存在或已被删除')
        raise MediaError('EXTRACTOR_CHANGED', f'Reddit 返回错误状态（{code}）')
    if not isinstance(payload, list) or not payload or not isinstance(payload[0], dict):
        raise MediaError('EXTRACTOR_CHANGED', 'Reddit 未返回可识别的帖子数据结构')
    children = ((payload[0].get('data') or {}).get('children') or [])
    if not children or not isinstance(children[0], dict):
        raise MediaError('CONTENT_UNAVAILABLE', 'Reddit 目标帖子不存在或不可访问')
    post = children[0].get('data')
    if not isinstance(post, dict):
        raise MediaError('EXTRACTOR_CHANGED', 'Reddit 帖子详情格式异常')
    actual_id = str(post.get('id') or '').strip().lower()
    if not actual_id or actual_id != requested_id.lower():
        raise MediaError('MEDIA_ID_MISMATCH', 'Reddit 返回的帖子 ID 与请求不一致，拒绝使用其他内容')
    return post


def _gallery_resources(post, identifier, resource, MediaError):
    metadata = post.get('media_metadata')
    if not isinstance(metadata, dict) or not metadata:
        return []
    gallery_items = ((post.get('gallery_data') or {}).get('items') or [])
    ordered_ids = [str(item.get('media_id') or '') for item in gallery_items if isinstance(item, dict) and item.get('media_id')]
    if not ordered_ids:
        ordered_ids = [str(key) for key in metadata.keys()]
    if len(ordered_ids) > 200:
        raise MediaError('NO_MEDIA', '单条 Reddit 图集超过当前处理上限')

    resources, seen, incomplete = [], set(), False
    for media_id in ordered_ids:
        entry = metadata.get(media_id)
        if not isinstance(entry, dict):
            incomplete = True
            continue
        if entry.get('e') == 'RedditVideo':
            continue
        if entry.get('status') not in (None, 'valid'):
            incomplete = True
            continue
        source_obj = entry.get('s')
        if not isinstance(source_obj, dict):
            incomplete = True
            continue
        image_url = _clean_image_url(source_obj.get('u') or source_obj.get('gif'))
        if not image_url:
            incomplete = True
            continue
        if media_id in seen:
            continue
        seen.add(media_id)
        width = _dimension(source_obj.get('x'))
        height = _dimension(source_obj.get('y'))
        item = resource(image_url, identifier, 'Reddit', width, height, True, identifier=media_id)
        if item:
            resources.append(item)
    if incomplete and not resources:
        raise MediaError('MEDIA_UNCONFIRMED', 'Reddit 图集图片信息不完整，请稍后重试')
    if incomplete:
        raise MediaError('MEDIA_UNCONFIRMED', 'Reddit 图集部分图片暂不可确认，请更新会话或稍后重试')
    return resources


def _single_image_resources(post, identifier, resource):
    preview_images = ((post.get('preview') or {}).get('images') or [])
    first_source = (preview_images[0].get('source') or {}) if preview_images and isinstance(preview_images[0], dict) else {}
    preview_url = _clean_image_url(first_source.get('url'))
    width = _dimension(first_source.get('width'))
    height = _dimension(first_source.get('height'))

    dest = _clean_image_url(post.get('url_overridden_by_dest') or post.get('url'))
    hint = str(post.get('post_hint') or '').lower()
    if hint == 'image' or _is_direct_image_url(dest):
        chosen = dest if _is_direct_image_url(dest) else preview_url
        if chosen:
            is_orig = bool(dest and chosen == dest and not preview_url) or urlsplit(chosen).hostname == 'i.redd.it'
            item = resource(chosen, identifier, 'Reddit', width, height, is_orig, identifier='p0')
            if item:
                if not is_orig:
                    item['watermark'] = 'PLATFORM_SOURCE'
                return [item]
    return []


def images_from_post_listing(payload, requested_id, *, resource, MediaError):
    """校验单条 Reddit 帖子并返回图文解析五元组。"""
    if not requested_id:
        raise MediaError('NO_MEDIA', '需要有效的 Reddit 单条帖子链接')
    post = _extract_post_dict(payload, requested_id, MediaError)

    def _extract_from_node(node, target_id):
        if node.get('is_video') or (isinstance(node.get('media'), dict) and node['media'].get('reddit_video')):
            raise MediaError('NO_MEDIA', '这是 Reddit 视频帖子，请使用视频下载')
        if node.get('is_gallery') or isinstance(node.get('media_metadata'), dict):
            gallery = _gallery_resources(node, target_id, resource, MediaError)
            if gallery:
                return gallery
        return _single_image_resources(node, target_id, resource)

    resources = _extract_from_node(post, requested_id)
    if not resources:
        crossposts = post.get('crosspost_parent_list')
        if isinstance(crossposts, list) and crossposts and isinstance(crossposts[0], dict):
            resources = _extract_from_node(crossposts[0], requested_id)

    if not resources:
        removed = str(post.get('removed_by_category') or '')
        if removed:
            raise MediaError('CONTENT_UNAVAILABLE', '目标 Reddit 帖子已被移除或不可查看')
        if post.get('over_18') and not post.get('preview'):
            raise MediaError('AUTH_REQUIRED', '该 Reddit 内容受年龄或账号权限限制，请登录后重试')
        raise MediaError('NO_MEDIA', '该 Reddit 帖子不含可导出的图片，若为视频贴请使用视频下载')

    permalink = str(post.get('permalink') or '').strip()
    canonical = ('https://www.reddit.com' + permalink) if permalink.startswith('/') else f'https://www.reddit.com/comments/{requested_id}/'
    title = html.unescape(str(post.get('title') or requested_id)).strip() or requested_id
    author = html.unescape(str(post.get('author') or '')).strip()
    if author == '[deleted]':
        author = ''
    return canonical, requested_id, title, author, resources


def resolve_reddit_images(client, url, *, page, resource, MediaError):
    """在线解析 Reddit 图集、单图帖及 redd.it / 分享短链接。"""
    parts = _reddit_parts(url)
    if parts is None:
        raise MediaError('NO_MEDIA', '需要有效的 Reddit 帖子链接')

    host = (parts.hostname or '').lower()
    if host == 'i.redd.it':
        direct = _clean_image_url(url)
        stem = parts.path.rsplit('/', 1)[-1].split('.')[0] or 'reddit'
        if not direct or not _IMAGE_EXT_RE.search(direct):
            raise MediaError('NO_MEDIA', '未能识别有效的 Reddit 图片直链')
        item = resource(direct, stem, 'Reddit', 0, 0, True, identifier='p0')
        if not item:
            raise MediaError('NO_MEDIA', 'Reddit 图片地址无效')
        return direct, stem, stem, '', [item]

    post_id = parse_post_id(url)
    if not post_id and is_share_url(url):
        try:
            redirect_resp = page(client, url)
        except requests.RequestException as error:
            raise MediaError('NETWORK_ERROR', 'Reddit 分享链接请求失败，请检查网络或代理后重试') from error
        resolved_parts = _reddit_parts(redirect_resp.url)
        if resolved_parts is None:
            raise MediaError('MEDIA_ID_MISMATCH', 'Reddit 分享链接跳转到了外部站点')
        post_id = parse_post_id(redirect_resp.url)

    if not post_id:
        raise MediaError('NO_MEDIA', '请提供 Reddit 单条帖子或 Gallery 链接')

    endpoint = f'https://www.reddit.com/comments/{post_id}.json?raw_json=1'
    client.headers['Referer'] = 'https://www.reddit.com/'
    client.headers['Accept'] = 'application/json,text/plain;q=0.9,*/*;q=0.8'
    try:
        response = page(client, endpoint)
    except requests.HTTPError as error:
        status = getattr(error.response, 'status_code', None)
        if status in (401, 403):
            ct = str((getattr(error.response, 'headers', None) or {}).get('Content-Type') or '').lower()
            if 'text/html' in ct:
                raise MediaError('AUTH_REQUIRED', 'Reddit 拒绝了当前匿名 JSON 请求，请登录 Reddit 会话或更换代理节点后重试') from error
            raise MediaError('AUTH_REQUIRED', 'Reddit 社区设为私密或需要登录访问') from error
        if status == 429:
            raise MediaError('RATE_LIMITED', 'Reddit 请求过于频繁，请稍后重试') from error
        if status == 404:
            raise MediaError('CONTENT_UNAVAILABLE', '目标 Reddit 帖子不存在或已删除') from error
        raise
    except requests.RequestException as error:
        raise MediaError('NETWORK_ERROR', 'Reddit 请求失败，请检查网络或代理后重试') from error

    final_parts = _reddit_parts(response.url)
    if final_parts is not None and '/login' in final_parts.path.lower():
        raise MediaError('AUTH_REQUIRED', 'Reddit 要求登录后查看该内容')

    try:
        payload = json.loads(response.text)
    except (TypeError, ValueError) as error:
        raise MediaError('EXTRACTOR_CHANGED', 'Reddit 接口未返回有效的 JSON 数据') from error

    return images_from_post_listing(payload, post_id, resource=resource, MediaError=MediaError)
