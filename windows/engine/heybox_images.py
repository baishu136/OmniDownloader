"""目标绑定的小黑盒（Heybox）帖子图文解析器。

支持从服务端状态/接口响应及正文内容提取目标贴图片；遇到纯视频贴时返回 NO_MEDIA
交由现有视频解析，遇到客户端 SPA/鉴权门槛时明确返回可操作提示。
"""
import html
import json
import re
from urllib.parse import parse_qs, urljoin, urlsplit

import requests


_LINK_PATH_RE = re.compile(r'^/(?:app/)?bbs/link/([A-Za-z0-9_-]{1,64})$')
_VIDEO_RE = re.compile(r'<(?:video|source)\b[^>]*\bsrc=["\']([^"\']+)["\']', re.I)
_IMG_RE = re.compile(r'<img\b[^>]*\bsrc=["\']([^"\']+)["\']', re.I)
_OG_TITLE_RE = re.compile(r'<meta\b[^>]+property=["\']og:title["\'][^>]+content=["\']([^"\']+)["\']', re.I)
_TITLE_RE = re.compile(r'<title[^>]*>(.*?)</title>', re.S | re.I)
_UI_ASSET_RE = re.compile(r'(?:avatar|favicon|icon|logo|emoji|emoticon|badge|sprite|watermark|placeholder|/static/|/assets/)', re.I)


def _heybox_parts(url):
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
    if not any(host == d or host.endswith('.' + d) for d in ('xiaoheihe.cn', 'heybox.cn')):
        return None
    return parts


def parse_post_id(url):
    """解析小黑盒帖子 link_id。"""
    parts = _heybox_parts(url)
    if parts is None:
        return ''
    path = parts.path.rstrip('/')
    match = _LINK_PATH_RE.fullmatch(path)
    if match:
        return match[1]
    query_id = (parse_qs(parts.query).get('link_id') or [''])[0].strip()
    if re.fullmatch(r'[A-Za-z0-9_-]{1,64}', query_id):
        return query_id
    return ''


def _clean_image_url(value, base_url='https://www.xiaoheihe.cn/'):
    if not isinstance(value, str) or not value.strip():
        return ''
    raw = html.unescape(value.strip())
    if raw.startswith('data:'):
        return ''
    joined = urljoin(base_url, raw)
    try:
        parts = urlsplit(joined)
    except ValueError:
        return ''
    if parts.scheme not in ('http', 'https') or not parts.hostname or parts.username or parts.password:
        return ''
    if re.search(r'\.svg(?:$|[?#])', parts.path, re.I):
        return ''
    return joined


def _dimension(value):
    try:
        num = int(value or 0)
        return num if 0 < num <= 100000 else 0
    except (TypeError, ValueError, OverflowError):
        return 0


def _find_target_link(node, target_id, depth=0):
    if depth > 25 or node is None:
        return None
    if isinstance(node, dict):
        for key in ('link_id', 'linkid', 'linkId', 'id'):
            val = node.get(key)
            if val is not None and str(val).strip() == target_id:
                if any(k in node for k in ('imgs', 'img_list', 'images', 'text_list', 'content', 'html', 'video', 'video_url', 'videos', 'title')):
                    return node
        for child in node.values():
            found = _find_target_link(child, target_id, depth + 1)
            if found is not None:
                return found
    elif isinstance(node, list):
        for child in node:
            found = _find_target_link(child, target_id, depth + 1)
            if found is not None:
                return found
    return None


def _extract_images_from_link_node(node, base_url):
    images, seen = [], set()

    def push(url_val, w=0, h=0):
        cleaned = _clean_image_url(url_val, base_url)
        if not cleaned or _UI_ASSET_RE.search(cleaned) or cleaned in seen:
            return
        seen.add(cleaned)
        images.append((cleaned, _dimension(w), _dimension(h)))

    for key in ('imgs', 'img_list', 'images'):
        items = node.get(key)
        if isinstance(items, list):
            for entry in items:
                if isinstance(entry, str):
                    push(entry)
                elif isinstance(entry, dict):
                    push(entry.get('url') or entry.get('img') or entry.get('src') or entry.get('origin'),
                         entry.get('width') or entry.get('w'),
                         entry.get('height') or entry.get('h'))

    text_list = node.get('text_list') or node.get('content_list')
    if isinstance(text_list, list):
        for block in text_list:
            if not isinstance(block, dict):
                continue
            btype = str(block.get('type') or '').lower()
            if btype in ('img', 'image', 'pic', 'picture') or ('img' in block and btype != 'video'):
                push(block.get('url') or block.get('img') or block.get('src'),
                     block.get('width') or block.get('w'),
                     block.get('height') or block.get('h'))

    content_html = str(node.get('content') or node.get('html') or '')
    for match in _IMG_RE.finditer(content_html):
        push(match[1])

    has_video = bool(
        node.get('video_url')
        or node.get('videoUrl')
        or node.get('play_url')
        or node.get('video')
        or node.get('videos')
        or _VIDEO_RE.search(content_html)
    )
    return images, has_video


def _embedded_json_candidates(html_text):
    candidates = []
    for pattern in (
        r'(?:window\.)?__(?:INITIAL_STATE|NUXT|NEXT_DATA)__\s*=\s*',
        r'<script\b[^>]*id=["\']__NEXT_DATA__["\'][^>]*>\s*',
        r'<script\b[^>]*type=["\']application/json["\'][^>]*>\s*',
    ):
        for match in re.finditer(pattern, html_text, re.I):
            decoder = json.JSONDecoder()
            try:
                val, _ = decoder.raw_decode(html_text, match.end())
                candidates.append(val)
            except (ValueError, TypeError):
                continue
    return candidates


