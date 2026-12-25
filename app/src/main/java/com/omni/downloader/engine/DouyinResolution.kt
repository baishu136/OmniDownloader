package com.omni.downloader.engine

import com.omni.downloader.data.model.VideoMetadata
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** One monotonic deadline follows the request through redirects, queueing and enhancement. */
internal class DouyinResolutionBudget(
    val deadlineNanos: Long = System.nanoTime() + TOTAL_MILLIS * 1_000_000,
    private val clock: () -> Long = System::nanoTime
) {
    fun remainingMillis() = ((deadlineNanos - clock()) / 1_000_000).coerceAtLeast(0)
    companion object {
        const val TOTAL_MILLIS = 24_000L
        const val NATIVE_MILLIS = 3_500L
        const val DETAIL_MILLIS = 500L
        const val PROBE_MILLIS = 1_500L
    }
}

/** Platform-independent orchestration; partial results survive our deadline, never user cancellation. */
internal object DouyinResolution {
    fun redirectTarget(result: LinkNormalizer.RedirectResult): String {
        val target = when (result) {
            is LinkNormalizer.RedirectResult.Content -> result.url
            is LinkNormalizer.RedirectResult.LoginRequired -> result.contentUrl
                ?: error("[AUTH_REQUIRED] 抖音分享页要求登录，请完成后重试")
            is LinkNormalizer.RedirectResult.ChallengeRequired -> result.contentUrl
                ?: error("[CHALLENGE_REQUIRED] 抖音分享页要求验证，请完成后重试")
            is LinkNormalizer.RedirectResult.Unavailable -> when (result.statusCode) {
                404, 410 -> error("[CONTENT_UNAVAILABLE] 抖音分享链接已不可用")
                429 -> error("[RATE_LIMITED] 抖音分享链接请求过于频繁，请稍后重试")
                200 -> error("[CHALLENGE_REQUIRED] 抖音短链未返回跳转目标（HTTP 200），请更新会话或稍后重试")
                else -> error("[NETWORK_ERROR] 抖音分享链接未能在时间预算内展开（HTTP ${result.statusCode ?: "超时"}），请检查网络后重试")
            }
        }
        check(LinkNormalizer.platformOf(target) == LinkNormalizer.PLATFORM_DOUYIN) { "[MEDIA_ID_MISMATCH] 分享链接跳转到了其他平台" }
        check(LinkNormalizer.contentId(target, LinkNormalizer.PLATFORM_DOUYIN) != null) {
            val diag = runCatching {
                val u = java.net.URI(target)
                "${u.host.orEmpty()}${u.path.orEmpty().take(48)}"
            }.getOrDefault("")
            "[MEDIA_UNCONFIRMED] 抖音分享链接尚未返回目标作品地址（终点：$diag），请粘贴完整作品页链接后重试"
        }
        return LinkNormalizer.normalize(target).contentUrl
    }

    private fun hasDirectSharePlayUrl(metadata: VideoMetadata?): Boolean =
        metadata?.availableVideoFormats?.any {
            it.sourceUrl.contains("aweme.snssdk.com/aweme/v1/play/") && it.sourceUrl.contains("video_id=")
        } == true

