using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// 批量下载页视图
/// </summary>
public sealed partial class BatchPage : Page, ICachedWorkspacePage
{
    public BatchViewModel Vm => AppServices.Current.MainVm.BatchVm;

    private bool? _isNarrowLayout;
    private bool _langHooked;
    private string? _appliedLanguage;
    private readonly Dictionary<string, bool> _wasRunningByJobId = new(StringComparer.Ordinal);

    public BatchPage()
    {
        InitializeComponent();
        DataContext = Vm;
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        Loaded += BatchPage_Loaded;
        Unloaded += BatchPage_Unloaded;
    }

    private void BatchPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (Motion.IsTransitionGhost(this)) return;
        if (!_langHooked)
        {
            _langHooked = true;
            AppServices.Current.Loc.LanguageChanged += Loc_LanguageChanged;
            AppServices.Current.MainVm.RulesVm.RulesCatalogUpdated += RulesVm_RulesCatalogUpdated;
            Vm.InputPastedFromClipboard += OnInputPasted;
            Vm.DraftLinksImported += OnDraftLinksImported;
        }
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            RefreshLocalizedTexts();
            try { Bindings.Update(); } catch { }
        }
        SyncRuleSelectorSelection();
    }

    public void OnCacheActivated(bool isFirstActivation)
    {
        if (isFirstActivation) return;
        SyncRuleSelectorSelection();
    }

    public void OnNavigationSettled()
    {
        QueueResponsiveLayout();
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            RefreshLocalizedTexts();
            try { Bindings.Update(); } catch { }
            SyncRuleSelectorSelection();
        }
        if (IsLoaded && AppServices.Current.MainVm.IsRouteCurrent(AppServices.Current.MainVm.RouteEpoch, "batch"))
        {
            _ = Vm.RefreshBatchesIfVisibleAsync(force: false);
        }
    }

    private void BatchPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_langHooked)
        {
            _langHooked = false;
            AppServices.Current.Loc.LanguageChanged -= Loc_LanguageChanged;
            AppServices.Current.MainVm.RulesVm.RulesCatalogUpdated -= RulesVm_RulesCatalogUpdated;
            Vm.InputPastedFromClipboard -= OnInputPasted;
            Vm.DraftLinksImported -= OnDraftLinksImported;
        }
        _wasRunningByJobId.Clear();
    }

    private void BatchJobsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Border card || card.DataContext is not BatchJobViewItem item) return;
        var id = item.Job.Id;
        var running = item.IsRunning;
        var hadPrev = _wasRunningByJobId.TryGetValue(id, out var wasRunning);
        _wasRunningByJobId[id] = running;

        if (hadPrev && wasRunning && !running && !item.HasRetryable && card.IsLoaded)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (!card.IsLoaded || card.DataContext is not BatchJobViewItem live || !string.Equals(live.Job.Id, id, StringComparison.Ordinal) || live.IsRunning)
                {
                    return;
                }
                Motion.TriggerTopHairlineSweep(card, durationMs: 320, monochrome: true);
                if (PanelTransitionHelper.FindDescendantByTag(card, "BatchStatusBadge") is { } badge)
                {
                    PanelTransitionHelper.PlayCompactMicroSpringBounce(badge, 0.84f);
                }
            });
        }
    }

    private void OnInputPasted() => LinkedMotionCoordinator.PulseTargetArrival(BatchRawBox, "paste");

    private void OnDraftLinksImported()
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            LinkedMotionCoordinator.PulseTargetArrival(DraftLinksBorder, "import-txt");
            LinkedMotionCoordinator.PulseNewTopItems(DraftLinksRepeater, maxCount: 4);
        });
    }

    private void RulesVm_RulesCatalogUpdated(object? sender, EventArgs e) => SyncRuleSelectorSelection();

    private void SyncRuleSelectorSelection()
    {
        if (BatchRuleCombo is null || Vm is null) return;
        Vm.EnsureValidRuleSelection();
        var choices = Vm.QuickRuleChoices;
        if (choices.Count == 0) return;

        var idx = -1;
        for (var i = 0; i < choices.Count; i++)
        {
            if (string.Equals(choices[i].Mode, Vm.SelectedRuleMode, StringComparison.Ordinal) &&
                string.Equals(choices[i].RuleId, Vm.SelectedRuleId, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0)
        {
            idx = 0;
            Vm.SelectedRuleMode = choices[0].Mode;
            Vm.SelectedRuleId = choices[0].RuleId;
        }
        if (BatchRuleCombo.SelectedIndex != idx)
        {
            BatchRuleCombo.SelectedIndex = idx;
        }
    }

    private void Loc_LanguageChanged(object? sender, string e)
    {
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        RefreshLocalizedTexts();
        try { Bindings.Update(); } catch { }
        SyncRuleSelectorSelection();
    }

    private void RefreshLocalizedTexts()
    {
        if (BatchRawBox is not null)
        {
            BatchRawBox.PlaceholderText = AppServices.Current.Loc.T(Vm.IsManualMode
                ? "粘贴单条链接..."
                : "粘贴包含多个视频或图文链接的分享文本，每批最多 100 条...");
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
    }

    public string AddButtonLabel(bool isManual) => AppServices.Current.Loc.T(isManual ? "添加链接" : "识别并添加");

    public bool NotSubmitting(bool submitting) => !submitting;

    private void InputModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (Vm is null) return;
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string;
        if (tag == "manual") Vm.SetManualModeCommand.Execute(null);
        else Vm.SetSmartModeCommand.Execute(null);

        if (BatchRawBox is not null)
        {
            BatchRawBox.PlaceholderText = AppServices.Current.Loc.T(tag == "manual"
                ? "粘贴单条链接..."
                : "粘贴包含多个视频或图文链接的分享文本，每批最多 100 条...");
        }
    }

    private void BatchTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Localized.IsRefreshingSelection) return;
        if (Vm is not null && BatchTypeCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            Vm.SelectedDownloadType = tag;
        }
    }

    private void BatchAudioCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Localized.IsRefreshingSelection) return;
        if (Vm is not null && BatchAudioCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            Vm.SelectedAudioFormat = tag;
        }
    }

    private void BatchRuleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not null && BatchRuleCombo?.SelectedItem is Core.Models.RuleSelectorChoice choice)
        {
            Vm.SelectedRuleMode = choice.Mode;
            Vm.SelectedRuleId = choice.RuleId;
        }
    }

    private void RemoveDraftBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            var beforeY = LinkedMotionCoordinator.CaptureVisibleItemsTopY(DraftLinksRepeater, DraftLinksRepeater);
            Vm.RemoveDraftLinkCommand.Execute(url);
            if (beforeY.Count > 0)
            {
                DispatcherQueue?.TryEnqueue(() => LinkedMotionCoordinator.AnimateRepeaterReflow(DraftLinksRepeater, DraftLinksRepeater, beforeY, 0, Core.Services.MotionProfile.DeleteListReflowDuration));
            }
        }
    }

    private void ToggleBatchExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is HyperlinkButton btn && btn.Tag is BatchJobViewItem item)
        {
            Vm.ToggleBatchExpandedCommand.Execute(item);
        }
    }

    private void CancelBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string jobId)
        {
            _ = Vm.CancelBatchJobCommand.ExecuteAsync(jobId);
        }
    }

    private void RetryBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string jobId)
        {
            _ = Vm.RetryBatchJobCommand.ExecuteAsync(jobId);
        }
    }

    private void SendSingleAnalyzeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            Vm.SendRowToSingleAnalyzeCommand.Execute(url);
        }
    }

    private void CopyBatchLinksBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is BatchJobViewItem item)
        {
            var copied = Vm.CopyBatchLinksText(item);
            SemanticIconBase.FindDescendant<SemanticCopyIcon>(btn)?.NotifyCopyResult(copied);
        }
    }

    private void CopySingleBatchLinkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            var copied = Vm.CopySingleRowLink(url);
            SemanticIconBase.FindDescendant<SemanticCopyIcon>(btn)?.NotifyCopyResult(copied);
        }
    }

    private void DeleteBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is BatchJobViewItem item)
        {
            _ = ExecuteDeleteWithChoreographyAsync(
                btn,
                beforeRemove => Vm.DeleteBatchJobWithChoreographyAsync(item, beforeRemove));
        }
    }

    private async Task ExecuteDeleteWithChoreographyAsync(
        Button triggerBtn,
        Func<Func<string, Task<Action<object>?>>, Task<bool>> invokeDeleteAsync)
    {
        var trashIcon = triggerBtn.Content as SemanticTrashIcon;
        var cardRoot = FindBatchCardRoot(triggerBtn);
        trashIcon?.OpenWideForDelete();

        var launched = false;
        try
        {
            await invokeDeleteAsync(async _ =>
            {
                var capture = await LivingDeleteChoreography.PrepareAfterRealDeleteAsync(cardRoot, triggerBtn, BatchJobsRepeater);
                if (capture is null) return null;
                return source =>
                {
                    launched = true;
                    LivingDeleteChoreography.Launch(capture, source);
                };
            });
        }
        finally
        {
            if (!launched)
            {
                trashIcon?.CloseLid();
            }
        }
    }

    private Border? FindBatchCardRoot(DependencyObject? origin)
    {
        var cur = origin;
        while (cur is not null)
        {
            if (cur is Border border && ReferenceEquals(VisualTreeHelper.GetParent(border), BatchJobsRepeater))
            {
                return border;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }
}
