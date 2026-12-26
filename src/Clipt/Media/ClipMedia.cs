using System.Runtime.InteropServices;
using Clipt.Core;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Clipt.Media;

public sealed record AudioTrackInfo(int Index, string Title);

/// <summary>Basic facts about a clip file (read with libavformat, no decoding).</summary>
public sealed record ClipInfo(string Path, double Duration, int Width, int Height, double Fps, long VideoBitrate, IReadOnlyList<AudioTrackInfo> Audio)
{
    /// <summary>Clipt clips: track 0 = Mix, 1.. = separate sources. Other files: every track is a source.</summary>
    public IReadOnlyList<AudioTrackInfo> Sources => Audio.Count > 1 && Audio[0].Title == "Mix" ? Audio.Skip(1).ToList() : Audio;

    public static unsafe ClipInfo Probe(string path)
    {
        AVFormatContext* fc = null;
        Ffmpeg.Check(avformat_open_input(&fc, path, null, null), "open " + System.IO.Path.GetFileName(path));
        try
        {
            Ffmpeg.Check(avformat_find_stream_info(fc, null), "stream info");
            double dur = fc->duration > 0 ? fc->duration / (double)AV_TIME_BASE : 0;
            int w = 0, h = 0; double fps = 0; long vbr = 0;
            var audio = new List<AudioTrackInfo>();
            int aIndex = 0;
            for (int i = 0; i < fc->nb_streams; i++)
            {
                var st = fc->streams[i];
                var par = st->codecpar;
                if (par->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && w == 0 && (st->disposition & AV_DISPOSITION_ATTACHED_PIC) == 0) // not the cover of a song
                {
                    w = par->width; h = par->height;
                    fps = st->avg_frame_rate.den > 0 ? av_q2d(st->avg_frame_rate) : 60;
                    vbr = par->bit_rate;
                }
                else if (par->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    string title = Tag(st->metadata, "title") ?? Tag(st->metadata, "handler_name") ?? "";
                    if (title is "" or "SoundHandler" or "Sound Media Handler") title = T($"Track {aIndex + 1}", $"Spoor {aIndex + 1}");
                    // Older clips name the mic track in Dutch; show it in the UI language.
                    if (title is "Microfoon" or "Microphone") title = T("Microphone", "Microfoon");
                    audio.Add(new AudioTrackInfo(aIndex++, title));
                }
            }
            if (vbr <= 0 && dur > 0) vbr = (long)(new FileInfo(path).Length * 8 / dur * 0.9);
            return new ClipInfo(path, dur, w, h, fps, vbr, audio);
        }
        finally { avformat_close_input(&fc); }
    }

    static unsafe string? Tag(AVDictionary* d, string key)
    {
        var e = av_dict_get(d, key, null, 0);
        return e == null ? null : Marshal.PtrToStringUTF8((IntPtr)e->value);
    }
}

/// <summary>One audio track decoded to 48 kHz stereo int16 in memory (≈11.5 MB per minute), plus a peak summary for drawing.</summary>
public sealed class DecodedTrack
{
    public const int Rate = 48000;
    public required string Title { get; init; }
    public required short[] Samples { get; init; } // interleaved L R
    public int Frames => Samples.Length / 2;
    /// <summary>Peak (0..1) per 10 ms block.</summary>
    public required float[] Peaks { get; init; }

    public static unsafe List<DecodedTrack> DecodeAll(ClipInfo info, IReadOnlyList<AudioTrackInfo> tracks, CancellationToken ct)
    {
        var result = new List<DecodedTrack>();
        foreach (var t in tracks) result.Add(Decode(info.Path, t, info.Duration, ct));
        return result;
    }

    static unsafe DecodedTrack Decode(string path, AudioTrackInfo track, double duration, CancellationToken ct)
    {
        AVFormatContext* fc = null;
        Ffmpeg.Check(avformat_open_input(&fc, path, null, null), "open");
        AVCodecContext* dec = null;
        SwrContext* swr = null;
        AVPacket* pkt = av_packet_alloc();
        AVFrame* frame = av_frame_alloc();
        var buf = new List<short>((int)(duration * Rate * 2) + Rate);
        try
        {
            Ffmpeg.Check(avformat_find_stream_info(fc, null), "stream info");
            int streamIndex = av_find_best_stream(fc, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            int n = -1;
            for (int i = 0; i < fc->nb_streams; i++)
                if (fc->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && ++n == track.Index) { streamIndex = i; break; }
            for (int i = 0; i < fc->nb_streams; i++) fc->streams[i]->discard = i == streamIndex ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_ALL;

            var st = fc->streams[streamIndex];
            var codec = avcodec_find_decoder(st->codecpar->codec_id);
            dec = avcodec_alloc_context3(codec);
            avcodec_parameters_to_context(dec, st->codecpar);
            Ffmpeg.Check(avcodec_open2(dec, codec, null), "audio decoder");

            AVChannelLayout stereo;
            av_channel_layout_default(&stereo, 2);
            Ffmpeg.Check(swr_alloc_set_opts2(&swr, &stereo, AVSampleFormat.AV_SAMPLE_FMT_S16, Rate,
                &dec->ch_layout, dec->sample_fmt, dec->sample_rate, 0, null), "swr");
            Ffmpeg.Check(swr_init(swr), "swr init");

            // Leading silence so sample 0 = clip time 0 (audio may start a bit before/after the video).
            double startOffset = st->start_time != AV_NOPTS_VALUE ? st->start_time * av_q2d(st->time_base) : 0;
            double fileStart = fc->start_time != AV_NOPTS_VALUE ? fc->start_time / (double)AV_TIME_BASE : 0;
            int lead = (int)Math.Round((startOffset - fileStart) * Rate);
            for (int i = 0; i < Math.Max(0, lead) * 2; i++) buf.Add(0);

            var outBuf = new short[8192 * 2];
            while (av_read_frame(fc, pkt) >= 0)
            {
                ct.ThrowIfCancellationRequested();
                if (pkt->stream_index == streamIndex && avcodec_send_packet(dec, pkt) >= 0)
                    while (avcodec_receive_frame(dec, frame) >= 0)
                    {
                        fixed (short* o = outBuf)
                        {
                            byte* op = (byte*)o;
                            int got = swr_convert(swr, &op, 8192, frame->extended_data, frame->nb_samples);
                            for (int i = 0; i < got * 2; i++) buf.Add(o[i]);
                        }
                    }
                av_packet_unref(pkt);
            }
        }
        finally
        {
            av_frame_free(&frame);
            av_packet_free(&pkt);
            swr_free(&swr);
            avcodec_free_context(&dec);
            avformat_close_input(&fc);
        }

        var samples = buf.ToArray();
        int block = Rate / 100;
        var peaks = new float[samples.Length / 2 / block + 1];
        for (int b = 0; b < peaks.Length; b++)
        {
            int max = 0;
            for (int i = b * block * 2, e = Math.Min(samples.Length, (b + 1) * block * 2); i < e; i++) max = Math.Max(max, Math.Abs((int)samples[i]));
            peaks[b] = max / 32768f;
        }
        return new DecodedTrack { Title = track.Title, Samples = samples, Peaks = peaks };
    }
}
