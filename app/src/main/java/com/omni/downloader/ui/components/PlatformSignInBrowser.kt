package com.omni.downloader.ui.components

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.browser.customtabs.CustomTabsClient
import androidx.browser.customtabs.CustomTabsIntent

/** Start at a known site, never replay a WebView OAuth URL, its state or its headers.
 * Leave the user's normal browser profile in charge of the Google session. */
internal object PlatformSignInBrowser {
    fun entryPoint(platform: String, manageGoogle: Boolean): Uri =
        Uri.parse(if (manageGoogle) "https://accounts.google.com/" else loginConfigFor(platform).startUrl)

    fun tabIntent(uri: Uri, browser: String): Intent =
        CustomTabsIntent.Builder().setShowTitle(true).build().intent.apply {
            data = uri
            setPackage(browser)
        }

    fun fallbackIntent(uri: Uri) = Intent(Intent.ACTION_VIEW, uri).apply {
        selector = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_APP_BROWSER)
    }

    fun open(context: Context, platform: String, manageGoogle: Boolean): Boolean {
        val uri = entryPoint(platform, manageGoogle)
        val preferred = CustomTabsClient.getPackageName(context, emptyList())
        // Do not silently switch to a different browser profile if the default
        // browser lacks a Custom Tabs service.
        return launch(preferred, { context.startActivity(tabIntent(uri, it)) },
            { context.startActivity(fallbackIntent(uri)) })
    }

    internal fun launch(provider: String?, tab: (String) -> Unit, fallback: () -> Unit): Boolean {
        fun attempt(start: () -> Unit): Boolean = try {
            start()
            true
        } catch (_: ActivityNotFoundException) {
            false
        } catch (_: SecurityException) {
            false
        }
        return (provider != null && attempt { tab(provider) }) || attempt(fallback)
    }
}
