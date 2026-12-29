package com.omni.downloader.data.repository

import android.content.Context
import android.content.SharedPreferences
import com.omni.downloader.data.model.RelaySite
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.util.Locale

class SettingsRepository private constructor(context: Context) {

    private val prefs: SharedPreferences =
        context.getSharedPreferences("omni_downloader_prefs", Context.MODE_PRIVATE)

    private val json = Json {
        ignoreUnknownKeys = true
        isLenient = true
        coerceInputValues = true
    }

    private val _proxyUrl = MutableStateFlow(prefs.getString(KEY_PROXY_URL, "") ?: "")
    val proxyUrl: StateFlow<String> = _proxyUrl.asStateFlow()

    private val _downloadPath = MutableStateFlow(prefs.getString(KEY_DOWNLOAD_PATH, "") ?: "")
    val downloadPath: StateFlow<String> = _downloadPath.asStateFlow()
    private val _followDefaultDownloadDir = MutableStateFlow(prefs.getBoolean(KEY_FOLLOW_DEFAULT_DIR, true))
    val followDefaultDownloadDir: StateFlow<Boolean> = _followDefaultDownloadDir.asStateFlow()
    fun setFollowDefaultDownloadDir(follow: Boolean) {
        _followDefaultDownloadDir.value = follow
        prefs.edit().putBoolean(KEY_FOLLOW_DEFAULT_DIR, follow).apply()
    }
    private val _videoDownloadPath = MutableStateFlow(prefs.getString(KEY_VIDEO_DOWNLOAD_PATH, "").orEmpty())
    val videoDownloadPath: StateFlow<String> = _videoDownloadPath.asStateFlow()
    fun setVideoDownloadPath(path: String) {
        val clean = path.trim()
        _videoDownloadPath.value = clean
        prefs.edit().putString(KEY_VIDEO_DOWNLOAD_PATH, clean).apply()
    }
    private val _imageDownloadPath = MutableStateFlow(prefs.getString(KEY_IMAGE_DOWNLOAD_PATH, "").orEmpty())
    val imageDownloadPath: StateFlow<String> = _imageDownloadPath.asStateFlow()
    fun setImageDownloadPath(path: String) {
        val clean = path.trim()
        _imageDownloadPath.value = clean
        prefs.edit().putString(KEY_IMAGE_DOWNLOAD_PATH, clean).apply()
    }
    private val _audioDownloadPath = MutableStateFlow(prefs.getString(KEY_AUDIO_DOWNLOAD_PATH, "").orEmpty())
    val audioDownloadPath: StateFlow<String> = _audioDownloadPath.asStateFlow()
    fun setAudioDownloadPath(path: String) {
        val clean = path.trim()
        _audioDownloadPath.value = clean
        prefs.edit().putString(KEY_AUDIO_DOWNLOAD_PATH, clean).apply()
    }
    private val _defaultVideoContainer = MutableStateFlow(normalizeContainer(prefs.getString(KEY_DEFAULT_VIDEO_CONTAINER, "mp4")))
    val defaultVideoContainer: StateFlow<String> = _defaultVideoContainer.asStateFlow()
    fun setDefaultVideoContainer(container: String) {
        val clean = normalizeContainer(container)
        _defaultVideoContainer.value = clean
        prefs.edit().putString(KEY_DEFAULT_VIDEO_CONTAINER, clean).apply()
    }
    private val _duplicatePolicy = MutableStateFlow(
        com.omni.downloader.engine.DuplicateFilePolicy.fromKey(prefs.getString(KEY_DUPLICATE_POLICY, "rename")).key
    )
    val duplicatePolicy: StateFlow<String> = _duplicatePolicy.asStateFlow()
    fun setDuplicatePolicy(policy: String) {
        val clean = com.omni.downloader.engine.DuplicateFilePolicy.fromKey(policy).key
        _duplicatePolicy.value = clean
        prefs.edit().putString(KEY_DUPLICATE_POLICY, clean).apply()
    }
    private val _accentColor = MutableStateFlow(normalizeAccentColor(prefs.getString(KEY_ACCENT_COLOR, "system")))
    val accentColor: StateFlow<String> = _accentColor.asStateFlow()
    fun setAccentColor(accent: String) {
        val clean = normalizeAccentColor(accent)
        _accentColor.value = clean
        prefs.edit().putString(KEY_ACCENT_COLOR, clean).apply()
    }
    private val _amoledEnabled = MutableStateFlow(prefs.getBoolean(KEY_AMOLED_ENABLED, false))
    val amoledEnabled: StateFlow<Boolean> = _amoledEnabled.asStateFlow()
    fun setAmoledEnabled(enabled: Boolean) {
        _amoledEnabled.value = enabled
        prefs.edit().putBoolean(KEY_AMOLED_ENABLED, enabled).apply()
    }
    private val _dynamicColorEnabled = MutableStateFlow(prefs.getBoolean(KEY_DYNAMIC_COLOR, false))
    val dynamicColorEnabled: StateFlow<Boolean> = _dynamicColorEnabled.asStateFlow()
    fun setDynamicColorEnabled(enabled: Boolean) {
        _dynamicColorEnabled.value = enabled
        prefs.edit().putBoolean(KEY_DYNAMIC_COLOR, enabled).apply()
    }
    private val _gifFps = MutableStateFlow(prefs.getInt(KEY_GIF_FPS, 15).coerceIn(5, 30))
    val gifFps: StateFlow<Int> = _gifFps.asStateFlow()
    fun setGifFps(fps: Int) {
        val clean = fps.coerceIn(5, 30)
        _gifFps.value = clean
        prefs.edit().putInt(KEY_GIF_FPS, clean).apply()
    }
    private val _gifMaxWidth = MutableStateFlow(prefs.getInt(KEY_GIF_MAX_WIDTH, 480).coerceIn(240, 1080))
    val gifMaxWidth: StateFlow<Int> = _gifMaxWidth.asStateFlow()
    fun setGifMaxWidth(width: Int) {
        val clean = width.coerceIn(240, 1080)
        _gifMaxWidth.value = clean
        prefs.edit().putInt(KEY_GIF_MAX_WIDTH, clean).apply()
    }
    private val _gifMaxDurationSec = MutableStateFlow(prefs.getInt(KEY_GIF_MAX_DURATION, 0).let { if (it <= 0) 0 else it.coerceIn(1, 120) })
    val gifMaxDurationSec: StateFlow<Int> = _gifMaxDurationSec.asStateFlow()
    fun setGifMaxDurationSec(seconds: Int) {
        val clean = if (seconds <= 0) 0 else seconds.coerceIn(1, 120)
        _gifMaxDurationSec.value = clean
        prefs.edit().putInt(KEY_GIF_MAX_DURATION, clean).apply()
    }
    private val _autoCheckAppUpdate = MutableStateFlow(prefs.getBoolean(KEY_AUTO_CHECK_APP_UPDATE, true))
    val autoCheckAppUpdate: StateFlow<Boolean> = _autoCheckAppUpdate.asStateFlow()
    fun setAutoCheckAppUpdate(enabled: Boolean) {
        _autoCheckAppUpdate.value = enabled
        prefs.edit().putBoolean(KEY_AUTO_CHECK_APP_UPDATE, enabled).apply()
    }
    private val _autoDownloadAppUpdate = MutableStateFlow(prefs.getBoolean(KEY_AUTO_DOWNLOAD_APP_UPDATE, true))
    val autoDownloadAppUpdate: StateFlow<Boolean> = _autoDownloadAppUpdate.asStateFlow()
    fun setAutoDownloadAppUpdate(enabled: Boolean) {
        _autoDownloadAppUpdate.value = enabled
        prefs.edit().putBoolean(KEY_AUTO_DOWNLOAD_APP_UPDATE, enabled).apply()
    }
    private val _autoUpdateEngine = MutableStateFlow(prefs.getBoolean(KEY_AUTO_UPDATE_ENGINE, true))
    val autoUpdateEngine: StateFlow<Boolean> = _autoUpdateEngine.asStateFlow()
    fun setAutoUpdateEngine(enabled: Boolean) {
        _autoUpdateEngine.value = enabled
        prefs.edit().putBoolean(KEY_AUTO_UPDATE_ENGINE, enabled).apply()
    }

