using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using VirtualKey = Windows.System.VirtualKey;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView
{
    [DllImport("OmniGraphics.dll")] static extern nint OmniCreateVideo(nint mpv, int w, int h);
    [DllImport("OmniGraphics.dll")] static extern int OmniBindVideo(nint host, nint panel);
    [DllImport("OmniGraphics.dll")] static extern void OmniResizeVideo(nint host, int w, int h);
    [DllImport("OmniGraphics.dll")] static extern void OmniDestroyVideo(nint host);
    nint videoHost;
    SwapChainPanel? surface;
    DispatcherQueueTimer? idle, hudTimer;
    AppWindowPresenter? previous;
    Action? restore;
    SemanticFullscreenIcon? fullIcon;
    static void Identify(FrameworkElement element, string id) => AutomationProperties.SetAutomationId(element, id);

    int Bind(nint host)
    {
        var ptr = WinRT.MarshalInspectable<SwapChainPanel>.FromManaged(surface!);
        try { return OmniBindVideo(host, ptr); }
        finally { Marshal.Release(ptr); }
    }
    (int w, int h) Dimensions()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        return ((int)Math.Clamp(ActualWidth * scale, 2, 8192), (int)Math.Clamp(ActualHeight * scale, 2, 8192));
    }
    void ResizeVideo()
    {
        if (disposed || videoHost == 0) return;
        var (w, h) = Dimensions();
        OmniResizeVideo(videoHost, w, h);
    }
    async void StartVideo()
    {
        try
        {
            var (w, h) = Dimensions();
            var init = Task.Run(() => OmniCreateVideo(engine.Handle, w, h));
            // Only the event worker joins rendering. Closing during initialization is safe.
            engine.ReleaseRenderer = () =>
            {
                if (init.IsFaulted) return;
                var host = init.GetAwaiter().GetResult();
                if (host != 0) OmniDestroyVideo(host);
            };
            var result = await init;
            if (disposed) return;
            if (result == 0 || Bind(result) == 0) throw new InvalidOperationException("SwapChainPanel");
            videoHost = result;
            ResizeVideo();
            Load(index);
            Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("Playback.Video", ex);
            if (!disposed) { Close(); services.MainVm.Notify(services.Loc.T("播放失败"), InfoBarSeverity.Error); }
        }
    }
    void SetTracks(List<(string Kind, string Id, string Name)> entries)
    {
        tracks.Items.Clear();
        Menu(tracks, "CC · —", () => engine.Command("set", "sid", "no"));
        foreach (var (kind, id, name) in entries)
        {
            if (kind is not ("audio" or "sub")) continue;
            bool sub = kind == "sub";
            Menu(tracks, $"{(sub ? "CC" : "♫")} · {id}  {name}", () => engine.Command("set", sub ? "sid" : "aid", id));
        }
    }
    void Fullscreen()
    {
        var window = popup ?? services.MainWindow;
        if (window == null) return;
        if (previous == null)
        {
            previous = window.AppWindow.Presenter;
            if (popup == null) restore = services.MainWindow?.HideCinemaChrome();
            window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        else
        {
            window.AppWindow.SetPresenter(previous);
            previous = null;
            restore?.Invoke(); restore = null;
        }
        fullIcon!.IsFullscreen = previous != null;
        if (!disposed) Focus(FocusState.Programmatic);
    }
    void BuildVideo(StackPanel top, Button toggle, Button prev, Button next, Button options, Slider volume, Button repeat)
    {
        IsTabStop = true;
        root.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        surface = new SwapChainPanel();
        root.Children.Add(surface);
        surface.SizeChanged += (_, _) => ResizeVideo();
        surface.CompositionScaleChanged += (_, _) => ResizeVideo();
        surface.DoubleTapped += (_, _) => Fullscreen();
        surface.Tapped += (_, _) => Focus(FocusState.Pointer);
        title.MaxWidth = 320; title.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Insert(0, title);
        top.Background = Glass(); top.CornerRadius = new CornerRadius(12); top.Padding = new Thickness(10, 4, 4, 4);
        fullIcon = new SemanticFullscreenIcon();
        var full = Btn(fullIcon, Fullscreen); Identify(full, "MediaFullscreen");
        bool fill = false;
        var fit = Btn(new SemanticZoomIcon(), () => { fill = !fill; engine.Set("panscan", fill ? 1 : 0); });
        var captions = Btn(new SemanticMoreIcon(), () => { }); captions.Flyout = tracks;
        engine.Tracks += SetTracks;
        options.CornerRadius = new CornerRadius(16);
        var sound = Btn(new SemanticVolumeIcon(), () => { });
        sound.Flyout = new Flyout { Content = volume };
        sound.PointerEntered += (_, _) => sound.Flyout.ShowAt(sound);
        var actions = new Grid();
        var left = Row(toggle, prev, next, clock); left.HorizontalAlignment = HorizontalAlignment.Left;
        var right = Row(options, sound, captions, repeat, fit, full); right.HorizontalAlignment = HorizontalAlignment.Right;
        actions.Children.Add(left); actions.Children.Add(right);
        actions.SizeChanged += (_, e) => clock.Visibility = e.NewSize.Width < 530 ? Visibility.Collapsed : Visibility.Visible;
        var content = new StackPanel();
        content.Children.Add(seek); content.Children.Add(actions);
        var island = new Border
        {
            Background = Glass(),
            MaxWidth = 640,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 0, 12, 8),
            Margin = new Thickness(12, 0, 12, 16),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = content
        };
        root.Children.Add(island);
        var preview = new TextBlock { FontFamily = clock.FontFamily };
        var bubble = new Border
        {
            Child = preview,
            Background = Glass(),
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(14),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 100),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        root.Children.Add(bubble);
        void TrackHeight(double height)
        {
            if (VisualTreeHelper.GetChildrenCount(seek) > 0 && VisualTreeHelper.GetChild(seek, 0) is FrameworkElement template)
                foreach (var name in new[] { "HorizontalTrackRect", "HorizontalDecreaseRect" })
                    if (template.FindName(name) is FrameworkElement line) line.Height = height;
        }
        seek.Loaded += (_, _) => TrackHeight(3);
        seek.PointerEntered += (_, _) => { TrackHeight(6); Motion.SetVisible(bubble, true); };
        seek.PointerExited += (_, _) => { TrackHeight(3); Motion.SetVisible(bubble, false); };
        seek.PointerMoved += (_, e) =>
        {
            preview.Text = Time(duration * Math.Clamp(e.GetCurrentPoint(seek).Position.X / Math.Max(1, seek.ActualWidth), 0, 1));
            bubble.Margin = new Thickness(Math.Clamp(e.GetCurrentPoint(root).Position.X - 32, 0, Math.Max(0, ActualWidth - 72)), 0, 0, 100);
        };
        bool hover = false, visible = true;
        idle = DispatcherQueue.CreateTimer(); idle.Interval = TimeSpan.FromSeconds(2.2); idle.IsRepeating = false;
        void Show(bool value)
        {
            if (disposed) return;
            if (value) { idle.Stop(); idle.Start(); }
            if (value == visible) return;
            visible = value;
            Motion.SetVisible(island, value, MotionProfile.Transient, 8);
            Motion.SetVisible(top, value, MotionProfile.Transient, -4);
        }
        idle.Tick += (_, _) => { if (!hover) Show(false); };
        foreach (var area in new FrameworkElement[] { top, island })
        {
            area.PointerEntered += (_, _) => { hover = true; Show(true); };
            area.PointerExited += (_, _) => { hover = false; Show(true); };
        }
        root.PointerMoved += (_, _) => Show(true);
        idle.Start();
        var label = new TextBlock { FontFamily = clock.FontFamily };
        var hud = new Border
        {
            Child = label,
            Background = Glass(),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16, 8, 16, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 62, 0, 0),
            Visibility = Visibility.Collapsed
        };
        root.Children.Add(hud);
        hudTimer = DispatcherQueue.CreateTimer(); hudTimer.Interval = TimeSpan.FromSeconds(1); hudTimer.IsRepeating = false;
        hudTimer.Tick += (_, _) => Motion.SetVisible(hud, false);
        PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case VirtualKey.Escape: if (previous != null) Fullscreen(); else Close(); e.Handled = true; return;
                case VirtualKey.F: Fullscreen(); break;
                case VirtualKey.Space: Toggle(); label.Text = paused ? "▶" : "Ⅱ"; break;
                case VirtualKey.Left:
                case VirtualKey.Right:
                    var target = Math.Clamp(position + (e.Key == VirtualKey.Left ? -5 : 5), 0, duration);
                    engine.Set("time-pos", target); label.Text = Time(target); break;
                case VirtualKey.Up:
                case VirtualKey.Down:
                    volume.Value = Math.Clamp(volume.Value + (e.Key == VirtualKey.Up ? 5 : -5), 0, 150);
                    label.Text = $"{volume.Value:0}%"; break;
                default: return;
            }
            e.Handled = true; Show(true);
            if (e.Key == VirtualKey.F) return;
            Motion.SetVisible(hud, true); hudTimer.Stop(); hudTimer.Start();
        };
        AcrylicBrush Glass()
        {
            var brush = new AcrylicBrush { TintOpacity = .72 };
            void Update(FrameworkElement sender, object args)
            {
                brush.TintColor = brush.FallbackColor = ActualTheme == ElementTheme.Light ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            }
            ActualThemeChanged += Update;
            Update(this, EventArgs.Empty);
            return brush;
        }
    }
}
internal sealed class SemanticVolumeIcon : SemanticIconBase
{
    protected override void OnSettleImmediate() { }
    public SemanticVolumeIcon()
    {
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2, 6), (5, 6), (9, 3), (9, 13), (5, 10), (2, 10))), strokeThickness: 1.4));
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (12, 5), (13.5, 8), (12, 11))), strokeThickness: 1.4));
    }
}
