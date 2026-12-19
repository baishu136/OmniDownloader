"""验证 Windows 客户端下载直存本地不经由浏览器触发，以及批量解析记录清空接口。"""

from pathlib import Path
from fastapi.testclient import TestClient


def test_client_source_persists_and_batches_can_be_cleared(monkeypatch, tmp_path):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    import importlib
    import core.config
    import core.task_manager
    import omni_server

    importlib.reload(core.config)
    importlib.reload(core.task_manager)
    importlib.reload(omni_server)

    async def fake_process(self, task_id):
        task = self.tasks.get(task_id)
        if task:
            task.status = core.models.TaskStatus.CANCELLED

    monkeypatch.setattr(omni_server.task_manager, "_process_task", fake_process.__get__(omni_server.task_manager, type(omni_server.task_manager)))

    client = TestClient(omni_server.app)

    # 1. 提交客户端来源下载任务，校验 clientSource 正确保留且能查询到
    resp = client.post(
        "/api/download",
        json={
            "tasks": [
                {
                    "url": "https://example.com/video",
                    "title": "本地直存视频",
                    "downloadType": "VIDEO_WITH_AUDIO",
                    "clientSource": "winui",
                }
            ]
        },
    )
    assert resp.status_code == 200
    body = resp.json()
    assert body["tasks"][0]["clientSource"] == "winui"

    tasks_resp = client.get("/api/tasks")
    assert tasks_resp.status_code == 200
    assert tasks_resp.json()[0]["clientSource"] == "winui"

    # 2. 创建并清空批量解析记录
    omni_server.batch_manager.jobs["job-1"] = {
        "id": "job-1",
        "options": {"type": "VIDEO_WITH_AUDIO", "audio": "mp3", "allEpisodes": False, "clientSource": "winui"},
        "items": [{"id": "row-1", "url": "https://example.com/a", "status": "QUEUED", "note": "已加入", "taskIds": ["t1"]}],
    }
    omni_server.batch_manager.save()
    assert len(client.get("/api/batches").json()) == 1

    clear_resp = client.post("/api/batches/clear?clearAll=true")
    assert clear_resp.status_code == 200
    assert clear_resp.json()["cleared"] == 1
    assert client.get("/api/batches").json() == []


def test_single_batch_delete_removes_target_and_preserves_siblings(monkeypatch, tmp_path):
    import core.batch_manager as bm_mod
    import omni_server

    state_dir = tmp_path / "state"
    state_dir.mkdir(parents=True, exist_ok=True)
    monkeypatch.setenv("OMNI_STATE_DIR", str(state_dir))
    monkeypatch.setattr(bm_mod, "CONFIG_FILE", state_dir / "config.json")

    isolated_bm = bm_mod.BatchManager()
    monkeypatch.setattr(omni_server, "batch_manager", isolated_bm)
    client = TestClient(omni_server.app)

    isolated_bm.jobs["job-a"] = {
        "id": "job-a",
        "options": {"type": "VIDEO_WITH_AUDIO"},
        "items": [{"id": "r-a", "url": "https://example.com/a", "status": "QUEUED", "note": "已加入", "taskIds": ["ta"]}],
    }
    isolated_bm.jobs["job-b"] = {
        "id": "job-b",
        "options": {"type": "VIDEO_WITH_AUDIO"},
        "items": [{"id": "r-b", "url": "https://example.com/b", "status": "FAILED", "note": "失败", "taskIds": []}],
    }
    isolated_bm.save()

    # 删除不存在的批次返回 404
    missing_resp = client.delete("/api/batches/nonexistent-batch")
    assert missing_resp.status_code == 404

    # 独立删除 job-a，保留 job-b 且持久化生效
    del_resp = client.delete("/api/batches/job-a")
    assert del_resp.status_code == 200
    assert del_resp.json()["deleted"] is True
    assert del_resp.json()["id"] == "job-a"

    remaining = client.get("/api/batches").json()
    assert [j["id"] for j in remaining] == ["job-b"]

    # 重建 BatchManager 验证磁盘快照已移除 job-a 且保留 job-b
    reloaded_bm = bm_mod.BatchManager()
    assert list(reloaded_bm.jobs.keys()) == ["job-b"]

    # 确保 DELETE /api/batches/clear 路由仍正常工作不被 {identifier} 抢占
    clear_resp = client.delete("/api/batches/clear?clearAll=true")
    assert clear_resp.status_code == 200
    assert clear_resp.json()["cleared"] == 1
    assert client.get("/api/batches").json() == []


def test_single_batch_delete_cancels_running_worker_without_resurrection(monkeypatch, tmp_path):
    import asyncio
    import core.batch_manager as bm_mod

    state_dir = tmp_path / "state_async"
    state_dir.mkdir(parents=True, exist_ok=True)
    monkeypatch.setenv("OMNI_STATE_DIR", str(state_dir))
    monkeypatch.setattr(bm_mod, "CONFIG_FILE", state_dir / "config.json")

    async def scenario():
        bm = bm_mod.BatchManager()
        started = asyncio.Event()
        cancelled = asyncio.Event()

        async def slow_enqueue(row, options):
            started.set()
            try:
                await asyncio.sleep(10)
            except asyncio.CancelledError:
                cancelled.set()
                raise
            return ["t-late"]

        job = bm.create("https://example.com/slow", {"type": "VIDEO_WITH_AUDIO"}, slow_enqueue)
        jid = job["id"]
        await started.wait()

        assert bm.delete(jid) is True
        assert jid not in bm.jobs
        assert jid not in bm.workers

        await asyncio.wait_for(cancelled.wait(), timeout=2.0)
        await bm.flush()
        # 被删除后即使工作协程退出也不得在 jobs 中复活
        assert jid not in bm.jobs
        assert bm.delete(jid) is False

    asyncio.run(scenario())


def test_web_tasks_js_never_auto_triggers_browser_download_for_client_tasks():
    root = Path(__file__).resolve().parents[1]
    tasks_js = (root / "web" / "static" / "js" / "tasks.js").read_text("utf-8")
    settings_js = (root / "web" / "static" / "js" / "settings.js").read_text("utf-8")

    assert "updated.clientSource === 'winui'" in tasks_js
    assert "localStorage.getItem('omni_auto_browser_download') === 'true'" in tasks_js
    assert "localStorage.getItem('omni_auto_browser_download') !== 'false'" not in tasks_js
    assert "localStorage.getItem('omni_auto_browser_download') !== 'false'" not in settings_js
