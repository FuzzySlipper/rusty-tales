# Rusty Tales

A **modular, offline, data-and-TypeScript game framework, authoring workbench,
and runtime** built on [Rusty Engine](https://github.com/FuzzySlipper/rusty-engine)
— with classic RPG systems (Unlimited Adventures / Dungeon Craft, Ultima,
Wizardry, and 16-bit JRPGs) as its richest built-in suite, alongside composable
spatial, simulation, scripting, and UI primitives that also support first-person
shooters, immersive sims, tactical games, and puzzle games.

Players run **campaign modules** built on **ruleset modules** and dressed by
**asset modules**, each authored, validated, and distributed independently as
Engine content containers (`.rpak`). Authors (human or AI agents) build games
as readable JSON, expressions, and bounded TypeScript scripts, inspect and
playtest them in the local **Tales Workbench**, verify them headlessly with the
`tales` CLI, and play or host them in the desktop/browser runtime.

- **2D, 3D, voxel, terrain, and continuous worlds:** mix classic 3D first-person
  edge-wall dungeons, 2D overhead auto-tiled maps (`tileset` + multi-layer
  `tilemap` supporting `4bit`, `wall_top`, `blob47`, and coordinate-seeded
  `variants`), greedy and Dual-Contouring reconstructed `voxels` with runtime
  density sculpting, walls that break and a `voxel_kit` that dresses them in
  small cubes, paged `terrain`, kit-based `mesh_kit`, continuous 3D
  `place_mesh` / sector worlds, and `continuous` free-movement areas inside the
  same campaign.
- **Flexible clocks, combat, and simulation:** drive areas with turn-based,
  stepped, real-time, real-time-with-pause, or movement-driven Superhot clocks.
  Conditions, calendar events, and script timers run in due-time order during
  steps and time jumps, including when a calendar changes the clock speed.
  Use on-map tactics bodies (with physics ragdolls, active motor drives, and
  severable figure parts), structured systemic interactions (substances, tags,
  and environmental propagation), or event-driven turn-based combat (one fighter
  at a time, or simultaneous turns planned together and resolved at once) in
  orthographic 3D `tactical` grids, eye-level `first_person` lineups, and
  `side_view` formations — all sharing `IGridTopology` + `GridSearch` and
  `"layout": "from_area"` projection.
- **Bounded TypeScript & customizable UI:** ship module logic as deterministic
  TypeScript scripts (`scripts/`, compiled by `tales module validate` and run
  by Jint) with custom commands, hooks, timers, events, world/physics/voxel
  queries, and persisted state. Customize HUD panels, skins, rebindable
  `controls`, and module-owned `title_screen` flows.
- **Integrated [Asset Studio](https://github.com/FuzzySlipper/asset-studio) pipeline & viewers:**
  [Asset Studio](https://github.com/FuzzySlipper/asset-studio) is built specifically
  to integrate with Rusty Tales — providing the multi-project Studio Hub (cross-project
  overview, tasks, docs, review feed, and playtest links), parametric/generative asset
  pipelines (icons, portraits, tilesets, wall sets, glTF meshes, and Bone-Local VDTM
  puppets via `asset-studio.json`), and zero-server Web Component viewers
  (`<as-vdtm-viewer>`, `<as-mesh-viewer>`, `<as-sprite-player>`, `<as-tileset-tester>`)
  embedded directly inside `tales workbench`.
- **Tales Workbench (`tales workbench`):** local Studio SPA for inspecting
  navigation flow, 2D auto-tiled maps, event/scene graphs, Art & Assets
  (tileset 3×3 auto-tile seam tester, animated sprites, wall sets, audio, UI
  skins), agent-readable review pins (`tales review`), an embedded **Puppets**
  tab (`puppet-studio`), and a browser-streamed **Playtest** tab with deep-jump
  and quick-pinning. One server holds every module, switched from its module
  menu, and `scripts/workbench-service.sh` keeps it running as a user service.
- **Modular genre starter kits & showcase workspace:** scaffold a validated
  workspace in one command (`tactical-dungeon`, `first-person-crawler`,
  `classic-jrpg`), or play the standalone showcase workspace in the sibling
  `tales-shorts` repository (`sample-crypt`, `tactical-expedition`,
  `wizardry-delve`, `crystal-keep`, `ultima-vale`, plus systemic escape rooms).
- **Layered procedural generation (`tales gen`):** `generator` definitions
  stack steps (rooms, corridors, cellular caves, fixed-point noise channels,
  hand-made `fragment` stamps, scatter, placement and wave function collapse
  over terrain tiles) with expression rules,
  retry until their required checks pass, and emit ordinary first-person or
  overhead areas. Draws are keyed by seed, instance and layer, so
  `tales gen run|bake|sample` reproduce exactly; baked areas keep a recipe in
  `source/gen/`, and `--onto` runs a generator over a hand-made area, locking
  its cells. An area can name a generator and seed (`generate`) to be made at
  load, a teleport can name a generator and an instance key to make an area
  for the campaign's seed in play (saves keep the key and remake it), and a
  campaign variable can `pick` its start value from the seed. The Workbench's
  **Procgen** tab steps through a generator's layers and tunes its values live;
  `tales gen run --set <path>=<value>` tries a change and `tales gen set` writes
  it into the generator file, keeping its layout. See
  `tales schema generator`, `gen-steps` and `noise`.
- **Low-friction authoring & pure-.NET Core:** multi-definition JSON arrays,
  `extends` inheritance, `patch` overrides, compact `scene` dialogue graphs,
  scoped schema discovery (`tales schema --module`), standalone `puppet-studio`
  baked sheet export (`tales puppet`), and pure-.NET deterministic RNG/rules
  with zero Engine dependency in `RustyTales.Kernel` and `RustyTales.Core`.

See [docs/design.md](docs/design.md) for the module format and runtime contract,
[docs/authoring-workspaces.md](docs/authoring-workspaces.md) for module authoring
best practices (ruleset/art/campaign separation, bounded TypeScript, and paired
repositories), and [docs/architecture.md](docs/architecture.md) for current code
owners.

---

## Installing Tales

A prebuilt Tales release has the desktop player and the `tales` CLI, plus the
.NET runtime, TypeScript's native compiler and the content packer they use. An
author needs no .NET SDK, Node.js, `rusty` or checkout of this repository.
Releases are published on this repository's GitHub Releases as `tales-v<version>`,
for linux-x64 and win-x64 (the last macOS build is 0.1.1). On Windows the player
needs a Vulkan driver (or DX12 fallback).

```bash
curl -fsSL https://raw.githubusercontent.com/FuzzySlipper/rusty-tales/main/scripts/install-tales.sh | sh
```

On Windows, in PowerShell:

```powershell
irm https://raw.githubusercontent.com/FuzzySlipper/rusty-tales/main/scripts/install-tales.ps1 | iex
```

This installs the `tales` command ([scripts/release/tales.sh](scripts/release/tales.sh)).
It runs the release that the workspace's `tales.json` pins (`"tales": { "version" }`,
which `tales workspace new` writes) of the workspace the command acts on: its
`--campaign` or `--module` (`tales play --campaign ../my-game/modules/my-game`,
a packed `.rpak` counting where it sits; the last one when repeated), the path
a `workspace` or `module` command names (`tales workspace build ../my-game`),
`tales module new`'s `--dir`, else the current directory, or else the default
one. Dependency directories (`--modules`) never decide. The release decides
this, reading the arguments as the command does: `tales` starts the default
release, and when the command's workspace pins another one, that release
hands the command back and `tales` runs it on the pinned release. A release's
own `tales`, run directly, refuses such a command instead. `tales` fetches a
pinned release into the Tales cache (`~/.cache/rusty-tales/pairs/<version>`,
`%LOCALAPPDATA%\rusty-tales` on Windows) the first time it's needed, and after
that it works offline. `tales --install-release [<version>]` changes the
default.

```bash
tales workspace new my-game --kit tactical-dungeon
cd my-game
tales workspace build                  # validate, including compiling scripts
tales play --campaign modules/my-game --modules modules --script scripts/smoke.txt --seed 1
tales workspace launch                 # the desktop player, playing the workspace from source
tales workspace export                 # packed .rpak modules in exports/
tales workspace export --web site      # and a browser page in site/ that plays them
```

`tales workspace export --web <dir>` writes a folder of static files: the
release's prebuilt browser page with the exported modules (and any module they
require that the page doesn't carry with the same files) in its `modules/`, listed in its
`product-bootstrap.json` so the page installs them before Tales starts, and
opening on the workspace's campaign. Serve it from any static web server
(over `https`, or on `localhost`) and open it in a Chromium-family browser
with WebGPU; the page runs no debug commands. A source build has no prebuilt page: pass one built with
`rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --web <page>`
as `--page <page>`.

`scripts/release/package.sh <out>` stages a release for the machine it runs
on, and `scripts/release/smoke.sh` checks its archive as an author meets it:
installed by the public installer, then offline with no Node.js, .NET SDK or
rusty, through a TypeScript edit, play, export (with a browser page) and the player, which must
open its own window (`package.sh` builds it with window output; `rusty dev`
keeps streaming to a browser page).
`.github/workflows/release.yml` builds and checks every platform's release
and, on a `tales-v<TalesVersion>` tag, publishes them.

## Quick start (players & local dev)

Requires the .NET 10 SDK, `curl`, and `tar` on Linux x64 (Clang and zlib
development headers for NativeAOT). Install the Rusty Engine CLI once:

```bash
curl -fsSL https://raw.githubusercontent.com/FuzzySlipper/rusty-engine/main/scripts/install-rusty.sh | bash
```

Then from this repository:

```bash
rusty status
rusty install
TALES_WORKSPACES=. rusty dev --port 8787
```

Open the URL printed by `rusty dev`. `Directory.Build.props` sets
`RustyTales.Game` as the default project, so `rusty dev` and `rusty build` need
no `--project` flag. `product.rpak` ships only Tales' shared `.wgsl` shaders
(no built-in demo campaigns), so pass `TALES_WORKSPACES=<workspace>` (or `.` in
this checkout) to mount workspace modules from source; clicking **Refresh** on
the title screen repacks changed modules without a restart.

### Playing & controls
- **Exploration:** arrows or WASD move and turn in 3D first-person areas, or
  step cardinally (north/east/south/west) in 2D overhead tilemap areas; `X`
  turns around, `L` looks, digits choose menu options, `/` focuses the
  collapsible command bar, `F9` toggles the in-game Workbench bridge.
- **Combat:** supports `tactical`, `first_person`, and `side_view` modes, with
  click-to-preview / click-to-confirm tactical movement, click-to-target
  reticles with click-site error feedback, floating combat text over sprites and
  portraits, per-character manual or automatic control, and mid-battle
  save/resume.
- **Character Forge & Stable:** displays rolled scores alongside class/race
  requirements and persists ruleset-bound characters across campaigns with
  fail-open import. A character receives a campaign-local ID when it enters an
  adventure; reordering or renaming it does not change that ID or the owner in
  its item addresses. Scripts name characters by that ID
  ([docs/migrations/characters-by-id.md](docs/migrations/characters-by-id.md)).
- **Multiplayer:** host from the title screen's **Play together** panel and
  share the invite; the host runs Core, players vote on menus and control their
  own characters in combat.
- **Dev console & live CLI:** under `rusty dev --live-debug`, `rusty-live-debug`
  exposes `tales.help`, `tales.state`, `tales.observe`, `tales.act`, `tales.wake`,
  `tales.seat-*`, `tales.campaigns`, `tales.start`, `tales.play`, `tales.goto`,
  `tales.tp`, `tales.event`, `tales.heal`, `tales.combat-view`, and `tales.quit`
  (also reachable via `tales live list|observe|act|play|history|wake|watch|seat|cmd`,
  `tales playtest stage|spawn|list|stop`, `tales replay list|export`, and optional
  `tales notes` per-session notebooks; start with
  [docs/agent-playtesting.md](docs/agent-playtesting.md), or see
  [docs/solo-agent-play.md](docs/solo-agent-play.md) and
  [docs/pair-gaming-sherpa.md](docs/pair-gaming-sherpa.md)).

---

## Quick start (authoring & Workbench Studio)

The `tales` CLI is self-describing and every command supports `--json`.

### 1. Open Tales Workbench (visual Studio + streamed Playtest)

```bash
# Inspect any campaign or asset module in the local Studio UI (default http://127.0.0.1:4173/)
dotnet run --project src/RustyTales.Cli -- workbench modules/ultima-vale

# Or serve every module in modules/: the header's Module menu switches between them (each at /m/<id>/)
dotnet run --project src/RustyTales.Cli -- workbench --modules modules

# Keep that running as a systemd user service on http://<host>:4173/ (restart after Workbench or Core code changes)
scripts/workbench-service.sh install
scripts/workbench-service.sh restart

# Optional: pass a puppet-studio character workspace for the embedded Puppets tab
dotnet run --project src/RustyTales.Cli -- workbench modules/ultima-vale --puppets ../puppet-studio/examples/poselock-trio
```

Workbench includes **Flow Overview**, **2D Area Maps** (auto-tiled canvas +
reachability), **Events & Scenes**, **Art & Assets** (including the Tileset
3×3 auto-tile seam tester), **Puppets** (embedded `puppet-studio serve`, which bakes
missing rig and wardrobe-look previews when the tab opens and on **Bake previews**, plus
one-click sheet export), **FX Studio**, **Procgen** (step through a generator's
layers, compare seeds, change values and write them back, each with its
`tales gen` command), **Review Queue**, **Diagnostics**, and a live
browser-streamed **Playtest** tab (`rusty dev --output stream --live-debug`).

### 2. Scaffold from a genre starter kit

```bash
# List available genre kits (tactical-dungeon, first-person-crawler, classic-jrpg)
dotnet run --project src/RustyTales.Cli -- schema kits

# Scaffold a complete workspace (scoped ruleset, starter art, campaign, smoke script, kit guide)
dotnet run --project src/RustyTales.Cli -- workspace new my-tale --kit classic-jrpg --id my-tale --title "My Tale"

# Inspect only this campaign's active stats, actions, items, spells, characters, and asset slots
dotnet run --project src/RustyTales.Cli -- schema --module my-tale/modules/my-tale
```

### 3. Validate, review, puppet-export, and playtest headlessly

```bash
# Validate and stage all authored modules in the workspace
dotnet run --project src/RustyTales.Cli -- workspace build my-tale

# Read human review pins & puppet spatial flags for agent workflows
dotnet run --project src/RustyTales.Cli -- review list modules/ultima-vale --json

# Export a rigged puppet-studio character as a tight-union multi-clip sprite sheet
dotnet run --project src/RustyTales.Cli -- puppet export-sheet ../puppet-studio/examples/poselock-trio/hero_sword \
  --module modules/ultima-vale --clips idle,attack,recoil:hit --height 160 --json

# Make an animated puppet enemy in a module's source/ (see .claude/skills/puppet-pipeline/SKILL.md):
# paint a round of drafts, have them reviewed in the Workbench (Puppets tab > Drafts), paint the
# next round over the pick, and build the final pick.
dotnet run --project src/RustyTales.Cli -- puppet new modules/wizardry-art ghoul --template humanoid-armsclear \
  --style retro-dark-fantasy --subject "a gaunt grey ghoul in rags" --count 4 --note "first look" --comfy HOST:PORT
dotnet run --project src/RustyTales.Cli -- puppet drafts modules/wizardry-art/source/puppets/ghoul --json
dotnet run --project src/RustyTales.Cli -- puppet generate modules/wizardry-art/source/puppets/ghoul \
  --from chosen --strength 0.5 --count 4 --note "longer claws, per the note" --comfy HOST:PORT
dotnet run --project src/RustyTales.Cli -- puppet pick modules/wizardry-art/source/puppets/ghoul --prune
dotnet run --project src/RustyTales.Cli -- puppet export-sheet modules/wizardry-art/source/puppets/ghoul \
  --module modules/wizardry-art --defs puppets.json --puppet --world-height 0.9

# Rebuild every puppet of a module from its records (no GPU; byte-reproducible)
dotnet run --project src/RustyTales.Cli -- puppet rebuild modules/wizardry-art/source/puppets

# Run a seeded headless playtest (fails on any refused command)
dotnet run --project src/RustyTales.Cli -- play \
  --campaign my-tale/modules/my-tale \
  --modules my-tale/modules \
  --script my-tale/scripts/smoke.txt \
  --seed 1 --fail-on-refusal

# Simulate combat balance over 200 seeded runs
dotnet run --project src/RustyTales.Cli -- sim combat \
  --module modules/classic --party ada.json,brom.json --encounter ogre --runs 200

# Pass 30 days with nobody playing, and check that how they are split changes nothing
dotnet run --project src/RustyTales.Cli -- sim world my-tale/modules/my-tale \
  --modules my-tale/modules --days 30 --check-splits
```

Play live against your working checkout without installing:

```bash
TALES_WORKSPACES=$PWD/my-tale rusty dev
```

A browser playtest page (`rusty build --web <page> --live-debug`) plays it
after `tales workspace pack my-tale --out <page>/workspace` and
`talesWorkspace.reload('workspace/')` in the page; see
[docs/authoring-workspaces.md](docs/authoring-workspaces.md).

### 4. Pack, install, and distribute modules

```bash
# Export independent .rpak containers for every module in the workspace
dotnet run --project src/RustyTales.Cli -- workspace export my-tale

# Install directly into the Game's module library (Title screen -> Refresh picks it up)
dotnet run --project src/RustyTales.Cli -- workspace install my-tale

# Publish to GitHub Releases or fetch a published campaign with its dependencies
dotnet run --project src/RustyTales.Cli -- module release modules/my-campaign --repo alice/my-campaign
dotnet run --project src/RustyTales.Cli -- module get github:alice/my-campaign
dotnet run --project src/RustyTales.Cli -- module updates --install
```

The Game's title screen also includes a **Modules** browser to preview, install,
update, and remove published module repositories. Installed containers live in
`$TALES_MODULE_LIBRARY` (default `$XDG_DATA_HOME/rusty-tales/modules`, or
`~/.local/share/rusty-tales/modules`).

### 5. Bounded TypeScript scripts & pairing a standalone module repository

Data declares, bounded TypeScript decides, and heavy or shared mechanisms
promote into `RustyTales` C#. A module can carry TypeScript scripts (`"scripts"`
in its `module.json`) for module-specific hooks, lifecycle handlers, timers, and
custom commands — all running in stock Tales with zero custom C# build step.
A module can also declare reusable behaviors (`scripts.behaviors`) that a
campaign attaches to board objects with per-placement config; `tales module
inspect <module> behaviors` lists them with an attachment example. A world
away from the player runs as `scripts.simulations`: groups that Tales wakes when
they are due (`tales module inspect <module> simulations`), and which can direct
people until the player meets them. Scripts
read the map through `world.cell`, `world.path`, `world.raycast`,
`world.in_sight`, `world.nearby`, `world.air_at`, `world.water_at` and
`world.seen_through`, and `set_modifier`/`clear_modifier`
keep keyed runtime modifiers on stats, checks, prices, XP and loot.
`tales module validate` generates a typed `scripts/out/tales.d.ts` from the
registered domains and loaded definitions and compiles to git-ignored
`scripts/out/` with TypeScript 7's native compiler: a Tales release carries it,
and a source build runs the same version through `npx` (Node.js 20+). Playing
needs neither.

```bash
dotnet run --project src/RustyTales.Cli -- module validate tests/Fixtures/volley-workspace/modules/volley-tale
dotnet run --project src/RustyTales.Cli -- schema scripts
```

A standalone game or conversion repository (`ruleset` + `assets` + `campaign`)
records the `rusty-tales` commit it targets and runs via its generated
`tales.mjs` driver:

```bash
dotnet run --project src/RustyTales.Cli -- workspace pair ../my-game
cd ../my-game
node tales.mjs tales module validate modules/my-world
node tales.mjs dev
```

See [docs/authoring-workspaces.md](docs/authoring-workspaces.md) for the full
module authoring & paired-workspace playbook (including ruleset vs. campaign
boundaries, auto-bridged TS APIs, cross-module panel reads, and Asset Studio
integration). External C# module baking (`"native"` in `module.json`,
`tales schema native`) is currently shelved in favor of Data + bounded TS +
promoting shared mechanisms into Tales C#, and a build bakes only when asked to; existing fixtures still verify with
`dotnet build src/RustyTales.Cli -p:TalesWorkspaces=$PWD/tests/Fixtures/volley-workspace`.

