"""Windows 兼容层：统一指向 shared/omni_core/python/omni_core/media_resolver.py 单一真源。"""

from __future__ import annotations

import sys

from core.core_service import ensure_omni_core_path

ensure_omni_core_path()

import omni_shared_core.media_resolver as _impl  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(_impl.main())

sys.modules[__name__] = _impl
