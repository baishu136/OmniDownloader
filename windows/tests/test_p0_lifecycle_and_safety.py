"""P0 下载生命周期与数据完整性孤立测试：不触碰正式 AppData 或下载目录。"""
import asyncio
from collections import OrderedDict
import json
import os
from pathlib import Path
import time
from fastapi.testclient import TestClient
import pytest

from core.models import AudioFormat, DownloadTask, DownloadType, TaskStatus
from core.session_store import protect
from core.task_manager import TaskManager, _DynamicSemaphore


def _isolated_manager(tmp_path: Path, monkeypatch) -> TaskManager:
    import core.task_manager as tm_mod
    import core.config as cfg_mod
    import core.rules.store as rs_mod

    state_dir = tmp_path / "state"
    dl_dir = tmp_path / "downloads"
    state_dir.mkdir(parents=True, exist_ok=True)
    dl_dir.mkdir(parents=True, exist_ok=True)

    monkeypatch.setenv("OMNI_STATE_DIR", str(state_dir))
    monkeypatch.setattr(tm_mod, "TASKS_STORAGE_FILE", state_dir / "tasks.json")
    monkeypatch.setattr(cfg_mod.config, "download_dir", str(dl_dir))
    monkeypatch.setattr(cfg_mod.config, "follow_default_dir", True)
    monkeypatch.setattr(rs_mod.rule_store, "mark_task_inactive", lambda _tid: None)

    manager = object.__new__(TaskManager)
    manager.tasks = OrderedDict()
    manager.cancel_events = {}
    manager.running_tasks = {}
    manager._download_workers = set()
    manager._workers_by_task = {}
    manager._task_generations = {}
    manager.listeners = set()
    manager.semaphore = _DynamicSemaphore(2)
    manager.load_error = None
    manager.quarantined_file = None
    manager._preserve_corrupt_source = False
    return manager


def test_clear_tasks_distinguishes_finished_active_timeout_and_preserves_exports(tmp_path, monkeypatch):
    async def scenario():
        mgr = _isolated_manager(tmp_path, monkeypatch)
        done_file = tmp_path / "downloads" / "finished_video.mp4"
        done_file.write_bytes(b"real completed media")

        completed = DownloadTask(
            id="t_done",
            url="https://example.test/done",
            title="done",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.COMPLETED,
            localFilePath=str(done_file),
        )
        waiting_auth = DownloadTask(
            id="t_auth",
            url="https://example.test/auth",
            title="auth",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.WAITING_FOR_AUTH,
        )
        active = DownloadTask(
            id="t_active",
            url="https://example.test/active",
            title="active",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.DOWNLOADING,
        )
        mgr.tasks[completed.id] = completed
        mgr.tasks[waiting_auth.id] = waiting_auth
        mgr.tasks[active.id] = active

        # 制造活动任务专属临时产物
        ws_dir = tmp_path / "state" / "media_tasks" / active.id / "attempt_1"
        ws_dir.mkdir(parents=True, exist_ok=True)
        (ws_dir / "media.part").write_bytes(b"temp")
        part_file = tmp_path / "downloads" / f".video.mp4.{active.id}.g1.part"
        part_file.write_bytes(b"partial")

        ev_active = asyncio.Event()
        mgr.cancel_events[active.id] = ev_active
        mgr._task_generations[active.id] = 1
        started = asyncio.Event()
        stopped = asyncio.Event()

        async def coop_worker():
            started.set()
            await ev_active.wait()
            stopped.set()

        w = asyncio.create_task(coop_worker())
        mgr.running_tasks[active.id] = w
        mgr._workers_by_task[active.id] = {w}
        await started.wait()

        # 1) 仅清已结束记录：不动活动任务、不动 waiting_auth、不删已完成文件
        res_fin = await mgr.clear_all_tasks(mode="finished")
        assert res_fin["clearedCount"] == 1
        assert completed.id not in mgr.tasks
        assert active.id in mgr.tasks and waiting_auth.id in mgr.tasks
        assert not ev_active.is_set()
        assert done_file.is_file()

        # 放回已完成任务测 mode="active"：只停并清未完成项，保留已完成记录和成品
        mgr.tasks[completed.id] = completed
        res_act = await mgr.clear_all_tasks(mode="active", wait_timeout=1.0)
        assert res_act["status"] == "success"
        assert ev_active.is_set()
        assert stopped.is_set()
        assert active.id not in mgr.tasks and waiting_auth.id not in mgr.tasks
        assert completed.id in mgr.tasks and done_file.is_file()
        assert not (tmp_path / "state" / "media_tasks" / active.id).exists()
        assert not part_file.exists()

        # 2) 超时不忽略并隐藏记录：顽固阻塞协程未退出时必须保留记录且标明 timedOutTaskIds
        stubborn = DownloadTask(
            id="t_stuck",
            url="https://example.test/stuck",
            title="stuck",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.DOWNLOADING,
        )
        mgr.tasks[stubborn.id] = stubborn
        ev_stuck = asyncio.Event()
        release_stuck = asyncio.Event()
        mgr.cancel_events[stubborn.id] = ev_stuck
        stuck_started = asyncio.Event()

        async def stuck_worker():
            stuck_started.set()
            await release_stuck.wait()

        sw = asyncio.create_task(stuck_worker())
        mgr.running_tasks[stubborn.id] = sw
        mgr._workers_by_task[stubborn.id] = {sw}
        await stuck_started.wait()

        res_to = await mgr.clear_all_tasks(mode="active", wait_timeout=0.1)
        assert res_to["status"] == "timeout"
        assert stubborn.id in res_to["timedOutTaskIds"]
        assert stubborn.id in mgr.tasks  # 绝不能提前删除仍占线程写盘的记录
        assert ev_stuck.is_set()

        # 放行后再清理即可彻底清除
        release_stuck.set()
        await sw
        res_retry = await mgr.clear_all_tasks(mode="finished")
        assert stubborn.id not in mgr.tasks and res_retry["clearedCount"] >= 1

        # 3) 空队列匹配反馈
        res_empty = await mgr.clear_all_tasks(mode="active")
        assert res_empty["status"] == "empty" and res_empty["clearedCount"] == 0

    asyncio.run(scenario())


