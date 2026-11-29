# wizardry-art sources

What made this module's runtime files. Nothing here is loaded or referenced
by the module; see `tales schema` and "Modules" in `docs/design.md`.

## `puppets/`: the four enemy puppets

Each enemy folder is a puppet-studio character made with its generation
commands. `generation.json` records the template, style (models, LoRA,
sampler, prompt words), subject, colours, seeds, picks and fixes;
`candidates/` keeps the picked painting and weapon and `score.json`, which
ranks all candidates by the rig audits. `pose.json` is measured on the
painting (`pose.template.json` is the template's), and `audit.json` holds the
rig checks.

| Enemy | Template | Picked painting, weapon | Fixes |
| --- | --- | --- | --- |
| `bone_guard` | `humanoid-armsclear` | 9103, sword 9501 | none |
| `dread_knight` | `humanoid-armsclear` | 9202, greatsword 9601 | none |
| `cultist` | `humanoid-armsclear` | 9301, staff 9701 | none |
| `gargoyle` | `beast-crouched-winged` | 9401 | `r_shoulder` at RTMW's 2.89-score point, checked on the painting (PS11) |

All four pass every rig audit.

```bash
# Rebuild the rigs from the recorded picks and export them (no GPU; byte-reproducible).
modules/wizardry-art/source/puppets/rebuild.sh

# Paint new candidates (needs a ComfyUI host; check `art-tools status`), then rank and pick:
modules/wizardry-art/source/puppets/regenerate.sh 192.168.1.20:8188
../puppet-studio/bin/puppet-studio pick modules/wizardry-art/source/puppets/bone_guard --score --weapon-seed 9501
../puppet-studio/bin/puppet-studio pick modules/wizardry-art/source/puppets/bone_guard --seed 9103 --weapon-seed 9501 --prune
# then update the seeds in rebuild.sh and run it.
```

Both scripts expect `../puppet-studio` (or `PUPPET_STUDIO`) with its core built
and `bin/puppet-studio setup-measure` run once. Export heights (0.8, 1.15,
0.98 and 0.69 cells) keep each body the size the original sprites had.

The earlier art in this module (walls, portraits, backdrop, shrine, skin) was
made before this folder existed; its recipe is the paragraph at the top of
`../PROVENANCE.md`.
