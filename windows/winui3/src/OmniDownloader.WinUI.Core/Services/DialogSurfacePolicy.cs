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
/// 弹窗背景遮罩与表面光学参数统一策略：全客户端所有 ContentDialog 统一对齐当前主窗口材质的透明模糊与壁纸着色，
/// 支持平台目录等轻透视弹窗额外减弱背景暗化遮罩。
/// </summary>
public static class DialogSurfacePolicy
{
    // 深色模式一律使用近黑色低透明度暗化遮罩，绝不使用亮白/浅灰罩
    public const byte DefaultDialogDarkSmokeAlpha = 96;
    public const byte DefaultDialogLightSmokeAlpha = 54;
    public const byte CatalogDialogDarkSmokeAlpha = 56;
    public const byte CatalogDialogLightSmokeAlpha = 30;

    /// <summary>解析弹窗的背景遮罩透明度。</summary>
    public static byte ResolveDefaultSmokeAlpha(bool dark, bool highContrast, bool isLightDismissCatalog = false)
    {
        if (highContrast) return 0;
        if (isLightDismissCatalog) return dark ? CatalogDialogDarkSmokeAlpha : CatalogDialogLightSmokeAlpha;
        return dark ? DefaultDialogDarkSmokeAlpha : DefaultDialogLightSmokeAlpha;
    }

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
        => ResolveDialogSurface(
            kind,
            dark,
            pureBlackDark,
            unifiedSurface,
            highContrast,
            transparencyEnabled,
            motionEnabled,
            isLightDismissCatalog: true,
            wallpaperTint: wallpaperTint);

    /// <summary>解析任意 ContentDialog 与主窗口材质同步的统一遮罩、模糊半径与着色层参数。</summary>
    public static PlatformCatalogSurfaceSpec ResolveDialogSurface(
        EffectiveBackdropKind kind,
        bool dark,
        bool pureBlackDark,
        bool unifiedSurface,
        bool highContrast,
        bool transparencyEnabled,
        bool motionEnabled,
        bool isLightDismissCatalog = false,
        ArgbColor? wallpaperTint = null)
    {
        var palette = MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark);
        var smokeAlpha = ResolveDefaultSmokeAlpha(dark, highContrast, isLightDismissCatalog);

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

        // 将模糊半径精准对齐当前激活的主窗口材质（与下拉菜单保持一致光学梯度）
        var blurRadius = kind switch
        {
            EffectiveBackdropKind.Aero => 18f,
            EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass => 28f,
            _ => 32f
        };

        var rootVeil = palette.RootVeil;
        byte resolvedAlpha = isLightDismissCatalog
            ? kind switch
            {
                EffectiveBackdropKind.Aero => (byte)(dark ? 112 : 118),
                EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass => (byte)(dark
                    ? (unifiedSurface ? 124 : 132)
                    : (unifiedSurface ? 126 : 136)),
                _ => (byte)(dark
                    ? (unifiedSurface ? 148 : 158)
                    : (unifiedSurface ? 156 : 166))
            }
            : kind switch
            {
                EffectiveBackdropKind.Aero => (byte)(dark
                    ? (unifiedSurface ? 140 : 148)
                    : (unifiedSurface ? 136 : 144)),
                EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass => (byte)(dark
                    ? (unifiedSurface ? 150 : 158)
                    : (unifiedSurface ? 146 : 154)),
                _ => (byte)(dark
                    ? (unifiedSurface ? 162 : 170)
                    : (unifiedSurface ? 158 : 166))
            };

        var defaultTintBase = dark
            ? new ArgbColor(255, 28, 30, 34)
            : new ArgbColor(255, 250, 252, 255);
        var tintBase = wallpaperTint
            ?? (rootVeil.A > 0 ? rootVeil : defaultTintBase);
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
