package com.omni.downloader.engine

import android.content.Context
import android.os.SystemClock
import com.omni.downloader.engine.SafeLog as Log
import com.omni.downloader.data.model.AudioFormat
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.TaskStatus
import com.omni.downloader.data.model.VideoMetadata
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit

object BilibiliDirectExtractor {

    private const val TAG = "BilibiliExtractor"
    private const val PC_USER_AGENT = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36"

    private val httpClient = OkHttpClient.Builder().proxySelector(NetworkProxy)
        .followRedirects(true)
        .followSslRedirects(true)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .build()

    internal val apiClient: OkHttpClient by lazy {
        httpClient.newBuilder()
            .followRedirects(false)
            .followSslRedirects(false)
            .build()
    }


    private val cookieMap = ConcurrentHashMap<String, String>()
    @Volatile private var cookiesFetchedAtMs: Long = 0L
    @Volatile private var cachedWbiKey: String = ""
    @Volatile private var wbiKeyFetchedAtMs: Long = 0L
    private const val GUEST_COOKIE_TTL_MS = 24L * 3600 * 1000
    private const val WBI_KEY_TTL_MS = 6L * 3600 * 1000

    @Volatile
    var customUserCookie: String = ""

    fun syncSession(context: Context) {
        val sessions = com.omni.downloader.data.repository.SessionRepository.getInstance(context)
        customUserCookie = if (!sessions.isCookieEnabled("哔哩哔哩")) "" else
            sessions.cookieHeader("哔哩哔哩").orEmpty().ifBlank {
                com.omni.downloader.data.repository.SettingsRepository.getInstance(context).bilibiliCookie.value
            }
    }

    /** 禁用或移除 B 站 Cookie 时立即清空内存凭证与 WBI 缓存，防止继续沿用旧会话。 */
    fun invalidateSessionState(clearDeviceCookies: Boolean = false) {
        customUserCookie = ""
        cachedWbiKey = ""
        wbiKeyFetchedAtMs = 0L
        if (clearDeviceCookies) {
            cookieMap.clear()
            cookiesFetchedAtMs = 0L
        }
    }

    private data class Account(val id: String = "", val name: String = "", val verified: Boolean = false, val checkedAt: Long = System.currentTimeMillis())
    private suspend fun verifyAccount(context: Context): Account {
        val header = getCookieHeader()
        if (!header.contains("SESSDATA=")) {
            val guest = Account()
            com.omni.downloader.data.repository.SessionRepository.getInstance(context)
                .recordAccountValidation("哔哩哔哩", guest.id, guest.name, guest.verified)
            return guest
        }
        val fetched = runCatching {
            BiliHttp.read(httpClient, Request.Builder().url("https://api.bilibili.com/x/web-interface/nav")
                .header("User-Agent", PC_USER_AGENT).header("Referer", "https://www.bilibili.com/")
                .header("Cookie", header).build()) { response ->
                val json = JSONObject(response.body?.string().orEmpty())
                val data = json.optJSONObject("data")
                if (json.optInt("code", -1) == 0 && data?.optBoolean("isLogin") == true && data.optLong("mid") > 0)
                    Account(data.optString("mid"), data.optString("uname"), true) else Account()
            }
        }
        val account = fetched.getOrElse {
            if (it is kotlinx.coroutines.CancellationException) throw it
            // 网络波动不覆写已有的验证状态
            return Account()
        }
        com.omni.downloader.data.repository.SessionRepository.getInstance(context)
            .recordAccountValidation("哔哩哔哩", account.id, account.name, account.verified)
        return account
    }

    private fun exclusive(data: JSONObject): Boolean? {
        if (data.has("is_upower_exclusive")) return data.optBoolean("is_upower_exclusive") || data.optInt("is_upower_exclusive") == 1
        return data.optJSONObject("rights")?.let { if (it.has("is_upower_exclusive")) it.optInt("is_upower_exclusive") == 1 else null }
    }

    /**
     * 获取基础设备标识（优先官方 finger/spi 接口取 buvid3/buvid4，失败回退首页 Set-Cookie），24h TTL 缓存
     */
    private suspend fun ensureCookies(forceRefresh: Boolean = false) {
        val now = System.currentTimeMillis()
        if (!forceRefresh && cookieMap.containsKey("buvid3") && (now - cookiesFetchedAtMs) < GUEST_COOKIE_TTL_MS) return
        val collected = linkedMapOf<String, String>()
        try {
            val spiReq = Request.Builder()
                .url("https://api.bilibili.com/x/frontend/finger/spi")
                .header("User-Agent", PC_USER_AGENT)
                .header("Referer", "https://www.bilibili.com/")
                .header("Origin", "https://www.bilibili.com")
                .build()
            BiliHttp.read(httpClient, spiReq) { response ->
                if (response.isSuccessful) {
                    val data = JSONObject(response.body?.string().orEmpty()).optJSONObject("data")
                    data?.optString("b_3")?.takeIf { it.isNotBlank() }?.let { collected["buvid3"] = it }
                    data?.optString("b_4")?.takeIf { it.isNotBlank() }?.let { collected["buvid4"] = it }
                }
            }
        } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
        catch (e: Exception) {
            Log.w(TAG, "初始化 B 站 finger/spi 提示: ${e.message}")
        }
        if (!collected.containsKey("buvid3")) {
            try {
                val req = Request.Builder()
                    .url("https://www.bilibili.com")
                    .header("User-Agent", PC_USER_AGENT)
                    .build()
                val headers = BiliHttp.read(httpClient, req) { it.headers("Set-Cookie") }
                for (header in headers) {
                    val parts = header.split(";")
                    if (parts.isNotEmpty()) {
                        val kv = parts[0].split("=", limit = 2)
                        if (kv.size == 2 && kv[0].trim() in setOf("buvid3", "buvid4", "b_nut")) {
                            collected[kv[0].trim()] = kv[1].trim()
                        }
                    }
                }
            } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
            catch (e: Exception) {
                Log.w(TAG, "获取 B 站初始 Cookie 忽略: ${e.message}")
            }
        }
        if (collected.isNotEmpty()) {
            cookieMap.putAll(collected)
            cookiesFetchedAtMs = System.currentTimeMillis()
            Log.d(TAG, "已刷新 B 站设备标识: ${cookieMap.keys}")
        }
    }

    /** Use the same session as video requests, including the platform cookie switch. */
    internal suspend fun buildDynamicCookieHeader(context: Context): String {
        ensureCookies()
        syncSession(context)
        val sessions = com.omni.downloader.data.repository.SessionRepository.getInstance(context)
        val merged = linkedMapOf<String, String>()
        merged.putAll(cookieMap)
        if (sessions.isCookieEnabled(LinkNormalizer.PLATFORM_BILIBILI)) {
            mergeUserCookies(merged)
            val customHeader = com.omni.downloader.data.repository.CustomCookieRepository.getInstance(context)
                .cookieHeaderForUrl("https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/space").orEmpty()
            if (customHeader.isNotBlank()) {
                customHeader.split(";").forEach { part ->
                    val kv = part.split("=", limit = 2)
                    val k = kv[0].trim()
                    if (kv.size == 2 && k.isNotEmpty() && kv[1].trim().isNotEmpty() && !merged.containsKey(k)) {
                        merged[k] = kv[1].trim()
                    }
                }
            }
        }
        return merged.entries.joinToString("; ") { "${it.key}=${it.value}" }
    }

    internal suspend fun fetchWbiKey(cookieHeader: String, forceRefresh: Boolean = false): String? {
        val now = System.currentTimeMillis()
        if (!forceRefresh && cachedWbiKey.isNotBlank() && (now - wbiKeyFetchedAtMs) < WBI_KEY_TTL_MS) return cachedWbiKey
        val navReq = Request.Builder()
            .url("https://api.bilibili.com/x/web-interface/nav")
            .header("User-Agent", PC_USER_AGENT)
            .header("Referer", "https://www.bilibili.com/")
            .apply { if (cookieHeader.isNotBlank()) header("Cookie", cookieHeader) }
            .build()
        val images = runCatching {
            BiliHttp.read(apiClient, navReq) { response ->
                if (!response.isSuccessful) null
                else JSONObject(response.body?.string().orEmpty()).optJSONObject("data")?.optJSONObject("wbi_img")
            }
        }.getOrNull() ?: return null
        return runCatching {
            WbiSigner.key(images.optString("img_url"), images.optString("sub_url")).also {
                cachedWbiKey = it
                wbiKeyFetchedAtMs = System.currentTimeMillis()
            }
        }.getOrNull()
    }

