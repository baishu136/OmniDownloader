package com.omni.downloader.data.repository

import android.content.Context
import com.omni.downloader.engine.LogSanitizer
import com.omni.downloader.engine.NetworkProxy
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.net.URI
import java.util.Locale
import java.util.UUID
import java.util.concurrent.TimeUnit

data class CustomCookieProfile(
    val id: String,
    val name: String,
    val url: String,
    val domains: List<String>,
    val detectedPlatforms: List<String>,
    val enabled: Boolean,
    val cookieCount: Int,
    val validCookieCount: Int,
    val expiredCookieCount: Int,
    val earliestExpiry: Long,
    val validityStatus: String,
    val onlineStatus: String,
    val onlineDetail: String,
    val checkedAt: Long,
    val updatedAt: Long
)

data class CustomCookieInspection(
    val name: String,
    val url: String,
    val domains: List<String>,
    val detectedPlatforms: List<String>,
    val rows: List<NetscapeCookies.CookieRow>,
    val cookieCount: Int,
    val validCookieCount: Int,
    val expiredCookieCount: Int,
    val earliestExpiry: Long,
    val validityStatus: String
)

/**
 * 自定义 Cookie 多档案仓库（对齐 Windows 1.0.0 custom_cookies.py 安全模型）。
 *
 * - 元数据索引与加密 Cookie 文本分离存储，UI 永不持有/回显/导出明文；
 * - 密文复用 Android Keystore AES/GCM 256（SessionCrypto）；
 * - 运行时按 URL 主机名自动匹配已启用档案，且始终保持内置平台会话优先。
 */
class CustomCookieRepository private constructor(context: Context) {
    private val appContext = context.applicationContext
    private val prefs = appContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    private val lock = Any()
    private val _profiles = MutableStateFlow<List<CustomCookieProfile>>(emptyList())
    val profiles: StateFlow<List<CustomCookieProfile>> = _profiles.asStateFlow()

    private val httpClient = com.omni.downloader.engine.XNetwork.configure(
        com.omni.downloader.engine.PixivNetwork.configure(
            OkHttpClient.Builder()
                .proxySelector(NetworkProxy)
                .followRedirects(true)
                .connectTimeout(10, TimeUnit.SECONDS)
                .readTimeout(12, TimeUnit.SECONDS)
                .callTimeout(15, TimeUnit.SECONDS)
        )
    ).build()

    init {
        reload()
    }

    fun inspect(rawText: String, targetUrl: String, customName: String = ""): Result<CustomCookieInspection> = runCatching {
        inspectContent(rawText, targetUrl, customName)
    }

    suspend fun save(
        name: String,
        url: String,
        rawText: String,
        existingId: String? = null
    ): Result<CustomCookieProfile> = withContext(Dispatchers.IO) {
        runCatching {
            val inspected = inspectContent(rawText, url, name)
            synchronized(lock) {
                val list = readIndex().toMutableList()
                val targetIndex = if (!existingId.isNullOrBlank()) list.indexOfFirst { it.id == existingId } else -1
                val id = if (targetIndex >= 0) list[targetIndex].id else UUID.randomUUID().toString().replace("-", "")
                val existing = if (targetIndex >= 0) list[targetIndex] else null
                val profile = CustomCookieProfile(
                    id = id,
                    name = inspected.name,
                    url = inspected.url,
                    domains = inspected.domains,
                    detectedPlatforms = inspected.detectedPlatforms,
                    enabled = existing?.enabled ?: true,
                    cookieCount = inspected.cookieCount,
                    validCookieCount = inspected.validCookieCount,
                    expiredCookieCount = inspected.expiredCookieCount,
                    earliestExpiry = inspected.earliestExpiry,
                    validityStatus = inspected.validityStatus,
                    onlineStatus = "UNCHECKED",
                    onlineDetail = "",
                    checkedAt = 0L,
                    updatedAt = System.currentTimeMillis()
                )
                val encrypted = SessionCrypto.encrypt(NetscapeCookies.serialize(inspected.rows))
                val edit = prefs.edit().putString(dataKey(id), encrypted)
                if (targetIndex >= 0) list[targetIndex] = profile else list.add(0, profile)
                writeIndex(list, edit)
                check(edit.commit()) { "保存自定义 Cookie 档案失败" }
                _profiles.value = list
                profile
            }
        }
    }

