import sys
from PIL import Image, ImageDraw, ImageFilter
S = 1024
out = sys.argv[1]
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
# Dark rounded tile with a subtle vertical gradient.
grad = Image.new("RGBA", (S, S))
gd = ImageDraw.Draw(grad)
for y in range(S):
    t = y / S
    c = tuple(int(a + (b - a) * t) for a, b in zip((0x34, 0x36, 0x3F), (0x17, 0x18, 0x1C)))
    gd.line([(0, y), (S, y)], fill=c + (255,))
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([24, 24, S - 24, S - 24], radius=220, fill=255)
img.paste(grad, (0, 0), mask)
d = ImageDraw.Draw(img)
# White capture brackets in the corners.
m, L, w = 220, 170, 64
for (x, y, sx, sy) in [(m, m, 1, 1), (S - m, m, -1, 1), (m, S - m, 1, -1), (S - m, S - m, -1, -1)]:
    d.rounded_rectangle([min(x, x + sx * L), min(y, y + sy * w) if sy > 0 else y - w, max(x, x + sx * L), max(y, y + sy * w) if sy > 0 else y], radius=w // 2, fill=(236, 237, 241, 255))
    d.rounded_rectangle([min(x, x + sx * w) if sx > 0 else x - w, min(y, y + sy * L), max(x, x + sx * w) if sx > 0 else x, max(y, y + sy * L)], radius=w // 2, fill=(236, 237, 241, 255))
# Red record dot with a soft glow.
glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
ImageDraw.Draw(glow).ellipse([S/2 - 200, S/2 - 200, S/2 + 200, S/2 + 200], fill=(229, 72, 77, 150))
glow = glow.filter(ImageFilter.GaussianBlur(40))
img = Image.alpha_composite(img, Image.composite(glow, Image.new("RGBA", (S, S), (0,0,0,0)), mask))
d = ImageDraw.Draw(img)
r = 150
d.ellipse([S/2 - r, S/2 - r, S/2 + r, S/2 + r], fill=(229, 72, 77, 255))
img.save(out + ".png")
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
img.save(out + ".ico", sizes=[(s, s) for s in sizes])
img.resize((64, 64), Image.LANCZOS).save(out + "-64.png")
img.resize((16, 16), Image.LANCZOS).resize((64, 64), Image.NEAREST).save(out + "-16preview.png")
