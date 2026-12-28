"""安全命名表达式求值器（无 eval）。"""

from __future__ import annotations

import datetime
import hashlib
import re
from typing import Any, Callable, Dict, List, Optional, Tuple
from urllib.parse import urlsplit

MAX_DEPTH = 16
MAX_OUTPUT_CHARS = 512

CounterCallback = Callable[[str, int, int, int], str]

_EMOJI_RE = re.compile(
    "["
    "\U0001F300-\U0001FAFF"
    "\U00002600-\U000027BF"
    "\U0000FE0F"
    "\U0000200D"
    "]+",
    flags=re.UNICODE,
)


def render_safe_url_slug(url: str, max_len: int = 48) -> str:
    raw = (url or "").strip()
    if not raw:
        return ""
    try:
        parts = urlsplit(raw)
        host = (parts.hostname or "").lower().removeprefix("www.")
        path = re.sub(r"[^A-Za-z0-9_\-.]+", "_", (parts.path or "").strip("/"))
        path = re.sub(r"_+", "_", path).strip("_")
        if not host:
            return re.sub(r'[\\/:*?"<>|\s]+', "_", raw)[:max_len].strip("_")
        slug = f"{host}_{path}" if path else host
        return slug[:max_len].strip("._- ")
    except Exception:
        return re.sub(r'[\\/:*?"<>|\s]+', "_", raw)[:max_len].strip("._- ")


def format_date_tokens(fmt: str = "YYYY-MM-DD", now: Optional[datetime.datetime] = None) -> str:
    dt = now or datetime.datetime.now()
    out = fmt or "YYYY-MM-DD"
    return (
        out.replace("YYYY", f"{dt.year:04d}")
        .replace("MM", f"{dt.month:02d}")
        .replace("DD", f"{dt.day:02d}")
        .replace("HH", f"{dt.hour:02d}")
        .replace("mm", f"{dt.minute:02d}")
        .replace("ss", f"{dt.second:02d}")
    )


def _split_top_level_args(arg_str: str) -> List[str]:
    args: List[str] = []
    buf: List[str] = []
    depth = 0
    quote: Optional[str] = None
    escaped = False
    for ch in arg_str:
        if escaped:
            buf.append(ch)
            escaped = False
            continue
        if quote is not None:
            buf.append(ch)
            if ch == "\\":
                escaped = True
            elif ch == quote:
                quote = None
            continue
        if ch in ("'", '"'):
            quote = ch
            buf.append(ch)
        elif ch == "(":
            depth += 1
            buf.append(ch)
        elif ch == ")":
            depth = max(0, depth - 1)
            buf.append(ch)
        elif ch == "," and depth == 0:
            args.append("".join(buf).strip())
            buf = []
        else:
            buf.append(ch)
    if buf or args:
        tail = "".join(buf).strip()
        if tail or args:
            args.append(tail)
    return args


def _unquote(s: str) -> Optional[str]:
    if len(s) >= 2 and s[0] == s[-1] and s[0] in ("'", '"'):
        inner = s[1:-1]
        return inner.replace('\\"', '"').replace("\\'", "'").replace("\\\\", "\\")
    return None


def _to_int(val: Any, default: int = 0) -> int:
    try:
        return int(float(str(val).strip()))
    except Exception:
        return default


def _clean_segment_inline(text: str) -> str:
    cleaned = re.sub(r'[\\/:*?"<>|\x00-\x1f]', "_", text or "")
    return re.sub(r"\s+", " ", cleaned).strip()


