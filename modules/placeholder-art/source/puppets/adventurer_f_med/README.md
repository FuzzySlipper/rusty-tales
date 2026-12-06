# adventurer_f_med (female adventurer fitted to `source.png` via `rusty-human`, `quality=medium`)

Female adventurer built end-to-end through Puppet Studio's `rusty-human` (`parahuman`) workflow (`orbit/rusty_human.json`). The body is fitted to `source.png` before the orbit guide is drawn, the guide is drawn from that dressed body, the proxy takes the guide's own body files, and the proxy stage then fits that body's arms, depth and boots and carves its cloth to the orbit's paintings, so one orbit gives paintings that sit on the mesh. There is no second (`--refine`) orbit pass. The export is a unified whole-head mesh with native `rusty-human` five-fingered hands.

## `orbit/rusty_human.json` highlights
- **Preset & modes:** `mpfb-wayfarer`, `mannequin_surface: "mannequin"` (the pose figure), `proxy_surface: "styled"` (also the orbit guide's surface), `quality: "medium"`
- **Portrait-fitted proportions & boots:** `frame.height=1.66`, `frame.armLength=1.08`, `frame.legLength=0.98`, `frame.headSize=1.02`, `body.shoulderWidth=0.88`, `body.waistWidth=1.08`, `body.hipWidth=0.94`, `body.armGirth=1.02`, `body.legGirth=1.05`, `body.muscle=0.60`, `outfit.bootHeight=1.18`, `outfit.bootCuffHeight=0.24`, `outfit.bootFlare=0.25`, `outfit.fit=0.88`, `outfit.fullness=0.20`, `style.hairVolume=0.65`
- **Garment lines:** `outfit.sleeveLength=1.0578`, `outfit.hemLength=-0.1076`
- **Pose:** `Portrait` (`arms=-16`, `forearms=8`, `armPitch=-1`, `legs=-5`). This is the pose the guide was drawn in. The proxy wears `orbit/vdtm/fitted_body.json`, the same body fitted to the orbit: `armsL=-14.5`, `armsR=-13`, `elbowFlexR=-4`, and `outfit.bootHeight=1.03`.

## Build summary (2026-12-06, sixth build: the fourth build's orbit, with arms, depth and boots fitted to it)

```bash
puppet run <char> orbit-guide -- --fit-source      # fit to source.png (outline, then garment lines), then draw the guide from the fitted body
puppet-studio orbit run <char> --comfy HOST:PORT --seed 610101 --prompt "$(cat orbit/prompt.txt)"
puppet run <char> orbit-bank
puppet run <char> proxy-mesh                       # takes the guide's own body, fits arms, then depth and boots, to the bank, then carves its cloth: arms, shape = fitted, cloth = carved
puppet run <char> rig
puppet run <char> vdtm-pack -- --max-tex-dim 768
```

The guide, orbit and bank are the fourth build's (rebuilt then because `rusty-human`'s tunic had changed); only `proxy-mesh`, `rig` and `vdtm-pack` ran again. The fifth build (Puppet Studio `d2e75b5`) fitted the arms; this one also fits depth and boots. The fifth build's numbers are given beside this one's.

