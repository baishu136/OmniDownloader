using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// Resources belong to the window, including a controller's local fallback.
// The other window can complete its own transition independently.
internal static class WindowMaterialPalette
{
    internal sealed record State(EffectiveBackdropKind Kind, bool Dark);
    private sealed class SurfacePlate(Brush? original)
    {
        internal readonly Brush? Original = original;
        internal readonly SolidColorBrush Brush = new(original is SolidColorBrush solid ? solid.Color : Microsoft.UI.Colors.Transparent);
    }
    private sealed class Palette
    {
        internal State State = new(EffectiveBackdropKind.Solid, false);
        internal readonly Dictionary<string, (bool Exists, object? Value)> Original = new();
        internal readonly Dictionary<DependencyObject, SurfacePlate> Surfaces = new();
    }
    private static readonly ConditionalWeakTable<FrameworkElement, Palette> Windows = new();
    internal static State? Get(FrameworkElement? root) => root is not null && Windows.TryGetValue(root, out var value) ? value.State : null;
    // Keep light surfaces neutral rather than adding a second blue/white tint
    // above the native material. These are local card plates, never root veils.
    internal static (Color Surface, Color Border) LightCardColors(EffectiveBackdropKind kind)
    {
        var surface = kind switch
        {
            EffectiveBackdropKind.Acrylic => Color.FromArgb(78, 250, 250, 250),
            EffectiveBackdropKind.Aero => Color.FromArgb(122, 250, 250, 250),
            EffectiveBackdropKind.MonochromeHalftone => Color.FromArgb(224, 245, 245, 245),
            EffectiveBackdropKind.NativeOriginal => Color.FromArgb(230, 255, 255, 255),
            EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica => Color.FromArgb(224, 255, 255, 255),
            EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt => Color.FromArgb(236, 255, 255, 255),
            _ => Color.FromArgb(255, 254, 254, 254)
        };
        return (surface, Color.FromArgb(20, 0, 0, 0));
    }

    private sealed record LightControls(Color Rest, Color Hover, Color Pressed, Color Disabled, Color Focused);
    private static LightControls LightControlColors(EffectiveBackdropKind kind)
    {
        // Opacity reflects the underlying material; state brightness remains
        // consistent. Focused text fields keep the strongest local backplate.
        var (rest, hover, pressed, disabled, focused) = kind switch
        {
            EffectiveBackdropKind.Solid => (255, 255, 255, 180, 255),
            EffectiveBackdropKind.Acrylic => (194, 210, 190, 112, 240),
            EffectiveBackdropKind.Aero => (210, 224, 204, 128, 245),
            EffectiveBackdropKind.MonochromeHalftone => (230, 240, 224, 153, 250),
            _ => (224, 232, 218, 128, 248)
        };
        return new(Color.FromArgb((byte)rest, 252, 252, 252),
            Color.FromArgb((byte)hover, 247, 247, 247),
            Color.FromArgb((byte)pressed, 238, 238, 238),
            Color.FromArgb((byte)disabled, 246, 246, 246),
            Color.FromArgb((byte)focused, 255, 255, 255));
    }

