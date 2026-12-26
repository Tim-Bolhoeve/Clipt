using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clipt.Core;

namespace Clipt.Media;

/// <summary>
/// Preview of a project: same idea as <see cref="ClipPlayer"/> (audio clock is master, picture on a background thread),
/// but across several files. At most two decoders are open: the current one and the next (opened ahead, so a cut doesn't hitch).
/// </summary>
public sealed class ProjectPlayer : IDisposable
{
    sealed record AudioPart(long Start, double In, long Length, short[] Samples, double Speed, float Volume, double FadeIn, double FadeOut, double CrossIn, double Tail);
    /// <summary>Canvas: the shape of the exported video, fitted into the preview.</summary>
    sealed record Plan(List<VideoSegment> Video, List<AudioPart> Audio, double Length, (int W, int H) Canvas, Dictionary<int, Effects.Prepared> Fx);

    sealed class Slot : IDisposable
    {
        public required string Path;
        public required VideoDecoder Decoder;
        public required byte[] Buffer;
        public double Time = double.NaN;
        /// <summary>The decoder is past what is in the buffer (pictures that were skipped).</summary>
        public bool Stale;
        public void Dispose() => Decoder.Dispose();
    }

    readonly AudioOut _audio;
    readonly Thread _thread;
    readonly AutoResetEvent _wake = new(false);
    readonly object _seekLock = new(), _showLock = new();
    volatile Plan _plan = new(new(), new(), 0, (Width, Height), new());
    volatile bool _stop, _playing;
    double _seekTarget = -1, _still;
    Slot? _cur, _spare;
    Task? _ahead;
    VideoSegment? _aheadFor;
    bool _black;
    double _shownAt;
    /// <summary>Overlays that were already drawn (UI thread only).</summary>
    Dictionary<string, byte[]> _overlays = new();
    byte[] _out;
    /// <summary>The other picture during a crossfade.</summary>
    byte[]? _from;
    bool _showPending;
    /// <summary>Dev checks: no sound.</summary>
    public bool Silent;
    /// <summary>Dev checks: pictures made so far, and the slowest one (ms).</summary>
    internal int Pictures;
    internal double SlowestPicture;

    public const int Width = 1280, Height = 720;
    public WriteableBitmap Bitmap { get; } = new(Width, Height, 96, 96, PixelFormats.Bgr32, null);
    public bool Playing => _playing;
    public double Length => _plan.Length;
    public double Position => _playing ? Math.Min(_audio.Position, _plan.Length) : _still;
    public event Action? Stopped;

    public ProjectPlayer()
    {
        _out = new byte[Width * Height * 4];
        _audio = new AudioOut(Mix);
        _thread = new Thread(Run) { IsBackground = true, Name = "project-preview" };
        _thread.Start();
    }

    /// <summary>Takes over the current state of the project (UI thread). Sources that aren't loaded yet are silent/black.</summary>
    public void Update(Project p, MediaPool pool)
    {
        var audio = new List<AudioPart>();
        foreach (var (i, crossIn, tail) in p.HeardItems())
            if (pool.Get(i.Path).Audio is { } a)
                audio.Add(new AudioPart(Frame(i.Start), i.In * DecodedTrack.Rate, Frame(i.Length), a.Samples, i.Speed, (float)i.Volume, i.Fades.In * DecodedTrack.Rate, i.Fades.Out * DecodedTrack.Rate, crossIn * DecodedTrack.Rate, tail * DecodedTrack.Rate));
        var video = p.VideoSegments(i => pool.Get(i.Path) is { Missing: false, Info: not null });
        var canvas = (W: Width, H: Height);
        if (video.Count > 0)
        {
            var (w, h, _, _) = ProjectExporter.Format(p.Kind(false).SelectMany(t => t.Items).Select(i => pool.Get(i.Path).Info).OfType<ClipInfo>().ToList());
            double s = Math.Min((double)Width / w, (double)Height / h);
            canvas = ((int)Math.Round(w * s / 2) * 2, (int)Math.Round(h * s / 2) * 2);
        }
        var fx = new Dictionary<int, Effects.Prepared>();
        var used = new Dictionary<string, byte[]>();
        foreach (var item in video.SelectMany(s => new[] { s.Item, s.From }).OfType<ProjectItem>())
        {
            string key = Effects.OverlayKey(item, canvas.W, canvas.H);
            byte[]? overlay = null;
            if (key.Length > 0 && !used.TryGetValue(key, out overlay))
            {
                if (!_overlays.TryGetValue(key, out overlay))
                {
                    overlay = new byte[canvas.W * canvas.H * 4];
                    Effects.Overlay(item, canvas.W, canvas.H).CopyPixels(overlay, canvas.W * 4, 0);
                }
                used[key] = overlay;
            }
            fx[item.Id] = new(Effects.Colors(item), overlay);
        }
        _overlays = used;
        _plan = new Plan(video, audio, p.Length, canvas, fx);
        if (!_playing) Seek(_still);
    }

    static long Frame(double t) => (long)Math.Round(t * DecodedTrack.Rate);

