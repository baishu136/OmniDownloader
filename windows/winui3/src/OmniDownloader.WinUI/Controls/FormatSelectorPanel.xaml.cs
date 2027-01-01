using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Controls;

// Selection can precede template creation. Store it on the tile and apply it to
// XAML properties so the first layout pass and later template changes agree.
internal sealed partial class FormatTileButton : Button
{
    private readonly Border _badge;
    private bool _selected;
    private Border? _outline;
    private Border? _tint;
    private readonly PointerEventHandler _pressedHandler;
    private readonly PointerEventHandler _releasedHandler;

    internal FormatTileButton(Border badge, bool selected)
    {
        _badge = badge;
        _selected = selected;
        _pressedHandler = (_, _) => AnimatePressScale(pressed: true);
        _releasedHandler = (_, _) => AnimatePressScale(pressed: false);
        AddHandler(UIElement.PointerPressedEvent, _pressedHandler, true);
        AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, true);
        AddHandler(UIElement.PointerCanceledEvent, _releasedHandler, true);
        AddHandler(UIElement.PointerCaptureLostEvent, _releasedHandler, true);
        Unloaded += OnTileUnloaded;
    }

    private void OnTileUnloaded(object sender, RoutedEventArgs e)
    {
        RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
        RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
        RemoveHandler(UIElement.PointerCanceledEvent, _releasedHandler);
        RemoveHandler(UIElement.PointerCaptureLostEvent, _releasedHandler);
        Unloaded -= OnTileUnloaded;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(this);
            v.StopAnimation("Scale");
            v.Scale = Vector3.One;
        }
        catch { }
    }

    private void AnimatePressScale(bool pressed)
    {
        if (!IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(this);
            var w = ActualWidth > 1 ? (float)ActualWidth : 120f;
            var h = ActualHeight > 1 ? (float)ActualHeight : 64f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            CompositionVectorHelper.AnimateVector3(
                v,
                "Scale",
                pressed ? new Vector3(0.975f, 0.975f, 1f) : Vector3.One,
                Motion.ScaledDuration(MotionProfile.FormatTilePressDuration),
                MotionProfile.EnterCurve);
        }
        catch { }
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _outline = GetTemplateChild("SelectionBorder") as Border;
        _tint = GetTemplateChild("SelectedTint") as Border;
        ApplySelection(animate: false);
    }

    internal void SetSelected(bool selected, bool animate)
    {
        if (_selected == selected) return;
        _selected = selected;
        ApplySelection(animate && IsLoaded);
    }

    private void ApplySelection(bool animate)
    {
        var canAnimate = animate && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        var targetOpacity = _selected ? 1f : 0f;
        void Show(UIElement? layer, int fullMs)
        {
            if (layer is null) return;
            try
            {
                var lv = ElementCompositionPreview.GetElementVisual(layer);
                if (!canAnimate)
                {
                    lv.StopAnimation("Opacity");
                    lv.Opacity = targetOpacity;
                    return;
                }
                CompositionVectorHelper.AnimateScalar(
                    lv,
                    "Opacity",
                    targetOpacity,
                    Motion.ScaledDuration(fullMs),
                    _selected ? MotionProfile.EnterCurve : MotionProfile.FadeOutCurve);
            }
            catch { }
        }

        Show(_outline, MotionProfile.FormatTileSelectionDuration);
        Show(_tint, MotionProfile.FormatTileSelectionDuration);
        Show(_badge, _selected ? 140 : MotionProfile.FormatTileBadgeExitDuration);

        var visual = ElementCompositionPreview.GetElementVisual(_badge);
        var small = new Vector3(0.72f, 0.72f, 1f);
        if (!canAnimate)
        {
            visual.StopAnimation("Scale");
            visual.Scale = _selected ? Vector3.One : small;
            return;
        }

        visual.CenterPoint = new Vector3((float)_badge.ActualWidth * 0.5f, (float)_badge.ActualHeight * 0.5f, 0f);
        if (_selected)
        {
            using var spring = visual.Compositor.CreateSpringVector3Animation();
            spring.DampingRatio = 0.76f;
            spring.Period = TimeSpan.FromMilliseconds(Math.Max(28, Motion.ScaledDuration(44)));
            spring.FinalValue = Vector3.One;
            spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Scale", spring);
        }
        else
        {
            CompositionVectorHelper.AnimateVector3(
                visual,
                "Scale",
                small,
                Motion.ScaledDuration(MotionProfile.FormatTileBadgeExitDuration),
                MotionProfile.FadeOutCurve);
        }
    }
}

/// <summary>
/// 原生 WinUI 3 页内格式与画质选择器：顶部右侧控制封面保存，三栏并排下拉管理模式/策略/容器，多列方格卡片展示分辨率、格式与体积
/// </summary>
public sealed partial class FormatSelectorPanel : UserControl
{
    private readonly AppServices _services;
    private readonly VideoMetadata _metadata;

    private int _selectedPartIndex;
    private string? _partsLanguage;
    private bool _isCollectionMode;
    private readonly HashSet<int> _selectedEpisodes = new();
    private string _downloadType = "VIDEO_WITH_AUDIO";
    private string _selectedFormatId = "best";
    private string _audioFormat = "mp3";
    private string _selectedCollectionRuleMode = "auto";
    private string _selectedCollectionRuleId = string.Empty;
    private bool _suppressSelectionEvents;
    private bool _isClosed;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _probeCts;
    private long _probeEpoch;
    private readonly Dictionary<string, TextBlock> _tileSizeTexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProbeFormatSizeResponse> _probeCache = new(StringComparer.Ordinal);

    private double _currentTileWidth = 172;
    private int _currentLayoutMode = -1;
    private bool? _isCompactHeader;
    private int _lastModePanelIndex = -1;
    private int _sizeBadgeGen;
    private CompositionScopedBatch? _sizeBadgeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _sizeBadgeCompleted;
    private EventHandler<object>? _coverFlipLayoutHandler;
    private readonly List<(Grid Row, WrapPanel? Badges, double ResolutionWidth)> _formatHeaders = new();

    /// <summary>
    /// 关联的视频解析结果元数据
    /// </summary>
    public VideoMetadata Metadata => _metadata;

    /// <summary>
    /// 用户确认提交后生成的待入队任务列表；若为单独保存封面则为单条 COVER 任务
    /// </summary>
    public event Action<FormatSelectorPanel, IReadOnlyList<CreateTaskItem>>? SubmitRequested;

    private bool _submitting;
    private bool _canSubmit = true;
    private int _modeSwapGen;
    private bool IsPrimaryButtonEnabled { set { _canSubmit = value; PrimaryAction.IsEnabled = value && !_submitting; } }
    private string PrimaryButtonText { set => PrimaryActionLabel.Text = value; }
    private string SecondaryButtonText
    {
        set { SecondaryAction.Content = value; SecondaryAction.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible; }
    }

    public void SetSubmitting(bool value)
    {
        _submitting = value;
        PrimaryAction.IsEnabled = !value && _canSubmit;
        SecondaryAction.IsEnabled = !value;
        SaveCoverDirectBtn.IsEnabled = !value;
    }

    private void RequestSubmit(IReadOnlyList<CreateTaskItem> tasks)
    {
        if (_submitting || tasks.Count == 0 || SubmitRequested is null) return;
        SetSubmitting(true);
        SubmitRequested.Invoke(this, tasks);
    }

