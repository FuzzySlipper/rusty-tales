using System.Reflection;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>Parses <c>tales</c> arguments, calls Core and prints the result.</summary>
internal static class TalesCli
{
    public const int Ok = 0;
    public const int Invalid = 1;
    public const int Usage = 2;

    private const string Help = """
        tales: author and check Rusty Tales modules.

        Usage:
          tales --version [--json]
              Prints this Rusty Tales version, release tag (tales-vMAJOR.MINOR.PATCH), commit and pinned Engine pair.
          tales module new <kind> <id> [--dir <parent>] [--title <title>]
                                         [--provenance <text>] [--require <id>@<range>]...
              Creates <parent>/<id>/module.json. <parent> defaults to the first
              "modules" directory of the nearest tales.json, else ".".
          tales module validate <path> [--modules <dir>]...
          tales module deps <path> [--modules <dir>]...
          tales module inspect <path> [<type> | <id> | <module>:<id>] [--trace] [--modules <dir>]...
              Lists the resolved definitions and stats, or shows the selected ones. With --trace,
              combat-behavior selections include authored guards, scores, plan steps and source paths.
          tales module graph <path> [--modules <dir>]... [--extension <id>]...
              Builds the campaign navigation graph, 2D area topology, event/scene flow, asset
              usage, and reachability/dead-end diagnostics (identical JSON to the Workbench API).
          tales module stats <path> [--top <n>] [--modules <dir>]... [--extension <id>]... [--json]
              Reports module disk footprint, JSON line counts, .rusty-exclude hygiene, definition
              counts, largest files/areas, load+validate timing, and mega-module optimization hints.
          tales place-mesh compile <module-path> [--area <id>] [--out-dir <rel>] [--sector-size <cells>] [--active-radius <n>] [--hysteresis-radius <n>] [--write] [--modules <dir>]... [--json]
              Compiles place_mesh geometry into compact binary PRMESH02 files (.prmesh), or slices
              large worlds into spatial streaming sectors (sectors/manifest.json + per-sector .prmesh/.cutaways.json/.cells.json).
              prints the replacement mesh/door/switch/cutaway binding JSON.
          tales tilemap pack <module-path> [--area <id>] [--out-dir <rel>] [--uncompressed | --text] [--write] [--modules <dir>]... [--json]
              Packs inline tilemap.layers into compact RTMAP01 binary (.rtmap) or plain UTF-8 text
              files for tilemap.layers_file and prints byte savings.
          tales interact explain <path> --verb <v> --target <id-or-place> [--subject <id-or-place>] [--load <save.json>] [--area <id>] [--at <x,y>] [--pos <x,y,z>] [--stimulus <id>] [--amount <n>] [--target-tags a,b] [--target-conditions c1] [--json]
          tales interact matrix <path> [--modules <dir>]... [--extension <id>]... [--json]
              Dry-run explanation of target selection (place & area), rule dispatch & Catala overrides,
              reach/obstruction/transmission exclusions, and material outcomes with zero state mutation
              or random draws, or prints the Stimuli x Materials/Conditions matrix with blank cells visible.
          tales workbench [<path>] [--port <n>] [--host <addr>] [--reviews <file>] [--modules <dir>]... [--extension <id>]...
              Serves the local diagnostic & review Workbench web UI directly from Core
              (default http://127.0.0.1:4173/). One server holds every module beside <path> and in each
              --modules directory, each at /m/<id>/ with a module menu to switch; without <path> it opens
              the first campaign. Use --once to print startup info and exit.
          tales review list|show|set|resolve|clear <module-path> [...] [--reviews <file>] [--puppets <dir>] [--json]
              Reads and updates Workbench review pins (needs-fix, approved, question, resolved)
              with exact module, file, JSON path, stale-approval detection, and discovered puppet
              review-flags.json items for agent workflows.
          tales puppet status|flags|build|bake|heal|export-sheet [...] [--json]
              Bridges standalone puppet-studio workspaces: inspects audits/review-flags, runs
              build/bake/heal, and exports baked clips as tight-union uniform Rusty Tales sheets.
          tales style show|validate|init <module-dir> [...] [--json]
              Reads, validates, or scaffolds a module's shared source/style.json visual style
              profile (sampling, texel density, pixelation, palette/ramps, lighting/bloom, and
              generation defaults).
          tales attachment list|inspect|nudge <module-dir> [<id>] [...] [--json]
              Lists, inspects, or directly nudges decoupled equipment attachment definitions
              (socket, offset, rotation, scale, pivot, height, fx, fx_offset).
          tales portrait crop|states|sync [...] [--json]
              Crops head/bust portraits from figure sheets or VDTM atlases and generates
              style-consistent reactive portrait state variants (hurt, critical, dead, guarding, poisoned).
          tales icon init|export|check <module-dir> [...] [--json]
              Style-linked icon authoring workflow reading source/style.json defaults: scaffolds
              source/icons/icons.json, deterministically exports RGBA PNGs, and audits display-size
              readability (silhouette fill, contrast, edge sharpness, margin).
          tales fx new|list|validate|drafts|flags|export|rebuild <module-dir> [...] [--json]
              Authoring, validation, draft selection, review-flag inspection, and deterministic
              zero-GPU export/rebuild for modules/<id>/source/fx/<fx-id>/ workspaces.
          tales module pack <module-dir> [--output <file>.rpak | --install] [--modules <dir>]...
              Validates the module, then packs it into an Engine content container
              (<id>-<version>.rpak here, or in the Game's module library with --install:
              $TALES_MODULE_LIBRARY, else $XDG_DATA_HOME/rusty-tales/modules,
              else ~/.local/share/rusty-tales/modules).
          tales module release <module-dir> [--output <dir> | --repo <owner>/<repo>] [--modules <dir>]...
              Validates and packs the module, writes module-index.json beside the container,
              and publishes both as the GitHub release <id>-v<version> through `gh` (to --repo,
              else the module's "releases": "github:<owner>/<repo>"). --output writes the two
              files to a directory instead, for an https index or a local source.
          tales module get <source> [--id <id>] [--version <range>] [--modules <dir>]...
              Installs a published module into the module library with every module it requires
              that isn't already here (in the search directories or the library). <source> is
              github:<owner>/<repo>, an https:// URL of a module-index.json, or a local
              directory of them. Requirements without "releases" are looked for where their
              requirer came from. Each container's content identity is checked against its
              index. Set GITHUB_TOKEN for private repositories or a higher rate limit.
          tales module updates [--install]
              Checks where each fetched module was published for a newer version. --install
              fetches each newest version beside the installed ones: a new game uses the newest
              version that satisfies its requirements, and a save keeps the versions it was made with.
          tales module remove <id>@<version>
              Removes one installed version from the module library and its record.
          tales schema [<type> | kits | workspace | module | expressions | operations | events | media | style | puppets | live-combat | import]
          tales schema --module <path> [--modules <dir>]... [--extension <id>]...
              The format reference: definition types with fields and examples, genre starter kits,
              or with --module a scoped summary of the active ruleset/campaign's stats, actions,
              items, spells, monsters, and asset slots.
          tales workspace new <dir> [--kit <id>] [--id <campaign-id>] [--title <title>]
              Creates tales.json plus editable canon/art/prompts/scripts and generated staging/export directories.
              With --kit (see `tales schema kits`), also scaffolds a complete genre starter ruleset,
              starter art module, example campaign, smoke playtest script, and kit guide.
          tales workspace inspect [<path>]
              Finds the nearest tales.json and lists dependency search paths, authored modules, editable roots and outputs.
          tales workspace build [<path>]
              Validates each authored runtime module and prepares a clean staging tree; canon, prompts and source art stay outside it.
          tales workspace export [<path>] [--web <dir> [--page <page>] [--start <campaign>]]
              Builds the workspace, then independently packs each staged module into the configured exports directory.
              --web <dir> also writes a browser page there that plays the campaign from any static web server.
          tales workspace install [<path>]
              Builds the workspace, then packs each staged module into the Game's module library
              (as module pack --install does); Refresh on the title screen then lists it.
          tales workspace pack [<path>] [--out <dir>]
              Repacks the changed modules for a browser playtest page, as the desktop Game repacks a
              TALES_WORKSPACES workspace, into --out (default .tales/page/) with a workspace.json list;
              talesWorkspace.reload('<that folder>/') in the page installs them and refreshes.
          tales import <uaf|frua> <source-dir> --out <output-dir> [--id <module-id>] [--title <title>]
                                  [--base <ruleset>] [--modules <dir>]... [--overwrite] [--json]
              Converts a Dungeon Craft (UAF) flat-text design or a binary FRUA (.DSN) directory
              (GEO/LEVEL/STRG/ITEMS/MONST + .DAX/.TLB/.PCX/.BMP/.PNG) into validated Rusty Tales
              modules and conversion-report.json.
          tales authoring list [--json]
          tales authoring show <resource> [--json]
          tales authoring copy <resource> --out <dir> [--overwrite] [--json]
          tales authoring copy --all --out <dir> [--overwrite] [--json]
              Discovers or copies the embedded revision-1.0 campaign-authoring kit;
              copied files include the kit index, brief, canon, chapter, encounter,
              art, individual/batch image judges, handoff, workflow, revision, and
              the complete Lantern worked example. Use `tales schema live-combat
              --json` for the suspended combat command and observation schema;
              live-combat is a schema topic, not an authoring resource.
          tales eval <expression> --module <path> [--context <json> | @<file>] [--seed <n>]
          tales eval --check <check-id> --module <path> --context <json> [--seed <n>]
              Evaluates against the module set. Context: {"self": creature, "target": creature};
              a creature is {"monster": id} or {"class": id, "race": id, "level": n, "<stat>": n,
              "conditions": [ids], "equipment": [ids]}, or "@<character file>" for a saved character,
              for example {"self": "@brom.json", "target": {"monster": "skeleton"}}. Dice use Engine
              Random; the seed defaults to 1.

          tales character new --module <path> [--class <id>] [--race <id>] [--name <name>]
                [--attributes <id>=<n>,...] [--priority <id>,...] [--creation <id>] [--feature <id>,...]
                [--boosts <id>,...] [--spells <id>,...] [--equipment <id>,...] [--portrait <asset>]
                [--look <sheet>] [--choices <param>=<choice>,...] [--lifepath <id>]
                [--career <id>,...] [--terms <n>] [--skill-table <id>,...] [--benefit cash|material,...]
                [--seed <n>] [--out <file>]
              --class and --race are needed where the ruleset has classes and races.
              Makes attributes by the creation's method (roll, array, point buy or boosts), applies the race, checks requirements, rolls the
              first level's gain for the level track (usually hit points), starts every
              track, and rolls any declared starting balances. --priority arranges rolls where the ruleset allows.
              --attributes skips the ruleset's roll entirely (for given or point-bought scores);
              scores must be within each attribute's range. --portrait gives the character a
              portrait asset from the module set. --look draws the character's figure with that sheet
              (a body type) instead of its class figure's, and --choices picks wardrobe choices from
              the sheet's "wardrobe", such as head=braided; equipped items with a figure's "wears"
              dress it further. --equipment gives the character the listed
              item IDs after creation, checking each against the class and race equipment rules;
              repeat the option or comma-separate IDs. --feature fills the choices creation and the
              first level grant (a background, a feat), matched to them by kind in order.
              Where creation makes scores by boosts, --boosts names the attribute for each
              boost that offers a choice: race, creation features, class, then creation.
              Where it uses point buy, --attributes are the bought scores.
              Where experience is split between classes, --class fighter,thief starts with
              both, as the race's multiclasses allow.
              With --lifepath, --career chooses one career per term (or repeat one with --terms);
              --skill-table supplies the visible table choice for each actual skill roll (one
              choice repeats when the policy asks for more), and --benefit chooses cash or
              material for each mustering-out roll (one choice repeats too). The saved character
              records every term roll, choice and result in career_terms.
          tales character skills <file> --module <path> --skill <id>=profession:<n>+personal:<n>,... [--seed <n>]
              Commits a staged character's skill points, profession and personal per skill,
              and saves the character. It also takes the lifepath options above.
          tales character level <file> --module <path> --xp <n> [--trained] [--class <id>] [--feature <id>,...] [--boosts <id>,...] [--seed <n>]
              Adds experience, gains every level reached and saves the file. Where the
              advancement counts experience by character level, levels go to --class (a
              new class must accept the character), else to the class of the latest level.
              Where experience is split, a new --class is a class change (dual-classing).
              --feature fills the choices the new levels grant, --boosts the boosts they grant.
          tales character milestone <file> --module <path> [--raise <id>,...] [--swap <from=to>,...] [--feature <id>,...]
              Applies a ruleset milestone's skill and feature choices and saves the character.
          tales character mark <file> --module <path> --skill <id>
              Records a successful use for a ruleset's improvement advancement.
          tales character improve <file> --module <path> [--seed <n>]
              Rolls the improvement check for every marked skill and saves the character.
          tales character spells <file> --module <path> [--set <id>,...] [--memorise <id>,...]
              --set sets the spells the character knows: each on one of its classes' lists and
              payable from its tracks. Combat casts them first while it can pay. For classes
              that prepare spells, --memorise lists the copies it readies each day (repeat an ID
              for two), all payable together; without it, its known spells in order fill its slots.
          tales character former <file> --module <path> on|off
              A dual-classed character whose old class waits for the new one to pass it calls
              on the old class's abilities anyway (on), or stops (off). While it does, the old
              class works in fights, and in play it earns no experience for the rest of the
              adventure; stopping doesn't give that back.
          tales character npc <file> --module <path> --id <id> --out <npc.json>
              Writes an NPC definition with the character as its fixed data, for a
              campaign's join and dismiss events.
          tales character show <file> --module <path>
              Prints the derived sheet.

          tales sim combat --module <path> --party <file>,... --encounter <id> [--seed <n>]
                [--runs <k>] [--max-rounds <n>] [--combat <id>] [--trace]   (rounds default to the combat's round_limit)
              Fights the party against the encounter with the ruleset's combat loop. One run
              prints the transcript; more print outcomes and distributions. --trace adds a
              side-effect-free resolved-action projection. Run k uses the random scope tales.sim.<k>,
              so each run repeats for a seed.

          tales map render <area> --module <path> [--player]
              Draws an area: edge walls and doors, entries, event triggers (--player hides secret doors).
          tales gen run <generator> --module <path> [--seed <n>] [--instance <key>] [--param <name>=<n>]...
                [--through <layer>] [--trace]
              Runs a generator (see `tales schema generator`) and prints its canvas as glyph rows, its
              features and channels, and the area it emits. --trace prints the canvas after every
              layer; --through stops after one. Draws come from tales.gen.<generator>.<instance>.<attempt>.<layer>.
          tales gen bake <generator> --module <dir> [--seed <n>] [--instance <key>] [--param <name>=<n>]... [--out <file>] [--force]
              Writes the emitted area into the module (areas/<id>.json by default) once the module
              validates with it, and its recipe into source/gen/<id>.json.
          tales gen sample <generator> --module <dir> [--seeds <a>..<b>] [--instance <key>] [--param <name>=<n>]... [--check]
              Runs a range of seeds (default 1..10) and reports attempts, regions, feature counts and
              walking distances; --check validates every emitted area with the module.
          tales play --campaign <path> --party <file>,... [--seed <n>] [--script <file>] [--save <file>] [--combat-control auto|manual] [--trace] [--fail-on-refusal]
          tales play --campaign <path> --load <save> [--script <file>] [--save <file>] [--trace] [--fail-on-refusal] [--modules <dir>]... [--extension <id>]...
              Plays a campaign from a command script (or stdin), one command per line; # starts
              a comment. Commands: forward, back, left, right, around, search [direction], open [direction], pick [direction], force [direction], choose <n>, look, view <member>, status.
              Commands include equip <member> <item-id>, unequip <member> <item-id>, and use <member> <item-id>
              (one-based party members; item IDs can be local or module:id). Gear changes transfer one existing carried
              copy; use consumes one existing carried item with a declared use on the selected member.
              move <from> <to> and discard <place> name places: pack/<cell> (a shared pack), <member>/pack[/<cell>]
              (no cell: the first free one), <member>/<slot>[/<n>], <member>/worn (whichever slot takes it) or
              <member>/worn/<n>; moving onto an item swaps the two when each fits. These commands are
              refused during live combat or while a pending interaction owns the command.
              Add --combat-control manual to suspend the party at a fight. Combat commands include
              combat inspect, combat control <actor-id> auto|manual, combat action <actor-id> <action-id>
              [target-id...] [--target <id>]... [--targets <id>,...] [--path <x,y;x,y>] (quote IDs containing spaces), combat move, combat end-turn, combat decide and
              combat auto-step (one automatic turn, then manual control); `tales schema live-combat`
              shows the complete grammar and JSON shape. Use combat control ... auto for a persistent takeover.
              --save writes the state at the end, including a pending fight; --load continues a save exactly.
              --fail-on-refusal turns scripted command refusals into diagnostics and exit code 1.
          tales live list|observe|act|play|history|wake|watch|seat|cmd [...] [--origin <url> | --instance <id>] [--json]
              Experimental proxy-player and external-agent bridge to a running Game's live-debug
              endpoint: discovers local `rusty dev` and `tales playtest spawn` sessions, reads
              SessionProjection JSON (`observe`), dispatches commands (`act`/`play`), inspects
              recorded command history (`history`), subscribes to push turn wakes (`wake`/`watch`),
              and attaches/drives co-op companion seats on `PartyTable` (`seat`).
          tales playtest stage|status|spawn|list|stop [...] [--json]
              Stages a prebuilt RustyTales.Game product once and spawns sub-second isolated
              `rusty-product-host` stream + live-debug instances (with per-instance persistence
              roots and dynamic `tales.workspace` hot-mounting) for concurrent agent playtests
              and Asset Studio Hub streaming.
          tales replay list|export|watch [...] [--dir <sessions-dir>] [--out <script.txt>] [--screenshots <dir>] [--movie <out.mp4>] [--json]
              Lists recorded live-session JSONL logs (`.runtime/sessions/`), exports any session
              into a deterministic `tales play --script` file, or visually replays a session (with
              headless `--from` fast-forward, PNG `--screenshots`, and H.264 `--movie` dumps).
          tales notes sessions|list|get|set|tag|delete|search [...] [--session <id>] [--dir <root>] [--json]
              Optional per-session Markdown mini-wiki for companion/sherpa agents (tagged notes and search;
              never injected into the Game automatically).
          tales helpers status|enable|disable|test|install [...] [--json]
              Opt-in local specialist inference sidecar (Sir semantic input router, Osiris closed-vocabulary
              resolver, Porter tactical helper) over an external OpenAI-compatible server (`remote`) or
              a managed loopback `llama-server` child process (`bundled`). Disabled by default.

        Every command accepts --json for structured output.

        Kinds: ruleset, extension, assets, campaign.
        Ranges: 1.2.3, ^1.2.0, ~1.2.0, ">=1.0.0 <2.0.0", *.
        Required modules are found in --modules directories, the "modules" list
        of the nearest tales.json, or (with neither) the module's siblings: module
        directories, and installed .rpak containers directly in those directories.
        A <path> may be an installed .rpak as well as a module directory.
        Commands that load a module set (module validate, deps and inspect, eval,
        character, sim and play) take --extension <id>,...: extension modules to add
        to the set though nothing in it requires them, such as your own class book
        for a ruleset, found where required modules are. Character files and saves
        record them, and refuse a set without them.

        Exit codes: 0 ok, 1 the module has errors or evaluation failed, 2 bad arguments.
        """;

