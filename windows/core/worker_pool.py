"""Windows 按需隔离 Python 插件 Worker 池（基于 Windows Job Object）。

安全边界诚实声明（Section 9.2 & 20.9）：
- 本模块提供**操作系统进程级隔离**（独立子进程、受限环境变量、独立临时工作目录、Windows Job Object
  KILL_ON_JOB_CLOSE 进程树回收与 256MB 进程内存上限、严格超时强杀与崩溃自动恢复）；
- 进程隔离**不等于**完整内核/AppContainer 安全沙盒：未验证 Python 插件仍标注为高权限扩展（highPrivilege），
  导入默认禁用且必须经用户显式授权；Worker 进程无法访问主 FastAPI 进程内存、SessionStore DPAPI 实例或 TaskManager 状态。
"""

from __future__ import annotations

import ctypes
import ctypes.wintypes
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Any, Optional

from omni_shared_core.errors import sanitize
from omni_shared_core.security import (
    CancelToken,
    ExecutionDeadline,
    PluginCancelledError,
    PluginTimeoutError,
    assert_plugin_authorized,
)

_WORKER_RESULT_PREFIX = "__OMNI_PY_WORKER_RES__:"
_MAX_STDERR_CHARS = 65536


# -------------------- Windows Job Object 辅助 --------------------
_JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100
_JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000
_JobObjectExtendedLimitInformation = 9


class _IO_COUNTERS(ctypes.Structure):
    _fields_ = [
        ("ReadOperationCount", ctypes.c_uint64),
        ("WriteOperationCount", ctypes.c_uint64),
        ("OtherOperationCount", ctypes.c_uint64),
        ("ReadTransferCount", ctypes.c_uint64),
        ("WriteTransferCount", ctypes.c_uint64),
        ("OtherTransferCount", ctypes.c_uint64),
    ]


class _JOBOBJECT_BASIC_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("PerProcessUserTimeLimit", ctypes.c_int64),
        ("PerJobUserTimeLimit", ctypes.c_int64),
        ("LimitFlags", ctypes.wintypes.DWORD),
        ("MinimumWorkingSetSize", ctypes.c_size_t),
        ("MaximumWorkingSetSize", ctypes.c_size_t),
        ("ActiveProcessLimit", ctypes.wintypes.DWORD),
        ("Affinity", ctypes.c_size_t),
        ("PriorityClass", ctypes.wintypes.DWORD),
        ("SchedulingClass", ctypes.wintypes.DWORD),
    ]


class _JOBOBJECT_EXTENDED_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("BasicLimitInformation", _JOBOBJECT_BASIC_LIMIT_INFORMATION),
        ("IoInfo", _IO_COUNTERS),
        ("ProcessMemoryLimit", ctypes.c_size_t),
        ("JobMemoryLimit", ctypes.c_size_t),
        ("PeakProcessMemoryUsed", ctypes.c_size_t),
        ("PeakJobMemoryUsed", ctypes.c_size_t),
    ]


def _configure_kernel32_job_api(k32: Any) -> None:
    """在 64 位 Windows 上显式声明 Job Object Win32 API 的 argtypes/restype，防止句柄高位截断。"""
    k32.CreateJobObjectW.argtypes = [ctypes.c_void_p, ctypes.wintypes.LPCWSTR]
    k32.CreateJobObjectW.restype = ctypes.wintypes.HANDLE
    k32.SetInformationJobObject.argtypes = [
        ctypes.wintypes.HANDLE,
        ctypes.c_int,
        ctypes.c_void_p,
        ctypes.wintypes.DWORD,
    ]
    k32.SetInformationJobObject.restype = ctypes.wintypes.BOOL
    k32.AssignProcessToJobObject.argtypes = [ctypes.wintypes.HANDLE, ctypes.wintypes.HANDLE]
    k32.AssignProcessToJobObject.restype = ctypes.wintypes.BOOL
    k32.TerminateJobObject.argtypes = [ctypes.wintypes.HANDLE, ctypes.wintypes.UINT]
    k32.TerminateJobObject.restype = ctypes.wintypes.BOOL
    k32.CloseHandle.argtypes = [ctypes.wintypes.HANDLE]
    k32.CloseHandle.restype = ctypes.wintypes.BOOL


_MAX_STDOUT_CHARS = 8 * 1024 * 1024


