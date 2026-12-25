package com.omni.downloader.engine

import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * 基于已实测的真实高清直链，补充缺失的中间分辨率与压缩编码档位（本地 FFmpeg 转换）。
 *
 * 设计原则：
 * - 绝不伪造超分：只基于分辨率 >= 目标档位的真实源生成转换选项；
 * - 优先选取体积最小且满足分辨率要求的真实源（例如 1080p HEVC 基于 1080p 直链而非 4K 母带）；
 * - 严格保持原片宽高比并对齐为偶数像素；
 * - 若直链列表已包含相同分辨率与编码家族的真实源，则不重复生成。
 */
internal object LocalTranscodeOptions {

    private fun codecFamily(vcodec: String): String = when (val c = vcodec.lowercase().substringBefore('.')) {
        "avc1", "h264", "avc" -> "h264"
        "hvc1", "hev1", "h265", "hevc" -> "hevc"
        "av01", "av1" -> "av1"
        else -> c
    }

    private fun roundEven(value: Double): Int {
        val rounded = value.roundToInt().coerceAtLeast(2)
        return if (rounded % 2 == 0) rounded else rounded + 1
    }

    private fun scaledDimensions(sourceWidth: Int, sourceHeight: Int, targetShortEdge: Int): Pair<Int, Int> {
        val shortEdge = min(sourceWidth, sourceHeight)
        if (shortEdge <= 0 || targetShortEdge >= shortEdge) return roundEven(sourceWidth.toDouble()) to roundEven(sourceHeight.toDouble())
        val ratio = targetShortEdge.toDouble() / shortEdge.toDouble()
        return if (sourceWidth >= sourceHeight) {
            roundEven(sourceWidth * ratio) to roundEven(targetShortEdge.toDouble())
        } else {
            roundEven(targetShortEdge.toDouble()) to roundEven(sourceHeight * ratio)
        }
    }

    fun augmentFormats(metadata: VideoMetadata): VideoMetadata {
        val realFormats = metadata.availableVideoFormats.filter {
            !it.isSynthetic && !it.isAudioOnly && !it.isLocalTranscode &&
                it.width > 0 && it.height > 0 && it.sourceUrl.startsWith("http")
        }
        if (realFormats.isEmpty()) return metadata

        val highest = realFormats.maxByOrNull { it.width.toLong() * it.height } ?: return metadata
        val highestShort = min(highest.width, highest.height)

        fun hasRealVariant(targetShort: Int, codec: String): Boolean {
            val targetFamily = codecFamily(codec)
            return realFormats.any { f ->
                val short = min(f.width, f.height)
                val sameTier = kotlin.math.abs(short - targetShort) <= 32
                val fam = codecFamily(f.vcodec)
                sameTier && fam.isNotBlank() && fam == targetFamily
            }
        }

        fun hasAnyRealTier(targetShort: Int): Boolean =
            realFormats.any { kotlin.math.abs(min(it.width, it.height) - targetShort) <= 32 }

        // 选取满足 min(w, h) >= targetShort 且像素/体积最小的真实源，减少下载与转码耗时
        fun pickSourceFor(targetShort: Int): FormatOption? = realFormats
            .filter { min(it.width, it.height) >= targetShort }
            .minWithOrNull(
                compareBy<FormatOption> { it.width.toLong() * it.height }
                    .thenBy { it.sizeBytes ?: Long.MAX_VALUE }
            )

        val derived = mutableListOf<FormatOption>()

        fun addDerived(source: FormatOption, targetShort: Int, codec: String, keepSourceSize: Boolean = false) {
            val (w, h) = if (keepSourceSize) {
                roundEven(source.width.toDouble()) to roundEven(source.height.toDouble())
            } else {
                scaledDimensions(source.width, source.height, targetShort)
            }
            if (w <= 0 || h <= 0) return
            val id = "local_transcode:${w}x${h}:$codec:${source.sourceUrl.hashCode()}"
            if (metadata.availableVideoFormats.any { it.formatId == id } || derived.any { it.formatId == id }) return
            derived += FormatOption(
                formatId = id,
                resolutionLabel = QualitySelector.label(w, h),
                width = w,
                height = h,
                fps = source.fps,
                ext = "mp4",
                approximateSize = "",
                sizeBytes = null,
                isVideoOnly = source.isVideoOnly,
                isAudioOnly = false,
                note = "FFmpeg 本地转码",
                vcodec = codec,
                acodec = source.acodec,
                dynamicRange = source.dynamicRange,
                sourceUrl = source.sourceUrl,
                sourceHeaders = source.sourceHeaders,
                sourceDurationMs = source.sourceDurationMs,
                dimensionsVerified = true,
                localTranscodeWidth = w,
                localTranscodeHeight = h,
                localTranscodeCodec = codec
            )
        }

        // 1. 4K 原画存在但缺少 HEVC / AVC 压缩版时，补充 4K 本地压制选项
        if (highestShort >= 2160) {
            pickSourceFor(2160)?.let { src4k ->
                if (!hasRealVariant(2160, "hevc")) addDerived(src4k, 2160, "hevc", keepSourceSize = true)
                if (!hasRealVariant(2160, "h264")) addDerived(src4k, 2160, "h264", keepSourceSize = true)
            }
        }

        // 2. 源分辨率高于 1440p 但缺少 2K (1440p) 直链时，补齐 1440p HEVC 与 AVC
        if (highestShort > 1440 && !hasAnyRealTier(1440)) {
            pickSourceFor(1440)?.let { src ->
                addDerived(src, 1440, "hevc")
                addDerived(src, 1440, "h264")
            }
        }

        // 3. 1080p 档位缺少 HEVC 时，基于 1080p（或更高）真实源提供 HEVC 压缩选项
        if (highestShort >= 1080 && !hasRealVariant(1080, "hevc")) {
            pickSourceFor(1080)?.let { src1080 ->
                addDerived(src1080, 1080, "hevc", keepSourceSize = min(src1080.width, src1080.height) == 1080)
            }
        }

        // 4. 缺少 480p 低体积档位时，基于最小可用高清源补充 480p AVC
        if (highestShort >= 720 && !hasAnyRealTier(480)) {
            pickSourceFor(540)?.let { srcLow ->
                addDerived(srcLow, 480, "h264")
            }
        }

        if (derived.isEmpty()) return metadata
        val combined = QualitySelector.sorted(metadata.availableVideoFormats + derived)
            .distinctBy { listOf(it.formatId, it.width, it.height, it.vcodec, it.isLocalTranscode) }
        return metadata.copy(availableVideoFormats = combined)
    }
}
