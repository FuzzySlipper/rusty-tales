# Authoring workspaces

An authoring workspace keeps editable material beside the runtime module
directories that will be played and exported. Create one with:

```bash
tales workspace new my-campaign
```

The generated `tales.json` has two path lists:

```json
{
  "modules": ["modules"],
  "authoring": {
    "modules": ["modules/my-campaign", "modules/my-art"],
    "staging": ".tales/staged",
    "exports": "exports"
  }
}
```

The top-level `modules` entries are the dependency search directories used by
all existing module commands. `authoring.modules` is the explicit list of
runtime module source directories owned by this workspace. A source directory
contains `module.json`, runtime definitions and approved runtime media, along
with any required licence and provenance files. Keep canon, prompt trials,
reference images, rejected images, scripts and other scratch material in the
editable roots outside those module directories.

`tales workspace build <path>` validates every explicit authored module with
the normal Core module loader, resolves its requirements from the workspace
search paths, and replaces `authoring.staging` with one directory per authored
module. Its JSON result lists every included runtime file and reports
unresolved requirements with the owning module, manifest path and JSON path.
The generated staging and export paths must not overlap module sources, module
search directories or editable roots; this is checked before either generated
tree is cleaned.

`tales workspace export <path>` runs the build first, cleans the generated
export directory, and independently packs each staged module as
`<id>-<version>.rpak` through the pinned Engine `rusty pack-content` command.
The output lists each generated container. A failed build leaves source and
editable files untouched and does not pack a new export.

`tales workspace install <path>` builds the same way and packs each staged
module into the Game's module library instead (`$TALES_MODULE_LIBRARY`,
else the XDG data directory), replacing the same versions installed before.
Press Refresh on the Game's title screen to see the campaign without a
restart.

To play a workspace while editing it, without installing, start the Game with
`TALES_WORKSPACES` naming the workspace directory (several separated like
`PATH`). Each title listing builds it, repacks only modules whose content
identity changed into `.tales/game/`, and offers those in place of installed
copies with the same IDs.

Use `tales workspace inspect` to see the resolved paths and authored module
manifests, and `tales schema workspace --json` to discover the contract and
the build/export commands from the tool itself.

## Native module domains

A module may carry its own C# domain in a `native/` folder, declared in its
`module.json`:

```json
"native": { "domain": "Volley.Native.VolleyDomain", "game": "Volley.Native.Game.VolleyRenderers", "sdk": "^0.1.0" }
```

- `native/` (outside `native/game/`) holds the domain: a class implementing
  `RustyTales.Sdk.ITalesDomain` with a public no-argument constructor, and
  whatever it uses. It compiles against `RustyTales.Sdk` and the Kernel only.
  Its `Register` adds definition types, save sections, commands, facts,
  projection slices, sights, clock steps, generator steps and renderer kinds, the
  same contracts the built-in domains fill (`tales schema domains`).
- `native/game/` holds the Engine renderers for the renderer kinds the domain
  declares: a static class with `public static void Register(RendererRegistry renderers)`,
  named by `game`. Only the Game compiles it, against `Rusty.Engine` and
  `RustyTales.Presentation.Scene`; the Game refuses to start when a declared
  kind has no renderer. Leave `game` out when the domain declares no kinds.
- `sdk` records the `RustyTales.Sdk` versions the domain is written for.
  Nothing checks it yet: a baked domain compiles with the Sdk it runs on, so
  a mismatch is a build error.

Baked code is linted for determinism (RS0030): no `System.Random`, wall
clock, threads or tasks, or `System.IO` file access. Use the context's dice,
the generator layer's `Random`, definitions and save sections.

`native/` is part of the module: staged, packed and in its content identity,
so a save made before a domain change loads with the usual "module changed"
note. The domain's save section carries its own version.

