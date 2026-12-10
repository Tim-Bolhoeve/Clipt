using System.Runtime.InteropServices;

namespace Clipt.Recorder.Audio;

internal static partial class Wasapi
{
    public static IAudioClient ActivateEndpointById(string id)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        Check(en.GetDevice(id, out var dev), "GetDevice");
        var iid = IID_IAudioClient;
        Check(dev.Activate(ref iid, 0x17, IntPtr.Zero, out var o), "IMMDevice.Activate");
        return (IAudioClient)o;
    }

    public static string DefaultEndpointId(int dataFlow)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (en.GetDefaultAudioEndpoint(dataFlow, 0, out var d) < 0) return "";
        d.GetId(out var id);
        return id;
    }

    /// <summary>PIDs that have an audio session (active or not) on any active render endpoint.</summary>
    public static HashSet<uint> RenderSessionPids()
    {
        var pids = new HashSet<uint>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (en.EnumAudioEndpoints(0, 1, out var colPtr) < 0) return pids;
        var col = (IMMDeviceCollection)Marshal.GetObjectForIUnknown(colPtr);
        Marshal.Release(colPtr);
        col.GetCount(out uint n);
        var iid = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        for (uint i = 0; i < n; i++)
        {
            if (col.Item(i, out var dev) < 0) continue;
            if (dev.Activate(ref iid, 0x17, IntPtr.Zero, out var o) < 0) continue;
            var mgr = (IAudioSessionManager2)o;
            if (mgr.GetSessionEnumerator(out var se) < 0) continue;
            se.GetCount(out int sc);
            for (int k = 0; k < sc; k++)
            {
                if (se.GetSession(k, out var s) < 0) continue;
                s.GetState(out int state);
                s.GetProcessId(out uint pid);
                if (pid != 0 && state != 2 /*expired*/) pids.Add(pid);
            }
        }
        return pids;
    }
}

/// <summary>
/// Float stereo samples placed on the shared timeline (sample position = clock seconds × 48000).
/// Writers may arrive late or jitter; readers get zeros for anything missing.
/// </summary>
internal sealed class TimedFifo
{
    const int Cap = 48000 * 4; // 4 s of frames
    readonly float[] _buf = new float[Cap * 2];
    readonly object _lock = new();
    long _writtenUpTo = long.MinValue; // exclusive frame position

    public void Write(long pos, ReadOnlySpan<float> interleaved, bool silent)
    {
        int frames = interleaved.Length / 2;
        lock (_lock)
        {
            if (_writtenUpTo == long.MinValue || pos > _writtenUpTo) ZeroRange(_writtenUpTo == long.MinValue ? pos : _writtenUpTo, pos);
            for (int i = 0; i < frames; i++)
            {
                int o = (int)(((pos + i) % Cap + Cap) % Cap) * 2;
                _buf[o] = silent ? 0 : interleaved[i * 2];
                _buf[o + 1] = silent ? 0 : interleaved[i * 2 + 1];
            }
            _writtenUpTo = Math.Max(_writtenUpTo, pos + frames);
        }
    }

    void ZeroRange(long from, long to)
    {
        if (to - from > Cap) from = to - Cap;
        for (long p = from; p < to; p++) { int o = (int)((p % Cap + Cap) % Cap) * 2; _buf[o] = 0; _buf[o + 1] = 0; }
    }

    /// <summary>Adds frames [pos, pos+n) into dst (interleaved) with the given gain.</summary>
    public void MixInto(long pos, Span<float> dst, float gain)
    {
        int n = dst.Length / 2;
        lock (_lock)
        {
            if (_writtenUpTo == long.MinValue) return;
            for (int i = 0; i < n; i++)
            {
                long p = pos + i;
                if (p >= _writtenUpTo || p < _writtenUpTo - Cap) continue;
                int o = (int)((p % Cap + Cap) % Cap) * 2;
                dst[i * 2] += _buf[o] * gain;
                dst[i * 2 + 1] += _buf[o + 1] * gain;
            }
        }
    }
}

/// <summary>One WASAPI capture client (process loopback, endpoint loopback or microphone) feeding a <see cref="TimedFifo"/>.</summary>
internal sealed class CaptureStream : IDisposable
{
    public const int Rate = 48000;
    public string Name { get; }
    public TimedFifo Fifo { get; } = new();
    public bool Failed => _error != null;

    readonly IAudioClient _client;
    readonly IAudioCaptureClient _cap;
    readonly Thread _thread;
    volatile bool _stop;
    string? _error;
    long _pos = long.MinValue;
    long _resyncs;

    public CaptureStream(string name, IAudioClient client, bool loopback)
    {
        Name = name;
        _client = client;
        IntPtr fmt = Marshal.AllocHGlobal(18);
        try
        {
            // WAVEFORMATEX: IEEE float, 48 kHz, stereo (AUTOCONVERTPCM lets Windows resample/convert for us)
            Marshal.WriteInt16(fmt, 0, 3); Marshal.WriteInt16(fmt, 2, 2); Marshal.WriteInt32(fmt, 4, Rate);
            Marshal.WriteInt32(fmt, 8, Rate * 8); Marshal.WriteInt16(fmt, 12, 8); Marshal.WriteInt16(fmt, 14, 32); Marshal.WriteInt16(fmt, 16, 0);
            uint flags = Wasapi.AUTOCONVERTPCM | Wasapi.SRC_DEFAULT_QUALITY | (loopback ? Wasapi.LOOPBACK : 0);
            Wasapi.Check(_client.Initialize(0, flags, 2_000_000, 0, fmt, IntPtr.Zero), name + " Initialize");
        }
        finally { Marshal.FreeHGlobal(fmt); }
        var iid = Wasapi.IID_IAudioCaptureClient;
        Wasapi.Check(_client.GetService(ref iid, out var c), name + " GetService");
        _cap = (IAudioCaptureClient)c;
        Wasapi.Check(_client.Start(), name + " Start");
        _thread = new Thread(Run) { IsBackground = true, Name = "audio:" + name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    unsafe void Run()
    {
        try
        {
            while (!_stop)
            {
                Thread.Sleep(10);
                while (!_stop)
                {
                    int hr = _cap.GetBuffer(out var data, out var n, out var flags, out _, out var qpc);
                    if (hr == Wasapi.AUDCLNT_S_BUFFER_EMPTY) break;
                    Wasapi.Check(hr, "GetBuffer");
                    if (n == 0) { _cap.ReleaseBuffer(0); break; }

                    // Position from the packet's capture time; keep counting samples, resync if drift > 20 ms.
                    long qpcPos = (long)Math.Round(Clock.FromQpc100ns(qpc) * Rate);
                    if (_pos == long.MinValue || Math.Abs(qpcPos - _pos) > Rate / 50)
                    {
                        if (_pos != long.MinValue) _resyncs++;
                        _pos = qpcPos;
                    }
                    Fifo.Write(_pos, new ReadOnlySpan<float>((void*)data, (int)n * 2), (flags & 0x2) != 0);
                    _pos += n;
                    _cap.ReleaseBuffer(n);
                }
            }
        }
        catch (Exception e)
        {
            _error = e.Message;
            Log.Warn($"audio {Name} stopped: {e.Message}");
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(500);
        try { _client.Stop(); } catch { }
        if (_resyncs > 0) Log.Info($"audio {Name}: {_resyncs} clock resyncs");
        Marshal.ReleaseComObject(_cap);
        Marshal.ReleaseComObject(_client);
    }
}
