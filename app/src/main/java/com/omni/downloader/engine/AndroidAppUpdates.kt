package com.omni.downloader.engine

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.core.content.FileProvider
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.net.URI
import java.security.MessageDigest
import java.util.Locale
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONArray

internal data class AndroidAppUpdate(
    val version: String,
    val releaseUrl: String,
    val downloadUrl: String = "",
    val assetName: String = "",
    val sizeBytes: Long = 0L,
    val sha256: String = ""
)

internal sealed interface AppUpdateState {
    data object Idle : AppUpdateState
    data object Checking : AppUpdateState
    data object UpToDate : AppUpdateState
    data class Available(val update: AndroidAppUpdate) : AppUpdateState
    data class Downloading(
        val update: AndroidAppUpdate,
        val progress: Float,
        val downloadedBytes: Long,
        val totalBytes: Long
    ) : AppUpdateState
    data class ReadyToInstall(val update: AndroidAppUpdate, val apkFile: File) : AppUpdateState
    data class Failed(val message: String, val releaseUrl: String? = null, val update: AndroidAppUpdate? = null) : AppUpdateState
}

internal enum class InstallLaunchResult {
    LAUNCHED,
    NEEDS_PERMISSION,
    FAILED
}

/** Compare Android asset versions; the release tag may describe a different platform. */
internal object AndroidAppUpdates {
    private const val releases = "https://github.com/baishu136/OmniDownloader/releases"
    private const val api = "https://api.github.com/repos/baishu136/OmniDownloader/releases?per_page=30"
    private const val PREFS_NAME = "android_app_update"
    private const val UPDATES_SUBDIR = "updates"
    private const val MAX_APK_BYTES = 250L * 1024L * 1024L
    internal val AUTO_CHECK_COOLDOWN_MS = TimeUnit.DAYS.toMillis(1)

    private val versionPattern = Regex("""v?(\d+)\.(\d+)(?:\.(\d+))?""")
    private val apkPattern = Regex("""OmniDownloader-v?(\d+\.\d+(?:\.\d+)?)(?:-(arm64-v8a|armeabi-v7a|x86_64|x86|universal))?(?:-release)?\.apk""")
    private val abis = setOf("arm64-v8a", "armeabi-v7a", "x86_64", "x86")
    private val sha256HexPattern = Regex("""^[0-9a-fA-F]{64}$""")
    private val mutex = Mutex()

    private val _state = MutableStateFlow<AppUpdateState>(AppUpdateState.Idle)
    val state: StateFlow<AppUpdateState> = _state.asStateFlow()

    private val checkClient = OkHttpClient.Builder()
        .proxySelector(NetworkProxy)
        .callTimeout(10, TimeUnit.SECONDS)
        .build()

    private val downloadClient = OkHttpClient.Builder()
        .proxySelector(NetworkProxy)
        .followRedirects(true)
        .followSslRedirects(true)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .callTimeout(10, TimeUnit.MINUTES)
        .build()

    /** 兼容既有启动自动检测调用；根据 `autoDownload` 决定是否后台拉取 APK。 */
    suspend fun checkAutomatically(
        context: Context,
        autoDownload: Boolean = false
    ): AndroidAppUpdate? = checkAndMaybeDownload(
        context = context,
        force = false,
        autoDownload = autoDownload
    )

    suspend fun checkAndMaybeDownload(
        context: Context,
        force: Boolean,
        autoDownload: Boolean
    ): AndroidAppUpdate? = withContext(Dispatchers.IO) {
        mutex.withLock {
            val appContext = context.applicationContext
            val installed = runCatching {
                appContext.packageManager.getPackageInfo(appContext.packageName, 0).versionName
            }.getOrNull() ?: return@withLock null
            val preferences = appContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            val now = System.currentTimeMillis()
            val previous = preferences.getLong("checked_at_$installed", 0L)
            if (!force && !shouldRunAutoCheck(previous, now, AUTO_CHECK_COOLDOWN_MS)) {
                val existing = (_state.value as? AppUpdateState.ReadyToInstall)?.update
                    ?: (_state.value as? AppUpdateState.Available)?.update
                return@withLock existing
            }

            _state.value = AppUpdateState.Checking
            val update = try {
                val request = Request.Builder().url(api)
                    .header("Accept", "application/vnd.github+json")
                    .build()
                checkClient.newCall(request).execute().use { response ->
                    if (!response.isSuccessful) throw IOException("Update check HTTP ${response.code}")
                    val body = response.body?.string() ?: throw IOException("Empty release response")
                    select(JSONArray(body), installed, Build.SUPPORTED_ABIS.toSet())
                }
            } catch (e: Exception) {
                if (force) {
                    _state.value = AppUpdateState.Failed(e.message ?: "HTTP error")
                } else {
                    _state.value = AppUpdateState.Idle
                }
                throw e
            }

            preferences.edit().putLong("checked_at_$installed", now).apply()
            if (update == null) {
                cleanupUpdatesDir(appContext, keepFile = null)
                _state.value = AppUpdateState.UpToDate
                return@withLock null
            }

            val cached = findValidCachedApk(appContext, update)
            if (cached != null) {
                _state.value = AppUpdateState.ReadyToInstall(update, cached)
                return@withLock update
            }

            if (autoDownload && update.downloadUrl.isNotBlank()) {
                try {
                    val file = downloadApkLocked(appContext, update)
                    _state.value = AppUpdateState.ReadyToInstall(update, file)
                } catch (e: Exception) {
                    _state.value = AppUpdateState.Failed(
                        message = e.message ?: "Download failed",
                        releaseUrl = update.releaseUrl,
                        update = update
                    )
                }
            } else {
                _state.value = AppUpdateState.Available(update)
            }
            update
        }
    }

