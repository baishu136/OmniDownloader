"""
OmniDownloader 链接嗅探器 (Windows 移植版)
从任意文本中提取合法 URL，识别媒体平台，跟随网络重定向解析真实地址
"""

import re
import json
import base64
import asyncio
from typing import Optional, Tuple
from urllib.parse import parse_qsl, urljoin, urlsplit

# Adjacent shares are common on mobile. Preserve a literal URL used as a query value.
_URL = r"""https?://(?:(?!(?<!=)https?://)[^\s<>"'“”‘’，。；、（）【】！？「」『』])+"""
URL_REGEX = re.compile(_URL, re.I)
_SHARE_REGEX = re.compile(_URL + r'|(?<![A-Za-z0-9])(?:BV[A-Za-z0-9]{10}|av[0-9]+)(?![A-Za-z0-9])', re.I)
_MEDIA_HOSTS = ('dl.snapcdn.app', 'video.twimg.com', 'byteoversea.com', 'ibytedtos.com',
                'tiktokcdn.com', 'douyinvod.com', 'snssdk.com', 'yximgs.com', 'xhscdn.com',
                'fbcdn.net', 'twcdn.net')
_API_PATHS = ('/api/', '/ajax/', '/extract/', '/video-tool', 'cnsimpleextract', 'dodownload', 'getdownloadinfo')


def share_links(text, include_ids=False):
    text = text.replace('\u200b', '').replace('\ufeff', '')
    if '\\' in text:
        text = re.sub(r'(https?)\\://', r'\1://', text.replace(r'\/', '/'), flags=re.I)
    for match in (_SHARE_REGEX if include_ids else URL_REGEX).finditer(text):
        value = match[0].rstrip(",;!?")
        if value.endswith((")", "]", "}")):
            excess = {right: value.count(right) - value.count(left) for left, right in ("()", "[]", "{}")}
            end = len(value)
            while end:
                tail = value[end - 1]
                if tail in excess and excess[tail] > 0:
                    excess[tail] -= 1
                elif tail not in ",;!?":
                    break
                end -= 1
            value = value[:end]
        if value[:2].lower() == 'av':
            value = value.lower()
        elif value[:2].lower() == 'bv':
            value = 'BV' + value[2:]
        elif not _http_parts(value):
            continue
        if value:
            yield value


def is_share_url(url):
    from core.platform_hosts import is_bilibili_short_host
    parts = urlsplit(url)
    host = (parts.hostname or '').lower()
    if is_bilibili_short_host(host) or host in {
        'v.douyin.com', 'v.kuaishou.com', 'xhslink.com', 'xhslink.cn', 't.co', 'pin.it',
        'fb.watch', 'fb.me', 'instagr.am', 't.cn', 'vm.tiktok.com', 'vt.tiktok.com', 'redd.it',
    }:
        return True
    if host == 'tiktok.com' or host.endswith('.tiktok.com'):
        return parts.path.startswith('/t/')
    if host == 'reddit.com' or host.endswith('.reddit.com'):
        return bool(re.match(r'^/(?:r|u|user)/[^/]+/s/[A-Za-z0-9_-]+', parts.path, re.I))
    return False


def _http_parts(url):
    try:
        parts = urlsplit(url)
        # Reading .port also rejects non-numeric and out-of-range ports.
        if parts.scheme in ('http', 'https') and parts.hostname and parts.username is None and parts.port != 0:
            return parts
    except ValueError:
        pass
    return None


MOBILE_UA = "Mozilla/5.0 (iPhone; CPU iPhone OS 16_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.6 Mobile/15E148 Safari/604.1"
DESKTOP_UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"


