using System.Text.Json;
using Microsoft.UI.Dispatching;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;

namespace OmniDownloader.WinUI.Services;

internal sealed class PerformanceRuntime : IDisposable
{
    private readonly DispatcherQueue queue;
    private readonly DispatcherQueueTimer idle;
    private readonly Timer sampler;
    private readonly string directory;
    private readonly object outputGate = new();
    private CancellationTokenSource? prewarm;
    private long written;
    private volatile bool disposed;
    internal PerformanceProfileService Profile { get; }
    internal PixelCache Images { get; }
    internal DecodeLimiter Decodes { get; }
    internal event Action<CancellationToken>? Idle;
    internal static PerformanceRuntime Current => AppServices.Current.Performance;

    internal PerformanceRuntime(DispatcherQueue queue, LocalStateService state)
    {
        this.queue = queue;
        directory = Path.GetDirectoryName(state.StateFilePath)!;
        Profile = new(HardwareSample.Read(), action => queue.TryEnqueue(() => action()), state.Current.PerformanceMode);
        Images = new(Profile.Budget.ImageCacheMaxBytes);
        Decodes = new(Profile.Budget.DecodeConcurrency);
        idle = queue.CreateTimer();
        idle.IsRepeating = false;
        idle.Interval = TimeSpan.FromMilliseconds(420);
        idle.Tick += OnIdle;
        Profile.ActivityChanged += Interrupt;
        Profile.BudgetChanged += Apply;
        Profile.CollectIdle += released =>
        {
            Log($"long-idle released={released}");
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        };
        Log($"startup bytes={Profile.Hardware.PhysicalBytes} cores={Profile.Hardware.Cores} tier={Profile.HardwareTier}");
        Apply(Profile.Budget);
        sampler = new Timer(_ => queue.TryEnqueue(Sample), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private void Sample()
    {
        if (disposed) return;
        var sample = HardwareSample.Read(Profile.Hardware);
        Profile.Sample(sample.MemoryLoad, sample.OnBattery);
    }

    private void Apply(ResourceBudget budget)
    {
        Interrupt();
        Decodes.Resize(budget.DecodeConcurrency);
        MpvEngine.ConfigureIdle(budget.MpvIdleDisposeDelay);
        var released = Images.Trim(budget.ImageCacheMaxBytes);
        released += NativeShellHelper.TrimEncodedImages(budget);
        Profile.ReportReleased(released);
        Log($"mode={Profile.Mode} battery={Profile.Hardware.OnBattery} load={Profile.Hardware.MemoryLoad} activity={Profile.Activity} released={released} retained={Images.Bytes} {budget}");
        var revision = Interlocked.Increment(ref written);
        _ = Task.Run(() =>
        {
            lock (outputGate)
            {
                if (revision != Volatile.Read(ref written)) return;
                try
                {
                    Directory.CreateDirectory(directory);
                    var file = Path.Combine(directory, "resource-budget.json");
                    var temp = file + "." + Environment.ProcessId + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(new
                    {
                        owner = Environment.ProcessId,
                        parse = budget.TaskParseConcurrency,
                        ffmpeg = budget.FfmpegConcurrency
                    }));
                    File.Move(temp, file, true);
                }
                catch (IOException) { Log("core budget write failed"); }
                catch (UnauthorizedAccessException) { Log("core budget directory unavailable"); }
            }
        });
    }

    internal void Log(string text)
    {
        var line = $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}";
        _ = Task.Run(() =>
        {
            lock (outputGate)
            {
                try
                {
                    var logs = Directory.CreateDirectory(Path.Combine(directory, "logs"));
                    var file = Path.Combine(logs.FullName, "performance.log");
                    if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                        File.Move(file, file + ".old", true);
                    File.AppendAllText(file, line);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    internal void Interrupt()
    {
        if (disposed) return;
        var old = prewarm;
        prewarm = null;
        old?.Cancel();
        old?.Dispose();
        idle.Stop();
        if (Profile.CanPrewarm && Idle is not null) idle.Start();
    }

    private void OnIdle(DispatcherQueueTimer sender, object args)
    {
        if (disposed || !Profile.CanPrewarm || Idle is null) return;
        if (Motion.IsAnyWindowDragging || WindowMoveSession.IsAnyActive)
        {
            idle.Start();
            return;
        }
        prewarm = new();
        Idle.Invoke(prewarm.Token);
    }

    internal static Task<T> RunDecode<T>(Func<T> work, CancellationToken ct) => Task.Run(() =>
    {
        var thread = Thread.CurrentThread;
        var previous = thread.Priority;
        try
        {
            thread.Priority = ThreadPriority.BelowNormal;
            ct.ThrowIfCancellationRequested();
            return work();
        }
        finally { thread.Priority = previous; }
    }, ct);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        sampler.Dispose();
        MpvEngine.ConfigureIdle(TimeSpan.Zero, closing: true);
        Profile.Dispose();
        prewarm?.Cancel();
        prewarm?.Dispose();
        if (queue.HasThreadAccess)
        {
            idle.Stop();
            idle.Tick -= OnIdle;
            Images.Trim(0);
        }
        Idle = null;
    }
}
