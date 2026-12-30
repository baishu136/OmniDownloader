package com.omni.downloader.engine

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

class DownloadDirectoryTest {
    @get:Rule
    val tempFolder = TemporaryFolder()

    @Test
    fun defaultDirectoryPreviewDoesNotCreateStorage() {
        val downloads = File(tempFolder.root, "Download")

        val preview = DownloadEngine.defaultDownloadDirectory(downloads)

        assertEquals(File(downloads, "OmniDownloader"), preview)
        assertFalse(downloads.exists())
    }
}
