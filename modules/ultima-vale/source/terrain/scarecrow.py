"""Renders the downs' scarecrow as an 8-view directional_stills sheet.

    blender --background --factory-startup --python scarecrow.py

Builds the scarecrow from primitives (a post and crossbar, a sack head with
a stitched face, a hat, a coat with a patch on its back, a lantern hanging
from its right hand and a crow on its left shoulder, so every side looks
different), then renders it from 8 sides into ../../sprites/scarecrow.png:
frame v is the view from v * 45 degrees clockwise (from above) around its
front, so frame 2 shows its right side, 4 its back and 6 its left. Each frame
is 256 x 384 pixels showing 2.6 metres, its ground on the bottom row.
"""

import math
import os

import bpy

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.normpath(os.path.join(HERE, "..", "..", "sprites", "scarecrow.png"))
FRAME_W, FRAME_H, SHOWN = 256, 384, 2.6
VIEWS = 8


def material(name, rgb, roughness=0.85):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    bsdf = m.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = (*rgb, 1)
    bsdf.inputs["Roughness"].default_value = roughness
    return m


def add(kind, material_, location, scale=(1, 1, 1), rotation=(0, 0, 0), **kwargs):
    getattr(bpy.ops.mesh, f"primitive_{kind}_add")(location=location, rotation=rotation, **kwargs)
    obj = bpy.context.active_object
    obj.scale = scale
    obj.data.materials.append(material_)
    obj.parent = ROOT
    bpy.ops.object.shade_smooth()
    return obj


bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene
bpy.ops.object.empty_add(location=(0, 0, 0))
ROOT = bpy.context.active_object

wood = material("wood", (0.28, 0.17, 0.08))
coat = material("coat", (0.36, 0.09, 0.06))
patch = material("patch", (0.55, 0.45, 0.22))
sack = material("sack", (0.72, 0.6, 0.4))
ink = material("ink", (0.04, 0.03, 0.03))
straw = material("straw", (0.85, 0.7, 0.25))
hat = material("hat", (0.12, 0.1, 0.08))
iron = material("iron", (0.15, 0.15, 0.16), 0.5)
flame = material("flame", (1.0, 0.75, 0.3))
flame.node_tree.nodes["Principled BSDF"].inputs["Emission Color"].default_value = (1.0, 0.6, 0.2, 1)
flame.node_tree.nodes["Principled BSDF"].inputs["Emission Strength"].default_value = 6.0
crow = material("crow", (0.03, 0.03, 0.05), 0.4)
beak = material("beak", (0.8, 0.55, 0.1))

# The figure faces -Y: its right hand is at -X, its back toward +Y.
add("cylinder", wood, (0, 0, 1.0), (0.05, 0.05, 1.0), vertices=12)
add("cylinder", wood, (0, 0, 1.58), (0.04, 0.04, 0.72), (0, math.pi / 2, 0), vertices=12)
add("cone", coat, (0, 0, 1.22), (0.34, 0.26, 0.46), vertices=16, radius1=1, radius2=0.55, depth=1)
add("cylinder", coat, (-0.38, 0, 1.58), (0.08, 0.08, 0.3), (0, math.pi / 2, 0), vertices=12)
add("cylinder", coat, (0.38, 0, 1.58), (0.08, 0.08, 0.3), (0, math.pi / 2, 0), vertices=12)
add("cube", patch, (0.05, 0.255, 1.28), (0.1, 0.02, 0.11), (0.25, 0, 0.1))
for side in (-1, 1):
    for i in range(5):
        add("cone", straw, (side * 0.72, 0.02 * (i - 2), 1.58 + 0.025 * (i - 2)), (0.03, 0.03, 0.09), (0, side * math.pi / 2 + 0.2 * (i - 2), 0), vertices=6)
for i in range(7):
    a = i / 7 * math.pi * 2
    add("cone", straw, (0.24 * math.cos(a), 0.18 * math.sin(a), 0.76), (0.03, 0.03, 0.1), (math.pi, 0, 0), vertices=6)

