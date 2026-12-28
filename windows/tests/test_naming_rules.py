"""Omni Naming Rules（独立命名规则：默认优先级排布 + JSON 合集/普通分离/公用/递增/函数）测试。"""

import json
import pytest
from fastapi.testclient import TestClient

import core.config as core_config
from core.naming import (
    DefaultNamingConfig,
    DefaultNamingField,
    naming_engine,
    naming_store,
    parse_and_validate_naming_json,
)
import omni_server


@pytest.fixture()
def isolated_naming(tmp_path, monkeypatch):
    monkeypatch.setattr(core_config, "CONFIG_FILE", tmp_path / "config.json")
    monkeypatch.setattr(core_config.config, "download_dir", str(tmp_path / "downloads"))
    monkeypatch.setattr(core_config.config, "follow_default_dir", True)
    (tmp_path / "downloads").mkdir(parents=True, exist_ok=True)
    naming_store._loaded_dir = None
    yield tmp_path


def test_default_naming_priority_skip_empty_and_system_fallback(isolated_naming):
    # 默认配置即为：UP名-视频标题-链接
    full = naming_engine.resolve(
        title="4K演示",
        author="极客UP",
        url="https://www.bilibili.com/video/BV1xx411c7mD",
        platform="哔哩哔哩",
        consume_counter=False,
    )
    assert full["source"] == "default"
    assert full["filename"] == "极客UP-4K演示-bilibili.com_video_BV1xx411c7mD"

    # 缺失 UP 名时自动跳过，不出现前导分隔符
    no_author = naming_engine.resolve(
        title="无作者视频",
        author="",
        url="https://www.youtube.com/watch?v=abc123",
        platform="YouTube",
        consume_counter=False,
    )
    assert no_author["filename"] == "无作者视频-youtube.com_watch"

    # 全部启用字段都缺失时回退到默认系统命名
    all_missing = naming_engine.resolve(
        title="",
        author="",
        url="",
        system_fallback="OmniMedia_fallback",
        consume_counter=False,
    )
    assert all_missing["source"] == "system"
    assert all_missing["filename"] == "OmniMedia_fallback"

    # 自定义排布顺序：标题 _ 清晰度 _ 递增序号
    cfg = DefaultNamingConfig(
        enabled=True,
        separator="_",
        fields=[
            DefaultNamingField(key="title", enabled=True),
            DefaultNamingField(key="resolution", enabled=True),
            DefaultNamingField(key="seq", enabled=True),
        ],
    )
    naming_store.update_default_and_settings(default_naming=cfg)
    r1 = naming_engine.resolve(title="Demo", resolution_label="1080p", consume_counter=True)
    r2 = naming_engine.resolve(title="Demo", resolution_label="1080p", consume_counter=True)
    assert r1["filename"] == "Demo_1080p_001"
    assert r2["filename"] == "Demo_1080p_002"


