using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.Foundation;
using Windows.System;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// 下载任务管理视图
/// </summary>
public sealed partial class TasksPage : Page, ICachedWorkspacePage
{
    public TasksViewModel Vm => AppServices.Current.MainVm.TasksVm;

    // 标题列与操作列的列间距（与 XAML ColumnSpacing 一致）。
    private const double HeaderColumnSpacing = 10;
    // 宽布局下页面左右外边距合计（Margin 24 + 24）。
    private const double WideHorizontalMargin = 48;
    private const double WideTitleFontSize = 28;
    private const double NarrowTitleFontSize = 22;
    // 布局循环防抖带：宽→窄 与 窄→宽 使用不同阈值，避免拉伸窗口时往返。
    private const double HeaderFitSlack = 12;

    private bool? _isNarrowLayout;
    private string? _appliedLanguage;
    private SelectorBarItem[]? _filterItems;
    private double _filterMinWidth;
    private double _filterReserve;
    private double _filterReserveFontSize;
    private bool _filterReserveQueued;
    private bool _headerLayoutQueued;
    private bool _selectorRefreshQueued;
    private double _actionsNaturalWidth = double.NaN;
    private double _titleNaturalWidth = double.NaN;
    private bool _hasInitializedHeaderOnLoad;
    private (bool CanMulti, bool CopyEnabled) _lastHeaderVisibilityState;
    private string _lastFilterReserveSignature = string.Empty;
    private readonly Core.Services.PointerDragScopeGuard _dragScopeGuard = new();

    // 多选模式与复制文件组件解耦：任何状态的任务卡片都可点击切换勾选，因此不再要求 canCopyOrDrag。
    public static bool CanFocusSingleHeader(bool isCompleted, bool showMultiSelectCheck, bool canCopyOrDrag) =>
        isCompleted || showMultiSelectCheck;

    public static bool CanFocusSingleCover(bool isCompleted, bool isFailedOrCancelled, bool showMultiSelectCheck, bool canCopyOrDrag) =>
        isCompleted || isFailedOrCancelled || showMultiSelectCheck;

