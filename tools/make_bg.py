"""Generates the default Launchpad background artwork (pure Pillow).
Output: assets/bg-default.jpg (1920x1080).
"""
import math
import random
from PIL import Image, ImageDraw, ImageFilter, ImageChops

W, H = 1920, 1080
random.seed(20261226)

# ---------------------------------------------------------------- sky gradient
small = Image.new("RGB", (96, 54))
px = small.load()
stops = [
    (0.00, (4, 7, 22)),
    (0.30, (10, 12, 38)),
    (0.52, (34, 16, 46)),
    (0.64, (96, 28, 48)),
    (0.72, (46, 14, 26)),
    (0.80, (8, 7, 13)),
    (1.00, (4, 4, 8)),
]
for y in range(54):
    t = y / 53.0
    a = stops[0]
    for i in range(len(stops) - 1):
        if stops[i][0] <= t <= stops[i + 1][0]:
            a = (stops[i], stops[i + 1])
            break
    (t0, c0), (t1, c1) = a
    k = (t - t0) / (t1 - t0) if t1 > t0 else 0.0
    col = tuple(int(c0[j] + (c1[j] - c0[j]) * k) for j in range(3))
    for x in range(96):
        px[x, y] = col
sky = small.resize((W, H), Image.BICUBIC)
img = sky.convert("RGB")

# ---------------------------------------------------------------- stars
star_layer = Image.new("RGB", (W, H), (0, 0, 0))
sd = ImageDraw.Draw(star_layer)
for _ in range(950):
    x = random.randint(0, W - 1)
    y = int(abs(random.gauss(0, 0.30)) * H * 0.80)
    if y > int(H * 0.66):
        continue
    b = random.randint(60, 255)
    r = 0.5 if b < 180 else 1.1
    tint = random.choice([(b, b, b), (b, int(b * 0.86), int(b * 0.78)), (int(b * 0.82), int(b * 0.9), b)])
    sd.ellipse([x - r, y - r, x + r, y + r], fill=tint)
glow_stars = star_layer.filter(ImageFilter.GaussianBlur(2.2))
img = ImageChops.add(img, star_layer)
img = ImageChops.add(img, glow_stars.point(lambda v: int(v * 0.55)))

# ---------------------------------------------------------------- moon
MX, MY, MR = 1210, 330, 235
halo_r = 620
halo = Image.new("RGB", (halo_r * 2, halo_r * 2), (0, 0, 0))
hp = halo.load()
for yy in range(halo_r * 2):
    dy = (yy - halo_r) / halo_r
    for xx in range(halo_r * 2):
        dx = (xx - halo_r) / halo_r
        d = math.sqrt(dx * dx + dy * dy)
        if d >= 1.0:
            continue
        v = (1.0 - d) ** 2.2
        hp[xx, yy] = (int(255 * v), int(52 * v), int(28 * v))
halo = halo.filter(ImageFilter.GaussianBlur(30))
halo_full = Image.new("RGB", (W, H), (0, 0, 0))
halo_full.paste(halo, (MX - halo_r, MY - halo_r))
img = ImageChops.add(img, halo_full)

moon = Image.new("RGBA", (MR * 2, MR * 2), (0, 0, 0, 0))
mp = moon.load()
for yy in range(MR * 2):
    dy = (yy - MR) / MR
    for xx in range(MR * 2):
        dx = (xx - MR) / MR
        d = math.sqrt(dx * dx + dy * dy)
        if d > 1.0:
            continue
        # centre bright orange, rim deep crimson, soft edge
        k = d ** 1.6
        r = int(255 - 70 * k)
        g = int(168 - 132 * k)
        b = int(96 - 74 * k)
        # subtle shading, light source upper-left
        sh = 0.86 + 0.14 * (1.0 - (dx * 0.5 + dy * 0.5 + 0.5))
        edge = 1.0 if d < 0.985 else max(0.0, (1.0 - d) / 0.015)
        a = int(255 * edge)
        mp[xx, yy] = (int(r * sh), int(g * sh), int(b * sh), a)

# craters / mottling
cr = Image.new("RGBA", (MR * 2, MR * 2), (0, 0, 0, 0))
cd = ImageDraw.Draw(cr)
for _ in range(46):
    ang = random.random() * math.tau
    rad = random.random() ** 0.6 * (MR - 18)
    cx = MR + math.cos(ang) * rad
    cy = MR + math.sin(ang) * rad
    rr = random.randint(6, 34)
    dark = random.random() < 0.6
    col = (120, 20, 18, 90) if dark else (255, 190, 130, 60)
    cd.ellipse([cx - rr, cy - rr * 0.8, cx + rr, cy + rr * 0.8], fill=col)
cr = cr.filter(ImageFilter.GaussianBlur(5))
mask = Image.new("L", (MR * 2, MR * 2), 0)
ImageDraw.Draw(mask).ellipse([2, 2, MR * 2 - 3, MR * 2 - 3], fill=255)
cr.putalpha(ImageChops.multiply(cr.getchannel("A"), mask))
moon = Image.alpha_composite(moon, cr)
# dark limb shading on the lower-right
limb = Image.new("RGBA", (MR * 2, MR * 2), (0, 0, 0, 0))
ld = ImageDraw.Draw(limb)
ld.ellipse([18, 18, MR * 2 - 18, MR * 2 - 18], outline=(60, 8, 12, 110), width=36)
limb = limb.filter(ImageFilter.GaussianBlur(18))
limb.putalpha(ImageChops.multiply(limb.getchannel("A"), mask))
moon = Image.alpha_composite(moon, limb)
moon = moon.filter(ImageFilter.GaussianBlur(1.2))
img.paste(moon, (MX - MR, MY - MR), moon)

