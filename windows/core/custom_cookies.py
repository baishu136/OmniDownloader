"""用户自定义 Cookie 档案：纯函数解析/有效性判定 + DPAPI 加密落盘 + 在线验活。

明文 Cookie 只在本模块内部流转：HTTP 层只拿到元数据，磁盘上永远只有 DPAPI 保护的
Netscape 7 列文本（``sessions/custom/{id}.bin``）与非敏感索引（``index.json``）。
"""
from __future__ import annotations

import contextlib
import http.cookiejar
import io
import json
import math
import os
from pathlib import Path
import re
import tempfile
import threading
import time
from typing import Any, Dict, Iterable, List, Optional, Sequence, Tuple
from urllib.parse import urlsplit, urlunsplit
import uuid

import requests

from core.config import config
from core.session_store import DOMAINS, atomic_write, file_lock, protect

INDEX_VERSION = 1
MAX_CONTENT_BYTES = 2 * 1024 * 1024
EXPIRING_WINDOW_SECONDS = 7 * 24 * 3600
MAX_NAME_LENGTH = 60
MAX_URL_LENGTH = 512
UA = ('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 '
      '(KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36')

VALIDITY_VALID = 'VALID'
VALIDITY_EXPIRING_SOON = 'EXPIRING_SOON'
VALIDITY_EXPIRED = 'EXPIRED'
VALIDITY_MISSING_AUTH = 'MISSING_AUTH'
VALIDITY_INVALID = 'INVALID'

ONLINE_VALID = 'ONLINE_VALID'
ONLINE_EXPIRED = 'ONLINE_EXPIRED'
ONLINE_CHALLENGE = 'CHALLENGE_REQUIRED'
ONLINE_NETWORK_ERROR = 'NETWORK_ERROR'
ONLINE_UNVERIFIED = 'UNVERIFIED'

# 内置会话平台之外的常见站点；顺序即 UI 展示优先级（DOMAINS 在前）。
EXTRA_PLATFORM_DOMAINS: Dict[str, Tuple[str, ...]] = {
    'Vimeo': ('vimeo.com',),
    'Twitch': ('twitch.tv',),
    'Niconico': ('nicovideo.jp',),
    'SoundCloud': ('soundcloud.com',),
    'Reddit': ('reddit.com', 'redd.it'),
    'Dailymotion': ('dailymotion.com',),
    'Pinterest': ('pinterest.com', 'pin.it'),
    'LinkedIn': ('linkedin.com',),
    'Tumblr': ('tumblr.com',),
    'Bluesky': ('bsky.app',),
    'Threads': ('threads.net',),
    'GitHub': ('github.com',),
    'Bandcamp': ('bandcamp.com',),
    'Patreon': ('patreon.com',),
    'Netflix': ('netflix.com',),
    'Spotify': ('spotify.com',),
    '知乎': ('zhihu.com',),
    '豆瓣': ('douban.com',),
    'AcFun': ('acfun.cn',),
    '爱奇艺': ('iqiyi.com',),
    '腾讯视频': ('v.qq.com',),
    '优酷': ('youku.com',),
    '芒果TV': ('mgtv.com',),
}

# 已知登录键：每个平台一组或多组，组内全部命中即视为包含登录凭据。
AUTH_KEY_GROUPS: Dict[str, Tuple[Tuple[str, ...], ...]] = {
    '哔哩哔哩': (('SESSDATA',),),
    'YouTube': (('SAPISID', '__Secure-3PSID'), ('__Secure-1PAPISID', '__Secure-1PSID'), ('LOGIN_INFO',)),
    'X (Twitter)': (('auth_token', 'ct0'),),
    '抖音': (('sessionid',), ('sessionid_ss',)),
    'TikTok': (('sessionid',), ('sessionid_ss',)),
    'Pixiv': (('PHPSESSID',),),
    '小红书': (('web_session',),),
    'Instagram': (('sessionid',),),
    '微博': (('SUB',),),
    '快手': (('kuaishou.server.web_st',), ('kuaishou.server.webday7_st',), ('passToken',)),
    'Facebook': (('c_user', 'xs'),),
    'Reddit': (('reddit_session',),),
    'Twitch': (('auth-token',),),
    'Niconico': (('user_session',),),
    'SoundCloud': (('oauth_token',),),
    'Dailymotion': (('SESSION',),),
}

