using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 背景材质过渡的版本门控与遮罩生命周期。
/// 每次新请求递增版本，旧的淡入/commit/揭幕回调随即失效；
/// 遮罩只由最后一次请求负责释放，避免连点时旧回调提前摘掉桥接层。
/// </summary>
public sealed class BackdropTransitionGate
{
    private int _version;
    private bool _maskActive;
    private bool _closed;

    public int Version => _version;

    public bool MaskActive => _maskActive;

    public bool IsClosed => _closed;

    /// <summary>开始一次新请求，返回用于判断回调是否仍有效的版本号。</summary>
    public int Request()
    {
        if (_closed) return _version;
        return ++_version;
    }

    /// <summary>作废当前所有异步回调，并要求调用方同步释放遮罩。</summary>
    public void Invalidate()
    {
        if (_closed) return;
        _maskActive = false;
        _version++;
    }

    public bool IsCurrent(int version) => !_closed && version == _version;

    public void AcquireMask(int version)
    {
        if (IsCurrent(version)) _maskActive = true;
    }

    public void ReleaseMask() => _maskActive = false;

    public void Close()
    {
        _closed = true;
        _maskActive = false;
        _version++;
    }
}

/// <summary>
/// 背景材质切换是否允许使用过渡遮罩。高对比度、关闭动效、
/// 不可见/最小化、根节点未加载或主题明暗发生变化时直接瞬切。
/// </summary>
public static class BackdropTransitionPolicy
{
    public static bool ShouldAnimate(
        bool motionEnabled,
        bool qualityOff,
        bool highContrast,
        bool windowVisible,
        bool minimized,
        bool rootLoaded,
        bool hasAppliedKey,
        bool themeChanged)
        => motionEnabled
           && !qualityOff
           && !highContrast
           && windowVisible
           && !minimized
           && rootLoaded
           && hasAppliedKey
           && !themeChanged;

    /// <summary>
    /// 磨砂（Acrylic）与磨砂（玻璃）（FrostedGlass）共享同一套调色板与表层遮罩，
    /// 最终画面与底层原生玻璃观感高度一致，可在同一 UI 帧内原子换场，
    /// 不叠加任何会改变背景明暗的过渡罩层。
    /// </summary>
    public static bool IsFrostedGlassPair(EffectiveBackdropKind? from, EffectiveBackdropKind to)
        => from is { } previous
           && ((previous == EffectiveBackdropKind.Acrylic && to == EffectiveBackdropKind.FrostedGlass)
               || (previous == EffectiveBackdropKind.FrostedGlass && to == EffectiveBackdropKind.Acrylic));

    /// <summary>
    /// 构造窗口背景材质与外观缓存键；仅纳入持久视觉配置与持久动效偏好，
    /// 不随窗口隐藏到托盘或后台抑制状态翻转，保证唤醒时直接命中既有缓存键。
    /// </summary>
    public static (string VisualKey, string FullKey) BuildBackdropStateKey(
        string styleKey,
        bool dark,
        bool pureBlackDark,
        bool enableBackdrop,
        bool captureGuard,
        string? accentColorHex,
        bool unifiedSurface,
        bool highContrast,
        string? fallbackReason,
        bool preferenceMotionBlur)
    {
        var visualKey = $"{styleKey}|{dark}|{pureBlackDark}|{enableBackdrop}|{captureGuard}";
        var key = $"{visualKey}|{accentColorHex}|{unifiedSurface}|{highContrast}|{fallbackReason}|{preferenceMotionBlur}";
        return (visualKey, key);
    }
}
