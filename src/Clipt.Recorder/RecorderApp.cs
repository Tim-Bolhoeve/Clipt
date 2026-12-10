using System.Diagnostics;
using System.Runtime.InteropServices;
using Clipt.Recorder.Audio;
using Clipt.Recorder.Buffer;
using Clipt.Recorder.Clips;
using Clipt.Recorder.Video;
using Clipt.Recorder.Win32;

namespace Clipt.Recorder;

/// <summary>Wires capture, audio, ring buffer, clip saving and the tray together.</summary>
public sealed unsafe class RecorderApp : IDisposable
{
    readonly Settings _settings;
    readonly string _settingsPath;
    readonly TrayWindow _tray;
    VideoPipeline? _video;
    AudioEngine? _audio;
    SegmentRing? _ring;
    ClipSaver? _saver;

    /// <summary>Test hook: --test-clip N saves a clip after N seconds and exits.</summary>
    public int TestClipAfterSeconds { get; init; }

    public RecorderApp(Settings settings, string settingsPath)
    {
        _settings = settings;
        _settingsPath = settingsPath;
        _tray = new TrayWindow("Clipt");
        _tray.HotkeyPressed += SaveClip;
        _tray.Command += OnCommand;
    }

    public int Run()
    {
        try { StartRecording(); }
        catch (Exception e)
        {
            Log.Error("start failed", e);
            _tray.Notify("Clipt kan niet opnemen", e.Message, error: true);
        }

        var hk = HotkeyDef.Parse(_settings.Hotkey);
        if (hk is { } def && _tray.RegisterHotkey(def))
        {
            _tray.HotkeyLabel = def.Text;
            Log.Info($"hotkey {def.Text} registered");
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            string why = hk == null ? $"'{_settings.Hotkey}' is geen geldige toetscombinatie"
                : $"{_settings.Hotkey} wordt al door een ander programma gebruikt (bijv. de NVIDIA-overlay)";
            Log.Warn($"hotkey not registered: {why} (err {err})");
            _tray.Notify("Sneltoets werkt niet", why + ". Kies een andere in de instellingen.", error: true);
        }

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

    void StartRecording()
    {
        Ffmpeg.Init();
        Directory.CreateDirectory(_settings.ClipsFolder);

        _video = new VideoPipeline(_settings);
        _video.Initialize();
        _audio = new AudioEngine(_settings);

        // Keep a little more than the longest possible clip.
        _ring = new SegmentRing(_settings.BufferFolder, _settings.SecondsBack + _settings.SecondsAfter + 10);
        _ring.AddStream(_video.Encoder.Context);
        var tracks = _audio.Tracks;
        for (int i = 0; i < tracks.Count; i++)
        {
            int stream = _ring.AddStream(tracks[i].Encoder.Context);
            tracks[i].Encoder.Sink = p => _ring.WriteAudio(stream, (FFmpeg.AutoGen.AVPacket*)p);
        }
        _video.Encoder.SetSink(p => _ring.WriteVideo((FFmpeg.AutoGen.AVPacket*)p));
        _video.OnFatal = msg => _tray.Invoke(() => _tray.Notify("Clipt", msg, error: true));
        _saver = new ClipSaver(_settings, _ring, tracks.Select(t => t.Name).ToArray());

        _audio.Start();
        _video.Start();
        _tray.SetTooltip($"Clipt — neemt op ({_video.Width}x{_video.Height}@{_video.Fps}, laatste {_settings.SecondsBack} s)");
        Log.Info("recording");
        new Thread(() => { Thread.Sleep(5000); LogMemory("5 s after start"); }) { IsBackground = true }.Start();
    }

    void SaveClip()
    {
        if (_saver == null) { _tray.Notify("Clipt", "Er wordt niet opgenomen.", error: true); return; }
        Log.Info("clip requested");
        _saver.SaveAsync(
            path => _tray.Invoke(() =>
            {
                if (_settings.ClipSound) ClipSound.Play();
                _tray.Notify("Clip opgeslagen", Path.GetFileName(path));
            }),
            err => _tray.Invoke(() => _tray.Notify("Clip mislukt", err, error: true)));
    }

    void OnCommand(int id)
    {
        switch (id)
        {
            case TrayWindow.CMD_CLIP: SaveClip(); break;
            case TrayWindow.CMD_OPEN:
                Directory.CreateDirectory(_settings.ClipsFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ClipsFolder}\"") { UseShellExecute = true });
                break;
            case TrayWindow.CMD_SETTINGS:
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_settingsPath}\"") { UseShellExecute = true });
                _tray.Notify("Instellingen", "Na opslaan Clipt opnieuw starten om ze toe te passen.");
                break;
            case TrayWindow.CMD_EXIT: _tray.Close(); break;
        }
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
        _tray.UnregisterHotkey();
        _video?.Stop();
        _audio?.Dispose();
        _ring?.Dispose();
        _video?.Dispose();
        _tray.Dispose();
        Log.Info("stopped");
    }
}
