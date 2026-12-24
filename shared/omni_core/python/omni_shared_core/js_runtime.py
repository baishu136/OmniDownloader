"""跨端 JS 插件独立子进程运行时（兼容 Node.js / Deno / QuickJS，stdio JSON-RPC 同步桥接）。

V2 安全加固：
- 所有 http.request RPC 统一经由 HostHttpBroker 执行权限校验、逐跳重定向 SSRF/Cookie 隔离与流式上限；
- 独立守护线程并发消费并截断 stderr（上限 64KB），彻底避免子进程管道阻塞死锁；
- 统一继承 ExecutionDeadline 与 CancelToken，超时或取消立即终止子进程并释放管道资源；
- 缓存静态 bootstrap 脚本，减少重复磁盘 I/O。
"""

from __future__ import annotations

import hashlib
import json
import os
import subprocess
import tempfile
import threading
import time
from pathlib import Path
from typing import Any, Callable, Optional
from urllib.parse import parse_qs, urlsplit

from . import find_omni_core_root
from .declarative_runner import _legacy_cookie_resolver
from .errors import code as classify_code, sanitize
from .host_bridge import BinaryResolver
from .http_broker import HostHttpBroker, get_default_http_broker
from .security import (
    CancelToken,
    ExecutionDeadline,
    PermissionDeniedError,
    PluginCancelledError,
    PluginTimeoutError,
    assert_plugin_authorized,
)

_RPC_PREFIX = "__OMNI_RPC__:"
_RESULT_PREFIX = "__OMNI_RESULT__:"
_MAX_STDERR_CHARS = 65536
_MAX_RPC_CALLS = 64

_RUNNER_SHIM = r"""
(function() {
  var isDeno = typeof Deno !== 'undefined' && typeof Deno.stdin !== 'undefined';
  var isQuickJS = typeof std !== 'undefined' && typeof std.in !== 'undefined';
  var isNode = !isDeno && !isQuickJS && typeof process !== 'undefined' && typeof require === 'function';

  function writeLine(str) {
    if (isQuickJS) {
      std.out.puts(str + '\n');
      std.out.flush();
    } else if (isDeno) {
      var data = new TextEncoder().encode(str + '\n');
      var offset = 0;
      while (offset < data.length) {
        offset += Deno.stdout.writeSync(data.subarray(offset));
      }
    } else if (isNode) {
      var fs = require('fs');
      fs.writeSync(1, str + '\n');
    }
  }

  function readLine() {
    if (isQuickJS) {
      return std.in.getline();
    }
    if (isDeno) {
      var bytes = [];
      var buf = new Uint8Array(1);
      while (true) {
        var n = Deno.stdin.readSync(buf);
        if (n === null || n === 0) break;
        if (buf[0] === 10) break;
        if (buf[0] !== 13) bytes.push(buf[0]);
      }
      return new TextDecoder().decode(new Uint8Array(bytes));
    }
    if (isNode) {
      var fs = require('fs');
      var out = [];
      var b = Buffer.alloc(1);
      while (true) {
        var r = 0;
        try { r = fs.readSync(0, b, 0, 1, null); } catch (e) {
          if (e && e.code === 'EAGAIN') continue;
          break;
        }
        if (r === 0) break;
        if (b[0] === 10) break;
        if (b[0] !== 13) out.push(b[0]);
      }
      return Buffer.from(out).toString('utf8');
    }
    throw new Error('Unsupported JS runtime');
  }

  globalThis.__omni_host_call = function(op, payloadJson) {
    writeLine('__OMNI_RPC__:' + JSON.stringify({ op: op, payload: JSON.parse(payloadJson || '{}') }));
    return readLine();
  };
  globalThis.module = { exports: {} };
  globalThis.exports = globalThis.module.exports;
})();
"""


