"""命名规则存储与求值引擎。"""

from __future__ import annotations

import datetime
import json
import re
import threading
import time
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple
from urllib.parse import urlsplit

import core.config as core_config
from core.naming.expr import evaluate_template, format_date_tokens, render_safe_url_slug
from core.naming.schema import (
    DEFAULT_NAMING_TOKENS,
    DefaultNamingConfig,
    NAMING_FUNCTION_DOCS,
    NamingCounterConfig,
    NamingRule,
    NamingSectionConfig,
    NamingSettingsState,
    export_naming_rules_bundle,
)
from core.rules.schema import resolve_safe_subpath, sanitize_filename_segment


def _state_dir() -> Path:
    return Path(core_config.CONFIG_FILE).parent


def _atomic_write_json(path: Path, payload: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    tmp.replace(path)


def _match_platform_token(expected: str, actual: str) -> bool:
    e = re.sub(r"\s+", "", (expected or "")).lower()
    a = re.sub(r"\s+", "", (actual or "")).lower()
    return bool(e and a and (e == a or (len(e) >= 2 and (e in a or a in e))))


def _media_type_for_download(download_type: str) -> str:
    dt = (download_type or "VIDEO_WITH_AUDIO").strip().upper()
    if dt == "AUDIO_ONLY":
        return "audio"
    if dt == "GIF":
        return "gif"
    if dt == "COVER":
        return "cover"
    if dt in ("IMAGE", "IMAGE_ZIP"):
        return "images"
    return "video"


class NamingStore:
    def __init__(self) -> None:
        self._lock = threading.RLock()
        self._loaded_dir: Optional[Path] = None
        self._settings = NamingSettingsState()
        self._default_naming = DefaultNamingConfig()
        self._rules: List[NamingRule] = []
        self._counters: Dict[str, Dict[str, Any]] = {}

    def _ensure_loaded(self) -> None:
        cur_dir = _state_dir()
        with self._lock:
            if self._loaded_dir == cur_dir:
                return
            self._loaded_dir = cur_dir
            self._settings = NamingSettingsState()
            self._default_naming = DefaultNamingConfig()
            self._rules = []
            self._counters = {}

            path = cur_dir / "naming_rules.json"
            if path.is_file():
                try:
                    raw = json.loads(path.read_text("utf-8"))
                    if isinstance(raw, dict):
                        if isinstance(raw.get("settings"), dict):
                            self._settings = NamingSettingsState.model_validate(raw["settings"])
                        if isinstance(raw.get("defaultNaming"), dict):
                            self._default_naming = DefaultNamingConfig.model_validate(raw["defaultNaming"])
                        if isinstance(raw.get("rules"), list):
                            loaded: List[NamingRule] = []
                            for item in raw["rules"]:
                                try:
                                    loaded.append(NamingRule.model_validate(item))
                                except Exception:
                                    continue
                            self._rules = self._sort_rules(loaded)
                except Exception as exc:
                    print(f"[NamingStore] 读取命名规则失败，使用默认配置: {exc}")

            cnt_path = cur_dir / "naming_counters.json"
            if cnt_path.is_file():
                try:
                    raw_cnt = json.loads(cnt_path.read_text("utf-8"))
                    if isinstance(raw_cnt, dict):
                        self._counters = raw_cnt
                except Exception:
                    self._counters = {}

    @staticmethod
    def _sort_rules(rules: List[NamingRule]) -> List[NamingRule]:
        return sorted(rules, key=lambda r: (int(r.priority), int(r.created_at), r.id))

    def _save_rules_unlocked(self) -> None:
        _atomic_write_json(
            _state_dir() / "naming_rules.json",
            {
                "schemaVersion": 1,
                "settings": self._settings.model_dump(by_alias=True, mode="json"),
                "defaultNaming": self._default_naming.model_dump(by_alias=True, mode="json"),
                "rules": [r.model_dump(by_alias=True, mode="json") for r in self._rules],
            },
        )

    def _save_counters_unlocked(self) -> None:
        _atomic_write_json(_state_dir() / "naming_counters.json", self._counters)

    def get_settings(self) -> NamingSettingsState:
        self._ensure_loaded()
        with self._lock:
            return self._settings.model_copy(deep=True)

    def get_default_naming(self) -> DefaultNamingConfig:
        self._ensure_loaded()
        with self._lock:
            return self._default_naming.model_copy(deep=True)

    def update_default_and_settings(
        self,
        default_naming: Optional[DefaultNamingConfig] = None,
        naming_rules_enabled: Optional[bool] = None,
    ) -> Tuple[NamingSettingsState, DefaultNamingConfig]:
        self._ensure_loaded()
        with self._lock:
            if default_naming is not None:
                self._default_naming = default_naming.model_copy(deep=True)
            if naming_rules_enabled is not None:
                self._settings.naming_rules_enabled = bool(naming_rules_enabled)
            self._save_rules_unlocked()
            return self._settings.model_copy(deep=True), self._default_naming.model_copy(deep=True)

    def list_rules(self) -> List[NamingRule]:
        self._ensure_loaded()
        with self._lock:
            return [r.model_copy(deep=True) for r in self._rules]

    def get_rule(self, rule_id: str) -> Optional[NamingRule]:
        self._ensure_loaded()
        with self._lock:
            for r in self._rules:
                if r.id == rule_id:
                    return r.model_copy(deep=True)
            return None

    def upsert_rule(self, rule: NamingRule) -> NamingRule:
        self._ensure_loaded()
        with self._lock:
            now = int(time.time() * 1000)
            updated = rule.model_copy(deep=True)
            updated.updated_at = now
            replaced = False
            for idx, existing in enumerate(self._rules):
                if existing.id == updated.id:
                    updated.created_at = existing.created_at
                    self._rules[idx] = updated
                    replaced = True
                    break
            if not replaced:
                updated.created_at = updated.created_at or now
                self._rules.append(updated)
            self._rules = self._sort_rules(self._rules)
            self._save_rules_unlocked()
            return updated.model_copy(deep=True)

    def delete_rule(self, rule_id: str) -> bool:
        self._ensure_loaded()
        with self._lock:
            before = len(self._rules)
            self._rules = [r for r in self._rules if r.id != rule_id]
            if len(self._rules) == before:
                return False
            self._save_rules_unlocked()
            return True

    def next_counter(
        self,
        scope_key: str,
        *,
        start: int = 1,
        step: int = 1,
        pad: int = 3,
        reset_on: str = "",
        consume: bool = True,
    ) -> str:
        self._ensure_loaded()
        now = datetime.datetime.now()
        period = (
            now.strftime("%Y-%m-%d") if reset_on == "daily"
            else (now.strftime("%Y-%m") if reset_on == "monthly" else "")
        )
        with self._lock:
            entry = self._counters.get(scope_key)
            if not isinstance(entry, dict) or (period and entry.get("period") != period):
                val = start
            else:
                val = int(entry.get("next", start))
            if consume:
                self._counters[scope_key] = {
                    "next": val + max(1, step),
                    "period": period,
                    "updatedAt": int(time.time() * 1000),
                }
                self._save_counters_unlocked()
            return str(val).zfill(max(1, min(pad, 10)))

    def list_counters(self) -> Dict[str, Any]:
        self._ensure_loaded()
        with self._lock:
            return dict(self._counters)

    def reset_counters(self, prefix: str = "") -> int:
        self._ensure_loaded()
        with self._lock:
            if not prefix:
                cnt = len(self._counters)
                self._counters.clear()
            else:
                keys = [k for k in self._counters if k == prefix or k.startswith(prefix)]
                for k in keys:
                    self._counters.pop(k, None)
                cnt = len(keys)
            self._save_counters_unlocked()
            return cnt

    def export_bundle(self, rule_ids: Optional[List[str]] = None) -> Dict[str, Any]:
        self._ensure_loaded()
        with self._lock:
            targets = [r for r in self._rules if r.id in set(rule_ids)] if rule_ids else list(self._rules)
            return export_naming_rules_bundle(targets)

    def overview_payload(self) -> Dict[str, Any]:
        self._ensure_loaded()
        with self._lock:
            return {
                "settings": self._settings.model_dump(by_alias=True, mode="json"),
                "defaultNaming": self._default_naming.model_dump(by_alias=True, mode="json"),
                "rules": [r.model_dump(by_alias=True, mode="json") for r in self._rules],
                "counters": dict(self._counters),
                "tokenDocs": DEFAULT_NAMING_TOKENS,
                "functionDocs": NAMING_FUNCTION_DOCS,
            }


def _merge_section(base: NamingSectionConfig, override: Optional[NamingSectionConfig]) -> Dict[str, Any]:
    merged: Dict[str, Any] = {
        "template": None,
        "prefix": "",
        "suffix": "",
        "separator": "-",
        "subfolder": "",
        "collection_subfolder": False,
        "collection_dir_template": "{collectionTitle}",
        "case_mode": "none",
        "date_format": "YYYY-MM-DD",
        "max_length": 120,
        "skip_empty": True,
        "sanitize_mode": "standard",
        "replace_rules": [],
        "variables": {},
        "counter": NamingCounterConfig(),
        "fallback": "system",
    }
    for sec in (base, override):
        if sec is None:
            continue
        if sec.template is not None:
            merged["template"] = sec.template
        if sec.prefix is not None:
            merged["prefix"] = sec.prefix
        if sec.suffix is not None:
            merged["suffix"] = sec.suffix
        if sec.separator is not None:
            merged["separator"] = sec.separator
        if sec.subfolder is not None:
            merged["subfolder"] = sec.subfolder
        if sec.collection_subfolder is not None:
            merged["collection_subfolder"] = sec.collection_subfolder
        if sec.collection_dir_template is not None:
            merged["collection_dir_template"] = sec.collection_dir_template
        if sec.case_mode is not None:
            merged["case_mode"] = sec.case_mode
        if sec.date_format is not None:
            merged["date_format"] = sec.date_format
        if sec.max_length is not None:
            merged["max_length"] = sec.max_length
        if sec.skip_empty is not None:
            merged["skip_empty"] = sec.skip_empty
        if sec.sanitize_mode is not None:
            merged["sanitize_mode"] = sec.sanitize_mode
        if sec.replace_rules is not None:
            merged["replace_rules"] = list(sec.replace_rules)
        if sec.variables is not None:
            merged["variables"] = {**merged["variables"], **sec.variables}
        if sec.counter is not None:
            merged["counter"] = sec.counter
        if sec.fallback is not None:
            merged["fallback"] = sec.fallback
    return merged


def _clean_optional_segment(value: str, max_len: int) -> str:
    """清洗可选元数据字段；空白、路径分隔符或纯占位点号直接返回空串，绝不填充替代文本。"""
    raw = (value or "").strip()
    if not raw or re.fullmatch(r'[\s\\/:*?"<>|\x00-\x1f.]+', raw):
        return ""
    return sanitize_filename_segment(raw, default="", max_len=max_len)


def _apply_post_processing(text: str, *, cfg: Dict[str, Any], default_name: str) -> str:
    value = text or ""
    for item in cfg.get("replace_rules") or []:
        if item.regex:
            try:
                value = re.sub(item.pattern, item.replacement, value)
            except re.error:
                continue
        else:
            value = value.replace(item.pattern, item.replacement)

    sep = str(cfg.get("separator") or "-")
    if cfg.get("skip_empty", True) and sep:
        escaped = re.escape(sep)
        if sep.strip():
            # 折叠缺失项留下的连续分隔符（如 "-  -" / "--"）及首尾残留分隔符
            value = re.sub(rf"(?:\s*{escaped}\s*){{2,}}", sep, value)
        else:
            value = re.sub(rf"(?:{escaped}){{2,}}", sep, value)
        value = value.strip(sep + " ")
        # 同时清理常见的多余连续空格
        value = re.sub(r"\s{2,}", " ", value)

    case_mode = cfg.get("case_mode", "none")
    if case_mode == "lower":
        value = value.lower()
    elif case_mode == "upper":
        value = value.upper()
    elif case_mode == "title":
        value = value.title()

    sanitize_mode = cfg.get("sanitize_mode", "standard")
    if sanitize_mode == "strict_ascii":
        value = re.sub(r"[^A-Za-z0-9._\- ]+", "_", value)
        value = re.sub(r"_+", "_", value).strip("._- ")

    max_len = max(32, min(int(cfg.get("max_length") or 120), 180))
    return sanitize_filename_segment(value, default=default_name, max_len=max_len)


class NamingEngine:
    """统一解析命名结果（JSON 命名规则 > 默认优先级排布 > 系统默认名）。"""

    def __init__(self, store: NamingStore) -> None:
        self._store = store

    def match_rule(
        self,
        *,
        platform: str,
        url: str,
        media_type: str,
        title: str,
        author: str,
        duration_sec: int,
        is_collection: bool,
    ) -> Optional[NamingRule]:
        if not self._store.get_settings().naming_rules_enabled:
            return None
        host = ""
        try:
            host = (urlsplit(url or "").hostname or "").lower()
        except Exception:
            pass
        for rule in self._store.list_rules():
            if not rule.enabled:
                continue
            m = rule.match
            if m.is_collection is not None and bool(m.is_collection) != bool(is_collection):
                continue
            if m.platforms and not any(_match_platform_token(p, platform) for p in m.platforms):
                continue
            if m.domains and not any(host == d.lower().lstrip(".") or host.endswith("." + d.lower().lstrip(".")) for d in m.domains):
                continue
            if m.media_types and media_type not in m.media_types:
                continue
            tl = (title or "").lower()
            if m.title_keywords and not any(k.lower() in tl for k in m.title_keywords if k.strip()):
                continue
            if any(k.lower() in tl for k in m.title_exclude_keywords if k.strip()):
                continue
            if m.title_regex:
                try:
                    if not re.search(m.title_regex, title or "", re.IGNORECASE):
                        continue
                except re.error:
                    continue
            al = (author or "").lower()
            if m.author_keywords and not any(k.lower() in al for k in m.author_keywords if k.strip()):
                continue
            if any(k.lower() in al for k in m.author_exclude_keywords if k.strip()):
                continue
            if m.min_duration_sec > 0 and duration_sec > 0 and duration_sec < m.min_duration_sec:
                continue
            if m.max_duration_sec > 0 and duration_sec > 0 and duration_sec > m.max_duration_sec:
                continue
            return rule
        return None

    def _scope_key(self, scope: str, *, rule_id: str, platform: str, author: str, collection_title: str) -> str:
        s = (scope or "rule").strip().lower()
        if s == "global":
            return "global"
        if s == "platform":
            return f"platform:{(platform or 'unknown').lower()}"
        if s == "author":
            return f"author:{(author or 'unknown').lower()}"
        if s == "collection":
            return f"collection:{(collection_title or 'single').lower()}"
        return f"rule:{rule_id or 'default'}"

    def _build_variables(
        self,
        *,
        title: str,
        author: str,
        url: str,
        platform: str,
        media_id: str,
        collection_title: str,
        episode_index: int,
        episode_total: int,
        resolution_label: str,
        codec: str,
        ext: str,
        duration_sec: int,
        is_collection: bool,
        media_type: str,
        sep: str,
        date_fmt: str,
        now: datetime.datetime,
    ) -> Dict[str, Any]:
        clean_title = _clean_optional_segment(title, max_len=120)
        clean_author = _clean_optional_segment(author, max_len=64)
        clean_col = _clean_optional_segment(collection_title, max_len=80)
        clean_url = render_safe_url_slug(url, max_len=48)
        clean_id = _clean_optional_segment(media_id, max_len=48)
        clean_platform = _clean_optional_segment(platform, max_len=32)
        clean_res = _clean_optional_segment(resolution_label, max_len=24)
        clean_codec = _clean_optional_segment(codec, max_len=16)
        return {
            "title": clean_title,
            "rawTitle": title or "",
            "author": clean_author,
            "rawAuthor": author or "",
            "url": url or "",
            "urlSafe": clean_url,
            "id": clean_id,
            "mediaId": clean_id,
            "platform": clean_platform,
            "collection": clean_col,
            "collectionTitle": clean_col,
            "episode": f"P{episode_index:02d}" if (is_collection and episode_index > 0) else "",
            "episodeIndex": str(episode_index) if episode_index > 0 else "",
            "episodeTotal": str(episode_total) if episode_total > 0 else "",
            "resolution": clean_res,
            "codec": clean_codec,
            "ext": (ext or "mp4").lstrip("."),
            "durationSec": str(max(0, int(duration_sec or 0))),
            "date": format_date_tokens(date_fmt, now=now),
            "datetime": now.strftime("%Y%m%d_%H%M%S"),
            "isCollection": is_collection,
            "mediaType": media_type,
            "sep": sep,
        }

    def resolve(
        self,
        *,
        title: str,
        author: str = "",
        url: str = "",
        platform: str = "",
        media_id: str = "",
        download_type: str = "VIDEO_WITH_AUDIO",
        collection_title: str = "",
        episode_index: int = 0,
        episode_total: int = 0,
        resolution_label: str = "",
        codec: str = "",
        ext: str = "mp4",
        duration_sec: int = 0,
        is_collection: Optional[bool] = None,
        system_fallback: str = "media",
        consume_counter: bool = True,
        candidate_rule: Optional[NamingRule] = None,
    ) -> Dict[str, Any]:
        """解析最终文件基名与可选子目录（返回 source: 'rule' | 'default' | 'system'）。"""
        now = datetime.datetime.now()
        media_type = _media_type_for_download(download_type)
        col_flag = bool(is_collection) if is_collection is not None else bool(collection_title or episode_total > 1)
        default_base = sanitize_filename_segment(title or system_fallback, default=system_fallback, max_len=120)

        matched_rule = candidate_rule if candidate_rule is not None else self.match_rule(
            platform=platform,
            url=url,
            media_type=media_type,
            title=title,
            author=author,
            duration_sec=duration_sec,
            is_collection=col_flag,
        )

        # 1) 命中 JSON 命名规则
        if matched_rule is not None:
            branch = matched_rule.collection if col_flag else matched_rule.single
            cfg = _merge_section(matched_rule.shared, branch)
            if media_type in matched_rule.overrides:
                cfg = _merge_section(NamingSectionConfig.model_validate({
                    "template": cfg["template"],
                    "prefix": cfg["prefix"],
                    "suffix": cfg["suffix"],
                    "separator": cfg["separator"],
                    "subfolder": cfg["subfolder"],
                    "collectionSubfolder": cfg["collection_subfolder"],
                    "collectionDirTemplate": cfg["collection_dir_template"],
                    "caseMode": cfg["case_mode"],
                    "dateFormat": cfg["date_format"],
                    "maxLength": cfg["max_length"],
                    "skipEmpty": cfg["skip_empty"],
                    "sanitizeMode": cfg["sanitize_mode"],
                    "replaceRules": [x.model_dump() for x in cfg["replace_rules"]],
                    "variables": cfg["variables"],
                    "counter": cfg["counter"].model_dump(by_alias=True),
                    "fallback": cfg["fallback"],
                }), matched_rule.overrides[media_type])

            counter_cfg: NamingCounterConfig = cfg["counter"]
            consumed_cache: Dict[str, str] = {}

            def counter_cb(scope: str, start: int, step: int, pad: int) -> str:
                skey = self._scope_key(
                    scope,
                    rule_id=matched_rule.id,
                    platform=platform,
                    author=author,
                    collection_title=collection_title,
                )
                # 同一条文件命名内多次引用相同计数器只递增一次
                if skey in consumed_cache:
                    return consumed_cache[skey]
                val = self._store.next_counter(
                    skey,
                    start=start,
                    step=step,
                    pad=pad,
                    reset_on=counter_cfg.reset_on,
                    consume=consume_counter,
                )
                consumed_cache[skey] = val
                return val

            variables = self._build_variables(
                title=title,
                author=author,
                url=url,
                platform=platform,
                media_id=media_id,
                collection_title=collection_title,
                episode_index=episode_index,
                episode_total=episode_total,
                resolution_label=resolution_label,
                codec=codec,
                ext=ext,
                duration_sec=duration_sec,
                is_collection=col_flag,
                media_type=media_type,
                sep=cfg["separator"],
                date_fmt=cfg["date_format"],
                now=now,
            )

            # 依次求值自定义 variables（支持嵌套复用内建变量与函数）
            for vk, vv in (cfg.get("variables") or {}).items():
                variables[vk] = evaluate_template(
                    vv,
                    variables,
                    counter_cb=counter_cb,
                    default_scope=counter_cfg.scope,
                    default_start=counter_cfg.start,
                    default_step=counter_cfg.step,
                    default_pad=counter_cfg.pad,
                    default_date_fmt=cfg["date_format"],
                    now=now,
                )

            tpl = cfg["template"]
            if not tpl:
                # 若规则仅配置了 prefix/suffix/subfolder/replaceRules 未写 template，沿用默认命名排布结果
                tpl_body = self._render_default_body(
                    self._store.get_default_naming(),
                    variables,
                    counter_cb=counter_cb,
                )
            else:
                tpl_body = evaluate_template(
                    tpl,
                    variables,
                    counter_cb=counter_cb,
                    default_scope=counter_cfg.scope,
                    default_start=counter_cfg.start,
                    default_step=counter_cfg.step,
                    default_pad=counter_cfg.pad,
                    default_date_fmt=cfg["date_format"],
                    now=now,
                )

            prefix_s = evaluate_template(
                cfg["prefix"], variables, counter_cb=counter_cb,
                default_scope=counter_cfg.scope, default_start=counter_cfg.start,
                default_step=counter_cfg.step, default_pad=counter_cfg.pad,
                default_date_fmt=cfg["date_format"], now=now,
            ) if cfg["prefix"] else ""
            suffix_s = evaluate_template(
                cfg["suffix"], variables, counter_cb=counter_cb,
                default_scope=counter_cfg.scope, default_start=counter_cfg.start,
                default_step=counter_cfg.step, default_pad=counter_cfg.pad,
                default_date_fmt=cfg["date_format"], now=now,
            ) if cfg["suffix"] else ""

            combined = f"{prefix_s}{tpl_body}{suffix_s}"
            if not combined.strip(cfg["separator"] + " "):
                fb = cfg.get("fallback") or "system"
                combined = default_base if fb == "system" else evaluate_template(
                    fb, variables, counter_cb=counter_cb,
                    default_scope=counter_cfg.scope, default_start=counter_cfg.start,
                    default_step=counter_cfg.step, default_pad=counter_cfg.pad,
                    default_date_fmt=cfg["date_format"], now=now,
                )

            final_name = _apply_post_processing(combined, cfg=cfg, default_name=default_base)

            # 子目录安全计算
            sub_segments: List[str] = []
            if cfg.get("subfolder"):
                rendered_sub = evaluate_template(
                    cfg["subfolder"], variables, counter_cb=counter_cb,
                    default_scope=counter_cfg.scope, default_start=counter_cfg.start,
                    default_step=counter_cfg.step, default_pad=counter_cfg.pad,
                    default_date_fmt=cfg["date_format"], now=now,
                )
                if rendered_sub.strip("/\\ "):
                    sub_segments.append(rendered_sub.strip("/\\ "))
            if col_flag and cfg.get("collection_subfolder") and collection_title:
                rendered_col_dir = evaluate_template(
                    cfg.get("collection_dir_template") or "{collectionTitle}", variables,
                    counter_cb=counter_cb, default_scope=counter_cfg.scope,
                    default_start=counter_cfg.start, default_step=counter_cfg.step,
                    default_pad=counter_cfg.pad, default_date_fmt=cfg["date_format"], now=now,
                )
                clean_col_dir = _clean_optional_segment(rendered_col_dir, max_len=80)
                if clean_col_dir:
                    sub_segments.append(clean_col_dir)

            out_dir = ""
            if sub_segments:
                root = Path(core_config.config.resolve_download_dir(download_type)).resolve()
                resolved_dir = resolve_safe_subpath(root, "/".join(sub_segments))
                out_dir = str(resolved_dir)

            if media_type == "cover" and not final_name.endswith("_cover"):
                final_name = f"{final_name}_cover"

            return {
                "filename": final_name,
                "outputDirOverride": out_dir,
                "source": "rule",
                "ruleId": matched_rule.id,
                "ruleName": matched_rule.name,
            }

        # 2) 默认命名（手动优先级排布）
        default_cfg = self._store.get_default_naming()
        if default_cfg.enabled:
            seq_cache: Dict[str, str] = {}

            def default_counter(scope: str, start: int, step: int, pad: int) -> str:
                if "global" not in seq_cache:
                    seq_cache["global"] = self._store.next_counter(
                        "default:global", start=start, step=step, pad=pad, consume=consume_counter
                    )
                return seq_cache["global"]

            variables = self._build_variables(
                title=title,
                author=author,
                url=url,
                platform=platform,
                media_id=media_id,
                collection_title=collection_title,
                episode_index=episode_index,
                episode_total=episode_total,
                resolution_label=resolution_label,
                codec=codec,
                ext=ext,
                duration_sec=duration_sec,
                is_collection=col_flag,
                media_type=media_type,
                sep=default_cfg.separator,
                date_fmt="YYYY-MM-DD",
                now=now,
            )
            body = self._render_default_body(default_cfg, variables, counter_cb=default_counter)
            if body:
                final_name = sanitize_filename_segment(body, default=default_base, max_len=default_cfg.max_length)
                if media_type == "cover" and not final_name.endswith("_cover"):
                    final_name = f"{final_name}_cover"
                return {
                    "filename": final_name,
                    "outputDirOverride": "",
                    "source": "default",
                    "ruleId": "",
                    "ruleName": "",
                }

        # 3) 全部字段缺失或默认命名已关闭 -> 使用系统默认命名
        fallback_name = f"{default_base}_cover" if (media_type == "cover" and not default_base.endswith("_cover")) else default_base
        return {
            "filename": fallback_name,
            "outputDirOverride": "",
            "source": "system",
            "ruleId": "",
            "ruleName": "",
        }

    @staticmethod
    def _render_default_body(
        cfg: DefaultNamingConfig,
        variables: Dict[str, Any],
        *,
        counter_cb: Any,
    ) -> str:
        parts: List[str] = []
        for field in cfg.fields:
            if not field.enabled:
                continue
            val = ""
            if field.key == "url":
                val = str(variables.get("urlSafe") or "")
            elif field.key == "seq":
                val = counter_cb("global", 1, 1, 3)
            else:
                val = str(variables.get(field.key) or "")
            val = val.strip()
            if val:
                parts.append(val)
        return cfg.separator.join(parts)


naming_store = NamingStore()
naming_engine = NamingEngine(naming_store)