### 6. Import a Dungeon Craft (UAF) or FRUA (.DSN) design

See [docs/importing-frua-uaf.md](docs/importing-frua-uaf.md) (or `tales schema import`) for the full migration guide, event mapping table, and `conversion-report.json` TODO workflow.

```bash
# Convert a Dungeon Craft flat-text design directory into standalone Tales modules + conversion-report.json
dotnet run --project src/RustyTales.Cli -- import uaf path/to/uaf-design --out imported-out --id my-uaf --json

# Or convert a binary FRUA (.DSN) directory directly, layering modified monsters/items onto classic
dotnet run --project src/RustyTales.Cli -- import frua path/to/module.dsn --out imported-frua --base classic --modules modules --json
```

---

## Authoring building blocks

Discover exact schemas and examples directly from the CLI:

```bash
dotnet run --project src/RustyTales.Cli -- --help
dotnet run --project src/RustyTales.Cli -- schema                  # overview of all definition types & topics
dotnet run --project src/RustyTales.Cli -- schema tileset          # 2D tile palettes, auto-tiling & combat tile traits
dotnet run --project src/RustyTales.Cli -- schema scene            # compact multi-step NPC dialogue & hub graphs
dotnet run --project src/RustyTales.Cli -- schema patch            # override fields on a required module's definitions
dotnet run --project src/RustyTales.Cli -- schema events --json    # event kinds (shop, rest, temple, combat, check, ...)
dotnet run --project src/RustyTales.Cli -- schema domains           # registered domains and what each adds
dotnet run --project src/RustyTales.Cli -- schema character-capabilities --json # registered capability block shapes
dotnet run --project src/RustyTales.Cli -- schema media --json     # image, sheet, sampling, audio & slot rules
dotnet run --project src/RustyTales.Cli -- schema puppets --json   # puppet-studio workspace contract & export workflow
dotnet run --project src/RustyTales.Cli -- schema live-combat      # suspended manual combat script commands
dotnet run --project src/RustyTales.Cli -- authoring list --json   # embedded campaign-authoring workflow & templates
```