    private val _homeRelayExpanded = MutableStateFlow(prefs.getBoolean(KEY_HOME_RELAY_EXPANDED, false))
    val homeRelayExpanded: StateFlow<Boolean> = _homeRelayExpanded.asStateFlow()

    fun setHomeRelayExpanded(expanded: Boolean) {
        _homeRelayExpanded.value = expanded
        prefs.edit().putBoolean(KEY_HOME_RELAY_EXPANDED, expanded).apply()
    }

    private val legacyPlainBilibiliCookie = prefs.getString(KEY_BILIBILI_COOKIE, "").orEmpty()
    private val _bilibiliCookie = MutableStateFlow(
        prefs.getString("bilibili_cookie_encrypted", null)?.let { SessionCrypto.decrypt(it) }
            ?: legacyPlainBilibiliCookie
    )
    val bilibiliCookie: StateFlow<String> = _bilibiliCookie.asStateFlow()

    private val _hasPromptedBilibiliLogin = MutableStateFlow(prefs.getBoolean(KEY_HAS_PROMPTED_BILIBILI_LOGIN, false))
    val hasPromptedBilibiliLogin: StateFlow<Boolean> = _hasPromptedBilibiliLogin.asStateFlow()

    private val _acceptedUserAgreementVersion = MutableStateFlow(prefs.getString(KEY_USER_AGREEMENT_VERSION, "").orEmpty())
    val acceptedUserAgreementVersion: StateFlow<String> = _acceptedUserAgreementVersion.asStateFlow()
    private val _acceptedUserAgreementHash = MutableStateFlow(prefs.getString(KEY_USER_AGREEMENT_HASH, "").orEmpty())
    val acceptedUserAgreementHash: StateFlow<String> = _acceptedUserAgreementHash.asStateFlow()

