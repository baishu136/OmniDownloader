"""Exercise the Android runtime without any outbound requests or user credentials."""
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

# Use the actual installed module layout, including the packaged host definitions.
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'main/assets/engine/python-extras.zip'))
from omni_x_guard import XGuard, GuardError
import omni_media


class XGuardTest(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.guard = XGuard(folder.name, now=lambda: 1_000_000)

    def test_quota_paces_only_metadata(self):
        self.guard.headers('api', 200, {'X-Rate-Limit-Remaining': '10', 'X-Rate-Limit-Reset': '1080'})
        self.guard.acquire('media')
        with self.guard.locked() as state:
            self.assertEqual(state['api'], 1_008_000)
            self.assertFalse(state.get('warningPending'))

    def test_auth_is_not_a_quota_deadline(self):
        with self.assertRaisesRegex(GuardError, 'AUTH_REQUIRED'):
            self.guard.headers('api', 401, {'x-rate-limit-remaining': '4', 'x-rate-limit-reset': '1900'})
        with self.guard.locked() as state:
            self.assertEqual(state['until'], 1_000_000)
            self.assertTrue(state['warningPending'])

    def test_verification_honors_retry_after(self):
        with self.assertRaisesRegex(GuardError, 'CHALLENGE_REQUIRED'):
            self.guard.body('api', 'verify you are human', 'text/html',
                            {'Retry-After': '45', 'x-rate-limit-reset': '1900'})
        with self.guard.locked() as state:
            self.assertEqual(state['until'], 1_045_000)

    def test_real_limit_blocks_all_transfers_even_after_acknowledgment(self):
        with self.assertRaisesRegex(GuardError, 'RATE_LIMITED'):
            self.guard.headers('api', 429, {'Retry-After': '30', 'x-rate-limit-reset': '1900'})
        with self.guard.locked() as state:
            self.assertEqual(state['until'], 1_900_000)
            warning = state['warningId']
        self.guard.acknowledge(warning)
        for lane in ('api', 'image', 'media'):
            with self.assertRaisesRegex(GuardError, 'RATE_LIMITED'):
                self.guard.acquire(lane)

    def test_exhausted_quota_still_stops_the_next_call(self):
        self.guard.headers('api', 200, {'x-rate-limit-remaining': '0', 'x-rate-limit-reset': '1900'})
        with self.assertRaisesRegex(GuardError, 'RATE_LIMITED'):
            self.guard.acquire('api')

    def test_profile_pages_reuse_verified_user_but_reject_another_owner(self):
        engine = Mock()
        engine.api.user_by_screen_name.return_value = {'rest_id': '123', 'core': {'screen_name': 'fixture'}}
        timeline = {'instructions': [{'type': 'TimelineAddEntries', 'entries': [
            {'entryId': 'cursor-bottom-1', 'content': {'value': 'cursor'}}]}]}
        result = {'rest_id': '123', 'timeline': {'timeline': timeline}}
        engine.api.user_media_photos.return_value = {'data': {'user': {'result': result}}}
        with patch('gallery_dl.extractor.find', return_value=engine):
            url = 'https://x.com/fixture'
            first = omni_media.resolve_x_profile_page(url)
            timeline['instructions'] = [{'type': 'TimelineTerminateTimeline', 'direction': 'Bottom'}]
            second = omni_media.resolve_x_profile_page(url, cursor=first['profileCursor'],
                                                       expected_user=first['profileUserId'])
            self.assertTrue(second['profileComplete'])
            engine.api.user_by_screen_name.assert_called_once_with('fixture')
            result['rest_id'] = '999'
            with self.assertRaisesRegex(omni_media.MediaError, 'MEDIA_ID_MISMATCH'):
                omni_media.resolve_x_profile_page(url, cursor='cursor', expected_user='123')


if __name__ == '__main__':
    unittest.main()
