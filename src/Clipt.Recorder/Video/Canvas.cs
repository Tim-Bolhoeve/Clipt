using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Clipt.Recorder.Video;

/// <summary>
/// A copy of the desktop image to draw small premultiplied BGRA pictures on (mouse pointer, stats block)
/// before the video processor scales the frame. Only exists while there is something that may be drawn.
/// </summary>
public sealed class Canvas : IDisposable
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
    ID3D11RenderTargetView? _rtv;
    ID3D11VideoProcessorInputView? _view;

    /// <summary>The desktop image this canvas copies.</summary>
    public ID3D11Texture2D? Desktop => _desktop;
    public int Width { get; private set; }
    public int Height { get; private set; }

    public Canvas(ID3D11Device device)
    {
        _device = device;
        _ctx = device.ImmediateContext;
        _vs = device.CreateVertexShader(Compiler.Compile(Shader, "vs", "canvas", "vs_5_0").Span);
        _ps = device.CreatePixelShader(Compiler.Compile(Shader, "ps", "canvas", "ps_5_0").Span);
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

    /// <summary>Called whenever the desktop texture (and video processor) is rebuilt.</summary>
    public void SetTarget(ID3D11Texture2D desktop, int w, int h, Func<ID3D11Texture2D, ID3D11VideoProcessorInputView> makeView)
    {
        _view?.Dispose(); _rtv?.Dispose(); _compose?.Dispose();
        _desktop = desktop; Width = w; Height = h;
        _compose = _device.CreateTexture2D(desktop.Description);
        _rtv = _device.CreateRenderTargetView(_compose);
        _view = makeView(_compose);
    }

    /// <summary>Starts a frame: a fresh copy of the desktop image.</summary>
    public void Begin()
    {
        _ctx.CopyResource(_compose!, _desktop!);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _ctx.IASetInputLayout(null);
        _ctx.VSSetShader(_vs);
        _ctx.VSSetConstantBuffer(0, _cb);
        _ctx.PSSetShader(_ps);
        _ctx.PSSetSampler(0, _sampler);
        _ctx.OMSetBlendState(_blend);
        _ctx.OMSetRenderTargets(_rtv!);
        _ctx.RSSetViewport(new Viewport(0, 0, Width, Height));
    }

    /// <summary>Draws a picture pixel for pixel at a place on the desktop image.</summary>
    public void Draw(ID3D11ShaderResourceView picture, int x, int y, int w, int h)
    {
        var rect = new System.Numerics.Vector4(-1 + 2f * x / Width, 1 - 2f * y / Height, 2f * w / Width, 2f * h / Height);
        _ctx.UpdateSubresource(rect, _cb);
        _ctx.PSSetShaderResource(0, picture);
        _ctx.Draw(4, 0);
    }

    /// <summary>Ends the frame; the result is the input for the video processor.</summary>
    public ID3D11VideoProcessorInputView End()
    {
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
        return _view!;
    }

    public void Dispose()
    {
        _view?.Dispose(); _rtv?.Dispose(); _compose?.Dispose();
        _blend.Dispose(); _sampler.Dispose(); _cb.Dispose(); _ps.Dispose(); _vs.Dispose();
    }

    /// <summary>A picture (premultiplied BGRA, rows of w * 4 bytes) as a texture to draw.</summary>
    public static unsafe ID3D11ShaderResourceView Picture(ID3D11Device device, byte[] px, int w, int h)
    {
        fixed (byte* p = px)
        {
            using var tex = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
            }, new SubresourceData((IntPtr)p, (uint)(w * 4)));
            return device.CreateShaderResourceView(tex); // keeps the texture alive
        }
    }
}
