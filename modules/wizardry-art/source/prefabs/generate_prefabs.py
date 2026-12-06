#!/usr/bin/env python3
"""Generate painterly multi-state world prop prefab sprites for wizardry-art."""
import math
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

OUT = Path(__file__).resolve().parents[2] / "prefabs"
OUT.mkdir(parents=True, exist_ok=True)


def draw_brazier_base(d: ImageDraw.ImageDraw, lit: bool) -> None:
    iron_dark = (34, 34, 40, 255)
    iron_mid = (62, 64, 74, 255)
    iron_hi = (120, 100, 82, 255) if lit else (92, 96, 108, 255)
    # Tripod legs
    d.polygon([(46, 86), (52, 86), (40, 124), (32, 124)], fill=iron_dark, outline=(18, 18, 22, 255))
    d.polygon([(76, 86), (82, 86), (96, 124), (88, 124)], fill=iron_dark, outline=(18, 18, 22, 255))
    d.polygon([(60, 88), (68, 88), (66, 125), (62, 125)], fill=iron_mid, outline=(18, 18, 22, 255))
    # Cross ring brace
    d.rectangle([42, 104, 86, 109], fill=iron_mid, outline=(18, 18, 22, 255))
    # Iron bowl
    d.polygon([(26, 62), (102, 62), (86, 90), (42, 90)], fill=iron_dark, outline=(18, 18, 22, 255))
    d.polygon([(34, 65), (94, 65), (82, 86), (46, 86)], fill=iron_mid)
    # Rim & rivets
    d.rectangle([22, 58, 106, 65], fill=iron_hi, outline=(18, 18, 22, 255))
    for rx in (32, 48, 64, 80, 96):
        d.ellipse([rx - 2, 60, rx + 2, 64], fill=(210, 175, 115, 255) if lit else (130, 134, 146, 255))


def make_brazier(lit: bool) -> Image.Image:
    img = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    if lit:
        # Warm fire glow behind flames
        glow = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
        gd = ImageDraw.Draw(glow)
        gd.ellipse([20, 6, 108, 86], fill=(255, 145, 36, 145))
        glow = glow.filter(ImageFilter.GaussianBlur(10))
        img = Image.alpha_composite(img, glow)
        d = ImageDraw.Draw(img)
        # Layered painterly tongues of flame
        d.polygon([(36, 60), (48, 26), (58, 42), (65, 12), (76, 38), (86, 24), (92, 60)], fill=(235, 92, 22, 255))
        d.polygon([(44, 60), (54, 34), (64, 22), (74, 36), (84, 60)], fill=(255, 178, 46, 255))
        d.polygon([(52, 60), (64, 34), (76, 60)], fill=(255, 244, 180, 255))
        # Hot embers mound
        d.ellipse([32, 52, 96, 66], fill=(255, 120, 32, 255))
    else:
        # Cold ash & dark charcoal mound
        d.ellipse([34, 53, 94, 65], fill=(66, 68, 74, 255))
        d.ellipse([44, 51, 84, 61], fill=(92, 94, 100, 255))
    draw_brazier_base(d, lit)
    return img


def make_shrine(blessed: bool) -> Image.Image:
    img = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
    if blessed:
        glow = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
        gd = ImageDraw.Draw(glow)
        gd.ellipse([18, 6, 110, 98], fill=(92, 200, 255, 150))
        gd.ellipse([34, 18, 94, 78], fill=(255, 228, 120, 150))
        glow = glow.filter(ImageFilter.GaussianBlur(10))
        img = Image.alpha_composite(img, glow)

    d = ImageDraw.Draw(img)
    stone_dark = (42, 44, 54, 255)
    stone_mid = (72, 76, 88, 255)
    stone_hi = (118, 132, 152, 255) if blessed else (92, 96, 108, 255)

    # Stepped obsidian altar base
    d.rectangle([24, 112, 104, 125], fill=stone_dark, outline=(18, 18, 24, 255))
    d.rectangle([32, 98, 96, 114], fill=stone_mid, outline=(18, 18, 24, 255))
    # Pillar shaft
    d.rectangle([42, 56, 86, 100], fill=stone_dark, outline=(18, 18, 24, 255))
    d.rectangle([48, 60, 80, 96], fill=stone_mid)
    # Altar capital
    d.polygon([(30, 56), (98, 56), (90, 46), (38, 46)], fill=stone_hi, outline=(18, 18, 24, 255))

    # Reliquary crystal & gothic arch
    if blessed:
        # Glowing emerald-sapphire crystal + gold halo
        d.ellipse([40, 14, 88, 62], outline=(255, 224, 112, 230), width=3)
        d.polygon([(64, 14), (78, 34), (64, 50), (50, 34)], fill=(96, 228, 255, 255), outline=(220, 250, 255, 255))
        d.polygon([(64, 20), (72, 34), (64, 44), (56, 34)], fill=(235, 255, 255, 255))
        # Lit carved runes on pillar
        d.line([(64, 66), (64, 90)], fill=(120, 236, 255, 255), width=3)
        d.line([(54, 76), (74, 76)], fill=(255, 226, 128, 255), width=3)
    else:
        # Dark unlit crystal & dim carved sigil
        d.polygon([(64, 18), (76, 35), (64, 49), (52, 35)], fill=(54, 62, 74, 255), outline=(26, 30, 38, 255))
        d.line([(64, 66), (64, 90)], fill=(48, 52, 62, 255), width=3)
        d.line([(54, 76), (74, 76)], fill=(48, 52, 62, 255), width=3)

    return img


if __name__ == "__main__":
    make_brazier(lit=False).save(OUT / "brazier_unlit.png")
    make_brazier(lit=True).save(OUT / "brazier_lit.png")
    make_shrine(blessed=False).save(OUT / "shrine_dormant.png")
    make_shrine(blessed=True).save(OUT / "shrine_blessed.png")
    print(f"Wrote 4 prefab state sprites to {OUT}")
