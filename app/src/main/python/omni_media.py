"""Android 嵌入式 Python 入口薄层：统一指向 shared/omni_core/python/omni_core/media_resolver.py。"""

from __future__ import annotations

import sys
from pathlib import Path

# 开发态（非 zip 运行时）自动补充 shared/omni_core/python 到 sys.path
_here = Path(__file__).resolve()
for _candidate in (_here.parents[4] / "shared" / "omni_core" / "python" if len(_here.parents) > 4 else None,):
    if _candidate and (_candidate / "omni_shared_core" / "__init__.py").is_file():
        _s = str(_candidate)
        if _s not in sys.path:
            sys.path.insert(0, _s)

import omni_shared_core.media_resolver as _impl  # noqa: E402

# 自动注入 Android 跨进程文件锁请求保护
try:
    import omni_pixiv_guard as _pg
    import omni_x_guard as _xg

    _impl.configure_guards(pixiv=_pg, x=_xg)
except Exception:
    pass

if __name__ == "__main__":
    raise SystemExit(_impl.main())

sys.modules[__name__] = _impl
