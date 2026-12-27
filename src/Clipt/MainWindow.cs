using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Clipt.Views;

namespace Clipt;

/// <summary>Shell: navigation on the left (Clips, Video editor, Audio, Settings), page on the right. The editor replaces the page.</summary>
public sealed class MainWindow : Window
{
    readonly ContentControl _host = new();
    readonly Button _navClips, _navStudio, _navAudio, _navSettings;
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
        _navClips = NavButton("\uE8B2", T("Clips", "Clips"), () => ShowLibrary());
        _navStudio = NavButton("\uE8C6", T("Video editor", "Video-editor"), () => ShowStudio());
        _navAudio = NavButton("\uE767", "Audio", ShowAudio);
        _navSettings = NavButton("\uE713", T("Settings", "Instellingen"), ShowSettings);
        // A new page: add its button to a section here, or make a new section.
        nav.Children.Add(NavSection(T("CAPTURE AND EDIT", "OPNEMEN EN BEWERKEN"), _navClips, _navStudio, _navAudio));
        var bottom = new StackPanel { Margin = new Thickness(12, 0, 12, 36) };
        bottom.Children.Add(NavSection("APP", _navSettings));

        var side = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(nav, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        side.Children.Add(nav);
        side.Children.Add(bottom);

        var navBorder = new Border { Width = 200, Background = (Brush)FindResource("Panel"), Child = side };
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
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 18) };
        var glyph = new Image { Source = new System.Windows.Media.Imaging.BitmapImage(Brand.Logo(64)), Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(glyph, BitmapScalingMode.HighQuality);
        row.Children.Add(glyph);
        row.Children.Add(new TextBlock { Text = "Clipt", FontFamily = Brand.Display, FontWeight = FontWeights.Bold, FontSize = 20, Margin = new Thickness(8, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    /// <summary>A group in the sidebar: a line, a small title and the buttons under it.</summary>
    static StackPanel NavSection(string title, params Button[] buttons)
    {
        var p = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        p.Children.Add(new Border { Height = 1, Background = Brand.Brush("Line"), Margin = new Thickness(2, 0, 2, 12) });
        p.Children.Add(new TextBlock { Text = title, Style = Brand.Style("H2"), Margin = new Thickness(14, 0, 0, 6) });
        foreach (var b in buttons) p.Children.Add(b);
        return p;
    }

    Button NavButton(string glyph, string text, Action click)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        // Fixed width and weight: the texts line up and nothing moves when a tab becomes active.
        row.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15, FontWeight = FontWeights.Normal, Width = 26, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Content = row, Style = (Style)FindResource("NavButton") };
        System.Windows.Automation.AutomationProperties.SetName(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    void Select(Button active)
    {
        foreach (var b in new[] { _navClips, _navStudio, _navAudio, _navSettings })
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
        _studio = new StudioView(clipsFolder ?? App.Settings.ClipsFolder, projectFile ?? Clipt.Core.Settings.ProjectFile);
        _host.Content = _studio;
        Select(_navStudio);
        return _studio;
    }

    /// <summary>Which app is recorded in which channel, volumes and the microphone.</summary>
    public void ShowAudio()
    {
        if (!LeaveEditor()) return;
        _host.Content = new AudioView();
        Select(_navAudio);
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
            else if (args[i] == "--audio-page") ShowAudio();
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
