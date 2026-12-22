# Importing Dungeon Craft (UAF) & FRUA (`.DSN`) Designs

Rusty Tales ships two built-in pure-.NET importers for migrating Gold Box–style adventures into validated Rusty Tales modules:

1. **Stage 1 (`tales import uaf`)** — converts **Dungeon Craft (UAF)** flat-text databases (`items.txt`, `monsters.txt`, `spells.txt`, `classes.txt`, `baseclass.txt`, `races.txt`, `specialAbilities.txt`), level/event text files, and `.png` / `.bmp` / `.pcx` art.
2. **Stage 2 (`tales import frua`)** — converts **Forgotten Realms: Unlimited Adventures (FRUA)** `.DSN` binary folders directly (`GAME001.DAT` / `GAME.DAT`, `GEO###.DAT` containers with `HDR`/`MAP`/`ENCR`/`STRG` sections, `ITEMS.DAT` 16-byte class table + `ITEM.DAT` 18-byte instance table, optional `VOCAB.TXT`, 398-byte `MONST*.DAT`, `.DAX` RLE archives, and `.TLB` image libraries) without requiring Windows `ConvertFRUA`.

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

| UAF / FRUA event | FRUA `ENCR` opcode | Rusty Tales `event.kind` | Notes |
| --- | :---: | --- | --- |
| Combat / Pick One Combat | `1`, `33` | `combat` | Auto-creates an `encounter` definition from all 6 monster slots; chains `on_win`. |
| Text Statement / NPC Says / Small Town / Tavern Tales | `2`, `14`, `22`, `37` | `text` | Decodes 6-bit packed `STRG` string IDs (up to 5 lines on `TextStatement`) and attaches `picture` assets. |
| Give Treasure / Combat Treasure | `3`, `25` | `treasure` | Converts 24-bit platinum, gems, jewelry, and up to 8 item IDs. |
| Damage | `4` | `effect` | Non-combat `damage` operation (`numAttacks`, `numDice`, `diceSides`, `dmgBonus`) on the HP track. |
| Stairs / Transfer Module / Teleporter | `5`, `11`, `34` | `teleport` | Moves the party to the target area's entry point or direct X/Y landing entry. |
| Training Hall | `6` | `training` | Paid level advancement (`train <member>`) and optional `reclass`. |
| Tavern | `7` | `tavern` | Roster management (`add`/`remove`/`swap`) and coin `pool`/`divvy`. |
| Shop | `8` | `shop` | Stocked merchant using `economy.sell_fraction` and optional `identify_fraction`. |
| Temple | `9` | `temple` | Priced healing/restoration services (`serve <service> <member>`). |
| Question Button / Question List | `10`, `21` | `menu` | Splits `^`-delimited `STRG` button/answer labels and routes each option to its chained event. |
| Add NPC / Remove NPC | `13`, `32` | `join` / `dismiss` | Auto-scaffolds character definitions in `characters.json`. |
| Utilities | `16` | `set` / `text` + TODO | Simple variable ops map to `set`; complex flags log a `TODO` in `conversion-report.json`. |
| Who Tries | `18` | `check` | Prompts `member: "choose"` and branches on `on_success` / `on_failure`. |
| Who Pays | `19` | `pay` | Prompts `member: "choose"` for coin payment with `on_success` / `on_failure`. |
| Vault | `24` | `vault` | Persistent strongbox storage (`deposit`, `withdraw`, `deposit-coin`, `withdraw-coin`). |
| Gain Experience | `26` | `experience` | Awards shared or per-member XP (`uint32` amount). |
| Camp | `29` | `rest` | Restores HP + spell tracks with `prepare: true`. |
| Quest Stage / Special Item | `35`, `38` | `set` | Auto-declares `frua_quest_<N>` / `frua_special_<N>` variables checked by `ENCR` event trigger conditions. |
| Question Yes/No | `36` | `menu` | Yes/No prompt routing to `yesEvent`/`noEvent` (with optional `yesText`/`noText` responses). |
| Guided Tour / Sounds / Password / Encounter | `12`, `15`, `17`, `20` | `text` + TODO | Emits a safe placeholder `text` event so validation stays green and logs a `TODO` in `conversion-report.json`. |

---

## Geometry & art conversion

- **Maps (`GEO###.DAT` / `Levels/*.txt`):**
  - Authentic 12,962-byte FRUA `GEO###.DAT` containers (`FORM`/`AMOD`/`HDR `/`MAP `/`ENCR`/`STRG`) read `height`/`width` at header offsets 26/27, wall/backdrop art slots at 28..35, 8 entry points at 38..69, area/zone names at 142..285, and 576 × 6-byte cells (`N/E/S/W` bytes, 1-based `ENCR` event index, backdrop/zone byte).
  - Wall classification combines the blockage high nibble (`0x00`..`0xF0`) with active wall-set slot metadata (`WallSlots[0..2]` + low nibble `1..15`) into Tales ASCII edge-wall `map` grids (`--`/`|` solid walls, `DD`/`D` doors, `SS`/`S` secret doors, `>`/`<`/`^^`/`vv` one-way asymmetric walls, plus `doors[]` entries with `pick`/`force` checks for locked doors).
  - Cell metadata (`zone`, `backdrop`, `event`, `once`, `facing`) and all valid entry points map directly into `areas.json`.
  - Overland maps (`overland = yes` or FRUA wall slots `255, 255, 255`) emit `view: "overhead"` areas with a generated `overland` `tileset` and 2D `tilemap`.
- **Art assets:**
  - `tales import uaf` normalizes `.png` (RGB, palette, grayscale, or RGBA), uncompressed 8/24/32-bit `.bmp`, and 8-bit 256-color RLE `.pcx` files into Engine-admissible 8-bit RGBA PNGs.
  - `tales import frua` unpacks SSI Gold Box `.DAX` signed-byte RLE archives and `.TLB` `"DATA"` libraries, decoding 4-bit EGA and 8-bit VGA (including 6-bit DAC palettes) blocks into 8-bit RGBA PNGs.
  - Monster combat icons are automatically wired into `figures.json` as `sheet` assets; starter procedural walls, heroes, and foes fill any missing slots so the campaign renders immediately in `RustyTales.Game`.

---

## Resolving `conversion-report.json` TODO stubs

Every non-declarative construct is recorded in `conversion-report.json` under `todos[]` with `kind`, `sourceFile`, `recordName`, `targetPath`, and `reason`:

| TODO `kind` | Meaning | How to resolve in Rusty Tales |
| --- | --- | --- |
| `gpdl-special-ability` | Dungeon Craft `[HookName]` GPDL script in `specialAbilities.txt`. | Replace with declarative `modifiers`, `conditions` (`each_turn` with `outside_combat`, or `each_step`), `actions`, or `reactions` in `<id>-rules` / `<id>-ext`. |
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
