"""
OmniDownloader FastAPI 服务主程序 (Windows 移植版)
提供 REST API、SSE 任务实时状态推流及静态 Web UI 托管
"""

import os
import sys

# 针对 Windows GUI / 无控制台纯后台模式，保护标准流，杜绝 [Errno 22] Invalid argument
if sys.stdout is None or not hasattr(sys.stdout, "write"):
    sys.stdout = open(os.devnull, "w", encoding="utf-8")
if sys.stderr is None or not hasattr(sys.stderr, "write"):
    sys.stderr = open(os.devnull, "w", encoding="utf-8")
if sys.stdin is None:
    sys.stdin = open(os.devnull, "r", encoding="utf-8")

import json
import html
import re
import urllib.parse
import asyncio
from contextlib import asynccontextmanager
from pathlib import Path
from typing import List, Literal, Optional, Dict, Any

from fastapi import FastAPI, HTTPException, Request, BackgroundTasks
from fastapi.responses import HTMLResponse, StreamingResponse, JSONResponse, FileResponse, Response
from fastapi.staticfiles import StaticFiles
from fastapi.middleware.cors import CORSMiddleware
from pydantic import BaseModel, Field
import uvicorn

# 确保将当前 windows 目录加入模块搜索路径
CURRENT_DIR = Path(__file__).parent.resolve()
if str(CURRENT_DIR) not in sys.path:
    sys.path.insert(0, str(CURRENT_DIR))

from engine.engine_override import activate_engine_override, verify_override_or_rollback

activate_engine_override()
verify_override_or_rollback()

# 启动即初始化共享统一核心服务与 yt-dlp 插件目录映射
try:
    from core.core_service import get_core_service as _init_core_service
    _init_core_service()
except Exception:
    pass

from core.models import VideoMetadata, DownloadTask, DownloadType, AudioFormat, TaskStatus, QualitySelection
from core.profile_models import ProfileParseRequest, ProfileDownloadRequest
from core.config import config
from core.task_manager import task_manager
from engine.url_sniffer import UrlSniffer
from engine.bilibili_extractor import BilibiliDirectExtractor
from engine.domestic_extractor import DomesticDirectExtractor
from engine.tiktok_extractor import TikTokDirectExtractor
from engine.ytdlp_engine import YtDlpEngine
from engine.subprocess_util import install_yt_dlp_no_window_guard, no_window_subprocess_kwargs
from engine.thumbnail import resolve_thumb_platform_and_headers as _resolve_thumb_platform_and_headers

install_yt_dlp_no_window_guard()

@asynccontextmanager
async def lifespan(application):
    try:
        from engine.gpu_accel import start_background_gpu_warmup
        start_background_gpu_warmup()
    except Exception:
        pass
    try: yield
    finally:
        await drain_persistence()
        from core.browser_login import browser_login
        await asyncio.to_thread(browser_login.shutdown)


app = FastAPI(title="OmniDownloader API", description="全能多媒体下载器 Windows 后端接口", version="1.0.1", lifespan=lifespan)

