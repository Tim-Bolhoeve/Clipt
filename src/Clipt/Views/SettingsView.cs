using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Clipt.Core;
using Clipt.Core.Audio;
using Microsoft.Win32;

namespace Clipt.Views;

/// <summary>Settings page. Every change is written to settings.json right away; the recorder picks it up by itself.</summary>
public sealed class SettingsView : UserControl
{
    readonly StackPanel _rows = new() { MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
    static Settings S => App.Settings;

    public SettingsView()
    {
        _rows.Children.Add(new TextBlock { Text = "Instellingen", Style = (Style)FindResource("H1") });
        _rows.Children.Add(new TextBlock { Text = "Wijzigingen worden direct opgeslagen.", Foreground = (Brush)FindResource("Dim") });

        Section("OPNAME");
        var monitors = Monitors();
        Row("Scherm", Choice(new[] { ("Hoofdscherm", "primary") }.Concat(monitors), S.Monitor, v => S.Monitor = v));
        Row("Resolutie", Choice(new[] { ("720p", 720), ("1080p", 1080), ("1440p", 1440), ("2160p (4K)", 2160) }, S.Height, v => S.Height = v));
        Row("Beeldverhouding", Choice(new[] { ("16:9", "16:9"), ("21:9", "21:9"), ("4:3", "4:3"), ("1:1", "1:1"), ("Zoals het scherm", "native") }, S.Aspect, v => S.Aspect = v));
        Row("Framerate", Choice(new[] { ("30 fps", 30), ("60 fps", 60), ("120 fps", 120), ("144 fps", 144) }, S.Fps, v => S.Fps = v));
        Row("Bitrate", Choice(new[] { ("Automatisch (aanbevolen)", 0) }.Concat(new[] { 10, 15, 20, 30, 40, 50, 80 }.Select(m => ($"{m} Mbps", m))), S.BitrateMbps, v => S.BitrateMbps = v),
            "Automatisch = 20 Mbps bij 1080p60.");
        Row("Encoder", Choice(new[] { ("Automatisch", "auto"), ("NVIDIA (NVENC)", "h264_nvenc"), ("AMD (AMF)", "h264_amf") }, S.Encoder, v => S.Encoder = v));
        Row("Seconden terug", Choice(new[] { 15, 30, 45, 60, 90, 120, 180, 300 }.Select(n => ($"{n} s", n)), S.SecondsBack, v => S.SecondsBack = v),
            "Hoeveel seconden vóór de sneltoets in de clip komen.");
        Row("Seconden na sneltoets", Choice(Enumerable.Range(0, 11).Select(n => ($"{n} s", n)), S.SecondsAfter, v => S.SecondsAfter = v));
        Row(null, Switch("Muiscursor opnemen", S.RecordCursor, v => S.RecordCursor = v));

        Section("SNELTOETS");
        Row("Clip opslaan", HotkeyBox(), "Klik in het vak en druk de nieuwe combinatie (bijv. Alt+Z). Esc = annuleren.");

        Section("AUDIO");
        var mics = new List<(string, string)> { ("Standaardmicrofoon", "default"), ("Geen microfoon", "none") };
        try { mics.AddRange(Wasapi.ListEndpoints(1).Select(e => (e.Name, e.Id))); } catch (Exception e) { Log.Warn($"mic list: {e.Message}"); }
        Row("Microfoon", Choice(mics, S.Microphone, v => S.Microphone = v));
        Row(null, Switch("Discord als apart spoor opnemen", S.RecordDiscord, v => S.RecordDiscord = v));

        Section("CLIPS EN EXPORT");
        var folder = new TextBlock { Text = S.MainFolder, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var change = new Button { Content = "Wijzigen…" };
        change.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Hoofdmap voor Clipt", InitialDirectory = Directory.Exists(S.MainFolder) ? S.MainFolder : "" };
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
        Row("Hoofdmap", fp, "Clips komen in <hoofdmap>\\clips\\<game>.");
        Row("Standaard export", Choice(new[] { ("Origineel", "original"), ("Klein (groottelimiet)", "small") }, S.DefaultExport, v => S.DefaultExport = v));
        Row("Groottelimiet", Choice(new[] { 8, 10, 25, 50, 100, 500 }.Select(n => ($"{n} MB", n)), S.SizeLimitMB, v => S.SizeLimitMB = v),
            "Discord: 10 MB zonder Nitro. Het bestand blijft altijd 0,05 MB onder de limiet.");
        Row(null, Switch("Na export op klembord zetten", S.ClipboardAfterExport, v => S.ClipboardAfterExport = v));
        Row(null, Switch("Geluidje bij opslaan clip", S.ClipSound, v => S.ClipSound = v));

        Section("OPSLAG");
        long used = ClipStorage.TotalBytes(S.ClipsFolder);
        Row("Max. opslag clips", Choice(new[] { ("Onbeperkt", 0) }.Concat(new[] { 10, 25, 50, 100, 200, 500 }.Select(n => ($"{n} GB", n))), S.MaxStorageGB, v => S.MaxStorageGB = v),
            $"Nu in gebruik: {ClipStorage.FormatBytes(used)}. Daarboven krijg je een melding.");
        var auto = new CheckBox { Content = "Oudste clips automatisch verwijderen boven de limiet (favorieten ★ blijven altijd)", IsChecked = S.AutoCleanup, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 4, 0, 4) };
        auto.Click += (_, _) =>
        {
            if (auto.IsChecked == true && MessageBox.Show(Window.GetWindow(this)!,
                    "Clips boven de limiet worden dan definitief verwijderd (niet naar de prullenbak), de oudste eerst.\nGeef clips die je wilt houden een ster ★.\n\nAanzetten?",
                    "Automatisch opruimen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                auto.IsChecked = false;
                return;
            }
            S.AutoCleanup = auto.IsChecked == true;
            App.SaveSettings();
        };
        Row(null, auto);

        Section("UITERLIJK");
        Row("Thema", Choice(new[] { ("Zoals Windows", "system"), ("Donker", "dark"), ("Licht", "light") }, S.Theme, v =>
        {
            S.Theme = v;
            // Colours are fixed per window process: reopen the window on this page (after the save that follows).
            Dispatcher.BeginInvoke(() => App.RestartWindow("--settings-page"));
        }), "Het venster start even opnieuw om het thema toe te passen.");

        Section("OVER CLIPT");
        bool installed = AppUpdate.IsInstalled;
        var check = new Button { Content = "Controleren op updates", IsEnabled = installed };
        check.Click += async (_, _) => { check.IsEnabled = false; await App.ShowUpdateAsync(manual: true); check.IsEnabled = true; };
        Row($"Versie {AppUpdate.Version}", check, installed ? null : "Ontwikkelversie: updates en opstarten met Windows werken alleen in de geïnstalleerde app.");
        var autostart = Switch("Clipt starten met Windows", S.StartWithWindows, v => S.StartWithWindows = v);
        autostart.IsEnabled = installed;
        Row(null, autostart);
        if (installed)
        {
            // Set apart from the settings above: a line and extra room, so nobody hits it by accident.
            _rows.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("Line"), Margin = new Thickness(0, 28, 0, 20) });
            var uninstall = new Button { Content = "Clipt verwijderen", Style = (Style)FindResource("FlareButton") };
            uninstall.Click += (_, _) =>
            {
                var owner = Window.GetWindow(this);
                if ((owner as MainWindow)?.ExportBusy == true) { MessageBox.Show(owner, "Er loopt nog een export. Wacht tot die klaar is.", "Clipt", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                if (MessageBox.Show(owner, AppUpdate.UninstallQuestion, "Clipt verwijderen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (AppUpdate.StartUninstall()) Application.Current.Shutdown();
                else MessageBox.Show(owner, "Verwijderen lukt niet vanuit deze versie. Gebruik Windows-instellingen → Apps.", "Clipt", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            Row("Verwijderen", uninstall, "Ook te vinden als Uninstall.exe in de installatiemap en onder Windows-instellingen → Apps.");
        }

        Content = new ScrollViewer { Content = new Border { Padding = new Thickness(28, 22, 28, 40), Child = _rows }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    /// <summary>After a main-folder change: offer to move the existing clips (and their edit files) along.</summary>
    async Task OfferMoveAsync(string from, string to)
    {
        if (!Directory.Exists(from) || string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) return;
        var files = Directory.GetFiles(from, "*.mp4", SearchOption.AllDirectories);
        if (files.Length == 0) return;
        if (MessageBox.Show(Window.GetWindow(this)!, $"Er staan {files.Length} clip(s) in de oude map:\n{from}\n\nMeeverhuizen naar de nieuwe map?",
                "Clipt", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            int moved = await Task.Run(() =>
            {
                int n = 0;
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
                        n++;
                    }
                    catch (Exception e) { Log.Warn($"move {f}: {e.Message}"); }
                }
                // Favourites go along (paths in it are relative to the clips folder).
                string favFrom = Path.Combine(from, ".clipt", "favorites.json"), favTo = Path.Combine(to, ".clipt", "favorites.json");
                if (File.Exists(favFrom) && !File.Exists(favTo))
                    try { Directory.CreateDirectory(Path.GetDirectoryName(favTo)!); File.Move(favFrom, favTo); } catch (Exception e) { Log.Warn($"move favorites: {e.Message}"); }
                foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                    try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
                return n;
            });
            Log.Info($"moved {moved}/{files.Length} clips from {from} to {to}");
            if (moved < files.Length) MessageBox.Show($"{files.Length - moved} clip(s) konden niet verplaatst worden (in gebruik?).", "Clipt");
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

    CheckBox Switch(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = value, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 4, 0, 4) };
        c.Click += (_, _) => { set(c.IsChecked == true); App.SaveSettings(); };
        return c;
    }

    FrameworkElement HotkeyBox()
    {
        var box = new TextBox { Text = S.Hotkey, IsReadOnly = true, Width = 220, Cursor = Cursors.Hand, IsReadOnlyCaretVisible = false };
        box.GotKeyboardFocus += (_, _) => box.Text = "Druk een toets…";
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
                box.Text = "Gebruik Ctrl/Alt/Shift + letter, cijfer of F-toets";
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
                string primary = (mi.dwFlags & 1) != 0 ? ", hoofdscherm" : "";
                list.Add(($"Scherm {n} ({w}×{hgt}{primary})", mi.szDevice));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
