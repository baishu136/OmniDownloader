"""自定义 Cookie：解析、静态有效性、DPAPI 落盘、域名匹配、引擎注入与 HTTP API。"""
import json
from pathlib import Path
import time

import pytest
from fastapi.testclient import TestClient

import core.custom_cookies as custom_cookies_module
from core.custom_cookies import (
    CustomCookieExpiredError, CustomCookieFormatError, CustomCookieNotFoundError,
    CustomCookieStore, CustomCookieTooLargeError, analyze_cookie_text, analyze_rows,
    cookie_file_for, custom_cookie_generation, detect_platforms, domains_of,
    parse_cookie_text, render_netscape, select_custom_cookie_for_url,
)
from core.session_store import SessionStore

BILIBILI_NETSCAPE = '''# Netscape HTTP Cookie File
# https://curl.se/docs/http-cookies.html
#HttpOnly_.bilibili.com\tTRUE\t/\tTRUE\t0\tSESSDATA\tfixture-sessdata
.bilibili.com\tTRUE\t/\tTRUE\t0\tbili_jct\tfixture-jct
'''


def _api_store(tmp_path, monkeypatch):
    store = CustomCookieStore(tmp_path)
    monkeypatch.setattr(custom_cookies_module, 'custom_cookies', store)
    return store


def test_netscape_parser_keeps_http_only_prefix_and_ignores_comments():
    rows = parse_cookie_text(BILIBILI_NETSCAPE)
    assert len(rows) == 2
    assert rows[0]['http_only'] is True and rows[0]['name'] == 'SESSDATA'
    assert rows[1]['http_only'] is False and rows[1]['include_subdomains'] is True
    assert domains_of(rows) == ['bilibili.com']
    rendered = render_netscape(rows)
    assert rendered.startswith('# Netscape HTTP Cookie File\n')
    assert '#HttpOnly_.bilibili.com\tTRUE\t/' in rendered
    assert parse_cookie_text(rendered) == rows


def test_cookie_header_input_is_completed_from_url():
    rows = parse_cookie_text('Cookie: SESSDATA=fixture; bili_jct=fixture-csrf\n', 'https://www.bilibili.com/video/BV1')
    assert [row['name'] for row in rows] == ['SESSDATA', 'bili_jct']
    assert {row['domain'] for row in rows} == {'.bilibili.com'}
    assert all(row['path'] == '/' and row['secure'] is True and row['expires'] == 0 for row in rows)
    with pytest.raises(CustomCookieFormatError):
        parse_cookie_text('SESSDATA=fixture')
    with pytest.raises(CustomCookieFormatError):
        parse_cookie_text('# only a comment\n\n')


def test_multi_platform_detection_and_domain_fallback():
    domains = domains_of(parse_cookie_text(
        '# Netscape HTTP Cookie File\n'
        '.bilibili.com\tTRUE\t/\tTRUE\t0\tSESSDATA\tone\n'
        'vimeo.com\tFALSE\t/\tTRUE\t0\tvimeo_session\ttwo\n'
        '.cdn.example.com\tTRUE\t/\tFALSE\t0\tfoo\tthree\n'))
    assert domains == ['bilibili.com', 'cdn.example.com', 'vimeo.com']
    assert detect_platforms(domains) == ['哔哩哔哩', 'Vimeo', 'example.com']


def test_static_validity_states():
    now = 1_800_000_000
    expired = parse_cookie_text('# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t100\tSESSDATA\tone\n')
    assert analyze_rows(expired, now=now)['validity_status'] == 'EXPIRED'
    assert analyze_rows(expired, now=now)['expired_cookie_count'] == 1

    expiring = parse_cookie_text(f'# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t{now + 3 * 86400}\tSESSDATA\tone\n')
    summary = analyze_rows(expiring, now=now)
    assert summary['validity_status'] == 'EXPIRING_SOON'
    assert summary['earliest_expiry'] == now + 3 * 86400 and summary['has_auth_keys'] is True

    missing = parse_cookie_text('# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t0\tbuvid3\tone\n')
    assert analyze_rows(missing, now=now)['validity_status'] == 'MISSING_AUTH'
    assert analyze_rows(missing, now=now)['has_auth_keys'] is False

    healthy = parse_cookie_text('# Netscape HTTP Cookie File\n.x.com\tTRUE\t/\tTRUE\t0\tauth_token\tone\n.x.com\tTRUE\t/\tTRUE\t0\tct0\ttwo\n')
    summary = analyze_rows(healthy, now=now)
    assert summary['validity_status'] == 'VALID' and summary['earliest_expiry'] == 0


