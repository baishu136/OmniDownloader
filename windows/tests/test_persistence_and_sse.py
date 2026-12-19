import asyncio
import json
import threading
import time
from collections import OrderedDict

import pytest

from core.deferred_writer import DeferredSnapshotWriter
from core.models import DownloadTask, DownloadType, TaskStatus


def test_writer_coalesces_immutable_snapshots_orders_and_retries():
    async def scenario():
        value = {"value": 0}
        persisted = []
        entered, release = threading.Event(), threading.Event()
        fail = [False]

        def write(snapshot):
            if snapshot["value"] == 1:
                entered.set()
                assert release.wait(3)
            if fail[0]:
                raise OSError("fixture disk full")
            persisted.append(snapshot)

        writer = DeferredSnapshotWriter(write, delay=0)
        value["value"] = 1
        writer.request(lambda: dict(value))
        await asyncio.to_thread(entered.wait, 3)
        for i in range(2, 101):
            value["value"] = i
            writer.request(lambda: dict(value))
        release.set()
        await writer.flush()
        assert persisted == [{"value": 1}, {"value": 100}]
        fail[0] = True
        value["value"] = 101
        writer.request(lambda: dict(value))
        with pytest.raises(OSError):
            await writer.flush()
        assert writer._written < writer._version
        fail[0] = False
        await writer.flush()
        assert persisted[-1] == {"value": 101}
        assert writer._written == writer._version
    asyncio.run(scenario())


def test_cancelled_flush_keeps_one_inflight_writer():
    async def scenario():
        entered, release = threading.Event(), threading.Event()
        persisted = []
        def write(value):
            entered.set()
            assert release.wait(3)
            persisted.append(value)
        writer = DeferredSnapshotWriter(write)
        writer.request(lambda: 1)
        waiter = asyncio.create_task(writer.flush())
        await asyncio.to_thread(entered.wait, 3)
        waiter.cancel()
        with pytest.raises(asyncio.CancelledError):
            await waiter
        writer.request(lambda: 2)
        release.set()
        await writer.flush()
        assert persisted == [1, 2]
    asyncio.run(scenario())


def record(store, key):
    store.record_dedup_entry(key, platform="fixture", media_id=key, episode_id="",
        download_type="VIDEO_WITH_AUDIO", quality_strategy="best", output_format="mp4",
        title=key, url="https://example.test/" + key, task_id=key)


def test_dedup_immediate_reservation_directory_capture_and_restart(tmp_path, monkeypatch):
    import core.config as config
    from core.rules.store import RuleStore
    async def scenario():
        store = RuleStore()
        first, second = tmp_path / "first", tmp_path / "second"
        monkeypatch.setattr(config, "CONFIG_FILE", first / "config.json")
        record(store, "one")
        assert store.check_duplicate("one", {"one"})["taskId"] == "one"
        monkeypatch.setattr(config, "CONFIG_FILE", second / "config.json")
        record(store, "two")
        store.mark_task_completed("two", "completed.mp4")
        monkeypatch.setattr(config, "CONFIG_FILE", first / "config.json")
        record(store, "three")
        assert store.check_duplicate("one", {"one"})["taskId"] == "one"
        monkeypatch.setattr(config, "CONFIG_FILE", second / "config.json")
        store.list_dedup_entries()
        await store.flush()
        assert set(json.loads((first / "rule_dedup_index.json").read_text("utf-8"))) == {"one", "three"}
        saved = json.loads((second / "rule_dedup_index.json").read_text("utf-8"))
        assert set(saved) == {"two"}
        assert saved["two"]["status"] == "COMPLETED"
        restored = RuleStore()
        assert restored.list_dedup_entries()["totalCount"] == 1
    asyncio.run(scenario())


def test_batch_shutdown_drains_cancelled_and_cleared_workers(tmp_path, monkeypatch):
    import core.batch_manager as module
    monkeypatch.setattr(module, "CONFIG_FILE", tmp_path / "config.json")
    async def scenario():
        manager = module.BatchManager()
        entered = asyncio.Event()
        async def enqueue(row, options):
            entered.set()
            await asyncio.Event().wait()
        job = manager.create("https://example.test/1 https://example.test/2", {}, enqueue)
        await entered.wait()
        await manager.shutdown()
        restored = module.BatchManager()
        assert [row["status"] for row in restored.jobs[job["id"]]["items"]] == ["CANCELLED", "CANCELLED"]
        manager.create("https://example.test/3", {}, enqueue)
        await asyncio.sleep(0)
        manager.clear()
        await manager.shutdown()
        assert not module.BatchManager().jobs
        assert not manager.workers and not manager._retiring_workers
    asyncio.run(scenario())


