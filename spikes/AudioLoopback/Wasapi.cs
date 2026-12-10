using System.Runtime.InteropServices;

namespace Spike;

// Minimal WASAPI / process-loopback interop (vtable order matters).

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
class MMDeviceEnumeratorCom { }

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    [PreserveSig] int OpenPropertyStore(int access, out IntPtr props);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint padding);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long def, out long min);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
}

[ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAgileObject { }

sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    public readonly ManualResetEventSlim Done = new();
    public int Hr;
    public object? Client;
    public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
    {
        int r = op.GetActivateResult(out Hr, out var iface);
        if (r < 0) Hr = r;
        Client = iface;
        Done.Set();
        return 0;
    }
}

static class Wasapi
{
    public static Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    public const uint LOOPBACK = 0x00020000, EVENTCALLBACK = 0x00040000, AUTOCONVERTPCM = 0x80000000, SRC_DEFAULT_QUALITY = 0x08000000;
    public const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid riid, IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    /// <summary>Process loopback: include = only that process tree, exclude = everything except that tree.</summary>
    public static IAudioClient ActivateProcessLoopback(uint pid, bool include)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType=PROCESS_LOOPBACK(1), TargetProcessId, ProcessLoopbackMode }
        IntPtr p = Marshal.AllocHGlobal(12);
        Marshal.WriteInt32(p, 0, 1);
        Marshal.WriteInt32(p, 4, (int)pid);
        Marshal.WriteInt32(p, 8, include ? 0 : 1);
        // PROPVARIANT { vt = VT_BLOB(65), blob { cbSize, pBlobData } }
        IntPtr pv = Marshal.AllocHGlobal(24);
        for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
        Marshal.WriteInt16(pv, 0, 65);
        Marshal.WriteInt32(pv, 8, 12);
        Marshal.WriteIntPtr(pv, 16, p);
        try
        {
            var h = new ActivationHandler();
            var iid = IID_IAudioClient;
            int hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, pv, h, out _);
            if (hr < 0) throw new COMException("ActivateAudioInterfaceAsync", hr);
            if (!h.Done.Wait(5000)) throw new TimeoutException("process loopback activation");
            if (h.Hr < 0) throw new COMException("process loopback activation result", h.Hr);
            return (IAudioClient)h.Client!;
        }
        finally { Marshal.FreeHGlobal(pv); Marshal.FreeHGlobal(p); }
    }

    /// <summary>dataFlow 0 = render (for loopback), 1 = capture (mic). role 0 = console.</summary>
    public static IAudioClient ActivateDefaultEndpoint(int dataFlow)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        Check(en.GetDefaultAudioEndpoint(dataFlow, 0, out var dev), "GetDefaultAudioEndpoint");
        var iid = IID_IAudioClient;
        Check(dev.Activate(ref iid, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out var o), "IMMDevice.Activate");
        return (IAudioClient)o;
    }

    public static void Check(int hr, string what) { if (hr < 0) throw new COMException(what, hr); }
}

/// <summary>Captures one WASAPI stream as 48 kHz stereo float into a WAV file and gathers stats.</summary>
sealed class Capture : IDisposable
{
    public const int Rate = 48000, Channels = 2;
    public readonly string Name;
    readonly IAudioClient _client;
    IAudioCaptureClient? _cap;
    readonly Thread _thread;
    volatile bool _stop;
    readonly BinaryWriter _wav;
    readonly ToneMeter _tone = new(440, Rate);
    public long Frames, Packets, SilentPackets, Discontinuities;
    public float Peak;
    public double SumSq;
    public string? Error;
    public DateTime Started;

