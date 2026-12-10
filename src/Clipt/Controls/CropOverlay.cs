using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Clipt.Controls;

/// <summary>
/// Crop frame drawn over the preview (which uses Stretch=Uniform). Outside the frame is darkened.
/// While Editing: drag inside to move, drag corners to resize (aspect kept for presets), drag edges in free mode.
/// </summary>
public sealed class CropOverlay : FrameworkElement
{
    public int SourceWidth { get; set; } = 1920;
    public int SourceHeight { get; set; } = 1080;
    /// <summary>[x, y, w, h] as fractions of the frame, or null = full frame.</summary>
    public double[]? Crop { get; set; }
    /// <summary>Width/height of the frame to keep, or null for free.</summary>
    public double? Aspect { get; set; }
    public bool Editing
    {
        get => _editing;
        set { _editing = value; IsHitTestVisible = value; InvalidateVisual(); }
    }
    bool _editing;

    /// <summary>The crop changed; true when the drag ended (time to record an undo step).</summary>
    public event Action<bool>? CropChanged;

    const double Handle = 12, MinSize = 32;
    enum Part { None, Move, TL, TR, BL, BR, L, R, T, B }
    Part _drag;
    Point _start;
    Rect _startRect;

    static readonly Brush DimEdit = Frozen(Color.FromArgb(140, 0, 0, 0));
    static readonly Brush DimView = Frozen(Color.FromArgb(215, 12, 12, 14));
    static readonly Pen Border = new(Frozen(Colors.White), 1.5);
    static readonly Pen Thirds = new(Frozen(Color.FromArgb(90, 255, 255, 255)), 1);
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public CropOverlay()
    {
        IsHitTestVisible = false;
        Border.Freeze();
        Thirds.Freeze();
    }

    Rect ImageRect()
    {
        double s = Math.Min(ActualWidth / SourceWidth, ActualHeight / SourceHeight);
        double w = SourceWidth * s, h = SourceHeight * s;
        return new Rect((ActualWidth - w) / 2, (ActualHeight - h) / 2, w, h);
    }

    Rect CropRect()
    {
        var img = ImageRect();
        if (Crop == null) return img;
        return new Rect(img.X + Crop[0] * img.Width, img.Y + Crop[1] * img.Height, Crop[2] * img.Width, Crop[3] * img.Height);
    }

    void SetCropRect(Rect r)
    {
        var img = ImageRect();
        Crop = new[] { (r.X - img.X) / img.Width, (r.Y - img.Y) / img.Height, r.Width / img.Width, r.Height / img.Height };
    }