- **Grouped definition files:** any `.json` file in a module may hold a single
  definition object or a JSON array of definitions (`$[i].field` diagnostics).
- **Inheritance & overrides:** any non-patch definition may set `"extends"` to
  inherit and override fields from another visible definition of the same type
  (setting an optional field to `null` removes it); `extension` and `campaign`
  modules may override required modules' definitions with `"type": "patch"`.
- **2D Tilemaps & Ultima IV contextual combat:** `area` definitions support
  `"view": "overhead"` with multi-layer auto-tiled `tilemap`s (`4bit`,
  `wall_top`, `blob47`, `variants`), `encounter`s support both authored
  `tilemap` battlefields (driving passability, movement cost, and line of sight)
  and `"layout": "from_area"` to project surrounding 3D dungeon doorways or 2D
  overhead slices directly onto the tactical grid.
- **Compact scenes & dialogues:** `"type": "scene"` writes branching NPC
  conversations, stateful topics, skill checks, item grants, and service
  handoffs as one readable graph that lowers deterministically into validated
  events with reachability, menu-softlock, and loop checking.
- **Saves & slots:** saves use Core's `IStateStore` (`SaveSlots` and
  `CharacterStableStore`, backed by Engine persistence in `.runtime/persistence`
  under `rusty dev` and reachable from the CLI via `tales play --store`).
