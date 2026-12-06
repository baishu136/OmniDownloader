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
// Aero uses local ink backplates; no window veil, added per-text visual layers
// or traversal during animation frames.
internal static class GlassReadability
{
    private sealed record Original(Color Color) { public bool Writable { get; set; } = true; public HashSet<Mode> Owners { get; } = new(); }
    private static readonly ConditionalWeakTable<SolidColorBrush, Original> Originals = new();
    private static readonly ConditionalWeakTable<FrameworkElement, HashSet<(ElementTheme, bool, bool)>> Scanned = new();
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
    private static readonly ConditionalWeakTable<FrameworkElement, PreparedSurface> PreparedSurfaces = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> LabelControls = new();
    private static readonly ConditionalWeakTable<HyperlinkButton, LinkInk> Links = new();
    private static readonly List<WeakReference<LinkInk>> TrackedLinks = new();
    private static bool _enabled;
    private sealed class Mode { public bool Custom, Aero, Suspended, Attached = true; }
    private static readonly ConditionalWeakTable<FrameworkElement, Mode> Modes = new();
    private static readonly List<WeakReference<Mode>> LiveModes = new();
    private static readonly Mode NativeMode = new();
    private static Mode GetMode(DependencyObject element)
    {
        if (element is FrameworkElement direct && Modes.TryGetValue(direct, out var own)) return own;
        if (element is FrameworkElement { XamlRoot.Content: FrameworkElement root } && Modes.TryGetValue(root, out var mode)) return mode;
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is FrameworkElement fe && Modes.TryGetValue(fe, out mode)) return mode;
        return NativeMode;
    }
    internal static void Detach(FrameworkElement root)
    {
        if (Modes.TryGetValue(root, out var mode))
        {
            mode.Attached = false; mode.Custom = false; mode.Aero = false; Modes.Remove(root);
            for (var i = Brushes.Count - 1; i >= 0; i--)
                if (Originals.TryGetValue(Brushes[i], out var original))
                {
                    original.Owners.Remove(mode);
                    if (original.Owners.Count == 0)
                    {
                        Paint(Brushes[i], original, original.Color, false);
                        Originals.Remove(Brushes[i]); Brushes.RemoveAt(i);
                    }
                }
        }
        UpdateSharedInk(false);
    }
    private static void UpdateSharedInk(bool animate)
    {
        LiveModes.RemoveAll(w => !w.TryGetTarget(out var mode) || !mode.Attached);
        var enabled = LiveModes.Any(w => w.TryGetTarget(out var mode) && mode.Custom);
        if (_enabled == enabled) return;
        _enabled = enabled;
        foreach (var brush in Brushes) if (Originals.TryGetValue(brush, out var original))
            Paint(brush, original, enabled ? StrongInk(original.Color) : original.Color, animate);
    }
    private static readonly SolidColorBrush DarkInkSurface = new(Color.FromArgb(220, 12, 17, 25));
    private static readonly SolidColorBrush LightInkSurface = new(Color.FromArgb(238, 252, 253, 255));
    private static readonly ConditionalWeakTable<Control, ControlSurface> Controls = new();
    private static readonly List<WeakReference<ControlSurface>> TrackedControls = new();
    private static readonly SolidColorBrush ClearInkSurface = new(Microsoft.UI.Colors.Transparent);
#if PERFORMANCE_PROBE
    internal static long DiagnosticScanNodes { get; private set; }
    internal static long DiagnosticInkRefreshes { get; private set; }
    internal static long DiagnosticInkRecomputations { get; private set; }
    internal static object DiagnosticInk(TextBlock text) => new
    {
        loaded=text.IsLoaded, resolvedAero=GetMode(text).Aero,
        tracked=Labels.TryGetValue(text,out var ink), ownerAero=ink?.Owner.Aero,
        surfaceProtected=ink?.SurfaceProtected,
        plate=(text.TextHighlighters.LastOrDefault()?.Background as SolidColorBrush)?.Color.ToString()
    };