    /// <summary>The options of <c>tales module new</c>.</summary>
    public static readonly CommandOptions ModuleNewOptions = new(["--dir", "--title", "--provenance", "--require"], []);

    /// <summary>The options of <c>tales module validate</c> and <c>deps</c>.</summary>
    public static readonly CommandOptions ModuleLoadOptions = new(["--modules", "--extension"], []);

    /// <param name="domains">The registered domains; the built-in ones (<see cref="TalesDomains.Default"/>) without it. `schema` and `module validate` read them.</param>
    public static int Run(IReadOnlyList<string> args, TextWriter output, string workingDirectory, DomainRegistry? domains = null)
    {
        domains ??= TalesDomains.Default;
        Output printer = new(output, workingDirectory, args.Contains("--json"));

        // A command on a workspace that pins another release goes to that release.
        if (ReleasePin.Route(args, workingDirectory, TalesRelease.Root is not null, Environment.GetEnvironmentVariable("TALES_HANDOFF"), printer) is int routed)
        {
            return routed;
        }

        if (args.Count == 0 || args[0] is "help" or "--help" or "-h")
        {
            output.Write(Help);
            return args.Count == 0 ? Usage : Ok;
        }

        if (args[0] is "--version" or "-V" or "version")
        {
            return PrintVersion(args.Skip(1), printer);
        }

        switch (args[0])
        {
            case "schema":
                return SchemaCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "workspace":
                return WorkspaceCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "import":
                return ImportCommand.Run(args.Skip(1), printer, workingDirectory);
            case "authoring":
                return AuthoringCommand.Run(args.Skip(1), printer, workingDirectory);
            case "eval":
                return EvalCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "interact":
                return InteractCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "character":
                return CharacterCommand.Run(args.Skip(1).ToList(), printer, workingDirectory, domains);
            case "sim":
                return SimCommand.Run(args.Skip(1).ToList(), printer, workingDirectory, domains);
            case "map":
                return MapCommand.Run(args.Skip(1).ToList(), printer, workingDirectory, domains);
            case "gen":
                return GenCommand.Run(args.Skip(1).ToList(), printer, workingDirectory, domains);
            case "play":
                return PlayCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "live":
                return LiveCommand.Run(args.Skip(1).ToList(), printer, workingDirectory);
            case "playtest":
                return PlaytestCommand.Run(args.Skip(1).ToList(), printer, workingDirectory);
            case "replay":
                return ReplayCommand.Run(args.Skip(1).ToList(), printer, workingDirectory, domains);
            case "notes":
                return NotesCommand.Run(args.Skip(1).ToList(), printer, workingDirectory);
            case "helpers":
                return HelpersCommand.Run(args.Skip(1).ToList(), printer, workingDirectory);
            case "workbench":
                return WorkbenchCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "review":
                return ReviewCommand.Run(args.Skip(1).ToList(), printer, workingDirectory, domains);
            case "puppet":
                return PuppetCommand.Run(args.Skip(1).ToList(), printer, workingDirectory);
            case "style":
                return StyleCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "attachment":
                return AttachmentCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "portrait":
                return PortraitCommand.Run(args.Skip(1), printer, workingDirectory, domains);
            case "icon":
                return IconCommand.Run(args.Skip(1), printer, workingDirectory);
            case "fx":
                return FxCommand.Run(args.Skip(1), printer, workingDirectory);
            case "place-mesh":
                return PackAssetsCommand.RunPlaceMesh(args.Skip(1), printer, workingDirectory, domains);
            case "tilemap":
                return PackAssetsCommand.RunTilemap(args.Skip(1), printer, workingDirectory, domains);
            case "module" when args.Count >= 2:
                break;
            default:
                string message = $"Unknown command '{string.Join(' ', args.Take(2))}'. Run `tales --help` for the commands.";
                if (args.Count >= 2 && args[0] == "author" && args[1] == "build")
                {
                    message += " To build an authored workspace, use `tales workspace build <path>`.";
                }

                return printer.UsageError(message);
        }

        IEnumerable<string> rest = args.Skip(2);
        return args[1] switch
        {
            "new" => ModuleNew(rest, printer, workingDirectory),
            "validate" => ModuleValidate(rest, printer, workingDirectory, domains),
            "deps" => ModuleDeps(rest, printer, workingDirectory, domains),
            "inspect" => InspectCommand.Run(rest, printer, workingDirectory, domains),
            "graph" => GraphCommand.Run(rest, printer, workingDirectory, domains),
            "stats" => ModuleStatsCommand.Run(rest, printer, workingDirectory, domains),
            "pack" => PackCommand.Run(rest, printer, workingDirectory, domains),
            "release" => DistributionCommand.Release(rest, printer, workingDirectory, domains),
            "get" => DistributionCommand.Get(rest, printer, workingDirectory),
            "updates" => DistributionCommand.Updates(rest, printer, workingDirectory),
            "remove" => DistributionCommand.Remove(rest, printer, workingDirectory),
            "--help" or "-h" => Print(output, Help),
            _ => printer.UsageError($"Unknown command 'module {args[1]}'. Module commands are new, validate, deps, inspect, graph, stats, pack, release, get, updates and remove."),
        };
    }

