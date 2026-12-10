using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clipt.Media;

namespace Clipt.Controls;

/// <summary>
/// Whole-clip timeline: time ruler, thumbnail strip, one waveform lane per audio track,
/// draggable start/end handles (trim) and a playhead you can scrub.
/// </summary>
public sealed class Timeline : FrameworkElement
{
    const double Ruler = 20, StripH = 56, LaneH = 30, Pad = 10, Grab = 8, MinSel = 0.5;

    public double Duration { get; set; } = 1;
    public double In { get; set; }
    public double Out { get; set; } = 1;
    public double Position { get; set; }
    /// <summary>Thumbnail strip: StripTiles frames side by side in one image.</summary>
    public BitmapSource? Strip
    {
        get => _strip;
        set
        {
            _strip = value;
            _tiles.Clear();
            if (value == null) return;
            int tw = value.PixelWidth / StripTiles;
            for (int i = 0; i < StripTiles; i++)
            {
                var c = new CroppedBitmap(value, new Int32Rect(i * tw, 0, tw, value.PixelHeight));
                c.Freeze();
                _tiles.Add(c);
            }
        }
    }
    public const int StripTiles = 16;
    BitmapSource? _strip;
    readonly List<BitmapSource> _tiles = new();
    public IReadOnlyList<DecodedTrack> Tracks { get; set; } = Array.Empty<DecodedTrack>();
    public float[] Volumes { get; set; } = Array.Empty<float>();
    public bool[] Muted { get; set; } = Array.Empty<bool>();

    /// <summary>User scrubbed to a time.</summary>
    public event Action<double>? SeekRequested;
    /// <summary>User moved a trim handle (In/Out already updated).</summary>
    public event Action? TrimChanged;

    enum Drag { None, In, Out, Scrub }
    Drag _drag;

    static readonly Brush BgBrush = Frozen(Color.FromRgb(0x1F, 0x20, 0x26));
    static readonly Brush LaneBrush = Frozen(Color.FromRgb(0x26, 0x28, 0x2F));
    static readonly Brush WaveBrush = Frozen(Color.FromRgb(0x5E, 0xB1, 0xEF));
    static readonly Brush WaveMuted = Frozen(Color.FromRgb(0x4A, 0x4C, 0x55));
    static readonly Brush DimBrush = Frozen(Color.FromArgb(160, 0, 0, 0));
    static readonly Brush AccentBrush = Frozen(Color.FromRgb(0xE5, 0x48, 0x4D));
    static readonly Brush TickBrush = Frozen(Color.FromRgb(0x9A, 0x9C, 0xA6));
    static readonly Pen TickPen = FrozenPen(Color.FromRgb(0x50, 0x52, 0x5C), 1);
    static readonly Pen PlayPen = FrozenPen(Colors.White, 2);
    static readonly Pen SelPen = FrozenPen(Color.FromRgb(0xE5, 0x48, 0x4D), 2);
    static readonly Typeface Face = new("Segoe UI");

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    static Pen FrozenPen(Color c, double w) { var p = new Pen(Frozen(c), w); p.Freeze(); return p; }

    public Timeline()
    {
        Focusable = false;
        Cursor = Cursors.Hand;
    }