def test_store_encrypts_with_dpapi_and_exposes_metadata_only(tmp_path):
    store = CustomCookieStore(tmp_path)
    entry = store.add('哔哩哔哩主号', 'https://www.bilibili.com/', BILIBILI_NETSCAPE)
    assert entry['domains'] == ['bilibili.com']
    assert entry['detected_platforms'] == ['哔哩哔哩']
    assert entry['has_auth_keys'] is True and entry['validity_status'] == 'VALID'
    assert 'content' not in entry and 'fixture-sessdata' not in json.dumps(entry)

    bin_path = store.directory / f"{entry['id']}.bin"
    assert bin_path.is_file() and b'fixture-sessdata' not in bin_path.read_bytes()
    index_text = (store.directory / 'index.json').read_text('utf-8')
    assert 'fixture-sessdata' not in index_text and 'fixture-jct' not in index_text
    assert json.loads(index_text)['cookies'][0]['id'] == entry['id']

    assert [row['name'] for row in store.entries(entry['id'])] == ['SESSDATA', 'bili_jct']
    assert store.list()[0]['online_status'] == 'UNVERIFIED'


def test_store_rejects_oversized_expired_and_removes_encrypted_file(tmp_path):
    store = CustomCookieStore(tmp_path)
    with pytest.raises(CustomCookieTooLargeError):
        store.add('large', 'https://example.com/', '# Netscape HTTP Cookie File\n' + 'x' * (2 * 1024 * 1024))
    with pytest.raises(CustomCookieExpiredError):
        store.add('stale', 'https://www.bilibili.com/', '# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t100\tSESSDATA\tone\n')
    entry = store.add('temporary', 'https://www.bilibili.com/', BILIBILI_NETSCAPE)
    assert store.remove(entry['id']) is True
    assert not (store.directory / f"{entry['id']}.bin").exists()
    assert store.list() == []
    with pytest.raises(CustomCookieNotFoundError):
        store.remove(entry['id'])


def test_custom_cookie_selection_prefers_exact_then_longest_suffix(tmp_path):
    entries = [
        {'id': 'a' * 32, 'enabled': True, 'domains': ['example.com'], 'updated_at': '2026-12-01T00:00:00Z'},
        {'id': 'b' * 32, 'enabled': True, 'domains': ['www.example.com'], 'updated_at': '2026-12-01T00:00:00Z'},
        {'id': 'c' * 32, 'enabled': False, 'domains': ['www.example.com'], 'updated_at': '2026-12-02T00:00:00Z'},
        {'id': 'd' * 32, 'enabled': True, 'domains': ['other.test'], 'updated_at': '2026-12-02T00:00:00Z'},
    ]
    assert select_custom_cookie_for_url('https://www.example.com/path', entries)['id'] == 'b' * 32
    assert select_custom_cookie_for_url('https://m.example.com/path', entries)['id'] == 'a' * 32
    assert select_custom_cookie_for_url('https://unrelated.test/', entries) is None
    assert select_custom_cookie_for_url('', entries) is None
    only_disabled = [entries[2]]
    assert select_custom_cookie_for_url('https://www.example.com/', only_disabled) is None


def test_engine_cookie_file_prefers_builtin_session_and_removes_temp_file(tmp_path, monkeypatch):
    import core.session_store as session_store
    store = SessionStore(tmp_path)
    store.import_text('YouTube', '# Netscape HTTP Cookie File\n.youtube.com\tTRUE\t/\tTRUE\t0\tSID\tbuiltin-secret\n')
    monkeypatch.setattr(session_store, 'sessions', store)
    custom = CustomCookieStore(tmp_path)
    monkeypatch.setattr(custom_cookies_module, 'custom_cookies', custom)
    custom.add('YouTube 补充', 'https://www.youtube.com/', '# Netscape HTTP Cookie File\n.youtube.com\tTRUE\t/\tTRUE\t0\tCUSTOM\tcustom-secret\n')

    with cookie_file_for('YouTube', 'https://www.youtube.com/watch?v=fixture') as path:
        text = Path(path).read_text('utf-8')
        assert 'builtin-secret' in text and 'custom-secret' not in text
    assert path is None or not Path(path).exists()


