"""Tests for unified profile parsing, request guards and Phase 2/3 helpers."""
import asyncio
import base64
import json
import os
from pathlib import Path
import socket
import threading
import time

import pytest

from core.models import DownloadType
from core.profile_models import ImagePost, ProfileError, ProfileParseRequest, ProfileDownloadRequest, ProfileResource
from engine.profile_inputs import (
    PLATFORM_PIXIV,
    PLATFORM_X,
    collect_x_profile,
    detect_profile,
    merge_pixiv_artwork,
    merge_x_page,
    pixiv_artist_index,
    pixiv_artist_resources,
    pixiv_artist_task_specs,
    x_profile_handle,
    x_profile_posts,
    x_profile_task_specs,
)
from engine.request_guard import (
    MetadataCache,
    PIXIV_POLICY,
    PlatformRequestGuard,
    X_POLICY,
    parse_retry_after,
    pixiv_host_kind,
    x_host_kind,
)


def _x_resource(tweet, asset, original=True):
    return ProfileResource(
        id=f"{tweet}:{asset}",
        url=f"https://pbs.twimg.com/media/{asset}?format=jpg&name=orig",
        width=2048, height=3072, original=original, watermark="SERVER_ORIGINAL" if original else "UNCONFIRMED",
    )


def _x_page(cursor="next", images=None, user="42", handle="hazzi_808"):
    if images is None:
        images = [_x_resource(101, "one")]
    return ImagePost(
        platform=PLATFORM_X, url=f"https://x.com/{handle}", contentId=f"x-profile-{user}",
        title="images", author=handle, resources=images, route="x_profile",
        profileUserId=user, profileCursor=cursor, profileComplete=cursor == "",
    )


def _pixiv_pages(artwork_id="102"):
    return [{"width": 3000, "height": 4000, "urls": {
        "original": f"https://i.pximg.net/img-original/img/{artwork_id}_p{index}.png"}} for index in range(2)]


def _pixiv_work(artwork_id="102", illust_type=0):
    return {"id": artwork_id, "userId": "42", "title": "original", "illustType": illust_type,
            "pageCount": 2 if illust_type != 2 else 0, "width": 64, "height": 64,
            "url": f"https://i.pximg.net/img-master/img/{artwork_id}_ugoira0.jpg"}


# ---------------------------------------------------------------------------
# Input validation / pagination / task conversion
# ---------------------------------------------------------------------------
def test_detect_profile_hosts_and_reserved_routes():
    assert x_profile_handle("https://twitter.com/hazzi_808/media") == "hazzi_808"
    for url in ["https://x.com/home", "https://x.com/hazzi_808/status/1",
                "https://x.com.evil.test/hazzi_808", "https://x.com@evil.test/hazzi_808",
                "https://x.com:443/hazzi_808", "https://x.com/u/u"]:
        assert x_profile_handle(url) is None, url
    for url in ["https://www.pixiv.net/users/42", "https://www.pixiv.net/en/users/42/artworks",
                "https://pixiv.net/users/42/manga?x=1"]:
        assert detect_profile(url) == ("pixiv_artist", "42")
    for url in ["https://pixiv.net.evil.test/users/42", "https://www.pixiv.net@evil.test/users/42",
                "https://www.pixiv.net:443/users/42", "https://www.pixiv.net/users/42/bookmarks/artworks",
                "https://www.pixiv.net/artworks/42"]:
        assert detect_profile(url) is None, url


def test_x_pages_deduplicate_and_reject_wrong_user_cursor_or_non_images():
    first = _x_page()
    merged = merge_x_page(first, _x_page("", [_x_resource(101, "one"), _x_resource(102, "two"), _x_resource(103, "one")]))
    assert [r.id for r in merged.resources] == ["101:one", "102:two"]
    assert merged.profile_complete
    assert not merge_x_page(None, _x_page(images=[])).profile_complete
    for action in [
        lambda: merge_x_page(first, _x_page("other", user="99")),
        lambda: merge_x_page(first, _x_page()),
        lambda: merge_x_page(None, _x_page(images=[_x_resource(1, "one").model_copy(update={"url": "https://video.twimg.com/video.mp4"})])),
        lambda: merge_x_page(None, _x_page().model_copy(update={"profile_cursor": "", "profile_complete": False})),
    ]:
        with pytest.raises(ProfileError):
            action()
    posts = x_profile_posts(_x_page(images=[_x_resource(101, "one"), _x_resource(101, "two"), _x_resource(102, "three")]))
    assert [post.url for post in posts] == ["https://x.com/hazzi_808/status/101", "https://x.com/hazzi_808/status/102"]
    assert [r.id for r in posts[0].resources] == ["101:one", "101:two"]
    assert posts[0].resources[0].headers["Referer"] == "https://x.com/"


def test_x_collect_resume_bounds_and_cancel():
    async def scenario():
        pages = [_x_page("a"), _x_page("b", []), _x_page("", [_x_resource(102, "two")])]
        calls = []
        index = [0]

        def load(cursor, user):
            calls.append((cursor, user))
            page = pages[index[0]]
            index[0] += 1
            return page

        result = await collect_x_profile(None, load_page=load, page_delay=0)
        assert calls == [("", ""), ("a", "42"), ("b", "42")]
        assert len(result.resources) == 2 and result.profile_complete

        saved = None

        async def on_page(page):
            nonlocal saved
            saved = page

        count = [0]

        def flaky(cursor, user):
            if count[0] == 0:
                count[0] += 1
                return _x_page("a")
            raise ProfileError("RATE_LIMITED", "fixture")

        with pytest.raises(ProfileError):
            await collect_x_profile(None, load_page=flaky, on_page=on_page, page_delay=0)
        assert saved.profile_cursor == "a" and not saved.profile_complete
        resumed_calls = []

        def resume_load(cursor, user):
            resumed_calls.append((cursor, user))
            return _x_page("", [_x_resource(102, "two")])

        resumed = await collect_x_profile(saved, load_page=resume_load, page_delay=0)
        assert resumed_calls == [("a", "42")] and len(resumed.resources) == 2 and resumed.profile_complete
        bounded = await collect_x_profile(None, page_limit=1, load_page=lambda c, u: _x_page("a"), page_delay=0)
        assert bounded.profile_cursor == "a" and not bounded.profile_complete

    asyncio.run(scenario())


