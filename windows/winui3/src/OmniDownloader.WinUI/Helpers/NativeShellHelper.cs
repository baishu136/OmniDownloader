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
    private const int MaxCachedBytes = 16 * 1024 * 1024;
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
    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.Image, string> BoundImageUrls = new();
    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.Image, CancellationTokenSource> BoundImageCts = new();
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

    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.Image, object> HookedThumbnailImages = new();

    private static void OnThumbnailBindingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Microsoft.UI.Xaml.Controls.Image img) return;
        EnsureThumbnailLifecycleHooked(img);
        if (img.IsLoaded)
        {
            _ = ReloadBoundImageAsync(img);
        }
    }

    private static void EnsureThumbnailLifecycleHooked(Microsoft.UI.Xaml.Controls.Image img)
    {
        if (HookedThumbnailImages.TryGetValue(img, out _)) return;
        HookedThumbnailImages.Add(img, new object());
        img.Loaded += (_, _) => _ = ReloadBoundImageAsync(img);
        img.Unloaded += (_, _) =>
        {
            if (BoundImageCts.TryGetValue(img, out var cts))
            {
                try { cts.Cancel(); cts.Dispose(); } catch { }
                BoundImageCts.Remove(img);
            }
        };
    }

    private static string ResolveEffectiveBoundUrl(Microsoft.UI.Xaml.Controls.Image img)
    {
        var bound = GetBoundThumbnailUrl(img);
        if (!string.IsNullOrWhiteSpace(bound)) return bound.Trim();
        return (img.Tag as string)?.Trim() ?? string.Empty;
    }

    private static async Task ReloadBoundImageAsync(Microsoft.UI.Xaml.Controls.Image img)
    {
        var url = ResolveEffectiveBoundUrl(img);
        var taskId = GetBoundTaskId(img).Trim();
        var cacheKey = $"{url}##{taskId}";

        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(taskId))
        {
            if (BoundImageCts.TryGetValue(img, out var oldCts))
            {
                try { oldCts.Cancel(); oldCts.Dispose(); } catch { }
                BoundImageCts.Remove(img);
            }
            BoundImageUrls.Remove(img);
            img.Source = null;
            return;
        }

        if (img.Source is not null && BoundImageUrls.TryGetValue(img, out var loadedKey) && string.Equals(loadedKey, cacheKey, StringComparison.Ordinal))
        {
            return;
        }

        if (BoundImageCts.TryGetValue(img, out var prevCts))
        {
            try { prevCts.Cancel(); prevCts.Dispose(); } catch { }
        }
        var cts = new CancellationTokenSource();
        BoundImageCts.AddOrUpdate(img, cts);
        BoundImageUrls.Remove(img);
        img.Source = null;

        var decodeWidth = GetThumbnailDecodeWidth(img);
        if (decodeWidth <= 0) decodeWidth = 280;

        var bmp = await LoadImageAsync(url, decodePixelWidth: decodeWidth, ct: cts.Token, taskId: taskId);
        if (cts.IsCancellationRequested || !img.IsLoaded) return;

        var latestKey = $"{ResolveEffectiveBoundUrl(img)}##{GetBoundTaskId(img).Trim()}";
        if (bmp is not null && string.Equals(latestKey, cacheKey, StringComparison.Ordinal))
        {
            BoundImageUrls.AddOrUpdate(img, cacheKey);
            img.Source = bmp;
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
        public long Epoch { get; set; }
        public string? FailureReason { get; set; }
    }

    private static bool BackdropBindingValid(Window window, EffectiveBackdropKind kind)
    {
        if (kind is EffectiveBackdropKind.Solid or EffectiveBackdropKind.MonochromeHalftone)
            return window.SystemBackdrop is null && !HasPendingNativeBackdropCleanup(WindowNative.GetWindowHandle(window));
        return window.SystemBackdrop switch
        {
            SafeSystemBackdropBase system => system.EnsureCurrentBinding(),
            TransparentGlassBackdrop glass => glass.EnsureCurrentBinding(),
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
            return new BorderlessWindowChromeHelper(window, titleBarDragRegion, win10ResizeLayer!, onMaximizedChanged);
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
            transparentSupported: styleKey == BackdropStyleLogic.AeroKey ? GlassEnvironment.FallbackReason is null : null);
        if (GlassEnvironment.HighContrast || BackdropStyleLogic.IsCustom(kind) && !BackdropStyleLogic.IsHalftone(kind) && GlassEnvironment.FallbackReason is not null) kind = EffectiveBackdropKind.Solid;

        var surfaceBase = ResolveSurfaceColor(kind, isDark, pureBlackDark);

        if (AppliedWindowBackdrops.TryGetValue(window, out var current)
            && current.Kind == kind
            && string.Equals(current.StyleKey, styleKey, StringComparison.Ordinal)
            && current.IsDark == isDark && BackdropBindingValid(window, kind))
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
                    if (window.SystemBackdrop is not TransparentGlassBackdrop glass || !glass.EnsureCurrentBinding())
                    {
                        replacedInstance = true;
                        ReplaceWindowBackdrop(window, new TransparentGlassBackdrop());
                        // WinUI enables HostBackdrop after OnTargetConnected.
                        // Apply Aero after that setter, inside the same guarded
                        // handover so a native failure commits the safe fallback.
                        SetGhostAero(WindowNative.GetWindowHandle(window), true);
                    }
                    break;

                case EffectiveBackdropKind.MonochromeHalftone:
                    // Paper is a fully opaque XAML/Composition output, not a
                    // transparent glass controller. Sampling is a separate input.
                    replacedInstance = window.SystemBackdrop is not null;
                    ReplaceWindowBackdrop(window, null);
                    break;

                case EffectiveBackdropKind.Acrylic:
                {
                    var (tint, tintOp, lumOp, fallback) = ResolveAcrylicParams(kind, styleKey, isDark);
                    if (window.SystemBackdrop is ConfigurableAcrylicBackdrop acr && acr.EnsureCurrentBinding() && acr.TryUpdateCustomConfiguration(DesktopAcrylicKind.Thin, tint, tintOp, lumOp, fallback))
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
                Epoch = Interlocked.Increment(ref _backdropEpoch)
            });
            return (EffectiveBackdropKind.Solid, BackdropStyleLogic.SolidKey, ResolveSurfaceColor(EffectiveBackdropKind.Solid, isDark, pureBlackDark), true);
        }

        return (kind, styleKey, surfaceBase, replacedInstance);
    }

    private static (Color TintColor, float TintOpacity, float LuminosityOpacity, Color FallbackColor) ResolveAcrylicParams(
        EffectiveBackdropKind kind,
        string styleKey,
        bool isDark)
    {
        if (kind == EffectiveBackdropKind.Acrylic)
        {
            return isDark
                ? (Color.FromArgb(255, 16, 23, 34), 0.025f, 0.28f, Color.FromArgb(255, 22, 25, 32))
                : (Color.FromArgb(255, 238, 246, 255), 0.035f, 0.25f, Color.FromArgb(255, 240, 244, 250));
        }

        // Base keeps the soft native frosting, but lets the environment color through.
        return isDark
            ? (Color.FromArgb(255, 25, 28, 35), 0.28f, 0.67f, Color.FromArgb(255, 28, 30, 38))
            : (Color.FromArgb(255, 247, 249, 252), 0.28f, 0.52f, Color.FromArgb(255, 244, 246, 250));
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
            _ => isDark ? Color.FromArgb(255, 28, 29, 34) : Color.FromArgb(255, 243, 245, 249)
        };
    }

    /// <summary>
    /// 为 WinUI 3 窗口挂载 Win32 防擦除闪烁与顶部白边抑制子类：
    /// 屏蔽 GDI 默认白底擦除、清除白底类画刷并在 Windows 10 下覆写扩展标题栏顶部 1px 非客户区白边。
    /// </summary>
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
                if (uMsg == 0x001A || uMsg == 0x031A) GlassEnvironment.NotifySystemChanged();
                if (uMsg == 0x001A && wParam == new IntPtr(0x14)) GlassScene.NotifyWallpaperChanged();
                if (uMsg is 0x031E or 0x007E) QueueTransparentCompositionRecovery(hWnd);
                if (uMsg == 0x0218 && wParam.ToInt64() is 6 or 7 or 18) QueueTransparentCompositionRecovery(hWnd);

                if ((uMsg == WmNcPaint || uMsg == WmNcActivate) &&
                    !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    var res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                    if (TransparentWindows.Contains(hWnd)) RestoreTransparentClientAlpha(hWnd);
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
                        GhostAeroWindows.Remove(hWnd);
                        PendingGhostAeroCleanups.Remove(hWnd);
                        PendingNativeRecoveries.Remove(hWnd);
                        ExtendedTitleWindows.Remove(hWnd);
                    }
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
    private static (bool Glass, bool Dark) _lastAccentTextContext;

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
            var bg = new UISettings().GetColorValue(UIColorType.Background);
            return bg.R < 128 && bg.G < 128 && bg.B < 128;
        }
        catch
        {
            return Application.Current?.RequestedTheme == ApplicationTheme.Dark;
        }
    }

    private static void RefreshSystemPalette()
    {
        try
        {
            var ui = new UISettings();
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

    private static bool ApplyAccentResources(string accentSetting, bool forceApply = false, bool glassText = false, bool dark = false)
    {
        var normalized = ThemeAccentHelper.NormalizeSetting(accentSetting);
        if (!forceApply && _lastAccentTextContext == (glassText, dark) && string.Equals(_lastAccentKey, normalized, StringComparison.Ordinal) &&
            normalized != ThemeAccentHelper.SystemKey)
        {
            return false;
        }

        if (normalized == ThemeAccentHelper.SystemKey || forceApply)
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

        static Dictionary<string, Color> BuildBrushMap(
            bool darkMode,
            Color baseCol, Color light1, Color light2, Color light3,
            Color dark1, Color dark2, Color dark3,
            bool useDarkFgLight, bool useDarkFgDark)
        {
            var fill = darkMode ? light2 : dark1;
            var fillHover = darkMode ? light1 : dark2;
            var fillPressed = darkMode ? baseCol : dark3;
            var txtPrimary = darkMode ? light3 : dark2;
            var txtSecondary = darkMode ? light3 : dark3;
            var txtTertiary = darkMode ? light2 : dark1;
            var fg = (darkMode ? useDarkFgDark : useDarkFgLight) ? Colors.Black : Colors.White;

            return new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                ["AccentFillColorDefaultBrush"] = fill,
                ["AccentFillColorSecondaryBrush"] = Color.FromArgb(230, fill.R, fill.G, fill.B),
                ["AccentFillColorTertiaryBrush"] = Color.FromArgb(204, fill.R, fill.G, fill.B),
                ["AccentTextFillColorPrimaryBrush"] = txtPrimary,
                ["AccentTextFillColorSecondaryBrush"] = txtSecondary,
                ["AccentTextFillColorTertiaryBrush"] = txtTertiary,
                ["TextOnAccentFillColorPrimaryBrush"] = fg,
                ["TextOnAccentFillColorSecondaryBrush"] = Color.FromArgb(180, fg.R, fg.G, fg.B),
                ["AccentButtonBackground"] = fill,
                ["AccentButtonBackgroundPointerOver"] = fillHover,
                ["AccentButtonBackgroundPressed"] = fillPressed,
                ["AccentButtonForeground"] = fg,
                ["AccentButtonForegroundPointerOver"] = fg,
                ["AccentButtonForegroundPressed"] = fg,
                ["ToggleSwitchFillOn"] = fill,
                ["ToggleSwitchFillOnPointerOver"] = fillHover,
                ["ToggleSwitchFillOnPressed"] = fillPressed,
                ["CheckBoxCheckBackgroundFillChecked"] = fill,
                ["CheckBoxCheckBackgroundFillCheckedPointerOver"] = fillHover,
                ["CheckBoxCheckBackgroundFillCheckedPressed"] = fillPressed,
                ["CheckBoxCheckBackgroundStrokeChecked"] = fill,
                ["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = fillHover,
                ["CheckBoxCheckBackgroundStrokeCheckedPressed"] = fillPressed,
                ["CheckBoxCheckGlyphForegroundChecked"] = fg,
                ["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = fg,
                ["CheckBoxCheckGlyphForegroundCheckedPressed"] = fg,
                ["ProgressBarForeground"] = fill,
                ["SliderTrackValueFill"] = fill,
                ["SliderTrackValueFillPointerOver"] = fillHover,
                ["SliderTrackValueFillPressed"] = fillPressed,
                ["SliderThumbBackground"] = fill,
                ["SliderThumbBackgroundPointerOver"] = fillHover,
                ["SliderThumbBackgroundPressed"] = fillPressed,
                ["TextControlBorderBrushFocused"] = fill,
                ["HyperlinkButtonForeground"] = txtPrimary,
                ["HyperlinkButtonForegroundPointerOver"] = txtSecondary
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

        static void ApplyBrushMap(ResourceDictionary dict, Dictionary<string, Color> map)
        {
            foreach (var (key, color) in map)
            {
                try
                {
                    if (dict.TryGetValue(key, out var existing) && existing is SolidColorBrush brush)
                    {
                        try
                        {
                            if (brush.Color != color) brush.Color = color;
                            continue;
                        }
                        catch
                        {
                        }
                    }
                    dict[key] = new SolidColorBrush(color);
                }
                catch
                {
                }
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
            ApplyBrushMap(lightDict, lightMap);
            ApplyBrushMap(darkDict, darkMap);
            if (glassText && !dark)
            {
                // Bright system accents can otherwise remain nearly white on light
                // glass. Keep the user's hue, using its dark shade for small text.
                // Default still executes the exact native palette path above.
                ApplyBrushMap(lightDict, new Dictionary<string, Color>
                {
                    ["AccentTextFillColorPrimaryBrush"] = d3,
                    ["AccentTextFillColorSecondaryBrush"] = d3,
                    ["AccentTextFillColorTertiaryBrush"] = d3,
                    ["HyperlinkButtonForeground"] = d3,
                    ["HyperlinkButtonForegroundPointerOver"] = d3
                });
            }
        }

        var changed = !string.Equals(_lastAccentKey, normalized, StringComparison.Ordinal);
        _lastAccentKey = normalized;
        _lastAccentTextContext = (glassText, dark);
        return changed;
    }

    private static void ApplyThemeAndTitleBarColorsCore(
        Window window,
        string themePreference,
        bool pureBlackDark,
        string? accentColorHex = null,
        string? backdropStyle = null,
        bool enableBackdrop = false,
        Microsoft.UI.Xaml.Controls.NavigationView? navView = null,
        bool animateSurfaces = false)
    {
        if (window.Content is not FrameworkElement root) return;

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
        ApplyAccentResources(accentColorHex ?? ThemeAccentHelper.SystemKey, glassText: false, dark: isDark);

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
            WindowMaterialPalette.Apply(root, appliedKind, isDark, animateSurfaces);
            ApplyBackdropCardResources(root, appliedKind, isDark, pureBlackDark, animateSurfaces);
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

                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    uint borderColorRef = appliedKind == EffectiveBackdropKind.Aero ? 0xFFFFFFFFu : isDark
                        ? (pureBlackDark ? 0x00181818u : appliedKind == EffectiveBackdropKind.Aero ? 0x00323232u : 0x0032343Cu)
                        : 0xFFFFFFFFu;
                    _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColorRef, sizeof(uint));
                    if (appliedKind == EffectiveBackdropKind.Aero) UpdateGhostAeroBorder(hwnd);
                }
                else if (enableBackdrop)
                {
                    // Native Aero must not extend the NC theme plane over its
                    // transparent client. Other backdrop paths keep their frame.
                    var margins = appliedKind == EffectiveBackdropKind.Aero
                        ? TransparentFrameMargins()
                        : window.SystemBackdrop is not null
                        ? new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 }
                        : new DwmMargins { Left = 0, Right = 0, Top = 0, Bottom = 1 };
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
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

        if (root is Microsoft.UI.Xaml.Controls.Panel rootPanel)
        {
            SolidColorBrush targetBrush;
            if (isDark && pureBlackDark)
            {
                targetBrush = _pureBlackBrush ??= new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));
            }
            else if (BackdropStyleLogic.IsHalftone(appliedKind))
            {
                var gray = HalftoneRenderProfile.ForTheme(isDark).Background;
                targetBrush = new SolidColorBrush(Color.FromArgb(255, gray, gray, gray));
            }
            else if (window.SystemBackdrop is null)
            {
                if (appliedKind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
                {
                    _wallpaperMicaBrush ??= new SolidColorBrush(surfaceBase);
                    Motion.AnimateColor(_wallpaperMicaBrush, surfaceBase, root.IsLoaded);
                    targetBrush = _wallpaperMicaBrush;
                }
                else
                {
                    targetBrush = isDark
                        ? (_darkBgBrush ??= new SolidColorBrush(Color.FromArgb(255, 28, 29, 34)))
                        : (_lightBgBrush ??= new SolidColorBrush(Color.FromArgb(255, 243, 245, 249)));
                }
            }
            else
            {
                // The glass itself supplies the scene. Readability belongs to
                // local surfaces rather than an opaque veil over the whole window.
                targetBrush = appliedKind == EffectiveBackdropKind.Aero
                    ? isDark
                        ? (_aeroDarkBgBrush ??= new SolidColorBrush(Colors.Transparent))
                        : (_aeroLightBgBrush ??= new SolidColorBrush(Colors.Transparent))
                    : appliedKind == EffectiveBackdropKind.Acrylic
                        ? new SolidColorBrush(isDark ? Color.FromArgb(5, 12, 18, 28) : Color.FromArgb(3, 250, 252, 255))
                        : (_transparentBrush ??= new SolidColorBrush(Colors.Transparent));
            }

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

        if (navView is not null)
        {
            ApplyNavigationBackdropColors(navView, appliedKind, appliedStyleKey, surfaceBase, isDark, pureBlackDark, animateSurfaces);
        }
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
            tb.ButtonForegroundColor = isDark ? Color.FromArgb(255, 240, 242, 248) : Color.FromArgb(255, 24, 28, 36);
            tb.ButtonInactiveForegroundColor = isDark ? Color.FromArgb(255, 140, 148, 165) : Color.FromArgb(255, 110, 118, 130);
            if (GlassEnvironment.HighContrast) tb.ButtonForegroundColor = tb.ButtonInactiveForegroundColor = GlassEnvironment.Foreground;
            tb.ButtonHoverBackgroundColor = isDark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0);
            tb.ButtonHoverForegroundColor = tb.ButtonForegroundColor;
        }

    }

    private static bool IsMicaSupportedSafe()
    {
        try { return MicaController.IsSupported(); } catch { return false; }
    }

    private static bool IsAcrylicSupportedSafe()
    {
        try { return DesktopAcrylicController.IsSupported(); } catch { return false; }
    }

    private static void ApplyBackdropCardResources(FrameworkElement root, EffectiveBackdropKind kind, bool isDark, bool pureBlackDark, bool animate = false)
    {
        Color lightSurface, darkSurface, lightBorder, darkBorder;
        if (GlassEnvironment.HighContrast)
        {
            lightSurface = darkSurface = GlassEnvironment.Background;
            lightBorder = darkBorder = GlassEnvironment.Foreground;
        }
        else if (pureBlackDark)
        {
            lightSurface = Color.FromArgb(245, 255, 255, 255);
            lightBorder = Color.FromArgb(24, 0, 0, 0);
            darkSurface = Color.FromArgb(255, 16, 17, 21);
            darkBorder = Color.FromArgb(34, 255, 255, 255);
        }
        else
        {
            switch (kind)
            {
                case EffectiveBackdropKind.MonochromeHalftone:
                    lightSurface = Color.FromArgb(217, 245, 245, 245);
                    darkSurface = Color.FromArgb(217, 32, 32, 32);
                    lightBorder = Color.FromArgb(24, 0, 0, 0);
                    darkBorder = Color.FromArgb(32, 255, 255, 255);
                    break;
                case EffectiveBackdropKind.Aero:
                    lightSurface = Color.FromArgb(122, 250, 250, 250);
                    lightBorder = Color.FromArgb(24, 0, 0, 0);
                    darkSurface = Color.FromArgb(122, 28, 28, 28);
                    darkBorder = Color.FromArgb(32, 255, 255, 255);
                    break;

                case EffectiveBackdropKind.Acrylic:
                    // Previous Thin Aero appearance, including its local surfaces.
                    lightSurface = Color.FromArgb(46, 250, 253, 255);
                    lightBorder = Color.FromArgb(105, 255, 255, 255);
                    darkSurface = Color.FromArgb(46, 24, 31, 43);
                    darkBorder = Color.FromArgb(64, 255, 255, 255);
                    break;

                case EffectiveBackdropKind.MicaBase:
                case EffectiveBackdropKind.WallpaperMica:
                    lightSurface = Color.FromArgb(224, 255, 255, 255);
                    lightBorder = Color.FromArgb(24, 0, 0, 0);
                    darkSurface = Color.FromArgb(202, 40, 42, 50);
                    darkBorder = Color.FromArgb(32, 255, 255, 255);
                    break;

                case EffectiveBackdropKind.MicaAlt:
                case EffectiveBackdropKind.WallpaperMicaAlt:
                    lightSurface = Color.FromArgb(236, 255, 255, 255);
                    lightBorder = Color.FromArgb(28, 0, 0, 0);
                    darkSurface = Color.FromArgb(218, 42, 45, 54);
                    darkBorder = Color.FromArgb(36, 255, 255, 255);
                    break;

                case EffectiveBackdropKind.NativeOriginal:
                    // 原版经典参数：细腻均衡的卡片层次
                    lightSurface = Color.FromArgb(235, 255, 255, 255);
                    lightBorder = Color.FromArgb(22, 0, 0, 0);
                    darkSurface = Color.FromArgb(222, 42, 44, 52);
                    darkBorder = Color.FromArgb(30, 255, 255, 255);
                    break;

                default: // Solid
                    lightSurface = Color.FromArgb(255, 255, 255, 255);
                    lightBorder = Color.FromArgb(26, 0, 0, 0);
                    darkSurface = Color.FromArgb(255, 42, 44, 52);
                    darkBorder = Color.FromArgb(34, 255, 255, 255);
                    break;
            }
        }

        if(!GlassEnvironment.HighContrast&&!pureBlackDark)
            (lightSurface, lightBorder) = WindowMaterialPalette.LightCardColors(kind);
        var appResources = root.Resources;
        WindowMaterialPalette.Theme(appResources, "Light"); WindowMaterialPalette.Theme(appResources, "Default");
        ApplyTransientSurfaceResources(appResources, kind, isDark, animate);
        UpdateThemeDictBrush(appResources, "Light", "OmniCardSurfaceBrush", lightSurface, animate);
        UpdateThemeDictBrush(appResources, "Light", "OmniCardBorderBrush", lightBorder, animate);
        UpdateThemeDictBrush(appResources, "Default", "OmniCardSurfaceBrush", darkSurface, animate);
        UpdateThemeDictBrush(appResources, "Default", "OmniCardBorderBrush", darkBorder, animate);
    }

    private static void UpdateThemeDictBrush(ResourceDictionary rootDict, string themeKey, string brushKey, Color color, bool animate = false)
    {
        try
        {
            if (rootDict.ThemeDictionaries.TryGetValue(themeKey, out var obj) && obj is ResourceDictionary dict)
            {
                if (dict.Keys.Contains(brushKey) && dict.TryGetValue(brushKey, out var val) && val is SolidColorBrush b)
                {
                    Motion.AnimateColor(b, color, animate, MotionProfile.BackdropSurface);
                }
                else
                {
                    dict[brushKey] = new SolidColorBrush(color);
                }
            }
        }
        catch
        {
        }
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
            switch (kind)
            {
                case EffectiveBackdropKind.NativeOriginal:
                    // 原版原生平衡遮罩：既清晰凸显前景面板又柔和融出系统底层 Mica/Acrylic 光晕
                    contentBg = isDark ? Color.FromArgb(136, 30, 32, 38) : Color.FromArgb(182, 250, 251, 253);
                    paneBg = Colors.Transparent;
                    contentBorder = isDark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.Aero:
                    // Local readability plates: preserve a fully transparent root.
                    contentBg = isDark ? Color.FromArgb(179, 28, 28, 28) : Color.FromArgb(166, 250, 250, 250);
                    paneBg = contentBg;
                    contentBorder = Color.FromArgb(isDark ? (byte)46 : (byte)17, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.MonochromeHalftone:
                    contentBg = isDark ? Color.FromArgb(217, 32, 32, 32) : Color.FromArgb(217, 245, 245, 245);
                    paneBg = contentBg;
                    contentBorder = isDark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.Acrylic:
                    contentBg = isDark ? Color.FromArgb(6, 16, 24, 36) : Color.FromArgb(5, 240, 247, 255);
                    paneBg = Colors.Transparent;
                    contentBorder = isDark ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(48, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.MicaBase:
                    contentBg = isDark ? Color.FromArgb(92, 28, 30, 38) : Color.FromArgb(134, 248, 250, 255);
                    paneBg = Colors.Transparent;
                    contentBorder = isDark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.MicaAlt:
                    contentBg = isDark ? Color.FromArgb(128, 22, 24, 32) : Color.FromArgb(164, 240, 244, 250);
                    paneBg = Colors.Transparent;
                    contentBorder = isDark ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.WallpaperMica:
                    contentBg = BlendOpaqueColor(surfaceBase, isDark ? Color.FromArgb(255, 44, 47, 57) : Color.FromArgb(255, 255, 255, 255), isDark ? 0.36 : 0.50);
                    paneBg = Colors.Transparent;
                    contentBorder = isDark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
                    break;

                case EffectiveBackdropKind.WallpaperMicaAlt:
                    contentBg = BlendOpaqueColor(surfaceBase, isDark ? Color.FromArgb(255, 34, 37, 46) : Color.FromArgb(255, 245, 248, 254), isDark ? 0.56 : 0.68);
                    paneBg = Colors.Transparent;
                    contentBorder = isDark ? Color.FromArgb(38, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0);
                    break;

                default:
                    contentBg = isDark ? Color.FromArgb(255, 34, 36, 43) : Color.FromArgb(255, 250, 251, 254);
                    paneBg = isDark ? Color.FromArgb(255, 24, 25, 30) : Color.FromArgb(255, 238, 241, 247);
                    contentBorder = isDark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
                    break;
            }
        }

        UpdateNavResourceBrush(navView.Resources, "NavigationViewContentBackground", contentBg, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewExpandedPaneBackground", paneBg, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewTopPaneBackground", paneBg, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewDefaultPaneBackground", paneBg, animate);
        UpdateNavResourceBrush(navView.Resources, "NavigationViewContentGridBorderBrush", contentBorder, animate);
    }

    private static void UpdateNavResourceBrush(ResourceDictionary resources, string key, Color color, bool animate = false)
    {
        if (resources.Keys.Contains(key) && resources.TryGetValue(key, out var val) && val is SolidColorBrush rootBrush)
        {
            Motion.AnimateColor(rootBrush, color, animate, MotionProfile.BackdropSurface);
        }
        foreach (var dictKey in new[] { "Light", "Default" })
        {
            if (resources.ThemeDictionaries.TryGetValue(dictKey, out var obj) &&
                obj is ResourceDictionary dict &&
                dict.Keys.Contains(key) && dict.TryGetValue(key, out var tVal) &&
                tVal is SolidColorBrush themeBrush)
            {
                Motion.AnimateColor(themeBrush, color, animate, MotionProfile.BackdropSurface);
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

    public static void CopyText(string text)
    {
        var value = text ?? string.Empty;
        ClipboardTextCopied?.Invoke(value);
        var pkg = new DataPackage();
        pkg.SetText(value);
        Clipboard.SetContent(pkg);
    }

    public static async Task<string?> PickFolderAsync(Window owner)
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

    public static async Task<string?> PickTextFileContentAsync(Window owner, long maxBytes, params string[] extensions)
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

    public static async Task<bool> PickSaveTextFileAsync(Window owner, string suggestedFileName, string content)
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

    public static void OpenWithShell(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true
        });
    }

    /// <summary>
    /// 使用桌面 HTTP 客户端安全拉取远程或本地预览图片并解码为 BitmapImage：
    /// 内置并发去重、失败短时冷却与有界 LRU 字节缓存，且缩略图按 decodePixelWidth 降采样避免爆显存。
    /// </summary>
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

    /// <summary>
    /// 使用桌面 HTTP 客户端安全拉取远程或本地预览图片并解码为 BitmapImage：
    /// 内置并发去重、防盗链请求头、WebP/AVIF/代理失败自动回退本地服务端 /api/media/thumb 与有界 LRU 字节缓存。
    /// </summary>
    public static async Task<BitmapImage?> LoadImageAsync(string? url, int decodePixelWidth = 0, CancellationToken ct = default, string? taskId = null)
    {
        var normalizedUrl = ResolveNormalizedImageUrl(url);
        var cleanTaskId = (taskId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedUrl) && string.IsNullOrWhiteSpace(cleanTaskId)) return null;

        try
        {
            var cacheKey = string.IsNullOrWhiteSpace(normalizedUrl) ? $"task://{cleanTaskId}" : normalizedUrl;
            var bytes = await GetCachedOrFetchBytesAsync(normalizedUrl, cleanTaskId, cacheKey, ct);
            if (bytes is null || bytes.Length == 0 || ct.IsCancellationRequested) return null;

            var bmp = await DecodeImageBytesAsync(bytes, decodePixelWidth, ct);
            if (bmp is not null) return bmp;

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
                        return fallbackBmp;
                    }
                }
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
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
            () => FetchCoverBytesWithFallbackAsync(url, taskId),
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

    private static async Task<byte[]?> FetchCoverBytesWithFallbackAsync(string url, string taskId)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (IsLocalLoopbackUrl(url))
            {
                var localPreview = await FetchBytesFromUrlCoreAsync(url, applyPlatformReferer: false, CancellationToken.None);
                if (localPreview is { Length: > 0 }) return localPreview;
            }
            else if (!ShouldPreferBackendThumbProxy(url))
            {
                var direct = await FetchBytesFromUrlCoreAsync(url, applyPlatformReferer: true, CancellationToken.None);
                if (IsWicCompatibleHeader(direct))
                {
                    return direct;
                }
            }
        }

        // 回退统一走后端 /api/media/thumb：支持应用内代理、平台 Cookie/Referer、WebP/AVIF 自动转码以及本地文件封面提取
        var proxyUrl = BuildBackendThumbUrl(url, taskId);
        return await FetchBytesFromUrlCoreAsync(proxyUrl, applyPlatformReferer: false, CancellationToken.None);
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
        else if (lower.Contains("cdninstagram.com") || lower.Contains("fbcdn.net"))
            req.Headers.Referrer = new Uri("https://www.instagram.com/");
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

            while (ImageByteCache.Count > MaxCachedImages || _cachedBytesTotal > MaxCachedBytes)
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
    public static async Task<BitmapImage?> LoadLocalOrZipImageAsync(string? localPath, string? zipPath = null, string? zipEntry = null, CancellationToken ct = default)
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

    public static async Task<BitmapImage?> DecodeImageBytesAsync(byte[]? bytes, int decodePixelWidth = 0, CancellationToken ct = default)
    {
        if (bytes is null || bytes.Length < 12 || ct.IsCancellationRequested) return null;
        try
        {
            var bmp = new BitmapImage
            {
                CreateOptions = BitmapCreateOptions.IgnoreImageCache
            };
            if (decodePixelWidth > 0)
            {
                bmp.DecodePixelType = DecodePixelType.Logical;
                bmp.DecodePixelWidth = decodePixelWidth;
            }
            using var mem = new InMemoryRandomAccessStream();
            await mem.WriteAsync(bytes.AsBuffer()).AsTask(ct);
            await mem.FlushAsync().AsTask(ct);
            if (ct.IsCancellationRequested) return null;
            mem.Seek(0);
            await bmp.SetSourceAsync(mem).AsTask(ct);
            return bmp;
        }
        catch
        {
            return null;
        }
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

            var display = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary);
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
