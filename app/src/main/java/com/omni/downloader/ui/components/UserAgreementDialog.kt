package com.omni.downloader.ui.components

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.DialogProperties
import com.omni.downloader.data.repository.UserAgreement
import com.omni.downloader.data.repository.UserAgreementBlockKind
import com.omni.downloader.data.repository.UserAgreementDocument
import com.omni.downloader.data.repository.UserAgreementInlineRun

@Composable
fun UserAgreementDialog(
    document: UserAgreementDocument,
    requireConsent: Boolean,
    isUpdate: Boolean,
    onAccept: () -> Unit = {},
    onDeclineOrClose: () -> Unit = {}
) {
    var agreed by remember { mutableStateOf(false) }
    var viewingFullText by remember(requireConsent) { mutableStateOf(!requireConsent) }
    val blocks = remember(document.markdown) { UserAgreement.parseMarkdownBlocks(document.markdown) }
    val scrollState = rememberScrollState()

    AlertDialog(
        onDismissRequest = {
            when {
                !requireConsent -> onDeclineOrClose()
                viewingFullText -> viewingFullText = false
            }
        },
        properties = DialogProperties(
            dismissOnBackPress = !requireConsent || viewingFullText,
            dismissOnClickOutside = !requireConsent
        ),
        title = {
            Text(
                text = when {
                    viewingFullText -> document.title
                    isUpdate -> "用户协议已更新"
                    else -> "用户协议"
                },
                style = MaterialTheme.typography.titleLarge
            )
        },
        text = {
            if (!viewingFullText) {
                Column(verticalArrangement = Arrangement.spacedBy(14.dp)) {
                    Text(
                        text = if (isUpdate) "协议条款已更新，请重新确认后继续使用。" else "使用前请阅读并同意以下协议。",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurface
                    )

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text(
                            text = "用户协议与免责声明",
                            style = MaterialTheme.typography.bodyMedium.copy(
                                fontWeight = FontWeight.Medium,
                                textDecoration = TextDecoration.Underline
                            ),
                            color = MaterialTheme.colorScheme.primary,
                            modifier = Modifier
                                .clip(RoundedCornerShape(6.dp))
                                .clickable { viewingFullText = true }
                                .padding(vertical = 4.dp, horizontal = 2.dp)
                        )

                        Box(
                            contentAlignment = Alignment.Center,
                            modifier = Modifier
                                .size(32.dp)
                                .clip(CircleShape)
                                .clickable(role = Role.Checkbox) { agreed = !agreed }
                                .semantics { contentDescription = "同意用户协议与免责声明" }
                        ) {
                            Box(
                                contentAlignment = Alignment.Center,
                                modifier = Modifier
                                    .size(22.dp)
                                    .clip(CircleShape)
                                    .background(if (agreed) MaterialTheme.colorScheme.primary else Color.Transparent)
                                    .border(
                                        width = 1.8.dp,
                                        color = if (agreed) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                                        shape = CircleShape
                                    )
                            ) {
                                if (agreed) {
                                    Icon(
                                        imageVector = Icons.Rounded.Check,
                                        contentDescription = null,
                                        tint = MaterialTheme.colorScheme.onPrimary,
                                        modifier = Modifier.size(14.dp)
                                    )
                                }
                            }
                        }
                    }
                }
            } else {
                SelectionContainer {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 400.dp)
                            .clip(RoundedCornerShape(8.dp))
                            .border(1.dp, MaterialTheme.colorScheme.outlineVariant, RoundedCornerShape(8.dp))
                            .background(MaterialTheme.colorScheme.surfaceContainerLow)
                            .verticalScroll(scrollState)
                            .padding(horizontal = 14.dp, vertical = 12.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        blocks.forEach { block ->
                            when (block.kind) {
                                UserAgreementBlockKind.TITLE -> Text(
                                    text = buildRuns(block.runs, MaterialTheme.colorScheme.onSurface),
                                    style = MaterialTheme.typography.titleMedium.copy(fontWeight = FontWeight.SemiBold),
                                    color = MaterialTheme.colorScheme.onSurface
                                )
                                UserAgreementBlockKind.HEADING -> Text(
                                    text = buildRuns(block.runs, MaterialTheme.colorScheme.onSurface),
                                    style = MaterialTheme.typography.titleSmall.copy(fontWeight = FontWeight.SemiBold),
                                    color = MaterialTheme.colorScheme.onSurface,
                                    modifier = Modifier.padding(top = 4.dp)
                                )
                                UserAgreementBlockKind.BULLET -> Row(modifier = Modifier.padding(start = 8.dp)) {
                                    Text(
                                        text = "•",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurface
                                    )
                                    Spacer(modifier = Modifier.width(6.dp))
                                    Text(
                                        text = buildRuns(block.runs, MaterialTheme.colorScheme.onSurface),
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurface
                                    )
                                }
                                UserAgreementBlockKind.PARAGRAPH -> Text(
                                    text = buildRuns(block.runs, MaterialTheme.colorScheme.onSurface),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurface
                                )
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            if (!viewingFullText) {
                Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    Button(enabled = agreed, onClick = onAccept) {
                        Text("开始使用")
                    }
                    TextButton(onClick = onDeclineOrClose) {
                        Text("退出")
                    }
                }
            } else {
                TextButton(
                    onClick = {
                        if (requireConsent) viewingFullText = false else onDeclineOrClose()
                    }
                ) {
                    Text(if (requireConsent) "返回" else "关闭")
                }
            }
        }
    )
}

private fun buildRuns(
    runs: List<UserAgreementInlineRun>,
    strongColor: Color
) = buildAnnotatedString {
    runs.forEach { run ->
        if (run.bold) {
            pushStyle(SpanStyle(fontWeight = FontWeight.SemiBold, color = strongColor))
            append(run.text)
            pop()
        } else {
            append(run.text)
        }
    }
}