def test_x_task_specs_group_by_status_and_archive():
    profile = _x_page(images=[_x_resource(101, "one"), _x_resource(101, "two"), _x_resource(102, "three")])
    specs = x_profile_task_specs(profile, ["101:one", "101:two", "102:three"], True, prefix="p1")
    assert len(specs) == 2
    assert all(spec["download_type"] == DownloadType.IMAGE_ZIP for spec in specs)
    assert all(spec["url"].startswith("https://x.com/hazzi_808/status/") for spec in specs)
    singles = x_profile_task_specs(profile, ["101:one", "102:three"], False, prefix="p2")
    assert len(singles) == 2 and all(s["download_type"] == DownloadType.IMAGE for s in singles)
    with pytest.raises(ProfileError):
        x_profile_task_specs(profile, ["999:missing"], False)
    # Task IDs are deterministic across repeated planning with the same prefix.
    again = x_profile_task_specs(profile, ["101:one", "102:three"], False, prefix="p2")
    assert [s["task_id"] for s in singles] == [s["task_id"] for s in again]


def test_pixiv_artist_validation_resources_ugoira_and_tasks():
    assert pixiv_artist_index({"illusts": {"101": None, "99999999999999999999": None},
                               "manga": {"102": None, "101": None}, "novels": {"999": None}}) == \
        ["99999999999999999999", "102", "101"]
    assert pixiv_artist_index({"illusts": [], "manga": {}}) == []
    with pytest.raises(ProfileError):
        pixiv_artist_index({})
    pages = _pixiv_pages()
    preview = "https://i.pximg.net/c/540x540_70/img-master/img/102_p0_master1200.jpg"
    pages[0]["urls"]["small"] = preview
    resources = pixiv_artist_resources("102", "42", _pixiv_work(), pages)
    assert [r.id for r in resources] == ["102:p0", "102:p1"]
    assert resources[0].preview_url == preview and resources[0].original
    catalog = ImagePost(platform=PLATFORM_PIXIV, url="https://www.pixiv.net/users/42",
                        contentId="pixiv-user-42", title="Artist", author="author", route="pixiv_artist",
                        artistUserId="42", artistArtworkIds=["102", "101"], artistComplete=False)
    first = merge_pixiv_artwork(catalog, "102", resources)
    assert first.artist_offset == 1 and not first.artist_complete
    with pytest.raises(ProfileError):
        merge_pixiv_artwork(first, "102", resources)
    animation_body = {"originalSrc": "https://i.pximg.net/img-zip-ugoira/img/101_ugoira1920x1080.zip",
                      "frames": [{"file": "0.jpg", "delay": 40}, {"file": "1.jpg", "delay": 120}]}
    animated = pixiv_artist_resources("101", "42", _pixiv_work("101", 2), animation_body)
    assert animated[0].id == "101:ugoira" and animated[0].kind == "UGOIRA" and not animated[0].original
    with pytest.raises(ProfileError):
        pixiv_artist_resources("101", "42", _pixiv_work("101", 2),
                               {**animation_body, "originalSrc": "https://evil.test/101_ugoira.zip"})
    bad_frames = {"originalSrc": animation_body["originalSrc"], "frames": [{"file": "0.jpg", "delay": 0}]}
    with pytest.raises(ProfileError):
        pixiv_artist_resources("101", "42", _pixiv_work("101", 2), bad_frames)
    complete = merge_pixiv_artwork(first, "101", animated)
    assert complete.artist_complete
    ids = [r.id for r in complete.resources]
    normal = pixiv_artist_task_specs(complete, ids, False, prefix="fixture")
    assert len(normal) == 3
    assert sum(1 for s in normal if s["download_type"] == DownloadType.IMAGE) == 2
    assert any(s["download_type"] == DownloadType.GIF for s in normal)
    assert all(s["url"].startswith("https://www.pixiv.net/artworks/") for s in normal)
    for fmt in ("ugoira_gif", "ugoira_mp4", "ugoira_zip"):
        planned = pixiv_artist_task_specs(complete, ids, True, fmt, prefix="fixture")
        assert len(planned) == 2 and sum(1 for s in planned if s["download_type"] == DownloadType.IMAGE_ZIP) == 1
        animation = next(s for s in planned if s["media_id"] == "101")
        assert animation["selected_video_format_id"] == fmt and not animation.get("selected_image_ids")
    # Restricted/foreign originals never become downloadable resources.
    invalid_urls = [
        "https://i.pximg.net/img-original/img/102-8b2d018ecd2666ccd6e4f7beefc952d8_p1.png",
        "https://i.pximg.net/img-master/img/102-8b2d018ecd2666ccd6e4f7beefc952d8_p0.png",
        "https://i.pximg.net.evil.test/img-original/img/102_p0.png",
    ]
    for url in invalid_urls:
        body = [{"width": 1, "height": 1, "urls": {"original": url}}]
        with pytest.raises(ProfileError):
            pixiv_artist_resources("102", "42", {**_pixiv_work(), "pageCount": 1}, body)
    limited = [{"width": 1, "height": 1, "urls": {"original": "https://s.pximg.net/common/images/limit_mypixiv.png"}}]
    with pytest.raises(ProfileError) as caught:
        pixiv_artist_resources("102", "42", {**_pixiv_work(), "pageCount": 1}, limited)
    assert caught.value.code == "AUTH_REQUIRED"


