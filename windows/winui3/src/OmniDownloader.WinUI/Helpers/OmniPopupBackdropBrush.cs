using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WinUICompositionTarget = Microsoft.UI.Xaml.Media.CompositionTarget;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 下拉面板与弹出菜单专用合成画刷：
/// 1) 在开启透明、亚克力/液态玻璃及动效时，使用 Compositor.CreateBackdropBrush()（仅应用内局部采样，绝不截屏或读桌面）
///    配合 Win2D GaussianBlurEffect + SourceOver 半透明色罩实现可感知的真实局部高斯模糊；
/// 2) 在纯色、无障碍高对比度、系统关闭透明或动效关闭时自动切换为清晰稳定的 CompositionColorBrush 纯色面；
/// 3) 任何异常均兜底回退纯色，绝不导致浮层透明消失。
/// </summary>
internal sealed class OmniPopupBackdropBrush : XamlCompositionBrushBase
{
    private readonly Color? _underlay;
    private bool _useBlur;
    private float _blurRadiusDip;
    private Color _tintColor;
    private Color _solidColor;
    private bool _connected;
    private CompositionBackdropBrush? _backdropBrush;
    private CompositionBrush? _activeCompositionBrush;

    public OmniPopupBackdropBrush(bool useBlur, float blurRadiusDip, Color tintColor, Color solidColor, Color? underlay = null)
    {
        _underlay = underlay;
        _useBlur = useBlur;
        _blurRadiusDip = blurRadiusDip;
        _tintColor = tintColor;
        _solidColor = solidColor;
        FallbackColor = solidColor;
    }

    internal bool UseLocalBlur => _useBlur;
    internal float BlurRadiusDip => _blurRadiusDip;
    internal Color TintColor => _tintColor;
    internal Color SolidColor => _solidColor;
    internal bool HasActiveEffectBrush => _activeCompositionBrush is CompositionEffectBrush;
    internal string? LastBuildError { get; private set; }

    internal void Update(bool useBlur, float blurRadiusDip, Color tintColor, Color solidColor, bool animate)
    {
        var modeChanged = _useBlur != useBlur;
        _useBlur = useBlur;
        _blurRadiusDip = blurRadiusDip;
        _tintColor = tintColor;
        _solidColor = solidColor;
        FallbackColor = solidColor;

        if (!_connected)
        {
            return;
        }

        if (modeChanged || _activeCompositionBrush is null)
        {
            RebuildCompositionBrush();
            return;
        }

        try
        {
            if (_useBlur && _activeCompositionBrush is CompositionEffectBrush effectBrush)
            {
                effectBrush.Properties.InsertScalar("Blur.BlurAmount", Math.Max(0.1f, _blurRadiusDip));
                if (animate)
                {
                    AnimateCompositionColor(effectBrush.Compositor, effectBrush, "Tint.Color", _tintColor);
                }
                else
                {
                    effectBrush.Properties.StopAnimation("Tint.Color");
                    effectBrush.Properties.InsertColor("Tint.Color", _tintColor);
                }
                return;
            }

            if (!_useBlur && _activeCompositionBrush is CompositionColorBrush colorBrush)
            {
                if (animate)
                {
                    AnimateCompositionColor(colorBrush.Compositor, colorBrush, "Color", _solidColor);
                }
                else
                {
                    colorBrush.StopAnimation("Color");
                    colorBrush.Color = _solidColor;
                }
                return;
            }

            RebuildCompositionBrush();
        }
        catch
        {
            RebuildCompositionBrush();
        }
    }

    protected override void OnConnected()
    {
        _connected = true;
        RebuildCompositionBrush();
    }

    protected override void OnDisconnected()
    {
        _connected = false;
        ReleaseCompositionResources();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Compositor, CompositionEffectFactory> MenuFactories = new();

    private static CompositionEffectFactory CreateFactory(Compositor compositor, bool menu)
    {
        using var blur = new GaussianBlurEffect
        {
            Name = "Blur",
            BlurAmount = 1f,
            BorderMode = EffectBorderMode.Hard,
            Optimization = EffectOptimization.Balanced,
            Source = new CompositionEffectSourceParameter("Backdrop")
        };
        using var tint = new ColorSourceEffect
        {
            Name = "Tint",
            Color = Microsoft.UI.Colors.Transparent
        };
        using var composite = new CompositeEffect
        {
            Mode = CanvasComposite.SourceOver
        };
        // The app's content layer has transparent pixels over the system backdrop.
        // If the blurred result keeps that alpha, Windows draws the original sharp
        // text through it a second time. Fill only the missing pixels under the blur.
        using var underlay = menu ? new ColorSourceEffect { Name = "Base", Color = Microsoft.UI.Colors.Black } : null;
        if (underlay is not null) composite.Sources.Add(underlay);
        composite.Sources.Add(blur);
        composite.Sources.Add(tint);

        return compositor.CreateEffectFactory(composite, menu
            ? new[] { "Blur.BlurAmount", "Tint.Color", "Base.Color" }
            : new[] { "Blur.BlurAmount", "Tint.Color" });
    }

    private void RebuildCompositionBrush()
    {
        ReleaseCompositionResources();

        Compositor compositor;
        try
        {
            compositor = WinUICompositionTarget.GetCompositorForCurrentThread();
        }
        catch
        {
            return;
        }

        if (_useBlur && _blurRadiusDip > 0.5f)
        {
            try
            {
                var backdrop = compositor.CreateBackdropBrush();
                // Only the immutable graph is shared. Each popup has its own source and colors.
                using var transient = _underlay is null ? CreateFactory(compositor, false) : null;
                var factory = transient ?? MenuFactories.GetValue(compositor, static c => CreateFactory(c, true));
                var effectBrush = factory.CreateBrush();
                if (_underlay is Color color) effectBrush.Properties.InsertColor("Base.Color", color);
                effectBrush.Properties.InsertScalar("Blur.BlurAmount", Math.Max(0.5f, _blurRadiusDip));
                effectBrush.Properties.InsertColor("Tint.Color", _tintColor);
                effectBrush.SetSourceParameter("Backdrop", backdrop);

                _backdropBrush = backdrop;
                _activeCompositionBrush = effectBrush;
                LastBuildError = null;
                CompositionBrush = effectBrush;
                return;
            }
            catch (Exception ex)
            {
                LastBuildError = ex.ToString();
                WindowMaterialTrace.Mark(IntPtr.Zero, "popup-blur-fallback", ex.Message);
            }
        }

        try
        {
            var colorBrush = compositor.CreateColorBrush(_solidColor);
            _activeCompositionBrush = colorBrush;
            CompositionBrush = colorBrush;
        }
        catch
        {
            CompositionBrush = null;
        }
    }

    private void ReleaseCompositionResources()
    {
        try { CompositionBrush = null; } catch { }
        try { _activeCompositionBrush?.Dispose(); } catch { }
        try { _backdropBrush?.Dispose(); } catch { }
        _activeCompositionBrush = null;
        _backdropBrush = null;
    }

    private static void AnimateCompositionColor(Compositor compositor, CompositionObject target, string propertyName, Color toColor)
    {
        using var anim = compositor.CreateColorKeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, toColor);
        anim.Duration = TimeSpan.FromMilliseconds(160);
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyName, anim);
    }
}
