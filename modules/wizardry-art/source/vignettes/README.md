# Wizardry Art — Narrative Vignettes

This directory holds the procedural source generator for `wizardry-art`'s layered
narrative motion plates (`modules/wizardry-art/vignettes/*.png`).

## Regenerating Runtime Files

```bash
python3 modules/wizardry-art/source/vignettes/generate_vignettes.py
```

This writes four 640×400 8-bit RGBA PNG layers to `modules/wizardry-art/vignettes/`:
- `catacomb_vault.png` — Layer 0: deep gothic stone nave & sealed iron sanctum
- `catacomb_mist.png` — Layer 1: swirling ash-mist & midground emerald braziers
- `catacomb_knight.png` — Layer 2: horned Dread Knight sentinel silhouette & foreground arches
- `catacomb_glow.png` — Layer 3: additive amber torchlight & emerald volumetric shafts

They are assembled declaratively in `modules/wizardry-art/vignettes.json` as
`wizardry-art:catacomb_intro_vignette` with `fx: ["catacomb_embers"]`.
