"""哔哩哔哩原生扫码登录、账号状态校验与安全退出模块（借鉴 Ghost-Downloader-3 Passport 流程）。"""

import time
from typing import Any, Dict, Optional
from urllib.parse import parse_qs, urlsplit, urlunsplit

import requests

from core.config import config
from core.session_store import sessions

QR_GENERATE_API = "https://passport.bilibili.com/x/passport-login/web/qrcode/generate"
QR_POLL_API = "https://passport.bilibili.com/x/passport-login/web/qrcode/poll"
LOGIN_INFO_API = "https://api.bilibili.com/x/web-interface/nav"
LOGOUT_API = "https://passport.bilibili.com/login/exit/v2"
FINGER_SPI_API = "https://api.bilibili.com/x/frontend/finger/spi"

COOKIE_ORDER = ("SESSDATA", "DedeUserID", "DedeUserID__ckMd5", "bili_jct", "sid")

DESKTOP_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36"
)


def _apply_proxy(client: requests.Session, proxy_url: str) -> None:
    proxy = (proxy_url or "").strip()
    if not proxy:
        return
    parts = urlsplit(proxy)
    if parts.scheme.lower() in ("socks", "socks5"):
        proxy = urlunsplit(("socks5h", parts.netloc, parts.path, parts.query, parts.fragment))
    client.proxies.update({"http": proxy, "https": proxy})


def _build_session(proxy_url: str = "", seed_buvid: bool = True) -> requests.Session:
    client = requests.Session()
    client.headers.update(
        {
            "User-Agent": DESKTOP_UA,
            "Referer": "https://www.bilibili.com/",
            "Origin": "https://www.bilibili.com",
            "Accept": "application/json, text/plain, */*",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
        }
    )
    _apply_proxy(client, proxy_url if proxy_url != "" else config.proxy_url)
    if seed_buvid:
        try:
            resp = client.get(FINGER_SPI_API, timeout=5)
            data = (resp.json().get("data") or {}) if resp.ok else {}
            if data.get("b_3"):
                client.cookies.set("buvid3", str(data["b_3"]), domain=".bilibili.com")
            if data.get("b_4"):
                client.cookies.set("buvid4", str(data["b_4"]), domain=".bilibili.com")
        except Exception:
            pass
    return client


def _build_netscape_cookies(cookies: Dict[str, str], records=()) -> str:
    """将键值对拼装为标准 Netscape Cookie 文件文本（优先保留官方关键字段顺序）。"""
    rows = []
    metadata = {cookie.name: cookie for cookie in records
                if cookie.domain.lstrip('.') == 'bilibili.com'
                or cookie.domain.lstrip('.').endswith('.bilibili.com')}
    written = set()
    ordered_keys = list(COOKIE_ORDER) + [k for k in cookies if k not in COOKIE_ORDER]
    for name in ordered_keys:
        val = str(cookies.get(name) or "").strip()
        clean_name = str(name or "").strip()
        if not clean_name or not val:
            continue
        if any(ch in (clean_name + val) for ch in "\t\r\n\0"):
            continue
        written.add(clean_name)
        cookie = metadata.get(clean_name)
        if cookie is not None:
            if cookie.is_expired(): continue
            domain = cookie.domain
            prefix = '#HttpOnly_' if any(k.lower() == 'httponly' for k in cookie._rest) else ''
            secure = 'TRUE' if cookie.secure else 'FALSE'
            subdomains = 'TRUE' if domain.startswith('.') else 'FALSE'
            path = cookie.path or '/'
            if any(ch in domain + path for ch in "\t\r\n\0"): continue
            rows.append(f"{prefix}{domain}\t{subdomains}\t{path}\t{secure}\t{cookie.expires or 0}\t{clean_name}\t{cookie.value}")
        else:
            rows.append(f".bilibili.com\tTRUE\t/\tTRUE\t0\t{clean_name}\t{val}")
    if not rows:
        raise ValueError("未提取到有效哔哩哔哩 Cookie 字段")
    return "# Netscape HTTP Cookie File\n" + "\n".join(rows) + "\n"


def _load_saved_cookies() -> tuple[Dict[str, Any], Dict[str, str]]:
    sess_status = sessions.status("哔哩哔哩")
    jar = sessions.jar("哔哩哔哩")
    cookie_map: Dict[str, str] = {}
    for item in jar:
        if item.name and item.value is not None:
            cookie_map[item.name] = item.value
    if not cookie_map and sess_status.get("enabled", True) and config.bilibili_cookie.strip():
        raw = config.bilibili_cookie.strip()
        if "=" in raw:
            for chunk in raw.split(";"):
                if "=" in chunk:
                    k, v = chunk.split("=", 1)
                    if k.strip():
                        cookie_map[k.strip()] = v.strip()
        else:
            cookie_map["SESSDATA"] = raw
    return sess_status, cookie_map


