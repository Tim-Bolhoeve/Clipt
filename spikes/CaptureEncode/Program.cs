// Spike 0.1: DXGI Desktop Duplication -> D3D11 VideoProcessor (scale + BGRA->NV12) -> NVENC (D3D11 frames) -> TS ring segments.
// Usage: dotnet exec CaptureEncode.dll [--delay 0] [--seconds 20] [--back 10] [--fps 60] [--height 1080] [--mbps 20] [--encoder h264_nvenc] [--out dir]
using System.Diagnostics;
using System.Runtime.InteropServices;
using Spike;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

Mem.Show("start (.NET only)");
var opt = Args.Parse(args);
int seconds = opt.Int("seconds", 20), back = opt.Int("back", 10), fps = opt.Int("fps", 60), outH = opt.Int("height", 1080), mbps = opt.Int("mbps", 20);
string encoderName = opt.Str("encoder", "h264_nvenc");
int delay = opt.Int("delay", 0);
string outDir = Path.GetFullPath(opt.Str("out", Path.Combine(AppContext.BaseDirectory, "out")));
int outW = (outH * 16 / 9 + 1) & ~1;

FFmpeg.AutoGen.ffmpeg.RootPath = FfmpegLocator.Find();
Mem.Show("ffmpeg avutil loaded");
Console.WriteLine($"FFmpeg: {FFmpeg.AutoGen.ffmpeg.RootPath}  ({FFmpeg.AutoGen.ffmpeg.av_version_info()})");

// --- Find primary output (desktop origin 0,0) and its adapter ---
using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
IDXGIAdapter1? adapter = null; IDXGIOutput? output = null;
for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success; a++)
{
    for (uint o = 0; ad.EnumOutputs(o, out var op).Success; o++)
    {
        var d = op.Description;
        Console.WriteLine($"  adapter {a} '{ad.Description1.Description}' output {o} {d.DeviceName} {d.DesktopCoordinates}");
        if (output == null && d.DesktopCoordinates.Left == 0 && d.DesktopCoordinates.Top == 0) { adapter = ad; output = op; }
    }
}
if (output == null || adapter == null) throw new Exception("primary output not found");
var desk = output.Description.DesktopCoordinates;
int srcW = desk.Right - desk.Left, srcH = desk.Bottom - desk.Top;
Console.WriteLine($"Capturing {output.Description.DeviceName} {srcW}x{srcH} -> {outW}x{outH}@{fps} {mbps} Mbps via {encoderName}");

D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
    new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out ID3D11Device? device).CheckError();
using var mt = device!.QueryInterface<ID3D11Multithread>();
mt.SetMultithreadProtected(true);
var ctx = device.ImmediateContext;
Mem.Show("d3d11 device");

using var output1 = output.QueryInterface<IDXGIOutput1>();
IDXGIOutputDuplication dup = output1.DuplicateOutput(device);
Mem.Show("duplication");
Console.WriteLine($"Duplication format: {dup.Description.ModeDescription.Format}, rotation {dup.Description.Rotation}");

// Latest desktop image (kept so we can repeat it when the screen doesn't change).
using var desktopTex = device.CreateTexture2D(new Texture2DDescription
{
    Width = (uint)srcW, Height = (uint)srcH, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
});

// --- Video processor: scale/letterbox + colour convert on the GPU ---
using var vdev = device.QueryInterface<ID3D11VideoDevice>();
using var vctx = ctx.QueryInterface<ID3D11VideoContext1>();
var content = new VideoProcessorContentDescription
{
    InputFrameFormat = VideoFrameFormat.Progressive,
    InputFrameRate = new Rational((uint)fps, 1), InputWidth = (uint)srcW, InputHeight = (uint)srcH,
    OutputFrameRate = new Rational((uint)fps, 1), OutputWidth = (uint)outW, OutputHeight = (uint)outH,
    Usage = VideoUsage.PlaybackNormal,
};
using var vpEnum = vdev.CreateVideoProcessorEnumerator(content);
using var vp = vdev.CreateVideoProcessor(vpEnum, 0);
using var inView = vdev.CreateVideoProcessorInputView(desktopTex, vpEnum,
    new VideoProcessorInputViewDescription { FourCC = 0, ViewDimension = VideoProcessorInputViewDimension.Texture2D });