    suspend fun downloadUpdate(context: Context, update: AndroidAppUpdate): Result<File> = withContext(Dispatchers.IO) {
        mutex.withLock {
            runCatching {
                val appContext = context.applicationContext
                findValidCachedApk(appContext, update)?.let { cached ->
                    _state.value = AppUpdateState.ReadyToInstall(update, cached)
                    return@runCatching cached
                }
                val file = downloadApkLocked(appContext, update)
                _state.value = AppUpdateState.ReadyToInstall(update, file)
                file
            }.onFailure { err ->
                _state.value = AppUpdateState.Failed(
                    message = err.message ?: "Download failed",
                    releaseUrl = update.releaseUrl,
                    update = update
                )
            }
        }
    }

    private fun downloadApkLocked(context: Context, update: AndroidAppUpdate): File {
        require(isTrustedDownloadUrl(update.downloadUrl)) { "Untrusted update download URL" }
        val dir = File(context.cacheDir, UPDATES_SUBDIR).apply { mkdirs() }
        val safeName = sanitizeAssetName(update.assetName.ifBlank { "OmniDownloader-${update.version}.apk" })
        val target = File(dir, safeName)
        val part = File(dir, "$safeName.part")
        if (part.exists()) part.delete()

        _state.value = AppUpdateState.Downloading(update, 0f, 0L, update.sizeBytes.coerceAtLeast(0L))

        var currentUrl = update.downloadUrl
        val noRedirectClient = downloadClient.newBuilder().followRedirects(false).followSslRedirects(false).build()
        try {
            var response: okhttp3.Response? = null
            for (hop in 0 until 5) {
                require(isTrustedDownloadUrl(currentUrl)) { "Untrusted update redirect URL" }
                val request = Request.Builder().url(currentUrl)
                    .header("Accept", "application/octet-stream")
                    .build()
                val resp = noRedirectClient.newCall(request).execute()
                if (resp.code in setOf(301, 302, 303, 307, 308)) {
                    val loc = resp.header("Location")
                    val resolved = loc?.let { resp.request.url.resolve(it)?.toString() }
                    resp.close()
                    if (resolved.isNullOrBlank()) throw IOException("Empty update redirect location")
                    currentUrl = resolved
                    continue
                }
                response = resp
                break
            }
            val finalResponse = response ?: throw IOException("Too many update redirects")
            finalResponse.use { resp ->
                if (!resp.isSuccessful) throw IOException("APK download HTTP ${resp.code}")
                if (!isTrustedDownloadUrl(resp.request.url.toString())) {
                    throw IOException("Untrusted update redirect URL")
                }
                val body = resp.body ?: throw IOException("Empty APK response")
                val declaredTotal = body.contentLength().takeIf { it > 0 } ?: update.sizeBytes.coerceAtLeast(0L)
                if (declaredTotal > MAX_APK_BYTES) throw IOException("APK exceeds size safety limit")

                val digest = MessageDigest.getInstance("SHA-256")
                var downloaded = 0L
                var lastEmitMs = 0L
                body.byteStream().use { input ->
                    FileOutputStream(part).use { output ->
                        val buffer = ByteArray(64 * 1024)
                        while (true) {
                            val read = input.read(buffer)
                            if (read < 0) break
                            downloaded += read
                            if (downloaded > MAX_APK_BYTES) throw IOException("APK exceeds size safety limit")
                            output.write(buffer, 0, read)
                            digest.update(buffer, 0, read)
                            val now = System.currentTimeMillis()
                            if (now - lastEmitMs >= 120L) {
                                lastEmitMs = now
                                val progress = if (declaredTotal > 0L) {
                                    (downloaded.toFloat() / declaredTotal.toFloat()).coerceIn(0f, 1f)
                                } else 0f
                                _state.value = AppUpdateState.Downloading(update, progress, downloaded, declaredTotal)
                            }
                        }
                        output.flush()
                    }
                }
                if (downloaded <= 0L) throw IOException("Downloaded APK is empty")
                if (!hasZipMagic(part)) throw IOException("Downloaded file is not a valid APK")

                // 强制校验 Release 提供的 SHA-256，防止缺失摘要被绕过完整性校验
                if (update.sha256.isBlank()) {
                    throw IOException("Release metadata missing required APK SHA-256")
                }
                val actualSha256 = digest.digest().joinToString("") { "%02x".format(it) }
                if (!actualSha256.equals(update.sha256, ignoreCase = true)) {
                    throw IOException("APK SHA-256 mismatch")
                }

                verifyPackageIdentity(context, part)

                if (target.exists()) target.delete()
                if (!part.renameTo(target)) {
                    part.copyTo(target, overwrite = true)
                    part.delete()
                }
                cleanupUpdatesDir(context, keepFile = target)
                return target
            }
        } catch (e: Exception) {
            part.delete()
            throw e
        }
    }

