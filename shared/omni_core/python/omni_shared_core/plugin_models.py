"""OmniPlugin v1 插件清单模型、合法性校验与可移植序列化。"""

from __future__ import annotations

import copy
import re
from typing import Any, Optional

from .security import (
    CODE_PLUGIN_KINDS,
    HIGH_PRIVILEGE_KINDS,
    PLUGIN_PERMISSIONS,
    TRUST_LEVELS,
    assert_safe_regex,
    default_permissions_for_kind,
    normalize_allowed_domains,
)

PLUGIN_SCHEMA = "omni-plugin/v1"
PLUGIN_SCHEMA_V2 = "omni-plugin/v2"
SUPPORTED_PLUGIN_SCHEMAS = (PLUGIN_SCHEMA, PLUGIN_SCHEMA_V2)
PLUGIN_ID_RE = re.compile(r"^[a-z0-9][a-z0-9._-]{1,63}$")
PLUGIN_KINDS = ("declarative", "js", "webview_capture", "ytdlp", "python")
PLUGIN_TARGETS = ("windows", "android", "ios")
PLUGIN_RESOURCE_PROFILES = ("low", "standard", "high")
PLUGIN_CAPABILITIES = (
    "beforeAnalyze",
    "normalizeUrl",
    "detectPlatform",
    "extractVideo",
    "extractAudio",
    "extractImages",
    "extractProfile",
    "transformFormats",
    "beforeDownload",
    "planDownload",
    "postProcess",
    "webviewCapture",
)
MAX_SCRIPT_BYTES = 512 * 1024


def default_targets_for_kind(kind: str) -> list[str]:
    if kind in ("declarative", "js", "webview_capture"):
        return ["windows", "android", "ios"]
    if kind in ("ytdlp", "python"):
        return ["windows", "android"]
    return ["windows"]


def default_capabilities_for_kind(kind: str) -> list[str]:
    if kind == "webview_capture":
        return ["webviewCapture"]
    if kind == "ytdlp":
        return ["extractVideo", "extractImages"]
    return ["extractVideo"]


def validate_safe_relative_entry(entry: str) -> str:
    cleaned = str(entry or "").strip().replace("\\", "/")
    if not cleaned:
        return ""
    if cleaned.startswith("/") or ".." in cleaned.split("/") or ":" in cleaned:
        raise ValueError(f"[INVALID_INPUT] 非法插件入口路径: {entry}")
    return cleaned