    public Capture(string name, IAudioClient client, bool loopback, string wavPath)
    {
        Name = name; _client = client;
        _wav = new BinaryWriter(File.Create(wavPath));
        _wav.Write(new byte[44]);
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        IntPtr fmt = Marshal.AllocHGlobal(18);
        try
        {
            // WAVEFORMATEX IEEE float 48k stereo
            Marshal.WriteInt16(fmt, 0, 3); Marshal.WriteInt16(fmt, 2, Channels); Marshal.WriteInt32(fmt, 4, Rate);
            Marshal.WriteInt32(fmt, 8, Rate * Channels * 4); Marshal.WriteInt16(fmt, 12, Channels * 4); Marshal.WriteInt16(fmt, 14, 32); Marshal.WriteInt16(fmt, 16, 0);
            uint flags = Wasapi.AUTOCONVERTPCM | Wasapi.SRC_DEFAULT_QUALITY | (loopback ? Wasapi.LOOPBACK : 0);
            Wasapi.Check(_client.Initialize(0, flags, 2_000_000, 0, fmt, IntPtr.Zero), name + " Initialize");
        }
        finally { Marshal.FreeHGlobal(fmt); }
        var iid = Wasapi.IID_IAudioCaptureClient;
        Wasapi.Check(_client.GetService(ref iid, out var c), name + " GetService");
        _cap = (IAudioCaptureClient)c;
    }

    public void Start() { Started = DateTime.UtcNow; Wasapi.Check(_client.Start(), Name + " Start"); _thread.Start(); }

    unsafe void Run()
    {
        try
        {
            while (!_stop)
            {
                Thread.Sleep(10);
                while (true)
                {
                    int hr = _cap!.GetBuffer(out var data, out var n, out var flags, out _, out _);
                    if (hr == Wasapi.AUDCLNT_S_BUFFER_EMPTY) break;
                    Wasapi.Check(hr, "GetBuffer");
                    if (n == 0) { _cap.ReleaseBuffer(0); break; }
                    Packets++;
                    if ((flags & 0x2) != 0) SilentPackets++;
                    if ((flags & 0x1) != 0) Discontinuities++;
                    var span = new ReadOnlySpan<float>((void*)data, (int)n * Channels);
                    bool silent = (flags & 0x2) != 0;
                    for (int i = 0; i < span.Length; i += 2)
                    {
                        float l = silent ? 0 : span[i], r = silent ? 0 : span[i + 1];
                        _wav.Write(l); _wav.Write(r);
                        float a = Math.Max(Math.Abs(l), Math.Abs(r));
                        if (a > Peak) Peak = a;
                        SumSq += (l * l + r * r) / 2;
                        _tone.Add((l + r) / 2);
                    }
                    Frames += n;
                    _cap.ReleaseBuffer(n);
                }
            }
        }
        catch (Exception e) { Error = e.Message; }
    }

    public double ToneDb => _tone.MaxDb;

    public void Dispose()
    {
        _stop = true;
        _thread.Join(1000);
        _client.Stop();
        long dataBytes = Frames * Channels * 4;
        _wav.Seek(0, SeekOrigin.Begin);
        _wav.Write("RIFF"u8); _wav.Write((int)(36 + dataBytes)); _wav.Write("WAVE"u8);
        _wav.Write("fmt "u8); _wav.Write(16); _wav.Write((short)3); _wav.Write((short)Channels); _wav.Write(Rate);
        _wav.Write(Rate * Channels * 4); _wav.Write((short)(Channels * 4)); _wav.Write((short)32);
        _wav.Write("data"u8); _wav.Write((int)dataBytes);
        _wav.Dispose();
    }
}

/// <summary>Goertzel detector: highest amplitude of one frequency over 100 ms blocks, in dBFS.</summary>
sealed class ToneMeter
{
    readonly double _coeff; readonly int _n;
    double _s1, _s2; int _count;
    public double MaxDb = double.NegativeInfinity;
    public ToneMeter(double freq, int rate) { _n = rate / 10; _coeff = 2 * Math.Cos(2 * Math.PI * freq / rate); }
    public void Add(float x)
    {
        double s = x + _coeff * _s1 - _s2; _s2 = _s1; _s1 = s;
        if (++_count < _n) return;
        double power = _s1 * _s1 + _s2 * _s2 - _coeff * _s1 * _s2;
        double amp = 2 * Math.Sqrt(Math.Max(power, 0)) / _n;
        MaxDb = Math.Max(MaxDb, 20 * Math.Log10(amp + 1e-12));
        _s1 = _s2 = 0; _count = 0;
    }
}