    internal static ResourceDictionary Theme(ResourceDictionary resources, string key)
    {
        if (resources.ThemeDictionaries.Keys.Contains(key) && resources.ThemeDictionaries.TryGetValue(key, out var value) && value is ResourceDictionary dictionary) return dictionary;
        var result = new ResourceDictionary(); resources.ThemeDictionaries[key] = result; return result;
    }
    internal static void Apply(FrameworkElement root, EffectiveBackdropKind kind, bool dark, bool animate)
    {
        var palette = Windows.GetValue(root, _ => new Palette()); palette.State = new(kind, dark);
        var local = kind is EffectiveBackdropKind.Aero or EffectiveBackdropKind.MonochromeHalftone && !GlassEnvironment.HighContrast;
        var lightControls = !dark && !GlassEnvironment.HighContrast ? LightControlColors(kind) : null;
        foreach (var theme in new[] { "Light", "Default" })
        {
            // Both slots describe this window's current theme. Native template
            // fallback may use Default even while a local Light override is active.
            var dict = Theme(root.Resources, theme); var isDark = dark;
            var neutral = isDark ? (byte)28 : (byte)250;
            var applied = new HashSet<string>();
            void Brush(string key, Color color)
            {
                var slot = theme + "/" + key;
                applied.Add(slot);
                if (!palette.Original.ContainsKey(slot))
                {
                    var owns = dict.Keys.Contains(key); var original = owns ? dict[key] : null;
                    palette.Original[slot] = (owns, original is SolidColorBrush saved ? new SolidColorBrush(saved.Color) : original);
                }
                if (dict.Keys.Contains(key) && dict.TryGetValue(key, out var existing) && existing is SolidColorBrush brush) Motion.AnimateColor(brush, color, animate, MotionProfile.BackdropSurface);
                else dict[key] = new SolidColorBrush(color);
            }
            if (local)
            {
                var ink = isDark ? (byte)245 : (byte)24;
                foreach (var key in new[] { "TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush", "TextFillColorTertiaryBrush", "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush", "AccentTextFillColorTertiaryBrush", "HyperlinkButtonForeground", "HyperlinkButtonForegroundPointerOver" }) Brush(key, Color.FromArgb(255, ink, ink, ink));
                var muted = isDark ? (byte)180 : (byte)100;
                Brush("TextFillColorDisabledBrush", Color.FromArgb(255, muted, muted, muted));
                if (isDark)
                    foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled", "ComboBoxBackground", "ComboBoxBackgroundPointerOver", "ComboBoxBackgroundPressed", "ComboBoxBackgroundDisabled", "ControlFillColorDefaultBrush", "ControlFillColorSecondaryBrush", "ControlFillColorTertiaryBrush" })
                        Brush(key, Color.FromArgb(kind == EffectiveBackdropKind.Aero ? (byte)210 : (byte)230, neutral, neutral, neutral));
            }
            if (lightControls is { } controls)
            {
                // Explicit aliases also reach templates whose StaticResource
                // aliases were resolved before a window's local palette existed.
                foreach (var key in new[] { "ButtonBackground", "ComboBoxBackground", "ComboBoxBackgroundUnfocused", "TextControlBackground", "ControlFillColorDefaultBrush" }) Brush(key, controls.Rest);
                foreach (var key in new[] { "ButtonBackgroundPointerOver", "ComboBoxBackgroundPointerOver", "TextControlBackgroundPointerOver", "ControlFillColorSecondaryBrush" }) Brush(key, controls.Hover);
                foreach (var key in new[] { "ButtonBackgroundPressed", "ComboBoxBackgroundPressed", "ControlFillColorTertiaryBrush" }) Brush(key, controls.Pressed);
                foreach (var key in new[] { "ButtonBackgroundDisabled", "ComboBoxBackgroundDisabled", "TextControlBackgroundDisabled", "ControlFillColorDisabledBrush" }) Brush(key, controls.Disabled);
                foreach (var key in new[] { "TextControlBackgroundFocused", "ControlFillColorInputActiveBrush" }) Brush(key, controls.Focused);
            }
            // A material can retain control plates but stop owning custom ink.
            // Restore only keys no longer requested, without touching borrowed
            // brushes from application/native dictionaries.
            foreach (var slot in palette.Original.Keys.Where(k => k.StartsWith(theme + "/") && !applied.Contains(k)).ToArray())
            {
                var key = slot[(theme.Length + 1)..]; var original = palette.Original[slot];
                if (original.Exists) dict[key] = original.Value!; else dict.Remove(key);
                palette.Original.Remove(slot);
            }
        }
        foreach (var name in new[] { "AppTitleBar", "TitleBar" })
            if (root.FindName(name) is Panel panel) Surface(panel, panel.Background, brush => panel.Background = brush);
        if (root.FindName("ContentScroller") is ScrollViewer scroll)
            Surface(scroll, scroll.Background, brush => scroll.Background = brush);
        void Surface(DependencyObject element, Brush? current, Action<Brush?> assign)
        {
            if (!palette.Surfaces.TryGetValue(element, out var plate))
            {
                if (!local) return;
                palette.Surfaces[element] = plate = new SurfacePlate(current);
            }
            if (!local && plate.Original is not null and not SolidColorBrush)
            {
                assign(plate.Original); palette.Surfaces.Remove(element); return;
            }
            var color = local
                ? Color.FromArgb(kind == EffectiveBackdropKind.Aero ? dark ? (byte)179 : (byte)166 : (byte)217, dark ? (byte)28 : (byte)250, dark ? (byte)28 : (byte)250, dark ? (byte)28 : (byte)250)
                : (plate.Original as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent;
            // Retain the window's small brush on exit at its original transparent
            // color. Reversing a switch continues from the rendered color rather
            // than swapping a populated plate for a fresh/empty brush.
            if (!ReferenceEquals(current, plate.Brush)) assign(plate.Brush);
            Motion.AnimateColor(plate.Brush, color, animate, MotionProfile.BackdropSurface);
        }
    }
}