    private suspend fun getCookieHeader(): String {
        ensureCookies()
        val merged = linkedMapOf<String, String>()
        merged.putAll(cookieMap)
        mergeUserCookies(merged)
        return merged.entries.joinToString("; ") { "${it.key}=${it.value}" }
    }

    private fun mergeUserCookies(merged: MutableMap<String, String>) {
        val user = customUserCookie.trim()
        if (user.isNotEmpty()) {
            if (!user.contains("=") && !user.contains(";")) {
                merged["SESSDATA"] = user
            } else {
                user.split(";").forEach { part ->
                    val kv = part.split("=", limit = 2)
                    if (kv.size == 2 && kv[0].trim().isNotEmpty() && kv[1].trim().isNotEmpty()) {
                        merged[kv[0].trim()] = kv[1].trim()
                    }
                }
            }
        }
    }

    /**
     * 判断是否是 Bilibili 链接并尝试提取 BV 号
     */
    fun extractBvid(url: String): String? = LinkNormalizer.biliArchiveId(url)

    fun extractAuid(url: String): String? = LinkNormalizer.biliAudioId(url)

    private fun parseAudioBpsKbps(rawBps: String, qtype: Int): Double {
        val m = Regex("""([0-9]+(?:\.[0-9]+)?)\s*([kKmM])?""").find(rawBps.trim())
        if (m != null) {
            val value = m.groupValues[1].toDoubleOrNull() ?: 0.0
            val unit = m.groupValues[2].lowercase(Locale.ROOT)
            if (value > 0.0) return if (unit == "m") value * 1000.0 else value
        }
        return when (qtype) {
            3 -> 900.0
            2 -> 320.0
            1 -> 192.0
            else -> 128.0
        }
    }

    private fun inferAudioExtAndCodec(cdnUrl: String, qtype: Int): Pair<String, String> {
        val path = runCatching { java.net.URI(cdnUrl).path.lowercase(Locale.ROOT) }.getOrDefault("")
        return when {
            path.endsWith(".flac") || qtype == 3 -> "flac" to "flac"
            path.endsWith(".mp3") -> "mp3" to "mp3"
            else -> "m4a" to "mp4a.40.2"
        }
    }

    private suspend fun fetchAudioJson(url: String, auid: String, cookieHeader: String): JSONObject {
        val req = Request.Builder()
            .url(url)
            .header("User-Agent", PC_USER_AGENT)
            .header("Referer", "https://www.bilibili.com/audio/au$auid")
            .header("Origin", "https://www.bilibili.com")
            .apply { if (cookieHeader.isNotBlank()) header("Cookie", cookieHeader) }
            .build()
        return BiliHttp.read(httpClient, req) { response ->
            val raw = response.body?.string().orEmpty()
            JSONObject(raw.ifBlank { "{}" })
        }
    }

    private suspend fun fetchAudioPlay(auid: String, quality: Int, mid: String, cookieHeader: String): JSONObject {
        val primary = fetchAudioJson(
            "https://api.bilibili.com/audio/music-service-c/url?songid=$auid&quality=$quality&privilege=2&mid=${mid.ifBlank { "0" }}&platform=web",
            auid, cookieHeader
        )
        if (primary.optInt("code", -1) == 0 && (primary.optJSONObject("data")?.optJSONArray("cdns")?.length() ?: 0) > 0) {
            return primary
        }
        val fallback = fetchAudioJson(
            "https://www.bilibili.com/audio/music-service-c/web/url?sid=$auid&privilege=2&quality=$quality",
            auid, cookieHeader
        )
        return if (fallback.optInt("code", -1) == 0 && (fallback.optJSONObject("data")?.optJSONArray("cdns")?.length() ?: 0) > 0) {
            fallback
        } else primary
    }

    private fun extractCdnList(playData: JSONObject?): List<String> {
        val arr = playData?.optJSONArray("cdns") ?: return emptyList()
        return (0 until arr.length()).mapNotNull { arr.optString(it).takeIf { u -> u.startsWith("http") } }
    }

    private suspend fun extractAudio(context: Context, auid: String): Result<VideoMetadata> {
        ensureCookies()
        val cookieHeader = getCookieHeader()
        val infoJson = fetchAudioJson(
            "https://www.bilibili.com/audio/music-service-c/web/song/info?sid=$auid",
            auid, cookieHeader
        )
        if (infoJson.optInt("code", -1) != 0) {
            val code = infoJson.optInt("code", -1)
            val tag = when (code) {
                -101 -> "AUTH_REQUIRED"
                -352, -412 -> "CHALLENGE_REQUIRED"
                -403 -> "ACCESS_DENIED"
                -404 -> "CONTENT_UNAVAILABLE"
                else -> "EXTRACTOR_CHANGED"
            }
            return Result.failure(Exception("[$tag] B站音频信息接口反馈: ${infoJson.optString("message", "解析失败")}"))
        }
        val data = infoJson.optJSONObject("data")
            ?: return Result.failure(Exception("[MEDIA_UNCONFIRMED] 未取得 B站音频元数据"))
        val returnedId = data.optString("id")
        if (returnedId.isNotBlank() && returnedId != auid) {
            return Result.failure(Exception("[MEDIA_ID_MISMATCH] 平台未返回目标音频作品"))
        }
        val account = verifyAccount(context)
        val playJson = fetchAudioPlay(auid, 3, account.id, cookieHeader)
        if (playJson.optInt("code", -1) != 0) {
            val code = playJson.optInt("code", -1)
            val tag = when (code) {
                -101 -> "AUTH_REQUIRED"
                -403 -> "ACCESS_DENIED"
                -404 -> "CONTENT_UNAVAILABLE"
                else -> "EXTRACTOR_CHANGED"
            }
            return Result.failure(Exception("[$tag] B站音频播放接口反馈: ${playJson.optString("message", "获取失败")}"))
        }
        val playData = playJson.optJSONObject("data")
        val cdns = extractCdnList(playData)
        if (cdns.isEmpty()) {
            return Result.failure(Exception("[ACCESS_DENIED] 当前账号未获取到该音频的播放地址，可能需要大会员或付费权益"))
        }
        val durationSec = data.optInt("duration", 0).coerceAtLeast(0)
        val returnedType = playData?.optInt("type", 2) ?: 2
        val (actualExt, actualCodec) = inferAudioExtAndCodec(cdns.first(), returnedType)
        val qualitiesArr = playData?.optJSONArray("qualities")
        val audioFormats = mutableListOf<FormatOption>()
        if (qualitiesArr != null && qualitiesArr.length() > 0) {
            val rows = (0 until qualitiesArr.length()).mapNotNull { qualitiesArr.optJSONObject(it) }
                .sortedByDescending { it.optInt("type", 0) }
            for (q in rows) {
                val qtype = q.optInt("type", 0)
                if (qtype > returnedType && !account.verified) continue
                val kbps = parseAudioBpsKbps(q.optString("bps"), qtype)
                val ext = if (qtype == 3) "flac" else actualExt
                val codec = if (qtype == 3) "flac" else actualCodec
                val estBytes = if (durationSec > 0 && kbps > 0) (kbps * 1000.0 / 8.0 * durationSec).toLong() else null
                val desc = q.optString("desc").ifBlank { "音质 $qtype" }
                audioFormats.add(
                    FormatOption(
                        formatId = "au-q$qtype",
                        resolutionLabel = if (kbps > 0) "$desc (${kbps.toInt()}kbps)" else desc,
                        ext = ext,
                        isAudioOnly = true,
                        acodec = codec,
                        videoBitrateKbps = kbps,
                        sizeBytes = estBytes,
                        approximateSize = estBytes?.let { "约 ${formatBytes(it)}" } ?: "",
                        note = q.optString("tag").ifBlank { "B站音乐" }
                    )
                )
            }
        }
        if (audioFormats.isEmpty()) {
            val kbps = parseAudioBpsKbps("", returnedType)
            val estBytes = if (durationSec > 0 && kbps > 0) (kbps * 1000.0 / 8.0 * durationSec).toLong() else null
            audioFormats.add(
                FormatOption(
                    formatId = "au-q$returnedType",
                    resolutionLabel = "B站音频 (${kbps.toInt()}kbps)",
                    ext = actualExt,
                    isAudioOnly = true,
                    acodec = actualCodec,
                    videoBitrateKbps = kbps,
                    sizeBytes = estBytes,
                    approximateSize = estBytes?.let { "约 ${formatBytes(it)}" } ?: "",
                    note = "B站音乐"
                )
            )
        }
        val title = data.optString("title").ifBlank { playData?.optString("title").orEmpty() }.ifBlank { "au$auid" }
        val author = data.optString("author").ifBlank { data.optString("uname") }.ifBlank { "B站音乐人" }
        val rawCover = data.optString("cover").ifBlank { playData?.optString("cover").orEmpty() }
        val cover = when {
            rawCover.startsWith("//") -> "https:$rawCover"
            rawCover.startsWith("http://") -> "https://${rawCover.removePrefix("http://")}"
            else -> rawCover
        }
        return Result.success(
            VideoMetadata(
                url = "https://www.bilibili.com/audio/au$auid",
                mediaId = "au$auid",
                expectedDurationMs = durationSec * 1000L,
                accessState = "FULL",
                accountId = account.id,
                accountName = account.name,
                accountVerifiedAt = account.checkedAt,
                exclusiveType = "REGULAR",
                accessEvidence = listOf("accountVerified=${account.verified}", "audioApi=music-service-c", "returnedType=$returnedType"),
                title = title,
                author = author,
                durationText = formatDuration(durationSec),
                thumbnailUrl = cover,
                siteName = "哔哩哔哩",
                availableVideoFormats = emptyList(),
                availableAudioFormats = audioFormats,
                multiMediaList = emptyList()
            )
        )
    }

