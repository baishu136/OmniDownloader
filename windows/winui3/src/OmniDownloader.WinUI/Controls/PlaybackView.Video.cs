using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void FramePresented();
    [DllImport("OmniGraphics.dll")] static extern nint OmniCreateVideoWithSignal(nint mpv, int w, int h, FramePresented presented);
    [DllImport("OmniGraphics.dll")] static extern int OmniBindVideo(nint host, nint panel);
    [DllImport("OmniGraphics.dll")] static extern void OmniResizeVideo(nint host, int w, int h, float scaleX, float scaleY);
    [DllImport("OmniGraphics.dll")] static extern void OmniDestroyVideo(nint host);

    nint videoHost;
    SwapChainPanel? surface;
    Grid? videoStageLayer;
    Image? videoPosterImage;
    DispatcherQueueTimer? idle, hudTimer, canvasClickTimer;
    AppWindowPresenter? previous;
    Action? restore;
    SemanticFullscreenIcon? fullIcon;
    SemanticVolumeIcon? videoVolumeIcon, flyoutVolumeIcon, hudVolumeIcon;
    MpvEngine.VideoInfo? videoInfo;
    Button? tracksBtn;
    Button? videoQueueButton;
    Border? centerPlayBadge, videoBottomScrim, videoHudBorder;
    TextBlock? videoEpisodePillText, videoHudLabel;
    SemanticPlayPauseIcon? centerPlayIcon;
    Grid? videoTopBar;
    StackPanel? detailsRowsHost;
    bool showingInfo;
    double lastVideoSpeed = 1.0;
    int hudVisGen, centerPlayGen, toastGen, speedFlipGen, surfaceRevealGen;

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
            var (w, h, sx, sy) = Dimensions();
            var mpvHandle = await engine.ReadyHandleAsync;
            if (disposed || mpvHandle == 0) return;
            var queue = DispatcherQueue;
            FramePresented presented = () =>
            {
                // 渲染线程只发一次通知，禁止在这里访问 XAML 或等待 UI。
                try { queue.TryEnqueue(RevealPresentedVideo); }
                catch { /* Dispatcher shutting down. */ }
            };
            var init = Task.Run(() => OmniCreateVideoWithSignal(mpvHandle, w, h, presented));
            engine.ReleaseRenderer = () =>
            {
                if (init.IsFaulted) return;
                var host = init.GetAwaiter().GetResult();
                if (host != 0) OmniDestroyVideo(host);
                // Destroy joins the render thread before the callback can be collected.
                GC.KeepAlive(presented);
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

    void RevealPresentedVideo()
    {
        if (disposed || transitionClosing) return;
        firstVideoFramePresented = true;
        TryResumeVideoAfterFirstFrame();
        if (surface is null) return;
        var sv = ElementCompositionPreview.GetElementVisual(surface);
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            sv.StopAnimation("Opacity");
            sv.Opacity = 1f;
            if (videoPosterImage is not null) videoPosterImage.Visibility = Visibility.Collapsed;
            return;
        }

        var gen = ++surfaceRevealGen;
        var revealMs = Motion.ScaledDuration(160);
        var batch = sv.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (disposed || transitionClosing || gen != surfaceRevealGen) return;
            if (videoPosterImage is not null)
            {
                var pv = ElementCompositionPreview.GetElementVisual(videoPosterImage);
                pv.StopAnimation("Opacity");
                pv.Opacity = 1f;
                videoPosterImage.Visibility = Visibility.Collapsed;
            }
        };
        CompositionVectorHelper.AnimateScalar(sv, "Opacity", 1f, revealMs, MotionProfile.EnterCurve);
        // 首帧淡入后半段交叉淡出封面图，避免硬消失产生闪烁。
        if (videoPosterImage is { Visibility: Visibility.Visible })
        {
            var pv = ElementCompositionPreview.GetElementVisual(videoPosterImage);
            CompositionVectorHelper.AnimateScalar(
                pv,
                "Opacity",
                0f,
                Motion.ScaledDuration(80),
                MotionProfile.FadeOutCurve,
                delayMs: Motion.ScaledDuration(80));
        }
        batch.End();
    }

    void ResetVideoStageForLoad()
    {
        if (tracksBtn is not null) tracksBtn.Visibility = Visibility.Collapsed;
        if (surface is not null && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            // 首帧切换前仅在首次挂载时隐藏画布，连续换集保留当前解码画面避免黑屏
            if (loadGeneration <= 1)
            {
                var sv = ElementCompositionPreview.GetElementVisual(surface);
                sv.StopAnimation("Opacity");
                sv.Opacity = 0f;
            }
        }
    }

    void UpdateVideoHeader()
    {
        if (videoEpisodePillText is not null)
            videoEpisodePillText.Text = $"{index + 1} / {items.Count}";
    }

    void SetTracks(List<(string Kind, string Id, string Name)> entries)
    {
        tracks.Items.Clear();
        Menu(tracks, "CC · —", () =>
        {
            engine.Command("set", "sid", "no");
            ShowTopToast($"{services.Loc.T("音轨与字幕")} · CC Off", 1200);
        });
        int audioCount = 0, subCount = 0;
        foreach (var (kind, id, name) in entries)
        {
            if (kind is not ("audio" or "sub")) continue;
            bool sub = kind == "sub";
            if (sub) subCount++;
            else audioCount++;
            var clean = string.IsNullOrWhiteSpace(name) ? id : name.Trim();
            Menu(tracks, $"{(sub ? "CC" : "Audio")} · {id}  {clean}", () =>
            {
                engine.Command("set", sub ? "sid" : "aid", id);
                ShowTopToast($"{(sub ? "CC" : "Audio")} · {clean}", 1200);
            });
        }
        if (tracksBtn is not null)
        {
            var showTracks = audioCount > 1 || subCount > 0;
            RevealToolbarButton(tracksBtn, showTracks);
        }
    }

    private void RevealToolbarButton(FrameworkElement button, bool show)
    {
        var wasVisible = button.Visibility == Visibility.Visible;
        if (wasVisible == show) return;
        if (!IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            button.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(button);
            var w = button.ActualWidth > 1 ? (float)button.ActualWidth : 32f;
            var h = button.ActualHeight > 1 ? (float)button.ActualHeight : 32f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var dur = Motion.ScaledDuration(MotionProfile.MediaTracksRevealDuration);
            if (show)
            {
                button.Visibility = Visibility.Visible;
                v.StopAnimation("Opacity");
                v.StopAnimation("Scale");
                v.Opacity = 0f;
                v.Scale = new Vector3(0.85f, 0.85f, 1f);
                CompositionVectorHelper.AnimateScalar(v, "Opacity", 1f, dur, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(v, "Scale", Vector3.One, dur, MotionProfile.EnterCurve);
            }
            else
            {
                var batch = v.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (!disposed) button.Visibility = Visibility.Collapsed;
                };
                CompositionVectorHelper.AnimateScalar(v, "Opacity", 0f, dur, MotionProfile.FadeOutCurve);
                CompositionVectorHelper.AnimateVector3(v, "Scale", new Vector3(0.85f, 0.85f, 1f), dur, MotionProfile.FadeOutCurve);
                batch.End();
            }
            // 为邻近按钮注入轻量 FLIP 让位。
            if (button.Parent is Panel parent)
            {
                var idx = parent.Children.IndexOf(button);
                var shift = show ? 12f : -12f;
                for (var i = Math.Max(0, idx - 1); i < Math.Min(parent.Children.Count, idx + 2); i++)
                {
                    if (i == idx || parent.Children[i] is not FrameworkElement neighbor || neighbor.Visibility != Visibility.Visible) continue;
                    ElementCompositionPreview.SetIsTranslationEnabled(neighbor, true);
                    var nv = ElementCompositionPreview.GetElementVisual(neighbor);
                    nv.Properties.InsertVector3("Translation", new Vector3(shift, 0f, 0f));
                    CompositionVectorHelper.AnimateVector3(nv, "Translation", Vector3.Zero, dur, MotionProfile.EnterCurve);
                }
            }
        }
        catch
        {
            button.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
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
        PlayFullscreenControlSettle();
        if (!disposed) Focus(FocusState.Programmatic);
    }

    void PlayFullscreenControlSettle()
    {
        if (disposed || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
        if (videoTopBar is { Visibility: Visibility.Visible } top)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(top, true);
            var tv = ElementCompositionPreview.GetElementVisual(top);
            tv.Properties.InsertVector3("Translation", new Vector3(0f, -6f, 0f));
            tv.Opacity = 0.72f;
            CompositionVectorHelper.AnimateVector3(tv, "Translation", Vector3.Zero, Motion.ScaledDuration(200), MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateScalar(tv, "Opacity", 1f, Motion.ScaledDuration(200), MotionProfile.EnterCurve);
        }
        if (videoBottomScrim is { Visibility: Visibility.Visible } bot)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(bot, true);
            var bv = ElementCompositionPreview.GetElementVisual(bot);
            bv.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));
            bv.Opacity = 0.72f;
            CompositionVectorHelper.AnimateVector3(bv, "Translation", Vector3.Zero, Motion.ScaledDuration(200), MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateScalar(bv, "Opacity", 1f, Motion.ScaledDuration(200), MotionProfile.EnterCurve);
        }
    }

    void MetadataChanged(MpvEngine.VideoInfo info)
    {
        if (disposed) return;
        videoInfo = info;
        if (audio)
        {
            UpdateAudioSpecLine(items[index], info);
            return;
        }
        UpdateDetails();
    }

    void VideoLanguageChanged(object? sender, string language) => UpdateDetails();

    void UpdateDetails()
    {
        if (!showingInfo || disposed || detailsRowsHost is null) return;
        var item = items[index];
        var m = videoInfo;
        static double Number(string? text) => double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0 ? value : 0;
        static string Known(string? text) => string.IsNullOrWhiteSpace(text) ? "—" : text;
        var seconds = Number(m?.Duration);
        var bytes = Number(m?.Bytes);
        var fps = Number(m?.Fps);
        var rate = Number(m?.Bitrate);
        if (rate == 0 && seconds > 0) rate = bytes * 8 / seconds;

        var rows = new (string Key, string? Value)[]
        {
            ("分辨率", m is { Width.Length: > 0, Height.Length: > 0 } ? $"{m.Width} × {m.Height}" : null),
            ("帧率", fps > 0 ? $"{fps:0.##} fps" : null),
            ("视频编码", m?.Video),
            ("音频编码", m?.Audio),
            ("码率", rate > 0 ? $"{rate / 1000:N0} kb/s" : null),
            ("时长", seconds > 0 ? Time(seconds) : null),
            ("文件大小", bytes > 0 ? $"{bytes / 1048576:N2} MiB" : item.FileSizeText)
        };

        detailsRowsHost.Children.Clear();
        var labelBrush = new SolidColorBrush(Color.FromArgb(180, 232, 236, 244));
        var valueBrush = new SolidColorBrush(Colors.White);
        var dividerBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                detailsRowsHost.Children.Add(new Border { Height = 1, Background = dividerBrush });
            }
            var rowGrid = new Grid { ColumnSpacing = 18 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var k = new TextBlock
            {
                Text = services.Loc.T(rows[i].Key),
                FontSize = 12,
                Foreground = labelBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            var v = new TextBlock
            {
                Text = Known(rows[i].Value),
                FontFamily = clock.FontFamily,
                FontSize = 12,
                Foreground = valueBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(v, 1);
            rowGrid.Children.Add(k);
            rowGrid.Children.Add(v);
            detailsRowsHost.Children.Add(rowGrid);
        }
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
        if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            ElementCompositionPreview.GetElementVisual(surface).Opacity = 0f;
        }

        var videoChromeLayer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        root.Children.Add(videoChromeLayer);

        canvasClickTimer = DispatcherQueue.CreateTimer();
        canvasClickTimer.Interval = TimeSpan.FromMilliseconds(210);
        canvasClickTimer.IsRepeating = false;
        canvasClickTimer.Tick += (_, _) =>
        {
            canvasClickTimer?.Stop();
            if (disposed || transitionClosing) return;
            Toggle();
            ShowCenterPlayBadge(paused);
        };

        surface.SizeChanged += (_, _) => ResizeVideo();
        surface.CompositionScaleChanged += (_, _) => ResizeVideo();
        surface.DoubleTapped += (_, _) =>
        {
            canvasClickTimer?.Stop();
            Fullscreen();
        };
        surface.Tapped += (_, _) =>
        {
            Focus(FocusState.Pointer);
            canvasClickTimer?.Stop();
            canvasClickTimer?.Start();
        };
        surface.ContextFlyout = tracks;
        engine.Tracks += SetTracks;
        engine.Metadata += MetadataChanged;
        services.Loc.LanguageChanged += VideoLanguageChanged;

        // 全宽轻渐变顶栏：左显单行截断标题 + 合集胶囊（如 2 / 8），右放弹出/关闭
        var topTitle = new TextBlock
        {
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        topTitle.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = title, Path = new PropertyPath(nameof(TextBlock.Text)) });
        videoEpisodePillText = new TextBlock
        {
            FontFamily = clock.FontFamily,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255))
        };
        videoQueueButton = OverlayBtn(Row(6, new SemanticQueueListIcon { IconSize = 15 }, videoEpisodePillText),
            () => { }, "MediaPlaylist", "播放队列");
        videoQueueButton.Width = double.NaN;
        videoQueueButton.Padding = new Thickness(9, 0, 9, 0);
        videoQueueButton.Flyout = playlist;
        videoQueueButton.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count > 1 && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            var qv = ElementCompositionPreview.GetElementVisual(videoQueueButton);
            qv.Opacity = 0f;
            qv.Scale = new Vector3(0.85f, 0.85f, 1f);
            videoQueueButton.Loaded += (s, _) =>
            {
                if (s is FrameworkElement fe)
                {
                    var v = ElementCompositionPreview.GetElementVisual(fe);
                    v.CenterPoint = new Vector3((float)Math.Max(16, fe.ActualWidth * 0.5), (float)Math.Max(16, fe.ActualHeight * 0.5), 0f);
                    var dur = Motion.ScaledDuration(MotionProfile.MediaTracksRevealDuration);
                    CompositionVectorHelper.AnimateScalar(v, "Opacity", 1f, dur, MotionProfile.EnterCurve);
                    CompositionVectorHelper.AnimateVector3(v, "Scale", Vector3.One, dur, MotionProfile.EnterCurve);
                }
            };
        }
        var leftHeader = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        leftHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(videoQueueButton, 1);
        leftHeader.Children.Add(topTitle);
        leftHeader.Children.Add(videoQueueButton);

        popoutBtn = OverlayBtn(new SemanticExportIcon { IconSize = 15 }, Popout, "MediaPopout", "弹出独立窗口");
        var topButtons = Row(4, popoutBtn, closeBtn);
        topButtons.VerticalAlignment = VerticalAlignment.Center;
        var topScrimBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1)
        };
        topScrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(148, 0, 0, 0), Offset = 0.0 });
        topScrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(54, 0, 0, 0), Offset = 0.55 });
        topScrimBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 1.0 });
        var top = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Background = topScrimBrush,
            Padding = new Thickness(16, 12, 14, 28),
            ColumnSpacing = 12
        };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(topButtons, 1);
        top.Children.Add(leftHeader);
        top.Children.Add(topButtons);
        videoTopBar = top;
        videoChromeLayer.Children.Add(top);
        UpdateVideoHeader();

        // 左上角双列对齐媒体信息浮窗（右列等宽右对齐 + 1px 细分隔线）
        var hudTitle = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = new SolidColorBrush(Colors.White) };
        hudTitle.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = title, Path = new PropertyPath(nameof(TextBlock.Text)) });
        detailsRowsHost = new StackPanel { Spacing = 5 };
        var lines = new StackPanel { Spacing = 7 };
        lines.Children.Add(hudTitle);
        lines.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)) });
        lines.Children.Add(detailsRowsHost);
        var details = new Border
        {
            Child = lines,
            Background = new SolidColorBrush(Color.FromArgb(204, 16, 18, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(16, 56, 112, 12),
            MinWidth = 248,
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
        videoBottomScrim = bottomScrim;

        transitionChromeElements.Clear();
        transitionChromeElements.Add(top);
        transitionChromeElements.Add(bottomScrim);
        transitionChromeSpecs.Clear();
        transitionChromeSpecs.Add(new(top, new Vector3(0f, -8f, 0f)));
        transitionChromeSpecs.Add(new(bottomScrim, new Vector3(0f, 8f, 0f)));

        var bottomStack = new StackPanel { Spacing = 4 };
        var pureWhiteActive = Color.FromArgb(242, 255, 255, 255);
        ConfigureHairlineSlider(
            seek,
            activeColor: pureWhiteActive,
            trackColor: Color.FromArgb(68, 255, 255, 255),
            thumbColor: Colors.White,
            hoverBubble: bubble,
            hoverLabel: previewLabel,
            formatTime: ratio => Time(duration * ratio),
            rootFrame: root,
            isUpdating: () => updating);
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
        AttachMediaControlMotion(toggleBtn, hoverScale: 1.08f, pressScale: 0.90f);

        clock.Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255));
        clock.Text = "00:00 / 00:00";
        clock.Margin = new Thickness(4, 0, 4, 0);

        volume.Width = 132;
        ConfigureHairlineSlider(
            volume,
            activeColor: pureWhiteActive,
            trackColor: Color.FromArgb(68, 255, 255, 255),
            thumbColor: Colors.White,
            isUpdating: () => updating);

        videoVolumeIcon = new SemanticVolumeIcon { IsMuted = muted, VolumeLevel = volume.Value };
        flyoutVolumeIcon = new SemanticVolumeIcon { IsMuted = muted, VolumeLevel = volume.Value, IconSize = 15, Foreground = new SolidColorBrush(Colors.White) };
        var volumePercentText = new TextBlock
        {
            Text = $"{volume.Value:0}%",
            FontFamily = clock.FontFamily,
            FontSize = 12,
            Width = 40,
            TextAlignment = TextAlignment.Right,
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center
        };
        volume.ValueChanged += (_, e) =>
        {
            var isMutedNow = e.NewValue <= 0.1;
            if (videoVolumeIcon is not null)
            {
                videoVolumeIcon.IsMuted = isMutedNow;
                videoVolumeIcon.VolumeLevel = e.NewValue;
            }
            if (flyoutVolumeIcon is not null)
            {
                flyoutVolumeIcon.IsMuted = isMutedNow;
                flyoutVolumeIcon.VolumeLevel = e.NewValue;
            }
            volumePercentText.Text = $"{e.NewValue:0}%";
        };
        var muteBtn = OverlayBtn(flyoutVolumeIcon, () =>
        {
            ToggleMute();
            videoVolumeIcon?.PulseVolumeChange();
            flyoutVolumeIcon?.PulseVolumeChange();
        }, "MediaVolumeMute", "音量", size: 28);
        var volSliderHost = new Grid { Width = 132, VerticalAlignment = VerticalAlignment.Center };
        var tick100 = new Border
        {
            Width = 1,
            Height = 8,
            Background = new SolidColorBrush(Color.FromArgb(115, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(88, 0, 0, 0),
            IsHitTestVisible = false
        };
        volSliderHost.Children.Add(tick100);
        volSliderHost.Children.Add(volume);
        var volPanel = new Grid { ColumnSpacing = 8, Padding = new Thickness(4, 2, 4, 2) };
        volPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(volSliderHost, 1);
        Grid.SetColumn(volumePercentText, 2);
        volPanel.Children.Add(muteBtn);
        volPanel.Children.Add(volSliderHost);
        volPanel.Children.Add(volumePercentText);

        var sound = OverlayBtn(videoVolumeIcon, () => { }, "MediaVolume", "音量");
        var volumeFlyout = new Flyout { Content = volPanel };
        NativeShellHelper.ConfigureFlyout(volumeFlyout);
        volumeFlyout.Opened += (_, _) =>
        {
            videoVolumeIcon?.PulseVolumeChange();
            flyoutVolumeIcon?.PulseVolumeChange();
        };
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

        var infoIcon = new SemanticDetailsIcon { IconSize = 15 };
        var infoBtn = OverlayToggle(infoIcon, on =>
        {
            showingInfo = on;
            infoIcon.IsActive = on;
            if (showingInfo) { UpdateDetails(); engine.RequestMetadata(); }
            Motion.SetVisible(details, showingInfo, MotionProfile.Transient, -4);
        }, "MediaDetails", "显示视频详细信息");

        var speedBtn = OverlayBtn(new TextBlock { Text = "1×", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium }, () => { }, "MediaSpeed", "播放速度");
        speedBtn.Width = double.NaN;
        speedBtn.MinWidth = 34;
        speedBtn.Padding = new Thickness(8, 0, 8, 0);
        var rates = new MenuFlyout();
        NativeShellHelper.ConfigureFlyout(rates);
        foreach (var rate in new[] { .25, .5, .75, 1, 1.25, 1.5, 1.75, 2, 2.5, 3 })
        {
            var option = new ToggleMenuFlyoutItem { Text = $"{rate:0.##}×", IsChecked = rate == 1 };
            option.Click += (_, _) =>
            {
                foreach (var candidate in rates.Items.OfType<ToggleMenuFlyoutItem>())
                    candidate.IsChecked = candidate == option;
                var faster = rate >= lastVideoSpeed;
                lastVideoSpeed = rate;
                engine.Set("speed", rate);
                if (speedBtn.Content is TextBlock tb)
                {
                    AnimateSpeedLabelFlip(tb, option.Text, rate == 1 ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Bold, faster);
                }
            };
            rates.Items.Add(option);
        }
        speedBtn.Flyout = rates;

        tracksBtn = OverlayBtn(new SemanticTracksIcon { IconSize = 16 }, () => { }, "MediaTracks", "音轨与字幕");
        tracksBtn.Flyout = tracks;
        tracksBtn.Visibility = Visibility.Collapsed;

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
        bottomScrim.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 400;
            if (narrow != narrowClock)
            {
                narrowClock = narrow;
                UpdateVideoClockText();
            }
        };
        videoChromeLayer.Children.Add(bottomScrim);

        // 画布正中 56×56 1px 细描边圆形玻璃播放/暂停瞬态徽章（260ms 单时间线）
        centerPlayIcon = new SemanticPlayPauseIcon { IconSize = 22, Foreground = new SolidColorBrush(Colors.White) };
        centerPlayBadge = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(28),
            Background = new SolidColorBrush(Color.FromArgb(184, 20, 22, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = centerPlayIcon,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        videoChromeLayer.Children.Add(centerPlayBadge);

        // 2.2s 无操作非对称自动渐隐浮层（显现 180ms ±8 DIP / 闲置隐去 320ms）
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
            var gen = ++hudVisGen;
            ElementCompositionPreview.SetIsTranslationEnabled(top, true);
            ElementCompositionPreview.SetIsTranslationEnabled(bottomScrim, true);
            var tv = ElementCompositionPreview.GetElementVisual(top);
            var bv = ElementCompositionPreview.GetElementVisual(bottomScrim);

            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                tv.StopAnimation("Opacity"); tv.StopAnimation("Translation"); tv.Opacity = 1f; tv.Properties.InsertVector3("Translation", Vector3.Zero);
                bv.StopAnimation("Opacity"); bv.StopAnimation("Translation"); bv.Opacity = 1f; bv.Properties.InsertVector3("Translation", Vector3.Zero);
                top.Visibility = bottomScrim.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            if (value)
            {
                var wasCollapsed = top.Visibility == Visibility.Collapsed;
                top.Visibility = bottomScrim.Visibility = Visibility.Visible;
                if (wasCollapsed)
                {
                    tv.Opacity = 0f;
                    tv.Properties.InsertVector3("Translation", new Vector3(0f, -8f, 0f));
                    bv.Opacity = 0f;
                    bv.Properties.InsertVector3("Translation", new Vector3(0f, 8f, 0f));
                }
                var dur = Motion.ScaledDuration(180);
                CompositionVectorHelper.AnimateScalar(tv, "Opacity", 1f, dur, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(tv, "Translation", Vector3.Zero, dur, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateScalar(bv, "Opacity", 1f, dur, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(bv, "Translation", Vector3.Zero, dur, MotionProfile.EnterCurve);
            }
            else
            {
                var dur = Motion.ScaledDuration(320);
                var batch = tv.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (disposed || transitionClosing || gen != hudVisGen || visible) return;
                    top.Visibility = bottomScrim.Visibility = Visibility.Collapsed;
                };
                CompositionVectorHelper.AnimateScalar(tv, "Opacity", 0f, dur, MotionProfile.NaturalExitCurve);
                CompositionVectorHelper.AnimateVector3(tv, "Translation", new Vector3(0f, -8f, 0f), dur, MotionProfile.NaturalExitCurve);
                CompositionVectorHelper.AnimateScalar(bv, "Opacity", 0f, dur, MotionProfile.NaturalExitCurve);
                CompositionVectorHelper.AnimateVector3(bv, "Translation", new Vector3(0f, 8f, 0f), dur, MotionProfile.NaturalExitCurve);
                batch.End();
            }
        }
        revealControls = () => Show(true);
        idle.Tick += (_, _) => { if (!paused && !timeline.Dragging && !hover && !menuOpen) Show(false); };
        foreach (var area in new FrameworkElement[] { top, bottomScrim })
        {
            area.PointerEntered += (_, _) => { hover = true; Show(true); };
            area.PointerExited += (_, _) => { hover = false; Show(true); };
        }
        foreach (var menu in new FlyoutBase[] { volumeFlyout, rates, tracks, playlist })
        {
            menu.Opened += (_, _) => menuOpen = true;
            menu.Closed += (_, _) => { menuOpen = false; Show(true); };
        }
        root.PointerPressed += (_, e) =>
        {
            if (transitionClosing) return;
            if (e.GetCurrentPoint(root).Properties.IsMiddleButtonPressed)
            {
                e.Handled = true;
                ToggleMute();
                ShowVolumeHudBanner();
                Show(true);
            }
        };
        root.PointerWheelChanged += (_, e) =>
        {
            if (transitionClosing) return;
            var delta = e.GetCurrentPoint(root).Properties.MouseWheelDelta;
            volume.Value = Math.Clamp(volume.Value + Math.Sign(delta) * 5, 0, 150);
            ShowVolumeHudBanner();
            e.Handled = true;
            Show(true);
        };
        root.AddHandler(PointerMovedEvent, new PointerEventHandler((_, _) => Show(true)), true);
        idle.Start();

        // 快捷键与音轨切换反馈浮标（纯单色图标 + 等宽读数，无彩色 Emoji）
        hudVolumeIcon = new SemanticVolumeIcon
        {
            IconSize = 15,
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        videoHudLabel = new TextBlock
        {
            FontFamily = clock.FontFamily,
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center
        };
        var hudContentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        hudContentRow.Children.Add(hudVolumeIcon);
        hudContentRow.Children.Add(videoHudLabel);
        videoHudBorder = new Border
        {
            Child = hudContentRow,
            Background = new SolidColorBrush(Color.FromArgb(204, 16, 18, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 7, 14, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 56, 0, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        videoChromeLayer.Children.Add(videoHudBorder);
        hudTimer = DispatcherQueue.CreateTimer();
        hudTimer.Interval = TimeSpan.FromSeconds(1);
        hudTimer.IsRepeating = false;
        hudTimer.Tick += (_, _) =>
        {
            if (videoHudBorder is not null) Motion.SetVisible(videoHudBorder, false, Motion.ScaledDuration(140));
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Handled || disposed || transitionClosing) return;
            switch (e.Key)
            {
                case VirtualKey.F:
                    Fullscreen();
                    e.Handled = true;
                    Show(true);
                    return;
                case VirtualKey.I:
                    infoBtn.IsChecked = !showingInfo;
                    showingInfo = infoBtn.IsChecked == true;
                    infoIcon.IsActive = showingInfo;
                    if (showingInfo) { UpdateDetails(); engine.RequestMetadata(); }
                    Motion.SetVisible(details, showingInfo, MotionProfile.Transient, -4);
                    e.Handled = true;
                    Show(true);
                    return;
            }
        };
    }

    void ShowVolumeHudBanner()
    {
        if (disposed || transitionClosing || videoHudBorder is null || videoHudLabel is null || hudVolumeIcon is null) return;
        var effectiveVol = muted ? 0 : volume.Value;
        hudVolumeIcon.Visibility = Visibility.Visible;
        hudVolumeIcon.IsMuted = muted || effectiveVol <= 0.1;
        hudVolumeIcon.VolumeLevel = effectiveVol;
        videoVolumeIcon?.PulseVolumeChange();
        flyoutVolumeIcon?.PulseVolumeChange();
        hudVolumeIcon.PulseVolumeChange();
        videoHudLabel.Text = $"{effectiveVol:0}%";
        ShowHudBannerCore(1000, pulse: true);
    }

    void ShowTopToast(string text, int ms)
    {
        if (disposed || transitionClosing || videoHudBorder is null || videoHudLabel is null || hudVolumeIcon is null) return;
        hudVolumeIcon.Visibility = Visibility.Collapsed;
        videoHudLabel.Text = text;
        ShowHudBannerCore(ms, pulse: false);
    }

    void ShowHudBannerCore(int ms, bool pulse)
    {
        if (videoHudBorder is null || hudTimer is null) return;
        var gen = ++toastGen;
        Motion.SetVisible(videoHudBorder, true, MotionProfile.Transient, -6);
        if (pulse)
        {
            AnimateVisualPulse(videoHudBorder, 1.045f, 160);
        }
        hudTimer.Stop();
        hudTimer.Interval = TimeSpan.FromMilliseconds(ms);
        hudTimer.Start();
        _ = gen;
    }

    void ShowCenterPlayBadge(bool willPlayAfterToggle)
    {
        if (disposed || transitionClosing || centerPlayBadge is null || centerPlayIcon is null) return;
        centerPlayIcon.IsPlaying = !willPlayAfterToggle;
        var gen = ++centerPlayGen;
        var bv = ElementCompositionPreview.GetElementVisual(centerPlayBadge);
        bv.CenterPoint = new Vector3(28f, 28f, 0f);
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            centerPlayBadge.Visibility = Visibility.Collapsed;
            return;
        }
        centerPlayBadge.Visibility = Visibility.Visible;
        var compositor = bv.Compositor;
        var dur = TimeSpan.FromMilliseconds(Motion.ScaledDuration(260));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (disposed || gen != centerPlayGen) return;
            centerPlayBadge.Visibility = Visibility.Collapsed;
            bv.Opacity = 1f;
            bv.Scale = Vector3.One;
        };
        using var enterEase = Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve);
        using var exitEase = Motion.CreateBezierEase(compositor, MotionProfile.NaturalExitCurve);
        using var stepHold = compositor.CreateStepEasingFunction(1);
        using var op = compositor.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(0.24f, 1f, enterEase);
        op.InsertKeyFrame(0.56f, 1f, stepHold);
        op.InsertKeyFrame(1f, 0f, exitEase);
        op.Duration = dur;
        op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        bv.StartAnimation("Opacity", op);

        using var sc = compositor.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(0.78f, 0.78f, 1f));
        sc.InsertKeyFrame(0.38f, new Vector3(1.06f, 1.06f, 1f), enterEase);
        sc.InsertKeyFrame(1f, Vector3.One, enterEase);
        sc.Duration = dur;
        sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        bv.StartAnimation("Scale", sc);
        batch.End();
    }

    void AnimateSpeedLabelFlip(TextBlock tb, string newText, Windows.UI.Text.FontWeight newWeight, bool faster)
    {
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            tb.Text = newText;
            tb.FontWeight = newWeight;
            return;
        }
        var gen = ++speedFlipGen;
        ElementCompositionPreview.SetIsTranslationEnabled(tb, true);
        var tv = ElementCompositionPreview.GetElementVisual(tb);
        var exitY = faster ? -10f : 10f;
        var enterY = -exitY;
        var batch = tv.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (disposed || gen != speedFlipGen) return;
            tb.Text = newText;
            tb.FontWeight = newWeight;
            tv.Properties.InsertVector3("Translation", new Vector3(0f, enterY, 0f));
            var inDur = Motion.ScaledDuration(140);
            CompositionVectorHelper.AnimateVector3(tv, "Translation", Vector3.Zero, inDur, MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateScalar(tv, "Opacity", 1f, inDur, MotionProfile.EnterCurve);
        };
        var outDur = Motion.ScaledDuration(85);
        CompositionVectorHelper.AnimateVector3(tv, "Translation", new Vector3(0f, exitY, 0f), outDur, MotionProfile.FadeOutCurve);
        CompositionVectorHelper.AnimateScalar(tv, "Opacity", 0f, outDur, MotionProfile.FadeOutCurve);
        batch.End();
    }
}

/// <summary>视频详细信息指示图标：支持悬停环扩、点按自回弹与信息面板激活微抬动效。</summary>
public sealed class SemanticDetailsIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(SemanticDetailsIcon), new PropertyMetadata(false, OnActiveChanged));

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private readonly Visual _ringVisual, _glyphGroupVisual, _stemVisual, _dotVisual;

    public SemanticDetailsIcon()
    {
        var circle = Enumerable.Range(0, 36).Select(i =>
            (8 + 6.2 * Math.Cos(i * Math.PI / 18), 8 + 6.2 * Math.Sin(i * Math.PI / 18))).ToArray();
        var ring = CreateStrokePath(MakeGeometry(MakePolyline(true, false, circle)));
        var stem = CreateStrokePath(MakeGeometry(MakeLine(8.0, 7.2, 8.0, 11.4)), strokeThickness: 0.98);
        var dot = CreateStrokePath(MakeGeometry(MakeLine(8.0, 4.7, 8.0, 4.85)), strokeThickness: 1.05);

        var glyphGroup = new Canvas { Width = 16, Height = 16 };
        glyphGroup.Children.Add(stem);
        glyphGroup.Children.Add(dot);

        IconCanvas.Children.Add(ring);
        IconCanvas.Children.Add(glyphGroup);

        _ringVisual = PrepareMotionVisual(ring, 8.0, 8.0);
        _glyphGroupVisual = PrepareMotionVisual(glyphGroup, 8.0, 8.0);
        _stemVisual = PrepareMotionVisual(stem, 8.0, 9.3);
        _dotVisual = PrepareMotionVisual(dot, 8.0, 4.78);
    }

    private static void OnActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticDetailsIcon self) self.ApplyVisualState(animated: true);
    }

    private void ApplyVisualState(bool animated)
    {
        var active = IsActive;
        var hovered = IsHostHovered;
        var ringScale = active ? new Vector3(1.06f, 1.06f, 1f) : hovered ? new Vector3(1.045f, 1.045f, 1f) : Vector3.One;
        var stemShift = hovered && !active ? new Vector3(0f, 0.2f, 0f) : Vector3.Zero;
        var dotShift = hovered && !active ? new Vector3(0f, -0.35f, 0f) : Vector3.Zero;
        var dotScale = active ? new Vector3(1.38f, 1.38f, 1f) : Vector3.One;
        var rotDeg = active ? 90f : 0f;

        if (!animated || !ShouldAnimateSemantic)
        {
            _ringVisual.StopAnimation("Scale"); _ringVisual.Scale = ringScale;
            _glyphGroupVisual.StopAnimation("RotationAngleInDegrees"); _glyphGroupVisual.RotationAngleInDegrees = rotDeg;
            _stemVisual.StopAnimation("Translation"); _stemVisual.Properties.InsertVector3("Translation", stemShift);
            _dotVisual.StopAnimation("Translation"); _dotVisual.Properties.InsertVector3("Translation", dotShift);
            _dotVisual.StopAnimation("Scale"); _dotVisual.Scale = dotScale;
            return;
        }

        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Awareness, 220);
        AnimateVisualScale(_ringVisual, ringScale, 200, MotionProfile.EnterCurve);
        AnimateVisualRotation(_glyphGroupVisual, rotDeg, 220, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_stemVisual, stemShift, 180, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_dotVisual, dotShift, 180, MotionProfile.EnterCurve);
        AnimateVisualScale(_dotVisual, dotScale, 200, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 220);
    }

    protected override void OnHostHoverChanged(bool hovered) => ApplyVisualState(animated: true);

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 210);
        var restRing = IsActive ? new Vector3(1.06f, 1.06f, 1f) : IsHostHovered ? new Vector3(1.045f, 1.045f, 1f) : Vector3.One;
        SemanticPulseHelper.PulseVector3(_ringVisual, "Scale", new Vector3(0.92f, 0.92f, 1f), restRing, 200);
        ScheduleSettlementMark(gen, 210);
    }

    protected override void OnSettleImmediate() => ApplyVisualState(animated: false);
}

