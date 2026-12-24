"""OmniCore V2 统一安全原语：信任等级、最小权限、正则防回溯、执行期限与取消令牌。"""

from __future__ import annotations

import re
import threading
import time
from typing import Any, Callable, Optional

TRUST_LEVELS = (
    "trusted_builtin",
    "verified_official",
    "verified_third_party",
    "unverified_local",
    "blocked",
)

PLUGIN_PERMISSIONS = (
    "network",
    "network.domain",
    "session.request",
    "storage.read",
    "storage.write",
    "media.process",
    "browser.capture",
    "engine.invoke",
)

CODE_PLUGIN_KINDS = frozenset({"js", "python", "ytdlp"})
HIGH_PRIVILEGE_KINDS = frozenset({"python", "ytdlp"})

MAX_REGEX_LENGTH = 256
MAX_REGEX_QUANTIFIERS = 20
MAX_REGEX_GROUP_DEPTH = 8
MAX_REGEX_SCAN_CHARS = 512 * 1024


class PluginCancelledError(RuntimeError):
    """用户或宿主主动取消插件执行（绝不计入熔断器故障）。"""

    def __init__(self, message: str = "[CANCELLED] 插件执行已取消"):
        super().__init__(message if "[CANCELLED]" in message else f"[CANCELLED] {message}")


class PluginTimeoutError(RuntimeError):
    """插件超过分配的执行期限。"""

    def __init__(self, message: str = "[PLUGIN_ERROR] 插件执行超时"):
        super().__init__(message if "[PLUGIN_ERROR]" in message else f"[PLUGIN_ERROR] {message}")


class PermissionDeniedError(PermissionError, ValueError):
    """插件缺少所需权限或触碰安全策略边界（同时兼容 PermissionError 与旧版 ValueError 捕获）。"""

    def __init__(self, message: str = "[ACCESS_DENIED] 插件权限不足"):
        super().__init__(message if "[ACCESS_DENIED]" in message else f"[ACCESS_DENIED] {message}")


class CancelToken:
    """线程安全的取消令牌，支持注册即时中断回调（如关闭套接字、强杀子进程）。"""

    def __init__(self) -> None:
        self._event = threading.Event()
        self._lock = threading.Lock()
        self._reason = "用户取消"
        self._callbacks: list[Callable[[], None]] = []

    @property
    def is_cancelled(self) -> bool:
        return self._event.is_set()

    @property
    def reason(self) -> str:
        return self._reason

    def cancel(self, reason: str = "用户取消") -> None:
        callbacks: list[Callable[[], None]]
        with self._lock:
            if self._event.is_set():
                return
            self._reason = str(reason or "用户取消")
            self._event.set()
            callbacks = list(self._callbacks)
            self._callbacks.clear()
        for fn in callbacks:
            try:
                fn()
            except Exception:
                pass

    def register(self, callback: Callable[[], None]) -> Callable[[], None]:
        """注册取消回调并返回注销函数；若已取消则立即触发。"""
        run_now = False
        with self._lock:
            if self._event.is_set():
                run_now = True
            else:
                self._callbacks.append(callback)
        if run_now:
            try:
                callback()
            except Exception:
                pass
            return lambda: None

        def _unregister() -> None:
            with self._lock:
                try:
                    self._callbacks.remove(callback)
                except ValueError:
                    pass

        return _unregister

    def raise_if_cancelled(self) -> None:
        if self._event.is_set():
            raise PluginCancelledError(f"[CANCELLED] {self._reason}")


class ExecutionDeadline:
    """单调时钟驱动的统一执行期限，贯穿排队后执行、脚本计算、RPC 与网络请求。"""

    def __init__(self, timeout_ms: int, *, started_mono: Optional[float] = None):
        self.total_ms = max(100, int(timeout_ms))
        self.started_mono = time.monotonic() if started_mono is None else started_mono
        self.deadline_mono = self.started_mono + (self.total_ms / 1000.0)

    def remaining_sec(self) -> float:
        return max(0.0, self.deadline_mono - time.monotonic())

    def remaining_ms(self) -> int:
        return int(self.remaining_sec() * 1000)

    def expired(self) -> bool:
        return time.monotonic() >= self.deadline_mono

    def check(self, cancel_token: Optional[CancelToken] = None, *, label: str = "") -> float:
        if cancel_token is not None:
            cancel_token.raise_if_cancelled()
        rem = self.remaining_sec()
        if rem <= 0.0:
            suffix = f" ({label})" if label else ""
            raise PluginTimeoutError(f"[PLUGIN_ERROR] 插件执行超时{suffix} ({self.total_ms}ms)")
        return rem

    def child(self, max_ms: int) -> "ExecutionDeadline":
        """创建不超过父期限的子期限，防止多插件失败时耗时无限累积。"""
        now = time.monotonic()
        rem_ms = max(0, int((self.deadline_mono - now) * 1000))
        effective_ms = min(rem_ms, max(100, int(max_ms))) if rem_ms > 0 else 0
        child = ExecutionDeadline(max(100, effective_ms), started_mono=now)
        child.deadline_mono = min(self.deadline_mono, now + max(0.0, max_ms / 1000.0))
        child.total_ms = max(1, int((child.deadline_mono - now) * 1000))
        return child


def default_permissions_for_kind(kind: str, declarative: Optional[dict[str, Any]] = None) -> list[str]:
    """按最小权限原则为未声明 permissions 的 V1 清单推导默认权限（绝不默认授予 session.request）。"""
    k = str(kind or "").strip().lower()
    if k == "declarative":
        mode = str((declarative or {}).get("mode") or "direct_url").strip().lower()
        return [] if mode == "direct_url" else ["network"]
    if k == "js":
        return ["network"]
    if k == "webview_capture":
        return ["browser.capture"]
    if k in ("ytdlp", "python"):
        return ["engine.invoke", "network"]
    return []