    suspend fun updateMetadata(id: String, name: String, url: String): Result<CustomCookieProfile> = withContext(Dispatchers.IO) {
        runCatching {
            synchronized(lock) {
                val list = readIndex().toMutableList()
                val index = list.indexOfFirst { it.id == id }
                require(index >= 0) { "档案不存在" }
                val old = list[index]
                val cleanUrl = normalizeUrl(url).ifBlank { old.url }
                val cleanName = sanitizeName(name).ifBlank { old.name }
                val updated = old.copy(name = cleanName, url = cleanUrl, updatedAt = System.currentTimeMillis())
                list[index] = updated
                val edit = prefs.edit()
                writeIndex(list, edit)
                check(edit.commit()) { "更新档案失败" }
                _profiles.value = list
                updated
            }
        }
    }

    fun setEnabled(id: String, enabled: Boolean) {
        synchronized(lock) {
            val list = readIndex().toMutableList()
            val index = list.indexOfFirst { it.id == id }
            if (index < 0 || list[index].enabled == enabled) return
            list[index] = list[index].copy(enabled = enabled, updatedAt = System.currentTimeMillis())
            val edit = prefs.edit()
            writeIndex(list, edit)
            edit.apply()
            _profiles.value = list
        }
    }

    fun delete(id: String) {
        synchronized(lock) {
            val list = readIndex().filterNot { it.id == id }
            val edit = prefs.edit().remove(dataKey(id))
            writeIndex(list, edit)
            edit.commit()
            _profiles.value = list
        }
    }

    /**
     * 清理所有自定义档案中属于目标平台的 Cookie：
     * - 仅属于该平台的档案直接删除；
     * - 混合多平台的档案仅剔除目标平台域名行，保留其余平台。
     * 返回受影响的档案数量。
     */
    fun clearPlatformCookies(platform: String): Int = synchronized(lock) {
        val targetDomains = SessionPlatforms.domainsFor(platform)
        if (targetDomains.isEmpty()) return@synchronized 0
        fun matchesTarget(domain: String): Boolean {
            val d = domain.trim().trimStart('.').lowercase(Locale.ROOT)
            return targetDomains.any { t -> d == t || d.endsWith(".$t") }
        }
        val current = readIndex()
        val updated = mutableListOf<CustomCookieProfile>()
        val edit = prefs.edit()
        var affected = 0
        val nowSec = System.currentTimeMillis() / 1000L
        for (profile in current) {
            val overlaps = platform in profile.detectedPlatforms || profile.domains.any(::matchesTarget)
            if (!overlaps) {
                updated += profile
                continue
            }
            val remainingRows = readRows(profile.id).filterNot { matchesTarget(it.domain) }
            affected++
            if (remainingRows.isEmpty()) {
                edit.remove(dataKey(profile.id))
            } else {
                val domains = remainingRows.map { registrableDomain(it.domain) }.distinct().sorted()
                val valid = remainingRows.count { it.expiresAt == 0L || it.expiresAt > nowSec }
                val expired = remainingRows.size - valid
                val earliest = remainingRows.mapNotNull { it.expiresAt.takeIf { exp -> exp > 0L } }.minOrNull() ?: 0L
                val validity = when {
                    valid == 0 -> "EXPIRED"
                    earliest > 0L && earliest - nowSec < 7L * 24 * 3600 -> "EXPIRING_SOON"
                    else -> "VALID"
                }
                edit.putString(dataKey(profile.id), SessionCrypto.encrypt(NetscapeCookies.serialize(remainingRows)))
                updated += profile.copy(
                    domains = domains,
                    detectedPlatforms = detectPlatforms(domains),
                    cookieCount = remainingRows.size,
                    validCookieCount = valid,
                    expiredCookieCount = expired,
                    earliestExpiry = earliest,
                    validityStatus = validity,
                    updatedAt = System.currentTimeMillis()
                )
            }
        }
        if (affected > 0) {
            writeIndex(updated, edit)
            edit.commit()
            _profiles.value = updated
        }
        affected
    }

    suspend fun verifyOnline(id: String): Result<CustomCookieProfile> = withContext(Dispatchers.IO) {
        runCatching {
            val (profile, rows) = synchronized(lock) {
                val p = readIndex().firstOrNull { it.id == id } ?: error("档案不存在")
                p to readRows(id)
            }
            val nowSec = System.currentTimeMillis() / 1000L
            val activeRows = rows.filter { it.expiresAt == 0L || it.expiresAt > nowSec }
            val (status, detail) = if (activeRows.isEmpty()) {
                "INVALID" to "Cookie 已全部过期"
            } else {
                probeOnline(profile, activeRows)
            }
            synchronized(lock) {
                val list = readIndex().toMutableList()
                val index = list.indexOfFirst { it.id == id }
                if (index < 0) error("档案已被删除")
                val updated = list[index].copy(
                    onlineStatus = status,
                    onlineDetail = detail,
                    checkedAt = System.currentTimeMillis()
                )
                list[index] = updated
                val edit = prefs.edit()
                writeIndex(list, edit)
                edit.commit()
                _profiles.value = list
                updated
            }
        }
    }