def images_from_heybox_response(text, response_url, requested_id, *, resource, MediaError):
    """解析小黑盒 HTML/JSON 响应中的目标帖子图片。"""
    if not requested_id:
        raise MediaError('NO_MEDIA', '需要有效的小黑盒帖子链接')

    parsed_url = urlsplit(response_url or '')
    if '/login' in parsed_url.path.lower() or 'passport' in parsed_url.path.lower():
        raise MediaError('AUTH_REQUIRED', '小黑盒需要登录后查看该帖子，请在「设置 → 账号」登录小黑盒后重试')
    if any(word in parsed_url.path.lower() for word in ('captcha', 'challenge')):
        raise MediaError('CHALLENGE_REQUIRED', '请在浏览器完成小黑盒验证后重试')

    stripped = (text or '').lstrip()
    title = requested_id
    author = ''
    images = []
    has_video = False

    if stripped.startswith('{'):
        try:
            payload = json.loads(stripped)
        except (ValueError, TypeError) as error:
            raise MediaError('EXTRACTOR_CHANGED', '小黑盒接口返回数据无法解析') from error
        status_text = str(payload.get('status') or '').lower()
        msg = str(payload.get('msg') or payload.get('message') or '').lower()
        if status_text in ('relogin', 'auth') or any(k in msg for k in ('登录', 'login', 'cookie')):
            raise MediaError('AUTH_REQUIRED', '小黑盒要求登录后查看，请更新小黑盒会话后重试')
        link_node = _find_target_link(payload, requested_id)
        if not link_node:
            raise MediaError('MEDIA_ID_MISMATCH', '小黑盒接口未返回目标帖子数据')
        images, has_video = _extract_images_from_link_node(link_node, response_url)
        title = str(link_node.get('title') or link_node.get('name') or requested_id).strip() or requested_id
        user = link_node.get('user') if isinstance(link_node.get('user'), dict) else {}
        author = str(user.get('username') or user.get('nickname') or '').strip()
    else:
        for state in _embedded_json_candidates(text or ''):
            link_node = _find_target_link(state, requested_id)
            if link_node:
                images, has_video = _extract_images_from_link_node(link_node, response_url)
                title = str(link_node.get('title') or link_node.get('name') or title).strip() or title
                user = link_node.get('user') if isinstance(link_node.get('user'), dict) else {}
                author = str(user.get('username') or user.get('nickname') or '').strip()
                break

        if not images:
            has_video = has_video or bool(_VIDEO_RE.search(text or ''))
            if not has_video:
                # 仅在静态页正文出现非装饰图时回退采集正文图片，避免 SPA 壳空页面误抓图标。
                seen = set()
                for match in _IMG_RE.finditer(text or ''):
                    cleaned = _clean_image_url(match[1], response_url)
                    if not cleaned or _UI_ASSET_RE.search(cleaned) or cleaned in seen:
                        continue
                    host = (urlsplit(cleaned).hostname or '').lower()
                    if any(d in host for d in ('max-c.com', 'xiaoheihe.cn', 'heybox.cn', 'maxjia.com')):
                        seen.add(cleaned)
                        images.append((cleaned, 0, 0))
            og_match = _OG_TITLE_RE.search(text or '')
            title_match = _TITLE_RE.search(text or '')
            raw_title = html.unescape(og_match[1] if og_match else (title_match[1] if title_match else requested_id))
            title = re.sub(r'\s*[-_|]\s*小黑盒\s*$', '', raw_title).strip() or requested_id

    if not images:
        if has_video:
            raise MediaError('NO_MEDIA', '这是小黑盒视频帖子，请使用视频下载')
        raise MediaError('BROWSER_ASSIST_REQUIRED', '小黑盒分享页未返回公开图文或视频，请在内置浏览器打开目标帖子后提取')
    if len(images) > 200:
        raise MediaError('NO_MEDIA', '单条小黑盒图文的图片数超过当前处理上限')

    resources = []
    for idx, (img_url, width, height) in enumerate(images):
        item = resource(img_url, requested_id, '小黑盒', width, height, True, identifier=f'p{idx}')
        if item:
            resources.append(item)
    if not resources:
        raise MediaError('NO_MEDIA', '目标小黑盒帖子没有可确认的图片资源')

    canonical = f'https://www.xiaoheihe.cn/app/bbs/link/{requested_id}'
    return canonical, requested_id, title, author, resources


def resolve_heybox_images(client, url, *, page, resource, MediaError):
    """在线解析小黑盒图文帖子。"""
    link_id = parse_post_id(url)
    if not link_id:
        raise MediaError('NO_MEDIA', '需要有效的小黑盒帖子链接（含 link_id 或 /app/bbs/link/）')

    client.headers['Referer'] = 'https://www.xiaoheihe.cn/'
    try:
        response = page(client, url)
    except requests.HTTPError as error:
        status = getattr(error.response, 'status_code', None)
        if status in (401, 403):
            raise MediaError('AUTH_REQUIRED', '小黑盒帖子需要登录后查看，请在「设置 → 账号」登录小黑盒后重试') from error
        if status == 429:
            raise MediaError('RATE_LIMITED', '小黑盒请求过于频繁，请稍后重试') from error
        if status == 404:
            raise MediaError('CONTENT_UNAVAILABLE', '目标小黑盒帖子不存在或已删除') from error
        raise
    except requests.RequestException as error:
        raise MediaError('NETWORK_ERROR', '小黑盒请求失败，请检查网络或代理后重试') from error

    return images_from_heybox_response(response.text, response.url, link_id, resource=resource, MediaError=MediaError)
