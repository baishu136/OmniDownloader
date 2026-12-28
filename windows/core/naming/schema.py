"""命名规则模型与校验。"""

from __future__ import annotations

import json
import re
import time
import uuid
from typing import Any, Dict, List, Literal, Optional, Tuple
from pydantic import BaseModel, Field, field_validator, model_validator

from core.rules.schema import (
    UNSAFE_COMMAND_PATTERN,
    contains_sensitive_data,
)

NAMING_RULE_SCHEMA_VERSION = 1
NAMING_RULE_BUNDLE_FORMAT = "omni-naming-rules"
MAX_NAMING_IMPORT_BYTES = 512 * 1024
MAX_NAMING_RULES_COUNT = 100

DEFAULT_NAMING_TOKENS: List[Dict[str, str]] = [
    {"key": "author", "label": "UP主 / 作者"},
    {"key": "title", "label": "视频标题"},
    {"key": "url", "label": "链接"},
    {"key": "episode", "label": "分集序号"},
    {"key": "collection", "label": "合集标题"},
    {"key": "id", "label": "作品 ID"},
    {"key": "platform", "label": "平台名"},
    {"key": "resolution", "label": "清晰度"},
    {"key": "codec", "label": "编码"},
    {"key": "date", "label": "下载日期"},
    {"key": "datetime", "label": "下载时间"},
    {"key": "seq", "label": "递增序号"},
]

VALID_DEFAULT_TOKEN_KEYS = {item["key"] for item in DEFAULT_NAMING_TOKENS}

NAMING_FUNCTION_DOCS: List[Dict[str, str]] = [
    {"expr": "upper(x) / lower(x) / title(x) / trim(x)", "desc": "大小写转换与去首尾空白"},
    {"expr": "replace(x, old, new)", "desc": "普通文本替换"},
    {"expr": "regex_replace(x, pattern, repl)", "desc": "安全正则替换"},
    {"expr": "slice(x, start, end?) / truncate(x, maxLen)", "desc": "按索引截取或按最大长度截断"},
    {"expr": "pad(x, width, char?)", "desc": "左补齐（如 pad(episodeIndex, 3, '0') -> 001）"},
    {"expr": "default(x, fallback) / coalesce(a, b, ...)", "desc": "空值回退，返回首个非空值"},
    {"expr": "join(sep, a, b, ...)", "desc": "忽略空项后按分隔符安全拼接"},
    {"expr": "if(cond, a, b) / if_empty(x, a, b)", "desc": "条件分支（支持 isCollection、==、!=、contains）"},
    {"expr": "slug(x) / strip_emoji(x) / clean(x)", "desc": "Slug 化、移除 Emoji 或清理非法字符"},
    {"expr": "date(fmt?)", "desc": "当前日期/时间格式化（如 YYYY-MM-DD_HHmm）"},
    {"expr": "url_safe(url?) / domain(url?)", "desc": "安全短链接或提取域名"},
    {"expr": "hash(x, len?)", "desc": "SHA-256 短哈希（默认 8 位）"},
    {"expr": "seq(pad?, start?, step?) / counter(scope?, start?, step?, pad?)", "desc": "持久化数字递增（scope: global/rule/platform/author/collection）"},
]


def _default_fields() -> List["DefaultNamingField"]:
    return [
        DefaultNamingField(key="author", enabled=True),
        DefaultNamingField(key="title", enabled=True),
        DefaultNamingField(key="url", enabled=True),
        DefaultNamingField(key="episode", enabled=False),
        DefaultNamingField(key="collection", enabled=False),
        DefaultNamingField(key="id", enabled=False),
        DefaultNamingField(key="platform", enabled=False),
        DefaultNamingField(key="resolution", enabled=False),
        DefaultNamingField(key="codec", enabled=False),
        DefaultNamingField(key="date", enabled=False),
        DefaultNamingField(key="datetime", enabled=False),
        DefaultNamingField(key="seq", enabled=False),
    ]


