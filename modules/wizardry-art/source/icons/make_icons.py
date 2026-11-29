"""Wizardry item icons: paint candidates on a ComfyUI host, then export the picked ones.

  python3 make_icons.py paint --comfy HOST:PORT [--only ID,...]   # every item x seed -> paintings/<id>_<seed>.png
  python3 make_icons.py export                                     # picks -> ../../icons/<id>.png (no GPU)

icons.json records the style, each item's description, the seeds and the picks.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import time
import urllib.request
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent
RECORD = HERE / "icons.json"
PAINTINGS = HERE / "paintings"
EXPORTED = HERE.parents[1] / "icons"


def graph(style: dict, init: str, prompt: str, seed: int) -> dict:
    nodes = {
        "unet": {"class_type": "UNETLoader", "inputs": {"unet_name": style["unet"], "weight_dtype": "default"}},
        "clip": {"class_type": "CLIPLoader", "inputs": {"clip_name": style["clip"], "type": style["clip_type"], "device": "default"}},
        "vae": {"class_type": "VAELoader", "inputs": {"vae_name": style["vae"]}},
        "init": {"class_type": "LoadImage", "inputs": {"image": init}},
        "latent": {"class_type": "VAEEncode", "inputs": {"pixels": ["init", 0], "vae": ["vae", 0]}},
        "text": {"class_type": "CLIPTextEncode", "inputs": {"clip": ["clip", 0], "text": prompt}},
        "negative": {"class_type": "ConditioningZeroOut", "inputs": {"conditioning": ["text", 0]}},
    }
    model = ["unet", 0]
    for index, (name, strength) in enumerate(style["loras"]):
        nodes[f"lora{index}"] = {"class_type": "LoraLoaderModelOnly", "inputs": {"model": model, "lora_name": name, "strength_model": strength}}
        model = [f"lora{index}", 0]
    # Denoise 1 over a flat canvas: a text-to-image painting at the canvas's size.
    nodes["sample"] = {"class_type": "KSampler", "inputs": {
        "model": model, "positive": ["text", 0], "negative": ["negative", 0], "latent_image": ["latent", 0], "seed": seed,
        "steps": style["steps"], "cfg": style["cfg"], "sampler_name": style["sampler"], "scheduler": style["scheduler"], "denoise": 1.0}}
    nodes["decode"] = {"class_type": "VAEDecode", "inputs": {"samples": ["sample", 0], "vae": ["vae", 0]}}
    nodes["save"] = {"class_type": "SaveImage", "inputs": {"images": ["decode", 0], "filename_prefix": "wizardry-icon"}}
    return nodes


def run(host: str, nodes: dict, out: Path) -> None:
    request = urllib.request.Request(f"http://{host}/prompt", data=json.dumps({"prompt": nodes}).encode(), headers={"Content-Type": "application/json"})
    prompt_id = json.loads(urllib.request.urlopen(request, timeout=60).read())["prompt_id"]
    for _ in range(600):
        time.sleep(1)
        history = json.loads(urllib.request.urlopen(f"http://{host}/history/{prompt_id}", timeout=60).read())
        entry = history.get(prompt_id)
        if not entry:
            continue
        if entry.get("status", {}).get("status_str") == "error":
            raise RuntimeError(json.dumps(entry["status"])[:2000])
        images = [image for output in entry.get("outputs", {}).values() for image in output.get("images", [])]
        if images:
            image = images[0]
            url = f"http://{host}/view?filename={image['filename']}&subfolder={image['subfolder']}&type={image['type']}"
            out.write_bytes(urllib.request.urlopen(url, timeout=120).read())
            return
    raise TimeoutError(f"prompt {prompt_id} did not finish")


def paint(host: str, only: set[str] | None) -> None:
    record = json.loads(RECORD.read_text())
    style = record["style"]
    PAINTINGS.mkdir(exist_ok=True)
    canvas = PAINTINGS / "canvas.png"
    Image.new("RGB", (style["size"], style["size"]), (24, 22, 26)).save(canvas)
    uploaded = subprocess.run(["curl", "-s", "--max-time", "120", "-F", f"image=@{canvas}", "--form-string", "overwrite=true", f"http://{host}/upload/image"],
                              check=True, capture_output=True, text=True).stdout
    init = json.loads(uploaded)["name"]
    canvas.unlink()
    for item, entry in record["items"].items():
        if only and item not in only:
            continue
        prompt = f"{style['prefix']} {entry['describe']}, {style['suffix']}"
        for seed in record["seeds"]:
            out = PAINTINGS / f"{item}_{seed}.png"
            run(host, graph(style, init, prompt, seed), out)
            print(out.relative_to(HERE))


def square(painting: Image.Image) -> Image.Image:
    """The painting cropped to a square around the object (pixels brighter than the dark ground), with a little room."""
    bright = painting.convert("L").point(lambda value: 255 if value > 48 else 0)
    left, top, right, bottom = bright.getbbox() or (0, 0, painting.width, painting.height)
    side = int(max(right - left, bottom - top) * 1.1)
    cx, cy = (left + right) // 2, (top + bottom) // 2
    half = min(side // 2, cx, cy, painting.width - cx, painting.height - cy)
    return painting.crop((cx - half, cy - half, cx + half, cy + half))


def export() -> None:
    record = json.loads(RECORD.read_text())
    EXPORTED.mkdir(exist_ok=True)
    for item, seed in sorted(record["picks"].items()):
        painting = Image.open(PAINTINGS / f"{item}_{seed}.png").convert("RGBA")
        square(painting).resize((record["export"], record["export"]), Image.Resampling.LANCZOS).save(EXPORTED / f"{item}.png", optimize=True)
        print(f"icons/{item}.png <- paintings/{item}_{seed}.png")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    painting = commands.add_parser("paint")
    painting.add_argument("--comfy", required=True)
    painting.add_argument("--only")
    commands.add_parser("export")
    args = parser.parse_args()
    if args.command == "paint":
        paint(args.comfy, set(args.only.split(",")) if args.only else None)
    else:
        export()
