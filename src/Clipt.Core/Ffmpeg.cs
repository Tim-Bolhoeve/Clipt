using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace Clipt.Core;

public static unsafe class Ffmpeg
{
    public static string Folder { get; private set; } = "";
    public static string Exe => Path.Combine(Folder, "ffmpeg.exe");

    /// <summary>Uses .\ffmpeg next to the app (shipped builds), otherwise the first PATH folder that has avcodec-*.dll (dev).</summary>
    public static void Init()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        string? dir = HasDlls(local) ? local : null;
        dir ??= (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').FirstOrDefault(d => d.Length > 0 && HasDlls(d));
        if (dir == null) throw new InvalidOperationException(T("FFmpeg (avcodec-*.dll) not found", "FFmpeg (avcodec-*.dll) niet gevonden"));
        Folder = dir;
        RootPath = dir;
        av_log_set_level(AV_LOG_ERROR);
        Log.Info($"FFmpeg {av_version_info()} from {dir}");
    }

    static bool HasDlls(string d) => Directory.Exists(d) && Directory.GetFiles(d, "avcodec-*.dll").Length > 0;

    public static void Check(int r, string what)
    {
        if (r >= 0) return;
        throw new InvalidOperationException($"{what}: {Error(r)} ({r})");
    }

    public static string Error(int r)
    {
        var buf = stackalloc byte[256];
        av_strerror(r, buf, 256);
        return Marshal.PtrToStringAnsi((IntPtr)buf) ?? r.ToString();
    }
}
