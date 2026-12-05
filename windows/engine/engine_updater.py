"""下载引擎（yt-dlp 与 yt-dlp-ejs）纯 Python 在线检测、校验下载与热切换管理。"""
from __future__ import annotations

from datetime import datetime, timezone
import hashlib
import importlib.metadata
import os
from pathlib import Path
import re
import shutil
import sys
import threading
import time
from typing import Callable, Optional
from urllib.parse import urlsplit
import zipfile
import requests

from engine.engine_override import (
    get_installed_package_version,
    get_override_root,
    get_override_status,
    read_override_manifest,
    write_override_manifest,
)

PYPI_PACKAGES = ("yt-dlp", "yt-dlp-ejs")
_ALLOWED_DOWNLOAD_HOSTS = {"files.pythonhosted.org", "pypi.org"}
_CACHE_TTL_SEC = 21600
_cache_lock = threading.Lock()
_update_lock = threading.Lock()
_check_cache: dict[str, tuple[float, dict]] = {}


def _utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _installed_version(package_name: str) -> str:
    return get_installed_package_version(package_name, "0.0.0")


def _version_key(version_text: str) -> tuple:
    cleaned = re.sub(r"[^0-9A-Za-z.+-]", "", str(version_text or ""))
    tokens = re.findall(r"\d+|[A-Za-z]+", cleaned)
    parts: list[tuple[int, object]] = []
    for tok in tokens:
        if tok.isdigit():
            parts.append((1, int(tok)))
        else:
            parts.append((0, tok.lower()))
    return tuple(parts)


def is_newer_version(current: str, candidate: str) -> bool:
    if not candidate:
        return False
    if not current or current == "0.0.0":
        return True
    return _version_key(candidate) > _version_key(current)


def _matches_python_spec(requires_python: Optional[str], py_version: Optional[tuple[int, int, int]] = None) -> bool:
    if not requires_python or not str(requires_python).strip():
        return True
    current = py_version or (sys.version_info.major, sys.version_info.minor, sys.version_info.micro)
    clauses = [c.strip() for c in str(requires_python).split(",") if c.strip()]
    for clause in clauses:
        m = re.fullmatch(r"(>=|<=|!=|==|>|<)\s*(\d+(?:\.\d+){0,2})(?:\.\*)?", clause)
        if not m:
            continue
        op, raw_ver = m.groups()
        nums = [int(x) for x in raw_ver.split(".")]
        while len(nums) < 3:
            nums.append(0)
        target = tuple(nums[:3])
        if op == ">=" and not (current >= target):
            return False
        if op == "<=" and not (current <= target):
            return False
        if op == ">" and not (current > target):
            return False
        if op == "<" and not (current < target):
            return False
        if op == "==" and current[:len(raw_ver.split("."))] != target[:len(raw_ver.split("."))]:
            return False
        if op == "!=" and current[:len(raw_ver.split("."))] == target[:len(raw_ver.split("."))]:
            return False
    return True


def _proxies(proxy_url: str) -> Optional[dict[str, str]]:
    clean = str(proxy_url or "").strip()
    if not clean:
        return None
    return {"http": clean, "https": clean}


def _select_wheel_from_pypi(payload: dict, py_version: Optional[tuple[int, int, int]] = None) -> Optional[dict]:
    if not isinstance(payload, dict):
        return None
    releases = payload.get("releases") or {}
    info = payload.get("info") or {}
    preferred = str(info.get("version") or "").strip()
    candidates = [v for v in releases.keys() if re.fullmatch(r"\d+(?:\.\d+)+(?:[a-zA-Z0-9.+-]*)?", v)]
    ordered = sorted(candidates, key=_version_key, reverse=True)
    if preferred and preferred in releases and preferred not in ordered:
        ordered.insert(0, preferred)
    elif preferred and preferred in ordered:
        ordered.remove(preferred)
        ordered.insert(0, preferred)

    for version in ordered:
        files = releases.get(version) or []
        for f in files:
            if f.get("yanked"):
                continue
            filename = str(f.get("filename") or "")
            if not filename.endswith("-py3-none-any.whl"):
                continue
            if not _matches_python_spec(f.get("requires_python") or info.get("requires_python"), py_version):
                continue
            url = str(f.get("url") or "")
            sha256 = str((f.get("digests") or {}).get("sha256") or "").lower()
            parsed = urlsplit(url)
            if parsed.scheme != "https" or parsed.hostname not in _ALLOWED_DOWNLOAD_HOSTS:
                continue
            if not re.fullmatch(r"[0-9a-f]{64}", sha256):
                continue
            return {
                "version": version,
                "url": url,
                "filename": filename,
                "sha256": sha256,
                "size": int(f.get("size") or 0),
            }
    return None


def _fetch_pypi_metadata(package_name: str, proxy_url: str = "") -> dict:
    resp = requests.get(
        f"https://pypi.org/pypi/{package_name}/json",
        headers={"Accept": "application/json", "User-Agent": "OmniDownloader-Updater"},
        proxies=_proxies(proxy_url),
        timeout=12,
    )
    resp.raise_for_status()
    return resp.json()


