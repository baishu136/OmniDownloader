"""OmniDownloader 跨端统一核心 Python 包（Windows / Android 共享）。"""

from __future__ import annotations

import os
import sys
from pathlib import Path


def find_omni_core_root() -> Path:
    """定位共享核心根目录（包含 specs/、scripts/、builtin_plugins/）。"""
    env_root = os.environ.get("OMNI_CORE_ROOT", "").strip()
    if env_root:
        candidate = Path(env_root)
        if (candidate / "specs").is_dir():
            return candidate

    here = Path(__file__).resolve()
    # 1. 开发仓库布局：shared/omni_core/python/omni_core/__init__.py -> shared/omni_core
    for parent in (here.parent.parent.parent, here.parent.parent, here.parent):
        if (parent / "specs").is_dir():
            return parent
        nested = parent / "omni_core_assets"
        if (nested / "specs").is_dir():
            return nested

    # 2. PyInstaller 打包目录（_MEIPASS/omni_core）
    meipass = getattr(sys, "_MEIPASS", None)
    if meipass:
        for rel in ("omni_core", "shared/omni_core"):
            candidate = Path(meipass) / rel
            if (candidate / "specs").is_dir():
                return candidate

    return here.parent.parent.parent


__all__ = ["find_omni_core_root"]
