using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 极简无界画廊（Pure Canvas）内置音视频播放器：
/// 统一托管视频（libmpv + SwapChainPanel）与音频（封面氛围渐变 + 极简数字黑胶海报）两种全屏工作区形态，
/// 并支持独立弹出窗口与主界面底栏迷你播放控制条无缝切换。
/// </summary>
internal sealed partial class PlaybackView : UserControl, IDisposable, IMediaTransitionView
{
    static PlaybackView? active;
    readonly IReadOnlyList<DownloadTask> items;
    readonly AppServices services;
    readonly MpvEngine engine;
    readonly Grid root = new();
    readonly TextBlock title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock artist = new() { Opacity = .74, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock clock = new() { FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    readonly Slider seek = new() { Maximum = 1, MinWidth = 96 };
    readonly Slider volume = new() { Minimum = 0, Maximum = 150, Value = 100, Width = 148 };
    readonly Image cover = new() { Stretch = Stretch.UniformToFill };
    readonly SemanticPlayPauseIcon play = new(), miniPlay = new();
    readonly Button miniTitle = new() { MaxWidth = 230 };
    readonly bool audio;
    readonly MenuFlyout playlist = new();
    readonly MenuFlyout tracks = new();
    readonly Button closeBtn;
    readonly Button toggleBtn;
    Button? popoutBtn;
    Window? popup;
    Border? miniBar;
    int index, loadGeneration;
    bool paused, updating, loop, muted, disposed, reparenting;
    bool transitionDeferredPlayback, transitionClosing;
    double position, duration, volumeBeforeMute = 100;
    FrameworkElement? transitionMediaLayer;
    readonly List<FrameworkElement> transitionChromeElements = new();
    ImageSource? transitionCoverPoster;

    internal Task Released => engine.Completion;
    internal string MediaKind => audio ? "audio" : "video";
    internal bool BackgroundAudio => audio && !disposed && popup == null && !transitionClosing;

    public FrameworkElement TransitionMediaLayer => transitionMediaLayer ?? root;
    public IReadOnlyList<FrameworkElement> TransitionChromeElements => transitionChromeElements;
    public CornerRadius HeroTargetCornerRadius => audio ? (audioArtCard?.CornerRadius ?? new CornerRadius(8)) : new CornerRadius(0);
    public FrameworkElement? TransitionHeroRealElement => audio ? audioArtCard : videoStageLayer;

    public ImageSource? ResolveExitHeroImageSource() =>
        audio ? (cover.Source ?? transitionCoverPoster) : (videoPosterImage?.Source ?? transitionCoverPoster);

    public Windows.Foundation.Rect? ResolveHeroTargetRect(FrameworkElement hostArea, Windows.Foundation.Size hostSize)
    {
        if (audio)
        {
            if (audioArtCard is not null && audioArtCard.IsLoaded && hostArea.IsLoaded &&
                audioArtCard.ActualWidth >= 16 && audioArtCard.ActualHeight >= 16)
            {
                try
                {
                    var xf = audioArtCard.TransformToVisual(hostArea);
                    var tl = xf.TransformPoint(new Windows.Foundation.Point(0, 0));
                    var br = xf.TransformPoint(new Windows.Foundation.Point(audioArtCard.ActualWidth, audioArtCard.ActualHeight));
                    if (!double.IsNaN(tl.X) && !double.IsNaN(tl.Y) && br.X > tl.X + 8 && br.Y > tl.Y + 8)
                    {
                        return new Windows.Foundation.Rect(tl.X, tl.Y, br.X - tl.X, br.Y - tl.Y);
                    }
                }
                catch { }
            }

            var w = Math.Max(120.0, hostSize.Width);
            var h = Math.Max(120.0, hostSize.Height);
            var side = Math.Min(212.0, Math.Max(96.0, Math.Min(w - 64.0, h - 220.0)));
            var estX = (w - side) * 0.5;
            var estY = Math.Max(46.0, (h - 404.0) * 0.5);
            return new Windows.Foundation.Rect(estX, estY, side, side);
        }

        var stage = new Windows.Foundation.Rect(0, 0, Math.Max(32.0, hostSize.Width), Math.Max(32.0, hostSize.Height));
        if (transitionMediaLayer is { IsLoaded: true, ActualWidth: >= 32, ActualHeight: >= 32 } mediaEl && hostArea.IsLoaded)
        {
            try
            {
                var pt = mediaEl.TransformToVisual(hostArea).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y))
                {
                    stage = new Windows.Foundation.Rect(pt.X, pt.Y, mediaEl.ActualWidth, mediaEl.ActualHeight);
                }
            }
            catch { }
        }

        double aspect = 16.0 / 9.0;
        if (videoInfo is { Width.Length: > 0, Height.Length: > 0 } m &&
            double.TryParse(m.Width, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vw) &&
            double.TryParse(m.Height, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vh) &&
            vw > 0 && vh > 0)
        {
            aspect = vw / vh;
        }
        else if ((videoPosterImage?.Source ?? transitionCoverPoster) is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bmp &&
                 bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
        {
            aspect = bmp.PixelWidth / (double)bmp.PixelHeight;
        }

        var stageRatio = stage.Width / Math.Max(1.0, stage.Height);
        double fitW, fitH;
        if (aspect >= stageRatio)
        {
            fitW = stage.Width;
            fitH = stage.Width / aspect;
        }
        else
        {
            fitH = stage.Height;
            fitW = stage.Height * aspect;
        }
        return new Windows.Foundation.Rect(
            stage.X + (stage.Width - fitW) * 0.5,
            stage.Y + (stage.Height - fitH) * 0.5,
            Math.Max(16.0, fitW),
            Math.Max(16.0, fitH));
    }

    internal static void Open(AppServices services, IReadOnlyList<DownloadTask> items, int index, WorkspaceTransitionOrigin? transitionOrigin = null)
    {
        active?.ForceCloseImmediate();
        var view = new PlaybackView(services, items, index);
        active = view;
        if (!services.ShowWorkspace(view, transitionOrigin)) view.Dispose();
    }

    internal static async Task ReleaseAsync(IEnumerable<string?> paths)
    {
        if (active is not { } view || !view.items.Any(t => paths.Contains(t.LocalFilePath, StringComparer.OrdinalIgnoreCase))) return;
        view.Close();
        await view.engine.Completion;
    }

    internal static void Stop() => active?.Dispose();

    static void Identify(FrameworkElement element, string id) => AutomationProperties.SetAutomationId(element, id);

    static Button Btn(object content, Action click)
    {
        var b = new Button { Content = content, Padding = new Thickness(8), MinWidth = 32, VerticalAlignment = VerticalAlignment.Center };
        Motion.SetPressFeedback(b, true);
        b.Click += (_, _) => click();
        return b;
    }

    static Button OverlayBtn(object content, Action click, string? id = null, string? tipKey = null, double size = 34)
    {
        var b = new Button
        {
            Content = content,
            Style = (Style)Application.Current.Resources["OmniMediaOverlayButtonStyle"],
            Width = size,
            Height = size,
            MinWidth = size,
            MinHeight = size,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(id)) Identify(b, id);
        if (!string.IsNullOrEmpty(tipKey))
        {
            Localized.SetToolTip(b, tipKey);
            Localized.SetName(b, tipKey);
        }
        b.Click += (_, _) => click();
        return b;
    }

    static ToggleButton OverlayToggle(object content, Action<bool> toggled, string? id = null, string? tipKey = null, double size = 34)
    {
        var b = new ToggleButton
        {
            Content = content,
            Style = (Style)Application.Current.Resources["OmniMediaOverlayToggleStyle"],
            Width = size,
            Height = size,
            MinWidth = size,
            MinHeight = size,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(id)) Identify(b, id);
        if (!string.IsNullOrEmpty(tipKey))
        {
            Localized.SetToolTip(b, tipKey);
            Localized.SetName(b, tipKey);
        }
        b.Checked += (_, _) => toggled(true);
        b.Unchecked += (_, _) => toggled(false);
        return b;
    }

    static StackPanel Row(double spacing, params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    static StackPanel Row(params UIElement[] children) => Row(6, children);

    static void Menu(MenuFlyout menu, string label, Action action)
    {
        var option = new MenuFlyoutItem { Text = label };
        option.Click += (_, _) => action();
        menu.Items.Add(option);
    }

    PlaybackView(AppServices services, IReadOnlyList<DownloadTask> items, int start)
    {
        this.services = services;
        this.items = items;
        index = start;
        audio = OmniDomainLogic.ResolveMediaViewKind(items[index]) == MediaViewKind.Audio;
        NativeShellHelper.ConfigureFlyout(playlist);
        NativeShellHelper.ConfigureFlyout(tracks);
        Content = root;
        IsTabStop = true;

        closeBtn = OverlayBtn(new SemanticInlineInputActionIcon { HasInput = true, IconSize = 15 }, Close, "MediaClose", "关闭");
        toggleBtn = new Button
        {
            Content = play,
            VerticalAlignment = VerticalAlignment.Center
        };
        Identify(toggleBtn, "MediaToggle");
        Localized.SetToolTip(toggleBtn, "播放/暂停");
        Localized.SetName(toggleBtn, "播放/暂停");
        toggleBtn.Click += (_, _) => Toggle();

        Identify(volume, "MediaVolumeSlider");
        Localized.SetName(volume, "音量");
        Identify(seek, "MediaSeek");
        Localized.SetName(seek, "播放进度");

        engine = new MpvEngine(DispatcherQueue, audio);
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key == VirtualKey.Space) e.Handled = true;
        };
        if (audio) BuildAudio();
        else BuildVideo();

        engine.Changed += Changed;
        seek.ValueChanged += (_, e) => { if (!updating) engine.Set("time-pos", e.NewValue); };
        volume.ValueChanged += (_, e) =>
        {
            if (e.NewValue > 0) muted = false;
            engine.Set("volume", e.NewValue);
        };
        Loaded += FirstLoad;
    }

