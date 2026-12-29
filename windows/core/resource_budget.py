"""Admission limits for the local core. Existing transfers always finish their current stage."""
import asyncio
import ctypes
import json
import os
import threading
import time
from contextlib import asynccontextmanager, contextmanager
from pathlib import Path


def limits():
    owner = os.getenv("OMNI_BUDGET_OWNER")
    directory = os.getenv("OMNI_STATE_DIR")
    if owner and directory:
        try:
            raw = json.loads((Path(directory) / "resource-budget.json").read_bytes())
            if str(raw["owner"]) == owner:
                return max(1, min(8, int(raw["parse"]))), max(1, min(4, int(raw["ffmpeg"])))
        except (OSError, KeyError, TypeError, ValueError, OverflowError):
            pass
    return 3, 2


class Admission:
    """FFmpeg also runs on temporary asyncio loops inside synchronous download workers."""

    def __init__(self, index):
        self.index = index
        self._lock = threading.Lock()
        self.active = 0

    def _try_enter(self):
        limit = limits()[self.index]
        with self._lock:
            if self.active >= limit:
                return False
            self.active += 1
            return True

    def _leave(self):
        with self._lock:
            self.active -= 1

    @asynccontextmanager
    async def slot(self, cancelled=None):
        while True:
            if cancelled is not None and cancelled.is_set():
                raise asyncio.CancelledError
            if self._try_enter():
                break
            await asyncio.sleep(0.2)
        try:
            yield
        finally:
            self._leave()

    @contextmanager
    def sync_slot(self):
        while not self._try_enter():
            time.sleep(0.2)
        try:
            yield
        finally:
            self._leave()


parsers = Admission(0)
transcoders = Admission(1)


def below_normal(func, *args):
    if os.name != "nt":
        return func(*args)
    api = ctypes.windll.kernel32
    handle = api.GetCurrentThread()
    previous = api.GetThreadPriority(handle)
    if previous == 0x7fffffff or previous < 0 or not api.SetThreadPriority(handle, -1):
        return func(*args)
    try:
        return func(*args)
    finally:
        api.SetThreadPriority(handle, previous)