_SECOND_LEVEL_SUFFIXES = frozenset({
    'co.uk', 'org.uk', 'ac.uk', 'gov.uk', 'com.cn', 'net.cn', 'org.cn', 'gov.cn',
    'com.hk', 'com.tw', 'com.sg', 'com.au', 'co.jp', 'ne.jp', 'or.jp', 'co.kr',
    'com.br', 'com.mx', 'co.in', 'co.nz', 'co.za', 'com.tr', 'com.ru',
})
_HOSTNAME = re.compile(r'^[a-z0-9]([a-z0-9._-]*[a-z0-9])?$')
_COOKIE_ID = re.compile(r'^[0-9a-f]{32}$')
_CONTROL = '\t\r\n\0'
_BILIBILI_PROBE = 'https://api.bilibili.com/x/web-interface/nav'
_LOGIN_PATHS = ('/login', '/signin', '/passport', '/accounts/login', '/auth')
_CHALLENGE_PATHS = ('captcha', 'challenge', 'verify', 'security-check')
_FIELD_DEFAULTS: Dict[str, Any] = {
    'id': '', 'name': '', 'url': '', 'domains': [], 'detected_platforms': [],
    'enabled': True, 'cookie_count': 0, 'valid_cookie_count': 0,
    'expired_cookie_count': 0, 'earliest_expiry': 0, 'has_auth_keys': False,
    'validity_status': VALIDITY_INVALID, 'validity_detail': '',
    'online_status': ONLINE_UNVERIFIED, 'online_detail': '', 'checked_at': '',
    'updated_at': '',
}
_PLATFORM_TABLE: Tuple[Tuple[str, Tuple[str, ...]], ...] = tuple(
    [(name, tuple(domain.lower() for domain in domains)) for name, domains in DOMAINS.items()]
    + [(name, tuple(domain.lower() for domain in domains)) for name, domains in EXTRA_PLATFORM_DOMAINS.items()]
)
_KNOWN_PLATFORMS = frozenset(name for name, _ in _PLATFORM_TABLE)


class CustomCookieError(ValueError):
    """稳定的 API 错误：``error_code`` 为旧字符串码，``numeric_code`` 为 500x 数字码。

    message 只描述格式/状态，永不包含 Cookie 键值。
    """

    error_code = 'COOKIE_FORMAT_INVALID'
    numeric_code = 5010
    status_code = 400


class CustomCookieFormatError(CustomCookieError):
    pass


class CustomCookieTooLargeError(CustomCookieError):
    error_code = 'COOKIE_TOO_LARGE'
    numeric_code = 5011
    status_code = 413


class CustomCookieNoEntryError(CustomCookieError):
    error_code = 'COOKIE_NO_USABLE_DOMAIN'
    numeric_code = 5012


class CustomCookieExpiredError(CustomCookieError):
    error_code = 'COOKIE_ALL_EXPIRED'
    numeric_code = 5013


class CustomCookieNotFoundError(CustomCookieNoEntryError):
    error_code = 'COOKIE_NOT_FOUND'
    status_code = 404


class CustomCookieOnlineInvalidError(CustomCookieError):
    error_code = 'COOKIE_ONLINE_INVALID'
    numeric_code = 5014
    status_code = 409


class CustomCookieChallengeError(CustomCookieError):
    error_code = 'COOKIE_CHALLENGE_REQUIRED'
    numeric_code = 5015
    status_code = 403


class CustomCookieNetworkError(CustomCookieError):
    error_code = 'COOKIE_NETWORK_ERROR'
    numeric_code = 5016
    status_code = 502


# === 纯函数：主机、域名与平台识别 ===

def host_from_url(value: Any) -> str:
    """从 URL 或裸域名中取出规范主机名；无法识别时返回空串。"""
    raw = str(value or '').strip()
    if not raw:
        return ''
    if '://' not in raw:
        raw = 'https://' + raw.lstrip('/')
    try:
        host = (urlsplit(raw).hostname or '').strip().lower()
    except ValueError:
        return ''
    host = host.lstrip('.').rstrip('.')
    if not host:
        return ''
    if not host.isascii():
        try:
            host = host.encode('idna').decode('ascii')
        except (UnicodeError, UnicodeDecodeError):
            return ''
    if not _HOSTNAME.match(host) or '.' not in host:
        return ''
    return host


def bare_domain(value: Any) -> str:
    return str(value or '').strip().lower().lstrip('.')


def registrable_domain(host: Any) -> str:
    """取可注册主域（example.com / example.co.uk），用于未识别平台的标签。"""
    bare = bare_domain(host)
    if not bare:
        return ''
    parts = bare.split('.')
    if len(parts) <= 2:
        return bare
    if '.'.join(parts[-2:]) in _SECOND_LEVEL_SUFFIXES:
        return '.'.join(parts[-3:])
    return '.'.join(parts[-2:])


def domain_covered(host: Any, domains: Iterable[Any]) -> bool:
    """精确匹配或子域后缀匹配（``passport.bilibili.com`` ← ``bilibili.com``）。"""
    bare = bare_domain(host)
    if not bare:
        return False
    for domain in domains or ():
        target = bare_domain(domain)
        if target and (bare == target or bare.endswith('.' + target)):
            return True
    return False


def detect_platforms(domains: Iterable[Any]) -> List[str]:
    """把 Cookie 域名映射为平台标签；未命中平台时回落到可注册主域。"""
    bare = [value for value in (bare_domain(domain) for domain in domains or ()) if value]
    platforms: List[str] = []
    for name, platform_domains in _PLATFORM_TABLE:
        if any(domain_covered(value, platform_domains) for value in bare) and name not in platforms:
            platforms.append(name)
    fallback = []
    for value in bare:
        if any(domain_covered(value, platform_domains) for _, platform_domains in _PLATFORM_TABLE):
            continue
        label = registrable_domain(value)
        if label and label not in fallback:
            fallback.append(label)
    return platforms + sorted(fallback)


def domains_of(rows: Sequence[dict]) -> List[str]:
    domains: List[str] = []
    for row in rows or ():
        value = bare_domain(row.get('domain'))
        if value and value not in domains:
            domains.append(value)
    return sorted(domains)