def check_engine_updates(
    proxy_url: str = "",
    force: bool = False,
    state_dir: Optional[Path] = None,
    has_active_tasks: bool = False,
) -> dict:
    cache_key = str(proxy_url or "").strip()
    if not force:
        with _cache_lock:
            cached = _check_cache.get(cache_key)
            if cached and time.monotonic() - cached[0] < _CACHE_TTL_SEC:
                data = dict(cached[1])
                data["hasActiveTasks"] = bool(has_active_tasks)
                data.update(_runtime_override_fields(state_dir))
                return data

    current_ytdlp = _installed_version("yt-dlp")
    current_ejs = _installed_version("yt-dlp-ejs")
    ytdlp_wheel = _select_wheel_from_pypi(_fetch_pypi_metadata("yt-dlp", proxy_url))
    ejs_wheel = _select_wheel_from_pypi(_fetch_pypi_metadata("yt-dlp-ejs", proxy_url))

    latest_ytdlp = ytdlp_wheel["version"] if ytdlp_wheel else current_ytdlp
    latest_ejs = ejs_wheel["version"] if ejs_wheel else current_ejs
    ytdlp_newer = is_newer_version(current_ytdlp, latest_ytdlp)
    ejs_newer = is_newer_version(current_ejs, latest_ejs)

    result = {
        "currentYtDlp": current_ytdlp,
        "latestYtDlp": latest_ytdlp,
        "currentEjs": current_ejs,
        "latestEjs": latest_ejs,
        "ytDlpUpdateAvailable": ytdlp_newer,
        "ejsUpdateAvailable": ejs_newer,
        "updateAvailable": ytdlp_newer or ejs_newer,
        "ytDlpWheel": ytdlp_wheel,
        "ejsWheel": ejs_wheel,
        "lastCheckedAt": _utc_now_iso(),
        "hasActiveTasks": bool(has_active_tasks),
        "isUpdating": _update_lock.locked(),
    }
    result.update(_runtime_override_fields(state_dir))
    with _cache_lock:
        _check_cache[cache_key] = (time.monotonic(), dict(result))
    return result


def _runtime_override_fields(state_dir: Optional[Path] = None) -> dict:
    st = get_override_status(state_dir)
    return {
        "activeOverrideVersion": st["activeVersion"],
        "activeOverrideEjsVersion": st["activeEjsVersion"],
        "stagedVersion": st["stagedVersion"],
        "overrideStatus": st["activeStatus"],
        "lastError": st["lastError"],
    }


def _safe_extract_wheel(wheel_path: Path, target_dir: Path) -> None:
    resolved_target = target_dir.resolve()
    with zipfile.ZipFile(wheel_path, "r") as zf:
        for member in zf.infolist():
            rel = Path(member.filename)
            if rel.is_absolute() or ".." in rel.parts:
                raise ValueError(f"不安全的 wheel 路径条目: {member.filename}")
            dest = (resolved_target / rel).resolve()
            if resolved_target != dest and resolved_target not in dest.parents:
                raise ValueError(f"检测到越界写入路径: {member.filename}")
        for member in zf.infolist():
            if member.is_dir():
                (resolved_target / member.filename).mkdir(parents=True, exist_ok=True)
                continue
            dest = (resolved_target / member.filename).resolve()
            dest.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(member, "r") as src, open(dest, "wb") as dst:
                shutil.copyfileobj(src, dst)


def _download_verified_wheel(wheel_meta: dict, dest_path: Path, proxy_url: str = "") -> None:
    url = str(wheel_meta["url"])
    expected = str(wheel_meta["sha256"]).lower()
    hasher = hashlib.sha256()
    with requests.get(
        url,
        headers={"User-Agent": "OmniDownloader-Updater"},
        proxies=_proxies(proxy_url),
        stream=True,
        timeout=30,
    ) as resp:
        resp.raise_for_status()
        dest_path.parent.mkdir(parents=True, exist_ok=True)
        with open(dest_path, "wb") as fp:
            for chunk in resp.iter_content(chunk_size=65536):
                if chunk:
                    fp.write(chunk)
                    hasher.update(chunk)
    actual = hasher.hexdigest().lower()
    if actual != expected:
        dest_path.unlink(missing_ok=True)
        raise ValueError(f"{wheel_meta.get('filename')} SHA-256 校验失败")


def _prune_old_versions(versions_root: Path, keep_names: set[str]) -> None:
    if not versions_root.is_dir():
        return
    dirs = sorted([d for d in versions_root.iterdir() if d.is_dir()], key=lambda p: p.stat().st_mtime, reverse=True)
    kept = 0
    for d in dirs:
        if d.name in keep_names or kept < 2:
            if d.name not in keep_names:
                kept += 1
            continue
        shutil.rmtree(d, ignore_errors=True)


