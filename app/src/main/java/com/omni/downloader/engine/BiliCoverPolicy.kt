package com.omni.downloader.engine

/** A part's first_frame is a preview frame, not the uploader's archive cover. */
internal object BiliCoverPolicy {
    fun thumbnail(archiveCover: String, firstFrame: String = ""): String {
        val source = archiveCover.ifBlank { firstFrame }
        return if (source.startsWith("//")) "https:$source" else source
    }
}
