package com.omni.downloader.engine

import org.junit.Assert.assertEquals
import org.junit.Test

class BiliCoverPolicyTest {
    @Test fun multipartDownloadsUseTheArchiveCoverInsteadOfPreviewFrames() {
        // Issue #15: the 2560x1440 expected attachment matches data.pic;
        // the incorrect 1280x720 P2 image matches pages[1].first_frame.
        val archive = "https://i2.hdslb.com/bfs/archive/official-cover.jpg"
        val previewFrames = listOf(
            "https://i2.hdslb.com/bfs/storyff/part1_firsti.jpg",
            "https://i2.hdslb.com/bfs/storyff/part2_firsti.jpg"
        )
        for (preview in previewFrames) assertEquals(archive, BiliCoverPolicy.thumbnail(archive, preview))
    }

    @Test fun aMissingArchiveCoverCanFallBackToThePartPreview() {
        val preview = "https://i2.hdslb.com/bfs/storyff/part_firsti.jpg"
        assertEquals(preview, BiliCoverPolicy.thumbnail("", preview))
        assertEquals(preview, BiliCoverPolicy.thumbnail("   ", preview))
        assertEquals("", BiliCoverPolicy.thumbnail("", ""))
    }

    @Test fun protocolRelativeCoversAndFallbacksUseHttpsWithoutResizingTheOriginal() {
        val path = "//i2.hdslb.com/bfs/archive/cover.jpg"
        assertEquals("https:$path", BiliCoverPolicy.thumbnail(path))
        assertEquals("https:$path", BiliCoverPolicy.thumbnail("", path))
        val signed = "https://i2.hdslb.com/bfs/archive/cover.jpg?token=original"
        assertEquals(signed, BiliCoverPolicy.thumbnail(signed))
    }
}
