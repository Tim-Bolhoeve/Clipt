using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clipt.Controls;
using Clipt.Core;
using Clipt.Media;
using Microsoft.Win32;

namespace Clipt.Views;

/// <summary>
/// The video editor: all clips in a list, and a timeline with several video and audio tracks to make one video out of them.
/// One project, saved automatically. Everything it loads (sound, decoders) is freed when the page closes.
/// </summary>
public sealed class StudioView : UserControl, IDisposable
{
    readonly string _clipsFolder, _projectFile;
    readonly MediaPool _pool = new();
    readonly ProjectPlayer _player = new();
    readonly ProjectTimeline _timeline = new();
    readonly EffectsPanel _effects = new();
    /// <summary>Sliders and text: one undo step, 0.4 s after the last change.</summary>
    readonly DispatcherTimer _commitTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    ProjectItem? _copiedPicture, _copiedSound;
    Project _project;

    readonly ListBox _bin = new() { SelectionMode = SelectionMode.Extended, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    readonly TextBox _search = new() { VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _binEmpty = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(16, 40, 16, 0), IsHitTestVisible = false };
    List<BinClip> _clips = new();
    readonly StackPanel _headers = new() { Width = 118 };
    readonly TranslateTransform _headersShift = new();
    readonly ScrollBar _scroll = new() { Orientation = Orientation.Horizontal, Height = 12, Margin = new Thickness(0, 4, 0, 0) };
    readonly ScrollBar _scrollY = new() { Orientation = Orientation.Vertical, Width = 12, Margin = new Thickness(4, ProjectTimeline.Ruler, 0, 0) };
    /// <summary>Share of the height for the preview; the rest is for the tracks. Kept while Clipt is open.</summary>
    static double _previewShare = 0.45;
    readonly Button _play, _undoBtn, _redoBtn, _split, _delete, _copy, _paste, _new;
    readonly TextBlock _time = new() { FontFamily = Brand.Mono, FontSize = 13, Width = 134, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 4) };
    readonly Button _export = new() { Content = T("Export", "Exporteer"), Width = 110 };
    readonly Button _exportSmall = new() { Style = Brand.Style("AccentButton"), MinWidth = 130, Margin = new Thickness(8, 0, 0, 0) };
    readonly Button _cancel = new() { Content = T("Cancel", "Annuleren"), Padding = new Thickness(10, 4, 10, 4), Visibility = Visibility.Hidden };
    readonly Button _showFile = new() { Content = T("Open folder", "Map openen"), Padding = new Thickness(10, 4, 10, 4), Visibility = Visibility.Hidden };
    readonly ProgressBar _progress = new() { Maximum = 1, Visibility = Visibility.Hidden, Margin = new Thickness(0, 4, 0, 0) };
    readonly TextBlock _status = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brand.Brush("Dim") };

    readonly Stack<string> _undo = new(), _redo = new();
    string _committed;
    List<CopiedItem> _clipboard = new();
    string[] _clipboardClips = Array.Empty<string>();
    bool _binActive, _dirty, _syncingScroll, _fitted, _disposed;
    Point _binDown;
    BinClip? _binPressed;
    CancellationTokenSource? _exportCts;
    string? _lastExport;
    FileSystemWatcher? _watcher;
    readonly DispatcherTimer _rescan = new() { Interval = TimeSpan.FromMilliseconds(700) };

    public bool Busy => _exportCts != null;

    /// <summary>A clip in the list. Thumbnail and length load when the row is first shown.</summary>
    sealed class BinClip : INotifyPropertyChanged
    {
        public required string Path { get; init; }
        public required string Name { get; init; }
        public required string Info { get; init; }
        public double Seconds { get; private set; }
        public string Duration => Seconds > 0 ? Timeline.Format(Seconds, false) : "";
        BitmapSource? _poster;
        bool _asked;
        public BitmapSource? Poster { get { if (!_asked) { _asked = true; _ = LoadAsync(); } return _poster; } }
        public event PropertyChangedEventHandler? PropertyChanged;

        async Task LoadAsync()
        {
            _poster = await Thumbnails.PosterAsync(Path);
            PropertyChanged?.Invoke(this, new(nameof(Poster)));
            try { Seconds = await Task.Run(() => ClipInfo.Probe(Path).Duration); } catch { }
            PropertyChanged?.Invoke(this, new(nameof(Duration)));
        }
    }

    public StudioView(string clipsFolder, string projectFile)
    {
        _clipsFolder = clipsFolder;
        _projectFile = projectFile;
        _project = Project.Load(projectFile);
        _committed = _project.ToJson();
        Focusable = true;
        FocusVisualStyle = null;

        // Header: title, status of the export (fixed place, so nothing jumps), export buttons.
        _exportSmall.Content = T($"Export {App.Settings.SizeLimitMB} MB", $"Exporteer {App.Settings.SizeLimitMB} MB");
        _export.Click += (_, _) => _ = ExportAsync(small: false);
        _exportSmall.Click += (_, _) => _ = ExportAsync(small: true);
        _cancel.Click += (_, _) => _exportCts?.Cancel();
        _showFile.Click += (_, _) => { if (_lastExport != null) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExport}\"") { UseShellExecute = true }); };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Height = 36 };
        var buttons = Row(_export, _exportSmall);
        var after = new Grid { Width = 110, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        after.Children.Add(_cancel); after.Children.Add(_showFile);
        DockPanel.SetDock(buttons, Dock.Right); DockPanel.SetDock(after, Dock.Right);
        var title = new TextBlock { Text = T("Video editor", "Video-editor"), Style = Brand.Style("H1"), Margin = new Thickness(0, 0, 20, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(title, Dock.Left);
        var state = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        state.Children.Add(_status); state.Children.Add(_progress);
        foreach (var c in new UIElement[] { title, buttons, after, state }) header.Children.Add(c);

        // Clip list
        _bin.ItemContainerStyle = Brand.Style("ClipRow");
        _bin.ItemTemplate = (DataTemplate)Application.Current.Resources["ClipRowTemplate"];
        ScrollViewer.SetHorizontalScrollBarVisibility(_bin, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetVirtualizationMode(_bin, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_bin, ScrollUnit.Pixel);
        _binEmpty.Foreground = Brand.Brush("Dim");
        var searchBox = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        var hint = new TextBlock { Text = T("Search clips…", "Clips zoeken…"), Foreground = Brand.Brush("Faint"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        searchBox.Children.Add(_search); searchBox.Children.Add(hint);
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; FilterClips(); };
        var list = new Grid();
        list.Children.Add(_bin); list.Children.Add(_binEmpty);
        var binPanel = new DockPanel();
        DockPanel.SetDock(searchBox, Dock.Top);
        binPanel.Children.Add(searchBox); binPanel.Children.Add(list);
        var binBox = new Border { Child = binPanel, Width = 236, Background = Brand.Brush("Panel"), CornerRadius = new CornerRadius(12), Padding = new Thickness(10), Margin = new Thickness(0, 0, 12, 0) };
        _bin.PreviewMouseLeftButtonDown += (_, e) => { _binActive = true; _binDown = e.GetPosition(_bin); _binPressed = ClipAt(e.OriginalSource); };
        _bin.PreviewMouseMove += BinDrag;
        _bin.SelectionChanged += (_, _) => UpdateButtons();
        _bin.MouseDoubleClick += (_, e) => { if (ClipAt(e.OriginalSource) is { } c) _ = AddClipsAsync(new[] { c.Path }, null, null); };
        _bin.PreviewMouseRightButtonUp += (_, e) => { _binActive = true; if (ClipAt(e.OriginalSource) is { } c) BinMenu(c); e.Handled = true; };

        // Preview
        var picture = new Image { Source = _player.Bitmap, Stretch = Stretch.Uniform };
        var preview = new Border { Child = picture, Background = Brushes.Black, CornerRadius = new CornerRadius(12), ClipToBounds = true };

        // Tools
        _play = Tool("▶", T("Play / pause [Space]", "Afspelen / pauze [Spatie]")); _play.Width = 46;
        _split = Tool(T("Cut [S]", "Knip [S]"), T("Cut at the playhead (the selected pieces, or everything)", "Knip op de afspeelkop (de geselecteerde stukken, of alles)"));
        _delete = Tool(T("Delete [Del]", "Weg [Del]"), T("Delete the selected pieces", "Verwijder de geselecteerde stukken"));
        _split.Style = _delete.Style = Brand.Style("FlareButton");
        _copy = Tool(T("Copy", "Kopieer"), "Ctrl+C");
        _paste = Tool(T("Paste", "Plak"), T("Paste at the playhead [Ctrl+V]", "Plak op de afspeelkop [Ctrl+V]"));
        _undoBtn = Glyph("\uE7A7", T("Undo [Ctrl+Z]", "Ongedaan maken [Ctrl+Z]"));
        _redoBtn = Glyph("\uE7A6", T("Redo [Ctrl+Y]", "Opnieuw [Ctrl+Y]"));
        _new = Tool(T("Clear", "Wissen"), T("Start over with an empty timeline (you can undo this)", "Begin opnieuw met een lege tijdlijn (kan ongedaan gemaakt worden)"));
        var addVideo = Tool(T("+ Video", "+ Video"), T("Add a video track. The highest track with a picture is shown.", "Videospoor toevoegen. Het hoogste spoor met beeld is te zien."));
        var addAudio = Tool(T("+ Audio", "+ Audio"), T("Add an audio track. All audio tracks are mixed.", "Audiospoor toevoegen. Alle audiosporen klinken samen."));
        var addMusic = Tool(T("♪ Music…", "♪ Muziek…"), T("Add music or another sound file from your PC", "Muziek of een ander geluidsbestand van je pc toevoegen"));
        addMusic.Click += (_, _) => _ = AddMusicAsync();
        var zoomOut = Glyph("\uE71F", T("Zoom out [Ctrl+wheel]", "Uitzoomen [Ctrl+wiel]"));
        var zoomIn = Glyph("\uE8A3", T("Zoom in [Ctrl+wheel]", "Inzoomen [Ctrl+wiel]"));
        var fit = Glyph("\uE9A6", T("Show the whole timeline", "Hele tijdlijn in beeld"));
        _play.Click += (_, _) => TogglePlay();
        _split.Click += (_, _) => Split();
        _delete.Click += (_, _) => DeleteSelected();
        _copy.Click += (_, _) => Copy();
        _paste.Click += (_, _) => _ = PasteAsync();
        _undoBtn.Click += (_, _) => Undo();
        _redoBtn.Click += (_, _) => Redo();
        _new.Click += (_, _) => Edit(() => { _project.Remove(_project.Items.Select(i => i.Id).ToHashSet()); return true; });
        addVideo.Click += (_, _) => AddTrack(false);
        addAudio.Click += (_, _) => AddTrack(true);
        zoomOut.Click += (_, _) => _timeline.Zoom(0.7);
        zoomIn.Click += (_, _) => _timeline.Zoom(1.4);
        fit.Click += (_, _) => _timeline.ZoomToFit();
        var tools = new WrapPanel { Margin = new Thickness(0, 10, 0, 2) };
        foreach (var c in new UIElement[] { _play, _time, Gap(), _split, _delete, _copy, _paste, Gap(), _undoBtn, _redoBtn, Gap(), addVideo, addAudio, addMusic, Gap(), zoomOut, zoomIn, fit, _new }) tools.Children.Add(c);

        // Timeline with the track headers on its left
        _timeline.Project = _project;
        _timeline.Pool = _pool;
        _timeline.LengthOf = p => _clips.FirstOrDefault(c => c.Path == p)?.Seconds is > 0 and var s ? s : 10;
        _headers.RenderTransform = _headersShift;
        // A canvas, because any other panel cuts the headers off at its own height before they are scrolled.
        var headerClip = new Canvas { ClipToBounds = true, Margin = new Thickness(0, ProjectTimeline.Ruler, 0, 0) };
        headerClip.Children.Add(_headers);
        var tl = new Grid();
        tl.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        tl.ColumnDefinitions.Add(new ColumnDefinition());
        tl.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tl.RowDefinitions.Add(new RowDefinition());
        tl.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tl.Children.Add(headerClip);
        Grid.SetColumn(_timeline, 1); tl.Children.Add(_timeline);
        Grid.SetColumn(_scroll, 1); Grid.SetRow(_scroll, 1); tl.Children.Add(_scroll);
        Grid.SetColumn(_scrollY, 2); tl.Children.Add(_scrollY);
        var timelineBox = new Border { Child = tl, Background = Brand.Brush("Panel"), CornerRadius = new CornerRadius(12), Padding = new Thickness(8, 6, 8, 6) };

        var top = new DockPanel();
        DockPanel.SetDock(binBox, Dock.Left);
        DockPanel.SetDock(_effects, Dock.Right);
        top.Children.Add(binBox); top.Children.Add(_effects); top.Children.Add(preview);
        var grid = new Grid { Margin = new Thickness(24, 18, 24, 16) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_previewShare, GridUnitType.Star), MinHeight = 120 });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1 - _previewShare, GridUnitType.Star), MinHeight = 140 });
        var rows = new UIElement[] { header, top, tools, timelineBox };
        for (int i = 0; i < rows.Length; i++) { Grid.SetRow(rows[i], i); grid.Children.Add(rows[i]); }
        // Drag the edge between the preview and the tools to give either side more room.
        var splitter = new GridSplitter
        {
            Height = 10, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Transparent, Focusable = false,
            ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, ToolTip = T("Drag for a larger preview or timeline", "Sleep voor een grotere preview of tijdlijn"),
        };
        splitter.DragCompleted += (_, _) => _previewShare = top.ActualHeight / (top.ActualHeight + timelineBox.ActualHeight);
        Grid.SetRow(splitter, 2);
        grid.Children.Add(splitter);
        Content = grid;

        timelineBox.PreviewMouseDown += (_, _) => { _binActive = false; Focus(); };
        _timeline.SeekRequested += t => { _player.Seek(t); UpdateTime(); };
        _timeline.SelectionChanged += UpdateButtons;
        _timeline.Changed += done => { _dirty = true; if (done) Commit(); else _effects.Refresh(); };
        _effects.PreviewMouseDown += (_, _) => _binActive = false;
        _effects.Changed += () => { _dirty = true; _timeline.Invalidate(); _commitTimer.Stop(); _commitTimer.Start(); };
        _effects.SpeedPicked += speed => { Flush(); Edit(() => _project.SetSpeed(_timeline.Selection, speed)); };
        _effects.CrossPicked += s =>
        {
            if (_project.SetCross(_timeline.Selection, s)) { _dirty = true; _timeline.Invalidate(); _commitTimer.Stop(); _commitTimer.Start(); }
            Dispatcher.BeginInvoke(_effects.Refresh, DispatcherPriority.Input); // shows what is possible; not inside the slider's own change
        };
        _effects.ResetClicked += ResetEffects;
        _commitTimer.Tick += (_, _) => Commit();
        _timeline.ClipsDropped += (paths, track, t) => _ = AddClipsAsync(paths, track, t);
        _timeline.MenuRequested += TimelineMenu;
        _timeline.ViewChanged += SyncScroll;
        _timeline.SizeChanged += (_, _) => { if (!_fitted && _timeline.ActualWidth > 50) { _fitted = true; _timeline.ZoomToFit(); } };
        _scroll.ValueChanged += (_, _) => { if (!_syncingScroll) _timeline.SetView(_timeline.PixelsPerSecond, _scroll.Value, _timeline.OffsetY); };
        _scrollY.ValueChanged += (_, _) => { if (!_syncingScroll) _timeline.SetView(_timeline.PixelsPerSecond, _timeline.OffsetX, _scrollY.Value); };
        _player.Stopped += () => { _play.Content = "▶"; _timeline.Position = _player.Position; UpdateTime(); };
        _pool.Loaded += () => { _dirty = true; _timeline.Invalidate(); BuildHeaders(); };
        _rescan.Tick += (_, _) => { _rescan.Stop(); ScanClips(); };
        Loaded += (_, _) => { if (Window.GetWindow(this) is { } w) w.PreviewKeyDown += OnKey; CompositionTarget.Rendering += OnFrame; Focus(); };
        Unloaded += (_, _) => { if (Window.GetWindow(this) is { } w) w.PreviewKeyDown -= OnKey; CompositionTarget.Rendering -= OnFrame; };

        ScanClips();
        WatchClips();
        ProjectReplaced();
    }

    static Button Tool(string text, string tip) => new() { Content = text, ToolTip = tip, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 4, 4) };
    static Button Glyph(string glyph, string tip) => new()
    {
        Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 },
        ToolTip = tip, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 4, 4),
    };
    static FrameworkElement Gap() => new Border { Width = 6 };
    static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    // ---------- clip list ----------

    void ScanClips()
    {
        var old = _clips.ToDictionary(c => c.Path);
        _clips = ClipStorage.Clips(_clipsFolder).Select(f => old.GetValueOrDefault(f.FullName) ?? new BinClip
        {
            Path = f.FullName, Name = f.Directory!.Name, Info = $"{f.LastWriteTime:d MMM HH:mm}",
        }).ToList();
        FilterClips();
    }

    void FilterClips()
    {
        var words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = _clips.Where(c => words.All(w => Path.GetRelativePath(_clipsFolder, c.Path).Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        _bin.ItemsSource = shown;
        _binEmpty.Text = shown.Count > 0 ? "" : _clips.Count == 0
            ? T($"No clips yet. Press {App.Settings.Hotkey} in a game.", $"Nog geen clips. Druk op {App.Settings.Hotkey} in een game.")
            : T("No clips match this search.", "Geen clips met deze zoekterm.");
    }

    void WatchClips()
    {
        if (!Directory.Exists(_clipsFolder)) return;
        _watcher = new FileSystemWatcher(_clipsFolder, "*.mp4") { IncludeSubdirectories = true, EnableRaisingEvents = true };
        void Changed() => Dispatcher.BeginInvoke(() => { _rescan.Stop(); if (!_disposed) _rescan.Start(); });
        _watcher.Created += (_, _) => Changed(); _watcher.Deleted += (_, _) => Changed(); _watcher.Renamed += (_, _) => Changed();
    }

    static BinClip? ClipAt(object source)
    {
        for (var d = source as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBoxItem i) return i.DataContext as BinClip;
        return null;
    }

    void BinDrag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _binPressed == null) return;
        var d = e.GetPosition(_bin) - _binDown;
        if (Math.Abs(d.X) < 5 && Math.Abs(d.Y) < 5) return;
        var paths = SelectedClips();
        if (!paths.Contains(_binPressed.Path)) paths = new[] { _binPressed.Path };
        _binPressed = null;
        DragDrop.DoDragDrop(_bin, new DataObject(ProjectTimeline.ClipFormat, paths), DragDropEffects.Copy);
    }

    /// <summary>Selected clips in list order.</summary>
    string[] SelectedClips() => _bin.Items.Cast<BinClip>().Where(c => _bin.SelectedItems.Contains(c)).Select(c => c.Path).ToArray();

    void BinMenu(BinClip c)
    {
        if (!_bin.SelectedItems.Contains(c)) _bin.SelectedItem = c;
        var menu = new ContextMenu();
        menu.Items.Add(Item(T("Add to the end", "Achteraan toevoegen"), () => _ = AddClipsAsync(SelectedClips(), null, null)));
        menu.Items.Add(Item(T("Insert at the playhead", "Op de afspeelkop plaatsen"), () => _ = AddClipsAsync(SelectedClips(), null, _timeline.Position)));
        menu.Items.Add(Item(T("Copy", "Kopieer"), Copy, "Ctrl+C"));
        menu.PlacementTarget = _bin;
        menu.IsOpen = true;
    }

    static MenuItem Item(string text, Action a, string keys = "", bool enabled = true)
    {
        var m = new MenuItem { Header = text, InputGestureText = keys, IsEnabled = enabled };
        m.Click += (_, _) => a();
        return m;
    }

    /// <summary>Puts clips one after the other from <paramref name="at"/> on (null = after everything else). The playhead goes to their end when pasting.</summary>
    async Task AddClipsAsync(string[] paths, ProjectTrack? track, double? at, bool moveHead = false)
    {
        if (paths.Length == 0) return;
        List<ClipInfo> infos;
        try { infos = await Task.Run(() => paths.Select(ClipInfo.Probe).ToList()); }
        catch (Exception e) { Log.Warn($"add clip: {e.Message}"); Status(T("Cannot open this clip.", "Kan deze clip niet openen."), error: true); return; }
        if (_disposed) return;
        if (track != null && !_project.Tracks.Contains(track)) track = null; // removed or undone in the meantime
        bool first = _project.Empty;
        double t = at ?? _project.Length;
        Edit(() =>
        {
            _timeline.Selection.Clear();
            foreach (var i in infos) { _timeline.Selection.UnionWith(_project.AddClip(i, t, track)); t += i.Duration; }
            return true;
        });
        if (moveHead) SetHead(t);
        if (first) _timeline.ZoomToFit();
        else if (_timeline.X(t) > _timeline.ActualWidth) _timeline.SetView(_timeline.PixelsPerSecond, t * _timeline.PixelsPerSecond - _timeline.ActualWidth * 0.8, _timeline.OffsetY);
    }

    // ---------- editing ----------

    /// <summary>Runs a change (true = something changed) and makes it one undo step.</summary>
    void Edit(Func<bool> change) { if (change()) { _dirty = true; Commit(); } }

    /// <summary>Makes a change that is still waiting for its undo step final.</summary>
    void Flush() { if (_commitTimer.IsEnabled) Commit(); }

    void Commit()
    {
        _commitTimer.Stop();
        _timeline.Selection.IntersectWith(_project.Items.Select(i => i.Id));
        string now = _project.ToJson();
        if (now != _committed)
        {
            _undo.Push(_committed);
            _redo.Clear();
            _committed = now;
            _project.Save(_projectFile);
        }
        BuildHeaders();
        _timeline.SetView(_timeline.PixelsPerSecond, _timeline.OffsetX, _timeline.OffsetY);
        UpdateButtons();
    }

    void Undo() => Swap(_undo, _redo);
    void Redo() => Swap(_redo, _undo);

    void Swap(Stack<string> from, Stack<string> to)
    {
        Flush();
        if (from.Count == 0) return;
        to.Push(_committed);
        _committed = from.Pop();
        _project = Project.FromJson(_committed);
        _project.Save(_projectFile);
        ProjectReplaced();
    }

    void ProjectReplaced()
    {
        _timeline.Project = _project;
        _timeline.Selection.IntersectWith(_project.Items.Select(i => i.Id));
        BuildHeaders();
        _timeline.SetView(_timeline.PixelsPerSecond, _timeline.OffsetX, _timeline.OffsetY);
        _dirty = true;
        UpdateButtons();
    }

    /// <summary>New video tracks come on top, new audio tracks at the bottom; scrolls to it.</summary>
    void AddTrack(bool audio)
    {
        Edit(() => { _project.AddTrack(audio); return true; });
        _timeline.SetView(_timeline.PixelsPerSecond, _timeline.OffsetX, audio ? _timeline.MaxOffsetY : 0);
    }

    async Task AddMusicAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = T("Add music", "Muziek toevoegen"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Filter = T("Sound", "Geluid") + "|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.wma|" + T("All files", "Alle bestanden") + "|*.*",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) await AddMusicAsync(dlg.FileName);
    }

    async Task AddMusicAsync(string path)
    {
        ClipInfo info;
        try { info = await Task.Run(() => ClipInfo.Probe(path)); }
        catch (Exception e) { Log.Warn($"add music: {e.Message}"); Status(T("Cannot open this file.", "Kan dit bestand niet openen."), error: true); return; }
        if (_disposed) return;
        if (info.Audio.Count == 0 || info.Duration <= 0) { Status(T("There is no sound in this file.", "Er zit geen geluid in dit bestand."), error: true); return; }
        bool first = _project.Empty;
        Edit(() => { _timeline.Selection.Clear(); _timeline.Selection.UnionWith(_project.AddMusic(info)); return true; });
        if (first) _timeline.ZoomToFit();
        _timeline.SetView(_timeline.PixelsPerSecond, _timeline.OffsetX, _timeline.MaxOffsetY);
    }

    List<(ProjectItem Item, bool Sound)> SelectedItems() =>
        _project.Tracks.SelectMany(t => t.Items.Select(i => (i, t.Audio))).Where(x => _timeline.Selection.Contains(x.i.Id)).OrderBy(x => x.i.Start).ToList();

    /// <summary>The separate sound tracks in a clip of Clipt; empty for any other file.</summary>
    IReadOnlyList<int> ChannelsOf(ProjectItem i) =>
        _pool.Get(i.Path).Info is { } info && info.Sources.Count < info.Audio.Count ? info.Sources.Select(a => a.Index).ToList() : Array.Empty<int>();

    void SplitSound() => Edit(() => _project.SplitSound(_timeline.Selection, ChannelsOf));

    /// <summary>Name of a track: the channel when everything on it is of the same one, else its number.</summary>
    string HeaderOf(ProjectTrack t)
    {
        var names = t.Items.Select(i => i.Sound > 0 && _pool.Get(i.Path).Info is { } info && i.Sound < info.Audio.Count ? info.Audio[i.Sound].Title : "").Distinct().ToList();
        return names.Count == 1 && names[0].Length > 0 ? names[0] == T("Microphone", "Microfoon") ? "Mic" : names[0] : _project.NameOf(t);
    }

    void ResetEffects() => Edit(() => { _project.SetCross(_timeline.Selection, 0); foreach (var (i, _) in SelectedItems()) i.CopyEffects(new ProjectItem()); return true; });

    void CopyEffects()
    {
        var sel = SelectedItems();
        _copiedPicture = sel.FirstOrDefault(s => !s.Sound).Item?.Clone();
        _copiedSound = sel.FirstOrDefault(s => s.Sound).Item?.Clone();
    }

    void PasteEffects() => Edit(() =>
    {
        foreach (var (i, sound) in SelectedItems()) if ((sound ? _copiedSound : _copiedPicture) is { } from) i.CopyEffects(from);
        return true;
    });

    void Split() => Edit(() => _project.Split(_timeline.Position, _timeline.Selection) > 0);

    void DeleteSelected()
    {
        if (_timeline.Selection.Count > 0) Edit(() => { _project.Remove(_timeline.Selection); return true; });
    }

    void Copy()
    {
        if (_binActive && SelectedClips() is { Length: > 0 } clips) { _clipboardClips = clips; _clipboard.Clear(); }
        else if (_timeline.Selection.Count > 0) { _clipboard = _project.Copy(_timeline.Selection); _clipboardClips = Array.Empty<string>(); }
        UpdateButtons();
    }

    /// <summary>Pastes at the playhead, which then moves to the end: pasting again continues after it.</summary>
    async Task PasteAsync()
    {
        double t = _timeline.Position;
        if (_clipboardClips.Length > 0) { await AddClipsAsync(_clipboardClips, null, t, moveHead: true); return; }
        if (_clipboard.Count == 0) return;
        Edit(() =>
        {
            var added = _project.Paste(_clipboard, t);
            _timeline.Selection.Clear();
            _timeline.Selection.UnionWith(added);
            return true;
        });
        SetHead(t + _clipboard.Max(c => c.Item.End));
    }

    void SetHead(double t)
    {
        t = Math.Clamp(t, 0, Math.Max(_project.Length, 0));
        _timeline.Position = t;
        _player.Seek(t);
        UpdateTime();
    }

    void TimelineMenu(double t, ProjectItem? item)
    {
        var menu = new ContextMenu();
        if (item != null)
        {
            menu.Items.Add(Item(T("Cut here", "Knip hier"), () => Edit(() => _project.Split(t, _timeline.Selection) > 0)));
            menu.Items.Add(Item(T("Copy", "Kopieer"), Copy, "Ctrl+C"));
            menu.Items.Add(Item(T("Delete", "Verwijder"), DeleteSelected, "Del"));
            bool crossed = SelectedItems().Any(s => s.Item.Cross > 0);
            menu.Items.Add(Item(crossed ? T("Remove crossfade", "Overvloeien weghalen") : T("Crossfade from the previous piece", "Laat het vorige stuk overvloeien"), () => Edit(() => _project.SetCross(_timeline.Selection, crossed ? 0 : 1))));
            menu.Items.Add(Item(T("Copy effects", "Effecten kopiëren"), CopyEffects));
            menu.Items.Add(Item(T("Paste effects", "Effecten plakken"), PasteEffects, enabled: _copiedPicture != null || _copiedSound != null));
            if (SelectedItems().Any(s => s.Sound && s.Item.Sound == 0 && ChannelsOf(s.Item).Count > 1))
                menu.Items.Add(Item(T("Split sound into channels", "Geluid splitsen in kanalen"), SplitSound));
            if (SelectedItems().Any(s => s.Item.Sound > 0))
                menu.Items.Add(Item(T("Join the channels again", "Kanalen weer samenvoegen"), () => Edit(() => _project.JoinSound(_timeline.Selection))));
            if (_project.Items.Any(i => i.Link != 0 && _timeline.Selection.Contains(i.Id)))
                menu.Items.Add(Item(T("Unlink video and audio", "Video en audio loskoppelen"), () => Edit(() => { _project.Unlink(_timeline.Selection); _timeline.Selection.Clear(); _timeline.Selection.Add(item.Id); return true; })));
        }
        menu.Items.Add(Item(T("Paste here", "Plak hier"), () => { SetHead(t); _timeline.Position = t; _ = PasteAsync(); }, enabled: _clipboard.Count > 0 || _clipboardClips.Length > 0));
        menu.Items.Add(Item(T("Close all gaps", "Alle gaten sluiten"), () => Edit(_project.CloseGaps), enabled: !_project.Empty));
        menu.PlacementTarget = _timeline;
        menu.IsOpen = true;
    }

    // ---------- track headers ----------

    void BuildHeaders()
    {
        _headers.Children.Clear();
        foreach (var (track, _, h) in _timeline.Rows())
        {
            var row = new DockPanel { Height = h, Margin = new Thickness(0, 0, 8, ProjectTimeline.RowGap) };
            var toggle = Glyph(track.Audio ? (track.Off ? "\uE74F" : "\uE767") : (track.Off ? "\uED1A" : "\uE7B3"),
                track.Audio ? T("Mute / unmute this track", "Spoor dempen / aanzetten") : T("Hide / show this track", "Spoor verbergen / tonen"));
            var remove = Glyph("\uE711", T("Remove this track", "Spoor verwijderen"));
            foreach (var b in new[] { toggle, remove }) { b.Padding = new Thickness(0); b.Width = b.Height = 26; b.Margin = new Thickness(4, 0, 0, 0); b.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(b, Dock.Right); }
            if (track.Off) ((TextBlock)toggle.Content).Foreground = Brand.Brush("Flare");
            remove.Visibility = _project.Kind(track.Audio).Count > 1 ? Visibility.Visible : Visibility.Hidden;
            toggle.Click += (_, _) => Edit(() => { track.Off = !track.Off; return true; });
            remove.Click += (_, _) => Edit(() => _project.Tracks.Remove(track));
            row.Children.Add(remove); row.Children.Add(toggle);
            row.Children.Add(new TextBlock { Text = HeaderOf(track), ToolTip = _project.NameOf(track), TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Foreground = Brand.Brush(track.Off ? "Faint" : "Text") });
            _headers.Children.Add(row);
        }
    }

    void SyncScroll()
    {
        _headersShift.Y = -_timeline.OffsetY;
        _syncingScroll = true;
        _scroll.Maximum = _timeline.MaxOffsetX;
        _scroll.ViewportSize = Math.Max(1, _timeline.ActualWidth);
        _scroll.LargeChange = _scroll.ViewportSize * 0.8;
        _scroll.SmallChange = 40;
        _scroll.Value = _timeline.OffsetX;
        _scrollY.Visibility = _timeline.MaxOffsetY > 0 ? Visibility.Visible : Visibility.Hidden; // keeps its place: nothing jumps
        _scrollY.Maximum = _timeline.MaxOffsetY;
        _scrollY.ViewportSize = Math.Max(1, _timeline.ActualHeight - ProjectTimeline.Ruler);
        _scrollY.LargeChange = _scrollY.ViewportSize * 0.8;
        _scrollY.SmallChange = 30;
        _scrollY.Value = _timeline.OffsetY;
        _syncingScroll = false;
    }

    // ---------- playing ----------

    void OnFrame(object? sender, EventArgs e)
    {
        // Heavier work for whatever changed since the last frame, once.
        if (_dirty) { _dirty = false; _player.Update(_project, _pool); UpdateTime(); }
        if (!_player.Playing) return;
        _timeline.Position = _player.Position;
        _timeline.Follow();
        UpdateTime();
    }

    void TogglePlay()
    {
        if (_player.Playing) _player.Pause(); else if (!Busy) _player.Play();
        _play.Content = _player.Playing ? "❚❚" : "▶";
    }

    void PausePlayer() { _player.Pause(); _play.Content = "▶"; }

    void UpdateTime() => _time.Text = $"{Timeline.Format(_timeline.Position)} / {Timeline.Format(_project.Length)}";

    void UpdateButtons()
    {
        bool sel = _timeline.Selection.Count > 0, any = !_project.Empty;
        _split.IsEnabled = _play.IsEnabled = _new.IsEnabled = any;
        _delete.IsEnabled = sel;
        _copy.IsEnabled = sel || (_binActive && _bin.SelectedItems.Count > 0);
        _paste.IsEnabled = _clipboard.Count > 0 || _clipboardClips.Length > 0;
        _undoBtn.IsEnabled = _undo.Count > 0;
        _redoBtn.IsEnabled = _redo.Count > 0;
        _export.IsEnabled = _exportSmall.IsEnabled = any && !Busy;
        _cancel.Visibility = Busy ? Visibility.Visible : Visibility.Hidden;
        _effects.Show(SelectedItems());
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.Z when ctrl && shift: Redo(); break;
            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.C when ctrl: Copy(); break;
            case Key.X when ctrl: if (!_binActive) { Copy(); DeleteSelected(); } break;
            case Key.V when ctrl: _ = PasteAsync(); break;
            case Key.A when ctrl && !_binActive:
                _timeline.Selection.UnionWith(_project.Items.Select(i => i.Id)); _timeline.Invalidate(); UpdateButtons(); break;
            case Key.S when mods == ModifierKeys.None: Split(); break;
            case Key.Delete or Key.Back when !_binActive: DeleteSelected(); break;
            case Key.Space: TogglePlay(); break;
            case Key.Left when !_binActive: PausePlayer(); SetHead(_timeline.Position - (shift ? 1 : 1 / 60.0)); break;
            case Key.Right when !_binActive: PausePlayer(); SetHead(_timeline.Position + (shift ? 1 : 1 / 60.0)); break;
            case Key.Home when !_binActive: SetHead(0); break;
            case Key.End when !_binActive: SetHead(_project.Length); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------- export ----------

    void Status(string text, bool error = false)
    {
        _status.Text = text;
        _status.ToolTip = text;
        _status.Foreground = Brand.Brush(error ? "Flare" : "Dim");
    }

    async Task ExportAsync(bool small)
    {
        if (Busy || _project.Empty) return;
        var paths = _project.Items.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.FirstOrDefault(p => !File.Exists(p)) is { } gone)
        {
            Status(T($"A clip on the timeline is missing: {Path.GetFileName(gone)}", $"Een clip op de tijdlijn ontbreekt: {Path.GetFileName(gone)}"), error: true);
            return;
        }
        var s = App.Settings;
        string folder = Directory.Exists(s.LastExportFolder) ? s.LastExportFolder : s.ExportsFolder;
        Directory.CreateDirectory(folder);
        var dlg = new SaveFileDialog
        {
            Title = T("Save video", "Video opslaan"),
            InitialDirectory = folder,
            FileName = $"{T("Compilation", "Compilatie")} {DateTime.Now:yyyy-MM-dd HH-mm}{(small ? $" ({s.SizeLimitMB}MB)" : "")}.mp4",
            Filter = T("MP4 video (*.mp4)|*.mp4", "MP4-video (*.mp4)|*.mp4"),
            DefaultExt = ".mp4", AddExtension = true, OverwritePrompt = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        string output = dlg.FileName;
        if (paths.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)))
        {
            Status(T("Pick another name: this is one of the clips on the timeline.", "Kies een andere naam: dit is een van de clips op de tijdlijn."), error: true);
            return;
        }
        s.LastExportFolder = Path.GetDirectoryName(output)!;
        App.SaveSettings();
        PausePlayer();
        _exportCts = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.Visibility = Visibility.Visible;
        _showFile.Visibility = Visibility.Hidden;
        Status(small ? T($"Making the {s.SizeLimitMB} MB version (2 passes)…", $"Bezig met {s.SizeLimitMB} MB-versie (2 passes)…") : T("Exporting…", "Bezig met exporteren…"));
        UpdateButtons();
        var progress = new Progress<double>(p => _progress.Value = p);
        var project = Project.FromJson(_project.ToJson()); // editing can go on meanwhile
        var sw = Stopwatch.StartNew();
        try
        {
            var infos = await Task.Run(() => paths.ToDictionary(p => p, ClipInfo.Probe, StringComparer.OrdinalIgnoreCase));
            string extra = "";
            if (small)
            {
                var plan = await ProjectExporter.ExportSmallAsync(project, infos, s.SizeLimitMB, output, progress, _exportCts.Token);
                extra = $" ({plan.Label}, {new FileInfo(output).Length / 1e6:0.00} MB)";
            }
            else await ProjectExporter.ExportAsync(project, infos, output, progress, _exportCts.Token);
            _lastExport = output;
            bool clip = false;
            if (s.ClipboardAfterExport)
                try { Clipboard.SetFileDropList(new StringCollection { output }); clip = true; }
                catch (Exception e) { Log.Warn($"clipboard: {e.Message}"); }
            Status((clip ? T("Saved and copied to the clipboard", "Opgeslagen en op klembord gezet") : T("Saved", "Opgeslagen")) + extra + $" in {sw.Elapsed.TotalSeconds:0} s.");
            _showFile.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            Status(T("Export cancelled.", "Export geannuleerd."));
            try { File.Delete(output); } catch { }
        }
        catch (Exception e)
        {
            Log.Error("project export", e);
            Status(e.Message, error: true);
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            _progress.Visibility = Visibility.Hidden;
            UpdateButtons();
        }
    }

    // ---------- dev checks ----------

    /// <summary>Dev check, silent: fill the timeline, drag with simulated mouse steps, copy/paste, play over a cut. Returns a summary.</summary>
    internal async Task<string> SmokeAsync()
    {
        _player.Silent = true;
        var paths = _clips.Select(c => c.Path).Take(3).ToArray();
        await AddClipsAsync(paths, null, null);
        while (_pool.Loading > 0) await Task.Delay(50);
        await Task.Delay(200);
        string Dump() => string.Join(" ", _project.Tracks.Select(t => $"{_project.NameOf(t)}[{string.Join(" ", t.Items.Select(i => $"{i.Start:0.0}-{i.End:0.0}"))}]"));
        var log = new List<string>();
        void Say(string t) { log.Add(t); Log.Info("smoke studio: " + t); }
        Say("added " + Dump());

        // Drag the 2nd clip to V2 and 3 s to the left, in steps, measuring the time per step.
        var item = _project.Kind(false)[0].Items[1];
        var rows = _timeline.Rows().ToList();
        double y1 = rows.First(r => _project.NameOf(r.Track) == "V1").Y + 20, y2 = rows.First(r => _project.NameOf(r.Track) == "V2").Y + 20;
        double x = _timeline.X(item.Start + item.Length / 2);
        _timeline.Selection.Clear();
        _timeline.Down(new Point(x, y1), ModifierKeys.None);
        _timeline.WorstFrame = 0;
        for (int i = 1; i <= 30; i++)
        {
            _timeline.Move(new Point(x - 3 * _timeline.PixelsPerSecond * i / 30, i < 15 ? y1 : y2));
            await Task.Delay(16);
        }
        _timeline.Up();
        Say($"moved {Dump()} (worst frame {_timeline.WorstFrame:0.0} ms)");

        // Pull the start of the last clip 1 s to the right (its sound follows), then far to the left (stops at the start of the source).
        var last = _project.Kind(false)[0].Items[^1];
        foreach (double by in new[] { 1.0, -5.0 })
        {
            double ex = _timeline.X(last.Start) + 2;
            _timeline.Down(new Point(ex, y1), ModifierKeys.None);
            _timeline.Move(new Point(ex + by * _timeline.PixelsPerSecond, y1));
            _timeline.Up();
            Say($"trim {by:+0;-0} s: {Dump()} in={last.In:0.0}");
        }

        SetHead(2); _timeline.Selection.Clear();
        Split(); Say("split " + Dump());
        _timeline.Selection.UnionWith(_project.WithLinks(new[] { _project.Kind(false)[0].Items[0].Id }));
        _binActive = false;
        Copy(); SetHead(_project.Length); await PasteAsync(); Say("pasted " + Dump());
        Undo(); Undo(); Say("undo x2 " + Dump()); Redo(); Redo(); Say("redo x2 " + Dump());

        for (int i = 0; i < 8; i++) AddTrack(true);
        AddTrack(false);
        AddTrack(true); // scrolled to the bottom: the render must show the names of the last tracks
        double cut = _project.Kind(false)[1].Items[^1].Start;
        SetHead(cut - 0.7); await Task.Delay(500);
        TogglePlay(); await Task.Delay(2000);
        Say($"playing={_player.Playing} from {cut - 0.7:0.0} pos={_player.Position:0.0} mem={Process.GetCurrentProcess().PrivateMemorySize64 / 1e6:0} MB");
        return string.Join("\n  ", log);
    }

    /// <summary>Dev check, silent: effects through the panel and the timeline, music, undo, and how smoothly it plays.</summary>
    internal async Task SmokeEffectsAsync(string music, int tab)
    {
        _player.Silent = true;
        void Say(string t) => Log.Info("smoke effects: " + t);
        string Dump() => string.Join(" ", _project.Tracks.Select(t => $"{_project.NameOf(t)}[{string.Join(" ", t.Items.Select(i => $"{i.Start:0.0}-{i.End:0.0}{(i.Speed != 1 ? $"x{i.Speed}" : "")}{(i.FadeIn + i.FadeOut > 0 ? $"f{i.FadeIn:0.0}/{i.FadeOut:0.0}" : "")}"))}]"));
        await AddClipsAsync(_clips.Select(c => c.Path).Take(3).ToArray(), null, null);
        await AddMusicAsync(music);
        while (_pool.Loading > 0) await Task.Delay(50);
        Say("clips + music " + Dump());
        ProjectItem V(int n) => _project.Kind(false)[0].Items[n];
        void Pick(int n) { _timeline.Selection.Clear(); _timeline.Selection.UnionWith(_project.WithLinks(new[] { V(n).Id })); UpdateButtons(); _timeline.Invalidate(); }

        Pick(1); _project.SetSpeed(_timeline.Selection, 0.5); _dirty = true; Commit(); Say("2nd at half speed " + Dump());
        Undo(); Say("undo " + Dump()); Redo();
        Pick(1); _project.SetSpeed(_timeline.Selection, 2); _dirty = true; Commit(); Say("2nd at double speed " + Dump());

        // Drag the fade dots of the 1st clip.
        Pick(0); _timeline.ZoomToFit(); await Task.Delay(100);
        double y = _timeline.Rows().First(r => _project.NameOf(r.Track) == "V1").Y + 8, x0 = _timeline.X(V(0).Start) + 14, x1 = _timeline.X(V(0).End) - 14;
        foreach (var (x, by) in new[] { (x0, 1.0), (x1, -0.5) })
        {
            _timeline.Down(new Point(x, y), ModifierKeys.None);
            for (int k = 1; k <= 5; k++) { _timeline.Move(new Point(x + by * k / 5 * _timeline.PixelsPerSecond, y)); await Task.Delay(16); }
            _timeline.Up();
        }
        Say("fades dragged " + Dump());

        // Values through the panel's own path: set, wait for the undo step, undo, redo.
        int steps = _undo.Count;
        _effects.SmokeSet(i => { i.Look = "vivid"; i.Zoom = 1.6; i.Text = T("Clip of the week", "Clip van de week"); i.Vignette = true; });
        await Task.Delay(700);
        Say($"panel: {_undo.Count - steps} undo step, look={V(0).Look}");
        CopyEffects(); Pick(2); PasteEffects(); Say($"pasted on 3rd: look={V(2).Look} zoom={V(2).Zoom} text={V(2).Text}");
        Undo(); Say($"undo: look='{V(2).Look}'"); Redo();
        _project.Remove(_project.WithLinks(new[] { V(1).Id })); _dirty = true; Commit(); Say("gap " + Dump());
        Edit(_project.CloseGaps); Say("closed (music stays) " + Dump());
        foreach (double speed in new[] { 1.0, 4 })
        {
            Pick(0); _project.SetSpeed(_timeline.Selection, speed); _dirty = true; Commit();
            SetHead(0); await Task.Delay(400);
            _player.Pictures = 0; _player.SlowestPicture = 0;
            double length = Math.Min(2, V(0).Length);
            TogglePlay(); await Task.Delay((int)(length * 1000)); double at = _player.Position; PausePlayer();
            Say($"played {at:0.00} s at {speed}x: {_player.Pictures / Math.Max(0.1, at):0} pictures/s, slowest {_player.SlowestPicture:0.0} ms");
        }
        Undo();
        // Crossfade: on, longer than possible, off again, on; then play over it.
        V(0).FadeOut = V(1).FadeIn = 0; // a crossfade takes the place of these
        string before = Dump();
        Pick(1); foreach (double s in new[] { 1, 3.0, 0 }) { _project.SetCross(_timeline.Selection, s); Say($"crossfade {s} s → {V(1).Cross:0.0}: {Dump()}"); }
        Say("back to where it was: " + (before == Dump()));
        Edit(() => _project.SetCross(_timeline.Selection, 1));
        SetHead(V(1).Start - 0.6); await Task.Delay(500);
        _player.Pictures = 0; _player.SlowestPicture = 0;
        double p0 = _timeline.Position; TogglePlay(); await Task.Delay(2000); double p1 = _player.Position; PausePlayer();
        Say($"played over the crossfade {p0:0.0}-{p1:0.0}: {_player.Pictures / (p1 - p0):0} pictures/s, slowest {_player.SlowestPicture:0.0} ms");
        // Sound of every clip per channel, and back.
        string whole = Dump();
        _timeline.Selection.Clear(); _timeline.Selection.UnionWith(_project.Items.Select(i => i.Id));
        SplitSound();
        for (int k = 0; k < 100 && (_pool.Loading > 0 || k == 0); k++) await Task.Delay(50);
        Say($"split: {Dump()} | tracks {string.Join(", ", _project.Kind(true).Select(HeaderOf))} | links {string.Join(" ", _project.Items.GroupBy(i => i.Link).Select(g => $"{g.Key}:{g.Count()}"))}");
        string split = Dump();
        Edit(() => _project.JoinSound(_timeline.Selection));
        Say("joined, same as before: " + (Dump().Split(" A")[..2].SequenceEqual(whole.Split(" A")[..2]) && _project.Items.All(i => i.Sound == 0)));
        Undo();
        Say("undo: split again " + (Dump() == split));
        await Task.Delay(300);
        if (tab == 0) { SetHead(V(1).Start + 0.5); _effects.Open(0); _timeline.ZoomToFit(); await Task.Delay(600); return; }
        Pick(0); _effects.Open(tab); SetHead(1.2);
        _timeline.ZoomToFit(); _timeline.SetView(_timeline.PixelsPerSecond, 0, 0);
        await Task.Delay(600);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Flush();
        _exportCts?.Cancel();
        _watcher?.Dispose();
        _rescan.Stop();
        CompositionTarget.Rendering -= OnFrame;
        _pool.Dispose();
        _player.Dispose();
    }
}
