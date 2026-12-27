using System.Diagnostics;
using System.Runtime.InteropServices;
using Clipt.Core;
using Vortice.Direct3D11;

namespace Clipt.Recorder.Video;

/// <summary>
/// The block with fps and/or hardware statistics in a corner of the clip. Exists only while one of the two is switched
/// on: no object = no counting, no measuring, no drawing. Measuring and writing the text happen once a second on a
/// timer thread; the video thread only counts and draws the finished picture.
/// </summary>
public sealed class StatsOverlay : IDisposable
{
    readonly bool _fps, _hardware;
    readonly string _corner;
    readonly ID3D11Device _device;
    readonly Timer _timer;
    readonly object _measure = new(), _count = new();
    HardwareStats? _stats;
    bool _measuring;           // under _measure
    bool _started;
    volatile bool _disposed, _failed;
    float _unit;               // pixels on the desktop image that become one line at 1080p; see SetScale
    long _frames, _last, _from; // since the previous measurement: frames, time of the newest and of the one before the first

    sealed record Drawing(byte[] Px, int W, int H);
    Drawing? _next;
    ID3D11ShaderResourceView? _picture;
    int _w, _h;

    public StatsOverlay(ID3D11Device device, Settings s)
    {
        _device = device;
        (_fps, _hardware, _corner) = (s.ShowFps, s.ShowHardware, s.StatsCorner);
        _timer = new Timer(_ => Measure());
        _timer.Change(0, 1000); // only now: the first measurement may use _timer itself
    }

    public static bool Wanted(Settings s) => s.ShowFps || s.ShowHardware;
    public bool Differs(Settings s) => (_fps, _hardware, _corner) != (s.ShowFps, s.ShowHardware, s.StatsCorner);

    /// <summary>How many pixels of the desktop image go into one pixel of a 1080 lines high clip: the block is equally big in every clip.</summary>
    public void SetScale(float unit) => Volatile.Write(ref _unit, unit);

    /// <summary>A new desktop image: how many frames were shown since the previous one, and when (performance counter).</summary>
    public void Count(uint frames, long time)
    {
        if (!_fps) return;
        lock (_count)
        {
            if (_last == 0) _from = time; // counting starts here
            else _frames += frames;
            _last = time;
        }
    }

    int TakeFps()
    {
        lock (_count)
        {
            // Measured between two shown frames, so a timer that is a little late does not matter.
            double sec = (_last - _from) / (double)Stopwatch.Frequency;
            int fps = _frames == 0 || sec <= 0 ? 0 : (int)Math.Round(_frames / sec);
            (_frames, _from) = (0, _last);
            return fps;
        }
    }

    void Measure()
    {
        lock (_measure)
        {
            if (_disposed || _failed || _measuring) return;
            _measuring = true;
        }
        try
        {
            float unit = Volatile.Read(ref _unit);
            if (unit <= 0) { _timer.Change(50, 1000); return; } // video is still starting
            if (!_started)
            {
                // The first second is only a starting point: load and fps are always about the time between two measurements.
                if (_hardware) _stats = new HardwareStats();
                TakeFps();
                _started = true;
                return;
            }
            var rows = new List<string[]>();
            if (_fps) rows.Add(new[] { "FPS", $"{TakeFps()}", "" });
            if (_hardware)
            {
                var r = _stats!.Read();
                string dec = T(".", ",");
                if (r.Cpu is int cpu) rows.Add(new[] { "CPU", $"{cpu}%", "" });
                if (r.Gpu != null || r.GpuTemp != null) rows.Add(new[] { "GPU", r.Gpu is int gpu ? $"{gpu}%" : "", r.GpuTemp is int t ? $"{t}°C" : "" });
                if (r.Ram is int ram)
                {
                    string total = $"{r.RamTotalGB:0.0}";
                    rows.Add(new[] { "RAM", $"{ram}%", $"{r.RamUsedGB:0.0}/{total} GB".PadLeft(total.Length * 2 + 4).Replace(".", dec) });
                }
            }
            if (rows.Count == 0) return;
            var (px, w, h) = StatsPicture.Draw(rows, (int)Math.Round(20 * unit));
            Volatile.Write(ref _next, new Drawing(px, w, h));
        }
        catch (Exception e) { _failed = true; Log.Error("stats", e); } // never in the way of the recording
        finally
        {
            lock (_measure) { _measuring = false; if (_disposed) Close(); }
        }
    }

    /// <summary>Video thread: takes over a new picture. False = nothing to draw (yet).</summary>
    public bool Ready()
    {
        if (_failed) return false; // no old numbers in the clip
        if (Volatile.Read(ref _next) != null && Interlocked.Exchange(ref _next, null) is { } d)
        {
            _picture?.Dispose();
            _picture = null;
            _picture = Canvas.Picture(_device, d.Px, d.W, d.H);
            (_w, _h) = (d.W, d.H);
        }
        return _picture != null;
    }

    public void Draw(Canvas canvas)
    {
        int margin = (int)Math.Round(16 * _unit);
        int x = _corner[1] == 'r' ? canvas.Width - _w - margin : margin;
        int y = _corner[0] == 'b' ? canvas.Height - _h - margin : margin;
        canvas.Draw(_picture!, x, y, _w, _h);
    }

