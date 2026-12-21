using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.System;
using Windows.UI;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// 首页视图：链接解析、页内格式选择、图文网格多选、原生看图及内置浏览器辅助调起
/// </summary>
public sealed partial class HomePage : Page, ICachedWorkspacePage
{
    public HomeViewModel Vm => AppServices.Current.MainVm.HomeVm;

    private BrowserAssistWindow? _assistWindow;
    private long _formatVisibilityCallbackToken;
    private bool _vmEventsHooked;
    private bool? _isNarrowLayout;
    private string? _appliedLanguage;
    private int _lastImageToggleIndex = -1;
    private bool _suppressImageSelectionEvents;

    public HomePage()
    {
        InitializeComponent();
        DataContext = Vm;
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;

        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
        AttachVmEvents();
    }

    private void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        if (Motion.IsTransitionGhost(this)) return;
        Vm.SyncCopyFileComponentState();
        AttachVmEvents();
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            try { Bindings.Update(); } catch { }
        }

        SyncRuleSelectorSelection();
        if (Vm.CurrentVideoMetadata is not null) ShowVideoOptions(Vm.CurrentVideoMetadata);
    }

    public void OnCacheActivated(bool isFirstActivation)
    {
        if (isFirstActivation) return;
        Vm.SyncCopyFileComponentState();
        SyncRuleSelectorSelection();
    }

    public void OnNavigationSettled()
    {
        QueueResponsiveLayout();
        _ = Vm.RefreshProfileAccountsAsync();
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            try { Bindings.Update(); } catch { }
            SyncRuleSelectorSelection();
        }
        if (Vm.CurrentVideoMetadata is not null) ShowVideoOptions(Vm.CurrentVideoMetadata);
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        DetachVmEvents();
        if (_formatVisibilityCallbackToken != 0 && FormatOptionsCard is not null)
        {
            FormatOptionsCard.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _formatVisibilityCallbackToken);
            _formatVisibilityCallbackToken = 0;
        }
    }

    private void AttachVmEvents()
    {
        if (_vmEventsHooked) return;
        _vmEventsHooked = true;
        if (_formatVisibilityCallbackToken == 0 && FormatOptionsCard is not null)
        {
            _formatVisibilityCallbackToken = FormatOptionsCard.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnFormatOptionsCardVisibilityChanged);
        }
        Vm.VideoAnalyzedOptionsRequested += Vm_VideoAnalyzedOptionsRequested;
        Vm.PropertyChanged += Vm_PropertyChanged;
        Vm.BuiltInBrowserAssistRequested += Vm_BuiltInBrowserAssistRequested;
        Vm.ImageViewerRequested += Vm_ImageViewerRequested;
        Vm.InputPastedFromClipboard += Vm_InputPastedFromClipboard;
        AppServices.Current.Loc.LanguageChanged += Loc_LanguageChanged;
        AppServices.Current.MainVm.RulesVm.RulesCatalogUpdated += RulesVm_RulesCatalogUpdated;
    }

    private void DetachVmEvents()
    {
        if (!_vmEventsHooked) return;
        _vmEventsHooked = false;
        Vm.VideoAnalyzedOptionsRequested -= Vm_VideoAnalyzedOptionsRequested;
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Vm.BuiltInBrowserAssistRequested -= Vm_BuiltInBrowserAssistRequested;
        Vm.ImageViewerRequested -= Vm_ImageViewerRequested;
        Vm.InputPastedFromClipboard -= Vm_InputPastedFromClipboard;
        AppServices.Current.Loc.LanguageChanged -= Loc_LanguageChanged;
        AppServices.Current.MainVm.RulesVm.RulesCatalogUpdated -= RulesVm_RulesCatalogUpdated;
    }

    private void Vm_InputPastedFromClipboard()
    {
        LinkedMotionCoordinator.PulseTargetArrival(UrlInputBox, "paste");
    }

    private void RulesVm_RulesCatalogUpdated(object? sender, EventArgs e) => SyncRuleSelectorSelection();

    private void SyncRuleSelectorSelection()
    {
        if (HomeRuleSelectorCombo is null || Vm is null) return;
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
        if (HomeRuleSelectorCombo.SelectedIndex != idx)
        {
            HomeRuleSelectorCombo.SelectedIndex = idx;
        }
    }

    private void Loc_LanguageChanged(object? sender, string e)
    {
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        try { Bindings.Update(); } catch { }
        SyncRuleSelectorSelection();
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
        HeroTitleText.FontSize = narrow ? 22 : 28;
        Grid.SetColumnSpan(HeroTitlePanel, 1);

        if (narrow)
        {
            Grid.SetColumnSpan(HomeRulePanel, 2);
            Grid.SetRow(AnalyzeActionBtn, 1);
            Grid.SetColumn(AnalyzeActionBtn, 0);
            Grid.SetColumnSpan(AnalyzeActionBtn, 2);
            AnalyzeActionBtn.Width = w < 320 ? double.NaN : 190;
            AnalyzeActionBtn.HorizontalAlignment = w < 320 ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        }
        else
        {
            Grid.SetColumnSpan(HomeRulePanel, 1);
            Grid.SetRow(AnalyzeActionBtn, 0);
            Grid.SetColumn(AnalyzeActionBtn, 1);
            Grid.SetColumnSpan(AnalyzeActionBtn, 1);
            AnalyzeActionBtn.Width = 190;
            AnalyzeActionBtn.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    public string InlineIconGlyph(bool hasInput) => hasInput ? "\uE711" : "\uE77F";

    public bool CanClickAnalyze(bool hasInput, bool isAnalyzing) => hasInput || isAnalyzing;

    public bool CanClickRuleRun(bool hasInput, bool isAnalyzing) => hasInput && !isAnalyzing;

    private void HomeRuleSelectorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HomeRuleSelectorCombo?.SelectedItem is RuleSelectorChoice choice)
        {
            Vm.SelectedRuleMode = choice.Mode;
            Vm.SelectedRuleId = choice.RuleId;
        }
    }

    public string AnalyzeButtonText(bool isAnalyzing) =>
        isAnalyzing ? Vm.Loc.BtnAnalyzing : Vm.Loc.BtnAnalyze;

    public Visibility IsActionableSettingsError(string action) =>
        action is "accounts" or "network" ? Visibility.Visible : Visibility.Collapsed;

    public bool HasSelectedImages(int count) => count > 0;
    public Visibility NonProfileVisibility(bool isProfile) => isProfile ? Visibility.Collapsed : Visibility.Visible;

    private void UrlInputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        // 仅拦截不带修饰键的回车以触发解析；Shift+Enter 保留原生换行输入。
        var shiftDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var ctrlDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (shiftDown || ctrlDown)
        {
            return;
        }

        e.Handled = true;
        if (!Vm.IsAnalyzing && Vm.HasInput)
        {
            _ = Vm.AnalyzeOrCancelCommand.ExecuteAsync(null);
        }
    }

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(HomeViewModel.CurrentVideoMetadata) && Vm.CurrentVideoMetadata is null)
        {
            if (FormatOptionsHost.Content is FormatSelectorPanel oldPanel)
            {
                oldPanel.SubmitRequested -= SubmitVideoTasks;
            }
            if (FormatOptionsCard.Visibility == Visibility.Collapsed || !Motion.Enabled)
            {
                FormatOptionsHost.Content = null;
            }
        }
    }

    private void OnFormatOptionsCardVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (FormatOptionsCard.Visibility == Visibility.Collapsed && Vm.CurrentVideoMetadata is null)
        {
            FormatOptionsHost.Content = null;
        }
    }

    private void Vm_VideoAnalyzedOptionsRequested(object? sender, VideoMetadata metadata) => ShowVideoOptions(metadata);

    private void ShowVideoOptions(VideoMetadata metadata)
    {
        if (FormatOptionsHost.Content is FormatSelectorPanel current)
        {
            if (ReferenceEquals(current.Metadata, metadata)) return;
            current.SubmitRequested -= SubmitVideoTasks;
        }
        using var timing = new UiHangWatchdog.WorkSample("format-options");
        var panel = new FormatSelectorPanel(AppServices.Current, metadata);
        panel.SubmitRequested += SubmitVideoTasks;
        FormatOptionsHost.Content = panel;
    }

    private void ImageItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is Grid cardRoot && cardRoot.DataContext is SelectableImageItem item)
        {
            ApplyImageCardSelectionVisual(cardRoot, item.IsSelected, animate: false);
        }
    }

    private void ImageItemCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb) return;
        var selected = cb.IsChecked == true;
        DependencyObject? node = cb;
        while (node is not null && node is not Grid { Tag: "ImageCardRoot" })
        {
            node = VisualTreeHelper.GetParent(node);
        }
        if (node is Grid cardRoot)
        {
            ApplyImageCardSelectionVisual(cardRoot, selected, animate: cardRoot.IsLoaded && !_suppressImageSelectionEvents);
        }
        if (_suppressImageSelectionEvents || cb.DataContext is not SelectableImageItem item) return;
        var shiftDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (shiftDown && _lastImageToggleIndex >= 0 && _lastImageToggleIndex != item.Index)
        {
            _suppressImageSelectionEvents = true;
            try
            {
                Vm.SetImageSelectionRange(_lastImageToggleIndex, item.Index, selected);
            }
            finally
            {
                _suppressImageSelectionEvents = false;
            }
        }
        _lastImageToggleIndex = item.Index;
    }

    private void ImageResultCard_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.A) return;
        var ctrlDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrlDown) return;
        var shiftDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (shiftDown) Vm.DeselectAllImagesCommand.Execute(null);
        else Vm.SelectAllImagesCommand.Execute(null);
        e.Handled = true;
    }

    private void ProfileAnimationFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo && combo.SelectedItem is ComboBoxItem { Tag: string tag } && !string.IsNullOrWhiteSpace(tag))
        {
            Vm.ProfileAnimationFormat = tag;
        }
    }

    private static void ApplyImageCardSelectionVisual(Grid cardRoot, bool selected, bool animate)
    {
        var borderOverlay = cardRoot.Children.Count >= 2 ? cardRoot.Children[1] as Border : null;
        FrameworkElement? thumbInner = null;
        if (cardRoot.Children.Count >= 1
            && cardRoot.Children[0] is Border innerCard
            && innerCard.Child is Grid itemGrid
            && itemGrid.Children.Count >= 1
            && itemGrid.Children[0] is Button btn
            && btn.Content is Grid previewGrid)
        {
            thumbInner = previewGrid;
        }

        if (borderOverlay is not null)
        {
            var bv = ElementCompositionPreview.GetElementVisual(borderOverlay);
            var targetOpacity = selected ? 0.65f : 0f;
            if (animate && Motion.Enabled)
            {
                CompositionVectorHelper.AnimateScalar(
                    bv,
                    "Opacity",
                    targetOpacity,
                    Motion.ScaledDuration(selected ? 160 : 120),
                    selected ? MotionProfile.EnterCurve : MotionProfile.FadeOutCurve);
            }
            else
            {
                bv.StopAnimation("Opacity");
                bv.Opacity = targetOpacity;
            }
        }

        if (thumbInner is not null)
        {
            var tv = ElementCompositionPreview.GetElementVisual(thumbInner);
            var w = thumbInner.ActualWidth > 1 ? (float)thumbInner.ActualWidth : 120f;
            var h = thumbInner.ActualHeight > 1 ? (float)thumbInner.ActualHeight : 142f;
            tv.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var targetScale = selected ? new Vector3(0.975f, 0.975f, 1f) : Vector3.One;
            if (animate && Motion.Enabled)
            {
                CompositionVectorHelper.AnimateVector3(
                    tv,
                    "Scale",
                    targetScale,
                    Motion.ScaledDuration(180),
                    MotionProfile.EnterCurve);
            }
            else
            {
                tv.StopAnimation("Scale");
                tv.Scale = targetScale;
            }
        }
    }

    private async void SubmitVideoTasks(FormatSelectorPanel panel, IReadOnlyList<CreateTaskItem> tasks)
    {
        try
        {
            await AppServices.Current.ApiClient.SubmitDownloadTasksAsync(tasks);
            AppServices.Current.MainVm.Notify("已加入 %d 个下载任务", InfoBarSeverity.Success, tasks.Count);
            await AppServices.Current.MainVm.RefreshTasksAsync();
            DispatcherQueue.TryEnqueue(() => LinkedMotionCoordinator.PulseNewTopItems(RecentTasksRepeater, Math.Min(tasks.Count, 3)));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("HomePage.VideoDownload", ex);
            AppServices.Current.MainVm.Notify(ex.Message, InfoBarSeverity.Error);
        }
        finally { panel.SetSubmitting(false); }
    }

    private void Vm_BuiltInBrowserAssistRequested(object? sender, string url)
    {
        if (_assistWindow is not null)
        {
            try
            {
                _assistWindow.ActivateAndNavigateIfNeeded(url);
                return;
            }
            catch
            {
                _assistWindow = null;
            }
        }

        _assistWindow = new BrowserAssistWindow(AppServices.Current, url);
        _assistWindow.Closed += (_, _) => _assistWindow = null;
        _assistWindow.Activate();
    }

    private void Vm_ImageViewerRequested(object? sender, (ImagePost Post, int StartIndex) args)
    {
        var sourceCard = _lastImagePreviewCard is not null && _lastImagePreviewCard.TryGetTarget(out var card) && card.IsLoaded
            ? card
            : null;
        _lastImagePreviewCard = null;
        _ = MediaWindowCoordinator.OpenImagePostAsync(
            AppServices.Current,
            args.Post,
            args.StartIndex,
            sourceCard,
            MediaWindowCoordinator.ExtractLoadedCardThumbnail(sourceCard));
    }

    private void GoRelaySettings_Click(object sender, RoutedEventArgs e) =>
        AppServices.Current.MainVm.NavigateTo("settings", "relay");

    private void GoAllTasks_Click(object sender, RoutedEventArgs e) =>
        AppServices.Current.MainVm.NavigateTo("tasks");

    private void QuickRelayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RelaySite site)
        {
            _ = Vm.OpenRelaySiteWithConfirmAsync(site);
        }
    }

    private void ExportImagesZip_Click(object sender, RoutedEventArgs e) =>
        _ = Vm.DownloadSelectedImagesCommand.ExecuteAsync("zip");

    private void SaveSelectedImages_Click(object sender, RoutedEventArgs e) =>
        _ = Vm.DownloadSelectedImagesCommand.ExecuteAsync("image");

    private WeakReference<FrameworkElement>? _lastImagePreviewCard;

    private void ImagePreviewCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int idx)
        {
            _lastImagePreviewCard = new WeakReference<FrameworkElement>(btn);
            Vm.RequestImageViewer(idx);
        }
    }

    private readonly Core.Services.PointerDragScopeGuard _recentDragGuard = new();

    private void RecentTaskCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is RecentTaskItem item)
        {
            if (!_recentDragGuard.CanTriggerDirectClick(item)) return;
            var cardRoot = FindRecentCardRoot(el);
            var preview = MediaWindowCoordinator.ExtractLoadedCardThumbnail(cardRoot);
            _ = Vm.OpenRecentTaskAsync(item, cardRoot, preview);
        }
    }

    private Border? FindRecentCardRoot(DependencyObject? origin)
    {
        var cur = origin;
        while (cur is not null)
        {
            if (cur is Border border && ReferenceEquals(VisualTreeHelper.GetParent(border), RecentTasksRepeater))
            {
                return border;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void CopyRecentTaskFileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RecentTaskItem item)
        {
            var ok = Vm.CopyRecentTaskFile(item);
            SemanticIconBase.FindDescendant<SemanticCopyIcon>(btn)?.NotifyCopyResult(ok);
        }
    }

    private void CopyRecentTaskPathBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RecentTaskItem item)
        {
            var ok = Vm.CopyRecentTaskFilePath(item);
            SemanticIconBase.FindDescendant<SemanticCopyPathIcon>(btn)?.NotifyCopyResult(ok);
        }
    }

    private async void RecentTaskCard_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        try
        {
            if (sender is not FrameworkElement el || el.Tag is not RecentTaskItem item || !item.CanShowCopyActions)
            {
                args.Cancel = true;
                return;
            }
            _recentDragGuard.RecordDragStarting(item);
            await FileTransferUiHelper.PrepareNativeDragFilesAsync(args, new[] { item.Task }, Vm.IsCopyFileComponentEnabled);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("RecentTaskCard_DragStarting", ex);
        }
    }
}
