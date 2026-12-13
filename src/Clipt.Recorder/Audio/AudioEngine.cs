using Clipt.Core;
using Clipt.Core.Audio;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Clipt.Recorder.Audio;

/// <summary>AAC-LC encoder (FFmpeg native), 48 kHz stereo, pts in samples on the shared timeline.</summary>
internal sealed unsafe class AacEncoder : IDisposable
{
    public const int FrameSize = 1024;
    AVCodecContext* _ctx;
    AVFrame* _frame;
    AVPacket* _pkt;
    public AVCodecContext* Context => _ctx;
    public Action<IntPtr>? Sink;

    public AacEncoder(long bitrate)
    {
        var codec = avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        _ctx = avcodec_alloc_context3(codec);
        _ctx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _ctx->sample_rate = CaptureStream.Rate;
        _ctx->bit_rate = bitrate;
        _ctx->time_base = new AVRational { num = 1, den = CaptureStream.Rate };
        av_channel_layout_default(&_ctx->ch_layout, 2);
        Ffmpeg.Check(avcodec_open2(_ctx, codec, null), "aac open");
        _frame = av_frame_alloc();
        _frame->nb_samples = FrameSize;
        _frame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _frame->sample_rate = CaptureStream.Rate;
        av_channel_layout_copy(&_frame->ch_layout, &_ctx->ch_layout);
        Ffmpeg.Check(av_frame_get_buffer(_frame, 0), "aac frame buffer");
        _pkt = av_packet_alloc();
    }

    public void Encode(ReadOnlySpan<float> interleaved, long pts)
    {
        Ffmpeg.Check(av_frame_make_writable(_frame), "make_writable");
        var l = (float*)_frame->data[0];
        var r = (float*)_frame->data[1];
        for (int i = 0; i < FrameSize; i++)
        {
            l[i] = Math.Clamp(interleaved[i * 2], -1f, 1f);
            r[i] = Math.Clamp(interleaved[i * 2 + 1], -1f, 1f);
        }
        _frame->pts = pts;
        Ffmpeg.Check(avcodec_send_frame(_ctx, _frame), "aac send");
        while (avcodec_receive_packet(_ctx, _pkt) >= 0)
        {
            Sink?.Invoke((IntPtr)_pkt);
            av_packet_unref(_pkt);
        }
    }

    public void Dispose()
    {
        fixed (AVFrame** f = &_frame) av_frame_free(f);
        fixed (AVPacket** p = &_pkt) av_packet_free(p);
        fixed (AVCodecContext** c = &_ctx) avcodec_free_context(c);
    }
}

/// <summary>One output audio track (desktop / Discord / mic): a set of capture streams summed and AAC-encoded.</summary>
internal sealed class AudioTrack : IDisposable
{
    public string Name { get; }
    public AacEncoder Encoder { get; }
    readonly Dictionary<string, CaptureStream> _sources = new();
    readonly object _lock = new();
    public long NextSample = long.MinValue;

    public AudioTrack(string name, long bitrate) { Name = name; Encoder = new AacEncoder(bitrate); }

    public IReadOnlyCollection<string> SourceKeys { get { lock (_lock) return _sources.Keys.ToList(); } }

    public void Add(string key, CaptureStream s) { lock (_lock) _sources[key] = s; }

    public void Remove(string key)
    {
        CaptureStream? s;
        lock (_lock) { if (!_sources.Remove(key, out s)) return; }
        s.Dispose();
    }

    public bool Has(string key) { lock (_lock) return _sources.ContainsKey(key); }

    public void Mix(long pos, Span<float> dst)
    {
        dst.Clear();
        lock (_lock) foreach (var s in _sources.Values) s.Fifo.MixInto(pos, dst, 1f);
    }

    /// <summary>Removes sources whose capture thread died (e.g. the app closed).</summary>
    public void DropFailed()
    {
        List<string> dead;
        lock (_lock) dead = _sources.Where(kv => kv.Value.Failed).Select(kv => kv.Key).ToList();
        foreach (var k in dead) Remove(k);
    }

    public void Dispose()
    {
        foreach (var k in SourceKeys) Remove(k);
        Encoder.Dispose();
    }
}

