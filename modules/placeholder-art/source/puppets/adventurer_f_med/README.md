# adventurer_f_med (female modular adventurer via `rusty-human`, `quality=medium`)

Modular female adventurer built end-to-end with `rusty-human` (`parahuman`, `mpfb-wayfarer`) for Pass 1 mannequin orbit guidance and Pass 2 `quality=medium` parametric proxy (`28,423` verts / `50,996` tris), compared against `adventurer_f_low` (`quality=low`).

## Parameters (`rusty-human`)
- **Preset:** `mpfb-wayfarer` (`quality=medium`, `handedness=open`)
- **Params:** `frame.height=1.66`, `body.gender=0`, `body.hourglass=0.55`, `body.chestShape=0.45`, `body.nippleProjection=0`, `outfit.top=tunic`, `outfit.bottom=breeches`, `outfit.shoes=riding-boots`, `outfit.belt=cinched`, `style.hairStyle=bun`, `stance.arms=-11`, `stance.legs=-4`
- **Part breakdown:** `body: 27,062` tris, `head: 17,480` tris, `hand_r: 3,228` tris, `hand_l: 3,226` tris (`0` wrist-sliced verts)

## Build summary (2026-12-05)
- **Concept painting (`source.png`):** Krea 2 Turbo (`rusty-dagger-style-v1-krea2 @ 0.60`, `Retro_Dark_Fantasy_Illustration @ 0.35`, `denoise=0.74`) over `rusty-human` front stylized init (`mannequin.png`). Picked `candidates/seed-6101.png`.
- **Pass 1 orbit:** ComfyUI Wan 2.2 orbit (`seed=610101`) driven by `rusty-human` `surfaceMode='mannequin'` (`3,580` verts / `6,912` tris, `0.068 mm` joint delta vs `low`).
- **Pass 2 refine & VDTM:** `puppet-studio orbit vdtm --backend rusty-human --refine-only` (`IoU 0.8031 -> 0.8740`), `768px` 24-view `build/vdtm.rvdtm` (`5.21 MB` disk, `17.91 MB` VRAM).
