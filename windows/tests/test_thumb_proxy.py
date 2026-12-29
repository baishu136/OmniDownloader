import io
import socket

from fastapi.testclient import TestClient
from PIL import Image

import omni_server


def _mock_image_host(monkeypatch, hostname):
    # 假 HTTP 响应的测试也要隔离 DNS，仍由正式校验逻辑检查地址。
    lookup = socket.getaddrinfo

    def resolve(host, port, *args, **kwargs):
        if host == hostname:
            return [(socket.AF_INET, socket.SOCK_STREAM, socket.IPPROTO_TCP, '', ('93.184.216.34', port))]
        return lookup(host, port, *args, **kwargs)

    monkeypatch.setattr(socket, 'getaddrinfo', resolve)


def test_media_thumb_rejects_loopback_and_private_urls():
    client = TestClient(omni_server.app)
    for bad in [
        'http://127.0.0.1:58000/secret',
        'http://localhost/admin',
        'http://192.168.1.1/cam.jpg',
        'file:///C:/Windows/win.ini',
    ]:
        resp = client.get('/api/media/thumb', params={'url': bad})
        assert resp.status_code == 400


def test_media_thumb_proxies_with_referer_and_converts_webp(monkeypatch):
    _mock_image_host(monkeypatch, 'i0.hdslb.com')
    buf = io.BytesIO()
    Image.new('RGB', (24, 16), (220, 90, 40)).save(buf, format='WEBP')
    webp_bytes = buf.getvalue()
    captured = {}

    class FakeResp:
        ok = True
        status_code = 200
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def close(self): pass
        def iter_content(self, size): yield webp_bytes

    class FakeSession:
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def get(self, url, headers=None, stream=True, timeout=None, allow_redirects=True):
            captured['url'] = url
            captured['headers'] = dict(headers or {})
            captured['allow_redirects'] = allow_redirects
            return FakeResp()

    import engine.media_resolver as media_resolver
    monkeypatch.setattr(media_resolver, 'session', lambda *a, **kw: FakeSession())

    client = TestClient(omni_server.app)
    resp = client.get('/api/media/thumb', params={'url': 'https://i0.hdslb.com/bfs/archive/test.webp'})
    assert resp.status_code == 200
    assert resp.headers['content-type'].startswith('image/jpeg')
    assert resp.content.startswith(b'\xff\xd8\xff')
    assert captured['headers']['Referer'] == 'https://www.bilibili.com/'
    assert captured['allow_redirects'] is False


def test_media_thumb_falls_back_to_local_image_task(tmp_path, monkeypatch):
    cover_file = tmp_path / 'sample.png'
    Image.new('RGB', (12, 12), (40, 140, 220)).save(cover_file, format='PNG')

    fake_task = type('Task', (), {'local_file_path': str(cover_file)})()
    monkeypatch.setattr(omni_server.task_manager, 'get_task', lambda tid: fake_task if tid == 't1' else None)

    client = TestClient(omni_server.app)
    resp = client.get('/api/media/thumb', params={'task_id': 't1'})
    assert resp.status_code == 200
    assert resp.headers['content-type'].startswith('image/png')
    assert resp.content.startswith(b'\x89PNG')


def test_media_thumb_retries_transient_ssl_eof_for_pixiv(monkeypatch):
    _mock_image_host(monkeypatch, 'i.pximg.net')
    import requests
    buf = io.BytesIO()
    Image.new('RGB', (16, 16), (90, 120, 240)).save(buf, format='JPEG')
    jpg_bytes = buf.getvalue()
    calls = []

    class FakeResp:
        ok = True
        status_code = 200
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def close(self): pass
        def iter_content(self, size): yield jpg_bytes

    class FakeSession:
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def get(self, url, headers=None, stream=True, timeout=None, allow_redirects=True):
            calls.append((url, dict(headers or {})))
            if len(calls) == 1:
                raise requests.exceptions.SSLError('UNEXPECTED_EOF_WHILE_READING')
            return FakeResp()

    import engine.media_resolver as media_resolver
    monkeypatch.setattr(media_resolver, 'session', lambda *a, **kw: FakeSession())

    client = TestClient(omni_server.app)
    resp = client.get(
        '/api/media/thumb',
        params={'url': 'https://i.pximg.net/c/540x540_70/img-master/img/2026/12/25/13/14/13/153681131_p0_master1200.jpg', 'platform': 'Pixiv'},
    )
    assert resp.status_code == 200
    assert resp.headers['content-type'].startswith('image/jpeg')
    assert len(calls) == 2
    assert calls[0][1]['Referer'] == 'https://www.pixiv.net/'