    public FormatSelectorPanel(AppServices services, VideoMetadata metadata)
    {
        _services = services;
        _metadata = metadata;
        InitializeComponent();

        for (var i = 0; i < metadata.MultiMediaList.Count; i++)
        {
            _selectedEpisodes.Add(i);
        }

        _selectedPartIndex = ResolveInitialPartIndex(metadata);

        _suppressSelectionEvents = true;
        try
        {
            var first = CurrentMedia();
            var isAudioOnly = !first.IsGif && first.AvailableVideoFormats.Count == 0 && first.AvailableAudioFormats.Count > 0;
            _downloadType = first.IsGif ? "GIF" : (isAudioOnly ? "AUDIO_ONLY" : "VIDEO_WITH_AUDIO");
            _selectedFormatId = first.AvailableVideoFormats.FirstOrDefault()?.FormatId
                ?? first.AvailableAudioFormats.FirstOrDefault()?.FormatId
                ?? string.Empty;

            foreach (var item in DownloadTypeCombo.Items.OfType<ComboBoxItem>())
            {
                var tag = item.Tag as string;
                item.IsEnabled = !isAudioOnly || tag == "AUDIO_ONLY";
            }
            SelectComboByTag(DownloadTypeCombo, _downloadType, fallbackIndex: 0);
            ContainerCombo.SelectedIndex = 0;
            CollectionRuleCombo.ItemsSource = _services.MainVm.RulesVm.CollectionRuleChoices;
            if (CollectionRuleCombo.Items.Count > 0) CollectionRuleCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        var renderedLanguage = _services.Loc.CurrentLanguage;
        var hasRenderedInitial = false;
        Loaded += (_, _) =>
        {
            _isClosed = false;
            _services.Loc.LanguageChanged -= OnLanguageChanged;
            _services.Loc.LanguageChanged += OnLanguageChanged;
            _services.MainVm.RulesVm.RulesCatalogUpdated -= OnRulesCatalogUpdated;
            _services.MainVm.RulesVm.RulesCatalogUpdated += OnRulesCatalogUpdated;
            SyncCollectionRuleSelection();
            ApplyResponsiveLayout(ActualWidth);

            var currentLang = _services.Loc.CurrentLanguage;
            if (!string.Equals(renderedLanguage, currentLang, StringComparison.Ordinal))
            {
                renderedLanguage = currentLang;
                Localized.RefreshTree(this);
                RenderMetadata();
                hasRenderedInitial = true;
            }
            else if (!hasRenderedInitial)
            {
                RenderMetadata();
                hasRenderedInitial = true;
            }
        };
        Unloaded += (_, _) =>
        {
            _services.Loc.LanguageChanged -= OnLanguageChanged;
            _services.MainVm.RulesVm.RulesCatalogUpdated -= OnRulesCatalogUpdated;
            _isClosed = true;
            _thumbCts?.Cancel();
            _thumbCts?.Dispose();
            _thumbCts = null;
            _probeCts?.Cancel();
            _probeCts?.Dispose();
            _probeCts = null;
            _sizeBadgeGen++;
            CancelSizeBadgeBatch();
            DetachCoverFlipHandler();
        };

        RenderMetadata();
        hasRenderedInitial = true;
    }

    private void OnRulesCatalogUpdated(object? sender, EventArgs e) => SyncCollectionRuleSelection();

    private void CollectionRuleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (CollectionRuleCombo?.SelectedItem is RuleSelectorChoice choice)
        {
            _selectedCollectionRuleMode = choice.Mode;
            _selectedCollectionRuleId = choice.RuleId;
        }
    }

