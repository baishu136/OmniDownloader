package com.omni.downloader.ui.model

import com.omni.downloader.data.model.FormatOption
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class FormatTileMetadataTest {
    @Test
    fun buildsPcParityBadgesCodecAndDeduplicatedFormatText() {
        val hdr4k = FormatOption(
            formatId = "f1",
            resolutionLabel = "4K HDR",
            width = 3840,
            height = 2160,
            fps = 120,
            ext = "mp4",
            vcodec = "hev1.2.4.L153",
            dynamicRange = "HDR10+",
            approximateSize = "842.0 MB"
        )
        assertEquals("3840×2160", tileResolutionText(hdr4k))
        assertEquals("4K", tileTierBadgeText(hdr4k))
        assertEquals(listOf("4K", "HDR10+", "120FPS"), premiumBadges(hdr4k))
        assertEquals("HEVC", displayCodecBadgeTag(hdr4k.vcodec))
        // 已由顶部金标展示 HDR10+ 和 120FPS，中行不再重复
        assertEquals("MP4", compactFormatText(hdr4k, includeCodec = false))
        assertEquals("842.0 MB", tileSizeText(hdr4k))
    }

    @Test
    fun detectsDuplicateResolutionsAndBitrateFallback() {
        val a = FormatOption("a", "1080p", width = 1920, height = 1080, fps = 60, ext = "mp4", vcodec = "av01.0.08M.08", videoBitrateKbps = 4500.0)
        val b = FormatOption("b", "1080p", width = 1920, height = 1080, fps = 30, ext = "mp4", vcodec = "avc1.640028", approximateSize = "191.8 MB")
        val dupes = duplicateTileResolutions(listOf(a, b))
        assertTrue("1920×1080" in dupes)
        assertEquals("AV1", displayCodecBadgeTag(a.vcodec))
        assertEquals("AVC", displayCodecBadgeTag(b.vcodec))
        assertEquals("MP4 · 60fps", compactFormatText(a, includeCodec = false))
        assertEquals("4.5 Mbps", tileSizeText(a))
    }

    @Test
    fun handlesUgoiraZipContainerLabel() {
        val zip = FormatOption("ugoira_zip", "原始帧资源", width = 720, height = 1280, ext = "zip")
        assertEquals("ZIP + JSON", compactFormatText(zip, includeCodec = false))
    }

    @Test
    fun detectsBilibiliGoldSpecBadgesFromQualityIdsAndBitrate() {
        val hdr4k = FormatOption(
            formatId = "bili_125_12",
            resolutionLabel = "4K",
            width = 3840,
            height = 2160,
            fps = 60,
            ext = "mp4",
            vcodec = "hev1.1.6.L150",
            videoBitrateKbps = 24000.0
        )
        assertEquals(listOf("4K", "HDR", "Hi-Res"), premiumBadges(hdr4k))

        val dolby = FormatOption(
            formatId = "bili_126_12",
            resolutionLabel = "1080p",
            width = 1920,
            height = 1080,
            fps = 30,
            ext = "mp4",
            vcodec = "hev1.1.6.L120"
        )
        assertEquals(listOf("Dolby Vision"), premiumBadges(dolby))
    }
}
