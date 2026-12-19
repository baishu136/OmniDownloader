using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 语义动画参与方统一契约：纳入 Motion 全局活跃追踪与窗口隐藏/停用立即归位链，
/// 确保全客户端零孤儿动画且统一由 Motion.ActiveAnimationCount 观测。
/// </summary>
internal interface ILivingMotionParticipant
{
    bool IsAnimating { get; }
    void SettleImmediate();
}

/// <summary>
/// 控制单个交互语义行为的阶段状态、请求版本号（Latest Request Wins）与生命周期清场。
/// </summary>
internal sealed class SemanticMotionController : ILivingMotionParticipant
{
    private readonly FrameworkElement _owner;
    private readonly Action _settleAction;
    private long _generation;
    private long _animatingUntilTickMs;
    private bool _isAttached;
    private bool _isSettling;

    public SemanticMotionPhase Phase { get; private set; } = SemanticMotionPhase.Resting;
    public long Generation => Volatile.Read(ref _generation);
    public bool IsHovered { get; private set; }
    public bool IsFocused { get; private set; }
    public bool IsPressed { get; private set; }

    public bool IsAnimating => Volatile.Read(ref _animatingUntilTickMs) > Environment.TickCount64;

    public SemanticMotionController(FrameworkElement owner, Action settleAction)
    {
        _owner = owner;
        _settleAction = settleAction;
    }

    public void Attach()
    {
        if (_isAttached) return;
        _isAttached = true;
        _owner.Unloaded += OnUnloaded;
        if (_owner is Control ctrl)
        {
            ctrl.IsEnabledChanged += OnEnabledChanged;
        }
    }

    public void Detach()
    {
        if (!_isAttached) return;
        _isAttached = false;
        _owner.Unloaded -= OnUnloaded;
        if (_owner is Control ctrl)
        {
            ctrl.IsEnabledChanged -= OnEnabledChanged;
        }
        SettleImmediate();
    }

    public long AdvanceGeneration(SemanticMotionPhase phase, int expectedDurationMs = 0)
    {
        Phase = phase;
        var next = Interlocked.Increment(ref _generation);
        if (expectedDurationMs > 0)
        {
            Volatile.Write(ref _animatingUntilTickMs, Environment.TickCount64 + expectedDurationMs + 16L);
            Motion.RegisterLivingParticipant(this);
        }
        else
        {
            Volatile.Write(ref _animatingUntilTickMs, 0);
        }
        return next;
    }

    public void MarkSettled(long generation)
    {
        if (generation != Volatile.Read(ref _generation)) return;
        Volatile.Write(ref _animatingUntilTickMs, 0);
        if (Phase == SemanticMotionPhase.Action || Phase == SemanticMotionPhase.Coordination)
        {
            Phase = IsHovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Resting;
        }
    }

    public void UpdatePointerFlags(bool? hovered = null, bool? focused = null, bool? pressed = null)
    {
        if (hovered.HasValue) IsHovered = hovered.Value;
        if (focused.HasValue) IsFocused = focused.Value;
        if (pressed.HasValue) IsPressed = pressed.Value;
    }

    public void SettleImmediate()
    {
        if (_isSettling) return;
        _isSettling = true;
        try
        {
            Interlocked.Increment(ref _generation);
            Volatile.Write(ref _animatingUntilTickMs, 0);
            Phase = SemanticMotionPhase.Resting;
            _settleAction();
        }
        catch { }
        finally
        {
            _isSettling = false;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        IsHovered = false;
        IsPressed = false;
        IsFocused = false;
        SettleImmediate();
    }

    private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
        {
            IsHovered = false;
            IsPressed = false;
            SettleImmediate();
        }
    }
}

/// <summary>
/// 矢量结构图标辅助器：统一构建并管理基于 Compositor 的轻量多部件矢量结构，
/// 自动同步主题文字色与强调色，严格保证线条宽度一致且按需运行、零永久开销。
/// </summary>
internal static class CompositionVectorHelper
{
    public static CompositionColorBrush CreateThemeBoundBrush(
        Compositor compositor,
        FrameworkElement scopeElement,
        string brushResourceKey = "TextFillColorPrimaryBrush",
        Color? fallbackLight = null,
        Color? fallbackDark = null)
    {
        var color = ResolveThemeColor(scopeElement, brushResourceKey, fallbackLight, fallbackDark);
        return compositor.CreateColorBrush(color);
    }

    public static Color ResolveThemeColor(
        FrameworkElement scopeElement,
        string brushResourceKey,
        Color? fallbackLight = null,
        Color? fallbackDark = null)
    {
        if (WindowMaterialPalette.ResolveThemeBrush(scopeElement, brushResourceKey) is SolidColorBrush scb)
        {
            return scb.Color;
        }
        var isDark = scopeElement.ActualTheme == ElementTheme.Dark;
        if (isDark) return fallbackDark ?? Color.FromArgb(255, 242, 242, 242);
        return fallbackLight ?? Color.FromArgb(255, 23, 25, 28);
    }

