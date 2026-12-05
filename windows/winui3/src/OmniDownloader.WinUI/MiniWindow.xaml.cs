using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;

namespace OmniDownloader.WinUI;

// A nonmodal auxiliary top-level HWND. It shares the application's existing
// MiniVm and services; it never initializes a backend, SSE or clipboard watcher.
public sealed partial class MiniWindow : Window
{
    private bool _closed, _ready, _resizing;
    private CancellationTokenSource? _resize;
    private int _resizeVersion;
    private bool _applyingTheme;
    private readonly BorderlessWindowChromeHelper? _chrome;
    private readonly WindowMoveSession _moveSession;
    private AppServices Services => AppServices.Current;

    public MiniWindow()
    {
        InitializeComponent();
        _chrome = NativeShellHelper.ConfigureWindowChrome(this, TitleBar, 420, 310, ResizeLayer);
        _chrome?.ConfigureBoundsLimits(340, 250, allowMaximize: false);
        if (_chrome is not null) _chrome.UseNativeMove = true;
        _moveSession = new WindowMoveSession(this, SaveBounds);
        if (_chrome is not null) { CaptionButtons.Visibility = Visibility.Visible; TitleBar.Padding = new Thickness(12, 0, 0, 0); }
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsMaximizable = false;
        var logo = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
        if (File.Exists(logo)) AppIcon.Source = new BitmapImage(new Uri(logo));
        ApplyTheme();
        RestoreBounds();
        ApplyTopmost();
        Services.MainVm.ThemeAppearanceChanged += ThemeChanged;
        Services.Loc.LanguageChanged += LanguageChanged;
        Motion.Initialize(DispatcherQueue);
        Activated += Window_Activated;
        RootGrid.ActualThemeChanged += (_, _) => { if (_ready && !NativeShellHelper.IsApplyingThemeRefresh) ApplyTheme(); };
        RootGrid.SizeChanged += (_, _) => UpdateTitleBarInset();
        RootGrid.Loaded += (_, _) => { UpdateTitleBarInset(); Localized.RefreshTree(RootGrid); GlassReadability.Refresh(RootGrid); ResizeForParameters(false); };
        Panel.ParametersExpansionChanged += (_, _) => ResizeForParameters(true);
        AppWindow.Changed += WindowChanged;
        Closed += WindowClosed;
        _ready = true;
    }

    public void RestoreOrActivate()
    {
        if (_closed) return;
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        AppWindow.Show(); Activate(); ApplyTopmost();
        Services.SetWindowVisibility(this, true);
    }

    private double Scale => NativeShellHelper.WindowScale(this);
    private RectInt32 WorkArea => DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;

