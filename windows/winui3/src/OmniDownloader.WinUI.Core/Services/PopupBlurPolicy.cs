using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>WinUI owns the native blur radius. Only windowed popups need a separate veil.</summary>
public sealed record PopupBlurSpec(
    bool BlurEnabled,
    WindowAcrylicSpec Acrylic,
    ArgbColor WindowedVeil,
    ArgbColor SolidFallbackColor);

/// <summary>弹窗表面材质落点：树内 Acrylic、独立窗口桌面亚克力、树内纯色、窗口纯色。</summary>
public enum PopupSurfaceMode
{
    InTreeAcrylic,
    WindowedDesktopAcrylic,
    InTreeSolid,
    WindowedSolid
}

/// <summary>
/// 单个弹窗的材质执行计划。窗口化 Popup（<see cref="WindowedDesktopAcrylic"/>/<see cref="WindowedSolid"/>）
/// 绝不使用 AcrylicBrush：跨顶层窗口无法采样主窗口内容，只会退化成纯黑。
/// </summary>
public readonly record struct PopupSurfacePlan(
    PopupSurfaceMode Mode,
    bool UseAcrylicBrush,
    bool UseDesktopBackdrop,
    ArgbColor PlateColor,
    WindowAcrylicSpec Acrylic,
    ArgbColor SolidFallbackColor);

public static class PopupBlurPolicy
{
    /// <summary>ContentDialog 卡片用 Acrylic 参数：略实于菜单，保证长文本可读。</summary>
    public static (double TintOpacity, double LuminosityOpacity) ResolveDialogAcrylicOpacity(EffectiveBackdropKind kind, bool dark) =>
        (kind, dark) switch
        {
            (EffectiveBackdropKind.Aero, true) => (0.32, 0.58),
            (EffectiveBackdropKind.Aero, false) => (0.36, 0.64),
            (EffectiveBackdropKind.Acrylic, true) => (0.36, 0.62),
            (EffectiveBackdropKind.Acrylic, false) => (0.40, 0.68),
            (_, true) => (0.40, 0.66),
            (_, false) => (0.44, 0.72)
        };

    public const int MaxLayoutRetries = 2;
    public const int VisibilityWatchdogMs = 240;
    public const int RevealDurationMs = 205;
    public const int LightRevealDurationMs = 135;
    public const float RevealStartOpacity = 0.28f;

    /// <summary>
    /// 依据 Popup 的真实运行时约束态选择材质：
    /// 1) 树内弹窗可用 AcrylicBrush 采样同一视觉树；
    /// 2) 独立弹窗使用可配置的桌面亚克力控制器，再叠加窗口的工作区遮罩；
    /// 3) 关闭模糊、高对比度、系统不支持亚克力或录屏防闪烁激活时，一律回退清晰纯色。
    /// </summary>
    public static PopupSurfacePlan ResolveSurfacePlan(
        PopupBlurSpec spec,
        bool isConstrainedToRootBounds,
        bool acrylicSupported,
        bool screenCaptureActive)
    {
        var blur = spec.BlurEnabled && !screenCaptureActive;
        if (isConstrainedToRootBounds)
        {
            return blur
                ? new PopupSurfacePlan(PopupSurfaceMode.InTreeAcrylic, UseAcrylicBrush: true, UseDesktopBackdrop: false,
                    default, spec.Acrylic, spec.SolidFallbackColor)
                : new PopupSurfacePlan(PopupSurfaceMode.InTreeSolid, UseAcrylicBrush: false, UseDesktopBackdrop: false,
                    spec.SolidFallbackColor, spec.Acrylic, spec.SolidFallbackColor);
        }

        return blur && acrylicSupported
            ? new PopupSurfacePlan(PopupSurfaceMode.WindowedDesktopAcrylic, UseAcrylicBrush: false, UseDesktopBackdrop: true,
                spec.WindowedVeil, spec.Acrylic, spec.SolidFallbackColor)
            : new PopupSurfacePlan(PopupSurfaceMode.WindowedSolid, UseAcrylicBrush: false, UseDesktopBackdrop: false,
                spec.SolidFallbackColor, spec.Acrylic, spec.SolidFallbackColor);
    }

    public static PopupBlurSpec Resolve(
        EffectiveBackdropKind kind,
        bool dark,
        bool pureBlackDark,
        bool highContrast,
        bool transparencyEnabled,
        bool motionEnabled,
        ArgbColor? adaptedSolidFallback = null,
        bool unifiedSurface = false,
        ArgbColor? wallpaperTint = null)
    {
        var fallback = adaptedSolidFallback ?? MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark).PopupSurface;
        var canBlur = !highContrast
                      && transparencyEnabled
                      && motionEnabled
                      && !(dark && pureBlackDark)
                      && kind is not (EffectiveBackdropKind.Solid or EffectiveBackdropKind.MonochromeHalftone);

        if (!canBlur)
            return new(false, default, default, fallback with { A = 255 });

        var surface = WindowSurfaceSpec.Resolve(kind, dark, pureBlackDark, unifiedSurface);
        if (kind == EffectiveBackdropKind.Acrylic)
        {
            var acrylic = WindowAcrylicSpec.Resolve(dark);
            return new(true, acrylic, surface.WorkspaceCombinedVeil, acrylic.FallbackColor);
        }

        // Mica and Aero do not expose an acrylic controller. Use the owner's
        // palette and current wallpaper sample for their local acrylic proxy.
        var palette = MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark);
        var veil = palette.RootVeil;
        var tint = wallpaperTint ?? (veil.A == 0 ? fallback : veil);
        var proxy = new WindowAcrylicSpec(tint with { A = 255 }, (veil.A == 0 ? surface.CardSurface.A : veil.A) / 255f,
            surface.OuterCardCombinedVeil.A / 255f, fallback with { A = 255 });
        return new(true, proxy, surface.WorkspaceCombinedVeil, proxy.FallbackColor);
    }

    public static bool CanDeferPopupLayout(int retryCount, int maxRetries = MaxLayoutRetries)
        => retryCount < maxRetries;
}
