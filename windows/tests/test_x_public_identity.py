import pytest
import yt_dlp
from engine import media_resolver as media

ID = '2119233448888217846'
URL = f'https://x.com/i/status/{ID}'


def endpoint(monkeypatch, responses):
    calls, options = [], []
    class Extractor:
        def _generate_syndication_token(self, identifier):
            assert identifier == ID
            return 'fixture-token'
        def _download_json(self, url, identifier, **kwargs):
            calls.append((url, identifier, kwargs))
            response = responses[min(len(calls) - 1, len(responses) - 1)]
            if isinstance(response, BaseException): raise response
            return response
    class Engine:
        def __init__(self, opts): options.append(opts)
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def get_info_extractor(self, *args): return Extractor()
    monkeypatch.setattr(yt_dlp, 'YoutubeDL', Engine)
    return calls, options


def test_empty_then_valid_response_recovers_without_guessing_the_post(monkeypatch):
    calls, options = endpoint(monkeypatch, [{}, {'id_str': ID, 'mediaDetails': [{'type': 'photo'}]}])
    status, route, identifier = media.twitter_status(URL, cookie_file='never-send-account-cookie', public_only=True)
    assert identifier == ID and route == 'public_syndication'
    assert status['_omni_media'] == [{'type': 'photo'}] and len(calls) == 2
    assert all('cookiefile' not in value for value in options)


@pytest.mark.parametrize('response', [{}, None, [], {'id_str': ''}, {'quoted_tweet': {'id_str': ID}}])
def test_missing_root_id_is_not_proof_of_mismatch_but_still_cannot_be_used(monkeypatch, response):
    calls, _ = endpoint(monkeypatch, [response])
    with pytest.raises(media.MediaError) as caught:
        media.twitter_status(URL, public_only=True)
    assert caught.value.code == 'MEDIA_UNCONFIRMED' and len(calls) == 2


def test_explicit_wrong_root_is_a_hard_mismatch_without_retry(monkeypatch):
    calls, _ = endpoint(monkeypatch, [{'id_str': '999', 'quoted_tweet': {'id_str': ID}}, {'id_str': ID}])
    with pytest.raises(media.MediaError) as caught:
        media.twitter_status(URL, public_only=True)
    assert caught.value.code == 'MEDIA_ID_MISMATCH' and len(calls) == 1


def test_blank_string_id_can_fall_back_to_exact_id(monkeypatch):
    calls, _ = endpoint(monkeypatch, [{'id_str': '', 'id': ID}])
    assert media.twitter_status(URL, public_only=True)[2] == ID
    assert len(calls) == 1


def test_transient_tls_eof_is_retried_without_account_cookies(monkeypatch):
    failure = yt_dlp.utils.ExtractorError('SSL UNEXPECTED_EOF_WHILE_READING token=synthetic')
    calls, options = endpoint(monkeypatch, [failure, {'id_str': ID, 'mediaDetails': [{'type': 'photo'}]}])
    monkeypatch.setattr(media.time, 'sleep', lambda _: None)
    result = media.twitter_status(URL, cookie_file='never-send-account-cookie', public_only=True)
    assert result[0]['_omni_media'] == [{'type': 'photo'}]
    assert len(calls) == 2 and all('cookiefile' not in value for value in options)


def test_repeated_tls_failure_is_bounded_and_has_safe_structured_error(monkeypatch):
    calls, _ = endpoint(monkeypatch, [yt_dlp.utils.ExtractorError('SSLEOFError UNEXPECTED_EOF_WHILE_READING ?token=synthetic')])
    monkeypatch.setattr(media.time, 'sleep', lambda _: None)
    with pytest.raises(media.MediaError) as error: media.twitter_status(URL, public_only=True)
    assert error.value.code == 'NETWORK_ERROR' and len(calls) == 2
    assert 'synthetic' not in str(error.value)