    private void SyncCollectionRuleSelection()
    {
        if (CollectionRuleCombo is null) return;
        var choices = _services.MainVm.RulesVm.CollectionRuleChoices;
        if (choices.Count == 0) return;

        var mode = _selectedCollectionRuleMode;
        var ruleId = _selectedCollectionRuleId;
        if (!_services.MainVm.RulesVm.TryValidateAndNormalizeRuleSelection(ref mode, ref ruleId, out _, RuleCategories.Collection))
        {
            _selectedCollectionRuleMode = mode;
            _selectedCollectionRuleId = ruleId;
        }

        var idx = -1;
        for (var i = 0; i < choices.Count; i++)
        {
            if (string.Equals(choices[i].Mode, _selectedCollectionRuleMode, StringComparison.Ordinal) &&
                string.Equals(choices[i].RuleId, _selectedCollectionRuleId, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0)
        {
            idx = 0;
            _selectedCollectionRuleMode = choices[0].Mode;
            _selectedCollectionRuleId = choices[0].RuleId;
        }
        _suppressSelectionEvents = true;
        try
        {
            if (CollectionRuleCombo.SelectedIndex != idx)
            {
                CollectionRuleCombo.SelectedIndex = idx;
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag, int fallbackIndex = 0)
    {
        var items = combo.Items.OfType<ComboBoxItem>().ToList();
        var idx = items.FindIndex(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
        combo.SelectedIndex = idx >= 0 ? idx : fallbackIndex;
    }

    private void FormatSelectorPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;

        // 1. 摘要头右侧封面控制区：宽窗口居右列，窄窗口折至第二行
        var compactHeader = _isCompactHeader switch
        {
            null => width < 500,
            true => width <= 516,
            false => width < 484
        };
        if (_isCompactHeader != compactHeader)
        {
            Point? beforePos = null;
            var canFlip = IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && CoverActionPanel.Visibility == Visibility.Visible;
            if (canFlip)
            {
                try { beforePos = CoverActionPanel.TransformToVisual(this).TransformPoint(new Point(0, 0)); }
                catch { beforePos = null; }
            }
            _isCompactHeader = compactHeader;
            if (compactHeader)
            {
                Grid.SetRow(CoverActionPanel, 1);
                Grid.SetColumn(CoverActionPanel, 0);
                Grid.SetColumnSpan(CoverActionPanel, 3);
                CoverActionPanel.Orientation = Orientation.Horizontal;
                CoverActionPanel.Spacing = 10;
                CoverActionPanel.HorizontalAlignment = HorizontalAlignment.Left;
                SaveCoverDirectBtn.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                Grid.SetRow(CoverActionPanel, 0);
                Grid.SetColumn(CoverActionPanel, 2);
                Grid.SetColumnSpan(CoverActionPanel, 1);
                CoverActionPanel.Orientation = Orientation.Vertical;
                CoverActionPanel.Spacing = 4;
                CoverActionPanel.HorizontalAlignment = HorizontalAlignment.Right;
                SaveCoverDirectBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            if (beforePos is { } startPt)
            {
                ScheduleCoverActionFlip(startPt);
            }
        }

        // 2. 双栏并排下拉：>=400 单行 2 列；<400 两行竖排
        var layoutMode = width >= 400 ? 0 : 1;
        if (_currentLayoutMode != layoutMode)
        {
            _currentLayoutMode = layoutMode;
            if (layoutMode == 0)
            {
                SetGridPlacement(DownloadTypeCombo, 0, 0, 1);
                SetGridPlacement(ContainerCombo, 0, 1, 1);
            }
            else
            {
                SetGridPlacement(DownloadTypeCombo, 0, 0, 2);
                SetGridPlacement(ContainerCombo, 1, 0, 2);
            }
        }

        // 3. 同步调整现有视频流方格宽度
        var (_, tileWidth) = OmniDomainLogic.ComputeFormatGridColumnsAndTileWidth(FormatGridMeasureWidth(width), VideoFormatGrid.HorizontalSpacing);
        if (Math.Abs(tileWidth - _currentTileWidth) >= 1)
        {
            _currentTileWidth = tileWidth;
            foreach (var child in VideoFormatGrid.Children)
            {
                if (child is Button btn && btn.Tag is string)
                {
                    btn.Width = tileWidth;
                }
            }
            UpdateFormatHeaders();
        }
    }

    private static void SetGridPlacement(FrameworkElement element, int row, int column, int columnSpan)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetColumnSpan(element, columnSpan);
    }

    private double FormatGridMeasureWidth(double arrangedWidth)
    {
        // Layout rounding can make ActualWidth wider than the measure constraint
        // (observed at 175% DPI). Otherwise Measure wraps a row which Arrange
        // then puts back on one line, leaving an empty row above the actions.
        var measuredWidth = VideoFormatGrid.DesiredSize.Width;
        return measuredWidth > 0 && double.IsFinite(measuredWidth)
            ? Math.Min(arrangedWidth, measuredWidth) : arrangedWidth;
    }

    private void OnLanguageChanged(object? sender, string language)
    {
        RenderMetadata();
    }

    private VideoMetadata CurrentMedia() =>
        _metadata.MultiMediaList.Count > 0 && _selectedPartIndex < _metadata.MultiMediaList.Count
            ? _metadata.MultiMediaList[_selectedPartIndex]
            : _metadata;

    private void RenderMetadata()
    {
        if (_isClosed) return;
        var media = CurrentMedia();
        var title = string.IsNullOrWhiteSpace(media.Title) ? _metadata.Title : media.Title;
        var rawSite = string.IsNullOrWhiteSpace(media.SiteName) ? _metadata.SiteName : media.SiteName;
        MediaTitleText.Text = rawSite == "网络直链" && title == "中转视频" ? _services.Loc.T("中转视频") : title;
        SiteBadgeText.Text = _services.Loc.T(rawSite);
        GifBadge.Visibility = media.IsGif ? Visibility.Visible : Visibility.Collapsed;
        SetBadgeVisible(GifBadge, media.IsGif);

        var author = string.IsNullOrWhiteSpace(media.Author) ? _metadata.Author : media.Author;
        if (author is "中转直链" or "小红书作者" or "快手创作者") author = _services.Loc.T(author);
        DurationAuthorText.Text = string.Join(" · ", new[] { media.DurationText, author }.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (rawSite == "哔哩哔哩")
        {
            var acct = string.IsNullOrWhiteSpace(media.AccountName) ? _services.Loc.T("未验证") : media.AccountName;
            BiliAccessText.Text = _services.Loc.T("当前账号：%s · 访问状态：%s", acct, media.AccessState);
            SetBadgeVisible(BiliAccessText, true);
        }
        else
        {
            SetBadgeVisible(BiliAccessText, false);
        }

        var hasMulti = _metadata.MultiMediaList.Count > 1;
        CollectionSection.Visibility = hasMulti ? Visibility.Visible : Visibility.Collapsed;
        if (hasMulti)
        {
            CollectionModeItem.Text = _services.Loc.T("下载合集 (%d)", _metadata.MultiMediaList.Count);
            SinglePartsPrompt.Text = _services.Loc.T(_metadata.SiteName == "哔哩哔哩"
                ? "点击切换当前预览与下载的分P/分集："
                : "点击切换当前预览与独立下载的视频：");
            if (_partsLanguage != _services.Loc.CurrentLanguage)
            {
                _partsLanguage = _services.Loc.CurrentLanguage;
                foreach (var chip in RealizedButtons(SinglePartsChipsPanel))
                    SetPartLabel(chip, (int)chip.Tag);
            }
            SinglePartsChipsPanel.ItemsSource ??= _metadata.MultiMediaList;
            UpdateEpisodesCountText();
        }

        var isAudioOnly = !media.IsGif && media.AvailableVideoFormats.Count == 0 && media.AvailableAudioFormats.Count > 0;
        ThumbPlaceholderIcon.Glyph = media.IsGif ? "\uEB9F" : (isAudioOnly ? "\uE8D6" : "\uE714");
        UpdateDownloadTypeUi();
        RenderVideoFormats(media.AvailableVideoFormats);
        UpdateActionButtonsText();
        TriggerSelectedFormatProbeIfNeeded();

        var thumbUrl = string.IsNullOrWhiteSpace(media.ThumbnailUrl) ? _metadata.ThumbnailUrl : media.ThumbnailUrl;
        SetBadgeVisible(CoverActionPanel, !string.IsNullOrWhiteSpace(thumbUrl));
        _ = LoadThumbnailAsync(thumbUrl);
    }

    private void SetBadgeVisible(UIElement element, bool visible)
    {
        if (IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            Motion.SetVisible(element, visible, Motion.ScaledDuration(MotionProfile.Transient), 4);
        }
        else
        {
            Motion.SetImmediateVisibility(element, visible);
        }
    }

    private void ScheduleCoverActionFlip(Point beforePos)
    {
        DetachCoverFlipHandler();
        _coverFlipLayoutHandler = (_, _) =>
        {
            DetachCoverFlipHandler();
            if (_isClosed || !IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
            try
            {
                var afterPos = CoverActionPanel.TransformToVisual(this).TransformPoint(new Point(0, 0));
                var dx = (float)(beforePos.X - afterPos.X);
                var dy = (float)(beforePos.Y - afterPos.Y);
                if (Math.Abs(dx) < 1f && Math.Abs(dy) < 1f) return;
                ElementCompositionPreview.SetIsTranslationEnabled(CoverActionPanel, true);
                var cv = ElementCompositionPreview.GetElementVisual(CoverActionPanel);
                cv.StopAnimation("Translation");
                cv.Properties.InsertVector3("Translation", new Vector3(dx, dy, 0f));
                CompositionVectorHelper.AnimateVector3(
                    cv,
                    "Translation",
                    Vector3.Zero,
                    Motion.ScaledDuration(MotionProfile.FormatPanelFlipDuration),
                    MotionProfile.EnterCurve);
            }
            catch { }
        };
        LayoutUpdated += _coverFlipLayoutHandler;
    }

    private void DetachCoverFlipHandler()
    {
        if (_coverFlipLayoutHandler is not null)
        {
            LayoutUpdated -= _coverFlipLayoutHandler;
            _coverFlipLayoutHandler = null;
        }
    }

    private void CancelSizeBadgeBatch()
    {
        var batch = _sizeBadgeBatch;
        var completed = _sizeBadgeCompleted;
        _sizeBadgeBatch = null;
        _sizeBadgeCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
    }

    private void SetEstimatedSizeBadgeVisible(bool visible)
    {
        CancelSizeBadgeBatch();
        var gen = ++_sizeBadgeGen;
        var v = ElementCompositionPreview.GetElementVisual(EstimatedTotalSizeBadge);
        var w = EstimatedTotalSizeBadge.ActualWidth > 1 ? (float)EstimatedTotalSizeBadge.ActualWidth : 120f;
        var h = EstimatedTotalSizeBadge.ActualHeight > 1 ? (float)EstimatedTotalSizeBadge.ActualHeight : 28f;
        v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

        if (!IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Scale");
            v.Opacity = visible ? 1f : 0f;
            v.Scale = Vector3.One;
            EstimatedTotalSizeBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var dur = Motion.ScaledDuration(MotionProfile.SizeBadgeDuration);
        if (visible)
        {
            var fromHidden = EstimatedTotalSizeBadge.Visibility != Visibility.Visible;
            EstimatedTotalSizeBadge.Visibility = Visibility.Visible;
            if (fromHidden)
            {
                v.StopAnimation("Opacity");
                v.StopAnimation("Scale");
                v.Opacity = 0f;
                v.Scale = new Vector3(0.92f, 0.92f, 1f);
            }
            CompositionVectorHelper.AnimateScalar(v, "Opacity", 1f, dur, MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateVector3(v, "Scale", Vector3.One, dur, MotionProfile.EnterCurve);
        }
        else if (EstimatedTotalSizeBadge.Visibility == Visibility.Visible)
        {
            var batch = v.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _sizeBadgeBatch = batch;
            _sizeBadgeCompleted = (_, _) =>
            {
                if (gen != _sizeBadgeGen || !ReferenceEquals(_sizeBadgeBatch, batch)) return;
                CancelSizeBadgeBatch();
                if (!_isClosed)
                {
                    EstimatedTotalSizeBadge.Visibility = Visibility.Collapsed;
                    v.Opacity = 0f;
                    v.Scale = Vector3.One;
                }
            };
            batch.Completed += _sizeBadgeCompleted;
            CompositionVectorHelper.AnimateScalar(v, "Opacity", 0f, dur, MotionProfile.FadeOutCurve);
            CompositionVectorHelper.AnimateVector3(v, "Scale", new Vector3(0.92f, 0.92f, 1f), dur, MotionProfile.FadeOutCurve);
            batch.End();
        }
    }

    private async Task LoadThumbnailAsync(string thumbUrl)
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;

        var imgVis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(ThumbImage);
        imgVis.StopAnimation("Opacity");
        ThumbImage.Opacity = 0;
        var phVis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(ThumbPlaceholderIcon);
        phVis.StopAnimation("Opacity");
        ThumbPlaceholderIcon.Opacity = 1;

        if (_isClosed || string.IsNullOrWhiteSpace(thumbUrl))
        {
            ThumbImage.Source = null;
            return;
        }

        ThumbImage.Source = null;
        var cts = new CancellationTokenSource();
        _thumbCts = cts;
        try
        {
            var bmp = await NativeShellHelper.LoadImageAsync(thumbUrl, decodePixelWidth: 260, ct: cts.Token);
            if (!_isClosed && !cts.IsCancellationRequested && bmp is { PixelWidth: > 0, PixelHeight: > 0 })
            {
                ThumbImage.Source = bmp;
                NativeShellHelper.CrossfadeRevealedThumbnail(ThumbImage, ThumbPlaceholderIcon, animate: true);
            }
        }
        catch
        {
        }
    }

    // The selection belongs to the result, not to the small set of recycled controls.
    private static IEnumerable<ToggleButton> RealizedButtons(ItemsRepeater list)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(list); i++)
            if (VisualTreeHelper.GetChild(list, i) is ToggleButton button && list.GetElementIndex(button) >= 0)
                yield return button;
    }

    private static bool IsBilibiliPartTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        if (title.Contains(" - P", StringComparison.Ordinal)) return true;
        return System.Text.RegularExpressions.Regex.IsMatch(title.TrimStart(), @"^P\d+(?:\s|$)");
    }

    /// <summary>
    /// 依据当前解析结果的 MediaId / Url（含 B 站 BV/av 与 ?p=N）在分集列表中精准定位初始单视频索引，
    /// 避免粘贴合集或分 P 中任意单集链接时总是误选第 1 集。
    /// </summary>
    private static int ResolveInitialPartIndex(VideoMetadata metadata)
    {
        var items = metadata.MultiMediaList;
        if (items.Count <= 1) return 0;

        // 1) 优先精确匹配 MediaId（如 BVxxx:cid）
        if (!string.IsNullOrWhiteSpace(metadata.MediaId))
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (string.Equals(items[i].MediaId, metadata.MediaId, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        // 2) B 站按 (BV/av, p) 规范键精准匹配（未带 ?p= 时默认 p=1）
        static string? BiliKey(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var idMatch = System.Text.RegularExpressions.Regex.Match(raw, @"(BV[0-9A-Za-z]{10}|av\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!idMatch.Success) return null;
            var pMatch = System.Text.RegularExpressions.Regex.Match(raw, @"[?&]p=(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var page = pMatch.Success && int.TryParse(pMatch.Groups[1].Value, out var p) && p > 0 ? p : 1;
            return $"{idMatch.Groups[1].Value.ToLowerInvariant()}:p{page}";
        }

        var targetBili = BiliKey(metadata.Url);
        if (targetBili is not null)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (string.Equals(BiliKey(items[i].Url), targetBili, StringComparison.Ordinal))
                    return i;
            }
        }

        // 3) 通用 URL 精确匹配（去除尾部斜杠）
        var targetUrl = (metadata.Url ?? string.Empty).Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(targetUrl))
        {
            for (var i = 0; i < items.Count; i++)
            {
                var itemUrl = (items[i].Url ?? string.Empty).Trim().TrimEnd('/');
                if (string.Equals(itemUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        return 0;
    }

    private void SetPartLabel(ToggleButton button, int index)
    {
        var item = _metadata.MultiMediaList[index];
        var label = IsBilibiliPartTitle(item.Title) ? $"P{index + 1}" : _services.Loc.T("视频 %d", index + 1);
        button.Content = string.IsNullOrWhiteSpace(item.DurationText) ? label : $"{label} {item.DurationText}";
    }

    private void PartPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        var button = (ToggleButton)args.Element;
        button.Tag = args.Index;
        SetPartLabel(button, args.Index);
        button.IsChecked = args.Index == _selectedPartIndex;
    }

    private void PartClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: int index } button) return;
        button.IsChecked = true;
        if (_selectedPartIndex == index) return;
        if (SinglePartsChipsPanel.TryGetElement(_selectedPartIndex) is ToggleButton previous)
            previous.IsChecked = false;
        _selectedPartIndex = index;
        _selectedFormatId = CurrentMedia().AvailableVideoFormats.FirstOrDefault()?.FormatId ?? "best";
        RenderMetadata();
    }

    private void EpisodePrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        var index = args.Index;
        var ep = _metadata.MultiMediaList[index];
        var badge = IsBilibiliPartTitle(ep.Title) ? $"P{index + 1}" : $"{index + 1}";
        var dur = string.IsNullOrWhiteSpace(ep.DurationText) ? string.Empty : $" ({ep.DurationText})";
        var cb = (CheckBox)args.Element;
        cb.Tag = index;
        cb.Content = $"[{badge}] {ep.Title}{dur}";
        cb.IsChecked = _selectedEpisodes.Contains(index);
    }

    private void EpisodeChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: int index } cb) return;
        if (cb.IsChecked == true ? !_selectedEpisodes.Add(index) : !_selectedEpisodes.Remove(index)) return;
        UpdateEpisodesCountText();
        UpdateActionButtonsText();
    }

    private void RefreshEpisodeSelection()
    {
        foreach (var cb in RealizedButtons(EpisodesCheckListPanel))
            cb.IsChecked = _selectedEpisodes.Contains((int)cb.Tag);
        UpdateEpisodesCountText();
        UpdateActionButtonsText();
    }

    private void UpdateEpisodesCountText()
    {
        EpisodesCountText.Text = _services.Loc.T("已选 %d / %d 集", _selectedEpisodes.Count, _metadata.MultiMediaList.Count);
    }

    private void RenderVideoFormats(IReadOnlyList<FormatOption> formats)
    {
        _formatHeaders.Clear();
        _tileSizeTexts.Clear();
        VideoFormatGrid.Children.Clear();
        if (ActualWidth > 0)
        {
            (_, _currentTileWidth) = OmniDomainLogic.ComputeFormatGridColumnsAndTileWidth(FormatGridMeasureWidth(ActualWidth), VideoFormatGrid.HorizontalSpacing);
        }

        if (formats.Count == 0)
        {
            VideoFormatGrid.Children.Add(new Border
            {
                Style = Resources["TileFallbackBorderStyle"] as Style,
                Child = new TextBlock
                {
                    Text = _services.Loc.T("将自动选择最佳可用源"),
                    Style = Resources["TileSecondaryTextStyle"] as Style,
                    TextWrapping = TextWrapping.WrapWholeWords
                }
            });
            return;
        }

        var duplicateResolutions = new HashSet<string>(
            formats.GroupBy(f => f.TileResolutionText, StringComparer.Ordinal)
                   .Where(g => g.Count() > 1)
                   .Select(g => g.Key),
            StringComparer.Ordinal);

        var selectedFmtId = formats.Any(f => f.FormatId == _selectedFormatId)
            ? _selectedFormatId
            : formats[0].FormatId;
        _selectedFormatId = selectedFmtId;

        var stagger = IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        var tileIndex = 0;
        foreach (var fmt in formats)
        {
            var isSelected = fmt.FormatId == selectedFmtId;
            var highlightCodec = duplicateResolutions.Contains(fmt.TileResolutionText);
            var tile = BuildFormatTile(fmt, isSelected, highlightCodec);
            VideoFormatGrid.Children.Add(tile);
            if (stagger && tileIndex < 8)
            {
                var delayMs = Math.Min(tileIndex * 18, 126);
                var durMs = Math.Clamp(220 - delayMs, 90, 180);
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(tile, true);
                    var tv = ElementCompositionPreview.GetElementVisual(tile);
                    tv.Opacity = 0f;
                    tv.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));
                    CompositionVectorHelper.AnimateScalar(tv, "Opacity", 1f, Motion.ScaledDuration(durMs), MotionProfile.EnterCurve, delayMs: Motion.ScaledDuration(delayMs));
                    CompositionVectorHelper.AnimateVector3(tv, "Translation", Vector3.Zero, Motion.ScaledDuration(durMs), MotionProfile.EnterCurve, delayMs: Motion.ScaledDuration(delayMs));
                }
                catch { }
            }
            tileIndex++;
        }
        UpdateFormatHeaders();
    }

    private void UpdateFormatHeaders()
    {
        // 顶部右侧预留固定 18x18 选中对勾区，切换选中态时卡片高度与内部文字零位移
        double height = 18;
        foreach (var header in _formatHeaders)
        {
            if (header.Badges is not { } badges) continue;
            var width = Math.Max(48, _currentTileWidth - 46 - header.ResolutionWidth - header.Row.ColumnSpacing * 2);
            badges.MaxWidth = width;
            badges.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
            height = Math.Max(height, badges.DesiredSize.Height);
        }
        foreach (var header in _formatHeaders) header.Row.MinHeight = Math.Ceiling(height);
    }

    private string FormatLocalizedTileSizeText(FormatOption fmt)
    {
        if (fmt.SizeBytes is > 0)
        {
            var (isApprox, body) = FormatOption.FormatByteSizeParts(fmt.SizeBytes, fmt.SizeSource);
            return isApprox ? _services.Loc.T("约 %s", body) : body;
        }
        return _services.Loc.T(fmt.TileSizeText);
    }

    private Button BuildFormatTile(FormatOption fmt, bool isSelected, bool highlightCodec)
    {
        var secondaryStyle = Resources["TileSecondaryTextStyle"] as Style;
        var tagBorderStyle = Application.Current.Resources["OmniTagBorderStyle"] as Style;
        var goldBadgeBorderStyle = Resources["MetallicGoldBadgeBorderStyle"] as Style;
        var goldBadgeTextStyle = Resources["MetallicGoldBadgeTextStyle"] as Style;
        var checkBadgeStyle = Resources["TileCheckBadgeStyle"] as Style;
        var codecBorderStyle = Resources["CodecPillBorderStyle"] as Style;
        var codecTextStyle = Resources["CodecPillTextStyle"] as Style;

        // 顶行：左侧分辨率 + 规格标签 + 固定占位右上角高对比中性对勾标记
        var topRow = new Grid { ColumnSpacing = 4 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });

        var resText = new TextBlock
        {
            Text = _services.Loc.T(fmt.TileResolutionText),
            Style = Resources["TilePrimaryTextStyle"] as Style,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(resText, 0);
        topRow.Children.Add(resText);
        resText.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var resolutionWidth = Math.Ceiling(resText.DesiredSize.Width);
        resText.MinWidth = resolutionWidth;

        var premiumBadges = fmt.GetPremiumBadges();
        WrapPanel? badgeFlow = null;
        if (premiumBadges.Count > 0)
        {
            var badgeStack = new WrapPanel
            {
                HorizontalSpacing = 4,
                VerticalSpacing = 4,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            badgeFlow = badgeStack;
            foreach (var badgeLabel in premiumBadges)
            {
                var specBadge = new Border
                {
                    Style = goldBadgeBorderStyle,
                    Child = new TextBlock
                    {
                        Text = badgeLabel,
                        Style = goldBadgeTextStyle
                    }
                };
                badgeStack.Children.Add(specBadge);
            }
            Grid.SetColumn(badgeStack, 1);
            topRow.Children.Add(badgeStack);
        }
        else
        {
            var tier = fmt.TileTierBadgeText;
            if (!string.IsNullOrEmpty(tier))
            {
                var tierBadge = new Border
                {
                    Style = tagBorderStyle,
                    Padding = new Thickness(6, 1, 6, 1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = tier,
                        FontSize = 11,
                        Style = secondaryStyle
                    }
                };
                Grid.SetColumn(tierBadge, 1);
                topRow.Children.Add(tierBadge);
            }
        }

        var checkBadge = new Border
        {
            Tag = "SelectionCheckBadge",
            Style = checkBadgeStyle,
            IsHitTestVisible = false,
            Opacity = isSelected ? 1 : 0,
            Child = new FontIcon
            {
                Style = Resources["TileCheckIconStyle"] as Style
            }
        };
        Grid.SetColumn(checkBadge, 2);
        topRow.Children.Add(checkBadge);

        _formatHeaders.Add((topRow, badgeFlow, resolutionWidth));

        // 中行：格式 + 高可见度编码徽章（同分辨率多编码如 1080p AV1/HEVC/AVC 时显著区分）
        var codecTag = fmt.DisplayCodecBadgeTag;
        var hasCodecPill = !string.IsNullOrEmpty(codecTag);
        var formatRow = new WrapPanel
        {
            HorizontalSpacing = 5,
            VerticalSpacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var formatText = new TextBlock
        {
            Text = _services.Loc.T(fmt.BuildCompactFormatText(includeCodec: !hasCodecPill)),
            Style = secondaryStyle,
            VerticalAlignment = VerticalAlignment.Center
        };
        formatRow.Children.Add(formatText);

        if (hasCodecPill)
        {
            var codecBadge = new Border
            {
                Style = highlightCodec ? codecBorderStyle : tagBorderStyle,
                Child = new TextBlock
                {
                    Text = codecTag,
                    Style = highlightCodec ? codecTextStyle : secondaryStyle
                }
            };
            if (!highlightCodec)
            {
                codecBadge.Padding = new Thickness(5, 0, 5, 1);
                codecBadge.VerticalAlignment = VerticalAlignment.Center;
                if (codecBadge.Child is TextBlock tb) tb.FontSize = 11;
            }
            formatRow.Children.Add(codecBadge);
        }

        // 底行：结构化大小或码率（移除「自动体积」，按真实字节显示精确 / 约... / 未知）
        var sizeText = new TextBlock
        {
            Text = FormatLocalizedTileSizeText(fmt),
            Style = secondaryStyle,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tileSizeTexts[fmt.FormatId] = sizeText;

        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(topRow);
        stack.Children.Add(formatRow);
        stack.Children.Add(sizeText);

        var button = new FormatTileButton(checkBadge, isSelected)
        {
            Tag = fmt.FormatId,
            Width = _currentTileWidth,
            Style = Resources["FormatTileStyle"] as Style,
            Content = stack
        };
        var extraSpecs = premiumBadges.Where(label => !fmt.DisplaySummary.Contains(label, StringComparison.OrdinalIgnoreCase)).ToArray();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,
            extraSpecs.Length == 0 ? fmt.DisplaySummary : fmt.DisplaySummary + " · " + string.Join(" · ", extraSpecs));
        button.Click += FormatTile_Click;

        return button;
    }

    private void FormatTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string fmtId) return;
        _selectedFormatId = fmtId;

        UpdateFormatTileSelectionVisuals();
        UpdateActionButtonsText();
        TriggerSelectedFormatProbeIfNeeded();
    }

    private void UpdateFormatTileSelectionVisuals()
    {
        var animate = IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        foreach (var child in VideoFormatGrid.Children)
        {
            if (child is FormatTileButton tile)
                tile.SetSelected(Equals(tile.Tag, _selectedFormatId), animate);
        }
    }

    private void UpdateDownloadTypeUi()
    {
        var showVideo = _downloadType is "VIDEO_WITH_AUDIO" or "VIDEO_ONLY";
        var showAudio = _downloadType == "AUDIO_ONLY";
        var showGif = _downloadType == "GIF";
        var nextPanelIndex = showVideo ? 0 : (showAudio ? 1 : 2);
        var panelChanged = _lastModePanelIndex != nextPanelIndex;
        var dir = _lastModePanelIndex < 0 ? 0f : (nextPanelIndex >= _lastModePanelIndex ? 1f : -1f);
        _lastModePanelIndex = nextPanelIndex;

        SetBadgeVisible(ContainerCombo, showVideo);

        var animatePanels = IsLoaded && panelChanged && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        if (!animatePanels)
        {
            PanelTransitionHelper.SetEdgeClipVisible(VideoOptionsPanel, showVideo, immediate: true);
            PanelTransitionHelper.SetEdgeClipVisible(AudioOptionsPanel, showAudio, immediate: true);
            PanelTransitionHelper.SetEdgeClipVisible(GifHintBar, showGif, immediate: true);
        }
        else
        {
            PanelTransitionHelper.SetEdgeClipVisible(VideoOptionsPanel, showVideo, EdgeAnchor.Top, 6f, 4f, MotionProfile.FormatModeSwitchDuration, 130);
            PanelTransitionHelper.SetEdgeClipVisible(AudioOptionsPanel, showAudio, EdgeAnchor.Top, 6f, 4f, MotionProfile.FormatModeSwitchDuration, 130);
            PanelTransitionHelper.SetEdgeClipVisible(GifHintBar, showGif, EdgeAnchor.Top, 6f, 4f, MotionProfile.FormatModeSwitchDuration, 130);
            var incoming = showVideo ? (UIElement)VideoOptionsPanel : (showAudio ? AudioOptionsPanel : GifHintBar);
            if (dir != 0f)
            {
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
                    var iv = ElementCompositionPreview.GetElementVisual(incoming);
                    iv.Properties.InsertVector3("Translation", new Vector3(dir * 10f, 0f, 0f));
                    CompositionVectorHelper.AnimateVector3(iv, "Translation", Vector3.Zero, Motion.ScaledDuration(MotionProfile.FormatModeSwitchDuration), MotionProfile.EnterCurve);
                }
                catch { }
            }
        }

        ResolutionHintText.Text = _services.Loc.T(_downloadType == "VIDEO_ONLY"
            ? "纯画面模式：自动去除音轨导出静音视频"
            : "视频模式：自动匹配并无损合并最佳音轨");
    }

    private void UpdateActionButtonsText()
    {
        var media = CurrentMedia();
        var hasCover = !string.IsNullOrWhiteSpace(media.ThumbnailUrl) || !string.IsNullOrWhiteSpace(_metadata.ThumbnailUrl);
        var coverSuffix = SaveCoverCheck.IsChecked == true && hasCover ? _services.Loc.T(" + 封面") : string.Empty;

        var selectedFmt = media.AvailableVideoFormats.FirstOrDefault(f => f.FormatId == _selectedFormatId);
        var resText = _services.Loc.T(selectedFmt?.ResolutionLabel ?? "最高源画质");

        var hasMulti = _metadata.MultiMediaList.Count > 1;
        if (_isCollectionMode && hasMulti)
        {
            var count = _selectedEpisodes.Count;
            IsPrimaryButtonEnabled = count > 0;
            PrimaryButtonText = count == 0
                ? _services.Loc.T("请至少勾选一个视频")
                : _downloadType switch
                {
                    "AUDIO_ONLY" => _services.Loc.T("下载所选音频 (%d 首 · %s)", count, _audioFormat.ToUpperInvariant()) + coverSuffix,
                    "GIF" => _services.Loc.T("下载所选动图 (%d 个)", count) + coverSuffix,
                    _ => _services.Loc.T("下载所选合集 (%d 集 · %s)", count, resText) + coverSuffix
                };
            SecondaryButtonText = _services.Loc.T("全部下载 (%d 集)", _metadata.MultiMediaList.Count) + coverSuffix;
        }
        else
        {
            IsPrimaryButtonEnabled = true;
            PrimaryButtonText = _downloadType switch
            {
                "VIDEO_WITH_AUDIO" => _services.Loc.T("开始下载") + $" ({resText}){coverSuffix}",
                "VIDEO_ONLY" => _services.Loc.T("纯画面") + $" ({resText}){coverSuffix}",
                "AUDIO_ONLY" => _services.Loc.T("音频") + $" ({_audioFormat.ToUpperInvariant()}){coverSuffix}",
                "GIF" => "GIF" + coverSuffix,
                _ => _services.Loc.T("开始下载")
            };
            SecondaryButtonText = hasMulti ? _services.Loc.T("切换为合集多选下载 (%d 集)", _metadata.MultiMediaList.Count) : string.Empty;
        }

        UpdateEstimatedTotalSizeDisplay(media, selectedFmt, hasCover);
    }

    private void UpdateEstimatedTotalSizeDisplay(VideoMetadata media, FormatOption? selectedFmt, bool hasCover)
    {
        var selectedList = _selectedEpisodes.OrderBy(i => i).ToList();
        var estimate = OmniDomainLogic.ComputeSelectedDownloadSize(
            media,
            _metadata,
            _downloadType,
            selectedFmt,
            _audioFormat,
            _isCollectionMode,
            selectedList);

        if (estimate.Source == "empty")
        {
            SetEstimatedSizeBadgeVisible(false);
            return;
        }

        var coverTag = SaveCoverCheck.IsChecked == true && hasCover ? _services.Loc.T(" + 封面") : string.Empty;
        string summary;
        if (estimate.TotalBytes is > 0)
        {
            var (isApprox, body) = FormatOption.FormatByteSizeParts(estimate.TotalBytes, estimate.Source);
            var sizeStr = isApprox ? _services.Loc.T("约 %s", body) : body;
            if (estimate.TotalCount > 1)
            {
                if (estimate.HasPendingAudio && estimate.KnownCount == 0)
                {
                    sizeStr = _services.Loc.T("视频约 %s（共 %d 集，音频待定）", body, estimate.TotalCount);
                }
                else if (estimate.HasPendingAudio)
                {
                    sizeStr = _services.Loc.T("约 %s（%d/%d 集完整，%d 集音频待定）", body, estimate.KnownCount, estimate.TotalCount, estimate.PartialAudioPendingCount);
                }
                else if (estimate.KnownCount < estimate.TotalCount)
                {
                    sizeStr = _services.Loc.T("约 %s（%d/%d 集已知）", body, estimate.KnownCount, estimate.TotalCount);
                }
            }
            else if (estimate.HasPendingAudio)
            {
                sizeStr = _services.Loc.T("视频约 %s，音频待定", body);
            }
            summary = _services.Loc.T("预计总大小：%s", sizeStr + coverTag);
        }
        else
        {
            summary = _services.Loc.T("预计总大小：未知") + coverTag;
        }

        EstimatedTotalSizeText.Text = summary;
        SetEstimatedSizeBadgeVisible(true);
    }

    private void TriggerSelectedFormatProbeIfNeeded()
    {
        var probeEpoch = Interlocked.Increment(ref _probeEpoch);
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;

        if (_isClosed) return;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMNI_NO_BACKEND"))) return;

        var media = CurrentMedia();
        var selectedFmt = media.AvailableVideoFormats.FirstOrDefault(f => f.FormatId == _selectedFormatId);
        FormatOption? probeAudioOption = null;
        string probeFmtId;

        if (_downloadType is "VIDEO_WITH_AUDIO" or "VIDEO_ONLY")
        {
            if (selectedFmt is null) return;
            var needVideoProbe = !string.Equals(selectedFmt.SizeSource, "exact", StringComparison.OrdinalIgnoreCase);
            var isVideoOnlyTrack = selectedFmt.IsVideoOnly || string.Equals(selectedFmt.ACodec, "none", StringComparison.OrdinalIgnoreCase);
            var needAudioProbe = _downloadType == "VIDEO_WITH_AUDIO"
                && isVideoOnlyTrack
                && !string.Equals(selectedFmt.AudioSizeSource, "exact", StringComparison.OrdinalIgnoreCase);
            if (!needVideoProbe && !needAudioProbe) return;
            probeFmtId = selectedFmt.FormatId;
        }
        else if (_downloadType == "AUDIO_ONLY")
        {
            var extTarget = (_audioFormat ?? "mp3").Trim().ToLowerInvariant();
            probeAudioOption = media.AvailableAudioFormats.FirstOrDefault(a =>
                (string.Equals(a.Ext, extTarget, StringComparison.OrdinalIgnoreCase)
                 || (extTarget == "m4a" && string.Equals(a.Ext, "aac", StringComparison.OrdinalIgnoreCase))
                 || (extTarget == "opus" && string.Equals(a.Ext, "webm", StringComparison.OrdinalIgnoreCase)))
                && !string.Equals(a.SizeSource, "exact", StringComparison.OrdinalIgnoreCase));
            if (probeAudioOption is null) return;
            probeFmtId = probeAudioOption.FormatId;
        }
        else
        {
            return;
        }

        var targetUrl = string.IsNullOrWhiteSpace(media.Url) ? _metadata.Url : media.Url;
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) || uri.Host.Equals("example.test", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var partIdx = _selectedPartIndex;
        var dlType = _downloadType;
        var audioFmt = _audioFormat ?? "mp3";
        var cacheKey = $"{targetUrl}||{partIdx}||{probeFmtId}||{dlType}||{audioFmt}";
        if (_probeCache.TryGetValue(cacheKey, out var cached))
        {
            ApplyProbedFormatSize(selectedFmt, probeAudioOption, cached);
            return;
        }

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        var expectedVideoFmtId = _selectedFormatId;
        var durationMs = media.ExpectedDurationMs > 0 ? media.ExpectedDurationMs : _metadata.ExpectedDurationMs;

        _ = ProbeSelectedFormatCoreAsync(
            targetUrl,
            media,
            selectedFmt,
            probeAudioOption,
            probeFmtId,
            expectedVideoFmtId,
            partIdx,
            dlType,
            audioFmt,
            durationMs,
            cacheKey,
            probeEpoch,
            cts);
    }

    private async Task ProbeSelectedFormatCoreAsync(
        string targetUrl,
        VideoMetadata expectedMedia,
        FormatOption? videoFmt,
        FormatOption? audioFmtOption,
        string probeFmtId,
        string expectedVideoFmtId,
        int expectedPartIndex,
        string expectedDownloadType,
        string expectedAudioFormat,
        long durationMs,
        string cacheKey,
        long expectedProbeEpoch,
        CancellationTokenSource cts)
    {
        try
        {
            // 快速切选格式/分P时防抖 80ms，取消途中被超越的请求，仅探测最终停留选项
            await Task.Delay(80, cts.Token);
            if (_isClosed || cts.IsCancellationRequested || Volatile.Read(ref _probeEpoch) != expectedProbeEpoch) return;

            var resp = await _services.ApiClient.ProbeFormatSizeAsync(
                targetUrl, probeFmtId, expectedDownloadType, expectedAudioFormat, durationMs, cts.Token);
            if (_isClosed || cts.IsCancellationRequested) return;

            _probeCache[cacheKey] = resp;

            if (Volatile.Read(ref _probeEpoch) != expectedProbeEpoch ||
                _selectedPartIndex != expectedPartIndex ||
                !ReferenceEquals(CurrentMedia(), expectedMedia) ||
                !string.Equals(_downloadType, expectedDownloadType, StringComparison.Ordinal) ||
                !string.Equals(_audioFormat, expectedAudioFormat, StringComparison.Ordinal) ||
                (expectedDownloadType != "AUDIO_ONLY" && !string.Equals(_selectedFormatId, expectedVideoFmtId, StringComparison.Ordinal)))
            {
                return;
            }
            ApplyProbedFormatSize(videoFmt, audioFmtOption, resp);
        }
        catch
        {
        }
    }

    private void ApplyProbedFormatSize(FormatOption? videoFmt, FormatOption? audioFmtOption, ProbeFormatSizeResponse resp)
    {
        if (audioFmtOption is not null)
        {
            if (resp.SizeBytes is > 0 && string.Equals(resp.SizeSource, "exact", StringComparison.OrdinalIgnoreCase))
            {
                audioFmtOption.SizeBytes = resp.SizeBytes;
                audioFmtOption.SizeSource = resp.SizeSource;
            }
            UpdateActionButtonsText();
            return;
        }

        if (videoFmt is not null)
        {
            if (resp.SizeBytes is > 0 &&
                (string.Equals(resp.SizeSource, "exact", StringComparison.OrdinalIgnoreCase) || videoFmt.SizeBytes is not > 0))
            {
                videoFmt.SizeBytes = resp.SizeBytes;
                videoFmt.SizeSource = resp.SizeSource;
            }
            if (resp.AudioSizeBytes is > 0 &&
                (string.Equals(resp.AudioSizeSource, "exact", StringComparison.OrdinalIgnoreCase) || videoFmt.AudioSizeBytes is not > 0))
            {
                videoFmt.AudioSizeBytes = resp.AudioSizeBytes;
                videoFmt.AudioSizeSource = resp.AudioSizeSource;
            }
            if (_tileSizeTexts.TryGetValue(videoFmt.FormatId, out var tb))
            {
                var nextText = FormatLocalizedTileSizeText(videoFmt);
                var changed = !string.Equals(tb.Text, nextText, StringComparison.Ordinal);
                tb.Text = nextText;
                if (changed && IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
                {
                    try
                    {
                        var sv = ElementCompositionPreview.GetElementVisual(tb);
                        sv.StopAnimation("Opacity");
                        sv.Opacity = 0.35f;
                        CompositionVectorHelper.AnimateScalar(sv, "Opacity", 1f, Motion.ScaledDuration(MotionProfile.SizeBadgeDuration), MotionProfile.EnterCurve);
                    }
                    catch { }
                }
            }
        }
        UpdateActionButtonsText();
    }

    private QualitySelection BuildPolicy(bool isBatchCollection)
    {
        var containerTag = (ContainerCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "mp4";
        var selectedFmt = CurrentMedia().AvailableVideoFormats.FirstOrDefault(f => f.FormatId == _selectedFormatId);
        var policyTag = selectedFmt is null ? "BEST_AVAILABLE" : "EXACT_FORMAT";
        return OmniDomainLogic.BuildQualityPolicy(policyTag, containerTag, allowLowerQuality: true, isBatchCollection, selectedFmt);
    }

    private List<CreateTaskItem> BuildTasks(bool allEpisodes)
    {
        var tasks = new List<CreateTaskItem>();
        var media = CurrentMedia();
        var multi = _metadata.MultiMediaList;

        if (_isCollectionMode && multi.Count > 1)
        {
            var indices = allEpisodes
                ? Enumerable.Range(0, multi.Count).ToList()
                : _selectedEpisodes.OrderBy(i => i).ToList();

            var policy = BuildPolicy(isBatchCollection: true);
            var selectedFmt = media.AvailableVideoFormats.FirstOrDefault(f => f.FormatId == _selectedFormatId);
            foreach (var index in indices)
            {
                var ep = multi[index];
                var matchedEpFmt = OmniDomainLogic.MatchFormatForEpisode(ep, selectedFmt);
                tasks.Add(new CreateTaskItem
                {
                    Url = string.IsNullOrWhiteSpace(ep.Url) ? _metadata.Url : ep.Url,
                    Title = $"{_metadata.Title} - {ep.Title}",
                    DownloadType = _downloadType,
                    SelectedResolution = matchedEpFmt?.FormatId ?? "best",
                    SelectedVideoFormatId = matchedEpFmt?.FormatId ?? string.Empty,
                    SourceRef = matchedEpFmt?.SourceRef ?? string.Empty,
                    ProviderId = string.IsNullOrWhiteSpace(ep.ProviderId) ? _metadata.ProviderId : ep.ProviderId,
                    MediaId = ep.MediaId,
                    QualitySelection = policy,
                    AudioFormat = _audioFormat,
                    ThumbnailUrl = string.IsNullOrWhiteSpace(ep.ThumbnailUrl) ? _metadata.ThumbnailUrl : ep.ThumbnailUrl,
                    Author = _metadata.Author,
                    CollectionId = _metadata.Url,
                    CollectionTitle = _metadata.Title,
                    EpisodeIndex = index + 1,
                    EpisodeTotal = multi.Count
                });
            }
        }
        else
        {
            var policy = BuildPolicy(isBatchCollection: false);
            var selectedFmt = media.AvailableVideoFormats.FirstOrDefault(f => f.FormatId == _selectedFormatId)
                ?? media.AvailableAudioFormats.FirstOrDefault(f => f.FormatId == _selectedFormatId);
            tasks.Add(new CreateTaskItem
            {
                Url = string.IsNullOrWhiteSpace(media.Url) ? _metadata.Url : media.Url,
                Title = string.IsNullOrWhiteSpace(media.Title) ? _metadata.Title : media.Title,
                DownloadType = _downloadType,
                SelectedResolution = policy.Mode == "EXACT_FORMAT" ? _selectedFormatId : "best",
                SelectedVideoFormatId = policy.Mode == "EXACT_FORMAT" ? _selectedFormatId : string.Empty,
                SourceRef = selectedFmt?.SourceRef ?? string.Empty,
                ProviderId = string.IsNullOrWhiteSpace(media.ProviderId) ? _metadata.ProviderId : media.ProviderId,
                MediaId = media.MediaId,
                QualitySelection = policy,
                AudioFormat = _audioFormat,
                ThumbnailUrl = string.IsNullOrWhiteSpace(media.ThumbnailUrl) ? _metadata.ThumbnailUrl : media.ThumbnailUrl,
                Author = string.IsNullOrWhiteSpace(media.Author) ? _metadata.Author : media.Author
            });
        }

        if (SaveCoverCheck.IsChecked == true)
        {
            var coverUrl = string.IsNullOrWhiteSpace(media.ThumbnailUrl) ? _metadata.ThumbnailUrl : media.ThumbnailUrl;
            var sourceUrl = string.IsNullOrWhiteSpace(media.Url) ? _metadata.Url : media.Url;
            if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                tasks.Add(new CreateTaskItem
                {
                    Url = sourceUrl,
                    Title = _services.Loc.T("%s - 封面", string.IsNullOrWhiteSpace(media.Title) ? _metadata.Title : media.Title),
                    DownloadType = "COVER",
                    ThumbnailUrl = coverUrl,
                    Author = string.IsNullOrWhiteSpace(media.Author) ? _metadata.Author : media.Author
                });
            }
        }

        return tasks;
    }

    private void PrimaryAction_Click(object sender, RoutedEventArgs e) => RequestSubmit(BuildTasks(allEpisodes: false));

    private void SecondaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_submitting || _metadata.MultiMediaList.Count <= 1) return;
        if (!_isCollectionMode)
        {
            _isCollectionMode = true;
            ModeSelectorBar.SelectedItem = CollectionModeItem;
            UpdateCollectionPanels();
            UpdateActionButtonsText();
            return;
        }
        RequestSubmit(BuildTasks(allEpisodes: true));
    }

    private void ModeSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string;
        _isCollectionMode = tag == "collection";
        UpdateCollectionPanels();
        UpdateActionButtonsText();
    }

    private void UpdateCollectionPanels()
    {
        if (_isCollectionMode) EpisodesCheckListPanel.ItemsSource ??= _metadata.MultiMediaList;
        var incoming = _isCollectionMode ? (FrameworkElement)CollectionChecklistPanel : SinglePartsPanel;
        var gen = ++_modeSwapGen;
        PanelTransitionHelper.SwapViewsDirectional(
            gen,
            () => _modeSwapGen,
            incoming,
            new FrameworkElement[] { SinglePartsPanel, CollectionChecklistPanel },
            forward: _isCollectionMode,
            shiftX: 12f,
            outMs: 130,
            inMs: 220,
            immediate: !IsLoaded);
    }

    private void SelectAllEpisodes_Click(object sender, RoutedEventArgs e)
    {
        for (var i = 0; i < _metadata.MultiMediaList.Count; i++) _selectedEpisodes.Add(i);
        RefreshEpisodeSelection();
    }

    private void InvertEpisodes_Click(object sender, RoutedEventArgs e)
    {
        for (var i = 0; i < _metadata.MultiMediaList.Count; i++)
        {
            if (!_selectedEpisodes.Remove(i)) _selectedEpisodes.Add(i);
        }
        RefreshEpisodeSelection();
    }

    private void SelectNoneEpisodes_Click(object sender, RoutedEventArgs e)
    {
        _selectedEpisodes.Clear();
        RefreshEpisodeSelection();
    }

    private async void ApplyCollectionRule_Click(object sender, RoutedEventArgs e)
    {
        if (_submitting) return;
        var choice = CollectionRuleCombo.SelectedItem as RuleSelectorChoice;
        var ruleMode = choice?.Mode ?? _selectedCollectionRuleMode ?? "auto";
        var ruleId = choice?.RuleId ?? _selectedCollectionRuleId ?? string.Empty;
        if (ruleMode == "bypass")
        {
            _services.MainVm.Notify(_services.Loc.T("当前已选择“不使用规则”，请手动勾选分集后下载"), InfoBarSeverity.Informational);
            return;
        }
        if (!_services.MainVm.RulesVm.TryValidateAndNormalizeRuleSelection(ref ruleMode, ref ruleId, out var ruleErr, RuleCategories.Collection))
        {
            _selectedCollectionRuleMode = ruleMode;
            _selectedCollectionRuleId = ruleId;
            SyncCollectionRuleSelection();
            _services.MainVm.Notify(ruleErr ?? _services.Loc.T("所选下载规则已失效，已切回「自动匹配已启用规则」"), InfoBarSeverity.Warning);
            return;
        }

        SetSubmitting(true);
        try
        {
            var resp = await _services.ApiClient.ExecuteRulesAsync(
                _metadata.Url,
                trigger: "collection",
                ruleMode: ruleMode,
                ruleId: ruleId,
                clientSource: "winui_collection");
            if (!resp.Matched || resp.Results.Count == 0)
            {
                _services.MainVm.Notify(_services.Loc.T("当前合集未匹配到启用规则，可手动勾选分集或先在「设置 → 下载规则」配置规则"), InfoBarSeverity.Informational);
                return;
            }
            var item = resp.Results[0];
            if (!string.IsNullOrWhiteSpace(item.Error))
            {
                _services.MainVm.Notify(item.Error, InfoBarSeverity.Error);
                return;
            }
            if (item.Status == "queued")
            {
                _services.MainVm.Notify(_services.Loc.T("已按合集规则「%s」筛选入队 %d 个任务", item.RuleName, item.PlannedCount), InfoBarSeverity.Success);
                await _services.MainVm.RefreshTasksAsync();
                _services.MainVm.NavigateTo("tasks");
                return;
            }
            _services.MainVm.Notify(_services.Loc.T("规则「%s」状态：%s", item.RuleName, item.Status), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _services.MainVm.Notify(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetSubmitting(false);
        }
    }

    private void SaveCoverCheck_Changed(object sender, RoutedEventArgs e) => UpdateActionButtonsText();

    private void SaveCoverDirectBtn_Click(object sender, RoutedEventArgs e)
    {
        var media = CurrentMedia();
        var coverUrl = string.IsNullOrWhiteSpace(media.ThumbnailUrl) ? _metadata.ThumbnailUrl : media.ThumbnailUrl;
        if (string.IsNullOrWhiteSpace(coverUrl)) return;
        var sourceUrl = string.IsNullOrWhiteSpace(media.Url) ? _metadata.Url : media.Url;

        RequestSubmit(new[]
        {
            new CreateTaskItem
            {
                Url = sourceUrl,
                Title = _services.Loc.T("%s - 封面", string.IsNullOrWhiteSpace(media.Title) ? _metadata.Title : media.Title),
                DownloadType = "COVER",
                ThumbnailUrl = coverUrl,
                Author = string.IsNullOrWhiteSpace(media.Author) ? _metadata.Author : media.Author
            }
        });
    }

    private void DownloadTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents || Localized.IsRefreshingSelection) return;
        if (DownloadTypeCombo.SelectedItem is ComboBoxItem item && item.Tag is string type)
        {
            _downloadType = type;
            UpdateDownloadTypeUi();
            UpdateActionButtonsText();
            TriggerSelectedFormatProbeIfNeeded();
        }
    }

    private void AudioFormatRadioButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AudioFormatRadioButtons.SelectedItem is RadioButton rb && rb.Tag is string af)
        {
            _audioFormat = af;
            UpdateActionButtonsText();
            TriggerSelectedFormatProbeIfNeeded();
        }
    }
}
