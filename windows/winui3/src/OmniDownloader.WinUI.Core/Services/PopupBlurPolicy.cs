using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Both hosts use the same outer shell veil.</summary>
public sealed record PopupBlurSpec(
    bool BlurEnabled,
    WindowAcrylicSpec Acrylic,
    ArgbColor ShellVeil,
    ArgbColor SolidFallbackColor);

/// <summary>弹窗表面材质落点：树内高斯模糊、独立窗口桌面亚克力、树内纯色、窗口纯色。</summary>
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
            (EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass, true) => (0.36, 0.62),
            (EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass, false) => (0.40, 0.68),
            (_, true) => (0.40, 0.66),
            (_, false) => (0.44, 0.72)
        };

    // The desktop itself is outside the app composition tree. Use a neutral
    // luminance reference tinted with the shell parameters for uncovered pixels.
    public static ArgbColor LocalUnderlay(WindowAcrylicSpec acrylic)
    {
        var opacity = acrylic.TintOpacity;
        var neutral = 255f * (1f - acrylic.LuminosityOpacity);
        byte Channel(byte value) => (byte)MathF.Round(neutral * (1f - opacity) + value * opacity);
        var tint = acrylic.TintColor;
        return new(255, Channel(tint.R), Channel(tint.G), Channel(tint.B));
    }

    public const float LocalBlurDip = 18f;
    public const int MaxLayoutRetries = 2;
    public const int VisibilityWatchdogMs = 300;
    public const int RevealDurationMs = 230;
    public const int LightRevealDurationMs = 140;
    public static float InitialRevealHeight(float height, float radius, bool light) =>
        Math.Min(height, Math.Max(radius * 2f, height * (light ? 0.35f : 0.10f)));

    /// <summary>
    /// 依据 Popup 的真实运行时约束态选择材质：
    /// 1) 树内弹窗用高斯模糊画刷 采样同一视觉树；
    /// 2) 独立弹窗使用可配置的桌面亚克力控制器，再叠加与窗口外框相同的遮罩；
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
                    spec.ShellVeil, spec.Acrylic, spec.SolidFallbackColor)
                : new PopupSurfacePlan(PopupSurfaceMode.InTreeSolid, UseAcrylicBrush: false, UseDesktopBackdrop: false,
                    spec.SolidFallbackColor, spec.Acrylic, spec.SolidFallbackColor);
        }

        return blur && acrylicSupported
            ? new PopupSurfacePlan(PopupSurfaceMode.WindowedDesktopAcrylic, UseAcrylicBrush: false, UseDesktopBackdrop: true,
                spec.ShellVeil, spec.Acrylic, spec.SolidFallbackColor)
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
        ArgbColor? adaptedSolidFallback = null)
    {
        var fallback = adaptedSolidFallback ?? MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark).PopupSurface;
        var canBlur = !highContrast
                      && transparencyEnabled
                      && motionEnabled
                      && !(dark && pureBlackDark)
                      && kind is not (EffectiveBackdropKind.Solid or EffectiveBackdropKind.MonochromeHalftone);

        if (!canBlur)
            return new(false, default, default, fallback with { A = 255 });

        var acrylic = WindowAcrylicSpec.Resolve(dark);
        var shell = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark).ShellVeil;
        return new(true, acrylic, shell, acrylic.FallbackColor);
    }

    public static bool CanDeferPopupLayout(int retryCount, int maxRetries = MaxLayoutRetries)
        => retryCount < maxRetries;
}
