using Clipt.Core;
using Clipt.Core.Audio;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Clipt.Recorder.Video;

/// <summary>
/// Desktop Duplication delivers the mouse pointer separately. This keeps its picture and
/// place, and draws it on the <see cref="Canvas"/>.
/// </summary>
public sealed class CursorOverlay : IDisposable
{
    readonly ID3D11Device _device;
    ID3D11ShaderResourceView? _shape;
    int _shapeW, _shapeH;
    int _x, _y;
    bool _visible;
    byte[] _shapeBuf = new byte[64 * 64 * 4];

    public CursorOverlay(ID3D11Device device) => _device = device;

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

        _shape?.Dispose();
        _shape = null;
        (_shapeW, _shapeH) = (w, h);
        _shape = Canvas.Picture(_device, px, w, h);
    }

    /// <summary>Is there a pointer to draw on an image of this size?</summary>
    public bool Visible(int w, int h) => _visible && _shape != null && _x + _shapeW > 0 && _y + _shapeH > 0 && _x < w && _y < h;

    public void Draw(Canvas canvas) => canvas.Draw(_shape!, _x, _y, _shapeW, _shapeH);

    public void Dispose() => _shape?.Dispose();
}