class UrlSniffer:
    """链接提取、识别与规范化"""

    @classmethod
    def extract_url(cls, raw_text: str) -> Optional[str]:
        """从剪贴板或杂乱文本中提取首个合法 URL 并清理标点"""
        return next(share_links(raw_text or ''), None)

    @classmethod
    def identify_site(cls, url: str) -> str:
        """识别媒体平台归属"""
        from engine.platforms import platform
        return platform(url)

    @classmethod
    async def sanitize_and_resolve_url(cls, raw_url: str, proxy_url: str = "") -> str:
        """
        规范化并解析 URL（包含短链跟随重定向）
        """
        from engine.platforms import normalize, http, platform
        clean = normalize(raw_url.strip())
        if not is_share_url(clean):
            return clean
        site = platform(clean)
        def resolve(session):
            from engine.media_resolver import check_response, content_id
            current = clean
            visited = set()
            for _ in range(5):
                if current in visited:
                    raise RuntimeError('[NETWORK_ERROR] 短链循环跳转，请粘贴作品完整地址')
                visited.add(current)
                resp = session.get(current, timeout=15, allow_redirects=False, stream=True)
                try:
                    status = resp.status_code
                    location = resp.headers.get('Location', '')
                    if status in (301, 302, 303, 307, 308) and location:
                        target = urljoin(current, location)
                        target_parts = _http_parts(target)
                        if not target_parts:
                            raise ValueError('[NO_MEDIA] 无效的短链跳转地址')
                        target_host = (target_parts.hostname or '').lower()
                        target_path = target_parts.path.lower()
                        if '/login' in target_path or '/signin' in target_path or target_host.startswith('passport.'):
                            raise RuntimeError('[AUTH_REQUIRED] 请验证会话后重新解析原内容页')
                        if any(x in target_path for x in ('captcha', 'challenge', '/verify')):
                            raise RuntimeError('[CHALLENGE_REQUIRED] 请在浏览器完成验证')
                        # 短链 302 Location 已明确携带目标平台作品 ID 且脱离短链域时立即早停，
                        # 避免多余抓取完整 HTML 触发二次重定向回首页或风控拦截页。
                        target_site = platform(target)
                        target_is_short = is_share_url(target)
                        if not target_is_short and target_site == '哔哩哔哩':
                            from engine.bilibili_extractor import BilibiliDirectExtractor
                            if (BilibiliDirectExtractor.extract_bvid(target)
                                    or BilibiliDirectExtractor.extract_auid(target)
                                    or re.search(r'/bangumi/play/(?:ep|ss)\d+/?$', target_path)):
                                return normalize(target)
                        if not target_is_short and content_id(target, target_site):
                            return normalize(target)
                        current = target
                        continue
                    if status >= 400:
                        if site == '哔哩哔哩' and status == 412:
                            raise RuntimeError('[CHALLENGE_REQUIRED] B站短链解析触发风控校验（HTTP 412），请先扫码登录或稍后重试')
                        check_response(resp)
                    if 300 <= status < 400 or is_share_url(current):
                        raise RuntimeError('[MEDIA_UNCONFIRMED] 短链未跳转至作品，请粘贴完整地址')
                    return normalize(resp.url or current)
                finally:
                    resp.close()
            raise RuntimeError('[NETWORK_ERROR] 页面跳转次数过多')
        def run():
            session = http(site)
            try:
                return resolve(session)
            finally:
                if hasattr(session, 'close'):
                    session.close()
        return await asyncio.to_thread(run)

    @classmethod
    def unpack_direct_media_url(cls, raw_url: str, default_title: str = "中转下载视频") -> Tuple[str, str]:
        """
        解析中转站提取的直链或携带 JWT Payload (如 SnapCDN/X2Twitter/TwitterSaver) 的长链接
        解码出真实的视频直链与规范的文件名，若无法解码则原样返回
        """
        trimmed = raw_url.strip()
        try:
            token_val = next((value for key, value in parse_qsl(urlsplit(trimmed).query) if key == 'token'), '')
            if token_val:
                if token_val.startswith("eyJ") and "." in token_val:
                    parts = token_val.split(".")
                    if len(parts) >= 2:
                        payload = parts[1]
                        # 补齐 Base64 padding
                        padding = len(payload) % 4
                        if padding:
                            payload += "=" * (4 - padding)
                        decoded_bytes = base64.urlsafe_b64decode(payload.encode("utf-8"))
                        data = json.loads(decoded_bytes.decode("utf-8"))
                        real_url = data.get("url", "")
                        filename = data.get("filename", "")
                        title = filename.rsplit(".", 1)[0] if filename else default_title
                        if real_url and _http_parts(real_url):
                            if cls.is_m3u8_url(real_url) and ("snapcdn" in trimmed or "get?token" in trimmed):
                                return trimmed, title
                            return real_url, title
        except Exception:
            pass
        return trimmed, default_title

    @classmethod
    def is_m3u8_url(cls, url: str) -> bool:
        """判断是否属于 M3U8 (HLS 分片索引流)"""
        parts = _http_parts(url)
        if not parts:
            return False
        path = parts.path.lower()
        return (path.endswith('.m3u8') or '/hls/' in path or '.m3u8/' in path
                or ('format', 'm3u8') in parse_qsl(parts.query.lower()))

    @classmethod
    def is_direct_media_url(cls, url: str) -> bool:
        parts = _http_parts(url)
        if not parts:
            return False
        path, host = parts.path.lower(), parts.hostname.lower()
        if path.endswith(('.mp4', '.m4a', '.mp3', '.webm', '.flv', '.m3u8')):
            return True
        if any(marker in path for marker in _API_PATHS):
            return False
        if host == 'googlevideo.com' or host.endswith('.googlevideo.com'):
            return path.rstrip('/') == '/videoplayback'
        return any(host == domain or host.endswith('.' + domain) for domain in _MEDIA_HOSTS)
