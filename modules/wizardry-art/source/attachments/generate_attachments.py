#!/usr/bin/env python3
"""Generate painterly RGBA weapon/shield attachment PNGs and a static 3D sword GLB
for modules/wizardry-art/attachments/.

Run from the repository root:
    python3 modules/wizardry-art/source/attachments/generate_attachments.py
"""
from __future__ import annotations

import json
import math
import os
import struct
from PIL import Image, ImageDraw, ImageFilter

OUT_DIR = os.path.normpath(os.path.join(os.path.dirname(__file__), "..", "..", "attachments"))


def make_broadsword() -> Image.Image:
    # 256x256 supersampled then downsampled to 128x128 for crisp painted look.
    im = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    # Grip (bottom around y=195..238, pivot near y=200 -> v ~ 0.22 from bottom)
    d.rounded_rectangle([118, 192, 138, 236], radius=4, fill=(72, 42, 26, 255), outline=(28, 16, 12, 255), width=3)
    for y in range(198, 234, 8):
        d.line([(119, y), (137, y + 3)], fill=(110, 68, 40, 255), width=2)
    # Gold pommel + ruby
    d.ellipse([112, 228, 144, 252], fill=(208, 162, 68, 255), outline=(42, 28, 14, 255), width=3)
    d.ellipse([121, 235, 135, 246], fill=(195, 36, 44, 255))
    # Blade (dark outline, steel bevel left/right, bright fuller)
    blade = [(128, 14), (144, 48), (141, 184), (115, 184), (112, 48)]
    d.polygon(blade, fill=(168, 180, 196, 255), outline=(24, 26, 34, 255), width=4)
    # Left light bevel & right shadow bevel
    d.polygon([(128, 20), (128, 182), (116, 182), (114, 49)], fill=(224, 232, 244, 255))
    d.polygon([(128, 20), (142, 49), (139, 182), (128, 182)], fill=(126, 138, 156, 255))
    d.line([(128, 36), (128, 178)], fill=(80, 90, 108, 255), width=3)
    d.line([(125, 36), (125, 178)], fill=(246, 250, 255, 255), width=2)
    # Gothic crossguard
    guard = [(78, 180), (104, 174), (152, 174), (178, 180), (168, 194), (88, 194)]
    d.polygon(guard, fill=(214, 168, 72, 255), outline=(42, 28, 14, 255), width=3)
    d.line([(92, 181), (164, 181)], fill=(252, 226, 142, 255), width=3)
    return im.resize((128, 128), Image.Resampling.LANCZOS)


def make_sanctified_mace() -> Image.Image:
    im = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    # Subtle golden halo behind mace head
    glow = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse([72, 22, 184, 134], fill=(255, 210, 88, 140))
    glow = glow.filter(ImageFilter.GaussianBlur(14))
    im.alpha_composite(glow)
    d = ImageDraw.Draw(im)
    # Haft
    d.rounded_rectangle([119, 98, 137, 240], radius=5, fill=(98, 60, 34, 255), outline=(30, 18, 12, 255), width=3)
    d.line([(124, 102), (124, 236)], fill=(142, 92, 54, 255), width=3)
    # Grip bands & pommel
    for y in (188, 206, 224):
        d.rectangle([117, y, 139, y + 6], fill=(220, 174, 68, 255), outline=(44, 30, 12, 255), width=2)
    d.ellipse([115, 232, 141, 250], fill=(224, 180, 74, 255), outline=(44, 30, 12, 255), width=3)
    # Flanged golden mace head
    for angle_deg in (-65, -30, 0, 30, 65):
        rad = math.radians(angle_deg)
        cx, cy = 128, 76
        dx, dy = math.sin(rad), -math.cos(rad)
        px, py = -dy, dx
        poly = [
            (cx + px * 10, cy + py * 10),
            (cx + dx * 48 + px * 5, cy + dy * 48 + py * 5),
            (cx + dx * 58, cy + dy * 58),
            (cx + dx * 48 - px * 5, cy + dy * 48 - py * 5),
            (cx - px * 10, cy - py * 10),
        ]
        d.polygon(poly, fill=(236, 190, 72, 255), outline=(56, 36, 14, 255), width=3)
    # Central radiant core
    d.ellipse([100, 48, 156, 104], fill=(244, 204, 92, 255), outline=(56, 36, 14, 255), width=4)
    d.ellipse([112, 60, 144, 92], fill=(255, 248, 200, 255))
    return im.resize((128, 128), Image.Resampling.LANCZOS)


