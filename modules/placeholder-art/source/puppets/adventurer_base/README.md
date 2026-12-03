# adventurer_base (modular base VDTM character)

An unarmed, unarmored neutral humanoid base body built end-to-end through all 9 Pipeline Lineage stages (unified 3D `mannequin` with palm-inward 5-fingered hands -> two-stage Qwen-Image 2.1 depth pose-lock + Krea 2 Turbo `rusty-dagger-style-v1-krea2` + BiRefNet matting -> H3 orbit -> fine `h/320` proxy + Pass 2 `--refine-only` -> `768px` 24-view VDTM). It serves as the modular base figure onto which helmets, armor, outfits, and socketed weapons (`weapon_l`, `weapon_r`, `head_attach`) attach at runtime.

## Current build (2026-12-03): Qwen poselock + `rusty-dagger-style-v1-krea2` + palm-inward hands

Totally new artwork built with one unified 3D mannequin pose (`hands: "relaxed"`, `hand_turn_deg: 0.0` — palms facing straight inward toward the thighs, thumbs forward, gently curled fingers, straight hip-width parallel boots) driving BOTH the initial front painting and the 360° orbit guide:

- **Stage 1 (pose lock):** Qwen-Image 2.1 + Fun ControlNet Union (`qwen_image_2.1_int8_convrot.safetensors` + `qwen_image_2.1_fun_controlnet_union_int8_convrot.safetensors`, `832×1216`, 25 steps, `cfg 1.0`, pure `txt2img`, `strength 0.90`, `end 0.72`) conditioned directly on `mannequin_depth.png` + border-lock `mannequin_mask.png` on `#30343b` slate.
- **Stage 2 (style & neural matte):** Krea 2 Turbo `img2img` (`8 steps`, `cfg 1.0`, `denoise 0.44`) with house-trained **`rusty-dagger-style-v1-krea2.safetensors` @ `0.60`** (`rd_gouache`) + `Retro_Dark_Fantasy_Illustration_krea2_3352765_epoch_8.safetensors` @ `0.35`, followed by ComfyUI `birefnet.safetensors` background matting so dark-slate breeches and leather never erode during chroma keying.
- **Picked draft:** Seed `5102` from `5101–5104` (`figure agreement 0.870`, `hands 0.697`: `hand_r 0.687`, `hand_l 0.707`, recorded in `generation.json` and overlaid in `reference_check.png`).
- **Mesh & VDTM:** `32,000` tris (`h/320` voxel remesh, `thicken=1.0`), Pass 2 proxy-guided orbit refinement (`--refine-only`, seed `510201`), `768px` max texture dimension (`24` views, `9.12 MB` `.rvdtm`), clips `idle,walk,attack,recoil`, sockets `weapon_l,weapon_r,head_attach`.
- **Modular parametric hand slots (automatic on every humanoid `vdtm-pack` + `vdtm-export`):** Exact planar wrist slicing at `-6.8 cm` along each forearm (`hand_parts.py`) splits `hand_r`/`hand_l` cleanly for zero-ms switching to Catmull-Clark parametric `fist_r`/`fist_l` and `open_r`/`open_l` (`assets/parametric_hands.npz`, regenerated via `node scripts/bake_parametric_hands.mjs`), auto-centered on the cut-ring centroid, auto-scaled from bilateral baked hand breadth, and shaded with a procedural 3-stop `shadow -> mid -> lit` skin palette sampled from the calibrated orbit cutouts (baked into both `.rvdtm` `skin_palette` and `.vdtm.glb` `COLOR_0` for `RustyTales.Game` `VdtmFigure.SetHands`).
- **Straight-on Face Fusion (`orbit/vdtm/face_atlas.png` + `face_calib.json`):** Generated via `puppet-studio orbit vdtm-face` (Qwen-Image-2.1 512px cells + per-cell Krea 2 Turbo `rusty-dagger-style-v1-krea2 @ 0.50` + `k2-pixel128 @ 0.45` at `denoise 0.20`, seed `5102`, 8 expression/viseme cells `neutral, blink, talk_ah, talk_oh, talk_ee, smile, angry, surprised`, packed at `128px/cell` `512×256` `218 KB` for a 1:1 texel match with the `768px` VDTM head, 3D nose-tip + jaw-bend registration, auto-bounded interior mouth/eye oval + skin/contrast harmonization + Sticky Face Mode). Embedded automatically in `build/vdtm.rvdtm` and exported to `export/adventurer_base.vdtm_face.png`.

