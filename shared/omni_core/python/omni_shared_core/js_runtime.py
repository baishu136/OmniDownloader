"""跨端 JS 插件沙盒运行时（兼容 Node.js / Deno / QuickJS，stdio JSON-RPC 同步桥接）。"""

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

import requests

from . import find_omni_core_root
from .declarative_runner import DEFAULT_UA, MAX_RESPONSE_BYTES, assert_public_http_url
from .errors import sanitize
from .host_bridge import BinaryResolver

_RPC_PREFIX = "__OMNI_RPC__:"
_RESULT_PREFIX = "__OMNI_RESULT__:"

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


class JsPluginRuntime:
    """在独立子进程中执行 OmniPlugin v1 JS 插件，并向插件暴露安全可控的 Host Bridge。"""

    def __init__(self, *, core_root: Optional[Path] = None, binary_resolver: Optional[BinaryResolver] = None):
        self.core_root = Path(core_root) if core_root else find_omni_core_root()
        self.binary_resolver = binary_resolver or BinaryResolver()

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
        if path.is_file():
            return path.read_text("utf-8")
        raise RuntimeError("[DEPENDENCY_MISSING] 缺少 omni_bridge_bootstrap.js")

    def execute_hook(
        self,
        plugin: dict[str, Any],
        *,
        hook: str,
        context: dict[str, Any],
        proxy: str = "",
        cookie_header: str = "",
        timeout_ms: int = 15000,
        allow_private: bool = False,
        http_handler: Optional[Callable[[dict[str, Any]], dict[str, Any]]] = None,
    ) -> Optional[Any]:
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

            deadline = time.monotonic() + max(0.5, timeout_ms / 1000.0)
            timed_out = threading.Event()

            def _watchdog() -> None:
                remaining = deadline - time.monotonic()
                if remaining > 0:
                    timed_out.wait(remaining)
                if proc.poll() is None:
                    timed_out.set()
                    try:
                        proc.kill()
                    except OSError:
                        pass

            timer_thread = threading.Thread(target=_watchdog, daemon=True)
            timer_thread.start()

            result_payload: Optional[dict[str, Any]] = None
            logs: list[str] = []
            try:
                assert proc.stdout is not None and proc.stdin is not None
                while True:
                    line = proc.stdout.readline()
                    if not line:
                        break
                    line = line.rstrip("\r\n")
                    if line.startswith(_RPC_PREFIX):
                        req = json.loads(line[len(_RPC_PREFIX):])
                        reply = self._handle_rpc(
                            req.get("op", ""),
                            req.get("payload") or {},
                            proxy=proxy,
                            cookie_header=cookie_header,
                            allow_private=allow_private,
                            http_handler=http_handler,
                            logs=logs,
                        )
                        proc.stdin.write(json.dumps(reply, ensure_ascii=False) + "\n")
                        proc.stdin.flush()
                    elif line.startswith(_RESULT_PREFIX):
                        result_payload = json.loads(line[len(_RESULT_PREFIX):])
                        break

                proc.wait(timeout=max(0.2, deadline - time.monotonic()))
            finally:
                timed_out.set()
                if proc.poll() is None:
                    try:
                        proc.kill()
                    except OSError:
                        pass

            stderr_text = ""
            try:
                stderr_text = proc.stderr.read() if proc.stderr else ""
            except Exception:
                pass

            if proc.returncode not in (0, None) and result_payload is None:
                if time.monotonic() >= deadline:
                    raise RuntimeError(f"[PLUGIN_ERROR] JS 插件 {plugin.get('id')} 执行超时 ({timeout_ms}ms)")
                raise RuntimeError(f"[PLUGIN_ERROR] JS 插件执行失败: {sanitize(stderr_text.strip() or f'exit {proc.returncode}')}")

            if result_payload is None:
                return None
            if result_payload.get("skipped"):
                return None
            return result_payload.get("result")

    def _handle_rpc(
        self,
        op: str,
        payload: dict[str, Any],
        *,
        proxy: str,
        cookie_header: str,
        allow_private: bool,
        http_handler: Optional[Callable[[dict[str, Any]], dict[str, Any]]],
        logs: list[str],
    ) -> dict[str, Any]:
        try:
            if op == "http.request":
                req_url = assert_public_http_url(str(payload.get("url") or ""), allow_private=allow_private)
                if http_handler is not None:
                    return {"ok": True, "data": http_handler({**payload, "url": req_url})}
                method = str(payload.get("method") or "GET").upper()
                if method not in ("GET", "POST", "HEAD"):
                    return {"ok": False, "code": "INVALID_INPUT", "error": f"不支持的 HTTP 方法: {method}"}
                headers = {"User-Agent": DEFAULT_UA}
                for k, v in (payload.get("headers") or {}).items():
                    headers[str(k)] = str(v)
                if cookie_header and "cookie" not in {k.lower() for k in headers}:
                    headers["Cookie"] = cookie_header
                sess = requests.Session()
                sess.trust_env = False
                if proxy:
                    sess.proxies = {"http": proxy, "https": proxy}
                try:
                    res = sess.request(
                        method,
                        req_url,
                        headers=headers,
                        data=payload.get("body"),
                        timeout=(10, 15),
                        stream=True,
                    )
                    chunks = bytearray()
                    for chunk in res.iter_content(65536):
                        chunks.extend(chunk)
                        if len(chunks) > MAX_RESPONSE_BYTES:
                            return {"ok": False, "code": "PLUGIN_ERROR", "error": "响应体超过 4MB 限制"}
                    return {
                        "ok": True,
                        "data": {
                            "status": res.status_code,
                            "url": res.url,
                            "headers": {k.lower(): v for k, v in res.headers.items()},
                            "body": chunks.decode(res.encoding or "utf-8", errors="replace"),
                        },
                    }
                finally:
                    sess.close()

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
        except Exception as exc:
            return {"ok": False, "code": "PLUGIN_ERROR", "error": sanitize(exc)}