# 允许跨域以便调试
app.add_middleware(
    CORSMiddleware,
    allow_origins=[x for x in os.environ.get("OMNI_ALLOWED_ORIGINS", "").split(",") if x],
    allow_credentials=False,
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.exception_handler(HTTPException)
async def safe_http_error(request: Request, exc: HTTPException):
    from engine.media_errors import sanitize, code
    return JSONResponse(status_code=exc.status_code, content={'detail': sanitize(exc.detail), 'errorCode': code(exc.detail)})


# === 请求数据模型 ===
class AnalyzeRequest(BaseModel):
    url: str
    account_id: str = Field("", alias="accountId")
    model_config = {"populate_by_name": True}


class CreateTaskItem(BaseModel):
    url: str
    title: str
    download_type: DownloadType = Field(..., alias="downloadType")
    selected_resolution: str = Field("", alias="selectedResolution")
    image_platform: str = Field("", alias="imagePlatform")
    selected_image_ids: List[str] = Field(default_factory=list, alias="selectedImageIds")
    quality_selection: Optional[QualitySelection] = Field(None, alias="qualitySelection")
    selected_video_format_id: str = Field("", alias="selectedVideoFormatId")
    source_ref: str = Field("", alias="sourceRef")
    provider_id: str = Field("", alias="providerId")
    media_id: str = Field("", alias="mediaId")
    audio_format: AudioFormat = Field(AudioFormat.MP3, alias="audioFormat")
    thumbnail_url: str = Field("", alias="thumbnailUrl")
    author: str = ""
    collection_id: Optional[str] = Field(None, alias="collectionId")
    collection_title: Optional[str] = Field(None, alias="collectionTitle")
    episode_index: int = Field(0, alias="episodeIndex")
    episode_total: int = Field(0, alias="episodeTotal")
    client_source: str = Field("", alias="clientSource")
    output_dir_override: str = Field("", alias="outputDirOverride")
    filename_override: str = Field("", alias="filenameOverride")
    duplicate_policy: str = Field("rename", alias="duplicatePolicy")
    rule_snapshot: Optional[Dict[str, Any]] = Field(None, alias="ruleSnapshot")

    class Config:
        populate_by_name = True


class BatchCreateTaskRequest(BaseModel):
    tasks: List[CreateTaskItem]


class QuickDownloadRequest(BaseModel):
    """小窗模式一键自定义下载请求"""
    url: str
    download_type: DownloadType = Field(DownloadType.VIDEO_WITH_AUDIO, alias="downloadType")
    max_height: int = Field(0, ge=0, le=8640, alias="maxHeight")
    target_fps: int = Field(0, ge=0, le=240, alias="targetFps")
    codec_preference: str = Field("auto", alias="codecPreference")
    container: str = "mp4"
    dynamic_range_preference: str = Field("auto", alias="dynamicRangePreference")
    allow_lower_quality: bool = Field(True, alias="allowLowerQuality")
    audio_format: AudioFormat = Field(AudioFormat.MP3, alias="audioFormat")
    use_rules_if_matched: bool = Field(False, alias="useRulesIfMatched")
    client_source: str = Field("winui_mini", alias="clientSource")

    class Config:
        populate_by_name = True


_ENGINE_OUTDATED_PATTERNS = ("nsig", "sabr", "signature", "403", "extractor_changed", "sign in to confirm")
_last_engine_update_hint: dict = {"reason": "", "at": ""}


def _record_engine_update_hint(exc: BaseException) -> str:
    """命中典型引擎过期特征时记录可透传的提示，供诊断接口与客户端按需触发更新检查。"""
    from engine.media_errors import code as media_code
    text = str(exc).lower()
    reason = ""
    if any(pattern in text for pattern in _ENGINE_OUTDATED_PATTERNS) or media_code(exc) in ("EXTRACTOR_CHANGED", "MEDIA_UNCONFIRMED"):
        reason = "engine-may-be-outdated"
    if reason:
        _last_engine_update_hint["reason"] = reason
        _last_engine_update_hint["at"] = __import__("datetime").datetime.now(
            __import__("datetime").timezone.utc
        ).strftime("%Y-%m-%dT%H:%M:%SZ")
    return reason


class UpdateSettingsRequest(BaseModel):
    download_dir: Optional[str] = Field(None, alias="downloadDir")
    follow_default_dir: Optional[bool] = Field(None, alias="followDefaultDir")
    video_download_dir: Optional[str] = Field(None, alias="videoDownloadDir")
    image_download_dir: Optional[str] = Field(None, alias="imageDownloadDir")
    audio_download_dir: Optional[str] = Field(None, alias="audioDownloadDir")
    show_recent_tasks_on_home: Optional[bool] = Field(None, alias="showRecentTasksOnHome")
    enable_web_service: Optional[bool] = Field(None, alias="enableWebService")
    proxy_url: Optional[str] = Field(None, alias="proxyUrl")
    bilibili_cookie: Optional[str] = Field(None, alias="bilibiliCookie")
    max_concurrent_tasks: Optional[int] = Field(None, ge=1, le=10, alias="maxConcurrentTasks")
    gpu_acceleration_enabled: Optional[bool] = Field(None, alias="gpuAccelerationEnabled")
    gpu_preferred_vendor: Optional[str] = Field(None, alias="gpuPreferredVendor")
    theme: Optional[Literal["auto", "light", "dark"]] = None
    accent_color: Optional[str] = Field(None, alias="accentColor")
    auto_start: Optional[bool] = Field(None, alias="autoStart")
    engine_update_channel: Optional[str] = Field(None, alias="engineUpdateChannel")
    primary_parser: Optional[str] = Field(None, alias="primaryParser")
    notifications_enabled: Optional[bool] = Field(None, alias="notificationsEnabled")

class AddRelaySiteRequest(BaseModel):
    name: str
    url: str


# === API 路由 ===

@app.get("/api/relay-sites")
async def get_relay_sites():
    """获取所有备用中转网站列表及兼容性提示状态"""
    return {
        "relaySites": config.relay_sites,
        "hasShownRelayCompatTip": config.has_shown_relay_compat_tip
    }


@app.post("/api/relay-sites")
async def add_relay_site(req: AddRelaySiteRequest, request: Request):
    """添加备用中转网站"""
    require_local_session_action(request)
    name = req.name.strip()
    url = req.url.strip()
    if not name or not url:
        raise HTTPException(status_code=400, detail="网站名称与网址不能为空")
    site = config.add_relay_site(name, url)
    return {"status": "success", "site": site, "relaySites": config.relay_sites}


@app.delete("/api/relay-sites/{site_id}")
async def delete_relay_site(site_id: str, request: Request):
    """删除指定的备用中转网站"""
    require_local_session_action(request)
    config.remove_relay_site(site_id)
    return {"status": "success", "relaySites": config.relay_sites}


@app.post("/api/relay-sites/confirm-tip")
async def confirm_relay_compat_tip(request: Request):
    """标记已阅读第三方兼容性与免责声明提示"""
    require_local_session_action(request)
    config.confirm_relay_compat_tip()
    return {"status": "success", "hasShownRelayCompatTip": True}


def _fetch_web_title_sync(raw_url: str, proxy_url: str = "") -> str:
    """流式拉取网页头部前 64KB 解析 title 标签（对齐 Android 端 WebTitleFetcher）"""
    trimmed = raw_url.strip()
    if not trimmed:
        return ""
    if not trimmed.startswith("http://") and not trimmed.startswith("https://"):
        trimmed = f"https://{trimmed}"

    headers = {
        "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
        "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8"
    }
    proxies = {"http": proxy_url, "https": proxy_url} if proxy_url else None

    def _fallback_host():
        try:
            parsed = urllib.parse.urlparse(trimmed)
            host = (parsed.hostname or "").lower()
            if host.startswith("www."):
                host = host[4:]
            if host:
                parts = host.split(".")
                return parts[0].capitalize() if parts else "备用网站"
        except Exception:
            pass
        return "备用网站"

    try:
        import requests
        from urllib.parse import urljoin
        from engine.auth_policy import validate_public_http_url

        current = validate_public_http_url(trimmed)
        with requests.Session() as sess:
            sess.trust_env = False
            resp = None
            for _ in range(4):
                cand = sess.get(current, headers=headers, proxies=proxies, timeout=6, stream=True, allow_redirects=False)
                if cand.status_code in (301, 302, 303, 307, 308):
                    location = cand.headers.get("Location", "")
                    cand.close()
                    if not location:
                        return _fallback_host()
                    current = validate_public_http_url(urljoin(current, location))
                    continue
                resp = cand
                break
            if resp is None:
                return _fallback_host()
            with resp:
                if not resp.ok:
                    return _fallback_host()

                raw_bytes = bytearray()
                max_bytes = 64 * 1024
                for chunk in resp.iter_content(chunk_size=4096):
                    raw_bytes.extend(chunk)
                    if len(raw_bytes) >= max_bytes:
                        break
                    preview = raw_bytes.decode("utf-8", errors="ignore").lower()
                    if "</title>" in preview or "</head>" in preview:
                        break

                encoding = resp.encoding or "utf-8"
                if not resp.encoding or resp.encoding.lower() == "iso-8859-1":
                    meta_match = re.search(r'charset=["\']?([a-zA-Z0-9_\-]+)', raw_bytes[:4096].decode("latin-1", errors="ignore"), re.I)
                    if meta_match:
                        encoding = meta_match.group(1).strip()

                try:
                    html_text = raw_bytes.decode(encoding, errors="replace")
                except Exception:
                    html_text = raw_bytes.decode("utf-8", errors="replace")

                title_match = re.search(r'<title[^>]*>(.*?)</title>', html_text, re.IGNORECASE | re.DOTALL)
                if title_match:
                    extracted = title_match.group(1).strip()
                    clean_title = html.unescape(extracted)
                    clean_title = re.sub(r'[\r\n\t]+', ' ', clean_title).strip()
                    lower_t = clean_title.lower()
                    if not clean_title or any(bad in lower_t for bad in ["404 not found", "attention required", "just a moment", "security check", "robot check"]):
                        return _fallback_host()
                    return clean_title[:50]
                return _fallback_host()
    except Exception:
        return _fallback_host()


@app.get("/api/relay-sites/fetch-title")
async def fetch_relay_site_title(url: str):
    """异步抓取并解析目标网页的 Title，用于添加中转网站时自动回填名称"""
    if not url or not url.strip():
        raise HTTPException(status_code=400, detail="URL 不能为空")
    title = await asyncio.to_thread(_fetch_web_title_sync, url.strip(), config.proxy_url)
    return {"status": "success", "title": title}



_image_previews = {}


@app.get('/api/images/preview/{token}/{index}')
async def image_preview(token: str, index: int):
    import time
    from engine.media_resolver import session, check_response, image_extension
    from core.custom_cookies import cookie_file_for
    saved = _image_previews.get(token)
    if not saved or time.monotonic() - saved[0] > 900: raise HTTPException(410, '预览已过期，请重新解析')
    post = saved[1]
    if index < 0 or index >= len(post['resources']): raise HTTPException(404, '图片不存在')
    def fetch():
        from engine.auth_policy import validate_public_http_url
        item = post['resources'][index]
        current_url = str(item['url'])
        origin_host = (urllib.parse.urlparse(current_url).hostname or '').lower()
        req_headers = dict(item.get('headers') or {})
        with cookie_file_for(post['platform'], post.get('url', '')) as cookie:
            with session(cookie, config.proxy_url) as client:
                data = bytearray()
                for _ in range(5):
                    validate_public_http_url(current_url)
                    cur_host = (urllib.parse.urlparse(current_url).hostname or '').lower()
                    # 跨源重定向时剥离会话 Cookie 与自定义认证头，防止向第三方/异域外泄凭据
                    if cur_host != origin_host and not cur_host.endswith('.' + origin_host):
                        client.cookies.clear()
                        req_headers.pop('Cookie', None)
                        req_headers.pop('cookie', None)
                        req_headers.pop('Authorization', None)
                    with client.get(current_url, headers=req_headers, stream=True, allow_redirects=False, timeout=(12, 25)) as response:
                        if response.status_code in (301, 302, 303, 307, 308) and response.headers.get('Location'):
                            current_url = urllib.parse.urljoin(current_url, response.headers['Location'])
                            continue
                        check_response(response)
                        for chunk in response.iter_content(65536):
                            data.extend(chunk)
                            if len(data) > 12 * 1024 * 1024: raise ValueError('预览超过12MB，请直接保存原图')
                        break
                else:
                    raise ValueError('预览重定向次数过多')
        extension = image_extension(bytes(data[:64]))
        return Response(bytes(data), media_type={'jpg':'image/jpeg','png':'image/png','gif':'image/gif','webp':'image/webp','avif':'image/avif'}[extension], headers={'Cache-Control':'private, max-age=300','X-Content-Type-Options':'nosniff'})
    try: return await asyncio.to_thread(fetch)
    except Exception: raise HTTPException(400, '预览暂不可用，可尝试保存原图')


def _is_safe_public_thumb_url(target_url: str) -> bool:
    """校验封面代理目标是否为合法公网 HTTP(S) 地址，防止误访问内网或回环服务。"""
    import ipaddress
    try:
        parsed = urllib.parse.urlparse(target_url)
    except Exception:
        return False
    if parsed.scheme.lower() not in ('http', 'https') or not parsed.hostname:
        return False
    host = parsed.hostname.strip().lower()
    if host in ('localhost', '127.0.0.1', '::1', '0.0.0.0') or host.endswith('.local'):
        return False
    try:
        ip = ipaddress.ip_address(host)
        if ip.is_private or ip.is_loopback or ip.is_link_local or ip.is_reserved or ip.is_multicast:
            return False
    except ValueError:
        pass
    return True


def _normalize_thumb_bytes_for_winui(raw_bytes: bytes) -> tuple[bytes, str] | None:
    """识别图片头并在必要时将 WebP/AVIF 转为 WinUI 原生可直接解码的 JPEG/PNG。"""
    if not raw_bytes or len(raw_bytes) < 12:
        return None
    if raw_bytes.startswith(b'\xff\xd8\xff'):
        return raw_bytes, 'image/jpeg'
    if raw_bytes.startswith(b'\x89PNG\r\n\x1a\n'):
        return raw_bytes, 'image/png'
    if raw_bytes[:6] in (b'GIF87a', b'GIF89a'):
        return raw_bytes, 'image/gif'
    if raw_bytes.startswith(b'BM'):
        return raw_bytes, 'image/bmp'

    # WebP / AVIF / HEIC 等现代格式统一转码，避免系统缺少 WIC 扩展导致 WinUI 封面空白
    import io
    try:
        from PIL import Image
        with Image.open(io.BytesIO(raw_bytes)) as img:
            out = io.BytesIO()
            if img.mode in ('RGBA', 'LA', 'P'):
                img.convert('RGBA').save(out, format='PNG')
                return out.getvalue(), 'image/png'
            img.convert('RGB').save(out, format='JPEG', quality=90)
            return out.getvalue(), 'image/jpeg'
    except Exception:
        pass
    return None


def _extract_local_task_thumb_bytes(task_id: str) -> tuple[bytes, str] | None:
    """远程封面失效或空缺时，回退从已完成的本地成品读取图片或抽取首帧缩略图。"""
    if not task_id:
        return None
    task = task_manager.get_task(task_id)
    if not task or not getattr(task, 'local_file_path', ''):
        return None
    local_path = Path(task.local_file_path)
    if not local_path.is_file():
        return None
    suffix = local_path.suffix.lower()
    if suffix in ('.jpg', '.jpeg', '.png', '.webp', '.gif', '.bmp'):
        try:
            data = local_path.read_bytes()
            if len(data) <= 10 * 1024 * 1024:
                return _normalize_thumb_bytes_for_winui(data)
        except Exception:
            return None
    if suffix in ('.mp4', '.mkv', '.webm', '.mov', '.m4v', '.flv', '.ts'):
        import subprocess
        from engine.ffmpeg_helper import get_ffmpeg_path
        resolved_ffmpeg = get_ffmpeg_path()
        if not resolved_ffmpeg:
            return None
        ffmpeg_bin = Path(resolved_ffmpeg)
        try:
            from engine.gpu_accel import resolve_hwaccel_decode_args
            hw_args = resolve_hwaccel_decode_args(str(ffmpeg_bin))
            subprocess_kw = no_window_subprocess_kwargs()
            cmd = [str(ffmpeg_bin), '-v', 'error', *hw_args, '-threads', '2', '-ss', '0.5', '-i', str(local_path),
                   '-vframes', '1', '-vf', 'scale=360:-1', '-f', 'image2pipe', '-vcodec', 'mjpeg', '-']
            res = subprocess.run(cmd, capture_output=True, timeout=4, check=False, **subprocess_kw)
            if res.returncode != 0 and hw_args:
                # 硬件解码异常时自动回退至软件解码提取缩略图
                res = subprocess.run(
                    [str(ffmpeg_bin), '-v', 'error', '-threads', '2', '-ss', '0.5', '-i', str(local_path),
                     '-vframes', '1', '-vf', 'scale=360:-1', '-f', 'image2pipe', '-vcodec', 'mjpeg', '-'],
                    capture_output=True, timeout=4, check=False, **subprocess_kw
                )
            if res.returncode == 0 and res.stdout:
                return _normalize_thumb_bytes_for_winui(res.stdout)
        except Exception:
            return None
    return None


@app.get('/api/media/thumb')
async def media_thumb_proxy(request: Request, url: str = '', platform: str = '', task_id: str = ''):
    """安全代理并归一化视频/图集封面缩略图：复用后端代理、Cookie 与防盗链请求头，并将非通用格式转为 JPEG/PNG。"""
    require_local_session_action(request)
    clean_url = (url or '').strip()
    if clean_url.startswith('//'):
        clean_url = 'https:' + clean_url
    if clean_url and not _is_safe_public_thumb_url(clean_url):
        raise HTTPException(400, '封面地址无效')
    if not clean_url and not task_id:
        raise HTTPException(400, '缺少封面参数')

    def fetch_and_normalize():
        from contextlib import nullcontext
        from engine.media_resolver import session
        from core.custom_cookies import cookie_file_for

        if clean_url:
            plat_name, req_headers = _resolve_thumb_platform_and_headers(clean_url, platform)
            ctx = cookie_file_for(plat_name, clean_url) if plat_name else nullcontext(None)
            candidates = [clean_url]
            if clean_url.startswith('http://'):
                candidates.append('https://' + clean_url[len('http://'):])
            with ctx as cookie:
                with session(cookie, config.proxy_url) as client:
                    import time
                    import requests as _requests
                    from urllib.parse import urljoin, urlsplit
                    from engine.auth_policy import validate_public_http_url
                    for candidate in candidates:
                        for ssl_attempt in range(2):
                            try:
                                current = validate_public_http_url(candidate)
                                origin_host = (urlsplit(current).hostname or '').lower()
                                resp = None
                                req_client = None
                                close_extra = False
                                try:
                                    for _ in range(4):
                                        target_host = (urlsplit(current).hostname or '').lower()
                                        # 跨源重定向不再携带原始站点 Cookie
                                        next_client = client if target_host == origin_host else session(None, config.proxy_url)
                                        if close_extra and req_client is not None and req_client is not next_client:
                                            req_client.close()
                                        req_client = next_client
                                        close_extra = req_client is not client
                                        cand = req_client.get(current, headers=req_headers, stream=True, timeout=(8, 15), allow_redirects=False)
                                        if cand.status_code in (301, 302, 303, 307, 308):
                                            loc = cand.headers.get('Location', '')
                                            cand.close()
                                            if not loc:
                                                break
                                            current = validate_public_http_url(urljoin(current, loc))
                                            continue
                                        resp = cand
                                        break
                                    if resp is None:
                                        break
                                    with resp:
                                        if not resp.ok:
                                            break
                                        data = bytearray()
                                        for chunk in resp.iter_content(65536):
                                            data.extend(chunk)
                                            if len(data) > 10 * 1024 * 1024:
                                                raise ValueError('cover exceeds 10MB')
                                        normalized = _normalize_thumb_bytes_for_winui(bytes(data))
                                        if normalized is not None:
                                            return normalized
                                finally:
                                    if close_extra and req_client is not None:
                                        req_client.close()
                                break
                            except _requests.exceptions.SSLError:
                                # 代理链路偶发 TLS EOF 时允许短暂重试一次，避免单张封面退回空白。
                                if ssl_attempt == 0:
                                    time.sleep(0.25)
                                    continue
                                break
                            except Exception:
                                break

        local_thumb = _extract_local_task_thumb_bytes(task_id)
        if local_thumb is not None:
            return local_thumb
        return None

    result = await asyncio.to_thread(fetch_and_normalize)
    if result is None:
        raise HTTPException(404, '封面暂不可用')
    payload, media_type = result
    return Response(
        payload,
        media_type=media_type,
        headers={'Cache-Control': 'private, max-age=300', 'X-Content-Type-Options': 'nosniff'},
    )


def publish_image_preview(post):
    import secrets, time, copy
    token = secrets.token_urlsafe(24)
    for key, value in list(_image_previews.items()):
        if time.monotonic() - value[0] > 900: _image_previews.pop(key, None)
    if len(_image_previews) >= 32: _image_previews.pop(next(iter(_image_previews)))
    _image_previews[token] = (time.monotonic(), copy.deepcopy(post))
    for index, item in enumerate(post['resources']): item['previewUrl'] = f'/api/images/preview/{token}/{index}'
    return post


def _preserve_source_url(candidate: Any, fallback: str) -> str:
    """确保每条下载记录都优先保留有效的作品源链接。"""
    text = str(candidate or "").strip()
    if text:
        return text
    return str(fallback or "").strip()


@app.post('/api/images/analyze')
async def analyze_image_post(req: AnalyzeRequest):
    from engine.images import ImageEngine
    from engine.platforms import platform
    from engine.media_errors import sanitize
    url = UrlSniffer.extract_url(req.url) or req.url.strip()
    try:
        if url:
            url = await UrlSniffer.sanitize_and_resolve_url(url, config.proxy_url)
        post = await ImageEngine.extract(url, platform(url))
        if isinstance(post, dict) and not str(post.get("url") or "").strip():
            post["url"] = url
        return publish_image_preview(post)
    except Exception as error: raise HTTPException(400, sanitize(error))


@app.post("/api/analyze", response_model=VideoMetadata)
async def analyze_url(req: AnalyzeRequest):
    """解析任意平台媒体链接，返回视频标题、封面、清晰度列表与分P分集"""
    raw_url = req.url.strip()
    if not raw_url:
        raise HTTPException(status_code=400, detail="链接不能为空")

    extracted_url = UrlSniffer.extract_url(raw_url) or raw_url
    from engine.media_errors import sanitize
    from urllib.parse import urlsplit
    try:
        clean_url = await UrlSniffer.sanitize_and_resolve_url(extracted_url, config.proxy_url)
    except Exception as error:
        raise HTTPException(400, sanitize(error)) from error
    site = UrlSniffer.identify_site(clean_url)

    # 0. 前置防呆：防止误将中转解析站本身网址当成视频源解析
    lower_clean = clean_url.lower()
    host = (urlsplit(clean_url).hostname or '').lower()
    is_relay_site_home = any(
        site_item.get("url", "").lower().rstrip("/") == lower_clean.rstrip("/")
        for site_item in config.relay_sites
    ) or any(
        host == k or host.endswith("." + k) for k in ("greenvideo.cc", "x2twitter.com", "snapany.com")
    )
    if is_relay_site_home and not UrlSniffer.is_direct_media_url(clean_url):
        raise HTTPException(
            status_code=400,
            detail="检测到您输入的是中转解析网站主页，请粘贴欲解析的具体视频链接，或在中转站板块中使用该站点。"
        )

    # 0.1 若为中转直链或直接音视频媒体流，解包后直接生成元数据
    unpacked_url, unpacked_title = UrlSniffer.unpack_direct_media_url(clean_url, "中转视频")
    if UrlSniffer.is_direct_media_url(unpacked_url):
        from core.models import FormatOption
        extension = urlsplit(unpacked_url).path.lower().rsplit('.', 1)[-1]
        return VideoMetadata(
            url=unpacked_url,
            title=unpacked_title,
            author="中转直链",
            thumbnail_url="",
            site_name="网络直链",
            is_gif=False,
            available_video_formats=[
                FormatOption(
                    format_id="direct",
                    resolution_label="中转直链",
                    ext=extension if extension in {"mp3", "m4a", "webm", "flv"} else "mp4",
                    note="中转提取高清原片"
                )
            ]
        )

    print(f"[OmniServer] 开始解析链接: site={site}, url={__import__("engine.media_errors", fromlist=["sanitize"]).sanitize(clean_url)}")

    # 按 config.primary_parser 执行可配置主/备解析路由（smart / native / ytdlp）：
    # 不可回退错误（登录/验证/风控/限流/内容不存在/网络）直接透传，仅结构变化类错误才降级备用解析器。
    from engine import parser_router
    from engine.media_errors import code as media_code, sanitize as sanitize_media
    try:
        meta, resolver_name = await parser_router.route(
            clean_url, site, getattr(config, "primary_parser", "smart")
        )
    except Exception as exc:
        hint = _record_engine_update_hint(exc)
        message = sanitize_media(exc)
        if media_code(exc) in parser_router.NON_FALLBACK_ERROR_CODES or isinstance(exc, parser_router.ParserRouteError):
            raise HTTPException(status_code=400, detail=message)
        raise HTTPException(status_code=400, detail=f"解析媒体资源失败: {message}")
    print(f"[OmniServer] 解析成功: site={site} resolver={resolver_name} parser={getattr(config, 'primary_parser', 'smart')}")
    if not str(getattr(meta, "url", "") or "").strip():
        meta.url = clean_url
    return meta


class ProbeFormatSizeRequest(BaseModel):
    url: str
    format_id: str = Field("", alias="formatId")
    download_type: str = Field("VIDEO_WITH_AUDIO", alias="downloadType")
    audio_format: str = Field("mp3", alias="audioFormat")
    duration_ms: int = Field(0, alias="durationMs")
    model_config = {"populate_by_name": True}


_FORMAT_PROBE_SEMAPHORE = asyncio.Semaphore(4)


@app.post("/api/media/probe-size")
async def probe_selected_format_size(req: ProbeFormatSizeRequest):
    """按需为当前选中的单一格式做轻量级字节大小探测：屏蔽分段播放清单，支持 B 站分 P、直连缓存精确命中与并发补查。"""
    from engine.size_helper import is_segmented_stream, probe_remote_content_length
    from engine.bilibili_extractor import BilibiliDirectExtractor
    from engine.platforms import PlatformEngine, normalize as normalize_platform_url
    from engine.ytdlp_engine import YtDlpEngine
    from engine.url_sniffer import UrlSniffer

    clean_url = (UrlSniffer.extract_url(req.url) or req.url or "").strip()
    fmt_id = (req.format_id or "").strip()
    if not clean_url:
        return {"formatId": fmt_id, "sizeBytes": None, "sizeSource": "unknown", "audioSizeBytes": None, "audioSizeSource": "unknown"}

    stream_url = ""
    stream_protocol = ""
    stream_ext = ""
    stream_headers: dict = {}
    audio_url = ""
    audio_protocol = ""
    audio_ext = ""
    known_video_exact: Optional[int] = None
    known_video_approx: Optional[int] = None
    known_audio_exact: Optional[int] = None
    known_audio_approx: Optional[int] = None
    needs_audio = (req.download_type or "").upper() == "VIDEO_WITH_AUDIO"

    # 1. 优先复用平台提取器内存缓存（同时兼容原始与标准化 URL 键）
    cached_plat = PlatformEngine._sources.get(clean_url)
    if not cached_plat:
        try:
            cached_plat = PlatformEngine._sources.get(normalize_platform_url(clean_url))
        except Exception:
            cached_plat = None
    if cached_plat:
        plat_formats = cached_plat.get("formats") or []
        plat_urls = cached_plat.get("urls") or []
        plat_site = str(cached_plat.get("site") or "")
        plat_referer = str(cached_plat.get("referer") or clean_url)
        if plat_site == "抖音":
            stream_headers = {"Referer": "https://www.douyin.com/"}
        elif plat_site == "小红书":
            stream_headers = {"Referer": "https://www.xiaohongshu.com/"}
        elif plat_site == "快手":
            stream_headers = {"Referer": "https://www.kuaishou.com/"}
        elif plat_referer.startswith(("http://", "https://")):
            stream_headers = {"Referer": plat_referer}
        for idx, opt in enumerate(plat_formats):
            if str(opt.format_id) == fmt_id and idx < len(plat_urls):
                stream_url = plat_urls[idx]
                stream_ext = str(getattr(opt, "ext", "") or "")
                opt_size = getattr(opt, "size_bytes", None)
                opt_src = str(getattr(opt, "size_source", "") or "")
                if opt_size and int(opt_size) > 0:
                    if opt_src == "exact":
                        known_video_exact = int(opt_size)
                    else:
                        known_video_approx = int(opt_size)
                break
        if not stream_url and plat_urls and not fmt_id:
            stream_url = plat_urls[0]

    # 2. B站 DASH 缓存源（切换分 P 时按需仅查该单一分 P）
    if not stream_url and UrlSniffer.identify_site(clean_url) == "哔哩哔哩":
        with BilibiliDirectExtractor._cookie_lock:
            bili_src = BilibiliDirectExtractor._probe_sources.get(clean_url)
        if not bili_src:
            async with _FORMAT_PROBE_SEMAPHORE:
                bili_src = await asyncio.to_thread(BilibiliDirectExtractor.probe_part_streams, clean_url)
        if bili_src:
            stream_headers = dict(bili_src.get("headers") or {})
            video_map = bili_src.get("video") or {}
            audio_map = bili_src.get("audio") or {}
            if (req.download_type or "").upper() == "AUDIO_ONLY":
                stream_url = audio_map.get(fmt_id, "") or next(iter(audio_map.values()), "")
            else:
                stream_url = video_map.get(fmt_id, "")
                if audio_map:
                    audio_url = next(iter(audio_map.values()), "")

    # 3. yt-dlp 内存缓存源（不跳过已有 filesize_approx 的项，并补充独立音频轨道探测）
    if not stream_url:
        site = UrlSniffer.identify_site(clean_url)
        cache_key = YtDlpEngine._key(clean_url, site)
        with YtDlpEngine._lock:
            cached_ydl = YtDlpEngine._cache.get(cache_key)
        if cached_ydl and isinstance(cached_ydl[1], dict):
            info = cached_ydl[1]
            stream_headers = dict(info.get("http_headers") or {})
            formats_list = info.get("formats") or []
            target_fmt = next((f for f in formats_list if str(f.get("format_id", "")) == fmt_id), None)
            if target_fmt is not None:
                stream_url = str(target_fmt.get("url") or "")
                stream_protocol = str(target_fmt.get("protocol") or "")
                stream_ext = str(target_fmt.get("ext") or "")
                if target_fmt.get("filesize"):
                    try:
                        val = int(float(target_fmt["filesize"]))
                        if val > 0:
                            known_video_exact = val
                    except (TypeError, ValueError):
                        pass
                elif target_fmt.get("filesize_approx"):
                    try:
                        val = int(float(target_fmt["filesize_approx"]))
                        if val > 0:
                            known_video_approx = val
                    except (TypeError, ValueError):
                        pass
                is_video_only = target_fmt.get("acodec") in (None, "", "none")
                if needs_audio and is_video_only:
                    audio_cands = [f for f in formats_list if f.get("vcodec") == "none" and f.get("url")]
                    if audio_cands:
                        best_audio = max(audio_cands, key=lambda af: float(af.get("abr") or af.get("tbr") or 0))
                        if best_audio.get("filesize"):
                            try:
                                aval = int(float(best_audio["filesize"]))
                                if aval > 0:
                                    known_audio_exact = aval
                            except (TypeError, ValueError):
                                pass
                        else:
                            if best_audio.get("filesize_approx"):
                                try:
                                    aval = int(float(best_audio["filesize_approx"]))
                                    if aval > 0:
                                        known_audio_approx = aval
                                except (TypeError, ValueError):
                                    pass
                            audio_url = str(best_audio.get("url") or "")
                            audio_protocol = str(best_audio.get("protocol") or "")
                            audio_ext = str(best_audio.get("ext") or "")

    # 4. 直链型 formatId（抖音/快手/小红书/TikTok 等直链提取结果）
    if not stream_url and (fmt_id.startswith("http://") or fmt_id.startswith("https://")):
        stream_url = fmt_id

    v_bytes: Optional[int] = known_video_exact
    v_src = "exact" if known_video_exact else "unknown"
    a_bytes: Optional[int] = known_audio_exact
    a_src = "exact" if known_audio_exact else "unknown"

    need_probe_video = v_bytes is None and bool(stream_url) and not is_segmented_stream(stream_url, protocol=stream_protocol, ext=stream_ext)
    need_probe_audio = needs_audio and a_bytes is None and bool(audio_url) and not is_segmented_stream(audio_url, protocol=audio_protocol, ext=audio_ext)

    if need_probe_video or need_probe_audio:
        async with _FORMAT_PROBE_SEMAPHORE:
            jobs = []
            if need_probe_video:
                jobs.append(("v", asyncio.to_thread(
                    probe_remote_content_length,
                    stream_url,
                    stream_headers,
                    2.2,
                    fmt_id,
                    stream_protocol,
                    stream_ext,
                )))
            if need_probe_audio:
                jobs.append(("a", asyncio.to_thread(
                    probe_remote_content_length,
                    audio_url,
                    stream_headers,
                    2.0,
                    "audio",
                    audio_protocol,
                    audio_ext,
                )))
            results = await asyncio.gather(*(coro for _, coro in jobs), return_exceptions=True)
            for (kind, _), res in zip(jobs, results):
                if isinstance(res, Exception) or not isinstance(res, tuple):
                    continue
                p_bytes, p_src = res
                if p_bytes and p_src == "exact":
                    if kind == "v":
                        v_bytes, v_src = p_bytes, p_src
                    else:
                        a_bytes, a_src = p_bytes, p_src

    if v_bytes is None and known_video_approx:
        v_bytes, v_src = known_video_approx, "approx"
    if a_bytes is None and known_audio_approx:
        a_bytes, a_src = known_audio_approx, "approx"

    return {
        "formatId": fmt_id,
        "sizeBytes": v_bytes,
        "sizeSource": v_src,
        "audioSizeBytes": a_bytes,
        "audioSizeSource": a_src,
    }


@app.post("/api/download")
async def submit_download_tasks(req: BatchCreateTaskRequest):
    # Internal callers still consume the dictionary directly.
    return JSONResponse(await create_download_tasks(req))


async def create_download_tasks(req: BatchCreateTaskRequest):
    """批量提交下载任务（支持单集与合集多选）"""
    created_tasks = []
    for item in req.tasks:
        task = await task_manager.add_task(
            url=item.url,
            title=item.title,
            download_type=item.download_type,
            selected_resolution=item.selected_resolution,
            quality_selection=item.quality_selection, selected_video_format_id=item.selected_video_format_id, media_id=item.media_id,
            source_ref=item.source_ref, provider_id=item.provider_id,
            image_platform=item.image_platform, selected_image_ids=item.selected_image_ids,
            audio_format=item.audio_format,
            thumbnail_url=item.thumbnail_url,
            author=item.author,
            collection_id=item.collection_id,
            collection_title=item.collection_title,
            episode_index=item.episode_index,
            episode_total=item.episode_total,
            client_source=item.client_source,
            output_dir_override=item.output_dir_override,
            filename_override=item.filename_override,
            duplicate_policy=item.duplicate_policy,
            rule_snapshot=item.rule_snapshot,
        )
        created_tasks.append(task.model_dump(mode="json", by_alias=True))
    return {"status": "success", "count": len(created_tasks), "tasks": created_tasks}


@app.post('/api/media/analyze')
async def analyze_media(req: AnalyzeRequest):
    from engine.platforms import platform
    from engine.media_errors import code, sanitize
    from engine.reddit_images import parse_post_id as reddit_post_id
    from engine.url_sniffer import is_share_url
    from engine.youtube_images import parse_post_id as youtube_post_id
    from urllib.parse import urlsplit
    from engine.platforms import normalize
    from engine.profile_inputs import detect_profile
    try:
        raw = UrlSniffer.extract_url(req.url) or req.url.strip()
        if re.fullmatch(r'(?i)(?:BV[a-z0-9]{10}|av[0-9]+)', raw):
            raw = normalize(raw)
        if platform(raw) == '哔哩哔哩' or is_share_url(raw):
            raw = await UrlSniffer.sanitize_and_resolve_url(raw, config.proxy_url)
    except Exception as error:
        raise HTTPException(400, sanitize(error)) from error
    req = req.model_copy(update={'url': raw})
    if detect_profile(raw):
        from engine.profile_service import profile_service
        from core.profile_models import ProfileParseRequest, ProfileError
        try:
            job = await profile_service.create_job(ProfileParseRequest(url=raw, accountId=req.account_id or "", clientSource="winui"))
        except ProfileError as error:
            raise HTTPException(400, str(error)) from None
        return {'kind': 'profile', 'data': job}
    site = platform(raw)
    bilibili_kind = None
    host = (urlsplit(raw).hostname or '').lower()
    if site == '哔哩哔哩':
        from engine.media_resolver import content_id
        from engine.bilibili_extractor import BilibiliDirectExtractor
        path = urlsplit(raw).path.lower()
        if content_id(raw, site):
            bilibili_kind = 'images'
        elif (
            re.search(r'/(?:video/(?:bv[a-z0-9]{10}|av\d+)|bangumi/play/(?:ep|ss)\d+|audio/au\d+)(?:/|$)', path)
            or BilibiliDirectExtractor.extract_bvid(raw)
            or BilibiliDirectExtractor.extract_auid(raw)
        ):
            bilibili_kind = 'video'
    image_sites = {
        '抖音', '快手', '小红书', 'Pixiv', '哔哩哔哩', 'X (Twitter)',
        'Pinterest', 'Instagram', 'Facebook', '微博', 'TikTok',
        'Reddit', 'YouTube', '小黑盒',
    }
    path_lower = urlsplit(raw).path.lower()
    yt_post = site == 'YouTube' and bool(youtube_post_id(raw))
    reddit_gallery = site == 'Reddit' and (path_lower.startswith('/gallery/') or host == 'i.redd.it')
    reddit_video = site == 'Reddit' and host == 'v.redd.it'
    image_first = (
        site == 'Pixiv'
        or '/note/' in path_lower
        or '/opus/' in path_lower
        or (site == 'Instagram' and '/p/' in path_lower)
        or (site == 'Pinterest' and '/pin/' in path_lower)
        or (site == 'Facebook' and any(seg in path_lower for seg in ('/share/p/', '/posts/', '/photo', '/permalink', '/media/set')))
        or (site == '微博' and not path_lower.startswith('/tv/') and host != 'video.weibo.com')
        or (site == 'TikTok' and '/photo/' in path_lower)
        or (site == 'Reddit' and not reddit_video and (reddit_gallery or bool(reddit_post_id(raw))))
        or yt_post
        or site == '小黑盒'
    )
    parsers = [('images', analyze_image_post), ('video', analyze_url)] if image_first else [('video', analyze_url), ('images', analyze_image_post)]
    if bilibili_kind:
        parsers = [(bilibili_kind, analyze_url if bilibili_kind == 'video' else analyze_image_post)]
    elif (site == 'TikTok' and '/photo/' in path_lower) or yt_post or reddit_gallery:
        parsers = [('images', analyze_image_post)]
    elif (site == 'YouTube' and not yt_post) or reddit_video:
        parsers = [('video', analyze_url)]
    first_error = None
    for index, (kind, parser) in enumerate(parsers):
        try:
            data = await parser(req)
            return {'kind': kind, 'data': data}
        except Exception as error:
            err_code = code(getattr(error, 'detail', str(error)))
            if index and first_error is not None:
                # 第二解析器若也仅返回无媒体/未确认/规则变化，保留首错以免视频页报“未发现图片”或反之
                if site == '哔哩哔哩' or (site != 'Reddit' and err_code in ('NO_MEDIA', 'MEDIA_UNCONFIRMED', 'EXTRACTOR_CHANGED')):
                    _raise_with_cookie_hint(first_error, site)
                if site == 'Reddit' and err_code not in ('NO_MEDIA', 'MEDIA_UNCONFIRMED'):
                    raise error
            # Reddit 匿名 .json 被 403 拦截时，允许非画廊 comments 链接继续尝试 yt-dlp 视频提取
            reddit_json_fallback = (
                site == 'Reddit' and not reddit_gallery and not reddit_video
                and kind == 'images' and err_code in ('AUTH_REQUIRED', 'EXTRACTOR_CHANGED')
            )
            if index or len(parsers) == 1 or site not in image_sites or (
                err_code not in ('NO_MEDIA', 'MEDIA_UNCONFIRMED', 'EXTRACTOR_CHANGED') and not reddit_json_fallback
            ):
                _raise_with_cookie_hint(error, site)
            first_error = error


def _raise_with_cookie_hint(error: BaseException, site: str):
    """公开可访平台在开启 Cookie 时失败，附带可操作提示但绝不伪造登录成功或绕过风控。"""
    from core.session_store import DOMAINS, sessions
    from engine.media_errors import code, sanitize
    detail = sanitize(getattr(error, 'detail', str(error)))
    err_code = code(detail)
    if (
        site in ('Instagram', 'Facebook', 'X (Twitter)')
        and site in DOMAINS
        and sessions.is_enabled(site)
        and int(sessions.status(site).get('cookieCount') or 0) > 0
        and err_code in ('AUTH_REQUIRED', 'CHALLENGE_REQUIRED', 'MEDIA_UNCONFIRMED', 'NO_MEDIA')
        and '关闭' not in detail
    ):
        hint = '（提示：当前已启用该平台 Cookie；若会话已失效，可在「设置 → 账号」中更新或暂时关闭 Cookie 后重试）'
        status_code = getattr(error, 'status_code', 400)
        raise HTTPException(status_code, detail + hint) from error
    raise error


@app.post("/api/quick-download")
async def quick_download(req: QuickDownloadRequest, request: Request):
    """小窗模式一键自定义下载：按给定参数直接解析并智能选流入队（可选优先应用下载规则）。"""
    require_local_session_action(request)
    from core.rules import RuleTrigger, rule_engine, rule_store
    from core.rules.planner import select_quality_from_formats

    raw_url = (req.url or "").strip()
    if not raw_url:
        raise HTTPException(status_code=400, detail="请输入视频链接或分享文本")

    single = UrlSniffer.extract_url(raw_url)
    target_url = single or (raw_url if re.fullmatch(r"(?i)BV[a-z0-9]{10}", raw_url) else raw_url)

    warnings: List[str] = []
    if req.use_rules_if_matched and rule_store.get_settings().rules_system_enabled:
        active_ids = {
            tid for tid, t in task_manager.tasks.items()
            if t.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)
        }
        plan = await rule_engine.evaluate_url(
            target_url,
            trigger=RuleTrigger.MANUAL,
            analyze_media_fn=lambda u: analyze_media(AnalyzeRequest(url=u)),
            rule_mode="auto",
            active_task_ids=active_ids,
            dry_run=False,
            record_audit=True,
            fallback_options={"clientSource": req.client_source or "winui_mini"},
        )
        if plan.get("matched"):
            if plan.get("error"):
                raise HTTPException(status_code=400, detail=plan["error"])
            matched_rule = plan.get("matchedRule") or {}
            r_id = str(matched_rule.get("id") or "")
            r_name = str(matched_rule.get("name") or "")
            action = str(plan.get("action") or "")
            if action == "ignore":
                return {"status": "ignored", "count": 0, "tasks": [], "ruleName": r_name, "warnings": [f"命中规则「{r_name}」且策略为忽略"]}
            if action == "confirm" and (plan.get("plannedTasks") or []):
                ctx = plan.get("context") or {}
                planned = plan.get("plannedTasks") or []
                pending = rule_store.add_pending_confirmation({
                    "trigger": "manual",
                    "url": target_url,
                    "platform": str(ctx.get("platform") or ""),
                    "title": str(ctx.get("title") or ""),
                    "ruleId": r_id,
                    "ruleName": r_name,
                    "qualitySummary": plan.get("qualitySummary", ""),
                    "warnings": plan.get("warnings") or [],
                    "plannedTasks": planned,
                    "skippedItems": plan.get("skippedItems") or [],
                    "dedupSkipped": plan.get("dedupSkipped") or [],
                })
                await task_manager.broadcast_event({
                    "type": "rule_confirm_required",
                    "confirmation": {k: v for k, v in pending.items() if k != "plannedTasks"} | {"plannedCount": len(planned)},
                })
                return {"status": "confirm_required", "count": 0, "tasks": [], "ruleName": r_name, "warnings": plan.get("warnings") or []}
            if plan.get("plannedTasks"):
                created_ids = await _commit_rule_plan_tasks(plan, trigger="manual", url=target_url, rule_id=r_id, rule_name=r_name)
                created_objs = [task_manager.get_task(tid).model_dump(by_alias=True) for tid in created_ids if task_manager.get_task(tid)]
                return {"status": "queued", "count": len(created_objs), "tasks": created_objs, "ruleName": r_name, "warnings": plan.get("warnings") or []}
            if plan.get("status") in ("dedup_skipped", "skipped"):
                return {"status": str(plan.get("status")), "count": 0, "tasks": [], "ruleName": r_name, "warnings": ["命中规则去重策略，已跳过重复任务"]}

    parsed = await analyze_media(AnalyzeRequest(url=target_url))
    kind = parsed.get("kind", "video")
    data = parsed.get("data")
    task_items: List[CreateTaskItem] = []
    quick_multi_policy = rule_store.get_settings().quick_download_multi_policy

    if kind == "images" and isinstance(data, dict):
        resources = data.get("resources") or []
        ids = [str(r.get("id")) for r in resources if r.get("id") is not None]
        if not ids:
            raise HTTPException(status_code=400, detail="未从目标图文页解析出可用图片资源")
        if len(ids) > 1 and quick_multi_policy == "ask":
            return {
                "status": "ask_required",
                "count": 0,
                "tasks": [],
                "ruleName": "",
                "parsedKind": "images",
                "parsedData": data,
                "warnings": warnings,
            }
        if len(ids) > 1 and quick_multi_policy == "single":
            ids = ids[:1]
        as_zip = req.download_type == DownloadType.IMAGE_ZIP
        dtype = DownloadType.IMAGE_ZIP if as_zip else DownloadType.IMAGE
        thumb = resources[0].get("url", "") if resources else ""
        if as_zip:
            task_items.append(CreateTaskItem(
                url=data.get("url") or target_url,
                title=data.get("title") or "图文打包",
                downloadType=dtype,
                imagePlatform=data.get("platform") or "",
                selectedImageIds=ids,
                thumbnailUrl=thumb,
                author=data.get("author") or "",
                clientSource=req.client_source or "winui_mini",
            ))
        else:
            col_id = f"mini-img-{int(__import__('time').time() * 1000)}" if len(ids) > 1 else None
            for idx, img_id in enumerate(ids, start=1):
                task_items.append(CreateTaskItem(
                    url=data.get("url") or target_url,
                    title=data.get("title") or "图文",
                    downloadType=dtype,
                    imagePlatform=data.get("platform") or "",
                    selectedImageIds=[img_id],
                    thumbnailUrl=thumb,
                    author=data.get("author") or "",
                    collectionId=col_id,
                    collectionTitle=data.get("title") if len(ids) > 1 else None,
                    episodeIndex=idx if len(ids) > 1 else 0,
                    episodeTotal=len(ids) if len(ids) > 1 else 0,
                    clientSource=req.client_source or "winui_mini",
                ))
    else:
        meta: VideoMetadata = data
        multi = list(getattr(meta, "multi_media_list", None) or [])
        if len(multi) > 1 and quick_multi_policy == "ask":
            return {
                "status": "ask_required",
                "count": 0,
                "tasks": [],
                "ruleName": "",
                "parsedKind": "video",
                "parsedData": meta.model_dump(by_alias=True),
                "warnings": warnings,
            }

        if len(multi) > 1 and quick_multi_policy == "all":
            episode_pairs = [(i, ep) for i, ep in enumerate(multi, start=1)]
        elif len(multi) > 1:
            episode_pairs = [rule_engine._pick_target_episode(multi, target_url)]
        else:
            single_media = multi[0] if (not getattr(meta, "available_video_formats", None) and multi) else meta
            episode_pairs = [(0, single_media)]

        dtype = req.download_type
        if dtype in (DownloadType.IMAGE, DownloadType.IMAGE_ZIP):
            dtype = DownloadType.VIDEO_WITH_AUDIO
            warnings.append("当前链接为视频内容，已自动切换为音视频下载")

        has_target = req.max_height > 0
        raw_sel = QualitySelection(
            mode="TARGET_TIER" if has_target else "BEST_AVAILABLE",
            maxHeight=req.max_height if has_target else 0,
            targetFps=req.target_fps,
            codecPreference=(req.codec_preference or "auto").strip().lower(),
            container=(req.container or "mp4").strip().lower(),
            allowLowerQuality=req.allow_lower_quality,
            dynamicRangePreference=(req.dynamic_range_preference or "auto").strip(),
        )
        col_id = f"mini-col-{int(__import__('time').time() * 1000)}" if len(episode_pairs) > 1 else None
        for ep_idx, target_media in episode_pairs:
            formats = list(getattr(target_media, "available_video_formats", None) or getattr(meta, "available_video_formats", None) or [])
            picked_fmt = None
            final_sel = raw_sel
            if dtype in (DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY) and formats:
                try:
                    final_sel, picked_fmt, _, q_warns = select_quality_from_formats(
                        raw_sel,
                        formats,
                        fallback_strategy="closest_lower" if req.allow_lower_quality else "exact_or_fail",
                        has_target_resolution=has_target,
                    )
                    warnings.extend(q_warns)
                except ValueError as exc:
                    raise HTTPException(status_code=400, detail=str(exc)) from None

            res_label = picked_fmt.resolution_label if picked_fmt else (f"{req.max_height}p" if req.max_height > 0 else "best")
            task_items.append(CreateTaskItem(
                url=_preserve_source_url(target_media.url or meta.url, target_url),
                title=target_media.title or meta.title,
                downloadType=dtype,
                selectedResolution=picked_fmt.format_id if picked_fmt else res_label,
                selectedVideoFormatId=picked_fmt.format_id if picked_fmt else "",
                qualitySelection=final_sel,
                mediaId=target_media.media_id or meta.media_id,
                audioFormat=req.audio_format,
                thumbnailUrl=target_media.thumbnail_url or meta.thumbnail_url,
                author=target_media.author or meta.author,
                collectionId=col_id,
                collectionTitle=meta.title if col_id else None,
                episodeIndex=ep_idx if col_id else 0,
                episodeTotal=len(episode_pairs) if col_id else 0,
                clientSource=req.client_source or "winui_mini",
            ))

    created = await create_download_tasks(BatchCreateTaskRequest(tasks=task_items))
    return {
        "status": "queued",
        "count": created["count"],
        "tasks": created["tasks"],
        "ruleName": "",
        "warnings": warnings,
    }


