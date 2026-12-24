"""同步 shared/omni_core 共享规范、脚本与内置插件到 Android 与 iOS 资源目录。

运行方式：
    python tools/sync_shared_core.py
"""
from __future__ import annotations

import shutil
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC_CORE = ROOT / "shared" / "omni_core"

TARGETS = (
    ROOT / "app" / "src" / "main" / "assets" / "omni_core",
    ROOT / "OmniDownloader-iOS" / "OmniDownloader" / "Resources" / "OmniCore",
)


def _copy_tree(src: Path, dst: Path) -> int:
    count = 0
    if dst.exists():
        shutil.rmtree(dst)
    dst.mkdir(parents=True, exist_ok=True)
    for sub in ("specs", "scripts", "builtin_plugins", "contracts", "extension_specs"):
        sub_src = src / sub
        if not sub_src.is_dir():
            continue
        for item in sorted(sub_src.rglob("*")):
            if item.is_file() and "__pycache__" not in item.parts:
                rel = item.relative_to(src)
                target = dst / rel
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(item, target)
                count += 1
    return count


def sync_all() -> None:
    for dst in TARGETS:
        if dst.parent.exists():
            n = _copy_tree(SRC_CORE, dst)
            print(f"Synced {n} shared core files -> {dst.relative_to(ROOT)}")


if __name__ == "__main__":
    sync_all()
