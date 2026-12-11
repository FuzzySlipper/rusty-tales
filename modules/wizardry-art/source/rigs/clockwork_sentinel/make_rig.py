#!/usr/bin/env python3
"""Builds models/clockwork_sentinel.glb: an original rigged brass automaton.

Every part is a box rigidly skinned to one joint of a 17-joint humanoid
skeleton, so the model is made entirely here from numbers: no source art, no
external rig and no third-party animation. It writes a glTF 2.0 binary with
three materials (brass, dark iron, glowing core) and five clips (idle, walk,
attack, hit, die).

Run from the module directory:

    python3 source/rigs/clockwork_sentinel/make_rig.py models/clockwork_sentinel.glb

The output is the same bytes every run.
"""

import json
import math
import struct
import sys

# The figure is authored about 1.9 units tall and written scaled to about one
# unit, so attachments authored in cells hold at the size they were drawn.
S = 0.52

# name, parent, rest translation from the parent (model faces +Z, its left is +X).
JOINTS = [
    ("hips", None, (0.0, 0.95, 0.0)),
    ("spine", "hips", (0.0, 0.15, 0.0)),
    ("chest", "spine", (0.0, 0.25, 0.0)),
    ("neck", "chest", (0.0, 0.22, 0.0)),
    ("head", "neck", (0.0, 0.10, 0.0)),
    ("upper_arm_l", "chest", (0.27, 0.14, 0.0)),
    ("forearm_l", "upper_arm_l", (0.0, -0.30, 0.0)),
    ("hand_l", "forearm_l", (0.0, -0.27, 0.0)),
    ("upper_arm_r", "chest", (-0.27, 0.14, 0.0)),
    ("forearm_r", "upper_arm_r", (0.0, -0.30, 0.0)),
    ("hand_r", "forearm_r", (0.0, -0.27, 0.0)),
    ("thigh_l", "hips", (0.11, -0.05, 0.0)),
    ("shin_l", "thigh_l", (0.0, -0.42, 0.0)),
    ("foot_l", "shin_l", (0.0, -0.42, 0.0)),
    ("thigh_r", "hips", (-0.11, -0.05, 0.0)),
    ("shin_r", "thigh_r", (0.0, -0.42, 0.0)),
    ("foot_r", "shin_r", (0.0, -0.42, 0.0)),
]

# joint, centre from the joint, size, material.
BRASS, IRON, GLOW = 0, 1, 2
PARTS = [
    ("hips", (0.0, 0.02, 0.0), (0.34, 0.16, 0.20), IRON),
    ("spine", (0.0, 0.12, 0.0), (0.26, 0.22, 0.17), IRON),
    ("chest", (0.0, 0.12, 0.0), (0.48, 0.30, 0.27), BRASS),
    ("chest", (0.0, 0.13, 0.14), (0.13, 0.13, 0.02), GLOW),
    ("chest", (0.27, 0.19, 0.0), (0.14, 0.10, 0.18), IRON),
    ("chest", (-0.27, 0.19, 0.0), (0.14, 0.10, 0.18), IRON),
    ("neck", (0.0, 0.05, 0.0), (0.10, 0.10, 0.10), IRON),
    ("head", (0.0, 0.13, 0.0), (0.24, 0.26, 0.24), BRASS),
    ("head", (0.06, 0.15, 0.122), (0.05, 0.03, 0.01), GLOW),
    ("head", (-0.06, 0.15, 0.122), (0.05, 0.03, 0.01), GLOW),
    ("head", (0.0, 0.29, 0.0), (0.04, 0.06, 0.04), IRON),
    ("upper_arm_l", (0.0, -0.15, 0.0), (0.12, 0.30, 0.12), BRASS),
    ("forearm_l", (0.0, -0.13, 0.0), (0.10, 0.26, 0.10), IRON),
    ("hand_l", (0.0, -0.05, 0.0), (0.09, 0.10, 0.07), IRON),
    ("upper_arm_r", (0.0, -0.15, 0.0), (0.12, 0.30, 0.12), BRASS),
    ("forearm_r", (0.0, -0.13, 0.0), (0.10, 0.26, 0.10), IRON),
    ("hand_r", (0.0, -0.05, 0.0), (0.09, 0.10, 0.07), IRON),
    ("thigh_l", (0.0, -0.21, 0.0), (0.15, 0.42, 0.15), BRASS),
    ("shin_l", (0.0, -0.21, 0.0), (0.12, 0.42, 0.12), IRON),
    ("foot_l", (0.0, -0.03, 0.05), (0.13, 0.06, 0.24), IRON),
    ("thigh_r", (0.0, -0.21, 0.0), (0.15, 0.42, 0.15), BRASS),
    ("shin_r", (0.0, -0.21, 0.0), (0.12, 0.42, 0.12), IRON),
    ("foot_r", (0.0, -0.03, 0.05), (0.13, 0.06, 0.24), IRON),
]

