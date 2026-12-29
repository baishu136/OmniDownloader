using System.ComponentModel;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.UI;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 全窗口首次使用引导覆盖层：复用真实本地设置与状态，完成或跳过后通过 GPU 合成淡出并无缝显露主界面。
/// </summary>
public sealed partial class OnboardingOverlay : UserControl, IDisposable
{
    private readonly AppServices _services;
    private readonly SettingsViewModel _settings;
    private readonly string _initialLanguage;
    private readonly string _initialTheme;
    private readonly string _initialAccentColor;
    private readonly bool _wasCompleted;
    private readonly string _initialProxyUrl;

    private string _selectedLanguage;
    private string _selectedTheme;
    private string _selectedAccentColor = ThemeAccentHelper.SystemKey;
    private string _selectedCloseBehavior = "ask";
    private bool _initialized;
    private bool _syncing;
    private bool _disposed;
    private bool _dismissing;
    private bool _dismissNotified;
    private long _dismissGeneration;
    private bool _proxyDirty;
    private string? _proxyBeforeEdit;
    private bool _eventsAttached;


    private bool _entrancePending;
    private long _entranceGeneration;
    private CompositionScopedBatch? _entranceBatch;
    private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _entranceCompleted;

    private CompositionScopedBatch? _fadeBatch;
    private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _fadeCompleted;
    private DispatcherQueueTimer? _fadeTimer;

    public event EventHandler? Dismissed;

    public OnboardingOverlay(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _settings = services.MainVm.SettingsVm;
        InitializeComponent();
        _initialized = true;

        var st = _services.LocalState.Current;
        _wasCompleted = st.HasCompletedOnboarding;
        _initialLanguage = _selectedLanguage = st.Language;
        _initialTheme = _selectedTheme = st.Theme;
        _initialAccentColor = _selectedAccentColor = ThemeAccentHelper.NormalizeSetting(st.AccentColor);
        _initialProxyUrl = _settings.ProxyUrl ?? string.Empty;
        _selectedCloseBehavior = ReadCloseBehavior(st);

        AttachEvents();
        InitializeValuesFromState();
        UpdateContentWidth();
    }

    private void AttachEvents()
    {
        if (_eventsAttached) return;
        _eventsAttached = true;
        _services.Loc.LanguageChanged += OnLanguageChanged;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _services.MainVm.ThemeAppearanceChanged += OnThemeAppearanceChanged;
        Loaded += OnLoaded;
    }

    private void DetachEvents()
    {
        if (!_eventsAttached) return;
        _eventsAttached = false;
        try { _services.Loc.LanguageChanged -= OnLanguageChanged; } catch { }
        try { _settings.PropertyChanged -= OnSettingsPropertyChanged; } catch { }
        try { _services.MainVm.ThemeAppearanceChanged -= OnThemeAppearanceChanged; } catch { }
        try { Loaded -= OnLoaded; } catch { }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        UpdateContentWidth();
        Localized.RefreshTree(this);
        RefreshAccentSelectionUi();
        if (_entrancePending && !_dismissing)
        {
            _entrancePending = false;
            StartEntranceAnimation();
        }
    }

    private void OverlayRoot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateContentWidth(e.NewSize.Width);

    private void UpdateContentWidth()
    {
        var hostWidth = ActualWidth > 0 ? ActualWidth : OverlayRoot?.ActualWidth ?? 0;
        UpdateContentWidth(hostWidth);
    }

    private void UpdateContentWidth(double hostWidth)
    {
        if (ContentColumn is null || FooterColumn is null) return;
        var available = hostWidth > 0 ? hostWidth - 48 : 0;
        if (available <= 0) return;
        var width = Math.Min(available, 680);
        if (double.IsNaN(ContentColumn.Width) || Math.Abs(ContentColumn.Width - width) > 0.5) ContentColumn.Width = width;
        if (double.IsNaN(FooterColumn.Width) || Math.Abs(FooterColumn.Width - width) > 0.5) FooterColumn.Width = width;
    }