    /** 按目标 URL 主机名选出优先级最高的启用档案行（精确主机 > 最长后缀 > 最新更新）。 */
    fun matchingRowsForUrl(url: String): List<NetscapeCookies.CookieRow> = synchronized(lock) {
        val uri = runCatching { URI(url) }.getOrNull() ?: return@synchronized emptyList()
        val host = uri.host?.lowercase(Locale.ROOT)?.trimStart('.') ?: return@synchronized emptyList()
        val nowSec = System.currentTimeMillis() / 1000L
        val candidates = readIndex().filter { it.enabled }.mapNotNull { profile ->
            val score = bestDomainScore(host, profile.domains)
            if (score <= 0) null else Triple(score, profile.updatedAt, profile.id)
        }.sortedWith(compareByDescending<Triple<Int, Long, String>> { it.first }
            .thenByDescending { it.second }
            .thenByDescending { it.third })
        val chosen = candidates.firstOrNull()?.third ?: return@synchronized emptyList()
        readRows(chosen).filter { it.expiresAt == 0L || it.expiresAt > nowSec }
    }

    fun cookieHeaderForUrl(url: String): String? {
        val uri = runCatching { URI(url) }.getOrNull() ?: return null
        val host = uri.host?.lowercase(Locale.ROOT) ?: return null
        val path = uri.path.orEmpty().ifBlank { "/" }
        val rows = matchingRowsForUrl(url).filter { row ->
            !SessionCookieHygiene.isTransientWafCookie(row.name) &&
                (host == row.domain || (row.includeSubdomains && host.endsWith(".${row.domain}"))) &&
                (!row.secure || uri.scheme.equals("https", true)) &&
                path.startsWith(row.path)
        }
        return NetscapeCookies.header(rows).takeIf { it.isNotBlank() }
    }

    /**
     * 合并内置平台会话（优先）与自定义档案行，写出任务级临时 Netscape 文件。
     * 调用方必须在任务结束后删除返回文件。
     */
    fun mergedTempCookieFile(platform: String, url: String, builtinFile: File?): File? {
        if (url.isBlank()) return builtinFile
        val customRows = matchingRowsForUrl(url)
        if (customRows.isEmpty()) return builtinFile
        val builtinRows = if (builtinFile?.isFile == true) {
            val allowed = SessionPlatforms.domainsFor(platform)
            val text = runCatching { builtinFile.readText() }.getOrDefault("")
            if (allowed.isNotEmpty()) NetscapeCookies.parse(text, allowed) else parseAnyDomainNetscape(text).first
        } else emptyList()
        val merged = linkedMapOf<String, NetscapeCookies.CookieRow>()
        // 先放自定义档案，再用内置会话覆盖同键，保证内置会话始终优先；同时过滤短效 TLS 绑定 WAF 令牌。
        customRows.filterNot { SessionCookieHygiene.isTransientWafCookie(it.name) }
            .forEach { merged["${it.domain}|${it.path}|${it.name}"] = it }
        builtinRows.filterNot { SessionCookieHygiene.isTransientWafCookie(it.name) }
            .forEach { merged["${it.domain}|${it.path}|${it.name}"] = it }
        if (merged.isEmpty()) return builtinFile
        val dir = File(appContext.cacheDir, "session").apply { mkdirs() }
        val file = File.createTempFile("cookies_custom_${platform.hashCode()}_", ".txt", dir)
        return try {
            file.setReadable(false, false); file.setReadable(true, true)
            file.setWritable(false, false); file.setWritable(true, true)
            file.writeText(NetscapeCookies.serialize(merged.values.toList()))
            if (builtinFile != null && builtinFile != file) runCatching { builtinFile.delete() }
            file
        } catch (error: Exception) {
            file.delete()
            builtinFile
        }
    }

