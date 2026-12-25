"""OmniCore V2 统一扩展安装事务、完整性校验、版本共存、回滚、崩溃恢复与组件源归一化（Section 13）。"""

from __future__ import annotations

import copy
import hashlib
import hmac
import json
import os
import platform as py_platform
import shutil
import threading
import time
import uuid
from pathlib import Path
from typing import Any, Callable, Optional

from .plugin_models import (
    MAX_SCRIPT_BYTES,
    normalize_plugin_manifest,
    validate_safe_relative_entry,
)
from .plugin_store import PluginStore, _atomic_write_bytes, _atomic_write_json
from .security import CODE_PLUGIN_KINDS, TRUST_LEVELS


def compare_versions(left: str, right: str) -> int:
    """按点/短横线分段比较版本号，数字段按数值比较，非数字段按字典序忽略大小写比较。"""
    def _split(val: str) -> list[str]:
        cleaned = str(val or "").strip().lstrip("vV")
        parts: list[str] = []
        buf = ""
        for ch in cleaned:
            if ch in ".-+":
                if buf:
                    parts.append(buf)
                    buf = ""
            else:
                buf += ch
        if buf:
            parts.append(buf)
        return parts or ["0"]

    a = _split(left)
    b = _split(right)
    for i in range(max(len(a), len(b))):
        av = a[i] if i < len(a) else "0"
        bv = b[i] if i < len(b) else "0"
        if av.isdigit() and bv.isdigit():
            ai, bi = int(av), int(bv)
            if ai != bi:
                return -1 if ai < bi else 1
        else:
            al, bl = av.lower(), bv.lower()
            if al != bl:
                return -1 if al < bl else 1
    return 0


def detect_host_arch(target: str = "windows") -> str:
    machine = (py_platform.machine() or "").lower()
    arch_part = "arm64" if ("arm" in machine or "aarch64" in machine) else "x64"
    prefix = {"windows": "win", "android": "android", "ios": "ios"}.get(target, target)
    return f"{prefix}-{arch_part}"


