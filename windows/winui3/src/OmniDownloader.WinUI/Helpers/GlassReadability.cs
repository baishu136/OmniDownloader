using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// Shared secondary ink and existing tag surfaces on custom glass. Small accent
// labels also get the user-authorized contrast correction in Default/Solid.
// No text backplates, new visual layers or traversal during animation frames.
internal static class GlassReadability
{
    private sealed record Original(Color Color) { public bool Writable { get; set; } = true; }
    private static readonly ConditionalWeakTable<SolidColorBrush, Original> Originals = new();
    private static readonly ConditionalWeakTable<FrameworkElement, HashSet<(ElementTheme, bool)>> Scanned = new();
    // Keep the few shared palette brush proxies alive while their native XAML
    // resources live. A collected WinRT proxy would lose its original color.
    private static readonly List<SolidColorBrush> Brushes = new();
    private static readonly ConditionalWeakTable<Border, TagSurface> Tags = new();
    private static readonly List<WeakReference<TagSurface>> TrackedTags = new();
    private static readonly SolidColorBrush DarkTag = new(Microsoft.UI.Colors.Transparent);
    private static readonly SolidColorBrush LightTag = new(Microsoft.UI.Colors.Transparent);
    private static readonly ConditionalWeakTable<TextBlock, SmallInk> Labels = new();
    private static readonly List<WeakReference<SmallInk>> TrackedLabels = new();
    private static readonly ConditionalWeakTable<ItemsRepeater, object> Repeaters = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> LabelControls = new();
    private static readonly ConditionalWeakTable<HyperlinkButton, LinkInk> Links = new();
    private static readonly List<WeakReference<LinkInk>> TrackedLinks = new();
    private static bool _enabled;
#if PERFORMANCE_PROBE
    internal static long DiagnosticScanNodes { get; private set; }
    internal static long DiagnosticInkRefreshes { get; private set; }
    internal static long DiagnosticInkRecomputations { get; private set; }
#endif

