# adventurer_f_med (female adventurer fitted to `source.png` via `rusty-human`, `quality=medium`)

Female adventurer built end-to-end through Puppet Studio's `rusty-human` (`parahuman`) workflow (`orbit/rusty_human.json`). The body is fitted to `source.png` before the orbit guide is drawn, the guide is drawn from that dressed body, and the proxy is the same body, so one orbit gives paintings that sit on the mesh. There is no second (`--refine`) orbit pass any more. The export is a unified whole-head mesh with native `rusty-human` five-fingered hands.

## `orbit/rusty_human.json` highlights
- **Preset & modes:** `mpfb-wayfarer`, `mannequin_surface: "mannequin"` (the pose figure), `proxy_surface: "styled"` (also the orbit guide's surface), `quality: "medium"`
- **Portrait-fitted proportions & boots:** `frame.height=1.66`, `frame.armLength=1.08`, `frame.legLength=0.98`, `frame.headSize=1.02`, `body.shoulderWidth=0.88`, `body.waistWidth=0.92`, `body.armGirth=1.15`, `body.legGirth=1.02`, `body.muscle=0.60`, `outfit.bootHeight=1.18`, `outfit.bootCuffHeight=0.24`, `outfit.bootFlare=0.25`, `outfit.fit=0.88`, `outfit.fullness=0.40`, `style.hairVolume=0.65`
- **Pose:** `Portrait` (`arms=-16`, `forearms=6`, `armPitch=-1`, `legs=-5`)

## Build summary (2026-12-05, one orbit on the dressed body)

```bash
puppet run <char> orbit-guide -- --fit-source      # fit to source.png, then draw the guide from the fitted body
puppet-studio orbit run <char> --comfy HOST:PORT --seed 610101 --prompt "$(cat orbit/prompt.txt)"
puppet run <char> orbit-bank
puppet run <char> proxy-mesh                       # builds the guide's own body: guide_matches_proxy = true
puppet run <char> rig
puppet run <char> vdtm-pack -- --max-tex-dim 768
```

- **Front fit to `source.png` (`orbit/vdtm/source_fit_check.png`):** front IoU `0.8925` → **`0.9063`** under one solved camera (this portrait has no camera on record). Six handles moved: `armPitch -11 → -1`, `forearms 8 → 6`, `outfit.fullness → 0.40`, `body.legGirth 1.00 → 1.02`, `outfit.bootHeight 1.13 → 1.18`, `outfit.bootFlare 0.45 → 0.25`. `armPitch` moves the arms along the view axis, which a front portrait barely shows, so check the side views before trusting it.
- **Orbit guide (`orbit/guide/`):** drawn from `body.glb`, the `medium`/`styled` body (`26,340` verts / `51,520` tris, `0` clipped pixels over 73 frames at `1088px`), `guide_shape: "body"`. `mannequin.glb` is still the featureless pose figure.
- **Proxy (`orbit/vdtm/`):** the same mesh as the guide's (`guide_matches_proxy: true`), 8-view fit to the orbit **`0.900`** on the first orbit. The build before this one needed a second orbit for `0.893`.
- **VDTM report (`orbit/vdtm/report.json`), this build / the two-orbit build before it:** views agree `95.7%` / `96.0%`, mesh with no paint `3.5%` / `4.2%`, paint off the mesh `7.4%` / `6.9%`, unseen area `21.6%` / `22.5%`, own-view error `4.42` / `4.51`. About two thirds of the paint off the mesh lies within 1 cm of the mesh edge, all round the figure. The part further out is mostly the arms and hands, then the boots; the tunic hem and the hair are small. Shifting each painting to its best overlap does not remove it, so it is shape, not registration.
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view, `4.68 MB` on disk.
