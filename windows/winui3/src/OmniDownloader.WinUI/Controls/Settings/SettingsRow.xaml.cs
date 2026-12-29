using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;

namespace OmniDownloader.WinUI.Controls.Settings;

/// <summary>
/// 统一设置行控件：统一左侧黑白图标+标题+说明与右侧操作区基线对齐；
/// 当有效宽度收窄（&lt; 480 DIP）或显式设置 StackActionVertically 时，自动把操作区落到下一行避免挤压文字。
/// </summary>
[ContentProperty(Name = "ActionContent")]
public sealed partial class SettingsRow : UserControl, ISettingsGroupItem, ISettingsSearchableItem
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(SettingsRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsRow)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingsRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsRow)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsRow)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty BadgeContentProperty = DependencyProperty.Register(
        nameof(BadgeContent), typeof(object), typeof(SettingsRow),
        new PropertyMetadata(null, (d, _) => ((SettingsRow)d).UpdateHeaderVisuals()));

    public static readonly DependencyProperty ActionContentProperty = DependencyProperty.Register(
        nameof(ActionContent), typeof(object), typeof(SettingsRow),
        new PropertyMetadata(null, (d, _) => ((SettingsRow)d).UpdateActionVisuals()));

    public static readonly DependencyProperty ShowDividerProperty = DependencyProperty.Register(
        nameof(ShowDivider), typeof(bool), typeof(SettingsRow),
        new PropertyMetadata(true, (d, _) => ((SettingsRow)d).UpdateDividerVisual()));

    public static readonly DependencyProperty StackActionVerticallyProperty = DependencyProperty.Register(
        nameof(StackActionVertically), typeof(bool), typeof(SettingsRow),
        new PropertyMetadata(false, (d, _) => ((SettingsRow)d).UpdateResponsiveLayout()));

    public static readonly DependencyProperty SearchKeywordsProperty = DependencyProperty.Register(
        nameof(SearchKeywords), typeof(string), typeof(SettingsRow),
        new PropertyMetadata(string.Empty));

    private bool _stacked;
    private int _highlightGen;

    public SettingsRow()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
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

    public object? ActionContent
    {
        get => GetValue(ActionContentProperty);
        set => SetValue(ActionContentProperty, value);
    }

    public bool ShowDivider
    {
        get => (bool)GetValue(ShowDividerProperty);
        set => SetValue(ShowDividerProperty, value);
    }

    public bool StackActionVertically
    {
        get => (bool)GetValue(StackActionVerticallyProperty);
        set => SetValue(StackActionVerticallyProperty, value);
    }

    public string SearchKeywords
    {
        get => (string)GetValue(SearchKeywordsProperty);
        set => SetValue(SearchKeywordsProperty, value);
    }

    public string SearchTitle => Title;
    public string SearchDescription => Description;

    private void UpdateHeaderVisuals()
    {
        var hasGlyph = !string.IsNullOrEmpty(Glyph);
        IconGlyph.Glyph = Glyph ?? string.Empty;
        IconGlyph.Visibility = hasGlyph ? Visibility.Visible : Visibility.Collapsed;

        TitleText.Text = Title ?? string.Empty;
        BadgePresenter.Content = BadgeContent;
        BadgePresenter.Visibility = BadgeContent is not null ? Visibility.Visible : Visibility.Collapsed;

        var hasDesc = !string.IsNullOrWhiteSpace(Description);
        DescriptionText.Text = Description ?? string.Empty;
        DescriptionText.Visibility = hasDesc ? Visibility.Visible : Visibility.Collapsed;
        ContentGrid.MinHeight = hasDesc ? 60 : 48;
    }

    private void UpdateActionVisuals()
    {
        ActionPresenter.Content = ActionContent;
        ActionPresenter.Visibility = ActionContent is not null ? Visibility.Visible : Visibility.Collapsed;
        UpdateResponsiveLayout();
    }

    private void UpdateDividerVisual()
    {
        BottomDivider.Visibility = ShowDivider ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateResponsiveLayout()
    {
        var hasAction = ActionContent is not null;
        var shouldStack = hasAction && (StackActionVertically || (ActualWidth > 1 && ActualWidth < 480));
        if (_stacked == shouldStack) return;
        _stacked = shouldStack;

        if (shouldStack)
        {
            Grid.SetRow(ActionPresenter, 1);
            Grid.SetColumn(ActionPresenter, 1);
            ActionPresenter.HorizontalAlignment = StackActionVertically ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            ActionPresenter.Margin = new Thickness(0, 10, 0, 2);
            TextPanel.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetRow(ActionPresenter, 0);
            Grid.SetColumn(ActionPresenter, 2);
            ActionPresenter.HorizontalAlignment = HorizontalAlignment.Right;
            ActionPresenter.Margin = new Thickness(0);
            TextPanel.Margin = new Thickness(0, 0, 16, 0);
        }
    }

    /// <summary>由设置搜索跳转时触发短暂克制的 GPU 描边高亮。</summary>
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
