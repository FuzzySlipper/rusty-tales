# adventurer_f_med (female adventurer fitted to `source.png` via `rusty-human`, `quality=medium`)

Female adventurer built end-to-end through Puppet Studio's `rusty-human` (`parahuman`) workflow (`orbit/rusty_human.json`). The body is fitted to `source.png` before the orbit guide is drawn, the guide is drawn from that dressed body, and the proxy takes the guide's own body files, so one orbit gives paintings that sit on the mesh. There is no second (`--refine`) orbit pass. The export is a unified whole-head mesh with native `rusty-human` five-fingered hands.

## `orbit/rusty_human.json` highlights
- **Preset & modes:** `mpfb-wayfarer`, `mannequin_surface: "mannequin"` (the pose figure), `proxy_surface: "styled"` (also the orbit guide's surface), `quality: "medium"`
- **Portrait-fitted proportions & boots:** `frame.height=1.66`, `frame.armLength=1.08`, `frame.legLength=0.98`, `frame.headSize=1.02`, `body.shoulderWidth=0.88`, `body.waistWidth=1.08`, `body.hipWidth=0.94`, `body.armGirth=1.02`, `body.legGirth=1.05`, `body.muscle=0.60`, `outfit.bootHeight=1.18`, `outfit.bootCuffHeight=0.24`, `outfit.bootFlare=0.25`, `outfit.fit=0.88`, `outfit.fullness=0.20`, `style.hairVolume=0.65`
- **Garment lines:** `outfit.sleeveLength=1.0705`, `outfit.hemLength=-0.0806`
- **Pose:** `Portrait` (`arms=-16`, `forearms=8`, `armPitch=-1`, `legs=-5`)

## Build summary (2026-12-05, third build of the day)

```bash
puppet run <char> orbit-guide -- --fit-source      # fit to source.png (outline, then garment lines), then draw the guide from the fitted body
puppet-studio orbit run <char> --comfy HOST:PORT --seed 610101 --prompt "$(cat orbit/prompt.txt)"
puppet run <char> orbit-bank
puppet run <char> proxy-mesh                       # takes the guide's own body: body_from = guide
puppet run <char> rig
puppet run <char> vdtm-pack -- --max-tex-dim 768
```

This build is no better than the one before it, and is kept because it is the one whose guide, paintings and proxy are a single body. `rusty-human`'s tunic code changed several times while it was being built: an earlier attempt today had the tunic skirt and elbow sleeves within 1 cm of the painting's, and was lost when the proxy stage rebuilt the body from a changed checkout. Rebuild once that code has settled.

- **Front fit to `source.png` (`orbit/vdtm/source_fit_check.png`):** front IoU `0.9046` under one solved camera (the build before: `0.9063`).
- **Garment lines against the painting (`orbit/guide/guide.json` → `source_fit.garment_lines`):** sleeve end `3.4 cm` long, hem `8.1 cm` short, neckline `2.0 cm` high. None could be brought closer on this `rusty-human`: `outfit.hemLength` jumps the hem `13 cm` between `-0.06` and `-0.07`, where the tunic skirt collapses to a short peplum at the belt, and the painted hem falls in that gap (reported on crew-board thread `den-01M94P4ZDNQXVBEBSMH95E02XM`).
- **Orbit guide (`orbit/guide/`):** drawn from `body.glb`, the `medium`/`styled` body (`25,984` verts / `50,800` tris, `0` clipped pixels over 73 frames at `1088px`). `body_parts.json` and `body.json` let the proxy stage take this body as it is.
- **Proxy (`orbit/vdtm/`):** the guide's body (`guide_matches_proxy: true`, `body_from: "guide"`), 8-view fit to the orbit `0.890` (the build before: `0.900`).
- **VDTM report (`orbit/vdtm/report.json`), this build / the build before it:** views agree `95.5%` / `95.7%`, mesh with no paint `4.6%` / `3.5%`, paint off the mesh `7.1%` / `7.4%`, unseen area `24.4%` / `21.6%`, own-view error `4.42` / `4.42`.
- **Where paint leaves the mesh (measured on the build before, 24 views):** about two thirds lies within 1 cm of the mesh edge, all round the figure. The part further out is mostly the arms and hands, then the boots. Shifting each painting to its best overlap does not remove it, so it is shape, not registration.
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view, `4.58 MB` on disk.
