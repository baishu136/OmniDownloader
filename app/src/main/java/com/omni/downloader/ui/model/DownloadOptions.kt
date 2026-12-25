package com.omni.downloader.ui.model

import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.ui.localization.AppStrings
import com.omni.downloader.ui.localization.ZhHansStrings
import java.util.Locale

/** A muxed source can contain audio without a separate audio-only rendition. */
internal fun VideoMetadata.supportsAudioExtraction(): Boolean =
    availableAudioFormats.any { !it.isSynthetic } || availableVideoFormats.any {
        !it.isSynthetic && !it.isVideoOnly && it.acodec.isNotBlank() && !it.acodec.equals("none", true)
    }

/** Ugoira MP4/GIF/ZIP are export choices, not competing source qualities. */
internal fun VideoMetadata.hasSourceQualityChoices(): Boolean = availableVideoFormats.any {
    it.height > 0 && !it.isSynthetic && !it.formatId.startsWith("ugoira_")
}

/** Resolve reference dimensions only for synthetic placeholder rows. */
private fun referenceFormat(format: FormatOption, alternatives: List<FormatOption>): FormatOption {
    val reference = if (format.isSynthetic && (format.width <= 0 || format.height <= 0)) {
        alternatives.filter { !it.isSynthetic && it.width > 0 && it.height > 0 && !it.isAudioOnly }
            .maxByOrNull { it.width.toLong() * it.height }
    } else null
    return reference ?: format
}

/** Show only source dimensions, output container and known size; never invent an estimate. */
internal fun formatDisplaySummary(
    format: FormatOption,
    alternatives: List<FormatOption> = emptyList(),
    strings: AppStrings = ZhHansStrings
): String {
    val shown = referenceFormat(format, alternatives)
    val dimensions = if (shown.width > 0 && shown.height > 0) "${shown.width}×${shown.height}" else strings.resolutionPending
    val container = if (format.formatId == "ugoira_zip") "ZIP + JSON" else format.ext.uppercase(Locale.ROOT).ifBlank { strings.formatPending }
    return "$dimensions · $container · ${shown.approximateSize.ifBlank { strings.sizePending }}"
}

/** 与 PC 端 FormatTile 一致的主分辨率标题（优先展示具体像素宽高）。 */
internal fun tileResolutionText(
    format: FormatOption,
    alternatives: List<FormatOption> = emptyList(),
    strings: AppStrings = ZhHansStrings
): String {
    val shown = referenceFormat(format, alternatives)
    return if (shown.width > 0 && shown.height > 0) {
        "${shown.width}×${shown.height}"
    } else {
        format.resolutionLabel.ifBlank { strings.resolutionPending }
    }
}

/** 与 PC 端一致的右上角清晰度档位标签（8K / 6K / 5K / 4K / 1080p 等）。 */
internal fun tileTierBadgeText(format: FormatOption, alternatives: List<FormatOption> = emptyList()): String {
    val shown = referenceFormat(format, alternatives)
    val edge = if (shown.width > 0 && shown.height > 0) minOf(shown.width, shown.height) else maxOf(shown.width, shown.height)
    if (edge <= 0) return ""
    return when {
        edge >= 4320 -> "8K"
        edge >= 3240 -> "6K"
        edge >= 2880 -> "5K"
        edge >= 2160 -> "4K"
        else -> "${edge}p"
    }
}

internal fun isFourKOrAbove(format: FormatOption, alternatives: List<FormatOption> = emptyList()): Boolean {
    val shown = referenceFormat(format, alternatives)
    val edge = if (shown.width > 0 && shown.height > 0) minOf(shown.width, shown.height) else maxOf(shown.width, shown.height)
    if (edge >= 2160) return true
    val lbl = format.resolutionLabel.uppercase(Locale.ROOT)
    return "4K" in lbl || "5K" in lbl || "6K" in lbl || "8K" in lbl || "2160" in lbl || "4320" in lbl
}

internal fun isHdrFormat(format: FormatOption): Boolean =
    (format.dynamicRange.isNotBlank() && !format.dynamicRange.equals("SDR", ignoreCase = true)) ||
        format.note.contains("HDR", ignoreCase = true) ||
        format.note.contains("HLG", ignoreCase = true) ||
        format.note.contains("Dolby", ignoreCase = true)

internal fun isHiResFormat(format: FormatOption): Boolean {
    val ext = format.ext.trim().lowercase(Locale.ROOT)
    if (ext in setOf("flac", "alac", "wav", "dsf", "ape")) return true
    val combined = "${format.resolutionLabel} ${format.note} ${format.acodec} ${format.vcodec}".lowercase(Locale.ROOT)
    if (combined.contains("hi-res") || combined.contains("hires") || combined.contains("hi res") ||
        combined.contains("无损") || combined.contains("lossless") || combined.contains("atmos") ||
        combined.contains("24bit") || combined.contains("96khz") || combined.contains("192khz") ||
        combined.contains("flac") || combined.contains("alac") || combined.contains("臻彩") ||
        combined.contains("高码率")
    ) return true
    return format.videoBitrateKbps >= 20000.0
}

