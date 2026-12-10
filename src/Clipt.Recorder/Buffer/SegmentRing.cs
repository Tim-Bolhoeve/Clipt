using Clipt.Core;
using Clipt.Core.Audio;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Clipt.Recorder.Buffer;

public sealed record Segment(string Path, double Start, double End);

/// <summary>
/// One continuous MPEG-TS stream (video + audio tracks) whose bytes are written to a new file at every video
/// keyframe (~1 s). Because it is one muxer, the files can simply be byte-concatenated into a clip.
/// Old files are deleted once they fall outside the keep window.
/// </summary>
public sealed unsafe class SegmentRing : IDisposable
{
    readonly object _lock = new();
    readonly string _dir;
    readonly double _keepSeconds;
    readonly List<IntPtr> _params = new(); // AVCodecParameters*
    readonly List<AVRational> _timeBases = new();
    readonly List<Segment> _done = new();
    readonly avio_alloc_context_write_packet _writeCb;

    AVFormatContext* _oc;
    FileStream? _file;
    string? _filePath;
    double _fileStart;
    int _fileIndex;
    bool _failed;

    public SegmentRing(string dir, double keepSeconds)
    {
        _dir = dir;
        _keepSeconds = keepSeconds;
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir, "seg_*.ts")) TryDelete(f);
        _writeCb = WritePacket;
    }

    /// <summary>Registers an encoder's stream. Video must be added first (stream 0).</summary>
    public int AddStream(AVCodecContext* ctx)
    {
        var p = avcodec_parameters_alloc();
        Ffmpeg.Check(avcodec_parameters_from_context(p, ctx), "parameters_from_context");
        _params.Add((IntPtr)p);
        _timeBases.Add(ctx->time_base);
        return _params.Count - 1;
    }

    public double LastEnd { get { lock (_lock) return _done.Count > 0 ? _done[^1].End : double.NegativeInfinity; } }

    /// <summary>Finished segments overlapping [from, to].</summary>
    public List<Segment> Segments(double from, double to)
    {
        lock (_lock) return _done.Where(s => s.End > from && s.Start < to).ToList();
    }

    public void WriteVideo(AVPacket* pkt)
    {
        lock (_lock)
        {
            if (_failed) return;
            bool key = (pkt->flags & AV_PKT_FLAG_KEY) != 0;
            if (key)
            {
                double t = pkt->pts * av_q2d(_timeBases[0]);
                if (_oc == null) Open(t);
                else Rotate(t);
            }
            if (_oc == null) return; // wait for the first keyframe
            Write(0, pkt);
        }
    }

    public void WriteAudio(int stream, AVPacket* pkt)
    {
        lock (_lock)
        {
            if (_failed || _oc == null) return;
            Write(stream, pkt);
        }
    }

    void Write(int stream, AVPacket* pkt)
    {
        var st = _oc->streams[stream];
        av_packet_rescale_ts(pkt, _timeBases[stream], st->time_base);
        pkt->stream_index = stream;
        int r = av_write_frame(_oc, pkt);
        if (r < 0) Log.Warn($"ring write stream {stream}: {Ffmpeg.Error(r)}");
    }

    void Open(double t)
    {
        try
        {
            AVFormatContext* oc;
            Ffmpeg.Check(avformat_alloc_output_context2(&oc, null, "mpegts", null), "alloc mpegts");
            const int bufSize = 64 * 1024;
            var buf = (byte*)av_malloc(bufSize);
            oc->pb = avio_alloc_context(buf, bufSize, 1, null, null, (avio_alloc_context_write_packet_func)_writeCb, null);
            oc->flags |= AVFMT_FLAG_CUSTOM_IO;
            foreach (var p in _params)
            {
                var st = avformat_new_stream(oc, null);
                Ffmpeg.Check(avcodec_parameters_copy(st->codecpar, (AVCodecParameters*)p), "parameters_copy");
            }
            NewFile(t);
            Ffmpeg.Check(avformat_write_header(oc, null), "ts write_header");
            _oc = oc;
            Log.Info($"ring started: {_params.Count} streams, keep {_keepSeconds:F0} s in {_dir}");
        }
        catch (Exception e)
        {
            _failed = true;
            Log.Error("ring open failed", e);
        }
    }

    void Rotate(double t)
    {
        avio_flush(_oc->pb);
        FinishFile(t);
        NewFile(t);
        // Repeat PAT/PMT at the start of every file so a clip can start at any segment.
        av_opt_set(_oc->priv_data, "mpegts_flags", "resend_headers", 0);
        Prune(t);
    }

    void NewFile(double t)
    {
        _filePath = Path.Combine(_dir, $"seg_{_fileIndex++:D7}.ts");
        _file = new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        _fileStart = t;
    }

    void FinishFile(double end)
    {
        if (_file == null) return;
        _file.Dispose();
        _done.Add(new Segment(_filePath!, _fileStart, end));
        _file = null;
    }

    void Prune(double now)
    {
        while (_done.Count > 0 && _done[0].End < now - _keepSeconds)
        {
            TryDelete(_done[0].Path);
            _done.RemoveAt(0);
        }
    }

    int WritePacket(void* opaque, byte* buf, int size)
    {
        try { _file?.Write(new ReadOnlySpan<byte>(buf, size)); return size; }
        catch (Exception e) { Log.Error("segment write failed", e); return -5; /* AVERROR(EIO) */ }
    }

    static void TryDelete(string f) { try { File.Delete(f); } catch { } }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_oc != null)
            {
                av_write_trailer(_oc);
                avio_flush(_oc->pb);
                FinishFile(_fileStart);
                av_freep(&_oc->pb->buffer);
                avio_context_free(&_oc->pb);
                avformat_free_context(_oc);
                _oc = null;
            }
            foreach (var p in _params) { var pp = (AVCodecParameters*)p; avcodec_parameters_free(&pp); }
            _params.Clear();
        }
    }
}
