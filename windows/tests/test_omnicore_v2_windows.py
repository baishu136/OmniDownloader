"""OmniCore V2 阶段 3 Windows 专项测试：按需 Job Object 隔离 Worker、插件端到端真实下载与刷新、V2 API 兼容与 SSE 回放。"""

from __future__ import annotations

import asyncio
import http.server
import json
import os
import socketserver
import sys
import threading
import time
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
for p in (str(WIN_DIR), str(SHARED_PY)):
    if p not in sys.path:
        sys.path.insert(0, p)

from core import core_service
from core.models import DownloadTask, DownloadType, TaskStatus
from core.worker_pool import IsolatedPythonWorkerPool
from engine.plugin_downloader import PluginDownloader
from omni_shared_core.security import CancelToken, PluginCancelledError, PluginTimeoutError


def test_isolated_worker_pool_on_demand_env_timeout_crash_and_recovery(tmp_path):
    pool = IsolatedPythonWorkerPool(max_workers=2, memory_limit_mb=256)
    try:
        # 1. 空闲启动时必须 0 常驻 Worker
        st0 = pool.status()
        assert st0["activeWorkers"] == 0
        assert st0["totalExecuted"] == 0
        assert st0["startOnDemand"] is True
        assert st0["isKernelSandbox"] is False

        # 2. 真实独立子进程执行（PID 不同、剥离敏感环境变量、独立工作目录）
        os.environ["OMNI_TEST_SUPER_SECRET"] = "should_not_leak"
        try:
            ok_plugin = {
                "id": "worker-echo",
                "kind": "python",
                "trustLevel": "unverified_local",
                "authorized": True,
                "script": """
import os
def extract_video(ctx):
    return {
        "pid": os.getpid(),
        "isWorker": os.environ.get("OMNI_PLUGIN_WORKER"),
        "secretLeaked": "OMNI_TEST_SUPER_SECRET" in os.environ,
        "cwd": os.getcwd(),
    }
""",
            }
            res = pool.execute_python_hook(ok_plugin, hook="extractVideo", context={"url": "https://example.com/1"}, timeout_ms=8000)
            assert res is not None
            assert res["pid"] != os.getpid()
            assert res["isWorker"] == "1"
            assert res["secretLeaked"] is False
            assert "omni_py_worker_" in res["cwd"]
        finally:
            os.environ.pop("OMNI_TEST_SUPER_SECRET", None)
        assert pool.status()["activeWorkers"] == 0

        # 3. 无限循环超时强杀（Job Object 回收），主进程与后续任务不受影响
        loop_plugin = {
            "id": "worker-loop",
            "kind": "python",
            "trustLevel": "unverified_local",
            "authorized": True,
            "script": "def extract_video(ctx):\n    while True: pass\n",
        }
        started = time.monotonic()
        with pytest.raises(PluginTimeoutError, match="超时"):
            pool.execute_python_hook(loop_plugin, hook="extractVideo", context={}, timeout_ms=600)
        assert time.monotonic() - started < 5.0
        assert pool.status()["activeWorkers"] == 0
        assert pool.status()["totalTimeouts"] >= 1

        # 4. Worker 进程硬崩溃（os._exit）可自动恢复，不拖垮主进程
        crash_plugin = {
            "id": "worker-crash",
            "kind": "python",
            "trustLevel": "unverified_local",
            "authorized": True,
            "script": "import os\ndef extract_video(ctx):\n    os._exit(99)\n",
        }
        with pytest.raises(RuntimeError, match="异常退出"):
            pool.execute_python_hook(crash_plugin, hook="extractVideo", context={}, timeout_ms=5000)
        assert pool.status()["activeWorkers"] == 0
        assert pool.status()["totalCrashes"] >= 1

        # 5. 崩溃后 Worker 池仍可正常执行下一次请求
        res2 = pool.execute_python_hook(ok_plugin, hook="extractVideo", context={}, timeout_ms=8000)
        assert res2 is not None and res2["isWorker"] == "1"

        # 6. CancelToken 可立即中断运行中的 Worker
        tok = CancelToken()
        threading.Timer(0.15, tok.cancel).start()
        with pytest.raises(PluginCancelledError, match="CANCELLED"):
            pool.execute_python_hook(loop_plugin, hook="extractVideo", context={}, timeout_ms=8000, cancel_token=tok)
        assert pool.status()["activeWorkers"] == 0
    finally:
        pool.shutdown()


