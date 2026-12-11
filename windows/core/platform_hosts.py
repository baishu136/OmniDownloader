"""平台公共主机名常量。

B 站分享面板会按渠道下发不同的官方短链域名，各引擎（平台识别、短链跟随、规则匹配）
必须使用同一份清单，避免某个模块漏配后分享链接被当成通用网页。
"""

from __future__ import annotations

BILIBILI_SHORT_HOSTS = frozenset({
    'b23.tv',
    'bili2233.cn',
    'b22.top',
    'bili22.cn',
    'bili23.cn',
    'bili33.cn',
    'acg.tv',
})


def normalize_host(host: str | None) -> str:
    return (host or '').strip().lower().rstrip('.')


def is_bilibili_short_host(host: str | None) -> bool:
    """主机是否为 B 站官方短链域（含子域）。"""
    value = normalize_host(host)
    return bool(value) and any(value == domain or value.endswith('.' + domain) for domain in BILIBILI_SHORT_HOSTS)
