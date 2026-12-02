# Importing Dungeon Craft (UAF) & FRUA (`.DSN`) Designs

Rusty Tales ships two built-in pure-.NET importers for migrating Gold Box–style adventures into validated Rusty Tales modules:

1. **Stage 1 (`tales import uaf`)** — converts **Dungeon Craft (UAF)** flat-text databases (`items.txt`, `monsters.txt`, `spells.txt`, `classes.txt`, `baseclass.txt`, `races.txt`, `specialAbilities.txt`), level/event text files, and `.png` / `.bmp` / `.pcx` art.
2. **Stage 2 (`tales import frua`)** — converts **Forgotten Realms: Unlimited Adventures (FRUA)** `.DSN` binary folders directly (`GAME.DAT`, `GEO###.DAT`, `LEVEL###.DAT` / `EVENT###.DAT`, `STRG###.DAT`, `ITEMS.DAT`, `MONST*.DAT`, `.DAX` RLE archives, and `.TLB` image libraries) without requiring Windows `ConvertFRUA`.

Both importers automatically run `ModuleLoader.Load` and `ModuleGraphBuilder.Build`, emit ready-to-play modules, and write a machine-readable `conversion-report.json` beside the output directory listing counts, warnings, validation status, and any manual `TODO` stubs.

---

## Quick start

```bash
# 1a. Import a Dungeon Craft (UAF) design as a standalone Gold Box ruleset + campaign
dotnet run --project src/RustyTales.Cli -- import uaf path/to/uaf-design \
  --out imported/my-uaf --id my-uaf --title "My UAF Adventure" --json

# 1b. Or layer custom UAF items/monsters/spells onto modules/classic
dotnet run --project src/RustyTales.Cli -- import uaf path/to/uaf-design \
  --out imported/my-uaf --id my-uaf --base classic --modules modules --json

# 2. Import a binary FRUA (.DSN) folder directly, emitting extends/patch overrides onto classic
dotnet run --project src/RustyTales.Cli -- import frua path/to/MYMOD.DSN \
  --out imported/my-frua --id my-frua --base classic --modules modules --json

# 3. Inspect the machine-readable schema & event mapping from the CLI
dotnet run --project src/RustyTales.Cli -- schema import --json
```

### CLI flags

| Flag | Purpose |
| --- | --- |
| `--out <dir>` | Required output root. Writes `modules/<id>*` and `conversion-report.json`. |
| `--id <module-id>` | Campaign module ID (kebab-case); inferred from `design.txt`, `GAME.DAT`, or folder name when omitted. |
| `--title <title>` | Human-readable campaign title; inferred from metadata or module ID when omitted. |
| `--base <ruleset>` | Optional existing ruleset (for example `classic`). Emits an `<id>-ext` extension module with `extends`/`patch` overrides instead of a standalone `<id>-rules` ruleset. |
| `--modules <dir>` | Search directories used to resolve `--base` and validate the emitted modules (repeatable). |
| `--overwrite` | Allow writing into an existing non-empty output directory. |
| `--json` | Emit the full `conversion-report.json` payload to stdout. |

---

## Output layout

Each import writes three modular Rusty Tales packages plus `conversion-report.json`:

```text
<out>/
  conversion-report.json         # Counts, warnings, TODOs, validation & graph diagnostics
  modules/
    <id>-rules/  (or <id>-ext/)  # Standalone Gold Box ruleset, or extension layered onto --base
    <id>-art/                    # Normalized 8-bit RGBA PNGs + assets.json + fallback wall/sprites
    <id>/                        # Campaign: campaign.json, areas.json, events.json, encounters.json, ...
```

### Standalone ruleset vs. `--base classic`

- **Standalone (default):** Generates `<id>-rules` with descending Gold Box AC/THAC0, 5-coin exchange (`cp`/`sp`/`ep`/`gp`/`pp`), equipment slots, camp resting, paid training, and all converted races, classes, items, monsters, and spells. Best when a UAF design defines custom classes, races, or spell lists.
- **Layered (`--base classic`):** Generates `<id>-ext` (`kind: "extension"`, requiring `classic`) and wires references to `classic`'s currency (`classic:gold`), tracks (`classic:hit_points`, `classic:spells_1..5`), checks, and combat loop. In `tales import frua`, modified items or monsters matching `classic` IDs emit clean `extends` definitions or in-place `patch` overrides (`patches.json`).

