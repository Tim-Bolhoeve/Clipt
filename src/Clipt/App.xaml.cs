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
        if (e.Args is ["--test-effects", var fxOut, var fxClip, .. var fxMusic]) { TestEffects(fxOut, fxClip, fxMusic.FirstOrDefault()); return; }
        if (e.Args is ["--test-project", var projectOut, .. var projectClips]) { TestProject(projectOut, projectClips); return; }
        if (e.Args is ["--test-channels", var channelsDir, var channelsClip]) { TestChannels(channelsDir, channelsClip); return; }
        if (e.Args is ["--test-notes", var notesDir]) { _ = TestNotesAsync(notesDir); return; }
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

    /// <summary>Dev check without a window: every effect exported, and compared with what the preview makes of it (picture and sound).</summary>
    void TestEffects(string outDir, string clip, string? music)
    {
        Directory.CreateDirectory(outDir);
        Log.Init(outDir, "test-effects.log");
        try
        {
            Ffmpeg.Init();
            var infos = new[] { clip, music }.OfType<string>().ToDictionary(p => p, Media.ClipInfo.Probe);
            var info = infos[clip];
            var pool = new Media.MediaPool();
            pool.Get(clip);
            if (music != null) pool.Get(music);
            var wait = new System.Windows.Threading.DispatcherFrame();
            pool.Loaded += () => { if (pool.Loading == 0) wait.Continue = false; };
            System.Windows.Threading.Dispatcher.PushFrame(wait);

            var cases = new (string Name, Action<Media.ProjectItem> Set)[]
            {
                ("none", _ => { }), ("vivid", i => i.Look = "vivid"), ("bw", i => i.Look = "bw"), ("retro", i => i.Look = "retro"),
                ("sliders", i => { i.Brightness = 30; i.Contrast = -40; i.Saturation = 60; }),
                ("zoom", i => { i.Zoom = 2; i.PanX = -60; i.PanY = 40; }), ("mirror", i => i.Mirror = true),
                ("overlay", i => { i.Vignette = true; i.Bars = true; i.Text = "It's 100% \\ [a]: clip;\nTwo"; i.TextColor = 1; i.TextPlace = "middle"; }),
                ("fade", i => { i.FadeIn = 2; i.FadeOut = 1; }), ("white", i => { i.FadeIn = 2; i.FadeWhite = true; }),
                ("slow", i => i.Speed = 0.5), ("fast", i => i.Speed = 2),
                ("all", i => { i.Speed = 0.5; i.Look = "film"; i.Zoom = 1.5; i.Text = "All"; i.FadeIn = 2; i.Mirror = true; i.Vignette = true; }),
            };
            var player = new Media.ProjectPlayer();
            var exports = new List<(string Name, Media.Project P, string File, Task Done)>();
            var gate = new SemaphoreSlim(3);
            foreach (var (name, set) in cases)
            {
                var p = Media.Project.New();
                p.AddClip(info, 0);
                foreach (var i in p.Items) { i.In = 0.5; i.Out = 3.5; set(i); i.Volume = 0.8; }
                if (name == "all" && music != null) p.AddMusic(infos[music]);
                string file = Path.Combine(outDir, name + ".mp4");
                exports.Add((name, p, file, Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try { await Media.ProjectExporter.ExportAsync(p, infos, file, new Progress<double>(), default); } finally { gate.Release(); }
                })));
            }
            foreach (var (name, p, file, done) in exports)
            {
                try { done.Wait(); } catch (Exception ex) { Log.Error($"{name}: export", ex); continue; }
                var item = p.Items.First();
                const int W = Media.ProjectPlayer.Width, H = Media.ProjectPlayer.Height;
                double t = 1; // 1 s into the piece
                using var srcDec = new Media.VideoDecoder(clip, W, H);
                using var outDec = new Media.VideoDecoder(file, W, H);
                byte[] src = new byte[srcDec.Width * srcDec.Height * 4], got = new byte[outDec.Width * outDec.Height * 4], want = new byte[W * H * 4];
                srcDec.DecodeAt(item.In + t * item.Speed, src, 1 / 60.0);
                outDec.DecodeAt(t, got, 1 / 60.0);
                byte[]? overlay = null;
                if (Media.Effects.OverlayKey(item, W, H).Length > 0) { overlay = new byte[W * H * 4]; Media.Effects.Overlay(item, W, H).CopyPixels(overlay, W * 4, 0); }
                var fx = new Media.Effects.Prepared(Media.Effects.Colors(item), overlay);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int k = 0; k < 20; k++) Media.Effects.Compose(src, srcDec.Width, srcDec.Height, want, W, H, W, H, item, fx, item.FadeAt(t));
                double ms = sw.Elapsed.TotalMilliseconds / 20;
                double[] diff = new double[3], mean = new double[3];
                for (int k = 0; k < want.Length; k++) if (k % 4 < 3) { diff[k % 4] += Math.Abs(want[k] - got[k]); mean[k % 4] += got[k] - want[k]; }
                string D(double[] v) => string.Join("/", v.Reverse().Select(x => (x / (W * H)).ToString("0.0")));

                // Sound: the same samples as the preview's mixer.
                player.Update(p, pool);
                int n = (int)(p.Length * 48000);
                var mix = new float[n * 2];
                player.Mix(0, mix);
                var made = Media.DecodedTrack.DecodeAll(Media.ClipInfo.Probe(file), Media.ClipInfo.Probe(file).Audio, default)[0].Samples;
                double err = 0, power = 0;
                for (int k = 4800; k < Math.Min(mix.Length, made.Length) - 9600; k++) { double a = mix[k], b = made[k] / 32768.0; err += (a - b) * (a - b); power += a * a; }
                Log.Info($"{name,-8} length {p.Length:0.000}/{Media.ClipInfo.Probe(file).Duration:0.000}  diff rgb {D(diff)}  shift {D(mean)}  preview {ms:0.0} ms  sound error {10 * Math.Log10((err + 1e-9) / (power + 1e-9)):0} dB (level {10 * Math.Log10(power / mix.Length + 1e-12):0} dB)");
                foreach (var (what, buf) in new[] { ("preview", want), ("export", got) })
                {
                    var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(W, H, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, buf, W * 4)));
                    using var f = File.Create(Path.Combine(outDir, $"{name}-{what}.jpg"));
                    enc.Save(f);
                }
            }
            // Crossfade: what the preview player itself shows and mixes, against the export, at a few moments.
            {
                var p = Media.Project.New();
                p.AddClip(info, 0); p.AddClip(info, info.Duration);
                foreach (var i in p.Items) if (i.Start == 0) { i.In = 0; i.Out = 2; } else { i.Start = 2; i.In = 1.2; i.Out = 3.7; i.Look = "warm"; }
                p.SetCross(p.Items.Where(i => i.Start > 0).Select(i => i.Id).ToHashSet(), 1);
                string file = Path.Combine(outDir, "cross.mp4");
                Task.Run(() => Media.ProjectExporter.ExportAsync(p, infos, file, new Progress<double>(), default)).Wait();
                const int W = Media.ProjectPlayer.Width, H = Media.ProjectPlayer.Height;
                using var dec = new Media.VideoDecoder(file, W, H);
                byte[] want = new byte[W * H * 4], got = new byte[dec.Width * dec.Height * 4];
                player.Update(p, pool);
                foreach (double t in new[] { 0.9, 1.25, 1.5, 1.75, 2.2 })
                {
                    player.Seek(t);
                    var pump = new System.Windows.Threading.DispatcherFrame();
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    timer.Tick += (_, _) => { timer.Stop(); pump.Continue = false; };
                    timer.Start();
                    System.Windows.Threading.Dispatcher.PushFrame(pump);
                    player.Bitmap.CopyPixels(want, W * 4, 0);
                    dec.DecodeAt(t, got, 1 / 60.0);
                    double diff = 0; for (int k = 0; k < want.Length; k++) if (k % 4 < 3) diff += Math.Abs(want[k] - got[k]);
                    Log.Info($"cross at {t}: diff {diff / (W * H * 3):0.0}");
                }
                var mix = new float[(int)(p.Length * 48000) * 2];
                player.Mix(0, mix);
                var snd = Media.DecodedTrack.DecodeAll(Media.ClipInfo.Probe(file), Media.ClipInfo.Probe(file).Audio, default)[0].Samples;
                double err = 0, power = 0;
                for (int k = 4800; k < Math.Min(mix.Length, snd.Length) - 9600; k++) { err += Math.Pow(mix[k] - snd[k] / 32768.0, 2); power += mix[k] * mix[k]; }
                Log.Info($"cross length {p.Length:0.000}/{Media.ClipInfo.Probe(file).Duration:0.000} sound error {10 * Math.Log10((err + 1e-9) / (power + 1e-9)):0} dB");
            }
            player.Dispose();
            // Everything at once through the two passes of the small export.
            var last = exports[^1].P;
            string small = Path.Combine(outDir, "all-small.mp4");
            var made2 = Task.Run(() => Media.ProjectExporter.ExportSmallAsync(last, infos, 2, small, new Progress<double>(), default)).Result;
            Log.Info($"small (2 MB) {made2.Label}: {new FileInfo(small).Length:N0} bytes, length {last.Length:0.000}/{Media.ClipInfo.Probe(small).Duration:0.000}");
            Log.Info($"temp files left: {Directory.GetFiles(Path.GetTempPath(), $"clipt_*_{Environment.ProcessId}_*").Length}");
        }
        catch (Exception ex) { Log.Error("test effects", ex); }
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
        if (page is "settings" or "settings-export" or "settings-stats")
        {
            win.HandleArgs(new[] { "--settings-page" });
            await Task.Delay(500);
            var view = (win.Content as System.Windows.Controls.Grid)?.Children.OfType<System.Windows.Controls.ContentControl>().First().Content as Views.SettingsView;
            if (page != "settings") { (view?.Content as System.Windows.Controls.ScrollViewer)?.ScrollToVerticalOffset(page == "settings-stats" ? 330 : 840); await Task.Delay(300); }
        }
        if (page == "audio")
        {
            win.HandleArgs(new[] { "--audio-page" });
            await Task.Delay(1500);
            var audio = (win.Content as System.Windows.Controls.Grid)?.Children.OfType<System.Windows.Controls.ContentControl>().First().Content as Views.AudioView;
            Log.Info($"smoke audio: {(audio == null ? "" : await audio.SmokeAsync())}");
            await Task.Delay(700);
        }
        if (page?.StartsWith("studio") == true && win.ShowStudio(Path.GetDirectoryName(Path.GetDirectoryName(smokeClip))!, Path.ChangeExtension(png, ".project.json")) is { } studio)
        {
            await Task.Delay(1500);
            try { if (page.StartsWith("studio-fx")) await studio.SmokeEffectsAsync(Path.Combine(Path.GetDirectoryName(png)!, "music.mp3"), page[^1] - '0'); else await studio.SmokeAsync(); } catch (Exception ex) { Log.Error("smoke studio", ex); }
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

    /// <summary>Dev check: which process goes into which channel, old settings, a project that follows moved clips, and split sound in an export.</summary>
    void TestChannels(string dir, string clip)
    {
        Directory.CreateDirectory(dir);
        Log.Init(dir, "test-channels.log");
        void Check(string what, string got, string want) => Log.Info($"{(got == want ? "ok  " : "FAIL")} {what}: {got}{(got == want ? "" : "  want " + want)}");

        var s = new Settings();
        string Plan(string tree, string sounding, uint self = 0)
        {
            // "2<1:steam" = process 2, child of 1, called steam
            var t = tree.Split(' ').Select(x => x.Split('<', ':')).ToDictionary(x => uint.Parse(x[0]), x => new Clipt.Core.Audio.ProcessTree.Proc(uint.Parse(x[1]), x[2]));
            return string.Join(" ", Clipt.Core.Audio.ProcessTree.Plan(t, sounding.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(uint.Parse), a => Clipt.Core.Audio.Channels.Of(s, a), self).OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));
        }
        const string pc = "1<0:explorer 10<1:steam 11<10:steamwebhelper 12<10:mygame 20<1:discord 21<20:discord 22<20:discord 30<1:firefox 31<30:firefox 40<1:steelseriessonar 50<1:ms-teams 51<50:msedgewebview2 60<1:clipt.recorder 61<60:clipt";
        Check("defaults", Plan(pc, "11 12 21 31 40 51 61", 60), "11=game 12=game 20=chat 31=media 50=chat 61=media");
        Check("chat before any sound", Plan(pc, ""), "20=chat 50=chat");
        Check("launcher and game together", Plan(pc, "10 12"), "10=game 20=chat 50=chat");
        s.Apps["mygame"] = new() { Channel = "aux" };
        Check("game apart from its launcher", Plan(pc, "10 11 12"), "11=game 12=aux 20=chat 50=chat");
        s.Apps["discord"] = new() { Channel = "off" };
        Check("discord off", Plan(pc, "21 12"), "12=aux 50=chat");
        s.Apps["steelseriessonar"] = new() { Channel = "game" };
        Check("router stays out", Plan(pc, "40"), "50=chat");
        Check("explorer with children in other channels", Plan(pc, "1 12"), "12=aux 50=chat");
        Check("three levels, same channel", Plan("1<0:a 2<1:b 3<2:c 4<3:discord", "1 2 3"), ""); // discord off is under all of them

        string file = Path.Combine(dir, "old.json");
        File.WriteAllText(file, """{"Version":1,"RecordDiscord":false,"ExcludedApps":["Spotify.exe"],"Microphone":"none","SizeLimitMB":25}""");
        var old = Settings.LoadOrCreate(file);
        Check("old settings", string.Join(" ", old.Apps.Select(a => $"{a.Key}={a.Value.Channel}")) + $" {old.Microphone} {old.SizeLimitMB} v{old.Version} {File.ReadAllText(file).Contains("RecordDiscord")}", "discord=off discordptb=off discordcanary=off spotify=off none 25 v2 False");
        File.WriteAllText(file, """{"Version":2,"Apps":{"a":{"Channel":"nonsense"},"b":null,"c":{"Channel":"aux"},"d":{"Channel":"mic"}},"ChannelVolumes":{"game":900},"MutedChannels":null}""");
        old = Settings.LoadOrCreate(file);
        Check("broken settings", string.Join(" ", old.Apps.Keys) + $" {old.VolumeOf("game")} {old.VolumeOf("chat")} {old.MutedChannels.Count}", "c 200 100 0");

        string pf = Path.Combine(dir, "project.json");
        var p = Media.Project.New();
        p.Tracks[0].Items.Add(new() { Path = @"C:\Old\a.mp4", Out = 5, SourceLength = 5 });
        p.Tracks[0].Items.Add(new() { Path = @"C:\Other\b.mp4", Start = 5, Out = 5, SourceLength = 5 });
        p.Save(pf);
        Media.Project.MoveClips(pf, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"c:\old\A.mp4"] = @"D:\New\a.mp4" });
        Check("project follows moved clips", string.Join(" ", Media.Project.Load(pf).Items.Select(i => i.Path)), @"D:\New\a.mp4 C:\Other\b.mp4");

        // Split sound: per channel muted or not, in the export.
        Ffmpeg.Init();
        var info = Media.ClipInfo.Probe(clip);
        Log.Info("clip tracks: " + string.Join(", ", info.Audio.Select(a => $"{a.Index} {a.Title}")));
        var infos = new Dictionary<string, Media.ClipInfo>(StringComparer.OrdinalIgnoreCase) { [clip] = info };
        p = Media.Project.New();
        var ids = p.AddClip(info, 0);
        p.SplitSound(ids, _ => info.Sources.Select(a => a.Index).ToList());
        Task.Run(() => Media.ProjectExporter.ExportAsync(p, infos, Path.Combine(dir, "split-all.mp4"), new Progress<double>(), default)).Wait();
        foreach (var t in p.Kind(true)) t.Off = t.Items.Count == 0 || info.Audio[t.Items[0].Sound].Title != "Media";
        Task.Run(() => Media.ProjectExporter.ExportAsync(p, infos, Path.Combine(dir, "split-media.mp4"), new Progress<double>(), default)).Wait();
        Shutdown();
    }

    /// <summary>Dev check: the notes someone sees who skipped versions, and a render of the popup (off screen).</summary>
    async Task TestNotesAsync(string dir)
    {
        Log.Init(dir, "test-notes.log");
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        LoadTheme("dark");
        try
        {
            string Versions(IReadOnlyList<AppUpdate.ReleaseNotes> n) => string.Join(" ", n.Select(x => $"{x.Version}({x.Text.Length})"));
            foreach (var (from, api) in new[] { ("0.6.0", null), ("0.7.0", null), ("0.5.4", null), ("0.6.0", "http://127.0.0.1:9/"), ("0.6.0", "https://api.github.com/"), ("odd", null) })
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var notes = await AppUpdate.NotesAsync(from, "0.8.0", "Newest notes", api);
                Log.Info($"from {from} {api}: {Versions(notes)} in {sw.ElapsedMilliseconds} ms");
                if (api != null || from == "odd") continue;
                var asset = new Velopack.VelopackAsset { PackageId = "Clipt", Version = Velopack.SemanticVersion.Parse("0.8.0") };
                var w = new Views.UpdateWindow(new Velopack.UpdateInfo(asset, false), notes, () => false) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
                w.Show();
                await Task.Delay(400);
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(w);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var f = File.Create(Path.Combine(dir, $"notes-{from}.png"))) enc.Save(f);
                w.Close();
            }
        }
        catch (Exception e) { Log.Error("test notes", e); }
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
        var notes = await AppUpdate.NotesAsync(AppUpdate.Version, info.TargetFullRelease.Version.ToString(), info.TargetFullRelease.NotesMarkdown);
        if (app.Windows.OfType<Views.UpdateWindow>().FirstOrDefault() is { } open) { open.Activate(); return; }
        // Automatic offers: once per version per window session (so "Later" sticks until Clipt is reopened).
        string version = info.TargetFullRelease.Version.ToString();
        if (!manual && version == _autoOffered) return;
        if (!manual) _autoOffered = version;
        var w = new Views.UpdateWindow(info, notes, () => (app.MainWindow as MainWindow)?.ExportBusy == true);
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