# ---------------------------------------------------------------------------
# Request guards and cache
# ---------------------------------------------------------------------------
def test_platform_guards_isolated_pacing_retry_after_and_warning_lifecycle(tmp_path):
    clock = [10_000]
    def sleep(ms):
        clock[0] += int(ms * 1000)
    directory = tmp_path / "guards"
    def x_guard():
        return PlatformRequestGuard(directory, X_POLICY, lambda: clock[0], sleep)
    x_guard().acquire("api")
    x_guard().acquire("media")
    assert clock[0] == 10_250
    x_guard().acquire("image")
    x_guard().acquire("image")
    assert clock[0] == 11_500
    x_guard().acquire("api")
    assert clock[0] == 12_000
    assert parse_retry_after("120", 0) == 120_000
    assert parse_retry_after("Thu, 01 Jan 1970 00:02:00 GMT", 0) == 120_000
    assert parse_retry_after("invalid", 0) == 0 and parse_retry_after("1.5", 0) == 0
    assert x_host_kind("api.x.com") == "api" and x_host_kind("pbs.twimg.com") == "image"
    assert x_host_kind("video.twimg.com") == "media" and x_host_kind("x.com.evil.test") is None
    assert pixiv_host_kind("www.pixiv.net") == "api" and pixiv_host_kind("i.pximg.net") == "media"

    # Denial without Retry-After blocks through warning state only, not invented 15 minutes.
    now = [1_000_000]
    directory2 = tmp_path / "guards2"
    pixiv = PlatformRequestGuard(directory2, PIXIV_POLICY, lambda: now[0])
    blocked = pixiv.block(401)
    assert blocked["until"] == now[0]
    warning = pixiv.warning()
    assert warning and warning["reason"] == "AUTH_REQUIRED"
    # X remains unblocked while Pixiv is in cooldown.
    PlatformRequestGuard(directory2, X_POLICY, lambda: now[0]).acquire("api")
    # Restart preserves the warning until acknowledged.
    restarted = PlatformRequestGuard(directory2, PIXIV_POLICY, lambda: now[0])
    assert restarted.warning()["warningId"] == warning["warningId"]
    with pytest.raises(ProfileError) as caught:
        restarted.acquire("api")
    assert caught.value.code == "AUTH_REQUIRED"
    assert restarted.acknowledge("wrong-id") is False
    assert restarted.acknowledge(warning["warningId"]) is True
    restarted.acquire("api")
    # Explicit longer server deadline survives acknowledgement.
    restarted.block(429, "20", reset_at="5000")
    state = json.loads((directory2 / "pixiv.json").read_text("utf-8"))
    assert state["until"] == 5_000_000
    with pytest.raises(ProfileError) as caught:
        restarted.acquire("media")
    assert caught.value.code == "RATE_LIMITED"


def test_guard_corrupt_state_fails_closed_and_legacy_migration_keeps_only_long_deadline(tmp_path):
    directory = tmp_path / "corrupt"
    directory.mkdir()
    path = directory / "pixiv.json"
    path.write_text("broken", encoding="utf-8")
    clock = [10_000]
    guard = PlatformRequestGuard(directory, PIXIV_POLICY, lambda: clock[0])
    with pytest.raises(ProfileError):
        guard.acquire("api")
    repaired = json.loads(path.read_text("utf-8"))
    assert repaired["until"] == 0 and repaired["warningPending"] is True
    with pytest.raises(ProfileError):
        guard.acquire("api")
    clock[0] += 1000
    assert json.loads(path.read_text("utf-8"))["until"] == repaired["until"]

    for duration, remains in ((900_000, False), (3_600_000, True)):
        legacy_dir = tmp_path / f"legacy-{duration}"
        legacy_dir.mkdir()
        clock2 = 1_000_000
        (legacy_dir / "pixiv.json").write_text(json.dumps({
            "until": clock2 + duration, "lastFailure": clock2, "strikes": 1, "reason": "RATE_LIMITED"}))
        legacy = PlatformRequestGuard(legacy_dir, PIXIV_POLICY, lambda: clock2)
        warning = legacy.warning()
        assert warning is not None
        assert warning["until"] == (clock2 + duration if remains else 0)
        legacy.acknowledge(warning["warningId"])
        if remains:
            with pytest.raises(ProfileError):
                legacy.acquire("api")
        else:
            legacy.acquire("api")


def test_metadata_cache_bounded_ttl_and_header_detection(tmp_path):
    clock = [100.0]
    cache = MetadataCache(now=lambda: clock[0], ttl_seconds=180, max_entries=2, max_bytes=100)
    key_a = MetadataCache.key("https://www.pixiv.net/ajax/illust/42", "PHPSESSID=a", "http://proxy")
    key_b = MetadataCache.key("https://www.pixiv.net/ajax/illust/42", "PHPSESSID=b", "http://proxy")
    assert key_a != key_b
    cache.put(key_a, b'{"error":false,"body":{}}')
    assert cache.get(key_a) is not None
    assert cache.get(key_b) is None
    cache.put(key_b, b'{"error":false}')
    cache.put("third", b"x")
    assert cache.stats()["entries"] == 2
    clock[0] += 181
    assert cache.get(key_a) is None
    cache.put("too-large", b"x" * 101)
    assert cache.get("too-large") is None


# ---------------------------------------------------------------------------
# Unified profile service lifecycle
# ---------------------------------------------------------------------------
def _state_service(tmp_path, name):
    import core.config as cfg
    from engine.profile_service import ProfileService
    return ProfileService(tmp_path / name)


