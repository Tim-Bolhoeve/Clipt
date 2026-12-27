// Spike: which numbers can Clipt get without admin rights, without a driver and without touching the game?
// Args: [seconds]. Prints once per second: CPU, RAM, GPU (vendor neutral via D3DKMT, NVIDIA via NVML) and desktop updates per second.
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

// "fps" as argument: a tiny window that never takes the focus draws at known speeds; does the desktop duplication count the same?
bool fpsTest = args.Contains("fps");
int seconds = !fpsTest && args.Length > 0 ? int.Parse(args[0]) : 10;
using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
var dups = new List<(string Name, IDXGIOutputDuplication Dup, ID3D11Device Dev)>();
for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success; a++)
{
    var d = ad.Description1;
    Console.WriteLine($"adapter {a}: {d.Description} luid {d.Luid}");
    if (!ad.EnumOutputs(0, out var first).Success) continue;
    // one device per output: each thread flushes its own context
    D3D11.D3D11CreateDevice(ad, DriverType.Unknown, DeviceCreationFlags.BgraSupport, new[] { FeatureLevel.Level_11_0 }, out var dev).CheckError();
    using (var mt = dev!.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
    for (uint o = args.Contains("second") ? 1u : 0; dups.Count == 0 && ad.EnumOutputs(o, out var op).Success; o++) // one screen, like the recorder: two at once from one factory block each other
        try
        {
            var dup = op.QueryInterface<IDXGIOutput1>().DuplicateOutput(dev!);
            var r = dup.Description.ModeDescription.RefreshRate;
            Console.WriteLine($"  {op.Description.DeviceName} {r.Numerator / (double)r.Denominator:0.#} Hz");
            dups.Add((op.Description.DeviceName, dup, dev!));
        }
        catch (Exception e) { Console.WriteLine($"  {op.Description.DeviceName}: {e.Message}"); }
}
LUID luid;
factory.EnumAdapters1(0, out var gpu);
long raw = (long)gpu.Description1.Luid; luid = new LUID { Low = (uint)raw, High = (int)(raw >> 32) };

// NVML: part of the NVIDIA driver.
IntPtr nv = 0; bool nvml = false;
try { nvml = nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out nv) == 0; } catch (DllNotFoundException) { }
Console.WriteLine($"nvml: {nvml}");

int loops = 0, timeouts = 0;
var copies = new ID3D11Texture2D?[dups.Count];
var counts = new (int Acquired, long Accumulated, HashSet<long> Presents)[dups.Count];
for (int i = 0; i < dups.Count; i++) { counts[i] = (0, 0, new()); int k = i; new Thread(() => {
    while (true)
    {
        // Like the recorder at 60 fps: take a frame, then leave it for a while so frames pile up in AccumulatedFrames.
        var r = dups[k].Dup.AcquireNextFrame(100, out var info, out var res);
        if (!r.Success) { Interlocked.Increment(ref timeouts); if (r.Code != Vortice.DXGI.ResultCode.WaitTimeout.Code) { Console.WriteLine($"{dups[k].Name}: acquire 0x{r.Code:X8}"); Thread.Sleep(500); } continue; }
        lock (counts) { counts[k].Acquired++; counts[k].Accumulated += info.LastPresentTime != 0 ? info.AccumulatedFrames : 0; }
        if (info.LastPresentTime != 0 && res != null)
        {
            // Really use the frame, like the recorder does: untouched frames are not handed out again.
            using var t = res.QueryInterface<ID3D11Texture2D>();
            var d = t.Description; d.BindFlags = BindFlags.ShaderResource; d.MiscFlags = 0;
            copies[k] ??= dups[k].Dev.CreateTexture2D(d);
            lock (dups[k].Dev) { dups[k].Dev.ImmediateContext.CopyResource(copies[k]!, t); dups[k].Dev.ImmediateContext.Flush(); }
        }
        res?.Dispose(); dups[k].Dup.ReleaseFrame();
        if (k == 0) Thread.Sleep(12); Interlocked.Increment(ref loops);
    }
}) { IsBackground = true }.Start(); }

if (fpsTest) { var t = new Thread(() => { using var own = DXGI.CreateDXGIFactory1<IDXGIFactory1>(); FpsTest.Run(own, args.Contains("second") ? 1u : 0, () => { lock (counts) { long n = counts[0].Accumulated; int a = counts[0].Acquired; counts[0] = (0, 0, new()); return (n, a); } }); }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); return; }

GetSystemTimes(out long idle0, out long kernel0, out long user0);
for (int s = 0; s < seconds; s++)
{
    lock (counts) for (int i = 0; i < counts.Length; i++) counts[i] = (0, 0, new());
    Thread.Sleep(1000);
    long t0 = Stopwatch.GetTimestamp();
    GetSystemTimes(out long idle, out long kernel, out long user);
    double cpu = 100.0 * (1 - (idle - idle0) / (double)(kernel - kernel0 + user - user0));
    (idle0, kernel0, user0) = (idle, kernel, user);
    var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
    GlobalMemoryStatusEx(ref mem);
    string d3d = PerfData(luid);
    string nvs = "";
    if (nvml)
    {
        nvmlDeviceGetTemperature(nv, 0, out uint temp); nvmlDeviceGetUtilizationRates(nv, out var u); nvmlDeviceGetMemoryInfo(nv, out var m);
        nvs = $"nvml {u.gpu}% {temp}°C vram {m.used / 1073741824.0:0.0}/{m.total / 1073741824.0:0.0} GB";
    }
    double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    string upd; lock (counts) upd = string.Join(" ", counts.Select((c, i) => $"{dups[i].Name[^8..]}={c.Accumulated}({c.Acquired})"));
    Console.WriteLine($"cpu {cpu:0}% | ram {(mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0:0.0}/{mem.ullTotalPhys / 1073741824.0:0.0} GB {mem.dwMemoryLoad}% | d3dkmt {d3d} | {nvs} | updates/s {upd} | taken {loops} timeouts {timeouts} | read in {ms:0.00} ms");
}

