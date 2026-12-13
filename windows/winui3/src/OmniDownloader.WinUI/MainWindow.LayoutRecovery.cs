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
                UiHangWatchdog.Record("layout-recovery", $"{_committedNavKey} attempt={++_layoutAttempts}");
                if (_layoutAttempts >= 3)
                {
                    OfferWorkspaceReset();
                    return;
                }
                _splash?.Finish();
                Motion.SettleTransientVisuals();
                Motion.ReleaseOutgoingTransitionHost(OutgoingPageHost);
                if (WorkspaceContentHost.Content is FrameworkElement view) CheckWorkspaceFrame(view);
                else RestoreNavigationInput();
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

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint flags);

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
        var message = AppServices.Current.Loc.CurrentLanguage switch
        {
            "en" => "The page failed to render. Reload the interface and return home? Downloads will continue. Unsaved page edits may be lost.",
            "ja" => "ページを表示できません。画面を再読み込みしてホームに戻りますか？ダウンロードは継続します。未保存の編集内容は失われる場合があります。",
            "zh-TW" => "頁面無法顯示。要重新載入介面並返回首頁嗎？下載會繼續，未儲存的頁面編輯可能遺失。",
            _ => "页面无法显示。重新加载界面并返回首页吗？下载会继续，未保存的页面编辑可能丢失。"
        };
        _promptingRecovery = true;
        try
        {
            bool confirmed =
#if PERFORMANCE_PROBE
                ProbeResetChoice ??
#endif
                (MessageBoxW(WinRT.Interop.WindowNative.GetWindowHandle(this), message, "OmniDownloader", 0x134) == 6);
            if (!confirmed || _isClosed || _isExiting || _activePage is not { } current || !ReferenceEquals(current, _failedPage)) return;
            CloseWorkspace();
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
        }
        finally { _promptingRecovery = false; }
    }
}
