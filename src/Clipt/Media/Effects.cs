using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clipt.Media;

/// <summary>
/// The picture effects of a piece, made so that the preview and the export always look the same: colours are one matrix
/// (applied directly, or written as a LUT for ffmpeg), and text, vignette and bars are one transparent picture on top.
/// </summary>
public static class Effects
{
    /// <summary>Ready-made looks: key (stored in the project), name.</summary>
    public static readonly (string Key, string En, string Nl)[] Looks =
    {
        ("", "None", "Geen"), ("vivid", "Vivid", "Levendig"), ("film", "Film", "Film"), ("warm", "Warm", "Warm"), ("cool", "Cool", "Koel"),
        ("faded", "Faded", "Verbleekt"), ("retro", "Retro", "Retro"), ("bw", "Black and white", "Zwart-wit"),
    };

    // ---------- colour ----------

    /// <summary>3 rows (R, G, B) of 4: factors for r, g, b and an offset; values 0..1. Null = colours stay as they are.</summary>
    public static float[]? Colors(ProjectItem i)
    {
        if (i.Look.Length == 0 && i.Brightness == 0 && i.Contrast == 0 && i.Saturation == 0) return null;
        var m = i.Look switch
        {
            "vivid" => Then(Saturate(1.4f), Contrast(1.1f)),
            "film" => Then(Then(Saturate(0.85f), Contrast(1.14f)), Gain(1.03f, 1, 0.96f, 0, 0.005f, 0.025f)),
            "warm" => Gain(1.1f, 1.02f, 0.86f),
            "cool" => Gain(0.88f, 1, 1.12f),
            "faded" => Then(Saturate(0.75f), Then(Contrast(0.8f), Gain(1, 1, 1, 0.05f, 0.05f, 0.06f))),
            "retro" => Then(Saturate(0.35f), Gain(1.08f, 0.98f, 0.8f, 0.04f, 0.02f, 0)),
            "bw" => Saturate(0),
            _ => Gain(1, 1, 1),
        };
        m = Then(m, Saturate(1 + i.Saturation / 100f));
        m = Then(m, Contrast(1 + i.Contrast / 100f * 0.75f));
        float b = i.Brightness / 100f * 0.35f;
        return Then(m, Gain(1, 1, 1, b, b, b));
    }

    static float[] Gain(float r, float g, float b, float r0 = 0, float g0 = 0, float b0 = 0) => new[] { r, 0, 0, r0, 0, g, 0, g0, 0, 0, b, b0 };
    static float[] Contrast(float c) { float o = 0.5f * (1 - c); return Gain(c, c, c, o, o, o); }

    static float[] Saturate(float s)
    {
        float r = 0.2126f * (1 - s), g = 0.7152f * (1 - s), b = 0.0722f * (1 - s);
        return new[] { r + s, g, b, 0, r, g + s, b, 0, r, g, b + s, 0 };
    }

