"""在冻结运行环境下于 yt_dlp 导入前挂载可写引擎覆盖目录并支持失败回滚。"""
from __future__ import annotations

import importlib.abc
import importlib.machinery
import importlib.metadata
import json
import os
from pathlib import Path
import re
import sys
from typing import Optional

_OVERRIDE_ROOT_PACKAGES = frozenset({"yt_dlp", "yt_dlp_ejs"})
_activated_dir: Optional[str] = None
_override_error: Optional[str] = None


class _OverrideMetaPathFinder(importlib.abc.MetaPathFinder):
    """在 PyInstaller PyiFrozenFinder 之前优先加载可写覆盖目录中的 yt_dlp / yt_dlp_ejs。"""

    def __init__(self, packages_dir: str) -> None:
        self.packages_dir = packages_dir

    def find_spec(self, fullname: str, path=None, target=None):
        top = fullname.split(".", 1)[0]
        if top not in _OVERRIDE_ROOT_PACKAGES:
            return None
        if path is None:
            search_path = [self.packages_dir]
        else:
            norm_base = os.path.normcase(self.packages_dir)
            search_path = [p for p in path if os.path.normcase(str(p)).startswith(norm_base)]
            if not search_path:
                return None
        return importlib.machinery.PathFinder.find_spec(fullname, search_path, target)

    def find_distributions(self, context=importlib.metadata.DistributionFinder.Context()):
        if context is not None and context.name:
            norm = re.sub(r"[-_.]+", "_", str(context.name)).lower()
            if norm not in _OVERRIDE_ROOT_PACKAGES:
                return ()
            ctx = importlib.metadata.DistributionFinder.Context(name=context.name, path=[self.packages_dir])
        else:
            ctx = importlib.metadata.DistributionFinder.Context(path=[self.packages_dir])
        return importlib.metadata.MetadataPathFinder.find_distributions(ctx)


def _remove_override_finders() -> None:
    sys.meta_path[:] = [f for f in sys.meta_path if not isinstance(f, _OverrideMetaPathFinder)]


def get_state_base_dir() -> Path:
    custom = os.environ.get("OMNI_STATE_DIR", "").strip()
    if custom:
        return Path(custom)
    local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
    if local_app_data:
        return Path(local_app_data) / "OmniDownloader"
    return Path.home() / "AppData" / "Local" / "OmniDownloader"


def get_override_root(state_dir: Optional[Path] = None) -> Path:
    base = Path(state_dir) if state_dir is not None else get_state_base_dir()
    return base / "engine_override"


def get_override_bin_dir(state_dir: Optional[Path] = None) -> Path:
    return get_override_root(state_dir) / "bin"


def read_override_manifest(state_dir: Optional[Path] = None, filename: str = "active.json") -> dict:
    path = get_override_root(state_dir) / filename
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}


def write_override_manifest(data: dict, state_dir: Optional[Path] = None, filename: str = "active.json") -> Path:
    root = get_override_root(state_dir)
    root.mkdir(parents=True, exist_ok=True)
    target = root / filename
    tmp = root / f"{filename}.{os.getpid()}.tmp"
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, target)
    return target


def resolve_deno_path(base_dir: Optional[Path] = None, state_dir: Optional[Path] = None) -> Optional[Path]:
    """优先使用引擎覆盖目录的 deno.exe，再回退程序随附目录。"""
    override_deno = get_override_bin_dir(state_dir) / "deno.exe"
    if override_deno.is_file():
        return override_deno
    root = Path(base_dir) if base_dir is not None else Path(__file__).resolve().parents[1]
    bundled = root / "bin" / "deno.exe"
    return bundled if bundled.is_file() else None


def _promote_staged_manifest(state_dir: Optional[Path] = None) -> None:
    root = get_override_root(state_dir)
    staged_file = root / "staged.json"
    if not staged_file.is_file():
        return
    staged = read_override_manifest(state_dir, "staged.json")
    pkg_dir = str(staged.get("packagesDir") or "").strip()
    if staged.get("status") == "staged" and pkg_dir and Path(pkg_dir).is_dir():
        promoted = dict(staged)
        promoted["status"] = "active"
        write_override_manifest(promoted, state_dir, "active.json")
    staged_file.unlink(missing_ok=True)


