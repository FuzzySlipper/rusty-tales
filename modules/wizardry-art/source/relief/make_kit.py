"""Writes the crypt's voxel kit, crypt_relief.json, and the pictures its timber and iron wear.

Thirty-two cubes are a cell of three metres, so a cube is a hand wide. Stone, flags and vault keep the pack's
painted pictures; the timber and the iron take their colours from its painted door. Run it from anywhere:
    python3 modules/wizardry-art/source/relief/make_kit.py
"""
import json
from pathlib import Path

import numpy as np
from PIL import Image

from draw import Piece

MODULE = Path(__file__).resolve().parents[2]
CELL = 32

pieces = {}


def piece(name, wide, high):
    pieces[name] = Piece(wide, high)
    return pieces[name]


# ---- along the walls ----

plinth = piece("plinth", 11, 5)
plinth.put(0, 0, 0, 10, 4, 2, "main").put(0, 4, 0, 10, 1, 1, "main").put(10, 0, 0, 1, 4, 1, "main")

tie = piece("tie", 16, 5)
tie.put(0, 1, 0, 16, 4, 3, "beam").put(0, 0, 0, 16, 1, 2, "beam").set(3, 3, 3, "iron")

# ---- between the bays, and at corners ----

oak = piece("oak", 12, 26)
oak.put(4, 0, 0, 4, 26, 3, "post")
for step in range(5):
    oak.put(3 - step, 16 + step, 0, 1, 10 - step, 2, "post").put(8 + step, 16 + step, 0, 1, 10 - step, 2, "post")
    oak.clear(3 - step, 20 + step, 1, 6).clear(8 + step, 20 + step, 1, 6)
oak.put(3, 0, 0, 6, 3, 4, "main").put(3, 3, 0, 6, 1, 3, "main")
oak.put(4, 13, 0, 4, 1, 4, "iron")
oak.grows(rows=(5, 10))

corner = piece("corner", 3, 3)
corner.put(0, 0, 0, 3, 3, 1, "post").put(0, 0, 1, 2, 3, 1, "post").grows(rows=(0, 2))

quoin = piece("quoin", 7, 10)
quoin.put(0, 0, 0, 7, 4, 1, "main").put(0, 5, 0, 4, 4, 1, "main").grows(rows=(0, 9))

# ---- set into the walls ----


def skull(p, u, v, n):
    """Three cubes a side with two eyes, over a jaw that is set back; its brow is at n."""
    p.put(u, v + 1, n - 2, 3, 3, 3, "bone").put(u, v, n - 2, 3, 1, 2, "bone")
    p.set(u, v + 2, n, "dark")
    p.set(u + 2, v + 2, n, "dark")


def shelf(p, v, lies):
    """A burial shelf six cubes deep with stone about it, and on it who was laid there."""
    p.sink(2, v + 2, 16, 6, 6, "dark", "main")
    p.put(0, v, 0, 20, 2, 2, "main").put(1, v + 8, 0, 18, 1, 1, "main")
    if lies == "skulls":
        for u, n in ((3, -2), (7, -1), (11, -3), (15, -1)):
            skull(p, u, v + 2, n)
    else:
        skull(p, 3, v + 2, -2)
        p.put(7, v + 2, -4, 5, 2, 3, "bone").put(12, v + 2, -2, 5, 1, 1, "bone").put(12, v + 2, -4, 5, 1, 1, "bone")
        for rib in (8, 10):
            p.put(rib, v + 4, -4, 1, 1, 3, "bone")


graves = piece("graves", 20, 21)
shelf(graves, 0, "bones")
shelf(graves, 11, "skulls")

grave = piece("grave", 20, 9)
shelf(grave, 0, "bones")

torch = piece("torch", 5, 15)
torch.put(1, 0, 0, 3, 7, 1, "iron").put(2, 2, 1, 1, 1, 3, "iron")
torch.put(2, 1, 3, 1, 5, 1, "post").put(1, 6, 2, 3, 1, 3, "iron")
torch.put(1, 7, 2, 3, 2, 3, "flame").put(1, 9, 3, 2, 1, 2, "flame").put(2, 9, 2, 1, 1, 2, "flame").put(2, 10, 3, 1, 2, 1, "flame")
torch.shines(2, 8, "#ff9e42", 7, 2.2, mode="flicker", speed=2, min_intensity=0.8, shadows=True, out=8)

# ---- doorways ----

frame = piece("frame", 12, 12)
frame.put(0, 0, 0, 4, 12, 2, "post").put(8, 0, 0, 4, 12, 2, "post").put(0, 7, 0, 12, 5, 3, "beam")
frame.set(1, 9, 3, "iron")
frame.set(10, 9, 3, "iron")
frame.grows(columns=(4, 7), rows=(0, 6))

lintel = piece("lintel", 16, 5)
lintel.put(0, 0, 0, 16, 5, 2, "beam").set(3, 2, 2, "iron")

# Boards on both sides of a door two cubes thick, held by two straps, with a ring to pull.
leaf = piece("leaf", 24, 24)
for u in range(0, 24, 4):
    leaf.put(u, 0, 0, 3, 24, 1, "post")
for v in (3, 18):
    leaf.put(0, v, 0, 22, 2, 1, "iron")
leaf.rim(18, 9, 0, 3, 4, 1, 1, "iron")

# ---- floors and ceilings, seen from above ----

slab = piece("slab", CELL, CELL)
slab.put(9, 4, 0, 14, 24, 1, "stone").put(10, 5, 1, 12, 22, 1, "stone")
slab.put(15, 9, 1, 2, 14, 1, None).put(12, 17, 1, 8, 2, 1, None)
for place in [p for p, stuff in slab.cubes.items() if stuff is None]:
    del slab.cubes[place]

