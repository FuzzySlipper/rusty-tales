#!/usr/bin/env python3
"""Generate crisp dark-fantasy spell, action, condition, track, currency, and reticle source paintings for wizardry-art.

Exported to modules/wizardry-art/icons/ via:
  dotnet run --project src/RustyTales.Cli -- icon export modules/wizardry-art --spec modules/wizardry-art/source/icons/combat_icons.json
"""
from pathlib import Path
import math
from PIL import Image, ImageDraw, ImageFilter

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
                a = int(alpha * ((1.0 - d * d) ** 1.8))
                if a > 0:
                    px[x, y] = (rr, gg, bb, a)
    img.alpha_composite(layer)


def medallion(border_rgb, bg_rgb=(20, 15, 22)):
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([8, 8, S - 9, S - 9], radius=18, fill=bg_rgb + (245,), outline=border_rgb + (255,), width=5)
    d.rounded_rectangle([14, 14, S - 15, S - 15], radius=13, outline=(12, 9, 14, 220), width=2)
    return img


def make_firebolt():
    img = medallion((218, 108, 48), (24, 13, 16))
    glow(img, 64, 68, 46, (235, 96, 36), 175)
    d = ImageDraw.Draw(img)
    # Blazing flame tear silhouette
    d.polygon([(64, 18), (92, 54), (96, 84), (78, 106), (50, 106), (32, 84), (36, 54)], fill=(232, 76, 30, 255), outline=(42, 12, 8, 255))
    d.polygon([(64, 34), (82, 62), (80, 90), (64, 100), (48, 90), (46, 62)], fill=(255, 164, 48, 255))
    d.ellipse([50, 62, 78, 94], fill=(255, 238, 162, 255))
    img.save(OUT / "spell_firebolt.png")


def make_mend():
    img = medallion((116, 206, 136), (14, 24, 20))
    glow(img, 64, 64, 46, (96, 228, 146), 165)
    d = ImageDraw.Draw(img)
    # Radiant gothic apothecary cross / lantern sigil
    d.rectangle([52, 22, 76, 106], fill=(246, 214, 118, 255), outline=(24, 34, 24, 255), width=3)
    d.rectangle([22, 52, 106, 76], fill=(246, 214, 118, 255), outline=(24, 34, 24, 255), width=3)
    d.rectangle([56, 28, 72, 100], fill=(154, 248, 178, 255))
    d.rectangle([28, 56, 100, 72], fill=(154, 248, 178, 255))
    d.ellipse([52, 52, 76, 76], fill=(255, 250, 218, 255))
    img.save(OUT / "spell_mend.png")


def make_smite():
    img = medallion((238, 198, 92), (24, 20, 14))
    glow(img, 64, 64, 48, (255, 218, 106), 185)
    d = ImageDraw.Draw(img)
    # Divine lightning bolt + halo ring
    d.ellipse([26, 26, 102, 102], outline=(244, 194, 88, 220), width=5)
    d.polygon([(74, 16), (38, 68), (62, 68), (48, 112), (92, 56), (66, 56)], fill=(255, 242, 168, 255), outline=(56, 36, 12, 255))
    img.save(OUT / "spell_smite.png")


def make_strike():
    img = medallion((198, 142, 86), (22, 18, 24))
    glow(img, 64, 64, 44, (220, 188, 142), 110)
    d = ImageDraw.Draw(img)
    # Diagonal steel broadsword
    d.polygon([(98, 22), (106, 30), (48, 88), (36, 76)], fill=(228, 234, 244, 255), outline=(24, 22, 30, 255))
    d.line([(98, 28), (44, 82)], fill=(255, 255, 255, 245), width=3)
    # Crossguard & pommel
    d.line([(30, 66), (62, 98)], fill=(214, 162, 74, 255), width=9)
    d.line([(36, 86), (22, 102)], fill=(124, 62, 38, 255), width=8)
    d.ellipse([16, 94, 30, 108], fill=(224, 174, 82, 255), outline=(36, 22, 14, 255), width=2)
    img.save(OUT / "action_strike.png")