MATERIALS = [
    {"name": "brass", "pbrMetallicRoughness": {"baseColorFactor": [0.72, 0.52, 0.22, 1.0], "metallicFactor": 0.75, "roughnessFactor": 0.38}},
    {"name": "iron", "pbrMetallicRoughness": {"baseColorFactor": [0.20, 0.20, 0.23, 1.0], "metallicFactor": 0.6, "roughnessFactor": 0.55}},
    {"name": "core", "pbrMetallicRoughness": {"baseColorFactor": [0.45, 0.92, 1.0, 1.0], "metallicFactor": 0.0, "roughnessFactor": 0.4}, "emissiveFactor": [0.45, 0.92, 1.0]},
]

INDEX = {name: i for i, (name, _, _) in enumerate(JOINTS)}


def rest_world(name):
    x, y, z = 0.0, 0.0, 0.0
    while name is not None:
        _, parent, t = JOINTS[INDEX[name]]
        x, y, z = x + t[0], y + t[1], z + t[2]
        name = parent
    return (x * S, y * S, z * S)


def quat(axis, degrees):
    a = math.radians(degrees) / 2
    n = math.sqrt(sum(c * c for c in axis))
    s = math.sin(a) / n
    return (axis[0] * s, axis[1] * s, axis[2] * s, math.cos(a))


def qmul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz,
    )


X, Y, Z = (1, 0, 0), (0, 1, 0), (0, 0, 1)


def euler(rx=0.0, ry=0.0, rz=0.0):
    return qmul(quat(Y, ry), qmul(quat(X, rx), quat(Z, rz)))


