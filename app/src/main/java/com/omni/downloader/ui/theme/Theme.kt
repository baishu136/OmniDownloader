package com.omni.downloader.ui.theme

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowCompat

/**
 * 应用内的语义状态色。
 * 通过 CompositionLocal 注入，深色模式下自动切换为高对比变体，
 * 避免在卡片内部硬编码亮色常量导致暗色可读性下降。
 */
@Immutable
data class OmniStatusColors(
    val success: Color,
    val warning: Color,
    val error: Color,
    val info: Color
)

val LocalStatusColors = staticCompositionLocalOf {
    OmniStatusColors(
        success = SuccessGreen,
        warning = WarningOrange,
        error = ErrorRed,
        info = LightPrimary
    )
}

internal val LocalMenuContainerColor = staticCompositionLocalOf { Color.White }

private val LightColorScheme = lightColorScheme(
    primary = LightPrimary,
    onPrimary = LightOnPrimary,
    primaryContainer = LightPrimaryContainer,
    onPrimaryContainer = LightOnPrimaryContainer,
    inversePrimary = LightInversePrimary,
    secondary = LightSecondary,
    onSecondary = LightOnSecondary,
    secondaryContainer = LightSecondaryContainer,
    onSecondaryContainer = LightOnSecondaryContainer,
    tertiary = LightTertiary,
    onTertiary = LightOnTertiary,
    tertiaryContainer = LightTertiaryContainer,
    onTertiaryContainer = LightOnTertiaryContainer,
    background = LightBackground,
    onBackground = LightOnBackground,
    surface = LightSurface,
    onSurface = LightOnSurface,
    surfaceVariant = LightSurfaceVariant,
    onSurfaceVariant = LightOnSurfaceVariant,
    surfaceTint = LightPrimary,
    inverseSurface = LightInverseSurface,
    inverseOnSurface = LightInverseOnSurface,
    error = LightError,
    onError = LightOnError,
    errorContainer = LightErrorContainer,
    onErrorContainer = LightOnErrorContainer,
    outline = LightOutline,
    outlineVariant = LightOutlineVariant
)

private val DarkColorScheme = darkColorScheme(
    primary = DarkPrimary,
    onPrimary = DarkOnPrimary,
    primaryContainer = DarkPrimaryContainer,
    onPrimaryContainer = DarkOnPrimaryContainer,
    inversePrimary = DarkInversePrimary,
    secondary = DarkSecondary,
    onSecondary = DarkOnSecondary,
    secondaryContainer = DarkSecondaryContainer,
    onSecondaryContainer = DarkOnSecondaryContainer,
    tertiary = DarkTertiary,
    onTertiary = DarkOnTertiary,
    tertiaryContainer = DarkTertiaryContainer,
    onTertiaryContainer = DarkOnTertiaryContainer,
    background = DarkBackground,
    onBackground = DarkOnBackground,
    surface = DarkSurface,
    onSurface = DarkOnSurface,
    surfaceVariant = DarkSurfaceVariant,
    onSurfaceVariant = DarkOnSurfaceVariant,
    surfaceTint = DarkPrimary,
    inverseSurface = DarkInverseSurface,
    inverseOnSurface = DarkInverseOnSurface,
    error = DarkError,
    onError = DarkOnError,
    errorContainer = DarkErrorContainer,
    onErrorContainer = DarkOnErrorContainer,
    outline = DarkOutline,
    outlineVariant = DarkOutlineVariant
)

/**
 * 纯黑模式：仅替换背景/表面，保留主色与状态色，兼顾功耗与对比度。
 */
private val AmoledColorScheme = DarkColorScheme.copy(
    background = AmoledBackground,
    onBackground = DarkOnBackground,
    surface = AmoledSurface,
    onSurface = DarkOnSurface,
    surfaceVariant = AmoledSurfaceVariant,
    onSurfaceVariant = DarkOnSurfaceVariant,
    outlineVariant = Color(0xFF2C2E36)
)

private val OmniShapes = Shapes(
    extraSmall = androidx.compose.foundation.shape.RoundedCornerShape(6.dp),
    small = androidx.compose.foundation.shape.RoundedCornerShape(10.dp),
    medium = androidx.compose.foundation.shape.RoundedCornerShape(14.dp),
    large = androidx.compose.foundation.shape.RoundedCornerShape(18.dp),
    extraLarge = androidx.compose.foundation.shape.RoundedCornerShape(24.dp)
)

@Composable
fun OmniDownloaderTheme(
    darkTheme: Boolean = isSystemInDarkTheme(),
    amoled: Boolean = false,
    dynamicColor: Boolean = false,
    accentColor: String = "system",
    content: @Composable () -> Unit
) {
    val context = LocalContext.current
    val targetScheme = remember(context, dynamicColor, darkTheme, amoled, accentColor) {
        val seed = AccentPalette.parseColorOrNull(accentColor)
        val baseDark = if (amoled) AmoledColorScheme else DarkColorScheme
        when {
            seed != null -> if (darkTheme) AccentPalette.darkScheme(seed, baseDark) else AccentPalette.lightScheme(seed, LightColorScheme)
            dynamicColor && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S -> {
                val dynamic = if (darkTheme) dynamicDarkColorScheme(context) else dynamicLightColorScheme(context)
                if (darkTheme && amoled) dynamic.copy(
                    background = AmoledBackground,
                    surface = AmoledSurface,
                    surfaceVariant = AmoledSurfaceVariant,
                    outlineVariant = Color(0xFF2C2E36)
                ) else dynamic
            }
            darkTheme && amoled -> AmoledColorScheme
            darkTheme -> DarkColorScheme
            else -> LightColorScheme
        }
    }
    val targetStatusColors = remember(darkTheme, targetScheme.primary) {
        if (darkTheme) {
            OmniStatusColors(
                success = SuccessGreenDark,
                warning = WarningOrangeDark,
                error = ErrorRedDark,
                info = targetScheme.primary
            )
        } else {
            OmniStatusColors(
                success = SuccessGreen,
                warning = WarningOrange,
                error = ErrorRed,
                info = targetScheme.primary
            )
        }
    }
    val (colorScheme, statusColors, menuContainer) = animatedThemeColors(
        targetScheme, targetStatusColors, if (darkTheme) targetScheme.surfaceVariant else Color.White
    )

    val view = LocalView.current
    if (!view.isInEditMode) {
        SideEffect {
            val window = view.context.findActivity()?.window ?: return@SideEffect
            window.decorView.setBackgroundColor(colorScheme.background.toArgb())
            // 透明系统栏 + 内容延伸到边，由 Scaffold 统一消费 Insets
            window.statusBarColor = Color.Transparent.toArgb()
            window.navigationBarColor = Color.Transparent.toArgb()
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                window.isStatusBarContrastEnforced = false
                window.isNavigationBarContrastEnforced = false
            }
            val lightBars = colorScheme.background.luminance() > 0.45f
            WindowCompat.getInsetsController(window, view).apply {
                if (isAppearanceLightStatusBars != lightBars) isAppearanceLightStatusBars = lightBars
                if (isAppearanceLightNavigationBars != lightBars) isAppearanceLightNavigationBars = lightBars
            }
        }
    }

    CompositionLocalProvider(LocalStatusColors provides statusColors, LocalMenuContainerColor provides menuContainer) {
        MaterialTheme(
            colorScheme = colorScheme,
            typography = Typography,
            shapes = OmniShapes,
            content = content
        )
    }
}

private tailrec fun Context.findActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> if (baseContext !== this) baseContext.findActivity() else null
    else -> null
}