def test_delete_task_preserves_record_on_remove_failure_and_distinguishes_missing(tmp_path, monkeypatch):
    async def scenario():
        mgr = _isolated_manager(tmp_path, monkeypatch)
        locked_file = tmp_path / "downloads" / "locked.mp4"
        locked_file.write_bytes(b"video bytes")

        t_locked = DownloadTask(
            id="t_lock",
            url="https://example.test/lock",
            title="locked",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.COMPLETED,
            localFilePath=str(locked_file),
        )
        mgr.tasks[t_locked.id] = t_locked

        # 模拟删除文件时遭遇占用/权限失败（同时兼容单测环境变量跨平台测试）
        orig_remove = os.remove

        def blocked_remove(path):
            if str(path) == str(locked_file):
                err = PermissionError(13, "文件被另一进程占用", str(path))
                err.winerror = 32
                raise err
            return orig_remove(path)

        monkeypatch.setattr(os, "remove", blocked_remove)
        fail_res = await mgr.delete_task(t_locked.id, delete_file=True)
        assert fail_res["deleted"] is False
        assert fail_res["errorCode"] == "FILE_LOCKED"
        assert t_locked.id in mgr.tasks  # 删除失败绝不丢记录
        assert locked_file.is_file()

        # 解锁后重试删除成功
        monkeypatch.setattr(os, "remove", orig_remove)
        ok_res = await mgr.delete_task(t_locked.id, delete_file=True)
        assert ok_res["deleted"] is True
        assert ok_res["fileAction"] == "deleted"
        assert t_locked.id not in mgr.tasks
        assert not locked_file.exists()

        # 原文件本来就不存在时区分 missing
        t_missing = DownloadTask(
            id="t_miss",
            url="https://example.test/miss",
            title="missing",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.COMPLETED,
            localFilePath=str(tmp_path / "downloads" / "already_gone.mp4"),
        )
        mgr.tasks[t_missing.id] = t_missing
        miss_res = await mgr.delete_task(t_missing.id, delete_file=True)
        assert miss_res["deleted"] is True and miss_res["fileAction"] == "missing"

        # 仅删记录绝不触碰本地文件
        keep_file = tmp_path / "downloads" / "keep.mp4"
        keep_file.write_bytes(b"keep")
        t_keep = DownloadTask(
            id="t_keep",
            url="https://example.test/keep",
            title="keep",
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.COMPLETED,
            localFilePath=str(keep_file),
        )
        mgr.tasks[t_keep.id] = t_keep
        keep_res = await mgr.delete_task(t_keep.id, delete_file=False)
        assert keep_res["deleted"] is True and keep_res["fileAction"] == "kept"
        assert keep_file.is_file()

    asyncio.run(scenario())


