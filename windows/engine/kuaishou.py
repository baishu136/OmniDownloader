"""Parse the target Kuaishou Apollo photo entity, never recommendation URLs."""
import json
import re
from urllib.parse import urlsplit


def parse_page(text, url):
    from yt_dlp.utils import js_to_json
    match = re.search(r'/(?:short-video|photo)/([^/?]+)', urlsplit(url).path)
    if not match: raise RuntimeError('[MEDIA_ID_MISMATCH] 未确认快手作品ID')
    identifier = match[1]
    marker = re.search(r'(?:window\.)?__APOLLO_STATE__\s*=', text)
    if not marker:
        # 兼容 H5 分享页的 window.INIT_STATE，严格匹配目标 photoId，绝不采信推荐流
        init_marker = re.search(r'(?:window\.)?INIT_STATE\s*=', text)
        if not init_marker:
            raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 快手静态页未返回内容，将自动切换页面探测')
        init_end = text.find('</script>', init_marker.end())
        init_payload = text[init_marker.end():init_end if init_end >= 0 else None].strip()
        if len(init_payload) > 4 * 1024 * 1024:
            raise RuntimeError('[EXTRACTOR_CHANGED] 快手页面状态过大')
        try:
            init_state = json.JSONDecoder().raw_decode(js_to_json(init_payload))[0]
        except (ValueError, TypeError) as error:
            raise RuntimeError('[EXTRACTOR_CHANGED] 无法读取快手页面状态') from error
        return _parse_init_state(init_state, identifier)
    end = text.find('</script>', marker.end())
    payload = text[marker.end():end if end >= 0 else None].strip()
    if len(payload) > 4 * 1024 * 1024: raise RuntimeError('[EXTRACTOR_CHANGED] 快手页面状态过大')
    try: state = json.JSONDecoder().raw_decode(js_to_json(payload))[0]
    except (ValueError, TypeError) as error: raise RuntimeError('[EXTRACTOR_CHANGED] 无法读取快手页面状态') from error
    entities = state.get('defaultClient') or state
    photo = entities.get('VisionVideoDetailPhoto:' + identifier) or {}
    if photo.get('id') != identifier: raise RuntimeError('[MEDIA_ID_MISMATCH] 页面没有目标快手作品，拒绝推荐视频')
    def unwrap(value):
        if not isinstance(value, dict): return {}
        if value.get('type') == 'json': return value.get('json') if isinstance(value.get('json'), dict) else {}
        if value.get('type') == 'id': return entities.get(value.get('id')) or {}
        return value
    def valid(source):
        if not isinstance(source, str): return False
        p = urlsplit(source)
        return p.scheme in ('https', 'http') and p.hostname and not p.username
    formats = []
    def append(manifest, codec):
        for adaptation in manifest.get('adaptationSet') or []:
            for item in adaptation.get('representation') or []:
                backup = item.get('backupUrl') or []
                if isinstance(backup, str): backup = [backup]
                for source in [item.get('url')] + backup:
                    if not valid(source) or any(f['url'] == source for f in formats): continue
                    formats.append(dict(url=source, width=int(item.get('width') or 0), height=int(item.get('height') or 0),
                                        fps=int(float(item.get('frameRate') or 0)), vcodec=item.get('codecs') or codec))
    for codec, value in unwrap(photo.get('videoResource')).items():
        if isinstance(value, dict): append(value, codec)
    append(unwrap(photo.get('manifest')), 'h264')
    append(unwrap(photo.get('manifestH265')), 'hevc')
    if not formats:
        formats = [dict(url=photo[key], width=0, height=0, fps=0, vcodec='unknown')
                   for key in ('photoUrl', 'photoH265Url') if valid(photo.get(key))]
    if not formats: raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 目标作品静态页未返回媒体，将自动切换页面探测')
    return dict(id=identifier, title=photo.get('caption') or identifier, thumbnail=photo.get('coverUrl') or '',
                duration_ms=int(photo.get('duration') or 0), formats=formats)


def _parse_init_state(state, identifier):
    """从 H5 分享页 window.INIT_STATE 中严格按 photoId 匹配提取目标快手视频。"""
    def _valid(source):
        if not isinstance(source, str): return False
        p = urlsplit(source)
        return p.scheme in ('https', 'http') and bool(p.hostname) and not p.username

    def _find_photo(node, depth=0):
        if depth > 8: return None
        if isinstance(node, dict):
            pid = str(node.get('photoId') or node.get('id') or '')
            if pid == identifier and (node.get('mainMvUrls') or node.get('photoUrl')):
                return node
            for v in node.values():
                hit = _find_photo(v, depth + 1)
                if hit is not None: return hit
        elif isinstance(node, list):
            for v in node:
                hit = _find_photo(v, depth + 1)
                if hit is not None: return hit
        return None

    photo = _find_photo(state)
    if not photo:
        raise RuntimeError('[MEDIA_ID_MISMATCH] 页面没有目标快手作品，拒绝推荐视频')
    formats = []
    def _add(url_val, codec='h264'):
        if _valid(url_val) and not any(f['url'] == url_val for f in formats):
            formats.append(dict(url=url_val, width=0, height=0, fps=0, vcodec=codec))
    for key, codec in (('mainMvUrls', 'h264'), ('mainMvUrlsH265', 'hevc')):
        for item in photo.get(key) or []:
            _add(item.get('url') if isinstance(item, dict) else item, codec)
    for key, codec in (('photoUrl', 'h264'), ('photoH265Url', 'hevc')):
        _add(photo.get(key), codec)
    if not formats:
        raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 目标作品静态页未返回媒体，将自动切换页面探测')
    cover_list = photo.get('coverUrls') or []
    thumb = (cover_list[0].get('url') if cover_list and isinstance(cover_list[0], dict) else '') or photo.get('coverUrl') or ''
    return dict(id=identifier, title=photo.get('caption') or identifier, thumbnail=thumb,
                duration_ms=int(photo.get('duration') or 0), formats=formats)