    public static void Apply(FrameworkElement root, EffectiveBackdropKind kind, bool animate)
    {
        var enabled = kind is EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.Aero;
        if (_enabled && !enabled)
            foreach (var brush in Brushes)
                if (Originals.TryGetValue(brush, out var original))
                    Paint(brush, original, original.Color, false);
        _enabled = enabled;
        TrackedTags.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in TrackedTags) if (weak.TryGetTarget(out var tag)) tag.Refresh(animate);
        if (!enabled)
        {
            Motion.AnimateColor(DarkTag, Microsoft.UI.Colors.Transparent, false);
            Motion.AnimateColor(LightTag, Microsoft.UI.Colors.Transparent, false);
        }
        if (enabled)
        {
            foreach (var brush in Brushes)
                if (Originals.TryGetValue(brush, out var original))
                    Paint(brush, original, StrongInk(original.Color), animate);
        }
        TrackedLabels.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in TrackedLabels) if (weak.TryGetTarget(out var label)) label.Refresh();
        TrackedLinks.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in TrackedLinks) if (weak.TryGetTarget(out var link)) link.Refresh();
        Refresh(root, animate);
    }

    public static void PageLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement root)
            root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Refresh(root, false));
    }

    public static void Refresh(DependencyObject root, bool animate = false)
    {
        if (root is FrameworkElement { IsLoaded: true } element && !Scanned.GetValue(element, _ => new()).Add((element.ActualTheme, _enabled))) return;
        Scan(root, animate);
    }

    private static Color StrongInk(Color original) => original.R == 0 ? Color.FromArgb(197, 0, 0, 0) : Color.FromArgb(250, 255, 255, 255);

    private static void Paint(SolidColorBrush brush, Original original, Color color, bool animate)
    {
        if (!original.Writable) return;
        try { Motion.AnimateColor(brush, color, animate, MotionProfile.Backdrop - 80); }
        catch { original.Writable = false; } // A sealed native brush must keep its existing rendering.
    }

    private static void Scan(DependencyObject root, bool animate, bool labelContext = false)
    {
#if PERFORMANCE_PROBE
        DiagnosticScanNodes++;
#endif
        if (root is HyperlinkButton link && (Links.TryGetValue(link, out _) || link.ReadLocalValue(Control.ForegroundProperty) == DependencyProperty.UnsetValue))
            Links.GetValue(link, button => new LinkInk(button)).Refresh();
        if (root is ItemsRepeater repeater && !Repeaters.TryGetValue(repeater, out _))
        {
            Repeaters.Add(repeater, new object());
            repeater.ElementPrepared += (_, args) => Scan(args.Element, false);
        }
        if (root is ButtonBase || root is HyperlinkButton)
        {
            labelContext = true;
            if (root is FrameworkElement control && !LabelControls.TryGetValue(control, out _))
            {
                LabelControls.Add(control, new object());
                // A collapsed section may realize a button's native text template
                // only when it first acquires layout bounds.
                control.SizeChanged += (_, _) => Scan(control, false);
            }
        }
        if (root is Border border && ReferenceEquals(border.Style, Application.Current.Resources["OmniTagBorderStyle"])
            && (Tags.TryGetValue(border, out _) || border.ReadLocalValue(Border.BackgroundProperty) == DependencyProperty.UnsetValue))
        {
            Tags.GetValue(border, b => new TagSurface(b)).Refresh(animate);
            labelContext = true;
        }
        if (root is TextBlock small && labelContext && small.FontSize <= 14) Labels.GetValue(small, text => new SmallInk(text)).Refresh();
        if (_enabled && root is TextBlock { Foreground: SolidColorBrush brush })
        {
            var color = Originals.TryGetValue(brush, out var known) ? known.Color : brush.Color;
            var lightInk = color == Color.FromArgb(158, 0, 0, 0);
            var darkInk = color == Color.FromArgb(197, 255, 255, 255);
            if (lightInk || darkInk)
            {
                if (known is null)
                {
                    known = new Original(color); Originals.Add(brush, known);
                    Brushes.Add(brush);
                }
                Paint(brush, known!, StrongInk(color), animate);
            }
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) Scan(VisualTreeHelper.GetChild(root, i), animate, labelContext);
    }

    private sealed class LinkInk
    {
        private readonly HyperlinkButton _button;
        private readonly SolidColorBrush _ink = new();
        private bool _applied;
        public LinkInk(HyperlinkButton button)
        {
            _button = button; TrackedLinks.Add(new(this));
            button.ActualThemeChanged += (_, _) => Refresh();
            button.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) => Refresh());
        }
        public void Refresh()
        {
            if (_applied) { _button.ClearValue(Control.ForegroundProperty); _applied = false; }
            if (_button.ActualTheme != ElementTheme.Light || !_button.IsEnabled || _button.Foreground is not SolidColorBrush original) return;
            var color = original.Color;
            if (color.A < 240 || color.R * .2126 + color.G * .7152 + color.B * .0722 < 135) return;
            _ink.Color = Color.FromArgb(color.A, (byte)(color.R * .4), (byte)(color.G * .4), (byte)(color.B * .4));
            _button.Foreground = _ink; _applied = true;
        }
    }

    private sealed class SmallInk
    {
        private readonly TextBlock _text;
        private readonly SolidColorBrush _ink = new();
        private readonly TextHighlighter _range = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        private int _length;
        private bool _hasInput;
        private ElementTheme _theme;
        private Color? _source;
        private string? _value;
        public SmallInk(TextBlock text)
        {
            _text = text; _range.Foreground = _ink;
            text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Refresh());
            text.RegisterPropertyChangedCallback(TextBlock.ForegroundProperty, (_, _) => Refresh());
            text.ActualThemeChanged += (_, _) => Refresh();
            if (TrackedLabels.Count % 128 == 0) TrackedLabels.RemoveAll(w => !w.TryGetTarget(out _));
            TrackedLabels.Add(new(this));
        }
        public void Refresh()
        {
#if PERFORMANCE_PROBE
            DiagnosticInkRefreshes++;
#endif
            var theme = _text.ActualTheme; var value = _text.Text;
            var source = (_text.Foreground as SolidColorBrush)?.Color;
            // Reusing a tag or reapplying the same material must not invalidate
            // native text highlighting when its rendering inputs are unchanged.
            if (_hasInput && _theme == theme && _source == source && _value == value) return;
            _hasInput = true; _theme = theme; _source = source; _value = value;
#if PERFORMANCE_PROBE
            DiagnosticInkRecomputations++;
#endif
            if (theme != ElementTheme.Light || string.IsNullOrWhiteSpace(value)
                || value.All(c => char.IsWhiteSpace(c) || c is >= '\uE000' and <= '\uF8FF') || source is not { } color)
            { _text.TextHighlighters.Remove(_range); return; }
            // Only bright, colored accent ink; neutral and disabled text retain
            // their native rendering. This leaves the original ThemeResource binding intact.
            if (color.A < 240 || Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B)) < 25
                || color.R * .2126 + color.G * .7152 + color.B * .0722 < 135)
            { _text.TextHighlighters.Remove(_range); return; }
            _ink.Color = Color.FromArgb(color.A, (byte)(color.R * .40), (byte)(color.G * .40), (byte)(color.B * .40));
            if (_length != _text.Text.Length)
            {
                _length = _text.Text.Length; _range.Ranges.Clear(); _range.Ranges.Add(new TextRange { StartIndex = 0, Length = _length });
            }
            if (!_text.TextHighlighters.Contains(_range)) _text.TextHighlighters.Add(_range);
        }
    }

    private sealed class TagSurface
    {
        private readonly Border _border;
        public TagSurface(Border border)
        {
            _border = border; TrackedTags.Add(new(this));
            border.ActualThemeChanged += (_, _) => Refresh(false);
        }
        public void Refresh(bool animate)
        {
            if (!_enabled)
            {
                if (_border.ReadLocalValue(Border.BackgroundProperty) != DependencyProperty.UnsetValue) _border.ClearValue(Border.BackgroundProperty);
                return;
            }
            var dark = _border.ActualTheme == ElementTheme.Dark;
            var background = dark ? DarkTag : LightTag;
            var color = dark ? Color.FromArgb(112, 8, 12, 20) : Color.FromArgb(120, 255, 255, 255);
            Motion.AnimateColor(background, color, animate, MotionProfile.Backdrop - 80);
            if (!ReferenceEquals(_border.Background, background)) _border.Background = background;
        }
    }
}
