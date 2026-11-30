"""Coalesced immutable snapshots with one ordered atomic writer per store."""
from __future__ import annotations

import asyncio
import logging
import threading
from collections.abc import Callable
from typing import Any


class DeferredSnapshotWriter:
    """Loop callers defer copying and I/O; synchronous callers remain durable.

    A failed write stays dirty. Background errors are logged and flush retries
    them, propagating persistent failures to the graceful shutdown caller.
    """

    def __init__(self, write: Callable[[Any], None], delay: float = 0.05):
        self._write = write
        self._delay = delay
        self._version = 0
        self._written = 0
        self._snapshot = None
        self._timer = None
        self._task = None
        self._loop = None
        self._io_lock = threading.Lock()
        self.last_error = None

    def request(self, snapshot: Callable[[], Any], *, immediate=False):
        self._version += 1
        self._snapshot = snapshot
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            self.flush_sync()
            return
        if self._loop is not loop:
            if self._timer is not None:
                self._timer.cancel()
                self._timer = None
            self._loop = loop
        if self._timer is None and (self._task is None or self._task.done()):
            self._timer = loop.call_later(0 if immediate else self._delay, self._start)

    def _start(self):
        self._timer = None
        self._task = asyncio.create_task(self._run())
        self._task.add_done_callback(self._observe)

    def _observe(self, task):
        if not task.cancelled() and task.exception() is not None:
            error = self.last_error = task.exception()
            logging.getLogger(__name__).error(
                "Deferred persistence failed; state remains dirty",
                exc_info=(type(error), error, error.__traceback__))

    def _write_version(self, version, snapshot):
        with self._io_lock:
            if version <= self._written:
                return
            self._write(snapshot)
            self._written = version

    async def _run(self):
        while self._written < self._version:
            version = self._version
            snapshot = self._snapshot()
            await asyncio.to_thread(self._write_version, version, snapshot)
        self.last_error = None

    def flush_sync(self):
        if self._timer is not None:
            self._timer.cancel()
            self._timer = None
        if self._written < self._version:
            self._write_version(self._version, self._snapshot())
        self.last_error = None

    async def flush(self):
        if self._timer is not None:
            self._timer.cancel()
            self._timer = None
        # Shield the writer: cancellation of a waiter must not abandon a disk
        # write while a second flush starts a competing write to the same .tmp.
        task = self._task
        if task is not None and not task.done():
            try:
                await asyncio.shield(task)
            except Exception:
                pass  # Retry the still-dirty latest snapshot below.
        if self._written < self._version:
            self._task = asyncio.create_task(self._run())
            self._task.add_done_callback(self._observe)
            await asyncio.shield(self._task)
