# wizardry-art sources

What made this module's runtime files. Nothing here is loaded or referenced
by the module; see `tales schema` and "Modules" in `docs/design.md`.

## `puppets/` — the four enemy puppets

| Path | What it is |
| --- | --- |
| `generate.py` | Every prompt, seed and model setting for the enemy paintings and weapons (Krea 2 Turbo + `Retro_Dark_Fantasy_Illustration` LoRA 0.75, img2img at denoise 0.8 over a recoloured mannequin, on `#00FF00`). |
| `mannequins/` | The flat-colour body templates from puppet-studio's poselock-trio; their poses match `pose.json`. |
| `assemble.py` | Cuts out weapons, keys green, measures each painting (`puppet-studio measure`) and builds each character. Nothing in it tunes joints or weapon angles by hand. |
| `<enemy>/` | puppet-studio character folders: `source.png` (the picked painting), `source_rgba.png`, `pose.json` (measured), `pose.template.json` (the mannequin's), `measurement.json` (RTMW keypoints and drift), `part_labels.png`, `character.json`, `assets/` (weapon), `audit.json`. |

Regenerate or add an enemy:

```bash
# 1. Paint candidates on a ComfyUI host (check `art-tools status` first).
python3 -I modules/wizardry-art/source/puppets/generate.py 192.168.1.23:8188 /tmp/wiz modules/wizardry-art/source/puppets/mannequins bone_guard weapon_bone_sword

# 2. Pick seeds in a picks.json ({"bone_guard": "/tmp/wiz/bone_guard_s9101.png", ...}) and build the rigs
#    (needs ../puppet-studio, or PUPPET_STUDIO=<path>, with `cargo build --release -p puppet-studio-cli`
#    and, once per machine, `bin/puppet-studio setup-measure`). Re-running it is byte-reproducible.
python3 modules/wizardry-art/source/puppets/assemble.py picks.json
#    Check each <enemy>/audit.json and build/audit/sheet.png: status "ok", or a PS07-PS11 warning naming its fix.

# 3. Export the runtime puppet, its fallback sheet and definition.
dotnet run --project src/RustyTales.Cli -- puppet export-sheet modules/wizardry-art/source/puppets/bone_guard \
  --module modules/wizardry-art --defs puppets.json --puppet --height 192 --world-height 0.75

# 4. Remove the rig build output before running the Game (the Engine stages every file under modules/).
rm -rf modules/wizardry-art/source/puppets/*/{build,baked,parts,label_overlay.png}
```

Picked seeds: bone guard `9101`, dread knight `9203`, shadow cultist `9302`,
crypt gargoyle `9401`; notched sword `9501`, spiked greatsword `9601`, skull
staff `9701`. World heights: 0.75, 1.09, 0.91 and 0.69 cells, which keep each
body the size the earlier sprites had.

Known rig warnings (puppet-studio audits; Den task 11239 tracks the fix):
the shadow cultist's left sleeve fringe lies along its robe (`PS08_LIMB_CONTACT`,
so the fringe swings out with the arm), and the crypt gargoyle's wing is
labelled as arm (`PS08`/`PS09`) with its right shoulder hidden by it (`PS11`).
The bone guard and dread knight pass.

The earlier art in this module (walls, portraits, backdrop, shrine, skin) was
made before this folder existed; its recipe is the paragraph at the top of
`../PROVENANCE.md`.
