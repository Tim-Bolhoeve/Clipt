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
    readonly FrameworkElement _emptyBox;
    readonly TextBlock _usage = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
    readonly TextBox _search = new() { Width = 220, Margin = new Thickness(10, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    readonly Dictionary<string, double> _durations = new(StringComparer.OrdinalIgnoreCase);
    List<FileInfo> _all = new();
    HashSet<string> _favs = new();
    static string AllClips => T("All clips", "Alle clips");
    static string Favorites => T("★ Favorites", "★ Favorieten");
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
        var folderBtn = new Button { Content = T("Open folder", "Map openen"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        folderBtn.Click += (_, _) => OpenFolder(App.Settings.ClipsFolder);
        // Search box with a placeholder.
        var searchHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        var placeholder = new TextBlock { Text = T("Search…", "Zoeken…"), Foreground = (Brush)FindResource("Faint"), Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        searchHost.Children.Add(_search);
        searchHost.Children.Add(placeholder);
        _search.TextChanged += (_, _) => { placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; ShowCards(); };
        DockPanel.SetDock(folderBtn, Dock.Right);
        DockPanel.SetDock(searchHost, Dock.Right);
        DockPanel.SetDock(_filter, Dock.Right);
        _filter.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(folderBtn);
        header.Children.Add(searchHost);
        header.Children.Add(_filter);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Clips", Style = (Style)FindResource("H1"), Margin = new Thickness(0) });
        titles.Children.Add(_usage);
        header.Children.Add(titles);
        _filter.SelectionChanged += (_, _) => { if (!_filling) ShowCards(); };

        // Empty state (BRAND.md §6): glyph 96 px at 30 % + one sentence in Dim.
        _empty = new TextBlock { Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(0, 16, 0, 0), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        var emptyGlyph = new Image { Source = new System.Windows.Media.Imaging.BitmapImage(Brand.Logo(256)), Width = 96, Height = 96, Opacity = Brand.IsLight ? 0.6 : 0.3 };
        RenderOptions.SetBitmapScalingMode(emptyGlyph, BitmapScalingMode.HighQuality);
        var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 80, 0, 0), MaxWidth = 420 };
        emptyStack.Children.Add(emptyGlyph);
        emptyStack.Children.Add(_empty);
        _emptyBox = emptyStack;

        var root = new DockPanel { Margin = new Thickness(28, 22, 16, 10) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var stack = new StackPanel();
        stack.Children.Add(_emptyBox);
        stack.Children.Add(_cards);
        root.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    /// <summary>Rescans the clips folder.</summary>
    public void Refresh()
    {
        string folder = App.Settings.ClipsFolder;
        Watch(folder);
        _all = ClipStorage.Clips(folder);
        _favs = ClipStorage.LoadFavorites(folder);

        long total = _all.Sum(f => f.Length);
        int limit = App.Settings.MaxStorageGB;
        bool over = limit > 0 && total > limit * 1_000_000_000L;
        _usage.Text = $"{_all.Count} clip{(_all.Count == 1 ? "" : "s")} · {ClipStorage.FormatBytes(total)}" + (limit > 0 ? T($" of {limit} GB", $" van {limit} GB") : "") +
                      (over ? (App.Settings.AutoCleanup ? T(" — oldest are being cleaned up", " — oudste worden opgeruimd") : T(" — over the limit, clean up", " — boven de limiet, ruim op")) : "");
        _usage.Foreground = over ? (Brush)FindResource("Flare") : (Brush)FindResource("Dim");

        // Filter list: all, favourites, then every game folder.
        string? current = _filter.SelectedItem as string;
        var games = _all.Select(c => c.Directory!.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g).ToList();
        _filling = true;
        _filter.Items.Clear();
        _filter.Items.Add(AllClips);
        _filter.Items.Add(Favorites);
        foreach (var g in games) _filter.Items.Add(g);
        _filter.SelectedItem = current != null && _filter.Items.Contains(current) ? current : AllClips;
        _filling = false;
        ShowCards();
    }

    bool IsFav(FileInfo f) => ClipStorage.IsFavorite(_favs, App.Settings.ClipsFolder, f.FullName);

    /// <summary>Rebuilds the cards from the last scan with the current filter and search text.</summary>
    void ShowCards()
    {
        string sel = _filter.SelectedItem as string ?? AllClips;
        IEnumerable<FileInfo> list = _all;
        if (sel == Favorites) list = list.Where(IsFav);
        else if (sel != AllClips) list = list.Where(c => string.Equals(c.Directory!.Name, sel, StringComparison.OrdinalIgnoreCase));
        foreach (var word in _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            list = list.Where(c => Path.GetRelativePath(App.Settings.ClipsFolder, c.FullName).Contains(word, StringComparison.OrdinalIgnoreCase));
        var shown = list.ToList();

        _cards.Children.Clear();
        foreach (var c in shown) _cards.Children.Add(Card(c));
        _empty.Text = _all.Count == 0
            ? T($"No clips yet. Press {App.Settings.Hotkey} in a game.", $"Nog geen clips. Druk op {App.Settings.Hotkey} in een game.")
            : T("No clips match this filter.", "Geen clips met dit filter.");
        _emptyBox.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    FrameworkElement Card(FileInfo f)
    {
        var img = new Image { Width = 272, Height = 153, Stretch = Stretch.UniformToFill };
        var dur = new TextBlock { FontFamily = Brand.Mono, FontSize = 11, Margin = new Thickness(6, 2, 6, 2) };
        var durBox = new Border
        {
            Child = dur, Background = (Brush)FindResource("Scrim"), CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6), Visibility = Visibility.Collapsed,
        };
        var pic = new Grid { Width = 272, Height = 153, Background = (Brush)FindResource("Panel2"), Clip = new RectangleGeometry(new Rect(0, 0, 272, 153), 8, 8) };
        var trash = new Button
        {
            Content = new TextBlock { Text = "\uE74D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Foreground = (Brush)FindResource("Flare") },
            Style = (Style)FindResource("ScrimButton"),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6),
            ToolTip = T("Delete", "Verwijderen"), Visibility = Visibility.Collapsed,
        };
        trash.Click += (_, e) => { e.Handled = true; if (ConfirmDelete(Window.GetWindow(this)!, f.FullName)) Refresh(); };
        trash.MouseLeftButtonUp += (_, e) => e.Handled = true;
        bool fav = IsFav(f);
        var starText = new TextBlock { Text = fav ? "\uE735" : "\uE734", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
            Foreground = fav ? (Brush)FindResource("AccentStroke") : (Brush)FindResource("Text") };
        var star = new Button
        {
            Content = starText, Style = (Style)FindResource("ScrimButton"),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6),
            ToolTip = fav ? T("Favorite (never cleaned up automatically)", "Favoriet (wordt nooit automatisch opgeruimd)") : T("Make favorite", "Favoriet maken"), Visibility = fav ? Visibility.Visible : Visibility.Collapsed,
        };
        star.Click += (_, e) =>
        {
            e.Handled = true;
            ClipStorage.SetFavorite(App.Settings.ClipsFolder, f.FullName, !IsFav(f));
            _favs = ClipStorage.LoadFavorites(App.Settings.ClipsFolder);
            ShowCards();
        };
        star.MouseLeftButtonUp += (_, e) => e.Handled = true;
        pic.Children.Add(img);
        pic.Children.Add(durBox);
        pic.Children.Add(trash);
        pic.Children.Add(star);

        var info = new StackPanel { Margin = new Thickness(4, 10, 4, 2) };
        info.Children.Add(new TextBlock { Text = f.Directory!.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock
        {
            Text = $"{f.LastWriteTime:d MMM HH:mm} · {ClipStorage.FormatBytes(f.Length)}",
            Foreground = (Brush)FindResource("Dim"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0),
        });

        var stack = new StackPanel();
        stack.Children.Add(pic);
        stack.Children.Add(info);
        var card = new Border
        {
            Child = stack, Width = 290, Margin = new Thickness(0, 0, 16, 16), Background = (Brush)FindResource("Panel"), Padding = new Thickness(8),
            BorderBrush = (Brush)FindResource("Panel"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Cursor = Cursors.Hand, ToolTip = f.Name,
        };
        card.MouseLeftButtonUp += (_, e) => { if (!e.Handled) _open(f.FullName); };
        card.MouseEnter += (_, _) => { card.BorderBrush = (Brush)FindResource("AccentStroke"); trash.Visibility = star.Visibility = Visibility.Visible; };
        card.MouseLeave += (_, _) =>
        {
            card.BorderBrush = (Brush)FindResource("Panel");
            trash.Visibility = Visibility.Collapsed;
            if (!fav) star.Visibility = Visibility.Collapsed;
        };

        var menu = new ContextMenu();
        menu.Items.Add(MenuItem(T("Edit", "Bewerken"), () => _open(f.FullName)));
        menu.Items.Add(MenuItem(T("Show in Explorer", "Tonen in Verkenner"), () => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{f.FullName}\"") { UseShellExecute = true })));
        menu.Items.Add(MenuItem(T("Delete…", "Verwijderen…"), () => { if (ConfirmDelete(Window.GetWindow(this)!, f.FullName)) Refresh(); }));
        card.ContextMenu = menu;

        _ = LoadAsync(f.FullName, img, dur, durBox, _durations);
        return card;
    }

    static async Task LoadAsync(string path, Image img, TextBlock dur, Border durBox, Dictionary<string, double> cache)
    {
        img.Source = await Thumbnails.PosterAsync(path);
        try
        {
            if (!cache.TryGetValue(path, out var d)) cache[path] = d = await Task.Run(() => ClipInfo.Probe(path).Duration);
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
        if (MessageBox.Show(owner, T($"Move '{Path.GetFileName(path)}' to the recycle bin?", $"'{Path.GetFileName(path)}' naar de prullenbak verplaatsen?"), T("Delete clip", "Clip verwijderen"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            try { File.Delete(ClipEdit.PathFor(path)); } catch { }
            string clips = App.Settings.ClipsFolder;
            if (Path.GetFullPath(path).StartsWith(Path.GetFullPath(clips), StringComparison.OrdinalIgnoreCase)) ClipStorage.SetFavorite(clips, path, false);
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