    private suspend fun downloadAudio(
        context: Context,
        auid: String,
        task: DownloadTask,
        stagingDir: File,
        publicDir: File,
        onProgressUpdate: (progress: Float, speed: String, eta: String, status: TaskStatus) -> Unit
    ): Result<String> {
        ensureCookies()
        val cookieHeader = getCookieHeader()
        val account = verifyAccount(context)
        val fid = task.selectedVideoFormatId.ifBlank { task.selectedResolution }.trim()
        val wantQ = Regex("""au-q([0-3])""").matchEntire(fid)?.groupValues?.get(1)?.toIntOrNull() ?: 3
        if (task.mediaId.isNotBlank() && task.mediaId != "au$auid") {
            return Result.failure(Exception("[MEDIA_ID_MISMATCH] 音频作品身份已改变"))
        }
        onProgressUpdate(0f, "", "正在获取 B站音频直链...", TaskStatus.DOWNLOADING)
        val playJson = fetchAudioPlay(auid, wantQ, account.id, cookieHeader)
        if (playJson.optInt("code", -1) != 0) {
            return Result.failure(Exception("[ACCESS_DENIED] B站音频播放接口反馈: ${playJson.optString("message", "获取失败")}"))
        }
        val playData = playJson.optJSONObject("data")
        val cdns = extractCdnList(playData)
        if (cdns.isEmpty()) {
            return Result.failure(Exception("[ACCESS_DENIED] 当前账号未获取到该音频的播放地址，可能需要大会员或付费权益"))
        }
        val returnedType = playData?.optInt("type", wantQ) ?: wantQ
        val (srcExt, _) = inferAudioExtAndCodec(cdns.first(), returnedType)
        val targetExt = if (task.downloadType == DownloadType.AUDIO_ONLY) task.audioFormat.ext else srcExt
        val cleanTitle = sanitizeFileName(task.title.ifBlank { "au$auid" })
        val tempAudio = File(stagingDir, "bili_au_${task.id}_raw.$srcExt")
        downloadStreamToFile(
            url = cdns.first(),
            backups = cdns.drop(1),
            bvid = "au$auid",
            dest = tempAudio,
            startProgress = 0f,
            progressWeight = 90f,
            stepTitle = "下载音频数据",
            onProgressUpdate = onProgressUpdate,
            referer = "https://www.bilibili.com/audio/au$auid"
        )
        val actualStaging = if (srcExt.equals(targetExt, ignoreCase = true)) {
            tempAudio
        } else {
            val converted = File(stagingDir, "bili_au_${task.id}_final.$targetExt")
            onProgressUpdate(92f, "", "正在导出 ${targetExt.uppercase(Locale.ROOT)}...", TaskStatus.PROCESSING)
            FFmpegExecutor.extractAudio(context, tempAudio, converted, targetExt).getOrThrow()
            tempAudio.delete()
            converted
        }
        val finalPublicFile = publishToPublicDir(
            context = context,
            source = actualStaging,
            publicDir = publicDir,
            primaryName = "$cleanTitle.$targetExt",
            fallbackName = "bili_au_${auid}_${System.currentTimeMillis()}.$targetExt",
            subdir = task.outputSubdir
        )
        actualStaging.delete()
        onProgressUpdate(100f, "", "", TaskStatus.COMPLETED)
        return Result.success(finalPublicFile.absolutePath)
    }

    private fun requestedPage(url: String, count: Int): Int =
        LinkNormalizer.biliPage(url)?.takeIf { it <= count.coerceAtLeast(1) }
            ?: error("[CONTENT_UNAVAILABLE] 指定的分P不存在")