    public static Visibility BoolToInverseVis(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static string? SingleHeaderToolTip(bool isCompleted, bool showMultiSelectCheck, bool canCopyOrDrag)
    {
        if (showMultiSelectCheck) return AppServices.Current.Loc.T("点击勾选或取消勾选");
        return isCompleted ? AppServices.Current.Loc.T("点击打开或查看；右键显示操作菜单") : null;
    }

    public static string? SingleCoverToolTip(bool isCompleted, bool isFailedOrCancelled, bool showMultiSelectCheck, bool canCopyOrDrag)
    {
        if (showMultiSelectCheck) return AppServices.Current.Loc.T("点击勾选或取消勾选");
        if (isCompleted) return AppServices.Current.Loc.T("点击打开或查看；右键显示操作菜单");
        if (isFailedOrCancelled) return AppServices.Current.Loc.T("点击封面重试下载");
        return null;
    }

    public static string? CollectionCoverToolTip(bool collectionHasCompleted, bool showMultiSelectCheck, bool canCopyOrDrag)
    {
        if (showMultiSelectCheck) return AppServices.Current.Loc.T("点击勾选或取消勾选");
        return AppServices.Current.Loc.T(collectionHasCompleted ? "点击播放首个已完成集" : "点击展开或收起分集明细");
    }

    public static string? CollectionSummaryToolTip(bool showMultiSelectCheck, bool canCopyOrDrag)
    {
        if (showMultiSelectCheck) return AppServices.Current.Loc.T("点击勾选或取消勾选");
        return AppServices.Current.Loc.T("点击展开或收起分集明细");
    }

    public static string? EpisodeRowToolTip(bool isCompleted) =>
        isCompleted ? AppServices.Current.Loc.T("点击打开或查看；右键显示操作菜单") : null;

    public static string ExpandChevron(bool isExpanded) => isExpanded ? "\uE70E" : "\uE70D";

    private SelectorBarItem[] FilterItems => _filterItems ??= new[] { AllFilterItem, ActiveFilterItem, CompletedFilterItem, FailedFilterItem };

    private bool _initializing = true;
    public TasksPage()
    {
        InitializeComponent();
        // The SelectorBar template applies the XAML default during its first load.
        // Hold off VM writes until that default has been reconciled with the cached filter.
        AllFilterItem.IsSelected = Vm.FilterMode == "all";
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        DataContext = Vm;
        Loaded += (_, _) =>
        {
            if (Motion.IsTransitionGhost(this)) return;
            if (_initializing)
            {
                TaskFilterBar.SelectedItem = FilterItems.FirstOrDefault(i => i.Tag as string == Vm.FilterMode) ?? AllFilterItem;
                _initializing = false;
            }
            Vm.SyncCopyFileComponentState();
            AppServices.Current.Loc.LanguageChanged -= OnLanguageChanged;
            AppServices.Current.Loc.LanguageChanged += OnLanguageChanged;
            Vm.PropertyChanged -= OnVmPropertyChanged;
            Vm.PropertyChanged += OnVmPropertyChanged;
            var lang = AppServices.Current.Loc.CurrentLanguage;
            var langChanged = !string.Equals(_appliedLanguage, lang, StringComparison.Ordinal);
            if (langChanged)
            {
                _appliedLanguage = lang;
                Localized.RefreshTree(this);
                try { Bindings.Update(); } catch { }
            }
            var visibilityState = (Vm.CanShowMultiSelectToggle, Vm.IsCopyFileComponentEnabled);
            if (!_hasInitializedHeaderOnLoad || langChanged || visibilityState != _lastHeaderVisibilityState)
            {
                _hasInitializedHeaderOnLoad = true;
                _lastHeaderVisibilityState = visibilityState;
                if (langChanged || _filterMinWidth <= 0)
                {
                    _filterMinWidth = 0;
                    _lastFilterReserveSignature = string.Empty;
                }
                InvalidateHeaderMeasurements();
                RequestHeaderLayout();
            }
            else if (_filterReserveQueued || _filterMinWidth <= 0)
            {
                UpdateFilterItemReserve(_isNarrowLayout == true, allowShrink: false);
            }
        };
        Unloaded += (_, _) =>
        {
            AppServices.Current.Loc.LanguageChanged -= OnLanguageChanged;
            Vm.PropertyChanged -= OnVmPropertyChanged;
        };
    }

    public void OnCacheActivated(bool isFirstActivation)
    {
        RequestHeaderLayout();
        RequestFilterReserveUpdate();
        if (isFirstActivation) return;
        Vm.SyncCopyFileComponentState();
    }

    public void OnNavigationSettled()
    {
        var lang = AppServices.Current.Loc.CurrentLanguage;
        var langChanged = !string.Equals(_appliedLanguage, lang, StringComparison.Ordinal);
        if (langChanged)
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            try { Bindings.Update(); } catch { }
        }
        var visibilityState = (Vm.CanShowMultiSelectToggle, Vm.IsCopyFileComponentEnabled);
        if (langChanged || visibilityState != _lastHeaderVisibilityState)
        {
            _lastHeaderVisibilityState = visibilityState;
            if (langChanged)
            {
                _filterMinWidth = 0;
                _lastFilterReserveSignature = string.Empty;
            }
            InvalidateHeaderMeasurements();
            RequestHeaderLayout();
        }
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        if (!CanLayout) return;
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (string.Equals(_appliedLanguage, lang, StringComparison.Ordinal)) return;
        _appliedLanguage = lang;
        Localized.RefreshTree(this);
        try { Bindings.Update(); } catch { }
        // 文案长度变化会改变标题与操作区自然宽度，布局阈值需重算。
        _filterMinWidth = 0;
        _lastFilterReserveSignature = string.Empty;
        InvalidateHeaderMeasurements();
        RefreshFilterBarSelector();
        RequestHeaderLayout();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!CanLayout) return;
        switch (e.PropertyName)
        {
            case nameof(TasksViewModel.CanShowMultiSelectToggle):
            case nameof(TasksViewModel.IsCopyFileComponentEnabled):
                // 多选开关显隐会改变操作区自然宽度。
                InvalidateHeaderMeasurements();
                RequestHeaderLayout();
                break;
            case nameof(TasksViewModel.AllTabText):
            case nameof(TasksViewModel.ActiveTabText):
            case nameof(TasksViewModel.CompletedTabText):
            case nameof(TasksViewModel.FailedTabText):
                RequestFilterReserveUpdate();
                break;
        }
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) >= 0.5) RequestHeaderLayout();
    }

    /// <summary>
    /// 基于实测自然宽度决定头部布局：宽布局下标题与批量操作同行，
    /// 只有宽度真的够用时才保持；否则操作区下沉到第二行，标题永不被挤压。
    /// </summary>
    private void UpdateResponsiveLayout(double pageWidth)
    {
        if (!CanLayout || pageWidth <= 0) return;
        var actionsWidth = MeasureActionsNaturalWidth();
        var titleWidth = MeasureTitleNaturalWidth(WideTitleFontSize);
        var available = Math.Min(ContentContainer.MaxWidth, pageWidth - WideHorizontalMargin);
        var required = titleWidth + actionsWidth + HeaderColumnSpacing;
        var narrow = _isNarrowLayout switch
        {
            null => available < required,
            true => available < required + HeaderFitSlack,
            false => available < required
        };
        ApplyLayout(narrow, actionsWidth, pageWidth);
        // 拉伸窗口时不重测文案；只有字号/语言变化后的首次计算需要重新预留。
        if (_filterMinWidth == 0) UpdateFilterItemReserve(narrow, allowShrink: true);
    }

    private void ApplyLayout(bool narrow, double actionsWidth, double pageWidth)
    {
        if (_isNarrowLayout != narrow)
        {
            _isNarrowLayout = narrow;
            ContentContainer.Margin = narrow ? new Thickness(14, 10, 14, 20) : new Thickness(24, 18, 24, 24);
            PageTitleText.FontSize = narrow ? NarrowTitleFontSize : WideTitleFontSize;
            var filterPadding = narrow ? new Thickness(6, 7, 6, 5) : new Thickness(12, 10, 12, 7);
            var filterFontSize = narrow ? 13.0 : 14.0;
            foreach (var item in FilterItems)
            {
                item.Padding = filterPadding;
                item.FontSize = filterFontSize;
            }
            Grid.SetRow(HeaderActionsPanel, narrow ? 1 : 0);
            Grid.SetColumn(HeaderActionsPanel, narrow ? 0 : 1);
            Grid.SetColumnSpan(HeaderActionsPanel, narrow ? 2 : 1);
            Grid.SetColumnSpan(HeaderTitlePanel, narrow ? 2 : 1);
            // 字号变化后筛选项的预留宽度需重新测量。
            _filterMinWidth = 0;
            _lastFilterReserveSignature = string.Empty;
            RefreshFilterBarSelector();
        }

        // 自定义 WrapPanel 在有限约束下直接返回可用宽度，若不限制就会在 Auto 列里吃掉整行宽度，
        // 把星号列（标题）挤到 0。这里把它限制为实测单行自然宽度。
        var maxWidth = narrow ? double.PositiveInfinity : Math.Max(0, actionsWidth);
        if (!double.Equals(HeaderActionsPanel.MaxWidth, maxWidth)) HeaderActionsPanel.MaxWidth = maxWidth;
        // Above MaxWidth, an Auto-width ScrollViewer child can still shrink to its
        // empty-state desired width. Give all filters the same bounded workspace width.
        var contentWidth = Math.Max(0, Math.Min(ContentContainer.MaxWidth,
            pageWidth - ContentContainer.Margin.Left - ContentContainer.Margin.Right));
        if (double.IsNaN(ContentContainer.Width) || Math.Abs(ContentContainer.Width - contentWidth) >= 0.5)
            ContentContainer.Width = contentWidth;
    }

    private void InvalidateHeaderMeasurements()
    {
        _actionsNaturalWidth = double.NaN;
        _titleNaturalWidth = double.NaN;
    }

    private bool CanLayout => IsLoaded && Visibility == Visibility.Visible && IsHitTestVisible;

    private void RequestHeaderLayout()
    {
        if (_headerLayoutQueued) return;
        _headerLayoutQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _headerLayoutQueued = false;
            if (CanLayout) UpdateResponsiveLayout(ActualWidth);
        });
    }

    // Natural widths change with text/visibility, not with every resize pixel.
    private double MeasureActionsNaturalWidth()
    {
        if (!double.IsNaN(_actionsNaturalWidth)) return _actionsNaturalWidth;
        // Only detached text is measured. Button chrome and icon slots come from the live style.
        double width = 0;
        foreach (var button in HeaderActionsPanel.Children.OfType<ButtonBase>())
        {
            if (button.Visibility != Visibility.Visible || button.Content is not StackPanel row) continue;
            if (width > 0) width += HeaderActionsPanel.HorizontalSpacing;
            var label = row.Children.OfType<TextBlock>().First();
            var text = new TextBlock { Text = label.Text, FontSize = label.FontSize, FontFamily = label.FontFamily,
                FontWeight = label.FontWeight, CharacterSpacing = label.CharacterSpacing };
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var padding = button.Padding;
            var border = button.BorderThickness;
            var icon = row.Children.OfType<FrameworkElement>().First();
            var natural = Math.Ceiling(text.DesiredSize.Width) + Math.Max(16, icon.DesiredSize.Width) + row.Spacing
                + padding.Left + padding.Right + border.Left + border.Right + 2;
            width += Math.Max(button.MinWidth, natural);
        }
        return _actionsNaturalWidth = Math.Ceiling(width);
    }

    private double MeasureTitleNaturalWidth(double fontSize)
    {
        if (!double.IsNaN(_titleNaturalWidth)) return _titleNaturalWidth;
        // A detached text probe avoids changing the live title font twice per resize.
        var probe = new TextBlock
        {
            Text = PageTitleText.Text, FontSize = fontSize,
            FontFamily = PageTitleText.FontFamily, FontWeight = PageTitleText.FontWeight,
            CharacterSpacing = PageTitleText.CharacterSpacing
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _titleNaturalWidth = Math.Ceiling(probe.DesiredSize.Width + 2);
    }

    /// <summary>
    /// 计数文案变长会推动后续筛选项；给四个项预留同一宽度，
    /// 任务进度刷新计数时整行不再位移。字号/语言变化时才允许变窄，
    /// 计数变化只允许变宽，并且合并到一次调度队列回合。
    /// </summary>
    private void UpdateFilterItemReserve(bool narrow, bool allowShrink)
    {
        if (!CanLayout) return;
        var sig = string.Concat(narrow ? "1|" : "0|", Vm?.AllTabText, "|", Vm?.ActiveTabText, "|", Vm?.CompletedTabText, "|", Vm?.FailedTabText);
        if (!allowShrink && _filterMinWidth > 0 && string.Equals(_lastFilterReserveSignature, sig, StringComparison.Ordinal))
        {
            RefreshFilterBarSelector();
            return;
        }
        _lastFilterReserveSignature = sig;
        var items = FilterItems;
        var widest = 0.0;
        foreach (var item in items)
        {
            var text = new TextBlock { Text = item.Text, FontSize = item.FontSize,
                FontFamily = item.FontFamily, FontWeight = item.FontWeight };
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, text.DesiredSize.Width + item.Padding.Left + item.Padding.Right
                + item.BorderThickness.Left + item.BorderThickness.Right);
        }
        var required = Math.Ceiling(widest + MeasureDigitReserve(narrow ? 13.0 : 14.0));
        if (!allowShrink) required = Math.Max(required, _filterMinWidth);
        _filterMinWidth = required;
        foreach (var item in items)
            if (Math.Abs(item.MinWidth - required) >= 0.5) item.MinWidth = required;
        // MinWidth 生效会整体改变各筛选项宽度（选中项 origin.X 随之位移），
        // 下一布局回合必须无条件重算一次胶囊位置。
        RefreshFilterBarSelector();
    }

    /// <summary>
    /// 合并调度一次筛选栏胶囊对齐：确认本回合 MinWidth/Padding/字号/文字变化已真正 Arrange 完成。
    /// </summary>
    private void RefreshFilterBarSelector()
    {
        if (_selectorRefreshQueued) return;
        _selectorRefreshQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _selectorRefreshQueued = false;
            if (CanLayout) Motion.RefreshAnimatedSelectorBar(TaskFilterBar);
        });
    }

    private void RequestFilterReserveUpdate()
    {
        if (_filterReserveQueued) return;
        _filterReserveQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _filterReserveQueued = false;
            if (CanLayout) UpdateFilterItemReserve(_isNarrowLayout == true, allowShrink: false);
        });
    }

    /// <summary>为计数位数增长预留的宽度（按当前字号测量三位数字）。</summary>
    private double MeasureDigitReserve(double fontSize)
    {
        if (_filterReserve > 0 && Math.Abs(_filterReserveFontSize - fontSize) < 0.01) return _filterReserve;
        var probe = new TextBlock { Text = "000", FontSize = fontSize };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _filterReserveFontSize = fontSize;
        _filterReserve = Math.Ceiling(probe.DesiredSize.Width * 1.1);
        return _filterReserve;
    }

    private void TaskFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        // 滑块由 Motion.AnimatedSelectorBar 统一驱动，这里只负责切换筛选与列表回流动画。
        if (!_initializing && IsLoaded && Vm is not null && sender.SelectedItem is SelectorBarItem item && item.Tag is string mode)
        {
            var beforeY = LinkedMotionCoordinator.CaptureVisibleItemsTopY(TasksRepeater, TasksRepeater);
            Vm.FilterMode = mode;
            if (beforeY.Count > 0)
            {
                DispatcherQueue?.TryEnqueue(() =>
                    LinkedMotionCoordinator.AnimateRepeaterReflow(TasksRepeater, TasksRepeater, beforeY, 0, Core.Services.MotionProfile.DeleteListReflowDuration));
            }
        }
    }

    private static object ResolveSurfaceSource(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            if (fe.Tag is TaskEpisodeViewModel ep) return ep.Task;
            if (fe.Tag is not null) return fe.Tag;
            return fe;
        }
        return sender;
    }

    private bool IsSafeDirectClick(object sender, RoutedEventArgs e, Point? releasePos = null)
    {
        var source = ResolveSurfaceSource(sender, e);
        if (!_dragScopeGuard.CanTriggerDirectClick(source, releasePos?.X, releasePos?.Y))
        {
            return false;
        }
        return !IsOriginatingFromChildControl(e.OriginalSource as DependencyObject, sender as DependencyObject);
    }

    private static bool IsOriginatingFromChildControl(DependencyObject? source, DependencyObject? boundary)
    {
        var cur = source;
        while (cur is not null && !ReferenceEquals(cur, boundary))
        {
            if (cur is ButtonBase) return true;
            if (cur is TextBlock tb && !string.IsNullOrEmpty(tb.SelectedText)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static TaskGroupViewModel? FindAncestorGroup(DependencyObject? origin)
    {
        var cur = origin;
        while (cur is not null)
        {
            if (cur is FrameworkElement fe && fe.DataContext is TaskGroupViewModel g) return g;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void InteractiveSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement el)
        {
            var pt = e.GetCurrentPoint(el);
            var source = ResolveSurfaceSource(sender, e);
            _dragScopeGuard.RecordPointerPressed(pt.PointerId, pt.Position.X, pt.Position.Y, source);
        }
    }

    private void ExecuteSurfaceAction(
        TaskGroupViewModel group,
        TaskCardSurfaceZone zone,
        DownloadTask? episodeTask = null,
        DependencyObject? sourceVisual = null)
    {
        var isCompleted = zone == TaskCardSurfaceZone.EpisodeRow ? (episodeTask?.Status == "COMPLETED") : group.IsCompleted;
        var isFailedOrCancelled = zone == TaskCardSurfaceZone.SingleCover && group.IsFailedOrCancelled;
        var action = OmniDomainLogic.ResolveTaskCardClickAction(
            zone,
            Vm.IsMultiSelectMode,
            group.CanCopyOrDrag,
            isCompleted,
            group.CollectionHasCompleted,
            isFailedOrCancelled);

        switch (action)
        {
            case TaskCardClickAction.ToggleMultiSelect:
                Vm.UpdateGroupSelection(group, !group.IsSelectedForCopy);
                break;
            case TaskCardClickAction.OpenMedia:
            {
                var cardRoot = FindTaskCardRoot(sourceVisual);
                var preview = Controls.MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
                if (zone == TaskCardSurfaceZone.EpisodeRow && episodeTask is not null)
                    _ = Vm.OpenTaskMediaWithCardAsync(episodeTask, cardRoot, preview);
                else
                    _ = Vm.OpenTaskMediaWithCardAsync(group.Primary, cardRoot, preview);
                break;
            }
            case TaskCardClickAction.RetryTask:
                SemanticIconBase.FindDescendant<SemanticRefreshIcon>(sourceVisual)?.TriggerRefreshTurn();
                _ = Vm.RetryTaskCommand.ExecuteAsync(group.Primary);
                break;
            case TaskCardClickAction.OpenCollectionFirstPlayable:
            {
                var cardRoot = FindTaskCardRoot(sourceVisual);
                var preview = Controls.MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
                Vm.OpenCollectionFirstWithCard(group, cardRoot, preview);
                break;
            }
            case TaskCardClickAction.ToggleCollectionExpand:
                Vm.ToggleCollectionExpandedCommand.Execute(group);
                break;
        }
    }

    private void SingleCover_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is TaskGroupViewModel { IsFailedOrCancelled: true } && !Vm.IsMultiSelectMode)
        {
            SemanticIconBase.FindDescendant<SemanticRefreshIcon>(el)?.SetExternalHover(true);
        }
    }

    private void SingleCover_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement el)
        {
            SemanticIconBase.FindDescendant<SemanticRefreshIcon>(el)?.SetExternalHover(false);
        }
    }

    private void SingleCover_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        if (!IsSafeDirectClick(sender, e, e.GetPosition(el))) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.SingleCover, sourceVisual: el);
    }

    private void SingleCover_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.SingleCover, sourceVisual: el);
    }

    private void SingleCardHeader_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        if (!IsSafeDirectClick(sender, e, e.GetPosition(el))) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.SingleHeaderOrCover, sourceVisual: el);
    }

    private void SingleCardHeader_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.SingleHeaderOrCover, sourceVisual: el);
    }

    private void CollectionCover_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        if (!IsSafeDirectClick(sender, e, e.GetPosition(el))) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.CollectionCover, sourceVisual: el);
    }

    private void CollectionCover_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.CollectionCover, sourceVisual: el);
    }

    private void CollectionSummary_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        if (!IsSafeDirectClick(sender, e, e.GetPosition(el))) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.CollectionSummary);
    }

    private void CollectionSummary_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
        if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group) return;
        e.Handled = true;
        ExecuteSurfaceAction(group, TaskCardSurfaceZone.CollectionSummary);
    }

    private void EpisodeRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not TaskEpisodeViewModel ep) return;
        if (!IsSafeDirectClick(sender, e, e.GetPosition(el))) return;
        var parentGroup = FindAncestorGroup(el);
        if (parentGroup is null) return;
        e.Handled = true;
        ExecuteSurfaceAction(parentGroup, TaskCardSurfaceZone.EpisodeRow, ep.Task, sourceVisual: el);
    }

    private void EpisodeRow_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
        if (sender is not FrameworkElement el || el.Tag is not TaskEpisodeViewModel ep) return;
        var parentGroup = FindAncestorGroup(el);
        if (parentGroup is null) return;
        e.Handled = true;
        ExecuteSurfaceAction(parentGroup, TaskCardSurfaceZone.EpisodeRow, ep.Task, sourceVisual: el);
    }

    private static MenuFlyoutItem CreateMenuItem(string text, string glyph, Action onClick)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph }
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    private Button? FindCardTrashButton(DependencyObject? origin)
    {
        var cardRoot = FindTaskCardRoot(origin);
        if (cardRoot is null) return null;
        return FindFirstDescendant<Button>(cardRoot, static b => b.Content is SemanticTrashIcon && b.Visibility == Visibility.Visible)
            ?? FindFirstDescendant<Button>(cardRoot, static b => b.Content is SemanticTrashIcon);
    }

    private static T? FindFirstDescendant<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && predicate(typed)) return typed;
            var nested = FindFirstDescendant(child, predicate);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void SingleCardFlyout_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout) return;
        var anchor = flyout.Target as FrameworkElement;
        var group = anchor?.Tag as TaskGroupViewModel ?? anchor?.DataContext as TaskGroupViewModel;
        flyout.Items.Clear();
        if (group is null) return;

        var loc = AppServices.Current.Loc;
        if (group.IsCompleted)
        {
            var cardRoot = FindTaskCardRoot(anchor);
            var preview = Controls.MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
            flyout.Items.Add(CreateMenuItem(group.PrimaryActionText, group.PrimaryActionGlyph, () => _ = Vm.OpenTaskMediaWithCardAsync(group.Primary, cardRoot, preview)));
            flyout.Items.Add(CreateMenuItem(loc.T("在电脑中定位"), "\uE8B7", () => _ = Vm.LocateFileCommand.ExecuteAsync(group.Primary)));
        }
        if (group.IsFailedOrCancelled)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("重试"), "\uE72C", () => _ = Vm.RetryTaskCommand.ExecuteAsync(group.Primary)));
        }
        if (group.HasError)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("查看详情"), "\uE946", () => _ = Vm.ShowTaskErrorDetailCommand.ExecuteAsync(group.Primary)));
        }
        if (group.IsActive)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("取消"), "\uE711", () => _ = Vm.CancelTaskCommand.ExecuteAsync(group.Primary)));
        }

        if (group.CanShowSingleCopyActions || group.HasTaskUrl)
        {
            if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
            if (group.CanShowSingleCopyActions)
            {
                flyout.Items.Add(CreateMenuItem(loc.T("复制文件"), "\uE8C8", () => Vm.CopyTaskFile(group.Primary)));
                flyout.Items.Add(CreateMenuItem(loc.T("复制文件路径"), "\uE8A5", () => Vm.CopyTaskFilePath(group.Primary)));
            }
            if (group.HasTaskUrl)
            {
                flyout.Items.Add(CreateMenuItem(loc.T("复制视频链接"), "\uE71B", () => Vm.CopyTaskVideoUrl(group.Primary)));
            }
        }

        if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateMenuItem(loc.T("删除"), "\uE74D", () =>
        {
            var trashBtn = FindCardTrashButton(anchor);
            if (trashBtn is not null)
            {
                _ = ExecuteDeleteWithChoreographyAsync(trashBtn, beforeRemove => Vm.DeleteSingleTaskWithChoreographyAsync(group.Primary, beforeRemove));
            }
            else
            {
                _ = Vm.DeleteSingleTaskWithChoreographyAsync(group.Primary, null);
            }
        }));
    }

    private void CollectionCardFlyout_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout) return;
        var anchor = flyout.Target as FrameworkElement;
        var group = anchor?.Tag as TaskGroupViewModel ?? anchor?.DataContext as TaskGroupViewModel;
        flyout.Items.Clear();
        if (group is null) return;

        var loc = AppServices.Current.Loc;
        if (group.CollectionHasCompleted)
        {
            var cardRoot = FindTaskCardRoot(anchor);
            var preview = Controls.MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
            flyout.Items.Add(CreateMenuItem(group.CollectionPlayText, group.PrimaryActionGlyph, () => Vm.OpenCollectionFirstWithCard(group, cardRoot, preview)));
        }
        flyout.Items.Add(CreateMenuItem(group.CollectionExpandText, ExpandChevron(group.IsExpanded), () => Vm.ToggleCollectionExpandedCommand.Execute(group)));
        if (group.CollectionHasFailed)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("重试失败集"), "\uE72C", () => _ = Vm.RetryCollectionFailedCommand.ExecuteAsync(group)));
        }
        if (group.CollectionHasActive)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("取消未完成集"), "\uE711", () => _ = Vm.CancelCollectionActiveCommand.ExecuteAsync(group)));
        }

        if (group.CanShowCollectionCopyActions || group.HasTaskUrl)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            if (group.CanShowCollectionCopyActions)
            {
                flyout.Items.Add(CreateMenuItem(loc.T("复制文件"), "\uE8C8", () => Vm.CopyCollectionFiles(group)));
                flyout.Items.Add(CreateMenuItem(loc.T("复制文件路径"), "\uE8A5", () => Vm.CopyCollectionFilePaths(group)));
            }
            if (group.HasTaskUrl)
            {
                flyout.Items.Add(CreateMenuItem(loc.T("复制视频链接"), "\uE71B", () => Vm.CopyTaskVideoUrl(group.Primary)));
            }
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateMenuItem(loc.T("删除合集"), "\uE74D", () =>
        {
            var trashBtn = FindCardTrashButton(anchor);
            if (trashBtn is not null)
            {
                _ = ExecuteDeleteWithChoreographyAsync(trashBtn, beforeRemove => Vm.DeleteCollectionWithChoreographyAsync(group, beforeRemove));
            }
            else
            {
                _ = Vm.DeleteCollectionWithChoreographyAsync(group, null);
            }
        }));
    }

    private void EpisodeFlyout_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout) return;
        var anchor = flyout.Target as FrameworkElement;
        var ep = anchor?.Tag as TaskEpisodeViewModel ?? anchor?.DataContext as TaskEpisodeViewModel;
        flyout.Items.Clear();
        if (ep is null) return;

        var loc = AppServices.Current.Loc;
        if (ep.IsCompleted)
        {
            var cardRoot = FindTaskCardRoot(anchor);
            var preview = Controls.MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
            flyout.Items.Add(CreateMenuItem(ep.ActionText, OmniDomainLogic.TaskViewActionGlyph(ep.Task), () => _ = Vm.OpenTaskMediaWithCardAsync(ep.Task, cardRoot, preview)));
            flyout.Items.Add(CreateMenuItem(loc.T("在电脑中定位"), "\uE8B7", () => _ = Vm.LocateFileCommand.ExecuteAsync(ep.Task)));
        }
        if (ep.IsFailedOrCancelled)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("重试"), "\uE72C", () => _ = Vm.RetryTaskCommand.ExecuteAsync(ep.Task)));
        }
        if (ep.IsActive)
        {
            flyout.Items.Add(CreateMenuItem(loc.T("取消"), "\uE711", () => _ = Vm.CancelTaskCommand.ExecuteAsync(ep.Task)));
        }

        if (ep.CanShowEpisodeCopyActions || ep.HasTaskUrl)
        {
            if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
            if (ep.CanShowEpisodeCopyActions)
            {
                flyout.Items.Add(CreateMenuItem(loc.T("复制文件"), "\uE8C8", () => Vm.CopyTaskFile(ep.Task)));
                flyout.Items.Add(CreateMenuItem(loc.T("复制文件路径"), "\uE8A5", () => Vm.CopyTaskFilePath(ep.Task)));
            }
            if (ep.HasTaskUrl)
            {
                flyout.Items.Add(CreateMenuItem(loc.T("复制视频链接"), "\uE71B", () => Vm.CopyTaskVideoUrl(ep.Task)));
            }
        }
    }

    private void PlayTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) _ = Vm.PlayTaskCommand.ExecuteAsync(t);
    }

    private void LocateTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) _ = Vm.LocateFileCommand.ExecuteAsync(t);
    }

    private void RetryTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) _ = Vm.RetryTaskCommand.ExecuteAsync(t);
    }

    private void CancelTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) _ = Vm.CancelTaskCommand.ExecuteAsync(t);
    }

    private void DeleteSingleTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t)
        {
            _ = ExecuteDeleteWithChoreographyAsync(
                btn,
                beforeRemove => Vm.DeleteSingleTaskWithChoreographyAsync(t, beforeRemove));
        }
    }

    private void ShowTaskErrorBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) _ = Vm.ShowTaskErrorDetailCommand.ExecuteAsync(t);
    }

    private void ToggleCollectionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is HyperlinkButton btn && btn.Tag is TaskGroupViewModel g) Vm.ToggleCollectionExpandedCommand.Execute(g);
    }

    private void PlayFirstCollectionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TaskGroupViewModel g)
        {
            var cardRoot = FindTaskCardRoot(btn);
            var preview = Controls.MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
            Vm.OpenCollectionFirstWithCard(g, cardRoot, preview);
        }
    }

    private void CancelCollectionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TaskGroupViewModel g) _ = Vm.CancelCollectionActiveCommand.ExecuteAsync(g);
    }

    private void RetryCollectionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TaskGroupViewModel g) _ = Vm.RetryCollectionFailedCommand.ExecuteAsync(g);
    }

    private void DeleteCollectionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TaskGroupViewModel g)
        {
            _ = ExecuteDeleteWithChoreographyAsync(
                btn,
                beforeRemove => Vm.DeleteCollectionWithChoreographyAsync(g, beforeRemove));
        }
    }

    private async Task ExecuteDeleteWithChoreographyAsync(
        Button triggerBtn,
        Func<Func<string, Task<Action<object>?>>, Task<bool>> invokeDeleteAsync)
    {
        var trashIcon = triggerBtn.Content as SemanticTrashIcon;
        var cardRoot = FindTaskCardRoot(triggerBtn);
        trashIcon?.OpenWideForDelete();

        var launched = false;
        try
        {
            await invokeDeleteAsync(async _ =>
            {
                var capture = await LivingDeleteChoreography.PrepareAfterRealDeleteAsync(cardRoot, triggerBtn, TasksRepeater);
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
            // 若用户取消确认框、后端失败、或处于 Off 降级未接管代理，自然闭合桶盖并归位
            if (!launched)
            {
                trashIcon?.CloseLid();
            }
        }
    }

    private Border? FindTaskCardRoot(DependencyObject? origin)
    {
        var cur = origin;
        while (cur is not null)
        {
            if (cur is Border border && ReferenceEquals(VisualTreeHelper.GetParent(border), TasksRepeater))
            {
                return border;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

#if PERFORMANCE_PROBE
    internal ItemsRepeater? ProbeRepeater => TasksRepeater;
#endif

    private void GroupSelectCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is TaskGroupViewModel g)
        {
            Vm.UpdateGroupSelection(g, cb.IsChecked == true);
        }
    }

    private void CopySelectedFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            var ok = Vm.ExecuteCopySelectedFiles();
            SemanticIconBase.FindDescendant<SemanticCopyIcon>(btn)?.NotifyCopyResult(ok);
        }
    }

    private void CopySelectedPathsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            var ok = Vm.ExecuteCopySelectedFilePaths();
            SemanticIconBase.FindDescendant<SemanticCopyPathIcon>(btn)?.NotifyCopyResult(ok);
        }
    }

    private void CopyTaskFileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t)
        {
            var ok = Vm.CopyTaskFile(t);
            SemanticIconBase.FindDescendant<SemanticCopyIcon>(btn)?.NotifyCopyResult(ok);
        }
    }

    private void CopyTaskPathBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) Vm.CopyTaskFilePath(t);
    }

    private void CopyCollectionFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TaskGroupViewModel g)
        {
            var ok = Vm.CopyCollectionFiles(g);
            SemanticIconBase.FindDescendant<SemanticCopyIcon>(btn)?.NotifyCopyResult(ok);
        }
    }

    private void CopyCollectionPathsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TaskGroupViewModel g) Vm.CopyCollectionFilePaths(g);
    }

    private void CopyTaskUrlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DownloadTask t) Vm.CopyTaskVideoUrl(t);
    }

    private async void TaskCard_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        try
        {
            if (sender is not FrameworkElement el || el.Tag is not TaskGroupViewModel group || !group.CanCopyOrDrag)
            {
                args.Cancel = true;
                return;
            }
            _dragScopeGuard.RecordDragStarting(group);
            await FileTransferUiHelper.PrepareNativeDragFilesAsync(args, Vm.ResolveDragTasks(group), Vm.IsCopyFileComponentEnabled);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("TaskCard_DragStarting", ex);
        }
    }

    private async void EpisodeRow_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        try
        {
            if (sender is not FrameworkElement el || el.Tag is not DownloadTask task || task.Status != "COMPLETED")
            {
                args.Cancel = true;
                return;
            }
            // 分集行交互容器的 Tag 是 TaskEpisodeViewModel（或底层 Task），按两级检查拦截同集误点即可
            _dragScopeGuard.RecordDragStarting(task);
            await FileTransferUiHelper.PrepareNativeDragFilesAsync(args, new[] { task }, Vm.IsCopyFileComponentEnabled);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("EpisodeRow_DragStarting", ex);
        }
    }
}