async def _commit_rule_plan_tasks(
    plan: Dict[str, Any],
    *,
    trigger: str,
    url: str,
    rule_id: str,
    rule_name: str,
) -> List[str]:
    """将规则引擎生成的计划任务安全投递到统一 TaskManager 并记录审计与去重索引。"""
    planned = plan.get("plannedTasks") or []
    ctx = plan.get("context") or {}
    payload: List[CreateTaskItem] = []
    for p in planned:
        payload.append(CreateTaskItem(
            url=_preserve_source_url(p.get("url"), url),
            title=p["title"],
            author=p.get("author", ""),
            thumbnailUrl=p.get("thumbnailUrl", ""),
            downloadType=p["downloadType"],
            selectedResolution=p.get("selectedResolution", ""),
            selectedVideoFormatId=p.get("selectedVideoFormatId", ""),
            qualitySelection=QualitySelection.model_validate(p["qualitySelection"]) if p.get("qualitySelection") else None,
            audioFormat=p.get("audioFormat", "mp3"),
            mediaId=p.get("mediaId", ""),
            imagePlatform=p.get("imagePlatform", ""),
            selectedImageIds=p.get("selectedImageIds", []),
            collectionId=p.get("collectionId"),
            collectionTitle=p.get("collectionTitle"),
            episodeIndex=int(p.get("episodeIndex") or 0),
            episodeTotal=int(p.get("episodeTotal") or 0),
            clientSource=p.get("clientSource") or f"rule:{trigger}",
            outputDirOverride=p.get("outputDirOverride", ""),
            filenameOverride=p.get("filenameOverride", ""),
            duplicatePolicy=p.get("duplicatePolicy", "rename"),
            ruleSnapshot=p.get("ruleSnapshot"),
        ))

    result = await create_download_tasks(BatchCreateTaskRequest(tasks=payload))
    created_ids = [task["id"] for task in result["tasks"]]
    from core.rules.store import rule_store
    rule_store.append_audit(
        trigger=trigger,
        url=url,
        platform=str(ctx.get("platform") or ""),
        title=str(ctx.get("title") or ""),
        rule_id=rule_id,
        rule_name=rule_name,
        status="queued",
        reason=f"已按规则「{rule_name}」创建 {len(created_ids)} 个任务",
        warnings=plan.get("warnings") or [],
        task_ids=created_ids,
        planned_count=len(created_ids),
        skipped_count=len(plan.get("skippedItems") or []) + len(plan.get("dedupSkipped") or []),
    )
    return created_ids


