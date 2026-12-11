using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 下拉列表与弹出菜单的应用内局部模糊及显示兜底策略：
/// 1) 明确区分应用内局部高斯模糊适用场景（亚克力/液态玻璃/云母等透明效果开启且动效启用）与纯色回退场景；
/// 2) 为弹窗布局测量重排设定有限重试上限与超时兜底参数，防止永久处于透明隐藏态。
/// </summary>
public sealed record PopupBlurSpec(
    bool BlurEnabled,
    float BlurRadiusDip,
    ArgbColor TintColor,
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
    ArgbColor TintColor,
    ArgbColor SolidFallbackColor);

public static class PopupBlurPolicy
{
    // 原生 AcrylicBrush 参数：按主窗口材质分层，透光率足够低才能看到真实的背后磨砂纹理
    public const double AcrylicDarkTintOpacity = 0.34;
    public const double AcrylicDarkLuminosityOpacity = 0.60;
    public const double AcrylicLightTintOpacity = 0.38;
    public const double AcrylicLightLuminosityOpacity = 0.66;

    /// <summary>下拉菜单 / 菜单浮层的 Acrylic 参数：Aero 最通透，Acrylic 次之，云母最实。</summary>
    public static (double TintOpacity, double LuminosityOpacity) ResolveAcrylicOpacity(EffectiveBackdropKind kind, bool dark) =>
        (kind, dark) switch
        {
            (EffectiveBackdropKind.Aero, true) => (0.18, 0.42),
            (EffectiveBackdropKind.Aero, false) => (0.22, 0.48),
            (EffectiveBackdropKind.Acrylic, true) => (0.28, 0.54),
            (EffectiveBackdropKind.Acrylic, false) => (0.32, 0.60),
            (_, true) => (0.34, 0.60),
            (_, false) => (0.38, 0.66)
        };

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
    /// 2) 独立顶层弹窗只能用 DesktopAcrylicBackdrop 做系统级磨砂，并叠加半透明 Tint 面板；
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
                    spec.TintColor, spec.TintColor, spec.SolidFallbackColor)
                : new PopupSurfacePlan(PopupSurfaceMode.InTreeSolid, UseAcrylicBrush: false, UseDesktopBackdrop: false,
                    spec.SolidFallbackColor, spec.TintColor, spec.SolidFallbackColor);
        }

        return blur && acrylicSupported
            ? new PopupSurfacePlan(PopupSurfaceMode.WindowedDesktopAcrylic, UseAcrylicBrush: false, UseDesktopBackdrop: true,
                spec.TintColor, spec.TintColor, spec.SolidFallbackColor)
            : new PopupSurfacePlan(PopupSurfaceMode.WindowedSolid, UseAcrylicBrush: false, UseDesktopBackdrop: false,
                spec.SolidFallbackColor, spec.TintColor, spec.SolidFallbackColor);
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
        {
            return new PopupBlurSpec(false, 0f, fallback, fallback);
        }

        // 将弹出菜单/下拉面板的高斯模糊半径与遮罩透光率严格对齐主窗口材质
        var radius = kind switch
        {
            EffectiveBackdropKind.Aero => 20f,
            EffectiveBackdropKind.Acrylic => 28f,
            _ => 32f
        };

        // 底色透光率与“背后模糊纹理肉眼可辨”直接相关：旧值（深色 156–176 / 浅色 138–168）几乎把
        // 采样到的模糊内容压成纯色面；这里下调到深色 112–138 / 浅色 120–148，让高斯模糊纹理真正透出。
        var alpha = (kind, dark, unifiedSurface) switch
        {
            (EffectiveBackdropKind.Aero, true, true) => (byte)122,
            (EffectiveBackdropKind.Aero, true, false) => (byte)128,
            (EffectiveBackdropKind.Aero, false, true) => (byte)124,
            (EffectiveBackdropKind.Aero, false, false) => (byte)130,
            (EffectiveBackdropKind.Acrylic, true, true) => (byte)126,
            (EffectiveBackdropKind.Acrylic, true, false) => (byte)132,
            (EffectiveBackdropKind.Acrylic, false, true) => (byte)132,
            (EffectiveBackdropKind.Acrylic, false, false) => (byte)138,
            (_, true, true) => (byte)130,
            (_, true, false) => (byte)138,
            (_, false, true) => (byte)136,
            (_, false, false) => (byte)144
        };

        ArgbColor tint;
        if (dark)
        {
            var baseDark = kind == EffectiveBackdropKind.Aero
                ? (R: 18, G: 22, B: 28)
                : kind == EffectiveBackdropKind.Acrylic
                    ? (R: 24, G: 26, B: 30)
                    : (R: 28, G: 30, B: 34);
            if (wallpaperTint is { } wt && kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
            {
                tint = new ArgbColor(
                    alpha,
                    (byte)Math.Clamp((baseDark.R * 7 + Math.Min((int)wt.R, 54) * 3) / 10, 14, 42),
                    (byte)Math.Clamp((baseDark.G * 7 + Math.Min((int)wt.G, 54) * 3) / 10, 16, 44),
                    (byte)Math.Clamp((baseDark.B * 7 + Math.Min((int)wt.B, 58) * 3) / 10, 18, 48));
            }
            else
            {
                tint = new ArgbColor(alpha, (byte)baseDark.R, (byte)baseDark.G, (byte)baseDark.B);
            }
        }
        else
        {
            var baseLight = kind == EffectiveBackdropKind.Aero
                ? (R: 248, G: 251, B: 255)
                : (R: 250, G: 252, B: 255);
            if (wallpaperTint is { } wt && kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
            {
                tint = new ArgbColor(
                    alpha,
                    (byte)Math.Clamp((baseLight.R * 8 + wt.R * 2) / 10, 224, 255),
                    (byte)Math.Clamp((baseLight.G * 8 + wt.G * 2) / 10, 226, 255),
                    (byte)Math.Clamp((baseLight.B * 8 + wt.B * 2) / 10, 228, 255));
            }
            else
            {
                tint = new ArgbColor(alpha, (byte)baseLight.R, (byte)baseLight.G, (byte)baseLight.B);
            }
        }

        return new PopupBlurSpec(true, radius, tint, fallback);
    }

    public static bool CanDeferPopupLayout(int retryCount, int maxRetries = MaxLayoutRetries)
        => retryCount < maxRetries;
}