    /**
     * 原生秒级直接解析 B 站视频元数据与清晰度列表
     */
    suspend fun extract(context: Context, rawUrl: String): Result<VideoMetadata> = withContext(Dispatchers.IO) {
        try {
            syncSession(context)
            var resolvedUrl = UrlSniffer.sanitizeAndResolveUrl(rawUrl)
            var inputAuid = extractAuid(resolvedUrl)
            var inputBvid = if (inputAuid == null) extractBvid(resolvedUrl) else null

            // 若仍包含 b23.tv 且未提取出目标 ID，进行直连页面重定向探测
            if (inputAuid == null && inputBvid == null && resolvedUrl.contains("b23.tv")) {
                try {
                    val req = Request.Builder()
                        .url(resolvedUrl)
                        .header("User-Agent", PC_USER_AGENT)
                        .build()
                    val finalUrl = BiliHttp.read(httpClient, req) { it.request.url.toString() }
                    inputAuid = extractAuid(finalUrl)
                    inputBvid = if (inputAuid == null) extractBvid(finalUrl) else null
                    if (inputAuid != null || inputBvid != null) {
                        resolvedUrl = finalUrl
                    }
                } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
                catch (ignored: Exception) {
                }
            }

            if (inputAuid != null) {
                return@withContext extractAudio(context, inputAuid)
            }

            if (inputBvid == null) {
                return@withContext Result.failure(IllegalArgumentException("未能识别到 B 站视频或音频 ID (BV/av/au)，请确认链接是否有效"))
            }

            ensureCookies()

            // 1. 获取视频元数据（含 HTTP 412 刷新 buvid 与 -352/-412 WBI view 降级）
            val viewJson = fetchViewInfo(inputBvid)

            if (viewJson.optInt("code", -1) != 0) {
                val msg = viewJson.optString("message", "获取视频信息失败")
                val code = viewJson.optInt("code", -1)
                val tag = when (code) {
                    -101 -> "AUTH_REQUIRED"
                    -352, -412 -> "CHALLENGE_REQUIRED"
                    -403 -> "ACCESS_DENIED"
                    -404, 62002 -> "CONTENT_UNAVAILABLE"
                    else -> "EXTRACTOR_CHANGED"
                }
                return@withContext Result.failure(Exception("[$tag] B站接口反馈: $msg"))
            }

            val data = viewJson.getJSONObject("data")
            val bvid = data.optString("bvid").ifBlank { requireNotNull(inputBvid) }
            val account = verifyAccount(context)
            val exclusive = exclusive(data)
            if (exclusive == true && !account.verified) error("[AUTH_REQUIRED] 该内容为充电专属，请验证拥有对应权益的账号")
            val title = data.optString("title", "B站视频")
            val pic = data.optString("pic", "")
            val duration = data.optInt("duration", 0)
            val owner = data.optJSONObject("owner")?.optString("name", "B站UP主") ?: "B站UP主"
            val sourcePages = data.optJSONArray("pages")
            val sourcePageCount = sourcePages?.length() ?: 0
            val requestedPage = requestedPage(resolvedUrl, sourcePageCount)
            val cid = if (sourcePageCount > 0) sourcePages?.optJSONObject(requestedPage - 1)?.optLong("cid") ?: 0L
                else data.optLong("cid", 0)
            check(cid > 0) { "[MEDIA_UNCONFIRMED] 未取得分P编号" }

            // 2. 获取清晰度格式 (qn=120, fnval=4048 支持 4K/1080P/HDR 等全清晰度流)
            val playApiUrl = "https://api.bilibili.com/x/player/playurl?bvid=$bvid&cid=$cid&qn=120&fnval=4048&fnver=0&fourk=1"
            val playJson = expandPlayInfo(fetchPlayInfo(playApiUrl), playApiUrl)
            validatePlayback(playJson)

            val videoFormats = mutableListOf<FormatOption>()
            val audioFormats = mutableListOf<FormatOption>()

            val partDuration = sourcePages?.optJSONObject(requestedPage - 1)?.optInt("duration") ?: duration
            val expectedPartMs = partDuration.toLong() * 1000
            val returnedMs = playJson.optJSONObject("data")?.optLong("timelength") ?: 0
            if (expectedPartMs > 0 && returnedMs > 0 && returnedMs + 2000 < expectedPartMs) error("[PREVIEW_ONLY] 平台返回时长短于目标分P，不能作为完整成品")
            val playData = playJson.optJSONObject("data")
            val dash = playData?.optJSONObject("dash")

            if (dash != null) {
                val videos = dash.optJSONArray("video")

                if (videos != null) {
                    for (i in 0 until videos.length()) {
                        val v = videos.getJSONObject(i)
                        val h = v.optInt("height", 0)
                        val id = v.optInt("id", 0)
                        val bandwidth = v.optLong("bandwidth", 0)
                        val codecs = v.optString("codecs", "")

                        if (h > 0) {
                            val label = QualitySelector.label(v.optInt("width"), h)
                            val estSize = estimatePartSize(bandwidth / 1000.0, expectedPartMs)

                            val codecNote = when {
                                codecs.startsWith("avc", ignoreCase = true) -> "AVC"
                                codecs.startsWith("hev", ignoreCase = true) -> "HEVC"
                                codecs.startsWith("av01", ignoreCase = true) -> "AV1"
                                else -> codecs
                            }

                            val dynamicRange = when (id) {
                                126 -> "Dolby Vision"
                                125 -> "HDR"
                                else -> ""
                            }
                            val qualityHint = when (id) {
                                126 -> "Dolby Vision"
                                125 -> "HDR"
                                112 -> "高码率"
                                else -> ""
                            }
                            val noteText = listOf(codecNote, qualityHint).filter { it.isNotBlank() }.joinToString(" · ")

                            videoFormats.add(
                                FormatOption(
                                    formatId = "bili_${id}_${v.optInt("codecid")}",
                                    resolutionLabel = label,
                                    width = v.optInt("width", 0),
                                    height = h,
                                    fps = kotlin.math.round(QualitySelector.frameRate(v.optString("frame_rate", "30"))).toInt(),
                                    vcodec = codecs, acodec = "none", isVideoOnly = true,
                                    dynamicRange = dynamicRange,
                                    videoBitrateKbps = if (bandwidth > 0) bandwidth / 1000.0 else 0.0,
                                    approximateSize = estSize,
                                    note = noteText
                                )
                            )
                        }
                    }
                }

                val audios = dash.optJSONArray("audio")
                if (audios != null && audios.length() > 0) {
                    audioFormats.add(
                        FormatOption(
                            formatId = "bili_audio_best",
                            resolutionLabel = "320 kbps 极高音质",
                            ext = "m4a",
                            isAudioOnly = true
                        )
                    )
                }
            }

            if (videoFormats.isEmpty()) error("[MEDIA_UNCONFIRMED] 当前账号未取得真实 DASH 格式，请检查登录和播放权益")
            val uniqueFormats = QualitySelector.sorted(videoFormats)
            videoFormats.clear(); videoFormats.addAll(uniqueFormats)

            // 3. 提取分P与合集列表
            val multiMediaList = mutableListOf<VideoMetadata>()
            val pagesJson = data.optJSONArray("pages")
            val ugcSeason = data.optJSONObject("ugc_season")

            if (pagesJson != null && pagesJson.length() > 1) {
                for (i in 0 until pagesJson.length()) {
                    val pageObj = pagesJson.optJSONObject(i) ?: continue
                    val pNum = pageObj.optInt("page", i + 1)
                    val partTitle = pageObj.optString("part", "第${pNum}P")
                    val pageDuration = pageObj.optInt("duration", 0)
                    val finalPic = BiliCoverPolicy.thumbnail(pic, pageObj.optString("first_frame", ""))

                    multiMediaList.add(
                        VideoMetadata(
                            url = "https://www.bilibili.com/video/$bvid?p=$pNum",
                            title = "$title - P$pNum $partTitle",
                            author = owner,
                            durationText = formatDuration(pageDuration),
                            mediaId = "$bvid:${pageObj.optLong("cid")}", expectedDurationMs = pageDuration.toLong() * 1000,
                            thumbnailUrl = finalPic,
                            siteName = "哔哩哔哩",
                            availableVideoFormats = videoFormats,
                            availableAudioFormats = audioFormats
                        )
                    )
                }
            } else if (ugcSeason != null) {
                val seasonTitle = ugcSeason.optString("title", "合集")
                val sections = ugcSeason.optJSONArray("sections")
                if (sections != null) {
                    for (s in 0 until sections.length()) {
                        val secObj = sections.optJSONObject(s) ?: continue
                        val episodes = secObj.optJSONArray("episodes") ?: continue
                        for (e in 0 until episodes.length()) {
                            val ep = episodes.optJSONObject(e) ?: continue
                            val epBvid = ep.optString("bvid", bvid)
                            val epCid = ep.optLong("cid", 0L).takeIf { it > 0L }
                                ?: ep.optJSONObject("page")?.optLong("cid", 0L)
                                ?: 0L
                            val epTitle = ep.optString("title", "分集")
                            val arcObj = ep.optJSONObject("arc")
                            val epDuration = arcObj?.optInt("duration", 0) ?: ep.optJSONObject("page")?.optInt("duration", 0) ?: 0
                            val epPic = arcObj?.optString("pic", pic) ?: pic
                            val finalPic = if (epPic.startsWith("//")) "https:$epPic" else epPic
                            multiMediaList.add(
                                VideoMetadata(
                                    url = "https://www.bilibili.com/video/$epBvid",
                                    title = "[$seasonTitle] $epTitle",
                                    author = owner,
                                    durationText = formatDuration(epDuration),
                                    mediaId = if (epCid > 0L) "$epBvid:$epCid" else epBvid,
                                    expectedDurationMs = epDuration.toLong() * 1000,
                                    thumbnailUrl = finalPic,
                                    siteName = "哔哩哔哩",
                                    availableVideoFormats = videoFormats,
                                    availableAudioFormats = audioFormats
                                )
                            )
                        }
                    }
                }
            }

            val finalVideoFormats = if (multiMediaList.isNotEmpty()) {
                val list = mutableListOf<FormatOption>()
                list.add(
                    FormatOption(
                        formatId = "bili_auto_best",
                        resolutionLabel = "自适应最高画质 (推荐)",
                        height = 99999,
                        note = "各集自动匹配最高清晰度",
                        isSynthetic = true
                    )
                )
                list.addAll(videoFormats)
                list
            } else {
                videoFormats
            }

            // A DASH response describes one part. Reuse estimates only for equal durations.
            val formatsByDuration = mutableMapOf<Long, List<FormatOption>>(expectedPartMs to finalVideoFormats)
            val updatedMultiMediaList = multiMediaList.map { episode ->
                val formats = formatsByDuration.getOrPut(episode.expectedDurationMs) {
                    finalVideoFormats.map { format ->
                        if (format.isSynthetic) format else format.copy(
                            approximateSize = estimatePartSize(format.videoBitrateKbps, episode.expectedDurationMs),
                            sizeBytes = null
                        )
                    }
                }
                episode.copy(availableVideoFormats = formats, accountId = account.id,
                    accountName = account.name, accountVerifiedAt = account.checkedAt)
            }

            val finalTitle = if (updatedMultiMediaList.size > 1) "$title (共${updatedMultiMediaList.size}集)" else title
            val meta = VideoMetadata(
                url = "https://www.bilibili.com/video/$bvid" +
                    (if (requestedPage > 1) "?p=$requestedPage" else ""),
                title = finalTitle,
                author = owner,
                durationText = formatDuration(partDuration),
                thumbnailUrl = if (pic.startsWith("//")) "https:$pic" else pic,
                siteName = "哔哩哔哩",
                availableVideoFormats = finalVideoFormats,
                availableAudioFormats = audioFormats,
                accessState = BiliAccessPolicy.state(exclusive, account.verified, videoFormats.isNotEmpty(), false, expectedPartMs, returnedMs),
                accountId = account.id, accountName = account.name, accountVerifiedAt = account.checkedAt,
                exclusiveType = if (exclusive == true) "UPOWER" else if (exclusive == false) "REGULAR" else "UNKNOWN",
                accessEvidence = listOf("accountVerified=${account.verified}", "exclusive=$exclusive", "playurl.code=0", "dash=true", "expectedMs=$expectedPartMs", "returnedMs=$returnedMs"),
                mediaId = "$bvid:$cid",
                expectedDurationMs = expectedPartMs,
                multiMediaList = updatedMultiMediaList
            )

            Log.d(TAG, "B站解析成功: $finalTitle, 分集数: ${multiMediaList.size}")
            Result.success(meta)
        } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
        catch (e: Exception) {
            Log.e(TAG, "B站解析异常", e)
            Result.failure(e)
        }
    }

