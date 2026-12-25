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
from packaging.version import InvalidVersion, Version

from engine.engine_override import (
    get_installed_package_version,
    get_override_root,
    get_override_status,
    read_override_manifest,
    write_override_manifest,
)

PYPI_PACKAGES = ("yt-dlp", "yt-dlp-ejs")
_ALLOWED_DOWNLOAD_HOSTS = {
    "files.pythonhosted.org",
    "pypi.org",
    "api.github.com",
    "github.com",
    "objects.githubusercontent.com",
    "raw.githubusercontent.com",
}
NIGHTLY_RELEASE_API = "https://api.github.com/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest"
ENGINE_CHANNELS = ("stable", "nightly")
BAD_VERSIONS_FILE = "bad_versions.json"
_CACHE_TTL_SEC = 21600
_cache_lock = threading.Lock()
_update_lock = threading.Lock()
_check_cache: dict[str, tuple[float, dict]] = {}


def _utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _installed_version(package_name: str) -> str:
    return get_installed_package_version(package_name, "0.0.0")


def _version_key(version_text: str) -> tuple:
    try:
        return (1, Version(str(version_text or "")))
    except InvalidVersion:
        return (0, str(version_text or ""))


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


def normalize_channel(channel: Optional[str]) -> str:
    value = str(channel or "").strip().lower()
    return value if value in ENGINE_CHANNELS else "stable"


def read_bad_versions(state_dir: Optional[Path] = None) -> dict:
    data = read_override_manifest(state_dir, BAD_VERSIONS_FILE)
    versions = data.get("versions")
    return versions if isinstance(versions, dict) else {}


def mark_bad_version(version: str, reason: str, state_dir: Optional[Path] = None) -> None:
    clean = str(version or "").strip()
    if not clean:
        return
    versions = read_bad_versions(state_dir)
    versions[clean] = {"reason": str(reason or "")[:400], "at": _utc_now_iso()}
    try:
        write_override_manifest({"versions": versions}, state_dir, BAD_VERSIONS_FILE)
    except Exception:
        pass


def is_bad_version(version: str, state_dir: Optional[Path] = None) -> bool:
    clean = str(version or "").strip()
    return bool(clean) and clean in read_bad_versions(state_dir)


def _updater_proxies(proxy_url: str = "") -> dict:
    """显式配置代理时使用配置代理；未配置时传入 None 映射以禁用环境变量隐式代理。"""
    clean = str(proxy_url or "").strip()
    if clean:
        return _proxies(clean)
    return {"http": None, "https": None}


def _fetch_nightly_release(proxy_url: str = "") -> dict:
    resp = requests.get(
        NIGHTLY_RELEASE_API,
        headers={
            "Accept": "application/vnd.github+json",
            "User-Agent": "OmniDownloader-Updater",
        },
        proxies=_updater_proxies(proxy_url),
        timeout=12,
    )
    resp.raise_for_status()
    payload = resp.json()
    return payload if isinstance(payload, dict) else {}


def _fetch_sha2_sums(url: str, proxy_url: str = "") -> dict[str, str]:
    parsed = urlsplit(url)
    if parsed.scheme != "https" or parsed.hostname not in _ALLOWED_DOWNLOAD_HOSTS:
        raise ValueError("SHA2-256SUMS 下载地址不被允许")
    resp = requests.get(
        url,
        headers={"User-Agent": "OmniDownloader-Updater"},
        proxies=_updater_proxies(proxy_url),
        timeout=12,
    )
    final_url = getattr(resp, "url", None) or url
    final_parsed = urlsplit(final_url)
    if final_parsed.scheme != "https" or final_parsed.hostname not in _ALLOWED_DOWNLOAD_HOSTS:
        raise ValueError("SHA2-256SUMS 重定向至不被允许的主机")
    resp.raise_for_status()
    sums: dict[str, str] = {}
    for line in resp.text.splitlines():
        parts = line.strip().split(None, 1)
        if len(parts) != 2:
            continue
        digest, name = parts[0].strip().lower(), parts[1].strip().lstrip("*")
        if re.fullmatch(r"[0-9a-f]{64}", digest):
            sums[name] = digest
    return sums