def normalize_plugin_manifest(raw: Any) -> dict[str, Any]:
    """校验并规范化 OmniPlugin v1 清单字典（禁止非法路径/超长脚本/坏正则）。"""
    if not isinstance(raw, dict):
        raise ValueError("[INVALID_INPUT] 插件清单必须是 JSON 对象")

    schema = str(raw.get("schema") or PLUGIN_SCHEMA).strip()
    if schema not in SUPPORTED_PLUGIN_SCHEMAS:
        raise ValueError(f"[INVALID_INPUT] 不支持的插件 schema: {schema}，仅支持 {', '.join(SUPPORTED_PLUGIN_SCHEMAS)}")

    default_api_ver = 2 if schema == PLUGIN_SCHEMA_V2 else 1
    try:
        requested = raw.get("apiVersion", default_api_ver)
        if isinstance(requested, bool) or not isinstance(requested, (int, str)):
            raise ValueError
        api_version = int(requested)
    except (TypeError, ValueError) as exc:
        raise ValueError("[INVALID_INPUT] apiVersion 必须是整数") from exc
    if api_version not in (1, 2):
        raise ValueError(f"[INVALID_INPUT] 不支持的 apiVersion: {api_version}")

    min_core_version = str(raw.get("minCoreVersion") or "1.0.0").strip()[:40] or "1.0.0"

    raw_archs = raw.get("architectures")
    if raw_archs is None:
        norm_archs = ["any"]
    elif isinstance(raw_archs, list):
        norm_archs = [str(a).strip().lower() for a in raw_archs if str(a or "").strip()] or ["any"]
    else:
        raise ValueError("[INVALID_INPUT] architectures 必须是字符串数组")

    raw_deps = raw.get("dependencies")
    if raw_deps is None:
        norm_deps: list[str] = []
    elif isinstance(raw_deps, list):
        norm_deps = list(dict.fromkeys(str(d).strip() for d in raw_deps if str(d or "").strip()))
    else:
        raise ValueError("[INVALID_INPUT] dependencies 必须是字符串数组")

    resource_profile = str(raw.get("resourceProfile") or "standard").strip().lower()
    if resource_profile not in PLUGIN_RESOURCE_PROFILES:
        resource_profile = "standard"

    raw_artifacts = raw.get("artifacts")
    if raw_artifacts is not None and not isinstance(raw_artifacts, dict):
        raise ValueError("[INVALID_INPUT] artifacts 必须是 JSON 对象")

    sha256_val = str(raw.get("sha256") or "").strip().lower()
    if sha256_val and not re.fullmatch(r"[0-9a-f]{64}", sha256_val):
        raise ValueError("[INVALID_INPUT] sha256 须为 64 位小写十六进制字符串")

    signature_val = str(raw.get("signature") or "").strip()[:1024]

    plugin_id = str(raw.get("id") or "").strip().lower()
    if not PLUGIN_ID_RE.fullmatch(plugin_id):
        raise ValueError("[INVALID_INPUT] 插件 id 须为 2-64 位小写字母、数字、点、横线或下划线")

    name = str(raw.get("name") or "").strip()
    if not name or len(name) > 120:
        raise ValueError("[INVALID_INPUT] 插件名称不能为空且不超过 120 字")

    version = str(raw.get("version") or "1.0.0").strip()
    if not version or len(version) > 40:
        raise ValueError("[INVALID_INPUT] 插件版本不能为空且不超过 40 字")

    kind = str(raw.get("kind") or "").strip().lower()
    if kind not in PLUGIN_KINDS:
        raise ValueError(f"[INVALID_INPUT] 不支持的插件类型: {kind}，可选: {', '.join(PLUGIN_KINDS)}")

    try:
        priority = int(raw.get("priority", 200))
    except (TypeError, ValueError) as exc:
        raise ValueError("[INVALID_INPUT] priority 必须是整数") from exc
    priority = max(0, min(1000, priority))

    platforms = raw.get("platforms")
    if platforms is None:
        platforms = ["*"]
    if not isinstance(platforms, list) or not all(isinstance(p, str) and p.strip() for p in platforms):
        raise ValueError("[INVALID_INPUT] platforms 必须是字符串数组")
    platforms = [p.strip() for p in platforms] or ["*"]

    targets = raw.get("targets")
    if targets is None:
        targets = default_targets_for_kind(kind)
    if not isinstance(targets, list) or not targets:
        raise ValueError("[INVALID_INPUT] targets 必须是非空平台数组")
    norm_targets = [str(t).strip().lower() for t in targets if str(t).strip().lower() in PLUGIN_TARGETS]
    if not norm_targets:
        raise ValueError("[INVALID_INPUT] targets 未包含有效端（windows/android/ios）")

    capabilities = raw.get("capabilities")
    if capabilities is None:
        capabilities = default_capabilities_for_kind(kind)
    if not isinstance(capabilities, list):
        raise ValueError("[INVALID_INPUT] capabilities 必须是字符串数组")
    norm_caps = [str(c).strip() for c in capabilities if str(c).strip() in PLUGIN_CAPABILITIES]
    if not norm_caps:
        norm_caps = default_capabilities_for_kind(kind)

    url_patterns = raw.get("urlPatterns") or []
    if not isinstance(url_patterns, list):
        raise ValueError("[INVALID_INPUT] urlPatterns 必须是正则表达式数组")
    validated_patterns: list[str] = []
    for pat in url_patterns:
        pat_str = str(pat or "").strip()
        if not pat_str:
            continue
        validated_patterns.append(assert_safe_regex(pat_str, field_name="urlPatterns"))

    config = raw.get("config")
    if config is None:
        config = {}
    if not isinstance(config, dict):
        raise ValueError("[INVALID_INPUT] config 必须是 JSON 对象")

    entry = validate_safe_relative_entry(raw.get("entry") or "")
    script = raw.get("script")
    if script is not None:
        if not isinstance(script, str):
            raise ValueError("[INVALID_INPUT] script 必须是字符串")
        if len(script.encode("utf-8")) > MAX_SCRIPT_BYTES:
            raise ValueError("[INVALID_INPUT] 插件脚本超过 512KB 上限")

    declarative = raw.get("declarative")
    if kind == "declarative":
        if not isinstance(declarative, dict):
            raise ValueError("[INVALID_INPUT] declarative 插件必须提供 declarative 配置对象")
        mode = str(declarative.get("mode") or "direct_url").strip().lower()
        if mode not in ("direct_url", "http_json", "http_html"):
            raise ValueError(f"[INVALID_INPUT] 不支持的 declarative.mode: {mode}")
        for regex_key in ("titleRegex", "authorRegex", "thumbnailRegex", "mediaUrlRegex", "imageUrlRegex"):
            val = str(declarative.get(regex_key) or "").strip()
            if val:
                assert_safe_regex(val, field_name=f"declarative.{regex_key}")
        declarative = copy.deepcopy(declarative)
        declarative["mode"] = mode
    else:
        declarative = copy.deepcopy(declarative) if isinstance(declarative, dict) else None

    if kind in ("js", "webview_capture", "ytdlp", "python") and not entry and not (script and script.strip()):
        default_entry = "index.js" if kind in ("js", "webview_capture") else "extractor.py"
        entry = default_entry

    # 权限最小化：未显式声明时按插件类型推导默认权限，绝不默认授予 session.request
    raw_perms = raw.get("permissions")
    if raw_perms is None:
        norm_perms = default_permissions_for_kind(kind, declarative)
    else:
        if not isinstance(raw_perms, list):
            raise ValueError("[INVALID_INPUT] permissions 必须是字符串数组")
        norm_perms = []
        for p in raw_perms:
            ps = str(p or "").strip()
            if not ps:
                continue
            if ps not in PLUGIN_PERMISSIONS:
                raise ValueError(f"[INVALID_INPUT] 不支持的插件权限: {ps}")
            if ps not in norm_perms:
                norm_perms.append(ps)

    raw_allowed_domains = raw.get("allowedDomains")
    if raw_allowed_domains is not None and not isinstance(raw_allowed_domains, list):
        raise ValueError("[INVALID_INPUT] allowedDomains 必须是字符串数组")
    norm_allowed_domains = list(normalize_allowed_domains({"allowedDomains": raw_allowed_domains or []}))

    raw_trust = str(raw.get("trustLevel") or "unverified_local").strip().lower()
    if raw_trust not in TRUST_LEVELS:
        raw_trust = "unverified_local"

    # 未显式指定 enabled 时，代码类插件默认禁用（遵循最小权限原则）
    default_enabled = False if kind in CODE_PLUGIN_KINDS else True
    enabled = bool(raw.get("enabled", default_enabled))

    result: dict[str, Any] = {
        "schema": schema,
        "apiVersion": api_version,
        "minCoreVersion": min_core_version,
        "id": plugin_id,
        "name": name,
        "version": version,
        "author": str(raw.get("author") or "User").strip()[:80],
        "description": str(raw.get("description") or "").strip()[:500],
        "kind": kind,
        "enabled": enabled,
        "priority": priority,
        "platforms": platforms,
        "targets": norm_targets,
        "architectures": norm_archs,
        "capabilities": norm_caps,
        "permissions": norm_perms,
        "allowedDomains": norm_allowed_domains,
        "dependencies": norm_deps,
        "resourceProfile": resource_profile,
        "trustLevel": raw_trust,
        "highPrivilege": kind in HIGH_PRIVILEGE_KINDS or "engine.invoke" in norm_perms,
        "urlPatterns": validated_patterns,
        "config": copy.deepcopy(config),
    }
    if raw_artifacts is not None:
        result["artifacts"] = copy.deepcopy(raw_artifacts)
    if sha256_val:
        result["sha256"] = sha256_val
    if signature_val:
        result["signature"] = signature_val
    if "authorized" in raw and isinstance(raw.get("authorized"), bool):
        result["authorized"] = raw["authorized"]
    if entry:
        result["entry"] = entry
    if script is not None:
        result["script"] = script
    if declarative is not None:
        result["declarative"] = declarative
    return result


def matches_plugin(manifest: dict[str, Any], *, url: str, platform: str, capability: str, target: str) -> bool:
    """判断插件是否命中当前端、能力、平台与 URL 模式（同时校验信任与授权门禁）。"""
    if not manifest.get("enabled", False):
        return False
    if str(manifest.get("trustLevel") or "").lower() == "blocked":
        return False
    if manifest.get("kind") in CODE_PLUGIN_KINDS and manifest.get("authorized") is False:
        return False
    if target not in (manifest.get("targets") or []):
        return False
    if capability not in (manifest.get("capabilities") or []):
        return False
    platforms = manifest.get("platforms") or ["*"]
    if "*" not in platforms and platform not in platforms:
        return False
    patterns = manifest.get("urlPatterns") or []
    if patterns:
        matched = False
        for pat in patterns:
            try:
                if re.search(pat, url, re.IGNORECASE):
                    matched = True
                    break
            except re.error:
                continue
        if not matched:
            return False
    return True