    /**
     * B 站视频直连下载
     */
    suspend fun download(
        context: Context,
        task: DownloadTask,
        stagingDir: File,
        publicDir: File,
        onProgressUpdate: (progress: Float, speed: String, eta: String, status: TaskStatus) -> Unit
    ): Result<String> = withContext(Dispatchers.IO) {
        try {
            val auid = extractAuid(task.url)
            if (auid != null) {
                return@withContext downloadAudio(context, auid, task, stagingDir, publicDir, onProgressUpdate)
            }
            var bvid = extractBvid(task.url)
                ?: return@withContext Result.failure(Exception("无法解析 B 站视频或音频 ID"))

            onProgressUpdate(0f, "", "正在获取高清直链...", TaskStatus.DOWNLOADING)
            ensureCookies()

            // 1. 获取对应分P的 cid 与真实标题（支持 412 刷 buvid 与 WBI view 降级）
            val viewJson = fetchViewInfo(bvid)
            if (viewJson.optInt("code", -1) != 0) {
                return@withContext Result.failure(Exception("获取视频元数据失败: ${viewJson.optString("message")}"))
            }

            val dataObj = viewJson.getJSONObject("data")
            bvid = dataObj.optString("bvid").ifBlank { bvid }
            if (exclusive(dataObj) == true && !verifyAccount(context).verified) error("[AUTH_REQUIRED] 充电专属需要验证对应权益账号")
            var cid = dataObj.optLong("cid", 0)
            var realTitle = dataObj.optString("title", task.title)

            // 匹配分P
            val pages = dataObj.optJSONArray("pages")
            val pageNum = requestedPage(task.url, pages?.length() ?: 0)
            val selectedPart = pages?.optJSONObject(pageNum - 1)
            check((pages?.length() ?: 0) == 0 || selectedPart != null) { "[MEDIA_UNCONFIRMED] 未取得分P编号" }
            if (selectedPart != null) {
                cid = selectedPart.optLong("cid")
                val part = selectedPart.optString("part", "")
                if ((pages?.length() ?: 0) > 1) {
                    realTitle = if (part.isNotBlank()) "$realTitle - P$pageNum $part" else "$realTitle - P$pageNum"
                } else if (task.title.isNotBlank()) realTitle = task.title
            } else if (task.title.isNotBlank()) realTitle = task.title
            check(cid > 0) { "[MEDIA_UNCONFIRMED] 未取得分P编号" }
            val expectedPartMs = (selectedPart?.optLong("duration") ?: dataObj.optLong("duration")) * 1000
            if (task.mediaId.isNotBlank() && task.mediaId !in setOf("$bvid:$cid", "av${dataObj.optLong("aid")}:$cid")) error("[MEDIA_ID_MISMATCH] 目标分P发生变化")
            val reqHeight = task.qualitySelection.maxHeight.takeIf { it > 0 } ?: extractHeightFromResolution(task.selectedResolution)
            val durlQn = when {
                reqHeight >= 2160 -> 120
                reqHeight >= 1440 -> 120
                reqHeight >= 1080 -> 80
                reqHeight >= 720 -> 64
                reqHeight >= 480 -> 32
                reqHeight <= 0 -> 120
                else -> 80
            }

            // 2. 请求 DASH 流接口 (始终请求 qn=120&fourk=1 获取 4K/1080P60/1080P 等全量流)
            val playApiUrl = "https://api.bilibili.com/x/player/playurl?bvid=$bvid&cid=$cid&qn=120&fnval=4048&fnver=0&fourk=1"
            val playJson = expandPlayInfo(fetchPlayInfo(playApiUrl), playApiUrl)
            validatePlayback(playJson)
            val returnedMs = playJson.optJSONObject("data")?.optLong("timelength") ?: 0
            if (expectedPartMs > 0 && returnedMs > 0 && returnedMs + 2000 < expectedPartMs) error("[PREVIEW_ONLY] 返回时长短于目标分P，不能保存为完整视频")
            val dash = playJson.optJSONObject("data")?.optJSONObject("dash")

            stagingDir.mkdirs()
            publicDir.mkdirs()

            val cleanTitle = SafeFiles.resolveOutputBaseName(
                task.outputFileName,
                realTitle,
                fallback = "video_${System.currentTimeMillis()}",
                maxUtf8Bytes = 180
            )

            // 处理 VIDEO_WITH_AUDIO 完整音画下载
            if (task.downloadType == DownloadType.VIDEO_WITH_AUDIO) {
                var mergeSuccess = false
                val mergedFile = File(stagingDir, "bili_${task.id}_final.mp4")

                // 优先尝试 DASH 双流下载并 FFmpeg 毫秒混流
                if (dash != null) {
                    val audiosJson = dash.optJSONArray("audio")

                    val bestVideo = selectBestDashVideo(dash.optJSONArray("video"), reqHeight, task.selectedVideoFormatId, task.qualitySelection)
                    val bestVideoUrl = bestVideo?.url ?: ""
                    val bestVideoBackups = bestVideo?.backups ?: emptyList()
                    if (bestVideo != null) {
                        Log.d(TAG, "已选定 B站 视频流: height=${bestVideo.height}, qnId=${bestVideo.qnId}, isAvc=${bestVideo.isAvc}, bandwidth=${bestVideo.bandwidth}")
                    }

                    var bestAudioUrl = ""
                    var bestAudioBackups = listOf<String>()
                    var maxAudioBandwidth = -1L

                    if (audiosJson != null && audiosJson.length() > 0) {
                        for (i in 0 until audiosJson.length()) {
                            val a = audiosJson.getJSONObject(i)
                            val bw = a.optLong("bandwidth", 0)
                            if (bw > maxAudioBandwidth || bestAudioUrl.isEmpty()) {
                                maxAudioBandwidth = bw
                                bestAudioUrl = a.optString("baseUrl", a.optString("base_url", ""))
                                val backups = a.optJSONArray("backupUrl") ?: a.optJSONArray("backup_url")
                                bestAudioBackups = parseBackupUrls(backups)
                            }
                        }
                    }

                    if (bestVideoUrl.isNotEmpty()) {
                        val tempVideo = File(stagingDir, "bili_${task.id}_video.m4s")
                        val tempAudio = File(stagingDir, "bili_${task.id}_audio.m4s")

                        try {
                            downloadStreamToFile(
                                url = bestVideoUrl,
                                backups = bestVideoBackups,
                                bvid = bvid,
                                dest = tempVideo,
                                startProgress = 0f,
                                progressWeight = 80f,
                                stepTitle = "下载视频画面",
                                onProgressUpdate = onProgressUpdate
                            )

                            if (bestAudioUrl.isNotEmpty()) {
                                downloadStreamToFile(
                                    url = bestAudioUrl,
                                    backups = bestAudioBackups,
                                    bvid = bvid,
                                    dest = tempAudio,
                                    startProgress = 80f,
                                    progressWeight = 15f,
                                    stepTitle = "下载音频轨",
                                    onProgressUpdate = onProgressUpdate
                                )
                            }

                            onProgressUpdate(95f, "", "正在音画无损合成 (FFmpeg)...", TaskStatus.PROCESSING)
                            val mergeRes = if (tempAudio.exists() && tempAudio.length() > 0) {
                                FFmpegExecutor.mergeVideoAndAudio(context, tempVideo, tempAudio, mergedFile)
                            } else if (!task.requireAudio) {
                                FFmpegExecutor.stripAudio(context, tempVideo, mergedFile)
                            } else {
                                error("[POSTPROCESS_FAILED] 目标音轨缺失，不能将无声视频作为音画成品")
                            }

                            if (mergeRes.isSuccess && mergedFile.exists() && mergedFile.length() > 1024) {
                                mergeSuccess = true
                            } else {
                                Log.w(TAG, "FFmpeg 混流未通过，将启用 DURL 渐进式备选直链: ${mergeRes.exceptionOrNull()?.message}")
                            }
                        } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
                        catch (e: Exception) {
                            Log.w(TAG, "DASH 下载或合成异常: ${e.message}")
                        } finally {
                            tempVideo.delete()
                            tempAudio.delete()
                        }
                    }
                }

                // 若 DASH 不可用或合成失败，自动启用 DURL 渐进式一体化 MP4 直连（免合并，100% 成功）
                if (!mergeSuccess) {
                    if (task.selectedVideoFormatId.startsWith("bili_") && !task.qualitySelection.allowLowerQuality) error("[POSTPROCESS_FAILED] 所选DASH流下载或合成失败，请重试；未切换至较低质量源")
                    onProgressUpdate(10f, "", "切换官方 MP4 直链通道...", TaskStatus.DOWNLOADING)
                    val durlSuccess = downloadDurlDirectly(
                        bvid = bvid,
                        cid = cid,
                        qn = durlQn,
                        dest = mergedFile,
                        onProgressUpdate = onProgressUpdate
                    )
                    if (!durlSuccess || !mergedFile.exists() || mergedFile.length() == 0L) {
                        return@withContext Result.failure(Exception("无法获取或下载该视频的有效流地址"))
                    }
                }

                val finalPublicFile = publishToPublicDir(
                    context = context,
                    source = mergedFile,
                    publicDir = publicDir,
                    primaryName = "$cleanTitle.mp4",
                    fallbackName = "bili_${bvid}_${System.currentTimeMillis()}.mp4",
                    subdir = task.outputSubdir
                )
                mergedFile.delete()

                onProgressUpdate(100f, "", "", TaskStatus.COMPLETED)
                return@withContext Result.success(finalPublicFile.absolutePath)
            }

            // 处理 VIDEO_ONLY 纯视频画面
            if (task.downloadType == DownloadType.VIDEO_ONLY) {
                val bestVideo = selectBestDashVideo(dash?.optJSONArray("video"), reqHeight, task.selectedVideoFormatId, task.qualitySelection)
                val bestVideoUrl = bestVideo?.url ?: ""
                val bestVideoBackups = bestVideo?.backups ?: emptyList()
                if (bestVideo != null) {
                    Log.d(TAG, "已选定 B站 纯画面视频流: height=${bestVideo.height}, qnId=${bestVideo.qnId}, isAvc=${bestVideo.isAvc}")
                }

                if (bestVideoUrl.isEmpty()) {
                    return@withContext Result.failure(Exception("无法获取纯视频画面流"))
                }

                val tempVideo = File(stagingDir, "bili_${task.id}_vonly.m4s")
                downloadStreamToFile(
                    url = bestVideoUrl,
                    backups = bestVideoBackups,
                    bvid = bvid,
                    dest = tempVideo,
                    startProgress = 0f,
                    progressWeight = 90f,
                    stepTitle = "下载纯画面",
                    onProgressUpdate = onProgressUpdate
                )

                onProgressUpdate(92f, "", "封装 MP4 格式...", TaskStatus.PROCESSING)
                val mergedFile = File(stagingDir, "bili_${task.id}_final.mp4")
                FFmpegExecutor.stripAudio(context, tempVideo, mergedFile).getOrThrow()

                val finalPublicFile = publishToPublicDir(
                    context = context,
                    source = mergedFile,
                    publicDir = publicDir,
                    primaryName = "$cleanTitle.mp4",
                    fallbackName = "bili_${bvid}_${System.currentTimeMillis()}.mp4",
                    subdir = task.outputSubdir
                )
                tempVideo.delete()
                mergedFile.delete()

                onProgressUpdate(100f, "", "", TaskStatus.COMPLETED)
                return@withContext Result.success(finalPublicFile.absolutePath)
            }

            // 处理 AUDIO_ONLY 纯音频提取
            if (task.downloadType == DownloadType.AUDIO_ONLY) {
                val audiosJson = dash?.optJSONArray("audio")
                var bestAudioUrl = ""
                var bestAudioBackups = listOf<String>()
                if (audiosJson != null && audiosJson.length() > 0) {
                    var maxBw = -1L
                    for (i in 0 until audiosJson.length()) {
                        val a = audiosJson.getJSONObject(i)
                        val bw = a.optLong("bandwidth", 0)
                        if (bw > maxBw || bestAudioUrl.isEmpty()) {
                            maxBw = bw
                            bestAudioUrl = a.optString("baseUrl", a.optString("base_url", ""))
                            bestAudioBackups = parseBackupUrls(a.optJSONArray("backupUrl") ?: a.optJSONArray("backup_url"))
                        }
                    }
                }

                if (bestAudioUrl.isEmpty()) {
                    return@withContext Result.failure(Exception("无法获取高品质音轨流"))
                }

                val ext = task.audioFormat.ext
                val tempAudio = File(stagingDir, "bili_${task.id}_raw_audio.m4s")
                downloadStreamToFile(bestAudioUrl, bestAudioBackups, bvid, tempAudio, 0f, 90f, "下载音频数据", onProgressUpdate)
                val actualStaging = File(stagingDir, "bili_${task.id}_final.$ext")
                onProgressUpdate(92f, "", "正在导出 ${ext.uppercase()}...", TaskStatus.PROCESSING)
                FFmpegExecutor.extractAudio(context, tempAudio, actualStaging, ext).getOrThrow()
                val actualExt = ext

                val finalPublicFile = publishToPublicDir(
                    context = context,
                    source = actualStaging,
                    publicDir = publicDir,
                    primaryName = "$cleanTitle.$actualExt",
                    fallbackName = "bili_${bvid}_${System.currentTimeMillis()}.$actualExt",
                    subdir = task.outputSubdir
                )
                tempAudio.delete()
                actualStaging.delete()

                onProgressUpdate(100f, "", "", TaskStatus.COMPLETED)
                return@withContext Result.success(finalPublicFile.absolutePath)
            }

            Result.failure(Exception("未知下载模式"))
        } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
        catch (e: Exception) {
            Log.e(TAG, "B站直连下载执行失败", e)
            Result.failure(e)
        }
    }

