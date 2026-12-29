using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 第 13 节状态型控件（ToggleSwitch / CheckBox / RadioButton / Slider / 媒体进度条）语义交互行为：
/// 复用系统原生无障碍、键盘焦点与 ThemeResource 禁用语义，使用 GPU Compositor 驱动
/// 悬停感知、逐段描边绘制、平滑滑块伸缩（绝不造成果冻回弹或拖动输入滞后）。
/// </summary>
public static class LivingStatefulControlBehavior
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(LivingStatefulControlBehavior),
        new PropertyMetadata(false, OnEnabledChanged));

    public static readonly DependencyProperty IsMediaProgressProperty = DependencyProperty.RegisterAttached(
        "IsMediaProgress",
        typeof(bool),
        typeof(LivingStatefulControlBehavior),
        new PropertyMetadata(false, OnIsMediaProgressChanged));

    private static readonly ConditionalWeakTable<FrameworkElement, IStatefulMotionAdapter> Adapters = new();

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetIsMediaProgress(DependencyObject element, bool value) => element.SetValue(IsMediaProgressProperty, value);
    public static bool GetIsMediaProgress(DependencyObject element) => (bool)element.GetValue(IsMediaProgressProperty);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        var enabled = e.NewValue is true;
        if (!enabled)
        {
            if (Adapters.TryGetValue(fe, out var existing))
            {
                existing.Detach();
                Adapters.Remove(fe);
            }
            return;
        }

        if (Adapters.TryGetValue(fe, out _)) return;
        IStatefulMotionAdapter? adapter = fe switch
        {
            ToggleSwitch ts => new ToggleSwitchMotionAdapter(ts),
            CheckBox cb => new CheckBoxMotionAdapter(cb),
            RadioButton rb => new RadioButtonMotionAdapter(rb),
            Slider sl => new SliderMotionAdapter(sl),
            _ => null
        };
        if (adapter is null) return;
        Adapters.Add(fe, adapter);
        adapter.Attach();
    }

    private static void OnIsMediaProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Slider slider && e.NewValue is true)
        {
            SetEnabled(slider, true);
            if (Adapters.TryGetValue(slider, out var adapter) && adapter is SliderMotionAdapter sa)
            {
                sa.IsMediaProgress = true;
            }
        }
    }

#if PERFORMANCE_PROBE
    internal static void ProbeSetHover(FrameworkElement target, bool hovered)
    {
        if (Adapters.TryGetValue(target, out var adapter)) adapter.ProbeSetHover(hovered);
    }