def test_plugin_downloader_real_download_and_expired_source_ref_refresh(tmp_path, monkeypatch):
    """端到端真实下载插件托管的 SourceRef 媒体（含 403 过期自动刷新 + 魔数校验 + 原子导出）。"""
    from core.config import config as app_config
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setattr(app_config, "download_dir", str(tmp_path))
    core_service.reset_core_service()

    # 合法 1x1 GIF89a 样本（同时验证自定义请求头与 403 过期后自动刷新机制）
    valid_gif = (
        b"GIF89a\x01\x00\x01\x00\x80\x00\x00\x00\x00\x00\xff\xff\xff"
        b"!\xf9\x04\x01\x00\x00\x00\x00,\x00\x00\x00\x00\x01\x00\x01\x00\x00\x02\x02D\x01\x00;"
    )
    server_state = {"calls": 0, "seen_referer": ""}

    class MediaHandler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            server_state["calls"] += 1
            server_state["seen_referer"] = self.headers.get("Referer", "")
            if self.path == "/expired.gif":
                self.send_response(403)
                self.end_headers()
                return
            if self.path == "/fresh.gif":
                self.send_response(200)
                self.send_header("Content-Type", "image/gif")
                self.send_header("Content-Length", str(len(valid_gif)))
                self.end_headers()
                self.wfile.write(valid_gif)
                return
            self.send_response(404)
            self.end_headers()

        def log_message(self, format, *args):
            pass

    server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), MediaHandler)
    port = server.server_address[1]
    t = threading.Thread(target=server.serve_forever, daemon=True)
    t.start()
    try:
        svc = core_service.get_core_service()
        # 注册一个返回 /fresh.gif 的刷新插件（供 sourceRef 403 失效后自动重新解析）
        svc.upsert_plugin({
            "schema": "omni-plugin/v2",
            "id": "demo-refresh-plugin",
            "name": "刷新测试插件",
            "version": "1.2.3",
            "kind": "declarative",
            "enabled": True,
            "priority": 350,
            "capabilities": ["extractVideo"],
            "urlPatterns": [f"^http://127\\.0\\.0\\.1:{port}/fresh\\.gif$"],
            "config": {"customReferer": "https://ref.example.com/"},
            "declarative": {"mode": "direct_url", "defaultExt": "gif"},
        })

        # 首次注册一个会返回 403 的旧 sourceRef，指向同一刷新配方 URL
        stale_ref = svc.source_refs.register(
            provider_id="plugin:demo-refresh-plugin",
            media_id="gif-1",
            platform="网络视频",
            original_url=f"http://127.0.0.1:{port}/fresh.gif",
            format_id="plugin-demo-refresh-plugin-direct",
            media_url=f"http://127.0.0.1:{port}/expired.gif",
            headers={"Referer": "https://old.example.com/"},
            container="gif",
            has_video=True,
            has_audio=False,
        )

        out_dir = tmp_path / "downloads"
        out_dir.mkdir(parents=True, exist_ok=True)
        from core.config import config as app_config
        from core.rules import output_helper
        monkeypatch.setattr(app_config, "download_dir", str(out_dir))
        monkeypatch.setattr(app_config, "resolve_download_dir", lambda _dt: str(out_dir))
        monkeypatch.setattr(output_helper, "config", app_config)
        task = DownloadTask(
            id="plugdl01",
            url=f"http://127.0.0.1:{port}/fresh.gif",
            title="插件端到端动图",
            downloadType=DownloadType.GIF,
            selectedVideoFormatId="plugin-demo-refresh-plugin-direct",
            sourceRef=stale_ref,
            providerId="plugin:demo-refresh-plugin",
            outputDirOverride=str(out_dir),
        )
        progress_log = []
        cancel_ev = asyncio.Event()
        final_path = asyncio.run(
            PluginDownloader.download(
                task,
                lambda p, s, e, st: progress_log.append((p, st)),
                cancel_ev,
                allow_private=True,
            )
        )
        p = Path(final_path)
        assert p.is_file()
        assert p.read_bytes() == valid_gif
        assert server_state["calls"] == 2  # 1 次 403 触发刷新 + 1 次 200 成功
        assert server_state["seen_referer"] == "https://ref.example.com/"
        assert task.plugin_version_snapshot is not None
        assert task.plugin_version_snapshot["pluginId"] == "demo-refresh-plugin"
        assert task.plugin_version_snapshot["version"] == "1.2.3"
        # 任务完成后快照已释放、工作目录已清理
        assert svc.supervisor.status()["pinnedSnapshots"] == 0
    finally:
        server.shutdown()
        server.server_close()
        core_service.reset_core_service()


