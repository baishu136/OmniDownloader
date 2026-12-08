using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 支持平台目录等需透出窗体背景层次的弹窗材质与遮罩规格。
/// </summary>
public sealed record PlatformCatalogSurfaceSpec(
    byte SmokeAlpha,
    bool BlurEnabled,
    float BlurRadiusDip,
    ArgbColor TintColor,
    ArgbColor SolidColor,
    ArgbColor BorderColor);

/// <summary>
/// 弹窗背景遮罩与表面光学参数统一策略：确保支持平台目录减弱背景暗化遮罩，并将自身透明度与模糊半径对齐当前主窗口材质。
/// </summary>
public static class DialogSurfacePolicy
{
    public const byte DefaultDialogDarkSmokeAlpha = 96;
    public const byte DefaultDialogLightSmokeAlpha = 60;

    /// <summary>解析普通模态确认弹窗的背景遮罩透明度。</summary>
    public static byte ResolveDefaultSmokeAlpha(bool dark, bool highContrast)
        => highContrast ? (byte)0 : (dark ? DefaultDialogDarkSmokeAlpha : DefaultDialogLightSmokeAlpha);

    /// <summary>解析支持平台目录弹窗的背景遮罩透明度与与主窗口背景一致的透明模糊参数。</summary>
    public static PlatformCatalogSurfaceSpec ResolvePlatformCatalog(
        EffectiveBackdropKind kind,
        bool dark,
        bool pureBlackDark,
        bool unifiedSurface,
        bool highContrast,
        bool transparencyEnabled,
        bool motionEnabled,
        ArgbColor? wallpaperTint = null)
    {
        var palette = MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark);
        // 支持平台目录以轻薄透视展示为主，大幅减弱背景遮罩以保持背后背景清晰通透
        var smokeAlpha = highContrast
            ? (byte)0
            : (dark ? (byte)22 : (byte)14);

        var useBlur = !highContrast
            && transparencyEnabled
            && motionEnabled
            && !(dark && pureBlackDark)
            && kind != EffectiveBackdropKind.Solid
            && kind != EffectiveBackdropKind.MonochromeHalftone;

        var borderColor = palette.PopupBorder;
        var solidFallback = palette.PopupSurface with { A = 255 };

        if (!useBlur)
        {
            return new PlatformCatalogSurfaceSpec(
                SmokeAlpha: smokeAlpha,
                BlurEnabled: false,
                BlurRadiusDip: 0f,
                TintColor: solidFallback,
                SolidColor: solidFallback,
                BorderColor: borderColor);
        }

        // 将模糊半径与表面透明色深度精准对齐当前激活的主窗口材质
        var blurRadius = kind switch
        {
            EffectiveBackdropKind.Aero => 18f,
            EffectiveBackdropKind.Acrylic => 28f,
            _ => 32f
        };

        var rootVeil = palette.RootVeil;
        var resolvedAlpha = kind switch
        {
            EffectiveBackdropKind.Aero => (byte)(dark ? 112 : 118),
            EffectiveBackdropKind.Acrylic => (byte)(dark
                ? (unifiedSurface ? 124 : 132)
                : (unifiedSurface ? 126 : 136)),
            _ => (byte)(dark
                ? (unifiedSurface ? 148 : 158)
                : (unifiedSurface ? 156 : 166))
        };

        var tintBase = wallpaperTint ?? rootVeil;
        var tintColor = tintBase with { A = resolvedAlpha };

        return new PlatformCatalogSurfaceSpec(
            SmokeAlpha: smokeAlpha,
            BlurEnabled: true,
            BlurRadiusDip: blurRadius,
            TintColor: tintColor,
            SolidColor: solidFallback,
            BorderColor: borderColor);
    }
}
