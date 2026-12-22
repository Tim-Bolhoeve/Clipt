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
    sealed record AudioPart(long Start, long In, long Length, short[] Samples);
    sealed record Plan(List<VideoSegment> Video, List<AudioPart> Audio, double Length);

    sealed class Slot : IDisposable
    {
        public required string Path;
        public required VideoDecoder Decoder;
        public required byte[] Buffer;
        public double Time = double.NaN;
        public void Dispose() => Decoder.Dispose();
    }

    readonly AudioOut _audio;
    readonly Thread _thread;
    readonly AutoResetEvent _wake = new(false);
    readonly object _seekLock = new(), _showLock = new();
    volatile Plan _plan = new(new(), new(), 0);
    volatile bool _stop, _playing;
    double _seekTarget = -1, _still;
    Slot? _cur, _spare;
    Task? _ahead;
    VideoSegment? _aheadFor;
    bool _black;
    byte[] _out;
    bool _showPending;
    /// <summary>Dev checks: no sound.</summary>
    public bool Silent;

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
        foreach (var i in p.HeardItems())
            if (pool.Get(i.Path).Audio is { } a)
                audio.Add(new AudioPart(Frame(i.Start), Frame(i.In), Frame(i.Length), a.Samples));
        _plan = new Plan(p.VideoSegments(i => pool.Get(i.Path) is { Missing: false, Info: not null }), audio, p.Length);
        if (!_playing) Seek(_still);
    }

    static long Frame(double t) => (long)Math.Round(t * DecodedTrack.Rate);

    int Mix(long frame, Span<float> dst)
    {
        dst.Clear();
        int n = dst.Length / 2;
        if (Silent) return n;
        foreach (var p in _plan.Audio)
        {
            long from = Math.Max(0, p.Start - frame), to = Math.Min(n, p.Start + p.Length - frame);
            for (long i = from; i < to; i++)
            {
                long s = (frame + i - p.Start + p.In) * 2;
                if (s + 1 >= p.Samples.Length) break;
                dst[(int)i * 2] += p.Samples[s] / 32768f;
                dst[(int)i * 2 + 1] += p.Samples[s + 1] / 32768f;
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
        double src = seg.In + t - seg.Start;
        var slot = Open(seg.Path, src);
        if (double.IsNaN(slot.Time) || Math.Abs(slot.Time - src) > 0.001)
            slot.Time = slot.Decoder.DecodeAt(src, slot.Buffer, 1 / 60.0) ?? src;
        Present(slot);
    }

    /// <summary>One step while playing: decode/show the next picture, or wait until it is due.</summary>
    void Tick(double now)
    {
        var plan = _plan;
        var seg = At(plan, now);
        var next = plan.Video.FirstOrDefault(s => s.Start > now);
        if (next != null && next.Start - now < 1.5 && _aheadFor != next) OpenAhead(next);
        if (seg == null) { Black(); _wake.WaitOne(8); return; }

        double src = seg.In + now - seg.Start;
        var slot = _cur;
        if (slot == null || slot.Path != seg.Path || double.IsNaN(slot.Time) || src < slot.Time - 0.1 || src > slot.Time + 0.5)
        {
            slot = Open(seg.Path, src);
            if (double.IsNaN(slot.Time) || src < slot.Time - 0.1 || src > slot.Time + 0.5)
                slot.Time = slot.Decoder.DecodeAt(src, slot.Buffer, 1 / 60.0) ?? src;
            Present(slot);
            return;
        }
        if (_black) Present(slot);
        if (src < slot.Time + 0.004) { _wake.WaitOne(3); return; }
        var t = slot.Decoder.Next(slot.Buffer);
        if (t == null) { _wake.WaitOne(8); return; } // source ends a frame early: keep the last picture
        slot.Time = t.Value;
        if (src - t.Value < 0.05) Present(slot); // else: behind, skip to catch up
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

    void Present(Slot s)
    {
        _black = false;
        int w = s.Decoder.Width, h = s.Decoder.Height, x = (Width - w) / 2, y = (Height - h) / 2;
        lock (_showLock)
        {
            if (w != Width || h != Height) Array.Clear(_out);
            for (int r = 0; r < h; r++) Buffer.BlockCopy(s.Buffer, r * w * 4, _out, ((y + r) * Width + x) * 4, w * 4);
        }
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