def _guest_account_payload(
    *,
    has_session: bool = False,
    cookie_enabled: bool = True,
    verified: bool = False,
    uid: str = "",
    uname: str = "",
    vip_text: str = "未登录",
    status_text: str = "解锁 1080P60 / 4K 超清画质与大会员片源",
) -> Dict[str, Any]:
    return {
        "hasSession": bool(has_session),
        "cookieEnabled": bool(cookie_enabled),
        "isLoggedIn": False,
        "verified": bool(verified),
        "uid": uid,
        "uname": uname,
        "vipStatus": 0,
        "vipType": 0,
        "vipText": vip_text,
        "statusText": status_text,
    }


def generate_qrcode(proxy_url: str = "") -> Dict[str, Any]:
    """向哔哩哔哩 Passport 申请网页扫码登录二维码与轮询密钥。"""
    with _build_session(proxy_url=proxy_url) as client:
        resp = client.get(QR_GENERATE_API, timeout=10)
        resp.raise_for_status()
        payload = resp.json()
        if payload.get("code") != 0:
            raise RuntimeError(payload.get("message") or "获取哔哩哔哩登录二维码失败")
        data = payload.get("data") or {}
        url = str(data.get("url") or "").strip()
        qrcode_key = str(data.get("qrcode_key") or "").strip()
        if not url or not qrcode_key:
            raise RuntimeError("哔哩哔哩未返回有效的二维码参数")
        return {"url": url, "qrcodeKey": qrcode_key}


def poll_qrcode(qrcode_key: str, proxy_url: str = "") -> Dict[str, Any]:
    """轮询哔哩哔哩二维码扫码状态；确认登录后提取首方 Cookie 并写入 DPAPI 会话库。"""
    key = (qrcode_key or "").strip()
    if not key:
        raise ValueError("qrcodeKey 不能为空")

    with _build_session(proxy_url=proxy_url) as client:
        resp = client.get(QR_POLL_API, params={"qrcode_key": key}, timeout=10)
        resp.raise_for_status()
        payload = resp.json()
        data = payload.get("data") or {}
        code = int(data.get("code", -1))

        if code == 86101:
            return {"status": "waiting", "code": code, "message": "请使用哔哩哔哩手机客户端扫码"}
        if code == 86090:
            return {"status": "scanned", "code": code, "message": "已扫码，请在手机上确认登录"}
        if code == 86038:
            return {"status": "expired", "code": code, "message": "二维码已失效，请点击刷新"}
        if code != 0:
            msg = str(data.get("message") or payload.get("message") or "二维码登录状态异常")
            return {"status": "error", "code": code, "message": msg}

        merged: Dict[str, str] = {}
        for k, v in client.cookies.get_dict().items():
            if k and v:
                merged[k] = v
        for k, v in resp.cookies.get_dict().items():
            if k and v:
                merged[k] = v

        login_redirect = str(data.get("url") or "").strip()
        if login_redirect:
            query = parse_qs(urlsplit(login_redirect).query)
            for name in COOKIE_ORDER:
                vals = query.get(name)
                if vals and vals[0]:
                    merged.setdefault(name, vals[0])

        if not merged.get("SESSDATA"):
            raise RuntimeError("扫码确认后未返回 SESSDATA 登录凭据")

        netscape = _build_netscape_cookies(merged, [*client.cookies, *resp.cookies])
        sessions.import_text("哔哩哔哩", netscape)
        sessions.set_enabled("哔哩哔哩", True)
        if config.bilibili_cookie:
            config.bilibili_cookie = ""
            config.save()

    account = fetch_account_info(proxy_url=proxy_url, verify_online=True)
    return {
        "status": "confirmed",
        "code": 0,
        "message": "登录成功",
        "account": account,
    }


