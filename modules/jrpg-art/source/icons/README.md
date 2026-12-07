# JRPG Art — Combat & Spell Icons

Source paintings and manifest (`icons.json`) for `jrpg-art`'s combat action, spell,
and targeting reticle icons (`modules/jrpg-art/icons/*.png`).

## Regenerating & Auditing Runtime Icons

```bash
python3 modules/jrpg-art/source/icons/generate_jrpg_icons.py
dotnet run --project src/RustyTales.Cli -- icon export modules/jrpg-art
dotnet run --project src/RustyTales.Cli -- icon check modules/jrpg-art --display-size 24 --strict
```
