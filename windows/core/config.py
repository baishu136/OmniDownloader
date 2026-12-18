"""
OmniDownloader 配置管理器 (Windows 移植版)
持久化管理用户配置项（下载路径、网络代理、B站 Cookie、并发数等）
"""

import os
import sys
import json
from pathlib import Path
from typing import Dict, Any

CONFIG_FILE = Path(os.environ["OMNI_STATE_DIR"]) / "config.json" if os.environ.get("OMNI_STATE_DIR") else (Path(os.environ.get("LOCALAPPDATA", Path.home())) / "OmniDownloader" / "config.json" if getattr(sys, "frozen", False) else Path(__file__).parent.parent / "config.json")


def get_default_download_dir() -> str:
    """获取默认下载保存路径：用户家目录下的 Downloads/OmniDownloader"""
    user_home = Path.home()
    default_dir = user_home / "Downloads" / "OmniDownloader"
    default_dir.mkdir(parents=True, exist_ok=True)
    return str(default_dir)


class AppConfig:
    """全局配置管理器"""
    _instance = None

    def __new__(cls):
        if cls._instance is None:
            cls._instance = super(AppConfig, cls).__new__(cls)
            cls._instance._load()
        return cls._instance

    def _load(self):
        self.download_dir: str = get_default_download_dir()
        self.follow_default_dir: bool = True
        self.video_download_dir: str = ""
        self.image_download_dir: str = ""
        self.audio_download_dir: str = ""
        self.show_recent_tasks_on_home: bool = True
        self.enable_web_service: bool = True
        self.proxy_url: str = ""
        self.bilibili_cookie: str = ""
        self.max_concurrent_tasks: int = 3
        self.gpu_acceleration_enabled: bool = True
        self.gpu_preferred_vendor: str = "auto"
        self.theme: str = "auto"  # auto, dark, light
        self.accent_color: str = "system"  # system 或 #RRGGBB
        self.relay_sites: list = []
        self.has_shown_relay_compat_tip: bool = False
        # 下载引擎更新通道与解析路由策略
        self.engine_update_channel: str = "stable"
        self.primary_parser: str = "smart"
        self.notifications_enabled: bool = True

        if CONFIG_FILE.exists():
            try:
                with open(CONFIG_FILE, "r", encoding="utf-8") as f:
                    data = json.load(f)
                    self.download_dir = data.get("download_dir", self.download_dir)
                    self.follow_default_dir = bool(data.get("follow_default_dir", True))
                    self.video_download_dir = str(data.get("video_download_dir", "") or "")
                    self.image_download_dir = str(data.get("image_download_dir", "") or "")
                    self.audio_download_dir = str(data.get("audio_download_dir", "") or "")
                    self.show_recent_tasks_on_home = bool(data.get("show_recent_tasks_on_home", True))
                    self.enable_web_service = bool(data.get("enable_web_service", True))
                    self.proxy_url = data.get("proxy_url", "")
                    self.bilibili_cookie = data.get("bilibili_cookie", "")
                    raw_concurrent = data.get("max_concurrent_tasks", 3)
                    try:
                        self.max_concurrent_tasks = max(1, min(10, int(raw_concurrent or 3)))
                    except (TypeError, ValueError):
                        self.max_concurrent_tasks = 3
                    self.gpu_acceleration_enabled = bool(data.get("gpu_acceleration_enabled", True))
                    raw_vendor = str(data.get("gpu_preferred_vendor", "auto") or "auto").strip().lower()
                    self.gpu_preferred_vendor = raw_vendor if raw_vendor in ("auto", "nvidia", "intel", "amd", "software") else "auto"
                    self.theme = data.get("theme", "auto")
                    self.accent_color = data.get("accent_color", "system") or "system"
                    raw_sites = data.get("relay_sites", [])
                    # 剔除旧版所有内置预设网页，完整保留用户此前的自定义网站配置
                    legacy_ids = {"snapany_bili", "x2twitter", "greenvideo", "twittersaver", "snapany_tiktok"}
                    self.relay_sites = [
                        s for s in raw_sites
                        if s.get("id") not in legacy_ids
                        and "snapany.com" not in s.get("url", "").lower()
                        and "x2twitter.com" not in s.get("url", "").lower()
                        and "greenvideo.cc" not in s.get("url", "").lower()
                        and "twittersaver.net" not in s.get("url", "").lower()
                        and "snapany" not in s.get("name", "").lower()
                        and "x2twitter" not in s.get("name", "").lower()
                        and "greenvideo" not in s.get("name", "").lower()
                        and "twittersaver" not in s.get("name", "").lower()
                    ]
                    self.has_shown_relay_compat_tip = data.get("has_shown_relay_compat_tip", bool(self.relay_sites))
                    raw_channel = str(data.get("engine_update_channel", "stable") or "stable").strip().lower()
                    self.engine_update_channel = raw_channel if raw_channel in ("stable", "nightly") else "stable"
                    raw_parser = str(data.get("primary_parser", "smart") or "smart").strip().lower()
                    self.primary_parser = raw_parser if raw_parser in ("smart", "native", "ytdlp") else "smart"
                    raw_notifications = data.get("notifications_enabled", True)
                    self.notifications_enabled = bool(raw_notifications) if isinstance(raw_notifications, bool) else True
            except Exception as e:
                print(f"[Config] 读取配置文件失败，使用默认配置: {e}")

        # 确保下载路径存在
        try:
            os.makedirs(self.download_dir, exist_ok=True)
        except Exception:
            pass

    def add_relay_site(self, name: str, url: str) -> dict:
        import uuid
        from urllib.parse import urlparse
        clean_url = url.strip()
        if not clean_url.startswith("http://") and not clean_url.startswith("https://"):
            clean_url = f"https://{clean_url}"
        domain = urlparse(clean_url).netloc
        icon_url = f"https://icon.horse/icon/{domain}" if domain else ""
        new_site = {
            "id": uuid.uuid4().hex[:8],
            "name": name.strip(),
            "url": clean_url,
            "iconUrl": icon_url
        }
        self.relay_sites = [s for s in self.relay_sites if s.get("url") != clean_url and s.get("name") != name.strip()]
        self.relay_sites.append(new_site)
        self.save()
        return new_site

    def remove_relay_site(self, site_id: str):
        self.relay_sites = [s for s in self.relay_sites if s.get("id") != site_id]
        self.save()

    def confirm_relay_compat_tip(self):
        self.has_shown_relay_compat_tip = True
        self.save()

    def migrate_credentials(self):
        if not self.bilibili_cookie: return
        from core.session_store import sessions
        try:
            sessions.import_cookie_input('哔哩哔哩', self.bilibili_cookie, default_name='SESSDATA')
        except ValueError:
            pass
        self.bilibili_cookie = ''
        self.save()

    def resolve_download_dir(self, download_type: Any = None) -> str:
        """根据下载类型与「跟随默认目录」配置解析实际输出目录（图片目录包含动图 GIF）"""
        base = (self.download_dir or "").strip() or get_default_download_dir()
        if getattr(self, "follow_default_dir", True):
            os.makedirs(base, exist_ok=True)
            return base

        dtype = getattr(download_type, "value", download_type) or ""
        dtype = str(dtype).upper()
        custom = ""
        if dtype in ("VIDEO_WITH_AUDIO", "VIDEO_ONLY"):
            custom = (self.video_download_dir or "").strip()
        elif dtype in ("IMAGE", "IMAGE_ZIP", "COVER", "GIF"):
            custom = (self.image_download_dir or "").strip()
        elif dtype == "AUDIO_ONLY":
            custom = (self.audio_download_dir or "").strip()

        target = custom or base
        try:
            os.makedirs(target, exist_ok=True)
        except Exception:
            target = base
            os.makedirs(target, exist_ok=True)
        return target

    def save(self):
        """保存配置到本地 JSON"""
        data = {
            "download_dir": self.download_dir,
            "follow_default_dir": self.follow_default_dir,
            "video_download_dir": self.video_download_dir,
            "image_download_dir": self.image_download_dir,
            "audio_download_dir": self.audio_download_dir,
            "show_recent_tasks_on_home": self.show_recent_tasks_on_home,
            "enable_web_service": self.enable_web_service,
            "proxy_url": self.proxy_url,
            "bilibili_cookie": self.bilibili_cookie,
            "max_concurrent_tasks": self.max_concurrent_tasks,
            "gpu_acceleration_enabled": self.gpu_acceleration_enabled,
            "gpu_preferred_vendor": self.gpu_preferred_vendor,
            "theme": self.theme,
            "accent_color": self.accent_color,
            "relay_sites": self.relay_sites,
            "has_shown_relay_compat_tip": self.has_shown_relay_compat_tip,
            "engine_update_channel": self.engine_update_channel,
            "primary_parser": self.primary_parser,
            "notifications_enabled": self.notifications_enabled
        }
        try:
            CONFIG_FILE.parent.mkdir(parents=True, exist_ok=True)
            with open(CONFIG_FILE, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=2)
        except Exception as e:
            print(f"[Config] 保存配置文件失败: {e}")

    def to_dict(self) -> Dict[str, Any]:
        """导出字典格式"""
        return {
            "downloadDir": self.download_dir,
            "followDefaultDir": self.follow_default_dir,
            "videoDownloadDir": self.video_download_dir,
            "imageDownloadDir": self.image_download_dir,
            "audioDownloadDir": self.audio_download_dir,
            "showRecentTasksOnHome": self.show_recent_tasks_on_home,
            "enableWebService": self.enable_web_service,
            "proxyUrl": self.proxy_url,
            "bilibiliCookie": "",
            "hasBilibiliSession": __import__("core.session_store", fromlist=["sessions"]).sessions.status("哔哩哔哩")["state"] == "IMPORTED",
            "maxConcurrentTasks": self.max_concurrent_tasks,
            "gpuAccelerationEnabled": self.gpu_acceleration_enabled,
            "gpuPreferredVendor": self.gpu_preferred_vendor,
            "theme": self.theme,
            "accentColor": self.accent_color,
            "relaySites": self.relay_sites,
            "hasShownRelayCompatTip": self.has_shown_relay_compat_tip,
            "engineUpdateChannel": self.engine_update_channel,
            "primaryParser": self.primary_parser,
            "notificationsEnabled": self.notifications_enabled
        }


config = AppConfig()
config.migrate_credentials()