def fetch_account_info(proxy_url: str = "", verify_online: bool = True) -> Dict[str, Any]:
    """查询并在线校验当前保存的哔哩哔哩账号信息（用户名、UID、大会员状态）。"""
    sess_status, cookie_map = _load_saved_cookies()
    has_session = sess_status.get("state") == "IMPORTED" or bool(cookie_map.get("SESSDATA"))
    enabled = bool(sess_status.get("enabled", True))

    if not has_session:
        return _guest_account_payload(
            has_session=False,
            cookie_enabled=enabled,
            status_text="解锁 1080P60 / 4K 超清画质与大会员片源",
        )
    if not enabled:
        return _guest_account_payload(
            has_session=True,
            cookie_enabled=False,
            uid=str(cookie_map.get("DedeUserID") or ""),
            vip_text="已停用",
            status_text="已停用哔哩哔哩 Cookie（请在上方会话管理恢复启用）",
        )
    if not cookie_map.get("SESSDATA"):
        return _guest_account_payload(
            has_session=True,
            cookie_enabled=True,
            verified=False,
            uid=str(cookie_map.get("DedeUserID") or ""),
            vip_text="凭据无效",
            status_text="当前凭据缺少 SESSDATA，请重新扫码或导入完整 Cookie",
        )
    if not verify_online:
        return _guest_account_payload(
            has_session=True,
            cookie_enabled=True,
            uid=str(cookie_map.get("DedeUserID") or ""),
            vip_text="待验证",
            status_text="凭据已保存，点击刷新即可校验账号信息",
        )

    cookie_header = "; ".join(f"{k}={v}" for k, v in cookie_map.items() if k and v)
    try:
        with _build_session(proxy_url=proxy_url, seed_buvid=False) as client:
            resp = client.get(LOGIN_INFO_API, headers={"Cookie": cookie_header}, timeout=10)
            resp.raise_for_status()
            payload = resp.json()
    except (requests.RequestException, ValueError):
        return _guest_account_payload(
            has_session=True,
            cookie_enabled=True,
            verified=False,
            uid=str(cookie_map.get("DedeUserID") or ""),
            vip_text="待验证",
            status_text="凭据已保存，暂时无法连接哔哩哔哩校验账号状态",
        )

    data = payload.get("data") or {}
    if payload.get("code") == 0 and data.get("isLogin") is True and data.get("mid"):
        uid = str(data["mid"])
        uname = str(data.get("uname") or "").strip()
        vip_status = int(data.get("vipStatus") or 0)
        vip_type = int(data.get("vipType") or 0)
        vip_label = str(((data.get("vip") or {}).get("label") or {}).get("text") or "").strip()
        if vip_status == 1:
            vip_text = vip_label or ("年度大会员" if vip_type == 2 else "大会员")
        else:
            vip_text = "未开通"
        sessions.record_validation(
            "哔哩哔哩",
            {"id": uid, "name": uname, "verified": True, "checkedAt": int(time.time() * 1000)},
        )
        return {
            "hasSession": True,
            "cookieEnabled": True,
            "isLoggedIn": True,
            "verified": True,
            "uid": uid,
            "uname": uname,
            "vipStatus": vip_status,
            "vipType": vip_type,
            "vipText": vip_text,
            "statusText": f"用户名：{uname} · UID：{uid} · 会员状态：{vip_text}",
        }

    sessions.record_validation(
        "哔哩哔哩",
        {"id": "", "name": "", "verified": False, "checkedAt": int(time.time() * 1000)},
    )
    return _guest_account_payload(
        has_session=True,
        cookie_enabled=True,
        verified=True,
        vip_text="凭据已失效",
        status_text="哔哩哔哩登录凭据已过期或失效，请重新扫码登录",
    )


def logout(proxy_url: str = "") -> Dict[str, Any]:
    """调用哔哩哔哩官方退出接口注销会话，并清空本地加密会话与 WebView2 登录状态。"""
    _, cookie_map = _load_saved_cookies()
    bili_jct = str(cookie_map.get("bili_jct") or "").strip()
    cookie_header = "; ".join(f"{k}={v}" for k, v in cookie_map.items() if k and v)

    if bili_jct and cookie_header:
        try:
            with _build_session(proxy_url=proxy_url, seed_buvid=False) as client:
                client.post(
                    LOGOUT_API,
                    headers={
                        "Cookie": cookie_header,
                        "Content-Type": "application/x-www-form-urlencoded",
                    },
                    data={"biliCSRF": bili_jct, "gourl": "https://www.bilibili.com/"},
                    timeout=6,
                )
        except Exception:
            pass

    if config.bilibili_cookie:
        config.bilibili_cookie = ""
        config.save()

    from core.browser_login import browser_login
    browser_login.clear("哔哩哔哩")
    return fetch_account_info(proxy_url=proxy_url, verify_online=False)
