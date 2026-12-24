"""共享核心规范（JSON Specs）加载、校验、用户覆写与热重载。"""

from __future__ import annotations

import copy
import json
import os
import threading
import uuid
from pathlib import Path
from typing import Any, Optional

from . import find_omni_core_root
from .host_bridge import resolve_state_dir

VALID_SPEC_FILES = {
    "core_manifest": "core_manifest.json",
    "platforms": "platforms.json",
    "error_catalog": "error_catalog.json",
    "policies": "policies.json",
    "plugin_schema": "plugin_schema.json",
}

EDITABLE_SPECS = ("platforms", "error_catalog", "policies")
MAX_SPEC_BYTES = 1024 * 1024


def _atomic_write_json(path: Path, data: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    raw = json.dumps(data, ensure_ascii=False, indent=2).encode("utf-8")
    if len(raw) > MAX_SPEC_BYTES:
        raise ValueError("[INVALID_INPUT] 规范文件超过 1MB 上限")
    tmp = path.with_name(f"{path.name}.{uuid.uuid4().hex}.tmp")
    try:
        with tmp.open("wb") as stream:
            stream.write(raw)
            stream.flush()
            os.fsync(stream.fileno())
        tmp.replace(path)
    finally:
        tmp.unlink(missing_ok=True)


def validate_spec_payload(spec_id: str, payload: Any) -> dict[str, Any]:
    """对用户编辑的核心规范进行强结构校验，防止破坏解析与路由。"""
    if spec_id not in EDITABLE_SPECS:
        raise ValueError(f"[INVALID_INPUT] 规范 {spec_id} 不允许在线编辑")
    if not isinstance(payload, dict):
        raise ValueError("[INVALID_INPUT] 规范内容必须是 JSON 对象")

    if spec_id == "platforms":
        platforms = payload.get("platforms")
        if not isinstance(platforms, list) or not platforms:
            raise ValueError("[INVALID_INPUT] platforms.json 必须包含非空 platforms 数组")
        seen_ids: set[str] = set()
        for item in platforms:
            if not isinstance(item, dict):
                raise ValueError("[INVALID_INPUT] 平台条目必须是对象")
            pid = str(item.get("id") or "").strip()
            name = str(item.get("name") or "").strip()
            hosts = item.get("hosts")
            if not pid or not name or not isinstance(hosts, list):
                raise ValueError("[INVALID_INPUT] 每个平台必须提供 id、name 与 hosts 数组")
            if pid in seen_ids:
                raise ValueError(f"[INVALID_INPUT] 存在重复平台 id: {pid}")
            seen_ids.add(pid)
    elif spec_id == "error_catalog":
        errors = payload.get("errors")
        if not isinstance(errors, dict) or not errors:
            raise ValueError("[INVALID_INPUT] error_catalog.json 必须包含非空 errors 映射")
        for key, entry in errors.items():
            if not isinstance(entry, dict) or not isinstance(entry.get("numericCode"), int):
                raise ValueError(f"[INVALID_INPUT] 错误码 {key} 缺少合法整数 numericCode")
    elif spec_id == "policies":
        router = payload.get("router")
        limits = payload.get("limits")
        if not isinstance(router, dict) or not isinstance(limits, dict):
            raise ValueError("[INVALID_INPUT] policies.json 必须包含 router 与 limits 对象")
        timeout_ms = int(limits.get("maxPluginTimeoutMs", 15000))
        if timeout_ms < 500 or timeout_ms > 120000:
            raise ValueError("[INVALID_INPUT] maxPluginTimeoutMs 必须在 500 到 120000 之间")

    return payload


class SpecStore:
    """统一管理内置规范与用户覆写，支持热重载与一键恢复默认。"""

    def __init__(self, *, core_root: Optional[Path] = None, state_dir: Optional[Path] = None):
        self.core_root = Path(core_root) if core_root else find_omni_core_root()
        self.specs_dir = self.core_root / "specs"
        self.state_dir = resolve_state_dir(state_dir)
        self.override_dir = self.state_dir / "omni_core" / "specs"
        self.override_dir.mkdir(parents=True, exist_ok=True)
        self._lock = threading.RLock()
        self._cache: dict[str, dict[str, Any]] = {}
        self._generation = 0

    @property
    def generation(self) -> int:
        return self._generation

    def _default_path(self, spec_id: str) -> Path:
        filename = VALID_SPEC_FILES.get(spec_id)
        if not filename:
            raise KeyError(f"未知核心规范: {spec_id}")
        return self.specs_dir / filename

    def _override_path(self, spec_id: str) -> Path:
        filename = VALID_SPEC_FILES.get(spec_id)
        if not filename:
            raise KeyError(f"未知核心规范: {spec_id}")
        return self.override_dir / filename

    def has_override(self, spec_id: str) -> bool:
        return spec_id in VALID_SPEC_FILES and self._override_path(spec_id).is_file()

    def get_default_spec(self, spec_id: str) -> dict[str, Any]:
        path = self._default_path(spec_id)
        if not path.is_file():
            return {}
        return json.loads(path.read_text("utf-8"))

    def get_spec(self, spec_id: str) -> dict[str, Any]:
        with self._lock:
            if spec_id in self._cache:
                return copy.deepcopy(self._cache[spec_id])
            override = self._override_path(spec_id)
            data: Optional[dict[str, Any]] = None
            if override.is_file():
                try:
                    loaded = json.loads(override.read_text("utf-8"))
                    if spec_id in EDITABLE_SPECS:
                        validate_spec_payload(spec_id, loaded)
                    data = loaded
                except Exception:
                    data = None
            if data is None:
                data = self.get_default_spec(spec_id)
            self._cache[spec_id] = data
            return copy.deepcopy(data)

    def list_specs(self) -> list[dict[str, Any]]:
        manifest = self.get_spec("core_manifest")
        meta_by_id = {
            item["id"]: item
            for item in (manifest.get("editableSpecs") or [])
            if isinstance(item, dict) and item.get("id")
        }
        result: list[dict[str, Any]] = []
        for spec_id in EDITABLE_SPECS:
            meta = meta_by_id.get(spec_id, {})
            current = self.get_spec(spec_id)
            result.append({
                "id": spec_id,
                "file": VALID_SPEC_FILES[spec_id],
                "title": meta.get("title", spec_id),
                "description": meta.get("description", ""),
                "editable": True,
                "overridden": self.has_override(spec_id),
                "version": current.get("version", 1),
                "schema": current.get("schema", ""),
            })
        return result

    def save_override(self, spec_id: str, payload: dict[str, Any]) -> dict[str, Any]:
        validated = validate_spec_payload(spec_id, payload)
        with self._lock:
            _atomic_write_json(self._override_path(spec_id), validated)
            self._cache[spec_id] = copy.deepcopy(validated)
            self._generation += 1
        return copy.deepcopy(validated)

    def reset_override(self, spec_id: str) -> dict[str, Any]:
        if spec_id not in EDITABLE_SPECS:
            raise ValueError(f"[INVALID_INPUT] 规范 {spec_id} 不支持重置")
        with self._lock:
            override = self._override_path(spec_id)
            override.unlink(missing_ok=True)
            self._cache.pop(spec_id, None)
            self._generation += 1
            return self.get_spec(spec_id)

    def reload(self) -> int:
        with self._lock:
            self._cache.clear()
            self._generation += 1
            return self._generation
