using System.Diagnostics;
using System.Runtime.InteropServices;
using Clipt.Core;
using Clipt.Recorder.Audio;
using Clipt.Recorder.Buffer;
using Clipt.Recorder.Clips;
using Clipt.Recorder.Video;
using Clipt.Recorder.Win32;

namespace Clipt.Recorder;

/// <summary>Wires capture, audio, ring buffer, clip saving and the tray together. Reloads when settings.json changes.</summary>
public sealed unsafe class RecorderApp : IDisposable
{
    Settings _settings;
    readonly string _settingsPath;
    readonly TrayWindow _tray;
    readonly FileSystemWatcher _watcher;
    System.Threading.Timer? _reloadTimer, _displayTimer;
    int _displayMismatch;
    VideoPipeline? _video;
    AudioEngine? _audio;
    SegmentRing? _ring;
    ClipSaver? _saver;
    string? _lastClip;

    /// <summary>Test hook: --test-clip N saves a clip after N seconds and exits.</summary>
    public int TestClipAfterSeconds { get; init; }
    /// <summary>First start after installing (Velopack): open the window once.</summary>
    public bool FirstRun { get; init; }
    /// <summary>Started by hand (shortcut) rather than at Windows logon: show the window (installed builds).</summary>
    public bool OpenWindow { get; init; }
    /// <summary>Set when Velopack restarted us after an update: the new version.</summary>
    public string? UpdatedTo { get; init; }


