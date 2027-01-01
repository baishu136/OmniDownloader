import json
import sys
from pathlib import Path
from unittest.mock import MagicMock

import pytest
from fastapi.testclient import TestClient

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from core import bilibili_account
from core.batch_manager import links
from core.session_store import sessions
from engine import media_resolver
from engine.media_resolver import MediaError
from engine.platforms import platform
from engine.url_sniffer import UrlSniffer
import omni_server


def _html_with_json(*payloads: dict, extra_head: str = "") -> str:
    scripts = "\n".join(
        f'<script type="application/json">{json.dumps(p, ensure_ascii=False)}</script>'
        for p in payloads
    )
    return f"<html><head>{extra_head}</head><body>{scripts}</body></html>"


def _fake_resp(url: str, text: str, status_code: int = 200):
    resp = MagicMock()
    resp.status_code = status_code
    resp.url = url
    resp.text = text
    resp.iter_content = lambda chunk_size=65536: [text.encode("utf-8")]
    resp.close = lambda: None
    resp.raise_for_status = lambda: None
    return resp


def test_concatenated_urls_split_cleanly_in_sniffer_and_batch():
    joined = (
        "https://www.instagram.com/p/DgaizplNtVA/?hvrq=OTFpNG90c2tjam5o"
        "https://www.instagram.com/p/DgOTNc9zuhx/?evlk=aXh5MW04em04dTF5"
        "https://www.facebook.com/share/p/1CYuJL7Nkh/"
        "https://www.facebook.com/share/p/1CptM9jqrA/"
    )
    extracted = links(joined)
    assert extracted == [
        "https://www.instagram.com/p/DgaizplNtVA/?hvrq=OTFpNG90c2tjam5o",
        "https://www.instagram.com/p/DgOTNc9zuhx/?evlk=aXh5MW04em04dTF5",
        "https://www.facebook.com/share/p/1CYuJL7Nkh/",
        "https://www.facebook.com/share/p/1CptM9jqrA/",
    ]
    assert UrlSniffer.extract_url(joined) == extracted[0]
    assert [platform(u) for u in extracted] == ["Instagram", "Instagram", "Facebook", "Facebook"]


def test_instagram_resolver_ignores_timeline_and_handles_carousel_and_gates(monkeypatch):
    # 单图帖子 + 干扰 timeline
    html_single = _html_with_json(
        {
            "result": {
                "data": {
                    "xig_polaris_media": {
                        "if_not_gated_logged_out": {
                            "__typename": "XIGPolarisImageMedia",
                            "pk": "4042696698440897856",
                            "code": "DgaizplNtVA",
                            "media_type": 1,
                            "original_width": 1264,
                            "original_height": 1248,
                            "caption": {"text": "Loaf party"},
                            "user": {
                                "username": "3munchkies",
                                "polaris_ordered_timeline_connection": {
                                    "edges": [
                                        {
                                            "node": {
                                                "code": "OTHER_POST",
                                                "carousel_media": [
                                                    {
                                                        "pk": "999",
                                                        "media_type": 1,
                                                        "image_versions2": {"candidates": [{"url": "https://scontent.cdninstagram.com/other.jpg"}]},
                                                    }
                                                ],
                                            }
                                        }
                                    ]
                                },
                            },
                            "image_versions2": {
                                "candidates": [
                                    {"url": "https://scontent.cdninstagram.com/v/t51/full.jpg?stp=dst-jpg_e35_tt6"},
                                    {"url": "https://scontent.cdninstagram.com/v/t51/1080.jpg?stp=dst-jpg_e35_s1080x1080_tt6"},
                                ]
                            },
                        }
                    }
                }
            }
        }
    )
    client = MagicMock()
    client.get = lambda url, **kw: _fake_resp("https://www.instagram.com/p/DgaizplNtVA/", html_single)
    monkeypatch.setattr(media_resolver, "session", lambda *a, **kw: client)
    post = media_resolver.resolve_images("https://www.instagram.com/p/DgaizplNtVA/?hvrq=1", "Instagram", cookie_file=None)
    assert post["contentId"] == "DgaizplNtVA"
    assert post["author"] == "3munchkies"
    assert post["title"] == "Loaf party"
    assert len(post["resources"]) == 1
    assert post["resources"][0]["width"] == 1264
    assert "full.jpg" in post["resources"][0]["url"]

    # 多图 Carousel（混排视频滑块自动跳过视频只提图片）
    html_carousel = _html_with_json(
        {
            "result": {
                "data": {
                    "xig_polaris_media": {
                        "if_not_gated_logged_out": {
                            "__typename": "XIGPolarisCarouselMedia",
                            "code": "Car123",
                            "media_type": 8,
                            "user": {"username": "tester"},
                            "caption": {"text": "Multi slide"},
                            "carousel_media": [
                                {
                                    "pk": "111",
                                    "media_type": 1,
                                    "original_width": 1000,
                                    "original_height": 800,
                                    "image_versions2": {"candidates": [{"url": "https://scontent.cdninstagram.com/p1.jpg"}]},
                                },
                                {
                                    "pk": "222",
                                    "media_type": 2,
                                    "is_video": True,
                                },
                                {
                                    "pk": "333",
                                    "media_type": 1,
                                    "original_width": 900,
                                    "original_height": 1200,
                                    "image_versions2": {"candidates": [{"url": "https://scontent.cdninstagram.com/p3.jpg"}]},
                                },
                            ],
                        }
                    }
                }
            }
        }
    )
    monkeypatch.setattr(media_resolver, "session", lambda *a, **kw: _mock_session_with({"p/Car123": html_carousel, "p/Gated1": _html_with_json({"xig_polaris_media": {"if_not_gated_logged_out": None}})}))
    carousel_post = media_resolver.resolve_images("https://www.instagram.com/p/Car123/", "Instagram")
    assert len(carousel_post["resources"]) == 2
    assert [r["id"] for r in carousel_post["resources"]] == ["Car123:111", "Car123:333"]

    # 需登录拦截
    with pytest.raises(MediaError) as exc:
        media_resolver.resolve_images("https://www.instagram.com/p/Gated1/", "Instagram")
    assert exc.value.code == "AUTH_REQUIRED"


