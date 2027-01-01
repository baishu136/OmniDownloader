"""
OmniDownloader B站原生极速直连解析与下载引擎 (Windows 移植版)
支持常规视频、多P分集、番剧合集、DASH 原生音视频分离流下载、FFmpeg 高效混流与 Cookie 鉴权
"""

import os
import re
import json
import time
import asyncio
from core.resource_budget import below_normal
import threading
from pathlib import Path
from typing import Optional, List, Dict, Any, Callable
from urllib.parse import parse_qs, parse_qsl, urlsplit, urlunsplit
import requests

from core.models import VideoMetadata, FormatOption, DownloadTask, DownloadType, TaskStatus
from core.config import config
from engine.ffmpeg_helper import FFmpegHelper

PC_UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"
BV_PATTERN = re.compile(r"BV[a-zA-Z0-9]{10}|av[0-9]+", re.IGNORECASE)
AU_PATTERN = re.compile(r"/audio/au([0-9]+)(?:/|$)", re.IGNORECASE)


def _selected_part(url, identifier, data):
    """Use the same archive and part for metadata, size probes and downloads."""
    query = parse_qs(urlsplit(url).query, keep_blank_values=True)
    raw = query.get('p', query.get('page', ['1']))[0]
    pages = data.get('pages') or [data]
    if not re.fullmatch(r'[0-9]{1,9}', raw) or not 1 <= int(raw) <= len(pages):
        raise ValueError('[CONTENT_UNAVAILABLE] 指定的分P不存在')
    number = int(raw)
    part = pages[number - 1]
    if not part.get('cid'):
        raise ValueError('[MEDIA_UNCONFIRMED] 未取得分P编号')
    if identifier.startswith('BV') and data.get('bvid') and data['bvid'] != identifier:
        raise ValueError('[MEDIA_ID_MISMATCH] 作品编号已改变')
    if identifier.startswith('av'):
        if data.get('aid') and str(data['aid']) != identifier[2:]:
            raise ValueError('[MEDIA_ID_MISMATCH] 作品编号已改变')
        identifier = data.get('bvid') or ''
        if not re.fullmatch(r'BV[A-Za-z0-9]{10}', identifier):
            raise ValueError('[MEDIA_UNCONFIRMED] 未取得对应的 BV 号')
    return identifier, number, part


def sanitize_filename(name: str) -> str:
    """清理文件名中的非法字符"""
    clean = re.sub(r'[\\/:*?"<>|]', "_", name).strip()
    return clean[:120] if len(clean) > 120 else clean


def format_duration(seconds: int) -> str:
    """格式化秒数为时分秒"""
    if seconds <= 0:
        return "未知"
    m, s = divmod(seconds, 60)
    h, m = divmod(m, 60)
    return f"{h:02d}:{m:02d}:{s:02d}" if h > 0 else f"{m:02d}:{s:02d}"


def _parse_frame_rate(raw_rate) -> int:
    try:
        parts = str(raw_rate or "0").split("/")
        if len(parts) == 2 and float(parts[1]):
            return int(round(float(parts[0]) / float(parts[1])))
        return int(round(float(parts[0])))
    except Exception:
        return 0


def _build_bili_audio_formats(audio_streams: list, duration_sec: float) -> List[FormatOption]:
    from engine.size_helper import resolve_format_size_fields
    items: List[FormatOption] = []
    for a in sorted(audio_streams or [], key=lambda s: float(s.get("bandwidth") or 0), reverse=True):
        bw = float(a.get("bandwidth") or 0)
        sz_bytes, sz_src, sz_text = resolve_format_size_fields(
            exact_bytes=a.get("size"),
            bitrate_bps=bw,
            duration_sec=duration_sec,
        )
        items.append(FormatOption(
            formatId=f'audio-{a.get("id")}',
            resolutionLabel="音频",
            ext="m4a",
            isAudioOnly=True,
            acodec=a.get("codecs") or "mp4a.40.2",
            videoBitrateKbps=round(bw / 1000.0, 1) if bw > 0 else 0,
            sizeBytes=sz_bytes,
            sizeSource=sz_src,
            approximateSize=sz_text,
        ))
    return items


def _build_bili_video_formats(video_streams: list, duration_sec: float, audio_formats: List[FormatOption]) -> List[FormatOption]:
    from engine.quality import label
    from engine.size_helper import resolve_format_size_fields
    best_audio = next((a for a in audio_formats if a.size_bytes and a.size_bytes > 0), None)
    best_audio_bytes = best_audio.size_bytes if best_audio else None
    best_audio_source = best_audio.size_source if best_audio else "unknown"

    formats: List[FormatOption] = []
    for v in sorted(video_streams or [], key=lambda f: ((f.get("width") or 0) * (f.get("height") or 0), f.get("bandwidth") or 0), reverse=True):
        w, h = v.get("width") or 0, v.get("height") or 0
        bw = float(v.get("bandwidth") or 0)
        sz_bytes, sz_src, sz_text = resolve_format_size_fields(
            exact_bytes=v.get("size"),
            bitrate_bps=bw,
            duration_sec=duration_sec,
        )
        qid = int(v.get("id") or 0)
        dyn_range = "Dolby Vision" if qid == 126 else ("HDR" if qid == 125 else "")
        formats.append(FormatOption(
            formatId=f'{v.get("id")}-{v.get("codecid", 0)}',
            resolutionLabel=label(w, h),
            width=w,
            height=h,
            fps=_parse_frame_rate(v.get("frame_rate")),
            vcodec=v.get("codecs") or "",
            dynamicRange=dyn_range,
            isVideoOnly=True,
            ext="mp4",
            videoBitrateKbps=round(bw / 1000.0, 1) if bw > 0 else 0,
            sizeBytes=sz_bytes,
            sizeSource=sz_src,
            approximateSize=sz_text,
            audioSizeBytes=best_audio_bytes,
            audioSizeSource=best_audio_source,
        ))
    return formats


