using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Clipt.Controls;
using Clipt.Core;
using Clipt.Media;
using Microsoft.Win32;

namespace Clipt.Views;

/// <summary>
/// Editor: preview with crop frame, timeline with trim + cuts, per-track volume/mute/solo, undo/redo,
/// export original / size-limited. All edits live in a ClipEdit that is saved next to the clip.
/// </summary>
public sealed class EditorView : UserControl, IDisposable
{
    readonly string _path;
    readonly Action _back;
    readonly Grid _previewHost = new() { Background = Brand.Brush("Bg") };
    readonly Image _preview = new() { Stretch = Stretch.Uniform };
    readonly CropOverlay _crop = new();
    readonly TextBlock _loading = new() { Text = T("Loading clip…", "Clip laden…"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brand.Brush("Dim") };
    readonly Timeline _timeline = new() { Margin = new Thickness(0, 10, 0, 0) };
    readonly Button _play = new() { Content = "▶", Width = 46, FontSize = 15, Padding = new Thickness(0, 6, 0, 6), ToolTip = T("Play / pause (space)", "Afspelen / pauze (spatie)") };
    readonly TextBlock _time = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0), FontFamily = Brand.Mono };
    readonly TextBlock _sel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), MinWidth = 190 };
    readonly Button _cropBtn = Tool(T("Crop [C]", "Bijsnijden [C]"), T("Drag a frame over the picture; Enter or C = done", "Kader over het beeld slepen; Enter of C = klaar"));
    readonly ComboBox _cropPreset = new() { Width = 200, MinWidth = 0, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button _undoBtn = Glyph("\uE7A7", T("Undo (Ctrl+Z)", "Ongedaan maken (Ctrl+Z)")), _redoBtn = Glyph("\uE7A6", T("Redo (Ctrl+Y)", "Opnieuw (Ctrl+Y)"));
    readonly StackPanel _mixer = new();
    readonly Button _exportOriginal = new() { Content = T("Export original", "Exporteer origineel"), Margin = new Thickness(0, 0, 0, 8) };
    readonly Button _exportSmall = new() { Margin = new Thickness(0, 0, 0, 8), Style = Brand.Style("AccentButton") };
    readonly TextBlock _smallInfo = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Height = 34 };
    readonly ProgressBar _progress = new() { Maximum = 1, Visibility = Visibility.Hidden, Margin = new Thickness(0, 6, 0, 6) };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    readonly Button _cancel = new() { Content = T("Cancel", "Annuleren"), Visibility = Visibility.Hidden, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
    readonly Button _showFile = new() { Content = T("Open folder", "Map openen"), Visibility = Visibility.Hidden, Padding = new Thickness(10, 4, 10, 4) };

    static readonly (string Label, string Value, double? Aspect)[] CropPresets =
    {
        (T("No crop", "Niet bijsnijden"), "none", null), (T("Free", "Vrij"), "free", null), ("16:9", "16:9", 16.0 / 9), ("9:16 (Shorts/TikTok)", "9:16", 9.0 / 16),
        ("1:1", "1:1", 1), ("4:3", "4:3", 4.0 / 3),
    };

    ClipInfo? _info;
    ClipEdit? _edit;
    ClipPlayer? _player;
    CancellationTokenSource? _exportCts;
    readonly CancellationTokenSource _loadCts = new();
    string? _lastExport;
    bool _disposed, _syncing, _dirty, _dirtyWaves;
    double? _selT; // time the user clicked: the piece around it is "selected" for the cut tool

    // Undo: _committed is the saved state; changes are committed 400 ms after the last one (one step per drag).
    readonly DispatcherTimer _commitTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly Stack<string> _undo = new(), _redo = new();
    string _committed = "";

    public bool Busy => _exportCts != null;

    public EditorView(string path, Action back)
    {
        _path = path;
        _back = back;
        _commitTimer.Tick += (_, _) => Commit();
        Focusable = true;

        // Top bar
        var backBtn = new Button { Content = "← Clips", Padding = new Thickness(10, 5, 10, 5) };
        backBtn.Click += (_, _) => _back();
        var title = new TextBlock
        {
            Text = $"{Path.GetFileName(Path.GetDirectoryName(path))}  ·  {File.GetLastWriteTime(path):d MMM yyyy HH:mm}",
            FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0),
        };
        var delete = new Button { Content = T("Delete", "Verwijderen"), Padding = new Thickness(10, 5, 10, 5), Style = (Style)FindResource("FlareButton") };
        delete.Click += (_, _) => DeleteClip();
        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(delete, Dock.Right);
        topBar.Children.Add(delete);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(backBtn);
        left.Children.Add(title);
        topBar.Children.Add(left);

        _previewHost.Children.Add(_preview);
        _previewHost.Children.Add(_crop);
        _previewHost.Children.Add(_loading);
        var previewBorder = new Border { Child = _previewHost, CornerRadius = new CornerRadius(12), ClipToBounds = true, Background = (Brush)FindResource("Bg") };

        // Tool row
        var setIn = Tool(T("Start here [I]", "Start hier [I]"), T("Start of the clip at the playhead", "Begin van de clip op de afspeelkop"));
        var setOut = Tool(T("End here [O]", "Einde hier [O]"), T("End of the clip at the playhead", "Einde van de clip op de afspeelkop"));
        var split = Tool(T("Cut [S]", "Knip [S]"), T("Cut at the playhead", "Knip op de afspeelkop"));
        var remove = Tool(T("Remove/restore piece [Del]", "Stuk weg/terug [Del]"), T("Take the selected piece (click it in the timeline) out, or put it back", "Het geselecteerde stuk (klik erop in de tijdlijn) eruit halen of terugzetten"));
        split.Style = remove.Style = (Style)FindResource("FlareButton"); // cutting = Flare (BRAND.md §3)
        var reset = Tool(T("Reset all", "Herstel alles"), T("Whole clip, no cuts/crop, volumes 100%", "Hele clip, geen knippen/bijsnijden, volumes 100%"));
        _play.Click += (_, _) => TogglePlay();
        setIn.Click += (_, _) => SetIn();
        setOut.Click += (_, _) => SetOut();
        split.Click += (_, _) => Split();
        remove.Click += (_, _) => ToggleRemove();
        reset.Click += (_, _) => ResetEdit();
        _cropBtn.Click += (_, _) => ToggleCropEditing();
        _undoBtn.Click += (_, _) => Undo();
        _redoBtn.Click += (_, _) => Redo();
        foreach (var p in CropPresets) _cropPreset.Items.Add(new ComboBoxItem { Content = p.Label, Tag = p.Value });
        _cropPreset.SelectionChanged += (_, _) => { if (!_syncing) CropPresetChosen(); };
        _crop.CropChanged += final => CropDragged(final);

        var tools = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var c in new UIElement[] { _play, _time, Gap(), setIn, setOut, Gap(), split, remove, Gap(), _cropBtn, _cropPreset, Gap(), _undoBtn, _redoBtn, reset, _sel })
            tools.Children.Add(c);

        // Bottom: mixer (left) + export (right)
        var mixerBox = Panel("AUDIO", _mixer);
        var export = new StackPanel();
        _exportOriginal.Click += (_, _) => _ = ExportAsync(small: false);
        _exportSmall.Click += (_, _) => _ = ExportAsync(small: true);
        _cancel.Click += (_, _) => _exportCts?.Cancel();
        _showFile.Click += (_, _) => { if (_lastExport != null) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExport}\"") { UseShellExecute = true }); };
        _smallInfo.Foreground = (Brush)FindResource("Dim");
        // Every part keeps its space (Hidden, fixed heights): the panel never changes height, so the preview never jumps.
        _status.Height = 34;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        actions.Children.Add(_cancel);
        actions.Children.Add(_showFile);
        foreach (var c in new UIElement[] { _exportOriginal, _exportSmall, _smallInfo, _progress, _status, actions }) export.Children.Add(c);
        var exportBox = Panel("EXPORT", export);
        exportBox.Width = 290;
        exportBox.Margin = new Thickness(12, 0, 0, 0);

        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(exportBox, Dock.Right);
        bottom.Children.Add(exportBox);
        bottom.Children.Add(mixerBox);

        var grid = new Grid { Margin = new Thickness(24, 18, 24, 16) };
        for (int i = 0; i < 5; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        Add(grid, topBar, 0); Add(grid, previewBorder, 1); Add(grid, tools, 2); Add(grid, _timeline, 3); Add(grid, bottom, 4);
        Content = grid;

        _timeline.SeekRequested += t => { _player?.Seek(t); _timeline.Position = t; UpdateTime(); };
        _timeline.Clicked += t => { _selT = t; SyncTimeline(); };
        _timeline.SplitMoved += (i, t) =>
        {
            if (_edit == null || i < 0 || i >= _edit.Splits.Count) return;
            var sel = _selT is double st ? SegmentAt(st) : null;
            double old = _edit.Splits[i], now = _edit.MoveSplit(i, t);
            if (sel is var (a, b)) // keep the same piece selected
            {
                if (Math.Abs(a - old) < 1e-4) a = now;
                if (Math.Abs(b - old) < 1e-4) b = now;
                _selT = (a + b) / 2;
            }
            QueueEditChanged();
        };
        _timeline.RightClicked += ShowTimelineMenu;
        _timeline.TrimChanged += () =>
        {
            if (_edit == null) return;
            _edit.In = _timeline.In; _edit.Out = _timeline.Out;
            QueueEditChanged();
        };
        _timeline.LaneState = i => _edit == null ? (1f, true) : (_edit.Volumes[i], _edit.Audible(i));
        Loaded += (_, _) => { var w = Window.GetWindow(this); if (w != null) w.PreviewKeyDown += OnKey; CompositionTarget.Rendering += OnFrame; };
        Unloaded += (_, _) => { var w = Window.GetWindow(this); if (w != null) w.PreviewKeyDown -= OnKey; CompositionTarget.Rendering -= OnFrame; };
        SetEnabled(false);
        _ = LoadAsync();
    }

    static Button Tool(string text, string tip) => new() { Content = text, ToolTip = tip, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 4, 4) };
    static Button Glyph(string glyph, string tip) => new()
    {
        Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 },
        ToolTip = tip, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 4, 4),
    };
    static FrameworkElement Gap() => new Border { Width = 12 };
    static void Add(Grid g, UIElement e, int row) { Grid.SetRow(e, row); g.Children.Add(e); }

    Border Panel(string title, UIElement content)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2"), Margin = new Thickness(0, 0, 0, 8) });
        s.Children.Add(content);
        return new Border { Child = s, Background = (Brush)FindResource("Panel"), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12, 16, 12) };
    }

    async Task LoadAsync()
    {
        try
        {
            var ct = _loadCts.Token;
            var (info, tracks) = await Task.Run(() =>
            {
                var i = ClipInfo.Probe(_path);
                return (i, DecodedTrack.DecodeAll(i, i.Sources, ct));
            }, ct);
            if (_disposed) return;
            _info = info;
            _edit = ClipEdit.Load(_path, info);
            _committed = _edit.ToJson();
            _player = new ClipPlayer(info, tracks);
            _player.Stopped += () => { _play.Content = "▶"; UpdateTime(); };
            _preview.Source = _player.Bitmap;
            _loading.Visibility = Visibility.Collapsed;
            _crop.SourceWidth = Math.Max(2, info.Width);
            _crop.SourceHeight = Math.Max(2, info.Height);

            _timeline.Duration = info.Duration;
            _timeline.Tracks = tracks;
            _timeline.InvalidateMeasure();
            SyncAll();
            _player.Seek(_edit.Kept().FirstOrDefault().Start);
            _timeline.Position = _edit.In;

            BuildMixer();
            SetEnabled(true);
            EditChanged(save: false, waves: true);
            _timeline.Redraw();
            Focus();
            Log.Info($"editor opened {_path} ({info.Width}x{info.Height}@{info.Fps:0.##}, {info.Duration:0.0}s, {tracks.Count} tracks)");

            _timeline.Strip = await Thumbnails.StripAsync(_path, info.Duration, Timeline.StripTiles);
            if (!_disposed) _timeline.Redraw();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Error("editor load", e);
            _loading.Text = T("Cannot open this clip:\n", "Kan deze clip niet openen:\n") + e.Message;
        }
    }

    // ---------- state sync ----------

    /// <summary>Pushes the edit into the player, the timeline and the crop frame.</summary>
    void SyncAll()
    {
        if (_edit == null || _player == null) return;
        _player.In = _edit.In;
        _player.Out = _edit.Out;
        for (int i = 0; i < _player.Volumes.Length; i++)
        {
            _player.Volumes[i] = _edit.Volumes[i];
            _player.Muted[i] = _edit.Muted[i];
            _player.Solo[i] = _edit.Solo[i];
        }
        _player.Removed = _edit.Removed.Select(r => (r[0], r[1])).ToArray();
        _timeline.In = _edit.In;
        _timeline.Out = _edit.Out;
        _crop.Crop = _edit.Crop;
        _crop.Aspect = CropPresets.FirstOrDefault(p => p.Value == _edit.CropPreset).Aspect;
        _crop.InvalidateVisual();
        _syncing = true;
        _cropPreset.SelectedIndex = _edit.Crop == null && !_crop.Editing ? 0 : Math.Max(1, Array.FindIndex(CropPresets, p => p.Value == _edit.CropPreset));
        _syncing = false;
        SyncTimeline();
    }

    void SyncTimeline()
    {
        if (_edit == null) return;
        _timeline.Splits = _edit.Splits;
        _timeline.Removed = _edit.Removed.Select(r => (r[0], r[1])).ToList();
        _timeline.Selected = _selT is double t ? SegmentAt(t) : null;
        _timeline.RedrawTrim();
    }

    (double Start, double End)? SegmentAt(double t)
    {
        foreach (var s in _edit!.Segments())
            if (t >= s.Start && t < s.End) return s;
        return null;
    }

    /// <summary>Something in the edit changed: update player/timeline/labels and schedule the commit (save + undo step).</summary>
    void EditChanged(bool save = true, bool waves = false)
    {
        if (_info == null || _edit == null) return;
        _dirty = false;
        waves |= _dirtyWaves;
        _dirtyWaves = false;
        SyncAll();
        if (save) { _commitTimer.Stop(); _commitTimer.Start(); }
        if (waves) _timeline.RedrawWaves();
        UpdateLabels();
    }

    void UpdateLabels()
    {
        if (_info == null || _edit == null) return;
        int limit = App.Settings.SizeLimitMB;
        _exportSmall.Content = T($"Export {limit} MB", $"Exporteer {limit} MB");
        var (w, h, _, _) = _edit.CropPixels(_info);
        double len = _edit.Length;
        var plan = SmallPlan.Make(w, h, _info.Fps, len, limit);
        string text;
        if (plan.TooLong) text = T($"Too long for {limit} MB: make the clip shorter than ± {plan.MaxSeconds:0} s.", $"Te lang voor {limit} MB: maak de clip korter dan ± {plan.MaxSeconds:0} s.");
        else
        {
            text = T($"{limit} MB version: {plan.Height}p{plan.Fps}, ± {plan.VideoKbps / 1000.0:0.0} Mbps video.", $"{limit} MB-versie: {plan.Height}p{plan.Fps}, ± {plan.VideoKbps / 1000.0:0.0} Mbps video.");
            if (plan.NextStepHint(w, h, _info.Fps, len, limit) is var (sec, label)) text += T($" Cut ± {Math.Ceiling(sec):0} s more for {label}.", $" Knip nog ± {Math.Ceiling(sec):0} s weg voor {label}.");
        }
        _smallInfo.Text = text;
        _exportSmall.IsEnabled = !plan.TooLong && !Busy && _player != null;
        string size = _edit.Crop != null ? $"  ·  {w}×{h}" : "";
        // Selection length is a standout number: Space Grotesk (BRAND.md §4).
        _sel.Inlines.Clear();
        _sel.Inlines.Add(new System.Windows.Documents.Run(T("Length ", "Lengte ")) { Foreground = (Brush)FindResource("Dim") });
        _sel.Inlines.Add(new System.Windows.Documents.Run(Timeline.Format(len)) { FontFamily = Brand.Display, FontWeight = FontWeights.SemiBold, FontSize = 15 });
        if (size.Length > 0) _sel.Inlines.Add(new System.Windows.Documents.Run(size) { Foreground = (Brush)FindResource("Dim") });
        _undoBtn.IsEnabled = _undo.Count > 0 || _commitTimer.IsEnabled;
        _redoBtn.IsEnabled = _redo.Count > 0;
        UpdateTime();
    }

    // ---------- undo / redo ----------

    void Commit()
    {
        _commitTimer.Stop();
        if (_edit == null) return;
        string now = _edit.ToJson();
        if (now == _committed) return;
        _undo.Push(_committed);
        _redo.Clear();
        _committed = now;
        _edit.Save(_path);
        UpdateLabels();
    }

    void Undo()
    {
        if (_edit == null) return;
        Commit(); // a change still waiting becomes its own step first
        if (_undo.Count == 0) return;
        _redo.Push(_committed);
        Restore(_undo.Pop());
    }

    void Redo()
    {
        if (_edit == null || _redo.Count == 0) return;
        Commit();
        _undo.Push(_committed);
        Restore(_redo.Pop());
    }

    void Restore(string json)
    {
        _committed = json;
        _edit = ClipEdit.FromJson(json, _info!);
        _edit.Save(_path);
        _crop.Editing = false;
        UpdateCropButton();
        BuildMixer();
        EditChanged(save: false, waves: true);
    }

    // ---------- mixer ----------

    void BuildMixer()
    {
        _mixer.Children.Clear();
        var tracks = _player!.Tracks;
        if (tracks.Count == 0) _mixer.Children.Add(new TextBlock { Text = "Geen audio in deze clip.", Foreground = (Brush)FindResource("Dim") });
        for (int i = 0; i < tracks.Count; i++)
        {
            int idx = i;
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            var on = new CheckBox { Content = tracks[i].Title, IsChecked = !_edit!.Muted[i], Style = (Style)FindResource("Switch"), ToolTip = "Spoor aan/uit" };
            var solo = new Button { Content = "S", Width = 28, Padding = new Thickness(0, 3, 0, 3), Margin = new Thickness(12, 0, 0, 0), ToolTip = T("Solo: hear only this track", "Solo: alleen dit spoor horen") };
            void ShowSolo() { if (_edit!.Solo[idx]) solo.Style = (Style)FindResource("ActiveButton"); else solo.ClearValue(StyleProperty); }
            ShowSolo();
            var slider = new Slider { Minimum = 0, Maximum = 200, Value = _edit.Volumes[i] * 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 10, 0), ToolTip = "Rechtsklik = 100%", IsMoveToPointEnabled = true, Foreground = (Brush)FindResource("Tide") };
            var pct = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
            void Show() => pct.Text = $"{slider.Value:0}%";
            Show();
            on.Click += (_, _) => { _edit!.Muted[idx] = on.IsChecked != true; EditChanged(waves: true); Commit(); };
            solo.Click += (_, _) => { _edit!.Solo[idx] = !_edit.Solo[idx]; ShowSolo(); EditChanged(waves: true); Commit(); };
            slider.ValueChanged += (_, _) => { _edit!.Volumes[idx] = (float)(slider.Value / 100); Show(); QueueEditChanged(waves: true); };
            slider.MouseRightButtonUp += (_, e) => { slider.Value = 100; e.Handled = true; };
            Grid.SetColumn(solo, 1); Grid.SetColumn(slider, 2); Grid.SetColumn(pct, 3);
            row.Children.Add(on); row.Children.Add(solo); row.Children.Add(slider); row.Children.Add(pct);
            _mixer.Children.Add(row);
        }
    }

    // ---------- tools ----------

    void SetEnabled(bool on)
    {
        _play.IsEnabled = on && !Busy;
        _exportOriginal.IsEnabled = _exportSmall.IsEnabled = on && !Busy;
        _cancel.Visibility = Busy ? Visibility.Visible : Visibility.Hidden;
    }

    void ResetEdit()
    {
        if (_info == null || _edit == null) return;
        var fresh = ClipEdit.FromJson("{}", _info);
        fresh.In = 0; fresh.Out = _info.Duration;
        _edit = fresh;
        _selT = null;
        _crop.Editing = false;
        UpdateCropButton();
        BuildMixer();
        EditChanged(waves: true);
        Commit();
    }

    void TogglePlay()
    {
        if (_player == null) return;
        if (_player.Playing) { _player.Pause(); _play.Content = "▶"; }
        else { _player.Play(); _play.Content = "❚❚"; }
    }

    void SetIn()
    {
        if (_player == null || _edit == null) return;
        _edit.In = Math.Clamp(_player.Position, 0, _edit.Out - 0.5);
        EditChanged();
        Commit();
    }

    void SetOut()
    {
        if (_player == null || _edit == null) return;
        _edit.Out = Math.Clamp(_player.Position, _edit.In + 0.5, _info!.Duration);
        EditChanged();
        Commit();
    }

    /// <summary>Right click on the timeline: remove a cut line, take a piece out / put it back, or cut there.</summary>
    void ShowTimelineMenu(double t, int split)
    {
        if (_edit == null || _player == null) return;
        var menu = new ContextMenu { PlacementTarget = _timeline };
        void Item(string text, Action a) { var m = new MenuItem { Header = text }; m.Click += (_, _) => a(); menu.Items.Add(m); }
        if (split >= 0)
            Item(T("Remove cut", "Knip weghalen"), () => { _edit.RemoveSplit(split); _selT = null; EditChanged(); Commit(); });
        else if (t >= _edit.In && t < _edit.Out)
        {
            if (_edit.Segments().Count > 1 && SegmentAt(t) is var (a, b))
            {
                _selT = t;
                SyncTimeline();
                Item(_edit.IsRemoved(a, b) ? T("Restore piece", "Stuk terugzetten") : T("Remove piece", "Stuk weghalen"), ToggleRemove);
            }
            Item(T("Cut here", "Knip hier"), () => Split(t));
        }
        if (menu.Items.Count > 0) menu.IsOpen = true;
    }

    void Split() { if (_player != null) Split(_player.Position); }

    void Split(double at)
    {
        if (_player == null || _edit == null) return;
        double t = Math.Round(at, 3);
        if (t <= _edit.In + 0.1 || t >= _edit.Out - 0.1 || _edit.Splits.Any(s => Math.Abs(s - t) < 0.1)) { Hint(T("Can't cut here (too close to an edge or cut).", "Hier kan niet geknipt worden (te dicht bij een rand of knip).")); return; }
        _edit.Splits.Add(t);
        _edit.Splits.Sort();
        _selT = t + 0.001; // select the piece right of the cut
        EditChanged();
        Commit();
    }

    void ToggleRemove()
    {
        if (_player == null || _edit == null) return;
        var seg = SegmentAt(_selT ?? _player.Position);
        if (seg is not var (a, b)) return;
        bool wasRemoved = _edit.IsRemoved(a, b);
        _edit.ToggleRemoved(a, b);
        if (_edit.Kept().Count == 0)
        {
            _edit.ToggleRemoved(a, b);
            Hint(T("At least one piece has to stay.", "Er moet minstens één stuk overblijven."));
            return;
        }
        if (!wasRemoved && _player.Position >= a && _player.Position < b) _player.Seek(Math.Min(b, _edit.Out - 0.01));
        EditChanged();
        Commit();
    }

    void Hint(string text)
    {
        _status.Foreground = (Brush)FindResource("Dim");
        _status.Text = text;
    }

    void ToggleCropEditing()
    {
        if (_edit == null) return;
        if (_crop.Editing) { FinishCrop(); return; }
        if (_edit.Crop == null) { _edit.CropPreset = "free"; _edit.Crop = new double[] { 0.1, 0.1, 0.8, 0.8 }; }
        _crop.Editing = true;
        UpdateCropButton();
        EditChanged();
    }

    void FinishCrop()
    {
        _crop.Editing = false;
        UpdateCropButton();
        // A frame that is (almost) the whole picture means "no crop".
        if (_edit!.Crop is { } c && c[2] > 0.995 && c[3] > 0.995) _edit.Crop = null;
        EditChanged();
        Commit();
    }

    void UpdateCropButton()
    {
        _cropBtn.Content = _crop.Editing ? T("Done [C]", "Klaar [C]") : T("Crop [C]", "Bijsnijden [C]");
        if (_crop.Editing) _cropBtn.Style = (Style)FindResource("ActiveButton"); // the Volt surface is reserved for the export button
        else _cropBtn.ClearValue(StyleProperty); // back to the theme's implicit button style
        _cropBtn.Padding = new Thickness(10, 5, 10, 5);
        _cropBtn.Margin = new Thickness(0, 0, 4, 4);
    }

    void CropPresetChosen()
    {
        if (_edit == null || _info == null || _cropPreset.SelectedItem is not ComboBoxItem { Tag: string v }) return;
        if (v == "none")
        {
            _edit.Crop = null;
            _edit.CropPreset = "free";
            _crop.Editing = false;
        }
        else
        {
            var aspect = CropPresets.First(p => p.Value == v).Aspect;
            _edit.CropPreset = v;
            _edit.Crop = aspect == null ? (_edit.Crop ?? new double[] { 0.1, 0.1, 0.8, 0.8 }) : CropOverlay.Centered(aspect, _info.Width, _info.Height);
            _crop.Editing = true;
        }
        UpdateCropButton();
        EditChanged();
        Commit();
    }

    void CropDragged(bool final)
    {
        if (_edit == null) return;
        _edit.Crop = _crop.Crop;
        UpdateLabels();
        if (final) { _commitTimer.Stop(); Commit(); }
    }

    void Step(double dt)
    {
        if (_player == null) return;
        if (_player.Playing) { _player.Pause(); _play.Content = "▶"; }
        double t = Math.Clamp(_player.Position + dt, 0, _info!.Duration);
        _player.Seek(t);
        _timeline.Position = t;
        UpdateTime();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (_player == null || Keyboard.FocusedElement is TextBox) return;
        double frame = 1.0 / (_info!.Fps > 0 ? _info.Fps : 60);
        var mods = Keyboard.Modifiers;
        bool shift = mods.HasFlag(ModifierKeys.Shift), ctrl = mods.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Z when ctrl && shift: Redo(); break;
            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.Space: TogglePlay(); break;
            case Key.I when mods == ModifierKeys.None: SetIn(); break;
            case Key.O when mods == ModifierKeys.None: SetOut(); break;
            case Key.S when mods == ModifierKeys.None: Split(); break;
            case Key.C when mods == ModifierKeys.None: ToggleCropEditing(); break;
            case Key.Enter or Key.Escape when _crop.Editing: FinishCrop(); break;
            case Key.Delete or Key.Back: ToggleRemove(); break;
            case Key.Left: Step(shift ? -1 : -frame); break;
            case Key.Right: Step(shift ? 1 : frame); break;
            case Key.Home: Step(-_info.Duration); break;
            case Key.End: Step(_info.Duration); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>
    /// For drags (trim handles, cut lines, volume sliders): the edit itself is already updated,
    /// the heavier sync (player, labels, waveforms) runs at most once per rendered frame.
    /// </summary>
    void QueueEditChanged(bool waves = false)
    {
        _dirty = true;
        _dirtyWaves |= waves;
        _commitTimer.Stop(); _commitTimer.Start();
    }

    void OnFrame(object? sender, EventArgs e)
    {
        if (_dirty) EditChanged(save: false);
        if (_player is not { Playing: true }) return;
        _timeline.Position = _player.Position;
        UpdateTime();
    }

    void UpdateTime()
    {
        if (_player == null || _info == null) return;
        _time.Text = $"{Timeline.Format(_player.Position)} / {Timeline.Format(_info.Duration)}";
    }

    void DeleteClip()
    {
        if (Busy) return;
        Commit();
        _player?.Dispose(); // release the file before it goes to the recycle bin
        _player = null;
        if (LibraryView.ConfirmDelete(Window.GetWindow(this)!, _path)) _back();
        else { _loading.Visibility = Visibility.Visible; _loading.Text = T("Loading clip…", "Clip laden…"); SetEnabled(false); _ = LoadAsync(); }
    }

    // ---------- export ----------

    async Task ExportAsync(bool small)
    {
        if (_info == null || _edit == null || Busy) return;
        if (_crop.Editing) FinishCrop();
        Commit();
        var s = App.Settings;
        string folder = Directory.Exists(s.LastExportFolder) ? s.LastExportFolder : s.ExportsFolder;
        Directory.CreateDirectory(folder);
        string baseName = Path.GetFileNameWithoutExtension(_path);
        var dlg = new SaveFileDialog
        {
            Title = small ? T($"Save {s.SizeLimitMB} MB version", $"{s.SizeLimitMB} MB-versie opslaan") : T("Save clip", "Clip opslaan"),
            InitialDirectory = folder,
            FileName = small ? $"{baseName} ({s.SizeLimitMB}MB).mp4" : $"{baseName}.mp4",
            Filter = T("MP4 video (*.mp4)|*.mp4", "MP4-video (*.mp4)|*.mp4"),
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        string output = dlg.FileName;
        if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = T("Pick another name: this is the original clip itself.", "Kies een andere naam: dit is de originele clip zelf.");
            return;
        }
        s.LastExportFolder = Path.GetDirectoryName(output)!;
        App.SaveSettings();

        _player?.Pause();
        _play.Content = "▶";
        _exportCts = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.Visibility = Visibility.Visible;
        _showFile.Visibility = Visibility.Hidden;
        _status.Foreground = (Brush)FindResource("Text");
        _status.Text = small ? T($"Making the {s.SizeLimitMB} MB version (2 passes)…", $"Bezig met {s.SizeLimitMB} MB-versie (2 passes)…") : T("Exporting…", "Bezig met exporteren…");
        SetEnabled(true);
        var sw = Stopwatch.StartNew();
        var progress = new Progress<double>(p => _progress.Value = p);
        var edit = _edit.Clone();
        try
        {
            string extra = "";
            if (small)
            {
                var plan = await Exporter.ExportSmallAsync(_info, edit, s.SizeLimitMB, output, progress, _exportCts.Token);
                extra = $" ({plan.Height}p{plan.Fps}, {new FileInfo(output).Length / 1e6:0.00} MB)";
            }
            else await Exporter.ExportOriginalAsync(_info, edit, output, progress, _exportCts.Token);

            _lastExport = output;
            bool clip = false;
            if (s.ClipboardAfterExport)
            {
                try { Clipboard.SetFileDropList(new StringCollection { output }); clip = true; }
                catch (Exception e) { Log.Warn($"clipboard: {e.Message}"); }
            }
            _status.Text = (clip ? T("Saved and copied to the clipboard", "Opgeslagen en op klembord gezet") : T("Saved", "Opgeslagen")) + extra + T($" in {sw.Elapsed.TotalSeconds:0} s.", $" in {sw.Elapsed.TotalSeconds:0} s.");
            _showFile.Visibility = Visibility.Visible;
            Log.Info($"exported {output} in {sw.Elapsed.TotalSeconds:0.0}s");
        }
        catch (OperationCanceledException)
        {
            _status.Text = T("Export cancelled.", "Export geannuleerd.");
            try { File.Delete(output); } catch { }
        }
        catch (Exception e)
        {
            Log.Error("export", e);
            _status.Foreground = (Brush)FindResource("Flare");
            _status.Text = e.Message;
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            _progress.Visibility = Visibility.Hidden;
            SetEnabled(_player != null);
            UpdateLabels();
        }
    }

    // ---------- dev checks ----------

    internal void SmokePlay() { if (_player != null) Array.Fill(_player.Muted, true); TogglePlay(); } // silent: dev check only
    internal string SmokeState() => _player == null ? $"not loaded: {_loading.Text}" : $"playing={_player.Playing} pos={_player.Position:0.00} tracks={_player.Tracks.Count}";

    /// <summary>Dev check: cut a piece out, crop to 9:16, undo the crop, redo it. Returns a summary.</summary>
    internal string SmokeEdit()
    {
        if (_player == null || _edit == null) return "not loaded";
        _player.Pause();
        ResetEdit(); // start from a clean edit, whatever an earlier run saved
        Split(3); Split(5);
        _selT = 4; ToggleRemove();
        // Drag the first cut to 2.5 s: the removed piece grows along (2.5-5).
        _edit.MoveSplit(0, 2.5);
        string moved = $"after move kept={string.Join(",", _edit.Kept().Select(k => $"{k.Start:0.0}-{k.End:0.0}"))}";
        // Remove the cut at 5 s (removed left, kept right): the merged piece is kept → everything kept, one cut left.
        _edit.RemoveSplit(1);
        string removedCut = $"after remove cut kept={string.Join(",", _edit.Kept().Select(k => $"{k.Start:0.0}-{k.End:0.0}"))} splits={string.Join(",", _edit.Splits.Select(s => s.ToString("0.0")))}";
        _edit.Splits.Clear(); _edit.Removed.Clear();
        Split(3); Split(5);
        _selT = 4; ToggleRemove();
        Commit();
        Log.Info($"smoke cuts: {moved}; {removedCut}");
        _cropPreset.SelectedIndex = 3; // 9:16
        string withCrop = $"kept={string.Join(",", _edit.Kept().Select(k => $"{k.Start:0.0}-{k.End:0.0}"))} crop={(_edit.Crop == null ? "none" : string.Join(",", _edit.Crop.Select(c => c.ToString("0.000"))))}";
        Undo();
        string afterUndo = $"crop after undo={(_edit.Crop == null ? "none" : "set")}";
        Redo();
        FinishCrop();
        return $"{withCrop}; {afterUndo}; crop after redo={(_edit.Crop == null ? "none" : "set")}; undo={_undo.Count} length={_edit.Length:0.00}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Commit();
        _loadCts.Cancel();
        _exportCts?.Cancel();
        CompositionTarget.Rendering -= OnFrame;
        _player?.Dispose();
        _player = null;
    }
}
