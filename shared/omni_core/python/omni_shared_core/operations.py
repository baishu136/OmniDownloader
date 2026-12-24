"""OmniCore V2 统一操作状态模型、旧任务状态映射、事件信封与能力发现清单。"""

from __future__ import annotations

import copy
import json
import secrets
import time
from dataclasses import dataclass, field
from enum import Enum
from pathlib import Path
from typing import Any, Optional

from . import find_omni_core_root
from .errors import sanitize


class OperationState(str, Enum):
    """OmniCore V2 内部统一操作生命周期状态。"""

    QUEUED = "QUEUED"
    PREPARING = "PREPARING"
    RUNNING = "RUNNING"
    PROCESSING = "PROCESSING"
    WAITING_FOR_AUTH = "WAITING_FOR_AUTH"
    COMPLETED = "COMPLETED"
    FAILED = "FAILED"
    CANCELLED = "CANCELLED"

    @property
    def is_terminal(self) -> bool:
        return self in (
            OperationState.COMPLETED,
            OperationState.FAILED,
            OperationState.CANCELLED,
        )


_OP_TO_LEGACY_TASK: dict[OperationState, str] = {
    OperationState.QUEUED: "PENDING",
    OperationState.PREPARING: "PENDING",
    OperationState.RUNNING: "DOWNLOADING",
    OperationState.PROCESSING: "PROCESSING",
    OperationState.WAITING_FOR_AUTH: "WAITING_FOR_AUTH",
    OperationState.COMPLETED: "COMPLETED",
    OperationState.FAILED: "FAILED",
    OperationState.CANCELLED: "CANCELLED",
}

_LEGACY_TASK_TO_OP: dict[str, OperationState] = {
    "PENDING": OperationState.QUEUED,
    "ANALYZING": OperationState.PREPARING,
    "DOWNLOADING": OperationState.RUNNING,
    "PROCESSING": OperationState.PROCESSING,
    "WAITING_FOR_AUTH": OperationState.WAITING_FOR_AUTH,
    "COMPLETED": OperationState.COMPLETED,
    "FAILED": OperationState.FAILED,
    "CANCELLED": OperationState.CANCELLED,
    "PAUSED": OperationState.QUEUED,
}


def operation_state_to_legacy_task_status(state: OperationState | str) -> str:
    st = state if isinstance(state, OperationState) else OperationState(str(state))
    return _OP_TO_LEGACY_TASK[st]


def legacy_task_status_to_operation_state(status: str) -> OperationState:
    return _LEGACY_TASK_TO_OP.get(str(status or "").upper(), OperationState.QUEUED)


@dataclass
class OperationRecord:
    operation_id: str
    capability: str
    state: OperationState = OperationState.QUEUED
    parent_operation_id: Optional[str] = None
    child_operation_ids: list[str] = field(default_factory=list)
    task_id: Optional[str] = None
    provider_id: Optional[str] = None
    plugin_version_snapshot: Optional[dict[str, Any]] = None
    deadline_ms: int = 15000
    lease_id: Optional[str] = None
    idempotency_key: Optional[str] = None
    progress: float = 0.0
    error_code: str = ""
    numeric_code: int = 0
    error_message: str = ""
    result: Optional[dict[str, Any]] = None
    created_at_ms: int = field(default_factory=lambda: int(time.time() * 1000))
    updated_at_ms: int = field(default_factory=lambda: int(time.time() * 1000))
    finished_at_ms: Optional[int] = None

    def transition(
        self,
        new_state: OperationState,
        *,
        progress: Optional[float] = None,
        error_code: str = "",
        numeric_code: int = 0,
        error_message: str = "",
        result: Optional[dict[str, Any]] = None,
    ) -> bool:
        """执行状态迁移；已终态（尤其是 CANCELLED）严禁被异步回调覆盖为 COMPLETED/RUNNING。"""
        if self.state.is_terminal:
            return False
        now_ms = int(time.time() * 1000)
        self.state = new_state
        self.updated_at_ms = now_ms
        if progress is not None:
            self.progress = max(0.0, min(100.0, float(progress)))
        if error_code:
            self.error_code = error_code
        if numeric_code:
            self.numeric_code = int(numeric_code)
        if error_message:
            self.error_message = sanitize(error_message)
        if result is not None:
            self.result = copy.deepcopy(result)
        if new_state.is_terminal:
            self.finished_at_ms = now_ms
            if new_state == OperationState.COMPLETED:
                self.progress = 100.0
        return True

    def to_dict(self) -> dict[str, Any]:
        return {
            "schemaVersion": 2,
            "operationId": self.operation_id,
            "parentOperationId": self.parent_operation_id,
            "childOperationIds": list(self.child_operation_ids),
            "taskId": self.task_id,
            "capability": self.capability,
            "providerId": self.provider_id,
            "pluginVersionSnapshot": copy.deepcopy(self.plugin_version_snapshot),
            "state": self.state.value,
            "legacyTaskStatus": operation_state_to_legacy_task_status(self.state),
            "deadlineMs": self.deadline_ms,
            "leaseId": self.lease_id,
            "idempotencyKey": self.idempotency_key,
            "progress": self.progress,
            "errorCode": self.error_code,
            "numericCode": self.numeric_code,
            "errorMessage": self.error_message,
            "result": copy.deepcopy(self.result),
            "createdAtMs": self.created_at_ms,
            "updatedAtMs": self.updated_at_ms,
            "finishedAtMs": self.finished_at_ms,
        }


def make_event_envelope(
    *,
    sequence: int,
    event_type: str,
    payload: dict[str, Any],
    operation_id: Optional[str] = None,
    task_id: Optional[str] = None,
    terminal: bool = False,
) -> dict[str, Any]:
    return {
        "schemaVersion": 2,
        "eventId": f"ev_{sequence}_{secrets.token_hex(4)}",
        "sequence": int(sequence),
        "type": event_type,
        "operationId": operation_id,
        "taskId": task_id,
        "terminal": bool(terminal),
        "timestampMs": int(time.time() * 1000),
        "payload": copy.deepcopy(payload),
    }


def load_capabilities_contract(core_root: Optional[Path] = None, *, target: str = "windows") -> dict[str, Any]:
    root = Path(core_root) if core_root else find_omni_core_root()
    path = root / "contracts" / "capabilities.schema.json"
    if not path.is_file():
        return {"schema": "omni-capabilities/v2", "protocolVersion": 2, "target": target, "capabilities": {}}
    data = json.loads(path.read_text("utf-8"))
    caps = data.get("capabilities") or {}
    filtered = {}
    for cap_name, meta in caps.items():
        if isinstance(meta, dict):
            entry = copy.deepcopy(meta)
            entry["supportedOnTarget"] = target in (entry.get("targets") or [])
            filtered[cap_name] = entry
    return {
        "schema": data.get("schema", "omni-capabilities/v2"),
        "protocolVersion": int(data.get("protocolVersion", 2)),
        "target": target,
        "capabilities": filtered,
    }