def test_profile_service_x_incremental_wait_resume_reuse_and_idempotent_tasks(tmp_path, monkeypatch):
    from core.task_manager import task_manager
    import engine.profile_service as mod

    async def scenario():
        service = _state_service(tmp_path, "profiles-x.bin")
        service.page_delay = 0
        calls = []
        pages = [
            _x_page("cursor-a", [_x_resource(101, "one")], handle="demo"),
            _x_page("", [_x_resource(101, "one"), _x_resource(102, "two")], handle="demo"),
        ]
        fail = [True]

        def loader(handle, **kwargs):
            calls.append((handle, kwargs["cursor"], kwargs["expected_user"]))
            if len(calls) == 1:
                return pages[0]
            if fail[0]:
                fail[0] = False
                from engine.request_guard import guard_registry
                guard_registry.guard("x").block(401)
                raise ProfileError("AUTH_REQUIRED", "fixture warning")
            return pages[1]

        service.x_page_loader = loader
        job = await service.create_job(ProfileParseRequest(url="https://x.com/demo"))
        dup = await service.create_job(ProfileParseRequest(url="https://x.com/demo/media"))
        assert dup["id"] == job["id"]
        await service.workers[job["id"]]
        got = service.get_job(job["id"])
        assert got["status"] == "waiting" and got["errorCode"] == "AUTH_REQUIRED"
        assert len(got["resources"]) == 1 and got["cursor"] == "cursor-a"
        assert got["resources"][0]["previewUrl"].startswith("/api/media/thumb?")
        from engine.request_guard import guard_registry
        warning = guard_registry.guard("x").warning()
        assert service.acknowledge_guard("x", warning["warningId"])["acknowledged"]
        await service.resume_job(job["id"])
        await service.workers[job["id"]]
        got = service.get_job(job["id"])
        assert got["status"] == "completed" and got["complete"] and len(got["resources"]) == 2
        assert calls == [("demo", "", ""), ("demo", "cursor-a", "42"), ("demo", "cursor-a", "42")]
        cached = await service.create_job(ProfileParseRequest(url="https://x.com/demo"))
        assert cached["id"] == job["id"] and len(calls) == 3
        result = await service.create_download_tasks(
            job["id"], ProfileDownloadRequest(selectedIds=["101:one", "102:two"], archive=True, animationFormat="ugoira_gif"))
        assert result["count"] == 2 and not result["idempotent"]
        repeat = await service.create_download_tasks(
            job["id"], ProfileDownloadRequest(selectedIds=["102:two", "101:one"], archive=True, animationFormat="ugoira_gif"))
        assert repeat["idempotent"] and repeat["taskIds"] == result["taskIds"]
        for tid in result["taskIds"]:
            task = task_manager.get_task(tid)
            assert task is not None and task.download_type == DownloadType.IMAGE_ZIP
            assert task.image_platform == PLATFORM_X and task.id == tid
            task_manager.tasks.pop(tid, None)
        # Reload completed/cached state from encrypted persistence.
        await service.flush()
        restored = _state_service(tmp_path, "profiles-x.bin")
        restored_job = restored.get_job(job["id"])
        assert restored_job["status"] == "completed" and len(restored_job["resources"]) == 2
        assert b"pbs.twimg.com" not in (tmp_path / "profiles-x.bin").read_bytes()
        await service.shutdown()
        await restored.shutdown()

    asyncio.run(scenario())


def test_profile_service_pixiv_incremental_resume_and_account_isolation(tmp_path, monkeypatch):
    import core.config as cfg

    async def scenario():
        service = _state_service(tmp_path, "profiles-p.bin")
        service.page_delay = 0
        created_clients = []

        class FakeClient:
            def __init__(self, user, **kwargs):
                self.user = user
                self.http = None
                self.closed = False
                self.fail_at = None
                created_clients.append(self)

            def profile_and_index(self):
                return ImagePost(
                    platform=PLATFORM_PIXIV, url=f"https://www.pixiv.net/users/{self.user}",
                    contentId=f"pixiv-user-{self.user}", title="Artist 的作品", author="Artist",
                    route="pixiv_artist", artistUserId=self.user,
                    artistArtworkIds=["103", "102", "101"], artistComplete=False)

            def works_batch(self, ids):
                return [(i, _pixiv_work(i, 0)) for i in ids]

            def load_work_resources(self, artwork_id, work):
                if self.fail_at is not None and artwork_id == self.fail_at:
                    self.fail_at = None
                    raise ProfileError("NETWORK_ERROR", "fixture interruption")
                return [ProfileResource(
                    id=f"{artwork_id}:p0",
                    url=f"https://i.pximg.net/img-original/img/{artwork_id}_p0.png",
                    width=10, height=10, original=True, source_title=f"work {artwork_id}",
                    artwork_id=artwork_id)]

            def close(self):
                self.closed = True

        service.pixiv_client_factory = lambda user, **kwargs: FakeClient(user, **kwargs)
        job = await service.create_job(ProfileParseRequest(url="https://www.pixiv.net/users/42"))
        await service.workers[job["id"]]
        got = service.get_job(job["id"])
        assert got["status"] == "completed" and got["processedWorks"] == 3
        assert [r["id"] for r in got["resources"]] == ["103:p0", "102:p0", "101:p0"]
        assert got["protection"]["status"]["id"] == "pixiv"
        await service.flush()
        # Restart retains partial/complete state; running jobs recover as resumable.
        restored = _state_service(tmp_path, "profiles-p.bin")
        assert restored.get_job(job["id"])["status"] == "completed"
        await service.shutdown()
        await restored.shutdown()

        # Account selection changes scope and fails if the selected cookie profile disappears.
        isolated = _state_service(tmp_path, "profiles-account.bin")
        isolated.page_delay = 0
        isolated.x_page_loader = lambda handle, **kwargs: _x_page("", handle=handle)
        job_a = await isolated.create_job(ProfileParseRequest(url="https://x.com/demo"))
        await isolated.workers[job_a["id"]]
        assert job_a["accountScope"] == "default"
        with pytest.raises(ProfileError) as caught:
            await isolated.create_job(ProfileParseRequest(url="https://x.com/demo", accountId="0" * 32))
        assert caught.value.code == "AUTH_REQUIRED"
        await isolated.shutdown()

    asyncio.run(scenario())


def test_profile_service_cancel_preserves_partial_and_reload_marks_interrupted_recoverable(tmp_path):
    from core.session_store import protect

    async def scenario():
        service = _state_service(tmp_path, "profiles-c.bin")
        service.page_delay = 5.0
        service.x_page_loader = lambda handle, **kwargs: _x_page("next", [_x_resource(101, "one")], handle="slow")
        job = await service.create_job(ProfileParseRequest(url="https://x.com/slow"))
        for _ in range(80):
            if len(service.get_job(job["id"])["resources"]) >= 1:
                break
            await asyncio.sleep(0.01)
        cancelled = await service.cancel_job(job["id"])
        assert cancelled["status"] == "cancelled" and cancelled["canResume"]
        await asyncio.sleep(0.05)
        assert service.get_job(job["id"])["status"] == "cancelled"
        assert len(service.get_job(job["id"])["resources"]) == 1
        await service.flush()
        # Simulate a crash while a job was still resolving.
        snapshot = service._snapshot()
        snapshot["jobs"][0]["status"] = "resolving"
        (tmp_path / "profiles-c.bin").write_bytes(protect(json.dumps(snapshot, ensure_ascii=False).encode()))
        restored = _state_service(tmp_path, "profiles-c.bin")
        recovered = restored.get_job(job["id"])
        assert recovered["status"] == "waiting" and recovered["errorCode"] == "RECOVERED"
        assert recovered["canResume"] and len(recovered["resources"]) == 1
        await restored.resume_job(job["id"])
        restored.page_delay = 0
        restored.x_page_loader = lambda handle, **kwargs: _x_page("", [_x_resource(102, "two")], handle="slow")
        await restored.workers[job["id"]]
        final = restored.get_job(job["id"])
        assert final["status"] == "completed" and len(final["resources"]) == 2
        await service.shutdown()
        await restored.shutdown()

    asyncio.run(scenario())