class DefaultNamingField(BaseModel):
    key: str
    enabled: bool = False

    model_config = {"populate_by_name": True}

    @field_validator("key")
    @classmethod
    def _clean_key(cls, value: str) -> str:
        k = (value or "").strip().lower()
        if k not in VALID_DEFAULT_TOKEN_KEYS:
            raise ValueError(f"未知的默认命名字段: {value}")
        return k


class DefaultNamingConfig(BaseModel):
    enabled: bool = True
    separator: str = "-"
    max_length: int = Field(120, ge=32, le=180, alias="maxLength")
    fields: List[DefaultNamingField] = Field(default_factory=_default_fields)

    model_config = {"populate_by_name": True}

    @field_validator("separator")
    @classmethod
    def _clean_separator(cls, value: str) -> str:
        text = str(value if value is not None else "-")
        text = re.sub(r'[\\/:*?"<>|\x00-\x1f]', "_", text)[:8]
        return text

    @model_validator(mode="after")
    def _ensure_all_tokens(self) -> "DefaultNamingConfig":
        seen = set()
        normalized: List[DefaultNamingField] = []
        for f in self.fields:
            if f.key in seen:
                continue
            seen.add(f.key)
            normalized.append(f)
        for item in DEFAULT_NAMING_TOKENS:
            if item["key"] not in seen:
                normalized.append(DefaultNamingField(key=item["key"], enabled=False))
        self.fields = normalized
        return self


class NamingReplaceItem(BaseModel):
    """命名文本替换规则。"""
    pattern: str = Field(..., min_length=1, max_length=128)
    replacement: str = Field("", max_length=128)
    regex: bool = False

    model_config = {"populate_by_name": True}

    @model_validator(mode="after")
    def _check_regex(self) -> "NamingReplaceItem":
        if self.regex:
            try:
                re.compile(self.pattern)
            except re.error as exc:
                raise ValueError(f"replaceRules 正则语法错误: {exc}") from None
        return self


class NamingCounterConfig(BaseModel):
    """持久化递增计数器配置。"""
    scope: Literal["global", "rule", "platform", "author", "collection"] = "rule"
    start: int = Field(1, ge=0, le=999_999)
    step: int = Field(1, ge=1, le=1000)
    pad: int = Field(3, ge=1, le=10)
    reset_on: Literal["", "daily", "monthly"] = Field("", alias="resetOn")

    model_config = {"populate_by_name": True}


class NamingMatchConfig(BaseModel):
    """命名规则匹配条件。"""
    platforms: List[str] = Field(default_factory=list)
    domains: List[str] = Field(default_factory=list)
    media_types: List[Literal["video", "audio", "gif", "cover", "images"]] = Field(default_factory=list, alias="mediaTypes")
    title_keywords: List[str] = Field(default_factory=list, alias="titleKeywords")
    title_exclude_keywords: List[str] = Field(default_factory=list, alias="titleExcludeKeywords")
    title_regex: str = Field("", alias="titleRegex")
    author_keywords: List[str] = Field(default_factory=list, alias="authorKeywords")
    author_exclude_keywords: List[str] = Field(default_factory=list, alias="authorExcludeKeywords")
    min_duration_sec: int = Field(0, ge=0, le=864000, alias="minDurationSec")
    max_duration_sec: int = Field(0, ge=0, le=864000, alias="maxDurationSec")
    is_collection: Optional[bool] = Field(None, alias="isCollection")

    model_config = {"populate_by_name": True}

    @model_validator(mode="after")
    def _validate_regex(self) -> "NamingMatchConfig":
        if self.title_regex:
            if len(self.title_regex) > 256:
                raise ValueError("titleRegex 长度不能超过 256 字符")
            try:
                re.compile(self.title_regex)
            except re.error as exc:
                raise ValueError(f"titleRegex 正则语法错误: {exc}") from None
        if self.max_duration_sec > 0 and self.min_duration_sec > self.max_duration_sec:
            raise ValueError("最小时长不能大于最大时长")
        return self