    /**
     * 流式下载单个分块到沙盒文件并上报瞬时网速和精准进度
     */
    private suspend fun downloadStreamToFile(
        url: String, backups: List<String>, bvid: String, dest: File,
        startProgress: Float, progressWeight: Float, stepTitle: String,
        onProgressUpdate: (Float, String, String, TaskStatus) -> Unit,
        referer: String = "https://www.bilibili.com/video/$bvid"
    ) {
        BiliStreamDownloader(httpClient).download(url, backups, dest,
            mapOf("User-Agent" to PC_USER_AGENT, "Referer" to referer)) { bytes, total, speed ->
            val fraction = if (total > 0) bytes.toFloat() / total else 0f
            onProgressUpdate(startProgress + fraction * progressWeight,
                if (speed > 0) formatBytes(speed) + "/s" else "",
                if (total > 0 && speed > 0) "${(total - bytes).coerceAtLeast(0) / speed}秒" else stepTitle, TaskStatus.DOWNLOADING)
        }
    }

    /**
     * 当 DASH 双流或 FFmpeg 混流出现异常时，直接从 B 站官方拉取渐进式一体化 MP4 直链 (无须混流，100% 成功)
     */
    private suspend fun downloadDurlDirectly(
        bvid: String,
        cid: Long,
        qn: Int,
        dest: File,
        onProgressUpdate: (progress: Float, speed: String, eta: String, status: TaskStatus) -> Unit
    ): Boolean {
        try {
            ensureCookies()
            val durlApi = "https://api.bilibili.com/x/player/playurl?bvid=$bvid&cid=$cid&qn=$qn&fnval=0&fnver=0&fourk=1"
            val req = Request.Builder()
                .url(durlApi)
                .header("User-Agent", PC_USER_AGENT)
                .header("Referer", "https://www.bilibili.com/video/$bvid")
                .header("Cookie", getCookieHeader())
                .build()

            val body = BiliHttp.read(httpClient, req) { it.body?.string().orEmpty() }
            val json = fetchPlayInfo(durlApi)
            val durlArray = json.optJSONObject("data")?.optJSONArray("durl") ?: return false
            if (durlArray.length() == 0) return false

            val first = durlArray.getJSONObject(0)
            val streamUrl = first.optString("url", "")
            if (streamUrl.isEmpty()) return false
            val backups = parseBackupUrls(first.optJSONArray("backup_url"))

            downloadStreamToFile(
                url = streamUrl,
                backups = backups,
                bvid = bvid,
                dest = dest,
                startProgress = 0f,
                progressWeight = 98f,
                stepTitle = "下载官方 MP4 直链",
                onProgressUpdate = onProgressUpdate
            )
            return true
        } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
        catch (e: Exception) {
            Log.w(TAG, "DURL 渐进式直链备选下载失败: ${e.message}")
            return false
        }
    }

