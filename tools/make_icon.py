"""Generates assets/app.ico (multi-size, PNG-compressed 256) - a midnight-gradient
rounded square with a 2x2 launchpad grid."""
import os
from PIL import Image, ImageDraw, ImageFilter

S = 1024
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

# diagonal gradient
grad = Image.new("RGBA", (S, S))
gp = grad.load()
c0 = (38, 44, 130)
c1 = (150, 40, 120)
c2 = (255, 92, 70)
for y in range(S):
    for x in range(S):
        t = (x + y) / (2.0 * S)
        if t < 0.55:
            k = t / 0.55
            col = tuple(int(c0[i] + (c1[i] - c0[i]) * k) for i in range(3))
        else:
            k = (t - 0.55) / 0.45
            col = tuple(int(c1[i] + (c2[i] - c1[i]) * k) for i in range(3))
        gp[x, y] = col + (255,)
grad = grad.resize((256, 256), Image.LANCZOS)

mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([32, 32, S - 32, S - 32], radius=230, fill=255)
mask = mask.resize((256, 256), Image.LANCZOS)

base = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
shade = grad.resize((256, 256), Image.LANCZOS)
base.paste(shade, (0, 0), mask)

d = ImageDraw.Draw(base)
white = (255, 255, 255, 245)
# 2x2 grid of rounded tiles
tile, gap = 76, 26
start = (256 - (tile * 2 + gap)) // 2
for r in range(2):
    for c in range(2):
        x = start + c * (tile + gap)
        y = start + r * (tile + gap)
        d.rounded_rectangle([x, y, x + tile, y + tile], radius=22, fill=white)
# inner cut-outs to make it look like app tiles (rounded square glyphs)
cut = (0, 0, 0, 0)
for r in range(2):
    for c in range(2):
        x = start + c * (tile + gap)
        y = start + r * (tile + gap)
        d.rounded_rectangle([x + 18, y + 18, x + tile - 18, y + tile - 18], radius=12, fill=(255, 255, 255, 0))

# soft top highlight
hi = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
ImageDraw.Draw(hi).ellipse([-60, -170, 316, 120], fill=(255, 255, 255, 38))
hi.putalpha(Image.composite(hi.getchannel("A"), Image.new("L", (256, 256), 0), mask))
base = Image.alpha_composite(base, hi)

os.makedirs("assets", exist_ok=True)
base.save("assets/app-256.png")
base.save("assets/app.ico", format="ICO", sizes=[(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)])
print("icon written")