    /// <summary>The largest centered frame with the given aspect (or the whole frame).</summary>
    public static double[]? Centered(double? aspect, int srcW, int srcH)
    {
        if (aspect == null) return null;
        double src = (double)srcW / srcH;
        return aspect < src
            ? new[] { (1 - aspect.Value / src) / 2, 0, aspect.Value / src, 1 }
            : new[] { 0, (1 - src / aspect.Value) / 2, 1, src / aspect.Value };
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (Crop == null && !Editing) return;
        var img = ImageRect();
        var r = CropRect();
        var dim = Editing ? DimEdit : DimView;
        dc.DrawRectangle(dim, null, new Rect(img.Left, img.Top, img.Width, Math.Max(0, r.Top - img.Top)));
        dc.DrawRectangle(dim, null, new Rect(img.Left, r.Bottom, img.Width, Math.Max(0, img.Bottom - r.Bottom)));
        dc.DrawRectangle(dim, null, new Rect(img.Left, r.Top, Math.Max(0, r.Left - img.Left), r.Height));
        dc.DrawRectangle(dim, null, new Rect(r.Right, r.Top, Math.Max(0, img.Right - r.Right), r.Height));
        if (!Editing) return;

        for (int i = 1; i < 3; i++)
        {
            dc.DrawLine(Thirds, new Point(r.Left + r.Width * i / 3, r.Top), new Point(r.Left + r.Width * i / 3, r.Bottom));
            dc.DrawLine(Thirds, new Point(r.Left, r.Top + r.Height * i / 3), new Point(r.Right, r.Top + r.Height * i / 3));
        }
        dc.DrawRectangle(null, Border, r);
        foreach (var p in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
            dc.DrawRectangle(Brushes.White, null, new Rect(p.X - Handle / 2, p.Y - Handle / 2, Handle, Handle));
        if (Aspect == null)
            foreach (var p in new[] { new Point(r.Left, r.Top + r.Height / 2), new Point(r.Right, r.Top + r.Height / 2), new Point(r.Left + r.Width / 2, r.Top), new Point(r.Left + r.Width / 2, r.Bottom) })
                dc.DrawRectangle(Brushes.White, null, new Rect(p.X - Handle / 3, p.Y - Handle / 3, Handle / 1.5, Handle / 1.5));
    }

    Part HitTest(Point p)
    {
        var r = CropRect();
        bool Near(Point a) => Math.Abs(p.X - a.X) <= Handle && Math.Abs(p.Y - a.Y) <= Handle;
        if (Near(r.TopLeft)) return Part.TL;
        if (Near(r.TopRight)) return Part.TR;
        if (Near(r.BottomLeft)) return Part.BL;
        if (Near(r.BottomRight)) return Part.BR;
        if (Aspect == null)
        {
            bool inY = p.Y > r.Top && p.Y < r.Bottom, inX = p.X > r.Left && p.X < r.Right;
            if (inY && Math.Abs(p.X - r.Left) <= Handle / 2) return Part.L;
            if (inY && Math.Abs(p.X - r.Right) <= Handle / 2) return Part.R;
            if (inX && Math.Abs(p.Y - r.Top) <= Handle / 2) return Part.T;
            if (inX && Math.Abs(p.Y - r.Bottom) <= Handle / 2) return Part.B;
        }
        return r.Contains(p) ? Part.Move : Part.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag == Part.None)
        {
            Cursor = HitTest(p) switch
            {
                Part.TL or Part.BR => Cursors.SizeNWSE,
                Part.TR or Part.BL => Cursors.SizeNESW,
                Part.L or Part.R => Cursors.SizeWE,
                Part.T or Part.B => Cursors.SizeNS,
                Part.Move => Cursors.SizeAll,
                _ => Cursors.Arrow,
            };
            return;
        }
        Apply(p);
        CropChanged?.Invoke(false);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        _drag = HitTest(p);
        if (_drag == Part.None) return;
        _start = p;
        _startRect = CropRect();
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag == Part.None) return;
        _drag = Part.None;
        ReleaseMouseCapture();
        CropChanged?.Invoke(true);
    }

    void Apply(Point p)
    {
        var img = ImageRect();
        var r = _startRect;
        double dx = p.X - _start.X, dy = p.Y - _start.Y;
        switch (_drag)
        {
            case Part.Move:
                r.X = Math.Clamp(r.X + dx, img.Left, img.Right - r.Width);
                r.Y = Math.Clamp(r.Y + dy, img.Top, img.Bottom - r.Height);
                break;
            case Part.L: { double x = Math.Clamp(r.Left + dx, img.Left, r.Right - MinSize); r = new Rect(x, r.Top, r.Right - x, r.Height); break; }
            case Part.R: { double x = Math.Clamp(r.Right + dx, r.Left + MinSize, img.Right); r = new Rect(r.Left, r.Top, x - r.Left, r.Height); break; }
            case Part.T: { double y = Math.Clamp(r.Top + dy, img.Top, r.Bottom - MinSize); r = new Rect(r.Left, y, r.Width, r.Bottom - y); break; }
            case Part.B: { double y = Math.Clamp(r.Bottom + dy, r.Top + MinSize, img.Bottom); r = new Rect(r.Left, r.Top, r.Width, y - r.Top); break; }
            default:
            {
                // Corner: the opposite corner stays put.
                bool left = _drag is Part.TL or Part.BL, top = _drag is Part.TL or Part.TR;
                var anchor = new Point(left ? r.Right : r.Left, top ? r.Bottom : r.Top);
                double maxW = left ? anchor.X - img.Left : img.Right - anchor.X;
                double maxH = top ? anchor.Y - img.Top : img.Bottom - anchor.Y;
                double w = Math.Clamp(Math.Abs(p.X - anchor.X), MinSize, maxW);
                double h = Math.Clamp(Math.Abs(p.Y - anchor.Y), MinSize, maxH);
                if (Aspect is double a)
                {
                    // The display keeps the source's proportions, so the aspect is the same in screen pixels.
                    w = Math.Max(w, h * a);
                    w = Math.Min(w, Math.Min(maxW, maxH * a));
                    h = w / a;
                }
                r = new Rect(left ? anchor.X - w : anchor.X, top ? anchor.Y - h : anchor.Y, w, h);
                break;
            }
        }
        SetCropRect(r);
    }
}