/** 提取 PC 端一致的高规格哑光金色徽章（8K / 4K / Dolby Vision / HDR / Hi-Res / 120FPS）。 */
internal fun premiumBadges(format: FormatOption, alternatives: List<FormatOption> = emptyList()): List<String> {
    val badges = mutableListOf<String>()
    val tier = tileTierBadgeText(format, alternatives)
    if (tier in setOf("8K", "6K", "5K", "4K")) {
        badges += tier
    } else if (format.formatId.startsWith("bili_127_") || format.formatId.startsWith("127-")) {
        badges += "8K"
    } else if (format.formatId.startsWith("bili_120_") || format.formatId.startsWith("120-")) {
        badges += "4K"
    } else if (isFourKOrAbove(format, alternatives)) {
        val lbl = format.resolutionLabel.uppercase(Locale.ROOT)
        badges += if ("8K" in lbl || "4320" in lbl) "8K" else "4K"
    }

    val dynText = "${format.dynamicRange} ${format.note} ${format.resolutionLabel}".uppercase(Locale.ROOT)
    when {
        "DOLBY" in dynText || "DOVI" in dynText ||
            format.formatId.startsWith("126-") || format.formatId.startsWith("bili_126_") -> badges += "Dolby Vision"
        "HDR10+" in dynText -> badges += "HDR10+"
        "HLG" in dynText -> badges += "HLG"
        isHdrFormat(format) ||
            format.formatId.startsWith("125-") || format.formatId.startsWith("bili_125_") -> badges += "HDR"
    }

    if (isHiResFormat(format)) badges += "Hi-Res"
    if (format.fps >= 100 && badges.size < 3) badges += "${format.fps}FPS"
    return badges
}

internal fun formatCodecTag(vcodec: String): String {
    if (vcodec.isBlank() || vcodec.equals("none", ignoreCase = true)) return ""
    val lower = vcodec.lowercase(Locale.ROOT)
    return when {
        lower.startsWith("avc") || "h264" in lower -> "H.264"
        lower.startsWith("hev") || lower.startsWith("hvc") || "h265" in lower -> "HEVC"
        lower.startsWith("av01") || lower == "av1" -> "AV1"
        lower.startsWith("vp09") || lower.startsWith("vp9") -> "VP9"
        else -> vcodec.substringBefore('.').uppercase(Locale.ROOT)
    }
}

/** 与 PC 端 DisplayCodecBadgeTag 一致的编码胶囊短标签。 */
internal fun displayCodecBadgeTag(vcodec: String): String {
    val lower = vcodec.lowercase(Locale.ROOT)
    return when {
        lower.startsWith("avc") || "h264" in lower -> "AVC"
        lower.startsWith("hev") || lower.startsWith("hvc") || "h265" in lower -> "HEVC"
        lower.startsWith("av01") || lower == "av1" -> "AV1"
        lower.startsWith("vp09") || lower.startsWith("vp9") -> "VP9"
        else -> formatCodecTag(vcodec)
    }
}

/** 与 PC 端 BuildCompactFormatText 一致的去重中行摘要（避免右上角已标 HDR / >=100FPS 时重复）。 */
internal fun compactFormatText(
    format: FormatOption,
    includeCodec: Boolean,
    alternatives: List<FormatOption> = emptyList(),
    strings: AppStrings = ZhHansStrings
): String {
    val badges = premiumBadges(format, alternatives)
    val hasFpsBadge = badges.any { it.endsWith("FPS", ignoreCase = true) }
    val hasHdrBadge = badges.any {
        it.contains("HDR", ignoreCase = true) || it.contains("HLG", ignoreCase = true) || it.contains("Dolby", ignoreCase = true)
    }
    val container = if (format.formatId == "ugoira_zip") {
        "ZIP + JSON"
    } else {
        format.ext.uppercase(Locale.ROOT).ifBlank { strings.formatPending }
    }
    val parts = mutableListOf(container)
    if (includeCodec) {
        val codec = formatCodecTag(format.vcodec)
        if (codec.isNotEmpty()) parts += codec
    }
    if (format.fps >= 50 && !hasFpsBadge) parts += "${format.fps}fps"
    if (!hasHdrBadge && format.dynamicRange.isNotBlank() && !format.dynamicRange.equals("SDR", ignoreCase = true)) {
        parts += format.dynamicRange.uppercase(Locale.ROOT)
    }
    return parts.joinToString(" · ")
}

/** 与 PC 端 TileSizeText 一致的底行体积或码率摘要。 */
internal fun tileSizeText(
    format: FormatOption,
    alternatives: List<FormatOption> = emptyList(),
    strings: AppStrings = ZhHansStrings
): String {
    if (format.isLocalTranscode) return strings.localTranscodeBadge
    val shown = referenceFormat(format, alternatives)
    return when {
        shown.approximateSize.isNotBlank() -> shown.approximateSize
        shown.videoBitrateKbps >= 1000.0 -> String.format(Locale.ROOT, "%.1f Mbps", shown.videoBitrateKbps / 1000.0)
        shown.videoBitrateKbps > 0.0 -> String.format(Locale.ROOT, "%.0f kbps", shown.videoBitrateKbps)
        else -> strings.sizePending
    }
}

/** 计算存在多条同分辨率流的标题集合，用于突出显示编码胶囊。 */
internal fun duplicateTileResolutions(
    formats: List<FormatOption>,
    strings: AppStrings = ZhHansStrings
): Set<String> = formats
    .groupingBy { tileResolutionText(it, formats, strings) }
    .eachCount()
    .filterValues { it > 1 }
    .keys