    void FirstLoad(object sender, RoutedEventArgs args)
    {
        Loaded -= FirstLoad;
        if (audio)
        {
            if (popup == null && !transitionDeferredPlayback) Focus(FocusState.Programmatic);
            Load(index);
        }
        else StartVideo();
    }

    public void PrepareForEnterTransition()
    {
        if (disposed) return;
        transitionDeferredPlayback = true;
        idle?.Stop();
        if (!audio && !hasFirstVideoFrame)
        {
            if (surface is not null) surface.Opacity = 0;
            var currentItem = index >= 0 && index < items.Count ? items[index] : null;
            if (currentItem is not null && !string.IsNullOrWhiteSpace(currentItem.LocalFilePath) && File.Exists(currentItem.LocalFilePath))
            {
                _videoPosterRequestedGen = loadGeneration;
                _ = TryUpgradeVideoFirstFramePosterAsync(currentItem.LocalFilePath!, loadGeneration);
            }
        }
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = false;
        }
    }

    public void OnEnterPlaybackThresholdReached()
    {
        if (disposed || transitionClosing) return;
        transitionDeferredPlayback = false;
        engine.Command("set", "pause", "no");
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = true;
        }
    }

    public void CompleteEnterTransition()
    {
        if (disposed || transitionClosing) return;
        transitionDeferredPlayback = false;
        RevealVideoSurfaceIfNeeded();
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = true;
        }
        if (popup == null) Focus(FocusState.Programmatic);
        idle?.Start();
    }

    public void PrepareForExitTransition()
    {
        if (disposed) return;
        transitionClosing = true;
        transitionDeferredPlayback = false;
        idle?.Stop();
        hudTimer?.Stop();
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = false;
        }
        // 退场期间保留当前画面帧但停止音画继续播放发声；若存在海报/首帧则切回安全静态层防 SwapChain 透明穿透
        engine.Set("volume", 0);
        engine.Command("set", "pause", "yes");
        if (!audio && (videoPosterImage?.Source ?? transitionCoverPoster) is { } exitPoster)
        {
            if (videoPosterImage is not null)
            {
                videoPosterImage.Source ??= exitPoster;
                videoPosterImage.Visibility = Visibility.Visible;
            }
            if (surface is not null)
            {
                surface.Opacity = 0;
            }
        }
    }

    internal bool HandleWindowEscape()
    {
        if (disposed || transitionClosing) return false;
        if (previous != null) Fullscreen();
        else Close();
        return true;
    }

    public void SetTransitionCoverPoster(ImageSource? source)
    {
        transitionCoverPoster = source;
        if (source is null) return;
        if (audio)
        {
            if (cover.Source is null)
            {
                cover.Source = source;
                UpdateAudioCoverVisibility(true);
            }
            return;
        }
        if (videoPosterImage is not null)
        {
            videoPosterImage.Source = source;
            videoPosterImage.Visibility = Visibility.Visible;
            if (surface is not null && !hasFirstVideoFrame)
            {
                surface.Opacity = 0;
            }
        }
    }

    void Repeat() => engine.Command("set", "loop-file", loop ? "inf" : "no");

    void Toggle()
    {
        if (duration > 0 && position >= duration - .15)
        {
            engine.Set("time-pos", 0);
            paused = true;
        }
        engine.Command("set", "pause", paused ? "no" : "yes");
    }

    void ToggleMute()
    {
        if (!muted)
        {
            volumeBeforeMute = volume.Value > 0 ? volume.Value : 100;
            muted = true;
            volume.Value = 0;
        }
        else
        {
            muted = false;
            volume.Value = volumeBeforeMute > 0 ? volumeBeforeMute : 100;
        }
    }

    void Step(int delta) => Load((index + items.Count + delta) % items.Count);

    async void Load(int n)
    {
        try
        {
            if (disposed) return;
            index = n;
            var gen = ++loadGeneration;
            if (!audio && videoHost == 0) return;
            var item = items[n];
            videoInfo = null;
            title.Text = string.IsNullOrWhiteSpace(item.Title) ? Path.GetFileName(item.LocalFilePath) ?? string.Empty : item.Title;
            artist.Text = string.IsNullOrWhiteSpace(item.Author) ? services.Loc.T(audio ? "本地音频" : "本地视频") : item.Author;
            miniTitle.Content = title.Text;
            cover.Source = null;
            position = duration = 0;
            UpdateAudioClockTexts();
            if (!audio) UpdateDetails();
            else SyncAudioPlaylistSelection();

            engine.Command("loadfile", File.Exists(item.LocalFilePath) ? item.LocalFilePath! : services.ApiClient.BuildAbsoluteUrl($"/api/tasks/{Uri.EscapeDataString(item.Id)}/view"), "replace");
            engine.Command("set", "pause", transitionDeferredPlayback ? "yes" : "no");
            if (!audio && !hasFirstVideoFrame && File.Exists(item.LocalFilePath))
            {
                _ = TryUpgradeVideoFirstFramePosterAsync(item.LocalFilePath!, gen);
            }
            if (audio)
            {
                var (bitmap, bytes) = await NativeShellHelper.LoadImageWithBytesAsync(item.ThumbnailUrl, 400, taskId: item.Id);
                if (!disposed && index == n && gen == loadGeneration)
                {
                    cover.Source = bitmap;
                    UpdateAudioCoverVisibility(bitmap is not null);
                    await UpdateAudioAmbientBackdropAsync(bytes, gen);
                }
            }
        }
        catch (Exception ex) { AppServices.WriteCrashLog("Playback.Load", ex); }
    }

    static string Time(double value) => TimeSpan.FromSeconds(Math.Clamp(value, 0, 359999)).ToString(value >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss");

    void Changed(string key, double value)
    {
        if (disposed) return;
        switch (key)
        {
            case "time-pos":
                if (!transitionDeferredPlayback && value > 0.01) RevealVideoSurfaceIfNeeded();
                position = value;
                break;
            case "duration":
                duration = value;
                break;
            case "pause": paused = value != 0; play.IsPlaying = miniPlay.IsPlaying = !paused; return;
            case "eof-reached": if (value == 1 && !loop && index + 1 < items.Count) Step(1); return;
            case "error":
                RevealVideoSurfaceIfNeeded();
                services.MainVm.Notify(services.Loc.T("播放失败"), InfoBarSeverity.Error);
                return;
            default: return;
        }
        updating = true;
        seek.Maximum = Math.Max(1, duration);
        seek.Value = Math.Clamp(position, 0, seek.Maximum);
        updating = false;
        clock.Text = Time(position) + " / " + Time(duration);
        if (audio) UpdateAudioClockTexts();
    }

    static readonly ConditionalWeakTable<Slider, HairlineSliderState> HairlineSliders = new();

    /// <summary>保持 Slider 在 Viewbox 内的模板与事件仅初始化一次，后续调色板刷新只原地修改画刷颜色</summary>
    sealed class HairlineSliderState
    {
        readonly Slider _slider;
        readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
        readonly SolidColorBrush _trackBrush = new(Colors.Transparent);
        readonly SolidColorBrush _trackHoverBrush = new(Colors.Transparent);
        readonly SolidColorBrush _activeBrush = new(Colors.Transparent);
        readonly SolidColorBrush _thumbBrush = new(Colors.Transparent);
        readonly List<FrameworkElement> _rail = new();
        readonly Border? _hoverBubble;
        readonly TextBlock? _hoverLabel;
        readonly Func<double, string>? _formatTime;
        readonly FrameworkElement? _rootFrame;
        FrameworkElement? _thumb;
        bool _partsStyled;

        public HairlineSliderState(Slider slider, Border? hoverBubble, TextBlock? hoverLabel,
            Func<double, string>? formatTime, FrameworkElement? rootFrame)
        {
            _slider = slider;
            _hoverBubble = hoverBubble;
            _hoverLabel = hoverLabel;
            _formatTime = formatTime;
            _rootFrame = rootFrame;

            slider.UseSystemFocusVisuals = false;
            ApplyDictionary(slider.Resources);
            foreach (var themeKey in new[] { "Light", "Default" })
            {
                if (!slider.Resources.ThemeDictionaries.TryGetValue(themeKey, out var obj) || obj is not ResourceDictionary themeDict)
                {
                    themeDict = new ResourceDictionary();
                    slider.Resources.ThemeDictionaries[themeKey] = themeDict;
                }
                ApplyDictionary(themeDict);
            }

            slider.Loaded += (_, _) => StyleSliderPartsOnce();
            slider.PointerEntered += (_, _) => HoverTrack(true);
            slider.PointerExited += (_, _) => HoverTrack(false);
            if (_hoverBubble is not null && _hoverLabel is not null && _formatTime is not null && _rootFrame is not null)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(_hoverBubble, true);
                slider.PointerMoved += (_, e) =>
                {
                    var ratio = Math.Clamp(e.GetCurrentPoint(_slider).Position.X / Math.Max(1, _slider.ActualWidth), 0, 1);
                    _hoverLabel.Text = _formatTime(ratio);
                    var x = Math.Clamp(e.GetCurrentPoint(_rootFrame).Position.X - 28, 12, Math.Max(12, _rootFrame.ActualWidth - 76));
                    ElementCompositionPreview.GetElementVisual(_hoverBubble).Properties.InsertVector3("Translation", new((float)x, 0, 0));
                };
            }
            if (slider.IsLoaded) StyleSliderPartsOnce();
        }

        public void UpdateColors(Color activeColor, Color trackColor, Color thumbColor)
        {
            _trackBrush.Color = trackColor;
            _trackHoverBrush.Color = Color.FromArgb((byte)Math.Min(255, trackColor.A + 38), trackColor.R, trackColor.G, trackColor.B);
            _activeBrush.Color = activeColor;
            _thumbBrush.Color = thumbColor;
        }

        void ApplyDictionary(ResourceDictionary dict)
        {
            dict["SliderContainerBackground"] = _transparentBrush;
            dict["SliderContainerBackgroundPointerOver"] = _transparentBrush;
            dict["SliderContainerBackgroundPressed"] = _transparentBrush;
            dict["SliderContainerBackgroundDisabled"] = _transparentBrush;
            dict["SliderTrackFill"] = _trackBrush;
            dict["SliderTrackFillPointerOver"] = _trackHoverBrush;
            dict["SliderTrackFillPressed"] = _trackHoverBrush;
            dict["SliderTrackValueFill"] = _activeBrush;
            dict["SliderTrackValueFillPointerOver"] = _activeBrush;
            dict["SliderTrackValueFillPressed"] = _activeBrush;
            dict["SliderThumbBackground"] = _thumbBrush;
            dict["SliderThumbBackgroundPointerOver"] = _thumbBrush;
            dict["SliderThumbBackgroundPressed"] = _thumbBrush;
            dict["SliderInnerThumbBackground"] = _thumbBrush;
            dict["SliderInnerThumbBackgroundPointerOver"] = _thumbBrush;
            dict["SliderInnerThumbBackgroundPressed"] = _thumbBrush;
        }

        void StyleSliderPartsOnce()
        {
            if (_partsStyled) return;
            if (VisualTreeHelper.GetChildrenCount(_slider) == 0 ||
                VisualTreeHelper.GetChild(_slider, 0) is not FrameworkElement template) return;

            _partsStyled = true;
            _rail.Clear();
            _thumb = null;
            if (template.FindName("SliderContainer") is Panel container)
            {
                container.Background = _transparentBrush;
            }
            foreach (var name in new[] { "HorizontalTrackRect", "HorizontalDecreaseRect" })
            {
                if (template.FindName(name) is FrameworkElement line)
                {
                    line.Height = 2.5;
                    _rail.Add(line);
                }
            }
            if (template.FindName("HorizontalThumb") is Thumb t)
            {
                _thumb = t;
                t.Background = _thumbBrush;
                t.Width = 14;
                t.Height = 14;
                t.Template = (ControlTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                    "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"Thumb\">" +
                    "<Border Width=\"14\" Height=\"14\" CornerRadius=\"7\" Background=\"{TemplateBinding Background}\"/></ControlTemplate>");
                var tv = ElementCompositionPreview.GetElementVisual(t);
                tv.CenterPoint = new(7f, 7f, 0f);
                tv.Scale = new(0.68f, 0.68f, 1f);
            }
        }

        void HoverTrack(bool over)
        {
            if (_hoverBubble is not null) Motion.SetVisible(_hoverBubble, over);
            foreach (var line in _rail)
            {
                var visual = ElementCompositionPreview.GetElementVisual(line);
                visual.CenterPoint = new(0, 1.25f, 0);
                var scale = new System.Numerics.Vector3(1, over ? 1.85f : 1f, 1);
                if (!Motion.Enabled) { visual.Scale = scale; continue; }
                using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                animation.InsertKeyFrame(1, scale);
                animation.Duration = TimeSpan.FromMilliseconds(125);
                visual.StartAnimation("Scale", animation);
            }
            if (_thumb is not null)
            {
                var tv = ElementCompositionPreview.GetElementVisual(_thumb);
                tv.CenterPoint = new((float)(_thumb.ActualWidth * 0.5), (float)(_thumb.ActualHeight * 0.5), 0);
                var target = new System.Numerics.Vector3(over ? 0.92f : 0.68f, over ? 0.92f : 0.68f, 1f);
                if (!Motion.Enabled) { tv.Scale = target; return; }
                using var anim = tv.Compositor.CreateVector3KeyFrameAnimation();
                anim.InsertExpressionKeyFrame(0, "this.StartingValue");
                anim.InsertKeyFrame(1, target);
                anim.Duration = TimeSpan.FromMilliseconds(125);
                tv.StartAnimation("Scale", anim);
            }
        }
    }

    /// <summary>将标准 WinUI Slider 定制为极简无界风格的纤细发光轨迹与精致纯净圆形滑块。</summary>
    static void ConfigureHairlineSlider(Slider slider, Color activeColor, Color trackColor, Color thumbColor,
        Border? hoverBubble = null, TextBlock? hoverLabel = null, Func<double, string>? formatTime = null, FrameworkElement? rootFrame = null)
    {
        var state = HairlineSliders.GetValue(slider, s => new HairlineSliderState(s, hoverBubble, hoverLabel, formatTime, rootFrame));
        state.UpdateColors(activeColor, trackColor, thumbColor);
    }

    internal FrameworkElement Mini()
    {
        if (miniBar is not null) return miniBar;
        var nextBtn = Btn(new SemanticSkipTrackIcon { IconSize = 14 }, () => Step(1));
        var closeMiniBtn = Btn(new SemanticInlineInputActionIcon { HasInput = true, IconSize = 14 }, Close);
        var playMiniBtn = Btn(miniPlay, Toggle);
        playMiniBtn.Width = playMiniBtn.Height = 32;
        playMiniBtn.CornerRadius = new CornerRadius(6);
        miniTitle.Style = (Style)Application.Current.Resources["OmniSubtleTextButtonStyle"];
        miniTitle.BorderThickness = new Thickness(0);
        miniTitle.Padding = new Thickness(10, 4, 10, 4);

        var row = Row(4, miniTitle, playMiniBtn, nextBtn, closeMiniBtn);
        miniTitle.Click += Return;
        return miniBar = new Border
        {
            Child = row,
            Style = (Style)Application.Current.Resources["MediaGlassPlate"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 5, 8, 5)
        };
    }

    void Return(object sender, RoutedEventArgs args)
    {
        if (disposed) return;
        services.SetMiniPlayback(null);
        services.ShowWorkspace(this);
    }

    void Popout()
    {
        if (popup != null) return;
        if (previous != null) Fullscreen();
        if (popoutBtn is not null) popoutBtn.Visibility = Visibility.Collapsed;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        popup = new Window { Title = title.Text, SystemBackdrop = new MicaBackdrop() };
        services.RegisterSecondaryWindow(popup);
        reparenting = true;
        try { services.DetachPlayback(this); }
        finally { reparenting = false; }
        popup.Content = this;
        if (!audio)
        {
            void OnPopoutLoaded(object sender, RoutedEventArgs e)
            {
                Loaded -= OnPopoutLoaded;
                RebindVideoAfterReparent();
            }
            Loaded += OnPopoutLoaded;
        }
        popup.AppWindow.Resize(audio ? new SizeInt32((int)(400 * scale), (int)(540 * scale)) : new SizeInt32((int)(1040 * scale), (int)(680 * scale)));
        ApplyPopupTheme();
        services.MainVm.ThemeAppearanceChanged += ThemeChanged;
        popup.Closed += (_, _) => { previous = null; Dispose(); };
        popup.Activate();
    }

    void ThemeChanged(object? sender, (string Theme, bool PureBlack) args)
    {
        ApplyPopupTheme();
        if (audio) RefreshAudioThemePalette();
    }

    void ApplyPopupTheme()
    {
        if (popup == null) return;
        var state = services.LocalState.Current;
        NativeShellHelper.ApplyThemeAndTitleBarColors(popup, state.Theme, state.UsePureBlackDarkMode, state.AccentColor,
            BackdropStyleLogic.NormalizeVisibleStyle(state.BackdropStyle), enableBackdrop: true);
    }

    void Close()
    {
        if (disposed) return;
        if (popup is null && services.RequestAnimatedCloseWorkspace(this, () =>
            {
                try
                {
                    services.SetMiniPlayback(null);
                }
                finally { Dispose(); }
            }))
        {
            return;
        }
        ForceCloseImmediate();
    }

    void ForceCloseImmediate()
    {
        if (disposed) return;
        transitionClosing = true;
        try
        {
            services.DetachPlayback(this);
            services.SetMiniPlayback(null);
            popup?.Close();
        }
        finally { Dispose(); }
    }

    // Disconnect the native swap chain while its XAML panel is still in the live tree.
    internal void BeforeWorkspaceDetach()
    {
        if (audio) return;
        if (previous != null)
        {
            try { Fullscreen(); }
            catch (Exception ex) { AppServices.WriteCrashLog("Playback.ExitFullscreen", ex); }
        }
        if (videoHost == 0) return;
        if (!reparenting)
        {
            videoHost = 0;
        }
        try
        {
            if (Bind(0) == 0) UiHangWatchdog.Record("workspace", "swapchain-detach-failed");
        }
        catch (Exception ex) { AppServices.WriteCrashLog("Playback.Unbind", ex); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Loaded -= FirstLoad;
        miniTitle.Click -= Return;
        miniBar = null;
        services.MainVm.ThemeAppearanceChanged -= ThemeChanged;
        ActualThemeChanged -= Audio_ActualThemeChanged;
        idle?.Stop();
        hudTimer?.Stop();
        idle = null;
        hudTimer = null;
        BeforeWorkspaceDetach();
        if (active == this) active = null;
        services.Loc.LanguageChanged -= VideoLanguageChanged;
        services.Loc.LanguageChanged -= AudioLanguageChanged;
        engine.Metadata -= MetadataChanged;
        engine.Tracks -= SetTracks;
        engine.Changed -= Changed;
        engine.Dispose();
        popup = null;
        transitionCoverPoster = null;
    }
}

internal sealed class SemanticMusicNoteIcon : SemanticIconBase
{
    protected override void OnSettleImmediate() { }
    public SemanticMusicNoteIcon()
    {
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.5, 11), (5.5, 3.9), (13.5, 2.3), (13.5, 10)))));
        foreach (var (x, y) in new[] { (3.7, 12.0), (11.7, 10.5) })
            IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false,
                (x - 1.8, y), (x - 1.2, y - 1.2), (x + 0.7, y - 1.6), (x + 1.8, y - 1), (x + 1.8, y + 0.3), (x + 0.7, y + 1.3), (x - 1, y + 1.4), (x - 1.8, y + 0.6)))));
    }
}