    public static CompositionSpriteShape CreateStrokePathShape(
        Compositor compositor,
        Microsoft.Graphics.Canvas.Geometry.CanvasGeometry canvasGeometry,
        CompositionBrush strokeBrush,
        float strokeThickness = 1.5f)
    {
        var path = new CompositionPath(canvasGeometry);
        var geo = compositor.CreatePathGeometry(path);
        var shape = compositor.CreateSpriteShape(geo);
        shape.StrokeBrush = strokeBrush;
        shape.StrokeThickness = strokeThickness;
        shape.StrokeStartCap = CompositionStrokeCap.Round;
        shape.StrokeEndCap = CompositionStrokeCap.Round;
        shape.StrokeLineJoin = CompositionStrokeLineJoin.Round;
        return shape;
    }

    public readonly record struct Vector3KeyframeStep(Vector3 Value, int DurationMs, MotionBezier Curve);

    public static void AnimateScalar(
        CompositionObject target,
        string propertyPath,
        float to,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        var compositor = target.Compositor;
        using var anim = compositor.CreateScalarKeyFrameAnimation();
        using var ease = Motion.CreateBezierEase(compositor, curve);
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, to, ease);
        anim.Duration = TimeSpan.FromMilliseconds(MotionProfile.SemanticBounded(durationMs));
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyPath, anim);
    }

    public static void AnimateVector2(
        CompositionObject target,
        string propertyPath,
        Vector2 to,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        var compositor = target.Compositor;
        using var anim = compositor.CreateVector2KeyFrameAnimation();
        using var ease = Motion.CreateBezierEase(compositor, curve);
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, to, ease);
        anim.Duration = TimeSpan.FromMilliseconds(MotionProfile.SemanticBounded(durationMs));
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyPath, anim);
    }

    public static void AnimateVector3(
        CompositionObject target,
        string propertyPath,
        Vector3 to,
        int durationMs,
        MotionBezier curve,
        int delayMs = 0)
    {
        var compositor = target.Compositor;
        using var anim = compositor.CreateVector3KeyFrameAnimation();
        using var ease = Motion.CreateBezierEase(compositor, curve);
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, to, ease);
        anim.Duration = TimeSpan.FromMilliseconds(MotionProfile.SemanticBounded(durationMs));
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyPath, anim);
    }

    /// <summary>单动画两段脉冲：先冲刺到峰值再回落稳态，彻底避免同属性双 StartAnimation 互相覆盖。</summary>
    public static void AnimateVector3Pulse(
        CompositionObject target,
        string propertyPath,
        Vector3 peak,
        Vector3 rest,
        int toPeakMs,
        int toRestMs,
        MotionBezier toPeakCurve,
        MotionBezier toRestCurve,
        int delayMs = 0)
        => AnimateVector3Pulse(
            target,
            propertyPath,
            delayMs,
            new Vector3KeyframeStep(peak, toPeakMs, toPeakCurve),
            new Vector3KeyframeStep(rest, toRestMs, toRestCurve));

    /// <summary>单动画多段关键帧扫描脉冲，支持两段回弹及多段扫描序列。</summary>
    public static void AnimateVector3Pulse(
        CompositionObject target,
        string propertyPath,
        int delayMs,
        params Vector3KeyframeStep[] steps)
    {
        if (steps is null || steps.Length == 0) return;
        var totalMs = 0;
        for (int i = 0; i < steps.Length; i++)
        {
            totalMs += Math.Max(1, steps[i].DurationMs);
        }

        var compositor = target.Compositor;
        using var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");

        var elapsedMs = 0;
        for (int i = 0; i < steps.Length; i++)
        {
            elapsedMs += Math.Max(1, steps[i].DurationMs);
            var progress = i == steps.Length - 1
                ? 1f
                : Math.Clamp(elapsedMs / (float)totalMs, 0.01f, 0.99f);
            using var ease = Motion.CreateBezierEase(compositor, steps[i].Curve);
            anim.InsertKeyFrame(progress, steps[i].Value, ease);
        }

        anim.Duration = TimeSpan.FromMilliseconds(MotionProfile.SemanticBounded(totalMs));
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyPath, anim);
    }
}

/// <summary>
/// WinUI Composition 扩展安全保护：防止对尚未创建 "Translation" 扩展属性的 Visual 调用 StopAnimation 抛出 0x80070057 导致 DispatcherQueue 快速失败崩溃。
/// </summary>
internal static class CompositionObjectSafetyExtensions
{
    public static void SafeStopAnimation(this CompositionObject? target, string propertyName)
    {
        if (target is null) return;
        try
        {
            if (propertyName.StartsWith("Translation", StringComparison.Ordinal) &&
                target.Properties.TryGetVector3("Translation", out _) != CompositionGetValueStatus.Succeeded)
            {
                return;
            }
            target.StopAnimation(propertyName);
        }
        catch
        {
        }
    }
}
