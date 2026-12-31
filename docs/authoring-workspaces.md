# Authoring Workspaces & Module Best Practices

This guide covers how to organize a downstream Rusty Tales module repository
(such as a standalone RPG conversion or original campaign workspace), keep
rulesets, art, and campaigns cleanly separated, write bounded TypeScript where
data isn't enough, and pair the workspace with a pinned `rusty-tales` commit.

---

## 1. Organizing modules: ruleset vs. art vs. campaign

Split every standalone game or conversion into three independent module kinds,
each with its own `module.json`, licence, and `PROVENANCE.md`:

| Kind | Typical ID | Owns | Must NOT contain |
| --- | --- | --- | --- |
| `ruleset` | `<game>-rules` | Attributes, derived stats, tracks, classes, races, skills, checks, items, spells, creatures, economy/resting/combat definitions, ruleset-generic TS hooks & commands (`shop.price_multiplier`, `loot.currency_multiplier`, `progression.xp_multiplier`, `shop.theft_resolved`, `rest.completed`, custom rules commands) | Campaign IDs, area/map references, quest flags, NPCs, or art/media files |
| `assets` | `<game>-art` | Runtime sprites, portraits, tilesets, wall sets, meshes, puppets, audio, UI skins, and `source/` (prompts, generator scripts, rig workspaces — excluded from `.rpak` via `.rusty-exclude`) | Ruleset logic or campaign events |
| `campaign` | `<game>-world` | Areas, maps, encounters, events, scenes, characters, shops, quests, campaign variables, campaign HUD panels, and campaign-specific TS scripts | Re-implementations of core ruleset mechanics |

**Why keep `*-rules` campaign-free?**
- Characters saved to the stable are bound to the ruleset and can move between
  campaigns built on that ruleset.
- Rulesets validate and pack on their own without loading any campaign or art.
- When a campaign event or script needs to trigger a ruleset effect (for example
  adjusting standing/reputation, hiring a follower, or applying a ruleset status),
  keep the handler in the campaign script and invoke a ruleset command via
  `op({ op: "command", line: "..." })` rather than importing campaign IDs into
  `*-rules`.
- When a campaign HUD panel needs to show both campaign script state and ruleset
  script state side by side, bind local fields as `{field}` and the other
  module's script state as `{$scripts.<module-id>.<field>}` (or
  `when: "$scripts.<module-id>.<field>"`).

---

## 2. Where logic belongs: data → bounded TS → Tales C#

Follow a strict three-tier rule:

1. **Data first (JSON + expressions).** Author stats, derived values, tracks,
   items, spells, checks, scenes, shops, loot tables, generators, and UI panels
   declaratively. Discover exact schemas and examples from the CLI:
   `tales schema`, `tales schema events`, `tales schema panel`, `tales schema scripts`.
2. **Bounded TypeScript second (`"scripts"` in `module.json`).** Use TS for
   module-specific decisions, hooks, lifecycle reactions, timers, and custom
   commands. Prefer built-in Core state and auto-bridged operations over
   duplicating gold, inventory, XP, or party stats in parallel script state:
   - Read live Core state with `slice("party" | "pack" | "balances" | ...)`
     (`party` includes `class_id`, `class_text`, `classes`, `age`, `skills`,
     `derived`, `tracks`, `attributes`, `equipment`, `pack`, `spells`,
     `conditions`) and `expr(expression, member?)`.
   - Mutate Core state through `op({ op: "apply", creature?, do?, operations? })`
     (including `give_item`, `take_item`, `give_currency`, `take_currency`,
     `set_variable`, `alter_stat`, `damage`, `heal`, `apply_condition`, etc.),
     `op({ op: "command", line })`, and `op({ op: "event", event })`.
   - Modify economy and progression cleanly via read-only multiplier hooks
     (`shop.price_multiplier`, `loot.currency_multiplier`,
     `progression.xp_multiplier`) and react to outcomes via lifecycle events
     (`shop.theft_resolved`, `rest.completed`, `campaign.event`,
     `clock.jumped`, `clock.periodic`, `party.defeated`).
   - Keep **no mouse-only play actions**: every panel button sends a text
     command reachable from `tales play`, `tales live`, and the in-game console.
