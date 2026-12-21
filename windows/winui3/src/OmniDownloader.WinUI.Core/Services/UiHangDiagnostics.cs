namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 一条 UI 关键路径面包屑：仅在事件发生时写入固定环形缓冲，读盘时再格式化，平时零分配、零 IO。
/// </summary>
public readonly record struct UiBreadcrumb(long TickMs, string Category, string Detail);

/// <summary>
/// 固定容量、无锁写入的面包屑环形缓冲：
/// 写入只用 <see cref="Interlocked"/> 推进序号，读取时按序号回放最近 N 条（最旧到最新）。
/// 容量固定，缓冲写满后覆盖最旧记录，不做扩容与清理。
/// </summary>
public sealed class UiBreadcrumbBuffer
{
    public const int DefaultCapacity = 40;

    private readonly UiBreadcrumb[] _slots;
    private long _sequence;

    public UiBreadcrumbBuffer(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _slots = new UiBreadcrumb[capacity];
    }

    public int Capacity => _slots.Length;

    /// <summary>已写入的条数（封顶为容量）。</summary>
    public int Count => (int)Math.Min(Interlocked.Read(ref _sequence), Capacity);

    /// <summary>累计写入次数（含被覆盖的旧记录）。</summary>
    public long TotalWritten => Interlocked.Read(ref _sequence);

    public void Record(long tickMs, string? category, string? detail)
    {
        var next = Interlocked.Increment(ref _sequence) - 1;
        _slots[(int)(next % Capacity)] = new UiBreadcrumb(tickMs, category ?? string.Empty, detail ?? string.Empty);
    }

    /// <summary>按发生顺序返回最近 <see cref="Count"/> 条面包屑。</summary>
    public UiBreadcrumb[] Snapshot()
    {
        var total = Interlocked.Read(ref _sequence);
        if (total <= 0) return Array.Empty<UiBreadcrumb>();
        var count = (int)Math.Min(total, Capacity);
        var result = new UiBreadcrumb[count];
        var start = total - count;
        for (var i = 0; i < count; i++)
        {
            var index = (int)((start + i) % Capacity);
            result[i] = _slots[index];
        }
        return result;
    }

    public void Clear()
    {
        Array.Clear(_slots);
        Interlocked.Exchange(ref _sequence, 0);
    }
}

/// <summary>
/// UI 卡死判定与落盘限流策略（纯逻辑，便于单元测试）。
/// </summary>
public static class UiHangPolicy
{
    // A healthy dispatcher heartbeat does not prove XAML is still routing presses.
    public static bool ShouldCheckClientInput(long pendingMs, long sinceLastCheckMs) =>
        pendingMs >= 350 && sinceLastCheckMs >= 1500;

    /// <summary>常规判定阈值：连续 4.5 秒没有 UI 心跳即视为卡死。</summary>
    public const int NormalThresholdMs = 4500;

    /// <summary>CoreMessaging 消息队列唤醒阈值：Win32 消息泵仍存活时，超过该静默时长即触发调度自愈。</summary>
    public const int DispatcherNudgeThresholdMs = 750;

    /// <summary>连续两次调度自愈之间的最小冷却时长。</summary>
    public const int DispatcherNudgeCooldownMs = 600;

    /// <summary>模态交互（拖动/缩放窗口、原生文件选择器）期间放宽到 15 秒，避免停顿误报。</summary>
    public const int ModalThresholdMs = 15000;

    /// <summary>两次落盘之间的最小间隔，避免长卡死刷满磁盘。</summary>
    public const int DumpCooldownMs = 60_000;

    /// <summary>单次进程运行最多写出的转储份数。</summary>
    public const int MaxDumpsPerProcess = 3;

    /// <summary>自动清理超过该天数的历史 ui-hang-* 文件。</summary>
    public const int RetainDays = 7;

    public static int ResolveThresholdMs(bool modalInteraction) =>
        modalInteraction ? ModalThresholdMs : NormalThresholdMs;

    public static bool ShouldCapture(long silentMs, bool modalInteraction) =>
        silentMs >= ResolveThresholdMs(modalInteraction);

    /// <summary>
    /// 判断是否应尝试唤醒假死的 CoreMessaging 调度队列：
    /// 仅在非模态交互、Win32 窗口消息循环仍响应、静默达到阈值且超出冷却期时允许执行。
    /// </summary>
    public static bool ShouldAttemptDispatcherNudge(
        long silentMs,
        bool modalInteraction,
        bool win32MessageLoopAlive,
        long lastNudgeAgeMs)
    {
        if (modalInteraction || !win32MessageLoopAlive) return false;
        if (silentMs < DispatcherNudgeThresholdMs) return false;
        if (lastNudgeAgeMs < 0) return true;
        return lastNudgeAgeMs >= DispatcherNudgeCooldownMs;
    }

    /// <summary>限流：未超出份数上限，且距上次落盘已超过冷却时间（首次落盘 <paramref name="lastDumpTickMs"/> 传 -1）。</summary>
    public static bool CanWriteDump(long nowTickMs, long lastDumpTickMs, int dumpsWritten)
    {
        if (dumpsWritten >= MaxDumpsPerProcess) return false;
        if (lastDumpTickMs < 0) return true;
        return nowTickMs - lastDumpTickMs >= DumpCooldownMs;
    }

    public static bool IsExpired(DateTime nowUtc, DateTime writtenUtc) =>
        nowUtc - writtenUtc > TimeSpan.FromDays(RetainDays);
}
