using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView
{
    [DllImport("OmniGraphics.dll")] static extern nint OmniCreateVideo(nint mpv, int w, int h);
    [DllImport("OmniGraphics.dll")] static extern int OmniBindVideo(nint host, nint panel);
    [DllImport("OmniGraphics.dll")] static extern void OmniResizeVideo(nint host, int w, int h, float scaleX, float scaleY);
    [DllImport("OmniGraphics.dll")] static extern void OmniDestroyVideo(nint host);

    nint videoHost;
    SwapChainPanel? surface;
    Grid? videoStageLayer;
    Image? videoPosterImage;
    bool hasFirstVideoFrame;
    int _videoPosterRequestedGen = -1;
    DispatcherQueueTimer? idle, hudTimer;
    AppWindowPresenter? previous;
    Action? restore;
    SemanticFullscreenIcon? fullIcon;
    SemanticVolumeIcon? videoVolumeIcon;
    MpvEngine.VideoInfo? videoInfo;
    readonly TextBlock infoText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromArgb(230, 240, 243, 248)) };
    bool showingInfo;

    int Bind(nint host)
    {
        var ptr = WinRT.MarshalInspectable<SwapChainPanel>.FromManaged(surface!);
        try { return OmniBindVideo(host, ptr); }
        finally { Marshal.Release(ptr); }
    }

    (int w, int h, float sx, float sy) Dimensions()
    {
        var dipW = surface is { ActualWidth: > 0 } ? surface.ActualWidth : ActualWidth;
        var dipH = surface is { ActualHeight: > 0 } ? surface.ActualHeight : ActualHeight;
        var fallback = (float)(XamlRoot?.RasterizationScale ?? 1.0);
        var sx = surface is { CompositionScaleX: > 0 } ? surface.CompositionScaleX : fallback;
        var sy = surface is { CompositionScaleY: > 0 } ? surface.CompositionScaleY : fallback;
        return (
            (int)Math.Clamp(Math.Round(dipW * sx), 2, 8192),
            (int)Math.Clamp(Math.Round(dipH * sy), 2, 8192),
            sx,
            sy);
    }

    internal void ResizeVideo()
    {
        if (disposed || videoHost == 0) return;
        var (w, h, sx, sy) = Dimensions();
        OmniResizeVideo(videoHost, w, h, sx, sy);
    }

    internal void RebindVideoAfterReparent()
    {
        if (disposed || audio || videoHost == 0 || surface is null) return;
        if (Bind(videoHost) != 0)
        {
            ResizeVideo();
        }
    }

    async void StartVideo()
    {
        try
        {
            var currentItem = index >= 0 && index < items.Count ? items[index] : null;
            if (currentItem is not null && !hasFirstVideoFrame && _videoPosterRequestedGen != loadGeneration &&
                !string.IsNullOrWhiteSpace(currentItem.LocalFilePath) && File.Exists(currentItem.LocalFilePath))
            {
                _videoPosterRequestedGen = loadGeneration;
                _ = TryUpgradeVideoFirstFramePosterAsync(currentItem.LocalFilePath!, loadGeneration);
            }
            var (w, h, sx, sy) = Dimensions();
            var mpvHandle = await engine.ReadyHandleAsync;
            if (disposed || mpvHandle == 0) return;
            var init = Task.Run(() => OmniCreateVideo(mpvHandle, w, h));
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
            DispatcherQueue.TryEnqueue(ResizeVideo);
            Load(index);
            if (!transitionDeferredPlayback) Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("Playback.Video", ex);
            if (!disposed) { Close(); services.MainVm.Notify(services.Loc.T("播放失败"), InfoBarSeverity.Error); }
        }
    }

    void RevealVideoSurfaceIfNeeded()
    {
        if (hasFirstVideoFrame || audio || surface is null) return;
        hasFirstVideoFrame = true;
        surface.Opacity = 1;
        if (videoPosterImage is not null) videoPosterImage.Visibility = Visibility.Collapsed;
    }

    async Task TryUpgradeVideoFirstFramePosterAsync(string path, int gen)
    {
        try
        {
            var bmp = await MediaWindowCoordinator.TryResolveVideoFirstFrameAsync(path);
            if (bmp is null || disposed || hasFirstVideoFrame || gen != loadGeneration || videoPosterImage is null) return;
            videoPosterImage.Source = bmp;
            videoPosterImage.Visibility = Visibility.Visible;
        }
        catch { }
    }

    void SetTracks(List<(string Kind, string Id, string Name)> entries)
    {
        if (!transitionDeferredPlayback && videoPosterImage?.Visibility != Visibility.Visible)
        {
            RevealVideoSurfaceIfNeeded();
        }
        tracks.Items.Clear();
        Menu(tracks, "CC · —", () => engine.Command("set", "sid", "no"));
        foreach (var (kind, id, name) in entries)
        {
            if (kind is not ("audio" or "sub")) continue;
            bool sub = kind == "sub";
            var clean = string.IsNullOrWhiteSpace(name) ? id : name.Trim();
            Menu(tracks, $"{(sub ? "CC" : "♫")} · {id}  {clean}", () => engine.Command("set", sub ? "sid" : "aid", id));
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
            restore?.Invoke();
            restore = null;
        }
        if (fullIcon is not null) fullIcon.IsFullscreen = previous != null;
        if (!disposed) Focus(FocusState.Programmatic);
    }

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
            Line("视频编码", m?.Video),
            Line("音频编码", m?.Audio),
            Line("码率", rate > 0 ? $"{rate / 1000:N0} kb/s" : null),
            Line("时长", seconds > 0 ? Time(seconds) : null),
            Line("文件大小", bytes > 0 ? $"{bytes / 1048576:N2} MiB" : item.FileSizeText));
    }

    static Border Plate(UIElement child, string style = "MediaGlassPlate") =>
        new() { Style = (Style)Application.Current.Resources[style], Child = child };

    void BuildVideo()
    {
        root.Background = null;
        var videoMediaLayer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(Colors.Black)
        };
        videoStageLayer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        videoPosterImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        surface = new SwapChainPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            UseLayoutRounding = false
        };
        videoStageLayer.Children.Add(videoPosterImage);
        videoStageLayer.Children.Add(surface);
        videoMediaLayer.Children.Add(videoStageLayer);
        root.Children.Add(videoMediaLayer);
        transitionMediaLayer = videoMediaLayer;

        var videoChromeLayer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        root.Children.Add(videoChromeLayer);
        transitionChromeElements.Clear();
        transitionChromeElements.Add(videoChromeLayer);

        surface.SizeChanged += (_, _) => ResizeVideo();
        surface.CompositionScaleChanged += (_, _) => ResizeVideo();
        surface.DoubleTapped += (_, _) => Fullscreen();
        surface.Tapped += (_, _) => Focus(FocusState.Pointer);
        surface.ContextFlyout = tracks;
        engine.Tracks += SetTracks;
        engine.Metadata += MetadataChanged;
        services.Loc.LanguageChanged += VideoLanguageChanged;

        // 右上角极简无框图标区（弹出独立窗 + 关闭），附极轻柔角落渐变暗角以保障亮背景视频上的图标可读性
        popoutBtn = OverlayBtn(new SemanticExportIcon { IconSize = 15 }, Popout, "MediaPopout", "弹出独立窗口");
        var topButtons = Row(4, popoutBtn, closeBtn);
        topButtons.HorizontalAlignment = HorizontalAlignment.Right;
        topButtons.VerticalAlignment = VerticalAlignment.Top;
        topButtons.Margin = new Thickness(14);
        var topScrimBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(1, 0),
            EndPoint = new Windows.Foundation.Point(0.15, 0.85)
        };
        topScrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(115, 0, 0, 0), Offset = 0.0 });
        topScrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(40, 0, 0, 0), Offset = 0.45 });
        topScrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 0.92 });
        var top = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = topScrimBrush,
            Padding = new Thickness(96, 0, 0, 56)
        };
        top.Children.Add(topButtons);
        videoChromeLayer.Children.Add(top);

        // 左上角媒体信息浮窗（仅按需显示，深色半透明极简卡片保证在黑底视频画布上清晰可读）
        var hudTitle = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = new SolidColorBrush(Colors.White) };
        hudTitle.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = title, Path = new PropertyPath(nameof(TextBlock.Text)) });
        var lines = new StackPanel { Spacing = 6 };
        lines.Children.Add(hudTitle);
        lines.Children.Add(infoText);
        var details = new Border
        {
            Child = lines,
            Background = new SolidColorBrush(Color.FromArgb(204, 16, 18, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(16, 16, 112, 12),
            MaxWidth = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        Identify(details, "MediaDetailsHud");
        videoChromeLayer.Children.Add(details);

        // 悬浮时间预览气泡
        var previewLabel = new TextBlock
        {
            FontFamily = clock.FontFamily,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Colors.White)
        };
        var bubble = new Border
        {
            Child = previewLabel,
            Background = new SolidColorBrush(Color.FromArgb(220, 20, 22, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 4, 9, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 74),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        videoChromeLayer.Children.Add(bubble);

        // 底部柔和线性渐变暗幕（Linear Scrim，无厚重矩形框）
        var scrimBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1)
        };
        scrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 0.0 });
        scrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(92, 0, 0, 0), Offset = 0.42 });
        scrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(216, 0, 0, 0), Offset = 1.0 });

        var bottomScrim = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = scrimBrush,
            Padding = new Thickness(16, 28, 16, 12)
        };

        var bottomStack = new StackPanel { Spacing = 4 };
        ConfigureHairlineSlider(
            seek,
            activeColor: Color.FromArgb(255, 96, 205, 255),
            trackColor: Color.FromArgb(68, 255, 255, 255),
            thumbColor: Colors.White,
            hoverBubble: bubble,
            hoverLabel: previewLabel,
            formatTime: ratio => Time(duration * ratio),
            rootFrame: root);
        seek.Margin = new Thickness(0, 0, 0, 2);
        bottomStack.Children.Add(seek);

        // 控件行：左主控时间音量 + 右辅助(详情/倍速/CC/全屏)
        var controlsRow = new Grid { ColumnSpacing = 8 };
        controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        toggleBtn.Style = (Style)Application.Current.Resources["OmniMediaOverlayButtonStyle"];
        toggleBtn.Width = toggleBtn.Height = 36;
        toggleBtn.MinWidth = toggleBtn.MinHeight = 36;
        toggleBtn.Padding = new Thickness(0);

        clock.Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255));
        clock.Text = "00:00 / 00:00";
        clock.Margin = new Thickness(4, 0, 4, 0);

        videoVolumeIcon = new SemanticVolumeIcon();
        volume.ValueChanged += (_, e) => { if (videoVolumeIcon is not null) videoVolumeIcon.IsMuted = e.NewValue <= 0.1; };
        var sound = OverlayBtn(videoVolumeIcon, () => { }, "MediaVolume", "音量");
        var volumeFlyout = new Flyout { Content = volume };
        NativeShellHelper.ConfigureFlyout(volumeFlyout);
        sound.Flyout = volumeFlyout;

        var leftControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (items.Count > 1)
        {
            leftControls.Children.Add(OverlayBtn(new SemanticSkipTrackIcon { IsNext = false, IconSize = 14 }, () => Step(-1), "MediaPrevious", "上一集"));
        }
        leftControls.Children.Add(toggleBtn);
        if (items.Count > 1)
        {
            leftControls.Children.Add(OverlayBtn(new SemanticSkipTrackIcon { IconSize = 14 }, () => Step(1), "MediaNext", "下一集"));
        }
        leftControls.Children.Add(clock);
        leftControls.Children.Add(sound);

        var infoBtn = OverlayToggle(new SemanticDetailsIcon { IconSize = 15 }, on =>
        {
            showingInfo = on;
            if (showingInfo) { UpdateDetails(); engine.RequestMetadata(); }
            Motion.SetVisible(details, showingInfo, MotionProfile.Transient, -4);
        }, "MediaDetails", "显示视频详细信息");

        var speedBtn = OverlayBtn(new TextBlock { Text = "1×", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium }, () => { }, "MediaSpeed", "播放速度");
        speedBtn.Width = double.NaN;
        speedBtn.MinWidth = 34;
        speedBtn.Padding = new Thickness(8, 0, 8, 0);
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
                if (speedBtn.Content is TextBlock tb)
                {
                    tb.Text = option.Text;
                    tb.FontWeight = rate == 1 ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Bold;
                }
            };
            rates.Items.Add(option);
        }
        speedBtn.Flyout = rates;

        var tracksBtn = OverlayBtn(new SemanticTracksIcon { IconSize = 16 }, () => { }, "MediaTracks", "音轨与字幕");
        tracksBtn.Flyout = tracks;

        fullIcon = new SemanticFullscreenIcon { IconSize = 15 };
        var fullscreenBtn = OverlayBtn(fullIcon, Fullscreen, "MediaFullscreen", "切换全屏");

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        rightControls.Children.Add(infoBtn);
        rightControls.Children.Add(speedBtn);
        rightControls.Children.Add(tracksBtn);
        rightControls.Children.Add(fullscreenBtn);
        Grid.SetColumn(rightControls, 1);

        controlsRow.Children.Add(leftControls);
        controlsRow.Children.Add(rightControls);
        bottomStack.Children.Add(controlsRow);
        bottomScrim.Child = bottomStack;
        bottomScrim.SizeChanged += (_, e) => clock.Visibility = e.NewSize.Width < 400 ? Visibility.Collapsed : Visibility.Visible;
        videoChromeLayer.Children.Add(bottomScrim);

        // 2.2s 无操作自动渐隐浮层，保留纯净观影画布
        bool hover = false, visible = true, menuOpen = false;
        idle = DispatcherQueue.CreateTimer();
        idle.Interval = TimeSpan.FromSeconds(2.2);
        idle.IsRepeating = false;
        void Show(bool value)
        {
            if (disposed || transitionClosing || idle is null) return;
            if (value) { idle.Stop(); idle.Start(); }
            if (value == visible) return;
            if (!value && XamlRoot is not null &&
                FocusManager.GetFocusedElement(XamlRoot) is Control focused &&
                focused != this && focused.FocusState == FocusState.Keyboard) return;
            visible = value;
            Motion.SetVisible(bottomScrim, value, MotionProfile.Transient, 4);
            Motion.SetVisible(top, value, MotionProfile.Transient, -4);
        }
        idle.Tick += (_, _) => { if (!hover && !menuOpen) Show(false); };
        foreach (var area in new FrameworkElement[] { top, bottomScrim })
        {
            area.PointerEntered += (_, _) => { hover = true; Show(true); };
            area.PointerExited += (_, _) => { hover = false; Show(true); };
        }
        foreach (var menu in new FlyoutBase[] { volumeFlyout, rates, tracks })
        {
            menu.Opened += (_, _) => menuOpen = true;
            menu.Closed += (_, _) => { menuOpen = false; Show(true); };
        }
        root.PointerWheelChanged += (_, e) =>
        {
            if (transitionClosing) return;
            var delta = e.GetCurrentPoint(root).Properties.MouseWheelDelta;
            volume.Value = Math.Clamp(volume.Value + Math.Sign(delta) * 5, 0, 150);
            e.Handled = true;
            Show(true);
        };
        root.AddHandler(PointerMovedEvent, new PointerEventHandler((_, _) => Show(true)), true);
        idle.Start();

        // 快捷键反馈浮标
        var label = new TextBlock { FontFamily = clock.FontFamily, Foreground = new SolidColorBrush(Colors.White) };
        var hud = new Border
        {
            Child = label,
            Background = new SolidColorBrush(Color.FromArgb(204, 16, 18, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16, 8, 16, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 56, 0, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        videoChromeLayer.Children.Add(hud);
        hudTimer = DispatcherQueue.CreateTimer();
        hudTimer.Interval = TimeSpan.FromSeconds(1);
        hudTimer.IsRepeating = false;
        hudTimer.Tick += (_, _) => Motion.SetVisible(hud, false);

        PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case VirtualKey.Escape:
                    if (previous != null) Fullscreen(); else Close();
                    e.Handled = true;
                    return;
                case VirtualKey.F:
                    Fullscreen();
                    e.Handled = true;
                    Show(true);
                    return;
                case VirtualKey.I:
                    infoBtn.IsChecked = !showingInfo;
                    showingInfo = infoBtn.IsChecked == true;
                    if (showingInfo) { UpdateDetails(); engine.RequestMetadata(); }
                    Motion.SetVisible(details, showingInfo, MotionProfile.Transient, -4);
                    e.Handled = true;
                    Show(true);
                    return;
                case VirtualKey.M:
                    ToggleMute();
                    label.Text = muted ? "🔇 0%" : $"🔊 {volume.Value:0}%";
                    break;
                case VirtualKey.Space:
                    Toggle();
                    label.Text = paused ? "▶" : "Ⅱ";
                    break;
                case VirtualKey.Left:
                case VirtualKey.Right:
                    var target = Math.Clamp(position + (e.Key == VirtualKey.Left ? -5 : 5), 0, duration);
                    engine.Set("time-pos", target);
                    label.Text = Time(target);
                    break;
                case VirtualKey.Up:
                case VirtualKey.Down:
                    volume.Value = Math.Clamp(volume.Value + (e.Key == VirtualKey.Up ? 5 : -5), 0, 150);
                    label.Text = $"{volume.Value:0}%";
                    break;
                default:
                    return;
            }
            e.Handled = true;
            Show(true);
            Motion.SetVisible(hud, true);
            hudTimer.Stop();
            hudTimer.Start();
        };
    }
}

