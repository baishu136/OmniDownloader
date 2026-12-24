"""平台公共主机名常量：从 shared/omni_core/specs/platforms.json 单一真源加载。"""

from __future__ import annotations

_DEFAULT_BILIBILI_SHORT_HOSTS = frozenset({
    "b23.tv",
    "bili2233.cn",
    "b22.top",
    "bili22.cn",
    "bili23.cn",
    "bili33.cn",
    "acg.tv",
})


def _load_bilibili_short_hosts() -> frozenset[str]:
    try:
        from core.core_service import get_core_service

        hosts = get_core_service().registry.bilibili_short_hosts()
        if hosts:
            return hosts
    except Exception:
        pass
    try:
        from omni_shared_core.registry import PlatformRegistry
        from omni_shared_core.specs import SpecStore

        hosts = PlatformRegistry(SpecStore()).bilibili_short_hosts()
        if hosts:
            return hosts
    except Exception:
        pass
    return _DEFAULT_BILIBILI_SHORT_HOSTS


BILIBILI_SHORT_HOSTS = _load_bilibili_short_hosts()


def normalize_host(host: str | None) -> str:
    return (host or "").strip().lower().rstrip(".")


def is_bilibili_short_host(host: str | None) -> bool:
    """主机是否为 B 站官方短链域（含子域）。"""
    value = normalize_host(host)
    return bool(value) and any(value == domain or value.endswith("." + domain) for domain in BILIBILI_SHORT_HOSTS)
