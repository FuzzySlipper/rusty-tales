# Provenance: wizardry-art

Original 1990s dark-fantasy pen-and-ink and gouache artwork created for the
Rusty Tales **Wizardry Delve** first-person dungeon crawler showcase (generated
locally on Strix Halo via Krea 2 Turbo with `civitai_retro_dark_fantasy_krea2`
at strength `0.8`, seed `1993`, then flat-field de-vignetted, period-snapped
for seamless tiling, cut out cleanly against flat slate ground, and packed as
8-bit RGBA PNGs).

| Asset | File | Dimensions |
| --- | --- | --- |
| `catacomb_wall` | `walls/catacomb.png` | 512 × 128 (`wall`, `door`, `floor`, `ceiling`, 128 × 128 each) |
| `knight_portrait`, `priest_portrait`, `mage_portrait`, `rogue_portrait` | `portraits/*.png` | 96 × 96 portraits |
| `bone_guard`, `gargoyle`, `cultist`, `dread_knight` | `puppets/*.clm`, `sprites/*.png` (`puppets.json`) | Catchlight puppets with `idle`, `attack` and `recoil` clips, and the 48-frame sheets (≈ 195 × 192 frames) baked from them as picture and fallback; see below |
| `skull_icon` | `icons/skull.png` | 32 × 32 encounter icon |
| `sanctum` | `backdrops/sanctum.png` | 320 × 200 gothic battle backdrop |
| `shrine` | `pictures/shrine.png` | 1280 × 200 animated 4-frame oracle shrine (320 × 200 frames, 4 fps) |
| `grimoire_*` | `skins/grimoire_*.png` | Gothic iron & candlelit parchment UI skin (`grimoire`) |

## Enemy puppets

The four enemies are Catchlight puppets built with
[puppet-studio](https://github.com/FuzzySlipper/puppet-studio) (MIT OR
Apache-2.0) in its `examples/wizardry-delve/` folder, which holds the
character folders, `generate.py` (every prompt, seed and model setting) and
`assemble.py` (cut-out, joint fixes and build). The source art is original:
generated on den-nimo's ComfyUI with Krea 2 Turbo and the
`Retro_Dark_Fantasy_Illustration` LoRA at strength `0.75`, img2img at denoise
`0.8` over the poselock-trio mannequins recoloured per enemy, so each painting
fits a known `pose.json`. Picked seeds: bone guard `9101`, dread knight
`9203`, shadow cultist `9302`, crypt gargoyle `9401`; weapons: notched sword
`9501`, spiked greatsword `9601`, skull staff `9701`. The gargoyle fights
bare-handed.

`tales puppet export-sheet <char> --module modules/wizardry-art --defs puppets.json --puppet --height 192 --world-height <cells>`
writes each `.clm`, its baked sheet and its definition; the heights (0.75,
0.69, 0.91 and 1.09 cells) keep each body the size the earlier
sprites had. To add an enemy, add it to `generate.py`, pick a seed, run
`assemble.py`, then export it the same way.

