using System.IO.Compression;
using Microsoft.Graphics.Canvas.UI.Xaml;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

public sealed partial class NativeImageGalleryView : UserControl, IDisposable
{
    private readonly AppServices _services;
    private readonly IReadOnlyList<NativeImageEntry> _entries;
    private readonly string _title;
    private readonly Window? _owner;
    private readonly Action _close;
    private byte[]? _bytes;
    private string _format = "";
    private Windows.Foundation.Point? _dragStart;
    private Windows.Foundation.Point _offset;
    private ImageDecodePipeline? _decoder;
    private CancellationTokenSource? _load;
    private int _index, _generation;
    private bool _transparent, _disposed, _fit = true;
    public FrameworkElement TitleBar => DragRegion;

    public NativeImageGalleryView(AppServices services, string title, IReadOnlyList<NativeImageEntry> entries,
        int index = 0, Window? owner = null, Action? close = null)
    {
        _services = services; _title = title; _entries = entries;
        _index = Math.Clamp(index, 0, Math.Max(0, entries.Count - 1)); _owner = owner;
        _close = close ?? services.CloseWorkspace;
        InitializeComponent();
        PinButton.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        PopoutButton.Visibility = owner is null ? Visibility.Visible : Visibility.Collapsed;
        DragRegion.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        Paging.Visibility = entries.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _services.Loc.LanguageChanged += LanguageChanged;
        Scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(Scroller_PointerWheelChanged), true);
        Loaded += OnLoaded; Unloaded += OnUnloaded;
        ActualThemeChanged += ThemeChanged;

        LeftEdge.PointerExited += (_, _) => Motion.SetVisible(LeftEdge, false);

