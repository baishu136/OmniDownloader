"""OmniCore V2 托管媒体来源表（SourceRefStore）与 V2 媒体模型规范化器。

核心安全与一致性保证：
- 原始签名直链、敏感请求头（Referer/Authorization 等）、凭据引用、签名过期时间与刷新配方仅由宿主内部
  SourceRefStore 托管，对外仅暴露不透明句柄 sourceRef（如 sr_a1b2c3d4e5f67890）；
- 严禁把原始媒体 URL 直接充当 formatId；
- 支持按 originalUrl / mediaId / formatId / providerId 刷新已过期 sourceRef。
"""

from __future__ import annotations

import copy
import hashlib
import re
import secrets
import threading
import time
from collections import OrderedDict
from dataclasses import dataclass, field
from typing import Any, Optional
from urllib.parse import urlsplit

DEFAULT_SOURCE_REF_TTL_SEC = 900
MAX_SOURCE_REF_ENTRIES = 512

_SENSITIVE_QUERY_RE = re.compile(
    r"(?i)(?:^|[?&])[^=&]*(?:token|sign|signature|auth|key|sig|secret|expire|expires|sessdata|cookie|hdnts|policy|x-amz-)[^=&]*="
)


def is_sensitive_media_url(url: str) -> bool:
    """判断媒体直链是否包含时效签名或敏感查询参数。"""
    parsed = urlsplit(str(url or "").strip())
    if parsed.username or parsed.password:
        return True
    if not parsed.query:
        return False
    return bool(_SENSITIVE_QUERY_RE.search("?" + parsed.query))