def _eval_expr(
    expr: str,
    variables: Dict[str, Any],
    *,
    counter_cb: CounterCallback,
    default_scope: str,
    default_start: int,
    default_step: int,
    default_pad: int,
    default_date_fmt: str,
    now: datetime.datetime,
    depth: int = 0,
) -> str:
    if depth > MAX_DEPTH:
        return ""
    s = (expr or "").strip()
    if not s:
        return ""

    # 字符串字面量
    lit = _unquote(s)
    if lit is not None:
        return lit

    # 布尔/数字字面量
    if s.lower() == "true":
        return "true"
    if s.lower() == "false":
        return ""
    if re.fullmatch(r"-?\d+(?:\.\d+)?", s):
        return s

    # 简单比较（仅供 if() 条件等场景使用）
    for op in ("==", "!="):
        if op in s and not s.startswith(("if(", "contains(")):
            left_s, right_s = s.split(op, 1)
            # 仅当左侧不是未闭合括号时拆分
            if left_s.count("(") == left_s.count(")"):
                lv = _eval_expr(
                    left_s, variables, counter_cb=counter_cb, default_scope=default_scope,
                    default_start=default_start, default_step=default_step, default_pad=default_pad,
                    default_date_fmt=default_date_fmt, now=now, depth=depth + 1,
                )
                rv = _eval_expr(
                    right_s, variables, counter_cb=counter_cb, default_scope=default_scope,
                    default_start=default_start, default_step=default_step, default_pad=default_pad,
                    default_date_fmt=default_date_fmt, now=now, depth=depth + 1,
                )
                return "true" if (lv == rv if op == "==" else lv != rv) else ""

    # 函数调用 fn(arg1, arg2, ...)
    m_fn = re.fullmatch(r"([A-Za-z_][A-Za-z0-9_]*)\((.*)\)", s, flags=re.DOTALL)
    if m_fn:
        fn_name = m_fn.group(1).lower()
        raw_args = _split_top_level_args(m_fn.group(2)) if m_fn.group(2).strip() else []

        def ev(i: int, fallback: str = "") -> str:
            if i >= len(raw_args):
                return fallback
            return _eval_expr(
                raw_args[i], variables, counter_cb=counter_cb, default_scope=default_scope,
                default_start=default_start, default_step=default_step, default_pad=default_pad,
                default_date_fmt=default_date_fmt, now=now, depth=depth + 1,
            )

        if fn_name == "upper":
            return ev(0).upper()
        if fn_name == "lower":
            return ev(0).lower()
        if fn_name == "title":
            return ev(0).title()
        if fn_name == "trim":
            return ev(0).strip()
        if fn_name == "replace":
            return ev(0).replace(ev(1), ev(2))
        if fn_name == "regex_replace":
            pat = ev(1)[:128]
            if not pat:
                return ev(0)
            try:
                return re.sub(pat, ev(2)[:128], ev(0))
            except re.error:
                return ev(0)
        if fn_name in ("slice", "substr"):
            src = ev(0)
            start = _to_int(ev(1), 0)
            if len(raw_args) >= 3:
                end_or_len = _to_int(ev(2), len(src))
                return src[start:start + end_or_len] if fn_name == "substr" else src[start:end_or_len]
            return src[start:]
        if fn_name == "truncate":
            limit = max(1, min(_to_int(ev(1), 80), MAX_OUTPUT_CHARS))
            return ev(0)[:limit]
        if fn_name == "pad":
            val = ev(0)
            width = max(1, min(_to_int(ev(1), 2), 16))
            ch = (ev(2, "0") or "0")[0]
            return val.rjust(width, ch) if val else ""
        if fn_name == "default":
            val = ev(0)
            return val if val.strip() else ev(1)
        if fn_name == "coalesce":
            for i in range(len(raw_args)):
                val = ev(i)
                if val.strip():
                    return val
            return ""
        if fn_name == "join":
            sep = ev(0, str(variables.get("sep", "-")))
            parts = [ev(i).strip() for i in range(1, len(raw_args))]
            return sep.join(p for p in parts if p)
        if fn_name == "if":
            cond = ev(0)
            is_true = bool(cond.strip()) and cond.strip().lower() not in ("false", "0")
            return ev(1) if is_true else ev(2)
        if fn_name == "if_empty":
            val = ev(0)
            return ev(1) if not val.strip() else (ev(2, val) if len(raw_args) >= 3 else val)
        if fn_name == "contains":
            return "true" if ev(1).lower() in ev(0).lower() else ""
        if fn_name == "slug":
            text = re.sub(r"[^A-Za-z0-9\u4e00-\u9fff]+", "-", ev(0)).strip("-").lower()
            return text
        if fn_name == "strip_emoji":
            return _EMOJI_RE.sub("", ev(0)).strip()
        if fn_name == "clean":
            return _clean_segment_inline(ev(0))
        if fn_name == "date":
            return format_date_tokens(ev(0, default_date_fmt), now=now)
        if fn_name == "url_safe":
            target = ev(0, str(variables.get("url", "")))
            return render_safe_url_slug(target, max_len=max(8, min(_to_int(ev(1), 48), 96)))
        if fn_name == "domain":
            target = ev(0, str(variables.get("url", "")))
            try:
                return (urlsplit(target).hostname or "").lower().removeprefix("www.")
            except Exception:
                return ""
        if fn_name == "hash":
            target = ev(0)
            length = max(4, min(_to_int(ev(1), 8), 32))
            return hashlib.sha256(target.encode("utf-8")).hexdigest()[:length]
        if fn_name == "seq":
            pad = max(1, min(_to_int(ev(0), default_pad), 10))
            start = max(0, _to_int(ev(1), default_start))
            step = max(1, _to_int(ev(2), default_step))
            return counter_cb(default_scope, start, step, pad)
        if fn_name == "counter":
            scope = (ev(0, default_scope) or default_scope).strip().lower()
            if scope not in ("global", "rule", "platform", "author", "collection"):
                scope = default_scope
            start = max(0, _to_int(ev(1), default_start))
            step = max(1, _to_int(ev(2), default_step))
            pad = max(1, min(_to_int(ev(3), default_pad), 10))
            return counter_cb(scope, start, step, pad)
        return ""

    # 格式化变量占位符：{episodeIndex:03d} / {seq:4}
    if ":" in s:
        var_name, spec = s.split(":", 1)
        var_name = var_name.strip()
        spec = spec.strip()
        if var_name in ("seq", "counter"):
            m_pad = re.search(r"(\d+)", spec)
            pad = max(1, min(int(m_pad.group(1)), 10)) if m_pad else default_pad
            return counter_cb(default_scope, default_start, default_step, pad)
        raw_val = variables.get(var_name, "")
        m_pad = re.fullmatch(r"0?(\d+)d?", spec)
        if m_pad and str(raw_val).isdigit():
            return str(int(raw_val)).zfill(int(m_pad.group(1)))
        return str(raw_val or "")

    # 内置 seq / counter 快捷变量
    if s in ("seq", "counter"):
        return counter_cb(default_scope, default_start, default_step, default_pad)

    val = variables.get(s, "")
    if isinstance(val, bool):
        return "true" if val else ""
    return str(val if val is not None else "")


