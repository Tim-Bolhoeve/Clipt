"""Clipt icon generator. Usage: python make_icon.py <outdir>
Needs: pip install cairocffi pillow
Makes: clipt-icon.svg, clipt-glyph.svg, clipt-mono.svg, clipt-<size>.png, clipt.ico, clipt-glyph-<size>.png
Geometry (1024 grid): ring centre (512,539), R=300, inner 150; clipped slice = 12 to 2 o'clock
(10 of 60 seconds), pushed 60 units outward; gap 14 degrees on both sides."""
import cairocffi as cairo, math, os, sys
from PIL import Image
INK_TOP, INK_BOT, VOLT, FLARE = '#221C3A', '#110E1C', '#D4FF3A', '#FF4F7B'
def rgb(h): h = h.lstrip('#'); return tuple(int(h[i:i+2], 16) / 255 for i in (0, 2, 4))
CX, CY, R, RI, OFF = 512, 539, 300, 150, 60
A0, A1, GAP = math.radians(-90), math.radians(-30), math.radians(14)
MID = (A0 + A1) / 2
def squircle_pts(x=24, y=24, s=976, n=5):
    cx, cy, r = x + s / 2, y + s / 2, s / 2; out = []
    for i in range(360):
        t = math.radians(i); c, si = math.cos(t), math.sin(t)
        out.append((cx + r * math.copysign(abs(c) ** (2 / n), c), cy + r * math.copysign(abs(si) ** (2 / n), si)))
    return out
def ring_seg(cx, cy, a0, a1):
    return (cx, cy, a0, a1)
SEGS = {'body': (CX, CY, A1 + GAP, A0 + 2 * math.pi - GAP),
        'slice': (CX + OFF * math.cos(MID), CY + OFF * math.sin(MID), A0 + .035, A1 - .035)}
def cairo_seg(ctx, cx, cy, a0, a1):
    ctx.new_path(); ctx.arc(cx, cy, R, a0, a1); ctx.arc_negative(cx, cy, RI, a1, a0); ctx.close_path()
def svg_seg(cx, cy, a0, a1):
    p = lambda r, a: f'{cx + r*math.cos(a):.2f} {cy + r*math.sin(a):.2f}'
    large = 1 if (a1 - a0) > math.pi else 0
    return (f'M{p(R,a0)} A{R} {R} 0 {large} 1 {p(R,a1)} L{p(RI,a1)} '
            f'A{RI} {RI} 0 {large} 0 {p(RI,a0)} Z')
def render(size, tile=True, mono=None):
    s = cairo.ImageSurface(cairo.FORMAT_ARGB32, size, size); ctx = cairo.Context(s)
    if tile:
        ctx.scale(size / 1024, size / 1024)
    else:  # glyph: crop to the mark with small padding
        ctx.scale(size / 760, size / 760); ctx.translate(-(512 - 380), -(512 - 380) )
    if tile:
        pts = squircle_pts(); ctx.move_to(*pts[0]); [ctx.line_to(*p) for p in pts[1:]]; ctx.close_path()
        g = cairo.LinearGradient(0, 24, 0, 1000); g.add_color_stop_rgb(0, *rgb(INK_TOP)); g.add_color_stop_rgb(1, *rgb(INK_BOT))
        ctx.set_source(g); ctx.fill_preserve(); ctx.set_source_rgba(1, 1, 1, .08); ctx.set_line_width(4); ctx.stroke()
    for k, col in (('body', VOLT), ('slice', FLARE)):
        cairo_seg(ctx, *SEGS[k]); ctx.set_source_rgb(*rgb(mono or col)); ctx.fill()
    return s
def svg(tile=True, mono=None):
    vb = '0 0 1024 1024' if tile else '132 132 760 760'
    parts = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{vb}">']
    if tile:
        d = 'M' + ' L'.join(f'{x:.1f} {y:.1f}' for x, y in squircle_pts()) + ' Z'
        parts += [f'<defs><linearGradient id="bg" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{INK_TOP}"/>'
                  f'<stop offset="1" stop-color="{INK_BOT}"/></linearGradient></defs>',
                  f'<path d="{d}" fill="url(#bg)" stroke="#FFFFFF" stroke-opacity=".08" stroke-width="4"/>']
    for k, col in (('body', VOLT), ('slice', FLARE)):
        parts.append(f'<path d="{svg_seg(*SEGS[k])}" fill="{mono or col}"/>')
    return '\n'.join(parts + ['</svg>\n'])
def png(surface_fn, size, path):
    big = surface_fn(max(size * 4, 256)); big.write_to_png(path)
    Image.open(path).resize((size, size), Image.LANCZOS).save(path)
if __name__ == '__main__':
    out = sys.argv[1] if len(sys.argv) > 1 else '.'; os.makedirs(out, exist_ok=True)
    open(f'{out}/clipt-icon.svg', 'w').write(svg())
    open(f'{out}/clipt-glyph.svg', 'w').write(svg(tile=False))
    open(f'{out}/clipt-mono.svg', 'w').write(svg(tile=False, mono='currentColor'))
    render(1024).write_to_png(f'{out}/clipt-1024.png')
    for s in (16, 20, 24, 32, 40, 48, 64, 128, 256, 512):
        png(lambda n: render(n), s, f'{out}/clipt-{s}.png')
    for s in (64, 128, 256):
        png(lambda n: render(n, tile=False), s, f'{out}/clipt-glyph-{s}.png')
    ims = [Image.open(f'{out}/clipt-{s}.png').convert('RGBA') for s in (16, 20, 24, 32, 40, 48, 64, 128, 256)]
    ims[-1].save(f'{out}/clipt.ico', sizes=[i.size for i in ims], append_images=ims[:-1])
