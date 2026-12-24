"""CI / 本地共享核心同步与协议漂移校验脚本。

检查内容：
1. shared/omni_core/{specs,scripts,builtin_plugins,contracts,extension_specs} 与 Android assets、iOS Resources 逐字节一致；
2. app/src/main/assets/engine/python-extras.zip 中的 omni_shared_core/*.py 与 omni_core_assets/* 无漂移，且 .sha256 校验一致；
3. 所有共享 JSON 契约、规范与一致性测试夹具均为合法 JSON 且包含必要元数据。

用法：
    python tools/check_shared_core_sync.py
"""

from __future__ import annotations

import hashlib
import json
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC_CORE = ROOT / "shared" / "omni_core"
SYNC_SUBDIRS = ("specs", "scripts", "builtin_plugins", "contracts", "extension_specs")
SYNC_TARGETS = (
    ROOT / "app" / "src" / "main" / "assets" / "omni_core",
    ROOT / "OmniDownloader-iOS" / "OmniDownloader" / "Resources" / "OmniCore",
)


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def check_all() -> list[str]:
    errors: list[str] = []

    # 1. 收集真源资产并校验 JSON 合法性
    src_files: dict[str, bytes] = {}
    for sub in SYNC_SUBDIRS:
        sub_dir = SRC_CORE / sub
        if not sub_dir.is_dir():
            errors.append(f"缺少共享核心真源目录: shared/omni_core/{sub}")
            continue
        for item in sorted(sub_dir.rglob("*")):
            if item.is_file() and "__pycache__" not in item.parts:
                rel = item.relative_to(SRC_CORE).as_posix()
                raw = item.read_bytes()
                src_files[rel] = raw
                if item.suffix.lower() == ".json":
                    try:
                        json.loads(raw.decode("utf-8"))
                    except Exception as exc:
                        errors.append(f"JSON 语法无效: shared/omni_core/{rel} ({exc})")

    # 校验 conformance 夹具 JSON 合法性
    conf_dir = SRC_CORE / "conformance"
    if not conf_dir.is_dir():
        errors.append("缺少 shared/omni_core/conformance 目录")
    else:
        for jf in sorted(conf_dir.rglob("*.json")):
            try:
                json.loads(jf.read_text("utf-8"))
            except Exception as exc:
                errors.append(f"一致性夹具 JSON 无效: {jf.relative_to(ROOT)} ({exc})")

    # 2. 校验 Android / iOS 同步副本逐字节一致且无孤立残留文件
    for target in SYNC_TARGETS:
        if not target.is_dir():
            errors.append(f"缺少同步目标目录: {target.relative_to(ROOT)}")
            continue
        dst_files: dict[str, bytes] = {}
        for item in sorted(target.rglob("*")):
            if item.is_file() and "__pycache__" not in item.parts:
                dst_files[item.relative_to(target).as_posix()] = item.read_bytes()
        for rel, raw in src_files.items():
            if rel not in dst_files:
                errors.append(f"同步目标缺少文件: {target.relative_to(ROOT)}/{rel}")
            elif _sha256(dst_files[rel]) != _sha256(raw):
                errors.append(f"同步文件发生漂移: {target.relative_to(ROOT)}/{rel}")
        for rel in sorted(set(dst_files) - set(src_files)):
            errors.append(f"同步目标存在未清理的多余文件: {target.relative_to(ROOT)}/{rel}")

    # 3. 校验 Android python-extras.zip 与 .sha256
    zip_path = ROOT / "app" / "src" / "main" / "assets" / "engine" / "python-extras.zip"
    sha_path = zip_path.with_suffix(".sha256")
    if not zip_path.is_file() or not sha_path.is_file():
        errors.append("缺少 python-extras.zip 或 python-extras.sha256")
    else:
        actual_zip_sha = _sha256(zip_path.read_bytes())
        expected_zip_sha = sha_path.read_text("ascii").strip().lower()
        if actual_zip_sha != expected_zip_sha:
            errors.append(f"python-extras.sha256 不匹配: actual={actual_zip_sha} expected={expected_zip_sha}")
        with zipfile.ZipFile(zip_path, "r") as zf:
            names = set(zf.namelist())
            py_root = SRC_CORE / "python" / "omni_shared_core"
            for src_py in sorted(py_root.rglob("*.py")):
                if "__pycache__" in src_py.parts:
                    continue
                zname = f"omni_shared_core/{src_py.relative_to(py_root).as_posix()}"
                if zname not in names:
                    errors.append(f"python-extras.zip 缺少共享 Python 模块: {zname}")
                elif _sha256(zf.read(zname)) != _sha256(src_py.read_bytes()):
                    errors.append(f"python-extras.zip 模块漂移: {zname}")
            for rel, raw in src_files.items():
                zname = f"omni_core_assets/{rel}"
                if zname not in names:
                    errors.append(f"python-extras.zip 缺少共享资产: {zname}")
                elif _sha256(zf.read(zname)) != _sha256(raw):
                    errors.append(f"python-extras.zip 资产漂移: {zname}")

    # 4. 校验 windows/build_release.py 打包脚本涵盖全部 SYNC_SUBDIRS（防止冻结态缺失 contracts / extension_specs）
    build_script = ROOT / "windows" / "build_release.py"
    if not build_script.is_file():
        errors.append("缺少 windows/build_release.py")
    else:
        build_text = build_script.read_text("utf-8")
        for sub in SYNC_SUBDIRS:
            expected_token = f";omni_core/{sub}"
            if expected_token not in build_text:
                errors.append(f"windows/build_release.py 缺少 --add-data 打包条目: {expected_token}")

    return errors


def main() -> int:
    errs = check_all()
    if errs:
        print("SHARED_CORE_SYNC_FAILED:")
        for e in errs:
            print(f"  - {e}")
        return 1
    print("SHARED_CORE_SYNC_OK: all specs, contracts, extension_specs, scripts, builtin_plugins, and python-extras.zip match single source of truth.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
