using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.UI;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 首次使用引导弹窗：依次配置主题色设置、下载保存目录（含跟随默认目录/视频/图片含GIF/音频）及是否开启网页服务
/// </summary>
public sealed partial class OnboardingDialog : ContentDialog
{
    private readonly AppServices _services;
    private int _stepIndex;
    private bool _syncing;
    private bool _initialized;
    private string _selectedLanguage;
    private string _selectedTheme;
    private string _selectedAccentColor;
    private readonly string _initialLanguage;
    private readonly string _initialTheme;
    private readonly string _initialAccentColor;

    public OnboardingDialog(AppServices services)
    {
        _services = services;
        InitializeComponent();
        _initialized = true;

        var st = _services.LocalState.Current;
        _initialLanguage = _selectedLanguage = st.Language;
        _initialTheme = _selectedTheme = st.Theme;
        _initialAccentColor = _selectedAccentColor = ThemeAccentHelper.NormalizeSetting(st.AccentColor);

        Loaded += OnboardingDialog_Loaded;
        Unloaded += (_, _) => _services.Loc.LanguageChanged -= Loc_LanguageChanged;
        _services.Loc.LanguageChanged += Loc_LanguageChanged;

        InitializeValuesFromState();
        SetStep(0);
    }

    private void OnboardingDialog_Loaded(object sender, RoutedEventArgs e)
    {
        Localized.RefreshTree(this);
        UpdateNavButtonsText();
    }

    private void Loc_LanguageChanged(object? sender, string e)
    {
        Localized.RefreshTree(this);
        RefreshAccentUi();
        UpdateNavButtonsText();
    }

