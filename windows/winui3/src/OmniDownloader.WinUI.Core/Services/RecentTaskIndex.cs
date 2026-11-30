using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Retains authoritative history with indexed updates and ordered active candidates.</summary>
public sealed class RecentTaskIndex
{
    private readonly Dictionary<string, long> _positions = new(StringComparer.Ordinal);
    private readonly SortedDictionary<long, DownloadTask> _all = new();
    private readonly SortedDictionary<long, DownloadTask> _active = new();
    private long _first;
    public void Reset(IReadOnlyList<DownloadTask> tasks)
    {
        _positions.Clear(); _all.Clear(); _active.Clear(); _first = 0;
        for (var i = 0; i < tasks.Count; i++) Set(tasks[i], i);
    }
    private void Set(DownloadTask task, long position)
    {
        _positions[task.Id] = position; _all[position] = task;
        if (task.IsActive) _active[position] = task;
        else _active.Remove(position);
    }
    public void Update(DownloadTask task)
    {
        if (!_positions.TryGetValue(task.Id, out var position)) position = --_first;
        Set(task, position);
    }
    public DownloadTask[] Recent() => (_active.Count > 0 ? _active : _all).Values.Take(2).ToArray();
}