    fun acceptUserAgreement(version: String, sha256: String) {
        val cleanVersion = version.trim()
        val cleanHash = sha256.trim().lowercase(Locale.ROOT)
        _acceptedUserAgreementVersion.value = cleanVersion
        _acceptedUserAgreementHash.value = cleanHash
        prefs.edit()
            .putString(KEY_USER_AGREEMENT_VERSION, cleanVersion)
            .putString(KEY_USER_AGREEMENT_HASH, cleanHash)
            .apply()
    }

    private val _hasShownRelayCompatTip: MutableStateFlow<Boolean>
    val hasShownRelayCompatTip: StateFlow<Boolean>

    private val _relaySites: MutableStateFlow<List<RelaySite>>
    val relaySites: StateFlow<List<RelaySite>>

    private val _appLanguage: MutableStateFlow<String>
    val appLanguage: StateFlow<String>

    private val _themeMode = MutableStateFlow(
        prefs.getString(KEY_THEME_MODE, "system").takeIf { it in setOf("system", "light", "dark") } ?: "system"
    )
    val themeMode: StateFlow<String> = _themeMode.asStateFlow()

    private val _quickDownloadMultiPolicy = MutableStateFlow(
        normalizeQuickDownloadMultiPolicy(prefs.getString(KEY_QUICK_DOWNLOAD_MULTI_POLICY, QUICK_MULTI_ASK))
    )
    val quickDownloadMultiPolicy: StateFlow<String> = _quickDownloadMultiPolicy.asStateFlow()