public sealed class SemanticDetailsIcon : SemanticIconBase
{
    protected override void OnSettleImmediate() { }
    public SemanticDetailsIcon()
    {
        var circle = Enumerable.Range(0, 36).Select(i =>
            (8 + 6.2 * Math.Cos(i * Math.PI / 18), 8 + 6.2 * Math.Sin(i * Math.PI / 18))).ToArray();
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false, circle))));
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(
            MakeLine(8.0, 7.2, 8.0, 11.4),
            MakeLine(8.0, 4.7, 8.0, 4.85)), strokeThickness: 0.98));
    }
}

internal sealed class SemanticVolumeIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsMutedProperty = DependencyProperty.Register(
        nameof(IsMuted), typeof(bool), typeof(SemanticVolumeIcon), new PropertyMetadata(false, OnMutedChanged));

    public bool IsMuted
    {
        get => (bool)GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    private readonly Microsoft.UI.Xaml.Shapes.Path _wave;
    private readonly Microsoft.UI.Xaml.Shapes.Path _muteSlash;

    protected override void OnSettleImmediate() { }

    public SemanticVolumeIcon()
    {
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2.2, 6.1), (5.0, 6.1), (8.8, 3.1), (8.8, 12.9), (5.0, 9.9), (2.2, 9.9)))));
        _wave = CreateStrokePath(MakeGeometry(
            MakeArcFigure(11.0, 5.9, 11.0, 10.1, 2.4, 2.4),
            MakeArcFigure(12.6, 4.4, 12.6, 11.6, 4.0, 4.0)), strokeThickness: 0.98);
        _muteSlash = CreateStrokePath(MakeGeometry(
            MakeLine(11.3, 6.1, 14.3, 9.9),
            MakeLine(14.3, 6.1, 11.3, 9.9)));
        _muteSlash.Visibility = Visibility.Collapsed;
        IconCanvas.Children.Add(_wave);
        IconCanvas.Children.Add(_muteSlash);
    }

    private static void OnMutedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SemanticVolumeIcon self) return;
        var muted = e.NewValue is true;
        self._wave.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        self._muteSlash.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
    }
}
