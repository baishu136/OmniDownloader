#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Core.Services;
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
                var pageHost = (Grid)root.FindName("PageCacheHost");

                // 1. Task 1 & P2-11: 纯合成器跨行弹性位移与纵向拉伸 + 零 XAML TransformGroup + 零残留副本
                w.Vm.NavigateTo("home");
                await Task.Delay(250);
                var pill = (Border)root.FindName("NavSelectionPill");
                var pillCanvas = (Canvas)root.FindName("NavIndicatorCanvas");
                var pillVisual = ElementCompositionPreview.GetElementVisual(pill);
                checks["task1-no-xaml-rendertransform"] = pill.RenderTransform is not Microsoft.UI.Xaml.Media.TransformGroup && Math.Abs(pill.Opacity - 1.0) < 0.01;

                w.Vm.NavigateTo("settings");
                await Task.Delay(24); // 中段抽样（检验合成层 Scale 与 Translation 控制器同时在跑，且仍只有 1 个指示条）
                var midScaleCtl = pillVisual.TryGetAnimationController("Scale");
                var midTransCtl = pillVisual.TryGetAnimationController("Translation");
                var midChildrenCount = pillCanvas.Children.Count;
                await CaptureProbeShotAsync(outputPath, w, "pill-mid-travel");
                typeof(MainWindow).GetMethod("ScheduleNavPillUpdate", Flags)!.Invoke(w, new object[] { false });
                await Task.Delay(360);
                var endScale = pillVisual.Scale;
                var endChildrenCount = pillCanvas.Children.Count;
                var trace = WindowMaterialTrace.SnapshotRecentEntries();
                checks["p2-11-trace-ring-active"] = trace.Length > 0 && trace.Any(x => x.Contains("op=nav-intended")) && trace.Any(x => x.Contains("op=nav-committed"));
                checks["p2-11-no-pill-align-kill"] = trace.Any(x => x.Contains("mode=animate")) && !trace.Any(x => x.Contains("key=settings") && x.Contains("mode=settle") && !x.Contains("anim=False"));
                checks["task1-elastic-controllers-active"] = midScaleCtl is not null && midTransCtl is not null;
                checks["task1-single-pill-no-ghosts"] = midChildrenCount == 1 && endChildrenCount == 1;
                checks["task1-pill-settled-scale-one"] = endScale == System.Numerics.Vector3.One && pillVisual.Opacity >= 0.99f;
                details["navPill"] = new { hasMidScaleCtl = midScaleCtl is not null, hasMidTransCtl = midTransCtl is not null, endScale = $"{endScale.X:F2},{endScale.Y:F2}", midChildrenCount, endChildrenCount };
                details["navTraceTail"] = trace.Where(x => x.Contains("pill-anchored") || x.Contains("nav-")).TakeLast(12).ToArray();

                // 2. Task 2 & P2-12: 真实 ComboBox 与 MenuFlyout 完整展开动效 + 对齐主窗口材质模糊参数
                async Task VerifyComboAndFlyoutCase(string label, string theme, string style, bool? motionOverride, bool expectBlur)
                {
                    var st = AppServices.Current.LocalState.Current;
                    st.Theme = theme;
                    st.BackdropStyle = style;
                    Motion.SetDiagnosticPreference(motionOverride);
                    typeof(MainWindow).GetMethod("ApplyCurrentTheme", Flags)!.Invoke(w, null);
                    w.Vm.NavigateTo("home");
                    await Task.Delay(320);

                    var home = (FrameworkElement)w.ActiveWorkspacePage!;
                    var combo = FindDescendant<ComboBox>(home, c => c.Name == "HomeRuleSelectorCombo")
                        ?? FindDescendant<ComboBox>(home, _ => true)!;

                    var expected = WindowSurfaceSpec.Resolve(Core.Models.EffectiveBackdropKind.Acrylic, theme == "dark").ShellVeil;
                    bool Matches(OmniPopupBackdropBrush? brush) =>
                        brush is { UseLocalBlur: true, HasActiveEffectBrush: true, LastBuildError: null } &&
                        brush.TintColor == WindowMaterialPalette.ToUiColor(expected) &&
                        brush.BlurRadiusDip == PopupBlurPolicy.LocalBlurDip;
                    static bool IsRevealing(Border? plate) =>
                        plate is not null && ElementCompositionPreview.GetElementVisual(plate).Clip is
                            Microsoft.UI.Composition.CompositionGeometricClip clip &&
                        clip.Geometry.TryGetAnimationController("Size") is not null &&
                        plate.Child is UIElement child &&
                        ElementCompositionPreview.GetElementVisual(child).TryGetAnimationController("Translation") is not null;
                    // 高频开合防闪烁后展开测试
                    for (var i = 0; i < 4; i++)
                    {
                        combo.IsDropDownOpen = true;
                        await Task.Delay(18);
                        if (label is "acrylic-dark" or "mica-dark")
                    {
                        await CaptureProbeShotAsync(outputPath, w, $"combo-{label}");
                    }
                    combo.IsDropDownOpen = false;
                        await Task.Delay(15);
                    }
                    combo.IsDropDownOpen = true;
                    await Task.Delay(60);
                    var openingBorder = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                        .Select(p => p.Child).Where(c => c is not null)
                        .Select(c => c is Border { Name: "PopupBorder" } b ? b :
                            FindDescendant<Border>(c!, el => el.Name == "PopupBorder"))
                        .FirstOrDefault(b => b is not null);
                    checks[$"{label}-combo-reveal"] = openingBorder is not null &&
                        IsRevealing(openingBorder) == (motionOverride != false);
                    await Task.Delay(PopupBlurPolicy.VisibilityWatchdogMs);

                    var border = FindDescendant<Border>(combo, b => b.Name == "PopupBorder")
                        ?? VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                            .Select(p => p.Child)
                            .Where(c => c is not null)
                            .Select(c => FindDescendant<Border>(c!, b => b.Name == "PopupBorder"))
                            .FirstOrDefault(b => b is not null);

                    var popupVis = border is not null ? ElementCompositionPreview.GetElementVisual(border) : null;
                    var contentEl = (border as Border)?.Child as FrameworkElement;
                    var contentVis = contentEl is not null ? ElementCompositionPreview.GetElementVisual(contentEl) : null;
                    var bgBlur = border?.Background as OmniPopupBackdropBrush;
                    var bgSolid = border?.Background as Microsoft.UI.Xaml.Media.SolidColorBrush;
                    var popup = border is null ? null : OwnerPopup(border);
                    var popupConstrained = popup?.IsConstrainedToRootBounds ?? true;
                    var popupBackdrop = popup?.SystemBackdrop;
                    var focusFg = WindowMaterialPalette.TryGetBrushColor(WindowMaterialPalette.ResolveThemeBrush(root, "ComboBoxForegroundFocused"), out var fgC)
                        ? $"#{fgC.A:X2}{fgC.R:X2}{fgC.G:X2}{fgC.B:X2}" : null;

                    checks[$"{label}-visible"] = border is { ActualWidth: > 1, ActualHeight: > 1 }
                        && popupVis is { Opacity: >= 0.99f }
                        && popupVis.Clip is null
                        && (contentVis is null || contentVis.Opacity >= 0.99f);
                    // 菜单必须实际创建局部模糊效果，单独的透明色板不能通过。
                    checks[$"{label}-blur-state"] = expectBlur
                        ? Matches(bgBlur)
                        : bgSolid is not null && bgSolid.Color.A >= 240;
                    checks[$"{label}-not-pure-black"] = bgSolid is null || bgSolid.Color.A < 250 || bgSolid.Color.R + bgSolid.Color.G + bgSolid.Color.B > 30;
                    checks[$"{label}-focus-fg-valid"] = focusFg is not null;

                    if (label is "acrylic-dark" or "mica-dark")
                    {
                        await CaptureProbeShotAsync(outputPath, w, $"combo-{label}");
                    }
                    combo.IsDropDownOpen = false;
                    await Task.Delay(100);

                    // 验证真实 MenuFlyout（带 FollowBackdrop）与窗口材质模糊及 SystemBackdrop 清除
                    var analyzeBtn = FindDescendant<Button>(home, b => b.Name == "AnalyzeActionBtn")!;
                    var flyout = new MenuFlyout();
                    NativeShellHelper.ConfigureFlyout(flyout);
                    flyout.Items.Add(new MenuFlyoutItem { Text = "下拉同步检查 1" });
                    flyout.Items.Add(new MenuFlyoutItem { Text = "下拉同步检查 2" });
                    flyout.ShowAt(analyzeBtn);
                    await Task.Delay(50);
                    if (expectBlur)
                    {
                        var earlyPresenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                            .Select(p => p.Child).Where(c => c is not null)
                            .Select(c => FindDescendant<MenuFlyoutPresenter>(c!, _ => true))
                            .FirstOrDefault(p => p is not null);
                        var plate = earlyPresenter is null ? null : FindDescendant<Border>(earlyPresenter, _ => true);
                        checks[$"{label}-flyout-reveal"] = IsRevealing(plate);
                        checks[$"{label}-early-flyout-blur"] = !flyout.AreOpenCloseAnimationsEnabled &&
                            plate is not null && Matches(plate.Background as OmniPopupBackdropBrush) &&
                            ElementCompositionPreview.GetElementVisual(plate).Opacity >= .99f;
                    }
                    await Task.Delay(PopupBlurPolicy.VisibilityWatchdogMs);
                    var presenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                        .Select(p => p.Child).Where(c => c is not null)
                        .Select(c => FindDescendant<MenuFlyoutPresenter>(c!, _ => true))
                        .FirstOrDefault(p => p is not null);
                    var flyoutBorder = presenter is not null ? FindDescendant<Border>(presenter, _ => true) : null;
                    var flyoutBlur = flyoutBorder?.Background as OmniPopupBackdropBrush
                        ?? presenter?.Background as OmniPopupBackdropBrush;
                    var flyoutSolid = flyoutBorder?.Background as Microsoft.UI.Xaml.Media.SolidColorBrush
                        ?? presenter?.Background as Microsoft.UI.Xaml.Media.SolidColorBrush;
                    var flyoutVis = flyoutBorder is not null ? ElementCompositionPreview.GetElementVisual(flyoutBorder) : null;
                    var flyoutPopup = presenter is null ? null : OwnerPopup(presenter);
                    var flyoutConstrained = flyoutPopup?.IsConstrainedToRootBounds ?? true;
                    var flyoutBackdrop = flyoutPopup?.SystemBackdrop;
                    checks[$"{label}-flyout-synced"] = presenter is not null
                        && presenter.SystemBackdrop is null
                        && (expectBlur
                            ? Matches(flyoutBlur)
                            : flyoutSolid is not null && flyoutSolid.Color.A >= 240)
                        && flyoutVis is { Opacity: >= 0.99f, Clip: null };
                    if (label is "acrylic-dark" or "aero-dark")
                    {
                        await CaptureProbeShotAsync(outputPath, w, $"flyout-{label}");
                    }
                    flyout.Hide();
                    await Task.Delay(80);

                    details[label] = new
                    {
                        w = border?.ActualWidth,
                        h = border?.ActualHeight,
                        popupOpacity = popupVis?.Opacity,
                        contentOpacity = contentVis?.Opacity,
                        brushType = border?.Background?.GetType().Name,
                        blurDip = bgBlur?.BlurRadiusDip,
                        blurError = bgBlur?.LastBuildError,
                        solidAlpha = bgSolid?.Color.A,
                        flyoutBrushType = (flyoutBorder?.Background ?? presenter?.Background)?.GetType().Name,
                        popupConstrained,
                        popupBackdrop = popupBackdrop?.GetType().Name,
                        flyoutConstrained,
                        flyoutBackdrop = flyoutBackdrop?.GetType().Name,
                        focusFg
                    };
                }

                await VerifyComboAndFlyoutCase("acrylic-dark", "dark", "acrylic", null, expectBlur: true);
                await VerifyComboAndFlyoutCase("acrylic-light", "light", "acrylic", null, expectBlur: true);
                await VerifyComboAndFlyoutCase("aero-dark", "dark", "aero", null, expectBlur: true);
                await VerifyComboAndFlyoutCase("mica-dark", "dark", "auto", null, expectBlur: true);
                await VerifyComboAndFlyoutCase("solid-dark", "dark", "solid", null, expectBlur: false);
                await VerifyComboAndFlyoutCase("motion-off-acrylic", "dark", "acrylic", false, expectBlur: false);
                AppServices.Current.LocalState.Current.UsePureBlackDarkMode = true;
                await VerifyComboAndFlyoutCase("pure-black", "dark", "acrylic", null, expectBlur: false);
                AppServices.Current.LocalState.Current.UsePureBlackDarkMode = false;
                Motion.SetDiagnosticPreference(null);

                // 2b. 强制窗口化 Popup 路径：验证不走 AcrylicBrush，而是 ConfigurableAcrylicBackdrop + 半透明 Tint 面板
                {
                    var st = AppServices.Current.LocalState.Current;
                    st.Theme = "dark";
                    st.BackdropStyle = "acrylic";
                    typeof(MainWindow).GetMethod("ApplyCurrentTheme", Flags)!.Invoke(w, null);
                    await Task.Delay(240);
                    var host = (Grid)root.FindName("PageCacheHost");
                    var border = new Border { Width = 220, Height = 88, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                    var forced = new Microsoft.UI.Xaml.Controls.Primitives.Popup
                    {
                        ShouldConstrainToRootBounds = false,
                        Child = border
                    };
                    host.Children.Add(forced);
                    forced.IsOpen = true;
                    await Task.Delay(260);
                    WindowMaterialPalette.ApplyPopupSurface(border, root);
                    await Task.Delay(80);
                    var constrained = forced.IsConstrainedToRootBounds;
                    var backdrop = forced.SystemBackdrop;
                    var surface = border.Background as SolidColorBrush;
                    checks["windowed-popup-desktop-acrylic"] = constrained == false
                        && backdrop is ConfigurableAcrylicBackdrop { IsConnected: true }
                        && surface is { Color.A: 26 };
                    checks["windowed-popup-not-pure-black"] = surface is null || surface.Color.A < 250 || surface.Color.R + surface.Color.G + surface.Color.B > 30;
                    details["windowedPopup"] = new
                    {
                        constrained,
                        backdrop = backdrop?.GetType().Name,
                        brushType = border.Background?.GetType().Name,
                        alpha = surface?.Color.A,
                        color = surface?.Color.ToString()
                    };
                    var originalUnified = st.UnifiedBackdropSurface;
                    try
                    {
                        foreach (var unified in new[] { true, false })
                        {
                            st.UnifiedBackdropSurface = unified;
                            st.Theme = unified ? "light" : "dark";
                            typeof(MainWindow).GetMethod("ApplyCurrentTheme", Flags)!.Invoke(w, null);
                            await Task.Delay(550);
                            var expectedVeil = WindowSurfaceSpec.Resolve(Core.Models.EffectiveBackdropKind.Acrylic,
                                dark: !unified, unifiedSurface: unified).ShellVeil;
                            checks[$"windowed-live-refresh-{unified}"] = forced.IsOpen &&
                                ReferenceEquals(forced.SystemBackdrop, backdrop) &&
                                backdrop is ConfigurableAcrylicBackdrop { IsConnected: true } &&
                                border.Background is SolidColorBrush plate &&
                                plate.Color == WindowMaterialPalette.ToUiColor(expectedVeil);
                        }
                    }
                    finally { st.UnifiedBackdropSurface = originalUnified; }
                    forced.IsOpen = false;
                    host.Children.Remove(forced);
                    await Task.Delay(120);
                }

                // 3. Task 3: 全客户端 ContentDialog（常规确认框 + 目录弹窗）同步背景材质与单层无叠色验证
                async Task VerifyDialogCase(string caseName, string theme, string style, bool catalog, bool expectBlur, float expectedRadius)
                {
                    var st = AppServices.Current.LocalState.Current;
                    st.Theme = theme;
                    st.BackdropStyle = style;
                    typeof(MainWindow).GetMethod("ApplyCurrentTheme", Flags)!.Invoke(w, null);
                    await Task.Delay(240);

                    ContentDialog dlg = catalog
                        ? new Controls.PlatformCatalogDialog(AppServices.Current)
                        : new ContentDialog { Title = "确认操作", Content = "验证统一模态弹窗背景同步与单层绘制", PrimaryButtonText = "确定", CloseButtonText = "取消" };
                    var showTask = AppServices.Current.Dialogs.ShowCustomDialogAsync(dlg);
                    await Task.Delay(240);

                    var bgEl = FindDescendant<Border>(dlg, b => b.Name == "BackgroundElement");
                    var dlgSpace = FindDescendant<FrameworkElement>(dlg, f => f.Name == "DialogSpace");
                    var dlgSpaceBg = (dlgSpace as Panel)?.Background as SolidColorBrush ?? (dlgSpace as Border)?.Background as SolidColorBrush;
                    // ContentDialog 已统一改走原生 AcrylicBrush；纯色/关闭动效时回退不透明 SolidColorBrush。
                    var dialogAcrylic = bgEl?.Background as AcrylicBrush ?? dlg.Background as AcrylicBrush;
                    var dialogSolid = bgEl?.Background as SolidColorBrush ?? dlg.Background as SolidColorBrush;

                    checks[$"{caseName}-single-layer"] = bgEl is not null
                        && (expectBlur
                            ? dialogAcrylic is { TintOpacity: >= 0.30 and <= 0.46, TintLuminosityOpacity: >= 0.56 and <= 0.74 }
                            : dialogSolid is { Color.A: >= 240 })
                        && (dlgSpaceBg is null || dlgSpaceBg.Color.A == 0);

                    details[caseName] = new
                    {
                        bgBrushType = bgEl?.Background?.GetType().Name,
                        tintOpacity = dialogAcrylic?.TintOpacity,
                        tintLuminosity = dialogAcrylic?.TintLuminosityOpacity,
                        solidAlpha = dialogSolid?.Color.A,
                        dialogSpaceAlpha = dlgSpaceBg?.Color.A
                    };
                    if (caseName is "dialog-confirm-acrylic-dark" or "dialog-confirm-mica-light" or "dialog-catalog-aero-dark")
                    {
                        await CaptureProbeShotAsync(outputPath, w, caseName);
                    }
                    dlg.Hide();
                    await showTask;
                    await Task.Delay(80);
                }

                await VerifyDialogCase("dialog-confirm-acrylic-dark", "dark", "acrylic", catalog: false, expectBlur: true, expectedRadius: 28f);
                await VerifyDialogCase("dialog-confirm-mica-light", "light", "auto", catalog: false, expectBlur: true, expectedRadius: 32f);
                await VerifyDialogCase("dialog-catalog-aero-dark", "dark", "aero", catalog: true, expectBlur: true, expectedRadius: 18f);
                await VerifyDialogCase("dialog-confirm-solid-dark", "dark", "solid", catalog: false, expectBlur: false, expectedRadius: 0f);

                // 4. Task 4 & P2-13: 常驻页面缓存高速无延迟连点 + 规则页延迟渲染不破坏
                w.Vm.NavigateTo("rules");
                await Task.Delay(260);
                var rulesPage = (FrameworkElement)w.ActiveWorkspacePage!;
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

                // 预热全 5 页后验证 10 次连续高速切换：纯缓存页切换极快 (< 50ms) 且仅最后 1 页 Visible
                foreach (var warmup in new[] { "home", "batch", "tasks", "rules", "settings" })
                {
                    w.Vm.NavigateTo(warmup);
                    await Task.Delay(35);
                }
                await Task.Delay(120);
                var navSw = Stopwatch.StartNew();
                foreach (var r in new[] { "home", "batch", "tasks", "rules", "settings", "home", "tasks", "batch", "rules", "tasks" })
                {
                    w.Vm.NavigateTo(r);
                }
                var syncTotalMs = navSw.Elapsed.TotalMilliseconds;
                await Task.Delay(220);
                var visibleCount = pageHost.Children.OfType<Page>().Count(p => p.Visibility == Visibility.Visible);
                checks["task4-rapid-10-hops-instant"] = syncTotalMs < 60.0 && visibleCount == 1 && w.CommittedNavKey == "tasks";
                details["rapidNav10Ms"] = syncTotalMs;

                // 5. P2-14: Always-on light trace ring contains lifecycle & slow/activation marks with ETW off
                var ring = WindowMaterialTrace.SnapshotRecentEntries();
                checks["p2-14-etw-off-ring-populated"] = !WindowMaterialTrace.Log.IsEnabled()
                    && ring.Any(e => e.Contains("op=material-requested"))
                    && ring.Any(e => e.Contains("op=backdrop-config-applied"));
                details["ringCount"] = ring.Length;

                // Exercise a real collection row and its next realized sibling in the same frame.
                Motion.SetDiagnosticPreference(true);
                var tasks = w.Vm.TasksVm;
                var fixtures = Enumerable.Range(1, 4).Select(n => new Core.Models.DownloadTask
                {
                    Id = $"test-{n}", Title = $"Episode {n}", Status = "COMPLETED",
                    CollectionId = "expand-check", CollectionTitle = "Collection", EpisodeIndex = n
                }).Append(new Core.Models.DownloadTask { Id = "after", Title = "Next", Status = "COMPLETED" }).ToArray();
                tasks.UpdateFromTasks(fixtures);
                await Task.Delay(300);
                var group = tasks.VisibleEntries.First(x => x.IsCollection);
                var list = FindDescendant<ItemsRepeater>(w.ActiveWorkspacePage!, x => x.Name == "TasksRepeater")!;
                var row = (FrameworkElement)list.TryGetElement(tasks.VisibleEntries.ToList().IndexOf(group));
                void Toggle() => tasks.ToggleCollectionExpandedCommand.Execute(group);
                Toggle();
                await Task.Delay(90);
                var body = FindDescendant<Border>(row, b => Motion.GetExpanded(b))!;
                var cardVisual = ElementCompositionPreview.GetElementVisual(row);
                checks["collection-plate-clip"] = cardVisual.Clip is Microsoft.UI.Composition.InsetClip;
                Toggle();
                await Task.Delay(65);
                var sibling = list.TryGetElement(1);
                checks["collection-linked-shift"] = sibling is not null && sibling != row &&
                    ElementCompositionPreview.GetElementVisual(sibling).TryGetAnimationController("Translation") is not null;
                Toggle();
                await Task.Delay(380);
                checks["collection-reverse"] = group.IsExpanded && body.Visibility == Visibility.Visible &&
                    cardVisual.Clip is null && ElementCompositionPreview.GetElementVisual(body).Clip is null;
                Toggle();
                await Task.Delay(350);
                checks["collection-collapse"] = !group.IsExpanded && body.Visibility == Visibility.Collapsed &&
                    cardVisual.Clip is null && ElementCompositionPreview.GetElementVisual(body).Opacity == 1f;
                w.Vm.NavigateTo("settings");
                await Task.Delay(320);
                w.Vm.SettingsVm.CurrentCategory = "downloads";
                await Task.Delay(300);
                var panel = (FrameworkElement)w.ActiveWorkspacePage!.FindName("CustomMediaDirectories");
                var original = Motion.GetExpanded(panel);
                foreach (var target in new[] { true, false, true, false })
                {
                    Motion.AnimateExpandedContainer(panel, target);
                    await Task.Delay(85);
                }
                await Task.Delay(300);
                checks["settings-collapse"] = panel.Visibility == Visibility.Collapsed &&
                    ElementCompositionPreview.GetElementVisual(panel).Clip is null;
                Motion.SettleExpandedContainer(panel, original);

                var workspaceHost = (ContentControl)root.FindName("WorkspaceContentHost");
                var navigation = (Grid)root.FindName("MainNavigationHost");
                var titleBar = (Grid)root.FindName("AppTitleBar");
                var overlay = new Grid();
                w.ShowWorkspace(overlay);
                await Task.Delay(300);
                checks["workspace-full-width"] = workspaceHost.Parent == navigation.Parent &&
                    Math.Abs(workspaceHost.ActualWidth - navigation.ActualWidth) < 1 && workspaceHost.ActualWidth > 0 &&
                    workspaceHost.ActualOffset.Y >= titleBar.ActualHeight - 1 && !navigation.IsHitTestVisible &&
                    titleBar.Visibility == Visibility.Visible;
                w.CloseWorkspace();
                checks["workspace-restored"] = navigation.IsHitTestVisible &&
                    workspaceHost.Content is null && workspaceHost.Visibility == Visibility.Collapsed;
                if (Environment.GetEnvironmentVariable("OMNI_MEDIA_FIXTURES") is { Length: > 0 } folder)
                {
                    var services = AppServices.Current;
                    var state = services.LocalState.Current;
                    var mini = (ContentControl)root.FindName("MiniPlayback");
                    bool Covers(FrameworkElement view) =>
                        ReferenceEquals(view, workspaceHost.Content) && view.IsLoaded &&
                        Math.Abs(view.ActualWidth - navigation.ActualWidth) < 2 &&
                        !navigation.IsHitTestVisible && titleBar.Visibility == Visibility.Visible;
                    var entries = new[] { "still.webp", "motion.gif" }.Select(name =>
                        new Controls.NativeImageEntry { Title = name, LocalFilePath = Path.Combine(folder, name) }).ToArray();
                    var gallery = new Controls.NativeImageGalleryView(services, "QA", entries);
                    services.ShowWorkspace(gallery);
                    await Task.Delay(650);
                    checks["image-covers-navigation"] = Covers(gallery);
                    var picture = (Image)gallery.FindName("Picture");
                    var firstImage = picture.Source;
                    typeof(Controls.NativeImageGalleryView).GetMethod("Next_Click", Flags)!
                        .Invoke(gallery, new object[] { gallery, new RoutedEventArgs() });
                    await Task.Delay(550);
                    checks["image-paging"] = firstImage is not null && picture.Source is not null &&
                        picture.Source != firstImage && ((TextBlock)gallery.FindName("CounterText")).Text == "2/2";
                    foreach (var (language, theme, pure) in new[] { ("en", "light", false),
                        ("ja", "dark", true), ("zh-TW", "dark", false), ("zh-CN", "light", false) })
                    {
                        services.Loc.SetLanguage(language);
                        state.Theme = theme;
                        state.UsePureBlackDarkMode = pure;
                        typeof(MainWindow).GetMethod("ApplyCurrentTheme", Flags)!.Invoke(w, null);
                        await Task.Delay(220);
                        var copy = (Button)gallery.FindName("GalleryCopy");
                        checks["image-theme-" + language] = Covers(gallery) &&
                            gallery.ActualTheme == (theme == "dark" ? ElementTheme.Dark : ElementTheme.Light) &&
                            ToolTipService.GetToolTip(copy)?.ToString() == services.Loc.T("复制图片");
                    }
                    w.CloseWorkspace();
                    checks["image-released"] = picture.Source is null;
                    foreach (var name in new[] { "silent.flac", "clip.mp4" })
                    {
                        var file = new Core.Models.DownloadTask { Id = name, Title = name, LocalFilePath = Path.Combine(folder, name) };
                        Controls.PlaybackView.Open(services, new[] { file }, 0);
                        await Task.Delay(750);
                        var player = workspaceHost.Content as Controls.PlaybackView
                            ?? throw new InvalidOperationException("Playback workspace did not open");
                        checks[name + "-covers-navigation"] = Covers(player);
                        w.CloseWorkspace();
                        if (name == "silent.flac")
                        {
                            checks["audio-mini"] = mini.Content is not null && navigation.IsHitTestVisible;
                            typeof(Controls.PlaybackView).GetMethod("Return", Flags)!
                                .Invoke(player, new object[] { player, new RoutedEventArgs() });
                            await Task.Delay(300);
                            checks["audio-return"] = Covers(player) && mini.Content is null;
                            w.CloseWorkspace();
                        }
                        else
                        {
                            var pending = new List<Task> { player.Released };
                            for (int n = 0; n < 3; ++n)
                            {
                                Controls.PlaybackView.Open(services, new[] { file }, 0);
                                if (workspaceHost.Content is Controls.PlaybackView pendingView)
                                    pending.Add(pendingView.Released);
                                await Task.Delay(45);
                                w.CloseWorkspace();
                            }
                            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(8));
                            checks["video-release"] = pending.Count == 4 && pending.All(task => task.IsCompletedSuccessfully);
                        }
                    }
                    // A live dispatcher and valid automation nodes alone do not prove a frame was drawn.
                    var rendered = 0;
                    var restored = 0;
                    for (var cycle = 0; cycle < 3; cycle++)
                    {
                        foreach (var name in new[] { "clip.mp4", "motion.gif", "still.webp", "silent.flac" })
                        {
                            var file = new Core.Models.DownloadTask
                            {
                                Id = name, Title = name, Status = "COMPLETED", LocalFilePath = Path.Combine(folder, name)
                            };
                            await Controls.MediaWindowCoordinator.OpenTaskMediaAsync(services, file);
                            if (workspaceHost.Content is not FrameworkElement current) continue;
                            if (cycle == 1) w.RecoverFromLayoutCycle();
                            await Task.Delay(320);
                            if (!w.WaitingForWorkspaceFrame && Covers(current) &&
                                ElementCompositionPreview.GetElementVisual(workspaceHost).Opacity >= .99f) rendered++;
                            if (current is Controls.PlaybackView playback)
                            {
                                typeof(Controls.PlaybackView).GetMethod("Close", Flags)!.Invoke(playback, null);
                                await playback.Released.WaitAsync(TimeSpan.FromSeconds(8));
                            }
                            else w.CloseWorkspace();
                            if (workspaceHost.Content is null && navigation.IsHitTestVisible &&
                                ((NavigationView)root.FindName("MainNavView")).IsEnabled) restored++;
                        }
                    }
                    details["mediaCycles"] = new { rendered, restored };
                    checks["media-switch-frames"] = rendered == 12;
                    checks["media-switch-input"] = restored == 12;
                    var login = new Controls.WorkspaceLoginPanel("哔哩哔哩");
                    services.ShowWorkspace(login);
                    await Task.Delay(1800);
                    checks["login-covers-navigation"] = Covers(login) &&
                        FindDescendant<WebView2>(login, _ => true) is { ActualWidth: > 0 };
                    w.CloseWorkspace();
                    checks["login-released"] = login.Content is null && navigation.IsHitTestVisible;
                }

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

    private static async Task CaptureProbeShotAsync(string outputPath, Window window, string name)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("OMNI_WAIT_FOR_SNAPSHOT"), "1", StringComparison.Ordinal))
        {
            return;
        }
        var request = outputPath + "-snapshot-request.json";
        File.WriteAllText(request, JsonSerializer.Serialize(new
        {
            name,
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window).ToInt64(),
            pid = Environment.ProcessId
        }));
        for (var n = 0; n < 200 && File.Exists(request); n++)
        {
            await Task.Delay(20);
        }
    }

    private static Microsoft.UI.Xaml.Controls.Primitives.Popup? OwnerPopup(FrameworkElement element)
    {
        DependencyObject? node = element;
        while (node is not null)
        {
            if (node is Microsoft.UI.Xaml.Controls.Primitives.Popup direct) return direct;
            node = VisualTreeHelper.GetParent(node);
        }
        if (element.XamlRoot is null) return null;
        foreach (var candidate in VisualTreeHelper.GetOpenPopupsForXamlRoot(element.XamlRoot))
            if (candidate.Child is { } child && IsWithin(element, child)) return candidate;
        return null;
    }

    private static bool IsWithin(DependencyObject element, DependencyObject root)
    {
        DependencyObject? node = element;
        while (node is not null)
        {
            if (ReferenceEquals(node, root)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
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
