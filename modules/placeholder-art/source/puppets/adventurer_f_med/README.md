# adventurer_f_med (female adventurer fitted to `source.png` via `rusty-human`, `quality=medium`)

Female adventurer built end-to-end through Puppet Studio's `rusty-human` (`parahuman`) workflow (`orbit/rusty_human.json`). The body is fitted to `source.png` before the orbit guide is drawn, the guide is drawn from that dressed body, the proxy takes the guide's own body files, and the proxy stage then carves that body's cloth to the orbit's paintings, so one orbit gives paintings that sit on the mesh. There is no second (`--refine`) orbit pass. The export is a unified whole-head mesh with native `rusty-human` five-fingered hands.

## `orbit/rusty_human.json` highlights
- **Preset & modes:** `mpfb-wayfarer`, `mannequin_surface: "mannequin"` (the pose figure), `proxy_surface: "styled"` (also the orbit guide's surface), `quality: "medium"`
- **Portrait-fitted proportions & boots:** `frame.height=1.66`, `frame.armLength=1.08`, `frame.legLength=0.98`, `frame.headSize=1.02`, `body.shoulderWidth=0.88`, `body.waistWidth=1.08`, `body.hipWidth=0.94`, `body.armGirth=1.02`, `body.legGirth=1.05`, `body.muscle=0.60`, `outfit.bootHeight=1.18`, `outfit.bootCuffHeight=0.24`, `outfit.bootFlare=0.25`, `outfit.fit=0.88`, `outfit.fullness=0.20`, `style.hairVolume=0.65`
- **Garment lines:** `outfit.sleeveLength=1.0578`, `outfit.hemLength=-0.1076`
- **Pose:** `Portrait` (`arms=-16`, `forearms=8`, `armPitch=-1`, `legs=-5`)

## Build summary (2026-12-05, fourth build of the day, the first with carved cloth)

```bash
puppet run <char> orbit-guide -- --fit-source      # fit to source.png (outline, then garment lines), then draw the guide from the fitted body
puppet-studio orbit run <char> --comfy HOST:PORT --seed 610101 --prompt "$(cat orbit/prompt.txt)"
puppet run <char> orbit-bank
puppet run <char> proxy-mesh                       # takes the guide's own body, then carves its cloth to the bank: cloth.status = carved
puppet run <char> rig
puppet run <char> vdtm-pack -- --max-tex-dim 768
```

Rebuilt from the guide onward because `rusty-human`'s tunic changed again after the third build: the proxy stage only carves cloth on a body `rusty-human` still builds as the orbit was painted on it, and it no longer did. The third build's numbers are given beside this one's.

- **Front fit to `source.png` (`orbit/vdtm/source_fit_check.png`):** front IoU `0.906` for the fitted body, `0.911` with its cloth carved (third build: `0.905`).
- **Garment lines against the painting (`orbit/guide/guide.json` → `source_fit.garment_lines`):** sleeve end within `0.3 cm`, hem `3.4 cm` long, neckline `2.0 cm` high, hem `4.7 cm` wide (third build: sleeve end `3.4 cm` long, hem `8.1 cm` short). On this `rusty-human` `outfit.hemLength` brought the hem `2 cm` closer and then stopped helping; `outfit.neckDepth` and `outfit.hemFlare` still do not bring their lines closer.
- **Orbit guide (`orbit/guide/`):** drawn from `body.glb`, the `medium`/`styled` body (`25,828` verts / `50,488` tris, `0` clipped pixels over 73 frames at `1088px`). `body_parts.json` and `body.json` let the proxy stage take this body as it is.
- **Proxy (`orbit/vdtm/`):** the guide's body (`guide_matches_proxy: true`, `body_from: "guide"`) wearing `carved_outfit.json`. Cloth was carved from 8 bank views; the 16 views held back went from `0.8980` to `0.9038` overlap, so the carve was kept (`proxy.json` → `cloth`). The tunic moved on `563` of `1,664` vertices (mean `5.7 mm`, at most `23.9 mm` out and `14.9 mm` in), the breeches on `200` of `1,156` (at most `14.7 mm` out), the boots on `152` of `992`. 8-view fit to the orbit `0.906` (third build: `0.890`).
- **VDTM report (`orbit/vdtm/report.json`), this build / the third build:** views agree `95.5%` / `95.5%`, mesh with no paint `4.1%` / `4.6%`, paint off the mesh `6.1%` / `7.1%`, unseen area `26.9%` / `24.4%`, own-view error `4.45` / `4.42`. Why the unseen area grew has not been looked into.
- **What the carve itself did:** over all 24 bank views at `288px`, paint off the mesh fell from `5.7%` to `5.0%` of the painted area and mesh with no paint went from `5.3%` to `5.4%`; the rest of the gain over the third build is the re-fitted tunic. The carve closes the tunic's back and skirt against the paintings. What still leaves the mesh is the arms and hands, which the paintings hold a little further out and back, and the boot cuffs, which are wider on the mesh than painted; neither is cloth the carve reaches.
- **Rig (Puppet Studio `5415638`):** the walk used to push the toes out through the boots and the thigh skin through the breeches, because the Studio skinned each piece of this layered body on its own and smeared the coarse boots along the whole leg. Nested layers now take the same weights. Counted over the walk and attack clips from three sides, leg skin showing beyond what shows at rest went from about `14,000` pixels at worst to none. In `report.json` the walk no longer stretches or flips any triangle (was `0.13%` and `0.07%` of the surface at worst).
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view, `4.59 MB` on disk.