    private void InitializeValuesFromState()
    {
        _syncing = true;
        try
        {
            var st = _services.LocalState.Current;
            SelectComboByTag(LanguageCombo, _selectedLanguage);
            SelectComboByTag(ThemeCombo, _selectedTheme);
            SelectComboByTag(CloseBehaviorCombo, _selectedCloseBehavior);
            DefaultDirBox.Text = string.IsNullOrWhiteSpace(_settings.DownloadDir)
                ? GetDefaultDownloadDir()
                : _settings.DownloadDir;
            FollowDefaultToggle.IsOn = st.FollowDefaultDownloadDir;
            VideoDirBox.Text = st.VideoDownloadDir;
            ImageDirBox.Text = st.ImageDownloadDir;
            AudioDirBox.Text = st.AudioDownloadDir;
            CategoryDirsPanel.Visibility = FollowDefaultToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
            ProxyBox.Text = _settings.ProxyUrl ?? string.Empty;
            PresetSwatchesControl.ItemsSource = _settings.AccentPresets;
            RefreshAccentSelectionUi();
        }
        finally
        {
            _syncing = false;
        }
    }

    private static string GetDefaultDownloadDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "OmniDownloader");

    private static string ReadCloseBehavior(LocalClientState st) =>
        st.AlwaysRememberCloseBehavior && st.SavedCloseBehavior is "tray" or "exit"
            ? st.SavedCloseBehavior
            : "ask";

    private static void ApplyCloseBehavior(LocalClientState st, string mode)
    {
        var remember = mode is "tray" or "exit";
        st.AlwaysRememberCloseBehavior = remember;
        st.SavedCloseBehavior = remember ? mode : string.Empty;
    }

    private static void SelectComboByTag(ComboBox box, string? tag)
    {
        if (box is null || string.IsNullOrEmpty(tag)) return;
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        if (_disposed) return;
        try
        {
            Localized.RefreshTree(this);
            RefreshAccentSelectionUi();
        }
        catch { }
    }

    private void OnThemeAppearanceChanged(object? sender, (string Theme, bool PureBlack) e)
    {
        if (_disposed || _syncing) return;
        var localTheme = _services.LocalState.Current.Theme;
        if (!string.Equals(localTheme, _selectedTheme, StringComparison.OrdinalIgnoreCase))
        {
            _selectedTheme = localTheme;
            _syncing = true;
            try { SelectComboByTag(ThemeCombo, localTheme); }
            finally { _syncing = false; }
        }
        RefreshAccentSelectionUi();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || !_initialized) return;
        if (e.PropertyName == nameof(SettingsViewModel.ProxyUrl) && !_proxyDirty)
        {
            var value = _settings.ProxyUrl ?? string.Empty;
            if (string.Equals(ProxyBox.Text ?? string.Empty, value, StringComparison.Ordinal)) return;
            _syncing = true;
            try { ProxyBox.Text = value; }
            catch { }
            finally { _syncing = false; }
        }
    }

    private void RefreshAccentSelectionUi()
    {
        if (!_initialized) return;
        var norm = ThemeAccentHelper.NormalizeSetting(_settings.SelectedAccentColor);
        if (SystemAccentDot.Background is not SolidColorBrush dotBrush)
        {
            dotBrush = new SolidColorBrush();
            SystemAccentDot.Background = dotBrush;
        }
        dotBrush.Color = NativeShellHelper.GetSystemAccentColor();
        var isSystem = string.Equals(norm, ThemeAccentHelper.SystemKey, StringComparison.OrdinalIgnoreCase);
        var wasVisible = SystemAccentCheck.Visibility == Visibility.Visible;
        SystemAccentCheck.Visibility = isSystem ? Visibility.Visible : Visibility.Collapsed;
        if (isSystem && !wasVisible && IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            try
            {
                var cv = ElementCompositionPreview.GetElementVisual(SystemAccentCheck);
                var cw = SystemAccentCheck.ActualWidth > 0 ? (float)SystemAccentCheck.ActualWidth : 16f;
                var ch = SystemAccentCheck.ActualHeight > 0 ? (float)SystemAccentCheck.ActualHeight : 16f;
                cv.CenterPoint = new Vector3(cw * 0.5f, ch * 0.5f, 0f);
                cv.StopAnimation("Scale");
                cv.Scale = new Vector3(0.6f, 0.6f, 1f);
                using var spring = cv.Compositor.CreateSpringVector3Animation();
                spring.DampingRatio = 0.72f;
                spring.Period = TimeSpan.FromMilliseconds(Math.Max(28, Motion.ScaledDuration(46)));
                spring.FinalValue = Vector3.One;
                spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Scale", spring);
            }
            catch { }
        }
        else if (!isSystem)
        {
            try
            {
                var cv = ElementCompositionPreview.GetElementVisual(SystemAccentCheck);
                cv.StopAnimation("Scale");
                cv.Scale = Vector3.One;
            }
            catch { }
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_initialized || Localized.IsRefreshingSelection) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem { Tag: string code })
        {
            _selectedLanguage = code;
            _settings.SelectedLanguage = code;
            Localized.RefreshTree(this);
            RefreshAccentSelectionUi();
        }
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_initialized || Localized.IsRefreshingSelection) return;
        if (ThemeCombo.SelectedItem is ComboBoxItem { Tag: string theme })
        {
            _selectedTheme = theme;
            _settings.SelectedTheme = theme;
            RefreshAccentSelectionUi();
        }
    }

    private void SystemAccentBtn_Click(object sender, RoutedEventArgs e)
    {
        _selectedAccentColor = ThemeAccentHelper.SystemKey;
        _settings.SelectedAccentColor = ThemeAccentHelper.SystemKey;
        RefreshAccentSelectionUi();
    }

    private void PresetSwatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            _selectedAccentColor = hex;
            _settings.SelectedAccentColor = hex;
            RefreshAccentSelectionUi();
        }
    }

    private void PickerFlyout_Opening(object sender, object e)
    {
        OnboardingColorPicker.Color = _settings.GetPickerInitialColor();
    }

    private void ApplyPickerColorBtn_Click(object sender, RoutedEventArgs e)
    {
        var c = OnboardingColorPicker.Color;
        var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _selectedAccentColor = hex;
        _settings.SelectedAccentColor = hex;
        RefreshAccentSelectionUi();
        try { PickerFlyout.Hide(); } catch { }
    }

    private void FollowDefaultToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncing || CategoryDirsPanel is null) return;
        var showCustom = !FollowDefaultToggle.IsOn;
        if (IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            Motion.AnimateExpandedContainer(CategoryDirsPanel, showCustom);
        }
        else
        {
            Motion.SettleExpandedContainer(CategoryDirsPanel, showCustom);
            CategoryDirsPanel.Visibility = showCustom ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ProxyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || !_initialized) return;
        var text = ProxyBox.Text ?? string.Empty;
        if (string.Equals(text, _settings.ProxyUrl ?? string.Empty, StringComparison.Ordinal)) return;
        if (!_proxyDirty)
        {
            _proxyBeforeEdit = _settings.ProxyUrl ?? string.Empty;
            _proxyDirty = true;
        }
        _settings.ProxyUrl = text;
    }

    private void CloseBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_initialized || Localized.IsRefreshingSelection) return;
        if (CloseBehaviorCombo.SelectedItem is ComboBoxItem { Tag: string mode })
        {
            _selectedCloseBehavior = mode is "tray" or "exit" ? mode : "ask";
        }
    }

    private async void BrowseDefaultDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await PickFolderSafelyAsync();
            if (!string.IsNullOrWhiteSpace(folder)) DefaultDirBox.Text = folder;
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OnboardingOverlay.BrowseDefaultDir", ex);
        }
    }

    private async void BrowseVideoDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await PickFolderSafelyAsync();
            if (!string.IsNullOrWhiteSpace(folder)) VideoDirBox.Text = folder;
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OnboardingOverlay.BrowseVideoDir", ex);
        }
    }

    private async void BrowseImageDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await PickFolderSafelyAsync();
            if (!string.IsNullOrWhiteSpace(folder)) ImageDirBox.Text = folder;
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OnboardingOverlay.BrowseImageDir", ex);
        }
    }

    private async void BrowseAudioDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await PickFolderSafelyAsync();
            if (!string.IsNullOrWhiteSpace(folder)) AudioDirBox.Text = folder;
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OnboardingOverlay.BrowseAudioDir", ex);
        }
    }

    private async Task<string?> PickFolderSafelyAsync()
    {
        var owner = _services.MainWindow ?? _services.Dialogs.OwnerWindow;
        if (owner is null) return null;
        try
        {
            return await NativeShellHelper.PickFolderAsync(owner);
        }
        catch
        {
            return null;
        }
    }

    public void PlayEntrance()
    {
        if (_disposed || _dismissing) return;
        var useMotion = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        if (!useMotion)
        {
            _entrancePending = false;
            SetVisualOpacity(1f);
            return;
        }
        _entrancePending = true;
        SetVisualOpacity(0f);
        if (IsLoaded)
        {
            _entrancePending = false;
            StartEntranceAnimation();
        }
    }

    private void StartEntranceAnimation()
    {
        if (_disposed || _dismissing || !IsLoaded) return;
        var gen = ++_entranceGeneration;
        CancelEntranceBatch();
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            visual.StopAnimation("Opacity");
            visual.Opacity = 0f;
            var compositor = visual.Compositor;
            var durationMs = Motion.ScaledDuration(260);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _entranceBatch = batch;
            _entranceCompleted = (_, _) =>
            {
                if (_disposed || gen != _entranceGeneration) return;
                CancelEntranceBatch();
                try
                {
                    visual.StopAnimation("Opacity");
                    visual.Opacity = 1f;
                }
                catch { }
            };
            batch.Completed += _entranceCompleted;
            using var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
            using var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
            opacity.InsertKeyFrame(1f, 1f, ease);
            opacity.Duration = TimeSpan.FromMilliseconds(durationMs);
            opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Opacity", opacity);
            AnimateForm(entering: true, durationMs);
            batch.End();
        }
        catch
        {
            SetVisualOpacity(1f);
        }
    }

    private void AnimateForm(bool entering, int durationMs)
    {
        if (Motion.QualityLevel == MotionQualityLevel.Off || !Motion.Enabled) return;
        var scaledMs = Math.Max(1, durationMs);
        var isLight = Motion.QualityLevel == MotionQualityLevel.Light;
        var travelY = entering ? (isLight ? 6f : 16f) : (isLight ? 5f : 10f);
        ElementCompositionPreview.SetIsTranslationEnabled(GuideLayout, true);
        var form = ElementCompositionPreview.GetElementVisual(GuideLayout);
        var compositor = form.Compositor;
        using var easing = entering
            ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f))
            : compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        using var slide = compositor.CreateVector3KeyFrameAnimation();
        if (entering) slide.InsertKeyFrame(0, new Vector3(0, travelY, 0));
        else slide.InsertExpressionKeyFrame(0, "this.StartingValue");
        slide.InsertKeyFrame(1, entering ? Vector3.Zero : new Vector3(0, travelY, 0), easing);
        slide.Duration = TimeSpan.FromMilliseconds(scaledMs);
        slide.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        form.StartAnimation("Translation", slide);

        if (!entering || isLight) return;

        // Full 档对标题/表单分组/底部操作区施加 35ms 交错，总时长封顶 260ms。
        var idx = 0;
        foreach (var child in ContentColumn.Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            AnimateStaggerBlock(child, idx++, compositor, easing);
        }
        if (FooterColumn is { Visibility: Visibility.Visible })
        {
            AnimateStaggerBlock(FooterColumn, idx, compositor, easing);
        }
    }

    private static void AnimateStaggerBlock(UIElement element, int index, Compositor compositor, CompositionEasingFunction easing)
    {
        var delayMs = Math.Min(index * MotionProfile.OnboardingStaggerStepMs, 105);
        var durMs = Math.Clamp(MotionProfile.OnboardingStaggerCapMs - delayMs, 120, 200);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var v = ElementCompositionPreview.GetElementVisual(element);
        v.StopAnimation("Opacity");
        v.StopAnimation("Translation");
        v.Opacity = 0f;
        v.Properties.InsertVector3("Translation", new Vector3(0f, 10f, 0f));

        using var op = compositor.CreateScalarKeyFrameAnimation();
        op.InsertExpressionKeyFrame(0f, "this.StartingValue");
        op.InsertKeyFrame(1f, 1f, easing);
        op.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        op.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        op.Duration = TimeSpan.FromMilliseconds(durMs);
        op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        v.StartAnimation("Opacity", op);

        using var tr = compositor.CreateVector3KeyFrameAnimation();
        tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
        tr.InsertKeyFrame(1f, Vector3.Zero, easing);
        tr.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        tr.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        tr.Duration = TimeSpan.FromMilliseconds(durMs);
        tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        v.StartAnimation("Translation", tr);
    }

    private void SkipBtn_Click(object sender, RoutedEventArgs e) => Dismiss(skipped: true);

    private void StartBtn_Click(object sender, RoutedEventArgs e) => Dismiss(skipped: false);

    private void Dismiss(bool skipped)
    {
        if (_dismissing || _disposed) return;
        _dismissing = true;
        _entrancePending = false;
        var gen = ++_dismissGeneration;
        // Keep the transparent root hit-testable until removal so a second click
        // cannot reach the page underneath during the fade.
        GuideLayout.IsHitTestVisible = false;
        _entranceGeneration++;
        CancelEntranceBatch();
        try
        {
            ApplyChoices(skipped);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OnboardingOverlay.ApplyChoices", ex);
        }
        StartExitAnimation(gen);
    }

    private void ApplyChoices(bool skipped)
    {
        var svm = _settings;
        var st = _services.LocalState.Current;
        var defaultDir = GetDefaultDownloadDir();
        if (!skipped)
        {
            st.Language = _selectedLanguage;
            st.Theme = _selectedTheme;
            st.AccentColor = _selectedAccentColor;
            st.FollowDefaultDownloadDir = FollowDefaultToggle.IsOn;
            st.VideoDownloadDir = (VideoDirBox.Text ?? string.Empty).Trim();
            st.ImageDownloadDir = (ImageDirBox.Text ?? string.Empty).Trim();
            st.AudioDownloadDir = (AudioDirBox.Text ?? string.Empty).Trim();
            ApplyCloseBehavior(st, _selectedCloseBehavior);
            var chosenDir = (DefaultDirBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(chosenDir))
            {
                chosenDir = defaultDir;
                DefaultDirBox.Text = chosenDir;
            }
            svm.DownloadDir = chosenDir;
            var syncProxy = _proxyDirty;
            var chosenProxy = (svm.ProxyUrl ?? string.Empty).Trim();
            if (syncProxy)
            {
                svm.ApplyOnboardingProxy(chosenProxy);
                _proxyDirty = false;
                _proxyBeforeEdit = null;
            }
            st.HasCompletedOnboarding = true;
            svm.RefreshFromLocalState();
            _services.LocalState.SaveDeferred(0);
            ScheduleBackendSync(syncProxy, chosenProxy);
            return;
        }

        RestorePreviewAppearance();
        RestorePreviewProxy();
        if (!_wasCompleted)
        {
            st.FollowDefaultDownloadDir = true;
            st.VideoDownloadDir = string.Empty;
            st.ImageDownloadDir = string.Empty;
            st.AudioDownloadDir = string.Empty;
            st.AlwaysRememberCloseBehavior = false;
            st.SavedCloseBehavior = string.Empty;
            st.HasCompletedOnboarding = true;
            svm.DownloadDir = defaultDir;
            DefaultDirBox.Text = defaultDir;
            svm.RefreshFromLocalState();
            _services.LocalState.SaveDeferred(0);
            ScheduleBackendSync(syncProxy: false, proxyUrl: string.Empty);
        }
        else
        {
            _services.LocalState.SaveDeferred(0);
        }
    }

    private void RestorePreviewAppearance()
    {
        _syncing = true;
        try
        {
            if (!string.Equals(_settings.SelectedLanguage, _initialLanguage, StringComparison.Ordinal))
                _settings.SelectedLanguage = _initialLanguage;
            if (!string.Equals(_settings.SelectedTheme, _initialTheme, StringComparison.OrdinalIgnoreCase))
                _settings.SelectedTheme = _initialTheme;
            if (!string.Equals(_settings.SelectedAccentColor, _initialAccentColor, StringComparison.OrdinalIgnoreCase))
                _settings.SelectedAccentColor = _initialAccentColor;
            _selectedLanguage = _initialLanguage;
            _selectedTheme = _initialTheme;
            _selectedAccentColor = _initialAccentColor;
            SelectComboByTag(LanguageCombo, _initialLanguage);
            SelectComboByTag(ThemeCombo, _initialTheme);
        }
        finally
        {
            _syncing = false;
        }
        try { Localized.RefreshTree(this); } catch { }
        RefreshAccentSelectionUi();
    }

    private void RestorePreviewProxy()
    {
        if (!_proxyDirty) return;
        _proxyDirty = false;
        var restore = _proxyBeforeEdit ?? _initialProxyUrl;
        _proxyBeforeEdit = null;
        _syncing = true;
        try
        {
            _settings.ProxyUrl = restore;
            ProxyBox.Text = restore;
        }
        catch { }
        finally
        {
            _syncing = false;
        }
    }

    private void ScheduleBackendSync(bool syncProxy, string proxyUrl)
    {
        if (!_services.MainVm.IsBackendConnected) return;
        _ = SyncChoicesToBackendAsync(syncProxy, proxyUrl);
    }

    private async Task SyncChoicesToBackendAsync(bool syncProxy, string proxyUrl)
    {
        try
        {
            var directoriesTask = _settings.SyncExtendedDirectoriesToBackendAsync();
            if (syncProxy)
            {
                await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { ProxyUrl = proxyUrl });
                _services.MainVm.RunOnUi(() => _settings.CompleteOnboardingProxySync(proxyUrl));
            }
            await directoriesTask;
        }
        catch
        {
        }
    }

    private void StartExitAnimation(long gen)
    {
        if (_disposed || gen != _dismissGeneration) return;
        var useMotion = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        if (!useMotion || !IsLoaded || XamlRoot is null)
        {
            CompleteDismiss(gen);
            return;
        }
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            var compositor = visual.Compositor;
            var durationMs = Motion.QualityLevel == MotionQualityLevel.Light ? 120 : 180;
            CancelFadeBatch();
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _fadeBatch = batch;
            _fadeCompleted = (_, _) => CompleteDismiss(gen);
            batch.Completed += _fadeCompleted;
            using var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.8f, 1f));
            using var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
            opacity.InsertKeyFrame(1f, 0f, ease);
            opacity.Duration = TimeSpan.FromMilliseconds(durationMs);
            opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Opacity", opacity);
            AnimateForm(entering: false, durationMs);
            batch.End();

            _fadeTimer ??= DispatcherQueue.CreateTimer();
            _fadeTimer.Stop();
            _fadeTimer.IsRepeating = false;
            _fadeTimer.Tick -= FadeWatchdog_Tick;
            _fadeTimer.Tick += FadeWatchdog_Tick;
            _fadeTimer.Interval = TimeSpan.FromMilliseconds(durationMs + 280);
            _fadeTimer.Start();
        }
        catch
        {
            CompleteDismiss(gen);
        }
    }

    private void FadeWatchdog_Tick(DispatcherQueueTimer sender, object args) => CompleteDismiss(_dismissGeneration);

    private void CompleteDismiss(long gen)
    {
        if (_disposed || gen != _dismissGeneration || _dismissNotified) return;
        _dismissNotified = true;
        _dismissGeneration++;
        CancelFadeBatch();
        CancelEntranceBatch();
        StopFadeTimer();
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            visual.StopAnimation("Opacity");
            visual.Opacity = 0f;
        }
        catch { }
        try { Visibility = Visibility.Collapsed; } catch { }
        DetachEvents();
        try { PickerFlyout?.Hide(); } catch { }
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    private void SetVisualOpacity(float opacity)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            visual.StopAnimation("Opacity");
            visual.Opacity = opacity;
        }
        catch { }
    }

    private void CancelEntranceBatch()
    {
        var batch = _entranceBatch;
        var completed = _entranceCompleted;
        _entranceBatch = null;
        _entranceCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
    }

    private void CancelFadeBatch()
    {
        var batch = _fadeBatch;
        var completed = _fadeCompleted;
        _fadeBatch = null;
        _fadeCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
    }

    private void StopFadeTimer()
    {
        var timer = _fadeTimer;
        _fadeTimer = null;
        if (timer is null) return;
        try
        {
            timer.Stop();
            timer.Tick -= FadeWatchdog_Tick;
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dismissGeneration++;
        _entranceGeneration++;
        _entrancePending = false;
        CancelEntranceBatch();
        CancelFadeBatch();
        StopFadeTimer();
        DetachEvents();
        try { PickerFlyout?.Hide(); } catch { }
    }
}