    void Close() { _stats?.Dispose(); _stats = null; }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        lock (_measure) { if (!_measuring) Close(); } // else the running measurement cleans up
        _picture?.Dispose();
        _picture = null;
    }
}

/// <summary>Writes the rows (label, value, extra) with GDI into a premultiplied BGRA picture with a see-through panel.</summary>
static class StatsPicture
{
    // Brand colours (BRAND.md): Ink950 panel, Dim labels, Mist values, Volt for the fps.
    const uint Ink950 = 0x110E1C, Dim = 0xA39DBA, Mist = 0xF2F0FA, Volt = 0xD4FF3A;
    const float PanelAlpha = 0.74f;

    public static unsafe (byte[] Px, int W, int H) Draw(List<string[]> rows, int textHeight)
    {
        textHeight = Math.Max(textHeight, 9);
        IntPtr dc = CreateCompatibleDC(0), font = 0, dib = 0;
        try
        {
            font = CreateFontW(-textHeight, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4 /* antialiased, no colour fringes */, 0x31 /* fixed pitch, modern */, "Cascadia Mono");
            SelectObject(dc, font);
            var name = new char[64];
            GetTextFaceW(dc, name.Length, name);
            if (!new string(name).StartsWith("Cascadia Mono"))
            {
                IntPtr consolas = CreateFontW(-textHeight, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 4, 0x31, "Consolas");
                SelectObject(dc, consolas);
                DeleteObject(font);
                font = consolas;
            }
            GetTextExtentPoint32W(dc, "0", 1, out var ch);
            int line = (int)Math.Round(textHeight * 1.32), padX = (int)Math.Round(textHeight * 0.6), padY = (int)Math.Round(textHeight * 0.42);
            // Fixed columns, so the block does not change size with the numbers: "FPS" gap "100%" gap extra.
            int extra = rows.Max(r => r[2].Length);
            int cols = 3 + 1 + 4 + (extra > 0 ? 2 + extra : 0);
            int w = padX * 2 + cols * ch.cx, h = padY * 2 + rows.Count * line;

            var bi = new BITMAPINFOHEADER { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
            dib = CreateDIBSection(dc, ref bi, 0, out IntPtr bits, 0, 0);
            if (dib == 0) throw new InvalidOperationException("no picture for the stats block");
            IntPtr old = SelectObject(dc, dib);
            SetBkMode(dc, 1 /* transparent */);
            SetTextColor(dc, 0xFFFFFF); // white on black = how much of the pixel is text; coloured below
            for (int i = 0; i < rows.Count; i++)
            {
                int y = padY + i * line + (line - ch.cy) / 2;
                TextOutW(dc, padX, y, rows[i][0], rows[i][0].Length);
                TextOutW(dc, padX + (8 - rows[i][1].Length) * ch.cx, y, rows[i][1], rows[i][1].Length);
                TextOutW(dc, padX + (cols - rows[i][2].Length) * ch.cx, y, rows[i][2], rows[i][2].Length);
            }
            GdiFlush();

            var px = new byte[w * h * 4];
            var src = (byte*)bits;
            float radius = textHeight * 0.4f;
            for (int y = 0; y < h; y++)
            {
                int row = Math.Clamp((y - padY) / line, 0, rows.Count - 1);
                for (int x = 0; x < w; x++)
                {
                    uint c = x < padX + 3.5 * ch.cx ? Dim : rows[row][0] == "FPS" ? Volt : Mist;
                    int o = (y * w + x) * 4;
                    float text = src[o + 1] / 255f;
                    // Rounded corners: distance to the corner's circle.
                    float dx = Math.Max(radius - (x + 0.5f), x + 0.5f - (w - radius)), dy = Math.Max(radius - (y + 0.5f), y + 0.5f - (h - radius));
                    float inside = dx > 0 && dy > 0 ? Math.Clamp(radius - MathF.Sqrt(dx * dx + dy * dy) + 0.5f, 0, 1) : 1;
                    float panel = (1 - text) * PanelAlpha * inside;
                    for (int k = 0; k < 3; k++) px[o + k] = (byte)MathF.Round((c >> (8 * k) & 255) * text + (Ink950 >> (8 * k) & 255) * panel);
                    px[o + 3] = (byte)MathF.Round(255 * (text + panel));
                }
            }
            SelectObject(dc, old);
            return (px, w, h);
        }
        finally
        {
            DeleteDC(dc);
            if (dib != 0) DeleteObject(dib);
            if (font != 0) DeleteObject(font);
        }
    }

    struct SIZE { public int cx, cy; }
    struct BITMAPINFOHEADER { public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage; public int X, Y; public uint Used, Important; }
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFontW(int height, int width, int esc, int orient, int weight, uint italic, uint underline, uint strike, uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern int GetTextFaceW(IntPtr dc, int n, [Out] char[] name);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool GetTextExtentPoint32W(IntPtr dc, string s, int n, out SIZE size);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool TextOutW(IntPtr dc, int x, int y, string s, int n);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