def test_single_json_shared_single_collection_functions_and_counters(isolated_naming):
    raw_json = json.dumps({
        "name": "B站公用+合集分离规则",
        "priority": 10,
        "match": {"platforms": ["哔哩哔哩"]},
        "shared": {
            "separator": "-",
            "variables": {
                "tag": "{upper(platform)}",
                "ep": "{pad(episodeIndex, 3, '0')}",
            },
            "counter": {"scope": "rule", "start": 1, "step": 1, "pad": 3},
            "subfolder": "{platform}",
        },
        "single": {
            "template": "{join('-', tag, default(author, '未知UP'), strip_emoji(title), seq(), hash(url, 6))}",
        },
        "collection": {
            "collectionSubfolder": True,
            "collectionDirTemplate": "{collectionTitle}",
            "template": "{join('-', ep, truncate(clean(title), 20), if_empty(author, '匿名', author), slug('Hello World'))}",
        },
        "overrides": {
            "audio": {
                "template": "AUDIO-{lower(author)}-{coalesce(resolution, 'HQ')}-{seq(4)}",
            }
        },
    }, ensure_ascii=False)

    rules, warns = parse_and_validate_naming_json(raw_json)
    assert not warns
    saved = naming_store.upsert_rule(rules[0])

    # 预览模式不递增真实计数器
    prev = naming_engine.resolve(
        title="🚀 极速演示",
        author="UpA",
        url="https://www.bilibili.com/video/BV1",
        platform="哔哩哔哩",
        is_collection=False,
        consume_counter=False,
    )
    assert prev["source"] == "rule"
    assert "-001-" in prev["filename"]
    assert "🚀" not in prev["filename"]

    # 真实解析递增计数器：001 -> 002
    s1 = naming_engine.resolve(
        title="🚀 极速演示",
        author="UpA",
        url="https://www.bilibili.com/video/BV1",
        platform="哔哩哔哩",
        is_collection=False,
        consume_counter=True,
    )
    s2 = naming_engine.resolve(
        title="第二条",
        author="",
        url="https://www.bilibili.com/video/BV2",
        platform="哔哩哔哩",
        is_collection=False,
        consume_counter=True,
    )
    assert "-001-" in s1["filename"]
    assert "未知UP" in s2["filename"] and "-002-" in s2["filename"]

    # 合集走独立 collection 分支并生成安全子目录
    col = naming_engine.resolve(
        title="入门第一课",
        author="TeacherX",
        url="https://www.bilibili.com/video/BV9?p=2",
        platform="哔哩哔哩",
        collection_title="Python 全套教程",
        episode_index=2,
        episode_total=10,
        is_collection=True,
        consume_counter=True,
    )
    assert col["filename"] == "002-入门第一课-TeacherX-hello-world"
    assert "Python 全套教程" in col["outputDirOverride"]

    # 音频覆盖走 overrides.audio（并复用规则计数器 0003）
    aud = naming_engine.resolve(
        title="OST",
        author="Composer",
        url="https://www.bilibili.com/video/BV3",
        platform="哔哩哔哩",
        download_type="AUDIO_ONLY",
        resolution_label="",
        consume_counter=True,
    )
    assert aud["filename"] == "AUDIO-composer-HQ-0003"
    assert saved.id in naming_store.list_counters() or f"rule:{saved.id}" in naming_store.list_counters()


def test_naming_security_guards_and_api_roundtrip(isolated_naming):
    with pytest.raises(ValueError):
        parse_and_validate_naming_json(json.dumps({"name": "bad", "shared": {"subfolder": "../escape"}}))
    with pytest.raises(ValueError):
        parse_and_validate_naming_json(json.dumps({"name": "cmd", "shared": {"template": "$(calc)"}}))
    with pytest.raises(ValueError):
        parse_and_validate_naming_json(json.dumps({"name": "leak", "shared": {"variables": {"cookie": "SESSDATA=1"}}}))

    client = TestClient(omni_server.app)
    ov = client.get("/api/naming/overview")
    assert ov.status_code == 200
    assert len(ov.json()["functionDocs"]) >= 10
    assert [f["key"] for f in ov.json()["defaultNaming"]["fields"][:3]] == ["author", "title", "url"]

    imp = client.post("/api/naming/rules/import", json={
        "jsonText": json.dumps({"name": "API规则", "shared": {"template": "{join('_', platform, title, counter('global', 10, 2, 4))}"}})
    })
    assert imp.status_code == 200 and imp.json()["importedCount"] == 1
    rid = imp.json()["rules"][0]["id"]

    pr = client.post("/api/naming/preview", json={"platform": "YouTube", "title": "Test", "isCollection": False})
    assert pr.status_code == 200
    assert pr.json()["filename"] == "YouTube_Test_0010"

    assert client.post("/api/naming/counters/reset", json={}).status_code == 200
    assert client.delete(f"/api/naming/rules/{rid}").status_code == 200


def test_missing_or_invalid_tokens_skipped_without_placeholder(isolated_naming):
    # 空白、斜杠、点号等无效作者名直接跳过，绝不填充占位文本或产生残留分隔符
    for bad_author in ("", "   ", "///", "...", "|?*"):
        res = naming_engine.resolve(
            title="纯标题视频",
            author=bad_author,
            url="",
            platform="哔哩哔哩",
            consume_counter=False,
        )
        assert res["filename"] == "纯标题视频", (bad_author, res)
        assert res["source"] == "default"

    # JSON 模板中缺中间项时折叠多余分隔符
    parsed, _ = parse_and_validate_naming_json(json.dumps({
        "name": "直接跳过缺失项",
        "priority": 1,
        "shared": {"separator": "-", "template": "{author} - {title} - {id}"},
    }))
    naming_store.upsert_rule(parsed[0])
    out = naming_engine.resolve(
        title="///",
        author="UP主A",
        media_id="BV123",
        consume_counter=False,
    )
    assert out["filename"] == "UP主A-BV123", out