def make_runed_staff() -> Image.Image:
    im = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    glow = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse([80, 12, 176, 108], fill=(80, 195, 255, 165))
    glow = glow.filter(ImageFilter.GaussianBlur(14))
    im.alpha_composite(glow)
    d = ImageDraw.Draw(im)
    # Crooked darkwood staff
    d.rounded_rectangle([120, 72, 136, 246], radius=5, fill=(78, 52, 36, 255), outline=(24, 16, 12, 255), width=3)
    d.line([(124, 76), (124, 242)], fill=(122, 86, 58, 255), width=3)
    # Silver cradle prongs
    d.arc([94, 24, 162, 92], start=10, end=170, fill=(196, 210, 230, 255), width=8)
    # Glowing sapphire crystal
    gem = [(128, 16), (150, 50), (128, 82), (106, 50)]
    d.polygon(gem, fill=(92, 210, 255, 255), outline=(26, 60, 110, 255), width=3)
    d.polygon([(128, 22), (128, 76), (112, 50)], fill=(196, 245, 255, 255))
    return im.resize((128, 128), Image.Resampling.LANCZOS)


def make_stiletto() -> Image.Image:
    im = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([121, 186, 135, 230], radius=4, fill=(58, 36, 48, 255), outline=(22, 14, 18, 255), width=3)
    d.ellipse([118, 224, 138, 242], fill=(176, 186, 204, 255), outline=(28, 30, 38, 255), width=3)
    blade = [(128, 64), (138, 178), (118, 178)]
    d.polygon(blade, fill=(192, 206, 224, 255), outline=(24, 26, 36, 255), width=4)
    d.polygon([(128, 70), (128, 176), (120, 176)], fill=(238, 244, 255, 255))
    d.rounded_rectangle([98, 174, 158, 188], radius=4, fill=(166, 176, 192, 255), outline=(28, 30, 38, 255), width=3)
    return im.resize((128, 128), Image.Resampling.LANCZOS)


def make_kite_shield() -> Image.Image:
    im = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    outer = [(54, 42), (128, 26), (202, 42), (196, 138), (168, 196), (128, 232), (88, 196), (60, 138)]
    inner = [(68, 54), (128, 40), (188, 54), (183, 134), (158, 184), (128, 214), (98, 184), (73, 134)]
    # Iron rim
    d.polygon(outer, fill=(156, 166, 182, 255), outline=(22, 24, 30, 255), width=5)
    # Deep crimson/navy gothic field
    d.polygon(inner, fill=(44, 62, 114, 255), outline=(28, 34, 48, 255), width=3)
    # Right-half shade for 3D bevel
    right_inner = [(128, 40), (188, 54), (183, 134), (158, 184), (128, 214)]
    d.polygon(right_inner, fill=(30, 44, 86, 255))
    # Golden cross emblem
    d.rectangle([118, 56, 138, 194], fill=(224, 178, 72, 255), outline=(58, 38, 14, 255), width=3)
    d.rectangle([84, 96, 172, 116], fill=(224, 178, 72, 255), outline=(58, 38, 14, 255), width=3)
    # Center boss
    d.ellipse([112, 90, 144, 122], fill=(248, 212, 108, 255), outline=(58, 38, 14, 255), width=3)
    # Rivets along rim
    for rx, ry in [(64, 52), (192, 52), (66, 132), (190, 132), (96, 194), (160, 194)]:
        d.ellipse([rx - 4, ry - 4, rx + 4, ry + 4], fill=(224, 232, 244, 255), outline=(36, 40, 50, 255), width=1)
    return im.resize((128, 128), Image.Resampling.LANCZOS)


def add_box(verts: list[tuple[float, float, float]], norms: list[tuple[float, float, float]], indices: list[int],
            cx: float, cy: float, cz: float, sx: float, sy: float, sz: float) -> None:
    hx, hy, hz = sx * 0.5, sy * 0.5, sz * 0.5
    faces = [
        ((0, 0, 1), [(cx - hx, cy - hy, cz + hz), (cx + hx, cy - hy, cz + hz), (cx + hx, cy + hy, cz + hz), (cx - hx, cy + hy, cz + hz)]),
        ((0, 0, -1), [(cx + hx, cy - hy, cz - hz), (cx - hx, cy - hy, cz - hz), (cx - hx, cy + hy, cz - hz), (cx + hx, cy + hy, cz - hz)]),
        ((1, 0, 0), [(cx + hx, cy - hy, cz + hz), (cx + hx, cy - hy, cz - hz), (cx + hx, cy + hy, cz - hz), (cx + hx, cy + hy, cz + hz)]),
        ((-1, 0, 0), [(cx - hx, cy - hy, cz - hz), (cx - hx, cy - hy, cz + hz), (cx - hx, cy + hy, cz + hz), (cx - hx, cy + hy, cz - hz)]),
        ((0, 1, 0), [(cx - hx, cy + hy, cz + hz), (cx + hx, cy + hy, cz + hz), (cx + hx, cy + hy, cz - hz), (cx - hx, cy + hy, cz - hz)]),
        ((0, -1, 0), [(cx - hx, cy - hy, cz - hz), (cx + hx, cy - hy, cz - hz), (cx + hx, cy - hy, cz + hz), (cx - hx, cy - hy, cz + hz)]),
    ]
    for n, quad in faces:
        base = len(verts)
        for v in quad:
            verts.append(v)
            norms.append(n)
        indices.extend([base, base + 1, base + 2, base, base + 2, base + 3])


