"""OmniDownloader 纯本地无头核心引擎入口：专为 WinUI 3 桌面端提供 REST/SSE 引擎服务，不包含任何网页界面组件。"""

from __future__ import annotations

import os
import sys

# 强制开启纯无头引擎模式（不暴露或挂载网页版界面），并防止无控制台句柄崩溃
os.environ["OMNI_HEADLESS"] = "1"
if sys.stdout is None or not hasattr(sys.stdout, "write"):
    sys.stdout = open(os.devnull, "w", encoding="utf-8")
if sys.stderr is None or not hasattr(sys.stderr, "write"):
    sys.stderr = open(os.devnull, "w", encoding="utf-8")
if sys.stdin is None:
    sys.stdin = open(os.devnull, "r", encoding="utf-8")

import argparse
from pathlib import Path

BASE_DIR = Path(__file__).resolve().parent
if str(BASE_DIR) not in sys.path:
    sys.path.insert(0, str(BASE_DIR))

from engine.engine_override import activate_engine_override, verify_override_or_rollback

activate_engine_override()
verify_override_or_rollback()


def main() -> None:
    parser = argparse.ArgumentParser(description="OmniDownloader 无头核心引擎")
    parser.add_argument("--host", type=str, default=os.environ.get("OMNI_HOST", "127.0.0.1"))
    parser.add_argument("--port", type=int, default=int(os.environ.get("OMNI_PORT", "58100") or "58100"))
    parser.add_argument("--parent-pid", type=int, default=0)
    args = parser.parse_args()

    import omni_server

    def _core_shutdown() -> None:
        from core.browser_login import browser_login
        try:
            browser_login.shutdown()
        except Exception:
            pass
        os._exit(0)

    omni_server.set_shutdown_handler(_core_shutdown)
    if args.parent_pid > 0:
        omni_server.start_parent_watchdog(args.parent_pid, _core_shutdown)

    omni_server.start_server(host=args.host, port=args.port)


if __name__ == "__main__":
    main()