def _scale_formats_for_duration(formats: List[FormatOption], duration_sec: float, best_audio_kbps: float = 0) -> List[FormatOption]:
    from engine.size_helper import resolve_format_size_fields
    if duration_sec <= 0:
        return formats
    scaled: List[FormatOption] = []
    audio_bytes, audio_src, _ = resolve_format_size_fields(bitrate_kbps=best_audio_kbps, duration_sec=duration_sec)
    for fmt in formats:
        sz_bytes, sz_src, sz_text = resolve_format_size_fields(
            bitrate_kbps=fmt.video_bitrate_kbps,
            duration_sec=duration_sec,
        )
        if sz_bytes:
            scaled.append(fmt.model_copy(update={
                "size_bytes": sz_bytes,
                "size_source": sz_src,
                "approximate_size": sz_text,
                "audio_size_bytes": audio_bytes if audio_bytes else fmt.audio_size_bytes,
                "audio_size_source": audio_src if audio_bytes else fmt.audio_size_source,
            }))
        else:
            scaled.append(fmt)
    return scaled


def collection_items(data, bvid, owner, pic, formats, account, raw_video_streams=None, raw_audio_streams=None):
    """Expand pages or UGC seasons with each child's own BV/CID and duration."""
    pages = data.get('pages') or []
    children = []
    if len(pages) > 1:
        rows = [(bvid, p, f"P{p.get('page', i + 1)} {p.get('part') or ''}", pic, p.get('duration') or 0)
                for i, p in enumerate(pages)]
    else:
        season = data.get('ugc_season') or {}
        rows = []
        for section in season.get('sections') or []:
            for ep in section.get('episodes') or []:
                arc, page = ep.get('arc') or {}, ep.get('page') or {}
                target = ep.get('bvid') or arc.get('bvid') or ''
                if not re.fullmatch(r'BV[a-zA-Z0-9]{10}', target): continue
                page = dict(page, cid=page.get('cid') or arc.get('cid'))
                rows.append((target, page, f"[{season.get('title') or '合集'}] {ep.get('title') or arc.get('title') or target}",
                             arc.get('pic') or pic, arc.get('duration') or page.get('duration') or 0))
    seen = set()
    for index, (target, page, title, cover, duration) in enumerate(rows):
        number = int(page.get('page') or index + 1) if len(pages) > 1 else 1
        identity = (target, number)
        if identity in seen: continue
        seen.add(identity)
        cid = page.get('cid')
        dur_sec = float(duration or 0)
        child_audio = _build_bili_audio_formats(raw_audio_streams, dur_sec) if raw_audio_streams is not None else []
        if raw_video_streams is not None:
            child_formats = _build_bili_video_formats(raw_video_streams, dur_sec, child_audio)
        else:
            child_formats = _scale_formats_for_duration(formats, dur_sec)
        children.append(VideoMetadata(url=f'https://www.bilibili.com/video/{target}' + (f'?p={number}' if number > 1 else ''),
            title=title, author=owner, durationText=format_duration(duration),
            mediaId=f'{target}:{cid}' if cid else '', expectedDurationMs=int(duration * 1000),
            thumbnailUrl='https:' + cover if cover.startswith('//') else cover,
            accountId=account['id'], accountName=account['name'], accountVerifiedAt=account['checkedAt'],
            siteName='哔哩哔哩', availableVideoFormats=child_formats, availableAudioFormats=child_audio))
    return children