/// <summary>音量调节指示图标：双声波错峰收缩 + 斜线 InsetClip 划出（外波随 VolumeLevel > 45% 变化）。</summary>
internal sealed class SemanticVolumeIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsMutedProperty = DependencyProperty.Register(
        nameof(IsMuted), typeof(bool), typeof(SemanticVolumeIcon), new PropertyMetadata(false, OnVolumeVisualChanged));

    public static readonly DependencyProperty VolumeLevelProperty = DependencyProperty.Register(
        nameof(VolumeLevel), typeof(double), typeof(SemanticVolumeIcon), new PropertyMetadata(100.0, OnVolumeVisualChanged));

    public bool IsMuted
    {
        get => (bool)GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    public double VolumeLevel
    {
        get => (double)GetValue(VolumeLevelProperty);
        set => SetValue(VolumeLevelProperty, value);
    }

    private readonly Visual _speakerVisual;
    private readonly Visual _innerWaveVisual;
    private readonly Visual _outerWaveVisual;
    private readonly Visual _slashVisual;
    private readonly InsetClip _slashClip;

    public SemanticVolumeIcon()
    {
        var speaker = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2.2, 6.1), (5.0, 6.1), (8.8, 3.1), (8.8, 12.9), (5.0, 9.9), (2.2, 9.9))));
        var innerWave = CreateStrokePath(MakeGeometry(
            MakeArcFigure(11.0, 5.9, 11.0, 10.1, 2.4, 2.4)), strokeThickness: 0.98);
        var outerWave = CreateStrokePath(MakeGeometry(
            MakeArcFigure(12.6, 4.4, 12.6, 11.6, 4.0, 4.0)), strokeThickness: 0.98);
        var muteSlash = CreateStrokePath(MakeGeometry(
            MakeLine(11.3, 6.1, 14.3, 9.9),
            MakeLine(14.3, 6.1, 11.3, 9.9)));

        IconCanvas.Children.Add(speaker);
        IconCanvas.Children.Add(innerWave);
        IconCanvas.Children.Add(outerWave);
        IconCanvas.Children.Add(muteSlash);

        _speakerVisual = PrepareMotionVisual(speaker, 5.5, 8.0);
        _innerWaveVisual = PrepareMotionVisual(innerWave, 10.8, 8.0);
        _outerWaveVisual = PrepareMotionVisual(outerWave, 12.2, 8.0);
        _slashVisual = PrepareMotionVisual(muteSlash, 12.8, 8.0);
        _slashClip = _slashVisual.Compositor.CreateInsetClip(0f, 0f, 16f, 0f);
        _slashVisual.Clip = _slashClip;
        ApplyMuteState(animated: false);
    }

    private static void OnVolumeVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SemanticVolumeIcon self) return;
        self.ApplyMuteState(animated: true);
    }

    private void ApplyMuteState(bool animated)
    {
        var muted = IsMuted;
        var showOuter = !muted && VolumeLevel > 45.0;
        var innerOp = muted ? 0f : 1f;
        var outerOp = showOuter ? 1f : 0f;
        var innerScale = muted ? new Vector3(0.74f, 0.74f, 1f) : Vector3.One;
        var outerScale = showOuter ? Vector3.One : new Vector3(0.74f, 0.74f, 1f);

        if (!animated || !ShouldAnimateSemantic)
        {
            ResetMotionVisual(_speakerVisual);
            ResetMotionVisual(_innerWaveVisual, innerOp);
            ResetMotionVisual(_outerWaveVisual, outerOp);
            ResetMotionVisual(_slashVisual, muted ? 1f : 0f);
            _slashClip.StopAnimation("RightInset");
            _slashClip.RightInset = muted ? 0f : 16f;
            _innerWaveVisual.Scale = innerScale;
            _outerWaveVisual.Scale = outerScale;
            _slashVisual.Scale = muted ? Vector3.One : new Vector3(0.86f, 0.86f, 1f);
            return;
        }

        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 230);
        if (muted)
        {
            SemanticPulseHelper.PulseVector3(_speakerVisual, "Scale", new Vector3(0.93f, 0.93f, 1f), Vector3.One, 190);
            AnimateVisualOpacity(_outerWaveVisual, 0f, 90, MotionProfile.FadeOutCurve);
            AnimateVisualScale(_outerWaveVisual, outerScale, 90, MotionProfile.CardCollapseCurve);
            AnimateVisualOpacity(_innerWaveVisual, 0f, 120, MotionProfile.FadeOutCurve, delayMs: 28);
            AnimateVisualScale(_innerWaveVisual, innerScale, 120, MotionProfile.CardCollapseCurve, delayMs: 28);
            AnimateVisualOpacity(_slashVisual, 1f, 160, MotionProfile.EnterCurve, delayMs: 25);
            AnimateVisualScale(_slashVisual, Vector3.One, 180, MotionProfile.EnterCurve, delayMs: 25);
            CompositionVectorHelper.AnimateScalar(_slashClip, "RightInset", 0f, Motion.ScaledDuration(180), MotionProfile.EnterCurve, delayMs: 25);
        }
        else
        {
            AnimateVisualOpacity(_slashVisual, 0f, 100, MotionProfile.FadeOutCurve);
            AnimateVisualScale(_slashVisual, new Vector3(0.86f, 0.86f, 1f), 100, MotionProfile.CardCollapseCurve);
            CompositionVectorHelper.AnimateScalar(_slashClip, "RightInset", 16f, Motion.ScaledDuration(110), MotionProfile.FadeOutCurve);
            AnimateVisualOpacity(_innerWaveVisual, 1f, 155, MotionProfile.EnterCurve);
            AnimateVisualScale(_innerWaveVisual, Vector3.One, 175, MotionProfile.EnterCurve);
            AnimateVisualOpacity(_outerWaveVisual, outerOp, 195, showOuter ? MotionProfile.EnterCurve : MotionProfile.FadeOutCurve, delayMs: showOuter ? 32 : 0);
            AnimateVisualScale(_outerWaveVisual, outerScale, 210, showOuter ? MotionProfile.EnterCurve : MotionProfile.CardCollapseCurve, delayMs: showOuter ? 32 : 0);
            SemanticPulseHelper.PulseVector3(_speakerVisual, "Scale", new Vector3(1.06f, 1.06f, 1f), Vector3.One, 190);
        }
        ScheduleSettlementMark(gen, 230);
    }

    internal void PulseVolumeChange()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Awareness, 240);
        if (IsMuted)
        {
            SemanticPulseHelper.PulseVector3(_slashVisual, "Scale", new Vector3(1.14f, 1.14f, 1f), Vector3.One, 220);
        }
        else
        {
            var hoverShiftInner = IsHostHovered ? new Vector3(0.4f, 0f, 0f) : Vector3.Zero;
            var hoverShiftOuter = IsHostHovered ? new Vector3(0.8f, 0f, 0f) : Vector3.Zero;
            SemanticPulseHelper.PulseVector3(_innerWaveVisual, "Translation", new Vector3(0.65f, 0f, 0f), hoverShiftInner, 210);
            if (VolumeLevel > 45.0)
            {
                SemanticPulseHelper.PulseVector3(_outerWaveVisual, "Translation", new Vector3(1.15f, 0f, 0f), hoverShiftOuter, 240);
            }
        }
        ScheduleSettlementMark(gen, 240);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        if (IsMuted)
        {
            AnimateVisualScale(_slashVisual, hovered ? new Vector3(1.08f, 1.08f, 1f) : Vector3.One, 180, MotionProfile.EnterCurve);
        }
        else
        {
            AnimateVisualTranslation(_innerWaveVisual, hovered ? new Vector3(0.4f, 0f, 0f) : Vector3.Zero, 170, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_outerWaveVisual, (hovered && VolumeLevel > 45.0) ? new Vector3(0.8f, 0f, 0f) : Vector3.Zero, 190, MotionProfile.EnterCurve);
        }
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 190);
        SemanticPulseHelper.PulseVector3(_speakerVisual, "Scale", new Vector3(0.90f, 0.90f, 1f), Vector3.One, 180);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ApplyMuteState(animated: false);
}