    private fun parseBackupUrls(jsonArray: org.json.JSONArray?): List<String> {
        if (jsonArray == null) return emptyList()
        val list = mutableListOf<String>()
        for (i in 0 until jsonArray.length()) {
            val u = jsonArray.optString(i, "")
            if (u.isNotEmpty()) list.add(u)
        }
        return list
    }

    /** 安全导出暂存成品至公开目录并通知媒体库扫描 */
    private fun publishToPublicDir(
        context: Context,
        source: File,
        publicDir: File,
        primaryName: String,
        fallbackName: String,
        subdir: String = ""
    ): File {
        val targetDir = SafeFiles.resolveOutputDir(publicDir, subdir)
        var finalPublicFile = File(targetDir, primaryName)
        try {
            SafeFiles.safeCopy(source, finalPublicFile, overwrite = true)
        } catch (e: Exception) {
            finalPublicFile = File(targetDir, fallbackName)
            SafeFiles.safeCopy(source, finalPublicFile, overwrite = true)
        }
        try {
            android.media.MediaScannerConnection.scanFile(context, arrayOf(finalPublicFile.absolutePath), null, null)
        } catch (ignored: Exception) {}
        return finalPublicFile
    }

    private fun sanitizeFileName(name: String): String {
        return SafeFiles.sanitizeFileName(name, fallback = "video_${System.currentTimeMillis()}", maxUtf8Bytes = 180)
    }

    private data class DashVideoCandidate(
        val qnId: Int,
        val height: Int,
        val bandwidth: Long,
        val isAvc: Boolean,
        val url: String,
        val backups: List<String>,
        val width: Int = 0,
        val fps: Double = 0.0,
        val formatId: String = ""
    )

    /**
     * 智能挑选最佳 DASH 视频画面流：
     * 1. 当 reqHeight <= 0（自适应最高画质）时：优先选择最高分辨率；同分辨率下优先高 qn (如 1080P60 优先于 1080P30)、优先 AVC 编码、优先高码率；
     * 2. 当 reqHeight > 0（指定目标分辨率）时：挑选与目标高度最接近的视频流；若有多个，优先不超过请求高度且优先高 qn 与 AVC 兼容流。
     */
    private fun selectBestDashVideo(
        videosJson: org.json.JSONArray?,
        reqHeight: Int, exactId: String = "", quality: com.omni.downloader.data.model.QualitySelection = com.omni.downloader.data.model.QualitySelection()
    ): DashVideoCandidate? {
        if (videosJson == null || videosJson.length() == 0) return null

        val candidates = mutableListOf<DashVideoCandidate>()
        for (i in 0 until videosJson.length()) {
            val v = videosJson.optJSONObject(i) ?: continue
            val url = v.optString("baseUrl", v.optString("base_url", ""))
            if (url.isEmpty()) continue
            val h = v.optInt("height", 0)
            val qnId = v.optInt("id", 0)
            val bandwidth = v.optLong("bandwidth", 0L)
            val codecs = v.optString("codecs", "")
            val isAvc = codecs.startsWith("avc", ignoreCase = true)
            val backups = parseBackupUrls(v.optJSONArray("backupUrl") ?: v.optJSONArray("backup_url"))
            candidates.add(DashVideoCandidate(qnId, h, bandwidth, isAvc, url, backups, v.optInt("width"), QualitySelector.frameRate(v.optString("frame_rate")), "bili_${qnId}_${v.optInt("codecid")}"))
        }
        if (quality.codecPreference == "avc") candidates.removeAll { !it.isAvc }
        if (quality.targetFps > 0) candidates.removeAll { it.fps < quality.targetFps * 0.99 }
        if (quality.dynamicRangePreference != "auto") error("[QUALITY_UNAVAILABLE] 当前B站原生响应缺少可信色彩范围标记，请选择精确格式")
        if (candidates.isEmpty()) error("[QUALITY_UNAVAILABLE] 当前B站流不满足编码或帧率条件")

        if (exactId.startsWith("bili_") && exactId != "bili_auto_best") {
            return candidates.firstOrNull { it.formatId == exactId }
                ?: error("[QUALITY_UNAVAILABLE] 指定 B站格式已不可用，请重新解析")
        }
        val eligible = if (reqHeight > 0) candidates.filter {
            val edge = if (it.width > 0) minOf(it.width, it.height) else it.height
            edge <= reqHeight && (quality.mode != com.omni.downloader.data.model.QualityMode.TARGET_TIER || quality.allowLowerQuality || edge == reqHeight)
        } else candidates
        if (eligible.isEmpty()) error("[QUALITY_UNAVAILABLE] 当前B站流不满足指定档位")
        return eligible.maxWithOrNull(compareBy<DashVideoCandidate> { it.width.toLong() * it.height }
            .thenBy { it.fps }.thenBy { it.qnId }.thenBy { it.bandwidth })
    }

    private suspend fun fetchPlayInfo(url: String): JSONObject {
        suspend fun get(target: String, allow412Refresh: Boolean = true): JSONObject = BiliHttp.read(httpClient, Request.Builder().url(target)
            .header("User-Agent", PC_USER_AGENT).header("Referer", "https://www.bilibili.com/")
            .header("Cookie", getCookieHeader()).build()) { response ->
                when (response.code) {
                    404 -> JSONObject().put("code", -404)
                    412 -> if (allow412Refresh) JSONObject().put("code", -412) else error("[CHALLENGE_REQUIRED] B站播放请求 HTTP 412")
                    429 -> error("[RATE_LIMITED] B站播放请求 HTTP 429")
                    else -> {
                        if (!response.isSuccessful) error("[NETWORK_ERROR] B站播放请求 HTTP ${response.code}")
                        JSONObject(response.body?.string().orEmpty())
                    }
                }
            }
        suspend fun wbiKey(forceRefresh: Boolean = false): String? {
            val now = System.currentTimeMillis()
            if (!forceRefresh && cachedWbiKey.isNotBlank() && (now - wbiKeyFetchedAtMs) < WBI_KEY_TTL_MS) return cachedWbiKey
            val images = runCatching { get("https://api.bilibili.com/x/web-interface/nav", allow412Refresh = false) }
                .getOrNull()?.optJSONObject("data")?.optJSONObject("wbi_img") ?: return null
            return runCatching {
                WbiSigner.key(images.optString("img_url"), images.optString("sub_url")).also {
                    cachedWbiKey = it; wbiKeyFetchedAtMs = System.currentTimeMillis()
                }
            }.getOrNull()
        }
        var primary = get(url)
        if (primary.optInt("code") == -412) {
            ensureCookies(forceRefresh = true)
            primary = get(url, allow412Refresh = false)
        }
        // Protocol fallback only. Authentication, preview, challenge and rate-limit failures remain terminal.
        if (primary.optInt("code") !in setOf(-400, -404, -352, -412)) return primary
        val key = wbiKey() ?: return primary
        val params = java.net.URI(url).rawQuery.split('&').associate { item ->
            val pair = item.split('=', limit = 2)
            java.net.URLDecoder.decode(pair[0], "UTF-8") to java.net.URLDecoder.decode(pair.getOrElse(1) { "" }, "UTF-8")
        }
        val signedResp = get("https://api.bilibili.com/x/player/wbi/playurl?" + WbiSigner.query(params, key, (System.currentTimeMillis() + 500) / 1000), allow412Refresh = false)
        if (signedResp.optInt("code") !in setOf(-352, -412)) return signedResp
        val refreshed = wbiKey(forceRefresh = true) ?: return signedResp
        return get("https://api.bilibili.com/x/player/wbi/playurl?" + WbiSigner.query(params, refreshed, (System.currentTimeMillis() + 500) / 1000), allow412Refresh = false)
    }

