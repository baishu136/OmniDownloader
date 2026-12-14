using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView
{
    readonly TextBlock audioPosText = new() { FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Text = "00:00" };
    readonly TextBlock audioDurText = new() { FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Text = "00:00", HorizontalAlignment = HorizontalAlignment.Right };
    readonly List<ToggleMenuFlyoutItem> playlistItems = new();
    Border? audioArtCard;
    SemanticMusicNoteIcon? audioPlaceholderIcon;
    Border? audioAmbientLayer;
    Button? audioQueueBtn;
    Button? audioVolBtn;
    Button? audioSpeedBtn;
    ToggleButton? audioRepeatBtn;
    Button? audioPrevBtn;
    Button? audioNextBtn;
    SemanticVolumeIcon? audioVolumeIcon;
    Color? sampledPrimaryCoverColor;
    Color? sampledSecondaryCoverColor;
    bool hasCoverArt;
    bool? lastAudioRepeatLightInk;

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
                    e.Handled = true;
                    return;
                case VirtualKey.Right:
                    engine.Set("time-pos", Math.Clamp(position + 5, 0, duration));
                    e.Handled = true;
                    return;
                case VirtualKey.Up:
                case VirtualKey.Down:
                    volume.Value = Math.Clamp(volume.Value + (e.Key == VirtualKey.Up ? 5 : -5), 0, 150);
                    e.Handled = true;
                    return;
                case VirtualKey.M:
                    ToggleMute();
                    e.Handled = true;
                    return;
            }
        };

        // 氛围渐变背景层（提取专辑封面主色后平滑渲染弥散氛围光感，作为纯背景媒体层参与进出裁剪变形）
        audioAmbientLayer = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        root.Children.Add(audioAmbientLayer);
        transitionMediaLayer = audioAmbientLayer;

        var audioChromeLayer = new Grid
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

        // 中央数字海报主体（自适应缩放，保障窄窗和全工作区都留白充裕、比例匀称）
        audioArtCard = new Border
        {
            Width = 212,
            Height = 212,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var artHost = new Grid();
        audioPlaceholderIcon = new SemanticMusicNoteIcon
        {
            IconSize = 56,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        artHost.Children.Add(audioPlaceholderIcon);
        artHost.Children.Add(cover);
        audioArtCard.Child = artHost;
        audioArtCard.Tapped += (_, _) => Toggle();

        title.FontSize = 19;
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.TextAlignment = TextAlignment.Center;
        title.Margin = new Thickness(0, 10, 0, 0);

        artist.FontSize = 13;
        artist.HorizontalAlignment = HorizontalAlignment.Center;
        artist.TextAlignment = TextAlignment.Center;
        artist.Margin = new Thickness(0, 0, 0, 8);

        seek.Margin = new Thickness(0, 4, 0, 0);
        var timeRow = new Grid { Margin = new Thickness(0, -4, 0, 6) };
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(audioPosText, 0);
        Grid.SetColumn(audioDurText, 1);
        timeRow.Children.Add(audioPosText);
        timeRow.Children.Add(audioDurText);

        // 居中三键主控：上一曲 · 圆形大播放键 · 下一曲
        audioPrevBtn = OverlayBtn(new SemanticSkipTrackIcon { IsNext = false, IconSize = 17 }, () => Step(-1), "MediaPrevious", "上一曲", size: 40);
        audioNextBtn = OverlayBtn(new SemanticSkipTrackIcon { IsNext = true, IconSize = 17 }, () => Step(1), "MediaNext", "下一曲", size: 40);

        toggleBtn.Width = toggleBtn.Height = 52;
        toggleBtn.MinWidth = toggleBtn.MinHeight = 52;
        toggleBtn.CornerRadius = new CornerRadius(8);
        toggleBtn.BorderThickness = new Thickness(0);
        toggleBtn.Padding = new Thickness(0);
        Motion.SetPressFeedback(toggleBtn, true);

        var transport = Row(20, audioPrevBtn, toggleBtn, audioNextBtn);
        transport.Margin = new Thickness(0, 6, 0, 0);

        var audioControlsStack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        audioControlsStack.Children.Add(title);
        audioControlsStack.Children.Add(artist);
        audioControlsStack.Children.Add(seek);
        audioControlsStack.Children.Add(timeRow);
        audioControlsStack.Children.Add(transport);

        var centerPoster = new StackPanel
        {
            Width = 328,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        centerPoster.Children.Add(audioArtCard);
        centerPoster.Children.Add(audioControlsStack);

        audioChromeLayer.Children.Add(new Viewbox
        {
            Child = centerPoster,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 46, 24, 54)
        });

        // 底部左右边角极简辅控：左下播放队列清单，右下音量 / 倍速 / 循环
        playlistItems.Clear();
        playlist.Items.Clear();
        playlist.Placement = FlyoutPlacementMode.Top;
        for (int i = 0; i < items.Count; i++)
        {
            int n = i;
            var itemTitle = string.IsNullOrWhiteSpace(items[i].Title) ? Path.GetFileName(items[i].LocalFilePath) ?? $"#{i + 1}" : items[i].Title;
            var option = new ToggleMenuFlyoutItem { Text = itemTitle, IsChecked = i == index };
            option.Click += (_, _) => Load(n);
            playlistItems.Add(option);
            playlist.Items.Add(option);
        }

        audioQueueBtn = OverlayBtn(new SemanticQueueListIcon { IconSize = 16 }, () => { }, "MediaPlaylist", "播放队列");
        audioQueueBtn.Flyout = playlist;

        audioVolumeIcon = new SemanticVolumeIcon { IconSize = 15 };
        volume.ValueChanged += (_, e) => { if (audioVolumeIcon is not null) audioVolumeIcon.IsMuted = e.NewValue <= 0.1; };
        audioVolBtn = OverlayBtn(audioVolumeIcon, () => { }, "MediaVolume", "音量");
        var volFlyout = new Flyout { Content = volume };
        NativeShellHelper.ConfigureFlyout(volFlyout);
        audioVolBtn.Flyout = volFlyout;

        var speedSlider = new Slider { Minimum = .25, Maximum = 3, StepFrequency = .25, Value = 1, Width = 148 };
        audioSpeedBtn = OverlayBtn(new TextBlock { Text = "1×", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium }, () => { }, "MediaSpeed", "播放速度");
        audioSpeedBtn.Width = double.NaN;
        audioSpeedBtn.MinWidth = 34;
        audioSpeedBtn.Padding = new Thickness(8, 0, 8, 0);
        var speedFlyout = new Flyout { Content = speedSlider };
        NativeShellHelper.ConfigureFlyout(speedFlyout);
        audioSpeedBtn.Flyout = speedFlyout;
        speedSlider.ValueChanged += (_, e) =>
        {
            engine.Set("speed", e.NewValue);
            if (audioSpeedBtn.Content is TextBlock tb)
            {
                tb.Text = $"{e.NewValue:0.##}×";
                tb.FontWeight = Math.Abs(e.NewValue - 1.0) < 0.01 ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Bold;
            }
        };

        audioRepeatBtn = OverlayToggle(new SemanticRefreshIcon { IconSize = 15 }, on =>
        {
            loop = on;
            Repeat();
        }, "MediaRepeat", "循环播放");

        var bottomCornerBar = new Grid
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(16, 0, 16, 14)
        };
        bottomCornerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomCornerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        audioQueueBtn.HorizontalAlignment = HorizontalAlignment.Left;
        var bottomRight = Row(4, audioVolBtn, audioSpeedBtn, audioRepeatBtn);
        Grid.SetColumn(bottomRight, 1);
        bottomCornerBar.Children.Add(audioQueueBtn);
        bottomCornerBar.Children.Add(bottomRight);

        audioChromeLayer.Children.Add(bottomCornerBar);
        audioChromeLayer.Children.Add(topBar);
        // 封面卡片作为独立 Hero 实景目标原位交叉溶解，不随其余控件做延迟淡入与垂直位移
        transitionChromeElements.Add(topBar);
        transitionChromeElements.Add(bottomCornerBar);
        transitionChromeElements.Add(audioControlsStack);

        RefreshAudioThemePalette();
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
    }

    async Task UpdateAudioAmbientBackdropAsync(byte[]? coverBytes, int generation)
    {
        if (coverBytes is not { Length: > 0 })
        {
            sampledPrimaryCoverColor = null;
            sampledSecondaryCoverColor = null;
            RefreshAudioThemePalette();
            return;
        }

        try
        {
            var sampled = await Task.Run(() => SampleCoverPalette(coverBytes));
            if (disposed || generation != loadGeneration) return;
            sampledPrimaryCoverColor = sampled.Primary;
            sampledSecondaryCoverColor = sampled.Secondary;
        }
        catch
        {
            sampledPrimaryCoverColor = null;
            sampledSecondaryCoverColor = null;
        }
        if (!disposed && generation == loadGeneration)
        {
            RefreshAudioThemePalette();
        }
    }

    static (Color Primary, Color Secondary) SampleCoverPalette(byte[] bytes)
    {
        using var img = new ImageMagick.MagickImage(bytes, new ImageMagick.MagickReadSettings { FrameCount = 1 });
        img.AutoOrient();
        img.ColorSpace = ImageMagick.ColorSpace.sRGB;
        img.Resize(new ImageMagick.MagickGeometry(6, 6) { IgnoreAspectRatio = true });
        using var pixels = img.GetPixels();
        var data = pixels.ToByteArray(ImageMagick.PixelMapping.RGB)!;

        // 分别取左半区与右半区做色调采样，构造斜向温暖/深邃的封面弥散氛围渐变
        long lr = 0, lg = 0, lb = 0, lc = 0;
        long rr = 0, rg = 0, rb = 0, rc = 0;
        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 6; x++)
            {
                int i = (y * 6 + x) * 3;
                if (x < 3) { lr += data[i]; lg += data[i + 1]; lb += data[i + 2]; lc++; }
                else { rr += data[i]; rg += data[i + 1]; rb += data[i + 2]; rc++; }
            }
        }
        static Color Darken(long rSum, long gSum, long bSum, long count, double gain, Color floor)
        {
            if (count <= 0) return floor;
            byte ch(long sum, byte baseVal) => (byte)Math.Clamp((int)Math.Round((sum / (double)count) * gain + baseVal * (1.0 - gain * 0.7)), 14, 158);
            return Color.FromArgb(255, ch(rSum, floor.R), ch(gSum, floor.G), ch(bSum, floor.B));
        }

        return (
            Darken(lr, lg, lb, lc, 0.56, Color.FromArgb(255, 36, 30, 28)),
            Darken(rr, rg, rb, rc, 0.40, Color.FromArgb(255, 18, 22, 28))
        );
    }

    void RefreshAudioThemePalette()
    {
        if (disposed) return;
        if (disposed || !audio || audioAmbientLayer is null) return;
        var dark = ActualTheme == ElementTheme.Dark;
        var pureBlack = dark && services.LocalState.Current.UsePureBlackDarkMode;

        // 当有专辑封面采样色时，始终采用概念图式沉浸暗调弥散海报背景；无封面时按主题适配浅灰雾或深邃夜色
        var immersiveDarkSurface = hasCoverArt && sampledPrimaryCoverColor.HasValue;
        var useLightInk = immersiveDarkSurface || dark;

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
            audioAmbientLayer.Background = grad;
        }
        else if (pureBlack)
        {
            audioAmbientLayer.Background = new SolidColorBrush(Colors.Black);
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
            audioAmbientLayer.Background = grad;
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
            audioAmbientLayer.Background = grad;
        }

        var primaryFg = useLightInk ? Color.FromArgb(255, 246, 247, 250) : Color.FromArgb(255, 22, 24, 29);
        var secondaryFg = useLightInk ? Color.FromArgb(196, 232, 236, 244) : Color.FromArgb(180, 56, 61, 72);
        var primaryBrush = new SolidColorBrush(primaryFg);
        var secondaryBrush = new SolidColorBrush(secondaryFg);

        title.Foreground = primaryBrush;
        artist.Foreground = secondaryBrush;
        audioPosText.Foreground = secondaryBrush;
        audioDurText.Foreground = secondaryBrush;

        if (audioArtCard is not null)
        {
            audioArtCard.Background = new SolidColorBrush(useLightInk
                ? Color.FromArgb(44, 255, 255, 255)
                : Color.FromArgb(22, 18, 20, 24));
            audioArtCard.BorderBrush = new SolidColorBrush(useLightInk
                ? Color.FromArgb(38, 255, 255, 255)
                : Color.FromArgb(24, 18, 20, 24));
        }
        if (audioPlaceholderIcon is not null)
        {
            audioPlaceholderIcon.Foreground = secondaryBrush;
        }

        // 中央主圆按钮始终高对比：暗背景用纯白圆配深墨图标，浅背景用深墨圆配纯白图标，并同步覆写悬停/按压态资源防止默认 Button 模板变灰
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

        // 其余极简无框图标适配对应主题对比色（Overlay 按钮样式 vs 浅色微妙样式）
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
                if (useLightInk)
                {
                    audioRepeatBtn.Style = (Style)Application.Current.Resources["OmniMediaOverlayToggleStyle"];
                }
                else
                {
                    audioRepeatBtn.ClearValue(StyleProperty);
                    audioRepeatBtn.Background = new SolidColorBrush(Colors.Transparent);
                    audioRepeatBtn.BorderThickness = new Thickness(0);
                }
            }
            audioRepeatBtn.Foreground = primaryBrush;
        }

        ConfigureHairlineSlider(
            seek,
            activeColor: useLightInk ? Colors.White : Color.FromArgb(255, 24, 27, 34),
            trackColor: useLightInk ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(56, 24, 27, 34),
            thumbColor: useLightInk ? Colors.White : Color.FromArgb(255, 24, 27, 34));
    }
}