def _kill_process_tree(proc: subprocess.Popen[str]) -> None:
    if proc.poll() is not None:
        return
    if os.name == "nt":
        try:
            subprocess.run(
                ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=3,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except Exception:
            pass
    try:
        proc.kill()
    except OSError:
        pass


class JsPluginRuntime:
    """在独立子进程中执行 OmniPlugin JS 插件，并向插件暴露安全可控的 Host Bridge。"""

    def __init__(
        self,
        *,
        core_root: Optional[Path] = None,
        binary_resolver: Optional[BinaryResolver] = None,
        http_broker: Optional[HostHttpBroker] = None,
    ):
        self.core_root = Path(core_root) if core_root else find_omni_core_root()
        self.binary_resolver = binary_resolver or BinaryResolver()
        self.http_broker = http_broker or get_default_http_broker()
        self._bootstrap_lock = threading.Lock()
        self._bootstrap_cache: Optional[tuple[float, str]] = None

    def detect_engine(self) -> tuple[str, Optional[str]]:
        """探测可用 JS 引擎，按 QuickJS / Node / Deno 顺序返回 (kind, path)。"""
        qjs = self.binary_resolver.find("qjs", env_var="OMNI_QJS_PATH")
        if qjs:
            return "quickjs", qjs
        node = self.binary_resolver.find("node", env_var="OMNI_NODE_PATH")
        if node:
            return "node", node
        deno = self.binary_resolver.find("deno", env_var="OMNI_DENO_PATH")
        if deno:
            return "deno", deno
        return "none", None

    def _build_command(self, engine_kind: str, engine_path: str, script_path: Path) -> list[str]:
        if engine_kind == "quickjs":
            return [engine_path, "--std", str(script_path)]
        if engine_kind == "deno":
            return [engine_path, "run", "--no-prompt", "--no-remote", "--allow-read=" + str(script_path), str(script_path)]
        return [engine_path, str(script_path)]

    def _bootstrap_code(self) -> str:
        path = self.core_root / "scripts" / "omni_bridge_bootstrap.js"
        if not path.is_file():
            raise RuntimeError("[DEPENDENCY_MISSING] 缺少 omni_bridge_bootstrap.js")
        mtime = path.stat().st_mtime
        with self._bootstrap_lock:
            if self._bootstrap_cache and self._bootstrap_cache[0] == mtime:
                return self._bootstrap_cache[1]
            content = path.read_text("utf-8")
            self._bootstrap_cache = (mtime, content)
            return content

    def execute_hook(
        self,
        plugin: dict[str, Any],
        *,
        hook: str,
        context: dict[str, Any],
        proxy: str = "",
        cookie_header: str = "",
        cookie_resolver: Optional[Callable[[str, str], str]] = None,
        timeout_ms: int = 15000,
        deadline: Optional[ExecutionDeadline] = None,
        cancel_token: Optional[CancelToken] = None,
        allow_private: bool = False,
        http_handler: Optional[Callable[[dict[str, Any]], dict[str, Any]]] = None,
    ) -> Optional[Any]:
        assert_plugin_authorized(plugin)
        eff_deadline = deadline or ExecutionDeadline(timeout_ms)
        eff_deadline.check(cancel_token, label=f"plugin:{plugin.get('id')}")

        engine_kind, engine_path = self.detect_engine()
        if not engine_path:
            raise RuntimeError("[DEPENDENCY_MISSING] 未检测到可用 JS 运行时（需要 qjs / node / deno）")

        plugin_script = str(plugin.get("script") or "")
        if not plugin_script.strip():
            raise ValueError(f"[PLUGIN_ERROR] JS 插件 {plugin.get('id')} 缺少脚本内容")

        bootstrap = self._bootstrap_code()
        invoke_tail = (
            "\n;(function(){\n"
            "  if (typeof OmniPlugin !== 'undefined' && OmniPlugin) { globalThis.OmniPlugin = OmniPlugin; }\n"
            "  else if (typeof module !== 'undefined' && module && module.exports && Object.keys(module.exports).length) { globalThis.OmniPlugin = module.exports; }\n"
            f"  var __res = globalThis.__omni_invoke_plugin({json.dumps(hook)}, {json.dumps(json.dumps(context, ensure_ascii=False))});\n"
            "  var __line = '__OMNI_RESULT__:' + __res;\n"
            "  if (typeof std !== 'undefined' && std.out) { std.out.puts(__line + '\\n'); std.out.flush(); }\n"
            "  else if (typeof Deno !== 'undefined' && Deno.stdout) { Deno.stdout.writeSync(new TextEncoder().encode(__line + '\\n')); }\n"
            "  else { require('fs').writeSync(1, __line + '\\n'); }\n"
            "})();\n"
        )
        bundle = "\n".join([_RUNNER_SHIM, bootstrap, plugin_script, invoke_tail])
        eff_cookie_resolver = cookie_resolver or _legacy_cookie_resolver(
            str(context.get("url") or ""),
            cookie_header,
            allow_private=allow_private,
        )

        with tempfile.TemporaryDirectory(prefix="omni_js_plugin_") as tmpdir:
            script_path = Path(tmpdir) / "runner.js"
            script_path.write_text(bundle, encoding="utf-8")
            cmd = self._build_command(engine_kind, engine_path, script_path)

            creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
            proc = subprocess.Popen(
                cmd,
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                errors="replace",
                creationflags=creationflags,
            )

            done_event = threading.Event()
            timed_out = threading.Event()

            # 并发消费并截断 stderr，避免大量日志填满管道缓冲区引发死锁
            stderr_chunks: list[str] = []
            stderr_chars = 0

            def _drain_stderr() -> None:
                nonlocal stderr_chars
                if proc.stderr is None:
                    return
                try:
                    while True:
                        chunk = proc.stderr.read(4096)
                        if not chunk:
                            break
                        if stderr_chars < _MAX_STDERR_CHARS:
                            keep = chunk[: _MAX_STDERR_CHARS - stderr_chars]
                            stderr_chunks.append(keep)
                            stderr_chars += len(keep)
                except Exception:
                    pass

            stderr_thread = threading.Thread(target=_drain_stderr, daemon=True)
            stderr_thread.start()

            def _watchdog() -> None:
                remaining = eff_deadline.remaining_sec()
                if remaining > 0:
                    done_event.wait(remaining)
                if not done_event.is_set() and proc.poll() is None:
                    timed_out.set()
                    _kill_process_tree(proc)

            timer_thread = threading.Thread(target=_watchdog, daemon=True)
            timer_thread.start()

            unregister_cancel = (
                cancel_token.register(lambda: _kill_process_tree(proc))
                if cancel_token is not None
                else (lambda: None)
            )

            result_payload: Optional[dict[str, Any]] = None
            logs: list[str] = []
            rpc_count = 0
            try:
                assert proc.stdout is not None and proc.stdin is not None
                while True:
                    if cancel_token is not None:
                        cancel_token.raise_if_cancelled()
                    try:
                        line = proc.stdout.readline()
                    except OSError:
                        if cancel_token is not None and cancel_token.is_cancelled:
                            break
                        raise
                    if not line:
                        break
                    line = line.rstrip("\r\n")
                    if line.startswith(_RPC_PREFIX):
                        rpc_count += 1
                        if rpc_count > _MAX_RPC_CALLS:
                            reply = {"ok": False, "code": "PLUGIN_ERROR", "error": f"超过单次执行 RPC 上限 ({_MAX_RPC_CALLS})"}
                        else:
                            req = json.loads(line[len(_RPC_PREFIX):])
                            reply = self._handle_rpc(
                                plugin=plugin,
                                op=req.get("op", ""),
                                payload=req.get("payload") or {},
                                platform=str(context.get("platform") or ""),
                                proxy=proxy,
                                cookie_resolver=eff_cookie_resolver,
                                deadline=eff_deadline,
                                cancel_token=cancel_token,
                                allow_private=allow_private,
                                http_handler=http_handler,
                                logs=logs,
                            )
                        if cancel_token is not None and cancel_token.is_cancelled:
                            break
                        try:
                            proc.stdin.write(json.dumps(reply, ensure_ascii=False) + "\n")
                            proc.stdin.flush()
                        except (BrokenPipeError, OSError):
                            break
                    elif line.startswith(_RESULT_PREFIX):
                        result_payload = json.loads(line[len(_RESULT_PREFIX):])
                        break

                wait_sec = max(0.2, min(2.0, eff_deadline.remaining_sec()))
                try:
                    proc.wait(timeout=wait_sec)
                except subprocess.TimeoutExpired:
                    timed_out.set()
                    _kill_process_tree(proc)
                    proc.wait(timeout=1.0)
            finally:
                done_event.set()
                unregister_cancel()
                if proc.poll() is None:
                    _kill_process_tree(proc)
                    try:
                        proc.wait(timeout=1.0)
                    except Exception:
                        pass
                for pipe in (proc.stdin, proc.stdout, proc.stderr):
                    if pipe is not None:
                        try:
                            pipe.close()
                        except Exception:
                            pass
                stderr_thread.join(timeout=1.0)

            if cancel_token is not None and cancel_token.is_cancelled:
                raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}")

            stderr_text = "".join(stderr_chunks).strip()
            if timed_out.is_set() and result_payload is None:
                raise PluginTimeoutError(f"[PLUGIN_ERROR] JS 插件 {plugin.get('id')} 执行超时 ({eff_deadline.total_ms}ms)")

            if proc.returncode not in (0, None) and result_payload is None:
                if eff_deadline.expired():
                    raise PluginTimeoutError(f"[PLUGIN_ERROR] JS 插件 {plugin.get('id')} 执行超时 ({eff_deadline.total_ms}ms)")
                raise RuntimeError(f"[PLUGIN_ERROR] JS 插件执行失败: {sanitize(stderr_text or f'exit {proc.returncode}')}")

            if result_payload is None:
                return None
            if result_payload.get("skipped"):
                return None
            return result_payload.get("result")

    def _handle_rpc(
        self,
        *,
        plugin: dict[str, Any],
        op: str,
        payload: dict[str, Any],
        platform: str,
        proxy: str,
        cookie_resolver: Optional[Callable[[str, str], str]],
        deadline: ExecutionDeadline,
        cancel_token: Optional[CancelToken],
        allow_private: bool,
        http_handler: Optional[Callable[[dict[str, Any]], dict[str, Any]]],
        logs: list[str],
    ) -> dict[str, Any]:
        try:
            deadline.check(cancel_token, label=f"plugin:{plugin.get('id')}")
            if op == "http.request":
                req_url = str(payload.get("url") or "")
                method = str(payload.get("method") or "GET").upper()
                req_headers = payload.get("headers") if isinstance(payload.get("headers"), dict) else {}
                req_body = payload.get("body")

                def _handler_transport(m: str, u: str, h: dict[str, str], b: Any, _rem: float) -> dict[str, Any]:
                    assert http_handler is not None
                    out = http_handler({"url": u, "method": m, "headers": h, "body": b})
                    return {
                        "status": int(out.get("status", 200)),
                        "url": str(out.get("url") or u),
                        "headers": out.get("headers") or {},
                        "body": str(out.get("body") or ""),
                    }

                data = self.http_broker.request(
                    plugin=plugin,
                    url=req_url,
                    method=method,
                    headers=req_headers,
                    body=req_body,
                    platform=platform,
                    proxy=proxy,
                    cookie_resolver=cookie_resolver,
                    deadline=deadline,
                    cancel_token=cancel_token,
                    allow_private=allow_private,
                    transport=_handler_transport if http_handler is not None else None,
                )
                return {"ok": True, "data": data}

            if op == "url.parse":
                parts = urlsplit(str(payload.get("url") or ""))
                return {
                    "ok": True,
                    "data": {
                        "scheme": parts.scheme,
                        "host": parts.hostname or "",
                        "path": parts.path,
                        "query": {k: v[0] if len(v) == 1 else v for k, v in parse_qs(parts.query).items()},
                        "fragment": parts.fragment,
                    },
                }

            if op == "crypto.sha256":
                digest = hashlib.sha256(str(payload.get("text") or "").encode("utf-8")).hexdigest()
                return {"ok": True, "data": digest}

            if op == "crypto.md5":
                digest = hashlib.md5(str(payload.get("text") or "").encode("utf-8")).hexdigest()
                return {"ok": True, "data": digest}

            if op == "log":
                logs.append(sanitize(payload.get("message") or ""))
                return {"ok": True, "data": True}

            return {"ok": False, "code": "INVALID_INPUT", "error": f"未知宿主操作: {op}"}
        except PermissionDeniedError as exc:
            return {"ok": False, "code": "ACCESS_DENIED", "error": sanitize(exc)}
        except PluginCancelledError as exc:
            return {"ok": False, "code": "CANCELLED", "error": sanitize(exc)}
        except PluginTimeoutError as exc:
            return {"ok": False, "code": "PLUGIN_ERROR", "error": sanitize(exc)}
        except Exception as exc:
            err_code = classify_code(exc)
            return {"ok": False, "code": err_code if err_code != "EXTRACTOR_CHANGED" else "PLUGIN_ERROR", "error": sanitize(exc)}
