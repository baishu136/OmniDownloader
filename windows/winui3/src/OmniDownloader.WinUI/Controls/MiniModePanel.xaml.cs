using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.Foundation;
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
    private string? _lastBottomLine;
    private bool _lastTaskActive;
    private int _statusTextGen;
    private long _statusAnimUntilMs;
    private CompositionScopedBatch? _statusBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _statusCompleted;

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
        _statusTextGen++;
        CancelStatusBatch();
        Bindings.StopTracking();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_attached) return;
        Bindings.Initialize();
        Bindings.Update();
        _attached = true;
        if (MiniStatusText is not null) ElementCompositionPreview.SetIsTranslationEnabled(MiniStatusText, true);
        _lastBottomLine = Vm.DisplayBottomLine;
        _lastTaskActive = Vm.IsTrackedTaskActive;
        SyncTaskProgressBar(Vm.IsTrackedTaskActive, animate: false);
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
        if (e.PropertyName is nameof(MiniModeViewModel.DisplayBottomLine))
        {
            var next = Vm.DisplayBottomLine;
            if (!string.Equals(_lastBottomLine, next, StringComparison.Ordinal))
            {
                _lastBottomLine = next;
                AnimateStatusTextSwap();
            }
        }
        if (e.PropertyName is nameof(MiniModeViewModel.IsTrackedTaskActive))
        {
            var active = Vm.IsTrackedTaskActive;
            if (_lastTaskActive != active)
            {
                _lastTaskActive = active;
                SyncTaskProgressBar(active, animate: true);
            }
        }
    }

    private void AnimateStatusTextSwap()
    {
        if (MiniStatusText is null) return;
        CancelStatusBatch();
        var gen = ++_statusTextGen;
        if (!MiniStatusText.IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            try
            {
                var rv = ElementCompositionPreview.GetElementVisual(MiniStatusText);
                rv.StopAnimation("Translation");
                rv.StopAnimation("Opacity");
                rv.Properties.InsertVector3("Translation", Vector3.Zero);
                rv.Opacity = 1f;
            }
            catch { }
            return;
        }
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(MiniStatusText, true);
            var v = ElementCompositionPreview.GetElementVisual(MiniStatusText);
            var c = v.Compositor;
            var durMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.MiniStatusSwapDuration));
            if (_statusAnimUntilMs <= Environment.TickCount64)
            {
                v.Properties.InsertVector3("Translation", new Vector3(0f, 4f, 0f));
                v.Opacity = 0.15f;
            }
            _statusAnimUntilMs = Environment.TickCount64 + durMs + 16L;

            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            _statusBatch = batch;
            _statusCompleted = (_, _) =>
            {
                if (gen != _statusTextGen || !ReferenceEquals(_statusBatch, batch)) return;
                CancelStatusBatch();
                _statusAnimUntilMs = 0;
                try
                {
                    v.StopAnimation("Translation");
                    v.StopAnimation("Opacity");
                    v.Properties.InsertVector3("Translation", Vector3.Zero);
                    v.Opacity = 1f;
                }
                catch { }
            };
            batch.Completed += _statusCompleted;

            using var ease = Motion.Ease(c);
            using var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
            tr.InsertKeyFrame(1f, Vector3.Zero, ease);
            tr.Duration = TimeSpan.FromMilliseconds(durMs);
            tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Translation", tr);

            using var op = c.CreateScalarKeyFrameAnimation();
            op.InsertExpressionKeyFrame(0f, "this.StartingValue");
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = TimeSpan.FromMilliseconds(durMs);
            op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", op);
            batch.End();
        }
        catch { CancelStatusBatch(); }
    }

    private void CancelStatusBatch()
    {
        var batch = _statusBatch;
        var completed = _statusCompleted;
        _statusBatch = null;
        _statusCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
    }

    private void SyncTaskProgressBar(bool active, bool animate)
    {
        if (MiniTaskProgressBar is null) return;
        if (!animate || !MiniTaskProgressBar.IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            Motion.SettleExpandedContainer(MiniTaskProgressBar, active);
            MiniTaskProgressBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        Motion.AnimateExpandedContainer(MiniTaskProgressBar, active);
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
