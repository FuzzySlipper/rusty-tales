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
| `bone_guard`, `gargoyle`, `cultist`, `dread_knight`, `ghoul` | `puppets/*.clm`, `puppets/*.vdtm` (`*.vdtm.glb`, `*_color.png`, `*_depth.png`), `sprites/*.png` (`puppets.json`) | Live GPU Bone-Local VDTM rigs (`bone_guard` + modular `bone_guard_plate` wardrobe variant, `gargoyle`, `cultist`, `dread_knight`) with 14-bone skeletal clips (`idle`, `walk`, `attack`, `recoil`, `slash`) and 24-angle calibrated orbit atlases, alongside Catchlight `.clm` puppets and 48-frame 192 px fallback sheets; see below |
| `adventurer_m`, `adventurer_f` | `puppets/*.clm`, `sprites/*.png` (`puppets.json`) | Wardrobe puppets for the party: a man and a woman with four outfits (`leather`, `plate`, `vestments`, `robe`) and three heads each, with the same clips and 192 px sheets (the sheets show the leather outfit) |
| `skull_icon` | `icons/skull.png` | 32 × 32 encounter icon |
| `<item>_icon` (ten, one per Wizardry Delve item) | `icons/<item>.png` | 96 × 96 inventory icons, `sampling: "linear"`; see below |
| `crypt_relief` | `crypt_relief.json` | Voxel kit of the timbered crypt: plinths, posts, beams, burial niches, sconces and the plank door, drawn cube by cube in [`source/relief/make_kit.py`](source/relief/make_kit.py) |
| `catacomb_timber`, `catacomb_timber_upright`, `catacomb_iron` | `surfaces/catacomb_*.png` | 128 × 128 and 64 × 64 (iron), computed by the same script; their colours are measured on the door of `catacomb_wall` |
| `sanctum` | `backdrops/sanctum.png` | 320 × 200 gothic battle backdrop |
| `shrine` | `pictures/shrine.png` | 1280 × 200 animated 4-frame oracle shrine (320 × 200 frames, 4 fps) |
| `grimoire_*` | `skins/grimoire_*.png` | Gothic iron & candlelit parchment UI skin (`grimoire`) |

## Item icons

The ten item icons are original paintings generated on the 5090 GPU lab's
ComfyUI with Krea 2 Turbo and the `Retro_Dark_Fantasy_Illustration` LoRA
(strength `0.75`, 8 steps, 512 × 512), one prompt per item over a flat
charcoal canvas, then downscaled to 96 × 96. The prompts, seeds and picks are
in [`source/icons/icons.json`](source/icons/icons.json).

## Enemy puppets

The five enemies are Catchlight puppets built with
[puppet-studio](https://github.com/FuzzySlipper/puppet-studio) (MIT OR
Apache-2.0) from original paintings generated on the 5090 GPU lab's ComfyUI
with Krea 2 Turbo and the `Retro_Dark_Fantasy_Illustration` LoRA (strength
`0.75`, img2img at denoise `0.8` over puppet-studio template mannequins:
`humanoid-armsclear` and `beast-crouched-winged`). Their prompts, seeds,
picks and regeneration steps are in [`source/`](source/README.md).

## Party wardrobes

The adventurers are two plain base bodies (`body_m`, `body_f`) painted the same
way on the `humanoid-armsclear` template, each dressed by a puppet-studio
wardrobe. Every outfit and head is an original Qwen-Image-2.1 edit of its base
painting on the same GPU lab: each outfit was painted on both bodies in one
side-by-side edit so they share one design, then cut into a layer with a second
edit that marks bare skin. Prompts, seeds and steps are in
[`source/`](source/README.md).

## Custom UI Fonts & Combat Iconography (#11449)

- **Fonts (`fonts/KaTeX_*.ttf`, MIT/Expat — see `LICENSE-FONTS.txt`):** `KaTeX_Fraktur-Bold.ttf` (`grimoire_heading_font`), `KaTeX_Main-Regular.ttf` (`grimoire_body_font`), and `KaTeX_Typewriter-Regular.ttf` (`grimoire_mono_font`) from the KaTeX font collection (Khan Academy, Expat/MIT license).
- **Combat, Spell, Condition, Track, Currency & Reticle Icons (`icons/*.png`):** Original gothic emblems generated via `source/icons/generate_combat_icons.py` and exported/checked via `tales icon export` / `tales icon check` (`source/icons/combat_icons.json`).

## Rigged model figure

- **`clockwork_sentinel` (`models/clockwork_sentinel.glb`, `models.json`):** an original rigged brass automaton built entirely from code by [`source/rigs/clockwork_sentinel/make_rig.py`](source/rigs/clockwork_sentinel/README.md): boxes rigidly skinned to a 17-joint skeleton, three plain materials and five hand-keyed clips (`idle`, `walk`, `attack`, `hit`, `die`). No source art, external rig or third-party animation went into it.
