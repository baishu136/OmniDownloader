namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 批量列表刷新并发协调器：确保快切页面（如 batch -> home -> batch）在旧请求滞留或被丢弃时，
/// 不会因防重入锁跳过导致当前可见页长期空白，始终保证最新路由代次获得有效结果。
/// </summary>
public sealed class BatchRefreshCoordinator
{
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private bool _running;
    private bool _pendingRetry;
    private long _activeCapturedEpoch = -1;

    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    public async Task RefreshAsync<T>(
        Func<bool> canRunOnCurrentPage,
        Func<long> getRouteEpoch,
        Func<CancellationToken, Task<T>> fetchAsync,
        Action<long, T> onResult,
        Action onStaleDiscard,
        bool cancelOlderRouteRequest = true)
    {
        if (!canRunOnCurrentPage()) return;

        CancellationTokenSource? ctsToCancel = null;
        lock (_gate)
        {
            if (_running)
            {
                _pendingRetry = true;
                if (cancelOlderRouteRequest && _activeCapturedEpoch != getRouteEpoch())
                {
                    ctsToCancel = _activeCts;
                }
                if (ctsToCancel is not null)
                {
                    try { ctsToCancel.Cancel(); } catch { }
                }
                return;
            }
            _running = true;
            _pendingRetry = false;
        }

        try
        {
            while (canRunOnCurrentPage())
            {
                long capturedEpoch;
                CancellationTokenSource loopCts;
                lock (_gate)
                {
                    _pendingRetry = false;
                    capturedEpoch = getRouteEpoch();
                    _activeCapturedEpoch = capturedEpoch;
                    loopCts = new CancellationTokenSource();
                    _activeCts = loopCts;
                }

                try
                {
                    var result = await fetchAsync(loopCts.Token).ConfigureAwait(false);
                    var sameEpoch = getRouteEpoch() == capturedEpoch && canRunOnCurrentPage();
                    if (sameEpoch)
                    {
                        onResult(capturedEpoch, result);
                    }
                    else
                    {
                        onStaleDiscard();
                        if (canRunOnCurrentPage())
                        {
                            lock (_gate) _pendingRetry = true;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    onStaleDiscard();
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_activeCts, loopCts))
                        {
                            _activeCts = null;
                        }
                    }
                    loopCts.Dispose();
                }

                lock (_gate)
                {
                    if (!_pendingRetry || !canRunOnCurrentPage())
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _activeCapturedEpoch = -1;
                _activeCts = null;
                _pendingRetry = false;
                _running = false;
            }
        }
    }

    public void CancelInFlight()
    {
        lock (_gate)
        {
            try { _activeCts?.Cancel(); } catch { }
        }
    }
}