---

## Event mapping reference

All standard Gold Box / FRUA / Dungeon Craft event types map onto native Rusty Tales primitives:

| UAF / FRUA event | FRUA opcode | Rusty Tales `event.kind` | Notes |
| --- | :---: | --- | --- |
| Combat | `1` | `combat` | Auto-creates an `encounter` definition; supports `defer_loot` + `on_win` / `on_lose` / `on_flee`. |
| Text Statement / Small Town / Tavern Tales | `2`, `5`, `7` | `text` | Resolves `STRG###.DAT` string IDs and attaches converted `picture` assets when present. |
| Camp / Rest | `3` | `rest` | Restores HP + spell tracks with `prepare: true`; maps camp ambush probability + encounter to `rest.ambush`. |
| Give Treasure | `4` | `treasure` | Awards currency & items directly, or emits a reusable weighted `loot-table` when probabilities are present. |
| Tavern / Inn | `6` | `tavern` | Roster management (`add`/`remove`/`swap`) and coin `pool`/`divvy`. |
| Temple | `8` | `temple` | Priced healing/restoration services (`serve <service> <member>`). |
| Shop | `9` | `shop` | Stocked merchant using `economy.sell_fraction` and optional `identify_fraction`. |
| Training Hall | `10` | `training` | Paid level advancement (`train <member>`) and optional `reclass`. |
| Vault / Bank | `11` | `vault` | Persistent strongbox storage (`deposit`, `withdraw`, `deposit-coin`, `withdraw-coin`). |
| Question Yes/No / List / Button | `12`, `13`, `14` | `menu` | Multi-option prompt with guaranteed unguarded fallback option. |
| Damage / Heal | `15`, `16` | `effect` | Non-combat `damage` / `heal` operation on the ruleset HP track. |
| Transfer Module / Stairs / Teleporter | `17` | `teleport` | Moves the party to the target area's entry point. |
| Who Tries | `18` | `check` | Prompts `member: "choose"` and branches on `on_success` / `on_failure`. |
| Who Pays | `19` | `pay` | Prompts `member: "choose"` (or `"party"`) for coin/item payment with `on_success` / `on_failure`. |
| Quest Stage / Set Variable | `20` | `set` | Auto-declares a typed `variable` in `variables.json` and updates it. |
| Logic Block | `21` | `branch` | Conditional branch against `campaign.var.<id>`. |
| Give Item / Take Item | `22`, `23` | `give` / `take` | Grants or removes item copies with `on_refused` fallback. |
| Add NPC / Remove NPC | `24`, `25` | `join` / `dismiss` | Auto-scaffolds NPC character definitions in `npcs.json`. |
| Gain Experience | `26` | `experience` | Awards shared or per-member XP. |
| End / End Game | `27` | `end` | Concludes the campaign cleanly. |
| Utilities / Custom GPDL | `28` / other | `text` + TODO | Emits a safe placeholder `text` event so validation stays green and logs a `TODO` in `conversion-report.json`. |

---

## Geometry & art conversion

- **Maps (`GEO###.DAT` / `Levels/*.txt`):**
  - First-person 16×16 (or custom-sized) grids translate N/E/S/W wall nibbles into Tales ASCII edge-wall `map` grids (`--`/`|` solid walls, `DD`/`D` doors, `SS`/`S` secret doors, plus `doors[]` entries with `pick`/`force` checks for FRUA locked doors).
  - Cell metadata (`zone`, `darkness`, `antimagic`, `spinner`, `once` triggers) maps directly to `area.cells`.
  - Overland maps (`overland = yes` or FRUA GEO bit 0) emit `view: "overhead"` areas with a generated `overland` `tileset` and 2D `tilemap`.
