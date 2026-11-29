---
name: puppet-pipeline
description: Make, fix, regenerate or rebuild a Rusty Tales puppet figure (a monster or character drawn as a Catchlight .clm puppet in combat) with puppet-studio. Use when asked for a new animated enemy or character, a weapon floating beside a hand, a limb dragging cloth or wings, a puppet audit warning PS07-PS11, or anything under a module's source/puppets/.
---

# Puppet pipeline (Rusty Tales)

The pipeline is puppet-studio's; follow its skill:
`../puppet-studio/.claude/skills/puppet-pipeline/SKILL.md` (a sibling checkout,
or `PUPPET_STUDIO`). `tales schema puppets` prints the same steps as `tales`
commands, and `tales puppet --help` lists them.

Rusty Tales specifics:

- A character lives in its module's `source/puppets/<id>/`:
  `tales puppet new <module-dir> <id> --template ... --style ... --subject ... --seeds ... --comfy HOST:PORT`.
- Rank and pick: `tales puppet pick <char-dir> --score`, then
  `tales puppet pick <char-dir> --seed N [--weapon-seed M] --prune`.
- Export once with `tales puppet export-sheet <char-dir> --module <module-dir> --defs puppets.json --puppet --height <px> --world-height <cells>`,
  matching the module's other figures (read their `tales-export.json`); it records its settings in
  `tales-export.json`. Point the monster's figure at the asset.
- puppet-studio is found as `PUPPET_STUDIO` (its checkout), `PUPPET_STUDIO_BIN`, PATH, or a
  `puppet-studio` checkout beside any folder above the working directory (worktrees included).
- `tales puppet rebuild <module-dir>/source/puppets` rebuilds every character,
  re-exports it and removes rig build output (the Engine stages every file
  under `modules/`). Commit the module and its `source/`.
- Show it in game (AGENTS.md): `scripts/playtest-clip.sh` and the Workbench feed.
- Worked example: `modules/wizardry-art/source/puppets/` and its `../README.md`.
