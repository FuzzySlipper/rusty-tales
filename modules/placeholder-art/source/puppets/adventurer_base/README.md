# adventurer_base (modular base VDTM character)

An unarmed, unarmored neutral humanoid base body in the **Rusty Dagger** concept art style, built end-to-end through all 9 Pipeline Lineage stages (including the 3D `mannequin` stage) on 2026-12-02. It serves as the modular base figure onto which helmets, armor, outfits, and socketed weapons (`weapon_l`, `weapon_r`, `head_attach`) attach at runtime.

## Style & Resolution

- **Style:** `rusty-dagger-concept` (Krea 2 Turbo + Brom `0.35` + Larry Elmore `0.45` + Retro Dark Fantasy `0.45` LoRA mix — crisp dark-umber ink contour lines, matte 1990s PC RPG gouache planes, and a well-lit readable face).
- **Template:** `modular-base-front` (symmetrical straight-on A-pose with wide arm-to-hip and leg separation).
- **Seed:** `4102` picked from candidates `4101–4103` (recorded in `generation.json`).
- **Resolution:** Higher-fidelity tier than `archmage` (`20k tris / 256px`):
  - Proxy mesh: **32,000 tris** (`16,002` verts), `h/160` voxel remesh (`thicken=1.0`), pitch-corrected 4-view conditioning.
  - VDTM pack: **768px** max texture dimension (`416×768` color, `208×384` depth, 24 views, `6.3 MB` `.rvdtm`, `33.6 MB` VRAM). Patch chose 768 px with 24 views as the standard on 2026-12-02: the raw orbit cutouts hold a 926 px figure, and at 384 px the face and lacing lost most of that. It was `384px` (`208×384`, `8.962 MB` VRAM) before.
  - Clips: `idle`, `walk`, `attack`, `recoil`.
  - Sockets: `weapon_l`, `weapon_r`, `head_attach`.

## Quality Report (`orbit/vdtm/report.json`)

| Metric | Value |
| --- | --- |
| Mannequin framing gate | `pass` (`0` clipped px, `82.8%` vertical fill, `21.44 cm` arm clearance, `0.0 cm` symmetry error) |
| Alignment IoU (`fit.align_iou`) | `0.8602` |
| Multi-view agreement (`fit.views_agree.mean`) | `0.9182` (min `0.8904`) |
| Perforation (`fit.perforation.holes_mean`) | `0.29` (max `3`, max area `0.0021`) |
| Unseen surface area | `2.94%` (`head 0.74%`, `torso 0.10%`) |
| Own-view MAE | `7.41` (`fallback 0.0%`) |
| `walk` stretch / inside-out | `0.15%` / `0.06%` (`p99 = 1.176`) |
| `attack` stretch / inside-out | `2.60%` / `0.09%` (`p99 = 1.364`) |
| Mesh-fitted skeleton (`orbit/vdtm/fitted_joints.json`) | Neck `+10.9 cm`, head `+6.7 cm`, shoulders `+7.3 cm`, elbows `+8.6 cm`, wrists `+7.6 cm`, boots aligned |
| Engine `rusty asset check` (`export/adventurer_base.vdtm.glb`) | `admitted: true`, `diagnostics: []` |

## Current build (2026-12-02, late): hands on the mannequin

Rebuilt from the mannequin stage on. Everything below this section describes
earlier builds of this figure and is kept as a record.

1. `mannequin -- --template modular-base-front --hands relaxed --hand-turn 45 --pitch 25`:
   five-fingered hands hanging palms to the body, turned 45 degrees to match the painting.
   Open it in the Studio's mannequin editor to change the hands, the turn or the body.
2. `reference -- --over-mannequin --denoise 0.66 --seeds 4141,4142,4143,4144,4145,4146`: drafts
   painted over that 3D mannequin seen from the front (`mannequin.png`), with the hands part of
   the prompt written from the mannequin. Then `reference -- --pick-source 4141`, which writes
   `reference_check.png`: the painting with the mannequin's outline on it (figure overlap
   `0.85`, hands `0.76`).
