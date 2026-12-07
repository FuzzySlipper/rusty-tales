#!/usr/bin/env python3
"""Generate crisp bright 16-bit/JRPG crystal spell, action, and reticle source paintings for jrpg-art.

Exported to modules/jrpg-art/icons/ via:
  dotnet run --project src/RustyTales.Cli -- icon export modules/jrpg-art
"""
from pathlib import Path
import math
from PIL import Image, ImageDraw

OUT = Path(__file__).resolve().parent / "paintings"
OUT.mkdir(parents=True, exist_ok=True)
S = 128


def glow(img, cx, cy, r, rgb, alpha):
    layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    px = layer.load()
    rr, gg, bb = rgb
    for y in range(max(0, int(cy - r)), min(S, int(cy + r + 1))):
        for x in range(max(0, int(cx - r)), min(S, int(cx + r + 1))):
            d = math.hypot(x - cx, y - cy) / max(1.0, r)
            if d < 1.0:
                a = int(alpha * ((1.0 - d * d) ** 1.7))
                if a > 0:
                    px[x, y] = (rr, gg, bb, a)
    img.alpha_composite(layer)


def crystal_badge(border_rgb, bg_rgb=(16, 34, 88)):
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([8, 8, S - 9, S - 9], radius=22, fill=bg_rgb + (248,), outline=border_rgb + (255,), width=5)
    d.rounded_rectangle([15, 15, S - 16, S - 16], radius=16, outline=(224, 240, 255, 120), width=2)
    return img


def make_flare():
    img = crystal_badge((255, 168, 72), (32, 22, 68))
    glow(img, 64, 64, 48, (255, 146, 56), 190)
    d = ImageDraw.Draw(img)
    # 8-point starburst flame
    pts = []
    for i in range(16):
        ang = i * math.pi / 8.0
        r = 46 if i % 2 == 0 else 22
        pts.append((64 + math.cos(ang) * r, 64 + math.sin(ang) * r))
    d.polygon(pts, fill=(255, 108, 48, 255), outline=(255, 232, 134, 255))
    d.ellipse([44, 44, 84, 84], fill=(255, 244, 178, 255))
    img.save(OUT / "spell_flare.png")


def make_curaga():
    img = crystal_badge((96, 242, 188), (12, 46, 62))
    glow(img, 64, 64, 46, (88, 248, 194), 185)
    d = ImageDraw.Draw(img)
    # Four-point mint crystal star
    d.polygon([(64, 16), (78, 50), (112, 64), (78, 78), (64, 112), (50, 78), (16, 64), (50, 50)],
              fill=(136, 255, 214, 255), outline=(240, 255, 250, 255))
    d.ellipse([52, 52, 76, 76], fill=(255, 255, 255, 255))
    img.save(OUT / "spell_curaga.png")


def make_radiance():
    img = crystal_badge((120, 222, 255), (14, 34, 84))
    glow(img, 64, 64, 48, (132, 228, 255), 190)
    d = ImageDraw.Draw(img)
    d.polygon([(64, 16), (96, 64), (64, 112), (32, 64)], fill=(120, 226, 255, 255), outline=(255, 244, 188, 255), width=4)
    d.polygon([(64, 30), (84, 64), (64, 98), (44, 64)], fill=(255, 248, 198, 255))
    img.save(OUT / "spell_radiance.png")


def make_attack():
    img = crystal_badge((198, 224, 255), (18, 34, 82))
    glow(img, 64, 64, 44, (142, 210, 255), 130)
    d = ImageDraw.Draw(img)
    # Gleaming azure-silver crystal saber
    d.polygon([(102, 20), (110, 28), (50, 88), (36, 74)], fill=(214, 242, 255, 255), outline=(26, 52, 112, 255))
    d.line([(102, 26), (44, 84)], fill=(255, 255, 255, 255), width=4)
    d.line([(28, 66), (62, 100)], fill=(255, 212, 94, 255), width=9)
    d.line([(36, 86), (22, 102)], fill=(54, 112, 214, 255), width=8)
    img.save(OUT / "action_attack.png")


def make_spell():
    img = crystal_badge((154, 188, 255), (22, 26, 86))
    glow(img, 64, 64, 46, (148, 172, 255), 175)
    d = ImageDraw.Draw(img)
    d.ellipse([26, 26, 102, 102], fill=(82, 134, 255, 255), outline=(232, 244, 255, 255), width=4)
    d.ellipse([40, 38, 72, 70], fill=(186, 232, 255, 255))
    d.ellipse([48, 44, 60, 56], fill=(255, 255, 255, 255))
    img.save(OUT / "action_spell.png")


def make_heal():
    img = crystal_badge((116, 244, 206), (14, 44, 72))
    glow(img, 64, 64, 44, (112, 244, 212), 160)
    d = ImageDraw.Draw(img)
    d.polygon([(34, 28), (94, 28), (82, 68), (46, 68)], fill=(255, 224, 116, 255), outline=(24, 58, 78, 255), width=3)
    d.rectangle([58, 66, 70, 96], fill=(255, 224, 116, 255))
    d.rectangle([40, 92, 88, 104], fill=(255, 224, 116, 255), outline=(24, 58, 78, 255), width=2)
    d.ellipse([48, 34, 80, 58], fill=(134, 255, 224, 255))
    img.save(OUT / "action_heal.png")


def make_reticle():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    glow(img, 64, 64, 54, (94, 224, 255), 110)
    d = ImageDraw.Draw(img)
    # Crisp JRPG cyan-gold diamond reticle with dark navy outline for high contrast
    d.polygon([(64, 10), (118, 64), (64, 118), (10, 64)], outline=(14, 24, 58, 245), width=9)
    d.polygon([(64, 12), (116, 64), (64, 116), (12, 64)], outline=(112, 236, 255, 250), width=5)
    d.polygon([(64, 24), (104, 64), (64, 104), (24, 64)], outline=(255, 218, 98, 240), width=3)
    for (x0, y0, x1, y1) in [(64, 4, 64, 28), (64, 100, 64, 124), (4, 64, 28, 64), (100, 64, 124, 64)]:
        d.line([(x0, y0), (x1, y1)], fill=(14, 24, 58, 245), width=9)
        d.line([(x0, y0), (x1, y1)], fill=(255, 234, 134, 255), width=5)
    img.save(OUT / "reticle_crystal.png")


if __name__ == "__main__":
    make_flare()
    make_curaga()
    make_radiance()
    make_attack()
    make_spell()
    make_heal()
    make_reticle()
    print(f"Generated 7 JRPG crystal source icon paintings in {OUT}")
