using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Spike;

/// <summary>Hardware H.264 encoder that takes D3D11 NV12 textures (zero-copy) and writes MPEG-TS ring segments.</summary>
public sealed unsafe class HwEncoder : IDisposable
{
    private AVBufferRef* _hwDevice;
    private AVBufferRef* _hwFrames;
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;
    private readonly SegmentRing _ring;

    public long PacketBytes { get; private set; }

    public HwEncoder(IntPtr d3dDevice, int width, int height, int fps, long bitrate, string codecName, SegmentRing ring, string extraOpts = "")
    {
        _ring = ring;

        // Wrap our existing D3D11 device so FFmpeg/NVENC uses the same GPU textures (no copies to CPU).
        _hwDevice = av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        var devCtx = (AVHWDeviceContext*)_hwDevice->data;
        var d3d = (AVD3D11VADeviceContext*)devCtx->hwctx;
        Marshal.AddRef(d3dDevice); // FFmpeg releases it on uninit
        d3d->device = (ID3D11Device*)d3dDevice;
        Check(av_hwdevice_ctx_init(_hwDevice), "av_hwdevice_ctx_init");

        _hwFrames = av_hwframe_ctx_alloc(_hwDevice);
        var fc = (AVHWFramesContext*)_hwFrames->data;
        fc->format = AVPixelFormat.AV_PIX_FMT_D3D11;
        fc->sw_format = AVPixelFormat.AV_PIX_FMT_NV12;
        fc->width = width;
        fc->height = height;
        fc->initial_pool_size = 0; // dynamic pool of single textures
        ((AVD3D11VAFramesContext*)fc->hwctx)->BindFlags = 0x20; // D3D11_BIND_RENDER_TARGET: video processor renders straight into it
        Check(av_hwframe_ctx_init(_hwFrames), "av_hwframe_ctx_init");

        var codec = avcodec_find_encoder_by_name(codecName);
        if (codec == null) throw new InvalidOperationException($"encoder {codecName} not found");
        _ctx = avcodec_alloc_context3(codec);
        _ctx->width = width;
        _ctx->height = height;
        _ctx->time_base = new AVRational { num = 1, den = fps };
        _ctx->framerate = new AVRational { num = fps, den = 1 };
        _ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
        _ctx->hw_frames_ctx = av_buffer_ref(_hwFrames);
        _ctx->bit_rate = bitrate;
        _ctx->rc_max_rate = bitrate * 3 / 2;
        _ctx->rc_buffer_size = (int)(bitrate * 2);
        _ctx->gop_size = fps; // keyframe every second
        _ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        _ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        _ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        if (codecName.Contains("nvenc"))
        {
            av_opt_set(_ctx->priv_data, "preset", "p5", 0);
            av_opt_set(_ctx->priv_data, "tune", "hq", 0);
            av_opt_set(_ctx->priv_data, "rc", "vbr", 0);
        }
        foreach (var kv in extraOpts.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = kv.Split('=');
            if (parts[0] == "bf") _ctx->max_b_frames = int.Parse(parts[1]);
            else Check(av_opt_set(_ctx->priv_data, parts[0], parts[1], 0), "opt " + parts[0]);
        }
        Check(avcodec_open2(_ctx, codec, null), "avcodec_open2");

        _frame = av_frame_alloc();
        _pkt = av_packet_alloc();
        _ring.Configure(_ctx);
    }

    /// <summary>Gets a pool texture to render the next frame into. Returns (ID3D11Texture2D*, array slice).</summary>
    public (IntPtr texture, int index) BeginFrame()
    {
        av_frame_unref(_frame);
        Check(av_hwframe_get_buffer(_hwFrames, _frame, 0), "av_hwframe_get_buffer");
        return ((IntPtr)_frame->data[0], (int)(nint)_frame->data[1]);
    }

    public void SubmitFrame(long pts)
    {
        _frame->pts = pts;
        Check(avcodec_send_frame(_ctx, _frame), "avcodec_send_frame");
        Drain();
    }