    private void InitializeValuesFromState()
    {
        _syncing = true;
        try
        {
            var st = _services.LocalState.Current;
            SelectComboByTag(LanguageCombo, _selectedLanguage);
            SelectComboByTag(ThemeCombo, _selectedTheme);

            var fallbackDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "OmniDownloader");
            DefaultDirBox.Text = string.IsNullOrWhiteSpace(_services.MainVm.SettingsVm.DownloadDir)
                ? fallbackDir
                : _services.MainVm.SettingsVm.DownloadDir;

            FollowDefaultToggle.IsOn = st.FollowDefaultDownloadDir;
            VideoDirBox.Text = st.VideoDownloadDir;
            ImageDirBox.Text = st.ImageDownloadDir;
            AudioDirBox.Text = st.AudioDownloadDir;
            CategoryDirsPanel.Visibility = FollowDefaultToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;

            RefreshAccentUi();
        }
        finally
        {
            _syncing = false;
        }
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
    }

    private void SetStep(int index)
    {
        var clamped = Math.Clamp(index, 0, 1);
        var changed = _initialized && IsLoaded && _stepIndex != clamped;
        var forward = clamped > _stepIndex;
        _stepIndex = clamped;
        StepAppearancePanel.Visibility = _stepIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        StepDirsPanel.Visibility = _stepIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (changed)
        {
            var target = _stepIndex == 0 ? (UIElement)StepAppearancePanel : StepDirsPanel;
            NativeShellHelper.PlayFadeIn(
                target,
                durationMs: MotionProfile.Transient,
                fromOffsetX: forward ? MotionProfile.EntryDistance : -MotionProfile.EntryDistance);
        }

        _syncing = true;
        try
        {
            StepBar.SelectedItem = _stepIndex == 1 ? Step1Item : Step0Item;
        }
        finally
        {
            _syncing = false;
        }

        UpdateNavButtonsText();
    }

    private void UpdateNavButtonsText()
    {
        var loc = _services.Loc;
        SecondaryButtonText = _stepIndex > 0 ? loc.T("上一步") : string.Empty;
        PrimaryButtonText = _stepIndex < 1 ? loc.T("下一步") : loc.T("完成配置");
        CloseButtonText = loc.T("跳过设置");
    }

    private void RefreshAccentUi()
    {
        var loc = _services.Loc;
        var norm = ThemeAccentHelper.NormalizeSetting(_selectedAccentColor);
        if (norm == ThemeAccentHelper.SystemKey)
        {
            AccentPreviewLabel.Text = loc.T("跟随系统");
            if (Application.Current?.Resources is not null &&
                Application.Current.Resources.TryGetValue("SystemAccentColor", out var sysObj) &&
                sysObj is Color sysCol)
            {
                AccentPreviewDot.Background = new SolidColorBrush(sysCol);
            }
            else
            {
                AccentPreviewDot.Background = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212));
            }
        }
        else if (ThemeAccentHelper.TryParseHexRgb(norm, out var rgb))
        {
            var preset = ThemeAccentHelper.Presets.FirstOrDefault(p => string.Equals(p.Key, norm, StringComparison.OrdinalIgnoreCase));
            AccentPreviewLabel.Text = preset is not null ? $"{loc.T(preset.NameKey)} ({norm})" : norm;
            AccentPreviewDot.Background = new SolidColorBrush(Color.FromArgb(255, rgb.R, rgb.G, rgb.B));
        }

        var items = new List<ThemeColorSwatchItem>();
        foreach (var preset in ThemeAccentHelper.Presets)
        {
            if (preset.Key == ThemeAccentHelper.SystemKey) continue;
            if (!ThemeAccentHelper.TryParseHexRgb(preset.PreviewHex, out var rgb)) continue;
            var darkCheck = ThemeAccentHelper.ShouldUseDarkForeground(rgb);
            items.Add(new ThemeColorSwatchItem
            {
                Key = preset.Key,
                ToolTipText = $"{loc.T(preset.NameKey)} ({preset.Key})",
                SwatchBrush = new SolidColorBrush(Color.FromArgb(255, rgb.R, rgb.G, rgb.B)),
                CheckBrush = new SolidColorBrush(darkCheck ? Colors.Black : Colors.White),
                IsSelected = string.Equals(norm, preset.Key, StringComparison.OrdinalIgnoreCase)
            });
        }
        PresetSwatchesControl.ItemsSource = items;
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Localized.IsRefreshingSelection) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string code)
        {
            _selectedLanguage = code;
            _services.MainVm.SettingsVm.SelectedLanguage = code;
        }
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Localized.IsRefreshingSelection) return;
        if (ThemeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string theme)
        {
            _selectedTheme = theme;
            _services.MainVm.SettingsVm.SelectedTheme = theme;
            RequestedTheme = theme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => _services.Dialogs.OwnerWindow?.Content is FrameworkElement root ? root.ActualTheme : ElementTheme.Default
            };
        }
    }

    private void SystemAccentBtn_Click(object sender, RoutedEventArgs e)
    {
        _selectedAccentColor = ThemeAccentHelper.SystemKey;
        _services.MainVm.SettingsVm.SelectedAccentColor = ThemeAccentHelper.SystemKey;
        RefreshAccentUi();
    }

    private void PresetSwatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            _selectedAccentColor = hex;
            _services.MainVm.SettingsVm.SelectedAccentColor = hex;
            RefreshAccentUi();
        }
    }

    private void PickerFlyout_Opening(object sender, object e)
    {
        if (ThemeAccentHelper.TryParseHexRgb(_selectedAccentColor, out var rgb))
        {
            OnboardingColorPicker.Color = Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
        }
        else
        {
            OnboardingColorPicker.Color = Color.FromArgb(255, 59, 91, 219);
        }
    }

    private void ApplyPickerColorBtn_Click(object sender, RoutedEventArgs e)
    {
        var c = OnboardingColorPicker.Color;
        var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _selectedAccentColor = hex;
        _services.MainVm.SettingsVm.SelectedAccentColor = hex;
        RefreshAccentUi();
        PickerFlyout.Hide();
    }

    private void FollowDefaultToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncing || CategoryDirsPanel is null) return;
        var showCustom = !FollowDefaultToggle.IsOn;
        if (IsLoaded && Motion.Enabled) Motion.SetVisible(CategoryDirsPanel, showCustom, MotionProfile.Panel, 4);
        else CategoryDirsPanel.Visibility = showCustom ? Visibility.Visible : Visibility.Collapsed;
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
            AppServices.WriteCrashLog("BrowseDefaultDir_Click", ex);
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
            AppServices.WriteCrashLog("BrowseVideoDir_Click", ex);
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
            AppServices.WriteCrashLog("BrowseImageDir_Click", ex);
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
            AppServices.WriteCrashLog("BrowseAudioDir_Click", ex);
        }
    }

    private async Task<string?> PickFolderSafelyAsync()
    {
        var owner = _services.Dialogs.OwnerWindow;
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

    private void StepBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized || _syncing) return;
        if (sender.SelectedItem is SelectorBarItem item && int.TryParse(item.Tag as string, out var idx))
        {
            SetStep(idx);
        }
    }

    private void OnboardingDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_stepIndex < 1)
        {
            args.Cancel = true;
            SetStep(_stepIndex + 1);
            return;
        }
        SaveAndApplyChoices();
    }

    private void OnboardingDialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_stepIndex > 0)
        {
            args.Cancel = true;
            SetStep(_stepIndex - 1);
        }
    }

    private void OnboardingDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // 若用户在预览阶段切换过语言、主题或强调色但选择跳过，回滚临时预览以免污染现有外观配置
        var svm = _services.MainVm.SettingsVm;
        if (!string.Equals(svm.SelectedLanguage, _initialLanguage, StringComparison.Ordinal))
        {
            svm.SelectedLanguage = _initialLanguage;
        }
        if (!string.Equals(svm.SelectedTheme, _initialTheme, StringComparison.OrdinalIgnoreCase))
        {
            svm.SelectedTheme = _initialTheme;
        }
        if (!string.Equals(svm.SelectedAccentColor, _initialAccentColor, StringComparison.OrdinalIgnoreCase))
        {
            svm.SelectedAccentColor = _initialAccentColor;
        }

        var st = _services.LocalState.Current;
        st.HasCompletedOnboarding = true;
        _services.LocalState.Save();
    }

    private void SaveAndApplyChoices()
    {
        var st = _services.LocalState.Current;
        st.Language = _selectedLanguage;
        st.Theme = _selectedTheme;
        st.AccentColor = _selectedAccentColor;
        st.FollowDefaultDownloadDir = FollowDefaultToggle.IsOn;
        st.VideoDownloadDir = VideoDirBox.Text.Trim();
        st.ImageDownloadDir = ImageDirBox.Text.Trim();
        st.AudioDownloadDir = AudioDirBox.Text.Trim();
        st.HasCompletedOnboarding = true;
        _services.LocalState.Save();

        var svm = _services.MainVm.SettingsVm;
        if (!string.IsNullOrWhiteSpace(DefaultDirBox.Text))
        {
            svm.DownloadDir = DefaultDirBox.Text.Trim();
        }
        svm.RefreshFromLocalState();

        if (_services.MainVm.IsBackendConnected)
        {
            _ = svm.SyncExtendedDirectoriesToBackendAsync();
        }
    }
}
