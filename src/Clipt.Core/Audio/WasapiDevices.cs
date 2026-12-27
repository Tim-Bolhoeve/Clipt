using System.Runtime.InteropServices;

namespace Clipt.Core.Audio;

public static partial class Wasapi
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

    /// <summary>PIDs that have an audio session on any active render endpoint, and whether it is playing right now.</summary>
    public static Dictionary<uint, bool> RenderSessions()
    {
        var pids = new Dictionary<uint, bool>();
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
                if (pid != 0 && state != 2 /*expired*/) pids[pid] = pids.GetValueOrDefault(pid) || state == 1;
            }
        }
        return pids;
    }

    public record Endpoint(string Id, string Name);

    /// <summary>Active endpoints with friendly names. dataFlow 0 = render, 1 = capture.</summary>
    public static List<Endpoint> ListEndpoints(int dataFlow)
    {
        var list = new List<Endpoint>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (en.EnumAudioEndpoints(dataFlow, 1, out var colPtr) < 0) return list;
        var col = (IMMDeviceCollection)Marshal.GetObjectForIUnknown(colPtr);
        Marshal.Release(colPtr);
        col.GetCount(out uint n);
        for (uint i = 0; i < n; i++)
        {
            if (col.Item(i, out var dev) < 0) continue;
            dev.GetId(out var id);
            list.Add(new Endpoint(id, FriendlyName(dev)));
        }
        return list;
    }

    static string FriendlyName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(0, out var psPtr) < 0) return "?";
        var ps = (IPropertyStore)Marshal.GetObjectForIUnknown(psPtr);
        Marshal.Release(psPtr);
        var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
        IntPtr pv = Marshal.AllocHGlobal(24);
        try
        {
            for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
            if (ps.GetValue(ref key, pv) < 0) return "?";
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(pv, 8)) ?? "?";
        }
        finally { Marshal.FreeHGlobal(pv); }
    }
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}