def auth_key_labels(names: Iterable[Any]) -> List[str]:
    """返回命中的已知登录键组合（仅键名，不含值）。"""
    present = {str(name or '').strip().lower() for name in names or () if str(name or '').strip()}
    labels: List[str] = []
    for platform, groups in AUTH_KEY_GROUPS.items():
        for group in groups:
            if all(key.lower() in present for key in group):
                labels.append('+'.join(group))
                break
    return labels


# === 纯函数：解析与渲染 ===

def _netscape_row(parts: Sequence[str], http_only: bool) -> Optional[dict]:
    if len(parts) != 7:
        return None
    domain, subdomains, path, secure, expires, name, value = parts
    domain = str(domain or '').strip().lower()
    if not domain or any(char in domain for char in _CONTROL + ' '):
        return None
    subdomains = str(subdomains or '').strip().upper()
    secure = str(secure or '').strip().upper()
    if subdomains not in ('TRUE', 'FALSE') or secure not in ('TRUE', 'FALSE'):
        return None
    path = str(path or '').strip()
    if not path.startswith('/'):
        return None
    try:
        moment = int(float(str(expires or '0').strip() or 0))
    except (TypeError, ValueError):
        return None
    if moment < 0:
        return None
    name = str(name or '').strip()
    if not name or '=' in name or ';' in name or any(char in name for char in _CONTROL + ' '):
        return None
    value = str(value or '')
    if any(char in value for char in _CONTROL):
        return None
    return {'domain': domain, 'include_subdomains': subdomains == 'TRUE', 'path': path,
            'secure': secure == 'TRUE', 'expires': moment, 'name': name, 'value': value,
            'http_only': bool(http_only)}


def _header_rows(line: str, host: str) -> List[dict]:
    text = str(line or '').strip()
    if text.lower().startswith('cookie:'):
        text = text[7:].strip()
    if not host:
        raise CustomCookieFormatError('Cookie 请求头格式需要同时填写目标 URL 或域名')
    values: Dict[str, str] = {}
    for chunk in re.split(r'[;\r\n]+', text):
        token = chunk.strip()
        if not token or '=' not in token:
            continue
        name, value = token.split('=', 1)
        name, value = name.strip(), value.strip()
        if not name or '=' in name or ';' in name or any(char in name for char in _CONTROL + ' '):
            continue
        if any(char in value for char in _CONTROL):
            continue
        values[name] = value
    if not values:
        raise CustomCookieFormatError('未识别到有效的 Cookie 键值对')
    # Header 形式无法自带作用域，按可注册主域补齐（www.bilibili.com → .bilibili.com），
    # 使同一档案也能用于 api./m. 等子域；IP 直接字面使用。
    scoped = host if all(part.isdigit() for part in host.split('.')) else (registrable_domain(host) or host)
    return [{'domain': '.' + scoped, 'include_subdomains': True, 'path': '/', 'secure': True,
             'expires': 0, 'name': name, 'value': value, 'http_only': False}
            for name, value in values.items()]


def parse_cookie_text(text: Any, url: Any = '') -> List[dict]:
    """兼容 Netscape cookies.txt 与 ``k1=v1; k2=v2`` 两种输入，返回规范化 Cookie 行。"""
    raw = str(text or '')
    if not raw.strip():
        raise CustomCookieFormatError('Cookie 内容不能为空')
    host = host_from_url(url)
    rows: List[dict] = []
    for line in raw.replace('\r\n', '\n').replace('\r', '\n').split('\n'):
        line = line.lstrip('\ufeff')
        if not line.strip():
            continue
        http_only = False
        if line.startswith('#HttpOnly_'):
            http_only = True
            line = line[len('#HttpOnly_'):]
        elif line.lstrip().startswith('#'):
            continue
        parts = line.split('\t')
        if len(parts) == 7:
            row = _netscape_row(parts, http_only)
            if row is not None:
                rows.append(row)
            continue
        if '=' in line:
            rows.extend(_header_rows(line, host))
    if not rows:
        raise CustomCookieFormatError('未识别到有效的 Cookie 条目，请检查 Netscape cookies.txt 或 Header 键值格式')
    unique: Dict[Tuple[str, str, str], dict] = {}
    order: List[Tuple[str, str, str]] = []
    for row in rows:
        key = (row['domain'], row['path'], row['name'])
        if key not in unique:
            order.append(key)
        unique[key] = row
    return [unique[key] for key in order]


def render_netscape(rows: Sequence[dict]) -> str:
    """渲染为标准 Netscape 7 列文本（含文件头与 #HttpOnly_ 前缀）。"""
    lines = ['# Netscape HTTP Cookie File']
    for row in rows or ():
        prefix = '#HttpOnly_' if row.get('http_only') else ''
        line = '\t'.join([
            str(row.get('domain') or ''), 'TRUE' if row.get('include_subdomains') else 'FALSE',
            str(row.get('path') or '/'), 'TRUE' if row.get('secure') else 'FALSE',
            str(int(row.get('expires') or 0)), str(row.get('name') or ''), str(row.get('value') or ''),
        ])
        lines.append(prefix + line)
    return '\n'.join(lines) + '\n'