    private fun probeOnline(profile: CustomCookieProfile, rows: List<NetscapeCookies.CookieRow>): Pair<String, String> {
        val isBilibili = profile.domains.any { it == "bilibili.com" || it.endsWith(".bilibili.com") }
        val target = if (isBilibili) "https://api.bilibili.com/x/web-interface/nav"
        else profile.url.ifBlank { "https://${profile.domains.first()}/" }
        val uri = runCatching { URI(target) }.getOrNull() ?: return "ERROR" to "验证地址无效"
        val host = uri.host?.lowercase(Locale.ROOT).orEmpty()
        val header = NetscapeCookies.header(rows.filter { row ->
            !SessionCookieHygiene.isTransientWafCookie(row.name) &&
                (host == row.domain || (row.includeSubdomains && host.endsWith(".${row.domain}"))) &&
                (!row.secure || uri.scheme.equals("https", true))
        })
        if (header.isBlank()) return "ERROR" to "没有匹配目标站点的 Cookie"
        val request = Request.Builder()
            .url(target)
            .header("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36")
            .header("Cookie", header)
            .build()
        return try {
            httpClient.newCall(request).execute().use { response ->
                val code = response.code
                val finalPath = response.request.url.encodedPath.lowercase(Locale.ROOT)
                if (isBilibili && code == 200) {
                    val body = response.body?.string().orEmpty()
                    val json = runCatching { JSONObject(body) }.getOrNull()
                    val loggedIn = json?.optJSONObject("data")?.optBoolean("isLogin", false) == true
                    if (loggedIn) "OK" to "登录态有效" else "INVALID" to "未登录或已失效"
                } else when {
                    code == 401 || code == 403 -> "INVALID" to "HTTP $code，可能需要重新登录"
                    code == 429 -> "ERROR" to "HTTP 429，请求过于频繁"
                    finalPath.contains("/login") || finalPath.contains("/signin") -> "INVALID" to "跳转到了登录页"
                    code in 200..399 -> "OK" to "可正常访问（HTTP $code）"
                    else -> "ERROR" to "HTTP $code"
                }
            }
        } catch (error: Exception) {
            "ERROR" to LogSanitizer.sanitize(error.message ?: "网络请求失败")
        }
    }

    private fun reload() {
        synchronized(lock) { _profiles.value = readIndex() }
    }

    private fun readRows(id: String): List<NetscapeCookies.CookieRow> {
        val encrypted = prefs.getString(dataKey(id), null) ?: return emptyList()
        val plain = SessionCrypto.decrypt(encrypted) ?: return emptyList()
        return parseAnyDomainNetscape(plain).first
    }

    private fun readIndex(): List<CustomCookieProfile> {
        val raw = prefs.getString(KEY_INDEX, null) ?: return emptyList()
        return runCatching {
            val array = JSONArray(raw)
            (0 until array.length()).mapNotNull { i ->
                val obj = array.optJSONObject(i) ?: return@mapNotNull null
                CustomCookieProfile(
                    id = obj.optString("id").takeIf { it.isNotBlank() } ?: return@mapNotNull null,
                    name = obj.optString("name"),
                    url = obj.optString("url"),
                    domains = obj.optJSONArray("domains")?.let { arr -> (0 until arr.length()).mapNotNull { arr.optString(it).takeIf(String::isNotBlank) } }.orEmpty(),
                    detectedPlatforms = obj.optJSONArray("detectedPlatforms")?.let { arr -> (0 until arr.length()).mapNotNull { arr.optString(it).takeIf(String::isNotBlank) } }.orEmpty(),
                    enabled = obj.optBoolean("enabled", true),
                    cookieCount = obj.optInt("cookieCount", 0),
                    validCookieCount = obj.optInt("validCookieCount", 0),
                    expiredCookieCount = obj.optInt("expiredCookieCount", 0),
                    earliestExpiry = obj.optLong("earliestExpiry", 0L),
                    validityStatus = obj.optString("validityStatus", "VALID"),
                    onlineStatus = obj.optString("onlineStatus", "UNCHECKED"),
                    onlineDetail = obj.optString("onlineDetail", ""),
                    checkedAt = obj.optLong("checkedAt", 0L),
                    updatedAt = obj.optLong("updatedAt", 0L)
                )
            }
        }.getOrDefault(emptyList())
    }