A Tales build bakes the native modules of the workspaces it is given:
`TalesWorkspaces` (an MSBuild property) or `TALES_WORKSPACES` (the
environment variable the Game reads the same workspaces' content from),
several separated like `PATH`. Every module in a workspace's
`authoring.modules` that declares `native` is compiled in, and the
registration list is generated from the manifests. Nothing is discovered or
loaded at run time, and without either setting nothing is baked:

```bash
dotnet build src/RustyTales.Cli -p:TalesWorkspaces=<workspace>   # a baked tales
TALES_WORKSPACES=<workspace> rusty dev                           # a baked Game, serving the workspace
```

`rusty dev` watches each baked module's `native/` folder and rebuilds and
restarts the Game when it changes; `continue` then reloads a save. A tales or
Game built without the domain refuses the module with `native.not-baked`,
naming the command that bakes it. `tales workspace build`, `export` and
`install` load authored modules under the running tales's domains, so run
them with a baked tales.

## Scripts

A module may carry TypeScript for small decisions at the points domains
offer, declared in its `module.json`:

```json
"scripts": { "files": ["scripts/drill.ts"], "state": { "smoke": false, "volleys": 0 } }
```

`tales schema scripts` lists the hooks, events, operations and roots the
running tales's domains offer, and the script API. The volley fixture's
`modules/volley-tale/scripts/drill.ts` is a worked example.

Scripts are checked and compiled at the tool boundary. `tales module
validate`, `tales module pack` and `tales workspace build`, `export` and
`install` write `scripts/out/` beside the sources: `tales.d.ts`, generated
from the registered domains and the loaded definitions (so an unknown ID is a
type error), a small standard library without `Date` or `Math.random`, a
tsconfig, and one `.js` per script. They run the pinned TypeScript
(`npx --package typescript@5.9.3 -- tsc`, under `cmd.exe` on Windows), which
needs Node.js 20 or later, and skip it when nothing it reads has changed.
Git-ignore `scripts/out/`.

The Game and `tales play` load only the compiled JavaScript and never run
Node. A packed module carries it. A loose module served by `rusty dev` uses
what `tales module validate` last wrote: run it again after editing a script,
then reload; a module whose JavaScript is missing doesn't load
(`script.not-compiled`) and says so.

## Pairing a repository with Tales

A repository that keeps its own modules and native domains (Rusty Rifles,
Crawler, Underworld) is an authoring workspace of its own, and builds on the
Tales it records. Lay it out as:

```text
my-game/
  tales.json                 modules, authoring.modules, and "tales": { "repository", "commit" }
  tales.mjs                  the driver `tales workspace pair` writes
  modules/my-game/
    module.json              "native": { "domain": "MyGame.Native.MyGameDomain", "game": "MyGame.Native.Game.MyGameRenderers" }
    native/                  the domain: MyGameDomain.cs, its state, commands, generator steps...
    native/game/             its Engine renderers
    *.json                   definitions
  modules/my-game-art/       an assets module
```

From a Tales checkout at the commit you want, record it and write the driver:

```bash
dotnet run --project src/RustyTales.Cli -- workspace pair ../my-game
```

That adds `"tales": { "repository": "<origin>", "commit": "<this commit>" }`
to `tales.json`, writes `tales.mjs`, and ignores `.tales/`. Then, from the
repository (one `node` invocation, under `sh` or `cmd.exe`):

```bash
node tales.mjs dev                    # rusty dev on the Tales Game, baked with this workspace and serving it
node tales.mjs dev start --label me   # the same in the background
node tales.mjs tales module validate modules/my-game
node tales.mjs tales play --campaign modules/my-game --script smoke.script
node tales.mjs build --aot            # rusty build on the same
```

The driver fetches Tales at the recorded commit into `.tales/rusty-tales`,
runs `rusty install` there (the Engine pair is Tales' pin; the repository
keeps none of its own), and runs the command with `TALES_WORKSPACES` set to
the repository. To change Tales and the repository together, set
`TALES_SOURCE` to your Tales checkout: the driver uses it as it is, warns
when its commit differs from the record, and `node tales.mjs pin` records its
commit once the pair works (push that commit first).

A repository that needs a newer Engine than Tales pins asks for the pin to
move in Tales (`rusty update` there, with Tales' checks), then pairs with
that Tales commit. Never build against a sibling Tales checkout with no
recorded commit: Tales moves, and nothing would say which pair worked.