def test_profile_api_endpoints_guard_status_and_validation(monkeypatch, tmp_path):
    from fastapi.testclient import TestClient
    import omni_server
    from engine.profile_service import ProfileService

    isolated = ProfileService(tmp_path / "api-profiles.bin")
    isolated.page_delay = 0
    isolated.x_page_loader = lambda handle, **kwargs: _x_page("", [_x_resource(101, "one")], handle=handle)
    monkeypatch.setattr(omni_server, "profile_service", isolated) if hasattr(omni_server, "profile_service") else None
    import engine.profile_service as mod
    monkeypatch.setattr(mod, "profile_service", isolated)
    # Endpoint imports profile_service inside each handler, so patching module works.
    with TestClient(omni_server.app) as client:
        bad = client.post("/api/profiles/parse", json={"url": "https://x.com/home"})
        assert bad.status_code == 400 and "NO_MEDIA" in bad.json()["detail"]
        resp = client.post("/api/profiles/parse", json={"url": "https://x.com/demo"})
        assert resp.status_code == 200, resp.text
        job_id = resp.json()["id"]
        for _ in range(100):
            detail = client.get(f"/api/profiles/jobs/{job_id}").json()
            if detail["status"] == "completed":
                break
            time.sleep(0.02)
        assert detail["status"] == "completed"
        assert client.get("/api/profiles/jobs/missing").status_code == 404
        guards = client.get("/api/profiles/guards")
        assert guards.status_code == 200 and {g["status"]["id"] for g in guards.json()} == {"x", "pixiv"}
        tasks = client.post(f"/api/profiles/jobs/{job_id}/tasks", json={
            "selectedIds": ["101:one"], "archive": False, "animationFormat": "ugoira_gif"})
        assert tasks.status_code == 200, tasks.text
        for task in tasks.json()["tasks"]:
            omni_server.task_manager.tasks.pop(task["id"], None)
        assert client.delete(f"/api/profiles/jobs/{job_id}").status_code == 200
    asyncio.run(isolated.shutdown())


# ---------------------------------------------------------------------------
# Phase 2/3 helpers
# ---------------------------------------------------------------------------
class _MiniProxyServer:
    def __init__(self, status="204 No Content", body=b"", delay=0.0):
        self.status = status
        self.body = body
        self.delay = delay
        self.received = []
        self.sock = socket.socket()
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(5)
        self.port = self.sock.getsockname()[1]
        self.running = True
        self.thread = threading.Thread(target=self._run, daemon=True)
        self.thread.start()

    def _run(self):
        self.sock.settimeout(0.2)
        while self.running:
            try:
                conn, _ = self.sock.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._handle, args=(conn,), daemon=True).start()

    def _handle(self, conn):
        try:
            conn.settimeout(1.0)
            data = bytearray()
            while b"\r\n\r\n" not in data and len(data) < 65536:
                chunk = conn.recv(4096)
                if not chunk:
                    break
                data.extend(chunk)
            self.received.append(data.decode("utf-8", "replace"))
            if self.delay:
                time.sleep(self.delay)
            conn.sendall(f"HTTP/1.1 {self.status}\r\nContent-Length: {len(self.body)}\r\nConnection: close\r\n\r\n".encode() + self.body)
        except OSError:
            pass
        finally:
            try:
                conn.close()
            except OSError:
                pass

    def close(self):
        self.running = False
        try:
            self.sock.close()
        except OSError:
            pass
        self.thread.join(timeout=1)


def test_proxy_connectivity_test_uses_requested_route_without_saving_or_cookies(monkeypatch):
    from core.config import config
    from engine.proxy_test import test_proxy, parse_proxy, ProxyConfigError

    assert parse_proxy("") is None
    with pytest.raises(ProxyConfigError):
        parse_proxy("ftp://127.0.0.1:80")
    with pytest.raises(ProxyConfigError):
        parse_proxy("http://127.0.0.1:99999")
    with pytest.raises(ProxyConfigError):
        parse_proxy("http://127.0.0.1:8080/path")
    masked = parse_proxy("http://user:secret@127.0.0.1:7890")
    assert "secret" not in masked.masked and masked.normalized.startswith("http://user:secret@")

    server = _MiniProxyServer(status="204 No Content")
    old_proxy = config.proxy_url
    try:
        config.proxy_url = "http://saved.example:7890"
        result = asyncio.run(test_proxy(f"127.0.0.1:{server.port}", endpoints=[
            {"name": "fixture", "url": "http://not-a-real-host.invalid/probe"},
        ]))
        assert result["valid"] and result["allReachable"]
        assert result["results"][0]["reachable"] and result["results"][0]["message"] == "连接成功"
        assert result["results"][0]["elapsedMs"] >= 0
        assert config.proxy_url == "http://saved.example:7890"
        assert server.received and server.received[0].startswith("HEAD http://not-a-real-host.invalid/probe")
        assert "Cookie" not in server.received[0] and "Authorization" not in server.received[0]
    finally:
        config.proxy_url = old_proxy
        server.close()

    auth_server = _MiniProxyServer(status="407 Proxy Authentication Required")
    try:
        result = asyncio.run(test_proxy(f"http://127.0.0.1:{auth_server.port}", endpoints=[
            {"name": "fixture", "url": "http://unit.test/probe"}]))
        item = result["results"][0]
        assert not item["reachable"] and item["code"] == "PROXY_AUTH"
    finally:
        auth_server.close()

    target_error = _MiniProxyServer(status="503 Service Unavailable")
    try:
        result = asyncio.run(test_proxy(f"http://127.0.0.1:{target_error.port}", endpoints=[
            {"name": "fixture", "url": "http://unit.test/probe"}]))
        item = result["results"][0]
        assert not item["reachable"] and item["code"] == "TARGET_SERVICE"
    finally:
        target_error.close()

    probe = socket.socket()
    probe.bind(("127.0.0.1", 0))
    closed_port = probe.getsockname()[1]
    probe.close()
    result = asyncio.run(test_proxy(f"http://127.0.0.1:{closed_port}", endpoints=[
        {"name": "fixture", "url": "http://127.0.0.1:1/probe"}]))
    item = result["results"][0]
    assert not item["reachable"] and item["code"] in ("PROXY_UNREACHABLE", "CONNECTION_REFUSED")

    slow_server = _MiniProxyServer(status="204 No Content", delay=1.5)
    try:
        result = asyncio.run(test_proxy(f"http://127.0.0.1:{slow_server.port}", endpoints=[
            {"name": "fixture", "url": "http://unit.test/probe"}], timeout=(0.25, 0.25)))
        item = result["results"][0]
        assert not item["reachable"] and item["code"] == "TIMEOUT"
    finally:
        slow_server.close()


