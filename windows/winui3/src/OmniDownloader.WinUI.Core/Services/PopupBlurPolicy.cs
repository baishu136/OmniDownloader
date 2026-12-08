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

public static class PopupBlurPolicy
{
    public const int MaxLayoutRetries = 2;
    public const int VisibilityWatchdogMs = 85;
    public const float RevealStartOpacity = 0.84f;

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
        {
            return new PopupBlurSpec(false, 0f, fallback, fallback);
        }

        var isAero = kind == EffectiveBackdropKind.Aero;
        var radius = isAero ? 20f : 16f;
        var tint = dark
            ? (isAero ? new ArgbColor(180, 32, 34, 38) : new ArgbColor(192, 34, 36, 40))
            : (isAero ? new ArgbColor(188, 250, 252, 255) : new ArgbColor(198, 252, 253, 255));

        return new PopupBlurSpec(true, radius, tint, fallback);
    }

    public static bool CanDeferPopupLayout(int retryCount, int maxRetries = MaxLayoutRetries)
        => retryCount < maxRetries;
}