def effective_permissions(plugin: dict[str, Any]) -> frozenset[str]:
    raw = plugin.get("permissions")
    if isinstance(raw, list) and raw:
        return frozenset(str(p).strip() for p in raw if str(p).strip() in PLUGIN_PERMISSIONS)
    if isinstance(raw, list) and "permissions" in plugin:
        # 清单显式声明空数组 []，遵循最小权限返回空集
        return frozenset()
    return frozenset(default_permissions_for_kind(str(plugin.get("kind") or ""), plugin.get("declarative")))


def normalize_allowed_domains(plugin: dict[str, Any]) -> tuple[str, ...]:
    raw = plugin.get("allowedDomains")
    if not isinstance(raw, list):
        return ()
    out: list[str] = []
    for item in raw:
        dom = str(item or "").strip().lower().strip(".")
        if dom and "/" not in dom and ":" not in dom and " " not in dom:
            out.append(dom)
    return tuple(dict.fromkeys(out))


def host_matches_domain(host: str, domain: str) -> bool:
    h = str(host or "").strip().lower().rstrip(".")
    d = str(domain or "").strip().lower().strip(".")
    if not h or not d:
        return False
    return h == d or h.endswith("." + d)


def assert_plugin_authorized(plugin: dict[str, Any]) -> None:
    """校验插件信任状态与授权门禁，阻止 blocked 或未授权代码插件运行。"""
    pid = str(plugin.get("id") or "unknown")
    trust = str(plugin.get("trustLevel") or "unverified_local").strip().lower()
    if trust == "blocked":
        raise PermissionDeniedError(f"[ACCESS_DENIED] 插件 {pid} 已被封禁 (blocked)")
    kind = str(plugin.get("kind") or "").strip().lower()
    if kind in CODE_PLUGIN_KINDS and plugin.get("authorized") is False:
        raise PermissionDeniedError(f"[ACCESS_DENIED] 代码插件 {pid} 未经用户授权，禁止执行")


def assert_safe_regex(pattern: str, *, field_name: str = "regex") -> str:
    """校验正则表达式语法与防灾难性回溯（ReDoS）结构约束。"""
    pat = str(pattern or "").strip()
    if not pat:
        return ""
    if len(pat) > MAX_REGEX_LENGTH:
        raise ValueError(f"[INVALID_INPUT] {field_name} 长度超过 {MAX_REGEX_LENGTH} 字符上限")

    # 静态扫描分组深度、量词总数及嵌套量词（如 (a+)+ / (.+)* / ([a-z]+){2,}）
    group_stack: list[dict[str, bool]] = []
    quantifier_count = 0
    in_char_class = False
    i = 0
    n = len(pat)
    last_closed_group_had_quant = False

    while i < n:
        ch = pat[i]
        if ch == "\\":
            if i + 1 < n and pat[i + 1].isdigit() and pat[i + 1] != "0":
                # 反向引用在重复组内可能引发指数级回溯
                if any(g["has_quant"] for g in group_stack):
                    raise ValueError(f"[INVALID_INPUT] {field_name} 不允许在量词分组内使用反向引用")
            i += 2
            last_closed_group_had_quant = False
            continue
        if in_char_class:
            if ch == "]":
                in_char_class = False
            i += 1
            continue
        if ch == "[":
            in_char_class = True
            last_closed_group_had_quant = False
            i += 1
            continue
        if ch == "(":
            if len(group_stack) >= MAX_REGEX_GROUP_DEPTH:
                raise ValueError(f"[INVALID_INPUT] {field_name} 分组嵌套超过 {MAX_REGEX_GROUP_DEPTH} 层上限")
            group_stack.append({"has_quant": False})
            last_closed_group_had_quant = False
            i += 1
            continue
        if ch == ")":
            if group_stack:
                popped = group_stack.pop()
                last_closed_group_had_quant = popped["has_quant"]
                if popped["has_quant"] and group_stack:
                    group_stack[-1]["has_quant"] = True
            else:
                last_closed_group_had_quant = False
            i += 1
            continue

        is_amplifying_quant = False
        step = 1
        if ch in ("+", "*"):
            is_amplifying_quant = True
            quantifier_count += 1
        elif ch == "{":
            close_idx = pat.find("}", i + 1)
            if close_idx != -1:
                inner = pat[i + 1 : close_idx]
                if re.fullmatch(r"\d+(?:,\d*)?", inner):
                    quantifier_count += 1
                    step = close_idx - i + 1
                    parts = inner.split(",")
                    upper = int(parts[1]) if len(parts) == 2 and parts[1] else (999 if len(parts) == 2 else int(parts[0]))
                    if upper >= 2:
                        is_amplifying_quant = True

        if quantifier_count > MAX_REGEX_QUANTIFIERS:
            raise ValueError(f"[INVALID_INPUT] {field_name} 量词数量超过 {MAX_REGEX_QUANTIFIERS} 上限")
        if is_amplifying_quant:
            if last_closed_group_had_quant:
                raise ValueError(f"[INVALID_INPUT] {field_name} 包含嵌套量词，存在正则回溯风险")
            if group_stack:
                group_stack[-1]["has_quant"] = True
            last_closed_group_had_quant = False
        elif ch != "?":
            last_closed_group_had_quant = False
        i += step

    try:
        re.compile(pat)
    except re.error as exc:
        raise ValueError(f"[INVALID_INPUT] {field_name} 正则无效: {exc}") from exc
    return pat
