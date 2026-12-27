using System.Runtime.InteropServices;
using Clipt.Core;
using Vortice.DXGI;

namespace Clipt.Recorder.Video;

/// <summary>What the PC is doing right now; null = this PC does not tell.</summary>
public readonly record struct HardwareReading(int? Cpu, int? Gpu, int? GpuTemp, int? Ram, double RamUsedGB, double RamTotalGB);

/// <summary>
/// Reads CPU, graphics card and memory with what Windows and the graphics driver offer to every program: no
/// administrator rights, no driver of our own, nothing in the game. Not thread safe: one reader at a time.
/// </summary>
public sealed class HardwareStats : IDisposable
{
    long _idle, _total;
    readonly LUID _gpu;
    readonly bool _hasGpu;
    uint _kmt;                 // the card in Windows' graphics kernel: temperature, any brand
    bool _nvml;                // NVIDIA's own driver library: load
    IntPtr _nv;
    IntPtr _query, _counter;   // Windows' counters: load, for the other brands
    readonly string _luidName = "";
    byte[] _buf = new byte[64 * 1024];

    public HardwareStats()
    {
        Cpu();
        // The card with the most memory of its own: on a laptop that is the one that runs the game.
        ulong most = 0;
        uint vendor = 0;
        using (var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>())
            for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success; a++)
                using (ad)
                {
                    var d = ad.Description1;
                    if ((d.Flags & AdapterFlags.Software) != 0 || _hasGpu && (ulong)d.DedicatedVideoMemory <= most) continue;
                    long raw = (long)d.Luid;
                    (_hasGpu, most, vendor) = (true, (ulong)d.DedicatedVideoMemory, (uint)d.VendorId);
                    _gpu = new LUID { Low = (uint)raw, High = (int)(raw >> 32) };
                }
        if (!_hasGpu) return;
        _luidName = $"_luid_0x{_gpu.High:X8}_0x{_gpu.Low:X8}_";
        var open = new OPENADAPTER { Luid = _gpu };
        if (D3DKMTOpenAdapterFromLuid(ref open) == 0) _kmt = open.Adapter;

        if (vendor == 0x10DE && Environment.GetEnvironmentVariable("CLIPT_NO_NVML") /* dev check */ == null)
            try
            {
                if (nvmlInit_v2() == 0)
                {
                    _nvml = nvmlDeviceGetHandleByIndex_v2(0, out _nv) == 0 && nvmlDeviceGetUtilizationRates(_nv, out _) == 0;
                    if (!_nvml) nvmlShutdown();
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        if (!_nvml && PdhOpenQueryW(null, 0, out _query) == 0)
        {
            if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) == 0) PdhCollectQueryData(_query);
            else { PdhCloseQuery(_query); _query = 0; }
        }
        Log.Info($"stats: graphics card load via {(_nvml ? "nvml" : _query != 0 ? "windows counters" : "nothing")}, temperature {(GpuTemp() != null ? "yes" : "no")}");
    }

    public HardwareReading Read()
    {
        var m = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        bool ram = GlobalMemoryStatusEx(ref m);
        const double GB = 1024.0 * 1024 * 1024; // like Task Manager
        return new(Cpu(), GpuLoad(), GpuTemp(), ram ? (int)m.Load : null, (m.Total - m.Free) / GB, m.Total / GB);
    }

    int? Cpu()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return null;
        long total = kernel + user, dt = total - _total, di = idle - _idle; // kernel time includes idle time
        (_total, _idle) = (total, idle);
        return dt <= 0 ? null : Percent(100.0 * (dt - di) / dt);
    }

    int? GpuTemp()
    {
        if (_kmt == 0) return null;
        var data = new PERFDATA();
        unsafe
        {
            var q = new QUERYADAPTER { Adapter = _kmt, Type = 62 /* KMTQAITYPE_ADAPTERPERFDATA */, Data = (IntPtr)(&data), Size = (uint)sizeof(PERFDATA) };
            if (D3DKMTQueryAdapterInfo(ref q) != 0 || data.Temperature == 0) return null;
        }
        return (int)Math.Round(data.Temperature / 10.0);
    }

    int? GpuLoad()
    {
        if (_nvml) return nvmlDeviceGetUtilizationRates(_nv, out var u) == 0 ? Percent(u.Gpu) : null;
        return _query == 0 ? null : CounterLoad();
    }

    /// <summary>Like Task Manager: per part of the card the sum over all programs, then the busiest part.</summary>
    unsafe int? CounterLoad()
    {
        if (PdhCollectQueryData(_query) != 0) return null;
        const uint Double = 0x200, MoreData = 0x800007D2;
        uint size = (uint)_buf.Length, count, r;
        fixed (byte* p = _buf) r = PdhGetFormattedCounterArrayW(_counter, Double, ref size, out count, p);
        if (r == MoreData)
        {
            _buf = new byte[size + 16 * 1024];
            size = (uint)_buf.Length;
            fixed (byte* p = _buf) r = PdhGetFormattedCounterArrayW(_counter, Double, ref size, out count, p);
        }
        if (r != 0) return null;
        var parts = new Dictionary<string, double>();
        fixed (byte* p = _buf)
        {
            var items = (COUNTERITEM*)p;
            for (uint i = 0; i < count; i++)
            {
                if (items[i].Status > 1) continue; // 0 = valid, 1 = new
                // pid_4711_luid_0x00000000_0x0000C5D1_phys_0_eng_0_engtype_3D
                var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(items[i].Name);
                int at = name.IndexOf(_luidName, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                string part = name[(at + _luidName.Length)..].ToString();
                parts[part] = parts.GetValueOrDefault(part) + items[i].Value;
            }
        }
        return parts.Count == 0 ? null : Percent(parts.Values.Max());
    }

    static int Percent(double v) => (int)Math.Round(Math.Clamp(v, 0, 100));

    public void Dispose()
    {
        if (_kmt != 0) { var c = new CLOSEADAPTER { Adapter = _kmt }; D3DKMTCloseAdapter(ref c); _kmt = 0; }
        if (_nvml) { nvmlShutdown(); _nvml = false; }
        if (_query != 0) { PdhCloseQuery(_query); _query = 0; }
    }

    struct LUID { public uint Low; public int High; }
    struct NvUtil { public uint Gpu, Memory; }
    struct MEMORYSTATUSEX { public uint Length, Load; public ulong Total, Free, A, B, C, D, E; }
    struct OPENADAPTER { public LUID Luid; public uint Adapter; }
    struct CLOSEADAPTER { public uint Adapter; }
    struct QUERYADAPTER { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }
    struct PERFDATA { public uint Index; public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PcieBandwidth; public uint FanRpm, Power, Temperature; public byte PowerStateOverride; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    unsafe struct COUNTERITEM { [FieldOffset(0)] public char* Name; [FieldOffset(8)] public uint Status; [FieldOffset(16)] public double Value; }

    const DllImportSearchPath System32 = DllImportSearchPath.System32;
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OPENADAPTER a);
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QUERYADAPTER a);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref CLOSEADAPTER a);
    [DllImport("nvml.dll"), DefaultDllImportSearchPaths(System32)] static extern int nvmlInit_v2();
    [DllImport("nvml.dll"), DefaultDllImportSearchPaths(System32)] static extern int nvmlShutdown();
    [DllImport("nvml.dll"), DefaultDllImportSearchPaths(System32)] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr device);
    [DllImport("nvml.dll"), DefaultDllImportSearchPaths(System32)] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvUtil u);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] static extern unsafe uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, byte* items);
}
