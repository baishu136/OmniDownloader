using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// Resources belong to the window, including a controller's local fallback.
// The other window can complete its own transition independently.
internal static class WindowMaterialPalette
{
    internal sealed record State(EffectiveBackdropKind Kind, bool Dark);
    private sealed class Palette
    {
        internal State State = new(EffectiveBackdropKind.Solid, false);
        internal readonly Dictionary<string, (bool Exists, object? Value)> Original = new();
        internal readonly Dictionary<Panel, Brush?> Panels = new();
    }
    private static readonly ConditionalWeakTable<FrameworkElement, Palette> Windows = new();
    internal static State? Get(FrameworkElement? root) => root is not null && Windows.TryGetValue(root, out var value) ? value.State : null;
    internal static ResourceDictionary Theme(ResourceDictionary resources, string key)
    {
        if (resources.ThemeDictionaries.Keys.Contains(key) && resources.ThemeDictionaries.TryGetValue(key, out var value) && value is ResourceDictionary dictionary) return dictionary;
        var result = new ResourceDictionary(); resources.ThemeDictionaries[key] = result; return result;
    }
    internal static void Apply(FrameworkElement root, EffectiveBackdropKind kind, bool dark, bool animate)
    {
        var palette = Windows.GetValue(root, _ => new Palette()); palette.State = new(kind, dark);
        var local = kind is EffectiveBackdropKind.Aero or EffectiveBackdropKind.MonochromeHalftone && !GlassEnvironment.HighContrast;
        foreach (var theme in new[] { "Light", "Default" })
        {
            // Both slots describe this window's current theme. Native template
            // fallback may use Default even while a local Light override is active.
            var dict = Theme(root.Resources, theme); var isDark = dark;
            var neutral = isDark ? (byte)28 : (byte)250;
            void Brush(string key, Color color)
            {
                var slot = theme + "/" + key;
                if (!palette.Original.ContainsKey(slot))
                {
                    var owns = dict.Keys.Contains(key); var original = owns ? dict[key] : null;
                    palette.Original[slot] = (owns, original is SolidColorBrush saved ? new SolidColorBrush(saved.Color) : original);
                }
                if (dict.Keys.Contains(key) && dict.TryGetValue(key, out var existing) && existing is SolidColorBrush brush) Motion.AnimateColor(brush, color, animate);
                else dict[key] = new SolidColorBrush(color);
            }
            if (local)
            {
                var ink = isDark ? (byte)245 : (byte)24;
                foreach (var key in new[] { "TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush", "TextFillColorTertiaryBrush", "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush", "AccentTextFillColorTertiaryBrush", "HyperlinkButtonForeground", "HyperlinkButtonForegroundPointerOver" }) Brush(key, Color.FromArgb(255, ink, ink, ink));
                var muted = isDark ? (byte)180 : (byte)100;
                Brush("TextFillColorDisabledBrush", Color.FromArgb(255, muted, muted, muted));
                foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled", "ComboBoxBackground", "ComboBoxBackgroundPointerOver", "ComboBoxBackgroundPressed", "ComboBoxBackgroundDisabled", "ControlFillColorDefaultBrush", "ControlFillColorSecondaryBrush", "ControlFillColorTertiaryBrush" })
                    Brush(key, Color.FromArgb(kind == EffectiveBackdropKind.Aero ? (byte)210 : (byte)230, neutral, neutral, neutral));
            }
            else
            {
                foreach (var slot in palette.Original.Keys.Where(k => k.StartsWith(theme + "/")).ToArray())
                {
                    var key = slot[(theme.Length + 1)..]; var original = palette.Original[slot];
                    if (original.Exists) dict[key] = original.Value!; else dict.Remove(key);
                    palette.Original.Remove(slot);
                }
            }
        }
        foreach (var name in new[] { "AppTitleBar", "TitleBar" })
            if (root.FindName(name) is Panel panel) Surface(panel);
        if (root.FindName("ContentScroller") is ScrollViewer scroll)
        {
            const string key = "MiniContentSurface";
            // A named brush is retained in the owning resources, never global.
            if (local)
            {
                var color = Color.FromArgb(kind == EffectiveBackdropKind.Aero ? dark ? (byte)179 : (byte)166 : (byte)217, dark ? (byte)28 : (byte)250, dark ? (byte)28 : (byte)250, dark ? (byte)28 : (byte)250);
                if (!root.Resources.TryGetValue(key, out var value)) root.Resources[key] = value = new SolidColorBrush(color);
                Motion.AnimateColor((SolidColorBrush)value, color, animate); scroll.Background = (Brush)value;
            }
            else { scroll.ClearValue(Control.BackgroundProperty); root.Resources.Remove(key); }
        }
        void Surface(Panel panel)
        {
            if (local)
            {
                if (!palette.Panels.ContainsKey(panel)) palette.Panels[panel] = panel.Background;
                var color = Color.FromArgb(kind == EffectiveBackdropKind.Aero ? dark ? (byte)179 : (byte)166 : (byte)217, dark ? (byte)28 : (byte)250, dark ? (byte)28 : (byte)250, dark ? (byte)28 : (byte)250);
                if (panel.Background is not SolidColorBrush brush || ReferenceEquals(panel.Background, palette.Panels[panel])) panel.Background = brush = new SolidColorBrush(color);
                Motion.AnimateColor(brush, color, animate);
            }
            else if (palette.Panels.Remove(panel, out var original)) panel.Background = original;
        }
    }
}
