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
    """优先使用引擎覆盖目录的 deno.exe，再依次回退 _MEIPASS、程序目录与系统 PATH。"""
    import shutil

    override_deno = get_override_bin_dir(state_dir) / "deno.exe"
    if override_deno.is_file():
        return override_deno

    candidates = []
    if base_dir is not None:
        candidates.append(Path(base_dir) / "bin" / "deno.exe")
    meipass = getattr(sys, "_MEIPASS", None)
    if meipass:
        candidates.append(Path(meipass) / "bin" / "deno.exe")
    exe_dir = Path(sys.executable).resolve().parent
    candidates.extend([
        exe_dir / "bin" / "deno.exe",
        exe_dir / "_internal" / "bin" / "deno.exe",
        Path(__file__).resolve().parents[1] / "bin" / "deno.exe",
    ])
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    system_deno = shutil.which("deno")
    return Path(system_deno) if system_deno else None


BAD_VERSIONS_FILE = "bad_versions.json"


def read_bad_versions(state_dir: Optional[Path] = None) -> dict:
    data = read_override_manifest(state_dir, BAD_VERSIONS_FILE)
    versions = data.get("versions")
    return versions if isinstance(versions, dict) else {}


def mark_bad_version(version: str, reason: str, state_dir: Optional[Path] = None) -> None:
    clean = str(version or "").strip()
    if not clean:
        return
    versions = read_bad_versions(state_dir)
    versions[clean] = {"reason": str(reason or "")[:400]}
    try:
        write_override_manifest({"versions": versions}, state_dir, BAD_VERSIONS_FILE)
    except Exception:
        pass


def _deactivate_override() -> None:
    global _activated_dir
    _remove_override_finders()
    if _activated_dir:
        while _activated_dir in sys.path:
            sys.path.remove(_activated_dir)
    for mod_name in list(sys.modules):
        if mod_name == "yt_dlp" or mod_name.startswith("yt_dlp.") or mod_name == "yt_dlp_ejs" or mod_name.startswith("yt_dlp_ejs."):
            sys.modules.pop(mod_name, None)
    _activated_dir = None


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
    if not pkg_path.is_dir() or not any((pkg_path / name / "__init__.py").is_file() for name in _OVERRIDE_ROOT_PACKAGES):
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

    error = _validate_override_import(resolved)
    if error is not None:
        return _rollback_after_activation_failure(state_dir, manifest, error)
    return resolved


def _validate_override_import(expected_dir: str) -> Optional[str]:
    """激活后校验覆盖包可导入。

    为避免反复卸载/重载正在运行的引擎（会破坏其内部对 urllib3/requests 的一次性补丁），
    非冻结环境下始终用独立子进程验证；冻结环境且引擎已加载时推迟到下次启动生效。
    """
    if not getattr(sys, "frozen", False):
        import subprocess
        import tempfile

        script = (
            "import sys; sys.path.insert(0, sys.argv[1]); "
            "import yt_dlp; assert hasattr(yt_dlp, 'YoutubeDL')"
        )
        try:
            with tempfile.TemporaryDirectory() as workdir:
                env = dict(os.environ)
                env.pop("PYTHONPATH", None)
                proc = subprocess.run(
                    [sys.executable, "-c", script, str(expected_dir)],
                    capture_output=True,
                    text=True,
                    timeout=8,
                    cwd=workdir,
                    env=env,
                )
            if proc.returncode != 0:
                return (proc.stderr or proc.stdout or "覆盖包导入失败").strip()[:400]
            return None
        except Exception as exc:  # noqa: BLE001
            return str(exc)[:400]

    if "yt_dlp" in sys.modules:
        # 冻结运行时且引擎已加载：无法安全重载，推迟到下次启动生效
        return None
    try:
        import yt_dlp  # noqa: F401

        if not hasattr(yt_dlp, "YoutubeDL"):
            raise ImportError("yt_dlp.YoutubeDL unavailable in override")
        return None
    except Exception as exc:  # noqa: BLE001
        return str(exc)


def _rollback_after_activation_failure(state_dir: Optional[Path], manifest: dict, error: str, *, allow_previous: bool = True) -> Optional[str]:
    """激活失败：拉黑坏版本，优先回滚到上一可用槽位，否则回退内置冻结版。"""
    global _override_error, _activated_dir
    _override_error = error
    version = str(manifest.get("yt_dlp") or "")
    _deactivate_override()
    mark_bad_version(version, error, state_dir)

    previous = read_override_manifest(state_dir, "previous.json")
    previous_dir = Path(str(previous.get("packagesDir") or ""))
    if (
        allow_previous
        and previous.get("status") == "active"
        and previous_dir.is_dir()
        and any((previous_dir / name / "__init__.py").is_file() for name in _OVERRIDE_ROOT_PACKAGES)
    ):
        try:
            write_override_manifest(previous, state_dir, "active.json")
        except Exception:
            pass
        restored = activate_engine_override(state_dir=state_dir, force_in_test=True)
        if restored:
            return restored
        manifest = read_override_manifest(state_dir, "active.json")
        return _rollback_after_activation_failure(state_dir, manifest, error, allow_previous=False)

    failed = dict(manifest)
    failed["status"] = "failed"
    failed["lastError"] = error
    try:
        write_override_manifest(failed, state_dir, "active.json")
    except Exception:
        pass
    _activated_dir = None
    return None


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
