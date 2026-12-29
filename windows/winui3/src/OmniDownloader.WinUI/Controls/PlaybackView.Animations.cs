using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Storage.Streams;
using Windows.UI;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView
{
    private readonly record struct PreparedAudioCoverPackage(
        bool HasIrregularAlpha,
        double MeanLuminance,
        Color PrimaryColor,
        Color SecondaryColor,
        byte[] BackdropPngBytes);

    /// <summary>
    /// 一次性解码并分析音频封面字节：识别不规则透明轮廓、统计亮度与氛围主色，
    /// 同时输出轻量缩放后的 sRGB PNG 流，供 GPU 高斯模糊背景安全通吃 WebP/AVIF/JXL/SVG 等全部格式。
    /// </summary>
    static PreparedAudioCoverPackage PrepareAudioCoverPackage(byte[] bytes)
    {
        using var img = new ImageMagick.MagickImage(bytes, new ImageMagick.MagickReadSettings { FrameCount = 1 });
        img.AutoOrient();
        img.ColorSpace = ImageMagick.ColorSpace.sRGB;
        if (img.Width > 240 || img.Height > 240)
        {
            img.Resize(new ImageMagick.MagickGeometry(240, 240) { Greater = true });
        }

        var w = (int)Math.Max(1, img.Width);
        var h = (int)Math.Max(1, img.Height);
        using var pixels = img.GetPixels();
        var rgba = pixels.ToByteArray(ImageMagick.PixelMapping.RGBA)!;
        var metrics = MediaCoverAnalysis.AnalyzePixels(rgba, w, h, isBgra: false);

        long lr = 0, lg = 0, lb = 0, lc = 0;
        long rr = 0, rg = 0, rb = 0, rc = 0;
        var stepX = Math.Max(1, w / 8);
        var stepY = Math.Max(1, h / 8);
        var midX = w / 2;
        for (var y = 0; y < h; y += stepY)
        {
            var row = y * w * 4;
            for (var x = 0; x < w; x += stepX)
            {
                var idx = row + x * 4;
                if (rgba[idx + 3] < 24) continue;
                if (x < midX)
                {
                    lr += rgba[idx];
                    lg += rgba[idx + 1];
                    lb += rgba[idx + 2];
                    lc++;
                }
                else
                {
                    rr += rgba[idx];
                    rg += rgba[idx + 1];
                    rb += rgba[idx + 2];
                    rc++;
                }
            }
        }

        static Color Darken(long rSum, long gSum, long bSum, long count, double gain, Color floor)
        {
            if (count <= 0) return floor;
            byte Ch(long sum, byte baseVal) => (byte)Math.Clamp((int)Math.Round((sum / (double)count) * gain + baseVal * (1.0 - gain * 0.7)), 14, 152);
            return Color.FromArgb(255, Ch(rSum, floor.R), Ch(gSum, floor.G), Ch(bSum, floor.B));
        }

        var primary = Darken(lr, lg, lb, lc > 0 ? lc : rc, 0.56, Color.FromArgb(255, 34, 29, 28));
        var secondary = Darken(rr, rg, rb, rc > 0 ? rc : lc, 0.40, Color.FromArgb(255, 18, 22, 28));
        var pngBytes = img.ToByteArray(ImageMagick.MagickFormat.Png);
        return new PreparedAudioCoverPackage(metrics.HasIrregularAlpha, metrics.MeanLuminance, primary, secondary, pngBytes);
    }

    /// <summary>
    /// 使用 WinUI Composition + Win2D GaussianBlurEffect 将音频封面按 1.28x 放大后渲染为柔和流畅的高斯模糊背景，
    /// 并支持切歌时的平滑交叉溶解与安全资源释放。
    /// </summary>
    sealed class AudioBlurredCoverBackdrop : IDisposable
    {
        private readonly Border _host;
        private ContainerVisual? _container;
        private Compositor? _compositor;
        private LayerEntry? _current;
        private LayerEntry? _outgoing;
        private bool _disposed;
        private long _generation;

        private static readonly ConditionalWeakTable<Compositor, CompositionEffectFactory> BlurFactories = new();

        private sealed class LayerEntry : IDisposable
        {
            public required SpriteVisual Visual { get; init; }
            public required LoadedImageSurface Surface { get; init; }
            public required CompositionSurfaceBrush SurfaceBrush { get; init; }
            public required CompositionEffectBrush EffectBrush { get; init; }
            public InMemoryRandomAccessStream? Stream { get; set; }
            public bool Disposed { get; private set; }

            public void Dispose()
            {
                if (Disposed) return;
                Disposed = true;
                try { Visual.Brush = null; } catch { }
                try { EffectBrush.Dispose(); } catch { }
                try { SurfaceBrush.Dispose(); } catch { }
                try { Surface.Dispose(); } catch { }
                try { Stream?.Dispose(); } catch { }
                try { Visual.Dispose(); } catch { }
                Stream = null;
            }
        }

        public AudioBlurredCoverBackdrop(Border host)
        {
            _host = host;
            _host.SizeChanged += OnHostSizeChanged;
            _host.Loaded += OnHostLoaded;
        }

        private void OnHostLoaded(object sender, RoutedEventArgs e) => SyncSizes();

        private void OnHostSizeChanged(object sender, SizeChangedEventArgs e) => SyncSizes();

        private bool EnsureContainer()
        {
            if (_disposed) return false;
            if (_container is not null && _compositor is not null) return true;
            try
            {
                var hv = ElementCompositionPreview.GetElementVisual(_host);
                _compositor = hv.Compositor;
                _container = _compositor.CreateContainerVisual();
                _container.Clip = _compositor.CreateInsetClip();
                ElementCompositionPreview.SetElementChildVisual(_host, _container);
                SyncSizes();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SyncSizes()
        {
            if (_disposed || _container is null) return;
            var w = (float)Math.Max(1.0, _host.ActualWidth);
            var h = (float)Math.Max(1.0, _host.ActualHeight);
            _container.Size = new Vector2(w, h);
            UpdateLayerLayout(_outgoing, w, h);
            UpdateLayerLayout(_current, w, h);
        }

        private static void UpdateLayerLayout(LayerEntry? layer, float w, float h)
        {
            if (layer is null || layer.Disposed) return;
            layer.Visual.Size = new Vector2(w, h);
            layer.Visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            layer.Visual.Scale = new Vector3(1.28f, 1.28f, 1f);
        }

        private static CompositionEffectFactory GetBlurFactory(Compositor compositor) =>
            BlurFactories.GetValue(compositor, static c =>
            {
                using var baseColor = new ColorSourceEffect
                {
                    Name = "Base",
                    Color = Colors.Black
                };
                using var composite = new CompositeEffect
                {
                    Mode = CanvasComposite.SourceOver
                };
                composite.Sources.Add(baseColor);
                composite.Sources.Add(new CompositionEffectSourceParameter("Cover"));

                using var blur = new GaussianBlurEffect
                {
                    Name = "Blur",
                    BlurAmount = 54f,
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Balanced,
                    Source = composite
                };
                return c.CreateEffectFactory(blur, new[] { "Base.Color", "Blur.BlurAmount" });
            });

        public void Clear(bool animate)
        {
            var gen = ++_generation;
            if (_current is null && _outgoing is null) return;
            if (!animate || !Helpers.Motion.Enabled || Helpers.Motion.QualityLevel == MotionQualityLevel.Off || _compositor is null)
            {
                DisposeAllLayers();
                return;
            }

            var closing = _current;
            _current = null;
            _outgoing?.Dispose();
            _outgoing = closing;
            if (closing is null) return;

            try
            {
                var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                using var fade = _compositor.CreateScalarKeyFrameAnimation();
                fade.InsertExpressionKeyFrame(0f, "this.StartingValue");
                fade.InsertKeyFrame(1f, 0f, Helpers.Motion.CreateBezierEase(_compositor, MotionProfile.PageHandoverExitCurve));
                fade.Duration = TimeSpan.FromMilliseconds(Helpers.Motion.ScaledDuration(MotionProfile.MediaBackdropFadeDuration));
                fade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                closing.Visual.StartAnimation("Opacity", fade);
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (_disposed || gen != _generation) return;
                    if (ReferenceEquals(_outgoing, closing))
                    {
                        _container?.Children.Remove(closing.Visual);
                        closing.Dispose();
                        _outgoing = null;
                    }
                };
                batch.End();
            }
            catch
            {
                DisposeAllLayers();
            }
        }

        public async Task SetCoverAsync(byte[] pngBytes, Color baseUnderlay, bool animate)
        {
            if (_disposed || pngBytes.Length == 0)
            {
                Clear(animate);
                return;
            }
            if (!EnsureContainer() || _compositor is null || _container is null) return;

            var gen = ++_generation;
            InMemoryRandomAccessStream? stream = null;
            LoadedImageSurface? surface = null;
            CompositionSurfaceBrush? surfaceBrush = null;
            CompositionEffectBrush? effectBrush = null;
            SpriteVisual? visual = null;
            LayerEntry? entry = null;

            try
            {
                stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(pngBytes.AsBuffer());
                stream.Seek(0);
                if (_disposed || gen != _generation)
                {
                    stream.Dispose();
                    return;
                }

                surface = LoadedImageSurface.StartLoadFromStream(stream);
                surfaceBrush = _compositor.CreateSurfaceBrush(surface);
                surfaceBrush.Stretch = CompositionStretch.UniformToFill;
                surfaceBrush.HorizontalAlignmentRatio = 0.5f;
                surfaceBrush.VerticalAlignmentRatio = 0.5f;
                surfaceBrush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;

                var factory = GetBlurFactory(_compositor);
                effectBrush = factory.CreateBrush();
                effectBrush.Properties.InsertColor("Base.Color", baseUnderlay);
                effectBrush.Properties.InsertScalar("Blur.BlurAmount", 54f);
                effectBrush.SetSourceParameter("Cover", surfaceBrush);

                visual = _compositor.CreateSpriteVisual();
                visual.Brush = effectBrush;
                visual.Opacity = 0f;

                entry = new LayerEntry
                {
                    Visual = visual,
                    Surface = surface,
                    SurfaceBrush = surfaceBrush,
                    EffectBrush = effectBrush,
                    Stream = stream
                };
                stream = null;
                surface = null;
                surfaceBrush = null;
                effectBrush = null;
                visual = null;

                var w = (float)Math.Max(1.0, _host.ActualWidth);
                var h = (float)Math.Max(1.0, _host.ActualHeight);
                UpdateLayerLayout(entry, w, h);

                var previous = _current;
                _outgoing?.Dispose();
                _outgoing = previous;
                _current = entry;
                _container.Children.InsertAtTop(entry.Visual);

                void RevealNewLayer()
                {
                    if (_disposed || entry.Disposed || gen != _generation || _compositor is null || _container is null) return;
                    entry.Stream?.Dispose();
                    entry.Stream = null;

                    var shouldAnim = animate && Helpers.Motion.Enabled && Helpers.Motion.QualityLevel != MotionQualityLevel.Off;
                    if (!shouldAnim)
                    {
                        entry.Visual.Opacity = 1f;
                        if (_outgoing is { } oldLayer)
                        {
                            _container.Children.Remove(oldLayer.Visual);
                            oldLayer.Dispose();
                            _outgoing = null;
                        }
                        return;
                    }

                    var fadeDur = TimeSpan.FromMilliseconds(Helpers.Motion.ScaledDuration(MotionProfile.MediaBackdropFadeDuration));
                    var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    using var anim = _compositor.CreateScalarKeyFrameAnimation();
                    anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    anim.InsertKeyFrame(1f, 1f, Helpers.Motion.CreateBezierEase(_compositor, MotionProfile.PageHandoverEnterCurve));
                    anim.Duration = fadeDur;
                    anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    entry.Visual.StartAnimation("Opacity", anim);
                    batch.Completed += (_, _) =>
                    {
                        batch.Dispose();
                        if (_disposed || gen != _generation) return;
                        if (_outgoing is { } finishedOld && !ReferenceEquals(finishedOld, _current))
                        {
                            try { _container?.Children.Remove(finishedOld.Visual); } catch { }
                            finishedOld.Dispose();
                            _outgoing = null;
                        }
                    };
                    batch.End();
                }

                entry.Surface.LoadCompleted += (_, _) => _host.DispatcherQueue?.TryEnqueue(RevealNewLayer);
            }
            catch
            {
                entry?.Dispose();
                try { effectBrush?.Dispose(); } catch { }
                try { surfaceBrush?.Dispose(); } catch { }
                try { surface?.Dispose(); } catch { }
                try { stream?.Dispose(); } catch { }
                try { visual?.Dispose(); } catch { }
            }
        }

        private void DisposeAllLayers()
        {
            if (_container is not null)
            {
                try { _container.Children.RemoveAll(); } catch { }
            }
            _current?.Dispose();
            _outgoing?.Dispose();
            _current = null;
            _outgoing = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            _host.SizeChanged -= OnHostSizeChanged;
            _host.Loaded -= OnHostLoaded;
            DisposeAllLayers();
            if (_container is not null)
            {
                try { ElementCompositionPreview.SetElementChildVisual(_host, null); } catch { }
                try { _container.Dispose(); } catch { }
                _container = null;
            }
            _compositor = null;
        }
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Action> MediaControlSettlers = new();

    /// <summary>
    /// 为播放器内的所有交互按钮/触发控件挂载轻盈 GPU Composition 悬停膨胀与按压回弹反馈：
    /// 若按钮包含语义矢量图标，则自动锁定作用在按钮模板内层视觉框（RootBorder），与内部线条结构动画优雅分工互不冲突。
    /// </summary>
    static void AttachMediaControlMotion(Control control, float hoverScale = 1.055f, float pressScale = 0.92f)
    {
        if (MediaControlSettlers.TryGetValue(control, out _)) return;

        var controlRef = new WeakReference<Control>(control);
        WeakReference<FrameworkElement>? visualHostRef = null;
        bool hovered = false;
        bool pressed = false;

        FrameworkElement? ResolveVisualTarget(Control ctrl)
        {
            if (visualHostRef is not null && visualHostRef.TryGetTarget(out var cached) && cached.IsLoaded) return cached;
            if (ctrl is ButtonBase && VisualTreeHelper.GetChildrenCount(ctrl) > 0 &&
                VisualTreeHelper.GetChild(ctrl, 0) is FrameworkElement tmplRoot)
            {
                visualHostRef = new WeakReference<FrameworkElement>(tmplRoot);
                return tmplRoot;
            }
            return ctrl;
        }

        void ApplyState(bool animated)
        {
            if (!controlRef.TryGetTarget(out var ctrl)) return;
            var targetEl = ResolveVisualTarget(ctrl);
            if (targetEl is null) return;
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(targetEl);
                var w = (float)(targetEl.ActualWidth > 0 ? targetEl.ActualWidth : ctrl.ActualWidth);
                var h = (float)(targetEl.ActualHeight > 0 ? targetEl.ActualHeight : ctrl.ActualHeight);
                if (w > 0 && h > 0)
                {
                    v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                }

                var s = !ctrl.IsEnabled ? 1.0f : (pressed ? pressScale : (hovered ? hoverScale : 1.0f));
                var targetScale = new Vector3(s, s, 1f);
                if (!animated || !Helpers.Motion.Enabled || Helpers.Motion.QualityLevel == MotionQualityLevel.Off || !targetEl.IsLoaded)
                {
                    v.StopAnimation("Scale");
                    v.Scale = targetScale;
                    return;
                }

                var dur = Helpers.Motion.ScaledDuration(pressed
                    ? MotionProfile.MediaControlPressDuration
                    : (hovered ? MotionProfile.MediaControlHoverInDuration : MotionProfile.MediaControlHoverOutDuration));
                var curve = pressed ? MotionProfile.EnterCurve : (hovered ? MotionProfile.CardExpandCurve : MotionProfile.NaturalExitCurve);
                Helpers.CompositionVectorHelper.AnimateVector3(v, "Scale", targetScale, dur, curve);
            }
            catch { }
        }

        PointerEventHandler onEnter = (_, _) => { if (!controlRef.TryGetTarget(out var ctrl) || !ctrl.IsEnabled) return; hovered = true; ApplyState(true); };
        PointerEventHandler onExit = (_, _) => { hovered = false; pressed = false; ApplyState(true); };
        PointerEventHandler onPress = (_, _) => { if (!controlRef.TryGetTarget(out var ctrl) || !ctrl.IsEnabled) return; pressed = true; ApplyState(true); };
        PointerEventHandler onRelease = (_, _) => { pressed = false; ApplyState(true); };

        control.AddHandler(UIElement.PointerEnteredEvent, onEnter, true);
        control.AddHandler(UIElement.PointerExitedEvent, onExit, true);
        control.AddHandler(UIElement.PointerCanceledEvent, onExit, true);
        control.AddHandler(UIElement.PointerCaptureLostEvent, onExit, true);
        control.AddHandler(UIElement.PointerPressedEvent, onPress, true);
        control.AddHandler(UIElement.PointerReleasedEvent, onRelease, true);
        control.IsEnabledChanged += (_, e) => { if (e.NewValue is false) { hovered = false; pressed = false; ApplyState(false); } };
        control.Unloaded += (_, _) => { hovered = false; pressed = false; ApplyState(false); };

        MediaControlSettlers.Add(control, () => { hovered = false; pressed = false; ApplyState(false); });
    }

    static void AnimateVisualPulse(UIElement? element, float peakScale = 1.09f, int durationMs = MotionProfile.MediaPulseDuration)
    {
        if (element is not FrameworkElement { IsLoaded: true } fe ||
            !Helpers.Motion.Enabled || Helpers.Motion.QualityLevel == MotionQualityLevel.Off)
        {
            return;
        }
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(fe);
            if (fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                v.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
            }
            var totalMs = Helpers.Motion.ScaledDuration(durationMs);
            var compositor = v.Compositor;
            using var anim = compositor.CreateVector3KeyFrameAnimation();
            anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            anim.InsertKeyFrame(0.38f, new Vector3(peakScale, peakScale, 1f), Helpers.Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve));
            anim.InsertKeyFrame(1f, Vector3.One, Helpers.Motion.CreateBezierEase(compositor, MotionProfile.NaturalExitCurve));
            anim.Duration = TimeSpan.FromMilliseconds(Math.Max(90, totalMs));
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Scale", anim);
        }
        catch { }
    }

    private sealed class SwapHandoverState
    {
        public int Generation;
        public bool IsActive;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, SwapHandoverState> SwapStates = new();

    static bool IsContentSwapActive(UIElement? element) =>
        element is not null && SwapStates.TryGetValue(element, out var state) && state.IsActive;

    static void AnimateContentSwapSlide(UIElement? element, int direction, float distance = 14f, float restingOpacity = 1f)
    {
        if (element is not FrameworkElement fe) return;
        var state = SwapStates.GetOrCreateValue(fe);
        var gen = ++state.Generation;

        if (!fe.IsLoaded || !Helpers.Motion.Enabled || Helpers.Motion.QualityLevel == MotionQualityLevel.Off)
        {
            state.IsActive = false;
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(fe);
                v.StopAnimation("Translation");
                v.StopAnimation("Opacity");
                v.Properties.InsertVector3("Translation", Vector3.Zero);
                v.Opacity = restingOpacity;
            }
            catch { }
            return;
        }

        try
        {
            state.IsActive = true;
            ElementCompositionPreview.SetIsTranslationEnabled(fe, true);
            var v = ElementCompositionPreview.GetElementVisual(fe);
            if (fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                v.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
            }

            var dir = direction >= 0 ? 1f : -1f;
            var compositor = v.Compositor;
            var outMs = Helpers.Motion.ScaledDuration(MotionProfile.MediaSwapOutDuration);
            var inMs = Helpers.Motion.ScaledDuration(MotionProfile.MediaSwapInDuration);

            using var exitEase = Helpers.Motion.CreateBezierEase(compositor, MotionProfile.FadeOutCurve);
            var outBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            using var outTrans = compositor.CreateVector3KeyFrameAnimation();
            outTrans.InsertExpressionKeyFrame(0f, "this.StartingValue");
            outTrans.InsertKeyFrame(1f, new Vector3(-dir * distance, 0f, 0f), exitEase);
            outTrans.Duration = TimeSpan.FromMilliseconds(outMs);
            outTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Translation", outTrans);

            using var outOp = compositor.CreateScalarKeyFrameAnimation();
            outOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            outOp.InsertKeyFrame(1f, 0.06f, exitEase);
            outOp.Duration = TimeSpan.FromMilliseconds(outMs);
            outOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", outOp);

            outBatch.Completed += (_, _) =>
            {
                outBatch.Dispose();
                if (state.Generation != gen || !fe.IsLoaded)
                {
                    if (state.Generation == gen) state.IsActive = false;
                    return;
                }

                try
                {
                    var enterStart = new Vector3(dir * (distance * 1.15f), 0f, 0f);
                    v.StopAnimation("Translation");
                    v.StopAnimation("Opacity");
                    v.Properties.InsertVector3("Translation", enterStart);
                    v.Opacity = 0.06f;

                    using var enterEase = Helpers.Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve);
                    var inBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    using var inTrans = compositor.CreateVector3KeyFrameAnimation();
                    inTrans.InsertKeyFrame(0f, enterStart);
                    inTrans.InsertKeyFrame(1f, Vector3.Zero, enterEase);
                    inTrans.Duration = TimeSpan.FromMilliseconds(inMs);
                    inTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Translation", inTrans);

                    using var inOp = compositor.CreateScalarKeyFrameAnimation();
                    inOp.InsertKeyFrame(0f, 0.06f);
                    inOp.InsertKeyFrame(1f, restingOpacity, enterEase);
                    inOp.Duration = TimeSpan.FromMilliseconds(inMs);
                    inOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Opacity", inOp);
                    inBatch.Completed += (_, _) =>
                    {
                        inBatch.Dispose();
                        if (state.Generation == gen) state.IsActive = false;
                    };
                    inBatch.End();
                }
                catch
                {
                    if (state.Generation == gen) state.IsActive = false;
                }
            };
            outBatch.End();
        }
        catch
        {
            state.IsActive = false;
        }
    }
}
