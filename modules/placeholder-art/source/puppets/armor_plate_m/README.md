# armor_plate_m (shared modular male plate armor outfit)

Shared full-body VDTM blued-steel plate armor outfit built on the canonical `modular-base-front` male mannequin (`orbit/guide/mannequin.json`). Designed with a curved steel gorget around the neck so any male character's head (`adventurer_base`, `adventurer_b`, etc.) swaps seamlessly onto the body, paired with dark blued-steel parametric gauntlets (`hand_tint=steel`).

## Build summary (2026-12-03)

- **Reference:** Qwen-Image 2.1 depth pose-lock + Krea 2 Turbo `rusty-dagger-style-v1-krea2 @ 0.60` + `Retro_Dark_Fantasy_Illustration @ 0.35`. Picked seed `5404` (`figure 0.886`, `hands 0.718`).
- **Mesh & VDTM:** `32,000` tris (`h/320`), Pass 1 + Pass 2 `--refine-only` (`seed 540401`), `768px` 24-view VDTM (`--no-face`; head slot replaced at runtime by any modular male head).
- **Engine check:** `rusty asset check export/armor_plate_m.vdtm.glb` -> `admitted: true`, `diagnostics: []`.
