using System.Diagnostics;

namespace Clipt.Core;

/// <summary>Tiny file logger (%APPDATA%\Clipt\*.log), also echoed to the debugger/console.</summary>
public static class Log
{
    static StreamWriter? _w;
    static readonly object Lock = new();

    public static void Init(string folder, string fileName = "recorder.log")
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        try { if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.Delete(path); } catch { }
        _w = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        Info($"---- {System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name} {System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version} started, pid {Environment.ProcessId}");
    }

    public static void Info(string m) => Write("INFO ", m);
    public static void Warn(string m) => Write("WARN ", m);
    public static void Error(string m, Exception? e = null) => Write("ERROR", e == null ? m : $"{m}: {e}");

    static void Write(string level, string m)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} [{Thread.CurrentThread.Name ?? Environment.CurrentManagedThreadId.ToString()}] {m}";
        lock (Lock) _w?.WriteLine(line);
        Debug.WriteLine(line);
        Console.WriteLine(line);
    }
}

/// <summary>Shared recording clock in seconds; all audio and video timestamps are on this timeline.</summary>
public static class Clock
{
    static readonly long Start = Stopwatch.GetTimestamp();
    public static double Now => (Stopwatch.GetTimestamp() - Start) / (double)Stopwatch.Frequency;
    /// <summary>Converts a WASAPI QPC position (100 ns units) to clock seconds.</summary>
    public static double FromQpc100ns(ulong qpc) => qpc * 1e-7 - Start / (double)Stopwatch.Frequency;
}
