using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clipt.Core;
using Clipt.Core.Audio;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Clipt.Media;

/// <summary>Software H.264 decode of the clip's video, scaled to preview size (BGRA) with libswscale.</summary>
internal sealed unsafe class VideoDecoder : IDisposable
{
    AVFormatContext* _fc;
    AVCodecContext* _dec;
    SwsContext* _sws;
    AVFrame* _frame;
    AVPacket* _pkt;
    readonly int _stream;
    readonly AVRational _tb;
    readonly double _fileStart;
    public int Width { get; }
    public int Height { get; }

    public VideoDecoder(string path, int maxW, int maxH)
    {
        AVFormatContext* fc = null;
        Ffmpeg.Check(avformat_open_input(&fc, path, null, null), "open");
        _fc = fc;
        Ffmpeg.Check(avformat_find_stream_info(_fc, null), "stream info");
        _stream = av_find_best_stream(_fc, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
        Ffmpeg.Check(_stream, "no video");
        for (int i = 0; i < _fc->nb_streams; i++) _fc->streams[i]->discard = i == _stream ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_ALL;
        var st = _fc->streams[_stream];
        _tb = st->time_base;
        _fileStart = _fc->start_time != AV_NOPTS_VALUE ? _fc->start_time / (double)AV_TIME_BASE : 0;
        var codec = avcodec_find_decoder(st->codecpar->codec_id);
        _dec = avcodec_alloc_context3(codec);
        avcodec_parameters_to_context(_dec, st->codecpar);
        _dec->thread_count = 0;
        Ffmpeg.Check(avcodec_open2(_dec, codec, null), "video decoder");

        double s = Math.Min(1.0, Math.Min((double)maxW / _dec->width, (double)maxH / _dec->height));
        Width = Math.Max(2, (int)(_dec->width * s) & ~1);
        Height = Math.Max(2, (int)(_dec->height * s) & ~1);
        _frame = av_frame_alloc();
        _pkt = av_packet_alloc();
    }

    /// <summary>Decodes the next frame into dst (BGRA, Width×Height). Returns its clip time, or null at the end.
    /// Frames before <paramref name="from"/> are not converted: they are only passed on the way (much faster).</summary>
    public double? Next(byte[] dst, double from = double.MinValue)
    {
        while (true)
        {
            int r = avcodec_receive_frame(_dec, _frame);
            if (r >= 0)
            {
                long pts = _frame->best_effort_timestamp;
                double t = pts == AV_NOPTS_VALUE ? 0 : pts * av_q2d(_tb) - _fileStart;
                if (t >= from) Convert(dst);
                return t;
            }
            if (r == AVERROR_EOF) return null;
            if (av_read_frame(_fc, _pkt) < 0) { avcodec_send_packet(_dec, null); continue; }
            if (_pkt->stream_index == _stream) avcodec_send_packet(_dec, _pkt);
            av_packet_unref(_pkt);
        }
    }

    /// <summary>Seeks to the keyframe before t and decodes forward to the frame showing t.</summary>
    public double? DecodeAt(double t, byte[] dst, double frameDur)
    {
        // Only the last few frames are converted; when the file ends before that, once more with all of them.
        var at = DecodeAt(t, dst, frameDur, t - 0.1);
        return at == null || at >= t - 0.1 ? at : DecodeAt(t, dst, frameDur, double.MinValue);
    }

    double? DecodeAt(double t, byte[] dst, double frameDur, double from)
    {
        long ts = (long)((t + _fileStart) / av_q2d(_tb));
        av_seek_frame(_fc, _stream, ts, AVSEEK_FLAG_BACKWARD);
        avcodec_flush_buffers(_dec);
        double? got = null;
        while (true)
        {
            var f = Next(dst, from);
            if (f == null) return got;
            got = f;
            if (f >= t - frameDur * 0.5) return f;
        }
    }

    void Convert(byte[] dst)
    {
        _sws = sws_getCachedContext(_sws, _frame->width, _frame->height, (AVPixelFormat)_frame->format,
            Width, Height, AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
        fixed (byte* d = dst)
        {
            var dstData = new byte_ptrArray4 { [0] = d };
            var dstLine = new int_array4 { [0] = Width * 4 };
            sws_scale(_sws, _frame->data, _frame->linesize, 0, _frame->height, dstData, dstLine);
        }
    }

    public void Dispose()
    {
        sws_freeContext(_sws);
        fixed (AVFrame** f = &_frame) av_frame_free(f);
        fixed (AVPacket** p = &_pkt) av_packet_free(p);
        fixed (AVCodecContext** c = &_dec) avcodec_free_context(c);
        fixed (AVFormatContext** f = &_fc) avformat_close_input(f);
    }
}

/// <summary>WASAPI shared-mode output on the default device; float 48 kHz stereo pulled from a mixer callback.</summary>
internal sealed class AudioOut : IDisposable
{
    const int Rate = DecodedTrack.Rate;
    readonly IAudioClient? _client;
    readonly IAudioRenderClient? _render;
    readonly uint _bufferFrames;
    readonly Thread? _thread;
    readonly object _lock = new();
    volatile bool _stop, _playing;
    long _startFrame, _written;
    readonly Func<long, Span<float>, int> _fill;
    readonly Stopwatch _fallback = new();

    public bool Works => _client != null;

    public AudioOut(Func<long, Span<float>, int> fill)
    {
        _fill = fill;
        try
        {
            _client = Wasapi.ActivateEndpointById(Wasapi.DefaultEndpointId(0));
            IntPtr fmt = Marshal.AllocHGlobal(18);
            try
            {
                Marshal.WriteInt16(fmt, 0, 3); Marshal.WriteInt16(fmt, 2, 2); Marshal.WriteInt32(fmt, 4, Rate);
                Marshal.WriteInt32(fmt, 8, Rate * 8); Marshal.WriteInt16(fmt, 12, 8); Marshal.WriteInt16(fmt, 14, 32); Marshal.WriteInt16(fmt, 16, 0);
                Wasapi.Check(_client.Initialize(0, Wasapi.AUTOCONVERTPCM | Wasapi.SRC_DEFAULT_QUALITY, 1_000_000, 0, fmt, IntPtr.Zero), "render init");
            }
            finally { Marshal.FreeHGlobal(fmt); }
            _client.GetBufferSize(out _bufferFrames);
            var iid = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
            Wasapi.Check(_client.GetService(ref iid, out var r), "render client");
            _render = (IAudioRenderClient)r;
            _thread = new Thread(Run) { IsBackground = true, Name = "audio-out", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
        catch (Exception e)
        {
            Log.Warn($"no audio output, playing without sound: {e.Message}");
            _client = null;
        }
    }

    /// <summary>Seconds of the clip that are audible right now.</summary>
    public double Position
    {
        get
        {
            lock (_lock)
            {
                if (_client == null) return _startFrame / (double)Rate + (_playing ? _fallback.Elapsed.TotalSeconds : 0);
                _client.GetCurrentPadding(out uint pad);
                return Math.Max(_startFrame, _startFrame + _written - pad) / (double)Rate;
            }
        }
    }

    public void Play(double from)
    {
        lock (_lock)
        {
            _client?.Stop(); _client?.Reset();
            _startFrame = (long)(from * Rate);
            _written = 0;
            _fallback.Restart();
            _playing = true;
            if (_client != null) { FillLocked(); _client.Start(); }
        }
    }

    public void Pause(double at)
    {
        lock (_lock)
        {
            _playing = false;
            _client?.Stop(); _client?.Reset();
            _startFrame = (long)(at * Rate);
            _written = 0;
            _fallback.Reset();
        }
    }

    void Run()
    {
        while (!_stop)
        {
            Thread.Sleep(5);
            lock (_lock) if (_playing) FillLocked();
        }
    }

    unsafe void FillLocked()
    {
        _client!.GetCurrentPadding(out uint pad);
        uint free = _bufferFrames - pad;
        if (free == 0) return;
        if (_render!.GetBuffer(free, out var data) < 0) return;
        var span = new Span<float>((void*)data, (int)free * 2);
        _fill(_startFrame + _written, span);
        _render.ReleaseBuffer(free, 0);
        _written += free;
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(500);
        try { _client?.Stop(); } catch { }
    }
}

/// <summary>
/// Preview player: video frames on a background thread, timed against the audio output clock (audio is master).
/// Audio is mixed live from the separate tracks, so volume sliders are heard immediately.
/// </summary>
public sealed class ClipPlayer : IDisposable
{
    readonly ClipInfo _info;
    readonly VideoDecoder _video;
    readonly AudioOut _audio;
    readonly Thread _thread;
    readonly AutoResetEvent _wake = new(false);
    readonly byte[] _buf;
    readonly double _frameDur;
    volatile bool _stop, _playing;
    double _seekTarget = -1;
    readonly object _seekLock = new();
    double _pendingT = double.NaN;
    bool _havePending;

    public IReadOnlyList<DecodedTrack> Tracks { get; }
    public float[] Volumes { get; }
    public bool[] Muted { get; }
    public bool[] Solo { get; }
    /// <summary>Cut-out ranges (start, end), sorted; skipped while playing. Replace the whole array to change it.</summary>
    public (double Start, double End)[] Removed { get => _removed; set => _removed = value; }
    volatile (double Start, double End)[] _removed = Array.Empty<(double, double)>();
    public WriteableBitmap Bitmap { get; }
    public double Duration => _info.Duration;
    public double In { get; set; }
    public double Out { get; set; }
    public bool Playing => _playing;
    public double Position => _playing ? Math.Min(_audio.Position, Out) : _stillPos;
    double _stillPos;
    public event Action? Stopped;

    public ClipPlayer(ClipInfo info, IReadOnlyList<DecodedTrack> tracks)
    {
        _info = info;
        Tracks = tracks;
        Volumes = Enumerable.Repeat(1f, tracks.Count).ToArray();
        Muted = new bool[tracks.Count];
        Solo = new bool[tracks.Count];
        In = 0; Out = info.Duration;
        _frameDur = 1.0 / (info.Fps > 0 ? info.Fps : 60);
        _video = new VideoDecoder(info.Path, 1280, 720);
        _buf = new byte[_video.Width * _video.Height * 4];
        Bitmap = new WriteableBitmap(_video.Width, _video.Height, 96, 96, PixelFormats.Bgr32, null);
        _audio = new AudioOut(Mix);
        _thread = new Thread(Run) { IsBackground = true, Name = "video-preview" };
        _thread.Start();
        Seek(0);
    }

    /// <summary>Mixes all tracks with their volume into dst (float stereo) starting at a clip frame.</summary>
    int Mix(long frame, Span<float> dst)
    {
        dst.Clear();
        int n = dst.Length / 2;
        long outFrame = (long)(Out * DecodedTrack.Rate);
        bool anySolo = Solo.Any(x => x);
        for (int t = 0; t < Tracks.Count; t++)
        {
            if (Muted[t] || Volumes[t] <= 0 || (anySolo && !Solo[t])) continue;
            float g = Volumes[t] / 32768f;
            var s = Tracks[t].Samples;
            for (int i = 0; i < n; i++)
            {
                long f = frame + i;
                if (f < 0 || f >= outFrame || f * 2 + 1 >= s.Length) continue;
                dst[i * 2] += s[f * 2] * g;
                dst[i * 2 + 1] += s[f * 2 + 1] * g;
            }
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = Math.Clamp(dst[i], -1f, 1f);
        // Silence cut-out parts (the video thread jumps over them; this keeps the buffered audio clean).
        foreach (var (a, b) in _removed)
        {
            long fa = (long)(a * DecodedTrack.Rate) - frame, fb = (long)(b * DecodedTrack.Rate) - frame;
            if (fb <= 0 || fa >= n) continue;
            dst.Slice((int)Math.Max(0, fa) * 2, (int)(Math.Min(n, fb) - Math.Max(0, fa)) * 2).Clear();
        }
        return n;
    }

    public void Play()
    {
        double from = _stillPos >= Out - 0.05 || _stillPos < In ? In : _stillPos;
        from = SkipRemoved(from);
        if (from >= Out - 0.02) from = SkipRemoved(In);
        lock (_seekLock) { _seekTarget = from; }
        _playing = true;
        _wake.Set();
    }

    public void Pause()
    {
        if (!_playing) return;
        _stillPos = Position;
        _playing = false;
        _audio.Pause(_stillPos);
        _wake.Set();
    }

    public void Seek(double t)
    {
        t = Math.Clamp(t, 0, Math.Max(0, Duration - 0.001));
        _stillPos = t;
        lock (_seekLock) _seekTarget = t;
        if (_playing) _audio.Pause(t);
        _wake.Set();
    }

    void Run()
    {
        while (!_stop)
        {
            try
            {
                double seek;
                lock (_seekLock) { seek = _seekTarget; _seekTarget = -1; }
                if (seek >= 0)
                {
                    var t = _video.DecodeAt(seek, _buf, _frameDur);
                    Present();
                    _havePending = false;
                    if (_playing) _audio.Play(seek);
                    continue;
                }
                if (!_playing) { _wake.WaitOne(200); continue; }

                if (!_havePending)
                {
                    var t = _video.Next(_buf);
                    if (t == null) { EndReached(); continue; }
                    _pendingT = t.Value;
                    _havePending = true;
                }
                double now = _audio.Position;
                if (now >= Out) { EndReached(); continue; }
                double skip = SkipRemoved(now);
                if (skip > now + 0.001)
                {
                    if (skip >= Out - 0.02) { EndReached(); continue; }
                    lock (_seekLock) _seekTarget = skip;
                    continue;
                }
                double wait = _pendingT - now;
                if (wait > 0.002) { _wake.WaitOne(TimeSpan.FromSeconds(Math.Min(wait, 0.05))); continue; }
                if (wait > -_frameDur * 2) Present(); // drop frames that are already too late
                _havePending = false;
            }
            catch (Exception e)
            {
                Log.Error("preview", e);
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>t, or the end of the cut-out range it falls in.</summary>
    double SkipRemoved(double t)
    {
        foreach (var (a, b) in _removed)
            if (t >= a - 0.001 && t < b) t = b;
        return t;
    }

    void EndReached()
    {
        _stillPos = Out;
        _playing = false;
        _audio.Pause(Out);
        Application.Current?.Dispatcher.BeginInvoke(() => Stopped?.Invoke());
    }

    readonly object _showLock = new();
    byte[]? _show;
    bool _showPending;

    /// <summary>Hands the decoded frame to the UI thread without blocking the decoder (latest frame wins).</summary>
    void Present()
    {
        lock (_showLock)
        {
            _show ??= new byte[_buf.Length];
            Buffer.BlockCopy(_buf, 0, _show, 0, _buf.Length);
            if (_showPending) return;
            _showPending = true;
        }
        // Input priority, not Normal: while scrubbing, a steady stream of frames must not starve mouse input.
        Application.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            lock (_showLock)
            {
                Bitmap.WritePixels(new Int32Rect(0, 0, _video.Width, _video.Height), _show!, _video.Width * 4, 0);
                _showPending = false;
            }
        });
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(1000);
        _audio.Dispose();
        _video.Dispose();
    }
}