    private void RestoreBounds()
    {
        var state = Services.LocalState.Current;
        if (state.MiniWindowX is { } x && state.MiniWindowY is { } y)
        {
            var work = DisplayArea.GetFromPoint(new PointInt32(x, y), DisplayAreaFallback.Nearest).WorkArea;
            AppWindow.Move(new PointInt32(Math.Clamp(x, work.X, work.X + Math.Max(0, work.Width - 300)), Math.Clamp(y, work.Y, work.Y + Math.Max(0, work.Height - 250))));
        }
        var area = WorkArea;
        var height = state.MiniParametersExpanded ? state.MiniExpandedHeight : state.MiniCollapsedHeight;
        var widthPx = Math.Min((int)(Math.Clamp(state.MiniWindowWidth, 340, 760) * Scale), area.Width);
        var heightPx = Math.Min((int)(Math.Clamp(height, 280, 1080) * Scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(Math.Clamp(AppWindow.Position.X, area.X, area.X + area.Width - widthPx), Math.Clamp(AppWindow.Position.Y, area.Y, area.Y + area.Height - heightPx), widthPx, heightPx));
    }

    private async void ResizeForParameters(bool animate)
    {
        if (_closed) return;
        _resize?.Cancel(); _resize?.Dispose();
        var cancel = _resize = new CancellationTokenSource(); var version = ++_resizeVersion;
        var state = Services.LocalState.Current;
        var contentHeight = Panel.ContentHeight(AppWindow.Size.Width / Scale) + 42;
        var target = (int)Math.Ceiling(Math.Max(250, contentHeight) * Scale);
        var area = WorkArea; target = Math.Min(target, area.Height);
        _resizing = true;
        if (AppWindow.Position.Y + target > area.Y + area.Height) AppWindow.Move(new PointInt32(AppWindow.Position.X, area.Y + area.Height - target));
        var from = AppWindow.Size.Height; var width = AppWindow.Size.Width;
        try
        {
            await Motion.ResizeHeightAsync(this, width, from, target, animate, cancel.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (version == _resizeVersion)
            {
                _resizing = false;
                if (!_closed) { SaveBounds(); GlassReadability.ContentShown(Panel); }
            }
        }
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_ready || _closed) return;
        if (args.DidPositionChange || args.DidSizeChange) { if (!_resizing && !_moveSession.Active) SaveBounds(); }
        if (args.DidVisibilityChange || args.DidPresenterChange)
        {
            var visible = sender.IsVisible && (sender.Presenter is not OverlappedPresenter p || p.State != OverlappedPresenterState.Minimized);
            Services.SetWindowVisibility(this, visible);
            if (!visible) { _resize?.Cancel(); }
        }
    }

    private void SaveBounds()
    {
        var state = Services.LocalState.Current;
        state.MiniWindowX = AppWindow.Position.X; state.MiniWindowY = AppWindow.Position.Y;
        state.MiniWindowWidth = (int)Math.Round(AppWindow.Size.Width / Scale);
        state.MiniWindowHeight = (int)Math.Round(AppWindow.Size.Height / Scale);
        if (state.MiniParametersExpanded) state.MiniExpandedHeight = state.MiniWindowHeight;
        else state.MiniCollapsedHeight = state.MiniWindowHeight;
        Services.LocalState.SaveDeferred(500);
    }

    private void ApplyTopmost()
    {
        var pinned = Services.LocalState.Current.MiniWindowAlwaysOnTop;
        NativeShellHelper.SetAlwaysOnTop(this, pinned);
        PinIcon.Glyph = pinned ? "\uE77A" : "\uE718";
        Motion.SetIconState(PinIcon, pinned ? "pinned" : "unpinned");
        if (pinned)
        {
            if (RootGrid.Resources.ThemeDictionaries.TryGetValue(
                    RootGrid.ActualTheme == ElementTheme.Dark ? "Default" : "Light", out var td) &&
                td is ResourceDictionary dict &&
                dict.TryGetValue("OmniTagSurfaceBrush", out var bg) &&
                bg is Microsoft.UI.Xaml.Media.Brush bgBrush)
            {
                PinButton.Background = bgBrush;
            }
            if (Application.Current?.Resources is not null &&
                Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var fg) &&
                fg is Microsoft.UI.Xaml.Media.Brush fgBrush)
            {
                PinIcon.Foreground = fgBrush;
            }
        }
        else
        {
            PinButton.ClearValue(Microsoft.UI.Xaml.Controls.Button.BackgroundProperty);
            PinIcon.ClearValue(Microsoft.UI.Xaml.Controls.FontIcon.ForegroundProperty);
        }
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

        double rightInset = 104;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? Scale;
                if (scale > 0 && AppWindow.TitleBar.RightInset > 0)
                {
                    rightInset = Math.Max(96, Math.Ceiling(AppWindow.TitleBar.RightInset / scale) + 6);
                }
            }
        }
        catch
        {
        }
        TitleBar.Padding = new Thickness(12, 0, rightInset, 0);
    }

    private void ApplyTheme()
    {
        if (_closed || _applyingTheme) return;
        _applyingTheme = true;
#if PERFORMANCE_PROBE
        var backdropStyle = Services.LocalState.Current.BackdropStyle;
#else
        var backdropStyle = Core.Models.BackdropStyleLogic.NormalizeVisibleStyle(Services.LocalState.Current.BackdropStyle);
#endif
        try
        {
            NativeShellHelper.ApplyThemeAndTitleBarColors(this, Services.LocalState.Current.Theme, Services.LocalState.Current.UsePureBlackDarkMode, Services.LocalState.Current.AccentColor, backdropStyle, enableBackdrop: true);
            ApplyTopmost();
        }
        finally { _applyingTheme = false; }
    }
    private void ThemeChanged(object? sender, (string Theme, bool PureBlackDarkMode) args) { if (!_closed) ApplyTheme(); }
    private void LanguageChanged(object? sender, string language) { if (!_closed) { Localized.RefreshTree(RootGrid); ApplyTopmost(); } }
    private void Pin_Click(object sender, RoutedEventArgs args) { Services.LocalState.Current.MiniWindowAlwaysOnTop = !Services.LocalState.Current.MiniWindowAlwaysOnTop; Services.LocalState.SaveDeferred(); ApplyTopmost(); }
    private void Minimize_Click(object sender, RoutedEventArgs args) { if (_chrome is not null) _chrome.Minimize(); else (AppWindow.Presenter as OverlappedPresenter)?.Minimize(); }
    private void Close_Click(object sender, RoutedEventArgs args) => Close();
    private void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_closed || args.WindowActivationState == WindowActivationState.Deactivated) return;
        var visible = AppWindow.IsVisible && (AppWindow.Presenter is not OverlappedPresenter p || p.State != OverlappedPresenterState.Minimized);
        if (visible) Services.SetWindowVisibility(this, true);
        Motion.RefreshSystemPreference("mini-activated");
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        Closed -= WindowClosed;
        Activated -= Window_Activated;
        _moveSession.Dispose();
        _closed = true; _resize?.Cancel(); _resize?.Dispose();
        Panel.Detach();
        AppWindow.Changed -= WindowChanged;
        Services.MainVm.ThemeAppearanceChanged -= ThemeChanged; Services.Loc.LanguageChanged -= LanguageChanged;
        Services.RemoveWindowVisibility(this);
    }
}
