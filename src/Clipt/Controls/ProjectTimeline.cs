using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Clipt.Media;

namespace Clipt.Controls;

/// <summary>
/// Multi-track timeline of the video editor. Draws only the visible part; handles selecting, moving, trimming, scrubbing
/// and dropping clips. Drags are applied at most once per rendered frame, so the mouse never waits for the rest of the UI.
/// </summary>
public sealed class ProjectTimeline : FrameworkElement
{
    public const double Ruler = 24, VideoH = 52, AudioH = 40, RowGap = 3;
    const double Grab = 7, SnapPx = 8, Left = 8;
    public const string ClipFormat = "clipt.clips";

    public Project Project { get; set; } = Project.New();
    public MediaPool? Pool { get; set; }
    public HashSet<int> Selection { get; } = new();
    /// <summary>Length of a clip that is dragged in from the list (for the ghost).</summary>
    public Func<string, double> LengthOf { get; set; } = _ => 10;

    public double Position { get => _position; set { if (_position == value) return; _position = value; DrawHead(); } }
    double _position;
    public double PixelsPerSecond { get; private set; } = 20;
    public double OffsetX { get; private set; }
    public double OffsetY { get; private set; }

    /// <summary>Zoom or scroll changed.</summary>
    public event Action? ViewChanged;
    public event Action<double>? SeekRequested;
    /// <summary>The project changed; true when the drag is done (save + undo step).</summary>
    public event Action<bool>? Changed;
    public event Action? SelectionChanged;
    /// <summary>Clips dropped on a track (null = below the tracks) at a time.</summary>
    public event Action<string[], ProjectTrack?, double>? ClipsDropped;
    /// <summary>Right click at a time, on an item or on nothing.</summary>
    public event Action<double, ProjectItem?>? MenuRequested;

