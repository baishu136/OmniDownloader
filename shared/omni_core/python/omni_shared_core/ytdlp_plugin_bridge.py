"""yt-dlp 插件目录同步与 Python Omni 插件桥接层（Windows / Android 共用）。"""

from __future__ import annotations

import hashlib
import importlib
import importlib.util
import sys
import threading
from pathlib import Path
from typing import Any, Optional

from .errors import sanitize
from .host_bridge import resolve_state_dir
from .plugin_store import PluginStore
from .security import assert_plugin_authorized


class YtDlpAndPythonPluginBridge:
    """将启用的 ytdlp / python 插件同步到隔离运行目录并接入 sys.path 与 yt-dlp。"""

    def __init__(self, store: PluginStore, *, state_dir: Optional[Path] = None):
        self.store = store
        self.state_dir = resolve_state_dir(state_dir)
        self.runtime_root = self.state_dir / "omni_core" / "runtime_plugins"
        self.ytdlp_extractor_dir = self.runtime_root / "yt_dlp_plugins" / "extractor"
        self.ytdlp_postprocessor_dir = self.runtime_root / "yt_dlp_plugins" / "postprocessor"
        self.python_plugin_dir = self.runtime_root / "python_plugins"
        self._lock = threading.RLock()
        self._loaded_modules: dict[str, tuple[str, Any]] = {}
        self.sync()

    def _safe_module_name(self, plugin_id: str) -> str:
        return "omni_p_" + "".join(ch if ch.isalnum() else "_" for ch in plugin_id)

    def sync(self) -> dict[str, Any]:
        """按当前插件状态同步运行时目录，清除已禁用或删除的插件脚本。"""
        with self._lock:
            self.ytdlp_extractor_dir.mkdir(parents=True, exist_ok=True)
            self.ytdlp_postprocessor_dir.mkdir(parents=True, exist_ok=True)
            self.python_plugin_dir.mkdir(parents=True, exist_ok=True)

            active_ytdlp_files: set[str] = set()
            active_python_files: set[str] = set()

            for summary in self.store.list_plugins(target="windows", include_script=True):
                if not summary.get("enabled"):
                    continue
                if summary.get("trustLevel") == "blocked" or summary.get("authorized") is False:
                    continue
                kind = summary.get("kind")
                script = str(summary.get("script") or "")
                if not script.strip():
                    continue
                mod_name = self._safe_module_name(summary["id"])
                filename = f"{mod_name}.py"
                if kind == "ytdlp":
                    target_dir = (
                        self.ytdlp_postprocessor_dir
                        if "beforeDownload" in (summary.get("capabilities") or []) and "extractVideo" not in (summary.get("capabilities") or [])
                        else self.ytdlp_extractor_dir
                    )
                    target_file = target_dir / filename
                    target_file.write_text(script, encoding="utf-8")
                    active_ytdlp_files.add(str(target_file.resolve()))
                elif kind == "python":
                    target_file = self.python_plugin_dir / filename
                    target_file.write_text(script, encoding="utf-8")
                    active_python_files.add(str(target_file.resolve()))

            for directory in (self.ytdlp_extractor_dir, self.ytdlp_postprocessor_dir):
                for existing in directory.glob("omni_p_*.py"):
                    if str(existing.resolve()) not in active_ytdlp_files:
                        existing.unlink(missing_ok=True)
            for existing in self.python_plugin_dir.glob("omni_p_*.py"):
                if str(existing.resolve()) not in active_python_files:
                    existing.unlink(missing_ok=True)

            root_str = str(self.runtime_root)
            if root_str not in sys.path:
                sys.path.insert(0, root_str)

            # 通知已加载的 yt-dlp 刷新插件目录（如有）
            try:
                yt_plugins = sys.modules.get("yt_dlp.plugins")
                if yt_plugins is not None and hasattr(yt_plugins, "load_all_plugins"):
                    importlib.invalidate_caches()
            except Exception:
                pass

            self._loaded_modules.clear()
            return {
                "runtimeRoot": root_str,
                "activeYtdlpPlugins": len(active_ytdlp_files),
                "activePythonPlugins": len(active_python_files),
            }

    def execute_python_hook(self, plugin: dict[str, Any], *, hook: str, context: dict[str, Any]) -> Optional[Any]:
        """执行 Python Omni 插件的钩子函数（蛇形或驼峰命名均兼容，带信任与授权校验）。"""
        assert_plugin_authorized(plugin)
        script = str(plugin.get("script") or "")
        if not script.strip():
            return None
        plugin_id = str(plugin.get("id") or "unknown")
        mod_name = self._safe_module_name(plugin_id)
        digest = hashlib.sha256(script.encode("utf-8")).hexdigest()

        with self._lock:
            cached = self._loaded_modules.get(plugin_id)
            if cached and cached[0] == digest:
                module = cached[1]
            else:
                file_path = self.python_plugin_dir / f"{mod_name}.py"
                file_path.parent.mkdir(parents=True, exist_ok=True)
                file_path.write_text(script, encoding="utf-8")
                spec = importlib.util.spec_from_file_location(mod_name, str(file_path))
                if spec is None or spec.loader is None:
                    raise RuntimeError(f"[PLUGIN_ERROR] 无法加载 Python 插件 {plugin_id}")
                module = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(module)
                self._loaded_modules[plugin_id] = (digest, module)

        snake_hook = "".join(("_" + c.lower() if c.isupper() else c) for c in hook).lstrip("_")
        fn = getattr(module, snake_hook, None) or getattr(module, hook, None)
        if not callable(fn):
            return None
        try:
            return fn(context)
        except Exception as exc:
            raise RuntimeError(f"[PLUGIN_ERROR] Python 插件 {plugin_id} 执行失败: {sanitize(exc)}") from exc
