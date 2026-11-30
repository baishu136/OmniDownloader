using System.Collections.Concurrent;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Shares a fetch, while each subscriber owns only its cancellable wait.</summary>
public sealed class SharedImageRequests
{
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> _requests = new(StringComparer.Ordinal);
    public int Count => _requests.Count;

    public Task<byte[]?> GetAsync(string key, Func<Task<byte[]?>> fetch, Action<byte[]?> publish, CancellationToken cancellationToken)
    {
        // The Lazy is inserted before execution, including synchronous fetch completion.
        Lazy<Task<byte[]?>>? owner = null;
        owner = new Lazy<Task<byte[]?>>(() => FetchAsync(key, owner!, fetch, publish), LazyThreadSafetyMode.ExecutionAndPublication);
        var shared = _requests.GetOrAdd(key, owner).Value;
        return shared.WaitAsync(cancellationToken);
    }

    private async Task<byte[]?> FetchAsync(string key, Lazy<Task<byte[]?>> owner, Func<Task<byte[]?>> fetch, Action<byte[]?> publish)
    {
        try
        {
            var bytes = await fetch().ConfigureAwait(false);
            publish(bytes);
            return bytes;
        }
        catch
        {
            // Observe even if every subscriber has cancelled. Covers are optional.
            publish(null);
            return null;
        }
        finally
        {
            _requests.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]?>>>(key, owner));
        }
    }
}
