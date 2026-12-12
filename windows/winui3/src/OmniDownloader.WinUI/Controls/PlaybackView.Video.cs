using Microsoft.UI.Xaml.Hosting;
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
    private MpvEngine.VideoInfo? videoInfo;
    private readonly TextBlock infoText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private bool showingInfo;

    void MetadataChanged(MpvEngine.VideoInfo info)
    {
        if (disposed) return;
        videoInfo = info;
        UpdateDetails();
    }

    void VideoLanguageChanged(object? sender, string language) => UpdateDetails();

    void UpdateDetails()
    {
        if (!showingInfo || disposed) return;
        var item = items[index];
        var m = videoInfo;
        static double Number(string? text) => double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0 ? value : 0;
        static string Known(string? text) => string.IsNullOrWhiteSpace(text) ? "—" : text;
        string Line(string key, string? value) => $"{services.Loc.T(key)}   {Known(value)}";
        var seconds = Number(m?.Duration);
        var bytes = Number(m?.Bytes);
        var fps = Number(m?.Fps);
        var rate = Number(m?.Bitrate);
        if (rate == 0 && seconds > 0) rate = bytes * 8 / seconds;
        infoText.Text = string.Join("\n",
            Line("分辨率", m is { Width.Length: > 0, Height.Length: > 0 } ? $"{m.Width} × {m.Height}" : null),
            Line("帧率", fps > 0 ? $"{fps:0.##} fps" : null),
            Line("视频编码", m?.Video), Line("音频编码", m?.Audio),
            Line("码率", rate > 0 ? $"{rate / 1000:N0} kb/s" : null),
            Line("时长", seconds > 0 ? Time(seconds) : null),
            Line("文件大小", bytes > 0 ? $"{bytes / 1048576:N2} MiB" : item.FileSizeText));
    }

    static Border Plate(UIElement child, string style = "MediaGlassPlate") =>
        new() { Style = (Style)Application.Current.Resources[style], Child = child };

    static Border VideoButton(Microsoft.UI.Xaml.Controls.Primitives.ButtonBase button, string id, string key)
    {
        Identify(button, id);
        Localized.SetToolTip(button, key);
        Localized.SetName(button, key);
        button.Width = button.Height = 38;
        button.MinWidth = 0;
        button.Padding = new Thickness(2);
        button.CornerRadius = new CornerRadius(10);
        return Plate(button);
    }

    void BuildVideo(Button close, Button toggle, Slider volume)
    {
        IsTabStop = true;
        root.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        surface = new SwapChainPanel();
        root.Children.Add(surface);
        surface.SizeChanged += (_, _) => ResizeVideo();
        surface.CompositionScaleChanged += (_, _) => ResizeVideo();
        surface.DoubleTapped += (_, _) => Fullscreen();
        surface.Tapped += (_, _) => Focus(FocusState.Pointer);
        surface.ContextFlyout = tracks;
        engine.Tracks += SetTracks;
        engine.Metadata += MetadataChanged;
        services.Loc.LanguageChanged += VideoLanguageChanged;

        fullIcon = new SemanticFullscreenIcon();
        var top = Row(VideoButton(Btn(fullIcon, Fullscreen), "MediaFullscreen", "切换全屏"),
            VideoButton(close, "MediaClose", "关闭"));
        top.HorizontalAlignment = HorizontalAlignment.Right;
        top.VerticalAlignment = VerticalAlignment.Top;
        top.Margin = new Thickness(16);
        root.Children.Add(top);

        var lines = new StackPanel { Spacing = 6 };
        lines.Children.Add(title);
        lines.Children.Add(infoText);
        var details = Plate(lines, "MediaDetailsPlate");
        details.Visibility = Visibility.Collapsed;
        Identify(details, "MediaDetailsHud");
        root.Children.Add(details);
        var info = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = new SemanticDetailsIcon() };
        info.Click += (_, _) =>
        {
            showingInfo = info.IsChecked == true;
            if (showingInfo) { UpdateDetails(); engine.RequestMetadata(); }
            Motion.SetVisible(details, showingInfo, MotionProfile.Transient, -4);
        };

        var sound = Btn(new SemanticVolumeIcon(), () => { });
        Identify(volume, "MediaVolumeSlider");
        Localized.SetName(volume, "音量");
        var volumeFlyout = new Flyout { Content = volume };
        NativeShellHelper.ConfigureFlyout(volumeFlyout);
        sound.Flyout = volumeFlyout;
        var speed = Btn("1×", () => { });
        speed.FontSize = 12;
        var rates = new MenuFlyout();
        NativeShellHelper.ConfigureFlyout(rates);
        foreach (var rate in new[] { .5, .75, 1, 1.25, 1.5, 2 })
        {
            var option = new ToggleMenuFlyoutItem { Text = $"{rate:0.##}×", IsChecked = rate == 1 };
            option.Click += (_, _) =>
            {
                foreach (var candidate in rates.Items.OfType<ToggleMenuFlyoutItem>())
                    candidate.IsChecked = candidate == option;
                engine.Set("speed", rate);
                speed.Content = option.Text;
                speed.FontWeight = rate == 1 ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.Bold;
            };
            rates.Items.Add(option);
        }
        speed.Flyout = rates;
        var buttons = Row(VideoButton(sound, "MediaVolume", "音量"),
            VideoButton(info, "MediaDetails", "显示视频详细信息"),
            VideoButton(speed, "MediaSpeed", "播放速度"),
            VideoButton(toggle, "MediaToggle", "播放/暂停"));
        var bottom = new Grid { ColumnSpacing = 12, Margin = new Thickness(16), VerticalAlignment = VerticalAlignment.Bottom };
        bottom.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        bottom.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        seek.VerticalAlignment = VerticalAlignment.Center;
        Identify(seek, "MediaSeek");
        Localized.SetName(seek, "播放进度");
        var clockPlate = Plate(clock);
        clockPlate.Padding = new Thickness(8, 3, 8, 3);
        clockPlate.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(clockPlate, 1);
        Grid.SetColumn(buttons, 2);
        bottom.Children.Add(seek);
        bottom.Children.Add(clockPlate);
        bottom.Children.Add(buttons);
        bottom.SizeChanged += (_, e) => clockPlate.Visibility = e.NewSize.Width < 455 ? Visibility.Collapsed : Visibility.Visible;
        root.Children.Add(bottom);

        var preview = new TextBlock { FontFamily = clock.FontFamily };
        var bubble = Plate(preview);
        bubble.Padding = new Thickness(10, 4, 10, 4);
        bubble.HorizontalAlignment = HorizontalAlignment.Left;
        bubble.VerticalAlignment = VerticalAlignment.Bottom;
        bubble.Margin = new Thickness(0, 0, 0, 64);
        bubble.IsHitTestVisible = false;
        bubble.Visibility = Visibility.Collapsed;
        root.Children.Add(bubble);
        ElementCompositionPreview.SetIsTranslationEnabled(bubble, true);
        var rail = new List<FrameworkElement>();
        seek.Loaded += (_, _) =>
        {
            rail.Clear();
            if (VisualTreeHelper.GetChildrenCount(seek) == 0 ||
                VisualTreeHelper.GetChild(seek, 0) is not FrameworkElement template) return;
            foreach (var name in new[] { "HorizontalTrackRect", "HorizontalDecreaseRect" })
                if (template.FindName(name) is FrameworkElement line)
                {
                    line.Height = 3;
                    rail.Add(line);
                }
        };
        void HoverTrack(bool over)
        {
            Motion.SetVisible(bubble, over);
            foreach (var line in rail)
            {
                var visual = ElementCompositionPreview.GetElementVisual(line);
                visual.CenterPoint = new(0, 1.5f, 0);
                var scale = new System.Numerics.Vector3(1, over ? 2 : 1, 1);
                if (!Motion.Enabled) { visual.Scale = scale; continue; }
                using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                animation.InsertKeyFrame(1, scale);
                animation.Duration = TimeSpan.FromMilliseconds(125);
                visual.StartAnimation("Scale", animation);
            }
        }
        seek.PointerEntered += (_, _) => HoverTrack(true);
        seek.PointerExited += (_, _) => HoverTrack(false);
        seek.PointerMoved += (_, e) =>
        {
            preview.Text = Time(duration * Math.Clamp(e.GetCurrentPoint(seek).Position.X / Math.Max(1, seek.ActualWidth), 0, 1));
            var x = Math.Clamp(e.GetCurrentPoint(root).Position.X - 32, 0, Math.Max(0, ActualWidth - 80));
            ElementCompositionPreview.GetElementVisual(bubble).Properties.InsertVector3("Translation", new((float)x, 0, 0));
        };

        bool hover = false, visible = true, menuOpen = false;
        idle = DispatcherQueue.CreateTimer();
        idle.Interval = TimeSpan.FromSeconds(2.2);
        idle.IsRepeating = false;
        void Show(bool value)
        {
            if (disposed || idle is null) return;
            if (value) { idle.Stop(); idle.Start(); }
            if (value == visible) return;
            if (!value && XamlRoot is not null &&
                Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is Control focused &&
                focused != this && focused.FocusState == FocusState.Keyboard) return;
            visible = value;
            Motion.SetVisible(bottom, value, MotionProfile.Transient, 4);
            Motion.SetVisible(top, value, MotionProfile.Transient, -4);
        }
        idle.Tick += (_, _) => { if (!hover && !menuOpen) Show(false); };
        foreach (var area in new FrameworkElement[] { top, bottom })
        {
            area.PointerEntered += (_, _) => { hover = true; Show(true); };
            area.PointerExited += (_, _) => { hover = false; Show(true); };
        }
        foreach (var menu in new Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase[] { volumeFlyout, rates, tracks })
        {
            menu.Opened += (_, _) => menuOpen = true;
            menu.Closed += (_, _) => { menuOpen = false; Show(true); };
        }
        root.PointerWheelChanged += (_, e) =>
        {
            var delta = e.GetCurrentPoint(root).Properties.MouseWheelDelta;
            volume.Value = Math.Clamp(volume.Value + Math.Sign(delta) * 5, 0, 150);
            e.Handled = true;
            Show(true);
        };
        root.AddHandler(PointerMovedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Show(true)), true);
        idle.Start();
        var label = new TextBlock { FontFamily = clock.FontFamily };
        var hud = Plate(label);
        hud.Padding = new Thickness(16, 8, 16, 8);
        hud.HorizontalAlignment = HorizontalAlignment.Center;
        hud.VerticalAlignment = VerticalAlignment.Top;
        hud.Margin = new Thickness(0, 62, 0, 0);
        hud.IsHitTestVisible = false;
        hud.Visibility = Visibility.Collapsed;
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
    }
}

public sealed class SemanticDetailsIcon : SemanticIconBase
{
    protected override void OnSettleImmediate() { }
    public SemanticDetailsIcon()
    {
        var circle = Enumerable.Range(0, 32).Select(i =>
            (8 + 6.3 * Math.Cos(i * Math.PI / 16), 8 + 6.3 * Math.Sin(i * Math.PI / 16))).ToArray();
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false, circle),
            MakePolyline(false, false, (8, 7.3), (8, 11.3)),
            MakePolyline(false, false, (8, 4.7), (8, 5.0))), strokeThickness: 1.35));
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
