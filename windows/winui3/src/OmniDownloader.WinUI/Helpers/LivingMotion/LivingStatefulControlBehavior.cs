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
        private readonly PointerEventHandler _movedHandler;
        private const float HoverKnobScale = 1.14f;
        private const int HoverInDurationMs = 160;
        private const int HoverOutDurationMs = 180;

        private FrameworkElement? _knob;
        private FrameworkElement? _trackOuter;
        private Border? _glowHost;
        private SpriteVisual? _glowVisual;
        private CompositionRadialGradientBrush? _glowBrush;
        private bool _hovered;
        private long _animUntilMs;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public ToggleSwitchMotionAdapter(ToggleSwitch ts)
        {
            _ts = ts;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => HandleHover(false);
            _movedHandler = (_, e) => UpdateGlowCenter(e);
        }

        public void Attach()
        {
            _ts.Loaded += OnLoaded;
            _ts.Unloaded += OnUnloaded;
            _ts.Toggled += OnToggled;
            _ts.IsEnabledChanged += OnEnabledChanged;
            _ts.ActualThemeChanged += OnThemeChanged;
            _ts.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _ts.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _ts.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            _ts.AddHandler(UIElement.PointerMovedEvent, _movedHandler, true);
            if (_ts.IsLoaded) EnsureParts();
        }

        public void Detach()
        {
            _ts.Loaded -= OnLoaded;
            _ts.Unloaded -= OnUnloaded;
            _ts.Toggled -= OnToggled;
            _ts.IsEnabledChanged -= OnEnabledChanged;
            _ts.ActualThemeChanged -= OnThemeChanged;
            _ts.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _ts.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _ts.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            _ts.RemoveHandler(UIElement.PointerMovedEvent, _movedHandler);
            SettleImmediate();
        }

        private void OnLoaded(object s, RoutedEventArgs e) => EnsureParts();
        private void OnUnloaded(object s, RoutedEventArgs e) { _hovered = false; SettleImmediate(); }
        private void OnEnabledChanged(object s, DependencyPropertyChangedEventArgs e) { if (e.NewValue is false) { _hovered = false; SettleImmediate(); } }
        private void OnThemeChanged(FrameworkElement s, object a) => UpdateGlowPalette();

        private void EnsureParts()
        {
            _knob ??= FindPart<FrameworkElement>(_ts, "SwitchKnob");
            _trackOuter ??= FindPart<FrameworkElement>(_ts, "OuterBorder");
            if (_trackOuter is null) return;
            var parent = VisualTreeHelper.GetParent(_trackOuter) as Grid;
            if (parent is not null && _glowHost is null)
            {
                _glowHost = new Border
                {
                    Width = 40,
                    Height = 20,
                    CornerRadius = new CornerRadius(10),
                    IsHitTestVisible = false,
                    HorizontalAlignment = _trackOuter.HorizontalAlignment,
                    VerticalAlignment = _trackOuter.VerticalAlignment,
                    Margin = _trackOuter.Margin
                };
                Grid.SetRow(_glowHost, Grid.GetRow(_trackOuter));
                Grid.SetColumn(_glowHost, Grid.GetColumn(_trackOuter));
                var outerIdx = parent.Children.IndexOf(_trackOuter);
                parent.Children.Insert(Math.Clamp(outerIdx + 1, 0, parent.Children.Count), _glowHost);

                var hostVis = ElementCompositionPreview.GetElementVisual(_glowHost);
                var c = hostVis.Compositor;
                _glowBrush = c.CreateRadialGradientBrush();
                _glowBrush.MappingMode = CompositionMappingMode.Absolute;
                _glowBrush.EllipseCenter = new Vector2(20f, 10f);
                _glowBrush.EllipseRadius = new Vector2(22f, 18f);
                UpdateGlowPalette();

                var geo = c.CreateRoundedRectangleGeometry();
                geo.Size = new Vector2(40f, 20f);
                geo.CornerRadius = new Vector2(10f, 10f);

                _glowVisual = c.CreateSpriteVisual();
                _glowVisual.Size = new Vector2(40f, 20f);
                _glowVisual.Brush = _glowBrush;
                _glowVisual.Opacity = 0f;
                _glowVisual.Clip = c.CreateGeometricClip(geo);
                ElementCompositionPreview.SetElementChildVisual(_glowHost, _glowVisual);
            }
        }

        private void UpdateGlowPalette()
        {
            if (_glowBrush is null) return;
            var accent = ResolveAccentColor(_ts);
            var isDark = _ts.ActualTheme == ElementTheme.Dark;
            var c = _glowBrush.Compositor;
            _glowBrush.ColorStops.Clear();
            var peakAlpha = (byte)(_ts.IsOn ? (isDark ? 22 : 18) : (isDark ? 16 : 18));
            var tint = _ts.IsOn ? accent : (isDark ? Color.FromArgb(255, 225, 232, 244) : Color.FromArgb(255, 65, 85, 115));
            _glowBrush.ColorStops.Add(c.CreateColorGradientStop(0.0f, Color.FromArgb(peakAlpha, tint.R, tint.G, tint.B)));
            _glowBrush.ColorStops.Add(c.CreateColorGradientStop(0.6f, Color.FromArgb((byte)(peakAlpha / 3), tint.R, tint.G, tint.B)));
            _glowBrush.ColorStops.Add(c.CreateColorGradientStop(1.0f, Color.FromArgb(0, tint.R, tint.G, tint.B)));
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

        private void UpdateGlowCenter(PointerRoutedEventArgs e)
        {
            if (!_hovered || _glowHost is null || _glowBrush is null || !Motion.IsFullMotion) return;
            try
            {
                var pt = e.GetCurrentPoint(_glowHost).Position;
                var cx = (float)Math.Clamp(pt.X, 6.0, 34.0);
                var cy = (float)Math.Clamp(pt.Y, 4.0, 16.0);
                _glowBrush.EllipseCenter = new Vector2(cx, cy);
            }
            catch { }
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
            MarkActive(hovered ? HoverInDurationMs : HoverOutDurationMs);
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
                    hovered ? HoverInDurationMs : HoverOutDurationMs,
                    MotionProfile.PageHandoverEnterCurve);
            }
            if (_glowVisual is not null && Motion.IsFullMotion)
            {
                CompositionVectorHelper.AnimateScalar(_glowVisual, "Opacity", hovered ? 1f : 0f, 180, MotionProfile.EnterCurve);
            }
        }

        private void OnToggled(object sender, RoutedEventArgs e)
        {
            EnsureParts();
            UpdateGlowPalette();
            if (!CanAnimate(_ts) || _knob is null) { SettleImmediate(); return; }

            var dur = MotionProfile.ToggleSwitchDuration;
            MarkActive(dur);
            var v = ElementCompositionPreview.GetElementVisual(_knob);
            var w = _knob.ActualWidth > 0 ? (float)_knob.ActualWidth : 12f;
            var h = _knob.ActualHeight > 0 ? (float)_knob.ActualHeight : 12f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var rest = _hovered ? HoverKnobScale : 1.0f;

            // One writer and one animation: a second delayed StartAnimation on
            // Scale cancels the first segment before it is ever presented.
            using var animation = v.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            animation.InsertKeyFrame(Math.Clamp(95f / dur, .1f, .9f), new Vector3(1.18f, .94f, 1), Motion.Ease(v.Compositor));
            animation.InsertKeyFrame(1, new Vector3(rest, rest, 1), Motion.Ease(v.Compositor));
            animation.Duration = TimeSpan.FromMilliseconds(dur);
            animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Scale", animation);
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
            if (_glowVisual is not null)
            {
                try
                {
                    _glowVisual.StopAnimation("Opacity");
                    _glowVisual.Opacity = 0f;
                }
                catch { }
            }
        }
    }

    // ------------------------------------------------------------------
    // 2. CheckBox（第 13.2 节）：94% 边框微收 + 中心填充展开 + GPU 逐段勾线绘制/擦除 + Indeterminate 支持
    // ------------------------------------------------------------------
    private sealed class CheckBoxMotionAdapter : IStatefulMotionAdapter
    {
        private readonly CheckBox _cb;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private Rectangle? _boxRect;
        private UIElement? _nativeGlyph;
        private Border? _fillBurst;
        private Canvas? _vectorHost;
        private Canvas? _checkClipHost;
        private Microsoft.UI.Xaml.Shapes.Path? _checkPath;
        private Microsoft.UI.Xaml.Shapes.Path? _indetPath;
        private InsetClip? _checkClip;
        private SolidColorBrush? _inkBrush;
        private SolidColorBrush? _accentFillBrush;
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
            _accentFillBrush = new SolidColorBrush(accent);
            _inkBrush = new SolidColorBrush(ResolveOnAccentInkColor(_cb, accent));

            _fillBurst = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(3.5),
                Background = _accentFillBrush,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0
            };

            _vectorHost = new Canvas
            {
                Width = 16,
                Height = 16,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            _checkClipHost = new Canvas
            {
                Width = 16,
                Height = 16,
                IsHitTestVisible = false
            };

            var checkGeo = new PathGeometry();
            var checkFig = new PathFigure { StartPoint = new Point(3.3, 8.2), IsClosed = false };
            var seg = new PolyLineSegment();
            seg.Points.Add(new Point(6.6, 11.4));
            seg.Points.Add(new Point(12.8, 4.7));
            checkFig.Segments.Add(seg);
            checkGeo.Figures.Add(checkFig);
            _checkPath = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = checkGeo,
                Stroke = _inkBrush,
                StrokeThickness = 1.65,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };

            var indetGeo = new PathGeometry();
            var indetFig = new PathFigure { StartPoint = new Point(4.2, 8.0), IsClosed = false };
            indetFig.Segments.Add(new LineSegment { Point = new Point(11.8, 8.0) });
            indetGeo.Figures.Add(indetFig);
            _indetPath = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = indetGeo,
                Stroke = _inkBrush,
                StrokeThickness = 1.65,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };

            _checkClipHost.Children.Add(_checkPath);
            _vectorHost.Children.Add(_checkClipHost);
            _vectorHost.Children.Add(_indetPath);

            var rectVis = ElementCompositionPreview.GetElementVisual(_checkClipHost);
            _checkClip = rectVis.Compositor.CreateInsetClip(0f, 0f, 16f, 0f);
            rectVis.Clip = _checkClip;

            var row = Grid.GetRow(_boxRect);
            var col = Grid.GetColumn(_boxRect);
            Grid.SetRow(_fillBurst, row);
            Grid.SetColumn(_fillBurst, col);
            Grid.SetRow(_vectorHost, row);
            Grid.SetColumn(_vectorHost, col);
            boxCell.Children.Add(_fillBurst);
            boxCell.Children.Add(_vectorHost);
        }

        private void SyncBrushes()
        {
            var bg = ResolveAccentColor(_cb, forCheckedFill: true);
            if (_accentFillBrush is not null) _accentFillBrush.Color = bg;
            if (_inkBrush is not null) _inkBrush.Color = ResolveOnAccentInkColor(_cb, bg);
        }

        private void RestoreNativeGlyph()
        {
            if (_nativeGlyph is not null) _nativeGlyph.Opacity = 1;
            if (_vectorHost is not null) _vectorHost.Visibility = Visibility.Collapsed;
            if (_fillBurst is not null) _fillBurst.Opacity = 0;
        }

        private void SyncVisualImmediate()
        {
            EnsureParts();
            SyncBrushes();
            if (!_cb.IsEnabled || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                RestoreNativeGlyph();
                SettleBoxScaleImmediate();
                return;
            }

            if (_nativeGlyph is not null) _nativeGlyph.Opacity = 0;
            if (_vectorHost is not null) _vectorHost.Visibility = Visibility.Visible;
            if (_fillBurst is not null) _fillBurst.Opacity = 0;

            if (_checkPath is not null && _checkClip is not null && _indetPath is not null)
            {
                if (_cb.IsChecked == true)
                {
                    _checkPath.Visibility = Visibility.Visible;
                    _indetPath.Visibility = Visibility.Collapsed;
                    _checkClip.StopAnimation("RightInset");
                    _checkClip.RightInset = 0f;
                }
                else if (_cb.IsChecked is null)
                {
                    _checkPath.Visibility = Visibility.Collapsed;
                    _indetPath.Visibility = Visibility.Visible;
                    var iv = ElementCompositionPreview.GetElementVisual(_indetPath);
                    iv.StopAnimation("Scale");
                    iv.Scale = Vector3.One;
                }
                else
                {
                    _checkPath.Visibility = Visibility.Collapsed;
                    _indetPath.Visibility = Visibility.Collapsed;
                    _checkClip.StopAnimation("RightInset");
                    _checkClip.RightInset = 16f;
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
            CompositionVectorHelper.AnimateVector3(v, "Scale", hovered ? new Vector3(0.94f, 0.94f, 1f) : Vector3.One, 170, MotionProfile.EnterCurve);
        }

        private void OnCheckedChanged(object sender, RoutedEventArgs e)
        {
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

            var dur = MotionProfile.CheckBoxDuration;
            MarkActive(dur);

            if (_boxRect is not null)
            {
                var bv = ElementCompositionPreview.GetElementVisual(_boxRect);
                var w = _boxRect.ActualWidth > 0 ? (float)_boxRect.ActualWidth : 18f;
                var h = _boxRect.ActualHeight > 0 ? (float)_boxRect.ActualHeight : 18f;
                bv.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                CompositionVectorHelper.AnimateVector3(bv, "Scale", _hovered ? new Vector3(0.96f, 0.96f, 1f) : Vector3.One, dur, MotionProfile.EnterCurve);
            }

            if (_cb.IsChecked == true && _checkPath is not null && _checkClip is not null)
            {
                _checkPath.Visibility = Visibility.Visible;
                if (_indetPath is not null) _indetPath.Visibility = Visibility.Collapsed;

                if (_fillBurst is not null && Motion.IsFullMotion)
                {
                    _fillBurst.Opacity = 1;
                    var fv = ElementCompositionPreview.GetElementVisual(_fillBurst);
                    fv.CenterPoint = new Vector3(9f, 9f, 0f);
                    fv.StopAnimation("Scale");
                    fv.StopAnimation("Opacity");
                    fv.Scale = new Vector3(0.28f, 0.28f, 1f);
                    fv.Opacity = 0.92f;
                    CompositionVectorHelper.AnimateVector3(fv, "Scale", Vector3.One, 190, MotionProfile.EnterCurve);
                    CompositionVectorHelper.AnimateScalar(fv, "Opacity", 0f, 140, MotionProfile.NaturalExitCurve, delayMs: 120);
                }

                _checkClip.StopAnimation("RightInset");
                _checkClip.RightInset = 14.2f;
                CompositionVectorHelper.AnimateScalar(_checkClip, "RightInset", 0f, dur, MotionProfile.EnterCurve, delayMs: 25);
            }
            else if (_cb.IsChecked is null && _indetPath is not null)
            {
                if (_checkPath is not null) _checkPath.Visibility = Visibility.Collapsed;
                _indetPath.Visibility = Visibility.Visible;
                var iv = ElementCompositionPreview.GetElementVisual(_indetPath);
                iv.CenterPoint = new Vector3(8f, 8f, 0f);
                iv.StopAnimation("Scale");
                iv.Scale = new Vector3(0.20f, 1f, 1f);
                CompositionVectorHelper.AnimateVector3(iv, "Scale", Vector3.One, 190, MotionProfile.EnterCurve);
            }
            else if (_checkPath is not null && _checkClip is not null)
            {
                // 取消选中：从终点向起点反向擦除勾选路径，完毕后再隐藏矢量节点
                _checkPath.Visibility = Visibility.Visible;
                if (_indetPath is not null) _indetPath.Visibility = Visibility.Collapsed;
                _checkClip.StopAnimation("RightInset");
                CompositionVectorHelper.AnimateScalar(_checkClip, "RightInset", 14.5f, 180, MotionProfile.NaturalExitCurve);
                _ = HideCheckAfterEraseAsync(seq);
            }
        }

        private async Task HideCheckAfterEraseAsync(long seq)
        {
            try
            {
                await Task.Delay(195);
                if (seq != Volatile.Read(ref _seq)) return;
                _cb.DispatcherQueue?.TryEnqueue(() =>
                {
                    if (seq != Volatile.Read(ref _seq)) return;
                    if (_cb.IsChecked == false && _checkPath is not null) _checkPath.Visibility = Visibility.Collapsed;
                });
            }
            catch { }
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
                CompositionVectorHelper.AnimateVector3(v, "Scale", target, 170, MotionProfile.EnterCurve);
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
                CompositionVectorHelper.AnimateVector3(v, "Scale", Vector3.One, 220, MotionProfile.EnterCurve);
            }
            else
            {
                CompositionVectorHelper.AnimateVector3(v, "Scale", new Vector3(0.05f, 0.05f, 1f), 170, MotionProfile.NaturalExitCurve);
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
        private Thumb? _thumb;
        private Grid? _sliderContainer;
        private Border? _thumbGlowHost;
        private SpriteVisual? _thumbGlowVisual;
        private CompositionRadialGradientBrush? _thumbGlowBrush;
        private FrameworkElement? _trackBar;
        private FrameworkElement? _decreaseBar;
        private bool _hovered;
        private bool _dragging;
        private long _animUntilMs;

        public bool IsMediaProgress { get; set; }
        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public SliderMotionAdapter(Slider slider)
        {
            _slider = slider;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => { _dragging = false; HandleHover(false); };
            _pressedHandler = (_, _) => HandleDrag(true);
            _releasedHandler = (_, _) => HandleDrag(false);
        }

        public void Attach()
        {
            _slider.Loaded += OnLoaded;
            _slider.Unloaded += OnUnloaded;
            _slider.ValueChanged += OnValueChanged;
            _slider.IsEnabledChanged += OnEnabledChanged;
            _slider.ActualThemeChanged += OnThemeChanged;
            _slider.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _slider.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _slider.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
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
            _slider.ActualThemeChanged -= OnThemeChanged;
            _slider.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _slider.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _slider.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            _slider.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            _slider.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
            _slider.RemoveHandler(UIElement.PointerCaptureLostEvent, _releasedHandler);
            SettleImmediate();
        }

        private void OnLoaded(object s, RoutedEventArgs e) => EnsureParts();
        private void OnUnloaded(object s, RoutedEventArgs e) { _hovered = false; _dragging = false; SettleImmediate(); }
        private void OnEnabledChanged(object s, DependencyPropertyChangedEventArgs e) { if (e.NewValue is false) { _hovered = false; _dragging = false; SettleImmediate(); } }
        private void OnThemeChanged(FrameworkElement s, object a) => UpdateGlowPalette();
        private void OnValueChanged(object s, RangeBaseValueChangedEventArgs e) => SyncGlowPosition();

        private void EnsureParts()
        {
            _thumb ??= FindPart<Thumb>(_slider, "HorizontalThumb") ?? FindPart<Thumb>(_slider, "VerticalThumb");
            _sliderContainer ??= FindPart<Grid>(_slider, "SliderContainer");
            _trackBar ??= FindPart<FrameworkElement>(_slider, "HorizontalTrackRect");
            _decreaseBar ??= FindPart<FrameworkElement>(_slider, "HorizontalDecreaseRect");
            if (_thumb is not null && _thumbGlowHost is null && VisualTreeHelper.GetParent(_thumb) is Grid thumbCell)
            {
                _thumbGlowHost = new Border
                {
                    Width = 34,
                    Height = 34,
                    IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(_thumbGlowHost, Grid.GetColumn(_thumb));
                Grid.SetRow(_thumbGlowHost, Grid.GetRow(_thumb));
                Grid.SetRowSpan(_thumbGlowHost, Grid.GetRowSpan(_thumb));
                var thumbIndex = thumbCell.Children.IndexOf(_thumb);
                thumbCell.Children.Insert(Math.Clamp(thumbIndex, 0, thumbCell.Children.Count), _thumbGlowHost);

                var hv = ElementCompositionPreview.GetElementVisual(_thumbGlowHost);
                var c = hv.Compositor;
                _thumbGlowBrush = c.CreateRadialGradientBrush();
                _thumbGlowBrush.MappingMode = CompositionMappingMode.Absolute;
                _thumbGlowBrush.EllipseCenter = new Vector2(17f, 17f);
                _thumbGlowBrush.EllipseRadius = new Vector2(16f, 16f);
                UpdateGlowPalette();

                _thumbGlowVisual = c.CreateSpriteVisual();
                _thumbGlowVisual.Size = new Vector2(34f, 34f);
                _thumbGlowVisual.Brush = _thumbGlowBrush;
                _thumbGlowVisual.Opacity = 0f;
                ElementCompositionPreview.SetElementChildVisual(_thumbGlowHost, _thumbGlowVisual);
            }
        }

        private void UpdateGlowPalette()
        {
            if (_thumbGlowBrush is null) return;
            var accent = ResolveAccentColor(_slider);
            var c = _thumbGlowBrush.Compositor;
            var isDark = _slider.ActualTheme == ElementTheme.Dark;
            var peak = (byte)(isDark ? 26 : 20);
            _thumbGlowBrush.ColorStops.Clear();
            _thumbGlowBrush.ColorStops.Add(c.CreateColorGradientStop(0f, Color.FromArgb(peak, accent.R, accent.G, accent.B)));
            _thumbGlowBrush.ColorStops.Add(c.CreateColorGradientStop(0.55f, Color.FromArgb((byte)(peak / 3), accent.R, accent.G, accent.B)));
            _thumbGlowBrush.ColorStops.Add(c.CreateColorGradientStop(1f, Color.FromArgb(0, accent.R, accent.G, accent.B)));
        }

        private void SyncGlowPosition()
        {
            if (!_hovered || _thumbGlowBrush is null) return;
            _thumbGlowBrush.EllipseCenter = new Vector2(17f, 17f);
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
                CompositionVectorHelper.AnimateVector3(v, "Scale", new Vector3(targetScale, targetScale, 1f), 130, MotionProfile.EnterCurve);
            }

            if (IsMediaProgress)
            {
                var trackScaleY = active ? 1.38f : 1.0f;
                foreach (var bar in new[] { _trackBar, _decreaseBar })
                {
                    if (bar is null) continue;
                    var bv = ElementCompositionPreview.GetElementVisual(bar);
                    var bw = bar.ActualWidth > 0 ? (float)bar.ActualWidth : 100f;
                    var bh = bar.ActualHeight > 0 ? (float)bar.ActualHeight : 4f;
                    bv.CenterPoint = new Vector3(bw * 0.5f, bh * 0.5f, 0f);
                    CompositionVectorHelper.AnimateVector3(bv, "Scale", new Vector3(1f, trackScaleY, 1f), 150, MotionProfile.EnterCurve);
                }
            }

            if (_thumbGlowVisual is not null && Motion.IsFullMotion)
            {
                CompositionVectorHelper.AnimateScalar(_thumbGlowVisual, "Opacity", _dragging ? 1.0f : (_hovered ? 0.78f : 0f), 150, MotionProfile.EnterCurve);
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
            if (_thumbGlowVisual is not null)
            {
                try
                {
                    _thumbGlowVisual.StopAnimation("Opacity");
                    _thumbGlowVisual.Opacity = 0f;
                }
                catch { }
            }
        }
    }
}
