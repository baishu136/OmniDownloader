using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.Views;

namespace OmniDownloader.WinUI;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? _layoutTimeout;
    private Page? _checkingPage;
    private Page? _failedPage;
    private int _layoutAttempts;
    private bool _resumeRecovery;
    private bool _promptingRecovery;
    private long _lastRecoveryPrompt;
#if PERFORMANCE_PROBE
    internal bool? ProbeResetChoice { get; set; }
    internal bool SimulateMissingLayoutFrame { get; set; }
    internal int VerifiedLayoutFrames { get; private set; }
#endif

    internal void RecoverFromLayoutCycle()
    {
        if (_isClosed || _isExiting || _layoutRecoveryQueued || _promptingRecovery) return;
        var requestedPage = _activePage;
        _layoutRecoveryQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _layoutRecoveryQueued = false;
            if (_isClosed || _isExiting || _activePage is not { } page || !ReferenceEquals(page, requestedPage)) return;
            StopLayoutCheck();
            var now = Environment.TickCount64;
            if (!ReferenceEquals(page, _failedPage) || now - _lastLayoutRecovery > 10000)
                _layoutAttempts = 0;
            _failedPage = page;
            _lastLayoutRecovery = now;
            try
            {
                if (!AppWindow.IsVisible || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                {
                    _resumeRecovery = true;
                    return;
                }
                _resumeRecovery = false;
                if (WorkspaceContentHost.Content is FrameworkElement view)
                {
                    // 全屏覆盖工作区处于前台时，仅恢复并校验前台覆盖层帧，不重建被遮挡的底层页面也不触发模态重置
                    _resumeRecovery = ReferenceEquals(_failedPage, page);
                    _splash?.Finish();
                    Motion.SettleTransientVisuals();
                    Motion.ReleaseOutgoingTransitionHost(OutgoingPageHost);
                    CheckWorkspaceFrame(view);
                    view.InvalidateMeasure();
                    RootGrid.InvalidateArrange();
                    ReconcileNavigation(true);
                    return;
                }
                UiHangWatchdog.Record("layout-recovery", $"{_committedNavKey} attempt={++_layoutAttempts}");
                if (_layoutAttempts >= 3)
                {
                    OfferWorkspaceReset();
                    return;
                }
                _splash?.Finish();
                Motion.SettleTransientVisuals();
                Motion.ReleaseOutgoingTransitionHost(OutgoingPageHost);
                RestoreNavigationInput();
                if (_layoutAttempts == 2)
                    _failedPage = ReplacePage(page);
                ReconcileNavigation(true);
                BeginLayoutCheck(_activePage!);
            }
            catch (Exception ex)
            {
                AppServices.WriteCrashLog("LayoutRecovery", ex);
                if (_layoutAttempts < 3) RecoverFromLayoutCycle();
            }
        });
    }

    private void ResumeLayoutRecovery()
    {
        if (_resumeRecovery && ReferenceEquals(_failedPage, _activePage)) RecoverFromLayoutCycle();
        else _resumeRecovery = false;
    }

    private void BeginLayoutCheck(Page page)
    {
        StopLayoutCheck();
        _checkingPage = page;
        _layoutTimeout ??= DispatcherQueue.CreateTimer();
        _layoutTimeout.Interval = TimeSpan.FromMilliseconds(1500);
        _layoutTimeout.IsRepeating = false;
        _layoutTimeout.Tick += OnLayoutTimeout;
        CompositionTarget.Rendered += OnLayoutRendered;
        _layoutTimeout.Start();
        page.InvalidateMeasure();
        RootGrid.InvalidateArrange();
    }

    private void StopLayoutCheck()
    {
        if (_checkingPage is null) return;
        _checkingPage = null;
        CompositionTarget.Rendered -= OnLayoutRendered;
        if (_layoutTimeout is null) return;
        _layoutTimeout.Stop();
        _layoutTimeout.Tick -= OnLayoutTimeout;
    }

    private void OnLayoutRendered(object? sender, RenderedEventArgs args)
    {
        if (!ReferenceEquals(_checkingPage, _activePage)) { StopLayoutCheck(); return; }
#if PERFORMANCE_PROBE
        if (SimulateMissingLayoutFrame) return;
#endif
        if (_checkingPage is not { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 }) return;
        StopLayoutCheck();
#if PERFORMANCE_PROBE
        VerifiedLayoutFrames++;
#endif
        // Separate media opens have their own first-frame watchdog and must not
        // accumulate as repeated failures of the cached page underneath.
        if (WorkspaceContentHost.Content != null) _layoutAttempts = 0;
        UiHangWatchdog.Record("layout-rendered", _committedNavKey);
    }

    private void OnLayoutTimeout(DispatcherQueueTimer sender, object args)
    {
        var page = _checkingPage;
        StopLayoutCheck();
        if (_isClosed || page is null || !ReferenceEquals(page, _activePage)) return;
        if (WorkspaceContentHost.Content is not null)
        {
            _resumeRecovery = ReferenceEquals(_failedPage, page);
            return;
        }
        if (!_workspaceWindowActive
#if PERFORMANCE_PROBE
            && !SimulateMissingLayoutFrame
#endif
           )
        {
            _resumeRecovery = true;
            _layoutAttempts = 0;
            return;
        }
        UiHangWatchdog.RecordRenderFault($"layout-timeout {_committedNavKey} attempt={_layoutAttempts}");
        RecoverFromLayoutCycle();
    }

    private void EvictPage(string key, Page page)
    {
        if (_glassHookedPages.Remove(page)) page.Loaded -= GlassReadability.PageLoaded;
        PageCacheHost.Children.Remove(page);
        _cachedPages.Remove(key);
    }

    private Page ReplacePage(Page old)
    {
        var key = _committedNavKey;
        var scroll = (old.Content as ScrollViewer)?.VerticalOffset ?? 0;
        var fresh = CreateWorkspacePage(key);
        // Keep the old page until the replacement has been constructed and mounted.
        PageCacheHost.Children.Add(fresh);
        try
        {
            EnsurePageGlassHooked(fresh);
            fresh.Visibility = Visibility.Visible;
            fresh.IsHitTestVisible = true;
            if (fresh is ICachedWorkspacePage cached) cached.OnCacheActivated(true);
        }
        catch
        {
            if (_glassHookedPages.Remove(fresh)) fresh.Loaded -= GlassReadability.PageLoaded;
            PageCacheHost.Children.Remove(fresh);
            throw;
        }
        EvictPage(key, old);
        _cachedPages[key] = fresh;
        _activePage = fresh;
        Canvas.SetZIndex(fresh, 1);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_isClosed || !ReferenceEquals(_activePage, fresh)) return;
            try
            {
                if (fresh is ICachedWorkspacePage cached) cached.OnNavigationSettled();
                GlassReadability.ContentShown(fresh);
                NativeShellHelper.SyncWorkspaceTopFrostScrollObserver(this, fresh);
                if (scroll > 0 && fresh.Content is ScrollViewer viewer) viewer.ChangeView(null, scroll, null, true);
            }
            catch (Exception ex) { AppServices.WriteCrashLog("LayoutRestore", ex); }
        });
        return fresh;
    }

    private void OfferWorkspaceReset()
    {
        if (!_workspaceWindowActive
#if PERFORMANCE_PROBE
            && ProbeResetChoice is null
#endif
           ) { _resumeRecovery = true; return; }
        if (_lastRecoveryPrompt != 0 && Environment.TickCount64 - _lastRecoveryPrompt < 30000) return;
        _lastRecoveryPrompt = Environment.TickCount64;
        UiHangWatchdog.RecordRenderFault("layout-recovery-exhausted");
        UiHangWatchdog.CaptureLayoutFault();
        var notice = AppServices.Current.Loc.CurrentLanguage switch
        {
            "en" => "The page layout hit an anomaly and has been automatically reset to Home. Downloads continue normally.",
            "ja" => "画面レイアウトに異常が発生したため、自動的にホームへリセットしました。ダウンロードは継続しています。",
            "zh-TW" => "頁面排版發生異常，已自動重載並返回首頁，下載任務仍會繼續進行。",
            _ => "页面排版出现异常，已自动重载并返回首页，下载任务仍会继续进行。"
        };
        _promptingRecovery = true;
        try
        {
            // 不再弹出同步阻塞 Win32 MessageBoxW，直接无阻塞自愈回首页并通过 InfoBar 通知用户，避免弹窗导致界面卡死
            bool confirmed =
#if PERFORMANCE_PROBE
                ProbeResetChoice ?? true;
#else
                true;
#endif
            if (!confirmed || _isClosed || _isExiting || _activePage is not { } current || !ReferenceEquals(current, _failedPage)) return;
            CloseWorkspace(allowExitAnimation: false);
            foreach (var pair in _cachedPages.ToArray())
                if (!ReferenceEquals(current, pair.Value)) EvictPage(pair.Key, pair.Value);
            if (_committedNavKey == "home") ReplacePage(current);
            else
            {
                var oldKey = _committedNavKey;
                RequestNavigation("home", null, "layout-reset");
                if (!ReferenceEquals(current, _activePage))
                {
                    Motion.ReleaseOutgoingTransitionHost(OutgoingPageHost);
                    ReconcileNavigation(true);
                    EvictPage(oldKey, current);
                }
            }
            _failedPage = null;
            _layoutAttempts = 0;
            ReconcileNavigation(true);
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_isClosed && !_isExiting)
                {
                    Vm.Notify(notice, InfoBarSeverity.Warning);
                }
            });
        }
        finally { _promptingRecovery = false; }
    }
}