# Clips: name -> (keyframe times, {joint: [rotation per key]}, hips translation per key or None).
# Swinging a hanging limb forward is a negative turn about X; bending a knee is positive.
def clips():
    out = {}

    t = [0.0, 0.5, 1.0, 1.5, 2.0]
    bob = [0.0, 0.012, 0.0, 0.012, 0.0]
    out["idle"] = (t, {
        "spine": [euler(rx=v) for v in (0, 2, 0, 2, 0)],
        "head": [euler(ry=v) for v in (0, 6, 0, -6, 0)],
        "upper_arm_l": [euler(rz=v) for v in (6, 8, 6, 8, 6)],
        "upper_arm_r": [euler(rz=-v) for v in (6, 8, 6, 8, 6)],
        "forearm_l": [euler(rx=-v) for v in (8, 12, 8, 12, 8)],
        "forearm_r": [euler(rx=-v) for v in (8, 12, 8, 12, 8)],
    }, [(0.0, 0.95 * S - d * S, 0.0) for d in bob])

    t = [0.0, 0.25, 0.5, 0.75, 1.0]
    swing = [25, 0, -25, 0, 25]
    out["walk"] = (t, {
        "thigh_l": [euler(rx=-v) for v in swing],
        "thigh_r": [euler(rx=v) for v in swing],
        "shin_l": [euler(rx=v) for v in (5, 30, 5, 5, 5)],
        "shin_r": [euler(rx=v) for v in (5, 5, 5, 30, 5)],
        "upper_arm_l": [euler(rx=v * 0.8, rz=6) for v in swing],
        "upper_arm_r": [euler(rx=-v * 0.8, rz=-6) for v in swing],
        "forearm_l": [euler(rx=-15) for _ in swing],
        "forearm_r": [euler(rx=-15) for _ in swing],
        "spine": [euler(ry=v * 0.2) for v in swing],
    }, [(0.0, (0.95 - d) * S, 0.0) for d in (0.0, -0.03, 0.0, -0.03, 0.0)])

    t = [0.0, 0.3, 0.42, 0.55, 0.9]
    out["attack"] = (t, {
        "upper_arm_r": [euler(rz=-6), euler(rx=-160, rz=-10), euler(rx=-150, rz=-10), euler(rx=-25, rz=-4), euler(rz=-6)],
        "forearm_r": [euler(rx=-10), euler(rx=-40), euler(rx=-35), euler(rx=-5), euler(rx=-10)],
        "chest": [euler(), euler(ry=-20, rx=-6), euler(ry=-22, rx=-6), euler(ry=18, rx=10), euler()],
        "upper_arm_l": [euler(rz=6), euler(rx=-30, rz=14), euler(rx=-30, rz=14), euler(rx=10, rz=10), euler(rz=6)],
        "thigh_l": [euler(), euler(rx=-10), euler(rx=-10), euler(rx=-25), euler()],
    }, None)

    t = [0.0, 0.12, 0.5]
    out["hit"] = (t, {
        "chest": [euler(), euler(rx=-18, ry=8), euler()],
        "head": [euler(), euler(rx=-20), euler()],
        "upper_arm_l": [euler(rz=6), euler(rx=-20, rz=30), euler(rz=6)],
        "upper_arm_r": [euler(rz=-6), euler(rx=-20, rz=-30), euler(rz=-6)],
    }, [(0.0, 0.95 * S, 0.0), (0.0, 0.95 * S, -0.06 * S), (0.0, 0.95 * S, 0.0)])

    t = [0.0, 0.35, 0.8, 1.4]
    out["die"] = (t, {
        "hips": [euler(), euler(rx=-20), euler(rx=-70), euler(rx=-88)],
        "chest": [euler(), euler(rx=-15), euler(rx=-10), euler(rx=-5)],
        "head": [euler(), euler(rx=-25), euler(rx=10), euler(ry=20)],
        "upper_arm_l": [euler(rz=6), euler(rx=-90, rz=40), euler(rx=-140, rz=60), euler(rx=-170, rz=70)],
        "upper_arm_r": [euler(rz=-6), euler(rx=-90, rz=-40), euler(rx=-140, rz=-60), euler(rx=-170, rz=-70)],
        "thigh_l": [euler(), euler(rx=-30), euler(rx=-60), euler(rx=-70)],
        "thigh_r": [euler(), euler(rx=-20), euler(rx=-55), euler(rx=-75)],
        "shin_l": [euler(), euler(rx=40), euler(rx=20), euler(rx=5)],
        "shin_r": [euler(), euler(rx=30), euler(rx=15), euler(rx=5)],
    }, [(0.0, 0.95 * S, 0.0), (0.0, 0.8 * S, -0.1 * S), (0.0, 0.4 * S, -0.3 * S), (0.0, 0.14 * S, -0.45 * S)])

    # A timed action's phases, one clip each, cut from the overhead swing above:
    # the arm draws back (windup), comes down (commit), holds the blow (effect)
    # and settles (recovery). The Game stretches each over its phase's length.
    swing_joints = ("upper_arm_r", "forearm_r", "chest", "upper_arm_l", "thigh_l")
    rest = (euler(rz=-6), euler(rx=-10), euler(), euler(rz=6), euler())
    raised = (euler(rx=-150, rz=-10), euler(rx=-35), euler(ry=-20, rx=-6), euler(rx=-30, rz=14), euler(rx=-10))
    drawn = (euler(rx=-165, rz=-12), euler(rx=-45), euler(ry=-24, rx=-8), euler(rx=-32, rz=16), euler(rx=-12))
    struck = (euler(rx=-25, rz=-4), euler(rx=-5), euler(ry=18, rx=10), euler(rx=10, rz=10), euler(rx=-25))
    jolt = (euler(rx=-32, rz=-4), euler(rx=-8), euler(ry=16, rx=14), euler(rx=12, rz=10), euler(rx=-25))

    def poses(*keys):
        return {joint: [key[index] for key in keys] for index, joint in enumerate(swing_joints)}

    out["windup"] = ([0.0, 0.35, 0.5], poses(rest, raised, drawn), None)
    out["commit"] = ([0.0, 0.2], poses(drawn, struck), None)
    out["effect"] = ([0.0, 0.08, 0.2], poses(struck, jolt, struck), None)
    out["recovery"] = ([0.0, 0.4], poses(struck, rest), None)

    return out


class Writer:
    def __init__(self):
        self.blob = bytearray()
        self.views = []
        self.accessors = []

    def add(self, data, component, kind, count, target=None, minmax=None):
        while len(self.blob) % 4:
            self.blob.append(0)
        view = {"buffer": 0, "byteOffset": len(self.blob), "byteLength": len(data)}
        if target:
            view["target"] = target
        self.blob += data
        self.views.append(view)
        accessor = {"bufferView": len(self.views) - 1, "componentType": component, "count": count, "type": kind}
        if minmax:
            accessor["min"], accessor["max"] = minmax
        self.accessors.append(accessor)
        return len(self.accessors) - 1

    def floats(self, rows, kind, target=None, bounds=False):
        flat = [v for row in rows for v in row]
        minmax = None
        if bounds:
            n = len(rows[0])
            minmax = ([min(r[i] for r in rows) for i in range(n)], [max(r[i] for r in rows) for i in range(n)])
        return self.add(struct.pack(f"<{len(flat)}f", *flat), 5126, kind, len(rows), target, minmax)