def jar_from_text(text: str) -> http.cookiejar.MozillaCookieJar:
    """把 Netscape 文本转成 CookieJar，语义与内置会话一致（会话 Cookie 不过期，过期项剔除）。"""
    jar = http.cookiejar.MozillaCookieJar()
    jar._really_load(io.StringIO(text), '<custom cookies>', True, True)
    for cookie in list(jar):
        if cookie.expires == 0:
            cookie.expires = None
            cookie.discard = True
        elif cookie.is_expired():
            jar.clear(cookie.domain, cookie.path, cookie.name)
    return jar


# === 纯函数：静态有效性 ===

def _format_moment(moment: float) -> str:
    return time.strftime('%Y-%m-%d %H:%M', time.localtime(moment))


def analyze_rows(rows: Sequence[dict], now: Optional[float] = None) -> dict:
    """统计数量/最早到期时间并判定静态有效性状态。"""
    moment = time.time() if now is None else float(now)
    total = len(rows or ())
    valid = expired = 0
    earliest = 0
    for row in rows or ():
        expires = int(row.get('expires') or 0)
        if expires <= 0:
            valid += 1
            continue
        if expires <= moment:
            expired += 1
            continue
        valid += 1
        if not earliest or expires < earliest:
            earliest = expires
    domains = domains_of(rows)
    platforms = detect_platforms(domains)
    keys = auth_key_labels(row.get('name') for row in rows or ())
    if not total:
        status, detail = VALIDITY_INVALID, '无法解析 Cookie 内容'
    elif not valid:
        status, detail = VALIDITY_EXPIRED, f'全部 {total} 个 Cookie 已过期'
    elif not keys:
        status, detail = VALIDITY_MISSING_AUTH, f'未找到已知登录键（共 {total} 个 Cookie）'
    elif earliest and earliest - moment <= EXPIRING_WINDOW_SECONDS:
        days = max(1, math.ceil((earliest - moment) / 86400))
        status = VALIDITY_EXPIRING_SOON
        detail = f'登录键 {keys[0]} 将在 {days} 天内过期（{_format_moment(earliest)}）'
    else:
        status = VALIDITY_VALID
        detail = f'登录键 {keys[0]} 有效（{valid}/{total} 个 Cookie 未过期）'
    return {'cookie_count': total, 'valid_cookie_count': valid, 'expired_cookie_count': expired,
            'earliest_expiry': earliest, 'domains': domains, 'detected_platforms': platforms,
            'has_auth_keys': bool(keys), 'auth_keys': keys,
            'validity_status': status, 'validity_detail': detail}


def analyze_cookie_text(content: Any, url: Any = '') -> dict:
    """供 ``/inspect`` 使用：校验大小后解析并统计，不落盘。"""
    text = _validated_content(content)
    return analyze_rows(parse_cookie_text(text, url))


def _validated_content(content: Any) -> str:
    text = str(content or '')
    if not text.strip():
        raise CustomCookieFormatError('Cookie 内容不能为空')
    if len(text.encode('utf-8')) > MAX_CONTENT_BYTES:
        raise CustomCookieTooLargeError('Cookie 内容超过 2 MB 上限')
    return text


def default_cookie_name(platforms: Sequence[str], domains: Sequence[str]) -> str:
    for name in platforms or ():
        if name in _KNOWN_PLATFORMS:
            return str(name)[:MAX_NAME_LENGTH]
    for value in (platforms or (), domains or ()):
        for item in value:
            if str(item or '').strip():
                return str(item).strip()[:MAX_NAME_LENGTH]
    return '自定义 Cookie'


def _clean_name(value: Any) -> str:
    text = re.sub(r'[\x00-\x1f\x7f]', ' ', str(value or '')).strip()
    return text[:MAX_NAME_LENGTH]


def _clean_url(value: Any) -> str:
    text = str(value or '').strip()
    if not text:
        return ''
    return text[:MAX_URL_LENGTH]


def public_metadata(entry: dict) -> dict:
    """只含非敏感字段的元数据视图。"""
    metadata = {}
    for field, default in _FIELD_DEFAULTS.items():
        value = entry.get(field, default)
        if isinstance(default, list):
            metadata[field] = [str(item) for item in (value or [])]
        elif isinstance(default, bool):
            metadata[field] = bool(value)
        elif isinstance(default, int):
            try:
                metadata[field] = int(value or 0)
            except (TypeError, ValueError):
                metadata[field] = 0
        else:
            metadata[field] = str(value or '')
    return metadata


def valid_cookie_id(value: Any) -> bool:
    return bool(_COOKIE_ID.match(str(value or '').strip().lower()))


# === 纯函数：按目标 URL 选择自定义 Cookie ===

def select_custom_cookie_for_url(url: Any, entries: Iterable[dict]) -> Optional[dict]:
    """返回与目标主机匹配的启用中自定义 Cookie 元数据；精确匹配优先，其次最长后缀。"""
    host = host_from_url(url)
    if not host:
        return None
    candidates: List[Tuple[Tuple[int, int], str, dict]] = []
    for entry in entries or ():
        if not isinstance(entry, dict) or not entry.get('enabled', True):
            continue
        matched = ''
        for domain in entry.get('domains') or ():
            target = bare_domain(domain)
            if not target:
                continue
            if host == target:
                if not matched or len(target) > len(matched):
                    matched = target
            elif host.endswith('.' + target) and len(target) > len(matched):
                matched = target
        if not matched:
            continue
        rank = (0 if host == matched else 1, -len(matched))
        candidates.append((rank, matched, entry))
    if not candidates:
        return None
    best_rank = min(item[0] for item in candidates)
    finalists = [entry for rank, _, entry in candidates if rank == best_rank]
    return max(finalists, key=lambda item: (str(item.get('updated_at') or ''), str(item.get('id') or '')))