    double ContentHeight => Ruler + StripH + Tracks.Count * (LaneH + 4) + 4;

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 600 : available.Width, ContentHeight);

    double X(double t) => Pad + (ActualWidth - 2 * Pad) * Math.Clamp(t / Math.Max(0.001, Duration), 0, 1);
    double T(double x) => Math.Clamp((x - Pad) / Math.Max(1, ActualWidth - 2 * Pad), 0, 1) * Duration;

    public void Redraw() => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRoundedRectangle(BgBrush, null, new Rect(0, 0, w, h), 6, 6);
        double x0 = X(0), x1 = X(Duration), inner = x1 - x0;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Ruler: a tick every 1/2/5/10/15/30/60 s, depending on the width.
        double[] steps = { 1, 2, 5, 10, 15, 30, 60, 120, 300 };
        double step = steps.FirstOrDefault(s => inner / (Duration / s) >= 60, 600);
        for (double t = 0; t <= Duration + 0.001; t += step)
        {
            double x = X(t);
            dc.DrawLine(TickPen, new Point(x, Ruler - 6), new Point(x, Ruler));
            var ft = new FormattedText(Format(t, false), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 10, TickBrush, dpi);
            if (x + ft.Width < w - 2) dc.DrawText(ft, new Point(x + 3, 2));
        }

        // Thumbnail strip.
        var strip = new Rect(x0, Ruler, Math.Max(1, inner), StripH);
        dc.DrawRectangle(LaneBrush, null, strip);
        if (_tiles.Count > 0)
        {
            // Tiles keep their aspect ratio; as many as fit, each showing the frame nearest to its place in time.
            double tileW = StripH * _tiles[0].PixelWidth / Math.Max(1, _tiles[0].PixelHeight);
            int n = Math.Max(1, (int)Math.Ceiling(inner / tileW));
            dc.PushClip(new RectangleGeometry(strip));
            for (int j = 0; j < n; j++)
            {
                int k = Math.Min(_tiles.Count - 1, (int)((j + 0.5) / n * _tiles.Count));
                dc.DrawImage(_tiles[k], new Rect(x0 + j * tileW, Ruler, tileW, StripH));
            }
            dc.Pop();
        }

        // Waveform lanes.
        double y = Ruler + StripH + 4;
        for (int i = 0; i < Tracks.Count; i++)
        {
            var lane = new Rect(x0, y, Math.Max(1, inner), LaneH);
            dc.DrawRectangle(LaneBrush, null, lane);
            var peaks = Tracks[i].Peaks;
            bool muted = i < Muted.Length && Muted[i];
            float vol = i < Volumes.Length ? Volumes[i] : 1;
            var brush = muted || vol <= 0 ? WaveMuted : WaveBrush;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                double mid = y + LaneH / 2;
                int cols = (int)inner;
                for (int c = 0; c < cols; c += 2)
                {
                    int a = (int)((long)c * peaks.Length / Math.Max(1, cols)), b = Math.Max(a + 1, (int)((long)(c + 2) * peaks.Length / Math.Max(1, cols)));
                    float max = 0;
                    for (int k = a; k < b && k < peaks.Length; k++) max = Math.Max(max, peaks[k]);
                    double amp = Math.Min(1, max * (muted ? 1 : Math.Max(vol, 0.05))) * (LaneH / 2 - 2);
                    if (amp < 0.5) amp = 0.5;
                    g.BeginFigure(new Point(x0 + c, mid - amp), true, true);
                    g.LineTo(new Point(x0 + c + 1.4, mid - amp), false, false);
                    g.LineTo(new Point(x0 + c + 1.4, mid + amp), false, false);
                    g.LineTo(new Point(x0 + c, mid + amp), false, false);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(brush, null, geo);
            var label = new FormattedText(Tracks[i].Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 11, TickBrush, dpi);
            dc.DrawText(label, new Point(x0 + 6, y + 2));
            y += LaneH + 4;
        }

        // Trimmed-off parts dimmed, selection outlined, handles.
        double xi = X(In), xo = X(Out), top = Ruler, bottom = h - 2;
        if (xi > x0) dc.DrawRectangle(DimBrush, null, new Rect(x0, top, xi - x0, bottom - top));
        if (xo < x1) dc.DrawRectangle(DimBrush, null, new Rect(xo, top, x1 - xo, bottom - top));
        dc.DrawLine(SelPen, new Point(xi, top + 1), new Point(xo, top + 1));
        dc.DrawLine(SelPen, new Point(xi, bottom - 1), new Point(xo, bottom - 1));
        dc.DrawRoundedRectangle(AccentBrush, null, new Rect(xi - 5, top, 6, bottom - top), 2, 2);
        dc.DrawRoundedRectangle(AccentBrush, null, new Rect(xo - 1, top, 6, bottom - top), 2, 2);

        // Playhead.
        double xp = X(Position);
        dc.DrawLine(PlayPen, new Point(xp, 4), new Point(xp, bottom));
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(new Point(xp - 6, 2), true, true);
            g.LineTo(new Point(xp + 6, 2), false, false);
            g.LineTo(new Point(xp, 10), false, false);
        }
        tri.Freeze();
        dc.DrawGeometry(Brushes.White, null, tri);
    }

    public static string Format(double t, bool tenths = true)
    {
        if (t < 0) t = 0;
        int m = (int)(t / 60);
        double s = t - m * 60;
        return tenths ? $"{m}:{s.ToString("00.0", CultureInfo.InvariantCulture)}" : $"{m}:{(int)s:00}";
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (Math.Abs(x - X(In)) <= Grab) _drag = Drag.In;
        else if (Math.Abs(x - X(Out)) <= Grab) _drag = Drag.Out;
        else _drag = Drag.Scrub;
        CaptureMouse();
        Apply(x);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (_drag != Drag.None) { Apply(x); return; }
        Cursor = Math.Abs(x - X(In)) <= Grab || Math.Abs(x - X(Out)) <= Grab ? Cursors.SizeWE : Cursors.Hand;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _drag = Drag.None;
        ReleaseMouseCapture();
    }

    void Apply(double x)
    {
        double t = T(x);
        switch (_drag)
        {
            case Drag.In:
                In = Math.Clamp(t, 0, Out - MinSel);
                TrimChanged?.Invoke();
                SeekRequested?.Invoke(In);
                break;
            case Drag.Out:
                Out = Math.Clamp(t, In + MinSel, Duration);
                TrimChanged?.Invoke();
                SeekRequested?.Invoke(Out);
                break;
            case Drag.Scrub:
                SeekRequested?.Invoke(t);
                break;
        }
        InvalidateVisual();
    }
}
