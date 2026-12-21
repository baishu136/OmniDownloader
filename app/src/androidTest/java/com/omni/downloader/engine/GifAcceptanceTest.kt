package com.omni.downloader.engine

import android.graphics.ImageDecoder
import android.graphics.drawable.AnimatedImageDrawable
import android.net.Uri
import android.os.Build
import androidx.test.platform.app.InstrumentationRegistry
import coil.imageLoader
import coil.request.ImageRequest
import coil.request.SuccessResult
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.repository.SettingsRepository
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/** Real bundled FFmpeg -> MediaStore -> Android and app GIF decoders. */
class GifAcceptanceTest {
    @Test fun retryOutputIsConvertedBeforeExport(): Unit = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        DownloadEngine.ensureInitialized(context).getOrThrow()
        for (extension in listOf("mp4", "gif")) {
            val input = File.createTempFile("retry-gif-", ".$extension", context.cacheDir)
            var output: File? = null
            try {
                input.writeBytes(InstrumentationRegistry.getInstrumentation().context.assets.open("quality-1080.mp4").use { it.readBytes() })
                output = DownloadEngine.prepareGifOutput(context, input)
                assertEquals("gif", output.extension)
                assertNotNull(GifInspector.inspect(output))
                assertNull(MediaVerifier.verifyGif(output))
                assertFalse(input.exists())
            } finally { input.delete(); output?.delete() }
        }
    }

    private val instrument get() = InstrumentationRegistry.getInstrumentation()

    private fun roundTrip(asset: String, suffix: String, preserveBytes: Boolean, kind: DownloadType = DownloadType.GIF): Unit = runBlocking {
        val context = instrument.targetContext
        val settings = SettingsRepository.getInstance(context)
        val oldPath = settings.downloadPath.value
        val bytes = instrument.context.assets.open(asset).use { it.readBytes() }
        val server = ServerSocket(0, 10, InetAddress.getByName("127.0.0.1"))
        val running = AtomicBoolean(true)
        val worker = Thread {
            while (running.get()) try {
                server.accept().use { connection ->
                    connection.soTimeout = 5000
                    val reader = connection.getInputStream().bufferedReader()
                    val request = reader.readLine().orEmpty()
                    while (!reader.readLine().isNullOrEmpty()) { }
                    val output = connection.getOutputStream()
                    output.write(("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n").toByteArray())
                    if (!request.startsWith("HEAD")) output.write(bytes)
                    output.flush()
                }
            } catch (_: Exception) { if (!running.get()) break }
        }.apply { isDaemon = true; start() }
        val id = "gif-qa-${UUID.randomUUID()}"
        val task = DownloadTask(id, "http://127.0.0.1:${server.localPort}/source.$suffix", "GIF QA $id",
            downloadType = kind)
        val copy = File(context.cacheDir, "$id.gif")
        var saved: Uri? = null
        try {
            DownloadEngine.ensureInitialized(context).getOrThrow()
            settings.setDownloadPath("")
            if (suffix == "gif") {
                val meta = DownloadEngine.fetchVideoMetadata(context, task.url).getOrThrow()
                assertTrue(meta.isGif)
                val source = GifMediaPolicy.resolveFormatForDownload(meta, kind, meta.availableVideoFormats.single())
                assertEquals(task.url, GifMediaPolicy.resolveDirectMediaUrl(meta, source))
            }
            val result = DownloadEngine.executeDownload(context, task) { _, _, _, _ -> }.getOrThrow()
            saved = Uri.parse(result)
            if (kind != DownloadType.GIF) {
                assertEquals("video/mp4", context.contentResolver.getType(saved!!))
                context.contentResolver.openInputStream(saved!!)!!.use { input -> copy.outputStream().use { input.copyTo(it) } }
                val prefix = copy.readBytes().take(12).toByteArray()
                assertEquals("ftyp", prefix.copyOfRange(4, 8).toString(Charsets.US_ASCII))
                assertNull(GifInspector.inspect(copy))
                val mp4 = File(context.cacheDir, "$id.mp4")
                try {
                    copy.copyTo(mp4, overwrite = true)
                    val retriever = android.media.MediaMetadataRetriever()
                    try {
                        retriever.setDataSource(context, saved!!)
                        val frame = retriever.getFrameAtTime(0, android.media.MediaMetadataRetriever.OPTION_CLOSEST)
                        assertNotNull("The exported URI must decode a video frame", frame)
                        frame?.recycle()
                    } finally { retriever.release() }
                    val decoded = MediaVerifier.probe(mp4)!!
                    assertTrue(decoded.width > 0 && decoded.height > 0 && decoded.durationMs > 0)
                } finally { mp4.delete() }
                return@runBlocking
            }
            assertEquals("image/gif", context.contentResolver.getType(saved!!))
            context.contentResolver.openInputStream(saved!!)!!.use { input -> copy.outputStream().use { input.copyTo(it) } }
            assertNull(MediaVerifier.verifyTask(copy, task, context))
            val info = GifInspector.inspect(copy)!!
            assertTrue("Animation frames were lost", info.frames >= 2)
            assertTrue("Animation duration was lost", info.durationMs >= if (preserveBytes) 200 else 800)
            if (preserveBytes) assertArrayEquals(bytes, copy.readBytes())
            if (preserveBytes) {
                @Suppress("DEPRECATION") val movie = android.graphics.Movie.decodeFile(copy.path)!!
                val bitmap = android.graphics.Bitmap.createBitmap(info.width, info.height, android.graphics.Bitmap.Config.ARGB_8888)
                val canvas = android.graphics.Canvas(bitmap)
                try {
                    movie.setTime(0); movie.draw(canvas, 0f, 0f)
                    val first = bitmap.getPixel(8, 8)
                    movie.setTime(150); movie.draw(canvas, 0f, 0f)
                    assertNotEquals("Decoded animation must advance between its red/blue frames", first, bitmap.getPixel(8, 8))
                } finally { bitmap.recycle() }
            }
            if (Build.VERSION.SDK_INT >= 28) {
                val drawable = ImageDecoder.decodeDrawable(ImageDecoder.createSource(context.contentResolver, saved!!))
                assertTrue("Export must open as an animated Android image", drawable is AnimatedImageDrawable)
            }
            val preview = context.imageLoader.execute(ImageRequest.Builder(context).data(saved).allowHardware(false).build())
            assertTrue("The app's own preview decoder must open the export: $preview", preview is SuccessResult)
            println("OMNI_GIF_RESULT asset=$asset servedAs=$suffix frames=${info.frames} width=${info.width} height=${info.height} durationMs=${info.durationMs} bytes=${copy.length()} androidDecoder=PASS appPreview=PASS mime=image/gif")
        } finally {
            running.set(false); server.close(); worker.join(2000)
            saved?.let { context.contentResolver.delete(it, null, null) }
            copy.delete()
            File(context.filesDir, "media_tasks/$id").deleteRecursively()
            settings.setDownloadPath(oldPath)
        }
    }

    @Test fun videoNamedGifDownloadsAsPlayableMp4() = roundTrip("quality-1080.mp4", "gif", false, DownloadType.VIDEO_WITH_AUDIO)
    @Test fun gifNamedMp4IsEncodedBeforeExport() = roundTrip("animated.gif", "mp4", false, DownloadType.VIDEO_WITH_AUDIO)
    @Test fun nativeGifDownloadsAsRealMp4Video() = roundTrip("animated.gif", "gif", false, DownloadType.VIDEO_WITH_AUDIO)
    @Test fun nativeGifDownloadsAsRealSilentMp4() = roundTrip("animated.gif", "gif", false, DownloadType.VIDEO_ONLY)

    @Test fun nativeSmallAnimatedGifDownloadsWithoutLosingFrames() = roundTrip("animated.gif", "gif", true)
    @Test fun downloadedVideoBecomesARealPlayableGif() = roundTrip("quality-1080.mp4", "mp4", false)
    @Test fun videoWithGifExtensionIsConvertedInsteadOfBlindlyCopied() = roundTrip("quality-1080.mp4", "gif", false)

    @Test fun inPlaceVideoWithGifNameKeepsItsSourceUntilConversionSucceeds(): Unit = runBlocking {
        val context = instrument.targetContext
        DownloadEngine.ensureInitialized(context).getOrThrow()
        val file = File.createTempFile("gif-in-place-", ".gif", context.cacheDir)
        try {
            file.writeBytes(instrument.context.assets.open("quality-1080.mp4").use { it.readBytes() })
            assertNull(GifInspector.inspect(file))
            FFmpegExecutor.convertToGif(context, file, file).getOrThrow()
            assertNull(MediaVerifier.verifyGif(file))
            assertTrue(GifInspector.inspect(file)!!.frames > 1)
        } finally { file.delete() }
    }

    @Test fun oddGifCanvasIsPaddedAndBothColorsPlayInMp4(): Unit = runBlocking {
        val context = instrument.targetContext
        val input = File.createTempFile("odd-gif-", ".gif", context.cacheDir)
        val output = File.createTempFile("odd-gif-", ".mp4", context.cacheDir)
        val retriever = android.media.MediaMetadataRetriever()
        try {
            // Extend only the logical canvas. Both original 16x16 frames fit.
            val bytes = instrument.context.assets.open("animated.gif").use { it.readBytes() }
            bytes[6] = 17
            bytes[8] = 19
            input.writeBytes(bytes)
            FFmpegExecutor.gifToMp4(context, input, output).getOrThrow()
            val video = requireNotNull(MediaVerifier.probe(output))
            assertEquals(18, video.width)
            assertEquals(20, video.height)
            assertFalse(video.hasAudio)
            retriever.setDataSource(output.path)
            fun colorAt(timeUs: Long): Int {
                val frame = requireNotNull(retriever.getFrameAtTime(timeUs, android.media.MediaMetadataRetriever.OPTION_CLOSEST))
                return try { frame.getPixel(8, 8) } finally { frame.recycle() }
            }
            assertNotEquals(colorAt(0), colorAt(100_000))
        } finally { retriever.release(); input.delete(); output.delete() }
    }

    @Test fun truncatedGifAndRenamedVideoAreRejectedBeforeExport(): Unit = runBlocking {
        val context = instrument.targetContext
        val task = DownloadTask("bad-gif", "https://example.test/fixture", "fixture", downloadType = DownloadType.GIF)
        val file = File.createTempFile("bad-gif-", ".mp4", context.cacheDir)
        try {
            val bytes = instrument.context.assets.open("animated.gif").use { it.readBytes() }
            file.writeBytes(bytes)
            assertNotNull(MediaVerifier.verifyTask(file, task.copy(downloadType = DownloadType.VIDEO_ONLY), context))
            file.writeBytes(bytes.dropLast(1).toByteArray())
            assertNotNull(MediaVerifier.verifyTask(file, task, context))
            file.writeBytes(instrument.context.assets.open("quality-1080.mp4").use { it.readBytes() })
            assertNotNull(MediaVerifier.verifyTask(file, task, context))
        } finally { file.delete() }
    }

    @Test fun damagedFfmpegLibraryIsRepairedFromTheBundledArchive(): Unit = runBlocking {
        val context = instrument.targetContext
        DownloadEngine.ensureInitialized(context).getOrThrow()
        val lib = File(context.noBackupFilesDir, "youtubedl-android/packages/ffmpeg/usr/lib").listFiles()!!
            .first { it.name.startsWith("libavfilter.so.") && !java.nio.file.Files.isSymbolicLink(it.toPath()) }
        val expected = lib.readBytes()
        try {
            lib.writeBytes(byteArrayOf())
            FFmpegRuntime.ensure(context)
            assertArrayEquals(expected, lib.readBytes())
        } finally { FFmpegRuntime.ensure(context) }
    }
}
