package com.omni.downloader.engine

import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata

/**
 * 动图（含 X animated_gif / tweet_video）与视频流互转的统一选流策略。
 *
 * 解决以下两类错配问题：
 * 1. X 的 animated_gif 实际源是无音轨 MP4（tweet_video），解析层将其标记为 isVideoOnly = true，
 *    同时在首位插入了 sourceUrl 为空的合成 "gif" 占位项；旧逻辑在用户切到视频模式时仍保留占位项，
 *    并拒绝为 isVideoOnly 的 tweet_video MP4 生成直链。
 * 2. 合集/批量下载时不应强行把用户显式选择的视频模式改回 GIF。
 */
object GifMediaPolicy {
    fun requiresAudio(meta: VideoMetadata, format: FormatOption?): Boolean {
        if (isSelfContainedXAnimatedGif(format) || format?.ext.equals("gif", true)) return false
        val hasAudio = format?.acodec?.let { it.isNotBlank() && it != "none" && it != "unknown" } == true
        return hasAudio || (!meta.isGif && meta.availableAudioFormats.isNotEmpty())
    }

    /** X 的 tweet_video 路径本身是独立的无音轨 MP4，不需要额外音轨即可直接播放和下载。 */
    fun isSelfContainedXAnimatedGif(format: FormatOption?): Boolean =
        format != null && !format.isSynthetic &&
            format.sourceUrl.contains("/tweet_video/", ignoreCase = true)

    fun isSyntheticGifPlaceholder(format: FormatOption?): Boolean =
        format != null && format.isSynthetic &&
            (format.formatId.equals("gif", ignoreCase = true) || format.ext.equals("gif", ignoreCase = true))

    /** X 直链是否可直接交给 OkHttp 通道（普通无音轨分流需走 yt-dlp 混流，tweet_video 除外）。 */
    fun canUseDirectXStream(format: FormatOption?): Boolean =
        format != null && !format.isSynthetic && format.sourceUrl.isNotBlank() &&
            (!format.isVideoOnly || isSelfContainedXAnimatedGif(format))

    /** 在视频/纯画面模式下隐藏合成 "gif" 占位项，避免用户误选空源占位项去下载 MP4。 */
    fun selectableFormatsForMode(formats: List<FormatOption>, type: DownloadType): List<FormatOption> {
        if (type !in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY)) return formats
        val real = formats.filterNot { isSyntheticGifPlaceholder(it) || it.isAudioOnly }
        return real.ifEmpty { formats }
    }

    /** 为实际下载任务解析有效的视频流（必要时从合成 "gif" 占位项回落到真实源流）。 */
    fun resolveFormatForDownload(meta: VideoMetadata, type: DownloadType, selected: FormatOption?): FormatOption? {
        if (selected != null && !isSyntheticGifPlaceholder(selected)) return selected
        if (type in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY) ||
            (type == DownloadType.GIF && meta.siteName == "X (Twitter)")
        ) {
            return meta.availableVideoFormats.firstOrNull { !it.isSynthetic && !it.isAudioOnly && it.sourceUrl.isNotBlank() }
                ?: meta.availableVideoFormats.firstOrNull { !it.isSynthetic && !it.isAudioOnly }
                ?: selected
        }
        return selected
    }

    /** 统一计算 X 平台直链与国内平台直链，避免 tweet_video MP4 因 acodec=none 丢失直链。 */
    fun resolveDirectMediaUrl(meta: VideoMetadata, format: FormatOption?): String {
        if (format != null && !format.isSynthetic && format.ext.equals("gif", true) &&
            UrlSniffer.isGifUrl(format.sourceUrl)) return format.sourceUrl
        if (meta.siteName == "X (Twitter)") {
            val candidate = if (canUseDirectXStream(format)) {
                format
            } else if (meta.isGif && isSyntheticGifPlaceholder(format)) {
                meta.availableVideoFormats.firstOrNull { isSelfContainedXAnimatedGif(it) }
            } else {
                null
            }
            if (candidate != null) return candidate.sourceUrl
        }
        return DomesticMediaSource.url(meta, format)
    }

    /**
     * 多媒体合集下载时尊重用户的显式模式选择：
     * - 封面 / GIF 保持不变；
     * - 显式选择视频或纯画面时保留视频模式，不再把动图强行覆写回 GIF；
     * - 仅当用户选择纯音频而当前项是无声动图时，回落为 GIF 避免必然失败。
     */
    fun resolveMultiMediaDownloadType(requestedType: DownloadType, itemIsGif: Boolean): DownloadType = when {
        requestedType == DownloadType.COVER -> DownloadType.COVER
        requestedType == DownloadType.AUDIO_ONLY && itemIsGif -> DownloadType.GIF
        else -> requestedType
    }
}
