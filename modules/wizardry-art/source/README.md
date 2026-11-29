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
| `bone_guard` | `humanoid-armsclear` | 9103, sword 9501 | none |
| `dread_knight` | `humanoid-armsclear` | 9202, greatsword 9601 | none |
| `cultist` | `humanoid-armsclear` | 9301, staff 9701 | none |
| `gargoyle` | `beast-crouched-winged` | 9401 | `r_shoulder` at RTMW's 2.89-score point, checked on the painting (PS11) |
| `ghoul` | `humanoid-armsclear` | 9802, bare-handed | none |

All five pass every rig audit. The ghoul was painted before the template asked
unarmed figures for open hands, so its claws are clenched into fists; a
repaint with `--from-record` composes the current prompt and asks for claws.

```bash
# Rebuild every rig from its record and re-export it (no GPU; byte-reproducible).
dotnet run --project src/RustyTales.Cli -- puppet rebuild modules/wizardry-art/source/puppets

# Repaint a character's recorded seeds (needs a ComfyUI host; check `art-tools status`), then rank and pick:
dotnet run --project src/RustyTales.Cli -- puppet generate modules/wizardry-art/source/puppets/bone_guard --from-record --comfy 192.168.1.20:8188
dotnet run --project src/RustyTales.Cli -- puppet pick modules/wizardry-art/source/puppets/bone_guard --score --weapon-seed 9501
dotnet run --project src/RustyTales.Cli -- puppet pick modules/wizardry-art/source/puppets/bone_guard --seed 9103 --weapon-seed 9501 --prune
```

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
