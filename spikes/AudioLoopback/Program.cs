// Spike 0.2: WASAPI process loopback (Discord apart / desktop zonder Discord) + mic.
// Usage: dotnet exec AudioLoopback.dll [--seconds 8] [--tone 1] [--out dir]
//   --tone 1 : plays a quiet 440 Hz tone from a helper process and checks include/exclude actually isolate it.
using System.Diagnostics;
using System.Runtime.InteropServices;
using Spike;

var a = args.Select((v, i) => (v, i)).Where(t => t.v.StartsWith("--")).ToDictionary(t => t.v[2..], t => args.ElementAtOrDefault(t.i + 1) ?? "");
int seconds = a.TryGetValue("seconds", out var s) ? int.Parse(s) : 8;
bool tone = a.TryGetValue("tone", out var t) && t == "1";
string outDir = Path.GetFullPath(a.TryGetValue("out", out var o) ? o : "out");
Directory.CreateDirectory(outDir);

Console.WriteLine($"Windows {Environment.OSVersion.Version}");
if (a.ContainsKey("sessions")) { Sessions.Print(); return; }
var discordRoots = ProcessTree.Roots("Discord.exe");
Console.WriteLine($"Discord root process(es): {(discordRoots.Count == 0 ? "none running" : string.Join(", ", discordRoots))}");

Process? tonePlayer = null;
if (tone)
{
    string wav = Path.Combine(outDir, "tone440.wav");
    ToneFile.Write(wav, 440, 0.05, 1.0);
    tonePlayer = Process.Start(new ProcessStartInfo("powershell.exe",
        $"-NoProfile -Command \"$p = New-Object Media.SoundPlayer '{wav}'; $p.PlayLooping(); Start-Sleep {seconds + 3}\"")
    { UseShellExecute = false, CreateNoWindow = true })!;
    Thread.Sleep(1500);
    Console.WriteLine($"Tone helper pid {tonePlayer.Id} playing 440 Hz at -26 dBFS");
}

var caps = new List<Capture>();
void Try(string name, Func<(IAudioClient client, bool loopback)> make)
{
    try { var (c, lb) = make(); caps.Add(new Capture(name, c, lb, Path.Combine(outDir, name + ".wav"))); }
    catch (Exception e) { Console.WriteLine($"  [{name}] FAILED: {e.Message} (0x{Marshal.GetHRForException(e):X8})"); }
}

Try("all-endpoint-loopback", () => (Wasapi.ActivateDefaultEndpoint(0), true));
if (discordRoots.Count > 0)
{
    Try("desktop-excl-discord", () => (Wasapi.ActivateProcessLoopback(discordRoots[0], include: false), true));
    Try("discord-only", () => (Wasapi.ActivateProcessLoopback(discordRoots[0], include: true), true));
}
if (tonePlayer != null)
{
    Try("tone-only", () => (Wasapi.ActivateProcessLoopback((uint)tonePlayer.Id, include: true), true));
    Try("excl-tone", () => (Wasapi.ActivateProcessLoopback((uint)tonePlayer.Id, include: false), true));
}
Try("mic-default", () => (Wasapi.ActivateDefaultEndpoint(1), false));

foreach (var c in caps) c.Start();
Console.WriteLine($"Capturing {caps.Count} streams for {seconds} s ...");
Thread.Sleep(seconds * 1000);
var p = Process.GetCurrentProcess();
foreach (var c in caps) c.Dispose();
tonePlayer?.Kill();

Console.WriteLine();
Console.WriteLine($"{"stream",-24}{"coverage",9}{"packets",9}{"silent",8}{"discont",8}{"peak dB",9}{"rms dB",8}{"440Hz dB",10}  error");
foreach (var c in caps)
{
    double secs = (DateTime.UtcNow - c.Started).TotalSeconds;
    double cov = c.Frames / (double)(seconds * Capture.Rate) * 100;
    double rms = c.Frames > 0 ? 10 * Math.Log10(c.SumSq / c.Frames + 1e-12) : double.NaN;
    Console.WriteLine($"{c.Name,-24}{cov,8:F1}%{c.Packets,9}{c.SilentPackets,8}{c.Discontinuities,8}{20 * Math.Log10(c.Peak + 1e-12),9:F1}{rms,8:F1}{c.ToneDb,10:F1}  {c.Error}");
}
Console.WriteLine($"RAM: working set {p.WorkingSet64 / 1048576} MB");

static class ProcessTree
{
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

    /// <summary>PIDs of processes named exe whose parent is not also named exe (the root of each tree).</summary>
    public static List<uint> Roots(string exe)
    {
        var all = new Dictionary<uint, (uint parent, string name)>();
        var h = CreateToolhelp32Snapshot(2, 0);
        var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        for (bool ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e)) all[e.th32ProcessID] = (e.th32ParentProcessID, e.szExeFile);
        CloseHandle(h);
        return all.Where(kv => kv.Value.name.Equals(exe, StringComparison.OrdinalIgnoreCase) &&
                               !(all.TryGetValue(kv.Value.parent, out var par) && par.name.Equals(exe, StringComparison.OrdinalIgnoreCase)))
                  .Select(kv => kv.Key).ToList();
    }
}

static class ToneFile
{
    public static void Write(string path, double freq, double amp, double seconds)
    {
        int rate = 48000, n = (int)(rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVE"u8); w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++) w.Write((short)(Math.Sin(2 * Math.PI * freq * i / rate) * amp * short.MaxValue));
    }
}
