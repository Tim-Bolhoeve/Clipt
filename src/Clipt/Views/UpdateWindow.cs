using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Clipt.Core;
using Velopack;

namespace Clipt.Views;

/// <summary>
/// "Nieuwe versie beschikbaar" popup: Update / Later / ×. Update downloads the release, asks the recorder to quit,
/// then lets Velopack swap the files and restart Clipt. Later or × does nothing (asked again next start).
/// </summary>
public sealed class UpdateWindow : Window
{
    readonly UpdateInfo _info;
    readonly Func<bool> _busy;
    readonly Button _update = new() { Content = "Update", MinWidth = 110 };
    readonly Button _later = new() { Content = T("Later", "Later"), MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
    readonly ProgressBar _progress = new() { Maximum = 100, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 14, 0, 0) };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
    bool _working;

    /// <param name="notes">Release notes per missed version, newest first.</param>
    /// <param name="busy">True while an export runs: then updating has to wait.</param>
    public UpdateWindow(UpdateInfo info, IReadOnlyList<AppUpdate.ReleaseNotes> notes, Func<bool> busy)
    {
        _info = info;
        _busy = busy;
        Title = T("Clipt: new version", "Clipt: nieuwe versie");
        Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (Brush)FindResource("Bg");
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(Brand.Asset("clipt.ico"));
        FontFamily = Brand.Ui;
        Foreground = Brand.Brush("Text");
        FontSize = 13;
        SourceInitialized += (_, _) => MainWindow.DarkTitleBar(this);

        string newV = info.TargetFullRelease.Version.ToString();
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(new TextBlock { Text = T("New version available", "Nieuwe versie beschikbaar"), FontFamily = Brand.Display, FontSize = 20, FontWeight = FontWeights.Bold });
        root.Children.Add(new TextBlock
        {
            Text = T($"Clipt {newV} (you have {AppUpdate.Version})", $"Clipt {newV} (je hebt {AppUpdate.Version})"), Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(0, 4, 0, 12),
        });
        var list = new StackPanel();
        foreach (var n in notes.Where(n => n.Text.Length > 0))
        {
            // One version: the title above says which. More: a heading per version.
            if (notes.Count > 1) list.Children.Add(new TextBlock { Text = $"Clipt {n.Version}", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, list.Children.Count > 0 ? 14 : 0, 0, 4) });
            list.Children.Add(new TextBlock { Text = PlainNotes(n.Text), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        }
        if (list.Children.Count > 0)
            root.Children.Add(new Border
            {
                Background = (Brush)FindResource("Panel"), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10, 12, 10), MaxHeight = 220,
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list },
            });
        root.Children.Add(new TextBlock
        {
            Text = T("On Update, Clipt closes briefly, updates itself and starts again. Your clips and settings stay.", "Bij Update sluit Clipt even af, werkt zichzelf bij en start daarna weer op. Je clips en instellingen blijven staan."),
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Dim"), FontSize = 12, Margin = new Thickness(0, 12, 0, 0),
        });
        root.Children.Add(_progress);
        root.Children.Add(_status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        _update.Style = (Style)FindResource("AccentButton");
        buttons.Children.Add(_update);
        buttons.Children.Add(_later);
        root.Children.Add(buttons);
        Content = root;

        _update.Click += async (_, _) => await UpdateAsync();
        _later.Click += (_, _) => Close();
        Closing += (_, e) => e.Cancel = _working; // can't stop halfway through
    }

    /// <summary>Release notes are Markdown; show them as readable plain text.</summary>
    static string PlainNotes(string md) =>
        string.Join("\n", md.Replace("\r", "").Split('\n').Select(l => l.TrimStart('#', ' ').Replace("**", "").Replace("`", "")
            .Replace("- ", "• ", StringComparison.Ordinal)));

    async Task UpdateAsync()
    {
        if (_busy())
        {
            _status.Foreground = (Brush)FindResource("Flare");
            _status.Text = T("An export is still running. Wait until it is done, then click Update.", "Er loopt nog een export. Wacht tot die klaar is en klik dan op Update.");
            return;
        }
        _working = true;
        _update.IsEnabled = _later.IsEnabled = false;
        _progress.Visibility = Visibility.Visible;
        _status.Foreground = (Brush)FindResource("Text");
        _status.Text = T("Downloading…", "Downloaden…");
        try
        {
            var m = AppUpdate.Manager();
            await m.DownloadUpdatesAsync(_info, p => Dispatcher.BeginInvoke(() => { _progress.Value = p; _status.Text = T($"Downloading… {p}%", $"Downloaden… {p}%"); }));
            _status.Text = T("Installing…", "Installeren…");
            Log.Info($"update {_info.TargetFullRelease.Version} downloaded, stopping recorder and applying");
            StopRecorder();
            m.ApplyUpdatesAndRestart(_info); // exits this process; Velopack replaces the files and starts Clipt again
        }
        catch (Exception e)
        {
            Log.Error("update", e);
            _working = false;
            _update.IsEnabled = _later.IsEnabled = true;
            _progress.Visibility = Visibility.Collapsed;
            _status.Foreground = (Brush)FindResource("Flare");
            _status.Text = T("Update failed: ", "Update mislukt: ") + e.Message + T("\nTry again later.", "\nProbeer het later opnieuw.");
        }
    }

    /// <summary>Asks the recorder to quit (named event) and waits up to 5 s until it has.</summary>
    static void StopRecorder()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(AppUpdate.QuitEventName, out var ev)) return;
            using (ev) ev.Set();
            if (!Mutex.TryOpenExisting(AppUpdate.RecorderMutexName, out var mutex)) return;
            using (mutex)
            {
                try { if (mutex.WaitOne(5000)) mutex.ReleaseMutex(); }
                catch (AbandonedMutexException) { }
            }
        }
        catch (Exception e) { Log.Warn($"stop recorder: {e.Message}"); }
    }
}
