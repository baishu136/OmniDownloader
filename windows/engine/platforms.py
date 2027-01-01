"""Native site adapters: strict content identity, Pixiv frames, bounded public pages."""
import asyncio
import html
import hashlib
import json
from pathlib import Path
import re
import tempfile
import time
from urllib.parse import parse_qs, unquote, urlencode, urljoin, urlsplit, urlunsplit
import zipfile
import requests
from core.config import config
from core.models import VideoMetadata, FormatOption, DownloadType, TaskStatus
from core.session_store import sessions, DOMAINS
from core.platform_hosts import BILIBILI_SHORT_HOSTS
from core.custom_cookies import cookie_file_for
from engine.ffmpeg_helper import FFmpegHelper
from engine.media_verifier import verify
from engine.quality import label

HOSTS = {'微博': ('weibo.com', 'weibo.cn'), '哔哩哔哩': ('bilibili.com', *sorted(BILIBILI_SHORT_HOSTS)), 'YouTube': ('youtube.com', 'youtu.be', 'youtube-nocookie.com'),
         'X (Twitter)': ('x.com', 'twitter.com', 't.co'), '抖音': ('douyin.com', 'iesdouyin.com'),
         '小红书': ('xiaohongshu.com', 'xhslink.com', 'xhslink.cn', 'rednote.com'),
         '小黑盒': ('xiaoheihe.cn', 'heybox.cn'), 'Pixiv': ('pixiv.net',),
         'TikTok': ('tiktok.com',), '快手': ('kuaishou.com', 'kwai.com', 'gifshow.com', 'chenzhongtech.com'),
         'Instagram': ('instagram.com', 'instagr.am'), 'Facebook': ('facebook.com', 'fb.watch', 'fb.me'),
         'Pinterest': ('pinterest.com', 'pin.it'), 'Reddit': ('reddit.com', 'redd.it', 'i.redd.it', 'v.redd.it'),
         'Twitch': ('twitch.tv',), '西瓜视频': ('ixigua.com',), '优酷': ('youku.com',),
         '爱奇艺': ('iqiyi.com', 'iq.com'), 'AcFun': ('acfun.cn',)}


def platform(url):
    host = (urlsplit(url).hostname or '').lower()
    return next((site for site, domains in HOSTS.items() if any(host == d or host.endswith('.' + d) for d in domains)), '网络视频')


def normalize(url):
    if re.fullmatch(r'(?i)(?:BV[a-z0-9]{10}|av[0-9]+)', url):
        identifier = ('BV' if url[:2].lower() == 'bv' else 'av') + url[2:]
        return f'https://www.bilibili.com/video/{identifier}'
    parts = urlsplit(url)
    if parts.scheme not in ('http', 'https') or not parts.hostname: raise ValueError('需要有效HTTP(S)链接')
    if platform(url) == '快手' and (parts.hostname == 'chenzhongtech.com' or parts.hostname.endswith('.chenzhongtech.com')):
        match = re.search(r'/photo/([a-zA-Z0-9]+)', parts.path)
        if match: return f'https://www.kuaishou.com/short-video/{match[1]}'
    if platform(url) == '小红书' and parts.path == '/login':
        # Decode the wrapper once, keeping literal '+' in the signed target.
        target = next((unquote(pair.partition('=')[2]) for pair in parts.query.split('&')
                       if pair.partition('=')[0] in ('redirectPath', 'redirect_path', 'redirect_uri')), '')
        if target.startswith('/') and not target.startswith('//'): target = urljoin('https://www.xiaohongshu.com', target)
        dest = urlsplit(target)
        if (dest.scheme not in ('http', 'https') or dest.username is not None or platform(target) != '小红书'
                or not re.search(r'/(explore|discovery/item|item)/[a-zA-Z0-9]+', dest.path)):
            raise ValueError('[AUTH_REQUIRED] 登录页没有合法内容地址')
        return urlunsplit(urlsplit(target)._replace(scheme='https'))
    if platform(url) == '微博':
        match = re.fullmatch(r'/(?:status|detail|comment|\d+)/([A-Za-z0-9]+)/?', parts.path)
        media = parse_qs(parts.query).get('omni_media', [''])[0]
        suffix = '?' + urlencode({'omni_media': media}) if media else ''
        if match: return 'https://m.weibo.cn/detail/' + match[1] + suffix
        video = re.fullmatch(r'/tv/show/(\d+:[0-9a-fA-F]+)/?', parts.path)
        fid = parse_qs(parts.query).get('fid', [''])[0] if parts.hostname == 'video.weibo.com' else ''
        if video: return 'https://weibo.com/tv/show/' + video[1] + suffix
        if re.fullmatch(r'\d+:[0-9a-fA-F]+', fid): return 'https://weibo.com/tv/show/' + fid
        raise ValueError('[NO_MEDIA] 请提供微博正文或视频页链接')
    return url