def format_duration_text(duration_ms: int) -> str:
    total_sec = max(0, int(duration_ms // 1000))
    if total_sec <= 0:
        return ""
    hours, rem = divmod(total_sec, 3600)
    minutes, secs = divmod(rem, 60)
    if hours > 0:
        return f"{hours:02d}:{minutes:02d}:{secs:02d}"
    return f"{minutes:02d}:{secs:02d}"


def format_size_text(size_bytes: Optional[int]) -> str:
    if not isinstance(size_bytes, int) or size_bytes <= 0:
        return ""
    if size_bytes >= 1024 * 1024 * 1024:
        return f"{size_bytes / (1024 * 1024 * 1024):.2f} GB"
    if size_bytes >= 1024 * 1024:
        return f"{size_bytes / (1024 * 1024):.1f} MB"
    if size_bytes >= 1024:
        return f"{size_bytes / 1024:.0f} KB"
    return f"{size_bytes} B"


def _sanitize_opaque_format_id(raw_id: Any, *, fallback_prefix: str, index: int, media_url: str) -> str:
    candidate = str(raw_id or "").strip()
    if candidate and not candidate.lower().startswith(("http://", "https://")) and len(candidate) <= 120:
        return candidate
    digest = hashlib.sha256(f"{fallback_prefix}|{index}|{media_url}".encode("utf-8")).hexdigest()[:8]
    return f"{fallback_prefix}-fmt-{index}-{digest}"


@dataclass
class SourceRefRecord:
    source_ref: str
    provider_id: str
    provider_version: str
    media_id: str
    platform: str
    original_url: str
    format_id: str
    media_url: str
    audio_url: str = ""
    headers: dict[str, str] = field(default_factory=dict)
    credential_ref: str = ""
    container: str = "mp4"
    width: int = 0
    height: int = 0
    fps: int = 0
    vcodec: str = ""
    acodec: str = ""
    has_video: bool = True
    has_audio: bool = True
    size_bytes: Optional[int] = None
    created_at_ms: int = 0
    expires_at_ms: int = 0
    refresh_recipe: dict[str, Any] = field(default_factory=dict)

    def is_expired(self, now_ms: Optional[int] = None) -> bool:
        if self.expires_at_ms <= 0:
            return False
        now = int(time.time() * 1000) if now_ms is None else now_ms
        return now >= self.expires_at_ms

    def public_summary(self) -> dict[str, Any]:
        """仅暴露非敏感诊断摘要，严禁泄露直链、headers 或凭据。"""
        return {
            "sourceRef": self.source_ref,
            "providerId": self.provider_id,
            "providerVersion": self.provider_version,
            "mediaId": self.media_id,
            "platform": self.platform,
            "formatId": self.format_id,
            "container": self.container,
            "hasVideo": self.has_video,
            "hasAudio": self.has_audio,
            "expiresAtMs": self.expires_at_ms,
            "expired": self.is_expired(),
        }


class SourceRefStore:
    """线程安全、有界 LRU + TTL 的宿主媒体来源托管表。"""

    def __init__(self, *, max_entries: int = MAX_SOURCE_REF_ENTRIES, default_ttl_sec: int = DEFAULT_SOURCE_REF_TTL_SEC):
        self._max_entries = max(16, int(max_entries))
        self._default_ttl_sec = max(30, int(default_ttl_sec))
        self._lock = threading.RLock()
        self._records: OrderedDict[str, SourceRefRecord] = OrderedDict()

    def register(
        self,
        *,
        provider_id: str,
        provider_version: str = "",
        media_id: str = "",
        platform: str = "",
        original_url: str = "",
        format_id: str = "",
        media_url: str,
        audio_url: str = "",
        headers: Optional[dict[str, str]] = None,
        credential_ref: str = "",
        container: str = "mp4",
        width: int = 0,
        height: int = 0,
        fps: int = 0,
        vcodec: str = "",
        acodec: str = "",
        has_video: bool = True,
        has_audio: bool = True,
        size_bytes: Optional[int] = None,
        ttl_sec: Optional[int] = None,
        refresh_recipe: Optional[dict[str, Any]] = None,
    ) -> str:
        now_ms = int(time.time() * 1000)
        eff_ttl = self._default_ttl_sec if ttl_sec is None else max(1, int(ttl_sec))
        source_ref = "sr_" + secrets.token_hex(12)
        recipe = copy.deepcopy(refresh_recipe) if isinstance(refresh_recipe, dict) else {
            "originalUrl": original_url,
            "platform": platform,
            "providerId": provider_id,
            "mediaId": media_id,
            "formatId": format_id,
        }
        rec = SourceRefRecord(
            source_ref=source_ref,
            provider_id=provider_id,
            provider_version=provider_version,
            media_id=media_id,
            platform=platform,
            original_url=original_url,
            format_id=format_id,
            media_url=str(media_url).strip(),
            audio_url=str(audio_url or "").strip(),
            headers={str(k): str(v) for k, v in (headers or {}).items() if str(k).strip()},
            credential_ref=str(credential_ref or ""),
            container=str(container or "mp4").lower(),
            width=int(width or 0),
            height=int(height or 0),
            fps=int(fps or 0),
            vcodec=str(vcodec or ""),
            acodec=str(acodec or ""),
            has_video=bool(has_video),
            has_audio=bool(has_audio),
            size_bytes=size_bytes if isinstance(size_bytes, int) and size_bytes >= 0 else None,
            created_at_ms=now_ms,
            expires_at_ms=now_ms + eff_ttl * 1000,
            refresh_recipe=recipe,
        )
        with self._lock:
            self._evict_expired_locked(now_ms)
            self._records[source_ref] = rec
            self._records.move_to_end(source_ref)
            while len(self._records) > self._max_entries:
                self._records.popitem(last=False)
        return source_ref

    def resolve(self, source_ref: str, *, allow_expired: bool = False) -> Optional[SourceRefRecord]:
        key = str(source_ref or "").strip()
        if not key:
            return None
        with self._lock:
            rec = self._records.get(key)
            if rec is None:
                return None
            if not allow_expired and rec.is_expired():
                return None
            self._records.move_to_end(key)
            return copy.deepcopy(rec)

    def peek_refresh_recipe(self, source_ref: str) -> Optional[dict[str, Any]]:
        """即使 sourceRef 已过期，仍允许取出刷新配方以便重新解析最新直链。"""
        rec = self.resolve(source_ref, allow_expired=True)
        return copy.deepcopy(rec.refresh_recipe) if rec else None

    def invalidate(self, source_ref: str) -> bool:
        with self._lock:
            return self._records.pop(str(source_ref or "").strip(), None) is not None

    def evict_expired(self) -> int:
        with self._lock:
            return self._evict_expired_locked(int(time.time() * 1000))

    def _evict_expired_locked(self, now_ms: int) -> int:
        # 仅清理过期超过宽限期（默认 10 分钟）的旧记录，保留短时过期记录的 refresh_recipe 供自动刷新
        grace_ms = 600_000
        expired_keys = [
            k for k, v in self._records.items()
            if v.expires_at_ms > 0 and now_ms > v.expires_at_ms + grace_ms
        ]
        for k in expired_keys:
            self._records.pop(k, None)
        return len(expired_keys)

    def clear(self) -> None:
        with self._lock:
            self._records.clear()

    def stats(self) -> dict[str, int]:
        now_ms = int(time.time() * 1000)
        with self._lock:
            total = len(self._records)
            expired = sum(1 for v in self._records.values() if v.is_expired(now_ms))
            return {"total": total, "active": total - expired, "expired": expired, "capacity": self._max_entries}


def normalize_plugin_media_v2(
    raw_result: dict[str, Any],
    *,
    plugin_id: str,
    plugin_version: str = "",
    original_url: str,
    platform: str,
    source_store: SourceRefStore,
    credential_ref: str = "",
) -> dict[str, Any]:
    """将 V1/V2 插件返回的视频或图文原始字典规范化为严格符合 media.schema.json 的 V2 模型。"""
    kind = str(raw_result.get("kind") or ("images" if raw_result.get("resources") else "video")).strip().lower()
    if kind not in ("video", "audio", "images", "profile"):
        kind = "video"
    provider_id = str(raw_result.get("providerId") or f"plugin:{plugin_id}").strip()
    media_id = str(raw_result.get("mediaId") or raw_result.get("contentId") or f"{plugin_id}-{hashlib.sha256(original_url.encode('utf-8')).hexdigest()[:10]}")
    resolved_platform = str(raw_result.get("platform") or platform or "网络视频").strip()

    # 兼容 durationMs 与旧版秒级 duration
    raw_dur_ms = raw_result.get("durationMs")
    if raw_dur_ms is None:
        raw_dur_ms = raw_result.get("expectedDurationMs")
    if isinstance(raw_dur_ms, (int, float)) and raw_dur_ms > 0:
        duration_ms = int(raw_dur_ms)
    else:
        raw_dur_sec = raw_result.get("duration")
        duration_ms = int(float(raw_dur_sec) * 1000) if isinstance(raw_dur_sec, (int, float)) and raw_dur_sec > 0 else 0
    duration_text = str(raw_result.get("durationText") or "").strip() or format_duration_text(duration_ms)

    if kind == "images":
        raw_resources = raw_result.get("resources") or []
        norm_resources: list[dict[str, Any]] = []
        for idx, item in enumerate(raw_resources):
            if not isinstance(item, dict):
                continue
            img_url = str(item.get("url") or "").strip()
            if not img_url:
                continue
            rid = str(item.get("id") or f"p{idx + 1}")
            headers = item.get("httpHeaders") if isinstance(item.get("httpHeaders"), dict) else {}
            sref = source_store.register(
                provider_id=provider_id,
                provider_version=plugin_version,
                media_id=media_id,
                platform=resolved_platform,
                original_url=original_url,
                format_id=rid,
                media_url=img_url,
                headers={str(k): str(v) for k, v in headers.items()},
                credential_ref=credential_ref,
                container="image",
                width=int(item.get("width") or 0),
                height=int(item.get("height") or 0),
                has_video=False,
                has_audio=False,
            )
            preview = str(item.get("previewUrl") or "").strip()
            if is_sensitive_media_url(preview):
                preview = ""
            norm_resources.append({
                "id": rid,
                "previewUrl": preview,
                "width": int(item.get("width") or 0),
                "height": int(item.get("height") or 0),
                "watermark": str(item.get("watermark") or "original"),
                "sourceRef": sref,
            })
        return {
            "schemaVersion": 2,
            "providerId": provider_id,
            "providerVersion": plugin_version,
            "mediaId": media_id,
            "platform": resolved_platform,
            "kind": "images",
            "url": str(raw_result.get("url") or original_url),
            "title": str(raw_result.get("title") or original_url)[:240],
            "author": str(raw_result.get("author") or ""),
            "thumbnailUrl": str(raw_result.get("thumbnailUrl") or ""),
            "durationMs": 0,
            "durationText": "",
            "isGif": False,
            "resources": norm_resources,
        }

    raw_formats = raw_result.get("formats") or []
    norm_formats: list[dict[str, Any]] = []
    for idx, fmt in enumerate(raw_formats):
        if not isinstance(fmt, dict):
            continue
        stream_url = str(fmt.get("url") or "").strip()
        existing_ref = str(fmt.get("sourceRef") or "").strip()
        if not stream_url and not existing_ref:
            continue

        opaque_id = _sanitize_opaque_format_id(
            fmt.get("formatId") or fmt.get("format_id"),
            fallback_prefix=f"plugin-{plugin_id}",
            index=idx,
            media_url=stream_url or existing_ref,
        )
        container = str(fmt.get("container") or fmt.get("ext") or "mp4").strip().lower()
        width = int(fmt.get("width") or 0)
        height = int(fmt.get("height") or 0)
        fps = int(fmt.get("fps") or 0)
        vcodec = str(fmt.get("vcodec") or "").strip()
        acodec = str(fmt.get("acodec") or "").strip()
        dynamic_range = str(fmt.get("dynamicRange") or fmt.get("dynamic_range") or "").strip()
        has_video = bool(fmt.get("hasVideo", True))
        has_audio = bool(fmt.get("hasAudio", True))
        if fmt.get("isVideoOnly") is True:
            has_audio = False
        if fmt.get("isAudioOnly") is True:
            has_video = False

        raw_size = fmt.get("sizeBytes")
        if raw_size is None:
            raw_size = fmt.get("filesizeBytes")
        if raw_size is None:
            raw_size = fmt.get("filesize_bytes")
        size_bytes: Optional[int] = None
        if isinstance(raw_size, (int, float)) and raw_size > 0:
            size_bytes = int(raw_size)
        size_source = str(fmt.get("sizeSource") or ("exact" if size_bytes else "unknown")).strip().lower()
        if size_source not in ("exact", "approx", "unknown"):
            size_source = "exact" if size_bytes else "unknown"

        headers = fmt.get("httpHeaders") or fmt.get("sourceHeaders") or {}
        if not isinstance(headers, dict):
            headers = {}
        audio_url = str(fmt.get("audioUrl") or "").strip()
        ttl_sec = fmt.get("ttlSec")

        if existing_ref and source_store.resolve(existing_ref) is not None:
            sref = existing_ref
        else:
            sref = source_store.register(
                provider_id=provider_id,
                provider_version=plugin_version,
                media_id=media_id,
                platform=resolved_platform,
                original_url=original_url,
                format_id=opaque_id,
                media_url=stream_url,
                audio_url=audio_url,
                headers={str(k): str(v) for k, v in headers.items()},
                credential_ref=credential_ref,
                container=container,
                width=width,
                height=height,
                fps=fps,
                vcodec=vcodec,
                acodec=acodec,
                has_video=has_video,
                has_audio=has_audio,
                size_bytes=size_bytes,
                ttl_sec=int(ttl_sec) if isinstance(ttl_sec, (int, float)) and ttl_sec > 0 else None,
            )

        label = str(fmt.get("qualityLabel") or fmt.get("resolutionLabel") or "").strip()
        if not label:
            label = f"{height}p" if height > 0 else ("音频" if not has_video else "默认")

        norm_formats.append({
            "formatId": opaque_id,
            "qualityLabel": label,
            "width": width,
            "height": height,
            "fps": fps,
            "container": container,
            "vcodec": vcodec,
            "acodec": acodec,
            "dynamicRange": dynamic_range,
            "hasVideo": has_video,
            "hasAudio": has_audio,
            "sizeBytes": size_bytes,
            "sizeSource": size_source,
            "bitrateKbps": float(fmt.get("bitrateKbps") or fmt.get("videoBitrateKbps") or 0),
            "note": str(fmt.get("note") or f"插件: {plugin_id}").strip(),
            "sourceRef": sref,
            "audioSourceRef": None,
        })

    return {
        "schemaVersion": 2,
        "providerId": provider_id,
        "providerVersion": plugin_version,
        "mediaId": media_id,
        "platform": resolved_platform,
        "kind": kind,
        "url": str(raw_result.get("url") or original_url),
        "title": str(raw_result.get("title") or original_url)[:240],
        "author": str(raw_result.get("author") or ""),
        "thumbnailUrl": str(raw_result.get("thumbnailUrl") or ""),
        "durationMs": duration_ms,
        "durationText": duration_text,
        "isGif": bool(raw_result.get("isGif", False)) or (bool(norm_formats) and all(f["container"] == "gif" for f in norm_formats)),
        "formats": norm_formats,
    }
