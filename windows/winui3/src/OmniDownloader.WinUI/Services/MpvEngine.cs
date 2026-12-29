using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Services;

internal sealed class MpvEngine : IDisposable
{
    const string Lib = "libmpv-2.dll";
    [DllImport(Lib)] static extern nint mpv_create();
    [DllImport(Lib)] static extern int mpv_initialize(nint h);
    [DllImport(Lib)] static extern int mpv_command_string(nint h, string cmd);
    [DllImport(Lib)] static extern int mpv_set_property_string(nint h, string key, string value);
    [DllImport(Lib)] static extern int mpv_set_option_string(nint h, string key, string value);
    [DllImport(Lib)] static extern int mpv_command_async(nint h, ulong id, nint[] args);
    [DllImport(Lib)] static extern int mpv_set_property_async(nint h, ulong id, string key, int type, ref double value);
    [DllImport(Lib)] static extern int mpv_observe_property(nint h, ulong id, string key, int type);
    [DllImport(Lib)] static extern nint mpv_wait_event(nint h, double seconds);
    [DllImport(Lib)] static extern void mpv_wakeup(nint h);
    [DllImport(Lib)] static extern void mpv_terminate_destroy(nint h);
    [DllImport(Lib)] static extern nint mpv_get_property_string(nint h, string key);
    [DllImport(Lib)] static extern void mpv_free(nint data);
    [StructLayout(LayoutKind.Sequential)] struct Event { public int Id, Error; public ulong Key; public nint Data; }
    [StructLayout(LayoutKind.Sequential)] struct Property { public nint Name; public int Format; public nint Data; }
    internal nint Handle { get; private set; }
    readonly DispatcherQueue queue;
    readonly PerformanceRuntime runtime = PerformanceRuntime.Current;
    private static readonly object idleGate = new();
    private static nint idleHandle;
    private static bool idleAudio;
    private static long idleSince;
    private static Timer? idleTimer;
    private static long idleEpoch;
    private static TimeSpan idleDelay;
    private static bool shutdown;
    private volatile ResourceBudget budget;

    internal static void ConfigureIdle(TimeSpan delay, bool closing = false)
    {
        lock (idleGate)
        {
            shutdown |= closing;
            idleDelay = delay;
            ScheduleRelease();
        }
    }

    private static void ScheduleRelease()
    {
        idleTimer?.Dispose();
        idleTimer = null;
        var epoch = ++idleEpoch;
        if (idleHandle == 0) return;
        var remaining = idleDelay - TimeSpan.FromMilliseconds(Environment.TickCount64 - idleSince);
        if (shutdown || remaining <= TimeSpan.Zero)
        {
            var handle = idleHandle;
            idleHandle = 0;
            _ = Task.Run(() =>
            {
                mpv_terminate_destroy(handle);
                PerformanceRuntime.Current.Log("mpv idle released");
            });
            return;
        }
        idleTimer = new Timer(_ =>
        {
            lock (idleGate)
                if (idleEpoch == epoch) ScheduleRelease();
        }, null, remaining, Timeout.InfiniteTimeSpan);
    }

    private static nint TakeIdle(bool audio)
    {
        lock (idleGate)
        {
            if (idleHandle == 0 || idleAudio != audio || shutdown) return 0;
            var handle = idleHandle;
            idleHandle = 0;
            ScheduleRelease();
            return handle;
        }
    }

    private static bool Park(nint handle, bool audio)
    {
        // Release media/file handles before Completion, independently of the native instance TTL.
        if (mpv_command_string(handle, "stop") < 0) return false;
        lock (idleGate)
        {
            if (shutdown || idleHandle != 0 || idleDelay <= TimeSpan.Zero) return false;
            idleHandle = handle;
            idleAudio = audio;
            idleSince = Environment.TickCount64;
            ScheduleRelease();
            return true;
        }
    }

    private void BudgetUpdated(ResourceBudget next)
    {
        var previous = budget;
        budget = next;
        if (next.MpvDemuxerMaxBytes == previous.MpvDemuxerMaxBytes) return;
        lock (gate)
            if (!stopping && _initialized) mpv_wakeup(Handle);
    }

