using Clipt.Core;
using Clipt.Core.Audio;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Clipt.Recorder.Video;

/// <summary>
/// Hardware H.264 encoder fed with D3D11 NV12 textures from our own device (zero copy).
/// NVENC settings from phase 0: surfaces=4, bf=0 (default settings double the RAM use).
/// </summary>
public sealed unsafe class VideoEncoder : IDisposable
{
    AVBufferRef* _hwDevice;
    AVBufferRef* _hwFrames;
    AVCodecContext* _ctx;
    AVFrame* _frame;
    AVPacket* _pkt;
    Action<IntPtr>? _sink;

    public string Name { get; }
    public AVCodecContext* Context => _ctx;

    public static readonly string[] AutoOrder = { "h264_nvenc", "h264_amf" };

    VideoEncoder(string name) => Name = name;

    /// <summary>Opens the first encoder from the list that works on this GPU.</summary>
    public static VideoEncoder Open(IntPtr d3dDevice, int width, int height, int fps, long bitrate, string preference)
    {
        var order = preference == "auto" ? AutoOrder : new[] { preference }.Concat(AutoOrder.Where(n => n != preference)).ToArray();
        var errors = new List<string>();
        foreach (var name in order)
        {
            var enc = new VideoEncoder(name);
            try
            {
                enc.Init(d3dDevice, width, height, fps, bitrate);
                Log.Info($"video encoder {name} {width}x{height}@{fps} {bitrate / 1e6:F0} Mbps");
                return enc;
            }
            catch (Exception e)
            {
                errors.Add($"{name}: {e.Message}");
                enc.Dispose();
            }
        }
        throw new InvalidOperationException(T("No hardware encoder available (", "Geen hardware-encoder beschikbaar (") + string.Join("; ", errors) + ")");
    }

    void Init(IntPtr d3dDevice, int width, int height, int fps, long bitrate)
    {
        var codec = avcodec_find_encoder_by_name(Name);
        if (codec == null) throw new InvalidOperationException("not in this FFmpeg build");

        _hwDevice = av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        var d3d = (AVD3D11VADeviceContext*)((AVHWDeviceContext*)_hwDevice->data)->hwctx;
        System.Runtime.InteropServices.Marshal.AddRef(d3dDevice); // FFmpeg releases it on uninit
        d3d->device = (ID3D11Device*)d3dDevice;
        Ffmpeg.Check(av_hwdevice_ctx_init(_hwDevice), "hwdevice_ctx_init");

        _hwFrames = av_hwframe_ctx_alloc(_hwDevice);
        var fc = (AVHWFramesContext*)_hwFrames->data;
        fc->format = AVPixelFormat.AV_PIX_FMT_D3D11;
        fc->sw_format = AVPixelFormat.AV_PIX_FMT_NV12;
        fc->width = width;
        fc->height = height;
        fc->initial_pool_size = 0;
        ((AVD3D11VAFramesContext*)fc->hwctx)->BindFlags = 0x20; // D3D11_BIND_RENDER_TARGET
        Ffmpeg.Check(av_hwframe_ctx_init(_hwFrames), "hwframe_ctx_init");

        _ctx = avcodec_alloc_context3(codec);
        _ctx->width = width;
        _ctx->height = height;
        _ctx->time_base = new AVRational { num = 1, den = fps };
        _ctx->framerate = new AVRational { num = fps, den = 1 };
        _ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
        _ctx->hw_frames_ctx = av_buffer_ref(_hwFrames);
        _ctx->bit_rate = bitrate;
        _ctx->rc_max_rate = bitrate * 3 / 2;
        _ctx->rc_buffer_size = (int)Math.Min(int.MaxValue, bitrate * 2);
        _ctx->gop_size = fps; // keyframe every second = segment and trim granularity
        _ctx->max_b_frames = 0;
        _ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        _ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        _ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        if (Name.Contains("nvenc"))
        {
            Opt("preset", "p5"); Opt("tune", "hq"); Opt("rc", "vbr"); Opt("surfaces", "4"); Opt("forced-idr", "1");
        }
        else if (Name.Contains("amf"))
        {
            Opt("usage", "transcoding"); Opt("quality", "balanced"); Opt("rc", "vbr_peak");
        }
        Ffmpeg.Check(avcodec_open2(_ctx, codec, null), "avcodec_open2");
        _frame = av_frame_alloc();
        _pkt = av_packet_alloc();
    }

    void Opt(string k, string v)
    {
        int r = av_opt_set(_ctx->priv_data, k, v, 0);
        if (r < 0) Log.Warn($"{Name}: option {k}={v} rejected ({Ffmpeg.Error(r)})");
    }

    /// <summary>Called with each encoded AVPacket*.</summary>
    public void SetSink(Action<IntPtr> sink) => _sink = sink;

    /// <summary>Gets a pool texture to render the next frame into: (ID3D11Texture2D*, array slice).</summary>
    public (IntPtr texture, int index) BeginFrame()
    {
        av_frame_unref(_frame);
        Ffmpeg.Check(av_hwframe_get_buffer(_hwFrames, _frame, 0), "hwframe_get_buffer");
        return ((IntPtr)_frame->data[0], (int)(nint)_frame->data[1]);
    }

    public void SubmitFrame(long pts)
    {
        _frame->pts = pts;
        Ffmpeg.Check(avcodec_send_frame(_ctx, _frame), "send_frame");
        Drain();
    }

    public void Flush()
    {
        avcodec_send_frame(_ctx, null);
        Drain();
    }

    void Drain()
    {
        while (true)
        {
            int r = avcodec_receive_packet(_ctx, _pkt);
            if (r == AVERROR(EAGAIN) || r == AVERROR_EOF) return;
            Ffmpeg.Check(r, "receive_packet");
            _sink?.Invoke((IntPtr)_pkt);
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
}
