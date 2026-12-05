# adventurer_f_med (female adventurer fitted to `source.png` via `rusty-human`, `quality=medium`)

Female adventurer built and integrated end-to-end through Puppet Studio's `rusty-human` (`parahuman`) studio workflow (`orbit/rusty_human.json`), auto-fitted directly to `source.png` via `--fit-source` (`front_source_iou: 0.8858`), using `rusty-human` for every stage: simplified `mannequin` pose guide, 73-frame orbit guide, fitted `medium`/`styled` proxy mesh, Pass-2 orbit refinement, and unified whole-head + native `rusty-human` 5-fingered hands `.rvdtm` export.

## `orbit/rusty_human.json` highlights
- **Preset & modes:** `mpfb-wayfarer`, `mannequin_surface: "mannequin"`, `proxy_surface: "styled"`, `quality: "medium"`
- **Portrait-fitted proportions & boots (`--fit-source`):** `frame.height=1.66`, `frame.armLength=1.08`, `frame.legLength=0.98`, `frame.headSize=1.02`, `body.shoulderWidth=0.88`, `body.waistWidth=1.08`, `body.armGirth=1.15`, `body.muscle=0.40`, `outfit.bootHeight=1.13`, `outfit.bootCuffHeight=0.24`, `outfit.bootFlare=0.45`, `outfit.fit=0.88`, `style.hairVolume=0.65`
- **Pose:** `Portrait` (`arms=-16`, `forearms=8`, `armPitch=-11`, `legs=-5`)

## Build summary (2026-12-05)
- **Direct `source.png` front fit (`orbit/vdtm/source_fit_check.png`):** Front IoU `0.6325` → **`0.8858`** (`head 99.3%`, `shoulders 100.7%`, `chest 102.0%`, `thighs 100.0%`, `knees 100.5%`, `boot_cuffs 113.5%`).
- **Mannequin & Orbit Guide:** `puppet-studio mannequin build/render-guide` auto-dispatched from `orbit/rusty_human.json` (`surface=mannequin`, `3,580` verts / `6,912` tris, `0` clipped pixels, 73-frame `1088px` shaded + depth orbit guide).
- **Proxy Mesh & Pass-2 Refine:** `28,479` verts / `51,112` tris, Pass-2 align IoU **`0.8864`** (`95.8%` mean view agreement, `arm_r` error `6.73`, `head` error `4.67`, `0.0%` walk inverted/stretched faces).
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view (`4.65 MB` disk, `17.77 MB` VRAM), whole-head unified mesh (`body_only_indices == collar_end_index == index_count == 153,336`), native `rusty-human` 5-fingered hands from start to finish (`hand_slots: null`).