static string PerfData(LUID luid)
{
    var open = new D3DKMT_OPENADAPTERFROMLUID { AdapterLuid = luid };
    int st = D3DKMTOpenAdapterFromLuid(ref open);
    if (st != 0) return $"open 0x{st:X8}";
    var p = new D3DKMT_ADAPTER_PERFDATA();
    int size = Marshal.SizeOf<D3DKMT_ADAPTER_PERFDATA>();
    IntPtr mem = Marshal.AllocHGlobal(size);
    Marshal.StructureToPtr(p, mem, false);
    var q = new D3DKMT_QUERYADAPTERINFO { hAdapter = open.hAdapter, Type = 62 /* KMTQAITYPE_ADAPTERPERFDATA */, pPrivateDriverData = mem, PrivateDriverDataSize = (uint)size };
    st = D3DKMTQueryAdapterInfo(ref q);
    p = Marshal.PtrToStructure<D3DKMT_ADAPTER_PERFDATA>(mem);
    Marshal.FreeHGlobal(mem);
    var c = new D3DKMT_CLOSEADAPTER { hAdapter = open.hAdapter };
    D3DKMTCloseAdapter(ref c);
    return st != 0 ? $"query 0x{st:X8}" : $"{p.Temperature / 10.0:0.0}°C power {p.Power / 10.0:0.#}% fan {p.FanRPM} rpm";
}

[DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
[DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
[DllImport("nvml.dll")] static extern int nvmlInit_v2();
[DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
[DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint t);
[DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvUtil u);
[DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo(IntPtr dev, out NvMem m);
[DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref D3DKMT_OPENADAPTERFROMLUID a);
[DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO a);
[DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER a);

static class FpsTest
{
    sealed class Box : System.Windows.Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override System.Windows.Forms.CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 /* no activate */ | 0x80 /* tool window */ | 0x8 /* topmost */; return p; } }
    }

    public static void Run(IDXGIFactory1 factory, uint output, Func<(long, int)> take)
    {
        factory.EnumAdapters1(0, out var ad); ad.EnumOutputs(output, out var op);
        var r = op.Description.DesktopCoordinates;
        var box = new Box { FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = new(r.Left + 8, r.Top + 8, 48, 48), ShowInTaskbar = false };
        box.Show(); Console.WriteLine("window");
        D3D11.D3D11CreateDevice(ad, DriverType.Unknown, DeviceCreationFlags.BgraSupport, new[] { FeatureLevel.Level_11_0 }, out ID3D11Device? dev, out ID3D11DeviceContext? ctx).CheckError();
        using var f2 = factory.QueryInterface<IDXGIFactory2>();
        using var sc = f2.CreateSwapChainForHwnd(dev!, box.Handle, new SwapChainDescription1 { Width = 48, Height = 48, Format = Format.B8G8R8A8_UNorm, BufferCount = 3, BufferUsage = Usage.RenderTargetOutput, SampleDescription = new(1, 0), SwapEffect = SwapEffect.FlipDiscard });
        Console.WriteLine("swap chain");
        timeBeginPeriod(1);
        int n = 0;
        foreach (int fps in new[] { 0, 30, 60, 97, 144, 200, 400 })
        {
            Thread.Sleep(150); take();
            var sw = Stopwatch.StartNew(); int drawn = 0;
            while (sw.Elapsed.TotalSeconds < 2)
            {
                System.Windows.Forms.Application.DoEvents();
                if (fps == 0) { Thread.Sleep(10); continue; }
                while (sw.Elapsed.TotalSeconds < drawn / (double)fps) Thread.SpinWait(50);
                using var bb = sc.GetBuffer<ID3D11Texture2D>(0); using var rtv = dev!.CreateRenderTargetView(bb);
                ctx!.ClearRenderTargetView(rtv, new Vortice.Mathematics.Color4(n++ % 2 * 0.1f + 0.1f, 0.1f, 0.2f, 1));
                sc.Present(0, PresentFlags.None); drawn++;
            }
            var (seen, taken) = take();
            Console.WriteLine($"drawn {drawn / sw.Elapsed.TotalSeconds:0} fps -> counted {seen / sw.Elapsed.TotalSeconds:0} ({taken / sw.Elapsed.TotalSeconds:0} frames taken per second)");
        }
        box.Close();
    }
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);
}

struct LUID { public uint Low; public int High; }
struct NvUtil { public uint gpu, memory; }
struct NvMem { public ulong total, free, used; }
struct MEMORYSTATUSEX { public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, a, b, c, d, e; }
struct D3DKMT_OPENADAPTERFROMLUID { public LUID AdapterLuid; public uint hAdapter; }
struct D3DKMT_CLOSEADAPTER { public uint hAdapter; }
struct D3DKMT_QUERYADAPTERINFO { public uint hAdapter; public int Type; public IntPtr pPrivateDriverData; public uint PrivateDriverDataSize; }
struct D3DKMT_ADAPTER_PERFDATA { public uint PhysicalAdapterIndex; public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth; public uint FanRPM, Power, Temperature; public byte PowerStateOverride; }
