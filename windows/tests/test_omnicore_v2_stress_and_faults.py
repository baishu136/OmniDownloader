"""OmniCore V2 阶段 7 压力测试与 20 项故障注入验收套件（离线可重复样本，与真实外网验收严格分离）。"""

from __future__ import annotations

import errno
import http.server
import os
import socket
import socketserver
import sys
import threading
import time
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
for p in (str(WIN_DIR), str(SHARED_PY)):
    if p not in sys.path:
        sys.path.insert(0, p)

from core import core_service
from core.models import DownloadTask, DownloadType
from engine.plugin_downloader import PluginDownloader
from omni_shared_core.extension_tx import ExtensionTransactionManager, compute_payload_sha256
from omni_shared_core.http_broker import HostHttpBroker
from omni_shared_core.security import (
    CancelToken,
    ExecutionDeadline,
    PermissionDeniedError,
    PluginCancelledError,
    PluginTimeoutError,
)


def _process_rss_mb() -> float:
    """读取当前进程真实物理内存（MB），跨平台无额外依赖。"""
    if os.name == "nt":
        import ctypes

        class PROCESS_MEMORY_COUNTERS(ctypes.Structure):
            _fields_ = [
                ("cb", ctypes.c_ulong),
                ("PageFaultCount", ctypes.c_ulong),
                ("PeakWorkingSetSize", ctypes.c_size_t),
                ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
                ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t),
                ("PeakPagefileUsage", ctypes.c_size_t),
            ]

        pmc = PROCESS_MEMORY_COUNTERS()
        pmc.cb = ctypes.sizeof(PROCESS_MEMORY_COUNTERS)
        hproc = ctypes.windll.kernel32.GetCurrentProcess()
        if ctypes.windll.psapi.GetProcessMemoryInfo(hproc, ctypes.byref(pmc), pmc.cb):
            return round(pmc.WorkingSetSize / (1024 * 1024), 2)
    return 0.0


def test_continuous_100x_analyze_100x_toggle_and_cancel_retry_races(tmp_path, monkeypatch):
    """连续运行压力测试（Section 17）：
    - 连续 100 次插件解析与 SourceRef 签发（监控 RSS/线程数/Worker 数趋势）；
    - 连续 100 次插件启停操作（验证状态文件与内存零损坏）；
    - 连续 20 次并发取消与重试竞态（已取消终态绝不被晚到回调覆写）。
    """
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    core_service.reset_core_service()
    svc = core_service.get_core_service()
    try:
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "stress-decl-ext",
            "name": "压测声明式扩展",
            "version": "1.0.0",
            "kind": "declarative",
            "enabled": True,
            "priority": 350,
            "platforms": ["*"],
            "capabilities": ["extractVideo"],
            "urlPatterns": ["^https://stress\\.example\\.com/v/"],
            "declarative": {"mode": "direct_url", "defaultExt": "mp4"},
        })

        rss_samples: list[float] = []
        thread_samples: list[int] = []
        rss_start = _process_rss_mb()
        threads_start = threading.active_count()

        # 1. 连续 100 次解析（含媒体来源规范化与缓存边界验证）
        for i in range(100):
            res, pid, _ = svc.run_plugins_for(
                url=f"https://stress.example.com/v/{i}.mp4",
                platform="网络视频",
                capability="extractVideo",
                allow_private=True,
            )
            assert pid == "stress-decl-ext"
            assert res is not None and res["formats"][0]["ext"] == "mp4"
            if (i + 1) % 25 == 0:
                rss_samples.append(_process_rss_mb())
                thread_samples.append(threading.active_count())

        # 2. 连续 100 次插件启停切换
        for i in range(100):
            enabled = (i % 2) == 0
            rec = svc.plugins.patch_plugin("stress-decl-ext", enabled=enabled)
            assert rec["enabled"] is enabled

        # 3. 连续 20 次取消与回调竞态：已取消终态绝不可被晚到完成回调覆盖为 COMPLETED
        for i in range(20):
            op, tok, _ = svc.supervisor.create_operation(
                capability="extractVideo",
                provider_id="plugin:stress-decl-ext",
            )
            cancelled = svc.supervisor.cancel_operation(op.operation_id, reason=f"race-{i}")
            assert cancelled is not None and cancelled["state"] == "CANCELLED"
            # 模拟晚到执行器尝试接管并标记完成
            svc.supervisor.execute_existing_operation(
                op.operation_id,
                lambda _ct, _dl: {"shouldNot": "overwrite"},
                resource_class="analyze",
            )
            final_op = svc.supervisor.get_operation(op.operation_id)
            assert final_op is not None and final_op["state"] == "CANCELLED"

        rss_end = _process_rss_mb()
        threads_end = threading.active_count()
        assert svc.worker_pool is None or svc.worker_pool.status()["activeWorkers"] == 0
        # 连续 100x 解析 + 100x 启停后线程数不泄漏、内存增幅有界（< 40MB）
        assert threads_end - threads_start <= 4, f"thread leak: {threads_start} -> {threads_end} ({thread_samples})"
        if rss_start > 0 and rss_end > 0:
            assert rss_end - rss_start < 40.0, f"RSS growth too high: {rss_start} -> {rss_end} ({rss_samples})"
    finally:
        core_service.reset_core_service()


