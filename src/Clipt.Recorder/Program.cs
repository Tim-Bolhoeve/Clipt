using Clipt.Core;
using Clipt.Core.Audio;
// Clipt.Recorder — always-on tray process: keeps the last N seconds of screen + audio and saves a clip on Alt+Z.
// Args: [--settings <path>] [--test-clip <seconds>]
using System.Runtime.InteropServices;
using Clipt.Recorder;
using Velopack;

// Velopack install/update/uninstall hooks: must run first (these calls exit the process when it was started as a hook).
bool firstRun = false;
string? updatedTo = null;
VelopackApp.Build()
    .OnFirstRun(_ => firstRun = true)
    .OnRestarted(v => updatedTo = v.ToString())
    .OnBeforeUninstallFastCallback(_ => AppUpdate.SetAutostart(false))
    .Run();

string? settingsPath = null;
int testClip = 0;
bool autostart = args.Contains("--autostart"); // started by Windows at logon: stay quiet in the tray
for (int i = 0; i + 1 < args.Length; i++)
{
    if (args[i] == "--settings") settingsPath = Path.GetFullPath(args[i + 1]);
    else if (args[i] == "--test-clip") testClip = int.Parse(args[i + 1]);
}
settingsPath ??= Settings.DefaultPath;

SetProcessDpiAwarenessContext(-4); // per-monitor v2: real pixel coordinates for fullscreen detection

using var single = new Mutex(true, AppUpdate.RecorderMutexName + (Environment.GetEnvironmentVariable("CLIPT_BUFFER") != null ? ".dev" : ""), out bool first);
if (!first)
{
    // Already running (e.g. the desktop shortcut clicked again): open the window instead of doing nothing.
    if (testClip == 0) RecorderApp.StartUi(null, null);
    return 1;
}

Log.Init(Path.GetDirectoryName(settingsPath)!);
AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("unhandled", e.ExceptionObject as Exception);
var settings = Settings.LoadOrCreate(settingsPath);
Lang.Apply(settings.Language);
Log.Info($"settings: {settingsPath}");

using var app = new RecorderApp(settings, settingsPath) { TestClipAfterSeconds = testClip, FirstRun = firstRun, UpdatedTo = updatedTo, OpenWindow = !autostart && testClip == 0 };
return app.Run();

[DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint value);