3. **Keep complexity and reuse in ruleset & extension modules; move to
   `RustyTales` C# only when needed.** Design for an outside author using a
   released copy of Tales with no PR access to `rusty-tales`: **complexity and
   reuse alone are good reasons to make a ruleset or extension module.** Move
   work into `RustyTales` C# only when a shared operation is missing, when
   Tales must own simulation or resource lifetime (e.g., a generator step,
   spatial world, or Engine renderer kind), or when measurement proves the
   scripted implementation is too expensive.

   You can declare a minimum Tales release version in `module.json` via
   `"tales": "0.1.0"` (Tales release tags use `tales-vMAJOR.MINOR.PATCH`,
   distinct from module tags `<id>-vMAJOR.MINOR.PATCH`, and `tales --version`
   prints the running release). `tales module validate` also stamps the
   compiling Tales version into `scripts/out/compiled.json` so older Tales
   binaries fail fast at load time.

> **Upstream gaps & coordination:** File concrete upstream gaps as tasks in the
> Den `rusty-tales` (`rusty-goldbox`) project and post a short note with the
> task ID(s) on the crew-board feedback thread
> `den-01M9SWKA4WPAFS5A8YHH0R19C6` (*Module Authoring Feedback, Upstream
> Requests & Guidance* on the `rusty-tales` board). `rusty-tales.lead` replies
> there with the commit hash to pair against and any migration notes once work
> lands.

---

## 3. Workspace layout, staging & export

An authoring workspace keeps editable material beside the runtime module
directories that will be played and exported. Create one with:

```bash
tales workspace new my-campaign
```

The generated `tales.json` has two path lists (plus an optional `"tales"` pin
added by `tales workspace pair`):

```json
{
  "modules": ["modules"],
  "authoring": {
    "modules": ["modules/my-rules", "modules/my-art", "modules/my-campaign"],
    "staging": ".tales/staged",
    "exports": "exports"
  }
}
```

- Top-level `modules` are the dependency search directories used by module
  commands.
- `authoring.modules` is the explicit list of runtime module source directories
  owned by this workspace. Each contains `module.json`, runtime definitions and
  approved runtime media, plus its licence and `PROVENANCE.md`.
- Keep canon, prompt trials, reference paintings, rig workspaces, and generator
  scripts either in editable roots outside `modules/` or inside
  `modules/<id>/source/` (excluded from bundles and `.rpak` via
  `.rusty-exclude`).
