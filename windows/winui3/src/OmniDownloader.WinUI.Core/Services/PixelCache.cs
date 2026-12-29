namespace OmniDownloader.WinUI.Core.Services;

// Callers and eviction callbacks own UI objects and run on their dispatcher.
public sealed class PixelCache(long capacity)
{
    private sealed record Entry(object Key, object Value, long Bytes, Action? Evicted);
    private readonly LinkedList<Entry> recent = new();
    private readonly Dictionary<object, LinkedListNode<Entry>> entries = new();
    public long Bytes { get; private set; }
    public long Capacity { get; private set; } = capacity;
    public int Count => entries.Count;

    public T? Get<T>(object key) where T : class
    {
        if (!entries.TryGetValue(key, out var node)) return null;
        recent.Remove(node);
        recent.AddFirst(node);
        return node.Value.Value as T;
    }

    public bool Put(object key, object value, int width, int height, Action? evicted = null, long extraBytes = 0)
    {
        Remove(key);
        if (width <= 0 || height <= 0 || extraBytes < 0 || extraBytes > Capacity ||
            (long)width * height > (Capacity - extraBytes) / 4) return false;
        var cost = (long)width * height * 4 + extraBytes;
        entries.Add(key, recent.AddFirst(new Entry(key, value, cost, evicted)));
        Bytes += cost;
        Trim(Capacity);
        return true;
    }

    public void Remove(object key)
    {
        if (!entries.Remove(key, out var node)) return;
        recent.Remove(node);
        Bytes -= node.Value.Bytes;
        node.Value.Evicted?.Invoke();
    }

    public long Trim(long capacity)
    {
        Capacity = Math.Max(0, capacity);
        var before = Bytes;
        while (Bytes > Capacity && recent.Last is { } tail) Remove(tail.Value.Key);
        return before - Bytes;
    }
}

public sealed class DecodeLimiter(int limit)
{
    private readonly object gate = new();
    private int active;
    private readonly Queue<TaskCompletionSource> waiting = new();

    public void Resize(int value)
    {
        lock (gate)
        {
            limit = Math.Max(1, value);
            GrantAvailable();
        }
    }

    public async ValueTask<IDisposable> EnterAsync(CancellationToken token)
    {
        TaskCompletionSource waiter;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (active < limit)
            {
                active++;
                return new Lease(this);
            }
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Enqueue(waiter);
        }
        using var registration = token.Register(() => waiter.TrySetCanceled(token));
        await waiter.Task.ConfigureAwait(false);
        return new Lease(this);
    }

    private void GrantAvailable()
    {
        while (active < limit && waiting.TryDequeue(out var waiter))
            if (waiter.TrySetResult()) active++;
    }

    private sealed class Lease(DecodeLimiter owner) : IDisposable
    {
        private bool released;
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (released) return;
                released = true;
                owner.active--;
                owner.GrantAvailable();
            }
        }
    }
}
