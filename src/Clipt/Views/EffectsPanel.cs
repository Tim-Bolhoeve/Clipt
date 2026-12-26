using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Clipt.Core;
using Clipt.Media;

namespace Clipt.Views;

/// <summary>
/// Effects of the selected pieces, right of the preview. Shows the values of the first one; a change goes to all of them
/// (picture settings to the pictures, sound settings to the sounds). Always takes the same room, so nothing jumps.
/// </summary>
public sealed class EffectsPanel : UserControl
{
    readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 0, 8) };
    readonly Button _reset = new() { Content = T("Reset", "Herstel"), ToolTip = T("Remove all effects from the selected pieces", "Alle effecten van de geselecteerde stukken weghalen"), Padding = new Thickness(8, 2, 8, 2), FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
    readonly Grid _pages = new();
    readonly List<(Button Tab, StackPanel Page)> _tabs = new();
    /// <summary>Puts the values of the selection in the controls.</summary>
    readonly List<Action> _show = new();
    readonly List<(FrameworkElement Row, bool Sound)> _rows = new();
    StackPanel _page = null!;
    List<ProjectItem> _pictures = new(), _sounds = new();
    bool _filling;
    /// <summary>The tab stays the same while Clipt is open.</summary>
    static int _tab;

    /// <summary>A value changed (many times during a drag).</summary>
    public event Action? Changed;
    public event Action<double>? SpeedPicked;
    /// <summary>Crossfade length (many times during a drag). The project decides how much is possible: call Refresh after it.</summary>
    public event Action<double>? CrossPicked;
    public event Action? ResetClicked;

    public EffectsPanel()
    {
        Page(T("Basic", "Basis"));
        Choice(T("Speed", "Snelheid"), null, new[] { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3, 4 }.Select(s => ($"{s:0.##}×", s)), i => i.Speed, null, v => SpeedPicked?.Invoke(v),
            T("Slow motion or faster. Everything after it moves along; the pitch of the sound changes too.", "Slow motion of sneller. Alles erna schuift mee; de toonhoogte van het geluid verandert mee."));
        Slider(T("Fade in", "Fade-in"), false, 0, 5, 0, i => i.FadeIn, (i, v) => i.FadeIn = v, Seconds);
        Slider(T("Fade out", "Fade-out"), false, 0, 5, 0, i => i.FadeOut, (i, v) => i.FadeOut = v, Seconds);
        Slider(T("Crossfade", "Overvloeien"), false, 0, 3, 0, i => i.Cross, null, Seconds, T("The piece before this one flows over into it, picture and sound. They must touch on the track.", "Het vorige stuk vloeit over in dit stuk, beeld en geluid. Ze moeten op het spoor aan elkaar vast zitten."), v => CrossPicked?.Invoke(v));
        Slider("Volume", true, 0, 200, 100, i => i.Volume * 100, (i, v) => i.Volume = v / 100, v => $"{v:0}%");
        Slider(T("Sound in", "Geluid in"), true, 0, 5, 0, i => i.FadeIn, (i, v) => i.FadeIn = v, Seconds, T("Fade-in of the sound", "Fade-in van het geluid"));
        Slider(T("Sound out", "Geluid uit"), true, 0, 5, 0, i => i.FadeOut, (i, v) => i.FadeOut = v, Seconds, T("Fade-out of the sound", "Fade-out van het geluid"));

        Page(T("Color", "Kleur"));
        Choice("Look", false, Effects.Looks.Select(l => (T(l.En, l.Nl), l.Key)), i => i.Look, (i, v) => i.Look = v);
        Slider(T("Brightness", "Helderheid"), false, -100, 100, 0, i => i.Brightness, (i, v) => i.Brightness = (int)v, Signed);
        Slider("Contrast", false, -100, 100, 0, i => i.Contrast, (i, v) => i.Contrast = (int)v, Signed);
        Slider(T("Saturation", "Verzadiging"), false, -100, 100, 0, i => i.Saturation, (i, v) => i.Saturation = (int)v, Signed);
        Choice(T("Fade color", "Fadekleur"), false, new[] { (T("Black", "Zwart"), false), (T("White", "Wit"), true) }, i => i.FadeWhite, (i, v) => i.FadeWhite = v);
        Switch(T("Vignette (dark corners)", "Vignet (donkere hoeken)"), i => i.Vignette, (i, v) => i.Vignette = v);
        Switch(T("Cinema bars", "Bioscoopbalken"), i => i.Bars, (i, v) => i.Bars = v);

        Page("Zoom");
        Slider("Zoom", false, 100, 400, 100, i => i.Zoom * 100, (i, v) => i.Zoom = v / 100, v => $"{v:0}%");
        Slider(T("Left/right", "Links/rechts"), false, -100, 100, 0, i => i.PanX, (i, v) => i.PanX = (int)v, Signed, T("Which part is in view when zoomed in", "Welk deel in beeld is als je bent ingezoomd"));
        Slider(T("Up/down", "Op/neer"), false, -100, 100, 0, i => i.PanY, (i, v) => i.PanY = (int)v, Signed, T("Which part is in view when zoomed in", "Welk deel in beeld is als je bent ingezoomd"));
        Switch(T("Mirror", "Spiegelen"), i => i.Mirror, (i, v) => i.Mirror = v);

        Page(T("Text", "Tekst"));
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 62, MaxLength = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, ToolTip = T("Shown over the whole piece. Cut the piece to show it shorter.", "Staat over het hele stuk. Knip het stuk om de tekst korter te tonen.") };
        box.TextChanged += (_, _) => Set(false, i => i.Text = box.Text);
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Keyboard.ClearFocus(); e.Handled = true; } };
        _show.Add(() => { string t = First(false)?.Text ?? ""; if (box.Text != t) box.Text = t; });
        Add(box, false);
        Choice(T("Place", "Plaats"), false, new[] { (T("Top", "Boven"), "top"), (T("Middle", "Midden"), "middle"), (T("Bottom", "Onder"), "bottom") }, i => i.TextPlace, (i, v) => i.TextPlace = v);
        Choice(T("Size", "Grootte"), false, new[] { (T("Small", "Klein"), 0), (T("Normal", "Normaal"), 1), (T("Large", "Groot"), 2) }, i => i.TextSize, (i, v) => i.TextSize = v);
        Choice(T("Color", "Kleur"), false, new[] { T("White", "Wit"), T("Yellow", "Geel"), T("Green", "Groen"), T("Blue", "Blauw"), T("Red", "Rood") }.Select((n, k) => (n, k)), i => i.TextColor, (i, v) => i.TextColor = v);

        var head = new DockPanel();
        DockPanel.SetDock(_reset, Dock.Right);
        head.Children.Add(_reset); head.Children.Add(_title);
        _reset.Click += (_, _) => ResetClicked?.Invoke();
        var tabs = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(-2, 0, -2, 8) };
        for (int k = 0; k < _tabs.Count; k++)
        {
            int n = k;
            _tabs[k].Tab.Click += (_, _) => { _tab = n; ShowTab(); };
            tabs.Children.Add(_tabs[k].Tab);
        }
        var all = new DockPanel();
        DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(tabs, Dock.Top);
        all.Children.Add(head); all.Children.Add(tabs);
        all.Children.Add(new ScrollViewer { Content = _pages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        Content = new Border { Child = all, Width = 262, Background = Brand.Brush("Panel"), CornerRadius = new CornerRadius(12), Padding = new Thickness(10), Margin = new Thickness(12, 0, 0, 0) };
        ShowTab();
        Show(new());
    }

    static string Seconds(double v) => v == 0 ? T("off", "uit") : $"{v:0.0} s";
    static string Signed(double v) => v == 0 ? "0" : $"{v:+0;−0}";
    ProjectItem? First(bool sound) => (sound ? _sounds : _pictures).FirstOrDefault();

    /// <summary>Dev check: opens a tab.</summary>
    internal void Open(int tab) { _tab = tab; ShowTab(); }

    /// <summary>Dev check: a change as if made with the controls.</summary>
    internal void SmokeSet(Action<ProjectItem> change) { Set(false, change); Refresh(); }

    void ShowTab()
    {
        for (int k = 0; k < _tabs.Count; k++)
        {
            _tabs[k].Page.Visibility = k == _tab ? Visibility.Visible : Visibility.Hidden;
            _tabs[k].Tab.Style = k == _tab ? Brand.Style("ActiveButton") : (Style)Application.Current.Resources[typeof(Button)];
        }
    }

    /// <summary>Shows these pieces (the picture pieces and the sound pieces of the selection).</summary>
    public void Show(List<(ProjectItem Item, bool Sound)> selection)
    {
        _pictures = selection.Where(s => !s.Sound).Select(s => s.Item).ToList();
        _sounds = selection.Where(s => s.Sound).Select(s => s.Item).ToList();
        int n = Math.Max(_pictures.Count, _sounds.Count);
        _title.Text = n == 0 ? T("Select a piece", "Selecteer een stuk") : n == 1 ? T("Effects", "Effecten") : T($"Effects · {n} pieces", $"Effecten · {n} stukken");
        _reset.IsEnabled = n > 0;
        foreach (var (row, sound) in _rows) { row.IsEnabled = (row.Tag != null ? n : sound ? _sounds.Count : _pictures.Count) > 0; row.Opacity = row.IsEnabled ? 1 : 0.4; }
        Refresh();
    }

    /// <summary>The same pieces, but their values changed.</summary>
    public void Refresh()
    {
        _filling = true;
        foreach (var a in _show) a();
        _filling = false;
    }

    void Set(bool sound, Action<ProjectItem> change)
    {
        if (_filling) return;
        foreach (var i in sound ? _sounds : _pictures) change(i);
        Changed?.Invoke();
    }

    // ---------- building ----------

    void Page(string name)
    {
        _page = new StackPanel();
        _pages.Children.Add(_page);
        _tabs.Add((new Button { Content = name, Padding = new Thickness(2, 4, 2, 4), Margin = new Thickness(2, 0, 2, 0), FontSize = 12 }, _page));
    }

    void Add(FrameworkElement row, bool? sound, string? tip = null)
    {
        row.Margin = new Thickness(0, 0, 6, 2);
        if (tip != null) row.ToolTip = tip;
        if (sound == null) row.Tag = "any"; // enabled for picture and sound
        _rows.Add((row, sound == true));
        _page.Children.Add(row);
    }

    static Grid Line(string label, UIElement control, UIElement? value = null)
    {
        var g = new Grid { MinHeight = 24, Background = Brushes.Transparent };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(value == null ? 0 : 42) });
        g.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(control, 1); g.Children.Add(control);
        if (value != null) { Grid.SetColumn(value, 2); g.Children.Add(value); }
        return g;
    }

    void Slider(string label, bool sound, double min, double max, double normal, Func<ProjectItem, double> get, Action<ProjectItem, double>? set, Func<double, string> text, string? tip = null, Action<double>? pick = null)
    {
        double step = max <= 10 ? 0.1 : 1;
        var s = new Slider { Minimum = min, Maximum = max, Value = normal, IsMoveToPointEnabled = true, Focusable = false, LargeChange = step, VerticalAlignment = VerticalAlignment.Center };
        if (sound) s.Foreground = Brand.Brush("Tide");
        var value = new TextBlock { FontSize = 12, FontFamily = Brand.Mono, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Foreground = Brand.Brush("Dim") };
        double Round(double v) => Math.Round(v / step) * step;
        s.ValueChanged += (_, _) => { value.Text = text(Round(s.Value)); if (_filling) return; if (pick != null) pick(Round(s.Value)); else Set(sound, i => set!(i, Round(s.Value))); };
        s.MouseRightButtonUp += (_, e) => { s.Value = normal; e.Handled = true; };
        _show.Add(() => { s.Value = First(sound) is { } i ? get(i) : normal; value.Text = text(Round(s.Value)); });
        string hint = T("Right-click = back to normal", "Rechtsklik = terug naar normaal");
        Add(Line(label, s, value), sound, tip == null ? hint : tip + ". " + hint + ".");
    }

    void Choice<V>(string label, bool? sound, IEnumerable<(string Name, V Value)> options, Func<ProjectItem, V> get, Action<ProjectItem, V>? set, Action<V>? pick = null, string? tip = null)
    {
        var list = options.ToList();
        var cb = new ComboBox { MinWidth = 0, FontSize = 12, Height = 30 };
        foreach (var o in list) cb.Items.Add(new ComboBoxItem { Content = o.Name });
        cb.SelectionChanged += (_, _) =>
        {
            if (_filling || cb.SelectedIndex < 0) return;
            var v = list[cb.SelectedIndex].Value;
            if (pick != null) pick(v); else Set(sound == true, i => set!(i, v));
        };
        int normal = Math.Max(0, list.FindIndex(o => Equals(o.Value, get(new ProjectItem()))));
        _show.Add(() => cb.SelectedIndex = (First(sound == true) ?? (sound == null ? First(true) : null)) is { } i ? list.FindIndex(o => Equals(o.Value, get(i))) : normal);
        Add(Line(label, cb), sound, tip);
    }

    void Switch(string label, Func<ProjectItem, bool> get, Action<ProjectItem, bool> set)
    {
        var c = new CheckBox { Content = label, Style = Brand.Style("Switch"), FontSize = 12, MinHeight = 24 };
        c.Click += (_, _) => Set(false, i => set(i, c.IsChecked == true));
        _show.Add(() => c.IsChecked = First(false) is { } i && get(i));
        Add(c, false);
    }
}
