using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.System;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 小窗模式主体视图：整合链接输入框、右侧一键下载按钮以及可持久化自定义下载参数面板
/// </summary>
public sealed partial class MiniModePanel : UserControl
{
    public MiniModeViewModel Vm => AppServices.Current.MainVm.MiniVm;

    private bool _syncingCombos;
    private bool _attached;
    public event EventHandler? ParametersExpansionChanged;

    public MiniModePanel()
    {
        InitializeComponent();
        DataContext = Vm;

        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            Detach();
        };
        ActualThemeChanged += (_, _) => UpdateStatusForeground();
        ParametersContent.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (ParametersContent.Visibility == Visibility.Collapsed) ParametersRow.Height = GridLength.Auto;
        });
    }

    internal void Detach()
    {
        _attached = false;
        AppServices.Current.Loc.LanguageChanged -= OnLanguageChanged;
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Bindings.StopTracking();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_attached) return;
        Bindings.Initialize(); Bindings.Update();
        _attached = true;
        AppServices.Current.Loc.LanguageChanged += OnLanguageChanged;
        Vm.PropertyChanged += Vm_PropertyChanged;
        Localized.RefreshTree(this); SyncCombosFromVm();
        ApplyParameters(false);
        GlassReadability.Refresh(this);
    }

    private void ParametersToggle_Changed(object sender, RoutedEventArgs args)
    {
        if (!_attached) return;
        Vm.IsParametersExpanded = ParametersToggle.IsChecked == true;
        ApplyParameters(true);
        ParametersExpansionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyParameters(bool animate)
    {
        var expanded = Vm.IsParametersExpanded;
        ParametersChevron.Glyph = "\uE70D";
        Motion.SetChevronExpanded(ParametersChevron, expanded);
        ParametersRow.Height = GridLength.Auto;
        if (animate) Motion.SetVisible(ParametersContent, expanded, Core.Services.MotionProfile.Panel, 4);
        else
        {
            ParametersContent.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            ParametersRow.Height = GridLength.Auto;
        }
        if (expanded) GlassReadability.ContentShown(ParametersContent);
    }

    internal double ContentHeight(double width)
    {
        Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        var height = DesiredSize.Height;
        // During reverse fade the outgoing panel still occupies layout space.
        // Measure the final target once, not on each animation frame.
        if (!Vm.IsParametersExpanded && ParametersContent.Visibility == Visibility.Visible)
            height -= ParametersContent.DesiredSize.Height;
        return height;
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        Localized.RefreshTree(this);
        SyncCombosFromVm();
    }

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MiniModeViewModel.DownloadType)
            or nameof(MiniModeViewModel.MaxHeight)
            or nameof(MiniModeViewModel.CodecPreference)
            or nameof(MiniModeViewModel.Container)
            or nameof(MiniModeViewModel.DynamicRangePreference)
            or nameof(MiniModeViewModel.AudioFormat)
            or nameof(MiniModeViewModel.AllowLowerQuality))
        {
            SyncCombosFromVm();
        }
        else if (e.PropertyName == nameof(MiniModeViewModel.HasStatusError))
        {
            UpdateStatusForeground();
        }
        if (e.PropertyName == nameof(MiniModeViewModel.DownloadType) && Vm.IsParametersExpanded && IsLoaded)
        {
            if (Vm.ShowVideoQualityOptions == Visibility.Visible && MiniVideoOptionsPanel is not null)
                Motion.Arrive(MiniVideoOptionsPanel, Core.Services.MotionProfile.Transient, y: 4, initialOpacity: 0.2f);
            else if (Vm.ShowAudioFormatOptions == Visibility.Visible && MiniAudioFormatCombo is not null)
                Motion.Arrive(MiniAudioFormatCombo, Core.Services.MotionProfile.Transient, y: 4, initialOpacity: 0.2f);
        }
    }

    private bool _hasStatusErrorOverride;

    private void UpdateStatusForeground()
    {
        if (MiniStatusText is null) return;
        if (!Vm.HasStatusError)
        {
            if (!_hasStatusErrorOverride) return;
            MiniStatusText.Foreground = WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorSecondaryBrush") ?? MiniStatusText.Foreground;
            _hasStatusErrorOverride = false;
            return;
        }
        if (WindowMaterialPalette.ResolveThemeBrush(this, "SystemFillColorCriticalBrush") is { } b)
        {
            MiniStatusText.Foreground = b;
            _hasStatusErrorOverride = true;
        }
    }

    private void SyncCombosFromVm()
    {
        _syncingCombos = true;
        try
        {
            SelectComboByTag(MiniDownloadTypeCombo, Vm.DownloadType, 0);
            SelectComboByTag(MiniResolutionCombo, Vm.MaxHeight.ToString(), 0);
            SelectComboByTag(MiniCodecCombo, Vm.CodecPreference, 0);
            SelectComboByTag(MiniContainerCombo, Vm.Container, 0);
            SelectComboByTag(MiniDynamicRangeCombo, Vm.DynamicRangePreference, 0);
            SelectComboByTag(MiniFallbackCombo, Vm.AllowLowerQuality ? "lower" : "exact", 0);
            SelectComboByTag(MiniAudioFormatCombo, Vm.AudioFormat, 0);
        }
        finally
        {
            _syncingCombos = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag, int fallbackIndex)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > fallbackIndex) combo.SelectedIndex = fallbackIndex;
    }

    private void MiniUrlInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            if (Vm.CanSubmit)
            {
                _ = Vm.SubmitQuickDownloadAsync();
            }
        }
    }

    private void MiniDownloadTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniDownloadTypeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.DownloadType = tag;
        }
    }

    private void MiniResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniResolutionCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag && int.TryParse(tag, out var h))
        {
            Vm.MaxHeight = h;
        }
    }

    private void MiniCodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniCodecCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.CodecPreference = tag;
        }
    }

    private void MiniContainerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniContainerCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.Container = tag;
        }
    }

    private void MiniDynamicRangeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniDynamicRangeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.DynamicRangePreference = tag;
        }
    }

    private void MiniFallbackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniFallbackCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.AllowLowerQuality = !string.Equals(tag, "exact", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void MiniAudioFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || Localized.IsRefreshingSelection) return;
        if (MiniAudioFormatCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.AudioFormat = tag;
        }
    }
}