def http(site, url=''):
    from engine.media_resolver import session as request_session
    from core.custom_cookies import cookie_jar_for_url
    session = request_session(proxy=config.proxy_url)
    platform_enabled = True if site not in DOMAINS else sessions.is_enabled(site)
    if platform_enabled:
        if site in DOMAINS: session.cookies.update(sessions.jar(site))
        if url: session.cookies.update(cookie_jar_for_url(url, session.cookies))
    return session


def page(session, url):
    for _ in range(5):
        response = session.get(url, timeout=25, allow_redirects=False)
        if response.status_code in (301, 302, 303, 307, 308):
            target = urljoin(url, response.headers.get('Location', ''))
            if '/login' in urlsplit(target).path: raise RuntimeError('[AUTH_REQUIRED] 请验证会话后重新解析原内容页')
            if any(x in urlsplit(target).path for x in ('captcha', 'challenge')): raise RuntimeError('[CHALLENGE_REQUIRED] 请在浏览器完成验证')
            url = target; continue
        response.raise_for_status()
        if len(response.content) > 8 * 1024 * 1024: raise ValueError('页面超过解析大小限制')
        return response
    raise RuntimeError('[NETWORK_ERROR] 页面跳转次数过多')


def find_item(value, identifier):
    if isinstance(value, dict):
        if str(value.get('aweme_id', value.get('awemeId', ''))) == identifier: return value
        for child in value.values():
            result = find_item(child, identifier)
            if result is not None: return result
    elif isinstance(value, list):
        for child in value:
            result = find_item(child, identifier)
            if result is not None: return result
    return None


def douyin_item(items, identifier):
    item = find_item(items, identifier)
    if item is None: raise RuntimeError('[MEDIA_ID_MISMATCH] 平台未返回目标作品，拒绝使用推荐视频')
    if item.get('images') or item.get('image_post_info'):
        raise RuntimeError('[NO_MEDIA] 这是图文作品，不适用视频导出')
    return item