def test_v2_endpoints_idempotency_cancellation_and_v1_compat(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    core_service.reset_core_service()
    import omni_server

    with TestClient(omni_server.app) as client:
        try:
            # 1. V1 接口保持 100% 兼容
            v1_info = client.get("/api/core/info")
            assert v1_info.status_code == 200
            assert v1_info.json()["platformCount"] == 22

            # 2. V2 能力发现与运行状态（未启用插件时 activeWorkers == 0）
            caps = client.get("/api/v2/capabilities")
            assert caps.status_code == 200
            caps_body = caps.json()
            assert caps_body["protocolVersion"] == 2
            assert 1 in caps_body["apiVersions"] and 2 in caps_body["apiVersions"]
            assert "extractVideo" in caps_body["capabilities"]

            rt = client.get("/api/v2/runtime/status")
            assert rt.status_code == 200
            assert rt.json()["workerPool"]["activeWorkers"] == 0

            exts = client.get("/api/v2/extensions")
            assert exts.status_code == 200
            assert exts.json()["schemaVersion"] == 2
            assert len(exts.json()["extensions"]) >= 2

            # 3. V2 操作提交、幂等去重与查询
            op1 = client.post("/api/v2/operations", json={
                "capability": "getCapabilities",
                "idempotencyKey": "idem-cap-001",
            })
            assert op1.status_code == 200
            op1_body = op1.json()
            assert op1_body["state"] == "COMPLETED"
            assert op1_body["legacyTaskStatus"] == "COMPLETED"

            op1_dup = client.post("/api/v2/operations", json={
                "capability": "getCapabilities",
                "idempotencyKey": "idem-cap-001",
            })
            assert op1_dup.status_code == 200
            assert op1_dup.json()["operationId"] == op1_body["operationId"]

            fetched = client.get(f"/api/v2/operations/{op1_body['operationId']}")
            assert fetched.status_code == 200
            assert fetched.json()["state"] == "COMPLETED"

            # 4. 异步运行操作取消后锁定终态 CANCELLED，且监督事件环可按序号回放
            svc = core_service.get_core_service()
            svc.upsert_plugin({
                "schema": "omni-plugin/v2",
                "id": "v2-slow-py",
                "name": "慢速隔离 Python 插件",
                "kind": "python",
                "enabled": True,
                "authorized": True,
                "priority": 400,
                "capabilities": ["extractVideo"],
                "urlPatterns": ["^https://slow\\.example\\.com/"],
                "script": "import time\ndef extract_video(ctx):\n    time.sleep(5)\n    return None\n",
            })
            t0 = time.monotonic()
            op2 = client.post("/api/v2/operations", json={
                "capability": "extractVideo",
                "url": "https://slow.example.com/v/1",
                "deadlineMs": 10000,
                "asyncMode": True,
            })
            assert op2.status_code == 200
            assert time.monotonic() - t0 < 2.0  # 异步模式必须立即返回，不阻塞 HTTP 线程
            op2_id = op2.json()["operationId"]
            cancelled = client.post(f"/api/v2/operations/{op2_id}/cancel")
            assert cancelled.status_code == 200
            assert cancelled.json()["state"] == "CANCELLED"

            # 校验事件环已记录包含终态的事件序列，且 GET /api/v2/operations 可列表查询
            events = svc.supervisor.events_since(0)
            assert any(e.get("operationId") == op2_id and e.get("terminal") is True for e in events)
            listed = client.get("/api/v2/operations?limit=20")
            assert listed.status_code == 200
            listed_ids = [o["operationId"] for o in listed.json()["operations"]]
            assert op1_body["operationId"] in listed_ids
            assert op2_id in listed_ids
        finally:
            core_service.reset_core_service()


def test_plugin_downloader_ffmpeg_mux_audio_extract_and_strict_verify(tmp_path, monkeypatch):
    """验证 B-01/B-02：真实 FFmpeg 音视频混流（merge_video_and_audio）、音频提取与 HTML 假媒体拦截。"""
    from engine.ffmpeg_helper import FFmpegHelper, get_ffmpeg_path
    from engine.media_verifier import probe
    import subprocess

    ffmpeg = get_ffmpeg_path()
    if not ffmpeg:
        pytest.skip("环境无 FFmpeg，跳过真实混流测试")

    from core.config import config as app_config
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.setattr(app_config, "download_dir", str(tmp_path))
    core_service.reset_core_service()

    # 1. 用真实 FFmpeg 生成 1 秒纯画面视频轨和 1 秒纯音频轨
    v_src = tmp_path / "video_only.mp4"
    a_src = tmp_path / "audio_only.m4a"
    subprocess.run(
        [ffmpeg, "-y", "-f", "lavfi", "-i", "color=c=blue:s=160x120:d=1", "-c:v", "libx264", "-pix_fmt", "yuv420p", str(v_src)],
        check=True, capture_output=True, timeout=30,
    )
    subprocess.run(
        [ffmpeg, "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "aac", str(a_src)],
        check=True, capture_output=True, timeout=30,
    )
    v_bytes = v_src.read_bytes()
    a_bytes = a_src.read_bytes()

    # 2. 严格产物校验：270 字节 HTML 错误页绝不能通过 AUDIO_ONLY 或 VIDEO_WITH_AUDIO 校验
    html_fake = tmp_path / "fake.mp3"
    html_fake.write_text("<html><body>" + "Error 403 Forbidden " * 15 + "</body></html>", encoding="utf-8")
    assert html_fake.stat().st_size > 200
    with pytest.raises(RuntimeError, match="POSTPROCESS_FAILED"):
        PluginDownloader._verify_output(html_fake, DownloadTask(id="v1", url="https://a", title="t1", downloadType=DownloadType.AUDIO_ONLY))
    with pytest.raises(RuntimeError, match="POSTPROCESS_FAILED"):
        PluginDownloader._verify_output(a_src, DownloadTask(id="v2", url="https://a", title="t2", downloadType=DownloadType.VIDEO_WITH_AUDIO))
    with pytest.raises(RuntimeError, match="POSTPROCESS_FAILED"):
        PluginDownloader._verify_output(v_src, DownloadTask(id="v3", url="https://a", title="t3", downloadType=DownloadType.VIDEO_WITH_AUDIO), expect_audio=True)

    # 3. 通过本地 HTTP 提供分离音视频轨，真实执行 PluginDownloader 混流与音频提取
    class AvHandler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path == "/v.mp4":
                data, ctype = v_bytes, "video/mp4"
            elif self.path == "/a.m4a":
                data, ctype = a_bytes, "audio/mp4"
            else:
                self.send_response(404)
                self.end_headers()
                return
            self.send_response(200)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, format, *args):
            pass

    srv = socketserver.ThreadingTCPServer(("127.0.0.1", 0), AvHandler)
    port = srv.server_address[1]
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    try:
        svc = core_service.get_core_service()
        out_dir = tmp_path / "out"
        out_dir.mkdir(parents=True, exist_ok=True)
        from core.config import config as app_config
        from core.rules import output_helper
        monkeypatch.setattr(app_config, "download_dir", str(out_dir))
        monkeypatch.setattr(app_config, "resolve_download_dir", lambda _dt: str(out_dir))
        monkeypatch.setattr(output_helper, "config", app_config)

        ref_mux = svc.source_refs.register(
            provider_id="plugin:av-test",
            media_id="av-1",
            platform="网络视频",
            original_url=f"http://127.0.0.1:{port}/v.mp4",
            format_id="120p-av",
            media_url=f"http://127.0.0.1:{port}/v.mp4",
            audio_url=f"http://127.0.0.1:{port}/a.m4a",
            container="mp4",
            has_video=True,
            has_audio=True,
        )
        t_mux = DownloadTask(
            id="mux01",
            url=f"http://127.0.0.1:{port}/v.mp4",
            title="插件混流测试",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            sourceRef=ref_mux,
            providerId="plugin:av-test",
            outputDirOverride=str(out_dir),
        )
        muxed = Path(asyncio.run(PluginDownloader.download(t_mux, lambda *a: None, asyncio.Event(), allow_private=True)))
        assert muxed.is_file()
        info = probe(muxed)
        assert info["width"] == 160 and info["height"] == 120 and info["audio"] is True

        # 音频提取模式（AUDIO_ONLY）
        t_aud = DownloadTask(
            id="aud01",
            url=f"http://127.0.0.1:{port}/v.mp4",
            title="插件音频提取测试",
            downloadType=DownloadType.AUDIO_ONLY,
            sourceRef=ref_mux,
            providerId="plugin:av-test",
            outputDirOverride=str(out_dir),
        )
        aud_out = Path(asyncio.run(PluginDownloader.download(t_aud, lambda *a: None, asyncio.Event(), allow_private=True)))
        assert aud_out.is_file()
        assert probe(aud_out)["audio"] is True
    finally:
        srv.shutdown()
        srv.server_close()
        core_service.reset_core_service()


def test_supervisor_terminal_first_eviction_cancellable_lease_and_v2_sse_buffer():
    """验证 NB-01/B-04：终态优先淘汰、租约等待即时取消、V2 事件缓冲满载保护终态事件与序号去重。"""
    from omni_shared_core.supervisor import ExtensionSupervisor
    import omni_server

    sup = ExtensionSupervisor(max_concurrent_ops=1, max_operations=32, max_events=100)
    # 1. 创建 1 个运行中操作与 35 个已完成操作，运行中操作绝不可被淘汰
    running_rec, running_tok, _ = sup.create_operation(capability="extractVideo", deadline_ms=10000)
    for idx in range(35):
        sup.run_tracked(capability="getCapabilities", fn=lambda _t, _d: {"idx": idx})
    assert sup.get_operation(running_rec.operation_id) is not None
    assert running_rec.operation_id in sup._cancel_tokens

    # 2. 占满唯一租约，另一线程等待租约期间被 CancelToken 立即打断（< 0.5s）
    lease = sup.acquire_lease("analyze")
    try:
        wait_tok = CancelToken()
        threading.Timer(0.1, wait_tok.cancel).start()
        t0 = time.monotonic()
        with pytest.raises(PluginCancelledError):
            sup.acquire_lease("analyze", cancel_token=wait_tok)
        assert time.monotonic() - t0 < 1.0
    finally:
        lease.release()
        running_tok.cancel()

    # 3. _V2EventStreamBuffer 满载时必须优先淘汰非终态进度事件，完整保留队列首部的终态事件
    async def _check_buffer():
        buf = omni_server._V2EventStreamBuffer(maxsize=4)
        buf.push({"sequence": 1, "terminal": True, "type": "done_first"})
        buf.push({"sequence": 2, "terminal": False, "type": "prog"})
        buf.push({"sequence": 3, "terminal": False, "type": "prog"})
        buf.push({"sequence": 4, "terminal": False, "type": "prog"})
        # 再推 2 个新事件：应淘汰 seq 2、3，而 seq 1（终态）仍完好
        buf.push({"sequence": 5, "terminal": False, "type": "prog"})
        buf.push({"sequence": 6, "terminal": True, "type": "done_last"})
        drained = []
        for _ in range(4):
            drained.append(await buf.get(timeout=0.5))
        seqs = [e["sequence"] for e in drained]
        assert 1 in seqs and 6 in seqs
        assert len(seqs) == 4

    asyncio.run(_check_buffer())


def test_desktop_and_tray_entrypoints_support_plugin_worker_dispatch(tmp_path):
    """验证 B-05：omni_app.py 与 omni_tray.py 均具备早期 --plugin-worker 分发，避免冻结态递归拉起窗口。"""
    import subprocess
    for entry in (WIN_DIR / "omni_app.py", WIN_DIR / "omni_tray.py"):
        payload = json.dumps({
            "pluginId": "entry-check",
            "hook": "extractVideo",
            "script": "def extract_video(ctx):\n    return {'ok': ctx.get('n')}\n",
            "context": {"n": 42},
        })
        proc = subprocess.run(
            [sys.executable, str(entry), "--plugin-worker"],
            input=payload,
            cwd=str(tmp_path),
            capture_output=True,
            text=True,
            timeout=10,
        )
        assert proc.returncode == 0
        assert "__OMNI_PY_WORKER_RES__:" in proc.stdout
        raw = proc.stdout.split("__OMNI_PY_WORKER_RES__:", 1)[1].strip().splitlines()[0]
        assert json.loads(raw) == {"ok": True, "result": {"ok": 42}}


def test_v2_events_sse_replay_dedup_and_worker_stdout_cap(tmp_path, monkeypatch):
    """验证 B-04 /api/v2/events 实际 SSE 端点回放、序号去重与 NB-03 Worker 8MB stdout 上限拦截。"""
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    core_service.reset_core_service()
    import omni_server

    svc = core_service.get_core_service()
    e1 = svc.supervisor.emit_event("custom_test", {"n": 1}, terminal=False)
    e2 = svc.supervisor.emit_event("custom_test", {"n": 2}, terminal=True)

    # 通过真实 FastAPI 路由 /api/v2/events 消费回放 + 实时事件并验证无重复序号
    async def _consume_sse():
        class _FakeReq:
            def __init__(self):
                self.headers = {"last-event-id": str(e1["sequence"] - 1)}
                self._disc = False

            async def is_disconnected(self):
                return self._disc

        req = _FakeReq()
        resp = await omni_server.v2_event_stream(req, since=0)
        it = resp.body_iterator
        got = []
        # 连续读取回放中的 2 条事件，同时向 supervisor 写入一条新事件验证实时推送与去重
        c1 = await it.__anext__()
        got.append(c1)
        e3 = svc.supervisor.emit_event("custom_test", {"n": 3}, terminal=True)
        c2 = await it.__anext__()
        got.append(c2)
        c3 = await it.__anext__()
        got.append(c3)
        req._disc = True
        await it.aclose()
        seqs = []
        for chunk in got:
            for line in str(chunk).splitlines():
                if line.startswith("id: "):
                    seqs.append(int(line[4:].strip()))
        assert seqs == [e1["sequence"], e2["sequence"], e3["sequence"]]
        assert len(seqs) == len(set(seqs))

    asyncio.run(_consume_sse())

    # NB-03：Worker 超出 8MB stdout 输出立即被强杀并报错
    pool = IsolatedPythonWorkerPool(max_workers=1, memory_limit_mb=256)
    try:
        flood_plugin = {
            "id": "worker-flood",
            "kind": "python",
            "trustLevel": "unverified_local",
            "authorized": True,
            "script": "def extract_video(ctx):\n    print('X' * (9 * 1024 * 1024))\n    return {'ok': True}\n",
        }
        with pytest.raises(RuntimeError, match="8MB"):
            pool.execute_python_hook(flood_plugin, hook="extractVideo", context={}, timeout_ms=8000)
        assert pool.status()["activeWorkers"] == 0
    finally:
        pool.shutdown()
        core_service.reset_core_service()