3. `orbit-guide`, the orbit (`orbit run --seed 410201`, prompt in `orbit/prompt.txt`),
   `orbit-bank`, `proxy-mesh -- --tris 32000 --voxel-div 320`, `rig`,
   `vdtm-pack -- --max-tex-dim 768 --max-vram-mb 40 --clips idle,walk,attack,recoil`, `vdtm-export`.

Earlier rounds in `generation.json` are kept: 4111-4123 were painted with a hand-written
subject that asked for different hands from the mannequin's, and 4131-4136 at repaint strength
0.8, which holds the mannequin loosely.

This is a first pass only (no `--refine-only` yet): alignment IoU `0.863`, mesh without paint
`6.9%`, own-view MAE `8.96`. The orbit's paintings overlap the guide `0.80` over the whole
figure and `0.61` at the hands (`0.77` and `0.54` before the painting and mannequin agreed).

## Second pass (2026-12-02)

The orbit was painted twice. The first pass used the capsule mannequin as its
guide; the second redrew the guide from the proxy mesh itself and ran the
orbit again with the same prompt and seed, so the paintings fit the mesh. The
proxy was kept. Patch's rule for this figure: a coherent result matters more
than a faithful one, so drifting from the first orbit is fine.

| | First pass | Second pass |
| --- | --- | --- |
| Alignment IoU | `0.860` | `0.914` |
| Multi-view agreement | `0.918` | `0.931` |
| Paint cut off by the mesh | `6.8%` | `5.5%` |
| Mesh without paint | `7.3%` | `3.7%` |
| Own-view MAE | `8.04` | `5.91` |

The table above this section is the first pass. The first pass's bank and
alignment are kept on disk in `orbit/pass1/` (git-ignored);
`puppet run "$CHAR" proxy-mesh -- --restore-first-pass` puts them back.
The proxy was then remeshed finer (`h/320`, still 32,000 triangles) and the
second pass run again on it. At `h/160` the remesh turned each hand into a
mitten; the raw reconstruction's hand is a thumb, a forefinger and a fused
lump, and `h/320` keeps that much. The figures in the table are from before
this remesh; after it the fit is `0.907` and the own-view MAE `5.54`.

Still visible: the mesh's hands are a little fatter than the painted hands in
poses that turn the arm away from every painted view.

## Rebuild

From the `rusty-tales` root, with `puppet-studio` checked out beside it (GPU steps ran on `192.168.1.20:8188`):

```bash
CHAR=modules/placeholder-art/source/puppets/adventurer_base

# 1–2. Concept & Reference drafts (pick seed 4102 -> source.png)
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet run "$CHAR" reference -- --from-record

# 3. 3D Mannequin & Framing Gate
../puppet-studio/bin/puppet run "$CHAR" mannequin -- --template modular-base-front --hands open --pitch 25

# 4. Orbit Guide (depth + shaded turntable from mannequin.json)
../puppet-studio/bin/puppet run "$CHAR" orbit-guide

# 5. Orbit Video & 24-View Cutout Bank (seed 410201)
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet-studio orbit run "$CHAR" --comfy 192.168.1.20:8188 --seed 410201
../puppet-studio/bin/puppet run "$CHAR" orbit-bank

# 6. Higher-Resolution Proxy Mesh (32k tris; remeshed again at h/320 in 6b)
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet run "$CHAR" proxy-mesh -- --tris 32000 --voxel-div 160

# 6b. Finer remesh of the same reconstruction, so the hands keep their fingers (no GPU)
../puppet-studio/bin/puppet run "$CHAR" proxy-mesh -- --remesh-only --voxel-div 320 --tris 32000

# 6c. Second pass: repaint the orbit on the proxy's own shape (keeps the proxy)
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet run "$CHAR" proxy-mesh -- --refine-only

# 7. Rig & VDTM Quality Report
../puppet-studio/bin/puppet run "$CHAR" rig

# 8. VDTM Pack (768px) & Preview Strip
../puppet-studio/bin/puppet run "$CHAR" vdtm-pack -- --max-tex-dim 768 --max-vram-mb 40 --clips idle,walk,attack,recoil

# 9. Rusty Engine Export & Admission Check
../puppet-studio/bin/puppet run "$CHAR" vdtm-export -- --name adventurer_base
rusty asset check "$CHAR/export/adventurer_base.vdtm.glb"
```