def test_retry_attempt_isolation_prevents_old_round_overwriting_new_round(tmp_path, monkeypatch):
    import engine.ytdlp_engine as yt_mod
    from engine.ffmpeg_helper import get_task_attempt_id, is_current_attempt_active

    async def scenario():
        mgr = _isolated_manager(tmp_path, monkeypatch)
        round1_entered = asyncio.Event()
        round1_release = asyncio.Event()
        round2_entered = asyncio.Event()
        round2_finish = asyncio.Event()

        round_calls = []

        async def controlled_download(task, on_progress, cancel_event):
            attempt = get_task_attempt_id(task)
            round_calls.append(attempt)
            ws = yt_mod.YtDlpEngine.workspace(task)
            ws.mkdir(parents=True, exist_ok=True)
            (ws / "marker.tmp").write_text(f"attempt-{attempt}", encoding="utf-8")

            if attempt == 1:
                on_progress(25.0, "1.0 MB/s", "00:10", TaskStatus.DOWNLOADING)
                round1_entered.set()
                # 第 1 轮在取消后故意延迟一段时间才退出
                await round1_release.wait()
                # 即使旧轮尝试回调进度、标取消或报错，也不得碰新轮状态
                on_progress(5.0, "0 MB/s", "99:99", TaskStatus.PROCESSING)
                assert not is_current_attempt_active()
                raise asyncio.CancelledError()
            else:
                on_progress(60.0, "5.0 MB/s", "00:03", TaskStatus.DOWNLOADING)
                round2_entered.set()
                await round2_finish.wait()
                out_file = tmp_path / "downloads" / "retry_ok.mp4"
                out_file.write_bytes(b"new-round-output")
                return str(out_file)

        monkeypatch.setattr(yt_mod.YtDlpEngine, "download", controlled_download)
        monkeypatch.setattr("engine.url_sniffer.UrlSniffer.identify_site", lambda _u: "YouTube")

        task = await mgr.add_task(
            url="https://example.test/watch?v=retry1",
            title="retry test",
            download_type=DownloadType.VIDEO_WITH_AUDIO,
        )
        await round1_entered.wait()
        await asyncio.sleep(0.02)
        assert mgr.tasks[task.id].progress == 25.0

        # 取消后立即重试：此时第 1 轮尚未退出
        await mgr.cancel_task(task.id)
        assert await mgr.retry_task(task.id) is True

        # 先让第 2 轮进入下载态，再放行第 1 轮收尾退出
        await round2_entered.wait()
        await asyncio.sleep(0.02)
        assert mgr.tasks[task.id].status == TaskStatus.DOWNLOADING
        assert mgr.tasks[task.id].progress == 60.0
        assert (tmp_path / "state" / "media_tasks" / task.id / "attempt_2" / "marker.tmp").is_file()

        round1_release.set()
        await asyncio.sleep(0.05)

        # 旧轮退出后：第 2 轮的状态、进度和专属工作区均未受影响，仅 attempt_1 被清理
        assert mgr.tasks[task.id].status == TaskStatus.DOWNLOADING
        assert mgr.tasks[task.id].progress == 60.0
        assert not (tmp_path / "state" / "media_tasks" / task.id / "attempt_1").exists()
        assert (tmp_path / "state" / "media_tasks" / task.id / "attempt_2" / "marker.tmp").is_file()

        round2_finish.set()
        for _ in range(40):
            if mgr.tasks[task.id].status == TaskStatus.COMPLETED:
                break
            await asyncio.sleep(0.02)
        assert mgr.tasks[task.id].status == TaskStatus.COMPLETED
        assert Path(mgr.tasks[task.id].local_file_path).read_bytes() == b"new-round-output"
        assert round_calls == [1, 2]

    asyncio.run(scenario())


