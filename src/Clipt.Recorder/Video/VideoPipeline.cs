using Clipt.Core;
using Clipt.Core.Audio;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Clipt.Recorder.Video;

/// <summary>
/// DXGI Desktop Duplication of one monitor → D3D11 video processor (scale/letterbox + BGRA→NV12 on the GPU)
/// → hardware encoder, at a fixed frame rate on the shared <see cref="Clock"/>. The last desktop image is
/// repeated when nothing changes, so the output is always constant frame rate.
/// </summary>
public sealed unsafe class VideoPipeline : IDisposable
{
    readonly Settings _settings;
    Thread? _thread;
    volatile bool _stop;

    IDXGIAdapter1? _adapter;
    IDXGIOutput1? _output;
    ID3D11Device? _device;
    ID3D11DeviceContext? _ctx;
    IDXGIOutputDuplication? _dup;
    ID3D11Texture2D? _desktopTex;
    ID3D11VideoDevice? _vdev;
    ID3D11VideoContext1? _vctx;
    ID3D11VideoProcessorEnumerator? _vpEnum;
    ID3D11VideoProcessor? _vp;
    ID3D11VideoProcessorInputView? _inView;
    readonly Dictionary<(IntPtr, int), (ID3D11Texture2D tex, ID3D11VideoProcessorOutputView view)> _outViews = new();
    CursorOverlay? _cursor;
    StatsOverlay? _stats;      // only while fps or hardware statistics are switched on
    Canvas? _canvas;           // only while there is a cursor or a stats block to draw
    Settings? _changed;        // for the video thread, see Apply
    int _srcW, _srcH;

    public VideoEncoder Encoder { get; private set; } = null!;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Fps { get; }
    public string MonitorName { get; private set; } = "";
    public Action<string>? OnFatal;

    public VideoPipeline(Settings settings)
    {
        _settings = settings;
        Fps = settings.Fps;
    }

