using System.Collections.Concurrent;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Shares a fetch, while cancelling cancellable fetches when the last subscriber cancels.</summary>
public sealed class SharedImageRequests
{
    private sealed class InflightEntry
    {
        public readonly CancellationTokenSource FetchCts = new();
        public Task<byte[]?> Task = System.Threading.Tasks.Task.FromResult<byte[]?>(null);
        public int Waiters;
        public int Completed;
    }

    private readonly ConcurrentDictionary<string, Lazy<InflightEntry>> _requests = new(StringComparer.Ordinal);
    public int Count => _requests.Count;

    public void Clear()
    {
        foreach (var kv in _requests)
        {
            if (_requests.TryRemove(kv.Key, out var lazy) && lazy.IsValueCreated)
            {
                try { lazy.Value.FetchCts.Cancel(); } catch { }
            }
        }
    }

    public Task<byte[]?> GetAsync(string key, Func<Task<byte[]?>> fetch, Action<byte[]?> publish, CancellationToken cancellationToken)
        => GetCoreAsync(key, _ => fetch(), publish, cancelUnderlyingOnNoWaiters: false, cancellationToken);

    public Task<byte[]?> GetAsync(string key, Func<CancellationToken, Task<byte[]?>> fetch, Action<byte[]?> publish, CancellationToken cancellationToken)
        => GetCoreAsync(key, fetch, publish, cancelUnderlyingOnNoWaiters: true, cancellationToken);

    private async Task<byte[]?> GetCoreAsync(
        string key,
        Func<CancellationToken, Task<byte[]?>> fetch,
        Action<byte[]?> publish,
        bool cancelUnderlyingOnNoWaiters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Lazy<InflightEntry>? owner = null;
        owner = new Lazy<InflightEntry>(() => StartEntry(key, owner!, fetch, publish), LazyThreadSafetyMode.ExecutionAndPublication);
        var active = _requests.GetOrAdd(key, owner);
        var entry = active.Value;
        Interlocked.Increment(ref entry.Waiters);

        var released = 0;
        void ReleaseWaiter()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            if (Interlocked.Decrement(ref entry.Waiters) == 0 && Volatile.Read(ref entry.Completed) == 0 && cancelUnderlyingOnNoWaiters)
            {
                _requests.TryRemove(new KeyValuePair<string, Lazy<InflightEntry>>(key, active));
                try { entry.FetchCts.Cancel(); } catch { }
            }
        }

        using var reg = cancellationToken.Register(ReleaseWaiter);
        try
        {
            return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWaiter();
        }
    }

    private InflightEntry StartEntry(string key, Lazy<InflightEntry> owner, Func<CancellationToken, Task<byte[]?>> fetch, Action<byte[]?> publish)
    {
        var entry = new InflightEntry();
        entry.Task = FetchAsync(key, owner, entry, fetch, publish);
        return entry;
    }

    private async Task<byte[]?> FetchAsync(string key, Lazy<InflightEntry> owner, InflightEntry entry, Func<CancellationToken, Task<byte[]?>> fetch, Action<byte[]?> publish)
    {
        try
        {
            var bytes = await fetch(entry.FetchCts.Token).ConfigureAwait(false);
            publish(bytes);
            return bytes;
        }
        catch (OperationCanceledException) when (entry.FetchCts.IsCancellationRequested)
        {
            // Subscribers explicitly aborted; do not cache as a network failure.
            return null;
        }
        catch
        {
            // Observe even if every subscriber has cancelled. Covers are optional.
            publish(null);
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref entry.Completed, 1);
            _requests.TryRemove(new KeyValuePair<string, Lazy<InflightEntry>>(key, owner));
            try { entry.FetchCts.Dispose(); } catch { }
        }
    }
}
