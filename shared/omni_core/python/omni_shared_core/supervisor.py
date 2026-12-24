"""OmniCore V2 ExtensionSupervisor：扩展执行治理、有界资源租约、操作追踪、版本快照与 V2 事件环。

设计边界（Section 08）：
- 不取代现有 TaskManager，而是提供统一资源租约、期限/取消控制、幂等操作追踪与 V2 事件流；
- 严禁无界队列或无界历史；操作表默认上限 512，事件环默认上限 1000；
- 终态（COMPLETED / FAILED / CANCELLED）不可被后续异步回调覆盖。
"""

from __future__ import annotations

import copy
import hashlib
import secrets
import threading
import time
from collections import OrderedDict, deque
from typing import Any, Callable, Optional

from .errors import code as classify_code, numeric_code, sanitize
from .operations import OperationRecord, OperationState, make_event_envelope
from .security import CancelToken, ExecutionDeadline, PluginCancelledError


class ExecutionLease:
    """代表一次受全局并发预算约束的扩展执行租约，退出时确保归还。"""

    def __init__(self, lease_id: str, resource_class: str, release_fn: Callable[[str], None]):
        self.lease_id = lease_id
        self.resource_class = resource_class
        self._release_fn = release_fn
        self._released = False
        self._lock = threading.Lock()

    def release(self) -> None:
        with self._lock:
            if self._released:
                return
            self._released = True
        self._release_fn(self.lease_id)

    def __enter__(self) -> "ExecutionLease":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.release()