def canonical_payload_bytes(manifest: dict[str, Any], script_text: Optional[str]) -> bytes:
    """计算扩展主体完整性摘要所用的规范字节流。"""
    if script_text is not None and str(script_text) != "":
        return str(script_text).encode("utf-8")
    decl = manifest.get("declarative")
    if isinstance(decl, dict):
        return json.dumps(decl, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
    core_view = {
        k: v
        for k, v in manifest.items()
        if k not in ("sha256", "signature", "trustLevel", "authorized", "enabled", "_meta")
    }
    return json.dumps(core_view, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")


def compute_payload_sha256(manifest: dict[str, Any], script_text: Optional[str]) -> str:
    return hashlib.sha256(canonical_payload_bytes(manifest, script_text)).hexdigest()


def verify_integrity_and_signature(
    manifest: dict[str, Any],
    script_text: Optional[str],
    *,
    trusted_hmac_keys: Optional[dict[str, tuple[str, str]]] = None,
) -> tuple[str, str, bool]:
    """校验扩展 SHA-256 与可选 HMAC 签名，返回 (actual_sha256, resolved_trust_level, signature_verified)。

    `trusted_hmac_keys` 格式: `{key_id: (secret_key, "verified_official" | "verified_third_party")}`。
    任何未通过加密签名验证的外部扩展绝不可自称 `verified_official` / `verified_third_party` / `trusted_builtin`。
    """
    actual_sha = compute_payload_sha256(manifest, script_text)
    declared_sha = str(manifest.get("sha256") or "").strip().lower()
    if declared_sha and not hmac.compare_digest(declared_sha, actual_sha):
        raise ValueError(
            f"[INTEGRITY_FAILED] 扩展 {manifest.get('id')} SHA-256 校验失败: "
            f"预期 {declared_sha[:12]}...，实际 {actual_sha[:12]}..."
        )

    claimed_trust = str(manifest.get("trustLevel") or "unverified_local").strip().lower()
    if claimed_trust == "blocked":
        return actual_sha, "blocked", False

    sig = str(manifest.get("signature") or "").strip()
    if sig and trusted_hmac_keys and sig.startswith("hmac-sha256:"):
        parts = sig.split(":", 2)
        if len(parts) == 3:
            key_id, sig_hex = parts[1].strip(), parts[2].strip().lower()
            key_info = trusted_hmac_keys.get(key_id)
            if key_info is not None:
                secret, grant_level = key_info
                signing_msg = f"{manifest.get('id')}|{manifest.get('version')}|{actual_sha}".encode("utf-8")
                expected = hmac.new(secret.encode("utf-8"), signing_msg, hashlib.sha256).hexdigest()
                if hmac.compare_digest(expected, sig_hex) and grant_level in ("verified_official", "verified_third_party"):
                    return actual_sha, grant_level, True
            raise ValueError(f"[INTEGRITY_FAILED] 扩展 {manifest.get('id')} 签名验证失败")

    return actual_sha, "unverified_local", False


def check_compatibility(
    manifest: dict[str, Any],
    *,
    host_core_version: str = "2.0.0",
    host_target: str = "windows",
    host_arch: Optional[str] = None,
) -> None:
    """检查扩展与当前核心版本、目标平台及 CPU 架构的兼容性，不兼容则明确拒绝安装。"""
    api_ver = int(manifest.get("apiVersion") or 1)
    if api_ver > 2 or api_ver < 1:
        raise ValueError(f"[INCOMPATIBLE_EXTENSION] 不支持的扩展协议版本 apiVersion={api_ver}")

    min_core = str(manifest.get("minCoreVersion") or "1.0.0").strip()
    if compare_versions(host_core_version, min_core) < 0:
        raise ValueError(
            f"[INCOMPATIBLE_EXTENSION] 扩展 {manifest.get('id')} 要求核心版本 >= {min_core}，当前核心为 {host_core_version}"
        )

    targets = [str(t).lower() for t in (manifest.get("targets") or [])]
    if targets and "*" not in targets and host_target.lower() not in targets:
        raise ValueError(
            f"[INCOMPATIBLE_EXTENSION] 扩展 {manifest.get('id')} 不支持当前平台 {host_target}（仅支持: {', '.join(targets)}）"
        )

    eff_arch = (host_arch or detect_host_arch(host_target)).lower()
    archs = [str(a).lower() for a in (manifest.get("architectures") or ["any"])]
    short_arch = eff_arch.split("-")[-1]
    if archs and "any" not in archs and eff_arch not in archs and short_arch not in archs:
        raise ValueError(
            f"[INCOMPATIBLE_EXTENSION] 扩展 {manifest.get('id')} 不支持当前架构 {eff_arch}（声明: {', '.join(archs)}）"
        )


def check_dependencies(
    manifest: dict[str, Any],
    *,
    deps_spec: dict[str, Any],
    available_deps: dict[str, Optional[str]],
) -> list[dict[str, Any]]:
    """检查扩展依赖项是否存在或版本冲突；缺失或冲突时抛出 [DEPENDENCY_CONFLICT]。"""
    declared = manifest.get("dependencies") or []
    known = deps_spec.get("dependencies") if isinstance(deps_spec, dict) else {}
    checked: list[dict[str, Any]] = []
    missing: list[str] = []
    conflicts: list[str] = []

    for item in declared:
        dep_id = ""
        min_ver = ""
        if isinstance(item, str):
            raw = item.strip()
            if ">=" in raw:
                dep_id, min_ver = [p.strip() for p in raw.split(">=", 1)]
            else:
                dep_id = raw
        elif isinstance(item, dict):
            dep_id = str(item.get("id") or "").strip()
            min_ver = str(item.get("minVersion") or "").strip()
        if not dep_id:
            continue

        installed_ver = available_deps.get(dep_id)
        if installed_ver is None:
            missing.append(dep_id)
            checked.append({"id": dep_id, "requiredMinVersion": min_ver, "installedVersion": None, "ok": False})
        elif min_ver and installed_ver != "available" and compare_versions(installed_ver, min_ver) < 0:
            conflicts.append(f"{dep_id} (需要 >= {min_ver}，当前 {installed_ver})")
            checked.append({"id": dep_id, "requiredMinVersion": min_ver, "installedVersion": installed_ver, "ok": False})
        else:
            checked.append({
                "id": dep_id,
                "requiredMinVersion": min_ver,
                "installedVersion": installed_ver,
                "knownSpec": dep_id in (known or {}),
                "ok": True,
            })

    if missing or conflicts:
        details = []
        if missing:
            details.append("缺少依赖: " + ", ".join(missing))
        if conflicts:
            details.append("版本冲突: " + "; ".join(conflicts))
        raise ValueError(f"[DEPENDENCY_CONFLICT] 扩展 {manifest.get('id')} 依赖检查未通过（{'；'.join(details)}）")
    return checked


def normalize_registry_feed(
    doc: dict[str, Any],
    *,
    host_target: str = "windows",
    host_arch: Optional[str] = None,
    installed_versions: Optional[dict[str, str]] = None,
) -> dict[str, Any]:
    """将 OmniDownloader-Components V1 registry.json 或 V2 扩展仓库清单统一映射为 V2 元数据列表。"""
    eff_arch = (host_arch or detect_host_arch(host_target)).lower()
    installed = {k.lower(): v for k, v in (installed_versions or {}).items()}
    raw_items = doc.get("extensions") if isinstance(doc.get("extensions"), list) else doc.get("components")
    if not isinstance(raw_items, list):
        raw_items = []

    normalized: list[dict[str, Any]] = []
    for item in raw_items:
        if not isinstance(item, dict):
            continue
        eid = str(item.get("id") or "").strip()
        if not eid:
            continue
        arch_raw = item.get("architectures")
        if isinstance(arch_raw, list) and arch_raw:
            archs = [str(a).lower() for a in arch_raw]
        else:
            single_arch = str(item.get("arch") or "any").strip().lower()
            archs = [single_arch] if single_arch else ["any"]

        targets_raw = item.get("targets")
        if isinstance(targets_raw, list) and targets_raw:
            targets = [str(t).lower() for t in targets_raw]
        else:
            if any(a.startswith("win-") for a in archs):
                targets = ["windows"]
            elif any(a.startswith("android-") for a in archs):
                targets = ["android"]
            elif any(a.startswith("ios-") for a in archs):
                targets = ["ios"]
            else:
                targets = ["windows", "android", "ios"]

        urls = [str(u).strip() for u in (item.get("urls") or []) if str(u).strip()]
        sha = str(item.get("sha256") or "").strip().lower()
        status = str(item.get("status") or ("available" if (urls and sha) else "unpublished")).strip().lower()
        downloadable = status == "available" and bool(urls) and len(sha) == 64
        cur_ver = installed.get(eid.lower(), "")
        ver = str(item.get("version") or "1.0.0").strip()
        if cur_ver:
            install_state = "update_available" if compare_versions(ver, cur_ver) > 0 else "installed"
        else:
            install_state = "not_installed" if downloadable else "unavailable"

        short_arch = eff_arch.split("-")[-1]
        compatible = (
            (host_target.lower() in targets or "*" in targets)
            and ("any" in archs or eff_arch in archs or short_arch in archs)
        )

        normalized.append({
            "id": eid,
            "name": str(item.get("name") or eid),
            "version": ver,
            "description": str(item.get("description") or ""),
            "kind": str(item.get("kind") or "component"),
            "apiVersion": int(item.get("apiVersion") or doc.get("schemaVersion") or 1),
            "minCoreVersion": str(item.get("minCoreVersion") or item.get("minAppVersion") or "1.0.0"),
            "targets": targets,
            "architectures": archs,
            "capabilities": list(item.get("capabilities") or []),
            "permissions": list(item.get("permissions") or []),
            "dependencies": list(item.get("dependencies") or []),
            "resourceProfile": str(item.get("resourceProfile") or "standard"),
            "artifacts": item.get("artifacts") or {
                "urls": urls,
                "entryPoint": str(item.get("entryPoint") or ""),
                "sizeBytes": int(item.get("sizeBytes") or 0),
            },
            "sha256": sha,
            "signature": str(item.get("signature") or ""),
            "status": status,
            "statusNote": str(item.get("statusNote") or ""),
            "compatible": compatible,
            "installState": install_state,
            "installedVersion": cur_ver,
        })

    return {
        "schemaVersion": 2,
        "sourceSchemaVersion": int(doc.get("schemaVersion") or 1),
        "repoId": str(doc.get("repoId") or "unknown"),
        "repoName": str(doc.get("repoName") or "扩展仓库"),
        "updatedAt": str(doc.get("updatedAt") or ""),
        "extensions": normalized,
    }


class ExtensionTransactionManager:
    """管理扩展的暂存安装、完整性/签名校验、健康检查、原子切换、多版本共存、回滚与中断恢复。"""

    MAX_HISTORY_VERSIONS = 5

    def __init__(
        self,
        store: PluginStore,
        *,
        core_root: Path,
        state_dir: Path,
        target: str = "windows",
        host_core_version: str = "2.0.0",
        pinned_snapshots_fn: Optional[Callable[[], list[dict[str, Any]]]] = None,
        cancel_plugin_ops_fn: Optional[Callable[[str, str], int]] = None,
        dependency_probe_fn: Optional[Callable[[], dict[str, Optional[str]]]] = None,
    ):
        self.store = store
        self.core_root = Path(core_root)
        self.state_dir = Path(state_dir)
        self.target = target
        self.host_core_version = host_core_version
        self._pinned_snapshots_fn = pinned_snapshots_fn or (lambda: [])
        self._cancel_plugin_ops_fn = cancel_plugin_ops_fn
        self._dependency_probe_fn = dependency_probe_fn or (lambda: {})
        self._lock = threading.RLock()

        self.root = self.state_dir / "omni_core"
        self.staging_root = self.root / "staging"
        self.versions_root = self.root / "versions"
        self.journal_file = self.root / "tx_journal.json"
        self.history_file = self.root / "extension_versions.json"
        self.staging_root.mkdir(parents=True, exist_ok=True)
        self.versions_root.mkdir(parents=True, exist_ok=True)
        self._recovered_on_boot = self.recover_incomplete_transactions()

    def _load_deps_spec(self) -> dict[str, Any]:
        p = self.core_root / "extension_specs" / "dependencies.json"
        if p.is_file():
            try:
                return json.loads(p.read_text("utf-8"))
            except Exception:
                pass
        return {"dependencies": {}}

    def _load_json(self, path: Path, default: Any) -> Any:
        if not path.is_file():
            return copy.deepcopy(default)
        try:
            data = json.loads(path.read_text("utf-8"))
            if isinstance(data, type(default)):
                return data
        except Exception:
            pass
        return copy.deepcopy(default)

    def _pinned_versions_map(self) -> set[tuple[str, str]]:
        pinned: set[tuple[str, str]] = set()
        for snap in self._pinned_snapshots_fn() or []:
            pid = str(snap.get("pluginId") or "").strip()
            ver = str(snap.get("version") or "").strip()
            if pid and ver:
                pinned.add((pid, ver))
        return pinned

    def _pinned_plugin_ids(self) -> set[str]:
        return {pid for pid, _ in self._pinned_versions_map()}

    def recover_incomplete_transactions(self) -> list[str]:
        """启动或重连时恢复中断的安装/切换事务：先从 .bak/.rbbak 恢复缺失的活动目录，再清理全部残留暂存目录。"""
        with self._lock:
            journal = self._load_json(self.journal_file, {"transactions": []})
            txs = journal.get("transactions") if isinstance(journal.get("transactions"), list) else []
            recovered: list[str] = []
            dirty = False
            restored_any = False

            for tx in txs:
                if not isinstance(tx, dict):
                    continue
                if tx.get("status") in ("STAGING", "VERIFIED", "SWITCHING"):
                    tx_id = str(tx.get("txId") or "")
                    stage_dir = self.staging_root / tx_id
                    if tx_id and stage_dir.is_dir():
                        shutil.rmtree(stage_dir, ignore_errors=True)
                    tx["status"] = "RECOVERED_ABORTED"
                    tx["recoveredAtMs"] = int(time.time() * 1000)
                    recovered.append(tx_id)
                    dirty = True

            # 1. 先检查 user_dir 下的 .bak/.rbbak 备份目录：若对应活动目录在 SWITCHING 崩溃中缺失，原子恢复之
            if self.store.user_dir.is_dir():
                for child in sorted(self.store.user_dir.iterdir()):
                    if not child.is_dir() or not child.name.startswith("."):
                        continue
                    name = child.name
                    if ".bak." in name or ".rbbak." in name:
                        marker = ".rbbak." if ".rbbak." in name else ".bak."
                        pid = name[1:].split(marker, 1)[0]
                        active_dir = self.store.user_dir / pid
                        if pid and not active_dir.exists() and (child / "plugin.json").is_file():
                            child.replace(active_dir)
                            restored_any = True
                            recovered.append(f"restored:{pid}")
                            continue
                # 2. 清理全部残留的 .swap / .rb / .bak / .rbbak 隐藏目录，杜绝幽灵插件加载
                for child in list(self.store.user_dir.iterdir()):
                    if child.is_dir() and child.name.startswith(".") and any(
                        tag in child.name for tag in (".swap.", ".rb.", ".bak.", ".rbbak.")
                    ):
                        shutil.rmtree(child, ignore_errors=True)
                        if child.name not in recovered:
                            recovered.append(child.name)

            # 3. 清理未登记在日志中的孤儿暂存目录
            if self.staging_root.is_dir():
                for child in list(self.staging_root.iterdir()):
                    if child.is_dir():
                        shutil.rmtree(child, ignore_errors=True)
                        if child.name not in recovered:
                            recovered.append(child.name)

            if dirty:
                journal["transactions"] = txs[-50:]
                _atomic_write_json(self.journal_file, journal)
            if restored_any:
                self.store.reload()
            return recovered

    def _append_tx(self, entry: dict[str, Any]) -> None:
        journal = self._load_json(self.journal_file, {"transactions": []})
        txs = [t for t in (journal.get("transactions") or []) if isinstance(t, dict)]
        txs.append(entry)
        journal["transactions"] = txs[-50:]
        _atomic_write_json(self.journal_file, journal)

    def _update_tx(self, tx_id: str, **updates: Any) -> None:
        journal = self._load_json(self.journal_file, {"transactions": []})
        txs = [t for t in (journal.get("transactions") or []) if isinstance(t, dict)]
        for tx in txs:
            if tx.get("txId") == tx_id:
                tx.update(updates)
                break
        journal["transactions"] = txs[-50:]
        _atomic_write_json(self.journal_file, journal)

    def _version_dir(self, plugin_id: str, version: str) -> Path:
        safe_ver = "".join(ch if (ch.isalnum() or ch in "._-") else "_" for ch in str(version or "1.0.0")).strip(".") or "1.0.0"
        return self.versions_root / plugin_id / safe_ver

    def _write_plugin_folder(self, folder: Path, manifest: dict[str, Any], script_text: Optional[str]) -> None:
        folder.mkdir(parents=True, exist_ok=True)
        disk_manifest = copy.deepcopy(manifest)
        disk_manifest.pop("script", None)
        entry = disk_manifest.get("entry") or ""
        if script_text is not None and script_text != "":
            raw_bytes = script_text.encode("utf-8")
            if len(raw_bytes) > MAX_SCRIPT_BYTES:
                raise ValueError("[INVALID_INPUT] 插件脚本超过 512KB 上限")
            if not entry:
                entry = "index.js" if disk_manifest["kind"] in ("js", "webview_capture") else "extractor.py"
                disk_manifest["entry"] = entry
            rel = validate_safe_relative_entry(entry)
            target_file = (folder / rel).resolve()
            target_file.relative_to(folder.resolve())
            _atomic_write_bytes(target_file, raw_bytes)
        _atomic_write_json(folder / "plugin.json", disk_manifest)

    def _health_check_folder(self, folder: Path, expected_kind: str) -> dict[str, Any]:
        mf_path = folder / "plugin.json"
        if not mf_path.is_file():
            raise ValueError("[HEALTH_CHECK_FAILED] 暂存包缺少 plugin.json")
        parsed = normalize_plugin_manifest(json.loads(mf_path.read_text("utf-8")))
        entry = parsed.get("entry") or ""
        if expected_kind in CODE_PLUGIN_KINDS:
            if not entry:
                raise ValueError("[HEALTH_CHECK_FAILED] 代码类扩展缺少入口脚本声明")
            script_path = (folder / validate_safe_relative_entry(entry)).resolve()
            script_path.relative_to(folder.resolve())
            if not script_path.is_file():
                raise ValueError(f"[HEALTH_CHECK_FAILED] 入口脚本不存在: {entry}")
            code_txt = script_path.read_text("utf-8")
            if not code_txt.strip() or "\x00" in code_txt:
                raise ValueError("[HEALTH_CHECK_FAILED] 入口脚本为空或包含非法 NUL 字节")
            if expected_kind in ("python", "ytdlp"):
                try:
                    compile(code_txt, str(script_path.name), "exec")
                except SyntaxError as exc:
                    raise ValueError(f"[HEALTH_CHECK_FAILED] Python 扩展语法校验失败: {exc.msg}") from exc
        return parsed

    def _snapshot_current_version_if_needed(self, plugin_id: str, hist_entry: dict[str, Any]) -> None:
        existing = self.store.get_plugin_record(plugin_id)
        if not existing:
            return
        cur_ver = str(existing.get("version") or "1.0.0")
        ver_dir = self._version_dir(plugin_id, cur_ver)
        if not (ver_dir / "plugin.json").is_file():
            mf = {k: v for k, v in existing.items() if k != "_meta"}
            self._write_plugin_folder(ver_dir, mf, existing.get("script") or "")
        versions = hist_entry.setdefault("versions", [])
        if not any(v.get("version") == cur_ver for v in versions):
            versions.append({
                "version": cur_ver,
                "sha256": compute_payload_sha256(existing, existing.get("script") or ""),
                "installedAtMs": int(time.time() * 1000),
                "path": str(ver_dir),
            })

    def _gc_unreferenced_versions(self, plugin_id: str, hist_entry: dict[str, Any]) -> list[str]:
        active_ver = str(hist_entry.get("activeVersion") or "")
        pinned = self._pinned_versions_map()
        versions = list(hist_entry.get("versions") or [])
        if len(versions) <= self.MAX_HISTORY_VERSIONS:
            return []
        kept: list[dict[str, Any]] = []
        removed: list[str] = []
        # 优先保留最近 MAX_HISTORY_VERSIONS 个版本、当前活动版本、以及被运行中任务锁定的版本
        recent_cut = max(0, len(versions) - self.MAX_HISTORY_VERSIONS)
        for idx, item in enumerate(versions):
            v = str(item.get("version") or "")
            is_protected = (v == active_ver) or ((plugin_id, v) in pinned) or (idx >= recent_cut)
            if is_protected:
                kept.append(item)
            else:
                vdir = self._version_dir(plugin_id, v)
                item_path = str(item.get("path") or "").strip()
                if item_path:
                    try:
                        cand = Path(item_path).resolve()
                        cand.relative_to((self.versions_root / plugin_id).resolve())
                        vdir = cand
                    except Exception:
                        pass
                if vdir.is_dir():
                    shutil.rmtree(vdir, ignore_errors=True)
                removed.append(v)
        hist_entry["versions"] = kept
        return removed

    def install_or_update(
        self,
        payload: dict[str, Any],
        *,
        source: str = "import",
        preserve_user_config: bool = True,
        trusted_hmac_keys: Optional[dict[str, tuple[str, str]]] = None,
        available_deps: Optional[dict[str, Optional[str]]] = None,
        host_arch: Optional[str] = None,
    ) -> dict[str, Any]:
        """事务性安装或更新扩展：兼容检查 -> 依赖检查 -> 完整性/签名校验 -> 暂存 -> 健康检查 -> 原子切换 -> GC。"""
        manifest = normalize_plugin_manifest(payload)
        pid = manifest["id"]
        script_text = manifest.pop("script", None)

        # 1. 兼容性检查
        check_compatibility(
            manifest,
            host_core_version=self.host_core_version,
            host_target=self.target,
            host_arch=host_arch,
        )

        # 2. 依赖检查
        eff_deps = available_deps if available_deps is not None else self._dependency_probe_fn()
        dep_report = check_dependencies(manifest, deps_spec=self._load_deps_spec(), available_deps=eff_deps)

        # 3. 完整性与签名校验（防止伪造信任等级与篡改脚本）
        actual_sha, verified_trust, signature_verified = verify_integrity_and_signature(
            manifest,
            script_text,
            trusted_hmac_keys=trusted_hmac_keys,
        )
        manifest["sha256"] = actual_sha
        manifest["trustLevel"] = verified_trust

        if verified_trust == "blocked":
            manifest["enabled"] = False
            manifest["authorized"] = False
        elif source == "import" and manifest["kind"] in CODE_PLUGIN_KINDS and verified_trust not in ("verified_official",):
            manifest["enabled"] = False
            manifest["authorized"] = False
        elif manifest["kind"] in CODE_PLUGIN_KINDS and manifest.get("authorized") is False:
            manifest["enabled"] = False

        tx_id = "tx_" + uuid.uuid4().hex[:12]
        stage_dir = self.staging_root / tx_id

        with self._lock:
            self._append_tx({
                "txId": tx_id,
                "pluginId": pid,
                "targetVersion": manifest["version"],
                "status": "STAGING",
                "startedAtMs": int(time.time() * 1000),
            })
            try:
                # 4. 写入暂存目录并执行健康检查
                self._write_plugin_folder(stage_dir, manifest, script_text)
                self._health_check_folder(stage_dir, manifest["kind"])
                self._update_tx(tx_id, status="VERIFIED")

                # 5. 保存旧版本快照（多版本共存，绝不覆盖正在运行的旧版本快照目录）
                history_all = self._load_json(self.history_file, {"extensions": {}})
                ext_map = history_all.setdefault("extensions", {})
                hist_entry = ext_map.setdefault(pid, {"activeVersion": "", "versions": []})
                self._snapshot_current_version_if_needed(pid, hist_entry)

                # 保留用户既有自定义 config（更新不丢失用户配置）
                existing_rec = self.store.get_plugin_record(pid)
                if preserve_user_config and existing_rec and isinstance(existing_rec.get("config"), dict):
                    merged_cfg = copy.deepcopy(manifest.get("config") or {})
                    merged_cfg.update(copy.deepcopy(existing_rec["config"]))
                    manifest["config"] = merged_cfg
                    self._write_plugin_folder(stage_dir, manifest, script_text)

                # 6. 写入不可变版本目录并原子切换活动目录：
                #    若同版本号目录正被运行中任务锁定，严禁 rmtree 覆写，改存内容寻址目录 <version>__<sha8>
                self._update_tx(tx_id, status="SWITCHING")
                ver_dir = self._version_dir(pid, manifest["version"])
                if ver_dir.is_dir():
                    if (pid, manifest["version"]) in self._pinned_versions_map():
                        ver_dir = self._version_dir(pid, f"{manifest['version']}__{actual_sha[:8]}")
                        if ver_dir.is_dir():
                            shutil.rmtree(ver_dir, ignore_errors=True)
                    else:
                        shutil.rmtree(ver_dir, ignore_errors=True)
                shutil.copytree(stage_dir, ver_dir)

                active_dir = self.store.user_dir / pid
                swap_dir = self.store.user_dir / f".{pid}.swap.{tx_id}"
                backup_dir = self.store.user_dir / f".{pid}.bak.{tx_id}"
                if swap_dir.is_dir():
                    shutil.rmtree(swap_dir, ignore_errors=True)
                shutil.copytree(ver_dir, swap_dir)
                try:
                    if active_dir.is_dir():
                        active_dir.replace(backup_dir)
                    swap_dir.replace(active_dir)
                except Exception:
                    if not active_dir.is_dir() and backup_dir.is_dir():
                        backup_dir.replace(active_dir)
                    raise
                finally:
                    shutil.rmtree(swap_dir, ignore_errors=True)
                    shutil.rmtree(backup_dir, ignore_errors=True)

                # 同步持久化经加密验签的信任等级与内容摘要（供 PluginStore.reload() 复验，防丢失及防本地篡改）
                saved_state = self.store._load_state_file()
                prev_ov = saved_state["plugins"].pop(pid, None)
                if verified_trust in ("verified_official", "verified_third_party"):
                    saved_state["plugins"][pid] = {
                        "verifiedTrustLevel": verified_trust,
                        "verifiedSha256": actual_sha,
                        "enabled": bool(manifest.get("enabled", True)),
                        "authorized": bool(manifest.get("authorized", True)),
                        "priority": int(manifest.get("priority", 200)),
                    }
                elif prev_ov and prev_ov.get("priority") is not None and preserve_user_config:
                    saved_state["plugins"][pid] = {
                        "priority": prev_ov["priority"],
                        "enabled": bool(manifest.get("enabled", False)),
                        "authorized": bool(manifest.get("authorized", False)),
                    }
                self.store._save_state_file(saved_state)
                self.store.reload()

                # 7. 更新版本历史并清理无引用旧版本（跳过运行中任务锁定版本）
                versions = [
                    v for v in hist_entry.get("versions", [])
                    if v.get("version") != manifest["version"] or ((pid, manifest["version"]) in self._pinned_versions_map())
                ]
                versions.append({
                    "version": manifest["version"],
                    "sha256": actual_sha,
                    "trustLevel": verified_trust,
                    "installedAtMs": int(time.time() * 1000),
                    "path": str(ver_dir),
                })
                hist_entry["activeVersion"] = manifest["version"]
                hist_entry["versions"] = versions
                removed_versions = self._gc_unreferenced_versions(pid, hist_entry)
                _atomic_write_json(self.history_file, history_all)
                self._update_tx(tx_id, status="COMMITTED", finishedAtMs=int(time.time() * 1000))

                plugin_view = self.store.get_plugin(pid, target=self.target)
                return {
                    "txId": tx_id,
                    "plugin": plugin_view,
                    "activeVersion": manifest["version"],
                    "sha256": actual_sha,
                    "trustLevel": plugin_view.get("trustLevel", verified_trust),
                    "signatureVerified": signature_verified,
                    "dependencies": dep_report,
                    "removedOldVersions": removed_versions,
                    "pinnedSnapshotsProtected": list(self._pinned_plugin_ids()),
                }
            except Exception as exc:
                self._update_tx(tx_id, status="ROLLED_BACK", error=str(exc), finishedAtMs=int(time.time() * 1000))
                raise
            finally:
                shutil.rmtree(stage_dir, ignore_errors=True)

    def list_versions(self, plugin_id: str) -> dict[str, Any]:
        with self._lock:
            history_all = self._load_json(self.history_file, {"extensions": {}})
            hist_entry = (history_all.get("extensions") or {}).get(plugin_id) or {}
            pinned = self._pinned_versions_map()
            current_rec = self.store.get_plugin_record(plugin_id)
            active_ver = str(hist_entry.get("activeVersion") or (current_rec.get("version") if current_rec else ""))

            items: list[dict[str, Any]] = []
            for v in reversed(hist_entry.get("versions") or []):
                ver = str(v.get("version") or "")
                raw_p = str(v.get("path") or "").strip()
                vdir = Path(raw_p) if raw_p else self._version_dir(plugin_id, ver)
                exists = (vdir / "plugin.json").is_file()
                items.append({
                    "version": ver,
                    "sha256": str(v.get("sha256") or ""),
                    "trustLevel": str(v.get("trustLevel") or "unverified_local"),
                    "installedAtMs": int(v.get("installedAtMs") or 0),
                    "active": ver == active_ver,
                    "pinnedByRunningTask": (plugin_id, ver) in pinned,
                    "canRollback": exists and ver != active_ver,
                })
            return {
                "pluginId": plugin_id,
                "activeVersion": active_ver,
                "versions": items,
                "canRollback": any(i["canRollback"] for i in items),
            }

    def rollback(self, plugin_id: str, *, target_version: Optional[str] = None) -> dict[str, Any]:
        """原子回滚到上一个或指定的已安装历史版本，完整保留用户配置与运行中任务快照。"""
        with self._lock:
            history_all = self._load_json(self.history_file, {"extensions": {}})
            hist_entry = (history_all.get("extensions") or {}).get(plugin_id)
            if not hist_entry or not hist_entry.get("versions"):
                raise KeyError(f"插件 {plugin_id} 无可回滚的历史版本")

            active_ver = str(hist_entry.get("activeVersion") or "")
            candidates = list(reversed(hist_entry.get("versions") or []))
            chosen = None
            for item in candidates:
                ver = str(item.get("version") or "")
                if target_version:
                    if ver == target_version:
                        chosen = item
                        break
                elif ver != active_ver:
                    chosen = item
                    break
            if chosen is None:
                raise ValueError(f"[ROLLBACK_UNAVAILABLE] 插件 {plugin_id} 没有可用的回滚目标版本")

            target_ver = str(chosen["version"])
            raw_path = str(chosen.get("path") or "").strip()
            ver_dir = Path(raw_path) if raw_path else self._version_dir(plugin_id, target_ver)
            mf_path = ver_dir / "plugin.json"
            if not mf_path.is_file():
                raise ValueError(f"[ROLLBACK_UNAVAILABLE] 插件 {plugin_id} 历史版本 {target_ver} 的快照文件已缺失")

            raw_mf = json.loads(mf_path.read_text("utf-8"))
            parsed = self._health_check_folder(ver_dir, str(raw_mf.get("kind") or "declarative"))

            # 回滚前强制重新校验历史快照 SHA-256，防止已被篡改的历史快照被切回执行
            expected_sha = str(chosen.get("sha256") or "").strip().lower()
            if expected_sha:
                script_txt = None
                entry = parsed.get("entry") or ""
                if entry:
                    ep = (ver_dir / validate_safe_relative_entry(entry)).resolve()
                    ep.relative_to(ver_dir.resolve())
                    if ep.is_file():
                        script_txt = ep.read_text("utf-8")
                actual_sha = compute_payload_sha256(parsed, script_txt)
                if not hmac.compare_digest(expected_sha, actual_sha):
                    raise ValueError(
                        f"[INTEGRITY_FAILED] 历史版本 {target_ver} 快照内容已被篡改（SHA-256 不匹配），已拒绝回滚"
                    )

            # 保留当前用户 config 与安全封禁策略（绝不允许通过回滚绕过 blocked 封禁）
            cur_rec = self.store.get_plugin_record(plugin_id)
            preserved_cfg = copy.deepcopy(cur_rec.get("config")) if cur_rec and isinstance(cur_rec.get("config"), dict) else None
            was_blocked = bool(cur_rec and cur_rec.get("trustLevel") == "blocked")

            tx_id = "rb_" + uuid.uuid4().hex[:10]
            active_dir = self.store.user_dir / plugin_id
            swap_dir = self.store.user_dir / f".{plugin_id}.rb.{tx_id}"
            backup_dir = self.store.user_dir / f".{plugin_id}.rbbak.{tx_id}"
            shutil.copytree(ver_dir, swap_dir)
            if preserved_cfg is not None:
                mf_file = swap_dir / "plugin.json"
                mf_data = json.loads(mf_file.read_text("utf-8"))
                mf_data["config"] = preserved_cfg
                _atomic_write_json(mf_file, mf_data)

            try:
                if active_dir.is_dir():
                    active_dir.replace(backup_dir)
                swap_dir.replace(active_dir)
            except Exception:
                if not active_dir.is_dir() and backup_dir.is_dir():
                    backup_dir.replace(active_dir)
                raise
            finally:
                shutil.rmtree(swap_dir, ignore_errors=True)
                shutil.rmtree(backup_dir, ignore_errors=True)

            # 校准 plugin_state.json：若当前已被安全封禁则维持封禁；否则按历史快照的已验签状态更新，不残留新版本脏状态
            saved_state = self.store._load_state_file()
            if was_blocked:
                saved_state["plugins"][plugin_id] = {
                    "trustLevel": "blocked",
                    "enabled": False,
                    "authorized": False,
                }
            else:
                saved_state["plugins"].pop(plugin_id, None)
                hist_trust = str(chosen.get("trustLevel") or "")
                if hist_trust in ("verified_official", "verified_third_party") and expected_sha:
                    saved_state["plugins"][plugin_id] = {
                        "verifiedTrustLevel": hist_trust,
                        "verifiedSha256": expected_sha,
                    }
            self.store._save_state_file(saved_state)

            hist_entry["activeVersion"] = target_ver
            _atomic_write_json(self.history_file, history_all)
            self._append_tx({
                "txId": tx_id,
                "pluginId": plugin_id,
                "action": "rollback",
                "fromVersion": active_ver,
                "targetVersion": target_ver,
                "status": "COMMITTED",
                "finishedAtMs": int(time.time() * 1000),
            })
            self.store.reload()
            return {
                "txId": tx_id,
                "pluginId": plugin_id,
                "fromVersion": active_ver,
                "rolledBackTo": target_ver,
                "plugin": self.store.get_plugin(plugin_id, target=self.target),
                "kind": parsed["kind"],
            }

    def set_trust_and_revoke(
        self,
        plugin_id: str,
        *,
        trust_level: str,
        revoke_active: bool = False,
    ) -> dict[str, Any]:
        """更新插件信任等级（仅允许 blocked / unverified_local，禁止通过普通接口提权至已验证等级）。"""
        tl = str(trust_level or "").strip().lower()
        if tl not in TRUST_LEVELS:
            raise ValueError(f"[INVALID_INPUT] 无效信任等级: {trust_level}")
        if tl in ("trusted_builtin", "verified_official", "verified_third_party"):
            raise ValueError(f"[ACCESS_DENIED] 禁止通过治理接口直接将扩展提权为 {tl}")
        updated = self.store.patch_plugin(plugin_id, trust_level=tl, target=self.target)
        cancelled_ops = 0
        if tl == "blocked" and revoke_active and self._cancel_plugin_ops_fn is not None:
            cancelled_ops = self._cancel_plugin_ops_fn(plugin_id, f"扩展 {plugin_id} 已被安全封禁并撤销执行")
        return {
            "plugin": updated,
            "trustLevel": updated.get("trustLevel", tl),
            "cancelledActiveOperations": cancelled_ops,
        }

    def safe_delete_or_reset(self, plugin_id: str) -> dict[str, Any]:
        """安全卸载或重置插件：若存在运行中任务锁定快照，保留其版本目录供任务完结（不破坏运行中任务）。"""
        with self._lock:
            pinned = self._pinned_versions_map()
            pinned_for_id = [ver for pid, ver in pinned if pid == plugin_id]
            res = self.store.delete_plugin(plugin_id)
            if not pinned_for_id:
                vroot = self.versions_root / plugin_id
                if vroot.is_dir():
                    shutil.rmtree(vroot, ignore_errors=True)
                history_all = self._load_json(self.history_file, {"extensions": {}})
                (history_all.get("extensions") or {}).pop(plugin_id, None)
                _atomic_write_json(self.history_file, history_all)
            res["deferredPinnedVersions"] = pinned_for_id
            return res

    def diagnostics(self) -> dict[str, Any]:
        with self._lock:
            journal = self._load_json(self.journal_file, {"transactions": []})
            txs = journal.get("transactions") if isinstance(journal.get("transactions"), list) else []
            return {
                "hostCoreVersion": self.host_core_version,
                "hostTarget": self.target,
                "hostArch": detect_host_arch(self.target),
                "recoveredOnBoot": list(self._recovered_on_boot),
                "recentTransactions": txs[-10:],
                "dependencies": self._dependency_probe_fn(),
            }
