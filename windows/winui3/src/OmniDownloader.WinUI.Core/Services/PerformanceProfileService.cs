using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Core.Services;

public enum PerformanceMode { Auto, Eco, Balanced, Performance }
public enum PerformanceTier { Eco, Balanced, Performance }
public enum WindowActivity { Foreground, Background, MinimizedToTray }

public sealed record ResourceBudget(
    PerformanceTier Tier, long ImageCacheMaxBytes, double PredecodeScreensAhead,
    int DecodeConcurrency, int TaskParseConcurrency, int FfmpegConcurrency,
    long MpvDemuxerMaxBytes, TimeSpan MpvIdleDisposeDelay, TimeSpan TrayTrimDelay,
    bool HighMemoryPressure, bool Cool)
{
    public const long MiB = 1L << 20;
    public long MpvBackBytes => MpvDemuxerMaxBytes / 4;
    public bool AllowPrewarm => !HighMemoryPressure && !Cool;
}

public readonly record struct HardwareSample(ulong PhysicalBytes, int Cores, int MemoryLoad, bool OnBattery)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, Page, FreePage, Virtual, FreeVirtual, Extended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AC, Flags, Percent, Saver;
        public uint Remaining, Lifetime;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);

    public static HardwareSample Read(HardwareSample? last = null)
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var valid = OperatingSystem.IsWindows() && GlobalMemoryStatusEx(ref memory);
        var battery = OperatingSystem.IsWindows() && GetSystemPowerStatus(out var power) && power.AC <= 1
            ? power.AC == 0 : last?.OnBattery ?? false;
        return new(last?.PhysicalBytes ?? memory.Total, last?.Cores ?? Environment.ProcessorCount,
            valid ? (int)memory.Load : last?.MemoryLoad ?? 0, battery);
    }
}

// Mutations run on one dispatcher. A queued timer callback must revalidate its generation after a wake.
public sealed class PerformanceProfileService : IDisposable
{
    private readonly TimeProvider clock;
    private readonly Action<Action> dispatch;
    private ITimer? timer;
    private long epoch, backgroundSince;
    private bool pressure, cool, collected, disposed;
    private long freed;
    public HardwareSample Hardware { get; private set; }
    public PerformanceTier HardwareTier { get; }
    public PerformanceTier AutoTier => Hardware.OnBattery && HardwareTier > PerformanceTier.Eco ? HardwareTier - 1 : HardwareTier;
    public event Action? AutoTierChanged;
    public PerformanceMode Mode { get; private set; }
    public WindowActivity Activity { get; private set; } = WindowActivity.Foreground;
    public ResourceBudget Budget { get; private set; }
    public bool CanPrewarm => Activity == WindowActivity.Foreground && Budget.AllowPrewarm;
    public event Action<ResourceBudget>? BudgetChanged;
    public event Action? ActivityChanged;
    public event Action<long>? CollectIdle;

    public PerformanceProfileService(HardwareSample hardware, Action<Action> dispatch,
        PerformanceMode mode = PerformanceMode.Auto, TimeProvider? clock = null)
    {
        this.dispatch = dispatch;
        this.clock = clock ?? TimeProvider.System;
        Hardware = hardware;
        Mode = mode;
        HardwareTier = Classify(hardware);
        pressure = hardware.MemoryLoad >= 85;
        Budget = Calculate();
    }

    public static PerformanceTier Classify(HardwareSample h)
    {
        const ulong GiB = 1UL << 30;
        if (h.PhysicalBytes <= 8 * GiB || h.Cores < 6) return PerformanceTier.Eco;
        return h.PhysicalBytes >= 24 * GiB && h.Cores >= 12 ? PerformanceTier.Performance : PerformanceTier.Balanced;
    }

    private ResourceBudget Calculate()
    {
        var tier = Mode switch
        {
            PerformanceMode.Performance => PerformanceTier.Performance,
            PerformanceMode.Balanced => PerformanceTier.Balanced,
            PerformanceMode.Eco => PerformanceTier.Eco,
            _ => AutoTier
        };
        int cores = Hardware.Cores;
        var (mb, ahead, decode, parse, mux, mpv, idle, trim) = tier switch
        {
            PerformanceTier.Eco => (80, .5, 2, 2, 1, 48, 0, 30),
            PerformanceTier.Balanced => (192, 1d, 4, 4, 2, 128, 30, 150),
            _ => (448, 2d, Math.Clamp(cores - 2, 4, 8), 8, 4, 256, 60, 360)
        };
        var restricted = pressure || cool;
        return new(tier, mb * ResourceBudget.MiB / (pressure ? 2 : 1) / (cool ? 4 : 1),
            restricted ? 0 : ahead, restricted ? Math.Min(2, decode) : decode,
            Math.Clamp(cores - 2, 1, pressure ? 1 : parse), Math.Clamp(cores / 3, 1, pressure ? 1 : mux),
            (pressure ? Math.Min(mpv, 48) : mpv) * ResourceBudget.MiB,
            TimeSpan.FromSeconds(restricted ? 0 : idle), TimeSpan.FromSeconds(trim), pressure, cool);
    }

    public void SetMode(PerformanceMode mode)
    {
        if (disposed || Mode == mode) return;
        Mode = mode;
        Update(force: true);
    }

    public void Sample(int memoryLoad, bool onBattery)
    {
        if (disposed) return;
        var previous = AutoTier;
        Hardware = Hardware with { MemoryLoad = memoryLoad, OnBattery = onBattery };
        pressure = pressure ? memoryLoad > 75 : memoryLoad >= 85;
        Update();
        if (previous != AutoTier) AutoTierChanged?.Invoke();
    }

    public void SetActivity(WindowActivity state)
    {
        if (disposed || state == Activity) return;
        if (Activity == WindowActivity.Foreground)
        {
            backgroundSince = clock.GetTimestamp();
            collected = false;
            freed = 0;
        }
        Activity = state;
        if (state == WindowActivity.Foreground) cool = false;
        Update();
        ActivityChanged?.Invoke();
    }

    public void ReportReleased(long bytes)
    {
        if (!cool || bytes <= 0 || disposed || collected) return;
        freed += bytes;
        if (freed >= 8 * ResourceBudget.MiB) Schedule(TimeSpan.FromMinutes(5));
    }

    private void Update(bool force = false)
    {
        timer?.Dispose();
        timer = null;
        epoch++;
        var next = Calculate();
        if (Activity != WindowActivity.Foreground && !cool)
        {
            if (clock.GetElapsedTime(backgroundSince) >= next.TrayTrimDelay)
            {
                cool = true;
                next = Calculate();
            }
            else Schedule(next.TrayTrimDelay);
        }
        if (force || Budget != next)
        {
            Budget = next;
            BudgetChanged?.Invoke(next);
        }
        if (cool && !collected && freed >= 8 * ResourceBudget.MiB)
        {
            if (clock.GetElapsedTime(backgroundSince) < TimeSpan.FromMinutes(5)) Schedule(TimeSpan.FromMinutes(5));
            else
            {
                collected = true;
                CollectIdle?.Invoke(freed);
            }
        }
    }

    private void Schedule(TimeSpan delay)
    {
        var due = delay - clock.GetElapsedTime(backgroundSince);
        timer?.Dispose();
        var id = ++epoch;
        timer = clock.CreateTimer(_ => dispatch(() =>
        {
            if (!disposed && id == epoch) Update();
        }), null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        disposed = true;
        timer?.Dispose();
        epoch++;
    }
}
