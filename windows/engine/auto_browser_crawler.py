"""全平台无头自动探测爬取模块：替代所有手动进入浏览器的媒体捕获流程。"""
from __future__ import annotations

import hashlib
import os
import time
from urllib.parse import parse_qs, urlsplit

from core.config import config
from core.custom_cookies import custom_cookie_generation
from core.models import FormatOption, VideoMetadata
from core.session_store import DOMAINS, sessions
from engine.automatic_douyin import capture_gate, capture_page, scope as page_scope
from engine.quality import label


def is_enabled() -> bool:
    return os.environ.get('OMNI_AUTOMATIC_BROWSER', 'on').lower() != 'off'


def _extract_identity(url: str, site: str) -> str:
    from engine.media_resolver import content_id
    if site == '小黑盒':
        parts = urlsplit(url)
        link_id = (parse_qs(parts.query).get('link_id') or [''])[0].strip()
        if link_id:
            return link_id
        tail = parts.path.rstrip('/').rsplit('/', 1)[-1]
        return tail if tail.isdigit() else ''
    return content_id(url, site) or ''


def crawl_video_raw(url: str, site: str, cancel=None, budget: float = 12.0) -> dict:
    """无头自动爬取目标视频页面的流地址与规格字典。"""
    if not is_enabled():
        raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 自动页面探测已禁用')
    identity = _extract_identity(url, site)
    initial_scope = page_scope(site)
    with capture_gate(cancel):
        result, status = capture_page(url, site, identity, initial_scope, mode='video', cancel=cancel, budget=budget)
    if not result or not result.get('formats'):
        if status == 'AUTH_REQUIRED':
            raise RuntimeError('[AUTH_REQUIRED] 目标平台需要登录后访问，请在「设置 → 账号」更新会话后重试')
        if status == 'CHALLENGE_REQUIRED':
            raise RuntimeError('[CHALLENGE_REQUIRED] 目标平台触发安全验证，请稍后重试或更新会话')
        raise RuntimeError('[MEDIA_UNCONFIRMED] 自动页面探测未发现可用视频源')
    result = dict(result)
    result['access_evidence'] = [f'AUTO_CRAWL_{status}']
    return result


def crawl_video_metadata(url: str, site: str, cancel=None, budget: float = 12.0) -> VideoMetadata:
    """全平台无头自动探测视频并构建标准 VideoMetadata，同时写入 PlatformEngine._sources 缓存。"""
    from engine.platforms import PlatformEngine, normalize
    from engine.size_helper import resolve_format_size_fields

    raw = normalize(url)
    result = crawl_video_raw(raw, site, cancel=cancel, budget=budget)
    identifier = str(result.get('id') or _extract_identity(raw, site) or 'auto')
    title = str(result.get('title') or identifier).strip() or identifier
    author = str(result.get('uploader') or '').strip()
    thumbnail = str(result.get('thumbnail') or '').strip()
    dur_sec = float(result.get('duration') or 0)

    formats, urls = [], []
    for item in result.get('formats') or []:
        source = item.get('url') or ''
        if not source or source in urls:
            continue
        w, h = int(item.get('width') or 0), int(item.get('height') or 0)
        kbps = float(item.get('bitrateKbps') or item.get('tbr') or 0)
        sz_bytes, sz_src, sz_text = resolve_format_size_fields(
            exact_bytes=item.get('sizeBytes') or item.get('size'),
            bitrate_kbps=kbps,
            duration_sec=dur_sec,
        )
        fid = 'auto_' + hashlib.sha256(source.encode()).hexdigest()[:20]
        urls.append(source)
        formats.append(
            FormatOption(
                formatId=fid,
                resolutionLabel=label(w, h) if (w or h) else '源视频（尺寸未知）',
                width=w,
                height=h,
                fps=int(item.get('fps') or 0),
                vcodec=str(item.get('vcodec') or ''),
                dynamicRange=str(item.get('dynamicRange') or item.get('dynamic_range') or ''),
                videoBitrateKbps=kbps,
                sizeBytes=sz_bytes,
                sizeSource=sz_src,
                approximateSize=sz_text,
                dimensionsVerified=bool(item.get('dimensions_verified')),
                note=str(item.get('format_note') or '自动探测直连'),
            )
        )
    if not formats:
        raise RuntimeError('[MEDIA_UNCONFIRMED] 自动页面探测未发现可用视频源')

    pairs = sorted(
        zip(formats, urls),
        key=lambda pair: (pair[0].width * pair[0].height, pair[0].video_bitrate_kbps, pair[0].fps),
        reverse=True,
    )
    formats, urls = [f for f, _ in pairs], [u for _, u in pairs]

    generation = sessions.status(site)['generation'] if site in DOMAINS else 'none:0'
    cache_scope = (config.proxy_url, custom_cookie_generation(raw))
    PlatformEngine._sources[raw] = {
        'urls': urls,
        'formats': formats,
        'site': site,
        'frames': None,
        'id': identifier,
        'generation': generation,
        'scope': cache_scope,
        'referer': raw,
        'created': time.monotonic(),
    }
    return VideoMetadata(
        url=raw,
        title=title,
        author=author,
        thumbnailUrl=thumbnail,
        siteName=site,
        availableVideoFormats=formats,
        mediaId=identifier,
        expectedDurationMs=int(round(dur_sec * 1000)) if dur_sec > 0 else 0,
        accessEvidence=result.get('access_evidence', []),
    )


def crawl_images(url: str, site: str, cancel=None, budget: float = 12.0) -> dict:
    """全平台无头自动探测图文帖子并返回 ImageEngine 兼容结构。"""
    if not is_enabled():
        raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 自动页面探测已禁用')
    from engine.media_resolver import resource

    identity = _extract_identity(url, site)
    initial_scope = page_scope(site)
    with capture_gate(cancel):
        result, status = capture_page(url, site, identity, initial_scope, mode='images', cancel=cancel, budget=budget)
    if not result or not result.get('images'):
        if status == 'AUTH_REQUIRED':
            raise RuntimeError('[AUTH_REQUIRED] 目标平台需要登录后查看，请在「设置 → 账号」更新会话后重试')
        if status == 'CHALLENGE_REQUIRED':
            raise RuntimeError('[CHALLENGE_REQUIRED] 目标平台触发安全验证，请稍后重试或更新会话')
        raise RuntimeError('[NO_MEDIA] 自动页面探测未发现可导出的图片资源')

    cid = str(result.get('id') or identity or 'auto')
    resources, seen = [], set()
    for idx, img in enumerate(result.get('images') or []):
        item = resource(
            img.get('url'),
            cid,
            site,
            int(img.get('width') or 0),
            int(img.get('height') or 0),
            bool(img.get('original', True)),
            identifier=f'p{idx}',
        )
        if item and item['id'] not in seen:
            seen.add(item['id'])
            resources.append(item)
    if not resources:
        raise RuntimeError('[NO_MEDIA] 自动页面探测未取得有效图片链接')

    return {
        'platform': site,
        'url': url,
        'contentId': cid,
        'contentKind': 'IMAGE_POST',
        'title': str(result.get('title') or cid)[:240],
        'author': str(result.get('author') or ''),
        'resources': resources,
        'route': 'auto_browser',
        'resolvedAt': int(time.time() * 1000),
    }
