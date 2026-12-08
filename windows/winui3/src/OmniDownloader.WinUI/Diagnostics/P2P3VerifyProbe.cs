#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

internal static class P2P3VerifyProbe
{
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    internal static void Start(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_STATE_DIR")))
            throw new InvalidOperationException("Isolated profile required");

        NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        var w = new MainWindow();
        w.Activate();
        w.DispatcherQueue.TryEnqueue(async () =>
        {
            var checks = new Dictionary<string, bool>();
            var details = new Dictionary<string, object?>();
            string? error = null;
            try
            {
                await w.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(6));
                await Task.Delay(300);

                var root = (FrameworkElement)w.Content;
                var frame = (Frame)root.FindName("ContentFrame");

                // 1. P2-11: Nav switch + simultaneous same-row layout update should align without canceling animation
                w.Vm.NavigateTo("home");
                await Task.Delay(250);
                w.Vm.NavigateTo("settings");
                await Task.Delay(15); // mid-flight during 140ms pill expansion
                typeof(MainWindow).GetMethod("ScheduleNavPillUpdate", Flags)!.Invoke(w, new object[] { false });
                await Task.Delay(350);
                var trace = WindowMaterialTrace.SnapshotRecentEntries();
                checks["p2-11-trace-ring-active"] = trace.Length > 0 && trace.Any(x => x.Contains("op=nav-intended")) && trace.Any(x => x.Contains("op=nav-committed"));
                checks["p2-11-no-pill-align-kill"] = trace.Any(x => x.Contains("mode=animate")) && !trace.Any(x => x.Contains("key=settings") && x.Contains("mode=settle") && !x.Contains("anim=False"));
                details["navTraceTail"] = trace.Where(x => x.Contains("pill-anchored") || x.Contains("nav-")).TakeLast(12).ToArray();

                // 2. P2-12: Verify formal ComboBox blur + visibility across Acrylic Dark/Light, Aero Dark, Solid Dark, and Motion Off
                async Task VerifyComboCase(string label, string theme, string style, bool? motionOverride, bool expectBlur, float expectedRadius)
                {
                    var st = AppServices.Current.LocalState.Current;
                    st.Theme = theme;
                    st.BackdropStyle = style;
                    Motion.SetDiagnosticPreference(motionOverride);
                    typeof(MainWindow).GetMethod("ApplyCurrentTheme", Flags)!.Invoke(w, null);
                    w.Vm.NavigateTo("home");
                    await Task.Delay(280);

                    var home = (FrameworkElement)frame.Content;
                    var combo = FindDescendant<ComboBox>(home, c => c.Name == "HomeQuickRuleCombo")
                        ?? FindDescendant<ComboBox>(home, _ => true)!;

                    // Rapid toggle reopen stress + final open check
                    for (var i = 0; i < 4; i++)
                    {
                        combo.IsDropDownOpen = true;
                        await Task.Delay(18);
                        combo.IsDropDownOpen = false;
                        await Task.Delay(15);
                    }
                    combo.IsDropDownOpen = true;
                    await Task.Delay(260);

                    var border = FindDescendant<Border>(combo, b => b.Name == "PopupBorder")
                        ?? VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                            .Select(p => p.Child)
                            .Where(c => c is not null)
                            .Select(c => FindDescendant<Border>(c!, b => b.Name == "PopupBorder"))
                            .FirstOrDefault(b => b is not null);

                    var popupVis = border is not null ? ElementCompositionPreview.GetElementVisual(border) : null;
                    var contentEl = (border as Border)?.Child as FrameworkElement;
                    var contentVis = contentEl is not null ? ElementCompositionPreview.GetElementVisual(contentEl) : null;
                    var bgBrush = border?.Background as OmniPopupBackdropBrush;
                    var focusFg = WindowMaterialPalette.TryGetBrushColor(WindowMaterialPalette.ResolveThemeBrush(root, "ComboBoxForegroundFocused"), out var fgC)
                        ? $"#{fgC.A:X2}{fgC.R:X2}{fgC.G:X2}{fgC.B:X2}" : null;

                    checks[$"{label}-visible"] = border is { ActualWidth: > 1, ActualHeight: > 1 }
                        && popupVis is { Opacity: >= 0.99f }
                        && (contentVis is null || contentVis.Opacity >= 0.99f);
                    checks[$"{label}-blur-state"] = bgBrush is not null
                        && bgBrush.UseLocalBlur == expectBlur
                        && (!expectBlur || (bgBrush.HasActiveEffectBrush && bgBrush.LastBuildError is null && MathF.Abs(bgBrush.BlurRadiusDip - expectedRadius) < 0.5f));
                    checks[$"{label}-focus-fg-valid"] = focusFg is not null;

                    details[label] = new
                    {
                        w = border?.ActualWidth,
                        h = border?.ActualHeight,
                        popupOpacity = popupVis?.Opacity,
                        contentOpacity = contentVis?.Opacity,
                        brushType = border?.Background?.GetType().Name,
                        useBlur = bgBrush?.UseLocalBlur,
                        blurRadius = bgBrush?.BlurRadiusDip,
                        hasEffectBrush = bgBrush?.HasActiveEffectBrush,
                        buildErr = bgBrush?.LastBuildError,
                        focusFg
                    };
                    combo.IsDropDownOpen = false;
                    await Task.Delay(100);
                }

                await VerifyComboCase("acrylic-dark", "dark", "acrylic", null, expectBlur: true, expectedRadius: 16f);
                await VerifyComboCase("acrylic-light", "light", "acrylic", null, expectBlur: true, expectedRadius: 16f);
                await VerifyComboCase("aero-dark", "dark", "aero", null, expectBlur: true, expectedRadius: 20f);
                await VerifyComboCase("solid-dark", "dark", "solid", null, expectBlur: false, expectedRadius: 0f);
                await VerifyComboCase("motion-off-acrylic", "dark", "acrylic", false, expectBlur: false, expectedRadius: 0f);
                Motion.SetDiagnosticPreference(null);

                // 3. P2-13: RulesPage lazy load on PanelTest / PanelLogs (inspect live visual tree before FindName realization!)
                w.Vm.NavigateTo("rules");
                await Task.Delay(250);
                var rulesPage = (FrameworkElement)frame.Content;
                var panelRules = FindDescendant<StackPanel>(rulesPage, p => p.Name == "PanelRules");
                var panelTestBefore = FindDescendant<StackPanel>(rulesPage, p => p.Name == "PanelTest");
                var panelLogsBefore = FindDescendant<StackPanel>(rulesPage, p => p.Name == "PanelLogs");
                checks["p2-13-rules-lazy-unloaded"] = panelRules is not null && panelTestBefore is null && panelLogsBefore is null;

                var sectionBar = FindDescendant<SelectorBar>(rulesPage, s => s.Name == "RulesSectionBar");
                if (sectionBar is not null)
                {
                    sectionBar.SelectedItem = sectionBar.Items.OfType<SelectorBarItem>().First(i => (string?)i.Tag == "test");
                    await Task.Delay(120);
                    checks["p2-13-rules-test-realizes"] = FindDescendant<StackPanel>(rulesPage, p => p.Name == "PanelTest") is { Visibility: Visibility.Visible };
                }

                // 4. P2-14: Always-on light trace ring contains lifecycle & slow/activation marks with ETW off
                var ring = WindowMaterialTrace.SnapshotRecentEntries();
                checks["p2-14-etw-off-ring-populated"] = !WindowMaterialTrace.Log.IsEnabled()
                    && ring.Any(e => e.Contains("op=material-requested"))
                    && ring.Any(e => e.Contains("op=backdrop-config-applied"));
                details["ringCount"] = ring.Length;
            }
            catch (Exception ex)
            {
                error = ex.ToString();
            }
            finally
            {
                Motion.SetDiagnosticPreference(null);
            }

            File.WriteAllText(outputPath + ".json", JsonSerializer.Serialize(new { error, checks, details }, new JsonSerializerOptions { WriteIndented = true }));
            w.Vm.PrepareShutdown();
            await Task.Delay(100);
            Environment.Exit(error is null && checks.Values.All(v => v) ? 0 : 2);
        });
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        if (root is T match && predicate(match)) return match;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindDescendant(VisualTreeHelper.GetChild(root, i), predicate) is { } found) return found;
        }
        return null;
    }
}
#endif