    public RecorderApp(Settings settings, string settingsPath)
    {
        _settings = settings;
        _settingsPath = settingsPath;
        _tray = new TrayWindow("Clipt");
        _tray.HotkeyPressed += SaveClip;
        _tray.Command += OnCommand;
        _tray.BalloonClicked += () => OpenUi(_lastClip);

        _watcher = new FileSystemWatcher(Path.GetDirectoryName(settingsPath)!, Path.GetFileName(settingsPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        _watcher.Changed += (_, _) => ScheduleReload();
        _watcher.Created += (_, _) => ScheduleReload();
        _watcher.Renamed += (_, _) => ScheduleReload();
        _watcher.EnableRaisingEvents = true;
        _displayTimer = new System.Threading.Timer(_ => _tray.Invoke(CheckDisplay), null, 3000, 3000);
    }

    public int Run()
    {
        try { Ffmpeg.Init(); StartRecording(); }
        catch (Exception e)
        {
            Log.Error("start failed", e);
            _tray.Notify(T("Clipt can't record", "Clipt kan niet opnemen"), e.Message, error: true);
        }
        RegisterHotkey();

        if (AppUpdate.IsInstalled)
        {
            AppUpdate.SetAutostart(_settings.StartWithWindows);
            if (UpdatedTo != null) _tray.Notify(T("Clipt updated", "Clipt bijgewerkt"), T($"You now have version {UpdatedTo}.", $"Je hebt nu versie {UpdatedTo}."));
            if (FirstRun || OpenWindow) OpenUi(null);
        }
        new Thread(WaitForQuitSignal) { IsBackground = true, Name = "quit-signal" }.Start();

        if (TestClipAfterSeconds > 0)
            new Thread(() =>
            {
                Thread.Sleep(TestClipAfterSeconds * 1000);
                _tray.Invoke(SaveClip);
                Thread.Sleep(500);
                while (_saver?.Busy == true) Thread.Sleep(100);
                LogMemory("after test clip");
                _tray.Invoke(_tray.Close);
            }) { IsBackground = true }.Start();

        _tray.Run();
        return 0;
    }

    /// <summary>The window asks us to quit (named event) right before it applies an update.</summary>
    void WaitForQuitSignal()
    {
        try
        {
            using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, AppUpdate.QuitEventName);
            ev.WaitOne();
            Log.Info("quit requested (update)");
            _tray.Invoke(_tray.Close);
        }
        catch (Exception e) { Log.Warn($"quit signal: {e.Message}"); }
    }

    void RegisterHotkey()
    {
        _tray.UnregisterHotkey();
        var hk = HotkeyDef.Parse(_settings.Hotkey);
        if (hk is { } def && _tray.RegisterHotkey(def))
        {
            _tray.HotkeyLabel = def.Text;
            Log.Info($"hotkey {def.Text} registered");
            return;
        }
        int err = Marshal.GetLastWin32Error();
        string why = hk == null ? T($"'{_settings.Hotkey}' is not a valid key combination", $"'{_settings.Hotkey}' is geen geldige toetscombinatie")
            : T($"{_settings.Hotkey} is already used by another program (e.g. the NVIDIA overlay)", $"{_settings.Hotkey} wordt al door een ander programma gebruikt (bijv. de NVIDIA-overlay)");
        Log.Warn($"hotkey not registered: {why} (err {err})");
        _tray.HotkeyLabel = "";
        _tray.Notify(T("Hotkey doesn't work", "Sneltoets werkt niet"), why + T(". Pick another one in Settings.", ". Kies een andere in de instellingen."), error: true);
    }

    /// <summary>Before 0.5.1 the buffer was &lt;main folder&gt;\buffer: delete only our own segment files there, then the folder if empty.</summary>
    void RemoveOldBuffer()
    {
        string old = _settings.OldBufferFolder;
        if (!Directory.Exists(old)) return;
        try
        {
            foreach (var f in Directory.GetFiles(old, "seg_*.ts").Concat(Directory.GetFiles(old, "clip_*.ts")))
                try { File.Delete(f); } catch { }
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
            Log.Info($"old buffer folder cleaned: {old}");
        }
        catch (Exception e) { Log.Warn($"old buffer cleanup: {e.Message}"); }
    }

    void StartRecording()
    {
        Directory.CreateDirectory(_settings.ClipsFolder);

        _video = new VideoPipeline(_settings);
        _video.Initialize();
        _audio = new AudioEngine(_settings);

        // Keep a little more than the longest possible clip.
        RemoveOldBuffer();
        ClipStorage.MigrateOldFolder(_settings.OldClipsFolder, _settings.ClipsFolder);
        _ring = new SegmentRing(Settings.BufferFolder, _settings.SecondsBack + _settings.SecondsAfter + 10);
        _ring.AddStream(_video.Encoder.Context);
        var tracks = _audio.Tracks;
        var ring = _ring;
        for (int i = 0; i < tracks.Count; i++)
        {
            int stream = ring.AddStream(tracks[i].Encoder.Context);
            tracks[i].Encoder.Sink = p => ring.WriteAudio(stream, (FFmpeg.AutoGen.AVPacket*)p);
        }
        _video.Encoder.SetSink(p => ring.WriteVideo((FFmpeg.AutoGen.AVPacket*)p));
        _video.OnFatal = msg => _tray.Invoke(() => _tray.Notify("Clipt", msg, error: true));
        _saver = new ClipSaver(_settings, _ring, _audio.HeardTracks);

        _audio.Start();
        _video.Start();
        UpdateTooltip();
        Log.Info("recording");
        new Thread(() => { Thread.Sleep(5000); LogMemory("5 s after start"); }) { IsBackground = true }.Start();
    }

    void StopRecording()
    {
        // Let a running clip save finish before its segments disappear.
        for (int i = 0; i < 100 && _saver?.Busy == true; i++) Thread.Sleep(100);
        _video?.Stop();
        _audio?.Dispose();
        _ring?.Dispose();
        _video?.Dispose();
        _video = null; _audio = null; _ring = null; _saver = null;
    }

    /// <summary>
    /// Right after boot Windows can still be shuffling monitors, so the "main screen" we picked may not be it.
    /// When the screen we should record differs for two checks in a row, restart the capture on the right one.
    /// </summary>
    void CheckDisplay()
    {
        if (_video == null) return;
        string? wanted = Displays.Wanted(_settings.Monitor);
        if (wanted == null || wanted.Equals(_video.MonitorName, StringComparison.OrdinalIgnoreCase)) { _displayMismatch = 0; return; }
        if (++_displayMismatch < 2) return;
        _displayMismatch = 0;
        Log.Info($"screen changed: recording {_video.MonitorName}, should be {wanted}; restarting capture");
        StopRecording();
        try { StartRecording(); }
        catch (Exception e)
        {
            Log.Error("restart failed", e);
            _tray.Notify(T("Clipt can't record", "Clipt kan niet opnemen"), e.Message, error: true);
        }
    }

    void ScheduleReload()
    {
        _reloadTimer?.Dispose();
        _reloadTimer = new System.Threading.Timer(_ => _tray.Invoke(Reload), null, 600, Timeout.Infinite);
    }

    void UpdateTooltip() => _tray.SetTooltip(T($"Clipt — {_settings.Hotkey} to clip", $"Clipt — {_settings.Hotkey} om te clippen"));

    void Reload()
    {
        Settings next;
        try { next = Settings.LoadOrCreate(_settingsPath); }
        catch (Exception e) { Log.Warn($"reload failed: {e.Message}"); return; }
        var prev = _settings;
        _settings = next;
        if (next.Language != prev.Language) Lang.Apply(next.Language);
        if (next.Hotkey != prev.Hotkey) RegisterHotkey();
        if (next.Hotkey != prev.Hotkey || next.Language != prev.Language) UpdateTooltip();
        if (next.StartWithWindows != prev.StartWithWindows && AppUpdate.IsInstalled) AppUpdate.SetAutostart(next.StartWithWindows);
        if (next.CaptureDiffers(prev) || _video == null)
        {
            Log.Info("settings changed, restarting capture");
            StopRecording();
            try { StartRecording(); }
            catch (Exception e)
            {
                Log.Error("restart failed", e);
                _tray.Notify(T("Clipt can't record", "Clipt kan niet opnemen"), e.Message, error: true);
            }
        }
        else
        {
            if (_saver != null) _saver.Settings = next;
            _audio?.Apply(next);
            _video.Apply(next);
        }
    }

    void SaveClip()
    {
        if (_saver == null) { _tray.Notify("Clipt", T("Not recording.", "Er wordt niet opgenomen."), error: true); return; }
        Log.Info("clip requested");
        _saver.SaveAsync(
            path => _tray.Invoke(() =>
            {
                _lastClip = path;
                if (_settings.ClipSound) ClipSound.Play();
                var len = TimeSpan.FromSeconds(_settings.SecondsBack + _settings.SecondsAfter);
                if (TestClipAfterSeconds == 0) _tray.Notify(T("Clip saved", "Clip opgeslagen"), $"{Path.GetFileName(Path.GetDirectoryName(path))} · {(int)len.TotalMinutes}:{len.Seconds:00} — " + T("click to edit", "klik om te bewerken"));
                CheckStorage();
            }),
            err => _tray.Invoke(() => _tray.Notify(T("Clip failed", "Clip mislukt"), err, error: true)));
    }

    DateTime _lastStorageWarning = DateTime.MinValue;

    /// <summary>After a clip: keep the clips folder under the limit (auto cleanup), or warn once a day when it is over.</summary>
    void CheckStorage()
    {
        var s = _settings;
        if (s.MaxStorageGB <= 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var (bytes, deleted) = ClipStorage.Enforce(s.ClipsFolder, s.MaxStorageGB, s.AutoCleanup, Settings.ProjectFile);
                if (deleted > 0) Log.Info($"cleanup: {deleted} old clip(s) deleted, now {ClipStorage.FormatBytes(bytes)}");
                else if (bytes > s.MaxStorageGB * 1_000_000_000L && DateTime.Now - _lastStorageWarning > TimeSpan.FromDays(1))
                {
                    _lastStorageWarning = DateTime.Now;
                    // With cleanup on, what is left is kept on purpose, so turning it on is no advice.
                    if (s.AutoCleanup)
                        _tray.Invoke(() => _tray.Notify(T("Clipt: folder almost full", "Clipt: map bijna vol"),
                            T($"Your clips take {ClipStorage.FormatBytes(bytes)} (limit {s.MaxStorageGB} GB). Favorites and clips in the video editor are not deleted automatically.",
                              $"Je clips nemen {ClipStorage.FormatBytes(bytes)} in (limiet {s.MaxStorageGB} GB). Favorieten en clips in de video-editor worden niet automatisch verwijderd.")));
                    else _tray.Invoke(() => _tray.Notify(T("Clipt: folder almost full", "Clipt: map bijna vol"),
                        T($"Your clips take {ClipStorage.FormatBytes(bytes)} (limit {s.MaxStorageGB} GB). Clean up, or turn on automatic cleanup in Settings.",
                          $"Je clips nemen {ClipStorage.FormatBytes(bytes)} in (limiet {s.MaxStorageGB} GB). Ruim op, of zet automatisch opruimen aan in Instellingen.")));
                }
            }
            catch (Exception e) { Log.Warn($"storage check: {e.Message}"); }
        });
    }

    void OnCommand(int id)
    {
        switch (id)
        {
            case TrayWindow.CMD_CLIP: SaveClip(); break;
            case TrayWindow.CMD_OPEN: OpenUi(null); break;
            case TrayWindow.CMD_FOLDER:
                Directory.CreateDirectory(_settings.ClipsFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ClipsFolder}\"") { UseShellExecute = true });
                break;
            case TrayWindow.CMD_SETTINGS: OpenUi(null, "--settings-page"); break;
            case TrayWindow.CMD_EXIT: _tray.Close(); break;
        }
    }

    /// <summary>Starts the Clipt window (Clipt.exe next to us, or `dotnet exec Clipt.dll` for dev builds).</summary>
    void OpenUi(string? clip, string? extra = null) => StartUi(clip, extra, msg => _tray.Notify("Clipt", msg, error: true));

    public static void StartUi(string? clip, string? extra, Action<string>? error = null)
    {
        try
        {
            string dir = AppContext.BaseDirectory;
            string args = (clip != null ? $"--open \"{clip}\" " : "") + (extra ?? "");
            string exe = Path.Combine(dir, "Clipt.exe"), dll = Path.Combine(dir, "Clipt.dll");
            ProcessStartInfo psi;
            if (File.Exists(exe)) psi = new ProcessStartInfo(exe, args);
            else if (File.Exists(dll)) psi = new ProcessStartInfo(Environment.ProcessPath!, $"exec \"{dll}\" {args}");
            else { error?.Invoke(T("The Clipt window was not found.", "Het Clipt-venster is niet gevonden.")); return; }
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
        }
        catch (Exception e) { Log.Error("open UI", e); }
    }

    static void LogMemory(string label)
    {
        var p = Process.GetCurrentProcess();
        var c = new PMC2 { cb = (uint)Marshal.SizeOf<PMC2>() };
        GetProcessMemoryInfo(p.Handle, ref c, c.cb);
        Log.Info($"memory {label}: task manager {(long)c.PrivateWorkingSetSize / 1048576} MB, working set {p.WorkingSet64 / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576.0:F1} MB");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PMC2
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }
    [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr h, ref PMC2 c, uint cb);

    public void Dispose()
    {
        _watcher.Dispose();
        _reloadTimer?.Dispose();
        _displayTimer?.Dispose();
        _tray.UnregisterHotkey();
        StopRecording();
        _tray.Dispose();
        Log.Info("stopped");
    }
}