/// <summary>
/// Builds the three audio tracks and keeps their sources up to date:
/// - Desktop: one process-loopback capture per app with an audio session, excluding Discord, audio routers
///   (Sonar/Broadcast/Voicemeeter re-render your mic) and Clipt itself. Phase 0 showed a single
///   "everything except Discord" capture would record the user's own voice twice.
/// - Discord: process loopback of the Discord process tree.
/// - Mic: the chosen (or default) capture device.
/// </summary>
internal sealed class AudioEngine : IDisposable
{
    public const double Latency = 0.15; // seconds the encoder stays behind real time so late packets still land

    static readonly string[] Routers = { "steelseriessonar", "nvidia broadcast", "voicemeeter", "voicemeeterpro", "voicemeeter8", "voicemeeter8x64",
                                         "voicemeeterpro_x64", "voicemeeter_x64", "audiodg", "audiorelay", "obs64", "obs32" };
    readonly Settings _settings;
    public AudioTrack Desktop { get; } = new("Desktop", 192_000);
    public AudioTrack Discord { get; } = new("Discord", 160_000);
    public AudioTrack Mic { get; } = new("Microphone", 160_000); // track title in the clip; the editor shows it in the UI language
    public IReadOnlyList<AudioTrack> Tracks => new[] { Desktop, Discord, Mic };

    Thread? _pump, _manager;
    volatile bool _stop;
    string _micKey = "";

    public AudioEngine(Settings settings) => _settings = settings;

    public void Start()
    {
        RefreshSources();
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "audio-pump", Priority = ThreadPriority.AboveNormal };
        _manager = new Thread(ManagerLoop) { IsBackground = true, Name = "audio-sources" };
        _pump.Start();
        _manager.Start();
    }

    void ManagerLoop()
    {
        while (!_stop)
        {
            for (int i = 0; i < 20 && !_stop; i++) Thread.Sleep(100);
            try { RefreshSources(); } catch (Exception e) { Log.Warn($"audio refresh: {e.Message}"); }
        }
    }

    /// <summary>Re-scans apps/Discord/mic every 2 s and adds or removes capture streams.</summary>
    void RefreshSources()
    {
        foreach (var t in Tracks) t.DropFailed();
        var tree = ProcessTree.Snapshot();
        uint self = (uint)Environment.ProcessId;
        var excluded = new HashSet<string>(Routers.Concat(_settings.ExcludedApps.Select(a => a.ToLowerInvariant().Replace(".exe", ""))));
        bool IsExcluded(uint pid) => pid == self || (tree.TryGetValue(pid, out var p) && (excluded.Contains(p.Name) || p.Name == "discord"));

        // Discord: root of each Discord tree.
        var discordRoots = _settings.RecordDiscord ? tree.Where(kv => kv.Value.Name == "discord" &&
            !(tree.TryGetValue(kv.Value.Parent, out var par) && par.Name == "discord")).Select(kv => kv.Key).ToHashSet() : new();
        Sync(Discord, discordRoots.Select(p => "pid:" + p), key => ProcessLoopback(uint.Parse(key[4..]), "discord"));

        // Desktop: apps with audio sessions; include whole trees but never a tree that contains an excluded process.
        var candidates = Wasapi.RenderSessionPids().Where(p => tree.ContainsKey(p) && !IsExcluded(p)).ToHashSet();
        var include = new HashSet<uint>();
        foreach (var pid in candidates)
        {
            if (ProcessTree.HasAncestorIn(tree, pid, candidates)) continue;         // covered by an ancestor's tree
            if (ProcessTree.SubtreeAny(tree, pid, IsExcluded)) continue;             // would also capture Discord/router/us
            include.Add(pid);
        }
        // Children of a skipped parent are fine on their own: re-add candidates whose covering ancestor was rejected.
        foreach (var pid in candidates)
            if (!include.Contains(pid) && !ProcessTree.HasAncestorIn(tree, pid, include) && !ProcessTree.SubtreeAny(tree, pid, IsExcluded))
                include.Add(pid);
        Sync(Desktop, include.Select(p => "pid:" + p), key => ProcessLoopback(uint.Parse(key[4..]), tree.GetValueOrDefault(uint.Parse(key[4..])).Name));

        // Mic: follows the Windows default unless a device id is set.
        if (_settings.Microphone != "none")
        {
            string id = _settings.Microphone == "default" ? Wasapi.DefaultEndpointId(1) : _settings.Microphone;
            Sync(Mic, id.Length > 0 ? new[] { "mic:" + id } : Array.Empty<string>(), key =>
                new CaptureStream("mic", Wasapi.ActivateEndpointById(key[4..]), loopback: false));
            if (_micKey != id) { Log.Info($"microphone: {id}"); _micKey = id; }
        }
    }

    static CaptureStream ProcessLoopback(uint pid, string? name) =>
        new($"{name}({pid})", Wasapi.ActivateProcessLoopback(pid, include: true), loopback: true);

    static void Sync(AudioTrack track, IEnumerable<string> wanted, Func<string, CaptureStream> create)
    {
        var want = wanted.ToHashSet();
        foreach (var k in track.SourceKeys.Where(k => !want.Contains(k)).ToList())
        {
            track.Remove(k);
            Log.Info($"{track.Name}: removed {k}");
        }
        foreach (var k in want.Where(k => !track.Has(k)))
        {
            try
            {
                track.Add(k, create(k));
                Log.Info($"{track.Name}: added {k}");
            }
            catch (Exception e) { Log.Warn($"{track.Name}: cannot capture {k}: {e.Message}"); }
        }
    }

    /// <summary>Every 10 ms: mix and encode all complete 1024-sample blocks that are older than <see cref="Latency"/>.</summary>
    void PumpLoop()
    {
        var block = new float[AacEncoder.FrameSize * 2];
        while (!_stop)
        {
            Thread.Sleep(10);
            long target = (long)((Clock.Now - Latency) * CaptureStream.Rate);
            foreach (var t in Tracks)
            {
                try
                {
                    if (t.NextSample == long.MinValue) t.NextSample = target;
                    if (target - t.NextSample > CaptureStream.Rate * 2) t.NextSample = target; // stalled: skip ahead
                    while (t.NextSample + AacEncoder.FrameSize <= target)
                    {
                        t.Mix(t.NextSample, block);
                        t.Encoder.Encode(block, t.NextSample);
                        t.NextSample += AacEncoder.FrameSize;
                    }
                }
                catch (Exception e) { Log.Error($"audio pump {t.Name}", e); Thread.Sleep(500); }
            }
        }
    }

    public void Dispose()
    {
        _stop = true;
        _pump?.Join(1000);
        _manager?.Join(3000);
        foreach (var t in Tracks) t.Dispose();
    }
}