def test_http_range_policy_and_image_verifier(tmp_path):
    from engine.http_range import evaluate_range_response, RangeResumeError
    from engine.image_verifier import verify_image_file

    decision = evaluate_range_response(200, None, 0, 100)
    assert not decision.append and decision.total == 100
    decision = evaluate_range_response(206, "bytes 10-19/100", 10, 10)
    assert decision.append and decision.total == 100
    complete = evaluate_range_response(416, "bytes */100", 100, 0)
    assert complete.append and complete.total == 100 and complete.complete
    for code, header, existing, length in [
        (416, "bytes */90", 100, 0), (206, "bytes 5-19/100", 10, 15),
        (206, "bytes 10-19/100", 10, 9), (206, "invalid", 10, 10),
        (206, "bytes 10-100/100", 10, 91), (500, None, 0, 0),
    ]:
        with pytest.raises(RangeResumeError):
            evaluate_range_response(code, header, existing, length)

    gif_bytes = base64.b64decode("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==")
    gif_path = tmp_path / "ok.gif"
    gif_path.write_bytes(gif_bytes)
    result = verify_image_file(gif_path)
    assert result["format"] == "GIF" and result["width"] == 1
    png_bytes = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")
    png_path = tmp_path / "ok.png"
    png_path.write_bytes(png_bytes)
    result = verify_image_file(png_path)
    assert result["format"] == "PNG" and result["width"] == 1 and result["height"] == 1
    broken = tmp_path / "broken.jpg"
    broken.write_bytes(b"\xff\xd8\xff\xe0not-an-image")
    with pytest.raises(RuntimeError) as caught:
        verify_image_file(broken)
    assert "POSTPROCESS_FAILED" in str(caught.value)


def test_local_video_to_gif_success_failure_cleanup_and_cancel(tmp_path, monkeypatch):
    from engine import local_gif
    from engine.ffmpeg_helper import FFmpegHelper
    from core.config import CONFIG_FILE

    gif_bytes = base64.b64decode("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==")
    source = tmp_path / "clip.mp4"
    source.write_bytes(b"fake video bytes" * 100)
    output_dir = tmp_path / "out"

    async def fake_ok(video_path, output_path, max_duration=15):
        assert Path(video_path).is_file()
        assert max_duration == 10
        Path(output_path).write_bytes(gif_bytes)
        return True

    monkeypatch.setattr(FFmpegHelper, "convert_to_gif", staticmethod(fake_ok))
    monkeypatch.setattr(local_gif, "CONFIG_FILE", tmp_path / "state" / "config.json")
    result = asyncio.run(local_gif.convert_local_video_to_gif(
        str(source), output_dir=str(output_dir), max_duration=10))
    assert result["status"] == "success" and Path(result["path"]).is_file()
    assert Path(result["path"]).read_bytes() == gif_bytes
    assert not list((tmp_path / "state").rglob("local-source.video"))

    async def fake_bad(video_path, output_path, max_duration=15):
        Path(output_path).write_bytes(b"not a gif")
        return True

    monkeypatch.setattr(FFmpegHelper, "convert_to_gif", staticmethod(fake_bad))
    with pytest.raises(local_gif.LocalGifError) as caught:
        asyncio.run(local_gif.convert_local_video_to_gif(str(source), output_dir=str(output_dir)))
    assert caught.value.code == "POSTPROCESS_FAILED"
    assert list(output_dir.glob("*.gif")) and len(list(output_dir.glob("*.gif"))) == 1
    assert not list(output_dir.glob("*.part.gif"))

    async def slow_convert(video_path, output_path, max_duration=15):
        await asyncio.sleep(5)
        return True

    monkeypatch.setattr(FFmpegHelper, "convert_to_gif", staticmethod(slow_convert))
    async def cancel_scenario():
        event = asyncio.Event()
        task = asyncio.create_task(local_gif.convert_local_video_to_gif(
            str(source), output_dir=str(output_dir), cancel_event=event))
        await asyncio.sleep(0.05)
        event.set()
        task.cancel()
        with pytest.raises((local_gif.LocalGifError, asyncio.CancelledError)):
            await task
    asyncio.run(cancel_scenario())
    assert not list(output_dir.glob("*.part.gif"))


