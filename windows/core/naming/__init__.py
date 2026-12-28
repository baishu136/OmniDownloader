"""Omni Naming Rules：与下载规则分离的独立命名规则包（默认优先级排布 + JSON 函数/合集/递增规则）。"""

from core.naming.engine import NamingEngine, NamingStore, naming_engine, naming_store
from core.naming.expr import evaluate_template, render_safe_url_slug
from core.naming.schema import (
    DEFAULT_NAMING_TOKENS,
    DefaultNamingConfig,
    DefaultNamingField,
    NAMING_FUNCTION_DOCS,
    NAMING_RULE_BUNDLE_FORMAT,
    NAMING_RULE_SCHEMA_VERSION,
    NamingCounterConfig,
    NamingMatchConfig,
    NamingRule,
    NamingRuleBundle,
    NamingSectionConfig,
    NamingSettingsState,
    export_naming_rules_bundle,
    parse_and_validate_naming_json,
)

__all__ = [
    "DEFAULT_NAMING_TOKENS",
    "DefaultNamingConfig",
    "DefaultNamingField",
    "NAMING_FUNCTION_DOCS",
    "NAMING_RULE_BUNDLE_FORMAT",
    "NAMING_RULE_SCHEMA_VERSION",
    "NamingCounterConfig",
    "NamingEngine",
    "NamingMatchConfig",
    "NamingRule",
    "NamingRuleBundle",
    "NamingSectionConfig",
    "NamingSettingsState",
    "NamingStore",
    "evaluate_template",
    "export_naming_rules_bundle",
    "naming_engine",
    "naming_store",
    "parse_and_validate_naming_json",
    "render_safe_url_slug",
]