class PlatformEngine:
    _sources = {}

    @classmethod
    def has_snapshot(cls, url: str) -> bool:
        try:
            raw = normalize(url)
        except Exception:
            return False
        snap = cls._sources.get(raw)
        return bool(snap and time.monotonic() - snap['created'] <= 600)

    @classmethod
    async def extract(cls, raw, site):
        import threading
        cancelled = threading.Event()
        try:
            return await asyncio.to_thread(cls._extract, raw, site, cancelled)
        except asyncio.CancelledError:
            cancelled.set()
            raise

    @classmethod
    def _extract(cls, raw, site, cancelled=None):
        raw = normalize(raw)
        session = http(site, raw)
        frames = None
        if site == 'Pixiv':
            match = re.search(r'/artworks/(\d+)', raw)
            if not match: raise ValueError('[NO_MEDIA] 需要Pixiv作品链接')
            identifier = match[1]
            session.headers['Referer'] = raw
            detail = page(session, f'https://www.pixiv.net/ajax/illust/{identifier}').json()
            if detail.get('error'): raise RuntimeError('[AUTH_REQUIRED] Pixiv作品不可访问，请检查会话')
            data = detail['body']
            if data.get('illustType') != 2: raise RuntimeError('[NO_MEDIA] 当前支持Pixiv Ugoira动图，图片/漫画需单独导出')
            meta = page(session, f'https://www.pixiv.net/ajax/illust/{identifier}/ugoira_meta').json()
            if meta.get('error'): raise RuntimeError('[AUTH_REQUIRED] 无法取得Ugoira帧资源')
            frames = meta['body']['frames']
            urls = [meta['body'].get('originalSrc') or meta['body']['src']]
            uw, uh = int(data.get('width') or 0), int(data.get('height') or 0)
            formats = [FormatOption(formatId=f'ugoira_{ext}', resolutionLabel=f'Ugoira {ext.upper()}', width=uw, height=uh, ext=ext) for ext in ('mp4', 'gif', 'zip')]
            title, author = data.get('title') or identifier, data.get('userName') or ''
            thumbnail = (data.get('urls') or {}).get('small') or ''
        elif site == '抖音':
            from engine.media_resolver import resolve_site_video
            from engine.automatic_douyin import resolve
            with cookie_file_for(site, raw) as cookie:
                result = resolve(raw, lambda: resolve_site_video(raw, site, cookie, config.proxy_url), cancelled)
            identifier, title = result['id'], result['title']
            author, thumbnail = result.get('uploader') or '', result.get('thumbnail') or ''
            from engine.size_helper import resolve_format_size_fields
            dur_sec = float(result.get('duration') or 0)
            formats, urls = [], []
            for item in result['formats']:
                source = item['url']; w, h = item.get('width') or 0, item.get('height') or 0
                identity = hashlib.sha256(source.encode()).hexdigest()[:20]
                urls.append(source)
                kbps = float(item.get('bitrateKbps') or item.get('tbr') or 0)
                sz_bytes, sz_src, sz_text = resolve_format_size_fields(
                    exact_bytes=item.get('sizeBytes') or item.get('size'),
                    bitrate_kbps=kbps,
                    duration_sec=dur_sec,
                )
                formats.append(FormatOption(formatId='dy_' + identity, resolutionLabel=label(w, h) if w or h else '源视频（尺寸未知）', width=w, height=h,
                    fps=int(item.get('fps') or 0), vcodec=item.get('vcodec') or '', dynamicRange=item.get('dynamicRange') or item.get('dynamic_range') or '',
                    videoBitrateKbps=kbps, sizeBytes=sz_bytes, sizeSource=sz_src, approximateSize=sz_text,
                    dimensionsVerified=bool(item.get('dimensions_verified'))))
        elif site == '快手':
            from engine.kuaishou import parse_page
            from engine.media_resolver import UA
            from engine.auto_browser_crawler import crawl_video_raw, is_enabled as auto_crawl_enabled
            from engine.media_errors import code as err_code
            session.headers['User-Agent'] = UA
            try:
                response = page(session, raw)
                info = parse_page(response.text, response.url)
            except Exception as ks_exc:
                if err_code(ks_exc) in ('BROWSER_ASSIST_REQUIRED', 'MEDIA_UNCONFIRMED', 'EXTRACTOR_CHANGED') and auto_crawl_enabled():
                    crawled = crawl_video_raw(raw, site, cancel=cancelled)
                    info = {
                        'id': crawled.get('id') or 'ks',
                        'title': crawled.get('title') or '快手视频',
                        'thumbnail': crawled.get('thumbnail') or '',
                        'duration_ms': int(round(float(crawled.get('duration') or 0) * 1000)),
                        'formats': [
                            dict(url=f['url'], width=int(f.get('width') or 0), height=int(f.get('height') or 0),
                                 fps=int(f.get('fps') or 0), vcodec=f.get('vcodec') or 'unknown',
                                 sizeBytes=f.get('sizeBytes'), bitrateKbps=float(f.get('bitrateKbps') or 0))
                            for f in crawled.get('formats') or []
                        ],
                    }
                else:
                    raise
            identifier, title, thumbnail = info['id'], info['title'], info['thumbnail']
            author = ''
            from engine.size_helper import resolve_format_size_fields
            dur_sec = float(info.get('duration_ms') or 0) / 1000.0
            formats, urls = [], []
            seen_ids = set()
            seen_stream_keys = set()
            for item in info['formats']:
                source, w, h = item['url'], item['width'], item['height']
                sp = urlsplit(source)
                stream_key = (sp.netloc, sp.path, w, h, item['fps'], item['vcodec'])
                if stream_key in seen_stream_keys:
                    continue
                seen_stream_keys.add(stream_key)
                # 防止多镜像同路径导致 formatId 冲突触发 yt-dlp 静默追加 -0/-1 后缀
                identity = hashlib.sha256(f"{sp.netloc}{sp.path}|{w}|{h}|{item['fps']}|{item['vcodec']}".encode()).hexdigest()[:16]
                fid = 'ks_' + identity
                if fid in seen_ids:
                    fid = 'ks_' + hashlib.sha256(source.encode()).hexdigest()[:16]
                if fid in seen_ids:
                    continue
                seen_ids.add(fid)
                urls.append(source)
                kbps = float(item.get('bitrateKbps') or 0)
                sz_bytes, sz_src, sz_text = resolve_format_size_fields(
                    exact_bytes=item.get('sizeBytes'),
                    bitrate_kbps=kbps,
                    duration_sec=dur_sec,
                )
                formats.append(FormatOption(formatId=fid, resolutionLabel=label(w, h) if w or h else '平台视频源（尺寸未知）',
                                            width=w, height=h, fps=item['fps'], vcodec=item['vcodec'],
                                            videoBitrateKbps=kbps, sizeBytes=sz_bytes, sizeSource=sz_src, approximateSize=sz_text))
        elif site == '小红书':
            from engine.media_resolver import xhs_target, xhs_video_formats
            from engine.auto_browser_crawler import crawl_video_raw, is_enabled as auto_crawl_enabled
            from engine.media_errors import code as err_code
            try:
                canonical, identifier, item = xhs_target(session, raw)
                streams = xhs_video_formats(item, session)
                if not streams:
                    raise RuntimeError('[MEDIA_UNCONFIRMED] 当前会话未取得笔记视频')
                title, author = item.get('title') or item.get('desc') or identifier, (item.get('user') or {}).get('nickname') or ''
                thumbnail = ((item.get('imageList') or [{}])[0]).get('urlDefault') or ''
            except Exception as xhs_exc:
                if err_code(xhs_exc) in ('BROWSER_ASSIST_REQUIRED', 'MEDIA_UNCONFIRMED', 'EXTRACTOR_CHANGED') and auto_crawl_enabled():
                    crawled = crawl_video_raw(raw, site, cancel=cancelled)
                    identifier = str(crawled.get('id') or 'xhs')
                    title = str(crawled.get('title') or identifier)
                    author = str(crawled.get('uploader') or '')
                    thumbnail = str(crawled.get('thumbnail') or '')
                    streams = [
                        dict(url=f['url'], width=int(f.get('width') or 0), height=int(f.get('height') or 0),
                             vcodec=f.get('vcodec') or '', note=f.get('format_note') or '自动探测流',
                             sizeBytes=f.get('sizeBytes'), bitrateKbps=float(f.get('bitrateKbps') or 0))
                        for f in crawled.get('formats') or []
                    ]
                else:
                    raise
            from engine.size_helper import resolve_format_size_fields
            formats, urls = [], []
            for v in streams:
                source = v['url']
                if source in urls: continue
                w, h = v['width'], v['height']; urls.append(source)
                identity = hashlib.sha256(source.encode()).hexdigest()[:20]
                sz_bytes, sz_src, sz_text = resolve_format_size_fields(exact_bytes=v.get('sizeBytes') or v.get('size'))
                formats.append(FormatOption(formatId='xhs_' + identity, resolutionLabel=label(w, h) if (w or h) else '源视频（尺寸未知）',
                                            width=w, height=h, vcodec=v.get('vcodec') or '', note=v.get('note') or '',
                                            sizeBytes=sz_bytes, sizeSource=sz_src, approximateSize=sz_text))
            if not urls: raise RuntimeError('[MEDIA_UNCONFIRMED] 当前会话未取得笔记视频')
        elif site == '小黑盒':
            from engine.auto_browser_crawler import crawl_video_raw, is_enabled as auto_crawl_enabled
            response = page(session, raw)
            identifier = (parse_qs(urlsplit(raw).query).get('link_id') or [None])[0] or urlsplit(response.url).path.rsplit('/', 1)[-1]
            urls = []
            for m in re.finditer(r'<(?:video|source)\b[^>]*\bsrc=["\']([^"\']+)["\']', response.text, re.I):
                url = urljoin(response.url, html.unescape(m[1]))
                if re.search(r'\.(mp4|m3u8)(?:\?|$)', url, re.I): urls.append(url)
            title_match = re.search(r'<title[^>]*>(.*?)</title>', response.text, re.S | re.I)
            title, author, thumbnail = html.unescape(title_match[1]).strip() if title_match else identifier, '', ''
            if not urls:
                if auto_crawl_enabled():
                    crawled = crawl_video_raw(raw, site, cancel=cancelled)
                    urls = [f['url'] for f in crawled.get('formats') or [] if f.get('url')]
                    title = str(crawled.get('title') or title or identifier)
                    author = str(crawled.get('uploader') or '')
                    thumbnail = str(crawled.get('thumbnail') or '')
                    formats = [
                        FormatOption(
                            formatId=str(i),
                            resolutionLabel=label(int(f.get('width') or 0), int(f.get('height') or 0)) if (f.get('width') or f.get('height')) else f'媒体 {i + 1}',
                            width=int(f.get('width') or 0),
                            height=int(f.get('height') or 0),
                        )
                        for i, f in enumerate(crawled.get('formats') or [])
                        if f.get('url')
                    ]
                else:
                    raise RuntimeError('[MEDIA_UNCONFIRMED] 小黑盒分享页没有公开媒体')
            else:
                formats = [FormatOption(formatId=str(i), resolutionLabel=f'媒体 {i + 1}') for i in range(len(urls))]
        else: raise ValueError('平台不支持')
        if not frames:
            pairs = sorted(zip(formats, urls), key=lambda pair: (pair[0].width * pair[0].height, pair[0].video_bitrate_kbps, pair[0].fps), reverse=True)
            formats, urls = [f for f, _ in pairs], [u for _, u in pairs]
        from core.custom_cookies import custom_cookie_generation
        generation = sessions.status(site)['generation']
        cache_scope = (config.proxy_url, custom_cookie_generation(raw))
        cls._sources[raw] = {'urls': urls, 'formats': formats, 'site': site, 'frames': frames,
                             'id': identifier, 'generation': generation, 'scope': cache_scope,
                             'referer': raw, 'created': time.monotonic()}
        return VideoMetadata(url=raw, title=title, author=author, thumbnailUrl=thumbnail, siteName=site,
                             availableVideoFormats=formats, mediaId=identifier,
                             qualityWarning=result.get('quality_warning', '') if site == '抖音' else '',
                             accessEvidence=result.get('access_evidence', []) if site == '抖音' else [],
                             qualityEvidence=('本次最高规格：' + formats[0].resolution_label + (' · 尺寸已实测' if formats[0].dimensions_verified else ' · 平台标注')) if site == '抖音' and formats else '',
                             expectedDurationMs=sum(f['delay'] for f in frames) if frames else info['duration_ms'] if site == '快手' else 0)

    @classmethod
    async def download(cls, task, progress, cancel):
        from engine.url_sniffer import UrlSniffer
        from engine.ytdlp_engine import YtDlpEngine, clean_media_title
        site = UrlSniffer.identify_site(task.url)
        if YtDlpEngine.has_ready(task): return await YtDlpEngine.download(task, progress, cancel)
        from core.custom_cookies import custom_cookie_generation
        raw = normalize(task.url)
        snapshot = cls._sources.get(raw)
        cache_scope = (config.proxy_url, custom_cookie_generation(raw))
        cur_gen = sessions.status(site)['generation'] if site in DOMAINS else 'none:0'
        if not snapshot or time.monotonic() - snapshot['created'] > 600 or snapshot['generation'] != cur_gen or snapshot.get('scope') != cache_scope:
            await cls.extract(raw, site); snapshot = cls._sources[raw]
        work = YtDlpEngine.workspace(task)
        work.mkdir(parents=True, exist_ok=True)
        session = http(site, task.url)
        session.headers['Referer'] = raw
        fid = task.selected_video_format_id or task.selected_resolution
        chosen = next((f for f in snapshot['formats'] if f.format_id == fid), None)
        if chosen is None and fid not in ('', 'best'): raise RuntimeError('[QUALITY_UNAVAILABLE] 指定源已变化，请重新选择')
        chosen = chosen or snapshot['formats'][0]
        source_index = snapshot['formats'].index(chosen) if not snapshot['frames'] else 0
        url = snapshot['urls'][source_index]
        if not snapshot['frames']:
            from engine.quality import choose
            candidates, seen_cands = [], set()
            for f, source in zip(snapshot['formats'], snapshot['urls']):
                # 兼容旧快照或外部源中可能存在的重复 formatId，避免 yt-dlp 自动改名为 -0/-1
                if f.format_id in seen_cands:
                    continue
                seen_cands.add(f.format_id)
                candidates.append(dict(format_id=f.format_id, url=source, ext='mp4', vcodec=f.vcodec or 'unknown', acodec='unknown',
                                       width=f.width, height=f.height, fps=f.fps, http_headers={'Referer': raw},
                                       protocol='m3u8_native' if '.m3u8' in source else 'https'))
            intent = task.quality_selection.model_dump(by_alias=True) if task.quality_selection else {}
            exact = fid if fid not in ('', 'best') else ''
            selected = choose(candidates, intent, exact)
            info = {'id': snapshot['id'], 'title': task.title, 'webpage_url': task.url, 'extractor': 'NativeSnapshot', 'formats': candidates}
            if '.m3u8' in selected['url']:
                # Enumerate a master manifest instead of handing it to a segment downloader as a media playlist.
                import yt_dlp
                with cookie_file_for(site, task.url) as cookie:
                    options = YtDlpEngine._build_ydl_opts(config.proxy_url, {'Referer': raw})
                    if cookie: options['cookiefile'] = cookie
                    with yt_dlp.YoutubeDL(options) as engine: info = await asyncio.to_thread(engine.extract_info, selected['url'], download=False)
                info.update(id=snapshot['id'], title=task.title, webpage_url=task.url, _omni_native_source_id=selected['format_id'])
            with YtDlpEngine._lock: YtDlpEngine._cache[YtDlpEngine._key(task.url, site)] = (time.monotonic(), info)
            return await YtDlpEngine.download(task, progress, cancel)
        archive = work / 'source.zip'
        def fetch():
            with session.get(url, stream=True, timeout=30) as response:
                response.raise_for_status(); total = 0
                with archive.open('wb', buffering=1024 * 1024) as output:
                    for chunk in response.iter_content(262144):
                        if cancel.is_set(): raise RuntimeError('[CANCELLED] 用户取消')
                        total += len(chunk)
                        if total > 256 * 1024 * 1024: raise ValueError('帧包超过限制')
                        output.write(chunk)
        await asyncio.to_thread(fetch)
        frames = snapshot['frames']
        unpack_frames(archive, work / 'frames', frames)
        duration = sum(f['delay'] for f in frames) / 1000
        if chosen.ext == 'zip':
            output = work / 'result.zip'
            with zipfile.ZipFile(output, 'w') as z:
                for f in frames: z.write(work / 'frames' / f['file'], f['file'])
                z.writestr('frames.json', json.dumps({'artworkId': snapshot['id'], 'kind': 'UGOIRA', 'totalDurationMs': sum(f['delay'] for f in frames), 'frames': [{'file': f['file'], 'delayMs': f['delay']} for f in frames]}, ensure_ascii=False))
        else:
            concat = work / 'frames.ffconcat'
            concat.write_text(concat_text(frames), encoding='utf-8')
            output = work / f'result.{chosen.ext}'
            args = ['-y', '-safe', '0', '-f', 'concat', '-i', str(concat), '-t', f'{duration + .001:.3f}', '-fps_mode', 'vfr']
            if chosen.ext == 'gif':
                from engine.gpu_accel import optimal_ffmpeg_threads
                args += ['-threads', str(optimal_ffmpeg_threads()), '-vf', 'split[a][b];[a]palettegen[p];[b][p]paletteuse']
                ok_ugoira = await FFmpegHelper._run_command(args + [str(output)])
            else:
                ok_ugoira = await FFmpegHelper.encode_ugoira_video(concat, duration, output)
            if not ok_ugoira: raise RuntimeError('[POSTPROCESS_FAILED] Ugoira编码失败，帧包已保留')
            actual = await asyncio.to_thread(verify, output, None, duration)
            if abs(actual['duration'] - duration) > max(.05, duration * .01): raise RuntimeError('[POSTPROCESS_FAILED] Ugoira成品时长与帧清单不符')
        if cancel.is_set(): raise RuntimeError('[CANCELLED] 用户取消')
        (work / 'ready.json').write_text(json.dumps({'signature': YtDlpEngine.signature(task), 'file': output.name}), encoding='utf-8')
        return await YtDlpEngine.download(task, progress, cancel)


def unpack_frames(archive, directory, frames):
    directory.mkdir(parents=True, exist_ok=True)
    names = [f['file'] for f in frames]
    if not names or len(names) > 2000 or len(names) != len(set(names)): raise ValueError('无效帧列表')
    for f in frames:
        if not re.fullmatch(r'[A-Za-z0-9_.-]+', f['file']) or Path(f['file']).name != f['file'] or '\\' in f['file'] or ':' in f['file'] or f['file'] in ('.', '..') or not 0 < f['delay'] <= 60000: raise ValueError('无效帧路径或时长')
    with zipfile.ZipFile(archive) as z:
        if len(z.infolist()) > 2000 or sum(i.file_size for i in z.infolist()) > 512 * 1024 * 1024: raise ValueError('帧包解压超过限制')
        for name in names:
            with z.open(name) as src, (directory / name).open('wb') as dst:
                __import__('shutil').copyfileobj(src, dst)


def concat_text(frames):
    return 'ffconcat version 1.0\n' + ''.join(f"file 'frames/{f['file']}'\noption framerate 1000\nduration {f['delay'] / 1000:.3f}\n" for f in frames) + f"file 'frames/{frames[-1]['file']}'\noption framerate 1000\n"
