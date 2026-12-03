# adventurer_b (second modular male VDTM character)

Second unarmed, unarmored male base figure built on the exact same `modular-base-front` 3D mannequin (`orbit/guide/mannequin.json`) as `adventurer_base` to validate cross-character modular equipment swaps, neck-to-neck collar alignment, automatic bare-hand skin palette transfer, and straight-on Face Fusion on a distinct face/skin-tone/beard silhouette.

## Build summary (2026-12-03)

- **Stage 1 & 2 reference:** Qwen-Image 2.1 depth pose-lock + Krea 2 Turbo `rusty-dagger-style-v1-krea2 @ 0.60` + `Retro_Dark_Fantasy_Illustration @ 0.35` + BiRefNet matting. Picked seed `5202` (`figure 0.866`, `hands 0.767`).
- **Mesh & VDTM:** `32,000` tris (`h/320`), Pass 1 + Pass 2 `--refine-only` (`seed 520201`), `768px` 24-view VDTM (`idle,walk,attack,recoil`), sockets `weapon_l, weapon_r, head_attach, shoulder_r, shoulder_l, back_attach`.
- **Face Fusion:** `128px/cell` (`512×256`, `196 KB`) Qwen-Image-2.1 + per-cell Krea 2 `k2-pixel128` (`denoise 0.20`, seed `5202`), 3D nose/jaw registration (`reg_corr 1.0`).
- **Engine check:** `rusty asset check export/adventurer_b.vdtm.glb` -> `admitted: true`, `diagnostics: []`.
