using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 语义化矢量结构图标公共基座：
/// Preserves 16×16 geometry, display-space stroke weight and host interaction state.
/// </summary>
public abstract class SemanticIconBase : Grid, ILivingMotionParticipant
{
    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize),
        typeof(double),
        typeof(SemanticIconBase),
        new PropertyMetadata(15.0, (d, _) => ((SemanticIconBase)d).UpdateIconDimensions()));

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(SemanticIconBase),
        new PropertyMetadata(DefaultStrokeWeight, (d, _) => ((SemanticIconBase)d).UpdateStrokeThickness()));

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground),
        typeof(Brush),
        typeof(SemanticIconBase),
        new PropertyMetadata(null, (d, _) => ((SemanticIconBase)d).SyncForegroundInkBrush()));

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected readonly Canvas IconCanvas;
    private protected readonly SemanticMotionController Controller;

    private const double DesignViewportSize = 16.0;
    // 对齐左侧边栏 16px Segoe Fluent Icons 视觉线宽（约 1.05 DIP 精密细线）
    private const double DefaultStrokeWeight = 1.05;
    private readonly List<(XamlPath Path, bool HasStroke, bool HasFill)> _themedShapes = new();
    private readonly Dictionary<XamlPath, double> _strokeRatios = new();
    private readonly PointerEventHandler _enteredHandler;
    private readonly PointerEventHandler _exitedHandler;
    private readonly PointerEventHandler _pressedHandler;
    private readonly PointerEventHandler _releasedHandler;

    private ButtonBase? _hostButton;
    private ContentPresenter? _foregroundOwner;
    private long _fgCallbackToken;
    private Brush? _currentInkBrush;
    private bool _hovered;
    private bool _pressed;

    public bool IsAnimating => Controller.IsAnimating;
    protected bool IsHostHovered => _hovered;
    protected bool IsHostPressed => _pressed;
    protected ButtonBase? HostButton => _hostButton;

    protected SemanticIconBase()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        IconCanvas = new Canvas
        {
            Width = 16,
            Height = 16,
            IsHitTestVisible = false
        };

        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = IconCanvas,
            IsHitTestVisible = false
        };
        Children.Add(viewbox);

        Controller = new SemanticMotionController(this, OnSettleImmediate);
        _enteredHandler = HandleHostPointerEntered;
        _exitedHandler = HandleHostPointerExited;
        _pressedHandler = HandleHostPointerPressed;
        _releasedHandler = HandleHostPointerReleased;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
        UpdateIconDimensions();
    }

    private void UpdateIconDimensions()
    {
        var size = IconSize > 0 ? IconSize : 15.0;
        Width = size;
        Height = size;
        UpdateStrokeThickness();
    }

    private void UpdateStrokeThickness()
    {
        // Viewbox 会等比缩放几何与线宽，需反向补偿布局缩放，使 12~24 DIP 的常规按键图标保持约 1.05 DIP 的一致视觉线宽；
        // 对超大型居中展示图标（如 56 DIP 音符封面）则温和放宽有效尺寸，避免高放大倍数下线条过细。
        var rawSize = IconSize > 0 ? IconSize : 15.0;
        var effectiveSize = rawSize <= 24.0 ? rawSize : 24.0 + (rawSize - 24.0) * 0.35;
        var weight = StrokeThickness > 0 ? StrokeThickness : DefaultStrokeWeight;
        foreach (var (path, ratio) in _strokeRatios)
        {
            path.StrokeThickness = weight * ratio * DesignViewportSize / effectiveSize;
        }
    }

    protected XamlPath CreateStrokePath(Geometry geometry, double? strokeThickness = null, bool registerTheme = true)
    {
        var p = new XamlPath
        {
            Data = geometry,
            StrokeThickness = strokeThickness ?? StrokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        if (registerTheme) RegisterThemedShape(p, stroke: true, fill: false);
        return p;
    }

    protected XamlPath CreateFillPath(Geometry geometry, bool registerTheme = true)
    {
        var p = new XamlPath
        {
            Data = geometry,
            IsHitTestVisible = false
        };
        if (registerTheme) RegisterThemedShape(p, stroke: false, fill: true);
        return p;
    }

    protected void RegisterThemedShape(XamlPath shape, bool stroke, bool fill)
    {
        _themedShapes.Add((shape, stroke, fill));
        if (stroke)
        {
            var weight = StrokeThickness > 0 ? StrokeThickness : DefaultStrokeWeight;
            _strokeRatios[shape] = shape.StrokeThickness / weight;
            UpdateStrokeThickness();
        }
        if (_currentInkBrush is not null)
        {
            if (stroke) shape.Stroke = _currentInkBrush;
            if (fill) shape.Fill = _currentInkBrush;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Controller.Attach();
        AttachToHostAncestors();
        SyncForegroundInkBrush();
        OnIconLoaded();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _hovered = false;
        _pressed = false;
        StopSettlementTimer();
        Controller.Detach();
        DetachFromHostAncestors();
        OnSettleImmediate();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => SyncForegroundInkBrush();

    private void AttachToHostAncestors()
    {
        DetachFromHostAncestors();

        DependencyObject? cur = VisualTreeHelper.GetParent(this);
        while (cur is not null)
        {
            if (_foregroundOwner is null && cur is ContentPresenter cp)
            {
                _foregroundOwner = cp;
            }
            if (cur is ButtonBase btn)
            {
                _hostButton = btn;
                break;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }

        if (_foregroundOwner is not null)
        {
            _fgCallbackToken = _foregroundOwner.RegisterPropertyChangedCallback(
                ContentPresenter.ForegroundProperty, (_, _) => SyncForegroundInkBrush());
        }
        else if (_hostButton is not null)
        {
            _fgCallbackToken = _hostButton.RegisterPropertyChangedCallback(
                Control.ForegroundProperty, (_, _) => SyncForegroundInkBrush());
        }

        if (_hostButton is not null)
        {
            // 通知全局按压策略本按钮由专属矢量结构动画接管，禁止再对整个按钮做机械整块缩放
            Motion.SetSemanticControl(_hostButton, true);
            _hostButton.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _hostButton.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _hostButton.AddHandler(UIElement.PointerCaptureLostEvent, _exitedHandler, true);
            _hostButton.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            _hostButton.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, true);
            _hostButton.AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, true);
            _hostButton.IsEnabledChanged += OnHostEnabledChanged;
        }
    }

    private void DetachFromHostAncestors()
    {
        if (_foregroundOwner is not null && _fgCallbackToken != 0)
        {
            try { _foregroundOwner.UnregisterPropertyChangedCallback(ContentPresenter.ForegroundProperty, _fgCallbackToken); } catch { }
        }
        else if (_hostButton is not null && _fgCallbackToken != 0)
        {
            try { _hostButton.UnregisterPropertyChangedCallback(Control.ForegroundProperty, _fgCallbackToken); } catch { }
        }
        _fgCallbackToken = 0;
        _foregroundOwner = null;

        if (_hostButton is not null)
        {
            _hostButton.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _hostButton.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _hostButton.RemoveHandler(UIElement.PointerCaptureLostEvent, _exitedHandler);
            _hostButton.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            _hostButton.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            _hostButton.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
            _hostButton.IsEnabledChanged -= OnHostEnabledChanged;
            _hostButton = null;
        }
    }

    private void OnHostEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SyncForegroundInkBrush();
        if (e.NewValue is false)
        {
            _hovered = false;
            _pressed = false;
            OnSettleImmediate();
        }
    }

    internal void SyncForegroundInkBrush()
    {
        Brush? ink = Foreground;
        if (ink is null && _foregroundOwner is not null) ink = _foregroundOwner.Foreground;
        ink ??= _hostButton?.Foreground;
        ink ??= WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorPrimaryBrush");
        ink ??= new SolidColorBrush(ActualTheme == ElementTheme.Dark ? Color.FromArgb(255, 242, 242, 242) : Color.FromArgb(255, 23, 25, 28));

        _currentInkBrush = ink;
        foreach (var (path, hasStroke, hasFill) in _themedShapes)
        {
            if (hasStroke && !ReferenceEquals(path.Stroke, ink)) path.Stroke = ink;
            if (hasFill && !ReferenceEquals(path.Fill, ink)) path.Fill = ink;
        }
    }

    private void HandleHostPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_hostButton is { IsEnabled: false }) return;
        _hovered = true;
        Controller.UpdatePointerFlags(hovered: true);
        OnHostHoverChanged(true);
    }

    private void HandleHostPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hovered = false;
        _pressed = false;
        Controller.UpdatePointerFlags(hovered: false, pressed: false);
        OnHostHoverChanged(false);
    }

    private void HandleHostPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_hostButton is { IsEnabled: false }) return;
        _pressed = true;
        Controller.UpdatePointerFlags(pressed: true);
        OnHostPressed();
    }

    private void HandleHostPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _pressed = false;
        Controller.UpdatePointerFlags(pressed: false);
        OnHostReleased();
    }

    public void SettleImmediate() => Controller.SettleImmediate();

    protected void SetExternalPointerHover(bool hovered)
    {
        if (_hovered == hovered) return;
        _hovered = hovered;
        Controller.UpdatePointerFlags(hovered: hovered);
        OnHostHoverChanged(hovered);
    }

    protected virtual void OnIconLoaded() { }
    protected virtual void OnHostHoverChanged(bool hovered) { }
    protected virtual void OnHostPressed() { }
    protected virtual void OnHostReleased() { }
    protected abstract void OnSettleImmediate();

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _settlementTimer;
    private long _settlementGen;

    protected void ScheduleSettlementMark(long generation, int delayMs)
    {
        if (DispatcherQueue is not { } dq) return;
        _settlementGen = generation;
        if (_settlementTimer is null)
        {
            _settlementTimer = dq.CreateTimer();
            _settlementTimer.IsRepeating = false;
            _settlementTimer.Tick += OnSettlementTimerTick;
        }
        _settlementTimer.Stop();
        _settlementTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs + 20));
        _settlementTimer.Start();
    }

    private void OnSettlementTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        Controller.MarkSettled(_settlementGen);
    }

    private void StopSettlementTimer()
    {
        if (_settlementTimer is null) return;
        try
        {
            _settlementTimer.Stop();
            _settlementTimer.Tick -= OnSettlementTimerTick;
        }
        catch { }
        _settlementTimer = null;
    }

    protected static PathGeometry MakeGeometry(params PathFigure[] figures)
    {
        var g = new PathGeometry();
        foreach (var f in figures) g.Figures.Add(f);
        return g;
    }

    protected static PathFigure MakeLine(double x1, double y1, double x2, double y2)
    {
        var fig = new PathFigure { StartPoint = new Point(x1, y1), IsClosed = false, IsFilled = false };
        fig.Segments.Add(new LineSegment { Point = new Point(x2, y2) });
        return fig;
    }

    public static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        if (root is T self) return self;
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            var hit = FindDescendant<T>(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    protected static PathFigure MakePolyline(bool closed, bool filled, params (double X, double Y)[] points)
    {
        var fig = new PathFigure { IsClosed = closed, IsFilled = filled };
        if (points.Length == 0) return fig;
        fig.StartPoint = new Point(points[0].X, points[0].Y);
        var seg = new PolyLineSegment();
        for (var i = 1; i < points.Length; i++)
        {
            seg.Points.Add(new Point(points[i].X, points[i].Y));
        }
        fig.Segments.Add(seg);
        return fig;
    }

    protected static PathFigure MakeArcFigure(
        double startX,
        double startY,
        double endX,
        double endY,
        double radiusX,
        double radiusY,
        Microsoft.UI.Xaml.Media.SweepDirection sweep = Microsoft.UI.Xaml.Media.SweepDirection.Clockwise,
        bool isLargeArc = false,
        bool closed = false,
        bool filled = false)
    {
        var fig = new PathFigure { StartPoint = new Point(startX, startY), IsClosed = closed, IsFilled = filled };
        fig.Segments.Add(new Microsoft.UI.Xaml.Media.ArcSegment
        {
            Point = new Point(endX, endY),
            Size = new Size(radiusX, radiusY),
            SweepDirection = sweep,
            IsLargeArc = isLargeArc
        });
        return fig;
    }

    protected static PathGeometry MakeRoundedRectGeometry(double x, double y, double width, double height, double radius)
    {
        var r = Math.Min(radius, Math.Min(width, height) * 0.5);
        var right = x + width;
        var bottom = y + height;
        var fig = new PathFigure { StartPoint = new Point(x + r, y), IsClosed = true, IsFilled = true };
        fig.Segments.Add(new LineSegment { Point = new Point(right - r, y) });
        if (r > 0) fig.Segments.Add(new Microsoft.UI.Xaml.Media.ArcSegment { Point = new Point(right, y + r), Size = new Size(r, r), SweepDirection = Microsoft.UI.Xaml.Media.SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(right, bottom - r) });
        if (r > 0) fig.Segments.Add(new Microsoft.UI.Xaml.Media.ArcSegment { Point = new Point(right - r, bottom), Size = new Size(r, r), SweepDirection = Microsoft.UI.Xaml.Media.SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(x + r, bottom) });
        if (r > 0) fig.Segments.Add(new Microsoft.UI.Xaml.Media.ArcSegment { Point = new Point(x, bottom - r), Size = new Size(r, r), SweepDirection = Microsoft.UI.Xaml.Media.SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(x, y + r) });
        if (r > 0) fig.Segments.Add(new Microsoft.UI.Xaml.Media.ArcSegment { Point = new Point(x + r, y), Size = new Size(r, r), SweepDirection = Microsoft.UI.Xaml.Media.SweepDirection.Clockwise });
        return MakeGeometry(fig);
    }

    protected static bool ShouldAnimateSemantic => Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;

    protected static bool IsFullSemanticQuality => Motion.Enabled && Motion.QualityLevel == MotionQualityLevel.Full;

    protected static int ScaleDurationForQuality(int baseMs) =>
        Motion.QualityLevel == MotionQualityLevel.Light ? Math.Max(80, (int)Math.Round(baseMs * 0.72)) : baseMs;

    protected static Microsoft.UI.Composition.Visual PrepareMotionVisual(UIElement element, double centerX = 8.0, double centerY = 8.0)
    {
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new System.Numerics.Vector3((float)centerX, (float)centerY, 0f);
        return visual;
    }

    protected static void ResetMotionVisual(Microsoft.UI.Composition.Visual? visual, float opacity = 1f)
    {
        if (visual is null) return;
        try
        {
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
            visual.Scale = System.Numerics.Vector3.One;
            visual.RotationAngleInDegrees = 0f;
            visual.Opacity = opacity;
        }
        catch { }
    }

    protected static void AnimateVisualTranslation(
        Microsoft.UI.Composition.Visual? visual,
        System.Numerics.Vector3 target,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        if (visual is null) return;
        if (!ShouldAnimateSemantic)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
            return;
        }
        CompositionVectorHelper.AnimateVector3(visual, "Translation", target, ScaleDurationForQuality(durationMs), curve, delayMs);
    }

    protected static void AnimateVisualScale(
        Microsoft.UI.Composition.Visual? visual,
        System.Numerics.Vector3 target,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        if (visual is null) return;
        if (!ShouldAnimateSemantic)
        {
            visual.StopAnimation("Scale");
            visual.Scale = target;
            return;
        }
        CompositionVectorHelper.AnimateVector3(visual, "Scale", target, ScaleDurationForQuality(durationMs), curve, delayMs);
    }

    protected static void AnimateVisualRotation(
        Microsoft.UI.Composition.Visual? visual,
        float degrees,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        if (visual is null) return;
        if (!ShouldAnimateSemantic)
        {
            visual.StopAnimation("RotationAngleInDegrees");
            visual.RotationAngleInDegrees = degrees;
            return;
        }
        CompositionVectorHelper.AnimateScalar(visual, "RotationAngleInDegrees", degrees, ScaleDurationForQuality(durationMs), curve, delayMs);
    }

    protected static void AnimateVisualOpacity(
        Microsoft.UI.Composition.Visual? visual,
        float opacity,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        if (visual is null) return;
        if (!ShouldAnimateSemantic)
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = opacity;
            return;
        }
        CompositionVectorHelper.AnimateScalar(visual, "Opacity", opacity, ScaleDurationForQuality(durationMs), curve, delayMs);
    }
}
