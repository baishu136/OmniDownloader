"""OmniCoreService：跨端统一底层核心服务门面（显式上下文注入，无硬编码隐式单例）。"""

from __future__ import annotations

import copy
import time
from pathlib import Path
from typing import Any, Callable, Optional

from . import find_omni_core_root
from .declarative_runner import run_declarative_plugin
from .errors import code as classify_code, numeric_code, sanitize
from .host_bridge import BinaryResolver, PlatformHost, resolve_state_dir
from .js_runtime import JsPluginRuntime
from .plugin_store import PluginStore
from .registry import PlatformRegistry
from .router import CircuitBreaker
from .specs import SpecStore
from .ytdlp_plugin_bridge import YtDlpAndPythonPluginBridge


class OmniCoreService:
    """统一管理核心规范、平台注册表、三层插件引擎、熔断器与扩展钩子。"""

    def __init__(
        self,
        *,
        target: str = "windows",
        core_root: Optional[Path] = None,
        state_dir: Optional[Path] = None,
        binary_resolver: Optional[BinaryResolver] = None,
        platform_host: Optional[PlatformHost] = None,
    ):
        self.target = target
        self.core_root = Path(core_root) if core_root else find_omni_core_root()
        self.state_dir = resolve_state_dir(state_dir)
        self.binary_resolver = binary_resolver or BinaryResolver()
        self.platform_host = platform_host or PlatformHost()

        self.specs = SpecStore(core_root=self.core_root, state_dir=self.state_dir)
        self.registry = PlatformRegistry(self.specs)
        self.plugins = PluginStore(core_root=self.core_root, state_dir=self.state_dir)
        self.breaker = CircuitBreaker(self.specs)
        self.js_runtime = JsPluginRuntime(core_root=self.core_root, binary_resolver=self.binary_resolver)
        self.ytdlp_bridge = YtDlpAndPythonPluginBridge(self.plugins, state_dir=self.state_dir)

    def info(self) -> dict[str, Any]:
        manifest = self.specs.get_spec("core_manifest")
        js_kind, js_path = self.js_runtime.detect_engine()
        all_plugins = self.plugins.list_plugins(target=self.target)
        enabled_plugins = [p for p in all_plugins if p.get("enabled")]
        return {
            "serviceName": manifest.get("serviceName", "OmniUnifiedCore"),
            "specVersion": manifest.get("specVersion", 1),
            "pluginSchemaVersion": manifest.get("pluginSchemaVersion", 1),
            "target": self.target,
            "coreRoot": str(self.core_root),
            "stateDir": str(self.state_dir),
            "specsGeneration": self.specs.generation,
            "pluginsGeneration": self.plugins.generation,
            "jsRuntime": {"engine": js_kind, "available": bool(js_path), "path": js_path or ""},
            "ytdlpPluginDir": str(self.ytdlp_bridge.runtime_root),
            "pluginCount": len(all_plugins),
            "enabledPluginCount": len(enabled_plugins),
            "platformCount": len(self.registry.all_platforms()),
            "supportedPluginKinds": manifest.get("supportedPluginKinds", []),
            "openBreakers": self.breaker.snapshot(),
        }

    def reload(self) -> dict[str, Any]:
        self.specs.reload()
        self.plugins.reload()
        self.breaker.reset()
        sync_info = self.ytdlp_bridge.sync()
        return {"info": self.info(), "sync": sync_info}

    # --- 可编辑核心规范 ---
    def list_specs(self) -> list[dict[str, Any]]:
        return self.specs.list_specs()

    def get_spec(self, spec_id: str) -> dict[str, Any]:
        return {
            "id": spec_id,
            "overridden": self.specs.has_override(spec_id),
            "data": self.specs.get_spec(spec_id),
        }

    def save_spec(self, spec_id: str, payload: dict[str, Any]) -> dict[str, Any]:
        data = self.specs.save_override(spec_id, payload)
        return {"id": spec_id, "overridden": True, "data": data}

    def reset_spec(self, spec_id: str) -> dict[str, Any]:
        data = self.specs.reset_override(spec_id)
        return {"id": spec_id, "overridden": False, "data": data}

    # --- 插件 CRUD ---
    def list_plugins(self, *, include_script: bool = False) -> dict[str, Any]:
        return {
            "plugins": self.plugins.list_plugins(target=self.target, include_script=include_script),
            "builtinResolvers": self.plugins.list_builtin_resolvers(),
            "info": self.info(),
        }

    def get_plugin(self, plugin_id: str) -> dict[str, Any]:
        return self.plugins.get_plugin(plugin_id, target=self.target)

    def upsert_plugin(self, payload: dict[str, Any], *, create_only: bool = False) -> dict[str, Any]:
        item = self.plugins.upsert_plugin(payload, create_only=create_only, target=self.target)
        self.ytdlp_bridge.sync()
        return item

    def patch_plugin(
        self,
        plugin_id: str,
        *,
        enabled: Optional[bool] = None,
        priority: Optional[int] = None,
        config: Optional[dict[str, Any]] = None,
    ) -> dict[str, Any]:
        if plugin_id.startswith("builtin:"):
            return self.plugins.patch_builtin_resolver(plugin_id, enabled=enabled, priority=priority)
        item = self.plugins.patch_plugin(plugin_id, enabled=enabled, priority=priority, config=config, target=self.target)
        self.ytdlp_bridge.sync()
        return item

    def delete_plugin(self, plugin_id: str) -> dict[str, Any]:
        res = self.plugins.delete_plugin(plugin_id)
        self.ytdlp_bridge.sync()
        return res

    def export_plugin(self, plugin_id: str) -> dict[str, Any]:
        return self.plugins.export_plugin(plugin_id)

    # --- 插件执行与测试 ---
    def _plugin_timeout_ms(self) -> int:
        limits = (self.specs.get_spec("policies") or {}).get("limits") or {}
        return int(limits.get("maxPluginTimeoutMs", 15000))

    def execute_plugin(
        self,
        plugin: dict[str, Any],
        *,
        url: str,
        platform: str,
        capability: str,
        proxy: str = "",
        cookie_header: str = "",
        extra_context: Optional[dict[str, Any]] = None,
        allow_private: bool = False,
        http_handler: Optional[Callable[[dict[str, Any]], dict[str, Any]]] = None,
    ) -> Optional[dict[str, Any]]:
        kind = str(plugin.get("kind") or "")
        content_id = self.registry.extract_content_id(url, platform)
        timeout_ms = self._plugin_timeout_ms()

        if kind == "declarative":
            return run_declarative_plugin(
                plugin,
                url=url,
                platform=platform,
                capability=capability,
                content_id=content_id,
                proxy=proxy,
                cookie_header=cookie_header,
                timeout_sec=timeout_ms / 1000.0,
                allow_private=allow_private,
            )

        ctx = {
            "url": url,
            "platform": platform,
            "contentId": content_id,
            "capability": capability,
            "host": self.target,
            "config": copy.deepcopy(plugin.get("config") or {}),
            **(extra_context or {}),
        }

        if kind == "js":
            res = self.js_runtime.execute_hook(
                plugin,
                hook=capability,
                context=ctx,
                proxy=proxy,
                cookie_header=cookie_header,
                timeout_ms=timeout_ms,
                allow_private=allow_private,
                http_handler=http_handler,
            )
            if isinstance(res, dict):
                res.setdefault("pluginId", plugin["id"])
                if capability == "extractVideo":
                    res.setdefault("kind", "video")
                elif capability == "extractImages":
                    res.setdefault("kind", "images")
            return res

        if kind == "python":
            res = self.ytdlp_bridge.execute_python_hook(plugin, hook=capability, context=ctx)
            if isinstance(res, dict):
                res.setdefault("pluginId", plugin["id"])
            return res

        # ytdlp 与 webview_capture 插件由对应宿主通道直接加载
        return None

    def run_plugins_for(
        self,
        *,
        url: str,
        platform: str,
        capability: str,
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        extra_context: Optional[dict[str, Any]] = None,
        allow_private: bool = False,
    ) -> tuple[Optional[dict[str, Any]], Optional[str], list[dict[str, Any]]]:
        """按优先级依次运行匹配插件，带熔断隔离；任一插件异常默认降级不破坏内置解析。"""
        candidates = self.plugins.matching_plugins(
            url=url,
            platform=platform,
            capability=capability,
            target=self.target,
        )
        attempts: list[dict[str, Any]] = []
        for plugin in candidates:
            pid = plugin["id"]
            if plugin.get("kind") in ("ytdlp", "webview_capture"):
                continue
            if self.breaker.is_open(platform, f"plugin:{pid}"):
                attempts.append({"pluginId": pid, "status": "circuit_open"})
                continue
            started = time.monotonic()
            try:
                cookie_header = cookie_header_fn(platform, url) if cookie_header_fn else ""
                result = self.execute_plugin(
                    plugin,
                    url=url,
                    platform=platform,
                    capability=capability,
                    proxy=proxy,
                    cookie_header=cookie_header,
                    extra_context=extra_context,
                    allow_private=allow_private,
                )
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                if result is not None:
                    self.breaker.record_success(platform, f"plugin:{pid}")
                    attempts.append({"pluginId": pid, "status": "matched", "elapsedMs": elapsed_ms})
                    return result, pid, attempts
                attempts.append({"pluginId": pid, "status": "skipped", "elapsedMs": elapsed_ms})
            except Exception as exc:
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                self.breaker.record_failure(platform, f"plugin:{pid}")
                attempts.append({
                    "pluginId": pid,
                    "status": "error",
                    "errorCode": classify_code(exc, catalog=self.specs.get_spec("error_catalog")),
                    "error": sanitize(exc),
                    "elapsedMs": elapsed_ms,
                })
        return None, None, attempts

    def test_plugin(
        self,
        plugin_id: str,
        *,
        url: str,
        capability: str = "extractVideo",
        proxy: str = "",
        allow_private: bool = False,
    ) -> dict[str, Any]:
        """沙盒干跑测试单个插件，返回详细诊断结果（供三端编辑器实时调试）。"""
        rec = self.plugins.get_plugin_record(plugin_id)
        if not rec:
            raise KeyError(f"插件不存在: {plugin_id}")
        platform = self.registry.detect_platform(url)
        started = time.monotonic()
        if rec.get("kind") == "ytdlp":
            return {
                "ok": True,
                "pluginId": plugin_id,
                "platform": platform,
                "capability": capability,
                "elapsedMs": round((time.monotonic() - started) * 1000, 1),
                "message": "yt-dlp 插件已同步至 yt_dlp_plugins 目录，将在 yt-dlp 解析时自动加载",
                "runtimeDir": str(self.ytdlp_bridge.runtime_root),
            }
        try:
            res = self.execute_plugin(
                rec,
                url=url,
                platform=platform,
                capability=capability,
                proxy=proxy,
                allow_private=allow_private,
            )
            return {
                "ok": True,
                "matched": res is not None,
                "pluginId": plugin_id,
                "platform": platform,
                "capability": capability,
                "elapsedMs": round((time.monotonic() - started) * 1000, 1),
                "result": res,
            }
        except Exception as exc:
            err_code = classify_code(exc, catalog=self.specs.get_spec("error_catalog"))
            return {
                "ok": False,
                "matched": False,
                "pluginId": plugin_id,
                "platform": platform,
                "capability": capability,
                "elapsedMs": round((time.monotonic() - started) * 1000, 1),
                "errorCode": err_code,
                "numericCode": numeric_code(err_code, catalog=self.specs.get_spec("error_catalog")),
                "error": sanitize(exc),
            }