    private static int ModuleNew(IEnumerable<string> args, Output printer, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ModuleNewOptions);
        if (error is not null)
        {
            return printer.UsageError(error);
        }

        if (parsed.Positionals.Count != 2)
        {
            return printer.UsageError("Usage: tales module new <kind> <id> [--dir <parent>] [--title <title>] [--provenance <text>] [--require <id>@<range>]...");
        }

        string kindText = parsed.Positionals[0];
        string id = parsed.Positionals[1];
        if (!ModuleKinds.TryParse(kindText, out ModuleKind kind))
        {
            return printer.UsageError($"'{kindText}' is not a module kind. Use one of {string.Join(", ", ModuleKinds.Names)}.");
        }

        if (!ModuleIds.IsValid(id))
        {
            return printer.UsageError($"'{id}' is not a valid module ID. Use {ModuleIds.FormatDescription}.");
        }

        List<(string Id, VersionRange Range)> requires = [];
        foreach (string require in parsed.All("--require"))
        {
            int at = require.IndexOf('@', StringComparison.Ordinal);
            string requiredId = at < 0 ? require : require[..at];
            string rangeText = at < 0 ? "" : require[(at + 1)..];
            if (!ModuleIds.IsValid(requiredId) || !VersionRange.TryParse(rangeText, out VersionRange? range))
            {
                return printer.UsageError($"--require '{require}' must be <id>@<range>, for example classic@^0.1.0. Ranges: {VersionRange.FormatDescription}.");
            }

            requires.Add((requiredId, range!));
        }

