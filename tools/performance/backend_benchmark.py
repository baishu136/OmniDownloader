"""Identical production-method benchmark for isolated baseline/optimized roots.

No network, real Windows DPAPI + atomic writes, fresh temporary state per run.
Total latency includes worker completion and final graceful persistence drain.
"""
import argparse
import asyncio
import json
import os
from pathlib import Path
import platform
import statistics
import sys
import tempfile
import threading
import time

parser = argparse.ArgumentParser()
parser.add_argument('--root', type=Path, required=True)
parser.add_argument('--output', type=Path, required=True)
parser.add_argument('--repetitions', type=int, default=5)
args = parser.parse_args()
os.environ['OMNI_STATE_DIR'] = tempfile.mkdtemp(prefix='omni-perf-bootstrap-')
os.environ['OMNI_AUTOMATIC_BROWSER'] = 'off'
sys.path.insert(0, str(args.root.resolve() / 'windows'))

import core.batch_manager as batch_module
import core.config as config_module
import core.task_manager as task_module
from core.models import DownloadTask, DownloadType, TaskStatus
from core.rules.store import RuleStore
from core.session_store import protect


def fixture_record(key):
    return dict(key=key, platform='fixture', mediaId=key, episodeId='',
        downloadType='VIDEO_WITH_AUDIO', qualityStrategy='best', outputFormat='mp4',
        title='Fixture title ' + key, url='https://example.test/' + key,
        taskId=key, localFilePath='', status='QUEUED', createdAt=1, updatedAt=1)


async def persisted_workload(populated):
    with tempfile.TemporaryDirectory(prefix='omni-perf-state-') as directory:
        state = Path(directory)
        batch_module.CONFIG_FILE = config_module.CONFIG_FILE = state / 'config.json'
        task_module.TASKS_STORAGE_FILE = state / 'tasks.bin'
        store = RuleStore()
        store._ensure_loaded()
        if populated:
            store._dedup_index = {f'history-{i}': fixture_record(f'history-{i}') for i in range(4900)}
            store._atomic_write_json(state / 'rule_dedup_index.json', store._dedup_index)
        manager = batch_module.BatchManager()
        if populated:
            manager.jobs = {f'batch-{j}': {'id': f'batch-{j}', 'options': {}, 'items': [
                {'id': f'{j}-{i}', 'url': f'https://example.test/history/{j}/{i}',
                 'status': 'QUEUED', 'note': 'fixture', 'taskIds': [f'history-{j}-{i}']}
                for i in range(100)]} for j in range(19)}
        manager.save()
        if hasattr(manager, 'flush'):
            await manager.flush()

        write_counts = {'batches': 0, 'dedup': 0}
        # Instrument the atomic write boundaries without replacing any I/O.
        original_replace = Path.replace
        def counted_replace(path, target):
            if Path(target) == manager.path:
                write_counts['batches'] += 1
            elif Path(target) == state / 'rule_dedup_index.json':
                write_counts['dedup'] += 1
            return original_replace(path, target)
        Path.replace = counted_replace
        heartbeat_late = []
        loop = asyncio.get_running_loop()
        stop_heartbeat = threading.Event()
        ready_heartbeat = threading.Event()
        def observed(posted):
            heartbeat_late.append((time.perf_counter() - posted) * 1000)
        def heartbeat():
            ready_heartbeat.set()
            while not stop_heartbeat.wait(.002):
                loop.call_soon_threadsafe(observed, time.perf_counter())
        heartbeat_thread = threading.Thread(target=heartbeat, daemon=True)
        heartbeat_thread.start()
        await asyncio.to_thread(ready_heartbeat.wait)
        async def enqueue(row, options):
            key = row['url'].rsplit('/', 1)[-1]
            store.record_dedup_entry(key, platform='fixture', media_id=key, episode_id='',
                download_type='VIDEO_WITH_AUDIO', quality_strategy='best', output_format='mp4',
                title='Fixture title ' + key, url=row['url'], task_id=key)
            assert store.check_duplicate(key, {key})['taskId'] == key
            await asyncio.sleep(0)
            return [key]
        started = time.perf_counter()
        try:
            job = manager.create('\n'.join(f'https://example.test/new-{i}' for i in range(100)), {}, enqueue)
            await manager.workers[job['id']]
            work_done = time.perf_counter()
            if hasattr(manager, 'shutdown'):
                await manager.shutdown()
            if hasattr(store, 'flush'):
                await store.flush()
            ended = time.perf_counter()
            # Let the heartbeat observe the last blocking operation as well.
            await asyncio.sleep(.005)
        finally:
            stop_heartbeat.set()
            await asyncio.to_thread(heartbeat_thread.join)
            Path.replace = original_replace
        restored = batch_module.BatchManager()
        assert restored.jobs[job['id']] == job
        assert all(row['status'] == 'QUEUED' for row in job['items'])
        persisted = json.loads((state / 'rule_dedup_index.json').read_text('utf-8'))
        assert all(f'new-{i}' in persisted for i in range(100))
        assert len(persisted) == (5000 if populated else 100)
        encrypted = manager.path.read_bytes()
        assert b'https://' not in encrypted
        assert json.loads(protect(encrypted, decrypt=True)) == manager.jobs
        return {'elapsed_ms': (ended-started)*1000,
                'worker_completion_ms': (work_done-started)*1000,
                'graceful_flush_ms': (ended-work_done)*1000,
                'heartbeat_max_lateness_ms': max(heartbeat_late, default=0),
                'heartbeat_p95_lateness_ms': sorted(heartbeat_late)[int(.95*(len(heartbeat_late)-1))] if heartbeat_late else 0,
                'heartbeat_samples': len(heartbeat_late), 'writes': write_counts,
                'verified_dedup_records': len(persisted), 'verified_batch_rows': 100}