# === 存储 ===

def _default_state_dir() -> Path:
    return Path(os.environ.get('OMNI_STATE_DIR') or Path(os.environ.get('LOCALAPPDATA', Path.home())) / 'OmniDownloader')


def _now_iso(moment: Optional[float] = None) -> str:
    return time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime(time.time() if moment is None else moment))


def _shred(path: Path) -> None:
    """删除前用零覆盖，避免密文残留在磁盘空洞中。"""
    try:
        size = path.stat().st_size
        if size:
            with path.open('r+b') as stream:
                stream.write(b'\0' * size)
                stream.flush()
                os.fsync(stream.fileno())
    except OSError:
        pass
    path.unlink(missing_ok=True)


class CustomCookieStore:
    """``sessions/custom/`` 下的自定义 Cookie 档案库（DPAPI + 原子写 + 跨进程锁）。"""

    MAX_BYTES = MAX_CONTENT_BYTES

    def __init__(self, directory: Any = None) -> None:
        base = Path(directory) if directory else _default_state_dir()
        self.directory = base / 'sessions' / 'custom'
        self.index_path = self.directory / 'index.json'
        self.lock = threading.RLock()
        self._local = threading.local()
        self._enabled_cache: Optional[Tuple[Any, List[dict]]] = None
        self._ensure_directory()

    def _ensure_directory(self) -> None:
        try:
            self.directory.mkdir(parents=True, exist_ok=True)
        except OSError:
            pass

    @contextlib.contextmanager
    def transaction(self):
        with self.lock:
            if getattr(self._local, 'depth', 0):
                yield
                return
            self._ensure_directory()
            with file_lock(self.directory / '.custom.lock'):
                self._local.depth = 1
                try:
                    yield
                finally:
                    self._local.depth = 0

    def _bin_path(self, cookie_id: str) -> Path:
        return self.directory / f'{cookie_id}.bin'

    def _signature(self) -> Optional[Tuple[int, int]]:
        try:
            stat = self.index_path.stat()
        except OSError:
            return None
        return stat.st_mtime_ns, stat.st_size

    def _load(self) -> List[dict]:
        # 写入走同卷原子替换，读侧无需加锁：只会看到旧版或新版完整文件。
        try:
            payload = json.loads(self.index_path.read_text('utf-8'))
        except (OSError, ValueError):
            return []
        items = payload.get('cookies') if isinstance(payload, dict) else payload
        if not isinstance(items, list):
            return []
        entries = []
        for item in items:
            if isinstance(item, dict) and valid_cookie_id(item.get('id')):
                entries.append(public_metadata(item))
        return entries

    def _save(self, entries: Sequence[dict]) -> None:
        self._enabled_cache = None
        self._ensure_directory()
        atomic_write(self.index_path, json.dumps(
            {'version': INDEX_VERSION, 'cookies': [public_metadata(entry) for entry in entries]},
            ensure_ascii=False, indent=2).encode('utf-8'))

    def _index_of(self, entries: Sequence[dict], cookie_id: str) -> Optional[int]:
        return next((index for index, entry in enumerate(entries) if entry['id'] == cookie_id), None)

    def _existing(self, entries: Sequence[dict], cookie_id: str) -> int:
        index = self._index_of(entries, cookie_id)
        if index is None or not self._bin_path(cookie_id).is_file():
            raise CustomCookieNotFoundError('自定义 Cookie 不存在或已删除')
        return index

    def _write_cookie(self, cookie_id: str, rows: Sequence[dict]) -> None:
        self._ensure_directory()
        atomic_write(self._bin_path(cookie_id), protect(render_netscape(rows).encode('utf-8')))

    def list(self) -> List[dict]:
        entries = [entry for entry in self._load() if self._bin_path(entry['id']).is_file()]
        return sorted(entries, key=lambda entry: (entry['updated_at'], entry['id']), reverse=True)

    def get(self, cookie_id: Any) -> Optional[dict]:
        key = str(cookie_id or '').strip().lower()
        if not valid_cookie_id(key):
            return None
        entries = self._load()
        index = self._index_of(entries, key)
        if index is None or not self._bin_path(key).is_file():
            return None
        return dict(entries[index])

    def content(self, cookie_id: Any) -> str:
        key = str(cookie_id or '').strip().lower()
        if self.get(key) is None:
            raise CustomCookieNotFoundError('自定义 Cookie 不存在或已删除')
        try:
            return protect(self._bin_path(key).read_bytes(), decrypt=True).decode('utf-8')
        except (OSError, UnicodeError, RuntimeError):
            raise CustomCookieFormatError('自定义 Cookie 已损坏，请重新导入') from None

    def entries(self, cookie_id: Any) -> List[dict]:
        return parse_cookie_text(self.content(cookie_id))

    def enabled_entries(self) -> List[dict]:
        """引擎高频路径：按索引签名缓存启用中的元数据，避免重复解析/锁竞争。"""
        signature = self._signature()
        cache = self._enabled_cache
        if cache is not None and cache[0] == signature:
            return [dict(entry) for entry in cache[1]]
        entries = [entry for entry in self.list() if entry['enabled']]
        self._enabled_cache = (signature, entries)
        return [dict(entry) for entry in entries]

    def revision(self) -> str:
        try:
            stat = self.index_path.stat()
        except OSError:
            return '0:0'
        return f'{stat.st_mtime_ns}:{stat.st_size}'

    def add(self, name: Any = '', url: Any = '', content: Any = '', enabled: Any = True) -> dict:
        if type(enabled) is not bool:
            raise CustomCookieFormatError('Cookie 开关必须是布尔值')
        text = _validated_content(content)
        rows = parse_cookie_text(text, url)
        analysis = analyze_rows(rows)
        if analysis['validity_status'] == VALIDITY_EXPIRED:
            raise CustomCookieExpiredError('Cookie 已全部过期，请重新导出后再保存')
        if not analysis['domains']:
            raise CustomCookieNoEntryError('Cookie 未包含可用域名')
        entry = {
            'id': uuid.uuid4().hex,
            'name': _clean_name(name) or default_cookie_name(analysis['detected_platforms'], analysis['domains']),
            'url': _clean_url(url),
            'domains': analysis['domains'],
            'detected_platforms': analysis['detected_platforms'],
            'enabled': enabled,
            'cookie_count': analysis['cookie_count'],
            'valid_cookie_count': analysis['valid_cookie_count'],
            'expired_cookie_count': analysis['expired_cookie_count'],
            'earliest_expiry': analysis['earliest_expiry'],
            'has_auth_keys': analysis['has_auth_keys'],
            'validity_status': analysis['validity_status'],
            'validity_detail': analysis['validity_detail'],
            'online_status': ONLINE_UNVERIFIED,
            'online_detail': '',
            'checked_at': '',
            'updated_at': _now_iso(),
        }
        with self.transaction():
            self._write_cookie(entry['id'], rows)
            entries = self._load()
            entries.append(entry)
            self._save(entries)
        return dict(entry)

    def update(self, cookie_id: Any, *, name: Any = None, url: Any = None,
               content: Any = None, enabled: Any = None) -> dict:
        key = str(cookie_id or '').strip().lower()
        if not valid_cookie_id(key):
            raise CustomCookieNotFoundError('自定义 Cookie 不存在或已删除')
        with self.transaction():
            entries = self._load()
            index = self._existing(entries, key)
            entry = dict(entries[index])
            if name is not None:
                cleaned = _clean_name(name)
                if not cleaned:
                    raise CustomCookieFormatError('Cookie 名称不能为空')
                entry['name'] = cleaned
            if url is not None:
                entry['url'] = _clean_url(url)
            if enabled is not None:
                if type(enabled) is not bool:
                    raise CustomCookieFormatError('Cookie 开关必须是布尔值')
                entry['enabled'] = enabled
            if content is not None:
                rows = parse_cookie_text(_validated_content(content), entry['url'])
                analysis = analyze_rows(rows)
                if analysis['validity_status'] == VALIDITY_EXPIRED:
                    raise CustomCookieExpiredError('Cookie 已全部过期，请重新导出后再保存')
                if not analysis['domains']:
                    raise CustomCookieNoEntryError('Cookie 未包含可用域名')
                self._write_cookie(key, rows)
                entry.update({field: analysis[field] for field in (
                    'domains', 'detected_platforms', 'cookie_count', 'valid_cookie_count',
                    'expired_cookie_count', 'earliest_expiry', 'has_auth_keys',
                    'validity_status', 'validity_detail')})
                entry['online_status'] = ONLINE_UNVERIFIED
                entry['online_detail'] = ''
                entry['checked_at'] = ''
            entry['updated_at'] = _now_iso()
            entries[index] = entry
            self._save(entries)
        return dict(entry)

    def remove(self, cookie_id: Any) -> bool:
        key = str(cookie_id or '').strip().lower()
        if not valid_cookie_id(key):
            raise CustomCookieNotFoundError('自定义 Cookie 不存在或已删除')
        with self.transaction():
            entries = self._load()
            self._existing(entries, key)
            _shred(self._bin_path(key))
            self._save([entry for entry in entries if entry['id'] != key])
        return True

    def record_online(self, cookie_id: Any, online_status: str, detail: str = '',
                      checked_at: Optional[str] = None) -> dict:
        key = str(cookie_id or '').strip().lower()
        if not valid_cookie_id(key):
            raise CustomCookieNotFoundError('自定义 Cookie 不存在或已删除')
        with self.transaction():
            entries = self._load()
            index = self._existing(entries, key)
            entry = dict(entries[index])
            entry['online_status'] = str(online_status or ONLINE_UNVERIFIED)
            entry['online_detail'] = str(detail or '')[:400]
            entry['checked_at'] = str(checked_at or _now_iso())
            entries[index] = entry
            self._save(entries)
        return {'id': key, 'online_status': entry['online_status'],
                'detail': entry['online_detail'], 'checked_at': entry['checked_at']}


