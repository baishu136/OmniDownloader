package com.omni.downloader.ui.theme

import android.app.Activity
import android.content.Context
import android.content.res.Resources
import android.os.Build
import com.omni.downloader.R

/** Read just the launch preference; avoid constructing settings, accounts or download services. */
internal object LaunchTheme {
    fun readMode(context: Context): String = context
        .getSharedPreferences("omni_downloader_prefs", Context.MODE_PRIVATE)
        .getString("key_theme_mode", "system").let { normalize(it) }

    fun normalize(mode: String?): String = mode.takeIf { it in setOf("light", "dark") } ?: "system"

    fun startingStyle(mode: String): Int = when (normalize(mode)) {
        "light" -> R.style.Theme_OmniDownloader_Starting_Light
        "dark" -> R.style.Theme_OmniDownloader_Starting_Dark
        else -> R.style.Theme_OmniDownloader_Starting
    }

    fun contentStyle(mode: String): Int = when (normalize(mode)) {
        "light" -> R.style.Theme_OmniDownloader_Light
        "dark" -> R.style.Theme_OmniDownloader_Dark
        else -> R.style.Theme_OmniDownloader
    }

    fun persistForNextLaunch(activity: Activity, @Suppress("UNUSED_PARAMETER") mode: String) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            // 仅清除旧版本曾写入系统层的自定义 Splash 主题覆盖（该记录仅随清除数据重置，
            // 部分 Android 12+ 定制系统会在二次启动时跳过退出回调导致白屏），不再重复写入。
            runCatching { activity.splashScreen.setSplashScreenTheme(Resources.ID_NULL) }
        }
    }
}