- For art pipelines, review feeds, and multi-project Studio tracking, pair your
  workspace with [Asset Studio](https://github.com/FuzzySlipper/asset-studio)
  by adding an `asset-studio.json` manifest (excluded from `.rpak` via
  `.rusty-exclude`).

### Asset Studio Plugin: Playtest & 3D Wall-Set Corridor Preview

When an authoring workspace configures the `tales-workbench` service in
`asset-studio.json`, register a dedicated `wall-set-3d` plugin entry pointing at
`uiModule: "plugin/wall-set-preview.mjs"` with `"slots": ["tab", "inspector"]`
(and `"apiProxy": { "prefix": "/ext/wall-set-3d", "service": "tales-workbench" }`)
so it stays visible even when Asset Studio Hub's built-in Staged Playtest tab
replaces the legacy `rusty-tales` plugin tab:

- **Inspector slot (`mountInspector`)** — clicking any `wall_set` asset (e.g.
  under **Dungeon Wall Sets**) embeds a live interactive **🧱 3D Corridor
  Preview** in the right-hand inspector sidebar with a **↗ Full** jump button.
- **Full-screen **🧱 Wall-Set 3D** tab** — renders an interactive WebGL2 3D
  corridor segment for any `wall_set` image asset (`type: "asset"`,
  `media: "image"` with `regions.{wall, door, floor, ceiling}`, plus any draft
  entries in `source/wall_sets.json`) discovered across the workspace's modules
  via `GET /api/wall-sets`.
  (`plugin/playtest.mjs` also includes a **🎮 Playtest | 🧱 Wall-Set 3D** mode
  switcher for workspaces that don't use Staged Playtest.)

**Seam-inspection controls:**

- **Filter (`Nearest` / `Linear`)**: defaults to `Nearest` (no mipmaps, no
  smoothing) so pixel-art seams, edge bleed, and tiling alignment defects are
  immediately visible.
- **Seam Grid (`G`) & Wireframe**: overlays crisp 1×1 tile boundaries (and
  optional quad diagonals) along every wall, floor, ceiling, and door panel.
- **Cells (`1` / `3` / `5`) & Door (`End Wall` / `Side Wall` / `Both` /
  `Walls Only`)**: test repeating horizontal wall/floor seams and wall-to-door
  transitions on both corners and flat runs.
- **Shaded / Unlit**: switch to `Unlit` to inspect raw palette/value matching
  across wall, door, floor, and ceiling panels without depth shading.
- **Camera**: left-drag to orbit, scroll (or `+`/`−`) to zoom, `WASD`/arrows
  to step down the corridor, `R` (or **Reset**) to reset the view, and
  **↻ Reload** to cache-bust freshly exported PNG atlases.

**Sample (`tales-wizardry` — `wiz6-art:w6_castle`):**

In a workspace like `tales-wizardry`, `wiz6-art/assets.json` declares
`wiz6-art:w6_castle` (a `512×128` atlas with `128×128` `wall`, `door`, `floor`,
and `ceiling` regions, enriched with `label`/`status`/`notes` from
`wiz6-art/source/wall_sets.json`). Inside Asset Studio Hub, you can trigger the
3D corridor preview in either of two ways:

1. **From any asset in `Dungeon Wall Sets` (Inspector slot):** click any wall-set
   asset (e.g. `w6_castle.png`). Because `rusty-tales` declares the `"inspector"`
   slot, `mountInspector` automatically embeds an interactive **🧱 3D Corridor
   Preview** right in the asset's right-hand inspector sidebar with a **↗ Full**
   button to jump straight into the full-screen preview tab for that asset.
2. **From the `Playtest` plugin tab:** open **Playtest** in the sidebar and click
   **🧱 Wall-Set 3D** in the top toolbar to browse and filter all discovered wall
   sets.

You can also open the standalone view from `tales workbench`:

```bash
dotnet run --project src/RustyTales.Cli -- workbench \
  /path/to/tales-wizardry/modules/wiz6-art \
  --modules /path/to/tales-wizardry/modules --port 4173
# Open http://127.0.0.1:4173/plugin/wall-set-preview.html?wallSet=wiz6-art:w6_castle
```

Key workspace commands (`tales schema workspace --json` describes all of them):

- `tales workspace build <path>` — validates every authored module, compiles TS
  scripts, resolves requirements, and writes staged copies to
  `authoring.staging`.
- `tales workspace export <path>` — runs `build` and packs each staged module
  independently into `<id>-<version>.rpak` via the pinned Engine
  `rusty pack-content`.
- `tales workspace export <path> --web <dir>` — also writes a browser page
  into `<dir>` that plays the exported campaign from any static web server
  (see [Publishing a campaign as a web page](#publishing-a-campaign-as-a-web-page)).
- `tales workspace install <path>` — builds and installs each `.rpak` into the
  Game's module library (`$TALES_MODULE_LIBRARY`, else XDG data dir). Press
  **Refresh** on the title screen to pick up updates without restarting.
- `tales workspace inspect` — shows resolved paths and authored manifests.

To play a workspace live while editing without installing, start the Game with
`TALES_WORKSPACES` naming the workspace directory (multiple separated like
`PATH`).

A browser page has no folders, so it plays a workspace through containers
packed for it. Build a playtest page once (`rusty build --project
src/RustyTales.Game/RustyTales.Game.csproj --web <page> --live-debug`), then
after each edit:

```bash
tales workspace pack my-tale --out <page>/workspace
```

and in the page's console (or anything that runs script in it):

```js
await talesWorkspace.reload('workspace/')   // then: rustyDebug.execute('tales.start my-tale 1')
```

`tales workspace pack` repacks the changed modules with the code the desktop
Game uses for `TALES_WORKSPACES` (`WorkspacePacking`): unchanged modules are
left alone, and a module with errors keeps its last good container. It writes
`workspace.json` beside the containers, listing them with the notes the desktop
Game would show (default folder `.tales/page/`). The `.rpak` files directly in
the workspace's `tales.json` module folders (packed modules it requires, such
as a released extension in `deps/`) are copied beside them, named by module ID
and version, and listed as its `dependencies`, as the desktop player opens
them in place; when two folders hold the same module version, the first
folder's is copied. Give it a folder of its own: it refuses one holding
containers this workspace didn't pack or copy there, such as the page's own
`product.rpak` or another workspace's modules, and only ever removes
containers it packed or copied. `talesWorkspace.reload`
installs what the list names into the page (the Engine's
`rustyContent.install`) and runs `tales.reload`, which opens the containers the
newest list names, and only those, in place of the page's built-in copies and
shows the notes; no page reload is needed. A container an older list named (an
earlier version, a module since dropped) stays installed in the page but isn't
opened. `tales.workspace <folder>` in a page says to do this instead.

### Publishing a campaign as a web page

```bash
tales workspace export my-tale --web site
python3 -m http.server -d site 8080     # or any static file server
```

`--web <dir>` copies the release's prebuilt browser page (`web/` in the
release, built with `rusty build --web` and no `--live-debug`) into `<dir>`,
and into `<dir>/modules/` the containers `export` just packed and each module
they require that the page doesn't carry as it is, each named
`<id>-<version>.rpak` whatever its file was called. A dependency is left out
only when the page carries the same version with the same files; a copy of
that version whose files differ (repainted art, say) goes into the site, so the
browser plays what the workspace was checked with. A dependency must come from
a `.rpak` in one of `tales.json`'s module folders: one found only as a module
directory, which a page can't read, is refused unless the page carries it file
for file. It lists them in the page's `product-bootstrap.json`
(`"containers"`), so the page installs them from its own site before Tales
starts, and writes `modules/workspace.json`, listing the exported campaign's
modules under `"modules"` (they take the place of the page's own copies), the
dependencies under `"dependencies"` (they go beside the page's own versions,
so a campaign that needs a version built into the page still finds it), and
under `"start"` the campaign the page opens on: the workspace's only campaign,
or `--start <campaign>` when it authors several (with several and no
`--start`, the page opens on its list of campaigns). Before writing anything
it loads each authored campaign as the browser will, from the page's modules
and the site's, and refuses the export when a campaign would load a version
other than the one it was checked with (say a newer one built into the page
that its requirement also allows): require the version it was made with. It
also refuses campaigns checked with different copies of one version (from
different `tales.json` folders), since a page holds one copy of each. The page runs no debug
commands and can't be handed other containers: it plays only what its site
lists.

Give `--web` a new or empty folder outside the workspace's `staging` and
`exports` folders and apart from the page it copies (neither inside the other;
a `--page` in those folders is refused too, since the build would delete it), which every build empties (a site there is refused before
anything is built). Exporting again into the same folder removes the files
the earlier export wrote (they're listed in `tales-web-export.json`, which is
written before anything else changes, so an export that fails part way, say on
a full disk, can be run again in the same folder; a rebuilt
page names its files anew) and leaves the rest, such as a `CNAME` you added (a page that would write over such a
file, or put a file or folder where your own folder or file stands, is refused
before anything is removed, leaving the site as it was); a folder holding other files is
refused. A source build of `tales` has no
prebuilt page: build one from the same checkout with
`rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --web <page>`
and pass `--page <page>`. The page must be built on the same Rusty Engine as
the `tales` exporting it (its bootstrap's `engine.pair`): an older page
neither installs the site's containers nor opens its campaign. A page built
with `--live-debug` is refused, since any script on it could run debug
commands.

The page needs a Chromium-family browser with WebGPU, a secure context
(`https`, or `http://localhost`) and a host that serves `.mjs` as JavaScript
and `.wasm` as `application/wasm`, as common static hosts and
`python3 -m http.server` do. Every module it opens
costs its size twice in the browser's memory (the Engine's web README,
"Content containers"), so keep large art packs out of a published campaign's
requirements where you can.

From saving an edit to the edited campaign starting (a campaign's intro
changed and its version raised, measured once on each route): about 0.7 s in a
page (0.46 s of it `tales workspace pack`, most of that `tales` starting; then
`talesWorkspace.reload` and `tales.start`), and about 0.2 s on the desktop
streaming route (`tales.reload`, which repacks in the Game, then
`tales.start`).

---

## 4. TypeScript scripts (`scripts/`)

Declare scripts and persisted script state in `module.json`:

```json
"scripts": {
  "files": ["scripts/rules.ts"],
  "state": { "standing": 0, "standing_band": "Average" }
}
```

`tales schema scripts` lists every hook, event, operation, query, and root
available from the loaded domains.

- **Compilation at the tool boundary:** `tales module validate`,
  `tales module pack`, and `tales workspace build|export|install` generate
  `scripts/out/tales.d.ts` (typed against registered domains and loaded module
  IDs, so an unknown ID is a compile error), a restricted standard library
  without `Date` or `Math.random`, a `tsconfig.json`, and compiled `.js` files
  using the pinned TypeScript 7 native compiler (7.0.2): the one a Tales release
  carries in `typescript/`, or from a source build the same version through
  `npx --package typescript@7.0.2 -- tsc` (Node.js 20+). The generated
  `tsconfig.json` uses `"module": "preserve"` (TypeScript 7 has no `"none"`); a
  script without `import` or `export` stays a classic script.
- **Git hygiene:** add `modules/*/scripts/out/` (or `**/scripts/out/`) to
  `.gitignore`. Never hand-edit generated `.js` files.
- **Runtime:** the Game and `tales play` load only the compiled JavaScript in
  `scripts/out/` and never run Node. After editing `.ts`, re-run
  `tales module validate` (or `node tales.mjs tales module validate ...`) before
  reloading; missing compiled JS fails cleanly with `script.not-compiled`.
- **Between modules:** a module declares the queries, actions and events it offers
  under `scripts.exports`. Scripts from before that used `emit()` and
  `on("signal:<name>", ...)`; [migrations/signals-to-events.md](migrations/signals-to-events.md)
  shows what replaces them.

---

## 5. Pinning the Tales a repository runs on

A workspace records the Tales it runs on in `tales.json`, in one of two ways.

### A prebuilt release (`"tales": { "version" }`)

A workspace of data and TypeScript, which is every workspace without native
module domains, runs on a prebuilt Tales release. It needs no .NET SDK,
Node.js, `rusty` or Tales checkout. `tales workspace new` pins the version that
created it:

```json
{ "modules": ["modules"], "tales": { "version": "0.1.0" } }
```

Install the `tales` command once (README, "Installing Tales"). Inside the
workspace, `tales` runs the pinned release from the Tales cache
(`${XDG_CACHE_HOME:-~/.cache}/rusty-tales/pairs/<version>`). It downloads that
release from the `tales-v<version>` GitHub Release the first time and runs
offline after that; `tales --version` and `tales help` there describe that
release. From outside the workspace, a command that acts on it
uses its pin too, whatever the order of its arguments: through `--campaign` or
`--module` (`tales play --campaign ~/my-world/modules/my-world`, or a packed
campaign in its `exports/`), as the path a `workspace` or `module` command
names (`tales workspace build ~/my-world`, `tales workspace --json launch
~/my-world`, `tales module pack --output x.rpak ~/my-world/modules/rules`), or
as `tales module new`'s `--dir` (`--dir ~/my-world/modules`). A repeated
`--campaign` counts by its last value. A `--modules` directory never picks the
release. The release decides this, parsing the command's arguments as the
command does: `tales` runs the default release, which hands a command on a
workspace pinned elsewhere back to it to run on the pinned one. Run directly,
a release refuses such a command (`workspace.tales.release`). To move to a
newer Tales, edit the version. Everything runs from the release:

```bash
tales workspace build                  # validate and stage; compiles scripts with the release's TypeScript
tales play --campaign modules/my-world --modules modules --script tests/smoke.script --seed 1 --fail-on-refusal
tales workspace launch                 # the release's desktop player, playing the workspace from source
tales workspace export                 # packed .rpak modules, packed with the release's own packer
```

A campaign can require a ruleset that's only installed as a packed `.rpak`,
even one packed without its `.ts` sources (`scripts/*.ts` in its
`.rusty-exclude`). Its `module.json` exports still type the campaign's
scripts. List the directory that holds it in `tales.json`'s `modules` (for
example `"modules": ["modules", "deps"]`) so `tales workspace build` and the
desktop player find it, or pass it with `--modules` to a single command.
The desktop player opens the `.rpak` files directly in each listed folder,
in place of an installed copy of the same version; other installed versions
stay available to other campaigns and saves. `tales workspace pack` copies
them into a browser page's folder too, and `tales workspace export --web`
carries the ones its campaigns load.

### A Tales commit (`tales workspace pair`)

A repository that builds Tales from source pins the exact `rusty-tales` commit
it runs against:

```text
my-game/
  tales.json                 modules, authoring.modules, and "tales": { "repository", "commit" }
  tales.mjs                  the driver written by `tales workspace pair`
  asset-studio.json          optional Asset Studio Hub manifest
  .gitignore                 ignores .tales/, **/scripts/out/, exports/
  modules/
    my-rules/
      module.json            kind: "ruleset", optional "scripts"
      scripts/               bounded TypeScript for ruleset hooks & commands
      *.json                 ruleset definitions
    my-art/
      module.json            kind: "assets"
      .rusty-exclude         source/**, **/Thumbs.db, asset-studio.json
      source/                prompts, paintings, rig workspaces (never packed)
      *.json, sprites/, ...  runtime media & definitions
    my-world/
      module.json            kind: "campaign", requires my-rules + my-art
      scripts/               campaign hooks, quests & panels
      *.json                 areas, events, scenes, characters, panels
  tests/                     deterministic `tales play` scripts & golden transcripts
```

From a `rusty-tales` checkout at the commit you want to target, pair the
repository once:

```bash
dotnet run --project src/RustyTales.Cli -- workspace pair ../my-game
```

That writes `"tales": { "repository": "<origin>", "commit": "<commit>" }` into
`my-game/tales.json`, writes `my-game/tales.mjs`, and adds `.tales/` to
`.gitignore`. From inside `my-game/`, run everything through the driver:

```bash
node tales.mjs tales module validate modules/my-rules
node tales.mjs tales module validate modules/my-world
node tales.mjs tales play --campaign modules/my-world --script tests/smoke.script --seed 1 --fail-on-refusal
node tales.mjs dev                    # rusty dev on the Tales Game serving this workspace
node tales.mjs dev start --label me   # the same in the background
node tales.mjs build --aot            # NativeAOT fidelity build
```

How the driver works:
- `tales.mjs` fetches `rusty-tales` at the recorded commit into
  `.tales/rusty-tales`, runs `rusty install` there (inheriting Tales' Engine
  pin — downstream repos keep no Engine pin of their own), and runs the command
  with `TALES_WORKSPACES` pointing at the workspace.
- **Advancing the pin:** to test against a local `rusty-tales` checkout while
  developing both together, set `TALES_SOURCE=/path/to/rusty-tales`. Once the
  new Tales commit is pushed to `main` and verified, record it in `tales.json`
  with:

  ```bash
  TALES_SOURCE=/path/to/rusty-tales node tales.mjs pin
  ```

- **Never depend on an unrecorded sibling checkout:** Tales moves rapidly, and
  `tales.json` + `tales.mjs` guarantee that any agent or human can reproduce
  the exact working pair later.
- **Engine pin upgrades:** if a downstream repo needs a newer Rusty Engine than
  Tales pins, advance the pin in `rusty-tales` first (`rusty update` + Tales
  checks), then pair the downstream repo with that Tales commit.

---

## 6. Native module domains (shelved / legacy reference)

External C# module baking (`"native"` in `module.json`, `native/` and
`native/game/`, `tales schema native`) is currently **shelved** in favor of
Data + bounded TypeScript in modules plus promoting heavy or shared mechanisms
directly into `RustyTales` C#. Do not add new `native/` C# domains in
downstream repos unless a concrete requirement proves TS + promoted Tales C#
cannot carry it.

Baking is off unless a build asks for it: `TalesWorkspaces` names the
workspaces to bake, or `TALES_BAKE=1` bakes the ones `TALES_WORKSPACES` names.
`TALES_WORKSPACES` on its own only serves their modules. In a paired
repository, use `TALES_BAKE=1 node tales.mjs dev`, `build` or `tales`.

Existing fixture domains (`tests/Fixtures/volley-workspace`) remain supported
and verified by CI:

```bash
dotnet build src/RustyTales.Cli -p:TalesWorkspaces=$PWD/tests/Fixtures/volley-workspace
TALES_BAKE=1 TALES_WORKSPACES=$PWD/tests/Fixtures/volley-workspace rusty dev
```

Baked code compiles against `RustyTales.Sdk` and `RustyTales.Kernel` only, is
linted for determinism (`RS0030` — no `System.Random`, wall clock, threads, or
`System.IO`), and is included in the module's staged bundle and content
identity.

---

## 7. Scaling large modules & multi-campaign workspaces

When a workspace grows to dozens of areas, thousands of events, or multi-game
campaigns sharing art/rules:

- **Profile first with `tales module stats <path> [--json]`:** reports disk
  footprint, JSON line counts, `.rusty-exclude` hygiene, definition counts,
  largest areas, and load/validation timing, plus actionable optimization hints.
- **Shard large JSON files into directories:** any `"files"` entry in
  `module.json` may name a directory (for example `"areas"`, `"events"`,
  `"scenes"`); the loader reads every `*.json` file recursively. Prefer one
  file per area or topic instead of multi-megabyte monoliths.
- **Pack large tilemaps to `tilemap.layers_file`:** run
  `tales tilemap pack <module> --write` to emit gzipped `RTMAP01` `.rtmap`
  files (or `--text` for plain UTF-8 layer files) and replace inline
  `tilemap.layers` with `"layers_file": "tilemaps/<area>.rtmap"` and
  `"size": [w, h]`. On 1024×1024 overworlds this shrinks tilemap payload by
  ~90–95% and eliminates tens of thousands of JSON string allocations.
- **Compile heavy inline 3D `place_mesh.parts` to `PRMESH02`:** run
  `tales place-mesh compile <module> --write` to pack inline parts (including
  non-solid parts and per-building roof/upper-story/front-wall `cutaway`
  bindings via `place_mesh.cutaways[]`) into compact `.prmesh` binaries.
- **Share Parahuman bases/clips across art modules:** `parahuman_bundle`
  `base`, `overlay`/`overlays`, and `clips` paths accept
  `module:relative/path` (for any module in `requires`), so campaign-specific
  art modules only ship lightweight wardrobe overlays while inheriting shared
  rig bases and motion clips from a common base art module.
- **Own your title screen and new-game flow with `campaign.title_screen`:**
  Campaigns can declare an optional `title_screen` block (`backdrop`, `logo`,
  `music`, `layout`, and `new_game.options`) so launching the campaign presents
  a branded Continue / New Game / Load / Options / Credits screen before
  entering play directly (no forced engine party forge). `new_game.options`
  initialize campaign variables / script state before `campaign.intro` runs
  (and are testable headlessly via `tales play --new-game <id>=<value>`).
  Modules that want bespoke character creation, tavern rosters, or briefings
  can combine `campaign.party.min: 0` (the default) with a TS-driven `panel`
  using `"placement": "fullscreen"`, `create_character`, and the opt-in
  cross-module stable surface (`stable_characters`, `export_to_stable`,
  `import_from_stable`, `remove_from_stable`).
- **Keep `.rusty-exclude` on every module:** include `source/**` and
  `**/Thumbs.db` so source blends, raw exports, and scripts never bloat
  staged bundles or `.rpak` containers.
- **Incremental & fault-isolated workspace reloads:** `WorkspaceModules`
  skips re-validating and re-staging modules whose own and transitive
  in-workspace dependency stamps are unchanged, and isolates per-module
  validation errors so a broken spike doesn't prevent unrelated campaigns in
  the same workspace from launching.