    init {
        com.omni.downloader.engine.NetworkProxy.configuredUrl = _proxyUrl.value
        // 新版本配置规范迁移：仅在首次升级到版本 40 时清理旧版内置固定 ID，绝不误伤用户保存的任何网站
        val lastConfigVersion = prefs.getInt(KEY_APP_CONFIG_VERSION, 0)
        val initialSites: List<RelaySite>
        val compatTipShown: Boolean

        val savedSitesStr = prefs.getString(KEY_RELAY_SITES, null)
        val rawSites = if (!savedSitesStr.isNullOrBlank()) {
            try {
                json.decodeFromString<List<RelaySite>>(savedSitesStr)
            } catch (e: Exception) {
                e.printStackTrace()
                emptyList()
            }
        } else {
            emptyList()
        }

        if (lastConfigVersion < 40) {
            // 一次性迁移清理：仅针对历史版本写死的固定 ID 进行剔除
            val legacyPresetIds = setOf("snapany_bili", "x2twitter", "greenvideo", "twittersaver", "snapany_tiktok")
            val filteredSites = rawSites.filter { site -> site.id !in legacyPresetIds }

            val editor = prefs.edit()
            if (filteredSites.isEmpty()) {
                editor.remove(KEY_RELAY_SITES)
                compatTipShown = false
                editor.remove(KEY_HAS_SHOWN_RELAY_COMPAT_TIP)
            } else {
                try {
                    editor.putString(KEY_RELAY_SITES, json.encodeToString(filteredSites))
                } catch (ignored: Exception) {}
                compatTipShown = prefs.getBoolean(KEY_HAS_SHOWN_RELAY_COMPAT_TIP, true)
                editor.putBoolean(KEY_HAS_SHOWN_RELAY_COMPAT_TIP, compatTipShown)
            }
            editor.putInt(KEY_APP_CONFIG_VERSION, 40).commit()
            initialSites = filteredSites
        } else {
            // 正常启动：完整信任并读取用户本地存储的所有网站，绝不执行任何关键字黑名单过滤！
            compatTipShown = prefs.getBoolean(KEY_HAS_SHOWN_RELAY_COMPAT_TIP, false)
            initialSites = rawSites
        }

        _hasShownRelayCompatTip = MutableStateFlow(compatTipShown)
        hasShownRelayCompatTip = _hasShownRelayCompatTip.asStateFlow()

        _relaySites = MutableStateFlow(initialSites)
        relaySites = _relaySites.asStateFlow()

        val saved = prefs.getString(KEY_APP_LANGUAGE, null)
        val initial = if (saved.isNullOrBlank() || saved == "system") {
            getDefaultSystemLanguage()
        } else {
            saved
        }
        _appLanguage = MutableStateFlow(initial)
        appLanguage = _appLanguage.asStateFlow()

        // 仅在存在旧版明文 B站 Cookie 时执行一次加密迁移，避免每次启动在主线程阻塞调用 Keystore
        if (legacyPlainBilibiliCookie.isNotBlank()) {
            runCatching {
                prefs.edit()
                    .putString("bilibili_cookie_encrypted", SessionCrypto.encrypt(legacyPlainBilibiliCookie))
                    .remove(KEY_BILIBILI_COOKIE)
                    .apply()
            }
        }
        // 启动时自动注入保存的 B站 凭证
        com.omni.downloader.engine.BilibiliDirectExtractor.customUserCookie = _bilibiliCookie.value
    }

    fun setBilibiliCookie(cookie: String) {
        val clean = cookie.trim()
        _bilibiliCookie.value = clean
        prefs.edit().putString("bilibili_cookie_encrypted", SessionCrypto.encrypt(clean)).remove(KEY_BILIBILI_COOKIE).apply()
        com.omni.downloader.engine.BilibiliDirectExtractor.customUserCookie = clean
    }