class NamingSectionConfig(BaseModel):
    """公用 / 普通视频 / 合集 / 媒体类型覆盖共用的命名片段配置。"""
    template: Optional[str] = None
    prefix: Optional[str] = None
    suffix: Optional[str] = None
    separator: Optional[str] = None
    subfolder: Optional[str] = None
    collection_subfolder: Optional[bool] = Field(None, alias="collectionSubfolder")
    collection_dir_template: Optional[str] = Field(None, alias="collectionDirTemplate")
    case_mode: Optional[Literal["none", "lower", "upper", "title"]] = Field(None, alias="caseMode")
    date_format: Optional[str] = Field(None, alias="dateFormat")
    max_length: Optional[int] = Field(None, ge=32, le=180, alias="maxLength")
    skip_empty: Optional[bool] = Field(None, alias="skipEmpty")
    sanitize_mode: Optional[Literal["standard", "strict_ascii", "keep_unicode"]] = Field(None, alias="sanitizeMode")
    replace_rules: Optional[List[NamingReplaceItem]] = Field(None, alias="replaceRules")
    variables: Optional[Dict[str, str]] = None
    counter: Optional[NamingCounterConfig] = None
    fallback: Optional[str] = None

    model_config = {"populate_by_name": True}

    @field_validator("template", "prefix", "suffix", "subfolder", "collection_dir_template", "fallback")
    @classmethod
    def _validate_templates(cls, value: Optional[str], info: Any) -> Optional[str]:
        if value is None:
            return None
        text = str(value).strip()
        if len(text) > 512:
            raise ValueError(f"{info.field_name} 长度不能超过 512 字符")
        if UNSAFE_COMMAND_PATTERN.search(text):
            raise ValueError(f"{info.field_name} 检测到不安全脚本或命令表达式")
        if info.field_name in ("subfolder", "collection_dir_template") and text:
            if text.startswith(("/", "\\")) or ":" in text or text.startswith("~"):
                raise ValueError(f"{info.field_name} 禁止使用绝对路径、盘符或 UNC 路径")
            for seg in re.split(r"[\\/]+", text):
                if seg.strip() in (".", ".."):
                    raise ValueError(f"{info.field_name} 禁止包含 '..' 或 '.' 越权跳转")
        return text

    @field_validator("separator")
    @classmethod
    def _validate_sep(cls, value: Optional[str]) -> Optional[str]:
        if value is None:
            return None
        return re.sub(r'[\\/:*?"<>|\x00-\x1f]', "_", str(value))[:8]

    @field_validator("variables")
    @classmethod
    def _validate_vars(cls, value: Optional[Dict[str, str]]) -> Optional[Dict[str, str]]:
        if value is None:
            return None
        if len(value) > 32:
            raise ValueError("单段 variables 最多定义 32 个自定义变量")
        cleaned: Dict[str, str] = {}
        for k, v in value.items():
            key = str(k or "").strip()
            if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]{0,31}", key):
                raise ValueError(f"非法变量名: {key}")
            val = str(v if v is not None else "")
            if len(val) > 256 or UNSAFE_COMMAND_PATTERN.search(val):
                raise ValueError(f"变量 {key} 内容过长或包含不安全表达式")
            cleaned[key] = val
        return cleaned


class NamingRule(BaseModel):
    """单条 JSON 命名规则：可在同一 JSON 内共用 shared 并分别为 single / collection / overrides 定制。"""
    id: str = Field(default_factory=lambda: f"name_{uuid.uuid4().hex[:10]}")
    name: str = Field(..., min_length=1, max_length=100)
    description: str = Field("", max_length=400)
    enabled: bool = True
    priority: int = Field(100, ge=0, le=99999)
    match: NamingMatchConfig = Field(default_factory=NamingMatchConfig)
    shared: NamingSectionConfig = Field(default_factory=NamingSectionConfig)
    single: Optional[NamingSectionConfig] = None
    collection: Optional[NamingSectionConfig] = None
    overrides: Dict[str, NamingSectionConfig] = Field(default_factory=dict)
    created_at: int = Field(default_factory=lambda: int(time.time() * 1000), alias="createdAt")
    updated_at: int = Field(default_factory=lambda: int(time.time() * 1000), alias="updatedAt")

    model_config = {"populate_by_name": True}

    @field_validator("id")
    @classmethod
    def _clean_id(cls, value: str) -> str:
        clean = re.sub(r"[^a-zA-Z0-9_\-]", "", (value or "").strip())
        return clean[:64] or f"name_{uuid.uuid4().hex[:10]}"

    @field_validator("name")
    @classmethod
    def _clean_name(cls, value: str) -> str:
        text = (value or "").strip()
        if not text:
            raise ValueError("命名规则名称不能为空")
        if UNSAFE_COMMAND_PATTERN.search(text):
            raise ValueError("命名规则名称包含不允许的内容")
        return text

    @field_validator("overrides")
    @classmethod
    def _clean_overrides(cls, value: Dict[str, NamingSectionConfig]) -> Dict[str, NamingSectionConfig]:
        valid = {"video", "audio", "gif", "cover", "images"}
        return {k.strip().lower(): v for k, v in value.items() if k.strip().lower() in valid}


