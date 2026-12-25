package com.omni.downloader.engine

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.repository.SettingsRepository
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption

/** Source stays in private storage until the final destination has been committed. */
object StorageExporter {
    fun export(
        context: Context,
        source: File,
        targetOverride: String? = null,
        downloadType: DownloadType? = null,
        duplicatePolicy: DuplicateFilePolicy? = null
    ): String {
        require(source.isFile && source.length() > 0) { "[EXPORT_FAILED] 暂存成品不存在" }
        val settings = SettingsRepository.getInstance(context)
        val policy = duplicatePolicy ?: DuplicateFilePolicy.fromKey(settings.duplicatePolicy.value)
        val followDefault = settings.followDefaultDownloadDir.value
        val target = targetOverride ?: resolveConfiguredTarget(settings, downloadType, followDefault)
        val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(source.extension.lowercase()) ?: "application/octet-stream"
        var created: Uri? = null
        var overwritingExisting = false
        try {
            if (target.startsWith("content://")) {
                val tree = Uri.parse(target)
                val parentId = DocumentsContract.getTreeDocumentId(tree)
                val parent = DocumentsContract.buildDocumentUriUsingTree(tree, parentId)
                val existingDocs = querySafChildren(context, tree, parentId)
                val matched = existingDocs[source.name]
                when {
                    matched != null && policy == DuplicateFilePolicy.SKIP -> return matched.toString()
                    matched != null && policy == DuplicateFilePolicy.OVERWRITE -> {
                        created = matched
                        overwritingExisting = true
                    }
                    else -> {
                        val finalName = if (policy == DuplicateFilePolicy.RENAME) {
                            DuplicateFilePolicy.uniqueFileName(source.name) { it in existingDocs }
                        } else source.name
                        created = DocumentsContract.createDocument(context.contentResolver, parent, mime, finalName)
                            ?: throw IOException("目标目录无法创建文件，请重新授权")
                    }
                }
            } else if (Build.VERSION.SDK_INT >= 29 && target.isBlank()) {
                val (collection, relativeDir) = mediaStoreTarget(downloadType, followDefault, mime)
                val relPathWithSlash = "$relativeDir/"
                val existingItems = queryMediaStoreNames(context, collection, relPathWithSlash)
                val matched = existingItems[source.name]
                when {
                    matched != null && policy == DuplicateFilePolicy.SKIP -> return matched.toString()
                    matched != null && policy == DuplicateFilePolicy.OVERWRITE -> {
                        val updated = runCatching {
                            context.contentResolver.update(matched, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 1) }, null, null)
                        }.getOrDefault(0)
                        if (updated > 0) {
                            created = matched
                            overwritingExisting = true
                        } else {
                            runCatching { context.contentResolver.delete(matched, null, null) }
                            created = insertMediaStore(context, collection, source.name, mime, relPathWithSlash)
                        }
                    }
                    else -> {
                        val finalName = if (policy == DuplicateFilePolicy.RENAME) {
                            DuplicateFilePolicy.uniqueFileName(source.name) { it in existingItems }
                        } else source.name
                        created = insertMediaStore(context, collection, finalName, mime, relPathWithSlash)
                    }
                }
            } else {
                val dir = when {
                    target.isNotBlank() -> File(target)
                    !followDefault && downloadType != null -> legacyCategoryDir(context, downloadType)
                    else -> DownloadEngine.getDownloadDir(context)
                }
                if ((!dir.isDirectory && !dir.mkdirs()) || !dir.isDirectory) throw IOException("目标目录不可用，请重新选择目录")
                val initial = File(dir, source.name)
                if (policy == DuplicateFilePolicy.SKIP && initial.isFile && initial.length() > 0) {
                    return initial.absolutePath
                }
                val dest = if (policy == DuplicateFilePolicy.OVERWRITE) {
                    initial
                } else {
                    File(dir, DuplicateFilePolicy.uniqueFileName(source.name) { File(dir, it).exists() })
                }
                val partial = File(dir, ".${dest.name}.${System.nanoTime()}.part")
                try {
                    source.inputStream().use { input -> partial.outputStream().use { output -> input.copyTo(output) } }
                    check(partial.length() == source.length()) { "导出大小不一致" }
                    moveReplacing(partial, dest, overwrite = policy == DuplicateFilePolicy.OVERWRITE)
                } finally { partial.delete() }
                return dest.absolutePath
            }
            val uri = created!!
            val mode = if (overwritingExisting) "wt" else "w"
            source.inputStream().use { input ->
                val out = runCatching { context.contentResolver.openOutputStream(uri, mode) }.getOrNull()
                    ?: context.contentResolver.openOutputStream(uri, "w")
                    ?: throw IOException("无法写入目标文件")
                out.use { output -> input.copyTo(output) }
            }
            // 优先通过 ParcelFileDescriptor.statSize / OpenableColumns.SIZE 毫秒级校验导出字节数，避免多 GB 视频双倍全盘读取
            val copied = runCatching {
                context.contentResolver.openFileDescriptor(uri, "r")?.use { pfd ->
                    pfd.statSize.takeIf { it >= 0L }
                }
            }.getOrNull() ?: runCatching {
                context.contentResolver.query(uri, arrayOf(android.provider.OpenableColumns.SIZE), null, null, null)?.use { cursor ->
                    val col = cursor.getColumnIndex(android.provider.OpenableColumns.SIZE)
                    if (col >= 0 && cursor.moveToFirst() && !cursor.isNull(col)) cursor.getLong(col).takeIf { it >= 0L } else null
                }
            }.getOrNull() ?: context.contentResolver.openInputStream(uri)?.use { input ->
                val buffer = ByteArray(65536); var total = 0L
                while (true) { val n = input.read(buffer); if (n < 0) break; total += n }
                total
            }
            check(copied == source.length()) { "导出大小校验失败" }
            if (Build.VERSION.SDK_INT >= 29 && target.isBlank()) context.contentResolver.update(uri,
                ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null)
            return uri.toString()
        } catch (e: Exception) {
            if (!overwritingExisting) {
                created?.let { runCatching { context.contentResolver.delete(it, null, null) } }
            } else if (Build.VERSION.SDK_INT >= 29 && target.isBlank()) {
                created?.let { runCatching { context.contentResolver.update(it, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null) } }
            }
            throw IOException("[EXPORT_FAILED] ${LogSanitizer.sanitize(e.message.orEmpty())}；成品已保留，可更换目录后重试导出", e)
        }
    }

    private fun resolveConfiguredTarget(settings: SettingsRepository, downloadType: DownloadType?, followDefault: Boolean): String {
        val base = settings.downloadPath.value
        if (followDefault || downloadType == null) return base
        val category = when (downloadType) {
            DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY -> settings.videoDownloadPath.value
            DownloadType.IMAGE, DownloadType.IMAGE_ZIP, DownloadType.COVER, DownloadType.GIF -> settings.imageDownloadPath.value
            DownloadType.AUDIO_ONLY -> settings.audioDownloadPath.value
        }
        return category.ifBlank { base }
    }

    private fun mediaStoreTarget(downloadType: DownloadType?, followDefault: Boolean, mime: String): Pair<Uri, String> {
        if (followDefault || downloadType == null) {
            return MediaStore.Downloads.EXTERNAL_CONTENT_URI to "${Environment.DIRECTORY_DOWNLOADS}/OmniDownloader"
        }
        return when (downloadType) {
            DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY ->
                MediaStore.Video.Media.EXTERNAL_CONTENT_URI to "${Environment.DIRECTORY_MOVIES}/OmniDownloader"
            DownloadType.AUDIO_ONLY ->
                MediaStore.Audio.Media.EXTERNAL_CONTENT_URI to "${Environment.DIRECTORY_MUSIC}/OmniDownloader"
            DownloadType.IMAGE, DownloadType.COVER, DownloadType.GIF -> {
                if (mime.startsWith("image/")) {
                    MediaStore.Images.Media.EXTERNAL_CONTENT_URI to "${Environment.DIRECTORY_PICTURES}/OmniDownloader"
                } else {
                    MediaStore.Downloads.EXTERNAL_CONTENT_URI to "${Environment.DIRECTORY_DOWNLOADS}/OmniDownloader"
                }
            }
            DownloadType.IMAGE_ZIP ->
                MediaStore.Downloads.EXTERNAL_CONTENT_URI to "${Environment.DIRECTORY_DOWNLOADS}/OmniDownloader"
        }
    }

    private fun legacyCategoryDir(context: Context, downloadType: DownloadType): File {
        val typeDir = when (downloadType) {
            DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY -> Environment.DIRECTORY_MOVIES
            DownloadType.AUDIO_ONLY -> Environment.DIRECTORY_MUSIC
            DownloadType.IMAGE, DownloadType.IMAGE_ZIP, DownloadType.COVER, DownloadType.GIF -> Environment.DIRECTORY_PICTURES
        }
        val publicDir = File(Environment.getExternalStoragePublicDirectory(typeDir), "OmniDownloader")
        if (publicDir.isDirectory || publicDir.mkdirs()) return publicDir
        val appDir = File(context.getExternalFilesDir(typeDir), "OmniDownloader")
        return appDir.apply { mkdirs() }
    }

    private fun insertMediaStore(context: Context, collection: Uri, name: String, mime: String, relPath: String): Uri {
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, name)
            put(MediaStore.MediaColumns.MIME_TYPE, mime)
            put(MediaStore.MediaColumns.RELATIVE_PATH, relPath)
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
        return context.contentResolver.insert(collection, values)
            ?: throw IOException("系统下载目录无法创建文件")
    }

    private fun querySafChildren(context: Context, tree: Uri, parentDocId: String): Map<String, Uri> = runCatching {
        val childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(tree, parentDocId)
        val projection = arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID, DocumentsContract.Document.COLUMN_DISPLAY_NAME)
        val result = linkedMapOf<String, Uri>()
        context.contentResolver.query(childrenUri, projection, null, null, null)?.use { cursor ->
            while (cursor.moveToNext()) {
                val id = cursor.getString(0) ?: continue
                val name = cursor.getString(1) ?: continue
                result[name] = DocumentsContract.buildDocumentUriUsingTree(tree, id)
            }
        }
        result
    }.getOrDefault(emptyMap())

    private fun queryMediaStoreNames(context: Context, collection: Uri, relPathWithSlash: String): Map<String, Uri> = runCatching {
        val projection = arrayOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.DISPLAY_NAME)
        val selection = "${MediaStore.MediaColumns.RELATIVE_PATH}=?"
        val args = arrayOf(relPathWithSlash)
        val result = linkedMapOf<String, Uri>()
        context.contentResolver.query(collection, projection, selection, args, null)?.use { cursor ->
            while (cursor.moveToNext()) {
                val id = cursor.getLong(0)
                val name = cursor.getString(1) ?: continue
                result[name] = android.content.ContentUris.withAppendedId(collection, id)
            }
        }
        result
    }.getOrDefault(emptyMap())

    private fun moveReplacing(partial: File, dest: File, overwrite: Boolean) {
        if (overwrite) {
            val moved = runCatching {
                Files.move(partial.toPath(), dest.toPath(), StandardCopyOption.REPLACE_EXISTING)
            }.isSuccess
            if (moved) return
            if (dest.exists()) dest.delete()
        }
        check(partial.renameTo(dest)) { "无法发布目标文件" }
    }
}