    /// <summary>First a, then b.</summary>
    static float[] Then(float[] a, float[] b)
    {
        var m = new float[12];
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 4; c++)
                m[r * 4 + c] = b[r * 4] * a[c] + b[r * 4 + 1] * a[4 + c] + b[r * 4 + 2] * a[8 + c] + (c == 3 ? b[r * 4 + 3] : 0);
        return m;
    }

    /// <summary>The matrix as a .cube file for ffmpeg's lut3d.</summary>
    public static string Cube(float[] m)
    {
        const int n = 33;
        var s = new StringBuilder($"LUT_3D_SIZE {n}\n");
        for (int b = 0; b < n; b++) for (int g = 0; g < n; g++) for (int r = 0; r < n; r++)
        {
            for (int k = 0; k < 12; k += 4)
            {
                float v = (m[k] * r + m[k + 1] * g + m[k + 2] * b) / (n - 1) + m[k + 3];
                s.Append(Math.Clamp(v, 0, 1).ToString("0.#####", CultureInfo.InvariantCulture)).Append(k < 8 ? ' ' : '\n');
            }
        }
        return s.ToString();
    }

    // ---------- text, vignette, bars ----------

    /// <summary>Everything the overlay depends on; "" = this piece has none.</summary>
    public static string OverlayKey(ProjectItem i, int w, int h)
    {
        bool text = !string.IsNullOrWhiteSpace(i.Text);
        if (!text && !i.Vignette && !i.Bars) return "";
        return $"{w}x{h}|{i.Vignette}|{i.Bars}|" + (text ? $"{i.TextPlace}|{i.TextSize}|{i.TextColor}|{i.Text}" : "");
    }

    static readonly double[] TextHeights = { 0.055, 0.085, 0.14 };

    /// <summary>Draws the overlay (transparent, premultiplied). Needs an STA thread; the result is frozen.</summary>
    public static BitmapSource Overlay(ProjectItem i, int w, int h)
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            if (i.Vignette)
            {
                var g = new RadialGradientBrush { RadiusX = 0.75, RadiusY = 0.75 };
                g.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.45));
                g.GradientStops.Add(new GradientStop(Color.FromArgb(90, 0, 0, 0), 0.75));
                g.GradientStops.Add(new GradientStop(Color.FromArgb(210, 0, 0, 0), 1));
                dc.DrawRectangle(g, null, new Rect(0, 0, w, h));
            }
            double bar = i.Bars ? Math.Max(0, Math.Round((h - w / 2.39) / 2)) : 0;
            if (bar > 0)
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, w, bar));
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, h - bar, w, bar));
            }
            if (!string.IsNullOrWhiteSpace(i.Text))
            {
                double size = h * TextHeights[Math.Clamp(i.TextSize, 0, 2)];
                // Part of the video, not of Clipt's own UI: a font that every Windows has.
                var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var ft = new FormattedText(i.Text.Trim(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, Brushes.White, 1)
                { MaxTextWidth = w * 0.88, MaxTextHeight = h * 0.9, TextAlignment = TextAlignment.Center, Trimming = TextTrimming.CharacterEllipsis };
                double edge = bar + h * 0.06;
                double y = i.TextPlace switch { "top" => edge, "middle" => (h - ft.Height) / 2, _ => h - edge - ft.Height };
                var shape = ft.BuildGeometry(new Point(w * 0.06, y));
                var outline = new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), size * 0.13) { LineJoin = PenLineJoin.Round };
                dc.DrawGeometry(null, outline, shape);
                dc.DrawGeometry(new SolidColorBrush(TextColors[Math.Clamp(i.TextColor, 0, TextColors.Length - 1)]), null, shape);
            }
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>White, yellow, green, blue, red (same order as the names in the effects panel).</summary>
    static readonly Color[] TextColors = { Color.FromRgb(255, 255, 255), Color.FromRgb(255, 221, 51), Color.FromRgb(120, 230, 90), Color.FromRgb(90, 190, 255), Color.FromRgb(255, 80, 90) };

    // ---------- preview ----------

    /// <summary>What the preview needs per piece, made once per change.</summary>
    public sealed record Prepared(float[]? Colors, byte[]? Overlay);

    /// <summary>Crossfade: to = from × (1 − mix) + to × mix.</summary>
    public static void Blend(byte[] from, byte[] to, double mix)
    {
        int k = (int)Math.Round(Math.Clamp(mix, 0, 1) * 256);
        const int strips = 8;
        Parallel.For(0, strips, s =>
        {
            for (int i = to.Length / strips * s, end = s == strips - 1 ? to.Length : to.Length / strips * (s + 1); i < end; i++) to[i] = (byte)((from[i] * (256 - k) + to[i] * k) >> 8);
        });
    }

    /// <summary>
    /// One preview frame (BGRA): the source fitted into the canvas, zoomed, coloured, with the overlay and the fade.
    /// The canvas is a cw×ch rectangle in the middle of the W×H output.
    /// </summary>
    public static unsafe void Compose(byte[] src, int sw, int sh, byte[] dst, int W, int H, int cw, int ch, ProjectItem i, Prepared fx, double opacity)
    {
        int left = (W - cw) / 2, top = (H - ch) / 2;
        if (cw < W || ch < H) Array.Clear(dst);
        double z = Math.Max(1, i.Zoom), fit = Math.Min((double)cw / sw, (double)ch / sh), step = 1 / (z * fit);
        double sx0 = ((cw - cw / z) * (i.PanX + 100) / 200 - (cw - sw * fit) / 2) / fit, sy0 = ((ch - ch / z) * (i.PanY + 100) / 200 - (ch - sh * fit) / 2) / fit;
        bool direct = Math.Abs(step - 1) < 1e-6 && !i.Mirror;
        int dx = (cw - sw) / 2; // direct only

        // Source column (and 0..256 to the next) for every canvas column; -1 = outside the picture.
        int[]? xs = null, xf = null;
        if (!direct)
        {
            xs = new int[cw]; xf = new int[cw];
            for (int x = 0; x < cw; x++)
            {
                double s = sx0 + ((i.Mirror ? cw - 1 - x : x) + 0.5) * step - 0.5;
                if (s < -0.5 || s > sw - 0.5) { xs[x] = -1; continue; }
                s = Math.Clamp(s, 0, sw - 1.001);
                xs[x] = (int)s; xf[x] = (int)((s - (int)s) * 256);
            }
        }
        int[]? m = fx.Colors?.Select((c, k) => (int)Math.Round(k % 4 == 3 ? c * 255 * 1024 + 512 : c * 1024)).ToArray();
        int alpha = (int)Math.Round(Math.Clamp(opacity, 0, 1) * 256), add = i.FadeWhite ? 255 * (256 - alpha) : 0;
        var overlay = fx.Overlay;

        void Line(int y)
        {
            fixed (byte* s0 = src, d0 = dst, o0 = overlay)
            {
                byte* d = d0 + ((top + y) * W + left) * 4;
                double sy = sy0 + (y + 0.5) * step - 0.5;
                if (sy < -0.5 || sy > sh - 0.5) new Span<byte>(d, cw * 4).Clear();
                else if (direct)
                {
                    if (dx > 0) new Span<byte>(d, cw * 4).Clear();
                    Buffer.MemoryCopy(s0 + (int)Math.Round(sy) * sw * 4, d + dx * 4, sw * 4, sw * 4);
                }
                else
                {
                    sy = Math.Clamp(sy, 0, sh - 1.001);
                    int yi = (int)sy, fy = (int)((sy - yi) * 256);
                    byte* a = s0 + yi * sw * 4, b = a + sw * 4;
                    for (int x = 0; x < cw; x++)
                    {
                        int xi = xs![x];
                        if (xi < 0) { *(uint*)(d + x * 4) = 0; continue; }
                        int fx1 = xf![x], fx0 = 256 - fx1;
                        byte* p = a + xi * 4, q = b + xi * 4;
                        for (int c = 0; c < 3; c++)
                            d[x * 4 + c] = (byte)(((p[c] * fx0 + p[c + 4] * fx1) * (256 - fy) + (q[c] * fx0 + q[c + 4] * fx1) * fy) >> 16);
                    }
                }
                if (m != null)
                    for (byte* p = d, end = d + cw * 4; p < end; p += 4)
                    {
                        int b = p[0], g = p[1], r = p[2];
                        p[2] = (byte)Math.Clamp((m[0] * r + m[1] * g + m[2] * b + m[3]) >> 10, 0, 255);
                        p[1] = (byte)Math.Clamp((m[4] * r + m[5] * g + m[6] * b + m[7]) >> 10, 0, 255);
                        p[0] = (byte)Math.Clamp((m[8] * r + m[9] * g + m[10] * b + m[11]) >> 10, 0, 255);
                    }
                if (overlay != null)
                {
                    byte* o = o0 + y * cw * 4;
                    for (int x = 0; x < cw * 4; x += 4)
                    {
                        int keep = 255 - o[x + 3];
                        if (keep == 255) continue;
                        for (int c = 0; c < 3; c++) d[x + c] = (byte)Math.Min(255, o[x + c] + (d[x + c] * keep + 127) / 255);
                    }
                }
                if (alpha < 256)
                    for (int x = 0; x < cw * 4; x += 4)
                        for (int c = 0; c < 3; c++) d[x + c] = (byte)((d[x + c] * alpha + add) >> 8);
            }
        }

        if (direct && m == null && overlay == null && alpha == 256) { for (int y = 0; y < ch; y++) Line(y); return; }
        const int strips = 8;
        Parallel.For(0, strips, k => { for (int y = ch * k / strips; y < ch * (k + 1) / strips; y++) Line(y); });
    }
}
