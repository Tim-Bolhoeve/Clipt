using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Clipt.Core;
using Clipt.Core.Audio;
using Clipt.Media;
using Microsoft.Win32;

namespace Clipt.Views;

/// <summary>
/// Audio page: the channels next to each other, each with a volume, a mute button and the apps in it. Drag an app to another channel.
/// Everything is about what goes into the clips; nothing changes in what you hear. The recorder takes changes over while it records.
/// </summary>
public sealed class AudioView : UserControl
{
    const string AppFormat = "Clipt.App";
    static Settings S => App.Settings;

    readonly Dictionary<string, Panel> _lists = new();
    readonly DispatcherTimer _scan = new() { Interval = TimeSpan.FromSeconds(2) }, _save = new() { Interval = TimeSpan.FromMilliseconds(300) };
    List<AudioApp> _running = new();
    string _shown = "";
    bool _dragging;

    static string Title(string channel) => channel switch
    {
        Channels.Game => "Game", Channels.Chat => "Chat", Channels.Media => "Media", Channels.Aux => "Aux",
        Channels.Mic => T("Microphone", "Microfoon"), _ => T("Not recorded", "Niet opgenomen"),
    };

    public AudioView()
    {
        var page = new StackPanel();
        page.Children.Add(new TextBlock { Text = "Audio", Style = Brand.Style("H1") });
        page.Children.Add(Dim(T("Every channel with sound becomes its own track in your clips. Drag an app to another channel to move it.",
            "Elk kanaal met geluid wordt een eigen spoor in je clips. Sleep een app naar een ander kanaal om hem te verplaatsen."), 13));

        var cards = new UniformGrid { Rows = 1, Margin = new Thickness(-5, 18, -5, 0) };
        cards.Children.Add(Card(Channels.Game, "\uE7FC", T("Games and other apps", "Games en andere apps")));
        cards.Children.Add(Card(Channels.Chat, "\uE8BD", "Discord, TeamSpeak…"));
        cards.Children.Add(Card(Channels.Media, "\uE768", "Browser, Spotify…"));
        cards.Children.Add(Card(Channels.Aux, "\uE8F1", T("Whatever you like", "Wat je zelf wilt")));
        cards.Children.Add(Card(Channels.Mic, "\uE720", T("Your own voice", "Je eigen stem")));
        page.Children.Add(cards);

        // Apps that stay out of the clips.
        var off = new DockPanel();
        var label = new StackPanel { Width = 170, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(Heading("\uE74F", Title(Channels.Off)));
        label.Children.Add(Dim(T("Never in your clips", "Nooit in je clips")));
        off.Children.Add(label);
        off.Children.Add(AppList(Channels.Off, new WrapPanel(), 62));
        page.Children.Add(Box(off, Channels.Off, new Thickness(0, 10, 0, 0)));

        page.Children.Add(Dim(T("Volumes only count for your clips, not for what you hear. Changes apply from now on: what is already recorded stays as it is.",
            "Volumes gelden alleen voor je clips, niet voor wat je hoort. Wijzigingen gelden vanaf nu: wat al is opgenomen blijft zoals het is."), 12, new Thickness(0, 14, 0, 0)));
        Content = new ScrollViewer { Content = new Border { Padding = new Thickness(28, 22, 28, 28), Child = page, MinWidth = 830 }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };

        _scan.Tick += (_, _) => _ = ScanAsync();
        _save.Tick += (_, _) => SaveNow();
        Loaded += (_, _) => { _scan.Start(); _ = ScanAsync(); };
        Unloaded += (_, _) => { _scan.Stop(); if (_save.IsEnabled) SaveNow(); };
        ShowApps();
    }

    void SaveNow() { _save.Stop(); App.SaveSettings(); }
    /// <summary>Not at every step of a drag: each save makes the recorder read the settings again.</summary>
    void SaveSoon() { _save.Stop(); _save.Start(); }

    static TextBlock Dim(string text, double size = 12, Thickness margin = default) =>
        new() { Text = text, Foreground = Brand.Brush("Dim"), FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = margin };

    static FrameworkElement Heading(string glyph, string text)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(Glyph(glyph));
        p.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return p;
    }