def apply_engine_update(
    proxy_url: str = "",
    check_active_fn: Optional[Callable[[], bool]] = None,
    state_dir: Optional[Path] = None,
) -> dict:
    """下载、SHA-256 校验并准备或激活新版 yt-dlp / yt-dlp-ejs；活动下载期间仅暂存待重启。"""
    if not _update_lock.acquire(blocking=False):
        return {
            "status": "busy",
            "restartRequired": False,
            "hasActiveTasks": bool(check_active_fn and check_active_fn()),
            **_runtime_override_fields(state_dir),
        }

    try:
        has_active = bool(check_active_fn and check_active_fn())
        info = check_engine_updates(proxy_url=proxy_url, force=True, state_dir=state_dir, has_active_tasks=has_active)
        if not info.get("updateAvailable"):
            staged = read_override_manifest(state_dir, "staged.json")
            if staged.get("status") == "staged" and Path(str(staged.get("packagesDir") or "")).is_dir():
                if not has_active:
                    promoted = dict(staged)
                    promoted["status"] = "active"
                    write_override_manifest(promoted, state_dir, "active.json")
                    (get_override_root(state_dir) / "staged.json").unlink(missing_ok=True)
                    return {
                        "status": "ready_to_restart",
                        "restartRequired": True,
                        "hasActiveTasks": False,
                        "ytDlp": promoted.get("yt_dlp", info["latestYtDlp"]),
                        "ejs": promoted.get("yt_dlp_ejs", info["latestEjs"]),
                        "stagedVersion": "",
                        "activeOverrideVersion": promoted.get("yt_dlp", ""),
                    }
            return {
                "status": "up_to_date",
                "restartRequired": False,
                "hasActiveTasks": has_active,
                "ytDlp": info["currentYtDlp"],
                "ejs": info["currentEjs"],
                **_runtime_override_fields(state_dir),
            }

        target_ytdlp = info["latestYtDlp"]
        target_ejs = info["latestEjs"]
        version_tag = f"{target_ytdlp}+{target_ejs}"
        override_root = get_override_root(state_dir)
        versions_root = override_root / "versions"
        version_dir = versions_root / version_tag
        pkg_dir = version_dir / "packages"
        staging_dir = override_root / f"staging-{int(time.time() * 1000)}"
        staging_pkg = staging_dir / "packages"

        try:
            staging_pkg.mkdir(parents=True, exist_ok=True)
            wheels_dir = staging_dir / "wheels"
            for key in ("ytDlpWheel", "ejsWheel"):
                wheel = info.get(key)
                if not wheel:
                    continue
                whl_path = wheels_dir / wheel["filename"]
                _download_verified_wheel(wheel, whl_path, proxy_url=proxy_url)
                _safe_extract_wheel(whl_path, staging_pkg)

            if not (staging_pkg / "yt_dlp" / "__init__.py").is_file():
                raise ValueError("解压后的 yt_dlp 目录结构不完整")

            if version_dir.exists():
                shutil.rmtree(version_dir, ignore_errors=True)
            version_dir.parent.mkdir(parents=True, exist_ok=True)
            shutil.move(str(staging_pkg), str(pkg_dir))
        finally:
            shutil.rmtree(staging_dir, ignore_errors=True)

        manifest = {
            "status": "active",
            "yt_dlp": target_ytdlp,
            "yt_dlp_ejs": target_ejs,
            "packagesDir": str(pkg_dir.resolve()),
            "versionTag": version_tag,
            "updatedAt": _utc_now_iso(),
            "lastError": "",
        }
        has_active_now = bool(check_active_fn and check_active_fn())
        if has_active_now:
            staged_manifest = dict(manifest)
            staged_manifest["status"] = "staged"
            write_override_manifest(staged_manifest, state_dir, "staged.json")
            return {
                "status": "deferred_active_tasks",
                "restartRequired": False,
                "hasActiveTasks": True,
                "ytDlp": info["currentYtDlp"],
                "ejs": info["currentEjs"],
                "stagedVersion": target_ytdlp,
                "latestYtDlp": target_ytdlp,
                "latestEjs": target_ejs,
            }

        write_override_manifest(manifest, state_dir, "active.json")
        (override_root / "staged.json").unlink(missing_ok=True)
        _prune_old_versions(versions_root, {version_tag})
        with _cache_lock:
            _check_cache.clear()
        return {
            "status": "ready_to_restart",
            "restartRequired": True,
            "hasActiveTasks": False,
            "ytDlp": target_ytdlp,
            "ejs": target_ejs,
            "activeOverrideVersion": target_ytdlp,
            "stagedVersion": "",
        }
    finally:
        _update_lock.release()


def rollback_engine_override(state_dir: Optional[Path] = None) -> dict:
    override_root = get_override_root(state_dir)
    (override_root / "staged.json").unlink(missing_ok=True)
    current = read_override_manifest(state_dir, "active.json")
    if current:
        current["status"] = "disabled"
        current["updatedAt"] = _utc_now_iso()
        write_override_manifest(current, state_dir, "active.json")
    with _cache_lock:
        _check_cache.clear()
    return {"status": "rolled_back", "restartRequired": True, **_runtime_override_fields(state_dir)}