def test_engine_cookie_file_merges_custom_rows_and_folds_builtin_writeback(tmp_path, monkeypatch):
    import core.session_store as session_store
    store = SessionStore(tmp_path)
    store.import_text('Instagram', '# Netscape HTTP Cookie File\n.instagram.com\tTRUE\t/\tTRUE\t0\tsessionid\tig-builtin\n')
    monkeypatch.setattr(session_store, 'sessions', store)
    custom = CustomCookieStore(tmp_path)
    monkeypatch.setattr(custom_cookies_module, 'custom_cookies', custom)
    custom.add('IG CDN 补充', 'https://www.instagram.com/', '# Netscape HTTP Cookie File\n.cdninstagram.com\tTRUE\t/\tTRUE\t0\tcdn_session\tcdn-secret\n')

    target = 'https://scontent.cdninstagram.com/v/fixture.jpg'
    with cookie_file_for('Instagram', target) as path:
        text = Path(path).read_text('utf-8')
        assert 'ig-builtin' in text and 'cdn-secret' in text
        Path(path).write_text(text.replace('ig-builtin', 'ig-refreshed'), 'utf-8')
        assert custom_cookie_generation(target).startswith(custom.list()[0]['id'] + ':')
    assert 'ig-refreshed' in store._content('Instagram')
    assert not Path(path).exists()
    assert custom_cookie_generation('https://unrelated.test/') == ''

    # yt-dlp 未改动内置行时不得回写，避免刷新内置会话代次
    generation = store.status('Instagram')['generation']
    with cookie_file_for('Instagram', target) as untouched:
        assert 'ig-refreshed' in Path(untouched).read_text('utf-8')
    assert store.status('Instagram')['generation'] == generation


def test_custom_cookie_api_crud_and_error_codes(tmp_path, monkeypatch):
    _api_store(tmp_path, monkeypatch)
    from omni_server import app
    with TestClient(app) as client:
        assert client.get('/api/cookies/custom').json() == {'cookies': []}

        inspected = client.post('/api/cookies/custom/inspect',
                                json={'content': BILIBILI_NETSCAPE, 'url': 'https://www.bilibili.com/'})
        assert inspected.status_code == 200
        payload = inspected.json()
        assert payload['ok'] is True and payload['cookie_count'] == 2 and payload['valid_cookie_count'] == 2
        assert payload['expired_cookie_count'] == 0
        assert payload['domains'] == ['bilibili.com'] and payload['detected_platforms'] == ['哔哩哔哩']
        assert payload['validity_status'] == 'VALID' and payload['has_auth_keys'] is True
        assert 'fixture-sessdata' not in inspected.text

        broken = client.post('/api/cookies/custom/inspect', json={'content': 'not a cookie file'})
        assert broken.status_code == 400
        assert broken.json()['errorCode'] == 'COOKIE_FORMAT_INVALID' and broken.json()['numericCode'] == 5010

        oversized = client.post('/api/cookies/custom/inspect', json={'content': '# Netscape HTTP Cookie File\n' + 'x' * (2 * 1024 * 1024)})
        assert oversized.status_code == 413 and oversized.json()['numericCode'] == 5011

        expired = client.post('/api/cookies/custom', json={
            'url': 'https://www.bilibili.com/',
            'content': '# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t100\tSESSDATA\tone\n'})
        assert expired.status_code == 400 and expired.json()['numericCode'] == 5013

        created = client.post('/api/cookies/custom', json={
            'name': 'B站主号', 'url': 'https://www.bilibili.com/', 'content': BILIBILI_NETSCAPE})
        assert created.status_code == 200 and created.json()['ok'] is True
        cookie = created.json()['cookie']
        assert cookie['name'] == 'B站主号' and cookie['enabled'] is True
        assert 'content' not in cookie and 'fixture-sessdata' not in created.text
        cookie_id = cookie['id']

        listed = client.get('/api/cookies/custom').json()['cookies']
        assert [item['id'] for item in listed] == [cookie_id]
        assert 'fixture-sessdata' not in json.dumps(listed)

        patched = client.patch(f'/api/cookies/custom/{cookie_id}', json={'enabled': False, 'name': 'B站备用'})
        assert patched.status_code == 200
        assert patched.json()['cookie']['enabled'] is False and patched.json()['cookie']['name'] == 'B站备用'

        replaced = client.patch(f'/api/cookies/custom/{cookie_id}', json={
            'content': '# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t0\tbuvid3\tonly\n'})
        assert replaced.status_code == 200
        assert replaced.json()['cookie']['validity_status'] == 'MISSING_AUTH'

        unknown = client.patch('/api/cookies/custom/' + 'f' * 32, json={'enabled': True})
        assert unknown.status_code == 404
        assert unknown.json()['errorCode'] == 'COOKIE_NOT_FOUND' and unknown.json()['numericCode'] == 5012

        removed = client.delete(f'/api/cookies/custom/{cookie_id}')
        assert removed.status_code == 200 and removed.json() == {'ok': True}
        assert client.delete(f'/api/cookies/custom/{cookie_id}').status_code == 404