internal static class ProcessTree
{
    public readonly record struct Proc(uint Parent, string Name);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    /// <summary>pid → (parent, lower-case name without .exe).</summary>
    public static Dictionary<uint, Proc> Snapshot()
    {
        var all = new Dictionary<uint, Proc>();
        var h = CreateToolhelp32Snapshot(2, 0);
        var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        for (bool ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e))
        {
            var n = e.szExeFile.ToLowerInvariant();
            if (n.EndsWith(".exe")) n = n[..^4];
            all[e.th32ProcessID] = new Proc(e.th32ParentProcessID, n);
        }
        CloseHandle(h);
        return all;
    }

    public static bool HasAncestorIn(Dictionary<uint, Proc> tree, uint pid, HashSet<uint> set)
    {
        var seen = new HashSet<uint>();
        while (tree.TryGetValue(pid, out var p) && p.Parent != 0 && seen.Add(pid))
        {
            if (set.Contains(p.Parent)) return true;
            pid = p.Parent;
        }
        return false;
    }

    public static bool SubtreeAny(Dictionary<uint, Proc> tree, uint root, Func<uint, bool> pred)
    {
        var stack = new Stack<uint>();
        stack.Push(root);
        var seen = new HashSet<uint>();
        while (stack.Count > 0)
        {
            var pid = stack.Pop();
            if (!seen.Add(pid)) continue;
            if (pid != root && pred(pid)) return true;
            foreach (var kv in tree) if (kv.Value.Parent == pid && kv.Key != pid) stack.Push(kv.Key);
        }
        return false;
    }
}
