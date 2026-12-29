"""OmniCore V2 阶段 2 共享契约、SourceRef 托管模型、R-04 字段回归与四端一致性测试。"""

from __future__ import annotations

import json
import sys
import time
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
WIN_DIR = ROOT / "windows"
SHARED_PY = ROOT / "shared" / "omni_core" / "python"
TOOLS_DIR = ROOT / "tools"
for p in (str(WIN_DIR), str(SHARED_PY), str(TOOLS_DIR)):
    if p not in sys.path:
        sys.path.insert(0, p)

import check_shared_core_sync
from engine.plugin_adapter import plugin_video_to_metadata
from omni_shared_core.errors import numeric_code
from omni_shared_core.operations import (
    OperationRecord,
    OperationState,
    legacy_task_status_to_operation_state,
    make_event_envelope,
    operation_state_to_legacy_task_status,
)
from omni_shared_core.plugin_models import normalize_plugin_manifest
from omni_shared_core.service import OmniCoreService
from omni_shared_core.source_refs import SourceRefStore, is_sensitive_media_url, normalize_plugin_media_v2

CONFORMANCE = ROOT / "shared" / "omni_core" / "conformance"


def test_shared_core_sync_has_zero_drift():
    errors = check_shared_core_sync.check_all()
    assert errors == [], f"共享核心资产漂移: {errors}"


@pytest.mark.parametrize("invalid", [True, False, 1.9, 2.1, None])
def test_api_version_does_not_truncate_malformed_values(invalid):
    fixture = json.loads((CONFORMANCE / "fixtures" / "v2_js_plugin.json").read_text("utf-8"))
    with pytest.raises(ValueError, match="apiVersion"):
        normalize_plugin_manifest({**fixture, "apiVersion": invalid})


def test_explicit_api_version_takes_precedence_over_schema_default():
    fixture = json.loads((CONFORMANCE / "fixtures" / "v2_js_plugin.json").read_text("utf-8"))
    fixture.pop("apiVersion")
    assert normalize_plugin_manifest(fixture)["apiVersion"] == 2
    assert normalize_plugin_manifest({**fixture, "apiVersion": 1})["apiVersion"] == 1


