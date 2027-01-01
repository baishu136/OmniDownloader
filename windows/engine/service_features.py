"""Discover the installed engine and check official Windows releases."""
import functools
import re
import time
from urllib.parse import urlsplit
import requests
import yt_dlp

VERSION = '1.0.1'


def compatible_login_service(schema):
    """Do not silently redirect a newly started client to the old Google flow."""
    info = schema.get('info', {}) if isinstance(schema, dict) else {}
    if not isinstance(info, dict): return False
    if info.get('title') != 'OmniDownloader API': return False
    match = re.fullmatch(r'v?(\d+)\.(\d+)\.(\d+)', str(info.get('version', '')))
    if not match:
        return False
    version = tuple(map(int, match.groups()))
    return (1, 0, 0) <= version < (1, 7, 0) or version >= (1, 7, 63)


@functools.lru_cache(maxsize=1)
def extractor_catalog():
    from yt_dlp.extractor import gen_extractor_classes
    return sorted(
        {ie.IE_NAME for ie in gen_extractor_classes() if ie.working() and not ie.IE_NAME.startswith('generic')},
        key=str.casefold,
    )


_ALLOWED_RELEASE_PREFIX = 'https://github.com/baishu136/OmniDownloader/releases/download/'
_WINUI_PORTABLE_RE = re.compile(r'^OmniDownloader-\d+\.\d+\.\d+-Windows-x64\.zip$', re.IGNORECASE)
_SHA256_SUM_NAME_RE = re.compile(r'^SHA256SUMS(?:-[\w.]+)?\.txt$', re.IGNORECASE)


def _parse_version_tuple(raw):
    match = re.fullmatch(r'v?(\d+)\.(\d+)\.(\d+)', str(raw or '').strip())
    if not match:
        return None
    return tuple(map(int, match.groups())), '.'.join(match.groups())


def _is_safe_release_url(url):
    return bool(url) and urlsplit(url).hostname == 'github.com' and url.startswith(_ALLOWED_RELEASE_PREFIX)


def _fetch_sha256_for_asset(sha_url, asset_name, proxies=None):
    if not _is_safe_release_url(sha_url):
        return ''
    try:
        resp = requests.get(sha_url, headers={'Accept': 'text/plain'}, proxies=proxies, timeout=10)
        resp.raise_for_status()
        for line in resp.text.splitlines():
            parts = line.strip().split()
            if len(parts) >= 2 and re.fullmatch(r'[0-9a-fA-F]{64}', parts[0]):
                target_name = parts[-1].lstrip('*').split('/')[-1]
                if target_name == asset_name:
                    return parts[0].lower()
    except Exception:
        pass
    return ''


def select_update(releases, target='web', current_version=None):
    parsed_current = _parse_version_tuple(current_version or VERSION)
    if parsed_current is None:
        parsed_current = _parse_version_tuple(VERSION)
    current_tuple, _ = parsed_current

    for release in releases:
        if release.get('draft') or release.get('prerelease'):
            continue
        parsed_tag = _parse_version_tuple(release.get('tag_name', ''))
        if not parsed_tag:
            continue
        tag_tuple, normalized_version = parsed_tag
        # GitHub returns newest releases first. Windows restarted numbering at
        # v1.0.0; earlier multi-platform tags (e.g. v1.7.65) are older builds.
        if target == 'winui' and tag_tuple == (1, 0, 0) and current_tuple >= tag_tuple:
            break
        if tag_tuple <= current_tuple:
            continue

        assets = release.get('assets', [])
        if target == 'winui':
            asset = next(
                (item for item in assets if _WINUI_PORTABLE_RE.fullmatch(str(item.get('name') or ''))),
                None,
            )
            url = asset.get('browser_download_url', '') if asset else ''
            if not _is_safe_release_url(url):
                continue
            sha_asset = next(
                (item for item in assets if _SHA256_SUM_NAME_RE.fullmatch(str(item.get('name') or ''))),
                None,
            )
            sha_url = sha_asset.get('browser_download_url', '') if sha_asset else ''
            if sha_url and not _is_safe_release_url(sha_url):
                sha_url = ''
            return {
                'version': normalized_version,
                'url': url,
                'assetName': str(asset.get('name') or ''),
                'size': int(asset.get('size') or 0),
                'sha256Url': sha_url,
                'sha256': '',
                'releaseNotes': str(release.get('body') or '')[:4000],
                'publishedAt': str(release.get('published_at') or ''),
                'htmlUrl': str(release.get('html_url') or ''),
            }

        asset = next((item for item in assets
                      if item.get('name', '').startswith('OmniDownloader_Web')
                      and item['name'].endswith('.zip')), None)
        url = asset.get('browser_download_url', '') if asset else ''
        if _is_safe_release_url(url):
            return {'version': normalized_version, 'url': url}
    return None


_update_cache = None
_update_caches = {}


def check_update(target='web', current_version=None, proxy_url='', force=False):
    global _update_cache
    parsed_current = _parse_version_tuple(current_version or VERSION)
    if parsed_current is None:
        parsed_current = _parse_version_tuple(VERSION)
    _, current_str = parsed_current
    clean_proxy = str(proxy_url or '').strip()
    cache_key = (target, current_str, clean_proxy)

    if not force:
        if target == 'web' and not current_version and not clean_proxy and _update_cache and time.monotonic() - _update_cache[0] < 3600:
            return _update_cache[1]
        cached = _update_caches.get(cache_key)
        if cached and time.monotonic() - cached[0] < 3600:
            return cached[1]

    proxies = {'http': clean_proxy, 'https': clean_proxy} if clean_proxy else None
    response = requests.get('https://api.github.com/repos/baishu136/OmniDownloader/releases',
                            headers={'Accept': 'application/vnd.github+json'}, proxies=proxies, timeout=12)
    response.raise_for_status()
    selected = select_update(response.json(), target=target, current_version=current_str)
    if selected and target == 'winui' and selected.get('sha256Url'):
        selected['sha256'] = _fetch_sha256_for_asset(selected['sha256Url'], selected.get('assetName', ''), proxies=proxies)
    result = {'currentVersion': current_str, 'update': selected}
    now = time.monotonic()
    _update_caches[cache_key] = (now, result)
    if target == 'web' and not current_version and not clean_proxy:
        _update_cache = (now, result)
    return result


_NON_VIDEO_EXTS = {'jpg', 'jpeg', 'png', 'webp', 'avif', 'gif', 'bmp', 'mhtml'}


def has_video(format):
    ext = str(format.get('ext') or '').strip().lower()
    fid = str(format.get('format_id') or '').strip().lower()
    # 排除微博 scrubber_hd 等雪碧图/预览图格式，避免混入视频清晰度列表
    if ext in _NON_VIDEO_EXTS or 'scrubber' in fid or format.get('vcodec') == 'images':
        return False
    return not format.get('has_drm') and urlsplit(format.get('url') or '').scheme in ('http', 'https') and (
        format.get('vcodec') not in ('none', None, '') or format.get('height') or format.get('width')
        or (format.get('vcodec') != 'none' and ext in ('mp4', 'webm', 'mkv', 'mov', 'flv', 'ts', 'avi', 'ogv')))
