using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;

namespace OmniDownloader.WinUI.Services;

public enum CloseAppDecision
{
    Cancel,
    MinimizeToTray,
    Exit
}

public sealed record CloseAppPromptResult(CloseAppDecision Decision, bool RememberChoice);

/// <summary>
/// 统一托管主窗口句柄与 ContentDialog XamlRoot：
/// 使用异步互斥锁严格串行化弹窗展示，杜绝 WinUI 3 多重 ContentDialog 并发导致的 COM 闪退。
/// </summary>
public sealed class DialogService : IDisposable
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private WeakReference<ContentDialog>? _activeDialog;
    private Window? _owner;
    private DispatcherQueue? _dispatcher;
    private volatile bool _disposed;
    private int _gateWaiters;

    public Window? OwnerWindow => _owner;

    /// <summary>当前是否有模态弹窗正占用串行门控（防止双击设置卡片反复排队弹框）。</summary>
    internal bool IsAnyDialogOpen => _dialogGate.CurrentCount == 0;

    /// <summary>看门狗取证用：当前活跃弹窗类型与信号量等待数（不触碰 UI 线程）。</summary>
    internal string DescribeDiagnostics()
    {
        var active = "none";
        try
        {
            if (_activeDialog is not null && _activeDialog.TryGetTarget(out var dialog)) active = dialog.GetType().Name;
        }
        catch
        {
        }
        return $"active={active};gateWaiters={Volatile.Read(ref _gateWaiters)};held={(_dialogGate.CurrentCount == 0 ? 1 : 0)}";
    }

    public void Attach(Window owner)
    {
        _owner = owner;
        _dispatcher = owner?.DispatcherQueue;
    }

    private XamlRoot? TryGetXamlRoot() => _disposed ? null : _owner?.Content?.XamlRoot;


    /// <summary>把当前主题的近黑色低透明度遮罩写入弹窗 / 根视觉树 / 应用资源，杜绝系统浅色白罩。</summary>
    private static void ApplySmokeResources(ContentDialog dialog, FrameworkElement? root, bool dark)
    {
        try
        {
            var isCatalog = dialog is Controls.PlatformCatalogDialog;
            var alpha = Core.Services.DialogSurfacePolicy.ResolveDefaultSmokeAlpha(
                dark, GlassEnvironment.HighContrast, isLightDismissCatalog: isCatalog);
            var smoke = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(alpha, 10, 12, 16));
            ApplyTo(dialog.Resources, dark, smoke);
            if (root is not null) ApplyTo(root.Resources, dark, smoke);
            if (Application.Current?.Resources is { } appResources) ApplyTo(appResources, dark, smoke);
        }
        catch { }

        static void ApplyTo(ResourceDictionary dictionary, bool dark, Microsoft.UI.Xaml.Media.Brush brush)
        {
            var themeKey = dark ? "Default" : "Light";
            if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themeValue) && themeValue is ResourceDictionary theme)
            {
                theme["ContentDialogSmokeFill"] = brush;
                theme["SmokeFillColorDefaultBrush"] = brush;
            }
            dictionary["ContentDialogSmokeFill"] = brush;
            dictionary["SmokeFillColorDefaultBrush"] = brush;
        }
    }

    private static void PrepareDialog(ContentDialog dialog, Window? owner, XamlRoot xamlRoot)
    {
        dialog.XamlRoot = xamlRoot;
        dialog.CornerRadius = new CornerRadius(8);
        if (dialog.Title is string && dialog.TitleTemplate is null)
            dialog.TitleTemplate = (DataTemplate)Application.Current.Resources["OmniDialogTitleTemplate"];
        FrameworkElement? root = owner?.Content as FrameworkElement;
        var dark = root?.ActualTheme == ElementTheme.Dark;
        // 必须在 ShowAsync 之前锁定主题，避免弹窗与 SmokeLayerBackground 以浅色默认主题渲染出白罩
        dialog.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        ApplySmokeResources(dialog, root, dark);
        NativeShellHelper.ConfigureDialogSurface(dialog, owner);

        // NativeShellHelper.ConfigureDialogSurface 已明确禁止将居中的 BackgroundElement 交给 Composition，
        // 否则 WinUI 命中测试会将偏移量翻倍导致弹窗内按钮无法点击；此处保留原生模板行为。
        if (root is not null)
        {
            void OnOwnerThemeChanged(FrameworkElement s, object args)
            {
                var nextDark = s.ActualTheme == ElementTheme.Dark;
                dialog.RequestedTheme = nextDark ? ElementTheme.Dark : ElementTheme.Light;
                ApplySmokeResources(dialog, s, nextDark);
            }
            void OnDialogClosed(ContentDialog s, ContentDialogClosedEventArgs args)
            {
                s.Closed -= OnDialogClosed;
                root.ActualThemeChanged -= OnOwnerThemeChanged;
            }
            root.ActualThemeChanged += OnOwnerThemeChanged;
            dialog.Closed += OnDialogClosed;
        }
    }

    private static FrameworkElement? FindNamedElement(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal)) return fe;
            if (FindNamedElement(child, name) is { } nested) return nested;
        }
        return null;
    }

    private async Task<ContentDialogResult> ShowSerialOnUiAsync(Func<ContentDialog> factory, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        if (_disposed || _dispatcher is null) return ContentDialogResult.None;
        var cancelToken = _disposeCts.Token;

        Interlocked.Increment(ref _gateWaiters);
        Helpers.UiHangWatchdog.Record("dialog", "wait " + caller);
        try
        {
            await _dialogGate.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            Interlocked.Decrement(ref _gateWaiters);
        }
        Helpers.UiHangWatchdog.Record("dialog", "acquired " + caller);

        try
        {
            if (_disposed || _dispatcher is null) return ContentDialogResult.None;
            var tcs = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            var enqueued = _dispatcher.TryEnqueue(async () =>
            {
                ContentDialog? dialog = null;
                try
                {
                    var xamlRoot = TryGetXamlRoot();
                    if (xamlRoot is null)
                    {
                        tcs.TrySetResult(ContentDialogResult.None);
                        return;
                    }
                    dialog = factory();
                    _activeDialog = new WeakReference<ContentDialog>(dialog);
                    PrepareDialog(dialog, _owner, xamlRoot);
                    Helpers.UiHangWatchdog.Record("dialog", "show " + dialog.GetType().Name);
                    var res = await dialog.ShowAsync();
                    Helpers.UiHangWatchdog.Record("dialog", "shown " + res);
                    tcs.TrySetResult(res);
                }
                catch
                {
                    tcs.TrySetResult(ContentDialogResult.None);
                }
                finally
                {
                    if (dialog is not null && _activeDialog is not null &&
                        _activeDialog.TryGetTarget(out var current) && ReferenceEquals(current, dialog))
                    {
                        _activeDialog = null;
                    }
                }
            });

            if (!enqueued) return ContentDialogResult.None;
            return await tcs.Task.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            try { _dialogGate.Release(); } catch { }
            Helpers.UiHangWatchdog.Record("dialog", "release " + caller);
        }
    }

    public async Task<bool> ConfirmAsync(
        string title,
        string message,
        string primaryText = "确认",
        string closeText = "取消",
        bool destructive = false)
    {
        var result = await ShowSerialOnUiAsync(() =>
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.WrapWholeWords
                },
                PrimaryButtonText = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance.T(primaryText),
                CloseButtonText = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance.T(closeText),
                DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary
            };
            if (destructive)
            {
                NativeShellHelper.ApplyDestructiveDialogButtonStyle(dialog, _owner, active: true);
            }
            return dialog;
        });
        return result == ContentDialogResult.Primary;
    }

    public Task<ContentDialogResult> ConfirmThreeWayAsync(
        string title,
        string message,
        string primaryText,
        string secondaryText,
        string closeText = "取消",
        bool primaryDestructive = false)
    {
        return ShowSerialOnUiAsync(() =>
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.WrapWholeWords
                },
                PrimaryButtonText = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance.T(primaryText),
                SecondaryButtonText = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance.T(secondaryText),
                CloseButtonText = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance.T(closeText),
                DefaultButton = ContentDialogButton.Close
            };
            if (primaryDestructive)
            {
                NativeShellHelper.ApplyDestructiveDialogButtonStyle(dialog, _owner, active: true);
            }
            return dialog;
        });
    }

    public async Task ShowMessageAsync(string title, string message, string closeText = "关闭")
    {
        await ShowSerialOnUiAsync(() => new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            },
            CloseButtonText = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance.T(closeText)
        });
    }

    /// <summary>
    /// 展示完整错误日志详情弹窗，支持一键复制与跳转设置修复（账号/网络）
    /// </summary>
    public async Task ShowErrorDetailAsync(
        string title,
        string detail,
        string? settingsButtonText = null,
        Action? onNavigateSettings = null)
    {
        var loc = OmniDownloader.WinUI.Core.Services.LocalizationService.Instance;
        var res = await ShowSerialOnUiAsync(() =>
        {
            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(new TextBlock
            {
                Text = detail,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });

            var copyBtn = new Button { Content = loc.T("复制错误日志") };
            copyBtn.Click += (_, _) =>
            {
                NativeShellHelper.CopyText(detail);
                copyBtn.Content = loc.T("已复制错误日志");
            };
            stack.Children.Add(copyBtn);

            var dialog = new ContentDialog
            {
                Title = title,
                Content = new ScrollViewer { MaxHeight = 360, Content = stack },
                CloseButtonText = loc.T("关闭"),
                DefaultButton = ContentDialogButton.Close
            };

            if (!string.IsNullOrWhiteSpace(settingsButtonText) && onNavigateSettings is not null)
            {
                dialog.PrimaryButtonText = settingsButtonText;
                dialog.DefaultButton = ContentDialogButton.Primary;
            }
            return dialog;
        });

        if (res == ContentDialogResult.Primary && onNavigateSettings is not null)
        {
            onNavigateSettings();
        }
    }

    /// <summary>组件详情弹窗（设置页与商店外部复用）：走统一互斥通道与高斯模糊背景。</summary>
    public Task<ContentDialogResult> ShowComponentDetailAsync(OmniDownloader.WinUI.Core.Models.ManagedComponentItem item) =>
        ShowCustomDialogAsync(new Controls.ComponentDetailDialog(item));

    /// <summary>统一风格的二次确认弹窗（主题、烟罩、互斥通道与普通弹窗一致）。</summary>
    public Task<ContentDialogResult> ShowConfirmAsync(string title, string content, string primaryText, string closeText, bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = content, TextWrapping = TextWrapping.WrapWholeWords },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Close
        };
        if (destructive && Application.Current.Resources.TryGetValue("OmniDangerButtonStyle", out var style) && style is Style danger)
        {
            dialog.PrimaryButtonStyle = danger;
        }
        return ShowCustomDialogAsync(dialog);
    }

    public async Task<ContentDialogResult> ShowCustomDialogAsync(ContentDialog dialog)
    {
        if (_disposed || dialog is null) return ContentDialogResult.None;
        var cancelToken = _disposeCts.Token;

        Interlocked.Increment(ref _gateWaiters);
        Helpers.UiHangWatchdog.Record("dialog", "wait custom");
        try
        {
            await _dialogGate.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            Interlocked.Decrement(ref _gateWaiters);
        }
        Helpers.UiHangWatchdog.Record("dialog", "acquired custom");

        try
        {
            if (_disposed) return ContentDialogResult.None;
            if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        var xr = TryGetXamlRoot();
                        if (xr is null) { tcs.TrySetResult(ContentDialogResult.None); return; }
                        _activeDialog = new WeakReference<ContentDialog>(dialog);
                        PrepareDialog(dialog, _owner, xr);
                        tcs.TrySetResult(await dialog.ShowAsync());
                    }
                    catch
                    {
                        tcs.TrySetResult(ContentDialogResult.None);
                    }
                    finally
                    {
                        if (_activeDialog is not null && _activeDialog.TryGetTarget(out var current) && ReferenceEquals(current, dialog))
                        {
                            _activeDialog = null;
                        }
                    }
                }))
                {
                    return ContentDialogResult.None;
                }
                return await tcs.Task.WaitAsync(cancelToken).ConfigureAwait(false);
            }

            var xamlRoot = TryGetXamlRoot();
            if (xamlRoot is null) return ContentDialogResult.None;
            PrepareDialog(dialog, _owner, xamlRoot);
            _activeDialog = new WeakReference<ContentDialog>(dialog);
            Helpers.UiHangWatchdog.Record("dialog", "show " + dialog.GetType().Name);
            try
            {
                return await dialog.ShowAsync();
            }
            catch
            {
                return ContentDialogResult.None;
            }
            finally
            {
                if (_activeDialog is not null && _activeDialog.TryGetTarget(out var current) && ReferenceEquals(current, dialog))
                {
                    _activeDialog = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            try { _dialogGate.Release(); } catch { }
            Helpers.UiHangWatchdog.Record("dialog", "release custom");
        }
    }

    /// <summary>
    /// 关闭主窗口确认弹窗：询问「是否关闭应用 是 / 最小化到托盘 / 否」并提供「始终保存选择」复选框
    /// </summary>
    public async Task<CloseAppPromptResult> ShowCloseAppPromptAsync(Func<string, string> translate)
    {
        if (_disposed || _dispatcher is null)
        {
            return new CloseAppPromptResult(CloseAppDecision.Cancel, false);
        }

        var cancelToken = _disposeCts.Token;
        bool acquired;
        try
        {
            acquired = await _dialogGate.WaitAsync(TimeSpan.FromMilliseconds(250), cancelToken).ConfigureAwait(false);
            if (!acquired)
            {
                // 若存在未关闭的其他前置弹窗阻塞关闭动作，先尝试收起该前置弹窗，避免点击窗口关闭时看似永久卡死。
                if (_activeDialog is not null && _activeDialog.TryGetTarget(out var blocking))
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        try { blocking.Hide(); } catch { }
                    });
                }
                acquired = await _dialogGate.WaitAsync(TimeSpan.FromSeconds(1), cancelToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return new CloseAppPromptResult(CloseAppDecision.Cancel, false);
        }

        if (!acquired)
        {
            return new CloseAppPromptResult(CloseAppDecision.Cancel, false);
        }

        try
        {
            if (_disposed || _dispatcher is null)
            {
                return new CloseAppPromptResult(CloseAppDecision.Cancel, false);
            }

            var tcs = new TaskCompletionSource<CloseAppPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueued = _dispatcher.TryEnqueue(async () =>
            {
                ContentDialog? dialog = null;
                try
                {
                    var xr = TryGetXamlRoot();
                    if (xr is null)
                    {
                        tcs.TrySetResult(new CloseAppPromptResult(CloseAppDecision.Cancel, false));
                        return;
                    }

                    var rememberCheck = new CheckBox
                    {
                        Content = translate("始终保存选择"),
                        IsChecked = false
                    };
                    var body = new StackPanel { Spacing = 12 };
                    body.Children.Add(new TextBlock
                    {
                        Text = translate("是否关闭应用？"),
                        TextWrapping = TextWrapping.WrapWholeWords
                    });
                    body.Children.Add(rememberCheck);

                    dialog = new ContentDialog
                    {
                        Title = translate("关闭应用"),
                        Content = body,
                        PrimaryButtonText = translate("是"),
                        SecondaryButtonText = translate("最小化到托盘"),
                        CloseButtonText = translate("否"),
                        DefaultButton = ContentDialogButton.Close
                    };
                    _activeDialog = new WeakReference<ContentDialog>(dialog);
                    PrepareDialog(dialog, _owner, xr);
                    var res = await dialog.ShowAsync();
                    var decision = res switch
                    {
                        ContentDialogResult.Primary => CloseAppDecision.Exit,
                        ContentDialogResult.Secondary => CloseAppDecision.MinimizeToTray,
                        _ => CloseAppDecision.Cancel
                    };
                    tcs.TrySetResult(new CloseAppPromptResult(decision, rememberCheck.IsChecked == true));
                }
                catch
                {
                    tcs.TrySetResult(new CloseAppPromptResult(CloseAppDecision.Cancel, false));
                }
                finally
                {
                    if (dialog is not null && _activeDialog is not null &&
                        _activeDialog.TryGetTarget(out var current) && ReferenceEquals(current, dialog))
                    {
                        _activeDialog = null;
                    }
                }
            });

            if (!enqueued) return new CloseAppPromptResult(CloseAppDecision.Cancel, false);
            return await tcs.Task.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new CloseAppPromptResult(CloseAppDecision.Cancel, false);
        }
        finally
        {
            try { _dialogGate.Release(); } catch { }
        }
    }

    public async Task<bool> ShowUserAgreementPromptAsync(UserAgreementDocument document, bool isUpdate, Func<string, string> t)
    {
        if (_disposed || _dispatcher is null) return false;
        var cancelToken = _disposeCts.Token;
        try
        {
            await _dialogGate.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueued = _dispatcher.TryEnqueue(async () =>
            {
                Controls.UserAgreementDialog? dialog = null;
                try
                {
                    var xamlRoot = TryGetXamlRoot();
                    if (xamlRoot is null)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }
                    dialog = new Controls.UserAgreementDialog(document, requireConsent: true, isUpdate, t);
                    PrepareDialog(dialog, _owner, xamlRoot);
                    _activeDialog = new WeakReference<ContentDialog>(dialog);
                    await dialog.ShowAsync();
                    tcs.TrySetResult(dialog.Accepted);
                }
                catch
                {
                    tcs.TrySetResult(false);
                }
                finally
                {
                    if (dialog is not null && _activeDialog is not null &&
                        _activeDialog.TryGetTarget(out var current) && ReferenceEquals(current, dialog))
                    {
                        _activeDialog = null;
                    }
                }
            });

            if (!enqueued) return false;
            return await tcs.Task.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            try { _dialogGate.Release(); } catch { }
        }
    }

    public async Task ShowUserAgreementViewerAsync(UserAgreementDocument document, Func<string, string> t)
    {
        if (_disposed || _dispatcher is null) return;
        var cancelToken = _disposeCts.Token;
        try
        {
            await _dialogGate.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueued = _dispatcher.TryEnqueue(async () =>
            {
                Controls.UserAgreementDialog? dialog = null;
                try
                {
                    var xamlRoot = TryGetXamlRoot();
                    if (xamlRoot is null)
                    {
                        tcs.TrySetResult();
                        return;
                    }
                    dialog = new Controls.UserAgreementDialog(document, requireConsent: false, isUpdate: false, t);
                    PrepareDialog(dialog, _owner, xamlRoot);
                    _activeDialog = new WeakReference<ContentDialog>(dialog);
                    await dialog.ShowAsync();
                    tcs.TrySetResult();
                }
                catch
                {
                    tcs.TrySetResult();
                }
                finally
                {
                    if (dialog is not null && _activeDialog is not null &&
                        _activeDialog.TryGetTarget(out var current) && ReferenceEquals(current, dialog))
                    {
                        _activeDialog = null;
                    }
                }
            });

            if (!enqueued) return;
            await tcs.Task.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            try { _dialogGate.Release(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }
        if (_activeDialog is not null && _activeDialog.TryGetTarget(out var blocking))
        {
            _dispatcher?.TryEnqueue(() =>
            {
                try { blocking.Hide(); } catch { }
            });
        }
        try { _disposeCts.Dispose(); } catch { }
        try { _dialogGate.Dispose(); } catch { }
        _activeDialog = null;
        _owner = null;
        _dispatcher = null;
    }
}
