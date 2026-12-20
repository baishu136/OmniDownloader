package com.omni.downloader.engine

import android.content.Context
import com.omni.downloader.engine.SafeLog as Log
import com.yausername.ffmpeg.FFmpeg
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File

object FFmpegExecutor {

    private const val TAG = "FFmpegExecutor"

    /**
     * 获取系统 libffmpeg.so 可执行文件路径并确保具备执行权限
     */
    fun getFFmpegBinary(context: Context): File? {
        val nativeDir = File(context.applicationInfo.nativeLibraryDir)
        val ffmpegFile = File(nativeDir, "libffmpeg.so")
        if (ffmpegFile.exists()) {
            if (!ffmpegFile.canExecute()) {
                ffmpegFile.setExecutable(true, false)
            }
            return ffmpegFile
        }

        // 备选路径：youtubedl-android 的 binDir
        val noBackupBin = File(context.noBackupFilesDir, "youtubedl-android/usr/bin/ffmpeg")
        if (noBackupBin.exists()) {
            if (!noBackupBin.canExecute()) {
                noBackupBin.setExecutable(true, false)
            }
            return noBackupBin
        }
        return null
    }

    private fun isMp4Family(file: File): Boolean =
        file.extension.lowercase() in setOf("mp4", "mov", "m4v")

