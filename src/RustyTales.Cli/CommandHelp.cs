namespace RustyTales.Cli;

/// <summary>
/// A <c>tales</c> command's help: its name as typed (<c>module validate</c>),
/// one line about it, its usage and optional notes. <c>tales --help</c> lists
/// the lines; <c>--help</c> anywhere in a command prints that command's.
/// </summary>
internal sealed record CommandHelp(string Name, string Summary, Func<string> Usage, string? Notes = null)
{
    /// <summary>What the command can be asked about, which <c>tales --help</c> lists under its line.</summary>
    public Func<IEnumerable<string>>? Topics { get; init; }

    public static readonly IReadOnlyList<CommandHelp> All =
    [
        new("module new", "Creates a module directory with its manifest.", () => ModuleNewUsage, """
            Creates <parent>/<id>/module.json. <parent> defaults to the first
            "modules" directory of the nearest tales.json, else ".".
            """),
        new("module validate", "Checks a module and compiles its scripts.", () => ModuleLoadUsage("validate"), """
            Checks the module with everything it requires, first typechecking and compiling its scripts (which needs Node.js).
            """),
        new("module deps", "Prints the modules a module loads with, in load order.", () => ModuleLoadUsage("deps")),
        new("module inspect", "Lists or shows the resolved definitions, stats, exports, behaviors and simulations.", () => InspectCommand.Usage, """
            Lists the resolved definitions and stats, or shows the selected ones. With --trace,
            combat-behavior selections include authored guards, scores, plan steps and source paths.
            """),
        new("module graph", "Prints areas, travel, event flow, asset use and what nothing reaches.", () => GraphCommand.Usage, """
            Builds the campaign navigation graph, 2D area topology, event/scene flow, asset
            usage, and reachability/dead-end diagnostics (identical JSON to the Workbench API).
            """),
        new("module stats", "Reports size, counts, load time and what to trim.", () => ModuleStatsCommand.Usage, """
            Reports module disk footprint, JSON line counts, .rusty-exclude hygiene, definition
            counts, largest files/areas, load+validate timing, and mega-module optimization hints.
            """),
        new("module pack", "Packs a validated module into an .rpak container.", () => PackCommand.Usage, """
            Validates the module, then packs it into an Engine content container
            (<id>-<version>.rpak here, or in the Game's module library with --install:
            $TALES_MODULE_LIBRARY, else $XDG_DATA_HOME/rusty-tales/modules,
            else ~/.local/share/rusty-tales/modules).
            """),
        new("module release", "Packs a module and publishes it as a GitHub release.", () => DistributionCommand.ReleaseUsage, """
            Validates and packs the module, writes module-index.json beside the container,
            and publishes both as the GitHub release <id>-v<version> through `gh` (to --repo,
            else the module's "releases": "github:<owner>/<repo>"). --output writes the two
            files to a directory instead, for an https index or a local source.
            """),
        new("module get", "Installs a published module and what it requires.", () => DistributionCommand.GetUsage, """
            Installs a published module into the module library with every module it requires
            that isn't already here (in the search directories or the library). <source> is
            github:<owner>/<repo>, an https:// URL of a module-index.json, or a local
            directory of them. Requirements without "releases" are looked for where their
            requirer came from. Each container's content identity is checked against its
            index. Set GITHUB_TOKEN for private repositories or a higher rate limit.
            """),
        new("module updates", "Lists or installs newer versions of fetched modules.", () => DistributionCommand.UpdatesUsage, """
            Checks where each fetched module was published for a newer version. --install
            fetches each newest version beside the installed ones: a new game uses the newest
            version that satisfies its requirements, and a save keeps the versions it was made with.
            """),
        new("module remove", "Removes an installed module version.", () => DistributionCommand.RemoveUsage, """
            Removes one installed version from the module library and its record.
            """),
        new("workspace", "Creates, inspects, builds, exports, installs, packs, launches or pairs a workspace.", () => WorkspaceCommand.Usage, """
            new:
              Creates tales.json plus editable canon/art/prompts/scripts and generated staging/export directories.
              With --kit (see `tales schema kits`), also scaffolds a complete genre starter ruleset,
              starter art module, example campaign, smoke playtest script, and kit guide.
            inspect:
              Finds the nearest tales.json and lists dependency search paths, authored modules, editable roots and outputs.
            build:
              Validates each authored runtime module and prepares a clean staging tree; canon, prompts and source art stay outside it.
            export:
              Builds the workspace, then independently packs each staged module into the configured exports directory.
              --web <dir> also writes a browser page there that plays the campaign from any static web server.
            install:
              Builds the workspace, then packs each staged module into the Game's module library
              (as module pack --install does); Refresh on the title screen then lists it.
            pack:
              Repacks the changed modules for a browser playtest page, as the desktop Game repacks a
              TALES_WORKSPACES workspace, into --out (default .tales/page/) with a workspace.json list;
              talesWorkspace.reload('<that folder>/') in the page installs them and refreshes.
            """),
        new("schema", "The format reference: definition types, topics, or one module's scoped summary.", () => SchemaCommand.Usage, """
            The format reference: definition types with fields and examples, genre starter kits,
            or with --module a scoped summary of the active ruleset/campaign's stats, actions,
            items, spells, characters, and asset slots.
            """)
        {
            Topics = () => SchemaCommand.Topics.Select(topic => topic.Name),
        },
        new("authoring", "Lists, shows or copies the campaign-authoring kit.", () => AuthoringCommand.Usage, """
            Discovers or copies the embedded revision-1.0 campaign-authoring kit;
            copied files include the kit index, brief, canon, chapter, encounter,
            art, individual/batch image judges, handoff, workflow, revision, and
            the complete Lantern worked example. Use `tales schema live-combat
            --json` for the suspended combat command and observation schema;
            live-combat is a schema topic, not an authoring resource.
            """),
        new("import", "Converts a Dungeon Craft (UAF) or FRUA design into modules.", () => ImportCommand.Usage, """
            Converts a Dungeon Craft (UAF) flat-text design or a binary FRUA (.DSN) directory
            (GEO/LEVEL/STRG/ITEMS/MONST + .DAX/.TLB/.PCX/.BMP/.PNG) into validated Rusty Tales
            modules and conversion-report.json.
            """),
        new("eval", "Evaluates an expression or a check against a module set.", () => EvalCommand.Usage, """
            Evaluates against the module set. Context: {"self": creature, "target": creature};
            a creature is {"character": id} or {"class": id, "race": id, "level": n, "<stat>": n,
            "conditions": [ids], "equipment": [ids]}, or "@<character file>" for a saved character,
            for example {"self": "@brom.json", "target": {"character": "skeleton"}}. Dice use Engine
            Random; the seed defaults to 1.
            """),
        new("interact", "Explains a systemic interaction, or prints the stimulus matrix.", () => InteractCommand.Usage, """
            Dry-run explanation of target selection (place & area), rule dispatch & Catala overrides,
            reach/obstruction/transmission exclusions, and material outcomes with zero state mutation
            or random draws, or prints the Stimuli x Materials/Conditions matrix with blank cells visible.
            """),
        new("character", "Creates, advances, converts and shows character files.", () => CharacterCommand.Usage, """
            new:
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
            skills:
              Commits a staged character's skill points, profession and personal per skill,
              and saves the character. It also takes the lifepath options above.
            level:
              Adds experience, gains every level reached and saves the file. Where the
              advancement counts experience by character level, levels go to --class (a
              new class must accept the character), else to the class of the latest level.
              Where experience is split, a new --class is a class change (dual-classing).
              --feature fills the choices the new levels grant, --boosts the boosts they grant.
            milestone:
              Applies a ruleset milestone's skill and feature choices and saves the character.
            mark:
              Records a successful use for a ruleset's improvement advancement.
            improve:
              Rolls the improvement check for every marked skill and saves the character.
            spells:
              --set sets the spells the character knows: each on one of its classes' lists and
              payable from its tracks. Combat casts them first while it can pay. For classes
              that prepare spells, --memorise lists the copies it readies each day (repeat an ID
              for two), all payable together; without it, its known spells in order fill its slots.
            former:
              A dual-classed character whose old class waits for the new one to pass it calls
              on the old class's abilities anyway (on), or stops (off). While it does, the old
              class works in fights, and in play it earns no experience for the rest of the
              adventure; stopping doesn't give that back.
            definition:
              Writes the character as a character definition with fixed data, for a
              campaign's join and dismiss events.
            show:
              Prints the derived sheet.
            """),
        new("sim", "Fights a party against an encounter, or runs a campaign's distant world with nobody playing.", () => SimCommand.Usage, """
            sim combat fights the party against the encounter with the ruleset's combat loop. One run
            prints the transcript; more print outcomes and distributions. --trace adds a
            side-effect-free resolved-action projection. Run k uses the random scope tales.sim.<k>,
            so each run repeats for a seed.

            sim world passes --days of calendar time with nobody playing, waking the simulations'
            groups (tales schema scripts) and the rest of the world's scheduled work. --trace prints
            each wake: its cause, messages, replies, changes, requests and next time. --until stops once the
            moment is over that brings a fact kind (as --json play transcripts name them), a simulation (module:name) or one group
            (module:name/group). --seeds runs that many seeds, from --seed. A failed wake stops the
            run, which exits with a failure and saves that moment, to --save or failed-wake.json.
            --check-splits passes the same time as one jump, in smaller jumps, with saves and reloads
            on the way, and in clock steps around each wake, and reports the first moment the worlds differ.
            """),
        new("map", "Draws an area or inspects its voxel kit dressing as text.", () => MapCommand.Usage, """
            render:
              Draws an area: edge walls and doors, entries, event triggers (--player hides secret doors).
            dressing:
              Prints the deterministic voxel kit pieces laid on an area's walls, floors and ceilings.
            """),
        new("gen", "Runs, bakes, samples or edits a generator.", () => GenCommand.Usage, """
            run:
              Runs a generator (see `tales schema generator`) and prints its canvas as glyph rows, its
              features and channels, and the area it emits. --trace prints the canvas after every
              layer; --through stops after one. Draws come from tales.gen.<generator>.<instance>.<attempt>.<layer>.
            bake:
              Writes the emitted area into the module (areas/<id>.json by default) once the module
              validates with it, and its recipe into source/gen/<id>.json.
            sample:
              Runs a range of seeds (default 1..10) and reports attempts, regions, feature counts and
              walking distances; --check validates every emitted area with the module.
            """),
        new("play", "Plays a campaign from a command script or stdin.", () => PlayCommand.Usage, """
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
            [target-id...] [--target <id>]... [--targets <id>,...] [--path <x,y;x,y>] (quote IDs containing spaces), combat move, combat end-turn, combat decide,
            combat take-back and combat ready (orders of simultaneous turns) and
            combat auto-step (one automatic turn, then manual control) and combat continue (after
            a turn's time stopped partway); `tales schema live-combat`
            shows the complete grammar and JSON shape. Use combat control ... auto for a persistent takeover.
            --save writes the state at the end, including a pending fight; --load continues a save exactly.
            --fail-on-refusal turns scripted command refusals into diagnostics and exit code 1.
            Stages a prebuilt RustyTales.Game product once and spawns sub-second isolated
            `rusty-product-host` stream + live-debug instances (with per-instance persistence
            roots and dynamic `tales.workspace` hot-mounting) for concurrent agent playtests
            and Asset Studio Hub streaming.
            """),
        new("live", "Observes and drives a running Game.", () => LiveCommand.Usage, """
            Experimental proxy-player and external-agent bridge to a running Game's live-debug
            endpoint: discovers local `rusty dev` and `tales playtest spawn` sessions, reads
            SessionProjection JSON (`observe`), dispatches commands (`act`/`play`), inspects
            recorded command history (`history`), subscribes to push turn wakes (`wake`/`watch`),
            and attaches/drives co-op companion seats on `PartyTable` (`seat`).
            """),
        new("live seat", "Joins and plays a co-op companion seat in a running Game.", () => LiveCommand.SeatUsage),
        new("playtest", "Stages the Game and spawns isolated instances of it.", () => PlaytestCommand.Usage, """
            Stages a prebuilt RustyTales.Game product once and spawns sub-second isolated
            `rusty-product-host` stream + live-debug instances (with per-instance persistence
            roots and dynamic `tales.workspace` hot-mounting) for concurrent agent playtests
            and Asset Studio Hub streaming.
            """),
        new("replay", "Lists, exports or visually replays recorded sessions.", () => ReplayCommand.Usage, """
            Lists recorded live-session JSONL logs (`.runtime/sessions/`), exports any session
            into a deterministic `tales play --script` file, or visually replays a session (with
            headless `--from` fast-forward, PNG `--screenshots`, and H.264 `--movie` dumps).
            """),
        new("notes", "Keeps per-session Markdown notes for companion agents.", () => NotesCommand.Usage, """
            Optional per-session Markdown mini-wiki for companion/sherpa agents (tagged notes and search;
            never injected into the Game automatically).
            """),
        new("helpers", "Sets up the opt-in local inference helpers.", () => HelpersCommand.Usage, """
            Opt-in local specialist inference sidecar (Sir semantic input router, Osiris closed-vocabulary
            resolver, Porter tactical helper) over an external OpenAI-compatible server (`remote`) or
            a managed loopback `llama-server` child process (`bundled`). Disabled by default.
            """),
        new("workbench", "Serves the diagnostic and review Workbench.", () => WorkbenchCommand.Usage, """
            Serves the local diagnostic & review Workbench web UI directly from Core
            (default http://127.0.0.1:4173/). One server holds every module beside <path> and in each
            --modules directory, each at /m/<id>/ with a module menu to switch; without <path> it opens
            the first campaign. Use --once to print startup info and exit.
            """),
        new("review", "Reads and updates Workbench review pins.", () => ReviewCommand.Usage, """
            Reads and updates Workbench review pins (needs-fix, approved, question, resolved)
            with exact module, file, JSON path, stale-approval detection, and discovered puppet
            review-flags.json items for agent workflows.
            """),
        new("puppet", "Makes, builds and exports puppet-studio figures.", () => PuppetCommand.Usage, """
            Bridges standalone puppet-studio workspaces: inspects audits/review-flags, runs
            build/bake/heal, and exports baked clips as tight-union uniform Rusty Tales sheets.
            """),
        new("style", "Reads, checks or scaffolds a module's source/style.json.", () => StyleCommand.Usage, """
            Reads, validates, or scaffolds a module's shared source/style.json visual style
            profile (sampling, texel density, pixelation, palette/ramps, lighting/bloom, and
            generation defaults).
            """),
        new("attachment", "Lists, inspects or nudges equipment attachments.", () => AttachmentCommand.Usage, """
            Lists, inspects, or directly nudges decoupled equipment attachment definitions
            (socket, offset, rotation, scale, pivot, height, fx, fx_offset).
            """),
        new("portrait", "Crops portraits and makes their reactive states.", () => PortraitCommand.Usage, """
            Crops head/bust portraits from figure sheets or VDTM atlases and generates
            style-consistent reactive portrait state variants (hurt, critical, dead, guarding, poisoned).
            """),
        new("icon", "Scaffolds, exports and checks a module's icons.", () => IconCommand.Usage, """
            Style-linked icon authoring workflow reading source/style.json defaults: scaffolds
            source/icons/icons.json, deterministically exports RGBA PNGs, and audits display-size
            readability (silhouette fill, contrast, edge sharpness, margin).
            """),
        new("fx", "Authors, reviews and exports a module's fx workspaces.", () => FxCommand.Usage, """
            Authoring, validation, draft selection, review-flag inspection, and deterministic
            zero-GPU export/rebuild for modules/<id>/source/fx/<fx-id>/ workspaces.
            """),
        new("place-mesh", "Compiles inline place_mesh parts to binary meshes or sectors.", () => PackAssetsCommand.PlaceMeshUsage, """
            Compiles place_mesh geometry into compact binary PRMESH02 files (.prmesh), or slices
            large worlds into spatial streaming sectors (sectors/manifest.json + per-sector .prmesh/.cutaways.json/.cells.json).
            prints the replacement mesh/door/switch/cutaway binding JSON.
            """),
        new("tilemap", "Packs tilemap layers.", () => PackAssetsCommand.TilemapUsage, """
            Packs inline tilemap.layers into compact RTMAP01 binary (.rtmap) or plain UTF-8 text
            files for tilemap.layers_file and prints byte savings.
            """),
    ];

