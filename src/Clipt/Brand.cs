using System.Windows;
using System.Windows.Media;

namespace Clipt;

/// <summary>
/// Theme tokens (Theme.xaml, see BRAND.md) for code that draws by hand (timeline, crop overlay) or builds views in C#.
/// Never hardcode colours: take them from here.
/// </summary>
public static class Brand
{
    static object Res(string key) => Application.Current.Resources[key] ?? throw new KeyNotFoundException(key);

    /// <summary>Theme brush, e.g. "Accent", "Flare", "Dim".</summary>
    public static Brush Brush(string key) => (Brush)Res(key);

    /// <summary>Palette colour without the "C." prefix, e.g. "Ink950", "Volt".</summary>
    public static Color Color(string name) => (Color)Res("C." + name);

    /// <summary>Frozen brush of a palette colour at the given opacity (0..1).</summary>
    public static Brush Frozen(string name, double opacity = 1)
    {
        var c = Color(name);
        var b = new SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)Math.Round(255 * opacity), c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    public static Pen Pen(string name, double width, double opacity = 1)
    {
        var p = new Pen(Frozen(name, opacity), width);
        p.Freeze();
        return p;
    }

    public static Style Style(string key) => (Style)Res(key);

    /// <summary>Set once at start (App.LoadTheme). Light needs the logo with its tile: the bare glyph never sits on a light background.</summary>
    public static bool IsLight { get; set; }
    public static Uri Logo(int size) => Asset(IsLight ? $"clipt-{size}.png" : $"clipt-glyph-{size}.png");

    public static FontFamily Display => (FontFamily)Res("Display");
    public static FontFamily Ui => (FontFamily)Res("Ui");
    public static FontFamily Mono => (FontFamily)Res("Mono");

    public static Uri Asset(string file) => new($"pack://application:,,,/{file}");
}
