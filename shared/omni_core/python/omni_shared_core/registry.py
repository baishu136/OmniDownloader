"""统一平台注册表（PlatformRegistry）：收敛三端多处硬编码平台元信息。"""

from __future__ import annotations

import re
from typing import Any, Optional
from urllib.parse import urlsplit

from .specs import SpecStore


def normalize_host(host: Optional[str]) -> str:
    return (host or "").strip().lower().rstrip(".")


def host_matches(host: str, domain: str) -> bool:
    h = normalize_host(host)
    d = normalize_host(domain)
    return bool(h and d) and (h == d or h.endswith("." + d))


class PlatformRegistry:
    """从 platforms.json 构建的单一真源平台注册表，并支持热重载与插件扩充。"""

    def __init__(self, spec_store: SpecStore):
        self.spec_store = spec_store
        self._cached_gen = -1
        self._data: dict[str, Any] = {}
        self._extra_platforms: list[dict[str, Any]] = []

    def _ensure_loaded(self) -> dict[str, Any]:
        if self._cached_gen != self.spec_store.generation or not self._data:
            self._data = self.spec_store.get_spec("platforms")
            self._cached_gen = self.spec_store.generation
        return self._data

    def register_dynamic_platforms(self, entries: list[dict[str, Any]]) -> None:
        self._extra_platforms = [e for e in entries if isinstance(e, dict) and e.get("name")]

    def all_platforms(self) -> list[dict[str, Any]]:
        data = self._ensure_loaded()
        base = list(data.get("platforms") or [])
        existing_names = {str(p.get("name")) for p in base}
        for item in self._extra_platforms:
            if str(item.get("name")) not in existing_names:
                base.append(item)
        return base

    def platform_order(self) -> list[str]:
        return [str(p["name"]) for p in self.all_platforms() if p.get("name")]

    def bilibili_short_hosts(self) -> frozenset[str]:
        data = self._ensure_loaded()
        hosts = data.get("bilibiliShortHosts") or (
            "b23.tv", "bili2233.cn", "b22.top", "bili22.cn", "bili23.cn", "bili33.cn", "acg.tv"
        )
        return frozenset(normalize_host(h) for h in hosts if h)

    def hosts_map(self) -> dict[str, tuple[str, ...]]:
        mapping: dict[str, tuple[str, ...]] = {}
        for p in self.all_platforms():
            name = str(p.get("name") or "").strip()
            hosts = tuple(normalize_host(h) for h in (p.get("hosts") or []) if h)
            if name and hosts:
                mapping[name] = hosts
        return mapping

    def session_domains(self) -> dict[str, tuple[str, ...]]:
        mapping: dict[str, tuple[str, ...]] = {}
        for p in self.all_platforms():
            name = str(p.get("name") or "").strip()
            domains = tuple(normalize_host(d) for d in (p.get("sessionDomains") or []) if d)
            if name and domains:
                mapping[name] = domains
        return mapping

    def native_first_sites(self) -> frozenset[str]:
        return frozenset(
            str(p["name"])
            for p in self.all_platforms()
            if p.get("name") and bool(p.get("nativeFirst"))
        )

    def image_platforms(self) -> frozenset[str]:
        return frozenset(
            str(p["name"])
            for p in self.all_platforms()
            if p.get("name") and bool(p.get("supportsImages"))
        )

    def detect_platform(self, url: str) -> str:
        raw = str(url or "").strip()
        if re.fullmatch(r"(?i)BV[0-9A-Za-z]{10}", raw):
            return "哔哩哔哩"
        host = normalize_host(urlsplit(raw).hostname)
        if not host:
            return "网络视频"
        for p in self.all_platforms():
            for domain in (p.get("hosts") or []):
                if host_matches(host, str(domain)):
                    return str(p["name"])
        return "网络视频"

    def get_platform(self, name_or_id: str) -> Optional[dict[str, Any]]:
        key = str(name_or_id or "").strip().lower()
        for p in self.all_platforms():
            if str(p.get("id", "")).lower() == key or str(p.get("name", "")).lower() == key:
                return p
        return None

    def is_profile_url(self, url: str, platform: Optional[str] = None) -> bool:
        site = platform or self.detect_platform(url)
        spec = self.get_platform(site)
        if not spec:
            return False
        for pattern in (spec.get("profilePatterns") or []):
            try:
                if re.search(str(pattern), url, re.IGNORECASE):
                    return True
            except re.error:
                continue
        return False

    def prefers_images(self, url: str, platform: Optional[str] = None) -> bool:
        site = platform or self.detect_platform(url)
        spec = self.get_platform(site)
        if not spec or not spec.get("supportsImages"):
            return False
        for pattern in (spec.get("imagePriorityPatterns") or []):
            try:
                if re.search(str(pattern), url, re.IGNORECASE):
                    return True
            except re.error:
                continue
        return False

    def extract_content_id(self, url: str, platform: Optional[str] = None) -> str:
        site = platform or self.detect_platform(url)
        spec = self.get_platform(site)
        if not spec:
            return ""
        for pattern in (spec.get("contentIdPatterns") or []):
            try:
                m = re.search(str(pattern), url, re.IGNORECASE)
                if m and m.groups():
                    return m.group(1)
            except re.error:
                continue
        return ""
