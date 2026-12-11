"""Makes the Barrow Downs terrain's runtime files from this folder.

    python3 make_downs.py

Writes, into the module (paths relative to it):
  terrain/downs_heights.png   height map: level = (R * 256 + G) / 65535
  terrain/downs_grounds.png   ground map, coloured with the grounds' keys
  terrain/grass.png, earth.png, rock.png   tiling ground textures
  plants/oak.png, pine.png, tuft.png, bush.png   upright vegetation pictures

Everything is deterministic: the same files come out every run. The
downs' area (world.json, "downs") must agree with the sizes below: a
12 x 8 cell map, 5 metres a cell, heights from 0 to HIGH metres.
"""

import math
import os
import random

from PIL import Image, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
MODULE = os.path.normpath(os.path.join(HERE, "..", ".."))

CELLS_X, CELLS_Z, CELL = 12, 8, 5.0
WIDTH, DEPTH = CELLS_X * CELL, CELLS_Z * CELL          # metres
SAMPLES_X, SAMPLES_Z = 121, 81                          # half a metre apart
HIGH = 16.0                                             # metres at level 1

GRASS = (58, 125, 44)
EARTH = (138, 106, 58)
ROCK = (140, 140, 140)

# The road: from the west gate (cell [1, 4]) winding to the barrow's door (cell [10, 3]).
ROAD = [(0.0, 22.5), (7.5, 22.5), (17.5, 25.0), (27.5, 22.0), (37.5, 18.5), (47.5, 17.5), (52.5, 17.5)]
MOUND = (52.0, 10.0, 7.0, 4.0)                          # centre x, z, radius, height


def smoothstep(a, b, x):
    t = max(0.0, min(1.0, (x - a) / (b - a)))
    return t * t * (3 - 2 * t)


class ValueNoise:
    """Smooth value noise over a fixed integer lattice, one per salt."""

    def __init__(self, salt, period):
        self.salt = salt
        self.period = period

    def __call__(self, x, z):
        fx, fz = x / self.period, z / self.period
        i, j = math.floor(fx), math.floor(fz)
        u, v = fx - i, fz - j
        u, v = u * u * (3 - 2 * u), v * v * (3 - 2 * v)
        a, b = lattice(i, j, self.salt), lattice(i + 1, j, self.salt)
        c, d = lattice(i, j + 1, self.salt), lattice(i + 1, j + 1, self.salt)
        north = a + (b - a) * u
        south = c + (d - c) * u
        return north + (south - north) * v


def lattice(i, j, salt):
    # A fixed integer hash, so the noise doesn't depend on Python's hash seed.
    h = (i * 374761393 + j * 668265263 + salt * 2147483647) & 0xFFFFFFFF
    h = ((h ^ (h >> 13)) * 1274126177) & 0xFFFFFFFF
    return ((h ^ (h >> 16)) & 0xFFFF) / 65535.0


def road_distance(x, z):
    best = 1e9
    for (ax, az), (bx, bz) in zip(ROAD, ROAD[1:]):
        dx, dz = bx - ax, bz - az
        t = max(0.0, min(1.0, ((x - ax) * dx + (z - az) * dz) / (dx * dx + dz * dz)))
        best = min(best, math.hypot(x - (ax + dx * t), z - (az + dz * t)))
    return best


def height(x, z):
    hills = ValueNoise(1, 14.0)
    fine = ValueNoise(2, 5.0)
    h = 3.0 + 2.6 * hills(x, z) + 0.6 * fine(x, z)
    h += 1.2 * math.sin(x / 9.0) * math.cos(z / 11.0)

    # A ring of high ground closes the downs in, rising toward the map's edges.
    edge = min(x, WIDTH - x, z, DEPTH - z)
    h += 6.0 * (1 - smoothstep(-6.0, 12.0, edge)) * (0.75 + 0.5 * hills(x + 40, z - 17))

    # The barrow: a round mound north-east of the road's end.
    mx, mz, radius, rise = MOUND
    r = math.hypot(x - mx, z - mz) / radius
    if r < 1.0:
        h += rise * (math.cos(r * math.pi) + 1) / 2

    # The road keeps to a gentle bed.
    d = road_distance(x, z)
    if d < 4.0:
        h = h - (h - (3.0 + 2.6 * hills(x, z))) * (1 - smoothstep(1.5, 4.0, d)) * 0.6
    return max(0.0, min(HIGH, h))


