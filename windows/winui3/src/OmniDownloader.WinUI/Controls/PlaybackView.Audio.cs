using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView
{
    readonly TextBlock audioPosText = new() { FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Text = "00:00" };
    readonly TextBlock audioDurText = new() { FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Text = "00:00", HorizontalAlignment = HorizontalAlignment.Right };
    readonly TextBlock audioSpecText = new() { FontSize = 11.5, Opacity = 0.64, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
    readonly List<ToggleMenuFlyoutItem> playlistItems = new();
    Border? audioArtCard;
    Border? audioArtShadowHost;
    Grid? audioCoverClipBox;
    Image? audioOutgoingCover;
    Border? audioArtBorderOverlay;
    CompositionRoundedRectangleGeometry? audioCoverClipGeo;
    CompositionGeometricClip? audioCoverClip;
    int audioCoverCrossfadeGen;
    bool pendingAudioCoverLayoutDuringEnter;
    SemanticMusicNoteIcon? audioPlaceholderIcon;
    Grid? audioAmbientLayer;
    Border? audioBackdropBase;
    Border? audioBlurHost;
    Border? audioAmbientScrim;
    AudioBlurredCoverBackdrop? audioBlurredBackdrop;
    Grid? audioChromeLayer;
    StackPanel? audioCenterPoster;
    StackPanel? audioTitleBlock;
    Border? audioQueueCountPill;
    TextBlock? audioQueueCountText;
    Button? audioQueueBtn;
    Button? audioVolBtn;
    Button? audioSpeedBtn;
    Slider? audioSpeedSlider;
    TextBlock? audioSpeedReadoutText;
    Button? audioSpeedResetBtn;
    ToggleButton? audioRepeatBtn;
    SemanticRepeatIcon? audioRepeatIcon;
    Button? audioPrevBtn;
    Button? audioNextBtn;
    SemanticVolumeIcon? audioVolumeIcon;
    Color? sampledPrimaryCoverColor;
    Color? sampledSecondaryCoverColor;
    int coverPixelWidth;
    int coverPixelHeight;
    double coverMeanLuminance = 0.25;
    double audioStageMaxWidth = 260.0;
    double audioStageMaxHeight = 216.0;
    bool hasCoverArt;
    bool hasIrregularAlpha;
    bool audioArtHovered;
    bool audioArtPressed;
    bool? lastAudioRepeatLightInk;
    SpriteVisual? audioAlphaShadowVisual;
    DropShadow? audioAlphaDropShadow;

    static (double MaxWidth, double MaxHeight) ComputeAvailableAudioCoverBounds(double hostW, double hostH)
    {
        var maxW = Math.Clamp(hostW - 64.0, 120.0, 260.0);
        var maxH = Math.Clamp(hostH - 320.0, 96.0, 216.0);
        return (maxW, maxH);
    }

    void BuildAudio()
    {
        ActualThemeChanged += Audio_ActualThemeChanged;
        services.Loc.LanguageChanged += AudioLanguageChanged;

        PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case VirtualKey.Escape:
                    e.Handled = true;
                    Close();
                    return;
                case VirtualKey.Space:
                    Toggle();
                    e.Handled = true;
                    return;
                case VirtualKey.Left:
                    engine.Set("time-pos", Math.Clamp(position - 5, 0, duration));
                    AnimateVisualPulse(audioPosText, 1.08f, 160);
                    e.Handled = true;
                    return;
                case VirtualKey.Right:
                    engine.Set("time-pos", Math.Clamp(position + 5, 0, duration));
                    AnimateVisualPulse(audioPosText, 1.08f, 160);
                    e.Handled = true;
                    return;
                case VirtualKey.Up:
                case VirtualKey.Down:
                    volume.Value = Math.Clamp(volume.Value + (e.Key == VirtualKey.Up ? 5 : -5), 0, 150);
                    audioVolumeIcon?.PulseVolumeChange();
                    e.Handled = true;
                    return;
                case VirtualKey.M:
                    ToggleMute();
                    audioVolumeIcon?.PulseVolumeChange();
                    e.Handled = true;
                    return;
            }
        };

        // 三层氛围背景：底层主题/采样色底板 + 封面 1.28x 放大 GPU 高斯模糊层 + 亮度自适应渐变暗幕
        audioAmbientLayer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        audioBackdropBase = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        audioBlurHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        audioAmbientScrim = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        audioAmbientLayer.Children.Add(audioBackdropBase);
        audioAmbientLayer.Children.Add(audioBlurHost);
        audioAmbientLayer.Children.Add(audioAmbientScrim);
        audioBlurredBackdrop = new AudioBlurredCoverBackdrop(audioBlurHost);

        root.Children.Add(audioAmbientLayer);
        transitionMediaLayer = audioAmbientLayer;

        audioChromeLayer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        root.Children.Add(audioChromeLayer);
        transitionChromeElements.Clear();

        // 右上角无框悬浮操作区（弹出独立窗 + 关闭）
        popoutBtn = OverlayBtn(new SemanticExportIcon { IconSize = 15 }, Popout, "MediaPopout", "弹出独立窗口");
        var topBar = Row(4, popoutBtn, closeBtn);
        topBar.HorizontalAlignment = HorizontalAlignment.Right;
        topBar.VerticalAlignment = VerticalAlignment.Top;
        topBar.Margin = new Thickness(12);

        // 中央封面舞台：取消固定正方形裁剪，允许任意宽高比与透明不规则形状完整透出，并用 GPU 圆角裁剪保证放大不失圆角
        audioArtCard = new Border
        {
            Width = 212,
            Height = 212,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var artHost = new Grid();
        audioArtShadowHost = new Border
        {
            Width = 212,
            Height = 212,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        audioCoverClipBox = new Grid
        {
            Width = 212,
            Height = 212,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        audioPlaceholderIcon = new SemanticMusicNoteIcon
        {
            IconSize = 56,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        audioOutgoingCover = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        cover.ImageOpened += (_, _) => UpdateAudioIrregularShadow();
        audioCoverClipBox.Children.Add(audioPlaceholderIcon);
        audioCoverClipBox.Children.Add(audioOutgoingCover);
        audioCoverClipBox.Children.Add(cover);
        audioArtBorderOverlay = new Border
        {
            Width = 212,
            Height = 212,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false
        };
        artHost.Children.Add(audioArtShadowHost);
        artHost.Children.Add(audioCoverClipBox);
        artHost.Children.Add(audioArtBorderOverlay);
        audioArtCard.Child = artHost;
        UpdateAudioCoverVisualClip(212, 212, irregular: false);

        audioArtCard.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            audioArtHovered = true;
            audioPlaceholderIcon?.SetExternalHover(true);
            UpdateAudioArtRestingScale(animated: true);
        }), true);
        audioArtCard.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            audioArtHovered = false;
            audioArtPressed = false;
            audioPlaceholderIcon?.SetExternalHover(false);
            UpdateAudioArtRestingScale(animated: true);
        }), true);
        audioArtCard.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            audioArtHovered = false;
            audioArtPressed = false;
            audioPlaceholderIcon?.SetExternalHover(false);
            UpdateAudioArtRestingScale(animated: true);
        }), true);
        audioArtCard.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            audioArtPressed = true;
            audioPlaceholderIcon?.TriggerExternalPulse();
            UpdateAudioArtRestingScale(animated: true);
        }), true);
        audioArtCard.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            audioArtPressed = false;
            UpdateAudioArtRestingScale(animated: true);
        }), true);
        audioArtCard.Tapped += (_, _) => Toggle();

        title.FontSize = 19;
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.TextAlignment = TextAlignment.Center;

        artist.FontSize = 13;
        artist.HorizontalAlignment = HorizontalAlignment.Center;
        artist.TextAlignment = TextAlignment.Center;

        audioTitleBlock = new StackPanel
        {
            Spacing = 3,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 6)
        };
        audioTitleBlock.Children.Add(title);
        audioTitleBlock.Children.Add(artist);
        audioTitleBlock.Children.Add(audioSpecText);

        // 音频进度条悬浮时间气泡
        var seekBubbleLabel = new TextBlock
        {
            FontFamily = clock.FontFamily,
            FontSize = 11.0,
            Foreground = new SolidColorBrush(Colors.White)
        };
        var seekBubble = new Border
        {
            Child = seekBubbleLabel,
            Background = new SolidColorBrush(Color.FromArgb(224, 20, 22, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        var seekHost = new Grid();
        seek.Margin = new Thickness(0, 4, 0, 0);
        seekHost.Children.Add(seek);

        var timeRow = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(audioPosText, 0);
        Grid.SetColumn(audioDurText, 1);
        timeRow.Children.Add(audioPosText);
        timeRow.Children.Add(audioDurText);

        // 居中三键主控：上一曲 · 纯圆大播放键 · 下一曲（单曲模式自动隐藏上下曲）
        var hasMultiple = items.Count > 1;
        audioPrevBtn = OverlayBtn(new SemanticSkipTrackIcon { IsNext = false, IconSize = 17 }, () => Step(-1), "MediaPrevious", "上一曲", size: 40);
        audioNextBtn = OverlayBtn(new SemanticSkipTrackIcon { IsNext = true, IconSize = 17 }, () => Step(1), "MediaNext", "下一曲", size: 40);
        if (!hasMultiple)
        {
            audioPrevBtn.Visibility = Visibility.Collapsed;
            audioNextBtn.Visibility = Visibility.Collapsed;
        }

        toggleBtn.Width = toggleBtn.Height = 52;
        toggleBtn.MinWidth = toggleBtn.MinHeight = 52;
        toggleBtn.CornerRadius = new CornerRadius(26);
        toggleBtn.BorderThickness = new Thickness(0);
        toggleBtn.Padding = new Thickness(0);
        AttachMediaControlMotion(toggleBtn, hoverScale: 1.06f, pressScale: 0.91f);

        var transport = Row(20, audioPrevBtn, toggleBtn, audioNextBtn);
        transport.Margin = new Thickness(0, 6, 0, 0);

        var audioControlsStack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        audioControlsStack.Children.Add(audioTitleBlock);
        audioControlsStack.Children.Add(seekHost);
        audioControlsStack.Children.Add(timeRow);
        audioControlsStack.Children.Add(transport);

        // 移除 Viewbox 缩放包装，保证大封面与控件维持 1:1 真实屏幕坐标系，彻底根除 Hero 落位比例错位
        audioCenterPoster = new StackPanel
        {
            MaxWidth = 340,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 48, 24, 56)
        };
        audioCenterPoster.Children.Add(audioArtCard);
        audioCenterPoster.Children.Add(audioControlsStack);
        audioChromeLayer.Children.Add(audioCenterPoster);
        audioChromeLayer.Children.Add(seekBubble);

        audioChromeLayer.SizeChanged += (_, e) => UpdateAudioStageLayoutBounds(e.NewSize.Width, e.NewSize.Height);
        audioChromeLayer.PointerWheelChanged += (_, e) =>
        {
            if (transitionClosing) return;
            var delta = e.GetCurrentPoint(audioChromeLayer).Properties.MouseWheelDelta;
            volume.Value = Math.Clamp(volume.Value + Math.Sign(delta) * 5, 0, 150);
            audioVolumeIcon?.PulseVolumeChange();
            e.Handled = true;
        };

        // 底部左右边角极简辅控：左下播放队列清单，右下音量 / 倍速 / 循环
        playlistItems.Clear();
        playlist.Items.Clear();
        playlist.Placement = FlyoutPlacementMode.Top;
        for (int i = 0; i < items.Count; i++)
        {
            int n = i;
            var itemTitle = string.IsNullOrWhiteSpace(items[i].Title) ? Path.GetFileName(items[i].LocalFilePath) ?? $"#{i + 1}" : items[i].Title;
            var option = new ToggleMenuFlyoutItem { Text = itemTitle, IsChecked = i == index };
            option.Click += (_, _) =>
            {
                if (n != index)
                {
                    pendingStepDirection = n > index ? 1 : -1;
                    Load(n);
                }
            };
            playlistItems.Add(option);
            playlist.Items.Add(option);
        }

        audioQueueBtn = OverlayBtn(new SemanticQueueListIcon { IconSize = 16 }, () => { }, "MediaPlaylist", "播放队列");
        audioQueueBtn.Flyout = playlist;
        audioQueueCountText = new TextBlock
        {
            FontFamily = clock.FontFamily,
            FontSize = 11.5,
            Text = $"{index + 1} / {items.Count}",
            VerticalAlignment = VerticalAlignment.Center
        };
        audioQueueCountPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = audioQueueCountText,
            Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed
        };
        if (!hasMultiple) audioQueueBtn.Visibility = Visibility.Collapsed;
        var bottomLeftRow = Row(6, audioQueueBtn, audioQueueCountPill);
        bottomLeftRow.HorizontalAlignment = HorizontalAlignment.Left;

        audioVolumeIcon = new SemanticVolumeIcon { IconSize = 15, VolumeLevel = volume.Value };
        volume.ValueChanged += (_, e) =>
        {
            if (audioVolumeIcon is not null)
            {
                audioVolumeIcon.IsMuted = e.NewValue <= 0.1;
                audioVolumeIcon.VolumeLevel = e.NewValue;
            }
        };
        audioVolBtn = OverlayBtn(audioVolumeIcon, () => { }, "MediaVolume", "音量");
        var volFlyout = new Flyout { Content = volume };
        NativeShellHelper.ConfigureFlyout(volFlyout);
        volFlyout.Opened += (_, _) => audioVolumeIcon?.PulseVolumeChange();
        audioVolBtn.Flyout = volFlyout;

        audioSpeedSlider = new Slider { Minimum = .25, Maximum = 3, StepFrequency = .25, Value = 1, Width = 172 };
        audioSpeedReadoutText = new TextBlock
        {
            Text = "1.00×",
            FontFamily = clock.FontFamily,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        audioSpeedResetBtn = new Button
        {
            Content = "1×",
            Style = (Style)Application.Current.Resources["OmniSubtleTextButtonStyle"],
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 24,
            FontSize = 11.5,
            FontFamily = clock.FontFamily,
            IsEnabled = false
        };
        audioSpeedResetBtn.Click += (_, _) =>
        {
            if (audioSpeedSlider is not null) audioSpeedSlider.Value = 1.0;
        };
        var speedHeader = new Grid();
        speedHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        speedHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(audioSpeedResetBtn, 1);
        speedHeader.Children.Add(audioSpeedReadoutText);
        speedHeader.Children.Add(audioSpeedResetBtn);
        var speedPanel = new StackPanel { Spacing = 8, Padding = new Thickness(4, 2, 4, 2) };
        speedPanel.Children.Add(speedHeader);
        speedPanel.Children.Add(audioSpeedSlider);

        audioSpeedBtn = OverlayBtn(new TextBlock { Text = "1×", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium }, () => { }, "MediaSpeed", "播放速度");
        audioSpeedBtn.Width = double.NaN;
        audioSpeedBtn.MinWidth = 34;
        audioSpeedBtn.Padding = new Thickness(8, 0, 8, 0);
        var speedFlyout = new Flyout { Content = speedPanel };
        NativeShellHelper.ConfigureFlyout(speedFlyout);
        audioSpeedBtn.Flyout = speedFlyout;
        audioSpeedSlider.ValueChanged += (_, e) =>
        {
            engine.Set("speed", e.NewValue);
            if (audioSpeedReadoutText is not null) audioSpeedReadoutText.Text = $"{e.NewValue:0.00}×";
            if (audioSpeedResetBtn is not null) audioSpeedResetBtn.IsEnabled = Math.Abs(e.NewValue - 1.0) >= 0.01;
            if (audioSpeedBtn.Content is TextBlock tb)
            {
                tb.Text = $"{e.NewValue:0.##}×";
                tb.FontWeight = Math.Abs(e.NewValue - 1.0) < 0.01 ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Bold;
                AnimateVisualPulse(tb, 1.15f, 190);
            }
        };

        audioRepeatIcon = new SemanticRepeatIcon { IconSize = 15, IsActive = loop };
        audioRepeatBtn = OverlayToggle(audioRepeatIcon, on =>
        {
            loop = on;
            Repeat();
            if (audioRepeatIcon is not null) audioRepeatIcon.IsActive = on;
        }, "MediaRepeat", "循环播放");

        var bottomCornerBar = new Grid
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(16, 0, 16, 14)
        };
        bottomCornerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomCornerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var bottomRight = Row(4, audioVolBtn, audioSpeedBtn, audioRepeatBtn);
        Grid.SetColumn(bottomRight, 1);
        bottomCornerBar.Children.Add(bottomLeftRow);
        bottomCornerBar.Children.Add(bottomRight);

        audioChromeLayer.Children.Add(bottomCornerBar);
        audioChromeLayer.Children.Add(topBar);
        // 封面卡片作为独立 Hero 实景目标原位交叉溶解，其余控件按方向分批浮现
        transitionChromeSpecs.Clear();
        transitionChromeSpecs.Add(new ChromeTransitionSpec(topBar, new Vector3(0f, -8f, 0f)));
        transitionChromeSpecs.Add(new ChromeTransitionSpec(bottomCornerBar, new Vector3(0f, 8f, 0f)));
        transitionChromeSpecs.Add(new ChromeTransitionSpec(audioControlsStack, new Vector3(0f, 8f, 0f)));
        transitionChromeElements.Add(topBar);
        transitionChromeElements.Add(bottomCornerBar);
        transitionChromeElements.Add(audioControlsStack);

        ConfigureHairlineSlider(
            seek,
            activeColor: Colors.White,
            trackColor: Color.FromArgb(72, 255, 255, 255),
            thumbColor: Colors.White,
            hoverBubble: seekBubble,
            hoverLabel: seekBubbleLabel,
            formatTime: ratio => Time(duration * ratio),
            rootFrame: audioChromeLayer,
            isUpdating: () => updating);

        var activeFlyoutWhite = Color.FromArgb(242, 255, 255, 255);
        ConfigureHairlineSlider(volume, activeColor: activeFlyoutWhite, trackColor: Color.FromArgb(68, 255, 255, 255), thumbColor: Colors.White, isUpdating: () => updating);
        ConfigureHairlineSlider(audioSpeedSlider, activeColor: activeFlyoutWhite, trackColor: Color.FromArgb(68, 255, 255, 255), thumbColor: Colors.White);

        RefreshAudioThemePalette();
    }

    void UpdateAudioStageLayoutBounds(double hostW, double hostH)
    {
        if (disposed || hostW < 32 || hostH < 32) return;
        var (nextW, nextH) = ComputeAvailableAudioCoverBounds(hostW, hostH);
        if (Math.Abs(nextW - audioStageMaxWidth) < 1.0 && Math.Abs(nextH - audioStageMaxHeight) < 1.0)
        {
            return;
        }
        audioStageMaxWidth = nextW;
        audioStageMaxHeight = nextH;
        if (enterMorphActive || transitionClosing)
        {
            pendingAudioCoverLayoutDuringEnter = true;
            return;
        }
        ApplyAudioCoverPresentation();
    }

    void OnAudioEnterTransitionCompleted()
    {
        if (disposed || !audio) return;
        if (pendingAudioCoverLayoutDuringEnter)
        {
            pendingAudioCoverLayoutDuringEnter = false;
            ApplyAudioCoverPresentation();
        }
        UpdateAudioArtRestingScale(animated: true);
        UpdateAudioPlaceholderPlayingState();
    }

    void UpdateAudioCoverVisualClip(double width, double height, bool irregular)
    {
        if (audioCoverClipBox is null) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(audioCoverClipBox);
            if (irregular)
            {
                v.Clip = null;
                return;
            }
            var compositor = v.Compositor;
            audioCoverClipGeo ??= compositor.CreateRoundedRectangleGeometry();
            audioCoverClipGeo.Offset = Vector2.Zero;
            audioCoverClipGeo.Size = new Vector2((float)Math.Max(1.0, width), (float)Math.Max(1.0, height));
            audioCoverClipGeo.CornerRadius = new Vector2(8f, 8f);
            audioCoverClip ??= compositor.CreateGeometricClip(audioCoverClipGeo);
            v.Clip = audioCoverClip;
        }
        catch { }
    }

    void ApplyAudioCoverPresentation()
    {
        if (disposed || !audio || audioArtCard is null) return;
        var irregular = hasCoverArt && hasIrregularAlpha;

        // 打开入场过渡期间若封面舞台已以首图落位，暂锁尺寸防止中途重排造成 Hero 落位抽搐
        if (enterMorphActive && audioArtCard.ActualWidth >= 16 && audioArtCard.ActualHeight >= 16)
        {
            pendingAudioCoverLayoutDuringEnter = true;
            var curW = audioArtCard.Width > 0 ? audioArtCard.Width : audioArtCard.ActualWidth;
            var curH = audioArtCard.Height > 0 ? audioArtCard.Height : audioArtCard.ActualHeight;
            audioArtCard.CornerRadius = irregular ? new CornerRadius(0) : new CornerRadius(8);
            UpdateAudioCoverVisualClip(curW, curH, irregular);
            RefreshAudioArtCardSurfaces();
            UpdateAudioIrregularShadow();
            return;
        }

        var (w, h) = MotionProfile.MediaAudioCoverSize(coverPixelWidth, coverPixelHeight, audioStageMaxWidth, audioStageMaxHeight, 212.0);
        if (double.IsNaN(audioArtCard.Width) || Math.Abs(audioArtCard.Width - w) >= 0.5)
        {
            audioArtCard.Width = w;
        }
        if (double.IsNaN(audioArtCard.Height) || Math.Abs(audioArtCard.Height - h) >= 0.5)
        {
            audioArtCard.Height = h;
        }
        if (audioArtShadowHost is not null)
        {
            if (double.IsNaN(audioArtShadowHost.Width) || Math.Abs(audioArtShadowHost.Width - w) >= 0.5)
                audioArtShadowHost.Width = w;
            if (double.IsNaN(audioArtShadowHost.Height) || Math.Abs(audioArtShadowHost.Height - h) >= 0.5)
                audioArtShadowHost.Height = h;
        }
        if (audioCoverClipBox is not null)
        {
            if (double.IsNaN(audioCoverClipBox.Width) || Math.Abs(audioCoverClipBox.Width - w) >= 0.5)
                audioCoverClipBox.Width = w;
            if (double.IsNaN(audioCoverClipBox.Height) || Math.Abs(audioCoverClipBox.Height - h) >= 0.5)
                audioCoverClipBox.Height = h;
        }
        if (audioArtBorderOverlay is not null)
        {
            if (double.IsNaN(audioArtBorderOverlay.Width) || Math.Abs(audioArtBorderOverlay.Width - w) >= 0.5)
                audioArtBorderOverlay.Width = w;
            if (double.IsNaN(audioArtBorderOverlay.Height) || Math.Abs(audioArtBorderOverlay.Height - h) >= 0.5)
                audioArtBorderOverlay.Height = h;
        }
        try
        {
            var av = ElementCompositionPreview.GetElementVisual(audioArtCard);
            av.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.5), 0f);
        }
        catch { }

        audioArtCard.CornerRadius = irregular ? new CornerRadius(0) : new CornerRadius(8);
        UpdateAudioCoverVisualClip(w, h, irregular);
        RefreshAudioArtCardSurfaces();
        UpdateAudioIrregularShadow();
    }

    void UpdateAudioIrregularShadow()
    {
        if (disposed || !audio || audioArtShadowHost is null) return;
        if (!hasCoverArt || !hasIrregularAlpha || cover.Source is null || !cover.IsLoaded)
        {
            if (audioAlphaShadowVisual is not null)
            {
                try
                {
                    ElementCompositionPreview.SetElementChildVisual(audioArtShadowHost, null);
                    audioAlphaDropShadow?.Dispose();
                    audioAlphaShadowVisual.Dispose();
                }
                catch { }
                audioAlphaDropShadow = null;
                audioAlphaShadowVisual = null;
            }
            return;
        }

        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(audioArtShadowHost);
            var compositor = hostVisual.Compositor;
            audioAlphaDropShadow ??= compositor.CreateDropShadow();
            audioAlphaDropShadow.Color = Colors.Black;
            audioAlphaDropShadow.BlurRadius = 24f;
            audioAlphaDropShadow.Opacity = 0.42f;
            audioAlphaDropShadow.Offset = new Vector3(0f, 8f, 0f);
            audioAlphaDropShadow.Mask = cover.GetAlphaMask();

            audioAlphaShadowVisual ??= compositor.CreateSpriteVisual();
            audioAlphaShadowVisual.Shadow = audioAlphaDropShadow;
            var w = (float)Math.Max(1.0, audioArtShadowHost.Width);
            var h = (float)Math.Max(1.0, audioArtShadowHost.Height);
            audioAlphaShadowVisual.Size = new Vector2(w, h);
            ElementCompositionPreview.SetElementChildVisual(audioArtShadowHost, audioAlphaShadowVisual);
        }
        catch
        {
            // 若封面尚未完成纹理上传，保持零崩溃并跳过遮罩投影。
        }
    }

    void UpdateAudioArtRestingScale(bool animated)
    {
        if (disposed || audioArtCard is null || enterMorphActive || transitionDeferredPlayback || transitionClosing) return;
        try
        {
            var av = ElementCompositionPreview.GetElementVisual(audioArtCard);
            var w = (float)(audioArtCard.ActualWidth > 0 ? audioArtCard.ActualWidth : audioArtCard.Width);
            var h = (float)(audioArtCard.ActualHeight > 0 ? audioArtCard.ActualHeight : audioArtCard.Height);
            if (w > 0 && h > 0) av.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

            var s = audioArtPressed
                ? 0.97f
                : (audioArtHovered ? 1.025f : (paused ? 0.94f : 1.0f));
            var targetOpacity = audioArtPressed ? 0.96f : (paused ? 0.88f : 1.0f);
            var target = new Vector3(s, s, 1f);
            var swapping = IsContentSwapActive(audioArtCard);
            if (!animated || !Helpers.Motion.Enabled || Helpers.Motion.QualityLevel == MotionQualityLevel.Off || !audioArtCard.IsLoaded)
            {
                av.StopAnimation("Scale");
                av.Scale = target;
                if (!swapping)
                {
                    av.StopAnimation("Opacity");
                    av.Opacity = targetOpacity;
                }
                return;
            }

            var dur = audioArtPressed ? 90 : (audioArtHovered ? 200 : 360);
            var curve = audioArtPressed ? MotionProfile.EnterCurve : MotionProfile.PageHandoverEnterCurve;
            CompositionVectorHelper.AnimateVector3(av, "Scale", target, dur, curve);
            if (!swapping)
            {
                CompositionVectorHelper.AnimateScalar(av, "Opacity", targetOpacity, dur, curve);
            }
        }
        catch { }
    }

    void OnAudioPlaybackPausedChanged()
    {
        UpdateAudioArtRestingScale(animated: true);
        UpdateAudioPlaceholderPlayingState();
    }

    void UpdateAudioPlaceholderPlayingState()
    {
        if (audioPlaceholderIcon is null) return;
        audioPlaceholderIcon.IsPlaying = !disposed && audio && !transitionClosing && !paused && !hasCoverArt;
    }

    void PlayAudioTrackSwapAnimation(int direction)
    {
        if (disposed || enterMorphActive || transitionDeferredPlayback || transitionClosing) return;
        AnimateContentSwapSlide(audioArtCard, direction, distance: 18f, restingOpacity: paused ? 0.88f : 1f);
        AnimateContentSwapSlide(audioTitleBlock, direction, distance: 12f, restingOpacity: 1f);
    }

    void SetResolvedAudioCover(ImageSource? resolved, bool animateCrossfade)
    {
        var previous = cover.Source;
        if (resolved is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
        {
            coverPixelWidth = bmp.PixelWidth;
            coverPixelHeight = bmp.PixelHeight;
        }
        else if (resolved is null)
        {
            coverPixelWidth = 0;
            coverPixelHeight = 0;
        }

        var canCrossfade = animateCrossfade && audioOutgoingCover is not null && !enterMorphActive && !transitionClosing &&
            previous is not null && !ReferenceEquals(previous, resolved) &&
            Helpers.Motion.Enabled && Helpers.Motion.QualityLevel != MotionQualityLevel.Off &&
            audioCoverClipBox is { IsLoaded: true };

        if (!canCrossfade)
        {
            audioCoverCrossfadeGen++;
            if (audioOutgoingCover is not null)
            {
                audioOutgoingCover.Visibility = Visibility.Collapsed;
                audioOutgoingCover.Source = null;
            }
            cover.Source = resolved;
            try
            {
                var cv = ElementCompositionPreview.GetElementVisual(cover);
                cv.StopAnimation("Opacity");
                cv.Opacity = 1f;
            }
            catch { }
            UpdateAudioCoverVisibility(resolved is not null);
            ApplyAudioCoverPresentation();
            SyncMiniCover();
            return;
        }

        var cfGen = ++audioCoverCrossfadeGen;
        audioOutgoingCover!.Stretch = cover.Stretch;
        audioOutgoingCover.Source = previous;
        audioOutgoingCover.Visibility = Visibility.Visible;

        cover.Source = resolved;
        UpdateAudioCoverVisibility(resolved is not null);
        ApplyAudioCoverPresentation();
        SyncMiniCover();

        try
        {
            var ov = ElementCompositionPreview.GetElementVisual(audioOutgoingCover);
            var cv = ElementCompositionPreview.GetElementVisual(cover);
            var compositor = ov.Compositor;
            var dur = Helpers.Motion.QualityLevel == MotionQualityLevel.Light ? 170 : 240;
            using var ease = Helpers.Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve);

            ov.StopAnimation("Opacity");
            ov.Opacity = 1f;
            cv.StopAnimation("Opacity");
            cv.Opacity = resolved is not null ? 0f : 1f;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            if (resolved is not null)
            {
                using var fadeIn = compositor.CreateScalarKeyFrameAnimation();
                fadeIn.InsertKeyFrame(0f, 0f);
                fadeIn.InsertKeyFrame(1f, 1f, ease);
                fadeIn.Duration = TimeSpan.FromMilliseconds(dur);
                fadeIn.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Opacity", fadeIn);
            }
            using var fadeOut = compositor.CreateScalarKeyFrameAnimation();
            fadeOut.InsertKeyFrame(0f, 1f);
            fadeOut.InsertKeyFrame(1f, 0f, ease);
            fadeOut.Duration = TimeSpan.FromMilliseconds(dur);
            fadeOut.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            ov.StartAnimation("Opacity", fadeOut);

            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (disposed || audioCoverCrossfadeGen != cfGen) return;
                if (audioOutgoingCover is not null)
                {
                    audioOutgoingCover.Visibility = Visibility.Collapsed;
                    audioOutgoingCover.Source = null;
                }
            };
            batch.End();
        }
        catch
        {
            if (audioOutgoingCover is not null)
            {
                audioOutgoingCover.Visibility = Visibility.Collapsed;
                audioOutgoingCover.Source = null;
            }
        }
    }

    void UpdateAudioSpecLine(DownloadTask item, MpvEngine.VideoInfo? info)
    {
        var parts = new List<string>(2);
        var rawCodec = !string.IsNullOrWhiteSpace(info?.Audio)
            ? info.Audio
            : Path.GetExtension(item.LocalFilePath)?.TrimStart('.');
        if (!string.IsNullOrWhiteSpace(rawCodec))
        {
            var normalized = rawCodec.Trim().ToUpperInvariant();
            if (normalized is "M4A" or "MP4A") normalized = "AAC";
            parts.Add(normalized);
        }

        if (!string.IsNullOrWhiteSpace(info?.SampleRate) &&
            double.TryParse(info.SampleRate, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hz) &&
            double.IsFinite(hz) && hz >= 8000)
        {
            parts.Add($"{hz / 1000.0:0.#} kHz");
        }
        else if (!string.IsNullOrWhiteSpace(info?.Bitrate) &&
            double.TryParse(info.Bitrate, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var bps) &&
            double.IsFinite(bps) && bps > 1000)
        {
            parts.Add($"{bps / 1000.0:N0} kbps");
        }
        else if (!string.IsNullOrWhiteSpace(item.FileSizeText))
        {
            parts.Add(item.FileSizeText);
        }

        if (parts.Count == 0)
        {
            audioSpecText.Text = string.Empty;
            audioSpecText.Visibility = Visibility.Collapsed;
        }
        else
        {
            audioSpecText.Text = string.Join(" · ", parts);
            audioSpecText.Visibility = Visibility.Visible;
        }
    }

    void Audio_ActualThemeChanged(FrameworkElement sender, object args) => RefreshAudioThemePalette();

    void AudioLanguageChanged(object? sender, string language)
    {
        if (disposed || !audio) return;
        var item = items[index];
        if (string.IsNullOrWhiteSpace(item.Author))
        {
            artist.Text = services.Loc.T("本地音频");
        }
    }

    void SyncAudioPlaylistSelection()
    {
        for (int i = 0; i < playlistItems.Count; i++)
        {
            playlistItems[i].IsChecked = i == index;
        }
        if (audioQueueCountText is not null)
        {
            audioQueueCountText.Text = $"{index + 1} / {items.Count}";
        }
    }

    void UpdateAudioClockTexts()
    {
        audioPosText.Text = Time(position);
        audioDurText.Text = Time(duration);
    }

    void UpdateAudioCoverVisibility(bool loaded)
    {
        hasCoverArt = loaded;
        if (audioPlaceholderIcon is not null)
        {
            audioPlaceholderIcon.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        }
        UpdateAudioPlaceholderPlayingState();
        if (!loaded)
        {
            hasIrregularAlpha = false;
            coverPixelWidth = 0;
            coverPixelHeight = 0;
            UpdateAudioIrregularShadow();
        }
    }

    async Task UpdateAudioAmbientBackdropAsync(byte[]? coverBytes, int generation, bool animateBackdrop = true)
    {
        if (coverBytes is not { Length: > 0 })
        {
            sampledPrimaryCoverColor = null;
            sampledSecondaryCoverColor = null;
            hasIrregularAlpha = false;
            coverMeanLuminance = 0.25;
            audioBlurredBackdrop?.Clear(animateBackdrop);
            ApplyAudioCoverPresentation();
            RefreshAudioThemePalette();
            return;
        }

        PreparedAudioCoverPackage? pkg = null;
        try
        {
            pkg = await Task.Run(() => PrepareAudioCoverPackage(coverBytes));
        }
        catch
        {
            pkg = null;
        }

        if (disposed || generation != loadGeneration) return;

        if (pkg is { } prepared)
        {
            hasIrregularAlpha = prepared.HasIrregularAlpha;
            coverMeanLuminance = prepared.MeanLuminance;
            sampledPrimaryCoverColor = prepared.PrimaryColor;
            sampledSecondaryCoverColor = prepared.SecondaryColor;

            ApplyAudioCoverPresentation();
            RefreshAudioThemePalette();

            if (audioBlurredBackdrop is not null)
            {
                await audioBlurredBackdrop.SetCoverAsync(
                    prepared.BackdropPngBytes,
                    prepared.PrimaryColor,
                    animateBackdrop);
            }
        }
        else
        {
            sampledPrimaryCoverColor = null;
            sampledSecondaryCoverColor = null;
            hasIrregularAlpha = false;
            coverMeanLuminance = 0.25;
            audioBlurredBackdrop?.Clear(animateBackdrop);
            ApplyAudioCoverPresentation();
            RefreshAudioThemePalette();
        }
    }

    void RefreshAudioArtCardSurfaces()
    {
        if (audioArtCard is null) return;
        var dark = ActualTheme == ElementTheme.Dark;
        var immersiveDarkSurface = hasCoverArt && sampledPrimaryCoverColor.HasValue;
        var useLightInk = immersiveDarkSurface || dark;

        if (hasCoverArt && hasIrregularAlpha)
        {
            var transparent = new SolidColorBrush(Colors.Transparent);
            audioArtCard.Background = transparent;
            if (audioArtBorderOverlay is not null) audioArtBorderOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        audioArtCard.Background = new SolidColorBrush(useLightInk
            ? Color.FromArgb(44, 255, 255, 255)
            : Color.FromArgb(22, 18, 20, 24));
        if (audioArtBorderOverlay is not null)
        {
            audioArtBorderOverlay.Visibility = Visibility.Visible;
            audioArtBorderOverlay.BorderBrush = new SolidColorBrush(useLightInk
                ? Color.FromArgb(38, 255, 255, 255)
                : Color.FromArgb(24, 18, 20, 24));
        }
    }

    void RefreshAudioThemePalette()
    {
        if (disposed || !audio || audioAmbientLayer is null) return;
        var dark = ActualTheme == ElementTheme.Dark;
        var pureBlack = dark && services.LocalState.Current.UsePureBlackDarkMode;

        // 只要存在封面或已采样封面色调，即启用沉浸放大高斯模糊封面画布 + 浅色前景色；无封面时适配深/浅极简渐变底座
        var immersiveDarkSurface = hasCoverArt && sampledPrimaryCoverColor.HasValue;
        var useLightInk = immersiveDarkSurface || dark;

        if (audioBackdropBase is not null)
        {
            if (immersiveDarkSurface)
            {
                var c1 = sampledPrimaryCoverColor!.Value;
                var c2 = sampledSecondaryCoverColor ?? c1;
                var mid = Color.FromArgb(255,
                    (byte)((c1.R + c2.R) / 2),
                    (byte)((c1.G + c2.G) / 2),
                    (byte)((c1.B + c2.B) / 2));
                var darkCorner = Color.FromArgb(255, (byte)(c2.R * 0.45), (byte)(c2.G * 0.45), (byte)(c2.B * 0.45));
                var grad = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0.15, 0.05),
                    EndPoint = new Windows.Foundation.Point(0.9, 0.95)
                };
                grad.GradientStops.Add(new GradientStop { Color = c1, Offset = 0.0 });
                grad.GradientStops.Add(new GradientStop { Color = mid, Offset = 0.52 });
                grad.GradientStops.Add(new GradientStop { Color = darkCorner, Offset = 1.0 });
                audioBackdropBase.Background = grad;
            }
            else if (pureBlack)
            {
                audioBackdropBase.Background = new SolidColorBrush(Colors.Black);
            }
            else if (dark)
            {
                var grad = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0.1, 0),
                    EndPoint = new Windows.Foundation.Point(0.9, 1)
                };
                grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 34, 38, 48), Offset = 0.0 });
                grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 19, 21, 27), Offset = 0.6 });
                grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 13, 14, 18), Offset = 1.0 });
                audioBackdropBase.Background = grad;
            }
            else
            {
                var grad = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0.1, 0),
                    EndPoint = new Windows.Foundation.Point(0.9, 1)
                };
                grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 247, 248, 251), Offset = 0.0 });
                grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 234, 238, 245), Offset = 1.0 });
                audioBackdropBase.Background = grad;
            }
        }

        if (audioAmbientScrim is not null)
        {
            if (immersiveDarkSurface)
            {
                // 根据封面亮度自适应叠加渐变暗罩，既透出饱满的高斯模糊色彩光斑，又保障前景浅色控件清晰可读
                var extra = Math.Clamp((coverMeanLuminance - 0.35) * 95.0, 0.0, 62.0);
                var baseAlpha = pureBlack ? 118 : 74;
                var topAlpha = (byte)Math.Clamp((int)Math.Round(baseAlpha + extra), 56, 170);
                var midAlpha = (byte)Math.Clamp((int)Math.Round(baseAlpha * 0.72 + extra * 0.85), 40, 148);
                var bottomAlpha = (byte)Math.Clamp((int)Math.Round(baseAlpha + 68 + extra), 120, 212);

                var scrim = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0.5, 0.0),
                    EndPoint = new Windows.Foundation.Point(0.5, 1.0)
                };
                scrim.GradientStops.Add(new GradientStop { Color = Color.FromArgb(topAlpha, 8, 10, 14), Offset = 0.0 });
                scrim.GradientStops.Add(new GradientStop { Color = Color.FromArgb(midAlpha, 10, 12, 16), Offset = 0.42 });
                scrim.GradientStops.Add(new GradientStop { Color = Color.FromArgb(bottomAlpha, 6, 8, 12), Offset = 1.0 });
                audioAmbientScrim.Background = scrim;
            }
            else
            {
                audioAmbientScrim.Background = new SolidColorBrush(Colors.Transparent);
            }
        }

        var primaryFg = useLightInk ? Color.FromArgb(255, 246, 247, 250) : Color.FromArgb(255, 22, 24, 29);
        var secondaryFg = useLightInk ? Color.FromArgb(196, 232, 236, 244) : Color.FromArgb(180, 56, 61, 72);
        var primaryBrush = new SolidColorBrush(primaryFg);
        var secondaryBrush = new SolidColorBrush(secondaryFg);

        title.Foreground = primaryBrush;
        artist.Foreground = secondaryBrush;
        audioSpecText.Foreground = secondaryBrush;
        audioPosText.Foreground = secondaryBrush;
        audioDurText.Foreground = secondaryBrush;
        if (audioQueueCountText is not null) audioQueueCountText.Foreground = secondaryBrush;
        if (audioQueueCountPill is not null)
        {
            audioQueueCountPill.Background = new SolidColorBrush(useLightInk
                ? Color.FromArgb(24, 255, 255, 255)
                : Color.FromArgb(14, 15, 23, 42));
            audioQueueCountPill.BorderBrush = new SolidColorBrush(useLightInk
                ? Color.FromArgb(44, 255, 255, 255)
                : Color.FromArgb(26, 15, 23, 42));
        }

        RefreshAudioArtCardSurfaces();
        if (audioPlaceholderIcon is not null)
        {
            audioPlaceholderIcon.Foreground = secondaryBrush;
        }

        var toggleBg = useLightInk ? Colors.White : Color.FromArgb(255, 24, 27, 34);
        var toggleHoverBg = useLightInk ? Color.FromArgb(255, 236, 240, 246) : Color.FromArgb(255, 42, 46, 56);
        var togglePressBg = useLightInk ? Color.FromArgb(255, 218, 224, 232) : Color.FromArgb(255, 16, 18, 23);
        var toggleFg = useLightInk ? Color.FromArgb(255, 18, 20, 24) : Colors.White;
        var toggleBgBrush = new SolidColorBrush(toggleBg);
        var toggleFgBrush = new SolidColorBrush(toggleFg);
        toggleBtn.Resources["ButtonBackground"] = toggleBgBrush;
        toggleBtn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(toggleHoverBg);
        toggleBtn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(togglePressBg);
        toggleBtn.Resources["ButtonForeground"] = toggleFgBrush;
        toggleBtn.Resources["ButtonForegroundPointerOver"] = toggleFgBrush;
        toggleBtn.Resources["ButtonForegroundPressed"] = toggleFgBrush;
        toggleBtn.Background = toggleBgBrush;
        toggleBtn.Foreground = toggleFgBrush;
        play.Foreground = toggleFgBrush;

        var cornerStyle = (Style)Application.Current.Resources[useLightInk ? "OmniMediaOverlayButtonStyle" : "OmniSubtleIconButtonStyle"];
        foreach (var btn in new[] { popoutBtn, closeBtn, audioPrevBtn, audioNextBtn, audioQueueBtn, audioVolBtn, audioSpeedBtn })
        {
            if (btn is null) continue;
            if (!ReferenceEquals(btn.Style, cornerStyle)) btn.Style = cornerStyle;
            btn.Foreground = primaryBrush;
        }
        if (audioRepeatBtn is not null)
        {
            if (lastAudioRepeatLightInk != useLightInk)
            {
                lastAudioRepeatLightInk = useLightInk;
                audioRepeatBtn.Style = (Style)Application.Current.Resources[useLightInk ? "OmniMediaOverlayToggleStyle" : "OmniSubtleToggleButtonStyle"];
            }
            audioRepeatBtn.Foreground = primaryBrush;
        }

        ConfigureHairlineSlider(
            seek,
            activeColor: useLightInk ? Colors.White : Color.FromArgb(255, 24, 27, 34),
            trackColor: useLightInk ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(56, 24, 27, 34),
            thumbColor: useLightInk ? Colors.White : Color.FromArgb(255, 24, 27, 34));

        var isLightFlyout = ActualTheme == ElementTheme.Light;
        var flyoutActive = isLightFlyout ? Color.FromArgb(255, 24, 27, 34) : Color.FromArgb(242, 255, 255, 255);
        var flyoutTrack = isLightFlyout ? Color.FromArgb(56, 24, 27, 34) : Color.FromArgb(68, 255, 255, 255);
        var flyoutThumb = isLightFlyout ? Color.FromArgb(255, 24, 27, 34) : Colors.White;
        ConfigureHairlineSlider(volume, activeColor: flyoutActive, trackColor: flyoutTrack, thumbColor: flyoutThumb, isUpdating: () => updating);
        if (audioSpeedSlider is not null)
        {
            ConfigureHairlineSlider(audioSpeedSlider, activeColor: flyoutActive, trackColor: flyoutTrack, thumbColor: flyoutThumb);
        }
    }

    void DisposeAudioPresentation()
    {
        try { audioBlurredBackdrop?.Dispose(); } catch { }
        audioBlurredBackdrop = null;
        if (audioArtShadowHost is not null)
        {
            try { ElementCompositionPreview.SetElementChildVisual(audioArtShadowHost, null); } catch { }
        }
        if (audioCoverClipBox is not null)
        {
            try { ElementCompositionPreview.GetElementVisual(audioCoverClipBox).Clip = null; } catch { }
        }
        try { audioCoverClip?.Dispose(); } catch { }
        try { audioCoverClipGeo?.Dispose(); } catch { }
        audioCoverClip = null;
        audioCoverClipGeo = null;
        try { audioAlphaDropShadow?.Dispose(); } catch { }
        try { audioAlphaShadowVisual?.Dispose(); } catch { }
        audioAlphaDropShadow = null;
        audioAlphaShadowVisual = null;
    }
}
