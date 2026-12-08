"""Persist link preparation while using the existing download queue."""
import asyncio
import copy
import json
import re
import uuid
import time
from pathlib import Path
from core.config import CONFIG_FILE
from core.session_store import protect
from core.deferred_writer import DeferredSnapshotWriter


def links(text):
    if len(text) > 100_000:
        raise ValueError('每批链接文本最多 100000 字符')
    found = re.findall(r'https?://(?:(?!https?://)[^\s<>"])+|\bBV[A-Za-z0-9]{10}\b', text, re.I)
    result = list(dict.fromkeys(value.rstrip("。），！；,;)]}'】”’」』、") for value in found))
    if not result or len(result) > 100:
        raise ValueError('请添加 1 至 100 条链接')
    return result


class BatchManager:
    def __init__(self):
        self.path = CONFIG_FILE.parent / 'batches.bin'
        self.jobs = {}
        self.workers = {}
        self._retiring_workers = set()
        self.load_error = None
        self.quarantined_file = None
        self._preserve_corrupt_source = False
        self._writer = DeferredSnapshotWriter(self._write_snapshot)
        self._load_persisted_jobs()

    def _load_persisted_jobs(self):
        if not self.path.exists():
            return
        try:
            raw = self.path.read_bytes()
            decrypted = protect(raw, decrypt=True)
            parsed = json.loads(decrypted)
        except Exception as exc:
            self.load_error = f'批次存档解密或解析失败（{type(exc).__name__}: {exc}），已保留原文件供恢复'
            self._preserve_corrupt_source = True
            self.jobs = {}
            print(f'[BatchManager] {self.load_error}')
            return

        if not isinstance(parsed, dict):
            self.load_error = f'批次存档根节点结构异常（期望 dict，实际 {type(parsed).__name__}），已保留原文件供恢复'
            self._preserve_corrupt_source = True
            self.jobs = {}
            print(f'[BatchManager] {self.load_error}')
            return

        valid_jobs = {}
        invalid_job_ids = []
        for job_id, job in parsed.items():
            if not isinstance(job_id, str) or not isinstance(job, dict) or not isinstance(job.get('items'), list):
                invalid_job_ids.append(str(job_id))
                continue
            valid_items = []
            bad_item = False
            for row in job['items']:
                if not isinstance(row, dict) or not isinstance(row.get('url'), str) or not isinstance(row.get('status'), str):
                    bad_item = True
                    continue
                if row['status'] in ('PENDING', 'RESOLVING'):
                    row.update(status='CANCELLED', note='服务重启，请重试未提交的链接')
                valid_items.append(row)
            if bad_item and not valid_items:
                invalid_job_ids.append(job_id)
                continue
            if bad_item:
                job = dict(job)
                job['items'] = valid_items
                invalid_job_ids.append(job_id)
            valid_jobs[job_id] = job

        self.jobs = valid_jobs
        if invalid_job_ids:
            self.load_error = f'批次存档包含结构异常条目（{", ".join(invalid_job_ids[:5])}），已隔离坏数据并保留原档供恢复'
            self._preserve_corrupt_source = True
            print(f'[BatchManager] {self.load_error}')

    def get_diagnostics(self):
        return {
            'loadError': self.load_error,
            'quarantinedFile': str(self.quarantined_file) if self.quarantined_file else '',
            'corruptSourcePreserved': bool(self._preserve_corrupt_source),
        }

    def save(self):
        self._writer.request(lambda: copy.deepcopy(self.jobs))

    async def flush(self):
        await self._writer.flush()

    async def shutdown(self):
        workers = set(self.workers.values()) | self._retiring_workers
        for identifier in list(self.workers):
            self.cancel(identifier)
        if workers:
            await asyncio.gather(*workers, return_exceptions=True)
        await self.flush()

    def _backup_corrupt_source_locked(self):
        if not self._preserve_corrupt_source or not self.path.exists():
            self._preserve_corrupt_source = False
            return
        try:
            stamp = time.strftime('%Y%m%d-%H%M%S')
            candidate = self.path.with_name(f'{self.path.name}.corrupt.{stamp}.bak')
            suffix = 1
            while candidate.exists():
                candidate = self.path.with_name(f'{self.path.name}.corrupt.{stamp}.{suffix}.bak')
                suffix += 1
            import shutil
            shutil.copy2(self.path, candidate)
            self.quarantined_file = candidate
            self._preserve_corrupt_source = False
        except Exception as exc:
            print(f'[BatchManager] 保留损坏批次原档备份失败: {exc}')

    def _write_snapshot(self, snapshot):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._backup_corrupt_source_locked()
        temporary = self.path.with_suffix('.tmp')
        temporary.write_bytes(protect(json.dumps(snapshot, ensure_ascii=False).encode()))
        temporary.replace(self.path)

    def create(self, text, options, enqueue):
        urls = links(text)
        if sum(key in self.workers for key in self.jobs) >= 4:
            raise ValueError('最多同时处理 4 个批次')
        if len(self.jobs) >= 20:
            retired = next((key for key in self.jobs if key not in self.workers), None)
            if retired is None:
                raise ValueError('请等待已有批次完成')
            self.jobs.pop(retired)
        job = {'id': uuid.uuid4().hex, 'options': options, 'items': [
            {'id': uuid.uuid4().hex, 'url': url, 'status': 'PENDING', 'note': '', 'taskIds': []} for url in urls]}
        self.jobs[job['id']] = job
        self.save()
        self.run(job['id'], enqueue)
        return job

    def run(self, identifier, enqueue):
        if identifier in self.workers:
            return
        job = self.jobs[identifier]
        for row in job['items']:
            if row['status'] in ('FAILED', 'CANCELLED'):
                row.update(status='PENDING', note='')

        async def work():
            try:
                for row in job['items']:
                    if identifier not in self.jobs:
                        return
                    if row['status'] != 'PENDING':
                        continue
                    row.update(status='RESOLVING', note='正在解析')
                    self.save()
                    try:
                        row['taskIds'] = await asyncio.wait_for(enqueue(row, job['options']), timeout=150)
                        if identifier not in self.jobs:
                            return
                        override_status = row.pop('_rule_status', None)
                        override_note = row.pop('_rule_note', None)
                        row.update(
                            status=override_status or 'QUEUED',
                            note=override_note or '已加入下载队列',
                        )
                    except asyncio.CancelledError:
                        row.pop('_rule_status', None)
                        row.pop('_rule_note', None)
                        if identifier in self.jobs:
                            row.update(status='CANCELLED', note='已停止添加下载')
                        raise
                    except Exception as error:
                        row.pop('_rule_status', None)
                        row.pop('_rule_note', None)
                        if identifier in self.jobs:
                            from engine.media_errors import sanitize
                            row.update(status='FAILED', note=sanitize(getattr(error, 'detail', str(error)))[:400])
                    finally:
                        if identifier in self.jobs:
                            self.save()
            finally:
                if identifier in self.jobs:
                    self.save()
                try:
                    await self.flush()
                finally:
                    self.workers.pop(identifier, None)

        self.workers[identifier] = asyncio.create_task(work())

    def cancel(self, identifier):
        job = self.jobs.get(identifier)
        if job is None:
            return
        for row in job['items']:
            if row['status'] == 'PENDING':
                row.update(status='CANCELLED', note='已停止添加下载')
        worker = self.workers.get(identifier)
        if worker:
            worker.cancel()
        self.save()

    def delete(self, identifier: str) -> bool:
        """删除单条批量解析历史记录；若该批次仍在解析中，安全取消其工作协程"""
        if identifier not in self.jobs:
            return False
        worker = self.workers.pop(identifier, None)
        if worker:
            self._retiring_workers.add(worker)
            worker.add_done_callback(self._retiring_workers.discard)
            worker.cancel()
        self.jobs.pop(identifier, None)
        self.save()
        return True

    def clear(self, clear_all: bool = True) -> int:
        """清空批量解析历史记录；若 clear_all 为 True，同时停止进行中的解析协程"""
        if clear_all:
            for identifier in list(self.workers.keys()):
                worker = self.workers.pop(identifier, None)
                if worker:
                    self._retiring_workers.add(worker)
                    worker.add_done_callback(self._retiring_workers.discard)
                    worker.cancel()
            cleared = len(self.jobs)
            self.jobs.clear()
        else:
            to_remove = [key for key in self.jobs if key not in self.workers]
            cleared = len(to_remove)
            for key in to_remove:
                self.jobs.pop(key, None)
        self.save()
        return cleared
