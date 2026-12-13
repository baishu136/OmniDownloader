using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView : UserControl, IDisposable
{
    static PlaybackView? active;
    readonly IReadOnlyList<DownloadTask> items;
    readonly AppServices services;
    readonly MpvEngine engine;
    readonly Grid root = new();
    readonly TextBlock title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock artist = new() { Opacity = .7 };
    readonly TextBlock clock = new() { FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    readonly Slider seek = new() { Maximum = 1, MinWidth = 100 };
    readonly Image cover = new() { Stretch = Stretch.UniformToFill };
    readonly SemanticPlayPauseIcon play = new(), miniPlay = new();
    readonly Button miniTitle = new() { MaxWidth = 230 };
    readonly bool audio;
    readonly MenuFlyout playlist = new();
    readonly MenuFlyout tracks = new();
    Window? popup;
    Border? miniBar;
    internal Task Released => engine.Completion;
    int index;
    bool paused, updating, loop, disposed;
    double position, duration;
    internal string MediaKind => audio ? "audio" : "video";
    internal bool BackgroundAudio => audio && !disposed && popup == null;
    internal static void Open(AppServices services, IReadOnlyList<DownloadTask> items, int index)
    {
        active?.Close();
        var view = new PlaybackView(services, items, index);
        active = view;
        if (!services.ShowWorkspace(view)) view.Dispose();
    }
    internal static async Task ReleaseAsync(IEnumerable<string?> paths)
    {
        if (active is not { } view || !view.items.Any(t => paths.Contains(t.LocalFilePath, StringComparer.OrdinalIgnoreCase))) return;
        view.Close();
        await view.engine.Completion;
    }
    internal static void Stop() => active?.Dispose();
    static Button Btn(object content, Action click)
    {
        var b = new Button { Content = content, Padding = new Thickness(8), MinWidth = 32, VerticalAlignment = VerticalAlignment.Center };
        Motion.SetPressFeedback(b, true);
        b.Click += (_, _) => click();
        return b;
    }
    static StackPanel Row(params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }
    static void Menu(MenuFlyout menu, string label, Action action)
    {
        var option = new MenuFlyoutItem { Text = label };
        option.Click += (_, _) => action();
        menu.Items.Add(option);
    }
    PlaybackView(AppServices services, IReadOnlyList<DownloadTask> items, int start)
    {
        this.services = services; this.items = items; index = start;
        audio = OmniDomainLogic.ResolveMediaViewKind(items[index]) == MediaViewKind.Audio;
        NativeShellHelper.ConfigureFlyout(playlist);
        NativeShellHelper.ConfigureFlyout(tracks);
        Content = root;
        // Audio inherits the workspace ThemeResource or the detached window backdrop.
        var close = Btn(new SemanticInlineInputActionIcon { HasInput = true }, Close);
        var volume = new Slider { Minimum = 0, Maximum = 150, Value = 100, Width = 150 };
        var toggle = Btn(play, Toggle); toggle.Width = toggle.Height = 44; toggle.CornerRadius = new CornerRadius(22);
        Identify(toggle, "MediaToggle");
        engine = new MpvEngine(DispatcherQueue, audio);
        if (audio)
        {
            IsTabStop = true;
            Loaded += (_, _) => { if (!disposed && popup == null) Focus(FocusState.Programmatic); };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Escape) return;
                e.Handled = true;
                Close();
            };
            var export = Btn(new SemanticExportIcon(), Popout);
            Identify(export, "MediaPopout"); Identify(close, "MediaClose");
            var top = Row(export, close);
            top.HorizontalAlignment = HorizontalAlignment.Right; top.VerticalAlignment = VerticalAlignment.Top; top.Margin = new Thickness(8);
            for (int i = 0; i < items.Count; i++) { int n = i; Menu(playlist, items[i].Title, () => Load(n)); }
            playlist.Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top;
            var list = Btn(new SemanticMoreIcon(), () => { }); list.Flyout = playlist;
            var speed = new Slider { Minimum = .25, Maximum = 3, StepFrequency = .25, Value = 1, Width = 150 };
            var options = Btn("1×", () => { });
            var panel = new StackPanel(); panel.Children.Add(volume); panel.Children.Add(speed);
            options.Flyout = new Flyout { Content = panel };
            var repeat = Btn(new SemanticRefreshIcon(), () => { loop = !loop; Repeat(); });
            var prev = Btn(new SemanticSkipTrackIcon { IsNext = false }, () => Step(-1));
            var next = Btn(new SemanticSkipTrackIcon(), () => Step(1));
            Identify(next, "MediaNext"); Identify(prev, "MediaPrevious");
            speed.ValueChanged += (_, e) => { engine.Set("speed", e.NewValue); options.Content = $"{e.NewValue:0.##}×"; };
            var card = new StackPanel { Width = 332, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var art = new Grid { Width = 200, Height = 200, CornerRadius = new CornerRadius(22), Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] };
            art.Children.Add(new SemanticMusicNoteIcon { IconSize = 56, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }); art.Children.Add(cover);
            title.HorizontalAlignment = artist.HorizontalAlignment = HorizontalAlignment.Center;
            foreach (var control in new UIElement[] { art, title, artist, seek, clock, Row(repeat, prev, toggle, next, options), list }) card.Children.Add(control);
            list.HorizontalAlignment = HorizontalAlignment.Right;
            root.Children.Add(new Viewbox { Child = card, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(12, 48, 12, 8) });
            root.Children.Add(top);
        }
        else BuildVideo(close, toggle, volume);
        engine.Changed += Changed;
        seek.ValueChanged += (_, e) => { if (!updating) engine.Set("time-pos", e.NewValue); };
        volume.ValueChanged += (_, e) => engine.Set("volume", e.NewValue);
        Loaded += FirstLoad;
    }
    void FirstLoad(object sender, RoutedEventArgs args) { Loaded -= FirstLoad; if (audio) Load(index); else StartVideo(); }
    void Repeat() => engine.Command("set", "loop-file", loop ? "inf" : "no");
    void Toggle() { if (duration > 0 && position >= duration - .15) { engine.Set("time-pos", 0); paused = true; } engine.Command("set", "pause", paused ? "no" : "yes"); }
    void Step(int delta) => Load((index + items.Count + delta) % items.Count);
    async void Load(int n)
    {
        try
        {
            if (disposed) return;
            index = n;
            if (!audio && videoHost == 0) return;
            var item = items[n];
            videoInfo = null;
            title.Text = item.Title; artist.Text = item.Author; miniTitle.Content = item.Title;
            cover.Source = null; position = duration = 0;
            if (!audio) UpdateDetails();
            engine.Command("loadfile", File.Exists(item.LocalFilePath) ? item.LocalFilePath! : services.ApiClient.BuildAbsoluteUrl($"/api/tasks/{Uri.EscapeDataString(item.Id)}/view"), "replace");
            engine.Command("set", "pause", "no");
            if (audio)
            {
                var bitmap = await NativeShellHelper.LoadImageAsync(item.ThumbnailUrl, 400, taskId: item.Id);
                if (!disposed && index == n) cover.Source = bitmap;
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
            case "time-pos": position = value; break;
            case "duration": duration = value; break;
            case "pause": paused = value != 0; play.IsPlaying = miniPlay.IsPlaying = !paused; return;
            case "eof-reached": if (value == 1 && !loop && index + 1 < items.Count) Step(1); return;
            case "error": services.MainVm.Notify(services.Loc.T("播放失败"), InfoBarSeverity.Error); return;
            default: return;
        }
        updating = true;
        seek.Maximum = Math.Max(1, duration); seek.Value = Math.Clamp(position, 0, seek.Maximum);
        updating = false;
        clock.Text = Time(position) + " / " + Time(duration);
    }
    internal FrameworkElement Mini()
    {
        if (miniBar is not null) return miniBar;
        var row = Row(miniTitle, Btn(miniPlay, Toggle), Btn(new SemanticSkipTrackIcon(), () => Step(1)), Btn(new SemanticInlineInputActionIcon { HasInput = true }, Close));
        miniTitle.Click += Return;
        return miniBar = new Border { Child = row, CornerRadius = new CornerRadius(16), Padding = new Thickness(8), Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
    }
    void Return(object sender, RoutedEventArgs args)
    {
        if (disposed) return;
        services.SetMiniPlayback(null); services.ShowWorkspace(this);
    }
    void Popout()
    {
        if (popup != null) return;
        if (previous != null) Fullscreen();
        if (root.Children.Last() is StackPanel header) header.Children[audio ? 0 : 1].Visibility = Visibility.Collapsed;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        popup = new Window { Title = title.Text, SystemBackdrop = new MicaBackdrop() };
        services.RegisterSecondaryWindow(popup);
        services.DetachPlayback(this);
        popup.Content = this;
        popup.AppWindow.Resize(audio ? new SizeInt32((int)(400 * scale), (int)(520 * scale)) : new SizeInt32(1040, 680));
        ApplyPopupTheme();
        services.MainVm.ThemeAppearanceChanged += ThemeChanged;
        popup.Closed += (_, _) => { previous = null; Dispose(); }; popup.Activate();
    }
    void ThemeChanged(object? sender, (string Theme, bool PureBlack) args) => ApplyPopupTheme();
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
        videoHost = 0;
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
        idle?.Stop(); hudTimer?.Stop();
        idle = null; hudTimer = null;
        BeforeWorkspaceDetach();
        if (active == this) active = null;
        services.Loc.LanguageChanged -= VideoLanguageChanged;
        engine.Metadata -= MetadataChanged; engine.Tracks -= SetTracks; engine.Changed -= Changed; engine.Dispose();
        popup = null;
    }
}

internal sealed class SemanticMusicNoteIcon : SemanticIconBase
{
    protected override void OnSettleImmediate() { }
    public SemanticMusicNoteIcon()
    {
        IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.5, 11), (5.5, 3.9), (13.5, 2.3), (13.5, 10))), strokeThickness: 1.1));
        foreach (var (x, y) in new[] { (3.7, 12.0), (11.7, 10.5) })
            IconCanvas.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false,
                (x - 1.8, y), (x - 1.2, y - 1.2), (x + 0.7, y - 1.6), (x + 1.8, y - 1), (x + 1.8, y + 0.3), (x + 0.7, y + 1.3), (x - 1, y + 1.4), (x - 1.8, y + 0.6))), strokeThickness: 1.1));
    }
}