#endif

    public static void Apply(FrameworkElement root, EffectiveBackdropKind kind, bool animate)
    {
        var mode = Modes.GetValue(root, _ => { var value = new Mode(); LiveModes.Add(new(value)); return value; });
        var enteringAero = !mode.Aero && kind == EffectiveBackdropKind.Aero;
        // Keep this infrastructure for native small-label correction and future
        // accessibility work. Custom glass deliberately has no contrast plates.
        mode.Suspended = BackdropStyleLogic.IsCustom(kind);
        mode.Custom = false;
        mode.Aero = false;
        UpdateSharedInk(animate);
        TrackedTags.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in TrackedTags) if (weak.TryGetTarget(out var tag)) tag.Refresh(animate);
        if (!_enabled)
        {
            Motion.AnimateColor(DarkTag, Microsoft.UI.Colors.Transparent, false);
            Motion.AnimateColor(LightTag, Microsoft.UI.Colors.Transparent, false);
        }
        TrackedLabels.RemoveAll(w => !w.TryGetTarget(out var label) || !label.Owner.Attached);
        foreach (var weak in TrackedLabels) if (weak.TryGetTarget(out var label) && ReferenceEquals(label.Owner, mode)) label.Refresh();
        TrackedLinks.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in TrackedLinks) if (weak.TryGetTarget(out var link)) link.Refresh();
        TrackedControls.RemoveAll(w => !w.TryGetTarget(out var surface) || !surface.Owner.Attached);
        foreach (var weak in TrackedControls) if (weak.TryGetTarget(out var surface) && ReferenceEquals(surface.Owner, mode)) surface.Refresh();
        // The window can revisit Aero after a different cached page or new
        // containers were realized. Revisit the current tree on entry once.
        if (enteringAero) Scan(root, animate, context: mode);
        else Refresh(root, animate);
    }

    public static void PageLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement root)
            root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Refresh(root, false));
    }

    public static void Refresh(DependencyObject root, bool animate = false)
    {
        var mode = GetMode(root);
        if (mode.Suspended) return; // Do not cache a scan that never ran.
        if (root is FrameworkElement { IsLoaded: true } element && !Scanned.GetValue(element, _ => new()).Add((element.ActualTheme, mode.Custom, mode.Aero))) return;
        Scan(root, animate, context: mode);
    }

    internal static void ContentShown(FrameworkElement root) => root.DispatcherQueue.TryEnqueue(
        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
        () => { if (root.IsLoaded) Refresh(root, false); });

    private static Color StrongInk(Color original) => original.R == 0 ? Color.FromArgb(197, 0, 0, 0) : Color.FromArgb(250, 255, 255, 255);

    private static void Paint(SolidColorBrush brush, Original original, Color color, bool animate)
    {
        if (!original.Writable) return;
        try { Motion.AnimateColor(brush, color, animate, MotionProfile.BackdropSurface); }
        catch { original.Writable = false; } // A sealed native brush must keep its existing rendering.
    }

    private static void Scan(DependencyObject root, bool animate, bool labelContext = false, Mode? context = null, bool protectedContext = false)
    {
        context ??= GetMode(root);
        if (context.Suspended) return;
        // Native hover/selection templates can replace a control's own brush.
        // Keep text protection local even inside these templates.
        // ComboBox/ToggleSwitch headers sit outside their control backplate.
        if (root is FrameworkElement named && named.Name.Contains("Header", StringComparison.Ordinal)) protectedContext = false;
        if (root is Control button && root is ButtonBase or ComboBox or TextBox or NavigationViewItem)
        {
            var surface = Controls.GetValue(button, value => new ControlSurface(value, context));
            surface.Refresh();
        }
#if PERFORMANCE_PROBE
        DiagnosticScanNodes++;
#endif
        if (root is HyperlinkButton link && (Links.TryGetValue(link, out _) || link.ReadLocalValue(Control.ForegroundProperty) == DependencyProperty.UnsetValue))
            Links.GetValue(link, button => new LinkInk(button)).Refresh();
        if (root is ItemsRepeater repeater && !Repeaters.TryGetValue(repeater, out _))
        {
            Repeaters.Add(repeater, new object());
            repeater.ElementPrepared += (_, args) =>
            {
                if (args.Element is FrameworkElement element)
                    PreparedSurfaces.GetValue(element, e => new PreparedSurface(e)).Queue(context);
                else Scan(args.Element, false, context: context);
            };
        }
        if (root is ButtonBase or NavigationViewItem or Expander or ComboBox or TextBox or ToggleSwitch)
        {
            labelContext = true;
            if (root is FrameworkElement control && !LabelControls.TryGetValue(control, out _))
            {
                LabelControls.Add(control, new object());
                // A collapsed section may realize a button's native text template
                // only when it first acquires layout bounds; disconnect after first realization.
                if (control.ActualWidth <= 0 || control.ActualHeight <= 0)
                {
                    SizeChangedEventHandler? onFirstLayout = null;
                    onFirstLayout = (_, _) =>
                    {
                        if (control.ActualWidth <= 0 || control.ActualHeight <= 0) return;
                        control.SizeChanged -= onFirstLayout;
                        if (control.IsLoaded) Scan(control, false, context: context);
                    };
                    control.SizeChanged += onFirstLayout;
                }
                if (control is NavigationViewItem item)
                    item.RegisterPropertyChangedCallback(NavigationViewItem.IsSelectedProperty, (_, _) =>
                        item.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Scan(item, false, context: context)));
                if (control is Expander expander)
                    expander.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
                    {
                        Scanned.Remove(expander);
                        ContentShown(expander);
                    });
            }
        }
        if (root is Border border && ReferenceEquals(border.Style, Application.Current.Resources["OmniTagBorderStyle"])
            && (Tags.TryGetValue(border, out _) || border.ReadLocalValue(Border.BackgroundProperty) == DependencyProperty.UnsetValue))
        {
            Tags.GetValue(border, b => new TagSurface(b, context)).Refresh(animate);
            labelContext = true; protectedContext = true;
        }
        if (root is TextBlock text && (context.Aero || labelContext && text.FontSize <= 14))
        {
            var ink = Labels.GetValue(text, value => new SmallInk(value, context));
            ink.Owner = context; ink.SurfaceProtected = protectedContext;
            ink.CorrectAccent |= labelContext && text.FontSize <= 14;
            ink.Refresh();
        }
        if (context.Custom && root is TextBlock { Foreground: SolidColorBrush brush })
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
                known!.Owners.Add(context);
                Paint(brush, known, StrongInk(color), animate);
            }
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) Scan(VisualTreeHelper.GetChild(root, i), animate, labelContext, context, protectedContext);
    }

    private sealed class PreparedSurface
    {
        private readonly FrameworkElement _element;
        private Mode _owner = NativeMode;
        private bool _queued;
        internal PreparedSurface(FrameworkElement element)
        {
            _element = element;
            element.Loaded += (_, _) => Queue(_owner);
        }
        internal void Queue(Mode owner)
        {
            _owner = owner;
            if (_queued) return;
            _queued = true;
            // ElementPrepared precedes application of the data template. Scan
            // once after realization, including recycled item text and headers.
            _element.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _queued = false;
                if (_element.IsLoaded && _owner.Attached)
                {
                    var current = GetMode(_element);
                    Scan(_element, false, context: ReferenceEquals(current, NativeMode) ? _owner : current);
                }
            });
        }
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
            if (!_button.IsLoaded) return;
            if (_applied) { _button.ClearValue(Control.ForegroundProperty); _applied = false; }
            if (GetMode(_button).Suspended) return;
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
        private bool _aeroInput;
        private bool _contrastInput;
        private bool _protectedInput;
        public bool SurfaceProtected { get; set; }
        public bool CorrectAccent { get; set; }
        public Mode Owner { get; set; }
        public SmallInk(TextBlock text, Mode owner)
        {
            Owner = owner; _text = text; _range.Foreground = _ink;
            text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Refresh());
            text.RegisterPropertyChangedCallback(TextBlock.ForegroundProperty, (_, _) => Refresh());
            text.ActualThemeChanged += (_, _) => Refresh();
            if (TrackedLabels.Count % 128 == 0) TrackedLabels.RemoveAll(w => !w.TryGetTarget(out _));
            TrackedLabels.Add(new(this));
        }
        public void Refresh()
        {
            if (Owner.Suspended) { _hasInput = false; _text.TextHighlighters.Remove(_range); return; }
#if PERFORMANCE_PROBE
            DiagnosticInkRefreshes++;
#endif
            var theme = _text.ActualTheme; var value = _text.Text;
            var highContrast = GlassEnvironment.HighContrast;
            var aero = Owner.Aero;
            var source = (_text.Foreground as SolidColorBrush)?.Color;
            // Reusing a tag or reapplying the same material must not invalidate
            // native text highlighting when its rendering inputs are unchanged.
            if (_hasInput && _theme == theme && _source == source && _value == value && _aeroInput == aero && _contrastInput == highContrast && _protectedInput == SurfaceProtected) return;
            _hasInput = true; _theme = theme; _source = source; _value = value; _aeroInput = aero; _contrastInput = highContrast; _protectedInput = SurfaceProtected;
#if PERFORMANCE_PROBE
            DiagnosticInkRecomputations++;
#endif
            if (highContrast || string.IsNullOrWhiteSpace(value)
                || value.All(c => char.IsWhiteSpace(c) || c is >= '\uE000' and <= '\uF8FF') || source is not { } color)
            { _text.TextHighlighters.Remove(_range); return; }
            var accent = CorrectAccent && theme == ElementTheme.Light && color.A >= 240
                && Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B)) >= 25
                && color.R * .2126 + color.G * .7152 + color.B * .0722 >= 135;
            if (!aero && !accent) { _text.TextHighlighters.Remove(_range); return; }
            var ink = accent ? Color.FromArgb(color.A, (byte)(color.R * .4), (byte)(color.G * .4), (byte)(color.B * .4)) : color;
            if (aero) ink = GuardContrast(ink, theme == ElementTheme.Dark);
            _ink.Color = ink;
            // WinUI caches a highlighter's brush assignments. Reinsert only
            // when text/theme/material inputs changed, never on a frame clock.
            _text.TextHighlighters.Remove(_range);
            _range.Background = aero && !SurfaceProtected ? theme == ElementTheme.Dark ? DarkInkSurface : LightInkSurface : ClearInkSurface;
            if (_length != _text.Text.Length)
            {
                _length = _text.Text.Length; _range.Ranges.Clear(); _range.Ranges.Add(new TextRange { StartIndex = 0, Length = _length });
            }
            if (!_text.TextHighlighters.Contains(_range)) _text.TextHighlighters.Add(_range);
        }
    }

    // Bound the ink against both white and black scenes beneath the local
    // highlighter surface; never inspect or sample the desktop in production.
    private static Color GuardContrast(Color color, bool dark)
    {
        if (color.A < 128) return color;
        var plate = dark ? Color.FromArgb(255, 45, 49, 56) : Color.FromArgb(255, 235, 236, 238);
        static double Linear(double v) => v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
        static double Lum(double r, double g, double b) => .2126 * Linear(r / 255) + .7152 * Linear(g / 255) + .0722 * Linear(b / 255);
        var background = Lum(plate.R, plate.G, plate.B);
        var alpha = color.A / 255d;
        for (var step = 0; step <= 10; step++)
        {
            var amount = step / 10d;
            var r = color.R + ((dark ? 255 : 0) - color.R) * amount;
            var g = color.G + ((dark ? 255 : 0) - color.G) * amount;
            var b = color.B + ((dark ? 255 : 0) - color.B) * amount;
            var luminance = Lum(r * alpha + plate.R * (1 - alpha), g * alpha + plate.G * (1 - alpha), b * alpha + plate.B * (1 - alpha));
            if ((Math.Max(luminance, background) + .05) / (Math.Min(luminance, background) + .05) >= 4.8)
                return Color.FromArgb(color.A, (byte)r, (byte)g, (byte)b);
        }
        return dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 0, 0, 0);
    }

    private sealed class ControlSurface
    {
        private readonly Control _control;
        private readonly object _original;
        private bool _applied;
        internal Mode Owner { get; }
        internal ControlSurface(Control control, Mode owner)
        {
            _control = control; Owner = owner;
            _original = control.ReadLocalValue(Control.BackgroundProperty);
            control.ActualThemeChanged += (_, _) => Refresh();
            TrackedControls.Add(new(this));
        }
        internal void Refresh()
        {
            if (_original != DependencyProperty.UnsetValue && _original is not SolidColorBrush { Color.A: 0 }) return;
            if (ReferenceEquals(_control.Style, Application.Current.Resources["AccentButtonStyle"])) return;
            if (!Owner.Aero)
            {
                if (_applied)
                {
                    if (_original == DependencyProperty.UnsetValue) _control.ClearValue(Control.BackgroundProperty);
                    else _control.Background = (Brush)_original;
                    _applied = false;
                }
                return;
            }
            var surface = _control.ActualTheme == ElementTheme.Dark ? DarkInkSurface : LightInkSurface;
            if (!ReferenceEquals(_control.Background, surface)) _control.Background = surface;
            _applied = true;
        }
    }

    private sealed class TagSurface
    {
        private readonly Border _border;
        private readonly Mode _mode;
        public TagSurface(Border border, Mode mode)
        {
            _mode = mode; _border = border; TrackedTags.Add(new(this));
            border.ActualThemeChanged += (_, _) => Refresh(false);
        }
        public void Refresh(bool animate)
        {
            if (!_mode.Custom)
            {
                if (_border.ReadLocalValue(Border.BackgroundProperty) != DependencyProperty.UnsetValue) _border.ClearValue(Border.BackgroundProperty);
                return;
            }
            var dark = _border.ActualTheme == ElementTheme.Dark;
            var background = _mode.Aero ? dark ? DarkInkSurface : LightInkSurface : dark ? DarkTag : LightTag;
            var color = _mode.Aero ? dark ? Color.FromArgb(220, 12, 17, 25) : Color.FromArgb(238, 252, 253, 255)
                : dark ? Color.FromArgb(112, 8, 12, 20) : Color.FromArgb(120, 255, 255, 255);
            Motion.AnimateColor(background, color, animate, MotionProfile.BackdropSurface);
            if (!ReferenceEquals(_border.Background, background)) _border.Background = background;
        }
    }
}