def evaluate_template(
    template: str,
    variables: Dict[str, Any],
    *,
    counter_cb: CounterCallback,
    default_scope: str = "rule",
    default_start: int = 1,
    default_step: int = 1,
    default_pad: int = 3,
    default_date_fmt: str = "YYYY-MM-DD",
    now: Optional[datetime.datetime] = None,
) -> str:
    """安全渲染包含嵌套 `{...}` 变量与函数调用的命名模板。"""
    if not template:
        return ""
    current_now = now or datetime.datetime.now()
    out: List[str] = []
    i = 0
    n = len(template)
    while i < n:
        ch = template[i]
        if ch == "{":
            # 查找匹配的 }（支持嵌套花括号与引号）
            depth = 1
            j = i + 1
            quote: Optional[str] = None
            while j < n and depth > 0:
                c = template[j]
                if quote is not None:
                    if c == quote and (j == 0 or template[j - 1] != "\\"):
                        quote = None
                elif c in ("'", '"'):
                    quote = c
                elif c == "{":
                    depth += 1
                elif c == "}":
                    depth -= 1
                j += 1
            if depth == 0:
                inner = template[i + 1:j - 1]
                out.append(_eval_expr(
                    inner,
                    variables,
                    counter_cb=counter_cb,
                    default_scope=default_scope,
                    default_start=default_start,
                    default_step=default_step,
                    default_pad=default_pad,
                    default_date_fmt=default_date_fmt,
                    now=current_now,
                ))
                i = j
                continue
        out.append(ch)
        i += 1
    return "".join(out)[:MAX_OUTPUT_CHARS]
