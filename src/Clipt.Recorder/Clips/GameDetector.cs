using Clipt.Core;
using Clipt.Core.Audio;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Clipt.Recorder.Clips;

/// <summary>
/// Folder name for a clip: the fullscreen app in the foreground (usually a game), otherwise "Desktop" ("Bureaublad" in Dutch).
/// Name preference: window title → product name → process name.
/// </summary>
public static class GameDetector
{
    public static string Desktop => T("Desktop", "Bureaublad");

    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "shellexperiencehost", "searchhost", "searchapp", "startmenuexperiencehost", "lockapp",
        "applicationframehost", "textinputhost", "dotnet", "clipt", "clipt.recorder",
    };

    /// <summary>Apps whose window title is a page/file name, not a game: folder = the app's name.</summary>
    static readonly Dictionary<string, string> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["firefox"] = "Firefox", ["chrome"] = "Chrome", ["msedge"] = "Edge", ["opera"] = "Opera", ["opera_gx"] = "Opera GX",
        ["brave"] = "Brave", ["vivaldi"] = "Vivaldi", ["vlc"] = "VLC", ["mpc-hc64"] = "MPC-HC", ["spotify"] = "Spotify", ["discord"] = "Discord",
    };

    public static string CurrentName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || !IsFullscreen(hwnd)) return Desktop;
            GetWindowThreadProcessId(hwnd, out uint pid);
            using var proc = Process.GetProcessById((int)pid);
            if (NotGames.Contains(proc.ProcessName)) return Desktop;
            if (Apps.TryGetValue(proc.ProcessName, out var app)) return app;

            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            string? product = null;
            try { product = proc.MainModule?.FileVersionInfo.ProductName; } catch { }
            foreach (var candidate in new[] { title.ToString(), product, proc.ProcessName })
            {
                var clean = Clean(candidate);
                if (clean.Length >= 2) return clean;
            }
        }
        catch (Exception e) { Log.Warn($"game detect: {e.Message}"); }
        return Desktop;
    }

    static bool IsFullscreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        var mon = MonitorFromWindow(hwnd, 2);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return false;
        return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
    }

    /// <summary>Safe folder/file name, max 60 chars.</summary>
    public static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in s.Trim()) sb.Append(invalid.Contains(c) || char.IsControl(c) ? ' ' : c);
        var r = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
        return r.Length > 60 ? r[..60].TrimEnd('.', ' ') : r;
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
}