FACES = [
    ((1, 0, 0), [(1, -1, -1), (1, 1, -1), (1, 1, 1), (1, -1, 1)]),
    ((-1, 0, 0), [(-1, -1, 1), (-1, 1, 1), (-1, 1, -1), (-1, -1, -1)]),
    ((0, 1, 0), [(-1, 1, -1), (-1, 1, 1), (1, 1, 1), (1, 1, -1)]),
    ((0, -1, 0), [(-1, -1, 1), (-1, -1, -1), (1, -1, -1), (1, -1, 1)]),
    ((0, 0, 1), [(1, -1, 1), (1, 1, 1), (-1, 1, 1), (-1, -1, 1)]),
    ((0, 0, -1), [(-1, -1, -1), (-1, 1, -1), (1, 1, -1), (1, -1, -1)]),
]


def build():
    w = Writer()
    primitives = []
    for material in (BRASS, IRON, GLOW):
        positions, normals, joints, weights, indices = [], [], [], [], []
        for joint, centre, size, part_material in PARTS:
            if part_material != material:
                continue
            origin = rest_world(joint)
            c = [origin[i] + centre[i] * S for i in range(3)]
            h = [size[i] * S / 2 for i in range(3)]
            for normal, corners in FACES:
                base = len(positions)
                for corner in corners:
                    positions.append(tuple(c[i] + corner[i] * h[i] for i in range(3)))
                    normals.append(normal)
                    joints.append((INDEX[joint], 0, 0, 0))
                    weights.append((1.0, 0.0, 0.0, 0.0))
                indices += [base, base + 1, base + 2, base, base + 2, base + 3]
        flat_joints = [j for row in joints for j in row]
        attributes = {
            "POSITION": w.floats(positions, "VEC3", 34962, bounds=True),
            "NORMAL": w.floats(normals, "VEC3", 34962),
            "JOINTS_0": w.add(struct.pack(f"<{len(flat_joints)}B", *flat_joints), 5121, "VEC4", len(joints), 34962),
            "WEIGHTS_0": w.floats(weights, "VEC4", 34962),
        }
        index_accessor = w.add(struct.pack(f"<{len(indices)}H", *indices), 5123, "SCALAR", len(indices), 34963)
        primitives.append({"attributes": attributes, "indices": index_accessor, "material": material})

    # Inverse bind matrices: joints have no rest rotation, so each is a translation by minus its rest position (column-major).
    ibm = []
    for name, _, _ in JOINTS:
        x, y, z = rest_world(name)
        ibm.append((1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, -x, -y, -z, 1))
    ibm_accessor = w.floats(ibm, "MAT4")

    nodes = []
    for name, parent, t in JOINTS:
        node = {"name": name, "translation": [t[0] * S, t[1] * S, t[2] * S]}
        children = [INDEX[child] for child, p, _ in JOINTS if p == name]
        if children:
            node["children"] = children
        nodes.append(node)
    nodes.append({"name": "clockwork_sentinel", "mesh": 0, "skin": 0})

    animations = []
    for clip, (times, rotations, hips) in clips().items():
        time_accessor = w.floats([(v,) for v in times], "SCALAR", bounds=True)
        samplers, channels = [], []
        for joint, keys in rotations.items():
            samplers.append({"input": time_accessor, "output": w.floats(keys, "VEC4"), "interpolation": "LINEAR"})
            channels.append({"sampler": len(samplers) - 1, "target": {"node": INDEX[joint], "path": "rotation"}})
        if hips:
            samplers.append({"input": time_accessor, "output": w.floats(hips, "VEC3"), "interpolation": "LINEAR"})
            channels.append({"sampler": len(samplers) - 1, "target": {"node": INDEX["hips"], "path": "translation"}})
        animations.append({"name": clip, "samplers": samplers, "channels": channels})

    while len(w.blob) % 4:
        w.blob.append(0)
    gltf = {
        "asset": {"version": "2.0", "generator": "rusty-tales wizardry-art make_rig.py"},
        "scene": 0,
        "scenes": [{"nodes": [INDEX["hips"], len(nodes) - 1]}],
        "nodes": nodes,
        "meshes": [{"name": "clockwork_sentinel", "primitives": primitives}],
        "materials": MATERIALS,
        "skins": [{"name": "sentinel_rig", "joints": list(range(len(JOINTS))), "inverseBindMatrices": ibm_accessor, "skeleton": INDEX["hips"]}],
        "animations": animations,
        "accessors": w.accessors,
        "bufferViews": w.views,
        "buffers": [{"byteLength": len(w.blob)}],
    }
    text = json.dumps(gltf, separators=(",", ":")).encode()
    while len(text) % 4:
        text += b" "
    body = struct.pack("<II", len(text), 0x4E4F534A) + text + struct.pack("<II", len(w.blob), 0x004E4942) + bytes(w.blob)
    return struct.pack("<III", 0x46546C67, 2, 12 + len(body)) + body


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("usage: make_rig.py OUT.glb")
    data = build()
    with open(sys.argv[1], "wb") as out:
        out.write(data)
    print(f"wrote {sys.argv[1]} ({len(data)} bytes)")
