package com.omni.downloader.ui.theme

import androidx.compose.material3.ColorScheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.luminance
import java.util.Locale

data class AccentPreset(val value: String, val previewHex: Long)

/**
 * 自定义主题强调色预设与 Material 3 色板生成（对齐 Windows 1.0.0 ThemeAccentHelper）。
 */
internal object AccentPalette {
    val presets: List<AccentPreset> = listOf(
        AccentPreset("system", 0xFF3B5BDB),
        AccentPreset("#3B5BDB", 0xFF3B5BDB),
        AccentPreset("#0078D4", 0xFF0078D4),
        AccentPreset("#8B5CF6", 0xFF8B5CF6),
        AccentPreset("#E11D48", 0xFFE11D48),
        AccentPreset("#059669", 0xFF059669),
        AccentPreset("#D97706", 0xFFD97706),
        AccentPreset("#EC4899", 0xFFEC4899),
        AccentPreset("#0891B2", 0xFF0891B2)
    )

    fun normalize(value: String?): String {
        val raw = value?.trim().orEmpty()
        if (raw.isEmpty() || raw.equals("system", true) || raw.equals("auto", true)) return "system"
        val hex = raw.removePrefix("#")
        val six = when (hex.length) {
            6 -> hex
            8 -> hex.substring(2)
            else -> return "system"
        }
        return if (Regex("^[0-9A-Fa-f]{6}$").matches(six)) "#${six.uppercase(Locale.ROOT)}" else "system"
    }

    fun parseColorOrNull(value: String?): Color? {
        val normalized = normalize(value)
        if (normalized == "system") return null
        val rgb = normalized.removePrefix("#").toLongOrNull(16) ?: return null
        return Color(0xFF000000L or rgb)
    }

    fun onColor(background: Color): Color =
        if (background.luminance() > 0.45f) Color(0xFF101318) else Color(0xFFFFFFFF)

    fun lightScheme(seed: Color, base: ColorScheme): ColorScheme {
        val primary = ensureLightPrimaryContrast(seed)
        val onPrimary = onColor(primary)
        val container = lerp(primary, Color.White, 0.84f)
        val onContainer = lerp(primary, Color.Black, 0.58f)
        val secondary = lerp(primary, Color(0xFF565E71), 0.45f)
        val secondaryContainer = lerp(secondary, Color.White, 0.85f)
        val onSecondaryContainer = lerp(secondary, Color.Black, 0.55f)
        return base.copy(
            primary = primary,
            onPrimary = onPrimary,
            primaryContainer = container,
            onPrimaryContainer = onContainer,
            inversePrimary = lerp(primary, Color.White, 0.62f),
            secondary = secondary,
            onSecondary = onColor(secondary),
            secondaryContainer = secondaryContainer,
            onSecondaryContainer = onSecondaryContainer,
            surfaceTint = primary
        )
    }

    fun darkScheme(seed: Color, base: ColorScheme): ColorScheme {
        val primary = lerp(seed, Color.White, 0.42f)
        val onPrimary = lerp(seed, Color.Black, 0.68f)
        val container = lerp(seed, Color.Black, 0.48f)
        val onContainer = lerp(seed, Color.White, 0.82f)
        val secondary = lerp(primary, Color(0xFFBFC6DC), 0.45f)
        val secondaryContainer = lerp(secondary, Color.Black, 0.58f)
        val onSecondaryContainer = lerp(secondary, Color.White, 0.82f)
        return base.copy(
            primary = primary,
            onPrimary = onPrimary,
            primaryContainer = container,
            onPrimaryContainer = onContainer,
            inversePrimary = ensureLightPrimaryContrast(seed),
            secondary = secondary,
            onSecondary = onColor(secondary),
            secondaryContainer = secondaryContainer,
            onSecondaryContainer = onSecondaryContainer,
            surfaceTint = primary
        )
    }

    private fun ensureLightPrimaryContrast(seed: Color): Color {
        var color = seed
        var step = 0
        while (color.luminance() > 0.36f && step < 6) {
            color = lerp(color, Color.Black, 0.14f)
            step++
        }
        return color
    }
}
