"""OmniCoreService：跨端统一底层核心服务门面（显式上下文注入，统一安全与期限治理）。"""

from __future__ import annotations

import copy
import time
from pathlib import Path
from typing import Any, Callable, Optional

from . import find_omni_core_root
from .declarative_runner import run_declarative_plugin
from .errors import code as classify_code, numeric_code, sanitize
from .extension_tx import ExtensionTransactionManager, normalize_registry_feed
from .host_bridge import BinaryResolver, PlatformHost, resolve_state_dir
from .http_broker import HostHttpBroker
from .js_runtime import JsPluginRuntime
from .operations import load_capabilities_contract
from .plugin_store import PluginStore
from .registry import PlatformRegistry
from .router import CircuitBreaker
from .security import (
    CancelToken,
    ExecutionDeadline,
    PermissionDeniedError,
    PluginCancelledError,
    PluginTimeoutError,
    assert_plugin_authorized,
)
from .source_refs import SourceRefStore
from .specs import SpecStore
from .supervisor import ExtensionSupervisor
from .ytdlp_plugin_bridge import YtDlpAndPythonPluginBridge


class OmniCoreService:
    """统一管理核心规范、平台注册表、三层插件引擎、安全 HTTP 代理、熔断器与扩展钩子。"""

    def __init__(
        self,
        *,
        target: str = "windows",
        core_root: Optional[Path] = None,
        state_dir: Optional[Path] = None,
        binary_resolver: Optional[BinaryResolver] = None,
        platform_host: Optional[PlatformHost] = None,
        python_executor: Optional[Callable[..., Any]] = None,
        worker_pool: Optional[Any] = None,
    ):
        self.target = target
        self.core_root = Path(core_root) if core_root else find_omni_core_root()
        self.state_dir = resolve_state_dir(state_dir)
        self.binary_resolver = binary_resolver or BinaryResolver()
        self.platform_host = platform_host or PlatformHost()
        self._python_executor = python_executor
        self.worker_pool = worker_pool

        self.specs = SpecStore(core_root=self.core_root, state_dir=self.state_dir)
        self.registry = PlatformRegistry(self.specs)
        self.plugins = PluginStore(core_root=self.core_root, state_dir=self.state_dir)
        self.breaker = CircuitBreaker(self.specs)
        self.http_broker = HostHttpBroker()
        self.source_refs = SourceRefStore()
        self.supervisor = ExtensionSupervisor()
        self.js_runtime = JsPluginRuntime(
            core_root=self.core_root,
            binary_resolver=self.binary_resolver,
            http_broker=self.http_broker,
        )
        self.ytdlp_bridge = YtDlpAndPythonPluginBridge(self.plugins, state_dir=self.state_dir)
        self.tx_manager = ExtensionTransactionManager(
            self.plugins,
            core_root=self.core_root,
            state_dir=self.state_dir,
            target=self.target,
            pinned_snapshots_fn=self.supervisor.pinned_snapshots,
            cancel_plugin_ops_fn=self._cancel_ops_for_plugin,
            dependency_probe_fn=self._probe_dependencies,
        )

    def _cancel_ops_for_plugin(self, plugin_id: str, reason: str) -> int:
        count = 0
        for op in self.supervisor.list_operations(limit=200):
            if op.get("state") in ("COMPLETED", "FAILED", "CANCELLED"):
                continue
            snap = op.get("pluginVersionSnapshot") or {}
            prov = str(op.get("providerId") or "")
            if prov == f"plugin:{plugin_id}" or snap.get("pluginId") == plugin_id:
                self.supervisor.cancel_operation(str(op["operationId"]), reason=reason)
                count += 1
        return count

    def _probe_dependencies(self) -> dict[str, Optional[str]]:
        deps: dict[str, Optional[str]] = {}
        ffmpeg_path = self.binary_resolver.find("ffmpeg")
        ffprobe_path = self.binary_resolver.find("ffprobe")
        deps["ffmpeg"] = "available" if ffmpeg_path else None
        deps["ffprobe"] = "available" if ffprobe_path else None
        js_kind, js_path = self.js_runtime.detect_engine()
        deps["deno"] = "available" if (js_kind == "deno" and js_path) else None
        deps["quickjs"] = "available" if (js_kind == "quickjs" and js_path) else None
        try:
            import yt_dlp  # type: ignore
            deps["yt-dlp"] = str(getattr(yt_dlp, "version", None).__version__ if hasattr(getattr(yt_dlp, "version", None), "__version__") else "available")
        except Exception:
            deps["yt-dlp"] = None
        try:
            import yt_dlp_ejs  # type: ignore
            deps["yt-dlp-ejs"] = str(getattr(yt_dlp_ejs, "__version__", "available"))
        except Exception:
            deps["yt-dlp-ejs"] = None
        return deps

    # --- 阶段 5：统一扩展中心事务安装、回滚、信任撤销与诊断 ---
    def install_extension_tx(
        self,
        payload: dict[str, Any],
        *,
        source: str = "import",
        preserve_user_config: bool = True,
        trusted_hmac_keys: Optional[dict[str, tuple[str, str]]] = None,
        available_deps: Optional[dict[str, Optional[str]]] = None,
    ) -> dict[str, Any]:
        res = self.tx_manager.install_or_update(
            payload,
            source=source,
            preserve_user_config=preserve_user_config,
            trusted_hmac_keys=trusted_hmac_keys,
            available_deps=available_deps,
        )
        self.ytdlp_bridge.sync()
        return res

    def rollback_extension(self, plugin_id: str, *, target_version: Optional[str] = None) -> dict[str, Any]:
        res = self.tx_manager.rollback(plugin_id, target_version=target_version)
        self.ytdlp_bridge.sync()
        return res

    def list_extension_versions(self, plugin_id: str) -> dict[str, Any]:
        return self.tx_manager.list_versions(plugin_id)

    def set_extension_trust(self, plugin_id: str, *, trust_level: str, revoke_active: bool = False) -> dict[str, Any]:
        res = self.tx_manager.set_trust_and_revoke(plugin_id, trust_level=trust_level, revoke_active=revoke_active)
        self.ytdlp_bridge.sync()
        return res

    def normalize_registry_feed(self, doc: dict[str, Any], *, installed_versions: Optional[dict[str, str]] = None) -> dict[str, Any]:
        inst = dict(installed_versions or {})
        for p in self.plugins.list_plugins(target=self.target):
            inst.setdefault(str(p.get("id") or ""), str(p.get("version") or ""))
        return normalize_registry_feed(doc, host_target=self.target, installed_versions=inst)

    def extension_diagnostics(self) -> dict[str, Any]:
        return {
            "schemaVersion": 2,
            "info": self.info(),
            "supervisor": self.supervisor.status(),
            "pinnedSnapshots": self.supervisor.pinned_snapshots(),
            "workerPool": self.worker_pool.status() if self.worker_pool is not None else {"activeWorkers": 0},
            "sourceRefs": self.source_refs.stats(),
            "openBreakers": self.breaker.snapshot(),
            "tx": self.tx_manager.diagnostics(),
        }

    def shutdown(self) -> None:
        """优雅关闭核心服务：取消在途监督操作、释放连接池并销毁全部隔离 Worker 进程。"""
        try:
            self.supervisor.cancel_all(reason="核心服务关闭")
        except Exception:
            pass
        try:
            self.http_broker.close()
        except Exception:
            pass
        if self.worker_pool is not None and hasattr(self.worker_pool, "shutdown"):
            try:
                self.worker_pool.shutdown()
            except Exception:
                pass

    def info(self) -> dict[str, Any]:
        manifest = self.specs.get_spec("core_manifest")
        js_kind, js_path = self.js_runtime.detect_engine()
        all_plugins = self.plugins.list_plugins(target=self.target)
        enabled_plugins = [p for p in all_plugins if p.get("enabled")]
        return {
            "serviceName": manifest.get("serviceName", "OmniUnifiedCore"),
            "architectureVersion": "v2",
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
            "sourceRefs": self.source_refs.stats(),
        }

    def get_capabilities(self) -> dict[str, Any]:
        """返回当前端能力协商矩阵（含 V2 标准能力协议版本与运行时探测状态）。"""
        contract = load_capabilities_contract(self.core_root, target=self.target)
        js_kind, js_path = self.js_runtime.detect_engine()
        contract["apiVersions"] = [1, 2]
        contract["pluginSchemas"] = ["omni-plugin/v1", "omni-plugin/v2"]
        contract["runtime"] = {
            "jsEngine": js_kind,
            "jsAvailable": bool(js_path),
            "platformCount": len(self.registry.all_platforms()),
        }
        return contract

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

    def upsert_plugin(
        self,
        payload: dict[str, Any],
        *,
        create_only: bool = False,
        source: str = "local_edit",
    ) -> dict[str, Any]:
        item = self.plugins.upsert_plugin(payload, create_only=create_only, target=self.target, source=source)
        self.ytdlp_bridge.sync()
        return item

    def import_plugin(self, payload: dict[str, Any]) -> dict[str, Any]:
        """外部导入插件：未验证代码插件默认禁用且未授权，防止导入即执行不可信代码。"""
        item = self.plugins.import_plugin(payload, target=self.target)
        self.ytdlp_bridge.sync()
        return item

    def patch_plugin(
        self,
        plugin_id: str,
        *,
        enabled: Optional[bool] = None,
        priority: Optional[int] = None,
        config: Optional[dict[str, Any]] = None,
        authorized: Optional[bool] = None,
        trust_level: Optional[str] = None,
    ) -> dict[str, Any]:
        if plugin_id.startswith("builtin:"):
            return self.plugins.patch_builtin_resolver(plugin_id, enabled=enabled, priority=priority)
        item = self.plugins.patch_plugin(
            plugin_id,
            enabled=enabled,
            priority=priority,
            config=config,
            authorized=authorized,
            trust_level=trust_level,
            target=self.target,
        )
        self.ytdlp_bridge.sync()
        return item

    def delete_plugin(self, plugin_id: str) -> dict[str, Any]:
        res = self.tx_manager.safe_delete_or_reset(plugin_id)
        self.ytdlp_bridge.sync()
        return res

    def export_plugin(self, plugin_id: str) -> dict[str, Any]:
        return self.plugins.export_plugin(plugin_id)

    # --- 插件执行与测试 ---
    def _plugin_timeout_ms(self) -> int:
        limits = (self.specs.get_spec("policies") or {}).get("limits") or {}
        return int(limits.get("maxPluginTimeoutMs", 15000))

    def _analyze_plugin_budget_ms(self) -> int:
        limits = (self.specs.get_spec("policies") or {}).get("limits") or {}
        single = int(limits.get("maxPluginTimeoutMs", 15000))
        return int(limits.get("maxAnalyzePluginBudgetMs", max(single, min(single * 2, 25000))))

    def execute_plugin(
        self,
        plugin: dict[str, Any],
        *,
        url: str,
        platform: str,
        capability: str,
        proxy: str = "",
        cookie_header: str = "",
        cookie_resolver: Optional[Callable[[str, str], str]] = None,
        extra_context: Optional[dict[str, Any]] = None,
        timeout_ms: Optional[int] = None,
        deadline: Optional[ExecutionDeadline] = None,
        cancel_token: Optional[CancelToken] = None,
        allow_private: bool = False,
        http_handler: Optional[Callable[[dict[str, Any]], dict[str, Any]]] = None,
    ) -> Optional[dict[str, Any]]:
        assert_plugin_authorized(plugin)
        kind = str(plugin.get("kind") or "")
        content_id = self.registry.extract_content_id(url, platform)
        eff_timeout = int(timeout_ms) if timeout_ms is not None else self._plugin_timeout_ms()
        eff_deadline = deadline or ExecutionDeadline(eff_timeout)
        eff_deadline.check(cancel_token, label=f"plugin:{plugin.get('id')}")

        if kind == "declarative":
            return run_declarative_plugin(
                plugin,
                url=url,
                platform=platform,
                capability=capability,
                content_id=content_id,
                proxy=proxy,
                cookie_header=cookie_header,
                cookie_resolver=cookie_resolver,
                timeout_sec=eff_deadline.remaining_sec(),
                deadline=eff_deadline,
                cancel_token=cancel_token,
                allow_private=allow_private,
                http_broker=self.http_broker,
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
                cookie_resolver=cookie_resolver,
                timeout_ms=eff_deadline.remaining_ms(),
                deadline=eff_deadline,
                cancel_token=cancel_token,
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
            if self._python_executor is not None:
                res = self._python_executor(
                    plugin,
                    hook=capability,
                    context=ctx,
                    deadline=eff_deadline,
                    cancel_token=cancel_token,
                    timeout_ms=eff_deadline.remaining_ms(),
                )
            else:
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
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
        exclude_ids: Optional[set[str]] = None,
    ) -> tuple[Optional[dict[str, Any]], Optional[str], list[dict[str, Any]]]:
        """按优先级依次运行匹配插件，受总耗时预算、熔断与取消边界保护。

        关键边界：
        - 绝不预取整段 Cookie 注入跨站请求，而是将 cookie_header_fn 作为逐跳回调交给 HostHttpBroker；
        - 用户取消（CANCELLED）立即中止且绝不计入熔断器故障；
        - 单次解析多插件共享总预算，防止连续失败叠加耗时。
        """
        candidates = self.plugins.matching_plugins(
            url=url,
            platform=platform,
            capability=capability,
            target=self.target,
        )
        if exclude_ids:
            candidates = [p for p in candidates if p["id"] not in exclude_ids]
        attempts: list[dict[str, Any]] = []
        if not candidates:
            return None, None, attempts

        single_cap_ms = self._plugin_timeout_ms()
        overall_deadline = ExecutionDeadline(
            int(total_budget_ms) if total_budget_ms is not None else self._analyze_plugin_budget_ms()
        )
        catalog = self.specs.get_spec("error_catalog")

        for plugin in candidates:
            pid = plugin["id"]
            if plugin.get("kind") in ("ytdlp", "webview_capture"):
                continue
            if cancel_token is not None and cancel_token.is_cancelled:
                attempts.append({"pluginId": pid, "status": "cancelled", "errorCode": "CANCELLED"})
                raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}")
            if overall_deadline.expired():
                attempts.append({"pluginId": pid, "status": "budget_exhausted", "errorCode": "PLUGIN_ERROR"})
                break
            if self.breaker.is_open(platform, f"plugin:{pid}"):
                attempts.append({"pluginId": pid, "status": "circuit_open"})
                continue

            started = time.monotonic()
            plugin_deadline = overall_deadline.child(single_cap_ms)
            try:
                result = self.execute_plugin(
                    plugin,
                    url=url,
                    platform=platform,
                    capability=capability,
                    proxy=proxy,
                    cookie_resolver=cookie_header_fn,
                    extra_context=extra_context,
                    deadline=plugin_deadline,
                    cancel_token=cancel_token,
                    allow_private=allow_private,
                )
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                if result is not None:
                    self.breaker.record_success(platform, f"plugin:{pid}")
                    attempts.append({"pluginId": pid, "status": "matched", "elapsedMs": elapsed_ms})
                    return result, pid, attempts
                attempts.append({"pluginId": pid, "status": "skipped", "elapsedMs": elapsed_ms})
            except PluginCancelledError:
                # 严禁将取消计入插件故障熔断
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                attempts.append({"pluginId": pid, "status": "cancelled", "errorCode": "CANCELLED", "elapsedMs": elapsed_ms})
                raise
            except PermissionDeniedError as exc:
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                self.breaker.record_failure(platform, f"plugin:{pid}")
                attempts.append({
                    "pluginId": pid,
                    "status": "permission_denied",
                    "errorCode": "ACCESS_DENIED",
                    "error": sanitize(exc),
                    "elapsedMs": elapsed_ms,
                })
            except PluginTimeoutError as exc:
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                self.breaker.record_failure(platform, f"plugin:{pid}")
                attempts.append({
                    "pluginId": pid,
                    "status": "timeout",
                    "errorCode": "PLUGIN_ERROR",
                    "error": sanitize(exc),
                    "elapsedMs": elapsed_ms,
                })
            except Exception as exc:
                elapsed_ms = round((time.monotonic() - started) * 1000, 1)
                err_code = classify_code(exc, catalog=catalog)
                if err_code == "CANCELLED":
                    attempts.append({"pluginId": pid, "status": "cancelled", "errorCode": "CANCELLED", "elapsedMs": elapsed_ms})
                    raise PluginCancelledError(sanitize(exc)) from exc
                self.breaker.record_failure(platform, f"plugin:{pid}")
                status_tag = "rate_limited" if err_code == "RATE_LIMITED" else "error"
                attempts.append({
                    "pluginId": pid,
                    "status": status_tag,
                    "errorCode": err_code,
                    "error": sanitize(exc),
                    "elapsedMs": elapsed_ms,
                })
        return None, None, attempts

    def normalize_url(
        self,
        *,
        url: str,
        platform: str = "",
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> tuple[str, list[dict[str, Any]]]:
        """标准能力 normalizeUrl（兼容 legacy beforeAnalyze 钩子），按优先级链式标准化 URL（含防 SSRF 改写校验）。"""
        from .http_broker import assert_public_http_url

        current = str(url or "").strip()
        eff_platform = platform or self.registry.detect_platform(current)
        all_attempts: list[dict[str, Any]] = []
        seen_ids: set[str] = set()
        for cap in ("normalizeUrl", "beforeAnalyze"):
            candidates = [
                p for p in self.plugins.matching_plugins(url=current, platform=eff_platform, capability=cap, target=self.target)
                if p["id"] not in seen_ids
            ]
            if not candidates:
                continue
            res, pid, attempts = self.run_plugins_for(
                url=current,
                platform=eff_platform,
                capability=cap,
                proxy=proxy,
                cookie_header_fn=cookie_header_fn,
                cancel_token=cancel_token,
                total_budget_ms=total_budget_ms,
                allow_private=allow_private,
                exclude_ids=seen_ids,
            )
            all_attempts.extend(attempts)
            if pid:
                seen_ids.add(pid)
            if isinstance(res, dict):
                cand = str(res.get("url") or res.get("normalizedUrl") or "").strip()
                if cand.startswith(("http://", "https://")):
                    try:
                        assert_public_http_url(cand, allow_private=allow_private)
                        current = cand
                        eff_platform = self.registry.detect_platform(current)
                    except Exception:
                        all_attempts.append({"pluginId": pid or "", "status": "ssrf_blocked", "errorCode": "ACCESS_DENIED"})
        return current, all_attempts

    def detect_platform(
        self,
        url: str,
        *,
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> str:
        """标准能力 detectPlatform：优先使用共享平台注册表，仅在未识别时按需调用 detectPlatform 插件。"""
        builtin = self.registry.detect_platform(url)
        if builtin and builtin not in ("网络视频", "未知平台", "其他", "unknown", "other"):
            return builtin
        budget = min(2000, self._plugin_timeout_ms())
        if total_budget_ms is not None:
            budget = min(budget, max(100, int(total_budget_ms)))
        res, _, _ = self.run_plugins_for(
            url=url,
            platform=builtin or "其他",
            capability="detectPlatform",
            proxy=proxy,
            cookie_header_fn=cookie_header_fn,
            cancel_token=cancel_token,
            total_budget_ms=budget,
            allow_private=allow_private,
        )
        if isinstance(res, dict):
            cand = str(res.get("platform") or res.get("siteName") or "").strip()
            if cand and len(cand) <= 64:
                return cand
        return builtin

    def extract_audio(
        self,
        *,
        url: str,
        platform: str,
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> tuple[Optional[dict[str, Any]], Optional[str], list[dict[str, Any]]]:
        """标准能力 extractAudio：按优先级运行音频专用插件。"""
        return self.run_plugins_for(
            url=url,
            platform=platform,
            capability="extractAudio",
            proxy=proxy,
            cookie_header_fn=cookie_header_fn,
            cancel_token=cancel_token,
            total_budget_ms=total_budget_ms,
            allow_private=allow_private,
        )

    def extract_profile(
        self,
        *,
        url: str,
        platform: str,
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> tuple[Optional[dict[str, Any]], Optional[str], list[dict[str, Any]]]:
        """标准能力 extractProfile：按优先级运行主页/合集提取插件。"""
        return self.run_plugins_for(
            url=url,
            platform=platform,
            capability="extractProfile",
            proxy=proxy,
            cookie_header_fn=cookie_header_fn,
            cancel_token=cancel_token,
            total_budget_ms=total_budget_ms,
            allow_private=allow_private,
        )

    def transform_formats(
        self,
        *,
        url: str,
        platform: str,
        formats: list[dict[str, Any]],
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
        """标准能力 transformFormats：允许插件过滤/重排/标注格式选项，严禁 URL 注入 formatId、重复 formatId 或清空合法列表。"""
        if not formats:
            return [], []
        candidates = self.plugins.matching_plugins(url=url, platform=platform, capability="transformFormats", target=self.target)
        if not candidates:
            return list(formats), []
        orig_by_id = {str(f.get("formatId") or ""): f for f in formats if isinstance(f, dict) and f.get("formatId")}
        budget = min(5000, self._plugin_timeout_ms())
        if total_budget_ms is not None:
            budget = min(budget, max(100, int(total_budget_ms)))
        res, _, attempts = self.run_plugins_for(
            url=url,
            platform=platform,
            capability="transformFormats",
            proxy=proxy,
            cookie_header_fn=cookie_header_fn,
            extra_context={"formats": copy.deepcopy(formats)},
            cancel_token=cancel_token,
            total_budget_ms=budget,
            allow_private=allow_private,
        )
        if not isinstance(res, dict) or not isinstance(res.get("formats"), list):
            return list(formats), attempts
        transformed: list[dict[str, Any]] = []
        seen_fids: set[str] = set()
        for item in res["formats"]:
            if not isinstance(item, dict):
                continue
            fid = str(item.get("formatId") or "").strip()
            if not fid or fid.startswith(("http://", "https://")) or fid not in orig_by_id or fid in seen_fids:
                continue
            seen_fids.add(fid)
            merged = dict(orig_by_id[fid])
            for safe_key in ("resolutionLabel", "note", "ext", "container", "dynamicRange", "recommended"):
                if safe_key in item and item[safe_key] is not None:
                    merged[safe_key] = item[safe_key]
            transformed.append(merged)
        return (transformed if transformed else list(formats)), attempts

    def plan_download(
        self,
        *,
        url: str,
        platform: str,
        plan: dict[str, Any],
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> tuple[dict[str, Any], list[dict[str, Any]]]:
        """标准能力 planDownload（兼容 beforeDownload）：仅合入白名单安全字段，拦截凭据头与 CRLF 注入。"""
        import re as _re

        eff = dict(plan or {})
        all_attempts: list[dict[str, Any]] = []
        seen_ids: set[str] = set()
        budget = min(5000, self._plugin_timeout_ms())
        if total_budget_ms is not None:
            budget = min(budget, max(100, int(total_budget_ms)))
        header_name_re = _re.compile(r"^[A-Za-z0-9-]+$")
        for cap in ("planDownload", "beforeDownload"):
            candidates = [
                p for p in self.plugins.matching_plugins(url=url, platform=platform, capability=cap, target=self.target)
                if p["id"] not in seen_ids
            ]
            if not candidates:
                continue
            res, pid, attempts = self.run_plugins_for(
                url=url,
                platform=platform,
                capability=cap,
                proxy=proxy,
                cookie_header_fn=cookie_header_fn,
                extra_context={"plan": copy.deepcopy(eff)},
                cancel_token=cancel_token,
                total_budget_ms=budget,
                allow_private=allow_private,
                exclude_ids=seen_ids,
            )
            all_attempts.extend(attempts)
            if pid:
                seen_ids.add(pid)
            if not isinstance(res, dict):
                continue
            for key in ("title", "filename", "container", "downloadType", "preferredQuality"):
                val = res.get(key)
                if isinstance(val, str) and val.strip():
                    cleaned = val.replace("\r", "").replace("\n", "").replace("\x00", "").strip()
                    if cleaned:
                        eff[key] = cleaned[:200]
            if isinstance(res.get("headers"), dict):
                safe_headers = dict(eff.get("headers") or {})
                for hk, hv in res["headers"].items():
                    hk_raw = str(hk or "").strip()
                    hv_raw = str(hv or "").strip()
                    if not hk_raw or not header_name_re.fullmatch(hk_raw):
                        continue
                    if any(ch in hv_raw for ch in ("\r", "\n", "\x00")):
                        continue
                    hkl = hk_raw.lower()
                    if hkl in ("cookie", "authorization", "proxy-authorization", "host"):
                        continue
                    safe_headers[hk_raw] = hv_raw[:1024]
                eff["headers"] = safe_headers
        return eff, all_attempts

    def post_process(
        self,
        *,
        url: str,
        platform: str,
        artifact: dict[str, Any],
        proxy: str = "",
        cookie_header_fn: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        total_budget_ms: Optional[int] = None,
        allow_private: bool = False,
    ) -> tuple[Optional[dict[str, Any]], list[dict[str, Any]]]:
        """标准能力 postProcess（只读元数据/通知钩子，异常严格隔离，绝不影响已校验成品状态）。"""
        candidates = self.plugins.matching_plugins(url=url, platform=platform, capability="postProcess", target=self.target)
        if not candidates:
            return None, []
        safe_artifact = {
            k: artifact.get(k)
            for k in ("taskId", "title", "platform", "downloadType", "fileName", "fileSizeBytes", "extension")
            if k in (artifact or {})
        }
        budget = min(10000, self._plugin_timeout_ms())
        if total_budget_ms is not None:
            budget = min(budget, max(100, int(total_budget_ms)))
        try:
            res, _, attempts = self.run_plugins_for(
                url=url,
                platform=platform,
                capability="postProcess",
                proxy=proxy,
                cookie_header_fn=cookie_header_fn,
                extra_context={"artifact": safe_artifact},
                cancel_token=cancel_token,
                total_budget_ms=budget,
                allow_private=allow_private,
            )
            return (res if isinstance(res, dict) else None), attempts
        except Exception as exc:
            return None, [{"status": "isolated_error", "error": sanitize(exc)}]

    def test_plugin(
        self,
        plugin_id: str,
        *,
        url: str,
        capability: str = "extractVideo",
        proxy: str = "",
        cookie_resolver: Optional[Callable[[str, str], str]] = None,
        cancel_token: Optional[CancelToken] = None,
        allow_private: bool = False,
    ) -> dict[str, Any]:
        """受控干跑测试单个插件，返回详细诊断结果（敏感字段已脱敏）。"""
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
                cookie_resolver=cookie_resolver,
                cancel_token=cancel_token,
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