- **Art assets:**
  - `tales import uaf` normalizes `.png` (RGB, palette, grayscale, or RGBA), uncompressed 8/24/32-bit `.bmp`, and 8-bit 256-color RLE `.pcx` files into Engine-admissible 8-bit RGBA PNGs.
  - `tales import frua` unpacks SSI Gold Box `.DAX` signed-byte RLE archives and `.TLB` `"DATA"` libraries, decoding 4-bit EGA and 8-bit VGA (including 6-bit DAC palettes) blocks into 8-bit RGBA PNGs.
  - Monster combat icons are automatically wired into `figures.json` as `sheet` assets; starter procedural walls, heroes, and foes fill any missing slots so the campaign renders immediately in `RustyTales.Game`.

---

## Resolving `conversion-report.json` TODO stubs

Every non-declarative construct is recorded in `conversion-report.json` under `todos[]` with `kind`, `sourceFile`, `recordName`, `targetPath`, and `reason`:

| TODO `kind` | Meaning | How to resolve in Rusty Tales |
| --- | --- | --- |
| `gpdl-special-ability` | Dungeon Craft `[HookName]` GPDL script in `specialAbilities.txt`. | Replace with declarative `modifiers`, `conditions` (`each_turn`/`each_step`), `actions`, or `reactions` in `<id>-rules` / `<id>-ext`. |
| `gpdl-script` | GPDL script on an item, monster, spell, race, or class (`activate script*`, `savingThrowScript`, etc.). | Port to spell `effect` / `field` operations, item `use` / `combat_use`, or `check` definitions. |
| `gpdl-event-script` | Embedded GPDL script attached to a Dungeon Craft event. | Split into `set`, `branch`, `effect`, or `check` events (or a compact `scene` definition). |
| `ckit-hack` | Detected FRUA `CKIT.EXE`, `DIFF.TBL`, `*.PAT`, or `UASHELL.BAT` binary hack. | Inspect what the hack changed (class limits, custom spells, weapon tables, text) and express it cleanly as a `patch` or new definition in `<id>-ext`. |
| `unmapped-frua-event` / `unmapped-event-type` | FRUA `Utilities` opcode (`28`) or custom event kind. | Replace the emitted placeholder `text` event with the matching Tales `event` chain (`set`, `effect`, `teleport`, etc.). |

---

## Licensing & asset provenance

Importing a module does **not** grant redistribution rights for third-party content:

- Keep **original or openly licensed** content (OGL 1.0a, ORC, CC BY / CC BY-SA) separated by licence, with the full licence text and a `PROVENANCE.md` inside each module directory.
- Do **not** redistribute copyrighted TSR/SSI FRUA default art, wall sets, portraits, or commercial Gold Box text/modules. Replace any placeholder or proprietary art with original 8-bit RGBA PNGs (or rigged puppets via `tales puppet`) before publishing `.rpak` releases.

---

## Validating, playtesting, and packing an imported module

```bash
# 1. Validate the converted campaign and inspect its navigation graph
dotnet run --project src/RustyTales.Cli -- module validate imported/my-uaf/modules/my-uaf \
  --modules imported/my-uaf/modules --modules modules
dotnet run --project src/RustyTales.Cli -- module graph imported/my-uaf/modules/my-uaf \
  --modules imported/my-uaf/modules --modules modules --json

# 2. Run a deterministic headless playtest (and capture a golden transcript)
dotnet run --project src/RustyTales.Cli -- play \
  --campaign imported/my-uaf/modules/my-uaf \
  --modules imported/my-uaf/modules --modules modules \
  --script smoke.txt --seed 1 --combat-control auto --fail-on-refusal

# 3. Pack and install all three modules into the Game's module library (~/.local/share/rusty-tales/modules)
dotnet run --project src/RustyTales.Cli -- module pack imported/my-uaf/modules/my-uaf-ext --install --modules imported/my-uaf/modules --modules modules
dotnet run --project src/RustyTales.Cli -- module pack imported/my-uaf/modules/my-uaf-art --install --modules imported/my-uaf/modules --modules modules
dotnet run --project src/RustyTales.Cli -- module pack imported/my-uaf/modules/my-uaf --install --modules imported/my-uaf/modules --modules modules

# 4. Play live in RustyTales.Game (Title screen lists the installed campaign)
rusty dev --port 8787
```
