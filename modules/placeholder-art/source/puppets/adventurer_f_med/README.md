# adventurer_f_med (female adventurer fully integrated with `rusty-human`, `quality=medium`)

Female adventurer built and integrated end-to-end through Puppet Studio's `rusty-human` (`parahuman`) studio workflow (`orbit/rusty_human.json`), using `rusty-human` for every stage: simplified `mannequin` pose guide, 73-frame orbit guide, fitted `medium`/`styled` proxy mesh, Pass-2 orbit refinement, and unified whole-head + native `rusty-human` 5-fingered hands `.rvdtm` export.

## `orbit/rusty_human.json` highlights
- **Preset & modes:** `mpfb-wayfarer`, `mannequin_surface: "mannequin"`, `proxy_surface: "styled"`, `quality: "medium"`
- **Fitted proportions & boots:** `frame.height=1.66`, `frame.headSize=1.02`, `body.gender=0`, `body.shoulderWidth=0.94`, `body.shoulderSlope=0.62`, `body.waistWidth=0.92`, `body.hipWidth=1.02`, `body.legGirth=1.04`, `outfit.top=tunic`, `outfit.bottom=breeches`, `outfit.shoes=riding-boots`, `outfit.bootHeight=0.95`, `outfit.bootCuffHeight=0.24`, `outfit.bootFlare=0.45`, `outfit.fit=0.88`, `style.hairStyle=bun`, `style.hairVolume=0.25`
- **Pose:** `Portrait` (`arms=-7`, `legs=-5`)

## Build summary (2026-12-05)
- **Mannequin & Orbit Guide:** `puppet-studio mannequin build/render-guide` auto-dispatched from `orbit/rusty_human.json` (`surface=mannequin`, `3,580` verts / `6,912` tris, `0` clipped pixels, 73-frame `1088px` shaded + depth orbit guide).
- **Proxy Mesh & Pass-2 Refine:** `28,255` verts / `50,676` tris, Pass-1 silhouette IoU **`0.8465`** -> Pass-2 refined IoU **`0.9157`** (`95.9%` mean view agreement, `0.0%` walk inverted/stretched faces).
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view (`4.44 MB` disk, `17.90 MB` VRAM), whole-head unified mesh (`body_only_indices == collar_end_index == index_count == 152,028`, no head cutting), native `rusty-human` 5-fingered hands from start to finish (`hand_slots: null`).
