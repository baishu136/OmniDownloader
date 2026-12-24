package com.omni.downloader.engine

import kotlinx.coroutines.test.runTest
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class BilibiliProfileInputTest {

    @Test fun reportedShareTextAndMobileRedirectUseTheSameProfile() = runTest {
        val shortUrl = "https://b23.tv/Rz4IMft"
        for (share in listOf("【GEN0T的个人空间-哔哩哔哩】 $shortUrl", """【GEN0T的个人空间-哔哩哔哩】 https\://b23.tv/Rz4IMft""")) {
            assertEquals(shortUrl, UrlSniffer.extractUrl(share))
            assertEquals(shortUrl, LinkNormalizer.normalize(share).contentUrl)
            assertEquals(listOf(shortUrl), BatchInput.links(share))
        }
        val target = LinkNormalizer.normalize("https://m.bilibili.com/space/1343077114?share_from=space&unique_k=Rz4IMft").contentUrl
        val router = MediaAnalysisRouter<String, String>(
            video = { error("Profile incorrectly routed to BV/av") },
            images = { requireNotNull(BilibiliProfileInput.userId(MediaAnalysisRouter.imageInput(shortUrl, it))) }
        )
        assertEquals(ParsedContent.Images("1343077114"), router.analyze(target, MediaPage.VIDEO))
    }

    @Test fun unresolvedShortLinksNeverReachSingleVideoExtraction() {
        val short = "https://b23.tv/Rz4IMft"
        for ((response, code) in listOf(
            LinkNormalizer.RedirectResult.Unavailable(short, null) to "NETWORK_ERROR",
            LinkNormalizer.RedirectResult.Unavailable(short, 404) to "CONTENT_UNAVAILABLE",
            LinkNormalizer.RedirectResult.Content(short) to "MEDIA_UNCONFIRMED",
            LinkNormalizer.RedirectResult.ChallengeRequired(short, null) to "CHALLENGE_REQUIRED"
        )) {
            val error = runCatching { UrlSniffer.bilibiliRedirectTarget(response) }.exceptionOrNull()
            assertTrue(error?.message.orEmpty().startsWith("[$code]"))
        }
        val video = "https://www.bilibili.com/video/BV1GJ411x7h7?p=2"
        assertEquals(video, UrlSniffer.bilibiliRedirectTarget(LinkNormalizer.RedirectResult.Content(video)))
    }

    @Test fun rejectsVideoAttachmentsAndUnverifiedAuthorsEvenWithOpusPictures() = runTest {
        fun entry(type: String, mid: String) = JSONObject("""
            {"type":"$type","id_str":"123","modules":{"module_author":{"mid":"$mid"},
             "module_dynamic":{"major":{"opus":{"pics":[{"url":"https://i0.hdslb.com/bfs/new_dyn/a.jpg"}]}}}}}
        """)
        val data = JSONObject().put("has_more", false).put("items", JSONArray()
            .put(entry("DYNAMIC_TYPE_AV", "1343077114"))
            .put(entry("DYNAMIC_TYPE_DRAW", ""))
            .put(entry("DYNAMIC_TYPE_FORWARD", "1343077114")))
        val root = JSONObject().put("code", 0).put("data", data)
        val failure = runCatching {
            BilibiliProfileInput.collect { _, _ -> BilibiliProfileInput.parsePage("1343077114", root) }
        }.exceptionOrNull()
        assertTrue(failure?.message.orEmpty().contains("[NO_MEDIA]"))
        data.put("has_more", true).put("offset", JSONObject.NULL)
        val badCursor = runCatching { BilibiliProfileInput.parsePage("1343077114", root) }.exceptionOrNull()
        assertTrue(badCursor?.message.orEmpty().contains("[MEDIA_UNCONFIRMED]"))
    }

    @Test fun recognizesSupportedSpaceUrlsAndRejectsNonProfilePaths() {
        assertEquals("401742377", BilibiliProfileInput.userId("https://space.bilibili.com/401742377"))
        assertEquals("401742377", BilibiliProfileInput.userId("https://space.bilibili.com/401742377/"))
        assertEquals("401742377", BilibiliProfileInput.userId("https://space.bilibili.com/401742377/dynamic?spm_id_from=333.999"))
        assertEquals("401742377", BilibiliProfileInput.userId("https://space.bilibili.com/401742377/opus"))
        assertEquals("401742377", BilibiliProfileInput.userId("https://space.bilibili.com/401742377/album"))
        assertEquals("401742377", BilibiliProfileInput.userId("https://m.bilibili.com/space/401742377"))
        assertEquals("401742377", BilibiliProfileInput.userId("https://www.bilibili.com/space/401742377/dynamic"))

        assertNull(BilibiliProfileInput.userId("https://space.bilibili.com/401742377/video"))
        assertNull(BilibiliProfileInput.userId("https://space.bilibili.com/401742377/lists/123"))
        assertNull(BilibiliProfileInput.userId("https://space.bilibili.com/401742377/channel/collectiondetail?sid=1"))
        assertNull(BilibiliProfileInput.userId("https://www.bilibili.com/video/BV1GJ411x7h7"))
        assertNull(BilibiliProfileInput.userId("https://evil.example/401742377/dynamic"))
        assertNull(BilibiliProfileInput.userId("https://space.bilibili.com/notanumber"))
    }

    @Test fun routesBilibiliSpaceUrlsToImagesPage() {
        assertEquals(MediaPage.IMAGES, MediaAnalysisRouter.knownPage("https://space.bilibili.com/401742377/dynamic"))
        assertEquals(MediaPage.IMAGES, MediaAnalysisRouter.knownPage("https://m.bilibili.com/space/401742377"))
        assertEquals(MediaPage.VIDEO, MediaAnalysisRouter.knownPage("https://www.bilibili.com/video/BV1GJ411x7h7"))
        assertEquals(MediaPage.IMAGES, MediaAnalysisRouter.knownPage("https://www.bilibili.com/opus/1284140248072192006"))
        assertEquals("1343077114", BilibiliProfileInput.userId("https://space.bilibili.com/1343077114/home"))
        assertEquals("1343077114", BilibiliProfileInput.userId("https://space.bilibili.com/1343077114/upload/opus"))

        // b23.tv 短链展开为 B 站空间主页后，imageInput 必须保留展开后的空间 URL
        val resolvedSpace = LinkNormalizer.normalize("https://m.bilibili.com/space/1343077114?plat_id=1&share_from=space").contentUrl
        assertEquals(resolvedSpace, MediaAnalysisRouter.imageInput("https://b23.tv/Rz4IMft", resolvedSpace))
        assertEquals(MediaPage.IMAGES, MediaAnalysisRouter.knownPage(resolvedSpace))
    }

    @Test fun bilibiliProfileNoMediaDoesNotFallbackToVideoExtractor() = runTest {
        var videoCalled = false
        val router = MediaAnalysisRouter<String, String>(
            video = { videoCalled = true; "video" },
            images = { error("[NO_MEDIA] 暂无动态图片") }
        )
        val err = runCatching {
            router.analyze("https://www.bilibili.com/space/1343077114", MediaPage.VIDEO)
        }.exceptionOrNull()
        assertFalse(videoCalled)
        assertEquals(MediaErrorCode.NO_MEDIA, MediaErrors.classify(err?.message.orEmpty()))
    }

    @Test fun parsesOpusAndDrawPicsSkipsForwardsAndOtherAuthorsAndUpgradesHttps() {
        val opusItem = JSONObject()
            .put("id_str", "1001")
            .put("type", "DYNAMIC_TYPE_DRAW")
            .put("modules", JSONObject()
                .put("module_author", JSONObject().put("mid", 401742377L).put("name", "原神"))
                .put("module_dynamic", JSONObject().put("major", JSONObject()
                    .put("type", "MAJOR_TYPE_OPUS")
                    .put("opus", JSONObject()
                        .put("title", "生日贺图")
                        .put("pics", JSONArray()
                            .put(JSONObject().put("url", "http://i0.hdslb.com/bfs/new_dyn/a.jpg").put("width", 1920).put("height", 1080))
                            .put(JSONObject().put("url", "https://evil.example/steal.jpg").put("width", 100).put("height", 100)))))))

        val drawItem = JSONObject()
            .put("id_str", "1002")
            .put("type", "DYNAMIC_TYPE_DRAW")
            .put("modules", JSONObject()
                .put("module_author", JSONObject().put("mid", 401742377L).put("name", "原神"))
                .put("module_dynamic", JSONObject()
                    .put("desc", JSONObject().put("text", "老版 draw 动态"))
                    .put("major", JSONObject()
                        .put("type", "MAJOR_TYPE_DRAW")
                        .put("draw", JSONObject().put("items", JSONArray()
                            .put(JSONObject().put("src", "//i1.hdslb.com/bfs/album/b.png").put("width", 800).put("height", 600)))))))

        val forwardItem = JSONObject()
            .put("id_str", "1003")
            .put("type", "DYNAMIC_TYPE_FORWARD")
            .put("modules", JSONObject()
                .put("module_author", JSONObject().put("mid", 401742377L).put("name", "原神"))
                .put("module_dynamic", JSONObject().put("major", JSONObject()
                    .put("opus", JSONObject().put("pics", JSONArray()
                        .put(JSONObject().put("url", "https://i0.hdslb.com/bfs/new_dyn/fwd.jpg")))))))

        val spoofedAuthorItem = JSONObject()
            .put("id_str", "1004")
            .put("type", "DYNAMIC_TYPE_DRAW")
            .put("modules", JSONObject()
                .put("module_author", JSONObject().put("mid", 999L).put("name", "其他用户"))
                .put("module_dynamic", JSONObject().put("major", JSONObject()
                    .put("opus", JSONObject().put("pics", JSONArray()
                        .put(JSONObject().put("url", "https://i0.hdslb.com/bfs/new_dyn/other.jpg")))))))

        val root = JSONObject()
            .put("code", 0)
            .put("data", JSONObject()
                .put("has_more", true)
                .put("offset", "1001")
                .put("items", JSONArray().put(opusItem).put(drawItem).put(forwardItem).put(spoofedAuthorItem)))

        val page1 = BilibiliProfileInput.parsePage("401742377", root)
        assertEquals("bilibili_profile", page1.route)
        assertEquals("bilibili-profile-401742377", page1.contentId)
        assertEquals("原神", page1.author)
        assertEquals("原神 的动态图片", page1.title)
        assertFalse(page1.profileComplete)
        assertEquals("1001", page1.profileCursor)
        assertEquals(2, page1.resources.size)
        assertEquals("https://i0.hdslb.com/bfs/new_dyn/a.jpg", page1.resources[0].url)
        assertEquals("https://i1.hdslb.com/bfs/album/b.png", page1.resources[1].url)
        assertEquals("1001:p0", page1.resources[0].id)
        assertEquals("1002:p0", page1.resources[1].id)

        val posts = BilibiliProfileInput.posts(page1)
        assertEquals(2, posts.size)
        assertEquals("https://www.bilibili.com/opus/1001", posts[0].url)
        assertEquals("bilibili_profile_post", posts[0].route)
        assertEquals("生日贺图", posts[0].title)
        assertEquals("https://www.bilibili.com/", posts[0].resources[0].headers["Referer"])
    }

    @Test fun retriesTransientEmptyPageOnceButNeverRetriesAccessErrors() = runTest {
        val empty = JSONObject("""{"code":0,"data":{"has_more":false,"items":[]}}""")
        var calls = 0
        val page = BilibiliProfileInput.readPage("1343077114", null) {
            if (++calls == 1) empty else JSONObject("""{"code":0,"data":{"has_more":1,"offset":"1281299769356976200","items":[
                {"type":"DYNAMIC_TYPE_DRAW","id_str":"1283882530734342163","modules":{
                  "module_author":{"mid":1343077114,"name":"GEN0T"},
                  "module_dynamic":{"major":{"opus":{"pics":[{"url":"http://i0.hdslb.com/bfs/new_dyn/a.jpg"}]}}}
                }}
            ]}}""")
        }
        assertEquals(2, calls)
        assertEquals("1281299769356976200", page.profileCursor)
        assertEquals("1283882530734342163:p0", page.resources.single().id)
        calls = 0
        val error = runCatching {
            BilibiliProfileInput.readPage("1343077114", page) { calls++; JSONObject("""{"code":-352}""") }
        }.exceptionOrNull()
        assertEquals(1, calls)
        assertTrue(error?.message.orEmpty().contains("[CHALLENGE_REQUIRED]"))
        calls = 0
        BilibiliProfileInput.readPage("1343077114", page) { calls++; empty }
        assertEquals(2, calls)
    }

    @Test fun collectsAcrossEmptyVideoOnlyPageAndMapsApiErrors() = runTest {
        val page1Json = JSONObject()
            .put("code", 0)
            .put("data", JSONObject()
                .put("has_more", true)
                .put("offset", "cursor1")
                .put("items", JSONArray().put(
                    JSONObject().put("id_str", "2001").put("type", "DYNAMIC_TYPE_AV")
                        .put("modules", JSONObject().put("module_author", JSONObject().put("mid", 123L).put("name", "测试UP")))
                )))
        val page2Json = JSONObject()
            .put("code", 0)
            .put("data", JSONObject()
                .put("has_more", false)
                .put("offset", "")
                .put("items", JSONArray().put(
                    JSONObject().put("id_str", "2000").put("type", "DYNAMIC_TYPE_DRAW")
                        .put("modules", JSONObject()
                            .put("module_author", JSONObject().put("mid", 123L).put("name", "测试UP"))
                            .put("module_dynamic", JSONObject().put("major", JSONObject()
                                .put("opus", JSONObject().put("pics", JSONArray()
                                    .put(JSONObject().put("url", "https://i0.hdslb.com/bfs/new_dyn/final.png")))))))
                )))

        var calls = 0
        val collected = BilibiliProfileInput.collect { cursor, current ->
            calls++
            when (cursor) {
                "" -> BilibiliProfileInput.parsePage("123", page1Json, current)
                "cursor1" -> BilibiliProfileInput.parsePage("123", page2Json, current)
                else -> error("unexpected cursor $cursor")
            }
        }
        assertEquals(2, calls)
        assertTrue(collected.profileComplete)
        assertEquals(1, collected.resources.size)
        assertEquals("测试UP 的动态图片", collected.title)

        val authErr = runCatching { BilibiliProfileInput.parsePage("123", JSONObject().put("code", -101).put("message", "no login")) }.exceptionOrNull()
        assertEquals(MediaErrorCode.AUTH_REQUIRED, MediaErrors.classify(authErr?.message.orEmpty()))
        val riskErr = runCatching { BilibiliProfileInput.parsePage("123", JSONObject().put("code", -352).put("message", "risk")) }.exceptionOrNull()
        assertEquals(MediaErrorCode.CHALLENGE_REQUIRED, MediaErrors.classify(riskErr?.message.orEmpty()))
    }
}