async def enqueue_batch_row(row, options):
    collection = 'batch-' + row['id']
    existing = [task.id for task in task_manager.tasks.values() if task.collection_id == collection]
    if existing:
        return existing

    options = options or {}
    rule_mode = str(options.get('ruleMode') or 'auto').strip().lower()
    rule_id = str(options.get('ruleId') or '').strip()
    pre_parsed = None

    from core.rules import RuleTrigger, rule_engine, rule_store
    if rule_mode != 'bypass' and rule_store.get_settings().rules_system_enabled:
        active_ids = {
            tid for tid, t in task_manager.tasks.items()
            if t.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)
        }
        plan = await rule_engine.evaluate_url(
            row['url'],
            trigger=RuleTrigger.BATCH,
            analyze_media_fn=lambda target: analyze_media(AnalyzeRequest(url=target)),
            rule_id=rule_id,
            rule_mode=rule_mode,
            active_task_ids=active_ids,
            fallback_options=options,
        )
        if plan.get('error'):
            raise HTTPException(400, plan['error'])
        if plan.get('matched'):
            matched_rule = plan.get('matchedRule') or {}
            r_id = str(matched_rule.get('id') or rule_id)
            r_name = str(matched_rule.get('name') or '下载规则')
            ctx = plan.get('context') or {}
            action = str(plan.get('action') or '')
            if action == 'ignore':
                rule_store.append_audit(
                    trigger='batch', url=row['url'], platform=str(ctx.get('platform') or ''),
                    title=str(ctx.get('title') or ''), rule_id=r_id, rule_name=r_name,
                    status='ignored', reason=f'批量链接被规则「{r_name}」忽略',
                )
                row['_rule_status'] = 'IGNORED'
                row['_rule_note'] = f'已忽略 ({r_name})'
                return []
            if action == 'parse_only':
                rule_store.append_audit(
                    trigger='batch', url=row['url'], platform=str(ctx.get('platform') or ''),
                    title=str(ctx.get('title') or ''), rule_id=r_id, rule_name=r_name,
                    status='parse_only', reason=f'已按规则「{r_name}」仅解析不入队',
                    warnings=plan.get('warnings') or [],
                )
                row['_rule_status'] = 'PARSE_ONLY'
                row['_rule_note'] = f'仅解析 ({r_name})'
                return []
            planned = plan.get('plannedTasks') or []
            if not planned:
                skipped_cnt = len(plan.get('skippedItems') or []) + len(plan.get('dedupSkipped') or [])
                rule_store.append_audit(
                    trigger='batch', url=row['url'], platform=str(ctx.get('platform') or ''),
                    title=str(ctx.get('title') or ''), rule_id=r_id, rule_name=r_name,
                    status=str(plan.get('status') or 'dedup_skipped'),
                    reason=f'命中去重或合集条件已全部跳过（{skipped_cnt} 项）',
                    warnings=plan.get('warnings') or [],
                    skipped_count=skipped_cnt,
                )
                row['_rule_status'] = 'SKIPPED'
                row['_rule_note'] = f'已去重或跳过 ({r_name})'
                return []
            if action == 'confirm':
                pending = rule_store.add_pending_confirmation({
                    'trigger': 'batch',
                    'url': row['url'],
                    'platform': str(ctx.get('platform') or ''),
                    'title': str(ctx.get('title') or ''),
                    'ruleId': r_id,
                    'ruleName': r_name,
                    'qualitySummary': plan.get('qualitySummary', ''),
                    'warnings': plan.get('warnings') or [],
                    'plannedTasks': planned,
                    'skippedItems': plan.get('skippedItems') or [],
                    'dedupSkipped': plan.get('dedupSkipped') or [],
                })
                await task_manager.broadcast_event({'type': 'rule_confirm_required', 'confirmation': {k: v for k, v in pending.items() if k != 'plannedTasks'}})
                rule_store.append_audit(
                    trigger='batch', url=row['url'], platform=str(ctx.get('platform') or ''),
                    title=str(ctx.get('title') or ''), rule_id=r_id, rule_name=r_name,
                    status='confirm_required', reason=f'等待用户确认下载（{len(planned)} 项）',
                    warnings=plan.get('warnings') or [], planned_count=len(planned),
                )
                row['_rule_status'] = 'WAIT_CONFIRM'
                row['_rule_note'] = f'待确认 ({r_name})'
                return []
            # 将本行绑定合集标识前缀并检查单批总任务限制
            for p in planned:
                if not p.get('collectionId'):
                    p['collectionId'] = collection
            job = next((job for job in batch_manager.jobs.values() if any(item['id'] == row['id'] for item in job['items'])), None)
            if job and sum(len(item['taskIds']) for item in job['items']) + len(planned) > 500:
                raise HTTPException(400, '每批最多 500 个下载任务，请分批处理')
            return await _commit_rule_plan_tasks(plan, trigger='batch', url=row['url'], rule_id=r_id, rule_name=r_name)

        if rule_mode == 'specific':
            raise HTTPException(400, plan.get('reason') or '指定规则未匹配当前链接')
        pre_parsed = plan.get('parsed')

    parsed = pre_parsed if pre_parsed is not None else await analyze_media(AnalyzeRequest(url=row['url']))
    if parsed['kind'] == 'profile':
        from engine.profile_service import profile_service
        from core.profile_models import ProfileDownloadRequest, ProfileError
        job_data = parsed.get('data') or {}
        job_id = str(job_data.get('id') or '')
        try:
            final_job = await profile_service.wait_for_job(job_id, timeout=120)
        except ProfileError as error:
            raise HTTPException(400, str(error)) from None
        if final_job.get('status') != 'completed':
            detail = final_job.get('stateDetail') or final_job.get('errorMessage') or '主页尚未解析完成，请稍后继续'
            raise HTTPException(400, f"[MEDIA_UNCONFIRMED] {detail}")
        ids = [resource['id'] for resource in final_job.get('resources', []) if resource.get('id')]
        if not ids:
            raise HTTPException(400, '[NO_MEDIA] 该主页没有可下载的图片或作品')
        result = await profile_service.create_download_tasks(job_id, ProfileDownloadRequest(
            selectedIds=ids, archive=True, animationFormat='ugoira_gif',
            clientSource=str(options.get('clientSource') or '')))
        return [str(item) for item in result.get('taskIds', [])]
    if parsed['kind'] == 'images':
        data = parsed['data']
        ids = [resource['id'] for resource in data['resources']]
        if not ids:
            raise HTTPException(400, '未取得图片')
        image_type = 'IMAGE' if options['type'] == 'IMAGE' else 'IMAGE_ZIP'
        groups = [[identifier] for identifier in ids] if image_type == 'IMAGE' else [ids]
        payload = [CreateTaskItem(url=_preserve_source_url(data.get('url'), row['url']), title=data['title'], downloadType=image_type,
            imagePlatform=data['platform'], selectedImageIds=group, collectionId=collection,
            episodeIndex=index + 1, episodeTotal=len(groups),
            clientSource=options.get('clientSource', '')) for index, group in enumerate(groups)]
    else:
        if options['type'] in ('IMAGE', 'IMAGE_ZIP'):
            raise HTTPException(400, '这是视频作品，请选择视频导出类型')
        meta = parsed['data']
        children = meta.multi_media_list if options['allEpisodes'] and meta.multi_media_list else [meta]
        if len(children) > 100:
            raise HTTPException(400, '单条链接最多下载 100 个分集，请分批处理')
        payload = [CreateTaskItem(url=_preserve_source_url(child.url or meta.url, row['url']), title=child.title, author=child.author, thumbnailUrl=child.thumbnail_url,
            downloadType=options['type'], audioFormat=options['audio'], mediaId=child.media_id,
            collectionId=collection, collectionTitle=meta.title, episodeIndex=index + 1, episodeTotal=len(children),
            clientSource=options.get('clientSource', ''))
            for index, child in enumerate(children)]
    job = next((job for job in batch_manager.jobs.values() if any(item['id'] == row['id'] for item in job['items'])), None)
    if job and sum(len(item['taskIds']) for item in job['items']) + len(payload) > 500:
        raise HTTPException(400, '每批最多 500 个下载任务，请分批处理')
    result = await create_download_tasks(BatchCreateTaskRequest(tasks=payload))
    return [task['id'] for task in result['tasks']]


from core.batch_manager import BatchManager
batch_manager = BatchManager()


class BatchInputRequest(BaseModel):
    text: str = Field(max_length=100000)
    type: DownloadType = DownloadType.VIDEO_WITH_AUDIO
    audio: AudioFormat = AudioFormat.MP3
    allEpisodes: bool = False
    clientSource: str = ""
    ruleMode: Literal["auto", "specific", "bypass"] = "auto"
    ruleId: str = ""


@app.post('/api/batches')
async def create_batch(req: BatchInputRequest, request: Request):
    require_local_session_action(request)
    try:
        return batch_manager.create(
            req.text,
            {
                'type': req.type.value,
                'audio': req.audio.value,
                'allEpisodes': req.allEpisodes,
                'clientSource': req.clientSource,
                'ruleMode': req.ruleMode,
                'ruleId': req.ruleId,
            },
            enqueue_batch_row,
        )
    except ValueError as error:
        raise HTTPException(400, str(error))


@app.get('/api/batches')
async def list_batches():
    return list(batch_manager.jobs.values())


@app.post('/api/batches/clear')
@app.delete('/api/batches/clear')
async def clear_batches(request: Request, clearAll: bool = True):
    """清空批量解析历史记录（不影响已提交到下载队列的任务与本地文件）"""
    require_local_session_action(request)
    cleared = batch_manager.clear(clear_all=clearAll)
    await batch_manager.flush()
    return {'status': 'success', 'cleared': cleared}


@app.delete('/api/batches/{identifier}')
async def delete_batch(identifier: str, request: Request):
    """删除单条批量解析历史记录（不影响已加入下载队列的任务与本地文件）"""
    require_local_session_action(request)
    if not batch_manager.delete(identifier):
        raise HTTPException(404, '批次不存在')
    await batch_manager.flush()
    return {'status': 'success', 'deleted': True, 'id': identifier}


@app.post('/api/batches/{identifier}/{action}')
async def control_batch(identifier: str, action: str, request: Request):
    require_local_session_action(request)
    if identifier not in batch_manager.jobs:
        raise HTTPException(404, '批次不存在')
    if action == 'cancel':
        batch_manager.cancel(identifier)
    elif action == 'retry':
        batch_manager.run(identifier, enqueue_batch_row)
    else:
        raise HTTPException(400, '未知批次操作')
    return batch_manager.jobs[identifier]


@app.post('/api/tasks/{task_id}/retry')
async def retry_download_task(task_id: str):
    if not await task_manager.retry_task(task_id): raise HTTPException(409, '任务不存在或尚未结束')
    return {'ok': True}


@app.get("/api/tasks")
async def get_tasks():
    """获取全部下载任务列表"""
    tasks = task_manager.get_all_tasks()
    return JSONResponse([t.model_dump(mode="json", by_alias=True) for t in tasks])


@app.post("/api/tasks/{task_id}/cancel")
async def cancel_task(task_id: str):
    """取消下载任务"""
    await task_manager.cancel_task(task_id)
    return {"status": "success"}


@app.delete("/api/tasks/{task_id}")
async def delete_task(task_id: str, request: Request, deleteFile: bool = False):
    """删除任务记录（勾选同时删除本地文件时先确认磁盘删除成功，失败则返回原因并保留记录）"""
    require_local_session_action(request)
    res = await task_manager.delete_task(task_id, delete_file=deleteFile)
    if not res.get("deleted"):
        code_status = 404 if res.get("status") == "not_found" else 409
        return JSONResponse(status_code=code_status, content=res)
    return res


@app.post("/api/tasks/clear")
@app.delete("/api/tasks/clear")
async def clear_tasks(request: Request, clearAll: bool = False, mode: Optional[Literal["finished", "active", "all"]] = None):
    """按作用域清空下载记录：finished 仅清已结束记录；active 仅终止未完成任务并清理临时产物；all 终止并清理全部记录（保留已完成文件）。"""
    require_local_session_action(request)
    return await task_manager.clear_all_tasks(clear_only_finished=not clearAll, mode=mode)


@app.post("/api/tasks/{task_id}/open")
async def open_file(task_id: str, request: Request):
    """在 Windows 资源管理器中高亮定位文件"""
    require_local_session_action(request)
    ok = task_manager.open_file_in_explorer(task_id)
    if not ok:
        raise HTTPException(status_code=404, detail="文件不存在或尚未下载完成")
    return {"status": "success"}


MEDIA_MIME_OVERRIDES = {
    ".mp4": "video/mp4",
    ".m4v": "video/mp4",
    ".webm": "video/webm",
    ".mkv": "video/x-matroska",
    ".mov": "video/quicktime",
    ".avi": "video/x-msvideo",
    ".flv": "video/x-flv",
    ".mp3": "audio/mpeg",
    ".m4a": "audio/mp4",
    ".flac": "audio/flac",
    ".opus": "audio/ogg",
    ".ogg": "audio/ogg",
    ".wav": "audio/wav",
    ".aac": "audio/aac",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".png": "image/png",
    ".gif": "image/gif",
    ".webp": "image/webp",
    ".avif": "image/avif",
    ".bmp": "image/bmp",
}
ZIP_IMAGE_EXTENSIONS = {".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp"}


def _guess_media_type(filename: str) -> str:
    import mimetypes
    suffix = Path(filename).suffix.lower()
    if suffix in MEDIA_MIME_OVERRIDES:
        return MEDIA_MIME_OVERRIDES[suffix]
    return mimetypes.guess_type(filename)[0] or "application/octet-stream"


@app.get("/api/tasks/{task_id}/view")
async def view_task_file(task_id: str):
    task = task_manager.get_task(task_id)
    if not task or task.status != TaskStatus.COMPLETED or not task.local_file_path:
        raise HTTPException(404, "文件尚未完成")
    path = Path(task.local_file_path)
    if not path.is_file():
        raise HTTPException(404, "文件已被移动或删除")
    return FileResponse(path, media_type=_guess_media_type(path.name),
                        content_disposition_type="inline", filename=path.name)


@app.get("/api/tasks/{task_id}/zip-entries")
async def list_task_zip_images(task_id: str):
    """列出已完成图集归档 ZIP 内的图片条目，供 Web 与桌面端直接浏览"""
    import zipfile
    task = task_manager.get_task(task_id)
    if not task or task.status != TaskStatus.COMPLETED or not task.local_file_path:
        raise HTTPException(404, "文件尚未完成")
    path = Path(task.local_file_path)
    if not path.is_file() or path.suffix.lower() != ".zip":
        raise HTTPException(400, "该任务不是图集 ZIP 文件")

    def _scan():
        entries = []
        with zipfile.ZipFile(path, "r") as zf:
            for info in zf.infolist():
                if info.is_dir():
                    continue
                suffix = Path(info.filename).suffix.lower()
                if suffix in ZIP_IMAGE_EXTENSIONS:
                    entries.append(info.filename)
        entries.sort(key=lambda s: [int(p) if p.isdigit() else p.lower() for p in re.split(r"(\d+)", s)])
        return entries

    try:
        entries = await asyncio.to_thread(_scan)
        return {"taskId": task_id, "entries": entries}
    except zipfile.BadZipFile:
        raise HTTPException(400, "ZIP 压缩包已损坏")


@app.get("/api/tasks/{task_id}/zip-entry")
async def read_task_zip_image(task_id: str, entry: str):
    """安全读取已完成图集 ZIP 中的单张原图"""
    import zipfile
    task = task_manager.get_task(task_id)
    if not task or task.status != TaskStatus.COMPLETED or not task.local_file_path:
        raise HTTPException(404, "文件尚未完成")
    path = Path(task.local_file_path)
    if not path.is_file() or path.suffix.lower() != ".zip":
        raise HTTPException(400, "该任务不是图集 ZIP 文件")
    if not entry or ".." in Path(entry).parts or Path(entry).suffix.lower() not in ZIP_IMAGE_EXTENSIONS:
        raise HTTPException(400, "无效的图片条目")

    def _read():
        with zipfile.ZipFile(path, "r") as zf:
            info = zf.getinfo(entry)
            if info.is_dir() or info.file_size > 40 * 1024 * 1024:
                raise ValueError("条目过大或无效")
            return zf.read(info)

    try:
        data = await asyncio.to_thread(_read)
        return Response(
            content=data,
            media_type=_guess_media_type(entry),
            headers={"Cache-Control": "private, max-age=300", "X-Content-Type-Options": "nosniff"}
        )
    except KeyError:
        raise HTTPException(404, "压缩包中未找到该图片")
    except ValueError as exc:
        raise HTTPException(400, str(exc))


@app.get("/api/tasks/{task_id}/download")
async def download_task_file(task_id: str):
    """供浏览器直接下载文件流（支持 PC 浏览器与局域网手机/平板原生保存）"""
    from urllib.parse import quote
    task = task_manager.get_task(task_id)
    if not task or not task.local_file_path or not os.path.exists(task.local_file_path):
        raise HTTPException(status_code=404, detail="文件不存在或尚未下载完成")

    file_path = Path(task.local_file_path)
    file_name = file_path.name
    encoded_name = quote(file_name)
    headers = {
        "Content-Disposition": f"attachment; filename*=UTF-8''{encoded_name}"
    }
    return FileResponse(
        path=str(file_path),
        filename=file_name,
        headers=headers
    )


@app.post("/api/open-folder")
async def open_download_folder(request: Request):
    """打开下载保存主目录"""
    require_local_session_action(request)
    ok = task_manager.open_download_folder()
    return {"status": "success" if ok else "failed"}


@app.get("/api/settings")
async def get_settings():
    """获取当前系统配置（毫秒级读取硬件状态快照，不触发子进程阻塞）"""
    from engine.gpu_accel import get_cached_gpu_status_fast
    res = config.to_dict()
    res["version"] = app.version
    res["gpuStatus"] = get_cached_gpu_status_fast()
    try:
        from setup_shortcuts import is_autostart_enabled
        res["autoStart"] = is_autostart_enabled()
    except Exception:
        res["autoStart"] = False
    return res


@app.get("/api/gpu/status")
async def get_gpu_hardware_status(refresh: bool = False):
    """探测并返回本机 GPU 硬件编解码支持及当前生效状态（含自动回退状态）。"""
    from engine.gpu_accel import get_gpu_status
    return await asyncio.to_thread(get_gpu_status, None, refresh)