    /// <summary>Creates device, duplication and encoder. Throws if no monitor/encoder works.</summary>
    public void Initialize()
    {
        SelectOutput();
        D3D11.D3D11CreateDevice(_adapter!, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out _device).CheckError();
        using (var mt = _device!.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        _ctx = _device.ImmediateContext;
        _vdev = _device.QueryInterface<ID3D11VideoDevice>();
        _vctx = _ctx.QueryInterface<ID3D11VideoContext1>();

        var desk = _output!.Description.DesktopCoordinates;
        int srcW = desk.Right - desk.Left, srcH = desk.Bottom - desk.Top;
        (Width, Height) = OutputSize(srcW, srcH);
        Encoder = VideoEncoder.Open(_device.NativePointer, Width, Height, Fps, _settings.BitrateFor(Width, Height, Fps), _settings.Encoder);
        if (_settings.RecordCursor) _cursor = new CursorOverlay(_device);
        SetStats(_settings);
        StartDuplication();
        Log.Info($"capturing {MonitorName} {srcW}x{srcH} → {Width}x{Height}@{Fps} ({_settings.Aspect})");
    }

    void SelectOutput()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        string? primaryName = Displays.Primary();
        IDXGIAdapter1? fallbackAdapter = null; IDXGIOutput? fallbackOutput = null;
        for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success; a++)
        {
            for (uint o = 0; ad.EnumOutputs(o, out var op).Success; o++)
            {
                var d = op.Description;
                // Windows' primary flag; (0,0) only as a last resort (both can briefly be wrong right after boot).
                bool primary = primaryName != null
                    ? d.DeviceName.Equals(primaryName, StringComparison.OrdinalIgnoreCase)
                    : d.DesktopCoordinates.Left == 0 && d.DesktopCoordinates.Top == 0;
                bool wanted = _settings.Monitor.Equals(d.DeviceName, StringComparison.OrdinalIgnoreCase);
                if (wanted || (primary && fallbackOutput == null))
                {
                    if (wanted) { _adapter = ad; _output = op.QueryInterface<IDXGIOutput1>(); MonitorName = d.DeviceName; return; }
                    fallbackAdapter = ad; fallbackOutput = op;
                }
            }
        }
        if (fallbackOutput == null) throw new InvalidOperationException(T("No screen found to record", "Geen scherm gevonden om op te nemen"));
        if (_settings.Monitor != "primary") Log.Warn($"monitor '{_settings.Monitor}' not found, using primary");
        _adapter = fallbackAdapter;
        _output = fallbackOutput.QueryInterface<IDXGIOutput1>();
        MonitorName = fallbackOutput.Description.DeviceName;
    }

    (int w, int h) OutputSize(int srcW, int srcH)
    {
        int h = Math.Min(_settings.Height, srcH); // never upscale
        double aspect = _settings.AspectRatio ?? (double)srcW / srcH;
        int w = (int)Math.Round(h * aspect);
        if (_settings.AspectRatio == null) w = Math.Min(w, srcW);
        return (w & ~1, h & ~1);
    }

    void StartDuplication()
    {
        _dup?.Dispose();
        _dup = _output!.DuplicateOutput(_device!);
        var desc = _dup.Description.ModeDescription;
        if ((int)desc.Width != _srcW || (int)desc.Height != _srcH) BuildProcessor((int)desc.Width, (int)desc.Height);
    }

    /// <summary>(Re)creates everything that depends on the source size.</summary>
    void BuildProcessor(int srcW, int srcH)
    {
        foreach (var (t, v) in _outViews.Values) { v.Dispose(); t.Dispose(); }
        _outViews.Clear();
        _inView?.Dispose(); _vp?.Dispose(); _vpEnum?.Dispose(); _desktopTex?.Dispose();
        _srcW = srcW; _srcH = srcH;

        _desktopTex = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)srcW, Height = (uint)srcH, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        using (var rtv = _device.CreateRenderTargetView(_desktopTex)) _ctx!.ClearRenderTargetView(rtv, new Color4(0, 0, 0, 1));

        _vpEnum = _vdev!.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational((uint)Fps, 1), InputWidth = (uint)srcW, InputHeight = (uint)srcH,
            OutputFrameRate = new Rational((uint)Fps, 1), OutputWidth = (uint)Width, OutputHeight = (uint)Height,
            Usage = VideoUsage.PlaybackNormal,
        });
        _vp = _vdev.CreateVideoProcessor(_vpEnum, 0);
        _inView = _vdev.CreateVideoProcessorInputView(_desktopTex, _vpEnum,
            new VideoProcessorInputViewDescription { FourCC = 0, ViewDimension = VideoProcessorInputViewDimension.Texture2D });

        float scale = Math.Min((float)Width / srcW, (float)Height / srcH);
        int dw = (int)(srcW * scale) & ~1, dh = (int)(srcH * scale) & ~1;
        int x = (Width - dw) / 2, y = (Height - dh) / 2;
        AttachCanvas();
        _vctx!.VideoProcessorSetStreamFrameFormat(_vp, 0, VideoFrameFormat.Progressive);
        _vctx.VideoProcessorSetStreamAutoProcessingMode(_vp, 0, false);
        _vctx.VideoProcessorSetStreamColorSpace1(_vp, 0, ColorSpaceType.RgbFullG22NoneP709);
        _vctx.VideoProcessorSetOutputColorSpace1(_vp, ColorSpaceType.YcbcrStudioG22LeftP709);
        _vctx.VideoProcessorSetStreamDestRect(_vp, 0, true, new Vortice.RawRect(x, y, x + dw, y + dh));
        _vctx.VideoProcessorSetOutputTargetRect(_vp, true, new Vortice.RawRect(0, 0, Width, Height));
        Log.Info($"video processor {srcW}x{srcH} → {dw}x{dh} at ({x},{y}) in {Width}x{Height}");
    }

    /// <summary>Takes over changed stats settings while recording; the buffer simply goes on.</summary>
    public void Apply(Settings next) => Volatile.Write(ref _changed, next);

    void SetStats(Settings s)
    {
        if (StatsOverlay.Wanted(s) == (_stats != null) && _stats?.Differs(s) != true) return;
        _stats?.Dispose();
        _stats = null;
        try
        {
            if (StatsOverlay.Wanted(s)) _stats = new StatsOverlay(_device!, s);
            AttachCanvas();
        }
        catch (Exception e) { Log.Error("stats block", e); _stats?.Dispose(); _stats = null; } // record without it
        Log.Info($"stats block: {(_stats == null ? "off" : $"fps {s.ShowFps}, hardware {s.ShowHardware}, corner {s.StatsCorner}")}");
    }

    /// <summary>Makes, connects or drops the canvas, depending on whether there is something to draw.</summary>
    void AttachCanvas()
    {
        if (_cursor == null && _stats == null) { _canvas?.Dispose(); _canvas = null; return; }
        if (_desktopTex == null) return; // BuildProcessor comes back here
        _canvas ??= new Canvas(_device!);
        if (!ReferenceEquals(_canvas.Desktop, _desktopTex)) _canvas.SetTarget(_desktopTex, _srcW, _srcH, CreateInputView);
        _stats?.SetScale(Height / 1080f / Math.Min((float)Width / _srcW, (float)Height / _srcH));
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "video", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    void Run()
    {
        WinMm.timeBeginPeriod(1);
        double period = 1.0 / Fps;
        long frame = (long)Math.Ceiling(Clock.Now * Fps);
        long encoded = 0, late = 0;
        int failures = 0;
        while (!_stop)
        {
            try
            {
                if (_changed != null && Interlocked.Exchange(ref _changed, null) is { } s) SetStats(s);
                double due = (frame + 1) * period;
                PumpDesktop(due);
                if (_stop) break;
                RenderAndEncode(frame);
                encoded++;
                frame++;
                long shouldBe = (long)(Clock.Now * Fps);
                if (shouldBe > frame + 1) { late += shouldBe - frame; frame = shouldBe; }
                if (encoded % (Fps * 60) == 0) Log.Info($"video: {encoded} frames, {late} skipped late");
                failures = 0;
            }
            catch (Exception e)
            {
                Log.Error("video loop", e);
                if (++failures >= 5) { OnFatal?.Invoke(T("Recording stopped: ", "Opname gestopt: ") + e.Message); break; }
                Thread.Sleep(1000);
                try { StartDuplication(); } catch (Exception e2) { Log.Warn($"restart duplication: {e2.Message}"); }
                frame = (long)Math.Ceiling(Clock.Now * Fps);
            }
        }
        try { Encoder.Flush(); } catch { }
        WinMm.timeEndPeriod(1);
    }

    /// <summary>Takes desktop frames as they arrive until the next output frame is due.</summary>
    void PumpDesktop(double due)
    {
        while (!_stop)
        {
            double remainMs = (due - Clock.Now) * 1000;
            if (remainMs <= 0) return;
            if (_dup == null)
            {
                Thread.Sleep((int)Math.Min(remainMs, 100));
                try { StartDuplication(); } catch { }
                continue;
            }
            var r = _dup.AcquireNextFrame((uint)Math.Max(0, (int)remainMs), out var info, out var res);
            if (r.Success)
            {
                try
                {
                    if (info.LastPresentTime != 0)
                    {
                        using var t = res!.QueryInterface<ID3D11Texture2D>();
                        _ctx!.CopyResource(_desktopTex!, t);
                        _stats?.Count(info.AccumulatedFrames, info.LastPresentTime);
                    }
                    _cursor?.Update(_dup, info);
                }
                finally
                {
                    res?.Dispose();
                    _dup.ReleaseFrame();
                }
            }
            else if (r.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code) { }
            else
            {
                // Access lost (mode change, UAC, fullscreen switch): recreate; source size may have changed.
                Log.Info($"duplication lost (0x{r.Code:X8}), recreating");
                _dup.Dispose();
                _dup = null;
                Thread.Sleep(30);
                try { StartDuplication(); } catch (Exception e) { Log.Warn($"duplication not available yet: {e.Message}"); }
            }
        }
    }

    void RenderAndEncode(long frame)
    {
        var (texPtr, idx) = Encoder.BeginFrame();
        if (!_outViews.TryGetValue((texPtr, idx), out var ov))
        {
            var tex = new ID3D11Texture2D(texPtr);
            tex.AddRef();
            var view = _vdev!.CreateVideoProcessorOutputView(tex, _vpEnum!, new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2DArray,
                Texture2DArray = new Texture2DArrayVideoProcessorOutputView { MipSlice = 0, FirstArraySlice = (uint)idx, ArraySize = 1 },
            });
            ov = (tex, view);
            _outViews[(texPtr, idx)] = ov;
        }
        var input = Compose();
        _vctx!.VideoProcessorBlt(_vp!, ov.view, 0, 1, new[] { new VideoProcessorStream { Enable = true, InputSurface = input } }).CheckError();
        Encoder.SubmitFrame(frame);
    }

    /// <summary>The desktop image, with the stats block and the mouse pointer on a copy of it when there are any.</summary>
    ID3D11VideoProcessorInputView Compose()
    {
        if (_canvas == null) return _inView!;
        bool stats = _stats?.Ready() == true, cursor = _cursor?.Visible(_srcW, _srcH) == true;
        if (!stats && !cursor) return _inView!;
        _canvas.Begin();
        if (stats) _stats!.Draw(_canvas);
        if (cursor) _cursor!.Draw(_canvas);
        return _canvas.End();
    }

    /// <summary>Input view of a texture with the same size/format as the desktop (used by the canvas).</summary>
    internal ID3D11VideoProcessorInputView CreateInputView(ID3D11Texture2D tex) =>
        _vdev!.CreateVideoProcessorInputView(tex, _vpEnum!, new VideoProcessorInputViewDescription { FourCC = 0, ViewDimension = VideoProcessorInputViewDimension.Texture2D });

    public void Stop()
    {
        _stop = true;
        _thread?.Join(3000);
    }

    public void Dispose()
    {
        Stop();
        foreach (var (t, v) in _outViews.Values) { v.Dispose(); t.Dispose(); }
        _stats?.Dispose(); _cursor?.Dispose(); _canvas?.Dispose();
        _inView?.Dispose(); _vp?.Dispose(); _vpEnum?.Dispose(); _desktopTex?.Dispose();
        _dup?.Dispose();
        Encoder?.Dispose();
        _vctx?.Dispose(); _vdev?.Dispose(); _ctx?.Dispose(); _device?.Dispose();
        _output?.Dispose(); _adapter?.Dispose();
    }
}

/// <summary>The monitors Windows currently has, via user32 (cheap enough to poll).</summary>
public static class Displays
{
    /// <summary>Device name (\\.\DISPLAYn) of the primary monitor, or null.</summary>
    public static string? Primary() => All().FirstOrDefault(m => m.Primary).Name;

    /// <summary>The monitor the settings ask for: the chosen one if it exists, otherwise the primary.</summary>
    public static string? Wanted(string setting)
    {
        var all = All();
        if (setting != "primary" && all.Any(m => m.Name.Equals(setting, StringComparison.OrdinalIgnoreCase))) return setting;
        return all.FirstOrDefault(m => m.Primary).Name;
    }

    static List<(string Name, bool Primary)> All()
    {
        var list = new List<(string, bool)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi)) list.Add((mi.szDevice, (mi.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public int l1, t1, r1, b1, l2, t2, r2, b2;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX info);
}

static class WinMm
{
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint p);
}