def test_batch_preparation_parallel_platforms_dedupe_and_removal_tokens():
    from engine.batch_preparation import BatchPreparation, BatchLinkRemoved

    async def scenario():
        finish = asyncio.Event()
        entered = []
        active = [0]
        peak = [0]

        async def resolve(url, token):
            entered.append(url)
            active[0] += 1
            peak[0] = max(peak[0], active[0])
            try:
                await finish.wait()
                return url
            finally:
                active[0] -= 1

        cache = BatchPreparation(resolve)
        urls = ["https://x.com/a/status/1", "https://x.com/a/status/2",
                "https://www.pixiv.net/artworks/1", "https://youtu.be/b"]
        cache.sync(urls)
        await asyncio.sleep(0.02)
        assert set(entered) == {"https://x.com/a/status/1", "https://www.pixiv.net/artworks/1"}
        finish.set()
        first = await cache.await_url(urls[0])
        second = await cache.await_url(urls[0])
        assert first.token == second.token and first.value == urls[0]
        await cache.await_url(urls[1])
        await cache.await_url(urls[2])
        await cache.await_url(urls[3])
        assert peak[0] <= 2
        cache.remove({urls[0]})
        with pytest.raises(BatchLinkRemoved):
            cache.with_current(first, lambda: "late")
        cache.close()

        # Removal/re-add gets a fresh token and rejects the old admission.
        gate = asyncio.Event()
        tokens = []
        async def slow(url, token):
            tokens.append(token)
            if len(tokens) == 1:
                await gate.wait()
            return len(tokens)
        cache2 = BatchPreparation(slow)
        cache2.sync(["https://x.com/a/status/1"])
        await asyncio.sleep(0)
        waiter = asyncio.create_task(cache2.await_url("https://x.com/a/status/1"))
        await asyncio.sleep(0)
        cache2.remove({"https://x.com/a/status/1"})
        cache2.sync(["https://x.com/a/status/1"])
        await asyncio.sleep(0)
        gate.set()
        with pytest.raises(BatchLinkRemoved):
            await waiter
        ready = await cache2.await_url("https://x.com/a/status/1")
        assert len(tokens) == 2 and tokens[0] != tokens[1] and ready.token != tokens[0]
        cache2.close()

    asyncio.run(scenario())


def test_batch_profile_link_waits_for_parse_and_enqueues_tasks(monkeypatch):
    import omni_server
    import engine.profile_service as profile_mod

    created_requests = []

    class FakeProfileService:
        async def wait_for_job(self, job_id, timeout=120.0):
            assert job_id == "profile-job"
            return {"id": job_id, "status": "completed", "stateDetail": "主页解析完成",
                    "resources": [{"id": "101:one"}, {"id": "102:two"}]}

        async def create_download_tasks(self, job_id, req):
            created_requests.append((job_id, req))
            return {"taskIds": ["task-a", "task-b"], "count": 2}

    async def fake_analyze(req):
        return {"kind": "profile", "data": {"id": "profile-job", "status": "completed"}}

    monkeypatch.setattr(profile_mod, "profile_service", FakeProfileService())
    monkeypatch.setattr(omni_server, "analyze_media", fake_analyze)
    ids = asyncio.run(omni_server.enqueue_batch_row(
        {"id": "row-p", "url": "https://x.com/demo"},
        {"type": "VIDEO_WITH_AUDIO", "audio": "mp3", "allEpisodes": False, "clientSource": "winui"},
    ))
    assert ids == ["task-a", "task-b"]
    assert len(created_requests) == 1
    job_id, request = created_requests[0]
    assert job_id == "profile-job" and request.selected_ids == ["101:one", "102:two"]
    assert request.archive is True and request.animation_format == "ugoira_gif"


def test_proxy_test_invalid_input_is_structured_locally():
    from engine.proxy_test import parse_proxy, ProxyConfigError
    for bad in ["http://", "socks4://127.0.0.1:1080", "http://host:70000", "http://host:80/path"]:
        with pytest.raises(ProxyConfigError):
            parse_proxy(bad)
    parsed = parse_proxy("socks5://127.0.0.1:1081")
    assert parsed.normalized == "socks5h://127.0.0.1:1081" and parsed.masked == "socks5h://127.0.0.1:1081"


def test_profile_service_large_incremental_stress_and_repeated_resume(tmp_path):
    from engine.profile_service import ProfileService

    async def scenario():
        service = ProfileService(tmp_path / "profiles-stress.bin")
        service.page_delay = 0
        total_pages = 10
        per_page = 100

        def loader(handle, **kwargs):
            cursor = kwargs.get("cursor") or ""
            page_index = 0 if not cursor else int(cursor.split("-")[-1])
            images = []
            for i in range(per_page):
                n = page_index * per_page + i
                images.append(ProfileResource(
                    id=f"{1000 + n}:m{n}", url=f"https://pbs.twimg.com/media/m{n}?format=jpg&name=orig",
                    width=100, height=100, original=True, watermark="SERVER_ORIGINAL",
                    preview_url=f"https://pbs.twimg.com/media/m{n}?format=jpg&name=small",
                    tweet_id=str(1000 + n)))
            last = page_index + 1 >= total_pages
            return ImagePost(
                platform=PLATFORM_X, url=f"https://x.com/{handle}", contentId="x-profile-99",
                title=f"@{handle} 的图片", author=handle, resources=images, route="x_profile",
                profileUserId="99", profileCursor="" if last else f"cursor-{page_index + 1}",
                profileComplete=last)

        service.x_page_loader = loader
        started = time.monotonic()
        job = await service.create_job(ProfileParseRequest(url="https://x.com/bigprofile"))
        await service.workers[job["id"]]
        elapsed = time.monotonic() - started
        got = service.get_job(job["id"])
        assert got["status"] == "completed" and got["complete"]
        assert len(got["resources"]) == 1000 and got["totalResources"] == 1000
        assert len({r["id"] for r in got["resources"]}) == 1000
        assert elapsed < 15, elapsed
        # Streaming update merge/dedupe under repeated stop/resume cycles stays consistent.
        service.page_delay = 5.0
        partial_pages = [0]
        def slow_loader(handle, **kwargs):
            cursor = kwargs.get("cursor") or ""
            idx = 0 if not cursor else int(cursor.split("-")[-1])
            return ImagePost(
                platform=PLATFORM_X, url=f"https://x.com/{handle}", contentId="x-profile-101",
                title="stress", author=handle,
                resources=[ProfileResource(id=f"{2000 + idx}:m{idx}", url=f"https://pbs.twimg.com/media/s{idx}?format=jpg&name=orig", tweet_id=str(2000 + idx))],
                route="x_profile", profileUserId="101",
                profileCursor="" if idx >= 2 else f"cursor-{idx + 1}", profileComplete=idx >= 2)
        service.x_page_loader = slow_loader
        job2 = await service.create_job(ProfileParseRequest(url="https://x.com/stopslow"))
        for _ in range(100):
            if len(service.get_job(job2["id"])["resources"]) >= 1:
                break
            await asyncio.sleep(0.01)
        for _ in range(3):
            cancelled = await service.cancel_job(job2["id"])
            assert cancelled["status"] == "cancelled" and cancelled["canResume"]
            await service.resume_job(job2["id"])
            await asyncio.sleep(0.03)
        service.page_delay = 0
        service.x_page_loader = lambda handle, **kwargs: ImagePost(
            platform=PLATFORM_X, url=f"https://x.com/{handle}", contentId="x-profile-101",
            title="stress", author=handle,
            resources=[ProfileResource(id="2002:m2", url="https://pbs.twimg.com/media/s2?format=jpg&name=orig", tweet_id="2002")],
            route="x_profile", profileUserId="101", profileCursor="", profileComplete=True)
        await service.resume_job(job2["id"])
        for _ in range(200):
            if service.workers.get(job2["id"]) is None:
                break
            await asyncio.sleep(0.01)
        final = service.get_job(job2["id"])
        assert final["status"] == "completed" and final["complete"]
        assert len({r["id"] for r in final["resources"]}) == len(final["resources"])
        await service.shutdown()

    asyncio.run(scenario())