# ---------------------------------------------------------------- distant hills
hill = Image.new("L", (W, H), 0)
hd = ImageDraw.Draw(hill)
pts = [(-20, 760)]
for x in range(0, W + 40, 40):
    y = (640 + 46 * math.sin(x * 0.0032 + 0.6) + 28 * math.sin(x * 0.011 + 2.1) + 14 * math.sin(x * 0.031))
    pts.append((x, y))
pts += [(W + 20, 760), (W + 20, H + 20), (-20, H + 20)]
hd.polygon(pts, fill=255)
hill = hill.filter(ImageFilter.GaussianBlur(1.2))
img.paste((9, 8, 15), (0, 0), hill)

# ---------------------------------------------------------------- tree silhouette
tree_layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
td = ImageDraw.Draw(tree_layer)
TREE_X, TREE_Y = 1250, 712
TREE_COL = (7, 6, 11, 255)


def branch(x, y, length, angle, width, depth):
    if depth <= 0 or length < 5:
        return
    x2 = x + math.cos(angle) * length
    y2 = y + math.sin(angle) * length
    td.line([(x, y), (x2, y2)], fill=TREE_COL, width=max(1, int(width)))
    r = max(0.5, width / 2.0)
    td.ellipse([x2 - r, y2 - r, x2 + r, y2 + r], fill=TREE_COL)
    n = 2 if depth > 3 else random.choice([2, 3])
    for i in range(n):
        spread = random.uniform(0.30, 0.72)
        na = angle + random.uniform(-spread, spread)
        # pull branches upward so the crown is wide and flat-ish
        na = na * 0.86 + (-math.pi / 2) * 0.14
        branch(x2, y2, length * random.uniform(0.68, 0.80), na, width * 0.66, depth - 1)


# trunk
td.polygon([(TREE_X - 16, TREE_Y + 14), (TREE_X - 9, TREE_Y - 120), (TREE_X - 4, TREE_Y - 185),
            (TREE_X + 5, TREE_Y - 185), (TREE_X + 10, TREE_Y - 110), (TREE_X + 22, TREE_Y + 14)], fill=TREE_COL)
branch(TREE_X + 1, TREE_Y - 150, 128, -math.pi / 2 - 0.08, 21, 9)
branch(TREE_X - 2, TREE_Y - 95, 108, -math.pi / 2 - 0.55, 13, 8)
branch(TREE_X + 6, TREE_Y - 110, 112, -math.pi / 2 + 0.48, 14, 8)
tree_layer = tree_layer.filter(ImageFilter.GaussianBlur(0.5))
img.paste(tree_layer, (0, 0), tree_layer)

# ---------------------------------------------------------------- meadow + grass
fg = Image.new("RGBA", (W, H), (0, 0, 0, 0))
fd = ImageDraw.Draw(fg)
fd.polygon([(-10, H + 10), (-10, 812), (W * 0.25, 790), (W * 0.5, 820), (W * 0.75, 796), (W + 10, 818), (W + 10, H + 10)],
           fill=(8, 7, 13, 255))
# grass blades
for _ in range(5200):
    x = random.randint(-10, W + 10)
    base = random.randint(800, H + 20)
    hgt = random.randint(10, 56) * (0.6 + 0.7 * (base - 800) / 280.0)
    lean = random.uniform(-0.35, 0.35)
    c = random.randint(9, 30)
    col = (c + random.randint(0, 8), c - 3 + random.randint(0, 5), c + 2, random.randint(150, 235))
    fd.line([(x, base), (x + lean * hgt, base - hgt)], fill=col, width=random.choice([1, 1, 2]))
# red wildflowers
for _ in range(520):
    x = random.randint(-10, W + 10)
    y = random.randint(835, H + 6)
    r = random.uniform(1.2, 3.6) * (0.7 + 0.8 * (y - 835) / 245.0)
    shade = random.randint(150, 235)
    fd.ellipse([x - r, y - r, x + r, y + r], fill=(shade, random.randint(20, 48), random.randint(24, 52), random.randint(170, 240)))
# flowers near the tree line adding a crimson carpet glow
glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
gd = ImageDraw.Draw(glow)
gd.ellipse([W * 0.12, 870, W * 0.88, 1040], fill=(120, 18, 26, 70))
glow = glow.filter(ImageFilter.GaussianBlur(60))
fg = Image.alpha_composite(fg, glow)
fg = fg.filter(ImageFilter.GaussianBlur(0.4))
img.paste(fg, (0, 0), fg)

# ---------------------------------------------------------------- vignette + grain
vignette = Image.new("L", (W, H), 0)
vp = vignette.load()
for yy in range(0, H, 2):
    dy = (yy - H / 2) / (H / 2)
    for xx in range(0, W, 2):
        dx = (xx - W / 2) / (W / 2)
        d = min(1.0, math.sqrt(dx * dx * 0.85 + dy * dy * 0.85))
        v = int(150 * (d ** 2.6))
        vp[xx, yy] = v
        vp[xx + 1, yy] = v
        if yy + 1 < H:
            vp[xx, yy + 1] = v
            vp[xx + 1, yy + 1] = v
img = Image.composite(Image.new("RGB", (W, H), (0, 0, 0)), img, vignette)

noise = Image.effect_noise((W, H), 14).convert("RGB")
grained = ImageChops.add(img, noise, 1.0, -128)
img = Image.blend(img, grained, 0.06)

img = img.filter(ImageFilter.GaussianBlur(0.3))
img.save("assets/bg-default.jpg", quality=88, optimize=True, progressive=True)
print("saved", img.size)
