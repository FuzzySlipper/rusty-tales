# Rusty Tales agent guidance

Rusty Tales is a **modular, data- and TypeScript-driven game framework,
authoring workbench, and runtime** built on Rusty Engine. It ships a rich
built-in suite of RPG and dungeon-crawler systems (originally inspired by
Unlimited Adventures / Dungeon Craft, Ultima, and Wizardry) alongside
continuous 3D worlds, greedy and Dual-Contouring voxels, `place_mesh`
environments, paged terrain, multi-layer 2D tilemaps, real-time / stepped /
turn-based / Superhot clocks, on-map tactics, physics ragdolls, and structured
systemic interactions — powering RPGs, first-person shooters, tactical squad
games, puzzles, and open-world simulations alike. Players run **campaign
modules**, which are built on **ruleset modules** and dressed by **asset
modules**. Every module is authored, validated and exported independently. It
is a downstream Rusty Engine product.

> The product decides. The Engine guarantees.

## Start here

Read [docs/design.md](docs/design.md) before changing the module format,
module identity and references, the expression language or operations, the
runtime command surface, saves, or the Engine boundary. Planned work, its
order and status live in the `rusty-goldbox` Den project; keep repository
docs durable and put plans and status there. [README.md](README.md) covers setup and `rusty` commands. Before
you change the Engine boundary, read the Engine's
[C# SDK guide](https://github.com/FuzzySlipper/rusty-engine/blob/main/docs/csharp-sdk.md)
and check what you need against the **pinned** package (its release notes and
API surface), not Engine source at another revision.

Read [docs/characters.md](docs/characters.md) before changing anything about
characters, parties, fights or where someone is.

Read [docs/voxels-on-grid-maps.md](docs/voxels-on-grid-maps.md) when authoring
or advising on voxel areas over grid maps (`voxel_kit`, `voxel_tileset`,
`prop_set`, `.cubeobject` furniture, and piece sizing/validation rules).

[docs/architecture.md](docs/architecture.md) records what exists; when you
add or move an owner, update it and `README.md` in the same change.

## Who the author is

For the near and middle term, the person authoring modules is an **agent
using the CLI**, not someone working in a visual editor. So:

- Every authoring capability ships as a `tales` CLI command before anything
  else. Commands accept `--json`. Errors name the module, file, JSON path and
  the rule that was broken, and a reader should be able to fix the problem
  from the error alone.
- The format must be discoverable from the tool. When you add a definition
  type, operation or expression function, `tales schema` must describe it,
  with an example.
- Behavior is checked by scripted headless runs (`tales play`,
  `tales sim`) and golden transcripts. Don't build visual or
  human-interactive UI unless a task explicitly asks for it.
- **No mouse-only play actions.** Every interactive gameplay action in the UI
  should have a text/CLI equivalent reachable from both `tales` (`tales play`,
  `tales live`) and the in-game `>_` console (for example, addressing pack
  grid cells or combat actions by command rather than requiring drag-and-drop
  or canvas clicks). That keeps agent proxy play and keyboard-first play on
  the same semantic surface.

## Ownership

| Path | Owns |
| --- | --- |
| `src/RustyTales.Sdk/` | The domain contracts every domain registers against (definition types and kinds, reader and set checks, state sections, commands and gates, facts, projection slices, clock steps, script surface, generator steps, the spatial world, hook points and hooks, event points and handlers) and the `DomainRegistry`. References only `Kernel`, whose types the contracts name. A baked native module domain compiles against it. |
| `src/RustyTales.Kernel/` | Platform infrastructure: module manifests, kinds, versions, resolution, sources, containers, fetching and the `tales.json` workspace; the expression language; deterministic RNG (`ITalesRandom`, `DeterministicRandom`, `DiceRoller`); `IStateStore`; grid topology and search; the generator canvas, random scopes and noises; definition shapes (`DefinitionType`, `IDefinition`, generic field kinds); the `PlayFact` base; the script engine (Jint, its one package). References no project: no RPG type, no `Rusty.Engine`, host or UI dependency. |
| `src/RustyTales.Core/` | The game runtime over the Kernel: definitions and their checks, module set loading, operations, ruleset interpretation, characters/stable, combat, campaign/event runtime, systemic interactions, continuous 3D & grid worlds, saves (`SaveSlots`, `CharacterStableStore`), authoring, and the built-in domains (`Domains/`: generation, grid & continuous worlds, `place_mesh`, voxels, terrain, systemic interactions, events/choices, party, items, combat, tactics, and the rest; [docs/architecture.md](docs/architecture.md#domains) lists them). Zero `Rusty.Engine`, host or UI dependency. Some generic machinery is still here because its vocabulary is closed over RPG names; [docs/architecture.md](docs/architecture.md#assemblies) lists it. |
| `src/RustyTales.Bake/` | The build step that bakes native module domains: reads the workspaces `TalesWorkspaces` names and writes the generated registration list and source lists. |
| `src/RustyTales.Baked/` | The native module domains a build bakes in (each baked module's `native/`, compiled against the Sdk) and the generated `BakedDomains` list the CLI and the Game register; `Baking.targets` and the determinism lint (`BannedSymbols.txt`) live here. Empty unless a build asks to bake (`TalesWorkspaces`, or `TALES_BAKE=1`). |
| `src/RustyTales.Baked.Game/` | The Game half of baked domains: each module's `native/game/` renderers and the generated `BakedRenderers` list. Only the Game references it. |
| `src/RustyTales.Inference/` | Opt-in, zero-dependency, NativeAOT-clean local specialist inference client (`LocalInferenceClient`), managed loopback `llama-server` sidecar (`LlamaServerSidecar`), SHA-256 `SidecarInstaller`, `SpecialistRouter` (Sir, Osiris, Porter), and `HelpersHost`. Disabled by default; keeps HTTP/process management strictly out of `Kernel`/`Core` and keeps binaries/GGUF weights in user app-data outside `.rpak` bundles. |
| `src/RustyTales.Cli/` | `tales` commands. Thin: parse arguments, call Core, print results. No rules logic. Uses the Kernel's `DeterministicRandom.Shared` directly; starts an Engine host only for `.rpak` container reads and Engine `--store` save slots, through Presentation's adapters. |
| `src/RustyTales.Game/` | The Engine product: module bundles, Engine update/input, the session, hosting and recording, persistence and projections over Core, and the Core-aware scene/audio/video renderers (`Presentation/`: `SceneView.cs`, `GameAudio.cs`, `GameVideo.cs`, `AreaMesh.cs`, `CombatScene.cs`, `Paperdoll.cs`, `PrefabRenderer.cs`, `EnvironmentalFx.cs`, `SocketAttachments.cs`, `VignettePlayer.cs`, and `Presentation/Scene/` built-in area renderers and `GameRenderers`). |
| `src/RustyTales.Presentation/` | Generic Core-free Engine presentation layer the Game and baked domains compose: sprites, pictures, VDTM puppets, rigged glTF & `parahuman` figures, directional stills, physics ragdolls & severed parts (`RagdollController`), meshes (`BoxMesh`, `GlbMesh`), `EngineSpatialBackend`, the adapters that fill the Kernel's host seams for the Game and the CLI (`EngineAdapters.cs`), and the renderer contracts & registry (`Scene/`). References only `Rusty.Engine`, `Kernel`, and `Sdk` (zero `RustyTales.Core`). |
| `src/ui/` | DOM companion. Observes projections and submits intents; it owns no game state. |
| `modules/<id>/` | First-party pure-JSON reference rulesets (`classic`, `fifth-srd`, `three-action`, `fate-condensed`, `scifi-2d6`, `universal-d100`, `wizardry-rules`, `jrpg-rules`), each with `module.json`, provenance, and licence. Playable showcase demos and art packs live in the sibling `tales-shorts` workspace (`../tales-shorts`). |
| `modules/<id>/native/` | A module's own C# domain, baked into Tales at build time (`native/game/`: its Game renderers). Part of the module and its identity. |
| `modules/<id>/source/` | What made that module but doesn't run: generation prompts and scripts, source paintings, rig workspaces, with a `README.md` on regenerating the runtime files. Never loaded or referenced. |
| `tests/` | Focused checks and golden transcripts. |
| `scripts/` | Small agent helpers that drive external tools, such as `playtest-clip.sh` for in-game video. |

`Rusty.Engine` owns lifecycle and update admission, input, rendering and
resources, spatial queries, deterministic random, content bundles and
containers, persistence primitives, UI transport and host integration. Search
the safe SDK before adding a mechanism. The SDK generates the bind entry point
and interop under ignored `obj/`, and product code stays safe C#.

There is one Engine-admitted update path in `RustyTales.Game`. Don't add another loop, clock,
scheduler, renderer or state authority. All gameplay randomness goes through the Kernel's
`ITalesRandom` (`DeterministicRandom.Shared`) with an explicit seed so the CLI,
desktop Game and any future web client produce identical seeded rolls and saves.

## Module rules

- Data declares, script decides, Tales C# supplies missing platform primitives
  and owned simulation/resource lifecycles. A module declares what it has in
  JSON and the expression language; bounded TypeScript scripts (`"scripts"` in
  `module.json`, compiled to `scripts/out/` by `tales module validate` and
  executed by Jint in the Kernel; `tales schema scripts` explains it) carry
  game mechanics, reusable module behaviors, event-driven logic, hooks, timers,
  and custom commands. **Complexity and reuse alone are good reasons to make a
  ruleset or extension module.** Move work into `RustyTales` C# only when a
  shared operation is missing, when Tales must own simulation or resource
  lifetime (such as procedural generation steps, continuous spatial worlds,
  tactical simulation, or new Engine renderer kinds), or when measurement
  proves the scripted implementation is too expensive.
- Every tier fills the same domain contracts (`RustyTales.Sdk`, over the
  Kernel), registered by domain: definition types and their checks, state
  sections in saves, commands, facts and projections, clock phases, script
  surface and generator steps, and the spatial world. Nothing bypasses Kernel
  state, saves, commands or facts. A script acts on the game only through its
  declared state fields and registered domain operations (`run_operations`,
  `run_event`, `start_action`, etc.).
- External native module baking (`RustyTales.Bake`, `RustyTales.Baked`,
  `RustyTales.Baked.Game`, `"native"` in `module.json`, `tales schema native`)
  is currently **shelved** in favor of Data + bounded TypeScript in ruleset and
  extension modules, moving work into Tales C# only when a shared operation is
  missing, Tales must own simulation/resource lifetime, or measurement proves
  TS too expensive. Keep existing baked fixture checks passing, but prefer
  Data + TS modules over new external C# module domains unless a consumer
  proves TS can't carry it. Where baked code exists, it stays on the Sdk
  surface and deterministic (the `BannedApiAnalyzers` lint refuses
  `System.Random`, wall clock, threads, and `System.IO` file access).
- Where a mechanism belongs: design for an outside author using a released
  copy of Tales with no PR access to this repository. Start in module data and
  bounded TypeScript; **complexity and reuse alone are good reasons to make a
  ruleset or extension module.** Move work into `RustyTales` C# only when a
  shared operation is missing, when Tales must own simulation or resource
  lifetime (e.g., a generator step, spatial world, physics ragdolls, or Engine
  renderer kind), or when measurement proves the scripted implementation is too
  expensive.
- **Module-request intake & generality:** when a downstream module asks for a
  capability that belongs in Tales C#, restate it as the missing game-agnostic
  primitive (no genre- or game-specific vocabulary, e.g. generic `tween_object`
  rather than a dedicated door animator, or generic `sculpt_voxels` /
  `ragdoll_figure` rather than a one-off effect), ship it through every
  applicable module-facing opening (data definition, script operation/query,
  hook or event point, and `tales schema`), and prove it works beyond the
  single requester (an unlike fixture or second ruleset shape).
- **Tales versioning & module compatibility:** `Directory.Build.props` holds
  the canonical `<TalesVersion>` (`MAJOR.MINOR.PATCH`), exposed by
  `TalesVersion.Current` and `tales --version [--json]`. Rusty Tales release
  tags use `tales-v<MAJOR.MINOR.PATCH>` (distinct from module release tags
  `<id>-v<version>`). A module may declare an optional minimum `"tales"`
  version in `module.json`, and `tales module validate` stamps the compiling
  Tales version into `scripts/out/compiled.json`; both are enforced at load
  time so older Tales binaries fail fast instead of failing mid-play.
- There is one on-map combat system: tactics bodies on the game clock, in a
  real-time or a stepped area (turn by turn). People who stand on such a map
  by themselves fight in bodies of their own (`behavior.body`, or the area
  tactics' `people`). In turn-based exploration nobody fights on the map; a
  fight there is a turn-based combat event. Don't add a second way for
  creatures on the map to fight.
- A module references only the modules listed in its own `requires`, using
  `module:id`. Changing another module's definition takes an explicit `patch`.
  Asset references are logical IDs, never file paths.
- Keep everything used to make a module's files in its `source/` folder:
  prompts, generator scripts and seeds, source art, rig or tool workspaces,
  and a `README.md` with the steps from them to the runtime files. Export
  runtime files outside it (`sprites/`, `puppets/`, ...). Each module's
  `.rusty-exclude` (`source/**`, `**/Thumbs.db`) leaves that folder out of
  its staged bundle, `rusty dev` reloads, packed containers and identity, so
  tool output may stay there; git-ignore it. Cross-module canon and reference
  material stays outside the modules.
- Animated figures are puppet-studio puppets made in a module's
  `source/puppets/`: follow `.claude/skills/puppet-pipeline/SKILL.md` and
  `tales schema puppets` (`tales puppet new`, `pick`, `export-sheet --puppet`,
  `rebuild`). Ship rigs whose audit is `ok`; record fixes with `pick --pivot`
  instead of editing measured numbers.
- **Asset Studio (`studio` CLI & Unified Hub)**: Art modules (such as
  `wizardry-art`, `jrpg-art`, `placeholder-art` in `../tales-shorts`, and
  external game art modules) include an `asset-studio.json` manifest (excluded
  from `.rpak` bundles via `.rusty-exclude`) for the unified Asset Studio Hub
  (`http://192.168.1.10:7860/`) and `studio` CLI (`studio style`, `studio icon`,
  `studio portrait`, `studio attachment`, `studio fx`, `studio serve`).
  `tales workbench` embeds zero-server Asset Studio viewers (`<as-vdtm-viewer>`,
  `<as-mesh-viewer>`, `<as-sprite-player>`, `<as-tileset-tester>`) vendored under
  `src/RustyTales.Cli/Workbench/vendor/asset-studio/` (updated via
  `studio export-embed`).
- Rules belong in ruleset data, not in C#. If Core code mentions a specific
  class, spell, stat name or edition, that's a bug unless it's a fixture. The
  Kernel goes further: it holds no RPG type at all and assumes no grid and no
  party, and `RustyTales.Kernel.csproj` references neither `RustyTales.Core`
  nor `Rusty.Engine`.
- First-party modules may adapt content released under an open licence that
  permits redistribution with attribution: the OGL 1.0a, the ORC License,
  Creative Commons BY or BY-SA, and similar licences whose text you have read.
  Each module carries one licence. Its directory holds that licence's full text
  and every notice it requires (for example `LICENSE-OGL.txt` with the
  section 15 copyright notices, or the CC BY attribution statement), and a
  `PROVENANCE.md` that names the source and edition, maps definitions to source
  sections, and lists what was left out. Respect what the licence excludes
  (Product Identity under the OGL, Reserved Material under the ORC, trademarks
  and setting names), and give a ShareAlike module the same licence. Content
  under different licences goes in different modules. Never add content from
  sources without such a licence, and never fill gaps with text from
  non-open editions.
- The engine must be able to express rule systems the repository doesn't
  distribute. Prove a new Core capability with more than one ruleset shape:
  first-party licensed rulesets and the original fixture rulesets in `tests/`,
  which copy no published text or tables. UA/Dungeon Craft is a reference for
  features, not a source of code or formats.
- When a definition type changes, update the first-party modules and the
  golden transcripts that use it in the same change.

## Product style

Write ordinary readable C#: explicit composition, direct methods, and one
clear mutable owner per domain. Keep operations thin: read, decide, apply,
publish. Use nullable types, file-scoped namespaces, and `internal`/`sealed`
by default. Method bodies should be normal multi-line code, not dense
one-liners.

Avoid ceremony. Don't add any of the following without a concrete,
task-owned failure it prevents:

- revision/staleness fences, proposal/acceptance or "admission" layers,
  repeated hashing, whole-state rollback, or defensive re-validation of
  first-party state;
- hard numeric caps or "bounded" limits that aren't game rules;
- generic buses, service locators or reflection discovery (domains are
  registered explicitly, in a known order);
- compatibility readers for formats that never shipped.

Contracts are the exception this campaign makes on purpose: a registered
domain contract (an interface a domain implements and the Kernel reads, or a
seam an assembly boundary needs, such as `IModuleReader` between the Game and
Presentation) is wanted even while one implementation fills it, because
built-in domains, scripts and native module domains all register against it.

**Generality of the module-facing surface is not ceremony.** The anti-ceremony
rules above target defensive internal machinery (fences, redundant hashing,
speculative internal layers), not designing clean, composable primitives for
unknown downstream authors with no PR access. Exposing a new Tales capability
generically across data definitions, script operations/queries, hooks/events,
and `tales schema` — instead of hardcoding a narrow game-specific special case
— is expected, not over-engineering.

Validate untrusted input once, where it enters: module loading in the Kernel and Core, CLI
arguments, and save loading. After that, trust it. Prefer plain names (load,
check, apply) over vocabulary like admit, authority or fence.

## Engine dependencies and gaps

`Directory.Build.props` holds the exact SDK/runtime pin. `rusty install`
installs it, `rusty status` reports it, and `rusty update` moves it
deliberately: read the release notes it lists, then run the checks below.
Don't make an adjacent Engine checkout a build dependency, and don't modify
one as part of work here.

A consumer repository whose modules carry native domains (`rusty-rifles`,
`rusty-crawler`, `rusty-underworld`) builds on Tales' Engine pin, not its
own: its `tales.json` records the Tales commit it builds against
(`tales workspace pair`), and `node tales.mjs dev|build|tales` fetches that
commit and builds the Tales Game and CLI to play the workspace (native
domains only with `TALES_BAKE=1`). When a
consumer needs a newer Engine than Tales pins, the pin moves in Tales first
(`rusty update` here, with its checks), and the consumer pairs with that
Tales commit. Never build Tales against a sibling checkout with no recorded
commit.

If a mechanism is missing, verify the safe API, name the blocked behavior and
upstream owner, and file or link one narrow Engine request when that's
authorized. Stop that slice and continue independent work. Track open gaps as
tasks in the `rusty-goldbox` Den project, not here.

Engine mechanisms this product relies on:

- **Pure Kernel and Core with thin host adapters.** Neither `RustyTales.Kernel`
  nor `RustyTales.Core` references `Rusty.Engine`; the Kernel exposes `ITalesRandom` (with pure-C# `DeterministicRandom.Shared`),
  `IModuleContainerOpener`, and `IStateStore` (with `FileStateStore`). Both the
  CLI and `RustyTales.Game` use `DeterministicRandom.Shared` for gameplay dice so
  seeded runs, saves and live combat continuations match across hosts.
- **Engine services in the CLI.** `RustyTales.Cli` sets `RustyEngineToolHost`
  only for `.rpak` container reads (`EngineContainerOpener`) and `--store` Engine
  save slots (`EngineStateStore`). Module loads read
  containers in process rather than through `rusty unpack-content`: the
  in-process reader opens a container from its inventory and reads only the
  entries asked for, so a load reads an 857 MB art pack's JSON in about 3 ms
  where unpacking it takes about 390 ms. `module pack` and `module release`,
  which already run the pinned `rusty pack-content`, take the packed
  container's identity from `rusty inspect-content`
  (`ContentPacker.Identity`) instead of starting an Engine host (#11933).
  Directory-based runs,
  `tales character`, `tales sim`, and file-backed `tales play` run purely in
  .NET without starting `EngineTestHost`.
- **Module bundles and containers.** The Game's product content root is
  `src/RustyTales.Game/Content/` (framework `.wgsl` shaders only; no demo
  modules are baked into `product.rpak`). `tales module pack` packs one module
  with the pinned pair's `rusty pack-content`; `ProductContentBundle.OpenContainer`
  opens installed (`InstalledModules`) and workspace (`TALES_WORKSPACES`, e.g.
  `tales workspace launch` or `TALES_WORKSPACES=. rusty dev`) containers as
  bundles, and `Content.OpenBundle` remains supported for any custom product
  bundles. The Kernel reads either
  through host `ModuleSource` / `IModuleContainerOpener` adapters
  (`BundleModuleSource` and `EngineContainerOpener` in
  `RustyTales.Presentation/EngineAdapters.cs`), and a module's
  content identity is the Engine's bundle identity. Don't write a local
  container format, archive reader or second identity hash.
- **Persistence.** Saves (`SaveSlots`) and the ruleset-bound character stable
  (`CharacterStableStore`) operate over the Kernel's `IStateStore`. The Game backs
  them with `EngineStateStore` (`ProductStateStore` in the Engine persistence
  root); the CLI reaches the same Engine slots through `--store`
  and standalone callers can use `FileStateStore`. Don't
  write raw save files from the Game.

## Verification

Run what covers the change. The checks are:

```bash
dotnet test tests/RustyTales.Tests
node --test tests/ui/*.test.mjs tests/scripts/*.test.mjs
dotnet run --project src/RustyTales.Cli -- module validate modules/<id>
rusty build --project src/RustyTales.Game/RustyTales.Game.csproj
```

For periodic or pre-release verification of the extracted showcase campaigns
(`sample-crypt`, `wizardry-delve`, `crystal-keep`, `tactical-expedition`,
`ultima-vale`) and escape rooms, run `../tales-shorts/scripts/smoke.sh`.
`../tales-shorts/tales.json` pairs with the released `tales-v0.3.1` revision
(`86dd07f403c32a060b1d9fa25fa0ee29a0e9ae53`; install the matching binary via
`scripts/install-tales.sh 0.3.1` or set `TALES=...` to verify against a
pre-release build). `smoke.sh` runs `tales workspace build`, verifies all 6
showcase golden transcripts under `../tales-shorts/golden/` (including
generated catacombs, ossuary play and voxel kit dressing, Clockwork Gallery,
and generator commands) plus baked-area recipes, and plays every showcase and
escape-room walkthrough. When `../tales-shorts` is checked out beside this
repository, the optional sibling-repo showcase tests in `RustyTales.Tests`
also execute automatically against those same goldens.

When you change baking, the Sdk or a contract a native domain fills, also
build a baked `tales` from the fixture workspace (the default build bakes
nothing):

```bash
dotnet build src/RustyTales.Cli -p:TalesWorkspaces=$PWD/tests/Fixtures/volley-workspace
```

Golden transcripts live in `tests/RustyTales.Tests/Golden/`. After an
intended behaviour change, regenerate them with `TALES_UPDATE_GOLDEN=1 dotnet
test tests/RustyTales.Tests`, read the diff, and commit it with the change.

`rusty dev --project src/RustyTales.Game/RustyTales.Game.csproj` is the
edit-run loop for the product. `rusty build … --aot` is an explicit
NativeAOT fidelity check, not a routine gate. Keep claims separate: a build,
a validated module, a passing transcript and a visible interaction each prove
something different. Add a check for a specific new behavior. Don't add broad
coverage gates.

Visual work (art, animation, rendering, UI look) isn't finished until examples
are on the shared Asset Workbench feed. Post stills, and for anything that
moves, an in-game video: drive the Game in a crew playtest session
(`rusty-tales-hosted`, the `product-playtest` skill; live-debug `tales.start`
and `tales.event` jump to a scene), record with
`scripts/playtest-clip.sh SESSION out.mp4 FRAMES`, and send them with the
art-proof-viewer `send_media` MCP tool, with a title and a note saying what
changed and how it was captured.

## Review and work hygiene

Use [docs/agent-review/README.md](docs/agent-review/README.md). Every change
gets an Engine-reuse and an existing-product-reuse check. The runtime-trust
lane is the place to push back on ceremony.

This is Patch's solo repository, so skip git ceremony: no feature branches,
pull requests or approval rounds. Commit and push to `main` at the end of
every turn that changed something, once its checks pass, without asking. If
the push is rejected, fetch and rebase onto `origin/main` (the engine-pair
workflow commits pin bumps there), re-run the checks, and push; never
force-push.

Preserve unrelated edits. Keep generated output and installed artifacts
ignored. Don't reset or force-push, and change adjacent repositories only
when the task calls for it. Report what changed, the checks you ran and any
concrete limitations.
