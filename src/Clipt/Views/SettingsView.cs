using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Clipt.Core;
using Microsoft.Win32;

namespace Clipt.Views;

/// <summary>Settings page. Every change is written to settings.json right away; the recorder picks it up by itself.</summary>
public sealed class SettingsView : UserControl
{
    readonly StackPanel _rows = new() { MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
    static Settings S => App.Settings;

    public SettingsView()
    {
        _rows.Children.Add(new TextBlock { Text = T("Settings", "Instellingen"), Style = (Style)FindResource("H1") });
        _rows.Children.Add(new TextBlock { Text = T("Changes are saved right away.", "Wijzigingen worden direct opgeslagen."), Foreground = (Brush)FindResource("Dim") });

        Section(T("RECORDING", "OPNAME"));
        var monitors = Monitors();
        Row(T("Screen", "Scherm"), Choice(new[] { (T("Main screen", "Hoofdscherm"), "primary") }.Concat(monitors), S.Monitor, v => S.Monitor = v));
        Row(T("Resolution", "Resolutie"), Choice(new[] { ("720p", 720), ("1080p", 1080), ("1440p", 1440), ("2160p (4K)", 2160) }, S.Height, v => S.Height = v));
        Row(T("Aspect ratio", "Beeldverhouding"), Choice(new[] { ("16:9", "16:9"), ("21:9", "21:9"), ("4:3", "4:3"), ("1:1", "1:1"), (T("Same as screen", "Zoals het scherm"), "native") }, S.Aspect, v => S.Aspect = v));
        Row("Framerate", Choice(new[] { ("30 fps", 30), ("60 fps", 60), ("120 fps", 120), ("144 fps", 144) }, S.Fps, v => S.Fps = v));
        Row("Bitrate", Choice(new[] { (T("Automatic (recommended)", "Automatisch (aanbevolen)"), 0) }.Concat(new[] { 10, 15, 20, 30, 40, 50, 80 }.Select(m => ($"{m} Mbps", m))), S.BitrateMbps, v => S.BitrateMbps = v),
            T("Automatic = 20 Mbps at 1080p60.", "Automatisch = 20 Mbps bij 1080p60."));
        Row("Encoder", Choice(new[] { (T("Automatic", "Automatisch"), "auto"), ("NVIDIA (NVENC)", "h264_nvenc"), ("AMD (AMF)", "h264_amf") }, S.Encoder, v => S.Encoder = v));
        Row(T("Seconds before", "Seconden terug"), Choice(new[] { 15, 30, 45, 60, 90, 120, 180, 300 }.Select(n => ($"{n} s", n)), S.SecondsBack, v => S.SecondsBack = v),
            T("How many seconds before the hotkey go into the clip.", "Hoeveel seconden vóór de sneltoets in de clip komen."));
        Row(T("Seconds after hotkey", "Seconden na sneltoets"), Choice(Enumerable.Range(0, 11).Select(n => ($"{n} s", n)), S.SecondsAfter, v => S.SecondsAfter = v));
        Row(null, Switch(T("Record mouse cursor", "Muiscursor opnemen"), S.RecordCursor, v => S.RecordCursor = v));

        Section(T("STATS IN YOUR CLIPS", "STATISTIEKEN IN JE CLIPS"));
        // Off = the recorder counts and measures nothing, so the warning belongs to switching it on.
        string warning = T("This may increase Clipt's resource usage and affect your FPS.", "Dit kan ervoor zorgen dat Clipt meer van je pc vraagt en kan invloed hebben op je fps.");
        var corner = Choice(new[] { (T("Top left", "Linksboven"), "tl"), (T("Top right", "Rechtsboven"), "tr"), (T("Bottom left", "Linksonder"), "bl"), (T("Bottom right", "Rechtsonder"), "br") }, S.StatsCorner, v => S.StatsCorner = v);
        void Stats() => corner.Opacity = (corner.IsEnabled = S.ShowFps || S.ShowHardware) ? 1 : 0.45;
        Stats();
        Row(null, Switch(T("Capture fps", "Fps opnemen"), S.ShowFps, v => { S.ShowFps = v; Stats(); }));
        Warning(warning, T("Note: the fps shown is never higher than the refresh rate (Hz) of your screen. On a 144 Hz screen it stops at 144, even if your game runs faster.\nCounts everything that moves on the recorded screen.",
              "Let op: de getoonde fps is nooit hoger dan de verversingssnelheid (Hz) van je scherm. Op een 144 Hz-scherm stopt hij bij 144, ook als je game sneller draait.\nTelt alles wat beweegt op het opgenomen scherm."));
        Row(null, Switch(T("Capture hardware statistics", "Hardwarestatistieken opnemen"), S.ShowHardware, v => { S.ShowHardware = v; Stats(); }));
        Warning(warning, T("Processor, graphics card (with temperature) and memory.", "Processor, videokaart (met temperatuur) en geheugen."));
        Row(T("Place in the clip", "Plek in de clip"), corner, T("Only visible in your clips, not on your screen while you play.", "Alleen te zien in je clips, niet op je scherm terwijl je speelt."));

        Section(T("HOTKEY", "SNELTOETS"));
        Row(T("Save clip", "Clip opslaan"), HotkeyBox(), T("Click the box and press the new combination (e.g. Alt+Z). Esc = cancel.", "Klik in het vak en druk de nieuwe combinatie (bijv. Alt+Z). Esc = annuleren."));

        Section("AUDIO");
        var audio = new Button { Content = T("Open Audio", "Audio openen") };
        audio.Click += (_, _) => (Window.GetWindow(this) as MainWindow)?.ShowAudio();
        Row(T("Microphone and channels", "Microfoon en kanalen"), audio, T("Which app goes into which track of your clips, volumes and your microphone.", "Welke app in welk spoor van je clips komt, volumes en je microfoon."));

        Section(T("CLIPS AND EXPORT", "CLIPS EN EXPORT"));
        var folder = new TextBlock { Text = S.MainFolder, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var change = new Button { Content = T("Change…", "Wijzigen…") };
        change.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = T("Main folder for Clipt", "Hoofdmap voor Clipt"), InitialDirectory = Directory.Exists(S.MainFolder) ? S.MainFolder : "" };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            string oldClips = S.ClipsFolder;
            S.MainFolder = dlg.FolderName;
            folder.Text = S.MainFolder;
            App.SaveSettings();
            _ = OfferMoveAsync(oldClips, S.ClipsFolder);
        };
        var fp = new StackPanel { Orientation = Orientation.Horizontal };
        fp.Children.Add(folder);
        fp.Children.Add(change);
        Row(T("Main folder", "Hoofdmap"), fp, T("Clips go into <main folder>\\Clipt\\<game>.", "Clips komen in <hoofdmap>\\Clipt\\<game>."));
        Row(T("Default export", "Standaard export"), Choice(new[] { (T("Original", "Origineel"), "original"), (T("Small (size limit)", "Klein (groottelimiet)"), "small") }, S.DefaultExport, v => S.DefaultExport = v));
        Row(T("Size limit", "Groottelimiet"), NumberBox(S.SizeLimitMB, 1, Settings.MaxSizeLimitMB, "MB", v => S.SizeLimitMB = v),
            T($"Used by the small export buttons. Discord allows {Settings.DiscordFreeMB} MB without Nitro; if that ever changes, type the new limit here.",
              $"Geldt voor de knoppen voor de kleine export. Discord staat {Settings.DiscordFreeMB} MB toe zonder Nitro; verandert dat ooit, typ dan hier de nieuwe limiet."));
        Row(null, Switch(T("Copy to clipboard after export", "Na export op klembord zetten"), S.ClipboardAfterExport, v => S.ClipboardAfterExport = v));
        Row(null, Switch(T("Sound when a clip is saved", "Geluidje bij opslaan clip"), S.ClipSound, v => S.ClipSound = v));

        Section(T("STORAGE", "OPSLAG"));
        long used = ClipStorage.TotalBytes(S.ClipsFolder);
        Row(T("Max. clip storage", "Max. opslag clips"), Choice(new[] { (T("Unlimited", "Onbeperkt"), 0) }.Concat(new[] { 10, 25, 50, 100, 200, 500 }.Select(n => ($"{n} GB", n))), S.MaxStorageGB, v => S.MaxStorageGB = v),
            T($"In use now: {ClipStorage.FormatBytes(used)}. Above the limit you get a notification.", $"Nu in gebruik: {ClipStorage.FormatBytes(used)}. Daarboven krijg je een melding."));
        var auto = new CheckBox { Content = T("Delete the oldest clips automatically above the limit (favorites ★ and clips in the video editor always stay)", "Oudste clips automatisch verwijderen boven de limiet (favorieten ★ en clips in de video-editor blijven altijd)"), IsChecked = S.AutoCleanup, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 4, 0, 4) };
        auto.Click += (_, _) =>
        {
            if (auto.IsChecked == true && MessageBox.Show(Window.GetWindow(this)!,
                    T("Clips above the limit are then deleted for good (not to the recycle bin), oldest first.\nGive clips you want to keep a star ★. Clips in the video editor stay too.\n\nTurn on?",
                      "Clips boven de limiet worden dan definitief verwijderd (niet naar de prullenbak), de oudste eerst.\nGeef clips die je wilt houden een ster ★. Clips in de video-editor blijven ook staan.\n\nAanzetten?"),
                    T("Automatic cleanup", "Automatisch opruimen"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                auto.IsChecked = false;
                return;
            }
            S.AutoCleanup = auto.IsChecked == true;
            App.SaveSettings();
        };
        Row(null, auto);

        Section(T("APPEARANCE", "UITERLIJK"));
        // Language and colours are fixed per window process: reopen the window on this page (after the save that follows).
        Row("Language / Taal", Choice(new[] { ("English", "en"), ("Nederlands", "nl") }, S.Language, v =>
        {
            S.Language = v;
            Dispatcher.BeginInvoke(() => App.RestartWindow("--settings-page"));
        }));
        Row(T("Theme", "Thema"), Choice(new[] { (T("Same as Windows", "Zoals Windows"), "system"), (T("Dark", "Donker"), "dark"), (T("Light", "Licht"), "light") }, S.Theme, v =>
        {
            S.Theme = v;
            Dispatcher.BeginInvoke(() => App.RestartWindow("--settings-page"));
        }), T("The window restarts briefly to apply a new language or theme.", "Het venster start even opnieuw om een nieuwe taal of thema toe te passen."));

        Section(T("ABOUT CLIPT", "OVER CLIPT"));
        bool installed = AppUpdate.IsInstalled;
        var check = new Button { Content = T("Check for updates", "Controleren op updates"), IsEnabled = installed };
        check.Click += async (_, _) => { check.IsEnabled = false; await App.ShowUpdateAsync(manual: true); check.IsEnabled = true; };
        Row(T($"Version {AppUpdate.Version}", $"Versie {AppUpdate.Version}"), check, installed ? null : T("Development build: updates and starting with Windows only work in the installed app.", "Ontwikkelversie: updates en opstarten met Windows werken alleen in de geïnstalleerde app."));
        var autostart = Switch(T("Start Clipt with Windows", "Clipt starten met Windows"), S.StartWithWindows, v => S.StartWithWindows = v);
        autostart.IsEnabled = installed;
        Row(null, autostart);
        if (installed)
        {
            // Set apart from the settings above: a line and extra room, so nobody hits it by accident.
            _rows.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("Line"), Margin = new Thickness(0, 28, 0, 20) });
            var uninstall = new Button { Content = T("Uninstall Clipt", "Clipt verwijderen"), Style = (Style)FindResource("FlareButton") };
            uninstall.Click += (_, _) =>
            {
                var owner = Window.GetWindow(this);
                if ((owner as MainWindow)?.ExportBusy == true) { MessageBox.Show(owner, T("An export is still running. Wait until it is done.", "Er loopt nog een export. Wacht tot die klaar is."), "Clipt", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                if (MessageBox.Show(owner, AppUpdate.UninstallQuestion, T("Uninstall Clipt", "Clipt verwijderen"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (AppUpdate.StartUninstall()) Application.Current.Shutdown();
                else MessageBox.Show(owner, T("Uninstalling does not work from this copy. Use Windows Settings → Apps.", "Verwijderen lukt niet vanuit deze versie. Gebruik Windows-instellingen → Apps."), "Clipt", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            Row(T("Uninstall", "Verwijderen"), uninstall, T("Also available as Uninstall.exe in the install folder and under Windows Settings → Apps. Your clips stay.", "Ook te vinden als Uninstall.exe in de installatiemap en onder Windows-instellingen → Apps. Je clips blijven staan."));
        }

        Content = new ScrollViewer { Content = new Border { Padding = new Thickness(28, 22, 28, 40), Child = _rows }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    /// <summary>After a main-folder change: offer to move the existing clips (and their edit files) along.</summary>
    async Task OfferMoveAsync(string from, string to)
    {
        if (!Directory.Exists(from) || string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) return;
        var files = Directory.GetFiles(from, "*.mp4", SearchOption.AllDirectories);
        if (files.Length == 0) return;
        if (MessageBox.Show(Window.GetWindow(this)!, T($"There are {files.Length} clip(s) in the old folder:\n{from}\n\nMove them to the new folder?", $"Er staan {files.Length} clip(s) in de oude map:\n{from}\n\nMeeverhuizen naar de nieuwe map?"),
                "Clipt", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            int moved = await Task.Run(() =>
            {
                int n = 0;
                var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                {
                    string rel = Path.GetRelativePath(from, f);
                    string dst = Path.Combine(to, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    for (int i = 2; File.Exists(dst); i++) dst = Path.Combine(to, Path.ChangeExtension(rel, null) + $" ({i}).mp4");
                    try
                    {
                        File.Move(f, dst);
                        if (File.Exists(f + ".json")) File.Move(f + ".json", dst + ".json", true);
                        places[f] = dst;
                        n++;
                    }
                    catch (Exception e) { Log.Warn($"move {f}: {e.Message}"); }
                }
                Media.Project.MoveClips(Settings.ProjectFile, places);
                // Favourites go along (paths in it are relative to the clips folder).
                string favFrom = Path.Combine(from, ".clipt", "favorites.json"), favTo = Path.Combine(to, ".clipt", "favorites.json");
                if (File.Exists(favFrom) && !File.Exists(favTo))
                    try { Directory.CreateDirectory(Path.GetDirectoryName(favTo)!); File.Move(favFrom, favTo); } catch (Exception e) { Log.Warn($"move favorites: {e.Message}"); }
                foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                    try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
                return n;
            });
            Log.Info($"moved {moved}/{files.Length} clips from {from} to {to}");
            if (moved < files.Length) MessageBox.Show(T($"{files.Length - moved} clip(s) could not be moved (in use?).", $"{files.Length - moved} clip(s) konden niet verplaatst worden (in gebruik?)."), "Clipt");
        }
        finally { Mouse.OverrideCursor = null; }
    }

    void Section(string title) => _rows.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2"), Margin = new Thickness(0, 26, 0, 4) });

    void Row(string? label, FrameworkElement control, string? hint = null)
    {
        var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(label == null ? 0 : 220) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        if (label != null) g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var right = new StackPanel();
        control.HorizontalAlignment = label == null ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        right.Children.Add(control);
        if (hint != null) right.Children.Add(new TextBlock { Text = hint, Foreground = (Brush)FindResource("Dim"), FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        _rows.Children.Add(g);
    }

    /// <summary>A small (!) with a warning under the switch above it, and an explanation on the next line.</summary>
    void Warning(string text, string hint)
    {
        var sign = new Border
        {
            Width = 15, Height = 15, CornerRadius = new CornerRadius(7.5), BorderThickness = new Thickness(1.2), BorderBrush = (Brush)FindResource("Flare"), Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "!", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Flare"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 0) },
        };
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = hint, FontSize = 12, Foreground = (Brush)FindResource("Dim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        var p = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(sign, Dock.Left);
        p.Children.Add(sign);
        p.Children.Add(words);
        _rows.Children.Add(p);
    }

    static ComboBox Choice<T>(IEnumerable<(string label, T value)> items, T current, Action<T> set)
    {
        var cb = new ComboBox();
        var list = items.ToList();
        if (!list.Any(i => EqualityComparer<T>.Default.Equals(i.value, current))) list.Add(($"{current}", current));
        foreach (var (label, value) in list) cb.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        cb.SelectedIndex = list.FindIndex(i => EqualityComparer<T>.Default.Equals(i.value, current));
        cb.SelectionChanged += (_, _) =>
        {
            if (cb.SelectedItem is ComboBoxItem { Tag: T v }) { set(v); App.SaveSettings(); }
        };
        return cb;
    }

    /// <summary>Whole number the user types; saved while typing as soon as it is valid, put back in range on leaving the box.</summary>
    static FrameworkElement NumberBox(int current, int min, int max, string unit, Action<int> set)
    {
        var box = new TextBox { Text = $"{current}", Width = 70, MaxLength = $"{max}".Length };
        void Leave()
        {
            // Setting the text saves it (TextChanged); empty or not a number: back to the last good value.
            box.Text = $"{(int.TryParse(box.Text, out int v) ? Math.Clamp(v, min, max) : current)}";
        }
        box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
        box.TextChanged += (_, _) =>
        {
            if (!int.TryParse(box.Text, out int v) || v < min || v > max || v == current) return;
            current = v;
            set(v);
            App.SaveSettings();
        };
        box.LostKeyboardFocus += (_, _) => Leave();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Leave(); box.SelectAll(); e.Handled = true; } };
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(box);
        p.Children.Add(new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        return p;
    }

    CheckBox Switch(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = value, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 4, 0, 4) };
        c.Click += (_, _) => { set(c.IsChecked == true); App.SaveSettings(); };
        return c;
    }

    FrameworkElement HotkeyBox()
    {
        var box = new TextBox { Text = S.Hotkey, IsReadOnly = true, Width = 220, Cursor = Cursors.Hand, IsReadOnlyCaretVisible = false };
        box.GotKeyboardFocus += (_, _) => box.Text = T("Press a key…", "Druk een toets…");
        box.LostKeyboardFocus += (_, _) => box.Text = S.Hotkey;
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { Keyboard.ClearFocus(); return; }
            if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            string? name = key switch
            {
                >= Key.A and <= Key.Z => key.ToString(),
                >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
                >= Key.F1 and <= Key.F24 => key.ToString(),
                _ => null,
            };
            var m = Keyboard.Modifiers;
            if (name == null || (m == ModifierKeys.None && name.Length == 1)) // a bare letter would fire while typing
            {
                box.Text = T("Use Ctrl/Alt/Shift + letter, digit or F key", "Gebruik Ctrl/Alt/Shift + letter, cijfer of F-toets");
                return;
            }
            var parts = new List<string>();
            if (m.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (m.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (m.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (m.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            parts.Add(name);
            S.Hotkey = string.Join("+", parts);
            App.SaveSettings();
            Keyboard.ClearFocus();
            box.Text = S.Hotkey;
        };
        return box;
    }

    // ---- monitors (device names match DXGI's \\.\DISPLAYn) ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    struct RECT { public int Left, Top, Right, Bottom; }
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX info);

    static List<(string, string)> Monitors()
    {
        var list = new List<(string, string)>();
        int n = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi))
            {
                n++;
                int w = mi.rcMonitor.Right - mi.rcMonitor.Left, hgt = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                string primary = (mi.dwFlags & 1) != 0 ? T(", main", ", hoofdscherm") : "";
                list.Add((T($"Screen {n} ({w}×{hgt}{primary})", $"Scherm {n} ({w}×{hgt}{primary})"), mi.szDevice));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