class ExtensionSupervisor:
    """统一协调扩展执行并发预算、操作生命周期、取消传播、运行任务版本快照与 V2 事件。"""

    def __init__(
        self,
        *,
        max_concurrent_ops: int = 4,
        max_operations: int = 512,
        max_events: int = 1000,
    ):
        self._max_concurrent = max(1, int(max_concurrent_ops))
        self._max_operations = max(32, int(max_operations))
        self._sem = threading.Semaphore(self._max_concurrent)
        self._lock = threading.RLock()
        self._active_leases: dict[str, dict[str, Any]] = {}
        self._operations: OrderedDict[str, OperationRecord] = OrderedDict()
        self._cancel_tokens: dict[str, CancelToken] = {}
        self._idempotency_index: dict[str, str] = {}
        self._events: deque[dict[str, Any]] = deque(maxlen=max(64, int(max_events)))
        self._event_seq = 0
        self._event_listeners: list[Callable[[dict[str, Any]], None]] = []
        self._active_snapshots: dict[str, dict[str, Any]] = {}  # task_or_op_id -> snapshot

    # --- 插件版本快照保护（运行中任务持有启动时的扩展快照） ---
    def capture_plugin_snapshot(self, plugin: dict[str, Any]) -> dict[str, Any]:
        script = str(plugin.get("script") or "")
        digest = str(plugin.get("sha256") or "") or (
            hashlib.sha256(script.encode("utf-8")).hexdigest() if script else ""
        )
        return {
            "pluginId": str(plugin.get("id") or ""),
            "version": str(plugin.get("version") or "1.0.0"),
            "sha256": digest,
            "trustLevel": str(plugin.get("trustLevel") or "unverified_local"),
        }

    def pin_snapshot(self, owner_id: str, snapshot: dict[str, Any]) -> None:
        with self._lock:
            self._active_snapshots[str(owner_id)] = copy.deepcopy(snapshot)

    def unpin_snapshot(self, owner_id: str) -> None:
        with self._lock:
            self._active_snapshots.pop(str(owner_id), None)

    def pinned_snapshots(self) -> list[dict[str, Any]]:
        with self._lock:
            return [copy.deepcopy(v) for v in self._active_snapshots.values()]

    # --- 有界并发租约 ---
    def acquire_lease(
        self,
        resource_class: str = "analyze",
        *,
        deadline: Optional[ExecutionDeadline] = None,
        cancel_token: Optional[CancelToken] = None,
    ) -> ExecutionLease:
        if cancel_token is not None:
            cancel_token.raise_if_cancelled()
        if deadline is not None:
            deadline.check(cancel_token, label=f"lease:{resource_class}")
        end_at = time.monotonic() + (deadline.remaining_sec() if deadline is not None else 15.0)
        acquired = False
        while True:
            if cancel_token is not None:
                cancel_token.raise_if_cancelled()
            if deadline is not None:
                deadline.check(cancel_token, label=f"lease:{resource_class}")
            rem = end_at - time.monotonic()
            if rem <= 0:
                break
            if self._sem.acquire(timeout=min(0.1, rem)):
                acquired = True
                break
        if not acquired:
            raise TimeoutError(f"[PLUGIN_ERROR] 扩展执行并发队列繁忙，未能获取 {resource_class} 资源租约")
        if cancel_token is not None and cancel_token.is_cancelled:
            self._sem.release()
            cancel_token.raise_if_cancelled()
        lease_id = "lease_" + secrets.token_hex(6)
        with self._lock:
            self._active_leases[lease_id] = {
                "leaseId": lease_id,
                "resourceClass": resource_class,
                "acquiredAtMs": int(time.time() * 1000),
            }
        return ExecutionLease(lease_id, resource_class, self._release_lease)

    def _release_lease(self, lease_id: str) -> None:
        with self._lock:
            removed = self._active_leases.pop(lease_id, None)
        if removed is not None:
            self._sem.release()

    # --- 事件发布与断线重连回放 ---
    def emit_event(
        self,
        event_type: str,
        payload: dict[str, Any],
        *,
        operation_id: Optional[str] = None,
        task_id: Optional[str] = None,
        terminal: bool = False,
    ) -> dict[str, Any]:
        with self._lock:
            self._event_seq += 1
            ev = make_event_envelope(
                sequence=self._event_seq,
                event_type=event_type,
                payload=payload,
                operation_id=operation_id,
                task_id=task_id,
                terminal=terminal,
            )
            self._events.append(ev)
            listeners = list(self._event_listeners)
        for fn in listeners:
            try:
                fn(ev)
            except Exception:
                pass
        return ev

    def add_event_listener(self, fn: Callable[[dict[str, Any]], None]) -> Callable[[], None]:
        with self._lock:
            self._event_listeners.append(fn)

        def _remove() -> None:
            with self._lock:
                try:
                    self._event_listeners.remove(fn)
                except ValueError:
                    pass

        return _remove

    def events_since(self, last_sequence: int = 0) -> list[dict[str, Any]]:
        with self._lock:
            return [copy.deepcopy(e) for e in self._events if int(e.get("sequence", 0)) > int(last_sequence)]

    # --- 统一操作生命周期管理 ---
    def create_operation(
        self,
        *,
        capability: str,
        deadline_ms: int = 15000,
        parent_operation_id: Optional[str] = None,
        task_id: Optional[str] = None,
        provider_id: Optional[str] = None,
        plugin_version_snapshot: Optional[dict[str, Any]] = None,
        idempotency_key: Optional[str] = None,
    ) -> tuple[OperationRecord, CancelToken, bool]:
        """创建操作（支持幂等去重）；返回 (record, cancel_token, reused)。"""
        with self._lock:
            if idempotency_key:
                existing_id = self._idempotency_index.get(idempotency_key)
                if existing_id and existing_id in self._operations:
                    rec = self._operations[existing_id]
                    tok = self._cancel_tokens.get(existing_id) or CancelToken()
                    return rec, tok, True

            op_id = "op_" + secrets.token_hex(8)
            rec = OperationRecord(
                operation_id=op_id,
                capability=capability,
                state=OperationState.QUEUED,
                parent_operation_id=parent_operation_id,
                task_id=task_id,
                provider_id=provider_id,
                plugin_version_snapshot=copy.deepcopy(plugin_version_snapshot),
                deadline_ms=max(100, int(deadline_ms)),
                idempotency_key=idempotency_key,
            )
            tok = CancelToken()
            self._operations[op_id] = rec
            self._cancel_tokens[op_id] = tok
            if idempotency_key:
                self._idempotency_index[idempotency_key] = op_id
            if parent_operation_id and parent_operation_id in self._operations:
                self._operations[parent_operation_id].child_operation_ids.append(op_id)
            if plugin_version_snapshot:
                self._active_snapshots[op_id] = copy.deepcopy(plugin_version_snapshot)

            while len(self._operations) > self._max_operations:
                # 优先淘汰最旧的已终态操作，禁止在存在终态记录时误淘汰正在运行的操作及其取消令牌/快照
                victim_id = next(
                    (oid for oid, orec in self._operations.items() if orec.state.is_terminal),
                    None,
                )
                if victim_id is not None:
                    old_id = victim_id
                    old_rec = self._operations.pop(victim_id)
                else:
                    old_id, old_rec = self._operations.popitem(last=False)
                self._cancel_tokens.pop(old_id, None)
                self._active_snapshots.pop(old_id, None)
                if old_rec.idempotency_key:
                    self._idempotency_index.pop(old_rec.idempotency_key, None)

            init_snapshot = rec.to_dict()

        self.emit_event("operation_state", init_snapshot, operation_id=op_id, task_id=task_id, terminal=False)
        return rec, tok, False

    def execute_existing_operation(
        self,
        operation_id: str,
        fn: Callable[[CancelToken, ExecutionDeadline], Any],
        *,
        resource_class: str = "analyze",
        error_catalog: Optional[dict[str, Any]] = None,
    ) -> Optional[OperationRecord]:
        """在锁保护下执行已创建的操作，统一处理 PREPARING/RUNNING/COMPLETED/FAILED/CANCELLED 状态转换与快照释放。"""
        with self._lock:
            rec = self._operations.get(operation_id)
            token = self._cancel_tokens.get(operation_id)
            if rec is None:
                return None
            if token is None:
                token = CancelToken()
                self._cancel_tokens[operation_id] = token
            task_id = rec.task_id
            deadline_ms = rec.deadline_ms

        deadline = ExecutionDeadline(deadline_ms)
        lease: Optional[ExecutionLease] = None
        try:
            with self._lock:
                if not rec.transition(OperationState.PREPARING, progress=5.0):
                    return rec
                prep_snapshot = rec.to_dict()
            self.emit_event("operation_state", prep_snapshot, operation_id=rec.operation_id, task_id=task_id)

            lease = self.acquire_lease(resource_class, deadline=deadline, cancel_token=token)
            with self._lock:
                rec.lease_id = lease.lease_id
                if not rec.transition(OperationState.RUNNING, progress=15.0):
                    raise PluginCancelledError(f"[CANCELLED] {token.reason}")
                run_snapshot = rec.to_dict()
            self.emit_event("operation_state", run_snapshot, operation_id=rec.operation_id, task_id=task_id)

            out = fn(token, deadline)
            token.raise_if_cancelled()

            result_obj = out if isinstance(out, dict) else {"value": out}
            with self._lock:
                changed = rec.transition(OperationState.COMPLETED, progress=100.0, result=result_obj)
                done_snapshot = rec.to_dict()
            if changed:
                self.emit_event(
                    "operation_state",
                    done_snapshot,
                    operation_id=rec.operation_id,
                    task_id=task_id,
                    terminal=True,
                )
            return rec
        except PluginCancelledError as exc:
            with self._lock:
                changed = rec.transition(
                    OperationState.CANCELLED,
                    error_code="CANCELLED",
                    numeric_code=numeric_code("CANCELLED", catalog=error_catalog),
                    error_message=sanitize(exc),
                )
                cancel_snapshot = rec.to_dict()
            if changed:
                self.emit_event(
                    "operation_state",
                    cancel_snapshot,
                    operation_id=rec.operation_id,
                    task_id=task_id,
                    terminal=True,
                )
            return rec
        except Exception as exc:
            err_code = classify_code(exc, catalog=error_catalog)
            target_state = (
                OperationState.CANCELLED
                if err_code == "CANCELLED" or token.is_cancelled
                else OperationState.FAILED
            )
            with self._lock:
                changed = rec.transition(
                    target_state,
                    error_code="CANCELLED" if target_state == OperationState.CANCELLED else err_code,
                    numeric_code=numeric_code(
                        "CANCELLED" if target_state == OperationState.CANCELLED else err_code,
                        catalog=error_catalog,
                    ),
                    error_message=sanitize(exc),
                )
                fail_snapshot = rec.to_dict()
            if changed:
                self.emit_event(
                    "operation_state",
                    fail_snapshot,
                    operation_id=rec.operation_id,
                    task_id=task_id,
                    terminal=True,
                )
            return rec
        finally:
            if lease is not None:
                lease.release()
            self.unpin_snapshot(rec.operation_id)

    def run_tracked(
        self,
        *,
        capability: str,
        fn: Callable[[CancelToken, ExecutionDeadline], Any],
        deadline_ms: int = 15000,
        resource_class: str = "analyze",
        provider_id: Optional[str] = None,
        plugin_version_snapshot: Optional[dict[str, Any]] = None,
        task_id: Optional[str] = None,
        idempotency_key: Optional[str] = None,
        error_catalog: Optional[dict[str, Any]] = None,
    ) -> OperationRecord:
        """同步执行受监控的扩展操作，完整管理租约、期限、取消与终态事件。"""
        rec, _token, reused = self.create_operation(
            capability=capability,
            deadline_ms=deadline_ms,
            provider_id=provider_id,
            plugin_version_snapshot=plugin_version_snapshot,
            task_id=task_id,
            idempotency_key=idempotency_key,
        )
        if reused:
            return rec
        executed = self.execute_existing_operation(
            rec.operation_id,
            fn,
            resource_class=resource_class,
            error_catalog=error_catalog,
        )
        return executed if executed is not None else rec

    def get_operation(self, operation_id: str) -> Optional[dict[str, Any]]:
        with self._lock:
            rec = self._operations.get(operation_id)
            return rec.to_dict() if rec is not None else None

    def list_operations(self, *, limit: int = 50) -> list[dict[str, Any]]:
        with self._lock:
            items = list(self._operations.values())[-max(1, min(200, int(limit))):]
            items.reverse()
            return [r.to_dict() for r in items]

    def cancel_operation(self, operation_id: str, *, reason: str = "用户取消") -> Optional[dict[str, Any]]:
        """幂等取消操作：立即触发 CancelToken 并锁定终态 CANCELLED，禁止异步回调覆盖。"""
        with self._lock:
            rec = self._operations.get(operation_id)
            if rec is None:
                return None
            tok = self._cancel_tokens.get(operation_id)
            changed = rec.transition(
                OperationState.CANCELLED,
                error_code="CANCELLED",
                numeric_code=2006,
                error_message=reason,
            )
            snapshot = rec.to_dict()
            task_id = rec.task_id
        if tok is not None:
            tok.cancel(reason)
        if changed:
            self.emit_event(
                "operation_state",
                snapshot,
                operation_id=operation_id,
                task_id=task_id,
                terminal=True,
            )
        return snapshot

    def cancel_all(self, *, reason: str = "服务正在关闭") -> int:
        with self._lock:
            ids = [oid for oid, rec in self._operations.items() if not rec.state.is_terminal]
        for oid in ids:
            self.cancel_operation(oid, reason=reason)
        return len(ids)

    def status(self) -> dict[str, Any]:
        with self._lock:
            active_ops = sum(1 for r in self._operations.values() if not r.state.is_terminal)
            return {
                "maxConcurrentOps": self._max_concurrent,
                "activeLeases": len(self._active_leases),
                "leases": list(self._active_leases.values()),
                "trackedOperations": len(self._operations),
                "activeOperations": active_ops,
                "pinnedSnapshots": len(self._active_snapshots),
                "latestEventSequence": self._event_seq,
            }