- **Front fit to `source.png` (`orbit/vdtm/source_fit_check.png`):** front IoU `0.906` for the body the guide was drawn from. The proxy now reads `0.875` against `source.png`, down from `0.911` before any fit to the orbit: its arms and boots follow the orbit's paintings, which hold them a little differently from the portrait. Fitting each arm to `source.png` itself gains under `0.001`, so the guide's pose keeps one angle for the pair.
- **Garment lines against the painting (`orbit/guide/guide.json` → `source_fit.garment_lines`):** sleeve end within `0.3 cm`, hem `3.4 cm` long, neckline `2.0 cm` high, hem `4.7 cm` wide (unchanged from the fourth build). On this `rusty-human` `outfit.hemLength` brought the hem `2 cm` closer and then stopped helping; `outfit.neckDepth` and `outfit.hemFlare` still do not bring their lines closer.
- **Orbit guide (`orbit/guide/`):** drawn from `body.glb`, the `medium`/`styled` body (`25,828` verts / `50,488` tris, `0` clipped pixels over 73 frames at `1088px`). `body_parts.json` and `body.json` let the proxy stage take this body as it is.
- **Proxy (`orbit/vdtm/`):** the guide's body (`guide_matches_proxy: true`, `body_from: "guide"`), fitted by `fitted_body.json` and wearing `carved_outfit.json`. Each fit uses 8 bank views and is kept only if the 16 views held back overlap the body better (`proxy.json` → `arms`, `shape`, `cloth`).
  - **Arms:** the left arm went from `-16` to `-14.5`, the right to `-13` with its elbow `4` degrees straighter. Held-back views `0.8980` to `0.9079`.
  - **Depth and boots:** no depth handle (`body.chestDepth`, `body.belly`, `body.glutes`) fits the orbit better than where it stood; every step away scores lower. The boots came down, `outfit.bootHeight` `1.18` to `1.03`: the orbit paints the cuffs lower than the portrait's fit put them. Held-back views `0.9079` to `0.9126`.
  - **Cloth, carved on the body so fitted:** held-back views `0.9126` to `0.9179`. The tunic moved on `543` of `1,664` vertices (mean `5.6 mm`, at most `23.9 mm` out and `18.1 mm` in), the breeches on `202` of `1,156` (at most `14.7 mm` out), the boots on `151` of `992`.
  - 8-view fit to the orbit `0.920` (fifth build `0.914`, fourth `0.906`). Built from `rusty-human` `a3fabaeca1f1` with uncommitted edits (`proxy.json` → `source_build`).
- **VDTM report (`orbit/vdtm/report.json`), this build / the fifth / the fourth:** views agree `95.5%` / `95.5%` / `95.5%`, mesh with no paint `3.2%` / `3.7%` / `4.1%` (worst view `5.1%` / `5.7%` / `7.3%`), paint off the mesh `5.6%` / `5.5%` / `6.1%`, unseen area `26.2%` / `26.7%` / `26.9%`, own-view error `4.33` / `4.36` / `4.45` (worst view `6.02` / `6.06` / `7.23`). The unseen area is still above the third build's `24.4%`, and why has not been looked into.
- **What fitting the arms did (fifth build):** the figure's right arm was painted further from the body than the guide posed it, and that arm gained most: its unseen area went from `16.8%` to `13.1%`, and its error in motion from `0.75` to `0.41` over the walk and from `0.78` to `0.61` over the attack. The left arm reads a little better at rest (`0.33` to `0.31` as the camera turns) and worse in motion (`0.47` to `0.61` over the walk, `1.10` to `1.24` over the attack).
- **What is left:** the body sits where the orbit has it. Moved, leaned, turned or scaled any way (a centimetre, a degree, a percent), the fifth build's proxy overlaps the paintings less. Measured on the paintings at full size (`1088px`, `0.19 cm` a pixel), `4.4%` of the painted area lay off that proxy and `3.6%` of it within `1 cm` of the mesh, a rim all round the figure; `0.8%` reached further. Those thicker misses are the sleeve openings and armpits, the hands, the back seen at three-quarters, and the boot cuffs, which this build's lower boots took most of.
- **Rig (Puppet Studio `5415638`):** the walk used to push the toes out through the boots and the thigh skin through the breeches, because the Studio skinned each piece of this layered body on its own and smeared the coarse boots along the whole leg. Nested layers now take the same weights. Counted over the walk and attack clips from three sides, leg skin showing beyond what shows at rest went from about `14,000` pixels at worst to none. In `report.json` the walk no longer stretches or flips any triangle (was `0.13%` and `0.07%` of the surface at worst).
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view, `4.59 MB` on disk.