@pytest.mark.parametrize('message', ['CERTIFICATE_VERIFY_FAILED', 'HTTP Error 403: Forbidden', 'HTTP Error 401: Unauthorized'])
def test_certificates_and_access_failures_are_not_retried_or_bypassed(monkeypatch, message):
    calls, options = endpoint(monkeypatch, [yt_dlp.utils.ExtractorError(message)])
    with pytest.raises(yt_dlp.utils.ExtractorError): media.twitter_status(URL, public_only=True)
    assert len(calls) == 1 and all(not value.get('nocheckcertificate') for value in options)


def graphql_endpoint(monkeypatch, responses):
    calls, options = [], []
    class Extractor:
        def initialize(self):
            pass
        def _extract_status(self, identifier):
            calls.append(identifier)
            response = responses[min(len(calls) - 1, len(responses) - 1)]
            if isinstance(response, BaseException): raise response
            return response
        def _generate_syndication_token(self, identifier):
            raise AssertionError('must not fall back to syndication when GraphQL extractor is present')
    class Engine:
        def __init__(self, opts): options.append(opts)
        def __enter__(self): return self
        def __exit__(self, *args): pass
        def get_info_extractor(self, *args): return Extractor()
    monkeypatch.setattr(yt_dlp, 'YoutubeDL', Engine)
    return calls, options


def test_public_only_prefers_cookie_free_graphql_over_syndication(monkeypatch):
    calls, options = graphql_endpoint(monkeypatch, [{'id_str': ID, 'extended_entities': {'media': [{'type': 'photo'}]}}])
    status, route, identifier = media.twitter_status(URL, cookie_file='never-send-account-cookie', public_only=True)
    assert identifier == ID and route == 'public_graphql'
    assert status['_omni_media'] == [{'type': 'photo'}] and calls == [ID]
    assert all('cookiefile' not in value for value in options)


def test_non_public_matching_id_without_media_returns_without_syndication_fallback(monkeypatch):
    calls, options = graphql_endpoint(monkeypatch, [{'id_str': ID, 'full_text': 'text only'}])
    status, route, identifier = media.twitter_status(URL, cookie_file='user.txt', public_only=False)
    assert identifier == ID and route == 'graphql' and calls == [ID]
    assert options[0].get('cookiefile') == 'user.txt'
    assert 'extended_entities' not in status


def test_non_public_auth_error_does_not_fall_back_to_syndication(monkeypatch):
    calls, _ = graphql_endpoint(monkeypatch, [yt_dlp.utils.ExtractorError('Error(s) while querying API: Could not authenticate you')])
    with pytest.raises(yt_dlp.utils.ExtractorError):
        media.twitter_status(URL, cookie_file='expired.txt', public_only=False)
    assert calls == [ID]


def test_public_graphql_mismatch_and_transient_eof(monkeypatch):
    calls, _ = graphql_endpoint(monkeypatch, [{'id_str': '999'}])
    with pytest.raises(media.MediaError) as err:
        media.twitter_status(URL, public_only=True)
    assert err.value.code == 'MEDIA_ID_MISMATCH' and calls == [ID]

    monkeypatch.setattr(media.time, 'sleep', lambda _: None)
    calls, _ = graphql_endpoint(monkeypatch, [
        yt_dlp.utils.ExtractorError('SSL UNEXPECTED_EOF_WHILE_READING'),
        {'id_str': ID, 'extended_entities': {'media': [{'type': 'photo'}]}},
    ])
    status, route, _ = media.twitter_status(URL, public_only=True)
    assert route == 'public_graphql' and len(calls) == 2 and status['_omni_media'] == [{'type': 'photo'}]


