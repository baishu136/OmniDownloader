package com.omni.downloader.engine

import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import org.junit.Assert.*
import org.junit.Test

class GifMediaPolicyTest {
    private val syntheticGif = FormatOption(
        formatId = "gif",
        resolutionLabel = "GIF 动图 (原画循环)",
        ext = "gif",
        isSynthetic = true
    )
    private val tweetVideoMp4 = FormatOption(
        formatId = "http-0",
        resolutionLabel = "360p · 360×480",
        width = 360,
        height = 480,
        ext = "mp4",
        isVideoOnly = true,
        sourceUrl = "https://video.twimg.com/tweet_video/HY0ktRjaIAAs4M4.mp4",
        vcodec = "unknown",
        acodec = ""
    )
    private val xGifMeta = VideoMetadata(
        url = "https://x.com/Snackzhou/status/2129398591928279285",
        title = "X animated gif",
        siteName = "X (Twitter)",
        isGif = true,
        availableVideoFormats = listOf(syntheticGif, tweetVideoMp4)
    )

    @Test fun directGifUrlsUseThePathNotTheQuery() {
        assertTrue(UrlSniffer.isDirectMediaUrl("https://example.test/a.GIF?token=xyz"))
        assertFalse(UrlSniffer.isDirectMediaUrl("https://example.test/api/page?image=a.gif"))
        assertFalse(UrlSniffer.isDirectMediaUrl("https://example.test/a.gif.html"))
    }

    @Test fun silentLoopDoesNotInheritUnrelatedAudioRequirements() {
        val withAudio = xGifMeta.copy(availableAudioFormats = listOf(tweetVideoMp4.copy(isAudioOnly = true)))
        assertFalse(GifMediaPolicy.requiresAudio(withAudio, tweetVideoMp4))
        assertFalse(GifMediaPolicy.requiresAudio(withAudio, tweetVideoMp4.copy(ext = "gif", sourceUrl = "https://example.test/a.gif")))
        assertTrue(GifMediaPolicy.requiresAudio(withAudio.copy(isGif = false), tweetVideoMp4.copy(sourceUrl = "https://example.test/a.mp4")))
    }

    @Test fun xAnimatedGifHidesPlaceholderInVideoModeAndKeepsDirectMp4Url() {
        assertTrue(GifMediaPolicy.isSelfContainedXAnimatedGif(tweetVideoMp4))
        assertTrue(GifMediaPolicy.canUseDirectXStream(tweetVideoMp4))

        val videoChoices = GifMediaPolicy.selectableFormatsForMode(xGifMeta.availableVideoFormats, DownloadType.VIDEO_WITH_AUDIO)
        assertEquals(listOf(tweetVideoMp4), videoChoices)

        val resolvedVideo = GifMediaPolicy.resolveFormatForDownload(xGifMeta, DownloadType.VIDEO_WITH_AUDIO, syntheticGif)
        assertEquals(tweetVideoMp4, resolvedVideo)
        assertEquals(tweetVideoMp4.sourceUrl, GifMediaPolicy.resolveDirectMediaUrl(xGifMeta, resolvedVideo))

        // GIF 模式下即使仍选中占位项，也能直接拉取 tweet_video MP4 再转为 GIF
        assertEquals(tweetVideoMp4.sourceUrl, GifMediaPolicy.resolveDirectMediaUrl(xGifMeta, syntheticGif))
    }

    @Test fun regularVideoOnlyXStreamStillRequiresMuxing() {
        val regularVideoOnly = tweetVideoMp4.copy(sourceUrl = "https://video.twimg.com/ext_tw_video/123/pu/vid/720x1280/a.mp4")
        assertFalse(GifMediaPolicy.isSelfContainedXAnimatedGif(regularVideoOnly))
        assertFalse(GifMediaPolicy.canUseDirectXStream(regularVideoOnly))
    }

    @Test fun multiMediaSelectionPreservesExplicitVideoModeForGifItems() {
        assertEquals(DownloadType.VIDEO_WITH_AUDIO, GifMediaPolicy.resolveMultiMediaDownloadType(DownloadType.VIDEO_WITH_AUDIO, itemIsGif = true))
        assertEquals(DownloadType.VIDEO_ONLY, GifMediaPolicy.resolveMultiMediaDownloadType(DownloadType.VIDEO_ONLY, itemIsGif = true))
        assertEquals(DownloadType.GIF, GifMediaPolicy.resolveMultiMediaDownloadType(DownloadType.GIF, itemIsGif = true))
        assertEquals(DownloadType.GIF, GifMediaPolicy.resolveMultiMediaDownloadType(DownloadType.AUDIO_ONLY, itemIsGif = true))
        assertEquals(DownloadType.COVER, GifMediaPolicy.resolveMultiMediaDownloadType(DownloadType.COVER, itemIsGif = true))
    }

    @Test fun gifCommandPlanUsesPrimaryVideoStreamSquareEvenScaleFullPaletteAndCompatFallback() {
        val plan = FFmpegExecutor.buildGifCommands(
            ffmpegPath = "ffmpeg",
            inputPath = "/tmp/in.mp4",
            palettePath = "/tmp/pal.png",
            outputPath = "/tmp/out.gif",
            fps = 20,
            maxWidth = 640,
            maxDurationSec = 10
        )

        val palStr = plan.primaryPaletteCmd.joinToString(" ")
        assertTrue(palStr.contains("-map 0:v:0"))
        assertTrue(palStr.contains("trim=duration=10,setpts=PTS-STARTPTS,fps=20:eof_action=pass,scale='min(640,iw)':-2:flags=lanczos,setsar=1"))
        assertTrue(palStr.contains("stats_mode=full"))

        val encStr = plan.primaryEncodeCmd.joinToString(" ")
        assertTrue(encStr.contains("[0:v:0]"))
        assertTrue(encStr.contains("bayer_scale=5:diff_mode=rectangle"))
        assertTrue(encStr.contains("-gifflags -transdiff-offsetting"))
        assertTrue(encStr.contains("-loop 0 -t 10 -f gif /tmp/out.gif"))

        val compatPalStr = plan.compatPaletteCmd.joinToString(" ")
        assertTrue(compatPalStr.contains("format=rgb24,palettegen=max_colors=256:reserve_transparent=0:stats_mode=full"))
        val compatEncStr = plan.compatEncodeCmd.joinToString(" ")
        assertTrue(compatEncStr.contains("-gifflags -transdiff-offsetting"))
        assertTrue(compatEncStr.contains("-f gif /tmp/out.gif"))

        val fallbackStr = plan.fallbackEncodeCmd.joinToString(" ")
        assertTrue(fallbackStr.contains("-pix_fmt rgb8"))
        assertTrue(fallbackStr.contains("-gifflags -transdiff-offsetting"))
    }
}
