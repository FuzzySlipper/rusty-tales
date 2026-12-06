#!/usr/bin/env python3
"""Generate painterly combat FX decals and slash billboard textures for wizardry-art."""
import math
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

OUT = Path(__file__).resolve().parents[2] / "fx"
OUT.mkdir(parents=True, exist_ok=True)


def make_scorch_mark(size: int = 128) -> Image.Image:
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = img.load()
    cx = cy = size / 2.0
    for y in range(size):
        for x in range(size):
            dx = (x - cx) / (size * 0.45)
            dy = (y - cy) / (size * 0.45)
            r = math.hypot(dx, dy)
            ang = math.atan2(dy, dx)
            jag = 0.14 * math.sin(ang * 7 + 0.5) + 0.08 * math.cos(ang * 11 - 0.3)
            rn = r + jag
            if rn < 1.0:
                edge = max(0.0, 1.0 - rn)
                ember = max(0.0, 1.0 - (r / 0.52))
                cr = int(min(255, 28 + ember * 220))
                cg = int(min(255, 18 + (ember ** 1.6) * 120))
                cb = int(min(255, 16 + (ember ** 2.6) * 35))
                ca = int(min(255, (edge ** 0.7) * 230))
                px[x, y] = (cr, cg, cb, ca)
    return img.filter(ImageFilter.GaussianBlur(1.0))


def make_radiant_sigil(size: int = 128) -> Image.Image:
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    cx = cy = size // 2
    # Outer golden ring + 8-point starburst rune
    d.ellipse([14, 14, size - 14, size - 14], outline=(255, 224, 128, 220), width=4)
    d.ellipse([28, 28, size - 28, size - 28], outline=(255, 240, 180, 175), width=2)
    for k in range(8):
        ang = k * math.pi / 4.0
        r_in = 16 if k % 2 == 0 else 24
        r_out = 54 if k % 2 == 0 else 44
        d.line(
            [
                cx + math.cos(ang) * r_in,
                cy + math.sin(ang) * r_in,
                cx + math.cos(ang) * r_out,
                cy + math.sin(ang) * r_out,
            ],
            fill=(255, 245, 200, 230),
            width=3,
        )
    d.ellipse([cx - 10, cy - 10, cx + 10, cy + 10], fill=(255, 250, 220, 235))
    return img.filter(ImageFilter.GaussianBlur(0.8))


def make_melee_slash(size: int = 128) -> Image.Image:
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = img.load()
    cx = cy = size / 2.0
    for y in range(size):
        for x in range(size):
            # Sweeping diagonal crescent arc
            nx = (x - cx) / (size * 0.45)
            ny = (y - cy) / (size * 0.45)
            r = math.hypot(nx - 0.15, ny + 0.10)
            ang = math.atan2(ny + 0.10, nx - 0.15)
            # Arc spanning roughly from -2.4 to -0.35 radians
            if -2.55 <= ang <= -0.25:
                t = (ang + 2.55) / 2.30
                taper = math.sin(t * math.pi)
                band = abs(r - 0.72)
                width = 0.16 * taper
                if band < width:
                    k = 1.0 - (band / max(width, 1e-4))
                    core = k ** 0.7
                    cr = int(min(255, 220 + 35 * core))
                    cg = int(min(255, 235 + 20 * core))
                    cb = 255
                    ca = int(min(255, core * taper * 255))
                    px[x, y] = (cr, cg, cb, ca)
    return img.filter(ImageFilter.GaussianBlur(0.7))


if __name__ == "__main__":
    make_scorch_mark().save(OUT / "scorch_mark.png")
    make_radiant_sigil().save(OUT / "radiant_sigil.png")
    make_melee_slash().save(OUT / "melee_slash.png")
    print(f"Wrote 3 combat FX textures to {OUT}")