custom_cookies = CustomCookieStore()


def store_or_default(store: Optional[CustomCookieStore] = None) -> CustomCookieStore:
    return store if store is not None else custom_cookies


def matching_cookie_entry(url: Any, store: Optional[CustomCookieStore] = None) -> Optional[dict]:
    """引擎使用：按 URL 命中启用中的自定义 Cookie（读取失败视为未命中）。"""
    try:
        return select_custom_cookie_for_url(url, store_or_default(store).enabled_entries())
    except (OSError, ValueError, RuntimeError):
        return None


def custom_cookie_generation(url: Any, store: Optional[CustomCookieStore] = None) -> str:
    """缓存键片段：命中的档案 id + 更新时间，未命中返回空串。"""
    entry = matching_cookie_entry(url, store)
    return f"{entry['id']}:{entry.get('updated_at', '')}" if entry else ''


# === 引擎注入 ===

def temp_cookie_file(text: str, directory: Path) -> str:
    """在状态目录内写受限临时 cookie 文件（调用方负责 finally 删除）。"""
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=True)
    fd, name = tempfile.mkstemp(prefix='omni_custom_', suffix='.txt', dir=str(directory))
    try:
        with os.fdopen(fd, 'wb') as stream:
            stream.write(str(text).encode('utf-8'))
        try:
            os.chmod(name, 0o600)
        except OSError:
            pass
    except BaseException:
        Path(name).unlink(missing_ok=True)
        raise
    return name


