using Clipt.Core;
using Clipt.Core.Audio;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Clipt.Recorder.Win32;

/// <summary>
/// Hidden Win32 window that owns the tray icon, the global hotkey and the message loop.
/// No WPF/WinForms is loaded in the recorder to keep it small.
/// </summary>
public sealed class TrayWindow : IDisposable
{
    const int WM_APP = 0x8000, WM_TRAY = WM_APP + 1, WM_INVOKE = WM_APP + 2;
    const int WM_HOTKEY = 0x0312, WM_COMMAND = 0x0111, WM_DESTROY = 0x0002, WM_CLOSE = 0x0010;
    const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_LBUTTONDBLCLK = 0x0203;
    const int HOTKEY_CLIP = 1;
    public const int CMD_CLIP = 100, CMD_OPEN = 101, CMD_SETTINGS = 102, CMD_FOLDER = 103, CMD_EXIT = 199;

    readonly WndProc _proc;
    readonly IntPtr _hwnd;
    readonly uint _taskbarCreated;
    readonly ConcurrentQueue<Action> _invokes = new();
    NOTIFYICONDATAW _nid;
    IntPtr _icon;
    string _tip;

    public event Action? HotkeyPressed;
    public event Action<int>? Command;
    public event Action? BalloonClicked;

    public TrayWindow(string tooltip)
    {
        _tip = tooltip;
        _proc = Proc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null), lpszClassName = "CliptRecorderWindow",
        };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx(0, wc.lpszClassName, "Clipt", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _icon = Icons.Load();
        AddIcon();
    }

    void AddIcon()
    {
        _nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = _hwnd, uID = 1,
            uFlags = 0x1 | 0x2 | 0x4 | 0x80, // MESSAGE | ICON | TIP | SHOWTIP
            uCallbackMessage = WM_TRAY, hIcon = _icon, szTip = _tip, uVersion = 4,
        };
        Shell_NotifyIcon(0 /*ADD*/, ref _nid);
        Shell_NotifyIcon(4 /*SETVERSION*/, ref _nid);
    }

    public void SetTooltip(string tip)
    {
        _tip = tip;
        _nid.szTip = tip;
        _nid.uFlags = 0x4;
        Shell_NotifyIcon(1 /*MODIFY*/, ref _nid);
    }

    /// <summary>Balloon/toast from the tray icon (Windows hides it during fullscreen games; the sound still plays).</summary>
    public void Notify(string title, string text, bool error = false)
    {
        _nid.uFlags = 0x10; // INFO
        _nid.szInfoTitle = title.Length > 63 ? title[..63] : title;
        _nid.szInfo = text.Length > 255 ? text[..255] : text;
        _nid.dwInfoFlags = (error ? 0x3u : 0x1u) | 0x10; // ERROR/INFO | NOSOUND
        Shell_NotifyIcon(1, ref _nid);
    }

    public bool RegisterHotkey(HotkeyDef def) => RegisterHotKey(_hwnd, HOTKEY_CLIP, def.Modifiers | 0x4000 /*NOREPEAT*/, def.Key);
    public void UnregisterHotkey() => UnregisterHotKey(_hwnd, HOTKEY_CLIP);

    /// <summary>Runs an action on the UI thread (thread-safe).</summary>
    public void Invoke(Action a)
    {
        _invokes.Enqueue(a);
        PostMessage(_hwnd, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
    }

    public void Close() => PostMessage(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    public void Run()
    {
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    IntPtr Proc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            switch (msg)
            {
                case WM_HOTKEY when (int)w == HOTKEY_CLIP:
                    HotkeyPressed?.Invoke();
                    return IntPtr.Zero;
                case WM_INVOKE:
                    while (_invokes.TryDequeue(out var a)) a();
                    return IntPtr.Zero;
                case WM_TRAY:
                    int ev = (int)((long)l & 0xFFFF);
                    if (ev == WM_RBUTTONUP || ev == 0x007B /*CONTEXTMENU*/) ShowMenu();
                    else if (ev == WM_LBUTTONDBLCLK || ev == 0x0400 /*NIN_SELECT*/) Command?.Invoke(CMD_OPEN);
                    else if (ev == 0x0405 /*NIN_BALLOONUSERCLICK*/) BalloonClicked?.Invoke();
                    return IntPtr.Zero;
                case WM_COMMAND:
                    Command?.Invoke((int)((long)w & 0xFFFF));
                    return IntPtr.Zero;
                case WM_CLOSE:
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                case WM_DESTROY:
                    Shell_NotifyIcon(2 /*DELETE*/, ref _nid);
                    PostQuitMessage(0);
                    return IntPtr.Zero;
            }
            if (msg == _taskbarCreated) AddIcon(); // Explorer restarted
        }
        catch (Exception e) { Log.Error("window proc", e); }
        return DefWindowProc(hwnd, msg, w, l);
    }

    public string HotkeyLabel { get; set; } = "";

    void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, 0, CMD_OPEN, T("Open Clipt", "Clipt openen"));
        AppendMenu(menu, 0, CMD_CLIP, T("Save clip", "Clip opslaan") + $"\t{HotkeyLabel}");
        AppendMenu(menu, 0, CMD_FOLDER, T("Open clip folder", "Clipmap openen"));
        AppendMenu(menu, 0, CMD_SETTINGS, T("Settings", "Instellingen"));
        AppendMenu(menu, 0x800 /*SEPARATOR*/, 0, null);
        AppendMenu(menu, 0, CMD_EXIT, T("Exit", "Afsluiten"));
        GetCursorPos(out var pt);
        SetForegroundWindow(_hwnd);
        TrackPopupMenu(menu, 0x0002 /*RIGHTBUTTON*/ | 0x0020 /*BOTTOMALIGN*/, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
    }

    public void Dispose()
    {
        Shell_NotifyIcon(2, ref _nid);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
    }

    // ---- interop ----
    delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEXW
    {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string s);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr m, uint flags, int id, string? text);
    [DllImport("user32.dll")] static extern bool TrackPopupMenu(IntPtr m, uint flags, int x, int y, int r, IntPtr h, IntPtr rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATAW d);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
}

