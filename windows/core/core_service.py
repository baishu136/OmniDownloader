"""Windows 端统一核心服务引导与显式上下文访问器。"""

from __future__ import annotations

import os
import sys
import threading
from pathlib import Path
from typing import Optional


def ensure_omni_core_path() -> Optional[Path]:
    """确保 shared/omni_core/python 位于 sys.path，同时兼容源码态与 PyInstaller 冻结态。"""
    base = Path(__file__).resolve().parents[1]  # windows/
    candidates = [
        base.parent / "shared" / "omni_core" / "python",
        base / "omni_core_python",
    ]
    meipass = getattr(sys, "_MEIPASS", None)
    if meipass:
        candidates.insert(0, Path(meipass))
    for path in candidates:
        if (path / "omni_shared_core" / "__init__.py").is_file():
            path_str = str(path)
            if path_str not in sys.path:
                sys.path.insert(0, path_str)
            return path
    return None


ensure_omni_core_path()

from omni_shared_core.host_bridge import BinaryResolver, PlatformHost  # noqa: E402
from omni_shared_core.service import OmniCoreService  # noqa: E402

_lock = threading.RLock()
_service: Optional[OmniCoreService] = None


def _build_windows_host() -> PlatformHost:
    def _open_folder(path: str) -> None:
        if os.name == "nt":
            os.startfile(path)

    def _configure_autostart(enabled: bool) -> None:
        try:
            import setup_shortcuts

            setup_shortcuts.set_autostart(bool(enabled))
        except Exception:
            pass

    return PlatformHost(open_folder=_open_folder, configure_autostart=_configure_autostart)


def get_core_service(*, state_dir: Optional[Path] = None) -> OmniCoreService:
    """获取当前进程的统一核心服务实例（支持通过 OMNI_STATE_DIR 或参数隔离，Windows 启用按需隔离 Worker 池）。"""
    global _service
    with _lock:
        if _service is not None and state_dir is None:
            return _service
        base = Path(__file__).resolve().parents[1]
        extra_bins = [base / "bin"]
        meipass = getattr(sys, "_MEIPASS", None)
        if meipass:
            extra_bins.insert(0, Path(meipass) / "bin")
        from core.worker_pool import IsolatedPythonWorkerPool

        worker_pool = IsolatedPythonWorkerPool(max_workers=2, memory_limit_mb=256)
        svc = OmniCoreService(
            target="windows",
            state_dir=state_dir,
            binary_resolver=BinaryResolver(extra_dirs=extra_bins),
            platform_host=_build_windows_host(),
            python_executor=worker_pool.execute_python_hook,
            worker_pool=worker_pool,
        )
        if state_dir is None:
            _service = svc
        return svc


def reset_core_service() -> None:
    """单测或状态目录切换时重置缓存的核心服务实例并释放 Worker 池。"""
    global _service
    with _lock:
        old = _service
        _service = None
    if old is not None:
        old.shutdown()
