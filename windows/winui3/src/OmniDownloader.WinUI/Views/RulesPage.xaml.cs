using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// Omni Download Rules 自定义规则管理页：列表排序、可视化与 JSON 双编辑器、 dry-run 测试与审计记录
/// </summary>
public sealed partial class RulesPage : Page, ICachedWorkspacePage
{
    public RulesViewModel Vm => AppServices.Current.MainVm.RulesVm;

    private bool _syncingCombos;
    private bool _suppressRuleToggle;
    private bool? _isNarrowLayout;
    private string? _appliedLanguage;
    private int _sectionSwapGen;
    private int _editorModeGen;
    private DispatcherQueueTimer? _editorArriveTimer;
    private readonly Dictionary<Border, (RuleListItemVm Item, PropertyChangedEventHandler Handler)> _ruleWatchers = new();

    public RulesPage()
    {
        InitializeComponent();
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        DataContext = Vm;
        Loaded += RulesPage_Loaded;
        Unloaded += RulesPage_Unloaded;
    }

    private void RulesPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (Motion.IsTransitionGhost(this)) return;
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Vm.PropertyChanged += Vm_PropertyChanged;
        Vm.SaveRuleCompleted -= OnSaveRuleCompleted;
        Vm.SaveRuleCompleted += OnSaveRuleCompleted;
        Vm.RulesImported -= OnRulesImported;
        Vm.RulesImported += OnRulesImported;
        AppServices.Current.Loc.LanguageChanged -= Loc_LanguageChanged;
        AppServices.Current.Loc.LanguageChanged += Loc_LanguageChanged;
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            try { Bindings.Update(); } catch { }
        }
        SyncEditorMode(immediate: true);
        SyncCombosFromVm();
    }

    public void OnCacheActivated(bool isFirstActivation)
    {
        if (isFirstActivation) return;
        SyncCombosFromVm();
    }

    public void OnNavigationSettled()
    {
        QueueResponsiveLayout();
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            SyncCombosFromVm();
            try { Bindings.Update(); } catch { }
        }
        if (IsLoaded && AppServices.Current.MainVm.IsRouteCurrent(AppServices.Current.MainVm.RouteEpoch, "rules"))
        {
            _ = Vm.LoadOverviewIfStaleAsync();
        }
    }

    private void RulesPage_Unloaded(object sender, RoutedEventArgs e)
    {
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Vm.SaveRuleCompleted -= OnSaveRuleCompleted;
        Vm.RulesImported -= OnRulesImported;
        AppServices.Current.Loc.LanguageChanged -= Loc_LanguageChanged;
        if (_editorArriveTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= EditorArriveTimer_Tick;
            _editorArriveTimer = null;
        }
        foreach (var entry in _ruleWatchers.Values)
        {
            entry.Item.PropertyChanged -= entry.Handler;
        }
        _ruleWatchers.Clear();
    }

    private void OnRulesImported()
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            LinkedMotionCoordinator.PulseTargetArrival(RulesListCard, "import-rules");
            LinkedMotionCoordinator.PulseNewTopItems(RulesListRepeater, maxCount: 2);
        });
    }

    private void OnSaveRuleCompleted(bool success)
    {
        SemanticIconBase.FindDescendant<SemanticSaveIcon>(RuleEditorCard)?.NotifySaveResult(success);
    }

    private void Loc_LanguageChanged(object? sender, string e)
    {
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (string.Equals(_appliedLanguage, lang, StringComparison.Ordinal)) return;
        _appliedLanguage = lang;
        Localized.RefreshTree(this);
        SyncCombosFromVm();
        try { Bindings.Update(); } catch { }
    }

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RulesViewModel.IsJsonMode))
        {
            SyncEditorMode(immediate: !IsLoaded);
            return;
        }
        if (e.PropertyName == nameof(RulesViewModel.EditRuleId))
        {
            RefreshActiveRuleIndicators(animate: IsLoaded);
            return;
        }
        if (e.PropertyName is nameof(RulesViewModel.EditUrlMatchMode)
            or nameof(RulesViewModel.EditCollectionMode)
            or nameof(RulesViewModel.EditDownloadMode)
            or nameof(RulesViewModel.EditQualityStrategy)
            or nameof(RulesViewModel.EditQualityCodec)
            or nameof(RulesViewModel.EditQualityDynamicRange)
            or nameof(RulesViewModel.EditQualityContainer)
            or nameof(RulesViewModel.EditAudioFormat)
            or nameof(RulesViewModel.EditQualityFallback)
            or nameof(RulesViewModel.EditDuplicatePolicy)
            or nameof(RulesViewModel.EditExecutionAction))
        {
            SyncCombosFromVm();
        }
    }

    private void SyncEditorMode(bool immediate)
    {
        if (VisualEditorPanel is null || JsonEditorPanel is null) return;
        var incoming = Vm.IsJsonMode ? (FrameworkElement)JsonEditorPanel : VisualEditorPanel;
        var gen = ++_editorModeGen;
        PanelTransitionHelper.SwapViewsDirectional(
            gen,
            () => _editorModeGen,
            incoming,
            new FrameworkElement[] { VisualEditorPanel, JsonEditorPanel },
            forward: Vm.IsJsonMode,
            shiftX: 14f,
            outMs: 130,
            inMs: 220,
            immediate: immediate);
    }

    private void RulesListRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Border cardRoot || cardRoot.DataContext is not RuleListItemVm item) return;
        DetachRuleWatcher(cardRoot);

        ApplyRuleActiveIndicator(cardRoot, string.Equals(item.Id, Vm.EditRuleId, StringComparison.Ordinal) && !string.IsNullOrEmpty(Vm.EditRuleId), animate: false);
        ApplyRuleEnabledOpacity(cardRoot, item.IsEnabled, animate: false);

        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(RuleListItemVm.IsEnabled))
            {
                ApplyRuleEnabledOpacity(cardRoot, item.IsEnabled, animate: cardRoot.IsLoaded);
            }
        };
        item.PropertyChanged += handler;
        _ruleWatchers[cardRoot] = (item, handler);
    }

    private void RulesListRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is Border cardRoot) DetachRuleWatcher(cardRoot);
    }

    private void DetachRuleWatcher(Border cardRoot)
    {
        if (_ruleWatchers.Remove(cardRoot, out var entry))
        {
            entry.Item.PropertyChanged -= entry.Handler;
        }
    }

    private void RefreshActiveRuleIndicators(bool animate)
    {
        if (RulesListRepeater is null) return;
        for (var i = 0; i < Vm.Rules.Count; i++)
        {
            if (RulesListRepeater.TryGetElement(i) is not Border cardRoot || cardRoot.DataContext is not RuleListItemVm item) continue;
            var active = string.Equals(item.Id, Vm.EditRuleId, StringComparison.Ordinal) && !string.IsNullOrEmpty(Vm.EditRuleId);
            ApplyRuleActiveIndicator(cardRoot, active, animate);
        }
    }

    private static void ApplyRuleActiveIndicator(Border cardRoot, bool active, bool animate)
    {
        if (PanelTransitionHelper.FindDescendantByTag(cardRoot, "ActiveEditBar") is not { } bar) return;
        var visual = ElementCompositionPreview.GetElementVisual(bar);
        var target = active ? 0.90f : 0f;
        if (animate && Motion.Enabled)
        {
            CompositionVectorHelper.AnimateScalar(
                visual,
                "Opacity",
                target,
                Motion.ScaledDuration(active ? 160 : 120),
                active ? MotionProfile.EnterCurve : MotionProfile.FadeOutCurve);
        }
        else
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = target;
        }
    }

    private static void ApplyRuleEnabledOpacity(Border cardRoot, bool enabled, bool animate)
    {
        if (PanelTransitionHelper.FindDescendantByTag(cardRoot, "RuleContentHost") is not { } content) return;
        var visual = ElementCompositionPreview.GetElementVisual(content);
        var target = enabled ? 1.0f : 0.52f;
        if (animate && Motion.Enabled)
        {
            CompositionVectorHelper.AnimateScalar(visual, "Opacity", target, Motion.ScaledDuration(180), MotionProfile.EnterCurve);
        }
        else
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = target;
        }
    }

    private void TriggerEditorScrollArrivalPulse()
    {
        if (!Motion.Enabled || RuleEditorCard is null) return;
        if (_editorArriveTimer is null)
        {
            _editorArriveTimer = DispatcherQueue.CreateTimer();
            _editorArriveTimer.Interval = TimeSpan.FromMilliseconds(140);
            _editorArriveTimer.IsRepeating = false;
            _editorArriveTimer.Tick += EditorArriveTimer_Tick;
        }
        _editorArriveTimer.Stop();
        _editorArriveTimer.Start();
    }

    private void EditorArriveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (IsLoaded && RuleEditorCard is not null)
        {
            Motion.TriggerTopHairlineSweep(RuleEditorCard, durationMs: 320, monochrome: true);
        }
    }

    private bool _responsiveQueued;
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) >= 0.5) QueueResponsiveLayout();
    }

    private void QueueResponsiveLayout()
    {
        if (_responsiveQueued) return;
        _responsiveQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _responsiveQueued = false;
            if (IsLoaded && Visibility == Visibility.Visible && IsHitTestVisible && ActualWidth > 0)
                ApplyResponsiveWidth(ActualWidth);
        });
    }

    private void ApplyResponsiveWidth(double w)
    {
        var narrow = _isNarrowLayout switch
        {
            null => w < 460,
            true => w <= 476,
            false => w < 448
        };
        if (_isNarrowLayout == narrow) return;
        _isNarrowLayout = narrow;

        ContentContainer.Margin = narrow ? new Thickness(14, 10, 14, 20) : new Thickness(24, 18, 24, 24);
        PageTitleText.FontSize = narrow ? 22 : 28;
        Grid.SetRow(HeaderActionsPanel, narrow ? 1 : 0);
        Grid.SetColumn(HeaderActionsPanel, narrow ? 0 : 1);
    }

    private void SyncCombosFromVm()
    {
        _syncingCombos = true;
        try
        {
            SelectTag(UrlMatchModeCombo, Vm.EditUrlMatchMode);
            SelectTag(CollectionModeCombo, Vm.EditCollectionMode);
            SelectTag(RuleDownloadModeCombo, Vm.EditDownloadMode);
            SelectTag(RuleQualityStrategyCombo, Vm.EditQualityStrategy);
            SelectTag(RuleCodecCombo, Vm.EditQualityCodec);
            SelectTag(RuleDynamicRangeCombo, Vm.EditQualityDynamicRange);
            SelectTag(RuleContainerCombo, Vm.EditQualityContainer);
            SelectTag(RuleAudioFormatCombo, Vm.EditAudioFormat);
            SelectTag(RuleFallbackCombo, Vm.EditQualityFallback);
            SelectTag(RuleDuplicateCombo, Vm.EditDuplicatePolicy);
            SelectTag(RuleExecutionCombo, Vm.EditExecutionAction);
        }
        finally
        {
            _syncingCombos = false;
        }
    }

    private static void SelectTag(ComboBox combo, string tag)
    {
        if (combo is null) return;
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    public bool NotBusy(bool busy) => !busy;

    public InfoBarSeverity JsonMsgSeverity(bool isError) => isError ? InfoBarSeverity.Error : InfoBarSeverity.Success;

    public string FormatDedupSummary(int count) => AppServices.Current.Loc.T("跨入口去重索引中当前记录共 %d 条（自动屏蔽重复触发）", count);

    private string _lastSectionTag = "rules";

    private static int ResolveSectionIndex(string tag) => tag switch
    {
        "test" => 1,
        "logs" => 2,
        _ => 0
    };

    private void RulesSectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "rules";
        var panelTest = PanelTest ?? (tag == "test" ? FindName("PanelTest") as StackPanel : null);
        var panelLogs = PanelLogs ?? (tag == "logs" ? FindName("PanelLogs") as StackPanel : null);

        if (tag == "logs") _ = Vm.LoadOverviewIfStaleAsync();

        if (Content is ScrollViewer viewer) Motion.ReleaseScrollReserve(viewer);
        var oldIndex = ResolveSectionIndex(_lastSectionTag);
        var newIndex = ResolveSectionIndex(tag);
        var dir = Math.Sign(newIndex - oldIndex);
        var immediate = !IsLoaded || dir == 0;
        _lastSectionTag = tag;

        FrameworkElement incoming = tag switch
        {
            "test" when panelTest is not null => panelTest,
            "logs" when panelLogs is not null => panelLogs,
            _ => PanelRules
        };
        var views = new List<FrameworkElement>(3) { PanelRules };
        if (panelTest is not null) views.Add(panelTest);
        if (panelLogs is not null) views.Add(panelLogs);

        var gen = ++_sectionSwapGen;
        PanelTransitionHelper.SwapViewsDirectional(
            gen,
            () => _sectionSwapGen,
            incoming,
            views,
            forward: dir >= 0,
            shiftX: dir == 0 ? 0f : 18f,
            outMs: 130,
            inMs: 220,
            immediate: immediate);
    }

    private void NewRuleScroll_Click(object sender, RoutedEventArgs e)
    {
        RulesSectionBar.SelectedItem = SectionRulesItem;
        RuleEditorCard.StartBringIntoView();
        TriggerEditorScrollArrivalPulse();
    }

    private void ClipboardPolicyField_Changed(object sender, RoutedEventArgs e) => _ = Vm.PersistRulePolicyAsync();

    private void ApproveConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cid) _ = Vm.ApproveConfirmationAsync(cid);
    }

    private void DismissConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cid) _ = Vm.DismissConfirmationAsync(cid);
    }

    private void AdvancedRuleFieldsToggle_Changed(object sender, RoutedEventArgs e)
    {
        var open = AdvancedRuleFieldsToggle.IsChecked == true;
        if (AdvancedRuleFieldsPanel is not null)
        {
            Motion.SetExpanded(AdvancedRuleFieldsPanel, open);
        }
        if (AdvancedRuleFieldsToggleText is not null)
        {
            AdvancedRuleFieldsToggleText.Text = AppServices.Current.Loc.T(open ? "收起高级筛选选项" : "展开合集与归档高级选项");
        }
    }

    private void RuleEnabledSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingCombos || _suppressRuleToggle) return;
        if (sender is ToggleSwitch ts && ts.Tag is RuleListItemVm item && ts.IsOn != item.IsEnabled)
        {
            _suppressRuleToggle = true;
            try { _ = Vm.ToggleRuleEnabledAsync(item, ts.IsOn); }
            finally { _suppressRuleToggle = false; }
        }
    }

    private void MoveRuleUpBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is RuleListItemVm item) _ = ReorderRuleWithReflowAsync(item, -1);
    }

    private void MoveRuleDownBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is RuleListItemVm item) _ = ReorderRuleWithReflowAsync(item, 1);
    }

    private async Task ReorderRuleWithReflowAsync(RuleListItemVm item, int delta)
    {
        var beforeY = LinkedMotionCoordinator.CaptureVisibleItemsTopY(RulesListRepeater, RulesListRepeater);
        var moved = await Vm.MoveRuleOrderAsync(item, delta);
        if (moved && beforeY.Count > 0)
        {
            DispatcherQueue?.TryEnqueue(() =>
                LinkedMotionCoordinator.AnimateRepeaterReflow(RulesListRepeater, RulesListRepeater, beforeY, 0, Core.Services.MotionProfile.DeleteListReflowDuration));
        }
    }

    private void EditRuleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is RuleListItemVm item)
        {
            Vm.LoadRuleIntoEditor(item.Rule);
            SyncCombosFromVm();
            var hasAdvanced = !string.IsNullOrWhiteSpace(Vm.EditTitleRegex)
                || Vm.EditMinDurationSec > 0
                || Vm.EditMaxDurationSec > 0
                || Vm.EditCollectionMode != "all"
                || !string.IsNullOrWhiteSpace(Vm.EditCollectionEpisodes)
                || Vm.EditSkipDownloaded
                || !string.IsNullOrWhiteSpace(Vm.EditCollectionIncludeKw)
                || !string.IsNullOrWhiteSpace(Vm.EditCollectionExcludeKw);
            if (hasAdvanced && AdvancedRuleFieldsToggle is not null)
            {
                AdvancedRuleFieldsToggle.IsChecked = true;
            }
            RuleEditorCard.StartBringIntoView();
            TriggerEditorScrollArrivalPulse();
        }
    }

    private void DuplicateRuleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is RuleListItemVm item) _ = Vm.DuplicateRuleAsync(item);
    }

    private void DeleteRuleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is RuleListItemVm item) _ = Vm.DeleteRuleAsync(item);
    }

    private void SyncFormToJsonBtn_Click(object sender, RoutedEventArgs e)
    {
        Vm.SyncVisualFormToJson();
        _ = Vm.ValidateEditorJsonAsync();
    }

    private static string? SelectedTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    private void UrlMatchModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(UrlMatchModeCombo) is string t) Vm.EditUrlMatchMode = t;
    }

    private void CollectionModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(CollectionModeCombo) is string t) Vm.EditCollectionMode = t;
    }

    private void RuleDownloadModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleDownloadModeCombo) is string t) Vm.EditDownloadMode = t;
    }

    private void RuleQualityStrategyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleQualityStrategyCombo) is string t) Vm.EditQualityStrategy = t;
    }

    private void RuleCodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleCodecCombo) is string t) Vm.EditQualityCodec = t;
    }

    private void RuleDynamicRangeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleDynamicRangeCombo) is string t) Vm.EditQualityDynamicRange = t;
    }

    private void RuleContainerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleContainerCombo) is string t) Vm.EditQualityContainer = t;
    }

    private void RuleAudioFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleAudioFormatCombo) is string t) Vm.EditAudioFormat = t;
    }

    private void RuleFallbackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleFallbackCombo) is string t) Vm.EditQualityFallback = t;
    }

    private void RuleDuplicateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleDuplicateCombo) is string t) Vm.EditDuplicatePolicy = t;
    }

    private void RuleExecutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCombos && SelectedTag(RuleExecutionCombo) is string t) Vm.EditExecutionAction = t;
    }

    private void TestTriggerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedTag(TestTriggerCombo) is string t) Vm.TestTrigger = t;
    }
}