    private void ApplyBuffer(nint handle, ResourceBudget next, bool initial)
    {
        int SetLimit(string name, long limit) => initial
            ? mpv_set_option_string(handle, name, limit.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : mpv_set_property_string(handle, name, limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var forward = SetLimit("demuxer-max-bytes", next.MpvDemuxerMaxBytes);
        var back = SetLimit("demuxer-max-back-bytes", next.MpvBackBytes);
        runtime.Log($"mpv buffer={next.MpvDemuxerMaxBytes} back={next.MpvBackBytes} status={forward}/{back}");
    }
    readonly Task worker;
    readonly TaskCompletionSource<nint> _initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly List<Action> _pendingActions = new();
    volatile bool _initialized;
    volatile bool stopping;
    readonly object gate = new();
    internal event Action<string, double>? Changed;
    internal sealed record VideoInfo(string Width, string Height, string Fps, string Video,
        string Audio, string Bitrate, string Duration, string Bytes, string SampleRate = "");
    internal event Action<VideoInfo>? Metadata;
    private int metadataRequested;
    internal Task<nint> ReadyHandleAsync => _initTcs.Task;
    internal void RequestMetadata()
    {
        lock (gate)
        {
            if (stopping) return;
            Interlocked.Exchange(ref metadataRequested, 1);
            if (_initialized && Handle != 0) mpv_wakeup(Handle);
        }
    }

    // Only the event worker calls synchronous libmpv getters. Never hold the UI lock here.
    private void PublishMetadata()
    {
        string First(string key, string fallback) => Read(key) is { Length: > 0 } text ? text : Read(fallback);
        var info = new VideoInfo(Read("width"), Read("height"),
            First("container-fps", "estimated-vf-fps"), First("video-format", "video-codec"),
            First("audio-codec-name", "audio-codec"), Read("video-bitrate"), Read("duration"), Read("file-size"),
            Read("audio-params/samplerate"));
        queue.TryEnqueue(() => { if (!stopping) Metadata?.Invoke(info); });
    }
    internal event Action<List<(string Kind, string Id, string Name)>>? Tracks;
    internal Task Completion => worker;
    internal Action? ReleaseRenderer { get; set; }
    static readonly string[] Keys = ["time-pos", "duration", "pause", "eof-reached", "volume", "speed", "demuxer-cache-duration"];
    internal MpvEngine(DispatcherQueue dispatcher, bool audio)
    {
        queue = dispatcher;
        budget = runtime.Profile.Budget;
        runtime.Profile.BudgetChanged += BudgetUpdated;
        worker = Task.Factory.StartNew(() => InitializeAndRun(audio), TaskCreationOptions.LongRunning);
    }

    void InitializeAndRun(bool audio)
    {
        nint handle = 0;
        bool reusable = false;
        try
        {
            if (stopping)
            {
                _initTcs.TrySetResult(0);
                return;
            }
            handle = TakeIdle(audio);
            var applied = budget;
            if (handle == 0)
            {
                handle = mpv_create();
                if (handle == 0) throw new InvalidOperationException("mpv_create");
                foreach (var pair in new[] { "config=no", "hwdec=auto-safe", "keep-open=yes", "ytdl=no", "audio-display=no", "sub-auto=fuzzy", "volume-max=150", audio ? "vid=no" : "vo=libmpv" })
                {
                    var parts = pair.Split('=');
                    if (mpv_set_option_string(handle, parts[0], parts[1]) < 0) throw new InvalidOperationException(pair);
                }
                ApplyBuffer(handle, applied, true);
                if (mpv_initialize(handle) < 0) throw new InvalidOperationException("mpv_initialize");
                for (int i = 0; i < Keys.Length; i++) mpv_observe_property(handle, (ulong)i, Keys[i], i is 2 or 3 ? 3 : 5);
            }
            else
            {
                while (Marshal.ReadInt32(mpv_wait_event(handle, 0)) != 0) { }
                foreach (var key in new[] { "speed", "pause", "loop-file", "aid", "sid" })
                    mpv_set_property_string(handle, key, key switch { "speed" => "1", "aid" or "sid" => "auto", _ => "no" });
                ApplyBuffer(handle, applied, false);
            }

            List<Action>? deferred = null;
            lock (gate)
            {
                Handle = handle;
                if (stopping)
                {
                    _pendingActions.Clear();
                    _initTcs.TrySetResult(0);
                    return;
                }
                _initialized = true;
                if (_pendingActions.Count > 0)
                {
                    deferred = new List<Action>(_pendingActions);
                    _pendingActions.Clear();
                }
            }
            if (deferred is not null)
            {
                foreach (var act in deferred) act();
            }
            _initTcs.TrySetResult(handle);
            RunLoop(handle, applied);
            reusable = true;
        }
        catch
        {
            _initTcs.TrySetResult(0);
            if (!stopping)
            {
                queue.TryEnqueue(() => { if (!stopping) Changed?.Invoke("error", 1); });
            }
        }
        finally
        {
            lock (gate)
            {
                stopping = true;
                _pendingActions.Clear();
            }
            _initTcs.TrySetResult(0);
            try
            {
                ReleaseRenderer?.Invoke();
                ReleaseRenderer = null;
                if (reusable && Park(handle, audio))
                {
                    runtime.Log($"mpv idle delay={budget.MpvIdleDisposeDelay.TotalSeconds}s");
                    handle = 0;
                }
            }
            finally
            {
                if (handle != 0) mpv_terminate_destroy(handle);
            }
        }
    }

    internal void Command(params string[] args)
    {
        var copy = (string[])args.Clone();
        lock (gate)
        {
            if (stopping) return;
            if (!_initialized)
            {
                _pendingActions.Add(() => CommandUnsafe(copy));
                return;
            }
            CommandUnsafe(copy);
        }
    }

    void CommandUnsafe(string[] args)
    {
        if (Handle == 0 || stopping) return;
        var pointers = new nint[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++) pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            mpv_command_async(Handle, 0, pointers);
        }
        finally { foreach (var p in pointers) Marshal.FreeCoTaskMem(p); }
    }

    internal void Set(string key, double value)
    {
        lock (gate)
        {
            if (stopping) return;
            if (!_initialized)
            {
                _pendingActions.Add(() => SetUnsafe(key, value));
                return;
            }
            SetUnsafe(key, value);
        }
    }

    void SetUnsafe(string key, double value)
    {
        if (Handle == 0 || stopping) return;
        mpv_set_property_async(Handle, 0, key, 5, ref value);
    }

    string Read(string key)
    {
        var p = mpv_get_property_string(Handle, key);
        if (p == 0) return string.Empty;
        try { return Marshal.PtrToStringUTF8(p) ?? ""; }
        finally { mpv_free(p); }
    }

    void RunLoop(nint handle, ResourceBudget applied)
    {
        // Preserve the last sample when a seek ends while paused. A leading-edge-only
        // throttle can leave the UI at the previous frame until playback resumes.
        long nextPositionAt = 0;
        double? pendingPosition = null;
        while (!stopping)
        {
            var current = budget;
            if (applied.MpvDemuxerMaxBytes != current.MpvDemuxerMaxBytes)
            {
                ApplyBuffer(handle, current, false);
                applied = current;
            }
            var timeout = pendingPosition.HasValue ? Math.Max(0, nextPositionAt - Environment.TickCount64) / 1000d : -1;
            var e = Marshal.PtrToStructure<Event>(mpv_wait_event(handle, timeout));
            if (stopping) break;
            var now = Environment.TickCount64;
            if (e.Id is 6 or 7) // start/end file
            {
                pendingPosition = null;
                nextPositionAt = 0;
            }
            else if (pendingPosition is double latest && now >= nextPositionAt)
            {
                pendingPosition = null;
                nextPositionAt = now + 100;
                queue.TryEnqueue(() => { if (!stopping) Changed?.Invoke("time-pos", latest); });
            }
            if ((Interlocked.Exchange(ref metadataRequested, 0) != 0 || e.Id == 8) && Metadata is not null)
                PublishMetadata();
            if (e.Id == 8)
            {
                var tracks = new List<(string, string, string)>();
                if (int.TryParse(Read("track-list/count"), out var count))
                    for (int i = 0; i < count; i++)
                    {
                        string prefix = $"track-list/{i}/";
                        tracks.Add((Read(prefix + "type"), Read(prefix + "id"), Read(prefix + "lang") + " " + Read(prefix + "title")));
                    }
                queue.TryEnqueue(() => { if (!stopping) Tracks?.Invoke(tracks); });
            }
            if (e.Id == 7 && e.Data != 0 && Marshal.ReadInt32(e.Data) == 4)
                queue.TryEnqueue(() => { if (!stopping) Changed?.Invoke("error", 1); });
            if (e.Id != 22 || e.Data == 0 || e.Key >= (ulong)Keys.Length) continue;
            var prop = Marshal.PtrToStructure<Property>(e.Data);
            if (prop.Data == 0 || prop.Format is not (3 or 5)) continue;
            var value = prop.Format == 3 ? Marshal.ReadInt32(prop.Data) : Marshal.PtrToStructure<double>(prop.Data);
            var key = Keys[e.Key];
            if (key == "time-pos")
            {
                if (now < nextPositionAt)
                {
                    pendingPosition = value;
                    continue;
                }
                nextPositionAt = now + 100;
            }
            queue.TryEnqueue(() => { if (!stopping) Changed?.Invoke(key, value); });
        }
    }

    public void Dispose()
    {
        runtime.Profile.BudgetChanged -= BudgetUpdated;
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
            _pendingActions.Clear();
            if (_initialized && Handle != 0) mpv_wakeup(Handle);
        }
    }
}
