"""Session-aware extraction and explicit per-media quality selection."""
import asyncio
from core.resource_budget import below_normal
import copy
import os
import hashlib
import shutil
import logging
from pathlib import Path
import re
import threading
import time
from urllib.parse import parse_qs, urlencode, urlsplit, urlunsplit
import yt_dlp
from engine.subprocess_util import install_yt_dlp_no_window_guard

install_yt_dlp_no_window_guard()
from core.models import VideoMetadata, FormatOption, DownloadType, TaskStatus
from core.config import config
from core.session_store import sessions, DOMAINS
from core.custom_cookies import cookie_file_for, custom_cookie_generation
from engine.ffmpeg_helper import get_ffmpeg_path, FFmpegHelper
from engine.quality import choose, label, score, height_from_legacy
from engine.media_errors import sanitize
from engine.media_verifier import verify, probe as probe_output


def format_duration(seconds):
    if not seconds: return ''
    m, s = divmod(int(seconds), 60)
    h, m = divmod(m, 60)
    return f'{h:02}:{m:02}:{s:02}' if h else f'{m:02}:{s:02}'


def format_bytes(value):
    return f'{value / 1048576:.1f} MB' if value else ''


_WINDOWS_RESERVED_NAMES = {
    'CON', 'PRN', 'AUX', 'NUL',
    *(f'COM{i}' for i in range(1, 10)),
    *(f'LPT{i}' for i in range(1, 10)),
}


def clean_media_title(title):
    """清洗媒体标题为安全文件名，过滤控制字符、末尾点号与 Windows 保留设备名。"""
    title = re.sub(r'https?://\S+', '', title or '')
    cleaned = re.sub(r'[\\/:*?"<>|\x00-\x1f]', '_', title).strip('. ')[:80]
    if not cleaned or cleaned in ('.', '..'):
        return 'video'
    if cleaned.upper() in _WINDOWS_RESERVED_NAMES:
        return f'_{cleaned}'
    return cleaned


extract_height_from_label = height_from_legacy


class YtDlpSafeLogger:
    def debug(self, msg): logging.getLogger('omni.ytdlp').debug(sanitize(msg))
    def info(self, msg): logging.getLogger('omni.ytdlp').info(sanitize(msg))
    def warning(self, msg): logging.getLogger('omni.ytdlp').warning(sanitize(msg))
    def error(self, msg): logging.getLogger('omni.ytdlp').error(sanitize(msg))