async def slow_listener(action):
    manager = task_module.TaskManager()
    manager.tasks.clear()
    manager.cancel_events.clear()
    manager.listeners.clear()
    task = DownloadTask(id='fixture', url='https://example.test/1', title='fixture',
        downloadType=DownloadType.VIDEO_WITH_AUDIO, status=TaskStatus.COMPLETED)
    manager.tasks[task.id] = task
    slow = await manager.register_listener()
    healthy = await manager.register_listener()
    for i in range(slow.maxsize):
        slow.put_nowait({'type': 'task_update', 'task': {'id': str(i), 'status': 'COMPLETED'}})
    started = time.perf_counter()
    timed_out = False
    try:
        operation = manager.delete_task(task.id) if action == 'delete' else manager.clear_all_tasks(False)
        await asyncio.wait_for(operation, .2)
    except asyncio.TimeoutError:
        timed_out = True
    elapsed = (time.perf_counter()-started)*1000
    events = [slow.get_nowait() for _ in range(slow.qsize())]
    healthy_events = [healthy.get_nowait() for _ in range(healthy.qsize())]
    manager.unregister_listener(slow)
    manager.unregister_listener(healthy)
    await manager._flush_persisted_tasks_async()
    assert not manager.tasks
    if not timed_out:
        assert healthy_events
        assert any(e['type'] == 'tasks_cleared' for e in events)
    return {'elapsed_ms': elapsed, 'timed_out': timed_out,
            'healthy_received': bool(healthy_events),
            'stalled_retained_resync': any(e['type'] == 'tasks_cleared' for e in events)}


async def main():
    result = {'root': str(args.root.resolve()), 'python': sys.version,
              'platform': platform.platform(), 'warmup_runs': 1,
              'measured_runs': args.repetitions, 'scenarios': {}}
    for name, populated in [('empty_history', False), ('populated_history', True)]:
        await persisted_workload(populated)
        runs = []
        for i in range(args.repetitions):
            run = await persisted_workload(populated)
            runs.append(run)
            print(name, i+1, json.dumps(run), flush=True)
        metrics = ('elapsed_ms', 'worker_completion_ms', 'graceful_flush_ms', 'heartbeat_max_lateness_ms', 'heartbeat_p95_lateness_ms')
        result['scenarios'][name] = {'runs': runs,
            'medians': {key: statistics.median(run[key] for run in runs) for key in metrics}}
    for action in ('delete', 'clear'):
        await slow_listener(action)
        runs = [await slow_listener(action) for _ in range(args.repetitions)]
        result['scenarios']['slow_sse_' + action] = {'runs': runs,
            'median_elapsed_ms': statistics.median(run['elapsed_ms'] for run in runs)}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2), encoding='utf-8')
    print('RESULT', args.output, flush=True)

asyncio.run(main())
