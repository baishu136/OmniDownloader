using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 阶段二标杆一：输入框专属光感、点击扩散、焦点边框与真实位置跃出装饰光标（第 10 节）。
/// 六层严格职责分离：
/// 1) 固定背景层（原生 BorderElement）
/// 2) 指针感知光晕层（48~72 DIP 柔和 5 阶非线性衰减，不产生彩色色环与塑料白斑）
/// 3) 点击扩散光层（约 320ms 从点击位置向内柔和扩散并自然消退，绝不呼吸闪烁）
/// 4) 焦点边框与精细高亮层（约 100ms 快速建立明确但克制的焦点响应）
/// 5) 原生文本内容层（IME/选区/输入零延迟）
/// 6) 临时装饰性插入光标层（约 220ms 从下方 8~12 DIP 跃出；无法可靠映射时安全降级）
/// </summary>
internal static class LivingInputBehavior
{
    private static readonly ConditionalWeakTable<TextBox, InputMotionState> States = new();

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(LivingInputBehavior),
        new PropertyMetadata(false, (d, e) =>
        {
            if (d is not TextBox box) return;
            var state = States.GetValue(box, static b => new InputMotionState(b));
            if (e.NewValue is true) state.Attach();
            else state.Detach();
        }));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    public static readonly DependencyProperty UseUnderlineEmphasisProperty = DependencyProperty.RegisterAttached(
        "UseUnderlineEmphasis",
        typeof(bool),
        typeof(LivingInputBehavior),
        new PropertyMetadata(false, (d, e) =>
        {
            if (d is TextBox box && States.TryGetValue(box, out var state))
            {
                state.SetUnderlineEmphasis(e.NewValue is true);
            }
        }));

    public static bool GetUseUnderlineEmphasis(DependencyObject element) => (bool)element.GetValue(UseUnderlineEmphasisProperty);
    public static void SetUseUnderlineEmphasis(DependencyObject element, bool value) => element.SetValue(UseUnderlineEmphasisProperty, value);

    internal static void PulseExternalArrival(TextBox box)
    {
        if (States.TryGetValue(box, out var state))
        {
            state.PulseExternalArrival();
        }
    }

#if PERFORMANCE_PROBE
    internal static bool ProbeSimulateHover(TextBox box, bool entered, double x = 48, double y = 20)
    {
        if (!States.TryGetValue(box, out var state)) return false;
        return state.ProbeSetHover(entered, new Point(x, y));
    }

    internal static bool ProbeSimulateFocusClick(TextBox box, double x = 48, double y = 20)
    {
        if (!States.TryGetValue(box, out var state)) return false;
        return state.ProbeTriggerFocusClick(new Point(x, y));
    }

    internal static void ProbeSetFocus(TextBox box, bool focused)
    {
        if (States.TryGetValue(box, out var state))
        {
            state.ProbeSetFocusState(focused);
        }
    }

    internal static (bool HasHalo, bool HaloVisible, float HaloOpacity, bool RippleAnimating, bool CaretAnimating, bool UnderlineVisible, string LastCaretInfo) ProbeInspect(TextBox box)
    {
        if (!States.TryGetValue(box, out var state)) return default;
        return state.ProbeInspect();
    }