add("uv_sphere", sack, (0, 0, 1.88), (0.2, 0.19, 0.23), segments=24, ring_count=12)
add("uv_sphere", ink, (-0.075, -0.17, 1.93), (0.035, 0.02, 0.035), segments=12, ring_count=6)
add("uv_sphere", ink, (0.075, -0.17, 1.93), (0.035, 0.02, 0.035), segments=12, ring_count=6)
add("cube", ink, (0, -0.18, 1.8), (0.08, 0.012, 0.01))
add("cylinder", hat, (0, 0, 2.06), (0.32, 0.32, 0.015), vertices=24)
add("cone", hat, (0.02, 0, 2.2), (0.17, 0.17, 0.16), (0, 0.15, 0), vertices=16, radius1=1, radius2=0.35, depth=1.6)

# The lantern hangs from the right hand (-X).
add("cylinder", iron, (-0.68, 0, 1.43), (0.005, 0.005, 0.12), vertices=6)
add("cylinder", iron, (-0.68, 0, 1.26), (0.07, 0.07, 0.03), vertices=12)
add("uv_sphere", flame, (-0.68, 0, 1.2), (0.06, 0.06, 0.07), segments=12, ring_count=8)
add("cylinder", iron, (-0.68, 0, 1.13), (0.07, 0.07, 0.02), vertices=12)

# The crow sits on the left shoulder (+X), looking out to the side.
add("uv_sphere", crow, (0.4, 0.02, 1.72), (0.07, 0.11, 0.07), (0.3, 0, 0.4), segments=16, ring_count=8)
add("uv_sphere", crow, (0.44, -0.07, 1.79), (0.045, 0.045, 0.045), segments=12, ring_count=8)
add("cone", beak, (0.47, -0.12, 1.79), (0.015, 0.015, 0.04), (math.pi / 2 - 0.2, 0, 0.4), vertices=6)
add("cone", crow, (0.37, 0.15, 1.68), (0.05, 0.02, 0.1), (-1.1, 0, 0.4), vertices=4)

scene.render.engine = "BLENDER_EEVEE"
scene.render.film_transparent = True
scene.render.resolution_x, scene.render.resolution_y = FRAME_W, FRAME_H
scene.render.image_settings.file_format = "PNG"
scene.render.image_settings.color_mode = "RGBA"
scene.view_settings.view_transform = "Standard"
world = bpy.data.worlds.new("world")
world.use_nodes = True
world.node_tree.nodes["Background"].inputs["Color"].default_value = (0.55, 0.6, 0.7, 1)
world.node_tree.nodes["Background"].inputs["Strength"].default_value = 0.6
scene.world = world

bpy.ops.object.camera_add(location=(0, -10, SHOWN / 2), rotation=(math.pi / 2, 0, 0))
camera = bpy.context.active_object
camera.data.type = "ORTHO"
camera.data.ortho_scale = SHOWN
scene.camera = camera
bpy.ops.object.light_add(type="SUN", rotation=(math.radians(50), math.radians(-25), math.radians(-30)))
bpy.context.active_object.data.energy = 3.5

frames = []
os.makedirs(os.path.dirname(OUT), exist_ok=True)
for view in range(VIEWS):
    # Turning the figure counterclockwise (from above) shows it as a camera gone clockwise around it.
    ROOT.rotation_euler = (0, 0, math.radians(view * 360 / VIEWS))
    scene.render.filepath = os.path.join(HERE, "build", f"scarecrow_{view}.png")
    bpy.ops.render.render(write_still=True)
    frames.append(scene.render.filepath)

sheet = bpy.data.images.new("sheet", FRAME_W * VIEWS, FRAME_H, alpha=True)
pixels = [0.0] * (FRAME_W * VIEWS * FRAME_H * 4)
for view, path in enumerate(frames):
    image = bpy.data.images.load(path)
    source = list(image.pixels)
    for y in range(FRAME_H):
        row = source[y * FRAME_W * 4:(y + 1) * FRAME_W * 4]
        start = (y * FRAME_W * VIEWS + view * FRAME_W) * 4
        pixels[start:start + FRAME_W * 4] = row
sheet.pixels = pixels
sheet.filepath_raw = OUT
sheet.file_format = "PNG"
sheet.save()