@app.post("/api/settings")
async def update_settings(req: UpdateSettingsRequest, request: Request):
    require_local_session_action(request)
    """更新配置（先校验目录合法性与可创建性，避免失败后污染内存配置）"""
    def _validate_and_prepare_dir(raw_path: str, allow_empty: bool = False) -> str:
        clean_dir = (raw_path or "").strip()
        if not clean_dir:
            if allow_empty:
                return ""
            raise HTTPException(400, "保存目录路径不能为空")
        if "\x00" in clean_dir:
            raise HTTPException(400, "保存目录路径无效")
        try:
            resolved = Path(clean_dir).expanduser()
            if not resolved.is_absolute():
                raise HTTPException(400, "保存目录必须为绝对路径")
            os.makedirs(resolved, exist_ok=True)
            if not resolved.is_dir():
                raise HTTPException(400, "指定保存路径不是有效目录")
            return str(resolved)
        except HTTPException:
            raise
        except OSError as exc:
            raise HTTPException(400, f"保存目录不可用或无写入权限: {exc}") from None

    validated_download_dir = _validate_and_prepare_dir(req.download_dir, allow_empty=False) if req.download_dir is not None else None
    validated_video_dir = _validate_and_prepare_dir(req.video_download_dir, allow_empty=True) if req.video_download_dir is not None else None
    validated_image_dir = _validate_and_prepare_dir(req.image_download_dir, allow_empty=True) if req.image_download_dir is not None else None
    validated_audio_dir = _validate_and_prepare_dir(req.audio_download_dir, allow_empty=True) if req.audio_download_dir is not None else None

    if validated_download_dir is not None:
        config.download_dir = validated_download_dir
    if req.follow_default_dir is not None:
        config.follow_default_dir = bool(req.follow_default_dir)
    if validated_video_dir is not None:
        config.video_download_dir = validated_video_dir
    if validated_image_dir is not None:
        config.image_download_dir = validated_image_dir
    if validated_audio_dir is not None:
        config.audio_download_dir = validated_audio_dir
    if req.show_recent_tasks_on_home is not None:
        config.show_recent_tasks_on_home = bool(req.show_recent_tasks_on_home)
    if req.enable_web_service is not None:
        config.enable_web_service = bool(req.enable_web_service)
    if req.proxy_url is not None:
        config.proxy_url = req.proxy_url
    if req.bilibili_cookie is not None:
        if req.bilibili_cookie:
            from core.session_store import sessions
            try:
                sessions.import_cookie_input("哔哩哔哩", req.bilibili_cookie, default_name="SESSDATA")
            except (ValueError, OSError) as exc:
                raise HTTPException(400, str(exc)) from None
        else:
            from core.browser_login import browser_login
            await asyncio.to_thread(browser_login.clear, '哔哩哔哩')
        config.bilibili_cookie = ""
    concurrency_result = None
    if req.max_concurrent_tasks is not None:
        clamped_concurrent = max(1, min(10, int(req.max_concurrent_tasks)))
        config.max_concurrent_tasks = clamped_concurrent
        concurrency_result = await task_manager.set_max_concurrent_tasks(clamped_concurrent)
    if req.gpu_acceleration_enabled is not None:
        config.gpu_acceleration_enabled = bool(req.gpu_acceleration_enabled)
    if req.gpu_preferred_vendor is not None:
        vendor = req.gpu_preferred_vendor.strip().lower()
        if vendor not in ("auto", "nvidia", "intel", "amd", "software"):
            raise HTTPException(400, "GPU 首选后端参数无效")
        config.gpu_preferred_vendor = vendor
    if req.theme is not None:
        config.theme = req.theme
    if req.accent_color is not None:
        raw_accent = req.accent_color.strip()
        if raw_accent.lower() in ("", "system", "auto"):
            config.accent_color = "system"
        elif re.fullmatch(r"#[0-9A-Fa-f]{6}", raw_accent):
            config.accent_color = raw_accent.upper()
        else:
            raise HTTPException(400, "主题强调色格式无效，请使用 system 或 #RRGGBB")
    if req.auto_start is not None:
        try:
            from setup_shortcuts import enable_autostart
            await asyncio.to_thread(enable_autostart, req.auto_start)
        except Exception:
            raise HTTPException(400, "[STARTUP_FAILED] 无法保存网页服务开机启动，请检查权限及程序位置") from None
    if req.engine_update_channel is not None:
        channel = str(req.engine_update_channel).strip().lower()
        if channel not in ("stable", "nightly"):
            raise HTTPException(400, "引擎更新通道参数无效")
        config.engine_update_channel = channel
    if req.primary_parser is not None:
        parser_mode = str(req.primary_parser).strip().lower()
        if parser_mode not in ("smart", "native", "ytdlp"):
            raise HTTPException(400, "主要解析器参数无效")
        if parser_mode != getattr(config, "primary_parser", "smart"):
            from engine import parser_router
            parser_router.reset_breakers()
        config.primary_parser = parser_mode
    if req.notifications_enabled is not None:
        config.notifications_enabled = bool(req.notifications_enabled)

    config.save()
    updated = config.to_dict()
    try:
        from setup_shortcuts import is_autostart_enabled
        updated["autoStart"] = is_autostart_enabled()
    except Exception:
        updated["autoStart"] = False
    result = {"status": "success", "config": updated}
    if concurrency_result is not None:
        result["concurrency"] = concurrency_result
    return result


@app.get("/api/events")
async def sse_events(request: Request):
    """SSE 实时任务推流，推送下载进度与状态变动"""
    queue = await task_manager.register_listener(pack_pending=True)

    async def event_generator():
        try:
            # 初始发送连接就绪消息
            yield f"data: {json.dumps({'type': 'connected'})}\n\n"
            while True:
                if await request.is_disconnected():
                    break
                try:
                    payload = await asyncio.wait_for(queue.get(), timeout=20.0)
                    events = payload if isinstance(payload, list) else (payload,)
                    yield "".join(f"data: {json.dumps(event)}\n\n" for event in events)
                except asyncio.TimeoutError:
                    # 心跳保活
                    yield f": keepalive\n\n"
        finally:
            task_manager.unregister_listener(queue)

    return StreamingResponse(
        event_generator(),
        media_type="text/event-stream",
        headers={
            "Cache-Control": "no-cache",
            "Connection": "keep-alive",
            "X-Accel-Buffering": "no"
        }
    )


@app.get("/api/system/client-status")
async def get_client_status():
    """查询是否有活跃打开的网页客户端页面"""
    count = task_manager.get_active_client_count()
    return {
        "status": "running",
        "activeClients": count,
        "hasActivePage": count > 0
    }


@app.post("/api/system/activate-page")
async def activate_client_page(request: Request):
    """向所有已打开的浏览器页面下发 focus_page 唤醒/置顶通知"""
    require_local_session_action(request)
    count = task_manager.get_active_client_count()
    if count > 0:
        await task_manager.broadcast_event({"type": "focus_page"})
    return {
        "status": "success",
        "activeClients": count,
        "hasActivePage": count > 0
    }


# 挂载 Web UI 静态目录
def get_web_dir() -> Path:
    if getattr(sys, 'frozen', False):
        if hasattr(sys, '_MEIPASS'):
            p = Path(sys._MEIPASS) / "web"
            if p.exists():
                return p
        p2 = Path(sys.executable).parent / "_internal" / "web"
        if p2.exists():
            return p2
        p3 = Path(sys.executable).parent / "web"
        if p3.exists():
            return p3
    return CURRENT_DIR / "web"

def _is_headless_mode() -> bool:
    return os.environ.get("OMNI_HEADLESS") == "1"


if not _is_headless_mode():
    web_dir = get_web_dir()
    web_dir.mkdir(parents=True, exist_ok=True)
    static_dir = web_dir / "static"
    static_dir.mkdir(parents=True, exist_ok=True)

    from fastapi.staticfiles import StaticFiles
    app.mount("/static", StaticFiles(directory=str(static_dir)), name="static")
else:
    web_dir = CURRENT_DIR / "web"
    static_dir = web_dir / "static"


@app.get("/favicon.ico", include_in_schema=False)
async def get_favicon():
    if _is_headless_mode():
        return Response(status_code=404)
    fav = static_dir / "favicon.ico"
    if not fav.exists():
        fav = web_dir / "favicon.ico"
    if fav.exists():
        return FileResponse(fav)
    return Response(status_code=404)


@app.get("/", response_class=HTMLResponse)
async def serve_index():
    if _is_headless_mode():
        return HTMLResponse("OmniDownloader Core Engine API", status_code=404)
    if not getattr(config, "enable_web_service", True):
        return HTMLResponse(
            "<h2>OmniDownloader Web Service is disabled.</h2><p>Enable Web Service in the OmniDownloader desktop Settings to access the web companion.</p>",
            status_code=403
        )
    index_file = web_dir / "index.html"
    if index_file.exists():
        return FileResponse(index_file)
    return HTMLResponse("<h2>OmniDownloader Web UI 正在初始化...</h2>")


_shutdown_handler = None


def set_shutdown_handler(handler):
    """由宿主托盘或独立运行入口注入进程退出回调，确保 /api/system/shutdown 可安全完整退出所有组件"""
    global _shutdown_handler
    _shutdown_handler = handler


def start_parent_watchdog(parent_pid: int, on_parent_exit):
    """零轮询监控父进程句柄：父进程退出或异常终止后立即回收浏览器与子进程并退出"""
    if parent_pid <= 0:
        return
    import threading

    def _watch():
        if os.name == "nt":
            try:
                import ctypes
                k32 = ctypes.windll.kernel32
                handle = k32.OpenProcess(0x00100000, False, int(parent_pid))
                if handle:
                    try:
                        k32.WaitForSingleObject(handle, 0xFFFFFFFF)
                    finally:
                        k32.CloseHandle(handle)
                    on_parent_exit()
                    return
            except Exception:
                pass
        import time
        while True:
            try:
                os.kill(int(parent_pid), 0)
            except OSError:
                on_parent_exit()
                return
            time.sleep(1.0)

    t = threading.Thread(target=_watch, name="omni-parent-watchdog", daemon=True)
    t.start()


def start_server(host: str = "127.0.0.1", port: int = 58000):
    """启动本地服务"""
    uvicorn.run(app, host=host, port=port, log_level="info")




class SessionImportRequest(BaseModel):
    platform: str
    cookies: str
    expectedGeneration: Optional[str] = None


class SessionCookiePolicyRequest(BaseModel):
    enabled: bool


class CustomCookieInspectRequest(BaseModel):
    content: Optional[str] = None
    url: Optional[str] = None


class CustomCookieCreateRequest(BaseModel):
    name: Optional[str] = None
    url: Optional[str] = None
    content: Optional[str] = None
    enabled: Optional[bool] = None


class CustomCookiePatchRequest(BaseModel):
    enabled: Optional[bool] = None
    name: Optional[str] = None
    content: Optional[str] = None
    url: Optional[str] = None


def require_local_session_action(request: Request):
    if not request.client or request.client.host not in ("127.0.0.1", "::1", "testclient"):
        raise HTTPException(403, "会话管理仅允许本机操作")
    if request.url.hostname not in ('127.0.0.1', 'localhost', '::1', 'testserver'):
        raise HTTPException(403, '会话管理仅接受本机服务地址')
    origin = request.headers.get("origin")
    if origin and origin.rstrip("/") != str(request.base_url).rstrip("/"):
        raise HTTPException(403, "不接受跨站凭据管理请求")


@app.get("/api/sessions")
async def session_status(request: Request):
    require_local_session_action(request)
    from core.session_store import sessions, DOMAINS
    return [sessions.status(site) for site in DOMAINS]


@app.post("/api/sessions")
async def import_session(req: SessionImportRequest, request: Request):
    require_local_session_action(request)
    from core.session_store import sessions
    try: return sessions.import_text(req.platform, req.cookies, expected_generation=req.expectedGeneration)
    except ValueError as exc:
        msg = str(exc)
        if msg.startswith("[SOURCE_EXPIRED]"):
            raise HTTPException(400, msg) from exc
        raise HTTPException(400, "会话导入失败，请检查文件格式及Windows用户环境") from exc
    except OSError as exc: raise HTTPException(400, "会话导入失败，请检查文件格式及Windows用户环境") from exc


@app.delete("/api/sessions/{platform}")
async def clear_session(platform: str, request: Request):
    require_local_session_action(request)
    from core.browser_login import browser_login
    try: return await asyncio.to_thread(browser_login.clear, platform)
    except ValueError as exc: raise HTTPException(400, str(exc)) from None
    except (RuntimeError, OSError): raise HTTPException(409, '会话清理未完成，请关闭登录窗口并检查应用数据目录后重试') from None


@app.get('/api/sessions/{platform}/login')
async def browser_login_status(platform: str, request: Request):
    require_local_session_action(request)
    from core.browser_login import browser_login
    try: return browser_login.status(platform)
    except ValueError as exc: raise HTTPException(400, str(exc)) from None


@app.post('/api/sessions/{platform}/login')
async def open_browser_login(platform: str, request: Request):
    require_local_session_action(request)
    from core.browser_login import browser_login
    bounds = None
    if request.headers.get('content-type', '').startswith('application/json'):
        try:
            payload = await request.json()
            bounds = payload.get('ownerBounds') if isinstance(payload, dict) else None
            if bounds is not None and (not isinstance(bounds, list) or len(bounds) != 4 or
                    any(type(v) is not int or abs(v) > 100000 for v in bounds) or min(bounds[2:]) <= 0):
                raise ValueError('Invalid ownerBounds')
        except (ValueError, TypeError): raise HTTPException(400, '窗口位置参数无效') from None
    try: return await asyncio.to_thread(browser_login.open, platform, config.proxy_url, bounds)
    except ValueError as exc: raise HTTPException(400, str(exc)) from None


@app.post('/api/sessions/{platform}/capture')
async def save_browser_login(platform: str, request: Request):
    require_local_session_action(request)
    from core.browser_login import browser_login
    try: return await asyncio.to_thread(browser_login.save, platform)
    except (ValueError, RuntimeError) as exc: raise HTTPException(400, str(exc)) from None


@app.patch("/api/sessions/{platform}")
async def toggle_session_cookie(platform: str, req: SessionCookiePolicyRequest, request: Request):
    require_local_session_action(request)
    from core.session_store import sessions
    try:
        result = sessions.set_enabled(platform, req.enabled)
    except ValueError as error:
        raise HTTPException(400, "未知平台或无效Cookie开关") from error
    for key, (_, post) in list(_image_previews.items()):
        if post.get('platform') == platform: _image_previews.pop(key, None)
    return result


# === 自定义 Cookie 管理 ===

def _custom_cookie_error(error, status_code: Optional[int] = None, extra: Optional[dict] = None):
    """统一错误体：error + errorCode（旧字符串码）+ numericCode（500x 数字码）。"""
    from core.custom_cookies import CustomCookieError
    numeric = getattr(error, 'numeric_code', 5010) if isinstance(error, CustomCookieError) else 5010
    code = getattr(error, 'error_code', 'COOKIE_FORMAT_INVALID') if isinstance(error, CustomCookieError) else 'COOKIE_FORMAT_INVALID'
    fallback = getattr(error, 'status_code', 400) if isinstance(error, CustomCookieError) else 400
    message = str(error) if isinstance(error, CustomCookieError) else '自定义 Cookie 处理失败'
    content = dict(extra or {})
    content.update({'ok': False, 'error': message, 'errorCode': code, 'numericCode': numeric})
    return JSONResponse(status_code=status_code or fallback, content=content)


_VERIFY_ERRORS = ('ONLINE_EXPIRED', 'CHALLENGE_REQUIRED', 'NETWORK_ERROR')


@app.get('/api/cookies/custom')
async def list_custom_cookies(request: Request):
    """列出自定义 Cookie 档案（仅元数据，不含任何 Cookie 键值）。"""
    require_local_session_action(request)
    from core.custom_cookies import custom_cookies
    try:
        return {'cookies': await asyncio.to_thread(custom_cookies.list)}
    except OSError:
        raise HTTPException(500, '读取自定义 Cookie 索引失败，请检查应用数据目录') from None


@app.post('/api/cookies/custom/inspect')
async def inspect_custom_cookie(req: CustomCookieInspectRequest, request: Request):
    """预览解析结果与静态有效性，不落盘、不回传密钥。"""
    require_local_session_action(request)
    from core.custom_cookies import CustomCookieError, analyze_cookie_text
    try:
        info = await asyncio.to_thread(analyze_cookie_text, req.content or '', req.url or '')
    except CustomCookieError as error:
        return _custom_cookie_error(error)
    return {'ok': True,
            'cookie_count': info['cookie_count'],
            'valid_cookie_count': info['valid_cookie_count'],
            'expired_cookie_count': info['expired_cookie_count'],
            'domains': info['domains'],
            'detected_platforms': info['detected_platforms'],
            'validity_status': info['validity_status'],
            'validity_detail': info['validity_detail'],
            'has_auth_keys': info['has_auth_keys']}


@app.post('/api/cookies/custom')
async def create_custom_cookie(req: CustomCookieCreateRequest, request: Request):
    """保存一份 DPAPI 加密的自定义 Cookie 档案。"""
    require_local_session_action(request)
    from core.custom_cookies import CustomCookieError, custom_cookies
    enabled = True if req.enabled is None else req.enabled
    try:
        entry = await asyncio.to_thread(custom_cookies.add, req.name or '', req.url or '',
                                        req.content or '', enabled)
    except CustomCookieError as error:
        return _custom_cookie_error(error)
    except OSError:
        raise HTTPException(500, '保存自定义 Cookie 失败，请检查应用数据目录权限') from None
    return {'ok': True, 'cookie': entry}


@app.patch('/api/cookies/custom/{cookie_id}')
async def update_custom_cookie(cookie_id: str, req: CustomCookiePatchRequest, request: Request):
    """更新名称/目标地址/开关，或整份替换 Cookie 内容。"""
    require_local_session_action(request)
    from core.custom_cookies import CustomCookieError, custom_cookies
    try:
        entry = await asyncio.to_thread(custom_cookies.update, cookie_id, name=req.name,
                                        url=req.url, content=req.content, enabled=req.enabled)
    except CustomCookieError as error:
        return _custom_cookie_error(error)
    except OSError:
        raise HTTPException(500, '更新自定义 Cookie 失败，请检查应用数据目录权限') from None
    if req.enabled is not None or req.content is not None:
        platforms = set(entry.get('detected_platforms') or ())
        if platforms:
            for key, (_, post) in list(_image_previews.items()):
                if post.get('platform') in platforms:
                    _image_previews.pop(key, None)
    return {'ok': True, 'cookie': entry}


@app.delete('/api/cookies/custom/{cookie_id}')
async def delete_custom_cookie(cookie_id: str, request: Request):
    """删除档案并安全移除对应的加密文件。"""
    require_local_session_action(request)
    from core.custom_cookies import CustomCookieError, custom_cookies
    try:
        await asyncio.to_thread(custom_cookies.remove, cookie_id)
    except CustomCookieError as error:
        return _custom_cookie_error(error)
    except OSError:
        raise HTTPException(500, '删除自定义 Cookie 失败，请检查应用数据目录权限') from None
    return {'ok': True}


@app.post('/api/cookies/custom/{cookie_id}/verify')
async def verify_custom_cookie_endpoint(cookie_id: str, request: Request):
    """按需在线验活；失败时返回 5014/5015/5016 数字码并保留已写入的判定结果。"""
    require_local_session_action(request)
    from core.custom_cookies import (
        CustomCookieChallengeError, CustomCookieError, CustomCookieNetworkError,
        CustomCookieOnlineInvalidError, verify_custom_cookie)
    try:
        result = await asyncio.to_thread(verify_custom_cookie, cookie_id, config.proxy_url)
    except CustomCookieError as error:
        return _custom_cookie_error(error)
    except OSError:
        raise HTTPException(500, '在线校验自定义 Cookie 失败，请检查应用数据目录权限') from None
    status = result['online_status']
    body = {'ok': status == 'ONLINE_VALID', 'online_status': status,
            'detail': result['detail'], 'checked_at': result['checked_at']}
    if status in _VERIFY_ERRORS:
        error = {'ONLINE_EXPIRED': CustomCookieOnlineInvalidError,
                 'CHALLENGE_REQUIRED': CustomCookieChallengeError,
                 'NETWORK_ERROR': CustomCookieNetworkError}[status](result['detail'])
        return _custom_cookie_error(error, extra={'online_status': status,
                                                  'detail': result['detail'],
                                                  'checked_at': result['checked_at']})
    return body


@app.get("/api/bilibili/account")
async def get_bilibili_account(request: Request, verify: bool = True):
    """查询并验证当前保存的哔哩哔哩账号信息（用户名、UID、大会员等级）。"""
    require_local_session_action(request)
    from core.bilibili_account import fetch_account_info
    try:
        return await asyncio.to_thread(fetch_account_info, config.proxy_url, verify)
    except Exception as exc:
        raise HTTPException(502, f"查询哔哩哔哩账号状态失败: {exc}") from None


