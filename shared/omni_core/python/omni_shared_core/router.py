"""统一核心路由与熔断器（CoreRouter）：协调内置解析器与三层插件并强制错误边界。"""

from __future__ import annotations

import time
from typing import Any, Callable, Optional

from .errors import code as error_code, is_fallback_eligible
from .specs import SpecStore


class CircuitBreaker:
    """基于共享 policies.json 的短时熔断器。"""

    def __init__(self, spec_store: SpecStore):
        self.spec_store = spec_store
        self._failures: dict[tuple[str, str], list[float]] = {}
        self._open_until: dict[tuple[str, str], float] = {}

    def _limits(self) -> tuple[float, int, float]:
        router = (self.spec_store.get_spec("policies") or {}).get("router") or {}
        window = float(router.get("breakerWindowSec", 600))
        threshold = int(router.get("breakerThreshold", 3))
        open_sec = float(router.get("breakerOpenSec", 900))
        return window, threshold, open_sec

    def reset(self) -> None:
        self._failures.clear()
        self._open_until.clear()

    def is_open(self, site: str, resolver_id: str, now: Optional[float] = None) -> bool:
        key = (str(site or ""), str(resolver_id or ""))
        until = self._open_until.get(key)
        if until is None:
            return False
        stamp = time.monotonic() if now is None else now
        if stamp >= until:
            self._open_until.pop(key, None)
            self._failures.pop(key, None)
            return False
        return True

    def record_failure(self, site: str, resolver_id: str, now: Optional[float] = None) -> None:
        window_sec, threshold, open_sec = self._limits()
        key = (str(site or ""), str(resolver_id or ""))
        stamp = time.monotonic() if now is None else now
        history = [t for t in self._failures.get(key, []) if stamp - t <= window_sec]
        history.append(stamp)
        self._failures[key] = history
        if len(history) >= threshold:
            self._open_until[key] = stamp + open_sec

    def record_success(self, site: str, resolver_id: str) -> None:
        key = (str(site or ""), str(resolver_id or ""))
        self._failures.pop(key, None)
        self._open_until.pop(key, None)

    def snapshot(self) -> list[dict[str, Any]]:
        now = time.monotonic()
        active = []
        for (site, resolver_id), until in list(self._open_until.items()):
            if until > now:
                active.append({
                    "site": site,
                    "resolver": resolver_id,
                    "remainingSec": round(until - now, 1),
                })
        return active


def fallback_allowed(exc: BaseException, spec_store: SpecStore) -> bool:
    catalog = spec_store.get_spec("error_catalog")
    return is_fallback_eligible(exc, catalog=catalog)


def classify_error(exc: BaseException, spec_store: SpecStore) -> str:
    catalog = spec_store.get_spec("error_catalog")
    return error_code(exc, catalog=catalog)
