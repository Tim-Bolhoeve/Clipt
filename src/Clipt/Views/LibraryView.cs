using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Clipt.Core;
using Clipt.Media;

namespace Clipt.Views;

/// <summary>All clips under the clips folder as cards, newest first, filterable per game.</summary>
public sealed class LibraryView : UserControl
{
    readonly Action<string> _open;
    readonly WrapPanel _cards = new();
    readonly ComboBox _filter = new() { MinWidth = 200 };
    readonly TextBlock _empty;
    readonly DispatcherTimer _debounce;
    FileSystemWatcher? _watcher;
    string _watched = "";
    bool _filling;

    public LibraryView(Action<string> open)
    {
        _open = open;
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Refresh(); };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var folderBtn = new Button { Content = "Map openen", Margin = new Thickness(10, 0, 0, 0) };
        folderBtn.Click += (_, _) => OpenFolder(App.Settings.ClipsFolder);
        DockPanel.SetDock(folderBtn, Dock.Right);
        DockPanel.SetDock(_filter, Dock.Right);
        header.Children.Add(folderBtn);
        header.Children.Add(_filter);
        header.Children.Add(new TextBlock { Text = "Clips", Style = (Style)FindResource("H1"), Margin = new Thickness(0) });
        _filter.SelectionChanged += (_, _) => { if (!_filling) Refresh(); };

        _empty = new TextBlock
        {
            Text = $"Nog geen clips. Druk op {App.Settings.Hotkey} tijdens het gamen om de laatste {App.Settings.SecondsBack} seconden op te slaan.",
            Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(0, 30, 0, 0), TextWrapping = TextWrapping.Wrap,
        };

        var root = new DockPanel { Margin = new Thickness(28, 22, 16, 10) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var stack = new StackPanel();
        stack.Children.Add(_empty);
        stack.Children.Add(_cards);
        root.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    public void Refresh()
    {
        string folder = App.Settings.ClipsFolder;
        Watch(folder);
        var clips = Directory.Exists(folder)
            ? new DirectoryInfo(folder).EnumerateFiles("*.mp4", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).ToList()
            : new List<FileInfo>();

        // Filter list: "Alle clips" + every game folder.
        string? current = _filter.SelectedItem as string;
        var games = clips.Select(c => c.Directory!.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g).ToList();
        _filling = true;
        _filter.Items.Clear();
        _filter.Items.Add("Alle clips");
        foreach (var g in games) _filter.Items.Add(g);
        _filter.SelectedItem = current != null && _filter.Items.Contains(current) ? current : "Alle clips";
        _filling = false;
        string sel = (string)_filter.SelectedItem;
        if (sel != "Alle clips") clips = clips.Where(c => string.Equals(c.Directory!.Name, sel, StringComparison.OrdinalIgnoreCase)).ToList();

        _cards.Children.Clear();
        foreach (var c in clips) _cards.Children.Add(Card(c));
        _empty.Visibility = clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    FrameworkElement Card(FileInfo f)
    {
        var img = new Image { Width = 288, Height = 162, Stretch = Stretch.UniformToFill };
        var dur = new TextBlock { Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(6, 3, 6, 3) };
        var durBox = new Border
        {
            Child = dur, Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6), Visibility = Visibility.Collapsed,
        };
        var pic = new Grid { Width = 288, Height = 162, Background = (Brush)FindResource("Panel2"), ClipToBounds = true };
        var trash = new Button
        {
            Content = new TextBlock { Text = "\uE74D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 },
            Padding = new Thickness(8, 6, 8, 6), Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), BorderBrush = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6),
            ToolTip = "Verwijderen", Visibility = Visibility.Collapsed,
        };
        trash.Click += (_, e) => { e.Handled = true; if (ConfirmDelete(Window.GetWindow(this)!, f.FullName)) Refresh(); };
        trash.MouseLeftButtonUp += (_, e) => e.Handled = true;
        pic.Children.Add(img);
        pic.Children.Add(durBox);
        pic.Children.Add(trash);

        var info = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        info.Children.Add(new TextBlock { Text = f.Directory!.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock
        {
            Text = $"{f.LastWriteTime:d MMM HH:mm} · {f.Length / 1e6:0.#} MB",
            Foreground = (Brush)FindResource("Dim"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0),
        });

        var stack = new StackPanel();
        stack.Children.Add(pic);
        stack.Children.Add(info);
        var card = new Border
        {
            Child = stack, Width = 288, Margin = new Thickness(0, 0, 14, 14), Background = (Brush)FindResource("Panel"),
            CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, ToolTip = f.Name, ClipToBounds = true,
        };
        card.MouseLeftButtonUp += (_, e) => { if (!e.Handled) _open(f.FullName); };
        card.MouseEnter += (_, _) => { card.Background = (Brush)FindResource("Panel2"); trash.Visibility = Visibility.Visible; };
        card.MouseLeave += (_, _) => { card.Background = (Brush)FindResource("Panel"); trash.Visibility = Visibility.Collapsed; };

        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("Bewerken", () => _open(f.FullName)));
        menu.Items.Add(MenuItem("Tonen in Verkenner", () => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{f.FullName}\"") { UseShellExecute = true })));
        menu.Items.Add(MenuItem("Verwijderen…", () => { if (ConfirmDelete(Window.GetWindow(this)!, f.FullName)) Refresh(); }));
        card.ContextMenu = menu;

        _ = LoadAsync(f.FullName, img, dur, durBox);
        return card;
    }

    static async Task LoadAsync(string path, Image img, TextBlock dur, Border durBox)
    {
        img.Source = await Thumbnails.PosterAsync(path);
        try
        {
            var d = await Task.Run(() => ClipInfo.Probe(path).Duration);
            dur.Text = TimeSpan.FromSeconds(d).ToString(d >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
            durBox.Visibility = Visibility.Visible;
        }
        catch { }
    }

    static MenuItem MenuItem(string text, Action a)
    {
        var m = new MenuItem { Header = text };
        m.Click += (_, _) => a();
        return m;
    }

    /// <summary>Asks, then moves the clip (and its edit file) to the recycle bin. True when it is gone.</summary>
    public static bool ConfirmDelete(Window owner, string path)
    {
        if (MessageBox.Show(owner, $"'{Path.GetFileName(path)}' naar de prullenbak verplaatsen?", "Clip verwijderen",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            try { File.Delete(ClipEdit.PathFor(path)); } catch { }
            Log.Info($"deleted {path}");
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show(owner, e.Message, "Clipt", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    void Watch(string folder)
    {
        if (_watched == folder) return;
        _watcher?.Dispose();
        _watcher = null;
        _watched = folder;
        if (!Directory.Exists(folder)) return;
        _watcher = new FileSystemWatcher(folder, "*.mp4") { IncludeSubdirectories = true, EnableRaisingEvents = true };
        FileSystemEventHandler h = (_, _) => Dispatcher.BeginInvoke(() => { _debounce.Stop(); _debounce.Start(); });
        _watcher.Created += h; _watcher.Deleted += h;
        _watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(() => { _debounce.Stop(); _debounce.Start(); });
    }

    public static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }
}
