package com.omni.downloader.engine

/**
 * 自动处理重复文件的策略（纯函数，与 Windows 1.0.0 output_helper.py 规则对齐）。
 */
enum class DuplicateFilePolicy(val key: String) {
    RENAME("rename"),
    SKIP("skip"),
    OVERWRITE("overwrite");

    companion object {
        fun fromKey(value: String?): DuplicateFilePolicy =
            entries.firstOrNull { it.key.equals(value?.trim(), ignoreCase = true) } ?: RENAME

        /** 返回首个不与 [exists] 冲突的文件名；规则为 `{base}_{index}.{ext}`。 */
        fun uniqueFileName(fileName: String, exists: (String) -> Boolean): String {
            if (!exists(fileName)) return fileName
            val dot = fileName.lastIndexOf('.')
            val base = if (dot > 0) fileName.substring(0, dot) else fileName
            val ext = if (dot > 0 && dot < fileName.length - 1) fileName.substring(dot) else ""
            var index = 1
            while (index < 10000) {
                val candidate = "${base}_${index}${ext}"
                if (!exists(candidate)) return candidate
                index++
            }
            return "${base}_${System.currentTimeMillis()}${ext}"
        }
    }
}