class BilibiliDirectExtractor:
    """B站原生解析与下载"""
    session = requests.Session()
    session.headers.update({"User-Agent": PC_UA})
    _cookies_ready = False
    _cookie_lock = threading.Lock()
    _guest_cookies: Dict[str, str] = {}
    _guest_cookies_at: float = 0.0
    _GUEST_COOKIE_TTL_SEC: float = 24 * 3600.0
    _WBI_KEY_TTL_SEC: float = 6 * 3600.0
    _probe_sources: Dict[str, Dict[str, Any]] = {}
    _thread_local = threading.local()

    @classmethod
    def _new_session(cls) -> requests.Session:
        """创建独立 Session（禁止读取系统环境变量代理），规避多线程共享状态竞争。"""
        sess = requests.Session()
        sess.trust_env = False
        sess.headers.update({"User-Agent": PC_UA})
        proxy = cls._normalized_proxy()
        if proxy:
            sess.proxies = {"http": proxy, "https": proxy}
        return sess

    @classmethod
    def _get_thread_session(cls) -> requests.Session:
        """按线程复用 Keep-Alive 连接池，代理变更时自动重建；若外部显式替换 cls.session.get/request 则兼容走 cls.session。"""
        if "get" in cls.session.__dict__ or "request" in cls.session.__dict__:
            return cls.session
        proxy = cls._normalized_proxy()
        cached = getattr(cls._thread_local, "session", None)
        cached_proxy = getattr(cls._thread_local, "proxy", None)
        if cached is None or cached_proxy != proxy:
            if cached is not None:
                try:
                    cached.close()
                except Exception:
                    pass
            cached = cls._new_session()
            cls._thread_local.session = cached
            cls._thread_local.proxy = proxy
        return cached

    @classmethod
    def _normalized_proxy(cls) -> str:
        proxy = (config.proxy_url or "").strip()
        if not proxy:
            return ""
        parts = urlsplit(proxy)
        if parts.scheme.lower() in ("socks", "socks5"):
            return urlunsplit(("socks5h", parts.netloc, parts.path, parts.query, parts.fragment))
        return proxy

    @classmethod
    def _apply_proxy(cls) -> None:
        proxy = cls._normalized_proxy()
        cls.session.proxies = {"http": proxy, "https": proxy} if proxy else {}

    @classmethod
    def _ensure_cookies(cls, force_refresh: bool = False):
        """自动从 B 站官方接口获取并缓存合规 buvid3 / buvid4（24h TTL），避免匿名请求触发 412 风控拦截"""
        from engine.media_errors import sanitize
        with cls._cookie_lock:
            expired = (time.monotonic() - cls._guest_cookies_at) >= cls._GUEST_COOKIE_TTL_SEC
            if not force_refresh and not expired and cls._cookies_ready and cls._guest_cookies.get("buvid3"):
                return
            collected: Dict[str, str] = {}
            client = cls._get_thread_session()
            if True:
                try:
                    resp = client.get(
                        "https://api.bilibili.com/x/frontend/finger/spi",
                        headers={
                            "User-Agent": PC_UA,
                            "Referer": "https://www.bilibili.com/",
                            "Origin": "https://www.bilibili.com",
                        },
                        timeout=6,
                    )
                    payload = resp.json() if getattr(resp, "status_code", 200) < 400 else {}
                    data = payload.get("data") or {}
                    b3 = data.get("b_3")
                    b4 = data.get("b_4")
                    if b3:
                        collected["buvid3"] = str(b3)
                    if b4:
                        collected["buvid4"] = str(b4)
                except Exception as e:
                    print(f"[BilibiliExtractor] 初始化 buvid3 提示: {sanitize(e)}")

                if not collected.get("buvid3"):
                    try:
                        home = client.get(
                            "https://www.bilibili.com/",
                            headers={"User-Agent": PC_UA},
                            timeout=6,
                        )
                        for item in getattr(home, "cookies", ()) or ():
                            if item.name in ("buvid3", "buvid4", "b_nut") and item.value:
                                collected[item.name] = str(item.value)
                    except Exception:
                        pass

            if collected:
                cls._guest_cookies.update(collected)
                cls._guest_cookies_at = time.monotonic()
                cls._cookies_ready = True

    @classmethod
    def _refresh_guest_cookies(cls) -> bool:
        """命中 412 或风控拒绝时尝试刷新临时设备标识，未取得新值返回 False。"""
        before = dict(cls._guest_cookies)
        cls._ensure_cookies(force_refresh=True)
        return bool(cls._guest_cookies) and cls._guest_cookies != before

    @classmethod
    def _get_cookie_header(cls) -> str:
        """组合保底设备 Cookie 与用户保存凭据，避免清空 session 导致 buvid3 丢失或同名 Cookie 冲突。"""
        cls._apply_proxy()
        cls._ensure_cookies()
        with cls._cookie_lock:
            # 清空 session 内可能残存的过期账户 Cookie，避免覆盖已停用/已退出的会话状态
            cls.session.cookies.clear()
        from core.session_store import sessions
        bili_enabled = sessions.is_enabled("哔哩哔哩")
        cookie_map: Dict[str, str] = dict(cls._guest_cookies)
        if bili_enabled:
            for item in sessions.jar("哔哩哔哩"):
                if item.name and item.value is not None:
                    cookie_map[item.name] = str(item.value)

            user_cookie = config.bilibili_cookie.strip()
            if user_cookie:
                if "=" not in user_cookie and ";" not in user_cookie:
                    cookie_map["SESSDATA"] = user_cookie
                else:
                    for part in user_cookie.split(";"):
                        if "=" in part:
                            k, v = part.split("=", 1)
                            if k.strip():
                                cookie_map[k.strip()] = v.strip()

            # 自定义 Cookie 仅作为补充：内置会话/旧配置已存在的同名键保持优先。
            from core.custom_cookies import cookie_jar_for_url
            for item in cookie_jar_for_url("https://www.bilibili.com/"):
                if item.name and item.value is not None and str(item.name) not in cookie_map:
                    cookie_map[str(item.name)] = str(item.value)

        return "; ".join(f"{k}={v}" for k, v in cookie_map.items() if k and v)

    @classmethod
    def _verify_account(cls, headers):
        result = {'id': '', 'name': '', 'verified': False, 'checkedAt': int(time.time() * 1000)}
        if 'SESSDATA=' in headers.get('Cookie', ''):
            try:
                client = cls._get_thread_session()
                response = client.get('https://api.bilibili.com/x/web-interface/nav', headers=headers, timeout=10).json()
                data = response.get('data') or {}
                if response.get('code') == 0 and data.get('isLogin') is True and data.get('mid'):
                    result.update(id=str(data['mid']), name=data.get('uname') or '', verified=True)
            except (requests.RequestException, ValueError): pass
        from core.session_store import sessions
        sessions.record_validation('哔哩哔哩', result)
        return result

    @classmethod
    def extract_auid(cls, url: str) -> Optional[str]:
        """从 URL 中识别提取 B 站音频 au 号（返回纯数字 sid）。"""
        parts = urlsplit(url)
        host = (parts.hostname or '').lower()
        if not (host == 'bilibili.com' or host.endswith('.bilibili.com')):
            return None
        match = AU_PATTERN.search(parts.path)
        if match:
            return match.group(1)
        if '/audio/' in parts.path.lower():
            sid = parse_qs(parts.query).get('sid', [''])[0].strip()
            if re.fullmatch(r'[0-9]+', sid):
                return sid
        return None

    @classmethod
    def _audio_headers(cls, auid: str) -> Dict[str, str]:
        return {
            "User-Agent": PC_UA,
            "Referer": f"https://www.bilibili.com/audio/au{auid}",
            "Origin": "https://www.bilibili.com",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
            "Cookie": cls._get_cookie_header(),
        }

    @classmethod
    def _fetch_audio_play(cls, auid: str, headers: Dict[str, str], quality: int = 3, mid: str = "0") -> dict:
        """优先调用返回完整档位表与 320k 流的 music-service-c/url，失败时回退 web/url。"""
        primary_url = (
            f"https://api.bilibili.com/audio/music-service-c/url"
            f"?songid={auid}&quality={quality}&privilege=2&mid={mid or '0'}&platform=web"
        )
        primary = cls._request_json(primary_url, headers, "音频播放")
        if primary.get("code") == 0 and (primary.get("data") or {}).get("cdns"):
            return primary
        fallback_url = (
            f"https://www.bilibili.com/audio/music-service-c/web/url"
            f"?sid={auid}&privilege=2&quality={quality}"
        )
        fallback = cls._request_json(fallback_url, headers, "音频播放")
        return fallback if (fallback.get("code") == 0 and (fallback.get("data") or {}).get("cdns")) else primary

    @staticmethod
    def _parse_audio_bps_kbps(raw_bps: Any, qtype: int) -> float:
        text = str(raw_bps or "").strip().lower()
        m = re.search(r"([0-9]+(?:\.[0-9]+)?)\s*(k|m)?", text)
        if m:
            val = float(m.group(1))
            unit = m.group(2)
            return val * 1000.0 if unit == "m" else val
        return {3: 900.0, 2: 320.0, 1: 192.0, 0: 128.0}.get(int(qtype), 192.0)

    @staticmethod
    def _infer_audio_ext(cdn_url: str, qtype: int) -> tuple[str, str]:
        path = urlsplit(cdn_url).path.lower()
        if path.endswith(".flac") or qtype == 3:
            return "flac", "flac"
        if path.endswith(".mp3"):
            return "mp3", "mp3"
        return "m4a", "mp4a.40.2"

    @classmethod
    def _extract_audio_sync(cls, raw_url: str, auid: str) -> VideoMetadata:
        from engine.size_helper import resolve_format_size_fields

        headers = cls._audio_headers(auid)
        info_resp = cls._request_json(
            f"https://www.bilibili.com/audio/music-service-c/web/song/info?sid={auid}",
            headers,
            "音频信息",
        )
        _validate_api_response(info_resp, "音频信息")
        data = info_resp.get("data") or {}
        if not data or str(data.get("id") or "") not in ("", auid):
            raise RuntimeError("[MEDIA_ID_MISMATCH] 平台未返回目标音频作品")

        account = cls._verify_account(headers)
        play_resp = cls._fetch_audio_play(auid, headers, quality=3, mid=account["id"] or "0")
        _validate_api_response(play_resp, "音频播放")
        play_data = play_resp.get("data") or {}
        cdns = [u for u in (play_data.get("cdns") or []) if isinstance(u, str) and u.startswith("http")]
        if not cdns:
            raise RuntimeError("[ACCESS_DENIED] 当前账号未获取到该音频的播放地址，可能需要大会员或付费权益")

        duration = int(data.get("duration") or 0)
        returned_type = int(play_data.get("type") if play_data.get("type") is not None else 2)
        actual_ext, actual_codec = cls._infer_audio_ext(cdns[0], returned_type)
        qualities = play_data.get("qualities") or []
        audio_formats: List[FormatOption] = []
        if qualities:
            for q in sorted(qualities, key=lambda x: int(x.get("type", 0)), reverse=True):
                qtype = int(q.get("type", 0))
                if qtype > returned_type and not account["verified"]:
                    continue
                kbps = cls._parse_audio_bps_kbps(q.get("bps"), qtype)
                ext = "flac" if qtype == 3 else actual_ext
                codec = "flac" if qtype == 3 else actual_codec
                sz_bytes, sz_src, sz_text = resolve_format_size_fields(
                    bitrate_kbps=kbps,
                    duration_sec=float(duration),
                )
                desc = str(q.get("desc") or "").strip() or f"音质 {qtype}"
                label_text = f"{desc} ({int(round(kbps))}kbps)" if kbps > 0 else desc
                audio_formats.append(FormatOption(
                    formatId=f"au-q{qtype}",
                    resolutionLabel=label_text,
                    ext=ext,
                    isAudioOnly=True,
                    acodec=codec,
                    videoBitrateKbps=round(kbps, 1),
                    sizeBytes=sz_bytes,
                    sizeSource=sz_src,
                    approximateSize=sz_text,
                    note=str(q.get("tag") or "B站音乐").strip() or "B站音乐",
                ))
        if not audio_formats:
            kbps = cls._parse_audio_bps_kbps("", returned_type)
            sz_bytes, sz_src, sz_text = resolve_format_size_fields(
                bitrate_kbps=kbps,
                duration_sec=float(duration),
            )
            audio_formats.append(FormatOption(
                formatId=f"au-q{returned_type}",
                resolutionLabel=f"B站音频 ({int(round(kbps))}kbps)",
                ext=actual_ext,
                isAudioOnly=True,
                acodec=actual_codec,
                videoBitrateKbps=round(kbps, 1),
                sizeBytes=sz_bytes,
                sizeSource=sz_src,
                approximateSize=sz_text,
                note="B站音乐",
            ))

        title = str(data.get("title") or play_data.get("title") or f"au{auid}").strip()
        author = str(data.get("author") or data.get("uname") or "B站音乐人").strip()
        cover = str(data.get("cover") or play_data.get("cover") or "").strip()
        if cover.startswith("//"):
            cover = "https:" + cover
        elif cover.startswith("http://"):
            cover = "https://" + cover[7:]
        canonical_url = f"https://www.bilibili.com/audio/au{auid}"

        return VideoMetadata(
            url=canonical_url,
            mediaId=f"au{auid}",
            expectedDurationMs=duration * 1000,
            accessState="FULL" if cdns else "DENIED",
            accountId=account["id"],
            accountName=account["name"],
            accountVerifiedAt=account["checkedAt"],
            exclusiveType="REGULAR",
            accessEvidence=[f"accountVerified={account['verified']}", "audioApi=music-service-c", f"returnedType={returned_type}"],
            title=title,
            author=author,
            durationText=format_duration(duration),
            thumbnailUrl=cover,
            siteName="哔哩哔哩",
            availableVideoFormats=[],
            availableAudioFormats=audio_formats,
            multiMediaList=[],
        )

    @classmethod
    async def _download_audio(cls, task, auid: str, on_progress, cancel_event) -> str:
        from engine.ytdlp_engine import YtDlpEngine

        headers = cls._audio_headers(auid)
        account = await asyncio.to_thread(cls._verify_account, headers)
        fid = str(task.selected_video_format_id or task.selected_resolution or "").strip()
        m_q = re.fullmatch(r"au-q([0-3])", fid)
        want_q = int(m_q.group(1)) if m_q else 3

        info_resp = await asyncio.to_thread(
            cls._request_json,
            f"https://www.bilibili.com/audio/music-service-c/web/song/info?sid={auid}",
            headers,
            "音频信息",
        )
        _validate_api_response(info_resp, "音频信息")
        song = info_resp.get("data") or {}
        if task.media_id and task.media_id != f"au{auid}":
            raise ValueError("[MEDIA_ID_MISMATCH] 音频作品身份已改变")

        play_resp = await asyncio.to_thread(cls._fetch_audio_play, auid, headers, want_q, account["id"] or "0")
        _validate_api_response(play_resp, "音频播放")
        play_data = play_resp.get("data") or {}
        cdns = [u for u in (play_data.get("cdns") or []) if isinstance(u, str) and u.startswith("http")]
        if not cdns:
            raise RuntimeError("[ACCESS_DENIED] 当前账号未获取到该音频的播放地址，可能需要大会员或付费权益")

        returned_type = int(play_data.get("type") if play_data.get("type") is not None else want_q)
        ext, acodec = cls._infer_audio_ext(cdns[0], returned_type)
        abr_kbps = cls._parse_audio_bps_kbps("", returned_type)
        canonical_url = f"https://www.bilibili.com/audio/au{auid}"
        info = dict(
            id=f"au{auid}",
            title=task.title or song.get("title") or f"au{auid}",
            webpage_url=canonical_url,
            extractor="BilibiliAudioNative",
            duration=song.get("duration") or 0,
            thumbnail=task.thumbnail_url or song.get("cover") or "",
            formats=[dict(
                format_id=f"au-q{returned_type}",
                url=cdns[0],
                _backup_urls=cdns[1:],
                ext=ext,
                vcodec="none",
                acodec=acodec,
                abr=abr_kbps,
            )],
            http_headers={"User-Agent": PC_UA, "Referer": canonical_url, "Origin": "https://www.bilibili.com"},
        )
        audio_task = task.model_copy(update={"download_type": DownloadType.AUDIO_ONLY}) if task.download_type in (DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY) else task
        cache_key = YtDlpEngine._key(audio_task.url, "哔哩哔哩")
        with YtDlpEngine._lock:
            YtDlpEngine._cache[cache_key] = (time.monotonic(), info)
        try:
            return await YtDlpEngine.download(audio_task, on_progress, cancel_event)
        except Exception as exc:
            if cancel_event.is_set():
                raise
            from engine.media_errors import code
            if code(exc) not in ("NETWORK_ERROR", "ACCESS_DENIED", "CONTENT_UNAVAILABLE", "EXTRACTOR_CHANGED"):
                raise
            backups = info["formats"][0].get("_backup_urls") or []
            if not backups:
                raise
            info["formats"][0]["url"] = backups.pop(0)
            on_progress(0, "", "切换 B 站音频备用 CDN 节点重试", TaskStatus.DOWNLOADING)
            with YtDlpEngine._lock:
                YtDlpEngine._cache[cache_key] = (time.monotonic(), info)
            return await YtDlpEngine.download(audio_task, on_progress, cancel_event)

    @classmethod
    def extract_bvid(cls, url: str) -> Optional[str]:
        """从 URL 中识别提取 BV 号或 av 号"""
        parts = urlsplit(url)
        # Ignore codec strings (av01) and unrelated identifiers in tracking parameters.
        for segment in parts.path.split('/'):
            if BV_PATTERN.fullmatch(segment):
                return ('BV' if segment[:2].lower() == 'bv' else 'av') + segment[2:]
        query = parse_qs(parts.query)
        bv = query.get('bvid', [''])[0]
        if re.fullmatch(r'(?i)BV[a-z0-9]{10}', bv):
            return 'BV' + bv[2:]
        aid = query.get('aid', [''])[0]
        return 'av' + aid if re.fullmatch(r'[0-9]+', aid) else None

    @classmethod
    async def extract(cls, raw_url: str) -> VideoMetadata:
        """异步解析 B 站视频元数据与分P/清晰度"""
        return await asyncio.to_thread(below_normal, cls._extract_sync, raw_url)

    @classmethod
    def _extract_sync(cls, raw_url: str) -> VideoMetadata:
        auid = cls.extract_auid(raw_url)
        if auid:
            return cls._extract_audio_sync(raw_url, auid)
        bvid = cls.extract_bvid(raw_url)
        if not bvid:
            raise ValueError("未能识别到 B 站视频 ID (BV/av)，请检查链接")

        headers = {
            "User-Agent": PC_UA,
            "Referer": "https://www.bilibili.com/",
            "Origin": "https://www.bilibili.com",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
            "Cookie": cls._get_cookie_header(),
        }

        # 1. 获取视频基本信息（遇风控拒绝自动回退 WBI 信息接口）
        resp_json = cls._view_info(bvid, headers)

        _validate_api_response(resp_json, '信息')

        data = resp_json["data"]
        bvid, target_p, part = _selected_part(raw_url, bvid, data)
        cid = part['cid']
        account = cls._verify_account(headers)
        exclusive = data.get('is_upower_exclusive', (data.get('rights') or {}).get('is_upower_exclusive'))
        if exclusive == 1 and not account['verified']: raise RuntimeError('[AUTH_REQUIRED] 充电专属需要验证对应权益账号')
        title = data.get("title", "B站视频")
        pic = data.get("pic", "")
        if pic.startswith("//"):
            pic = "https:" + pic
        duration = data.get("duration", 0)
        owner = data.get("owner", {}).get("name", "B站UP主")

        # 2. 获取清晰度列表 (DASH playurl)
        play_api = f"https://api.bilibili.com/x/player/playurl?bvid={bvid}&cid={cid}&qn=120&fnval=4048&fnver=0&fourk=1"
        play_resp = cls._playinfo(play_api, headers)

        video_formats: List[FormatOption] = []
        validate_playback(play_resp)
        play_resp = cls._expand(play_resp, play_api, headers)
        play_data = play_resp.get("data", {})
        accept_quality = play_data.get("accept_quality", [])
        accept_desc = play_data.get("accept_description", [])

        # Real DASH candidates; dimensions and codec are separate from Bilibili qn.
        part_duration_sec = float(part.get("duration") or 0)
        dash = play_data.get("dash") or {}
        streams = dash.get("video", [])
        audio_streams = dash.get("audio", [])
        audio_formats = _build_bili_audio_formats(audio_streams, part_duration_sec)
        video_formats = _build_bili_video_formats(streams, part_duration_sec, audio_formats)

        if not video_formats:
            raise RuntimeError('[MEDIA_UNCONFIRMED] 当前账号未取得真实DASH格式，请检查登录和权益')

        canonical_url = f"https://www.bilibili.com/video/{bvid}" + (f"?p={target_p}" if target_p > 1 else "")
        stream_urls = {f'{v.get("id")}-{v.get("codecid", 0)}': (v.get("baseUrl") or v.get("base_url") or "") for v in streams}
        audio_urls = {f'audio-{a.get("id")}': (a.get("baseUrl") or a.get("base_url") or "") for a in audio_streams}
        with cls._cookie_lock:
            if len(cls._probe_sources) >= 64:
                cls._probe_sources.clear()
            cls._probe_sources[canonical_url] = {
                "created": time.monotonic(),
                "headers": {"User-Agent": PC_UA, "Referer": canonical_url, "Origin": "https://www.bilibili.com"},
                "video": stream_urls,
                "audio": audio_urls,
            }

        expected_part = int(part_duration_sec * 1000)
        returned = play_data.get('timelength', 0)
        if expected_part and returned and returned + 2000 < expected_part: raise RuntimeError('[PREVIEW_ONLY] 平台返回时长短于目标分P')
        multi_list = collection_items(data, bvid, owner, pic, video_formats, account, raw_video_streams=streams, raw_audio_streams=audio_streams)
        final_title = f"{title} (共{len(multi_list)}集)" if multi_list else title
        return VideoMetadata(
            url=canonical_url,
            mediaId=f"{bvid}:{cid}", expectedDurationMs=expected_part,
            accessState=access_state(None if exclusive is None else exclusive == 1, account['verified'], bool(streams), False, expected_part, returned),
            accountId=account['id'], accountName=account['name'], accountVerifiedAt=account['checkedAt'],
            exclusiveType='UPOWER' if exclusive == 1 else 'REGULAR' if exclusive == 0 else 'UNKNOWN',
            accessEvidence=[f"accountVerified={account['verified']}", f"exclusive={exclusive}", "playurl.code=0", "dash=true", f"expectedMs={expected_part}", f"returnedMs={returned}"],
            title=final_title,
            author=owner,
            durationText=format_duration(int(part_duration_sec) or duration),
            thumbnailUrl=pic,
            siteName="哔哩哔哩",
            availableVideoFormats=video_formats,
            availableAudioFormats=audio_formats,
            multiMediaList=multi_list
        )

    @classmethod
    def probe_part_streams(cls, raw_url: str) -> Optional[Dict[str, Any]]:
        """按需仅拉取当前切选的单一分P/合集条目的流地址供体积探测使用，不批量探测全部剧集。"""
        bvid = cls.extract_bvid(raw_url)
        if not bvid:
            return None
        headers = {
            "User-Agent": PC_UA,
            "Referer": "https://www.bilibili.com/",
            "Origin": "https://www.bilibili.com",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
            "Cookie": cls._get_cookie_header(),
        }
        try:
            view = cls._view_info(bvid, headers)
            if view.get("code", 0) != 0:
                return None
            data = view.get("data") or {}
            bvid, target_p, part = _selected_part(raw_url, bvid, data)
            cid = part['cid']
            play_api = f"https://api.bilibili.com/x/player/playurl?bvid={bvid}&cid={cid}&qn=120&fnval=4048&fnver=0&fourk=1"
            play_resp = cls._playinfo(play_api, headers)
            if play_resp.get("code", 0) != 0:
                return None
            play_resp = cls._expand(play_resp, play_api, headers)
            dash = (play_resp.get("data") or {}).get("dash") or {}
            streams = dash.get("video", [])
            audio_streams = dash.get("audio", [])
            canonical_url = f"https://www.bilibili.com/video/{bvid}" + (f"?p={target_p}" if target_p > 1 else "")
            entry = {
                "created": time.monotonic(),
                "headers": {"User-Agent": PC_UA, "Referer": canonical_url, "Origin": "https://www.bilibili.com"},
                "video": {f'{v.get("id")}-{v.get("codecid", 0)}': (v.get("baseUrl") or v.get("base_url") or "") for v in streams},
                "audio": {f'audio-{a.get("id")}': (a.get("baseUrl") or a.get("base_url") or "") for a in audio_streams},
            }
            with cls._cookie_lock:
                if len(cls._probe_sources) >= 64:
                    cls._probe_sources.clear()
                cls._probe_sources[canonical_url] = entry
            return entry
        except Exception:
            return None

    @classmethod
    def _request_json(cls, url: str, headers: Dict[str, str], context: str, allow_412_refresh: bool = True) -> dict:
        """安全请求 B 站 JSON 接口：识别 404/412/429/401/403 及非 JSON 拦截页，必要时刷新 buvid 后重试一次。"""
        client = cls._get_thread_session()
        response = client.get(url, headers=headers, timeout=12)
        status = getattr(response, "status_code", 200)
        if status == 404:
            return {"code": -404, "message": "HTTP 404"}
        if status == 412:
            if allow_412_refresh:
                refreshed = cls._refresh_guest_cookies()
                new_cookie = cls._get_cookie_header()
                if refreshed or (new_cookie and new_cookie != headers.get("Cookie")):
                    headers["Cookie"] = new_cookie
                    return cls._request_json(url, headers, context, allow_412_refresh=False)
            raise RuntimeError(f"[CHALLENGE_REQUIRED] B站{context}接口触发风控校验（HTTP 412），请先扫码登录或更换网络后重试")
        if status == 429:
            raise RuntimeError(f"[RATE_LIMITED] B站{context}接口请求过于频繁（HTTP 429），请稍后重试")
        if status == 401:
            raise RuntimeError(f"[AUTH_REQUIRED] B站{context}接口要求有效登录会话（HTTP 401）")
        if status == 403:
            raise RuntimeError(f"[ACCESS_DENIED] B站{context}接口拒绝访问（HTTP 403）")
        if isinstance(status, int) and status >= 400:
            raise RuntimeError(f"[EXTRACTOR_CHANGED] B站{context}接口返回 HTTP {status}")
        try:
            return response.json()
        except ValueError as exc:
            raise RuntimeError(f"[EXTRACTOR_CHANGED] B站{context}接口返回非 JSON 响应（HTTP {status}）") from exc

    @classmethod
    def _wbi_public_key(cls, headers: Dict[str, str], *, force_refresh: bool = False) -> Optional[str]:
        from engine.auth_policy import token_cache
        from engine.wbi import key

        cache_key = f"bili_wbi_key|{cls._normalized_proxy()}"
        custom_session = "get" in cls.session.__dict__ or "request" in cls.session.__dict__
        if not force_refresh and not custom_session:
            cached = token_cache.get(cache_key)
            if isinstance(cached, str) and cached:
                return cached
        try:
            nav = cls._request_json("https://api.bilibili.com/x/web-interface/nav", headers, "导航", allow_412_refresh=False)
        except Exception:
            return None
        images = (nav.get("data") or {}).get("wbi_img") or {}
        img_url = images.get("img_url", "")
        sub_url = images.get("sub_url", "")
        if not img_url or not sub_url:
            return None
        try:
            derived = key(img_url, sub_url)
        except ValueError:
            return None
        token_cache.set(cache_key, derived, ttl_seconds=cls._WBI_KEY_TTL_SEC)
        return derived

    @classmethod
    def _view_info(cls, bvid: str, headers: Dict[str, str]) -> dict:
        from engine.wbi import query
        params = {"bvid": bvid} if bvid.upper().startswith("BV") else {"aid": bvid[2:]}
        param_str = f"bvid={bvid}" if "bvid" in params else f"aid={params['aid']}"
        primary = cls._request_json(f"https://api.bilibili.com/x/web-interface/view?{param_str}", headers, "信息")
        if primary.get("code") in (-352, -412):
            public = cls._wbi_public_key(headers)
            if public:
                signed = "https://api.bilibili.com/x/web-interface/wbi/view?" + query(params, public, round(time.time()))
                wbi_resp = cls._request_json(signed, headers, "信息", allow_412_refresh=False)
                if wbi_resp.get("code") in (-352, -412):
                    refreshed_key = cls._wbi_public_key(headers, force_refresh=True)
                    if refreshed_key and refreshed_key != public:
                        signed = "https://api.bilibili.com/x/web-interface/wbi/view?" + query(params, refreshed_key, round(time.time()))
                        wbi_resp = cls._request_json(signed, headers, "信息", allow_412_refresh=False)
                if wbi_resp.get("code") == 0 or wbi_resp.get("code") not in (-400, -404):
                    return wbi_resp
        return primary

    @classmethod
    def _playinfo(cls, api, headers):
        from engine.wbi import query
        def get(url):
            return cls._request_json(url, headers, "播放")
        primary = get(api)
        if primary.get('code', 0) not in (-400, -404, -352, -412): return primary
        public = cls._wbi_public_key(headers)
        if not public: return primary
        signed_url = 'https://api.bilibili.com/x/player/wbi/playurl?' + query(dict(parse_qsl(urlsplit(api).query)), public, round(time.time()))
        response = get(signed_url)
        if response.get('code', 0) in (-352, -412):
            refreshed = cls._wbi_public_key(headers, force_refresh=True)
            if refreshed and refreshed != public:
                response = get('https://api.bilibili.com/x/player/wbi/playurl?' + query(dict(parse_qsl(urlsplit(api).query)), refreshed, round(time.time())))
        return response

    @classmethod
    def _expand(cls, response, api, headers):
        validate_playback(response)
        data = response.get('data') or {}
        qualities = [int(q) for q in data.get('accept_quality', []) if str(q).isdigit()]
        current = int(re.search(r'qn=(\d+)', api)[1])
        if qualities and max(qualities) > current:
            extra = cls._playinfo(re.sub(r'qn=\d+', f'qn={max(qualities)}', api), headers)
            validate_playback(extra)
            old = data.get('dash') or {}
            new = (extra.get('data') or {}).get('dash') or {}
            unique = {(v.get('id'), v.get('codecid')): v for v in old.get('video', []) + new.get('video', [])}
            if new:
                new['video'] = list(unique.values())
                return extra
        return response

    @classmethod
    async def download(cls, task, on_progress, cancel_event):
        from engine.ytdlp_engine import YtDlpEngine
        if YtDlpEngine.has_ready(task): return await YtDlpEngine.download(task, on_progress, cancel_event)
        auid = cls.extract_auid(task.url)
        if auid:
            return await cls._download_audio(task, auid, on_progress, cancel_event)
        bvid = cls.extract_bvid(task.url)
        if not bvid: raise ValueError('无法解析B站视频ID')
        headers = {
            'User-Agent': PC_UA,
            'Referer': 'https://www.bilibili.com/',
            'Origin': 'https://www.bilibili.com',
            'Accept-Language': 'zh-CN,zh;q=0.9,en;q=0.8',
            'Cookie': cls._get_cookie_header(),
        }
        view = await asyncio.to_thread(cls._view_info, bvid, headers)
        _validate_api_response(view, '信息')
        data = view['data']
        if data.get('is_upower_exclusive', (data.get('rights') or {}).get('is_upower_exclusive')) == 1 and not (await asyncio.to_thread(cls._verify_account, headers))['verified']: raise RuntimeError('[AUTH_REQUIRED] 充电专属需要验证对应权益账号')
        original_id = bvid
        bvid, _, part = _selected_part(task.url, bvid, data)
        cid = part['cid']
        actual_id = f'{bvid}:{cid}'
        valid_ids = {actual_id, f'{original_id}:{cid}'}
        if data.get('aid'):
            valid_ids.add(f"av{data['aid']}:{cid}")
        if task.media_id and task.media_id not in valid_ids:
            raise ValueError('[MEDIA_ID_MISMATCH] 分P身份已改变')
        api = f'https://api.bilibili.com/x/player/playurl?bvid={bvid}&cid={cid}&qn=120&fnval=4048&fnver=0&fourk=1'
        response = await asyncio.to_thread(lambda: cls._expand(cls._playinfo(api, headers), api, headers))
        dash = (response.get('data') or {}).get('dash') or {}
        formats = []
        for v in dash.get('video', []):
            rate = str(v.get('frame_rate') or '0').split('/')
            fps = float(rate[0]) / float(rate[1]) if len(rate) == 2 and float(rate[1]) else float(rate[0])
            primary_url = v.get('baseUrl') or v.get('base_url') or ''
            backup_urls = [u for u in (v.get('backupUrl') or v.get('backup_url') or []) if isinstance(u, str) and u.startswith('http') and u != primary_url]
            formats.append(dict(v, format_id=f'{v.get("id")}-{v.get("codecid", 0)}', url=primary_url, _backup_urls=backup_urls, ext='mp4',
                                vcodec=v.get('codecs') or 'unknown', acodec='none', fps=fps, tbr=v.get('bandwidth', 0) / 1000))
        for a in dash.get('audio', []):
            primary_url = a.get('baseUrl') or a.get('base_url') or ''
            backup_urls = [u for u in (a.get('backupUrl') or a.get('backup_url') or []) if isinstance(u, str) and u.startswith('http') and u != primary_url]
            formats.append(dict(format_id=f'audio-{a.get("id")}', url=primary_url, _backup_urls=backup_urls, ext='m4a',
                                vcodec='none', acodec=a.get('codecs') or 'mp4a.40.2', abr=a.get('bandwidth', 0) / 1000))
        if not formats: raise RuntimeError('[MEDIA_UNCONFIRMED] 未取得目标视频DASH流')
        info = dict(id=actual_id, title=task.title, webpage_url=task.url, extractor='BilibiliNative',
                    duration=part.get('duration') or data.get('duration'), thumbnail=task.thumbnail_url or data.get('pic'), formats=formats,
                    http_headers={'User-Agent': PC_UA, 'Referer': f'https://www.bilibili.com/video/{bvid}', 'Origin': 'https://www.bilibili.com'})
        cache_key = YtDlpEngine._key(task.url, '哔哩哔哩')
        with YtDlpEngine._lock: YtDlpEngine._cache[cache_key] = (time.monotonic(), info)
        try:
            return await YtDlpEngine.download(task, on_progress, cancel_event)
        except Exception as exc:
            if cancel_event.is_set():
                raise
            from engine.media_errors import code
            if code(exc) not in ('NETWORK_ERROR', 'ACCESS_DENIED', 'CONTENT_UNAVAILABLE', 'EXTRACTOR_CHANGED'):
                raise
            # 海外/跨运营商访问部分 B 站默认 CDN 节点失败时，切换备选 CDN 域名重试一次
            swapped = False
            for fmt in info['formats']:
                backups = fmt.get('_backup_urls') or []
                if backups:
                    fmt['url'] = backups.pop(0)
                    swapped = True
            if not swapped:
                raise
            on_progress(0, '', '切换 B 站备用 CDN 节点重试', TaskStatus.DOWNLOADING)
            with YtDlpEngine._lock: YtDlpEngine._cache[cache_key] = (time.monotonic(), info)
            return await YtDlpEngine.download(task, on_progress, cancel_event)