        RightEdge.PointerExited += (_, _) => Motion.SetVisible(RightEdge, false);
    }
    private async void OnLoaded(object sender, RoutedEventArgs e) { Focus(FocusState.Programmatic); await LoadCurrentAsync(); }
    private void OnUnloaded(object sender, RoutedEventArgs e) => Dispose();
    private void ThemeChanged(FrameworkElement sender, object args) => Checkerboard.Invalidate();
    private void Checkerboard_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var pure = dark && _services.LocalState.Current.UsePureBlackDarkMode;
        var basis = pure ? Microsoft.UI.Colors.Black : dark ? Windows.UI.Color.FromArgb(255, 13, 15, 19) : Windows.UI.Color.FromArgb(255, 242, 243, 245);
        var tile = dark ? Windows.UI.Color.FromArgb(255, 23, 25, 29) : Windows.UI.Color.FromArgb(255, 229, 231, 234);
        args.DrawingSession.Clear(basis);
        if (_entries.Count == 0 || !_transparent) return;
        for (var y = 0; y < sender.ActualHeight; y += 12)
            for (var x = 0; x < sender.ActualWidth; x += 12)
                if (((x / 12 + y / 12) & 1) == 0) args.DrawingSession.FillRectangle(x, y, 12, 12, tile);
    }
    private async Task LoadCurrentAsync()
    {
        if (_disposed || _entries.Count == 0) return;
        _load?.Cancel(); _load?.Dispose(); _decoder?.Dispose(); Picture.Source = null;
        var cts = _load = new CancellationTokenSource(); var gen = ++_generation; var token = cts.Token;
        var decoder = new ImageDecodePipeline(DispatcherQueue); _decoder = decoder;
        var entry = _entries[_index];
        _bytes = null;
        GalleryCopy.IsEnabled = false;
        MetadataText.Text = "";
        TitleText.Text = string.IsNullOrWhiteSpace(entry.Title) ? Path.GetFileName(entry.LocalFilePath) : entry.Title;
        CounterText.Text = $"{_index + 1}/{_entries.Count}"; StatusText.Text = _services.Loc.T("正在加载...");
        try
        {
            byte[]? bytes;
            string name;
            if (File.Exists(entry.LocalFilePath)) { name = entry.LocalFilePath; bytes = await File.ReadAllBytesAsync(name, token); }
            else if (!string.IsNullOrEmpty(entry.ZipArchivePath))
            {
                name = entry.ZipEntryName;
                bytes = await Task.Run(() =>
                {
                    using var zip = ZipFile.OpenRead(entry.ZipArchivePath);
                    var item = zip.GetEntry(entry.ZipEntryName) ?? throw new FileNotFoundException(entry.ZipEntryName);
                    using var input = item.Open(); using var memory = new MemoryStream();
                    input.CopyTo(memory); return memory.ToArray();
                }, token);
            }
            else { name = entry.RemoteUrl; bytes = await NativeShellHelper.FetchPreviewImageBytesAsync(entry.RemoteUrl, entry.TaskId, token); }
            token.ThrowIfCancellationRequested();
            if (bytes is null) throw new InvalidOperationException(_services.Loc.T("图片加载失败"));
            var source = await decoder.DecodeAsync(bytes, name, cancellationToken: token);
            if (_disposed || gen != _generation) return;
            _transparent = decoder.HasAlpha;
            Checkerboard.Invalidate();
            Picture.Source = source; Picture.Width = decoder.Width; Picture.Height = decoder.Height;
            _bytes = bytes;
            _format = decoder.Format;
            GalleryCopy.IsEnabled = source is not null;
            UpdateDetails();
            StatusText.Text = source is null ? _services.Loc.T("图片加载失败") : "";
            _fit = true; Fit();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_disposed && gen == _generation) StatusText.Text = _services.Loc.TranslateBackendText(ex.Message); AppServices.WriteCrashLog("Gallery.Decode", ex); }
    }
    private void Fit()
    {
        if (_decoder is null || _decoder.Width <= 0) return;
        Zoom((float)Math.Min(1, Math.Min(Scroller.ActualWidth / _decoder.Width, Scroller.ActualHeight / _decoder.Height)), true);
    }
    private void Zoom(float factor, bool fit = false) { _fit = fit; Scroller.ChangeView(null, null, Math.Clamp(factor, .1f, 10), true); }
    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e) { if (_fit) Fit(); }
    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => ZoomButton.Content = $"{Scroller.ZoomFactor * 100:N0}%";
    private void Scroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e) { Zoom(Scroller.ZoomFactor * (e.GetCurrentPoint(Scroller).Properties.MouseWheelDelta > 0 ? 1.15f : 1 / 1.15f)); e.Handled = true; }
    private void Scroller_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) { if (_fit) Zoom(1); else { _fit = true; Fit(); } e.Handled = true; }
    private async void Previous_Click(object sender, RoutedEventArgs e) { if (_entries.Count < 2) return; _index = (_index + _entries.Count - 1) % _entries.Count; await LoadCurrentAsync(); }
    private async void Next_Click(object sender, RoutedEventArgs e) { if (_entries.Count < 2) return; _index = (_index + 1) % _entries.Count; await LoadCurrentAsync(); }
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(Scroller.ZoomFactor / 1.25f);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(Scroller.ZoomFactor * 1.25f);
    private void Fit_Click(object sender, RoutedEventArgs e) { _fit = true; Fit(); }
    private void Actual_Click(object sender, RoutedEventArgs e) => Zoom(1);
    private void Pin_Click(object sender, RoutedEventArgs e) => NativeShellHelper.SetAlwaysOnTop(_owner, PinButton.IsChecked == true);
    private void Close_Click(object sender, RoutedEventArgs e) => _close();
    private void Popout_Click(object sender, RoutedEventArgs e) { var window = new NativeImageViewerWindow(_services, _title, _entries, _index); _close(); window.Activate(); }
    private void External_Click(object sender, RoutedEventArgs e) { var path = _entries[_index].LocalFilePath; if (File.Exists(path)) NativeShellHelper.OpenWithShell(path); }
    private async void Locate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var item = _entries[_index]; if (!string.IsNullOrEmpty(item.TaskId)) await _services.ApiClient.OpenTaskFileAsync(item.TaskId);
            else { var path = string.IsNullOrEmpty(item.LocalFilePath) ? item.ZipArchivePath : item.LocalFilePath; if (File.Exists(path)) NativeShellHelper.OpenWithShell(Path.GetDirectoryName(path)!); }
        }
        catch (Exception ex) { AppServices.WriteCrashLog("Gallery.Locate", ex); }
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        try
        {
            var item = _entries[_index];
            if (item.AllowDownloadSingle)
                await _services.ApiClient.SubmitDownloadTasksAsync([new CreateTaskItem { Url = item.PostUrl, Title = item.Title, Author = item.Author, DownloadType = "IMAGE", ImagePlatform = item.Platform, SelectedImageIds = [item.ImageResourceId], MediaId = item.ContentId }]);
            else
            {
                var owner = _owner ?? _services.Dialogs.OwnerWindow;
                if (owner is null) return;
                var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = Path.GetFileName(string.IsNullOrEmpty(item.LocalFilePath) ? item.ZipEntryName : item.LocalFilePath) };
                picker.FileTypeChoices.Add(_services.Loc.T("图片"), [Path.GetExtension(picker.SuggestedFileName) is { Length: > 0 } ext ? ext : ".png"]);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                var destination = await picker.PickSaveFileAsync();
                if (destination is null) return;
                if (File.Exists(item.LocalFilePath)) File.Copy(item.LocalFilePath, destination.Path, true);
                else if (File.Exists(item.ZipArchivePath)) { using var zip = ZipFile.OpenRead(item.ZipArchivePath); zip.GetEntry(item.ZipEntryName)?.ExtractToFile(destination.Path, true); }
            }
        }
        catch (Exception ex) { _services.MainVm.Notify(ex.Message, InfoBarSeverity.Error); AppServices.WriteCrashLog("Gallery.Save", ex); }
        finally { if (!_disposed) SaveButton.IsEnabled = true; }
    }
    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_entries.Count < 2) return;
        var x = e.GetCurrentPoint(CanvasRoot).Position.X;
        if (x < 72) Motion.SetVisible(LeftEdge, true);
        if (x > CanvasRoot.ActualWidth - 72) Motion.SetVisible(RightEdge, true);
    }
    private void Picture_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(Picture).Properties.IsLeftButtonPressed ||
            (Scroller.ScrollableWidth <= 0 && Scroller.ScrollableHeight <= 0)) return;
        if (!Picture.CapturePointer(e.Pointer)) return;
        _dragStart = e.GetCurrentPoint(CanvasRoot).Position;
        _offset = new(Scroller.HorizontalOffset, Scroller.VerticalOffset);
    }

    private void Picture_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is not { } start) return;
        var point = e.GetCurrentPoint(CanvasRoot).Position;
        Scroller.ChangeView(_offset.X + start.X - point.X, _offset.Y + start.Y - point.Y, null, true);
    }

    private void Picture_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is null) return;
        _dragStart = null;
        Picture.ReleasePointerCapture(e.Pointer);
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        UpdateDetails();
        Motion.SetVisible(GalleryDetailsHud, GalleryDetails.IsChecked == true, MotionProfile.Transient, -4);
    }

    private void LanguageChanged(object? sender, string language) => UpdateDetails();

    private void UpdateDetails()
    {
        if (_disposed || _decoder is null || _bytes is null) return;
        string T(string key) => _services.Loc.T(key);
        MetadataText.Text = string.Join("\n",
            $"{T("分辨率")}   {_decoder.Width} × {_decoder.Height}",
            $"{T("图片格式")}   {_format}",
            $"{T("文件大小")}   {_bytes.Length / 1024.0:N1} KiB") +
            (_entries.Count > 1 ? "\n" + CounterText.Text : "");
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_bytes is not { } bytes || _load is null || _disposed) return;
        GalleryCopy.IsEnabled = false;
        var token = _load.Token;
        try
        {
            var png = await Task.Run(() =>
            {
                if (bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return bytes;
                using var image = new ImageMagick.MagickImage(bytes, new ImageMagick.MagickReadSettings { FrameCount = 1 });
                image.AutoOrient();
                token.ThrowIfCancellationRequested();
                return image.ToByteArray(ImageMagick.MagickFormat.Png);
            }, token);
            token.ThrowIfCancellationRequested();
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer()).AsTask(token);
            token.ThrowIfCancellationRequested();
            stream.Seek(0);
            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            CopyIcon.NotifyCopyResult(true);
            _services.MainVm.Notify(_services.Loc.T("图片已复制"), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            CopyIcon.NotifyCopyResult(false);
            _services.MainVm.Notify(_services.Loc.T("图片复制失败"), InfoBarSeverity.Error);
        }
        finally { if (!token.IsCancellationRequested) GalleryCopy.IsEnabled = true; }
    }

    private void Canvas_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key) { case VirtualKey.Left: Previous_Click(this, new()); break; case VirtualKey.Right: Next_Click(this, new()); break; case VirtualKey.Escape: _close(); break; case VirtualKey.Number0: Fit(); break; case VirtualKey.Number1: Zoom(1); break; default: return; }
        e.Handled = true;
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _load?.Cancel(); _load?.Dispose(); _load = null;
        _services.Loc.LanguageChanged -= LanguageChanged;
        _bytes = null;
        _decoder?.Dispose(); _decoder = null; Picture.Source = null;
        Loaded -= OnLoaded; Unloaded -= OnUnloaded; ActualThemeChanged -= ThemeChanged; Checkerboard.RemoveFromVisualTree();
    }
}