def ground(x, z, h, slope):
    if road_distance(x, z) < 1.6:
        return EARTH
    mx, mz, radius, _ = MOUND
    outcrop = ValueNoise(3, 3.5)(x, z) > 0.7
    if slope > 0.8 or h > 11.5 or (outcrop and h > 6.5) or math.hypot(x - mx, z - mz) < radius * 0.25:
        return ROCK
    return GRASS


def terrain_maps():
    heights = [[height(i * WIDTH / (SAMPLES_X - 1), j * DEPTH / (SAMPLES_Z - 1)) for i in range(SAMPLES_X)] for j in range(SAMPLES_Z)]
    hmap = Image.new("RGBA", (SAMPLES_X, SAMPLES_Z))
    gmap = Image.new("RGBA", (SAMPLES_X, SAMPLES_Z))
    step = WIDTH / (SAMPLES_X - 1)
    for j in range(SAMPLES_Z):
        for i in range(SAMPLES_X):
            h = heights[j][i]
            level = round(h / HIGH * 65535)
            hmap.putpixel((i, j), (level >> 8, level & 0xFF, level >> 8, 255))
            dx = heights[j][min(i + 1, SAMPLES_X - 1)] - heights[j][max(i - 1, 0)]
            dz = heights[min(j + 1, SAMPLES_Z - 1)][i] - heights[max(j - 1, 0)][i]
            slope = math.hypot(dx, dz) / (2 * step)
            gmap.putpixel((i, j), ground(i * step, j * step, h, slope) + (255,))
    os.makedirs(os.path.join(MODULE, "terrain"), exist_ok=True)
    hmap.save(os.path.join(MODULE, "terrain", "downs_heights.png"))
    gmap.save(os.path.join(MODULE, "terrain", "downs_grounds.png"))


def seamless(image):
    """Hides a texture's seams: toward its edges it fades into itself shifted half a tile, whose middle is the seam-free part."""
    w, h = image.size
    rolled = Image.new("RGB", (w, h))
    for dx in (-(w // 2), w - w // 2):
        for dy in (-(h // 2), h - h // 2):
            rolled.paste(image, (dx, dy))
    mask = Image.new("L", (w, h))
    for y in range(h):
        for x in range(w):
            edge = min(x, w - 1 - x, y, h - 1 - y) / (min(w, h) / 2)
            mask.putpixel((x, y), round(255 * smoothstep(0.0, 0.35, edge)))
    return Image.composite(image, rolled, mask)


def textures():
    for name in ("grass", "earth", "rock"):
        image = Image.open(os.path.join(HERE, "generated", f"{name}.jpg")).convert("RGB").resize((512, 512), Image.LANCZOS)
        seamless(image).convert("RGBA").save(os.path.join(MODULE, "terrain", f"{name}.png"))


def plants():
    """Keys out the magenta ground, crops to the plant and sizes it for the scene."""
    sizes = {"oak": 384, "pine": 384, "tuft": 128, "bush": 192}
    os.makedirs(os.path.join(MODULE, "plants"), exist_ok=True)
    for name, tall in sizes.items():
        image = Image.open(os.path.join(HERE, "generated", f"{name}.png")).convert("RGBA")
        pixels = image.load()
        for y in range(image.height):
            for x in range(image.width):
                r, g, b, _ = pixels[x, y]
                magenta = min(r, b) - g
                if magenta > 70:
                    pixels[x, y] = (0, 0, 0, 0)
                elif magenta > 25:
                    # Fringe: drop the magenta cast and fade it out.
                    pixels[x, y] = (g, g + (min(r, b) - g) // 3, g, round(255 * (70 - magenta) / 45))
        alpha = image.getchannel("A").point(lambda a: 255 if a > 128 else 0).filter(ImageFilter.MinFilter(3))
        image.putalpha(Image.composite(image.getchannel("A"), alpha, alpha))
        box = image.getchannel("A").point(lambda a: 255 if a > 16 else 0).getbbox()
        image = image.crop(box)
        scale = tall / image.height
        image = image.resize((max(1, round(image.width * scale)), tall), Image.LANCZOS)
        image.save(os.path.join(MODULE, "plants", f"{name}.png"))


if __name__ == "__main__":
    terrain_maps()
    textures()
    plants()