def test_full_sse_listener_never_blocks_delete_clear_and_retains_resync(monkeypatch):
    from core.task_manager import TaskManager
    async def scenario():
        manager = object.__new__(TaskManager)
        manager.tasks = OrderedDict()
        manager.cancel_events = {}
        manager.listeners = set()
        monkeypatch.setattr(manager, "_save_persisted_tasks", lambda: None)
        slow = await manager.register_listener()
        healthy = await manager.register_listener()
        for i in range(256):
            slow.put_nowait({"type": "task_update", "task": {"id": str(i), "status": "COMPLETED"}})
        task = DownloadTask(id="delete", url="https://example.test/1", title="one",
            downloadType=DownloadType.VIDEO_WITH_AUDIO, status=TaskStatus.COMPLETED)
        manager.tasks[task.id] = task
        started = time.perf_counter()
        await asyncio.wait_for(manager.delete_task(task.id), timeout=0.2)
        assert time.perf_counter() - started < 0.2
        assert (await healthy.get())["type"] == "task_deleted"
        assert (await slow.get())["type"] == "tasks_cleared"
        manager.tasks[task.id] = task
        for i in range(600):
            task.status = TaskStatus.WAITING_FOR_AUTH if i < 599 else TaskStatus.COMPLETED
            await manager.broadcast_task_update(task)
            # A healthy listener receives all transitions without overflow.
            assert (await healthy.get())["task"]["status"] == task.status.value
        queued = [slow.get_nowait() for _ in range(slow.qsize())]
        assert any(event["type"] == "tasks_cleared" for event in queued)
        assert queued[-1]["task"]["status"] == "COMPLETED"
        while not slow.full():
            slow.put_nowait({"type": "ping"})
        await asyncio.wait_for(manager.clear_all_tasks(False), timeout=0.2)
        assert (await healthy.get())["type"] == "tasks_cleared"
        assert (await slow.get())["type"] == "tasks_cleared"
        assert manager.get_all_tasks() == []
        await manager.broadcast_task_update(task)
        assert healthy.empty()  # A late worker cannot resurrect a removed task.
    asyncio.run(scenario())


def test_writer_preserves_synchronous_durability_and_can_change_loops():
    persisted = []
    writer = DeferredSnapshotWriter(persisted.append)
    writer.request(lambda: 1)
    assert persisted == [1]
    async def abandoned_timer():
        writer.request(lambda: 2)
    asyncio.run(abandoned_timer())
    async def next_loop():
        writer.request(lambda: 3)
        await asyncio.sleep(.08)
        assert persisted[-1] == 3
    asyncio.run(next_loop())


def test_task_shutdown_awaits_producer_before_final_history(tmp_path, monkeypatch):
    import core.task_manager as module
    async def scenario():
        manager = object.__new__(module.TaskManager)
        manager.tasks = OrderedDict()
        manager.cancel_events = {}
        manager.listeners = set()
        manager.running_tasks = {}
        monkeypatch.setattr(module, "TASKS_STORAGE_FILE", tmp_path / "tasks.bin")
        task = DownloadTask(id="shutdown", url="https://example.test/1", title="one",
            downloadType=DownloadType.VIDEO_WITH_AUDIO, status=TaskStatus.DOWNLOADING)
        manager.tasks[task.id] = task
        entered = asyncio.Event()
        stopped = []
        async def producer(identifier):
            entered.set()
            try:
                await asyncio.Event().wait()
            finally:
                task.status = TaskStatus.CANCELLED
                stopped.append(identifier)
                manager.schedule_save()
        monkeypatch.setattr(manager, "_process_task", producer)
        manager._start_download(task.id)
        await entered.wait()
        manager._start_download(task.id)  # A retry may overlap a retiring worker.
        await asyncio.sleep(0)
        manager.schedule_save(immediate=True)
        await asyncio.sleep(0)
        await manager.shutdown()
        from core.session_store import protect
        persisted = json.loads(protect((tmp_path / "tasks.bin").read_bytes()[6:], decrypt=True))
        assert persisted[0]["status"] == "CANCELLED"
        assert not manager.running_tasks and not manager._download_workers
        assert stopped == [task.id, task.id]
    asyncio.run(scenario())


def test_shutdown_endpoint_drains_before_scheduling_exit(monkeypatch):
    import omni_server
    from core.browser_login import browser_login
    from core.rules.store import rule_store
    calls = []
    def stage(name):
        async def run():
            calls.append(name)
        return run
    monkeypatch.setattr(omni_server, "require_local_session_action", lambda request: None)
    monkeypatch.setattr(omni_server.batch_manager, "shutdown", stage("batches"))
    monkeypatch.setattr(omni_server.task_manager, "shutdown", stage("tasks"))
    monkeypatch.setattr(rule_store, "flush", stage("dedup"))
    monkeypatch.setattr(omni_server.task_manager, "cancel_events", {})
    monkeypatch.setattr(browser_login, "shutdown", lambda: calls.append("browser"))
    monkeypatch.setattr(omni_server, "_shutdown_handler", None)
    assert asyncio.run(omni_server.shutdown_system(None))["status"] == "shutting_down"
    assert calls == ["batches", "tasks", "dedup", "browser"]
    async def failed_flush():
        raise OSError("fixture persistence failure")
    monkeypatch.setattr(rule_store, "flush", failed_flush)
    with pytest.raises(OSError):
        asyncio.run(omni_server.shutdown_system(None))


def test_sse_burst_keeps_order_and_seals_packets_on_read():
    from core.task_manager import TaskManager

    async def scenario():
        manager = object.__new__(TaskManager)
        manager.listeners = set()
        q = await manager.register_listener(pack_pending=True)

        def put(i, status="PENDING"):
            manager._broadcast({"type": "task_update", "task": {"id": str(i), "status": status}})

        put(-1)
        first = await q.get()
        for i in range(1000):
            put(i)
        manager._broadcast({"type": "task_deleted", "taskId": "1"})
        put(1000)
        put(2, "COMPLETED")
        assert len(first) == 1
        assert q.qsize() < 40
        events = []
        while not q.empty():
            packet = q.get_nowait()
            events.extend(packet if isinstance(packet, list) else [packet])
        assert [e["task"]["id"] for e in events[:1000]] == list(map(str, range(1000)))
        assert events[1000]["type"] == "task_deleted"
        assert events[1001]["task"]["id"] == "1000"
        assert events[-1]["task"]["status"] == "COMPLETED"
    asyncio.run(scenario())