    fun clearBilibiliCookie() {
        _bilibiliCookie.value = ""
        prefs.edit().remove(KEY_BILIBILI_COOKIE).remove("bilibili_cookie_encrypted").apply()
        com.omni.downloader.engine.BilibiliDirectExtractor.customUserCookie = ""
    }

    fun setProxyUrl(url: String) {
        val clean = com.omni.downloader.engine.ProxyConfiguration.parse(url)?.url.orEmpty()
        _proxyUrl.value = clean
        com.omni.downloader.engine.NetworkProxy.configuredUrl = clean
        prefs.edit().putString(KEY_PROXY_URL, clean).apply()
    }

    fun setDownloadPath(path: String) {
        val clean = path.trim()
        _downloadPath.value = clean
        prefs.edit().putString(KEY_DOWNLOAD_PATH, clean).apply()
    }

    fun resetDownloadPath() {
        _downloadPath.value = ""
        prefs.edit().remove(KEY_DOWNLOAD_PATH).apply()
    }

    fun setHasPromptedBilibiliLogin(prompted: Boolean = true) {
        _hasPromptedBilibiliLogin.value = prompted
        prefs.edit().putBoolean(KEY_HAS_PROMPTED_BILIBILI_LOGIN, prompted).apply()
    }

    fun setHasShownRelayCompatTip(shown: Boolean = true) {
        _hasShownRelayCompatTip.value = shown
        prefs.edit().putBoolean(KEY_HAS_SHOWN_RELAY_COMPAT_TIP, shown).apply()
    }

    fun setAppLanguage(language: String) {
        val clean = language.trim()
        _appLanguage.value = clean
        prefs.edit().putString(KEY_APP_LANGUAGE, clean).apply()
    }

    fun setThemeMode(mode: String) {
        val clean = mode.takeIf { it in setOf("system", "light", "dark") } ?: "system"
        _themeMode.value = clean
        prefs.edit().putString(KEY_THEME_MODE, clean).apply()
    }

    fun setQuickDownloadMultiPolicy(policy: String) {
        val clean = normalizeQuickDownloadMultiPolicy(policy)
        _quickDownloadMultiPolicy.value = clean
        prefs.edit().putString(KEY_QUICK_DOWNLOAD_MULTI_POLICY, clean).apply()
    }

    fun addRelaySite(site: RelaySite) {
        val current = _relaySites.value.toMutableList()
        current.removeAll {
            it.id == site.id || it.url.trim().equals(site.url.trim(), ignoreCase = true)
        }
        current.add(site)
        _relaySites.value = current
        saveRelaySites(current)
    }

    fun removeRelaySite(siteId: String) {
        val current = _relaySites.value.filter { it.id != siteId }
        _relaySites.value = current
        saveRelaySites(current)
    }

    private fun saveRelaySites(sites: List<RelaySite>) {
        try {
            if (sites.isEmpty()) {
                prefs.edit().remove(KEY_RELAY_SITES).commit()
            } else {
                val jsonStr = json.encodeToString(sites)
                prefs.edit().putString(KEY_RELAY_SITES, jsonStr).commit()
            }
        } catch (e: Exception) {
            e.printStackTrace()
        }
    }

