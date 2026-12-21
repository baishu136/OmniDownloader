import re


_NETSCAPE_COOKIE_ROW = re.compile(
    r'(?im)((?:#HttpOnly_)?\.?[a-z0-9_-]+(?:\.[a-z0-9_-]+)*(?:\t|\\t)(?:TRUE|FALSE)(?:\t|\\t)[^\r\n]*?(?:\t|\\t)(?:TRUE|FALSE)(?:\t|\\t)[0-9]*(?:\t|\\t)[^\r\n]*?(?:\t|\\t))[^\r\n]*'
)
_HEADER_SECRET = re.compile(
    r'(?i)\b(cookie|cookie2|set-cookie|authorization|proxy-authorization|x-api-key|x-csrf-token|x-guest-token|x-ig-app-id|x-twitch-integrity|client-integrity)\s*:\s*[^\r\n]+'
)
_QUERY_SECRET = re.compile(
    r'(?i)([?&](?:[^=&\s]*(?:token|po_token|pot|visitor_data|sign|signature|secret|auth|key|sessdata|bili_jct|dedeuserid|buvid3|buvid4|w_rid|wts|x-bogus|a_bogus|mstoken|xsec_token|expire|passToken)[^=&\s]*)=)[^&\s#]+'
)
_COOKIE_KV_SECRET = re.compile(
    r'(?i)\b(sessdata|bili_jct|dedeuserid|buvid3|buvid4|sapisid|__secure-1psid|__secure-3psid|__secure-1papisid|__secure-3papisid|login_info|auth_token|auth-token|ct0|sessionid|sessionid_ss|web_session|c_user|xs|sub|phpsessid|passToken|kuaishou\.server\.web_st|kuaishou\.server\.webday7_st|reddit_session|po_token|pot|visitor_data|x-bogus|a_bogus|mstoken|xsec_token|user_pkey|pkey)=([^;\s&"\']+)'
)


def sanitize(text):
    value = str(text or '')
    value = _NETSCAPE_COOKIE_ROW.sub(r'\1***', value)
    value = _HEADER_SECRET.sub(r'\1: ***', value)
    value = re.sub(r'(?i)(https?://)[^/\s@]+@', r'\1***@', value)
    value = _QUERY_SECRET.sub(r'\1***', value)
    return _COOKIE_KV_SECRET.sub(r'\1=***', value)


def code(text):
    text = str(text)
    match = re.search(r'\[([A-Z_]+)\]', text)
    if match:
        return match[1]
    lower = text.lower()
    if any(v in lower for v in ('invalid netscape format', 'does not look like a netscape', 'failed to load cookies', 'cookieloaderror', 'http.cookiejar.loaderror')):
        return 'COOKIE_INVALID'
    if any(v in lower for v in ("isn't available to everyone", "can't be seen by certain audiences", 'not available to everyone')):
        return 'ACCESS_DENIED'
    if any(value in lower for value in ('tunnel connection failed', 'unable to connect to proxy', 'proxyerror', 'https proxy', 'socks proxy', 'socks5', 'proxy authentication')):
        return 'PROXY_ERROR'
    for needles, value in [
        (('no video could be found', 'there is no video in this post'), 'MEDIA_UNCONFIRMED'),
        (('no supported javascript runtime', 'ejs is not installed', 'yt-dlp-ejs', 'javascript runtime', 'module not found', 'no module named', 'ffmpeg not found'), 'DEPENDENCY_MISSING'),
        (('po token', 'po_token', 'client-integrity', 'client integrity', 'guest token', 'gvs token', 'sabr'), 'TOKEN_MISSING'),
        (('not a bot', 'captcha', 'challenge', 'precondition failed', '412 client error', 'verify you are human'), 'CHALLENGE_REQUIRED'),
        (('login', 'log in', 'sign in', 'authentication', 'cookies are needed', 'http error 401'), 'AUTH_REQUIRED'),
        (('429', 'rate limit', 'too many requests'), 'RATE_LIMITED'),
        (('requested format',), 'QUALITY_UNAVAILABLE'),
        (('timeout', 'timed out', 'connection', 'proxy', 'unexpected_eof', 'unexpected eof', 'eof occurred', 'server disconnected'), 'NETWORK_ERROR'),
        (('deleted', 'unavailable', '404', 'private video'), 'CONTENT_UNAVAILABLE'),
        (('open failed: enoent', 'no such file or directory', 'filenotfounderror', 'enoent',
          'winerror 2', 'winerror 3', 'winerror 5', 'winerror 32', 'winerror 112', 'winerror 206',
          'no space left on device', 'enospc', 'permission denied', 'read-only file system', 'file name too long',
          '系统找不到指定', '拒绝访问', '磁盘空间不足', '文件名或扩展名太长'), 'EXPORT_FAILED'),
    ]:
        if any(n in lower for n in needles):
            return value
    return 'EXTRACTOR_CHANGED'
