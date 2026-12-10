using Clipt.Core;
using Clipt.Core.Audio;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Clipt.Recorder.Video;

/// <summary>
/// Desktop Duplication delivers the mouse pointer separately. This draws it onto a copy of the desktop
/// image with a tiny shader (premultiplied alpha) before the video processor scales the frame.
/// </summary>
public sealed class CursorOverlay : IDisposable
{
    const string Shader = """
        cbuffer C : register(b0) { float4 rect; };
        Texture2D tex : register(t0);
        SamplerState smp : register(s0);
        struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
        V vs(uint id : SV_VertexID)
        {
            float2 uv = float2(id & 1, id >> 1);
            V o; o.uv = uv;
            o.p = float4(rect.x + uv.x * rect.z, rect.y - uv.y * rect.w, 0, 1);
            return o;
        }
        float4 ps(V i) : SV_Target { return tex.Sample(smp, i.uv); }
        """;

    readonly ID3D11Device _device;
    readonly ID3D11DeviceContext _ctx;
    readonly ID3D11VertexShader _vs;
    readonly ID3D11PixelShader _ps;
    readonly ID3D11Buffer _cb;
    readonly ID3D11SamplerState _sampler;
    readonly ID3D11BlendState _blend;

    ID3D11Texture2D? _desktop, _compose;
    ID3D11RenderTargetView? _composeRtv;
    ID3D11VideoProcessorInputView? _composeView;
    ID3D11Texture2D? _shapeTex;
    ID3D11ShaderResourceView? _shapeSrv;
    int _w, _h, _shapeW, _shapeH;
    int _x, _y;
    bool _visible;
    byte[] _shapeBuf = new byte[64 * 64 * 4];

    public CursorOverlay(ID3D11Device device)
    {
        _device = device;
        _ctx = device.ImmediateContext;
        _vs = device.CreateVertexShader(Compiler.Compile(Shader, "vs", "cursor", "vs_5_0").Span);
        _ps = device.CreatePixelShader(Compiler.Compile(Shader, "ps", "cursor", "ps_5_0").Span);
        _cb = device.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Default));
        _sampler = device.CreateSamplerState(SamplerDescription.PointClamp);
        var bd = new BlendDescription();
        bd.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One, DestinationBlend = Blend.InverseSourceAlpha, BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One, DestinationBlendAlpha = Blend.InverseSourceAlpha, BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blend = device.CreateBlendState(bd);
    }

    Func<ID3D11Texture2D, ID3D11VideoProcessorInputView>? _makeView;

    /// <summary>Called whenever the desktop texture (and video processor) is rebuilt.</summary>
    public void SetTarget(ID3D11Texture2D desktop, int w, int h, Func<ID3D11Texture2D, ID3D11VideoProcessorInputView> makeView)
    {
        _composeView?.Dispose(); _composeRtv?.Dispose(); _compose?.Dispose();
        _desktop = desktop; _w = w; _h = h; _makeView = makeView;
        _compose = _device.CreateTexture2D(desktop.Description);
        _composeRtv = _device.CreateRenderTargetView(_compose);
        _composeView = makeView(_compose);
    }

    public void Invalidate() { }

    public void Update(IDXGIOutputDuplication dup, OutduplFrameInfo info)
    {
        if (info.LastMouseUpdateTime == 0) return;
        _visible = info.PointerPosition.Visible;
        _x = info.PointerPosition.Position.X;
        _y = info.PointerPosition.Position.Y;
        if (info.PointerShapeBufferSize == 0) return;

        if (_shapeBuf.Length < info.PointerShapeBufferSize) _shapeBuf = new byte[info.PointerShapeBufferSize];
        var h = GCHandle.Alloc(_shapeBuf, GCHandleType.Pinned);
        try
        {
            var r = dup.GetFramePointerShape((uint)_shapeBuf.Length, h.AddrOfPinnedObject(), out _, out var shape);
            if (r.Failure) return;
            BuildShape(shape);
        }
        finally { h.Free(); }
    }

    void BuildShape(OutduplPointerShapeInfo s)
    {
        int w = (int)s.Width, pitch = (int)s.Pitch;
        bool mono = (uint)s.Type == 1; // DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME
        int h = mono ? (int)s.Height / 2 : (int)s.Height;
        var px = new byte[w * h * 4]; // premultiplied BGRA
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int o = (y * w + x) * 4;
            if (mono)
            {
                int bit = 0x80 >> (x % 8);
                bool and = (_shapeBuf[y * pitch + x / 8] & bit) != 0;
                bool xor = (_shapeBuf[(y + h) * pitch + x / 8] & bit) != 0;
                if (and && !xor) continue;                    // transparent
                byte c = (!and && xor) ? (byte)255 : (byte)0; // white, else black (inverting pixels drawn black)
                px[o] = px[o + 1] = px[o + 2] = c; px[o + 3] = 255;
            }
            else
            {
                int i = y * pitch + x * 4;
                byte b = _shapeBuf[i], g = _shapeBuf[i + 1], r = _shapeBuf[i + 2], a = _shapeBuf[i + 3];
                if ((uint)s.Type == 4) // MASKED_COLOR
                {
                    // alpha 0 = opaque colour; alpha 0xFF = XOR with screen → draw only if it changes something (as black)
                    if (a == 0) { px[o] = b; px[o + 1] = g; px[o + 2] = r; px[o + 3] = 255; }
                    else if ((b | g | r) != 0) { px[o + 3] = 255; }
                }
                else
                {
                    px[o] = (byte)(b * a / 255); px[o + 1] = (byte)(g * a / 255); px[o + 2] = (byte)(r * a / 255); px[o + 3] = a;
                }
            }
        }

        _shapeSrv?.Dispose(); _shapeTex?.Dispose();
        _shapeW = w; _shapeH = h;
        var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
        try
        {
            _shapeTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
            }, new SubresourceData(handle.AddrOfPinnedObject(), (uint)(w * 4)));
        }
        finally { handle.Free(); }
        _shapeSrv = _device.CreateShaderResourceView(_shapeTex);
    }

    /// <summary>Returns an input view with the cursor drawn in, or null when there is nothing to draw.</summary>
    public ID3D11VideoProcessorInputView? Compose()
    {
        if (!_visible || _shapeSrv == null || _compose == null || _desktop == null) return null;
        if (_x + _shapeW <= 0 || _y + _shapeH <= 0 || _x >= _w || _y >= _h) return null;

        _ctx.CopyResource(_compose, _desktop);
        var rect = new System.Numerics.Vector4(-1 + 2f * _x / _w, 1 - 2f * _y / _h, 2f * _shapeW / _w, 2f * _shapeH / _h);
        _ctx.UpdateSubresource(rect, _cb);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _ctx.IASetInputLayout(null);
        _ctx.VSSetShader(_vs);
        _ctx.VSSetConstantBuffer(0, _cb);
        _ctx.PSSetShader(_ps);
        _ctx.PSSetShaderResource(0, _shapeSrv);
        _ctx.PSSetSampler(0, _sampler);
        _ctx.OMSetBlendState(_blend);
        _ctx.OMSetRenderTargets(_composeRtv!);
        _ctx.RSSetViewport(new Viewport(0, 0, _w, _h));
        _ctx.Draw(4, 0);
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
        return _composeView;
    }

    public void Dispose()
    {
        _composeView?.Dispose(); _composeRtv?.Dispose(); _compose?.Dispose();
        _shapeSrv?.Dispose(); _shapeTex?.Dispose();
        _blend.Dispose(); _sampler.Dispose(); _cb.Dispose(); _ps.Dispose(); _vs.Dispose();
    }
}