def _mock_session_with(route_map: dict[str, str]):
    sess = MagicMock()

    def get(url, **kw):
        for needle, html_text in route_map.items():
            if needle in url:
                return _fake_resp(url, html_text)
        return _fake_resp(url, "<html></html>", status_code=404)

    sess.get = get
    sess.close = lambda: None
    return sess


def test_facebook_resolver_merges_subattachments_and_full_mediaset(monkeypatch):
    post_html = _html_with_json(
        {
            "result": {
                "data": {
                    "node_v2": {
                        "actors": [{"name": "TestAuthor"}],
                        "comet_sections": {
                            "content": {
                                "story": {
                                    "message": {"text": "Album caption line1\nline2"},
                                    "attachments": [],
                                }
                            }
                        },
                        "attachments": [
                            {
                                "styles": {
                                    "attachment": {
                                        "url": "https://www.facebook.com/media/set/?set=pcb.9999&type=1",
                                        "mediaset_token": "pcb.9999",
                                        "all_subattachments": {
                                            "count": 6,
                                            "nodes": [
                                                {
                                                    "media": {
                                                        "__typename": "Photo",
                                                        "id": str(100 + i),
                                                        "viewer_image": {
                                                            "uri": f"https://scontent.fbcdn.net/hi_{i}.jpg",
                                                            "width": 2000,
                                                            "height": 1200,
                                                        },
                                                    }
                                                }
                                                for i in range(5)
                                            ],
                                        },
                                    }
                                }
                            }
                        ],
                    }
                }
            }
        },
        extra_head='<meta property="og:url" content="https://www.facebook.com/groups/1/posts/9999/" />',
    )
    set_html = _html_with_json(
        {
            "result": {
                "data": {
                    "album": {
                        "media": {
                            "edges": [
                                {
                                    "node": {
                                        "__typename": "Photo",
                                        "id": str(100 + i),
                                        "image": {
                                            "uri": f"https://scontent.fbcdn.net/lo_{i}.jpg",
                                            "width": 960,
                                            "height": 600,
                                        },
                                    }
                                }
                                for i in range(6)
                            ]
                        }
                    }
                }
            }
        }
    )

    monkeypatch.setattr(
        media_resolver,
        "session",
        lambda *a, **kw: _mock_session_with(
            {"/media/set/": set_html, "share/p/1Test": post_html, "/posts/9999": post_html}
        ),
    )

    resolved = media_resolver.resolve_images("https://www.facebook.com/share/p/1Test/", "Facebook")
    assert resolved["platform"] == "Facebook"
    assert resolved["contentId"] == "9999"
    assert resolved["author"] == "TestAuthor"
    assert resolved["title"] == "Album caption line1"
    assert len(resolved["resources"]) == 6
    # 前 5 张保留高分辨率 viewer_image，第 6 张由 media/set 自动补全
    assert "hi_0.jpg" in resolved["resources"][0]["url"]
    assert resolved["resources"][0]["width"] == 2000
    assert "lo_5.jpg" in resolved["resources"][5]["url"]
    assert resolved["resources"][5]["width"] == 960


