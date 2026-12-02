---
name: puppet-pipeline
description: Make, fix, regenerate or rebuild a Rusty Tales puppet figure (a monster or character drawn as a Catchlight .clm puppet in combat) with puppet-studio, including wardrobes (party bodies whose outfit and head swap with equipment and looks). Use when asked for a new animated enemy or character, a new outfit, armour look or head for the party, a weapon floating beside a hand, a limb dragging cloth or wings, a puppet audit warning PS07-PS11, or anything under a module's source/puppets/.
---

# Puppet pipeline (Rusty Tales)

The pipeline is puppet-studio's; follow its skill:
`../puppet-studio/.claude/skills/puppet-pipeline/SKILL.md` (a sibling checkout,
or `PUPPET_STUDIO`). `tales schema puppets` prints the same steps as `tales`
commands, and `tales puppet --help` lists them.

Rusty Tales specifics:

- Choose the view before the template (puppet-studio `docs/views.md`): it follows the module's combat
  `presentation`. `first_person` foes face the party: `--template lineup-front`. `side_view` figures:
  `--template battle-side`; `tactical`: `--template tactical-side`. Give either See-through backfill after the pick. `export-sheet` takes the
  sheet's `--faces` from the rig, so a lineup foe is never mirrored in first-person combat.
- A character lives in its module's `source/puppets/<id>/`:
  `tales puppet new <module-dir> <id> --template ... --style ... --subject ... --count 6 --note "..." --comfy HOST:PORT`
  paints round 1 of drafts and rigs each roughly for review.
- Patch picks: he opens the Tales Workbench (`http://<host>:4173/m/<module>/`, Puppets tab > Drafts), marks
  drafts, leaves notes and picks one. `tales puppet drafts <char-dir> --json` reads it back;
  `tales puppet generate <char-dir> --from chosen --strength 0.5 --count 4 --note "..." --comfy HOST:PORT`
  paints the next round over his pick. When he is happy, `tales puppet pick <char-dir> [--weapon-seed M] --prune`
  builds his pick. With nobody reviewing, `tales puppet pick <char-dir> --score` ranks drafts by the rig audits.
  Drafts are tool output under `source/` and never reach the module; commit `generation.json` (the rounds and
  verdicts) and, after the pick, the kept painting.
- Export once with `tales puppet export-sheet <char-dir> --module <module-dir> --defs puppets.json --puppet --height <px> --world-height <cells>`,
  matching the module's other figures (read their `tales-export.json`); it records its settings in
  `tales-export.json`. Point the monster's figure at the asset.
- puppet-studio is found as `PUPPET_STUDIO` (its checkout), `PUPPET_STUDIO_BIN`, PATH, or a
  `puppet-studio` checkout beside any folder above the working directory (worktrees included).