class YtDlpEngine:
    _cache = {}
    _lock = threading.RLock()

    _STALE_DOWNLOAD_KEYS = (
        'requested_formats', 'requested_downloads', 'requested_subtitles', 'requested_entries',
        'filepath', '_filename', 'filename',
    )
    _STALE_FORMAT_KEYS = (
        'format', 'format_id', 'ext', 'protocol', 'url', 'manifest_url',
        'resolution', 'width', 'height', 'fps', 'vcodec', 'acodec',
        'tbr', 'abr', 'vbr', 'asr', 'filesize', 'filesize_approx',
        'dynamic_range', 'aspect_ratio',
    )

    @classmethod
    def _prepare_download_info(cls, info):
        """清理 yt-dlp 预提取阶段遗留的流选择字段，避免后续单流下载时拼接双流 URL 触发 404。

        extract_info(download=False) 若自动选中音视频分离流会在顶层写入 requested_formats，
        再次调用 process_ie_result(download=True) 下载单一封装流时，yt-dlp 会将其覆盖为
        '\\n'.join(f['url'] ...) 并导致 HTTP 404。
        """
        cleaned = copy.deepcopy(info)
        for key in list(cleaned.keys()):
            if key.startswith('__') or key in cls._STALE_DOWNLOAD_KEYS:
                cleaned.pop(key, None)
        if cleaned.get('formats'):
            for key in cls._STALE_FORMAT_KEYS:
                cleaned.pop(key, None)
        return cleaned

    @classmethod
    def _build_ydl_opts(cls, proxy_url='', extra_headers=None, *, site='', client_plan=(), has_cookies=False):
        from engine.auth_policy import (
            build_youtube_extractor_args,
            detect_local_pot_provider,
            discover_js_runtimes,
            read_configured_po_tokens,
        )
        opts = {'quiet': True, 'no_warnings': False, 'ignoreerrors': False,
                'socket_timeout': 15, 'logger': YtDlpSafeLogger(), 'retries': 2,
                'fragment_retries': 2, 'concurrent_fragment_downloads': 4,
                'buffersize': 262144, 'noplaylist': True, 'format_sort': ['res', 'fps']}
        if get_ffmpeg_path(): opts['ffmpeg_location'] = get_ffmpeg_path()
        if proxy_url: opts['proxy'] = proxy_url.strip()
        if extra_headers: opts['http_headers'] = extra_headers
        runtimes = discover_js_runtimes(Path(__file__).resolve().parents[1])
        if runtimes: opts['js_runtimes'] = runtimes
        if site == 'YouTube' or client_plan:
            po_tokens = read_configured_po_tokens()
            pot_provider = detect_local_pot_provider()
            ext_args = build_youtube_extractor_args(
                client_plan,
                has_cookies=has_cookies,
                po_tokens=po_tokens,
                pot_provider=pot_provider,
            )
            if ext_args:
                opts['extractor_args'] = ext_args
        return opts

    @staticmethod
    def _identity(raw):
        parts = urlsplit(raw)
        query = parse_qs(parts.query, keep_blank_values=True)
        media = query.pop('omni_media', [''])[0]
        return urlunsplit(parts._replace(query=urlencode(query, doseq=True))), media

    @classmethod
    def _key(cls, raw, site):
        generation = sessions.status(site)['generation'] if site in DOMAINS else 0
        return raw, site, generation, config.proxy_url, custom_cookie_generation(raw)

    @classmethod
    def _resolve(cls, raw, site, ydl):
        key = cls._key(raw, site)
        with cls._lock: cached = cls._cache.get(key)
        if cached and time.monotonic() - cached[0] < 600:
            return copy.deepcopy(cached[1])
        url, media = cls._identity(raw)
        try:
            if site == 'Pinterest':
                from engine.media_resolver import resolve_site_video
                info = resolve_site_video(url, site, ydl.params.get('cookiefile'), ydl.params.get('proxy', ''))
            elif site == 'YouTube':
                info = cls._resolve_youtube_with_fallback(url, ydl)
            else: info = ydl.extract_info(url, download=False)
        except yt_dlp.utils.DownloadError as exc:
            from engine.media_errors import code
            if site == 'Instagram' and code(exc) == 'NETWORK_ERROR':
                time.sleep(.8)
                info = ydl.extract_info(url, download=False)
                if not info: raise RuntimeError('[MEDIA_UNCONFIRMED] 重试后仍未取得目标媒体')
                with cls._lock: cls._cache[key] = (time.monotonic(), copy.deepcopy(info))
                return info
            err_lower = str(exc).lower()
            if ydl.params.get('cookiefile') and (
                'none of these impersonate targets are available' in err_lower
                or ('attempting impersonation' in err_lower and 'impersonate' in err_lower)
            ):
                # 缺失 impersonate 后端时，任意带 Cookie 平台优先剥离登录态尝试公开匿名解析一次
                anon_opts = cls._build_ydl_opts(proxy_url=ydl.params.get('proxy', ''), site=site, has_cookies=False)
                anon_opts['noplaylist'] = ydl.params.get('noplaylist', True)
                try:
                    with yt_dlp.YoutubeDL(anon_opts) as anon_ydl:
                        info = anon_ydl.extract_info(url, download=False)
                except yt_dlp.utils.DownloadError:
                    info = None
                if info:
                    with cls._lock: cls._cache[key] = (time.monotonic(), copy.deepcopy(info))
                    return info
                raise
            if site == 'Reddit':
                from engine.reddit_video import is_reddit_api_blocked, resolve_reddit_video
                if is_reddit_api_blocked(str(exc)):
                    info = resolve_reddit_video(url, proxy=ydl.params.get('proxy', ''))
                    with cls._lock: cls._cache[key] = (time.monotonic(), copy.deepcopy(info))
                    return info
            if site != 'X (Twitter)' or not any(value in err_lower for value in ('no video could be found', '429', 'timed out', '502', '503', 'connection reset', 'connection aborted', 'remote end closed', 'unexpected_eof', 'server disconnected')): raise
            # A new public request avoids cached _selected_api and logged-in GraphQL preflight.
            from engine.media_resolver import resolve_x_video
            info = resolve_x_video(url, proxy=ydl.params.get('proxy', ''))
        if not info: raise RuntimeError('[MEDIA_UNCONFIRMED] 本次未取得媒体')
        entries = [e for e in (info.get('entries') or []) if e]
        if media:
            info = next((e for e in entries if str(e.get('id')) == media), info if str(info.get('id')) == media else None)
            if not info: raise RuntimeError('[MEDIA_ID_MISMATCH] 原媒体已不可定位')
        with cls._lock:
            if len(cls._cache) >= 128: cls._cache.clear()
            cls._cache[key] = (time.monotonic(), copy.deepcopy(info))
        return info

    @classmethod
    def _resolve_youtube_with_fallback(cls, url, ydl):
        """按 Cookie 匹配规则执行有界 YouTube 客户端回退与 PO Token 探测刷新。"""
        from engine.auth_policy import (
            YOUTUBE_ANON_CLIENT_PLANS,
            YOUTUBE_AUTH_CLIENT_PLANS,
            detect_local_pot_provider,
            should_retry_youtube_client,
            token_cache,
        )
        from engine.media_errors import code as classify_code

        has_cookies = bool(ydl.params.get('cookiefile'))
        plans = list(YOUTUBE_AUTH_CLIENT_PLANS if has_cookies else YOUTUBE_ANON_CLIENT_PLANS)[:3]
        last_exc = None
        for idx, plan in enumerate(plans):
            if idx == 0:
                engine_opts = dict(ydl.params)
            else:
                engine_opts = cls._build_ydl_opts(
                    proxy_url=ydl.params.get('proxy', ''),
                    site='YouTube',
                    client_plan=plan,
                    has_cookies=has_cookies,
                )
                if ydl.params.get('cookiefile'):
                    engine_opts['cookiefile'] = ydl.params['cookiefile']
                engine_opts['noplaylist'] = ydl.params.get('noplaylist', True)
            try:
                if idx == 0:
                    return ydl.extract_info(url, download=False)
                with yt_dlp.YoutubeDL(engine_opts) as fallback_ydl:
                    return fallback_ydl.extract_info(url, download=False)
            except yt_dlp.utils.DownloadError as exc:
                last_exc = exc
                err_text = str(exc)
                if classify_code(err_text) == 'TOKEN_MISSING':
                    token_cache.invalidate('yt_pot_provider_probe')
                    detect_local_pot_provider(force_refresh=True)
                if not should_retry_youtube_client(err_text):
                    raise
        # 登录态遇 PO Token / Bot-Check 时允许匿名回退一次，但不伪装成登录成功
        if has_cookies and last_exc is not None and should_retry_youtube_client(str(last_exc)):
            anon_opts = cls._build_ydl_opts(
                proxy_url=ydl.params.get('proxy', ''),
                site='YouTube',
                client_plan=('tv_samsung', 'visionos', 'web'),
                has_cookies=False,
            )
            anon_opts['noplaylist'] = ydl.params.get('noplaylist', True)
            try:
                with yt_dlp.YoutubeDL(anon_opts) as anon_ydl:
                    return anon_ydl.extract_info(url, download=False)
            except yt_dlp.utils.DownloadError:
                pass
        if last_exc is not None:
            raise last_exc
        raise RuntimeError('[MEDIA_UNCONFIRMED] 未取得 YouTube 媒体信息')

    @classmethod
    async def extract(cls, raw_url, site_name=''):
        return await asyncio.to_thread(below_normal, cls._extract_sync, raw_url, site_name)

    @classmethod
    def _extract_sync(cls, raw_url, site_name=''):
        with cookie_file_for(site_name, raw_url) as cookie:
            opts = cls._build_ydl_opts(config.proxy_url, site=site_name, has_cookies=bool(cookie))
            opts['noplaylist'] = False
            if site_name == '网络视频': opts['playlistend'] = 100
            if cookie: opts['cookiefile'] = cookie
            with yt_dlp.YoutubeDL(opts) as ydl:
                info = cls._resolve(raw_url, site_name, ydl)
                entries = [e for e in (info.get('entries') or []) if e]
                if not entries: return cls._metadata(info, raw_url, site_name)
                children = []
                for entry in entries[:100] if site_name == '网络视频' else entries[:200]:
                    if site_name in ('X (Twitter)', '微博', '网络视频'):
                        parts = urlsplit(raw_url)
                        query = parse_qs(parts.query); query['omni_media'] = [str(entry['id'])]
                        child = urlunsplit(parts._replace(query=urlencode(query, doseq=True)))
                    else: child = entry.get('webpage_url') or entry.get('original_url') or entry.get('url')
                    if not child: continue
                    from engine.service_features import has_video
                    if site_name in ('网络视频', '微博') and not any(has_video(f) for f in entry.get('formats', [])): continue
                    with cls._lock: cls._cache[cls._key(child, site_name)] = (time.monotonic(), copy.deepcopy(entry))
                    children.append(cls._metadata(entry, child, site_name))
                if not children: raise RuntimeError('[NO_MEDIA] 合集没有可定位的媒体')
                return children[0].model_copy(update={'multi_media_list': children})

    @classmethod
    def _metadata(cls, info, url, site):
        from engine.service_features import has_video
        from engine.size_helper import resolve_format_size_fields
        dur_sec = float(info.get('duration') or 0)
        video, audio = [], []
        best_audio_bytes, best_audio_source = None, 'unknown'
        best_m4a_bytes, best_m4a_source = None, 'unknown'
        best_webm_bytes, best_webm_source = None, 'unknown'

        for f in sorted(info.get('formats') or [], key=score, reverse=True):
            if f.get('has_drm'): continue
            w, h = int(f.get('width') or 0), int(f.get('height') or 0)
            ext_val = str(f.get('ext') or '').strip().lower()
            if f.get('vcodec') == 'none':
                abr = float(f.get('abr') or f.get('tbr') or 0)
                sz_bytes, sz_src, sz_text = resolve_format_size_fields(
                    exact_bytes=f.get('filesize'),
                    approx_bytes=f.get('filesize_approx'),
                    bitrate_kbps=abr,
                    duration_sec=dur_sec,
                )
                ext_val = f.get('ext') or 'm4a'
                audio.append(FormatOption(
                    formatId=str(f['format_id']),
                    resolutionLabel='音频',
                    isAudioOnly=True,
                    ext=ext_val,
                    acodec=f.get('acodec') or '',
                    videoBitrateKbps=round(abr, 1) if abr > 0 else 0,
                    sizeBytes=sz_bytes,
                    sizeSource=sz_src,
                    approximateSize=sz_text,
                ))
                if sz_bytes and sz_bytes > 0:
                    if best_audio_bytes is None:
                        best_audio_bytes, best_audio_source = sz_bytes, sz_src
                    if ext_val in ('m4a', 'mp4', 'aac') and best_m4a_bytes is None:
                        best_m4a_bytes, best_m4a_source = sz_bytes, sz_src
                    elif ext_val in ('webm', 'opus') and best_webm_bytes is None:
                        best_webm_bytes, best_webm_source = sz_bytes, sz_src
            elif ext_val not in ('jpg', 'jpeg', 'png', 'webp', 'avif', 'gif', 'bmp', 'mhtml') and 'scrubber' not in str(f.get('format_id') or '').lower() and f.get('vcodec') != 'images' and (
                (site in ('网络视频', '微博') and has_video(f)) or w or h or (site == 'X (Twitter)' and 'video.twimg.com/tweet_video/' in f.get('url', ''))
            ):
                tbr = float(f.get('tbr') or f.get('vbr') or 0)
                sz_bytes, sz_src, sz_text = resolve_format_size_fields(
                    exact_bytes=f.get('filesize'),
                    approx_bytes=f.get('filesize_approx'),
                    bitrate_kbps=tbr,
                    duration_sec=dur_sec,
                )
                is_vo = f.get('acodec') == 'none'
                ext_val = f.get('ext') or ''
                aud_b, aud_s = (None, 'unknown')
                if is_vo:
                    if ext_val == 'webm' and best_webm_bytes:
                        aud_b, aud_s = best_webm_bytes, best_webm_source
                    elif ext_val in ('mp4', 'm4v', '') and best_m4a_bytes:
                        aud_b, aud_s = best_m4a_bytes, best_m4a_source
                    elif best_audio_bytes:
                        aud_b, aud_s = best_audio_bytes, best_audio_source
                video.append(FormatOption(
                    formatId=str(f['format_id']),
                    resolutionLabel=label(w, h) if w or h else '源视频（尺寸待确认）',
                    width=w, height=h, fps=int(f.get('fps') or 0), ext=ext_val,
                    vcodec=f.get('vcodec') or '', acodec=f.get('acodec') or '',
                    isVideoOnly=is_vo,
                    approximateSize=sz_text,
                    sizeBytes=sz_bytes,
                    sizeSource=sz_src,
                    audioSizeBytes=aud_b,
                    audioSizeSource=aud_s,
                    videoBitrateKbps=round(tbr, 1) if tbr > 0 else 0,
                    dynamicRange=f.get('dynamic_range') or '',
                    note=' · '.join(filter(None, [f.get('vcodec'), f.get('dynamic_range')])),
                ))
        if not video: raise RuntimeError('[MEDIA_UNCONFIRMED] 未取得真实视频格式')
        return VideoMetadata(url=url, title=info.get('title') or '媒体', author=info.get('uploader') or '',
            isGif=site == 'X (Twitter)' and any('video.twimg.com/tweet_video/' in f.get('url', '') for f in info.get('formats') or []) and not any('ext_tw_video' in f.get('url', '') or 'amplify_video' in f.get('url', '') for f in info.get('formats') or []),
            durationText=format_duration(info.get('duration')), thumbnailUrl=info.get('thumbnail') or '',
            siteName=(info.get('extractor') or site) if site == '网络视频' else site, availableVideoFormats=video, availableAudioFormats=audio,
            mediaId=str(info.get('id', '')), expectedDurationMs=int((info.get('duration') or 0) * 1000))

    @staticmethod
    def workspace(task):
        from engine.ffmpeg_helper import get_task_attempt_id
        base = Path(os.environ.get('OMNI_STATE_DIR') or Path(os.environ.get('LOCALAPPDATA', Path.home())) / 'OmniDownloader') / 'media_tasks' / task.id
        attempt = get_task_attempt_id(task)
        return base / f'attempt_{attempt}' if attempt is not None else base

    @staticmethod
    def signature(task):
        intent = task.quality_selection.model_dump(by_alias=True) if task.quality_selection else {}
        cover = f'|{task.thumbnail_url}' if task.download_type == DownloadType.COVER else ''
        return hashlib.sha256(f'{task.url}|{task.selected_resolution}|{task.selected_video_format_id}|{task.download_type}|{intent}{cover}'.encode()).hexdigest()

    @classmethod
    def has_ready(cls, task):
        import json
        try:
            data = json.loads((cls.workspace(task) / 'ready.json').read_text(encoding='utf-8'))
            return data['signature'] == cls.signature(task) and (cls.workspace(task) / Path(data['file']).name).is_file()
        except (OSError, ValueError, KeyError): return False

    @classmethod
    async def download(cls, task, on_progress, cancel_event):
        try:
            return await asyncio.to_thread(cls._download_sync, task, on_progress, cancel_event)
        except yt_dlp.utils.DownloadError as exc:
            if cancel_event.is_set() or not any(x in str(exc).lower() for x in ('http error 403', 'http error 410', 'url has expired')): raise
            from engine.url_sniffer import UrlSniffer
            site = UrlSniffer.identify_site(task.url)
            if site not in ('X (Twitter)', 'YouTube'): raise
            with cls._lock: cls._cache.pop(cls._key(task.url, site), None)
            on_progress(0, '', '刷新同一媒体地址（仅一次）', TaskStatus.DOWNLOADING)
            return await asyncio.to_thread(cls._download_sync, task, on_progress, cancel_event)

    @classmethod
    def _download_sync(cls, task, on_progress, cancel_event):
        from engine.url_sniffer import UrlSniffer
        import json
        site = UrlSniffer.identify_site(task.url)
        staging = cls.workspace(task)
        staging.mkdir(parents=True, exist_ok=True)
        ready = staging / 'ready.json'
        title = clean_media_title(task.title)
        intent = task.quality_selection.model_dump(by_alias=True) if task.quality_selection else {}
        signature = cls.signature(task)
        source = None
        if ready.is_file():
            data = json.loads(ready.read_text(encoding='utf-8'))
            candidate_path = staging / Path(data['file']).name
            if data['signature'] == signature and candidate_path.is_file(): source = candidate_path
        if source is None and task.download_type == DownloadType.COVER:
            from engine.thumbnail import download_cover_image
            if cancel_event.is_set():
                raise RuntimeError('[CANCELLED] 用户取消')
            # Native UI/rule cover jobs already carry a selected image URL. A
            # generic video extractor plus skip_download would skip that image
            # and never produce a thumbnail or completed media file.
            cover_url = task.thumbnail_url
            if not cover_url:
                opts = cls._build_ydl_opts(config.proxy_url)
                with cookie_file_for(site, task.url) as cookie:
                    if cookie: opts['cookiefile'] = cookie
                    with yt_dlp.YoutubeDL(opts) as ydl:
                        info = cls._resolve(task.url, site, ydl)
                if info.get('entries'):
                    raise RuntimeError('[MEDIA_ID_MISMATCH] 请先选择具体子媒体')
                cover_url = info.get('thumbnail') or next((t['url'] for t in reversed(info.get('thumbnails') or []) if t.get('url')), '')
                if not cover_url and info.get('ext') in ('jpg', 'jpeg', 'png', 'gif', 'webp', 'avif', 'bmp'):
                    cover_url = info.get('url') or ''
            if not cover_url:
                raise RuntimeError('[CONTENT_UNAVAILABLE] 未获取到可用封面图片')
            source = download_cover_image(cover_url, staging, site if site in DOMAINS else '',
                                          on_progress, cancel_event)
            ready.write_text(json.dumps({'signature': signature, 'file': source.name}), encoding='utf-8')
        if source is None:
            with cookie_file_for(site, task.url) as cookie:
                opts = cls._build_ydl_opts(config.proxy_url, site=site, has_cookies=bool(cookie))
                opts.update(outtmpl=str(staging / 'media.%(ext)s'), windowsfilenames=True)
                if getattr(task, 'write_subtitles', False):
                    langs = [x.strip() for x in str(getattr(task, 'subtitle_langs', '') or 'zh-Hans,zh,en').split(',') if x.strip()]
                    opts.update(
                        writesubtitles=True,
                        writeautomaticsub=True,
                        subtitleslangs=langs or ['zh-Hans', 'zh', 'en'],
                        subtitlesformat='srt/vtt/best',
                    )
                final_paths = []
                raw_audio_duration = 0.0
                def hook(data):
                    nonlocal raw_audio_duration
                    if cancel_event.is_set(): raise RuntimeError('[CANCELLED] 用户取消')
                    if data.get('status') == 'finished' and task.download_type == DownloadType.AUDIO_ONLY:
                        downloaded_path = data.get('filename')
                        if downloaded_path and Path(downloaded_path).is_file():
                            try:
                                probed = probe_output(Path(downloaded_path))
                                if probed.get('audio') and float(probed.get('duration') or 0) > 0:
                                    raw_audio_duration = float(probed['duration'])
                            except Exception:
                                pass
                    total = data.get('total_bytes') or data.get('total_bytes_estimate') or 0
                    on_progress(data.get('downloaded_bytes', 0) / total * 90 if total else 0, '', '', TaskStatus.DOWNLOADING)
                def post_hook(data):
                    path = data.get('info_dict', {}).get('filepath')
                    if data.get('status') == 'finished' and path: final_paths.append(Path(path))
                def _no_sleep_if_cancelled(n):
                    if cancel_event.is_set():
                        raise RuntimeError('[CANCELLED] 用户取消')
                    return min(1.5, 0.4 * max(1, int(n or 1)))
                opts['retry_sleep_functions'] = {
                    'http': _no_sleep_if_cancelled,
                    'fragment': _no_sleep_if_cancelled,
                    'file_access': _no_sleep_if_cancelled,
                    'extractor': _no_sleep_if_cancelled,
                }
                opts.update(progress_hooks=[hook], postprocessor_hooks=[post_hook])
                selected, expected_duration, require_audio = None, 0, False
                if cookie: opts['cookiefile'] = cookie
                with yt_dlp.YoutubeDL(opts) as ydl:
                    info = cls._resolve(task.url, site, ydl)
                    if info.get('entries'): raise RuntimeError('[MEDIA_ID_MISMATCH] 请先选择具体子媒体')
                    formats = info.get('formats') or []
                    expected_duration = info.get('duration') or 0
                    if not intent:
                        limit = height_from_legacy(task.selected_resolution)
                        intent = {'mode': 'MAX_HEIGHT' if limit else 'BEST_AVAILABLE', 'maxHeight': limit}
                    exact = task.selected_video_format_id or task.selected_resolution
                    if exact in ('', 'best', 'direct', '默认画质') or height_from_legacy(exact) or exact == info.get('_omni_native_source_id'): exact = ''
                    if task.download_type == DownloadType.AUDIO_ONLY:
                        opts.update(format='bestaudio/best', postprocessors=[{'key': 'FFmpegExtractAudio', 'preferredcodec': task.audio_format.value}])
                    else:
                        selected = choose(formats, intent, exact)
                        fid = str(selected['format_id'])
                        audio_tracks = any(f.get('vcodec') == 'none' for f in formats)
                        require_audio = bool(selected.get('acodec') and selected.get('acodec') != 'none') or audio_tracks
                        gif_source = info.get('ext') == 'gif' or selected.get('vcodec') == 'gif' or bool(info.get('_omni_is_gif')) or '/tweet_video/' in str(selected.get('url', ''))
                        if task.download_type == DownloadType.VIDEO_WITH_AUDIO and selected.get('acodec') == 'none' and not audio_tracks and not gif_source:
                            raise RuntimeError('[NO_AUDIO] 目标未提供音轨，请选择仅视频')
                        if task.download_type == DownloadType.VIDEO_ONLY and not gif_source:
                            # 直接拉取目标纯视频/源流，统一在下方按目标容器执行一次 strip_audio，避免锁死 MP4 与双重拷贝
                            opts['format'] = fid
                        else:
                            opts['format'] = fid if selected.get('acodec') != 'none' or not audio_tracks else f'{fid}+bestaudio'
                            opts['merge_output_format'] = 'mkv' if intent.get('container') == 'auto' else intent.get('container', 'mp4')
                    download_info = cls._prepare_download_info(info)
                    ydl.params.update(opts)
                    result = cls._execute_download_cancelable(
                        opts=opts,
                        download_info=download_info,
                        hook=hook,
                        post_hook=post_hook,
                        cancel_event=cancel_event,
                    )
                    output = result.get('filepath') or result.get('_filename')
                    paths = final_paths + ([Path(output)] if output else [])
                    paths += [Path(f['filepath']) for f in result.get('requested_downloads', []) if f.get('filepath')]
                    source = next((p for p in reversed(paths) if p.is_file() and p.parent.resolve() == staging.resolve()), None)
                    if not source: raise RuntimeError('[POSTPROCESS_FAILED] 引擎未返回已完成媒体文件')
            explicit_container = str((intent or {}).get('container') or getattr(task, 'video_container', '') or '').strip().lower()
            target_container = explicit_container if explicit_container in ('mp4', 'mkv', 'webm') else ''
            if task.download_type == DownloadType.VIDEO_ONLY:
                mute_ext = target_container or (source.suffix.lstrip('.').lower() if source.suffix.lstrip('.').lower() in ('mp4', 'mkv', 'webm') else 'mp4')
                muted = staging / f'muted.{mute_ext}'
                if not asyncio.run(FFmpegHelper.strip_audio(str(source), str(muted))): raise RuntimeError('[POSTPROCESS_FAILED] 移除音轨失败')
                if probe_output(muted)['audio']: raise RuntimeError('[POSTPROCESS_FAILED] 仅视频成品仍包含音轨')
                source = muted
            elif task.download_type == DownloadType.VIDEO_WITH_AUDIO and target_container:
                # 单文件一体流未触发 yt-dlp Merger 时，按用户显式选择的容器补做转封装
                from engine.gif_media import inspect_gif
                if inspect_gif(source) is None and source.suffix.lstrip('.').lower() != target_container:
                    remuxed = staging / f'remuxed.{target_container}'
                    if not asyncio.run(FFmpegHelper.remux_container(str(source), str(remuxed))):
                        raise RuntimeError(f'[POSTPROCESS_FAILED] 重封装为 {target_container} 失败')
                    source = remuxed
            if task.download_type == DownloadType.GIF:
                target = staging / 'result.gif'
                if not asyncio.run(FFmpegHelper.convert_to_gif(str(source), str(target))): raise RuntimeError('[POSTPROCESS_FAILED] GIF转换失败')
                source = target
            else:
                need_audio = (task.download_type == DownloadType.AUDIO_ONLY) or (require_audio and task.download_type == DownloadType.VIDEO_WITH_AUDIO)
                verify_duration = expected_duration
                if task.download_type == DownloadType.AUDIO_ONLY and raw_audio_duration > 0:
                    # 源音轨原生短于视频容器（如片尾静音画面）时，以已完整落盘的原始音轨时长作为转码校验基准。
                    if not expected_duration or (
                        raw_audio_duration <= expected_duration + max(2.0, expected_duration * 0.01)
                        and (expected_duration <= 60 or raw_audio_duration >= expected_duration * 0.5)
                    ):
                        verify_duration = raw_audio_duration
                verify(source, selected, verify_duration, need_audio)
            ready.write_text(json.dumps({'signature': signature, 'file': source.name}), encoding='utf-8')
        if task.download_type in (DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY):
            from engine.gif_media import inspect_gif
            if inspect_gif(source) is not None:
                gif_out_ext = str((intent or {}).get('container') or getattr(task, 'video_container', '') or '').strip().lower()
                if gif_out_ext not in ('mp4', 'mkv', 'webm'):
                    gif_out_ext = 'mp4'
                target = staging / f'animated-source.{gif_out_ext}'
                if not asyncio.run(FFmpegHelper.gif_to_video(str(source), str(target))):
                    raise RuntimeError('[POSTPROCESS_FAILED] GIF 转 MP4 失败，原文件已保留')
                source = target
                ready.write_text(json.dumps({'signature': signature, 'file': source.name}), encoding='utf-8')
        if task.download_type == DownloadType.GIF:
            from engine.gif_media import inspect_gif, verify_gif
            if inspect_gif(source) is None:
                target = staging / ('recovered.gif' if source.name == 'result.gif' else 'result.gif')
                if not asyncio.run(FFmpegHelper.convert_to_gif(str(source), str(target))):
                    raise RuntimeError('[POSTPROCESS_FAILED] GIF 转换失败，原始文件已保留')
                source = target
            verify_gif(source)
            if source.suffix.lower() != '.gif':
                target = staging / 'verified.gif'
                shutil.copyfile(source, target)
                source = target
            ready.write_text(json.dumps({'signature': signature, 'file': source.name}), encoding='utf-8')
        from engine.ffmpeg_helper import is_current_attempt_active, task_partial_suffix
        if cancel_event.is_set() or not is_current_attempt_active():
            raise RuntimeError('[CANCELLED] 用户取消')
        from core.rules.output_helper import resolve_task_export_target
        destination, dup_action = resolve_task_export_target(task, title, source.suffix)
        if dup_action == 'skip':
            try:
                source.unlink(missing_ok=True)
            except Exception:
                pass
            ready.unlink(missing_ok=True)
            on_progress(100, '', '', TaskStatus.PROCESSING)
            return str(destination)
        partial = destination.with_name('.' + destination.name + task_partial_suffix(task))
        try:
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, partial)
            if partial.stat().st_size != source.stat().st_size: raise OSError('导出长度不符')
            if cancel_event.is_set() or not is_current_attempt_active():
                raise RuntimeError('[CANCELLED] 用户取消')
            partial.replace(destination)
            source.unlink()
            # 一并导出随视频拉取的字幕文件（.srt / .vtt / .ass）
            if getattr(task, 'write_subtitles', False):
                for sub_file in staging.glob('media*.srt'):
                    shutil.copy2(sub_file, destination.with_name(destination.stem + sub_file.name[len('media'):]))
                for sub_file in staging.glob('media*.vtt'):
                    shutil.copy2(sub_file, destination.with_name(destination.stem + sub_file.name[len('media'):]))
        except OSError as exc: raise RuntimeError('[EXPORT_FAILED] 成品已保留，可以重试导出') from exc
        finally:
            try:
                partial.unlink(missing_ok=True)
            except Exception:
                pass
        ready.unlink(missing_ok=True)
        on_progress(100, '', '', TaskStatus.PROCESSING)
        return str(destination)

    @classmethod
    def _worker_command(cls):
        """返回支持 --ytdlp-worker 的隔离进程命令；桌面/Web 单体宿主返回 None 走进程内回退。"""
        import sys
        if os.environ.get('OMNI_YTDLP_SUBPROCESS', '1') == '0':
            return None
        if getattr(sys, 'frozen', False):
            if Path(sys.executable).stem.lower() == 'omnidownloader_core':
                return [sys.executable, '--ytdlp-worker']
            return None
        # 若单元测试 monkeypatch 了 yt_dlp.YoutubeDL，保留进程内执行以兼容 Mock
        if not str(getattr(yt_dlp.YoutubeDL, '__module__', '')).startswith('yt_dlp'):
            return None
        entry = Path(__file__).resolve().parents[1] / 'omni_core.py'
        return [sys.executable, str(entry), '--ytdlp-worker'] if entry.is_file() else None

    @classmethod
    def _kill_process_tree(cls, proc) -> None:
        import subprocess
        import sys
        if proc is None or proc.poll() is not None:
            return
        try:
            if sys.platform == 'win32':
                from engine.subprocess_util import no_window_subprocess_kwargs
                subprocess.run(
                    ['taskkill', '/PID', str(proc.pid), '/T', '/F'],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    timeout=5,
                    **no_window_subprocess_kwargs(),
                )
            else:
                proc.terminate()
                try:
                    proc.wait(timeout=2)
                except subprocess.TimeoutExpired:
                    proc.kill()
        except Exception:
            try:
                proc.kill()
            except Exception:
                pass

    @classmethod
    def _execute_download_cancelable(cls, *, opts, download_info, hook, post_hook, cancel_event):
        """优先在隔离子进程中执行 yt-dlp 下载，使取消时可立即强杀阻塞 socket 与 FFmpeg 进程树。"""
        import json
        import subprocess
        import sys
        from engine.subprocess_util import no_window_subprocess_kwargs

        if cancel_event.is_set():
            raise RuntimeError('[CANCELLED] 用户取消')

        cmd = cls._worker_command()
        if not cmd:
            with yt_dlp.YoutubeDL(opts) as downloader:
                return downloader.process_ie_result(download_info, download=True)

        serializable_opts = {
            k: v for k, v in opts.items()
            if k not in ('logger', 'progress_hooks', 'postprocessor_hooks', 'retry_sleep_functions')
        }
        try:
            payload = json.dumps({'opts': serializable_opts, 'info': download_info}, ensure_ascii=False).encode('utf-8')
        except (TypeError, ValueError):
            with yt_dlp.YoutubeDL(opts) as downloader:
                return downloader.process_ie_result(download_info, download=True)
        kwargs = no_window_subprocess_kwargs()
        if sys.platform == 'win32':
            kwargs['creationflags'] = int(kwargs.get('creationflags') or 0) | subprocess.BELOW_NORMAL_PRIORITY_CLASS
        env = os.environ.copy()
        env['PYTHONIOENCODING'] = 'utf-8'
        env['PYTHONUTF8'] = '1'
        proc = subprocess.Popen(
            cmd,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
            **kwargs,
        )
        stop_watch = threading.Event()
        killed_by_cancel = [False]

        def _watch_cancel():
            while not stop_watch.wait(0.08):
                if cancel_event.is_set():
                    killed_by_cancel[0] = True
                    cls._kill_process_tree(proc)
                    return

        stderr_tail = []

        def _drain_stderr():
            try:
                for raw_line in iter(proc.stderr.readline, b''):
                    if len(stderr_tail) < 20:
                        stderr_tail.append(raw_line.decode('utf-8', errors='replace').rstrip())
            except Exception:
                pass

        watcher = threading.Thread(target=_watch_cancel, daemon=True)
        drainer = threading.Thread(target=_drain_stderr, daemon=True)
        watcher.start()
        drainer.start()
        final_result = None
        worker_error = None
        try:
            try:
                proc.stdin.write(payload)
                proc.stdin.close()
            except Exception:
                pass
            for raw_line in iter(proc.stdout.readline, b''):
                line = raw_line.decode('utf-8', errors='replace').strip()
                if not line:
                    continue
                try:
                    msg = json.loads(line)
                except ValueError:
                    continue
                mtype = msg.get('type')
                if mtype == 'progress':
                    hook({
                        'status': msg.get('status') or '',
                        'downloaded_bytes': msg.get('downloaded_bytes') or 0,
                        'total_bytes': msg.get('total_bytes') or 0,
                        'total_bytes_estimate': msg.get('total_bytes_estimate') or 0,
                        'filename': msg.get('filename') or '',
                    })
                elif mtype == 'post':
                    post_hook({
                        'status': msg.get('status') or '',
                        'info_dict': {'filepath': msg.get('filepath') or ''},
                    })
                elif mtype == 'done':
                    final_result = msg.get('result') or {}
                elif mtype == 'error':
                    worker_error = msg
        finally:
            stop_watch.set()
            if killed_by_cancel[0] or cancel_event.is_set():
                cls._kill_process_tree(proc)
            try:
                proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                cls._kill_process_tree(proc)
            watcher.join(timeout=1)
            drainer.join(timeout=1)

        if killed_by_cancel[0] or cancel_event.is_set():
            raise RuntimeError('[CANCELLED] 用户取消')
        if worker_error is not None:
            err_msg = str(worker_error.get('msg') or '下载失败')
            if worker_error.get('exc_type') == 'DownloadError':
                raise yt_dlp.utils.DownloadError(err_msg)
            raise RuntimeError(err_msg)
        if final_result is None:
            tail = ' | '.join(stderr_tail[-3:])
            raise RuntimeError(f'[POSTPROCESS_FAILED] 下载子进程异常退出（code={proc.returncode}）{": " + tail if tail else ""}')
        return final_result


