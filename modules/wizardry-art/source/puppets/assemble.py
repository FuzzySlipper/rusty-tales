"""Turn picked generate.py outputs into these puppet-studio character folders.

usage: python3 assemble.py PICKS_JSON

Needs a puppet-studio checkout with its core built (cargo build --release -p
puppet-studio-cli) and its measure venv (bin/puppet-studio setup-measure):
PUPPET_STUDIO, or ../puppet-studio beside this repository.

Joints and the weapon grip are measured on each painting (puppet-studio
`measure`, RTMW), so nothing here tunes joints or weapon rotation by hand;
`grip_x`/`grip_y` only say where the handle is on each weapon image.

PICKS_JSON maps each enemy and weapon name to its chosen PNG. The picks used
here were bone_guard s9101, dread_knight s9203, cultist s9302, gargoyle s9401,
weapon_bone_sword s9501, weapon_greatsword s9601 and weapon_skull_staff s9701.
"""

from __future__ import annotations

import json
import os
import sys
from pathlib import Path

import numpy as np
from PIL import Image

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("PUPPET_STUDIO", HERE.parents[4] / "puppet-studio")).resolve()
sys.path.insert(0, str(ROOT / "studio"))

from puppet_studio.pipeline import build_character, init_character  # noqa: E402
from puppet_studio.measure import measure_character  # noqa: E402

TRIO = ROOT / "examples" / "poselock-trio"
VIEWPORT = [-560.0, -90.0, 1160.0, 1260.0]

ENEMIES = {
    # name: (display name, pose source, archetype, weapon, weapon tuning, viewport)
    "bone_guard": ("Wizardry Delve: Bone Guard", "hero_sword", "melee", "weapon_bone_sword",
                   {"height": 450, "grip_x": 0.5, "grip_y": 0.80, "scale": 0.95}, VIEWPORT),
    "dread_knight": ("Wizardry Delve: Dread Knight", "hero_sword", "melee", "weapon_greatsword",
                     {"height": 600, "grip_x": 0.5, "grip_y": 0.82, "scale": 0.95},
                     # The greatsword's rotated quad needs the extra room.
                     [-700.0, -90.0, 1460.0, 1640.0]),
    "cultist": ("Wizardry Delve: Shadow Cultist", "hero_sword", "caster", "weapon_skull_staff",
                {"height": 520, "grip_x": 0.5, "grip_y": 0.62, "scale": 0.98}, VIEWPORT),
    "gargoyle": ("Wizardry Delve: Crypt Gargoyle", "goblin_axe", "melee", None, None, VIEWPORT),
}

def key_green(rgba: np.ndarray) -> np.ndarray:
    """Clear chroma green (including pockets the border flood fill can't reach) and pull spill out of edges."""
    a = rgba.astype(np.int16)
    r, g, b = a[..., 0], a[..., 1], a[..., 2]
    key = (g > 120) & (g - np.maximum(r, b) > 60)
    a[..., 3] = np.where(key, 0, a[..., 3])
    cap = np.maximum(r, b) + 12
    a[..., 1] = np.where(g > cap, cap, g)
    return a.clip(0, 255).astype(np.uint8)


def weapon_cutout(src: Path, height: int) -> Image.Image:
    img = Image.fromarray(key_green(np.array(Image.open(src).convert("RGBA"))), "RGBA")
    img = img.crop(img.getbbox())
    width = max(1, round(img.width * height / img.height))
    img = img.resize((width, height), Image.LANCZOS)
    pad = Image.new("RGBA", (width + 2, height + 2), (0, 0, 0, 0))
    pad.alpha_composite(img, (1, 1))
    return pad


def main() -> None:
    picks = json.loads(Path(sys.argv[1]).read_text())
    staging = HERE / "_staging"
    staging.mkdir(exist_ok=True)
    for name, (title, pose_from, archetype, weapon_name, tuning, viewport) in ENEMIES.items():
        weapon = None
        if weapon_name:
            path = staging / f"{weapon_name}.png"
            weapon_cutout(Path(picks[weapon_name]), tuning["height"]).save(path)
            weapon = {"file": str(path), **{k: v for k, v in tuning.items() if k != "height"}}
        char = HERE / name
        init_character(char, Path(picks[name]), TRIO / pose_from / "pose.json", name=title,
                       archetype=archetype, weapon=weapon, viewport=viewport, bake_scale=0.376471, auto_heal=True)

        rgba = key_green(np.array(Image.open(char / "source_rgba.png").convert("RGBA")))
        Image.fromarray(rgba, "RGBA").save(char / "source_rgba.png")
        measure_character(char)  # measured pose.json and grip; re-cuts, heals and de-specks part_labels.png
        build_character(char, bake=True, save_frames=True)
        audit = json.loads((char / "audit.json").read_text())
        print(name, audit["status"], audit["assertions"]["warnings"], flush=True)

    for leftover in staging.iterdir():
        leftover.unlink()
    staging.rmdir()


if __name__ == "__main__":
    main()
