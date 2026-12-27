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

/// <summary>One output audio track (a channel): a set of capture streams summed and AAC-encoded.</summary>
internal sealed class AudioTrack : IDisposable
{
    const float Audible = 0.0003f; // about -70 dB
    public Channel Channel { get; }
    public string Name => Channel.Title;
    public AacEncoder Encoder { get; }
    readonly Dictionary<string, CaptureStream> _sources = new();
    readonly object _lock = new();
    /// <summary>Whole seconds of the shared clock in which there was sound.</summary>
    readonly Queue<long> _heard = new();
    long _lastHeard = long.MinValue;
    float _gain = float.NaN;
    public long NextSample = long.MinValue;

    public AudioTrack(Channel channel) { Channel = channel; Encoder = new AacEncoder(channel.Bitrate); }

    public IReadOnlyCollection<string> SourceKeys { get { lock (_lock) return _sources.Keys.ToList(); } }

    public void Add(string key, CaptureStream s) { lock (_lock) _sources[key] = s; }

    public void Remove(string key)
    {
        CaptureStream? s;
        lock (_lock) { if (!_sources.Remove(key, out s)) return; }
        s.Dispose();
    }

    public bool Has(string key) { lock (_lock) return _sources.ContainsKey(key); }

    public void Mix(long pos, Span<float> dst, float gain)
    {
        dst.Clear();
        lock (_lock) foreach (var s in _sources.Values) s.Fifo.MixInto(pos, dst, 1f);
        // The volume glides to its new value within the block: no clicks while the slider moves.
        float from = float.IsNaN(_gain) ? gain : _gain, peak = 0;
        for (int i = 0; i < dst.Length; i++)
        {
            dst[i] *= from + (gain - from) * i / dst.Length;
            peak = Math.Max(peak, Math.Abs(dst[i]));
        }
        _gain = gain;
        long second = pos / CaptureStream.Rate;
        if (peak < Audible || second == _lastHeard) return;
        lock (_heard)
        {
            _heard.Enqueue(_lastHeard = second);
            while (_heard.Peek() < second - 700) _heard.Dequeue(); // longer than the longest clip
        }
    }

    /// <summary>Was there any sound between two moments (seconds on the shared clock)?</summary>
    public bool HeardBetween(double from, double to) { lock (_heard) return _heard.Any(s => s + 1 > from && s < to); }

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
/// One audio track per channel (Game, Chat, Media, Aux, Microphone), with its sources kept up to date: one process-loopback capture per
/// app with an audio session, in the channel the user (or the default) gave it. Audio routers (Sonar/Broadcast/Voicemeeter) play your
/// mic again and stay out. Which app goes where, volumes and the mic can change while recording: the buffer is kept.
/// </summary>
internal sealed class AudioEngine : IDisposable
{
    public const double Latency = 0.15; // seconds the encoder stays behind real time so late packets still land

    volatile Settings _settings;
    public IReadOnlyList<AudioTrack> Tracks { get; } = Channels.All.Select(c => new AudioTrack(c)).ToArray();

    Thread? _pump, _manager;
    readonly AutoResetEvent _wake = new(false);
    volatile bool _stop;
    string _micKey = "";

    public AudioEngine(Settings settings) => _settings = settings;

    /// <summary>Takes over new settings right away, without a gap in the recording.</summary>
    public void Apply(Settings settings) { _settings = settings; _wake.Set(); }

    /// <summary>The tracks worth keeping in a clip: those with sound in it. Game always, so there is at least one.</summary>
    public IReadOnlyList<(int Index, string Title)> HeardTracks(double from, double to) =>
        Tracks.Select((t, i) => (Track: t, i)).Where(x => x.i == 0 || x.Track.HeardBetween(from, to)).Select(x => (x.i, x.Track.Name)).ToList();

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
            _wake.WaitOne(2000);
            if (_stop) return;
            try { RefreshSources(); } catch (Exception e) { Log.Warn($"audio refresh: {e.Message}"); }
        }
    }

    /// <summary>Re-scans apps and mic (every 2 s and after a change) and adds or removes capture streams.</summary>
    void RefreshSources()
    {
        var s = _settings;
        foreach (var t in Tracks) t.DropFailed();
        var tree = ProcessTree.Snapshot();
        var plan = ProcessTree.Plan(tree, Wasapi.RenderSessions().Keys, app => Channels.Of(s, app), (uint)Environment.ProcessId);
        string micId = s.Microphone switch { "none" => "", "default" => Wasapi.DefaultEndpointId(1), var id => id };
        if (_micKey != micId) { Log.Info($"microphone: {micId}"); _micKey = micId; }

        // First take everything away, then add: an app that moves is never in two channels.
        var wanted = Tracks.Select(t => (Track: t, Keys: (s.MutedChannels.Contains(t.Channel.Id) ? Enumerable.Empty<string>()
            : t.Channel.Id == Channels.Mic ? (micId.Length > 0 ? new[] { "mic:" + micId } : Array.Empty<string>())
            : plan.Where(p => p.Value == t.Channel.Id).Select(p => "pid:" + p.Key)).ToHashSet())).ToList();
        foreach (var (track, keys) in wanted)
            foreach (var k in track.SourceKeys.Where(k => !keys.Contains(k)).ToList())
            {
                track.Remove(k);
                Log.Info($"{track.Name}: removed {k}");
            }
        foreach (var (track, keys) in wanted)
            foreach (var k in keys.Where(k => !track.Has(k)))
            {
                string name = k.StartsWith("mic:") ? "mic" : tree[uint.Parse(k[4..])].Name;
                try
                {
                    track.Add(k, name == "mic" && k.StartsWith("mic:")
                        ? new CaptureStream("mic", Wasapi.ActivateEndpointById(k[4..]), loopback: false)
                        : new CaptureStream($"{name}({k[4..]})", Wasapi.ActivateProcessLoopback(uint.Parse(k[4..]), include: true), loopback: true));
                    Log.Info($"{track.Name}: added {name} {k}");
                }
                catch (Exception e) { Log.Warn($"{track.Name}: cannot capture {name} {k}: {e.Message}"); }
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
            var s = _settings;
            foreach (var t in Tracks)
            {
                try
                {
                    if (t.NextSample == long.MinValue) t.NextSample = target;
                    if (target - t.NextSample > CaptureStream.Rate * 2) t.NextSample = target; // stalled: skip ahead
                    while (t.NextSample + AacEncoder.FrameSize <= target)
                    {
                        t.Mix(t.NextSample, block, s.VolumeOf(t.Channel.Id) / 100f);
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
        _wake.Set();
        _pump?.Join(1000);
        _manager?.Join(3000);
        foreach (var t in Tracks) t.Dispose();
    }
}