    suspend fun resolve(
        url: String,
        budget: DouyinResolutionBudget,
        gate: Mutex,
        native: suspend () -> Result<VideoMetadata>,
        capture: suspend (suspend (VideoMetadata) -> Unit) -> DouyinPageResult?,
        confirm: suspend (VideoMetadata, Long) -> VideoMetadata,
        validate: () -> Unit = {},
        onPhase: (String) -> Unit = {},
        onPreview: suspend (VideoMetadata) -> Unit = {},
        enrich: suspend (VideoMetadata) -> VideoMetadata? = { null }
    ): Result<VideoMetadata> {
        var metadata: VideoMetadata? = null
        var nativeError: Throwable? = null
        var status = DouyinPageStatus.UNAVAILABLE
        var checkedPage = false
        var probeTimedOut = false
        suspend fun accept(candidate: VideoMetadata) {
            currentCoroutineContext().ensureActive(); validate()
            check(candidate.mediaId == LinkNormalizer.contentId(url, LinkNormalizer.PLATFORM_DOUYIN) &&
                candidate.siteName == LinkNormalizer.PLATFORM_DOUYIN) { "[MEDIA_ID_MISMATCH] 解析结果不属于目标作品" }
            metadata = DouyinQualityPolicy.merge(metadata, candidate)
        }
        val finished = withTimeoutOrNull(budget.remainingMillis()) {
            gate.withLock {
                validate()
                onPhase("正在读取视频信息…")
                val first = withTimeoutOrNull(minOf(DouyinResolutionBudget.NATIVE_MILLIS, budget.remainingMillis())) { native() }
                nativeError = first?.exceptionOrNull()
                if (nativeError is CancellationException) throw nativeError as CancellationException
                first?.getOrNull()?.let { accept(it) }
                if (metadata == null && MediaErrors.codeOf(nativeError ?: Exception()) in setOf(
                        MediaErrorCode.NO_MEDIA, MediaErrorCode.MEDIA_ID_MISMATCH,
                        MediaErrorCode.CONTENT_UNAVAILABLE, MediaErrorCode.RATE_LIMITED)) return@withLock

                // 若原生分享页已拿到 aweme/v1/play/ video_id，跳过必然受 ARM 平台校验返空的 16s 桌面 WebView，
                // 直接进入并发多档直探实现 1–2 秒极速出流；仅原生页未返回可播源时才启用 WebView 兜底。
                val useDirectShareFastPath = hasDirectSharePlayUrl(metadata)
                if (!useDirectShareFastPath && DouyinQualityPolicy.needsPage(metadata)) {
                    checkedPage = true
                    onPhase("正在读取视频信息…")
                    val page = try { capture { accept(it) } }
                    catch (cancelled: CancellationException) { throw cancelled }
                    catch (_: Exception) { DouyinPageResult(DouyinPageStatus.UNAVAILABLE) }
                    if (page != null) {
                        status = page.status
                        if (page.status == DouyinPageStatus.SCOPE_CHANGED) throw CancellationException("解析会话已改变")
                        page.item?.let { accept(DouyinVideoParser.parseItem(it, url)) }
                    }
                }
                metadata?.let { current ->
                    val topFmt = current.availableVideoFormats.firstOrNull()
                    val needsProbe = useDirectShareFastPath || topFmt == null || topFmt.width <= 0 || topFmt.height <= 0 ||
                        minOf(topFmt.width, topFmt.height) <= 720 || DouyinQualityPolicy.needsPage(current)
                    if (needsProbe) {
                        onPhase("正在核对视频尺寸…")
                        val probeWindow = minOf(4_500L, budget.remainingMillis().coerceAtLeast(DouyinResolutionBudget.PROBE_MILLIS))
                        val measured = withTimeoutOrNull(probeWindow) {
                            confirm(current, probeWindow)
                        }
                        if (measured != null) metadata = measured
                        else probeTimedOut = true
                        currentCoroutineContext().ensureActive(); validate()
                    }
                }
            }
            true
        }
        val timedOut = finished == null
        currentCoroutineContext().ensureActive(); validate()
        val best = metadata ?: return Result.failure(nativeError?.takeIf {
            MediaErrors.codeOf(it) in setOf(MediaErrorCode.NO_MEDIA, MediaErrorCode.MEDIA_ID_MISMATCH,
                MediaErrorCode.CONTENT_UNAVAILABLE, MediaErrorCode.RATE_LIMITED)
        } ?: Exception(when (status) {
            DouyinPageStatus.CONTENT_UNAVAILABLE -> "[CONTENT_UNAVAILABLE] 该抖音作品不可访问或已下架"
            DouyinPageStatus.AUTH_REQUIRED -> "[AUTH_REQUIRED] 平台要求登录，请在账号设置中更新会话后重试"
            DouyinPageStatus.CHALLENGE_REQUIRED -> "[CHALLENGE_REQUIRED] 平台要求验证，请更新会话或稍后重试"
            else -> "[BROWSER_ASSIST_REQUIRED] 自动探测未取得目标视频，请检查会话状态后重试"
        }))
        val fastPathComplete = hasDirectSharePlayUrl(best) && !probeTimedOut &&
            best.availableVideoFormats.any { it.dimensionsVerified && it.width > 0 && it.height > 0 }
        val warning = when {
            timedOut || status == DouyinPageStatus.TIMEOUT -> "高清补全未完成，已保留当前可用源；可稍后重试。"
            status in setOf(DouyinPageStatus.AUTH_REQUIRED, DouyinPageStatus.CHALLENGE_REQUIRED) ->
                "平台要求登录或验证，已保留当前可用源；更高画质尚未确认。"
            !fastPathComplete && DouyinQualityPolicy.needsPage(best) -> "已保留当前可用源；更高画质尚未确认，可稍后重试。"
            probeTimedOut -> "尺寸核对未完成，已保留平台提供的视频源。"
            else -> ""
        }
        val top = best.availableVideoFormats.firstOrNull()
        val pageEvidence = "DOUYIN_PAGE_${if (timedOut) "TIMEOUT" else if (checkedPage) status.name else "NOT_NEEDED"}"
        SafeLog.i(
            "DouyinResolution",
            "resolved evidence=$pageEvidence formats=${best.availableVideoFormats.size} top=${top?.width ?: 0}x${top?.height ?: 0} ref=${best.referenceWidth}x${best.referenceHeight} probeTimedOut=$probeTimedOut"
        )
        return Result.success(best.copy(qualityWarning = warning,
            qualityEvidence = "本次最高规格：${top?.resolutionLabel.orEmpty()} · " +
                if (top?.dimensionsVerified == true) "尺寸已实测" else "平台标注，尺寸暂未实测",
            accessEvidence = best.accessEvidence + pageEvidence))
    }
}