@app.post("/api/bilibili/login/qrcode")
async def create_bilibili_qrcode(request: Request):
    """申请哔哩哔哩原生扫码登录二维码与轮询密钥。"""
    require_local_session_action(request)
    from core.bilibili_account import generate_qrcode
    try:
        return await asyncio.to_thread(generate_qrcode, config.proxy_url)
    except Exception as exc:
        raise HTTPException(502, f"获取哔哩哔哩二维码失败: {exc}") from None


@app.get("/api/bilibili/login/qrcode/poll")
async def poll_bilibili_qrcode(qrcodeKey: str, request: Request):
    """轮询哔哩哔哩扫码确认状态，登录成功后自动提取凭据并加密保存。"""
    require_local_session_action(request)
    from core.bilibili_account import poll_qrcode
    try:
        return await asyncio.to_thread(poll_qrcode, qrcodeKey, config.proxy_url)
    except ValueError as exc:
        raise HTTPException(400, str(exc)) from None
    except Exception as exc:
        raise HTTPException(502, f"轮询哔哩哔哩扫码状态失败: {exc}") from None


@app.post("/api/bilibili/logout")
async def logout_bilibili(request: Request):
    """注销哔哩哔哩官网会话并清除本地加密 Cookie 与登录态。"""
    require_local_session_action(request)
    from core.bilibili_account import logout
    try:
        return await asyncio.to_thread(logout, config.proxy_url)
    except Exception as exc:
        raise HTTPException(500, f"退出哔哩哔哩登录失败: {exc}") from None


@app.get("/api/platforms")
async def get_platform_catalog():
    from engine.service_features import extractor_catalog, VERSION
    return {"version": VERSION, "extractors": await asyncio.to_thread(extractor_catalog)}


def _has_active_downloads_or_batches() -> bool:
    active_statuses = (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING, TaskStatus.WAITING_FOR_AUTH)
    if any(t.status in active_statuses for t in list(task_manager.tasks.values())):
        return True
    return bool(batch_manager.workers)


@app.get("/api/updates")
async def get_application_update(target: str = "web", current_version: Optional[str] = None, force: bool = False):
    from engine.service_features import check_update
    clean_target = "winui" if str(target or "").strip().lower() == "winui" else "web"
    try:
        return await asyncio.to_thread(
            check_update,
            target=clean_target,
            current_version=current_version,
            proxy_url=config.proxy_url,
            force=bool(force),
        )
    except Exception:
        raise HTTPException(status_code=503, detail="暂时无法检查应用更新")


@app.get("/api/engine/diagnostics")
async def engine_diagnostics():
    import platform
    from engine.engine_override import get_installed_package_version, get_override_status, resolve_deno_path
    from engine.ffmpeg_helper import get_ffmpeg_path
    from engine.gpu_accel import get_gpu_status
    override = get_override_status()
    return {"python": platform.python_version(), "ytDlp": get_installed_package_version("yt-dlp"),
            "ejs": get_installed_package_version("yt-dlp-ejs"), "ffmpegAvailable": bool(get_ffmpeg_path()),
            "denoAvailable": resolve_deno_path(CURRENT_DIR) is not None,
            "engineOverrideVersion": override["activeVersion"],
            "engineOverrideStatus": override["activeStatus"],
            "stagedEngineVersion": override["stagedVersion"],
            "engineUpdateChannel": getattr(config, "engine_update_channel", "stable"),
            "primaryParser": getattr(config, "primary_parser", "smart"),
            "engineUpdateHint": dict(_last_engine_update_hint),
            "gpu": await asyncio.to_thread(get_gpu_status)}


@app.get("/api/engine/updates")
async def get_engine_updates(force: bool = False, channel: Optional[str] = None):
    from engine.engine_updater import check_engine_updates
    target_channel = (channel or config.engine_update_channel or "stable").strip().lower()
    if target_channel not in ("stable", "nightly"):
        raise HTTPException(400, "引擎更新通道参数无效")
    try:
        return await asyncio.to_thread(
            check_engine_updates,
            proxy_url=config.proxy_url,
            force=bool(force),
            has_active_tasks=_has_active_downloads_or_batches(),
            channel=target_channel,
        )
    except Exception as exc:
        raise HTTPException(status_code=503, detail=f"暂时无法检查下载引擎更新: {exc}")


@app.post("/api/engine/updates/apply")
async def apply_engine_updates(request: Request, channel: Optional[str] = None):
    require_local_session_action(request)
    from engine.engine_updater import apply_engine_update
    target_channel = (channel or config.engine_update_channel or "stable").strip().lower()
    if target_channel not in ("stable", "nightly"):
        raise HTTPException(400, "引擎更新通道参数无效")
    try:
        return await asyncio.to_thread(
            apply_engine_update,
            proxy_url=config.proxy_url,
            check_active_fn=_has_active_downloads_or_batches,
            channel=target_channel,
        )
    except Exception as exc:
        raise HTTPException(status_code=500, detail=f"下载引擎更新失败: {exc}")


@app.post("/api/engine/updates/rollback")
async def rollback_engine_updates(request: Request):
    require_local_session_action(request)
    from engine.engine_updater import rollback_engine_override
    return await asyncio.to_thread(rollback_engine_override)


class BrowserAssistRequest(BaseModel):
    url: str


# === Omni Download Rules 自定义规则系统 API ===

class RuleSettingsUpdateRequest(BaseModel):
    rulesSystemEnabled: Optional[bool] = None
    backgroundDownloadEnabled: Optional[bool] = None
    clipboardWatchEnabled: Optional[bool] = None
    clipboardPaused: Optional[bool] = None
    clipboardDebounceMs: Optional[int] = None
    clipboardDedupWindowSec: Optional[int] = None
    clipboardShowTrayNotice: Optional[bool] = None
    quickDownloadMultiPolicy: Optional[str] = None


class RuleJsonPayloadRequest(BaseModel):
    jsonText: str
    defaultCategory: Optional[str] = None


class RuleReorderRequest(BaseModel):
    orderedIds: List[str]


class RuleTestPreviewRequest(BaseModel):
    url: str
    trigger: Literal["manual", "collection", "batch", "clipboard", "background"] = "manual"
    ruleId: str = ""


class RuleExecuteRequest(BaseModel):
    text: str
    trigger: Literal["manual", "collection", "batch", "clipboard", "background"] = "manual"
    ruleMode: Literal["auto", "specific", "bypass"] = "auto"
    ruleId: str = ""
    clientSource: str = ""


@app.get("/api/rules/overview")
async def get_rules_overview():
    from core.rules import RULE_SCHEMA_DOCS, rule_store
    return {
        "settings": rule_store.get_settings().model_dump(by_alias=True),
        "rules": [r.model_dump(by_alias=True, mode="json") for r in rule_store.list_rules()],
        "pendingConfirmations": [
            {k: v for k, v in item.items() if k != "plannedTasks"} | {"plannedCount": len(item.get("plannedTasks") or [])}
            for item in rule_store.list_pending_confirmations()
        ],
        "dedupSummary": {"totalCount": rule_store.list_dedup_entries(limit=1)["totalCount"]},
        "schemaDocs": RULE_SCHEMA_DOCS,
    }


@app.get("/api/rules")
async def list_download_rules():
    from core.rules import rule_store
    return [r.model_dump(by_alias=True, mode="json") for r in rule_store.list_rules()]


@app.post("/api/rules")
async def create_or_save_rule(request: Request):
    require_local_session_action(request)
    from core.rules import DownloadRule, rule_store
    from core.rules.schema import contains_sensitive_data
    body = await request.json()
    if contains_sensitive_data(body):
        raise HTTPException(400, "规则禁止包含 Cookie、Token 或命令注入表达式")
    try:
        rule = DownloadRule.model_validate(body)
        saved = rule_store.upsert_rule(rule)
        await task_manager.broadcast_event({"type": "rules_updated"})
        return {"status": "success", "rule": saved.model_dump(by_alias=True, mode="json")}
    except Exception as exc:
        raise HTTPException(400, str(exc)) from None


@app.put("/api/rules/{rule_id}")
async def update_download_rule(rule_id: str, request: Request):
    require_local_session_action(request)
    from core.rules import DownloadRule, rule_store
    from core.rules.schema import contains_sensitive_data
    body = await request.json()
    if contains_sensitive_data(body):
        raise HTTPException(400, "规则禁止包含 Cookie、Token 或命令注入表达式")
    if isinstance(body, dict):
        body["id"] = rule_id
    try:
        rule = DownloadRule.model_validate(body)
        saved = rule_store.upsert_rule(rule)
        await task_manager.broadcast_event({"type": "rules_updated"})
        return {"status": "success", "rule": saved.model_dump(by_alias=True, mode="json")}
    except Exception as exc:
        raise HTTPException(400, str(exc)) from None


