package com.omni.downloader.data.repository

/** Local evidence only. No background requests to validate a session. */
internal object PlatformSessionPolicy {
    val youtubeMarkers = setOf("SID", "SAPISID", "__Secure-1PSID", "__Secure-3PSID",
        "__Secure-1PAPISID", "__Secure-3PAPISID")
    val xMarkers = setOf("auth_token", "ct0")

    fun usable(platform: String, rows: List<NetscapeCookies.CookieRow>): Boolean {
        val present = rows.filter { it.value.isNotBlank() }
        if (present.isEmpty()) return false
        return when (platform) {
            SessionPlatforms.X -> {
                // Do not assemble a purported session from two different cookie jars.
                SessionPlatforms.domainsFor(platform).any { domain ->
                    val names = present.filter { it.domain == domain && it.path == "/" }.map { it.name }
                    names.containsAll(xMarkers)
                }
            }
            SessionPlatforms.YOUTUBE -> present.any {
                it.domain in setOf("youtube.com", "www.youtube.com", "m.youtube.com") &&
                    it.path == "/" && it.name in youtubeMarkers
            }
            "Instagram" -> present.any { it.name == "sessionid" }
            "TikTok" -> present.any { it.name in setOf("sessionid", "sessionid_ss", "sid_tt", "sid_guard", "uid_tt") }
            "Facebook" -> present.any { it.name == "c_user" } && present.any { it.name == "xs" }
            "哔哩哔哩" -> present.any { it.name == "SESSDATA" }
            SessionPlatforms.XHS -> present.any { it.name == "web_session" }
            SessionPlatforms.WEIBO -> present.any { it.name == "SUB" }
            SessionPlatforms.REDDIT -> present.any { it.name == "reddit_session" || it.name == "token_v2" }
            SessionPlatforms.TWITCH -> present.any { it.name == "auth-token" }
            else -> true // Sites without dependable login markers retain manual confirmation.
        }
    }
}
