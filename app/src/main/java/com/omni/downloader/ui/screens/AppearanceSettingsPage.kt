package com.omni.downloader.ui.screens

import android.os.Build
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Check
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.theme.AccentPalette
import com.omni.downloader.ui.viewmodel.MainViewModel

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun AppearanceSettingsPage(
    viewModel: MainViewModel,
    topPadding: androidx.compose.ui.unit.Dp = 0.dp,
    bottomPadding: androidx.compose.ui.unit.Dp = 0.dp,
    listState: LazyListState = rememberLazyListState()
) {
    val strings = LocalAppStrings.current
    val themeMode by viewModel.themeMode.collectAsStateWithLifecycle()
    val accentColor by viewModel.accentColor.collectAsStateWithLifecycle()
    val amoledEnabled by viewModel.amoledEnabled.collectAsStateWithLifecycle()
    val dynamicColorEnabled by viewModel.dynamicColorEnabled.collectAsStateWithLifecycle()

    var hexInput by remember(accentColor) {
        mutableStateOf(if (accentColor == "system") "" else accentColor)
    }
    var hexError by remember { mutableStateOf(false) }

    LazyColumn(
        state = listState,
        modifier = Modifier.fillMaxSize().testTag("settings_appearance"),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 16.dp + topPadding, bottom = 16.dp + bottomPadding),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            OmniCard {
                Text(strings.appearanceSection, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(8.dp))
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    listOf(
                        "system" to strings.appearanceSystem,
                        "light" to strings.appearanceLight,
                        "dark" to strings.appearanceDark
                    ).forEach { (value, label) ->
                        FilterChip(
                            selected = themeMode == value,
                            onClick = { viewModel.setThemeMode(value) },
                            label = { Text(label) }
                        )
                    }
                }
                Spacer(Modifier.height(10.dp))
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Column(Modifier.weight(1f)) {
                        Text(strings.amoledModeTitle, style = MaterialTheme.typography.bodyLarge)
                        Text(strings.amoledModeDesc, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    Switch(checked = amoledEnabled, onCheckedChange = { viewModel.setAmoledEnabled(it) })
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    Spacer(Modifier.height(8.dp))
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text(strings.dynamicColorTitle, style = MaterialTheme.typography.bodyLarge)
                            Text(strings.dynamicColorDesc, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        Switch(checked = dynamicColorEnabled, onCheckedChange = { viewModel.setDynamicColorEnabled(it) })
                    }
                }
            }
        }

        item {
            OmniCard {
                Row(
                    Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(Modifier.weight(1f)) {
                        Text(strings.accentColorTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                        Text(strings.accentColorDesc, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    if (accentColor != "system") {
                        TextButton(onClick = { viewModel.setAccentColor("system"); hexError = false }) {
                            Text(strings.accentResetDefault)
                        }
                    }
                }
                Spacer(Modifier.height(12.dp))
                FlowRow(
                    horizontalArrangement = Arrangement.spacedBy(12.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    AccentPalette.presets.forEach { preset ->
                        val isSelected = accentColor.equals(preset.value, ignoreCase = true)
                        val swatchColor = Color(preset.previewHex)
                        Box(
                            modifier = Modifier
                                .size(42.dp)
                                .clip(CircleShape)
                                .background(swatchColor)
                                .then(
                                    if (isSelected) Modifier.border(3.dp, MaterialTheme.colorScheme.onSurface, CircleShape)
                                    else Modifier.border(1.dp, MaterialTheme.colorScheme.outlineVariant, CircleShape)
                                )
                                .clickable {
                                    viewModel.setAccentColor(preset.value)
                                    hexError = false
                                }
                                .testTag("accent_preset_${preset.value}"),
                            contentAlignment = Alignment.Center
                        ) {
                            if (isSelected) {
                                Icon(
                                    Icons.Outlined.Check,
                                    contentDescription = if (preset.value == "system") strings.accentPresetDefault else preset.value,
                                    tint = AccentPalette.onColor(swatchColor),
                                    modifier = Modifier.size(20.dp)
                                )
                            } else if (preset.value == "system") {
                                Text("A", color = AccentPalette.onColor(swatchColor), style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.Bold)
                            }
                        }
                    }
                }
                Spacer(Modifier.height(14.dp))
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    val previewColor = AccentPalette.parseColorOrNull(hexInput) ?: MaterialTheme.colorScheme.primary
                    Box(
                        modifier = Modifier
                            .size(34.dp)
                            .clip(CircleShape)
                            .background(previewColor)
                            .border(1.dp, MaterialTheme.colorScheme.outlineVariant, CircleShape)
                    )
                    OutlinedTextField(
                        value = hexInput,
                        onValueChange = { hexInput = it.trim().take(9); hexError = false },
                        label = { Text(strings.accentHexLabel) },
                        placeholder = { Text("#3B5BDB") },
                        singleLine = true,
                        isError = hexError,
                        modifier = Modifier.weight(1f).testTag("accent_hex_input")
                    )
                    Button(
                        shape = MaterialTheme.shapes.medium,
                        onClick = {
                            val parsed = AccentPalette.parseColorOrNull(hexInput)
                            if (parsed == null) {
                                hexError = true
                            } else {
                                viewModel.setAccentColor(AccentPalette.normalize(hexInput))
                                hexError = false
                            }
                        },
                        modifier = Modifier.testTag("accent_hex_apply")
                    ) { Text(strings.accentApply) }
                }
                if (hexError) {
                    Spacer(Modifier.height(4.dp))
                    Text(strings.accentHexInvalid, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                }
            }
        }
    }
}
