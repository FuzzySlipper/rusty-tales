"""Cuts the voxel surfaces out of the catacomb wall set (walls/catacomb.png).

Run from the module directory: python3 source/surfaces/crop.py
"""
from PIL import Image

wall_set = Image.open("walls/catacomb.png")
crops = {
    "catacomb_stone": (0, 0, 128, 128),     # the wall region, which tiles both ways
    "catacomb_flags": (256, 0, 384, 128),   # the floor region
    "catacomb_vault": (384, 0, 512, 128),   # the ceiling region
    "catacomb_planks": (174, 36, 216, 108), # the door's planks and hinges, inside the door region's arch
}
for name, box in crops.items():
    wall_set.crop(box).save(f"surfaces/{name}.png")
