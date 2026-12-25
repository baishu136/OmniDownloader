"""统一插件仓库（PluginStore）：发现内置/用户插件、可编辑 CRUD、状态覆写与导出。"""

from __future__ import annotations

import copy
import json
import os
import shutil
import threading
import uuid
from pathlib import Path
from typing import Any, Optional

from . import find_omni_core_root
from .host_bridge import resolve_state_dir
from .plugin_models import (
    MAX_SCRIPT_BYTES,
    matches_plugin,
    normalize_plugin_manifest,
    validate_safe_relative_entry,
)
from .security import CODE_PLUGIN_KINDS, TRUST_LEVELS

BUILTIN_RESOLVERS = (
    {
        "id": "builtin:bilibili",
        "name": "哔哩哔哩原生直连",
        "description": "内置 B 站视频/合集/分P/DASH 与 WBI 签名提取器",
        "platforms": ["哔哩哔哩"],
        "defaultPriority": 110,
    },
    {
        "id": "builtin:platform",
        "name": "国内与 Pixiv 原生提取器",
        "description": "内置抖音、小红书、快手、小黑盒、Pixiv Ugoira 原生提取器",
        "platforms": ["抖音", "小红书", "快手", "小黑盒", "Pixiv"],
        "defaultPriority": 105,
    },
    {
        "id": "builtin:tiktok",
        "name": "TikTok 直连提取器",
        "description": "内置 TikTok 免登录直链提取器（支持降级 yt-dlp）",
        "platforms": ["TikTok"],
        "defaultPriority": 100,
    },
    {
        "id": "builtin:ytdlp",
        "name": "yt-dlp 通用引擎",
        "description": "内置 yt-dlp（支持 YouTube 4K/HDR/PO Token/EJS、X、IG、FB、微博等 1800+ 站点及 yt-dlp 插件）",
        "platforms": ["*"],
        "defaultPriority": 90,
    },
    {
        "id": "builtin:images",
        "name": "14 平台图文解析引擎",
        "description": "内置抖音/小红书/Pixiv/B站/X/IG/FB/微博/TikTok/Reddit/YouTube/Pinterest/快手/小黑盒图文提取器",
        "platforms": ["*"],
        "defaultPriority": 100,
    },
)


