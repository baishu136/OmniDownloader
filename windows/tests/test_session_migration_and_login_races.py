import threading
from types import SimpleNamespace
from unittest.mock import Mock
import pytest
from core import session_store as vault, browser_login as login


def test_legacy_migration_is_independent_of_current_order(tmp_path, monkeypatch):
    directory = tmp_path / 'sessions'
    directory.mkdir()
    # The legacy Bilibili index is immutable; policy and validation must follow.
    (directory / '0.policy.json').write_text('{"enabled":false,"revision":5}')
    (directory / '6.bin').write_bytes(b'encrypted-synthetic')
    (directory / '6.policy.json').write_text('{"enabled":false,"revision":42}')
    (directory / '6.validation.bin').write_bytes(b'validation')
    (directory / 'omni_cookie_crash.txt').write_text('synthetic plaintext')
    (directory / 'unrelated.txt').write_text('keep')
    monkeypatch.setattr(vault, 'DOMAINS', dict(reversed(list(vault.DOMAINS.items()))))
    store = vault.SessionStore(tmp_path)
    assert store._policy('YouTube') == {'enabled': False, 'revision': 5}
    assert store._path('哔哩哔哩').name == 'bilibili_com.bin'
    assert store._path('哔哩哔哩').read_bytes() == b'encrypted-synthetic'
    assert store._policy('哔哩哔哩') == {'enabled': False, 'revision': 42}
    assert store._path('哔哩哔哩').with_suffix('.validation.bin').read_bytes() == b'validation'
    assert not (directory / '6.bin').exists()
    assert not (directory / 'omni_cookie_crash.txt').exists()
    assert (directory / 'unrelated.txt').read_text() == 'keep'
    assert vault.SessionStore(tmp_path)._path('哔哩哔哩').read_bytes() == b'encrypted-synthetic'


@pytest.mark.parametrize('platform', ['快手', '小黑盒'])
def test_guest_cookie_is_not_authentication(platform):
    cookies = [{'domain': '.' + vault.DOMAINS[platform][0], 'name': 'did', 'value': 'guest', 'session': True}]
    _, names, _ = login.cookie_text(platform, cookies)
    assert not names & login.AUTH_NAMES[platform]


def test_clear_waits_without_holding_global_manager_lock(tmp_path, monkeypatch):
    manager = login.BrowserLogin(vault.SessionStore(tmp_path))
    entered, release = threading.Event(), threading.Event()
    worker = threading.Thread(target=lambda: (entered.set(), release.wait(5)))
    worker.start(); assert entered.wait(1)
    manager.jobs['YouTube'] = SimpleNamespace(thread=worker, stop=threading.Event())
    monkeypatch.setattr(login, '_ensure_profile_unlocked', lambda *a, **kw: [])
    clear = threading.Thread(target=lambda: manager.clear('YouTube'))
    clear.start()
    try:
        assert manager.lock.acquire(timeout=1)
        manager.lock.release()
        assert manager.status('微博')['phase'] == 'CLOSED'
    finally:
        release.set(); clear.join(5); worker.join(5)
    assert not clear.is_alive()


def test_sessions_get_rejects_cross_site_origin():
    from fastapi.testclient import TestClient
    from omni_server import app
    with TestClient(app) as client:
        assert client.get('/api/sessions', headers={'Origin': 'https://untrusted.invalid'}).status_code == 403


def test_strong_risk_platform_uses_app_window_with_centered_bounds(tmp_path):
    command = login.normal_edge_command(tmp_path, login.LOGIN_URLS['YouTube'], owner_bounds=(100, 200, 1200, 900))
    assert '--app=' + login.LOGIN_URLS['YouTube'] in command
    assert '--window-position=240,280' in command
    assert '--window-size=920,740' in command


@pytest.mark.parametrize('relaunch_at', [None, .5])
def test_normal_edge_compat_relaunch_waits_before_declaring_busy(tmp_path, monkeypatch, relaunch_at):
    clock = [0.0]
    monkeypatch.setattr(login.time, 'monotonic', lambda: clock[0])
    monkeypatch.setattr(login.time, 'sleep', lambda delta: clock.__setitem__(0, clock[0] + delta))
    monkeypatch.setattr(login, '_find_profile_browser_pids', lambda *_: [42] if relaunch_at and clock[0] >= relaunch_at else [])
    monkeypatch.setattr(login, '_visible_profile_windows', lambda *_: [])
    monkeypatch.setattr(login, '_ensure_profile_unlocked', lambda *a, **kw: [])
    monkeypatch.setattr(login, '_wait_profile_released', lambda *a, **kw: True)
    monkeypatch.setattr(login, 'ensure_session_restore', lambda *_: None)
    monkeypatch.setattr(login, 'normal_edge_command', lambda *a, **kw: ['edge'])
    monkeypatch.setattr(login.subprocess, 'Popen', lambda *a, **kw: SimpleNamespace(pid=1, poll=lambda: 0))
    edge = login.NormalEdge(tmp_path, 'url')
    monkeypatch.setattr(edge, 'is_open', lambda: False)
    if relaunch_at:
        edge.reopen()
        assert edge.pid == 42 and clock[0] >= relaunch_at
    else:
        with pytest.raises(RuntimeError, match='PROFILE_BUSY'): edge.reopen()
        assert clock[0] >= .999


def test_qr_export_preserves_cookie_expiry_and_http_only():
    import requests
    from core.bilibili_account import _build_netscape_cookies
    cookie = requests.cookies.create_cookie('SESSDATA', 'response-token', domain='.bilibili.com',
                                            secure=True, expires=4102444800, rest={'HttpOnly': None})
    text = _build_netscape_cookies({'SESSDATA': 'redirect-token'}, [cookie])
    assert '#HttpOnly_.bilibili.com' in text
    assert '\t4102444800\tSESSDATA\tresponse-token' in text
