using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using OmniDownloader.WinUI.Helpers;

namespace OmniDownloader.WinUI.Controls.Settings;

/// <summary>
/// 统一可折叠设置容器：用于承接按需展开的高级设置或子参数面板，
/// 复用全局 Motion.Expanded GPU 高度裁剪与透明度过渡（180-240ms，支持连点中断）。
/// </summary>
[ContentProperty(Name = "BodyContent")]
public sealed partial class SettingsExpander : UserControl, ISettingsGroupItem, ISettingsSearchableItem
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(SettingsExpander),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsExpander)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingsExpander),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsExpander)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsExpander),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsExpander)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty BadgeContentProperty = DependencyProperty.Register(
        nameof(BadgeContent), typeof(object), typeof(SettingsExpander),
        new PropertyMetadata(null, (d, _) => ((SettingsExpander)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty SummaryContentProperty = DependencyProperty.Register(
        nameof(SummaryContent), typeof(object), typeof(SettingsExpander),
        new PropertyMetadata(null, (d, _) => ((SettingsExpander)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty BodyContentProperty = DependencyProperty.Register(
        nameof(BodyContent), typeof(object), typeof(SettingsExpander),
        new PropertyMetadata(null, (d, _) => ((SettingsExpander)d).UpdateBodyVisual()));

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(SettingsExpander),
        new PropertyMetadata(false));

    public static readonly DependencyProperty ShowDividerProperty = DependencyProperty.Register(
        nameof(ShowDivider), typeof(bool), typeof(SettingsExpander),
        new PropertyMetadata(true, (d, _) => ((SettingsExpander)d).UpdateDividerVisual()));

    public static readonly DependencyProperty SearchKeywordsProperty = DependencyProperty.Register(
        nameof(SearchKeywords), typeof(string), typeof(SettingsExpander),
        new PropertyMetadata(string.Empty));

    private int _highlightGen;

    public SettingsExpander()
    {
        InitializeComponent();
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public object? BadgeContent
    {
        get => GetValue(BadgeContentProperty);
        set => SetValue(BadgeContentProperty, value);
    }

    public object? SummaryContent
    {
        get => GetValue(SummaryContentProperty);
        set => SetValue(SummaryContentProperty, value);
    }

    public object? BodyContent
    {
        get => GetValue(BodyContentProperty);
        set => SetValue(BodyContentProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public bool ShowDivider
    {
        get => (bool)GetValue(ShowDividerProperty);
        set => SetValue(ShowDividerProperty, value);
    }

    public string SearchKeywords
    {
        get => (string)GetValue(SearchKeywordsProperty);
        set => SetValue(SearchKeywordsProperty, value);
    }

    public string SearchTitle => Title;
    public string SearchDescription => Description;
    public FrameworkElement BodyHostElement => ExpandBodyHost;

    private void HeaderButton_Click(object sender, RoutedEventArgs e)
    {
        IsExpanded = !IsExpanded;
    }

    private void UpdateHeaderVisuals()
    {
        var hasGlyph = !string.IsNullOrEmpty(Glyph);
        IconGlyph.Glyph = Glyph ?? string.Empty;
        IconGlyph.Visibility = hasGlyph ? Visibility.Visible : Visibility.Collapsed;

        TitleText.Text = Title ?? string.Empty;
        BadgePresenter.Content = BadgeContent;
        BadgePresenter.Visibility = BadgeContent is not null ? Visibility.Visible : Visibility.Collapsed;

        SummaryPresenter.Content = SummaryContent;
        SummaryPresenter.Visibility = SummaryContent is not null ? Visibility.Visible : Visibility.Collapsed;

        var hasDesc = !string.IsNullOrWhiteSpace(Description);
        DescriptionText.Text = Description ?? string.Empty;
        DescriptionText.Visibility = hasDesc ? Visibility.Visible : Visibility.Collapsed;
        HeaderButton.MinHeight = hasDesc ? 60 : 50;
    }

    private void UpdateBodyVisual()
    {
        BodyPresenter.Content = BodyContent;
    }

    private void UpdateDividerVisual()
    {
        BottomDivider.Visibility = ShowDivider ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>搜索定位到此折叠项或其内部设置时高亮标题行。</summary>
    public void PulseSearchHighlight()
    {
        var gen = ++_highlightGen;
        HighlightOverlay.Visibility = Visibility.Visible;
        if (!Motion.Enabled || Motion.QualityLevel == OmniDownloader.WinUI.Core.Services.MotionQualityLevel.Off)
        {
            HighlightOverlay.Opacity = 0.7;
            var timer = DispatcherQueue?.CreateTimer();
            if (timer is not null)
            {
                timer.Interval = TimeSpan.FromMilliseconds(850);
                timer.IsRepeating = false;
                timer.Tick += (_, _) =>
                {
                    if (gen == _highlightGen)
                    {
                        HighlightOverlay.Opacity = 0;
                        HighlightOverlay.Visibility = Visibility.Collapsed;
                    }
                };
                timer.Start();
            }
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(HighlightOverlay);
            var compositor = visual.Compositor;
            var durMs = Math.Max(120, Motion.ScaledDuration(OmniDownloader.WinUI.Core.Services.MotionProfile.SettingsHighlightPulseDuration));
            using var easeIn = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
            using var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.35f, 0f), new Vector2(0.85f, 1f));
            using var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            anim.InsertKeyFrame(0.16f, 0.92f, easeIn);
            anim.InsertKeyFrame(0.55f, 0.72f);
            anim.InsertKeyFrame(1f, 0f, easeOut);
            anim.Duration = TimeSpan.FromMilliseconds(durMs);
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Opacity", anim);
            batch.End();
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (gen == _highlightGen)
                {
                    visual.Opacity = 0f;
                    HighlightOverlay.Visibility = Visibility.Collapsed;
                }
            };
        }
        catch
        {
            HighlightOverlay.Opacity = 0;
            HighlightOverlay.Visibility = Visibility.Collapsed;
        }
    }
}
