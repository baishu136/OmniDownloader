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
     * 音视频轨混流：优先显式流映射无损拷贝；MP4 遇 Opus/FLAC 等不兼容音轨时自动保留原视频流仅重编码音频为 AAC。
     */
    suspend fun mergeVideoAndAudio(
        context: Context,
        videoFile: File,
        audioFile: File,
        outputFile: File
    ): Result<Unit> = withContext(Dispatchers.IO) {
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))

        val copyCmd = mutableListOf(
            ffmpeg.absolutePath,
            "-y",
            "-i", videoFile.absolutePath,
            "-i", audioFile.absolutePath,
            "-map", "0:v:0",
            "-map", "1:a:0",
            "-c", "copy"
        )
        if (isMp4Family(outputFile)) {
            copyCmd += listOf("-movflags", "+faststart")
        }
        copyCmd += outputFile.absolutePath

        val copyRes = executeCommand(context, copyCmd)
        if (copyRes.isSuccess && outputFile.isFile && outputFile.length() > 0) return@withContext Result.success(Unit)
        outputFile.delete()

        val ext = outputFile.extension.lowercase()
        if (isMp4Family(outputFile) || ext == "mkv") {
            val audioFixCmd = mutableListOf(
                ffmpeg.absolutePath,
                "-y",
                "-i", videoFile.absolutePath,
                "-i", audioFile.absolutePath,
                "-map", "0:v:0",
                "-map", "1:a:0",
                "-c:v", "copy",
                "-c:a", "aac",
                "-b:a", "192k"
            )
            if (isMp4Family(outputFile)) audioFixCmd += listOf("-movflags", "+faststart")
            audioFixCmd += outputFile.absolutePath
            val audioFixRes = executeCommand(context, audioFixCmd)
            if (audioFixRes.isSuccess && outputFile.isFile && outputFile.length() > 0) return@withContext Result.success(Unit)
            outputFile.delete()
            return@withContext Result.failure(audioFixRes.exceptionOrNull() ?: copyRes.exceptionOrNull() ?: Exception("[POSTPROCESS_FAILED] 音视频混流失败"))
        }
        if (ext == "webm") {
            val opusFixCmd = listOf(
                ffmpeg.absolutePath, "-y",
                "-i", videoFile.absolutePath, "-i", audioFile.absolutePath,
                "-map", "0:v:0", "-map", "1:a:0",
                "-c:v", "copy", "-c:a", "libopus", "-b:a", "160k",
                outputFile.absolutePath
            )
            val opusRes = executeCommand(context, opusFixCmd)
            if (opusRes.isSuccess && outputFile.isFile && outputFile.length() > 0) return@withContext Result.success(Unit)
            outputFile.delete()

            val fullWebmCmd = listOf(
                ffmpeg.absolutePath, "-y",
                "-i", videoFile.absolutePath, "-i", audioFile.absolutePath,
                "-map", "0:v:0", "-map", "1:a:0",
                "-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0",
                "-c:a", "libopus", "-b:a", "160k",
                outputFile.absolutePath
            )
            val fullRes = executeCommand(context, fullWebmCmd)
            if (fullRes.isSuccess && outputFile.isFile && outputFile.length() > 0) return@withContext Result.success(Unit)
            outputFile.delete()
            return@withContext Result.failure(fullRes.exceptionOrNull() ?: opusRes.exceptionOrNull() ?: copyRes.exceptionOrNull() ?: Exception("[POSTPROCESS_FAILED] WebM 混流失败"))
        }
        copyRes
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
     * 构造分层转封装命令序列：
     * 1. 显式映射音视频轨无损拷贝（规避 MKV/WebM 字幕与附件流干扰）；
     * 2. 视频流无损拷贝 + 仅重编码音频（解决 YouTube Opus / B 站 FLAC 写入 MP4 失败且不损失 4K/8K 画质）；
     * 3. MP4 尝试 -strict -2 允许容器原生拷贝；
     * 4. 最后才回退完整视频+音频转码（含偶数分辨率补齐）。
     */
    internal fun buildRemuxAttempts(
        ffmpegPath: String,
        inputPath: String,
        outputPath: String,
        targetExt: String,
        stripAudio: Boolean
    ): List<List<String>> {
        val ext = targetExt.lowercase()
        val isMp4 = ext in setOf("mp4", "mov", "m4v")
        val attempts = mutableListOf<List<String>>()

        // 1. 无损流拷贝（显式选择主视频与可选音轨）
        val copyCmd = mutableListOf(ffmpegPath, "-y", "-i", inputPath, "-map", "0:v:0")
        if (stripAudio) {
            copyCmd += listOf("-an", "-c:v", "copy")
        } else {
            copyCmd += listOf("-map", "0:a?", "-c", "copy")
        }
        if (isMp4) copyCmd += listOf("-movflags", "+faststart")
        copyCmd += outputPath
        attempts += copyCmd

        // 2. 保留原视频流，仅重编码不兼容音轨
        if (!stripAudio) {
            val audioOnlyCmd = mutableListOf(ffmpegPath, "-y", "-i", inputPath, "-map", "0:v:0", "-map", "0:a?", "-c:v", "copy")
            if (ext == "webm") {
                audioOnlyCmd += listOf("-c:a", "libopus", "-b:a", "128k")
            } else {
                audioOnlyCmd += listOf("-c:a", "aac", "-b:a", "192k")
                if (isMp4) audioOnlyCmd += listOf("-movflags", "+faststart")
            }
            audioOnlyCmd += outputPath
            attempts += audioOnlyCmd

            // 3. MP4 实验性直拷兜底（兼容无 AAC 编码器但支持 Opus-in-MP4 的环境）
            if (isMp4) {
                attempts += listOf(
                    ffmpegPath, "-y", "-i", inputPath,
                    "-map", "0:v:0", "-map", "0:a?",
                    "-c:v", "copy", "-c:a", "copy", "-strict", "-2",
                    "-movflags", "+faststart", outputPath
                )
            }
        }

        // 4. 完整兼容转码（仅在前序零重编码路径均失败时启用）
        val transcodeCmd = mutableListOf(ffmpegPath, "-y", "-i", inputPath, "-map", "0:v:0")
        if (!stripAudio) transcodeCmd += listOf("-map", "0:a?")
        transcodeCmd += listOf("-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2")
        when (ext) {
            "webm" -> {
                transcodeCmd += listOf("-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "4")
                if (stripAudio) transcodeCmd += "-an" else transcodeCmd += listOf("-c:a", "libopus", "-b:a", "128k")
            }
            "mp4" -> {
                transcodeCmd += listOf("-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "23", "-movflags", "+faststart")
                if (stripAudio) transcodeCmd += "-an" else transcodeCmd += listOf("-c:a", "aac", "-b:a", "192k")
            }
            else -> {
                transcodeCmd += listOf("-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "23")
                if (stripAudio) transcodeCmd += "-an" else transcodeCmd += listOf("-c:a", "aac", "-b:a", "192k")
            }
        }
        transcodeCmd += outputPath
        attempts += transcodeCmd
        return attempts
    }

    internal fun remuxFailureMessage(targetExt: String, detail: String? = null): String {
        val ext = targetExt.lowercase()
        val alternative = when (ext) {
            "mp4" -> "MKV 或「自动」"
            "mkv" -> "MP4 或「自动」"
            "webm" -> "MKV 或 MP4"
            else -> "「自动」"
        }
        val snippet = detail?.replace(Regex("""\s+"""), " ")?.trim()?.takeLast(220).orEmpty()
        val base = "[POSTPROCESS_FAILED] 无法封装为 ${ext.uppercase()}，请尝试切换为 $alternative"
        return if (snippet.isBlank()) base else "$base ($snippet)"
    }

    /**
     * 转封装至目标容器（mp4 / mkv / webm）；依次尝试无损拷贝、仅音频重编码、实验性直拷与兼容转码。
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

        val attempts = buildRemuxAttempts(ffmpeg.absolutePath, inputFile.absolutePath, outputFile.absolutePath, targetExt, stripAudio)
        var lastError: Throwable? = null
        for ((index, cmd) in attempts.withIndex()) {
            val result = executeCommand(context, cmd)
            if (result.isSuccess && outputFile.isFile && outputFile.length() > 0) {
                return@withContext Result.success(Unit)
            }
            lastError = result.exceptionOrNull()
            outputFile.delete()
            Log.w(TAG, "转封装第 ${index + 1}/${attempts.size} 步未成功 ($targetExt): ${lastError?.message}")
        }
        Result.failure(Exception(remuxFailureMessage(targetExt, lastError?.message), lastError))
    }

    /**
     * 本地 FFmpeg 规格转换：按目标分辨率与编码（HEVC / H.264 / VP9）转码输出，兼顾画质与体积；
     * 若 HEVC (libx265) 在低内存设备上失败，自动降级回退至 libx264 保障任务成功。
     */
    suspend fun transcodeVideo(
        context: Context,
        inputFile: File,
        outputFile: File,
        targetWidth: Int = 0,
        targetHeight: Int = 0,
        targetCodec: String = "",
        stripAudio: Boolean = false
    ): Result<Unit> = withContext(Dispatchers.IO) {
        val targetExt = outputFile.extension.lowercase()
        require(targetExt in setOf("mp4", "mkv", "webm")) { "[POSTPROCESS_FAILED] 不支持的封装格式: $targetExt" }
        val ffmpeg = getFFmpegBinary(context)
            ?: return@withContext Result.failure(Exception("未能找到 FFmpeg 核心执行组件"))
        SafeFiles.ensureDir(outputFile.parentFile)
        outputFile.delete()

        val evenW = if (targetWidth > 0) ((targetWidth + 1) / 2) * 2 else 0
        val evenH = if (targetHeight > 0) ((targetHeight + 1) / 2) * 2 else 0
        val vf = if (evenW > 0 && evenH > 0) {
            "scale=$evenW:$evenH:force_original_aspect_ratio=decrease:flags=lanczos,pad=ceil(iw/2)*2:ceil(ih/2)*2,setsar=1"
        } else {
            "pad=ceil(iw/2)*2:ceil(ih/2)*2,setsar=1"
        }

        val codecNorm = targetCodec.lowercase()
        val wantHevc = targetExt != "webm" && (codecNorm == "hevc" || codecNorm == "h265")
        val attempts = mutableListOf<List<String>>()

        fun buildCmd(videoCodec: String): List<String> {
            val cmd = mutableListOf(ffmpeg.absolutePath, "-y", "-i", inputFile.absolutePath, "-map", "0:v:0")
            if (!stripAudio) cmd += listOf("-map", "0:a?")
            cmd += listOf("-vf", vf, "-threads", "4")
            when (videoCodec) {
                "libvpx-vp9" -> {
                    cmd += listOf("-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "4")
                    if (stripAudio) cmd += "-an" else cmd += listOf("-c:a", "libopus", "-b:a", "128k")
                }
                "libx265" -> {
                    cmd += listOf("-c:v", "libx265", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "26")
                    if (targetExt == "mp4") cmd += listOf("-tag:v", "hvc1", "-movflags", "+faststart")
                    if (stripAudio) cmd += "-an" else cmd += listOf("-c:a", "aac", "-b:a", "192k")
                }
                else -> {
                    cmd += listOf("-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "22")
                    if (targetExt == "mp4") cmd += listOf("-movflags", "+faststart")
                    if (stripAudio) cmd += "-an" else cmd += listOf("-c:a", "aac", "-b:a", "192k")
                }
            }
            cmd += outputFile.absolutePath
            return cmd
        }

        if (targetExt == "webm") {
            attempts += buildCmd("libvpx-vp9")
        } else if (wantHevc) {
            attempts += buildCmd("libx265")
            attempts += buildCmd("libx264")
        } else {
            attempts += buildCmd("libx264")
        }

        var lastError: Throwable? = null
        for ((idx, cmd) in attempts.withIndex()) {
            val res = executeCommand(context, cmd)
            if (res.isSuccess && outputFile.isFile && outputFile.length() > 0) {
                return@withContext Result.success(Unit)
            }
            lastError = res.exceptionOrNull()
            outputFile.delete()
            Log.w(TAG, "本地规格转码第 ${idx + 1}/${attempts.size} 步未成功 ($targetCodec -> $targetExt): ${lastError?.message}")
        }
        Result.failure(Exception("[POSTPROCESS_FAILED] 本地 FFmpeg 规格转换失败: ${lastError?.message.orEmpty()}", lastError))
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

        val fmt = format.lowercase()
        val commands = when (fmt) {
            "m4a", "aac" -> listOf(
                ffmpeg.absolutePath, "-y", "-i", rawAudioFile.absolutePath, "-vn",
                "-c:a", if (forceEncode) "aac" else "copy"
            ) + (if (forceEncode) listOf("-b:a", "256k") else emptyList()) + outputFile.absolutePath
            "flac" -> listOf(
                ffmpeg.absolutePath, "-y", "-i", rawAudioFile.absolutePath, "-vn",
                "-c:a", "flac", outputFile.absolutePath
            )
            "opus" -> listOf(
                ffmpeg.absolutePath, "-y", "-i", rawAudioFile.absolutePath, "-vn",
                "-c:a", "libopus", "-b:a", "192k", outputFile.absolutePath
            )
            "mp3" -> listOf(
                ffmpeg.absolutePath, "-y", "-i", rawAudioFile.absolutePath, "-vn",
                "-c:a", "libmp3lame", "-q:a", "0", outputFile.absolutePath
            )
            else -> listOf(
                ffmpeg.absolutePath, "-y", "-i", rawAudioFile.absolutePath, "-vn",
                "-q:a", "0", outputFile.absolutePath
            )
        }

        val primary = executeCommand(context, commands)
        if (primary.isSuccess && outputFile.isFile && outputFile.length() > 0) return@withContext primary
        // 当源流为 Hi-Res FLAC 或杜比 E-AC-3 无法直拷入 m4a/aac 时，自动降级重编码为高码率 AAC
        if (fmt in setOf("m4a", "aac") && !forceEncode) {
            outputFile.delete()
            val fallback = listOf(
                ffmpeg.absolutePath, "-y", "-i", rawAudioFile.absolutePath, "-vn",
                "-c:a", "aac", "-b:a", "256k", outputFile.absolutePath
            )
            return@withContext executeCommand(context, fallback)
        }
        primary
    }

    /** Decode GIF frames and encode a real H.264 MP4; never just change the extension. */
    suspend fun gifToMp4(context: Context, input: File, output: File): Result<Unit> = withContext(Dispatchers.IO) {
        try {
            require(GifInspector.inspect(input) != null) { "[POSTPROCESS_FAILED] GIF 源文件无效" }
            require(input.canonicalFile != output.canonicalFile) { "[POSTPROCESS_FAILED] 源与成品路径相同" }
            require(isMp4Family(output)) { "[POSTPROCESS_FAILED] gifToMp4 仅支持 MP4 系容器，请先输出 MP4 再转封装: ${output.extension}" }
            val ffmpeg = getFFmpegBinary(context) ?: error("[ENGINE_UNAVAILABLE] FFmpeg")
            executeCommand(context, listOf(ffmpeg.path, "-y", "-ignore_loop", "1", "-i", input.path,
                "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2,setsar=1", "-fps_mode", "vfr", "-an", "-c:v", "libx264",
                "-preset", "veryfast", "-profile:v", "baseline", "-threads", "2",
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

    internal data class GifCommandPlan(
        val primaryPaletteCmd: List<String>,
        val primaryEncodeCmd: List<String>,
        val compatPaletteCmd: List<String>,
        val compatEncodeCmd: List<String>,
        val fallbackEncodeCmd: List<String>
    )

    /**
     * 构造分层 GIF 转换命令：
     * 1. 主路径：显式选取 [0:v:0] 避免内嵌封面图误判，trim 截断不依赖容器 start_time，
     *    scale=-2 + setsar=1 保证正偶数方形像素，stats_mode=full + bayer_scale=5 + diff_mode=rectangle 兼顾画质与体积。
     *    所有编码路径都写完整帧，避免依赖播放器对局部帧和透明差分的支持。
     * 2. 兼容回退：强制 RGB24 并关闭透明通道。
     * 3. 末级保底：rgb24 -> rgb8 固定调色板无局部刷新输出。
     */
    internal fun buildGifCommands(
        ffmpegPath: String,
        inputPath: String,
        palettePath: String,
        outputPath: String,
        fps: Int = 15,
        maxWidth: Int = 480,
        maxDurationSec: Int = 0
    ): GifCommandPlan {
        val safeFps = fps.coerceIn(5, 30)
        val safeWidth = maxWidth.coerceIn(240, 1080)
        val safeDuration = if (maxDurationSec > 0) maxDurationSec.coerceIn(1, 120) else 0
        val trimPrefix = if (safeDuration > 0) "trim=duration=$safeDuration,setpts=PTS-STARTPTS," else "setpts=PTS-STARTPTS,"
        val filter = "${trimPrefix}fps=$safeFps:eof_action=pass,scale='min($safeWidth,iw)':-2:flags=lanczos,setsar=1"
        val outDurationArgs = if (safeDuration > 0) listOf("-t", safeDuration.toString()) else emptyList()

        val primaryPaletteCmd = listOf(
            ffmpegPath, "-y", "-i", inputPath, "-map", "0:v:0",
            "-vf", "$filter,palettegen=max_colors=256:stats_mode=full",
            "-frames:v", "1", "-update", "1", palettePath
        )
        val primaryEncodeCmd = listOf(
            ffmpegPath, "-y", "-i", inputPath, "-i", palettePath,
            "-filter_complex", "[0:v:0]$filter[v];[v][1:v]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle[gif]",
            "-map", "[gif]", "-an", "-c:v", "gif", "-gifflags", "-transdiff-offsetting", "-loop", "0"
        ) + outDurationArgs + listOf("-f", "gif", outputPath)

        val compatPaletteCmd = listOf(
            ffmpegPath, "-y", "-i", inputPath, "-map", "0:v:0",
            "-vf", "$filter,format=rgb24,palettegen=max_colors=256:reserve_transparent=0:stats_mode=full",
            "-frames:v", "1", "-update", "1", palettePath
        )
        val compatEncodeCmd = listOf(
            ffmpegPath, "-y", "-i", inputPath, "-i", palettePath,
            "-filter_complex", "[0:v:0]$filter,format=rgb24[v];[v][1:v]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle[gif]",
            "-map", "[gif]", "-an", "-c:v", "gif", "-gifflags", "-transdiff-offsetting", "-loop", "0"
        ) + outDurationArgs + listOf("-f", "gif", outputPath)

        val fallbackEncodeCmd = listOf(
            ffmpegPath, "-y", "-i", inputPath, "-map", "0:v:0",
            "-vf", "$filter,format=rgb24", "-an", "-pix_fmt", "rgb8",
            "-c:v", "gif", "-gifflags", "-transdiff-offsetting", "-loop", "0"
        ) + outDurationArgs + listOf("-f", "gif", outputPath)

        return GifCommandPlan(
            primaryPaletteCmd = primaryPaletteCmd,
            primaryEncodeCmd = primaryEncodeCmd,
            compatPaletteCmd = compatPaletteCmd,
            compatEncodeCmd = compatEncodeCmd,
            fallbackEncodeCmd = fallbackEncodeCmd
        )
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
        val plan = buildGifCommands(
            ffmpegPath = ffmpeg.path,
            inputPath = inputFile.path,
            palettePath = palette.path,
            outputPath = outputFile.path,
            fps = safeFps,
            maxWidth = safeWidth,
            maxDurationSec = maxDurationSec
        )
        try {
            // 1. 首选两遍调色板：单独两遍避免长视频在移动端一次性缓存全帧导致 OOM
            val paletteResult = executeCommand(context, plan.primaryPaletteCmd)
            val primaryResult = if (paletteResult.isSuccess && palette.length() > 0) {
                executeCommand(context, plan.primaryEncodeCmd)
            } else paletteResult
            if (primaryResult.isSuccess && MediaVerifier.verifyGif(outputFile) == null) return@withContext Result.success(Unit)
            outputFile.delete()
            palette.delete()
            Log.w(TAG, "首选调色板 GIF 转换未通过，尝试无透明完整帧兼容模式: ${primaryResult.exceptionOrNull()?.message}")

            // 2. 兼容回退：无透明通道 + 关闭 transdiff/offsetting，确保老旧播放器与相册稳定播放
            val compatPaletteResult = executeCommand(context, plan.compatPaletteCmd)
            val compatResult = if (compatPaletteResult.isSuccess && palette.length() > 0) {
                executeCommand(context, plan.compatEncodeCmd)
            } else compatPaletteResult
            if (compatResult.isSuccess && MediaVerifier.verifyGif(outputFile) == null) return@withContext Result.success(Unit)
            outputFile.delete()
            Log.w(TAG, "兼容调色板 GIF 转换未通过，尝试基础 rgb8 编码: ${compatResult.exceptionOrNull()?.message}")

            // 3. 末级保底：rgb8 完整帧编码
            val fallback = executeCommand(context, plan.fallbackEncodeCmd)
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