def make_parry():
    img = medallion((112, 178, 236), (14, 20, 32))
    glow(img, 64, 64, 46, (94, 176, 245), 145)
    d = ImageDraw.Draw(img)
    # Heater shield
    d.polygon([(30, 24), (98, 24), (96, 68), (64, 108), (32, 68)], fill=(66, 96, 142, 255), outline=(218, 234, 255, 255), width=5)
    d.polygon([(64, 30), (90, 30), (88, 66), (64, 98)], fill=(96, 138, 194, 255))
    d.line([(64, 30), (64, 98)], fill=(238, 202, 108, 255), width=4)
    d.line([(36, 56), (92, 56)], fill=(238, 202, 108, 255), width=4)
    img.save(OUT / "action_parry.png")


def make_guarding():
    img = medallion((118, 202, 255), (14, 26, 44))
    glow(img, 64, 64, 48, (108, 198, 255), 180)
    d = ImageDraw.Draw(img)
    d.polygon([(32, 24), (96, 24), (92, 70), (64, 106), (36, 70)], fill=(116, 196, 255, 255), outline=(240, 248, 255, 255), width=4)
    d.polygon([(44, 36), (84, 36), (80, 66), (64, 90), (48, 66)], fill=(30, 62, 108, 255))
    d.ellipse([54, 48, 74, 68], fill=(224, 246, 255, 255))
    img.save(OUT / "cond_guarding.png")


def make_track_hp():
    img = medallion((224, 72, 64), (28, 12, 14))
    glow(img, 64, 68, 42, (238, 68, 62), 160)
    d = ImageDraw.Draw(img)
    d.ellipse([30, 34, 68, 72], fill=(232, 56, 54, 255))
    d.ellipse([60, 34, 98, 72], fill=(232, 56, 54, 255))
    d.polygon([(32, 58), (96, 58), (64, 104)], fill=(232, 56, 54, 255))
    d.ellipse([42, 42, 56, 56], fill=(255, 196, 188, 220))
    img.save(OUT / "track_hp.png")


def make_track_mp():
    img = medallion((94, 162, 244), (12, 18, 32))
    glow(img, 64, 64, 44, (84, 158, 255), 165)
    d = ImageDraw.Draw(img)
    d.polygon([(64, 18), (94, 64), (64, 110), (34, 64)], fill=(76, 152, 248, 255), outline=(220, 242, 255, 255), width=4)
    d.polygon([(64, 28), (82, 64), (64, 96)], fill=(148, 212, 255, 255))
    img.save(OUT / "track_mp.png")


def make_curr_gold():
    img = medallion((236, 184, 66), (26, 20, 12))
    glow(img, 64, 64, 44, (244, 196, 74), 150)
    d = ImageDraw.Draw(img)
    d.ellipse([24, 24, 104, 104], fill=(238, 184, 58, 255), outline=(255, 236, 148, 255), width=5)
    d.ellipse([36, 36, 92, 92], outline=(146, 98, 22, 255), width=4)
    d.polygon([(64, 42), (76, 64), (64, 86), (52, 64)], fill=(255, 238, 162, 255))
    img.save(OUT / "curr_gold.png")


def make_reticle():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    glow(img, 64, 64, 54, (240, 86, 56), 95)
    d = ImageDraw.Draw(img)
    # Ornate gothic crimson-gold diamond crosshair with open center
    pts = [(64, 10), (118, 64), (64, 118), (10, 64)]
    d.polygon(pts, outline=(255, 96, 72, 245), width=5)
    d.ellipse([24, 24, 104, 104], outline=(244, 194, 96, 235), width=4)
    # Four inward spear ticks
    for (x0, y0, x1, y1) in [(64, 4, 64, 34), (64, 94, 64, 124), (4, 64, 34, 64), (94, 64, 124, 64)]:
        d.line([(x0, y0), (x1, y1)], fill=(255, 222, 134, 255), width=5)
    img.save(OUT / "reticle_grimoire.png")


if __name__ == "__main__":
    make_firebolt()
    make_mend()
    make_smite()
    make_strike()
    make_parry()
    make_guarding()
    make_track_hp()
    make_track_mp()
    make_curr_gold()
    make_reticle()
    print(f"Generated 10 gothic source icon paintings in {OUT}")
