using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Bounded by task IDs; trailing latest values survive visual throttling.</summary>
public sealed class TaskUpdateBuffer
{
    private const int MaxLatestEntries = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, DownloadTask> _pending = new(StringComparer.Ordinal);
    // Dictionary slots may be reused after a partial drain. Keep arrival order separately.
    private readonly Queue<string> _order = new();
    private long _epoch;
    private long _version;
    private long _evictedThrough;
    private readonly Dictionary<string, (long Version, long FirstVersion, DownloadTask Task)> _latest = new(StringComparer.Ordinal);
    public (long Epoch, long Version) Cursor { get { lock (_gate) return (_epoch, _version); } }
    public long Epoch { get { lock (_gate) return _epoch; } }
    public int Count { get { lock (_gate) return _pending.Count; } }
    public void Put(DownloadTask task)
    {
        lock (_gate)
        {
            if (!_pending.ContainsKey(task.Id)) _order.Enqueue(task.Id);
            _pending[task.Id] = task;
            var version = ++_version;
            var first = _latest.TryGetValue(task.Id, out var previous) ? previous.FirstVersion : version;
            _latest[task.Id] = (version, first, task);
        }
    }
    public IReadOnlyList<DownloadTask>? MergeSnapshot(IReadOnlyList<DownloadTask> snapshot, (long Epoch, long Version) cursor)
    {
        lock (_gate)
        {
            // A slow REST read may predate entries evicted after a large SSE burst.
            // Ask for a new snapshot instead of rolling back already displayed tasks.
            if (cursor.Epoch != _epoch || cursor.Version < _evictedThrough) return null;
            var merged = snapshot.ToDictionary(t => t.Id, StringComparer.Ordinal);
            var newer = _latest.Values.Where(item => item.Version > cursor.Version).ToArray();
            var inserted = newer.Where(item => !merged.ContainsKey(item.Task.Id))
                .OrderByDescending(item => item.FirstVersion).Select(item => item.Task).ToArray();
            foreach (var item in newer) merged[item.Task.Id] = item.Task;
            foreach (var key in _latest.Where(p => p.Value.Version <= cursor.Version).Select(p => p.Key).ToArray())
            {
                _latest.Remove(key);
                _pending.Remove(key); // REST supersedes progress already known when the read began.
            }
            for (var i = _order.Count; i > 0; i--)
            {
                var id = _order.Dequeue();
                if (_pending.ContainsKey(id)) _order.Enqueue(id);
            }
            return inserted.Concat(snapshot.Select(t => merged[t.Id])).ToArray();
        }
    }
    public (long Epoch, DownloadTask[] Tasks) Drain(int limit = int.MaxValue)
    {
        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            var tasks = new DownloadTask[Math.Min(limit, _order.Count)];
            for (var i = 0; i < tasks.Length; i++)
            {
                var id = _order.Dequeue();
                tasks[i] = _pending[id];
                _pending.Remove(id);
            }
            var result = (_epoch, tasks);
            if (_order.Count == 0 && _latest.Count > MaxLatestEntries)
            {
                var overflow = _latest.Count - MaxLatestEntries;
                var candidates = _latest
                    .OrderBy(p => p.Value.Version)
                    .Take(overflow)
                    .Select(p => p.Key)
                    .ToArray();
                foreach (var k in candidates)
                {
                    _evictedThrough = Math.Max(_evictedThrough, _latest[k].Version);
                    _latest.Remove(k);
                }
            }
            return result;
        }
    }
    public void Invalidate() { lock (_gate) { _epoch++; _order.Clear(); _pending.Clear(); _latest.Clear(); } }
    public void Clear() => Invalidate();
    public bool IsCurrent(long epoch) { lock (_gate) return epoch == _epoch; }
    public bool TryApply(long epoch, Action apply)
    {
        lock (_gate)
        {
            if (epoch != _epoch) return false;
            apply();
            return true;
        }
    }
}