/// <summary>"Alt+Z", "Ctrl+Shift+F9", ... → RegisterHotKey modifiers + virtual key.</summary>
public readonly record struct HotkeyDef(uint Modifiers, uint Key, string Text)
{
    public static HotkeyDef? Parse(string s)
    {
        uint mods = 0, key = 0;
        foreach (var raw in s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = raw.ToUpperInvariant();
            switch (p)
            {
                case "ALT": mods |= 0x1; break;
                case "CTRL" or "CONTROL": mods |= 0x2; break;
                case "SHIFT": mods |= 0x4; break;
                case "WIN": mods |= 0x8; break;
                default:
                    if (p.Length == 1 && (char.IsAsciiLetterUpper(p[0]) || char.IsAsciiDigit(p[0]))) key = p[0];
                    else if (p[0] == 'F' && int.TryParse(p[1..], out int f) && f is >= 1 and <= 24) key = (uint)(0x70 + f - 1);
                    else return null;
                    break;
            }
        }
        return key == 0 ? null : new HotkeyDef(mods, key, s);
    }
}

/// <summary>Tray icon: clipt.ico (assets/brand), with a generated Flare dot as fallback.</summary>
static class Icons
{
    /// <summary>The app icon (clipt.ico next to the program) at tray size; the generated dot if that file is missing.</summary>
    public static IntPtr Load()
    {
        string file = Path.Combine(AppContext.BaseDirectory, "clipt.ico");
        if (File.Exists(file))
        {
            int size = GetSystemMetrics(49 /*SM_CXSMICON*/);
            var h = LoadImage(IntPtr.Zero, file, 1 /*IMAGE_ICON*/, size, size, 0x10 /*LR_LOADFROMFILE*/);
            if (h != IntPtr.Zero) return h;
        }
        return Create();
    }

    public static IntPtr Create()
    {
        const int S = 32;
        var argb = new int[S * S];
        for (int y = 0; y < S; y++)
        for (int x = 0; x < S; x++)
        {
            double dx = x - 15.5, dy = y - 15.5, d = Math.Sqrt(dx * dx + dy * dy);
            double a = Math.Clamp(13.5 - d, 0, 1);           // filled circle, anti-aliased edge
            double ring = Math.Clamp(1 - Math.Abs(d - 13.5) * 1.2, 0, 1);
            int r = (int)(255 * a + 40 * ring), g = (int)(79 * a + 40 * ring), b = (int)(123 * a + 40 * ring); // Flare #FF4F7B
            int alpha = (int)(255 * Math.Max(a, ring));
            argb[y * S + x] = (alpha << 24) | (Math.Min(r, 255) << 16) | (Math.Min(g, 255) << 8) | Math.Min(b, 255);
        }
        var color = CreateBitmap(S, S, 1, 32, argb);
        var mask = CreateBitmap(S, S, 1, 1, new byte[S * S / 8]);
        var info = new ICONINFO { fIcon = true, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(ref info);
        DeleteObject(color); DeleteObject(mask);
        return icon;
    }

    [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, int[] bits);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, byte[] bits);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref ICONINFO i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
}

/// <summary>Short, soft two-tone chime (generated, ~0.25 s) played on clip save.</summary>
static class ClipSound
{
    static readonly byte[] Wav = Build();
    static GCHandle _pin = GCHandle.Alloc(Wav, GCHandleType.Pinned);

    public static void Play() => PlaySound(_pin.AddrOfPinnedObject(), IntPtr.Zero, 0x0004 /*MEMORY*/ | 0x0001 /*ASYNC*/ | 0x0002 /*NODEFAULT*/);

    static byte[] Build()
    {
        const int rate = 48000; int n = rate * 28 / 100;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVE"u8); w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double v = Note(t, 0, 880) + Note(t, 0.09, 1318.5); // A5 then E6, each with its own soft envelope
            v *= Math.Min(1, (0.28 - t) / 0.02) * 0.16;        // fade out the tail
            w.Write((short)(v * short.MaxValue));
        }
        return ms.ToArray();
    }

    static double Note(double t, double start, double freq)
    {
        double l = t - start;
        if (l < 0) return 0;
        return Math.Sin(2 * Math.PI * freq * l) * Math.Min(1, l / 0.008) * Math.Exp(-l * 14);
    }

    [DllImport("winmm.dll")] static extern bool PlaySound(IntPtr data, IntPtr mod, uint flags);
}
