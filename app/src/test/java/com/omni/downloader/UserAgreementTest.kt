package com.omni.downloader

import com.omni.downloader.data.repository.UserAgreement
import com.omni.downloader.data.repository.UserAgreementBlockKind
import com.omni.downloader.data.repository.UserAgreementStatus
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UserAgreementTest {
    @Test
    fun evaluateStatus_distinguishesInitialAcceptedAndUpdate() {
        val doc = UserAgreement.loadFromStrings(
            """{"version":"2026-12-29","effectiveDate":"2026-12-29","title":"协议"}""",
            "# 标题\n\n正文\n"
        )
        assertEquals(UserAgreementStatus.NEEDS_INITIAL_ACCEPTANCE, UserAgreement.evaluateStatus("", "", doc))
        assertEquals(UserAgreementStatus.ACCEPTED, UserAgreement.evaluateStatus(doc.version, doc.sha256, doc))
        assertEquals(UserAgreementStatus.NEEDS_UPDATE_ACCEPTANCE, UserAgreement.evaluateStatus("2026-12-01", doc.sha256, doc))
        assertEquals(UserAgreementStatus.NEEDS_UPDATE_ACCEPTANCE, UserAgreement.evaluateStatus(doc.version, "deadbeef", doc))
    }

    @Test
    fun computeSha256_normalizesLineEndings() {
        assertEquals(
            UserAgreement.computeSha256("# 标题\n\n正文\n"),
            UserAgreement.computeSha256("# 标题\r\n\r\n正文\r\n")
        )
    }

    @Test
    fun parseMarkdownBlocks_extractsStructureAndBoldRuns() {
        val blocks = UserAgreement.parseMarkdownBlocks("# 主标题\n\n## 一、条款\n\n请遵守 **规则** 与 `MIT`。\n- 第一条\n")
        assertEquals(4, blocks.size)
        assertEquals(UserAgreementBlockKind.TITLE, blocks[0].kind)
        assertEquals(UserAgreementBlockKind.HEADING, blocks[1].kind)
        assertEquals(UserAgreementBlockKind.PARAGRAPH, blocks[2].kind)
        assertTrue(blocks[2].runs.any { it.bold && it.text == "规则" })
        assertFalse(blocks[2].runs.any { it.text.contains('`') })
        assertEquals(UserAgreementBlockKind.BULLET, blocks[3].kind)
    }
}