def _atomic_write_bytes(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f"{path.name}.{uuid.uuid4().hex}.tmp")
    try:
        with tmp.open("wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        tmp.replace(path)
    finally:
        tmp.unlink(missing_ok=True)


def _atomic_write_json(path: Path, payload: Any) -> None:
    _atomic_write_bytes(path, json.dumps(payload, ensure_ascii=False, indent=2).encode("utf-8"))


class PluginStore:
    """管理内置插件、用户可编辑插件与内置解析器开关/优先级。"""

    def __init__(self, *, core_root: Optional[Path] = None, state_dir: Optional[Path] = None):
        self.core_root = Path(core_root) if core_root else find_omni_core_root()
        self.builtin_dir = self.core_root / "builtin_plugins"
        self.state_dir = resolve_state_dir(state_dir)
        self.user_dir = self.state_dir / "omni_core" / "plugins"
        self.state_file = self.state_dir / "omni_core" / "plugin_state.json"
        self.user_dir.mkdir(parents=True, exist_ok=True)
        self._lock = threading.RLock()
        self._generation = 0
        self._plugins: dict[str, dict[str, Any]] = {}
        self._resolver_overrides: dict[str, dict[str, Any]] = {}
        self.reload()

    @property
    def generation(self) -> int:
        return self._generation

    def _load_state_file(self) -> dict[str, Any]:
        if not self.state_file.is_file():
            return {"plugins": {}, "resolvers": {}}
        try:
            data = json.loads(self.state_file.read_text("utf-8"))
            if isinstance(data, dict):
                return {
                    "plugins": data.get("plugins") if isinstance(data.get("plugins"), dict) else {},
                    "resolvers": data.get("resolvers") if isinstance(data.get("resolvers"), dict) else {},
                }
        except Exception:
            pass
        return {"plugins": {}, "resolvers": {}}

    def _save_state_file(self, state: dict[str, Any]) -> None:
        _atomic_write_json(self.state_file, state)

    def _read_plugin_dir(self, folder: Path, *, source: str) -> Optional[dict[str, Any]]:
        manifest_path = folder / "plugin.json"
        if not manifest_path.is_file():
            return None
        try:
            raw = json.loads(manifest_path.read_text("utf-8"))
            manifest = normalize_plugin_manifest(raw)
        except Exception:
            return None

        script_text = manifest.get("script")
        entry = manifest.get("entry") or ""
        if script_text is None and entry:
            entry_file = (folder / entry).resolve()
            try:
                entry_file.relative_to(folder.resolve())
                if entry_file.is_file():
                    script_text = entry_file.read_text("utf-8")
            except Exception:
                script_text = ""

        record = copy.deepcopy(manifest)
        record["script"] = script_text or ""
        # 信任等级由来源与宿主策略决定，防止未签名用户 JSON 伪造 trusted_builtin / verified_official
        if source == "builtin":
            record["trustLevel"] = "trusted_builtin"
            record.setdefault("authorized", True)
        else:
            claimed = str(record.get("trustLevel") or "unverified_local").lower()
            record["trustLevel"] = "blocked" if claimed == "blocked" else "unverified_local"
            if record["trustLevel"] == "blocked":
                record["enabled"] = False
                record["authorized"] = False
        record["_meta"] = {
            "source": source,
            "builtin": source == "builtin",
            "editable": True,
            "path": str(folder),
            "overridden": False,
        }
        return record

    def reload(self) -> int:
        with self._lock:
            saved = self._load_state_file()
            plugin_overrides = saved["plugins"]
            self._resolver_overrides = copy.deepcopy(saved["resolvers"])

            merged: dict[str, dict[str, Any]] = {}
            if self.builtin_dir.is_dir():
                for child in sorted(self.builtin_dir.iterdir()):
                    if child.is_dir():
                        item = self._read_plugin_dir(child, source="builtin")
                        if item:
                            merged[item["id"]] = item

            if self.user_dir.is_dir():
                for child in sorted(self.user_dir.iterdir()):
                    if child.is_dir() and not child.name.startswith("."):
                        item = self._read_plugin_dir(child, source="user")
                        if item:
                            if item["id"] in merged:
                                item["_meta"]["builtin"] = True
                                item["_meta"]["overridden"] = True
                            merged[item["id"]] = item

            from .extension_tx import compute_payload_sha256
            for pid, ov in plugin_overrides.items():
                if pid in merged and isinstance(ov, dict):
                    ov_trust = ov.get("trustLevel")
                    if isinstance(ov_trust, str) and ov_trust in TRUST_LEVELS:
                        if ov_trust == "blocked" or ov_trust == "unverified_local" or merged[pid]["_meta"].get("source") == "builtin":
                            merged[pid]["trustLevel"] = ov_trust
                    v_trust = ov.get("verifiedTrustLevel")
                    v_sha = str(ov.get("verifiedSha256") or "").strip().lower()
                    if (
                        isinstance(v_trust, str)
                        and v_trust in ("verified_official", "verified_third_party")
                        and len(v_sha) == 64
                        and merged[pid].get("trustLevel") != "blocked"
                    ):
                        actual_sha = compute_payload_sha256(merged[pid], merged[pid].get("script") or "")
                        if actual_sha == v_sha:
                            merged[pid]["trustLevel"] = v_trust
                    if isinstance(ov.get("authorized"), bool):
                        merged[pid]["authorized"] = ov["authorized"]
                    if isinstance(ov.get("enabled"), bool):
                        merged[pid]["enabled"] = ov["enabled"]
                    if isinstance(ov.get("priority"), int):
                        merged[pid]["priority"] = max(0, min(1000, ov["priority"]))
                    if isinstance(ov.get("config"), dict):
                        merged[pid]["config"] = copy.deepcopy(ov["config"])
                    if merged[pid].get("trustLevel") == "blocked":
                        merged[pid]["enabled"] = False
                        merged[pid]["authorized"] = False
                    if merged[pid].get("kind") in CODE_PLUGIN_KINDS and merged[pid].get("authorized") is False:
                        merged[pid]["enabled"] = False

            self._plugins = merged
            self._generation += 1
            return self._generation

    def _public_view(self, record: dict[str, Any], *, include_script: bool = False, target: Optional[str] = None) -> dict[str, Any]:
        meta = record.get("_meta") or {}
        out = {k: copy.deepcopy(v) for k, v in record.items() if k not in ("_meta", "script")}
        if include_script:
            out["script"] = record.get("script") or ""
        out["source"] = meta.get("source", "user")
        out["builtin"] = bool(meta.get("builtin", False))
        out["editable"] = bool(meta.get("editable", True))
        out["overridden"] = bool(meta.get("overridden", False))
        if target:
            out["compatibleWithHost"] = target in (out.get("targets") or [])
        return out

    def list_plugins(self, *, target: str = "windows", include_script: bool = False) -> list[dict[str, Any]]:
        with self._lock:
            items = [self._public_view(r, include_script=include_script, target=target) for r in self._plugins.values()]
            items.sort(key=lambda x: (-int(x.get("priority", 0)), str(x.get("id", ""))))
            return items

    def list_builtin_resolvers(self) -> list[dict[str, Any]]:
        with self._lock:
            result: list[dict[str, Any]] = []
            for base in BUILTIN_RESOLVERS:
                ov = self._resolver_overrides.get(base["id"]) or {}
                result.append({
                    "id": base["id"],
                    "name": base["name"],
                    "description": base["description"],
                    "platforms": list(base["platforms"]),
                    "enabled": bool(ov.get("enabled", True)),
                    "priority": int(ov.get("priority", base["defaultPriority"])),
                    "defaultPriority": base["defaultPriority"],
                })
            result.sort(key=lambda x: (-x["priority"], x["id"]))
            return result

    def is_resolver_enabled(self, resolver_name: str) -> bool:
        key = resolver_name if resolver_name.startswith("builtin:") else f"builtin:{resolver_name}"
        with self._lock:
            ov = self._resolver_overrides.get(key)
            if isinstance(ov, dict) and isinstance(ov.get("enabled"), bool):
                return ov["enabled"]
            return True

    def resolver_priority(self, resolver_name: str, default: int = 100) -> int:
        key = resolver_name if resolver_name.startswith("builtin:") else f"builtin:{resolver_name}"
        with self._lock:
            ov = self._resolver_overrides.get(key)
            if isinstance(ov, dict) and isinstance(ov.get("priority"), int):
                return ov["priority"]
            for base in BUILTIN_RESOLVERS:
                if base["id"] == key:
                    return int(base["defaultPriority"])
            return default

    def patch_builtin_resolver(self, resolver_id: str, *, enabled: Optional[bool] = None, priority: Optional[int] = None) -> dict[str, Any]:
        key = resolver_id if resolver_id.startswith("builtin:") else f"builtin:{resolver_id}"
        valid_ids = {b["id"] for b in BUILTIN_RESOLVERS}
        if key not in valid_ids:
            raise KeyError(f"未知内置解析器: {resolver_id}")
        with self._lock:
            saved = self._load_state_file()
            entry = dict(saved["resolvers"].get(key) or {})
            if enabled is not None:
                entry["enabled"] = bool(enabled)
            if priority is not None:
                entry["priority"] = max(0, min(1000, int(priority)))
            saved["resolvers"][key] = entry
            self._save_state_file(saved)
            self.reload()
            for item in self.list_builtin_resolvers():
                if item["id"] == key:
                    return item
            raise KeyError(key)

    def get_plugin(self, plugin_id: str, *, target: str = "windows") -> dict[str, Any]:
        with self._lock:
            rec = self._plugins.get(plugin_id)
            if not rec:
                raise KeyError(f"插件不存在: {plugin_id}")
            return self._public_view(rec, include_script=True, target=target)

    def get_plugin_record(self, plugin_id: str) -> Optional[dict[str, Any]]:
        with self._lock:
            rec = self._plugins.get(plugin_id)
            return copy.deepcopy(rec) if rec else None

    def upsert_plugin(
        self,
        payload: dict[str, Any],
        *,
        create_only: bool = False,
        target: str = "windows",
        source: str = "local_edit",
    ) -> dict[str, Any]:
        manifest = normalize_plugin_manifest(payload)
        pid = manifest["id"]
        script_text = manifest.pop("script", None)

        # 未验证本地插件不得自称官方/内置信任等级
        if manifest.get("trustLevel") != "blocked":
            manifest["trustLevel"] = "unverified_local"
        if manifest.get("trustLevel") == "blocked":
            manifest["enabled"] = False
            manifest["authorized"] = False
        elif source == "import" and manifest["kind"] in CODE_PLUGIN_KINDS:
            # 外部导入的代码类插件默认禁用且未授权，必须由用户显式授权启用
            manifest["enabled"] = False
            manifest["authorized"] = False
        elif manifest["kind"] in CODE_PLUGIN_KINDS and manifest.get("authorized") is False:
            manifest["enabled"] = False

        with self._lock:
            if create_only and pid in self._plugins:
                raise ValueError(f"[INVALID_INPUT] 插件 {pid} 已存在")

            folder = self.user_dir / pid
            folder.mkdir(parents=True, exist_ok=True)

            entry = manifest.get("entry") or ""
            if script_text is not None:
                raw_bytes = script_text.encode("utf-8")
                if len(raw_bytes) > MAX_SCRIPT_BYTES:
                    raise ValueError("[INVALID_INPUT] 插件脚本超过 512KB 上限")
                if not entry:
                    entry = "index.js" if manifest["kind"] in ("js", "webview_capture") else "extractor.py"
                    manifest["entry"] = entry
                rel = validate_safe_relative_entry(entry)
                target_file = (folder / rel).resolve()
                target_file.relative_to(folder.resolve())
                _atomic_write_bytes(target_file, raw_bytes)
            elif entry and pid in self._plugins:
                # 若编辑清单但未传 script，保留已有脚本
                prev_script = self._plugins[pid].get("script") or ""
                if prev_script and not (folder / entry).is_file():
                    _atomic_write_bytes(folder / entry, prev_script.encode("utf-8"))

            _atomic_write_json(folder / "plugin.json", manifest)

            # 同步清理旧 override 避免与新写入清单冲突
            saved = self._load_state_file()
            saved["plugins"].pop(pid, None)
            self._save_state_file(saved)
            self.reload()
            return self.get_plugin(pid, target=target)

    def import_plugin(self, payload: dict[str, Any], *, target: str = "windows") -> dict[str, Any]:
        """外部导入插件：未验证代码插件默认禁用且未授权，须用户显式授权后启用。"""
        return self.upsert_plugin(payload, create_only=False, target=target, source="import")

    def patch_plugin(
        self,
        plugin_id: str,
        *,
        enabled: Optional[bool] = None,
        priority: Optional[int] = None,
        config: Optional[dict[str, Any]] = None,
        authorized: Optional[bool] = None,
        trust_level: Optional[str] = None,
        target: str = "windows",
    ) -> dict[str, Any]:
        with self._lock:
            if plugin_id not in self._plugins:
                raise KeyError(f"插件不存在: {plugin_id}")
            current = self._plugins[plugin_id]
            saved = self._load_state_file()
            ov = dict(saved["plugins"].get(plugin_id) or {})
            if trust_level is not None:
                tl = str(trust_level).strip().lower()
                if tl not in TRUST_LEVELS:
                    raise ValueError(f"[INVALID_INPUT] 无效的信任等级: {trust_level}")
                if tl in ("trusted_builtin", "verified_official", "verified_third_party"):
                    raise ValueError(
                        f"[ACCESS_DENIED] 禁止通过普通接口直接提权至 {tl}，已验证信任等级仅能通过签名校验安装授予"
                    )
                if tl == "blocked":
                    ov["trustLevel"] = "blocked"
                    ov["enabled"] = False
                    ov["authorized"] = False
                elif tl == "unverified_local":
                    ov["trustLevel"] = "unverified_local"
            if authorized is not None:
                ov["authorized"] = bool(authorized)
                if not authorized:
                    ov["enabled"] = False
            if enabled is not None:
                effective_trust = ov.get("trustLevel") or current.get("trustLevel")
                if enabled and effective_trust == "blocked":
                    raise ValueError(f"[ACCESS_DENIED] 插件 {plugin_id} 已被封禁，无法启用")
                ov["enabled"] = bool(enabled)
                if enabled and authorized is None:
                    # 用户显式启用视为授权运行
                    ov["authorized"] = True
            if priority is not None:
                ov["priority"] = max(0, min(1000, int(priority)))
            if config is not None:
                if not isinstance(config, dict):
                    raise ValueError("[INVALID_INPUT] config 必须是对象")
                ov["config"] = copy.deepcopy(config)
            saved["plugins"][plugin_id] = ov
            self._save_state_file(saved)
            self.reload()
            return self.get_plugin(plugin_id, target=target)

    def delete_plugin(self, plugin_id: str) -> dict[str, Any]:
        with self._lock:
            rec = self._plugins.get(plugin_id)
            if not rec:
                raise KeyError(f"插件不存在: {plugin_id}")
            is_builtin = bool((rec.get("_meta") or {}).get("builtin"))
            user_folder = self.user_dir / plugin_id
            if user_folder.is_dir():
                shutil.rmtree(user_folder, ignore_errors=True)
            saved = self._load_state_file()
            saved["plugins"].pop(plugin_id, None)
            self._save_state_file(saved)
            self.reload()
            return {"id": plugin_id, "resetToBuiltin": is_builtin, "deleted": not is_builtin}

    def export_plugin(self, plugin_id: str) -> dict[str, Any]:
        with self._lock:
            rec = self._plugins.get(plugin_id)
            if not rec:
                raise KeyError(f"插件不存在: {plugin_id}")
            exported = {k: copy.deepcopy(v) for k, v in rec.items() if k != "_meta"}
            if not exported.get("script"):
                exported.pop("script", None)
            return exported

    def matching_plugins(
        self,
        *,
        url: str,
        platform: str,
        capability: str,
        target: str = "windows",
    ) -> list[dict[str, Any]]:
        with self._lock:
            hits = [
                copy.deepcopy(rec)
                for rec in self._plugins.values()
                if matches_plugin(rec, url=url, platform=platform, capability=capability, target=target)
            ]
            hits.sort(key=lambda x: (-int(x.get("priority", 0)), str(x.get("id", ""))))
            return hits