| Metric | Pass 1 (mannequin guide) | Pass 2 (`--refine-only`, matched `ref_front` + head reg) |
| --- | --- | --- |
| Alignment IoU (`fit.align_iou`) | `0.8817` | **`0.9400`** |
| Multi-view agreement (`fit.views_agree.mean`) | `0.9597` (`min 0.9448`) | **`0.9705`** (`min 0.9549`) |
| Perforation (`fit.perforation.holes_mean`) | `0.21` | **`0.17`** (`max area 0.0001`) |
| Paint cut off by mesh (`fit.paint_cut_off.mean`) | `5.88%` | **`2.49%`** |
| Mesh without paint (`fit.proxy_without_paint.mean`) | `5.69%` | **`2.68%`** |
| Own-view MAE (`own_view.mae`) | `7.69` (`head 4.91`) | **`4.89`** (`worst block 13.03`, `worst view 7.15`) |
| Rotation `pop_ratio` (`pitch 0°` / `60°`) | — | **`5.97`** / **`3.33`** (`head hard_switch 0.0024` / `0.0002`) |
| `walk` stretch / inside-out | `0.06%` / `0.01%` (`p99 1.141`) | **`0.06%` / `0.01%`** (`p99 1.139`) |
| `attack` stretch / inside-out | `1.57%` / `0.04%` (`p99 1.260`) | **`1.58%` / `0.04%`** (`p99 1.258`) |
| Engine `rusty asset check` | — | **`admitted: true`**, `diagnostics: []` |

### Rebuild (current pipeline)

```bash
CHAR=modules/placeholder-art/source/puppets/adventurer_base

# 1. Verify 3D mannequin with palm-inward 5-fingered hands (mannequin.json)
../puppet-studio/bin/puppet run "$CHAR" mannequin -- --pitch 25

# 2. Two-stage Qwen poselock -> Krea 2 rusty-dagger-style-v1-krea2 + BiRefNet matte, then pick 5102
../puppet-studio/bin/puppet run "$CHAR" reference -- --poselock --comfy 192.168.1.20:8188 \
  --seeds 5101,5102,5103,5104 --finish warm-pulp --denoise 0.44 --style-strength 0.60 --retro-strength 0.35 \
  --name "Modular Base Adventurer (Rusty Dagger v1)" --subject "<subject in generation.json>"
../puppet-studio/bin/puppet run "$CHAR" reference -- --pick-source 5102

# 3. Unified mannequin orbit guide, H3 360° orbit (seed 510201), and 24-view cutout bank
../puppet-studio/bin/puppet run "$CHAR" orbit-guide
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet-studio orbit run "$CHAR" --comfy 192.168.1.20:8188 --seed 510201
../puppet-studio/bin/puppet run "$CHAR" orbit-bank

# 4. Fine 32k h/320 proxy mesh + Pass 2 proxy-guided orbit refinement
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet run "$CHAR" proxy-mesh -- --tris 32000 --voxel-div 320
../puppet-studio/bin/puppet run "$CHAR" rig
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet run "$CHAR" proxy-mesh -- --refine-only

# 5. Rig, Face Fusion atlas, pack 768px VDTM, export to Engine, and validate
../puppet-studio/bin/puppet run "$CHAR" rig
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet-studio orbit vdtm-face "$CHAR" --comfy 192.168.1.20:8188 --seed 5102
../puppet-studio/bin/puppet run "$CHAR" vdtm-pack -- --max-tex-dim 768 --max-vram-mb 40 --clips idle,walk,attack,recoil
../puppet-studio/bin/puppet run "$CHAR" vdtm-export -- --name adventurer_base
rusty asset check "$CHAR/export/adventurer_base.vdtm.glb"
```

---

## Earlier builds (2026-12-02 archive)

### Style & Resolution (earlier Brom/Elmore mix)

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
