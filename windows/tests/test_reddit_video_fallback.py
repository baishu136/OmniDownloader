"""Reddit API IP 封锁时官方嵌入页视频回退与错误分类测试。"""

from __future__ import annotations

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "windows"))
sys.path.insert(0, str(ROOT / "shared" / "omni_core" / "python"))

import yt_dlp
from omni_shared_core.errors import code as classify_code
from engine import reddit_video
from engine.ytdlp_engine import YtDlpEngine


SAMPLE_EMBED_HTML = """
<html><body>
<a href="/user/Miserable_Peak_7649/">u/Miserable_Peak_7649</a>
<shreddit-player
  src="https://v.redd.it/86vtzvyjmhai1/HLSPlaylist.m3u8?f=sd&amp;v=1"
  poster="https://external-preview.redd.it/poster.jpg?w=640&amp;s=abc"
  packaged-media-json="{&quot;playbackMp4s&quot;:{&quot;duration&quot;:16,&quot;permutations&quot;:[{&quot;source&quot;:{&quot;bitrateBps&quot;:769628,&quot;dimensions&quot;:{&quot;width&quot;:640,&quot;height&quot;:360},&quot;url&quot;:&quot;https://packaged-media.redd.it/86vtzvyjmhai1/pb/m2-res_360p.mp4&quot;,&quot;videoCodec&quot;:&quot;H264&quot;}},{&quot;source&quot;:{&quot;bitrateBps&quot;:2467582,&quot;dimensions&quot;:{&quot;width&quot;:1280,&quot;height&quot;:720},&quot;url&quot;:&quot;https://packaged-media.redd.it/86vtzvyjmhai1/pb/m2-res_720p.mp4&quot;,&quot;videoCodec&quot;:&quot;H264&quot;}}]}}">
</shreddit-player>
</body></html>
"""


def test_reddit_ip_block_classified_as_access_denied():
    raw = "ERROR: [Reddit] 1ywebfw: Your IP address is unable to access the Reddit API"
    assert classify_code(raw) == "ACCESS_DENIED"
    assert reddit_video.is_reddit_api_blocked(raw) is True


def test_twitch_subscriber_only_classified_accurately():
    denied = "ERROR: [twitch:vod] 2973342439: Your account does not have access to this subscriber-only content"
    unauthed = "ERROR: [twitch:vod] 2973342439: You must be logged into an account that has access to this subscriber-only content."
    assert classify_code(denied) == "ACCESS_DENIED"
    assert classify_code(unauthed) == "AUTH_REQUIRED"


def test_reddit_proxies_inherits_system_proxy_when_config_blank(monkeypatch):
    monkeypatch.setattr(reddit_video.urllib.request, "getproxies", lambda: {"http": "http://127.0.0.1:7890", "https": "http://127.0.0.1:7890"})
    assert reddit_video._proxies("") == {"http": "http://127.0.0.1:7890", "https": "http://127.0.0.1:7890"}
    assert reddit_video._proxies("socks5://127.0.0.1:1080") == {"http": "socks5://127.0.0.1:1080", "https": "socks5://127.0.0.1:1080"}


def test_parse_reddit_embed_html_extracts_formats_and_metadata():
    sub, pid, canonical = reddit_video.extract_reddit_post_ref(
        "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/soft_body_and_cloth_physics_are_basically_solved/?share_id=7wNa"
    )
    assert sub == "r/TopologyAI"
    assert pid == "1ywebfw"
    assert canonical == "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/soft_body_and_cloth_physics_are_basically_solved/"

    parsed = reddit_video.parse_reddit_embed_html(
        SAMPLE_EMBED_HTML,
        pid,
        canonical,
        oembed_title="Soft Body and Cloth Physics",
        oembed_author="Miserable_Peak_7649",
    )
    assert parsed["title"] == "Soft Body and Cloth Physics"
    assert parsed["uploader"] == "Miserable_Peak_7649"
    assert parsed["duration"] == 16.0
    assert parsed["thumbnail"] == "https://external-preview.redd.it/poster.jpg?w=640&s=abc"
    assert parsed["hls_url"] == "https://v.redd.it/86vtzvyjmhai1/HLSPlaylist.m3u8?f=sd&v=1"
    assert len(parsed["packaged_formats"]) == 2
    assert parsed["packaged_formats"][-1]["height"] == 720
    assert parsed["packaged_formats"][-1]["url"].endswith("m2-res_720p.mp4")


def test_ytdlp_engine_falls_back_to_reddit_embed_on_ip_block(monkeypatch):
    YtDlpEngine._cache.clear()
    called = []

    class FakeBlockedYdl:
        params = {"proxy": "http://127.0.0.1:7890", "noplaylist": True}

        def extract_info(self, url, download=False):
            raise yt_dlp.utils.DownloadError(
                "ERROR: [Reddit] 1ywebfw: Your IP address is unable to access the Reddit API"
            )

    def fake_resolve(url, proxy=""):
        called.append((url, proxy))
        return {
            "id": "1ywebfw",
            "title": "Soft Body and Cloth Physics",
            "formats": [{"format_id": "packaged-720p", "ext": "mp4", "height": 720, "url": "https://packaged-media.redd.it/x.mp4"}],
            "extractor": "RedditEmbed",
        }

    monkeypatch.setattr(reddit_video, "resolve_reddit_video", fake_resolve)
    info = YtDlpEngine._resolve(
        "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/soft_body_and_cloth_physics_are_basically_solved/",
        "Reddit",
        FakeBlockedYdl(),
    )
    assert info["id"] == "1ywebfw"
    assert info["extractor"] == "RedditEmbed"
    assert called == [
        (
            "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/soft_body_and_cloth_physics_are_basically_solved/",
            "http://127.0.0.1:7890",
        )
    ]