def test_bilibili_account_qr_poll_nav_and_logout(tmp_path, monkeypatch):
    monkeypatch.setattr(sessions, "directory", tmp_path)
    fake_jar_holder = {}

    def make_fake_resp(payload: dict, cookies_dict=None):
        r = MagicMock()
        r.ok = True
        r.status_code = 200
        r.raise_for_status = lambda: None
        r.json = lambda: payload
        jar = MagicMock()
        jar.get_dict = lambda: dict(cookies_dict or {})
        r.cookies = jar
        return r

    class FakeSession:
        def __init__(self, *a, **kw):
            self.headers = {}
            self.proxies = {}
            self.cookies = MagicMock()
            self.cookies.get_dict = lambda: {}
            self.cookies.set = lambda *a, **kw: None

        def __enter__(self):
            return self

        def __exit__(self, *a):
            return False

        def get(self, url, **kw):
            if "qrcode/generate" in url:
                return make_fake_resp(
                    {"code": 0, "data": {"url": "https://passport.bilibili.com/h5-app/passport/login/scan?key=k1", "qrcode_key": "k1"}}
                )
            if "qrcode/poll" in url:
                return fake_jar_holder["poll_resp"]
            if "web-interface/nav" in url:
                return make_fake_resp(
                    {
                        "code": 0,
                        "data": {
                            "isLogin": True,
                            "mid": 12345678,
                            "uname": "OmniTester",
                            "vipStatus": 1,
                            "vipType": 2,
                            "vip": {"label": {"text": "年度大会员"}},
                        },
                    }
                )
            return make_fake_resp({"code": 0, "data": {}})

        def post(self, url, **kw):
            fake_jar_holder["logout_called"] = kw.get("data")
            return make_fake_resp({"code": 0})

    monkeypatch.setattr(bilibili_account, "_build_session", lambda *a, **kw: FakeSession())

    qr = bilibili_account.generate_qrcode()
    assert qr["qrcodeKey"] == "k1"
    assert "passport.bilibili.com" in qr["url"]

    # 等待扫码 / 已扫码 / 已过期
    fake_jar_holder["poll_resp"] = make_fake_resp({"code": 0, "data": {"code": 86101}})
    assert bilibili_account.poll_qrcode("k1")["status"] == "waiting"

    fake_jar_holder["poll_resp"] = make_fake_resp({"code": 0, "data": {"code": 86090}})
    assert bilibili_account.poll_qrcode("k1")["status"] == "scanned"

    fake_jar_holder["poll_resp"] = make_fake_resp({"code": 0, "data": {"code": 86038}})
    assert bilibili_account.poll_qrcode("k1")["status"] == "expired"

    # 扫码确认并校验账号信息
    fake_jar_holder["poll_resp"] = make_fake_resp(
        {
            "code": 0,
            "data": {
                "code": 0,
                "url": "https://passport.biligame.com/crossDomain?DedeUserID=12345678&DedeUserID__ckMd5=abc&SESSDATA=sec%2Csess&bili_jct=csrf123&gourl=https%3A%2F%2Fwww.bilibili.com",
            },
        },
        cookies_dict={"sid": "sid999"},
    )
    res = bilibili_account.poll_qrcode("k1")
    assert res["status"] == "confirmed"
    acc = res["account"]
    assert acc["isLoggedIn"] is True
    assert acc["uid"] == "12345678"
    assert acc["uname"] == "OmniTester"
    assert acc["vipText"] == "年度大会员"
    assert sessions.status("哔哩哔哩")["state"] == "IMPORTED"

    # 测试 FastAPI 路由端到端响应
    with TestClient(omni_server.app) as client:
        info = client.get("/api/bilibili/account").json()
        assert info["isLoggedIn"] is True
        assert info["uname"] == "OmniTester"

        out = client.post("/api/bilibili/logout").json()
        assert out["hasSession"] is False
        assert fake_jar_holder["logout_called"]["biliCSRF"] == "csrf123"
        assert sessions.status("哔哩哔哩")["state"] == "MISSING"