- **Live session recording & synthetic replay:** running the Game under
  `rusty dev` automatically records per-session gameplay commands to
  `.runtime/sessions/<session>.jsonl` (override with `$TALES_SESSION_LOG_DIR`,
  or `off` to disable). Inspect a live session with `tales live history` or
  export any recorded playthrough into a deterministic `tales play` test script
  with `tales replay list` and `tales replay export <latest|session> --out test.script`.
- **Additional docs:** [docs/characters.md](docs/characters.md),
  [docs/authoring-workspaces.md](docs/authoring-workspaces.md),
  [docs/combat-authoring.md](docs/combat-authoring.md),
  [docs/solo-agent-play.md](docs/solo-agent-play.md),
  [docs/pair-gaming-sherpa.md](docs/pair-gaming-sherpa.md), and
  [docs/ui.md](docs/ui.md).

---

## Verification & release builds

```bash
dotnet test tests/RustyTales.Tests
dotnet run --project src/RustyTales.Cli -- module validate modules/classic
rusty build --project src/RustyTales.Game/RustyTales.Game.csproj
# Periodic / pre-release showcase verification in the sibling tales-shorts workspace
# (runs tales workspace build, all 6 showcase golden transcripts + ossuary dressing,
#  baked-area recipe checks, and campaign walkthroughs against the pinned release
#  binary — install via scripts/install-tales.sh 0.3.1 — or override TALES=...):
../tales-shorts/scripts/smoke.sh
TALES="dotnet run --project $PWD/src/RustyTales.Cli --" ../tales-shorts/scripts/smoke.sh
```