    /**
     * 音视频轨混流
     */
    suspend fun mergeVideoAndAudio(
        context: Context,
        videoFile: File,
        audioFile: File,
        outputFile: File
    ): Result<Unit> = withContext(Dispatchers.IO) {
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))

        val commands = mutableListOf(
            ffmpeg.absolutePath,
            "-y",
            "-i", videoFile.absolutePath,
            "-i", audioFile.absolutePath,
            "-c", "copy"
        )
        if (isMp4Family(outputFile)) {
            commands += listOf("-movflags", "+faststart")
        }
        commands += outputFile.absolutePath

        executeCommand(context, commands)
    }

    /**
     * 仅去除音频保留画面
     */
    suspend fun stripAudio(
        context: Context,
        videoFile: File,
        outputFile: File
    ): Result<Unit> = withContext(Dispatchers.IO) {
        if (GifInspector.inspect(videoFile) != null) return@withContext gifToMp4(context, videoFile, outputFile)
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))

        val commands = mutableListOf(
            ffmpeg.absolutePath,
            "-y",
            "-i", videoFile.absolutePath,
            "-an",
            "-c:v", "copy"
        )
        if (isMp4Family(outputFile)) {
            commands += listOf("-movflags", "+faststart")
        }
        commands += outputFile.absolutePath

        executeCommand(context, commands)
    }

    /**
     * 转封装至目标容器（mp4 / mkv / webm）；优先无损流拷贝，编解码器不兼容时回退安全转码。
     */
    suspend fun remuxToContainer(
        context: Context,
        inputFile: File,
        outputFile: File,
        stripAudio: Boolean = false
    ): Result<Unit> = withContext(Dispatchers.IO) {
        val targetExt = outputFile.extension.lowercase()
        require(targetExt in setOf("mp4", "mkv", "webm")) { "[POSTPROCESS_FAILED] 不支持的封装格式: $targetExt" }
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))
        SafeFiles.ensureDir(outputFile.parentFile)
        outputFile.delete()

        val copyCmd = mutableListOf(ffmpeg.absolutePath, "-y", "-i", inputFile.absolutePath)
        if (stripAudio) {
            copyCmd += listOf("-an", "-c:v", "copy")
        } else {
            copyCmd += listOf("-c", "copy")
        }
        if (isMp4Family(outputFile)) copyCmd += listOf("-movflags", "+faststart")
        copyCmd += outputFile.absolutePath
        val copyRes = executeCommand(context, copyCmd)
        if (copyRes.isSuccess && outputFile.isFile && outputFile.length() > 0) return@withContext Result.success(Unit)
        outputFile.delete()

        // 无损拷贝失败时按目标容器执行兼容转码
        val transcodeCmd = mutableListOf(ffmpeg.absolutePath, "-y", "-i", inputFile.absolutePath)
        when (targetExt) {
            "webm" -> {
                transcodeCmd += listOf("-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "4")
                if (stripAudio) transcodeCmd += "-an" else transcodeCmd += listOf("-c:a", "libopus", "-b:a", "128k")
            }
            "mp4" -> {
                transcodeCmd += listOf("-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "23", "-movflags", "+faststart")
                if (stripAudio) transcodeCmd += "-an" else transcodeCmd += listOf("-c:a", "aac", "-b:a", "192k")
            }
            "mkv" -> {
                transcodeCmd += listOf("-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "23")
                if (stripAudio) transcodeCmd += "-an" else transcodeCmd += listOf("-c:a", "aac", "-b:a", "192k")
            }
        }
        transcodeCmd += outputFile.absolutePath
        val transcodeRes = executeCommand(context, transcodeCmd)
        if (transcodeRes.isSuccess && outputFile.isFile && outputFile.length() > 0) {
            Result.success(Unit)
        } else {
            outputFile.delete()
            Result.failure(Exception("[POSTPROCESS_FAILED] 无法封装为 ${targetExt.uppercase()}，请尝试切换为 MP4 或 MKV", transcodeRes.exceptionOrNull() ?: copyRes.exceptionOrNull()))
        }
    }

    /**
     * 抽取音频并导出
     */
    suspend fun extractAudio(
        context: Context,
        rawAudioFile: File,
        outputFile: File,
        format: String,
        forceEncode: Boolean = false
    ): Result<Unit> = withContext(Dispatchers.IO) {
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))

        val commands = when (format.lowercase()) {
            "m4a", "aac" -> listOf(
                ffmpeg.absolutePath,
                "-y",
                "-i", rawAudioFile.absolutePath,
                "-vn",
                "-c:a", if (forceEncode) "aac" else "copy"
            ) + (if (forceEncode) listOf("-b:a", "192k") else emptyList()) + outputFile.absolutePath
            else -> listOf(
                ffmpeg.absolutePath,
                "-y",
                "-i", rawAudioFile.absolutePath,
                "-vn",
                "-q:a", "0",
                outputFile.absolutePath
            )
        }

        executeCommand(context, commands)
    }

    /** Decode GIF frames and encode a real H.264 MP4; never just change the extension. */
    suspend fun gifToMp4(context: Context, input: File, output: File): Result<Unit> = withContext(Dispatchers.IO) {
        try {
            require(GifInspector.inspect(input) != null) { "[POSTPROCESS_FAILED] GIF 源文件无效" }
            require(input.canonicalFile != output.canonicalFile) { "[POSTPROCESS_FAILED] 源与成品路径相同" }
            val ffmpeg = getFFmpegBinary(context) ?: error("[ENGINE_UNAVAILABLE] FFmpeg")
            executeCommand(context, listOf(ffmpeg.path, "-y", "-ignore_loop", "1", "-i", input.path,
                "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-vsync", "vfr", "-an", "-c:v", "libx264",
                "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-f", "mp4", output.path)).getOrThrow()
            val prefix = ByteArray(12)
            val prefixSize = output.inputStream().use { it.read(prefix) }
            check(prefixSize >= 8 && prefix.copyOfRange(4, 8).toString(Charsets.US_ASCII) == "ftyp") { "[POSTPROCESS_FAILED] MP4 容器无效" }
            val probe = MediaVerifier.probeWithFallback(context, output)
            check(probe != null && probe.width > 0 && probe.height > 0 && probe.durationMs > 0) { "[POSTPROCESS_FAILED] MP4 成品无法解码" }
            Result.success(Unit)
        } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
        catch (error: Exception) { if (input.canonicalFile != output.canonicalFile) output.delete(); Result.failure(error) }
    }

    /** 视频转换为 GIF 动图。支持自定义帧率、最大宽度与最大时长（0 表示不限时长）。 */
    suspend fun convertToGif(
        context: Context,
        inputFile: File,
        outputFile: File,
        fps: Int = 15,
        maxWidth: Int = 480,
        maxDurationSec: Int = 0
    ): Result<Unit> = withContext(Dispatchers.IO) {
        val safeFps = fps.coerceIn(5, 30)
        val safeWidth = maxWidth.coerceIn(240, 1080)
        val durationArgs = if (maxDurationSec > 0) listOf("-t", maxDurationSec.coerceIn(1, 120).toString()) else emptyList()
        if (inputFile.canonicalFile == outputFile.canonicalFile && GifInspector.inspect(inputFile) == null) {
            val temporary = SafeFiles.createTempFile(outputFile.parentFile ?: SafeFiles.ensureCacheDir(context), "gif-converted-", ".gif")
            return@withContext try {
                convertToGif(context, inputFile, temporary, safeFps, safeWidth, maxDurationSec).getOrThrow()
                SafeFiles.safeCopy(temporary, outputFile, overwrite = true)
                Result.success(Unit)
            } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
            catch (error: Exception) { Result.failure(error) }
            finally { temporary.delete() }
        }
        if (GifInspector.inspect(inputFile) != null) {
            MediaVerifier.verifyGif(inputFile)?.let { return@withContext Result.failure(Exception(it)) }
            if (inputFile.canonicalFile != outputFile.canonicalFile) SafeFiles.safeCopy(inputFile, outputFile, overwrite = true)
            return@withContext Result.success(Unit)
        }
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))
        SafeFiles.ensureDir(outputFile.parentFile)
        outputFile.delete()
        val palette = SafeFiles.createTempFile(SafeFiles.ensureCacheDir(context), "omni-gif-palette-", ".png")
        val scale = "fps=$safeFps,scale='min($safeWidth,iw)':-1:flags=lanczos"
        try {
            // A single split graph buffers the whole video until palettegen
            // finishes. Separate passes keep conversion memory bounded.
            val paletteCmd = mutableListOf(ffmpeg.path, "-y") + durationArgs + listOf("-i", inputFile.path,
                "-vf", "$scale,palettegen=max_colors=256:stats_mode=diff", "-frames:v", "1", "-update", "1", palette.path)
            val paletteResult = executeCommand(context, paletteCmd)
            val result = if (paletteResult.isSuccess && palette.length() > 0) {
                val encodeCmd = mutableListOf(ffmpeg.path, "-y") + durationArgs + listOf("-i", inputFile.path, "-i", palette.path,
                    "-filter_complex", "[0:v]$scale[v];[v][1:v]paletteuse=dither=bayer[gif]",
                    "-map", "[gif]", "-an", "-c:v", "gif", "-loop", "0", "-f", "gif", outputFile.path)
                executeCommand(context, encodeCmd)
            } else paletteResult
            if (result.isSuccess && MediaVerifier.verifyGif(outputFile) == null) return@withContext Result.success(Unit)
            outputFile.delete()
            Log.w(TAG, "调色板 GIF 转换未通过，尝试标准 GIF 编码: ${result.exceptionOrNull()?.message}")
            val fallbackCmd = mutableListOf(ffmpeg.path, "-y") + durationArgs + listOf("-i", inputFile.path,
                "-vf", scale, "-an", "-pix_fmt", "rgb8", "-c:v", "gif", "-loop", "0", "-f", "gif", outputFile.path)
            val fallback = executeCommand(context, fallbackCmd)
            val error = MediaVerifier.verifyGif(outputFile)
            if (fallback.isSuccess && error == null) Result.success(Unit)
            else {
                outputFile.delete()
                Result.failure(Exception(error ?: "[POSTPROCESS_FAILED] GIF 转换失败", fallback.exceptionOrNull()))
            }
        } finally { palette.delete() }
    }

    internal suspend fun executeCommand(context: Context, commands: List<String>): Result<Unit> {
        try {
            val nativeDir = File(context.applicationInfo.nativeLibraryDir)
            val packagesDir = File(context.noBackupFilesDir, "youtubedl-android/packages")
            val ffmpegLibDir = File(packagesDir, "ffmpeg/usr/lib")
            val pythonLibDir = File(packagesDir, "python/usr/lib")
            val aria2cLibDir = File(packagesDir, "aria2c/usr/lib")

            // 若依赖动态库目录尚未准备就绪，主动触发初始化
            if (!ffmpegLibDir.exists() || ffmpegLibDir.listFiles().isNullOrEmpty()) {
                try {
                    FFmpeg.getInstance().init(context.applicationContext)
                } catch (fe: Exception) {
                    Log.w(TAG, "初始化 FFmpeg 运行时库微异常: ${fe.message}")
                }
            }
            FFmpegRuntime.ensure(context)

            val pb = ProcessBuilder(commands)
            pb.directory(SafeFiles.ensureCacheDir(context))
            pb.redirectErrorStream(true)

            // 关键：注入动态库检索环境变量，防止 linker64 找不到 libav*.so 导致崩溃
            val ldDirs = listOf(ffmpegLibDir, pythonLibDir, aria2cLibDir, nativeDir)
                .filter { it.exists() }
                .joinToString(":") { it.absolutePath }

            val env = pb.environment()
            env["LD_LIBRARY_PATH"] = ldDirs
            env["PATH"] = "${System.getenv("PATH") ?: ""}:${nativeDir.absolutePath}"
            env["TMPDIR"] = context.cacheDir.absolutePath

            Log.d(TAG, "执行 FFmpeg 调度: ${commands.joinToString(" ")}")

            val process = pb.start()
            return kotlinx.coroutines.withTimeout(30L * 60 * 1000) {
                kotlinx.coroutines.suspendCancellableCoroutine { continuation ->
                    continuation.invokeOnCancellation { process.destroyForcibly() }
                    Thread({
                        val result = runCatching {
                            val tail = StringBuilder()
                            process.inputStream.bufferedReader().useLines { lines -> lines.forEach { line ->
                                tail.append(line).append('\n')
                                if (tail.length > 16000) tail.delete(0, tail.length - 12000)
                            } }
                            val code = process.waitFor()
                            if (code != 0) error("FFmpeg处理失败 (code $code): ${LogSanitizer.sanitize(tail.toString()).takeLast(1500)}")
                            Unit
                        }
                        if (continuation.isActive) continuation.resumeWith(Result.success(result))
                    }, "omni-ffmpeg-output").apply { isDaemon = true; start() }
                }
            }
        } catch (e: kotlinx.coroutines.CancellationException) {
            throw e
        } catch (e: Exception) {
            Log.e(TAG, "FFmpeg 进程启动异常", e)
            return Result.failure(e)
        }
    }
}