def test_omni_x_guard_ignores_anonymous_syndication_403_but_keeps_account_and_429_blocks(tmp_path):
    import json
    import sys
    from pathlib import Path
    android_py = str(Path(__file__).resolve().parents[2] / 'app' / 'src' / 'main' / 'python')
    if android_py not in sys.path:
        sys.path.insert(0, android_py)
    import omni_x_guard

    guard = omni_x_guard.XGuard(str(tmp_path))
    guard.headers('api', 403, {}, 'https://cdn.syndication.twimg.com/tweet-result?id=1')
    state_file = tmp_path / 'x.json'
    assert not state_file.exists() or not json.loads(state_file.read_text('utf-8')).get('warningPending')

    with pytest.raises(omni_x_guard.GuardError):
        guard.headers('api', 429, {'Retry-After': '10'}, 'https://cdn.syndication.twimg.com/tweet-result?id=1')
    assert json.loads(state_file.read_text('utf-8')).get('warningPending') is True

    guard2_dir = tmp_path / 'x2'
    guard2_dir.mkdir()
    guard2 = omni_x_guard.XGuard(str(guard2_dir))
    with pytest.raises(omni_x_guard.GuardError):
        guard2.headers('api', 403, {}, 'https://x.com/i/api/graphql/foo/TweetResultByRestId')
    state2 = json.loads((guard2_dir / 'x.json').read_text('utf-8'))
    assert state2.get('warningPending') is True and state2.get('reason') == 'AUTH_REQUIRED'


def test_windows_guarded_http_ignores_anonymous_syndication_403(tmp_path):
    import requests
    from engine.request_guard import GuardedHttp, PlatformRequestGuard, RequestGuardPolicy

    guard = PlatformRequestGuard(tmp_path, RequestGuardPolicy(id='x', label='X'))
    http = GuardedHttp('x', guard)
    try:
        resp = requests.Response()
        resp.status_code = 403
        resp.url = 'https://cdn.syndication.twimg.com/tweet-result?id=1'
        resp.headers['Content-Type'] = 'application/json'
        http._inspect_response(resp, 'api', b'{"error":"Forbidden."}')
        assert guard.warning() is None

        resp429 = requests.Response()
        resp429.status_code = 429
        resp429.url = 'https://cdn.syndication.twimg.com/tweet-result?id=1'
        resp429.headers['Retry-After'] = '10'
        with pytest.raises(Exception):
            http._inspect_response(resp429, 'api', b'')
        assert guard.warning() is not None
    finally:
        http.close()


def test_omni_pixiv_guard_ignores_static_404_html_but_blocks_challenge_html(tmp_path):
    import io
    import json
    import sys
    from pathlib import Path
    import requests
    android_py = str(Path(__file__).resolve().parents[2] / 'app' / 'src' / 'main' / 'python')
    if android_py not in sys.path:
        sys.path.insert(0, android_py)
    import omni_pixiv_guard

    guard = omni_pixiv_guard.PixivGuard(str(tmp_path))
    adapter = omni_pixiv_guard.GuardedAdapter(guard)

    def make_resp(status, body):
        resp = requests.Response()
        resp.status_code = status
        resp.url = 'https://i.pximg.net/img-original/missing.jpg'
        resp.headers['Content-Type'] = 'text/html'
        resp.raw = io.BytesIO(body)
        return resp

    class FakeDirect:
        def __init__(self, resp):
            self.resp = resp
        def send(self, request, **kwargs):
            return self.resp

    req = requests.Request('GET', 'https://i.pximg.net/img-original/missing.jpg').prepare()
    adapter.direct = FakeDirect(make_resp(404, b'<html><h1>404 Not Found</h1></html>'))
    res = adapter.send(req)
    assert res.status_code == 404
    state_file = tmp_path / 'pixiv.json'
    assert not json.loads(state_file.read_text('utf-8')).get('warningPending')

    guard2_dir = tmp_path / 'p2'
    guard2_dir.mkdir()
    adapter2 = omni_pixiv_guard.GuardedAdapter(omni_pixiv_guard.PixivGuard(str(guard2_dir)))
    adapter2.direct = FakeDirect(make_resp(404, b'<html>cf-chl-challenge</html>'))
    with pytest.raises(omni_pixiv_guard.GuardError):
        adapter2.send(req)
    assert json.loads((guard2_dir / 'pixiv.json').read_text('utf-8')).get('warningPending') is True
