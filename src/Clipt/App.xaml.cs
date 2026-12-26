using System.IO.Pipes;
using System.Windows;
using System.Windows.Threading;
using Clipt.Core;

namespace Clipt;

public partial class App : Application
{
    const string PipeName = "Clipt.UI";
    Mutex? _mutex;
    static bool Smoke;

    public static Settings Settings { get; private set; } = new();
    /// <summary>CLIPT_SETTINGS: other settings file for dev checks, so they never touch the user's own.</summary>
    public static string SettingsPath => Environment.GetEnvironmentVariable("CLIPT_SETTINGS") ?? Settings.DefaultPath;

    public static void SaveSettings()
    {
        try { Settings.Save(SettingsPath); } catch (Exception e) { Log.Warn($"settings save: {e.Message}"); }
    }

    // Own taskbar identity, so the window groups as "Clipt" and not as dotnet.exe (dev builds run via dotnet exec).
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    protected override void OnStartup(StartupEventArgs e)
    {
        // Velopack needs this in every exe of the package, not only the main one: without it UpdateManager
        // has no locator here and the update popup / "check for updates" silently fail.
        Velopack.VelopackApp.Build().Run();
        SetCurrentProcessExplicitAppUserModelID("Clipt.App");
        if (e.Args is ["--test-update", var outFile]) { TestUpdate(outFile); return; }
        if (e.Args is ["--test-export", var clip, var outDir]) { TestExport(clip, outDir); return; }
        if (e.Args is ["--test-project", var projectOut, .. var projectClips]) { TestProject(projectOut, projectClips); return; }
        if (e.Args is ["--test-cleanup", var dir]) { TestCleanup(dir); return; }
        // Dev renders (--smoke) never talk to a Clipt window that is already open: own mutex name, no hand-over.
        bool smoke = e.Args.Length > 0 && e.Args[0] == "--smoke";
        _mutex = new Mutex(true, smoke ? $@"Local\Clipt.UI.smoke.{Environment.ProcessId}" : @"Local\Clipt.UI", out bool first);
        if (!first)
        {
            // Already open: hand over the arguments and quit.
            try
            {
                using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                c.Connect(1500);
                using var w = new StreamWriter(c);
                w.Write(string.Join("\n", e.Args));
            }
            catch { }
            Shutdown();
            return;
        }

        Smoke = e.Args.Length > 0 && e.Args[0] == "--smoke";
        Log.Init(Settings.AppDataFolder, "clipt.log");
        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error("ui", ex.Exception);
            if (Smoke) { Shutdown(1); ex.Handled = true; return; }
            MessageBox.Show(ex.Exception.Message, "Clipt", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        Settings = Settings.LoadOrCreate(SettingsPath);
        ApplyLanguage(Environment.GetEnvironmentVariable("CLIPT_LANG") ?? Settings.Language);
        LoadTheme(Environment.GetEnvironmentVariable("CLIPT_THEME") ?? Settings.Theme);
        try { Ffmpeg.Init(); }
        catch (Exception ex)
        {
            MessageBox.Show(T("FFmpeg not found: ", "FFmpeg niet gevonden: ") + ex.Message, "Clipt", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        if (e.Args is ["--smoke", var smokeClip, var png, ..])
        {
            // Dev check: off screen, never activated; opens the clip, plays 2 s, saves a render of the window, quits.
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = -20000; win.Top = -20000; win.ShowActivated = false; win.ShowInTaskbar = false;
            win.Show();
            win.OpenClip(smokeClip);
            _ = SmokeAsync(win, smokeClip, png, e.Args.Length > 3 ? e.Args[3] : null);
            return;
        }
        win.Show();
        win.HandleArgs(e.Args);
        // Updates are only offered when someone opens the window on purpose, never in the background.
        _ = ShowUpdateAsync(manual: false);
        new Thread(ListenPipe) { IsBackground = true, Name = "ui-pipe" }.Start();
    }

    /// <summary>Dev check without a window: untouched original, trimmed+mixed original and the size-limited export.</summary>
    void TestExport(string clip, string outDir)
    {
        Log.Init(outDir, "test-export.log");
        Task.Run(async () =>
        {
            try
            {
                Ffmpeg.Init();
                Directory.CreateDirectory(outDir);
                var info = Media.ClipInfo.Probe(clip);
                Log.Info($"probe: {info.Width}x{info.Height}@{info.Fps:0.##} {info.Duration:0.00}s vbr={info.VideoBitrate} audio=[{string.Join(", ", info.Audio.Select(a => a.Title))}]");
                var prog = new Progress<double>();
                var plain = Media.ClipEdit.Load(clip + ".none", info);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await Media.Exporter.ExportOriginalAsync(info, plain, Path.Combine(outDir, "original.mp4"), prog, default);
                Log.Info($"original untouched: {new FileInfo(Path.Combine(outDir, "original.mp4")).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");
                var edit = Media.ClipEdit.Load(clip + ".none", info);
                edit.In = 1; edit.Out = Math.Max(2, info.Duration - 1);
                if (edit.Volumes.Length > 0) edit.Volumes[0] = 0.5f;
                if (edit.Muted.Length > 1) edit.Muted[^1] = true;
                sw.Restart();
                await Media.Exporter.ExportOriginalAsync(info, edit, Path.Combine(outDir, "trimmed.mp4"), prog, default);
                Log.Info($"original trimmed: {new FileInfo(Path.Combine(outDir, "trimmed.mp4")).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");
                sw.Restart();
                var whole = await Media.Exporter.ExportSmallAsync(info, plain, Settings.SizeLimitMB, Path.Combine(outDir, "small-untouched.mp4"), prog, default);
                Log.Info($"small untouched {whole.Label} copy={whole.Copy}: {new FileInfo(Path.Combine(outDir, "small-untouched.mp4")).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");
                sw.Restart();
                var plan = await Media.Exporter.ExportSmallAsync(info, edit, Settings.SizeLimitMB, Path.Combine(outDir, "small.mp4"), prog, default);
                Log.Info($"small {plan.Label}: {new FileInfo(Path.Combine(outDir, "small.mp4")).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");

                // Cuts + 9:16 crop: keep 1–3 s and 5–(end-1) s.
                edit.Splits = new() { 3, 5 };
                edit.ToggleRemoved(3, 5);
                edit.CropPreset = "9:16";
                edit.Crop = Controls.CropOverlay.Centered(9.0 / 16, info.Width, info.Height);
                Log.Info($"cut edit: kept {string.Join(", ", edit.Kept().Select(k => $"{k.Start:0.##}-{k.End:0.##}"))} = {edit.Length:0.00}s, crop {edit.CropPixels(info)}");
                sw.Restart();
                await Media.Exporter.ExportOriginalAsync(info, edit, Path.Combine(outDir, "cut-crop.mp4"), prog, default);
                Log.Info($"original cut+crop: {new FileInfo(Path.Combine(outDir, "cut-crop.mp4")).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");
                sw.Restart();
                plan = await Media.Exporter.ExportSmallAsync(info, edit, Settings.SizeLimitMB, Path.Combine(outDir, "cut-crop-small.mp4"), prog, default);
                Log.Info($"small cut+crop {plan.Label}: {new FileInfo(Path.Combine(outDir, "cut-crop-small.mp4")).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");
            }
            catch (Exception ex) { Log.Error("test export", ex); }
        }).Wait();
        Shutdown();
    }

    /// <summary>Dev check without a window: a project with a gap, an overlay on V2, an audio-only piece and many cuts, exported both ways.</summary>
    void TestProject(string outDir, string[] clips)
    {
        Directory.CreateDirectory(outDir);
        Log.Init(outDir, "test-project.log");
        Task.Run(async () =>
        {
            try
            {
                Ffmpeg.Init();
                var infos = clips.Select(Media.ClipInfo.Probe).ToDictionary(i => i.Path);
                foreach (var i in infos.Values) Log.Info($"source {i.Width}x{i.Height}@{i.Fps:0.##} {i.Duration:0.00}s {Path.GetFileName(i.Path)}");
                var a = infos[clips[0]]; var b = infos[clips[^1]];
                var p = Media.Project.New();
                p.AddClip(a, 0);
                p.AddClip(b, a.Duration + 1);                    // 1 s gap
                p.AddClip(b, 2, p.Kind(false)[1]);               // over the first clip
                p.AddClip(a, p.Length, p.Kind(true)[1]);         // sound only, after the picture
                async Task Run(string name, Media.Project project, bool small)
                {
                    string file = Path.Combine(outDir, name);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    if (small) await Media.ProjectExporter.ExportSmallAsync(project, infos, Settings.SizeLimitMB, file, new Progress<double>(), default);
                    else await Media.ProjectExporter.ExportAsync(project, infos, file, new Progress<double>(), default);
                    Log.Info($"{name}: expected {project.Length:0.000}s, got {Media.ClipInfo.Probe(file).Duration:0.000}s, {new FileInfo(file).Length:N0} bytes, {sw.Elapsed.TotalSeconds:0.0}s");
                }
                Log.Info("segments: " + string.Join(", ", p.VideoSegments().Select(s => $"{s.Start:0.00}-{s.End:0.00} {Path.GetFileName(s.Path)}@{s.In:0.00}")));
                await Run("project.mp4", p, false);
                await Run("project-small.mp4", p, true);

                // 40 pieces of 0.5 s, alternating between the clips.
                var many = Media.Project.New();
                for (int k = 0; k < 40; k++)
                {
                    var src = k % 2 == 0 ? a : b;
                    var ids = many.AddClip(src, k * 0.5);
                    foreach (var i in many.Items.Where(i => ids.Contains(i.Id))) { i.In = k * 0.1; i.Out = i.In + 0.5; }
                }
                await Run("many.mp4", many, false);
            }
            catch (Exception ex) { Log.Error("test project", ex); }
        }).Wait();
        Shutdown();
    }

    async Task SmokeAsync(MainWindow win, string smokeClip, string png, string? page)
    {
        await Task.Delay(3000);
        var editor = (win.Content as System.Windows.Controls.Grid)?.Children.OfType<System.Windows.Controls.ContentControl>().First().Content as Views.EditorView;
        if (page == "edit") Log.Info($"smoke edit: {editor?.SmokeEdit()}");
        editor?.SmokePlay();
        await Task.Delay(2000);
        Log.Info($"smoke: {editor?.SmokeState()}");
        if (page is "settings" or "settings-export")
        {
            win.HandleArgs(new[] { "--settings-page" });
            await Task.Delay(500);
            var view = (win.Content as System.Windows.Controls.Grid)?.Children.OfType<System.Windows.Controls.ContentControl>().First().Content as Views.SettingsView;
            if (page == "settings-export") { (view?.Content as System.Windows.Controls.ScrollViewer)?.ScrollToVerticalOffset(600); await Task.Delay(300); }
        }
        if (page == "studio" && win.ShowStudio(Path.GetDirectoryName(Path.GetDirectoryName(smokeClip))!, Path.ChangeExtension(png, ".project.json")) is { } studio)
        {
            await Task.Delay(1500);
            try { await studio.SmokeAsync(); } catch (Exception ex) { Log.Error("smoke studio", ex); }
        }
        if (page == "library") { win.ShowLibrary(); await Task.Delay(2500); }
        if (page == "roundtrip") { win.ShowLibrary(); await Task.Delay(1500); win.HandleArgs(new[] { "--settings-page" }); await Task.Delay(500); win.ShowLibrary(); await Task.Delay(2000); }
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)win.ActualWidth, (int)win.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render((System.Windows.Media.Visual)win.Content);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using (var f = File.Create(png)) enc.Save(f);
        win.Close();
    }

    /// <summary>Dev check on a scratch folder: 6 fake clips of 1 MB (one favourite, one in a project), limit 3.5 MB → oldest non-favourites go.</summary>
    /// <summary>Dev check: is this exe seen as installed, and does it find a newer release?</summary>
    void TestUpdate(string outFile)
    {
        Log.Init(Path.GetDirectoryName(Path.GetFullPath(outFile))!, "test-update.log");
        var info = Task.Run(AppUpdate.CheckAsync).GetAwaiter().GetResult();
        File.WriteAllText(outFile, $"installed={AppUpdate.IsInstalled} version={AppUpdate.Version} update={info?.TargetFullRelease.Version}");
        Shutdown();
    }

    void TestCleanup(string dir)
    {
        Log.Init(dir, "test-cleanup.log");
        var clips = Path.Combine(dir, "clips");
        Directory.CreateDirectory(Path.Combine(clips, "GameA"));
        Directory.CreateDirectory(Path.Combine(clips, "GameB"));
        var t = DateTime.Now.AddHours(-10);
        for (int i = 0; i < 6; i++)
        {
            string f = Path.Combine(clips, i % 2 == 0 ? "GameA" : "GameB", $"clip{i}.mp4");
            File.WriteAllBytes(f, new byte[1_000_000]);
            File.SetLastWriteTime(f, t.AddHours(i)); // clip0 oldest, clip5 newest
        }
        ClipStorage.SetFavorite(clips, Path.Combine(clips, "GameB", "clip1.mp4"), true);
        // clip0 (the oldest) is in the video editor's project.
        string project = Path.Combine(dir, "project.json");
        var p = Media.Project.New();
        p.Tracks[0].Items.Add(new() { Path = Path.Combine(clips, "GameA", "clip0.mp4"), Out = 5, SourceLength = 5 });
        p.Save(project);
        File.WriteAllText(project + ".broken", "{");
        var broken = ClipStorage.Enforce(clips, 3_500_000L, autoDelete: true, project + ".broken");
        Log.Info($"unreadable project: deleted {broken.Deleted}");
        var warn = ClipStorage.Enforce(clips, 3_500_000L, autoDelete: false, project);
        Log.Info($"no auto: {warn.Bytes:N0} bytes, deleted {warn.Deleted}");
        var res = ClipStorage.Enforce(clips, 3_500_000L, autoDelete: true, project);
        Log.Info($"auto: {res.Bytes:N0} bytes, deleted {res.Deleted}; left: {string.Join(", ", ClipStorage.Clips(clips).Select(c => c.Name).Order())}");
        Shutdown();
    }

    /// <summary>Checks GitHub and shows the update popup (owned by the main window when that is open).</summary>
    /// <summary>UI texts (Lang.T) and number/date formats follow the chosen language.</summary>
    static void ApplyLanguage(string language)
    {
        Lang.Apply(language);
        var culture = new System.Globalization.CultureInfo(Lang.Dutch ? "nl-NL" : "en-GB");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(culture.IetfLanguageTag)));
    }

    /// <summary>Palette (dark or light) first, then the styles that use it. Must run before any window is made.</summary>
    void LoadTheme(string theme)
    {
        bool light = theme == "light" || (theme == "system" && WindowsUsesLightApps());
        Brand.IsLight = light;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(light ? "Palette.Light.xaml" : "Palette.Dark.xaml", UriKind.Relative) });
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("Theme.xaml", UriKind.Relative) });
    }

    static bool WindowsUsesLightApps()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    /// <summary>Opens a fresh window process (e.g. after a theme change) and closes this one.</summary>
    public static void RestartWindow(params string[] args)
    {
        var app = (App)Current;
        try { app._mutex?.ReleaseMutex(); app._mutex?.Dispose(); app._mutex = null; } catch { }
        string exe = Environment.ProcessPath!;
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Clipt.dll"));
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        System.Diagnostics.Process.Start(psi);
        app.Shutdown();
    }

    static string? _autoOffered;

    public static async Task ShowUpdateAsync(bool manual)
    {
        var info = await AppUpdate.CheckAsync();
        var app = (App)Current;
        if (info == null)
        {
            if (manual) MessageBox.Show(app.MainWindow!, T($"You have the latest version ({AppUpdate.Version}).", $"Je hebt de nieuwste versie ({AppUpdate.Version})."), "Clipt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (app.Windows.OfType<Views.UpdateWindow>().FirstOrDefault() is { } open) { open.Activate(); return; }
        // Automatic offers: once per version per window session (so "Later" sticks until Clipt is reopened).
        string version = info.TargetFullRelease.Version.ToString();
        if (!manual && version == _autoOffered) return;
        if (!manual) _autoOffered = version;
        var w = new Views.UpdateWindow(info, () => (app.MainWindow as MainWindow)?.ExportBusy == true);
        if (app.MainWindow is MainWindow main && main.IsVisible) w.Owner = main;
        else app.MainWindow = w;
        w.Show();
        w.Activate();
    }

    void ListenPipe()
    {
        while (true)
        {
            try
            {
                using var s = new NamedPipeServerStream(PipeName, PipeDirection.In);
                s.WaitForConnection();
                using var r = new StreamReader(s);
                var args = r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.HandleArgs(args, activate: true));
            }
            catch (Exception e) { Log.Warn($"pipe: {e.Message}"); Thread.Sleep(500); }
        }
    }
}