def _fold_builtin_rows(merged: Path, builtin: str, domains: Sequence[str], expected: str) -> None:
    """把内置平台自己的行写回内置会话临时文件，保持 yt-dlp Cookie 回写链路。"""
    try:
        text = Path(merged).read_text('utf-8')
    except (OSError, UnicodeError):
        return
    try:
        rows = parse_cookie_text(text)
    except CustomCookieError:
        return
    rendered = render_netscape([row for row in rows if domain_covered(row['domain'], domains)])
    if rendered == expected:
        return
    try:
        Path(builtin).write_text(rendered, 'utf-8')
    except OSError:
        pass


@contextlib.contextmanager
def cookie_file_for(site_name: Any, url: Any = '', store: Optional[CustomCookieStore] = None):
    """产出 yt-dlp/requests 可用的 cookie 文件：内置会话优先，自定义 Cookie 仅补充未覆盖域。"""
    from core.session_store import sessions  # 运行期解析，便于测试替换

    active = store_or_default(store)
    if site_name in DOMAINS and not sessions.is_enabled(site_name):
        yield None
        return
    with sessions.cookie_file(site_name) as builtin:
        builtin_text = ''
        builtin_rows: List[dict] = []
        if builtin:
            try:
                builtin_text = Path(builtin).read_text('utf-8')
                builtin_rows = parse_cookie_text(builtin_text)
            except (OSError, UnicodeError, ValueError):
                builtin_text, builtin_rows = '', []
        builtin_domains = tuple(DOMAINS.get(site_name, ()))
        rows: List[dict] = []
        entry = matching_cookie_entry(url, active)
        if entry is not None:
            try:
                rows = active.entries(entry['id'])
            except (OSError, ValueError, RuntimeError):
                rows = []
        rows = [
            row for row in rows
            if not (builtin_rows and domain_covered(row['domain'], builtin_domains))
        ]
        if not rows:
            yield builtin
            return
        # 单次重新渲染合并后的 Netscape 文件，避免重复头与缺换行粘连
        merged_rows = list(builtin_rows) + list(rows)
        text = render_netscape(merged_rows)
        path = temp_cookie_file(text, Path(builtin).parent if builtin else active.directory)
        try:
            yield path
        finally:
            if builtin:
                # 只有 yt-dlp 真的改动了内置行才回写，避免无意义刷新会话代次。
                _fold_builtin_rows(Path(path), builtin, builtin_domains, render_netscape(builtin_rows))
            Path(path).unlink(missing_ok=True)


def cookie_jar_for_url(url: Any, existing: Any = None,
                       store: Optional[CustomCookieStore] = None) -> http.cookiejar.CookieJar:
    """命中的自定义 Cookie 转 CookieJar；``existing`` 中已存在的（域, 名, 路径）保持内置优先。"""
    active = store_or_default(store)
    entry = matching_cookie_entry(url, active)
    if entry is None:
        return http.cookiejar.MozillaCookieJar()
    try:
        rows = active.entries(entry['id'])
    except (OSError, ValueError, RuntimeError):
        return http.cookiejar.MozillaCookieJar()
    try:
        jar = jar_from_text(render_netscape(rows))
    except (AssertionError, OSError, ValueError, http.cookiejar.LoadError):
        return http.cookiejar.MozillaCookieJar()
    if existing is not None:
        try:
            taken = {(cookie.domain, cookie.name, cookie.path) for cookie in existing}
        except TypeError:
            taken = set()
        for cookie in list(jar):
            if (cookie.domain, cookie.name, cookie.path) in taken:
                jar.clear(cookie.domain, cookie.path, cookie.name)
    return jar


# === 在线验活 ===

def probe_target(meta: dict) -> Tuple[str, str]:
    """返回 (探测地址, 类型)；类型为 ``bilibili`` 或 ``generic``。"""
    platforms = [str(name) for name in (meta.get('detected_platforms') or ())]
    if '哔哩哔哩' in platforms:
        return _BILIBILI_PROBE, 'bilibili'
    host = host_from_url(meta.get('url'))
    if host:
        return f'https://{host}/', 'generic'
    for domain in meta.get('domains') or ():
        candidate = host_from_url(bare_domain(domain))
        if candidate:
            return f'https://{candidate}/', 'generic'
    return '', 'none'


