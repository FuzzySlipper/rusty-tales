# wizardry-art sources

What made this module's runtime files. Nothing here is loaded or referenced
by the module; see `tales schema` and "Modules" in `docs/design.md`.

## `puppets/`: the enemy puppets

Each enemy folder is a puppet-studio character made with its generation
commands. `generation.json` records the template, style (models, LoRA,
sampler, prompt words), subject, colours, seeds, picks and fixes;
`candidates/` keeps the picked painting and weapon and `score.json`, which
ranks all candidates by the rig audits. `pose.json` is measured on the
painting (`pose.template.json` is the template's), and `audit.json` holds the
rig checks.

| Enemy | Template | Picked painting, weapon | Fixes |
| --- | --- | --- | --- |
| `bone_guard` | `humanoid-armsclear` | 9103, sword 9501 | `backfill: seethrough` |
| `dread_knight` | `humanoid-armsclear` | 9202, greatsword 9601 | `backfill: seethrough` |
| `cultist` | `humanoid-armsclear` | 9301, staff 9701 | `backfill: seethrough` |
| `gargoyle` | `beast-crouched-winged` | 9401 | `r_shoulder` at RTMW's 2.89-score point, checked on the painting (PS11) |
| `ghoul` | `humanoid-armsclear` | 9802, bare-handed | `backfill: seethrough` |

| `body_m`, `body_f` | `humanoid-armsclear` | 1103, 1203, bare-handed | none |

All seven pass every rig audit.

The bone guard, dread knight, cultist and ghoul fill what their limbs cover from
See-through layers (`<id>/seethrough/`, made by `tales puppet seethrough <id>
--comfy 192.168.1.20:8188`: 1280 px, 30 steps, seed 42, on the GPU lab). A
part with no layer keeps the smear: the dread knight's near arm and the
cultist's upper arms (`audit.json` `backfill.smeared`). Their arms are cut
along the layers' outlines rather than the joint capsules' straight lines (an arm
part the layers miss, such as the dread knight's near arm, keeps the capsules'
cut; see puppet-studio's experiments/segmentation-bakeoff/). The layers also give
the body back the clothing a cut put in an arm, so it no longer swings
with it: the dread knight's and bone guard's tabard edges, the ghoul's shirt
(`backfill.body_garments`). A new pick needs the layers made again. The gargoyle and the bodies use the smear. The ghoul was painted before the template asked
unarmed figures for open hands, so its claws are clenched into fists; a
repaint with `--from-record` composes the current prompt and asks for claws.

```bash
# Rebuild every rig from its record and re-export it (no GPU; byte-reproducible).
dotnet run --project src/RustyTales.Cli -- puppet rebuild modules/wizardry-art/source/puppets

# Repaint a character's recorded seeds (needs a ComfyUI host; check `art-tools status`), then rank and pick:
dotnet run --project src/RustyTales.Cli -- puppet generate modules/wizardry-art/source/puppets/bone_guard --from-record --comfy 192.168.1.20:8188
dotnet run --project src/RustyTales.Cli -- puppet pick modules/wizardry-art/source/puppets/bone_guard --score --weapon-seed 9501
dotnet run --project src/RustyTales.Cli -- puppet pick modules/wizardry-art/source/puppets/bone_guard --seed 9103 --weapon-seed 9501 --prune

# Rebuild live GPU Bone-Local VDTM rigs (bone_guard + bone_guard_plate, cultist, dread_knight, gargoyle):
dotnet run --project src/RustyTales.Cli -- puppet orbit guide modules/wizardry-art/source/puppets/bone_guard --pitch 25
dotnet run --project src/RustyTales.Cli -- puppet orbit run modules/wizardry-art/source/puppets/bone_guard --comfy 192.168.1.20:8188
dotnet run --project src/RustyTales.Cli -- puppet orbit bank modules/wizardry-art/source/puppets/bone_guard
dotnet run --project src/RustyTales.Cli -- puppet orbit vdtm-proxy modules/wizardry-art/source/puppets/bone_guard --comfy 192.168.1.20:8188
dotnet run --project src/RustyTales.Cli -- puppet orbit vdtm-export modules/wizardry-art/source/puppets/bone_guard
dotnet run --project src/RustyTales.Cli -- puppet orbit vdtm-engine modules/wizardry-art/source/puppets/bone_guard --out-dir modules/wizardry-art/puppets --name bone_guard --wardrobe outfit:plate=bone_guard_plate.vdtm --wardrobe head:plate=bone_guard_plate.vdtm
```

## `puppets/adventurer_m`, `adventurer_f`: the party's wardrobes

Each is a puppet-studio wardrobe (`wardrobe.json`) over a plain base body
(`body_m`, `body_f`): one puppet with `outfit` and `head` params, exported to
`puppets/adventurer_*.clm` and a sheet whose `"wardrobe"` names the choices.
`outfits/<id>.png` is the base painting dressed by a Qwen-Image-2.1 edit (head
kept by mask), `skin/<id>.png` that painting with bare skin recoloured magenta
(the layer cutter's matte), and `heads/<id>.png` the base painting with a new
head; each has the edit's record (`.json`: prompt, seed, inputs) beside it.
Every outfit was painted on both bodies in one side-by-side edit
(`"paired"`), so the man's and the woman's plate are one design.

```bash
# Re-cut and recompile both wardrobes from the paintings and re-export them (no GPU; also done by `puppet rebuild` above).
dotnet run --project src/RustyTales.Cli -- puppet wardrobe build modules/wizardry-art/source/puppets/adventurer_m

# A new outfit for both bodies, then a new head (needs a ComfyUI host with Qwen-Image-2.1 and ../asset-pipeline):
dotnet run --project src/RustyTales.Cli -- puppet wardrobe outfit modules/wizardry-art/source/puppets/adventurer_m modules/wizardry-art/source/puppets/adventurer_f \
  --id chain --describe "a long shirt of riveted mail to the knees over a padded gambeson, ..." --comfy 192.168.1.20:8188
dotnet run --project src/RustyTales.Cli -- puppet wardrobe head modules/wizardry-art/source/puppets/adventurer_f --id scarred --describe "..." --comfy 192.168.1.20:8188
dotnet run --project src/RustyTales.Cli -- puppet export-sheet modules/wizardry-art/source/puppets/adventurer_m \
  --module modules/wizardry-art --defs puppets.json --height 192 --world-height 0.98 --wear outfit=leather
```

Characters choose a body and head with a `look`, and the campaign's item
figures (`wizardry-delve/campaign.json`) say which outfit each armour puts on.

These need `../puppet-studio` (or `PUPPET_STUDIO`) with its core built and
`bin/puppet-studio setup-measure` run once. Each `tales-export.json` records
the export: 192 px frames, and world heights of 0.8, 1.15, 0.98 and 0.69
cells that keep the first four the size their original sprites had (the
ghoul, added later, stands 0.95). Export a new enemy the same way: `--height 192`, and a world height that sizes it beside
these. The full workflow is in
`.claude/skills/puppet-pipeline/SKILL.md` and `tales schema puppets`.

The earlier art in this module (walls, portraits, backdrop, shrine, skin) was
made before this folder existed; its recipe is the paragraph at the top of
`../PROVENANCE.md`.

## `icons/`: the item icons

`icons.json` records the style (the same Krea 2 Turbo and Retro Dark Fantasy
LoRA as the puppets), each item's description, the seeds painted and the
pick; `paintings/` keeps the picked 512 px painting of each. The mace was
repainted with a stricter description after both first seeds came out as axes.

```bash
# Re-export icons/<item>.png from the picked paintings (no GPU).
python3 modules/wizardry-art/source/icons/make_icons.py export

# Paint every item at the recorded seeds (or --only war_mace,...), then set "picks" in icons.json and export.
python3 modules/wizardry-art/source/icons/make_icons.py paint --comfy 192.168.1.20:8188
```

## `rigs/clockwork_sentinel`: the rigged model figure

`models/clockwork_sentinel.glb` is built from code alone; see
[`rigs/clockwork_sentinel/README.md`](rigs/clockwork_sentinel/README.md) to
regenerate it.

## `surfaces/`: the voxel surfaces

`crop.py` cuts the textures `surfaces.json` repeats across voxel areas' walls,
floors, ceilings and doors out of the catacomb wall set; see
`surfaces/README.md`.

## `relief/`: the crypt's voxel kit

`make_kit.py` writes `crypt_relief.json`, the pieces and the style that dress
the ossuary's walls, and the pictures of its timber and iron. A piece is drawn
from the front in boxes of cubes (`draw.py`); `tales schema voxel_kit`
describes what comes out.

```bash
python3 modules/wizardry-art/source/relief/make_kit.py
```