def test_v1_and_v2_manifest_lossless_roundtrip(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    expected = json.loads((CONFORMANCE / "expected" / "v2_manifest_roundtrip.json").read_text("utf-8"))

    # 1. V1 清单兼容加载与默认推导
    v1_raw = json.loads((CONFORMANCE / "fixtures" / "v1_declarative_plugin.json").read_text("utf-8"))
    v1_norm = normalize_plugin_manifest(v1_raw)
    assert v1_norm["schema"] == "omni-plugin/v1"
    for key, val in expected["v1DefaultExpectations"].items():
        assert v1_norm[key] == val

    # 2. V2 全字段清单：导入 -> 存储 -> 导出 -> 再导入，零字段丢失
    v2_raw = json.loads((CONFORMANCE / "fixtures" / "v2_js_plugin.json").read_text("utf-8"))
    svc.import_plugin(v2_raw)
    exported = svc.export_plugin(v2_raw["id"])
    for field_name in expected["requiredPreservedFields"]:
        assert field_name in exported, f"导出丢失字段: {field_name}"
    assert exported["schema"] == "omni-plugin/v2"
    assert exported["apiVersion"] == 2
    assert exported["minCoreVersion"] == "1.0.0"
    assert exported["architectures"] == ["any"]
    assert exported["permissions"] == ["network.domain"]
    assert exported["allowedDomains"] == ["api.example.com", "cdn.example.com"]
    assert exported["dependencies"] == ["ffmpeg"]
    assert exported["resourceProfile"] == "low"
    assert exported["sha256"] == v2_raw["sha256"]
    assert exported["signature"] == v2_raw["signature"]
    assert exported["artifacts"] == v2_raw["artifacts"]

    # 再次导入并核对完全等价
    svc.upsert_plugin(exported)
    re_exported = svc.export_plugin(v2_raw["id"])
    for field_name in expected["requiredPreservedFields"]:
        assert re_exported[field_name] == exported[field_name]

    # 错误码矩阵一致性
    catalog = svc.specs.get_spec("error_catalog")
    for err_name, expected_num in expected["errorNumericCodes"].items():
        assert numeric_code(err_name, catalog=catalog) == expected_num


def test_source_ref_store_and_windows_plugin_adapter_regression_r04():
    fixture = json.loads((CONFORMANCE / "fixtures" / "media_plugin_result.json").read_text("utf-8"))
    expected = json.loads((CONFORMANCE / "expected" / "media_v2_normalized.json").read_text("utf-8"))
    reg = json.loads((CONFORMANCE / "regression" / "windows_plugin_adapter_fields.json").read_text("utf-8"))

    store = SourceRefStore(max_entries=32, default_ttl_sec=60)
    v2 = normalize_plugin_media_v2(
        fixture["rawResult"],
        plugin_id=fixture["pluginId"],
        plugin_version=fixture["pluginVersion"],
        original_url=fixture["originalUrl"],
        platform=fixture["platform"],
        source_store=store,
    )
    assert v2["schemaVersion"] == expected["schemaVersion"]
    assert v2["providerId"] == expected["providerId"]
    assert v2["mediaId"] == expected["mediaId"]
    assert v2["durationMs"] == expected["durationMs"]
    assert v2["durationText"] == expected["durationText"]

    for assertion in expected["formatAssertions"]:
        fmt = v2["formats"][assertion["index"]]
        assert not fmt["formatId"].startswith(("http://", "https://"))
        if "expectedFormatId" in assertion:
            assert fmt["formatId"] == assertion["expectedFormatId"]
        assert fmt["width"] == assertion["width"]
        assert fmt["height"] == assertion["height"]
        assert fmt["fps"] == assertion["fps"]
        assert fmt["container"] == assertion["container"]
        assert fmt["hasVideo"] is assertion["hasVideo"]
        assert fmt["hasAudio"] is assertion["hasAudio"]
        assert fmt["sizeBytes"] == assertion["sizeBytes"]
        assert fmt["sourceRef"].startswith("sr_")

    # 验证 Windows plugin_adapter.py 修复 R-04：字段不再静默丢失、format_id 绝不含 URL、敏感 URL/请求头不泄露
    meta = plugin_video_to_metadata(
        {**fixture["rawResult"], "pluginId": fixture["pluginId"]},
        fixture["originalUrl"],
        fixture["platform"],
        source_store=store,
        plugin_version=fixture["pluginVersion"],
    )
    a = reg["assertions"]
    assert meta.expected_duration_ms == a["expectedDurationMs"]
    assert meta.duration_text == a["durationText"]
    assert meta.provider_id == f"plugin:{fixture['pluginId']}"
    assert len(meta.available_video_formats) == 2

    f0, f1 = meta.available_video_formats[0], meta.available_video_formats[1]
    assert f0.size_bytes == a["firstFormatSizeBytes"]
    assert f0.is_video_only is a["firstFormatIsVideoOnly"]
    assert f0.size_source == "exact"
    assert f0.approximate_size == "50.0 MB"
    assert f1.size_bytes == a["secondFormatSizeBytes"]
    assert f1.is_video_only is a["secondFormatIsVideoOnly"]
    assert f1.dynamic_range == "HDR"

    dumped = json.dumps(meta.model_dump(mode="json", by_alias=True), ensure_ascii=False)
    for opt in meta.available_video_formats:
        assert not opt.format_id.startswith(("http://", "https://"))
        assert opt.source_ref.startswith("sr_")
        resolved = store.resolve(opt.source_ref)
        assert resolved is not None
        assert resolved.media_url.startswith("https://cdn.example.com/")
    assert "topsecret" not in dumped
    assert "secret_header_token" not in dumped
    assert "bad_url_as_id" not in dumped

    # 验证 sourceRef 过期后无法直接 resolve，但可取回 refreshRecipe 重新解析
    short_ref = store.register(
        provider_id="plugin:test",
        media_id="m1",
        platform="网络视频",
        original_url="https://video.example.com/watch/42",
        format_id="1080p",
        media_url="https://cdn.example.com/expiring.mp4?token=abc",
        ttl_sec=1,
    )
    assert is_sensitive_media_url("https://cdn.example.com/expiring.mp4?token=abc")
    rec_raw = store._records[short_ref]
    rec_raw.expires_at_ms = int(time.time() * 1000) - 1000
    assert store.resolve(short_ref) is None
    recipe = store.peek_refresh_recipe(short_ref)
    assert recipe is not None and recipe["originalUrl"] == "https://video.example.com/watch/42"


def test_operation_lifecycle_terminal_immutability_and_capabilities(tmp_path):
    svc = OmniCoreService(target="windows", state_dir=tmp_path)
    caps = svc.get_capabilities()
    assert caps["protocolVersion"] == 2
    assert caps["target"] == "windows"
    for required_cap in (
        "normalizeUrl", "detectPlatform", "extractVideo", "extractAudio",
        "extractImages", "extractProfile", "transformFormats", "planDownload",
        "executeDownload", "processMedia", "verifyOutput", "postProcess",
        "cancelOperation", "getCapabilities",
    ):
        assert required_cap in caps["capabilities"]

    # 取消终态不可被后续异步回调覆盖为 COMPLETED
    op = OperationRecord(operation_id="op_001", capability="executeDownload", task_id="task_1")
    assert op.transition(OperationState.RUNNING, progress=40.0) is True
    assert op.transition(OperationState.CANCELLED, error_code="CANCELLED", error_message="用户取消") is True
    assert op.transition(OperationState.COMPLETED, progress=100.0) is False
    assert op.state == OperationState.CANCELLED
    assert operation_state_to_legacy_task_status(op.state) == "CANCELLED"
    assert legacy_task_status_to_operation_state("PENDING") == OperationState.QUEUED
    assert legacy_task_status_to_operation_state("DOWNLOADING") == OperationState.RUNNING

    ev = make_event_envelope(sequence=1, event_type="operation_state", payload=op.to_dict(), operation_id=op.operation_id, terminal=True)
    assert ev["schemaVersion"] == 2
    assert ev["terminal"] is True
    assert ev["sequence"] == 1

    # 校验 task.schema.json 与 operation.schema.json 对 pluginVersionSnapshot 定义一致，且与 Windows DownloadTask 序列化一致
    from core.models import DownloadTask, DownloadType

    task_schema = json.loads((ROOT / "shared" / "omni_core" / "contracts" / "task.schema.json").read_text("utf-8"))
    op_schema = json.loads((ROOT / "shared" / "omni_core" / "contracts" / "operation.schema.json").read_text("utf-8"))
    assert task_schema["properties"]["pluginVersionSnapshot"] == op_schema["properties"]["pluginVersionSnapshot"]
    assert task_schema["properties"]["pluginVersionSnapshot"]["type"] == ["object", "null"]

    sample_task = DownloadTask(
        id="t_v2",
        url="https://video.example.com/watch/42",
        title="Demo",
        downloadType=DownloadType.VIDEO_WITH_AUDIO,
        sourceRef="sr_0123456789abcdef01234567",
        providerId="plugin:conformance-v2-js",
        pluginVersionSnapshot={"pluginId": "conformance-v2-js", "version": "2.1.0", "sha256": "", "trustLevel": "unverified_local"},
    )
    dumped_task = sample_task.model_dump(mode="json", by_alias=True)
    assert isinstance(dumped_task["pluginVersionSnapshot"], dict)
    assert dumped_task["sourceRef"] == "sr_0123456789abcdef01234567"
    assert dumped_task["providerId"] == "plugin:conformance-v2-js"
