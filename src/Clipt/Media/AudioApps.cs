using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Clipt.Core.Audio;

namespace Clipt.Media;

/// <summary>An app with a sound session right now. Playing = it makes sound at this moment.</summary>
public sealed record AudioApp(string Key, string Name, string? Path, bool Playing);

/// <summary>The apps for the Audio page, with their own name and icon.</summary>
public static class AudioApps
{
    static readonly Dictionary<string, string> Names = new(); // path → name
    static readonly Dictionary<string, BitmapSource?> Icons = new(); // path → icon (UI thread)

    /// <summary>All apps that Windows has a sound session for, by name, plus chat apps that are running. Takes a few ms: call it off the UI thread.</summary>
    public static List<AudioApp> Running()
    {
        var tree = ProcessTree.Snapshot();
        var apps = new Dictionary<string, AudioApp>();
        // Chat apps are recorded from their start on, so they are here before they make any sound.
        var silent = tree.Where(p => Channels.IsChatApp(p.Value.Name)).Select(p => (p.Key, false));
        foreach (var (session, playing) in Wasapi.RenderSessions().Select(s => (s.Key, s.Value)).Concat(silent))
        {
            uint pid = ProcessTree.AppOf(tree, session);
            if (!tree.TryGetValue(pid, out var p) || Channels.IsRouter(p.Name)) continue;
            if (apps.TryGetValue(p.Name, out var known)) { if (playing && !known.Playing) apps[p.Name] = known with { Playing = true }; continue; }
            string? path = ProcessTree.PathOf(pid);
            apps[p.Name] = new(p.Name, NameOf(p.Name, path), path, playing);
        }
        return apps.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>What the program calls itself, else the name of its exe.</summary>
    public static string NameOf(string key, string? path)
    {
        string plain = key.Length > 0 ? char.ToUpper(key[0]) + key[1..] : key;
        if (key == "whatsapp.root") return "WhatsApp"; // its exe has no proper name
        if (path == null) return plain;
        lock (Names)
        {
            if (Names.TryGetValue(path, out var known)) return known;
            string? name = null;
            try { name = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim(); } catch { }
            return Names[path] = string.IsNullOrEmpty(name) || name.Length > 40 ? plain : name;
        }
    }

    public static BitmapSource? Icon(string? path)
    {
        if (path == null) return null;
        if (Icons.TryGetValue(path, out var icon)) return icon;
        var info = new SHFILEINFO();
        if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x100 | 0x1 /* icon, small */) != IntPtr.Zero && info.hIcon != IntPtr.Zero)
        {
            try { icon = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); icon.Freeze(); } catch { }
            DestroyIcon(info.hIcon);
        }
        return Icons[path] = icon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
}