def test_custom_cookie_api_verify_reports_online_status_and_numeric_codes(tmp_path, monkeypatch):
    store = _api_store(tmp_path, monkeypatch)
    entry = store.add('哔哩哔哩', 'https://www.bilibili.com/', BILIBILI_NETSCAPE)
    from omni_server import app
    calls = []

    def fake_get(url, rows, proxy_url=''):
        calls.append(url)
        return {'status': 200, 'final_url': url, 'payload': {'code': 0, 'data': {'isLogin': True, 'mid': 123456}}}

    monkeypatch.setattr(custom_cookies_module, '_default_http_get', fake_get)
    with TestClient(app) as client:
        online = client.post(f"/api/cookies/custom/{entry['id']}/verify")
        assert online.status_code == 200 and online.json()['ok'] is True
        assert online.json()['online_status'] == 'ONLINE_VALID'
        assert online.json()['checked_at'] and calls == ['https://api.bilibili.com/x/web-interface/nav']
        assert store.get(entry['id'])['online_status'] == 'ONLINE_VALID'

        monkeypatch.setattr(custom_cookies_module, '_default_http_get', lambda *args, **kwargs: {
            'status': 200, 'final_url': 'https://api.bilibili.com/x/web-interface/nav',
            'payload': {'code': -101, 'data': {'isLogin': False}}})
        expired = client.post(f"/api/cookies/custom/{entry['id']}/verify")
        assert expired.status_code == 409 and expired.json()['numericCode'] == 5014
        assert expired.json()['ok'] is False and expired.json()['online_status'] == 'ONLINE_EXPIRED'

        monkeypatch.setattr(custom_cookies_module, '_default_http_get', lambda *args, **kwargs: {
            'status': 403, 'final_url': 'https://api.bilibili.com/x/web-interface/nav', 'payload': None})
        challenge = client.post(f"/api/cookies/custom/{entry['id']}/verify")
        assert challenge.status_code == 403 and challenge.json()['numericCode'] == 5015

        def offline(*args, **kwargs):
            raise RuntimeError('offline')

        monkeypatch.setattr(custom_cookies_module, '_default_http_get', offline)
        network = client.post(f"/api/cookies/custom/{entry['id']}/verify")
        assert network.status_code == 502 and network.json()['numericCode'] == 5016

        monkeypatch.setattr(custom_cookies_module, '_default_http_get', lambda *args, **kwargs: {
            'status': 404, 'final_url': 'https://api.bilibili.com/x/web-interface/nav', 'payload': None})
        unverified = client.post(f"/api/cookies/custom/{entry['id']}/verify")
        assert unverified.status_code == 200 and unverified.json()['ok'] is False
        assert unverified.json()['online_status'] == 'UNVERIFIED' and 'numericCode' not in unverified.json()


