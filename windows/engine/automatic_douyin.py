"""Bounded first-party enhancement and universal headless auto-crawling via Edge CDP."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import urlsplit

from core.config import config
from core.session_store import DOMAINS, sessions
from engine.media_errors import code

_gate = threading.Lock()
_cache = {}

_DESKTOP_EDGE_UA = (
    'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 '
    '(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0'
)

_FIRST_PARTY_HOSTS = {
    '抖音': ('douyin.com', 'iesdouyin.com'),
    '快手': ('kuaishou.com', 'kwai.com', 'gifshow.com'),
    '小红书': ('xiaohongshu.com', 'rednote.com'),
    '小黑盒': ('xiaoheihe.cn', 'heybox.cn'),
    'X (Twitter)': ('x.com', 'twitter.com', 'syndication.twimg.com'),
    'TikTok': ('tiktok.com',),
    'Instagram': ('instagram.com',),
    'Facebook': ('facebook.com',),
    'Pinterest': ('pinterest.com',),
    'Pixiv': ('pixiv.net',),
    '哔哩哔哩': ('bilibili.com',),
    '微博': ('weibo.com', 'weibo.cn'),
    'Reddit': ('reddit.com',),
    'YouTube': ('youtube.com',),
}

_API_JSON_HINTS = (
    '/aweme/v1/web/aweme/detail',
    '/graphql',
    '/api/sns/web/v1/feed',
    '/bbs/app/link',
    '/bbs/app/api/link',
    '/api/item/detail',
    '/TweetResultByRestId',
    '/statuses/show',
)

_BLOCKED_RESOURCE_PATTERNS_VIDEO = [
    '*.png', '*.jpg', '*.jpeg', '*.webp', '*.gif', '*.ico', '*.svg',
    '*.woff', '*.woff2', '*.ttf', '*.otf', '*.eot',
    '*douyinvod.com*', '*v26-web*', '*v3-web*', '*live.douyin.com*',
    '*mon.zijieapi.com*', '*mcs.snssdk.com*',
]

_BLOCKED_RESOURCE_PATTERNS_IMAGES = [
    '*.woff', '*.woff2', '*.ttf', '*.otf', '*.eot',
    '*douyinvod.com*', '*live.douyin.com*', '*mon.zijieapi.com*', '*mcs.snssdk.com*',
]


def load_capture_script():
    """在源码模式与 PyInstaller 打包目录（含 OmniDownloader_Core）中可靠定位 target-capture.js。"""
    candidates = [
        Path(__file__).resolve().parents[1] / 'web' / 'static' / 'target-capture.js',
    ]
    meipass = getattr(sys, '_MEIPASS', '')
    if meipass:
        candidates.append(Path(meipass) / 'web' / 'static' / 'target-capture.js')
    exe_dir = Path(sys.executable).resolve().parent
    candidates.append(exe_dir / '_internal' / 'web' / 'static' / 'target-capture.js')
    candidates.append(exe_dir / 'web' / 'static' / 'target-capture.js')
    for path in candidates:
        if path.is_file():
            return path.read_text('utf-8')
    raise FileNotFoundError('target-capture.js not found in runtime bundle')


@contextmanager
def capture_gate(cancel):
    deadline = time.monotonic() + 30
    while not _gate.acquire(timeout=.1):
        if cancel and cancel.is_set():
            raise RuntimeError('[CANCELLED] 提取已取消')
        if time.monotonic() >= deadline:
            raise RuntimeError('[NETWORK_ERROR] 自动提取繁忙，请稍后重试')
    try:
        yield
    finally:
        _gate.release()


def scope(site='抖音'):
    if site in DOMAINS:
        return f'{sessions.status(site)["generation"]}|{sessions.is_enabled(site)}|{config.proxy_url}'
    return f'none|True|{config.proxy_url}'


def needs_page(result):
    formats = result.get('formats') or []
    if not formats:
        return True
    best = max(formats, key=lambda f: (f.get('width') or 0) * (f.get('height') or 0))
    return (min(best.get('width') or 0, best.get('height') or 0) <= 720
            or (result.get('referenceWidth') or 0) * (result.get('referenceHeight') or 0) > (best.get('width') or 0) * (best.get('height') or 0)
            or any(not f.get('width') or not f.get('height') for f in formats))


def merge(native, page):
    if not page or not page.get('formats'):
        return native
    if not native:
        return page
    if str(native.get('id')) != str(page.get('id')):
        raise ValueError('[MEDIA_ID_MISMATCH] 页面没有返回同一作品')
    result = dict(native)
    page_has_measured = any((f.get('width') or 0) > 0 and (f.get('height') or 0) > 0 for f in page['formats'])
    native_formats = [
        f for f in native['formats']
        if not (page_has_measured and (f.get('width') or 0) <= 0 and (f.get('height') or 0) <= 0)
    ]
    streams = {f['url']: f for f in native_formats}
    streams.update({f['url']: f for f in page['formats']})
    result['formats'] = sorted(
        streams.values(),
        key=lambda f: ((f.get('width') or 0) * (f.get('height') or 0), float(f.get('bitrateKbps') or f.get('tbr') or 0), int(f.get('fps') or 0)),
        reverse=True,
    )
    if (page.get('referenceWidth') or 0) * (page.get('referenceHeight') or 0) > (native.get('referenceWidth') or 0) * (native.get('referenceHeight') or 0):
        result['referenceWidth'], result['referenceHeight'] = page['referenceWidth'], page['referenceHeight']
    if not result.get('thumbnail') and page.get('thumbnail'):
        result['thumbnail'] = page['thumbnail']
    if not result.get('uploader') and page.get('uploader'):
        result['uploader'] = page['uploader']
    if (page.get('duration') or 0) > (result.get('duration') or 0):
        result['duration'] = page['duration']
    return result


def edge_executable():
    for key in ('PROGRAMFILES(X86)', 'PROGRAMFILES', 'LOCALAPPDATA'):
        root = os.environ.get(key)
        if root:
            path = Path(root) / 'Microsoft/Edge/Application/msedge.exe'
            if path.is_file():
                return path
    return None


class CDP:
    def __init__(self, socket):
        self.socket, self.counter, self.pending = socket, 0, {}
        self.event_handler = None
        self.last_error = None  # Private diagnostics; never included in public errors.

    def call(self, method, params=None, timeout=3):
        self.counter += 1
        identifier = self.counter
        self.socket.send(json.dumps({'id': identifier, 'method': method, 'params': params or {}}))
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if identifier in self.pending:
                message = self.pending.pop(identifier)
            else:
                try:
                    message = json.loads(self.socket.recv(timeout=max(.05, deadline - time.monotonic())))
                except TimeoutError:
                    continue
            if message.get('id') != identifier:
                if 'id' in message:
                    self.pending[message['id']] = message
                elif self.event_handler:
                    self.event_handler(message, self)
                continue
            if 'error' in message:
                self.last_error = message['error']
                raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 自动页面探测暂不能执行目标提取')
            return message.get('result') or {}
        raise TimeoutError('Target browser operation timed out')

    def drain_events(self, max_wait=0.05):
        """非阻塞消费待处理 CDP 事件，便于在轮询间捕获 Network.loadingFinished。"""
        deadline = time.monotonic() + max_wait
        while time.monotonic() < deadline:
            try:
                message = json.loads(self.socket.recv(timeout=max(0.01, deadline - time.monotonic())))
            except TimeoutError:
                break
            except Exception:
                break
            if 'id' in message:
                self.pending[message['id']] = message
            elif self.event_handler:
                self.event_handler(message, self)


@contextmanager
def browser(proxy='', visible=False):
    from websockets.sync.client import connect
    import requests
    executable = edge_executable()
    if not executable:
        raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 自动页面探测需要本机 Microsoft Edge')
    profile = Path(tempfile.mkdtemp(prefix='omni-auto-'))
    command = [
        str(executable), '--remote-debugging-port=0', '--remote-debugging-address=127.0.0.1',
        f'--user-data-dir={profile}', '--no-first-run', '--no-default-browser-check',
        '--disable-background-networking', '--disable-sync', '--mute-audio',
        '--disable-blink-features=AutomationControlled',
        f'--user-agent={_DESKTOP_EDGE_UA}',
        '--autoplay-policy=user-gesture-required', '--window-size=1280,900',
    ]
    if not visible:
        command += ['--headless=new']
    if proxy:
        parts = urlsplit(proxy)
        if parts.scheme not in ('http', 'https', 'socks5', 'socks5h') or not parts.hostname or not parts.port or parts.username or parts.password:
            raise ValueError('[NETWORK_ERROR] 浏览器代理需要免认证 HTTP、HTTPS 或 SOCKS5 地址')
        command += ['--proxy-server=' + proxy.replace('socks5h://', 'socks5://')]
    command += ['about:blank']
    process = subprocess.Popen(command, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                               creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    connection = None
    try:
        port_file = profile / 'DevToolsActivePort'
        deadline = time.monotonic() + 6
        while not port_file.is_file() and time.monotonic() < deadline:
            if process.poll() is not None:
                raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 自动探测引擎未能启动')
            time.sleep(.05)
        port = int(port_file.read_text('utf-8').splitlines()[0])
        client = requests.Session(); client.trust_env = False
        targets = client.get(f'http://127.0.0.1:{port}/json', timeout=2).json()
        target = next(t for t in targets if t.get('type') == 'page')
        address = target['webSocketDebuggerUrl']
        if urlsplit(address).hostname not in ('127.0.0.1', 'localhost'):
            raise RuntimeError('[NETWORK_ERROR] 浏览器调试通道不是本机地址')
        connection = connect(address, open_timeout=3, close_timeout=1, max_size=16 * 1024 * 1024, proxy=None)
        yield CDP(connection)
    finally:
        if connection:
            try:
                connection.send(json.dumps({'id': 999999, 'method': 'Browser.close'}))
            except Exception:
                pass
            connection.close()
        try:
            process.wait(timeout=3)
        except subprocess.TimeoutExpired:
            process.terminate()
            try:
                process.wait(timeout=2)
            except subprocess.TimeoutExpired:
                process.kill()
        try:
            shutil.rmtree(profile)
        except OSError:
            pass  # Edge can release its profile after the parent exits.


def _is_first_party_url(url, site):
    hosts = _FIRST_PARTY_HOSTS.get(site)
    if not hosts:
        return True
    try:
        host = (urlsplit(url).hostname or '').lower()
        return any(host == d or host.endswith('.' + d) for d in hosts)
    except ValueError:
        return False


def _cookie_to_cdp_row(cookie):
    rest = getattr(cookie, '_rest', None) or {}
    is_http_only = any(str(k).lower() == 'httponly' for k in rest.keys())
    row = dict(
        name=cookie.name,
        value=cookie.value,
        domain=cookie.domain,
        path=cookie.path or '/',
        secure=bool(cookie.secure),
        httpOnly=is_http_only,
    )
    if cookie.expires:
        row['expires'] = cookie.expires
    return row


def _inject_site_cookies(page, site, target_url):
    rows = []
    seen = set()
    if site in DOMAINS and sessions.is_enabled(site):
        for cookie in sessions.jar(site):
            key = (cookie.domain, cookie.name, cookie.path or '/')
            if key in seen:
                continue
            seen.add(key)
            rows.append(_cookie_to_cdp_row(cookie))
    from core.custom_cookies import cookie_jar_for_url
    for cookie in cookie_jar_for_url(target_url):
        key = (cookie.domain, cookie.name, cookie.path or '/')
        if key in seen:
            continue
        seen.add(key)
        rows.append(_cookie_to_cdp_row(cookie))
    if rows:
        page.call('Network.setCookies', {'cookies': rows})


def _probe_missing_dimensions_fast(site, formats):
    """仅对缺失尺寸（或最高画质缺字节大小且未实测）的少量候选流做并发低预算探测，避免拖慢解析。"""
    from engine.platforms import http
    from engine.media_resolver import probe_original_mp4_info

    ranked = sorted(
        formats,
        key=lambda f: ((f.get('width') or 0) * (f.get('height') or 0), float(f.get('bitrateKbps') or f.get('tbr') or 0)),
        reverse=True,
    )
    targets = [f for f in ranked if not f.get('width') or not f.get('height')][:2]
    # 若最高清已具备平台标注宽高且具备 data_size，则直接秒返；仅当最高清既无体积又未实测时补测 1 条
    if not targets and ranked:
        top = ranked[0]
        if not top.get('sizeBytes') and not top.get('dimensions_verified'):
            targets = [top]
    if not targets:
        return

    with http(site) as client:
        def _probe_one(candidate):
            info = probe_original_mp4_info(client, candidate['url'])
            if info['width'] and info['height']:
                candidate.update(width=info['width'], height=info['height'], dimensions_verified=True)
            if info.get('sizeBytes') and not candidate.get('sizeBytes'):
                candidate['sizeBytes'] = info['sizeBytes']

        if len(targets) == 1:
            _probe_one(targets[0])
        else:
            with ThreadPoolExecutor(max_workers=2) as pool:
                list(pool.map(_probe_one, targets))


def _parse_douyin_detail_payload(body_text, identity, mode):
    """直接从 CDP 截获的抖音 aweme/detail JSON 解析 4K/2K/1080P 全档位或下架状态，零额外等待。"""
    from engine.media_resolver import douyin_filter_reason, douyin_video_formats, _DOUYIN_UNAVAILABLE_REASONS
    try:
        payload = json.loads(body_text)
    except ValueError:
        return None, None
    if not isinstance(payload, dict):
        return None, None
    detail = payload.get('aweme_detail')
    if not isinstance(detail, dict):
        reason = douyin_filter_reason(payload, identity)
        if reason in _DOUYIN_UNAVAILABLE_REASONS:
            return None, ('CONTENT_UNAVAILABLE', reason)
        return None, None
    aid = str(detail.get('aweme_id') or detail.get('awemeId') or '')
    if identity and aid and aid != identity:
        return None, None
    if mode == 'images':
        imgs_raw = detail.get('images') or (detail.get('image_post_info') or {}).get('images') or []
        if not imgs_raw:
            return None, None
        parsed_imgs = []
        for img in imgs_raw:
            if not isinstance(img, dict):
                continue
            urls = (img.get('url_list') or (img.get('origin_image') or {}).get('url_list')
                    or (img.get('display_image') or {}).get('url_list') or [])
            pick = next((u for u in urls if isinstance(u, str) and u.startswith(('http://', 'https://'))), '')
            if pick:
                parsed_imgs.append(dict(url=pick, width=int(img.get('width') or 0), height=int(img.get('height') or 0), original=True))
        if parsed_imgs:
            return dict(
                id=aid or identity,
                title=detail.get('desc') or aid or identity,
                author=(detail.get('author') or {}).get('nickname') or '',
                images=parsed_imgs,
            ), 'FOUND'
        return None, None

    if detail.get('images') or (detail.get('image_post_info') or {}).get('images'):
        return None, ('NO_MEDIA', '这是图文作品，请使用图文下载页')
    fmts = douyin_video_formats(detail)
    if not fmts:
        return None, None
    video = detail.get('video') or {}
    cover = ((video.get('cover') or {}).get('url_list') or (video.get('origin_cover') or {}).get('url_list') or [''])[0]
    dur_ms = int(video.get('duration') or detail.get('duration') or 0)
    return dict(
        id=aid or identity,
        title=detail.get('desc') or aid or identity,
        uploader=(detail.get('author') or {}).get('nickname') or '',
        thumbnail=cover if isinstance(cover, str) else '',
        formats=fmts,
        duration=dur_ms / 1000.0 if dur_ms > 0 else 0,
        referenceWidth=int(video.get('width') or 0),
        referenceHeight=int(video.get('height') or 0),
    ), 'FOUND'


def capture_page(url, site, identity, original_scope, mode='video', cancel=None, budget=14):
    """通用无头 Edge CDP 页面自动探测：屏蔽重型非必要资源 + 精准首方 API 拦截直出高清流。"""
    script = load_capture_script()
    if site == '抖音' and identity:
        kind = 'note' if '/note/' in str(url or '') else 'video'
        target_url = f'https://www.douyin.com/{kind}/{identity}'
    else:
        target_url = url

    with browser(config.proxy_url) as page:
        page.call('Page.enable')
        page.call('Network.enable')
        # 屏蔽图片/字体/视频切片与埋点域名，将目标页面及首方 API 加载提速 60% 以上
        try:
            blocked = _BLOCKED_RESOURCE_PATTERNS_IMAGES if mode == 'images' else _BLOCKED_RESOURCE_PATTERNS_VIDEO
            page.call('Network.setBlockedURLs', {'urls': blocked}, timeout=2.0)
        except Exception:
            pass
        _inject_site_cookies(page, site, target_url)

        tracked_requests = {}
        ready_request_ids = []

        def _on_event(message, _cdp):
            method = message.get('method')
            params = message.get('params') or {}
            if method == 'Network.responseReceived':
                req_id = params.get('requestId')
                resp = params.get('response') or {}
                resp_url = str(resp.get('url') or '')
                if not req_id or not _is_first_party_url(resp_url, site):
                    return
                # 抖音只追踪核心 aweme/detail 接口，避免拉取 30+ 个无关配置/推荐 JSON 阻塞事件循环
                if site == '抖音':
                    if '/aweme/v1/web/aweme/detail' in resp_url:
                        tracked_requests[req_id] = resp_url
                else:
                    mime = str(resp.get('mimeType') or '').lower()
                    if any(h in resp_url for h in _API_JSON_HINTS) or ('json' in mime and len(tracked_requests) < 8):
                        tracked_requests[req_id] = resp_url
            elif method == 'Network.loadingFinished':
                req_id = params.get('requestId')
                if req_id in tracked_requests:
                    ready_request_ids.append((req_id, tracked_requests.pop(req_id)))

        page.event_handler = _on_event

        options = json.dumps(dict(id=identity or '', site=site, mode=mode, quiet=True), ensure_ascii=False)
        page.call('Page.addScriptToEvaluateOnNewDocument', {'source': 'window.__omniTarget=' + options + ';\n' + script})
        page.call('Page.navigate', {'url': target_url})

        started = changed = time.monotonic()
        best = None
        best_images = None
        fingerprint = ''
        status = 'TIMEOUT'
        saw_login_prompt = False

        while time.monotonic() - started < budget:
            if cancel and cancel.is_set():
                raise RuntimeError('[CANCELLED] 提取已取消')
            if original_scope and (scope() if site == '抖音' else scope(site)) != original_scope:
                raise RuntimeError('[SOURCE_EXPIRED] 会话或网络已变化，请重新解析')

            page.drain_events(0.08)
            # 将 CDP 层截获的首方 API JSON 优先在 Python 侧秒级解析（抖音命中即刻返回，不再等待后续重复请求）
            while ready_request_ids:
                req_id, req_url = ready_request_ids.pop(0)
                try:
                    body_resp = page.call('Network.getResponseBody', {'requestId': req_id}, timeout=2.0)
                    body_text = body_resp.get('body') or ''
                    if body_text and not body_resp.get('base64Encoded') and len(body_text) <= 4 * 1024 * 1024:
                        if site == '抖音' and '/aweme/v1/web/aweme/detail' in req_url:
                            direct_obj, direct_status = _parse_douyin_detail_payload(body_text, identity, mode)
                            if isinstance(direct_status, tuple):
                                err_kind, err_detail = direct_status
                                if err_kind == 'CONTENT_UNAVAILABLE':
                                    raise RuntimeError(f'[CONTENT_UNAVAILABLE] 该抖音作品不可访问或已下架（{err_detail}）')
                                if err_kind == 'NO_MEDIA':
                                    raise RuntimeError(f'[NO_MEDIA] {err_detail}')
                            if direct_obj is not None and direct_status == 'FOUND':
                                if mode == 'images':
                                    return direct_obj, 'FOUND'
                                _probe_missing_dimensions_fast(site, direct_obj['formats'])
                                return direct_obj, 'FOUND'
                        stripped = body_text.lstrip()
                        if stripped.startswith('{') or stripped.startswith('['):
                            page.call(
                                'Runtime.evaluate',
                                {'expression': f'window.__omniInjectJson && window.__omniInjectJson({json.dumps(body_text)})'},
                                timeout=1.5,
                            )
                except RuntimeError as rt_exc:
                    if code(str(rt_exc)) in ('CONTENT_UNAVAILABLE', 'NO_MEDIA'):
                        raise
                except Exception:
                    pass

            response = page.call(
                'Runtime.evaluate',
                {'expression': 'JSON.stringify(window.__omniReadTarget ? window.__omniReadTarget() : {})', 'returnByValue': True},
                timeout=2.5,
            )
            raw = (response.get('result') or {}).get('value')
            if isinstance(raw, str) and len(raw) <= 8 * 1024 * 1024:
                data = json.loads(raw)
                page_state = data.get('status')
                if page_state == 'challenge':
                    status = 'CHALLENGE_REQUIRED'
                    break
                if page_state == 'login_prompt':
                    saw_login_prompt = True

                # 始终优先提取页面已拿到的有效媒体，不被可关闭登录提示拦截
                if mode == 'images':
                    imgs = data.get('images') or []
                    if imgs and (not identity or data.get('contentId') == identity):
                        best_images = dict(
                            id=data.get('contentId') or identity or '',
                            title=data.get('title') or identity or site,
                            author=data.get('author') or '',
                            images=imgs,
                        )
                        next_fp = hashlib.sha256(raw.encode()).hexdigest()
                        if next_fp != fingerprint:
                            fingerprint = next_fp
                            changed = time.monotonic()
                        if time.monotonic() - changed >= 0.4:
                            status = 'FOUND'
                            break
                else:
                    matched_id = (not identity) or (data.get('contentId') == identity)
                    if matched_id:
                        media = next((m for m in data.get('media', []) if m.get('formats') and (not identity or m.get('mediaId') == identity)), None)
                        if not media:
                            media = next((m for m in data.get('media', []) if m.get('formats')), None)
                        if media:
                            streams = [
                                dict(
                                    f,
                                    format_id=f['url'],
                                    ext='mp4',
                                    vcodec=f.get('vcodec') or 'unknown',
                                    acodec='unknown',
                                )
                                for f in media['formats']
                            ]
                            best = dict(
                                id=data.get('contentId') or identity or '',
                                title=data.get('title') or identity or site,
                                uploader=data.get('author') or '',
                                thumbnail=data.get('thumbnailUrl') or '',
                                formats=streams,
                                duration=(media.get('durationMs') or 0) / 1000,
                                referenceWidth=media.get('referenceWidth') or 0,
                                referenceHeight=media.get('referenceHeight') or 0,
                            )
                            next_fp = hashlib.sha256(raw.encode()).hexdigest()
                            if next_fp != fingerprint:
                                fingerprint = next_fp
                                changed = time.monotonic()
                            top = max(streams, key=lambda f: (f.get('width', 0) * f.get('height', 0), float(f.get('bitrateKbps') or 0)))
                            top_min = min(top.get('width', 0), top.get('height', 0))
                            gap = (media.get('referenceWidth') or 0) * (media.get('referenceHeight') or 0) > top.get('width', 0) * top.get('height', 0)
                            if site == '抖音':
                                settle = 0.35 if (top_min >= 1080 and not gap) else 2.5
                                if time.monotonic() - changed >= settle and (not gap or time.monotonic() - started >= 3.5):
                                    status = 'FOUND'
                                    break
                            else:
                                if time.monotonic() - changed >= 0.4:
                                    status = 'FOUND'
                                    break

                if page_state == 'auth' and best is None and best_images is None:
                    status = 'AUTH_REQUIRED'
                    break
            time.sleep(.2)

        if mode == 'images':
            if best_images and status == 'TIMEOUT':
                status = 'FOUND'
            elif not best_images and saw_login_prompt and status == 'TIMEOUT':
                status = 'AUTH_REQUIRED'
            return best_images, status

        if best:
            _probe_missing_dimensions_fast(site, best['formats'])
            if status == 'TIMEOUT':
                status = 'FOUND'
        elif saw_login_prompt and status == 'TIMEOUT':
            status = 'AUTH_REQUIRED'
        return best, status


def capture(url, identity, original_scope, cancel=None, budget=14):
    return capture_page(url, '抖音', identity, original_scope, mode='video', cancel=cancel, budget=budget)


def resolve(url, native, cancel=None):
    from engine.media_resolver import content_id
    identity = content_id(url, '抖音')
    if not identity:
        return native()
    initial_scope = scope()
    key = (identity, initial_scope)
    with capture_gate(cancel):
        if cancel and cancel.is_set():
            raise RuntimeError('[CANCELLED] 提取已取消')
        if scope() != initial_scope:
            raise RuntimeError('[SOURCE_EXPIRED] 会话或网络已变化，请重新解析')
        cached = _cache.get(key)
        if cached and time.monotonic() - cached[0] < cached[1]:
            return cached[2]
        result = None
        error = None
        try:
            result = native()
        except Exception as exc:
            error = exc
            if code(str(exc)) in ('NO_MEDIA', 'MEDIA_ID_MISMATCH', 'CONTENT_UNAVAILABLE', 'RATE_LIMITED'):
                raise
        status = 'NOT_NEEDED'
        if needs_page(result or {}) and sessions.is_enabled('抖音') and os.environ.get('OMNI_AUTOMATIC_BROWSER', 'on') != 'off':
            try:
                richer, status = capture(url, identity, initial_scope, cancel)
                result = merge(result, richer)
            except Exception as exc:
                if code(str(exc)) in ('SOURCE_EXPIRED', 'CANCELLED', 'MEDIA_ID_MISMATCH', 'CONTENT_UNAVAILABLE', 'NO_MEDIA'):
                    raise
                status = 'UNAVAILABLE'
        if scope() != initial_scope:
            raise RuntimeError('[SOURCE_EXPIRED] 会话或网络已变化，请重新解析')
        if not result:
            if status in ('AUTH_REQUIRED', 'CHALLENGE_REQUIRED'):
                raise RuntimeError(f'[{status}] 平台要求登录或验证，请更新会话后重试')
            if error:
                raise error
            raise RuntimeError('[BROWSER_ASSIST_REQUIRED] 自动探测未返回目标视频')
        result = dict(result)
        result['access_evidence'] = ['DOUYIN_PAGE_' + status]
        result['quality_warning'] = ''
        if status in ('AUTH_REQUIRED', 'CHALLENGE_REQUIRED'):
            result['quality_warning'] = '平台要求登录或验证；已保留当前可用源，更高规格尚未确认。'
        elif needs_page(result):
            result['quality_warning'] = '已保留当前可用源；更高画质尚未确认，本次结果不代表上传原片。'
        if status in ('FOUND', 'NOT_NEEDED'):
            if len(_cache) >= 32:
                _cache.pop(next(iter(_cache)))
            _cache[key] = (time.monotonic(), 45 if result['quality_warning'] else 300, result)
        return result