    companion object {
        private const val KEY_PROXY_URL = "key_proxy_url"
        private const val KEY_HOME_RELAY_EXPANDED = "key_home_relay_expanded"
        private const val KEY_DOWNLOAD_PATH = "key_download_path"
        private const val KEY_FOLLOW_DEFAULT_DIR = "key_follow_default_dir"
        private const val KEY_VIDEO_DOWNLOAD_PATH = "key_video_download_path"
        private const val KEY_IMAGE_DOWNLOAD_PATH = "key_image_download_path"
        private const val KEY_AUDIO_DOWNLOAD_PATH = "key_audio_download_path"
        private const val KEY_DEFAULT_VIDEO_CONTAINER = "key_default_video_container"
        private const val KEY_DUPLICATE_POLICY = "key_duplicate_policy"
        private const val KEY_ACCENT_COLOR = "key_accent_color"
        private const val KEY_AMOLED_ENABLED = "key_amoled_enabled"
        private const val KEY_DYNAMIC_COLOR = "key_dynamic_color"
        private const val KEY_GIF_FPS = "key_gif_fps"
        private const val KEY_GIF_MAX_WIDTH = "key_gif_max_width"
        private const val KEY_GIF_MAX_DURATION = "key_gif_max_duration"
        private const val KEY_AUTO_CHECK_APP_UPDATE = "key_auto_check_app_update"
        private const val KEY_AUTO_DOWNLOAD_APP_UPDATE = "key_auto_download_app_update"
        private const val KEY_AUTO_UPDATE_ENGINE = "key_auto_update_engine"
        private const val KEY_BILIBILI_COOKIE = "key_bilibili_cookie"
        private const val KEY_HAS_PROMPTED_BILIBILI_LOGIN = "key_has_prompted_bilibili_login"
        private const val KEY_USER_AGREEMENT_VERSION = "key_user_agreement_version"
        private const val KEY_USER_AGREEMENT_HASH = "key_user_agreement_hash"
        private const val KEY_APP_LANGUAGE = "key_app_language"
        private const val KEY_THEME_MODE = "key_theme_mode"
        private const val KEY_QUICK_DOWNLOAD_MULTI_POLICY = "key_quick_download_multi_policy"
        const val QUICK_MULTI_ASK = "ask"
        const val QUICK_MULTI_SINGLE = "single"
        const val QUICK_MULTI_ALL = "all"

        fun normalizeQuickDownloadMultiPolicy(value: String?): String = when (value?.trim()?.lowercase(Locale.ROOT)) {
            QUICK_MULTI_SINGLE, QUICK_MULTI_ALL, QUICK_MULTI_ASK -> value.trim().lowercase(Locale.ROOT)
            else -> QUICK_MULTI_ASK
        }
        private const val KEY_RELAY_SITES = "key_relay_sites"
        private const val KEY_HAS_SHOWN_RELAY_COMPAT_TIP = "key_has_shown_relay_compat_tip"
        private const val KEY_APP_CONFIG_VERSION = "key_app_config_version"

        @Volatile
        private var INSTANCE: SettingsRepository? = null

        fun getDefaultSystemLanguage(): String {
            val defaultLocale = Locale.getDefault()
            val lang = defaultLocale.language.lowercase()
            val country = defaultLocale.country.uppercase()
            val script = defaultLocale.script.lowercase()

            return when {
                lang == "zh" && (country == "TW" || country == "HK" || country == "MO" || script.contains("hant")) -> "zh-TW"
                lang == "zh" -> "zh-CN"
                lang == "ja" -> "ja"
                lang == "en" -> "en"
                else -> "zh-CN"
            }
        }

        private fun normalizeContainer(value: String?): String = when (value?.trim()?.lowercase(Locale.ROOT)) {
            "mkv", "webm", "auto", "mp4" -> value.trim().lowercase(Locale.ROOT)
            else -> "mp4"
        }

        private fun normalizeAccentColor(value: String?): String {
            val raw = value?.trim().orEmpty()
            if (raw.isEmpty() || raw.equals("system", true) || raw.equals("auto", true)) return "system"
            val hex = if (raw.startsWith("#")) raw.substring(1) else raw
            val normalized = when (hex.length) {
                6 -> hex
                8 -> hex.substring(2)
                else -> return "system"
            }
            return if (Regex("^[0-9A-Fa-f]{6}$").matches(normalized)) "#${normalized.uppercase(Locale.ROOT)}" else "system"
        }

        fun getInstance(context: Context): SettingsRepository {
            return INSTANCE ?: synchronized(this) {
                INSTANCE ?: SettingsRepository(context.applicationContext).also { INSTANCE = it }
            }
        }
    }
}
