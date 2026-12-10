// Spike 0.3: can we register Alt+Z globally, and does it fire? Also reports whether the NVIDIA overlay is running.
// Usage: dotnet exec HotkeyCheck.dll [--wait 15]   (press Alt+Z during the wait; 0 = only test registration)
using System.Diagnostics;
using System.Runtime.InteropServices;

int wait = args.Length >= 2 && args[0] == "--wait" ? int.Parse(args[1]) : 0;
const uint MOD_ALT = 0x1, MOD_NOREPEAT = 0x4000, VK_Z = 0x5A, WM_HOTKEY = 0x312;

var nv = Process.GetProcesses().Where(p => p.ProcessName.Contains("NVIDIA Overlay", StringComparison.OrdinalIgnoreCase)
                                        || p.ProcessName.Contains("NVIDIA Share", StringComparison.OrdinalIgnoreCase)
                                        || p.ProcessName.Equals("NVIDIA App", StringComparison.OrdinalIgnoreCase))
                               .Select(p => p.ProcessName).Distinct().ToList();
Console.WriteLine($"NVIDIA overlay processes: {(nv.Count == 0 ? "none" : string.Join(", ", nv))}");

bool ok = Native.RegisterHotKey(IntPtr.Zero, 1, MOD_ALT | MOD_NOREPEAT, VK_Z);
int err = Marshal.GetLastWin32Error();
Console.WriteLine(ok ? "RegisterHotKey(Alt+Z): OK" : $"RegisterHotKey(Alt+Z): FAILED, error {err}{(err == 1409 ? " (already registered by another program)" : "")}");
if (!ok || wait <= 0) return;

Console.WriteLine($"Press Alt+Z within {wait} s (also try it inside a game)...");
var sw = Stopwatch.StartNew();
int hits = 0;
Native.SetTimer(IntPtr.Zero, 0, 200, IntPtr.Zero);
while (sw.Elapsed.TotalSeconds < wait && Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
{
    if (msg.message == WM_HOTKEY) Console.WriteLine($"  Alt+Z received #{++hits} at {sw.Elapsed.TotalSeconds:F1} s");
}
Native.UnregisterHotKey(IntPtr.Zero, 1);
Console.WriteLine($"Done, {hits} hotkey event(s).");

static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] public static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint ms, IntPtr fn);
}