class NamingSettingsState(BaseModel):
    """命名系统全局开关。"""
    naming_rules_enabled: bool = Field(True, alias="namingRulesEnabled")

    model_config = {"populate_by_name": True}


class NamingRuleBundle(BaseModel):
    """命名规则导入导出包格式。"""
    schema_version: int = Field(NAMING_RULE_SCHEMA_VERSION, alias="schemaVersion")
    format: str = NAMING_RULE_BUNDLE_FORMAT
    exported_at: str = Field("", alias="exportedAt")
    rules: List[NamingRule] = Field(default_factory=list)

    model_config = {"populate_by_name": True}


def parse_and_validate_naming_json(raw_text: str) -> Tuple[List[NamingRule], List[str]]:
    """严格校验并解析单条命名规则、规则数组或规则包 JSON。"""
    if raw_text is None or not str(raw_text).strip():
        raise ValueError("JSON 内容不能为空")
    if len(raw_text.encode("utf-8")) > MAX_NAMING_IMPORT_BYTES:
        raise ValueError(f"命名规则 JSON 超过上限（最大 {MAX_NAMING_IMPORT_BYTES // 1024} KB）")
    try:
        parsed = json.loads(raw_text)
    except json.JSONDecodeError as exc:
        raise ValueError(f"JSON 语法错误（第 {exc.lineno} 行第 {exc.colno} 列）：{exc.msg}") from None

    if contains_sensitive_data(parsed):
        raise ValueError("命名规则 JSON 中禁止包含 Cookie、Token、鉴权头或命令注入片段")

    warnings: List[str] = []
    if isinstance(parsed, dict) and "rules" in parsed:
        ver = int(parsed.get("schemaVersion") or 1)
        if ver > NAMING_RULE_SCHEMA_VERSION:
            warnings.append(f"规则版本 v{ver} 高于当前支持版本 v{NAMING_RULE_SCHEMA_VERSION}，已尝试兼容解析")
        bundle = NamingRuleBundle.model_validate(parsed)
        rules = bundle.rules
    elif isinstance(parsed, list):
        rules = [NamingRule.model_validate(item) for item in parsed]
    elif isinstance(parsed, dict):
        rules = [NamingRule.model_validate(parsed)]
    else:
        raise ValueError("命名规则 JSON 根节点必须为对象或规则数组")

    if not rules:
        raise ValueError("未在 JSON 中检测到有效命名规则")
    if len(rules) > MAX_NAMING_RULES_COUNT:
        raise ValueError(f"单次最多导入 {MAX_NAMING_RULES_COUNT} 条命名规则")
    return rules, warnings


def export_naming_rules_bundle(rules: List[NamingRule]) -> Dict[str, Any]:
    import datetime
    return {
        "schemaVersion": NAMING_RULE_SCHEMA_VERSION,
        "format": NAMING_RULE_BUNDLE_FORMAT,
        "exportedAt": datetime.datetime.now(datetime.timezone.utc).isoformat().replace("+00:00", "Z"),
        "rules": [r.model_dump(by_alias=True, mode="json") for r in rules],
    }