    private fun findValidCachedApk(context: Context, update: AndroidAppUpdate): File? {
        val dir = File(context.cacheDir, UPDATES_SUBDIR)
        val safeName = sanitizeAssetName(update.assetName.ifBlank { "OmniDownloader-${update.version}.apk" })
        val file = File(dir, safeName)
        if (!file.isFile || file.length() <= 0L) return null
        if (update.sizeBytes > 0L && file.length() != update.sizeBytes) {
            file.delete()
            return null
        }
        if (!hasZipMagic(file)) {
            file.delete()
            return null
        }
        if (update.sha256.isBlank()) {
            file.delete()
            return null
        }
        val actual = runCatching { computeSha256(file) }.getOrNull()
        if (actual == null || !actual.equals(update.sha256, ignoreCase = true)) {
            file.delete()
            return null
        }
        return if (runCatching { verifyPackageIdentity(context, file) }.isSuccess) file else {
            file.delete()
            null
        }
    }

    @Suppress("DEPRECATION")
    private fun signingDigests(info: android.content.pm.PackageInfo): Set<String> {
        val sigs: Array<android.content.pm.Signature> = if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.P) {
            val signingInfo = info.signingInfo ?: return emptySet()
            if (signingInfo.hasMultipleSigners()) signingInfo.apkContentsSigners else signingInfo.signingCertificateHistory
        } else {
            info.signatures ?: emptyArray()
        }
        return sigs.map { sig ->
            MessageDigest.getInstance("SHA-256").digest(sig.toByteArray()).joinToString("") { "%02x".format(it) }
        }.toSet()
    }

    @Suppress("DEPRECATION")
    private fun verifyPackageIdentity(context: Context, apkFile: File) {
        val flags = if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.P) {
            android.content.pm.PackageManager.GET_SIGNING_CERTIFICATES
        } else {
            android.content.pm.PackageManager.GET_SIGNATURES
        }
        val info = context.packageManager.getPackageArchiveInfo(apkFile.absolutePath, flags)
            ?: throw IOException("Unable to parse downloaded APK")
        if (info.packageName != context.packageName) {
            throw IOException("APK package mismatch: ${info.packageName}")
        }
        val installed = context.packageManager.getPackageInfo(context.packageName, flags)
        val installedSigs = signingDigests(installed)
        val apkSigs = signingDigests(info)
        if (installedSigs.isNotEmpty() && apkSigs.isNotEmpty() && (installedSigs intersect apkSigs).isEmpty()) {
            throw IOException("APK signing certificate mismatch")
        }
    }

    private fun cleanupUpdatesDir(context: Context, keepFile: File?) {
        val dir = File(context.cacheDir, UPDATES_SUBDIR)
        if (!dir.isDirectory) return
        dir.listFiles()?.forEach { f ->
            if (keepFile == null || f.absolutePath != keepFile.absolutePath) {
                f.delete()
            }
        }
    }

    fun launchInstaller(context: Context, apkFile: File): InstallLaunchResult {
        if (!apkFile.isFile || apkFile.length() <= 0L) return InstallLaunchResult.FAILED
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !context.packageManager.canRequestPackageInstalls()) {
            val settingsIntent = Intent(
                Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                Uri.parse("package:${context.packageName}")
            ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            return try {
                context.startActivity(settingsIntent)
                InstallLaunchResult.NEEDS_PERMISSION
            } catch (_: ActivityNotFoundException) {
                InstallLaunchResult.FAILED
            }
        }
        return try {
            val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, "application/vnd.android.package-archive")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            context.startActivity(intent)
            InstallLaunchResult.LAUNCHED
        } catch (_: Exception) {
            InstallLaunchResult.FAILED
        }
    }

    internal fun shouldRunAutoCheck(previousMs: Long, nowMs: Long, cooldownMs: Long): Boolean {
        if (previousMs <= 0L || nowMs < previousMs) return true
        return nowMs - previousMs >= cooldownMs
    }

    internal fun isTrustedDownloadUrl(rawUrl: String): Boolean {
        val uri = runCatching { URI(rawUrl.trim()) }.getOrNull() ?: return false
        if (!uri.scheme.equals("https", ignoreCase = true)) return false
        val host = uri.host?.lowercase(Locale.ROOT) ?: return false
        return host == "github.com" || host.endsWith(".githubusercontent.com")
    }

    internal fun sanitizeAssetName(rawName: String): String {
        val leaf = rawName.substringAfterLast('/').substringAfterLast('\\')
        val clean = leaf.replace(Regex("[^A-Za-z0-9._-]"), "_").trim('.')
        val withExt = if (clean.lowercase(Locale.ROOT).endsWith(".apk")) clean else "$clean.apk"
        return withExt.ifBlank { "OmniDownloader-update.apk" }.take(120)
    }

    internal fun parseSha256Digest(rawDigest: String): String {
        val clean = rawDigest.trim().removePrefix("sha256:").removePrefix("SHA256:")
        return if (sha256HexPattern.matches(clean)) clean.lowercase(Locale.ROOT) else ""
    }

    private fun hasZipMagic(file: File): Boolean = runCatching {
        file.inputStream().use { input ->
            val header = ByteArray(4)
            input.read(header) == 4 &&
                header[0] == 0x50.toByte() &&
                header[1] == 0x4B.toByte() &&
                header[2] == 0x03.toByte() &&
                header[3] == 0x04.toByte()
        }
    }.getOrDefault(false)

    private fun computeSha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    internal fun select(releasesJson: JSONArray, installedVersion: String, deviceAbis: Set<String>): AndroidAppUpdate? {
        val installed = Version.parse(installedVersion) ?: return null
        var newest = installed
        var bestSpecificity = -1
        var update: AndroidAppUpdate? = null
        for (index in 0 until releasesJson.length()) {
            val release = releasesJson.optJSONObject(index) ?: continue
            if (release.optBoolean("draft") || release.optBoolean("prerelease")) continue
            val tag = release.optString("tag_name")
            val tagVersion = Version.parse(tag) ?: continue
            val assets = release.optJSONArray("assets") ?: continue
            for (assetIndex in 0 until assets.length()) {
                val asset = assets.optJSONObject(assetIndex) ?: continue
                if (asset.optString("state") != "uploaded") continue
                val name = asset.optString("name")
                val match = apkPattern.matchEntire(name) ?: continue
                val apkVersion = Version.parse(match.groupValues[1]) ?: continue
                // Android 从 1.0 重新独立编号后，避免将旧的 1.7.x 多平台发布误报为新版。
                if (installed.major == 1 && installed.minor == 0 && apkVersion.major == 1 && apkVersion.minor == 7) continue
                val declaredAbi = match.groupValues[2]
                if (declaredAbi in abis && declaredAbi !in deviceAbis) continue
                // 优先选择与设备 ABI 精确匹配的安装包，其次才是 universal
                val specificity = when {
                    declaredAbi in deviceAbis -> 2
                    declaredAbi == "universal" -> 1
                    else -> 0
                }
                if (apkVersion <= installed) continue
                if (apkVersion < newest) continue
                if (apkVersion == newest && specificity <= bestSpecificity) continue
                newest = apkVersion
                bestSpecificity = specificity
                val rawUrl = asset.optString("browser_download_url")
                val safeDownloadUrl = if (isTrustedDownloadUrl(rawUrl)) rawUrl else ""
                update = AndroidAppUpdate(
                    version = match.groupValues[1],
                    releaseUrl = "$releases/tag/$tag",
                    downloadUrl = safeDownloadUrl,
                    assetName = name,
                    sizeBytes = asset.optLong("size", 0L).coerceAtLeast(0L),
                    sha256 = parseSha256Digest(asset.optString("digest"))
                )
            }
            if (tagVersion == Version(1, 0, 0) && installed >= Version(1, 0, 0)) break
        }
        return update
    }

    private data class Version(val major: Int, val minor: Int, val patch: Int) : Comparable<Version> {
        override fun compareTo(other: Version) = compareValuesBy(this, other, Version::major, Version::minor, Version::patch)

        companion object {
            fun parse(value: String): Version? {
                val match = versionPattern.matchEntire(value) ?: return null
                return Version(
                    match.groupValues[1].toIntOrNull() ?: return null,
                    match.groupValues[2].toIntOrNull() ?: return null,
                    match.groupValues[3].ifEmpty { "0" }.toIntOrNull() ?: return null,
                )
            }
        }
    }
}