- `tales puppet rebuild <module-dir>/source/puppets` rebuilds every character,
  re-exports it, leaving its build and bakes for the Workbench's Puppets tab (which also bakes
  missing previews itself when opened, and every rig's on **Bake previews**; a wardrobe's
  previews are one per outfit and head, `puppet-studio wardrobe looks`)
  (the module's `.rusty-exclude` keeps `source/` out of the Game). Commit the
  module and its `source/`; build output is git-ignored.
- Where a moving limb reveals smear (PS08, or a smear wedge under a raised arm), or body
  cloth (a tabard edge) swings with an arm, try
  `tales puppet seethrough <char-dir> --comfy HOST:PORT` (a ComfyUI host with the See-through
  nodes: the GPU lab or a Strix Halo; wrap it in `art-tools usage run`). Commit the
  `seethrough/` layers it keeps, re-export with `tales puppet rebuild <char-dir>`, and switch
  back with `tales puppet backfill <char-dir> smear`.
- Art not made from a template starts with `tales puppet init <char-dir> --source <png> --pose <pose.json> --measure`;
  on a busy background add `--cutout alphaanything --describe "the whole figure" --comfy HOST:PORT` (den-m5 or the GPU lab)
  and compare `cutout/alphaanything.png` with `source_rgba.png` before rigging on.
- People who change clothes are wardrobes, not separate rigs: a plain base body per body type
  (picked like any character, bare-handed), then `tales puppet wardrobe new <module-dir>/source/puppets/<id> --base <body-dir> --body man`.
  Paint each outfit on every body in one call so they share a design:
  `tales puppet wardrobe outfit <wardrobe-dir> <other-wardrobe-dir> --id <id> --describe "..." --comfy HOST:PORT`;
  heads per body with `tales puppet wardrobe head`. `export-sheet <wardrobe-dir> --wear outfit=<id>` ships the puppet
  with the sheet's `"wardrobe"`. Look at the dressed paintings before building; repaint with another `--seed` if one drifts.
- Dress characters with data, never per-character art: a character's `look` (`sprite` and `choices`),
  and an item `figure` with `wears` for each piece of armour or clothing. `tales schema figure` and
  `tales schema puppets` give the fields; `tales character show` prints what a character's figure wears.
- **Orbit-backed 8-direction walkers & per-part view banks** (one approved painting → 8 unmirrored facings + dynamic 3D Z-order, zero mesh/splat):
  `tales puppet orbit guide <char-dir> --pitch 25` renders the native 3D capsule guide (zero Blender, compact fists matching template widths),
  `tales puppet orbit run <char-dir> --comfy HOST:PORT` runs 73-frame H3 REF2VA (~2.5 min on 5090),
  `tales puppet orbit bank <char-dir>` builds the 24-angle 3D-depth-aware part bank,
  `tales puppet orbit build <char-dir> [--interp] [--outfit name=dir] [--head name=dir] [--weapon <png>] [--mocap name=file.glb[:clip[:l|r]]]` compiles one runtime Catchlight `.clm` with live dynamic `ZOrder`, `facing` 0..7, modular outfits/heads, 3D weapon toggle, and retargeted glTF/GLB mocap clips (add `tales puppet orbit interp <char-dir>` + `--interp` for 2.5D optical-flow `Deform` mesh warping & alpha-compensated cross-fade with ~half the VRAM and zero angle-swap pops on slow turns / 300+ px combat figures),
  and `tales puppet orbit bake <char-dir> --clip walk --facing all8 [--interp] [--outfit-bank <dir>] [--weapon <png>] [--mocap <file.glb>]` bakes offline sheets exportable via `tales puppet export-sheet --clips walk_s,walk_sw,...`.
  Shared-guide modular wardrobes: `tales puppet orbit wardrobe <wardrobe-dir> --kind outfit|head --id <id> --comfy HOST:PORT` reuses the base body's identical orbit guide so outfits/heads align pixel-for-pixel across all 8 directions.
  Seamless 3D Bone-Local VDTM (fast ~20–35s 4-view `Hunyuan3D-2mv` voxel-remeshed proxy, zero splat baking): `tales puppet orbit vdtm-proxy <char-dir> --comfy HOST:PORT`, `tales puppet orbit vdtm-export <char-dir> [--mocap name=file.glb]` (packs compact portable `.rvdtm` binary <5 MB VRAM for live WGSL GPU rendering & GPU sheet baking), and `tales puppet orbit vdtm-bake <char-dir> [--gpu] --clip ... --facing all8 [--outfit-dir <dir>] [--head-dir <dir>] [--pitch 35] [--mocap <file.glb>]` bends a 14-bone Dual-Quaternion-skinned proxy (3-segment spine, rigid head/horns, independent planted ankles) while sampling the crisp unbaked 24-angle H3 paintings directly.
- Show it in game (AGENTS.md): `scripts/playtest-clip.sh` and the Workbench feed.
- Worked example: `modules/wizardry-art/source/puppets/` and its `../README.md`.