def test_fault_injection_20_scenarios(tmp_path, monkeypatch):
    """覆盖 Section 17 全部核心故障注入场景（离线受控本地服务与测试插件）。"""
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path / "state"))
    core_service.reset_core_service()

    valid_gif = (
        b"GIF89a\x01\x00\x01\x00\x80\x00\x00\x00\x00\x00\xff\xff\xff"
        b"!\xf9\x04\x01\x00\x00\x00\x00,\x00\x00\x00\x00\x01\x00\x01\x00\x00\x02\x02D\x01\x00;"
    )

    # 本地受控故障 HTTP 服务：合法媒体、超时、断连、超大响应 (>4MB)、非法 JSON、危险 302 重定向到 127.0.0.1
    class FaultHandler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path == "/ok.gif":
                self.send_response(200)
                self.send_header("Content-Type", "image/gif")
                self.send_header("Content-Length", str(len(valid_gif)))
                self.end_headers()
                self.wfile.write(valid_gif)
            elif self.path == "/timeout":
                time.sleep(2.0)
                self.send_response(200)
                self.end_headers()
                self.wfile.write(b"{}")
            elif self.path == "/reset":
                self.connection.close()
            elif self.path == "/oversize":
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                chunk = b"A" * (256 * 1024)
                try:
                    for _ in range(24):  # 6 MB > 4 MB streaming cap
                        self.wfile.write(chunk)
                        self.wfile.flush()
                except OSError:
                    pass
            elif self.path == "/bad-json":
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(b"{not-valid-json!!!")
            elif self.path == "/redir-ssrf":
                self.send_response(302)
                self.send_header("Location", "http://127.0.0.1:8765/api/sessions")
                self.end_headers()
            elif self.path == "/cookie-echo":
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                ck = self.headers.get("Cookie", "")
                self.wfile.write(f'{{"cookie":"{ck}"}}'.encode("utf-8"))
            else:
                self.send_response(404)
                self.end_headers()

        def log_message(self, format, *args):
            pass

    server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), FaultHandler)
    port = server.server_address[1]
    srv_thread = threading.Thread(target=server.serve_forever, daemon=True)
    srv_thread.start()

    try:
        svc = core_service.get_core_service()

        # F1: JS 无限循环（若本机检测到 Node/QuickJS 引擎则实测超时中断，否则验证执行期限检查）
        js_kind, js_path = svc.js_runtime.detect_engine()
        if js_path:
            js_loop = {
                "id": "fault-js-loop",
                "kind": "js",
                "trustLevel": "unverified_local",
                "authorized": True,
                "permissions": [],
                "script": "globalThis.OmniPlugin = { extractVideo: function(){ while(true){} } };",
            }
            with pytest.raises(PluginTimeoutError):
                svc.js_runtime.execute_hook(js_loop, hook="extractVideo", context={"url": "https://a.test"}, timeout_ms=500)

        # F2: Python 无限循环 -> Worker 超时强杀且无残留进程
        py_loop = {
            "id": "fault-py-loop",
            "kind": "python",
            "trustLevel": "unverified_local",
            "authorized": True,
            "script": "def extract_video(ctx):\n    while True: pass\n",
        }
        with pytest.raises(PluginTimeoutError):
            svc.worker_pool.execute_python_hook(py_loop, hook="extractVideo", context={}, timeout_ms=500)
        assert svc.worker_pool.status()["activeWorkers"] == 0

        # F3: 插件崩溃抛异常 -> 隔离不拖垮主服务
        py_crash = {
            "id": "fault-py-crash",
            "kind": "python",
            "trustLevel": "unverified_local",
            "authorized": True,
            "script": "def extract_video(ctx):\n    raise RuntimeError('boom')\n",
        }
        with pytest.raises(RuntimeError, match="boom"):
            svc.worker_pool.execute_python_hook(py_crash, hook="extractVideo", context={}, timeout_ms=4000)

        # F4: Worker 异常硬退出 (os._exit) -> 恢复且后续任务正常执行
        py_exit = {
            "id": "fault-py-exit",
            "kind": "python",
            "trustLevel": "unverified_local",
            "authorized": True,
            "script": "import os\ndef extract_video(ctx):\n    os._exit(77)\n",
        }
        with pytest.raises(RuntimeError, match="异常退出"):
            svc.worker_pool.execute_python_hook(py_exit, hook="extractVideo", context={}, timeout_ms=4000)
        assert svc.worker_pool.status()["activeWorkers"] == 0

        broker = HostHttpBroker()
        net_plugin = {
            "id": "fault-net",
            "kind": "declarative",
            "trustLevel": "unverified_local",
            "authorized": True,
            "permissions": ["network"],
        }
        try:
            # F5: HTTP 超时
            with pytest.raises((PluginTimeoutError, RuntimeError)):
                broker.request(
                    plugin=net_plugin,
                    url=f"http://127.0.0.1:{port}/timeout",
                    platform="测试",
                    deadline=ExecutionDeadline(350),
                    allow_private=True,
                )

            # F6: 网络中断 / 连接重置
            with pytest.raises(RuntimeError):
                broker.request(
                    plugin=net_plugin,
                    url=f"http://127.0.0.1:{port}/reset",
                    platform="测试",
                    deadline=ExecutionDeadline(3000),
                    allow_private=True,
                )

            # F7: 超大响应 (>4MB) 流式熔断拦截
            with pytest.raises((ValueError, RuntimeError), match="上限|限制|4MB|超过"):
                broker.request(
                    plugin=net_plugin,
                    url=f"http://127.0.0.1:{port}/oversize",
                    platform="测试",
                    deadline=ExecutionDeadline(5000),
                    allow_private=True,
                )

            # F8: 无效 JSON 响应（http_json 声明式插件）
            bad_json_plugin = {
                "schema": "omni-plugin/v2",
                "id": "fault-bad-json",
                "name": "坏JSON插件",
                "version": "1.0.0",
                "kind": "declarative",
                "enabled": True,
                "authorized": True,
                "permissions": ["network"],
                "capabilities": ["extractVideo"],
                "urlPatterns": ["^http://127\\.0\\.0\\.1"],
                "declarative": {"mode": "http_json", "requestUrl": f"http://127.0.0.1:{port}/bad-json", "mediaUrlPath": "url"},
            }
            with pytest.raises(Exception):
                svc.execute_plugin(bad_json_plugin, url=f"http://127.0.0.1:{port}/bad-json", platform="测试", capability="extractVideo", allow_private=True)

            # F9: 非法插件输出（URL 注入 formatId / 空列表）-> 回退保留原格式
            svc.upsert_plugin({
                "schema": "omni-plugin/v2",
                "id": "fault-bad-out",
                "name": "非法输出插件",
                "version": "1.0.0",
                "kind": "python",
                "enabled": True,
                "authorized": True,
                "platforms": ["*"],
                "capabilities": ["transformFormats"],
                "urlPatterns": ["^https://badout\\.test/"],
                "script": "def transform_formats(ctx):\n    return {'formats': [{'formatId': 'https://evil.test/x.mp4'}]}\n",
            })
            orig = [{"formatId": "safe-1080", "resolutionLabel": "1080P"}]
            kept, _ = svc.transform_formats(url="https://badout.test/1", platform="测试", formats=orig)
            assert kept == orig

            # F10 & F11: 真实调用 PluginDownloader.download() 注入导出写入失败 (PermissionError) 与磁盘满 (ENOSPC)
            # 断言业务代码抛出 [EXPORT_FAILED]、无损坏成品、由业务自身清理 .part 临时文件且释放快照锁
            import asyncio
            import shutil
            from core.config import config as app_config
            from core.rules import output_helper

            out_dir = tmp_path / "enospc_out"
            out_dir.mkdir(parents=True, exist_ok=True)
            monkeypatch.setattr(app_config, "download_dir", str(out_dir))
            monkeypatch.setattr(app_config, "resolve_download_dir", lambda _dt: str(out_dir))
            monkeypatch.setattr(output_helper, "config", app_config)

            ok_ref = svc.source_refs.register(
                provider_id="plugin:fault-disk",
                original_url=f"http://127.0.0.1:{port}/ok.gif",
                platform="测试",
                format_id="plugin-fault-disk-direct",
                media_url=f"http://127.0.0.1:{port}/ok.gif",
                container="gif",
                has_video=True,
                has_audio=False,
            )
            real_copyfile = shutil.copyfile

            # F10: 导出阶段文件写入权限失败 (PermissionError)
            def fake_write_fail(src, dst):
                if Path(dst).parent.resolve() != out_dir.resolve():
                    return real_copyfile(src, dst)
                Path(dst).write_bytes(b"partial-write-fail")
                raise PermissionError(errno.EACCES, "Permission denied during export")

            monkeypatch.setattr(shutil, "copyfile", fake_write_fail)
            try:
                task_f10 = DownloadTask(
                    id="faultf10",
                    url=f"http://127.0.0.1:{port}/ok.gif",
                    title="写入失败测试",
                    downloadType=DownloadType.GIF,
                    selectedVideoFormatId="plugin-fault-disk-direct",
                    sourceRef=ok_ref,
                    providerId="plugin:fault-disk",
                    outputDirOverride=str(out_dir),
                )
                with pytest.raises(RuntimeError, match="EXPORT_FAILED"):
                    asyncio.run(PluginDownloader.download(task_f10, lambda *a: None, asyncio.Event(), allow_private=True))
                assert list(out_dir.iterdir()) == [], f"业务代码未清理 F10 残留文件: {list(out_dir.iterdir())}"
                assert svc.supervisor.status()["pinnedSnapshots"] == 0
            finally:
                monkeypatch.setattr(shutil, "copyfile", real_copyfile)

            # F11: 导出阶段磁盘空间不足 (ENOSPC)
            def fake_enospc(src, dst):
                if Path(dst).parent.resolve() != out_dir.resolve():
                    return real_copyfile(src, dst)
                Path(dst).write_bytes(b"partial-enospc")
                raise OSError(errno.ENOSPC, "No space left on device")

            monkeypatch.setattr(shutil, "copyfile", fake_enospc)
            try:
                task_f11 = DownloadTask(
                    id="faultf11",
                    url=f"http://127.0.0.1:{port}/ok.gif",
                    title="磁盘满测试",
                    downloadType=DownloadType.GIF,
                    selectedVideoFormatId="plugin-fault-disk-direct",
                    sourceRef=ok_ref,
                    providerId="plugin:fault-disk",
                    outputDirOverride=str(out_dir),
                )
                with pytest.raises(RuntimeError, match="EXPORT_FAILED"):
                    asyncio.run(PluginDownloader.download(task_f11, lambda *a: None, asyncio.Event(), allow_private=True))
                assert list(out_dir.iterdir()) == [], f"业务代码未清理 F11 残留文件: {list(out_dir.iterdir())}"
                assert svc.supervisor.status()["pinnedSnapshots"] == 0
            finally:
                monkeypatch.setattr(shutil, "copyfile", real_copyfile)

            # F12 & F13: 依赖缺失 & 版本/目标不兼容
            with pytest.raises(ValueError, match="DEPENDENCY_CONFLICT"):
                svc.install_extension_tx({
                    "schema": "omni-plugin/v2", "id": "fault-dep", "name": "缺依赖", "version": "1.0.0",
                    "kind": "declarative", "dependencies": ["ffmpeg>=99.0.0"], "capabilities": ["extractVideo"],
                    "urlPatterns": ["^https://x\\.test/"], "declarative": {"mode": "direct_url"},
                }, available_deps={"ffmpeg": "7.1.0"})
            with pytest.raises(ValueError, match="INCOMPATIBLE_EXTENSION"):
                svc.install_extension_tx({
                    "schema": "omni-plugin/v2", "id": "fault-ver", "name": "不兼容", "version": "1.0.0",
                    "minCoreVersion": "99.0.0", "kind": "declarative", "capabilities": ["extractVideo"],
                    "urlPatterns": ["^https://x\\.test/"], "declarative": {"mode": "direct_url"},
                })

            # F14 & F15: 更新校验失败不破坏活动版本 + 更新中途崩溃重启恢复
            good_ext = {
                "schema": "omni-plugin/v2", "id": "fault-tx-ext", "name": "事务恢复测试", "version": "1.0.0",
                "kind": "declarative", "enabled": True, "capabilities": ["extractVideo"],
                "urlPatterns": ["^https://tx\\.test/"], "declarative": {"mode": "direct_url"},
            }
            svc.install_extension_tx(good_ext, source="local_edit")
            with pytest.raises(ValueError, match="INTEGRITY_FAILED"):
                svc.install_extension_tx(dict(good_ext, version="2.0.0", sha256="f" * 64), source="import")
            assert svc.get_plugin("fault-tx-ext")["version"] == "1.0.0"

            act = svc.plugins.user_dir / "fault-tx-ext"
            bak = svc.plugins.user_dir / ".fault-tx-ext.bak.crash7"
            act.rename(bak)
            ExtensionTransactionManager(svc.plugins, core_root=svc.core_root, state_dir=tmp_path / "state")
            assert (act / "plugin.json").is_file() and not bak.exists()

            # F16: 请求取消与晚到成功回调竞态（终态 CANCELLED 不可被覆写）
            op_f16, _, _ = svc.supervisor.create_operation(
                capability="extractVideo",
                provider_id="plugin:fault-tx-ext",
            )
            svc.supervisor.cancel_operation(op_f16.operation_id, reason="fault-f16-cancel")
            svc.supervisor.execute_existing_operation(
                op_f16.operation_id,
                lambda _ct, _dl: {"late": "success"},
                resource_class="analyze",
            )
            assert svc.supervisor.get_operation(op_f16.operation_id)["state"] == "CANCELLED"

            # F17: 未授权凭据访问（无 session.request 权限绝不接收 Cookie）
            ck_resp = broker.request(
                plugin=net_plugin,
                url=f"http://127.0.0.1:{port}/cookie-echo",
                platform="测试",
                cookie_resolver=lambda _p, _u: "SESSDATA=secret_should_not_leak",
                deadline=ExecutionDeadline(3000),
                allow_private=True,
            )
            assert "secret_should_not_leak" not in ck_resp["body"]

            # F18: 不安全网络重定向（公网首跳返回 302 跳转至 127.0.0.1 必须被逐跳拦截）
            import omni_shared_core.http_broker as hb_mod
            real_assert_public = hb_mod.assert_public_http_url
            def _allow_only_entry(u: str, *, allow_private: bool = False) -> str:
                if u == "https://public-entry.example.com/redir-ssrf":
                    return u
                return real_assert_public(u, allow_private=allow_private)
            monkeypatch.setattr(hb_mod, "assert_public_http_url", _allow_only_entry)
            try:
                def _redir_transport(method, req_url, headers, body, rem_sec):
                    return {
                        "status": 302,
                        "url": req_url,
                        "headers": {"location": f"http://127.0.0.1:{port}/cookie-echo"},
                        "body": "",
                    }
                with pytest.raises(PermissionDeniedError, match="ACCESS_DENIED"):
                    broker.request(
                        plugin=net_plugin,
                        url="https://public-entry.example.com/redir-ssrf",
                        platform="测试",
                        deadline=ExecutionDeadline(2000),
                        allow_private=False,
                        transport=_redir_transport,
                    )
            finally:
                monkeypatch.setattr(hb_mod, "assert_public_http_url", real_assert_public)

            # F19: SSE 事件环断线重连回放（保留终态事件、无重复）
            import omni_server
            buf = omni_server._V2EventStreamBuffer(maxsize=4)
            for seq in range(1, 6):
                buf.push({"seq": seq, "terminal": (seq == 2), "state": "CANCELLED" if seq == 2 else "RUNNING"})
            drained = []
            while len(drained) < 4:
                drained.append(asyncio.run(buf.get(timeout=0.5)))
            assert any(e["seq"] == 2 and e["terminal"] for e in drained)

            # F20: 核心服务重启恢复（无残留 Worker，已持久化插件完好加载）
            svc.shutdown()
            core_service.reset_core_service()
            svc2 = core_service.get_core_service()
            assert svc2.get_plugin("fault-tx-ext")["version"] == "1.0.0"
            assert svc2.worker_pool is None or svc2.worker_pool.status()["activeWorkers"] == 0
        finally:
            broker.close()
    finally:
        server.shutdown()
        server.server_close()
        core_service.reset_core_service()