        List<ModuleDiagnostic> diagnostics = [];
        string? dir = parsed.Single("--dir");
        string parent = dir is null
            ? ModuleSearchPaths.DefaultNewModuleParent(workingDirectory, diagnostics)
            : Path.GetFullPath(dir, workingDirectory);
        if (diagnostics.Count > 0)
        {
            return printer.Created(null, id, kind, diagnostics);
        }

        string title = parsed.Single("--title") ?? id;
        string provenance = parsed.Single("--provenance") ?? "Original content.";
        if (title.Trim().Length == 0 || provenance.Trim().Length == 0)
        {
            return printer.UsageError("--title and --provenance must not be empty.");
        }

        string? directory = ModuleScaffold.Create(parent, kind, id, title, provenance, requires, diagnostics);
        return printer.Created(directory, id, kind, diagnostics);
    }

    private static int ModuleValidate(IEnumerable<string> args, Output printer, string workingDirectory, DomainRegistry domains)
    {
        ModuleSet? set = LoadModule(args, "validate", printer, workingDirectory, out int exitCode, domains);
        return set is null ? exitCode : printer.Validated(set);
    }

    private static int ModuleDeps(IEnumerable<string> args, Output printer, string workingDirectory, DomainRegistry domains)
    {
        ModuleSet? set = LoadModule(args, "deps", printer, workingDirectory, out int exitCode, domains);
        return set is null ? exitCode : printer.Dependencies(set);
    }

    private static ModuleSet? LoadModule(IEnumerable<string> args, string command, Output printer, string workingDirectory, out int exitCode, DomainRegistry domains)
    {
        exitCode = Ok;
        (Arguments parsed, string? error) = Arguments.Parse(args, ModuleLoadOptions);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = $"Usage: tales module {command} <path> [--modules <dir>]... [--extension <id>]...";
        }

        if (error is not null)
        {
            exitCode = printer.UsageError(error);
            return null;
        }

        string path = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        List<string> searchDirectories = parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList();
        return command == "validate"
            ? ModuleSets.LoadCompiled(path, searchDirectories, domains, ModuleSets.Extensions(parsed))
            : ModuleSets.Load(path, searchDirectories, domains, ModuleSets.Extensions(parsed));
    }

    private static int PrintVersion(IEnumerable<string> args, Output printer)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, [], []);
        if (error is null && parsed.Positionals.Count > 0)
        {
            error = "Usage: tales --version [--json]";
        }

        if (error is not null)
        {
            return printer.UsageError(error);
        }

        string? commit = typeof(TalesCli).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "TalesCommit")?.Value;
        if (string.IsNullOrWhiteSpace(commit))
        {
            commit = null;
        }

        string engine = TalesVersion.EngineVersion;
        if (printer.Json)
        {
            printer.WriteJson(new
            {
                ok = true,
                version = TalesVersion.Text,
                release_tag = TalesVersion.ReleaseTag,
                commit,
                engine = string.IsNullOrWhiteSpace(engine) ? null : engine,
            });
            return Ok;
        }

        printer.Line($"rusty-tales {TalesVersion.Text}");
        return Ok;
    }

    private static int Print(TextWriter output, string text)
    {
        output.Write(text);
        return Ok;
    }
}