def test_batch_manager_parallel_platforms_and_same_platform_serial(tmp_path, monkeypatch):
    import core.batch_manager as bm_mod

    monkeypatch.setattr(bm_mod, "CONFIG_FILE", tmp_path / "config.json")

    async def scenario():
        manager = bm_mod.BatchManager()
        active = {}
        peak = {}
        active_total = [0]
        peak_total = [0]
        order = []

        async def enqueue(row, options):
            url = row["url"]
            group = manager._platform_group(url)
            active[group] = active.get(group, 0) + 1
            peak[group] = max(peak.get(group, 0), active[group])
            active_total[0] += 1
            peak_total[0] = max(peak_total[0], active_total[0])
            try:
                await asyncio.sleep(0.12)
                order.append(row["id"])
                return ["task-" + row["id"]]
            finally:
                active[group] -= 1
                active_total[0] -= 1

        text = " ".join([
            "https://x.com/a/status/1",
            "https://x.com/a/status/2",
            "https://www.pixiv.net/artworks/1",
            "https://youtu.be/demo",
        ])
        job = manager.create(text, {"type": "VIDEO_WITH_AUDIO"}, enqueue)
        await manager.workers[job["id"]]
        assert [row["status"] for row in job["items"]] == ["QUEUED"] * 4
        assert manager.workers.get(job["id"]) is None
        # Different platforms resolve concurrently; same-platform links stay serialized.
        assert peak_total[0] >= 2, peak_total
        assert all(value == 1 for value in peak.values()), peak
        assert len(order) == 4
        await manager.shutdown()

    asyncio.run(scenario())


def test_pixiv_task_uses_preview_thumb_and_caches_snapshot_for_default_session(tmp_path, monkeypatch):
    from core.config import config
    from core.models import DownloadType
    from core.profile_models import ProfileDownloadRequest, ProfileParseJob, ProfileResource
    from core.task_manager import task_manager
    from engine.images import ImageEngine
    from engine.profile_service import ProfileService

    resource_with_preview = ProfileResource(
        id="102:p0",
        url="https://i.pximg.net/img-original/img/2026/12/25/13/14/13/102_p0.png",
        preview_url="https://i.pximg.net/c/540x540_70/img-master/img/2026/12/25/13/14/13/102_p0_master1200.jpg",
        width=1000,
        height=1400,
        original=True,
        watermark="SERVER_ORIGINAL",
        headers={"Referer": "https://www.pixiv.net/"},
        kind="IMAGE",
        source_title="Demo",
        artwork_id="102",
    )
    catalog = ImagePost(
        platform=PLATFORM_PIXIV,
        url="https://www.pixiv.net/users/42",
        contentId="pixiv-user-42",
        title="Artist 的作品",
        author="Artist",
        route="pixiv_artist",
        artistUserId="42",
        artistArtworkIds=["102"],
        artistOffset=1,
        artistComplete=True,
        resources=[resource_with_preview],
    )
    specs = pixiv_artist_task_specs(catalog, ["102:p0"], False, prefix="preview-check")
    assert specs[0]["thumbnail_url"] == resource_with_preview.preview_url

    added = []

    async def fake_add_task(**kwargs):
        added.append(kwargs)
        return type("FakeTask", (), {
            "id": kwargs["task_id"],
            "model_dump": lambda self, by_alias=True: {"id": kwargs["task_id"], "url": kwargs["url"]},
        })()

    monkeypatch.setattr(task_manager, "add_task", fake_add_task)
    monkeypatch.setattr(task_manager, "get_task", lambda tid: None)
    monkeypatch.setattr(ImageEngine, "_posts", {})

    async def scenario():
        service = ProfileService(store_file=tmp_path / "profiles.bin")
        job_default = ProfileParseJob(
            id="jobdef123",
            url="https://www.pixiv.net/users/42",
            canonicalUrl="https://www.pixiv.net/users/42",
            platform=PLATFORM_PIXIV,
            route="pixiv_artist",
            status="completed",
            title="Artist 的作品",
            author="Artist",
            profileUserId="42",
            artistArtworkIds=["102"],
            artistOffset=1,
            artistComplete=True,
            complete=True,
            resources=[resource_with_preview],
        )
        service.jobs[job_default.id] = job_default
        await service.create_download_tasks(job_default.id, ProfileDownloadRequest(selectedIds=["102:p0"]))
        assert len(ImageEngine._posts) == 1
        cached = next(iter(ImageEngine._posts.values()))[1]
        assert cached["url"] == "https://www.pixiv.net/artworks/102"
        assert cached["resources"][0]["id"] == "102:p0"
        assert added[0]["download_type"] == DownloadType.IMAGE
        assert added[0]["thumbnail_url"] == resource_with_preview.preview_url

        # 自定义账号档案不能写入默认会话共享的 ImageEngine 内存快照
        ImageEngine._posts.clear()
        job_custom = job_default.model_copy(update={"id": "jobcust123", "account_id": "acct-a"})
        service.jobs[job_custom.id] = job_custom
        await service.create_download_tasks(job_custom.id, ProfileDownloadRequest(selectedIds=["102:p0"]))
        assert len(ImageEngine._posts) == 0
        await service.flush()

    asyncio.run(scenario())
