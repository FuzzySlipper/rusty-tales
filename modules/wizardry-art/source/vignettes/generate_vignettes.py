#!/usr/bin/env python3
"""Generate 4 layered painterly RGBA motion-plate PNGs for wizardry-art:catacomb_intro_vignette.

Composites and grades existing wizardry-art studio art (sanctum.png vault backdrop and
dread_knight.png sprite) into 4 parallax depth planes at 640x400 8-bit RGBA:
  - catacomb_vault.png   (Layer 0: deep gothic vaulted nave & emerald braziers)
  - catacomb_mist.png    (Layer 1: swirling translucent catacomb ash-mist banks)
  - catacomb_knight.png  (Layer 2: painted Dread Knight sentinel + gothic shadow framing)
  - catacomb_glow.png    (Layer 3: additive amber torchlight & emerald volumetric shafts)
"""
from pathlib import Path
import random
from PIL import Image, ImageDraw, ImageEnhance, ImageFilter

MOD_DIR = Path(__file__).resolve().parents[2]
OUT_DIR = MOD_DIR / "vignettes"
OUT_DIR.mkdir(parents=True, exist_ok=True)
W, H = 640, 400


def radial_glow(draw_img, cx, cy, rx, ry, color_rgb, max_alpha):
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    px = layer.load()
    x0 = max(0, int(cx - rx))
    x1 = min(W, int(cx + rx + 1))
    y0 = max(0, int(cy - ry))
    y1 = min(H, int(cy + ry + 1))
    r, g, b = color_rgb
    for y in range(y0, y1):
        dy = (y - cy) / max(1.0, ry)
        for x in range(x0, x1):
            dx = (x - cx) / max(1.0, rx)
            d2 = dx * dx + dy * dy
            if d2 < 1.0:
                a = int(max_alpha * ((1.0 - d2) ** 2.1))
                if a > 0:
                    px[x, y] = (r, g, b, a)
    draw_img.alpha_composite(layer)


def build_vault():
    src = Image.open(MOD_DIR / "backdrops" / "sanctum.png").convert("RGBA")
    img = src.resize((W, H), Image.Resampling.LANCZOS)
    img = ImageEnhance.Contrast(img).enhance(1.12)
    img = ImageEnhance.Brightness(img).enhance(0.92)
    # Subtle cinematic vignette darkening around far edges
    vig = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    vpx = vig.load()
    for y in range(H):
        ny = (y / H) * 2.0 - 1.0
        for x in range(W):
            nx = (x / W) * 2.0 - 1.0
            d2 = nx * nx * 0.75 + ny * ny * 0.9
            if d2 > 0.35:
                a = int(min(175, ((d2 - 0.35) / 1.15) ** 1.4 * 175))
                vpx[x, y] = (8, 6, 12, a)
    img.alpha_composite(vig)
    img.save(OUT_DIR / "catacomb_vault.png")


def build_mist():
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    rng = random.Random(22444)
    # Drifting emerald-ash ground fog & atmospheric wisps
    for _ in range(34):
        cx = rng.uniform(-60, W + 60)
        cy = rng.uniform(H * 0.42, H * 0.96)
        rx = rng.uniform(80, 210)
        ry = rng.uniform(22, 62)
        col = (104, 158, 134) if rng.random() < 0.55 else (146, 122, 138)
        radial_glow(img, cx, cy, rx, ry, col, rng.randint(24, 54))
    img = img.filter(ImageFilter.GaussianBlur(radius=4.0))
    img.save(OUT_DIR / "catacomb_mist.png")


def build_knight():
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))

    # Extract frame 0 from the real painted dread_knight sprite sheet (203x192)
    sheet = Image.open(MOD_DIR / "sprites" / "dread_knight.png").convert("RGBA")
    frame = sheet.crop((0, 0, 203, 192))
    # Scale heroically for dramatic midground/foreground presence
    knight_w, knight_h = int(203 * 1.68), int(192 * 1.68)
    knight = frame.resize((knight_w, knight_h), Image.Resampling.LANCZOS)

    # Dramatic rim-lit contrast grade so the knight pops against the vaulted corridor
    knight = ImageEnhance.Contrast(knight).enhance(1.18)

    # Place slightly right of center looking into the vaulted corridor
    px_x = int(W * 0.58 - knight_w * 0.5)
    px_y = int(H * 0.99 - knight_h)

    # Soft ominous dark shadow & crimson rim halo behind the Dread Knight
    radial_glow(img, px_x + knight_w * 0.52, px_y + knight_h * 0.42, 118, 135, (14, 8, 18), 135)
    radial_glow(img, px_x + knight_w * 0.50, px_y + knight_h * 0.34, 88, 95, (195, 62, 36), 62)

    img.alpha_composite(knight, (px_x, px_y))

    # Soft darkened gothic arch vignette framing top/bottom/side corners
    frame_overlay = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(frame_overlay)
    d.polygon([(0, 0), (135, 0), (52, 145), (36, H), (0, H)], fill=(10, 7, 14, 175))
    d.polygon([(W, 0), (W - 105, 0), (W - 38, 160), (W - 24, H), (W, H)], fill=(10, 7, 14, 175))
    frame_overlay = frame_overlay.filter(ImageFilter.GaussianBlur(radius=9.0))
    img.alpha_composite(frame_overlay)

    img.save(OUT_DIR / "catacomb_knight.png")


def build_glow():
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    # Emerald brazier halos matching sanctum.png's left, mid, and right braziers + warm floor hearth glow
    radial_glow(img, 126, 172, 115, 115, (124, 240, 164), 108)
    radial_glow(img, 314, 198, 72, 72, (118, 232, 158), 75)
    radial_glow(img, 558, 152, 135, 135, (124, 240, 164), 112)
    radial_glow(img, 320, 325, 220, 88, (238, 138, 56), 92)

    # Diagonal volumetric shafts from the upper gothic arches
    shaft = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shaft)
    sd.polygon([(95, 0), (195, 0), (360, H), (225, H)], fill=(215, 158, 92, 34))
    sd.polygon([(475, 0), (565, 0), (420, H), (315, H)], fill=(116, 230, 162, 28))
    shaft = shaft.filter(ImageFilter.GaussianBlur(radius=16))
    img.alpha_composite(shaft)

    img.save(OUT_DIR / "catacomb_glow.png")


if __name__ == "__main__":
    build_vault()
    build_mist()
    build_knight()
    build_glow()
    print(f"Generated 4 painterly vignette layers in {OUT_DIR}")