def _validate_api_response(response, context):
    if response.get('code', 0) != 0:
        reason = {-101: 'AUTH_REQUIRED', -352: 'CHALLENGE_REQUIRED', -412: 'CHALLENGE_REQUIRED', -403: 'ACCESS_DENIED', -10403: 'ACCESS_DENIED', -404: 'CONTENT_UNAVAILABLE'}.get(response.get('code'), 'EXTRACTOR_CHANGED')
        from engine.media_errors import sanitize
        detail = sanitize(response.get('message') or '未知错误')
        raise RuntimeError(f'[{reason}] B站{context}接口拒绝访问（code={response.get("code")}，{detail}），请检查目标账号、权益和接口状态')


def validate_playback(response):
    _validate_api_response(response, '播放')
    data = response.get('data') or {}
    if data.get('is_preview') or any('试看' in str(x) for x in data.get('accept_description', [])):
        raise RuntimeError('[PREVIEW_ONLY] 当前仅取得试看，请确认目标视频的充电权益')


def access_state(exclusive, account_verified, has_stream, preview, expected_ms, returned_ms):
    if preview or (expected_ms and returned_ms and returned_ms + 2000 < expected_ms): return 'PREVIEW'
    if exclusive is True and not account_verified: return 'DENIED'
    if not has_stream or not expected_ms or not returned_ms: return 'UNKNOWN'
    return 'FULL' if abs(expected_ms-returned_ms) <= 2000 and (exclusive is False or account_verified) else 'UNKNOWN'
