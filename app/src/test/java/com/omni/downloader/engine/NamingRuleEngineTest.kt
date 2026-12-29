package com.omni.downloader.engine

import com.omni.downloader.data.model.DownloadType
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class NamingRuleEngineTest {

    @Test
    fun defaultNamingRespectsPrioritySkipsMissingAndFallsBack() {
        val def = DefaultNamingConfig()
        val counter: (String, Int, Int, Int, String) -> String = { _, _, _, pad, _ -> "1".padStart(pad, '0') }

        val full = NamingRuleEngine.resolve(
            NamingContext(title = "4K演示", author = "极客UP", url = "https://www.bilibili.com/video/BV1xx411c7mD", platform = "哔哩哔哩"),
            def, emptyList(), true, counter
        )
        assertEquals("default", full.source)
        assertEquals("极客UP-4K演示-bilibili.com_video_BV1xx411c7mD", full.filename)

        val noAuthor = NamingRuleEngine.resolve(
            NamingContext(title = "无作者", author = "", url = "https://www.youtube.com/watch?v=abc"),
            def, emptyList(), true, counter
        )
        assertEquals("无作者-youtube.com_watch", noAuthor.filename)

        val allMissing = NamingRuleEngine.resolve(
            NamingContext(title = "", author = "", url = "", systemFallback = "OmniMedia_sys"),
            def, emptyList(), true, counter
        )
        assertEquals("system", allMissing.source)
        assertEquals("OmniMedia_sys", allMissing.filename)
    }

    @Test
    fun singleJsonSupportsSharedSingleCollectionOverridesFunctionsAndCounter() {
        val raw = """
            {
              "name": "B站合集分离规则",
              "priority": 10,
              "match": { "platforms": ["哔哩哔哩"] },
              "shared": {
                "separator": "-",
                "variables": { "ep": "{pad(episodeIndex, 3, '0')}" },
                "counter": { "scope": "rule", "start": 1, "step": 1, "pad": 3 }
              },
              "single": { "template": "{join('-', upper(author), strip_emoji(title), seq(), hash(url, 6))}" },
              "collection": {
                "collectionSubfolder": true,
                "collectionDirTemplate": "{collectionTitle}",
                "template": "{join('-', ep, truncate(clean(title), 16), default(author, '匿名'))}"
              },
              "overrides": {
                "audio": { "template": "AUD-{lower(author)}-{coalesce(resolution, 'HQ')}-{seq(4)}" }
              }
            }
        """.trimIndent()
        val rule = NamingRuleEngine.parseImportedJson(raw).getOrThrow().first()
        var n = 1
        val counter: (String, Int, Int, Int, String) -> String = { _, _, _, pad, _ -> (n++).toString().padStart(pad, '0') }

        val s = NamingRuleEngine.resolve(
            NamingContext(title = "🚀 极速", author = "upa", url = "https://www.bilibili.com/video/BV1", platform = "哔哩哔哩", isCollection = false),
            DefaultNamingConfig(), listOf(rule), true, counter
        )
        assertEquals("rule", s.source)
        assertTrue(s.filename.startsWith("UPA-极速-001-"))

        val c = NamingRuleEngine.resolve(
            NamingContext(title = "第一课", author = "老师", url = "https://www.bilibili.com/video/BV9?p=2", platform = "哔哩哔哩", collectionTitle = "教程合集", episodeIndex = 2, episodeTotal = 8, isCollection = true),
            DefaultNamingConfig(), listOf(rule), true, counter
        )
        assertEquals("002-第一课-老师", c.filename)
        assertEquals("教程合集", c.subdir)

        val a = NamingRuleEngine.resolve(
            NamingContext(title = "OST", author = "Composer", url = "https://www.bilibili.com/video/BV3", platform = "哔哩哔哩", downloadType = DownloadType.AUDIO_ONLY),
            DefaultNamingConfig(), listOf(rule), true, counter
        )
        assertEquals("AUD-composer-HQ-0002", a.filename)

        assertTrue(NamingRuleEngine.parseImportedJson("""{"name":"bad","shared":{"subfolder":"../etc"}}""").isFailure)
        assertTrue(NamingRuleEngine.parseImportedJson("""{"name":"bad","shared":{"template":"$(calc)"}}""").isFailure)
        assertFalse(NamingRuleEngine.parseEditedRuleJson("""[{"name":"arr"}]""", rule).isSuccess)
    }

    @Test
    fun missingOrPunctuationOnlyAuthorSkippedWithoutPlaceholder() {
        val def = DefaultNamingConfig()
        val counter: (String, Int, Int, Int, String) -> String = { _, _, _, pad, _ -> "1".padStart(pad, '0') }

        for (badAuthor in listOf("", "   ", "///", "...", "|?*")) {
            val res = NamingRuleEngine.resolve(
                NamingContext(title = "纯标题视频", author = badAuthor, url = "", platform = "哔哩哔哩"),
                def, emptyList(), true, counter
            )
            assertEquals("纯标题视频", res.filename)
            assertFalse(res.filename.contains("OmniMedia"))
            assertFalse(res.filename.contains("未知"))
            assertEquals("default", res.source)
        }

        val tplRule = NamingRuleEngine.parseImportedJson(
            """{"name":"skip","priority":1,"shared":{"separator":"-","template":"{author} - {title} - {id}"}}"""
        ).getOrThrow().first()
        val out = NamingRuleEngine.resolve(
            NamingContext(title = "///", author = "UP主A", mediaId = "BV123"),
            def, listOf(tplRule), true, counter
        )
        assertEquals("UP主A-BV123", out.filename)
    }

    @Test
    fun enforcesSingleEnabledNamingRuleGlobally() {
        val rHigh = NamingRule(id = "r1", name = "高优先", enabled = true, priority = 10)
        val rLow = NamingRule(id = "r2", name = "低优先", enabled = true, priority = 50)
        val rOff = NamingRule(id = "r3", name = "已禁用", enabled = false, priority = 1)

        // 命名规则按 priority 升序决定优先保留项
        val byPriority = NamingRuleEngine.enforceSingleEnabled(listOf(rLow, rHigh, rOff))
        assertEquals(listOf("r1"), byPriority.filter { it.enabled }.map { it.id })

        // 指定 preferredId 时优先保留用户刚开启的那条
        val byPreferred = NamingRuleEngine.enforceSingleEnabled(listOf(rLow, rHigh, rOff), preferredId = "r2")
        assertEquals(listOf("r2"), byPreferred.filter { it.enabled }.map { it.id })

        // 允许全部关闭（回落默认命名）
        val allOff = NamingRuleEngine.enforceSingleEnabled(listOf(rHigh.copy(enabled = false), rLow.copy(enabled = false)))
        assertTrue(allOff.none { it.enabled })
    }
}
