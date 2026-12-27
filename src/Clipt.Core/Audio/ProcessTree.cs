using System.Runtime.InteropServices;
using System.Text;

namespace Clipt.Core.Audio;

public static class ProcessTree
{
    public readonly record struct Proc(uint Parent, string Name);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref uint size);

    /// <summary>pid → (parent, lower-case name without .exe).</summary>
    public static Dictionary<uint, Proc> Snapshot()
    {
        var all = new Dictionary<uint, Proc>();
        var h = CreateToolhelp32Snapshot(2, 0);
        var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        for (bool ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e))
            all[e.th32ProcessID] = new Proc(e.th32ParentProcessID, Channels.Key(e.szExeFile));
        CloseHandle(h);
        return all;
    }

    /// <summary>Full path of a process; works for elevated and protected games too. Null when Windows won't tell.</summary>
    public static string? PathOf(uint pid)
    {
        var h = OpenProcess(0x1000 /* query limited information */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint n = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>The process that stands for the app: sound of a web part (WebView2, Steam's pages) belongs to the program that shows it.</summary>
    public static uint AppOf(IReadOnlyDictionary<uint, Proc> tree, uint pid)
    {
        for (int depth = 0; depth < 8 && tree.TryGetValue(pid, out var p) && p.Name is "msedgewebview2" or "steamwebhelper" && tree.ContainsKey(p.Parent); depth++) pid = p.Parent;
        return pid;
    }

    public static bool HasAncestorIn(IReadOnlyDictionary<uint, Proc> tree, uint pid, IReadOnlySet<uint> set)
    {
        var seen = new HashSet<uint>();
        while (tree.TryGetValue(pid, out var p) && p.Parent != 0 && seen.Add(pid))
        {
            if (set.Contains(p.Parent)) return true;
            pid = p.Parent;
        }
        return false;
    }

    /// <summary>
    /// Which process trees to record into which channel. One capture always takes a whole tree, so a process is only used when nothing
    /// under it belongs to another channel (or must stay out); its children are then recorded on their own.
    /// </summary>
    public static Dictionary<uint, string> Plan(IReadOnlyDictionary<uint, Proc> tree, IEnumerable<uint> sessions, Func<string, string> channelOf, uint self)
    {
        string Of(uint pid) => pid == self ? Channels.Off : channelOf(tree[AppOf(tree, pid)].Name);
        var sounding = sessions.Where(tree.ContainsKey).ToHashSet();
        // Chat apps from the start, also before they made any sound: only the top process of each.
        foreach (var (pid, p) in tree)
            if (Channels.IsChatApp(p.Name) && !(tree.TryGetValue(p.Parent, out var up) && up.Name == p.Name)) sounding.Add(pid);

        // Per process that matters: every ancestor learns its channel.
        var below = new Dictionary<uint, HashSet<string>>();
        foreach (var (pid, p) in tree)
        {
            string? ch = pid == self || Channels.IsRouter(p.Name) ? Channels.Off : sounding.Contains(pid) ? Of(pid) : null;
            if (ch == null) continue;
            var seen = new HashSet<uint>();
            for (uint a = pid; seen.Add(a) && tree.TryGetValue(a, out var q) && q.Parent != 0; a = q.Parent)
            {
                if (!below.TryGetValue(q.Parent, out var set)) below[q.Parent] = set = new();
                set.Add(ch);
            }
        }
        var usable = sounding.Where(p => Of(p) is var c && c != Channels.Off && (!below.TryGetValue(p, out var set) || set.All(b => b == c))).ToHashSet();
        return usable.Where(p => !HasAncestorIn(tree, p, usable)).ToDictionary(p => p, Of);
    }
}
