#!/usr/bin/env python3
"""Generate painterly 3D socketed equipment props (.glb + .prop.json) for VDTM characters.

Pipeline per prop:
  1. Krea 2 Turbo concept painting (rusty-dagger-style-v1-krea2 + Retro Dark Fantasy) + BiRefNet matte
  2. TRELLIS.2 single-image 3D reconstruction (structure -> shape -> voxel texture)
  3. Decimate (~2.6k tris) -> UV unwrap -> 256px voxel texture bake -> SaveGLB
  4. Metric scale & socket-origin normalization via trimesh -> <name>.glb + <name>.prop.json
"""

from __future__ import annotations

import argparse
import json
import struct
import sys
import time
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any

import numpy as np

sys.path.insert(0, "/home/agent/dev/puppet-studio/studio")
from puppet_studio import comfy
from puppet_studio.poselock_ref import KREA_CLIP, KREA_UNET, KREA_VAE, RETRO_LORA, STYLE_LORA

TRELLIS_UNET = "trellis_2_int8_convrot.safetensors"
TRELLIS_SHAPE_VAE = "trellis_2_shape_vae_bf16.safetensors"
TRELLIS_TEX_VAE = "trellis_2_texture_vae_bf16.safetensors"
DINO_CLIP_VISION = "dino_v3_L_naf_fp32.safetensors"

PROPS: dict[str, dict[str, Any]] = {
    "longsword": {
        "label": "Steel Longsword",
        "socket": "weapon_r",
        "hand_pose": "fist",
        "seed": 6101,
        "width": 768,
        "height": 1152,
        "prompt": (
            "rd_gouache, dark_fantasy_illustration. A single classic medieval knight's steel arming longsword "
            "standing perfectly vertical and upright, blade tip pointing straight up, simple straight weathered "
            "dark-iron crossguard, dark brown leather-wrapped grip, faceted iron wheel pommel at bottom. "
            "Painterly 1990s fantasy oil and matte gouache brushwork, weathered blued steel with subtle warm edge wear. "
            "Centered in frame with generous margin, plain flat solid dark slate-grey background RGB 48,52,59, "
            "no hand, no floor, no shadow, no text."
        ),
        "target_length_m": 0.98,
        "grip_frac_y": 0.17,
        "meta": {
            "offset": [0.026, 0.044, -0.006],
            "rot_deg": [52.0, -10.0, -10.0],
            "scale": 1.0,
        },
    },
    "heater_shield": {
        "label": "Heraldic Heater Shield",
        "socket": "weapon_l",
        "hand_pose": "fist",
        "seed": 6202,
        "width": 896,
        "height": 1024,
        "prompt": (
            "rd_gouache, dark_fantasy_illustration. A single classic medieval wooden heater shield seen straight-on "
            "from the front, weathered dark iron rim with small rivets, painted dark crimson and aged tarnished-gold "
            "chevron heraldry on scarred oak planks, gentle convex curvature. Painterly 1990s fantasy oil and matte "
            "gouache brushwork, soft even daylight. Centered in frame with generous margin, plain flat solid dark "
            "slate-grey background RGB 48,52,59, no hand, no strap, no floor, no shadow, no text."
        ),
        "target_height_m": 0.60,
        "meta": {
            "offset": [0.015, 0.085, 0.015],
            "rot_deg": [0.0, 70.0, -6.0],
            "scale": 1.0,
        },
    },
    "steel_helm": {
        "label": "Blued-Steel Kettle Helm",
        "socket": "head_attach",
        "hand_pose": "",
        "seed": 6308,
        "width": 896,
        "height": 896,
        "prompt": (
            "rd_gouache, dark_fantasy_illustration. A single classic medieval dark blued-steel infantry kettle war helmet "
            "seen straight-on from slightly above, rounded riveted steel dome crown with subtle central comb ridge and "
            "a flared angled steel brim circling the hat, weathered dark blued steel with small tarnished brass rivets "
            "and subtle warm battle-worn edge highlights, solid clean hat silhouette sitting upright (NO face guard, "
            "NO cheek plates, NO head, NO stand). Painterly 1990s fantasy oil and matte gouache brushwork, soft even "
            "daylight. Centered in frame with generous margin, plain flat solid dark slate-grey background RGB 48,52,59, "
            "no shadow, no text."
        ),
        "target_width_m": 0.315,
        "meta": {
            "offset": [0.0, 0.012, -0.004],
            "rot_deg": [-4.0, 0.0, 0.0],
            "scale": 1.0,
        },
    },
}