#endif

    private sealed class InputMotionState
    {
        private readonly TextBox _box;
        private readonly SemanticMotionController _controller;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _movedHandler;
        private readonly PointerEventHandler _exitedHandler;
        private readonly PointerEventHandler _pressedHandler;
        private readonly RoutedEventHandler _gotFocusHandler;
        private readonly RoutedEventHandler _lostFocusHandler;

        private bool _attached;
        private bool _hovered;
        private bool _focused;
        private bool _underlineEmphasis;
        private Point _lastPointerPos;
        private bool _hasPointerPos;
        private long _lastPressedTickMs;

        // 模板视觉宿主与可复用合成对象（禁止每帧或每次悬停/移动重建）
        private FrameworkElement? _borderElement;
        private FrameworkElement? _staticFocusBorder;
        private FrameworkElement? _underlineHost;
        private FrameworkElement? _underlineBar;
        private Grid? _lightingHost;
        private Canvas? _overlayCanvas;
        private Border? _decorativeCaret;

        private ContainerVisual? _lightingRootVisual;
        private CompositionRoundedRectangleGeometry? _lightingClipGeo;
        private SpriteVisual? _haloVisual;
        private CompositionRadialGradientBrush? _haloBrush;
        private CompositionColorGradientStop[]? _haloStops;

        private SpriteVisual? _rippleVisual;
        private CompositionRadialGradientBrush? _rippleBrush;
        private CompositionColorGradientStop[]? _rippleStops;

        private Visual? _focusBorderVisual;
        private Visual? _underlineVisual;
        private Visual? _caretVisual;

        private CompositionScopedBatch? _caretBatch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _caretCompleted;
        private long _caretGen;
        private string _lastCaretDebug = "none";

        private CompositionScopedBatch? _rippleBatch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _rippleCompleted;
        private long _rippleGen;

        public InputMotionState(TextBox box)
        {
            _box = box;
            _controller = new SemanticMotionController(box, SettleImmediate);
            _enteredHandler = OnPointerEntered;
            _movedHandler = OnPointerMoved;
            _exitedHandler = OnPointerExited;
            _pressedHandler = OnPointerPressed;
            _gotFocusHandler = OnGotFocus;
            _lostFocusHandler = OnLostFocus;
        }

        public void SetUnderlineEmphasis(bool value)
        {
            _underlineEmphasis = value;
            ApplyUnderlineRestingVisual();
        }

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _underlineEmphasis = GetUseUnderlineEmphasis(_box) || Motion.GetFocusUnderline(_box);
            _controller.Attach();

            _box.Loaded += OnLoaded;
            _box.Unloaded += OnUnloaded;
            _box.ActualThemeChanged += OnActualThemeChanged;
            _box.TextChanged += OnTextChanged;
            _box.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _box.AddHandler(UIElement.PointerMovedEvent, _movedHandler, true);
            _box.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _box.AddHandler(UIElement.PointerCaptureLostEvent, _exitedHandler, true);
            _box.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            _box.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, true);
            _box.GotFocus += _gotFocusHandler;
            _box.LostFocus += _lostFocusHandler;

            if (_box.IsLoaded) InitializeVisualLayers();
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _controller.Detach();

            _box.Loaded -= OnLoaded;
            _box.Unloaded -= OnUnloaded;
            _box.ActualThemeChanged -= OnActualThemeChanged;
            _box.TextChanged -= OnTextChanged;
            _box.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _box.RemoveHandler(UIElement.PointerMovedEvent, _movedHandler);
            _box.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerCaptureLostEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            _box.GotFocus -= _gotFocusHandler;
            _box.LostFocus -= _lostFocusHandler;

            TeardownVisualLayers();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _underlineEmphasis = GetUseUnderlineEmphasis(_box) || Motion.GetFocusUnderline(_box);
            InitializeVisualLayers();
            _focused = _box.FocusState != FocusState.Unfocused;
            SettleImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _hovered = false;
            _focused = false;
            SettleImmediate();
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args) => SyncThemeLightingColors();

        private void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            // 用户真实开始键入时立即收敛装饰性光标，绝不与原生文本输入打架
            CancelDecorativeCaret(immediate: true);
        }

        private void InitializeVisualLayers()
        {
            if (_lightingHost is not null)
            {
                SyncThemeLightingColors();
                UpdateLightingGeometry();
                return;
            }

            try { _box.ApplyTemplate(); } catch { }
            _borderElement = FindDescendantByName(_box, "BorderElement");
            _staticFocusBorder = FindDescendantByName(_box, "StaticFocusBorder");
            _underlineHost = FindDescendantByName(_box, "FocusUnderlineHost");
            _underlineBar = FindDescendantByName(_box, "FocusUnderlineBar");
            _lightingHost = FindDescendantByName(_box, "InputLightingHost") as Grid;
            _overlayCanvas = FindDescendantByName(_box, "InputOverlayCanvas") as Canvas;
            _decorativeCaret = FindDescendantByName(_box, "DecorativeFocusCaret") as Border;

            if (_staticFocusBorder is not null)
            {
                _focusBorderVisual = ElementCompositionPreview.GetElementVisual(_staticFocusBorder);
            }
            if (_underlineBar is not null)
            {
                _underlineVisual = ElementCompositionPreview.GetElementVisual(_underlineBar);
            }
            if (_decorativeCaret is not null)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(_decorativeCaret, true);
                _caretVisual = ElementCompositionPreview.GetElementVisual(_decorativeCaret);
            }

            if (_lightingHost is null) return;

            _lightingHost.SizeChanged -= OnLightingHostSizeChanged;
            _lightingHost.SizeChanged += OnLightingHostSizeChanged;

            var hostVisual = ElementCompositionPreview.GetElementVisual(_lightingHost);
            var compositor = hostVisual.Compositor;

            _lightingClipGeo = compositor.CreateRoundedRectangleGeometry();
            hostVisual.Clip = compositor.CreateGeometricClip(_lightingClipGeo);

            _lightingRootVisual = compositor.CreateContainerVisual();
            ElementCompositionPreview.SetElementChildVisual(_lightingHost, _lightingRootVisual);

            // L2: 指针感知柔和光晕（5 阶平滑钟形 alpha 衰减，避免圆形硬边与塑料色环）
            _haloBrush = compositor.CreateRadialGradientBrush();
            _haloBrush.MappingMode = CompositionMappingMode.Absolute;
            _haloBrush.GradientOriginOffset = Vector2.Zero;
            _haloBrush.EllipseRadius = new Vector2(MotionProfile.InputHoverHaloRadiusDip, MotionProfile.InputHoverHaloRadiusDip);
            _haloStops = CreateBellStops(compositor, _haloBrush);

            _haloVisual = compositor.CreateSpriteVisual();
            _haloVisual.Brush = _haloBrush;
            _haloVisual.Opacity = 0f;
            _lightingRootVisual.Children.InsertAtBottom(_haloVisual);

            // L3: 点击聚焦柔和扩散光（固定 320ms 爆发后彻底归零，绝不持续呼吸）
            _rippleBrush = compositor.CreateRadialGradientBrush();
            _rippleBrush.MappingMode = CompositionMappingMode.Absolute;
            _rippleBrush.GradientOriginOffset = Vector2.Zero;
            _rippleBrush.EllipseRadius = new Vector2(24f, 24f);
            _rippleStops = CreateBellStops(compositor, _rippleBrush);

            _rippleVisual = compositor.CreateSpriteVisual();
            _rippleVisual.Brush = _rippleBrush;
            _rippleVisual.Opacity = 0f;
            _lightingRootVisual.Children.InsertAtTop(_rippleVisual);

            SyncThemeLightingColors();
            UpdateLightingGeometry();
            ApplyUnderlineRestingVisual();
        }

        private void TeardownVisualLayers()
        {
            CancelRipple();
            CancelDecorativeCaret(immediate: true);

            if (_lightingHost is not null)
            {
                _lightingHost.SizeChanged -= OnLightingHostSizeChanged;
                try
                {
                    ElementCompositionPreview.GetElementVisual(_lightingHost).Clip = null;
                    ElementCompositionPreview.SetElementChildVisual(_lightingHost, null);
                }
                catch { }
            }

            _haloBrush?.Dispose();
            _haloBrush = null;
            _haloVisual?.Dispose();
            _haloVisual = null;
            _haloStops = null;

            _rippleBrush?.Dispose();
            _rippleBrush = null;
            _rippleVisual?.Dispose();
            _rippleVisual = null;
            _rippleStops = null;

            _lightingClipGeo?.Dispose();
            _lightingClipGeo = null;
            _lightingRootVisual?.Dispose();
            _lightingRootVisual = null;

            _lightingHost = null;
            _borderElement = null;
            _staticFocusBorder = null;
            _underlineHost = null;
            _underlineBar = null;
            _overlayCanvas = null;
            _decorativeCaret = null;
            _focusBorderVisual = null;
            _underlineVisual = null;
            _caretVisual = null;
        }

        private static CompositionColorGradientStop[] CreateBellStops(Compositor compositor, CompositionRadialGradientBrush brush)
        {
            float[] offsets = { 0f, 0.25f, 0.50f, 0.75f, 1.0f };
            var stops = new CompositionColorGradientStop[offsets.Length];
            for (var i = 0; i < offsets.Length; i++)
            {
                stops[i] = compositor.CreateColorGradientStop(offsets[i], Colors.Transparent);
                brush.ColorStops.Add(stops[i]);
            }
            return stops;
        }

        private void SyncThemeLightingColors()
        {
            if (_haloStops is null || _rippleStops is null) return;
            var isDark = _box.ActualTheme == ElementTheme.Dark;
            var accent = CompositionVectorHelper.ResolveThemeColor(
                _box,
                "AccentFillColorDefaultBrush",
                fallbackLight: Color.FromArgb(255, 0, 95, 184),
                fallbackDark: Color.FromArgb(255, 96, 205, 255));

            // 10.2 & 10.5：单色调柔和钟形高斯衰减（严禁不同停靠点混合白/蓝导致彩色外环或浅色白斑），保持通透温润
            var haloMaxAlpha = isDark ? 20f : 36f;
            var bellWeights = new[] { 1.0f, 0.72f, 0.36f, 0.11f, 0.0f };
            for (var i = 0; i < _haloStops.Length; i++)
            {
                var a = (byte)Math.Clamp((int)MathF.Round(haloMaxAlpha * bellWeights[i]), 0, 255);
                _haloStops[i].Color = Color.FromArgb(a, 255, 255, 255);
            }

            // 浅色点击扩散使用极克制纯主题单色薄透光晕；深色使用柔和冷白薄透光晕，均保证零双色分界圈
            var rippleMaxAlpha = isDark ? 28f : 18f;
            var rippleRgb = isDark ? Color.FromArgb(255, 255, 255, 255) : accent;
            for (var i = 0; i < _rippleStops.Length; i++)
            {
                var a = (byte)Math.Clamp((int)MathF.Round(rippleMaxAlpha * bellWeights[i]), 0, 255);
                _rippleStops[i].Color = Color.FromArgb(a, rippleRgb.R, rippleRgb.G, rippleRgb.B);
            }
        }

        private void OnLightingHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdateLightingGeometry();

        private void UpdateLightingGeometry()
        {
            if (_lightingHost is null || _lightingHost.ActualWidth < 1 || _lightingHost.ActualHeight < 1) return;
            var w = (float)_lightingHost.ActualWidth;
            var h = (float)_lightingHost.ActualHeight;
            var size = new Vector2(w, h);
            var radius = (float)Math.Max(0, _box.CornerRadius.TopLeft);

            if (_lightingClipGeo is not null)
            {
                _lightingClipGeo.Size = size;
                _lightingClipGeo.CornerRadius = new Vector2(radius, radius);
            }
            if (_haloVisual is not null) _haloVisual.Size = size;
            if (_rippleVisual is not null) _rippleVisual.Size = size;
        }

        private Point ClampToLightingHost(Point pt)
        {
            if (_lightingHost is null || _lightingHost.ActualWidth < 1 || _lightingHost.ActualHeight < 1) return pt;
            return new Point(
                Math.Clamp(pt.X, 0, _lightingHost.ActualWidth),
                Math.Clamp(pt.Y, 0, _lightingHost.ActualHeight));
        }

        private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (!_box.IsEnabled) return;
            InitializeVisualLayers();
            _hovered = true;
            _controller.UpdatePointerFlags(hovered: true);

            if (_lightingHost is not null)
            {
                try
                {
                    var pt = ClampToLightingHost(e.GetCurrentPoint(_lightingHost).Position);
                    _lastPointerPos = pt;
                    _hasPointerPos = true;
                    UpdateHaloCenter(pt);
                }
                catch { }
            }

            if (!Motion.IsFullMotion) return;
            AnimateHaloOpacity(1f, MotionProfile.InputHoverDuration);
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_box.IsEnabled || _lightingHost is null || _haloBrush is null) return;
            if (!_hovered)
            {
                _hovered = true;
                _controller.UpdatePointerFlags(hovered: true);
                if (Motion.IsFullMotion) AnimateHaloOpacity(1f, MotionProfile.InputHoverDuration);
            }

            try
            {
                var pt = ClampToLightingHost(e.GetCurrentPoint(_lightingHost).Position);
                _lastPointerPos = pt;
                _hasPointerPos = true;
                // 10.3：真实输入跟随属于输入数据映射，零延迟实时更新中心坐标，禁止新建对象与人为拖尾
                UpdateHaloCenter(pt);
            }
            catch { }
        }

        private void OnPointerExited(object sender, PointerRoutedEventArgs e)
        {
            _hovered = false;
            _controller.UpdatePointerFlags(hovered: false);

            // 10.5：仅收起鼠标悬停光晕；已聚焦状态下绝不错误取消焦点反馈！
            if (!Motion.Enabled || _haloVisual is null) return;
            AnimateHaloOpacity(0f, MotionProfile.InputHoverDuration, exit: true);
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_box.IsEnabled) return;
            InitializeVisualLayers();
            _lastPressedTickMs = Environment.TickCount64;
            if (_lightingHost is not null)
            {
                try
                {
                    var pt = ClampToLightingHost(e.GetCurrentPoint(_lightingHost).Position);
                    _lastPointerPos = pt;
                    _hasPointerPos = true;
                }
                catch { }
            }
        }

        private void OnGotFocus(object sender, RoutedEventArgs e)
        {
            _focused = true;
            _controller.UpdatePointerFlags(focused: true);
            InitializeVisualLayers();

            // 焦点边框快速明确建立高亮（约 100ms）
            AnimateFocusBorder(focused: true);
            AnimateFocusUnderline(focused: true);

            if (!Motion.Enabled) return;

            var clickedRecently = unchecked(Environment.TickCount64 - _lastPressedTickMs) <= 280L;
            var origin = _hasPointerPos && clickedRecently
                ? _lastPointerPos
                : new Point(Math.Max(20, (_lightingHost?.ActualWidth ?? 120) * 0.14), (_lightingHost?.ActualHeight ?? 36) * 0.5);

            if (Motion.IsFullMotion)
            {
                StartClickLightExpansion(origin);
                StartDecorativeCaretJump();
            }
        }

        private void OnLostFocus(object sender, RoutedEventArgs e)
        {
            _focused = false;
            _controller.UpdatePointerFlags(focused: false);
            AnimateFocusBorder(focused: false);
            AnimateFocusUnderline(focused: false);
            CancelDecorativeCaret(immediate: true);
        }

        private void UpdateHaloCenter(Point pt)
        {
            if (_haloBrush is null || double.IsNaN(pt.X) || double.IsNaN(pt.Y)) return;
            _haloBrush.EllipseCenter = new Vector2((float)pt.X, (float)pt.Y);
        }

        private void AnimateHaloOpacity(float targetOpacity, int durationMs, bool exit = false)
        {
            if (_haloVisual is null) return;
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_box.IsLoaded)
            {
                _haloVisual.StopAnimation("Opacity");
                _haloVisual.Opacity = 0f;
                return;
            }
            var gen = _controller.AdvanceGeneration(_hovered ? SemanticMotionPhase.Awareness : SemanticMotionPhase.Settlement, durationMs);
            CompositionVectorHelper.AnimateScalar(
                _haloVisual,
                "Opacity",
                targetOpacity,
                durationMs,
                exit ? MotionProfile.NaturalExitCurve : MotionProfile.EnterCurve);
            ScheduleGenMarkSettled(gen, durationMs);
        }

        private void StartClickLightExpansion(Point origin)
        {
            if (_rippleVisual is null || _rippleBrush is null || _lightingHost is null || !_box.IsLoaded) return;
            var w = Math.Max(40f, (float)_lightingHost.ActualWidth);
            var h = Math.Max(24f, (float)_lightingHost.ActualHeight);
            var targetRadius = Math.Clamp(MathF.Max(w * 0.55f, h * 1.8f), 110f, 420f);

            CancelRipple();
            var gen = ++_rippleGen;
            var controllerGen = _controller.AdvanceGeneration(SemanticMotionPhase.Action, MotionProfile.InputLightExpansionDuration);

            try
            {
                var compositor = _rippleVisual.Compositor;
                _rippleBrush.EllipseCenter = new Vector2((float)origin.X, (float)origin.Y);
                _rippleBrush.EllipseRadius = new Vector2(18f, 18f);
                _rippleVisual.Opacity = 0f;

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _rippleBatch = batch;
                _rippleCompleted = (_, _) =>
                {
                    if (gen == _rippleGen)
                    {
                        CancelRipple();
                        _controller.MarkSettled(controllerGen);
                    }
                };
                batch.Completed += _rippleCompleted;

                var dur = TimeSpan.FromMilliseconds(MotionProfile.InputLightExpansionDuration);
                var enterEase = Motion.Ease(compositor);

                using var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
                radiusAnim.InsertKeyFrame(0f, new Vector2(18f, 18f));
                radiusAnim.InsertKeyFrame(1f, new Vector2(targetRadius, targetRadius), enterEase);
                radiusAnim.Duration = dur;
                radiusAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _rippleBrush.StartAnimation("EllipseRadius", radiusAnim);

                using var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertKeyFrame(0f, 0.15f);
                opAnim.InsertKeyFrame(0.22f, 1.0f, enterEase);
                opAnim.InsertKeyFrame(1.0f, 0.0f, Motion.NaturalExitEase(compositor));
                opAnim.Duration = dur;
                opAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _rippleVisual.StartAnimation("Opacity", opAnim);

                batch.End();
            }
            catch
            {
                CancelRipple();
            }
        }

        private void CancelRipple()
        {
            _rippleGen++;
            var b = _rippleBatch;
            var c = _rippleCompleted;
            _rippleBatch = null;
            _rippleCompleted = null;
            if (b is not null)
            {
                try { if (c is not null) b.Completed -= c; b.Dispose(); }
                catch { }
            }
            if (_rippleVisual is not null)
            {
                try
                {
                    _rippleVisual.StopAnimation("Opacity");
                    _rippleVisual.Opacity = 0f;
                }
                catch { }
            }
        }

        private void AnimateFocusBorder(bool focused)
        {
            if (_staticFocusBorder is null || _focusBorderVisual is null) return;
            if (_underlineEmphasis)
            {
                // 若明确使用底线焦点模式，静默常规全框描边，由 UnderlineBar 承担克制 100ms 焦点唤醒
                _focusBorderVisual.StopAnimation("Opacity");
                _focusBorderVisual.Opacity = 0f;
                return;
            }

            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_box.IsLoaded)
            {
                _focusBorderVisual.StopAnimation("Opacity");
                _focusBorderVisual.Opacity = focused ? 1f : 0f;
                return;
            }

            CompositionVectorHelper.AnimateScalar(
                _focusBorderVisual,
                "Opacity",
                focused ? 1f : 0f,
                MotionProfile.InputFocusBorderDuration,
                focused ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve);
        }

        private void ApplyUnderlineRestingVisual()
        {
            if (_underlineHost is null || _underlineBar is null || _underlineVisual is null) return;
            _underlineHost.Visibility = _underlineEmphasis ? Visibility.Visible : Visibility.Collapsed;
            if (!_underlineEmphasis) return;
            _underlineVisual.StopAnimation("Opacity");
            _underlineVisual.StopAnimation("Scale");
            _underlineVisual.Opacity = _focused ? 1f : 0f;
            _underlineVisual.Scale = _focused ? Vector3.One : new Vector3(0f, 0.35f, 1f);
        }

        private void AnimateFocusUnderline(bool focused)
        {
            if (!_underlineEmphasis || _underlineHost is null || _underlineBar is null || _underlineVisual is null) return;
            _underlineHost.Visibility = Visibility.Visible;
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_box.IsLoaded || _underlineBar.ActualWidth < 1)
            {
                ApplyUnderlineRestingVisual();
                return;
            }

            var w = (float)_underlineBar.ActualWidth;
            var h = (float)Math.Max(1.0, _underlineBar.ActualHeight);
            var durationMs = focused ? MotionProfile.InputHoverDuration : MotionProfile.InputFocusBorderDuration;
            var dur = TimeSpan.FromMilliseconds(durationMs);
            var compositor = _underlineVisual.Compositor;

            _underlineVisual.CenterPoint = new Vector3(0f, h, 0f);
            if (focused)
            {
                _underlineVisual.Opacity = 0.28f;
                _underlineVisual.Scale = new Vector3(0f, 0.35f, 1f);

                using var sx = compositor.CreateScalarKeyFrameAnimation();
                sx.InsertKeyFrame(0f, 0f);
                sx.InsertKeyFrame(1f, 1f, Motion.Ease(compositor));
                sx.Duration = dur;
                sx.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _underlineVisual.StartAnimation("Scale.X", sx);

                using var sy = compositor.CreateScalarKeyFrameAnimation();
                sy.InsertKeyFrame(0f, 0.35f);
                sy.InsertKeyFrame(0.42f, 1.45f, Motion.Ease(compositor));
                sy.InsertKeyFrame(1f, 1f, Motion.NaturalExitEase(compositor));
                sy.Duration = dur;
                sy.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _underlineVisual.StartAnimation("Scale.Y", sy);

                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0.28f);
                op.InsertKeyFrame(0.30f, 1f, Motion.Ease(compositor));
                op.InsertKeyFrame(1f, 1f);
                op.Duration = dur;
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _underlineVisual.StartAnimation("Opacity", op);
            }
            else
            {
                CompositionVectorHelper.AnimateScalar(_underlineVisual, "Opacity", 0f, durationMs, MotionProfile.NaturalExitCurve);
                CompositionVectorHelper.AnimateScalar(_underlineVisual, "Scale.Y", 0.35f, durationMs, MotionProfile.NaturalExitCurve);
            }
        }

        private void StartDecorativeCaretJump()
        {
            if (_overlayCanvas is null || _decorativeCaret is null || _caretVisual is null || !_box.IsLoaded) return;
            if (!TryResolveReliableCaretRect(out var caretRect))
            {
                // 10.4：无法可靠映射真实插入点时降级为局部焦点提示，绝不在错误位置画假光标
                return;
            }

            CancelDecorativeCaret(immediate: false);
            var gen = ++_caretGen;
            var controllerGen = _controller.AdvanceGeneration(SemanticMotionPhase.Action, MotionProfile.InputDecorativeCaretDuration);

            try
            {
                Canvas.SetLeft(_decorativeCaret, caretRect.X);
                Canvas.SetTop(_decorativeCaret, caretRect.Y);
                _decorativeCaret.Height = Math.Clamp(caretRect.Height, 14, 24);
                _decorativeCaret.Visibility = Visibility.Visible;

                var compositor = _caretVisual.Compositor;
                _caretVisual.Properties.InsertVector3("Translation", new Vector3(0f, MotionProfile.InputCaretJumpOffsetDip, 0f));
                _caretVisual.Opacity = 0f;

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _caretBatch = batch;
                _caretCompleted = (_, _) =>
                {
                    if (gen == _caretGen)
                    {
                        CancelDecorativeCaret(immediate: true);
                        _controller.MarkSettled(controllerGen);
                    }
                };
                batch.Completed += _caretCompleted;

                var totalDur = TimeSpan.FromMilliseconds(MotionProfile.InputDecorativeCaretDuration);
                var ease = Motion.Ease(compositor);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0f, new Vector3(0f, MotionProfile.InputCaretJumpOffsetDip, 0f));
                tr.InsertKeyFrame(0.65f, Vector3.Zero, ease);
                tr.InsertKeyFrame(1.0f, Vector3.Zero);
                tr.Duration = totalDur;
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _caretVisual.StartAnimation("Translation", tr);

                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0.1f);
                op.InsertKeyFrame(0.32f, 0.92f, ease);
                op.InsertKeyFrame(0.62f, 0.85f);
                op.InsertKeyFrame(1.0f, 0f, Motion.NaturalExitEase(compositor));
                op.Duration = totalDur;
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _caretVisual.StartAnimation("Opacity", op);

                batch.End();
            }
            catch
            {
                CancelDecorativeCaret(immediate: true);
            }
        }

        private bool TryResolveReliableCaretRect(out Rect rect)
        {
            rect = Rect.Empty;
            if (_box.ActualWidth < 12 || _box.ActualHeight < 12)
            {
                _lastCaretDebug = "small-box";
                return false;
            }
            try
            {
                var textLen = _box.Text?.Length ?? 0;
                var idx = Math.Clamp(_box.SelectionStart, 0, textLen);
                Rect raw = Rect.Empty;
                bool hasRaw = false;

                if (textLen > 0)
                {
                    // WinUI 3 TextBox.GetRectFromCharacterIndex 索引上限为 textLen - 1；末位需用 trailingEdge: true
                    var safeIdx = Math.Clamp(idx, 0, textLen - 1);
                    var trailing = idx >= textLen;
                    raw = _box.GetRectFromCharacterIndex(safeIdx, trailingEdge: trailing);
                    hasRaw = !raw.IsEmpty && raw.Height > 0;
                }
                else
                {
                    try
                    {
                        raw = _box.GetRectFromCharacterIndex(0, trailingEdge: false);
                        hasRaw = !raw.IsEmpty && raw.Height > 0;
                    }
                    catch
                    {
                        hasRaw = false;
                    }
                }

                Point pt;
                double lineBoxTop;
                double lineBoxH;
                if (FindDescendantByName(_box, "ContentElement") is ScrollViewer sv && _overlayCanvas is not null && sv.IsLoaded)
                {
                    var svOffset = sv.TransformToVisual(_overlayCanvas).TransformPoint(new Point(0, 0));
                    var innerHost = sv.Content as UIElement ?? (VisualTreeHelper.GetChildrenCount(sv) > 0 ? VisualTreeHelper.GetChild(sv, 0) as UIElement : null);
                    var innerOffset = innerHost is not null
                        ? innerHost.TransformToVisual(_overlayCanvas).TransformPoint(new Point(0, 0))
                        : new Point(svOffset.X + _box.Padding.Left, svOffset.Y + _box.Padding.Top);
                    // 若 innerOffset 与 svOffset 相同，说明 Padding 未体现在子层偏移上，叠加 Box Padding
                    var baseX = Math.Abs(innerOffset.X - svOffset.X) < 0.5 ? svOffset.X + _box.Padding.Left : innerOffset.X;
                    var baseY = Math.Abs(innerOffset.Y - svOffset.Y) < 0.5 ? svOffset.Y + _box.Padding.Top : innerOffset.Y;

                    if (!hasRaw)
                    {
                        if (textLen == 0 && _box.HorizontalContentAlignment is HorizontalAlignment.Left or HorizontalAlignment.Stretch)
                        {
                            pt = new Point(baseX, baseY);
                            lineBoxTop = baseY;
                            lineBoxH = Math.Max(18.0, sv.ActualHeight - _box.Padding.Top - _box.Padding.Bottom);
                        }
                        else
                        {
                            _lastCaretDebug = "empty-raw-fallback-skipped";
                            return false;
                        }
                    }
                    else
                    {
                        // GetRectFromCharacterIndex 在非空文本下返回相对文本绘制视口的 X/Y
                        pt = new Point(raw.X + baseX, raw.Y + baseY);
                        lineBoxTop = pt.Y;
                        lineBoxH = raw.Height;
                    }
                }
                else
                {
                    _lastCaretDebug = "no-content-element";
                    return false;
                }

                if (double.IsNaN(pt.X) || double.IsNaN(pt.Y) || double.IsInfinity(pt.X) || double.IsInfinity(pt.Y))
                {
                    _lastCaretDebug = "nan-pt";
                    return false;
                }

                // 贴合原生插入线高度（约 FontSize * 1.38），并居中对齐文本行框，避免装饰光标过长突兀
                var h = Math.Clamp(_box.FontSize * 1.38, 16.0, 22.0);
                var centerY = lineBoxTop + (lineBoxH > 6 ? lineBoxH * 0.5 : h * 0.5) - h * 0.5;
                var maxRight = _box.ActualWidth - 34.0;
                pt.Y = Math.Clamp(centerY, 4.0, Math.Max(4.0, _box.ActualHeight - h - 4.0));
                if (pt.X < 4 || pt.X > maxRight)
                {
                    _lastCaretDebug = $"oob(x={pt.X:F1},y={pt.Y:F1},rawX={raw.X:F1},rawY={raw.Y:F1},h={raw.Height:F1},w={_box.ActualWidth:F0})";
                    return false;
                }

                rect = new Rect(pt.X, pt.Y, 2.0, h);
                _lastCaretDebug = $"ok(x={pt.X:F1},y={pt.Y:F1},h={h:F1},raw={raw.X:F1},{raw.Y:F1})";
                return true;
            }
            catch (Exception ex)
            {
                _lastCaretDebug = "ex:" + ex.GetType().Name;
                return false;
            }
        }

        private void CancelDecorativeCaret(bool immediate)
        {
            _caretGen++;
            var b = _caretBatch;
            var c = _caretCompleted;
            _caretBatch = null;
            _caretCompleted = null;
            if (b is not null)
            {
                try { if (c is not null) b.Completed -= c; b.Dispose(); }
                catch { }
            }
            if (_decorativeCaret is not null)
            {
                try
                {
                    if (_caretVisual is not null)
                    {
                        _caretVisual.StopAnimation("Opacity");
                        _caretVisual.StopAnimation("Translation");
                        _caretVisual.Opacity = 0f;
                        _caretVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                    }
                    if (immediate) _decorativeCaret.Visibility = Visibility.Collapsed;
                }
                catch { }
            }
        }

        public void PulseExternalArrival()
        {
            InitializeVisualLayers();
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_box.IsLoaded) return;
            var center = new Point((_lightingHost?.ActualWidth ?? _box.ActualWidth) * 0.35, (_lightingHost?.ActualHeight ?? _box.ActualHeight) * 0.5);
            if (Motion.IsFullMotion)
            {
                StartClickLightExpansion(center);
            }
            if (_underlineEmphasis && !_focused)
            {
                AnimateFocusUnderline(focused: true);
                _box.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!_focused) AnimateFocusUnderline(focused: false);
                });
            }
        }

        private void ScheduleGenMarkSettled(long gen, int delayMs)
        {
            if (_box.DispatcherQueue is not { } dq) return;
            _ = MarkAfterDelayAsync(dq, gen, delayMs);
        }

        private async Task MarkAfterDelayAsync(Microsoft.UI.Dispatching.DispatcherQueue dq, long gen, int delayMs)
        {
            try
            {
                await Task.Delay(delayMs + 20);
                dq.TryEnqueue(() => _controller.MarkSettled(gen));
            }
            catch { }
        }

        private void SettleImmediate()
        {
            CancelRipple();
            CancelDecorativeCaret(immediate: true);
            if (_haloVisual is not null)
            {
                try
                {
                    _haloVisual.StopAnimation("Opacity");
                    _haloVisual.Opacity = 0f;
                }
                catch { }
            }
            if (_focusBorderVisual is not null)
            {
                try
                {
                    _focusBorderVisual.StopAnimation("Opacity");
                    _focusBorderVisual.Opacity = (!_underlineEmphasis && _focused) ? 1f : 0f;
                }
                catch { }
            }
            ApplyUnderlineRestingVisual();
        }

        private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
        {
            if (root is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal)) return fe;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                if (FindDescendantByName(VisualTreeHelper.GetChild(root, i), name) is { } nested) return nested;
            }
            return null;
        }

