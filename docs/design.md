# Rusty Tales design

Rusty Tales is a modular, data-and-TypeScript game framework and runtime built
on [Rusty Engine](https://github.com/FuzzySlipper/rusty-engine). Its richest
built-in suite is a classic Gold Box / Unlimited Adventures-style RPG layer
([grannypron/uaf](https://github.com/grannypron/uaf)), and its spatial,
simulation, scripting, and UI primitives also support non-RPG genres such as
first-person shooters, immersive sims, tactical games, and puzzle games. A
player runs a **campaign module** that is built on **ruleset** or **extension**
modules and dressed by one or more **asset modules** — each authored, validated,
and exported independently.

It is a downstream [Rusty Engine](https://github.com/FuzzySlipper/rusty-engine)
product. The Engine provides lifecycle, input, rendering, physics, spatial
queries, deterministic random, content bundles and containers, persistence, and
UI transport. Rusty Tales owns the module format, rules and script
interpretation, the campaign/world runtime, and the authoring CLI.

For RPG features and behavior, UA/Dungeon Craft is a reference rather than a
source of code or data formats, and not a ceiling on what genres modules can
build. If anything specific is adapted, record where it came from in the commit
and in the module's provenance.

## Audience and priorities

For the near and middle term, **the author is an agent**. An agent creates
modules by writing JSON definitions and bounded TypeScript scripts and checks
them with the `tales` CLI. It "plays" them through scripted, headless runs that
produce readable transcripts. The Engine product presents the same runtime to a
player; a visual editor comes later. Nothing built now should assume an editor,
and nothing should stand in its way.

In priority order:

1. A module format and script surface that an outside author (human or agent,
   with no PR access to Tales) can read, write, compose, and diff without help.
2. A CLI that explains the format (`tales schema`), validates modules with
   precise errors, evaluates rules, simulates combat, and plays campaigns from
   scripts.
3. A rules, world, and campaign runtime that the CLI and the Engine product both
   share.
4. Independent module export and cross-module references.
5. Presentation: 2D/3D/voxel/terrain/continuous views, figures, combat views,
   and customizable UI, which follow the runtime rather than lead it.

## Repository layout

| Path | Owns |
| --- | --- |
| `src/RustyTales.Kernel/` | Platform infrastructure: manifests, kinds, versions and resolution, the expression language, deterministic dice, grids, state stores, and the script engine. No game-genre or RPG type. |
| `src/RustyTales.Sdk/` | The domain contracts every domain registers against, and the `DomainRegistry`. |
| `src/RustyTales.Core/` | The built-in game runtime and RPG domain suite over the Kernel: definitions and their checks, module set loading, ruleset interpretation, characters, combat, tactics, systemic interactions, campaign/event runtime, saves, and built-in domains. No host and no UI. |
| `src/RustyTales.Inference/` | Opt-in, NativeAOT-clean local specialist inference client and managed loopback sidecar. Disabled by default; zero dependency from Kernel or Core. |
| `src/RustyTales.Game/` | The Engine `IEngineProduct`: opens module bundles, runs Core under Engine update and input, persists saves, publishes projections, and hosts Core-aware area/combat/FX renderers. |
| `src/RustyTales.Presentation/` | Core-free Engine presentation layer the Game composes: renderer contracts and registry, sprites, figures (billboard, VDTM, rigged glTF, directional stills, Parahuman), meshes, physics ragdolls, and the spatial backend. |
| `src/RustyTales.Cli/` | The `tales` authoring, workbench, and testing CLI over Core. |
| `src/RustyTales.Bake/`, `src/RustyTales.Baked/`, `src/RustyTales.Baked.Game/` | The build-time native module baking tool and generated baked domain/renderer lists (empty in a normal build; currently shelved in favor of Data + TS modules and promoting shared mechanisms into Tales C#). |
| `src/ui/` | DOM companion: the panels, skins, controls menu, and custom module UI around the Engine view, laid out for the window's shape. |
| `modules/` | First-party module sources, one directory per module. |
| `tests/` | Focused checks: module fixtures, expression cases, and golden play transcripts. |

This is the intended shape; [architecture.md](architecture.md) records what
exists. Planned work and its order are tracked as tasks in the
`rusty-goldbox` Den project, not in this document.

## Modules

A module is a directory with a `module.json` manifest and typed JSON
definition files. The directory layout is a convention for people and agents.
Meaning comes from the manifest and each file's declared type, not from paths.
Names must work on every platform a player uses, so no file or directory may
be named after a Windows device (`con`, `prn`, `aux`, `nul`, `com1`–`com9`,
`lpt1`–`lpt9`, with any extension): Windows can't create it, and the module
loses that file there (`module.file-name`).

```json
{
  "format": 1,
  "id": "classic",
  "kind": "ruleset",
  "version": "0.1.0",
  "title": "Classic first-edition rules",
  "requires": [],
  "provenance": "Game mechanics adapted from Open Game Content under the OGL 1.0a; see PROVENANCE.md"
}
```

Every field but `releases`, `scripts`, `native`, `options`, and `tales` is required and unknown fields are errors. IDs are lowercase
letters, digits and single hyphens, starting with a letter. Versions are
`MAJOR.MINOR.PATCH`. The optional `"tales"` field declares the minimum Rusty
Tales version required by the module (for example `"tales": "0.1.0"`, checked
at load time against `TalesVersion.Current`; Tales release tags use
`tales-vMAJOR.MINOR.PATCH`, distinct from module release tags
`<id>-vMAJOR.MINOR.PATCH`). `tales module validate` also stamps the compiling
Tales version into `scripts/out/compiled.json` so compiled scripts fail fast
when opened on an older Tales release. A `requires` entry is `{ "id": "classic", "version":
"^0.1.0" }`; ranges are an exact version, `^1.2.0` (same major; same minor
below 1.0.0), `~1.2.0` (same minor), space-separated comparators
(`>=1.0.0 <2.0.0`) or `*`.

The optional `releases` says where a module is published:
`"github:<owner>/<repo>"` (that repository's GitHub releases) or the https URL
of a `module-index.json`. A `requires` entry may carry its own `releases` for
a module published elsewhere. `tales module release` publishes a module as
its container plus a `module-index.json` listing its ID, version, kind,
requirements, the container's content identity and the SHA-256 of the
container file; `tales module get <source>` installs it and every
requirement not already present, looking for a requirement without
`releases` where its requirer came from. It hashes each download once and
refuses a file whose SHA-256 isn't the index's before moving it into the
library, then checks the opened container's identity against the index and
records each fetched module's source and versions in the library's
`sources.json`. `tales module updates` checks those sources
for newer versions and `--install` fetches them beside the installed ones;
`tales module remove <id>@<version>` drops one. Versions live side by side:
a new game resolves the newest version each range allows, while loading a
save pins every module it names to the exact version and content it was made
under whenever that copy is present.

The optional `native` names the module's own C# domain, kept in its
`native/` folder and baked into Tales at build time (see
[Module logic tiers](#module-logic-tiers)):

```json
"native": { "domain": "Volley.Native.VolleyDomain", "game": "Volley.Native.Game.VolleyRenderers", "sdk": "^0.1.0" }
```

Every other `.json` file in the module directory is a definition file: either a
single JSON object or a JSON array of definition objects, each with a `type`
field naming its definition type. Other files (media, `PROVENANCE.md`) are not
read as definitions, and neither is anything under `native/`.

A module's `source/` folder holds what made it but isn't part of what runs:
generation prompts and scripts, source paintings, rig workspaces, reference
sheets, with a `README.md` saying how to regenerate the runtime files from
them. Nothing under `source/` is read as a definition, and an asset may not
point into it (`asset.file`, `asset.puppet`); runtime files are exported
beside it (`sprites/`, `puppets/`). Build outputs that tools write inside it
are git-ignored.

Every module directory has a `.rusty-exclude` that leaves `source/**` and
`**/Thumbs.db` out of the module. It is the Engine's rule for a content
bundle: excluded files are not staged, don't trigger a `rusty dev` reload,
aren't packed into the module's container, and aren't part of its content
identity. Core applies the same rule (`BundleExclusions`) when it lists a
module directory and when `workspace build` stages it, so a directory and the
container packed from it hold the same files, and intermediates and tool
output (puppet builds and bakes) can stay under `source/` while the Game
runs. An asset may not point at an excluded file.

A module's **content identity** is its packed container's Engine identity,
read from the bundle or container; Tales never computes it. It is the same
for the same container on any machine, which is what a save pins and hosted
play matches. A module read from a directory has none, and a save made with
one records none. Where Tales must tell two copies of one module version
apart without identities (a directory beside its installed container, or a
reviewed overlay), it compares their kept files and bytes, which happens only
when there are two copies.

### Kinds

| Kind | Contains | May require |
| --- | --- | --- |
| `ruleset` | Attributes, derived values, races, classes and level tables, checks, conditions, item types, spells and abilities, creatures, the combat procedure and character creation | assets modules only; usually nothing |
| `extension` | Additions to a ruleset (classes, spells, creatures) and declared patches to its definitions (house rules) | exactly one ruleset, plus extensions and assets |
| `assets` | Logical asset IDs mapped to media files (images, frame sheets, WebM videos and audio), used for wall sets, backdrops, portraits, icons, figures, event pictures/cutscenes, sounds and music | other assets modules only |
| `campaign` | Areas, maps, events, encounters, characters, shops, variables, the starting party rules and the start location | exactly one ruleset, one or more assets modules, any extensions |

No module may require a campaign, and a resolved module set contains at most
one ruleset. A kind tells the validator what is allowed. It does not
create a different loader.

A set is a module plus what it requires, and may also take **added
extensions**: extension modules nothing in it requires, such as a user's own
class book for a ruleset, which load after the module (`--extension <id>` in
the CLI; a checkbox per installed extension built on a campaign's ruleset in
the Game). They resolve like requirements, and their ruleset must be the
set's. Character files stamp every module of the set they were made under and
saves record the added extensions, so loading either without them is refused
with the IDs to add. A character file read on its own also refuses a module
version outside the caret range of the one it names; inside a save, the
save's own module check decides (see Saves). A class can carry its own `starting` balance map, so an added
class needs no patch to the ruleset's character creation.

### Identity and references

- Each definition has an ID that is local to its module (`fighter`), with
  the definition type known from where it's used.
- Another module's definition is referenced as `module:id` (`classic:fighter`).
  A module may reference only modules it lists in `requires`. Transitive
  dependencies can't be referenced: a campaign that names `classic:` must
  require `classic` itself.
- `requires` entries take an ID and a version range. The resolver picks one
  version per ID: breadth-first from the module being loaded, each ID gets the
  highest available version that satisfies the ranges known when it is first
  required. A later range that excludes it is a conflict error; the resolver
  does not backtrack. Requirement cycles are errors.
- Required modules are found in search directories: `--modules <dir>`
  arguments together with the `modules` list of the nearest `tales.json`
  (paths relative to it), or, with neither, the module's sibling directories.
  A search directory may itself be a module or contain module directories.
  Directories have no precedence: the same ID and version in two of them is an
  error.
- Load order is dependency order. Two modules defining the same qualified ID
  is impossible by construction. Changing another module's definition takes an
  explicit `patch` entry (`"type": "patch"`, `"target_type"`, `"target": "module:id"`,
  `"set": { ... }`) in an `extension` or `campaign`. A patch replaces top-level
  fields (or removes an optional field when set to `null`) in module load order,
  and validation reports every patch it applied.
- Any non-patch definition may declare `"extends": "id"` or `"extends": "module:id"`
  to inherit top-level fields from another visible definition of the same type,
  overriding any fields it lists and removing optional inherited fields by
  setting them to `null`. Inherited and patched fields keep their authoring
  module for unqualified references and table lookups, and patch errors point
  back to the patch file and `$.set.<field>`.
- Multi-step conversations and town hubs may be written as compact
  `"type": "scene"` definitions (`start`, `nodes`, optional `speaker` and
  `picture`), with inline `branch`, `say`, `set`/`give`/`take`/`open`/`xp`/`treasure`,
  `choices` (with inline choice responses/effects), `check`, `combat`, `teleport`,
  and external `event` handoffs. Scenes lower deterministically into standard
  `event` definitions under their own ID during loading, statically checking
  reachability, unguarded menus, and non-pausing loops while mapping every
  diagnostic back to the exact scene JSON path.
- Asset references are logical IDs (`stonecrypt:stone_wall`), never file
  paths. Swapping one art module for another works as long as the new one
  provides the same IDs. `tales module validate` lists any that are missing.
- An asset says what its file is, its **media**: `audio` (Ogg Vorbis or Opus,
  WAV or FLAC, the formats the Engine decodes; validation reads each header),
  `video` (WebM `.webm`, the format the Engine video service plays; validation
  checks the `.webm` extension and EBML `webm` DocType header, with an optional
  `fallback` image or sheet shown where video cannot play and after a cutscene
  ends), an `image` (optionally with named pixel `regions`) or a `sheet` of equal frames (any frame size and
  count) with optional named animations (frames and fps, looping or once),
  and, to stand in the world, the way it faces, the pixel it stands on and its
  height in cells. Image files are 8-bit RGBA PNGs, the format the Engine
  renderer admits, and validation reads each header to check that. A
  reference names the **slot** it fills, and the slot decides which media fit
  (`Media` in Core, `tales schema media`): a `picture` (a cell's backdrop, a
  portrait, an icon, and every new place that shows a picture) takes any
  visual media; a `figure` takes a sheet that can stand; a `wall_set` takes an
  image with wall and door regions; `sound` and `music` take audio. So a new media type is added once and
  every slot that accepts it takes it, and the Game draws each with one
  presenter. Optional `tags` (such as `portrait`) tell pickers what art is
  meant for without limiting where it can be used. A `figure` definition (in a
  campaign or extension, since rulesets carry no art) says which sheet draws a
  character or a class, and optionally the picture that lists it. A character
  may have a portrait, chosen at creation and kept in its file and saves.
- **Wardrobes.** A figure sheet whose puppet is a puppet-studio wardrobe (one
  base body rig holding swappable outfit and head layers) declares its
  choices: `"wardrobe": { "outfit": [...], "head": [...] }`, where wearing a
  param's nth choice sets that puppet param to n and 0 is the puppet's own.
  A character's `look` names the sheet it is drawn with instead of its class
  figure's (a body type) and its own choices (a head). An item `figure` gives
  `wears` instead of a sprite: the choices the item puts on whoever has it
  equipped, in place of the look's (the first such item in the equipment wins
  a param). Choices are names, so one item dresses every body type that
  declares the choice. Core resolves this (`CharacterFigure`); the Game holds
  the resulting params on each party member's combat puppet, and equipping
  something else changes the figure at the next fight. Bodies don't share
  pieces: each body type has its own wardrobe, painted alongside the others
  so an item looks the same on all of them.
- **Packs and slots.** A campaign's `inventory` says whether the party
  carries one shared pack or one each, and how many grid spaces a pack has
  (24 by default, in rows of 6); player moves and purchases need a free space,
  while items an event gives are never lost (they fill spaces past the last).
  A ruleset's `slot` definitions name where equipped items go and the item
  kinds each takes (two rings are one slot with `count: 2`). The equipment
  list stays the record of what is worn: each item sits in the first slot that
  takes its kind with room, in list order, so moving an item to a later slot
  of its kind while an earlier one is free isn't possible. A set without
  slots equips any number of items, as before. The Game's inventory panel
  draws the open member's dressed figure (the paperdoll) between the slots,
  and each item with its figure's `icon` (an item figure gives `wears`, an
  `icon` or both; items without one show their initials).
- Visual assets may declare `sampling: "linear"` for smoothly scaled
  illustrations; omitted sampling or `"nearest"` preserves pixel-art edges.
  The same policy follows the asset through Engine textures and DOM pictures,
  including sheet frames. Linear cropped regions and frames use half-pixel
  isolation. A one-pixel cropped axis cannot be inset by half a pixel without
  collapsing to a degenerate UV rectangle (which the Engine warns on) or
  bleeding into neighboring texels, so validation directs the author to nearest
  sampling or a wider crop. Whole images retain their ordinary dimensions; this
  restriction applies only to that cropped-axis case.

### Rules as data

A ruleset has to express both AD&D-style descending AC/THAC0 and 3.5e-style
ascending AC and bonus stacking without new code. A ruleset is therefore data
plus a small **expression language**:

- arithmetic (including `%` remainder), comparisons, boolean logic,
  `if`/`then`/`else`, `min`/`max`/`floor`, and dice (`2d6+1`, `1d20`);
- reads of the evaluation context (`self.str`, `target.ac`, `self.level`,
  `target.condition.prone`, `self.tag.undead`, `target.tag.dragon`, `item.tag.evil`,
  `self.rolled.attack` (how often the creature has
  rolled that check since its latest turn began), `campaign.var.gate_open`, in a class's modifiers
  `class.level`, and in a check made during another check `outer.margin`) and
  table lookups (`table(thac0, self.class, self.level)`);
- no assignment, loops, user-defined functions or side effects. Expressions
  are type-checked when a module loads, so an unknown stat or table fails
  validation, not play.

Stats are the ruleset's **attributes** (rolled scores) and **derived values**
(expressions over other stats, with inferred types), plus the built-ins
`level`, `class` and `race`. **Tracks** are the pools that go down and up in
play (hit points, fatigue, magic points, a dying value): each has a maximum
(an expression, or one the creature brings), an optional floor, restore cap
and starting value, and is read as `self.<id>` and `self.max_<id>`. No pool is
built in; a ruleset declares its own, and one may be built from class level
gains. Stat IDs form one namespace across the module
set. **Tags** (`tags: [...]`) are optional lowercase identifier labels on
characters, items, races, classes, features and conditions; a character's tags are
its own (its definition's, as changed in play) and those of its race, active classes,
features, conditions and equipped items (`self.tag.<tag>` / `target.tag.<tag>`), and equipment rules or
item counters test an item's tags with `item.tag.<tag>`. **Modifiers** from
characters, races, classes, features, conditions and equipped items add to a stat,
a track maximum or a check's roll, or adjust incoming typed damage
(`damage_type`, or `"all"`) via flat `value` adjustments and multiplicative
`multiplier` factors (such as `0.5` resistance, `0` immunity, or `2`
vulnerability, rounded down); a check or `damage_type` modifier with `against`
applies only when its expression, which may read the target/attacker, holds (+2
against a shaken foe, or half damage from dragons). A **check** compares a roll,
plus its modifiers, with a target. A **character** definition describes anyone:
a rat, a guard, a companion (see [Characters](#characters)). Attributes may declare a `default`
for creatures that have none.

#### Characters

[characters.md](characters.md) is an overview of the model, with one person followed from start to end.

There is one definition type for anyone, `character`: a rat, a shopkeeper, a
companion, the wolf a druid turns into. What sets them apart is which parts
they have. Only `name` is required. Identity is at the top (`race`, `age`,
`tags`, `traits`, `portrait`, `look`, `modifiers`), and the rest is in blocks:

| Block | Holds | Without it |
| --- | --- | --- |
| `vitals` | `tracks`, each an expression for the maximum or `{ "current", "max" }`; conditions | can't fight or join the party |
| `stats` | attributes and derived values, as numbers or expressions | the ruleset's defaults |
| `progression` | creation, levels, experience, skills | doesn't advance |
| `belongings` | `equipment`, `pack`, `balances` | carries nothing |
| `faction` | `id`, whose side it is on wherever it goes; `attitudes` of its own | has the faction of the body it is in, or the party's |
| `spells` | known, memorised, prepared | knows no spells |
| `combat` | `acts_as` (the class and level whose tables it uses), `actions`, `reactions`, `spells`, `behavior`, `control`, `partner`, `loot_table`, `xp` | has only the actions its class and gear give |

An encounter's member, a body's member, a recruit, a starting party member and
a script's `create_character` all name such a definition, and each makes the
same thing: a character of the campaign, which starts as its definition says
and from then on is its own. Dice in a definition are rolled when the character
is made. `extends` and `patch` reach into a block field by field, so changing
`combat.xp` keeps the inherited actions.

**Where a character is.** Everyone in a campaign is in one place or none. A
member of the player's party is where the party is, a member of a tactics body
is where that body stands or lies, and anyone else has a position of their own:
an area, a cell (an exact point in a continuous area) and a facing. One lookup
answers for all of them, so targeting, fire and other stimuli, a script's
`character(id).position` and `characters({ area })` agree. Someone on no map
can't be reached by what happens on one.

A definition with a `position` block (`area`, and `at`, `entry` or `pos`) is
someone who lives there: the campaign starts with that one character, whose ID
is `<module>.<id>`, and an older save meets those its modules have added since.
`set_position`, an event kind and a script operation, places anyone outside the
player's party or takes them off the map with null, and changes nothing else
about them. Whoever leaves a tactics body has left it for good: nobody is made
to fill that place, and an authored body everyone has left isn't placed again.

A character is **down** while its combat's `defeated` rule holds, and gets up
when healing ends that. It is **dead** once the combat's `dead` rule has held or
a `kill` operation ran, whatever its tracks say after: healing and rest do
nothing until a `revive` operation. Every combat says when someone is dead, or
`"never"`. `character.down` and `character.died` are raised once for each fall,
with the character's ID; a turn-based fight raises them as the turn ends
([migrations/down-and-dead.md](migrations/down-and-dead.md)).

A **party** is some characters who belong together: the player's, a wolf pack, a
merchant's crew. A `party` definition starts with the campaign, and a script
makes others with `create_party`. A character is in at most one, and joins and
leaves by the same operations whoever's it is. A party that travels `together`
has one position for everyone in it, and follows its definition's `route` as the
calendar passes; otherwise each member stands by themselves. Its dead are carried
as members who can't act, or stay where they fell. What it holds in common is its
stash and money. When it meets the player to talk, its leader speaks; when it
fights, its members fight as themselves and are afterwards as the fight left
them. The player's party differs only in what the player needs of it: a size
limit, commands, and a defeat that a `party.defeat` hook may turn into waking
somewhere else at a cost. A campaign can also have one `player` character and no
party ([migrations/any-group-is-a-party.md](migrations/any-group-is-a-party.md)).

A **temporary** character is an ordinary one whose time runs out. Its
`temporary` block says how long it stays (`lasts_ms`) and whether what it has
drops or vanishes when it goes; `set_temporary` changes that, and binds it to
someone. `summon` makes characters bound to whoever acts, in a fight or out of
one: they stand beside the summoner, follow them, and join their fights. A
bound character's time is game time, so it runs out in a fight, during a rest
or far from the player alike. `behavior.movement` `"follow"` and
`set_behavior`'s `follow` have anyone walk after someone, into other areas too.

Whoever leaves the campaign for good goes one way: `character.removed` is
raised while they can still be read and their things moved, then what they
have is put down or goes with them, and nothing about them is kept. Dead
characters stay, on no map, if they are someone in particular: written in a
module, made with a key, or once in the player's party. One of a number, such
as the third wolf of a pack, is removed with its body. `keep` on the character
says otherwise
([migrations/temporary-characters-and-crafting.md](migrations/temporary-characters-and-crafting.md)).

How one character feels about another is an **attitude**: `hostile`, `neutral`
or `friendly`. It goes one way, so a wolf can hunt a porter who isn't its enemy.
The first of these decides: the character's own attitude to the other, to the
party the other is in, or to their faction; friendly, within one party; what its
faction says of theirs (`tactics.factions`). `set_attitude` gives it one of its
own, saved with it. An attitude decides whom a creature that chooses for itself
goes after, on the map and in a turn-based fight, and whom its foes-only actions
hit. A player can still attack anyone: by name, or with the crosshair on them. An
attack on the map makes the victim hostile to the attacker, unless it has an
attitude of its own to them ([migrations/attitudes.md](migrations/attitudes.md)).

A corpse is the character. What it carried, and what its `loot_table` gives, is
in its own pack, gear and purse, so looting moves the real item and someone
revived has only what was left. Where no body is left to search, a won fight
gives the party what the defeated had in their packs and purses with the loot,
so a thief's loot comes back; what they wore goes with them.

A derived definition may set `show_on_sheet: true` to include its evaluated
name and value in the ordinary member sheet. The Game projection computes
these values from the ruleset and character each time; the flag is data that
controls the readout, not a named-stat list in product code. An omitted flag
keeps the derived value available to rules and out of the sheet.

A character records the class it took at each level and what the level track
gained, so it can hold levels in several classes: `self.level` is the total
and `self.class` the first class. Without an **advancement** definition each
class has its own experience table and a character keeps its one class
(first-edition style). An advancement with experience by character gives one
table for total level, and each new level goes to a class the player picks,
checked against the race and the class's requirements (3.5e style). A class's `equipment` expression (reading `item.id`, `item.kind`,
`item.weight` and `item.cost`) says what its members may equip, checked when
an item is equipped and when a character file loads; a race's
`multiclass_equipment` says whether a multi-classed character needs every
class to allow an item or any one. What works with the gear is a separate
question: `equipped(x)` counts the equipped items `x` holds for, so an
action's `available`, a reaction's `when` or a feature's modifier can need a
shield or forbid heavy armour. A class's
modifiers read `class.level`, the creature's level in that class, so
per-class progressions such as base attack and base saves add up across
classes. With experience **split** (first-edition multi-classing), a
character may start with several classes its race's `multiclasses` allow;
experience is divided evenly between them, each advances on its own table,
and expressions take the best table with `class_min(...)` and divide hit
points by `self.classes`. Under split experience a `class_change` expression
allows dual-classing: the old classes stop, and their modifiers and actions
wait until the new class passes them (`self.former_level`). A class level's
`hp` is rolled once and kept; its optional
`hp_bonus` is added as the character is now, so a constitution-style change
moves every level's hit points (3.5e), while rulesets without it keep each
level's gain as rolled (first edition).

Anyone with `progression` advances by the same rules: a wolf that wins fights
for its pack takes levels like a party member. Only the player's characters
wait for someone to choose, to train or to rest. Everyone else takes a level
as soon as they have the experience, and `progression.plan` in their definition
says what they pick at the levels that offer a choice. Module validation goes
through the levels of everyone who can earn them outside the player's hands and
reports the first one whose choice isn't planned. When such a character joins
the player's party, the player chooses from then on.

A roll creation may give some attributes their own roll (`attribute_rolls`,
SIZ at 2d6 + 6). A combat's `rolled` says whether `self.rolled.<check>` counts
since the creature's turn (a multiple attack penalty) or the round (a penalty
for each defence after the first).

Races and classes are optional. A ruleset without any (Fate) makes characters
from creation alone, with one classless level holding its choices and no
levels to gain. In a ruleset that has them, only character creation asks for
them: a character written as data may leave out `race`, and may leave out `levels` or the class of
every level, so one ruleset can hold a level 3 fighter and a wolf with no
class. A character's levels all have a class or all have none. `self.class`
and `self.race` read `""` for a character without one. A partial `--priority` ranks only the top attributes; the rest
take the remaining values in the creation's order.

What a character chooses beyond race and class is a **feature**: a
background, heritage, feat, class feature or ability increase, each with a
`kind` in the ruleset's own words, optional requirements (an expression read
as the character is with the level that grants it), modifiers and actions.
Choices are **grants** of a kind: character creation grants some to every new
character (a background and a heritage), the advancement grants others at
character levels its `when` expression picks (a feat every third level), and
a class level grants its own (bonus feats). The player names features in
order and each grant takes the next of its kind; each level records the
features chosen at it. A repeatable feature with an attribute modifier is an
ability increase. A grant may accept several kinds (a general feat slot that
also takes combat feats, while a warrior's bonus feat takes only combat
feats). A modifier can also raise a track's maximum (toughness). A race may
leave out its class list to allow any class, so an ancestry-and-class ruleset
needs no per-race patches when an extension adds a class. The advancement can
also grant **level boosts** (four attributes at set levels), each raising a
score by an amount its table gives for the current score. A character file
records the creation it was made with and each level's features and boosts;
loading it replays the levels from the scores before any level boost and
refuses a choice no level granted, a requirement missed at the level it was
taken, or a wrong number of boosts. When a level raises a track's maximum
(its gain, a toughness feat, a boosted stat), the current value rises with it.

An **advancement** may select another procedure instead of experience levels.
`kind: "milestone"` gives a campaign or `tales character milestone` hook for
ruleset-owned skill raises, skill swaps and feature choices. `kind:
"improvement"` declares one check and gain expression (with an optional `max`
stat ceiling) for each improvable skill. By default (`immediate: false`),
successful skill checks mark a party character once per adventure and
`tales character improve` or an `improve` campaign event rolls those checks.
Opt-in `improvement.immediate: true` evaluates and applies the improvement
check immediately on every skill use (emitting `SkillImprovedFact` /
`CombatSkillImprovedFact`), optional `improvement.on_failure: true` lets failed
attempts practice the skill too (classic practice-by-doing), and optional
`spell.skill` practices a skill whenever a spell is cast. The persistent
`stat_bonuses`, `skill_marks` and `milestone_features` fields in a character file
preserve these choices between commands and saves. An experience advancement
remains the default when the legacy `experience` field is present.

A **character-creation** definition makes attribute scores by one method:
rolled (in order or arranged by the player's priority), a fixed array the
player arranges, point buy (a base, a budget and a table of each score's
cost), or boosts. Under boosts every attribute starts at a base, and the race,
the features creation grants (a background), the class and the creation
definition each list boosts, fixed or a choice among attributes, that raise
one attribute by the creation's boost; one source never boosts the same
attribute twice. A creation may then declare a staged `skill_points` step with
profession and personal budget expressions and a map of derived-skill base
expressions. After the attributes and profession features are known, the CLI
and Game show those actual values and accept separate point allocations;
profession points are accepted only for skills listed by the chosen profession,
while personal points may use any listed skill. The evaluated budgets, base
values and profession eligibility are saved with a pending draft, then the
committed allocation and resulting stat bonus are saved with the character. A ruleset may offer
several creation definitions and mark one the default.

A character-creation definition may also name a **lifepath** definition. It
describes term careers as data: qualification, survival, optional commission
and advancement, reenlistment, configured dice and skill-table rolls, ageing
changes and mustering-out cash or material benefits. `tales character new`
and the Game party command supply career, table and benefit choices; a single
table or benefit choice repeats when the selected policy needs more rolls, and
explicit sequences remain available. Every throw uses the Engine-backed dice
stream and a character file records its age, choices, roll
totals, results and whether a failed term ended the career. The procedure
raises existing attributes or stat bonuses, balances and equipment, so it does
not introduce a second character progression owner.

A condition may declare **values** with defaults (`{ "amount": 5 }`) that
`apply_condition` sets when it applies the condition ("ongoing 5"); its
modifiers and its start- and end-of-turn operations read them as
`condition.amount`, so a save that ends the condition is an end-of-turn check.
A party member's conditions keep their values and timers when an encounter
fight ends or the game is saved during it. `rounds` sets a timer on the game
clock, at the combat's `round_seconds` each, in a fight or out of one. While
the holder takes turns in a fight, those turns are counted instead, so
"1 round" covers its next turn whatever the initiative order. A condition
applied without `rounds` lasts until something removes it.

Outside a fight nobody takes turns, so a condition with `each_turn` or
`end_of_turn` must say what happens there, unless it also has `each_step` or
`each_action_turn` (`condition.outside-combat`). `"outside_combat": "end"`
removes it when the fight ends. `"continue"` runs its turn effects on the game
clock, once per `round_seconds`, until it ends; it may then also be applied
outside a fight, so its operations must be ones that run there.

A carried item may instead declare a `use` object for campaign-time
consumption. Its operations use the existing `damage`, `heal`,
`apply_condition` and `remove_condition` vocabulary, and `duration_days` is an
optional number expression for an applied durable condition:

```json
{
  "type": "item", "id": "healing_draught", "name": "Healing draught",
  "kind": "consumable", "cost": 5, "currency": "gold", "weight": 1,
  "use": { "operations": [{ "op": "heal", "track": "hit_points", "amount": "1d8 + 1" }] }
}
```

`use <member> <item-id>` addresses a one-based active party member and a local
or qualified item ID. It consumes one carried copy and runs the item
operations outside combat and outside a pending menu, shop, temple or
training interaction; equipped copies are not carried consumables. The
duration expression is evaluated once on use in the selected member's
`self`, campaign and area scope. It is fictional campaign time: `ElapsedDays`
advances through authored rest and training, and the resulting absolute day
is saved in the character's optional `condition_expiry_days` map. Consumable
conditions remain ordinary durable conditions; one that ends with a fight is
invalid in this path. Validation and runtime expression failures identify
paths such as `$.use.operations[0].track`, `$.use.operations[0].condition`
and `$.use.duration_days`.

An item definition may also declare per-copy **instance state**, **curses**,
**charges/decay**, and **in-combat use**:

- `unknown_name`: text shown instead of `name` when a copy is unidentified
  (for example, loot from a `treasure` or `give` event with
  `"unidentified": true`). Unidentified copies hide their true effects, charges
  and `combat_use` until identified via a class's `identify` check
  (`identify <member> [place]`), a shop with `identify_fraction`
  (`identify <n>`), or an `identify` operation in a temple, spell, item or
  scene effect.
- `cursed`: when `true`, newly created copies start cursed. Equipped cursed
  copies refuse `unequip`, `move`, slot swaps, `discard` and `sell` until
  uncursed via a shop with `uncurse_fraction` (`uncurse <n>`) or an `uncurse`
  operation in a temple, spell, item or scene effect.
- `charges`, `decay_chance` and `decay_to`: track remaining uses on each copy
  (or roll a deterministic decay probability `0..1` per use) for `use` and
  `combat_use` items. When depleted, the copy is removed or replaced with
  `decay_to` (for example, a staff that casts a spell and decays into a plain
  staff).
- `combat_use`: `{ "spell": "<id>" }` or `{ "action": <use> }`, exposing an
  identified carried or equipped copy as an action choice in combat (both
  automatic and manual live combat) without spending the user's own spell
  slots. Item consumption, charges and decay happen to the item where it is
  worn or carried, in a personal pack or the shared one.

A ruleset declares further per-copy state with `item_state` definitions
(an ID, a `value_type` of number, boolean or text, and an `initial` value), and
an item carries the ones its `state` map lists, each with its value for a new
copy: `"state": { "loaded": "false", "fuel": "600" }`. A copy's state is one
set of keys: the built-in `identified` (carried with `unknown_name`), `cursed`
(with `cursed`) and `charges` (with `charges`), and the declared ones it
carries. Expressions read it as `item.state.<key>` wherever they may read
`item` (equipment rules, `equipped()`, `carried()`, and an item's own `use`
and `each_step` operations); the key is checked at load against the declared
ones and typed by them, and an item that doesn't carry a key reads its
`initial` value. The `set_item_state` operation (`state`, `value`) sets a key
on the copy an item's `use` or `each_step` operations run for. Per-copy state
that is not one scalar (a loaded magazine's contents, an enchantment with its
own deadline) has no declared form yet.

Per-copy state is saved compactly in `equipment`, `pack`, campaign
`inventory`, floor items and stored vault items: a copy whose every key holds
its item's start value is written as its item ID, and any other copy as
`{ "item": id, "state": { key: value } }` with the keys that differ.

A combat definition may put its fights on a **field**: a grid of cells with
a distance metric (diagonal steps counting 1, or only straight steps). The
sides start at opposite edges; an action's `range` limits its targets to that
many cells, `combat.distance`, `combat.nearest` and `combat.allies_near` (allies flanking a target) read how far apart
creatures are and `combat.sight` whether one sees the other, and the `move`
operation steps the actor toward its target (until `within` range and in
sight, so a caster stops at casting range) or away from it (until `beyond`
a distance) through free cells, so movement costs whatever budget the moving
action costs. The field declares kinds of **terrain** by one-character keys
(impassable, costing more movement to enter, blocking sight) and an
encounter lays them out as rows of text, so the same field can be a corridor
or a pillared hall. Movement takes the cheapest way round obstacles; an
action with a `range` also needs line of sight, while one without (moving
toward an enemy) doesn't. An action's `check_bonus` (and a check
operation's `bonus`) adjust its roll for range or a charge. A move may be a
careful withdrawal (`provokes: false`) that sets off no parting blows, and a
fleeing creature (`escape`) that runs out of room at the field's edge leaves
the fight, out but not felled. In the Game, terrain stands on the field as
the sprite a `figure` gives its key (rulesets carry no art), or as a plain
block or slab. Creatures have no facing: Gold Box fights didn't
turn on it, and a rule about flanking or rear attacks can read positions.
Without a field everyone is in reach, unless the combat sets `board_width`:
then the sides stand on boards facing each other, and an action with `cast`
reaches only along a line its own side doesn't block (see Runtime).

A field with `mode: "zones"` keeps the same cell and distance model but lets
several creatures share one cell: that is a zone, and creatures in one zone
have distance 0. A move between zone cells remains an operation owned by an
action, so a ruleset can combine movement with its action budget.

An encounter event can override the field's default deployment with
`party_start` and `enemies_start` `[x, y]` anchors; each side's members deploy
from its anchor in deterministic distance, row and column order. It can also
set `surprise` to `party` or `enemies` and optionally `surprise_rounds` to
force the opening surprise instead of rolling the combat definition's rule.
The event validator checks that these coordinates belong to the combat field.

Combat normally rolls the initiative fields (`initiative`, `initiative_by`,
`initiative_order` and `initiative_each`). A definition may instead set
`initiative_mode: "elective"` for Fate-style popcorn order: the first actor is
the first unacted creature in listing order, and each later actor chooses the
next unacted creature. Headless runs use the optional `initiative_score`
expression with the current actor as `self` and each candidate as `target`,
choosing the highest score and retaining listing order for ties. The choice is
recorded as an `initiative_choice` combat fact, so a transcript exposes the
policy's result.

**Simultaneous turns.** With `"turns": "simultaneous"` nobody waits for a turn.
The clock holds while every fighter is given orders, and then the round passes
at once, `round_seconds` long, with each order landing at its own moment: the
action's `lands_at`, in hundredths of the round (50 when it says nothing). The
rules that make this fair and repeatable:

- Whoever is at the keyboard may order their fighters in any sequence, and take
  orders back until the last one is ready. The sequence never changes the
  result, and neither does a save made while planning. Fighters who choose for
  themselves do so last, from the same starting position.
- Everything that lands at one moment lands before anyone falls to it, so two
  equally fast killing blows both kill. Whether an order is possible is asked
  once for the whole moment, before any of it is carried out. A fighter with
  two orders due then carries out both, even if killed or stunned by another's
  at that moment. Reactions happen inside the order they answer.
- What the clock had due at that moment (a poison's pulse, a timer) comes after
  the orders of the moment. What was due earlier has already happened, and may
  have stopped them.
- An order that has become impossible (its target gone, its fighter down or
  stunned) is lost and reported as `order_lost`, unless it was given with
  another to fall back on.
- A fight in which everyone falls is lost for the party. The round it ends in
  still passes whole.

Fights on the map take the turns and the round length of the ruleset's first
combat, so they are planned the same way there (see Runtime).

A combat can declare `flee` rules that test at the start of a creature's turn,
and an action can use the `flee` operation. Escaping marks the creature out of
the fight without treating it as felled; when every member of a side has
escaped, the event is a `flee` outcome. Its `on_flee` branch handles that
outcome, and `flee_on_draw` optionally treats a round-limit draw as the same
branch. Other combat outcomes keep their existing `on_win`, `on_lose` and
`on_draw` routing.

**Reactions** happen out of turn: a reaction names a trigger (an enemy
leaving its reach, an enemy's action about to resolve against it, an
enemy's operation wounding it, or an enemy felling one of its allies), spends a combat budget (usually a `reaction`
budget refilled each turn) and resolves its use against whoever triggered it.
Classes, characters and features list the reactions they give. A `targeted`
reaction is an interrupt: it resolves before the action's check (a raised
shield), and an attacker it defeats doesn't act. Reactions don't set off
further reactions, except that a reaction marked `counter` may answer an
enemy's reaction (a shield raised against an attack of opportunity, a
counterspell); nothing answers a counter, so chains stop one level down.
Budgets start full so a creature can react before its
first turn.

A combat budget's `per_turn` is an expression, so a condition that lowers a
stat it reads takes actions away. Expressions evaluated during a fight
(budgets, initiative, actions, operations and condition hooks) read
`combat.round` and `combat.surprise_round`, so unsurprised creatures can act
with less in a surprise round (3.5e).

Each definition file holds one definition: `type`, `id` and the type's
fields. Definition IDs use lowercase letters, digits and underscores, so they
can appear in expressions. `tales schema` lists every type with its fields
and an example, and the expression functions.

State changes come from a fixed vocabulary of **operations** implemented in
C#: deal damage, heal, apply or remove a condition (conditions carry stat and
check modifiers, so a timed condition is a timed modifier), make a further
check, branch with `if`, and later move, grant XP or items, set a variable, and so on. Each operation
takes expression arguments. Rulesets and campaigns choose and combine
operations; they can't define new ones.

**Expressible, and distributed where the licence allows.** The engine's job
is to express rule systems. The repository distributes rulesets adapted from
open-licensed sources (the OGL, the ORC License, Creative Commons BY), each in
its own module directory with that licence's text, its required notices and a
provenance file (such as `modules/classic`, from OGL content). Rules are often
open while particular classes, creatures and settings are not, so a ruleset
keeps to what its licence covers and leaves the rest to extensions a user
supplies for their own copy. Other systems, including current commercial
editions, must be writable as ruleset data with no new code. Original fixture
rulesets in the tests, shaped like such systems (ascending AC and ability
modifiers, proficiency ranks, other action economies) but copying none of
their text or tables, check that claim alongside the licensed rulesets. Core features stay
edition-neutral and are exercised by more than one ruleset shape.

**Plugin boundary.** Modules are the plugins, and their logic has three
tiers: data, script and native (see [Module logic tiers](#module-logic-tiers)).
New *primitive* behavior every ruleset may use, such as an operation, an
expression function or a combat-procedure hook, is added to Core in this
repository when a real ruleset needs one.

The combat procedure (rounds, initiative, the per-turn action budget and
movement) is a fixed, resumable Core procedure with ruleset-supplied formulas
and budgets. A controller chooses from the current legal commands; the same
resolver applies commands from a player, a CLI script or an automatic
controller. That covers one-action rounds and several-action turns without
making the procedure itself scriptable. Waiting for a choice does not spend
resources, roll dice, advance a turn or pass time.

A fight on its own screen runs on the campaign's clock. The clock holds while
anyone chooses and moves as each turn's result plays out. A round lasts
`round_seconds`; each turn takes an equal share of what is left of it, so a
round adds up exactly even when fighters drop out. A reaction belongs to the
turn it interrupts and adds nothing, nor does a round under `time_stop`. The
world is live while a turn plays out: timers, pulses and conditions fall due,
and what reaches a party member at its place in the world reaches the fighter.
Nobody on the map can attack the party meanwhile, and events other than
`effect` wait for the fight's end. The clock moves only after the result is
kept. If something due then fails, the clock stays at that moment, the turn
stands, and `combat continue` plays the rest of its time.

An offered movement path retains the target IDs used to calculate its legal
destinations. An explicit path must match the action's first selected target;
Core checks that pair before moving, spending a budget or committing a random
price. Game controls show paths for the selected target, and automatic
controllers use the same association.

Action `available`, `valid_target`, `range` and `portions` expressions must be
deterministic. Loading rejects dice in these fields, and a value that cannot
be inspected without dice is unavailable. Deterministic spell costs appear
in the offered choice. A random spell cost is committed once after a legal
action is selected; candidate inspection never rolls its price. The pending
choice retains the committed price for payment and save/resume. If that
price cannot be paid, committing it is an accepted selection with a visible
result, and the actor can choose another action without spending resources.
Retrying the same unaffordable quote is a refusal without another roll.
Random `max_targets` is committed when the action is chosen, before the
controller selects targets. Repeated inspection and refused commands neither
reroll these values nor pay them.

Reusable **combat behaviors** are typed module definitions. They choose finite
sequences of existing action uses with guards, priorities or scores, target
preferences and relative destination preferences. A behavior cannot grant an
action, waive its costs or change its effects. The ruleset's combat procedure
still decides what is legal and resolves each committed choice. Unavailable
plans take their authored fallback; no executable module scripts or authored
loops are loaded. See [combat-authoring.md](combat-authoring.md) for the agent
authoring workflow and examples.

Combat is built so that no die convention is assumed:

- **Actions, not attacks or spells.** An action costs budget (any named
  budget the combat definition declares: one action, standard + move, three
  actions), picks a target, may make a check, and runs operations for the
  check's outcome. Attacks, spells, heals and aimed shots are all actions.
  Creatures list the actions they can take as *uses* that supply the action's
  parameters (a wolf's bite damage) or take them from equipment (a
  weapon's damage); a spell names the use its casting performs and what
  casting spends from the caster's tracks. Per-day resources are tracks: spell
  slots of each level (whose maximum `spell_slots(level)` reads from the
  classes) or a single pool of power points. A character knows a list of
  spells, each on one of its classes' lists and payable at full resources;
  in combat it casts them first while it can pay, and a `rest` event restores
  the tracks it names. A class with `prepares_spells` memorises instead: the
  character holds a day's copies (one per casting, all payable together), each
  cast once, and a `rest` with `prepare` readies them again; without a chosen
  list it memorises its known spells in order as far as its slots go.
  A character definition's `combat.spells` are cast before its actions: paid from its own
  tracks (slots or power points are just tracks it is given) or
  a number of times a day, as innate powers. A spell may also declare a
  `field` block for out-of-combat casting via `cast <member> <spell-id> [target]`,
  reusing the same known list, tracks, and preparation rules: `target` picks
  `self`, `ally`, `party`, or `none`, and supports track/durable-condition
  `operations` (with optional `duration_days`), `locate` (area/coordinate
  readout), `return_to_start` (safe recall to the campaign start), and `text`. An action with `max_targets` affects that many of its
  candidates, the ones `prefer` ranks highest (sleep by hit dice); one with
  `portions` resolves that many times, each portion on the target it would
  pick then, so missiles move on once their target falls.
- **Checks give outcome tiers.** A check is a roll, an optional bonus and a
  target, rolled high or under, with ordered tiers that read the roll and
  margin. That expresses natural-20 criticals, degrees of success by margin,
  percentile specials and fumbles, and 3d6 roll-under; `roll_count` gives
  dice-pool successes, `roll_pool` adds dice that roll again and ones that
  cancel successes, and `roll_explode` gives open-ended totals. Actions branch on tier names, not on hit or miss.
  An operation can make another check, such as a defender's parry.
- **Shared procedures are instant conditions.** A condition with `on_apply`
  operations runs them on its holder when applied, reading the values it was
  applied with; an `instant` one is only that (Fate's absorbing a hit with
  stress, then consequences, else taken out, shared by every attack). A
  combat definition's `actions` are uses every creature has, after its own.
- **Pools are declared, not built in.** Damage and heal act on a named
  track, or the combat's default one; costs that spend a pool are operations
  on it (an action can spend fatigue to hit harder).
- **Services resolve, facts record.** The combat owner and operations change
  state in one place; each committed change is recorded as a fact, and the
  facts in order are the transcript. Presentation consumes committed facts.
  Skipping an animation never selects an unresolved player decision.
- **Kit and rules.** Core owns the mechanism (turn order, budgets, targeting,
  durations, when operations run); ruleset data owns every number and word.
  Core names no class, stat, condition or die size.

### Module logic tiers

Modules are the plugins, and their logic comes in three tiers that fill the
same domain contracts (`RustyTales.Sdk`, over the Kernel): **data declares,
script decides, native supplies mechanisms.**

- **Data** is JSON definitions and the expression language. Every module has
  it, and a data-only module loads in a stock Tales with no compilation. New
  *primitive* behavior that every ruleset may use (an operation, an
  expression function, a combat-procedure hook) is added to Core here, when a
  real ruleset needs it. Prefer one general operation over a ruleset-specific
  special case, but don't build a universal effect system ahead of a concrete
  need.
- **Script** is bounded TypeScript for module-authored game systems, reusable
  behaviors, hooks, events, timers, and custom commands. **Complexity and reuse
  alone are good reasons to make a ruleset or extension module**; move work
  into Tales C# only when a shared operation is missing, when Tales must own
  simulation or resource lifetime, or when measurement proves the scripted
  implementation is too expensive. A data+TS module loads in a stock released
  Tales binary; see [Scripts](#scripts).
- **Native** is a module's own C# domain in its `native/` folder, for
  mechanisms too heavy or too structural for data and scripts: procedural
  generation, tactical or world simulation, an Engine-backed spatial world.
  It implements `ITalesDomain` and registers what it has through the same
  `DomainRegistration` the built-in domains use: definition types and checks,
  save sections, commands and gates, facts, projection slices, sights (lines
  for `look` and `inspect`), clock steps, script surface, generator steps, renderer kinds, a spatial world, and
  hooks: answers to decisions another domain leaves open, such as the
  tactics domain's interrupt and follow-up choices.
  Nothing bypasses Kernel state, saves, commands or facts.

The native tier is **shelved**: new modules use data and TypeScript, and a
build bakes native domains only when it is asked to.

A native domain is **baked** into Tales at build time, never loaded at run
time: NativeAOT can't load assemblies, and Tales stays the one host, the one
`tales` CLI and the one Engine pin. A build that bakes names authoring
workspaces with `TalesWorkspaces`, or sets `TALES_BAKE=1` to bake the ones in
`TALES_WORKSPACES`. That variable alone only tells the Game whose modules to
serve. Every authored module there that declares `native`
is compiled in: `native/` against the Sdk into `RustyTales.Baked`, which both
`tales` and the Game register, and `native/game/` (the Engine renderers for
the renderer kinds the domain declares) into the Game-only
`RustyTales.Baked.Game`. Registration is a generated list, not discovery. A
determinism lint (`BannedApiAnalyzers`) keeps baked code off unseeded
randomness, the wall clock, threads and the file system. A module whose
domain a build lacks doesn't load, and validation says how to bake it.

`native/` is part of the module: in its bundle, its container and its content
identity, so a save notes a changed domain as a changed module, and the
domain's own save section carries its format version. A consumer repository
with native modules records the Tales commit it builds against in its
`tales.json` (`tales workspace pair`) and builds from its own side
(`TALES_BAKE=1 node tales.mjs dev`), so a working pair is always written down.

#### Scripts

`module.json` may declare reusable shapes under top-level `schemas`, even in
a data-only module. Each name is local to its declaring module; within that
module, use `{ "ref": "Background" }` wherever a script schema is accepted.
The owning module and name together identify the shape. Forward references are
allowed; cycles are not. An inherited or patched data schema resolves names in
the module that authored that schema field. A data definition's `schema`, script state, behavior
config and exported contracts all use the same reader and value checks.

```json
"schemas": {
  "Background": { "record": { "home": "string", "note": "string?" } },
  "Notice": { "tagged": { "tag": "kind", "variants": {
    "sale": { "item": "string", "price": "number" },
    "closure": { "reason": "string" }
  } } }
}
```

A `Notice` value includes `kind: "sale"` or `kind: "closure"`; its other
fields must match that variant. TypeScript narrows the generated union by
`kind`, and scripts may name it `ModuleSchemas["Notice"]`. Nullable record
fields may be omitted and are normalized to null; other fields are required.
A schema declares a type, not a default or an attachment. A state field
explicitly supplies its own default. An absent attachment is distinct from an
attached value initialized with such a default; consumers decide when to attach
one. Inline schemas and the existing per-value bounds apply equally to named
shapes.

A module lists TypeScript files and the state they keep in `module.json`
(`"scripts": { "files": [...], "state": { field: start } }`). A script
registers handlers at its top level and acts only inside them:

- `hook(name, (query, state) => answer)` answers a hook point. A domain
  declares one `HookPoint<TQuery, TAnswer>` per decision it leaves open: its
  typed query and answer, how a script sees them (the fields the `.d.ts` is
  built from), and whether it is a read-only *query*. It asks a query with
  `context.Ask(point, query)` and any other point with `context.TryAsk`, and
  every tier answers the same point in one chain: the module whose script
  answers it, then the C# `Hook`s domains registered, the last registered
  first, ending with the owner's own data rule when it registers one. A
  script's `undefined`, a failed call and a C# hook's null all pass the
  question on. The two-phase form `hook(name, { when, run })` is different
  once `when` has said yes: `run` may have rolled dice, so if it fails,
  nothing else is asked, `TryAsk` returns true with no answer, and the domain
  says what that leads to (the item isn't used, the turn is spent, the rest
  breaks off) without running its own rule. One module answers a hook: when
  two loaded modules' scripts both register one, the set doesn't load
  (`script.hook-twice`), since load order alone would otherwise decide which
  one decides. A query or event field is a value, a list, a record (a named
  `ScriptRecord`, a read-only TypeScript interface) or a list of records, so
  a script sees the same per-candidate facts a C# hook's typed query
  carries; an answer is one value. A query
  is asked while the domain only looks (an AI proposal an observer may
  repeat, a readiness report): its handler may read but not set, schedule,
  say, ask for operations or roll.
- `on(name, (event, state) => ...)` handles an `EventPoint<TEvent>` a domain
  raises with `context.Raise(point, event)`: every C# handler a domain
  registered (`On`) runs first, in registration order, then every module's
  script handler, in load order. `On` is the only way a baked domain hears
  another domain's moment: domains don't observe the fact stream (a
  context collects its own facts), and a clock step runs only while the game clock
  runs (a real-time or stepped area) and sees the state after the moment has passed, so without it a script
  could hear what a native domain can't.
- `timer(name, (state) => ...)` handles a timer set with `after(ms, name)`,
  due on the simulation clock. The registered timer work runs at its due
  instant during a step or jump, including timers scheduled by another timer.
- `command(verb, (words, state) => ...)` adds a command line of the module's
  own, which the player, a panel, the console and `tales play` all send: the
  handler gets the words (the verb first) and acts like any other handler; a
  text it returns refuses the command with that reason. Domain commands are
  tried first, then script commands. A verb a registered domain or the game
  already takes, or another module's script already registered, doesn't load
  (`script.command-taken`).

Inside a handler a script reads its state (frozen), the domain's script roots
(`read`) and the seeded dice (`roll`), and asks for effects: `set`, `after`,
`say` and a domain's `ScriptOperation` (`op({ op, ... })`). Effects apply in
order once the handler returns, and none apply if it fails; a failure is a
`script_failed` fact. Every effect is a fact in the same stream as the
rest of play: `script_state`, `script_timer_set`, `script_timer` (a timer
runs), `script_said`, and `script_operation` followed by the operation's own
facts, so a transcript shows what a script changed without its narration. Every call runs in a fresh Jint engine over the prepared
program, in strict mode, without `Date`, `Math.random` or string compilation,
with a statement budget and a recursion limit, so a script keeps nothing a
save doesn't: its declared fields and pending timers live in the `scripts`
save section, and a save taken at any step reloads to identical play.

A module can also declare reusable behaviors in `scripts.behaviors`
(`{ "<name>": { description?, owners?, config?, state? } }`, in `module.json`
so a `.ts`-stripped packed module still describes them) and implement each
with `behavior(name, { start?, verb?, timers? })`. Data attaches a behavior to an
owner with per-placement config, `[{ "id": "module:behavior", "config": {...} }]`
on an area object, a `spawn_object` operation or a generator's emitted
object; the attaching module must be the declaring one or require it (for a
runtime `spawn_object`, the module whose data or script runs it), and
`tales module validate` checks each config against the declaration down to
`behaviors[j].config.<field>`. Each attachment is an instance keyed by the
owner (`board_object:<area>@<object>`) and the qualified behavior ID, with its
own declared state and timers, whose tags are scoped to the instance; the
`scripts` section keeps them under `@behaviors`. An instance lives as long as
its object exists: hiding it keeps it, while destroying or removing it (any
operation or spell that does) drops its state and pending timers the same
tick. A carried object moves its instances with it, unless the destination
already has another object by that ID, which leaves the carried one behind; an
authored object carried away can always come home. A
handler's queued `self` effects commit to the instance itself, so they follow
it when an earlier operation carries the owner and are dropped when one
removes or replaces it. A verb aimed at an object, through the object verbs or
a systemic `interaction` rule, reaches its own behaviors first, in attachment
order, with the `extendCommand()` pass/take/refuse decision, so two behavior
modules on different objects never contend for a module-wide hook.

A character is the second kind of owner (`character:<id>`). It gets its
behaviors from `create_character`, whose `start(self)` handlers run once, and
its timers run like an object's. Verbs reach only board objects.

Scripts name characters by permanent ID. `character(id)` is a handle that holds
only that ID: each field is looked up in the running game, and converted, when
it is read, so the cost of a read doesn't depend on how many characters are
stored. A character's fields come from its domains: the owner of the characters
registers the common ones (`ICharacterDirectory`), and any domain adds a part
with a `CharacterView` or gets one from its `ICharacterCapability`.
`characters({ area, with, data })` lists handles in ID order and
`party(id).members` in marching order.

A module may declare typed `character_data` in `module.json` and attach it to
any character with `set_character_data`. Not attached and attached with the
declared default are different things: `data(name)` is null for the first, and
neither reading nor listing attaches anything. Each module sees only its own.
The `scripts` section keeps the values by name and character ID, so listing who
has some reads no values, and removing a character removes them.

`create_character` makes a character from a definition and a key, with its data
and behaviors, all checked before anyone exists. `character_id` gives the same
ID beforehand, whoever else is created first.

A world away from the player runs as **simulations**, declared in
`scripts.simulations` (`{ "<name>": { state, message?, description? } }`) and
implemented with `simulation(name, { wake })`. A game splits its distant world
into groups: a floor, a province, a band on the road. Each keeps its own record
and says when it next matters, and Tales wakes it then, in order with
everything else that is due, however the time is passed. Groups send each other
messages, and ask for changes to the world with `group.request`, which answers
each with one reply. A request can't pass time, since its reply is due at the
moment it was asked. What a group stands for, and every rule about it, is the
module's. A wake is kept whole or not at all. One that fails stops time for
everything, because a world that carried on without it could not be replayed:
the host retries it, or sets the group aside as a recorded command.

A group can also **direct** people the player isn't with (`claim`,
`transfer_claim`, `hand_over`). A claim is the right to say where someone goes,
and nothing more: Tales still owns the one set of wounds and belongings. One
group directs someone at a time, a party that travels together is directed as
one, and whoever is directed is never in the area being played. When the player
enters an area, the groups tied to it answer who is there before anything else
happens in it. A group hears of a death at the moment it happens, so it can
think again about what that person was to deliver.
`tales schema scripts` has the whole contract with an example.

Scripts read the world through read-only `world.*` queries over the owners
that already answer them, with no spatial state of their own: `world.cell`
(a cell's passability, sight, label, edges with locks, ground, light and
occupants), `world.path` (a deterministic cheapest path over the edges,
doors, tile passability and one-way cells, avoiding occupants by default),
`world.raycast` and `world.in_sight` (the spatial world's traced line and
sight), and `world.nearby` (objects, characters, tactical bodies, doors and
lights within a radius, optionally only those in sight; a continuous door is
seen up to its own surface, as targeting sees it), `world.air_at`,
`world.water_at` and `world.fire_at` (how much smoke is at a point and how warm
it is, how deep the water is and where it runs, whether something burns there and
how much heat comes to it) and `world.seen_through` (the share of light that
smoke lets through between two points). They are safe in
read-only hooks and decide phases.

Runtime modifiers are keyed by a source tag: `set_modifier` sets one
(`stat` and `check` on party members; `price`, `xp` and `loot` campaign-wide,
applied after their formula hooks, multipliers then additions, optionally
narrowed by `on`) and replaces the same source's earlier value;
`clear_modifier` removes what a source set. Both save with the game. A
formula hook stays the place for a rule a flat modifier can't express.

Checking is a tool-boundary step. `tales module validate`, `module pack` and
`workspace build` generate `scripts/out/tales.d.ts` from the registered
domains (hooks, events, operations, roots, functions) and the loaded
definitions' IDs, run the pinned TypeScript 7 native compiler (the one a
Tales release carries, or the same version through `npx` from a source
build), map its
errors to module diagnostics, and write the JavaScript to `scripts/out/`,
skipping the compiler when a hash of its inputs is unchanged. The Game and
`tales play` load only that JavaScript; neither runs Node or re-checks a
script. A packed module carries its compiled scripts.

The RPG declares its own points (`RpgHooks`, registered by
`RpgScriptsDomain`): the `campaign.event` event point, raised as an authored
event begins (before a combat event's fight starts), the `party.defeated`
event point, raised when the party is stranded or the game ends in any fight,
and the query hook points `combat.guard` and `combat.rank`, which the combat behavior controller
asks for each rule of an automatic combatant's behavior, with the rule's own
`when` guard or rank in the query and as the fallback. The answers show on the
behavior trace. It also offers the `set_variable` operation, which sets a
campaign variable with its variable fact.

A native domain and a script act on the game the same way data does, never
around it. A domain's `DomainContext` names creatures, operations, events and
actions by ID: `Creatures()` lists the creatures the player commands (the
party's members), `RunOperations` runs an `operations` definition (a named
list of track, condition, `alter_stat`, `check` and `if` operations) on a
party member or a body's member, `RunEvent` runs an event chain inside the
step (queued on the pending events while the game waits for the player),
`Evaluate` reads a ruleset expression, and `StartAction` starts a timed action
as `act` would, through the same readiness, costs, interrupts and hooks. Each
returns why it was refused, or null. A script reaches the same through the
`run_operations`, `run_event` and `start_action` operations; their IDs are
typed in `tales.d.ts`, so a name no loaded module has fails validation, and a
refusal when the operation applies is a `script_refused` fact. Everything
goes through the same operations, chains and facts as data, so saves, replay
and hosted views see it: a member that operations leave down falls as a blow
would leave it, and a save taken mid-condition resumes exactly. The tactics
fixtures prove it with `tactics-orders` (a script) and its C# twin
`GraveOrders`, to one transcript. Running a command line from a domain isn't
offered: a command re-entering the parser mid-step would be a second way in.

A tactical domain fills its decision points the same way: an interrupt
decision (`tactics.interrupt`), a follow-up choice (`tactics.follow_up`), who
a blow cast through a formation board strikes (`tactics.screen`), a
targeting tie-break or an AI guard is a hook point, asked at the point the
C# rule would decide, with that rule registered as the last answer. The
contract doesn't change when a script or a baked domain starts answering.
A rule can move between the tiers without its callers noticing: the tactics
fixtures' lurker scores its pounce the same way as a behavior's `score`
expression, as a TypeScript hook and as a C# hook, to the same transcript.
The hooks are asked when a decision comes up (an action starts, aims or
ends; a body thinks at its behavior's cadence), never once per clock step,
and a hook that isn't read-only may keep script state and timers: a save
taken while one is due resumes exactly.

#### Module panels

A module declares UI panels as `panel` definitions (`tales schema panel`,
`tales schema panel-controls`), whichever tier its mechanism lives in: a data
module over a built-in domain's slice, a script module over its own script
state (`"source": "scripts"`), and a baked native domain's module over that
domain's slice. A panel names one domain slice as its source (the projection keeps them
under `slices`, apart from the fields the Game's own views read) and draws
text, bars, pictures, lists, a board of cells, tabs, choices and inputs from
it, reading values in braces (`{name}`, `{$.text}`, `{picked.id}`). Every
button is a command line (`"command": "withdraw {number}"`), so a panel can
do nothing the console and `tales play` can't, and module loading refuses a
panel whose source no domain projects or whose command starts with a verb
nobody takes (`panel.source`, `panel.command`). A panel holds no game state:
what it keeps is presentation (the tab that shows, the picked row or cell, a
choice or a typed value not yet sent). A draft a domain plans apart from its
committed state, such as a formation's, lives in the domain and its slice:
the formation slice reports the draft's positions, the moves it plans from the
committed ones and who a blow from each side would strike, and the formation
planner (`tests/RustyTales.Tests/Fixtures/tactics/tactics-rules/panels.json`)
shows that and sends `formation place`, `preview`, `execute` and `cancel`. A
panel computes no rule: exposure is what the domain's casts report. The Game's DOM draws every panel from its
declaration (`src/ui/panels/modulePanels.js`); a panel with a `key` opens and
closes with it, one without shows whenever its source and `when` hold, as a
shop does.

### Campaign content

- **Areas, 2D tilemaps and canonical grids.** Gold Box first-person areas are
  cell grids with walls *on cell edges* (`AreaMap`): each cell side has a wall,
  door or opening type. Campaigns may also mix in Ultima-style 2D overhead areas
  (`"view": "overhead"`) backed by reusable `tileset` definitions and
  multi-layer `tilemap` grids (`ResolvedTilemap`) with declarative auto-tiling
  (`4bit` cardinal, `wall_top` 3/4 roof/facade, `blob47` Wang corners, and
  coordinate-seeded `variants`). Overhead tile-first areas omit `map` and
  synthesize an `AreaMap` from tile `passable`/`door` flags (including toroidal
  outer borders when `wrap: true`) so movement, doors, saves, minimap and
  reachability share one owner. Tileset entries may also declare
  `tile_when` (`[{ "when": expr, "tile": frame }]`, where the first matching
  entry dynamically overrides the rendered tile frame for drawbridges, braziers,
  or cleansed shrines), `passable_when` (a boolean campaign/area expression evaluated dynamically
  during exploration movement — for example gating ocean on a ship transport
  variable, mountains on flight, or barriers on carried items — while keeping
  static `passable` for tactical combat) and `on_step` (either an `event`
  reference or inline non-combat `operations` with optional `when`, `text`,
  `member` (`party`/`leader`/`random`), `duration_days` and `duration_steps`,
  such as swamp poison or lava fire damage). Campaigns and areas may declare
  ordered `party_sprites` (`[{ "when"?, "sprite" }]`, checking `area` before
  `campaign`) to override the overhead party token with a transport figure
  (ship, horse, balloon) while matching, projected as `position.partySprite`
  and `position.partySpriteId`. `AreaMap`, `ResolvedTilemap`
  and `CombatField` all implement the read-only `IGridTopology` contract and
  share pure-.NET `GridSearch` pathfinding, line-of-sight and flood-fill. A cell
  can carry zone tags, a backdrop, a prop (with optional `hidden` and `when`
  expressions) and an event trigger with optional `when` guard (evaluated before
  `once` marks the cell fired), facing or once-only flag. Campaign expressions
  read elapsed exploration time directly as `campaign.steps` and `campaign.days`
  (alongside `%` remainder and `floor()`), enabling cyclic moon phases, day/night
  gates and timed cell props/events purely in data. Areas have named entry points. A secret-door edge is drawn as
  a wall until the party's `search [direction]` command succeeds at the area's
  `search` check (or the ruleset check named `search`); the discovered edge is
  kept in the save and then appears as a door in the party map and first-person
  view. A `doors` declaration can lock a `DD` edge behind a key item, a pick or
  force check, or an event chain; `open`, `pick` and `force` commands and
  movement use those authored mechanisms, and opened edges are saved as open.
- **Step clock, step ticks, wandering encounters and maze hazards.** Each
  successful step increments `ElapsedSteps` (saved alongside `ElapsedDays`),
  evaluates per-step operations (`each_step`) on active durable conditions and
  equipped items (such as poison HP loss, healing rings or cursed drain gear),
  and expires step-timed conditions (`duration_steps` on `spell.field` and
  `item.use`, persisted in `condition_expiry_steps`). Areas may declare
  `wrap: true` for toroidal outer-edge wrapping, directional one-way edges
  (`^^`/`vv`/`>`/`<` — passable and rendered as doors from their allowed side,
  solid walls from the opposite side), and a `wandering` policy (with per-step
  `chance`, `every`, `when`, weighted `encounters` or combat `event`, and
  optional per-zone overrides under `zones`). Individual cells may set
  `darkness: true` (obscuring `look`, the automap, props and 3D lighting unless
  any party member carries a `"light"`-tagged condition or equipped item),
  `antimagic: true` (dispelling step-timed and `"magic"`-tagged conditions on
  entry and blocking field and combat spells while standing there), and
  `spinner: true` (silently rotating party facing deterministically on entry).
  Areas may also declare a `lighting` object (`ambient` number expression in
  `0..1`, conditional `tint` list `[{ "when"?, "color": "#rrggbb" }]`, base
  `light_radius` number expression, `torch_radius` number expression used while
  any party member carries a `"light"`-tagged condition or equipped item, and
  `los: true` for overhead line-of-sight using `blocks_sight` tiles and map
  walls). Core computes the evaluated `AreaLighting` and visible cell set
  (including toroidal wrapping when `wrap: true`), hiding occluded actors and
  props from `Look()`, `SessionProjection` and `SceneView`, while the Game
  drives hemisphere ambient/tint, an overhead party torch point light, and a
  batched per-tile shadow mask mesh.
- **People of an area (`characters`, `behavior`, `services`).** An area writes the people who live in it under
  `characters`, each an ordinary `character` definition with the ID `<area>.<id>` and a `position` there; one written on
  its own names the area in its `position`. All of them are characters of the campaign from its start
  (`<module>.<area>.<id>`), so they keep one state wherever they go, can be changed where the party has never been, and
  can join it. `behavior` is what one does by itself: `movement: "still" | "wander" | "patrol" | "chase" | "script"`,
  `on_contact`, `when`, and a `schedule` whose first part with a true `when` runs, with no clock authority of its own.
  Someone scheduled is simply at their place on area entry (no off-screen simulation) and walks there one cell a turn
  while the party is present. They block stepping onto their cell.
  `set_position` puts anyone anywhere, or where the party stands, which makes ships and mounts data; `set_behavior`
  changes what they are doing and `set_memory` what they remember. In a turn-based area they don't fight on the map: a
  fight there is a combat event. In a real-time or stepped area only tactics bodies move by themselves, so someone who
  lives there can't have `movement` (`character.behavior`).
- **Services (`services`).** What a character does for others. `services.talk` answers `talk [direction|name]`, and
  `services.offers` names the rest, each an event such as a shop: `service [name] [service]` lists what people within
  two cells offer or uses one, and a conversation can lead there too. A shop that someone offers can say where its goods
  and money are kept (`stock`, `till`): their own pack and purse (`own`), an object such as a counter
  (`object:forge@counter`, whose `items` and `balances` its area writes) or someone else (`character:<id>`). The shop
  then sells the very items that are there, above what its event lists; a sale moves the item and pays the till, what
  the party sells goes there, and the shop can't pay more than the till holds. Because the goods belong to the place,
  two people can keep one counter. `set_service` turns one character's service on or off or moves its stock or till, and
  nobody else's changes; what a person remembers stays with them. Scripts read `character(id).services.all`,
  `items_in(place)` and `balance_at(place, currency)`, and `give_currency` and `take_currency` take a `place`.
- **Witnesses.** `world.witnesses(place, { radius })` gives scripts the IDs of everyone who can perceive a place:
  townsfolk, creatures and the party's own members alike, each by their own awareness and line of sight. An `observe`
  event records who saw an act when it happens, with who did it (`by`, or the party) and to whom (`subject`); whoever
  did it, and their companions, are no witnesses. The IDs stay right after a party change or a reload. What a witness
  believes, repeats or hides is up to the module. `dialogue_session().character` is the ID of the character a
  conversation is with, whatever memory (`speaker_id`) it uses.
- **Declarative campaign HUD, actions, and Codex (`hud`, `actions`, `codex`).** Campaigns may
  declare `hud` readouts (`id`?, `label`, `value` expression, `when`?, `slot`:
  `"context" | "top"`) evaluated live against campaign and area variables and
  projected in `SessionProjection`, `actions` (`id`, `label`, `when`?,
  `event`) exposed both as CLI commands (`act <id>` or direct `<id>`) and as UI
  buttons in the Game's context panel, and `codex` entries (`id`?, `category`,
  `title`, `text`, `when`?, optional `done`? boolean expression and `steps`?:
  `[{ text, when?, done? }]` for active/completed quest checklists) surfaced as
  their guard holds, inspectable via `journal` (compact baseline anchor of
  campaign, location, party, HUD status, active/completed quests, and clues),
  `codex [category]` (including during active dialogue, menus, or combat), and
  the Game's Journal toolbar book icon and grouped Codex/Journal overlay drawer.
- **Periodic step events (`step_events`).** Both `campaign` and `area` may
  declare `step_events` (`{ "every": N, "when"?: expr, "event": id }`) that run
  deterministically whenever `campaign.steps % every == 0` after an exploration
  step, without suppressing wandering encounters unless the event itself ends
  the game, awaits input, or moves the party.
- **Declarative recipes (`recipe`, `mix`/`craft`).** Rulesets and campaigns
  may declare `recipe` definitions (`id`, `name`, `description`?, `when`?,
  `requires`?, `requires_text`?, `tools`?, `check`?, `refund_on_failure`?,
  `inputs`, `outputs`, `text`?, `failure_text`?)
  whose inputs and outputs can each be items (`item`, `count`?, output `charges`?)
  or character tracks (`track`, `amount` expression). Players inspect available
  recipes with `recipes` and execute them with `mix [member] <recipe>` or
  `craft [member] <recipe>` (or through the Game UI's `Craft` drawer).
  `requires` is what the crafter has to be, and `tools` are items they need at
  hand and keep. Anyone can work at a recipe: the `craft` script operation
  names the character, the places supplies come from (`from`: their pack, a
  party's stash, an object, the floor) and where the result goes (`to`). The
  check, the track costs and the skill practice are that character's, and no
  other place is touched. `can_craft` answers the same question without doing
  it: whether, why not, and what it would use. A refusal changes nothing; a
  failed check is an outcome, and `craft.finished` reports it like a success.
- **Following one item.** `find_items(item, state_key?, state_value?)` finds
  every copy of an item in the campaign, in any area, with who or what has it;
  an `item_state` such as a serial number tells one copy from another. What an
  area's objects hold counts once someone has looked into them. `item.moved` is
  raised once for each copy that has changed hands, after the command, clock
  step or scheduled work that moved it, with both holders, the area it left, the
  one it is in now, who did it where that is known, and a reason. A refused move, one that came back in
  the same work, and what a new character came with raise nothing; what is in a
  container is told of with it. Of a stack, `count` is how many went. The part
  split off keeps the stack's state; a part that joins another stack becomes
  part of that one, and only stacks with equal state join.
- **Puzzle-room floor triggers (`triggers`) and sealed-room movement.** Both `area` and `encounter` may
  declare floor `triggers` (`id`?, `at`, `when`?, `once`?, `text`?, `set`?,
  `event`?, plus `open` door / `open_cells` / `close_cells` / `toggle_cells`
  wall coords on `area` and `side`:
  `"party"|"enemies"|"any"` + `open` terrain coords on `encounter`). Stepping
  onto a trigger in an area opens, closes or toggles doors and tilemap/wall cells
  (persisted in the `features` save section as `opened_cells` and `closed_cells`, and updating
  overhead LOS sight-blocking immediately), mutates variables, or runs an event;
  stepping onto a trigger during tactical combat clears obstacle cells on the
  live `CombatField` immediately (and survives live-combat save/restore),
  emits a `FieldTriggerFact`, and applies variable updates and post-combat
  events when the fight resolves. In automated tactical combat, when a solid
  barrier completely separates a combatant from its target, movement falls back
  first to a reachable wall-opening trigger matching the combatant's side (recomputing
  its route immediately once the wall opens) and otherwise advances to the closest
  reachable cell toward the target.
- **Interactive adventure objects (`area.objects`) and declarative verb-noun parsing.**
  An `area` may declare interactive `objects` (`id`, `name`, `at`, `aliases`?,
  `facing`?, `when`?, `description`?, `sprite`?, `verbs`: list of declarative
  verb rules with `verb`, `aliases`?, `label`?, `when`?, `once`?, `requires_item`?,
  `consume_item`?, `missing_item_text`?, `requires_spell`?, `check`?, `text`?,
  `set`?, `open`?, `open_cells`?, `give`?, `give_count`?, `take`?, `event`?,
  `on_success`?, `on_failure`?). Players interact through natural phrases in
  `tales play`, `tales live play`, the `>_` console, and clickable UI Context
  chips: `look at <obj>`, `climb <obj>`, `throw <item> at <obj>`, `use <item> on <obj>`,
  `give <item> to <obj>`, `cast <spell> at <obj>`, `ask <name> about <topic>`,
  and any author-declared `<verb> <obj>`. Check-gated `once: true` rules stay
  repeatable on failure so players can practice skills and retry; `look` and
  `SessionProjection.objects` surface active reachable objects and verbs.
- **Consumable field parity (`item.use`).** Out-of-combat consumables support
  `use <member> <item-id> [target]` with `target` (`"ally"` defaulting to the
  user when `[target]` is omitted, `"self"`, `"party"`, or `"none"`), optional
  `operations` (with `self` as user and `target` as recipient), `duration_days`,
  `duration_steps`, `locate`, `locate_stranded`, `return_to_start`, and `text`
  — matching `spell.field` capabilities for mixed spells, gems, sextants, and
  escape scrolls.
- **Events and keyword scenes.** These are UA-style event chains, written as data. Event types
  include text, question/menu, keyword/topic `ask` dialogue (also authored via
  `scene` nodes with `ask: { prompt?, suggested?, keywords, _default?, bye? }`,
  supporting `ask <keyword>`, `bye`/`leave`, guarded/aliased topics, automatic
  clickable chip discovery from `[bracketed]` highlights and mentioned topic
  keywords, and mid-conversation persistence in the `ask` save section), combat, treasure, experience, give/take item,
  `spell_reward`, shop, temple, training, rest, join/dismiss, set/test variable, teleport, a
  conditional branch, door open, chain-to, and end adventure. Each event names its
  successors through outcome branches (`onYes`, `onWin`, `onFlee` …). Any
  branch can be guarded by an expression. Text, menu, shop and combat events may
  bring a `picture` (shown until the party moves or another event shows one),
  a `sound` (played once) and `music` (looping until another event's music);
  the play transcript names them, and saves keep the picture and music.
- **Member perception.** A `perception` event names a check, a scope and its
  success/failure modes, with an optional check modifier. Each active character
  owns one persisted scope/mode result. Repeating the same scope keeps that
  result; changing scope or authoring `reset: true` clears the results of members,
  in the party and out of it, before resolving active members through the normal evaluator and
  Engine dice. A text event may supply `views` with distinct mode, text and
  optional picture fields. `view <member>` selects that member's presentation;
  the area, routes, variables and consequences remain shared. Saves retain the
  current view event and selection. Modes and check names are authored data.
- **Scene checks and effects.** A `check` event resolves a declared check for
  one active member through the same evaluator and Engine dice as other checks,
  then follows `on_success` or `on_failure`. Its `member` field accepts a
  1-based party slot, `"choose"` (pausing and prompting the player to pick an
  active member with `choose <n>`, with optional `prompt`), or `"selected"`
  (reusing the last chosen/checked member). An optional `spell` requires the
  chosen member to know and pay for that spell (casting cost and prepared copy,
  emitting a spell-cast fact) before rolling; if they cannot cast it, the check
  takes `on_failure` without rolling. An `effect` event applies explicit
  track damage/healing or durable condition changes to one member (a 1-based
  slot or `"selected"` for the last chosen/checked member) or the active party.
  A `pay` event (Gold Box *Who Pays*) requests a currency amount and/or carried
  item count from `"party"` (default), a 1-based member slot, `"choose"` (pausing
  and prompting with `choose <n>`), or `"selected"`, following `on_success` (or
  `next`) when paid and `on_failure` when unaffordable.
  A `vault` event opens a persistent town storage vault (`deposit`, `withdraw`,
  `deposit-coin`, `withdraw-coin`, `leave`) preserving item copy state and stored
  coin balances in the `vault` save section. A `rest` event may declare an optional `ambush`
  (`chance`, `encounter`, optional `combat`, `text`, `on_win`/`on_lose`/`on_flee`)
  for camp interruptions on either immediate or timed rest.
  Character tracks and conditions remain their only mutable owners.
  Per-application condition values, durations and combat hooks are rejected
  here; declared condition defaults remain available. The author supplies recovery and defeat branches;
  an effect alone does not decide a ruleset's defeat policy. `party_size()` reads
  the current active party in campaign expressions, including after recruitment
  or dismissal.
- **Weighted loot tables and deferred combat loot.** A reusable `loot-table`
  definition rolls optional `currency` + `amount` and `rolls` weighted draws
  from `entries` (each granting an `item` with optional `count` and
  `unidentified`, rolling a nested `table` with static cycle validation, or
  `nothing: true`, with optional `when` campaign guards). Characters
  (`combat.loot_table`), encounters (`encounter.loot_table`) and `treasure`
  events (`treasure.loot_table`) may reference a `loot-table`. On combat
  victory, encounter and defeated enemies' loot tables roll automatically unless
  the `combat` event sets `defer_loot: true`, which queues those tables in the
  loot domain's `loot` save section (`pending`) until a downstream `treasure` event
  with `from_combat: true` (for example after inspecting or disarming a trapped
  chest) claims and rolls them.
- **Spell rewards** are data events with `kind: "spell_reward"`, optional
  positive `member` (or every active member when omitted), text and `next`.
  The ruleset's `CharacterRules.CastableSpells` supplies eligibility; the
  runtime keeps the highest castable level present
  on an active class list, and makes one Engine-backed draw among that level's
  unknown spells. It adds the chosen definition to the ordinary known-spell
  list, so normal casting, preparation and saves see it. A member with no
  candidate produces a visible no-op fact and no draw. A one-time reward uses
  the campaign's authored once trigger or variable gate; the event has no
  generic once state. `tales schema events --json` gives the minimal shape:
  `{ "type": "event", "id": "scroll_reward", "kind": "spell_reward", "text": "A lesson takes hold.", "next": "road" }`.
- **Shops** wait for `buy <n>`, `sell <n>` or `leave`. Each stock entry names
  an item, an optional campaign guard and, when finite, a `stock` reference to
  a numeric campaign or area variable holding a nonnegative whole scalar count.
  A successful purchase lowers that variable by one; omitting `stock` keeps
  the offer unlimited. Items sell at cost in their declared currency. A
  ruleset's single `economy` definition declares `sell_fraction` (0 to 1),
  which is the default buying fraction; the classic and fifth-srd economies
  set it to 0.5. An `economy` may also declare an optional `exchange` map of
  positive base-unit rates (for example `{ "cp": 1, "sp": 10, "gp": 100, "pp": 500 }`),
  allowing shops, temples, training, vaults and `pay` events to convert and make
  exact change across convertible coin denominations automatically. A shop `buying` object requires its currency and may override
  `fraction`, name a numeric `balance` variable (omitting it gives unlimited
  buying cash), and set `max_value` (omitting it gives no item-value limit).
  Carried items, including equipped gear, sell at cost times the selected
  fraction, keeping fractional amounts. Purchases spend the item's currency
  from pooled character balances in party order; proceeds use the treasure
  split (whole shares, remainder to the first member). Bought items join party
  inventory. A ruleset may declare no currencies, in which case paid content
  cannot be authored. Leaving follows the event's `next`, and saves retain an
  open shop. Shops may also declare `identify_fraction` and `uncurse_fraction`
  (0 to 1 of item cost) to offer `identify <n>` and `uncurse <n>` on carried or
  equipped items; equipped cursed items cannot be sold until uncursed. Authoring
  diagnostics point to `$.items[i].stock`, `$.buying.fraction`,
  `$.buying.balance`, `$.buying.max_value`, `$.identify_fraction` or
  `$.uncurse_fraction` when those inputs violate their type or range.
- **Experience** comes from felled enemies and experience events, shared
  among the survivors (or the whole party, or given whole to each character,
  as the ruleset says). A level that
  needs no choice is taken at once; one that does (a feat, a boost, the class
  of the next level) waits until the player takes it with its choices. A
  dual-classed character may call on its former class before the new one
  passes it (`former <member> on`), and earns no more experience that
  adventure. `experience`, `milestone` and `improve` events, and experience
  for a kill, reach anyone: `to` names characters and parties, the player's or
  not.
- **Variables** are global or area-scoped. Each is declared with a type, an
  initial value and an optional `scope` (`campaign` is the default); undeclared
  variables fail validation. Expressions read global values as
  `campaign.var.<name>` and the value belonging to the current area as
  `area.var.<name>`. Saves keep the two scopes separately and keep every area's
  values.

An area's map is written as text that agents can read and diff, in the same
notation `tales map render` prints: `+` corners, horizontal edges of two
characters (`--` wall, two spaces open, `DD` door, `SS` secret door) and
vertical edges of one (`|`, space, `D`, `S`). Cell features and entry points
are listed by `[x, y]`, x running east and y south from 0. Each event is a
definition whose `kind` picks its fields (`tales schema events`).
- **Encounters** reference characters, with counts, placements and
  surprise rules. A combat event can choose starting anchors and a forced
  surprised side; its outcome branches include `on_flee`, and `flee_on_draw`
  can route an otherwise undecided round-limit fight there. A combat definition's
  optional `presentation` (or a campaign's `combat_presentation` override) picks
  how the Game frames fights: `tactical` (orthographic top-down 3D floor grid,
  the default), `first_person` (Wizardry/Dragon Quest enemy lineup over a
  backdrop) or `side_view` (JRPG formation rows over a backdrop). Encounters may
  supply an authored `terrain` grid, a multi-layer `tilemap` (driving both the
  rendered floor and tactical passability, movement cost and line of sight), or
  opt into Ultima IV–style `"layout": "from_area"` (also settable via
  `combat.layout` or `campaign.combat_layout`) to project surrounding 3D dungeon
  corridors/doorways or a 2D overhead tilemap slice onto the combat field
  (`AreaCombatProjector`, persisted via `PendingCombatState.AreaOrigin`).
- **Fixed starting parties & town roster.** A campaign may declare `starting_party` as a list
  of distinct character definition references satisfying `party.min`..`party.max` (so single-player Game
  sessions skip party creation and `tales play` needs no `--party` files), an optional
  `starting_roster` of reserve characters waiting at the town tavern, and an optional `wipe` policy
  (`area`, `entry`, optional `event` and `text`) for non-fatal party wipes: defeated characters
  stay `stranded` at the dungeon cell where they fell while control returns to the town
  hub so a rescue party assembled at a `tavern` event (`add`, `remove`, `swap`, `pool`, `divvy`)
  can locate them (via `spell.field.locate_stranded`) and bring them back (`recover [n]`).
- **Structural mutations & branching services.** Permanent character mutations use `alter_stat`
  (attributes clamped to `[min, max]`, `max_<track>`, numeric derived stats, or `age`, also
  readable as `self.age`), `alter_level` (levels given or drained for anyone, with the level-track maximum and
  the experience to match), and `advancement.reclass` (`reclass <member> <class>` at a `training` event:
  switches into a qualifying class at level 1, optionally retaining HP and known spells, stowing
  forbidden equipment, and aging the character). Non-combat `temple`, `effect`, `spell.field`, and
  `item.use` operation lists support `check` and `if` branches alongside `alter_stat` and
  `alter_level`, expressing multi-stage death and resurrection escalation (`Dead -> Ashes -> Lost`)
  purely in ruleset and campaign data.

## Runtime

There is one on-map combat system: tactics bodies in a tactical area, on the
campaign's game clock, in either of two clock modes. In real time the clock
runs on its own; stepped, it runs only after each of the party's commands, so
the fight goes turn by turn. Turn-based exploration (the default clock mode)
has no on-map fighting; its people never fight on the map, and a fight there is a
turn-based combat event.

Time is separate from commands. A turn-based area (the default) passes time
only with commands. A real-time area (`clock.mode: "real_time"`) also runs on
the campaign's fixed-step clock: whole steps of `clock.step_ms` integer
milliseconds, each running the registered domains' clock phases with dice
keyed by the step's index, so the same time gives the same results however a
host chunks it. The Game feeds the clock the Engine's admitted steps; `tales
play` feeds it `wait <duration>`, and
`pause`, `resume`, `hold <input>` and `release` work the same in both. A
command applies at the step boundary the clock has reached. A stepped area
(`clock.mode: "stepped"`) runs on the same clock with the same tactics bodies,
but time doesn't run on its own: after each of the party's commands the runner
advances the clock, as `wait` does, until the party's actors are free again
(no step, turn or timed action in progress), so the world moves as far as the
party's act takes. `wait <duration>` passes more; the Game never advances it
between commands, and `hold` and `tick` are refused there.

A fight on the map can also be taken in turns without leaving it, in any clocked
area: `pacing turn` holds the clock at whoever of the party is ready next, and
`pacing simultaneous` holds it until each of the party has an order (`act`, with
`--else` for a fallback; `pass`; `take-back`), then plays one round for everyone,
`round_seconds` of the ruleset's first combat long. When that combat has
`"turns": "simultaneous"`, this is how fights on the map begin without anyone asking:
time runs until a foe notices the party, then the clock holds for orders. A player
or script can choose another pacing, and the choice is kept.
Actions keep the timing they have in real time, so a quick one lands before a
slow one, and the rules for one moment are those of simultaneous turns on a
separate screen: all blows of a moment land, then the fallen fall, then what else
was due happens. A foe that isn't in reach comes closer and acts in the same
round if it still can. A shot in flight strikes when it arrives. An order at someone by
name is lost if they are gone when it lands, and strikes no one else, even when it takes
longer than the round; one that named nobody aims again. If the party falls, nobody acts for the rest of the round, and its defeat
comes as the round ends. After either
kind of round the party may move for `turn_movement_ms`.

Rest, travel and training take time and have their result at the end of it. The fare or fee is paid first, and the party
arrives, or the level comes, once the time has passed, if that is still possible: `arrive_when` can find a harbour closed, and a
trainee who has died learns nothing. The `interrupt` operation asks for the player, from a timer or a group. It stops `wait` and
rest at that moment. A journey stops only if it says where that would be (`interrupted_at`), and a lesson only if its trainer is
`interruptible`; the party then has `continue` for the time left, at no further cost, or `abandon`. A rest cut short gives only
the periods that passed whole. Time that a rule passes (`advance_time`, a turn, a fight) isn't interrupted, and the
request waits for its end.

In a tactical area every body that fights has members, and a hit lands on one
of them. The party body's members are the party. Any other body names its
members in its placement (`members`). Each is a character of the campaign, as
a party member is, made from its definition, and the body holds its ID. Someone
written in the area's tactics is one character for good: who they are survives
a save, their defeat and the area's respawn, which puts them back as they
started. A spawned body's members are made with it and leave the campaign when
it is gone. A lone creature is a body of one member; a group that moves and
fights as one is a body of several, each its own actor with its own timeline,
and a body with no members (a thicket, a cart) acts as itself and has nothing
a hit can hurt.
Everyone has one out-of-the-fight state, the combat's defeated rule read live
from their tracks: every fight reads it the same way, and a potion, a spell or
rest that lifts it stands them up. When
the last is down the body is defeated: it leaves the area for good, the party
is paid each member's `combat.xp` (shared among the members standing, as a
won fight's is) and its `loot_table` (rolled once per member), and its
`on_defeat` event runs. When the last party member is down the party is
defeated as in any fight: the campaign's `wipe` policy strands it and sends it
on, else the game ends. One behavior drives a group (one mind), and its
standing members act for it in the order the placement lists them. What still
sets the party body apart: only it takes held input and the party's commands,
its members belong to the roster and the save's party section, and its
formation is the campaign's, where another body names its own in its
placement.

Outside turn-based combat, a campaign may name a party `formation`: a board
of positions at local grid coordinates the members hold. A draft is planned
apart from the committed formation (`formation place <member> <x,y>`,
`preview`, `cancel`) and `formation execute` re-forms the party, in a
tactical area as a timed action each mover runs. A campaign without one (a
single avatar, a party that never forms up) has no board, and every member
may do everything.

A formation is plain coordinates, not named slots: x runs to the group's
right and y toward its rear, one per position, with 0, 0 at the centre of
the group's cell; facing north they run the world's way. A position may
carry a label and roles for display and hooks, but no rule reads a label,
and nothing in Core is keyed on front, rear, left or right: front is
whatever the group's facing makes it. One pair of functions converts
(`BoardFrame`): local to world turns the coordinate by the body's facing,
scales it by the board's pitch and adds the body's cell; world to local
undoes it. The board claims no cells and has no collision (a group is still
a one-cell body, and a body's `slot_layout` slots, its footprint in fixed
world axes, are a different thing), but every member has a point in one
space finer than cells: by default the board spans its cell, 2r + 1
positions to a cell for a board reaching r from its origin. A turn of the
group then needs no special handling anywhere. The party's board is the
campaign's formation, re-formed through the formation commands; another
group's is the formation its placement names, its members taking positions
in fill order, and the same casts, depth and hook serve both.

One rule says where blows land: a blow is a line through the board. It runs
from where the blow comes from (the striking member's own point on its
group's board, or its body's cell centre when it stands on none; for a shot,
the centre of the cell it entered from) to the struck group's centre and on until
it leaves the board, both in the struck group's local coordinates, kept
exact however finely the source falls between positions. It crosses every
position whose square it touches, in order, as the targeting line steps
from centre to centre (`GridSearch.LineCells`: where it runs exactly
between two positions, both). It passes positions that are empty or whose
holder can't be struck, and strikes the first holder who can be; when the
line crosses nobody who can be, the holder nearest the line, then nearest
the blow. A diagonal blow is a diagonal through the board, and a blow from
behind comes in at the rear. Who can be struck is the formation's
`strikeable` expression over the member (a member out of the fight never
can be), so dead and incapacitated members are passed over by the ruleset's
own definition. Reach is a line outward: a member's depth is how many
strikeable members stand straight ahead of it on the board, so a member
behind a fallen one reaches as if nobody stood there (a timed action's
`target.depth`). The draft preview
casts a blow from each neighbouring cell, so the planner shows what play
will do. A product's own screening rules sit over the cast in the
`tactics.screen` hook point, which is handed where the blow came from and
the cast's path as records of local and world coordinates: a rule such as
"a gap where a blow comes in exposes the commander" is answered from that
product's own domain, not written into Core.
Formation positions, drafts and running actions keep character IDs, so two
characters with the same name can act independently and a rename or reorder
does not move their saved position. Formation reports include the ID and a
separate display name.

A turn-based fight stands its sides on boards of the same kind. A combat
definition's `board_width` is the one thing it says: fights of this kind are
on boards, and a side with no authored board stands in lines of that many,
front line first, in the order it lists its members (each further
group starts a line, and an encounter's, partner's or summon's `row` names
the line). The party stands at its formation's positions when the campaign
has one. A ruleset's combat definition serves every campaign built on it,
formation or none. The boards face each other in one space: each centred on
its middle file, leading lines one empty line apart, the second side turned
half a turn, so its left is the first side's right. An action that says
`cast` is a blow along the true line from the striker's place to its
target's, the same cast as on the map (`BoardCast.Cast`): it can't be aimed
along a line that crosses a member of its own side still in the fight, and
it lands on the first member of the target's side still in the fight that
the line crosses, passing the fallen, so where the striker stands decides
whom a blow aimed past the front reaches. Rules can also read depth, the
line forward: `self.depth` is how many of its side still in the fight stand
straight ahead of a combatant (`BoardCast.Ahead`), and `self.row` the line
it stands on, counted back from the leading one. Nobody moves up when those
ahead fall: lines open up, so "the back row comes forward" is a result of
the board, not a rule.

Core holds one mutable owner per domain: party and characters, the campaign
position and variables, the active event, and the active combat. Commands in
(move, turn, choose option, equip, unequip, move or discard one item, use one item, combat
action) produce state changes and an observation record. The CLI and the Game
product drive the same command surface. The CLI prints observations; the Game
publishes them as projections and, later, presentation. `equip <member>
<item-id>`, `unequip <member> <item-id>` and `use <member> <item-id>` use
one-based party members and local or qualified item IDs. Gear transfers one
existing occurrence between the member's pack and their equipment; `use`
consumes one carried occurrence and applies the item's existing scene
operations to that member. `move <from> <to>` and `discard <place>` name
places: `pack/<cell>` in a shared pack, `<member>/pack[/<cell>]` (no cell: the
first free one), `<member>/<slot>[/<n>]`, or `<member>/worn` for whichever
slot takes the item; an item moved onto another swaps with it when each can go
where the other was, and one moved past a slot's empty position settles into
the first free one (`equip_item` with an explicit `slot` position refuses
instead). These commands are refused while a live
combat or another pending menu, shop, temple or training interaction owns
commands. `use` also refuses an ended adventure or an item without a `use`
definition. `reorder <from> <to>` swaps two 1-based party positions (or
`reorder <1> <2> ...` sets a complete permutation), persisted in saves and,
in a campaign without a party formation, deciding where members stand on
the party's board when a `combat` sets `board_width` (`self.row` /
`target.row`, the line counted back from the front; `self.depth` /
`target.depth`, how many still in the fight stand straight ahead). Encounters preserve per-group identity (`self.group` /
`target.group`), support optional `chance`, `group`, `row`, `identified`, and
chained `combat.partner` spawns, and pair with `enemy_group` / `ally_group`
targeting, mid-combat `summon` reinforcements, and `unknown_name` /
`unknown_sprite` / `unknown_icon` enemy presentation revealed via
`identify_enemies`.

Every random draw goes through the Kernel's `ITalesRandom` (`DeterministicRandom.Shared`)
with an explicit seed, so the CLI, desktop Game and any future web host produce
identical seeded rolls and saves. A transcript records seeds, commands, rolls
and outcomes.

**Saves** record the resolved module set (ID and version for each, and the
content identity of each module loaded from a packed container) and the
campaign state. They are files for the CLI and named slots in Engine
persistence for the Game; `tales play --store` reads and writes the same
slots.
Command *n* of a campaign rolls on its own random scope, so a game saved and
resumed rolls exactly as one played straight through. Loading prefers the
exact copies the save names (version and, where recorded, identity) and
otherwise takes what is installed. The loaded content is trusted, so a save
under a changed module set loads with warnings (`tales play` prints them as
`warning[...]` and lists them as `warnings` in `--json`; the Game adds them to
its log), and it is refused only where going on would leave the game without
something it needs:

| The save names | Load |
| --- | --- |
| a module at another version, or with other content (both identities known) | warns `save.modules` |
| a module that isn't in the save but is loaded | warns `save.modules` |
| a module, or an added extension, that isn't loaded | refuses (`save.file`), naming each, with `--extension` for an extension |
| a definition no longer in the modules: a pending menu, check, payment, shop, temple, training, tavern or ask, a viewed event, pending loot or a pending event, a floor item or its area, an item carried, packed, equipped or in the vault, a spell known, memorised or prepared, a milestone or level feature, a condition or a track value, casts left for a spell, an asset, a vault currency or the open vault event, an actor's area or actor, or its cell off the map | warns `save.dropped` and goes on without it (a track left out starts at its start value) |
| the area the party stands in, the campaign, a party member's class or race, or a value in the wrong shape | refuses (`save.file`, or a section's `save.section`), naming the definition or field |

A hosted game's view is read in the save format too, but stays exact: a
guest shows it only when every module the host plays is installed at the
same version and content and nothing else is loaded; otherwise it names the
differences and offers to install the first missing one from the host's
sources.

Saves are temporary development data until Tales has players: a format change
raises the section's version, old saves are refused, and nothing migrates them.

Every character in a campaign has one permanent ID. A `character` definition
that joins the party gives `<module>.<id>` and is one person, who joins a campaign at most once;
everyone met from it (an encounter's, a body's) gets `<module>.<id>.<number>`; a
player's or imported character gets `<name>.<number>` from a counter that only
goes up. A character written inside another definition gets
`<module>.<definition>.<id>`, and one a script makes with a key gets
`<calling module>.<id>.<key>`, so modules can't take each other's names. Two
sources can still spell one ID (a key and an inline character of the same
name); the second is refused with both named. Keys and inline names start with
a letter, so they never read as a number. Scripts name characters by ID only;
a player's command also takes a party number or an unambiguous name
([migrations/characters-by-id.md](migrations/characters-by-id.md)).

A domain gives characters state of its own by registering a
`CharacterCapability<T>`: a name, a definition shape and check, a versioned
save form, a copy and a script view. The state lives on the character, so it
is copied, saved and removed with it, and a character without the capability
stores nothing for it. `tales schema character-capabilities` lists what is
registered.

The `party` section writes each campaign character once in `characters`.
Each of its `parties` holds its members' IDs in order, its leader, where it is
and what it carries in common; one of them is the player's, unless the campaign
has a single `player`. The reserve and stranded lists contain character IDs, and
the selected member is also an ID. `positions` says where each character who is
somewhere by itself stands. The saved
counter and the record of what each named ID was given to keep a removed
character's ID from being given to someone else. Character-scoped maps and bitsets address this
collection by ID, including characters outside the active party.
The canonical condition target for a character is `character:<id>`; personal
items use `pack:<id>:<cell>` and `worn:<id>:<slot>:<position>`, and the shared
stash uses `stash:<party-id>:<cell>`. Nested container slots append `/...`.
These addresses keep their owner across party reorder or dismissal. They still
name a location within that owner, so re-read an item address after moving it.
The `pack` and `balances` script slices key `by_member` by character ID.

A creature's durable combat state (its tracks, conditions with their bound
values, turns left in a fight, timers in exploration steps, campaign days and clock
milliseconds, casts left and defeat) has one saved form, written with each
party character and, for a tactics body's members, in the `tactics` state
section with the body. The tactics domain acts on that state itself, so a
game saved between any two steps resumes the fight with nothing lost. Turn state that belongs to tactical play (action timelines,
reservations, facing, readiness) is not part of it. A clock-millisecond timer
is authored on the operation that applies the condition: `apply_condition`'s
`duration_ms`, for a timed action's hit, an event, an item or a spell, ends it
when the campaign clock reaches it, in a real-time or stepped area, in place of
the owner's `duration_days` or `duration_steps`. A turn-based action uses
`rounds` instead, and the check refuses `duration_ms` there
(`action.duration-ms`).

What the party has found, opened, dropped and explored in the grid world
(secret doors, illusory walls, opened doors, trigger-opened and -closed
cells, held pressure plates, floor items, explored cells) is the `features`
state section. A found secret, illusion or door whose map edge no longer
holds one, a cell or plate key whose area is gone, and a floor item whose
area or item is gone, are dropped with a warning.

## Procedural generation

Procedural generation serves three uses with one mechanism: an agent's first
pass at content (a level to refine by hand), compact content expanded when a
module loads, and bounded variation at runtime (a dungeon floor per depth, a
room picked from a few authored ones, a shop's stock per day). It is not
"noise soup": most generation assembles and varies authored pieces under
rules, and noise is one tool among several.

**A generator is data, and its output is ordinary definitions.** A
`generator` definition (campaign or extension modules) is an ordered stack
of **layers** over a working **canvas**. Each layer runs one **step** from a
fixed Core vocabulary, and the rules for where and how often it applies are
expressions. The finished canvas is **emitted** as the same area, tilemap,
cell and entry JSON an author writes by hand, and that JSON goes through the
same reader and checks as any other definition. So validation, `module
inspect`, `module graph`, the map and tilemap owners, rendering and saves need
nothing new, and an agent can read, diff and edit whatever was generated.

```
generator (layers of Core steps + expression rules)
      │ seed + params
      ▼
canvas: terrain, regions, numeric channels, edge marks, features
      │ emit: first_person edge map | overhead tilemap
      ▼
ordinary definition JSON ──► same reader and checks
      │
 bake to files      expand at load        instance at runtime
```

- **Canvas.** A width × height grid. Each cell has a **terrain** (one of the
  generator's declared terrains, each solid or passable, with a glyph for
  text output), a **region** number (0 for none; rooms and labelled caves get
  their own), and named numeric **channels** (noise and other fields, 0 to 1).
  Edges between cells can be marked as doors or openings, which first-person
  edge-wall maps need. **Features** are named points (an entry, an exit, a
  room centre, an altar) that later layers and the emitter read. The canvas
  implements `IGridTopology`, so `GridSearch` pathfinding, flood fill and line
  of sight work on it unchanged.
- **Steps are a fixed vocabulary, added in Core.** Like operations, each step
  has a shape (its fields, described by `tales schema gen-steps` with an
  example) and one C# method; a layer is `{ "id", "step", ...fields }`. Adding
  a step is one shape and one method, with no registry or discovery. The first
  steps are `fill`, `noise`, `cellular`, `regions`, `rooms`, `connect`,
  `stamp`, `scatter`, `place` and `wfc`. A new step lands when a module
  needs it.
- **Noise is composable and pluggable.** A `noise` step writes a channel
  from a noise object: a basis (`value`, `gradient`, `cellular`, `white`)
  or a combinator (`fbm` with standard, ridged or billow octaves, `warp`)
  wrapping other noise objects. Adding a noise kind is one shape and one
  class. Rules then read the channel (`cell.value.height > 0.6`), so
  thresholds, biomes and masks are expressions rather than more steps.
- **Integer arithmetic.** Generation math, noise included, is Q16.16 fixed
  point. Authors write decimals (`"gain": 0.5`); Core converts them once.
  Fractal noise only needs coarse precision, and integer math gives the same
  bits on every platform, including a future web client, where `Math.Sin`
  and `Math.Pow` need not.
- **Rules are expressions.** Step fields read the `gen` root (`gen.width`,
  `gen.height`, `gen.param.<name>`, `gen.count.<feature>`, `gen.cells.<terrain>`)
  and, in per-cell fields such as `where`, `weight` and `chance`, the `cell`
  root (`cell.x`, `cell.y`, `cell.terrain`, `cell.is.<terrain>`,
  `cell.region`, `cell.region_size`, `cell.value.<channel>`,
  `cell.near.<terrain>`, `cell.border`, `cell.distance.<feature>`). Terrain,
  channel and parameter names are checked against the generator's
  declarations when the module loads. Dice in generator expressions draw from
  the layer's own keyed scope (per cell in per-cell fields), so `"count":
  "1d4 + 4"` is reproducible.
- **Fragments.** A `fragment` definition is a small authored piece: glyph
  rows and a legend mapping each glyph to a terrain, optionally with a
  feature, which the generator's `emit` turns into an entry or area cell
  fields (an event, a zone); a space keeps whatever the canvas has. The `stamp` step places fragments where they fit and their
  rule holds. Fragments are how generation stays Gold Box-like: hand-made
  rooms, vaults and set pieces, assembled and varied.
- **Required checks.** A generator's `require` list runs after its layers:
  `connected` (features reachable from each other over passable cells) and
  `holds` (a `gen` expression, such as `gen.count.room >= 4`). A failure
  starts the next attempt; the generator declares how many attempts it gets,
  and running out is an error naming the check, seed and instance. A layer
  that can't finish (a `wfc` layer out of tries) fails its attempt the same
  way, and running out then names the layer.
- **Emitting.** `emit.view` picks the output. `first_person` writes an edge
  map: walls between solid and passable cells and between different regions,
  openings or doors where layers marked them. `overhead` writes a `tilemap`
  with each terrain's tileset glyph (and a door glyph), over a ground layer
  when `emit.ground` names one, so the existing autotiler draws it.
  `emit.area` holds the other area fields (name, wall set, lighting) as
  written. Features with an entry name become area
  entries, and features with cell fields become area cells. One layout
  generator serves both views. For a `voxels` area `emit.voxels` says how
  deep and high each terrain is and how its walls are dressed, and stands
  props and pieces of the area's voxel kit where features are.

**Seeds.** Generation never draws from a play command's stream
(`tales.play.n`) or a fight's. Every draw is derived from a scope:
`tales.gen.<generator>.<instance>.<attempt>.<layer id>`, from the bake's seed
or the campaign's seed, through `ITalesRandom`. Sequential decisions in a
layer (placing rooms) use a stream on that scope; per-cell decisions and
noise lattices use a fixed integer hash of a 64-bit seed drawn from that
scope, so one cell's draw doesn't depend on any other's. Consequences:

- Layers are keyed by `id`, not position, so inserting or editing a layer
  leaves the other layers' draws alone; scatter in one place doesn't move
  when a cave changes shape somewhere else. That is what makes iterating on
  one layer at a time workable.
- Generation is a function of the generator definition, the seed, the
  instance key and the parameters, and nothing else: no clock, no command
  count, no iteration order of a hash table.
- At runtime the instance key (`floor_3`) and any parameters read from the
  campaign (evaluated once, when the instance is made) are what a save keeps.
  Loading regenerates the content. A save already pins every module's
  version and content identity, so regeneration is exact, and a save is
  tethered to the generator it was made with, as it is to every other
  definition. `tales gen run --seed <the save's seed> --instance floor_3`
  reproduces what that player saw.

**Three ways to run a generator.**

| Mode | Seed | Output | Checked by |
| --- | --- | --- | --- |
| Bake (authoring) | `--seed` | Definition files in the module, plus a recipe (generator, seed, instance, params) in `source/gen/` beside a README | `module validate`, as any file |
| Expand at load | written in the referencing definition | In-memory definitions, composed like `scene` lowering | full validation when the module loads; visible in `module inspect` |
| Instance (runtime) | campaign seed + instance key | campaign-scoped definitions added on top of the module set; the save keeps key and params | the generator's own load-time checks, plus `tales gen sample --check` over many seeds |

A generator can also run **onto existing content**: an authored area is read
into the canvas, its hand-made cells are locked, and layers write only what
is unlocked. That is the layered authoring loop: draw a layout by hand and
run only the dressing and encounter-placement layers, or generate a layout,
fix and lock parts of it, and run the later layers again.

- `tales gen run|bake|sample --onto <area file>` reads one area definition
  from a file, normally `source/gen/<id>.onto.json` so the hand-made version
  stays apart from the baked one and can be baked onto again (the recipe
  records it). The result keeps the area's ID and its own fields.
- A cell is hand-made unless it reads as the generator's first (starting)
  terrain. In a first_person map a cell reads as that terrain when no entry
  can reach it through the map's openings; reachable cells read as the first
  passable terrain, each connected part is one region, and its edges are
  marked wall, opening or door (secret, illusory and one-way edges count as
  doors). In an overhead tilemap each cell reads as the terrain whose glyph
  is topmost in its layers (`emit.door` reads as the first passable terrain).
- A locked cell keeps its terrain and region, and an edge between two locked
  cells keeps its mark. Rooms, fragments and corridors stay off locked
  cells, except that corridors walk hand-made floor through its own
  openings and may open a new edge from it to generated floor. Features may
  still be placed on locked cells (dressing), but not on authored entries or
  cells, which become features themselves. Rules read `cell.locked`.
- Writing back, the authored text is kept wherever it is only about locked
  cells (interiors, edges between two of them, outer edges), and an overhead
  area keeps its own layers on locked cells; entries and cells merge by name
  and position with the authored ones winning.

Runtime variation comes in three sizes, all on the same seeds: a variable's
initial value picked once per campaign (which town holds the relic) with
existing `when` guards doing the rest; slots in an authored area filled from
a set of fragments per instance; and whole layered generators (floors keyed
by depth, stock keyed by `campaign.days`).

**In modules and play.** What exists:

- **Expand at load.** An area with `generate` (`generator`, `seed`, optional
  `instance` and `params`) instead of a map is made while the module set
  loads. A first build without such areas runs the generators (its problems
  are dropped); each emitted area has the authored fields written over it
  (entries by name, cells by position, other fields whole) and is read with
  the authored file and path, then the full build checks everything.
  Problems with `generate` itself name `$.generate.<field>`; problems in the
  emitted area are prefixed with the generator, seed and instance.
- **Runtime instances.** A teleport names `generator` instead of `area`,
  with `instance` (an expression giving a whole number or text such as
  `campaign.var.depth`; keys are lowercase letters, digits and underscores,
  default `main`) and `params` (number expressions). The first visit
  evaluates the params, makes the area from the campaign seed and the key,
  and adds it to the campaign as `<emit id or generator id>_<instance>` in
  the generator's module; area variables start and floor items are placed
  as for any area. Later visits to the same key reuse it. The checker
  requires the entry in `emit.entries` and the params among the generator's.
- **Rules per campaign.** The runner owns its rules: the module set's plus
  its generated areas (`RuleSet.With`, a rebuild without re-reading module
  files, with the module set's own definition objects so state keeps
  pointing at them). Hosts read `CampaignRunner.Rules` (the Game's
  `GameSession.Rules`) for anything about play.
- **Saves.** The generation domain's `generated` section keeps
  `{ "areas": [{ "generator", "instance", "params" }] }` in the order they
  were made. Loading makes them again from the save's seed before any section
  reads, so the position and other state can be in them and a save inside a
  generated floor resumes exactly; a generator the modules no longer have is
  a save problem at `$.sections.generated.state.areas[i]`.
- **Picks.** A campaign variable gives `pick` (values with weights) instead
  of `initial`; a new campaign draws one with `DrawKeyed(seed,
  "tales.campaign.pick", <variable>)`, so adding draws or variables
  elsewhere leaves it alone.

`sample-crypt` shows the runtime shape: a stair at depths `[0, 1]` sets
`depth` and enters a catacomb floor keyed by it, each floor's exit goes one
deeper and its entry one up (back to the crypt from floor 1), and the
ossuary branches on a picked `relic_floor`.

**Wave function collapse.** A `wfc` step is the simple tiled model with
the generator's terrains as its tiles; for overhead output a terrain already
is a tileset glyph (its own or `emit.tiles`'), so one vocabulary serves both
emitters.

- **Rules.** Which tiles may sit side by side comes from `example`, rows of
  terrain glyphs where every horizontal and vertical pair is allowed the same
  way round, from `neighbours`, terrain to terrains allowed beside it in any
  direction, or from both.
- **Weights.** `weights` are per-cell expressions read before the layer
  starts, so earlier layers steer it (`"water": "if cell.value.wet > 0.6 then
  40 else 0"`). A tile weighing 0 is never placed on that cell; without an
  entry a tile weighs the number of times the example shows it.
- **Fixed cells.** The cells it fills are those `where` holds, less locked
  ones. Every other cell keeps its terrain, and one holding a tile narrows
  its neighbours.
- **Order.** The cell with the fewest tiles left goes first (ties drawn), its
  tile is drawn by weight, and the choice is propagated. Using the fewest
  tiles left rather than Shannon entropy keeps the arithmetic integer.
- **Tries.** A cell left with no tile is a contradiction. The layer starts
  again from the same start with the next try's scope (`<layer>.try.<n>`), so
  raising `tries` never changes a result that an earlier try already made.
  When the start itself leaves a cell nothing, the layer fails at once and
  names the cell and the kept cells beside it, since no draw can help.
- **Structure.** Large-scale structure comes from earlier layers through
  weights. `ultima-vale`'s `brookside` meadow shows the shape:
  - noise channels mark wet and wooded ground;
  - `wfc` keeps water among flowers and pines among grass;
  - a `fill` grows over water cells too small to be a pond.

Overlapping patterns (N × N windows) come only when a module needs structures
that adjacency alone can't hold, such as cottages.

**Workbench.** The Studio Workbench's Procgen tab is for watching and tuning
a generator: pick a generator, seed, instance and run params (it opens on the
seed a bake recorded); step through the canvas after each layer as terrain,
regions or a channel heatmap, with features and marked edges; change any of a
layer's values (numbers, text, expressions, true/false) and see it run again;
compare a second seed side by side; and write the changes back into the
generator file. A run whose attempts all fail their checks shows attempt 1
unchecked beside the failure, which is what there is to tune. Review pins on
the generator (`generator:<module>:<id>`) sit beside it and go stale when its
file changes. It is not a node-graph editor: the layer list stays the authored
structure.

Each action has a CLI form, which the view prints:

- A change not yet written is `tales gen run --set <path>=<value>` (also on
  `sample`): the module loads and checks with the change in memory.
- Writing is `tales gen set <generator> --module <dir> <path>=<value>...`. Paths
  are the JSON paths diagnostics print (`$.layers[2].noise.scale`,
  `$.params.depth`); a value is JSON when it parses as JSON and text otherwise.
  `GeneratorEditor` in Core replaces only the bytes of each value (or adds a
  field at the end of its object), so the rest of the file keeps its layout.
  It writes only when the module validates with the changes, and it lists the
  `tales gen bake` commands, from `source/gen/` recipes, that would bring
  baked areas up to date. It refuses `$.type` and `$.id`.

The Workbench save and `tales gen set` are the same code.

## CLI

`tales` is how agents author and test modules. Every command accepts
`--json` and returns structured results. Errors name the module, file, JSON
path and the rule that failed. Module directories resolve through
`--modules <dir>` and a workspace `tales.json`.

For the data above, `tales schema item --json` and `tales schema events
--json` print the accepted fields and examples. A malformed consumable points
to its `$.use.operations[i]` field or `$.use.duration_days`; a malformed spell
reward member points to `$.member`; shop stock and buying policy diagnostics
point to `$.items[i].stock`, `$.buying.fraction`, `$.buying.balance` or
`$.buying.max_value`. The command help shows the same `use <member> <item-id>`
play syntax.

| Command | Purpose |
| --- | --- |
| `tales schema [type]` | Print a definition type's fields, an example and the available operations and expression functions. This is the agent's format reference. |
| `tales workspace new <dir>` | Create editable canon/art/prompts/scripts directories and a workspace manifest with separate runtime module and generated output locations. |
| `tales workspace inspect [path]` | Find the nearest workspace and report its authored modules, dependency paths, editable roots and generated locations. `tales schema workspace` describes the manifest. |
| `tales workspace build [path]` | Validate the explicit runtime modules, report included files and unresolved dependencies, and replace generated staging while preserving editable source. |
| `tales workspace export [path] [--web <dir> [--page <page>] [--start <campaign>]]` | Build first, then pack each staged module independently through the pinned Engine packer into generated exports. With `--web`, also copy the release's prebuilt browser page (or `--page`) into `<dir>` with the exported containers and the required ones it doesn't carry, listed in its bootstrap for the page to install, opening on the workspace's campaign. |
| `tales workspace pack [path] [--out <dir>]` | Repack the changed modules for a browser playtest page, as the desktop Game repacks a `TALES_WORKSPACES` workspace (a module with errors keeps its last good container), and list them with the Game's notes in `workspace.json`; the page installs them and refreshes with `talesWorkspace.reload()`. |
| `tales module new <kind> <id>` | Scaffold a module. |
| `tales module validate <path>` | Check the manifest, types, references across `requires`, expression types, asset coverage and patches. |
| `tales module inspect <path> [selector]` | Show resolved definitions after dependencies and patches. |
| `tales module deps <path>` | Show the resolved dependency graph and versions. |
| `tales eval <expr> --module … [--context …]` | Evaluate an expression or check, for example a level-5 fighter's THAC0 or a saving throw against a given spell; a context creature can be a saved character (`{"self": "@brom.json"}`). |
| `tales character new\|skills\|level …` | Create a character (including starting equipment and a staged skill-choice draft), commit its profession/personal skill points, or advance it under an experience ruleset. |
| `tales character milestone\|mark\|improve …` | Apply milestone choices, record a successful skill use, or roll marked-skill improvement under the selected advancement kind. |
| `tales map render <area>` | Print an area as text: edge walls, doors, triggers and entry points. |
| `tales gen run <generator> --module <path> --seed N [--instance <key>] [--param name=value] [--set <path>=<value>] [--through <layer>] [--trace]` | Run a generator and print the canvas as glyph rows (after each layer with `--trace`) and the area it emits; `--set` tries a change to the generator without writing it. |
| `tales gen set <generator> --module <dir> <path>=<value>...` | Write changes into the generator's file, keeping its layout, once the module validates with them; list the bakes to redo. |
| `tales gen bake <generator> --module <dir> --seed N [--out <file>] [--force]` | Write the emitted area into the module, once the module validates with it, and its recipe into `source/gen/`. |
| `tales gen sample <generator> --module <dir> --seeds A..B [--set <path>=<value>] [--check]` | Run many seeds and report attempts, region and feature counts and walking distances; `--check` validates every emitted area. |
| `tales sim combat --encounter … --party … --seed N [--runs K]` | Run a headless combat, or K of them, and report outcomes and distributions. |
| `tales sim world <campaign> --days N [--trace] [--until …] [--seeds K] [--check-splits]` | Pass a campaign's time with nobody playing, printing each group's wakes. `--check-splits` proves that jumps, smaller waits, reloads and clock steps give the same world, or names the first moment they don't. |
| `tales play --campaign … --seed N [--script file] [--fail-on-refusal]` | Play from a command script or stdin and emit a transcript. Use `use <member> <item-id>` for a carried consumable; `--fail-on-refusal` turns a scripted refusal into a diagnostic and exit code 1. |
| `tales module pack <path> [--output <file> \| --install]` | Validate a module and export it as an independent content container (through the Engine's `rusty pack-content`). |
| `tales module graph <path>` | Build the campaign navigation graph, 2D area topology, event/scene flow, tilesets, asset usage and reachability diagnostics. |
| `tales workbench <path> [--port <n>] [--puppets <dir>]` | Serve the local Studio Workbench SPA (Flow Overview, 2D Maps, Events & Scenes, Art & Assets, embedded Puppet Studio, FX Studio, Procgen, Review Queue, Diagnostics, and browser-streamed Playtest). |
| `tales review list\|show\|set\|resolve\|clear <path>` | Read and update Workbench review pins (and discovered `puppet-studio` spatial review flags) with file/JSON-path provenance. |
| `tales puppet status\|flags\|build\|bake\|heal\|export-sheet` | Bridge standalone `puppet-studio` workspaces: inspect audits/flags, run builds/bakes, and export tight-union uniform multi-clip `media: "sheet"` assets. |

Golden transcripts from `tales play` and `tales sim` are the main
regression checks for module and rules behavior.

## Engine integration

- **Content and module loading.** `src/RustyTales.Game/Content/` is the product
  content root (carrying Tales' shared `.wgsl` product shaders and zero built-in
  demo campaigns). Campaigns, rulesets, and art packs load as Engine `.rpak`
  containers from the module library (`InstalledModules`) or mounted workspaces
  (`TALES_WORKSPACES`, packed automatically on launch/Refresh by
  `tales workspace launch` or `TALES_WORKSPACES=<workspace> rusty dev`), and
  Core loads definitions from the bundle files through the same loader the CLI
  uses on directories.
- **Input.** The DOM claims one declared payload intent for its actions; keys
  map to declared digital intents for moving and choosing. Play commands are
  the CLI's text commands, so the play part of a Game session is a valid
  `tales play` script (the party itself is made in the Game).
- **Presentation.** The Engine renderer draws areas and figures from
  asset-module art through pluggable area and figure renderers
  (`tales schema renderers`):
  - Area renderers support classic first-person wall-set meshes (`edge_walls`),
    2D overhead tilemaps (`tilemap`, batched multi-layer `AreaMesh.Tilemap`
    with alpha-cutout overlays, orthographic follow-camera and party leader),
    retained directional voxel dungeons (`voxels`, breakable and dressed in
    relief by a `voxel_kit`), streamed heightfield plus
    vegetation terrain (`terrain`), and modular `.glb` mesh-kit ("prefab
    tilemap") levels (`mesh_kit`, combining placed pieces from edge-wall maps
    and/or auto-tiled 2D glyph layers into one material-grouped area mesh). An
    event's picture, else the cell's backdrop, shows over the view window,
    animated when it is a sheet.
  - Figure renderers support billboard sprite sheets (`billboard`),
    8-angle directional still sheets (`directional_stills`), GPU-skinned
    Bone-Local VDTM puppets (`vdtm`, with orbit color/depth atlases and
    modular outfit/head wardrobes), and rigged glTF models (`rigged_glb`,
    with socketed equipment/attachments and phase-timed clips). A cell's
    `prop` names a figure and, optionally, a campaign condition that hides it
    (an opened chest, a defeated guard). Tactical combat uses side-view or 3D
    figures under an orthographic top-down camera (with either
    perimeter/projected dungeon stone walls or a tiled battlefield floor),
    while `first_person` and `side_view` modes frame enemy/party ranks over
    stage backdrops.
  - Sprite sheets carry named animations (`idle`, `attack`, `hit`, etc.)
    and may be authored directly or exported from standalone `puppet-studio`
    rigs; the sheet's frames also serve as pictures, icons, and fallbacks.
  - Event sounds and music play through Engine audio on its Sfx and Music
    buses, with player volumes for each.
  - The DOM draws text, menus, built-in overlays, and declarative module
    panels around the view. A **skin** (an assets- or campaign-module
    definition) restyles them: named theme colours, custom UI font assets
    (registered via Engine `UiFontRequest`), a tiled panel picture, a frame
    and button faces cut into nine by a slice, and title art. A campaign
    names its skin and the player may pick any installed one. A skin may also
    set the panels' proportions (`layout`: log share, side column width,
    text, control and portrait scales, and the window shapes where the
    arrangement changes), which the player's own layout overrides. Module
    images reach it as Engine UI image URLs (portraits, icons), and pictures
    over the view are renderer sprites.
- **Persistence.** Saves go through `ProductStateStore` in one Engine
  persistence scope, as the same JSON `tales play --save` writes. The
  player's options and keys are the Engine's to keep; the list of saves is one
  record in a scope of its own.
- **Releases.** `rusty build --pack <dir> --compress` ships the product with
  its content as one zstd-compressed `.rpak`.
- **Independent module export.** `tales module pack <module-dir>` validates
  a module with its requirements, then packs it with the pinned pair's
  `rusty pack-content --compress` into `<id>-<version>.rpak`; `--install`
  writes it into the module library (`$TALES_MODULE_LIBRARY`, else
  `$XDG_DATA_HOME/rusty-tales/modules`, else
  `~/.local/share/rusty-tales/modules`). An installed container opens at run
  time as an ordinary bundle with `ProductContentBundle.OpenContainer`, so
  ruleset, asset and campaign modules ship and install separately. The Game
  offers the modules in its library beside its own bundles; the CLI finds
  `.rpak` files in its search directories and takes one as a module path.
  A container and a source directory of the same module version with the same
  content are one module; with different content they are ambiguous.
  Replace an installed container by renaming a new file into place (`rusty
  pack-content` does), never by rewriting it while open. Don't write a local
  container format or archive reader.
- **Pure Kernel and Core, and the CLI.** Neither `RustyTales.Kernel` nor
  `RustyTales.Core` references `Rusty.Engine`. The Kernel provides the pure-C#
  deterministic RNG (`DeterministicRandom.Shared`), `IModuleContainerOpener` and
  `IStateStore` (`FileStateStore`), and Core puts `SaveSlots` and
  `CharacterStableStore` over it. Both the CLI and the
  desktop Game use `DeterministicRandom.Shared`, so a seed and script reproduce
  identical rolls, saves and combat continuations across CLI, desktop Game and
  any future web client. The CLI keeps `RustyEngineToolHost` strictly
  for reading `.rpak` containers, in process and one entry
  at a time, and accessing `--store` Engine save slots; `module pack` and
  `module release` read a packed container's identity with
  `rusty inspect-content`.

## Non-goals

- A full interactive visual campaign editor inside the Game (authoring is
  CLI-first via `tales`; `tales workbench` is a read/review inspection tool
  with embedded Asset Studio viewers, not a primary editor).
- Loading untrusted or dynamic C# code from modules at run time. Modules use
  data and bounded TypeScript (with complexity and reuse living in ruleset and
  extension modules); work moves into `RustyTales` C# only when a shared
  operation is missing, Tales must own simulation/resource lifetime, or
  measurement proves TS too expensive.
- A general-purpose unbounded scripting language. Expressions plus fixed
  operations come first; scripts make bounded, deterministic decisions at the
  hooks, events, commands, and timers domains offer, and change state only
  through their declared fields and domain operations.
- Runtime compatibility with UA/Dungeon Craft or FRUA binary formats (the CLI
  includes one-way importers that convert them into standard Tales modules).
- Automatic save migration across breaking module versions (incompatible
  upgrades warn via `save.modules` and drop missing references cleanly).

## Ruleset-bound character stable and campaign import

Player characters belong to their **baseline ruleset** rather than a single
campaign module, so a hero rolled or levelled in one adventure can be exported
to the player's persistent **character stable** (stored in Engine persistence
under `tales-stable`, apart from campaign save slots) and imported into any
other campaign built on the same ruleset.

- A campaign definition may declare an optional `import` policy:
  `allow_higher_level` (boolean; default `false`, scaling imported heroes cleanly
  down to level 1 with XP reset and level-1 tracks/spells; a level 1 hero loses
  only experience that already pays for level 2) and optional
  `max_level` (integer cap when higher-level import is allowed).
- `CharacterImport` (and `tales character import <file> --module <path>`)
  follows a **fail-open, logged mapping** model: only structural JSON errors or
  a mismatched baseline ruleset refuse import. Missing campaign items,
  disallowed items under tweaked rules, tweaked attribute limits, excess
  levels/spells/features, campaign-transient conditions/perception, and art
  packs without a matching portrait ID are mapped to the closest legal state in
  the target module set, with every adjustment recorded in the import log.
- Import reads with `CharacterFile`'s own field readers, so a field added there
  is imported without more code. A hero the target allows as it is keeps every
  choice; only what belongs to the last campaign (timed conditions, perception,
  casts left, spent prepared spells, forfeited experience) is cleared. The
  Game's stable, the roster and the CLI all import this one way.
- Strict `CharacterFile.Read` remains unchanged for campaign saves and exact
  module-set checks once a character has entered a campaign.