    private const string Conventions = """
        Every command accepts --json for structured output.

        Kinds: ruleset, extension, assets, campaign.
        Ranges: 1.2.3, ^1.2.0, ~1.2.0, ">=1.0.0 <2.0.0", *.
        Required modules are found in --modules directories, the "modules" list
        of the nearest tales.json, or (with neither) the module's siblings: module
        directories, and installed .rpak containers directly in those directories.
        A <path> may be an installed .rpak as well as a module directory.
        Commands that load a module set take --extension <id>,...: extension modules
        to add to the set though nothing in it requires them, such as your own class
        book for a ruleset, found where required modules are. Character files and
        saves record them, and refuse a set without them.

        Exit codes: 0 ok, 1 the module has errors or evaluation failed, 2 bad arguments.
        """;

    private const string ModuleNewUsage =
        "Usage: tales module new <kind> <id> [--dir <parent>] [--title <title>] [--provenance <text>] [--require <id>@<range>]...";

    private static string ModuleLoadUsage(string command) =>
        $"Usage: tales module {command} <path> [--modules <dir>]... [--extension <id>]...";

    /// <summary>Whether the arguments ask for help rather than for the command to run.</summary>
    public static bool Asked(IReadOnlyList<string> args) =>
        args.Count == 0
        || args[0] == "help"
        || (args.Count == 2 && args[1] == "help")
        || args.Any(arg => arg is "--help" or "-h");