Release & NativeAOT fidelity builds:

```bash
rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --pack release --compress
rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --aot
```

To advance the pinned Rusty Engine SDK/runtime pair in `Directory.Build.props`:

```bash
rusty update
rusty build --project src/RustyTales.Game/RustyTales.Game.csproj
```

---

## Repository shape

| Path | Responsibility |
| --- | --- |
| `src/RustyTales.Sdk/` | The domain contracts (definitions, state sections, character capability slots, commands, facts, projections, clock, script surface, generator steps, spatial world) and the `DomainRegistry`, over the Kernel |
| `src/RustyTales.Kernel/` | Pure-.NET platform infrastructure with no RPG types and no Engine: module manifests, resolution, sources, containers, fetching and the `tales.json` workspace, the expression language, deterministic RNG (`DeterministicRandom`, `DiceRoller`), `IStateStore`, `Grids/` (`IGridTopology`, `GridSearch`), the generator canvas, random scopes and noises, definition shapes, and the `PlayFact` base |
| `src/RustyTales.Core/` | The pure-.NET RPG over the Kernel: definitions and their checks, `patch`/`extends` composition, `scene` lowering, module set loading, rule evaluation, `AreaCombatProjector`, 2D `Tilemap`/`AutoTiler`, generators, the campaign character collection and stable, combat, campaigns, saves, authoring graph/review store, and genre starter kits, and the built-in domains (`Domains/`) |
| `src/RustyTales.Inference/` | Zero-dependency, NativeAOT-clean opt-in local specialist inference client & managed loopback `llama-server` sidecar (`HelpersHost`, `LocalInferenceClient`, `LlamaServerSidecar`, `SpecialistRouter` for Sir/Osiris/Porter, SHA-256 `SidecarInstaller`; disabled by default, kept out of `Kernel`/`Core` and `.rpak` bundles) |
| `src/RustyTales.Cli/` | The `tales` authoring, validation, Workbench Studio (`Workbench/`), `puppet-studio` bridge (`PuppetCommand`, `PuppetStudioSession`), review pin, simulation, playtest, opt-in `helpers` sidecar, and distribution CLI |
| `src/RustyTales.Game/` | Engine product: thin Engine adapters, module bundles, live-debug commands, input intents, save slots, the session, hosting and recording, the session-driven scene view, audio and video (`Presentation/`), and session projection |
| `src/RustyTales.Presentation/` | Generic Core-free Engine presentation layer the Game composes: area and figure renderer contracts with a registry by kind (`Scene/`), sprites, pictures, VDTM puppets, rigged glTF figures, directional stills, meshes (`BoxMesh`, `GlbMesh`), and `EngineSpatialBackend` (references only `Rusty.Engine`, `Kernel`, and `Sdk`) |
| `src/ui/` | DOM companion panels (`main.js`, `panels/`, `screens/`, `layout.js`, `look.js`, `svgPaint.js`, `combatOverlay.js`, `workbench.js`) |
| `modules/` | First-party pure-JSON reference rulesets (`classic`, `fifth-srd`, `three-action`, `fate-condensed`, `scifi-2d6`, `universal-d100`, `wizardry-rules`, `jrpg-rules`). Showcase campaigns and art packs live in the sibling `tales-shorts` workspace (`../tales-shorts`) |
| `tales.json` | Workspace module search directories |
| `modules/<id>/source/` | Per-module authoring sources (prompts, generators, source art, rig workspaces); never loaded or referenced |
| `scripts/` | Agent helpers such as `playtest-clip.sh` (in-game video for the Workbench feed), `pi-playtest-compact.ts` (mid-run `pi` compaction & `tales notes` checkpointing for solo playtests), and `workbench-service.sh` (the Workbench as a user service) |
| `tests/RustyTales.Tests/` | Kernel, Core, grid/tilemap, puppet, Workbench, CLI, kit, scene, and golden transcript tests (`Golden/`, `Fixtures/`) |
| `tests/RustyTales.Tests.Beacons/` | A test domain that references only the Sdk, proving the domain contracts need nothing from Core |
| `Directory.Build.props` | Pinned Rusty Engine SDK/runtime version |
| `docs/` | [design.md](docs/design.md), [architecture.md](docs/architecture.md), [ui.md](docs/ui.md), [authoring-workspaces.md](docs/authoring-workspaces.md), [combat-authoring.md](docs/combat-authoring.md), [agent-review/](docs/agent-review/README.md) |

Read [AGENTS.md](AGENTS.md) before changing anything.
