# armor_leather_m (shared modular male leather armor outfit)

Shared full-body VDTM leather armor outfit built on the canonical `modular-base-front` male mannequin (`orbit/guide/mannequin.json`). Designed with a high standing buckled leather collar and bare wrists/hands so any male character's head (`adventurer_base`, `adventurer_b`, etc.) seats seamlessly inside the collar while their sampled skin palette automatically drives the parametric bare hands.

## Build summary (2026-12-03)

- **Reference:** Qwen-Image 2.1 depth pose-lock + Krea 2 Turbo `rusty-dagger-style-v1-krea2 @ 0.60` + `Retro_Dark_Fantasy_Illustration @ 0.35`. Picked seed `5301` (`figure 0.865`, `hands 0.730`).
- **Mesh & VDTM:** `32,000` tris (`h/320`), Pass 1 + Pass 2 `--refine-only` (`seed 530101`), `768px` 24-view VDTM (`--no-face`; head slot replaced at runtime by any modular male head).
- **Engine check:** `rusty asset check export/armor_leather_m.vdtm.glb` -> `admitted: true`, `diagnostics: []`.