def test_custom_cookie_api_requires_local_caller(tmp_path, monkeypatch):
    _api_store(tmp_path, monkeypatch)
    from omni_server import app
    with TestClient(app) as client:
        cross = client.post('/api/cookies/custom', json={
            'url': 'https://www.bilibili.com/', 'content': BILIBILI_NETSCAPE},
            headers={'Origin': 'https://untrusted.test'})
        assert cross.status_code == 403
        assert client.get('/api/cookies/custom').json()['cookies'] == []


def test_inspect_never_leaks_values_through_detail(tmp_path, monkeypatch):
    info = analyze_cookie_text('# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t0\tSESSDATA\tsecret-value\n')
    assert 'secret-value' not in json.dumps(info, ensure_ascii=False)
    assert info['validity_detail'].startswith('登录键 SESSDATA')


def test_cookie_jar_injection_keeps_builtin_cookies_for_overlapping_domains(tmp_path, monkeypatch):
    import http.cookiejar
    custom = CustomCookieStore(tmp_path)
    monkeypatch.setattr(custom_cookies_module, 'custom_cookies', custom)
    custom.add('B站补充', 'https://www.bilibili.com/', BILIBILI_NETSCAPE)
    builtin = http.cookiejar.CookieJar()
    builtin.set_cookie(http.cookiejar.Cookie(
        0, 'SESSDATA', 'builtin-value', None, False, '.bilibili.com', True, True, '/', True,
        False, None, False, None, None, {}))
    jar = custom_cookies_module.cookie_jar_for_url('https://www.bilibili.com/video/BV1', builtin)
    names = {cookie.name for cookie in jar}
    assert 'SESSDATA' not in names and 'bili_jct' in names
    assert custom_cookies_module.cookie_jar_for_url('https://unrelated.test/', builtin) is not None
    assert not list(custom_cookies_module.cookie_jar_for_url('https://unrelated.test/', builtin))


def test_verify_uses_local_expiry_without_network(tmp_path, monkeypatch):
    from core.custom_cookies import verify_custom_cookie
    custom = CustomCookieStore(tmp_path)
    monkeypatch.setattr(custom_cookies_module, 'custom_cookies', custom)
    soon = int(time.time()) + 3600
    entry = custom.add('即将过期', 'https://www.bilibili.com/',
                       f'# Netscape HTTP Cookie File\n.bilibili.com\tTRUE\t/\tTRUE\t{soon}\tSESSDATA\tone\n')

    def forbidden(*args, **kwargs):
        raise AssertionError('本地已判定过期时不得联网')

    result = verify_custom_cookie(entry['id'], http_get=forbidden, now=soon + 60)
    assert result['online_status'] == 'ONLINE_EXPIRED' and '未发起在线校验' in result['detail']
    assert result['checked_at'] and custom.get(entry['id'])['online_status'] == 'ONLINE_EXPIRED'


def test_verify_generic_platform_uses_own_url_and_reports_detail(tmp_path, monkeypatch):
    from core.custom_cookies import verify_custom_cookie
    custom = CustomCookieStore(tmp_path)
    monkeypatch.setattr(custom_cookies_module, 'custom_cookies', custom)
    entry = custom.add('Vimeo', 'https://vimeo.com/',
                       '# Netscape HTTP Cookie File\n.vimeo.com\tTRUE\t/\tTRUE\t0\tvimeo_session\tone\n')
    seen = []

    def fake_get(url, rows, proxy_url=''):
        seen.append(url)
        return {'status': 200, 'final_url': url, 'payload': None}

    result = verify_custom_cookie(entry['id'], 'socks5://127.0.0.1:1080', http_get=fake_get)
    assert seen == ['https://vimeo.com/'] and result['online_status'] == 'ONLINE_VALID'
    assert custom.get(entry['id'])['checked_at'] == result['checked_at']


def test_custom_cookie_metadata_survives_new_store_instance(tmp_path):
    first = CustomCookieStore(tmp_path)
    entry = first.add('持久化', 'https://www.bilibili.com/', BILIBILI_NETSCAPE)
    second = CustomCookieStore(tmp_path)
    reloaded = second.get(entry['id'])
    assert reloaded['name'] == '持久化' and reloaded['cookie_count'] == 2
    assert [row['name'] for row in second.entries(entry['id'])] == ['SESSDATA', 'bili_jct']
    assert custom_cookie_generation('https://www.bilibili.com/x', second).startswith(entry['id'])
