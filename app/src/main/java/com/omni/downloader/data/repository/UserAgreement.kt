package com.omni.downloader.data.repository

import android.content.Context
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.security.MessageDigest

enum class UserAgreementStatus {
    ACCEPTED,
    NEEDS_INITIAL_ACCEPTANCE,
    NEEDS_UPDATE_ACCEPTANCE
}

enum class UserAgreementBlockKind {
    TITLE,
    HEADING,
    BULLET,
    PARAGRAPH
}

data class UserAgreementInlineRun(val text: String, val bold: Boolean)

data class UserAgreementBlock(val kind: UserAgreementBlockKind, val runs: List<UserAgreementInlineRun>)

data class UserAgreementDocument(
    val version: String,
    val effectiveDate: String,
    val title: String,
    val sha256: String,
    val markdown: String
)

object UserAgreement {
    private const val META_ASSET_PATH = "omni_core/specs/user_agreement.json"
    private const val MARKDOWN_ASSET_PATH = "omni_core/specs/terms_and_disclaimer.md"
    private const val DEFAULT_TITLE = "OmniDownloader 用户协议与免责声明"

    @Volatile
    private var cached: UserAgreementDocument? = null

    fun current(context: Context): UserAgreementDocument {
        cached?.let { return it }
        return synchronized(this) {
            cached ?: loadFromAssets(context).also { cached = it }
        }
    }

    fun normalizeMarkdown(raw: String): String {
        if (raw.isEmpty()) return ""
        return raw.replace("\r\n", "\n").replace("\r", "\n").trim() + "\n"
    }

    fun computeSha256(markdown: String): String {
        val normalized = normalizeMarkdown(markdown)
        val digest = MessageDigest.getInstance("SHA-256").digest(normalized.toByteArray(Charsets.UTF_8))
        return digest.joinToString("") { "%02x".format(it) }
    }

    fun evaluateStatus(
        acceptedVersion: String,
        acceptedSha256: String,
        current: UserAgreementDocument
    ): UserAgreementStatus {
        val ver = acceptedVersion.trim()
        val hash = acceptedSha256.trim()
        if (ver.isEmpty() && hash.isEmpty()) return UserAgreementStatus.NEEDS_INITIAL_ACCEPTANCE
        return if (ver == current.version && hash.equals(current.sha256, ignoreCase = true)) {
            UserAgreementStatus.ACCEPTED
        } else {
            UserAgreementStatus.NEEDS_UPDATE_ACCEPTANCE
        }
    }

    fun loadFromStrings(metadataJson: String, markdown: String): UserAgreementDocument {
        val normalizedMd = normalizeMarkdown(markdown)
        val computedHash = computeSha256(normalizedMd)
        var version = ""
        var effectiveDate = ""
        var title = DEFAULT_TITLE

        if (metadataJson.isNotBlank()) {
            runCatching {
                val obj = Json.parseToJsonElement(metadataJson).jsonObject
                version = obj["version"]?.jsonPrimitive?.content?.trim().orEmpty()
                effectiveDate = obj["effectiveDate"]?.jsonPrimitive?.content?.trim().orEmpty()
                obj["title"]?.jsonPrimitive?.content?.trim()?.takeIf { it.isNotEmpty() }?.let { title = it }
            }
        }
        if (effectiveDate.isEmpty()) effectiveDate = version
        if (version.isEmpty()) version = effectiveDate
        // 以真实正文摘要为准，避免元数据漏更新哈希时漏报协议修订。
        return UserAgreementDocument(version, effectiveDate, title, computedHash, normalizedMd)
    }

    fun parseMarkdownBlocks(markdown: String): List<UserAgreementBlock> {
        val normalized = normalizeMarkdown(markdown)
        if (normalized.isBlank()) return emptyList()
        val blocks = mutableListOf<UserAgreementBlock>()
        val paragraphLines = mutableListOf<String>()

        fun flushParagraph() {
            if (paragraphLines.isEmpty()) return
            val joined = paragraphLines.joinToString(" ").trim()
            paragraphLines.clear()
            if (joined.isNotEmpty()) {
                blocks += UserAgreementBlock(UserAgreementBlockKind.PARAGRAPH, parseInlineRuns(joined))
            }
        }

        for (rawLine in normalized.split('\n')) {
            val trimmed = rawLine.trim()
            when {
                trimmed.isEmpty() -> flushParagraph()
                trimmed.startsWith("# ") -> {
                    flushParagraph()
                    blocks += UserAgreementBlock(UserAgreementBlockKind.TITLE, parseInlineRuns(trimmed.substring(2).trim()))
                }
                trimmed.startsWith("## ") -> {
                    flushParagraph()
                    blocks += UserAgreementBlock(UserAgreementBlockKind.HEADING, parseInlineRuns(trimmed.substring(3).trim()))
                }
                trimmed.startsWith("- ") -> {
                    flushParagraph()
                    blocks += UserAgreementBlock(UserAgreementBlockKind.BULLET, parseInlineRuns(trimmed.substring(2).trim()))
                }
                else -> paragraphLines += trimmed
            }
        }
        flushParagraph()
        return blocks
    }

    fun parseInlineRuns(text: String): List<UserAgreementInlineRun> {
        if (text.isEmpty()) return emptyList()
        val runs = mutableListOf<UserAgreementInlineRun>()
        var idx = 0
        while (idx < text.length) {
            val open = text.indexOf("**", idx)
            if (open < 0) {
                runs += UserAgreementInlineRun(text.substring(idx).replace("`", ""), false)
                break
            }
            if (open > idx) {
                runs += UserAgreementInlineRun(text.substring(idx, open).replace("`", ""), false)
            }
            val close = text.indexOf("**", open + 2)
            if (close < 0) {
                runs += UserAgreementInlineRun(text.substring(open).replace("`", ""), false)
                break
            }
            if (close > open + 2) {
                runs += UserAgreementInlineRun(text.substring(open + 2, close).replace("`", ""), true)
            }
            idx = close + 2
        }
        return runs
    }

    private fun loadFromAssets(context: Context): UserAgreementDocument {
        val meta = runCatching {
            context.assets.open(META_ASSET_PATH).bufferedReader(Charsets.UTF_8).use { it.readText() }
        }.getOrDefault("")
        val md = runCatching {
            context.assets.open(MARKDOWN_ASSET_PATH).bufferedReader(Charsets.UTF_8).use { it.readText() }
        }.getOrDefault("")
        return loadFromStrings(meta, md)
    }
}