float scale = Math.Min((float)outW / srcW, (float)outH / srcH);
int dw = (int)(srcW * scale) & ~1, dh = (int)(srcH * scale) & ~1;
var dst = new Vortice.RawRect((outW - dw) / 2, (outH - dh) / 2, (outW - dw) / 2 + dw, (outH - dh) / 2 + dh);
vctx.VideoProcessorSetStreamFrameFormat(vp, 0, VideoFrameFormat.Progressive);
vctx.VideoProcessorSetStreamAutoProcessingMode(vp, 0, false);
vctx.VideoProcessorSetStreamColorSpace1(vp, 0, ColorSpaceType.RgbFullG22NoneP709);
vctx.VideoProcessorSetOutputColorSpace1(vp, ColorSpaceType.YcbcrStudioG22LeftP709);
vctx.VideoProcessorSetStreamDestRect(vp, 0, true, dst);
vctx.VideoProcessorSetOutputTargetRect(vp, true, new Vortice.RawRect(0, 0, outW, outH));

var ring = new SegmentRing(Path.Combine(outDir, "buffer"), 2.0, back / 2 + 2);
using var enc = new HwEncoder(device.NativePointer, outW, outH, fps, mbps * 1_000_000L, encoderName, ring, opt.Str("nv", "surfaces=4:bf=0"));
Mem.Show("encoder opened");
var outViews = new Dictionary<(IntPtr, int), (ID3D11Texture2D tex, ID3D11VideoProcessorOutputView view)>();

if (delay > 0) { Console.WriteLine($"Starting in {delay} s - switch to your game now..."); Thread.Sleep(delay * 1000); Console.Beep(880, 150); }
// --- Main loop: fixed-rate clock, desktop frames are picked up whenever they arrive ---
WinMm.timeBeginPeriod(1);
var proc = Process.GetCurrentProcess();
var cpu0 = proc.TotalProcessorTime;
var sw = Stopwatch.StartNew();
double period = 1000.0 / fps;
long frame = 0, encoded = 0, newDesktopFrames = 0, late = 0, accessLost = 0;
double workMsTotal = 0, workMsMax = 0;
while (sw.Elapsed.TotalSeconds < seconds)
{
    double due = (frame + 1) * period;
    while (true)
    {
        double remain = due - sw.Elapsed.TotalMilliseconds;
        if (remain <= 0) break;
        var r = dup.AcquireNextFrame((uint)Math.Max(0, (int)remain), out var info, out var res);
        if (r.Success)
        {
            if (info.LastPresentTime != 0)
            {
                using var t = res!.QueryInterface<ID3D11Texture2D>();
                ctx.CopyResource(desktopTex, t);
                newDesktopFrames++;
            }
            res!.Dispose();
            dup.ReleaseFrame();
        }
        else if (r.Code == Vortice.DXGI.ResultCode.AccessLost.Code)
        {
            accessLost++;
            dup.Dispose();
            Thread.Sleep(50);
            dup = output1.DuplicateOutput(device);
        }
        else if (r.Code != Vortice.DXGI.ResultCode.WaitTimeout.Code) r.CheckError();
    }

    var w0 = sw.Elapsed.TotalMilliseconds;
    var (texPtr, idx) = enc.BeginFrame();
    if (!outViews.TryGetValue((texPtr, idx), out var ov))
    {
        var tex = new ID3D11Texture2D(texPtr); tex.AddRef();
        var view = vdev.CreateVideoProcessorOutputView(tex, vpEnum, new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2DArray,
            Texture2DArray = new Texture2DArrayVideoProcessorOutputView { MipSlice = 0, FirstArraySlice = (uint)idx, ArraySize = 1 },
        });
        ov = (tex, view);
        outViews[(texPtr, idx)] = ov;
    }
    var stream = new VideoProcessorStream { Enable = true, InputSurface = inView };
    vctx.VideoProcessorBlt(vp, ov.view, 0, 1, new[] { stream }).CheckError();
    enc.SubmitFrame(frame);
    encoded++;
    var work = sw.Elapsed.TotalMilliseconds - w0;
    workMsTotal += work; workMsMax = Math.Max(workMsMax, work);

    frame++;
    if (encoded == 120) Mem.Show("after 2 s running");
    // Fell more than a frame behind: jump the clock ahead (timeline stays constant-rate).
    long shouldBe = (long)(sw.Elapsed.TotalMilliseconds / period);
    if (shouldBe > frame + 1) { late += shouldBe - frame; frame = shouldBe; }
}
enc.Flush();
var wall = sw.Elapsed;
var cpu = proc.TotalProcessorTime - cpu0;
proc.Refresh();
WinMm.timeEndPeriod(1);

