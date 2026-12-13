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
    public double Position { get => _position; set { if (_position == value) return; _position = value; DrawHead(); } }
    double _position;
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
    public IReadOnlyList<DecodedTrack> Tracks { get => _tracks; set { _tracks = value; _waveCache.Clear(); } }
    IReadOnlyList<DecodedTrack> _tracks = Array.Empty<DecodedTrack>();
    /// <summary>Per lane: volume and whether it is heard (mute/solo), for drawing the waveform.</summary>
    public Func<int, (float Volume, bool Audible)> LaneState { get; set; } = _ => (1f, true);
    public IReadOnlyList<double> Splits { get; set; } = Array.Empty<double>();
    public IReadOnlyList<(double Start, double End)> Removed { get; set; } = Array.Empty<(double, double)>();
    /// <summary>The piece selected for the cut tool, if any.</summary>
    public (double Start, double End)? Selected { get; set; }
    /// <summary>User clicked at a time (used to select a piece).</summary>
    public event Action<double>? Clicked;
    /// <summary>User dragged cut line <c>index</c> (into Splits) to a new time; the owner clamps and stores it.</summary>
    public event Action<int, double>? SplitMoved;
    /// <summary>Right click: time, and the index of the cut line under the mouse (-1 if none).</summary>
    public event Action<double, int>? RightClicked;

    /// <summary>User scrubbed to a time.</summary>
    public event Action<double>? SeekRequested;
    /// <summary>User moved a trim handle (In/Out already updated).</summary>
    public event Action? TrimChanged;

    enum Drag { None, In, Out, Scrub, Split }
    int _dragSplit = -1;
    Drag _drag;
    bool _clickSent;

    // Colours from the theme (BRAND.md §6 "Tijdlijn"): Ink900 base, Ink800 lanes, Tide audio, Volt selection, Flare cut-outs, Mist playhead.
    static readonly Brush BgBrush = Brand.Frozen("Ink900");
    static readonly Brush LaneBrush = Brand.Frozen("Ink800");
    static readonly Brush WaveBrush = Brand.Frozen("Tide");
    static readonly Brush WaveMuted = Brand.Frozen("Ink600");
    static readonly Brush DimBrush = Brand.Frozen("Ink950", 0.65);
    static readonly Brush CutBrush = MakeHatch();
    static readonly Pen SplitPen = Brand.Pen("Mist", 1.5, 0.9);
    static readonly Pen SelectedPen = Brand.Pen("AccentStroke", 2);
    static readonly Brush SelectedFill = Brand.Frozen("AccentStroke", 0.12);
    static readonly Brush SplitGrip = Brand.Frozen("Mist");

    static Brush MakeHatch()
    {
        // Flare at 35 % with diagonal stripes: "this part is cut out".
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(Brand.Frozen("Ink950", 0.6), null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        g.Children.Add(new GeometryDrawing(Brand.Frozen("Flare", 0.35), null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        g.Children.Add(new GeometryDrawing(null, Brand.Pen("Flare", 1.5, 0.55), new LineGeometry(new Point(0, 10), new Point(10, 0))));
        var b = new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 10, 10), ViewportUnits = BrushMappingMode.Absolute };
        b.Freeze();
        return b;
    }
    static readonly Brush AccentBrush = Brand.Frozen("AccentStroke");
    static readonly Brush TickBrush = Brand.Frozen("Dim");
    static readonly Pen TickPen = Brand.Pen("Ink700", 1);
    static readonly Pen PlayPen = Brand.Pen("Mist", 2);
    static readonly Brush PlayBrush = Brand.Frozen("Mist");
    static readonly Pen SelPen = Brand.Pen("AccentStroke", 2);
    static readonly Typeface Face = new(Brand.Mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface LabelFace = new(Brand.Ui, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);


    public Timeline()
    {
        AddVisualChild(_base);
        AddVisualChild(_trim);
        AddVisualChild(_head);
        Focusable = false;
        Cursor = Cursors.Hand;
    }

    double ContentHeight => Ruler + StripH + Tracks.Count * (LaneH + 4) + 4;

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 600 : available.Width, ContentHeight);

    double X(double t) => Pad + (ActualWidth - 2 * Pad) * Math.Clamp(t / Math.Max(0.001, Duration), 0, 1);
    double T(double x) => Math.Clamp((x - Pad) / Math.Max(1, ActualWidth - 2 * Pad), 0, 1) * Duration;

    // Three layers so dragging and playback only redraw what changes:
    // _base = background, ruler, thumbnails, waveforms (cached per lane); _trim = dimming + handles; _head = playhead.
    readonly DrawingVisual _base = new(), _waves = new(), _trim = new(), _head = new();
    readonly Dictionary<int, (double inner, float vol, bool muted, StreamGeometry geo)> _waveCache = new();

    protected override int VisualChildrenCount => 4;
    protected override Visual GetVisualChild(int index) => index switch { 0 => _base, 1 => _waves, 2 => _trim, _ => _head };

    /// <summary>Redraws everything (size, thumbnails, volumes or tracks changed).</summary>
    public void Redraw() { DrawBase(); DrawWaves(); DrawTrim(); DrawHead(); }
    public void RedrawTrim() => DrawTrim();
    /// <summary>Only the waveform lanes (volume/mute changed): leaves the ruler and thumbnails alone.</summary>
    public void RedrawWaves() => DrawWaves();

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        Redraw();
    }

    // Transparent hit area so the whole control takes mouse input.
    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

    void DrawBase()
    {
        using var dc = _base.RenderOpen();
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0) return;
        dc.DrawRoundedRectangle(BgBrush, null, new Rect(0, 0, w, h), 12, 12);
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
    }

    void DrawWaves()
    {
        using var dc = _waves.RenderOpen();
        if (ActualWidth <= 0) return;
        double x0 = X(0), inner = X(Duration) - x0;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double y = Ruler + StripH + 4;
        for (int i = 0; i < Tracks.Count; i++)
        {
            dc.DrawRectangle(LaneBrush, null, new Rect(x0, y, Math.Max(1, inner), LaneH));
            var (vol, audible) = LaneState(i);
            bool muted = !audible;
            dc.DrawGeometry(muted || vol <= 0 ? WaveMuted : WaveBrush, null, Wave(i, x0, y, inner, vol, muted));
            var label = new FormattedText(Tracks[i].Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelFace, 11, TickBrush, dpi);
            dc.DrawText(label, new Point(x0 + 6, y + 2));
            y += LaneH + 4;
        }
    }

    StreamGeometry Wave(int i, double x0, double y, double inner, float vol, bool muted)
    {
        float v = muted ? 1 : MathF.Round(Math.Max(vol, 0.05f), 2);
        if (_waveCache.TryGetValue(i, out var c) && c.inner == inner && c.vol == v && c.muted == muted) return c.geo;
        var peaks = Tracks[i].Peaks;
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            double mid = y + LaneH / 2;
            int cols = (int)inner;
            for (int col = 0; col < cols; col += 2)
            {
                int a = (int)((long)col * peaks.Length / Math.Max(1, cols)), b = Math.Max(a + 1, (int)((long)(col + 2) * peaks.Length / Math.Max(1, cols)));
                float max = 0;
                for (int k = a; k < b && k < peaks.Length; k++) max = Math.Max(max, peaks[k]);
                double amp = Math.Max(0.5, Math.Min(1, max * v) * (LaneH / 2 - 2));
                g.BeginFigure(new Point(x0 + col, mid - amp), true, true);
                g.LineTo(new Point(x0 + col + 1.4, mid - amp), false, false);
                g.LineTo(new Point(x0 + col + 1.4, mid + amp), false, false);
                g.LineTo(new Point(x0 + col, mid + amp), false, false);
            }
        }
        geo.Freeze();
        _waveCache[i] = (inner, v, muted, geo);
        return geo;
    }

    void DrawTrim()
    {
        using var dc = _trim.RenderOpen();
        double h = ActualHeight;
        if (ActualWidth <= 0) return;
        double x0 = X(0), x1 = X(Duration);
        double xi = X(In), xo = X(Out), top = Ruler, bottom = h - 2;
        // Cut-out pieces hatched, split points as lines, the selected piece outlined.
        foreach (var (a, b) in Removed)
        {
            double ra = X(Math.Max(a, In)), rb = X(Math.Min(b, Out));
            if (rb > ra) dc.DrawRectangle(CutBrush, null, new Rect(ra, top, rb - ra, bottom - top));
        }
        if (Selected is var (sa, sb))
            dc.DrawRectangle(SelectedFill, SelectedPen, new Rect(X(sa) + 1, top + 3, Math.Max(1, X(sb) - X(sa) - 2), bottom - top - 6));
        // Cut lines with a grip on top: they can be dragged (and removed via right click).
        foreach (var sp in Splits)
            if (sp > In && sp < Out)
            {
                double xs = X(sp);
                dc.DrawLine(SplitPen, new Point(xs, top), new Point(xs, bottom));
                dc.DrawRoundedRectangle(SplitGrip, null, new Rect(xs - 4, top - 2, 8, 14), 3, 3);
            }
        // Trimmed-off parts dimmed, selection outlined, handles.
        if (xi > x0) dc.DrawRectangle(DimBrush, null, new Rect(x0, top, xi - x0, bottom - top));
        if (xo < x1) dc.DrawRectangle(DimBrush, null, new Rect(xo, top, x1 - xo, bottom - top));
        dc.DrawLine(SelPen, new Point(xi, top + 1), new Point(xo, top + 1));
        dc.DrawLine(SelPen, new Point(xi, bottom - 1), new Point(xo, bottom - 1));
        dc.DrawRoundedRectangle(AccentBrush, null, new Rect(xi - 5, top, 6, bottom - top), 2, 2);
        dc.DrawRoundedRectangle(AccentBrush, null, new Rect(xo - 1, top, 6, bottom - top), 2, 2);
    }

    void DrawHead()
    {
        using var dc = _head.RenderOpen();
        if (ActualWidth <= 0) return;
        double xp = X(Position), bottom = ActualHeight - 2;
        dc.DrawLine(PlayPen, new Point(xp, 4), new Point(xp, bottom));
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(new Point(xp - 6, 2), true, true);
            g.LineTo(new Point(xp + 6, 2), false, false);
            g.LineTo(new Point(xp, 10), false, false);
        }
        tri.Freeze();
        dc.DrawGeometry(PlayBrush, null, tri);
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
        else if (SplitAt(x) is int si && si >= 0) { _drag = Drag.Split; _dragSplit = si; }
        else _drag = Drag.Scrub;
        _clickSent = false;
        CaptureMouse();
        Apply(x);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (_drag != Drag.None) { Apply(x); return; }
        Cursor = Math.Abs(x - X(In)) <= Grab || Math.Abs(x - X(Out)) <= Grab || SplitAt(x) >= 0 ? Cursors.SizeWE : Cursors.Hand;
    }

    /// <summary>Index into Splits of the visible cut line within grabbing distance of x, or -1.</summary>
    int SplitAt(double x)
    {
        int best = -1;
        double bestD = Grab + 1;
        for (int i = 0; i < Splits.Count; i++)
        {
            double sp = Splits[i];
            if (sp <= In || sp >= Out) continue;
            double d = Math.Abs(x - X(sp));
            if (d <= Grab && d < bestD) { best = i; bestD = d; }
        }
        return best;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        double x = e.GetPosition(this).X;
        RightClicked?.Invoke(T(x), SplitAt(x));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _drag = Drag.None;
        _dragSplit = -1;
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
            case Drag.Split:
                SplitMoved?.Invoke(_dragSplit, t);
                SeekRequested?.Invoke(_dragSplit >= 0 && _dragSplit < Splits.Count ? Splits[_dragSplit] : t);
                break;
            case Drag.Scrub:
                if (!_clickSent) { _clickSent = true; Clicked?.Invoke(t); }
                SeekRequested?.Invoke(t);
                break;
        }
        DrawTrim();
    }
}
