"""统一错误脱敏与分类兼容入口，委托至 shared/omni_core/python/omni_core/errors.py。"""

from __future__ import annotations

try:
    from core.core_service import ensure_omni_core_path

    ensure_omni_core_path()
except Exception:
    pass

from omni_shared_core.errors import (  # noqa: E402
    code,
    is_fallback_eligible,
    non_fallback_codes,
    numeric_code,
    sanitize,
)

__all__ = ["sanitize", "code", "numeric_code", "non_fallback_codes", "is_fallback_eligible"]