#endif

    private interface IStatefulMotionAdapter : ILivingMotionParticipant
    {
        void Attach();
        void Detach();
        void ProbeSetHover(bool hovered);
    }

    private static T? FindPart<T>(DependencyObject? root, string? name = null) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && (name is null || (child is FrameworkElement fe && fe.Name == name)))
            {
                return typed;
            }
            var nested = FindPart<T>(child, name);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static bool CanAnimate(Control c) => Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && c.IsEnabled && c.IsLoaded;

    private static Color ResolveAccentColor(FrameworkElement scope, bool forCheckedFill = false)
    {
        if (forCheckedFill && WindowMaterialPalette.ResolveThemeBrush(scope, "AccentFillColorDefaultBrush") is SolidColorBrush fill)
            return fill.Color;
        var key = forCheckedFill
            ? (scope.ActualTheme == ElementTheme.Dark ? "SystemAccentColorLight2" : "SystemAccentColorDark1")
            : "SystemAccentColor";
        if (WindowMaterialPalette.ResolveThemeBrush(scope, key) is SolidColorBrush scb) return scb.Color;
        if (Application.Current.Resources.TryGetValue(key, out var rawKey) && rawKey is Color ck) return ck;
        if (WindowMaterialPalette.ResolveThemeBrush(scope, "SystemAccentColor") is SolidColorBrush fb) return fb.Color;
        if (Application.Current.Resources.TryGetValue("SystemAccentColor", out var raw) && raw is Color c) return c;
        return scope.ActualTheme == ElementTheme.Dark ? Color.FromArgb(255, 76, 194, 255) : Color.FromArgb(255, 0, 103, 192);
    }

    private static Color ResolveOnAccentInkColor(FrameworkElement scope, Color accentBg)
    {
        var luminance = (0.299 * accentBg.R + 0.587 * accentBg.G + 0.114 * accentBg.B) / 255.0;
        return luminance > 0.44 ? Color.FromArgb(255, 16, 18, 22) : Colors.White;
    }

    // ------------------------------------------------------------------
    // 1. ToggleSwitch（第 13.1 节）：1.10x 抓握预备 + 局部光照 + 240ms 非果冻伸缩切换
    // ------------------------------------------------------------------
    private sealed class ToggleSwitchMotionAdapter : IStatefulMotionAdapter
    {
        private readonly ToggleSwitch _ts;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private const float HoverKnobScale = 1.08f;
        private const int HoverInDurationMs = 115;
        private const int HoverOutDurationMs = 135;

        private FrameworkElement? _knob;
        private CompositionScopedBatch? _toggleBatch;
        private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _toggleCompleted;
        private int _toggleGen;
        private bool _hovered;
        private long _animUntilMs;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public ToggleSwitchMotionAdapter(ToggleSwitch ts)
        {
            _ts = ts;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => HandleHover(false);
        }

        public void Attach()
        {
            _ts.Loaded += OnLoaded;
            _ts.Unloaded += OnUnloaded;
            _ts.Toggled += OnToggled;
            _ts.IsEnabledChanged += OnEnabledChanged;
            _ts.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _ts.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _ts.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            if (_ts.IsLoaded) EnsureParts();
        }

        public void Detach()
        {
            _ts.Loaded -= OnLoaded;
            _ts.Unloaded -= OnUnloaded;
            _ts.Toggled -= OnToggled;
            _ts.IsEnabledChanged -= OnEnabledChanged;
            _ts.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _ts.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _ts.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            SettleImmediate();
        }

        private void OnLoaded(object s, RoutedEventArgs e) => EnsureParts();
        private void OnUnloaded(object s, RoutedEventArgs e) { _hovered = false; SettleImmediate(); }
        private void OnEnabledChanged(object s, DependencyPropertyChangedEventArgs e) { if (e.NewValue is false) { _hovered = false; SettleImmediate(); } }

        private void EnsureParts()
        {
            _knob ??= FindPart<FrameworkElement>(_ts, "SwitchKnob");
        }

        /// <summary>
        /// WinUI 原生模板可能在 PointerOver 时对圆点施加 XAML ScaleTransform，
        /// 它会与合成缩放相乘形成生硬跳变；动画前先把原生缩放复位到 1。
        /// </summary>
        private void NeutralizeNativeKnobScale()
        {
            if (_knob?.RenderTransform is not ScaleTransform scale) return;
            if (Math.Abs(scale.ScaleX - 1f) > 0.001f) scale.ScaleX = 1f;
            if (Math.Abs(scale.ScaleY - 1f) > 0.001f) scale.ScaleY = 1f;
        }

        private void HandleHover(bool hovered)
        {
            _hovered = hovered;
            EnsureParts();
            if (!CanAnimate(_ts))
            {
                SettleImmediate();
                return;
            }
            CancelToggleBatch();
            _toggleGen++;
            var hoverDur = Motion.ScaledDuration(hovered ? HoverInDurationMs : HoverOutDurationMs);
            MarkActive(hoverDur);
            if (_knob is not null)
            {
                NeutralizeNativeKnobScale();
                var v = ElementCompositionPreview.GetElementVisual(_knob);
                var w = _knob.ActualWidth > 0 ? (float)_knob.ActualWidth : 12f;
                var h = _knob.ActualHeight > 0 ? (float)_knob.ActualHeight : 12f;
                v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                var target = hovered ? HoverKnobScale : 1.0f;
                CompositionVectorHelper.AnimateVector3(
                    v,
                    "Scale",
                    new Vector3(target, target, 1f),
                    hoverDur,
                    hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve);
            }
        }

        private void OnToggled(object sender, RoutedEventArgs e)
        {
            EnsureParts();
            if (!CanAnimate(_ts) || _knob is null) { SettleImmediate(); return; }

            CancelToggleBatch();
            var dur = Motion.ScaledDuration(MotionProfile.ToggleSwitchDuration);
            var stretchMs = Math.Max(48, (int)Math.Round(dur * 0.30));
            MarkActive(dur);
            var gen = ++_toggleGen;
            var v = ElementCompositionPreview.GetElementVisual(_knob);
            var compositor = v.Compositor;
            var w = _knob.ActualWidth > 0 ? (float)_knob.ActualWidth : 12f;
            var h = _knob.ActualHeight > 0 ? (float)_knob.ActualHeight : 12f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            NeutralizeNativeKnobScale();

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _toggleBatch = batch;
            _toggleCompleted = (_, _) =>
            {
                if (gen != _toggleGen || !ReferenceEquals(_toggleBatch, batch)) return;
                CancelToggleBatch();
                if (!CanAnimate(_ts) || _knob is null) { SettleImmediate(); return; }
                try
                {
                    var rest = _hovered ? HoverKnobScale : 1.0f;
                    var kv = ElementCompositionPreview.GetElementVisual(_knob);
                    using var spring = kv.Compositor.CreateSpringVector3Animation();
                    spring.DampingRatio = 0.78f;
                    spring.Period = TimeSpan.FromMilliseconds(46);
                    spring.FinalValue = new Vector3(rest, rest, 1f);
                    spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    kv.StartAnimation("Scale", spring);
                }
                catch { SettleImmediate(); }
            };
            batch.Completed += _toggleCompleted;

            using var stretch = compositor.CreateVector3KeyFrameAnimation();
            using var preEase = Motion.CreateBezierEase(compositor, MotionProfile.TogglePreStretchCurve);
            stretch.InsertExpressionKeyFrame(0f, "this.StartingValue");
            stretch.InsertKeyFrame(1f, new Vector3(1.15f, 0.94f, 1f), preEase);
            stretch.Duration = TimeSpan.FromMilliseconds(stretchMs);
            stretch.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Scale", stretch);

            batch.End();
        }

        private void CancelToggleBatch()
        {
            var batch = _toggleBatch;
            var completed = _toggleCompleted;
            _toggleBatch = null;
            _toggleCompleted = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        private void MarkActive(int ms)
        {
            Volatile.Write(ref _animUntilMs, Environment.TickCount64 + ms + 16L);
            Motion.RegisterLivingParticipant(this);
        }

        public void ProbeSetHover(bool hovered) => HandleHover(hovered);

        public void SettleImmediate()
        {
            _toggleGen++;
            CancelToggleBatch();
            Volatile.Write(ref _animUntilMs, 0);
            if (_knob is not null)
            {
                try
                {
                    var v = ElementCompositionPreview.GetElementVisual(_knob);
                    v.StopAnimation("Scale");
                    v.Scale = Vector3.One;
                    NeutralizeNativeKnobScale();
                }
                catch { }
            }
        }
    }

    // ------------------------------------------------------------------
    // 2. CheckBox（第 13.2 节）：ShapeVisual + CompositionPathGeometry TrimEnd 勾线绘制/擦除 + 外框微弹簧
    // ------------------------------------------------------------------
    private sealed class CheckBoxMotionAdapter : IStatefulMotionAdapter
    {
        private readonly CheckBox _cb;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private Rectangle? _boxRect;
        private UIElement? _nativeGlyph;
        private Canvas? _vectorHost;
        private ShapeVisual? _shapeVisual;
        private CompositionSpriteShape? _checkShape;
        private CompositionPathGeometry? _checkGeo;
        private CompositionSpriteShape? _indetShape;
        private CompositionPathGeometry? _indetGeo;
        private CompositionColorBrush? _inkBrush;
        private CompositionScopedBatch? _eraseBatch;
        private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _eraseCompleted;
        private bool _hovered;
        private long _seq;
        private long _animUntilMs;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public CheckBoxMotionAdapter(CheckBox cb)
        {
            _cb = cb;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => HandleHover(false);
        }

        public void Attach()
        {
            _cb.Loaded += OnLoaded;
            _cb.Unloaded += OnUnloaded;
            _cb.Checked += OnCheckedChanged;
            _cb.Unchecked += OnCheckedChanged;
            _cb.Indeterminate += OnCheckedChanged;
            _cb.IsEnabledChanged += OnEnabledChanged;
            _cb.ActualThemeChanged += OnThemeChanged;
            _cb.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _cb.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _cb.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            if (_cb.IsLoaded) EnsurePartsAndSync();
        }

        public void Detach()
        {
            _cb.Loaded -= OnLoaded;
            _cb.Unloaded -= OnUnloaded;
            _cb.Checked -= OnCheckedChanged;
            _cb.Unchecked -= OnCheckedChanged;
            _cb.Indeterminate -= OnCheckedChanged;
            _cb.IsEnabledChanged -= OnEnabledChanged;
            _cb.ActualThemeChanged -= OnThemeChanged;
            _cb.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _cb.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _cb.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            RestoreNativeGlyph();
            SettleImmediate();
        }

        private void OnLoaded(object s, RoutedEventArgs e) => EnsurePartsAndSync();
        private void OnUnloaded(object s, RoutedEventArgs e) { _hovered = false; SettleImmediate(); }
        private void OnEnabledChanged(object s, DependencyPropertyChangedEventArgs e) => SyncVisualImmediate();
        private void OnThemeChanged(FrameworkElement s, object a) => SyncBrushes();

        private void EnsurePartsAndSync()
        {
            EnsureParts();
            SyncVisualImmediate();
        }

        private void EnsureParts()
        {
            _boxRect ??= FindPart<Rectangle>(_cb, "NormalRectangle");
            _nativeGlyph ??= FindPart<UIElement>(_cb, "CheckGlyph");
            if (_boxRect is null || _vectorHost is not null) return;
            if (VisualTreeHelper.GetParent(_boxRect) is not Grid boxCell) return;

            var accent = ResolveAccentColor(_cb, forCheckedFill: true);
            var inkColor = ResolveOnAccentInkColor(_cb, accent);

            _vectorHost = new Canvas
            {
                Width = 16,
                Height = 16,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var hostVis = ElementCompositionPreview.GetElementVisual(_vectorHost);
            var compositor = hostVis.Compositor;
            _inkBrush = compositor.CreateColorBrush(inkColor);

            using (var checkBuilder = new Microsoft.Graphics.Canvas.Geometry.CanvasPathBuilder(null))
            {
                checkBuilder.BeginFigure(3.3f, 8.2f);
                checkBuilder.AddLine(6.6f, 11.4f);
                checkBuilder.AddLine(12.8f, 4.7f);
                checkBuilder.EndFigure(Microsoft.Graphics.Canvas.Geometry.CanvasFigureLoop.Open);
                using var checkCanvasGeo = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePath(checkBuilder);
                _checkShape = CompositionVectorHelper.CreateStrokePathShape(compositor, checkCanvasGeo, _inkBrush, 1.35f);
                _checkGeo = _checkShape.Geometry as CompositionPathGeometry;
                if (_checkGeo is not null) _checkGeo.TrimEnd = 0f;
            }

            using (var indetBuilder = new Microsoft.Graphics.Canvas.Geometry.CanvasPathBuilder(null))
            {
                indetBuilder.BeginFigure(4.2f, 8.0f);
                indetBuilder.AddLine(11.8f, 8.0f);
                indetBuilder.EndFigure(Microsoft.Graphics.Canvas.Geometry.CanvasFigureLoop.Open);
                using var indetCanvasGeo = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePath(indetBuilder);
                _indetShape = CompositionVectorHelper.CreateStrokePathShape(compositor, indetCanvasGeo, _inkBrush, 1.35f);
                _indetGeo = _indetShape.Geometry as CompositionPathGeometry;
                if (_indetGeo is not null) _indetGeo.TrimEnd = 0f;
            }

            _shapeVisual = compositor.CreateShapeVisual();
            _shapeVisual.Size = new Vector2(16f, 16f);
            _shapeVisual.Shapes.Add(_checkShape);
            _shapeVisual.Shapes.Add(_indetShape);
            ElementCompositionPreview.SetElementChildVisual(_vectorHost, _shapeVisual);

            var row = Grid.GetRow(_boxRect);
            var col = Grid.GetColumn(_boxRect);
            Grid.SetRow(_vectorHost, row);
            Grid.SetColumn(_vectorHost, col);
            boxCell.Children.Add(_vectorHost);
        }

        private void SyncBrushes()
        {
            if (_inkBrush is null) return;
            var bg = ResolveAccentColor(_cb, forCheckedFill: true);
            _inkBrush.Color = ResolveOnAccentInkColor(_cb, bg);
        }

        private void CancelEraseBatch()
        {
            var batch = _eraseBatch;
            var completed = _eraseCompleted;
            _eraseBatch = null;
            _eraseCompleted = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        private void RestoreNativeGlyph()
        {
            if (_nativeGlyph is not null) _nativeGlyph.Opacity = 1;
            if (_vectorHost is not null) _vectorHost.Visibility = Visibility.Collapsed;
        }

        private void SyncVisualImmediate()
        {
            CancelEraseBatch();
            EnsureParts();
            SyncBrushes();
            if (!_cb.IsEnabled || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                RestoreNativeGlyph();
                SettleBoxScaleImmediate();
                return;
            }

            if (_nativeGlyph is not null) _nativeGlyph.Opacity = 0;
            if (_checkShape is not null && _checkGeo is not null && _indetShape is not null && _indetGeo is not null && _vectorHost is not null)
            {
                _checkGeo.StopAnimation("TrimEnd");
                _indetGeo.StopAnimation("TrimEnd");
                if (_cb.IsChecked == true)
                {
                    _vectorHost.Visibility = Visibility.Visible;
                    _checkShape.StrokeThickness = 1.35f;
                    _checkGeo.TrimEnd = 1f;
                    _indetShape.StrokeThickness = 0f;
                    _indetGeo.TrimEnd = 0f;
                }
                else if (_cb.IsChecked is null)
                {
                    _vectorHost.Visibility = Visibility.Visible;
                    _checkShape.StrokeThickness = 0f;
                    _checkGeo.TrimEnd = 0f;
                    _indetShape.StrokeThickness = 1.35f;
                    _indetGeo.TrimEnd = 1f;
                }
                else
                {
                    _checkShape.StrokeThickness = 0f;
                    _checkGeo.TrimEnd = 0f;
                    _indetShape.StrokeThickness = 0f;
                    _indetGeo.TrimEnd = 0f;
                    _vectorHost.Visibility = Visibility.Collapsed;
                }
            }
            SettleBoxScaleImmediate();
        }

        private void SettleBoxScaleImmediate()
        {
            if (_boxRect is null) return;
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(_boxRect);
                v.StopAnimation("Scale");
                v.Scale = Vector3.One;
            }
            catch { }
        }

        private void HandleHover(bool hovered)
        {
            _hovered = hovered;
            EnsureParts();
            if (!CanAnimate(_cb) || _boxRect is null)
            {
                SettleBoxScaleImmediate();
                return;
            }

            MarkActive(180);
            var v = ElementCompositionPreview.GetElementVisual(_boxRect);
            var w = _boxRect.ActualWidth > 0 ? (float)_boxRect.ActualWidth : 18f;
            var h = _boxRect.ActualHeight > 0 ? (float)_boxRect.ActualHeight : 18f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            CompositionVectorHelper.AnimateVector3(
                v,
                "Scale",
                hovered ? new Vector3(0.94f, 0.94f, 1f) : Vector3.One,
                Motion.ScaledDuration(hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration),
                hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve);
        }

        private void OnCheckedChanged(object sender, RoutedEventArgs e)
        {
            CancelEraseBatch();
            EnsureParts();
            SyncBrushes();
            var seq = Interlocked.Increment(ref _seq);
            if (!CanAnimate(_cb))
            {
                SyncVisualImmediate();
                return;
            }

            if (_nativeGlyph is not null) _nativeGlyph.Opacity = 0;
            if (_vectorHost is not null) _vectorHost.Visibility = Visibility.Visible;

            const int checkDrawMs = 210;
            const int eraseMs = 135;
            MarkActive(checkDrawMs);

            if (_boxRect is not null)
            {
                var bv = ElementCompositionPreview.GetElementVisual(_boxRect);
                var w = _boxRect.ActualWidth > 0 ? (float)_boxRect.ActualWidth : 18f;
                var h = _boxRect.ActualHeight > 0 ? (float)_boxRect.ActualHeight : 18f;
                bv.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                bv.StopAnimation("Scale");
                bv.Scale = new Vector3(0.94f, 0.94f, 1f);
                using var spring = bv.Compositor.CreateSpringVector3Animation();
                spring.DampingRatio = 0.78f;
                spring.Period = TimeSpan.FromMilliseconds(44);
                spring.FinalValue = _hovered ? new Vector3(0.96f, 0.96f, 1f) : Vector3.One;
                spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                bv.StartAnimation("Scale", spring);
            }

            if (_cb.IsChecked == true && _checkShape is not null && _checkGeo is not null && _indetShape is not null && _indetGeo is not null)
            {
                _indetGeo.StopAnimation("TrimEnd");
                _indetGeo.TrimEnd = 0f;
                _indetShape.StrokeThickness = 0f;

                _checkShape.StrokeThickness = 1.35f;
                CompositionVectorHelper.AnimateScalar(_checkGeo, "TrimEnd", 1f, Motion.ScaledDuration(checkDrawMs), MotionProfile.EnterCurve);
            }
            else if (_cb.IsChecked is null && _indetShape is not null && _indetGeo is not null && _checkShape is not null && _checkGeo is not null)
            {
                _checkGeo.StopAnimation("TrimEnd");
                _checkGeo.TrimEnd = 0f;
                _checkShape.StrokeThickness = 0f;

                _indetShape.StrokeThickness = 1.35f;
                CompositionVectorHelper.AnimateScalar(_indetGeo, "TrimEnd", 1f, Motion.ScaledDuration(190), MotionProfile.EnterCurve);
            }
            else if (_checkShape is not null && _checkGeo is not null && _indetShape is not null && _indetGeo is not null)
            {
                var compositor = _checkShape.Compositor;
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _eraseBatch = batch;
                _eraseCompleted = (_, _) =>
                {
                    if (seq != Volatile.Read(ref _seq) || !ReferenceEquals(_eraseBatch, batch)) return;
                    CancelEraseBatch();
                    try
                    {
                        if (_cb.IsChecked == false)
                        {
                            _checkShape.StrokeThickness = 0f;
                            _indetShape.StrokeThickness = 0f;
                            if (_vectorHost is not null) _vectorHost.Visibility = Visibility.Collapsed;
                        }
                    }
                    catch { }
                };
                batch.Completed += _eraseCompleted;
                if (_indetShape.StrokeThickness > 0.1f)
                {
                    CompositionVectorHelper.AnimateScalar(_indetGeo, "TrimEnd", 0f, Motion.ScaledDuration(eraseMs), MotionProfile.NaturalExitCurve);
                }
                else
                {
                    CompositionVectorHelper.AnimateScalar(_checkGeo, "TrimEnd", 0f, Motion.ScaledDuration(eraseMs), MotionProfile.NaturalExitCurve);
                }
                batch.End();
            }
        }

        private void MarkActive(int ms)
        {
            Volatile.Write(ref _animUntilMs, Environment.TickCount64 + ms + 32L);
            Motion.RegisterLivingParticipant(this);
        }

        public void ProbeSetHover(bool hovered) => HandleHover(hovered);

        public void SettleImmediate()
        {
            Interlocked.Increment(ref _seq);
            CancelEraseBatch();
            Volatile.Write(ref _animUntilMs, 0);
            SyncVisualImmediate();
        }
    }

    // ------------------------------------------------------------------
    // 3. RadioButton（第 13.3 节）：外环悬停收束，选中内圆点自中心舒展、旧选项同步收缩
    // ------------------------------------------------------------------
    private sealed class RadioButtonMotionAdapter : IStatefulMotionAdapter
    {
        private readonly RadioButton _rb;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private FrameworkElement? _outerEllipse;
        private FrameworkElement? _checkOuter;
        private FrameworkElement? _dotGlyph;
        private bool _hovered;
        private long _animUntilMs;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public RadioButtonMotionAdapter(RadioButton rb)
        {
            _rb = rb;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => HandleHover(false);
        }

        public void Attach()
        {
            _rb.Loaded += OnLoaded;
            _rb.Unloaded += OnUnloaded;
            _rb.Checked += OnCheckStateChanged;
            _rb.Unchecked += OnCheckStateChanged;
            _rb.IsEnabledChanged += OnEnabledChanged;
            _rb.ActualThemeChanged += OnThemeChanged;
            _rb.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _rb.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _rb.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            if (_rb.IsLoaded) EnsureParts();
        }

        public void Detach()
        {
            _rb.Loaded -= OnLoaded;
            _rb.Unloaded -= OnUnloaded;
            _rb.Checked -= OnCheckStateChanged;
            _rb.Unchecked -= OnCheckStateChanged;
            _rb.IsEnabledChanged -= OnEnabledChanged;
            _rb.ActualThemeChanged -= OnThemeChanged;
            _rb.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _rb.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _rb.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            SettleImmediate();
        }

        private void OnLoaded(object s, RoutedEventArgs e) { EnsureParts(); SyncDotColor(); }
        private void OnUnloaded(object s, RoutedEventArgs e) { _hovered = false; SettleImmediate(); }
        private void OnEnabledChanged(object s, DependencyPropertyChangedEventArgs e) { if (e.NewValue is false) { _hovered = false; SettleImmediate(); } else SyncDotColor(); }
        private void OnThemeChanged(FrameworkElement s, object a) => SyncDotColor();

        private void EnsureParts()
        {
            _outerEllipse ??= FindPart<FrameworkElement>(_rb, "OuterEllipse");
            _checkOuter ??= FindPart<FrameworkElement>(_rb, "CheckOuterEllipse");
            _dotGlyph ??= FindPart<FrameworkElement>(_rb, "CheckGlyph");
        }

        private void SyncDotColor()
        {
            if (_dotGlyph is not Ellipse dot || !_rb.IsEnabled) return;
            var accentBg = ResolveAccentColor(_rb, forCheckedFill: true);
            dot.Fill = new SolidColorBrush(ResolveOnAccentInkColor(_rb, accentBg));
        }

        private void HandleHover(bool hovered)
        {
            _hovered = hovered;
            EnsureParts();
            if (!CanAnimate(_rb))
            {
                SettleImmediate();
                return;
            }
            MarkActive(180);
            var target = hovered ? new Vector3(0.93f, 0.93f, 1f) : Vector3.One;
            foreach (var ring in new[] { _outerEllipse, _checkOuter })
            {
                if (ring is null) continue;
                var v = ElementCompositionPreview.GetElementVisual(ring);
                var w = ring.ActualWidth > 0 ? (float)ring.ActualWidth : 20f;
                var h = ring.ActualHeight > 0 ? (float)ring.ActualHeight : 20f;
                v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                CompositionVectorHelper.AnimateVector3(v, "Scale", target, Motion.ScaledDuration(170), MotionProfile.EnterCurve);
            }
        }

        private void OnCheckStateChanged(object sender, RoutedEventArgs e)
        {
            EnsureParts();
            SyncDotColor();
            if (!CanAnimate(_rb) || _dotGlyph is null) return;
            MarkActive(220);

            var v = ElementCompositionPreview.GetElementVisual(_dotGlyph);
            var w = _dotGlyph.ActualWidth > 0 ? (float)_dotGlyph.ActualWidth : 10f;
            var h = _dotGlyph.ActualHeight > 0 ? (float)_dotGlyph.ActualHeight : 10f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

            if (_rb.IsChecked == true)
            {
                v.StopAnimation("Scale");
                v.Scale = new Vector3(0.05f, 0.05f, 1f);
                CompositionVectorHelper.AnimateVector3(v, "Scale", Vector3.One, Motion.ScaledDuration(220), MotionProfile.EnterCurve);
            }
            else
            {
                CompositionVectorHelper.AnimateVector3(v, "Scale", new Vector3(0.05f, 0.05f, 1f), Motion.ScaledDuration(170), MotionProfile.NaturalExitCurve);
            }
        }

        private void MarkActive(int ms)
        {
            Volatile.Write(ref _animUntilMs, Environment.TickCount64 + ms + 16L);
            Motion.RegisterLivingParticipant(this);
        }

        public void ProbeSetHover(bool hovered) => HandleHover(hovered);

        public void SettleImmediate()
        {
            Volatile.Write(ref _animUntilMs, 0);
            foreach (var ring in new[] { _outerEllipse, _checkOuter, _dotGlyph })
            {
                if (ring is null) continue;
                try
                {
                    var v = ElementCompositionPreview.GetElementVisual(ring);
                    v.StopAnimation("Scale");
                    v.Scale = Vector3.One;
                }
                catch { }
            }
        }
    }

    // ------------------------------------------------------------------
    // 4. Slider & Media 进度条（第 13.4 / 13.5 节）：<=1.12x 抓握反馈与局部光效，绝对零输入延迟
    // ------------------------------------------------------------------
    private sealed class SliderMotionAdapter : IStatefulMotionAdapter
    {
        private readonly Slider _slider;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private readonly PointerEventHandler _pressedHandler;
        private readonly PointerEventHandler _releasedHandler;
        private readonly PointerEventHandler _canceledHandler;
        private Thumb? _thumb;
        private FrameworkElement? _trackBar;
        private FrameworkElement? _decreaseBar;
        private bool _hovered;
        private bool _dragging;
        private double _lastValue = double.NaN;
        private long _animUntilMs;

        public bool IsMediaProgress { get; set; }
        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public SliderMotionAdapter(Slider slider)
        {
            _slider = slider;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => HandleHover(false);
            _pressedHandler = (_, _) => HandleDrag(true);
            _releasedHandler = (_, _) => HandleDrag(false);
            _canceledHandler = (_, _) => { _hovered = false; HandleDrag(false); };
        }

        public void Attach()
        {
            _slider.Loaded += OnLoaded;
            _slider.Unloaded += OnUnloaded;
            _slider.ValueChanged += OnValueChanged;
            _slider.IsEnabledChanged += OnEnabledChanged;
            _slider.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _slider.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _slider.AddHandler(UIElement.PointerCanceledEvent, _canceledHandler, true);
            _slider.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, true);
            _slider.AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, true);
            _slider.AddHandler(UIElement.PointerCaptureLostEvent, _releasedHandler, true);
            if (_slider.IsLoaded) EnsureParts();
        }

        public void Detach()
        {
            _slider.Loaded -= OnLoaded;
            _slider.Unloaded -= OnUnloaded;
            _slider.ValueChanged -= OnValueChanged;
            _slider.IsEnabledChanged -= OnEnabledChanged;
            _slider.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _slider.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _slider.RemoveHandler(UIElement.PointerCanceledEvent, _canceledHandler);
            _slider.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            _slider.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
            _slider.RemoveHandler(UIElement.PointerCaptureLostEvent, _releasedHandler);
            SettleImmediate();
        }

        private void OnLoaded(object s, RoutedEventArgs e) => EnsureParts();
        private void OnUnloaded(object s, RoutedEventArgs e) { _hovered = false; _dragging = false; SettleImmediate(); }
        private void OnEnabledChanged(object s, DependencyPropertyChangedEventArgs e) { if (e.NewValue is false) { _hovered = false; _dragging = false; SettleImmediate(); } }
        private void OnValueChanged(object s, RangeBaseValueChangedEventArgs e)
        {
            var prev = _lastValue;
            _lastValue = e.NewValue;
            if (double.IsNaN(prev) || _dragging || !CanAnimate(_slider)) return;
            var span = Math.Max(1e-6, _slider.Maximum - _slider.Minimum);
            if (Math.Abs(e.NewValue - prev) / span >= 0.015)
            {
                PulseDiscreteStep();
            }
        }

        private void PulseDiscreteStep()
        {
            EnsureParts();
            if (_thumb is null) return;
            MarkActive(210);
            var v = ElementCompositionPreview.GetElementVisual(_thumb);
            var w = _thumb.ActualWidth > 0 ? (float)_thumb.ActualWidth : 20f;
            var h = _thumb.ActualHeight > 0 ? (float)_thumb.ActualHeight : 20f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var rest = _hovered ? 1.06f : 1.0f;
            CompositionVectorHelper.AnimateVector3Pulse(
                v,
                "Scale",
                new Vector3(1.14f, 1.14f, 1f),
                new Vector3(rest, rest, 1f),
                Motion.ScaledDuration(80),
                Motion.ScaledDuration(120),
                MotionProfile.CardExpandCurve,
                MotionProfile.EnterCurve);
        }

        private void EnsureParts()
        {
            _thumb ??= FindPart<Thumb>(_slider, "HorizontalThumb") ?? FindPart<Thumb>(_slider, "VerticalThumb");
            _trackBar ??= FindPart<FrameworkElement>(_slider, "HorizontalTrackRect");
            _decreaseBar ??= FindPart<FrameworkElement>(_slider, "HorizontalDecreaseRect");
        }

        private void HandleHover(bool hovered)
        {
            _hovered = hovered;
            EnsureParts();
            if (!CanAnimate(_slider))
            {
                SettleImmediate();
                return;
            }
            ApplyThumbAndTrackState(hovered || _dragging);
        }

        private void HandleDrag(bool dragging)
        {
            _dragging = dragging;
            EnsureParts();
            if (!CanAnimate(_slider)) return;
            ApplyThumbAndTrackState(_hovered || dragging);
        }

        private void ApplyThumbAndTrackState(bool active)
        {
            MarkActive(170);
            if (_thumb is not null)
            {
                var v = ElementCompositionPreview.GetElementVisual(_thumb);
                var w = _thumb.ActualWidth > 0 ? (float)_thumb.ActualWidth : 20f;
                var h = _thumb.ActualHeight > 0 ? (float)_thumb.ActualHeight : 20f;
                v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                var targetScale = _dragging ? 1.12f : (_hovered ? 1.06f : 1.0f);
                if (!_dragging)
                {
                    using var spring = v.Compositor.CreateSpringVector3Animation();
                    spring.DampingRatio = 0.80f;
                    spring.Period = TimeSpan.FromMilliseconds(44);
                    spring.FinalValue = new Vector3(targetScale, targetScale, 1f);
                    spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Scale", spring);
                }
                else
                {
                    CompositionVectorHelper.AnimateVector3(v, "Scale", new Vector3(targetScale, targetScale, 1f), Motion.ScaledDuration(130), MotionProfile.EnterCurve);
                }
            }

            var trackScaleY = active ? (IsMediaProgress ? 1.42f : 1.32f) : 1.0f;
            foreach (var bar in new[] { _trackBar, _decreaseBar })
            {
                if (bar is null) continue;
                var bv = ElementCompositionPreview.GetElementVisual(bar);
                var bw = bar.ActualWidth > 0 ? (float)bar.ActualWidth : 100f;
                var bh = bar.ActualHeight > 0 ? (float)bar.ActualHeight : 4f;
                bv.CenterPoint = new Vector3(bw * 0.5f, bh * 0.5f, 0f);
                CompositionVectorHelper.AnimateVector3(
                    bv,
                    "Scale",
                    new Vector3(1f, trackScaleY, 1f),
                    Motion.ScaledDuration(active ? 150 : 140),
                    active ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve);
            }
        }

        private void MarkActive(int ms)
        {
            Volatile.Write(ref _animUntilMs, Environment.TickCount64 + ms + 16L);
            Motion.RegisterLivingParticipant(this);
        }

        public void ProbeSetHover(bool hovered) => HandleHover(hovered);

        public void SettleImmediate()
        {
            Volatile.Write(ref _animUntilMs, 0);
            if (_thumb is not null)
            {
                try
                {
                    var v = ElementCompositionPreview.GetElementVisual(_thumb);
                    v.StopAnimation("Scale");
                    v.Scale = Vector3.One;
                }
                catch { }
            }
            foreach (var bar in new[] { _trackBar, _decreaseBar })
            {
                if (bar is null) continue;
                try
                {
                    var bv = ElementCompositionPreview.GetElementVisual(bar);
                    bv.StopAnimation("Scale");
                    bv.Scale = Vector3.One;
                }
                catch { }
            }
        }
    }
}