def run_ytdlp_download_worker_stdio() -> int:
    """隔离下载子进程入口：从 stdin 读取 JSON 任务，执行 yt-dlp 下载并以 JSONL 回传进度与结果。"""
    import json
    import sys

    ipc_out = sys.stdout
    # 屏蔽 yt-dlp/依赖库直接写 stdout，避免污染 JSONL 控制通道
    sys.stdout = open(os.devnull, 'w', encoding='utf-8')
    if sys.stderr is None or not hasattr(sys.stderr, 'write'):
        sys.stderr = open(os.devnull, 'w', encoding='utf-8')

    def _emit(obj: dict) -> None:
        ipc_out.write(json.dumps(obj, ensure_ascii=False) + '\n')
        ipc_out.flush()

    try:
        install_yt_dlp_no_window_guard()
        raw_in = sys.stdin.buffer.read()
        data = json.loads(raw_in.decode('utf-8'))
        opts = dict(data.get('opts') or {})
        download_info = data.get('info') or {}
        last_emit = [0.0]

        def _hook(item):
            status = str(item.get('status') or '')
            now = time.monotonic()
            if status != 'finished' and (now - last_emit[0]) < 0.12:
                return
            last_emit[0] = now
            _emit({
                'type': 'progress',
                'status': status,
                'downloaded_bytes': int(item.get('downloaded_bytes') or 0),
                'total_bytes': int(item.get('total_bytes') or 0),
                'total_bytes_estimate': int(item.get('total_bytes_estimate') or 0),
                'filename': str(item.get('filename') or ''),
            })

        def _post_hook(item):
            path = (item.get('info_dict') or {}).get('filepath') or ''
            if item.get('status') == 'finished' and path:
                _emit({'type': 'post', 'status': 'finished', 'filepath': str(path)})

        opts['logger'] = YtDlpSafeLogger()
        opts['progress_hooks'] = [_hook]
        opts['postprocessor_hooks'] = [_post_hook]
        with yt_dlp.YoutubeDL(opts) as downloader:
            result = downloader.process_ie_result(download_info, download=True) or {}
        compact = {
            'filepath': result.get('filepath') or '',
            '_filename': result.get('_filename') or '',
            'requested_downloads': [
                {'filepath': f['filepath']}
                for f in (result.get('requested_downloads') or [])
                if isinstance(f, dict) and f.get('filepath')
            ],
        }
        _emit({'type': 'done', 'result': compact})
        return 0
    except yt_dlp.utils.DownloadError as exc:
        _emit({'type': 'error', 'exc_type': 'DownloadError', 'msg': sanitize(exc)})
        return 1
    except Exception as exc:
        _emit({'type': 'error', 'exc_type': type(exc).__name__, 'msg': sanitize(exc)})
        return 1