def test_ytdlp_curl_cffi_chrome99_impersonate_target_available():
    import yt_dlp
    from yt_dlp.networking.impersonate import ImpersonateTarget

    with yt_dlp.YoutubeDL({"quiet": True}) as ydl:
        rh = ydl._request_director.handlers.get("CurlCFFI")
        assert rh is not None, "Windows 环境必须加载 CurlCFFI impersonate 处理器以支持 Facebook chrome-99"
        assert rh.is_supported_target(ImpersonateTarget.from_str("chrome-99"))


def test_facebook_resolve_falls_back_to_anonymous_when_impersonation_unavailable(monkeypatch):
    import yt_dlp
    from engine.ytdlp_engine import YtDlpEngine

    YtDlpEngine._cache.clear()
    calls = []

    class FakeLoggedInYdl:
        params = {"cookiefile": "fake_fb_cookies.txt", "proxy": "", "noplaylist": True}

        def extract_info(self, url, download=False):
            calls.append(("authed", url))
            raise yt_dlp.utils.DownloadError(
                "ERROR: [facebook] 1588355073030909: The extractor is attempting impersonation, "
                "but none of these impersonate targets are available: chrome-99."
            )

    class FakeAnonYdl:
        def __init__(self, opts):
            self.opts = opts

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

        def extract_info(self, url, download=False):
            calls.append(("anon", url, self.opts.get("cookiefile")))
            return {"id": "1588355073030909", "title": "Capoo", "formats": [{"format_id": "hd", "ext": "mp4"}]}

    monkeypatch.setattr(yt_dlp, "YoutubeDL", FakeAnonYdl)
    info = YtDlpEngine._resolve(
        "https://www.facebook.com/reel/1588355073030909/",
        "Facebook",
        FakeLoggedInYdl(),
    )
    assert info["id"] == "1588355073030909"
    assert calls == [
        ("authed", "https://www.facebook.com/reel/1588355073030909/"),
        ("anon", "https://www.facebook.com/reel/1588355073030909/", None),
    ]


def test_generic_platform_resolve_falls_back_to_anonymous_when_impersonation_unavailable(monkeypatch):
    import pytest
    import yt_dlp
    from engine.ytdlp_engine import YtDlpEngine

    YtDlpEngine._cache.clear()
    calls = []

    class FakeLoggedInYdl:
        params = {"cookiefile": "fake_ig_cookies.txt", "proxy": "", "noplaylist": True}

        def extract_info(self, url, download=False):
            calls.append(("authed", url))
            raise yt_dlp.utils.DownloadError(
                "ERROR: [instagram] abc: The extractor is attempting impersonation, "
                "but none of these impersonate targets are available: chrome."
            )

    class FakeAnonYdl:
        def __init__(self, opts):
            self.opts = opts

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

        def extract_info(self, url, download=False):
            calls.append(("anon", url, self.opts.get("cookiefile")))
            return {"id": "abc", "title": "IG Reel", "formats": [{"format_id": "hd", "ext": "mp4"}]}

    monkeypatch.setattr(yt_dlp, "YoutubeDL", FakeAnonYdl)
    info = YtDlpEngine._resolve("https://www.instagram.com/reel/abc/", "Instagram", FakeLoggedInYdl())
    assert info["id"] == "abc"
    assert calls == [
        ("authed", "https://www.instagram.com/reel/abc/"),
        ("anon", "https://www.instagram.com/reel/abc/", None),
    ]

    # 无 Cookie 时不重复匿名重试，直接抛出原异常
    YtDlpEngine._cache.clear()

    class FakeAlreadyAnonYdl:
        params = {"proxy": "", "noplaylist": True}

        def extract_info(self, url, download=False):
            raise yt_dlp.utils.DownloadError(
                "ERROR: [bandcamp] track: The extractor is attempting impersonation, "
                "but none of these impersonate targets are available: chrome."
            )

    with pytest.raises(yt_dlp.utils.DownloadError):
        YtDlpEngine._resolve("https://example.bandcamp.com/track/demo", "网络视频", FakeAlreadyAnonYdl())
