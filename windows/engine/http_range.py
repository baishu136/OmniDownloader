"""Validate HTTP Range resume responses before appending or completing."""
from __future__ import annotations

from dataclasses import dataclass
import re


@dataclass(frozen=True)
class RangeDecision:
    append: bool
    total: int
    complete: bool = False


class RangeResumeError(IOError):
    pass


_CONTENT_RANGE = re.compile(r"bytes (\d+)-(\d+)/(\d+|\*)")
_UNSATISFIED = re.compile(r"bytes \*/(\d+)")


def evaluate_range_response(code: int, content_range: str | None,
                            existing: int, content_length: int) -> RangeDecision:
    """Return whether bytes may be appended and the known total size.

    Raises RangeResumeError when the response cannot safely continue the local
    partial file (invalid range, mismatched start/end, or changed total).
    """
    if code == 200:
        return RangeDecision(False, int(content_length))
    if code == 416:
        match = _UNSATISFIED.fullmatch(str(content_range or ""))
        total = int(match.group(1)) if match else None
        if existing > 0 and total == existing:
            return RangeDecision(True, int(total), complete=True)
        raise RangeResumeError("服务器无法续传当前片段，需从头重新下载")
    if code != 206:
        raise RangeResumeError(f"HTTP {code}")
    match = _CONTENT_RANGE.fullmatch(str(content_range or ""))
    if not match:
        raise RangeResumeError("服务器返回无效的 Content-Range")
    start = int(match.group(1))
    end = int(match.group(2))
    total = None if match.group(3) == "*" else int(match.group(3))
    if start != existing or end < start or end == 9223372036854775807 or \
            (total is not None and total <= end) or \
            (content_length >= 0 and content_length != end - start + 1):
        raise RangeResumeError("续传区间与本地片段不一致，需从头重新下载")
    return RangeDecision(existing > 0, total if total is not None else -1)
