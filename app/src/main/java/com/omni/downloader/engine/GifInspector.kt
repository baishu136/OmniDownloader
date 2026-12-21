package com.omni.downloader.engine

import java.io.File
import java.io.DataInputStream

/** Checks the complete GIF block stream without loading frame pixels into memory. */
internal object GifInspector {
    data class Info(val width: Int, val height: Int, val frames: Int, val durationMs: Long)

    fun inspect(file: File): Info? = runCatching {
        DataInputStream(file.inputStream().buffered()).use { input ->
            val signature = ByteArray(6).also(input::readFully).toString(Charsets.US_ASCII)
            if (signature != "GIF87a" && signature != "GIF89a") return@use null
            fun byte() = input.readUnsignedByte()
            fun word(): Int = byte() or (byte() shl 8)
            // GIF payloads are split into blocks of at most 255 bytes. Consume
            // them from the buffer, avoiding a length + seek syscall per block.
            val scratch = ByteArray(768) // largest possible RGB color table
            fun skip(count: Int) = input.readFully(scratch, 0, count)
            fun subBlocks(): Long {
                var total = 0L
                while (true) {
                    val size = byte()
                    if (size == 0) return total
                    skip(size); total += size
                }
            }
            val width = word(); val height = word()
            require(width > 0 && height > 0)
            val packed = byte()
            skip(2)
            if (packed and 0x80 != 0) skip(3 * (1 shl ((packed and 7) + 1)))
            var frames = 0; var duration = 0L; var delay = 0L
            while (true) {
                when (byte()) {
                    0x21 -> {
                        if (byte() == 0xf9) {
                            require(byte() == 4)
                            byte(); delay = word() * 10L; byte()
                            require(byte() == 0)
                        } else subBlocks()
                    }
                    0x2c -> {
                        word(); word()
                        require(word() > 0 && word() > 0)
                        val imagePacked = byte()
                        if (imagePacked and 0x80 != 0) skip(3 * (1 shl ((imagePacked and 7) + 1)))
                        require(byte() in 2..8)
                        require(subBlocks() > 0)
                        frames++; duration += delay; delay = 0
                    }
                    0x3b -> {
                        require(frames > 0)
                        return@use Info(width, height, frames, duration)
                    }
                    else -> error("Invalid GIF block")
                }
            }
            @Suppress("UNREACHABLE_CODE")
            null
        }
    }.getOrNull()
}
