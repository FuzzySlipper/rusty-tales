# duelist_f (female sword-dancer on `rusty-human`'s `mpfb-dancer-clad` body, `quality=medium`)

A second test figure for the baked texture (`vdtm-texture`), started from nothing on 2026-12-06 to see whether the bake holds on a figure the pipeline builds as it stands, with nothing made for this figure alone. The body is `rusty-human`'s "Dancer Clothed" preset as it comes: sleeveless jerkin, sash, A-line skirt, boots, one long braid down the back. The proxy is that same `rusty-human` mesh, the one the orbit guide was drawn from (`proxy.json` → `guide_matches_proxy: true`, `body_from: "guide"`, `rusty-human` `43772d4`, clean). No head carve.

## Build (Puppet Studio `eded1ea`; the texture rebaked with `9cf5856`)

```bash
# orbit/rusty_human.json: preset mpfb-dancer-clad, medium, the pipeline's usual Portrait stance; no parameters of its own
puppet run <char> mannequin -- --pitch 25
puppet run <char> reference -- --poselock --name Duelist --pronoun She --seeds 7304,7305,7306,7307 --comfy HOST:PORT --subject "..."   # generation.json has the subject
puppet run <char> reference -- --pick-source 7304
puppet run <char> orbit-guide -- --fit-source
puppet-studio orbit run <char> --comfy HOST:PORT --seed 730401 --prompt "$(cat orbit/prompt.txt)"
puppet run <char> orbit-bank
puppet run <char> proxy-mesh -- --no-carve-head
puppet run <char> rig
puppet run <char> vdtm-pack -- --max-tex-dim 768
puppet run <char> vdtm-texture -- --view-res 1088
```

- **Concept (`source.png`, `candidates/`):** two rounds of pose-locked drafts over the body's mannequin. The first three (seeds `7301` to `7303`) brought the braid over the shoulder and slit or shortened the skirt, because the drafts are painted over the bare pose figure; the second round's subject says the braid hangs behind and the skirt closes all round, and seed `7304` was picked.
- **Fit to `source.png` (`orbit/vdtm/source_fit_check.png`, `orbit/guide/guide.json` → `source_fit`):** front overlap `0.751` to `0.823`. The painted skirt is fuller and about `18 cm` longer than the body's; `outfit.hemLength` did not bring the hem closer and was left. The fit instead widened the boot tops to fill the painted skirt's outline (`outfit.bootFlare` `1.25`, `outfit.bootHeight` `1.18`), and the orbit then painted those wide boot tops as a paler band under the skirt's hem. That is a wrong turn in the source fit, not in the bake, and it is left as the pipeline made it.
- **Orbit (`orbit/run.json`):** one pass, seed `730401`, `1088px`, 73 frames. The paintings follow the guide's body all the way round; the braid stays behind. The colours came out greyer than `source.png` (the plum skirt is a grey mauve) and the surface reads more like a render than gouache.
- **Proxy (`orbit/vdtm/`):** the guide's body, `27,268` verts / `53,192` tris. Arms fitted to the orbit (held-back views `0.9519` to `0.9563`); depth and boots kept as built; cloth carve tried and not kept (`0.9563` to `0.9577`, under the stage's bar). 8-view fit to the orbit `0.957` (`adventurer_f_med`: `0.921`).
- **VDTM report (`orbit/vdtm/report.json`):** views agree `97.2%`, paint off the mesh `3.5%` (worst view `5.7%`), mesh with no paint `1.2%`, own-view error `3.53` (worst view `7.09`; arms `7.3` and `6.8`). Unseen area `38.1%`: the legs under the skirt (`65%` of each leg) and the skirt's inside.
- **Baked texture (`orbit/vdtm/texture.png`, `textured.glb`, `texture_preview.png`, `texture.json`):** judged by eye on `texture_preview.png`, baked row under VDTM row.
  - **Head:** reads as one face from the front, both three-quarters and both profiles, and the hair and braid are one head of hair all round. Neither of `adventurer_f_med`'s two flaws is here: no patch on the chin, no band beside the nose. What is left on the head is small: a faint brown smudge under the jaw in profile, slight blotching on the cheeks from the front, and a ragged lower edge to the fringe. The paintings' heads needed less sliding to agree than the adventurer's (`7.3 mm` on average and `12.2 mm` at most, against `11 mm` and `20 mm`; where two paintings see the same piece of head they differ by `11.5` levels before and `5.7` after, against `15.7` and `6.9`).
  - **Body, first bake (Puppet Studio `eded1ea`, marched front painting first):** jerkin, sash, skirt, boots and braid held from every side at the size of the whole-figure strip, but close up the arms carried red streaks down their edges, the armholes and neckline were ragged (red and skin mixed in blotches), the fingers were speckled dark and the skirt's folds were mottled.
  - **Body, rebaked (Puppet Studio `9cf5856`; `texture.json` → `body`):** the body now takes the head's rule, each texel from the painting that faces it, and before the bake each painting's body is slid onto what the paintings before it put on the mesh (`22` paintings, `7.2 mm` on average and `12.9 mm` at most; where they see the same surface they differ by `7.4` levels before and `5.4` after). A painting seen square-on is shifted least by a mesh that is not quite the painted shape. The arms are clean, the armholes hold their line, the hands lost their speckle and the skirt is smoother. Still wrong: the neckline's piping is broken into teeth and there is red on the shoulder tops beside the neck (surface that faces up, which every painting sees at a slant), and a small dark smudge sits by the figure's left armpit from the front. Lining the paintings up without the facing rule changed little; the facing rule did most of it.
  - `1024px` atlas, `1,246` charts, `5.0 mm` a texel (`2.1 mm` on the head), `34%` of the atlas inside charts. Texels by how they were written: `55.4%` by a painting that faces them, `7.0%` by a more slanted one, `14.2%` carried from paint nearby, `23.4%` by no painting (legs and skirt lining, the proxy's per-vertex colour).
  - Whole-picture error against the paintings, for the record only: baked `10.50`, VDTM `3.27` (first bake `9.82`; `adventurer_f_med`: `12.46` and `3.70`). It went up because the paintings are moved before they are baked; the bake is judged by eye.
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view. `vdtm-export` has not been run.
