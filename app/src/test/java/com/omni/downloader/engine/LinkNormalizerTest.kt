package com.omni.downloader.engine

import com.omni.downloader.data.model.QualityMode
import com.omni.downloader.data.model.qualitySelectionFromResolution
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LinkNormalizerTest {

    @Test
    fun ignoresBrokenAuthoritiesAndUnescapesJsonSlashes() {
        val link = "https://cdn.example/a/b?url=https://video.example/a%2Fb&sig=a+b%3D"
        val text = "https:///bad https://[ https://a.example:99999/foo " + link.replace("/", "\\/")
        assertEquals(link, UrlSniffer.extractUrl(text))
        assertEquals(link, LinkNormalizer.normalize(text).contentUrl)
        assertEquals(listOf(link), BatchInput.links(text + "\u00a0" + link))
        assertEquals(null, UrlSniffer.extractUrl("https://] https://?q=1"))
    }

    @Test
    fun shortLinksRemainOnTheirOriginalHostUntilRedirect() {
        listOf("vm.tiktok.com/a", "vt.tiktok.com/b", "www.tiktok.com/t/demo", "v.douyin.com/share").forEach {
            val url = "https://$it?key=a%3Db+c"
            val link = LinkNormalizer.normalize(url)
            assertEquals(url, link.contentUrl)
            assertTrue(link.isShortLink)
        }
        assertEquals("https://www.tiktok.com/@creator/photo/123", LinkNormalizer.normalize("https://m.tiktok.com/@creator/photo/123?si=test").contentUrl)
    }

    @Test
    fun shareSuffixKeepsBalancedDelimitersAndRemovesMixedWrappers() {
        val link = "https://cdn.example/a(b)?ids=[1,2]"
        val wrapped = "[(" + link + ")],"
        assertEquals(link, UrlSniffer.extractUrl(link))
        assertEquals(link, UrlSniffer.extractUrl(wrapped))
        assertEquals(listOf(link), BatchInput.links(wrapped))
        assertEquals("https://cdn.example/x", UrlSniffer.extractUrl("([https://cdn.example/x])"))
    }

    @Test
    fun singleAndBatchKeepSignedNestedValuesAndBalancedParentheses() {
        val first = "https://example.com/go?url=https://cdn.test/a(b)?token=a%3Db+c"
        val second = "https://b23.tv/test"
        val text = "复制「" + first.replaceFirst("https:", "https\\:") + second + "」，打开"
        assertEquals(first, UrlSniffer.extractUrl(text))
        assertEquals(first, LinkNormalizer.normalize(text).contentUrl)
        assertEquals(listOf(first, second), BatchInput.links(text))
        assertEquals("https://example.org/a(b)", UrlSniffer.extractUrl("(https://example.org/a(b))"))
    }

    @Test
    fun queryAndFragmentDoNotTurnPagesIntoDirectMedia() {
        listOf("https://example.com/watch?file=movie.mp4", "https://notgooglevideo.com/videoplayback",
            "https://video.twimg.com.fake.example/video", "https://example.org/page#foo.m3u8",
            "file:///abc.mp4", "https://example.com/page?next=https://video.twimg.com/play").forEach {
            assertFalse(UrlSniffer.isDirectMediaUrl(it))
            assertFalse(UrlSniffer.isM3u8Url(it))
        }
        assertTrue(UrlSniffer.isDirectMediaUrl("https://r1.googlevideo.com/videoplayback?id=test"))
        assertTrue(UrlSniffer.isDirectMediaUrl("https://cdn.example/clip.WEBM#t=2"))
        assertTrue(UrlSniffer.isM3u8Url("https://cdn.example/clip.M3U8#t=2"))
        assertFalse(UrlSniffer.isM3u8Url("https://cdn.example/api?otherformat=m3u8"))
    }

    @Test
    fun relativeXhsWrapperIsDecodedOnceAndStaysOnPlatform() {
        val login = "https://www.xiaohongshu.com/login?redirectPath="
        assertEquals("https://www.xiaohongshu.com/explore/abc?xsec_token=a%3Db+c",
            LinkNormalizer.normalize(login + "%2Fexplore%2Fabc%3Fxsec_token%3Da%253Db+c").contentUrl)
        for (target in listOf("%2F%2Fevil.test%2Fexplore%2Fabc", "https%3A%2F%2Fevil.test%2Fexplore%2Fabc")) {
            assertEquals(login + target, LinkNormalizer.normalize(login + target).contentUrl)
        }
    }

    @Test
    fun singleDouyinModalIsNotAMix() {
        val url = "https://www.douyin.com/user/abc?modal_id=12345"
        assertFalse(LinkNormalizer.isCollectionUrl(url))
        assertEquals("12345", LinkNormalizer.contentId(url))
        assertTrue(LinkNormalizer.isCollectionUrl("$url&mix_id=789"))
        assertTrue(LinkNormalizer.isCollectionUrl("https://www.douyin.com/?collection_id=12345"))
    }

    @Test
    fun biliIdentityUsesOnlyValidArchiveAndPart() {
        val url = "https://www.bilibili.com/video/BV1xx411c7mD"
        assertEquals("BV1xx411c7mD:p2", LinkNormalizer.contentId("$url?page=2"))
        assertEquals("av123:p1", LinkNormalizer.contentId("https://www.bilibili.com/foo?aid=123"))
        assertEquals(null, LinkNormalizer.contentId("https://www.bilibili.com/foo?codec=av01"))
        for (p in listOf("0", "-1", "2a", "", "9999999999999")) assertEquals(null, LinkNormalizer.contentId("$url?p=$p"))
    }

    @Test
    fun platformDetectionUsesHostNotSubstring() {
        // netflix.com 包含 "x.com"，旧实现会误判为 X
        assertEquals(LinkNormalizer.PLATFORM_GENERIC, LinkNormalizer.platformOf("https://www.netflix.com/watch/1"))
        assertEquals(LinkNormalizer.PLATFORM_X, LinkNormalizer.platformOf("https://x.com/user/status/1"))
        assertEquals(LinkNormalizer.PLATFORM_X, LinkNormalizer.platformOf("https://twitter.com/user/status/1"))
        assertEquals(LinkNormalizer.PLATFORM_BILIBILI, LinkNormalizer.platformOf("BV1xx411c7mD"))
        assertEquals(LinkNormalizer.PLATFORM_TWITCH, LinkNormalizer.platformOf("https://www.twitch.tv/videos/123456"))
        assertEquals(LinkNormalizer.PLATFORM_XIGUA, LinkNormalizer.platformOf("https://www.ixigua.com/7123456789"))
        assertEquals(LinkNormalizer.PLATFORM_YOUKU, LinkNormalizer.platformOf("https://v.youku.com/v_show/id_XMTIz.html"))
        assertEquals(LinkNormalizer.PLATFORM_IQIYI, LinkNormalizer.platformOf("https://www.iqiyi.com/v_12345.html"))
        assertEquals(LinkNormalizer.PLATFORM_IQIYI, LinkNormalizer.platformOf("https://www.iq.com/play/12345"))
        assertEquals(LinkNormalizer.PLATFORM_ACFUN, LinkNormalizer.platformOf("https://www.acfun.cn/v/ac12345"))
    }

    @Test
    fun xiaohongshuKeepsAccessParameters() {
        val url = "https://www.xiaohongshu.com/explore/abc123?xsec_token=TOKEN%3D&xsec_source=pc_feed&utm_source=share"
        val normalized = LinkNormalizer.normalize(url)
        assertEquals(LinkNormalizer.PLATFORM_XHS, normalized.platform)
        assertTrue(normalized.contentUrl.contains("xsec_token=TOKEN%3D"))
        assertTrue(normalized.contentUrl.contains("xsec_source=pc_feed"))
        assertEquals("abc123", normalized.contentId)
    }

    @Test
    fun xiaohongshuLoginWrapperIsUnwrappedOnce() {
        val login = "https://www.xiaohongshu.com/login?redirectPath=" +
            "https%3A%2F%2Fwww.xiaohongshu.com%2Fexplore%2Fabc123%3Fxsec_token%3Dtoken123"
        val normalized = LinkNormalizer.normalize(login)
        assertEquals("https://www.xiaohongshu.com/explore/abc123?xsec_token=token123", normalized.contentUrl)
        assertEquals("abc123", normalized.contentId)
    }

    @Test
    fun signedTokenIsNotDoubleDecoded() {
        // token 中的 %3D 与 + 必须原样保留
        val url = "https://www.xiaohongshu.com/explore/abc?xsec_token=a%3Db+c"
        val normalized = LinkNormalizer.normalize(url)
        assertTrue(normalized.contentUrl.contains("xsec_token=a%3Db+c"))
    }

    @Test
    fun douyinKeepsCollectionContext() {
        val url = "https://www.douyin.com/video/1234567890?modal_id=9876543210&previous_page=home"
        val normalized = LinkNormalizer.normalize(url)
        assertEquals(LinkNormalizer.PLATFORM_DOUYIN, normalized.platform)
        assertTrue(normalized.contentUrl.contains("modal_id=9876543210"))
        assertFalse(normalized.contentUrl.contains("previous_page"))
    }

    @Test
    fun youtubeKeepsPlaylistParameters() {
        val url = "https://www.youtube.com/watch?v=abc123&list=PL123&index=2&si=tracker"
        val normalized = LinkNormalizer.normalize(url)
        assertEquals(LinkNormalizer.PLATFORM_YOUTUBE, normalized.platform)
        assertTrue(normalized.contentUrl.contains("v=abc123"))
        assertTrue(normalized.contentUrl.contains("list=PL123"))
        assertFalse(normalized.contentUrl.contains("si=tracker"))
        assertTrue(LinkNormalizer.isCollectionUrl(normalized.contentUrl))
    }

    @Test
    fun bilibiliKeepsPartAndSeasonParameters() {
        val url = "https://www.bilibili.com/video/BV1xx411c7mD?p=3&spm_id_from=333.999"
        val normalized = LinkNormalizer.normalize(url)
        assertTrue(normalized.contentUrl.contains("p=3"))
        assertFalse(normalized.contentUrl.contains("spm_id_from"))
        assertEquals("BV1xx411c7mD:p3", normalized.contentId)
    }

    @Test
    fun xiaohongshuCnShortLinkIsRecognized() {
        val url = "https://xhslink.cn/o/8t9O00crzU3"
        assertEquals(LinkNormalizer.PLATFORM_XHS, LinkNormalizer.platformOf(url))
        assertTrue(LinkNormalizer.isShortLink(url))
    }

    @Test
    fun shortLinksAreBoundedAndClassified() {
        assertTrue(LinkNormalizer.isShortLink("https://b23.tv/abc"))
        assertTrue(LinkNormalizer.isShortLink("https://xhslink.com/a/b"))
        assertFalse(LinkNormalizer.isShortLink("https://www.bilibili.com/video/BV1xx411c7mD"))
    }

    @Test
    fun heyboxShareApiIsConvertedToWebSharePage() {
        val share = "https://api.xiaoheihe.cn/v3/bbs/app/api/web/share?h_camp=link&h_session_id=x&h_src=app_share&link_id=6d637277cc84"
        val normalized = LinkNormalizer.normalize(share)
        assertEquals(LinkNormalizer.PLATFORM_HEYBOX, normalized.platform)
        assertEquals("https://www.xiaoheihe.cn/app/bbs/link/6d637277cc84", normalized.contentUrl)
        assertEquals("6d637277cc84", normalized.contentId)
    }

    @Test
    fun legacyResolutionMigratesToQualityIntent() {
        val exact = qualitySelectionFromResolution("1080p 全高清")
        assertEquals(QualityMode.MAX_HEIGHT, exact.mode)
        assertEquals(1080, exact.maxHeight)

        val best = qualitySelectionFromResolution("自适应最高画质 (推荐)")
        assertEquals(QualityMode.BEST_AVAILABLE, best.mode)
        assertEquals(0, best.maxHeight)
    }
}