    /// <summary>Prints the help the arguments ask for: one command's, a group's (<c>module --help</c>) or the list of all.</summary>
    public static int Print(IReadOnlyList<string> args, Output output)
    {
        List<string> words = args.Where(arg => arg != "help").TakeWhile(arg => !arg.StartsWith('-')).ToList();
        if (words.Count > 0)
        {
            string two = string.Join(' ', words.Take(2));
            if ((All.FirstOrDefault(each => each.Name == two) ?? All.FirstOrDefault(each => each.Name == words[0])) is CommandHelp command)
            {
                return command.Print(output);
            }

            List<CommandHelp> group = All.Where(each => each.Name.StartsWith($"{words[0]} ", StringComparison.Ordinal)).ToList();
            if (group.Count == 0 || words.Count > 1)
            {
                return output.UsageError($"Unknown command '{two}'. Run `tales --help` for the commands.");
            }

            return PrintList(group, output, null);
        }

        int code = PrintList(All, output, Conventions);
        return args.Count == 0 ? TalesCli.Usage : code;
    }

    private static int PrintList(IReadOnlyList<CommandHelp> commands, Output output, string? footer)
    {
        if (output.Json)
        {
            output.WriteJson(new { commands = commands.Select(command => new { name = command.Name, summary = command.Summary, topics = command.Topics?.Invoke() }) });
            return TalesCli.Ok;
        }

        output.Line("tales: author and check Rusty Tales modules.");
        output.Line();
        output.Line("Usage: tales <command> [options]; `tales <command> --help` describes one command.");
        output.Line("       tales --version [--json]");
        output.Line();
        foreach (CommandHelp command in commands)
        {
            output.Line($"  {command.Name,-16} {command.Summary}");
            if (command.Topics is not null)
            {
                foreach (string line in Wrapped($"Topics: {string.Join(", ", command.Topics())}.", 80))
                {
                    output.Line($"  {"",-16} {line}");
                }
            }
        }

        if (footer is not null)
        {
            output.Line();
            output.Line(footer);
        }

        return TalesCli.Ok;
    }

    private static IEnumerable<string> Wrapped(string text, int width)
    {
        string line = "";
        foreach (string word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                yield return line;
                line = "";
            }

            line = line.Length == 0 ? word : $"{line} {word}";
        }

        yield return line;
    }

    private int Print(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new { command = Name, summary = Summary, usage = Usage().Trim(), notes = Notes });
            return TalesCli.Ok;
        }

        output.Line($"tales {Name}: {Summary}");
        output.Line();
        output.Line(Usage().Trim());
        if (Notes is not null)
        {
            output.Line();
            output.Line(Notes);
        }

        return TalesCli.Ok;
    }
}