class _WindowsJobGuard:
    """绑定独立 Windows Job Object，保证父进程退出或超时销毁时彻底回收整个子进程树。"""

    def __init__(self, *, memory_limit_mb: int = 256):
        self.handle = None
        if os.name != "nt":
            return
        try:
            k32 = ctypes.windll.kernel32
            _configure_kernel32_job_api(k32)
            h = k32.CreateJobObjectW(None, None)
            if not h:
                return
            info = _JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
            flags = _JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if memory_limit_mb > 0:
                flags |= _JOB_OBJECT_LIMIT_PROCESS_MEMORY
                info.ProcessMemoryLimit = int(memory_limit_mb) * 1024 * 1024
            info.BasicLimitInformation.LimitFlags = flags
            ok = k32.SetInformationJobObject(
                h,
                _JobObjectExtendedLimitInformation,
                ctypes.byref(info),
                ctypes.sizeof(info),
            )
            if not ok:
                k32.CloseHandle(h)
                return
            self.handle = h
        except Exception:
            self.handle = None

    def assign(self, proc: subprocess.Popen[str]) -> bool:
        if os.name != "nt" or not self.handle:
            return False
        try:
            k32 = ctypes.windll.kernel32
            _configure_kernel32_job_api(k32)
            proc_handle = getattr(proc, "_handle", None)
            if not proc_handle:
                return False
            return bool(k32.AssignProcessToJobObject(self.handle, ctypes.wintypes.HANDLE(int(proc_handle))))
        except Exception:
            return False

    def terminate_and_close(self) -> None:
        if os.name != "nt" or not self.handle:
            return
        try:
            k32 = ctypes.windll.kernel32
            _configure_kernel32_job_api(k32)
            k32.TerminateJobObject(self.handle, 1)
            k32.CloseHandle(self.handle)
        except Exception:
            pass
        finally:
            self.handle = None


# -------------------- Worker 子进程入口函数 --------------------
def run_plugin_worker_stdio() -> int:
    """在独立 Worker 进程中运行单个 Python 插件钩子（通过 UTF-8 stdin/stdout 传输 JSON，规避 -I 忽略 PYTHONIOENCODING 导致的 GBK 乱码）。"""
    import importlib.util

    try:
        if hasattr(sys.stdin, "reconfigure"):
            sys.stdin.reconfigure(encoding="utf-8", errors="replace")
        if hasattr(sys.stdout, "reconfigure"):
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    raw = sys.stdin.read()
    if not raw.strip():
        return 0
    try:
        req = json.loads(raw)
        plugin_id = str(req.get("pluginId") or "unknown")
        hook = str(req.get("hook") or "")
        script = str(req.get("script") or "")
        context = req.get("context") or {}
        if not script.strip():
            payload: dict[str, Any] = {"ok": True, "result": None}
        else:
            mod_name = "omni_worker_" + "".join(ch if ch.isalnum() else "_" for ch in plugin_id)
            work_file = Path(os.getcwd()) / f"{mod_name}.py"
            try:
                work_file.write_text(script, encoding="utf-8")
                spec = importlib.util.spec_from_file_location(mod_name, str(work_file))
                if spec is None or spec.loader is None:
                    raise RuntimeError(f"[PLUGIN_ERROR] 无法在 Worker 中加载插件 {plugin_id}")
                module = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(module)
                snake_hook = "".join(("_" + c.lower() if c.isupper() else c) for c in hook).lstrip("_")
                fn = getattr(module, snake_hook, None) or getattr(module, hook, None)
                if not callable(fn):
                    payload = {"ok": True, "result": None}
                else:
                    res = fn(context)
                    payload = {"ok": True, "result": res}
            finally:
                try:
                    work_file.unlink(missing_ok=True)
                except OSError:
                    pass
    except BaseException as exc:
        payload = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}

    sys.stdout.write(_WORKER_RESULT_PREFIX + json.dumps(payload, ensure_ascii=False, default=str) + "\n")
    sys.stdout.flush()
    return 0


def _build_sanitized_worker_env(work_dir: Path) -> dict[str, str]:
    """仅保留子进程运行所需的最小系统环境变量，剥离应用会话/凭据/自定义密钥变量。"""
    keep_keys = ("SYSTEMROOT", "WINDIR", "COMSPEC", "PATH", "PATHEXT", "OS", "NUMBER_OF_PROCESSORS")
    env: dict[str, str] = {}
    for k in keep_keys:
        val = os.environ.get(k)
        if val is not None:
            env[k] = val
    env["TEMP"] = str(work_dir)
    env["TMP"] = str(work_dir)
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    env["OMNI_PLUGIN_WORKER"] = "1"
    return env


