using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;

namespace OmniDownloader.WinUI;

// A nonmodal auxiliary top-level HWND. It shares the application's existing
// MiniVm and services; it never initializes a backend, SSE or clipboard watcher.
public sealed partial class MiniWindow : Window
{
    private const int DefaultMiniWidthDip = 460;
    private const int DefaultMiniHeightDip = 126;
    private const int MinMiniWidthDip = 360;
    private const int MinMiniHeightDip = 118;
    private const int MaxMiniWidthDip = 760;
    private const int MaxMiniHeightDip = 160;

    private bool _closed, _ready, _resizing;
    private bool _applyingTheme;
    private string? _appliedThemeKey;
    private bool? _appliedTopmost;
    private double _lastScale = 1.0;
    private string _lastDisplaySignature = string.Empty;
    private int _fitWidthDip, _fitHeightPx;
    private bool _fitted, _autoHeight = true, _fitPending;
    private CancellationTokenSource? _resizeCts;
    private readonly DispatcherQueueTimer _geometryTimer;
    private readonly BorderlessWindowChromeHelper? _chrome;
    private TitleBarNativeRegions? _titleBarNativeRegions;
    private readonly WindowMoveSession _moveSession;
    private AppServices Services => AppServices.Current;

    public MiniWindow()
    {
        InitializeComponent();
        _chrome = NativeShellHelper.ConfigureWindowChrome(this, TitleBar, DefaultMiniWidthDip, DefaultMiniHeightDip, ResizeLayer);
        _chrome?.ConfigureBoundsLimits(MinMiniWidthDip, MinMiniHeightDip, allowMaximize: false);
        _moveSession = new WindowMoveSession(this, OnMoveCompleted);
        if (_chrome is null)
        {
            _moveSession.ConfigureMinMax(MinMiniWidthDip, MinMiniHeightDip, MaxMiniWidthDip, null);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                _titleBarNativeRegions = new TitleBarNativeRegions(this, TitleBar,
                    new FrameworkElement[] { MiniSettingsButton, PinButton, MainWindowButton });
            }
        }
        _geometryTimer = DispatcherQueue.CreateTimer();
        _geometryTimer.Interval = TimeSpan.FromMilliseconds(220);
        _geometryTimer.IsRepeating = false;
        _geometryTimer.Tick += OnGeometryTimerTick;
        if (_chrome is not null)
        {
            CaptionButtons.Visibility = Visibility.Visible;
            TitleBar.Padding = new Thickness(12, 0, 0, 0);
        }
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
        }
        var logo = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
        if (File.Exists(logo)) AppIcon.Source = new BitmapImage(new Uri(logo));
        ApplyTheme();
        RestoreBounds();
        ApplyTopmost();
        Services.MainVm.ThemeAppearanceChanged += ThemeChanged;
        Services.Loc.LanguageChanged += LanguageChanged;
        Motion.Initialize(DispatcherQueue);
        Activated += Window_Activated;
        RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
        RootGrid.SizeChanged += RootGrid_SizeChanged;
        RootGrid.Loaded += RootGrid_Loaded;
        AppWindow.Changed += WindowChanged;
        Closed += WindowClosed;
        _ready = true;
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_ready && !_closed && !NativeShellHelper.IsApplyingThemeRefresh) ApplyTheme();
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateTitleBarInset();

    private void RootGrid_Loaded(object sender, RoutedEventArgs args)
    {
        if (_closed) return;
        UpdateTitleBarInset();
        Localized.RefreshTree(RootGrid);
        GlassReadability.Refresh(RootGrid);
        ApplyTheme(force: true);
        if (_autoHeight)
        {
            FitCompactHeight();
        }
        else
        {
            ClampIntoWorkArea(Scale, WorkArea);
        }
        PlayShowEntrance();
    }

    public void RestoreOrActivate()
    {
        if (_closed) return;
        var wasHidden = !AppWindow.IsVisible;
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        AppWindow.Show();
        Activate();
        ApplyTheme();
        ApplyTopmost(force: true);
        if (_fitPending) FitCompactHeight();
        Services.SetWindowVisibility(this, true);
        if (wasHidden && RootGrid.IsLoaded) PlayShowEntrance();
    }

    private void PlayShowEntrance()
    {
        if (_closed || RootGrid is null) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(RootGrid);
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                v.StopAnimation("Opacity");
                v.StopAnimation("Scale");
                v.Opacity = 1f;
                v.Scale = Vector3.One;
                return;
            }
            var w = RootGrid.ActualWidth > 0 ? (float)RootGrid.ActualWidth : DefaultMiniWidthDip;
            var h = RootGrid.ActualHeight > 0 ? (float)RootGrid.ActualHeight : DefaultMiniHeightDip;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            v.StopAnimation("Opacity");
            v.StopAnimation("Scale");
            v.Opacity = 0f;
            v.Scale = new Vector3(0.96f, 0.96f, 1f);
            var durMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.MiniWindowEnterDuration));
            var c = v.Compositor;
            using var ease = Motion.Ease(c);
            using var op = c.CreateScalarKeyFrameAnimation();
            op.InsertExpressionKeyFrame(0f, "this.StartingValue");
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = TimeSpan.FromMilliseconds(durMs);
            op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", op);

            using var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
            sc.InsertKeyFrame(1f, Vector3.One, ease);
            sc.Duration = TimeSpan.FromMilliseconds(durMs);
            sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Scale", sc);
        }
        catch { }
    }

    private double Scale => NativeShellHelper.WindowScale(this);
    private bool IsMinimized => AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized;

    private RectInt32 WorkArea
    {
        get
        {
            try
            {
                return DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            }
            catch
            {
                // A torn-down or not-yet-realized window id must never take the geometry path down.
                return DisplayArea.Primary.WorkArea;
            }
        }
    }

    private void RestoreBounds()
    {
        var state = Services.LocalState.Current;
        var initialPosition = AppWindow.Position;
        var validPosition = MiniWindowBoundsPolicy.HasValidSavedPosition(state.MiniWindowX, state.MiniWindowY);
        var area = validPosition
            ? DisplayArea.GetFromPoint(new PointInt32(state.MiniWindowX!.Value, state.MiniWindowY!.Value), DisplayAreaFallback.Nearest).WorkArea
            : WorkArea;
        // 先移动到目标显示器工作区再读取 Scale，保证跨屏幕 DPI 换算准确
        AppWindow.Move(new PointInt32(area.X, area.Y));
        var scale = Scale;
        var plan = MiniWindowBoundsPolicy.ComputeRestorePlan(
            state.MiniWindowX,
            state.MiniWindowY,
            state.MiniWindowWidth,
            state.MiniWindowHeight,
            state.MiniWindowHeightManual,
            scale,
            area.X,
            area.Y,
            area.Width,
            area.Height,
            initialPosition.X,
            initialPosition.Y);
        _autoHeight = plan.AutoHeight;
        _fitWidthDip = (int)Math.Round(plan.WidthPx / Math.Max(0.5, scale));
        _fitHeightPx = plan.HeightPx;
        if (!plan.AutoHeight)
        {
            _fitted = true;
        }
        AppWindow.MoveAndResize(new RectInt32(plan.X, plan.Y, plan.WidthPx, plan.HeightPx));
        _lastScale = scale;
        _lastDisplaySignature = DisplaySignature();
    }

    private static string DisplaySignature()
    {
        try
        {
            return string.Join(
                ";",
                DisplayArea.FindAll().OrderBy(a => a.WorkArea.X).ThenBy(a => a.WorkArea.Y)
                    .Select(a => $"{a.WorkArea.X},{a.WorkArea.Y},{a.WorkArea.Width},{a.WorkArea.Height}"));
        }
        catch
        {
            return string.Empty;
        }
    }

    private void FitCompactHeight()
    {
        if (_closed) return;
        if (!_autoHeight)
        {
            ClampIntoWorkArea(Scale, WorkArea);
            return;
        }
        // Resizing a minimized/hidden window writes the iconic rect into its restore bounds and
        // measuring mid-drag fights the live resize session; defer until the window is usable again.
        if (IsMinimized || !AppWindow.IsVisible || _moveSession.Active || !Panel.IsLoaded)
        {
            _fitPending = true;
            return;
        }
        var scale = Scale;
        var area = WorkArea;
        var contentHeight = Panel.ContentHeight(Math.Max(MinMiniWidthDip, AppWindow.Size.Width / scale)) + 38;
        var targetDip = Math.Clamp((int)Math.Ceiling(contentHeight), MinMiniHeightDip, MaxMiniHeightDip);
        var targetPx = Math.Min((int)Math.Ceiling(targetDip * scale), area.Height);
        _fitWidthDip = (int)Math.Round(AppWindow.Size.Width / scale);
        _fitPending = false;
        var currentHeight = AppWindow.Size.Height;
        if (Math.Abs(currentHeight - targetPx) <= 2)
        {
            _fitHeightPx = currentHeight;
            _fitted = true;
            _autoHeight = true;
            return;
        }
        CancelPendingResize();
        var cts = new CancellationTokenSource();
        _resizeCts = cts;
        _ = FitCompactHeightAsync(AppWindow.Size.Width, currentHeight, targetPx, area, cts);
    }

    private void CancelPendingResize()
    {
        var cts = _resizeCts;
        _resizeCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private async Task FitCompactHeightAsync(int widthPx, int fromPx, int targetPx, RectInt32 area, CancellationTokenSource cts)
    {
        _resizing = true;
        try
        {
            var animate = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
            await Motion.ResizeHeightAsync(this, widthPx, fromPx, targetPx, animate, cts.Token);
            if (_closed || cts.IsCancellationRequested) return;
            var position = AppWindow.Position;
            var clampedY = Math.Clamp(position.Y, area.Y, area.Y + Math.Max(0, area.Height - targetPx));
            if (clampedY != position.Y) AppWindow.Move(new PointInt32(position.X, clampedY));
            _fitHeightPx = targetPx;
            _fitted = true;
            _autoHeight = true;
            SaveBounds();
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (ReferenceEquals(_resizeCts, cts))
            {
                _resizeCts = null;
                _resizing = false;
            }
            try { cts.Dispose(); } catch { }
        }
    }

    private void OnMoveCompleted()
    {
        if (_closed) return;
        // Save cheap state immediately; defer XAML measurement/native resize until the move loop exits.
        SaveBounds();
        _geometryTimer.Stop();
        _geometryTimer.Start();
    }

    private void OnGeometryTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        OnGeometrySettled();
    }

    private void OnGeometryChanged()
    {
        if (_closed || _resizing || _moveSession.Active) return;
        // A minimized or hidden window reports the iconic off-screen rect; it is never authoritative.
        if (IsMinimized || !AppWindow.IsVisible) return;
        SaveBounds();
        // Clamping and re-fitting must never run inside a live drag/resize step: they would fight
        // the pointer. Decide only once the geometry stops changing.
        _geometryTimer.Stop();
        _geometryTimer.Start();
    }

    private void OnGeometrySettled()
    {
        if (_closed || _resizing) return;
        if (_moveSession.Active)
        {
            _geometryTimer.Stop();
            _geometryTimer.Start();
            return;
        }
        if (IsMinimized || !AppWindow.IsVisible) return;

        // The settled geometry is the authoritative one; a native move/resize session suppressed
        // the per-step saves, so persist it here.
        SaveBounds();

        var scale = Scale;
        var area = WorkArea;
        var signature = DisplaySignature();
        var scaleChanged = Math.Abs(scale - _lastScale) > 0.001;
        // Only a real display-configuration change (monitor removed, resolution or taskbar changed)
        // may reposition the window; dragging it across monitors keeps the placement the user chose.
        var displaysChanged = !string.Equals(signature, _lastDisplaySignature, StringComparison.Ordinal);
        _lastScale = scale;
        _lastDisplaySignature = signature;
        if (scaleChanged || displaysChanged)
        {
            if (displaysChanged || ! _autoHeight) ClampIntoWorkArea(scale, area);
            if (_fitted && _autoHeight) FitCompactHeight();
            else if (_fitted)
            {
                _fitWidthDip = (int)Math.Round(AppWindow.Size.Width / scale);
                _fitHeightPx = AppWindow.Size.Height;
                SaveBounds();
            }
            return;
        }

        if (!_fitted) return;

        var size = AppWindow.Size;
        var widthChanged = Math.Abs((int)Math.Round(size.Width / scale) - _fitWidthDip) >= 2;
        var heightChanged = Math.Abs(size.Height - _fitHeightPx) > 2;
        if (heightChanged)
        {
            // 用户手动调整了迷你窗高度：锁定为手动模式并立刻落盘，后续切宽或重开不再被自动高度覆盖
            _autoHeight = false;
            _fitHeightPx = size.Height;
            SaveBounds();
        }
        else if (widthChanged && _autoHeight)
        {
            // Content reflows with the width; re-fit the compact height once the size settles.
            FitCompactHeight();
        }
    }

    private void ClampIntoWorkArea(double scale, RectInt32 area)
    {
        var size = AppWindow.Size;
        var position = AppWindow.Position;
        var clamped = MiniWindowBoundsPolicy.ClampIntoWorkArea(
            position.X, position.Y, size.Width, size.Height, scale,
            area.X, area.Y, area.Width, area.Height);
        if (clamped.WidthPx == size.Width && clamped.HeightPx == size.Height &&
            clamped.X == position.X && clamped.Y == position.Y) return;
        _resizing = true;
        try
        {
            AppWindow.MoveAndResize(new RectInt32(clamped.X, clamped.Y, clamped.WidthPx, clamped.HeightPx));
        }
        finally
        {
            _resizing = false;
        }
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_ready || _closed) return;
        if (args.DidPositionChange || args.DidSizeChange)
        {
            OnGeometryChanged();
        }
        if (args.DidVisibilityChange || args.DidPresenterChange)
        {
            var visible = sender.IsVisible && !IsMinimized;
            Services.SetWindowVisibility(this, visible);
            if (visible)
            {
                // Presenter/visibility transitions can drop the native topmost band; re-assert it once.
                _appliedTopmost = null;
                ApplyTopmost();
                if (_fitPending) FitCompactHeight();
            }
        }
    }

    private void SaveBounds()
    {
        if (_closed) return;
        // Minimized windows report the iconic off-screen rect (e.g. -32000) and can report a
        // collapsed size; persisting that would destroy the user's real placement on next start.
        if (!AppWindow.IsVisible || IsMinimized) return;
        var size = AppWindow.Size;
        var scale = Scale;
        if (size.Width <= 0 || size.Height <= 0 || scale <= 0) return;
        var state = Services.LocalState.Current;
        state.MiniWindowX = AppWindow.Position.X;
        state.MiniWindowY = AppWindow.Position.Y;
        state.MiniWindowWidth = (int)Math.Round(size.Width / scale);
        state.MiniWindowHeight = (int)Math.Round(size.Height / scale);
        state.MiniWindowHeightManual = !_autoHeight;
        Services.LocalState.SaveDeferred(500);
    }

    private void ApplyTopmost(bool force = false)
    {
        var pinned = Services.LocalState.Current.MiniWindowAlwaysOnTop;
        // Re-asserting the z-order band on every activation reorders the window for no reason;
        // only touch native state when the request actually changes.
        if (force || _appliedTopmost != pinned)
        {
            _appliedTopmost = pinned;
            NativeShellHelper.SetAlwaysOnTop(this, pinned);
        }
        PinButton.IsChecked = pinned;
        PinIcon.Glyph = pinned ? "\uE77A" : "\uE718";
        Motion.SetIconState(PinIcon, pinned ? "pinned" : "unpinned");
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(PinButton, Services.Loc.T(pinned ? "取消窗口置顶" : "窗口置顶"));
    }

    private void UpdateTitleBarInset()
    {
        if (_closed) return;
        if (_chrome is not null)
        {
            TitleBar.Padding = new Thickness(12, 0, 0, 0);
            _chrome.RefreshHitRegions();
            return;
        }

        double rightInset = 98;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? Scale;
                if (scale > 0 && AppWindow.TitleBar.RightInset > 0)
                {
                    rightInset = Math.Max(88, Math.Ceiling(AppWindow.TitleBar.RightInset / scale) + 4);
                }
            }
        }
        catch
        {
        }
        var targetPadding = new Thickness(12, 0, rightInset, 0);
        if (TitleBar.Padding != targetPadding) TitleBar.Padding = targetPadding;
        _titleBarNativeRegions?.Refresh();
    }

    private void ApplyTheme(bool force = false)
    {
        if (_closed || _applyingTheme) return;
        var state = Services.LocalState.Current;
#if PERFORMANCE_PROBE
        var backdropStyle = state.BackdropStyle;
#else
        var backdropStyle = Core.Models.BackdropStyleLogic.NormalizeVisibleStyle(state.BackdropStyle);
#endif
        // The material pipeline re-creates resources and re-queries the shell, so an unchanged
        // request (every activation, every show) must stay a no-op.
        var key = $"{state.Theme}|{state.UsePureBlackDarkMode}|{state.AccentColor}|{backdropStyle}|" +
                  $"{state.UnifiedBackdropSurface}|{RootGrid.ActualTheme}|{GlassEnvironment.HighContrast}";
        if (!force && string.Equals(_appliedThemeKey, key, StringComparison.Ordinal)) return;
        _applyingTheme = true;
        try
        {
            NativeShellHelper.ApplyThemeAndTitleBarColors(
                this,
                state.Theme,
                state.UsePureBlackDarkMode,
                state.AccentColor,
                backdropStyle,
                enableBackdrop: true);
            ApplyTopmost();
            _appliedThemeKey = key;
        }
        catch { _appliedThemeKey = null; throw; }
        finally { _applyingTheme = false; }
    }

    private void ThemeChanged(object? sender, (string Theme, bool PureBlackDarkMode) args)
    {
        if (_closed) return;
        if (DispatcherQueue.HasThreadAccess) ApplyTheme(force: true);
        else DispatcherQueue.TryEnqueue(() => ApplyTheme(force: true));
    }

    private void LanguageChanged(object? sender, string language)
    {
        if (_closed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => LanguageChanged(sender, language));
            return;
        }
        Localized.RefreshTree(RootGrid);
        ApplyTopmost();
        // Localized text can rewrap the panel; keep the compact height fitted while it is auto-managed.
        if (_fitted && _autoHeight) FitCompactHeight();
    }

    private void Settings_Click(object sender, RoutedEventArgs args) => Services.ShowMainMiniSettings();
    private void MainWindow_Click(object sender, RoutedEventArgs args) => Services.ShowMainWindow();
    private void Pin_Click(object sender, RoutedEventArgs args)
    {
        Services.LocalState.Current.MiniWindowAlwaysOnTop = !Services.LocalState.Current.MiniWindowAlwaysOnTop;
        Services.LocalState.SaveDeferred();
        ApplyTopmost();
    }
    private void Minimize_Click(object sender, RoutedEventArgs args) { if (_chrome is not null) _chrome.Minimize(); else (AppWindow.Presenter as OverlappedPresenter)?.Minimize(); }
    private void Close_Click(object sender, RoutedEventArgs args) => Close();

    private void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_closed || args.WindowActivationState == WindowActivationState.Deactivated) return;
        var visible = AppWindow.IsVisible && !IsMinimized;
        if (visible) Services.SetWindowVisibility(this, true);
        ApplyTheme();
        Motion.RefreshSystemPreference("mini-activated");
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        SaveBounds();
        Services.LocalState.Flush();
        _closed = true;
        CancelPendingResize();
        Closed -= WindowClosed;
        Activated -= Window_Activated;
        RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
        RootGrid.SizeChanged -= RootGrid_SizeChanged;
        RootGrid.Loaded -= RootGrid_Loaded;
        _geometryTimer.Stop();
        _geometryTimer.Tick -= OnGeometryTimerTick;
        _moveSession.Dispose();
        _titleBarNativeRegions?.Dispose();
        _titleBarNativeRegions = null;
        _chrome?.Dispose();
        Panel.Detach();
        AppWindow.Changed -= WindowChanged;
        Services.MainVm.ThemeAppearanceChanged -= ThemeChanged;
        Services.Loc.LanguageChanged -= LanguageChanged;
        Services.RemoveWindowVisibility(this);
    }
}
