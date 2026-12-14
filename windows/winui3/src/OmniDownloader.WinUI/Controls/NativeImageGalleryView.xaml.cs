using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

public sealed partial class NativeImageGalleryView : UserControl, IDisposable, IMediaTransitionView
{
    private readonly AppServices _services;
    private readonly IReadOnlyList<NativeImageEntry> _entries;
    private readonly IReadOnlyList<GalleryThumbItem> _thumbItems;
    private readonly string _title;
    private readonly Window? _owner;
    private readonly Action _close;
    private readonly SemaphoreSlim _thumbGate = new(3, 3);
    private readonly object _zipLock = new();
    private readonly HashSet<int> _thumbRequested = new();
    private readonly CancellationTokenSource _lifetime = new();

    private byte[]? _bytes;
    private string _format = "";
    private Windows.Foundation.Point? _dragStart;
    private Windows.Foundation.Point _offset;
    private ImageDecodePipeline? _decoder;
    private CancellationTokenSource? _load;
    private int _index, _generation;
    private int _rotationDegrees;
    private bool _mirrored;
    private bool _transparent, _disposed, _fit = true;
    private bool _isGridMode;
    private bool _isSidebarOpen;
    private bool _isInfoTab;
    private bool _inTransition;
    private bool _transitionChromeRevealed;
    private bool _transitionClosing;
    private ImageSource? _transitionHeroFallbackSource;
    private GalleryCanvasBackdropMode _backdropMode = GalleryCanvasBackdropMode.AutoCheckerboard;

    public FrameworkElement TitleBar => DragRegion;
    public FrameworkElement TransitionMediaLayer => TransitionBackdropLayer;
    public IReadOnlyList<FrameworkElement> TransitionChromeElements => [HeaderToolbar, InspectorSidebar, FilmstripHost, GridOverviewHost];
    public CornerRadius HeroTargetCornerRadius => new(0);
    public FrameworkElement? TransitionHeroRealElement => CanvasRoot;

    public ImageSource? ResolveExitHeroImageSource() =>
        Picture.Source ?? _transitionHeroFallbackSource ?? TransitionCenterImage.Source;

    public Windows.Foundation.Rect? ResolveHeroTargetRect(FrameworkElement hostArea, Windows.Foundation.Size hostSize)
    {
        var viewport = ResolveSingleViewportRect(hostArea, hostSize);

        // 若正处于正常未旋转且可见的退场过程，优先对齐 Picture 实际在视口内呈现的可见矩形
        if (_transitionClosing && !_isGridMode && (_rotationDegrees % 180) == 0 && !_mirrored &&
            Picture.Source is not null && Picture.IsLoaded && CanvasRoot.IsLoaded && hostArea.IsLoaded &&
            Picture.ActualWidth >= 8 && Picture.ActualHeight >= 8)
        {
            try
            {
                var xf = Picture.TransformToVisual(hostArea);
                var tl = xf.TransformPoint(new Windows.Foundation.Point(0, 0));
                var br = xf.TransformPoint(new Windows.Foundation.Point(Picture.ActualWidth, Picture.ActualHeight));
                var picRect = new Windows.Foundation.Rect(
                    Math.Min(tl.X, br.X),
                    Math.Min(tl.Y, br.Y),
                    Math.Abs(br.X - tl.X),
                    Math.Abs(br.Y - tl.Y));
                var left = Math.Max(viewport.Left, picRect.Left);
                var top = Math.Max(viewport.Top, picRect.Top);
                var right = Math.Min(viewport.Right, picRect.Right);
                var bottom = Math.Min(viewport.Bottom, picRect.Bottom);
                if (right - left >= 24 && bottom - top >= 24)
                {
                    return new Windows.Foundation.Rect(left, top, right - left, bottom - top);
                }
            }
            catch { }
        }

        double imgW = 0, imgH = 0;
        if (_decoder is { Width: > 0, Height: > 0 })
        {
            var quarterTurn = (_rotationDegrees % 180) != 0;
            imgW = quarterTurn ? _decoder.Height : _decoder.Width;
            imgH = quarterTurn ? _decoder.Width : _decoder.Height;
        }
        else if (Picture.Source is BitmapSource picBmp && picBmp.PixelWidth > 0 && picBmp.PixelHeight > 0)
        {
            imgW = picBmp.PixelWidth;
            imgH = picBmp.PixelHeight;
        }
        else if (_transitionHeroFallbackSource is BitmapSource fallbackBmp && fallbackBmp.PixelWidth > 0 && fallbackBmp.PixelHeight > 0)
        {
            imgW = fallbackBmp.PixelWidth;
            imgH = fallbackBmp.PixelHeight;
        }

        var availW = Math.Max(32.0, viewport.Width > 40 ? viewport.Width - 20 : viewport.Width);
        var availH = Math.Max(32.0, viewport.Height > 40 ? viewport.Height - 20 : viewport.Height);
        if (imgW > 0 && imgH > 0)
        {
            var scale = Math.Min(1.0, Math.Min(availW / imgW, availH / imgH));
            var fitW = Math.Max(24.0, imgW * scale);
            var fitH = Math.Max(24.0, imgH * scale);
            return new Windows.Foundation.Rect(
                viewport.X + (viewport.Width - fitW) * 0.5,
                viewport.Y + (viewport.Height - fitH) * 0.5,
                fitW,
                fitH);
        }

        var estW = Math.Clamp(availW * 0.82, 48.0, availW);
        var estH = Math.Clamp(estW * 0.625, 48.0, availH);
        return new Windows.Foundation.Rect(
            viewport.X + (viewport.Width - estW) * 0.5,
            viewport.Y + (viewport.Height - estH) * 0.5,
            estW,
            estH);
    }