    private fun writeIndex(list: List<CustomCookieProfile>, editor: android.content.SharedPreferences.Editor) {
        val array = JSONArray()
        list.forEach { p ->
            array.put(JSONObject().apply {
                put("id", p.id)
                put("name", p.name)
                put("url", p.url)
                put("domains", JSONArray(p.domains))
                put("detectedPlatforms", JSONArray(p.detectedPlatforms))
                put("enabled", p.enabled)
                put("cookieCount", p.cookieCount)
                put("validCookieCount", p.validCookieCount)
                put("expiredCookieCount", p.expiredCookieCount)
                put("earliestExpiry", p.earliestExpiry)
                put("validityStatus", p.validityStatus)
                put("onlineStatus", p.onlineStatus)
                put("onlineDetail", p.onlineDetail)
                put("checkedAt", p.checkedAt)
                put("updatedAt", p.updatedAt)
            })
        }
        editor.putString(KEY_INDEX, array.toString())
    }

    private fun dataKey(id: String) = "cookie_data_$id"

    companion object {
        private const val PREFS_NAME = "omni_custom_cookies_v1"
        private const val KEY_INDEX = "index_json"
        private const val MAX_BYTES = 2 * 1024 * 1024
        private const val EXPIRING_SOON_SEC = 7L * 24 * 3600

        private val PLATFORM_HOST_MAP = listOf(
            "YouTube" to listOf("youtube.com", "youtu.be"),
            "X (Twitter)" to listOf("x.com", "twitter.com"),
            "哔哩哔哩" to listOf("bilibili.com"),
            "抖音" to listOf("douyin.com", "iesdouyin.com"),
            "快手" to listOf("kuaishou.com", "chenzhongtech.com"),
            "小红书" to listOf("xiaohongshu.com", "rednote.com"),
            "微博" to listOf("weibo.com", "weibo.cn"),
            "Pixiv" to listOf("pixiv.net"),
            "Instagram" to listOf("instagram.com"),
            "Facebook" to listOf("facebook.com"),
            "TikTok" to listOf("tiktok.com"),
            "Pinterest" to listOf("pinterest.com"),
            "Reddit" to listOf("reddit.com"),
            "小黑盒" to listOf("xiaoheihe.cn", "heybox.cn"),
            "Twitch" to listOf("twitch.tv"),
            "西瓜视频" to listOf("ixigua.com"),
            "优酷" to listOf("youku.com"),
            "爱奇艺" to listOf("iqiyi.com", "iq.com"),
            "AcFun" to listOf("acfun.cn"),
            "Vimeo" to listOf("vimeo.com"),
            "SoundCloud" to listOf("soundcloud.com"),
            "Niconico" to listOf("nicovideo.jp")
        )

        @Volatile private var instance: CustomCookieRepository? = null
        fun currentOrNull(): CustomCookieRepository? = instance
        fun getInstance(context: Context): CustomCookieRepository =
            instance ?: synchronized(this) { instance ?: CustomCookieRepository(context).also { instance = it } }

        internal fun inspectContent(rawText: String, targetUrl: String, customName: String = "", nowMs: Long = System.currentTimeMillis()): CustomCookieInspection {
            require(rawText.isNotBlank()) { "Cookie 内容为空" }
            require(rawText.toByteArray(Charsets.UTF_8).size <= MAX_BYTES) { "Cookie 文件超过 2 MB 上限" }
            val cleanUrl = normalizeUrl(targetUrl)
            val nowSec = nowMs / 1000L
            val looksNetscape = rawText.lineSequence().any { it.contains('\t') && !it.trimStart().startsWith("# ") }
            val (rows, expiredCount) = if (looksNetscape) {
                parseAnyDomainNetscape(rawText, nowMs)
            } else {
                val host = runCatching { URI(cleanUrl).host?.lowercase(Locale.ROOT)?.trimStart('.') }.getOrNull()
                    ?.takeIf { it.contains('.') }
                    ?: error("粘贴 Cookie 请求头时请填写目标站点 URL 或域名")
                val rootDomain = registrableDomain(host)
                val pairs = CookieHeaderParser.parse(rawText).filterNot { (k, _) ->
                    SessionCookieHygiene.isTransientWafCookie(k)
                }
                require(pairs.isNotEmpty()) { "未解析出有效的 Cookie 键值对" }
                val exp = nowSec + 365L * 24 * 3600
                pairs.map { (k, v) ->
                    NetscapeCookies.CookieRow(
                        domain = rootDomain,
                        includeSubdomains = true,
                        path = "/",
                        secure = true,
                        expiresAt = exp,
                        name = k,
                        value = v,
                        httpOnly = !SessionCookieHygiene.isJsReadableCsrfCookie(k)
                    )
                } to 0
            }
            val total = rows.size + expiredCount
            require(total > 0) { "未解析出有效 Cookie 条目" }
            require(rows.isNotEmpty()) { "Cookie 已全部过期" }
            val domains = rows.map { it.domain }.distinct().sorted()
            val platforms = detectPlatforms(domains)
            val earliest = rows.mapNotNull { it.expiresAt.takeIf { exp -> exp > 0L } }.minOrNull() ?: 0L
            val validity = when {
                earliest > 0L && earliest - nowSec <= EXPIRING_SOON_SEC -> "EXPIRING_SOON"
                else -> "VALID"
            }
            val resolvedUrl = cleanUrl.ifBlank { "https://${domains.first()}/" }
            val resolvedName = sanitizeName(customName)
                .ifBlank { platforms.firstOrNull() ?: domains.first() }
            return CustomCookieInspection(
                name = resolvedName,
                url = resolvedUrl,
                domains = domains,
                detectedPlatforms = platforms,
                rows = rows,
                cookieCount = total,
                validCookieCount = rows.size,
                expiredCookieCount = expiredCount,
                earliestExpiry = earliest,
                validityStatus = validity
            )
        }

        internal fun parseAnyDomainNetscape(text: String, nowMs: Long = System.currentTimeMillis()): Pair<List<NetscapeCookies.CookieRow>, Int> {
            val rows = linkedMapOf<String, NetscapeCookies.CookieRow>()
            var expired = 0
            text.lineSequence().forEach { rawLine ->
                val line = rawLine.trim('\r')
                if (line.isBlank()) return@forEach
                val httpOnly = line.startsWith("#HttpOnly_")
                if (line.startsWith("#") && !httpOnly) return@forEach
                val payload = if (httpOnly) line.removePrefix("#HttpOnly_") else line
                val parts = payload.split('\t')
                if (parts.size != 7 || parts.any { it.contains('\r') || it.contains('\n') || it.contains('\u0000') }) return@forEach
                val domain = parts[0].trim().removePrefix(".").lowercase(Locale.ROOT)
                if (domain.isBlank() || !domain.contains('.')) return@forEach
                val name = parts[5].trim()
                if (name.isBlank()) return@forEach
                val expiresAt = parts[4].trim().toLongOrNull() ?: 0L
                if (expiresAt > 0 && expiresAt * 1000L < nowMs) {
                    expired++
                    return@forEach
                }
                val row = NetscapeCookies.CookieRow(
                    domain = domain,
                    includeSubdomains = parts[1].equals("TRUE", ignoreCase = true),
                    path = parts[2].ifBlank { "/" },
                    secure = parts[3].equals("TRUE", ignoreCase = true),
                    expiresAt = expiresAt,
                    name = name,
                    value = parts[6],
                    httpOnly = httpOnly
                )
                rows["${row.domain}|${row.path}|${row.name}"] = row
            }
            return rows.values.toList() to expired
        }

        internal fun bestDomainScore(host: String, domains: List<String>): Int {
            val normalizedHost = host.lowercase(Locale.ROOT).trimStart('.')
            var best = 0
            domains.forEach { raw ->
                val d = raw.lowercase(Locale.ROOT).trimStart('.')
                val score = when {
                    normalizedHost == d -> 1000 + d.length
                    normalizedHost.endsWith(".$d") -> d.length
                    else -> 0
                }
                if (score > best) best = score
            }
            return best
        }

        private fun detectPlatforms(domains: List<String>): List<String> =
            PLATFORM_HOST_MAP.filter { (_, hosts) ->
                domains.any { d -> hosts.any { h -> d == h || d.endsWith(".$h") } }
            }.map { it.first }

        private fun normalizeUrl(raw: String): String {
            val trimmed = raw.trim()
            if (trimmed.isBlank()) return ""
            val withScheme = if (trimmed.startsWith("http://", true) || trimmed.startsWith("https://", true)) trimmed else "https://$trimmed"
            val uri = runCatching { URI(withScheme) }.getOrNull() ?: return ""
            return if (!uri.host.isNullOrBlank()) withScheme else ""
        }

        private fun registrableDomain(host: String): String {
            val parts = host.split('.').filter { it.isNotBlank() }
            if (parts.size <= 2) return host
            val tail2 = parts.takeLast(2).joinToString(".")
            val multiPartTld = setOf("co.uk", "com.cn", "net.cn", "org.cn", "co.jp", "ne.jp", "com.tw", "com.hk")
            return if (tail2 in multiPartTld && parts.size >= 3) parts.takeLast(3).joinToString(".") else tail2
        }

        private fun sanitizeName(name: String): String =
            name.replace(Regex("[\\u0000-\\u001F\\u007F]"), "").trim().take(60)
    }
}
