"""Windows 后台子进程防弹窗与 yt-dlp Popen 静默守护辅助。"""

from __future__ import annotations

import os
import subprocess
import sys
from typing import Any, Dict

CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000) if sys.platform == "win32" else 0
_CREATE_NEW_CONSOLE = getattr(subprocess, "CREATE_NEW_CONSOLE", 0x00000010)
_DETACHED_PROCESS = getattr(subprocess, "DETACHED_PROCESS", 0x00000008)


def hidden_startupinfo(existing: Any = None) -> Any:
    """构造隐藏子进程控制台窗口的 STARTUPINFO（仅在 Windows 下生效）。"""
    if sys.platform != "win32":
        return existing
    info = existing if isinstance(existing, subprocess.STARTUPINFO) else subprocess.STARTUPINFO()
    info.dwFlags |= getattr(subprocess, "STARTF_USESHOWWINDOW", 1)
    info.wShowWindow = 0
    return info


def no_window_subprocess_kwargs() -> Dict[str, Any]:
    """返回 Windows 下隐藏控制台窗口的标准 subprocess 参数。"""
    if sys.platform != "win32":
        return {}
    return {
        "creationflags": CREATE_NO_WINDOW,
        "startupinfo": hidden_startupinfo(),
    }


def apply_no_window_flags(kwargs: Dict[str, Any]) -> Dict[str, Any]:
    """为 subprocess 调用注入 CREATE_NO_WINDOW，保留显式分离/新建控制台语义。"""
    if sys.platform != "win32":
        return kwargs
    flags = int(kwargs.get("creationflags") or 0)
    if not (flags & (_CREATE_NEW_CONSOLE | _DETACHED_PROCESS)):
        kwargs["creationflags"] = flags | CREATE_NO_WINDOW
    kwargs["startupinfo"] = hidden_startupinfo(kwargs.get("startupinfo"))
    return kwargs


def install_yt_dlp_no_window_guard() -> bool:
    """为 yt-dlp 内部 Popen 注入 CREATE_NO_WINDOW，杜绝无头后端调用 deno/ffmpeg 闪现黑框。"""
    if sys.platform != "win32":
        return False
    try:
        import yt_dlp.utils as ytdlp_utils
        from yt_dlp.utils import _utils as ytdlp_private_utils
    except Exception:
        return False

    # yt-dlp merges inside a synchronous download worker, outside FFmpegHelper.
    from core.resource_budget import transcoders
    from yt_dlp.postprocessor.ffmpeg import FFmpegPostProcessor
    original = FFmpegPostProcessor.real_run_ffmpeg
    if not getattr(original, "_omni_limited", False):
        def limited(self, *args, **kwargs):
            with transcoders.sync_slot():
                return original(self, *args, **kwargs)
        limited._omni_limited = True
        FFmpegPostProcessor.real_run_ffmpeg = limited

    patched_any = False
    for target in (getattr(ytdlp_private_utils, "Popen", None), getattr(ytdlp_utils, "Popen", None)):
        if target is None or getattr(target, "_omni_no_window_guarded", False):
            continue
        orig_init = target.__init__

        def _guarded_init(self, *args, _orig=orig_init, **kwargs):
            # yt-dlp Popen.__init__ 会自行传入 startupinfo=self._startupinfo，故仅安全补齐 creationflags。
            if sys.platform == "win32":
                flags = int(kwargs.get("creationflags") or 0)
                if not (flags & (_CREATE_NEW_CONSOLE | _DETACHED_PROCESS)):
                    if args and isinstance(args[0], (list, tuple)) and args[0] and os.path.basename(str(args[0][0])).lower() in ("ffmpeg", "ffmpeg.exe"):
                        flags |= subprocess.BELOW_NORMAL_PRIORITY_CLASS
                    kwargs["creationflags"] = flags | CREATE_NO_WINDOW
            return _orig(self, *args, **kwargs)

        target.__init__ = _guarded_init
        target._omni_no_window_guarded = True
        patched_any = True
    return patched_any