def _select_nightly_wheel(payload: dict, proxy_url: str = "") -> Optional[dict]:
    """从 yt-dlp-nightly-builds 最新 Release 中选择可直接挂载的纯 Python 包并带回 SHA-256。"""
    if not isinstance(payload, dict):
        return None
    tag = str(payload.get("tag_name") or "").strip()
    version = tag[1:] if tag.lower().startswith("v") else tag
    assets = payload.get("assets") or []
    if not version or not isinstance(assets, list):
        return None

    def asset_url(item: dict) -> str:
        return str(item.get("browser_download_url") or "")

    def allowed(url: str) -> bool:
        parsed = urlsplit(url)
        return parsed.scheme == "https" and parsed.hostname in _ALLOWED_DOWNLOAD_HOSTS

    wheel = next(
        (a for a in assets if str(a.get("name") or "").endswith("-py3-none-any.whl") and allowed(asset_url(a))),
        None,
    )
    if wheel is None:
        wheel = next(
            (a for a in assets if str(a.get("name") or "").endswith(".whl") and allowed(asset_url(a))),
            None,
        )
    if wheel is None:
        return None
    sums_asset = next(
        (a for a in assets if str(a.get("name") or "").upper().startswith("SHA2-256SUMS") and allowed(asset_url(a))),
        None,
    )
    if sums_asset is None:
        raise ValueError("Nightly Release 缺少 SHA2-256SUMS，拒绝下载")
    sums = _fetch_sha2_sums(asset_url(sums_asset), proxy_url)
    filename = str(wheel.get("name") or "")
    sha256 = sums.get(filename, "").lower()
    if not re.fullmatch(r"[0-9a-f]{64}", sha256):
        raise ValueError(f"Nightly Release 未提供 {filename} 的 SHA2-256SUMS 校验值")
    return {
        "version": version,
        "url": asset_url(wheel),
        "filename": filename,
        "sha256": sha256,
        "size": int(wheel.get("size") or 0),
        "channel": "nightly",
    }


def _smoke_test_staging(pkg_dir: Path, timeout: float = 8.0) -> tuple[bool, str]:
    """在临时 staging 目录加载 yt_dlp / yt_dlp_ejs 并读取版本，失败则不污染当前引擎。"""
    script = (
        "import json, sys\n"
        "sys.path.insert(0, sys.argv[1])\n"
        "import yt_dlp, yt_dlp_ejs\n"
        "print(json.dumps({'yt_dlp': getattr(getattr(yt_dlp, 'version', None), '__version__', ''),"
        " 'ejs': getattr(yt_dlp_ejs, '__version__', '')}))\n"
    )
    if not getattr(sys, "frozen", False):
        import subprocess
        import tempfile

        try:
            with tempfile.TemporaryDirectory() as workdir:
                env = dict(os.environ)
                env.pop("PYTHONPATH", None)
                proc = subprocess.run(
                    [sys.executable, "-c", script, str(pkg_dir)],
                    capture_output=True,
                    text=True,
                    timeout=max(2.0, timeout),
                    cwd=workdir,
                    env=env,
                )
            if proc.returncode != 0:
                return False, (proc.stderr or proc.stdout or "自检进程返回非零").strip()[:400]
            import json as _json
            data = _json.loads(proc.stdout.strip().splitlines()[-1]) if proc.stdout.strip() else {}
            return True, ""
        except Exception as exc:  # noqa: BLE001 - 任何异常都视为自检失败
            return False, str(exc)[:400]

    # 冻结运行时无法执行 -c：用隔离导入校验并还原 sys.modules，避免污染当前引擎
    saved_modules = {k: v for k, v in list(sys.modules.items()) if k == "yt_dlp" or k.startswith(("yt_dlp.", "yt_dlp_ejs"))}
    inserted = False
    try:
        for name in saved_modules:
            sys.modules.pop(name, None)
        sys.path.insert(0, str(pkg_dir))
        inserted = True
        import importlib

        importlib.invalidate_caches()
        import yt_dlp  # noqa: F401
        import yt_dlp_ejs  # noqa: F401

        if not hasattr(yt_dlp, "YoutubeDL"):
            return False, "staging 中的 yt_dlp 缺少 YoutubeDL"
        if not str(getattr(getattr(yt_dlp, "version", None), "__version__", "") or "").strip():
            return False, "staging 中的 yt_dlp 缺少版本信息"
        from engine.auth_policy import check_ejs_compatibility
        ejs_ok, ejs_detail = check_ejs_compatibility(yt_dlp, yt_dlp_ejs)
        if not ejs_ok:
            return False, f"yt-dlp 与 yt-dlp-ejs 不兼容: {ejs_detail}"
        return True, ""
    except Exception as exc:  # noqa: BLE001
        return False, str(exc)[:400]
    finally:
        for name in [k for k in list(sys.modules) if k == "yt_dlp" or k.startswith(("yt_dlp.", "yt_dlp_ejs"))]:
            sys.modules.pop(name, None)
        sys.modules.update(saved_modules)
        if inserted:
            try:
                sys.path.remove(str(pkg_dir))
            except ValueError:
                pass


