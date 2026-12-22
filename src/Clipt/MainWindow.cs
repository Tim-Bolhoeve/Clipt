using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Clipt.Views;

namespace Clipt;

/// <summary>Shell: navigation on the left (Clips, Video editor, Settings), page on the right. The editor replaces the page.</summary>
public sealed class MainWindow : Window
{
    readonly ContentControl _host = new();
    readonly Button _navClips, _navStudio, _navSettings;
    LibraryView? _library;
    EditorView? _editor;
    StudioView? _studio;

    public MainWindow()
    {
        Title = "Clipt";
        Width = 1280; Height = 820; MinWidth = 900; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (Brush)FindResource("Bg");
        FontFamily = Brand.Ui;
        Foreground = Brand.Brush("Text");
        FontSize = 13;
        UseLayoutRounding = true;
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(Brand.Asset("clipt.ico"));
        SourceInitialized += (_, _) => DarkTitleBar(this);

        var nav = new StackPanel { Margin = new Thickness(12, 20, 12, 12) };
        nav.Children.Add(Wordmark());
        _navClips = NavButton(T("Clips", "Clips"), () => ShowLibrary());
        _navStudio = NavButton(T("Video editor", "Video-editor"), () => ShowStudio());
        _navSettings = NavButton(T("Settings", "Instellingen"), ShowSettings);
        nav.Children.Add(_navClips);
        nav.Children.Add(_navStudio);
        nav.Children.Add(_navSettings);

        var navBorder = new Border { Width = 200, Background = (Brush)FindResource("Panel"), Child = nav };
        var grid = new Grid { Background = (Brush)FindResource("Bg") };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(navBorder);
        Grid.SetColumn(_host, 1);
        grid.Children.Add(_host);
        Content = grid;
        ShowLibrary();
        Closed += (_, _) => { _editor?.Dispose(); _studio?.Dispose(); };
    }

    /// <summary>Wordmark (BRAND.md §2): glyph 22 px + "Clipt" in Space Grotesk Bold 20, 8 px apart, Mist.</summary>
    static FrameworkElement Wordmark()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 24) };
        var glyph = new Image { Source = new System.Windows.Media.Imaging.BitmapImage(Brand.Logo(64)), Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(glyph, BitmapScalingMode.HighQuality);
        row.Children.Add(glyph);
        row.Children.Add(new TextBlock { Text = "Clipt", FontFamily = Brand.Display, FontWeight = FontWeights.Bold, FontSize = 20, Margin = new Thickness(8, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    Button NavButton(string text, Action click)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("NavButton") };
        b.Click += (_, _) => click();
        return b;
    }

    void Select(Button active)
    {
        foreach (var b in new[] { _navClips, _navStudio, _navSettings })
            b.Tag = b == active ? "active" : null;
    }

    bool LeaveEditor()
    {
        if (_editor == null && _studio == null) return true;
        if (ExportBusy && MessageBox.Show(this, T("An export is still running. Cancel it?", "Er loopt nog een export. Annuleren?"), "Clipt", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;
        _editor?.Dispose();
        _editor = null;
        _studio?.Dispose();
        _studio = null;
        return true;
    }

    public void ShowLibrary(string? select = null)
    {
        if (!LeaveEditor()) return;
        _library ??= new LibraryView(OpenClip);
        _library.Refresh();
        _host.Content = _library;
        Select(_navClips);
    }

    /// <summary>The multi-track video editor. Exists only while it is on screen; the project itself is on disk.</summary>
    internal StudioView? ShowStudio(string? clipsFolder = null, string? projectFile = null)
    {
        if (_studio != null) return _studio;
        if (!LeaveEditor()) return null;
        _studio = new StudioView(clipsFolder ?? App.Settings.ClipsFolder, projectFile ?? Path.Combine(Clipt.Core.Settings.AppDataFolder, "project.json"));
        _host.Content = _studio;
        Select(_navStudio);
        return _studio;
    }

    void ShowSettings()
    {
        if (!LeaveEditor()) return;
        _host.Content = new SettingsView();
        Select(_navSettings);
    }

    public void OpenClip(string path)
    {
        if (!LeaveEditor()) return;
        _editor = new EditorView(path, () => ShowLibrary());
        _host.Content = _editor;
        Select(_navClips);
    }

    public bool ExportBusy => _editor?.Busy == true || _studio?.Busy == true;

    public void HandleArgs(string[] args, bool activate = false)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--open" && i + 1 < args.Length && File.Exists(args[i + 1])) OpenClip(args[++i]);
            else if (args[i] == "--settings-page") ShowSettings();
        }
        if (activate)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Title bar in the theme's mode (dark unless the light theme is on).</summary>
    public static void DarkTitleBar(Window w)
    {
        int on = Brand.IsLight ? 0 : 1;
        var h = new WindowInteropHelper(w).Handle;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
    }
}
