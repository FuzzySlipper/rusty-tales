# adventurer_f_low (female modular adventurer via `rusty-human`, `quality=low`)

Modular female adventurer built end-to-end with `rusty-human` (`parahuman`, `mpfb-wayfarer`) for Pass 1 mannequin orbit guidance and Pass 2 `quality=low` parametric proxy (`9,344` verts / `15,588` tris), compared against `adventurer_f_med` (`quality=medium`).

## Parameters (`rusty-human`)
- **Preset:** `mpfb-wayfarer` (`quality=low`, `handedness=open`)
- **Params:** `frame.height=1.66`, `body.gender=0`, `body.hourglass=0.55`, `body.chestShape=0.45`, `body.nippleProjection=0`, `outfit.top=tunic`, `outfit.bottom=breeches`, `outfit.shoes=riding-boots`, `outfit.belt=cinched`, `style.hairStyle=bun`, `stance.arms=-11`, `stance.legs=-4`
- **Part breakdown:** `body: 10,048` tris, `head: 4,456` tris, `hand_r: 542` tris, `hand_l: 542` tris (`0` wrist-sliced verts)

## Build summary (2026-12-05)
- **Concept painting (`source.png`):** Krea 2 Turbo (`rusty-dagger-style-v1-krea2 @ 0.60`, `Retro_Dark_Fantasy_Illustration @ 0.35`, `denoise=0.74`) over `rusty-human` front stylized init (`mannequin.png`). Picked `candidates/seed-6101.png`.
- **Pass 1 orbit:** ComfyUI Wan 2.2 orbit (`seed=610101`) driven by `rusty-human` `surfaceMode='mannequin'` (`3,580` verts / `6,912` tris, `0.078 mm` joint delta vs `low`).
- **Pass 2 refine & VDTM:** `puppet-studio orbit vdtm --backend rusty-human --refine-only` (`IoU 0.7963 -> 0.8753`), `768px` 24-view `build/vdtm.rvdtm` (`4.42 MB` disk, `17.29 MB` VRAM).
