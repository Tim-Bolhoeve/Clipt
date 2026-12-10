using Clipt.Core;
using Clipt.Core.Audio;
// Clipt.Recorder — always-on tray process: keeps the last N seconds of screen + audio and saves a clip on Alt+Z.
// Args: [--settings <path>] [--test-clip <seconds>]
using System.Runtime.InteropServices;
using Clipt.Recorder;

string? settingsPath = null;
int testClip = 0;
for (int i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--settings") settingsPath = Path.GetFullPath(args[i + 1]);
    else if (args[i] == "--test-clip") testClip = int.Parse(args[i + 1]);
}
settingsPath ??= Settings.DefaultPath;

SetProcessDpiAwarenessContext(-4); // per-monitor v2: real pixel coordinates for fullscreen detection

using var single = new Mutex(true, @"Local\Clipt.Recorder", out bool first);
if (!first) return 1; // already running

Log.Init(Path.GetDirectoryName(settingsPath)!);
AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("unhandled", e.ExceptionObject as Exception);
var settings = Settings.LoadOrCreate(settingsPath);
Log.Info($"settings: {settingsPath}");

using var app = new RecorderApp(settings, settingsPath) { TestClipAfterSeconds = testClip };
return app.Run();

[DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint value);
