# Product architecture

> The product decides. The Engine guarantees.

This describes what exists. [design.md](design.md) describes the intended
design (Core, the `tales` CLI, modules).

```text
modules/<id>/module.json + definition files + optional scripts/
  -> RustyTales.Kernel (pure .NET: manifests, resolve, definition shapes, expressions, DeterministicRandom, grids, IStateStore, Jint script engine)
  -> RustyTales.Sdk (domain contracts and the DomainRegistry)
  -> RustyTales.Core (pure .NET, game runtime & built-in RPG/world/tactics/systemic domains: definitions, check, evaluate, characters, combat, campaigns)
  -> RustyTales.Cli (`tales`: parse arguments, call Core, Engine adapters for .rpak/--store (containers read in process, entry by entry; pack/release identity from `rusty inspect-content`), print text or --json)

modules/<id>/ staged as Engine content bundles (or packed as containers)
  -> RustyTales.Game (C#: ModuleLibrary -> Core; GameSession; SessionProjection; Core-aware area/combat/FX renderers)
  -> RustyTales.Presentation (C#: Core-free sprites, pictures, VDTM/rigged glTF/Parahuman/directional figures, ragdolls, meshes, spatial backend, host adapters & renderer contracts over the Engine)
  -> Rusty.Engine safe SDK
  -> SDK-generated bind entry point and ABI
  -> packaged Rust host, input, persistence, UI transport and browser shell
  -> DOM companion
```

## Assemblies

The compiler holds four boundaries; a project reference that crosses one the
wrong way doesn't build.

