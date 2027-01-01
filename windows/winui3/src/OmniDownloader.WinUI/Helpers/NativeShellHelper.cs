using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// Windows 原生壳层能力封装：Mica/Acrylic 背景降级、标题栏配色适配、剪贴板、文件/文件夹选择器与带 LRU 缓存的图片安全加载
/// </summary>
public static partial class NativeShellHelper
{
    private delegate IntPtr SubclassProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmNcPaint = 0x0085;
    private const uint WmNcActivate = 0x0086;
    private const uint WmNcDestroy = 0x0082;
    private const uint RdwFrame = 0x0400;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwUpdatenow = 0x0100;
    private const int GclpHbrBackground = -10;
    private const int NullBrush = 5;
    private const int DwmwaCloak = 13;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private static readonly UIntPtr AntiFlickerSubclassId = new(0x4F4D4E49);
    private static readonly object SubclassLock = new();
    private static readonly Dictionary<IntPtr, SubclassProcDelegate> SubclassProcs = new();
    private static readonly Dictionary<IntPtr, uint> TopEdgeColorRefs = new();
    private static readonly Dictionary<IntPtr, bool> ExtendedTitleWindows = new();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static void SendWindowClose(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            _ = PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>
    /// 启动早期通过 DWMWA_CLOAK 隐藏窗口内容，待首帧背景与材质提交后再解除，避免黑窗/白边闪现。
    /// </summary>
    internal static void SetWindowCloaked(IntPtr hwnd, bool cloaked)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var value = cloaked ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int));
        }
        catch
        {
        }
    }

    /// <summary>
    /// 首帧显示前同步写入暗色标题栏、DWM 边框与顶部边缘色，避免默认白色非客户区先于 XAML 出现。
    /// </summary>
    internal static void ApplyEarlyWindowFrameTheme(
        IntPtr hwnd,
        bool dark,
        bool pureBlackDark,
        EffectiveBackdropKind kind)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var darkValue = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkValue, sizeof(int));

            var isSolid = kind is EffectiveBackdropKind.Solid or EffectiveBackdropKind.MonochromeHalftone;
            uint topEdgeColorRef = (dark && pureBlackDark)
                ? 0x00000000u
                : dark
                    ? (isSolid ? 0x00221D1Cu : 0x002C2C2Cu)
                    : (isSolid ? 0x00F9F5F4u : 0x00F9F9F9u);
            lock (SubclassLock)
            {
                TopEdgeColorRefs[hwnd] = topEdgeColorRef;
            }

            var borderColorRef = ResolveWindowBorderColorRef(kind, dark, pureBlackDark);
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColorRef, sizeof(uint));
            if (kind == EffectiveBackdropKind.Aero) UpdateGhostAeroBorder(hwnd);
        }
        catch
        {
        }
    }

    /// <summary>首帧暗色与目标材质解析；不依赖窗口已加载，供构造期 DWM 预置使用。</summary>
    internal static (bool Dark, bool PureBlackDark, EffectiveBackdropKind Kind) ResolveEarlyWindowFrameTheme()
    {
        var state = AppServices.Current.LocalState.Current;
        var dark = PreferredThemeDark();
        if (GlassEnvironment.HighContrast)
        {
            var background = GlassEnvironment.Background;
            dark = background.R + background.G + background.B < 384;
        }
        var pureBlack = dark && state.UsePureBlackDarkMode;
        var kind = ResolveEffectiveKindForState(state.BackdropStyle, dark, pureBlack);
        return (dark, pureBlack, kind);
    }

    /// <summary>
    /// 唤醒/恢复可见时只同步刷新 DWM 边框与 Aero 活动态，不触碰 SystemBackdrop 与 XAML 色板。
    /// </summary>
    internal static EffectiveBackdropKind RefreshWindowFrameTheme(
        Window window,
        FrameworkElement root,
        bool? aeroActive = null)
    {
        var state = AppServices.Current.LocalState.Current;
        var dark = root.ActualTheme == ElementTheme.Dark;
        if (GlassEnvironment.HighContrast)
        {
            var background = GlassEnvironment.Background;
            dark = background.R + background.G + background.B < 384;
        }
        var pureBlack = dark && state.UsePureBlackDarkMode;
        var kind = AppliedWindowBackdrops.TryGetValue(window, out var current)
            ? current.Kind
            : ResolveEffectiveKindForState(state.BackdropStyle, dark, pureBlack);
        var hwnd = WindowNative.GetWindowHandle(window);
        ApplyEarlyWindowFrameTheme(hwnd, dark, pureBlack, kind);
        if (kind == EffectiveBackdropKind.Aero && aeroActive.HasValue)
        {
            UpdateGhostAeroBorder(hwnd, aeroActive);
        }
        return kind;
    }

    private static EffectiveBackdropKind ResolveEffectiveKindForState(string? style, bool dark, bool pureBlackDark)
    {
        var styleKey = BackdropStyleLogic.NormalizeStyle(style);
        var kind = BackdropStyleLogic.ResolveEffectiveKind(
            styleKey,
            dark,
            pureBlackDark,
            IsMicaSupportedSafe(),
            IsAcrylicSupportedSafe(),
            transparentSupported: styleKey is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey ? GlassEnvironment.FallbackReason is null : null,
            screenCaptureActive: IsRecordingToolRunning,
            aeroCaptureFallbackEnabled: IsScreenCaptureGuardActive);
        if (GlassEnvironment.HighContrast ||
            BackdropStyleLogic.IsCustom(kind) && !BackdropStyleLogic.IsHalftone(kind) && GlassEnvironment.FallbackReason is not null)
        {
            kind = EffectiveBackdropKind.Solid;
        }
        return kind;
    }

    private static uint ResolveWindowBorderColorRef(EffectiveBackdropKind kind, bool dark, bool pureBlackDark)
    {
        if (kind == EffectiveBackdropKind.Aero) return 0xFFFFFFFFu;
        return dark
            ? (pureBlackDark ? 0x00181818u : 0x0032343Cu)
            : 0xFFFFFFFFu;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref Win32Rect lprc, IntPtr hbr);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins pMarInset);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private const int MaxCachedImages = 72;
    private static long _encodedLimit = 16 * 1024 * 1024;
    internal static long TrimEncodedImages(ResourceBudget budget)
    {
        lock (CacheLock)
        {
            var previous = _cachedBytesTotal;
            _encodedLimit = Math.Min(16 * ResourceBudget.MiB, budget.ImageCacheMaxBytes / 8);
            while (_cachedBytesTotal > _encodedLimit && ImageLruList.Last is { } last)
                RemoveCachedImageBytes(last.Value.Url);
            return previous - _cachedBytesTotal;
        }
    }
    private const int MaxFailedImageUrls = 256;

    /// <summary>
    /// 窗口最小化或隐藏至托盘期间开启，跳过非必要 UI 过渡动画以将 GPU/CPU 降至最低。
    /// </summary>
    private static bool _suppressNonEssentialAnimations;
    public static bool SuppressNonEssentialAnimations
    {
        get => _suppressNonEssentialAnimations;
        set { _suppressNonEssentialAnimations=value; Motion.Suppress(value); }
    }

    private static readonly HttpClient ImageHttp = CreateImageHttpClient();
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Url, byte[] Bytes)>> ImageByteCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Url, byte[] Bytes)> ImageLruList = new();
    private static long _cachedBytesTotal;
    private static readonly ConcurrentDictionary<string, DateTimeOffset> FailedImageUrls = new(StringComparer.Ordinal);
    private static readonly SharedImageRequests InflightImageDownloads = new();
    private static readonly object RevealedThumbsLock = new();
    private static readonly HashSet<string> RevealedThumbKeys = new(StringComparer.Ordinal);
    private static readonly Queue<string> RevealedThumbOrder = new();
    private const int MaxRevealedThumbKeys = 512;
    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.Image, ThumbLoadState> BoundImageStates = new();

    private sealed class ThumbLoadState
    {
        public long Generation;
        public string ActiveKey = string.Empty;
        public string LoadedKey = string.Empty;
        public long PendingRevealGen;
        public bool PendingFadeIn;
        public bool IsRevealed;
        public CancellationTokenSource? Cts;
        public bool HooksAttached;
        public bool DispatchQueued;
    }
    /// <summary>Shared compositor entry point; replacement preserves current presentation.</summary>
    public static void PlayFadeIn(UIElement? element, int durationMs = MotionProfile.Page, double fromOffsetY = 0, double fromOffsetX = 0)
        => Motion.Arrive(element,durationMs,(float)fromOffsetY,(float)fromOffsetX);

    public static void FadeSetVisibility(UIElement? element, bool visible, int durationMs = MotionProfile.Transient, double slideY = 0)
        => Motion.SetVisible(element,visible,durationMs,(float)slideY);

    public static readonly DependencyProperty BoundThumbnailUrlProperty =
        DependencyProperty.RegisterAttached(
            "BoundThumbnailUrl",
            typeof(string),
            typeof(NativeShellHelper),
            new PropertyMetadata(string.Empty, OnThumbnailBindingChanged));

    public static string GetBoundThumbnailUrl(DependencyObject obj) => (string)(obj.GetValue(BoundThumbnailUrlProperty) ?? string.Empty);
    public static void SetBoundThumbnailUrl(DependencyObject obj, string? value) => obj.SetValue(BoundThumbnailUrlProperty, value ?? string.Empty);

    public static readonly DependencyProperty BoundTaskIdProperty =
        DependencyProperty.RegisterAttached(
            "BoundTaskId",
            typeof(string),
            typeof(NativeShellHelper),
            new PropertyMetadata(string.Empty, OnThumbnailBindingChanged));

    public static string GetBoundTaskId(DependencyObject obj) => (string)(obj.GetValue(BoundTaskIdProperty) ?? string.Empty);
    public static void SetBoundTaskId(DependencyObject obj, string? value) => obj.SetValue(BoundTaskIdProperty, value ?? string.Empty);

    public static readonly DependencyProperty ThumbnailDecodeWidthProperty =
        DependencyProperty.RegisterAttached(
            "ThumbnailDecodeWidth",
            typeof(int),
            typeof(NativeShellHelper),
            new PropertyMetadata(280));

    public static int GetThumbnailDecodeWidth(DependencyObject obj) => (int)(obj.GetValue(ThumbnailDecodeWidthProperty) ?? 280);
    public static void SetThumbnailDecodeWidth(DependencyObject obj, int value) => obj.SetValue(ThumbnailDecodeWidthProperty, value);

    private static ThumbLoadState GetThumbState(Microsoft.UI.Xaml.Controls.Image img) =>
        BoundImageStates.GetValue(img, static _ => new ThumbLoadState());

    private static FrameworkElement? FindThumbnailPlaceholder(Microsoft.UI.Xaml.Controls.Image img)
    {
        if (img.Parent is not Microsoft.UI.Xaml.Controls.Panel panel) return null;
        for (var i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is FrameworkElement fe && !ReferenceEquals(fe, img) && fe is not Microsoft.UI.Xaml.Controls.Image)
            {
                return fe;
            }
        }
        return null;
    }

    private static void RestoreThumbnailPlaceholder(Microsoft.UI.Xaml.Controls.Image img, ThumbLoadState state)
    {
        Motion.Settle(img);
        img.Opacity = 0;
        img.Source = null;
        state.LoadedKey = string.Empty;
        state.PendingRevealGen = 0;
        state.IsRevealed = false;
        if (FindThumbnailPlaceholder(img) is { } placeholder)
        {
            Motion.Settle(placeholder);
            placeholder.Opacity = 1;
        }
    }

    private static void CompleteVerifiedThumbnailReveal(Microsoft.UI.Xaml.Controls.Image img, ThumbLoadState state, long expectedGen, string expectedKey)
    {
        if (state.Generation != expectedGen || state.PendingRevealGen != expectedGen || !img.IsLoaded) return;
        if (img.Source is not BitmapSource bmp || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0) return;

        var liveKey = $"{ResolveEffectiveBoundUrl(img)}##{GetBoundTaskId(img).Trim()}";
        if (!string.Equals(liveKey, expectedKey, StringComparison.Ordinal))
        {
            RestoreThumbnailPlaceholder(img, state);
            return;
        }

        if (state.IsRevealed) return;
        state.IsRevealed = true;
        MarkThumbRevealed(expectedKey);
        CrossfadeRevealedThumbnail(img, FindThumbnailPlaceholder(img), animate: state.PendingFadeIn && img.XamlRoot is not null);
    }

    /// <summary>
    /// 图片就绪与占位图标的 GPU 交叉融合揭示：图片 200ms 淡入，占位图标延迟 40ms 后 140ms 淡出，消除暗闪。
    /// </summary>
    public static void CrossfadeRevealedThumbnail(Microsoft.UI.Xaml.Controls.Image? img, UIElement? placeholder, bool animate)
    {
        if (img is null) return;
        if (animate && Motion.Enabled)
        {
            var imgVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(img);
            if (imgVisual.Opacity < 0.05f || img.Opacity < 0.05)
            {
                imgVisual.Opacity = 0f;
            }
            img.Opacity = 1;
            CompositionVectorHelper.AnimateScalar(imgVisual, "Opacity", 1f, Motion.ScaledDuration(200), MotionProfile.EnterCurve);

            if (placeholder is not null)
            {
                var phVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(placeholder);
                phVisual.Opacity = (float)placeholder.Opacity;
                CompositionVectorHelper.AnimateScalar(
                    phVisual,
                    "Opacity",
                    0f,
                    Motion.ScaledDuration(140),
                    MotionProfile.FadeOutCurve,
                    delayMs: Motion.ScaledDuration(40));
            }
            return;
        }

        Motion.Settle(img);
        img.Opacity = 1;
        if (placeholder is not null)
        {
            Motion.Settle(placeholder);
            placeholder.Opacity = 0;
        }
    }

    private static void CancelPendingThumbRequest(ThumbLoadState state)
    {
        if (state.Cts is null) return;
        try { state.Cts.Cancel(); state.Cts.Dispose(); } catch { }
        state.Cts = null;
    }

    private static void OnThumbnailBindingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Microsoft.UI.Xaml.Controls.Image img) return;
        EnsureThumbnailLifecycleHooked(img);
        var state = GetThumbState(img);
        var url = ResolveEffectiveBoundUrl(img);
        var taskId = GetBoundTaskId(img).Trim();
        var nextKey = $"{url}##{taskId}";

        if (img.Source is not null && state.IsRevealed && string.Equals(state.LoadedKey, nextKey, StringComparison.Ordinal))
        {
            return;
        }

        // 容器复用或绑定变更时立即取消旧请求并恢复对应类型的语义占位，避免错图跨容器闪烁
        state.Generation++;
        CancelPendingThumbRequest(state);
        RestoreThumbnailPlaceholder(img, state);
        if (img.IsLoaded)
        {
            ScheduleBoundImageReload(img, state);
        }
    }

    private static void EnsureThumbnailLifecycleHooked(Microsoft.UI.Xaml.Controls.Image img)
    {
        var state = GetThumbState(img);
        if (state.HooksAttached) return;
        state.HooksAttached = true;

        img.ImageOpened += (_, _) =>
        {
            var s = GetThumbState(img);
            if (s.PendingRevealGen > 0 && s.PendingRevealGen == s.Generation)
            {
                CompleteVerifiedThumbnailReveal(img, s, s.PendingRevealGen, s.LoadedKey);
            }
        };

        img.ImageFailed += (_, _) =>
        {
            var s = GetThumbState(img);
            s.Generation++;
            CancelPendingThumbRequest(s);
            RestoreThumbnailPlaceholder(img, s);
        };

        img.Loaded += (_, _) =>
        {
            var s = GetThumbState(img);
            ScheduleBoundImageReload(img, s);
        };

        img.Unloaded += (_, _) =>
        {
            var s = GetThumbState(img);
            s.Generation++;
            CancelPendingThumbRequest(s);
            // 仅在元素真正离开可视树保持卸载状态时释放离屏图像表面，恢复占位并保留内存有界 LRU 字节缓存
            img.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!img.IsLoaded)
                {
                    RestoreThumbnailPlaceholder(img, s);
                }
            });
        };
    }

    private static void ScheduleBoundImageReload(Microsoft.UI.Xaml.Controls.Image img, ThumbLoadState state)
    {
        if (img.DispatcherQueue is { } dq)
        {
            if (state.DispatchQueued) return;
            state.DispatchQueued = true;
            dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                state.DispatchQueued = false;
                if (img.IsLoaded)
                {
                    _ = ReloadBoundImageAsync(img);
                }
            });
        }
        else
        {
            _ = ReloadBoundImageAsync(img);
        }
    }

    private static string ResolveEffectiveBoundUrl(Microsoft.UI.Xaml.Controls.Image img)
    {
        var bound = GetBoundThumbnailUrl(img);
        if (!string.IsNullOrWhiteSpace(bound)) return bound.Trim();
        return (img.Tag as string)?.Trim() ?? string.Empty;
    }

    private static bool IsThumbRevealedBefore(string bindingKey)
    {
        lock (RevealedThumbsLock) return RevealedThumbKeys.Contains(bindingKey);
    }

    private static void MarkThumbRevealed(string bindingKey)
    {
        if (string.IsNullOrWhiteSpace(bindingKey)) return;
        lock (RevealedThumbsLock)
        {
            if (!RevealedThumbKeys.Add(bindingKey)) return;
            RevealedThumbOrder.Enqueue(bindingKey);
            while (RevealedThumbOrder.Count > MaxRevealedThumbKeys)
            {
                RevealedThumbKeys.Remove(RevealedThumbOrder.Dequeue());
            }
        }
    }

    private static async Task ReloadBoundImageAsync(Microsoft.UI.Xaml.Controls.Image img)
    {
        var state = GetThumbState(img);
        var url = ResolveEffectiveBoundUrl(img);
        var taskId = GetBoundTaskId(img).Trim();
        var cacheKey = $"{url}##{taskId}";

        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(taskId))
        {
            state.Generation++;
            CancelPendingThumbRequest(state);
            RestoreThumbnailPlaceholder(img, state);
            return;
        }

        if (img.Source is not null && state.IsRevealed && string.Equals(state.LoadedKey, cacheKey, StringComparison.Ordinal))
        {
            return;
        }
        if (state.Cts is { IsCancellationRequested: false } && string.Equals(state.ActiveKey, cacheKey, StringComparison.Ordinal))
        {
            return;
        }

        var gen = ++state.Generation;
        CancelPendingThumbRequest(state);
        RestoreThumbnailPlaceholder(img, state);

        var cts = new CancellationTokenSource();
        state.Cts = cts;
        state.ActiveKey = cacheKey;

        var normalizedUrl = ResolveNormalizedImageUrl(url);
        var byteCacheKey = string.IsNullOrWhiteSpace(normalizedUrl) ? $"task://{taskId}" : normalizedUrl;
        var hasWarmBytes = TryGetCachedImageBytes(byteCacheKey, out _);
        var revealedBefore = IsThumbRevealedBefore(cacheKey);

        var target = img.ActualWidth > 1 ? img.ActualWidth : Math.Max(1, GetThumbnailDecodeWidth(img));
        var decodeWidth = ThumbnailWidth(target, img.XamlRoot?.RasterizationScale ?? 1);

        var bmp = await LoadImageAsync(url, decodePixelWidth: decodeWidth, ct: cts.Token, taskId: taskId);
        if (state.Generation != gen || cts.IsCancellationRequested || !img.IsLoaded) return;

        var latestKey = $"{ResolveEffectiveBoundUrl(img)}##{GetBoundTaskId(img).Trim()}";
        if (bmp is null || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0 || !string.Equals(latestKey, cacheKey, StringComparison.Ordinal))
        {
            RestoreThumbnailPlaceholder(img, state);
            return;
        }

        state.LoadedKey = cacheKey;
        state.PendingRevealGen = gen;
        // 首次显现保留柔和淡入；长列表高速滚动复用且已缓存/显示过则直接切图，避免整列同步闪烁
        state.PendingFadeIn = !(hasWarmBytes && revealedBefore);
        state.IsRevealed = false;
        img.Source = bmp;

        // WinUI 内存 SetSourceAsync 解码完成时 PixelWidth 已就绪；兜底在短延迟后确认 ImageOpened 并显示，避免极少数场景卡在透明态
        await Task.Delay(32, cts.Token).ContinueWith(static _ => { }, TaskScheduler.Default);
        if (state.Generation == gen && !cts.IsCancellationRequested && img.IsLoaded && !state.IsRevealed)
        {
            img.DispatcherQueue?.TryEnqueue(() =>
            {
                if (state.Generation == gen && !state.IsRevealed)
                {
                    CompleteVerifiedThumbnailReveal(img, state, gen, cacheKey);
                }
            });
        }
    }

    /// <summary>
    /// 按 Image.Tag 绑定地址安全异步加载缩略图：兼容 ItemsRepeater 容器回收复用，URL 变化时先清除旧图并重载。
    /// </summary>
    public static Task LoadBoundThumbnailAsync(Microsoft.UI.Xaml.Controls.Image img, int decodePixelWidth)
    {
        if (img is null) return Task.CompletedTask;
        SetThumbnailDecodeWidth(img, decodePixelWidth);
        EnsureThumbnailLifecycleHooked(img);
        return ReloadBoundImageAsync(img);
    }

    private static SolidColorBrush? _pureBlackBrush;
    private static SolidColorBrush? _darkBgBrush;
    private static SolidColorBrush? _lightBgBrush;
    private static SolidColorBrush? _transparentBrush;
    private static SolidColorBrush? _aeroDarkBgBrush;
    private static SolidColorBrush? _aeroLightBgBrush;
    private static SolidColorBrush? _wallpaperMicaBrush;
    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.Panel, SolidColorBrush> RootSurfaceBrushes = new();
    private static long _backdropEpoch;
    private static readonly ConditionalWeakTable<Window, BoxedBackdropState> AppliedWindowBackdrops = new();

    private sealed class BoxedBackdropState
    {
        public EffectiveBackdropKind Kind { get; set; }
        public string StyleKey { get; set; } = string.Empty;
        public bool IsDark { get; set; }
        public bool PureBlackDark { get; set; }
        public long Epoch { get; set; }
        public string? FailureReason { get; set; }
    }

    private static bool BackdropBindingValid(Window window, EffectiveBackdropKind kind)
    {
        var hwnd = WindowNative.GetWindowHandle(window);
        if (kind is EffectiveBackdropKind.Solid or EffectiveBackdropKind.MonochromeHalftone)
            return window.SystemBackdrop is null && !HasPendingNativeBackdropCleanup(hwnd);
        // 磨砂（玻璃）期间控制器目标被挂起、由原生玻璃通道接管，属于有效绑定。
        if (kind == EffectiveBackdropKind.FrostedGlass && IsSuspendedGlassWindow(hwnd))
            return window.SystemBackdrop is SafeSystemBackdropBase { IsTargetSuspended: true };
        return window.SystemBackdrop switch
        {
            SafeSystemBackdropBase system => system.EnsureCurrentBinding(),
            TransparentGlassBackdrop glass => kind is EffectiveBackdropKind.Aero or EffectiveBackdropKind.FrostedGlass && glass.EnsureCurrentBinding(),
            _ => kind == EffectiveBackdropKind.NativeOriginal && !IsMicaSupportedSafe() && !IsAcrylicSupportedSafe()
        };
    }

    private static void ReplaceWindowBackdrop(Window window, SystemBackdrop? next)
    {
        if (ReferenceEquals(window.SystemBackdrop, next))
        {
            if (next is null && HasPendingNativeBackdropCleanup(WindowNative.GetWindowHandle(window)))
                ResetNativeBackdropState(WindowNative.GetWindowHandle(window));
            return;
        }
        SetSuspendedGlassWindow(WindowNative.GetWindowHandle(window), false);
        if(WindowMaterialTrace.Log.IsEnabled())WindowMaterialTrace.Mark(WindowNative.GetWindowHandle(window),"controller-replaced",$"{(window.SystemBackdrop is {} old?System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(old):0)}:{(next is not null?System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(next):0)}");
        // Disconnect the previous target/controller before connecting another
        // owner to the same WinUI backdrop link or changing the HWND policy.
        if (window.SystemBackdrop is not null) window.SystemBackdrop = null;
        ResetNativeBackdropState(WindowNative.GetWindowHandle(window));
        if (next is not null) window.SystemBackdrop = next;
    }

    private static HttpClient CreateImageHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxConnectionsPerServer = 8
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36");
        return client;
    }

    public static BorderlessWindowChromeHelper? ConfigureWindowChrome(
        Window window,
        FrameworkElement titleBarDragRegion,
        int baseWidth = 1100,
        int baseHeight = 760,
        Microsoft.UI.Xaml.Controls.Grid? win10ResizeLayer = null,
        Action<bool>? onMaximizedChanged = null)
    {
        var hwnd = WindowNative.GetWindowHandle(window);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        // 按显示器真实 DPI 计算默认窗口尺寸并限制在工作区内，避免高分屏过小
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var targetW = (int)Math.Round(baseWidth * scale);
        var targetH = (int)Math.Round(baseHeight * scale);
        try
        {
            var workArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).WorkArea;
            targetW = Math.Min(targetW, Math.Max(720, workArea.Width - 64));
            targetH = Math.Min(targetH, Math.Max(540, workArea.Height - 64));
        }
        catch
        {
        }
        appWindow.Resize(new SizeInt32(targetW, targetH));
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath))
        {
            appWindow.SetIcon(icoPath);
        }

        var useWin10Borderless = !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            && win10ResizeLayer is not null
            && AppWindowTitleBar.IsCustomizationSupported();

        // 拦截 Win32 WM_ERASEBKGND 默认白底重绘；若主窗口在 Win10 下启用无原生框线模式，则不再需要 WindowDC 顶部补绘
        AttachAntiFlickerGuard(hwnd, hasExtendedTitleBar: AppWindowTitleBar.IsCustomizationSupported() && !useWin10Borderless);

        ApplyWindowBackdrop(
            window,
            AppServices.Current.LocalState.Current.BackdropStyle,
            ThemeAppearanceLogic.ResolveEffectiveDark(
                AppServices.Current.LocalState.Current.Theme,
                IsOsDarkTheme(),
                false,
                false),
            AppServices.Current.LocalState.Current.UsePureBlackDarkMode);

        if (useWin10Borderless)
        {
            return new BorderlessWindowChromeHelper(
                window,
                titleBarDragRegion,
                win10ResizeLayer!,
                onMaximizedChanged,
                useNativeMove: true);
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            window.ExtendsContentIntoTitleBar = true;
            window.SetTitleBar(titleBarDragRegion);
            titleBarDragRegion.Loaded += (_, _) =>
            {
                try { window.SetTitleBar(titleBarDragRegion); } catch { }
            };
        }

        return null;
    }

    private static (EffectiveBackdropKind Kind, string StyleKey, Color SurfaceBase, bool BackdropInstanceReplaced) ApplyWindowBackdrop(
        Window window,
        string? requestedStyle,
        bool isDark,
        bool pureBlackDark)
    {
        var micaSupported = false;
        var acrylicSupported = false;
        try { micaSupported = MicaController.IsSupported(); } catch { }
        try { acrylicSupported = DesktopAcrylicController.IsSupported(); } catch { }

        var styleKey = BackdropStyleLogic.NormalizeStyle(requestedStyle);
        var kind = BackdropStyleLogic.ResolveEffectiveKind(
            styleKey,
            isDark,
            pureBlackDark,
            micaSupported,
            acrylicSupported,
            transparentSupported: styleKey is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey ? GlassEnvironment.FallbackReason is null : null,
            screenCaptureActive: IsRecordingToolRunning,
            aeroCaptureFallbackEnabled: IsScreenCaptureGuardActive);
        if (GlassEnvironment.HighContrast || BackdropStyleLogic.IsCustom(kind) && !BackdropStyleLogic.IsHalftone(kind) && GlassEnvironment.FallbackReason is not null) kind = EffectiveBackdropKind.Solid;

        var surfaceBase = ResolveSurfaceColor(kind, isDark, pureBlackDark);

        if (AppliedWindowBackdrops.TryGetValue(window, out var current)
            && current.Kind == kind
            && string.Equals(current.StyleKey, styleKey, StringComparison.Ordinal)
            && current.IsDark == isDark
            && current.PureBlackDark == pureBlackDark
            && BackdropBindingValid(window, kind))
        {
            return (kind, styleKey, surfaceBase, false);
        }

        var replacedInstance = false;
        try
        {
            switch (kind)
            {
                case EffectiveBackdropKind.NativeOriginal:
                    // 完整还原加入 Ghost 背景之前的系统原生参数（Win11 原生 Mica Base / Win10 原生 DesktopAcrylic），并经安全包装层兜底主题切换异常
                    if (micaSupported)
                    {
                        if (window.SystemBackdrop is not SafeMicaBackdrop origMica || (!origMica.MatchesKind(MicaKind.Base) || !origMica.EnsureCurrentBinding()))
                        {
                            replacedInstance = true;
                            ReplaceWindowBackdrop(window, new SafeMicaBackdrop(MicaKind.Base));
                        }
                    }
                    else if (acrylicSupported)
                    {
                        if (window.SystemBackdrop is not ConfigurableAcrylicBackdrop origAcrylic || (!origAcrylic.MatchesConfiguration(DesktopAcrylicKind.Default, isNativeDefault: true) || !origAcrylic.EnsureCurrentBinding()))
                        {
                            replacedInstance = true;
                            ReplaceWindowBackdrop(window, ConfigurableAcrylicBackdrop.CreateNativeDefault());
                        }
                    }
                    else
                    {
                        replacedInstance = window.SystemBackdrop is not null;
                        ReplaceWindowBackdrop(window, null);
                    }
                    break;

                case EffectiveBackdropKind.MicaBase:
                    if (window.SystemBackdrop is not SafeMicaBackdrop mb || (!mb.MatchesKind(MicaKind.Base) || !mb.EnsureCurrentBinding()))
                    {
                        replacedInstance = true;
                        ReplaceWindowBackdrop(window, new SafeMicaBackdrop(MicaKind.Base));
                    }
                    break;

                case EffectiveBackdropKind.MicaAlt:
                    if (window.SystemBackdrop is not SafeMicaBackdrop mba || (!mba.MatchesKind(MicaKind.BaseAlt) || !mba.EnsureCurrentBinding()))
                    {
                        replacedInstance = true;
                        ReplaceWindowBackdrop(window, new SafeMicaBackdrop(MicaKind.BaseAlt));
                    }
                    break;

                case EffectiveBackdropKind.Aero:
                case EffectiveBackdropKind.FrostedGlass:
                {
                    var spec = kind == EffectiveBackdropKind.FrostedGlass
                        ? GhostAccentSpec.FrostedGlass(isDark)
                        : GhostAccentSpec.Aero;
                    var hwnd = WindowNative.GetWindowHandle(window);
                    // 磨砂 → 磨砂（玻璃）：保留现有亚克力控制器对象，只挂起它的背景目标并改由原生玻璃通道接管，
                    // 不更换 window.SystemBackdrop，因此不会出现拆装背景对象造成的中间帧；磨砂本身的实现与参数不变。
                    if (kind == EffectiveBackdropKind.FrostedGlass &&
                        window.SystemBackdrop is ConfigurableAcrylicBackdrop acrylicForGlass &&
                        GlassEnvironment.FallbackReason is null)
                    {
                        // 先让原生玻璃通道（accent 与逐像素透明）就绪，再摘除控制器目标并换透明画刷，
                        // 使切换帧始终有已着色的玻璃背景，不露出未着色的桌面或空背景。
                        SetGhostAccent(hwnd, EffectiveGhostAccent(hwnd, spec));
                        SetTransparentComposition(hwnd, true);
                        acrylicForGlass.SuspendTargetForNativeGlass();
                        SetSuspendedGlassWindow(hwnd, true);
                        SetGhostAccent(hwnd, EffectiveGhostAccent(hwnd, spec));
                        break;
                    }
                    if (window.SystemBackdrop is not TransparentGlassBackdrop glass || !glass.UpdateAccent(spec))
                    {
                        replacedInstance = true;
                        SetSuspendedGlassWindow(hwnd, false);
                        ReplaceWindowBackdrop(window, new TransparentGlassBackdrop(spec));
                        // WinUI enables HostBackdrop after OnTargetConnected.
                        // Apply the native accent after that setter, inside the same guarded
                        // handover so a native failure commits the safe fallback.
                        SetGhostAccent(hwnd, EffectiveGhostAccent(hwnd, spec));
                    }
                    break;
                }

                case EffectiveBackdropKind.MonochromeHalftone:
                    // Paper is a fully opaque XAML/Composition output, not a
                    // transparent glass controller. Sampling is a separate input.
                    replacedInstance = window.SystemBackdrop is not null;
                    ReplaceWindowBackdrop(window, null);
                    break;

                case EffectiveBackdropKind.Acrylic:
                {
                    // Use a controller-owned surface with an opaque fallback. A successful
                    // HWND accent call does not guarantee that DWM rendered the blur.
                    var (color, tintOp, lumOp, fallbackColor) = WindowAcrylicSpec.Resolve(isDark);
                    var tint = WindowMaterialPalette.ToUiColor(color);
                    var fallback = WindowMaterialPalette.ToUiColor(fallbackColor);
                    var acrylicHwnd = WindowNative.GetWindowHandle(window);
                    if (window.SystemBackdrop is ConfigurableAcrylicBackdrop acr && IsSuspendedGlassWindow(acrylicHwnd))
                    {
                        // 从“挂起控制器 + 原生玻璃”回到磨砂：先恢复控制器目标，全程不更换 window.SystemBackdrop。
                        // 原生玻璃 accent/透明通道由 ResumeTarget 在控制器画刷提交后延迟撤销，避免中间暗帧。
                        acr.ResumeTarget();
                        SetSuspendedGlassWindow(acrylicHwnd, false);
                    }
                    if (window.SystemBackdrop is ConfigurableAcrylicBackdrop acrylic && acrylic.EnsureCurrentBinding() && acrylic.TryUpdateCustomConfiguration(DesktopAcrylicKind.Thin, tint, tintOp, lumOp, fallback))
                    {
                        // Existing custom controller updated in place.
                    }
                    else
                    {
                        replacedInstance = true;
                        ReplaceWindowBackdrop(window, new ConfigurableAcrylicBackdrop(DesktopAcrylicKind.Thin, tint, tintOp, lumOp, fallback));
                    }
                    break;
                }

                default:
                    replacedInstance = window.SystemBackdrop is not null;
                    ReplaceWindowBackdrop(window, null);
                    break;
            }

            if (window.SystemBackdrop is SafeSystemBackdropBase { ConnectionFailure: { } failure })
                throw new InvalidOperationException("Backdrop controller initialization failed", failure);
            AppliedWindowBackdrops.AddOrUpdate(window, new BoxedBackdropState
            {
                Kind = kind,
                StyleKey = styleKey,
                IsDark = isDark,
                PureBlackDark = pureBlackDark,
                Epoch = Interlocked.Increment(ref _backdropEpoch)
            });
        }
        catch (Exception error)
        {
            AppServices.WriteCrashLog("Backdrop.Apply", error);
            try
            {
                ReplaceWindowBackdrop(window, null);
            }
            catch (Exception cleanupError)
            {
                AppServices.WriteCrashLog("Backdrop.NativeCleanup", cleanupError);
            }
            // Native undo can itself remain pending. Do not report an unbound
            // target as successful; the opaque fallback is local runtime state.
            AppliedWindowBackdrops.AddOrUpdate(window, new BoxedBackdropState
            {
                Kind = EffectiveBackdropKind.Solid,
                StyleKey = styleKey,
                FailureReason = error.GetType().Name,
                IsDark = isDark,
                PureBlackDark = pureBlackDark,
                Epoch = Interlocked.Increment(ref _backdropEpoch)
            });
            return (EffectiveBackdropKind.Solid, BackdropStyleLogic.SolidKey, ResolveSurfaceColor(EffectiveBackdropKind.Solid, isDark, pureBlackDark), true);
        }

        return (kind, styleKey, surfaceBase, replacedInstance);
    }

    internal static Color StartupSurface(Microsoft.UI.Xaml.FrameworkElement root)
    {
        var state = AppServices.Current.LocalState.Current;
        var dark = ThemeAppearanceLogic.ResolveEffectiveDark(state.Theme, IsOsDarkTheme(),
            root.IsLoaded && root.RequestedTheme == ElementTheme.Default, root.ActualTheme == ElementTheme.Dark);
        return ResolveSurfaceColor(EffectiveBackdropKind.Solid, dark, state.UsePureBlackDarkMode);
    }

    internal static double WindowScale(Window window) => Math.Max(96, GetDpiForWindow(WindowNative.GetWindowHandle(window))) / 96.0;

    private static Color ResolveSurfaceColor(EffectiveBackdropKind kind, bool isDark, bool pureBlackDark)
    {
        if (GlassEnvironment.HighContrast) return GlassEnvironment.Background;
        if (isDark && pureBlackDark) return Color.FromArgb(255, 0, 0, 0);
        return kind switch
        {
            EffectiveBackdropKind.WallpaperMica => DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(isDark, isAlt: false),
            EffectiveBackdropKind.WallpaperMicaAlt => DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(isDark, isAlt: true),
            _ => isDark ? Color.FromArgb(255, 24, 25, 27) : Color.FromArgb(255, 245, 246, 248)
        };
    }

    /// <summary>
    /// 为 WinUI 3 窗口挂载 Win32 防擦除闪烁与顶部白边抑制子类：
    /// 屏蔽 GDI 默认白底擦除、清除白底类画刷并在 Windows 10 下覆写扩展标题栏顶部 1px 非客户区白边。
    /// </summary>
    private static int _systemEnvironmentRefreshQueued;
    private static int _wallpaperRefreshQueued;

    /// <summary>
    /// 把系统主题/壁纸变更的玻璃层刷新合并去重后投递到 UI 队列：
    /// WndProc 同步消息里只做一次内存交换，重活全部延后到消息循环空闲时执行。
    /// </summary>
    private static void QueueSystemEnvironmentRefresh(bool systemChanged, bool wallpaperChanged)
    {
        if (systemChanged && Interlocked.Exchange(ref _systemEnvironmentRefreshQueued, 1) == 0)
        {
            if (!TryEnqueueUi(static () =>
                {
                    Volatile.Write(ref _systemEnvironmentRefreshQueued, 0);
                    try { GlassEnvironment.NotifySystemChanged(); } catch { }
                }))
            {
                Volatile.Write(ref _systemEnvironmentRefreshQueued, 0);
            }
        }

        if (wallpaperChanged && Interlocked.Exchange(ref _wallpaperRefreshQueued, 1) == 0)
        {
            if (!TryEnqueueUi(static () =>
                {
                    Volatile.Write(ref _wallpaperRefreshQueued, 0);
                    try { GlassScene.NotifyWallpaperChanged(); } catch { }
                }))
            {
                Volatile.Write(ref _wallpaperRefreshQueued, 0);
            }
        }
    }

    private static bool TryEnqueueUi(Action action)
    {
        try
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null) return false;
            return queue.TryEnqueue(() =>
            {
                try { action(); } catch { }
            });
        }
        catch
        {
            return false;
        }
    }

    public static void AttachAntiFlickerGuard(IntPtr hwnd, bool hasExtendedTitleBar = false)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var nullBrush = GetStockObject(NullBrush);
            if (nullBrush != IntPtr.Zero)
            {
                _ = SetClassLongPtr(hwnd, GclpHbrBackground, nullBrush);
            }
        }
        catch
        {
        }

        lock (SubclassLock)
        {
            if (hasExtendedTitleBar)
            {
                ExtendedTitleWindows[hwnd] = true;
            }
            if (SubclassProcs.ContainsKey(hwnd)) return;
        }

            SubclassProcDelegate? proc = null;
            proc = (hWnd, uMsg, wParam, lParam, uId, _) =>
            {
                if (uMsg == WmEraseBkgnd)
                {
                    if (TransparentWindows.Contains(hWnd)) ClearTransparentClient(hWnd, wParam);
                    return new IntPtr(1);
                }
                if (uMsg == 0x001A || uMsg == 0x031A)
                {
                    // 系统广播在同步窗口消息里：绝不直接触碰玻璃/合成层，
                    // 统一合并去重后投递回 UI 队列，杜绝广播期间的重入死锁。
                    UiHangWatchdog.Record("wndproc", "WM_SETTINGCHANGE");
                    QueueSystemEnvironmentRefresh(systemChanged: true, wallpaperChanged: uMsg == 0x001A && wParam == new IntPtr(0x14));
                    Motion.RequestSystemPreferenceRefresh("wm_settingchange");
                }
                if (uMsg is 0x031E or 0x007E)
                {
                    UiHangWatchdog.Record("wndproc", uMsg == 0x007E ? "WM_DISPLAYCHANGE" : "WM_DWMCOMPOSITIONCHANGED");
                    QueueTransparentCompositionRecovery(hWnd);
                }
                if (uMsg == 0x0218 && wParam.ToInt64() is 6 or 7 or 18)
                {
                    UiHangWatchdog.Record("wndproc", "WM_POWERBROADCAST");
                    QueueTransparentCompositionRecovery(hWnd);
                    Motion.RequestSystemPreferenceRefresh("wm_powerbroadcast");
                }

                if ((uMsg == WmNcPaint || uMsg == WmNcActivate) &&
                    !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    var res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                    if (TransparentWindows.Contains(hWnd))
                    {
                        RestoreTransparentClientAlpha(hWnd);
                    }
                    else PaintWindows10TopBorder(hWnd);
                    return res;
                }

                if (uMsg == WmNcDestroy)
                {
                    SubclassProcDelegate? removed = null;
                    lock (SubclassLock)
                    {
                        if (SubclassProcs.TryGetValue(hWnd, out var existing))
                        {
                            removed = existing;
                            SubclassProcs.Remove(hWnd);
                        }
                        TopEdgeColorRefs.Remove(hWnd);
                        TransparentWindows.Remove(hWnd);
                        PendingTransparentCleanups.Remove(hWnd);
                        GhostAccents.Remove(hWnd);
                        PendingGhostAeroCleanups.Remove(hWnd);
                        PendingNativeRecoveries.Remove(hWnd);
                        ExtendedTitleWindows.Remove(hWnd);
                    }
                    UnregisterManagedGlassWindow(hWnd);
                    if (removed is not null)
                    {
                        try { RemoveWindowSubclass(hWnd, removed, uId); } catch { }
                    }
                }
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            };

            if (SetWindowSubclass(hwnd, proc, AntiFlickerSubclassId, UIntPtr.Zero))
            {
                lock(SubclassLock)SubclassProcs[hwnd] = proc;
            }
    }

    private static void PaintWindows10TopBorder(IntPtr hWnd)
    {
        bool isExtended;
        uint colorRef;
        lock (SubclassLock)
        {
            ExtendedTitleWindows.TryGetValue(hWnd, out isExtended);
            if (!TopEdgeColorRefs.TryGetValue(hWnd, out colorRef))
            {
                colorRef = 0x00242020u; // COLORREF BGR: #202024 默认深灰
            }
        }
        if (!isExtended || IsZoomed(hWnd)) return;
        if (!GetWindowRect(hWnd, out var wr)) return;

        var width = wr.Right - wr.Left;
        if (width <= 0) return;

        var hdc = GetWindowDC(hWnd);
        if (hdc == IntPtr.Zero) return;
        var brush = CreateSolidBrush(colorRef);
        try
        {
            if (brush != IntPtr.Zero)
            {
                // Windows 10 自定义标题栏顶行 y=0 易由 DWM 绘成亮白色，按当前主题色覆盖 1px 顶部细线
                var strip = new Win32Rect { Left = 0, Top = 0, Right = width, Bottom = 1 };
                _ = FillRect(hdc, ref strip, brush);
            }
        }
        finally
        {
            if (brush != IntPtr.Zero) DeleteObject(brush);
            _ = ReleaseDC(hWnd, hdc);
        }
    }

    private static Color _sysAccent, _sysLight1, _sysLight2, _sysLight3, _sysDark1, _sysDark2, _sysDark3;
    private static string? _lastAccentKey;
    private static Color _currentAccentColor;
    private static (bool Glass, bool Dark) _lastAccentTextContext;
    private static UISettings? _cachedUiSettings;
    private static Color _lastAppliedSysAccent;
    private static Color _lastAppliedSysLight1;
    private static Color _lastAppliedSysDark1;

    /// <summary>
    /// 防止主题切换或刷新期间触发重复的 ActualThemeChanged 回调
    /// </summary>
    public static bool IsApplyingThemeRefresh { get; private set; }

    private static Color ToUiColor(RgbColor c) => Color.FromArgb(255, c.R, c.G, c.B);

    internal static bool PreferredThemeDark() => AppServices.Current.LocalState.Current.Theme switch
    {
        "dark" => true,
        "light" => false,
        _ => IsOsDarkTheme()
    };

    private static bool IsOsDarkTheme()
    {
        try
        {
            var ui = _cachedUiSettings ??= new UISettings();
            var bg = ui.GetColorValue(UIColorType.Background);
            return bg.R < 128 && bg.G < 128 && bg.B < 128;
        }
        catch
        {
            return Application.Current?.RequestedTheme == ApplicationTheme.Dark;
        }
    }

    internal static Color GetSystemAccentColor()
    {
        try { return (_cachedUiSettings ??= new UISettings()).GetColorValue(UIColorType.Accent); }
        catch { return Color.FromArgb(255, 0, 120, 212); }
    }

    private static void RefreshSystemPalette()
    {
        try
        {
            var ui = _cachedUiSettings ??= new UISettings();
            _sysAccent = ui.GetColorValue(UIColorType.Accent);
            _sysLight1 = ui.GetColorValue(UIColorType.AccentLight1);
            _sysLight2 = ui.GetColorValue(UIColorType.AccentLight2);
            _sysLight3 = ui.GetColorValue(UIColorType.AccentLight3);
            _sysDark1 = ui.GetColorValue(UIColorType.AccentDark1);
            _sysDark2 = ui.GetColorValue(UIColorType.AccentDark2);
            _sysDark3 = ui.GetColorValue(UIColorType.AccentDark3);
        }
        catch
        {
            _sysAccent = Color.FromArgb(255, 0, 120, 212);
            var fallback = ThemeAccentHelper.ComputePalette(new RgbColor(0, 120, 212));
            _sysLight1 = ToUiColor(fallback.Light1);
            _sysLight2 = ToUiColor(fallback.Light2);
            _sysLight3 = ToUiColor(fallback.Light3);
            _sysDark1 = ToUiColor(fallback.Dark1);
            _sysDark2 = ToUiColor(fallback.Dark2);
            _sysDark3 = ToUiColor(fallback.Dark3);
        }
    }

    /// <summary>
    /// 在主窗口创建前预置 Light / Default(Dark) 主题下的可变 SolidColorBrush 字典，保证后续任意主题或配色切换零闪烁
    /// </summary>
    public static void InitializeThemeResources(string? initialAccentColor = null)
    {
        ApplyAccentResources(initialAccentColor ?? ThemeAccentHelper.SystemKey, forceApply: true);
    }

    // 保留应用级画刷的托管引用，连续换色无需重复枚举 WinRT 字典和构建代理。
    private static readonly Dictionary<string, SolidColorBrush> LightAccentBrushes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, SolidColorBrush> DarkAccentBrushes = new(StringComparer.Ordinal);

    // WinUI 模板可优先解析到 XamlControlsResources 的系统画刷。窗口和弹窗在
    // 自己的作用域引用同一组应用画刷，让已加载的模板也能随 Color 就地更新。
    private static void BindAccentBrushes(FrameworkElement scope)
    {
        Bind("Light", LightAccentBrushes);
        Bind("Default", DarkAccentBrushes);
        WindowMaterialPalette.Theme(scope.Resources, "HighContrast");

        void Bind(string theme, Dictionary<string, SolidColorBrush> brushes)
        {
            var target = WindowMaterialPalette.Theme(scope.Resources, theme);
            foreach (var (key, brush) in brushes)
                if (key != "TextControlBorderBrushFocused") target[key] = brush;
        }
    }

    private static bool ApplyAccentResources(string accentSetting, bool forceApply = false, bool glassText = false, bool dark = false)
    {
        var normalized = ThemeAccentHelper.NormalizeSetting(accentSetting);
        if (!forceApply && _lastAccentTextContext == (glassText, dark) && string.Equals(_lastAccentKey, normalized, StringComparison.Ordinal))
        {
            if (normalized != ThemeAccentHelper.SystemKey) return false;
            RefreshSystemPalette();
            if (_sysAccent == _lastAppliedSysAccent && _sysLight1 == _lastAppliedSysLight1 && _sysDark1 == _lastAppliedSysDark1)
            {
                return false;
            }
        }
        else if (normalized == ThemeAccentHelper.SystemKey || forceApply)
        {
            RefreshSystemPalette();
        }

        Color baseC, l1, l2, l3, d1, d2, d3;
        bool darkTextLight, darkTextDark;
        if (normalized == ThemeAccentHelper.SystemKey || !ThemeAccentHelper.TryParseHexRgb(normalized, out var customRgb))
        {
            baseC = _sysAccent;
            l1 = _sysLight1;
            l2 = _sysLight2;
            l3 = _sysLight3;
            d1 = _sysDark1;
            d2 = _sysDark2;
            d3 = _sysDark3;
            darkTextLight = ThemeAccentHelper.ShouldUseDarkForeground(new RgbColor(d1.R, d1.G, d1.B));
            darkTextDark = ThemeAccentHelper.ShouldUseDarkForeground(new RgbColor(l2.R, l2.G, l2.B));
        }
        else
        {
            var palette = ThemeAccentHelper.ComputePalette(customRgb);
            baseC = ToUiColor(palette.Base);
            l1 = ToUiColor(palette.Light1);
            l2 = ToUiColor(palette.Light2);
            l3 = ToUiColor(palette.Light3);
            d1 = ToUiColor(palette.Dark1);
            d2 = ToUiColor(palette.Dark2);
            d3 = ToUiColor(palette.Dark3);
            darkTextLight = palette.DarkTextOnLightFill;
            darkTextDark = palette.DarkTextOnDarkFill;
        }

        static ArgbColor ToArgb(Color c) => new(c.A, c.R, c.G, c.B);
        static Color FromArgb(ArgbColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

        static Dictionary<string, Color> BuildBrushMap(
            bool darkMode,
            Color baseCol, Color light1, Color light2, Color light3,
            Color dark1, Color dark2, Color dark3,
            bool useDarkFgLight, bool useDarkFgDark)
        {
            // 深色模式主按钮适度柔化高刺眼度色块，同时对强调文字与禁用态强制校验 WCAG 对比度，避免粉白模糊或浅色刺眼
            var fill = darkMode ? light1 : dark1;
            var fillHover = darkMode ? light2 : dark2;
            var fillPressed = darkMode ? baseCol : dark3;
            var surfaceRef = darkMode ? new ArgbColor(255, 36, 37, 40) : new ArgbColor(255, 244, 245, 248);
            var disabledBase = darkMode ? new ArgbColor(255, 40, 41, 45) : new ArgbColor(255, 238, 240, 243);
            var fillArgb = ToArgb(fill);
            var mutedDisabled = MaterialPaletteSpec.Blend(disabledBase, fillArgb, darkMode ? 0.14 : 0.12);
            var fillDisabled = Color.FromArgb(darkMode ? (byte)204 : (byte)214, mutedDisabled.R, mutedDisabled.G, mutedDisabled.B);
            var compDisabled = MaterialPaletteSpec.CompositeOver(ToArgb(fillDisabled), surfaceRef);

            var txtPrimary = FromArgb(MaterialPaletteSpec.EnsureContrastInk(ToArgb(darkMode ? light3 : dark2), surfaceRef, 4.7));
            var txtSecondary = FromArgb(MaterialPaletteSpec.EnsureContrastInk(ToArgb(darkMode ? light3 : dark3), surfaceRef, 4.7));
            var txtTertiary = FromArgb(MaterialPaletteSpec.EnsureContrastInk(ToArgb(darkMode ? light2 : dark1), surfaceRef, 4.7));

            var whiteInk = new ArgbColor(255, 255, 255, 255);
            var darkInk = new ArgbColor(255, 15, 23, 42);
            Color InkFor(ArgbColor background) =>
                MaterialPaletteSpec.ContrastRatio(darkInk, background) > MaterialPaletteSpec.ContrastRatio(whiteInk, background)
                    ? FromArgb(darkInk) : Colors.White;
            var fg = InkFor(fillArgb);
            var fgHover = InkFor(ToArgb(fillHover));
            var fgPressed = InkFor(ToArgb(fillPressed));

            var fgDisabledSeed = darkMode ? new ArgbColor(255, 184, 194, 210) : new ArgbColor(255, 62, 72, 88);
            var fgDisabled = FromArgb(MaterialPaletteSpec.EnsureContrastInk(fgDisabledSeed, compDisabled, 4.6));
            var border = darkMode ? Color.FromArgb(42, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0);
            var borderDisabled = darkMode ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(24, 15, 23, 42);

            return new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                ["AccentFillColorDefaultBrush"] = fill,
                ["OmniNavigationIndicatorBrush"] = fill,
                ["AccentFillColorSecondaryBrush"] = Color.FromArgb(230, fill.R, fill.G, fill.B),
                ["AccentFillColorTertiaryBrush"] = Color.FromArgb(204, fill.R, fill.G, fill.B),
                ["AccentFillColorDisabledBrush"] = fillDisabled,
                ["AccentTextFillColorPrimaryBrush"] = txtPrimary,
                ["AccentTextFillColorSecondaryBrush"] = txtSecondary,
                ["AccentTextFillColorTertiaryBrush"] = txtTertiary,
                ["TextOnAccentFillColorPrimaryBrush"] = fg,
                ["TextOnAccentFillColorSecondaryBrush"] = Color.FromArgb(180, fg.R, fg.G, fg.B),
                ["TextOnAccentFillColorDisabledBrush"] = fgDisabled,
                ["AccentButtonBackground"] = fill,
                ["AccentButtonBackgroundPointerOver"] = fillHover,
                ["AccentButtonBackgroundPressed"] = fillPressed,
                ["AccentButtonBackgroundDisabled"] = fillDisabled,
                ["AccentButtonBorderBrush"] = border,
                ["AccentButtonBorderBrushPointerOver"] = border,
                ["AccentButtonBorderBrushPressed"] = border,
                ["AccentButtonBorderBrushDisabled"] = borderDisabled,
                ["AccentButtonForeground"] = fg,
                ["AccentButtonForegroundPointerOver"] = fgHover,
                ["AccentButtonForegroundPressed"] = fgPressed,
                ["AccentButtonForegroundDisabled"] = fgDisabled,
                ["OmniAccentBtnBg"] = fill,
                ["OmniAccentBtnBgHover"] = fillHover,
                ["OmniAccentBtnBgPressed"] = fillPressed,
                ["OmniAccentBtnBgDisabled"] = fillDisabled,
                ["OmniAccentBtnBorder"] = border,
                ["OmniAccentBtnBorderDisabled"] = borderDisabled,
                ["OmniAccentBtnFg"] = fg,
                ["OmniAccentBtnFgDisabled"] = fgDisabled,
                ["ToggleSwitchFillOn"] = fill,
                ["ToggleSwitchFillOnPointerOver"] = fillHover,
                ["ToggleSwitchFillOnPressed"] = fillPressed,
                ["ToggleSwitchStrokeOn"] = fill,
                ["ToggleSwitchStrokeOnPointerOver"] = fillHover,
                ["ToggleSwitchStrokeOnPressed"] = fillPressed,
                ["ToggleSwitchKnobFillOn"] = fg,
                ["ToggleSwitchKnobFillOnPointerOver"] = fgHover,
                ["ToggleSwitchKnobFillOnPressed"] = fgPressed,
                ["ToggleButtonBackgroundChecked"] = fill,
                ["ToggleButtonBackgroundCheckedPointerOver"] = fillHover,
                ["ToggleButtonBackgroundCheckedPressed"] = fillPressed,
                ["ToggleButtonBackgroundCheckedDisabled"] = fillDisabled,
                ["ToggleButtonBorderBrushChecked"] = border,
                ["ToggleButtonBorderBrushCheckedPointerOver"] = border,
                ["ToggleButtonBorderBrushCheckedPressed"] = border,
                ["ToggleButtonBorderBrushCheckedDisabled"] = borderDisabled,
                ["ToggleButtonForegroundChecked"] = fg,
                ["ToggleButtonForegroundCheckedPointerOver"] = fgHover,
                ["ToggleButtonForegroundCheckedPressed"] = fgPressed,
                ["ToggleButtonForegroundCheckedDisabled"] = fgDisabled,
                ["CheckBoxCheckBackgroundFillChecked"] = fill,
                ["CheckBoxCheckBackgroundFillCheckedPointerOver"] = fillHover,
                ["CheckBoxCheckBackgroundFillCheckedPressed"] = fillPressed,
                ["CheckBoxCheckBackgroundStrokeChecked"] = fill,
                ["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = fillHover,
                ["CheckBoxCheckBackgroundStrokeCheckedPressed"] = fillPressed,
                ["CheckBoxCheckGlyphForegroundChecked"] = fg,
                ["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = fgHover,
                ["CheckBoxCheckGlyphForegroundCheckedPressed"] = fgPressed,
                ["RadioButtonOuterEllipseCheckedFill"] = fill,
                ["RadioButtonOuterEllipseCheckedFillPointerOver"] = fillHover,
                ["RadioButtonOuterEllipseCheckedFillPressed"] = fillPressed,
                ["RadioButtonOuterEllipseCheckedStroke"] = fill,
                ["RadioButtonOuterEllipseCheckedStrokePointerOver"] = fillHover,
                ["RadioButtonOuterEllipseCheckedStrokePressed"] = fillPressed,
                ["RadioButtonCheckGlyphFill"] = fg,
                ["RadioButtonCheckGlyphFillPointerOver"] = fgHover,
                ["RadioButtonCheckGlyphFillPressed"] = fgPressed,
                ["ProgressBarForeground"] = fill,
                ["SliderTrackValueFill"] = fill,
                ["SliderTrackValueFillPointerOver"] = fillHover,
                ["SliderTrackValueFillPressed"] = fillPressed,
                ["SliderThumbBackground"] = fill,
                ["SliderThumbBackgroundPointerOver"] = fillHover,
                ["SliderThumbBackgroundPressed"] = fillPressed,
                // Input focus is a neutral full ring, independent of the user's accent.
                // This map only owns Light/Default; HighContrast keeps system resources.
                ["TextControlBorderBrushFocused"] = Microsoft.UI.Colors.White,
                ["HyperlinkButtonForeground"] = txtPrimary,
                ["HyperlinkButtonForegroundPointerOver"] = txtSecondary,
                ["HyperlinkButtonForegroundPressed"] = txtTertiary,
                ["InfoBarHyperlinkButtonForeground"] = txtPrimary,
                ["ProgressRingForegroundThemeBrush"] = fill
            };
        }

        void ApplyColorKeys(ResourceDictionary dict)
        {
            try
            {
                dict["SystemAccentColor"] = baseC;
                dict["SystemAccentColorLight1"] = l1;
                dict["SystemAccentColorLight2"] = l2;
                dict["SystemAccentColorLight3"] = l3;
                dict["SystemAccentColorDark1"] = d1;
                dict["SystemAccentColorDark2"] = d2;
                dict["SystemAccentColorDark3"] = d3;
            }
            catch
            {
            }
        }

        static void ApplyBrushMap(ResourceDictionary dict, Dictionary<string, Color> map,
            Dictionary<string, SolidColorBrush> brushes)
        {
            HashSet<object>? localKeys = null;
            foreach (var (key, color) in map)
            {
                if (!brushes.TryGetValue(key, out var brush))
                {
                    // 不修改合并字典内的 WinUI 系统画刷。
                    localKeys ??= dict.Keys.ToHashSet();
                    if (localKeys.Contains(key) && dict.TryGetValue(key, out var existing) && existing is SolidColorBrush local)
                        brush = local;
                    else
                        dict[key] = brush = new SolidColorBrush(color);
                    brushes[key] = brush;
                }
                if (brush.Color != color) brush.Color = color;
            }
        }

        static ResourceDictionary EnsureThemeDictionary(ResourceDictionary rootDict, string themeKey)
        {
            if (rootDict.ThemeDictionaries.TryGetValue(themeKey, out var obj) && obj is ResourceDictionary rd)
            {
                return rd;
            }
            var created = new ResourceDictionary();
            rootDict.ThemeDictionaries[themeKey] = created;
            return created;
        }

        var lightMap = BuildBrushMap(false, baseC, l1, l2, l3, d1, d2, d3, darkTextLight, darkTextDark);
        var darkMap = BuildBrushMap(true, baseC, l1, l2, l3, d1, d2, d3, darkTextLight, darkTextDark);

        // 仅更新 Application.Current.Resources 及其 ThemeDictionaries["Light"/"Default"]，就地修改画刷 Color，绝不篡改只读 XamlControlsResources 或翻转窗口主题
        var appResources = Application.Current?.Resources;
        if (appResources is not null)
        {
            ApplyColorKeys(appResources);
            var lightDict = EnsureThemeDictionary(appResources, "Light");
            var darkDict = EnsureThemeDictionary(appResources, "Default");
            ApplyColorKeys(lightDict);
            ApplyColorKeys(darkDict);
            ApplyBrushMap(lightDict, lightMap, LightAccentBrushes);
            ApplyBrushMap(darkDict, darkMap, DarkAccentBrushes);
            if (glassText && !dark)
            {
                // Bright system accents can otherwise remain nearly white on light
                // glass. Keep the user's hue, using its dark shade for small text.
                // Default still executes the exact native palette path above.
                var readableGlassAccent = FromArgb(MaterialPaletteSpec.EnsureContrastInk(ToArgb(d3), new ArgbColor(255, 238, 242, 248), 4.7));
                ApplyBrushMap(lightDict, new Dictionary<string, Color>
                {
                    ["AccentTextFillColorPrimaryBrush"] = readableGlassAccent,
                    ["AccentTextFillColorSecondaryBrush"] = readableGlassAccent,
                    ["AccentTextFillColorTertiaryBrush"] = readableGlassAccent,
                    ["HyperlinkButtonForeground"] = readableGlassAccent,
                    ["HyperlinkButtonForegroundPointerOver"] = readableGlassAccent
                }, LightAccentBrushes);
            }
        }

        var changed = !string.Equals(_lastAccentKey, normalized, StringComparison.Ordinal);
        _currentAccentColor = baseC;
        _lastAccentKey = normalized;
        _lastAccentTextContext = (glassText, dark);
        _lastAppliedSysAccent = _sysAccent;
        _lastAppliedSysLight1 = _sysLight1;
        _lastAppliedSysDark1 = _sysDark1;
        return changed;
    }

    private static void ApplyThemeAndTitleBarColorsCore(
        Window window,
        string themePreference,
        bool pureBlackDark,
        string? backdropStyle = null,
        bool enableBackdrop = false,
        Microsoft.UI.Xaml.Controls.NavigationView? navView = null,
        bool animateSurfaces = false)
    {
        if (window.Content is not FrameworkElement root) return;
        UiHangWatchdog.Record("theme-apply", $"{themePreference}:{backdropStyle ?? "-"}:anim={animateSurfaces}");
        var coreSw = System.Diagnostics.Stopwatch.StartNew();

        var desiredTheme = themePreference switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        // 首帧加载前或从显式深/浅色切回跟随系统时，采用系统实时偏好，避免先用旧主题渲染再二次切换闪烁
        var isDark = ThemeAppearanceLogic.ResolveEffectiveDark(
            themePreference,
            IsOsDarkTheme(),
            root.IsLoaded && root.RequestedTheme == ElementTheme.Default,
            root.ActualTheme == ElementTheme.Dark);

        if (GlassEnvironment.HighContrast)
        {
            var background = GlassEnvironment.Background;
            isDark = background.R + background.G + background.B < 384;
            desiredTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
        }

        var requestedStyle = BackdropStyleLogic.NormalizeStyle(backdropStyle ?? AppServices.Current.LocalState.Current.BackdropStyle);

        var hasExtendedChrome = AppWindowTitleBar.IsCustomizationSupported() && window.ExtendsContentIntoTitleBar;
        var shouldManageBackdrop = enableBackdrop || hasExtendedChrome;
        var appliedKind = EffectiveBackdropKind.Solid;
        var appliedStyleKey = BackdropStyleLogic.SolidKey;
        var surfaceBase = ResolveSurfaceColor(EffectiveBackdropKind.Solid, isDark, pureBlackDark);
        var backdropInstanceReplaced = false;

        if (root.RequestedTheme != desiredTheme)
        {
            IsApplyingThemeRefresh = true;
            try
            {
                root.RequestedTheme = desiredTheme;
            }
            finally
            {
                IsApplyingThemeRefresh = false;
            }
        }

        if (shouldManageBackdrop)
        {
            var effectiveBackdrop = backdropStyle ?? AppServices.Current.LocalState.Current.BackdropStyle;
            (appliedKind, appliedStyleKey, surfaceBase, backdropInstanceReplaced) = ApplyWindowBackdrop(window, effectiveBackdrop, isDark, pureBlackDark);
            WindowMaterialPalette.Apply(root, appliedKind, isDark, animateSurfaces, pureBlackDark);
            WindowMaterialPalette.Theme(root.Resources, "Light");
            WindowMaterialPalette.Theme(root.Resources, "Default");
            ApplyTransientSurfaceResources(root, appliedKind, isDark, pureBlackDark, animateSurfaces);
        }

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                var darkVal = isDark ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkVal, sizeof(int));

                // 顶部边框色彩 (BGR COLORREF = 0x00BBGGRR) 仅供保留原生框线的副窗口回退使用
                var isSolidBackdrop = window.SystemBackdrop is null;
                uint topColorRef = (isDark && pureBlackDark)
                    ? 0x00000000u
                    : isDark
                        ? (isSolidBackdrop ? 0x00221D1Cu : 0x002C2C2Cu)
                        : (isSolidBackdrop ? 0x00F9F5F4u : 0x00F9F9F9u);
                lock (SubclassLock)
                {
                    TopEdgeColorRefs[hwnd] = topColorRef;
                }

                RegisterManagedGlassWindow(window, hwnd, appliedKind, isDark);
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    var borderColorRef = ResolveWindowBorderColorRef(appliedKind, isDark, pureBlackDark);
                    _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColorRef, sizeof(uint));
                    if (appliedKind is EffectiveBackdropKind.Aero or EffectiveBackdropKind.FrostedGlass) UpdateGhostAeroBorder(hwnd);
                }
                else if (enableBackdrop)
                {
                    // Native Aero must not extend the NC theme plane over its
                    // transparent client. Other backdrop paths keep their frame.
                    var margins = window.SystemBackdrop is TransparentGlassBackdrop || IsSuspendedGlassWindow(hwnd)
                        ? TransparentFrameMargins()
                        : window.SystemBackdrop is not null
                        ? new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 }
                        : new DwmMargins { Left = 0, Right = 0, Top = 0, Bottom = 1 };
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
                    ReapplyGhostAccentAfterDwm(window, hwnd, appliedKind, isDark);
                }
                else if (hasExtendedChrome)
                {
                    var margins = new DwmMargins { Left = 0, Right = 0, Top = 1, Bottom = 0 };
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
                    _ = RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RdwFrame | RdwInvalidate);
                    PaintWindows10TopBorder(hwnd);
                }
            }
        }
        catch
        {
        }

        var isMainSurfaceHost = IsMainWindowSurfaceHost(root);
        if (root is Microsoft.UI.Xaml.Controls.Panel rootPanel)
        {
            SolidColorBrush? targetBrush = null;
            if (isDark && pureBlackDark && !isMainSurfaceHost)
            {
                targetBrush = _pureBlackBrush ??= new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));
            }
            else if (BackdropStyleLogic.IsHalftone(appliedKind))
            {
                var gray = HalftoneRenderProfile.ForTheme(isDark).Background;
                targetBrush = new SolidColorBrush(Color.FromArgb(255, gray, gray, gray));
            }
            else if (window.SystemBackdrop is null && !isMainSurfaceHost)
            {
                if (appliedKind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
                {
                    var unifiedBase = BlendOpaqueColor(
                        surfaceBase,
                        isDark ? Color.FromArgb(255, 29, 30, 33) : Color.FromArgb(255, 249, 250, 252),
                        appliedKind == EffectiveBackdropKind.WallpaperMicaAlt ? (isDark ? 0.42 : 0.56) : (isDark ? 0.24 : 0.34));
                    _wallpaperMicaBrush ??= new SolidColorBrush(unifiedBase);
                    Motion.AnimateColor(_wallpaperMicaBrush, unifiedBase, root.IsLoaded);
                    targetBrush = _wallpaperMicaBrush;
                }
                else
                {
                    var solidSpec = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Solid, isDark, pureBlackDark);
                    var solidColor = WindowMaterialPalette.ToUiColor(solidSpec.RootVeil);
                    targetBrush = isDark
                        ? (_darkBgBrush ??= new SolidColorBrush(solidColor))
                        : (_lightBgBrush ??= new SolidColorBrush(solidColor));
                }
            }
            else if (appliedKind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
            {
                var unifiedBase = BlendOpaqueColor(
                    surfaceBase,
                    isDark ? Color.FromArgb(255, 29, 30, 33) : Color.FromArgb(255, 249, 250, 252),
                    appliedKind == EffectiveBackdropKind.WallpaperMicaAlt ? (isDark ? 0.42 : 0.56) : (isDark ? 0.24 : 0.34));
                _wallpaperMicaBrush ??= new SolidColorBrush(unifiedBase);
                Motion.AnimateColor(_wallpaperMicaBrush, unifiedBase, root.IsLoaded);
                targetBrush = _wallpaperMicaBrush;
            }
            else if (!isMainSurfaceHost)
            {
                if (window is MiniWindow)
                {
                    // 小窗直接按主窗口同一 WindowSurfaceSpec 解析表层遮罩，消除透明度与通透度不同步问题
                    var unifiedSurface = Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface;
                    var miniSurfaces = WindowSurfaceSpec.Resolve(appliedKind, isDark, pureBlackDark, unifiedSurface);
                    var miniColor = WindowMaterialPalette.ToUiColor(unifiedSurface ? miniSurfaces.ShellVeil : miniSurfaces.WorkspaceCombinedVeil);
                    targetBrush = new SolidColorBrush(miniColor);
                }
                else
                {
                    // 其他辅助窗口与弹窗沿用 MaterialPaletteSpec.RootVeil 作为单层玻璃基底
                    var veilSpec = MaterialPaletteSpec.Resolve(appliedKind, isDark, pureBlackDark);
                    var veilColor = WindowMaterialPalette.ToUiColor(veilSpec.RootVeil);
                    targetBrush = appliedKind == EffectiveBackdropKind.Aero
                        ? isDark
                            ? (_aeroDarkBgBrush ??= new SolidColorBrush(veilColor))
                            : (_aeroLightBgBrush ??= new SolidColorBrush(veilColor))
                        : appliedKind is EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass
                            ? new SolidColorBrush(veilColor)
                            : (_transparentBrush ??= new SolidColorBrush(veilColor));
                }
            }

            if (targetBrush is not null)
            {
                if (appliedKind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
                {
                    // Preserve the async wallpaper fallback's existing live brush.
                    if (!ReferenceEquals(rootPanel.Background, targetBrush)) rootPanel.Background = targetBrush;
                }
                else
                {
                    var rootBrush = RootSurfaceBrushes.GetValue(rootPanel, _ => new SolidColorBrush(targetBrush.Color));
                    Motion.AnimateColor(rootBrush, targetBrush.Color, animateSurfaces && !BackdropStyleLogic.IsHalftone(appliedKind), MotionProfile.BackdropSurface);
                    if (!ReferenceEquals(rootPanel.Background, rootBrush)) rootPanel.Background = rootBrush;
                }
            }
        }

        if (isMainSurfaceHost)
        {
            ApplyMainWindowSurfaces(root, navView, appliedKind, isDark, pureBlackDark, animateSurfaces);
        }
        else if (navView is not null)
        {
            ApplyNavigationBackdropColors(navView, appliedKind, appliedStyleKey, surfaceBase, isDark, pureBlackDark, animateSurfaces);
        }
        UpdateTitleBarAccentBrushes(root, appliedKind, isDark, pureBlackDark);
        if (shouldManageBackdrop)
        {
            AeroEdges.Apply(window, appliedKind, isDark, animateSurfaces && GlassEnvironment.FallbackReason is null, navView);
            GlassScene.Apply(window, appliedKind, isDark, animateSurfaces);
            GlassReadability.Apply(root, appliedKind, animateSurfaces);
        }

        if (AppWindowTitleBar.IsCustomizationSupported() && window.ExtendsContentIntoTitleBar)
        {
            var tb = window.AppWindow.TitleBar;
            tb.BackgroundColor = Colors.Transparent;
            tb.InactiveBackgroundColor = Colors.Transparent;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = isDark ? Color.FromArgb(255, 242, 242, 242) : Color.FromArgb(255, 23, 25, 28);
            tb.ButtonInactiveForegroundColor = isDark ? Color.FromArgb(255, 146, 148, 154) : Color.FromArgb(255, 98, 104, 114);
            if (GlassEnvironment.HighContrast) tb.ButtonForegroundColor = tb.ButtonInactiveForegroundColor = GlassEnvironment.Foreground;
            tb.ButtonHoverBackgroundColor = isDark ? Color.FromArgb(20, 255, 255, 255) : Color.FromArgb(14, 18, 20, 23);
            tb.ButtonPressedBackgroundColor = isDark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(24, 18, 20, 23);
            tb.ButtonHoverForegroundColor = tb.ButtonForegroundColor;
            tb.ButtonPressedForegroundColor = tb.ButtonForegroundColor;
        }

        try
        {
            var traceHwnd = WindowNative.GetWindowHandle(window);
            if (traceHwnd != IntPtr.Zero)
            {
                WindowMaterialTrace.RecordSlowOperation(traceHwnd, "apply-theme-backdrop", coreSw.Elapsed.TotalMilliseconds, $"kind={appliedKind}:replaced={backdropInstanceReplaced}:anim={animateSurfaces}");
            }
        }
        catch { }

        UiHangWatchdog.Record("theme-applied", $"{appliedKind}:{coreSw.ElapsedMilliseconds}ms");
    }

    private static bool IsMicaSupportedSafe()
    {
        try { return MicaController.IsSupported(); } catch { return false; }
    }

    internal static bool IsAcrylicSupportedSafe()
    {
        try { return DesktopAcrylicController.IsSupported(); } catch { return false; }
    }

    private static void ApplyNavigationBackdropColors(
        Microsoft.UI.Xaml.Controls.NavigationView navView,
        EffectiveBackdropKind kind,
        string styleKey,
        Color surfaceBase,
        bool isDark,
        bool pureBlackDark,
        bool animate = false)
    {
        Color contentBg;
        Color paneBg;
        Color contentBorder;

        if (GlassEnvironment.HighContrast)
        {
            contentBg = paneBg = GlassEnvironment.Background;
            contentBorder = GlassEnvironment.Foreground;
        }
        else if (isDark && pureBlackDark)
        {
            contentBg = Color.FromArgb(255, 8, 8, 10);
            paneBg = Color.FromArgb(255, 0, 0, 0);
            contentBorder = Color.FromArgb(36, 255, 255, 255);
        }
        else
        {
            var spec = MaterialPaletteSpec.Resolve(kind, isDark, pureBlackDark);
            contentBg = WindowMaterialPalette.ToUiColor(spec.ContentBackground);
            paneBg = WindowMaterialPalette.ToUiColor(spec.PaneBackground);
            contentBorder = WindowMaterialPalette.ToUiColor(spec.ContentBorder);
        }

        UpdateNavResourceBrush(navView.Resources, "NavigationViewContentBackground", contentBg, isDark, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewExpandedPaneBackground", paneBg, isDark, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewTopPaneBackground", paneBg, isDark, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewDefaultPaneBackground", paneBg, isDark, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewContentGridBorderBrush", contentBorder, isDark, animate);
    }

    private static void UpdateTitleBarAccentBrushes(
        FrameworkElement root,
        EffectiveBackdropKind appliedKind,
        bool isDark,
        bool pureBlackDark)
    {
        if (GlassEnvironment.HighContrast) return;
        var accent = _currentAccentColor;
        var spec = MaterialPaletteSpec.Resolve(appliedKind, isDark, pureBlackDark);
        var titleSample = spec.RootVeil.A > 0 ? spec.RootVeil : (spec.TitleBarSurface.A > 0 ? spec.TitleBarSurface : (isDark ? new ArgbColor(255, 29, 30, 33) : new ArgbColor(255, 249, 250, 252)));
        var opaqueBase = MaterialPaletteSpec.CompositeOver(
            titleSample,
            isDark ? new ArgbColor(255, 24, 25, 27) : new ArgbColor(255, 245, 246, 248));

        static void ApplyDict(ResourceDictionary dict, bool darkDict, Color accentBase, ArgbColor baseSample)
        {
            var bgAlpha = darkDict ? (byte)31 : (byte)26; // Dark 12% / Light 10%
            var bgColor = Color.FromArgb(bgAlpha, accentBase.R, accentBase.G, accentBase.B);
            if (dict.TryGetValue("OmniTitleBarSelectedBrush", out var sbObj) && sbObj is SolidColorBrush sb)
            {
                sb.Color = bgColor;
            }
            var rawAccent = new ArgbColor(255, accentBase.R, accentBase.G, accentBase.B);
            var contrasted = MaterialPaletteSpec.EnsureContrastInk(rawAccent, MaterialPaletteSpec.CompositeOver(new ArgbColor(bgAlpha, accentBase.R, accentBase.G, accentBase.B), baseSample), 4.5);
            if (dict.TryGetValue("OmniTitleBarIconSelectedBrush", out var ibObj) && ibObj is SolidColorBrush ib)
            {
                ib.Color = Color.FromArgb(contrasted.A, contrasted.R, contrasted.G, contrasted.B);
            }
        }

        void Walk(ResourceDictionary? resources)
        {
            if (resources is null) return;
            foreach (var dictKey in new[] { "Light", "Default" })
            {
                if (resources.ThemeDictionaries.TryGetValue(dictKey, out var obj) && obj is ResourceDictionary rd)
                {
                    var darkTheme = dictKey == "Default";
                    var sample = darkTheme == isDark
                        ? opaqueBase
                        : (darkTheme ? new ArgbColor(255, 28, 29, 32) : new ArgbColor(255, 246, 247, 249));
                    ApplyDict(rd, darkTheme, accent, sample);
                }
            }
            foreach (var merged in resources.MergedDictionaries)
            {
                Walk(merged);
            }
        }

        Walk(root.Resources);
    }

    private static void UpdateNavResourceBrush(ResourceDictionary resources, string key, Color color, bool isDark, bool animate = false)
    {
        if (resources.Keys.Contains(key) && resources.TryGetValue(key, out var val) && val is SolidColorBrush rootBrush)
        {
            Motion.AnimateColor(rootBrush, color, animate, MotionProfile.BackdropSurface);
        }
        var activeKey = isDark ? "Default" : "Light";
        foreach (var dictKey in new[] { "Light", "Default" })
        {
            if (resources.ThemeDictionaries.TryGetValue(dictKey, out var obj) &&
                obj is ResourceDictionary dict &&
                dict.Keys.Contains(key) && dict.TryGetValue(key, out var tVal) &&
                tVal is SolidColorBrush themeBrush)
            {
                Motion.AnimateColor(themeBrush, color, animate && dictKey == activeKey, MotionProfile.BackdropSurface);
            }
        }
    }

    private static Color BlendOpaqueColor(Color a, Color b, double weight)
    {
        var r = (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * weight), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * weight), 0, 255);
        var bl = (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * weight), 0, 255);
        return Color.FromArgb(255, r, g, bl);
    }

    public static bool HasClipboardFiles()
    {
        try { return Clipboard.GetContent().Contains(StandardDataFormats.StorageItems); }
        catch { return false; }
    }

    public static async Task<string> ReadClipboardTextAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(StandardDataFormats.Text))
            {
                return (await view.GetTextAsync()).Trim();
            }
        }
        catch
        {
            // 剪贴板瞬时被其他进程占用时返回空
        }
        return string.Empty;
    }

    public static event Action<string>? ClipboardTextCopied;

    public static bool TryCopyText(string text)
    {
        var value = text ?? string.Empty;
        ClipboardTextCopied?.Invoke(value);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                pkg.SetText(value);
                Clipboard.SetContent(pkg);
                try { Clipboard.Flush(); } catch { }
                return true;
            }
            catch
            {
                if (attempt == 0) Thread.Yield();
            }
        }
        return false;
    }

    public static void CopyText(string text) => _ = TryCopyText(text);

    public static async Task<string?> PickFolderAsync(Window owner)
    {
        UiHangWatchdog.EnterNativePicker();
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        finally { UiHangWatchdog.ExitNativePicker(); }
    }

    /// <summary>选择本地视频文件用于 GIF 转换（支持多选），返回绝对路径列表。</summary>
    public static async Task<IReadOnlyList<string>> PickVideoFilesAsync(Window owner)
    {
        UiHangWatchdog.EnterNativePicker();
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary
            };
            foreach (var ext in new[] { ".mp4", ".mov", ".mkv", ".webm", ".m4v", ".avi", ".flv", ".ts", ".wmv", ".mts", ".m2ts", ".mpg", ".mpeg", ".3gp" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var files = await picker.PickMultipleFilesAsync();
            if (files is null) return Array.Empty<string>();
            return files.Select(f => f.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally { UiHangWatchdog.ExitNativePicker(); }
    }

    /// <summary>选择本地组件文件（可执行文件 / 脚本 / zip 包），返回绝对路径。</summary>
    public static async Task<string?> PickComponentFileAsync(Window owner)
    {
        UiHangWatchdog.EnterNativePicker();
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads
            };
            foreach (var ext in new[] { ".exe", ".py", ".zip", ".dll", ".7z", ".tar", ".gz" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        finally { UiHangWatchdog.ExitNativePicker(); }
    }

    /// <summary>选择本地 Cookie 文件并读取文本（限制大小，UTF-8 读取）。</summary>
    public static async Task<string?> PickCookieFileContentAsync(Window owner, long maxBytes)
    {
        var path = await PickCookieFileAsync(owner);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException(LocalizationService.Instance.T("所选 Cookie 文件不存在"), path);
        if (info.Length > maxBytes)
        {
            throw new InvalidOperationException(LocalizationService.Instance.T("所选文件大小超过限制 (%d KB)", maxBytes / 1024));
        }
        return await File.ReadAllTextAsync(path);
    }

    /// <summary>选择 cookies.txt 文件（自定义 Cookie 导入）。</summary>
    public static async Task<string?> PickCookieFileAsync(Window owner)
    {
        UiHangWatchdog.EnterNativePicker();
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads
            };
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        finally { UiHangWatchdog.ExitNativePicker(); }
    }

    public static async Task<string?> PickTextFileContentAsync(Window owner, long maxBytes, params string[] extensions)
    {
        UiHangWatchdog.EnterNativePicker();
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            foreach (var ext in extensions)
            {
                picker.FileTypeFilter.Add(ext.StartsWith('.') ? ext : "." + ext);
            }
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return null;

            var props = await file.GetBasicPropertiesAsync();
            if (props.Size > (ulong)maxBytes)
            {
                throw new InvalidOperationException(LocalizationService.Instance.T("所选文件大小超过限制 (%d KB)", maxBytes / 1024));
            }

            return await Windows.Storage.FileIO.ReadTextAsync(file);
        }
        finally { UiHangWatchdog.ExitNativePicker(); }
    }

    public static async Task<bool> PickSaveTextFileAsync(Window owner, string suggestedFileName, string content)
    {
        UiHangWatchdog.EnterNativePicker();
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = suggestedFileName
            };
            picker.FileTypeChoices.Add("Omni Download Rules (.omnirule.json)", new List<string> { ".omnirule.json", ".json" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return false;
            await Windows.Storage.FileIO.WriteTextAsync(file, content ?? string.Empty);
            return true;
        }
        finally { UiHangWatchdog.ExitNativePicker(); }
    }

    public static void OpenWithShell(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true
        });
    }

    /// <summary>在资源管理器中定位并选中指定本地文件。</summary>
    public static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = "/select,\"" + path.Replace("\"", string.Empty) + "\"",
            UseShellExecute = true
        });
    }

    /// <summary>读取剪贴板中的本地文件路径（支持资源管理器复制的文件列表与纯文本路径）。</summary>
    public static async Task<IReadOnlyList<string>> ReadClipboardFilePathsAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view is null) return Array.Empty<string>();
            return await ReadFilePathsFromDataPackageViewAsync(view);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>从拖放 / 剪贴板数据包读取本地文件绝对路径，兼容 StorageItems 与逐行文本路径。</summary>
    public static async Task<IReadOnlyList<string>> ReadFilePathsFromDataPackageViewAsync(DataPackageView view)
    {
        var result = new List<string>();
        if (view is null) return result;
        try
        {
            if (view.Contains(StandardDataFormats.StorageItems))
            {
                var items = await view.GetStorageItemsAsync();
                foreach (var item in items)
                {
                    if (item is Windows.Storage.IStorageFile file && !string.IsNullOrWhiteSpace(file.Path))
                    {
                        result.Add(file.Path);
                    }
                }
            }
        }
        catch
        {
        }
        if (result.Count == 0)
        {
            try
            {
                if (view.Contains(StandardDataFormats.Text))
                {
                    var text = await view.GetTextAsync();
                    AppendExistingPathLines(text, result);
                }
            }
            catch
            {
            }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AppendExistingPathLines(string? text, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = rawLine.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                if (File.Exists(candidate)) target.Add(candidate);
            }
            catch
            {
            }
        }
    }

    public static string? BackendBaseUrlOverride { get; set; }

    private static string GetBackendBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BackendBaseUrlOverride)) return BackendBaseUrlOverride.TrimEnd('/');
        try
        {
            return AppServices.Current.ApiClient.BaseUrl.TrimEnd('/');
        }
        catch
        {
            return "http://127.0.0.1:58000";
        }
    }

    private static bool IsLocalLoopbackUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.IsLoopback || string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldPreferBackendThumbProxy(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        if (IsLocalLoopbackUrl(url)) return false;
        var lower = url.ToLowerInvariant();
        if (lower.Contains(".webp", StringComparison.Ordinal) ||
            lower.Contains(".avif", StringComparison.Ordinal) ||
            lower.Contains("vi_webp", StringComparison.Ordinal) ||
            lower.Contains("/format/webp", StringComparison.Ordinal))
        {
            return true;
        }
        return lower.Contains("pximg.net", StringComparison.Ordinal) ||
               lower.Contains("sinaimg.cn", StringComparison.Ordinal) ||
               lower.Contains("xhscdn.com", StringComparison.Ordinal) ||
               lower.Contains("douyinpic.com", StringComparison.Ordinal) ||
               lower.Contains("douyincdn.com", StringComparison.Ordinal) ||
               lower.Contains("byteimg.com", StringComparison.Ordinal) ||
               lower.Contains("yximgs.com", StringComparison.Ordinal) ||
               lower.Contains("kwimgs.com", StringComparison.Ordinal);
    }

    private static bool IsWicCompatibleHeader(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 12) return false;
        // JPEG
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;
        // PNG
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
        // GIF
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F') return true;
        // BMP
        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M') return true;
        return false;
    }

    private static string ResolveNormalizedImageUrl(string? url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        if (raw.StartsWith("//", StringComparison.Ordinal)) return "https:" + raw;
        if (raw.StartsWith("/", StringComparison.Ordinal)) return $"{GetBackendBaseUrl()}{raw}";
        return raw;
    }

    internal static int ThumbnailWidth(double dips, double dpi) =>
        Math.Clamp((int)Math.Ceiling(dips * dpi / 32) * 32, 32, 2048);

    public static async Task<BitmapSource?> LoadImageAsync(string? url, int decodePixelWidth = 0, CancellationToken ct = default, string? taskId = null)
    {
        if (ct.IsCancellationRequested) return null;
        var key = (ResolveNormalizedImageUrl(url), taskId ?? "", decodePixelWidth);
        var cache = PerformanceRuntime.Current.Images;
        if (cache.Get<BitmapSource>(key) is { } hit) return hit;
        var bitmap = (await LoadImageWithBytesAsync(url, decodePixelWidth, ct, taskId)).Bitmap;
        if (bitmap is not null && decodePixelWidth > 0 && !ct.IsCancellationRequested)
            cache.Put(key, bitmap, bitmap.PixelWidth, bitmap.PixelHeight);
        return bitmap;
    }

    /// <summary>同步返回解码后的位图与原始缓存字节，供音频播放器提取封面主色调使用，避免二次拉取。</summary>
    public static async Task<(BitmapSource? Bitmap, byte[]? Bytes)> LoadImageWithBytesAsync(
        string? url,
        int decodePixelWidth = 0,
        CancellationToken ct = default,
        string? taskId = null)
    {
        var normalizedUrl = ResolveNormalizedImageUrl(url);
        var cleanTaskId = (taskId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedUrl) && string.IsNullOrWhiteSpace(cleanTaskId)) return (null, null);

        try
        {
            var cacheKey = string.IsNullOrWhiteSpace(normalizedUrl) ? $"task://{cleanTaskId}" : normalizedUrl;
            var bytes = await GetCachedOrFetchBytesAsync(normalizedUrl, cleanTaskId, cacheKey, ct);
            if (bytes is null || bytes.Length == 0 || ct.IsCancellationRequested) return (null, null);

            var bmp = await DecodeImageBytesAsync(bytes, decodePixelWidth, ct);
            if (bmp is not null) return (bmp, bytes);

            // 若直接解码（例如系统缺少 WebP/AVIF 扩展）失败，清除该 URL 直链缓存并通过后端代理转码再试一次
            if (!ct.IsCancellationRequested && !IsLocalLoopbackUrl(normalizedUrl))
            {
                RemoveCachedImageBytes(cacheKey);
                var proxyUrl = BuildBackendThumbUrl(normalizedUrl, cleanTaskId);
                var compatBytes = await FetchBytesFromUrlCoreAsync(proxyUrl, applyPlatformReferer: false, ct);
                if (compatBytes is { Length: > 0 } && !ct.IsCancellationRequested)
                {
                    var fallbackBmp = await DecodeImageBytesAsync(compatBytes, decodePixelWidth, ct);
                    if (fallbackBmp is not null)
                    {
                        PutCachedImageBytes(cacheKey, compatBytes);
                        return (fallbackBmp, compatBytes);
                    }
                }
            }
            return (null, null);
        }
        catch (OperationCanceledException)
        {
            return (null, null);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string BuildBackendThumbUrl(string? url, string? taskId)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(url) && !IsLocalLoopbackUrl(url))
        {
            parts.Add($"url={Uri.EscapeDataString(url)}");
        }
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            parts.Add($"task_id={Uri.EscapeDataString(taskId)}");
        }
        return $"{GetBackendBaseUrl()}/api/media/thumb?{string.Join("&", parts)}";
    }

    private static async Task<byte[]?> GetCachedOrFetchBytesAsync(string url, string taskId, string cacheKey, CancellationToken ct)
    {
        if (TryGetCachedImageBytes(cacheKey, out var hit))
        {
            return hit;
        }

        if (FailedImageUrls.TryGetValue(cacheKey, out var failedAt) && DateTimeOffset.UtcNow - failedAt < TimeSpan.FromSeconds(5))
        {
            return null;
        }

        return await InflightImageDownloads.GetAsync(cacheKey,
            sharedCt => FetchCoverBytesWithFallbackAsync(url, taskId, sharedCt),
            data =>
            {
                if (data is { Length: > 0 })
                {
                    PutCachedImageBytes(cacheKey, data);
                    FailedImageUrls.TryRemove(cacheKey, out _);
                }
                else
                {
                    var now = DateTimeOffset.UtcNow;
                    if (FailedImageUrls.Count >= MaxFailedImageUrls)
                    {
                        foreach (var kv in FailedImageUrls)
                            if (now - kv.Value > TimeSpan.FromSeconds(30) || FailedImageUrls.Count >= MaxFailedImageUrls)
                                FailedImageUrls.TryRemove(kv.Key, out _);
                    }
                    FailedImageUrls[cacheKey] = now;
                }
            }, ct);
    }

    private static async Task<byte[]?> FetchCoverBytesWithFallbackAsync(string url, string taskId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (IsLocalLoopbackUrl(url))
            {
                var localPreview = await FetchBytesFromUrlCoreAsync(url, applyPlatformReferer: false, ct).ConfigureAwait(false);
                if (localPreview is { Length: > 0 }) return localPreview;
            }
            else if (!ShouldPreferBackendThumbProxy(url))
            {
                var direct = await FetchBytesFromUrlCoreAsync(url, applyPlatformReferer: true, ct).ConfigureAwait(false);
                if (direct is { Length: > 0 })
                {
                    return direct;
                }
            }
        }

        if (ct.IsCancellationRequested) return null;
        // 回退统一走后端 /api/media/thumb：支持应用内代理、平台 Cookie/Referer、WebP/AVIF 自动转码以及本地文件封面提取
        var proxyUrl = BuildBackendThumbUrl(url, taskId);
        return await FetchBytesFromUrlCoreAsync(proxyUrl, applyPlatformReferer: false, ct).ConfigureAwait(false);
    }

    private static void ApplyPlatformImageHeaders(HttpRequestMessage req, string url)
    {
        req.Headers.TryAddWithoutValidation("Accept", "image/jpeg,image/png,image/gif,image/bmp,image/webp,*/*;q=0.8");
        var lower = url.ToLowerInvariant();
        if (lower.Contains("hdslb.com") || lower.Contains("bilibili.com"))
            req.Headers.Referrer = new Uri("https://www.bilibili.com/");
        else if (lower.Contains("pximg.net") || lower.Contains("pixiv.net"))
            req.Headers.Referrer = new Uri("https://www.pixiv.net/");
        else if (lower.Contains("sinaimg.cn") || lower.Contains("weibo.com"))
            req.Headers.Referrer = new Uri("https://weibo.com/");
        else if (lower.Contains("xhscdn.com") || lower.Contains("xiaohongshu.com"))
            req.Headers.Referrer = new Uri("https://www.xiaohongshu.com/");
        else if (lower.Contains("douyinpic.com") || lower.Contains("byteimg.com") || lower.Contains("douyincdn.com") || lower.Contains("douyin.com"))
            req.Headers.Referrer = new Uri("https://www.douyin.com/");
        else if (lower.Contains("yximgs.com") || lower.Contains("kuaishou.com") || lower.Contains("kwimgs.com"))
            req.Headers.Referrer = new Uri("https://www.kuaishou.com/");
        else if (lower.Contains("cdninstagram.com") || lower.Contains("instagram.com"))
            req.Headers.Referrer = new Uri("https://www.instagram.com/");
        else if (lower.Contains("fbcdn.net") || lower.Contains("facebook.com"))
            req.Headers.Referrer = new Uri("https://www.facebook.com/");
    }

    private static async Task<byte[]?> FetchBytesFromUrlCoreAsync(string url, bool applyPlatformReferer, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (applyPlatformReferer)
            {
                ApplyPlatformImageHeaders(req, url);
            }
            using var resp = await ImageHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return bytes.Length >= 12 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static void RemoveCachedImageBytes(string url)
    {
        lock (CacheLock)
        {
            if (ImageByteCache.TryGetValue(url, out var existing))
            {
                _cachedBytesTotal -= existing.Value.Bytes.Length;
                ImageLruList.Remove(existing);
                ImageByteCache.Remove(url);
            }
        }
    }

    private static bool TryGetCachedImageBytes(string url, out byte[] bytes)
    {
        lock (CacheLock)
        {
            if (ImageByteCache.TryGetValue(url, out var node))
            {
                ImageLruList.Remove(node);
                ImageLruList.AddFirst(node);
                bytes = node.Value.Bytes;
                return true;
            }
        }
        bytes = Array.Empty<byte>();
        return false;
    }

    /// <summary>同步查询内存图像缓存字节，供音视频播放器及图片查看器零等待启动模糊背景与首图解码。</summary>
    internal static bool TryGetCachedMediaBytes(string? url, string? taskId, out byte[] bytes)
    {
        var normalizedUrl = ResolveNormalizedImageUrl(url);
        var cleanTaskId = (taskId ?? string.Empty).Trim();
        var cacheKey = string.IsNullOrWhiteSpace(normalizedUrl) ? $"task://{cleanTaskId}" : normalizedUrl;
        if (!string.IsNullOrWhiteSpace(cacheKey) && TryGetCachedImageBytes(cacheKey, out bytes) && bytes.Length > 0)
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(normalizedUrl))
        {
            var proxyUrl = BuildBackendThumbUrl(normalizedUrl, cleanTaskId);
            if (TryGetCachedImageBytes(proxyUrl, out bytes) && bytes.Length > 0)
            {
                return true;
            }
        }
        bytes = Array.Empty<byte>();
        return false;
    }

    private static void PutCachedImageBytes(string url, byte[] bytes)
    {
        if (bytes.Length > 4 * 1024 * 1024) return;
        lock (CacheLock)
        {
            if (ImageByteCache.TryGetValue(url, out var existing))
            {
                _cachedBytesTotal -= existing.Value.Bytes.Length;
                ImageLruList.Remove(existing);
                ImageByteCache.Remove(url);
            }

            var node = new LinkedListNode<(string Url, byte[] Bytes)>((url, bytes));
            ImageLruList.AddFirst(node);
            ImageByteCache[url] = node;
            _cachedBytesTotal += bytes.Length;

            while (ImageByteCache.Count > MaxCachedImages || _cachedBytesTotal > _encodedLimit)
            {
                var tail = ImageLruList.Last;
                if (tail is null) break;
                ImageLruList.RemoveLast();
                ImageByteCache.Remove(tail.Value.Url);
                _cachedBytesTotal -= tail.Value.Bytes.Length;
            }
        }
    }

    /// <summary>
    /// 无锁读取本地图片文件或图集 ZIP 条目并解码为 BitmapImage（支持 GIF 动图），避免锁定磁盘文件
    /// </summary>
    public static async Task<BitmapSource?> LoadLocalOrZipImageAsync(string? localPath, string? zipPath = null, string? zipEntry = null, CancellationToken ct = default)
    {
        try
        {
            byte[]? bytes = null;
            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            {
                bytes = await File.ReadAllBytesAsync(localPath, ct);
            }
            else if (!string.IsNullOrWhiteSpace(zipPath) && !string.IsNullOrWhiteSpace(zipEntry) && File.Exists(zipPath))
            {
                bytes = await Task.Run(() =>
                {
                    using var archive = ZipFile.OpenRead(zipPath);
                    var entry = archive.GetEntry(zipEntry);
                    if (entry is null) return null;
                    using var stream = entry.Open();
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    return ms.ToArray();
                }, ct);
            }

            if (bytes is null || bytes.Length == 0 || ct.IsCancellationRequested) return null;
            return await DecodeImageBytesAsync(bytes, 0, ct);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<BitmapSource?> DecodeImageBytesAsync(byte[]? bytes, int decodePixelWidth = 0, CancellationToken ct = default)
    {
        if (bytes is null || bytes.Length < 12 || ct.IsCancellationRequested) return null;
        using var decoder = new ImageDecodePipeline(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        try { return await decoder.DecodeAsync(bytes, decodeWidth: decodePixelWidth, animate: false, cancellationToken: ct); }
        catch (OperationCanceledException) { return null; }
        catch { return null; }
    }

    public static async Task<byte[]?> FetchPreviewImageBytesAsync(string url, string? taskId, CancellationToken ct)
    {
        var normalized = ResolveNormalizedImageUrl(url);
        var raw = await FetchBytesFromUrlCoreAsync(normalized, applyPlatformReferer: true, ct);
        if (raw is { Length: > 0 }) return raw;
        return await GetCachedOrFetchBytesAsync(normalized, taskId ?? "", normalized, ct);
    }

    private const string AutostartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string DesktopAutostartValueName = "OmniDownloader";
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private const uint SwpNoSizePos = 0x0001;
    private const uint SwpNoMovePos = 0x0002;
    private const uint SwpNoActivatePos = 0x0010;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    /// <summary>
    /// 设置或取消窗口置顶，同时兼容 Win11 OverlappedPresenter 与 Win10 无边框模式
    /// </summary>
    public static void SetAlwaysOnTop(Window? window, bool alwaysOnTop)
    {
        if (window is null) return;
        try
        {
            if (window.AppWindow?.Presenter is OverlappedPresenter op)
            {
                op.IsAlwaysOnTop = alwaysOnTop;
            }
        }
        catch
        {
        }

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                _ = SetWindowPos(
                    hwnd,
                    alwaysOnTop ? HwndTopMost : HwndNoTopMost,
                    0, 0, 0, 0,
                    SwpNoMovePos | SwpNoSizePos | SwpNoActivatePos);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 在 Win11 / Win10 上平滑切换标准模式与小窗模式的窗体宽高（按显示器 DPI 缩放，居中锚点防跳出屏幕工作区）
    /// </summary>
    public static void ResizeWindowInDips(Window? window, int dipWidth, int dipHeight)
    {
        if (window?.AppWindow is null) return;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            var dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var targetW = (int)Math.Round(dipWidth * scale);
            var targetH = (int)Math.Round(dipHeight * scale);

            var display = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            var work = display.WorkArea;
            targetW = Math.Clamp(targetW, (int)Math.Round(340 * scale), Math.Max(420, work.Width - 32));
            targetH = Math.Clamp(targetH, (int)Math.Round(420 * scale), Math.Max(420, work.Height - 32));

            var curPos = window.AppWindow.Position;
            var newX = Math.Clamp(curPos.X, work.X + 8, Math.Max(work.X + 8, work.X + work.Width - targetW - 8));
            var newY = Math.Clamp(curPos.Y, work.Y + 8, Math.Max(work.Y + 8, work.Y + work.Height - targetH - 8));
            window.AppWindow.MoveAndResize(new RectInt32(newX, newY, targetW, targetH));
        }
        catch
        {
        }
    }

    /// <summary>
    /// 清理历史遗留的网页版自启动注册表项与开始菜单启动快捷方式，避免升级后后台继续自动拉起网页版
    /// </summary>
    public static void CleanupLegacyWebAutostartEntries()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AutostartRunKey, writable: true);
            if (key is not null)
            {
                foreach (var oldName in new[] { "OmniDownloader_Web", "OmniDownloaderWeb" })
                {
                    try { key.DeleteValue(oldName, throwOnMissingValue: false); } catch { }
                }
            }
        }
        catch
        {
        }

        try
        {
            var startup = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup));
            if (Directory.Exists(startup))
            {
                foreach (var oldLink in new[] { "OmniDownloader 网页版.lnk", "OmniDownloaderWeb.lnk" })
                {
                    var p = Path.Combine(startup, oldLink);
                    if (File.Exists(p))
                    {
                        try { File.Delete(p); } catch { }
                    }
                }
            }
        }
        catch
        {
        }
    }

    public static bool IsDesktopAutostartEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AutostartRunKey, writable: false);
            var val = key?.GetValue(DesktopAutostartValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetDesktopAutostart(bool enable)
    {
        CleanupLegacyWebAutostartEntries();
        if (!enable)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AutostartRunKey, writable: true);
                key?.DeleteValue(DesktopAutostartValueName, throwOnMissingValue: false);
            }
            catch
            {
            }
            return;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new InvalidOperationException("未找到当前客户端可执行文件路径，无法设置开机自启动");
        }

        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(AutostartRunKey, writable: true))
        {
            key.SetValue(DesktopAutostartValueName, $"\"{exePath}\" --autostart", Microsoft.Win32.RegistryValueKind.String);
        }

        if (!IsDesktopAutostartEnabled())
        {
            throw new InvalidOperationException("无法写入 Windows 开机自启动注册表项，请检查系统权限");
        }
    }
}