def _active_engine_state(state_dir: Optional[Path] = None) -> tuple[str, str]:
    """返回 (当前实际生效版本, 该版本来自的通道)。"""
    for name in ("active.json", "staged.json"):
        manifest = read_override_manifest(state_dir, name)
        if name == "active.json" and manifest.get("status") != "active":
            continue
        if name == "staged.json" and manifest.get("status") != "staged":
            continue
        version = str(manifest.get("yt_dlp") or "").strip()
        if version:
            return version, normalize_channel(manifest.get("channel"))
    return _installed_version("yt-dlp"), "stable"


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
    channel: Optional[str] = None,
) -> dict:
    target_channel = normalize_channel(channel)
    # 缓存按「代理 + 通道」隔离：切换通道后不会命中旧通道结果
    cache_key = f"{str(proxy_url or '').strip()}|{target_channel}"
    if not force:
        with _cache_lock:
            cached = _check_cache.get(cache_key)
            if cached and time.monotonic() - cached[0] < _CACHE_TTL_SEC:
                data = dict(cached[1])
                data["hasActiveTasks"] = bool(has_active_tasks)
                data.update(_runtime_override_fields(state_dir))
                return data

    current_ytdlp, current_channel = _active_engine_state(state_dir)
    current_ejs = _installed_version("yt-dlp-ejs")
    ytdlp_wheel = None
    if target_channel == "nightly":
        ytdlp_wheel = _select_nightly_wheel(_fetch_nightly_release(proxy_url), proxy_url)
    if ytdlp_wheel is None:
        ytdlp_wheel = _select_wheel_from_pypi(_fetch_pypi_metadata("yt-dlp", proxy_url))
    ejs_wheel = _select_wheel_from_pypi(_fetch_pypi_metadata("yt-dlp-ejs", proxy_url))

    latest_ytdlp = ytdlp_wheel["version"] if ytdlp_wheel else current_ytdlp
    latest_ejs = ejs_wheel["version"] if ejs_wheel else current_ejs
    blacklisted = is_bad_version(latest_ytdlp, state_dir)
    # 显式切通道视为版本变更：允许 nightly → stable 的回落，不受仅递增限制
    channel_switched = target_channel != current_channel and latest_ytdlp != current_ytdlp
    ytdlp_newer = (is_newer_version(current_ytdlp, latest_ytdlp) or channel_switched) and not blacklisted
    ejs_newer = is_newer_version(current_ejs, latest_ejs)

    result = {
        "channel": target_channel,
        "currentYtDlp": current_ytdlp,
        "latestYtDlp": latest_ytdlp,
        "currentEjs": current_ejs,
        "latestEjs": latest_ejs,
        "ytDlpUpdateAvailable": ytdlp_newer,
        "ejsUpdateAvailable": ejs_newer,
        "updateAvailable": ytdlp_newer or ejs_newer,
        "ytDlpWheel": ytdlp_wheel,
        "ejsWheel": ejs_wheel,
        "currentChannel": current_channel,
        "channelSwitched": channel_switched,
        "blacklisted": blacklisted,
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
    parsed = urlsplit(url)
    if parsed.scheme != "https" or parsed.hostname not in _ALLOWED_DOWNLOAD_HOSTS:
        raise ValueError("更新包下载地址不被允许")
    expected = str(wheel_meta["sha256"]).lower()
    hasher = hashlib.sha256()
    with requests.get(
        url,
        headers={"User-Agent": "OmniDownloader-Updater"},
        proxies=_updater_proxies(proxy_url),
        stream=True,
        timeout=30,
    ) as resp:
        final_url = getattr(resp, "url", None) or url
        final_parsed = urlsplit(final_url)
        if final_parsed.scheme != "https" or final_parsed.hostname not in _ALLOWED_DOWNLOAD_HOSTS:
            raise ValueError("更新包重定向至不被允许的主机")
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
    channel: Optional[str] = None,
) -> dict:
    """下载、SHA-256 校验并准备或激活新版 yt-dlp / yt-dlp-ejs；活动下载期间仅暂存待重启。"""
    target_channel = normalize_channel(channel)
    if not _update_lock.acquire(blocking=False):
        return {
            "status": "busy",
            "restartRequired": False,
            "hasActiveTasks": bool(check_active_fn and check_active_fn()),
            "channel": target_channel,
            **_runtime_override_fields(state_dir),
        }

    try:
        has_active = bool(check_active_fn and check_active_fn())
        info = check_engine_updates(
            proxy_url=proxy_url,
            force=True,
            state_dir=state_dir,
            has_active_tasks=has_active,
            channel=target_channel,
        )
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

            if info.get("ytDlpWheel") and not (staging_pkg / "yt_dlp" / "__init__.py").is_file():
                raise ValueError("解压后的 yt_dlp 目录结构不完整")
            if info.get("ejsWheel") and not (staging_pkg / "yt_dlp_ejs" / "__init__.py").is_file():
                raise ValueError("解压后的 yt_dlp_ejs 目录结构不完整")

            # Retain the active override when only one wheel is available. The
            # other package otherwise falls back to the bundled distribution.
            active = read_override_manifest(state_dir, "active.json")
            active_packages = Path(str(active.get("packagesDir") or ""))
            if active.get("status") == "active" and active_packages.is_dir():
                for name in ("yt_dlp", "yt_dlp_ejs"):
                    source = active_packages / name
                    if not (staging_pkg / name).exists() and source.is_dir():
                        shutil.copytree(source, staging_pkg / name)
                        for metadata in active_packages.glob(name + "-*.dist-info"):
                            shutil.copytree(metadata, staging_pkg / metadata.name)

            # 双槽位 staging：原子替换 active.json 前先跑一次隔离冒烟自检
            smoke_ok, smoke_detail = _smoke_test_staging(staging_pkg)
            if not smoke_ok:
                mark_bad_version(target_ytdlp, smoke_detail, state_dir)
                raise ValueError(f"引擎自检失败，已保留当前运行版本: {smoke_detail}")

            if version_dir.exists():
                shutil.rmtree(version_dir, ignore_errors=True)
            version_dir.mkdir(parents=True, exist_ok=True)
            shutil.move(str(staging_pkg), str(pkg_dir))
        finally:
            shutil.rmtree(staging_dir, ignore_errors=True)

        manifest = {
            "status": "active",
            "yt_dlp": target_ytdlp,
            "yt_dlp_ejs": target_ejs,
            "packagesDir": str(pkg_dir.resolve()),
            "versionTag": version_tag,
            "channel": target_channel,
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
                "channel": target_channel,
            }

        # 保留上一可用槽位，供启动激活失败时自动回滚
        previous = read_override_manifest(state_dir, "active.json")
        if previous.get("status") == "active" and str(previous.get("yt_dlp") or "") != target_ytdlp:
            previous_dir = Path(str(previous.get("packagesDir") or ""))
            if previous_dir.is_dir():
                write_override_manifest(previous, state_dir, "previous.json")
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
            "channel": target_channel,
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
