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
    readonly Slider seek = new() { Maximum = 1, MinWidth = 96, StepFrequency = .01, IsThumbToolTipEnabled = false };
    readonly Slider volume = new() { Minimum = 0, Maximum = 150, Value = 100, Width = 148 };
    readonly Image cover = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    readonly SemanticPlayPauseIcon play = new(), miniPlay = new();
    readonly Button miniTitle = new() { MaxWidth = 230 };
    readonly bool audio;
    readonly Flyout playlist = new();
    ListView? queueList;
    readonly PlaybackTimeline timeline = new();
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer seekTimer;
    Action? revealControls;
    readonly MenuFlyout tracks = new();
    readonly Button closeBtn;
    readonly Button toggleBtn;
    Button? popoutBtn;
    Window? popup;
    Border? miniBar;
    Image? miniCoverImage;
    Border? miniCoverFrame;
    SemanticMusicNoteIcon? miniNoteIcon;
    Button? miniNextBtn;
    Grid? miniProgressHost;
    Microsoft.UI.Composition.SpriteVisual? miniProgressVisual;
    Microsoft.UI.Composition.SpriteVisual? miniProgressTrackVisual;
    Microsoft.UI.Composition.CompositionColorBrush? miniProgressBrush;
    Microsoft.UI.Composition.CompositionColorBrush? miniProgressTrackBrush;
    int index, loadGeneration, pendingStepDirection;
    bool paused, updating, loop, muted, disposed, reparenting;
    bool enterMorphActive, playbackThresholdReached, firstVideoFramePresented;
    bool transitionDeferredPlayback, transitionClosing, narrowClock;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? videoResumeSafetyTimer;
    double position => timeline.Position;
    double duration => timeline.Duration;
    double cacheDuration, volumeBeforeMute = 100;
    (int Position, int Duration) displayedSeconds = (-1, -1);
    FrameworkElement? transitionMediaLayer;
    readonly List<FrameworkElement> transitionChromeElements = new();
    readonly List<ChromeTransitionSpec> transitionChromeSpecs = new();
    ImageSource? transitionCoverPoster;

    internal Task Released => engine.Completion;
    internal string MediaKind => audio ? "audio" : "video";
    internal bool BackgroundAudio => audio && !disposed && popup == null && !transitionClosing;

    public FrameworkElement TransitionMediaLayer => transitionMediaLayer ?? root;
    public IReadOnlyList<FrameworkElement> TransitionChromeElements => transitionChromeElements;
    public IReadOnlyList<ChromeTransitionSpec> TransitionChromeSpecs =>
        transitionChromeSpecs.Count > 0
            ? transitionChromeSpecs
            : transitionChromeElements.Select(el => new ChromeTransitionSpec(el, new System.Numerics.Vector3(0f, 8f, 0f))).ToArray();
    public CornerRadius HeroTargetCornerRadius => audio
        ? (hasIrregularAlpha ? new CornerRadius(0) : new CornerRadius(8))
        : new CornerRadius(0);
    public Stretch HeroImageStretch => Stretch.UniformToFill;
    public FrameworkElement? TransitionHeroRealElement => audio ? audioArtCard : videoStageLayer;
    public bool CanTakeOverHeroOnExit => audio && cover.Source is not null;

    public void PrepareHeroElementForTakeover(bool exitMode)
    {
        if (audio && audioArtCard is not null)
        {
            try
            {
                var av = ElementCompositionPreview.GetElementVisual(audioArtCard);
                av.StopAnimation("Opacity");
                av.Opacity = exitMode ? 0f : 1f;
            }
            catch { }
        }
    }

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
            var (maxArtW, maxArtH) = ComputeAvailableAudioCoverBounds(w, h);
            var (artW, artH) = MotionProfile.MediaAudioCoverSize(coverPixelWidth, coverPixelHeight, maxArtW, maxArtH, 212.0);
            var estX = (w - artW) * 0.5;
            var estY = Math.Max(48.0, (h - artH - 188.0) * 0.5);
            return new Windows.Foundation.Rect(estX, estY, artW, artH);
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
            var shortcut = id switch
            {
                "MediaNext" => "Ctrl + →",
                "MediaPrevious" => "Ctrl + ←",
                "MediaFullscreen" => "F",
                "MediaVolume" => "↑ ↓  ·  M",
                "MediaVolumeMute" => "M",
                "MediaClose" => "Esc",
                _ => null
            };
            if (shortcut is null) Localized.SetToolTip(b, tipKey);
            else SetShortcutTip(b, tipKey, shortcut);
            Localized.SetName(b, tipKey);
        }
        AttachMediaControlMotion(b, hoverScale: 1.055f, pressScale: 0.91f);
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
        AttachMediaControlMotion(b, hoverScale: 1.055f, pressScale: 0.91f);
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
        ConfigurePlaylist();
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
        SetShortcutTip(toggleBtn, "播放/暂停", "Space  ·  K");
        Localized.SetName(toggleBtn, "播放/暂停");
        toggleBtn.Click += (_, _) => Toggle();

        Identify(volume, "MediaVolumeSlider");
        Localized.SetName(volume, "音量");
        Identify(seek, "MediaSeek");
        Localized.SetName(seek, "播放进度");

        var state = services.LocalState.Current;
        volumeBeforeMute = state.PlaybackVolume is > 0 and <= 150 ? state.PlaybackVolume : 100;
        muted = state.PlaybackMuted;
        volume.Value = muted ? 0 : volumeBeforeMute;
        engine = new MpvEngine(DispatcherQueue, audio);
        engine.Set("volume", volume.Value);
        seekTimer = DispatcherQueue.CreateTimer();
        seekTimer.Interval = TimeSpan.FromMilliseconds(85);
        seekTimer.IsRepeating = false;
        seekTimer.Tick += (_, _) => CommitSeek();
        PreviewKeyDown += HandlePlaybackKey;
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key == VirtualKey.Space) e.Handled = true;
        };
        if (audio) BuildAudio();
        else BuildVideo();

        engine.Changed += Changed;
        seek.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => timeline.Dragging = true), true);
        seek.AddHandler(PointerReleasedEvent, new PointerEventHandler(EndDrag), true);
        seek.AddHandler(PointerCanceledEvent, new PointerEventHandler(EndDrag), true);
        seek.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(EndDrag), true);
        seek.ValueChanged += (_, e) =>
        {
            if (!updating) RequestSeek(e.NewValue);
        };
        volume.ValueChanged += (_, e) =>
        {
            if (disposed || transitionClosing) return;
            muted = e.NewValue <= 0;
            if (!muted) volumeBeforeMute = e.NewValue;
            engine.Set("volume", e.NewValue);
            services.LocalState.UpdateAndSave(s =>
            {
                s.PlaybackVolume = volumeBeforeMute;
                s.PlaybackMuted = muted;
            });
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
        enterMorphActive = true;
        playbackThresholdReached = false;
        transitionClosing = false;
        // 仅在首次冷启动加载前延后起播；从底栏迷你条返回全屏时保留当前播放/暂停状态
        if (loadGeneration == 0)
        {
            transitionDeferredPlayback = true;
        }
        idle?.Stop();
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = false;
        }
    }

    public void OnEnterPlaybackThresholdReached()
    {
        if (disposed || transitionClosing) return;
        playbackThresholdReached = true;
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = true;
        }
        if (audio)
        {
            if (transitionDeferredPlayback)
            {
                transitionDeferredPlayback = false;
                engine.Command("set", "pause", "no");
            }
        }
        else
        {
            TryResumeVideoAfterFirstFrame();
        }
    }

    public void CompleteEnterTransition()
    {
        if (disposed || transitionClosing) return;
        enterMorphActive = false;
        playbackThresholdReached = true;
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = true;
        }
        if (audio)
        {
            transitionDeferredPlayback = false;
            OnAudioEnterTransitionCompleted();
        }
        else
        {
            TryResumeVideoAfterFirstFrame();
        }
        if (popup == null) Focus(FocusState.Programmatic);
        idle?.Start();
    }

    void TryResumeVideoAfterFirstFrame(bool forceTimeout = false)
    {
        if (disposed || transitionClosing || audio || !playbackThresholdReached || !transitionDeferredPlayback) return;
        if (!firstVideoFramePresented && !forceTimeout)
        {
            if (videoResumeSafetyTimer is null)
            {
                videoResumeSafetyTimer = DispatcherQueue.CreateTimer();
                videoResumeSafetyTimer.Interval = TimeSpan.FromMilliseconds(220);
                videoResumeSafetyTimer.IsRepeating = false;
                videoResumeSafetyTimer.Tick += (_, _) =>
                {
                    videoResumeSafetyTimer?.Stop();
                    videoResumeSafetyTimer = null;
                    TryResumeVideoAfterFirstFrame(forceTimeout: true);
                };
                videoResumeSafetyTimer.Start();
            }
            return;
        }
        videoResumeSafetyTimer?.Stop();
        videoResumeSafetyTimer = null;
        transitionDeferredPlayback = false;
        engine.Command("set", "pause", "no");
    }

    public void PrepareForExitTransition()
    {
        if (disposed) return;
        enterMorphActive = false;
        transitionClosing = true;
        seekTimer.Stop();
        transitionDeferredPlayback = false;
        videoResumeSafetyTimer?.Stop();
        videoResumeSafetyTimer = null;
        canvasClickTimer?.Stop();
        canvasClickTimer = null;
        idle?.Stop();
        hudTimer?.Stop();
        if (videoHudBorder is not null) videoHudBorder.Visibility = Visibility.Collapsed;
        if (centerPlayBadge is not null) centerPlayBadge.Visibility = Visibility.Collapsed;
        if (audioPlaceholderIcon is not null) audioPlaceholderIcon.IsPlaying = false;
        foreach (var chrome in transitionChromeElements)
        {
            chrome.IsHitTestVisible = false;
        }
        // 保留暂停帧，缩略图由工作区动画逐渐覆盖，避免瞬间跳回海报。
        engine.Set("volume", 0);
        engine.Command("set", "pause", "yes");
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
            if (source is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bmp &&
                bmp.PixelWidth > 0 && bmp.PixelHeight > 0 && coverPixelWidth <= 0)
            {
                coverPixelWidth = bmp.PixelWidth;
                coverPixelHeight = bmp.PixelHeight;
            }
            if (cover.Source is null)
            {
                cover.Source = source;
                UpdateAudioCoverVisibility(true);
            }
            ApplyAudioCoverPresentation();
            return;
        }
        if (videoPosterImage is not null)
        {
            videoPosterImage.Source = source;
            videoPosterImage.Visibility = Visibility.Visible;
        }
    }

    void Repeat() => engine.Command("set", "loop-file", loop ? "inf" : "no");

    void Toggle()
    {
        if (duration > 0 && position >= duration - .15)
        {
            RequestSeek(0);
            CommitSeek();
            paused = true;
        }
        engine.Command("set", "pause", paused ? "no" : "yes");
    }

    void ToggleMute() => volume.Value = muted ? volumeBeforeMute : 0;

    void Step(int delta)
    {
        pendingStepDirection = delta == 0 ? 1 : delta;
        Load((index + items.Count + delta) % items.Count);
    }

    async void Load(int n)
    {
        try
        {
            if (disposed) return;
            index = n;
            var gen = ++loadGeneration;
            var stepDir = pendingStepDirection;
            pendingStepDirection = 0;
            if (!audio && videoHost == 0) return;
            var item = items[n];
            videoInfo = null;
            title.Text = string.IsNullOrWhiteSpace(item.Title) ? Path.GetFileName(item.LocalFilePath) ?? string.Empty : item.Title;
            artist.Text = string.IsNullOrWhiteSpace(item.Author) ? services.Loc.T(audio ? "本地音频" : "本地视频") : item.Author;
            miniTitle.Content = title.Text;
            var openingCover = audio && gen == 1 ? transitionCoverPoster : null;
            if (audio)
            {
                UpdateAudioSpecLine(item, null);
                if (gen == 1)
                {
                    coverPixelWidth = openingCover is Microsoft.UI.Xaml.Media.Imaging.BitmapSource ob && ob.PixelWidth > 0 ? ob.PixelWidth : 0;
                    coverPixelHeight = openingCover is Microsoft.UI.Xaml.Media.Imaging.BitmapSource ob2 && ob2.PixelHeight > 0 ? ob2.PixelHeight : 0;
                    hasIrregularAlpha = false;
                    cover.Source = openingCover;
                    UpdateAudioCoverVisibility(cover.Source is not null);
                    ApplyAudioCoverPresentation();
                }
                else
                {
                    // 切歌时先保留旧封面，待新封面异步就绪后再做 240ms 交叉溶解，消除切歌白闪
                    if (stepDir != 0)
                    {
                        PlayAudioTrackSwapAnimation(stepDir);
                    }
                }
                SyncMiniCover();
            }
            else
            {
                firstVideoFramePresented = false;
                cover.Source = openingCover;
                ResetVideoStageForLoad();
                UpdateVideoHeader();
            }
            seekTimer.Stop();
            timeline.Reset();
            cacheDuration = 0;
            SyncTimeline();
            if (queueList is not null) queueList.SelectedIndex = index;
            if (popup is not null) popup.Title = title.Text;
            if (!audio) UpdateDetails();
            else SyncAudioPlaylistSelection();

            engine.Command("loadfile", File.Exists(item.LocalFilePath) ? item.LocalFilePath! : services.ApiClient.BuildAbsoluteUrl($"/api/tasks/{Uri.EscapeDataString(item.Id)}/view"), "replace");
            engine.Command("set", "pause", transitionDeferredPlayback ? "yes" : "no");
            if (audio)
            {
                byte[]? warmBytes = null;
                if (NativeShellHelper.TryGetCachedMediaBytes(item.ThumbnailUrl, item.Id, out var cachedBytes))
                {
                    warmBytes = cachedBytes;
                    await UpdateAudioAmbientBackdropAsync(cachedBytes, gen, animateBackdrop: gen > 1);
                }

                var (bitmap, bytes) = await NativeShellHelper.LoadImageWithBytesAsync(item.ThumbnailUrl, 400, taskId: item.Id);
                if (!disposed && index == n && gen == loadGeneration)
                {
                    var resolved = bitmap ?? (gen == 1 ? openingCover : null);
                    SetResolvedAudioCover(resolved, animateCrossfade: gen > 1);

                    if (bytes is null || warmBytes is null || !ReferenceEquals(bytes, warmBytes) && bytes.Length != warmBytes.Length)
                    {
                        await UpdateAudioAmbientBackdropAsync(bytes, gen, animateBackdrop: gen > 1 || warmBytes is not null);
                    }
                    else
                    {
                        ApplyAudioCoverPresentation();
                    }
                }
            }
        }
        catch (Exception ex) { AppServices.WriteCrashLog("Playback.Load", ex); }
    }

    static string Time(double value)
    {
        var seconds = (int)Math.Clamp(value, 0, 359999);
        return seconds >= 3600
            ? $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60:00}:{seconds % 60:00}";
    }

    void Changed(string key, double value)
    {
        if (disposed || transitionClosing) return;
        switch (key)
        {
            case "time-pos":
                if (!timeline.Report(value, Environment.TickCount64)) return;
                break;
            case "duration":
                timeline.SetDuration(value);
                break;
            case "pause":
                paused = value != 0;
                play.IsPlaying = miniPlay.IsPlaying = !paused;
                if (audio) OnAudioPlaybackPausedChanged();
                else if (!enterMorphActive) revealControls?.Invoke();
                return;
            case "demuxer-cache-duration":
                cacheDuration = Math.Max(0, value);
                UpdateSeekBufferRatio();
                return;
            case "eof-reached":
                if (value == 1 && !loop && index + 1 < items.Count &&
                    (!timeline.IsSeeking(Environment.TickCount64) || position >= duration - .15)) Step(1);
                return;
            case "error":
                services.MainVm.Notify(services.Loc.T("播放失败"), InfoBarSeverity.Error);
                return;
            default: return;
        }
        SyncTimeline();
    }

    void SyncTimeline()
    {
        updating = true;
        try
        {
            if (seek.IsEnabled != (duration > 0)) seek.IsEnabled = duration > 0;
            var maximum = duration > 0 ? duration : 1;
            if (seek.Maximum != maximum) seek.Maximum = maximum;
            if (!timeline.Dragging) seek.Value = position;
        }
        finally { updating = false; }
        UpdateSeekBufferRatio();
        UpdateMiniProgressRatio();
        var seconds = ((int)position, (int)duration);
        if (seconds == displayedSeconds) return;
        displayedSeconds = seconds;
        if (audio) UpdateAudioClockTexts();
        else UpdateVideoClockText();
    }

    void UpdateVideoClockText()
    {
        clock.Text = narrowClock ? Time(position) : $"{Time(position)} / {Time(duration)}";
    }

    void UpdateSeekBufferRatio()
    {
        if (!HairlineSliders.TryGetValue(seek, out var state)) return;
        var ratio = duration > 0 ? Math.Clamp((position + cacheDuration) / duration, 0, 1) : 0;
        state.SetBufferedRatio(ratio);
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
        readonly Func<bool>? _isUpdating;
        FrameworkElement? _thumb;
        Panel? _trackHost;
        Microsoft.UI.Composition.SpriteVisual? _bufferVisual;
        Microsoft.UI.Composition.CompositionColorBrush? _bufferBrush;
        Microsoft.UI.Composition.SpriteVisual? _previewVisual;
        Microsoft.UI.Composition.CompositionColorBrush? _previewBrush;
        Microsoft.UI.Composition.ContainerVisual? _railOverlayContainer;
        double _bufferRatio;
        double _hoverPreviewRatio;
        double _lastAnimatedValue = double.NaN;
        bool _partsStyled;
        bool _hovered;
        bool _dragging;
        bool _bubblePlaced;
        int _bubbleGen;

        public HairlineSliderState(Slider slider, Border? hoverBubble, TextBlock? hoverLabel,
            Func<double, string>? formatTime, FrameworkElement? rootFrame, Func<bool>? isUpdating = null)
        {
            _slider = slider;
            _hoverBubble = hoverBubble;
            _hoverLabel = hoverLabel;
            _formatTime = formatTime;
            _rootFrame = rootFrame;
            _isUpdating = isUpdating;

            // 禁用全局通用 Slider 动画适配器，避免与极简纤细轨条/自定义圆形 Thumb 在 Scale 上冲突抢占
            LivingStatefulControlBehavior.SetEnabled(slider, false);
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

            slider.Loaded += (_, _) =>
            {
                StyleSliderPartsOnce();
                if (_hoverBubble is null && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
                {
                    Motion.Arrive(slider, MotionProfile.Transient, y: 6);
                }
            };
            slider.SizeChanged += (_, _) => UpdateAuxiliaryTrackGeometry();
            slider.Unloaded += (_, _) => DisposeTrackVisuals();
            slider.ValueChanged += OnSliderValueChanged;
            slider.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => { _hovered = true; UpdateInteractiveState(); }), true);
            slider.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => { _hovered = false; UpdateInteractiveState(); }), true);
            slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { _dragging = true; UpdateInteractiveState(); }), true);
            slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { _dragging = false; UpdateInteractiveState(); }), true);
            slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => { _dragging = false; UpdateInteractiveState(); }), true);
            if (_hoverBubble is not null && _hoverLabel is not null && _formatTime is not null && _rootFrame is not null)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(_hoverBubble, true);
                slider.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) => UpdateHoverBubble(e)), true);
            }
            if (slider.IsLoaded) StyleSliderPartsOnce();
        }

        public void SetBufferedRatio(double ratio)
        {
            _bufferRatio = Math.Clamp(ratio, 0, 1);
            UpdateAuxiliaryTrackGeometry();
        }

        void UpdateAuxiliaryTrackGeometry()
        {
            if (_trackHost is null || _bufferVisual is null || _previewVisual is null || _railOverlayContainer is null) return;
            var w = (float)Math.Max(0, _trackHost.ActualWidth);
            var h = (float)Math.Max(0, _trackHost.ActualHeight);
            var cy = Math.Max(0f, (h - 2.5f) * 0.5f);
            _railOverlayContainer.Size = new(w, h);
            _bufferVisual.Offset = new(0f, cy, 0f);
            _bufferVisual.Size = new(w * (float)_bufferRatio, 2.5f);
            _previewVisual.Offset = new(0f, cy, 0f);
            _previewVisual.Size = new(_hovered && !_dragging ? w * (float)_hoverPreviewRatio : 0f, 2.5f);
        }

        void DisposeTrackVisuals()
        {
            if (_trackHost is not null)
            {
                try
                {
                    ElementCompositionPreview.SetElementChildVisual(_trackHost, null);
                    if (_trackHost.Parent is Panel panel) panel.Children.Remove(_trackHost);
                }
                catch { }
            }
            try { _bufferBrush?.Dispose(); } catch { }
            try { _previewBrush?.Dispose(); } catch { }
            try { _bufferVisual?.Dispose(); } catch { }
            try { _previewVisual?.Dispose(); } catch { }
            try { _railOverlayContainer?.Dispose(); } catch { }
            _bufferBrush = null;
            _previewBrush = null;
            _bufferVisual = null;
            _previewVisual = null;
            _railOverlayContainer = null;
            _trackHost = null;
            _partsStyled = false;
        }

        void OnSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var prev = _lastAnimatedValue;
            _lastAnimatedValue = e.NewValue;
            if (double.IsNaN(prev) || _dragging || _isUpdating?.Invoke() == true) return;
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_slider.IsLoaded) return;
            var span = Math.Max(1e-6, _slider.Maximum - _slider.Minimum);
            if (Math.Abs(e.NewValue - prev) / span >= 0.015)
            {
                AnimateSliderStepPulse();
            }
        }

        void AnimateSliderStepPulse()
        {
            StyleSliderPartsOnce();
            if (_thumb is not null)
            {
                var tv = ElementCompositionPreview.GetElementVisual(_thumb);
                tv.CenterPoint = new(7f, 7f, 0f);
                var rest = _dragging ? 1.05f : (_hovered ? 0.96f : 0.68f);
                SemanticPulseHelper.PulseVector3(tv, "Scale", new(1.22f, 1.22f, 1f), new(rest, rest, 1f), 210);
            }
            foreach (var line in _rail)
            {
                var lv = ElementCompositionPreview.GetElementVisual(line);
                lv.CenterPoint = new(0f, 1.25f, 0f);
                var restY = _dragging ? 2.20f : (_hovered ? 1.85f : 1f);
                SemanticPulseHelper.PulseVector3(lv, "Scale", new(1f, Math.Max(restY + 0.35f, 2.35f), 1f), new(1f, restY, 1f), 210);
            }
        }

        void UpdateHoverBubble(PointerRoutedEventArgs e)
        {
            if (_hoverBubble is null || _hoverLabel is null || _formatTime is null || _rootFrame is null) return;
            var ratio = _dragging && _slider.Maximum > 0 ? _slider.Value / _slider.Maximum
                : Math.Clamp(e.GetCurrentPoint(_slider).Position.X / Math.Max(1, _slider.ActualWidth), 0, 1);
            _hoverPreviewRatio = ratio;
            UpdateAuxiliaryTrackGeometry();
            _hoverLabel.Text = _formatTime(ratio);
            var bubbleW = _hoverBubble.ActualWidth > 16 ? _hoverBubble.ActualWidth : 56.0;
            var rootW = _rootFrame.ActualWidth > 32 ? _rootFrame.ActualWidth : 400.0;
            var x = (float)Math.Clamp(e.GetCurrentPoint(_rootFrame).Position.X - bubbleW * 0.5, 12, Math.Max(12, rootW - bubbleW - 12));
            var y = _hoverBubble.VerticalAlignment == VerticalAlignment.Top && _slider.IsLoaded
                ? (float)Math.Max(8.0, _slider.TransformToVisual(_rootFrame).TransformPoint(new Windows.Foundation.Point(0, 0)).Y -
                    (_hoverBubble.ActualHeight > 8 ? _hoverBubble.ActualHeight : 24.0) - ((_hovered || _dragging) ? 8.0 : 2.0))
                : ((_hovered || _dragging) ? -6f : 0f);
            var bv = ElementCompositionPreview.GetElementVisual(_hoverBubble);
            var target = new System.Numerics.Vector3(x, y, 0);
            if (!_bubblePlaced || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                _bubblePlaced = true;
                bv.StopAnimation("Translation");
                bv.Properties.InsertVector3("Translation", target);
            }
            else
            {
                CompositionVectorHelper.AnimateVector3(bv, "Translation", target, Motion.ScaledDuration(MotionProfile.MediaBubbleFollowDuration), MotionProfile.EnterCurve);
            }
        }

        public void UpdateColors(Color activeColor, Color trackColor, Color thumbColor)
        {
            _trackBrush.Color = trackColor;
            _trackHoverBrush.Color = Color.FromArgb((byte)Math.Min(255, trackColor.A + 38), trackColor.R, trackColor.G, trackColor.B);
            _activeBrush.Color = activeColor;
            _thumbBrush.Color = thumbColor;
            if (_bufferBrush is not null) _bufferBrush.Color = Color.FromArgb(62, activeColor.R, activeColor.G, activeColor.B);
            if (_previewBrush is not null) _previewBrush.Color = Color.FromArgb(80, activeColor.R, activeColor.G, activeColor.B);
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
            if (_hoverBubble is not null && template.FindName("HorizontalTrackRect") is FrameworkElement trackRect
                && VisualTreeHelper.GetParent(trackRect) is Panel trackParent && _railOverlayContainer is null)
            {
                _trackHost = new Grid { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
                Grid.SetRow(_trackHost, Grid.GetRow(trackRect));
                Grid.SetColumn(_trackHost, Grid.GetColumn(trackRect));
                Grid.SetColumnSpan(_trackHost, Grid.GetColumnSpan(trackRect));
                var rectIdx = trackParent.Children.IndexOf(trackRect);
                trackParent.Children.Insert(Math.Clamp(rectIdx + 1, 0, trackParent.Children.Count), _trackHost);

                var comp = ElementCompositionPreview.GetElementVisual(_trackHost).Compositor;
                _railOverlayContainer = comp.CreateContainerVisual();
                _bufferBrush = comp.CreateColorBrush(Color.FromArgb(62, _activeBrush.Color.R, _activeBrush.Color.G, _activeBrush.Color.B));
                _previewBrush = comp.CreateColorBrush(Color.FromArgb(80, _activeBrush.Color.R, _activeBrush.Color.G, _activeBrush.Color.B));
                _bufferVisual = comp.CreateSpriteVisual();
                _bufferVisual.Brush = _bufferBrush;
                _previewVisual = comp.CreateSpriteVisual();
                _previewVisual.Brush = _previewBrush;
                _railOverlayContainer.Children.InsertAtTop(_bufferVisual);
                _railOverlayContainer.Children.InsertAtTop(_previewVisual);
                ElementCompositionPreview.SetElementChildVisual(_trackHost, _railOverlayContainer);
                UpdateAuxiliaryTrackGeometry();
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

        void UpdateInteractiveState()
        {
            var active = _hovered || _dragging;
            var dur = Motion.ScaledDuration(active ? 160 : 140);
            var curve = active ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
            UpdateAuxiliaryTrackGeometry();

            if (_hoverBubble is not null)
            {
                var gen = ++_bubbleGen;
                var bv = ElementCompositionPreview.GetElementVisual(_hoverBubble);
                var bw = _hoverBubble.ActualWidth > 16 ? (float)_hoverBubble.ActualWidth : 56f;
                var bh = _hoverBubble.ActualHeight > 8 ? (float)_hoverBubble.ActualHeight : 24f;
                bv.CenterPoint = new System.Numerics.Vector3(bw * 0.5f, bh, 0f);
                var popDur = Motion.ScaledDuration(MotionProfile.MediaBubblePopDuration);
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
                {
                    bv.StopAnimation("Opacity");
                    bv.StopAnimation("Scale");
                    bv.Opacity = active ? 1f : 0f;
                    bv.Scale = System.Numerics.Vector3.One;
                    _hoverBubble.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                    if (!active) _bubblePlaced = false;
                }
                else if (active)
                {
                    var wasCollapsed = _hoverBubble.Visibility == Visibility.Collapsed;
                    _hoverBubble.Visibility = Visibility.Visible;
                    if (wasCollapsed)
                    {
                        bv.Opacity = 0f;
                        bv.Scale = new System.Numerics.Vector3(0.92f, 0.92f, 1f);
                    }
                    CompositionVectorHelper.AnimateScalar(bv, "Opacity", 1f, popDur, MotionProfile.EnterCurve);
                    CompositionVectorHelper.AnimateVector3(bv, "Scale", System.Numerics.Vector3.One, popDur, MotionProfile.EnterCurve);
                }
                else if (_hoverBubble.Visibility == Visibility.Visible)
                {
                    var batch = bv.Compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
                    batch.Completed += (_, _) =>
                    {
                        batch.Dispose();
                        if (gen != _bubbleGen || _hovered || _dragging) return;
                        _hoverBubble.Visibility = Visibility.Collapsed;
                        bv.Scale = System.Numerics.Vector3.One;
                        _bubblePlaced = false;
                    };
                    CompositionVectorHelper.AnimateScalar(bv, "Opacity", 0f, popDur, MotionProfile.NaturalExitCurve);
                    CompositionVectorHelper.AnimateVector3(bv, "Scale", new System.Numerics.Vector3(0.92f, 0.92f, 1f), popDur, MotionProfile.NaturalExitCurve);
                    batch.End();
                }
            }
            foreach (var line in _rail)
            {
                var visual = ElementCompositionPreview.GetElementVisual(line);
                visual.CenterPoint = new(0, 1.25f, 0);
                var sy = _dragging ? 2.20f : (active ? 1.85f : 1f);
                var scale = new System.Numerics.Vector3(1, sy, 1);
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) { visual.StopAnimation("Scale"); visual.Scale = scale; continue; }
                CompositionVectorHelper.AnimateVector3(visual, "Scale", scale, dur, curve);
            }
            foreach (var aux in new[] { _bufferVisual, _previewVisual })
            {
                if (aux is null) continue;
                aux.CenterPoint = new(0, 1.25f, 0);
                var sy = _dragging ? 2.20f : (active ? 1.85f : 1f);
                var scale = new System.Numerics.Vector3(1, sy, 1);
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) { aux.StopAnimation("Scale"); aux.Scale = scale; continue; }
                CompositionVectorHelper.AnimateVector3(aux, "Scale", scale, dur, curve);
            }
            if (_thumb is not null)
            {
                var tv = ElementCompositionPreview.GetElementVisual(_thumb);
                tv.CenterPoint = new((float)(_thumb.ActualWidth > 0 ? _thumb.ActualWidth * 0.5 : 7.0), (float)(_thumb.ActualHeight > 0 ? _thumb.ActualHeight * 0.5 : 7.0), 0);
                var ts = _dragging ? 1.05f : (active ? 0.96f : 0.68f);
                var target = new System.Numerics.Vector3(ts, ts, 1f);
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) { tv.StopAnimation("Scale"); tv.Scale = target; }
                else CompositionVectorHelper.AnimateVector3(tv, "Scale", target, dur, curve);
            }
        }
    }

    /// <summary>将标准 WinUI Slider 定制为极简无界风格的纤细发光轨迹与精致纯净圆形滑块。</summary>
    static void ConfigureHairlineSlider(Slider slider, Color activeColor, Color trackColor, Color thumbColor,
        Border? hoverBubble = null, TextBlock? hoverLabel = null, Func<double, string>? formatTime = null,
        FrameworkElement? rootFrame = null, Func<bool>? isUpdating = null)
    {
        var state = HairlineSliders.GetValue(slider, s => new HairlineSliderState(s, hoverBubble, hoverLabel, formatTime, rootFrame, isUpdating));
        state.UpdateColors(activeColor, trackColor, thumbColor);
    }

    internal FrameworkElement Mini()
    {
        if (miniBar is not null)
        {
            if (miniNextBtn is not null) miniNextBtn.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            SyncMiniCover();
            UpdateMiniProgressRatio();
            RefreshMiniBarPalette();
            return miniBar;
        }

        miniNextBtn = Btn(new SemanticSkipTrackIcon { IconSize = 14 }, () => Step(1));
        miniNextBtn.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var closeMiniBtn = Btn(new SemanticInlineInputActionIcon { HasInput = true, IconSize = 14 }, Close);
        var playMiniBtn = Btn(miniPlay, Toggle);
        playMiniBtn.Width = playMiniBtn.Height = 32;
        playMiniBtn.CornerRadius = new CornerRadius(6);

        miniNoteIcon = new SemanticMusicNoteIcon
        {
            IconSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        miniCoverImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var miniCoverGrid = new Grid();
        miniCoverGrid.Children.Add(miniNoteIcon);
        miniCoverGrid.Children.Add(miniCoverImage);
        miniCoverFrame = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = miniCoverGrid
        };

        miniTitle.Style = (Style)Application.Current.Resources["OmniSubtleTextButtonStyle"];
        miniTitle.BorderThickness = new Thickness(0);
        miniTitle.Padding = new Thickness(8, 4, 10, 4);
        Motion.SetPressFeedback(miniTitle, true);
        AttachMediaControlMotion(miniTitle, hoverScale: 1.02f, pressScale: 0.96f);
        AttachMediaControlMotion(playMiniBtn, hoverScale: 1.06f, pressScale: 0.91f);
        AttachMediaControlMotion(miniNextBtn, hoverScale: 1.06f, pressScale: 0.91f);
        AttachMediaControlMotion(closeMiniBtn, hoverScale: 1.06f, pressScale: 0.91f);

        var row = Row(4, miniCoverFrame, miniTitle, playMiniBtn, miniNextBtn, closeMiniBtn);
        row.Margin = new Thickness(8, 5, 8, 6);
        miniProgressHost = new Grid
        {
            Height = 1.5,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 6, 1),
            IsHitTestVisible = false
        };
        miniProgressHost.SizeChanged += (_, e) => UpdateMiniProgressGeometry(e.NewSize.Width);
        miniProgressHost.Loaded += (_, _) => UpdateMiniProgressGeometry(miniProgressHost.ActualWidth);

        var miniShell = new Grid();
        miniShell.Children.Add(row);
        miniShell.Children.Add(miniProgressHost);

        miniTitle.Click += Return;
        miniBar = new Border
        {
            Child = miniShell,
            Style = (Style)Application.Current.Resources["MediaGlassPlate"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(0)
        };
        SyncMiniCover();
        UpdateMiniProgressRatio();
        RefreshMiniBarPalette();
        Motion.Arrive(miniBar, MotionProfile.Transient, y: 10);
        return miniBar;
    }

    void UpdateMiniProgressGeometry(double width)
    {
        if (disposed || miniProgressHost is null || width < 4) return;
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(miniProgressHost).Compositor;
            if (miniProgressVisual is null)
            {
                var container = compositor.CreateContainerVisual();
                miniProgressTrackBrush = compositor.CreateColorBrush();
                miniProgressBrush = compositor.CreateColorBrush();
                miniProgressTrackVisual = compositor.CreateSpriteVisual();
                miniProgressTrackVisual.Brush = miniProgressTrackBrush;
                miniProgressVisual = compositor.CreateSpriteVisual();
                miniProgressVisual.Brush = miniProgressBrush;
                miniProgressVisual.CenterPoint = System.Numerics.Vector3.Zero;
                container.Children.InsertAtTop(miniProgressTrackVisual);
                container.Children.InsertAtTop(miniProgressVisual);
                ElementCompositionPreview.SetElementChildVisual(miniProgressHost, container);
                RefreshMiniBarPalette();
            }

            var w = (float)Math.Max(1.0, width);
            if (miniProgressTrackVisual is not null) miniProgressTrackVisual.Size = new System.Numerics.Vector2(w, 1.5f);
            miniProgressVisual.Size = new System.Numerics.Vector2(w, 1.5f);
            UpdateMiniProgressRatio();
        }
        catch { }
    }

    void UpdateMiniProgressRatio()
    {
        if (disposed || miniProgressVisual is null) return;
        var ratio = duration > 0 ? (float)Math.Clamp(position / duration, 0, 1) : 0f;
        miniProgressVisual.Scale = new System.Numerics.Vector3(ratio, 1f, 1f);
    }

    void SyncMiniCover()
    {
        if (disposed || miniCoverImage is null || miniNoteIcon is null) return;
        var src = cover.Source;
        miniCoverImage.Source = src;
        miniCoverImage.Visibility = src is not null ? Visibility.Visible : Visibility.Collapsed;
        miniNoteIcon.Visibility = src is null ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshMiniBarPalette()
    {
        if (disposed) return;
        var isLight = ActualTheme == ElementTheme.Light;
        if (miniCoverFrame is not null)
        {
            miniCoverFrame.Background = new SolidColorBrush(isLight
                ? Color.FromArgb(14, 15, 23, 42)
                : Color.FromArgb(20, 255, 255, 255));
        }
        if (miniNoteIcon is not null)
        {
            miniNoteIcon.Foreground = new SolidColorBrush(isLight
                ? Color.FromArgb(170, 30, 41, 59)
                : Color.FromArgb(190, 255, 255, 255));
        }
        if (miniProgressTrackBrush is not null)
        {
            miniProgressTrackBrush.Color = isLight
                ? Color.FromArgb(32, 15, 23, 42)
                : Color.FromArgb(44, 255, 255, 255);
        }
        if (miniProgressBrush is not null)
        {
            miniProgressBrush.Color = isLight
                ? Color.FromArgb(220, 24, 27, 34)
                : Color.FromArgb(236, 255, 255, 255);
        }
    }

    void Return(object sender, RoutedEventArgs args)
    {
        if (disposed) return;
        var origin = miniBar is not null && services.MainWorkspaceHostArea is { } hostArea
            ? WorkspaceTransitionOrigin.TryCapture(miniBar, hostArea, cover.Source ?? transitionCoverPoster)
            : null;
        services.SetMiniPlayback(null);
        services.ShowWorkspace(this, origin);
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
        RefreshMiniBarPalette();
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
        seekTimer.Stop();
        revealControls = null;
        miniTitle.Click -= Return;
        if (miniProgressHost is not null)
        {
            try { ElementCompositionPreview.SetElementChildVisual(miniProgressHost, null); } catch { }
        }
        try { miniProgressVisual?.Dispose(); } catch { }
        try { miniProgressTrackVisual?.Dispose(); } catch { }
        try { miniProgressBrush?.Dispose(); } catch { }
        try { miniProgressTrackBrush?.Dispose(); } catch { }
        miniProgressVisual = null;
        miniProgressTrackVisual = null;
        miniProgressBrush = null;
        miniProgressTrackBrush = null;
        miniProgressHost = null;
        miniCoverImage = null;
        miniCoverFrame = null;
        miniNoteIcon = null;
        miniNextBtn = null;
        miniBar = null;
        services.MainVm.ThemeAppearanceChanged -= ThemeChanged;
        ActualThemeChanged -= Audio_ActualThemeChanged;
        idle?.Stop();
        hudTimer?.Stop();
        canvasClickTimer?.Stop();
        videoResumeSafetyTimer?.Stop();
        idle = null;
        hudTimer = null;
        canvasClickTimer = null;
        videoResumeSafetyTimer = null;
        BeforeWorkspaceDetach();
        DisposeAudioPresentation();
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

/// <summary>音符语义图标（无封面占位与音频舞台指示），支持音符双头微跃动、播放态 3.2s 低频呼吸摇曳及外部封面卡片悬停/切歌联动。</summary>
internal sealed class SemanticMusicNoteIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(SemanticMusicNoteIcon),
        new PropertyMetadata(false, (d, e) =>
        {
            if (d is SemanticMusicNoteIcon icon && e.OldValue is bool oldVal && e.NewValue is bool newVal && oldVal != newVal)
            {
                icon.UpdateSwayState(animated: true);
            }
        }));

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    private readonly Microsoft.UI.Composition.Visual _stemVisual;
    private readonly Microsoft.UI.Composition.Visual _leftHeadVisual;
    private readonly Microsoft.UI.Composition.Visual _rightHeadVisual;
    private bool _swaying;

    public SemanticMusicNoteIcon()
    {
        var stem = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.5, 11), (5.5, 3.9), (13.5, 2.3), (13.5, 10))));
        var leftHead = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (1.9, 12.0), (2.5, 10.8), (4.4, 10.4), (5.5, 11.0), (5.5, 12.3), (4.4, 13.3), (2.7, 13.4), (1.9, 12.6))));
        var rightHead = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (9.9, 10.5), (10.5, 9.3), (12.4, 8.9), (13.5, 9.5), (13.5, 10.8), (12.4, 11.8), (10.7, 11.9), (9.9, 11.1))));

        IconCanvas.Children.Add(stem);
        IconCanvas.Children.Add(leftHead);
        IconCanvas.Children.Add(rightHead);

        _stemVisual = PrepareMotionVisual(stem, 9.5, 6.8);
        _leftHeadVisual = PrepareMotionVisual(leftHead, 3.7, 12.0);
        _rightHeadVisual = PrepareMotionVisual(rightHead, 11.7, 10.5);
    }

    /// <summary>供音频封面卡片在指针悬停/离开时同步音符跃动状态。</summary>
    internal void SetExternalHover(bool hovered) => SetExternalPointerHover(hovered);

    /// <summary>在点击音频封面或切换曲目时触发音符双头韵律跳动。</summary>
    internal void TriggerExternalPulse() => PulseNotes();

    private void UpdateSwayState(bool animated)
    {
        var shouldSway = IsPlaying && !IsHostHovered && ShouldAnimateSemantic && IsLoaded && Visibility == Visibility.Visible;
        if (shouldSway)
        {
            if (_swaying) return;
            _swaying = true;
            try
            {
                var compositor = _stemVisual.Compositor;
                var cycle = TimeSpan.FromMilliseconds(3200);
                using var ease = Motion.CreateBezierEase(compositor, new MotionBezier(0.42f, 0f, 0.58f, 1f));

                using var stemRot = compositor.CreateScalarKeyFrameAnimation();
                stemRot.InsertKeyFrame(0f, 0f);
                stemRot.InsertKeyFrame(0.25f, 2f, ease);
                stemRot.InsertKeyFrame(0.50f, 0f, ease);
                stemRot.InsertKeyFrame(0.75f, -2f, ease);
                stemRot.InsertKeyFrame(1.0f, 0f, ease);
                stemRot.Duration = cycle;
                stemRot.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
                _stemVisual.StartAnimation("RotationAngleInDegrees", stemRot);

                using var leftSway = compositor.CreateVector3KeyFrameAnimation();
                leftSway.InsertKeyFrame(0f, System.Numerics.Vector3.Zero);
                leftSway.InsertKeyFrame(0.25f, new System.Numerics.Vector3(0f, -1.5f, 0f), ease);
                leftSway.InsertKeyFrame(0.50f, System.Numerics.Vector3.Zero, ease);
                leftSway.InsertKeyFrame(0.75f, new System.Numerics.Vector3(0f, 1.0f, 0f), ease);
                leftSway.InsertKeyFrame(1.0f, System.Numerics.Vector3.Zero, ease);
                leftSway.Duration = cycle;
                leftSway.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
                _leftHeadVisual.StartAnimation("Translation", leftSway);

                using var rightSway = compositor.CreateVector3KeyFrameAnimation();
                rightSway.InsertKeyFrame(0f, System.Numerics.Vector3.Zero);
                rightSway.InsertKeyFrame(0.25f, new System.Numerics.Vector3(0f, 1.0f, 0f), ease);
                rightSway.InsertKeyFrame(0.50f, System.Numerics.Vector3.Zero, ease);
                rightSway.InsertKeyFrame(0.75f, new System.Numerics.Vector3(0f, -1.5f, 0f), ease);
                rightSway.InsertKeyFrame(1.0f, System.Numerics.Vector3.Zero, ease);
                rightSway.Duration = cycle;
                rightSway.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
                _rightHeadVisual.StartAnimation("Translation", rightSway);
            }
            catch { _swaying = false; }
            return;
        }

        if (_swaying)
        {
            _swaying = false;
            if (!animated || !ShouldAnimateSemantic || !IsLoaded)
            {
                ResetMotionVisual(_stemVisual);
                ResetMotionVisual(_leftHeadVisual);
                ResetMotionVisual(_rightHeadVisual);
                return;
            }
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, 280);
            AnimateVisualRotation(_stemVisual, IsHostHovered ? -3.5f : 0f, 280, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_leftHeadVisual, IsHostHovered ? new System.Numerics.Vector3(0f, -0.45f, 0f) : System.Numerics.Vector3.Zero, 280, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_rightHeadVisual, IsHostHovered ? new System.Numerics.Vector3(0f, -0.25f, 0f) : System.Numerics.Vector3.Zero, 280, MotionProfile.EnterCurve);
            ScheduleSettlementMark(gen, 280);
        }
    }

    private void PulseNotes()
    {
        if (!ShouldAnimateSemantic) return;
        _swaying = false;
        var hovered = IsHostHovered;
        var restLeft = hovered ? new System.Numerics.Vector3(0f, -0.45f, 0f) : System.Numerics.Vector3.Zero;
        var restRight = hovered ? new System.Numerics.Vector3(0f, -0.25f, 0f) : System.Numerics.Vector3.Zero;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Awareness, 240);
        SemanticPulseHelper.PulseVector3(_leftHeadVisual, "Translation", new System.Numerics.Vector3(0f, -1.1f, 0f), restLeft, 210);
        SemanticPulseHelper.PulseVector3(_rightHeadVisual, "Translation", new System.Numerics.Vector3(0f, -0.85f, 0f), restRight, 240);
        SemanticPulseHelper.PulseVector3(_stemVisual, "Scale", new System.Numerics.Vector3(1.06f, 1.06f, 1f), System.Numerics.Vector3.One, 220);
        ScheduleSettlementMark(gen, 240);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        if (hovered && _swaying)
        {
            _swaying = false;
        }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 210);
        AnimateVisualRotation(_stemVisual, hovered ? -3.5f : 0f, 200, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_leftHeadVisual, hovered ? new System.Numerics.Vector3(0f, -0.45f, 0f) : System.Numerics.Vector3.Zero, 180, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_rightHeadVisual, hovered ? new System.Numerics.Vector3(0f, -0.25f, 0f) : System.Numerics.Vector3.Zero, 210, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 210);
        if (!hovered && IsPlaying)
        {
            UpdateSwayState(animated: true);
        }
    }

    protected override void OnHostPressed() => PulseNotes();

    protected override void OnSettleImmediate()
    {
        _swaying = false;
        ResetMotionVisual(_stemVisual);
        ResetMotionVisual(_leftHeadVisual);
        ResetMotionVisual(_rightHeadVisual);
    }
}