    public void Flush()
    {
        avcodec_send_frame(_ctx, null);
        Drain();
        _ring.Close();
    }

    private void Drain()
    {
        while (true)
        {
            int r = avcodec_receive_packet(_ctx, _pkt);
            if (r == AVERROR(EAGAIN) || r == AVERROR_EOF) return;
            Check(r, "avcodec_receive_packet");
            PacketBytes += _pkt->size;
            _ring.Write(_pkt, _ctx->time_base);
            av_packet_unref(_pkt);
        }
    }

    public void Dispose()
    {
        fixed (AVFrame** f = &_frame) av_frame_free(f);
        fixed (AVPacket** p = &_pkt) av_packet_free(p);
        fixed (AVCodecContext** c = &_ctx) avcodec_free_context(c);
        fixed (AVBufferRef** b = &_hwFrames) av_buffer_unref(b);
        fixed (AVBufferRef** b = &_hwDevice) av_buffer_unref(b);
    }

    internal static void Check(int r, string what)
    {
        if (r >= 0) return;
        var buf = stackalloc byte[256];
        av_strerror(r, buf, 256);
        throw new InvalidOperationException($"{what} failed: {Marshal.PtrToStringAnsi((IntPtr)buf)} ({r})");
    }
}

/// <summary>Writes packets into ~N second MPEG-TS files, cut on keyframes, keeping only the newest ones.</summary>
public sealed unsafe class SegmentRing
{
    private readonly string _dir;
    private readonly double _segSeconds;
    private readonly int _keep;
    private AVCodecParameters* _par;
    private AVFormatContext* _oc;
    private long _segStartPts = long.MinValue;
    private int _segIndex;
    public readonly LinkedList<string> Finished = new();
    public int Deleted { get; private set; }

    public SegmentRing(string dir, double segSeconds, int keep)
    {
        _dir = dir; _segSeconds = segSeconds; _keep = keep;
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir, "seg_*.ts")) File.Delete(f);
    }

    public void Configure(AVCodecContext* ctx)
    {
        _par = avcodec_parameters_alloc();
        HwEncoder.Check(avcodec_parameters_from_context(_par, ctx), "parameters_from_context");
    }

    public void Write(AVPacket* pkt, AVRational tb)
    {
        bool key = (pkt->flags & AV_PKT_FLAG_KEY) != 0;
        double since = _segStartPts == long.MinValue ? double.MaxValue : (pkt->pts - _segStartPts) * av_q2d(tb);
        if (key && since >= _segSeconds) Open(pkt->pts);
        if (_oc == null) return; // waiting for first keyframe
        var st = _oc->streams[0];
        av_packet_rescale_ts(pkt, tb, st->time_base);
        pkt->stream_index = 0;
        HwEncoder.Check(av_write_frame(_oc, pkt), "av_write_frame");
    }

    private void Open(long pts)
    {
        Close();
        string path = Path.Combine(_dir, $"seg_{_segIndex++:D6}.ts");
        AVFormatContext* oc;
        HwEncoder.Check(avformat_alloc_output_context2(&oc, null, "mpegts", path), "alloc_output");
        var st = avformat_new_stream(oc, null);
        avcodec_parameters_copy(st->codecpar, _par);
        HwEncoder.Check(avio_open(&oc->pb, path, AVIO_FLAG_WRITE), "avio_open");
        HwEncoder.Check(avformat_write_header(oc, null), "write_header");
        _oc = oc;
        _segStartPts = pts;
    }

    public void Close()
    {
        if (_oc == null) return;
        av_write_trailer(_oc);
        string path = Marshal.PtrToStringUTF8((IntPtr)_oc->url)!;
        avio_closep(&_oc->pb);
        avformat_free_context(_oc);
        _oc = null;
        Finished.AddLast(path);
        while (Finished.Count > _keep)
        {
            File.Delete(Finished.First!.Value);
            Finished.RemoveFirst();
            Deleted++;
        }
    }
}
