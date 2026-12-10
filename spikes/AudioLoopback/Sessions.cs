using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Spike;

// Lists which processes have audio sessions on which render/capture endpoints.

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMMDevice device);
}

[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint c);
    [PreserveSig] int GetAt(uint i, out PropertyKey key);
    [PreserveSig] int GetValue(ref PropertyKey key, IntPtr pv);
}

[StructLayout(LayoutKind.Sequential)]
struct PropertyKey { public Guid fmtid; public int pid; }

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(IntPtr guid, uint flags, out IntPtr ctl);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, uint flags, out IntPtr vol);
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetSession(int i, out IAudioSessionControl2 s);
}

[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out IntPtr name);
    [PreserveSig] int SetDisplayName(IntPtr n, IntPtr ctx);
    [PreserveSig] int GetIconPath(out IntPtr p);
    [PreserveSig] int SetIconPath(IntPtr p, IntPtr ctx);
    [PreserveSig] int GetGroupingParam(out Guid g);
    [PreserveSig] int SetGroupingParam(IntPtr g, IntPtr ctx);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
    [PreserveSig] int GetSessionIdentifier(out IntPtr id);
    [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
    [PreserveSig] int GetProcessId(out uint pid);
    [PreserveSig] int IsSystemSoundsSession();
}

static class Sessions
{
    static readonly Guid IID_ASM2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static void Print()
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        string defRender = DefaultId(en, 0), defCapture = DefaultId(en, 1);
        foreach (int flow in new[] { 0, 1 })
        {
            Console.WriteLine(flow == 0 ? "\n=== RENDER endpoints (speakers/headsets/virtual inputs) ===" : "\n=== CAPTURE endpoints (mics/virtual mics) ===");
            Wasapi.Check(en.EnumAudioEndpoints(flow, 1 /*active*/, out var colPtr), "EnumAudioEndpoints");
            var col = (IMMDeviceCollection)Marshal.GetObjectForIUnknown(colPtr);
            col.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                col.Item(i, out var dev);
                dev.GetId(out var id);
                string mark = id == defRender || id == defCapture ? "  [DEFAULT]" : "";
                Console.WriteLine($"- {FriendlyName(dev)}{mark}");
                var iid = IID_ASM2;
                if (dev.Activate(ref iid, 0x17, IntPtr.Zero, out var o) < 0) continue;
                var mgr = (IAudioSessionManager2)o;
                mgr.GetSessionEnumerator(out var se);
                se.GetCount(out int sc);
                for (int k = 0; k < sc; k++)
                {
                    se.GetSession(k, out var s);
                    s.GetState(out int st);
                    s.GetProcessId(out uint pid);
                    string name = pid == 0 ? "(system sounds)" : SafeName(pid);
                    Console.WriteLine($"      {(st == 1 ? "ACTIVE  " : st == 0 ? "inactive" : "expired ")}  pid {pid,6}  {name}");
                }
            }
        }
    }

    static string DefaultId(IMMDeviceEnumerator en, int flow)
    {
        if (en.GetDefaultAudioEndpoint(flow, 0, out var d) < 0) return "";
        d.GetId(out var id); return id;
    }

    static string SafeName(uint pid) { try { return Process.GetProcessById((int)pid).ProcessName; } catch { return "?"; } }

    static string FriendlyName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(0, out var psPtr) < 0) return "?";
        var ps = (IPropertyStore)Marshal.GetObjectForIUnknown(psPtr);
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
