"""Shared cover request metadata and bounded original-image transfer."""
from pathlib import Path
import urllib.parse

from core.config import config
from core.models import TaskStatus
from core.session_store import sessions


MAX_COVER_BYTES = 10 * 1024 * 1024


def download_cover_image(url, directory, platform_hint, progress, cancel):
    """Download the selected cover itself, never a video's skipped payload."""
    from PIL import Image
    from engine.media_resolver import session, check_response

    def check_cancelled():
        if cancel.is_set():
            raise RuntimeError('[CANCELLED] 用户取消')

    check_cancelled()
    if url.startswith('//'):
        url = 'https:' + url
    parsed = urllib.parse.urlsplit(url)
    if parsed.scheme.lower() not in ('http', 'https') or not parsed.hostname:
        raise RuntimeError('[CONTENT_UNAVAILABLE] 封面地址无效')
    platform, headers = resolve_thumb_platform_and_headers(url, platform_hint)
    partial = Path(directory) / 'cover-download.part'
    try:
        with sessions.cookie_file(platform) as cookie:
            with session(cookie, config.proxy_url) as client:
                with client.get(url, headers=headers, stream=True, timeout=(8, 15)) as response:
                    check_response(response)
                    try:
                        total = int(response.headers.get('Content-Length') or 0)
                    except ValueError:
                        total = 0
                    if total > MAX_COVER_BYTES:
                        raise RuntimeError('[MEDIA_UNCONFIRMED] 封面图片超过10MB限制')
                    size = 0
                    with partial.open('wb') as stream:
                        for chunk in response.iter_content(65536):
                            check_cancelled()
                            size += len(chunk)
                            if size > MAX_COVER_BYTES:
                                raise RuntimeError('[MEDIA_UNCONFIRMED] 封面图片超过10MB限制')
                            stream.write(chunk)
                            progress(min(90, size / total * 90) if total > 0 else 0,
                                     '', '正在下载', TaskStatus.DOWNLOADING)
        check_cancelled()
        try:
            with Image.open(partial) as image:
                extension = {'JPEG': 'jpg', 'PNG': 'png', 'GIF': 'gif', 'WEBP': 'webp',
                             'AVIF': 'avif', 'BMP': 'bmp', 'TIFF': 'tiff'}.get(image.format)
                if not extension or image.width * image.height > Image.MAX_IMAGE_PIXELS:
                    raise ValueError('Unsupported or oversized cover image')
                image.verify()
            with Image.open(partial) as image:
                image.load()
        except (OSError, ValueError, SyntaxError, Image.DecompressionBombError) as error:
            raise RuntimeError('[MEDIA_UNCONFIRMED] 封面响应不是有效图片，未保存网页或错误页') from error
        check_cancelled()
        source = partial.with_name('cover.' + extension)
        partial.replace(source)
        return source
    finally:
        partial.unlink(missing_ok=True)


def resolve_thumb_platform_and_headers(target_url: str, platform_hint: str = '') -> tuple[str, dict[str, str]]:
    """根据封面域名推断平台标识与防盗链请求头（Referer/Accept）。"""
    host = (urllib.parse.urlparse(target_url).hostname or '').lower()
    headers = {
        'Accept': 'image/jpeg,image/png,image/gif,image/webp,*/*;q=0.8',
    }
    if any(k in host for k in ('hdslb.com', 'bilibili.com')):
        return (platform_hint or '哔哩哔哩'), {**headers, 'Referer': 'https://www.bilibili.com/'}
    if any(k in host for k in ('pximg.net', 'pixiv.net')):
        return (platform_hint or 'Pixiv'), {**headers, 'Referer': 'https://www.pixiv.net/'}
    if any(k in host for k in ('sinaimg.cn', 'weibo.com', 'weibo.cn')):
        return (platform_hint or '微博'), {**headers, 'Referer': 'https://weibo.com/'}
    if any(k in host for k in ('xhscdn.com', 'xiaohongshu.com')):
        return (platform_hint or '小红书'), {**headers, 'Referer': 'https://www.xiaohongshu.com/'}
    if platform_hint == 'TikTok' or any(host == domain or host.endswith('.' + domain)
            for domain in ('tiktok.com', 'tiktokcdn.com', 'tiktokcdn-us.com', 'ibytedtos.com')):
        return ('TikTok', {**headers, 'Referer': 'https://www.tiktok.com/'})
    if any(k in host for k in ('douyinpic.com', 'byteimg.com', 'douyincdn.com', 'douyin.com', 'iesdouyin.com')):
        return (platform_hint or '抖音'), {**headers, 'Referer': 'https://www.douyin.com/'}
    if any(k in host for k in ('yximgs.com', 'kuaishou.com', 'kwimgs.com')):
        return (platform_hint or '快手'), {**headers, 'Referer': 'https://www.kuaishou.com/'}
    if any(k in host for k in ('cdninstagram.com', 'instagram.com')):
        return (platform_hint or 'Instagram'), {**headers, 'Referer': 'https://www.instagram.com/'}
    if any(k in host for k in ('fbcdn.net', 'facebook.com')):
        return (platform_hint or 'Facebook'), {**headers, 'Referer': 'https://www.facebook.com/'}
    if any(k in host for k in ('twimg.com', 'x.com', 'twitter.com')):
        return (platform_hint or 'X (Twitter)'), {**headers, 'Referer': 'https://x.com/'}
    if platform_hint == 'Reddit' or any(k in host for k in ('redd.it', 'reddit.com', 'redditmedia.com', 'redditstatic.com')):
        return (platform_hint or 'Reddit'), {**headers, 'Referer': 'https://www.reddit.com/'}
    if platform_hint == 'YouTube' or any(k in host for k in ('ytimg.com', 'ggpht.com', 'googleusercontent.com', 'youtube.com')):
        return (platform_hint or 'YouTube'), {**headers, 'Referer': 'https://www.youtube.com/'}
    if platform_hint == '小黑盒' or any(k in host for k in ('xiaoheihe.cn', 'heybox.cn', 'max-c.com', 'maxjia.com')):
        return (platform_hint or '小黑盒'), {**headers, 'Referer': 'https://www.xiaoheihe.cn/'}
    return (platform_hint or ''), headers
