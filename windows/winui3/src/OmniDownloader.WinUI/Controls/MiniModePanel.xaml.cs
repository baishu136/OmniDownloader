using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.System;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 极简悬浮小窗主体视图：单行链接输入、右侧立即下载与底部参数/路径信息行
/// </summary>
public sealed partial class MiniModePanel : UserControl
{
    public MiniModeViewModel Vm => AppServices.Current.MainVm.MiniVm;

    private bool _attached;
    private bool _hasStatusErrorOverride;

    public MiniModePanel()
    {
        InitializeComponent();
        DataContext = Vm;

        Loaded += OnLoaded;
        Unloaded += (_, _) => Detach();
        ActualThemeChanged += (_, _) => UpdateStatusForeground();
    }

    internal void Detach()
    {
        if (!_attached) return;
        _attached = false;
        AppServices.Current.Loc.LanguageChanged -= OnLanguageChanged;
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Bindings.StopTracking();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_attached) return;
        Bindings.Initialize();
        Bindings.Update();
        _attached = true;
        AppServices.Current.Loc.LanguageChanged += OnLanguageChanged;
        Vm.PropertyChanged += Vm_PropertyChanged;
        Localized.RefreshTree(this);
        UpdateStatusForeground();
        GlassReadability.Refresh(this);
    }

    internal double ContentHeight(double width)
    {
        Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        return DesiredSize.Height;
    }

    private void OnLanguageChanged(object? sender, string e) => Localized.RefreshTree(this);

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MiniModeViewModel.HasStatusError) or nameof(MiniModeViewModel.HasStatusMessage))
        {
            UpdateStatusForeground();
        }
    }

    private void UpdateStatusForeground()
    {
        if (MiniStatusText is null) return;
        if (!Vm.HasStatusError || !Vm.HasStatusMessage)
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
}
