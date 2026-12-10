using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Clipt.Controls;
using Clipt.Core;
using Clipt.Media;
using Microsoft.Win32;

namespace Clipt.Views;

/// <summary>Editor: preview, trim on the timeline, per-track volume, export original / size-limited.</summary>
public sealed class EditorView : UserControl, IDisposable
{
    readonly string _path;
    readonly Action _back;
    readonly Grid _previewHost = new() { Background = Brushes.Black };
    readonly Image _preview = new() { Stretch = Stretch.Uniform };
    readonly TextBlock _loading = new() { Text = "Clip laden…", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray };
    readonly Timeline _timeline = new() { Margin = new Thickness(0, 10, 0, 0) };
    readonly Button _play = new() { Content = "▶", Width = 46, FontSize = 15, Padding = new Thickness(0, 6, 0, 6), ToolTip = "Afspelen / pauze (spatie)" };
    readonly TextBlock _time = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), FontFamily = new FontFamily("Consolas") };
    readonly TextBlock _sel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
    readonly StackPanel _mixer = new();
    readonly Button _exportOriginal = new() { Content = "Exporteer origineel", Margin = new Thickness(0, 0, 0, 8) };
    readonly Button _exportSmall = new() { Margin = new Thickness(0, 0, 0, 8) };
    readonly TextBlock _smallInfo = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar _progress = new() { Maximum = 1, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 6) };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    readonly Button _cancel = new() { Content = "Annuleren", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4) };
    readonly Button _showFile = new() { Content = "Map openen", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 6, 0, 0) };

    ClipInfo? _info;
    ClipEdit? _edit;
    ClipPlayer? _player;
    CancellationTokenSource? _exportCts;
    readonly CancellationTokenSource _loadCts = new();
    string? _lastExport;
    readonly System.Windows.Threading.DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    bool _disposed;

    public bool Busy => _exportCts != null;

    public EditorView(string path, Action back)
    {
        _path = path;
        _back = back;
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _edit?.Save(_path); };
        Focusable = true;

        // Top bar
        var backBtn = new Button { Content = "← Clips", Padding = new Thickness(10, 5, 10, 5) };
        backBtn.Click += (_, _) => _back();
        var title = new TextBlock
        {
            Text = $"{Path.GetFileName(Path.GetDirectoryName(path))}  ·  {File.GetLastWriteTime(path):d MMM yyyy HH:mm}",
            FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0),
        };
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var delete = new Button { Content = "Verwijderen", Padding = new Thickness(10, 5, 10, 5), HorizontalAlignment = HorizontalAlignment.Right };
        delete.Click += (_, _) =>
        {
            if (Busy) return;
            _player?.Dispose(); // release the file before it goes to the recycle bin
            _player = null;
            if (LibraryView.ConfirmDelete(Window.GetWindow(this)!, _path)) _back();
            else { _loading.Visibility = Visibility.Visible; _loading.Text = "Clip laden…"; SetEnabled(false); _ = LoadAsync(); }
        };
        top.Children.Add(backBtn);
        top.Children.Add(title);
        var topBar = new DockPanel { Margin = top.Margin };
        top.Margin = new Thickness(0);
        DockPanel.SetDock(delete, Dock.Right);
        topBar.Children.Add(delete);
        topBar.Children.Add(top);

        _previewHost.Children.Add(_preview);
        _previewHost.Children.Add(_loading);
        var previewBorder = new Border { Child = _previewHost, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = Brushes.Black };

        // Transport
        var setIn = new Button { Content = "Start hier [I]", Margin = new Thickness(20, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5) };
        var setOut = new Button { Content = "Einde hier [O]", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5) };
        var reset = new Button { Content = "Herstel", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5), ToolTip = "Hele clip, volumes op 100%" };
        _play.Click += (_, _) => TogglePlay();
        setIn.Click += (_, _) => SetIn();
        setOut.Click += (_, _) => SetOut();
        reset.Click += (_, _) => ResetEdit();
        var transport = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var c in new UIElement[] { _play, _time, setIn, setOut, reset, _sel }) transport.Children.Add(c);

        // Bottom: mixer (left) + export (right)
        var mixerBox = Panel("AUDIO", _mixer);
        var export = new StackPanel();
        _exportOriginal.Click += (_, _) => _ = ExportAsync(small: false);
        _exportSmall.Click += (_, _) => _ = ExportAsync(small: true);
        _cancel.Click += (_, _) => _exportCts?.Cancel();
        _showFile.Click += (_, _) => { if (_lastExport != null) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExport}\"") { UseShellExecute = true }); };
        _smallInfo.Foreground = (Brush)FindResource("Dim");
        foreach (var c in new UIElement[] { _exportOriginal, _exportSmall, _smallInfo, _progress, _status, _cancel, _showFile }) export.Children.Add(c);
        var exportBox = Panel("EXPORT", export);
        exportBox.Width = 280;
        exportBox.Margin = new Thickness(12, 0, 0, 0);

        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(exportBox, Dock.Right);
        bottom.Children.Add(exportBox);
        bottom.Children.Add(mixerBox);

        var grid = new Grid { Margin = new Thickness(24, 18, 24, 16) };
        for (int i = 0; i < 5; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        Add(grid, topBar, 0); Add(grid, previewBorder, 1); Add(grid, transport, 2); Add(grid, _timeline, 3); Add(grid, bottom, 4);
        Content = grid;

        _timeline.SeekRequested += t => { _player?.Seek(t); _timeline.Position = t; UpdateTime(); };
        _timeline.TrimChanged += () => { if (_player == null || _edit == null) return; _edit.In = _player.In = _timeline.In; _edit.Out = _player.Out = _timeline.Out; EditChanged(); };
        Loaded += (_, _) => { var w = Window.GetWindow(this); if (w != null) w.PreviewKeyDown += OnKey; CompositionTarget.Rendering += OnFrame; };
        Unloaded += (_, _) => { var w = Window.GetWindow(this); if (w != null) w.PreviewKeyDown -= OnKey; CompositionTarget.Rendering -= OnFrame; };
        SetEnabled(false);
        _ = LoadAsync();
    }

    static void Add(Grid g, UIElement e, int row) { Grid.SetRow(e, row); g.Children.Add(e); }

    Border Panel(string title, UIElement content)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2"), Margin = new Thickness(0, 0, 0, 8) });
        s.Children.Add(content);
        return new Border { Child = s, Background = (Brush)FindResource("Panel"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12) };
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
            _player = new ClipPlayer(info, tracks);
            for (int i = 0; i < tracks.Count; i++) { _player.Volumes[i] = _edit.Volumes[i]; _player.Muted[i] = _edit.Muted[i]; }
            _player.In = _edit.In; _player.Out = _edit.Out;
            _player.Stopped += () => { _play.Content = "▶"; UpdateTime(); };
            _preview.Source = _player.Bitmap;
            _loading.Visibility = Visibility.Collapsed;

            _timeline.Duration = info.Duration;
            _timeline.In = _edit.In; _timeline.Out = _edit.Out;
            _timeline.Tracks = tracks;
            _timeline.Volumes = _player.Volumes;
            _timeline.Muted = _player.Muted;
            _timeline.InvalidateMeasure();
            _timeline.Redraw();
            _player.Seek(_edit.In);
            _timeline.Position = _edit.In;

            BuildMixer(tracks);
            SetEnabled(true);
            EditChanged(save: false);
            Focus();
            Log.Info($"editor opened {_path} ({info.Width}x{info.Height}@{info.Fps:0.##}, {info.Duration:0.0}s, {tracks.Count} tracks)");

            _timeline.Strip = await Thumbnails.StripAsync(_path, info.Duration, Timeline.StripTiles);
            if (!_disposed) _timeline.Redraw();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Error("editor load", e);
            _loading.Text = "Kan deze clip niet openen:\n" + e.Message;
        }
    }

    void BuildMixer(IReadOnlyList<DecodedTrack> tracks)
    {
        _mixer.Children.Clear();
        if (tracks.Count == 0) _mixer.Children.Add(new TextBlock { Text = "Geen audio in deze clip.", Foreground = (Brush)FindResource("Dim") });
        for (int i = 0; i < tracks.Count; i++)
        {
            int idx = i;
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            var on = new CheckBox { Content = tracks[i].Title, IsChecked = !_player!.Muted[i], Style = (Style)FindResource("Switch"), ToolTip = "Spoor aan/uit" };
            var slider = new Slider { Minimum = 0, Maximum = 200, Value = _player.Volumes[i] * 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 10, 0), ToolTip = "Rechtsklik = 100%", IsMoveToPointEnabled = true };
            var pct = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
            void Show() => pct.Text = $"{slider.Value:0}%";
            Show();
            on.Click += (_, _) => { _player!.Muted[idx] = _edit!.Muted[idx] = on.IsChecked != true; EditChanged(waves: true); };
            slider.ValueChanged += (_, _) => { _player!.Volumes[idx] = _edit!.Volumes[idx] = (float)(slider.Value / 100); Show(); EditChanged(waves: true); };
            slider.MouseRightButtonUp += (_, e) => { slider.Value = 100; e.Handled = true; };
            Grid.SetColumn(slider, 1); Grid.SetColumn(pct, 2);
            row.Children.Add(on); row.Children.Add(slider); row.Children.Add(pct);
            _mixer.Children.Add(row);
        }
    }

    void SetEnabled(bool on)
    {
        _play.IsEnabled = on && !Busy;
        _exportOriginal.IsEnabled = _exportSmall.IsEnabled = on && !Busy;
        _cancel.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Saves the edit (non-destructive sidecar) and refreshes labels/timeline.</summary>
    void EditChanged(bool save = true, bool waves = false)
    {
        if (_info == null || _edit == null) return;
        if (save) { _saveTimer.Stop(); _saveTimer.Start(); } // written shortly after the last change, not on every drag step
        if (waves) _timeline.Redraw(); else _timeline.RedrawTrim();
        int limit = App.Settings.SizeLimitMB;
        _exportSmall.Content = $"Exporteer {limit} MB";
        var plan = SmallPlan.Make(_info, _edit.Length, limit);
        _smallInfo.Text = plan.TooLong
            ? $"Te lang voor {limit} MB: maak de clip korter dan ± {plan.MaxSeconds:0} s."
            : $"{limit} MB-versie: {plan.Height}p{plan.Fps}, ± {plan.VideoKbps / 1000.0:0.0} Mbps video.";
        _exportSmall.IsEnabled = !plan.TooLong && !Busy;
        _sel.Text = $"Selectie {Timeline.Format(_edit.Length)}";
        _sel.Foreground = (Brush)FindResource("Dim");
        UpdateTime();
    }

    void ResetEdit()
    {
        if (_info == null || _edit == null || _player == null) return;
        _edit.In = _player.In = _timeline.In = 0;
        _edit.Out = _player.Out = _timeline.Out = _info.Duration;
        for (int i = 0; i < _player.Volumes.Length; i++) { _edit.Volumes[i] = _player.Volumes[i] = 1; _edit.Muted[i] = _player.Muted[i] = false; }
        BuildMixer(_player.Tracks);
        EditChanged(waves: true);
    }

    void TogglePlay()
    {
        if (_player == null) return;
        if (_player.Playing) { _player.Pause(); _play.Content = "▶"; }
        else { _player.Play(); _play.Content = "❚❚"; }
    }

    void SetIn()
    {
        if (_player == null) return;
        _timeline.In = Math.Min(_player.Position, _timeline.Out - 0.5);
        _timeline.In = Math.Max(0, _timeline.In);
        _edit!.In = _player.In = _timeline.In;
        EditChanged();
    }

    void SetOut()
    {
        if (_player == null) return;
        _timeline.Out = Math.Max(_player.Position, _timeline.In + 0.5);
        _timeline.Out = Math.Min(_info!.Duration, _timeline.Out);
        _edit!.Out = _player.Out = _timeline.Out;
        EditChanged();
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
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); break;
            case Key.I: SetIn(); break;
            case Key.O: SetOut(); break;
            case Key.Left: Step(shift ? -1 : -frame); break;
            case Key.Right: Step(shift ? 1 : frame); break;
            case Key.Home: Step(-_info.Duration); break;
            case Key.End: Step(_info.Duration); break;
            default: return;
        }
        e.Handled = true;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        if (_player is not { Playing: true }) return;
        _timeline.Position = _player.Position;
        UpdateTime();
    }

    void UpdateTime()
    {
        if (_player == null || _info == null) return;
        _time.Text = $"{Timeline.Format(_player.Position)} / {Timeline.Format(_info.Duration)}";
    }

    async Task ExportAsync(bool small)
    {
        if (_info == null || _edit == null || Busy) return;
        var s = App.Settings;
        string folder = Directory.Exists(s.LastExportFolder) ? s.LastExportFolder : s.ExportsFolder;
        Directory.CreateDirectory(folder);
        string baseName = Path.GetFileNameWithoutExtension(_path);
        var dlg = new SaveFileDialog
        {
            Title = small ? $"{s.SizeLimitMB} MB-versie opslaan" : "Clip opslaan",
            InitialDirectory = folder,
            FileName = small ? $"{baseName} ({s.SizeLimitMB}MB).mp4" : $"{baseName}.mp4",
            Filter = "MP4-video (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        string output = dlg.FileName;
        if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = "Kies een andere naam: dit is de originele clip zelf.";
            return;
        }
        s.LastExportFolder = Path.GetDirectoryName(output)!;
        App.SaveSettings();

        _player?.Pause();
        _play.Content = "▶";
        _exportCts = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.Visibility = Visibility.Visible;
        _showFile.Visibility = Visibility.Collapsed;
        _status.Foreground = (Brush)FindResource("Text");
        _status.Text = small ? $"Bezig met {s.SizeLimitMB} MB-versie (2 passes)…" : "Bezig met exporteren…";
        SetEnabled(true);
        var sw = Stopwatch.StartNew();
        var progress = new Progress<double>(p => _progress.Value = p);
        var edit = new ClipEdit { In = _edit.In, Out = _edit.Out, Volumes = (float[])_edit.Volumes.Clone(), Muted = (bool[])_edit.Muted.Clone() };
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
            _status.Text = (clip ? "Opgeslagen en op klembord gezet" : "Opgeslagen") + extra + $" in {sw.Elapsed.TotalSeconds:0} s.";
            _showFile.Visibility = Visibility.Visible;
            Log.Info($"exported {output} in {sw.Elapsed.TotalSeconds:0.0}s");
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Export geannuleerd.";
            try { File.Delete(output); } catch { }
        }
        catch (Exception e)
        {
            Log.Error("export", e);
            _status.Foreground = (Brush)FindResource("Accent");
            _status.Text = e.Message;
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            _progress.Visibility = Visibility.Collapsed;
            SetEnabled(_player != null);
            EditChanged(save: false);
        }
    }

    internal void SmokePlay() { if (_player != null) Array.Fill(_player.Muted, true); TogglePlay(); } // silent: dev check only
    internal string SmokeState() => _player == null ? $"not loaded: {_loading.Text}" : $"playing={_player.Playing} pos={_player.Position:0.00} tracks={_player.Tracks.Count}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_saveTimer.IsEnabled) { _saveTimer.Stop(); _edit?.Save(_path); }
        _loadCts.Cancel();
        _exportCts?.Cancel();
        CompositionTarget.Rendering -= OnFrame;
        _player?.Dispose();
        _player = null;
    }
}
