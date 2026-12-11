namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 启动隐身租约：窗口首帧提交完成时提前释放；若首帧迟迟未提交，
/// 由调用方在超时点调用 <see cref="TryReleaseOnTimeout"/> 兜底解除，且只解除一次。
/// </summary>
public sealed class WindowCloakLease
{
    private readonly long _deadlineMs;
    private int _released;

    public WindowCloakLease(TimeSpan timeout, long nowMs)
    {
        if (timeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _deadlineMs = nowMs + (long)timeout.TotalMilliseconds;
    }

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public bool TryRelease() => Interlocked.Exchange(ref _released, 1) == 0;

    public bool TryReleaseOnTimeout(long nowMs) => nowMs >= _deadlineMs && TryRelease();

    public long RemainingMs(long nowMs) => Math.Max(0, _deadlineMs - nowMs);
}
