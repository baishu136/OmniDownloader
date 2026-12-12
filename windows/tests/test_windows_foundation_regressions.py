from types import SimpleNamespace
from unittest.mock import Mock
import pytest
import requests
from engine import engine_updater as updater, media_resolver as media, reddit_images as reddit


@pytest.mark.parametrize("current,candidate,expected", [
    ("2026.12.01.dev0", "2026.12.01", True),
    ("2026.12.01", "2026.12.01.dev0", False),
    ("2026.12.01rc1", "2026.12.01", True),
    ("2026.12.01", "2026.12.01.post1", True),
    ("2026.12.01", "2026.12.02.dev0", True),
])
def test_pep440_version_order(current, candidate, expected):
    assert updater.is_newer_version(current, candidate) is expected


@pytest.mark.parametrize("platform", list(media.DOMAINS))
def test_image_session_closed_on_every_route_failure(platform, monkeypatch):
    client = Mock()
    monkeypatch.setattr(media, "session", lambda *_: client)
    def fail(*args, **kwargs):
        raise RuntimeError("resolver failed")
    for name in ("resolve_pixiv", "resolve_douyin", "resolve_xhs", "resolve_pinterest",
                 "resolve_kuaishou_images", "resolve_bilibili_images", "resolve_instagram_images",
                 "resolve_facebook_images", "resolve_weibo_images", "resolve_twitter_images"):
        monkeypatch.setattr(media, name, fail)
    for module, name in (("tiktok_images", "resolve_tiktok_images"), ("reddit_images", "resolve_reddit_images"),
                         ("youtube_images", "resolve_youtube_images"), ("heybox_images", "resolve_heybox_images")):
        monkeypatch.setattr(__import__("engine." + module, fromlist=[name]), name, fail)
    with pytest.raises(RuntimeError, match="resolver failed"):
        media.resolve_images("https://example.invalid/post", platform)
    client.close.assert_called_once()


@pytest.mark.parametrize("error", [AttributeError("private method removed"), RuntimeError("upstream failed")])
def test_weibo_private_interface_falls_back(error, monkeypatch):
    import yt_dlp
    from engine import weibo_images
    engine = Mock()
    engine.get_info_extractor.return_value._weibo_download_json.side_effect = error
    context = Mock()
    context.__enter__ = Mock(return_value=engine)
    context.__exit__ = Mock(return_value=False)
    monkeypatch.setattr(yt_dlp, "YoutubeDL", lambda *_: context)
    calls = []
    def resolve(*args, fetch_status=None, **kwargs):
        calls.append(fetch_status is not None)
        if fetch_status:
            fetch_status("1234")
        return "direct endpoint result"
    monkeypatch.setattr(weibo_images, "resolve_weibo_images", resolve)
    assert media.resolve_weibo_images(Mock(), "url") == "direct endpoint result"
    assert calls == [True, False]


def test_reddit_share_network_error_is_classified():
    def page(*_):
        raise requests.ConnectionError("offline")
    with pytest.raises(media.MediaError) as exc:
        reddit.resolve_reddit_images(Mock(), "https://www.reddit.com/r/pics/s/abcDEF", page=page,
                                     resource=Mock(), MediaError=media.MediaError)
    assert exc.value.code == "NETWORK_ERROR"


def test_reddit_original_uses_hostname():
    resource = Mock(side_effect=lambda *a, **kw: {"original": a[5]})
    post = {"url": "https://evil.invalid/i.redd.it/picture.jpg", "post_hint": "image",
            "preview": {"images": [{"source": {"url": "https://preview.redd.it/p.jpg"}}]}}
    result = reddit._single_image_resources(post, "1234", resource)
    assert result[0]["original"] is False


@pytest.mark.parametrize("wheel_key,package", [("ejsWheel", "yt_dlp_ejs"), ("ytDlpWheel", "yt_dlp")])
def test_single_wheel_install_renames_into_existing_parent(tmp_path, monkeypatch, wheel_key, package):
    from pathlib import Path
    import shutil
    info = {"updateAvailable": True, "currentYtDlp": "2026.01.01", "currentEjs": "0.1",
            "latestYtDlp": "2026.12.01", "latestEjs": "0.2",
            wheel_key: {"filename": "test.whl"}}
    monkeypatch.setattr(updater, "check_engine_updates", lambda **_: info)
    monkeypatch.setattr(updater, "_download_verified_wheel", lambda *a, **kw: None)
    def extract(wheel, target):
        (target / package).mkdir()
        (target / package / "__init__.py").write_text("# valid package")
    monkeypatch.setattr(updater, "_safe_extract_wheel", extract)
    monkeypatch.setattr(updater, "_smoke_test_staging", lambda *_: (True, ""))
    move = shutil.move
    moves = []
    def atomic_move(src, dest):
        assert Path(dest).parent.is_dir()
        assert not Path(dest).exists()
        assert Path(src).drive == Path(dest).drive
        moves.append((src, dest))
        return move(src, dest)
    monkeypatch.setattr(updater.shutil, "move", atomic_move)
    result = updater.apply_engine_update(state_dir=tmp_path)
    assert result["status"] == "ready_to_restart"
    assert len(moves) == 1
    assert (Path(moves[0][1]) / package / "__init__.py").is_file()
    from engine import engine_override
    monkeypatch.setattr(engine_override, "_validate_override_import", lambda _: None)
    monkeypatch.setattr(engine_override.sys, "path", list(engine_override.sys.path))
    monkeypatch.setattr(engine_override.sys, "meta_path", list(engine_override.sys.meta_path))
    monkeypatch.setattr(engine_override, "_activated_dir", None)
    assert engine_override.activate_engine_override(tmp_path, force_in_test=True) == str(Path(moves[0][1]).resolve())
