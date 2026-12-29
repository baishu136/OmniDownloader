package com.omni.downloader.engine

import com.omni.downloader.data.model.AudioFormat
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DownloadRuleEngineTest {

    private fun sampleFormats(): List<FormatOption> = listOf(
        FormatOption(
            formatId = "2160-av1",
            resolutionLabel = "2160p",
            width = 3840,
            height = 2160,
            vcodec = "av01.0.12M.08",
            fps = 60,
            dynamicRange = "HDR",
            isVideoOnly = true
        ),
        FormatOption(
            formatId = "1080-avc",
            resolutionLabel = "1080p",
            width = 1920,
            height = 1080,
            vcodec = "avc1.640028",
            fps = 30,
            dynamicRange = "SDR",
            isVideoOnly = true
        ),
        FormatOption(
            formatId = "1080-hevc",
            resolutionLabel = "1080p",
            width = 1920,
            height = 1080,
            vcodec = "hev1.1.6.L120",
            fps = 60,
            dynamicRange = "SDR",
            isVideoOnly = true
        ),
        FormatOption(
            formatId = "720-avc",
            resolutionLabel = "720p",
            width = 1280,
            height = 720,
            vcodec = "avc1.4D401F",
            fps = 30,
            dynamicRange = "SDR",
            isVideoOnly = false
        )
    )

    @Test
    fun parsesSingleArrayAndEnvelopeJson() {
        val single = DownloadRuleEngine.parseImportedJson(
            """{"name":"B站1080p","priority":50,"match":{"platforms":["哔哩哔哩"]},"quality":{"strategy":"max_height","resolution":1080,"codec":"h265","container":"mkv"}}"""
        ).getOrThrow()
        assertEquals(1, single.size)
        assertEquals("hev1", single[0].quality.codec)
        assertEquals("mkv", single[0].quality.container)

        val array = DownloadRuleEngine.parseImportedJson(
            """[{"id":"r1","name":"R1"},{"id":"r2","name":"R2"}]"""
        ).getOrThrow()
        assertEquals(listOf("r1", "r2"), array.map { it.id })

        val envelope = DownloadRuleEngine.parseImportedJson(
            """{"version":1,"rules":[{"name":"Wrapped","execution":{"action":"auto_download"},"files":{"duplicatePolicy":"skip"}}]}"""
        ).getOrThrow()
        assertEquals(1, envelope.size)
        assertEquals("auto_download", envelope[0].execution.action)
        assertEquals("skip", envelope[0].files.duplicatePolicy)
    }

    @Test
    fun rejectsInvalidJsonRegexAndOversizedInput() {
        assertTrue(DownloadRuleEngine.parseImportedJson("{not json").isFailure)
        assertTrue(DownloadRuleEngine.parseImportedJson("""{"name":"bad","match":{"titleRegex":"[unclosed"}}""").isFailure)
        val oversized = " ".repeat(DownloadRuleEngine.MAX_JSON_BYTES + 10) + "{}"
        assertTrue(DownloadRuleEngine.parseImportedJson(oversized).isFailure)
    }

    @Test
    fun respectsMasterToggleActiveRuleIdAndPriority() {
        val low = DownloadRule(id = "low", name = "Low", priority = 10, match = RuleMatchConfig(platforms = listOf("哔哩哔哩")))
        val high = DownloadRule(id = "high", name = "High", priority = 200, match = RuleMatchConfig(platforms = listOf("哔哩哔哩")))
        val other = DownloadRule(id = "yt", name = "YouTube", priority = 500, match = RuleMatchConfig(platforms = listOf("YouTube")))
        val ctx = RuleMatchContext(url = "https://www.bilibili.com/video/BV1xx411c7mD", platform = "哔哩哔哩", title = "测试视频", durationSec = 180)

        assertNull(DownloadRuleEngine.match(listOf(low, high, other), rulesEnabled = false, activeRuleId = DownloadRuleEngine.ACTIVE_AUTO, context = ctx))
        assertEquals("high", DownloadRuleEngine.match(listOf(low, high, other), rulesEnabled = true, activeRuleId = DownloadRuleEngine.ACTIVE_AUTO, context = ctx)?.id)
        assertEquals("low", DownloadRuleEngine.match(listOf(low, high, other), rulesEnabled = true, activeRuleId = "low", context = ctx)?.id)
        assertNull(DownloadRuleEngine.match(listOf(low, high, other), rulesEnabled = true, activeRuleId = "yt", context = ctx))
    }

    @Test
    fun selectsExactFallbackAndStrictFormats() {
        val meta = VideoMetadata(
            url = "https://www.bilibili.com/video/BV1xx411c7mD",
            title = "测试",
            siteName = "哔哩哔哩",
            availableVideoFormats = sampleFormats()
        )
        val exactRule = DownloadRule(
            id = "exact",
            name = "1080p HEVC",
            download = RuleDownloadConfig(mode = "VIDEO_WITH_AUDIO", saveCover = true),
            quality = RuleQualityConfig(strategy = "max_height", resolution = 1080, codec = "h265", minFps = 60, container = "mkv", fallback = "exact_or_fail"),
            files = RuleFileConfig(duplicatePolicy = "overwrite"),
            execution = RuleExecutionConfig(action = "auto_download")
        )
        val plan = DownloadRuleEngine.planForVideo(meta, exactRule)
        assertEquals("1080-hevc", plan.selectedFormat?.formatId)
        assertEquals(DownloadType.VIDEO_WITH_AUDIO, plan.downloadType)
        assertEquals("mkv", plan.container)
        assertTrue(plan.saveCover)
        assertEquals("overwrite", plan.duplicatePolicy)
        assertTrue(plan.autoDownload)

        val missingStrict = exactRule.copy(quality = exactRule.quality.copy(resolution = 480, codec = "av1", fallback = "exact_or_fail"))
        assertNull(DownloadRuleEngine.planForVideo(meta, missingStrict).selectedFormat)

        val missingFallback = missingStrict.copy(quality = missingStrict.quality.copy(fallback = "best_available"))
        assertNotNull(DownloadRuleEngine.planForVideo(meta, missingFallback).selectedFormat)
    }

    @Test
    fun parsesDurationsAndAudioMode() {
        assertEquals(348, DownloadRuleEngine.parseDurationSeconds(durationText = "05:48"))
        assertEquals(3723, DownloadRuleEngine.parseDurationSeconds(durationText = "1:02:03"))
        assertEquals(95, DownloadRuleEngine.parseDurationSeconds(durationText = "05:48", expectedDurationMs = 95_400L))
        assertEquals(42, DownloadRuleEngine.parseDurationSeconds(durationText = "42秒"))

        val meta = VideoMetadata(url = "https://example.com/v", title = "音频测试")
        val audioRule = DownloadRule(
            id = "audio",
            name = "Audio FLAC",
            download = RuleDownloadConfig(mode = "AUDIO_ONLY"),
            quality = RuleQualityConfig(audioFormat = "flac")
        )
        val plan = DownloadRuleEngine.planForVideo(meta, audioRule)
        assertEquals(DownloadType.AUDIO_ONLY, plan.downloadType)
        assertEquals(AudioFormat.FLAC, plan.audioFormat)
        assertEquals("flac", plan.container)
    }

    @Test
    fun enforcesThreeCategoryIsolationAndSupportsJsonEditing() {
        val imported = DownloadRuleEngine.parseImportedJson(
            """{"name":"批量转音频","download":{"mode":"AUDIO_ONLY"}}""",
            defaultCategory = RuleCategory.BATCH
        ).getOrThrow()
        assertEquals(RuleCategory.BATCH, imported[0].category)

        val colRule = DownloadRule(id = "c1", name = "合集", category = RuleCategory.COLLECTION, match = RuleMatchConfig(platforms = listOf("哔哩哔哩")))
        val batchRule = imported[0]
        val qpRule = DownloadRule(id = "q1", name = "快解", category = RuleCategory.QUICK_PARSE, match = RuleMatchConfig(platforms = listOf("哔哩哔哩")))
        val disabledQp = DownloadRule(id = "q0", name = "禁用快解", category = RuleCategory.QUICK_PARSE, enabled = false, priority = 999)
        val allRules = listOf(colRule, batchRule, qpRule, disabledQp)
        val ctx = RuleMatchContext(url = "https://www.bilibili.com/video/BV1xx411c7mD", platform = "哔哩哔哩", title = "demo")

        assertEquals("c1", DownloadRuleEngine.match(allRules, true, DownloadRuleEngine.ACTIVE_AUTO, ctx, RuleCategory.COLLECTION)?.id)
        assertEquals(batchRule.id, DownloadRuleEngine.match(allRules, true, DownloadRuleEngine.ACTIVE_AUTO, ctx, RuleCategory.BATCH)?.id)
        assertEquals("q1", DownloadRuleEngine.match(allRules, true, DownloadRuleEngine.ACTIVE_AUTO, ctx, RuleCategory.QUICK_PARSE)?.id)
        assertNull(DownloadRuleEngine.match(allRules, true, "c1", ctx, RuleCategory.BATCH))

        val edited = DownloadRuleEngine.parseEditedRuleJson(
            """{"name":"改名并切到合集","category":"collection","priority":300,"enabled":true}""",
            batchRule
        ).getOrThrow()
        assertEquals(batchRule.id, edited.id)
        assertEquals(RuleCategory.COLLECTION, edited.category)
        assertEquals(300, edited.priority)
        assertTrue(DownloadRuleEngine.parseEditedRuleJson("""[{"name":"arr"}]""", batchRule).isFailure)
    }

    @Test
    fun enforcesSingleEnabledRulePerCategoryWhileAllowingCrossCategory() {
        val cLow = DownloadRule(id = "c1", name = "合集低优先", category = RuleCategory.COLLECTION, enabled = true, priority = 10)
        val cHigh = DownloadRule(id = "c2", name = "合集高优先", category = RuleCategory.COLLECTION, enabled = true, priority = 200)
        val bOne = DownloadRule(id = "b1", name = "批量1", category = RuleCategory.BATCH, enabled = true, priority = 50)
        val bTwo = DownloadRule(id = "b2", name = "批量2", category = RuleCategory.BATCH, enabled = true, priority = 80)
        val qOff = DownloadRule(id = "q1", name = "快解关闭", category = RuleCategory.QUICK_PARSE, enabled = false, priority = 100)

        // 未指定 preferredId 时按分类保留优先级最高者，跨分类可共存
        val byPriority = DownloadRuleEngine.enforceSingleEnabledPerCategory(listOf(cLow, cHigh, bOne, bTwo, qOff))
        assertEquals(listOf("c2", "b2"), byPriority.filter { it.enabled }.map { it.id })

        // 指定 preferredId 时优先保留该条，且不影响其他分类
        val byPreferred = DownloadRuleEngine.enforceSingleEnabledPerCategory(listOf(cLow, cHigh, bOne, bTwo, qOff), preferredId = "c1")
        assertEquals(listOf("c1", "b2"), byPreferred.filter { it.enabled }.map { it.id })

        // 全部关闭时允许空启用态
        val allOff = DownloadRuleEngine.enforceSingleEnabledPerCategory(listOf(cLow.copy(enabled = false), bOne.copy(enabled = false)))
        assertTrue(allOff.none { it.enabled })
    }

    @Test
    fun normalizesQuickDownloadMultiPolicyValues() {
        assertEquals(com.omni.downloader.data.repository.SettingsRepository.QUICK_MULTI_ASK, com.omni.downloader.data.repository.SettingsRepository.normalizeQuickDownloadMultiPolicy(null))
        assertEquals(com.omni.downloader.data.repository.SettingsRepository.QUICK_MULTI_ASK, com.omni.downloader.data.repository.SettingsRepository.normalizeQuickDownloadMultiPolicy("unknown"))
        assertEquals(com.omni.downloader.data.repository.SettingsRepository.QUICK_MULTI_SINGLE, com.omni.downloader.data.repository.SettingsRepository.normalizeQuickDownloadMultiPolicy(" SINGLE "))
        assertEquals(com.omni.downloader.data.repository.SettingsRepository.QUICK_MULTI_ALL, com.omni.downloader.data.repository.SettingsRepository.normalizeQuickDownloadMultiPolicy("All"))
    }
}