Console.WriteLine();
Console.WriteLine($"Frames encoded      : {encoded} in {wall.TotalSeconds:F1} s (target {seconds * fps}), skipped-late {late}");
Console.WriteLine($"New desktop frames  : {newDesktopFrames}   access-lost events: {accessLost}");
Console.WriteLine($"Per-frame work      : avg {workMsTotal / Math.Max(1, encoded):F2} ms, max {workMsMax:F2} ms");
Console.WriteLine($"CPU                 : {cpu.TotalMilliseconds / wall.TotalMilliseconds / Environment.ProcessorCount * 100:F2} % of machine ({cpu.TotalSeconds:F1} s CPU)");
Mem.Show("end");
Console.WriteLine($"RAM                 : working set {proc.WorkingSet64 / 1048576} MB, private {proc.PrivateMemorySize64 / 1048576} MB, GC heap {GC.GetTotalMemory(false) / 1048576.0:F1} MB");
Console.WriteLine($"Video data          : {enc.PacketBytes / 1048576.0:F1} MB -> {enc.PacketBytes * 8 / wall.TotalSeconds / 1e6:F1} Mbps avg");
Console.WriteLine($"Ring                : {ring.Finished.Count} segments kept, {ring.Deleted} deleted");

// --- "Clip": stream-copy the kept segments into one MP4 and time it ---
var list = Path.Combine(outDir, "concat.txt");
File.WriteAllLines(list, ring.Finished.Select(f => $"file '{f.Replace('\\', '/')}'"));
var clip = Path.Combine(outDir, "clip.mp4");
var csw = Stopwatch.StartNew();
var p = Process.Start(new ProcessStartInfo(Path.Combine(FFmpeg.AutoGen.ffmpeg.RootPath, "ffmpeg.exe"),
    $"-hide_banner -loglevel error -y -f concat -safe 0 -i \"{list}\" -c copy -movflags +faststart \"{clip}\"") { UseShellExecute = false })!;
p.WaitForExit();
Console.WriteLine($"Clip remux          : {csw.ElapsedMilliseconds} ms (incl. ffmpeg.exe start) -> {clip} ({new FileInfo(clip).Length / 1048576.0:F1} MB), exit {p.ExitCode}");

foreach (var (t, v) in outViews.Values) { v.Dispose(); t.Dispose(); }
dup.Dispose();

static class Mem
{
    public static void Show(string label)
    {
        var p = Process.GetCurrentProcess();
        var c = new PMC2 { cb = (uint)Marshal.SizeOf<PMC2>() };
        GetProcessMemoryInfo(p.Handle, ref c, c.cb);
        Console.WriteLine($"[mem] {label,-22} ws {p.WorkingSet64 / 1048576,4} MB  taskmgr(private ws) {(long)c.PrivateWorkingSetSize / 1048576,4} MB  commit {p.PrivateMemorySize64 / 1048576,4} MB");
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PMC2
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }
    [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr h, ref PMC2 c, uint cb);
}

static class WinMm
{
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint p);
}

static class FfmpegLocator
{
    public static string Find()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            if (dir.Length > 0 && Directory.Exists(dir) && Directory.GetFiles(dir, "avcodec-*.dll").Length > 0) return dir;
        throw new Exception("FFmpeg shared DLLs (avcodec-*.dll) not found on PATH");
    }
}

sealed class Args
{
    private readonly Dictionary<string, string> _m = new();
    public static Args Parse(string[] a)
    {
        var r = new Args();
        for (int i = 0; i + 1 < a.Length; i += 2) r._m[a[i].TrimStart('-')] = a[i + 1];
        return r;
    }
    public int Int(string k, int d) => _m.TryGetValue(k, out var v) ? int.Parse(v) : d;
    public string Str(string k, string d) => _m.TryGetValue(k, out var v) ? v : d;
}
