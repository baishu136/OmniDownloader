using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using OmniDownloader.WinUI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>WIC first, bounded Q8 fallback. Each viewer owns one cancellable animation.</summary>
public sealed class ImageDecodePipeline : IDisposable
{
    private static readonly HashSet<string> MagickExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".webp", ".avif", ".heic", ".heif", ".jxl", ".psd", ".tga", ".tiff", ".tif", ".svg", ".ico", ".dds", ".apng" };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherQueue _dispatcher;
    private DispatcherQueueTimer? _timer;
    private MagickImageCollection? _frames;
    private WriteableBitmap? _bitmap;
    private int[] _delays = [];
    private int _frame;
    private bool _disposed, _advancing;
    public BitmapSource? Source { get; private set; }
    public int Width => Source?.PixelWidth ?? 0;
    public int Height => Source?.PixelHeight ?? 0;
    public bool HasAlpha { get; private set; }
    public string Format { get; private set; } = "—";
    public long ByteLength { get; private set; }

    static ImageDecodePipeline()
    {
        Environment.SetEnvironmentVariable("MAGICK_MAP_LIMIT", "0");
        ResourceLimits.Memory = 64UL * 1024 * 1024;

        ResourceLimits.Thread = 2;
    }
    public ImageDecodePipeline(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    // BitmapImage can report the original dimensions until it is rendered. Prewarmed
    // thumbnails need a fixed-size surface even when they never enter the visual tree.
    internal static async Task<WriteableBitmap> DecodeThumbnailAsync(BitmapDecoder decoder, int width, int height, CancellationToken ct)
    {
        var rotated = decoder.PixelWidth != decoder.OrientedPixelWidth;
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(rotated ? height : width),
            ScaledHeight = (uint)(rotated ? width : height),
            InterpolationMode = BitmapInterpolationMode.Linear
        };
        using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(ct);
        ct.ThrowIfCancellationRequested();
        var bitmap = new WriteableBitmap(pixels.PixelWidth, pixels.PixelHeight);
        pixels.CopyToBuffer(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }

    public async Task<BitmapSource?> DecodeAsync(byte[] bytes, string? fileName = null, int decodeWidth = 0,
        bool animate = true, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        using var lease = await PerformanceRuntime.Current.Decodes.EnterAsync(ct);
        ByteLength = bytes.LongLength;
        var extension = Path.GetExtension((fileName ?? "").Split('?', '#')[0]);
        var apng = bytes.Length >= 33 && bytes[0] == 137 && bytes.AsSpan().IndexOf("acTL"u8) >= 0;
        var webp = bytes.Length > 12 && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8);
        if (!MagickExtensions.Contains(extension) && !apng && !webp)
        {
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
                stream.Seek(0);
                var info = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(ct);
                var codec = info.DecoderInformation;
                Format = codec.FileExtensions.FirstOrDefault()?.TrimStart('.').ToUpperInvariant() ?? "—";
                HasAlpha = info.BitmapAlphaMode != Windows.Graphics.Imaging.BitmapAlphaMode.Ignore;
                if (decodeWidth > 0)
                {
                    var w = info.OrientedPixelWidth;
                    var h = info.OrientedPixelHeight;
                    var ratio = Math.Min(1d, Math.Min((double)decodeWidth / w, 2d * decodeWidth / h));
                    Source = await DecodeThumbnailAsync(info, Math.Max(1, (int)(w * ratio)), Math.Max(1, (int)(h * ratio)), ct);
                    return Source;
                }
                var scale = Math.Min(1.0, Math.Min(8192.0 / Math.Max(info.PixelWidth, info.PixelHeight),
                    Math.Sqrt(16_000_000.0 / ((double)info.PixelWidth * info.PixelHeight))));
                var wic = new BitmapImage { DecodePixelWidth = Math.Max(1, (int)(info.PixelWidth * scale)) };
                stream.Seek(0);
                await wic.SetSourceAsync(stream).AsTask(ct);
                ct.ThrowIfCancellationRequested();
                if (wic.PixelWidth > 0) { Source = wic; return Source; }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* Missing WIC codec: continue through the bundled decoder. */ }
        }
        MagickImageCollection? frames = null;
        try
        {
            frames = await PerformanceRuntime.RunDecode(() =>
            {
                var collection = new MagickImageCollection();
                try
                {
                    var settings = new MagickReadSettings();
                    if (!animate) settings.FrameCount = 1;
                    if (animate && apng) AnimatedPng.Read(bytes, collection, ct);
                    else collection.Read(bytes, settings);
                    ct.ThrowIfCancellationRequested();
                    if (animate && collection.Count > 1 && (webp || apng || extension.Equals(".apng", StringComparison.OrdinalIgnoreCase))) collection.Coalesce();
                    while ((!animate || !(webp || apng || extension.Equals(".apng", StringComparison.OrdinalIgnoreCase))) && collection.Count > 1) collection.RemoveAt(collection.Count - 1);
                    foreach (var image in collection)
                    {
                        ct.ThrowIfCancellationRequested();
                        image.AutoOrient(); image.ColorSpace = ColorSpace.sRGB;
                        var scale = Math.Min(1.0, Math.Min(8192.0 / Math.Max(image.Width, image.Height),
                            Math.Sqrt(16_000_000.0 / ((double)image.Width * image.Height))));
                        if (decodeWidth > 0)
                            scale = Math.Min(scale, Math.Min((double)decodeWidth / image.Width, 2d * decodeWidth / image.Height));
                        if (scale < 1) image.Resize((uint)Math.Max(1, image.Width * scale), (uint)Math.Max(1, image.Height * scale));
                    }
                    return collection;
                }
                catch { collection.Dispose(); throw; }
            }, ct);
            ct.ThrowIfCancellationRequested();
            _frames = frames; frames = null;
            HasAlpha = _frames[0].HasAlpha;
            Format = apng ? "APNG" : _frames[0].Format.ToString().ToUpperInvariant();
            _delays = _frames.Select(f => Math.Max(20, (int)(f.AnimationDelay * 1000 / Math.Max(1U, f.AnimationTicksPerSecond)))).ToArray();
            _bitmap = new WriteableBitmap((int)_frames[0].Width, (int)_frames[0].Height);
            await UpdateFrameAsync(0, ct);
            Source = _bitmap;
            if (animate && _frames.Count > 1)
            {
                _timer = _dispatcher.CreateTimer(); _timer.IsRepeating = false;
                _timer.Tick += Advance; _timer.Interval = TimeSpan.FromMilliseconds(_delays[0]); _timer.Start();
            }
            return Source;
        }
        finally { frames?.Dispose(); }
    }
    private async Task UpdateFrameAsync(int frame, CancellationToken ct)
    {
        var collection = _frames;
        if (collection is null) return;
        var pixels = await PerformanceRuntime.RunDecode(() =>
        {
            lock (collection)
            {
                ct.ThrowIfCancellationRequested();
                using var data = collection[frame].GetPixels();
                var result = data.ToByteArray(PixelMapping.BGRA)!;
                for (var i = 0; i < result.Length; i += 4)
                {
                    var a = result[i + 3];
                    result[i] = (byte)((result[i] * a + 127) / 255);
                    result[i + 1] = (byte)((result[i + 1] * a + 127) / 255);
                    result[i + 2] = (byte)((result[i + 2] * a + 127) / 255);
                }
                return result;
            }
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (_disposed || _bitmap is null) return;
        using var stream = _bitmap.PixelBuffer.AsStream();
        stream.Write(pixels); _bitmap.Invalidate();
    }
    private async void Advance(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _advancing) return;
        _advancing = true;
        try
        {
            _frame = (_frame + 1) % _delays.Length;
            await UpdateFrameAsync(_frame, _lifetime.Token);
            if (!_disposed) { sender.Interval = TimeSpan.FromMilliseconds(_delays[_frame]); sender.Start(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Services.AppServices.WriteCrashLog("ImageDecodePipeline.Animation", ex); Dispose(); }
        finally { _advancing = false; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel();
        if (_timer is { } timer) { timer.Stop(); timer.Tick -= Advance; _timer = null; }
        var frames = _frames; _frames = null;
        if (frames is not null) _ = Task.Run(() => { lock (frames) frames.Dispose(); });
        if (Source is BitmapImage { IsAnimatedBitmap: true } animation) animation.Stop();
        _bitmap = null; Source = null; _delays = [];
    }
}