| Assembly | References | Holds |
| --- | --- | --- |
| `RustyTales.Kernel` | Jint (package) | Platform infrastructure with no RPG types and no `Rusty.Engine`: module manifests, kinds, versions, resolution, sources, containers, fetching and the `tales.json` workspace (`Modules/`); definition shapes (`DefinitionType`, `IDefinition`, `DefinitionIds` and the generic field kinds in `Definitions/`); the expression language (`Expressions/`); `ITalesRandom`, `DeterministicRandom` and `DiceRoller` (`Random/`); `IStateStore` (`Persistence/`); grid topology and search (`Grids/`); the generator canvas, random scopes, expression scope, noises and fixed-point arithmetic (`Generation/`); the `PlayFact` base record with `RefusedFact` and `TextFact` (`Facts/`); and the script engine over Jint (`Scripts/`). |
| `RustyTales.Sdk` | `Kernel` | The domain contracts a built-in domain, a baked native module domain or a script registers against, and the `DomainRegistry` that holds them: see [Domains](#domains). `CharacterCapability<T>` supplies typed optional character slots, their versioned codecs, definition shapes and script views; each attached state is copied and saved with its character. It also holds `Presentation/` (`RendererKind`, `RendererKinds`, `AssetMedia`, `ISceneResources`, `FigurePalette`), the Core-free presentation contracts shared between domains, Core, and Presentation. They name Kernel types (`PlayFact`, `DiceRoller`, `DefinitionType`, `IDefinition`, `GenCanvas`, `ModuleDiagnostic`), so the Sdk sits above the Kernel, and a native domain compiles against the Sdk and reaches the Kernel through it. |
| `RustyTales.Core` | `Kernel`, `Sdk` | The built-in game runtime and RPG suite: definitions, rules, characters, combat, tactics, systemic interactions, campaigns, authoring helpers, and built-in domains (`Domains/`). Files here keep their `RustyTales.Core.*` namespaces. |
| `RustyTales.Presentation` | `Rusty.Engine`, `Kernel`, `Sdk` | Core-free Engine presentation layer: the scene's renderer contracts and registry (`Scene/`: `IAreaRenderer`, `IFigureRenderer`, `RendererRegistry`, `SceneArt`, `SceneIds`, `SceneFacts`, `SceneTweens`, `WorldCamera`, `BoxFigure`, `FigurePartMask`, `RagdollController`), the built-in figure renderers (`BillboardFigures`, `VdtmFigures`, `RiggedGlbFigures` and `ParahumanFigures` over the shared `SkinnedFigure`, `DirectionalStillsFigures`), generic art/mesh helpers (`SpriteArt`, `PictureArt`, `VdtmArt`, `TextureSampling`, `PlaybackFrames`, `BoxMesh`, `GlbMesh`, `GlbMaterialSlot`, `IModuleReader`), and `Spatial/EngineSpatialBackend`. Zero `RustyTales.Core` dependency. |
| `RustyTales.Inference` | *(none)* | Opt-in, NativeAOT-clean local specialist inference sidecar (`HelpersConfig`, `HelpersConfigStore`, `LocalInferenceClient`, `LlamaServerSidecar`, `SidecarInstaller`, `SpecialistRouter` for Sir/Osiris/Porter, `HelpersHost`). Disabled by default; keeps HTTP/process management out of `Kernel` and `Core` and stores binaries/weights in user app-data outside `.rpak` bundles. |

Baked native module domains (see [Domains](#domains)) add two:

| Assembly | References | Holds |
| --- | --- | --- |
| `RustyTales.Baked` | `Sdk` | Each baked module's `native/` sources (outside `native/game/`) and the generated `BakedDomains` list (`All`, `Modules`). With nothing baked it compiles `Unbaked/BakedDomains.cs`, an empty list. |
| `RustyTales.Baked.Game` | `Baked`, `Presentation` | Each baked module's `native/game/` renderers and the generated `BakedRenderers.Register`; empty (`Unbaked/`) with nothing baked. |

`RustyTales.Cli` references `Core`, `Inference`, `Presentation` and `Baked`; `RustyTales.Game` references
`Core`, `Inference`, `Presentation` and `Baked.Game`. `RustyTales.Bake` is the build tool
that writes the baked lists (it references only the Kernel, and nothing
references its output). `tests/RustyTales.Tests.Beacons` references only the Sdk: it
is the test domain that proves the contracts need nothing from Core.
`tests/RustyTales.Tests.Volley` compiles the volley fixture workspace's native
domain (`tests/Fixtures/volley-workspace`) for the tests, the way a bake
does.

Some generic machinery still lives in Core because it closes over RPG names.
Domains already add to it through the registry; what stays, and why:

- `Definitions/`: `Definition` itself (it carries the compiled expression
  sites, whose roots are RPG reads), the RPG field kinds (`ExpressionKind`
  and its `Roots` such as `self`, `target`, `class`, `item`, `combat`,
  `campaign`; `StatKind`, `ModifierKind`, `OperationKind`, `UseKind`,
  `ItemEntryKind`, `MemberSelectorKind`, `TableRowsKind`, `PatchSetKind`),
  the built-in types in `DefinitionTypes` and `EventTypes`, and
  `DefinitionReader`, which reads them and asks the registry for every type,
  kind and generator step it doesn't own. Domains see definitions through the
  Kernel's `IDefinition`.
- `Modules/DefinitionFiles.cs`, `DefinitionComposer.cs`, `SceneLowerer.cs`,
  `ModuleLoader.cs` and `ModuleSet.cs`: they build and hold a `RuleSet`, which
  answers the Sdk's `IDefinitionLookup`. `ModuleScaffold.cs` writes RPG
  starting definitions.
- `Generation/GeneratorRunner.cs` runs over a `RuleSet` and gives steps a
  `GenLayer`; the ten built-in steps (`GenSteps.cs`, `GenSteps.Wfc.cs`) are
  registered by `Domains/Generation/GenerationDomain.cs`, but their shapes stay in
  `GenerationTypes` because their rules are expression fields over the `gen`
  and `cell` roots.
- `Expressions/ExpressionFunctions.cs` and `ExpressionReference.cs`: the
  functions and reference name RPG reads. The registry records a domain's
  script roots and functions; the expression checker doesn't read them yet.
- `Grids/AreaCombatProjector.cs`: projects an area onto a combat field.
- The RPG's own play facts in `Campaigns/PlayFact.cs`, and the built-in play
  commands, which `CampaignRunner` still parses as text after registered
  domain commands decline the words.

Session, hosting and recording stay in `RustyTales.Game`: `GameSession`,
`HostedGame`, `SessionRecorder` and `TurnWake`, with the Engine product entry
`RustyTalesProduct`. So do the RPG/Core-coupled renderers:
`Presentation/SceneView.cs`, `GameAudio.cs`, `GameVideo.cs` (in
`RustyTales.Game.Presentation`), plus the Core-aware area renderers, combat
scene, paperdoll, prefabs, environmental FX, socket attachments, vignettes and
`GameRenderers.BuiltIn()` under `src/RustyTales.Game/Presentation/` (which
bridge `RuleSet`/`CampaignRunner` onto `Presentation`'s Core-free contracts via
`GameAreaScene` / `SceneResources`).

## Scene renderers

What the view window draws is made by renderers chosen by kind, in
`src/RustyTales.Presentation/Scene/`:

- An `IAreaRenderer` draws the world an area is made of (walls, floor, tiles,
  or a retained Engine presentation such as a voxel scene or a heightfield it
  updates itself) and returns the `AreaLayout` the camera fits to: cell size,
  eye height and whether the ground rolls smoothly (`SmoothGround`, so the
  first-person eye follows it between cells). The ground's height is not the
  renderer's: the first-person eye, props, actors, prefabs and cell FX stand
  on `runner.Grid.GroundAt`, which asks the spatial world
  (`ISpatialWorld.Ground`, see [The spatial seam](#the-spatial-seam)).
  The kind is the area's `renderer`, else `tilemap` for an area with a
  tilemap, else `edge_walls` (`RendererKinds.AreaKindOf`). `SceneView` keeps
  one renderer per kind it has shown and calls `Leave` on the old one when the
  kind changes or no area shows (combat, the title).
- An `IFigureRenderer` makes `IFigure`s from a figure-slot asset: combatants and
  terrain in `CombatScene`, the overhead party token, area props and actors in
  `SceneView`, and the `Paperdoll`. The kind is the asset's `figure.kind` (a
  model's, or `directional_stills` for a sheet of views), else `vdtm` for a
  sheet naming one, else `billboard` (`RendererKinds.FigureKindOf`).
  A figure is placed (`FigurePose`: ground, yaw, flip, scale), plays named
  animations, emits its appearances into `SceneFacts`, reports sockets
  (`FigureSocket`: parent object, joint, grip) that `SocketAttachments` hang
  equipment on, and retires its handles. Timed motion is the scene's to add on
  top of `Place`. `BoxFigure` stands in where there is no art.
- `RendererRegistry` holds the factories by kind; `RendererRegistry.BuiltInFigures()`
  registers the Core-free figure renderers (`billboard`, `vdtm`, `rigged_glb`,
  `parahuman`, and `directional_stills`), and `GameRenderers.BuiltIn()` in
  `RustyTales.Game` adds the built-in area renderers (`edge_walls`, `tilemap`,
  `voxels`, `terrain`, `mesh_kit`, `place_mesh` and `continuous`, which the
  built-in `VoxelDomain`, `TerrainDomain`, `MeshKitDomain`, `PlaceMeshDomain`
  and `ContinuousWorldDomain` declare). `Open` makes one scene's
  `SceneRenderers` over `SceneServices` (the Engine, the scene's `SceneIds`,
  its `SceneArt`, its `SceneEye`: where the camera stands, which
  `SceneView` sets whenever it moves the camera; and its `ImpactSounds`: what
  things sound like where they hit each other).
- `SceneIds` hands out every Engine ID a scene uses, in four namespaces
  (objects, emitters, lights, decals): `Take()` for one, `Reserve(n)` for a
  block numbered from its start each step. IDs are never reused.
- `SceneArt` opens module art once per asset content (textures, materials,
  picture and sheet frames, VDTM puppets, and models through `ModelFor`) and
  is shared by every renderer.

A native domain baked into Tales adds a renderer in two halves. In
`Register` it declares the kind, `domain.RendererKind(new RendererKind(name,
subject, description))`, so module validation and `tales schema renderers`
know it without the Engine (`RendererKinds.All(domains)`: the built-in kinds,
then the declared ones; declaring a built-in name is refused). The Game then
registers the factory that draws it with `RendererRegistry.AddArea` or
`AddFigure`. A baked module's `native/game/` class does the second half
(`BakedRenderers`, see [Baked native domains](#baked-native-domains)).
Both halves meet in `src/RustyTales.Game/GameComposition.cs`:
its `Domains` are what `ModuleLibrary` loads modules under, and its
`Renderers()` are what `SceneView` draws with. `SceneView` checks them
against each other when it opens (`RendererRegistry.CheckAgainst`): a
declared kind with no renderer, or a renderer for a kind no domain declares,
stops the Game at startup instead of failing on the first area or figure
that names it. `rigged_glb` (`RiggedGlbFigures.cs`) draws a `model` asset: a skinned
glTF opened with the Engine `Animation` service, sized to `figure.height`,
playing the glTF animations `figure.clips` maps, with `figure.sockets` riding
joints through `MeshJointAttachment`. `SkinnedFigure.cs` holds what it shares with
`parahuman` figures (clips, timed phases, hidden parts, sockets, placement, the
hit flash, and keeping all of them when a wardrobe rebuilds the mesh); each kind
adds only where its mesh comes from and its paint or clothes. Core checks a model against its GLB
(`Rules/GlbModel.cs`, `RuleSetBuilder.Renderers.cs`), and `tales schema
renderers` lists the kinds.

A rigged model is recoloured by palette (`IFigure.Paint`): a glTF material is
in the zone its name starts with (`primary`, `primary.cloth`;
`Sdk/Presentation/FigurePalette.cs`), and `figure.palette` with a
character's `look.palette` over it gives each zone a colour. The figure hands
the Engine one per-appearance factor set (`UpdateAnimatedMeshMaterialFactors`)
replacing each painted slot's base colour, and the emission of one that glows,
so the textures still shade it; `GlbMaterialSlot` reads the model's materials
the first time a palette paints it, and a figure no palette paints makes no
call. Mesh attachments take the wearer's `IFigure.Palette` the same way
through `UpdateStaticMeshMaterialFactors`, unless they `keep_colors`. The
`set_palette` operation (`CharacterFigure.SetPalette`) changes a member's
colours in play, and they are saved with the character.

`voxels` (`VoxelAreaRenderer.cs`, ported from Rusty Rifles' dungeon scene)
builds an area from voxels over its map: `VoxelArchitecture` (plain C#) turns
the map's edges into walls `wall_thickness` voxels into each cell, with posts
where walls meet, doors to `door_height` and arches when they open, and each
cell's floor and ceiling at the heights its profile in the area's `voxels`
block gives (`AreaVoxels` in Core: open, solid rock, a slope or a diagonal, at
floor and ceiling heights in voxels, the shapes Underworld's tiles need). The
voxels live in an Engine spatial session, edited by difference when a secret
is found, a door's jambs change or a wall piece shows another: `VoxelPlan`
compares what the area was built from with what it is now, and only the cells
about a change are built anew, unless that is most of them. They show through
a retained directional voxel scene: each distinct block (the surface on its
sides, and on its top or bottom when a floor or ceiling) is one material slot,
faced with `VoxelSurfaceMaterials`, an authored catalog of a `surface_set`'s
surfaces repeating every `size` metres. The area is laid out one world unit a
cell like every other; `cell_size` turns its metre-valued fields (eye height,
surface sizes) into cells. The voxels are presentation: the map still says
where the party may go, and `tales play` never builds them. `detail` splits
every authored voxel for finer cubes; heights and radii stay in authored
voxels.

With `breakable` the voxels are the walls. They stand in the area's own
collision session, so bodies, shots, sight and navigation go through a hole
(`ContinuousWorld`, `HostFillsVoxels`), and navigation cells are about 0.3 of
a cell. What a cut leaves without a hold on the floor falls as an Engine body
(`VoxelBreaks.cs`). A piece that lands square becomes voxels again; one that
lands at an angle stays a body. Floors, ceilings and the outer cells never
break. `inside` is what solid parts are made of behind their faces. `props`
are boxes of voxels too, and one tells the game when less than half of it
stands: its `on_break` event runs once (`VoxelDomain`, step `voxels.props`).
A prop is one box or one of the area's `prop_shapes`, built from several, with
parts cut out of it. `prop_lights` gives every prop of a shape a light
(`VoxelPropLamps`), turned with it. It goes out for good with more than half
of the prop, or of the glass its `spent` names, and what still stands of that
glass turns dark.
The features section saves the cuts, what fell and the props that broke, the
cuts and falls as runs (`VoxelRuns`).

A `voxel_kit` dresses such an area in relief: panels, ribs, vents, lamps,
door frames and doors, floors and ceilings, all made of the area's own
voxels. Its *pieces* are small drawings in depth (rows of characters, and a
legend of layers cut into the face or set out of it), and its *styles* are
rules that lay them: bands along a wall, ribs between bays, panels
everywhere, inserts `every` so many cells, and what frames a doorway and
hangs in it as its leaf (`VoxelLeaves`, which swings or lifts). An area names
`kit` and `style`, a profile may name another style, and `voxels.pieces` puts
single pieces on walls by hand: the rules leave them free. A generator puts
pieces beside its features (`emit.voxels.feature_pieces`), so hand-made and
generated areas are dressed alike.
`VoxelKit` reads the kit, `VoxelDressing` (both Core, from the map alone)
finds the straight walls and decides which piece goes where, and
`VoxelRelief` lays them into the field before it is meshed: relief is cut
and stacked, not drawn on. Where a piece has no room, or a found secret or a
script changed the wall, the wall stays plain there. A piece may give light
(`light`), which joins the area's stationary lights and goes out when the
voxel it shines from is shot away; what still stands of the lamp then turns
into what `light.spent` says, a tube into dark glass. `set_voxel_piece` swaps
a piece by its `id`, and the `voxel_pieces` query finds them. `VoxelKitDomain`
checks that an area has the surfaces, the depth and the headroom its styles
need.

A surface with `tones` gives every voxel a shade of its own (`VoxelTones`,
drawn by `src/RustyTales.Game/Content/voxel_tones.wgsl`): by voxel, by patches of a few and by
whole stretches, with grime in the corners. The shade goes with the voxel, so
a piece that breaks off keeps it and faces of one surface still merge. A far
cube that the Engine draws wider has one shade too.

A surface with `relief` (either an inline `{ picture, border?, wear? }` object
or the name of a shared pattern in `surface_set.reliefs`, read by
`SurfaceRelief.cs`) hands a half-cube relief picture to the Engine
(`Graphics.SetCubeRelief`) from `VoxelSurfaceMaterials` before the voxel scene
or voxel body presentations are made. Near the camera the Engine cuts the
picture half a cube deep into visible faces of small-cube walls, floors, props
and broken loose pieces while leaving collision, saves and network on whole
cubes; giving tone or worn variants the same relief lets them share patches.

Bodies don't meet relief. A dressed breakable area holds two collision
sessions: the shown one takes shots, sight and falling pieces, and a plain
one (`VoxelWalked`: the walls without their dressing, with the same holes)
takes steps, sweeps and navigation, so nobody catches on a rivet.

The game owns this field, not Core. Falling pieces need the Engine's
physics, which `tales play` doesn't have, so there a breakable area's map
stands for its walls and nothing breaks.

`flows` puts smoke, heat, water, fire and the fronts of charges into a voxel
area. The Engine moves them through its rooms, past open doors and through
whatever hole play makes (`VoxelFlows.cs`, over the Engine's `VoxelPlace`,
`Smoke`, `PlaceWater`, `Fire` and `Blast`), and rubble lighter than water floats.
`FlowsDomain` (Core) has the rest: the sources and fills of the `area.flows`
block or of a generator's `emit.flows`, the `set_smoke`, `set_water`,
`set_fire`, `puff_smoke`, `pour_water`, `flare` and `douse` operations with the
`set_flows` event, the `flows` command, how much smoke hides a target
(`sight_threshold`), and how water slows whoever wades (`wading`) and, where the
area gives `wading.carries`, takes them along. Nobody, the
player's figures included, picks a target that smoke hides; a shot along the way
the player looks still strikes whoever stands in it. A current goes into the
Engine's own character step, so walls and doors stop whom it carries: the party's
own step takes it in, and `TacticalWorld.Carry` steps everyone else, whose own
walking goes in longer steps. Whoever stands in their way holds them up
(`TacticalWorld.HeldUp`), so nobody ends inside someone else. It carries nobody on a
grid, in the air or while turns are taken. Those who mind hazards keep out of water that would carry them off faster
than they wade. Core asks what
is where through `IAreaFlows` (Sdk), which scripts read as `world.air_at`,
`world.water_at`, `world.fire_at` and `world.seen_through`. On entering an area and
after a load the Engine first reads its rooms: until then it is `Pending` and
everything is clear and dry. Nobody sees that, because the area's cover
(`SceneView.PollResourcePreparation`) stays and the clock stands until the smoke
and the water are there, 10 s at the most. The clock stands from the update that
loads or enters the area, before it was ever drawn (`GameSession.AwaitsFlows`);
only a command that passes time itself, such as `wait`, still does. Steps of a clock that is run by hand
(`engine.time.advance`) pass by meanwhile; `clock.holding` in `tales.observe`
says so. A unit of the world counts as a metre.

What a surface does stands with it on `surface_set.surfaces.<name>`, beside
`density` (`SurfaceMatter.cs`): `burns` says that it catches fire, how long it
lasts and which surface it leaves behind; `stands` the pressure that one voxel of
it stands; `conducts` that a current runs in it. `VoxelMatters.cs` makes one Engine
material of all that a surface says, `sounds` and `density` too, for each voxel slot,
and fire, blasts, heat, shocks, sounds and falling pieces all go by that table. How a
wall takes up warmth and what flies of it as it breaks follow from what it burns or
sounds `like`. On a floor its own surface counts, not that of the wall beside it.

`sounds` says what a surface sounds like (`SurfaceSounds.cs`): `like` wood, stone,
brick, metal, glass, bone or earth, tuned by `pitch`, `ring`, `brightness`, `volume`
and `hollow`, with clips of its own in `hits`. The Engine makes the sounds
(`engine.Impacts`), so a module brings no recordings. Pieces that fall, hit and scrape
then sound by themselves, on their own surface and on what they land on. So does what a
shot, a carve or a blast takes out of a wall, as one blow for each surface, as heavy as
what went of it (`VoxelAreaRenderer.Sounds.cs`). Fire takes voxels without a blow. A
surface without `sounds` is silent, and an area without any costs nothing. Leave them out
of a `scorch_surface`: what it marked then goes on sounding as before. Footsteps stay
with `sound_cue.footstep`.

While a voxel area is seen in first person, its voxels and shut doors stand between
what sounds in it and the ear (`SceneView.HearThrough`): bangs, blows and the area's
and prefabs' looping sounds are dull behind a wall, come round through doorways and
echo as the room does. A shut door is thin, so it makes them quieter but hardly duller.
A looping sound with `acoustics` `dry` is left as it is, and so is every one-shot clip.

The operation `strike`, in an event or a script, sounds one blow that nothing in the
area makes: a mesh prop that breaks, a casing on the floor. It takes `pos`, `kilograms`,
`speed` and either a `surface` of the area or what it sounds `like`. It acts on the area
the party is in and is heard only while that area is shown: `tales play` prints nothing
for it, and it leaves nothing in a save. `ImpactSounds.cs` owns the Engine's one list of
materials and slots; `SceneServices.Sounds` hands it to every renderer.

- **Fire** (`Fires.cs`, `VoxelFire.cs`). It spreads by itself over what burns,
  smokes where the area has `smoke`, warms and lights the rooms, and water puts
  it out. `fire.hurts` runs its operations on whoever stands in more heat than
  its `from`. Voxels that char or burn away are cuts like any other, so what they
  held up falls. A `flare` is over in a moment and most of its heat goes into the
  room, so it leaves fuel burning on what lies in its box for its `seconds`: five
  light boards. A load or a way back into the area lights what burned the same way.
  Rain falls on it where the area's `atmosphere.precipitation` has a `rain` in
  millimetres an hour, whatever the drops look like: under the open sky and not
  under a roof. A crate well alight goes out within 25 seconds at 100 and within
  15 at 300; at 50 and less it hardly does.
- **Charges** (`Blows.cs`, `VoxelBlasts.cs`, `BlastArrivals.cs`). A `blast` event with a `charge`
  sets it off where the area has `flows.blasts`: a front runs through the rooms
  and breaks what does not stand it, shut doors with it, and `blasts.hurts` says
  how its pressure turns into the event's damage. The Engine draws and sounds it:
  a charge bangs by itself, so its event needs no `sound`. `blasts.volume` says how
  loud, 0 for a module that plays a clip of its own. Floors and ceilings stand
  whatever comes, and of a wall over four voxels thick only the face goes. With
  `lights` it throws burning fuel about, which burns once the front is past. The
  front and the damage come some moments after the event, as `blast_hit` facts and
  the `flows.blast_hit` hook; a front that only blows, at 20 m/s or more, is told
  with no damage. Each charge comes to someone once, however soon after another;
  only charges that go off together, or whose fronts come within some 5 ms, are one
  front, of the greater charge. `BlastArrivals` tells a front after 0.01 s
  (`BlastExposure(tells: 0.01f)`); if a front grows afterwards and is told a second
  time (`Before > 0`), `Blows.Strike` applies only the remaining damage delta up to
  the new peak without re-running event operations. In a continuous area the wind behind the front throws
  bodies. A locked door stands unless it says `"blasts": true`. Everywhere else, and
  in `tales play`, the same event hurts by its `radius`.
- **Breath** (`Drowning.cs`). `wading.drowns` says how long someone holds their
  breath and which operations run on them once it is gone, each `every` seconds
  until their head is out, which gives them all of it back. The party's head is as
  high as the area's `eye_height`, another's at nine tenths of their body's height,
  so a small one goes under before a tall one. The clock counts for it while turns
  are taken as well. Who needs no air says so with a modifier on the operations'
  `damage_type`, and an area without the block drowns nobody. Scripts read
  `world.breath(who)`, null where nobody drowns, and hear `flows.went_under` and
  `flows.came_up`; all of them name people as the world does: `"party"`, a body's
  ID or a character's. A save keeps how long each has been under, and when the player
  goes on as another of the squad each keeps the breath they have. While the party's
  eyes are under, `GameAudio` turns the world's sounds down, as the Engine cannot
  muffle a bus yet (rusty-engine #12664); music and the interface stay. The Engine
  draws the water from inside by itself.
- **Shocks** (`Blows.cs`). The `shock` event and operation let a current run from
  a point through water and what `conducts`, and run operations on everyone it
  comes to.

What flows is heard where the module names a sound for it, and is silent without.
Any source may have a looping `sound`, as may the operations and the `set_flows` event
that change it; a save keeps it. `fire.sound` is heard wherever something burns and
`water.fall_sound` wherever water falls on something, the louder the more it is. Each
plays in four places at the most, those that are loudest where the camera stands
and none out of the sound's range (`FlowLoops.cs`). A bare name of a sound or an
fx is of the module that wrote it, be that the area's, an event's or a script's:
sources keep it as `module:id`, in a save too. `water.wade` takes the place of the footstep where the water is deep
enough to slow the party (`WadingSteps.cs`). `GameAudio` plays them all, and lets the
loops come and go softly.

The features section saves the sources as play left them, the water as it stands,
what burns and what is still to be poured in: water poured into an area the party
is not in waits there for them. The smoke and the warmth in the air are saved cell
by cell, and thin out by the area's `smoke.settles` for as long as the party is away.
The heat in walls and floors is not saved.
`tales play` has nothing to run them in, so there the air is clear, the floors
dry and nothing burns, and the sources are only kept. After an area is shown its
flows start as soon as the Engine has read its rooms, a few seconds for a large
one.

`terrain` (`TerrainAreaRenderer.cs`) draws open country from an area's
`terrain` block over the Engine's `Heightfield` and `Vegetation` services.
`AreaTerrain` (Core) reads the block: a height map stretched over the map
(a pixel's level is its red channel with green as finer steps), the grounds
and the ground map that says which lies where, and the vegetation layers;
the height and ground map images are decoded as the module set loads
(`RuleSet.MapImages`), since the Game can't read its modules afterwards.
Heightfield and vegetation units are metres, scaled into the scene's cells
by 1 / `cell_size` with the map's north-west corner at the origin. A
`HeightfieldStreamer` samples tiles on the Engine's workers from the
immutable `AreaTerrain` (heights, and one-hot terrain layer weights from the
ground map), drawn with a terrain layer material blending the grounds'
`VoxelSurfaceMaterials`; a `VegetationStreamer` samples the same heights and
the ground classes each layer grows on, with hand-placed copies as tile
records, and each layer grows a `VegetationSprite` (an upright picture).
Both focus on the camera (`SceneEye`). The map's walls aren't drawn; the map still says
where the party may go, and the spatial world says where the ground is.

`mesh_kit` (`MeshKitAreaRenderer.cs`) draws modular 3D mesh-kit ("prefab
tilemap") areas from a reusable `mesh_kit` definition (`MeshKitDomain` and
`AreaMeshKit` in Core): static binary glTF (`.glb`) pieces mapped to edge-wall
roles (`floor`, `ceiling`, `wall`, `door`, `arch`, `secret`, `post`,
`inner_corner`, `outer_corner`, `pit`) and/or 2D glyph `layers` (with
deterministic variants, `random_yaw`, overlays, elevation, and `4bit_rotated` /
`4bit` auto-tiling). `GlbMesh` decodes static `.glb` geometry and node
hierarchies in plain C#, and `MeshKitGeometry` transforms and merges every
placed piece across the area into one combined `MeshResource` with one
`MeshGroup` per distinct material slot (minimal drawcalls). Opening a door or
triggering a pit invalidates `AreaBuildKey` and rebuilds the combined area mesh,
retiring old handles cleanly after publish.

`directional_stills` (`DirectionalStillsFigures.cs`) draws a sheet of still
views of a figure (`figure.views`: 1, 2, 4, 8 or 16, view 0 its front and
each next one a turn clockwise around it, Crawler's convention): one upright
sprite whose paused playback holds the views, with the view chosen from where
`SceneEye` stands relative to the figure's ground and yaw, and selected with
`SelectSpritePlaybackFrame` as the camera moves. A prop's `facing` turns it.

### Lights, sky and renderer settings

Tales owns every world light: the Game sets
`RustyEngineProductDefaultWorldLights` to `disabled`, and
`Scene/SceneLights.cs` keeps the scene's own four (a fill, a key light, a
sun and the light the party carries) from what
`CampaignRunner.EvaluateLighting` and `EvaluateSky` read out of an area's
`lighting` and `sky`, and the area's stationary lights from
`PlaceMeshDomain.ActiveLights` and `MeshKitDomain.ActiveLights`:

- the fill and exposure from `ambient` and `tint`, over a copy of the
  Engine's neutral rig (its hemisphere and its key from above), so an area
  that authors no lighting looks as it did under the Engine's default lights;
  where an area authors lighting the rig follows its ambient, and under a sun
  the fill keeps the sky's share and the sun replaces the key;
- the bounced light (`AreaBouncedLight`) from `lighting.bounced`: the
  Engine's probe volume over the box the area fills (its map and the heights
  of its cells for `voxels` and `edge_walls`, a place_mesh's geometry, else
  `continuous.bounds`), checked at load against the probes the Engine keeps in
  one. It would drown in the rig, so with it the key is out and the fill an
  even `Ambient` light, and it goes with the scene;
- `lighting.exposure` and `lighting.tone_mapping` in place of the exposure
  that follows the ambient, and no curve;
- the stationary lights: an area's `lights` and `place_mesh.lights`, a
  generator's `emit.lights` (which can hang them under their own cell's
  ceiling), a mesh kit piece's, and those `set_light` changes or adds. How one
  shines is its `LightBeam`: to every side or, as a spot, one way in a cone,
  its falloff and its shadow. Each keeps its Engine light, under its own ID,
  for as long as it is shown, and is sent only when it changes: a light that
  took over another's handle would have the Engine draw its shadow and bake
  the bounced light again. All of an area's lights are shown, except where the
  renderer reports that it draws without clustered lighting and so goes
  through every light at every pixel: then the nearest 40;
- the sun (`AreaSun`) from `lighting.sun`, placed by `time` (the hour, an
  expression, so day and night follow whatever the campaign counts) or by a
  fixed `direction`;
- the carried light (`AreaCarriedLight`) from `lighting.carried`, else a plain
  torch in first person and a lantern overhead while a member carries light;
- the Engine sky: the clear colour or a panorama, blended with `sky.night`
  as a timed sun sets (`SetSkyBackgroundBlend`), the atmosphere's sun disc
  and horizon haze (`SetAtmosphere`), and the sky's own light
  (`SetSkyLight`).

Fog, bloom, wind and precipitation stay with `EnvironmentalFx` (an area's
`atmosphere`; `VoxelFlows` hands the `rain` in it to the rooms), and FX and
prefabs have light layers of their own. Any of
these lights casts shadows when it says `shadows`, and only while the
renderer draws shadows: `SceneLights.ShowCampaign` sets the campaign's
`rendering` (shadows, GPU culling, ambient occlusion, antialiasing) through
`RendererSettings.Set` when a campaign opens, over what the game itself asked
for before, which is what holds again without a campaign and where one says
nothing. The player's choices under Video in the options menu
apply over these; the UI sets the campaign's `cursor` with
`context.ui.setCursorMode`.

## Owners

| Path or service | Responsibility |
| --- | --- |
| `src/RustyTales.Kernel/Modules/ManifestReader.cs` | Reading and checking one `module.json`; the manifest field list (including optional minimum `"tales"` version) |
| `src/RustyTales.Kernel/Modules/ModuleManifest.cs`, `ModuleIds.cs`, `ModuleKind.cs`, `ModuleVersion.cs`, `VersionRange.cs` and `TalesVersion.cs` | A manifest's fields, module ID rules, the module kinds, versions, `requires` ranges, and the canonical build-stamped Rusty Tales release version (`<TalesVersion>`, `tales-vMAJOR.MINOR.PATCH`) |
| `src/RustyTales.Core/Modules/TalesCompatibility.cs` | Load-time minimum Rusty Tales version enforcement across resolved module manifests (`manifest.tales-version`) |
| `src/RustyTales.Kernel/Modules/ReleaseSource.cs`, `ReleaseIndex.cs`, `ModuleFetcher.cs` and `InstalledSources.cs` | Where a module is published, the `module-index.json` a release carries, fetching a module and its missing requirements into the library (the download's SHA-256 checked against the index before it moves in, then the container's identity), and the library's `sources.json` record. A fetch hands out read and download steps (`ModuleFetch`), which the CLI does at once with .NET and the Game does over Engine `Http` across updates |
| `src/RustyTales.Core/Modules/ModuleSet.cs` and `src/RustyTales.Kernel/Modules/ModuleDiagnostic.cs` | A loaded module set with its rules, and a diagnostic naming module, file, JSON path and rule |
| `src/RustyTales.Kernel/Modules/PngImage.cs`, `PngRgba.cs` and `WebmVideo.cs` | Checking an asset image is an 8-bit RGBA PNG and reading its size, pure .NET 8-bit RGB(A) PNG decoding/encoding (puppet sheets in the CLI, terrain height and ground maps in Core), and checking WebM EBML video containers admitted by Engine video |
| `src/RustyTales.Kernel/Modules/JsonFiles.cs` and `DirectoryListing.cs` | Reading JSON files with located parse errors, and listing a module's files in a stable order |
| `src/RustyTales.Kernel/Modules/ModuleSearchPaths.cs` and `Workspace.cs` | Search directories from `--modules` and `tales.json`, and the `tales.json` workspace manifest (its `modules` list and optional `authoring` part) |
| `src/RustyTales.Kernel/Modules/ModuleResolver.cs` and `LoadedModule.cs` | Version selection, load order, cycles and kind rules; each resolved module with what its requirements resolved to |
| `src/RustyTales.Kernel/Modules/ModuleSource.cs` | Where a module's files come from (`DirectoryModuleSource` on disk), the packed content identity a bundle source reads, and comparing two copies' content |
| `src/RustyTales.Kernel/Modules/BundleExclusions.cs` | A module's `.rusty-exclude`, read with the Engine's matching rule, so a directory lists and hashes only what its bundle and container keep; `Standard` is what every module and genre kit writes |
| `src/RustyTales.Kernel/Modules/ModuleContainers.cs` | The Kernel's `IModuleContainerOpener` / `OpenedModuleContainer` seam for reading packaged `.rpak` containers without depending on `Rusty.Engine` |
| `src/RustyTales.Kernel/Modules/ModuleCatalog.cs` | The candidate modules a load picks requirements from: module directories and installed containers in the search directories |
| `src/RustyTales.Kernel/Modules/InstalledModules.cs` | Installed module containers: the module library directory, file names, opening the containers in a directory |
| `src/RustyTales.Core/Modules/DefinitionFiles.cs`, `DefinitionComposer.cs` and `SceneLowerer.cs` | Finding and parsing a module's definition files (single object or JSON array), applying `patch` entries in load order, resolving `extends` inheritance with per-field module provenance, and lowering compact `scene` dialogue graphs into validated `event` chains with reachability/softlock checks |
| `src/RustyTales.Core/Definitions/` | Definition types and their fields (`DefinitionTypes` and its domain partials, the `schema` source), checking one definition against its type (`DefinitionReader`), media: what an asset is and which media each slot accepts (`Media`), and the panel proportions a skin or the player may set (`SkinLayout`) |
| `src/RustyTales.Kernel/Expressions/` and `src/RustyTales.Core/Expressions/` | The expression language in the Kernel (lexer, parser, syntax tree, types and values); the functions it may call (`ExpressionFunctions`) and the language reference `tales schema expressions` prints stay in Core, since both name RPG reads such as `class_min`, `equipped` and `party_count` |
| `src/RustyTales.Core/Rules/RuleSetBuilder.cs` and its partials | Cross-module checks: references and `requires` visibility (and that an asset fits its media slot), stats, table rows, expression types, modifiers, characters/lifepaths, combat/behaviors, campaigns, asset images and wall-set frames |
| `src/RustyTales.Core/Rules/ExpressionChecker.cs` | Expression type checking against a rule set |
| `src/RustyTales.Core/Rules/RuleSet.cs` | The checked definitions of a module set, lookups and ad hoc compilation |
| `src/RustyTales.Core/Rules/Evaluator.cs` | Evaluating expressions, stats with modifiers (including per-hit-location armor/defense and `equipped_weight`/`pack_weight`/`carried_weight` + `equipped_sum`), and checks (including `hit.location`/`hit.defense` and `check_target_bonus`) |
| `src/RustyTales.Core/Rules/Creature.cs` | A creature an expression reads, and reading one from JSON |
| `src/RustyTales.Kernel/Random/TalesRandom.cs` and `DiceRoller.cs` | Pure-.NET deterministic RNG (`ITalesRandom`, `DeterministicRandom.Shared`) and dice roller with roll records; scoped streams for continuous commands and keyed draws for persisted live battles |
| `src/RustyTales.Core/Characters/Character.cs` | A character's state, including the persisted term-career ledger, authored perception scope/mode and absolute campaign-day condition expiries, and the creature view expressions read |
| `src/RustyTales.Core/Characters/CharacterDefinitions.cs` | The blocks of a `character` definition and the character data each field holds: reading one into the character everyone made from it starts as (`RuleSet.Prototypes`), checking it, and writing a character out as a definition |
| `src/RustyTales.Core/Characters/Attitudes.cs` | A character's own attitudes to other characters, the party and factions, which of them applies to someone, and setting one |
| `src/RustyTales.Core/Characters/CharacterMaker.cs` | Making a character from its definition and working out what the definition leaves to expressions and dice. Every character of a campaign gets its ID first and is rolled on dice scoped by campaign seed and that ID, so its roll doesn't depend on what else was made or rolled; `tales sim` rolls its own with the fight's dice |
| `src/RustyTales.Core/Characters/CharacterIds.cs` | Campaign-local character ID allocation: one saved counter for numbered characters, and what each named ID was given to (`CharacterSource`: a definition, a place inside one, or a script's key), including removed residents, so a clash can name both |
| `src/RustyTales.Core/Characters/CharacterCollection.cs` and `CharacterSelector.cs` | The campaign's ID-keyed character collection and ordered membership lists, who stands in each area by themselves, and shared ID/number/unambiguous-name resolution for player commands |
| `src/RustyTales.Core/Domains/Party/Temporary.cs` | `TemporaryCharacters` (`runner.Temporaries`): the `temporary` block, `set_temporary`, the clock work that ends a stay, summons outside fights, whoever joins a fight beside the one they are bound to, and `Remove`, the one way a character leaves the campaign, after `character.removed` |
| `src/RustyTales.Core/Domains/Actors/Following.cs` | Who walks after whom, on a map and from one area to the next |
| `src/RustyTales.Core/Characters/LevelPlan.cs` | Levels no player chooses for: those anyone outside the player's party takes by their definition's `progression.plan`, those `alter_level` gives, and the load check that every such choice is planned |
| `src/RustyTales.Core/Characters/CharacterRules.cs` and `LifepathRules.cs` | Creating characters (attributes, race, class checks, level-1 hit points, declared currency balances, staged profession/personal skill choices, starting equipment and data-driven term careers), giving them a portrait asset, applying milestones and skill improvements, and gaining levels in one class or several, from character-creation, lifepath, advancement, race and class data; lifepath throws use the caller's Engine-backed dice and apply table choices to the existing attributes, stat bonuses, balances and equipment |
| `src/RustyTales.Core/Characters/CharacterFile.cs` | The character JSON file, including staged skill-choice progress, lifepath age, choices, rolls and results, saved condition timers (through `DurableCombatantState`) and refusing one made under a different module set |
| `src/RustyTales.Core/Characters/CharacterImport.cs`, `CharacterRoster.cs` and `CharacterStableStore.cs` | Best-effort fail-open ruleset-bound character importer (honouring campaign `import` level policy and logging every item, spell, stat, feature and portrait adjustment), portable JSON codec for the player's persistent character stable, and `IStateStore`-backed stable persistence |
| `src/RustyTales.Core/Characters/ItemCopy.cs`, `Pack.cs` and `EquipmentSlots.cs` | Per-copy item state (`ItemCopy`, `ItemStates`, `ItemProperties`, `ItemList`): one value per state key the item carries, the built-in `identified`, `cursed` and `charges` and the `item_state` keys its `state` lists, with start values worked out when the rule set is built (`Definition.ItemStateStart`); `decay_chance`/`decay_to` and `combat_use`, grid packs holding `ItemCopy` cells, and a character's equipment laid on the ruleset's `slot` definitions (each item in the first slot that takes its kind with room, in equipment order) |
| `src/RustyTales.Core/Campaigns/PackRules.cs` and `src/RustyTales.Core/Domains/Items/Equipment.cs` | The campaign's `inventory` rules (one shared pack or one each, spaces, columns, plus `A1`/`C5` column-row grid coordinate parsing/formatting; where found items go; settling packs when a party forms, a member joins or a save loads) and the `equip`, `unequip`, `move <from> <to>`, `discard <place>` and `identify <member> [place]` commands over pack cells, grid coordinates, slots and member aliases (`1`, `party1`, `p1`, character name), enforcing curse locks, swaps and space checks |
| `src/RustyTales.Core/Characters/CharacterFigure.cs` | Dressing character figures: the sheet a character is drawn with (its `look`, else its class figure), the wardrobe choices its look and equipped items' figure `wears` put on, and the puppet param values those choices set through the sheet's `wardrobe` |
| `src/RustyTales.Core/Characters/CharacterSheet.cs` | A character's computed stats |
| `src/RustyTales.Core/Definitions/OperationTypes.cs` | The operation vocabulary and its fields (the `schema operations` source) |
| `src/RustyTales.Kernel/Grids/` and `src/RustyTales.Core/Grids/` | Canonical read-only spatial grid topology (`IGridTopology`, `GridCell`, `CellTraits`) and shared pure-.NET pathfinding/LOS/flood-fill (`GridSearch`) in the Kernel, and in Core the Ultima IV-style area-to-combat battlefield projection (`AreaCombatProjector`) shared across edge-wall `AreaMap`s, 2D `ResolvedTilemap`s, and tactical `CombatField`s |
| `src/RustyTales.Core/Combat/CombatField.cs` | A combat definition's field with an encounter's tilemap, projected area layout, and explicit terrain: grid or shared-zone cells, distance, neighbours, what can be entered and at what cost, line of sight, and where each side starts |
| `src/RustyTales.Core/Combat/CombatRunner.cs` and its partials | The live combat owner and shared resolver: surprise and forced surprise, placement, rolled or elective initiative, turns, budgets, legal choices, commands, multi-target `portions` and single-target `swings`, weighted `hit_locations` with post-hit penetration checks and `location_outcomes` branches, flee rules, checks and operations, condition durations and defeat; automatic runs drive this same owner. `.Time.cs` shares a round's time out among its turns and plays it on the fight's `IFightWorld` (`FightWorld.cs`). `.Actions.cs` resolves an action stage by stage and lands all combat damage and reactions, `.Movement.cs` takes a move's steps, `.Boundaries.cs` runs what happens as a round or turn starts or a turn ends, and `.Interrupts.cs` offers, saves and answers the choices made outside a turn |
| `src/RustyTales.Core/Combat/Combatant.cs` and `CombatItem.cs` | A fighter: what only the fight knows about it (side, place, budget, choices, shape) over its character, who is as real for an enemy or a summons as for the party. `CombatItem` is a handle on an item where its owner wears or carries it |
| `src/RustyTales.Core/Combat/LiveCombat.cs` and `CombatScript.cs` | Combat command, observation, pending-decision and continuation data, including stable combatant references, plus the shared text combat command parser used by both `tales play` and the running Game console |
| `src/RustyTales.Core/Definitions/CombatBehavior.cs` | Checked reusable behavior profiles: finite action-use sequences, guards, scores, targets and destination preferences |
| `src/RustyTales.Core/Combat/DefeatedRule.cs` | Whether a creature is out of the fight: the combat's `defeated` rule, else the first track at 0, or it is dead. Read live by tactical and turn-based fights. Also marks the dead by the combat's `dead` rule; the mark is saved in `DurableCombatantState` |
| `src/RustyTales.Core/Campaigns/CampaignRunner.Falls.cs` | Raising `character.down` and `character.died` once for each fall: after operations, map hits, stimuli and rests here, and from `CombatRunner.RaiseFalls` between a turn-based fight's turns |
| `src/RustyTales.Core/Combat/CombatBehaviorController.cs` | Module-authored policy selection over the combat owner's legal choices; when a plan needs to move first, the runner says which endpoints make the intended action legal |
| `src/RustyTales.Core/Combat/CombatGeometry.cs` | The `combat.*` distances, nearest-enemy, allies-near and sight values that both the resolver and authored tactics evaluate |
| `src/RustyTales.Core/Characters/CharacterMaker.cs` | Makes a new character from a definition: rolls its track maxima, starts its tracks and gives it its casts a day |
| `src/RustyTales.Core/Combat/DurableCombatantState.cs` | What a creature carries between fights and through saves (tracks, conditions with values and timers, casts left, defeat) and its one codec; the tactics domain acts on it directly |
| `src/RustyTales.Core/Combat/CombatFact.cs` | What happened in a fight, in order: the transcript |
| `src/RustyTales.Core/Combat/Encounters.cs` | Rolling an encounter's members into combatants and keeping combatant names distinct across sides |
| `src/RustyTales.Kernel/Generation/` and `src/RustyTales.Core/Generation/` | Procedural generation, with the canvas, random scopes, expression scope, noises and fixed-point arithmetic (`GenCanvas`, `GenRandom`, `GenScope`, `Noises`, `Fixed`) in the Kernel and the rest in Core: `GeneratorRunner` runs a `generator` definition's layers over a `GenCanvas` (terrain, regions, Q16.16 channels, edge marks, features; an `IGridTopology`) attempt by attempt until its `require` checks pass, drawing every value from `GenRandom` scopes `tales.gen.<generator>.<instance>.<attempt>.<layer id>` over `ITalesRandom`; `GenSteps` (one method per step; `GenSteps.Wfc.cs` holds wave function collapse, whose layer fails its attempt when every try contradicts itself) and `Noises` (one class per noise kind) implement the shapes in `Definitions/GenerationTypes.cs`, `Fixed` is the fixed-point arithmetic, `GenScope` answers the `gen` and `cell` expression roots (`GenNames` checks them at load), and `GenEmitter` turns a canvas into an ordinary first_person or overhead `area`; `GenOnto` reads a hand-made area into a canvas with its cells locked and writes the result back over it; `GeneratedAreas` makes a campaign's runtime instance (`<emit id>_<instance>`) from the campaign seed, and `LoadExpansion` turns areas with `generate` into definitions while a module set loads (a first build without them runs the generators; the full build checks the result) |
| `src/RustyTales.Core/Domains/Generation/AreaGeneration.cs` | Generator teleports in play (`runner.AreaGeneration`): the instance key and params evaluated once, the area made from the campaign seed or reused, added to `CampaignState.Generated`, and the runner's rules (`CampaignRunner.Rules`, the module set's plus generated areas via `RuleSet.With`) rebuilt. Seeded `pick` starting values for campaign variables, keyed by the variable, are `VariablesDomain.Picked`. The `generated` section keeps (generator, instance, params), and a save makes those areas again before any section reads |
| `src/RustyTales.Core/Rules/RuleSetBuilder.Generation.cs` | Load-time checks for `generator` and `fragment` definitions: module kind, terrains and glyphs, layer IDs and step fields, noise parameters, fragment rows and legends against the stamping generator, and emit fields against the tileset |
| `src/RustyTales.Kernel/Modules/OverlayModuleSource.cs` | A module source with files added in memory, so `ModuleLoader.LoadWith` checks generated content through the ordinary loader before anything is written |
| `src/RustyTales.Cli/GenCommand.cs` | `tales gen run|bake|sample|set`: running a generator with its trace, baking its area into a module with a recipe in `source/gen/`, surveying a seed range with `--check`, `--onto` a hand-made area file, trying changes in memory with `--set`, and writing them with `set` (`Edit` loads the module with the changed file, `Written` writes it and lists the bakes to redo; the Workbench's Procgen save calls both) |
| `src/RustyTales.Core/Campaigns/AreaMap.cs` and `Tilemap.cs` | Area grids with edge walls, doors, secret doors, directional one-way edges (`^^`/`vv`/`>`/`<`) and optional toroidal `wrap`, reusable `tileset` definitions, pure-.NET deterministic `AutoTiler` (`4bit`, `wall_top`, `blob47`, coordinate-seeded `variants`), multi-layer `ResolvedTilemap`, and tile-first `AreaMap.FromPassability` synthesis |
| `src/RustyTales.Core/Campaigns/CampaignState.cs` | The campaign, its seed, the registered domains' state (`DomainState`), the viewed character, the command count and whether it ended; position, time, variables, features, the event chain, choices, ask, party, pack and loot forward to their domains' sections; characters own declared currency balances, equipment, conditions (each an `ActiveCondition` with one `ConditionExpiry`) and perception results |
| `src/RustyTales.Core/Campaigns/CampaignRunner.cs` and its partials | The play command surface: `Execute` tries the registered domains' commands, then its own few verbs (`talk`, `journal`, `codex`, `act`, `leave`, `tick`, `status`); the partials hold the event chain's entry, the built-in event kinds, the clock, the HUD, field utilities, operations and what the tactics domain asks. Everything else is a domain's class over the runner (movement, look and inspect are `GridWorldDomain`'s `GridExploration`, the verb-noun parser `InteractionDomain`'s `AreaObjects`, fights `CombatDomain`'s `Fights`, shops `ShopDomain`'s `Shop`; see [Domains](#domains)); `CurrencyLedger` owns pooled payments and splits |
| `src/RustyTales.Core/Domains/Items/Upkeep.cs` | Each step's upkeep (`runner.Upkeep`): conditions' and worn items' `each_step` operations, step- and day-timed condition expiry, and anti-magic dispelling conditions; `ItemUse` holds the `use <member> <item-id>` command |
| `src/RustyTales.Core/Domains/Spells/Spells.cs` | `SpellsDomain`'s `cast <member> <spell-id> [target]` command and the `FieldSpellsOf` projection helper, spending existing spell tracks and prepared copies to run out-of-combat `spell.field` operations, `locate` readouts, and `return_to_start` recalls |
| `src/RustyTales.Core/Domains/Spells/SpellRewards.cs` | `SpellsDomain`'s data-driven `spell_reward` event: filters known spells from ruleset castability, chooses the highest eligible active-class level, draws once among that level and adds the selected definition to the character's known spells |
| `src/RustyTales.Core/Domains/Town/Shop.cs` | Shop offers, scalar finite stock in existing campaign/area variables, optional buying fraction/cash/value policy and the buy/sell mutations |
| `src/RustyTales.Core/Domains/Items/Items.cs` | What the party carries: give and take events (`PackDomain`'s kinds) and every carried copy with how to take or replace it, which shops, `take` and `carried()` read |
| `src/RustyTales.Core/Campaigns/PendingCombatState.cs` | The suspended combat event, each participant's character ID, initial presentation metadata and the combat owner's primitive continuation |
| `src/RustyTales.Core/Campaigns/SaveFile.cs` | Saves (format 2): the module set, seed, command count and `ended`, with every registered domain's state section under `sections` (the clock's among them); a changed module set gets a warning (`save.modules`), and a missing module, or a section missing, unknown or at another version, is refused |
| `src/RustyTales.Kernel/Clock/KernelClock.cs` | The fixed-step game clock (`KernelClock`: step length, steps run, remainder; runs whole steps and drops time while blocked) and `HostSteps`, which turns a host's fixed steps into whole milliseconds carrying the rest as nanoseconds |
| `src/RustyTales.Core/Campaigns/CampaignRunner.Clock.cs` | The campaign side of the clock: an area's clock mode (`AreaClock`: turn, real time or stepped), `Advance`, the clock's own commands (`wait`, `pause`, `resume`, `hold`, `release`; `tick` is refused where the clock runs), each step's keyed dice and clock phases, and a stepped area's run after each party command until the party's actors are free (`RunUntilPartyFree`, over `TacticsDomain.PartyBusyUntil`). A real-time or stepped area's creatures are its tactics bodies, which act in those phases |
| `src/RustyTales.Core/Campaigns/CampaignRunner.Tactics.cs` | What the tactics domain asks of the campaign: whether an edge lets a body start a step, the party's own step when a party body's move commits, its turn, and a timed action's expressions and operations for the member who acts |
| `src/RustyTales.Sdk/` | The domain contracts (`ITalesDomain`, `DomainRegistration`, definitions, state sections, commands and gates, projection slices, sights (what `look` and `inspect` show), fixed clock steps and scheduled clock work, script surface, generator steps, the spatial world) and `DomainRegistry`; see [Domains](#domains) |
| `src/RustyTales.Sdk/Scripts/` | The script tier over the registered surface: `ScriptSet` (loads each module's compiled `scripts/out/*.js`, runs a hook, event, timer, command, verb extension, exported query or exported action call in a fresh engine, chains multi-module hooks and opt-in two-phase `extendCommand()` verb extensions dependent-first along `requires` with side-effect-free pass semantics, provides direct-requires `def()`/`defs()` effective reads and CQRS cross-module `query()`/`action()`/`emitEvent()` dispatch, and applies effects after the handler returns), `ScriptsSection` (the `scripts` save section: each module's declared structured state fields with schema-evolution reset-to-default warnings and pending timers, plus `@behaviors`, each attached behavior instance's state and instance-scoped timers keyed by owner key and qualified behavior ID), `Behaviors.cs` (reusable data-attached behaviors: `BehaviorAttachments.Read` checking `{ id, config }` lists against `scripts.behaviors` declarations down to `config.<field>`, the `BehaviorOwner` contract a domain registers for an owner kind, and the `behavior_state`/`behavior_timer`/`behavior_owner` facts), `ScriptFacts` (`script_said`, `script_failed`, `script_state`, `script_operation`, `script_action`, `script_refused`) and `ScriptDeclarations` (the generated `tales.d.ts` including typed `Definitions`, `DataDefinitions`, cross-module exports, `ExtensibleCommandVerb`, the ES2022 deterministic standard library, and the pinned TypeScript version) |
| `src/RustyTales.Kernel/Scripts/ScriptProgram.cs`, `ScriptTexts.cs` and `ScriptSchema.cs` | The Jint engine: preparing a module's JavaScript, the per-call engine without `Date`, `Math.random` or string compilation and with its statement and recursion budget, values across the boundary (`ScriptValues`), the text a script's syntax tree holds, whole or put together from parts (`ScriptTexts`), and the compact `ScriptSchema` type system shared by `scripts.state`, `"type": "data"` definitions, and `scripts.exports` |
| `src/RustyTales.Core/Domains/ScriptsDomain.cs` | Registers the `scripts` save section, the script facts (`script_view`, `script_action`, `script_timer_cancelled`, etc.), scheduled timer work in the Events phase, the `scripts` projection slice (each module's script state), and the `views` projection slice (evaluating pure read-only, dice-free TS `project()` views for `"source": "view:<name>"` panels, with input-key caching: own state, declared reads and the own state of each module whose exported `query()` a view calls, and fresh evaluation whenever a view or a query it calls uses `read()`, `slice()` or a domain query); script commands run from `DomainRegistry.TryRun` after domain commands (`ScriptSet.TryRunCommand`, with `{ costs_time: false }` for zero-turn, zero-dice UI/panel toggles), and `view <name>` (or `view view:<name>` when an area object shares the noun) inspects raw projected JSON headlessly with zero game time and zero dice |
| `src/RustyTales.Sdk/Panels.cs` and `src/RustyTales.Core/Domains/PanelsDomain.cs` | The module UI panel contract: the `panel` definition type (modal `"overlay"` or non-blocking `"hud"` placement beside play) and its controls (`tales schema panel-controls`), and `PanelsDomain`, which registers it, checks each panel's source and command verbs once a module set's scripts load (against domain commands, script commands and `CampaignRunner.HostVerbs`), and projects the loaded panels as the `panels` slice |
| `src/RustyTales.Sdk/RpgHooks.cs` and `src/RustyTales.Core/Domains/RpgScriptsDomain.cs` | The RPG's hook and event points, which `RpgScriptsDomain` declares (`tales schema scripts` lists every one with its query, answer and events). Among them: the `campaign.event` event point `CampaignRunner` raises as an authored event begins, the `party.defeat` hook point (`PartyStatus.TryRespawn`, returning `"area/entry"`, or an object that says what waking there costs, before wipe/game-over runs), the `party.defeated` event point `PartyStatus.Defeat` and `Fights` raise, and the read-only hook points `combat.guard` and `combat.rank` that `CombatBehaviorController` asks per behavior rule (answers on the trace's `Script`); the `operations` definition type; and the script operations `set_variable`, `run_operations`, `run_event` and `start_action`, which call the `DomainContext` seam |
| `src/RustyTales.Core/Domains/PresentationCues.cs` | The named presentation cue script operations beside `play_sound`, `spawn_fx`, `set_light` and `tween_object`: `strike` (one blow that sounds, also in events; `SurfaceSounds.cs`), `set_atmosphere` (an area's saved fog, bloom, wind, precipitation and sky override, layered by `AreaAtmosphereResolver` and `Lighting.EvaluateSky`, which the Game eases over its `transition`), `set_decal` (saved stamps of an fx definition's decals, drawn by `EnvironmentalFx`, each with its own image), `camera_cue` (a `camera_cue` fact the Game plays as a shake) and `change_cells` (a trigger's `set_walls`/`set_tiles`/`open_cells` changes from a script). Each checks its fields against the op's declared shape and its references against what's loaded; registered by `RpgScriptsDomain` |
| `src/RustyTales.Cli/Scripts/ScriptCompiler.cs` | The tool-boundary compile: writes `scripts/out/` (declarations, library, tsconfig), runs the pinned `tsc` through `npx`, maps its errors to module diagnostics and caches on a hash of its inputs; `ModuleSets.LoadCompiled` runs it for `module validate` and `module pack`, `CompileWorkspaceScripts` for `workspace build`/`export`/`install` |
| `src/RustyTales.Core/Domains/` | The built-in domains and their list (`TalesDomains`): `GenerationDomain` (the ten generator steps and the `generated` section), `GridWorldDomain` (`GridWorld`, the default spatial world, grid exploration and the `position` section), `VariablesDomain` (the `variables` section), `ClockDomain` (the `clock` section), `EventsDomain` and `ChoicesDomain` (`Events/`: the chain's `events` section, menus, pay and choose), `InteractionDomain` (`Interaction/`: area objects, the parser and ask), `ScenesDomain` (`Scenes/`: check and effect), `PartyDomain` (`Party/`: the `party` section), `SpellsDomain` (`Spells/`), `CombatDomain` (`Combat/`: turn fights), `VaultDomain`, `ActorsDomain` (`Actors/`: area actors and the `actors` section), `FeaturesDomain` (`Features/`: the grid's world features), `ShopDomain`, `TempleDomain`, `TrainingDomain`, `TavernDomain` and `TravelServiceDomain` (`Town/`: the town services), `CraftingDomain` (`Crafting/`: recipes), `RestDomain` (`Rest/`: rest events and resting policies), `SkillsDomain` (`Skills/`: ranked skills, mastery tiers, skill teachers and branching class promotions), `PackDomain`, `EquipmentDomain` and `LootDomain` (`Items/`: the shared pack, moving items, loot tables), `VoxelDomain` (voxel areas), `FlowsDomain` (`Flows/`: smoke, heat and water in them), `TerrainDomain` (terrain areas), `MeshKitDomain` (modular mesh-kit areas), `ContinuousWorldDomain` (continuous 3D areas over `ISpatialWorld`), `PlaceMeshDomain` (3D `place_mesh` worlds, sliding doors, switches, point lights and trigger volumes), `WorldInteractionDomain` (3D world-space reticle targeting, fixtures, doors, locked/trapped chests, perception secrets, characters and the `world_interaction` section), `AutomapDomain` (continuous/3D explored-cell bitset automap, landmarks, live detection markers and the `automap` section), `TacticsDomain` (`Tactics/`: tactics on the grid or in continuous 3D worlds, real-time, stepped, or live-toggled turn-based), `WorldCameraDomain` (`Camera/`: world-renderer-agnostic camera presets, orthographic isometric/dimetric/overhead overrides, deterministic `camera` commands, `world_camera` save section and slice), `ScriptsDomain` (the script tier), `SimulationsDomain` (groups of the distant world and the `simulations` section), `PanelsDomain` (module UI panels), `ModifiersDomain` (`Modifiers/`: keyed runtime modifiers, `set_modifier`/`clear_modifier` by source tag, the `modifiers` section for price, xp and loot, and per-character stat and check modifiers) and `RpgScriptsDomain` (the RPG's hook and event points, with `RpgScriptReads` and `WorldScriptQueries`, the read-only `world.cell`/`path`/`raycast`/`in_sight`/`nearby` queries over `AreaGrid`, `GridSearch`, the spatial world, `BoardObjects`, the actors and `TacticalWorld`); `CampaignContext`, the context the campaign runner gives domains |
| `src/RustyTales.Kernel/Persistence/StateStore.cs` and `src/RustyTales.Core/Campaigns/SaveSlots.cs` | Host-agnostic `IStateStore` seam (with atomic `FileStateStore`) and named save slots shared by the Game (`EngineStateStore`), `tales play --store`, and standalone callers |
| `src/RustyTales.Core/Authoring/` | Editable workspace authoring over the Kernel's `tales.json` manifest, scaffolding (`WorkspaceScaffold` with `--kit` genre starter kits in `GenreKits` and procedural 8-bit RGBA starter art in `StarterPng`), inspection, validated runtime staging, shared module style profiles (`StyleProfile.cs` reading/checking `source/style.json` with asset sampling drift advisories), editable FX source workspaces (`FxWorkspace.cs` managing `source/fx/<id>/` recipes, `generation.json` drafts, `review-flags.json` human-to-agent flags, and deterministic zero-GPU `tales-export.json` exports/rebuilds), diagnostic navigation/map/event/asset/skin/style graph analysis (`ModuleGraph.cs`, with the events and areas scripts name, or pick as they run, from `ScriptNames.cs`), atomic workspace-sidecar review pins with provenance & stale-approval detection (`ReviewStore.cs`), layout-keeping generator edits by JSON path (`GeneratorEditor.cs`, for `tales gen set` and the Workbench Procgen tab), the Stage 1 Dungeon Craft (UAF) flat-text module importer (`Authoring/Uaf/`: `UafTextParser`, `UafImageConverter`, `UafDatabaseConverter`, `UafImporter`), and the Stage 2 binary FRUA (`.DSN`) module importer (`Authoring/Frua/`: `FruaGeoParser`, `FruaDatabaseParser`, `FruaEventParser`, `FruaBinaryContainers`, `FruaImporter`); shares its module search paths with module loading |
| `src/RustyTales.Cli/ImportCommand.cs` | `tales import uaf|frua` CLI command arguments and text/`--json` reporting over Core's `UafImporter` and `FruaImporter` |
| `src/RustyTales.Cli/WorkspaceCommand.cs` | Workspace command arguments and output over the Core workspace owner |
| `src/RustyTales.Cli/WebExport.cs` | `tales workspace export --web <dir>`: copies a prebuilt Tales browser page (the release's `web/`, or `--page`; refused when built with live debug or on another Engine pin), puts the exported containers and the required ones the page doesn't carry file for file (`ModuleSets.WebDependencies`, which compares each dependency's SHA-256 digests with the page's `product.rpak` copy of that version) in its `modules/`, lists them in `product-bootstrap.json`'s `containers` (the Engine installs site-listed containers before the product starts) and writes `modules/workspace.json` naming the campaign to open and the dependencies, which the page adds beside its own versions (`WorkspaceModules.OpenInstalledByPage`); a site inside the workspace's staging or exports folder is refused before the build; `tales-web-export.json` lists what it wrote, so the next export into the folder replaces only that |
| `src/RustyTales.Cli/ContentPacker.cs` | Shared invocation of the pinned Engine packer for module pack and workspace export and install; Engine owns the container format and identity |
| `src/RustyTales.Cli/TalesRelease.cs` | The prebuilt release a `tales` runs from, when it runs from one (`<release>/tools/RustyTales.Cli/` beside `product.rpak`): its native TypeScript compiler (`typescript/`), which `ScriptCompiler` runs in place of `npx`, its pinned `bin/rusty` packer, its product host, its player launcher, which `tales workspace launch` starts with `TALES_WORKSPACES`, and its browser page (`web/`), which `tales workspace export --web` copies |
| `scripts/release/`, `scripts/install-tales.sh`, `scripts/install-tales.ps1`, `.github/workflows/release.yml` | Tales releases. `package.sh` stages one platform's release: `rusty build --release` (the Game's launcher `rusty-tales`, with the CLI as a `RustyEngineProductTool`), the pair's `rusty`, TypeScript's native compiler checked against its npm integrity, the browser page (`rusty build --web` without live debug, in `web/`; the workflow installs the wasm-tools workload for it), and a top-level `tales`. The workflow builds linux-x64 and win-x64 archives (osx-arm64 is off until it is needed; the workflow says how to turn it on), and publishes them on a `tales-v*` tag. `tales.sh` and `tales.ps1`, which the install scripts put on PATH as `tales`, run the release that the workspace's `tales.json` pins (`"tales": { "version" }`, `Workspace.TalesRelease`; the workspace of the command's target: its `--campaign` or `--module` (the last value, as the commands read it), the path a `workspace` or `module` command names, `module new`'s `--dir`, else the current directory; never a `--modules` directory), fetched into the Tales cache. The launchers don't parse arguments: they run the default release, whose CLI decides the workspace (`src/RustyTales.Cli/ReleasePin.cs`, parsing with each command's own `CommandOptions`) and, when it pins another release, writes that version to the launcher's `TALES_HANDOFF` file and exits, so the launcher runs the pinned release; run directly, a release refuses the command. Releases draw in their own window (`package.sh` sets `RustyEngineProductRenderOutput=window`; `rusty dev` keeps the SDK's streaming default). `global.json` pins the .NET 10 SDK, because a release ships the runtime of the SDK that built it and the player and CLI target net10.0. `smoke.sh` checks an archive as an author meets it: installed with the public installer from a local mirror, then offline with stubs refusing Node.js, npx, .NET, rusty and other tsc, through a TypeScript type error and fix, build, play, export, a browser export (files and bootstrap list only), a campaign on the packed `.ts`-stripped ruleset, and the player opening its own window (on Windows a window the release owns; on macOS the player up with no host error; a screenshot either way; with no display on Linux, only that it asks for one, and on Windows where neither Vulkan nor DX12 makes a device, only that it asks for one (a runner with no GPU draws with DX12 on WARP and shows its window); the release's `product.json` must name window output) |
| `src/RustyTales.Cli/AuthoringKit/` | Embedded, copyable revision-1.0 authoring kit with index, brief/canon/chapter/encounter/art/image-judge/handoff/workflow/revision prompts and the complete Lantern worked example, discovered through the installed authoring commands |
| `src/RustyTales.Core/Definitions/EventTypes.cs` | The event kind vocabulary and its fields (the `schema events` source), including finite shop stock and optional buying policy, plus combat placement, surprise and flee branches |
| `src/RustyTales.Core/Modules/ModuleLoader.cs` | Entry point: load a module and everything it requires into a `ModuleSet` |
| `src/RustyTales.Core/Modules/ModuleScaffold.cs` | Writing a new module's starting manifest |
| `src/RustyTales.Cli/` | `tales` argument parsing (`TalesCli`, `SchemaCommand`, `EvalCommand`, `InspectCommand`, `GraphCommand`, `ModuleStatsCommand` for `module stats` disk/JSON/area/timing profiling, `PackAssetsCommand` for `place-mesh compile` PRMESH02 packing and `tilemap pack` RTMAP01/text packing, `ReviewCommand`, `PuppetCommand` + `PuppetBridge` (with the Kernel's `PngRgba`) for standalone `puppet-studio` audits/flags, tight-union baked sheet export and `--puppet` `.clm` shipping (recorded in `tales-export.json`), `new`/`generate`/`drafts`/`pick`/`rebuild` over puppet-studio's rounds of template drafts (reviewed and picked in the embedded Puppet Studio's Drafts view) and record-driven rebuilds, and `wardrobe new`/`outfit`/`head`/`build`/`bake` over puppet-studio wardrobes (exported with the sheet's `wardrobe` choices), `WorkbenchCommand` + `WorkbenchServer` (one server for every module in its search directories: `/api/modules` lists them, `/api/wall-sets` catalogues `wall_set` atlases + `source/wall_sets.json` metadata, `/plugin/*` serves Asset Studio Hub plugins including Playtest and the WebGL2 3D Wall-Set Corridor Preview, each module opens on first use at `/m/<id>/`, and `/` and `/api/*` stand for the default module) + `WorkbenchModule` + `WorkbenchModule.Fx.cs` + `WorkbenchModule.Procgen.cs` (one open module's set, graph, reviews, live state, FX Studio `/api/fx/*` endpoints, Procgen `/api/procgen` generator list and traced `run`/`save` over `GeneratorRunner` and `GenCommand.Edit`/`Written`, and sessions) + `PlaytestSession` + `PuppetStudioSession` serving the embedded `Workbench/` diagnostic & review SPA (with a module menu, Engine-backed FX Studio tab, and Procgen tab in `procgen.js`), `/api/reviews`, `/api/live-state`, `/api/playtest/*` browser-streamed `rusty dev --output stream --live-debug` playtest lifecycle, and `/api/puppets/*` embedded Puppet Studio lifecycle and background preview bakes (`puppet-studio build --bake` of each rig's `combat_reel` and `puppet-studio wardrobe looks` of each wardrobe's outfit-and-head looks, for those missing one when the tab opens or all on demand), `CharacterCommand`, `SimCommand`, `MapCommand`, `GenCommand`, `PlayCommand` with `LiveCombatCli` for its `combat ...` script lines, `LiveCommand` (`tales live list|observe|act|play|history|wake|watch|seat|cmd` experimental proxy-player, session-history, push-wake and external-seat bridge over `rusty-live-debug`), `PlaytestCommand` (`tales playtest stage|status|spawn|list|stop` staging a reusable `RustyTales.Game` CoreCLR product once and spawning sub-second isolated `rusty-product-host` stream + live-debug instances with per-instance `--persistence-root`, discovered automatically by `tales live`), `ReplayCommand` (`tales replay list|export` turning recorded `.runtime/sessions/*.jsonl` logs into deterministic `tales play --script` files), `NotesCommand` (`tales notes` optional per-session Markdown mini-wiki with tags and search for companion/sherpa agents), `PackCommand`, `DistributionCommand` for `module release` and `module get` over `gh` and .NET HTTP), checked arguments (`Arguments`), pure deterministic dice (`EngineDice`), module sets with `.rpak` containers (`ModuleSets`), and text/JSON output (`Output`) |
| `src/RustyTales.Presentation/EngineAdapters.cs` | The Engine adapters that fill the Kernel's host seams for the Game and the CLI (`BundleModuleSource`, `EngineContainerOpener`, `EngineStateStore`) |
| `src/RustyTales.Game/RustyTalesProduct.cs` | Lifecycle callbacks, opening the module bundles, feeding the game clock the Engine's admitted steps and holding Engine gameplay time while a real-time area is paused, configuring `SessionRecorder` log output, registering `TalesDebugModule` with the Engine debug catalog, and publishing the projection |
| `src/RustyTales.Game/TalesDebugModule.cs` | Compiled `IDebugCommandModule` dev console shortcuts (`tales.help`, `tales.state`, `tales.observe`, `tales.act`, `tales.history`, `tales.wake`, `tales.seat-*`, `tales.campaigns`, `tales.workspace`, `tales.reload`, `tales.start`, `tales.play`, `tales.goto`, `tales.tp`, `tales.event`, `tales.heal`, `tales.fx.*` live Engine FX Preview Stage controls (`tales.fx.preview` takes the module whose pictures the recipe names, so it needs no open campaign), `tales.workbench`, `tales.quit`) over `rusty-live-debug`. `tales.observe` and `tales.seat-observe` pick sections out of the projection by the names it has, and a seat's is without dev fields and the seed |
| `src/RustyTales.Game/SessionRecorder.cs` | Harness-independent per-session command recorder writing append-only JSONL logs (plus rolled starting-party snapshots and save-reload branch markers) to `.runtime/sessions/` (or `$TALES_SESSION_LOG_DIR`) for `tales.history` and deterministic `tales replay export` (#11491) |
| `src/RustyTales.Game/TurnWake.cs` | Experimental monotonic `PendingTurn` and table-chat wake tracker posting non-blocking loopback JSON wakes over Engine `IHttpService.Send` (`HttpSendMethod.Post`, #11365 / #11369) |
| `src/RustyTales.Game/PlayerChoices.cs` and `PlayerControlKeys.cs` | The Game's part of the Engine's options menu: its own options and those modules declare, made again when what is open changes and taken into the session as the player changes them; and the keys of play for the way of playing now, with the campaign's `controls` customization ([the options menu](ui.md#the-options-menu)) |
| `src/RustyTales.Game/SaveIndexStore.cs` | The list of saves the title offers, kept between runs in its own persistence scope |
| `src/RustyTales.Game/GameCommands.cs`, `GameAction.cs` and `ConsoleCommands.cs` | The input boundary: key intents (which the Game yields to the page by one shared rule once their control or default key is rebound), checked `tales.command.v1` payloads, `GameAction.All` (the one list of actions: whether each is this player's own or the table's, whether it is recorded, and why a seat may not send it; a name not listed is refused everywhere), and unified in-game `>_` console command translation (exploration, combat, inventory, spells, save/load, hosted controls and `help`) to session commands (including optional Workbench debug bridge actions `workbench-url`, `debug-goto`, and `debug-event`) |
| `src/RustyTales.Game/WorkspaceModules.cs` | Development play from source: the workspaces `TALES_WORKSPACES` names, repacked into each one's `.tales/game/` by `WorkspacePacking` on each title listing and opened in place of installed copies, over the `.rpak` containers directly in the workspace's `tales.json` module folders (packed modules it requires, which replace only an installed copy of the same version); in a browser page, the containers the page installed (`OpenInstalledByPage`) and the notes packed with them |
| `src/RustyTales.Core/Authoring/WorkspacePacking.cs` | The incremental repack the Game and `tales workspace pack` share: compares per-module stamps (kept files' paths, sizes and modified times, `.rusty-exclude`, the packing build) against `workspace.stamp`, skips re-validating and re-staging modules whose own and transitive in-workspace dependency stamps are unchanged, isolates per-module failures (keeping last-good containers) and packs only changed valid modules through the caller's packer; `CarryRequired` copies the containers in the workspace's `tales.json` module folders (its packed requires, such as `deps/`) beside them for a browser page; `PageWorkspace` writes and reads the `workspace.json` list a browser page installs from (the workspace's modules and those `dependencies`), and the campaign an exported page opens (`start`) |
| `src/ui/pageWorkspace.js` | `talesWorkspace.reload(base)` in a playtest page: fetches the packed `workspace.json`, installs its containers with the Engine's `rustyContent.install` and runs `tales.reload` |
| `src/RustyTales.Game/HostedGame.cs` | Playing together over Engine `Session` (application tag `rusty-tales/1`): host and join by invitation with the player's name as the Engine identity; the host seats members, sends each joiner a view (`SendView`), applies guest actions through `GameCommands.RunFor` with the Engine's `Seen`, answers refusals as notices and broadcasts a view whenever the game changed; a guest shows views, sends its outbox, installs a campaign it lacks from the view's `sources`, and returns to the title screen with the reason when the host leaves |
| `src/RustyTales.Game/SeatSlots.cs` | Who sat where in a hosted game, beside its save slot (scope `tales-seats`): saving while hosting writes the table, loading keeps it as `GameSession.SavedSeats`, and hosting again (`NewTable`) restores the seats without members, covering absent players' characters with automatic control until they rejoin by key |
| `src/RustyTales.Game/PartyTable.cs` | Who plays what at a hosted or local-companion table: seats by Engine member (or external-agent seat `agent:<name>`, member IDs `>= 1001`) and key (a rejoin keeps its seat), the passable leader that falls back to the host, which party members each seat owns, and the checks behind the one refusal every player action passes (`GameAction.Refusal`, from `GameCommands.RunFor`) before the ordinary commands run it, including refusing a menu or combat answer made against a superseded view. At an event menu a seat's `choose N` is its vote: the choice runs as one ordinary `choose N` once every voter who is here has voted or the leader calls it (`decide`), most votes winning and the leader's vote breaking a tie. `GameSession.SeatLeft` and `SeatJoined` put an absent player's or detached external agent's characters on Core's automatic control (mid-fight too) and hand them back on rejoin |
| `src/RustyTales.Game/GameView.cs` | What a multiplayer host sends guests: screen and log, the campaign and party at its title and party screens (module identity and character files), and play state in the save format, plus a just-finished fight as a save that still holds it. `GameSession.ShowView` shows one on a guest (the host's whole module set at the same versions and content, checked with `ModuleLoader.Differences`, in a campaign that never runs a command), and a guest's commands go to its `Outbox` |
| `src/RustyTales.Game/ModuleInstaller.cs` | The title screen's module work over Engine `Http`: previewing what a source publishes, installing with Core's `ModuleFetcher` steps across updates (one transfer at a time, with retries and cancel), checking recorded sources for updates, and removing a version through an Engine `HttpLibrary` |
| `src/RustyTales.Game/ModuleLibrary.cs` | The product's module bundles: listing campaigns with the extensions each may add, the skins of assets modules, and loading a module set from them |
| `src/RustyTales.Game/GameSession.cs` | What the player is doing: screen, open module set, party being made, the running campaign, its log |
| `src/RustyTales.Game/UiImages.cs` and `UiFonts.cs` | Module images (portraits, icons, skin frames/reticles) and custom module fonts (`media: "font"`, `.ttf`/`.otf`/`.woff`/`.woff2`) granted to the DOM panels as Engine UI images (`OpenImage`) and Engine UI fonts (`OpenFont` / `UiFontRequest`), one handle per asset content, carried as URLs in `SessionProjection` for `<img>` and `@font-face` rules |
| `src/RustyTales.Game/SessionProjection.cs` | The `rusty.tales.session` debug projection, including live Character Forge rolled `draftScores`, usable/count-grouped inventory, finite shop `remaining` and buying limits, member `derived` values filtered by `show_on_sheet`, dynamic `PortraitResolver`-resolved `portraitPicture` and `portraitState` (health, condition, speaking, and wardrobe-synced portrait variants), active `vignette` metadata, tactical combat field/camera/world-position metadata, free movement paths, unavailable action reasons, chronological combat feedback `events`, and live `workbench` bridge metadata (configured URL, current area/cell/facing, active event and combat actor), plus encoding directly into an Engine `UiValue` (`BuildUiValue` reads cached `SessionProjectionCache` slices without deep-cloning unchanged trees). Domain slices sit under `slices`; `busy` says something waits for an answer before the party can explore on, and `openPlace` names the open place's command gate |
| `src/RustyTales.Game/Presentation/AreaMesh.cs` and `src/RustyTales.Presentation/BoxMesh.cs` | First-person geometry from an area map: thickened wall and door slabs with corner posts and end-caps per cell edge, floors and ceilings, UVs from the wall set's frames; the unit box mesh floor items, pressure plates and the FX preview stage draw |
| `src/RustyTales.Presentation/Scene/WorldCamera.cs` | World-renderer-agnostic orthographic camera framing (`BuildOrthographicFrame` for 2:1 dimetric, true isometric, overhead, pan/zoom/bounds clamping) and projection-aware ground picking & cell quad projection built directly over Engine `CameraQueries.Project` and `CameraQueries.Ray` |
| `src/RustyTales.Game/Presentation/SceneView.cs`, `EnvironmentalFx.cs`, `FxRecipe.cs`, `FxBuilder.cs`, `FxInstance.cs`, `FxPreviewStage.cs`, `PrefabRenderer.cs`, `SocketAttachments.cs` and `src/RustyTales.Presentation/IModuleReader.cs` | The Engine scene in the view window: the first-person/overhead area (mesh, wall-set/tilemap texture, camera at the party, backdrop sprite), environmental FX (`area.atmosphere` fog/bloom/wind/precipitation, looping particle emitters, emissive/wind-swaying FX sprites, flickering point lights, projected decals recorded by `DecalImage`), the one parser and builder for `fx` definitions (`FxRecipe` reads a definition with the schema's defaults, `FxBuilder` makes its Engine emitters, sprites, lights and decals, and an `FxInstance` moves, flickers and retires them; areas, prefabs, combat, attachments and the preview keep only their own anchoring and lifetime), the Engine-backed `FxPreviewStage` (isolated 3D studio stage with configurable `dungeon_cell`/`first_person`/`side_view`/`tactical` framing, real Engine particle emitters/lights/bloom, slow-mo/pause/step/burst replay for Workbench FX Studio), composite stateful world prop prefabs (`PrefabRenderer` realizing multi-state `prefab` sprites/GLBs, per-state FX, flickering lights, and live variable-driven state swaps alongside `GameAudio` prefab spatial audio), decoupled equipment socket attachments (`attachment` sprites, static `.glb`/`.vdtm` meshes, native VDTM `MeshJointAttachment`s, 2D sprite socket anchors, and enchantment `fx` overlays in `Paperdoll`, `CombatScene`, and overhead party tokens), or the combat scene, and admitting module art once per asset content; renderers read module files after loading through `IModuleReader`, which `ModuleLibrary` implements |
| `src/RustyTales.Game/Presentation/Scene/TacticalFigures.cs` | A tactical area's bodies as figures, real-time or stepped: timed moves and shots in flight as World-clock Engine tweens from the drawn pose, the party body's move for the camera, action-phase clips and `fx_cue` phase and hit beats, stopped when an action is cut short (see [real-time tactics](#real-time-tactics)) |
| `src/RustyTales.Game/Presentation/Scene/FormationViewFigures.cs` | First-person party front-rank formation figures (`formation.first_person`): draws living/strikeable party members standing in positions ahead of `view_from` with socket attachments and action clips, anchored to the interpolated camera pose |
| `src/RustyTales.Game/Presentation/CombatScene.cs` and `CombatChoreography.cs` | The combat screen's scene supporting three authored framing modes over `CombatObservation`: `tactical` (orthographic 60°-down floor grid with terrain and cell positions), `first_person` (Wizardry/DQ eye-level enemy lineup over a stage backdrop) and `side_view` (JRPG formation stage with foes on the left and party on the right over a backdrop), plus `CombatChoreography` (presentation-only `fx_cue` beat queue stepping `CombatFact`s through `cast` → `travel` projectile/arc/beam → `impact` burst/slash/decal/shake/hit-stop, plus persistent condition auras) and shared `FieldSizeFor` / `WorldSpotsFor` helpers projected into the DOM overlay |
| `src/RustyTales.Game/Presentation/GameAudio.cs` | Session audio through Engine audio: four independent buses (`Music`, `Sfx`, `Ambient`, `Ui`), one-shot event/combat/exploration/UI cues (audio assets and randomized `sound_bank`s with bounded pitch/gain variation isolated from Core RNG), looping Music voice, area ambient beds (`area.atmosphere.ambient`), and looping spatial 3D emitters (`area.cells[].sounds[]`, `area.cells[].prop.sound`, and what `area.flows` sounds like) via `AudioEmitterKind.World3d` |
| `src/RustyTales.Game/Presentation/GameVideo.cs` | Cutscene video playback through Engine `IVideoService.PlayFromContent` (`.webm`): plays event videos, handles skip (`Esc`/`Space`/`Enter`, `skip-video` action, `skip` console verb), drains completion/skip/failure realization facts, and falls back to the asset's optional `fallback` still where video cannot play or once playback ends |
| `src/RustyTales.Presentation/PictureArt.cs` and `src/RustyTales.Game/Presentation/VignettePlayer.cs` | Any picture-slot asset over the view window: `PictureArt` renders still images and animated sheets as a viewport-fitted atlas sprite; `VignettePlayer` renders layered declarative `vignette` motion plates (1–8 parallax/pan/zoom/opacity PNG or sheet layers, additive light shafts, synchronized audio, and foreground viewport-space `fx` particle overlays) |
| `src/RustyTales.Presentation/PlaybackFrames.cs` | Advancing sprite playbacks and noticing frame changes, so the scene republishes its snapshot to show them |
| `src/RustyTales.Presentation/SpriteArt.cs` | A sheet used as a figure, as an Engine sprite atlas (frames sized in cells, pivot on its anchor), figures billboarded around the vertical axis, animation playbacks, and the mirror scale that faces a figure the other way |
| `src/RustyTales.Game/Presentation/Paperdoll.cs` | The inventory's paperdoll: a second camera anchored to the panel's `paperdoll` box, drawing the open member's dressed figure (VDTM wardrobe slots swapped in place or baked sprite sheet) on a stage below the world; `SceneView` makes it the active camera while the inventory is open |
| `src/RustyTales.Presentation/VdtmArt.cs` and `src/RustyTales.Game/Content/vdtm.wgsl` | A figure sheet's live GPU Bone-Local VDTM rig (`"vdtm"`, `.vdtm` descriptor from `tales puppet orbit vdtm-engine`): loads its GPU-skinned `.vdtm.glb` mesh, calibrated 2D color/16-bit depth atlases and optional 3D fallback volume over Engine `Animation` and product shader `vdtm.wgsl` (`MaterialShader.Skinned = true`), drives dynamic 3D facing, clip cross-fading and modular outfit/head swaps across combat (`first_person`, `side_view`, `tactical`), `overhead` party leader and `Paperdoll` |
| `src/RustyTales.Presentation/TextureSampling.cs` | Maps authored nearest/linear sampling to the pinned Engine resource request and isolates cropped atlas UVs by half a source pixel |
| `src/RustyTales.Game/RustyTales.Game.csproj` | Product entry, UI root, product shader content root (`src/RustyTales.Game/Content/`), input intents and key mappings, projection identity |
| `src/ui/main.js` | Mounts the panel frame, subscribes to the session projection, claims `tales.command` intents and keeps which overlay the player opened; panels keep only their own presentation choices and unsent drafts |
| `src/ui/layout.js` and `look.js` | The arrangement for the window's shape and its ratios as CSS variables; the stylesheet and a skin's overrides |
| `src/ui/panels/panelBinding.js` | How a module panel reads its source (paths, `when` and `enabled` conditions, text with braces) and what pressing a board's cell does (pick, let go, ask a place's `confirm`, send its command), with no DOM, so `tests/ui/panelBinding.test.mjs` checks it under Node |
| `src/ui/panels/modulePanels.js` | Draws module panels (`panel` definitions, the `panels` slice) over the domain slice each names, from their declarations in the overlay: text, meters, pictures, lists with row buttons and picks, a board of cells picked and placed with the keyboard or pointer, tabs, choices and inputs, each button sending its command line as a `play` command; a panel's key opens it, and the overlay draws it again only when its source or what it holds changed |
| `src/ui/svgPaint.js` | Writes every inline SVG's computed paint onto its shapes as presentation attributes with plain colours, again whenever the SVG, the classes around it, `:hover` or the skin change. The desktop window (Servo) draws an inline `<svg>` from its markup alone, without the page's stylesheet rules, inherited colour or `var()`; panels style their SVG with classes as usual |
| `src/ui/dom.js` | DOM helpers, theme-matched custom `selectBox` dropdowns (preventing CEF UI-scale offset bugs), and image presentation over Engine image URLs including authored sampling and isolated sheet-frame cropping |
| `src/ui/panels/` | One renderer per play panel: status line (with `⚙ Workbench` toggle), log (collapsible in `widescreen_bar` with Journal toolbar buttons), portraits (dual HP/SP bars, single-click active-member/hotbar switching, and persistent combat floating-text layer), hotbar (`hotbar.js`: per-character + shared action slots with keyboard shortcuts `1`–`0` and drag-drop binding), spellbook (`spellbook.js`, `B`: school-grouped, tier-ordered drawer with cast/ally-target, drag-to-hotbar, and drag-to-portrait), map (foes in combat, square/circle skin shapes), controls (with tactical Move-first actions and unavailable-action inspection), interactive `combatOverlay.js` (projected tactical pathfinding grid with click-to-preview / click-to-confirm movement, click-to-target reticles with click-site error messages, and sprite floating combat text across all 3 combat modes), inventory (`inventory.js`: paperdoll/portrait between equipment slots, stats, and a scrolling pack grid with unclipped viewport-level drag ghosts, right-click quick-use/equip, and rich item tooltips), overlays (game menu, member sheet with derived values and Inventory/Spellbook buttons, shop with stock counts and disabled sold-out buys, temple, trainer), and optional in-game Workbench debug surface (`workbench.js`, `F9`) bridging live state, click-to-jump commands, and gameplay quick bug-pinning |
| `src/ui/screens/` | The title and party-creation screens (showing live rolled stats, racial modifiers, class eligibility and re-roll controls across roll, array, point-buy and boost systems) |
| `modules/` | First-party module sources; `tales.json` makes it the workspace search directory |
| `modules/<id>/source/` | What made a module but doesn't run (prompts, generator scripts, source art, rig workspaces, a `README.md` on regenerating): skipped by `DefinitionFiles`, refused as an asset or puppet path by `RuleSetBuilder`, and left out of the bundle, container and identity by the module's `.rusty-exclude` |
| `modules/classic/` | The first ruleset: first-edition rules from OGL content, with `PROVENANCE.md` and `LICENSE-OGL.txt` |
| `modules/fate-condensed/` | Fate Condensed's conflict rules from the CC BY SRD, with `PROVENANCE.md` and `LICENSE-CC-BY-3.0.txt`: skills, stress and consequences, no races or classes |
| `modules/universal-d100/` | Basic Roleplaying's d100 rules from Chaosium's ORC Content Document, with `PROVENANCE.md` (ORC notices) and `LICENSE-ORC.txt`: rolled characteristics, skills by profession, dodge and shield parry, armour, major wounds |
| `modules/scifi-2d6/` | 2D6 science-fiction rules from the Cepheus Engine SRD (OGL), with `PROVENANCE.md` and `LICENSE-OGL.txt`: data-driven prior-history careers in `lifepath/`, no hit points; damage comes off Endurance, Strength and Dexterity, and the modifiers fall with them |
| `modules/fifth-srd/` | Fifth edition rules from SRD 5.2.1 (CC BY 4.0), with `PROVENANCE.md` and `LICENSE-CC-BY-4.0.txt`: four classes to level 5, death saves, Opportunity Attacks, spells and SRD creatures on a field |
| `modules/three-action/` | Three-action d20 rules adapted from Paizo's ORC-licensed Player Core, GM Core, Monster Core and NPC Core, with `PROVENANCE.md` (ORC notices) and `LICENSE-ORC.txt`: four degrees of success, the multiple attack penalty, raised shields and Shield Block, dying and wounded, four classes to level 5 |
| `modules/placeholder-art/` | Base Westwood 90s DOS VGA pixel-art pack (walls, portraits, animated sprites, altar, backdrops, stone/parchment skins) |
| `modules/sample-crypt/` | The sample tactical-combat campaign (`classic` + `placeholder-art`) |
| `modules/wizardry-rules/`, `modules/wizardry-art/`, `modules/wizardry-delve/` | First-person dungeon crawler showcase (`first_person` combat, 90s dark-fantasy gouache & ink art, live GPU Bone-Local VDTM enemies with their puppet-studio sources in `wizardry-art/source/puppets/`, compact `scene` dialogue, animated oracle shrine) |
| `modules/jrpg-rules/`, `modules/jrpg-art/`, `modules/crystal-keep/` | Classic JRPG showcase (`side_view` formation combat, 16-bit SNES pixel art, fixed 4-hero `starting_party`, royal-blue window skin, animated guardian crystal) |
| `modules/tactical-bestiaire/` and `modules/tactical-expedition/` | Original enemies and reusable tactics on the `three-action` ruleset (3-action economy, 4 degrees of success, MAP, Shield Block, Reactive Strike), an allied warder and a playable tactical gallery campaign supporting up to twelve members; each module validates and packs independently |
| `modules/ultima-vale/` | Mixed-mode 2D/3D showcase campaign (`classic` + `placeholder-art` + auto-tiled 16×16 `oakvale_tiles`): Ultima-style 2D overhead village (`view: "overhead"`) with auto-tiled roads, river, 3/4 cottages and overlay pines transitioning into a 3D first-person dungeon (`barrow`) and an auto-tiled tactical bridge ambush (`meadow_ambush`) |
| `tests/RustyTales.Tests/` | Core and CLI checks against temporary module directories, golden transcripts (`Golden/`), and original fixture rulesets shaped like other systems (`Fixtures/ascend`: ascending AC, criticals, standard and move budget, multiclass levels, feats, point buy; `Fixtures/degrees`: ancestry, heritage, background, boosts, proficiency ranks, three actions, four degrees of success, basic saves; `Fixtures/lifepath`: original term-career data shape; `Fixtures/percentile`: d100 roll-under, specials, fumbles, active parry; `Fixtures/pools`: d10 success pools with rerolls, cancelling ones and botches, open-ended damage; `Fixtures/degrees-trial`: a one-room campaign on degrees for making characters in the Game; `Fixtures/ascend-trial`: a one-room campaign opening with a fight on ascend's field) |
| `scripts/workbench-service.sh` | Installs and runs the Workbench as the `rusty-tales-workbench` systemd user service over `modules/` (publishes the CLI to its own folder, then serves; `restart` after code changes) |
| `scripts/convert-characters.mjs`, `area-people.mjs` and `character-people.mjs` | Converts a module to `character` definitions ([migrations/one-character-definition.md](migrations/one-character-definition.md)) and its areas' `actors` to `characters` ([migrations/area-characters.md](migrations/area-characters.md)), and reports which old area actors are people a definition makes, for `tests/scripts/` |
| `scripts/playtest-clip.sh` | Records an exact-step MP4 from a crew playtest session of the Game (held time, advance, capture, ffmpeg) for Workbench-feed examples |
| `scripts/pi-playtest-compact.ts` | Opt-in `pi` extension for long solo playtest runs: monitors active context between tool rounds, nudges the agent to checkpoint into `tales notes`, exposes notebook-gated `playtest_compact` with in-line `turn_end` compaction + auto-resume (`--no-session` compatible), and enforces a hard token safety valve |
| Engine SDK/runtime | Generated interop, update/input admission, UI transport, host, renderer and browser shell |

The original `Fixtures/tactical-zones` extension adds a shared-zone,
three-action economy. `Fixtures/tactical-zones-trial` makes it a playable
campaign for the same title/party/combat flow; packaged integration checks
use those modules through Engine containers and save slots.

## Domains

A domain is a class implementing `ITalesDomain` (`RustyTales.Sdk`): an ID, a
description and `Register(DomainRegistration)`, which adds what it has in a
known order. `DomainRegistry.Build` takes the domains in order, refuses a
domain registered twice and any name two domains both claim (type, kind,
state section, gate, projection key, generator step, script root, function
or operation, world), and flattens what they added. `TalesDomains`
(`src/RustyTales.Core/Domains/TalesDomains.cs`) lists the built-in domains,
`GenerationDomain`, `VaultDomain`, `ActorsDomain`,
`FeaturesDomain`, `EventsDomain`, `ClockDomain`, `VariablesDomain`,
`ChoicesDomain`, `SystemicDomain` (structured systemic interactions:
declared `stimulus`, `material` with threshold bands and accumulation,
`interaction` verb rules with Catala-style declared `overrides`, unified
cross-holder `ActiveCondition`/`ConditionSet` and `EntityPlace` containment
over creatures, objects, items, actors and tiles, the derived cross-area
`ConditionClockIndex`, the `systemic` projection slice, `interaction.handle` /
`stimulus.delivered` script hooks, and `tales interact explain` / `matrix`),
`InteractionDomain`, `ScenesDomain`, the five town services
(`ShopDomain`, `TempleDomain`, `TrainingDomain`, `TavernDomain`, `TravelServiceDomain`),
`CraftingDomain`, `RestDomain`, `PartyDomain`, `SkillsDomain`, `PackDomain`,
`EquipmentDomain`, `HotbarDomain` (persistent per-member and shared interactive
hotbar bindings + generalized `ui-drop` drag-and-drop dispatch and `ui.drop`
script hooks), `LootDomain`, `SpellsDomain`, `CombatDomain`, `VoxelDomain` (the `voxels` area renderer kind, the
`surface_set` type and the checks on an area's `voxels` block),
`VoxelKitDomain` (the `voxel_kit` type, the checks on the areas that wear one,
and the lights its pieces give), `FlowsDomain`
(an area's `flows`: its smoke, water, fire, charges and shocks, and what they do
to sight, walking and whoever they come to),
`TerrainDomain` (the `terrain` area renderer kind and the checks on an area's
`terrain` block), `MeshKitDomain` (the `mesh_kit` area renderer kind, the
reusable `mesh_kit` definition type and the checks on an area's `mesh_kit`
block), `TacticsDomain` (tactics on the grid, real-time or stepped, below),
`PlaceMeshDomain` (the `place_mesh` area renderer kind, binary `PRMESH02` / inline
multi-part 3D geometry composable onto `terrain` heightfields via `PlaceMeshOverlay`,
animated sliding doors, which wait rather than move onto the party or a tactical body and carry whoever stands on them up and down, synced with Engine `ApplyCollisionResidency` and
`CharacterMeshInstance`, event-addressable switchable face groups, an area's stationary
lights (point lights and spots, `LightBeam`), and 3D world trigger volumes with costed
`travel`),
`ContinuousWorldDomain` (continuous 3D spatial areas over `ISpatialBackend`,
`continuous_position` save section, `continuous` area renderer kind, free-look
and held-input movement, surface/fall/leap/flight rules),
`GridWorldDomain` (after tactics and continuous, whose plain movement verbs take the words
in a tactical or continuous area), `ScriptsDomain` (the
script tier's save section, facts and timer step), `PanelsDomain` (module UI
panels) and `RpgScriptsDomain`
(campaign events, variables and behavior hooks), and `Build(added)`
appends baked domains after them: the CLI and the Game register
`TalesDomains.Build(BakedDomains.All)`, the native module domains the build
bakes in (see [Baked native domains](#baked-native-domains)).
`ModuleLoader.Load` and `TalesCli.Run` take a registry; without one they use
`TalesDomains.Default`. The
`RuleSet` a load builds carries its registry (`RuleSet.Domains`), so a save,
a runner or a generator reads the one that loaded the modules.

The contract families, in `src/RustyTales.Sdk/`:

| Family | Contracts | Read by |
| --- | --- | --- |
| Definitions | `DefinitionType` (a new type), `DefinitionKind` (a kind of an existing tagged type, such as an `event` kind, with an optional `Run`), `ReadCheck` (per definition, after its fields read), `SetCheck` (across the set, after references resolve), `IDefinitionLookup` | `DefinitionReader`, `RuleSetBuilder`, `tales schema`, `module validate` |
| State sections | `IStateSection` / `StateSection<T>` (ID, version, create, write, read), `DomainState`, `StateSections` | `SaveFile` writes `"sections": { id: { "version", "state" } }` in registration order and refuses a missing, unknown or other-version section; `StateSections.Write`/`Read` serialize one alone |
| Commands and facts | `ICommand` / `Command<T>` (verb, syntax, parse with the context, refusal, run), `CommandGate` (a place that holds the player until `leave`), `Fact` registration, `PlayFact.Details` (the key and object the CLI's fact JSON adds) | `CampaignRunner.Execute` tries registered commands before its own; `tales play --json` |
| Projections | `ProjectionSlice` (a key and a function of the context) | `SessionProjection` adds every slice under its key |
| Simulations | `Simulation`, `GroupWake`, `GroupResult`, `Groups`, `SimulationsSection` | `SimulationsDomain` registers the save section, the clock work that wakes groups and the `start_group`, `stop_group`, `send`, `claim`, `transfer_claim` and `hand_over` operations; `ScriptSet` turns a module's `simulation(name, { wake })` into a `Simulation` (see [The game clock](#the-game-clock)) |
| Clock | `ClockPhase`, `ClockTick`, `ClockStep`, `ClockWork`, `ClockDeadline`, `ClockPassageObserver`, `ClockJumpHandler`, `ClockActivityCheck`, `ClockHoldCheck`, and `ICommand.CostsTime` | `DomainRegistry` orders steps and scheduled work by phase, then registration; `CampaignRunner` owns advancement and clock holds, including real-time, RTwP pause, Superhot gating and domain activity/hold probes (see [The game clock](#the-game-clock)) |
| Script surface | `ScriptOperation`, `ScriptRoot`, `ScriptFunction`, `ScriptQuery`, `ScriptNamespaceQuery` (a read-only query in a namespace, `world.cell(...)`, with schema-typed arguments such as points and option records, and a usage example), `ScriptField` (how a script sees a hook or event point's fields) | `ScriptSet` (scripts call them), `ScriptDeclarations` (the generated `tales.d.ts`), `tales schema scripts` and `tales schema domains`; the expression checker doesn't read roots and functions yet |
| Generator steps | `IGeneratorStep` / `GeneratorStep`, `GenLayer` | `GeneratorRunner`, module loading (a layer's `step` and its fields), `tales schema gen-steps` |
| Renderer kinds | `Presentation/RendererKind` (name, area or figure, description) | Module validation and `tales schema renderers`; the Engine renderer itself goes in the Game's `RendererRegistry` (see [Scene renderers](#scene-renderers)) |
| Hooks and events | `HookPoint<TQuery, TAnswer>` (a decision a domain leaves open: its typed query and answer, how a script sees them, and whether it is a read-only query), `Hook` (a C# answer any domain registers); `EventPoint<TEvent>` (a moment a domain announces) and `EventHandler` (a C# handler, `On`); `TacticsHooks` and `RpgHooks` declare the built-in ones | `DomainRegistry.Ask` (or `context.Ask`) asks the loaded module whose script answers the point, then the C# hooks from the last registered back, until one answers, so a script decides before a baked module's hook, and both before the owner's data rule (registered first); a script's `undefined` and a hook's null pass the question on. `DomainRegistry.Raise` (or `context.Raise`) runs the C# handlers in registration order, then the scripts in load order. `Build` refuses a hook or handler for a point no domain declares; `tales schema scripts` lists each point once with its C# answers, and `tales schema --module` names what answers it in that module set |
| Spatial world | `ISpatialWorld` (contains, distance, sight, a traced line, propose a move, occupants, the ground's height), `WorldPoint`, `WorldPose`, `MoveResult`, `SpatialWorld` | `CampaignRunner.World`; one build runs one world, the default unless a domain replaces it |

A domain's code runs with a `DomainContext`: the domain state, the loaded
definitions, the dice for the step (a projection has none), the facts it
emits, the registry and the loaded scripts (`Ask`, `Raise`), and the calls
that act on the game by ID: `Creatures`, `RunOperations`, `RunEvent`,
`Evaluate` and `StartAction`, each returning why it was refused. The campaign runner passes `CampaignContext`, which adds the runner,
for domains written for the RPG and fills those calls (through
`TacticalWorld.Start` and `Operate` in a tactical area, the runner's
operations and chain runner otherwise); a domain with no RPG code uses only
`DomainContext`. `tales schema domains` lists every registered domain and
what it adds.

The vault (`Domains/VaultDomain.cs`) is the first part of the runner moved
onto the contracts: the `vault` event kind (its `Run` opens the vault), the
`deposit`, `withdraw`, `deposit-coin` and `withdraw-coin` commands, a gate
that refuses other verbs while it is open, the `vault` save section (version
1: `open`, `items`, `balances`), the `vault` and `vault_transfer` facts and
the `vault` projection slice.

`ModifiersDomain` (`Domains/Modifiers/`) holds keyed runtime modifiers. The
`set_modifier` and `clear_modifier` operations (data `effect` events and
scripts) key a modifier by its source tag. Price, xp and loot modifiers are
campaign-wide in the `modifiers` section (version 1: `entries`); the shop,
`Advancement.Award` and `Loot.ScaleCurrency` apply them after their formula
hooks (`shop.price_multiplier`, `progression.xp_multiplier`,
`loot.currency_multiplier`), every multiplier then every addition, narrowed
by `on`. Stat and check modifiers go on each party character
(`Character.KeyedModifiers`, saved as `keyed_modifiers`), which `ToCreature`
copies to the creature for the `Evaluator`'s stat and check sums.
`clear_modifier` removes a source's entries from both.

`ActorsDomain` (`Domains/Actors/`) is the people who stand on a map by themselves. `Modules/AreaCharacters.cs` turns an
area's `characters` into `character` definitions `<area>.<id>` while the module set is composed (areas are inherited and
patched first, so other definitions can extend and patch its people), and `GeneratedAreas` does it for a generated area
when it is made. `Placing.Settle` makes everyone with a `position` once, at the start of a campaign, on loading a save
whose modules have gained someone, and when an area is generated. The domain registers the `behavior` capability
(`BehaviorCapability`: its `CharacterBehavior` state is what someone is doing, their part of the schedule, waypoint and
memory, saved with the character), its checks (`BehaviorChecks`, rule `character.behavior`), and the `set_memory`
event, `move_character` and `set_behavior`. `Services` reads a character's `services` with what `set_service` changed
(`Character.Services`, saved with them; rule `character.services`), and `Goods` (`Domains/Town/`) is the pack or
object a shop trades from. `Witnesses` answers who perceives a place, for `world.witnesses`, `witnesses()`, `observe`
and the faults of a tactics fight. `AreaActors` (`runner.Actors`) works them over the runner: who is present
and where (`InArea`, `At`, `Adjacent`), `Routine` for the part of the schedule that runs, their step after each party
step or `tick`, `talk` and `service`. Its `actors` save section (version 4) holds what factions remember, faults and until
when roaming parties wait. Without the domain an area may not have `characters`.

There is one on-map combat system: the tactics domain's bodies, in a
real-time or stepped area. What a creature carries between fights and
through saves is `Combat/DurableCombatantState.cs`: its tracks, conditions
with their bound values, round, step, day and clock-millisecond timers,
and casts left, with one codec. Every `Character` keeps one
(`Character.Durable`, written by `CharacterFile`), whoever they are with. The
tactics domain reads creatures over these states
(`Character.ToLiveCreature`), so a hit changes the saved state directly, as
an encounter `CombatRunner` fight does. The party domain's
`characters.expire` scheduled work (Effects phase) ends every character's
conditions whose clock-millisecond timer (`apply_condition`'s `duration_ms`,
set in `Campaigns/SceneOperations.cs`) the game clock reaches, and
`StimulusEngine.ConditionEnded` says so: a scene condition for a party
member, `member_condition_ended` on the map.

`FeaturesDomain` (`Domains/Features/FeaturesDomain.cs`) is the grid's world
features: what the party found, opened, dropped and explored, in the
`features` save section (version 1: `found_secrets`, `found_illusions` and
`opened_doors` as canonical edge keys, `pressed_triggers`, `opened_cells`,
`closed_cells` and `explored_cells` as keys, and `floor_items` stacks, each
left out when empty). `CampaignState` forwards its collections to the
section. Its behaviour is four classes over the runner, in `Domains/Features/`:
`Doors` (opening by key, check or event, and searching for secret doors),
`Puzzles` (floor items, weighted plates, trigger-opened and -closed cells,
pits), `Prefabs` (cell prefabs) and `Lighting` (sky, light, sight, fog of war,
the player's map, dynamic tiles), reached as `runner.Doors` and so on. It
registers the `search`, `open`/`pick`/`force`, `drop`,
`take`/`pickup`/`get`/`grab`, `throw` and `map` commands
(`FeatureCommands`), the `open` event kind, the `search` and `door` facts,
and one set check (`FeatureChecks`: an area's lighting, sky, triggers, pits,
cell prefabs and tilemap doors, and an encounter's triggers). The area
reader still checks the shape of an area's `doors`, `triggers`, `pits` and
`floor_items` as it parses the map, and the prefab type's own checks stay in
`RuleSetBuilder.Prefab.cs` because they read the module's mesh files. It is
the grid's own owner, not a shared one: a world whose features are real-time
hazards or a 3D avatar's triggers registers its own domain with its own
section, commands and clock steps.

The town services are five domains in `Domains/Town/`: `ShopDomain`,
`TempleDomain`, `TrainingDomain`, `TavernDomain` and `TravelServiceDomain`. Each registers its event
kind (whose `Run` opens it), a gate with the verbs it allows while open
(`buy`, `sell`, `identify`, `uncurse`, `repair`, `steal`; `serve`; `train`, `reclass`; `add`,
`remove`, `swap`, `pool`, `divvy`; `board`), its commands, its fact, and a save section
of the same name (`OpenEventSection`, version 1: `open`, the open event's
ID, left out when closed; `ShopSection` adds the open shop's `session`). A shop opened with someone who offers it uses
their service's stock and till: `Shop.StockEntries` lists the items kept there before the event's own. A shop with
`restock_days` restocks as a group of the distant world. A gate's `Refusal` is a function of the context,
so the shop's names the open shop's verbs and the trainer's reads the
ruleset's advancement; its `Leave` runs the event's `next` and the empty-party
fallback. The behaviour is `Shop`, `Temple`, `Trainer` and `Tavern` over the
runner (`runner.Shop` and so on; the tavern also recovers stranded members;
`TravelServiceDomain` offers scheduled costed fare routes gated by `days_of_week`
and `opening_hours` and transitions via `runner.MovePartyToArea`).
The shop's, trainer's and travel service's checks are set checks; the temple's services are
operations, which `RuleSetBuilder` walks with every other operation list.
`SkillsDomain` (`Domains/Skills/`) owns the `skill` definition type, spendable
skill-point pools and mastery tiers, `skill_teacher` and `promote` events,
`skills`/`skill raise`/`teach`/`promote` commands, branching class promotions
with irreversible `exclusive_group` paths, and the `skills` projection slice.

`CraftingDomain` (`Domains/Crafting/`) owns the `recipe` type, its read checks
(`recipe.inputs`, `recipe.outputs`, `recipe.entry`), the `craft` operation and
`can_craft` query for any character, the `craft.finished` event point, and the
player's `craft`, `mix` and `recipes` commands. All of them go through
`Crafting`: `Plan` says what a crafter would use from given places and why they
can't, and `Craft` carries it out (`runner.Crafting.Recipes` is what the Game's
crafting panel lists). `ItemPlaces` (`Domains/Items/`) reads the places that
data and scripts name (`pack`, `character:`, `party:`, `object:`, `floor:`,
`vault`) for both crafting and `transfer_item`. `ItemMoves` (same folder,
`runner.ItemMoves`) answers `find_items` and raises `item.moved`. It compares
who has which copy before and after each piece of work (a command, a clock step,
a scheduled wake, a fight's turn), so a new route that moves an item needs no
call to it; `Note` only adds who did it and why. A pack and what is worn
say when something leaves them (`Losing`), so `from_area` is where the holder
was at that moment, wherever they have gone since. It compares nothing while no
module listens. An object's first contents go through
`WorldObjectState.LookInto`, so they don't count as having just appeared.
`RestDomain` (`Domains/Rest/`) owns the
`rest` event kind, the ruleset's `resting` policy type and their set check
(`event.rest`, `resting.duration`), over `Resting`. A rest's camp ambush is
an encounter fight, so the fight's end still reads the rest's `ambush`
outcome chains in the runner.

The party's items are three domains in `Domains/Items/`. `PackDomain` saves
the shared pack in the `pack` section (version 1: `cells`, each an item copy
or null; a copy that no longer reads is dropped with a warning), owns the
`give` and `take` event kinds and checks a campaign's `inventory` and item
counts; `CampaignState.Inventory` reads the section. `EquipmentDomain`
registers `equip`, `unequip`, `move`, `discard` and a member's `identify`
over `Equipment`, which parses places (`pack/3`, `2/armour`, `2/worn`) and
moves copies, and `use <member> <item> [member]` over `ItemUse` (`use <item>
on <target>` is the interaction domain's). `LootDomain` owns the `loot-table` type and its checks, rolled
by `Loot`, the `treasure` event kind (`Loot.Treasure`) and its `event.treasure` check, and the tables a won fight still owes in the `loot` section
(`CampaignState.PendingLootTables` reads it). A character's own pack and
equipment are saved with the character. `Items` holds every carried copy
with how to take or replace it (`Held`), which shops and `take` read.
A module set may leave any of the three out (`DomainState.Find` is null for
a section no domain registered): without `PackDomain` there is no shared
pack and `PackRules.Of(campaign, domains)` has each member carry their own,
and without `LootDomain` no fight owes loot and no event finds treasure.

Spells outside a fight are `SpellsDomain` in `Domains/Spells/`: `cast
<member> <spell> [target]` over `Spells` (`cast <spell> at <target>` is
the interaction domain's verb-noun interaction, and a tactical area's cast is the tactics
domain's `act`), `memorise <member> [spell ...]` (the Game's memorise intent
in play runs it; making the party it edits the character directly), the
preparation a rest with `prepare` asks for, and the `spell_reward` event
kind over `SpellRewards`, with its `event.spell-reward` check. It has no
state: what a character knows, memorises and has prepared is saved with the
character. `ApplyFieldUtilities`, which item use shares, stays on the
runner. Without the domain nothing takes `cast` or `memorise`, and a rest
may not `prepare` (`event.rest`).

The campaign side of turn fights is `CombatDomain` in `Domains/Combat/`.
`Fights` starts a fight from a combat event, a wandering encounter or a camp
ambush (`StartFight` builds the sides, standing the party at its
formation's positions when the combat sets `board_width`), holds the waiting `CombatRunner` behind the typed API the hosts
call (`runner.Fights`: `ObserveCombat`, `SubmitCombat`,
`SetCombatController`, `StepCombatAutomatically`, `ProjectedBattlefieldFor`),
restores a saved one and finishes it (`CompleteCombat`: outcomes, loot,
experience, the party's tracks). The domain registers the `combat` event kind
and its `event.combat` check, and saves the `combat` section (`sequence`,
how many fights the campaign has started, each drawing from its own random
scope, and `pending`, the waiting fight with its continuation).
`FightSave` reads that section and refuses a save whose fight would not
resume; `SaveFile` keeps the checks against the party and the other waits.
The fight itself, its boards, rows and depth, is `Combat/`'s. Without the domain a
set may not use wandering encounters or camp ambushes (`area.wandering`,
`event.rest`), and `PendingCombat` is always null.

Scene steps on members are `ScenesDomain` in `Domains/Scenes/`: the `check`
event kind (a member makes a ruleset check and the chain branches on it) and
the `effect` kind (operations on one member or the whole party), run by
`SceneEvents`. It has no state; a check whose member is "choose" waits in the
choices domain. The operations every domain applies to a member or creature
(effects, item uses, field spells, temple services, step damage) and the
scope their expressions read are `SceneOperations` (`runner.Operations`) in
`Campaigns/`, beside `HeldItem`, the item copy an item's own operations run
for.

An operation that a script's `op(...)` can run too is written once, over a
`SharedOperation` (`Domains/SharedOperation.cs`: its fields, who asked, and how
an expression field gets its value), and returns why it was refused or null.
`SceneOperations` adds a refusal to the facts; the script operation stops its
handler. `BoardOperations` holds the ones on board objects and actors,
`VariablesDomain.ApplyKeyed` the keyed maps and bitsets, and
`ClockDomain.AdvanceTimeBy` the clock's. A script gives the value itself where
data writes an expression. Which operations a field may list comes from
`OperationTypes` (`CampaignSafe`, `WorldScoped`, `TurnFightNames`).

Interacting with the area is `InteractionDomain` in `Domains/Interaction/`.
`AreaObjects` (`runner.AreaObjects`) holds an area's `objects` and their
verbs and the verb-noun parser (`pull lever`, `use key on door`, `ask the
guard about the gate`); `Interactions` runs `interact` with the cell ahead and
the sector exits at an area's edge; `Asking` runs the `ask` event kind, a
conversation that waits for `ask <topic>` or `bye`. The domain registers
`ask`/`tell`, `bye`, `interact`/`read`/`press`/`pull`/`examine`, `use … on`,
`cast … at` and `give`; the runner's default case hands any other verb with an
object to the parser while the domain is in. It saves the `ask` section
(version 1: the open `event` and its `keywords`); an event that is gone or no
longer an ask is dropped with a warning. The refusal while a conversation is
open stays in the runner's `Execute`, since `give` may close it. Without the
domain an area may not have `objects` (`area.objects`). Talk, wandering,
patrols and schedules are the actors domain's, which uses the parser's
actor-name matching.

Scripts read characters through `CharacterHandles` (Sdk): lazy getters over the
party domain's `ScriptCharacters`, which implements `ICharacterDirectory`,
registers the `vitals`, `stats`, `progression`, `belongings` and `spells` views,
the `create_character` operation and the `character` behavior owner. `Whereabouts`
is the one answer to where a character is, whether in the party, in a body or
alone, and the one way to move it; `Placing` reads positions from data, registers
`set_position` and makes the residents. Tactics
registers `combat`. Attached module data and character behaviors are in the
`scripts` section (`ModuleScriptState.CharacterValues`, `ScriptState.Attached`),
and `ScriptState.RemoveCharacter` clears them when a character is removed.

Board objects carry reusable module behaviors. A module declares a behavior in
`module.json` (`scripts.behaviors`: config schema, per-instance state) and
implements it with `behavior(name, { start?, verb?, timers? })`; a campaign attaches it
with per-placement config on `area.objects[i].behaviors`, `spawn_object`'s
`behaviors`, or a generator's `emit.objects.<feature>.behaviors`.
`BehaviorAttachmentChecks` checks every attachment once scripts load (and
`RuleSet.With` checks generated areas). `InteractionDomain` registers the
`board_object` owner kind (key `board_object:<area>@<object>`, so the same
object ID in two areas has separate instances); `BoardObjects` moves an
instance's state and timers when a carried object (dynamic, or a static one
promoted to dynamic, recording `promoted_from` so it can come home) changes
area, leaves a carried object behind when the destination already uses its ID
for another object, and drops them when the object is destroyed, respawned or
removed (`BoardObjects.RemoveByKey`, called by the systemic `remove_object` and
the spell visibility `remove`, deletes a runtime object outright). An owner
exists while its object does, hidden or not, and `FindExisting` is the lookup
for changes by ID (destroying, claiming an ID). `AreaObjects.ExecuteObjectVerb`
and `InteractionEngine.TryExecuteVerb` (for a board object target, before the
winning rule and its `interaction.handle` hook, or before a spatial refusal
when the object verb parser can reach it) hand a verb to the target's own
behaviors, in attachment order, with the same pass/take/refuse two-phase
decision as `extendCommand()`. A handler's `self` effects commit to the
instance object, not its key. `ScriptSet.RunTimers` fires behavior timers
after module timers and drops an instance whose owner or attachment is gone.
A script's `spawn_object` checks attachments against the running module's
direct requirements (`DomainContext.OperatingModule`).

The other runner partials that belonged to a domain are classes over the
runner in that domain's folder: `StepEvents` (`runner.StepEvents`, features:
periodic step events and floor triggers), `Upkeep` (equipment: each step's
condition and worn-item upkeep), `AreaGeneration` (generation), `Wandering`
(combat: the wandering roll after a step) and `PartyStatus` (party: party
tags, member checks and skill practice, `status`, and the fallback when the
party is wiped out, and `Defeat`, the party's defeat outside a turn-based
fight: a `party.defeat` hook's answer brings it back at the cost it names, else the wipe
policy strands it, else the game ends, and `party.defeated` is raised each time).

Campaign time is `ClockDomain`'s `clock` section (version 2: days, clock
progress, fractional calendar time and dated history).
`CampaignState.ElapsedDays`, `ElapsedSteps` and `Clock` forward to it. A save
knows the campaign's clock step only from the campaign, so once the sections
load `SaveFile` builds the `KernelClock` with it and restores it
(`ClockDomain.Restore`), refusing time that isn't whole steps at
`$.sections.clock.state.elapsed_ms` or `.remainder_ms`. The clock's step and
its commands (`wait`, `tick`, `pause`, `resume`, `hold`, `release`) stay in
`CampaignRunner.Clock.cs` (11560); pausing and held inputs are saved only for owed time.

A campaign's generated areas are the generation domain's `generated`
section (version 1: `areas`, each a generator, instance and params, in the
order they were made). A save makes them again from its seed
(`GenerationDomain.Remake`) before any section reads, since the position and
other state may be in them; the section then binds each entry to its area.
Variable values are `VariablesDomain`'s `variables` section (version 1: the
campaign's values and each area's), which every variable the module set
defines must have. They are a section of their own, not part of `events`,
because expressions read them everywhere; without the domain a variable
definition is refused (`variable.domain`).

An event chain is run by `EventChain` (`runner.Chain`) in `Campaigns/`:
event by event until one waits for the player, the chain ends, or the
adventure does, with a cap that reports a loop as `event.loop`. Each step
shows the event's media, raises the campaign-event hook, and runs the kind a
domain registers, or else one of the runner's built-in kinds
(`RunBuiltInEvent` in `CampaignRunner.EventKinds.cs`: text, perception, set,
branch, teleport and the end). Events queued while
something waits run once nothing does (`RunQueued`). Domains, scripts and
native domains run a chain through `CampaignContext.RunChain`. What the chain
keeps between commands is `EventsDomain`'s `events` save section (version 1:
`fired`, the queued events as `pending`, and the `picture`, `music` and
`view_event` the latest events left); a queued event, asset or view event
that is gone or no longer fits is dropped with a warning.

Whatever puts the party somewhere it did not walk to (a teleport event or operation, a
pit, a sector exit, a portal, a travel service, a respawn, a wipe) calls
`MovePartyToArea` for a named entry or `MovePartyToCell` for a bare cell, in the same
file. Both place the party, with its pose in a continuous area, then do everything that
follows from arriving: attached objects, scheduled actors, area conditions, spinner,
antimagic, the weighted plates at both ends and `area.entered`, which is raised for a
new area or a named entry.

An event chain's choices are `ChoicesDomain` in `Domains/Events/`. `Choices`
opens the `menu` event kind and answers `choose <n>`: a menu's option, or the
member who makes a check or pays when the event's member is "choose"
(`Choices.Options()` numbers them for the hosts). `Payments` runs the `pay`
event kind. The domain saves the `choice` section (version 1: at most one of
`menu`, `check` and `pay`); an event that is gone or of another kind is
dropped with a warning. The refusal while a choice waits stays in the
runner's `Execute`, not a gate, because a gate lets `leave` through. Without
the domain a set may not have a check whose member is "choose"
(`event.check`).

The party and its characters are `PartyDomain` in `Domains/Party/`.
`PartyMembers` runs the `join` and `dismiss` event kinds and the `reorder` and
`view <member>` commands; `Advancement` runs the `experience`, `milestone` and
`improve` event kinds, a fight's experience award, and the `level`,
`milestone`, `improve` and `former` member commands. The domain saves the
`party` section (version 9: one `characters` collection, the `parties` with their
members, leader, position, stash and money, which of them is the player's, ID lists
for those waiting in the roster or stranded, positions and selected character by ID,
the next character number and what each named ID was given to), whose characters `CharacterFile` reads
and writes; `SaveFile` checks the party's size and the waiting fight against
it once the sections load. `CharacterParty` is any party; `Parties` (`runner.Parties`) is the one owner of who is
in which, where a party is, how it splits and ends and what happens to its dead, for the
player's and every other. `PartyFields` makes one from a `party` definition and
`PartyScripts` holds the script operations and the fields of `party(id)`. The formation keeps its own state in its own
section, and the party's places on a turn fight's board come from it. Without the domain a campaign starts with
no party and nothing refuses a command for an empty one; a set may not then
use turn fights, wandering encounters, camp ambushes, taverns, a campaign
`party` size or a `starting_party`/`starting_roster` (`event.combat`,
`area.wandering`, `event.rest`, `event.tavern`, `campaign.party`,
`campaign.starting-party`, `campaign.starting-roster`). With the domain a
campaign must give its `party` size; everything that reads it goes through
`PartyDomain.SizeOf`.

### Real-time tactics

`TacticsDomain` (`Domains/Tactics/`) is the tactical domain on the logical
grid, on the game clock in a real-time or stepped area. It assumes no party. Its
definitions are `slot_layout` (named sub-cell slots and the groups a bigger
body takes), `body` (size in slots, faction, `step_ms`, `turn_ms`, `dodge_ms`)
and `tactics` (an area's bodies: where each starts, whether it is the party
body, whether the player may order it, and a route loop). Areas and campaigns
name their layout with `cell_slots`, which replaced `max_actors_per_cell`; the
area actors' stacking (`runner.Actors.MaxPerCell`) reads the layout's
slot count.

- `TacticalWorld` is the current area's bodies at one game time. It places
  them from the `tactics` definition, keeps the party body where the party
  stands (the party body leaves with the party), and starts and commits
  motions. `TacticsState` and `TacticsSection` (the `tactics` save section,
  version 1) hold each area's bodies: cell, facing, slots, route index,
  waiting place and the motion in progress.
- A step or dodge starts at a command's step boundary (`Clock.ElapsedMs`) or
  a clock step's start, after asking the read-only `tactics.may_move` hook point
  (so scripts or domains can lock movement while re-forming or charging). It reserves slots in the next cell and commits at
  `start + duration`, in the first clock step that ends at or after that time.
  Until then the body stands in its source cell and holds its source slots.
  A step can't start across an edge another body is crossing the other way.
- Bodies of different factions never share a cell. Within a faction, a body
  takes free slots by the layout, keeping the slots it had when they are free.
  A body whose starting cell has no room for it isn't placed until there is.
  The campaign decides where the party stands, so bodies that can't share the
  party's cell make way: a body stepping in is cut short, and a body standing
  there is displaced to the nearest cell it can walk to and fits in.
- An event or command outside the domain's own work reads the time with
  `TacticsState.Now`. That is the precise millisecond the domain set in this
  clock step, else the clock's elapsed time, so it doesn't depend on what ran
  before a save.
- `tactics.held` (Input phase) starts the party body's held input
  (`hold forward`). `tactics.think` (Ai phase) runs behaviors (below);
  `tactics.routes` (Ai phase, after it) starts route steps; a body
  that can't start takes a waiting place and goes before non-waiting bodies
  afterwards, oldest first, then by ID. `tactics.move` (Movement phase)
  commits motions in end-time order and cuts short a step whose edge closed.
- A party body's step commits through `CampaignRunner.StepParty`
  (`CampaignRunner.Tactics.cs`), the party's ordinary step, so doors,
  triggers and the map apply; the party may start toward a closed door,
  which the commit opens or is refused at. The `knockback` event kind cuts
  short a body's motion and pushes it a cell at once.
- Commands take their words only in an area with tactics: `forward`, `back`,
  `left`, `right`, `around`, the compass steps and `strafe` for the party
  body, `step`, `dodge` and `turn` naming any body the player may order, and
  `bodies`. Facts: `body_motion` (from, to, `start_ms`, `duration_ms`),
  `body_arrived`, `body_cancelled`, `body_blocked` and `bodies`; the
  `tactics` projection slice lists the layout and the bodies. The `tactics`
  sight (`TacticsSights.cs`) adds the other bodies the party can see to
  `look` and a cell's bodies, with each member's tracks, to `inspect`; a body
  not placed yet shows where its placement starts it.

Actors act on timelines (`TacticalWorld.Actions.cs`). A party body's actors
are the party's members, each on its own timeline; any other body's actors are its
members, each on its own timeline, or the body itself when it has none. A body
that isn't the party uses no item and runs no commit or effect operations (the
`tactics.actions` set check).

- A `timed_action` runs four phases back to back: windup, commit, effect and
  recovery. Each phase's length is a number expression in game ms, worked out
  when the action starts. `RunningAction` keeps the phase, when it began and
  all four lengths. `ActorState` keeps the action, cooldowns by action and the
  actor's `ready_ms`. These are saved in the tactics section under the body's
  `actors`.
- A party member acts with its first equipped item that carries the action's
  `uses` tag. Its expressions read that member as self and the copy as item.
  The commit operations (costs) and effect operations run on the member
  through `CampaignRunner.TacticalOperations`, so `set_item_state` changes that
  copy (loaded, bayonet fixed).
- The action stays bound to that copy (`ItemBinding`, over
  `ItemCopy.Identity`) wherever it moves in the member's equipment. Once the
  copy leaves the equipment (unequipped, replaced, handed over), the binding
  is gone, even if the copy comes back; the equipment list (`ItemList.Watch`
  and `Left`) records that. The action is then cut short at the commit with
  cause `item`, and it never moves to another copy. A save records the copy's
  slot, or -1 when it is gone, and loading binds the copy in that slot again,
  so play after a load matches play straight through.
- At the commit, the action's `cooldown_ms` and `actor_cooldown_ms` start.
  The effect also runs the action's `event`.
- `tactics.act` (Actions phase) moves timelines on one transition at a time,
  in time order, then by body, then by actor. It drops cooldowns once they
  pass.
- Interrupts are decided by the read-only `tactics.interrupt` hook point; a
  module's script answers first, and the data hook last. An action is cut short if it is in a phase its
  `interruptible` lists, and either another action names it in `interrupts`
  or it is hit by a knockback, an `interrupt` event or the `interrupt`
  command. An action cut short has no further effect and starts no cooldown.
  `ready` asks the same hook, so an action it reports ready isn't refused as
  busy.
- When an action that took time ends, the `tactics.follow_up` hook point picks a
  follow-up among the ready `follow_ups` (the data hook takes the first; a
  script may answer `null` for none).
- Commands: `act <action> [actor] [at <body>]`, `interrupt [actor]` and
  `ready [actor]`.
- Facts: `action_phase` (with `start_ms` and `duration_ms`), `action_done`,
  `action_interrupted` and `readiness`. The `tactics` projection slice lists
  each body's actors.

Actions aim and strike (`TacticsTargeting.cs`, `TacticalWorld.Targeting.cs`
and `TacticalWorld.Projectiles.cs`).

- An action's `target` is a shape its body reaches from where it faces:
  `line` (straight ahead), `lane` (`lanes` cells either side), `cone`
  (widening a cell each side per cell ahead), `area` (ahead within `range` and
  `lanes` either side, striking every standing member of every reachable body),
  or `ally` (a member of the actor's own body). Spatial shapes reach whom
  the actor is hostile to by default (`hits: "any"` for every body), and anyone
  who isn't a friend when the order names them (`act slash at smith`). With `sight`, a body behind a wall or
  a body that `blocks` sight is out of reach.
- `depth` limits how deep in its group's formation a member may stand and
  take it, counted by the reach cast (`DepthOf`: how many strikeable members
  stand straight ahead of it on the board; 0 without a formation). A hit on
  a body strikes the member the blow's cast reaches (`StruckMember`, below),
  the party's first standing member without a formation. The
  `tactics.select_target` query gives the actor's place on its board (`at`).
- `select` is the data policy (`nearest`, `farthest`, `centre`); the
  `tactics.select_target` hook may pick another candidate (a module's
  script sees each as a `TargetCandidate` record: its body, name, faction,
  cell, and how far ahead and to the side it stands), and an answer that
  isn't a candidate falls back to the policy. `act ... at <body>` names
  the target instead. The target is chosen when the action starts and kept
  in the save; if it is out of reach when the effect starts, the action
  picks again.
- At the effect the action strikes. With no `cell_ms`, it strikes at once
  along the traced line. With `cell_ms` it looses a projectile that enters a
  cell every `cell_ms`. Either way the shot strikes the first body on its
  line that is its target or `blocks` shots (a body blocks sight and shots
  unless its `blocks` lists fewer), or stops at a wall or its range. The `projectile` event looses one from a cell
  (a dart trap). Projectiles are in the tactics save section, and
  `tactics.fly` (Movement phase, after `tactics.move`) moves them, so a save
  with a shot in flight continues exactly.
- A hit runs the action's `hit` operations on the struck member (a party
  member, or a member of another body), then
  its `on_hit` event, where the body ID `target` names the body struck (so
  no body may be called `target`).
- A body other than the party weighs down a weighted plate it stands on
  (`TacticsTargeting.BodyStandsAt`, read by `Puzzles`): bodies press plates
  when they arrive, are knocked back or are displaced.
- Commands: `targets <action> [actor]` lists what an action reaches and what
  it would pick; `sight [from] <to>` says whether one body sees another.
- Facts: `action_aimed`, `action_missed`, `body_hit`, `projectile_motion`
  (from, to, `cell_ms`, `start_ms`, `duration_ms`), `projectile_stopped`,
  `targets` and `sight`. A knockback a hit causes cancels the struck body's
  step and pushes it in the same clock step, so a renderer gets
  `body_cancelled` and the knockback's `body_motion` together.

The party formation (`TacticsFormations.cs`, `TacticsBoard.cs`,
`TacticalWorld.Formation.cs`) is optional: a campaign names a `formation` (a
board of positions at local integer coordinates, each with a `label`,
`roles` and `fixed`, a `fill` order, a `change` timed action and a
`strikeable` expression), and a campaign without one, such as a single
avatar, has no board and none of this.

- `BoardFrame` is the one local and world conversion: local x runs to the
  group's right and y toward its rear, 0, 0 is the body's cell centre, and
  local to world turns by the body's facing, scales by the pitch (1 /
  `PerCell`; by default the board spans its cell) and adds the cell.
  `FormationPosition` is a coordinate (`Key`, x,y, is how commands and saves
  name it) with an optional label no rule reads.
- `FormationState` and `FormationSection` (the version 2 `formation` save section) hold
  the committed positions (x,y) by character ID, an open draft and a re-forming in
  progress (its action, moves and who is in place). Members without a saved
  position take free ones in `fill` order.
- The `formation` command shows the committed formation; `formation place
  <member> <x,y>` (or a position's label) plans in a draft (trading places,
  never moving a `fixed` position's holder), `preview` and `cancel` show and
  drop it, and `execute` re-forms: in a tactical area each mover runs the
  `change` action, and the moves commit together when the last mover
  reaches its effect; one cut short cancels them all. Elsewhere, or without
  `change`, it commits at once.
- Blows are lines through the board (`BoardCast.Cast`, the one function that
  chooses a blow's line; `PartyFormation.Struck`). A hit on a body comes from
  a world point (`TacticalWorld.BlowFrom`: the striking member's own point
  on its body's board, or its body's cell centre without one, or the centre
  of the cell a projectile entered from), which `StruckMember` converts into the body's
  local frame; the line runs from there through the group's centre and on
  out of the board, crossing each position whose closed square the exact
  line touches (for a centre-to-centre line, the cells
  `GridSearch.LineCells` steps; a source between positions is never
  rounded). The cast passes empty
  positions and holders who can't be struck (out of the fight, or
  `strikeable` false), then the positions off the line, nearest it first.
  The read-only `tactics.screen` hook point (`FormationHooks`) gets where the
  blow came from (local and world) and the cast's path as `FormationStep`
  records (local and world points, label, holder ID, strikeable, on the line,
  roles); its data hook takes the first strikeable holder, and a module's
  script or C# hook may pick another holder on the path or answer null
  (nobody), as the test's "a gap exposes the commander" domain does.
- Another group's board is its placement's `formation`
  (`TacticalWorld.GroupBoard`): the same casts strike its members
  (`StruckMember` returns the struck `Actor`, a party member or another
  member), and its members' depth and `at` read it. Only the party's board
  can be re-formed.
- Coverage is the same cast from each of the eight neighbouring cells
  (`BoardCast.Approaches`), for the committed formation or a draft; an
  approach is exposed when the first position its line crosses holds nobody
  who can be struck.
- Reach is a line outward: a targeted action's `depth` reads a member's depth (`PartyFormation.DepthOf` over
  `BoardCast.Ahead`, how many strikeable members stand straight ahead of
  it); without a formation every member is at depth 0.
- A turn-based fight whose combat sets `board_width` stands each side on a
  board (`CombatRunner.LayOutBoards`): the party at its formation's
  positions (`Fights.StartFight`), every other side in lines of that width
  from its count, groups and rows. `Combatant.Board` holds the place, saved
  with the fight; `Row` is the line counted back from the front, and
  `UpdateDepths` works out `Depth` (`BoardCast.Ahead` over the side's
  members still in the fight) whenever someone falls, leaves, returns or is
  summoned. Rules read them as `self.row` and `self.depth`; nothing moves
  anyone up. `combat inspect` prints each side's board, and each combat
  step prints the fight's facts it added.
- An action with `cast` is a blow through the boards
  (`CombatRunner.Boards.cs`): the sides' boards stand in one shared space,
  each centred on its middle file with its leading line one step from the
  middle, turned by its facing (`BoardFrame.Turn`, the first side north, the
  next south). `Targets` drops a target whose line (`BoardCast.Cast`)
  crosses a member of the actor's side still in the fight, and `Resolve`,
  where every blow starts (each target, each portion, each target left after
  an interrupt), lands it on the first member of the target's side still in
  the fight on that line, as the board stands then (`BlowLandsFact` when it
  isn't the target).
- Facts: `formation` (positions, who a blow from each neighbouring cell
  strikes, exposed approaches, a draft's moves) and `formation_change`
  (started, done, cancelled). The `formation` projection slice is the
  formation fact for the current draft or formation.

Bodies act on their own with behaviors (`TacticsBehaviors.cs`,
`TacticalWorld.Behaviors.cs`).

- A `tactical_behavior` is a set of named states. Each does one thing:
  - `patrol` walks the body's route;
  - `alert` faces the foe it noticed;
  - `chase` goes after its target and uses `act` when it reaches;
  - `search` goes to where it last saw a foe, then wanders;
  - `retreat` backs away to `distance` steps;
  - `hold_range` keeps a target it sees `min` to `max` steps away and uses `act`.
    While it sees none it stays, and faces where it last saw or heard one. One that
    was attacked keeps its range to its attacker out of sight too.
- Each state lists its transitions (`to`), with a `when` guard and a `score`.
  Both are expressions that read `behavior.<name>`: `foes_seen` (whom it is
  hostile to), `threats_seen` (who is hostile to it), `distance`, `state_ms`,
  `since_seen_ms`, `at_last_seen` and the behavior's `parameters` (the `Behavior` root, which combat behaviors also use).
- They are also the `tactics.behavior_guard` and `tactics.behavior_score`
  hook points: read-only queries whose `foes` field is a list of
  `TacticalFoe` records, answered by a module's script, then C# hooks, then
  the data hook (the expression's value).
- A body with a behavior on its placement (`behavior` in an area's
  `tactics`; never the party) thinks every `think_ms` of game time, in ID
  order, on `tactics.think`:
  - it looks for foes and threats (`TacticalWorld.Attitudes.cs`) within
    `sight`, in view and seen past walls and sight-blocking bodies, or within
    its optional `hearing` radius regardless of walls and facing. It backs away
    from or watches one that only threatens it, and never goes after it;
  - it takes the transition whose guard holds with the highest score (the
    first listed on a tie);
  - it does its state's thing: a step, a turn or its action.
  Route walking pauses outside patrol states.
- What it remembers (`BehaviorMind`) is saved with the body under `mind`:
  its state and since when, when it next thinks, its target, where and when
  it last saw a foe, and whether its search got there. Loading drops a mind
  whose behavior or state is gone.
- Random choices (where a search wanders) come from a stream keyed by the
  area, the body and the millisecond it thinks, so they don't depend on how
  time was stepped.
- Command: `behaviors`. Facts: `behavior_state` (from, to, target) and
  `behaviors`.

Bodies have members (`TacticsMembers.cs`, `TacticalWorld.Members.cs`).

- The party body's members are the party. Another body's placement names
  them in `members`: each a character definition (`count` for several), with an ID and a
  name worked out from the list. A body without `members` acts as itself.
- Each member is a character of the campaign, made from its definition with
  dice keyed by area, body and member. The body saves only its character ID
  under `members`. Someone written in the area's tactics is
  `<module>.<area>.<body>[.<member>]` (`TacticsMembers.SourceOf`) and stays in
  the campaign: a respawn restores that same character. Members of a spawned
  body get numbered IDs and are removed with it (`TacticalWorld.Disband`).
  Each is its own actor (`TacticalWorld.Actor`), whose `Id` is the character
  ID and whose `Local` is the short ID a player may type.
- A hit lands on the member the body's board says (the party's formation, or
  a group's placement formation), else on the body's first standing member.
  Its `hit` operations run on that member's character
  (`CampaignRunner.TacticalOperations`), then the combat's defeated rule
  decides whether it is down. Nobody has a saved flag: a member is out of the
  fight while the rule holds for it, read live (`Combat/DefeatedRule.cs`, the ruleset's first combat, else the
  first track at 0), as every fight reads it and a turn-based fight
  re-evaluates it, so a heal anywhere stands it up.
- A member that falls has its action cut short (`down`). When every member
  is down the body is defeated: it leaves the area, its ID goes into the
  section's `defeated` list so it is never placed again, the party is paid
  its members' `combat.xp` and `combat.loot_table` with what they had in their
  packs and purses (`TacticalWorld.PayFor`), and its placement's `on_defeat`
  event runs. A saved mark on the character (`spoils_paid`) keeps it from
  paying again until it has stood up. When the party's last member falls the campaign's
  wipe policy runs (`PartyStatus.Defeat`), else the game
  ends, and the moment's actions and shots stop there (`TacticalWorld.Over`).
- A behavior's act is started by the first standing, idle member, so a
  group's members take turns.
- A placement may name a `formation` for its members: they take its
  positions in fill order, saved under the body's `places`. The party's
  formation stays the campaign's.
- Command: `members`. Facts: `member_down`, `body_defeated` and `members`.

People who stand in the area by themselves (`ActorsDomain`) have bodies too
(`TacticsPeople.cs`, `TacticalWorld.People.cs`).

- Which body: the character's `behavior.body` and `behavior.tactics`, else the
  area tactics' `people`. With neither they stand there without one; one who
  has to walk on a clocked map must have one (`character.behavior`).
- Such a body has the character's ID and is its own only member. It exists
  only while the party is in the area. The character's own position stays the
  one that is kept: the body follows it when a schedule or `set_position`
  moves them, and writes it back as it walks (`AreaActors.Stand`).
- `SyncPeople` brings the bodies in line once a game moment, and again after
  anyone was moved. Without a `tactical_behavior` they walk their day
  (`WalkPeople`: schedule, wandering, patrol, chase) and start talking on
  contact; with one, and someone to be hostile to, they fight.
- Striking or killing one is an `attack` or `kill` fault, whoever does it. One who falls lies
  where they fell, as any member does, and is not made again.
- Someone who joins the party leaves their body behind them that moment.

The fixture modules are in `tests/RustyTales.Tests/Fixtures/tactics/`.
`TacticsMovementTests`, `TacticsActionTests`, `TacticsTargetingTests`,
`TacticsFormationTests`, `TacticsBehaviorTests` and `TacticsMemberTests`
cover grid tactics, `PeopleBodiesTests` people's bodies.

Continuous 3D tactics (`TacticalWorld.Continuous.cs`, `TacticsPacing.cs`,
`TacticsContinuousState.cs`, `TacticsContinuousFacts.cs`) extend the same
`TacticsDomain` onto continuous 3D areas (`ContinuousAreaConfig.IsContinuous`)
over `ISpatialSession`:

- **World-unit targeting & 3D projectiles:** `timed_action.target` accepts
  decimal world-unit `range`, `cone_angle`, `radius` (including the `sphere`
  AoE shape), `elevation_tolerance`, and continuous projectile velocity
  `units_per_sec`. Line-of-sight and wall impacts run `ISpatialSession.CastSegment`;
  continuous projectiles fly in 3D space with ray-sphere hit detection and
  optional AoE splash.
- **Live real-time <-> turn-based pacing toggle:** `TacticsPacing` toggles
  between real-time and recovery-ordered turn-based rounds over the live
  `TacticsState` (`pacing turn|real_time|toggle` command and
  `set_tactics_pacing` script operation) without entering a separate combat
  scene. World time pauses while awaiting party orders (`CampaignRunner.ClockBlocked`);
  fast actors act multiple times per round, turning/facing is always free,
  `wait-turn` defers an actor's turn, `pass` skips it, and each round ends
  with a party movement-budget phase (`turn_movement_ms`, `end-move`). While the
  clock is held, a step in a grid area is done at once and paid from that budget.
- **Simultaneous turns on the map** (`TacticsRounds.cs`,
  `TacticalWorld.Rounds.cs`): they work in grid and continuous areas alike.
  `TacticsRounds.Meet` takes the pacing from the ruleset's first combat until
  someone chooses one (`Chosen`), and begins a round when a foe notices the
  party. It runs as each call from outside ends and at the end of each clock step
  (`tactics.meet`). `TacticsPacingState` goes through `orders` (clock
  held; `Orders` saved), `landing` and `movement`. When nobody is left to ask,
  `TacticsRounds.Play` sets the orders in body and actor order, adds one for
  every other fighter to choose for themselves, and advances the clock by the
  round. The clock work `tactics.moment` (phase Actions) is due at the next
  order or action phase, so blows land at their exact moment and before the
  conditions, timers and wakes due then; `tactics.round_end` closes the round.
  `TacticalWorld.PlayMoment` lands what is due together: a `RoundMoment` holds
  back falls and interruptions, and whom each blow could reach, until all of the
  moment has landed. It is never saved, since nothing waits inside a moment. A
  clock failure after it leaves the round to go on from there. While a round is
  played `PartyStatus.Defeat` only marks `PartyFell`, and `EndRound` deals with it.
  `round_order` facts report orders given and lost.
- **3D navigation AI, factions & provocation:** Ground bodies steer through
  Engine `ISpatialSession.BuildNavigation` / `EvaluateNavigationStep`
  (`EngineSpatialBackend.cs`) while `flying: true` bodies steer in 3D space. In
  the live Game (`CampaignRunner.DeferNavigation = true`), collision-derived
  navigation rebuilds run off the update (`ReplaceCollisionNavigation` with
  `Deferred = true`), keeping the previous grid answering queries while the
  worker derives updated columns and skipping redundant restarts while a worker
  is pending (`ReadCollisionNavigation`).
- **Attitudes** (`Characters/Attitudes.cs`, `TacticalWorld.Attitudes.cs`):
  hostility goes one way and is asked of characters (`TacticsArea.Feels`): the
  character's own attitude, else its party, else its faction in
  `tactics.factions`. A body is hostile to another when anyone standing in it
  is, and only those members act. An attack gives everyone standing in the body
  struck, and in allied bodies within `provocation_radius` / `aggro_radius`
  (`body_provoked`), a personal attitude to the attacker (`character.provoked`),
  which goes when the body gives up and is home again. `AttitudeScripts` has
  `attitude`, `threats` and `set_attitude`; in a turn-based fight an automatic
  fighter spares whom it has its own attitude to that isn't hostile
  (`CombatRunner.Spares`).
- **Searchable corpses & multi-day area respawn** (`TacticalWorld.Fallen.cs`):
  When `corpse_ttl_ms > 0`, a defeated body moves from the area's bodies to the
  section's `fallen` list and lies where it fell, with its members
  (`corpse_dropped`, `loot <character|body>` -> `corpse_looted`), until the game
  clock ends the search (`corpse_expired`; `unlooted` says whether what is left
  vanishes or drops). A corpse is the character: its target is
  `character:<id>` of kind `corpse`, its loot table is rolled into its own pack
  and purse, and looting takes the real copies from its `pack:` and `worn:`
  places. When a member is no longer down (`NoteFalls` -> `TacticalWorld.Rise`),
  the body gets up there with everyone in it (`body_rose`). A spawned body's
  members leave the campaign when the search ends.
  `tactics.spawns` deterministically places
  seeded encounter groups and `respawn_days` clears defeated entries and
  repopulates the area across campaign days (`area_respawned`). All continuous
  state persists inside the `tactics` save section (omitted on grid-only
  saves). `Continuous3DTacticsTests` covers the continuous 3D suite.

How it is drawn (`Presentation/Scene/TacticalFigures.cs`, owned by
`SceneView`):

- Every body but the party's is a figure: the `figure` bound to its `body`
  definition, or a box. It stands on its cell's centre moved by its slots'
  mean offset, turned to its facing.
- A body under way (a step, dodge or turn, or a `body_motion` fact for a
  knockback) is published where the move ends, and an Engine tween on the
  World clock carries it there from where it was drawn
  (`TweenStart.FromPresented`), over the move's `duration_ms`, joined
  `now - start_ms` in. A move cut short slides back from the drawn pose, and
  when two moves reach the scene in one update the last one wins. The tweens
  follow world time, so they hold when the world holds and move at every
  presented frame; nothing in the product interpolates per frame.
- The party body's move carries the camera: `SceneView` glides the eye (or
  the overhead focus) over the move's length and publishes the camera every
  update as an Engine camera sample (`UpdateCameraSample`,
  `CameraInterpolation.Pose`, one step's delay) at world time
  `(SimulationStep + AdmittedStepCount) × FixedDeltaSeconds`, cutting on area
  changes and teleports. A turn-based step glides over 0.165 s. The overhead
  leader is tweened to where the party went.
- An `action_phase` fact plays the actor's `<action>.<phase>` clip, else its
  `<phase>` clip, stretched over the phase (`IFigure.PlayTimed`). The
  action's `fx_cue` (`timed_action` subject) gives each phase a beat: FX at
  the actor or a socket (ahead of the camera for the party), a forward lunge
  tween, a sound on the world-clock sfx bus. An `action_interrupted` or
  `action_done` fact stops the action's FX and returns the figure to idle.
  The FX play on their own `CombatChoreography`, advanced by the world time
  each update admits.
- A shot in flight (`TacticsState.Projectiles`) is drawn as a bolt published
  at the end of its flight and tweened there on the World clock from the
  shooter's side, edge to edge, so it reaches each cell's near side as it
  enters it and strikes short of a body standing there — or as an optional
  custom `.glb` model declared on the timed action's `fx_cue.shot` (`mesh`,
  `scale`, `spin_deg_per_sec`), shared across shots and retired with the
  module set. A `body_hit` fact plays the action's `hit` beat at the struck
  body (ahead of the camera for the party); when a party hit's cue gives
  `hit_stop_ms`, the rigged first-person body and the struck figure's flinch
  hold for that presentation time while the rules clock and camera shake/kick
  keep running.

`wizardry-delve`'s Clockwork Gallery shows it; `TacticalChoreographyTests`
covers the data and the tweens a step starts.

### The game clock

A campaign's `clock` declares a fixed step (`step_ms`, 20 by default) and,
for the campaign or an area, whether time runs on its own (`mode:
"real_time"`), runs after each party command until the party's actors are
free (`"stepped"`), or passes only with commands (`"turn"`, the default). In a real-time
area time arrives through `CampaignRunner.Advance(deltaMs)`, separate from
`Execute`. `CampaignRunner.AdvanceClockTo` and `AdvanceClockBy` share the same
advancement path and return the requested deadline, the two times reached,
remaining time and any stop reason. `KernelClock.PresentMs` includes progress
inside the next fixed step; that progress is saved. A whole step runs every
registered clock step in phase order with dice scoped by step index. While the
game waits on the player or has ended, it does not accept new host time.

In a turn-based area each exploration step adds `clock.minutes_per_step` of
game time (a minute by default), whatever a rest or `advance_time` added
before it. A campaign that advances time itself, for example from
`exploration.pass`, sets it to 0
([migrations/turn-based-step-time.md](migrations/turn-based-step-time.md)).

A step, jump (`wait 1h`, a rest), or turn-based exploration step reaches each
registered `ClockWork` deadline before continuing. Physical effects and
conditions run before script timers at the same instant; the runner asks again
after each pass so newly scheduled work is included. Domains register a
simulation- or calendar-time deadline and a callback. Script timers use
simulation milliseconds, systemic pulses and `SystemicGameMs` expiries use
calendar milliseconds, ordinary `GameMs` condition expiries use simulation
milliseconds, and calendar periods use calendar milliseconds. Scheduled dice are scoped by the work's
identity and due time. `ClockPassageObserver` lets a domain update derived
state between discrete deadlines; scheduled people use it when time
jumps.

A separate-screen fight uses the same routine. `CombatRunner.Time.cs` works out
what each turn owes and asks its `IFightWorld` to play it; in a campaign that is
`Fights`, which calls `CampaignRunner.PlayFightTime` for that much calendar
time. The runner's continuation is saved before and after, with the time still
owed, so a failure or a save partway neither repeats a turn nor loses time.
`tales sim` has no campaign and uses `LoneFightWorld`. A pending fight still
makes `IsAwaitingInput` true, which refuses other commands and queues events;
`IsWorldHeld` is the question for whether the clock may move, and is false while
a turn plays out. A fight that begins while the clock is already moving waits
(`Fights.WaitsForClock`) and goes on when that advance ends.
[docs/migrations/fights-take-time.md](migrations/fights-take-time.md) says what
changed for modules.

The turn effects of a condition with `"outside_combat": "continue"` are calendar
work too. `ConditionClockIndex` gives each its next turn (`NextTurnMs`, saved
with the condition) when its holder isn't in a fight.

**Simulations** (`src/RustyTales.Sdk/Simulations/`, `SimulationsDomain`) are one more
piece of clock work, after script timers. A `Simulation` is a record shape, a message
shape and a `Wake` function; a module declares one in `scripts.simulations`, a C# domain
with `DomainRegistration.Simulation`. `Groups` keeps each group's record, next wake and
inbox in the `simulations` save section and wakes every group due at a moment, by
simulation and ID. That is one pass. What a pass sends for the same moment waits for the
next, which starts again from physical effects; `ClockWork.Unfinished` keeps other work
from running between two groups of a pass. A wake returns its new state and queues its
effects (`GroupWake.Then`, `Request`), which run only once it is kept, and each request
puts one reply in the group's inbox. While one is carried out, `CampaignRunner.TimeRefusal`
says why time can't pass, and whatever costs time asks it before anything is paid. Its dice are keyed by the group and how many wakes
it has had, and `GroupWake.Draw` by a purpose.

Two built-in domains use it. `shop:restock` has a group for each shop with `restock_days`,
and `actors:roaming` one for each party with a route (`Domains/Actors/Routes.cs`), which gives it its turn
every hour (`roaming_turn_minutes`). Their `Simulation.Open` starts the groups a game
should have when it is opened, and `Groups.NextMark` keeps them on whole multiples of
their interval. A party's plan (`RoamingPlan`: the stop it is at, the turns until
it leaves and the stop it goes to then) is its group's record and is kept nowhere else.
A turn changes it through `Groups.Revise`, and
messages change it in a wake that is no turn. Where the party stands and what it carries
are the party's own, in the `party` section. A domain simulation that takes messages is open to scripts
(`DomainRegistry.OpenSimulations`): they can `send` to its groups and read them, but only
the domain starts and stops them.

A group can direct characters and parties. The claims are saved with it (`GroupState.Directs`), one for
each unit: a character, or a party that travels together. `Claims` (`Domains/Party/Claims.cs`) decides who may be
claimed and carries out `claim`, `transfer_claim` and `hand_over`. Everything else asks it: `Placing` and
`Parties` before they move or join anyone, `Routine`, `Routes` and `Following` before a schedule, a route or whom they follow does, and `Fights` before
someone fights. `Whereabouts` still gives everyone's one position. `ArriveFrom` calls `PlayerArrives`
before tactics bodies, lighting and `area.entered`, and that wakes each group concerned at once (`Groups.Visit`). While the player
is on a journey `SimulationsState.SetOutFrom` holds where from, and no area is being played. `NoteFalls`
and `CharacterCollection.Removing` report a fall, death or removal before scripts hear of it. A wake whose requests give
people up (`ScriptOperation.WaitsForOthers`) isn't kept while others in its pass are still to wake: `GroupState.PutOff` marks the
group, and it wakes again after them, so it has heard of every loss at that moment.

Conditions held by a claim keep when they stopped (`ActiveCondition.ExpiryHeldAt`, `EmitHeldAt` and `TurnHeldAt`), and
move on by the time that has passed when they are let go. Whether a timer is held follows from who has it now. A change of
claim or holder marks the due-time index dirty, and rebuilding it settles that before time moves. A claim costs a clock step nothing:
with 200 people claimed or standing still, a step takes as long and allocates as much as with none.

A wake that throws, or a moment that takes more than 100 passes, sets
`SimulationsState.Failure`. `CampaignRunner.TimeStopped` then stops `AdvanceTimeline`
as an ended game does, commands that change the world are refused, and the command that
was passing time finishes at the frozen moment. The time it still had to pass is kept in
`CampaignTime.Owed`, inner advances first, and passes after `simulation retry` or
`simulation set_aside`; a jump reports itself when it arrives. A fight whose turn was
playing out goes on by itself then, before whatever the turn was part of. `tales sim world`
(`SimWorldCommand`) runs all this with nobody playing.

**Time that can stop partway.** What the party spends time on, with a result at the end, is an `Activity`
(`Domains/Clock/Activities.cs`): a `Journey` (every fare route and `travel`, concluded by `Journeys` in
`Domains/Travel/`), a `Lesson` (`Trainer`) or a `RestPeriod` (`Resting`). It passes its time as a
jump and is then concluded. The jump carries the activity when it is owed, so the result comes once, however the
time was stopped. Costs are paid before, and `CampaignRunner.PartyAway` says the party is on no map meanwhile.
Three things stop time, and `CampaignRunner.Activities.cs` holds the last two:

| Stopped by | What is left | Who has control |
| --- | --- | --- |
| A failed wake | owed, until `simulation retry` or `set_aside` | the host, to deal with the failure |
| A request for the player (`Interrupt`, the `interrupt` operation) | dropped from a wait or rest; kept as `CampaignTime.Suspended` for a journey or lesson, until `continue` or `abandon` | the player |
| Too much work (`WorkPerTurn`) | owed, until `ContinuePassing` | nobody: `StillPassing` holds the clock, and the next command finishes it first |

A request stops only time that allows it, once everything due at that moment has run. That is `wait`, a host's
frames, rest, and a journey or lesson that opted in, unless something was already waiting for the player when it began. Anything else
(`JumpTime` for `advance_time`, exploration turns, the time an action takes in a stepped or Superhot area, fights) passes to its
end first, also when it is owed (`OwedSteps`). `AnswerInterruptions` then tells the reason and runs its event, after the activity has wrapped up.

`WorkPerTurn` counts pieces of `ClockWork`, never real time, and is null except in the Game, which passes 64 per
update. A pause can fall between two groups due at one moment, and is saved like any owed time.

An activity can pause wherever it was begun, because nothing is left half done in memory meanwhile.
`CampaignRunner.Undertake` only queues it. The event, trigger, script, command or scheduled work under way finishes first,
and `RunBegun` then passes the time of what it began, in order. Until then a journey holds the clock and
events, as an open menu does (`SettingOut`). Events that come after an activity (`EventChain`, `AfterActivity`) and a
conversation or prompt that opens again after it (`ReopenAfterActivity`) queue behind it as `OwedTime` and are saved with
it. A journey or lesson that is interrupted keeps the events and activities that its own beginner put after it
(`SuspendedActivity.Later`): `continue` puts them behind it again, and `abandon` drops them. What something else began at the
same moment (`Separate`: another timer, the command's queued events or its turn) goes on where the party is. Only one
activity waits for `continue`, so a journey or lesson that begins meanwhile passes to its end. A command's queued events and exploration turn come before the activity, its `exploration.pass` and the time the
action takes after it (`CommandRest`, owed as `Passing.Command`). Two things don't pause. The time that one action
takes is short. An action table goes on after its event with a place that no save holds, so what the event begins runs
whole (`RunWhole`). A failed wake still leaves the rest owed.

The calendar's `time_scale` relates the two clock bases: calendar time is
always simulation time multiplied by it. The clock saves the fraction of a
calendar millisecond, so conversion uses absolute instants and splitting a wait
doesn't drift. Work that is still due after 100,000 runs at one moment stops the
game with `clock.stuck` and the work's name.
[docs/migrations/time-in-due-order.md](migrations/time-in-due-order.md) says
what changed for modules and domains.

A command sees the instant the clock has reached, including a partial step;
`CampaignRunner.Step` still counts completed physical steps.
Commands keep their own dice (`tales.play.<command count>`); the clock's
commands (`wait`, `pause`, `resume`, `hold`, `release`) pass time or change input without counting as commands, so the
Game advancing time on its own and a replay's `wait` leave the same command
count. `pause` and held inputs belong to the session, not the game: saves keep
neither, except that owed time passes with them as they were when it stopped (`owed_paused`, `owed_held`). `superhot on` or `off`
is the game's: a save keeps the choice until the party enters another area. `hold <input>` names a continuous input every step sees in
`ClockTick.Held` until `release`.

The Game turns the Engine's admitted steps (`AdmittedStepCount ×
FixedDeltaSeconds`) into whole milliseconds with `HostSteps`, so its time
follows held time, slow motion and inspection steps, not wall time.
`HostSteps` counts steps and works the total out from the count (exactly, at
a whole number of steps a second), so 15 frames at 30 Hz and 30 at 60 Hz are
both 500 ms, as `wait 500ms` is. Pausing,
or a menu, sheet or inventory over a real-time area, holds the Engine's
gameplay time too (`IGameplayTimeService.Hold`, then `RunRealtime`). The
`SessionRecorder` records the simulation milliseconds the Game ran, including
partial steps, before the next command. `tales replay export` therefore reaches
the same instant before a command or timer. Its line is `wait <N>ms live`, which passes time as frames do: nobody asked for it, so a request
that stops it doesn't tell how far it came. A typed fixed-step wait is recorded
as that elapsed time; a discrete calendar jump keeps its command. `pause` and `resume` are
recorded, so a wait typed while paused replays as one.
Each record carries the step it applied at (`step`).

Publishing follows facts. `GameSession.Update` runs the clock on an
update's admitted steps and reports a change when scheduled work or a step reports
facts; quiet time changes nothing the player sees except the
clock's own readout, so it builds no projection, publishes nothing and, when
hosting, sends guests nothing (the projection's `clock.step` and `elapsedMs`
are as of the last publish). In a real-time area the host shares its view only
on an update that changed something, because the saved game it carries moves
every step; turn-based hosting still compares the view every update. A clock
step that changes what players see reports a fact.

Hosted real-time play is coarse for now: a guest sees the host's view after
each change and sends commands that apply at the host's step when they
arrive. Remote seats in real time still need:

- commands stamped with the step the guest meant, and an input delay or
  rollback so they apply there rather than when they arrive;
- views as facts and state-section changes per step instead of the whole
  save (`GameView` carries `SaveFile.ToJson` and reads `InstalledSources` from
  disk each time it is built);
- a guest running the clock between views, so its projection doesn't stand
  still between changes.

Views can already be derived from facts and state sections (each domain's
section is versioned in saves), and each recorded command names its seat and
step.

### Baked native domains

A module's own C# domain lives in its `native/` folder and is named by
`module.json` (`"native": { "domain", "game", "sdk" }`, read into
`ModuleNative` by the Kernel's `ManifestReader`). Baking is shelved, so a
build bakes it in only when asked:

- `src/RustyTales.Baked/Baking.targets` reads `TalesWorkspaces`, which
  `TALES_BAKE=1` sets to `$(TALES_WORKSPACES)`. When it is set, a target before
  `CoreCompile` runs `RustyTales.Bake` (a `ProjectReference` that is built,
  never referenced), which reads each workspace's `tales.json` and authored
  module manifests with the Kernel's own `Workspace` and `ManifestReader`, and
  writes `Baked.g.cs` (the registration list), `sources.txt` and `watch.txt`
  under `obj/…/baked/`, rewriting only what changed. The target adds the
  listed sources and the list to `Compile`. Without it, `Unbaked/` compiles.
- `RustyTales.Baked` compiles each module's `native/` outside `native/game/`
  against the Sdk and lists `new global::<domain>()` in `BakedDomains.All`;
  `RustyTales.Baked.Game` compiles `native/game/` against `Presentation` and
  lists each `game` class's `Register(renderers)` in `BakedRenderers`.
- `NativeLint.targets` adds `Microsoft.CodeAnalysis.BannedApiAnalyzers` with
  `BannedSymbols.txt` (unseeded randomness, the wall clock, threads and
  tasks, `System.IO` files) to both.
- The CLI's `Program` passes `TalesDomains.Build(BakedDomains.All)` to
  `TalesCli.Run`; `GameComposition` registers the same domains and adds
  `BakedRenderers` to the Game's renderers, which the scene checks against
  them. The Game's `TalesWatchBakedSources` target adds each baked `native/`
  folder to `RustyEngineWatchPaths`, so `rusty dev` rebuilds on a domain edit.
- `ModuleLoader` checks, once modules resolve, that every module declaring
  `native` has its domain registered (`NativeDomains`, by the domain class's
  full name) and otherwise stops with `native.not-baked` and the commands
  that bake it. `WorkspaceBuilder` loads authored modules under the registry
  it is given, so `tales workspace build` and the Game's `TALES_WORKSPACES`
  repacking see baked domains.
- `native/` stays in the module's bundle and identity, and the definition
  reader skips it, like `source/`.

A consumer repository with native domains records the Tales it builds
against in its `tales.json` (`"tales": { "repository", "commit" }`,
`TalesPairing`). A workspace without them pins a prebuilt release instead
(`"tales": { "version" }`; README, "Installing Tales"). The pairing is written
with the `tales.mjs` driver by `tales workspace pair`
(`src/RustyTales.Cli/Pairing/`); the CLI stamps its own commit and origin into
its assembly metadata at build. `tests/Fixtures/volley-workspace` is the
fixture: a Rifles-shaped `volley` ruleset whose domain adds the `firearm`
type, `load` and `fire`, the `volley` save section, the `volley_trenches`
generator step and the `volley_rank` figure kind (drawn in `native/game/`).
`tests/Fixtures/lint-workspace` holds code the lint must refuse.

### The spatial seam

`ISpatialWorld` speaks in points (`WorldPoint`: a space and continuous X, Y,
Z), poses (a point, yaw in degrees clockwise from north, and pitch in degrees) and proposed
moves that come back reached or blocked. It assumes no grid, no party and no
turn.

`ContinuousWorldDomain` (`Domains/Continuous/`) provides the built-in
continuous 3D world for areas that declare a `continuous` block (with optional
inline `geometry` or `terrain` collision, `surfaces`, `fall` rules, and
`flight` rules). `ContinuousWorld` implements `ISpatialWorld` over the Sdk's
pure-.NET `ISpatialBackend` contract, which `EngineSpatialBackend`
(`src/RustyTales.Presentation/Spatial/EngineSpatialBackend.cs`) fills using
the Engine's `ISpatialService` (`CreateSession`, `ReplaceCollision`,
`ProposeCharacterStep`, `CastSegment`) in both `RustyTales.Game`
(`GameSession`) and `RustyTales.Cli` (`PlayCommand`, via `EngineTestHost` when
a module set has continuous areas). `ContinuousWorldDomain` registers the
`continuous` renderer kind (`ContinuousAreaRenderer`), the
`continuous_position` save section (omitted for grid-only saves), the
`continuous.movement` clock step for held inputs, and deterministic CLI
commands (`move`, `turn`, `pitch`, `jump`, `leap`, `fly`, `goto`, `pose`, and
continuous-aware `look`/`forward`/`back`/`left`/`right`). `SceneView` drives a
free-look first-person camera (`Yaw`, `Pitch`, `EyeHeight`) without
cell-snapping when a continuous area is active.

The built-in `GridWorld` reads a space as an area's qualified ID, a
point as a whole cell, a step as one cell across an open edge, and answers
sight with `GridSearch.CanSee` over the area's live doors and sight-blocking
cells; the chase of people on the map and tactics sight checks go through it.
Doors, secrets, illusions, tile passability and triggers stay the runner's
rules, which the grid world reads. `Ground` is the height of the ground under
a point, in the world's units: the grid world takes fractional points between
cells and answers in cells from a voxel area's floors or a terrain area's
heightfield (0 elsewhere), and the scene stands the camera and figures on it
(`runner.Grid.GroundAt`). A world that isn't a grid answers it from its own
terrain; nothing in the renderers reads cells for it. `Trace` follows a
straight line from one point toward another and returns the points it
crosses up to the first thing that stops sight (`SightLine`, with `Blocked`
when it stopped short): the grid world walks `GridSearch.LineCells` and stops
at the first cell `CanSee` can't reach, and tactics sight and shots ask it
before they look for bodies in the way, so a world that isn't a grid answers
it from its own geometry.

`GridWorldDomain` (`Domains/Grid/`) also owns grid exploration and the
party's place in it. `GridExploration` (`runner.Grid`) moves the party a
cell at a time and completes the step (cell events, tile step effects,
floor triggers, actors and wandering through the domains that own them),
and holds `look`, `inspect`, tile passability, cell flags and the visibility
of a cell's props, effects and sounds, and the area maps. The domain
registers `forward`/`back`, the compass steps, `left`/`right`/`around`,
`look` and `inspect` (`look at <object>` is the interaction domain's), the
`moved`, `turned` and `look` facts, and the `position` section (version 1:
`area`, `x`, `y`, `facing`), which a save refuses when its area is gone or
its cell is off the map. `GridPosition.Pose` is the party's world pose; the
spatial world's occupants report it. A world that isn't a grid would own
its own position section and report its own pose; `CampaignState.Area`, `X`,
`Y` and `Facing` forward to the grid position, and much outside the domain
still reads them as cells: the people on a map, interaction, doors, puzzles, lighting and fights, the HUD, step
events and event kinds, tactics sight and formations, and the Game's
projection, scene, recorder and debug module.

The two Engine products the seam has to fit, read from their source:

- **Crawler** (`PartyRpg.Kit`): one party with a continuous `PlacePose`
  (X, Y, Z, yaw, pitch) per place in a place graph (regions and interiors
  joined by entrance volumes). A space is a place; a move is a
  `MovementIntent` that the Engine's `ISpatialService.ProposeCharacterStep`
  resolves (collision, slopes, gravity), which is what `Propose` returning
  where the mover actually reached is for. Creatures are Engine actors that
  chase through `EvaluateNavigationStep`; line of sight is a segment cast
  (`CastSegment`). Its automap grid is presentation, not the world.
- **Underworld** (`AbyssRpg.Kit`): a party of one, its avatar in continuous Y-up world
  points over Engine voxel collision; actors with poses move by navigation
  steps, projectiles by ray casts, perception through
  `IPerceptionService.QueryVisibility`. Its ruleset keeps integer tiles and
  a Bresenham sight check, which a world can answer `InSight` with.

Both move continuously, once per fixed Engine step, and neither steps on a
grid, so a world for either one is an Engine-backed native domain that
replaces the default world: `Propose` forwards to the Engine's character
step, `InSight` to its cast or perception query, `Occupants` to the actors
in the space. The pitch, and Crawler's place graph links, are the parts the
contract doesn't carry yet.

## Module loading

`ModuleLoader.Load` reads the root manifest, finds search directories, scans
them for candidate modules, resolves one version per required ID (then any
added extensions, `ModuleSet.Extensions`, and what they require), orders the
set so each module follows what it requires, checks kind rules and then checks
every definition file. It reads files through a `ModuleSource`: module
directories, and Engine bundles and containers (`BundleModuleSource`). Given
the Engine content service (the CLI loads inside a tool-host call), the
search also opens every installed `.rpak` directly in a search directory, and
the module path may be one; the loader disposes what it opened once the set
is read. A container that doesn't open is named in "not found" messages. The
Game loads from its bundles and module library through the overload that
takes a root source and the available ones. Two copies of one module version
are ambiguous only when their content differs (`ModuleSource.SameContent`:
equal identities when both have one, otherwise the same kept files with the
same bytes, read only when a second copy exists). Files are
read in path order either way, so both see definitions in the same order.

A module's content identity is the Engine's bundle identity
(`ProductContentBundle.Identity`), which a bundle or container carries and
Tales only reads and compares. A module read from a directory or through a
reviewed overlay has none (`ModuleSource.Identity` is null); caches of what
was read from a source key on `ModuleSource.CacheKey` instead. A save made
from directories records no identity, so it loads in the Game against any
copy of the same version, and a save made from containers loads from
directories with only the identities left uncompared. Every problem becomes a `ModuleDiagnostic` with a rule
ID, module, file, JSON path and a message that says how to fix it. Loading
reports all problems it can find rather than stopping at the first.

Definition files are read and checked against their type as each module
loads. Once every manifest and file is clean, `RuleSetBuilder` checks the set
as a whole and produces the `RuleSet`; a file-level error stops that stage so
it doesn't reappear as every reference to the broken definition. Expressions
are compiled once there; `Evaluator` only evaluates them.

Dice use the Kernel's pure deterministic `ITalesRandom` (`DeterministicRandom.Shared`),
so `eval`, `character new`, `character level`, `sim combat`, `play` and the desktop
`RustyTales.Game` client all produce identical seeded rolls without needing an
Engine host callback.

## Combat

Tracks (hit points and any other pools) are ruleset definitions; `Creature`
holds each one's current value and, where the track doesn't compute its
maximum, the creature's own maximum. `Evaluator` resolves maxima, floors,
restore caps and starting values. Engine `Track` was considered and not used:
its maximum is a stored stat, while these are expressions.

`CombatRunner` owns one live fight between sides of `Combatant`s. It deploys each
side on the combat field, using the side's default edge or an encounter
event's `[x, y]` anchor. A field in `mode: "zones"` permits several creatures
to occupy one cell, making their distance 0; the ordinary grid keeps one
occupant per cell, reserved across all sides. Insufficient passable cells are
an encounter diagnostic rather than overlapping figures. It first rolls surprise, by side (reading the side's lead,
the member `surprise_lead` ranks highest, against the other side's) or by
creature (each creature against each enemy, so only some may be surprised),
unless the event forces `party` or `enemies` surprise for its configured
number of rounds.

Each round normally rolls initiative (by side or by creature, from the combat
definition). An `initiative_mode: "elective"` definition uses deterministic
popcorn order instead: the first listing member acts first, then the previous
actor chooses the next unacted member by the optional `initiative_score`
expression (highest score, listing order for ties), recording an
`initiative_choice` fact. With `"turns": "simultaneous"` there is no order of
turns (`CombatRunner.Plans.cs`, `RoundPlan.cs`): every turn starts at the
round's start and ends with it. The `RoundPlan` (saved with the fight) collects
`PlannedOrder`s while the clock is held, works out their moments once everyone is
ready, and lands them moment by moment: the clock moves to the moment, the
orders that are still possible are carried out in listing order with falls and
escapes held back (a fighter's second order after everyone's first), those are settled, and only then does the clock run what was
due there. Budgets are spent as orders are given; spells, pools and items as
they land. A creature's turn runs start-of-turn condition
operations, a flee rule when one matches, a skip if a condition prevents
actions, actions while the turn's budget (an expression, worked out at the
turn's start) lasts, then end-of-turn condition operations and durations. The
choice is a deterministic policy: the first use in the creature's list it can
afford and that has a target its `valid_target` accepts, aimed at the candidate
its `prefer` ranks highest, or by default the enemy with the least left on the
combat's track, the ally missing the most of it, or the first fallen ally.
Where a creature's uses carry a `score`, it scores every such option against
its target and takes the highest instead. An explicit `flee` operation has the
same escaped result as a matching flee rule. A side is fled when all its
members have escaped; the event receives that outcome through `on_flee`, and
may treat a round-limit draw as flee with `flee_on_draw`.

An action's check gives a tier; the action's operations for that tier run, then
its `always` operations. Defeated creatures take no turns; with the combat's
`downed_conditions`, they still run their conditions and count them down at
their place in the order, or at the round's end when they have none (initiative
rolled each round leaves them out). Reactions resolve where their triggers
happen: as a mover leaves a reach, before an action's check against the
reactor, after an operation wounds it, and after an enemy's operation fells an
ally. Every change is a `CombatFact`, with the dice that produced it and stable
combatant IDs beside display names.

The owner advances until a manual decision or the outcome. `Observe` copies
the current phase, actor, budgets, targets and legal choices without rolling.
`Submit` checks a typed action, movement, end-turn or optional-decision command
and resumes the same resolver. Rules decide costs, range, sight and targets;
offered paths carry their legal target IDs, and an explicit target/path pair is
checked before budget, position or random-price changes. The Game projects this
association so its controls offer paths for the selected target.
Controller preferences do not restrict a human's legal choices. A committed
spell price, random target limit and optional reaction or post-roll choice
retain their actual rolls. `Capture` and `Restore` carry that
continuation without repeating deployment, surprise or completed actions.

An action keeps how far it has got (which target, portion or swing, and which
stage comes next for it) in one place. A move does likewise, and so does the
start or end of a turn or round, with the conditions and hazards still to act.
Each moves on before doing anything that can wait for a player. A reaction or
post-roll choice throws out of the resolver with that progress kept; answering
it runs the chosen reaction and then the same resolver from there, so a fight
whose choices a player answers resolves exactly as an automatic one does. The
continuation has a format number, and a fight saved partway in another format
is refused, not converted.

The combat domain's `Fights` keeps one live `CombatRunner` between commands,
moving its keyed dice to each callback's Engine random service; it restores
from the continuation only after a save load or a step that failed partway.
`Run` is the automatic driver of this owner.

A fight acts on the campaign's own characters. Damage, conditions, spent pools and
casts, drained levels and used, broken or stolen items are theirs at once, so
nothing is copied back when it ends, and `character(id)` in a script is current.
A shape (`transform`) lies over the character's own scores and track maxima, which
the continuation keeps until it ends. The continuation holds a character's ID, never
its health or items.

A fight's enemies and summons are characters too. `CharacterMaker` makes each from
its definition, and `Fights` gives it a numbered ID (`tale.goblin.17`), adds it to the
campaign's characters and lists it in the pending fight's `created`. When the fight
ends, those leave the campaign, except summons given a time of their own
(`Fights.Staying`), who go back beside their summoner. Anyone whose time runs out
during the fight leaves it then. One that has a class or level without
having taken any acts at that level (`Character.ActsAs`): it uses the class's tables,
and doesn't have the class's actions.

Each time a fight is saved, `Fights` also keeps a copy of everyone in it and the party in
memory. A step that fails before the next save puts it back into the same characters
and removes whoever that step made; whatever was saved stands. On the map,
`SceneOperations` does the same for one list of operations, except for what stood
before time moved in it. `tales sim` gives every run its own copies.

Candidate construction evaluates spell prices without dice. A selected legal
spell commits a random price in its existing pending action choice; if the
price is unaffordable, that accepted selection publishes the result without
paying or casting. Later attempts use the same price. Automatic selection
continues to another use when a committed price cannot be paid.

Each character can retain a manual or automatic control preference in its
save data. A campaign applies that preference when the next fight starts;
otherwise the character's explicit authored default or the caller's party default
applies. Changing control during a fight changes the existing combatant and
does not restore spent budgets. Behavior profiles propose legal commands and
retain their committed plan state in the combat continuation. Optional CLI
traces record the actual proposals, their source paths and alternatives.

`tales sim combat` builds the sides from character files and an encounter
and runs the fight inside the Engine tool host; run k uses random scope
`tales.sim.<k>`, so any run repeats from its seed.

## Campaigns

`CampaignRunner` owns play: it takes one command at a time (`forward`,
`back`, `left`, `right`, `around`, `search [direction]`, `choose <n>`,
`buy <n>`, `sell <n>`, `equip <member> <item-id>`,
`unequip <member> <item-id>`, `move <from> <to>`, `discard <place>`,
`use <member> <item-id>`, `look`, `status`,
`level <member>`, `former <member> on|off`) and returns `PlayFact`s. Moving checks the edge on that side; entering a cell
runs its event if the facing and once-only rules allow. An event chain runs
until a menu or live combat waits for a choice, the chain ends, or the
adventure does. A combat event creates a `CombatRunner` and suspends the
chain. The pending event retains the combat continuation and participant
references; Game and CLI observe it or submit commands through
`runner.Fights`. Initial figure positions come from that initialized combat
owner. Only its terminal result grants rewards and
selects the event's outcome chain. A combat event can select its combat definition,
anchor both sides, force the surprised side, and route a flee outcome through
`on_flee` (including a round-limit draw when `flee_on_draw` is true). Felled
enemies' experience, and an experience event's, go to the party through `CharacterRules.Award`: shared among the
survivors or the whole party as the advancement's `experience_to` says,
taking levels that need no choice at once and leaving the rest for the
`level` command, whose choices `CharacterRules.AddExperience` takes all or
nothing. `CampaignRunner` gives command *n* a dice stream
scoped `tales.play.<n>` from the campaign's seed, which a save records with
the command count; that is what makes a resumed save roll as an unbroken run.

`ItemUse` (`Domains/Items/ItemUse.cs`) checks the selected active member and carried
item before evaluating an optional `$.use.duration_days` expression, consumes
one occurrence, and sends its `damage`, `heal`, `apply_condition` or
`remove_condition` operations through the existing scene operation path.
Pending combat, menu, shop, temple and training states, an ended campaign,
missing `use` data and equipped-only copies are refusals. A timed durable
condition stores its absolute expiry on `Character`; `Resting`
and `Trainer` advance the existing `ElapsedDays` and call
the same expiry cleanup. `CharacterFile` writes the map as
`condition_expiry_days`, and the `party` save section holds each party character's file.

`SpellRewards` handles `SpellsDomain`'s `spell_reward` event kind. For each named member, or every active member when omitted, it
uses ruleset castability, filters the existing known list, keeps the highest
level represented on an active class list and makes one Engine-backed draw
among that level. It adds the chosen definition to the ordinary `Spells` list;
an empty pool publishes a `SpellRewardFact` with no roll. Once-only behavior
comes from the authored trigger or variable path that reaches the event.

`Shop` (`Domains/Town/Shop.cs`) reads a shop's offers and existing variable values.
An optional `$.items[i].stock` variable is a nonnegative whole scalar count and
decrements after a successful buy. An optional `buying` object uses the
ruleset's `economy.sell_fraction` unless it supplies `fraction`, requires a
currency, treats an omitted `balance` as unlimited cash and an omitted
`max_value` as no value limit. `ShopFact` carries `Remaining`, buying currency
and maximum value to both CLI output and the Game projection.

A save is the JSON `SaveFile` writes. `tales play` keeps it in a file, or
with `--store <dir>` in a `SaveSlots` slot of that Engine persistence root;
the Game uses the same slots (scope `tales-saves`), so either loads the
other's saves. Pending combat saves include the active turn, budgets,
conditions, controller state and optional decision. Every campaign fight
uses Engine keyed random draws with its own persisted scope and draw index,
so manual and automatic control roll the same dice for the same seed, and
inspection, rejected choices and save/load do not restart the battle's random
sequence.

`SceneEvents` (`ScenesDomain`) resolves authored scene checks with `Evaluator.Check`
and `SceneOperations` applies the supported scene effects through `TrackOperations` and the
existing character/creature conversion. It publishes check, damage, healing
and condition facts; it owns no parallel hazard state. Scene conditions must
be durable and have no application/turn hooks, per-application values or
duration; declared condition defaults remain available. Consumable uses share
that durable condition owner and add their separate campaign-day expiry map.
The campaign authors
recovery and defeat routing. Campaign expression scopes expose the current
active count to `party_size()` rather than storing a second capacity value.

## Characters

[characters.md](characters.md) explains the model: what a character is, where someone is, parties, fights and leaving.

`CharacterRules` reads everything from data: the character-creation
definition's attribute order, roll and assignment, optional staged skill-point
budgets/base expressions, the race's adjustments, limits and classes, the
class's requirements and per-level `hp` expressions (which build the track
marked `from_levels`), and starting gold. A staged creation is a two-step
flow: the first command saves the actual rolled attributes and chosen
profession, then CLI or Game choices spend the evaluated profession and
personal budgets over the listed derived skills. Every other track starts at
its `start` or maximum. Levels come from the advancement
definition when there is one (experience by character, each level in a chosen
class) and otherwise from the class's own `xp` table; a class with no levels
left leaves the next level waiting for another class. Features fill the
grants of creation, the advancement and the class level in that order. A
character file stores its choices, its tracks' current values (and the level
track's maximum), each level's class, gain and features, staged creation's
evaluated choice values, durable condition expiries and the module IDs and
versions it was made under. Reading it needs each of those
modules loaded at a compatible version; extra modules, such as a campaign that
requires the ruleset, are fine. Ordinary derived values are never stored; the
sheet computes them, while staged creation keeps its evaluated first-stage
values so a later choice uses the same Engine rolls.

Candidate modules whose manifests have errors are skipped during resolution
and named in "not found" messages; their own errors are reported when they
are validated directly.

## Game lifecycle and data flow

The installed runtime loads the product assembly through its SDK-generated bind
entry point and constructs it with `ProductCreateContext`. The product opens
its UI stream through `IEngineContext.Ui`.

The product content root is `src/RustyTales.Game/Content/`, which ships only
shared framework shaders (`foliage_cards.wgsl`, `vdtm.wgsl`, `vdtm_lit.wgsl`,
`voxel_tones.wgsl`) and no built-in demo module bundles. `ModuleLibrary` opens
any product bundles (`Content.OpenBundle`), every container in the module
library (`InstalledModules.DefaultDirectory`), and any workspaces mounted via
`TALES_WORKSPACES` (`tales workspace launch` or `TALES_WORKSPACES=. rusty dev`),
for each listing or load and disposes them afterwards, so edited or newly
installed modules are seen on the next Refresh without a restart. A library
container that doesn't open becomes a note on the title screen.
A release (`rusty build --release`) carries only the product shaders in
`product.rpak`, keeping the loader clean and releases/web exports lean.

The product uses the Engine's `realtime` lifecycle at 60 steps a second, with
up to four steps of catch-up after a slow frame, so sprite animations move
between inputs. Nothing counts host steps: renderers advance by the world
seconds an update admits (area FX, prefabs, the fight, tactics) or, for what
moves while the world holds (the paperdoll, a vignette, the FX studio), by its
host seconds. Each step applies input, advances
animations, and republishes
only when something changed. Agent playtests can hold time with the Engine's
`action-driven` time mode. Input is the
`tales.command` intent with `tales.command.v1` payloads that the DOM
claims (`{ "action": ..., fields }`: refresh, open, roll, skills, equip, spells, memorise, drop,
begin, play, continue, combat-control, combat-action, combat-end-turn, combat-decide, save, load, quit, the player's options and keys ([the options menu](ui.md#the-options-menu))), plus digital intents mapped from keys: arrows and
WASD move and turn, X turns around, L looks, digits choose menu options.
Payloads come from the page, so `GameCommands` checks every field once and
turns a bad one into a note; a key intent acts on a key press or on a UI claim
with a positive value. Every rule decision is Core's. `GameSession` holds the screen (title, campaigntitle, party, play, combat), the loaded
module set, the party being rolled and the `CampaignRunner`. Opening a
campaign takes a `seed` from the payload or, without one, picks one from the
clock: roll *n* of character creation uses
scope `tales.character.<n>` and the game starts from the same seed, so a
session replays from it. Play commands are the same text commands `tales
play` scripts use.

The party screen exposes every available creation in `creations`, including
the authored attribute details, standard array, assignment order, and point-buy
base, budget and cost rows. Its score and priority controls submit those choices
through `GameCommands` to the existing `CreationRequest`; Core applies the method
and checks its constraints. The page retains only the player's unsent choices.
A staged
creation is rolled with `roll` first; the party member then carries its actual
attributes and `skillPoints` budgets/base values in the projection. The DOM
submits a second `skills` action with profession and personal allocations, and
`GameSession` sends that choice to `CharacterRules` before the character can
enter the campaign. The character file persists the pending first-stage values
and the committed allocation.

`SceneView` draws play and combat in the DOM's view panel: it anchors its
camera to `hero` (`CameraView.SetViewportAnchor`), the UI anchors the panel's
inside under the same name, and the Engine keeps the camera's views over that
element through resizes with no product code; the camera's own viewport (the
whole window) applies only until a page anchors it. The vertical field of view
holds, so a wider panel sees more to the sides. The combat camera frames the
field to the view's shape (`CombatScene.PoseFor`): straight on and 30 degrees
down, it stands as close as it can with every corner of the field, and
figures standing on it, inside 90% of the frame, aimed so the field sits in
the frame's middle. `SceneView` reads the `hero` rectangle through `CameraView.ReadViewportAnchor`
and the surface's CSS dimensions through `ReadSurface` on each combat update.
It fits again when the Engine's surface revision changes, including layout-only
changes, and publishes that camera change in the same update. A sprite's placement (an event
picture's) is within the camera's viewport. The area becomes one generated mesh: each wall, door or
secret door on a cell edge is a quad facing into that cell (back faces are not
drawn), and each cell has a floor and a ceiling, textured from the area's
wall set's regions or a plain material. The mesh is rebuilt only when the area
(or its module's content) changes. The camera stands at the party's cell
centre, half a cell up, at the facing's yaw (north is the Engine's zero yaw).
A picture covers the view while there is one: the latest event's
(`CampaignState.Picture`, until the party moves), else the cell's backdrop.
`PictureArt` makes any picture-slot asset a pixel-sized atlas sprite fitted
to the window (an image as one frame, a sheet with every frame) and plays a
sheet's first animation from the start each time a different picture shows. A cell's prop stands at the cell's centre as a
cylindrical billboard playing its idle animation; while its `hidden`
condition holds (`CampaignRunner.IsTrue` against the campaign variables) it is
published invisible. The area mesh and props are released only after a
publish has stopped showing them.

Sprites stand in the scene as cylindrical billboards (`SpriteArt`): the atlas
frames carry their world size (a world-sized sprite's quad is its frame
size), and the pivot is the anchor pixel's bottom edge. Art faces one way, and
a negative X scale on the published transform mirrors a figure to face the
other; the Engine refuses mirrored atlas UVs. Playback advances only during
an Engine update; in the `demand` lifecycle steps come only on input, so
animated sprites need the `realtime` lifecycle. The renderer shows a
playback's frame as of the latest published snapshot, so each update
`PlaybackFrames` advances the playbacks showing (picture, props, combat
figures) and the scene publishes the same snapshot again when a frame changed. Figures
are unpublished before their atlas and texture are released.

A figure sheet with a `"vdtm"` descriptor gets a `VdtmArt` (`SpriteArt.Vdtm`):
it loads the GPU-skinned `.vdtm.glb` mesh, calibrated 2D color/16-bit rest-depth
atlases and optional 3D fallback volume from the module's bundle once per asset
content, shading them through `src/RustyTales.Game/Content/vdtm.wgsl` (`MaterialShader.Skinned = true`).
Figures without a `"vdtm"` descriptor draw from their baked sprite sheet frames.
Textures are admitted from the module's bundle or container once per asset
content. `SceneLights` lights the scene (see [Lights, sky and renderer settings](#lights-sky-and-renderer-settings)).

When a campaign suspends at a fight, or a fight finishes inside one command
(every party member on automatic control), the session switches to the combat
screen. Both show Core's `CombatObservation`; a finished fight keeps its last
observation, carried on its `FightFact`, until the player continues.
Its projection exposes Core's active combatant, remaining budgets, legal
actions and pending optional decision. The player submits commands to that
same combat owner; enemies and party members using automatic control advance
through its automatic driver. Party members wait for manual choices by default.
The scene draws each combatant with the sprite its definition or class has a
`figure` for, under a camera straight on and 30 degrees down, framed to the
view (above); figures are spherical billboards so they stay upright under that
camera. Presentation consumes committed facts and never resolves a waiting
choice. Continue (a button, Enter or Space) returns to play once Core has
finished the fight and its outcome chain.
Campaign movement commands wait until then; saves include the pending fight.

Portraits and icons reach the panels as Engine UI images: `UiImages` opens an
asset's PNG from its module bundle once (`Ui.OpenImage`) and keeps the image for
the product's life. The projection carries any panel picture as one media
object beside the asset ID (`{ url, width, height, frame }`: a party member's
`portraitPicture`, the portrait chooser's `picture`, a combatant's
`iconPicture`, with a sheet's frame size and first animation), and the UI's
one `picture` function draws every kind, one ticker stepping the animated ones. The panels never see image bytes.

Audio goes through Engine audio (`GameAudio`), which the product host plays
natively. Each update it emits the sounds the latest play facts brought
(`MediaFact`) once each on the Sfx bus, keeps one looping voice on the Music
bus for the campaign's current music (replaced when it changes, stopped on
quit), and applies the session's music and sound volumes to their buses. A
clip is released only once its one-shot sounds have finished, as the Engine's
realization facts report.

Skins: the session lists the skins of installed assets modules
(`ModuleLibrary.Skins`) and keeps the player's pick with the module set it
came from; the projection's `skin` is that pick, else the open campaign's
`skin`, with its pictures as media objects from its own set.

After each update that changed something, and on `Start` and `Restart`, the
product shows the scene and publishes `rusty.tales.session`: the screen, status, notes,
campaigns, the party, and in play the position, the player-view map, the
waiting menu, the latest log lines, the event picture (a media object), the
music playing, grouped inventory with its `usable` flag, the packs (shared or
not, spaces, columns, the shared pack's cells and which member's inventory is
open), each member's slots, worn items, own pack, weight and the carried items
their classes refuse, and shop offers with `remaining` and buying limits. `SessionProjection` builds member `derived`
values from the existing evaluator only for definitions with
`show_on_sheet: true`. The member and shop overlays and the inventory panel send the same play command
strings (`use`, `move`, `discard`, `buy`, `sell`, `leave`); they disable gear
while a pending interaction owns commands and disable a buy at zero remaining
stock. The DOM renders the projection and holds no game state.

## Build and host

`Directory.Build.props` holds the shared compiler settings and pins one
immutable SDK/runtime pair. The `rusty` command installs it into its shared
cache (`rusty install`), supplies its package source to restores, and runs the
product on its runtime (`rusty dev`, which owns staging, watching, worker
replacement and serving). `rusty build` stages CoreCLR through
`StageRustyEngineCoreClrProduct`; `rusty build --aot` runs
`VerifyRustyEngineAot` for explicit fidelity/release checks. Generated
bindings and the bind entry point are ignored output. The `engine-pair`
workflow advances the pin only after the product builds and serves on the new
pair.

Before adding a mechanism, check the installed safe SDK and the owners above.
A missing Engine capability is an upstream request, not another local host,
transport, scheduler or renderer.
