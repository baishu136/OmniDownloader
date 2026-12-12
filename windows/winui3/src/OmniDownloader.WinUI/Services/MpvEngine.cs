using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace OmniDownloader.WinUI.Services;

internal sealed class MpvEngine : IDisposable
{
    const string Lib = "libmpv-2.dll";
    [DllImport(Lib)] static extern nint mpv_create();
    [DllImport(Lib)] static extern int mpv_initialize(nint h);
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
    internal readonly nint Handle;
    readonly DispatcherQueue queue;
    readonly Task worker;
    volatile bool stopping;
    readonly object gate = new();
    internal event Action<string, double>? Changed;
    internal sealed record VideoInfo(string Width, string Height, string Fps, string Video,
        string Audio, string Bitrate, string Duration, string Bytes);
    internal event Action<VideoInfo>? Metadata;
    private int metadataRequested;
    internal void RequestMetadata()
    {
        lock (gate)
        {
            if (stopping) return;
            Interlocked.Exchange(ref metadataRequested, 1);
            mpv_wakeup(Handle);
        }
    }

    // Only the event worker calls synchronous libmpv getters. Never hold the UI lock here.
    private void PublishMetadata()
    {
        string First(string key, string fallback) => Read(key) is { Length: > 0 } text ? text : Read(fallback);
        var info = new VideoInfo(Read("width"), Read("height"),
            First("container-fps", "estimated-vf-fps"), First("video-format", "video-codec"),
            First("audio-codec-name", "audio-codec"), Read("video-bitrate"), Read("duration"), Read("file-size"));
        queue.TryEnqueue(() => { if (!stopping) Metadata?.Invoke(info); });
    }
    internal event Action<List<(string Kind, string Id, string Name)>>? Tracks;
    internal Task Completion => worker;
    internal Action? ReleaseRenderer { get; set; }
    static readonly string[] Keys = ["time-pos", "duration", "pause", "eof-reached", "volume", "speed"];
    internal MpvEngine(DispatcherQueue dispatcher, bool audio)
    {
        queue = dispatcher;
        Handle = mpv_create();
        if (Handle == 0) throw new InvalidOperationException("mpv_create");
        try
        {
            foreach (var pair in new[] { "config=no", "hwdec=auto-safe", "keep-open=yes", "ytdl=no", "audio-display=no", "sub-auto=fuzzy", "volume-max=150", audio ? "vid=no" : "vo=libmpv" })
            {
                var parts = pair.Split('=');
                if (mpv_set_option_string(Handle, parts[0], parts[1]) < 0) throw new InvalidOperationException(pair);
            }
            if (mpv_initialize(Handle) < 0) throw new InvalidOperationException("mpv_initialize");
            for (int i = 0; i < Keys.Length; i++) mpv_observe_property(Handle, (ulong)i, Keys[i], i is 2 or 3 ? 3 : 5);
            worker = Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);
        }
        catch { mpv_terminate_destroy(Handle); throw; }
    }
    internal void Command(params string[] args)
    {
        lock (gate)
        {
            if (stopping) return;
            var pointers = new nint[args.Length + 1];
            try
            {
                for (int i = 0; i < args.Length; i++) pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                mpv_command_async(Handle, 0, pointers);
            }
            finally { foreach (var p in pointers) Marshal.FreeCoTaskMem(p); }
        }
    }
    internal void Set(string key, double value)
    {
        lock (gate) if (!stopping) mpv_set_property_async(Handle, 0, key, 5, ref value);
    }
    string Read(string key)
    {
        var p = mpv_get_property_string(Handle, key);
        if (p == 0) return string.Empty;
        try { return Marshal.PtrToStringUTF8(p) ?? ""; }
        finally { mpv_free(p); }
    }
    void Run()
    {
        long last = 0;
        try
        {
            while (!stopping)
            {
                var e = Marshal.PtrToStructure<Event>(mpv_wait_event(Handle, -1));
                if (stopping) break;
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
                if (e.Key == 0 && Environment.TickCount64 - last < 100) continue;
                if (e.Key == 0) last = Environment.TickCount64;
                var value = prop.Format == 3 ? Marshal.ReadInt32(prop.Data) : Marshal.PtrToStructure<double>(prop.Data);
                var key = Keys[e.Key];
                queue.TryEnqueue(() => { if (!stopping) Changed?.Invoke(key, value); });
            }
        }
        finally
        {
            lock (gate) stopping = true;
            try { ReleaseRenderer?.Invoke(); }
            finally { mpv_terminate_destroy(Handle); }
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
            mpv_wakeup(Handle);
        }
    }
}