def write_iron_sword_glb(path: str) -> None:
    """Write a minimal valid binary glTF 2.0 (.glb) 3D sword mesh oriented along +Y from the grip at origin."""
    verts: list[tuple[float, float, float]] = []
    norms: list[tuple[float, float, float]] = []
    indices: list[int] = []
    # Grip centered at origin (-0.12..+0.08)
    add_box(verts, norms, indices, 0.0, -0.02, 0.0, 0.04, 0.20, 0.04)
    # Pommel
    add_box(verts, norms, indices, 0.0, -0.14, 0.0, 0.065, 0.05, 0.065)
    # Crossguard
    add_box(verts, norms, indices, 0.0, 0.09, 0.0, 0.24, 0.04, 0.05)
    # Blade (+0.11..+0.88)
    add_box(verts, norms, indices, 0.0, 0.49, 0.0, 0.065, 0.76, 0.022)

    pos_bytes = bytearray()
    norm_bytes = bytearray()
    idx_bytes = bytearray()
    xs = [v[0] for v in verts]
    ys = [v[1] for v in verts]
    zs = [v[2] for v in verts]
    for v in verts:
        pos_bytes.extend(struct.pack("<fff", *v))
    for n in norms:
        norm_bytes.extend(struct.pack("<fff", *n))
    for i in indices:
        idx_bytes.extend(struct.pack("<H", i))
    while len(idx_bytes) % 4 != 0:
        idx_bytes.append(0)

    pos_off = 0
    norm_off = len(pos_bytes)
    idx_off = norm_off + len(norm_bytes)
    bin_blob = bytes(pos_bytes + norm_bytes + idx_bytes)

    gltf = {
        "asset": {"version": "2.0", "generator": "rusty-tales-attachment-gen"},
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [{"mesh": 0, "name": "iron_sword"}],
        "materials": [{"name": "steel", "pbrMetallicRoughness": {"baseColorFactor": [0.78, 0.82, 0.88, 1.0], "metallicFactor": 0.75, "roughnessFactor": 0.3}}],
        "meshes": [{"name": "iron_sword", "primitives": [{"attributes": {"POSITION": 0, "NORMAL": 1}, "indices": 2, "material": 0}]}],
        "buffers": [{"byteLength": len(bin_blob)}],
        "bufferViews": [
            {"buffer": 0, "byteOffset": pos_off, "byteLength": len(pos_bytes), "target": 34962},
            {"buffer": 0, "byteOffset": norm_off, "byteLength": len(norm_bytes), "target": 34962},
            {"buffer": 0, "byteOffset": idx_off, "byteLength": len(indices) * 2, "target": 34963},
        ],
        "accessors": [
            {"bufferView": 0, "componentType": 5126, "count": len(verts), "type": "VEC3", "min": [min(xs), min(ys), min(zs)], "max": [max(xs), max(ys), max(zs)]},
            {"bufferView": 1, "componentType": 5126, "count": len(norms), "type": "VEC3"},
            {"bufferView": 2, "componentType": 5123, "count": len(indices), "type": "SCALAR"},
        ],
    }
    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4 != 0:
        json_bytes += b" "

    total_len = 12 + 8 + len(json_bytes) + 8 + len(bin_blob)
    with open(path, "wb") as f:
        f.write(struct.pack("<4sII", b"glTF", 2, total_len))
        f.write(struct.pack("<II", len(json_bytes), 0x4E4F534A))
        f.write(json_bytes)
        f.write(struct.pack("<II", len(bin_blob), 0x004E4942))
        f.write(bin_blob)


def main() -> None:
    os.makedirs(OUT_DIR, exist_ok=True)
    make_broadsword().save(os.path.join(OUT_DIR, "broadsword.png"))
    make_sanctified_mace().save(os.path.join(OUT_DIR, "sanctified_mace.png"))
    make_runed_staff().save(os.path.join(OUT_DIR, "runed_staff.png"))
    make_stiletto().save(os.path.join(OUT_DIR, "stiletto.png"))
    make_kite_shield().save(os.path.join(OUT_DIR, "kite_shield.png"))
    write_iron_sword_glb(os.path.join(OUT_DIR, "iron_sword.glb"))
    print(f"Generated 5 attachment PNGs + 1 static GLB in {OUT_DIR}")


if __name__ == "__main__":
    main()