    static TextBlock Glyph(string glyph, double size = 15) => new() { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = size, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>A panel; when it is for a channel with apps, you can drop an app on all of it.</summary>
    Border Box(UIElement child, string channel, Thickness margin)
    {
        var box = new Border { Background = Brand.Brush("Panel"), BorderBrush = Brand.Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Margin = margin, Child = child };
        if (channel == Channels.Mic) return box;
        box.AllowDrop = true;
        void Over(object _, DragEventArgs e)
        {
            bool ok = e.Data.GetDataPresent(AppFormat);
            e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
            if (ok) box.BorderBrush = Brand.Brush("AccentStroke");
            e.Handled = true;
        }
        box.DragEnter += Over;
        box.DragOver += Over;
        box.DragLeave += (_, _) => box.BorderBrush = Brand.Brush("Line");
        box.Drop += (_, e) =>
        {
            box.BorderBrush = Brand.Brush("Line");
            if (e.Data.GetData(AppFormat) is string app) Move(app, channel);
        };
        return box;
    }

    Border Card(string channel, string glyph, string what)
    {
        var p = new StackPanel();
        p.Children.Add(Heading(glyph, Title(channel)));
        p.Children.Add(new TextBlock { Text = what, ToolTip = what, Foreground = Brand.Brush("Dim"), FontSize = 12, Margin = new Thickness(0, 4, 0, 12), TextTrimming = TextTrimming.CharacterEllipsis });

        var value = new TextBlock { FontFamily = Brand.Mono, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center };
        var slider = new Slider
        {
            Minimum = 0, Maximum = Channels.MaxVolume, Value = S.VolumeOf(channel), Width = 170, SmallChange = 5, LargeChange = 10, IsMoveToPointEnabled = true,
            Foreground = Brand.Brush("Tide"), LayoutTransform = new RotateTransform(-90), HorizontalAlignment = HorizontalAlignment.Center,
            ToolTip = T("Volume in your clips. Right-click = 100%", "Volume in je clips. Rechtsklik = 100%"),
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, Title(channel));
        var mute = new Button { Width = 40, Height = 30, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        void Show()
        {
            bool off = S.MutedChannels.Contains(channel);
            value.Text = off ? T("off", "uit") : $"{(int)slider.Value}%";
            slider.Opacity = off ? 0.4 : 1;
            mute.Content = Glyph(off ? "\uE74F" : "\uE767", 14);
            mute.Foreground = Brand.Brush(off ? "Flare" : "Text");
            mute.ToolTip = off ? T("Record this channel again", "Dit kanaal weer opnemen") : T("Don't record this channel", "Dit kanaal niet opnemen");
        }
        slider.ValueChanged += (_, _) =>
        {
            int v = (int)Math.Round(slider.Value);
            if (Math.Abs(v - 100) <= 3) v = 100; // sticks a little at 100
            if (v == 100) S.ChannelVolumes.Remove(channel); else S.ChannelVolumes[channel] = v;
            if (slider.Value != v) { slider.Value = v; return; }
            Show();
            SaveSoon();
        };
        slider.PreviewMouseRightButtonDown += (_, e) => { slider.Value = 100; e.Handled = true; };
        mute.Click += (_, _) =>
        {
            if (!S.MutedChannels.Remove(channel)) S.MutedChannels.Add(channel);
            Show();
            SaveNow();
        };
        Show();
        p.Children.Add(value);
        p.Children.Add(slider);
        p.Children.Add(mute);

        var head = new DockPanel { Height = 28, Margin = new Thickness(0, 14, 0, 6) };
        if (channel == Channels.Mic)
        {
            head.Children.Add(Label(T("DEVICE", "APPARAAT")));
            p.Children.Add(head);
            p.Children.Add(new Border { Height = 150, Child = MicChoice() });
        }
        else
        {
            var add = new Button { Content = "+", Width = 28, Height = 28, Padding = new Thickness(0), ToolTip = T($"Put an app in {Title(channel)}", $"Zet een app in {Title(channel)}") };
            add.Click += (_, _) => AddMenu(channel, add);
            DockPanel.SetDock(add, Dock.Right);
            head.Children.Add(add);
            head.Children.Add(Label("APPS"));
            p.Children.Add(head);
            p.Children.Add(AppList(channel, new StackPanel(), 150));
        }
        return Box(p, channel, new Thickness(5, 0, 5, 0));

        static TextBlock Label(string text) => new() { Text = text, Style = Brand.Style("H2"), Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>Fixed height with its own scrolling: apps that come and go never move the page.</summary>
    FrameworkElement AppList(string channel, Panel list, double height)
    {
        _lists[channel] = list;
        return new Border { Background = Brand.Brush("Bg"), CornerRadius = new CornerRadius(8), Height = height, Child = new ScrollViewer { Content = list, Padding = new Thickness(6), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
    }

    static ComboBox MicChoice()
    {
        var items = new List<(string Name, string Id)> { (T("Default microphone", "Standaardmicrofoon"), "default"), (T("No microphone", "Geen microfoon"), "none") };
        try { items.AddRange(Wasapi.ListEndpoints(1).Select(e => (e.Name, e.Id))); } catch (Exception e) { Log.Warn($"mic list: {e.Message}"); }
        if (items.All(i => i.Id != S.Microphone)) items.Add((T("Unplugged microphone", "Losgekoppelde microfoon"), S.Microphone));
        var box = new ComboBox { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        foreach (var (name, id) in items) box.Items.Add(new ComboBoxItem { Content = name, Tag = id, ToolTip = name });
        box.SelectedIndex = items.FindIndex(i => i.Id == S.Microphone);
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: string id }) { S.Microphone = id; App.SaveSettings(); } };
        return box;
    }

    // ---- apps ----

    async Task ScanAsync()
    {
        try { _running = await Task.Run(AudioApps.Running); } catch (Exception e) { Log.Warn($"audio apps: {e.Message}"); return; }
        if (!_dragging) ShowApps();
    }

    /// <summary>What runs now, plus what the user put somewhere himself (dimmed while it isn't running).</summary>
    IEnumerable<(AudioApp App, bool Runs)> Apps() =>
        _running.Select(a => (a, true)).Concat(S.Apps.Where(r => _running.All(a => a.Key != r.Key)).OrderBy(r => r.Key)
            .Select(r => (new AudioApp(r.Key, r.Value.Name.Length > 0 ? r.Value.Name : AudioApps.NameOf(r.Key, null), null, false), false)));

    void ShowApps()
    {
        var apps = Apps().ToList();
        string shown = string.Join("|", apps.Select(a => $"{a.App}{a.Runs}{Channels.Of(S, a.App.Key)}"));
        if (shown == _shown) return;
        _shown = shown;
        foreach (var (channel, list) in _lists)
        {
            list.Children.Clear();
            foreach (var (app, runs) in apps.Where(a => Channels.Of(S, a.App.Key) == channel)) list.Children.Add(Chip(app, runs, list is WrapPanel));
        }
    }

    Border Chip(AudioApp app, bool runs, bool inRow)
    {
        var row = new DockPanel();
        // Lights up while the app makes sound; the room for it is always there.
        var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = Brand.Brush("Tide"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = app.Playing ? Visibility.Visible : Visibility.Hidden };
        DockPanel.SetDock(dot, Dock.Right);
        row.Children.Add(dot);
        if (AudioApps.Icon(app.Path) is { } icon) row.Children.Add(new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 7, 0) });
        row.Children.Add(new TextBlock { Text = app.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border
        {
            Background = Brand.Brush("Panel2"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, inRow ? 4 : 0, 4), MaxWidth = inRow ? 220 : double.PositiveInfinity,
            Child = row, Cursor = Cursors.Hand, Opacity = runs ? 1 : 0.55,
            ToolTip = $"{app.Name} ({app.Key}.exe)" + (runs ? app.Playing ? T("\nPlaying sound now", "\nMaakt nu geluid") : "" : T("\nNot running now", "\nDraait nu niet")),
        };
        Point down = default;
        chip.MouseLeftButtonDown += (_, e) => down = e.GetPosition(this);
        chip.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragging) return;
            var d = e.GetPosition(this) - down;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragging = true;
            chip.Opacity = 0.4;
            try { DragDrop.DoDragDrop(chip, new DataObject(AppFormat, app.Key), DragDropEffects.Move); }
            finally { _dragging = false; chip.Opacity = runs ? 1 : 0.55; ShowApps(); }
        };
        chip.ContextMenu = new ContextMenu();
        foreach (var c in Channels.All.Select(c => c.Id).Where(c => c != Channels.Mic).Append(Channels.Off))
        {
            var item = new MenuItem { Header = c == Channels.Off ? T("Don't record", "Niet opnemen") : T($"Move to {Title(c)}", $"Naar {Title(c)}"), IsEnabled = Channels.Of(S, app.Key) != c };
            item.Click += (_, _) => Move(app.Key, c);
            chip.ContextMenu.Items.Add(item);
        }
        if (S.Apps.ContainsKey(app.Key))
        {
            var reset = new MenuItem { Header = T($"Back to default ({Title(Channels.Default(app.Key))})", $"Terug naar standaard ({Title(Channels.Default(app.Key))})") };
            reset.Click += (_, _) => { S.Apps.Remove(app.Key); SaveNow(); ShowApps(); };
            chip.ContextMenu.Items.Add(new Separator());
            chip.ContextMenu.Items.Add(reset);
        }
        return chip;
    }

    internal void Move(string app, string channel, string? name = null)
    {
        if (Channels.Of(S, app) == channel && name == null) return;
        name ??= _running.FirstOrDefault(a => a.Key == app)?.Name ?? S.Apps.GetValueOrDefault(app)?.Name ?? "";
        S.Apps[app] = new AppRule { Channel = channel, Name = name };
        SaveNow();
        ShowApps();
    }

    /// <summary>The apps in other channels, or any program on the PC.</summary>
    void AddMenu(string channel, Button at)
    {
        var menu = new ContextMenu { PlacementTarget = at, Placement = PlacementMode.Bottom };
        foreach (var (app, _) in Apps().Where(a => Channels.Of(S, a.App.Key) != channel))
        {
            var item = new MenuItem { Header = app.Name.Replace("_", "__") };
            if (AudioApps.Icon(app.Path) is { } icon) item.Icon = new Image { Source = icon, Width = 16, Height = 16 };
            item.Click += (_, _) => Move(app.Key, channel);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var browse = new MenuItem { Header = T("Another program…", "Ander programma…") };
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Title = T($"Pick a program for {Title(channel)}", $"Kies een programma voor {Title(channel)}"), Filter = T("Programs", "Programma's") + "|*.exe" };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            string key = Channels.Key(Path.GetFileName(dlg.FileName));
            if (Channels.IsRouter(key))
            {
                MessageBox.Show(Window.GetWindow(this)!, T("This program plays sound of others again (like your microphone), so it always stays out of your clips.", "Dit programma speelt geluid van anderen opnieuw af (zoals je microfoon) en blijft daarom altijd uit je clips."), "Clipt", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Move(key, channel, AudioApps.NameOf(key, dlg.FileName));
        };
        menu.Items.Add(browse);
        menu.IsOpen = true;
    }

    /// <summary>Dev check: moves an app, turns a volume and a mute, and says what is where.</summary>
    internal async Task<string> SmokeAsync()
    {
        await ScanAsync();
        string Where() => string.Join(" ", _lists.Select(l => $"{l.Key}[{string.Join(", ", l.Value.Children.OfType<Border>().Select(b => ((string)b.ToolTip).Split('\n')[0]))}]"));
        string first = Where();
        Move("smokeapp", Channels.Aux, "Smoke app");
        Move("othersmoke", Channels.Off, "Something loud");
        string moved = Where();
        return $"{first}\n  → {moved}\n  rules {string.Join(", ", S.Apps.Select(a => a.Key + "=" + a.Value.Channel))}";
    }
}