@pytest.mark.parametrize("corrupt_kind", ["decrypt_fail", "bad_json", "bad_structure"])
def test_batch_manager_recovers_from_corrupt_archive_without_clobbering(tmp_path, monkeypatch, corrupt_kind):
    import core.batch_manager as bm_mod

    state_dir = tmp_path / "state"
    state_dir.mkdir(parents=True, exist_ok=True)
    cfg_file = state_dir / "config.json"
    monkeypatch.setattr(bm_mod, "CONFIG_FILE", cfg_file)

    batch_path = state_dir / "batches.bin"
    if corrupt_kind == "decrypt_fail":
        raw_corrupt = b"\x00\xffcorrupt-dpapi-payload"
    elif corrupt_kind == "bad_json":
        raw_corrupt = protect(b"{not-valid-json")
    else:
        raw_corrupt = protect(json.dumps([{"wrong": "root-list"}]).encode("utf-8"))
    batch_path.write_bytes(raw_corrupt)

    bm = bm_mod.BatchManager()
    assert bm.jobs == {}
    assert bm.load_error
    assert bm._preserve_corrupt_source is True
    # 启动阶段绝不用空文件覆写损坏原档
    assert batch_path.read_bytes() == raw_corrupt

    # 只有在写入新批次快照时，才先把损坏原档备份到 .corrupt.*.bak 再写新数据
    bm.jobs["j1"] = {"id": "j1", "options": {}, "items": [{"id": "r1", "url": "https://a.test", "status": "QUEUED", "note": "", "taskIds": []}]}
    bm._write_snapshot(bm.jobs)
    assert bm.quarantined_file is not None and bm.quarantined_file.is_file()
    assert bm.quarantined_file.read_bytes() == raw_corrupt
    bm_reloaded = bm_mod.BatchManager()
    assert "j1" in bm_reloaded.jobs and bm_reloaded.load_error is None


def test_history_snapshot_retains_active_and_waiting_tasks_past_100_limit(tmp_path, monkeypatch):
    import core.task_manager as tm_mod

    mgr = _isolated_manager(tmp_path, monkeypatch)
    active_ids = []
    for idx, st in enumerate([
        TaskStatus.DOWNLOADING,
        TaskStatus.PROCESSING,
        TaskStatus.PENDING,
        TaskStatus.WAITING_FOR_AUTH,
        TaskStatus.WAITING_FOR_AUTH,
        TaskStatus.DOWNLOADING,
    ]):
        tid = f"act_{idx}"
        active_ids.append(tid)
        mgr.tasks[tid] = DownloadTask(
            id=tid,
            url=f"https://example.test/{tid}",
            title=tid,
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=st,
        )

    for idx in range(108):
        tid = f"fin_{idx:03d}"
        mgr.tasks[tid] = DownloadTask(
            id=tid,
            url=f"https://example.test/{tid}",
            title=tid,
            downloadType=DownloadType.VIDEO_WITH_AUDIO,
            status=TaskStatus.COMPLETED if idx % 2 == 0 else TaskStatus.FAILED,
        )

    snapshot = mgr._history_snapshot()
    snap_ids = [item["id"] for item in snapshot]
    # 所有 6 条未结束与等待授权任务全部保留，最近 100 条已结束任务保留
    for aid in active_ids:
        assert aid in snap_ids
    assert len(snapshot) == len(active_ids) + 100
    assert "fin_000" not in snap_ids and "fin_007" not in snap_ids
    assert "fin_008" in snap_ids and "fin_107" in snap_ids

    # 验证落地与重启恢复语义：运行/排队项变为已中断，WAITING_FOR_AUTH 原样保留且不自动开跑
    mgr.flush_persisted_tasks_sync()
    reloaded = _isolated_manager(tmp_path, monkeypatch)
    reloaded._load_persisted_tasks()
    assert reloaded.tasks["act_0"].status == TaskStatus.CANCELLED
    assert reloaded.tasks["act_1"].status == TaskStatus.CANCELLED
    assert reloaded.tasks["act_2"].status == TaskStatus.CANCELLED
    assert reloaded.tasks["act_3"].status == TaskStatus.WAITING_FOR_AUTH
    assert not reloaded.running_tasks and not reloaded._download_workers