    private Windows.Foundation.Rect ResolveSingleViewportRect(FrameworkElement hostArea, Windows.Foundation.Size hostSize)
    {
        if (!_isGridMode && CanvasRoot.IsLoaded && hostArea.IsLoaded &&
            CanvasRoot.ActualWidth >= 32 && CanvasRoot.ActualHeight >= 32)
        {
            try
            {
                var pt = CanvasRoot.TransformToVisual(hostArea).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y))
                {
                    return new Windows.Foundation.Rect(pt.X, pt.Y, CanvasRoot.ActualWidth, CanvasRoot.ActualHeight);
                }
            }
            catch { }
        }

        var topOffset = WindowTitleRow.Visibility == Visibility.Visible ? 34.0 : 0.0;
        var toolbarH = HeaderToolbar.ActualHeight > 24 ? HeaderToolbar.ActualHeight : 48.0;
        var sidebarW = _isSidebarOpen && !_isGridMode ? 278.0 : 0.0;
        var filmstripH = _entries.Count > 1 && !_isSidebarOpen && !_isGridMode ? 64.0 : 0.0;
        var vw = Math.Max(64.0, hostSize.Width - sidebarW);
        var vh = Math.Max(64.0, hostSize.Height - topOffset - toolbarH - filmstripH);
        return new Windows.Foundation.Rect(0, topOffset + toolbarH, vw, vh);
    }

    public NativeImageGalleryView(
        AppServices services,
        string title,
        IReadOnlyList<NativeImageEntry> entries,
        int index = 0,
        Window? owner = null,
        Action? close = null)
    {
        _services = services;
        _title = title;
        _entries = entries;
        _index = Math.Clamp(index, 0, Math.Max(0, entries.Count - 1));
        _owner = owner;
        _close = close ?? services.CloseWorkspace;

        _thumbItems = entries.Select((entry, idx) => new GalleryThumbItem
        {
            Index = idx,
            Label = ResolveThumbLabel(entry, idx),
            Entry = entry,
            IsSelected = idx == _index
        }).ToList();

        InitializeComponent();

        // 独立窗模式展示专用标题栏行与置顶按钮；内嵌工作区模式展示弹出独立窗与关闭按钮
        WindowTitleRow.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        DragRegion.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        PinButton.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        PopoutButton.Visibility = owner is null ? Visibility.Visible : Visibility.Collapsed;
        GalleryClose.Visibility = owner is null ? Visibility.Visible : Visibility.Collapsed;
        if (owner is not null)
        {
            WindowTitleText.Text = string.IsNullOrWhiteSpace(title) ? "OmniDownloader" : title;
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
            if (File.Exists(iconPath))
            {
                try { WindowTitleIcon.Source = new BitmapImage(new Uri(iconPath)); } catch { }
            }
        }

        // 多图/图集显示页码翻页，默认激活「图集」页签；启用侧边栏时隐藏底部快速预览入口，单图默认激活「信息」页签
        var multi = entries.Count > 1;
        Paging.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        _isSidebarOpen = true;
        _isInfoTab = !multi;
        SidebarToggleBtn.IsChecked = _isSidebarOpen;

        FilmstripRepeater.ItemsSource = _thumbItems;
        SidebarGalleryRepeater.ItemsSource = _thumbItems;
        GridOverviewRepeater.ItemsSource = _thumbItems;

        _services.Loc.LanguageChanged += LanguageChanged;
        Scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(Scroller_PointerWheelChanged), true);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += ThemeChanged;
        SizeChanged += View_SizeChanged;

        LeftEdge.PointerExited += (_, _) => Motion.SetVisible(LeftEdge, false);
        RightEdge.PointerExited += (_, _) => Motion.SetVisible(RightEdge, false);

        ApplyViewAndSidebarVisuals();
        UpdateBgModeTooltip();
    }

    private static string ResolveThumbLabel(NativeImageEntry entry, int idx)
    {
        if (!string.IsNullOrWhiteSpace(entry.ZipEntryName))
            return Path.GetFileName(entry.ZipEntryName);
        if (!string.IsNullOrWhiteSpace(entry.LocalFilePath))
            return Path.GetFileName(entry.LocalFilePath);
        if (!string.IsNullOrWhiteSpace(entry.Subtitle))
            return $"{idx + 1:00} · {entry.Subtitle}";
        return string.IsNullOrWhiteSpace(entry.Title) ? $"{idx + 1:00}" : entry.Title;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_inTransition) Focus(FocusState.Programmatic);
        await LoadCurrentAsync();
        PreloadNearbyThumbnails(_index);
    }

    public void PrepareForEnterTransition()
    {
        if (_disposed) return;
        _inTransition = true;
        _transitionChromeRevealed = false;
        HeaderToolbar.IsHitTestVisible = false;
        WorkspaceBodyGrid.IsHitTestVisible = false;
        // 已有独立 Hero 飞行层时隐藏 TransitionCenterImage，避免右侧栏导致的全窗居中与 CanvasRoot 视口错位双影
        TransitionCenterImage.Visibility = Visibility.Collapsed;
    }

    private void FadeOutTransitionCenterImage()
    {
        if (TransitionCenterImage.Visibility != Visibility.Visible) return;
        try
        {
            var tv = ElementCompositionPreview.GetElementVisual(TransitionCenterImage);
            var compositor = tv.Compositor;
            using var fadeOut = compositor.CreateScalarKeyFrameAnimation();
            fadeOut.InsertExpressionKeyFrame(0f, "this.StartingValue");
            using var ease = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);
            fadeOut.InsertKeyFrame(1f, 0f, ease);
            fadeOut.Duration = TimeSpan.FromMilliseconds(Motion.QualityLevel == MotionQualityLevel.Light ? 120 : 180);
            fadeOut.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            tv.StartAnimation("Opacity", fadeOut);
        }
        catch { }
    }

    public void OnEnterPlaybackThresholdReached()
    {
        if (_disposed || _transitionClosing) return;
        _transitionChromeRevealed = true;
        HeaderToolbar.IsHitTestVisible = true;
        WorkspaceBodyGrid.IsHitTestVisible = true;
        if (Picture.Source is not null)
        {
            FadeOutTransitionCenterImage();
        }
    }

    public void CompleteEnterTransition()
    {
        if (_disposed || _transitionClosing) return;
        _inTransition = false;
        _transitionChromeRevealed = false;
        try
        {
            var tv = ElementCompositionPreview.GetElementVisual(TransitionCenterImage);
            tv.StopAnimation("Opacity");
            tv.Opacity = 1f;
        }
        catch { }
        TransitionCenterImage.Visibility = Visibility.Collapsed;
        HeaderToolbar.IsHitTestVisible = true;
        WorkspaceBodyGrid.IsHitTestVisible = true;
        if (_owner is null) Focus(FocusState.Programmatic);
    }

    public void PrepareForExitTransition()
    {
        if (_disposed) return;
        _transitionClosing = true;
        _inTransition = false;
        HeaderToolbar.IsHitTestVisible = false;
        WorkspaceBodyGrid.IsHitTestVisible = false;
        TransitionCenterImage.Visibility = Visibility.Collapsed;
    }

    public void SetTransitionCoverPoster(ImageSource? source)
    {
        if (source is not null)
        {
            _transitionHeroFallbackSource ??= source;
        }
    }

    internal bool HandleWindowEscape()
    {
        if (_disposed || _transitionClosing) return false;
        _close();
        return true;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Dispose();

    private void ThemeChanged(FrameworkElement sender, object args)
    {
        Checkerboard.Invalidate();
        ApplyViewAndSidebarVisuals();
    }

    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 极窄窗口下自动临时折叠边栏以免挤压画布，并同步自适应画布与底部预览条
        if (e.NewSize.Width > 0 && e.NewSize.Width < 680 && _isSidebarOpen)
        {
            _isSidebarOpen = false;
            SidebarToggleBtn.IsChecked = false;
            ApplyViewAndSidebarVisuals();
            if (_fit && !_isGridMode)
            {
                DispatcherQueue.TryEnqueue(() => { if (!_disposed && _fit) Fit(); });
            }
        }
    }

    private void Checkerboard_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var darkTheme = ActualTheme == ElementTheme.Dark;
        var pure = darkTheme && _services.LocalState.Current.UsePureBlackDarkMode;

        var useDarkCanvas = _backdropMode switch
        {
            GalleryCanvasBackdropMode.DarkRoom => true,
            GalleryCanvasBackdropMode.LightCanvas => false,
            _ => darkTheme
        };

        var basis = _backdropMode == GalleryCanvasBackdropMode.DarkRoom
            ? Color.FromArgb(255, 11, 13, 17)
            : _backdropMode == GalleryCanvasBackdropMode.LightCanvas
                ? Color.FromArgb(255, 242, 243, 246)
                : (pure ? Colors.Black : darkTheme ? Color.FromArgb(255, 13, 15, 19) : Color.FromArgb(255, 242, 243, 245));

        var tile = useDarkCanvas ? Color.FromArgb(255, 23, 25, 30) : Color.FromArgb(255, 226, 229, 233);
        args.DrawingSession.Clear(basis);

        var showChecker = _backdropMode == GalleryCanvasBackdropMode.ForceCheckerboard
            || (_backdropMode == GalleryCanvasBackdropMode.AutoCheckerboard && _entries.Count > 0 && _transparent);
        if (!showChecker) return;

        for (var y = 0; y < sender.ActualHeight; y += 12)
            for (var x = 0; x < sender.ActualWidth; x += 12)
                if (((x / 12 + y / 12) & 1) == 0)
                    args.DrawingSession.FillRectangle(x, y, 12, 12, tile);
    }

    private async Task LoadCurrentAsync()
    {
        if (_disposed || _entries.Count == 0) return;
        _load?.Cancel();
        _load?.Dispose();
        _decoder?.Dispose();
        Picture.Source = null;
        TransitionCenterImage.Source = null;
        _transitionHeroFallbackSource = null;

        var cts = _load = new CancellationTokenSource();
        var gen = ++_generation;
        var token = cts.Token;
        var decoder = new ImageDecodePipeline(DispatcherQueue);
        _decoder = decoder;
        var entry = _entries[_index];

        _bytes = null;
        _rotationDegrees = 0;
        _mirrored = false;
        MirrorBtn.IsChecked = false;
        ApplyImageTransformGeometry();

        GalleryCopy.IsEnabled = false;
        MetadataText.Text = "";
        SidebarSummaryText.Text = "";
        TitleText.Text = string.IsNullOrWhiteSpace(entry.Title)
            ? Path.GetFileName(string.IsNullOrEmpty(entry.LocalFilePath) ? entry.ZipEntryName : entry.LocalFilePath)
            : entry.Title;
        SubtitleText.Text = string.IsNullOrWhiteSpace(entry.Subtitle)
            ? (!string.IsNullOrEmpty(entry.Platform) ? entry.Platform : string.Empty)
            : entry.Subtitle;
        SubtitleText.Visibility = string.IsNullOrWhiteSpace(SubtitleText.Text) ? Visibility.Collapsed : Visibility.Visible;
        CounterText.Text = $"{_index + 1}/{_entries.Count}";
        StatusText.Text = _services.Loc.T("正在加载...");
        UpdateSelectionStates();

        try
        {
            byte[]? bytes;
            string name;
            if (File.Exists(entry.LocalFilePath))
            {
                name = entry.LocalFilePath;
                bytes = await File.ReadAllBytesAsync(name, token);
            }
            else if (!string.IsNullOrEmpty(entry.ZipArchivePath))
            {
                name = entry.ZipEntryName;
                bytes = await Task.Run(() => ReadZipEntryBytes(entry.ZipArchivePath, entry.ZipEntryName), token);
            }
            else
            {
                name = entry.RemoteUrl;
                bytes = await NativeShellHelper.FetchPreviewImageBytesAsync(entry.RemoteUrl, entry.TaskId, token);
            }

            token.ThrowIfCancellationRequested();
            if (bytes is null) throw new InvalidOperationException(_services.Loc.T("图片加载失败"));
            var source = await decoder.DecodeAsync(bytes, name, cancellationToken: token);
            if (_disposed || gen != _generation) return;

            _transparent = decoder.HasAlpha;
            Checkerboard.Invalidate();
            Picture.Source = source;
            Picture.Width = decoder.Width;
            Picture.Height = decoder.Height;
            _transitionHeroFallbackSource = source;
            if (_inTransition && !_transitionClosing && source is not null && _transitionChromeRevealed)
            {
                FadeOutTransitionCenterImage();
            }
            ApplyImageTransformGeometry();

            _bytes = bytes;
            _format = decoder.Format;
            GalleryCopy.IsEnabled = source is not null;
            UpdateDetails();
            StatusText.Text = source is null ? _services.Loc.T("图片加载失败") : "";
            _fit = true;
            Fit();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && gen == _generation)
            {
                StatusText.Text = _services.Loc.TranslateBackendText(ex.Message);
            }
            AppServices.WriteCrashLog("Gallery.Decode", ex);
        }
    }

    private byte[] ReadZipEntryBytes(string zipPath, string entryName)
    {
        lock (_zipLock)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var item = zip.GetEntry(entryName) ?? throw new FileNotFoundException(entryName);
            using var input = item.Open();
            using var memory = new MemoryStream();
            input.CopyTo(memory);
            return memory.ToArray();
        }
    }

    private void UpdateSelectionStates()
    {
        for (int i = 0; i < _thumbItems.Count; i++)
        {
            _thumbItems[i].IsSelected = i == _index;
        }
        ScrollFilmstripToCurrent();
        PreloadNearbyThumbnails(_index);
    }

    private void ScrollFilmstripToCurrent()
    {
        if (_entries.Count < 2 || _isGridMode || _isSidebarOpen) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || _index < 0 || _index >= _thumbItems.Count) return;
            try
            {
                if (FilmstripRepeater.TryGetElement(_index) is FrameworkElement el)
                {
                    el.StartBringIntoView(new BringIntoViewOptions
                    {
                        AnimationDesired = Motion.Enabled,
                        HorizontalAlignmentRatio = 0.5
                    });
                }
                else
                {
                    var approxCenter = Math.Max(0, _index * 72.0 - FilmstripScroller.ActualWidth * 0.5 + 32.0);
                    FilmstripScroller.ChangeView(approxCenter, null, null, !Motion.Enabled);
                }
            }
            catch { }
        });
    }

    private void PreloadNearbyThumbnails(int center)
    {
        if (_disposed || _thumbItems.Count == 0) return;
        int start = Math.Max(0, center - 8);
        int end = Math.Min(_thumbItems.Count - 1, center + 10);
        for (int i = start; i <= end; i++)
        {
            EnsureThumbnailAsync(_thumbItems[i]);
        }
    }

    private void ThumbRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (_disposed || args.Index < 0 || args.Index >= _thumbItems.Count) return;
        EnsureThumbnailAsync(_thumbItems[args.Index]);
    }

    private async void EnsureThumbnailAsync(GalleryThumbItem item)
    {
        if (_disposed || item.Thumbnail is not null || !_thumbRequested.Add(item.Index)) return;
        item.IsLoading = true;
        var ct = _lifetime.Token;
        try
        {
            await _thumbGate.WaitAsync(ct);
            try
            {
                if (_disposed || ct.IsCancellationRequested) return;
                var entry = item.Entry;
                ImageSource? thumb = null;

                if (File.Exists(entry.LocalFilePath))
                {
                    var bytes = await File.ReadAllBytesAsync(entry.LocalFilePath, ct);
                    thumb = await DecodeThumbnailAsync(bytes, entry.LocalFilePath, ct);
                }
                else if (!string.IsNullOrEmpty(entry.ZipArchivePath))
                {
                    var bytes = await Task.Run(() => ReadZipEntryBytes(entry.ZipArchivePath, entry.ZipEntryName), ct);
                    thumb = await DecodeThumbnailAsync(bytes, entry.ZipEntryName, ct);
                }
                else if (!string.IsNullOrWhiteSpace(entry.RemoteUrl))
                {
                    thumb = await NativeShellHelper.LoadImageAsync(entry.RemoteUrl, decodePixelWidth: 240, ct: ct, taskId: entry.TaskId);
                }

                if (!_disposed && !ct.IsCancellationRequested && thumb is not null)
                {
                    item.Thumbnail = thumb;
                }
            }
            finally
            {
                _thumbGate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (!_disposed) item.IsLoading = false;
        }
    }

    private async Task<ImageSource?> DecodeThumbnailAsync(byte[] bytes, string fileName, CancellationToken ct)
    {
        if (bytes.Length == 0 || ct.IsCancellationRequested) return null;
        var ext = Path.GetExtension((fileName ?? "").Split('?', '#')[0]);
        // 优先尝试轻量化 WIC 解码首帧缩略图；对于 WebP/AVIF/JXL/PSD/APNG 走 Magick 240px 快速降采样
        if (!string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".avif", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".heic", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".jxl", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".psd", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
                stream.Seek(0);
                var wic = new BitmapImage { DecodePixelWidth = 240 };
                await wic.SetSourceAsync(stream).AsTask(ct);
                if (wic.PixelWidth > 0) return wic;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        var raw = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var img = new MagickImage(bytes, new MagickReadSettings { FrameCount = 1 });
            img.AutoOrient();
            img.ColorSpace = ColorSpace.sRGB;
            if (img.Width > 240 || img.Height > 240)
            {
                img.Resize(new MagickGeometry(240, 240) { Greater = true });
            }
            using var pixels = img.GetPixels();
            var bgra = pixels.ToByteArray(PixelMapping.BGRA)!;
            for (var i = 0; i < bgra.Length; i += 4)
            {
                var a = bgra[i + 3];
                bgra[i] = (byte)((bgra[i] * a + 127) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
            }
            return (Width: (int)img.Width, Height: (int)img.Height, Pixels: bgra);
        }, ct);

        if (ct.IsCancellationRequested || _disposed || raw.Width <= 0 || raw.Height <= 0) return null;
        var wb = new WriteableBitmap(raw.Width, raw.Height);
        using (var pixelStream = wb.PixelBuffer.AsStream())
        {
            pixelStream.Write(raw.Pixels);
        }
        wb.Invalidate();
        return wb;
    }

    private void ApplyImageTransformGeometry()
    {
        if (_decoder is null || _decoder.Width <= 0 || _decoder.Height <= 0)
        {
            PictureTransform.Rotation = 0;
            PictureTransform.ScaleX = 1;
            return;
        }
        var rawW = (double)_decoder.Width;
        var rawH = (double)_decoder.Height;
        var quarterTurn = (_rotationDegrees % 180) != 0;
        var effectiveW = quarterTurn ? rawH : rawW;
        var effectiveH = quarterTurn ? rawW : rawH;
        PictureStage.Width = effectiveW;
        PictureStage.Height = effectiveH;
        PictureCanvas.Width = effectiveW;
        PictureCanvas.Height = effectiveH;
        Canvas.SetLeft(Picture, (effectiveW - rawW) * 0.5);
        Canvas.SetTop(Picture, (effectiveH - rawH) * 0.5);
        PictureTransform.Rotation = _rotationDegrees;
        PictureTransform.ScaleX = _mirrored ? -1 : 1;
    }

    private void Fit()
    {
        if (_decoder is null || _decoder.Width <= 0 || _decoder.Height <= 0) return;
        var quarterTurn = (_rotationDegrees % 180) != 0;
        double effectiveW = quarterTurn ? _decoder.Height : _decoder.Width;
        double effectiveH = quarterTurn ? _decoder.Width : _decoder.Height;
        double availW = Scroller.ActualWidth > 40 ? Scroller.ActualWidth - 20 : Scroller.ActualWidth;
        double availH = Scroller.ActualHeight > 40 ? Scroller.ActualHeight - 20 : Scroller.ActualHeight;
        if (availW <= 0 || availH <= 0) return;
        Zoom((float)Math.Min(1, Math.Min(availW / effectiveW, availH / effectiveH)), true);
    }

    private void Zoom(float factor, bool fit = false)
    {
        _fit = fit;
        Scroller.ChangeView(null, null, Math.Clamp(factor, .1f, 10), true);
    }

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fit) Fit();
    }

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        ZoomButton.Content = $"{Scroller.ZoomFactor * 100:N0}%";

    private void Scroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        Zoom(Scroller.ZoomFactor * (e.GetCurrentPoint(Scroller).Properties.MouseWheelDelta > 0 ? 1.15f : 1 / 1.15f));
        e.Handled = true;
    }

    private void Scroller_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_fit) Zoom(1);
        else { _fit = true; Fit(); }
        e.Handled = true;
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Count < 2) return;
        _index = (_index + _entries.Count - 1) % _entries.Count;
        await LoadCurrentAsync();
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Count < 2) return;
        _index = (_index + 1) % _entries.Count;
        await LoadCurrentAsync();
    }

    private async void FilmstripThumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GalleryThumbItem item } && item.Index != _index)
        {
            _index = item.Index;
            await LoadCurrentAsync();
        }
    }

    private async void GridOverviewItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GalleryThumbItem item })
        {
            var changed = item.Index != _index;
            _index = item.Index;
            _isGridMode = false;
            ApplyViewAndSidebarVisuals();
            if (changed) await LoadCurrentAsync();
            else
            {
                UpdateSelectionStates();
                if (_fit) Fit();
            }
        }
    }

    private void SingleMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_isGridMode) return;
        _isGridMode = false;
        ApplyViewAndSidebarVisuals();
        ScrollFilmstripToCurrent();
        if (_fit) Fit();
    }

    private void GridMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isGridMode) return;
        _isGridMode = true;
        ApplyViewAndSidebarVisuals();
        PreloadNearbyThumbnails(_index);
    }

    private void SidebarToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSidebarOpen == (SidebarToggleBtn.IsChecked == true)) return;
        _isSidebarOpen = SidebarToggleBtn.IsChecked == true;
        ApplyViewAndSidebarVisuals();
        if (_fit && !_isGridMode)
        {
            DispatcherQueue.TryEnqueue(() => { if (!_disposed && _fit) Fit(); });
        }
    }

    private void GalleryTab_Click(object sender, RoutedEventArgs e)
    {
        _isInfoTab = false;
        ApplyViewAndSidebarVisuals();
    }

    private void InfoTab_Click(object sender, RoutedEventArgs e)
    {
        _isInfoTab = true;
        ApplyViewAndSidebarVisuals();
    }

    private void ApplyViewAndSidebarVisuals()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var pure = dark && _services.LocalState.Current.UsePureBlackDarkMode;
        TransitionBackdropLayer.Background = new SolidColorBrush(
            pure ? Colors.Black : dark ? Color.FromArgb(255, 13, 15, 19) : Color.FromArgb(255, 242, 243, 245));
        Brush ThemeBrush(string key, Color darkFallback, Color lightFallback) =>
            WindowMaterialPalette.ResolveThemeBrush(this, key) ?? new SolidColorBrush(dark ? darkFallback : lightFallback);

        var activeBg = new SolidColorBrush(dark ? Color.FromArgb(255, 240, 242, 246) : Color.FromArgb(255, 24, 27, 34));
        var activeHoverBg = new SolidColorBrush(dark ? Color.FromArgb(255, 224, 228, 236) : Color.FromArgb(255, 42, 46, 56));
        var activeFg = new SolidColorBrush(dark ? Color.FromArgb(255, 18, 20, 24) : Colors.White);
        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var inactiveHoverBg = ThemeBrush("OmniSubtleButtonHoverBrush", Color.FromArgb(24, 255, 255, 255), Color.FromArgb(16, 0, 0, 0));
        var inactiveFg = new SolidColorBrush(dark ? Color.FromArgb(196, 232, 236, 244) : Color.FromArgb(196, 36, 40, 48));

        void StyleSegment(Button btn, bool active)
        {
            var bg = active ? activeBg : inactiveBg;
            var fg = active ? activeFg : inactiveFg;
            var hoverBg = active ? activeHoverBg : inactiveHoverBg;
            btn.Resources["ButtonBackground"] = bg;
            btn.Resources["ButtonBackgroundPointerOver"] = hoverBg;
            btn.Resources["ButtonBackgroundPressed"] = hoverBg;
            btn.Resources["ButtonForeground"] = fg;
            btn.Resources["ButtonForegroundPointerOver"] = fg;
            btn.Resources["ButtonForegroundPressed"] = fg;
            btn.Background = bg;
            btn.Foreground = fg;
        }

        // 侧栏与镜像等 ToggleButton 按 ActualTheme 解析主题画刷，避免暗色下错用 Light 字典导致黑字
        var checkedBg = ThemeBrush("OmniTagSurfaceBrush", Color.FromArgb(28, 255, 255, 255), Color.FromArgb(20, 0, 0, 0));
        var checkedBorder = ThemeBrush("OmniCardHoverBorderBrush", Color.FromArgb(46, 255, 255, 255), Color.FromArgb(32, 0, 0, 0));
        var checkedFg = ThemeBrush("AccentTextFillColorPrimaryBrush", Color.FromArgb(255, 245, 247, 250), Color.FromArgb(255, 18, 20, 24));
        var normalFg = ThemeBrush("TextFillColorPrimaryBrush", Color.FromArgb(242, 245, 247, 250), Color.FromArgb(228, 23, 25, 28));
        var secondaryFg = ThemeBrush("TextFillColorSecondaryBrush", Color.FromArgb(180, 224, 228, 235), Color.FromArgb(160, 45, 50, 58));

        void StyleSubtleToggle(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton toggle)
        {
            toggle.Resources["ToggleButtonBackground"] = inactiveBg;
            toggle.Resources["ToggleButtonBackgroundPointerOver"] = inactiveHoverBg;
            toggle.Resources["ToggleButtonBackgroundPressed"] = inactiveHoverBg;
            toggle.Resources["ToggleButtonBackgroundChecked"] = checkedBg;
            toggle.Resources["ToggleButtonBackgroundCheckedPointerOver"] = checkedBg;
            toggle.Resources["ToggleButtonBackgroundCheckedPressed"] = inactiveHoverBg;
            toggle.Resources["ToggleButtonBorderBrushChecked"] = checkedBorder;
            toggle.Resources["ToggleButtonForeground"] = normalFg;
            toggle.Resources["ToggleButtonForegroundPointerOver"] = normalFg;
            toggle.Resources["ToggleButtonForegroundPressed"] = normalFg;
            toggle.Resources["ToggleButtonForegroundChecked"] = checkedFg;
            toggle.Resources["ToggleButtonForegroundCheckedPointerOver"] = checkedFg;
            toggle.BorderThickness = new Thickness(1);
            toggle.BorderBrush = toggle.IsChecked == true ? checkedBorder : inactiveBg;
            toggle.Background = toggle.IsChecked == true ? checkedBg : inactiveBg;
            toggle.Foreground = toggle.IsChecked == true ? checkedFg : normalFg;
        }

        StyleSubtleToggle(SidebarToggleBtn);
        StyleSubtleToggle(MirrorBtn);
        StyleSubtleToggle(PinButton);

        StyleSegment(SingleModeBtn, !_isGridMode);
        StyleSegment(GridModeBtn, _isGridMode);

        SingleViewportGrid.Visibility = _isGridMode ? Visibility.Collapsed : Visibility.Visible;
        GridOverviewHost.Visibility = _isGridMode ? Visibility.Visible : Visibility.Collapsed;

        // 启用侧边栏时隐藏底部快速预览入口，释放完整垂直主画布；收起侧边栏且处于多图单图模式时显示底部胶片带
        var showFilmstrip = _entries.Count > 1 && !_isGridMode && !_isSidebarOpen;
        FilmstripHost.Visibility = showFilmstrip ? Visibility.Visible : Visibility.Collapsed;
        if (showFilmstrip)
        {
            ScrollFilmstripToCurrent();
        }

        InspectorSidebar.Visibility = _isSidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        Localized.SetToolTip(SidebarToggleBtn, _isSidebarOpen ? "收起侧栏" : "展开侧栏");

        GalleryTabUnderline.Visibility = _isInfoTab ? Visibility.Collapsed : Visibility.Visible;
        InfoTabUnderline.Visibility = _isInfoTab ? Visibility.Visible : Visibility.Collapsed;
        GalleryTabText.Foreground = _isInfoTab ? secondaryFg : normalFg;
        InfoTabText.Foreground = _isInfoTab ? normalFg : secondaryFg;
        SidebarGalleryPanel.Visibility = _isInfoTab ? Visibility.Collapsed : Visibility.Visible;
        SidebarInfoPanel.Visibility = _isInfoTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        _rotationDegrees = (_rotationDegrees + 90) % 360;
        ApplyImageTransformGeometry();
        if (_fit) Fit();
    }

    private void Mirror_Changed(object sender, RoutedEventArgs e)
    {
        _mirrored = MirrorBtn.IsChecked == true;
        ApplyImageTransformGeometry();
        ApplyViewAndSidebarVisuals();
    }

    private void BgMode_Click(object sender, RoutedEventArgs e)
    {
        _backdropMode = (GalleryCanvasBackdropMode)(((int)_backdropMode + 1) % 4);
        Checkerboard.Invalidate();
        UpdateBgModeTooltip();
    }

    private void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        _rotationDegrees = 0;
        _mirrored = false;
        MirrorBtn.IsChecked = false;
        ApplyImageTransformGeometry();
        _fit = true;
        Fit();
    }

    private void UpdateBgModeTooltip()
    {
        var label = _backdropMode switch
        {
            GalleryCanvasBackdropMode.AutoCheckerboard => "切换画布背景（自动棋盘格）",
            GalleryCanvasBackdropMode.ForceCheckerboard => "切换画布背景（棋盘格）",
            GalleryCanvasBackdropMode.DarkRoom => "切换画布背景（深色暗房）",
            _ => "切换画布背景（浅色画布）"
        };
        Localized.SetToolTip(BgModeBtn, label);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(Scroller.ZoomFactor / 1.25f);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(Scroller.ZoomFactor * 1.25f);
    private void Fit_Click(object sender, RoutedEventArgs e) { _fit = true; Fit(); }
    private void Actual_Click(object sender, RoutedEventArgs e) => Zoom(1);
    private void Pin_Changed(object sender, RoutedEventArgs e)
    {
        NativeShellHelper.SetAlwaysOnTop(_owner, PinButton.IsChecked == true);
        ApplyViewAndSidebarVisuals();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => _close();
    private void Popout_Click(object sender, RoutedEventArgs e)
    {
        var window = new NativeImageViewerWindow(_services, _title, _entries, _index);
        _transitionClosing = true;
        _services.DetachPlayback(this);
        Dispose();
        window.Activate();
    }

    private void External_Click(object sender, RoutedEventArgs e)
    {
        var path = _entries[_index].LocalFilePath;
        if (File.Exists(path)) NativeShellHelper.OpenWithShell(path);
    }

    private async void Locate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var item = _entries[_index];
            if (!string.IsNullOrEmpty(item.TaskId)) await _services.ApiClient.OpenTaskFileAsync(item.TaskId);
            else
            {
                var path = string.IsNullOrEmpty(item.LocalFilePath) ? item.ZipArchivePath : item.LocalFilePath;
                if (File.Exists(path)) NativeShellHelper.OpenWithShell(Path.GetDirectoryName(path)!);
            }
        }
        catch (Exception ex) { AppServices.WriteCrashLog("Gallery.Locate", ex); }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        MenuSaveOriginal.IsEnabled = false;
        try
        {
            var item = _entries[_index];
            if (item.AllowDownloadSingle)
            {
                await _services.ApiClient.SubmitDownloadTasksAsync([new CreateTaskItem
                {
                    Url = item.PostUrl,
                    Title = item.Title,
                    Author = item.Author,
                    DownloadType = "IMAGE",
                    ImagePlatform = item.Platform,
                    SelectedImageIds = [item.ImageResourceId],
                    MediaId = item.ContentId
                }]);
            }
            else
            {
                var owner = _owner ?? _services.Dialogs.OwnerWindow;
                if (owner is null) return;
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedFileName = Path.GetFileName(string.IsNullOrEmpty(item.LocalFilePath) ? item.ZipEntryName : item.LocalFilePath)
                };
                picker.FileTypeChoices.Add(_services.Loc.T("图片"), [Path.GetExtension(picker.SuggestedFileName) is { Length: > 0 } ext ? ext : ".png"]);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                var destination = await picker.PickSaveFileAsync();
                if (destination is null) return;
                if (File.Exists(item.LocalFilePath)) File.Copy(item.LocalFilePath, destination.Path, true);
                else if (File.Exists(item.ZipArchivePath))
                {
                    lock (_zipLock)
                    {
                        using var zip = ZipFile.OpenRead(item.ZipArchivePath);
                        zip.GetEntry(item.ZipEntryName)?.ExtractToFile(destination.Path, true);
                    }
                }
                else if (_bytes is { Length: > 0 } raw)
                {
                    await File.WriteAllBytesAsync(destination.Path, raw);
                }
            }
        }
        catch (Exception ex)
        {
            _services.MainVm.Notify(ex.Message, InfoBarSeverity.Error);
            AppServices.WriteCrashLog("Gallery.Save", ex);
        }
        finally
        {
            if (!_disposed)
            {
                SaveButton.IsEnabled = true;
                MenuSaveOriginal.IsEnabled = true;
            }
        }
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_entries.Count < 2) return;
        var x = e.GetCurrentPoint(CanvasRoot).Position.X;
        Motion.SetVisible(LeftEdge, x < 72);
        Motion.SetVisible(RightEdge, x > CanvasRoot.ActualWidth - 72);
    }

    private void Canvas_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        Motion.SetVisible(LeftEdge, false);
        Motion.SetVisible(RightEdge, false);
    }

    private void Picture_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(PictureStage).Properties.IsLeftButtonPressed ||
            (Scroller.ScrollableWidth <= 0 && Scroller.ScrollableHeight <= 0)) return;
        if (!PictureStage.CapturePointer(e.Pointer)) return;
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
        PictureStage.ReleasePointerCapture(e.Pointer);
    }

    private void LanguageChanged(object? sender, string language)
    {
        UpdateDetails();
        UpdateBgModeTooltip();
        Localized.SetToolTip(SidebarToggleBtn, _isSidebarOpen ? "收起侧栏" : "展开侧栏");
    }

    private void UpdateDetails()
    {
        if (_disposed || _decoder is null || _bytes is null) return;
        string T(string key) => _services.Loc.T(key);
        var sizeText = _bytes.Length >= 1048576
            ? $"{_bytes.Length / 1048576.0:N2} MiB"
            : $"{_bytes.Length / 1024.0:N1} KiB";

        SidebarSummaryText.Text = $"{_decoder.Width}×{_decoder.Height} · {_format} · {sizeText}";

        var rows = new List<string>
        {
            $"{T("分辨率")}   {_decoder.Width} × {_decoder.Height}",
            $"{T("图片格式")}   {_format}",
            $"{T("文件大小")}   {sizeText}",
            $"{T("透明通道")}   {T(_decoder.HasAlpha ? "有" : "无")}"
        };
        if (_entries.Count > 1) rows.Add($"{T("页码")}   {CounterText.Text}");

        var entry = _entries[_index];
        if (!string.IsNullOrWhiteSpace(entry.Platform)) rows.Add($"{T("来源平台")}   {entry.Platform}");
        if (!string.IsNullOrWhiteSpace(entry.Author)) rows.Add($"{T("作者")}   {entry.Author}");

        MetadataText.Text = string.Join("\n", rows);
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
                using var image = new MagickImage(bytes, new MagickReadSettings { FrameCount = 1 });
                image.AutoOrient();
                token.ThrowIfCancellationRequested();
                return image.ToByteArray(MagickFormat.Png);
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
        finally
        {
            if (!token.IsCancellationRequested && !_disposed) GalleryCopy.IsEnabled = true;
        }
    }

    private void Canvas_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left: Previous_Click(this, new()); break;
            case VirtualKey.Right: Next_Click(this, new()); break;
            case VirtualKey.Escape: _close(); break;
            case VirtualKey.F:
            case VirtualKey.Number0: _fit = true; Fit(); break;
            case VirtualKey.Number1: Zoom(1); break;
            case VirtualKey.Add:
            case (VirtualKey)187: ZoomOutOrIn(true); break;
            case VirtualKey.Subtract:
            case (VirtualKey)189: ZoomOutOrIn(false); break;
            case VirtualKey.R: Rotate_Click(this, new()); break;
            case VirtualKey.M: MirrorBtn.IsChecked = !(MirrorBtn.IsChecked == true); break;
            case VirtualKey.B: BgMode_Click(this, new()); break;
            case VirtualKey.S: SidebarToggleBtn.IsChecked = !(SidebarToggleBtn.IsChecked == true); break;
            case VirtualKey.G:
                if (_isGridMode) SingleMode_Click(this, new());
                else GridMode_Click(this, new());
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void ZoomOutOrIn(bool zoomIn) =>
        Zoom(zoomIn ? Scroller.ZoomFactor * 1.25f : Scroller.ZoomFactor / 1.25f);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _services.Loc.LanguageChanged -= LanguageChanged;
        _bytes = null;
        _decoder?.Dispose();
        _decoder = null;
        Picture.Source = null;
        TransitionCenterImage.Source = null;
        _transitionHeroFallbackSource = null;
        foreach (var item in _thumbItems) item.Thumbnail = null;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ActualThemeChanged -= ThemeChanged;
        SizeChanged -= View_SizeChanged;
        Checkerboard.RemoveFromVisualTree();
    }
}