    /** 获取 B 站视频详情：支持 HTTP 412 刷新 buvid 重试与 -352/-412 WBI view 签名降级。 */
    private suspend fun fetchViewInfo(inputBvid: String): JSONObject {
        val params = if (inputBvid.startsWith("BV", ignoreCase = true)) {
            mapOf("bvid" to inputBvid)
        } else {
            mapOf("aid" to inputBvid.substring(2))
        }
        val query = params.entries.joinToString("&") { "${it.key}=${it.value}" }
        val primaryUrl = "https://api.bilibili.com/x/web-interface/view?$query"

        suspend fun getJson(target: String, allow412Refresh: Boolean = true): JSONObject {
            val req = Request.Builder()
                .url(target)
                .header("User-Agent", PC_USER_AGENT)
                .header("Referer", "https://www.bilibili.com")
                .header("Cookie", getCookieHeader())
                .build()
            val parsed: JSONObject? = BiliHttp.read(apiClient, req) { response ->
                when (response.code) {
                    401 -> error("[AUTH_REQUIRED] B站详情接口要求有效登录会话（HTTP 401）")
                    403 -> error("[ACCESS_DENIED] B站详情接口拒绝访问（HTTP 403）")
                    412 -> {
                        if (allow412Refresh) null
                        else error("[CHALLENGE_REQUIRED] B站详情接口触发风控校验（HTTP 412），请登录或稍后重试")
                    }
                    429 -> error("[RATE_LIMITED] B站详情接口请求过于频繁（HTTP 429）")
                    else -> {
                        if (!response.isSuccessful) error("[NETWORK_ERROR] B站详情接口 HTTP ${response.code}")
                        val body = response.body?.string().orEmpty()
                        runCatching { JSONObject(body) }.getOrElse {
                            error("[EXTRACTOR_CHANGED] B站详情接口返回非 JSON 响应（HTTP ${response.code}）")
                        }
                    }
                }
            }
            if (parsed == null) {
                ensureCookies(forceRefresh = true)
                return getJson(target, allow412Refresh = false)
            }
            return parsed
        }

        var primary = getJson(primaryUrl)
        if (primary.optInt("code") == -412) {
            ensureCookies(forceRefresh = true)
            primary = getJson(primaryUrl, allow412Refresh = false)
        }
        if (primary.optInt("code") !in setOf(-352, -412)) return primary
        val cookieHeader = getCookieHeader()
        val key = fetchWbiKey(cookieHeader) ?: return primary
        val wbiUrl = "https://api.bilibili.com/x/web-interface/wbi/view?" +
            WbiSigner.query(params, key, (System.currentTimeMillis() + 500) / 1000)
        val signedResp = getJson(wbiUrl, allow412Refresh = false)
        if (signedResp.optInt("code") !in setOf(-352, -412)) return signedResp
        val refreshed = fetchWbiKey(cookieHeader, forceRefresh = true) ?: return signedResp
        val retryUrl = "https://api.bilibili.com/x/web-interface/wbi/view?" +
            WbiSigner.query(params, refreshed, (System.currentTimeMillis() + 500) / 1000)
        return getJson(retryUrl, allow412Refresh = false)
    }

    private fun validatePlayback(json: JSONObject) {
        val code = json.optInt("code", 0)
        if (code != 0) {
            val reason = when (code) { -101 -> "AUTH_REQUIRED"; -352, -412 -> "CHALLENGE_REQUIRED"; -403, -10403 -> "ACCESS_DENIED"; -404 -> "CONTENT_UNAVAILABLE"; else -> "EXTRACTOR_CHANGED" }
            error("[$reason] B站播放接口拒绝访问: ${json.optString("message")}")
        }
        val data = json.optJSONObject("data") ?: return
        val descriptions = data.optJSONArray("accept_description")
        if (data.optBoolean("is_preview") || data.optInt("is_preview") == 1 ||
            (0 until (descriptions?.length() ?: 0)).any { descriptions?.optString(it)?.contains("试看") == true }) {
            error("[PREVIEW_ONLY] 当前账号仅取得试看内容，请检查该视频的充电权益")
        }
    }

    /** Only follow higher quality IDs actually advertised by the server, once. */
    private suspend fun expandPlayInfo(json: JSONObject, url: String): JSONObject {
        validatePlayback(json)
        val data = json.optJSONObject("data") ?: return json
        val supported = data.optJSONArray("accept_quality") ?: return json
        val higher = (0 until supported.length()).map { supported.optInt(it) }.filter { it > 120 }.maxOrNull() ?: return json
        val extra = try { fetchPlayInfo(url.replace("qn=120", "qn=$higher")) }
            catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
            catch (_: Exception) { return json }
        val oldVideo = data.optJSONObject("dash")?.optJSONArray("video")
        val newVideo = extra.optJSONObject("data")?.optJSONObject("dash")?.optJSONArray("video")
        if (extra.optInt("code") != 0 || newVideo == null) return json
        for (i in 0 until (oldVideo?.length() ?: 0)) newVideo.put(oldVideo!!.get(i))
        return extra
    }

    private fun extractHeightFromResolution(resolutionLabel: String): Int {
        val lower = resolutionLabel.lowercase(Locale.ROOT).trim()
        if (lower.contains("自适应") || lower.contains("最佳") || lower.contains("最高") ||
            lower.contains("auto") || lower.contains("best") || lower.contains("默认")) {
            return 0
        }
        if (lower.contains("8k") || lower.contains("4320")) return 4320
        if (lower.contains("6k") || lower.contains("3240")) return 3240
        if (lower.contains("5k") || lower.contains("2880")) return 2880
        if (lower.contains("4k") || lower.contains("2160")) return 2160
        if (lower.contains("2k") || lower.contains("1440")) return 1440
        val regex = Regex("(\\d{3,4})")
        val match = regex.find(resolutionLabel)
        if (match != null) {
            val parsed = match.groupValues[1].toIntOrNull()
            if (parsed != null && parsed > 0) return parsed
        }
        if (lower.contains("1080")) return 1080
        if (lower.contains("720")) return 720
        if (lower.contains("480")) return 480
        if (lower.contains("360")) return 360
        return 0
    }

    internal fun estimatePartSize(kbps: Double, durationMs: Long): String {
        if (!kbps.isFinite() || kbps <= 0 || durationMs <= 0) return ""
        return formatBytes((kbps * durationMs / 8.0).toLong())
    }

    private fun formatBytes(bytes: Long): String {
        if (bytes <= 0) return "0 B"
        val units = arrayOf("B", "KB", "MB", "GB", "TB", "PB", "EB")
        val digitGroups = (Math.log10(bytes.toDouble()) / Math.log10(1024.0)).toInt()
        return String.format(Locale.getDefault(), "%.1f %s", bytes / Math.pow(1024.0, digitGroups.toDouble()), units[digitGroups])
    }

    private fun formatDuration(seconds: Int): String {
        if (seconds <= 0) return ""
        val h = seconds / 3600
        val m = (seconds % 3600) / 60
        val s = seconds % 60
        return if (h > 0) {
            String.format(Locale.getDefault(), "%02d:%02d:%02d", h, m, s)
        } else {
            String.format(Locale.getDefault(), "%02d:%02d", m, s)
        }
    }
}
