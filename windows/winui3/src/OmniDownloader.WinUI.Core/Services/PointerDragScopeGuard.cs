namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 指针与拖拽发起源局部隔离守卫：仅阻止「刚刚起拖的同一卡片」在拖拽释放瞬间误触发打开动作，
/// 拖完卡片 A 后立即点击另一张卡片 B 不受页面级冷却时间阻断。
/// </summary>
public sealed class PointerDragScopeGuard
{
    private sealed record PressSample(uint PointerId, double X, double Y, object Source);

    private PressSample? _activePress;
    private object? _suppressedDragSource;
    private long _suppressedUntilMs;

    public void RecordPointerPressed(uint pointerId, double x, double y, object source)
    {
        _activePress = new PressSample(pointerId, x, y, source);
        if (_suppressedDragSource is not null && !ReferenceEquals(_suppressedDragSource, source))
        {
            // 用户已主动点击另一张不同卡片，立即解除之前卡片的拖拽保护，绝不吞掉新点击
            _suppressedDragSource = null;
            _suppressedUntilMs = 0;
        }
    }

    public void RecordDragStarting(object source, long? nowMs = null, int suppressWindowMs = 450)
    {
        var tick = nowMs ?? Environment.TickCount64;
        _suppressedDragSource = source;
        _suppressedUntilMs = tick + Math.Max(0, suppressWindowMs);
        _activePress = null;
    }

    public void ClearPress(object? source = null)
    {
        if (source is null || (_activePress is not null && ReferenceEquals(_activePress.Source, source)))
        {
            _activePress = null;
        }
    }

    public bool CanTriggerDirectClick(
        object targetSource,
        double? releaseX = null,
        double? releaseY = null,
        long? nowMs = null)
    {
        var tick = nowMs ?? Environment.TickCount64;
        if (_suppressedDragSource is not null)
        {
            if (ReferenceEquals(_suppressedDragSource, targetSource) && tick < _suppressedUntilMs)
            {
                return false;
            }
            if (!ReferenceEquals(_suppressedDragSource, targetSource) || tick >= _suppressedUntilMs)
            {
                _suppressedDragSource = null;
                _suppressedUntilMs = 0;
            }
        }

        if (_activePress is { } press &&
            ReferenceEquals(press.Source, targetSource) &&
            releaseX is { } rx &&
            releaseY is { } ry)
        {
            var dx = rx - press.X;
            var dy = ry - press.Y;
            if (dx * dx + dy * dy > 64.0)
            {
                return false;
            }
        }

        return true;
    }
}