def _kill_proc(proc: subprocess.Popen[str], job: _WindowsJobGuard) -> None:
    job.terminate_and_close()
    if proc.poll() is None:
        try:
            proc.kill()
        except OSError:
            pass


class IsolatedPythonWorkerPool:
    """按需拉起、有界并发、带 Job Object 进程树回收与崩溃恢复的 Python 插件隔离执行池。

    默认空闲时常驻 Worker 数为 0（绝不预先拉起无任务常驻子进程）。
    """

    def __init__(self, *, max_workers: int = 2, memory_limit_mb: int = 256):
        self.max_workers = max(1, int(max_workers))
        self.memory_limit_mb = max(64, int(memory_limit_mb))
        self._sem = threading.Semaphore(self.max_workers)
        self._lock = threading.RLock()
        self._active_procs: dict[int, tuple[subprocess.Popen[str], _WindowsJobGuard]] = {}
        self._total_executed = 0
        self._total_crashes = 0
        self._total_timeouts = 0
        self._closed = False

    def _worker_command(self) -> list[str]:
        if getattr(sys, "frozen", False):
            return [sys.executable, "--plugin-worker"]
        # 源码模式下以 -I 隔离模式启动，并显式将 windows/ 与 shared/omni_core/python 注入子进程 sys.path
        win_dir = str(Path(__file__).resolve().parents[1])
        shared_py = str(Path(__file__).resolve().parents[2] / "shared" / "omni_core" / "python")
        boot = (
            "import sys; "
            f"sys.path.insert(0, {win_dir!r}); "
            f"sys.path.insert(0, {shared_py!r}); "
            "from core.worker_pool import run_plugin_worker_stdio; "
            "raise SystemExit(run_plugin_worker_stdio())"
        )
        return [sys.executable, "-I", "-c", boot]

    def execute_python_hook(
        self,
        plugin: dict[str, Any],
        *,
        hook: str,
        context: dict[str, Any],
        deadline: Optional[ExecutionDeadline] = None,
        cancel_token: Optional[CancelToken] = None,
        timeout_ms: int = 15000,
    ) -> Optional[Any]:
        assert_plugin_authorized(plugin)
        if self._closed:
            raise RuntimeError("[ENGINE_UNAVAILABLE] 插件隔离 Worker 池已关闭")
        script = str(plugin.get("script") or "")
        if not script.strip():
            return None

        eff_deadline = deadline or ExecutionDeadline(timeout_ms)
        eff_deadline.check(cancel_token, label=f"worker:{plugin.get('id')}")

        acquired = False
        while True:
            eff_deadline.check(cancel_token, label=f"worker:{plugin.get('id')}")
            rem = eff_deadline.remaining_sec()
            if rem <= 0:
                break
            if self._sem.acquire(timeout=min(0.1, rem)):
                acquired = True
                break
        if not acquired:
            raise PluginTimeoutError(f"[PLUGIN_ERROR] Python Worker 并发池繁忙 ({plugin.get('id')})")

        work_dir = Path(tempfile.mkdtemp(prefix="omni_py_worker_"))
        job = _WindowsJobGuard(memory_limit_mb=self.memory_limit_mb)
        proc: Optional[subprocess.Popen[str]] = None
        unregister_cancel = lambda: None
        done_ev = threading.Event()
        timed_out = threading.Event()
        stderr_chunks: list[str] = []
        stderr_chars = 0

        try:
            eff_deadline.check(cancel_token, label=f"worker:{plugin.get('id')}")
            cmd = self._worker_command()
            creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
            proc = subprocess.Popen(
                cmd,
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                cwd=str(work_dir),
                env=_build_sanitized_worker_env(work_dir),
                text=True,
                encoding="utf-8",
                errors="replace",
                creationflags=creationflags,
            )
            job.assign(proc)
            with self._lock:
                self._active_procs[proc.pid] = (proc, job)
                self._total_executed += 1

            active_proc = proc

            def _drain_stderr() -> None:
                nonlocal stderr_chars
                if active_proc.stderr is None:
                    return
                try:
                    while True:
                        chunk = active_proc.stderr.read(4096)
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
                rem = eff_deadline.remaining_sec()
                if rem > 0:
                    done_ev.wait(rem)
                if not done_ev.is_set() and active_proc.poll() is None:
                    timed_out.set()
                    _kill_proc(active_proc, job)

            watchdog_thread = threading.Thread(target=_watchdog, daemon=True)
            watchdog_thread.start()

            if cancel_token is not None:
                unregister_cancel = cancel_token.register(lambda: _kill_proc(active_proc, job))

            request_payload = {
                "pluginId": str(plugin.get("id") or "unknown"),
                "hook": hook,
                "script": script,
                "context": context,
            }
            assert proc.stdin is not None and proc.stdout is not None
            try:
                proc.stdin.write(json.dumps(request_payload, ensure_ascii=False))
                proc.stdin.close()
            except OSError:
                if cancel_token is not None and cancel_token.is_cancelled:
                    raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}")

            parsed_reply: Optional[dict[str, Any]] = None
            stdout_total = 0
            stdout_overflow = False
            try:
                while True:
                    remaining_budget = _MAX_STDOUT_CHARS - stdout_total
                    if remaining_budget <= 0:
                        stdout_overflow = True
                        _kill_proc(proc, job)
                        break
                    raw_line = proc.stdout.readline(remaining_budget + 1)
                    if not raw_line:
                        break
                    stdout_total += len(raw_line)
                    if stdout_total > _MAX_STDOUT_CHARS:
                        stdout_overflow = True
                        _kill_proc(proc, job)
                        break
                    line = raw_line.rstrip("\r\n")
                    if line.startswith(_WORKER_RESULT_PREFIX):
                        parsed_reply = json.loads(line[len(_WORKER_RESULT_PREFIX):])
                        break
            except OSError:
                if cancel_token is not None and cancel_token.is_cancelled:
                    raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}")

            wait_sec = max(0.2, min(2.0, eff_deadline.remaining_sec()))
            try:
                proc.wait(timeout=wait_sec)
            except subprocess.TimeoutExpired:
                timed_out.set()
                _kill_proc(proc, job)
                proc.wait(timeout=1.0)
            finally:
                done_ev.set()
                stderr_thread.join(timeout=1.0)

            if cancel_token is not None and cancel_token.is_cancelled:
                raise PluginCancelledError(f"[CANCELLED] {cancel_token.reason}")

            if stdout_overflow:
                with self._lock:
                    self._total_crashes += 1
                raise RuntimeError("[PLUGIN_ERROR] Python 插件隔离 Worker 输出超过 8MB 上限，已强制终止")

            if timed_out.is_set() and parsed_reply is None:
                with self._lock:
                    self._total_timeouts += 1
                raise PluginTimeoutError(f"[PLUGIN_ERROR] Python 插件隔离 Worker 执行超时 ({eff_deadline.total_ms}ms)")

            if parsed_reply is None:
                with self._lock:
                    self._total_crashes += 1
                err_txt = "".join(stderr_chunks).strip() or f"exit {proc.returncode}"
                raise RuntimeError(f"[PLUGIN_ERROR] Python 插件隔离 Worker 异常退出: {sanitize(err_txt[:400])}")

            if not parsed_reply.get("ok"):
                raise RuntimeError(
                    f"[PLUGIN_ERROR] Python 插件 {plugin.get('id')} 执行失败: {sanitize(parsed_reply.get('error') or 'unknown')}"
                )
            return parsed_reply.get("result")
        finally:
            done_ev.set()
            unregister_cancel()
            if proc is not None:
                with self._lock:
                    self._active_procs.pop(proc.pid, None)
                _kill_proc(proc, job)
                for pipe in (proc.stdin, proc.stdout, proc.stderr):
                    if pipe is not None:
                        try:
                            pipe.close()
                        except Exception:
                            pass
            else:
                job.terminate_and_close()
            shutil.rmtree(work_dir, ignore_errors=True)
            self._sem.release()

    def shutdown(self) -> None:
        self._closed = True
        with self._lock:
            items = list(self._active_procs.values())
            self._active_procs.clear()
        for proc, job in items:
            _kill_proc(proc, job)

    def status(self) -> dict[str, Any]:
        with self._lock:
            return {
                "isolationModel": "windows_job_object_process" if os.name == "nt" else "subprocess",
                "isKernelSandbox": False,
                "maxWorkers": self.max_workers,
                "activeWorkers": len(self._active_procs),
                "memoryLimitMb": self.memory_limit_mb,
                "startOnDemand": True,
                "totalExecuted": self._total_executed,
                "totalCrashes": self._total_crashes,
                "totalTimeouts": self._total_timeouts,
            }