rafters = piece("rafters", CELL, CELL)
for v in (4, 20):
    rafters.put(0, v, 0, CELL, 4, 4, "beam")

struts = piece("struts", CELL, CELL)
for v in (4, 20):
    struts.put(0, v, 0, CELL, 4, 4, "beam")
struts.put(13, 0, 0, 6, CELL, 3, "beam")

DOORWAY = {"frame": "frame", "lip": "lintel", "leaf": "leaf"}
CEILING = {"rows": ["r"], "tiles": {"r": [{"piece": "rafters"}]}}

styles = {
    "gallery": {
        "bands": [{"id": "plinth", "piece": "plinth"}, {"id": "tie", "piece": "tie", "at": -5}],
        "bay": 1, "rib": "oak", "post": "corner", "edge": "quoin",
        "inserts": [
            {"piece": "graves", "every": 2, "over": "plinth"},
            {"piece": "grave", "every": 3, "over": "plinth", "stand": "bottom"},
            {"piece": "torch", "every": 2.5, "over": "plinth"},
        ],
        "doorway": DOORWAY,
        "ceiling": CEILING,
    },
    "vault": {
        "bands": [{"id": "plinth", "piece": "plinth"}, {"id": "tie", "piece": "tie", "at": -5}],
        "post": "corner", "edge": "quoin",
        "inserts": [{"piece": "torch", "every": 1, "over": "plinth"}],
        "doorway": DOORWAY,
        "floor": {"rows": ["   ", " s ", "   "], "tiles": {"s": [{"piece": "slab"}]}},
        "ceiling": {"rows": ["r", "s", "r"], "tiles": {"r": [{"piece": "rafters"}], "s": [{"piece": "struts"}]}},
    },
}

kit = {
    "type": "voxel_kit", "id": "crypt_relief", "name": "Timbered crypt", "surfaces": "catacomb_surfaces", "resolution": CELL,
    "materials": {"beam": "timber", "post": "timber_upright", "dark": "soot"},
    "pieces": {name: drawn.json() for name, drawn in pieces.items()},
    "styles": styles,
}


# ---- the pictures ----


def smooth(rng, high, wide, down, across, layers=4):
    """Tileable noise from 0 to 1, `down` by `across` swells a picture."""
    total, weight = np.zeros((high, wide)), 1.0
    for _ in range(layers):
        down, across = min(down, high), min(across, wide)
        grid = rng.random((down, across))
        y, x = np.arange(high) * down / high, np.arange(wide) * across / wide
        row, column = y.astype(int), x.astype(int)
        v, u = (y - row)[:, None], (x - column)[None, :]
        u, v = u * u * (3 - 2 * u), v * v * (3 - 2 * v)
        below, right = (row + 1) % down, (column + 1) % across
        total += weight * ((grid[row][:, column] * (1 - u) + grid[row][:, right] * u) * (1 - v)
                           + (grid[below][:, column] * (1 - u) + grid[below][:, right] * u) * v)
        down, across, weight = down * 2, across * 2, weight * 0.5
    return (total - total.min()) / (total.max() - total.min())


def toned(share, tones):
    """A picture in a few flat tones, as the pack's paintings are."""
    steps = np.clip((share * len(tones)).astype(int), 0, len(tones) - 1)
    return np.array(tones, np.uint8)[steps]


def timber():
    """Oak along the picture's height: long grain, dark checks, and a few knots."""
    rng, size = np.random.default_rng(1346), 128
    grain = 0.6 * smooth(rng, size, size, 2, 26, 3) + 0.25 * smooth(rng, size, size, 5, 64, 2) + 0.15 * smooth(rng, size, size, 5, 5)
    picture = toned(grain, [(43, 26, 34), (66, 38, 38), (96, 53, 42), (122, 69, 45), (147, 87, 50), (168, 107, 62)])
    checks = np.abs(smooth(rng, size, size, 2, 14, 3) - 0.5) < 0.012
    picture[checks] = (28, 18, 28)
    return picture


def iron():
    """Forged iron: hammered facets, and rust where water stood."""
    rng, size = np.random.default_rng(2346), 64
    picture = toned(0.7 * smooth(rng, size, size, 12, 12, 2) + 0.3 * rng.random((size, size)), [(40, 39, 58), (56, 55, 78), (76, 75, 102), (101, 100, 129)])
    picture[smooth(rng, size, size, 5, 5) > 0.72] = (104, 62, 48)
    return picture


def save(name, picture):
    Image.fromarray(picture, "RGB").convert("RGBA").save(MODULE / "surfaces" / f"{name}.png", optimize=True)


def written(value, depth=0):
    """JSON with a piece's rows under each other and every small thing on one line."""
    flat = json.dumps(value)
    if len(flat) < 150 and not (isinstance(value, dict) and "rows" in value and "legend" in value):
        return flat
    pad, end = "  " * (depth + 1), "  " * depth
    if isinstance(value, dict):
        return "{\n" + ",\n".join(f"{pad}{json.dumps(k)}: {written(v, depth + 1)}" for k, v in value.items()) + f"\n{end}}}"
    return "[\n" + ",\n".join(pad + written(v, depth + 1) for v in value) + f"\n{end}]"


if __name__ == "__main__":
    grown = timber()
    save("catacomb_timber_upright", grown)
    save("catacomb_timber", grown.transpose(1, 0, 2))
    save("catacomb_iron", iron())
    out = MODULE / "crypt_relief.json"
    out.write_text(written([kit]) + "\n")
    print(f"{out.name}: {len(pieces)} pieces, {len(styles)} styles, {out.stat().st_size // 1024} KiB")