    internal int Mix(long frame, Span<float> dst)
    {
        dst.Clear();
        int n = dst.Length / 2;
        if (Silent) return n;
        foreach (var p in _plan.Audio)
        {
            long from = Math.Max(0, p.Start - frame), to = Math.Min(n, p.Start + p.Length + (long)p.Tail - frame);
            for (long i = from; i < to; i++)
            {
                long at = frame + i - p.Start;
                double src = p.In + at * p.Speed;
                long s = (long)src * 2;
                if (s + 3 >= p.Samples.Length) break;
                float f = (float)(src - (long)src), g = p.Volume / 32768f;
                if (at < p.FadeIn) g *= (float)(at / p.FadeIn);
                if (p.FadeOut > 0 && p.Length - at < p.FadeOut) g *= (float)Math.Max(0, (p.Length - at) / p.FadeOut);
                if (at < p.CrossIn) g *= (float)Math.Sin(at / p.CrossIn * Math.PI / 2);
                if (at > p.Length) g *= (float)Math.Sin((p.Length + p.Tail - at) / p.Tail * Math.PI / 2);
                dst[(int)i * 2] += (p.Samples[s] * (1 - f) + p.Samples[s + 2] * f) * g;
                dst[(int)i * 2 + 1] += (p.Samples[s + 1] * (1 - f) + p.Samples[s + 3] * f) * g;
            }
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = Math.Clamp(dst[i], -1f, 1f);
        return n;
    }

    public void Play()
    {
        if (_plan.Length <= 0) return;
        double from = _still >= _plan.Length - 0.05 ? 0 : _still;
        lock (_seekLock) _seekTarget = from;
        _still = from;
        _audio.Pause(from);
        _playing = true;
        _wake.Set();
    }

    public void Pause()
    {
        if (!_playing) return;
        _still = Position;
        _playing = false;
        _audio.Pause(_still);
        _wake.Set();
    }

    public void Seek(double t)
    {
        t = Math.Max(0, t);
        _still = t;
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
                    ShowAt(seek);
                    if (_playing)
                    {
                        _audio.Play(seek);
                        if (!_playing) _audio.Pause(_still); // paused in the meantime
                    }
                    continue;
                }
                if (!_playing) { _wake.WaitOne(200); continue; }
                double now = _audio.Position;
                if (now >= _plan.Length)
                {
                    _still = _plan.Length;
                    _playing = false;
                    _audio.Pause(_still);
                    Application.Current?.Dispatcher.BeginInvoke(() => Stopped?.Invoke());
                    continue;
                }
                Tick(now);
            }
            catch (Exception e)
            {
                Log.Error("project preview", e);
                Thread.Sleep(200);
            }
        }
        WaitAhead();
        _cur?.Dispose(); _spare?.Dispose();
    }

    static VideoSegment? At(Plan p, double t) => p.Video.FirstOrDefault(s => t >= s.Start && t < s.End);

    void ShowAt(double t)
    {
        var seg = At(_plan, t);
        if (seg == null) { Black(); return; }
        double src = seg.SourceAt(t);
        var slot = Open(seg.Path, src);
        if (double.IsNaN(slot.Time) || slot.Stale || Math.Abs(slot.Time - src) > 0.001)
            slot.Time = slot.Decoder.DecodeAt(src, slot.Buffer, 1 / 60.0) ?? src;
        Present(slot, seg, t);
    }

    /// <summary>One step while playing: decode/show the next picture, or wait until it is due.</summary>
    void Tick(double now)
    {
        var plan = _plan;
        var seg = At(plan, now);
        var next = plan.Video.FirstOrDefault(s => s.Start > now && s.Item.Id != seg?.Item.Id);
        // During a crossfade the spare decoder is in use for the piece before.
        if (seg?.From == null && next != null && next.Start - now < 1.5 && _aheadFor != next) OpenAhead(next);
        if (seg == null) { Black(); _wake.WaitOne(8); return; }

        double src = seg.SourceAt(now), late = 0.5 * Math.Max(1, seg.Item.Speed);
        var slot = _cur;
        if (slot == null || slot.Path != seg.Path || double.IsNaN(slot.Time) || src < slot.Time - 0.1 || src > slot.Time + late)
        {
            slot = Open(seg.Path, src);
            if (double.IsNaN(slot.Time) || src < slot.Time - 0.1 || src > slot.Time + late)
                slot.Time = slot.Decoder.DecodeAt(src, slot.Buffer, 1 / 60.0) ?? src;
            Present(slot, seg, now);
            return;
        }
        // A fade goes on between two pictures of a slow or 30 fps source.
        bool fading = (seg.From != null || seg.Item.FadeAt(now - seg.Item.Start) < 1) && Math.Abs(now - _shownAt) > 0.015;
        if (_black || fading && !slot.Stale && src < slot.Time + 0.004) Present(slot, seg, now);
        if (src < slot.Time + 0.004) { _wake.WaitOne(3); return; }
        // Faster than normal: no more than about 60 pictures per second of the ones that pass by.
        double from = src - 0.05;
        if (seg.Item.Speed > 1 && now >= _shownAt) from = Math.Max(from, Math.Min(src, seg.SourceAt(_shownAt + 0.014)));
        var t = slot.Decoder.Next(slot.Buffer, from);
        if (t == null) { _wake.WaitOne(8); return; } // source ends a frame early: keep the last picture
        slot.Time = t.Value;
        if (t.Value >= from) Present(slot, seg, now); else slot.Stale = true; // else: behind, skip to catch up
    }

    /// <summary>Makes the decoder for a file current; the spare one is used when it is (nearly) at the right spot.</summary>
    Slot Open(string path, double src)
    {
        WaitAhead();
        bool spareReady = _spare?.Path == path && Math.Abs(_spare.Time - src) < 0.5;
        if (_cur?.Path == path && !spareReady) return _cur;
        if (_spare?.Path == path) { (_cur, _spare) = (_spare, _cur); return _cur!; }
        _spare?.Dispose();
        _spare = _cur;
        _cur = null;
        return _cur = NewSlot(path);
    }

    /// <summary>The spare decoder with the picture of the piece before, during a crossfade. It played until just now, so it only has to go on.</summary>
    Slot From(VideoSegment seg, double now)
    {
        WaitAhead();
        string path = seg.From!.Path;
        double src = seg.FromAt(now);
        if (_spare?.Path != path) { _spare?.Dispose(); _spare = null; _spare = NewSlot(path); }
        var s = _spare;
        if (double.IsNaN(s.Time) || src < s.Time - 0.02 || src > s.Time + 0.5 * Math.Max(1, seg.From.Speed))
            s.Time = s.Decoder.DecodeAt(src, s.Buffer, 1 / 60.0) ?? src;
        else
            while (s.Time < src - 0.012 && s.Decoder.Next(s.Buffer) is double t) s.Time = t;
        s.Stale = false;
        return s;
    }

    static Slot NewSlot(string path)
    {
        var d = new VideoDecoder(path, Width, Height);
        return new Slot { Path = path, Decoder = d, Buffer = new byte[d.Width * d.Height * 4] };
    }

    /// <summary>Opens the next segment in the spare slot, on another thread, so the switch itself is instant.</summary>
    void OpenAhead(VideoSegment next)
    {
        if (_ahead is { IsCompleted: false }) return;
        _aheadFor = next;
        _ahead = Task.Run(() =>
        {
            try
            {
                if (_spare?.Path != next.Path) { _spare?.Dispose(); _spare = null; _spare = NewSlot(next.Path); }
                _spare.Time = _spare.Decoder.DecodeAt(next.In, _spare.Buffer, 1 / 60.0) ?? double.NaN;
            }
            catch (Exception e) { Log.Warn($"open ahead: {e.Message}"); }
        });
    }

    void WaitAhead() { _ahead?.Wait(); _ahead = null; _aheadFor = null; }

    void Black()
    {
        if (_black) return;
        _black = true;
        lock (_showLock) Array.Clear(_out);
        Show();
    }

    static readonly Effects.Prepared NoFx = new(null, null);

    void Present(Slot s, VideoSegment seg, double now)
    {
        _black = false;
        s.Stale = false;
        _shownAt = now;
        var plan = _plan;
        var fx = plan.Fx.GetValueOrDefault(seg.Item.Id) ?? NoFx;
        if (fx.Overlay != null && fx.Overlay.Length != plan.Canvas.W * plan.Canvas.H * 4) fx = NoFx;
        var other = seg.From != null ? From(seg, now) : null;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (other != null)
        {
            var fromFx = plan.Fx.GetValueOrDefault(seg.From!.Id) ?? NoFx;
            if (fromFx.Overlay != null && fromFx.Overlay.Length != plan.Canvas.W * plan.Canvas.H * 4) fromFx = NoFx;
            _from ??= new byte[_out.Length];
            Effects.Compose(other.Buffer, other.Decoder.Width, other.Decoder.Height, _from, Width, Height, plan.Canvas.W, plan.Canvas.H, seg.From, fromFx, seg.From.FadeAt(now - seg.From.Start));
        }
        lock (_showLock)
        {
            Effects.Compose(s.Buffer, s.Decoder.Width, s.Decoder.Height, _out, Width, Height, plan.Canvas.W, plan.Canvas.H, seg.Item, fx, seg.Item.FadeAt(now - seg.Item.Start));
            if (other != null) Effects.Blend(_from!, _out, seg.Mix(now));
        }
        Pictures++;
        SlowestPicture = Math.Max(SlowestPicture, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        Show();
    }

    void Show()
    {
        lock (_showLock) { if (_showPending) return; _showPending = true; }
        // Input priority: a stream of frames must not starve the mouse while scrubbing.
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            lock (_showLock)
            {
                Bitmap.WritePixels(new Int32Rect(0, 0, Width, Height), _out, Width * 4, 0);
                _showPending = false;
            }
        });
    }

    public void Dispose()
    {
        _stop = true;
        _playing = false;
        _wake.Set();
        _thread.Join(2000);
        _audio.Dispose();
    }
}