@app.post("/api/rules/{rule_id}/duplicate")
async def duplicate_download_rule(rule_id: str, request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    cloned = rule_store.duplicate_rule(rule_id)
    if cloned is None:
        raise HTTPException(404, "规则不存在")
    await task_manager.broadcast_event({"type": "rules_updated"})
    return {"status": "success", "rule": cloned.model_dump(by_alias=True, mode="json")}


@app.delete("/api/rules/{rule_id}")
async def delete_download_rule(rule_id: str, request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    if not rule_store.delete_rule(rule_id):
        raise HTTPException(404, "规则不存在")
    await task_manager.broadcast_event({"type": "rules_updated"})
    return {"status": "success"}


@app.post("/api/rules/reorder")
async def reorder_download_rules(req: RuleReorderRequest, request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    rules = rule_store.reorder_rules(req.orderedIds)
    await task_manager.broadcast_event({"type": "rules_updated"})
    return {"status": "success", "rules": [r.model_dump(by_alias=True, mode="json") for r in rules]}


@app.post("/api/rules/settings")
async def update_rule_settings(req: RuleSettingsUpdateRequest, request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    updated = rule_store.update_settings(req.model_dump(exclude_none=True))
    await task_manager.broadcast_event({"type": "rules_updated"})
    return {"status": "success", "settings": updated.model_dump(by_alias=True)}


@app.post("/api/rules/validate")
async def validate_rule_json_endpoint(req: RuleJsonPayloadRequest):
    from core.rules import parse_and_validate_rule_json
    try:
        rules, warnings = parse_and_validate_rule_json(req.jsonText, default_category=req.defaultCategory)
        return {
            "valid": True,
            "count": len(rules),
            "warnings": warnings,
            "rules": [r.model_dump(by_alias=True, mode="json") for r in rules],
        }
    except ValueError as exc:
        return {"valid": False, "error": str(exc), "count": 0, "warnings": [], "rules": []}


@app.post("/api/rules/import")
async def import_rules_bundle(req: RuleJsonPayloadRequest, request: Request):
    require_local_session_action(request)
    from core.rules import apply_external_import_safety_guard, parse_and_validate_rule_json, rule_store
    try:
        raw_rules, parse_warnings = parse_and_validate_rule_json(req.jsonText, default_category=req.defaultCategory)
        safe_rules, safety_notes = apply_external_import_safety_guard(raw_rules)
        imported = [rule_store.upsert_rule(r).model_dump(by_alias=True, mode="json") for r in safe_rules]
        await task_manager.broadcast_event({"type": "rules_updated"})
        return {
            "status": "success",
            "importedCount": len(imported),
            "rules": imported,
            "warnings": parse_warnings + safety_notes,
        }
    except ValueError as exc:
        raise HTTPException(400, str(exc)) from None


@app.get("/api/rules/export")
async def export_rules_bundle_endpoint(ruleId: str = "", category: str = ""):
    from core.rules import rule_store
    ids = [x.strip() for x in ruleId.split(",") if x.strip()] if ruleId else None
    bundle = rule_store.export_bundle(ids, category=category or None)
    return bundle


@app.post("/api/rules/test")
async def test_rule_preview(req: RuleTestPreviewRequest):
    from core.rules import RuleTrigger, rule_engine
    active_ids = {
        tid for tid, t in task_manager.tasks.items()
        if t.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)
    }
    trigger_enum = RuleTrigger(req.trigger)
    result = await rule_engine.evaluate_url(
        req.url,
        trigger=trigger_enum,
        analyze_media_fn=lambda target: analyze_media(AnalyzeRequest(url=target)),
        rule_id=req.ruleId,
        rule_mode="specific" if req.ruleId else "auto",
        active_task_ids=active_ids,
        dry_run=True,
        record_audit=False,
    )
    sanitized = {k: v for k, v in result.items() if k not in ("parsed", "ruleObj")}
    return sanitized


@app.post("/api/rules/execute")
async def execute_rules_for_input(req: RuleExecuteRequest, request: Request):
    """
    统一供首页普通下载、合集快速应用及后台剪贴板事件调用：
    支持单条分享文本或多条链接自动提取，命中启用规则后按执行策略完成入队/仅解析/待确认/忽略。
    """
    require_local_session_action(request)
    from core.batch_manager import links as extract_all_links
    from core.rules import RuleTrigger, rule_engine, rule_store

    settings = rule_store.get_settings()
    trigger_enum = RuleTrigger(req.trigger)
    if req.ruleMode == "bypass" or not settings.rules_system_enabled:
        return {"matched": False, "bypassed": True, "results": []}

    raw_text = (req.text or "").strip()
    if not raw_text:
        return {"matched": False, "results": []}

    background = trigger_enum == RuleTrigger.BACKGROUND

    def watching():
        policy = rule_store.get_settings()
        return policy.rules_system_enabled and policy.background_download_enabled and not policy.clipboard_paused

    if background and (not watching() or req.ruleMode != "auto" or req.ruleId):
        return {"matched": False, "bypassed": True, "results": []}
    if req.trigger in ("clipboard", "background"):
        try:
            urls = extract_all_links(raw_text)[:15]
            if background:
                from engine.platforms import normalize
                urls = [normalize(link) for link in urls]
        except ValueError:
            urls = []
        if not urls:
            # 剪贴板仅提取链接，不含任何支持 URL 时绝不写日志也不报错
            return {"matched": False, "results": []}
    else:
        single = UrlSniffer.extract_url(raw_text)
        urls = [single] if single else ([raw_text] if re.fullmatch(r"(?i)BV[a-z0-9]{10}", raw_text) else [])
        if not urls:
            raise HTTPException(400, "未识别到有效链接")

    results: List[Dict[str, Any]] = []
    any_matched = False
    auth_blocked = False
    active_ids = {
        tid for tid, t in task_manager.tasks.items()
        if t.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)
    }

    for url in urls:
        if background and not watching():
            break
        plan = await rule_engine.evaluate_url(
            url,
            trigger=trigger_enum,
            analyze_media_fn=lambda target: analyze_media(AnalyzeRequest(url=target)),
            rule_id=req.ruleId,
            rule_mode=req.ruleMode,
            active_task_ids=active_ids,
            dry_run=False,
            record_audit=True,
            fallback_options={"clientSource": req.clientSource or req.trigger},
        )
        if background and not watching():
            break
        if not plan.get("matched"):
            results.append({"url": url, "matched": False, "reason": plan.get("reason", "")})
            continue

        any_matched = True
        matched_rule = plan.get("matchedRule") or {}
        r_id = str(matched_rule.get("id") or "")
        r_name = str(matched_rule.get("name") or "")
        ctx = plan.get("context") or {}

        if plan.get("error"):
            is_auth = bool(plan.get("blockedByAuthOrSource"))
            if is_auth:
                auth_blocked = True
                await task_manager.broadcast_event({
                    "type": "rule_auth_required",
                    "url": url,
                    "ruleName": r_name,
                    "errorCode": plan.get("errorCode", ""),
                    "detail": plan["error"],
                })
            results.append({
                "url": url,
                "matched": True,
                "ruleId": r_id,
                "ruleName": r_name,
                "status": plan.get("status", "failed"),
                "error": plan["error"],
                "errorCode": plan.get("errorCode", ""),
                "blockedByAuthOrSource": is_auth,
            })
            if auth_blocked:
                # 遇到登录/验证或媒体源不可用，立即停止当前批次后续自动化触发并提示用户
                break
            continue

        action = str(plan.get("action") or "")
        if action == "ignore":
            rule_store.append_audit(
                trigger=req.trigger, url=url, platform=str(ctx.get("platform") or ""),
                title=str(ctx.get("title") or ""), rule_id=r_id, rule_name=r_name,
                status="ignored", reason=f"规则「{r_name}」策略为忽略",
            )
            results.append({"url": url, "matched": True, "ruleId": r_id, "ruleName": r_name, "action": "ignore", "status": "ignored"})
            continue

        if action == "parse_only":
            rule_store.append_audit(
                trigger=req.trigger, url=url, platform=str(ctx.get("platform") or ""),
                title=str(ctx.get("title") or ""), rule_id=r_id, rule_name=r_name,
                status="parse_only", reason=f"已按规则「{r_name}」完成仅解析", warnings=plan.get("warnings") or [],
            )
            parsed = plan.get("parsed") or {}
            serialized_data = parsed.get("data").model_dump(by_alias=True) if hasattr(parsed.get("data"), "model_dump") else parsed.get("data")
            results.append({
                "url": url, "matched": True, "ruleId": r_id, "ruleName": r_name,
                "action": "parse_only", "status": "parse_only",
                "parsedKind": parsed.get("kind", "video"),
                "parsedData": serialized_data,
                "warnings": plan.get("warnings") or [],
            })
            continue

        planned = plan.get("plannedTasks") or []
        if not planned:
            skipped_cnt = len(plan.get("skippedItems") or []) + len(plan.get("dedupSkipped") or [])
            rule_store.append_audit(
                trigger=req.trigger, url=url, platform=str(ctx.get("platform") or ""),
                title=str(ctx.get("title") or ""), rule_id=r_id, rule_name=r_name,
                status=str(plan.get("status") or "dedup_skipped"),
                reason=f"命中去重或筛选已全部跳过（{skipped_cnt} 项）",
                warnings=plan.get("warnings") or [], skipped_count=skipped_cnt,
            )
            results.append({
                "url": url, "matched": True, "ruleId": r_id, "ruleName": r_name,
                "status": str(plan.get("status") or "dedup_skipped"),
                "skippedCount": skipped_cnt,
                "warnings": plan.get("warnings") or [],
            })
            continue

        if action == "confirm":
            pending = rule_store.add_pending_confirmation({
                "trigger": req.trigger,
                "url": url,
                "platform": str(ctx.get("platform") or ""),
                "title": str(ctx.get("title") or ""),
                "ruleId": r_id,
                "ruleName": r_name,
                "qualitySummary": plan.get("qualitySummary", ""),
                "warnings": plan.get("warnings") or [],
                "plannedTasks": planned,
                "skippedItems": plan.get("skippedItems") or [],
                "dedupSkipped": plan.get("dedupSkipped") or [],
            })
            await task_manager.broadcast_event({
                "type": "rule_confirm_required",
                "confirmation": {k: v for k, v in pending.items() if k != "plannedTasks"} | {"plannedCount": len(planned)},
            })
            rule_store.append_audit(
                trigger=req.trigger, url=url, platform=str(ctx.get("platform") or ""),
                title=str(ctx.get("title") or ""), rule_id=r_id, rule_name=r_name,
                status="confirm_required", reason=f"等待用户确认下载（{len(planned)} 项）",
                warnings=plan.get("warnings") or [], planned_count=len(planned),
            )
            results.append({
                "url": url, "matched": True, "ruleId": r_id, "ruleName": r_name,
                "action": "confirm", "status": "confirm_required",
                "confirmId": pending["confirmId"],
                "plannedCount": len(planned),
                "title": str(ctx.get("title") or ""),
                "warnings": plan.get("warnings") or [],
            })
            continue

        created_ids = await _commit_rule_plan_tasks(
            plan, trigger=req.trigger, url=url, rule_id=r_id, rule_name=r_name
        )
        results.append({
            "url": url, "matched": True, "ruleId": r_id, "ruleName": r_name,
            "action": "auto_download", "status": "queued",
            "taskIds": created_ids, "plannedCount": len(created_ids),
            "title": str(ctx.get("title") or ""),
            "qualitySummary": plan.get("qualitySummary", ""),
            "warnings": plan.get("warnings") or [],
        })

    return {
        "matched": any_matched,
        "authBlocked": auth_blocked,
        "results": results,
    }


@app.post("/api/rules/pending/{confirm_id}/approve")
async def approve_pending_rule_download(confirm_id: str, request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    item = rule_store.pop_pending_confirmation(confirm_id)
    if not item:
        raise HTTPException(404, "待确认记录不存在或已处理")
    plan = {
        "plannedTasks": item.get("plannedTasks") or [],
        "context": {"platform": item.get("platform", ""), "title": item.get("title", "")},
        "warnings": item.get("warnings") or [],
        "skippedItems": item.get("skippedItems") or [],
        "dedupSkipped": item.get("dedupSkipped") or [],
    }
    ids = await _commit_rule_plan_tasks(
        plan,
        trigger=str(item.get("trigger") or "manual"),
        url=str(item.get("url") or ""),
        rule_id=str(item.get("ruleId") or ""),
        rule_name=str(item.get("ruleName") or ""),
    )
    return {"status": "success", "taskIds": ids, "count": len(ids)}


@app.post("/api/rules/pending/{confirm_id}/dismiss")
async def dismiss_pending_rule_download(confirm_id: str, request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    item = rule_store.pop_pending_confirmation(confirm_id)
    if not item:
        raise HTTPException(404, "待确认记录不存在或已处理")
    rule_store.append_audit(
        trigger=str(item.get("trigger") or "manual"),
        url=str(item.get("url") or ""),
        platform=str(item.get("platform") or ""),
        title=str(item.get("title") or ""),
        rule_id=str(item.get("ruleId") or ""),
        rule_name=str(item.get("ruleName") or ""),
        status="ignored",
        reason="用户取消确认入队",
    )
    return {"status": "success"}


@app.get("/api/rules/audit")
async def get_rule_audit_logs(limit: int = 100):
    from core.rules import rule_store
    return {"items": rule_store.list_audit_logs(limit=max(1, min(limit, 300)))}


@app.post("/api/rules/audit/clear")
async def clear_rule_audit_logs(request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    cleared = rule_store.clear_audit_logs()
    return {"status": "success", "cleared": cleared}


@app.get("/api/rules/dedup")
async def get_rule_dedup_index(limit: int = 100):
    from core.rules import rule_store
    return rule_store.list_dedup_entries(limit=max(1, min(limit, 300)))


@app.post("/api/rules/dedup/clear")
async def clear_rule_dedup_index(request: Request):
    require_local_session_action(request)
    from core.rules import rule_store
    cleared = rule_store.clear_dedup_index()
    return {"status": "success", "cleared": cleared}


# === Omni Naming Rules 独立命名规则 API ===

class NamingDefaultUpdateRequest(BaseModel):
    namingRulesEnabled: Optional[bool] = None
    defaultNaming: Optional[Dict[str, Any]] = None


class NamingJsonPayloadRequest(BaseModel):
    jsonText: str


class NamingPreviewRequest(BaseModel):
    title: str = "4K HDR 演示视频"
    author: str = "极客UP"
    url: str = "https://www.bilibili.com/video/BV1xx411c7mD?p=2"
    platform: str = "哔哩哔哩"
    mediaId: str = "BV1xx411c7mD"
    downloadType: str = "VIDEO_WITH_AUDIO"
    collectionTitle: str = ""
    episodeIndex: int = 0
    episodeTotal: int = 0
    resolutionLabel: str = "2160p"
    codec: str = "AV1"
    ext: str = "mp4"
    durationSec: int = 185
    isCollection: Optional[bool] = None
    draftRuleJson: str = ""


@app.get("/api/naming/overview")
async def get_naming_overview():
    from core.naming import naming_store
    return naming_store.overview_payload()


@app.post("/api/naming/default")
async def update_naming_default(req: NamingDefaultUpdateRequest, request: Request):
    require_local_session_action(request)
    from core.naming import DefaultNamingConfig, naming_store
    try:
        default_cfg = DefaultNamingConfig.model_validate(req.defaultNaming) if req.defaultNaming is not None else None
        settings, cfg = naming_store.update_default_and_settings(
            default_naming=default_cfg,
            naming_rules_enabled=req.namingRulesEnabled,
        )
        await task_manager.broadcast_event({"type": "naming_updated"})
        return {
            "status": "success",
            "settings": settings.model_dump(by_alias=True, mode="json"),
            "defaultNaming": cfg.model_dump(by_alias=True, mode="json"),
        }
    except Exception as exc:
        raise HTTPException(400, str(exc)) from None


@app.post("/api/naming/rules/validate")
async def validate_naming_rule_json(req: NamingJsonPayloadRequest):
    from core.naming import parse_and_validate_naming_json
    try:
        rules, warnings = parse_and_validate_naming_json(req.jsonText)
        return {
            "valid": True,
            "count": len(rules),
            "warnings": warnings,
            "rules": [r.model_dump(by_alias=True, mode="json") for r in rules],
        }
    except ValueError as exc:
        return {"valid": False, "error": str(exc), "count": 0, "warnings": [], "rules": []}


@app.post("/api/naming/rules/import")
async def import_naming_rules(req: NamingJsonPayloadRequest, request: Request):
    require_local_session_action(request)
    from core.naming import naming_store, parse_and_validate_naming_json
    try:
        rules, warnings = parse_and_validate_naming_json(req.jsonText)
        imported = [naming_store.upsert_rule(r).model_dump(by_alias=True, mode="json") for r in rules]
        await task_manager.broadcast_event({"type": "naming_updated"})
        return {"status": "success", "importedCount": len(imported), "rules": imported, "warnings": warnings}
    except ValueError as exc:
        raise HTTPException(400, str(exc)) from None


@app.put("/api/naming/rules/{rule_id}")
async def update_naming_rule(rule_id: str, request: Request):
    require_local_session_action(request)
    from core.naming import NamingRule, naming_store
    from core.rules.schema import contains_sensitive_data
    body = await request.json()
    if contains_sensitive_data(body):
        raise HTTPException(400, "命名规则禁止包含 Cookie、Token 或命令注入片段")
    if isinstance(body, dict):
        body["id"] = rule_id
    try:
        rule = NamingRule.model_validate(body)
        saved = naming_store.upsert_rule(rule)
        await task_manager.broadcast_event({"type": "naming_updated"})
        return {"status": "success", "rule": saved.model_dump(by_alias=True, mode="json")}
    except Exception as exc:
        raise HTTPException(400, str(exc)) from None


@app.delete("/api/naming/rules/{rule_id}")
async def delete_naming_rule(rule_id: str, request: Request):
    require_local_session_action(request)
    from core.naming import naming_store
    if not naming_store.delete_rule(rule_id):
        raise HTTPException(404, "命名规则不存在")
    await task_manager.broadcast_event({"type": "naming_updated"})
    return {"status": "success"}


@app.post("/api/naming/preview")
async def preview_naming(req: NamingPreviewRequest):
    from core.naming import naming_engine, parse_and_validate_naming_json
    try:
        candidate = None
        if req.draftRuleJson.strip():
            parsed, _ = parse_and_validate_naming_json(req.draftRuleJson)
            candidate = parsed[0]
        return naming_engine.resolve(
            title=req.title,
            author=req.author,
            url=req.url,
            platform=req.platform,
            media_id=req.mediaId,
            download_type=req.downloadType,
            collection_title=req.collectionTitle,
            episode_index=req.episodeIndex,
            episode_total=req.episodeTotal,
            resolution_label=req.resolutionLabel,
            codec=req.codec,
            ext=req.ext,
            duration_sec=req.durationSec,
            is_collection=req.isCollection,
            system_fallback=req.title or "media",
            consume_counter=False,
            candidate_rule=candidate,
        )
    except ValueError as exc:
        raise HTTPException(400, str(exc)) from None


@app.post("/api/naming/counters/reset")
async def reset_naming_counters(request: Request):
    require_local_session_action(request)
    from core.naming import naming_store
    try:
        body = await request.json()
        prefix = str(body.get("prefix") or "") if isinstance(body, dict) else ""
    except Exception:
        prefix = ""
    cleared = naming_store.reset_counters(prefix=prefix)
    await task_manager.broadcast_event({"type": "naming_updated"})
    return {"status": "success", "cleared": cleared}


@app.post('/api/browser-assist/open')
async def open_assist(req: BrowserAssistRequest, request: Request):
    require_local_session_action(request)
    from engine.auto_browser_crawler import crawl_video_metadata
    from engine.platforms import platform
    from engine.media_errors import sanitize
    clean_url = UrlSniffer.extract_url(req.url) or req.url.strip()
    try:
        meta = await asyncio.to_thread(crawl_video_metadata, clean_url, platform(clean_url))
        return {"opened": False, "autoCrawled": True, "metadata": meta.model_dump(by_alias=True)}
    except Exception as exc:
        raise HTTPException(400, sanitize(exc))


@app.get('/api/browser-assist/candidates')
async def assist_candidates(request: Request):
    require_local_session_action(request)
    from engine.browser_assist import browser_assist
    try: return await asyncio.to_thread(browser_assist.candidates)
    except (RuntimeError, ValueError) as exc: raise HTTPException(400, str(exc))


@app.post('/api/browser-assist/images')
async def assist_images(request: Request):
    require_local_session_action(request)
    from engine.browser_assist import browser_assist
    from engine.media_errors import sanitize
    try: return publish_image_preview(await asyncio.to_thread(browser_assist.images))
    except Exception as exc: raise HTTPException(400, sanitize(exc))


class ProxyTestRequest(BaseModel):
    proxyUrl: Optional[str] = Field(None, alias="proxyUrl")
    model_config = {"populate_by_name": True}


class LocalGifRequest(BaseModel):
    sourcePath: str = Field(..., alias="sourcePath")
    outputDir: str = Field("", alias="outputDir")
    maxDuration: int = Field(15, ge=0, le=120, alias="maxDuration")
    fps: int = Field(15, ge=5, le=30, alias="fps")
    maxWidth: int = Field(480, ge=160, le=1920, alias="maxWidth")
    model_config = {"populate_by_name": True}


class LocalGifToMp4Request(BaseModel):
    sourcePath: str = Field(..., alias="sourcePath")
    outputDir: str = Field("", alias="outputDir")
    model_config = {"populate_by_name": True}


@app.post('/api/network/proxy-test')
async def proxy_connectivity_test(req: ProxyTestRequest, request: Request):
    """One-shot proxy reachability test. Never modifies saved settings or sends cookies."""
    require_local_session_action(request)
    from engine.proxy_test import test_proxy, ProxyConfigError
    target = config.proxy_url if req.proxyUrl is None else req.proxyUrl
    try:
        return await test_proxy(target)
    except ProxyConfigError as error:
        raise HTTPException(400, f'[PROXY_INVALID] {error}') from None


@app.post('/api/local/video-to-gif')
async def local_video_to_gif(req: LocalGifRequest, request: Request):
    require_local_session_action(request)
    from engine.local_gif import convert_local_video_to_gif, LocalGifError
    cancel_event = asyncio.Event()

    async def watch_disconnect():
        try:
            while not cancel_event.is_set():
                if await request.is_disconnected():
                    cancel_event.set()
                    return
                await asyncio.sleep(0.25)
        except Exception:
            pass

    watcher = asyncio.create_task(watch_disconnect())
    try:
        return await convert_local_video_to_gif(
            req.sourcePath, output_dir=req.outputDir, max_duration=req.maxDuration,
            fps=req.fps, max_width=req.maxWidth,
            cancel_event=cancel_event)
    except LocalGifError as error:
        raise HTTPException(400, str(error)) from None
    finally:
        cancel_event.set()
        watcher.cancel()
        try:
            await watcher
        except (asyncio.CancelledError, Exception):
            pass


@app.post('/api/local/gif-to-mp4')
async def local_gif_to_mp4(req: LocalGifToMp4Request, request: Request):
    """将本地 GIF 动图真编码转换为 H.264 MP4 视频。"""
    require_local_session_action(request)
    from engine.local_gif import convert_local_gif_to_mp4, LocalGifError
    cancel_event = asyncio.Event()

    async def watch_disconnect():
        try:
            while not cancel_event.is_set():
                if await request.is_disconnected():
                    cancel_event.set()
                    return
                await asyncio.sleep(0.25)
        except Exception:
            pass

    watcher = asyncio.create_task(watch_disconnect())
    try:
        return await convert_local_gif_to_mp4(
            req.sourcePath, output_dir=req.outputDir, cancel_event=cancel_event)
    except LocalGifError as error:
        raise HTTPException(400, str(error)) from None
    finally:
        cancel_event.set()
        watcher.cancel()
        try:
            await watcher
        except (asyncio.CancelledError, Exception):
            pass


class ProfileGuardAckRequest(BaseModel):
    warningId: str = ""


@app.post('/api/profiles/parse')
async def profile_parse(req: ProfileParseRequest, request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    from core.profile_models import ProfileError
    try:
        return await profile_service.create_job(req)
    except ProfileError as error:
        raise HTTPException(400, str(error)) from None


@app.get('/api/profiles/jobs')
async def profile_jobs():
    from engine.profile_service import profile_service
    return profile_service.list_jobs()


@app.get('/api/profiles/jobs/{job_id}')
async def profile_job(job_id: str):
    from engine.profile_service import profile_service
    job = profile_service.get_job(job_id)
    if job is None:
        raise HTTPException(404, '解析任务不存在')
    return job


@app.post('/api/profiles/jobs/{job_id}/cancel')
async def profile_cancel(job_id: str, request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    try:
        return await profile_service.cancel_job(job_id)
    except KeyError:
        raise HTTPException(404, '解析任务不存在') from None


@app.post('/api/profiles/jobs/{job_id}/resume')
async def profile_resume(job_id: str, request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    try:
        return await profile_service.resume_job(job_id)
    except KeyError:
        raise HTTPException(404, '解析任务不存在') from None


@app.delete('/api/profiles/jobs/{job_id}')
async def profile_delete(job_id: str, request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    if not await profile_service.delete_job(job_id):
        raise HTTPException(404, '解析任务不存在')
    return {'status': 'success', 'deleted': True, 'id': job_id}


@app.post('/api/profiles/jobs/clear')
async def profile_clear(request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    return {'status': 'success', 'cleared': await profile_service.clear_jobs()}


@app.post('/api/profiles/jobs/{job_id}/tasks')
async def profile_tasks(job_id: str, req: ProfileDownloadRequest, request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    from core.profile_models import ProfileError
    try:
        return await profile_service.create_download_tasks(job_id, req)
    except KeyError:
        raise HTTPException(404, '解析任务不存在') from None
    except ProfileError as error:
        raise HTTPException(400, str(error)) from None


@app.get('/api/profiles/guards')
async def profile_guards():
    from engine.profile_service import profile_service
    return profile_service.guard_statuses()


@app.post('/api/profiles/guards/{platform}/acknowledge')
async def profile_guard_ack(platform: str, req: ProfileGuardAckRequest, request: Request):
    require_local_session_action(request)
    from engine.profile_service import profile_service
    result = profile_service.acknowledge_guard(platform, req.warningId)
    try:
        await task_manager.broadcast_event({'type': 'profile_guard', 'guard': result})
    except Exception:
        pass
    return result


# ==================== 统一核心服务与三层插件管理 API ====================
class CoreSpecSaveRequest(BaseModel):
    data: Dict[str, Any]


class PluginPatchRequest(BaseModel):
    enabled: Optional[bool] = None
    priority: Optional[int] = None
    config: Optional[Dict[str, Any]] = None
    authorized: Optional[bool] = None
    trustLevel: Optional[str] = None


class PluginTestRequest(BaseModel):
    url: str
    capability: str = "extractVideo"


@app.get('/api/core/info')
async def core_service_info():
    from core.core_service import get_core_service
    return await asyncio.to_thread(get_core_service().info)


@app.get('/api/core/specs')
async def core_list_specs():
    from core.core_service import get_core_service
    specs = await asyncio.to_thread(get_core_service().list_specs)
    return {'specs': specs}


@app.get('/api/core/specs/{spec_id}')
async def core_get_spec(spec_id: str):
    from core.core_service import get_core_service
    try:
        return await asyncio.to_thread(get_core_service().get_spec, spec_id)
    except KeyError:
        raise HTTPException(404, f'核心规范不存在: {spec_id}') from None


@app.put('/api/core/specs/{spec_id}')
async def core_save_spec(spec_id: str, req: CoreSpecSaveRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        result = await asyncio.to_thread(get_core_service().save_spec, spec_id, req.data)
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None
    except KeyError:
        raise HTTPException(404, f'核心规范不存在: {spec_id}') from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'reason': f'spec:{spec_id}'})
    except Exception:
        pass
    return result


@app.post('/api/core/specs/{spec_id}/reset')
async def core_reset_spec(spec_id: str, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        result = await asyncio.to_thread(get_core_service().reset_spec, spec_id)
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'reason': f'spec_reset:{spec_id}'})
    except Exception:
        pass
    return result


@app.get('/api/plugins')
async def list_core_plugins(include_script: bool = False):
    from core.core_service import get_core_service
    return await asyncio.to_thread(get_core_service().list_plugins, include_script=include_script)


@app.get('/api/plugins/{plugin_id}')
async def get_core_plugin(plugin_id: str):
    from core.core_service import get_core_service
    try:
        return await asyncio.to_thread(get_core_plugin_safe, get_core_service(), plugin_id)
    except KeyError:
        raise HTTPException(404, f'插件不存在: {plugin_id}') from None


def get_core_plugin_safe(core_svc, plugin_id: str):
    return core_svc.get_plugin(plugin_id)


@app.post('/api/plugins')
async def create_or_import_plugin(payload: Dict[str, Any], request: Request, source: str = 'local_edit'):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    eff_source = 'import' if str(source or '').strip().lower() == 'import' else 'local_edit'
    try:
        item = await asyncio.to_thread(
            get_core_service().upsert_plugin,
            payload,
            create_only=False,
            source=eff_source,
        )
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'pluginId': item['id']})
    except Exception:
        pass
    return item


@app.post('/api/plugins/import')
async def import_core_plugin(payload: Dict[str, Any], request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        item = await asyncio.to_thread(get_core_service().import_plugin, payload)
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'pluginId': item['id']})
    except Exception:
        pass
    return item


@app.put('/api/plugins/{plugin_id}')
async def update_core_plugin(plugin_id: str, payload: Dict[str, Any], request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    merged = dict(payload)
    merged['id'] = plugin_id
    try:
        item = await asyncio.to_thread(get_core_service().upsert_plugin, merged, create_only=False)
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'pluginId': item['id']})
    except Exception:
        pass
    return item


@app.patch('/api/plugins/{plugin_id}')
async def patch_core_plugin(plugin_id: str, req: PluginPatchRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        item = await asyncio.to_thread(
            get_core_service().patch_plugin,
            plugin_id,
            enabled=req.enabled,
            priority=req.priority,
            config=req.config,
            authorized=req.authorized,
            trust_level=req.trustLevel,
        )
    except KeyError:
        raise HTTPException(404, f'插件或内置解析器不存在: {plugin_id}') from None
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'pluginId': plugin_id})
    except Exception:
        pass
    return item


@app.delete('/api/plugins/{plugin_id}')
async def delete_core_plugin(plugin_id: str, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    try:
        res = await asyncio.to_thread(get_core_service().delete_plugin, plugin_id)
    except KeyError:
        raise HTTPException(404, f'插件不存在: {plugin_id}') from None
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'pluginId': plugin_id})
    except Exception:
        pass
    return res


@app.get('/api/plugins/{plugin_id}/export')
async def export_core_plugin(plugin_id: str):
    from core.core_service import get_core_service
    try:
        return await asyncio.to_thread(get_core_service().export_plugin, plugin_id)
    except KeyError:
        raise HTTPException(404, f'插件不存在: {plugin_id}') from None


@app.post('/api/plugins/{plugin_id}/test')
async def test_core_plugin(plugin_id: str, req: PluginTestRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        return await asyncio.to_thread(
            get_core_service().test_plugin,
            plugin_id,
            url=req.url,
            capability=req.capability,
            proxy=config.proxy_url,
        )
    except KeyError:
        raise HTTPException(404, f'插件不存在: {plugin_id}') from None
    except ValueError as err:
        raise HTTPException(400, sanitize(err)) from None


@app.post('/api/plugins/reload')
async def reload_core_plugins(request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine import parser_router
    parser_router.reset_breakers()
    result = await asyncio.to_thread(get_core_service().reload)
    try:
        await task_manager.broadcast_event({'type': 'plugins_updated', 'reason': 'reload'})
    except Exception:
        pass
    return result


# ==================== OmniCore V2 统一能力、操作与运行时兼容 API ====================
class V2OperationCreateRequest(BaseModel):
    capability: str
    url: str = ""
    platform: str = ""
    pluginId: str = ""
    deadlineMs: int = Field(15000, ge=200, le=120000)
    idempotencyKey: Optional[str] = None
    asyncMode: bool = False
    extra: Optional[dict] = None


@app.get('/api/v2/capabilities')
async def v2_capabilities():
    from core.core_service import get_core_service
    def _build():
        svc = get_core_service()
        caps = svc.get_capabilities()
        caps['workerPool'] = svc.worker_pool.status() if svc.worker_pool is not None else {'activeWorkers': 0}
        return caps
    return await asyncio.to_thread(_build)


@app.get('/api/v2/extensions')
async def v2_list_extensions(include_script: bool = False):
    from core.core_service import get_core_service
    def _build():
        svc = get_core_service()
        listing = svc.list_plugins(include_script=include_script)
        for p in listing['plugins']:
            ver_info = svc.list_extension_versions(str(p.get('id') or ''))
            p['canRollback'] = bool(ver_info.get('canRollback', False))
            p['versionCount'] = len(ver_info.get('versions') or [])
        return {
            'schemaVersion': 2,
            'extensions': listing['plugins'],
            'builtinResolvers': listing['builtinResolvers'],
            'info': listing['info'],
            'workerPool': svc.worker_pool.status() if svc.worker_pool is not None else {'activeWorkers': 0},
        }
    return await asyncio.to_thread(_build)


class V2ExtensionInstallRequest(BaseModel):
    manifest: dict
    source: str = 'import'
    preserveUserConfig: bool = True


class V2ExtensionRollbackRequest(BaseModel):
    targetVersion: Optional[str] = None


class V2ExtensionTrustRequest(BaseModel):
    trustLevel: str
    revokeActive: bool = False


class V2RegistryNormalizeRequest(BaseModel):
    document: dict
    installedVersions: Optional[dict[str, str]] = None


@app.get('/api/v2/extensions/diagnostics')
async def v2_extension_diagnostics():
    from core.core_service import get_core_service
    def _build():
        svc = get_core_service()
        diag = svc.extension_diagnostics()
        diag['activeDownloads'] = len([t for t in task_manager.tasks.values() if t.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)])
        return diag
    return await asyncio.to_thread(_build)


@app.post('/api/v2/extensions/registry/normalize')
async def v2_normalize_registry(req: V2RegistryNormalizeRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    return await asyncio.to_thread(
        lambda: get_core_service().normalize_registry_feed(req.document, installed_versions=req.installedVersions)
    )


@app.post('/api/v2/extensions/install')
async def v2_install_extension(req: V2ExtensionInstallRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        return await asyncio.to_thread(
            lambda: get_core_service().install_extension_tx(
                req.manifest,
                source=req.source,
                preserve_user_config=req.preserveUserConfig,
            )
        )
    except ValueError as exc:
        raise HTTPException(400, sanitize(exc)) from exc
    except Exception as exc:
        raise HTTPException(500, sanitize(exc)) from exc


@app.get('/api/v2/extensions/{plugin_id}/versions')
async def v2_extension_versions(plugin_id: str):
    from core.core_service import get_core_service
    return await asyncio.to_thread(lambda: get_core_service().list_extension_versions(plugin_id))


@app.post('/api/v2/extensions/{plugin_id}/rollback')
async def v2_rollback_extension(plugin_id: str, req: V2ExtensionRollbackRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        return await asyncio.to_thread(
            lambda: get_core_service().rollback_extension(plugin_id, target_version=req.targetVersion)
        )
    except KeyError as exc:
        raise HTTPException(404, sanitize(exc)) from exc
    except ValueError as exc:
        raise HTTPException(400, sanitize(exc)) from exc


@app.post('/api/v2/extensions/{plugin_id}/trust')
async def v2_set_extension_trust(plugin_id: str, req: V2ExtensionTrustRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.media_errors import sanitize
    try:
        return await asyncio.to_thread(
            lambda: get_core_service().set_extension_trust(
                plugin_id,
                trust_level=req.trustLevel,
                revoke_active=req.revokeActive,
            )
        )
    except KeyError as exc:
        raise HTTPException(404, sanitize(exc)) from exc
    except ValueError as exc:
        code = 403 if 'ACCESS_DENIED' in str(exc) else 400
        raise HTTPException(code, sanitize(exc)) from exc


_v2_bg_tasks: set[asyncio.Task] = set()


class _V2EventStreamBuffer:
    """有界 V2 SSE 事件缓冲：满载时优先丢弃最旧的非终态进度事件，确保终态事件不被覆盖。"""

    def __init__(self, maxsize: int = 256):
        from collections import deque
        self._maxsize = max(4, int(maxsize))
        self._items: deque[dict] = deque()
        self._has_item = asyncio.Event()

    def push(self, ev: dict) -> None:
        if len(self._items) >= self._maxsize:
            drop_idx = next((i for i, item in enumerate(self._items) if not item.get('terminal')), None)
            if drop_idx is not None:
                del self._items[drop_idx]
            elif ev.get('terminal'):
                self._items.popleft()
            else:
                return
        self._items.append(ev)
        self._has_item.set()

    async def get(self, timeout: float = 15.0) -> dict:
        while not self._items:
            self._has_item.clear()
            await asyncio.wait_for(self._has_item.wait(), timeout=timeout)
        item = self._items.popleft()
        if not self._items:
            self._has_item.clear()
        return item


@app.get('/api/v2/operations')
async def v2_list_operations(limit: int = 50):
    from core.core_service import get_core_service
    ops = await asyncio.to_thread(lambda: get_core_service().supervisor.list_operations(limit=limit))
    return {'schemaVersion': 2, 'operations': ops}


@app.post('/api/v2/operations')
async def v2_create_operation(req: V2OperationCreateRequest, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    from engine.plugin_adapter import scoped_cookie_header

    svc = get_core_service()
    cap = str(req.capability or '').strip()
    allowed_caps = {
        'normalizeUrl', 'beforeAnalyze', 'detectPlatform',
        'extractVideo', 'extractAudio', 'extractImages', 'extractProfile',
        'transformFormats', 'planDownload', 'beforeDownload', 'postProcess',
        'testPlugin', 'getCapabilities',
    }
    if cap not in allowed_caps:
        raise HTTPException(400, f'[INVALID_INPUT] 不支持的 V2 操作能力: {cap}')

    def _execute_body(cancel_token, deadline):
        if cap == 'getCapabilities':
            return svc.get_capabilities()
        if cap == 'testPlugin':
            if not req.pluginId:
                raise ValueError('[INVALID_INPUT] testPlugin 操作必须提供 pluginId')
            return svc.test_plugin(
                req.pluginId,
                url=req.url,
                capability='extractVideo',
                proxy=config.proxy_url,
                cookie_resolver=scoped_cookie_header,
                cancel_token=cancel_token,
            )
        if not req.url:
            raise ValueError('[INVALID_INPUT] 缺少目标 url')
        platform = req.platform or svc.registry.detect_platform(req.url)
        if cap in ('normalizeUrl', 'beforeAnalyze'):
            norm_url, attempts = svc.normalize_url(
                url=req.url,
                platform=platform,
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
                cancel_token=cancel_token,
                total_budget_ms=deadline.remaining_ms(),
            )
            return {'matched': norm_url != req.url, 'url': norm_url, 'platform': platform, 'attempts': attempts}
        if cap == 'detectPlatform':
            detected = svc.detect_platform(
                req.url,
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
                cancel_token=cancel_token,
                total_budget_ms=deadline.remaining_ms(),
            )
            return {'matched': bool(detected), 'platform': detected}
        if cap == 'transformFormats':
            raw_formats = list((req.extra or {}).get('formats') or []) if isinstance(getattr(req, 'extra', None), dict) else []
            out_formats, attempts = svc.transform_formats(
                url=req.url,
                platform=platform,
                formats=raw_formats,
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
                cancel_token=cancel_token,
                total_budget_ms=deadline.remaining_ms(),
            )
            return {'matched': True, 'platform': platform, 'formats': out_formats, 'attempts': attempts}
        if cap in ('planDownload', 'beforeDownload'):
            raw_plan = dict((req.extra or {}).get('plan') or {}) if isinstance(getattr(req, 'extra', None), dict) else {}
            planned, attempts = svc.plan_download(
                url=req.url,
                platform=platform,
                plan=raw_plan,
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
                cancel_token=cancel_token,
                total_budget_ms=deadline.remaining_ms(),
            )
            return {'matched': bool(attempts), 'platform': platform, 'plan': planned, 'attempts': attempts}
        if cap == 'postProcess':
            raw_art = dict((req.extra or {}).get('artifact') or {}) if isinstance(getattr(req, 'extra', None), dict) else {}
            res, attempts = svc.post_process(
                url=req.url,
                platform=platform,
                artifact=raw_art,
                proxy=config.proxy_url,
                cookie_header_fn=scoped_cookie_header,
                cancel_token=cancel_token,
                total_budget_ms=deadline.remaining_ms(),
            )
            return {'matched': res is not None, 'platform': platform, 'result': res, 'attempts': attempts}
        res, pid, attempts = svc.run_plugins_for(
            url=req.url,
            platform=platform,
            capability=cap,
            proxy=config.proxy_url,
            cookie_header_fn=scoped_cookie_header,
            cancel_token=cancel_token,
            total_budget_ms=deadline.remaining_ms(),
        )
        return {'matched': res is not None, 'pluginId': pid, 'platform': platform, 'result': res, 'attempts': attempts}

    catalog = svc.specs.get_spec('error_catalog')
    plugin_snap = None
    if req.pluginId:
        rec_p = svc.plugins.get_plugin_record(req.pluginId)
        if rec_p:
            plugin_snap = svc.supervisor.capture_plugin_snapshot(rec_p)

    if req.asyncMode:
        rec, _token, reused = svc.supervisor.create_operation(
            capability=cap,
            deadline_ms=req.deadlineMs,
            provider_id=f'plugin:{req.pluginId}' if req.pluginId else None,
            plugin_version_snapshot=plugin_snap,
            idempotency_key=req.idempotencyKey,
        )
        initial_dict = svc.supervisor.get_operation(rec.operation_id) or rec.to_dict()
        if not reused:
            async def _bg():
                await asyncio.to_thread(
                    svc.supervisor.execute_existing_operation,
                    rec.operation_id,
                    _execute_body,
                    resource_class='analyze',
                    error_catalog=catalog,
                )
            bg_task = asyncio.create_task(_bg())
            _v2_bg_tasks.add(bg_task)
            bg_task.add_done_callback(_v2_bg_tasks.discard)
        return initial_dict

    rec = await asyncio.to_thread(
        svc.supervisor.run_tracked,
        capability=cap,
        fn=_execute_body,
        deadline_ms=req.deadlineMs,
        provider_id=f'plugin:{req.pluginId}' if req.pluginId else None,
        plugin_version_snapshot=plugin_snap,
        idempotency_key=req.idempotencyKey,
        error_catalog=catalog,
    )
    return svc.supervisor.get_operation(rec.operation_id) or rec.to_dict()


@app.get('/api/v2/operations/{operation_id}')
async def v2_get_operation(operation_id: str):
    from core.core_service import get_core_service
    op = get_core_service().supervisor.get_operation(operation_id)
    if op is None:
        raise HTTPException(404, f'操作不存在: {operation_id}')
    return op


@app.post('/api/v2/operations/{operation_id}/cancel')
async def v2_cancel_operation(operation_id: str, request: Request):
    require_local_session_action(request)
    from core.core_service import get_core_service
    op = await asyncio.to_thread(get_core_service().supervisor.cancel_operation, operation_id, reason='用户取消')
    if op is None:
        raise HTTPException(404, f'操作不存在: {operation_id}')
    return op


@app.get('/api/v2/runtime/status')
async def v2_runtime_status():
    from core.core_service import get_core_service
    def _build():
        svc = get_core_service()
        return {
            'schemaVersion': 2,
            'pid': os.getpid(),
            'target': svc.target,
            'supervisor': svc.supervisor.status(),
            'workerPool': svc.worker_pool.status() if svc.worker_pool is not None else {'activeWorkers': 0},
            'sourceRefs': svc.source_refs.stats(),
            'openBreakers': svc.breaker.snapshot(),
            'activeDownloads': len([t for t in task_manager.tasks.values() if t.status in (TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)]),
        }
    return await asyncio.to_thread(_build)


@app.get('/api/v2/events')
async def v2_event_stream(request: Request, since: int = 0):
    from core.core_service import get_core_service
    header_last = request.headers.get('last-event-id') or ''
    start_seq = max(int(since or 0), int(header_last) if header_last.isdigit() else 0)
    svc = get_core_service()
    loop = asyncio.get_running_loop()
    stream_buf = _V2EventStreamBuffer(maxsize=256)

    def _on_event(ev: dict):
        try:
            loop.call_soon_threadsafe(stream_buf.push, ev)
        except Exception:
            pass

    unsubscribe = svc.supervisor.add_event_listener(_on_event)

    async def _gen():
        last_sent_seq = start_seq
        try:
            # 1. 回放断线期间错过的事件序列并记录最高已发送序号
            for old_ev in svc.supervisor.events_since(start_seq):
                seq = int(old_ev.get('sequence') or 0)
                if seq <= last_sent_seq:
                    continue
                last_sent_seq = seq
                yield f"id: {seq}\ndata: {json.dumps(old_ev, ensure_ascii=False)}\n\n"
            # 2. 持续推送实时 V2 事件，严格跳过回放阶段已下发的重复序号
            while True:
                if await request.is_disconnected():
                    break
                try:
                    ev = await stream_buf.get(timeout=15.0)
                    seq = int(ev.get('sequence') or 0)
                    if seq > 0 and seq <= last_sent_seq:
                        continue
                    if seq > last_sent_seq:
                        last_sent_seq = seq
                    yield f"id: {seq}\ndata: {json.dumps(ev, ensure_ascii=False)}\n\n"
                except asyncio.TimeoutError:
                    hb = {'schemaVersion': 2, 'type': 'heartbeat', 'terminal': False, 'timestampMs': int(time.time() * 1000)}
                    yield f"data: {json.dumps(hb, ensure_ascii=False)}\n\n"
        finally:
            unsubscribe()

    return StreamingResponse(_gen(), media_type='text/event-stream')


async def drain_persistence():
    """Stop producers before draining their serialized persistence writers."""
    from core.rules.store import rule_store
    try:
        from core.core_service import reset_core_service
        reset_core_service()
    except Exception:
        pass
    if _v2_bg_tasks:
        pending_bg = list(_v2_bg_tasks)
        for bg in pending_bg:
            bg.cancel()
        await asyncio.gather(*pending_bg, return_exceptions=True)
    try:
        from engine.profile_service import profile_service
        await profile_service.shutdown()
    except Exception:
        pass
    try:
        from engine.local_gif import cancel_all_local_gif
        cancel_all_local_gif()
    except Exception:
        pass
    await batch_manager.shutdown()
    await task_manager.shutdown()
    await rule_store.flush()


@app.post("/api/system/shutdown")
async def shutdown_system(request: Request):
    """仅限本机客户端调用：关闭浏览器会话、终止活动任务并优雅退出后台服务进程"""
    require_local_session_action(request)
    from core.browser_login import browser_login
    for tid in list(task_manager.cancel_events.keys()):
        await task_manager.cancel_task(tid)
    await drain_persistence()
    try:
        await asyncio.to_thread(browser_login.shutdown)
    except Exception:
        pass

    handler = _shutdown_handler
    if handler is not None:
        import threading
        t = threading.Timer(0.08, handler)
        t.daemon = True
        t.start()
    if "pytest" not in sys.modules:
        import threading
        fallback = threading.Timer(0.65, lambda: os._exit(0))
        fallback.daemon = True
        fallback.start()
    return {"status": "shutting_down", "handler": handler is not None}


if __name__ == "__main__":
    import argparse
    import threading
    parser = argparse.ArgumentParser(description="OmniDownloader Windows 服务端")
    parser.add_argument("--host", type=str, default="127.0.0.1", help="监听地址 (0.0.0.0 支持局域网)")
    parser.add_argument("--port", type=int, default=58000, help="服务端口")
    parser.add_argument("--headless", action="store_true", help="纯无头核心模式（不启用网页界面）")
    parser.add_argument("--parent-pid", type=int, default=0, help="父客户端进程 PID，父进程退出时自动结束引擎")
    args = parser.parse_args()
    if args.headless:
        os.environ["OMNI_HEADLESS"] = "1"

    def _standalone_shutdown():
        from core.browser_login import browser_login
        try:
            browser_login.shutdown()
        except Exception:
            pass
        os._exit(0)

    set_shutdown_handler(_standalone_shutdown)
    if args.parent_pid > 0:
        start_parent_watchdog(args.parent_pid, _standalone_shutdown)

    print(f"=====================================================")
    print(f"🚀 OmniDownloader Windows 服务已启动!")
    print(f"👉 本地访问地址: http://{args.host}:{args.port}")
    print(f"👉 默认下载目录: {config.download_dir}")
    print(f"=====================================================")
    start_server(host=args.host, port=args.port)