def _build_verify_session(proxy_url: str = '') -> requests.Session:
    client = requests.Session()
    client.headers['User-Agent'] = UA
    proxy = (proxy_url or '').strip() or str(getattr(config, 'proxy_url', '') or '').strip()
    if proxy:
        parts = urlsplit(proxy)
        if parts.scheme.lower() in ('socks', 'socks5'):
            proxy = urlunsplit(('socks5h', parts.netloc, parts.path, parts.query, parts.fragment))
        client.proxies.update({'http': proxy, 'https': proxy})
    return client


def _apply_rows(client: requests.Session, rows: Sequence[dict]) -> None:
    moment = time.time()
    for row in rows or ():
        expires = int(row.get('expires') or 0)
        if expires and expires <= moment:
            continue
        try:
            client.cookies.set(row['name'], row['value'], domain=row['domain'], path=row.get('path') or '/')
        except (KeyError, TypeError, ValueError):
            continue


def _default_http_get(url: str, rows: Sequence[dict], proxy_url: str = '') -> dict:
    """真实 HTTP 探测（测试通过 ``http_get`` 注入假实现，从不联网断言）。"""
    client = _build_verify_session(proxy_url)
    try:
        _apply_rows(client, rows)
        response = client.get(url, timeout=10, allow_redirects=True)
        payload = None
        if 'json' in str(response.headers.get('Content-Type') or '').lower():
            try:
                payload = response.json()
            except ValueError:
                payload = None
        return {'status': int(response.status_code), 'final_url': str(response.url or url), 'payload': payload}
    finally:
        client.close()


def judge_probe(kind: Any, status: Any, final_url: Any = '', payload: Any = None) -> Tuple[str, str]:
    """把探测结果映射为 online_status 与人读说明（纯函数）。"""
    try:
        code = int(status or 0)
    except (TypeError, ValueError):
        code = 0
    if kind == 'bilibili' and isinstance(payload, dict):
        data = payload.get('data') if isinstance(payload.get('data'), dict) else {}
        if data.get('isLogin') is True:
            mid = str(data.get('mid') or '').strip()
            return ONLINE_VALID, f'哔哩哔哩登录态有效{"（UID " + mid + "）" if mid else ""}'
        if payload.get('code') in (-101, -400, -403) or data.get('isLogin') is False:
            return ONLINE_EXPIRED, '哔哩哔哩接口判定未登录，凭据已失效'
    path = (urlsplit(str(final_url or '')).path or '/').lower()
    if code == 429:
        return ONLINE_CHALLENGE, '站点返回 429 限流，需要稍后或人工验证后重试'
    if code in (401, 403):
        return ONLINE_CHALLENGE, f'站点要求人机验证或重新授权（HTTP {code}）'
    if any(token in path for token in _LOGIN_PATHS):
        return ONLINE_EXPIRED, '站点把请求重定向到登录页，凭据已失效'
    if any(token in path for token in _CHALLENGE_PATHS):
        return ONLINE_CHALLENGE, '站点要求通过人机验证后才能访问'
    if 200 <= code < 400:
        return ONLINE_VALID, '目标地址可访问且未跳转登录页（启发式判定）'
    if code in (404, 410):
        return ONLINE_UNVERIFIED, f'目标地址不可用（HTTP {code}），无法判定登录态'
    return ONLINE_NETWORK_ERROR, f'站点返回 HTTP {code}，暂时无法判定登录态'


def verify_custom_cookie(cookie_id: Any, proxy_url: str = '', *,
                         http_get: Any = None, store: Optional[CustomCookieStore] = None,
                         now: Optional[float] = None) -> dict:
    """按需在线验活并把结果写回索引；``http_get`` 可注入以避免真实联网。"""
    active = store_or_default(store)
    meta = active.get(cookie_id)
    if meta is None:
        raise CustomCookieNotFoundError('自定义 Cookie 不存在或已删除')
    rows = active.entries(meta['id'])
    moment = time.time() if now is None else float(now)
    analysis = analyze_rows(rows, now=moment)
    checked_at = _now_iso(moment)
    if analysis['validity_status'] == VALIDITY_EXPIRED:
        return active.record_online(
            meta['id'], ONLINE_EXPIRED,
            f"全部 {analysis['cookie_count']} 个 Cookie 已过期，未发起在线校验", checked_at)
    url, kind = probe_target(meta)
    if not url:
        return active.record_online(meta['id'], ONLINE_UNVERIFIED, '缺少可校验的目标地址或域名', checked_at)
    getter = http_get or _default_http_get
    try:
        probe = getter(url, rows, proxy_url) or {}
    except Exception:
        return active.record_online(
            meta['id'], ONLINE_NETWORK_ERROR, f'无法连接 {host_from_url(url) or "目标站点"} 校验凭据（网络错误或代理不可用）', checked_at)
    status, detail = judge_probe(kind, probe.get('status'), probe.get('final_url'), probe.get('payload'))
    return active.record_online(meta['id'], status, detail, checked_at)