def activate_engine_override(state_dir: Optional[Path] = None, *, force_in_test: bool = False) -> Optional[str]:
    """在 PyInstaller PyiFrozenFinder 之前注入已校验的可写 yt-dlp/ejs 包路径。"""
    global _activated_dir
    if (
        not force_in_test
        and "PYTEST_CURRENT_TEST" in os.environ
        and os.environ.get("OMNI_ALLOW_ENGINE_OVERRIDE_IN_TEST") != "1"
    ):
        return None

    _promote_staged_manifest(state_dir)
    manifest = read_override_manifest(state_dir, "active.json")
    if manifest.get("status") != "active":
        return None
    pkg_dir = str(manifest.get("packagesDir") or "").strip()
    if not pkg_dir:
        return None
    pkg_path = Path(pkg_dir)
    if not pkg_path.is_dir() or not (pkg_path / "yt_dlp" / "__init__.py").is_file():
        return None
    resolved = str(pkg_path.resolve())
    while resolved in sys.path:
        sys.path.remove(resolved)
    sys.path.insert(0, resolved)
    _remove_override_finders()
    # PyInstaller 的 PyiFrozenFinder 位于 sys.meta_path 前列（PathFinder 之前），必须在其前插入查找器
    sys.meta_path.insert(0, _OverrideMetaPathFinder(resolved))
    importlib.invalidate_caches()
    _activated_dir = resolved
    return resolved


def verify_override_or_rollback(state_dir: Optional[Path] = None) -> Optional[str]:
    """核验覆盖包可正常导入；若损坏则自动降级回退内置版本。"""
    global _activated_dir, _override_error
    if not _activated_dir:
        return None
    try:
        import yt_dlp

        if not hasattr(yt_dlp, "YoutubeDL"):
            raise ImportError("yt_dlp.YoutubeDL unavailable in override")
        importlib.invalidate_caches()
        return str(getattr(getattr(yt_dlp, "version", None), "__version__", "")) or None
    except Exception as exc:
        _override_error = str(exc)
        _remove_override_finders()
        while _activated_dir in sys.path:
            sys.path.remove(_activated_dir)
        for mod_name in list(sys.modules):
            if (
                mod_name == "yt_dlp"
                or mod_name.startswith("yt_dlp.")
                or mod_name == "yt_dlp_ejs"
                or mod_name.startswith("yt_dlp_ejs.")
            ):
                sys.modules.pop(mod_name, None)
        manifest = read_override_manifest(state_dir, "active.json")
        if manifest:
            manifest["status"] = "failed"
            manifest["lastError"] = str(exc)
            try:
                write_override_manifest(manifest, state_dir, "active.json")
            except Exception:
                pass
        _activated_dir = None
        return None


def get_override_status(state_dir: Optional[Path] = None) -> dict:
    active = read_override_manifest(state_dir, "active.json")
    staged = read_override_manifest(state_dir, "staged.json")
    return {
        "activatedPath": _activated_dir or "",
        "activeVersion": active.get("yt_dlp", "") if active.get("status") == "active" else "",
        "activeEjsVersion": active.get("yt_dlp_ejs", "") if active.get("status") == "active" else "",
        "activeStatus": active.get("status", "none"),
        "stagedVersion": staged.get("yt_dlp", "") if staged.get("status") == "staged" else "",
        "lastError": _override_error or active.get("lastError", ""),
    }


def get_installed_package_version(package_name: str, fallback: str = "0.0.0") -> str:
    """读取当前实际生效引擎包版本，优先命中已加载的可写覆盖包或对应 dist-info。"""
    norm = re.sub(r"[-_.]+", "_", str(package_name or "")).lower()
    if _activated_dir and norm == "yt_dlp":
        mod = sys.modules.get("yt_dlp")
        mod_file = getattr(mod, "__file__", "") or ""
        if mod_file and os.path.normcase(mod_file).startswith(os.path.normcase(_activated_dir)):
            ver = str(getattr(getattr(mod, "version", None), "__version__", "") or "").strip()
            if ver:
                return ver
    try:
        return importlib.metadata.version(package_name)
    except Exception:
        return fallback