#if PERFORMANCE_PROBE
        internal bool ProbeSetHover(bool entered, Point point)
        {
            InitializeVisualLayers();
            _hovered = entered;
            _controller.UpdatePointerFlags(hovered: entered);
            if (entered)
            {
                var pt = ClampToLightingHost(point);
                _lastPointerPos = pt;
                _hasPointerPos = true;
                UpdateHaloCenter(pt);
                if (Motion.IsFullMotion) AnimateHaloOpacity(1f, MotionProfile.InputHoverDuration);
            }
            else
            {
                AnimateHaloOpacity(0f, MotionProfile.InputHoverDuration, exit: true);
            }
            return _haloVisual is not null;
        }

        internal bool ProbeTriggerFocusClick(Point point)
        {
            InitializeVisualLayers();
            _lastPointerPos = ClampToLightingHost(point);
            _hasPointerPos = true;
            _lastPressedTickMs = Environment.TickCount64;
            _focused = true;
            AnimateFocusBorder(true);
            AnimateFocusUnderline(true);
            if (Motion.IsFullMotion)
            {
                StartClickLightExpansion(_lastPointerPos);
                StartDecorativeCaretJump();
            }
            return _rippleVisual is not null;
        }

        internal void ProbeSetFocusState(bool focused)
        {
            InitializeVisualLayers();
            _focused = focused;
            if (!focused)
            {
                CancelRipple();
                CancelDecorativeCaret(immediate: true);
            }
            SettleImmediate();
        }

        internal (bool HasHalo, bool HaloVisible, float HaloOpacity, bool RippleAnimating, bool CaretAnimating, bool UnderlineVisible, string LastCaretInfo) ProbeInspect()
        {
            return (
                _haloVisual is not null,
                _haloVisual is { Opacity: > 0.01f },
                _haloVisual?.Opacity ?? 0f,
                _rippleBatch is not null,
                _caretBatch is not null,
                _underlineBar is not null && (_underlineVisual?.Opacity ?? 0f) > 0.1f,
                _lastCaretDebug
            );
        }
#endif
    }
}
