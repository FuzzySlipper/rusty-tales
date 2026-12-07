# Wizardry Art FX Source Workspaces

Editable FX authoring workspaces live here under `modules/wizardry-art/source/fx/<fx_id>/`
and are excluded from runtime bundles and module identity by `.rusty-exclude` (`source/**`).

Each workspace holds:
- `fx.json` — editable declarative FX recipe (particles, sprites, dynamic lights, decals, sound)
- `tales-export.json` — deterministic export target (`fx.json` or `combat_fx.json`) and last exported recipe hash
- `review-flags.json` — structured human-to-agent review flags (`too-noisy`, `style-drift`, `bad-timing`, `regen-flipbook`, etc.)
- `generation.json` *(optional)* — generated flipbook/decal/mask draft candidates and picked verdict

## Common commands

```bash
# List and validate FX workspaces
dotnet run --project src/RustyTales.Cli -- fx list modules/wizardry-art
dotnet run --project src/RustyTales.Cli -- fx validate modules/wizardry-art

# Scaffold a new style-linked FX workspace (reads source/style.json)
dotnet run --project src/RustyTales.Cli -- fx new modules/wizardry-art frost_nova --template impact --target combat_fx.json

# Deterministically rebuild all runtime FX definitions (zero GPU required)
dotnet run --project src/RustyTales.Cli -- fx rebuild modules/wizardry-art

# Open the Engine-backed Workbench FX Studio tab to tweak live and export
dotnet run --project src/RustyTales.Cli -- workbench modules/wizardry-delve
```