    static readonly Brush Back = Brand.Frozen("Ink900"), RowBrush = Brand.Frozen("Ink800"), OffShade = Brand.Frozen("Ink950", 0.6);
    static readonly Brush VideoFill = Brand.Frozen("Ink700"), AudioFill = Brand.Frozen("Tide", 0.16), WaveBrush = Brand.Frozen("Tide");
    static readonly Brush MissingFill = Brand.Frozen("Flare", 0.3), GhostFill = Brand.Frozen("AccentStroke", 0.25);
    static readonly Brush TextBrush = Brand.Frozen("Mist"), DimBrush = Brand.Frozen("Dim"), LabelBack = Brand.Frozen("Ink900", 0.75);
    static readonly Pen Edge = Brand.Pen("Ink600", 1), Selected = Brand.Pen("AccentStroke", 2), Tick = Brand.Pen("Ink700", 1);
    static readonly Pen HeadPen = Brand.Pen("Mist", 2), SnapPen = Brand.Pen("AccentStroke", 1);
    static readonly Typeface Mono = new(Brand.Mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface Label = new(Brand.Ui, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    readonly DrawingVisual _rows = new(), _head = new();
    bool _dirty;
    /// <summary>Dev check: longest time (ms) one drag step + redraw took.</summary>
    internal double WorstFrame;

    enum Drag { None, Scrub, Press, Move, TrimIn, TrimOut, FadeIn, FadeOut }
    Drag _drag;
    Point _down, _mouse;
    bool _moved;
    ProjectItem? _hit;
    /// <summary>State of every item at the start of the drag: each step starts from here, so nothing accumulates.</summary>
    readonly Dictionary<int, (ProjectItem Copy, int Track)> _before = new();
    double? _snapLine;
    (ProjectTrack? Track, double Start, double Length)? _ghost;

    public ProjectTimeline()
    {
        AddVisualChild(_rows);
        AddVisualChild(_head);
        ClipToBounds = true;
        AllowDrop = true;
        Loaded += (_, _) => CompositionTarget.Rendering += OnFrame;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnFrame;
    }

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index == 0 ? _rows : _head;
    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Back, null, new Rect(RenderSize));
    protected override void OnRenderSizeChanged(SizeChangedInfo info) { base.OnRenderSizeChanged(info); SetView(PixelsPerSecond, OffsetX, OffsetY); }

    // ---------- geometry ----------

    public double X(double t) => Left + t * PixelsPerSecond - OffsetX;
    public double TimeAt(double x) => Math.Max(0, (x - Left + OffsetX) / PixelsPerSecond);

    /// <summary>Rows top to bottom: highest video track first, then audio. Y includes the vertical scroll.</summary>
    public IEnumerable<(ProjectTrack Track, double Y, double H)> Rows()
    {
        double y = Ruler - OffsetY;
        foreach (var t in Enumerable.Reverse(Project.Kind(false)).Concat(Project.Kind(true)))
        {
            double h = t.Audio ? AudioH : VideoH;
            yield return (t, y, h);
            y += h + RowGap;
        }
    }

    double RowsHeight => Project.Kind(false).Count * (VideoH + RowGap) + Project.Kind(true).Count * (AudioH + RowGap);
    double VisibleSeconds => Math.Max(1, ActualWidth - 2 * Left) / PixelsPerSecond;
    /// <summary>Highest horizontal scroll (pixels): some room after the last item.</summary>
    public double MaxOffsetX => Math.Max(0, (Project.Length + VisibleSeconds * 0.3) * PixelsPerSecond - (ActualWidth - 2 * Left));

    /// <summary>Highest vertical scroll: 0 when all tracks fit.</summary>
    public double MaxOffsetY => Math.Max(0, RowsHeight + Ruler - ActualHeight);

    public void SetView(double pps, double offsetX, double offsetY)
    {
        PixelsPerSecond = Math.Clamp(pps, 0.5, 400);
        OffsetX = Math.Clamp(offsetX, 0, MaxOffsetX);
        OffsetY = Math.Clamp(offsetY, 0, MaxOffsetY);
        Invalidate();
        DrawHead();
        ViewChanged?.Invoke();
    }

    public void Zoom(double factor, double? aroundX = null)
    {
        double x = aroundX ?? Math.Clamp(X(Position), 0, ActualWidth), t = TimeAt(x);
        double pps = Math.Clamp(PixelsPerSecond * factor, 0.5, 400);
        SetView(pps, t * pps + Left - x, OffsetY);
    }

    /// <summary>Everything in view.</summary>
    public void ZoomToFit()
    {
        if (Project.Length > 0 && ActualWidth > 50) SetView((ActualWidth - 2 * Left) * 0.92 / Project.Length, 0, OffsetY);
    }

    /// <summary>Scrolls a page further when the playhead leaves the view (while playing).</summary>
    public void Follow()
    {
        double x = X(Position);
        if (_drag == Drag.None && (x > ActualWidth - Left || x < 0)) SetView(PixelsPerSecond, Position * PixelsPerSecond, OffsetY);
    }

    // ---------- drawing ----------

    /// <summary>Redraws before the next frame (many calls = one redraw).</summary>
    public void Invalidate() => _dirty = true;

    void OnFrame(object? sender, EventArgs e)
    {
        if (!_moved && !_dirty) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_moved) { _moved = false; ApplyDrag(); }
        if (_dirty) { _dirty = false; DrawRows(); }
        WorstFrame = Math.Max(WorstFrame, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }

    FormattedText Text(string s, Typeface face, double size, Brush brush, double maxWidth = 0)
    {
        var ft = new FormattedText(s, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (maxWidth > 0) { ft.MaxTextWidth = maxWidth; ft.MaxLineCount = 1; ft.Trimming = TextTrimming.CharacterEllipsis; }
        return ft;
    }

    void DrawRows()
    {
        using var dc = _rows.RenderOpen();
        double w = ActualWidth;
        if (w <= 0) return;
        foreach (var (track, y, h) in Rows())
        {
            if (y > ActualHeight || y + h < Ruler) continue;
            dc.DrawRectangle(RowBrush, null, new Rect(0, y, w, h));
            foreach (var i in track.Items)
            {
                double x0 = X(i.Start), x1 = X(i.End);
                if (x1 < 0 || x0 > w) continue;
                DrawItem(dc, i, track.Audio, new Rect(x0, y, Math.Max(2, x1 - x0), h));
                if (Project.CrossOf(track.Items, i) is { } cross)
                {
                    // Crossfade: a lit block with a cross in it.
                    var r = new Rect(x0, y + 1, Math.Max(2, cross.Seconds * PixelsPerSecond), h - 2);
                    dc.DrawRectangle(CrossFill, null, r);
                    dc.DrawLine(FadeLine, r.TopLeft, r.BottomRight);
                    dc.DrawLine(FadeLine, r.BottomLeft, r.TopRight);
                }
            }
            if (track.Off) dc.DrawRectangle(OffShade, null, new Rect(0, y, w, h));
        }

        if (_ghost is var (gt, gs, gl))
            foreach (var (track, y, h) in Rows())
                if (track == (gt ?? Project.Kind(false)[0])) dc.DrawRoundedRectangle(GhostFill, Selected, new Rect(X(gs), y + 1, Math.Max(4, gl * PixelsPerSecond), h - 2), 5, 5);

        if (Project.Empty && _ghost == null)
        {
            var ft = Text(T("Drag clips here, or double-click one in the list.", "Sleep clips hierheen, of dubbelklik er een in de lijst."), new Typeface(Brand.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 13, DimBrush);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, Ruler + (Math.Min(RowsHeight, ActualHeight - Ruler) - ft.Height) / 2));
        }

        // Ruler last: rows scroll underneath it.
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, Ruler));
        double step = new[] { 0.1, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600 }.FirstOrDefault(s => s * PixelsPerSecond >= 70, 1800);
        for (double k = Math.Floor(TimeAt(0) / step); ; k++)
        {
            double t = k * step, x = X(t);
            if (x > w) break;
            dc.DrawLine(Tick, new Point(x, Ruler - 7), new Point(x, Ruler));
            dc.DrawText(Text(Timeline.Format(t, step < 1), Mono, 10, DimBrush), new Point(x + 3, 4));
        }
        if (_snapLine is double sl) dc.DrawLine(SnapPen, new Point(X(sl), Ruler), new Point(X(sl), ActualHeight));
    }

    void DrawItem(DrawingContext dc, ProjectItem i, bool audio, Rect full)
    {
        var src = Pool?.Get(i.Path);
        bool missing = src?.Missing == true;
        // Only the part in view: a zoomed-in item can be very wide.
        double x0 = Math.Max(full.X, -20), x1 = Math.Min(full.Right, ActualWidth + 20);
        var r = new Rect(x0 + 0.5, full.Y + 1, Math.Max(1, x1 - x0 - 1), full.Height - 2);
        var shape = new RectangleGeometry(r, 5, 5);
        dc.PushClip(shape);
        dc.DrawRectangle(missing ? MissingFill : audio ? AudioFill : VideoFill, null, r);
        if (!missing && audio && Pool?.Sound(i) is { } a) DrawWave(dc, i, a.Peaks, full, x0, x1);
        double textX = Math.Max(full.X, 0) + 7;
        if (!missing && !audio && src?.Poster is { } p)
        {
            double pw = full.Height * p.PixelWidth / Math.Max(1, p.PixelHeight);
            dc.DrawImage(p, new Rect(full.X, full.Y, pw, full.Height));
            textX = Math.Max(textX, full.X + pw + 7);
        }
        DrawFades(dc, i, full, r);
        if (audio && FadeHandles(i, full.Y) is { } h && h.In.X < textX + 14) textX = h.In.X + 10; // the name beside the dot
        double room = r.Right - textX - 5;
        if (room > 24)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(i.Path);
            if (audio && i.Sound > 0 && src?.Info is { } info && i.Sound < info.Audio.Count) name = $"{info.Audio[i.Sound].Title} · {name}";
            var ft = Text(missing ? T("Missing: ", "Ontbreekt: ") + name : name, Label, 11, TextBrush, room);
            if (audio) dc.DrawRoundedRectangle(LabelBack, null, new Rect(textX - 3, full.Y + 3, ft.Width + 6, ft.Height + 1), 3, 3);
            dc.DrawText(ft, new Point(textX, full.Y + 3));
            if (!audio) dc.DrawText(Text(Timeline.Format(i.Length) + (i.Speed != 1 ? $" · {i.Speed:0.##}×" : "") + (i.HasPictureFx ? " · fx" : ""), Mono, 10, DimBrush, room), new Point(textX, full.Y + 20));
        }
        dc.Pop();
        dc.DrawGeometry(null, Selection.Contains(i.Id) ? Selected : Edge, shape);
        if (FadeHandles(i, full.Y) is { } dots) { dc.DrawEllipse(TextBrush, HandleEdge, dots.In, 4, 4); dc.DrawEllipse(TextBrush, HandleEdge, dots.Out, 4, 4); }
    }

    static readonly Brush FadeShade = Brand.Frozen("Ink950", 0.65), CrossFill = Brand.Frozen("AccentStroke", 0.35);
    static readonly Pen FadeLine = Brand.Pen("Mist", 1, 0.8), HandleEdge = Brand.Pen("Ink950", 1);

    void DrawFades(DrawingContext dc, ProjectItem i, Rect full, Rect r)
    {
        var (a, b) = i.Fades;
        void Wedge(double edge, double inner)
        {
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(edge, r.Top), true, true);
                g.LineTo(new Point(inner, r.Top), false, false);
                g.LineTo(new Point(edge, r.Bottom), true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(FadeShade, FadeLine, geo);
        }
        if (a > 0) Wedge(full.X, full.X + a * PixelsPerSecond);
        if (b > 0) Wedge(full.Right, full.Right - b * PixelsPerSecond);
    }

    /// <summary>The two dots of a selected piece with which its fades are dragged; null when there is no room.</summary>
    (Point In, Point Out)? FadeHandles(ProjectItem i, double y)
    {
        double x0 = X(i.Start), x1 = X(i.End);
        if (!Selection.Contains(i.Id) || x1 - x0 < 60) return null;
        var (a, b) = i.Fades;
        // Without a fade: next to the edge, so the edge itself can still be trimmed.
        double left = Math.Min(Math.Max(x0 + a * PixelsPerSecond, x0 + 14), x1 - 14), right = Math.Max(Math.Min(x1 - b * PixelsPerSecond, x1 - 14), x0 + 14);
        return (new Point(left, y + 8), new Point(right, y + 8));
    }

    /// <summary>Waveform of the part in view: one bar per 2 px, on fixed places in the item so it doesn't shimmer while moving.</summary>
    void DrawWave(DrawingContext dc, ProjectItem i, float[] peaks, Rect full, double x0, double x1)
    {
        double mid = full.Y + full.Height / 2, amp = full.Height / 2 - 4, secs = 2 / PixelsPerSecond * i.Speed;
        var geo = new StreamGeometry();
        using (var g = geo.Open())
            for (long c = (long)((x0 - full.X) / 2); full.X + c * 2 < x1; c++)
            {
                double t = i.In + c * secs;
                int a = (int)(t * 100), b = Math.Max(a + 1, (int)((t + secs) * 100));
                // Zoomed far out a bar covers many peaks: a sample of them is enough.
                float max = 0;
                for (int k = Math.Max(0, a), s = Math.Max(1, (b - a) / 16); k < b && k < peaks.Length; k += s) max = Math.Max(max, peaks[k]);
                double x = full.X + c * 2 + 0.5, v = Math.Clamp(max * i.Volume * i.FadeAt((t - i.In) / i.Speed) * amp, 0.5, amp);
                g.BeginFigure(new Point(x, mid - v), false, false);
                g.LineTo(new Point(x, mid + v), true, false);
            }
        geo.Freeze();
        dc.DrawGeometry(null, WavePen, geo);
    }
    static readonly Pen WavePen = Brand.Pen("Tide", 1.3);

    void DrawHead()
    {
        using var dc = _head.RenderOpen();
        double x = X(Position);
        if (x < -6 || x > ActualWidth + 6) return;
        dc.DrawLine(HeadPen, new Point(x, 6), new Point(x, ActualHeight));
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(new Point(x - 6, 3), true, true);
            g.LineTo(new Point(x + 6, 3), false, false);
            g.LineTo(new Point(x, 12), false, false);
        }
        tri.Freeze();
        dc.DrawGeometry(TextBrush, null, tri);
    }

    // ---------- mouse ----------

    (ProjectItem? Item, Drag Part) HitAt(Point p)
    {
        if (p.Y < Ruler) return (null, Drag.Scrub);
        foreach (var (track, y, h) in Rows())
        {
            if (p.Y < y || p.Y >= y + h) continue;
            // Inside an item first, so of two touching items the one under the mouse is trimmed.
            var i = track.Items.FirstOrDefault(i => p.X >= X(i.Start) && p.X <= X(i.End))
                    ?? track.Items.FirstOrDefault(i => p.X >= X(i.Start) - 3 && p.X <= X(i.End) + 3);
            if (i == null) break;
            if (FadeHandles(i, y) is var (a, b))
            {
                if ((p - b).Length < 7) return (i, Drag.FadeOut);
                if ((p - a).Length < 7) return (i, Drag.FadeIn);
            }
            double grab = Math.Min(Grab, i.Length * PixelsPerSecond / 4);
            return (i, p.X <= X(i.Start) + grab ? Drag.TrimIn : p.X >= X(i.End) - grab ? Drag.TrimOut : Drag.Press);
        }
        return (null, Drag.Scrub);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        CaptureMouse();
        Down(e.GetPosition(this), Keyboard.Modifiers);
        e.Handled = true;
    }

    internal void Down(Point p, ModifierKeys mods)
    {
        _down = _mouse = p;
        (_hit, _drag) = HitAt(p);
        if (_hit == null)
        {
            if (p.Y >= Ruler && Selection.Count > 0 && !mods.HasFlag(ModifierKeys.Control)) { Selection.Clear(); SelectionChanged?.Invoke(); }
            _moved = true;
            Invalidate();
            return;
        }
        // Alt: only this piece (e.g. just the sound of a clip). Ctrl: add/remove.
        var ids = mods.HasFlag(ModifierKeys.Alt) ? new HashSet<int> { _hit.Id } : Project.WithLinks(new[] { _hit.Id });
        if (mods.HasFlag(ModifierKeys.Control))
        {
            if (Selection.Contains(_hit.Id)) { Selection.ExceptWith(ids); _drag = Drag.None; }
            else Selection.UnionWith(ids);
        }
        else if (!Selection.Contains(_hit.Id) || mods.HasFlag(ModifierKeys.Alt) || _drag is Drag.TrimIn or Drag.TrimOut) { Selection.Clear(); Selection.UnionWith(ids); }
        SelectionChanged?.Invoke();
        _before.Clear();
        foreach (var t in Project.Tracks) foreach (var i in t.Items) _before[i.Id] = (i.Clone(), Project.NumberOf(t));
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag == Drag.None) { Cursor = HitAt(p).Part switch { Drag.TrimIn or Drag.TrimOut => Cursors.SizeWE, Drag.FadeIn or Drag.FadeOut => Cursors.Hand, _ => Cursors.Arrow }; return; }
        Move(p);
    }

    internal void Move(Point p) { _mouse = p; _moved = true; }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { Up(); ReleaseMouseCapture(); }

    internal void Up()
    {
        if (_moved) { _moved = false; ApplyDrag(); }
        var was = _drag;
        _drag = Drag.None;
        _snapLine = null;
        if (was is Drag.FadeIn or Drag.FadeOut) Changed?.Invoke(true);
        else if (was is Drag.Move or Drag.TrimIn or Drag.TrimOut)
        {
            bool changed = Project.Items.Any(i => _before.TryGetValue(i.Id, out var b) && (b.Copy.Start != i.Start || b.Copy.In != i.In || b.Copy.Out != i.Out || b.Track != Project.NumberOf(Project.TrackOf(i))));
            if (changed)
            {
                Project.Settle(Selection.ToHashSet());
                Changed?.Invoke(true);
            }
        }
        else if (was == Drag.Press && Selection.Count > 1 && Keyboard.Modifiers == ModifierKeys.None && _hit != null)
        {
            // A click (no drag) on one of several selected pieces: only that one stays selected.
            Selection.Clear();
            Selection.UnionWith(Project.WithLinks(new[] { _hit.Id }));
            SelectionChanged?.Invoke();
        }
        Invalidate();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { if (_drag != Drag.None) Up(); }

    void ApplyDrag()
    {
        double dx = _mouse.X - _down.X;
        // Near the edge of the view: scroll along.
        if (_drag is Drag.Move or Drag.TrimIn or Drag.TrimOut or Drag.Scrub && (_mouse.X > ActualWidth || _mouse.X < 0) && ActualWidth > 0)
        {
            double old = OffsetX;
            SetView(PixelsPerSecond, OffsetX + Math.Clamp(_mouse.X < 0 ? _mouse.X : _mouse.X - ActualWidth, -20, 20), OffsetY);
            _down.X -= OffsetX - old;
            dx = _mouse.X - _down.X;
            if (OffsetX != old) _moved = true; // keep going while the mouse stays there
        }
        switch (_drag)
        {
            case Drag.Scrub:
                double t = TimeAt(_mouse.X);
                Position = t;
                SeekRequested?.Invoke(t);
                break;
            case Drag.Press when Math.Abs(dx) > 4 || Math.Abs(_mouse.Y - _down.Y) > 10:
                _drag = Drag.Move;
                goto case Drag.Move;
            case Drag.Move: MoveItems(dx / PixelsPerSecond); break;
            case Drag.FadeIn or Drag.FadeOut:
                var (old0, _) = _before[_hit!.Id];
                double d = dx / PixelsPerSecond;
                if (_drag == Drag.FadeIn) _hit.FadeIn = Math.Round(Math.Clamp(old0.Fades.In + d, 0, _hit.Length - _hit.Fades.Out), 1);
                else _hit.FadeOut = Math.Round(Math.Clamp(old0.Fades.Out - d, 0, _hit.Length - _hit.Fades.In), 1);
                Changed?.Invoke(false);
                Invalidate();
                break;
            case Drag.TrimIn or Drag.TrimOut: TrimItems(dx / PixelsPerSecond, _drag == Drag.TrimIn); break;
        }
    }

    void MoveItems(double dt)
    {
        var sel = _before.Where(b => Selection.Contains(b.Key)).Select(b => b.Value).ToList();
        dt = Math.Max(dt, -sel.Min(s => s.Copy.Start));
        dt = Snap(dt, sel.SelectMany(s => new[] { s.Copy.Start, s.Copy.End }), min: -sel.Min(s => s.Copy.Start));

        // Up/down: V1 → V2 takes linked sound along from A1 to A2, so it doesn't overwrite the sound of the clip below.
        bool audio = Project.TrackOf(_hit!).Audio;
        int count = Project.Kind(audio).Count, from = _before[_hit!.Id].Track, to = from;
        foreach (var (track, y, h) in Rows()) if (track.Audio == audio && _mouse.Y >= y && _mouse.Y < y + h + RowGap) to = Project.NumberOf(track);
        var nums = Project.Kind(audio).SelectMany(t => t.Items).Where(i => Selection.Contains(i.Id)).Select(i => _before[i.Id].Track).ToList();
        int dn = Math.Clamp(to - from, -nums.Min(), count - 1 - nums.Max());

        foreach (var i in Project.Items.Where(i => Selection.Contains(i.Id)).ToList())
        {
            var (b, n) = _before[i.Id];
            i.Start = b.Start + dt;
            var track = Project.TrackOf(i);
            var kind = Project.Kind(track.Audio);
            var target = track.Audio == audio || i.Link != 0 ? kind[Math.Clamp(n + dn, 0, kind.Count - 1)] : track;
            track.Items.Remove(i);
            target.Items.Add(i); // last = on top while dragging
        }
        Changed?.Invoke(false);
        Invalidate();
    }

    void TrimItems(double dt, bool start)
    {
        // The dragged piece and whatever is linked to it with the same edge.
        var (hit, _) = _before[_hit!.Id];
        double edge = start ? hit.Start : hit.End;
        var ids = _before.Where(b => Selection.Contains(b.Key) && Math.Abs((start ? b.Value.Copy.Start : b.Value.Copy.End) - edge) < 0.02).ToDictionary(b => b.Key, b => b.Value.Copy);
        double lo = start ? ids.Values.Max(b => Math.Max(-b.In / b.Speed, -b.Start)) : ids.Values.Max(b => Project.MinLength - b.Length);
        double hi = start ? ids.Values.Min(b => b.Length - Project.MinLength) : ids.Values.Min(b => (b.SourceLength - b.Out) / b.Speed);
        if (hi < lo) return;
        dt = Math.Clamp(Snap(Math.Clamp(dt, lo, hi), new[] { edge }, lo, hi), lo, hi);
        foreach (var i in Project.Items)
        {
            if (!ids.TryGetValue(i.Id, out var b)) continue;
            if (start) { i.Start = b.Start + dt; i.In = b.In + dt * b.Speed; }
            else i.Out = b.Out + dt * b.Speed;
        }
        Changed?.Invoke(false);
        Invalidate();
    }

    /// <summary>Adjusts dt so one of the edges lands exactly on another edge, the playhead or 0, when it is close.</summary>
    double Snap(double dt, IEnumerable<double> edges, double min = double.MinValue, double max = double.MaxValue)
    {
        var targets = _before.Where(b => !Selection.Contains(b.Key)).SelectMany(b => new[] { b.Value.Copy.Start, b.Value.Copy.End }).Append(0).Append(Position).ToList();
        double best = SnapPx / PixelsPerSecond, result = dt;
        _snapLine = null;
        foreach (var e in edges.Distinct())
            foreach (var t in targets)
            {
                double d = t - (e + dt);
                if (Math.Abs(d) >= best || dt + d < min || dt + d > max) continue;
                best = Math.Abs(d); result = dt + d; _snapLine = t;
            }
        return result;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        var item = HitAt(p).Item;
        if (item != null && !Selection.Contains(item.Id))
        {
            Selection.Clear();
            Selection.UnionWith(Project.WithLinks(new[] { item.Id }));
            SelectionChanged?.Invoke();
            Invalidate();
        }
        MenuRequested?.Invoke(TimeAt(p.X), item);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Control)) Zoom(e.Delta > 0 ? 1.25 : 0.8, e.GetPosition(this).X);
        else if (mods.HasFlag(ModifierKeys.Shift) || RowsHeight + Ruler <= ActualHeight) SetView(PixelsPerSecond, OffsetX - e.Delta * 0.8, OffsetY);
        else SetView(PixelsPerSecond, OffsetX, OffsetY - e.Delta * 0.4);
        e.Handled = true;
    }

    // ---------- dropping clips from the list ----------

    (ProjectTrack? Track, double Start, double Length) DropSpot(DragEventArgs e, string[] paths)
    {
        var p = e.GetPosition(this);
        double len = paths.Sum(LengthOf), start = TimeAt(p.X);
        ProjectTrack? track = null;
        foreach (var (t, y, h) in Rows()) if (p.Y >= y && p.Y < y + h + RowGap) track = t;
        // Snap the start or the end of what is dropped.
        double best = SnapPx / PixelsPerSecond, s = start;
        foreach (var t in Project.Items.SelectMany(i => new[] { i.Start, i.End }).Append(0).Append(Position))
            foreach (var edge in new[] { 0, len })
                if (Math.Abs(t - edge - start) < best && t - edge >= 0) { best = Math.Abs(t - edge - start); s = t - edge; }
        return (track, s, len);
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (e.Data.GetData(ClipFormat) is not string[] paths) return;
        e.Effects = DragDropEffects.Copy;
        _ghost = DropSpot(e, paths);
        Invalidate();
    }

    protected override void OnDragLeave(DragEventArgs e) { _ghost = null; Invalidate(); }

    protected override void OnDrop(DragEventArgs e)
    {
        _ghost = null;
        Invalidate();
        if (e.Data.GetData(ClipFormat) is not string[] paths) return;
        var (track, start, _) = DropSpot(e, paths);
        ClipsDropped?.Invoke(paths, track, start);
        e.Handled = true;
    }
}