def queue_and_wait(host: str, graph: dict[str, Any], timeout_s: float = 300.0) -> dict[str, Any]:
    req = urllib.request.Request(
        f"http://{host}/prompt",
        data=json.dumps({"prompt": graph}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    try:
        resp = json.loads(urllib.request.urlopen(req, timeout=60).read())
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        raise RuntimeError(f"ComfyUI HTTP {exc.code}: {body[:1500]}") from exc
    pid = resp["prompt_id"]
    deadline = time.time() + timeout_s
    while time.time() < deadline:
        time.sleep(1.5)
        hist = json.loads(urllib.request.urlopen(f"http://{host}/history/{pid}", timeout=60).read())
        if pid not in hist:
            continue
        entry = hist[pid]
        if entry.get("status", {}).get("status_str") == "error":
            raise RuntimeError(f"ComfyUI error on {pid}: {json.dumps(entry['status'])[:2000]}")
        if entry.get("outputs"):
            return entry["outputs"]
    raise TimeoutError(f"ComfyUI job {pid} timed out after {timeout_s:.0f}s")


def download_output(host: str, item: dict[str, Any], out_path: Path) -> None:
    q = urllib.parse.urlencode({
        "filename": item["filename"],
        "subfolder": item.get("subfolder", ""),
        "type": item.get("type", "output"),
    })
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(urllib.request.urlopen(f"http://{host}/view?{q}", timeout=120).read())


def generate_concept(host: str, name: str, spec: dict[str, Any], out_png: Path) -> Path:
    g: dict[str, Any] = {
        "1": {"class_type": "UNETLoader", "inputs": {"unet_name": KREA_UNET, "weight_dtype": "default"}},
        "2": {"class_type": "CLIPLoader", "inputs": {"clip_name": KREA_CLIP, "type": "krea2", "device": "default"}},
        "3": {"class_type": "VAELoader", "inputs": {"vae_name": KREA_VAE}},
        "4": {"class_type": "LoraLoaderModelOnly", "inputs": {"model": ["1", 0], "lora_name": STYLE_LORA, "strength_model": 0.62}},
        "5": {"class_type": "LoraLoaderModelOnly", "inputs": {"model": ["4", 0], "lora_name": RETRO_LORA, "strength_model": 0.30}},
        "6": {"class_type": "EmptySD3LatentImage", "inputs": {"width": spec["width"], "height": spec["height"], "batch_size": 1}},
        "7": {"class_type": "CLIPTextEncode", "inputs": {"clip": ["2", 0], "text": spec["prompt"]}},
        "8": {"class_type": "ConditioningZeroOut", "inputs": {"conditioning": ["7", 0]}},
        "9": {
            "class_type": "KSampler",
            "inputs": {
                "model": ["5", 0],
                "positive": ["7", 0],
                "negative": ["8", 0],
                "latent_image": ["6", 0],
                "seed": int(spec["seed"]),
                "steps": 8,
                "cfg": 1.0,
                "sampler_name": "euler",
                "scheduler": "simple",
                "denoise": 1.0,
            },
        },
        "10": {"class_type": "VAEDecode", "inputs": {"samples": ["9", 0], "vae": ["3", 0]}},
        "11": {"class_type": "SaveImage", "inputs": {"images": ["10", 0], "filename_prefix": f"vdtm_prop_concept_{name}"}},
    }
    t0 = time.time()
    outputs = queue_and_wait(host, g, timeout_s=120)
    imgs = [it for o in outputs.values() for it in o.get("images", [])]
    if not imgs:
        raise RuntimeError(f"Concept generation produced no image: {outputs}")
    download_output(host, imgs[0], out_png)
    print(f"  [concept] {name}: {time.time() - t0:.2f}s -> {out_png}")
    return out_png


def generate_trellis_glb(host: str, name: str, concept_png: Path, seed: int, out_raw_glb: Path, target_faces: int = 6000, tex_size: int = 512) -> Path:
    uploaded = comfy.upload(host, concept_png)
    g: dict[str, Any] = {
        "1": {"class_type": "LoadImage", "inputs": {"image": uploaded}},
        "2": {"class_type": "LoadBackgroundRemovalModel", "inputs": {"bg_removal_name": "birefnet.safetensors"}},
        "3": {"class_type": "RemoveBackground", "inputs": {"bg_removal_model": ["2", 0], "image": ["1", 0]}},
        "4": {
            "class_type": "ImageCropToMask",
            "inputs": {
                "images": ["1", 0],
                "masks": ["3", 0],
                "width": 512,
                "height": 512,
                "pad_factor": 1.05,
                "grow_mask": 0,
                "background": "#000000",
            },
        },
        "5": {"class_type": "CLIPVisionLoader", "inputs": {"clip_name": DINO_CLIP_VISION}},
        "6": {"class_type": "Trellis2Conditioning", "inputs": {"clip_vision_model": ["5", 0], "image": ["4", 0]}},
        "7": {"class_type": "UNETLoader", "inputs": {"unet_name": TRELLIS_UNET, "weight_dtype": "default"}},
        "8": {"class_type": "VAELoader", "inputs": {"vae_name": TRELLIS_SHAPE_VAE}},
        "9": {"class_type": "VAELoader", "inputs": {"vae_name": TRELLIS_TEX_VAE}},
        # Stage 1: Structure voxel
        "10": {"class_type": "EmptyTrellis2LatentStructure", "inputs": {"batch_size": 1}},
        "11": {
            "class_type": "KSampler",
            "inputs": {
                "model": ["7", 0],
                "positive": ["6", 0],
                "negative": ["6", 1],
                "latent_image": ["10", 0],
                "seed": seed,
                "steps": 12,
                "cfg": 7.5,
                "sampler_name": "euler",
                "scheduler": "simple",
                "denoise": 1.0,
            },
        },
        "12": {"class_type": "VaeDecodeStructureTrellis2", "inputs": {"samples": ["11", 0], "vae": ["8", 0], "resolution": "32"}},
        # Stage 2: Shape mesh
        "13": {"class_type": "Trellis2ShapeStage", "inputs": {"positive": ["6", 0], "negative": ["6", 1], "voxel": ["12", 0]}},
        "14": {
            "class_type": "KSampler",
            "inputs": {
                "model": ["7", 0],
                "positive": ["13", 0],
                "negative": ["13", 1],
                "latent_image": ["13", 2],
                "seed": seed + 1,
                "steps": 12,
                "cfg": 7.5,
                "sampler_name": "euler",
                "scheduler": "simple",
                "denoise": 1.0,
            },
        },
        "15": {"class_type": "VaeDecodeShapeTrellis", "inputs": {"samples": ["14", 0], "vae": ["8", 0]}},
        # Stage 3: Texture voxels
        "16": {"class_type": "Trellis2TextureStage", "inputs": {"positive": ["6", 0], "negative": ["6", 1], "shape_latent": ["14", 0]}},
        "17": {
            "class_type": "KSampler",
            "inputs": {
                "model": ["7", 0],
                "positive": ["16", 0],
                "negative": ["16", 1],
                "latent_image": ["16", 2],
                "seed": seed + 2,
                "steps": 12,
                "cfg": 5.0,
                "sampler_name": "euler",
                "scheduler": "simple",
                "denoise": 1.0,
            },
        },
        "18": {"class_type": "VaeDecodeTextureTrellis", "inputs": {"samples": ["17", 0], "vae": ["9", 0], "shape_subdivides": ["15", 1]}},
        # Solid watertight remesh (removes TRELLIS.2 double-shells) -> Decimate -> Unwrap -> Bake 512px -> SmoothNormals -> SaveGLB
        "18b": {
            "class_type": "RemeshMesh",
            "inputs": {
                "mesh": ["15", 0],
                "resolution": 128,
                "sign_mode": "solid",
                "sign_mode.fill": 20.0,
                "sign_mode.qef": True,
                "band": 1.0,
                "project_back": 0.5,
                "fix_poles": True,
                "smooth_iters": 2,
                "drop_small_components": 0.02,
                "precluster_max_verts": 20000000,
            },
        },
        "19": {
            "class_type": "DecimateMesh",
            "inputs": {
                "mesh": ["18b", 0],
                "target_face_count": target_faces,
                "placement_mode": "midpoint",
            },
        },
        "20": {
            "class_type": "UnwrapMesh",
            "inputs": {
                "mesh": ["19", 0],
                "segmenter": "adaptive",
                "resolution": 1024,
                "padding": 4,
                "weld_distance": 0.0,
            },
        },
        "21": {
            "class_type": "BakeTextureFromVoxel",
            "inputs": {
                "mesh": ["20", 0],
                "voxel_colors": ["18", 0],
                "texture_size": tex_size,
            },
        },
        "21b": {
            "class_type": "MeshSmoothNormals",
            "inputs": {
                "mesh": ["20", 0],
                "crease_angle": 45.0,
            },
        },
        "22": {
            "class_type": "ApplyTextureToMesh",
            "inputs": {
                "mesh": ["21b", 0],
                "base_color": ["21", 0],
            },
        },
        "23": {
            "class_type": "SaveGLB",
            "inputs": {
                "mesh": ["22", 0],
                "filename_prefix": f"vdtm_props/{name}",
            },
        },
    }
    t0 = time.time()
    outputs = queue_and_wait(host, g, timeout_s=300)
    glb_item = None
    for o in outputs.values():
        for lst in o.values():
            if isinstance(lst, list):
                for it in lst:
                    if isinstance(it, dict) and str(it.get("filename", "")).endswith(".glb"):
                        glb_item = it
                        break
    if glb_item is None:
        raise RuntimeError(f"TRELLIS.2 produced no GLB output: {outputs}")
    download_output(host, glb_item, out_raw_glb)
    print(f"  [trellis2] {name}: {time.time() - t0:.2f}s -> {out_raw_glb} ({out_raw_glb.stat().st_size/1024:.1f} KB)")
    return out_raw_glb


def normalize_prop_glb(name: str, spec: dict[str, Any], raw_glb: Path, out_glb: Path) -> None:
    """In-place pure-numpy GLB vertex normalization: preserves embedded textures, UVs, and materials."""
    raw = raw_glb.read_bytes()
    magic, version, _total = struct.unpack_from("<III", raw, 0)
    if magic != 0x46546C67:
        raise ValueError(f"{raw_glb}: invalid GLB magic")
    off = 12
    json_obj: dict[str, Any] | None = None
    bin_bytes: bytearray | None = None
    while off + 8 <= len(raw):
        clen, ctype = struct.unpack_from("<II", raw, off)
        off += 8
        chunk = raw[off : off + clen]
        if ctype == 0x4E4F534A:
            json_obj = json.loads(chunk.decode("utf-8"))
        elif ctype == 0x004E4942:
            bin_bytes = bytearray(chunk)
        off += (clen + 3) & ~3
    if json_obj is None or bin_bytes is None:
        raise ValueError(f"{raw_glb}: missing JSON or BIN chunk")

    bvs = json_obj.get("bufferViews", [])
    accs = json_obj.get("accessors", [])
    pos_acc_indices: list[int] = []
    for mesh in json_obj.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pi = prim.get("attributes", {}).get("POSITION")
            if pi is not None and pi not in pos_acc_indices:
                pos_acc_indices.append(int(pi))

    all_pos: list[np.ndarray] = []
    pos_slices: list[tuple[int, int, int]] = []
    for ai in pos_acc_indices:
        a = accs[ai]
        bv = bvs[a["bufferView"]]
        start = int(bv.get("byteOffset", 0)) + int(a.get("byteOffset", 0))
        count = int(a["count"])
        nbytes = count * 12
        arr = np.frombuffer(bin_bytes, dtype="<f4", count=count * 3, offset=start).reshape(count, 3).copy()
        all_pos.append(arr)
        pos_slices.append((ai, start, nbytes))

    verts = np.concatenate(all_pos, axis=0).astype(np.float64)
    vmin, vmax = verts.min(axis=0), verts.max(axis=0)
    ext = vmax - vmin
    center = 0.5 * (vmin + vmax)
    print(f"  [raw bounds] {name}: ext={[round(float(x),4) for x in ext]}, center={[round(float(x),4) for x in center]}")

    # Compute uniform metric scale
    if "target_length_m" in spec:
        scale = float(spec["target_length_m"]) / max(float(ext[1]), 1e-5)
    elif "target_height_m" in spec:
        scale = float(spec["target_height_m"]) / max(float(ext[1]), 1e-5)
    elif "target_width_m" in spec:
        scale = float(spec["target_width_m"]) / max(float(ext[0]), 1e-5)
    else:
        scale = 1.0

    scaled = (verts - center[None, :]) * scale
    b0, b1 = scaled.min(axis=0), scaled.max(axis=0)
    if name == "longsword":
        grip_y = float(b0[1]) + float(spec.get("grip_frac_y", 0.17)) * float(b1[1] - b0[1])
        shift = np.array([-0.5 * (b0[0] + b1[0]), -grip_y, -0.5 * (b0[2] + b1[2])])
    elif name == "heater_shield":
        shift = np.array([-0.5 * (b0[0] + b1[0]), -0.5 * (b0[1] + b1[1]), -float(b0[2])])
    elif name == "steel_helm":
        shift = np.array([-0.5 * (b0[0] + b1[0]), -float(b0[1]), -0.5 * (b0[2] + b1[2])])
    else:
        shift = np.zeros(3)

    # Apply exact same scale & translation to each POSITION accessor & update min/max
    for arr, (ai, start, nbytes) in zip(all_pos, pos_slices):
        out_arr = (((arr.astype(np.float64) - center[None, :]) * scale) + shift[None, :]).astype("<f4")
        bin_bytes[start : start + nbytes] = out_arr.tobytes()
        accs[ai]["min"] = [float(x) for x in out_arr.min(axis=0)]
        accs[ai]["max"] = [float(x) for x in out_arr.max(axis=0)]

    # Clear node TRS so normalized vertex coordinates are authoritative
    for node in json_obj.get("nodes", []):
        for k in ("translation", "rotation", "scale", "matrix"):
            node.pop(k, None)

    json_bytes = json.dumps(json_obj, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4 != 0:
        json_bytes += b" "
    while len(bin_bytes) % 4 != 0:
        bin_bytes.append(0)
    total_len = 12 + 8 + len(json_bytes) + 8 + len(bin_bytes)
    out = bytearray()
    out += struct.pack("<III", 0x46546C67, version, total_len)
    out += struct.pack("<II", len(json_bytes), 0x4E4F534A)
    out += json_bytes
    out += struct.pack("<II", len(bin_bytes), 0x004E4942)
    out += bin_bytes

    out_glb.parent.mkdir(parents=True, exist_ok=True)
    out_glb.write_bytes(bytes(out))
    fb0 = b0 + shift
    fb1 = b1 + shift
    print(f"  [final] {name}: bounds min={[round(float(x),4) for x in fb0]} max={[round(float(x),4) for x in fb1]} ({out_glb.stat().st_size/1024:.1f} KB)")

    prop_meta = {
        "id": name,
        "label": spec["label"],
        "socket": spec["socket"],
        "offset": spec["meta"]["offset"],
        "rot_deg": spec["meta"]["rot_deg"],
        "scale": spec["meta"]["scale"],
    }
    if spec.get("hand_pose"):
        prop_meta["hand_pose"] = spec["hand_pose"]
    out_glb.with_suffix(".prop.json").write_text(json.dumps(prop_meta, indent=2) + "\n")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--comfy", default="192.168.1.20:8188")
    ap.add_argument("--only", default="", help="Comma-separated prop names to build (default: all)")
    ap.add_argument("--skip-concept", action="store_true")
    ap.add_argument("--normalize-only", action="store_true")
    args = ap.parse_args()

    out_dir = Path(__file__).resolve().parent
    concepts_dir = out_dir / "concepts"
    raw_dir = out_dir / "raw"
    concepts_dir.mkdir(parents=True, exist_ok=True)
    raw_dir.mkdir(parents=True, exist_ok=True)

    wanted = [w.strip() for w in args.only.split(",") if w.strip()] or list(PROPS.keys())
    for name in wanted:
        spec = PROPS[name]
        print(f"=== Building prop: {name} ===")
        concept_png = concepts_dir / f"{name}.png"
        raw_glb = raw_dir / f"{name}_raw.glb"
        out_glb = out_dir / f"{name}.glb"
        if not args.normalize_only:
            if not args.skip_concept or not concept_png.exists():
                generate_concept(args.comfy, name, spec, concept_png)
            generate_trellis_glb(args.comfy, name, concept_png, int(spec["seed"]), raw_glb)
        normalize_prop_glb(name, spec, raw_glb, out_glb)


if __name__ == "__main__":
    main()
