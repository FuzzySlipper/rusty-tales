using System.Text.Json;
using RustyTales.Core.Authoring;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Expressions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Cli;

/// <summary>A <c>tales schema</c> topic: its name, one line about it and what prints it.</summary>
internal sealed record SchemaTopic(string Name, string Summary, Func<Output, DomainRegistry, int> Print);

/// <summary><c>tales schema [topic]</c>: the module format reference.</summary>
internal static class SchemaCommand
{
    private const string ManifestExample = """
        {
          "format": 1,
          "id": "my-campaign",
          "kind": "campaign",
          "version": "0.1.0",
          "tales": "0.1.0",
          "title": "My campaign",
          "requires": [ { "id": "classic", "version": "^0.1.0" }, { "id": "crypt-art", "version": "*", "releases": "github:alice/crypt-art" } ],
          "provenance": "Original content.",
          "releases": "github:alice/my-campaign"
        }
        """;

    private const string WorkspaceExample = """
        {
          "modules": ["modules", "../shared-rules"],
          "authoring": {
            "modules": ["modules/blackapple-brugh", "modules/blackapple-art"],
            "staging": ".tales/staged",
            "exports": "exports"
          }
        }
        """;

    /// <summary>Every topic that isn't a definition type: the overview, usage, errors and `tales schema --help` list these.</summary>
    internal static readonly IReadOnlyList<SchemaTopic> Topics =
    [
        new("kits", "Modular genre starter kits for `tales workspace new --kit <id>`.", (output, _) => Kits(output)),
        new("module", "The module.json manifest.", (output, _) => Manifest(output)),
        new("workspace", "The tales.json authoring workspace.", (output, _) => Workspace(output)),
        new("expressions", "The expression language and its functions.", (output, _) => Expressions(output)),
        new("operations", "What actions and conditions can do: damage, heal, conditions, checks.", (output, _) => Operations(output)),
        new("interact", "Systemic interactions: stimuli, materials, verbs and `tales interact`.", (output, _) => InteractTopic(output)),
        new("events", "Campaign event kinds and their fields.", (output, domains) => Events(output, domains)),
        new("gen-steps", "The steps a generator's layers run: fill, noise, cellular, rooms, connect, stamp, ...", (output, domains) => GeneratorSteps(output, domains)),
        new("noise", "Noise kinds for a noise step: value, gradient, cellular, white, fbm, warp.", (output, _) => Noise(output)),
        new("panel-controls", "The controls a panel's body holds, and how they read the projection.", (output, _) => PanelControls(output)),
        new("media", "Asset media kinds, sampling, and slot compatibility.", (output, _) => MediaTopic(output)),
        new("renderers", "The area and figure renderer kinds that draw areas and figure assets.", (output, domains) => RenderersTopic(output, domains)),
        new("camera", "How a 2D or isometric area is framed: camera presets, zoom, clamping and input mapping.", (output, _) => CameraTopic(output)),
        new("style", "The source/style.json visual style profile a module's art tools share.", (output, _) => StyleTopic(output)),
        new("puppets", "puppet-studio rigs as Catchlight .clm figures: the workflow and its commands.", (output, _) => PuppetsTopic(output)),
        new("live-combat", "Script commands and JSON observations for a suspended fight.", (output, _) => LiveCombat(output)),
        new("import", "Dungeon Craft (UAF) and binary FRUA (.DSN) module importers.", (output, _) => ImportTopic(output)),
        new("domains", "The registered domains and what each adds: types, kinds, commands, save sections, steps.", (output, domains) => Domains(output, domains)),
        new("character-capabilities", "Domain-owned character capability blocks.", (output, domains) => CharacterCapabilities(output, domains)),
        new("native", "Shelved: a module's own C# domain (native/), baked into Tales at build time only when a build asks for it.", (output, domains) => Native(output, domains)),
        new("scripts", "A module's TypeScript: hooks, events, queries, operations and the state it keeps.", (output, domains) => Scripts(output, domains)),
    ];

    internal static string Usage =>
        $"Usage: tales schema [<definition type> | {string.Join(" | ", Topics.Select(topic => topic.Name))}]\n"
        + "       tales schema --module <path> [--modules <dir>]... [--extension <id>]...";

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension"], []);
        if (error is null && parsed.Positionals.Count > 1)
        {
            error = Usage;
        }

        string? moduleArg = parsed.Single("--module");
        if (error is null && moduleArg is not null && parsed.Positionals.Count > 0)
        {
            error = "Pass either a schema topic or --module <path>, not both.";
        }

        if (error is null && moduleArg is null && (parsed.All("--modules").Count > 0 || parsed.All("--extension").Count > 0))
        {
            error = "--modules and --extension require --module <path>.";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (moduleArg is not null)
        {
            return ScopedModule(moduleArg, parsed, output, workingDirectory, domains);
        }

        string? topic = parsed.Positionals.Count == 0 ? null : parsed.Positionals[0];
        if (topic is null)
        {
            return Overview(output, domains);
        }

        if (Topics.FirstOrDefault(each => each.Name == topic) is SchemaTopic found)
        {
            return found.Print(output, domains);
        }

        DefinitionType? type = DefinitionReader.FindType(topic, domains);
        if (type is null)
        {
            string types = string.Join(", ", DefinitionReader.AllTypes(domains).Select(definition => definition.Name));
            return output.UsageError($"'{topic}' is not a schema topic. Topics: {types}, {string.Join(", ", Topics.Select(each => each.Name))}.");
        }

        return Type(output, type, domains);
    }

    private static int GeneratorSteps(Output output, DomainRegistry domains)
    {
        return Shapes(output, "steps", DefinitionReader.GeneratorSteps(domains), GenerationTypes.LayerFields, [
            "A generator's \"layers\" run in order on its canvas. Each is { \"id\", \"step\": <name>, ...fields }.",
            "Whole-canvas fields read gen (gen.width, gen.height, gen.param.<p>, gen.count.<feature>, gen.cells.<terrain>);",
            "per-cell fields (where, chance, weight) also read cell (cell.x, cell.y, cell.terrain, cell.feature, cell.region, cell.region_size, cell.border, cell.locked, cell.sightline, cell.is.<terrain>, cell.near.<terrain>, cell.value.<channel>, cell.distance.<feature>, cell.los.<feature>).",
            "Every layer has these fields besides its step's own:",
        ]);
    }

    private static int CharacterCapabilities(Output output, DomainRegistry domains)
    {
        return Shapes(output, "capabilities", domains.CharacterCapabilities.Select(capability => capability.Shape).ToList(), [], [
            "Character capabilities are optional domain-owned state. Each registered capability describes its definition block here.",
            "Character files and campaign saves keep an attached capability under its ID, with its domain's state version.",
        ]);
    }

    private static int Noise(Output output)
    {
        return Shapes(output, "kinds", GenerationTypes.Noises, [], [
            "A noise step writes a channel from a noise: { \"kind\": <name>, ...fields }. Bases (value, gradient,",
            "cellular, white) sample a lattice; fbm and warp wrap other noises. Samples are 0 to 1, in fixed point,",
            "so a seed gives the same channel on every host. Rules read it as cell.value.<channel>.",
        ]);
    }

    private static int PanelControls(Output output)
    {
        return Shapes(output, "kinds", Panels.Controls, [Panels.Control.Common![0]], [
            "A panel's body holds controls: { \"kind\": <name>, ...fields }. Text reads the projection in braces.",
            Panels.BindingHelp,
            "Every button sends its command line, the same line the console and `tales play` take. Every control has:",
        ]);
    }

    private static int PuppetsTopic(Output output)
    {
        string[] workflow =
        [
            "Follow .claude/skills/puppet-pipeline/SKILL.md (and puppet-studio's). Rigs live in their module's source/puppets/<id>/ beside a README that says what they are.",
            "Once per machine: ../puppet-studio/bin/puppet-studio setup-measure (the pinned RTMW venv); pick an idle ComfyUI host with `art-tools status`.",
            "Choose the view first (puppet-studio docs/views.md): the template follows where the figure is shown. A first_person combat foe faces the party: --template lineup-front. side_view figures: --template battle-side (facing left nearly side-on; the game mirrors it); tactical figures: --template tactical-side (the same pose seen from above). The side templates are painted as a sprint (all four limbs whole, legs as parts) and the rig turns arms and legs into a planted stance, so judge the rig preview. Give all three See-through backfill after the pick. Walkers for overhead areas: --template walk-overhead paints one turnaround (five facings) and the pick builds a rig per facing with a walk clip; they are not exported to the game yet. humanoid-armsclear and beast-crouched-winged hold the arms out (a rigging pose); keep them for figures without See-through layers.",
            "Paint a first round of drafts from a template: tales puppet new <module-dir> <id> --template lineup-front|battle-side|tactical-side|humanoid-armsclear|beast-crouched-winged --style <style> --subject \"...\" --count 6 [--note \"...\"] [--colour REGION=#RRGGBB]... [--weapon-kind sword --weapon-subject \"...\" --weapon-seeds 4,5] --comfy HOST:PORT. Each draft is rigged roughly and animated for the review page.",
            "Patch reviews drafts in the Tales Workbench (Puppets tab > Drafts, or puppet-studio serve <workspace> at #drafts): he marks them good/maybe/bad, leaves notes, and picks one. Read his verdicts with tales puppet drafts <char-dir> --json, then paint the next round over his pick: tales puppet generate <char-dir> --from chosen --strength 0.3-0.7 --count 4 --note \"what this round changes, per his notes\" --comfy HOST:PORT. Repeat until he is happy; drafts stay in source/ and never reach the module.",
            "Own pose-locked art instead of drafts: tales puppet init <char-dir> --source <png> --pose <pose.json> --measure; on a busy background add --cutout alphaanything --describe \"the whole figure\" --comfy HOST:PORT (a host with the AlphaAnything nodes: den-m5 or the GPU lab, see `art-tools resources`), which keeps the painting's pixels under AlphaAnything's alpha; compare cutout/alphaanything.png with source_rgba.png.",
            "Build Patch's pick: tales puppet pick <char-dir> [--weapon-seed M] --prune (or --seed N; --score ranks drafts by the rig audits when nobody is reviewing). Joints and the weapon grip are measured on the painting; never hand-tune them.",
            "Read audit.json and build/audit/sheet.png: ship status ok. Each PS07-PS11 warning names its fix; record a checked joint with pick --pivot JOINT=X,Y (kept in generation.json).",
            "tales puppet export-sheet <char-dir> --module <module-dir> --defs puppets.json --puppet --height <px> --world-height <cells> writes puppets/<id>.clm, its fallback sheet and definition, and records its settings in tales-export.json. Match --height and --world-height to the module's other figures (their tales-export.json): same frame height, and a world height in cells that sizes the body beside them.",
            "tales puppet rebuild <module-dir>/source/puppets rebuilds every character from its record, re-exports it, keeping its build and bakes (source/ is left out of the module by .rusty-exclude). tales puppet generate <char-dir> --from-record --comfy HOST:PORT repaints recorded seeds.",
            "Covered pixels (the torso under an arm, the far arm behind the body) are backfilled with a smear of the part's own colours. For a figure whose limbs reveal a lot when they move, tales puppet seethrough <char-dir> --comfy HOST:PORT fills them from See-through's whole-part layers instead, cuts the arms along the layers' outlines rather than the joints' straight lines, and builds body clothing a cut put in an arm (a tabard edge) as body so it stops swinging with the arm (kept in seethrough/, so rebuilds need no GPU); tales puppet backfill <char-dir> smear switches back. Re-export with tales puppet rebuild <char-dir>.",
            "Wardrobes (people who change clothes): pick a plain base body per body type (same template, so the same joints), then tales puppet wardrobe new <module-dir>/source/puppets/<id> --base <char-dir> --body man|woman|....",
            "Paint outfits on every body at once so they share one design: tales puppet wardrobe outfit <wardrobe-dir> <other-wardrobe-dir> --id plate --describe \"...\" --comfy HOST:PORT (one side-by-side Qwen-Image edit, then a skin matte for each). Heads: tales puppet wardrobe head <wardrobe-dir> --id braided --describe \"...\" --comfy HOST:PORT.",
            "tales puppet wardrobe build <wardrobe-dir> cuts every layer and compiles one puppet with params outfit and head; export-sheet <wardrobe-dir> --module ... [--wear outfit=plate,head=braided] ships it with the sheet's \"wardrobe\" (the choices; --wear picks the fallback frames).",
            "Dress characters with data: a character's \"look\" names the sheet and its own choices ({ \"sprite\": \"art:adventurer_m\", \"choices\": { \"head\": \"braided\" } }; tales character make --look --choices), and an item figure ({ \"type\": \"figure\", \"item\": \"rules:plate\", \"wears\": { \"outfit\": \"plate\" } }) puts its choices on whoever has the item equipped.",
            "Orbit-backed 8-direction walkers & per-part view banks (one approved painting -> 8 unmirrored facings, zero mesh/splat): tales puppet orbit guide <char-dir> --pitch 25 (native 3D capsule guide, zero Blender), tales puppet orbit run <char-dir> --comfy HOST:PORT (73f H3 REF2VA orbit), tales puppet orbit bank <char-dir> (24-angle 3D-depth-aware part view bank), then tales puppet orbit build <char-dir> [--interp] (single runtime Catchlight .clm with dynamic ZOrder, modular outfits/heads, weapon & mocaps; run tales puppet orbit interp <char-dir> then build --interp for 2.5D optical-flow Deform mesh warping & cross-fade with ~half the VRAM and zero angle-swap pops on slow turns / 300+ px combat puppets) or tales puppet orbit bake <char-dir> --clip walk --facing all8 [--interp] [--outfit-bank <dir>] [--weapon <png>] (dynamic 3D Z-order sheets exportable with export-sheet --clips walk_s,walk_sw,...). Shared-guide modular wardrobes: tales puppet orbit wardrobe <wardrobe-dir> --kind outfit|head --id <id> --comfy HOST:PORT runs dressed paintings against the base body's identical orbit guide. For hunched/curled combat mocap, modular head/outfit swaps, or re-angled camera pitches (--pitch 35), use Bone-Local VDTM on a fast ~20-35s 4-view voxel-remeshed Hunyuan3D-2mv proxy: tales puppet orbit vdtm-proxy <char-dir> --comfy HOST:PORT, export a compact portable GPU runtime binary (<5 MB VRAM) with tales puppet orbit vdtm-export <char-dir> [--mocap name=file.glb], and bake offline sheets on GPU or CPU with tales puppet orbit vdtm-bake <char-dir> [--gpu] [--outfit-dir <dir>] [--head-dir <dir>] --clip ... --facing all8 [--pitch 35] [--mocap <file.glb>] (14-bone DQS rig with rigid head/horns and planted ankles sampling the unbaked H3 paintings directly, zero splat baking).",
            "Post the audit sheet and an in-game clip (scripts/playtest-clip.sh) to the Workbench feed (AGENTS.md).",
        ];
        if (output.Json)
        {
            output.WriteJson(new
            {
                topic = "puppets",
                summary = "puppet-studio rigs become Catchlight .clm puppets on figure sheets: rigs live in a module's source/ folder, joints and weapon grips are measured on the painting (RTMW), and export-sheet --puppet ships the .clm with a baked fallback sheet. A wardrobe is one base rig with swappable outfit and head layers, chosen per character by its look and its equipped items.",
                workflow,
                discovery = new
                {
                    executable = new[] { "$PUPPET_STUDIO_BIN", "$PUPPET_STUDIO/bin/puppet-studio", "puppet-studio on PATH", "a puppet-studio checkout beside any folder above the working directory" },
                    workspaces = new[] { "--puppets <dir>", "$TALES_PUPPETS_DIR", "tales.json authoring.puppets", "puppets/", "art-src/puppets/" },
                },
                commands = new[]
                {
                    "tales puppet new <module-dir> <id> --template <id> --style <id> --subject \"...\" (--seeds 1,2,3 | --count N) [--note \"...\"] [...] --comfy HOST:PORT [--json]",
                    "tales puppet generate <char-dir> --from chosen|<seed> [--strength 0.5] --count N [--subject \"...\"] [--note \"...\"] --comfy HOST:PORT [--json]",
                    "tales puppet drafts <char-dir> [--preview] [--json]",
                    "tales puppet pick <char-dir> (--score [--weapon-seed N] | [--seed N] [--weapon-seed N] [--pivot JOINT=X,Y]... [--prune]) [--json]",
                    "tales puppet generate <char-dir> --from-record --comfy HOST:PORT [--json]",
                    "tales puppet init <char-dir> --source <painting.png> --pose <pose.json> [--measure] [--cutout key|alphaanything --describe \"...\" --comfy HOST:PORT [--cutout-model klein|qwen]] [--json]",
                    "tales puppet rebuild <char-dir | folder of char-dirs> [--json]",
                    "tales puppet seethrough <char-dir> --comfy HOST:PORT [--seed N] [--json]",
                    "tales puppet backfill <char-dir> smear|seethrough [--json]",
                    "tales puppet status [<workspace-or-char>] [--puppets <dir>] [--json]",
                    "tales puppet flags [<workspace-or-char>] [--open-only] [--puppets <dir>] [--json]",
                    "tales puppet measure <char-dir> [--floor <score>] [--keep-labels] [--json]",
                    "tales puppet build <char-dir> [--bake] [--animation <clip>] [--json]",
                    "tales puppet bake <char-dir> [--animation <clip>] [--scale <n>] [--pot] [--json]",
                    "tales puppet heal <char-dir> [--no-bake] [--json]",
                    "tales puppet export-sheet <char-dir | wardrobe-dir> --module <module-dir> [--id <asset-id>] [--clips idle,attack,recoil:hit] [--height 160] [--world-height 1.0] [--faces right] [--sampling linear] [--defs puppets.json] [--puppet] [--wear outfit=<choice>,head=<choice>] [--rebake] [--json]",
                    "tales puppet wardrobe new <wardrobe-dir> --base <char-dir> --body <word>",
                    "tales puppet wardrobe outfit <wardrobe-dir> [<wardrobe-dir>...] --id <id> --describe \"...\" [--seed N] --comfy HOST:PORT",
                    "tales puppet wardrobe head <wardrobe-dir> --id <id> --describe \"...\" [--seed N] --comfy HOST:PORT",
                    "tales puppet wardrobe build <wardrobe-dir>",
                    "tales puppet wardrobe bake <wardrobe-dir> --animation <clip> [--wear outfit=<choice>]... [--frames]",
                    "tales puppet orbit guide <char-dir> [--template <id>] [--source <png>] [--pitch 25] [--lighting even] [--hands fists|open] [--spread <deg>]",
                    "tales puppet orbit run <char-dir> --comfy HOST:PORT [--guide-from <base-dir>] [--source <png>] [--seed N]",
                    "tales puppet orbit bank <char-dir> [--guide-from <base-dir>] [--step 3]",
                    "tales puppet orbit interp <char-dir> [--step 6] [--grid 6] [--flow-res 256]",
                    "tales puppet orbit build <char-dir> [--clips idle,walk,attack,recoil,turn360] [--interp] [--turn-frames N] [--outfit name=dir] [--head name=dir] [--weapon <png>] [--weapon-hand l|r] [--mocap name=file.glb[:clip[:l|r]]] [--tex-size 384]",
                    "tales puppet orbit bake <char-dir> [--clip walk|idle|attack|recoil|turn360] [--facing all8|s|...] [--height 160] [--interp] [--outfit-bank <dir>] [--head-bank <dir>] [--weapon <png>] [--weapon-hand l|r] [--mocap <file.glb>] [--mocap-clip <name>] [--preview-mp4 <mp4>]",
                    "tales puppet orbit wardrobe <wardrobe-dir> --kind outfit|head --id <id> --comfy HOST:PORT [--seed N]",
                    "tales puppet orbit vdtm-proxy <char-dir> --comfy HOST:PORT [--seed 42] [--tris 20000] [--two-view]",
                    "tales puppet orbit vdtm-face <char-dir> --comfy HOST:PORT [--cell-res 256] [--detail-match 0.55] [--skin-match 0.80] [--rebuild-atlas]",
                    "tales puppet orbit vdtm-export <char-dir> [--out <file.rvdtm>] [--clips idle,walk,attack,recoil] [--mocap name=file.glb[:clip[:l|r]]] [--max-tex-dim 256|512] [--max-vram-mb 4.65] [--no-face]",
                    "tales puppet orbit vdtm-engine <rvdtm-or-char-dir> --out-dir <module-dir>/puppets [--name <id>] [--sharpness 10.0] [--wardrobe outfit:<choice>=<file.vdtm>]",
                    "puppet-studio orbit vdtm-view <file.rvdtm|char-dir|workspace> [--host 127.0.0.1] [--port 8976] [--no-open]",
                    "tales puppet orbit vdtm-bake <char-dir> [--gpu] [--rvdtm <file.rvdtm>] [--head-rvdtm <file.rvdtm>] [--proxy <glb>] [--outfit-dir <dir>] [--head-dir <dir>] [--clip walk|idle|attack|recoil|turn360] [--facing all8|s|...] [--height 160] [--pitch <deg>] [--weapon <png>] [--weapon-hand l|r] [--mocap <file.glb>] [--mocap-clip <name>] [--out-dir <dir>]",
                },
                defaultClips = new[]
                {
                    new { source = "idle", animation = "idle", loop = true },
                    new { source = "attack", animation = "attack", loop = false },
                    new { source = "recoil", animation = "hit", loop = false },
                },
                example = "modules/wizardry-art/source/ (README.md, puppets/<id>/generation.json, tales-export.json; wardrobes puppets/adventurer_m and adventurer_f)",
            });
            return TalesCli.Ok;
        }

        output.Line("Puppets (puppet-studio rigs as Catchlight .clm figures):");
        int step = 1;
        foreach (string line in workflow)
        {
            output.Line($"  {step++}. {line}");
        }

        output.Line("  Review pins: tales puppet flags [<workspace>] --open-only --json; tales review list <module-dir> [--puppets <dir>] --json");
        output.Line("  Worked example: modules/wizardry-art/source/ (README.md, puppets/<id>/generation.json, tales-export.json).");
        return TalesCli.Ok;
    }

    private static int Overview(Output output, DomainRegistry domains)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                types = DefinitionReader.AllTypes(domains).Select(type => new { name = type.Name, description = type.Description }),
                topics = Topics.Select(topic => topic.Name),
                scopedDiscovery = "tales schema --module <path> [--modules <dir>]... [--json]",
            });
            return TalesCli.Ok;
        }

        output.Line("A module is a directory with module.json and .json definition files.");
        output.Line($"Its {ManifestReader.SourceDirectory}/ folder holds what made the module (prompts, generator scripts, source paintings, rig workspaces): nothing there is loaded or referenced.");
        output.Line($"Its {BundleExclusions.FileName} (one glob per line, for example {ManifestReader.SourceDirectory}/** and **/Thumbs.db) leaves files out of the module's bundle, container and identity; tool output may stay there.");
        output.Line("Each definition file holds one definition object or an array of definitions, each with \"type\" (below) and \"id\".");
        output.Line("Definitions may inherit top-level fields with \"extends\", and extension/campaign modules may override required modules' definitions with \"type\": \"patch\".");
        output.Line("Run `tales schema <topic>` for details, or `tales schema --module <path>` for a scoped summary of one ruleset or campaign.");
        output.Line();
        output.Line("Definition types:");
        foreach (DefinitionType type in DefinitionReader.AllTypes(domains))
        {
            output.Line($"  {type.Name,-19} {type.Description}");
        }

        output.Line();
        output.Line("Other topics:");
        foreach (SchemaTopic topic in Topics)
        {
            output.Line($"  {topic.Name,-19} {topic.Summary}");
        }

        return TalesCli.Ok;
    }

    private static int Kits(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                kits = GenreKits.All.Select(kit => new
                {
                    id = kit.Id,
                    title = kit.Title,
                    summary = kit.Summary,
                    combatPresentation = kit.CombatPresentation,
                    partyStyle = kit.PartyStyle,
                    highlights = kit.Highlights,
                    patterns = kit.Patterns,
                    scaffold = $"tales workspace new <dir> --kit {kit.Id}",
                }),
            });
            return TalesCli.Ok;
        }

        output.Line("Genre starter kits scaffold a complete, validated workspace (scoped ruleset, starter art,");
        output.Line("example campaign, smoke playtest script, and kit guide):");
        foreach (GenreKit kit in GenreKits.All)
        {
            output.Line();
            output.Line($"{kit.Id}: {kit.Title}");
            output.Line($"  {kit.Summary}");
            output.Line($"  combat presentation: {kit.CombatPresentation}");
            output.Line($"  party style:         {kit.PartyStyle}");
            output.Line($"  scaffold:            tales workspace new <dir> --kit {kit.Id}");
            output.Line("  highlights:");
            foreach (string highlight in kit.Highlights)
            {
                output.Line($"    - {highlight}");
            }

            output.Line("  reusable patterns:");
            foreach (string pattern in kit.Patterns)
            {
                output.Line($"    - {pattern}");
            }
        }

        return TalesCli.Ok;
    }

    private static int ScopedModule(string moduleArg, Arguments parsed, Output output, string workingDirectory, DomainRegistry domains)
    {
        string path = Path.GetFullPath(moduleArg, workingDirectory);
        List<string> searchDirectories = parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList();
        ModuleSet set = ModuleSets.Load(path, searchDirectories, domains, ModuleSets.Extensions(parsed));
        if (!set.IsValid || set.Rules is null)
        {
            return output.ModuleErrors(set);
        }

        RuleSet rules = set.Rules;
        LoadedModule? rulesetModule = set.LoadOrder.FirstOrDefault(module => module.Manifest.Kind == ModuleKind.Ruleset);
        Definition? campaign = rules.OfType(DefinitionTypes.Campaign).FirstOrDefault();
        List<Definition> combats = rules.OfType(DefinitionTypes.Combat).ToList();
        string presentation = campaign?.Json.TryGetProperty("combat_presentation", out JsonElement campPres) == true
            ? campPres.GetString()!
            : combats.FirstOrDefault()?.Json.TryGetProperty("presentation", out JsonElement combPres) == true
                ? combPres.GetString()!
                : "tactical";

        var attributes = rules.OfType(DefinitionTypes.Attribute).Select(def => new
        {
            id = def.Id,
            name = def.Name,
            min = def.Json.GetProperty("min").GetInt32(),
            max = def.Json.GetProperty("max").GetInt32(),
        }).ToList();

        var derived = rules.OfType(DefinitionTypes.Derived).Select(def => new
        {
            id = def.Id,
            name = def.Name,
            type = ExprTypes.Name(rules.Stats[def.Id].Type),
            showOnSheet = def.Json.TryGetProperty("show_on_sheet", out JsonElement show) && show.GetBoolean(),
        }).ToList();

        var tracks = rules.OfType(DefinitionTypes.Track).Select(def => new
        {
            id = def.Id,
            name = def.Name,
            fromLevels = def.Json.TryGetProperty("from_levels", out JsonElement fl) && fl.GetBoolean(),
        }).ToList();

        var currencies = rules.OfType(DefinitionTypes.Currency).Select(def => new { id = def.Id, name = def.Name }).ToList();
        var classes = rules.OfType(DefinitionTypes.Class).Select(def => new { id = def.QualifiedId, name = def.Name, levels = def.Json.GetProperty("levels").GetArrayLength() }).ToList();
        var races = rules.OfType(DefinitionTypes.Race).Select(def => new { id = def.QualifiedId, name = def.Name }).ToList();
        var checks = rules.OfType(DefinitionTypes.Check).Select(def => new { id = def.QualifiedId, name = def.Name, succeeds = def.Json.GetProperty("succeeds").GetString()! }).ToList();
        var conditions = rules.OfType(DefinitionTypes.Condition).Select(def => new { id = def.QualifiedId, name = def.Name }).ToList();
        var actions = rules.OfType(DefinitionTypes.Action).Select(def => new
        {
            id = def.QualifiedId,
            name = def.Name,
            target = def.Json.GetProperty("target").GetString()!,
            parameters = def.Json.TryGetProperty("parameters", out JsonElement parameters)
                ? parameters.EnumerateArray().Select(entry => entry.GetString()!).ToList()
                : [],
        }).ToList();
        var items = rules.OfType(DefinitionTypes.Item).Select(def => new
        {
            id = def.QualifiedId,
            name = def.Name,
            kind = def.Json.GetProperty("kind").GetString()!,
            cost = def.Json.GetProperty("cost").GetDecimal(),
            currency = def.Json.GetProperty("currency").GetString()!,
        }).ToList();
        var spells = rules.OfType(DefinitionTypes.Spell).Select(def => new { id = def.QualifiedId, name = def.Name }).ToList();
        var characters = rules.OfType(DefinitionTypes.Character).Select(def => new { id = def.QualifiedId, name = def.Name, xp = def.TryGet("combat.xp", out System.Text.Json.JsonElement xp) ? xp.GetInt32() : 0 }).ToList();
        var resting = rules.OfType(RestDomain.Policy).Select(def => new { id = def.QualifiedId, unit = def.Json.GetProperty("unit").GetString()! }).ToList();
        var assets = rules.OfType(DefinitionTypes.Asset).Select(def => new
        {
            id = def.QualifiedId,
            media = Media.MediaOf(def),
            slots = Media.Slots.Where(slot => Media.Problem(slot.Name, def) is null).Select(slot => slot.Name).ToList(),
        }).ToList();
        var skins = rules.OfType(DefinitionTypes.Skin).Select(def => new { id = def.QualifiedId, name = def.Name }).ToList();
        var variables = rules.Variables.Values.Concat(rules.AreaVariables.Values).Select(def => new
        {
            id = def.Id,
            scope = def.Json.TryGetProperty("scope", out JsonElement scope) ? scope.GetString()! : "campaign",
            type = def.Json.GetProperty("value_type").GetString()!,
        }).ToList();
        IReadOnlyList<ModuleScriptsLoaded> scripted = rules.Scripts?.Modules ?? [];
        var hooks = domains.HookPoints.Select(point => new
        {
            name = point.Name,
            answeredBy = scripted.Where(module => module.Hooks.Contains(point.Name)).Select(module => $"script {module.Id}")
                .Concat(domains.Hooks.Where(hook => hook.Point == point).Reverse().Select(hook => $"hook {hook.Id}"))
                .ToList(),
        }).ToList();
        var events = domains.EventPoints.Select(point => new
        {
            name = point.Name,
            handledBy = domains.EventHandlers.Where(handler => handler.Point == point).Select(handler => $"handler {handler.Id}")
                .Concat(scripted.Where(module => module.Events.Contains(point.Name)).Select(module => $"script {module.Id}"))
                .ToList(),
        }).ToList();

        // What a script or area data here may use from its own module and its direct requires:
        // behaviors to attach and exported queries, actions and events (packed modules included).
        HashSet<string> visible = [set.Root!.Id, .. set.Root.Requires.Select(require => require.Id)];
        List<ModuleManifest> visibleManifests = set.LoadOrder
            .Select(loaded => loaded.Manifest)
            .Where(manifest => visible.Contains(manifest.Id) && manifest.Scripts is not null)
            .ToList();
        var behaviors = visibleManifests.SelectMany(manifest => manifest.Scripts!.BehaviorsOrEmpty.Select(behavior => new
        {
            id = $"{manifest.Id}:{behavior.Name}",
            config = behavior.Config.ToTypeScript(optionalNullableFields: true),
        })).ToList();
        var exports = visibleManifests.SelectMany(manifest =>
        {
            ModuleScriptExports declared = manifest.Scripts!.ExportsOrEmpty;
            return declared.Queries.Select(query => new { kind = "query", id = $"{manifest.Id}:{query.Name}" })
                .Concat(declared.Actions.Select(action => new { kind = "action", id = $"{manifest.Id}:{action.Name}" }))
                .Concat(declared.Events.Select(declaredEvent => new { kind = "event", id = $"{manifest.Id}:{declaredEvent.Name}" }));
        }).ToList();

        List<ModuleScriptsLoaded> visibleScripts = scripted
            .Where(module => visible.Contains(module.Id))
            .ToList();
        var moduleCommands = visibleScripts.SelectMany(module => module.Commands
            .Where(verb => !module.HiddenCommands.Contains(verb))
            .OrderBy(verb => verb, StringComparer.OrdinalIgnoreCase)
            .Select(verb =>
            {
                module.CommandHelp.TryGetValue(verb, out ScriptCommandInfo? help);
                return new
                {
                    module = module.Id,
                    verb,
                    usage = help?.Usage,
                    description = help?.Description,
                    costsTime = !module.ZeroCostCommands.Contains(verb),
                };
            })).ToList();
        var commandForms = visibleScripts.SelectMany(module => module.CommandForms.Select(form => new
        {
            module = form.ModuleId,
            verb = form.Verb,
            syntax = form.Syntax,
            description = form.Description,
            gate = form.Gate,
        })).ToList();
        var commandExtensions = visibleScripts.SelectMany(module => module.CommandExtensions
            .OrderBy(verb => verb, StringComparer.OrdinalIgnoreCase)
            .Select(verb => new
            {
                module = module.Id,
                verb,
            })).ToList();
        var views = visibleScripts.SelectMany(module => module.Views
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new
            {
                module = module.Id,
                name = entry.Key,
                reads = entry.Value,
            })).ToList();
        var answeredHooks = hooks.Where(h => h.answeredBy.Count > 0).ToList();
        IReadOnlyList<string> relevantCommands = set.Root!.Kind == ModuleKind.Assets
            ? []
            : RustyTales.Core.Campaigns.CampaignRunner.RelevantVerbsFor(rules, domains);
        HashSet<string> viewReadSlices = views.SelectMany(v => v.reads).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ModuleUse use = new(rules);
        var scopedDefinitionTypes = ScopedDefinitionTypes(set, rules, use, domains);
        var scopedOperations = ScopedOperations(set, domains);
        var scopedPrimitives = ScopedScriptPrimitives(set, use, domains, viewReadSlices);

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                module = new { id = set.Root!.Id, kind = ModuleKinds.Name(set.Root.Kind), version = set.Root.Version.ToString() },
                ruleset = rulesetModule?.Manifest.Id,
                combatPresentation = presentation,
                hasStartingParty = campaign is not null && PartyDomain.NamesStarters(campaign),
                combats = combats.Select(def => new
                {
                    id = def.QualifiedId,
                    hasField = def.Json.TryGetProperty("field", out _),
                    budgets = def.Json.GetProperty("budget").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()!).ToList(),
                    track = def.Json.GetProperty("track").GetString()!,
                }),
                attributes,
                derived,
                tracks,
                currencies,
                classes,
                races,
                checks,
                conditions,
                actions,
                items,
                spells,
                characters,
                resting,
                assets,
                skins,
                variables,
                hooks,
                answeredHooks,
                events,
                behaviors,
                exports,
                commands = moduleCommands,
                commandForms,
                commandExtensions,
                views,
                relevantCommands,
                definitionTypes = scopedDefinitionTypes,
                operations = scopedOperations,
                scriptPrimitives = scopedPrimitives,
                authoringTips = new[]
                {
                    "Group related definitions into JSON arrays in a single .json file (e.g. events.json, characters.json).",
                    "Use \"extends\": \"<id>\" or \"<module>:<id>\" to derive variants without copying unchanged fields.",
                    "Use \"type\": \"patch\" in an extension or campaign module to override fields on a required module's definition.",
                },
            });
            return TalesCli.Ok;
        }

        output.Line($"Scoped schema for {set.Root!.Id} ({ModuleKinds.Name(set.Root.Kind)}, ruleset: {rulesetModule?.Manifest.Id ?? "none"})");
        if (combats.Count > 0 || campaign?.Json.TryGetProperty("combat_presentation", out _) == true)
        {
            output.Line($"  combat presentation: {presentation}");
        }

        if (campaign is not null)
        {
            string partyMode = PartyDomain.PlaysAlone(campaign)
                ? "one character, the campaign's player"
                : campaign.Json.TryGetProperty("starting_party", out JsonElement sp)
                ? $"fixed starting_party ({sp.GetArrayLength()} characters)"
                : campaign.Json.TryGetProperty("party", out _) ? $"custom party ({PartyDomain.SizeOf(campaign).Min}..{PartyDomain.SizeOf(campaign).Max})"
                : "no party";
            output.Line($"  party mode:          {partyMode}");
        }

        WriteIdList(output, "attributes", attributes.Select(a => $"{a.id} ({a.min}..{a.max})"));
        WriteIdList(output, "derived", derived.Select(d => d.showOnSheet ? $"{d.id} [{d.type}, sheet]" : $"{d.id} [{d.type}]"));
        WriteIdList(output, "tracks", tracks.Select(t => t.fromLevels ? $"{t.id} (from_levels)" : t.id));
        WriteIdList(output, "currencies", currencies.Select(c => c.id));
        WriteIdList(output, "classes", classes.Select(c => $"{c.id} ({c.levels} lvls)"));
        WriteIdList(output, "races", races.Select(r => r.id));
        WriteIdList(output, "checks", checks.Select(c => $"{c.id} ({c.succeeds})"));
        WriteIdList(output, "conditions", conditions.Select(c => c.id));
        WriteIdList(output, "actions", actions.Select(a => a.parameters.Count == 0 ? $"{a.id} [{a.target}]" : $"{a.id} [{a.target}; params: {string.Join(", ", a.parameters)}]"));
        WriteIdList(output, "items", items.Select(i => $"{i.id} ({i.kind}, {i.cost} {i.currency})"));
        WriteIdList(output, "spells", spells.Select(s => s.id));
        WriteIdList(output, "characters", characters.Select(m => $"{m.id} ({m.xp} xp)"));
        WriteIdList(output, "resting", resting.Select(r => $"{r.id} ({r.unit})"));
        WriteIdList(output, "assets", assets.Select(a => $"{a.id} [{a.media}: {string.Join("/", a.slots)}]"));
        WriteIdList(output, "skins", skins.Select(s => s.id));
        WriteIdList(output, "variables", variables.Select(v => $"{v.scope}.var.{v.id} ({v.type})"));
        WriteIdList(output, "hooks", answeredHooks.Select(h => $"{h.name} ({string.Join(", then ", h.answeredBy)})"));
        WriteIdList(output, "events", events.Where(e => e.handledBy.Count > 0).Select(e => $"{e.name} ({string.Join(", then ", e.handledBy)})"));
        WriteIdList(output, "commands", moduleCommands.Select(c => string.IsNullOrWhiteSpace(c.description) ? $"{c.module}:{c.verb}" : $"{c.module}:{c.verb} ({c.description})"));
        WriteIdList(output, "forms", commandForms.Select(f => f.gate is null ? $"{f.syntax} [{f.module}] ({f.description})" : $"{f.syntax} [{f.module}, gate: {f.gate}] ({f.description})"));
        WriteIdList(output, "extends", commandExtensions.Select(e => $"{e.module}:{e.verb}"));
        WriteIdList(output, "views", views.Select(v => v.reads.Count == 0 ? $"{v.module}:{v.name}" : $"{v.module}:{v.name} (reads: {string.Join(", ", v.reads)})"));
        WriteIdList(output, "behaviors", behaviors.Select(b => $"{b.id} {b.config}"));
        WriteIdList(output, "exports", exports.Select(e => $"{e.kind} {e.id}"));
        WriteIdList(output, "def types", scopedDefinitionTypes.Select(t => t.name));
        WriteIdList(output, "operations", scopedOperations.Select(o => o.op));
        WriteIdList(output, "script roots", scopedPrimitives.roots);
        WriteIdList(output, "queries", scopedPrimitives.queries);
        WriteIdList(output, "slices", scopedPrimitives.slices);
        WriteIdList(output, "play cmds", relevantCommands);
        if (behaviors.Count > 0 || exports.Count > 0)
        {
            output.Line("  (`tales module inspect <module> behaviors` or `exports` gives each one's description, state, payload and an attachment example.)");
        }

        output.Line();
        output.Line("Authoring tips: use multi-definition JSON arrays, \"extends\" for variants, and \"type\": \"patch\" for overrides; run `tales schema scripts` for all hook/event points.");
        return TalesCli.Ok;
    }

    private static void WriteIdList(Output output, string label, IEnumerable<string> entries)
    {
        List<string> list = entries.ToList();
        if (list.Count == 0)
        {
            return;
        }

        output.Line($"  {label,-12} {string.Join(", ", list)}");
    }

    private sealed record ScopedTypeEntry(string name, string description);

    private sealed record ScopedOpEntry(string op, string description);

    private sealed record ScopedPrimitivesEntry(List<string> roots, List<string> queries, List<string> slices);

    private static List<ScopedTypeEntry> ScopedDefinitionTypes(ModuleSet set, RuleSet rules, ModuleUse use, DomainRegistry domains)
    {
        ModuleKind kind = set.Root!.Kind;
        HashSet<string> allowed = new(StringComparer.Ordinal);
        foreach (DefinitionType dt in DefinitionTypes.All.Concat(domains.DefinitionTypes))
        {
            if (rules.OfType(dt).Any())
            {
                allowed.Add(dt.Name);
            }
        }

        if (kind == ModuleKind.Assets)
        {
            foreach (string t in new[] { "asset", "skin", "sound_bank", "fx", "vignette", "wall_set", "tileset", "portrait" })
            {
                allowed.Add(t);
            }
        }
        else if (kind is ModuleKind.Campaign or ModuleKind.Extension)
        {
            foreach (string t in new[] { "campaign", "area", "event", "variable", "interaction", "stimulus", "panel", "keybinding" })
            {
                allowed.Add(t);
            }

            if (use.Party)
            {
                allowed.Add("character");
            }

            if (use.Tactics)
            {
                allowed.Add("tactics");
                allowed.Add("body");
                allowed.Add("timed_action");
                allowed.Add("formation");
            }

            if (use.Combats)
            {
                allowed.Add("encounter");
            }

            if (use.Tilemaps)
            {
                allowed.Add("tileset");
            }
        }
        else if (kind == ModuleKind.Ruleset)
        {
            foreach (string t in new[] { "variable", "track", "condition", "operations", "interaction", "stimulus" })
            {
                allowed.Add(t);
            }

            if (use.Party)
            {
                allowed.Add("attribute");
                allowed.Add("derived");
                allowed.Add("check");
            }

            if (use.Spells)
            {
                allowed.Add("spell");
            }

            if (use.Combats)
            {
                allowed.Add("combat");
                allowed.Add("action");
                allowed.Add("character");
            }
        }

        List<ScopedTypeEntry> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (DefinitionType dt in DefinitionTypes.All.Concat(domains.DefinitionTypes))
        {
            if (allowed.Contains(dt.Name) && seen.Add(dt.Name))
            {
                result.Add(new ScopedTypeEntry(dt.Name, dt.Description));
            }
        }

        return result;
    }

    private static List<ScopedOpEntry> ScopedOperations(ModuleSet set, DomainRegistry domains)
    {
        if (set.Root!.Kind == ModuleKind.Assets)
        {
            return [];
        }

        return domains.ScriptOperations.Select(operation => operation.Shape)
            .Concat(OperationTypes.CampaignSafe)
            .DistinctBy(operation => operation.Name, StringComparer.Ordinal)
            .Select(operation => new ScopedOpEntry(operation.Name, operation.Description))
            .ToList();
    }

    private static ScopedPrimitivesEntry ScopedScriptPrimitives(
        ModuleSet set,
        ModuleUse use,
        DomainRegistry domains,
        HashSet<string> viewReadSlices)
    {
        if (set.Root!.Kind == ModuleKind.Assets)
        {
            return new ScopedPrimitivesEntry([], [], []);
        }

        return new ScopedPrimitivesEntry(
            domains.ScriptRoots.Select(root => root.Name).Distinct(StringComparer.Ordinal).ToList(),
            domains.ScriptQueries.Select(query => query.Name)
                .Where(name => use.Meets(ModuleUse.QueryNeeds, name))
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            domains.Slices.Select(slice => slice.Key)
                .Where(key => viewReadSlices.Contains(key) || use.Meets(ModuleUse.SliceNeeds, key))
                .Distinct(StringComparer.Ordinal)
                .ToList());
    }

    private static int Type(Output output, DefinitionType type, DomainRegistry domains)
    {
        List<Field> fields = DefinitionReader.FieldsOf(type, domains);
        if (output.Json)
        {
            output.WriteJson(new
            {
                name = type.Name,
                description = type.Description,
                fields = fields.Select(FieldJson),
                example = System.Text.Json.JsonDocument.Parse(type.Example).RootElement,
            });
            return TalesCli.Ok;
        }

        output.Line($"{type.Name}: {type.Description}");
        output.Line();
        output.Line("Fields:");
        WriteFields(output, fields, "  ");
        output.Line();
        output.Line("Example:");
        output.Line(type.Example.Trim());
        return TalesCli.Ok;
    }

    private static void WriteFields(Output output, IReadOnlyList<Field> fields, string indent)
    {
        foreach (Field field in fields)
        {
            string required = field.Required ? "required" : "optional";
            output.Line($"{indent}{field.Name} ({required}): {field.Kind.Describe()}");
            output.Line($"{indent}    {field.Description}");
            IReadOnlyList<Field>? nested = field.Kind switch
            {
                ObjectKind obj => obj.Fields,
                TextOrObjectKind obj => obj.Fields,
                TextOrListKind { Item: ObjectKind obj } => obj.Fields,
                ListKind { Item: ObjectKind obj } => obj.Fields,
                MapKind { Value: ObjectKind obj } => obj.Fields,
                _ => null,
            };
            if (nested is not null)
            {
                WriteFields(output, nested, indent + "    ");
            }
        }
    }

    private static object FieldJson(Field field)
    {
        IReadOnlyList<Field>? nested = field.Kind switch
        {
            ObjectKind obj => obj.Fields,
            TextOrObjectKind obj => obj.Fields,
            TextOrListKind { Item: ObjectKind obj } => obj.Fields,
            ListKind { Item: ObjectKind obj } => obj.Fields,
            MapKind { Value: ObjectKind obj } => obj.Fields,
            _ => null,
        };
        return new
        {
            name = field.Name,
            required = field.Required,
            kind = field.Kind.Describe(),
            description = field.Description,
            fields = nested?.Select(FieldJson),
        };
    }

    private static int Manifest(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                file = ManifestReader.FileName,
                fields = ManifestReader.Fields.Select(field => new { name = field.Name, description = field.Description }),
                ranges = VersionRange.FormatDescription,
                example = System.Text.Json.JsonDocument.Parse(ManifestExample).RootElement,
            });
            return TalesCli.Ok;
        }

        output.Line($"{ManifestReader.FileName}: the module manifest. Every field is required except {string.Join(", ", ManifestReader.OptionalFields)}.");
        output.Line();
        foreach ((string name, string description) in ManifestReader.Fields)
        {
            output.Line($"  {name,-11} {description}");
        }

        output.Line();
        output.Line($"Version ranges: {VersionRange.FormatDescription}.");
        output.Line("Kinds: a ruleset may require only assets modules; an extension exactly one ruleset;");
        output.Line("an assets module only assets modules; a campaign exactly one ruleset and at least one assets module.");
        output.Line();
        output.Line("Example:");
        output.Line(ManifestExample.Trim());
        return TalesCli.Ok;
    }

    private static int Workspace(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                name = "workspace",
                file = "tales.json",
                fields = new object[]
                {
                    new
                    {
                        name = "modules",
                        required = true,
                        kind = "array of directory paths",
                        description = "Dependency search directories, relative to tales.json or absolute. Existing module commands use this list.",
                    },
                    new
                    {
                        name = "authoring",
                        required = false,
                        kind = "object",
                        description = "Optional authoring source and generated-output locations. Its modules are explicit runtime module directories, not extra dependency search paths.",
                        fields = new object[]
                        {
                            new { name = "modules", required = true, kind = "array of directory paths", description = "Authored module directories. Keep each module's own prompts, generators and source art in its source/ folder; keep cross-module canon and reference art outside the modules." },
                            new { name = "staging", required = true, kind = "directory path", description = "Generated clean module staging root." },
                            new { name = "exports", required = true, kind = "directory path", description = "Generated exported content root." },
                        },
                    },
                    new
                    {
                        name = "tales",
                        required = false,
                        kind = "object",
                        description = "The Tales commit a workspace builds against. `tales workspace pair` writes it and the tales.mjs driver; `node tales.mjs dev|build|tales` fetches Tales at the commit and runs it on the workspace's modules. With TALES_BAKE=1 it also bakes in their native domains (shelved).",
                        fields = new object[]
                        {
                            new { name = "repository", required = true, kind = "git URL or path", description = "The rusty-tales repository to fetch from." },
                            new { name = "commit", required = true, kind = "40-character commit ID", description = "The exact Tales commit the workspace builds against." },
                        },
                    },
                },
                editableDirectories = RustyTales.Kernel.Modules.Workspace.EditableDirectoryNames,
                generatedDirectories = new[] { ".tales/staged", "exports" },
                commands = new object[]
                {
                    new { name = "workspace build", description = "Validate each explicit authored module and replace staging with its runtime files." },
                    new { name = "workspace export", description = "Build first, then pack each staged module independently into exports as an Engine container. With --web <dir> (a folder outside the workspace's staging and exports), also write a browser page there that plays them from any static web server: the release's prebuilt page (or --page <page>, built on the same Engine without --live-debug) with the exported containers, and any required module the page doesn't carry with the same files, in modules/, listed in product-bootstrap.json for the page to install, opening on the workspace's campaign (or --start <campaign>)." },
                    new { name = "workspace install", description = "Build first, then pack each staged module into the Game's module library, where the title screen's Refresh finds it." },
                    new { name = "workspace pair", description = "Record the Tales commit the workspace builds against (this tales's own, or --commit) and write the tales.mjs driver." },
                },
                example = System.Text.Json.JsonDocument.Parse(WorkspaceExample).RootElement,
            });
            return TalesCli.Ok;
        }

        output.Line("tales.json workspace: dependency paths plus an optional authoring layout.");
        output.Line();
        output.Line("Fields:");
        output.Line("  modules (required): array of dependency search directories, relative to tales.json or absolute.");
        output.Line("  authoring (optional): object describing authored runtime module sources and generated outputs.");
        output.Line("    modules (required): explicit module source directories; canon, prompts and art stay outside them.");
        output.Line("    staging (required): generated clean staging directory, commonly .tales/staged.");
        output.Line("    exports (required): generated exported container directory, commonly exports.");
        output.Line("  tales (optional): { \"repository\", \"commit\" }, the Tales commit a workspace builds against.");
        output.Line("    `tales workspace pair [<path>]` records this tales's own commit and writes tales.mjs; `node tales.mjs dev` then");
        output.Line("    fetches Tales at that commit into .tales/rusty-tales and runs the Game on the workspace's modules.");
        output.Line("Run `tales workspace build` to validate and stage only authoring.modules; run `tales workspace export` to pack each staged module independently, or `tales workspace install` to pack them into the Game's module library; `tales workspace pack --out <page>/workspace` packs the changed ones for a browser playtest page.");
        output.Line("Build reports included runtime files and unresolved dependencies as JSON. A generated root must stay outside module sources and editable roots before it can be cleaned.");
        output.Line();
        output.Line("Editable roots created by `tales workspace new`: canon, art/references, art/accepted, art/rejected, prompts, scripts.");
        output.Line("These roots are discoverable conventions; only runtime module directories and their required licence/provenance files are distributed.");
        output.Line();
        output.Line("Example:");
        output.Line(WorkspaceExample.Trim());
        return TalesCli.Ok;
    }

    private static int Native(Output output, DomainRegistry domains)
    {
        List<ITalesDomain> baked = domains.Domains.Skip(TalesDomains.BuiltIn.Count).ToList();
        string[] text =
        [
            "SHELVED: write new modules in data and TypeScript (`tales schema scripts`). A build bakes native domains only",
            "when asked to (see Baking below), and what is baked already keeps working.",
            "",
            "A module may carry its own C# domain in its native/ folder: rules too heavy or too structural for data",
            "and scripts (procedural generation, tactical or world simulation). Tales bakes it in at build time; nothing",
            "loads code at run time. Declare it in module.json:",
            "",
            "  \"native\": { \"domain\": \"Volley.Native.VolleyDomain\", \"game\": \"Volley.Native.Game.VolleyRenderers\", \"sdk\": \"^0.1.0\" }",
            "",
            "  domain (required): the class in native/ implementing RustyTales.Sdk.ITalesDomain, with a public no-argument",
            "    constructor. Its Register(DomainRegistration) adds definition types and checks, save sections, commands and",
            "    gates, facts, projection slices, sights (what look and inspect show), clock steps, script surface, generator",
            "    steps, renderer kinds and a spatial world, the same contracts the built-in domains fill (`tales schema domains`",
            "    lists them).",
            "  game (optional): a static class in native/game/ with `public static void Register(RendererRegistry renderers)`,",
            "    adding the Engine renderer for each renderer kind the domain declares. Only the Game compiles native/game/;",
            "    it may use Rusty.Engine and RustyTales.Presentation.Scene. The Game won't start if a declared kind has no renderer.",
            "  sdk (optional): the RustyTales.Sdk versions the domain is written for; recorded, not yet checked.",
            "",
            "native/ (outside native/game/) compiles against RustyTales.Sdk and the Kernel only, into RustyTales.Baked, which",
            "both `tales` and the Game register. Its sources are part of the module, in its bundle and its identity, so a save",
            "notes a changed domain as a changed module; the domain's own save section carries its version.",
            "A determinism lint (RS0030, BannedApiAnalyzers) refuses System.Random, the wall clock (DateTime.Now, Stopwatch),",
            "threads and tasks, and System.IO file access in baked code: use the context's dice, the generator layer's Random,",
            "the Kernel clock, and definitions and save sections.",
            "",
            "Baking is off by default. To turn it on, name the authoring workspaces to bake, separated like PATH, in",
            "TalesWorkspaces (MSBuild), or set TALES_BAKE=1 to bake the ones TALES_WORKSPACES names. TALES_WORKSPACES on its",
            "own only serves their modules in the Game. Each authored module (tales.json authoring.modules) that declares native is baked:",
            "  dotnet build src/RustyTales.Cli -p:TalesWorkspaces=<workspace>      a baked tales",
            "  TALES_BAKE=1 TALES_WORKSPACES=<workspace> rusty dev                  a baked Game; it rebuilds on native/ edits",
            "A consumer repository records the Tales commit it builds against with `tales workspace pair <workspace>` and",
            "builds from its own side with `node tales.mjs dev | build | tales ...` (`tales schema workspace`), baking with TALES_BAKE=1.",
            "A module whose domain this build lacks doesn't load: module validation names it (native.not-baked) and says how to bake it.",
        ];
        if (output.Json)
        {
            output.WriteJson(new
            {
                name = "native",
                manifest = new
                {
                    field = "native",
                    fields = new object[]
                    {
                        new { name = "domain", required = true, kind = "C# type name", description = "The class in native/ implementing ITalesDomain." },
                        new { name = "game", required = false, kind = "C# type name", description = "The static class in native/game/ whose Register(RendererRegistry) adds the Engine renderers for the domain's renderer kinds." },
                        new { name = "sdk", required = false, kind = "version range", description = "The RustyTales.Sdk versions the domain is written for; recorded, not yet checked." },
                    },
                    example = System.Text.Json.JsonDocument.Parse(NativeExample).RootElement,
                },
                baked = baked.Select(domain => new { id = domain.Id, type = domain.GetType().FullName, description = domain.Description }),
                simulations = new { syntax = ScriptSimulation.FormatDescription, example = SimulationExample },
                text,
            });
            return TalesCli.Ok;
        }

        foreach (string line in text)
        {
            output.Line(line);
        }

        output.Line();
        output.Line(baked.Count == 0 ? "This build bakes in no native domains." : "This build bakes in:");
        foreach (ITalesDomain domain in baked)
        {
            output.Line($"  {domain.Id,-19} {domain.GetType().FullName}: {domain.Description}");
        }

        return TalesCli.Ok;
    }

    private static int Scripts(Output output, DomainRegistry domains)
    {
        string[] text =
        [
            "A module may carry TypeScript for game mechanics, event-driven logic, reusable ruleset APIs, and custom commands: a stock Tales loads it, with no native build.",
            "Declare the files, saved state, and optional cross-module exports in module.json:",
            "",
            "  \"scripts\": {",
            "    \"files\": [\"scripts/drill.ts\"],",
            "    \"state\": {",
            "      \"smoke\": false,",
            "      \"volleys\": 0,",
            "      \"history\": { \"type\": { \"list\": { \"record\": { \"shot\": \"number\", \"note\": \"string?\" } } }, \"default\": [] }",
            "    },",
            "    \"exports\": {",
            "      \"queries\": { \"status\": { \"params\": {}, \"returns\": { \"record\": { \"smoke\": \"boolean\", \"volleys\": \"number\" } } } },",
            "      \"actions\": { \"clear_smoke\": { \"params\": {} } },",
            "      \"events\": { \"smoke_cleared\": { \"payload\": { \"record\": { \"volleys\": \"number\" } } } }",
            "    }",
            "  }",
            "",
            "  files (required): TypeScript under scripts/, run in this order. Each file is a plain script: no import or export.",
            "  state (optional): scalar defaults (number, boolean, string) OR structured fields { \"type\": <schema>, \"default\": <value>, \"private\"?: boolean }.",
            "                    Set \"private\": true to exclude a state field from the live \"scripts\" projection slice and `tales live observe` while keeping saves, loads, replay, own scripts and `project()` views unchanged (panels with \"source\": \"scripts\" cannot bind private fields).",
            $"                    Schema syntax: {ScriptSchema.FormatDescription}.",
            "                    Save evolution: if an older save has a state field that no longer matches its declared schema, Tales resets that field to its declared default with a warning instead of refusing the save.",
            "  schemas (optional, at module.json's top level): named local types, also available in data-only modules. Reference one with { \"ref\": \"Name\" }.",
            "                    A tagged schema declares a tag and field maps by tag value; the tag is supplied by the variant name.",
            "                    Example: \"schemas\": { \"Notice\": { \"tagged\": { \"tag\": \"kind\", \"variants\": { \"sale\": { \"price\": \"number\" }, \"closure\": { \"reason\": \"string\" } } } } }.",
            "                    Nullable record fields may be omitted and normalize to null. Schemas have no defaults and attach nothing by themselves;",
            "                    a state field has its own explicit default. TypeScript can name a shape as ModuleSchemas[\"Name\"].",
            "  exports (optional): typed cross-module contract shipped inside module.json (including inside .ts-stripped packed .rpak modules):",
            "                    queries ({ params?, returns, description? }), actions ({ params?, description? }), events ({ payload?, description? }).",
            "                    Inspect any loose or packed module's exports with `tales module inspect <path> exports [--json]`.",
            "  behaviors (optional): reusable behaviors campaigns attach to owners in data, declared in module.json so .ts-stripped packed modules still describe them:",
            $"                    {{ \"<name>\": {ScriptBehavior.FormatDescription} }}.",
            "                    config fields are required unless nullable (\"number?\"), and a nullable one left out is null. Inspect with `tales module inspect <path> behaviors [--json]`.",
            "  character_data (optional): typed data this module may attach to any character, saved with it and gone when it is removed:",
            "                    { \"<name>\": { \"type\": <schema>, \"default\": <value> } }, for example \"character_data\": { \"person\": { \"type\": { \"record\": { \"household\": \"string\", \"errands\": \"number\" } }, \"default\": { \"household\": \"\", \"errands\": 0 } } }.",
            "                    A character has none until set_character_data or create_character attaches it; reading or listing never does. Each module sees only its own.",
            "",
            "Characters: a script names a character by its permanent ID, never by name or party position. character(id) is a handle whose fields are",
            "                  looked up when read, so keep IDs, not handles, in state. Changes go through operations and show once the handler has finished.",
            "                  The calls, the handle's fields and its parts (vitals, stats, belongings, ...) are listed under Characters below.",
            "",
            "Behaviors: declare once, attach many times with per-placement config (see the behavior example below):",
            "  module.json:    \"behaviors\": { \"timed_explosive\": { \"config\": { \"fuse_ms\": \"number\", \"radius\": \"number\", \"cue\": \"string?\" },",
            "                                                       \"state\": { \"armed\": false } } }",
            "  campaign data:  area.objects[i].behaviors = [{ \"id\": \"pkg:timed_explosive\", \"config\": { \"fuse_ms\": 3000, \"radius\": 2 } }]",
            "                  (also spawn_object's \"behaviors\" and generator-emitted objects). `tales module validate` checks every config against the",
            "                  declaration and names the file and JSON path, down to $.objects[i].behaviors[j].config.<field>.",
            "  behavior(name, { verb?: { decide, run }, timers?: { <timer>: (self, payload?) => void } })",
            "                  implements a declared behavior. A verb aimed at an object (use, open, push, light ...) reaches the behaviors",
            "                  attached to that very object first, in attachment order, never through module-wide hooks, so unrelated",
            "                  behavior modules never collide: read-only decide(query, self) returns \"pass\", \"take\" or { kind: \"refuse\", reason },",
            "                  and run(query, self) runs on \"take\" (returning a text refuses). query is the area.object_verb query.",
            "  self:           { behavior, owner: { kind, key, area, object, object_kind, name, x, y, here }, config, state,",
            "                    set(field, value), after(ms, timer, { payload?, tag? }?), cancel_timer(tag) }. State and timers belong to this",
            "                  one attachment, keyed by (owner, behavior): two areas can each have barrel_1, and two barrels can each hold a \"fuse\" tag.",
            "                  Tales keeps them in saves, moves them when a carried object changes area, and drops them (cancelling pending",
            "                  timers) when the object is destroyed, so a destroyed barrel's fuse never fires.",
            "",
            "Simulations: a world away from the player, in groups that each keep a record and say when they next matter (see the example below):",
            "  module.json:    \"simulations\": { \"floors\": { \"state\": \"Floor\", \"message\": \"FloorMessage\" } }, naming records and tagged schemas in \"schemas\", or giving them inline.",
            "                  message is optional: without it the groups take none. Inspect with `tales module inspect <path> simulations [--json]`.",
            "  start_group, stop_group, send, claim, transfer_claim and hand_over are operations. Times are calendar milliseconds, as read(\"campaign.game_ms\") gives.",
            "  simulation(name, { wake(group) { ...; return { state, next } } })",
            "                  Tales calls wake at next, or sooner when a message is due, in order with everything else, however the time is passed.",
            "                  next must be later than now; left out, the group sleeps until a message comes. Each wake is its own call with its own statement budget.",
            "  group:          { id, now, due, planned, state, messages: [{ at, sent, message }], replies: [{ request, ok, reason }],",
            "                    news: [{ kind, at, area, characters, parties }],",
            "                    roll(sides), draw(purpose, min, max), request(name, op or { action, args }) }.",
            "                    planned is the time this wake replaces, if a message came first. roll is the group's own sequence; draw gives the same",
            "                    number for the same purpose (a journey and its leg, say) however often it is asked for.",
            "  One moment:     conditions, then script timers, then every group due, by simulation and ID: one pass. What they send each other for the same moment",
            "                  arrives together in the next pass. When several groups want one thing, send what each wants to the group that owns it, and settle",
            "                  them there by a rule of the game's, never by the order they came in. A moment that takes more than 100 passes is a failed wake.",
            "  Requests:       op() and action() don't run in a wake. group.request asks for one once the wake is kept, and its reply wakes the group in the",
            "                  next pass: { request, ok, reason }. Count a change only once its reply says it happened. send(...) needs no reply.",
            "                  An action answers for itself, not for the operations it queues. Nothing a request does can pass time (advance_time, a rest, a journey",
            "                  with days): that is refused, since the reply is due at this moment. Return a later next instead.",
            "  Reading:        group_state(simulation, group) is the state as of its last wake, group_value(simulation, group, field) converts one field of it,",
            "                  and group_status(simulation, group) gives { now, settled, next, running }, to work out what has changed since.",
            "  People:         claim gives a group the right to say where a character goes, or a party that travels together, while the player is elsewhere;",
            "                  transfer_claim passes them to another group, and hand_over ends it. One group at a time directs someone. No schedule, route",
            "                  or other script moves them then, nor whom they follow. Their wounds, belongings and party stay theirs, and time passes for them; with",
            "                  timers: \"hold\" their conditions wait, with those on what they wear and carry, and go on with what was left.",
            "                  cargo moves items with them. Each of the three does all it is asked, or nothing. In a request, simulation and group can be left out.",
            "                  group_people(simulation, group) lists whom a group directs, and character(id).director and party(id).director say who does.",
            "  Coming and going: whoever a group directs is never in the area being played. As the player enters an area, each group tied to it",
            "                  (start_group's areas) or with people there wakes with player_arrived in group.news, before anything there is seen or",
            "                  runs. Whom it hands over there is there; whom it still directs is taken off the map. player_left names those left behind.",
            "                  A group set aside can't answer: its people stay away, and the game says why (people_absent).",
            "  News:           group.news also tells a group at that moment when someone it directs died, is down, recovered, or was removed, or was given to it or taken",
            "                  by someone else. A group still to wake at that moment hears it in that wake.",
            "                  A wake that asks for hand_over, or passes someone on with transfer_claim, is put off until the others due then have woken, and",
            "                  run again with the same dice and their news. So a loss is heard before a delivery is settled, whatever the IDs. Two",
            "                  wakes that both give people up go by ID, so don't ask for a killing in one. Ask for either operation in a group.request of its own:",
            "                  inside an action it is refused. To settle something else last, send yourself a message due now.",
            "  Tales' own:     actors:roaming has a group for each party with a route, by its ID, which scripts can read and message but not start or",
            "                  stop: send({ simulation: \"actors:roaming\", group: \"tale.patrol\", message: { next_stop: 2, wait: null } }) sends the patrol to route stop 2 on",
            "                  the turn it would have left anyway. A message gives it no extra turn.",
            "  A failed wake:  a throw, the budget, a wrong shape or a next that isn't later keeps nothing and stops time for everything. The game can be looked at and",
            "                  saved. `simulation retry` runs the same wake again (after a fix, as if it had never failed); `simulation set_aside` goes on without",
            "                  the group, whose messages wait; `simulation bring_back <module:name> <group>` wakes it late, with due the time it missed.",
            "  Try it alone:   `tales sim world <campaign> --days 30 --trace`, and `--check-splits` to prove that how time is split changes nothing.",
            "",
            "A script registers handlers at its top level, and does everything else inside them:",
            "  hook(name, (query, state) => answer)          answers a hook point a domain declares, before any C# hook and the domain's",
            "                                                own rule; returning undefined passes the question on (dependent-first along",
            "                                                `requires`, then C#) and discards queued effects. Unrelated modules answering",
            "                                                the same global hook are a load-time error. For chained mutating hooks that",
            "                                                need `roll()`, pass `{ when, run }`: `when` runs read-only and `run` executes",
            "                                                only when `when` returns true.",
            "  extendCommand(verb, { owner?, decide, run })  wraps a matched built-in domain verb in two phases (dependent-first along",
            "                                                `requires`); ordinary gameplay commands are extensible by default (protected",
            "                                                modal/meta commands opt out). Shared verbs owned by multiple domains (such as",
            "                                                \"identify\", \"pass\", or \"act\") require an explicit `owner` selector so modules",
            "                                                never silently intercept another owner. Read-only `decide(words, state, owner)`",
            "                                                returns \"pass\" (leaving verb, RNG, and turn cost untouched),",
            "                                                { kind: \"refuse\", reason }, or \"take\"; effectful `run(words, state, owner)` runs only on \"take\".",
            "  addCommandForm(verb, { syntax, description,   adds an alternate syntax form to an extensible built-in verb when no built-in",
            "                 gate?, decide, run })          form matches (after the active CommandGate allows the verb; omit `gate` for",
            "                                                outside gates, or pass a gate ID / \"any\"). Dispatch order: (1) built-in domain",
            "                                                commands (including tactical and declared campaign `act <id>`) wrapped by matching",
            "                                                `extendCommand` handlers; (2) matching `addCommandForm` handlers (dependent-first,",
            "                                                registration order within a module); (3) standalone module `command(...)` (outside",
            "                                                gates); (4) runner built-in fallback / usage refusal when every added form passes.",
            "                                                Surfaced in `help` and `tales schema`.",
            "  on(name, (event, state) => { ... })           handles a domain event point (after C# handlers) or a directly required module's",
            "                                                declared exported event (\"<module>:<event>\");",
            "                                                every subscribed module's handler runs, in load order.",
            "  timer(name, (state, payload?) => { ... })     handles a timer set with after(); `state` is always arg 0, optional structured payload is arg 1.",
            "  command(verb, (words, state) => ..., opts?)   registers a custom CLI/console/panel command verb; `words` holds the full",
            "                                                tokenised line (verb first), returning a string refuses it; `{ hidden: true }` hides internal/test verbs, and `{ costs_time: false }` marks a zero-turn, zero-dice UI/inspection command (refuses roll/op/after/action).",
            "  exportQuery(name, (args, state) => result)    implements a pure, synchronous, read-only query declared in scripts.exports.queries.",
            "  exportAction(name, (args, state) => msg?)     implements a queued cross-module action declared in scripts.exports.actions; returning a string refuses it.",
            "  project(name, { reads }?, (state, reads) => v) registers a pure, read-only projected view bound by panels via \"source\": \"view:<name>\" and inspected headlessly via `view <name>` (or `view view:<name>` when an area object shares the noun).",
            "                                                Declared `reads` may name registered domain slices only (never Game-only SessionProjection fields or \"panels\"/\"views\").",
            "                                                Views are cached by their input snapshot: own state, declared reads, and the own state of each module whose exported query() they call, so ruleset-only state changes reflect immediately. A view (or a query it calls) that uses read(), slice() or a domain/world query is evaluated fresh every time. Repeated opens spend zero game time and zero dice.",
            "",
            "Inside a handler:",
            "  state.<field> reads this module's deep-frozen state; set(field, value), after(ms, timer, { payload?, tag? }?), cancel_timer(tag), say(text),",
            "  op({ op: name, ... }), and action(\"module:name\", args?) queue effects applied in order when the handler returns (and not at all if it throws);",
            "  Timers fire in global chronological order across all modules (tie-broken by module load order, then in-module order; behavior timers due at the same time run after module timers, by owner key such as board_object:<area>@<object>, then behavior, then the order they were set — not the order the owners were lit), re-checking liveness before each callback so same-tick cancellation/replacement suppresses stale timers; timers scheduled while firing run at their own due time, including within the same advance.",
            "  emitEvent(name, payload?) dispatches a declared typed event after the handler's state and effects commit.",
            "  query(\"module:name\", args?) calls a directly required module's exported query synchronously and read-only (safe inside hooks and queries).",
            "  def(type, \"module:id\") and defs(type) read frozen effective (post-extends, post-patch) definitions — including typed \"type\": \"data\" tables and optional \"meta\" bags — from this module and its direct requires.",
            "  roll(sides) rolls the game's seeded dice; read(\"root.member\") reads a value a domain exposes; slice(key) reads a frozen projection",
            "  slice snapshot (typed in tales.d.ts as `<Key>Slice`); and domains' functions and queries are globals.",
            "",
            "Visibility rule: both tales.d.ts (Ids, Definitions, DataDefinitions, exported queries/actions/events) and runtime def()/defs()/query()/action()/on()",
            "enforce direct `requires` plus self (never transitive dependencies), matching definition references in RuleSetBuilder.",
            "Custom module data: author typed tables or config values with `\"type\": \"data\"` (`tales schema data`), or attach opaque `\"meta\"` objects to any standard definition.",
            "",
            "Scripts are deterministic and keep nothing between calls: every call runs in a fresh engine, with JSON, Map, Set, Object.entries/values/fromEntries,",
            "Array.flatMap/splice, and no Date, Temporal, Intl, Math.random, timers or I/O, at most 100000 statements and 64 nested calls. Time comes from after(), on the",
            "kernel clock (a real-time area's game time), and randomness from roll(). What a script remembers is its state,",
            "saved in the save's scripts section with its pending timers, so a save taken at any step reloads to the same play.",
            "Numbers are decimals in the game and doubles in a script; a script's number (in set(), a hook answer, exports or an op's fields) comes back rounded to 6 places, and one too large is a failure.",
            "Structured values are bounded to 32 levels deep and 65536 values.",
            "A query or event field may be a record (a named interface, listed under Records) or a list of records, frozen like",
            "every field. The domain hands over the list it would weigh itself, uncapped; walking a long one spends the",
            "statement budget. A hook's answer is one value: a script picking a record answers with its ID field.",
            "A failing call (a throw, the budget, a wrong type) reports script_failed; a hook point then asks its next answer.",
            "Every effect is a fact: script_state, script_timer_set, script_timer, script_said, script_operation and script_action followed by",
            "their own facts.",
            "A script acts on the game through operations and exported actions, like a native domain through its DomainContext: run_operations runs",
            "an operations definition on a creature (damage, a timed condition), run_event runs an event chain (queued while",
            "the game waits for the player), start_action starts a timed action as act would. An ID the directly visible modules don't",
            "have is a type error at validate; one the game refuses when it applies (an actor busy or down, or an exported action returning a refusal string) reports",
            "script_refused, and the rest of what the handler already committed stands.",
            "",
            "Checking and compiling happen at the tool boundary, never in the Game: `tales module validate`, `module pack` and",
            $"`workspace build` write scripts/out/tales.d.ts (generated from the registered domains and directly visible modules, including .ts-stripped packed .rpak rulesets) and",
            $"run TypeScript {ScriptDeclarations.TypeScriptVersion}'s native compiler (a Tales release carries it; a source build runs {ScriptDeclarations.TypeScriptPackage} through npx),",
            "writing scripts/out/<file>.js beside the sources",
            "(git-ignore scripts/out/). Type errors, unknown IDs and uses of Date or Math.random are errors (script.ts<code>).",
            "The Game and `tales play` load only the compiled JavaScript; a packed module carries it, so playing needs no Node.",
            "A loose module under `rusty dev` uses what validate last compiled: run it again after editing a script.",
        ];
        if (output.Json)
        {
            output.WriteJson(new
            {
                name = "scripts",
                manifest = new
                {
                    field = "scripts",
                    schemaSyntax = ScriptSchema.FormatDescription,
                    example = System.Text.Json.JsonDocument.Parse(ScriptsExample).RootElement,
                },
                typescript = ScriptDeclarations.TypeScriptPackage,
                hooks = domains.HookPoints.Select(point => new { name = point.Name, description = point.Description, query = point.Query.Select(ScriptFieldJson), answer = ScriptDeclarations.AnswerType(point), readOnly = point.ReadOnly, csharpHooks = domains.Hooks.Where(hook => hook.Point == point).Reverse().Select(hook => hook.Id) }),
                events = domains.EventPoints.Select(point => new { name = point.Name, description = point.Description, fields = point.Fields.Select(ScriptFieldJson), csharpHandlers = domains.EventHandlers.Where(handler => handler.Point == point).Select(handler => handler.Id) }),
                records = ScriptDeclarations.Records(domains).Select(record => new { name = record.Name, description = record.Description, fields = record.Fields.Select(ScriptFieldJson) }),
                characters = domains.Characters is not ICharacterDirectory characters ? null : new
                {
                    calls = ScriptDeclarations.CharacterCalls.Select(call => new { signature = CallSignature(call.Signature, characters), description = call.Description, example = call.Example }),
                    methods = ScriptDeclarations.CharacterMethods.Select(method => new { signature = method.Signature, description = method.Description, example = method.Example }),
                    fields = characters.Fields.Select(field => ScriptFieldJson(field.Shape)),
                    capabilities = domains.CharacterViews.Select(view => new { name = view.Id, type = view.TypeName, description = view.Description, fields = view.Fields.Select(field => ScriptFieldJson(field.Shape)) }),
                },
                operations = domains.ScriptOperations.Select(operation => new { name = operation.Shape.Name, description = operation.Shape.Description, example = operation.Shape.Example }),
                roots = domains.ScriptRoots.Select(root => new { name = root.Name, description = root.Description, members = root.Members }),
                functions = domains.ScriptFunctions.Select(function => new { name = function.Name, description = function.Description, parameters = function.Parameters.Select(ScriptValues.TypeName), returns = ScriptValues.TypeName(function.Returns) }),
                queries = domains.ScriptQueries.Select(query => new
                {
                    name = query.Name,
                    description = query.Description,
                    parameters = query.Parameters.Select((p, idx) => new
                    {
                        name = p.Name,
                        type = query.AnyScalarParameters is not null && query.AnyScalarParameters.Contains(idx)
                            ? "string | number | boolean"
                            : ScriptValues.TypeName(p.Type),
                    }),
                    returns = ScriptFieldJson(query.Returns),
                }),
                namespaceQueries = domains.ScriptNamespaceQueries.Select(query => new
                {
                    name = query.QualifiedName,
                    description = query.Description,
                    parameters = query.Parameters.Select((p, index) => new { name = p.Name, type = p.Type.ToTypeScript(optionalNullableFields: true), optional = index >= query.Parameters.Count - query.OptionalCount }),
                    returns = ScriptFieldJson(query.Returns),
                    example = query.Example,
                }),
                slices = domains.Slices.Select(slice => new { key = slice.Key, typeName = string.IsNullOrWhiteSpace(slice.ScriptType) ? null : ScriptDeclarations.SliceTypeName(slice.Key), type = slice.ScriptType ?? "unknown" }),
                extensibleCommands = domains.ExtensibleVerbs.Order(StringComparer.Ordinal).ToArray(),
                behaviors = new
                {
                    syntax = ScriptBehavior.FormatDescription,
                    attachment = Sdk.Scripts.BehaviorAttachments.FormatDescription,
                    owners = domains.BehaviorOwners.Select(owner => new { kind = owner.Kind, description = owner.Description }),
                    example = BehaviorExample,
                },
                text,
            });
            return TalesCli.Ok;
        }

        foreach (string line in text)
        {
            output.Line(line);
        }

        output.Line();
        output.Line("Example (scripts/drill.ts):");
        foreach (string line in ScriptExample.Split('\n'))
        {
            output.Line("  " + line);
        }

        output.Line();
        output.Line("Behavior example (module.json declares timed_explosive as above; scripts/explosives.ts):");
        foreach (string line in BehaviorExample.Split('\n'))
        {
            output.Line("  " + line);
        }

        output.Line();
        output.Line("Simulation example (three travellers may want one bridge at noon; its group hears them all, then settles once):");
        foreach (string line in SimulationExample.Split('\n'))
        {
            output.Line("  " + line);
        }

        output.Line();
        output.Line(domains.BehaviorOwners.Count == 0 ? "Behavior owners: none registered." : "Behavior owners:");
        foreach (BehaviorOwner owner in domains.BehaviorOwners)
        {
            output.Line($"  {owner.Kind}: {owner.Description}");
        }

        output.Line();
        output.Line(domains.HookPoints.Count == 0 ? "Hooks: none registered." : "Hooks (a script answers first, then the C# hooks listed, in that order):");
        foreach (HookPoint point in domains.HookPoints)
        {
            List<string> csharp = domains.Hooks.Where(hook => hook.Point == point).Reverse().Select(hook => hook.Id).ToList();
            output.Line($"  {point.Name}({string.Join(", ", point.Query.Select(ScriptFieldText))}) => {ScriptDeclarations.AnswerType(point)}{(point.ReadOnly ? " (query)" : "")}: {point.Description}{(csharp.Count == 0 ? "" : $" C# hooks: {string.Join(", ", csharp)}.")}");
        }

        output.Line(domains.EventPoints.Count == 0 ? "Events: none registered." : "Events (C# handlers listed run first, then scripts):");
        foreach (EventPoint point in domains.EventPoints)
        {
            List<string> csharp = domains.EventHandlers.Where(handler => handler.Point == point).Select(handler => handler.Id).ToList();
            output.Line($"  {point.Name} {{ {string.Join(", ", point.Fields.Select(ScriptFieldText))} }}: {point.Description}{(csharp.Count == 0 ? "" : $" C# handlers: {string.Join(", ", csharp)}.")}");
        }

        IReadOnlyList<ScriptRecord> records = ScriptDeclarations.Records(domains);
        if (records.Count > 0)
        {
            output.Line("Records (fields above that are records, or lists of them):");
            foreach (ScriptRecord record in records)
            {
                output.Line($"  {record.Name} {{ {string.Join(", ", record.Fields.Select(ScriptFieldText))} }}: {record.Description}");
            }
        }

        output.Line(domains.ScriptOperations.Count == 0 ? "Operations: none registered." : "Operations:");
        foreach (ScriptOperation operation in domains.ScriptOperations)
        {
            output.Line($"  {operation.Shape.Example}: {operation.Shape.Description}");
        }

        output.Line(domains.ScriptRoots.Count == 0 ? "Roots: none registered." : "Roots:");
        foreach (ScriptRoot root in domains.ScriptRoots)
        {
            output.Line($"  {string.Join(", ", root.Members.Select(member => root.Name + "." + member))}: {root.Description}");
        }

        foreach (ScriptFunction function in domains.ScriptFunctions)
        {
            output.Line($"  function {function.Name}({string.Join(", ", function.Parameters.Select(ScriptValues.TypeName))}) => {ScriptValues.TypeName(function.Returns)}: {function.Description}");
        }

        if (domains.Characters is ICharacterDirectory directory)
        {
            output.Line("Characters:");
            foreach ((string signature, string description, string example) in ScriptDeclarations.CharacterCalls)
            {
                output.Line($"  {CallSignature(signature, directory)}: {description}");
                output.Line($"    example: {example}");
            }

            output.Line($"  every handle: id: string, {string.Join(", ", directory.Fields.Select(field => ScriptFieldText(field.Shape)))}");
            foreach ((string signature, string description, string example) in ScriptDeclarations.CharacterMethods)
            {
                output.Line($"  .{signature}: {description}");
                output.Line($"    example: {example}");
            }

            foreach (CharacterView view in domains.CharacterViews)
            {
                output.Line($"  .{view.Id} ({view.TypeName}): {view.Description} {{ {string.Join(", ", view.Fields.Select(field => ScriptFieldText(field.Shape)))} }}");
            }
        }

        if (domains.ScriptQueries.Count > 0)
        {
            output.Line("Queries:");
            foreach (ScriptQuery query in domains.ScriptQueries)
            {
                string parameters = string.Join(", ", query.Parameters.Select((p, idx) =>
                {
                    string typeName = query.AnyScalarParameters is not null && query.AnyScalarParameters.Contains(idx)
                        ? "string | number | boolean"
                        : ScriptValues.TypeName(p.Type);
                    return $"{p.Name}: {typeName}";
                }));
                output.Line($"  {query.Name}({parameters}) => {ScriptTypeText(query.Returns)}: {query.Description}");
            }
        }

        foreach (IGrouping<string, ScriptNamespaceQuery> group in domains.ScriptNamespaceQueries.GroupBy(query => query.Namespace))
        {
            output.Line($"{(group.Key.Length == 0 ? "Object-argument" : $"{group.Key}.*")} queries (read-only; safe in read-only hooks and decide phases):");
            foreach (ScriptNamespaceQuery query in group)
            {
                int required = query.Parameters.Count - query.OptionalCount;
                string parameters = string.Join(", ", query.Parameters.Select((p, index) => $"{p.Name}{(index >= required ? "?" : "")}: {p.Type.ToTypeScript(optionalNullableFields: true)}"));
                output.Line($"  {query.QualifiedName}({parameters}) => {ScriptTypeText(query.Returns)}: {query.Description}");
                output.Line($"    example: {query.Example}");
            }
        }

        if (domains.Slices.Count > 0)
        {
            output.Line("Projection slices (read via slice(key)):");
            foreach (ProjectionSlice slice in domains.Slices)
            {
                if (!string.IsNullOrWhiteSpace(slice.ScriptType))
                {
                    output.Line($"  slice(\"{slice.Key}\") => {ScriptDeclarations.SliceTypeName(slice.Key)}: {slice.ScriptType}");
                }
                else
                {
                    output.Line($"  slice(\"{slice.Key}\") => unknown");
                }
            }
        }

        return TalesCli.Ok;
    }

    private static object ScriptFieldJson(ScriptField field) => new
    {
        name = field.Name,
        type = field.Schema is ScriptSchemaType schema
            ? schema.ToTypeScript()
            : field.CharacterHandle
                ? "CharacterHandle"
                : field.Map ? "map" : field.Record?.Name ?? ScriptValues.TypeName(field.Type),
        of = field.Of,
        record = field.Record is not null,
        list = field.List,
        map = field.Map,
        nullable = field.Nullable,
        description = field.Description,
    };

    private static string CallSignature(string signature, ICharacterDirectory characters) =>
        signature.Replace("DEFINITION", $"Ids[\"{characters.DefinitionType}\"]", StringComparison.Ordinal);

    private static string ScriptTypeText(ScriptField field)
    {
        if (field.Schema is ScriptSchemaType schema)
        {
            return schema.ToTypeScript();
        }

        if (field.CharacterHandle)
        {
            return $"CharacterHandle{(field.List ? "[]" : "")}{(field.Nullable ? " | null" : "")}";
        }

        string type = field.Record is ScriptRecord record ? record.Name : field.Of is string of ? $"Ids[\"{of}\"]" : ScriptValues.TypeName(field.Type);
        type = field.Map ? $"Record<string, {type}>" : type;
        return $"{type}{(field.List ? "[]" : "")}{(field.Nullable ? " | null" : "")}";
    }

    private static string ScriptFieldText(ScriptField field) => $"{field.Name}: {ScriptTypeText(field)}";

    private const string ScriptsExample = """
        {
          "schemas": {
            "Background": { "record": { "home": "string", "note": "string?" } },
            "Notice": { "tagged": { "tag": "kind", "variants": {
              "sale": { "item": "string", "price": "number" },
              "closure": { "reason": "string" }
            } } }
          },
          "scripts": {
            "files": ["scripts/drill.ts"],
            "state": {
              "smoke": false,
              "volleys": 0,
              "history": { "type": { "list": { "record": { "shot": "number", "note": "string?" } } }, "default": [] },
              "notice": { "type": { "ref": "Notice" }, "default": { "kind": "closure", "reason": "restocking" } }
            },
            "exports": {
              "queries": { "status": { "params": {}, "returns": { "record": { "smoke": "boolean", "volleys": "number" } } } },
              "actions": { "clear_smoke": { "params": {} } },
              "events": { "smoke_cleared": { "payload": { "record": { "volleys": "number" } } } }
            }
          }
        }
        """;

    private const string ScriptExample = """
        hook("volley.misfires", {
            when: () => true,
            run: (shot, state) => state.smoke || roll(100) <= shot.chance * 100,
        });

        on("volley.fired", (shot, state) => {
            set("volleys", state.volleys + 1);
            if (!shot.misfired) {
                set("smoke", true);
                after(1500, "clear_smoke");
            }
        });

        timer("clear_smoke", () => {
            set("smoke", false);
            say("The smoke clears.");
        });
        """;

    private const string BehaviorExample = """
        behavior("timed_explosive", {
            verb: {
                decide: (q, self) => q.verb !== "light" ? "pass" : self.state.armed ? { kind: "refuse", reason: `${self.owner.name} is already lit.` } : "take",
                run: (q, self) => {
                    self.set("armed", true);
                    self.after(self.config.fuse_ms, "fuse", { tag: "fuse" });
                    say(self.config.cue ?? `${self.owner.name} starts to hiss.`);
                },
            },
            timers: {
                fuse: (self) => {
                    say(`${self.owner.name} explodes (radius ${self.config.radius})!`);
                    op({ op: "destroy_object", id: self.owner.object, area: self.owner.area });
                },
            },
        });
        """;

    private const string SimulationExample = """
        // module.json: "schemas": {
        //   "Bridge": { "record": { "open": "boolean", "crossed": { "list": "string" } } },
        //   "BridgeMessage": { "tagged": { "tag": "kind", "variants": {
        //     "cross": { "who": "string", "toll": "number" }, "sabotage": { "strength": "number" } } } } },
        // "scripts": { "simulations": { "bridges": { "state": "Bridge", "message": "BridgeMessage" } } }
        simulation("bridges", {
            wake(group) {
                const wants = group.messages.map((each) => each.message);
                const damage = wants.reduce((sum, each) => sum + (each.kind === "sabotage" ? each.strength : 0), 0);
                const open = group.state.open && damage < 10;
                const offers = wants.flatMap((each) => each.kind === "cross" ? [each] : []);
                const best = Math.max(0, ...offers.map((each) => each.toll));
                // The highest toll crosses, and equal ones block each other, so no name or order of arrival ever wins.
                const highest = offers.filter((each) => each.toll === best);
                const first = highest.length === 1 ? highest[0] : null;
                return { state: { open, crossed: open && first ? [...group.state.crossed, first.who] : group.state.crossed } };
            },
        });
        """;

    private const string NativeExample = """
        { "domain": "Volley.Native.VolleyDomain", "game": "Volley.Native.Game.VolleyRenderers", "sdk": "^0.1.0" }
        """;

    private static int Operations(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                operations = OperationTypes.All.Select(operation => new
                {
                    name = operation.Name,
                    description = operation.Description,
                    fields = operation.Fields.Select(FieldJson),
                    example = System.Text.Json.JsonDocument.Parse(operation.Example).RootElement,
                }),
            });
            return TalesCli.Ok;
        }

        output.Line("Operations are the only way rules data changes combat state. Actions list them in");
        output.Line("\"outcomes\" (per check tier) and \"always\"; conditions in \"each_turn\". Each is");
        output.Line("{ \"op\": <name>, ...fields }, and its expressions may read self, target and use");
        output.Line("(and check, inside outcomes).");
        foreach (DefinitionType operation in OperationTypes.All)
        {
            output.Line();
            output.Line($"{operation.Name}: {operation.Description}");
            WriteFields(output, operation.Fields, "  ");
            output.Line($"  Example: {operation.Example}");
        }

        return TalesCli.Ok;
    }

    private static int Shapes(Output output, string name, IReadOnlyList<DefinitionType> shapes, IReadOnlyList<Field> common, string[] intro)
    {
        if (output.Json)
        {
            output.WriteJson(new Dictionary<string, object>
            {
                ["common"] = common.Select(FieldJson),
                [name] = shapes.Select(shape => new
                {
                    name = shape.Name,
                    description = shape.Description,
                    fields = shape.Fields.Select(FieldJson),
                    example = System.Text.Json.JsonDocument.Parse(shape.Example).RootElement,
                }),
            });
            return TalesCli.Ok;
        }

        foreach (string line in intro)
        {
            output.Line(line);
        }

        if (common.Count > 0)
        {
            WriteFields(output, common, "  ");
        }

        foreach (DefinitionType shape in shapes)
        {
            output.Line();
            output.Line($"{shape.Name}: {shape.Description}");
            WriteFields(output, shape.Fields, "  ");
            output.Line($"  Example: {shape.Example}");
        }

        return TalesCli.Ok;
    }

    private static int InteractTopic(Output output)
    {
        string[] examples =
        [
            "tales interact explain modules/camp --verb light --subject flint_tinder --target dry_crate --area hall --at 2,3 --json",
            "tales interact explain modules/camp --verb light --subject flint_tinder --target beacon:camp:hill --pos 2,3,0 --json",
            "tales interact explain modules/camp --verb pour --subject water_flask --target pack:tale.ada:0/0 --load save.json --json",
            "tales interact explain modules/camp --verb inspect --target pack:tale.ada:0/0 --stimulus fire --amount 3 --load save.json --json",
            "tales interact matrix modules/camp --json",
        ];

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                topic = "interact",
                summary = "Dry-run interaction, targeting, transmission, and material-reaction introspection (zero state mutation, zero RNG draws).",
                commands = new[]
                {
                    new
                    {
                        command = "tales interact explain",
                        syntax = "tales interact explain <module-path> --verb <v> --target <id-or-place> [--subject <id-or-place>] [--load <save.json>] [--area <id>] [--at <x,y>] [--pos <x,y,z>] [--stimulus <id>] [--amount <n>] [--target-tags <csv>] [--subject-tags <csv>] [--target-conditions <csv>] [--seed <n>] [--modules <dir>]... [--extension <id>]... [--json]",
                        fields = new[]
                        {
                            "selected_place", "selected_area", "target_kind", "winner", "ambiguous_winners",
                            "exclusion_reason", "exclusion_detail", "distance", "obstructed", "transmission",
                            "material_outcomes", "candidates",
                        },
                        script_query = (string?)"explain_interaction(verb, target, subject?)",
                    },
                    new
                    {
                        command = "tales interact matrix",
                        syntax = "tales interact matrix <module-path> [--modules <dir>]... [--extension <id>]... [--json]",
                        fields = new[] { "stimuli", "blank_cells", "total_cells", "rows" },
                        script_query = (string?)null,
                    },
                },
                examples,
            }, new JsonSerializerOptions { WriteIndented = true }));
            return TalesCli.Ok;
        }

        output.Line("tales interact explain & matrix (dry-run; zero state mutation, zero RNG draws)");
        output.Line("  Static mode:  tales interact explain <module-path> --verb <v> --target <id> [--subject <id>] [--target-tags a,b] [--target-conditions c1] [--stimulus <id>] [--amount <n>] [--json]");
        output.Line("  Live mode:    pass --load <save.json>, --area <id>, --at <x,y>, or --pos <x,y,z> to inspect real world target selection, reach, 3D/grid obstruction, container transmission/sealed status, and material outcomes.");
        output.Line("  Script query: explain_interaction(verb, target, subject?) exposes the same dry-run record to bounded TypeScript.");
        output.Line("  Examples:");
        foreach (string ex in examples)
        {
            output.Line($"    {ex}");
        }

        return TalesCli.Ok;
    }

    private static int Events(Output output, DomainRegistry domains)
    {
        IReadOnlyList<DefinitionType> kinds = DefinitionReader.KindsOf(DefinitionTypes.Event, domains);
        if (output.Json)
        {
            output.WriteJson(new
            {
                kinds = kinds.Select(kind => new
                {
                    name = kind.Name,
                    description = kind.Description,
                    fields = kind.Fields.Select(FieldJson),
                    example = System.Text.Json.JsonDocument.Parse(kind.Example).RootElement,
                }),
            });
            return TalesCli.Ok;
        }

        output.Line("An event definition is { \"type\": \"event\", \"id\", \"kind\", ...the kind's fields }. Events chain by");
        output.Line("naming the next event; cells and menus start chains. Expressions in events may read campaign.var.<name> or area.var.<name>.");
        foreach (DefinitionType kind in kinds)
        {
            output.Line();
            output.Line($"{kind.Name}: {kind.Description}");
            WriteFields(output, kind.Fields, "  ");
            output.Line($"  Example: {kind.Example}");
        }

        return TalesCli.Ok;
    }

    private static int Domains(Output output, DomainRegistry domains)
    {
        var listed = domains.Registrations.Select(registration => new
        {
            id = registration.Domain.Id,
            description = registration.Domain.Description,
            types = registration.Types.Select(type => type.Name).ToList(),
            kinds = registration.Kinds.Select(kind => $"{kind.OfType}/{kind.Shape.Name}").ToList(),
            commands = registration.Commands.Select(command => new
            {
                owner = registration.Domain.Id,
                verb = command.Verb,
                syntax = command.Syntax.ToList(),
                description = command.Description,
                extensible = command.Extensible,
            }).ToList(),
            gates = registration.Gates.Select(gate => gate.Kind).ToList(),
            sections = registration.Sections.Select(section => new { id = section.Id, version = section.Version }).ToList(),
            character_capabilities = registration.CharacterCapabilities.Select(capability => new { id = capability.Id, version = capability.Version }).ToList(),
            facts = registration.Facts.Select(fact => fact.Kind).ToList(),
            projection = registration.Slices.Select(slice => slice.Key).ToList(),
            sights = registration.Sights.Select(sight => sight.Id).ToList(),
            clock = registration.ClockSteps.Select(step => $"{step.Phase.ToString().ToLowerInvariant()}: {step.Name}").ToList(),
            script = registration.ScriptRoots.Select(root => root.Name + ".*")
                .Concat(registration.ScriptFunctions.Select(function => function.Name + "()"))
                .Concat(registration.ScriptQueries.Select(query => query.Name + "()"))
                .Concat(registration.ScriptOperations.Select(operation => "op " + operation.Shape.Name))
                .ToList(),
            steps = registration.GeneratorSteps.Select(step => step.Shape.Name).ToList(),
            renderers = registration.RendererKinds.Select(kind => $"{kind.Subject.ToString().ToLowerInvariant()}/{kind.Name}").ToList(),
            hook_points = registration.HookPoints.Select(point => point.Name).ToList(),
            hooks = registration.Hooks.Select(hook => $"{hook.Id} ({hook.Point.Name})").ToList(),
            event_points = registration.EventPoints.Select(point => point.Name).ToList(),
            event_handlers = registration.EventHandlers.Select(handler => $"{handler.Id} ({handler.Point.Name})").ToList(),
            world = registration.Worlds.Select(world => world.Id).FirstOrDefault(),
        }).ToList();
        if (output.Json)
        {
            output.WriteJson(new { domains = listed, world = domains.World?.Id });
            return TalesCli.Ok;
        }

        output.Line("Domains register what they add to Tales, in this order. `tales schema <type>`, `tales schema events`");
        output.Line("and `tales schema gen-steps` show the shapes; saves record each state section's version.");
        output.Line();
        output.Line("A domain's command, clock step, hook or handler acts on the game through its DomainContext, as data does,");
        output.Line("so saves, replay and facts see it. A creature is a party member's character ID (ada.1), or a body's");
        output.Line("member by ID (rats.1); each call returns why it was refused, or null:");
        output.Line("  Creatures()                               the IDs of the creatures the player commands, in order");
        output.Line("  RunOperations(operations, creature)       runs an operations definition's operations on the creature");
        output.Line("  RunEvent(event)                           runs an event chain now, or queues it while the game waits");
        output.Line("  Evaluate(expression, creature?)           a ruleset expression's value, with self the creature");
        output.Line("  StartAction(actor, action, at?)           starts a timed action as `act` would");
        output.Line("Scripts reach the same through op run_operations, run_event and start_action (`tales schema scripts`).");
        foreach (var domain in listed)
        {
            output.Line();
            output.Line($"{domain.id}: {domain.description}");
            Listed("types", domain.types);
            Listed("kinds", domain.kinds);
            if (domain.commands.Count > 0)
            {
                output.Line($"  commands     ({domain.commands.Count})");
                foreach (var cmd in domain.commands)
                {
                    string marker = cmd.extensible ? "" : " [protected]";
                    output.Line($"    {cmd.verb,-14} {string.Join(" | ", cmd.syntax)}{marker} — {cmd.description}");
                }
            }

            Listed("gates", domain.gates);
            Listed("sections", domain.sections.Select(section => $"{section.id} v{section.version}").ToList());
            Listed("capabilities", domain.character_capabilities.Select(capability => $"{capability.id} v{capability.version}").ToList());
            Listed("facts", domain.facts);
            Listed("projection", domain.projection);
            Listed("sights", domain.sights);
            Listed("clock", domain.clock);
            Listed("script", domain.script);
            Listed("steps", domain.steps);
            Listed("renderers", domain.renderers);
            Listed("hook points", domain.hook_points);
            Listed("hooks", domain.hooks);
            Listed("event points", domain.event_points);
            Listed("event handlers", domain.event_handlers);
            if (domain.world is string world)
            {
                output.Line($"  world        {world}{(domains.World?.Id == world ? " (in use)" : "")}");
            }
        }

        return TalesCli.Ok;

        void Listed(string label, IReadOnlyList<string> values)
        {
            if (values.Count > 0)
            {
                output.Line($"  {label,-12} {string.Join(", ", values)}");
            }
        }
    }

    private const string ImageExample = """{ "type": "asset", "id": "tavern", "media": "image", "file": "pictures/tavern.png" }""";

    private const string IllustratedExample = """{ "type": "asset", "id": "wylda", "media": "image", "file": "pictures/wylda.png", "sampling": "linear" }""";

    private const string AudioExample = """{ "type": "asset", "id": "creak", "media": "audio", "file": "sounds/creak.ogg" }""";

    private const string VideoExample = """{ "type": "asset", "id": "intro_cutscene", "media": "video", "file": "videos/intro.webm", "fallback": "tavern" }""";

    private const string SheetExample = """{ "type": "asset", "id": "fire", "media": "sheet", "file": "pictures/fire.png", "frame_size": [64, 64], "animations": { "burn": { "frames": [0, 1, 2, 3], "frame_delays_ms": [100, 50, 100, 200], "loop": true, "loop_from": 1 } } }""";

    private const string ModelFigureExample = """{ "type": "asset", "id": "clockwork_sentinel", "media": "model", "file": "models/clockwork_sentinel.glb", "figure": { "kind": "rigged_glb", "height": 1.0, "clips": { "idle": { "clip": "idle" }, "attack": { "clip": "attack", "loop": false } }, "sockets": { "hand_r": { "joint": "hand_r", "offset": [0, -0.03, 0] } }, "palette": { "brass": "#b8863a", "core": "#73ebff" } } }""";

    private const string VoxelAreaExample = """{ "type": "area", "id": "crypt_ramp", "name": "Crypt Ramp", "renderer": "voxels", "map": ["+--+--+--+", "|        |", "+--+--+--+"], "voxels": { "surfaces": "art:crypt_stone", "walls": "stone", "floors": "flags", "doors": "oak", "ceiling": 12, "eye_height": 1.5, "profiles": { "r": { "shape": "slope", "rises": "east", "rise": 4 }, "u": { "floor": 4, "floors": "stone" } }, "cells": [".ru"] }, "entries": { "in": { "at": [0, 0], "facing": "east" } } }""";

    private const string TerrainAreaExample = """{ "type": "area", "id": "meadow", "name": "Meadow", "renderer": "terrain", "map": ["+--+--+--+", "|        |", "+  +  +  +", "|        |", "+--+--+--+"], "terrain": { "surfaces": "art:meadow_ground", "cell_size": 5, "heights": { "image": "art:meadow_heights", "low": 0, "high": 12 }, "grounds": [{ "id": "grass", "surface": "grass", "key": "#3a7d2c" }, { "id": "path", "surface": "earth", "key": "#8a6a3a" }], "ground_map": "art:meadow_grounds", "vegetation": [{ "id": "tufts", "sprite": "art:tuft", "height": 0.5, "density": 0.6, "grounds": ["grass"], "scale": [0.7, 1.3], "reach": 40 }, { "id": "oaks", "sprite": "art:oak", "height": 8, "shadows": true, "placed": [{ "at": [1.5, 0.4], "yaw": 30 }] }] }, "entries": { "in": { "at": [0, 1], "facing": "east" } } }""";

    private const string DirectionalStillsExample = """{ "type": "asset", "id": "scarecrow", "media": "sheet", "sampling": "linear", "file": "sprites/scarecrow.png", "frame_size": [256, 384], "faces": "right", "anchor": [128, 383], "height": 0.52, "figure": { "kind": "directional_stills", "views": 8 } }""";

    private const string PuppetFigureExample = """{ "type": "asset", "id": "bone_guard", "media": "sheet", "sampling": "linear", "file": "sprites/bone_guard.png", "puppet": "puppets/bone_guard.clm", "frame_size": [150, 160], "faces": "right", "anchor": [60, 159], "height": 1.1, "animations": { "idle": { "frames": [0, 1, 2, 3], "fps": 12 }, "attack": { "frames": [4, 5, 6], "fps": 12, "loop": false } } }""";

    private static int CameraTopic(Output output)
    {
        const string areaIsoExample = """
            {
              "type": "area",
              "id": "village",
              "name": "Village Green",
              "view": "isometric",
              "camera": {
                "preset": "isometric",
                "zoom": 1.0,
                "clamp_bounds": true,
                "input_mapping": "cardinal"
              }
            }
            """;

        string[] text =
        [
            "World camera configuration (area.camera / campaign.camera / area.view):",
            "The world camera is independent of how an area's geometry is rendered: tilemap, terrain heightfields,",
            "place_mesh, mesh_kit (3D prefab tilemaps), edge_walls, voxels, and continuous areas all share the same",
            "orthographic/isometric camera layer and Engine CameraQueries projection/ray picking.",
            "",
            "Named presets:",
            "  isometric (alias: dimetric)  Orthographic 2:1 dimetric (yaw 45 deg, pitch 30 deg). Square floor cells project to 2:1 diamonds.",
            "  true_isometric               Orthographic true isometric (yaw 45 deg, pitch 35.264 deg; 120 deg projected axes).",
            "  overhead                     Orthographic classic top-down (yaw 0 deg, pitch 72 deg; default for view: \"overhead\" tilemaps).",
            "  first_person                 Perspective eye camera (default for view: \"first_person\" and areas without a camera block).",
            "",
            "Fields on area.camera / campaign.camera:",
            "  preset         \"isometric\" | \"dimetric\" | \"true_isometric\" | \"overhead\" | \"first_person\"",
            "  projection     \"orthographic\" | \"perspective\" (inferred from preset when omitted)",
            "  yaw            Horizontal yaw in degrees (0 = north/-Z, +45 = looking NE from SW, +90 = east/+X)",
            "  pitch          Downward tilt in degrees (5..89 for orthographic: 30 dimetric, 35.264 true iso, 72 overhead)",
            "  ortho_size     Vertical orthographic world span before zoom (omit to derive from area layout / tilemap zoom)",
            "  zoom           Zoom multiplier (0.25..4.0; > 1 zooms in, < 1 zooms out; default 1.0)",
            "  distance       Pullback distance along -forward from target point (default 24 isometric, 18 overhead)",
            "  clamp_bounds   Clamp camera focus inside area bounds when wider than viewport (default true)",
            "  input_mapping  \"cardinal\" (default: W/A/S/D = N/W/S/E on square grid) or \"screen\" (rotates cardinal keys with camera yaw)",
            "  target         Optional static world target override [x, y, z] (omit to follow party)",
            "",
            "Deterministic CLI / console / `tales play` commands (saved in world_camera):",
            "  camera | camera status",
            "  camera preset <isometric|dimetric|true_isometric|overhead|first_person|default>",
            "  camera yaw <deg> | camera pitch <deg> | camera angle <yaw> <pitch>",
            "  camera ortho <units|auto> | camera zoom <factor|in|out|reset>",
            "  camera pan <dx> <dz> | camera pan <north|south|east|west> [steps]",
            "  camera target <x> <z> | camera target <x> <y> <z> | camera follow",
            "  camera clamp <on|off|default> | camera input <cardinal|screen|default>",
            "  camera cell <x> <y> | camera cell clear | camera reset",
            "",
            "Live-debug inspection commands (in rusty-tales-hosted / rusty dev):",
            "  tales.camera [status|preset|yaw|pitch|zoom|pan|target|follow|reset]",
            "  tales.camera project <x> <y> <z>   Project world point to viewport (u, v) via Engine CameraQueries.Project",
            "  tales.camera pick <u> <v>          Unproject viewport (u, v) ray to world point & grid cell via Engine CameraQueries.Ray",
        ];

        if (output.Json)
        {
            output.WriteJson(new
            {
                name = "camera",
                presets = new[]
                {
                    new { name = "isometric", alias = (string?)"dimetric", projection = "orthographic", yaw = WorldCameraPresets.IsometricYaw, pitch = WorldCameraPresets.IsometricPitch, distance = WorldCameraPresets.IsometricDistance },
                    new { name = "true_isometric", alias = (string?)null, projection = "orthographic", yaw = WorldCameraPresets.IsometricYaw, pitch = Math.Round(WorldCameraPresets.TrueIsometricPitch, 4), distance = WorldCameraPresets.IsometricDistance },
                    new { name = "overhead", alias = (string?)null, projection = "orthographic", yaw = WorldCameraPresets.OverheadYaw, pitch = WorldCameraPresets.OverheadPitch, distance = WorldCameraPresets.OverheadDistance },
                    new { name = "first_person", alias = (string?)null, projection = "perspective", yaw = 0.0, pitch = 0.0, distance = 0.0 },
                },
                fields = WorldCameraConfig.FieldKind.Fields.Select(FieldJson),
                example = JsonDocument.Parse(areaIsoExample).RootElement,
                text,
            });
            return TalesCli.Ok;
        }

        foreach (string line in text)
        {
            output.Line(line);
        }

        output.Line();
        output.Line("Example (area with isometric camera):");
        foreach (string line in areaIsoExample.Split('\n'))
        {
            output.Line("  " + line);
        }

        return TalesCli.Ok;
    }

    private static int RenderersTopic(Output output, DomainRegistry domains)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                kinds = RendererKinds.All(domains).Select(kind => new { name = kind.Name, subject = kind.Subject.ToString().ToLowerInvariant(), description = kind.Description }),
                areaDefault = "an area's \"renderer\", else tilemap when it has a tilemap, else edge_walls",
                figureDefault = "the asset's \"figure.kind\" (a model's, or directional_stills for a sheet of views), else vdtm for a sheet with \"vdtm\", else billboard",
                examples = new[] { ModelFigureExample, DirectionalStillsExample, VoxelAreaExample, TerrainAreaExample }.Select(example => System.Text.Json.JsonDocument.Parse(example).RootElement),
            });
            return TalesCli.Ok;
        }

        output.Line("A renderer kind says what draws an area or a figure. The Game registers a renderer for each kind;");
        output.Line("a native domain baked into Tales may register more, and its kinds are then valid here too.");
        output.Line();
        output.Line("Area kinds (an area's \"renderer\"; without one, a tilemap area is drawn as a tilemap and any other from its map):");
        foreach (Sdk.Presentation.RendererKind kind in RendererKinds.All(domains).Where(kind => kind.Subject == Sdk.Presentation.RendererSubject.Area))
        {
            output.Line($"  {kind.Name,-18} {kind.Description}");
        }

        output.Line();
        output.Line("Figure kinds (what a figure slot's asset is drawn as: its \"figure.kind\"; else a sheet is a billboard, or vdtm when it names a \"vdtm\"):");
        foreach (Sdk.Presentation.RendererKind kind in RendererKinds.All(domains).Where(kind => kind.Subject == Sdk.Presentation.RendererSubject.Figure))
        {
            output.Line($"  {kind.Name,-18} {kind.Description}");
        }

        output.Line();
        output.Line("A figure plays named animations (idle, walk, attack, hit, die, or any an action names): a sheet's \"animations\",");
        output.Line("a VDTM puppet's clips, or the glTF animations a model's \"figure.clips\" maps them to. Equipment and attachments");
        output.Line("are held on sockets (hand_r, hand_l, head, back): a VDTM bone, a model's \"figure.sockets\" joint, or beside a flat figure.");
        output.Line("A rigged model is recoloured by palette instead of a texture per colour scheme: a glTF material is in the zone its name");
        output.Line("starts with (\"primary\", or \"primary.cloth\" and \"primary.metal\"), \"figure.palette\" colours the zones (\"#rrggbb\"), and a");
        output.Line("character's look \"palette\" (tales character make --palette primary=#384034) or the set_palette operation in play paints over it.");
        output.Line("A colour replaces the zone's base colour factor, so a neutral grey value texture keeps its shading, and the emission of a");
        output.Line("material that glows. Mesh attachments the character holds take the same zone colours unless they \"keep_colors\".");
        output.Line();
        output.Line($"Example rigged model figure: {ModelFigureExample}");
        output.Line($"Example directional_stills sheet (8 views of a figure, frame v seen from v * 45 degrees clockwise around its front): {DirectionalStillsExample}");
        output.Line($"Example voxel area (a ramp up to a raised floor; surfaces from `tales schema surface_set`): {VoxelAreaExample}");
        output.Line($"Example terrain area (a height map and ground map over a 3 x 2 map of 5-metre cells; grounds from a `tales schema surface_set`, plants and maps are image assets): {TerrainAreaExample}");
        output.Line("Fields: `tales schema asset` (figure), `tales schema area` (renderer).");
        return TalesCli.Ok;
    }

    private static int MediaTopic(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                media = Media.Types,
                sampling = new { modes = Media.SamplingModes, defaultMode = Media.SamplingModes[0] },
                sheetTiming = new
                {
                    fields = new[] { "frames", "fps", "frame_delays_ms", "loop", "loop_from" },
                    precedence = "frame_delays_ms (per-frame ms > 0, matched 1:1 with frames) takes precedence over fps when present; fps (> 0) provides uniform timing when frame_delays_ms is omitted; loop_from (0-based index into frames, default 0) sets where repeating resumes after the first pass when loop is true (ignored when loop is false).",
                },
                wallSetMaterials = new
                {
                    alphaModes = new[] { "opaque", "mask", "blend" },
                    defaultAlphaMode = "opaque",
                    defaultAlphaCutoff = 0.5,
                    wallStyles = new[] { "slab", "sprite_quads" },
                    defaultWallStyle = "slab",
                },
                audioFormats = Media.AudioFormats,
                videoFormats = Media.VideoFormats,
                slots = Media.Slots.Select(slot => new { name = slot.Name, description = slot.Description, accepts = slot.Accepts }),
                examples = new[] { ImageExample, IllustratedExample, SheetExample, PuppetFigureExample, ModelFigureExample, VideoExample, AudioExample }.Select(example => System.Text.Json.JsonDocument.Parse(example).RootElement),
            });
            return TalesCli.Ok;
        }

        output.Line("An asset says what its file is (its media); a reference names the slot it fills, and the slot");
        output.Line("decides which media fit. Anything that shows a picture shows any visual media.");
        output.Line();
        output.Line("Media:");
        output.Line("  image  one picture; optional named \"regions\" (pixel rectangles) for uses that need them.");
        output.Line("         wall_set images may set \"alpha_mode\" (\"opaque\" default, \"mask\" cutout with depth writes, or \"blend\"), \"alpha_cutoff\" (0..1, default 0.5), and \"wall_style\" (\"slab\" default or \"sprite_quads\").");
        output.Line("  sheet  equal frames (\"frame_size\"), optionally animated; \"faces\", \"anchor\" and \"height\" let it stand in the world.");
        output.Line("         animations accept \"frames\", uniform \"fps\" (> 0) and/or per-frame \"frame_delays_ms\" (ms > 0 matched to frames, taking precedence over fps), \"loop\" (default true), and \"loop_from\" (0-based restart frame index after first pass).");
        output.Line("         A figure sheet may name a Catchlight \"puppet\" (.clm) that animates it in combat; its frames stay the picture and fallback.");
        output.Line($"  video  a cutscene video: {string.Join(", ", Media.VideoFormats)}. Plays through Engine video on events; optional \"fallback\" image/sheet shows where video can't play and once playback ends.");
        output.Line("  visual sampling  omit \"sampling\" or use \"nearest\" for pixel art; use \"linear\" for smoothly scaled illustrations.");
        output.Line($"  audio  a sound or music: {string.Join(", ", Media.AudioFormats)}.");
        output.Line("  model  a 3D figure: a binary glTF (.glb) with a \"figure\" block naming the kind that draws it (`tales schema renderers`).");
        output.Line();
        output.Line("Slots:");
        foreach (Media.Slot slot in Media.Slots)
        {
            output.Line($"  {slot.Name}: {slot.Description}");
            output.Line($"    accepts {slot.Accepts}.");
        }

        output.Line();
        output.Line($"Example image: {ImageExample}");
        output.Line($"Example illustrated image: {IllustratedExample}");
        output.Line($"Example sheet: {SheetExample}");
        output.Line($"Example puppet figure: {PuppetFigureExample}");
        output.Line($"Example rigged model figure: {ModelFigureExample}");
        output.Line($"Example video: {VideoExample}");
        output.Line($"Example audio: {AudioExample}");
        output.Line("Fields: `tales schema asset`.");
        return TalesCli.Ok;
    }

    private const string IllustratedStyleExample = """
        {
          "format": 1,
          "id": "wizardry-dark-fantasy",
          "title": "1990s Dark-Fantasy Pen-and-Ink & Gouache",
          "sampling": "linear",
          "texel_density": { "wall_px": 128, "figure_px": 192, "portrait_px": 96, "icon_px": 96 },
          "pixelation": { "pixel_art": false, "dither": "none", "outline": "dark-ink", "snap_fx_texels": false },
          "palette": {
            "colors": { "ink": "#141216", "stone": "#3e3b42", "gold": "#c89d42" },
            "ramps": { "fire": ["#2a0e08", "#d95b2b", "#f2a944", "#fff0b8"] }
          },
          "lighting": { "mood": "candlelit-gothic", "temperature": "warm", "ambient_range": [0.18, 0.72], "bloom": { "enabled": true, "threshold": 1.05, "intensity": 0.35 } },
          "generation": { "puppet_style": "retro-dark-fantasy", "unet": "krea2_turbo_fp8_scaled.safetensors", "steps": 8, "cfg": 1.0 }
        }
        """;

    private const string PixelArtStyleExample = """
        {
          "format": 1,
          "id": "jrpg-16bit-pixel",
          "title": "16-Bit SNES/PS1 Pixel Art",
          "sampling": "nearest",
          "texel_density": { "wall_px": 128, "figure_px": 96, "portrait_px": 96, "icon_px": 32, "tile_px": 16 },
          "pixelation": { "pixel_art": true, "dither": "ordered", "outline": "black", "snap_fx_texels": true },
          "palette": {
            "colors": { "midnight": "#131b3a", "crystal": "#5ec8f2", "silver": "#d8e4f0" },
            "ramps": { "crystal": ["#16386b", "#2f7ec4", "#6fd4ff", "#e8fbff"] }
          },
          "lighting": { "mood": "twilight-citadel", "temperature": "cool", "ambient_range": [0.35, 0.95], "bloom": { "enabled": false } }
        }
        """;

    private static int StyleTopic(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                path = StyleProfileReader.RelativePath,
                format = StyleProfileReader.CurrentFormat,
                excludedFromBundles = true,
                requiredFields = new[] { "format", "id", "title", "sampling" },
                optionalSections = new[] { "description", "texel_density", "pixelation", "palette", "lighting", "generation", "references", "notes" },
                enums = new
                {
                    sampling = Media.SamplingModes,
                    dither = StyleProfileReader.DitherModes,
                    outline = StyleProfileReader.OutlineModes,
                    temperature = StyleProfileReader.Temperatures,
                    referenceRole = StyleProfileReader.ReferenceRoles,
                },
                commands = new[]
                {
                    "tales style show <module-dir> [--json]",
                    "tales style validate <module-dir> [--modules <dir>]... [--json]",
                    "tales style init <module-dir> [--id <id>] [--title <title>] [--sampling nearest|linear] [--overwrite] [--json]",
                },
                examples = new[] { IllustratedStyleExample, PixelArtStyleExample }.Select(ex => JsonDocument.Parse(ex).RootElement),
            });
            return TalesCli.Ok;
        }

        output.Line($"Module Style Profile ({StyleProfileReader.RelativePath}, excluded from bundles by .rusty-exclude):");
        output.Line("One shared visual contract per art module read by authoring tools (tales puppet, icons, FX) and Workbench.");
        output.Line();
        output.Line("Required fields:");
        output.Line($"  format     integer {StyleProfileReader.CurrentFormat}.");
        output.Line("  id         lowercase identifier (letters, digits, single hyphens).");
        output.Line("  title      human-readable style name.");
        output.Line($"  sampling   default visual scaling: {string.Join(" | ", Media.SamplingModes)}.");
        output.Line();
        output.Line("Optional sections:");
        output.Line("  texel_density  positive pixel targets: wall_px, figure_px, portrait_px, icon_px, tile_px, fx_px.");
        output.Line($"  pixelation     pixel_art (bool), dither ({string.Join("|", StyleProfileReader.DitherModes)}), outline ({string.Join("|", StyleProfileReader.OutlineModes)}), snap_fx_texels (bool).");
        output.Line("  palette        colors (name -> #hex) and ramps (name -> [>=2 #hex stops] for FX/shading curves).");
        output.Line($"  lighting       mood, temperature ({string.Join("|", StyleProfileReader.Temperatures)}), ambient_range [min, max], bloom {{ enabled, threshold, intensity }}.");
        output.Line("  generation     puppet_style, unet, clip, clip_type, vae, loras [{ name, strength }], steps, cfg, sampler, scheduler, denoise, size, prefix, suffix, negative.");
        output.Line($"  references     [{{ path, role ({string.Join("|", StyleProfileReader.ReferenceRoles)}), rights?, note? }}] (module-relative files or http(s) URLs).");
        output.Line("  notes          concise art-direction rules for agents and human reviewers.");
        output.Line();
        output.Line("Commands:");
        output.Line("  tales style show <module-dir> [--json]");
        output.Line("  tales style validate <module-dir> [--modules <dir>]... [--json]");
        output.Line("  tales style init <module-dir> [--id <id>] [--title <title>] [--sampling nearest|linear] [--overwrite] [--json]");
        output.Line();
        output.Line("Example (illustrated):");
        output.Line(IllustratedStyleExample);
        output.Line();
        output.Line("Example (pixel art):");
        output.Line(PixelArtStyleExample);
        return TalesCli.Ok;
    }

    private static int Expressions(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                topics = ExpressionReference.Topics.Select(topic => new { topic = topic.Topic, text = topic.Text }),
                functions = ExpressionFunctions.All.Select(function => new { name = function.Name, signature = function.Signature, description = function.Description }),
                example = ExpressionReference.Example,
            });
            return TalesCli.Ok;
        }

        output.Line("Expressions are strings in definition fields, such as \"1d20 + self.str_to_hit\".");
        output.Line();
        foreach ((string topic, string text) in ExpressionReference.Topics)
        {
            output.Line($"  {topic,-13} {text}");
        }

        output.Line();
        output.Line("Functions:");
        foreach (ExpressionFunction function in ExpressionFunctions.All)
        {
            output.Line($"  {function.Signature,-22} {function.Description}");
        }

        output.Line();
        output.Line($"Example: {ExpressionReference.Example}");
        output.Line("Try one with `tales eval \"<expression>\" --module <path> --context '{\"self\": {...}}'`.");
        return TalesCli.Ok;
    }

    private const string LiveCombatExample = """
        {
          "command": "combat action ada.2 classic:melee_attack --target tale.goblin.4",
          "combat": {
            "accepted": true,
            "phase": "AwaitingAction",
            "round": 1,
            "activeActorId": "ada.2",
            "pendingDecision": {
              "id": "decision:ada.2:1:0",
              "kind": "Action",
              "actorId": "ada.2",
              "actions": [
                {
                  "id": "ada.2/use/0/classic:melee_attack",
                  "actionId": "classic:melee_attack",
                  "name": "Melee attack",
                  "cost": { "action": 1 },
                  "targets": [
                    { "id": "tale.goblin.4", "name": "Target", "side": 1, "defeated": false, "escaped": false, "position": { "x": 2, "y": 1 } }
                  ],
                  "moves": []
                }
              ]
            },
            "combatants": [
              { "id": "ada.2", "side": 0, "controller": "Manual", "position": { "x": 1, "y": 1 } }
            ]
          }
        }
        """;

    private static int LiveCombat(Output output)
    {
        if (output.Json)
        {
            output.WriteJson(new
            {
                name = "live-combat",
                description = "The read-only observation and command surface for a campaign combat suspended between turns.",
                commands = new[]
                {
                    new { command = "combat inspect", description = "Observe phase, active actor, legal actions, targets, moves, budgets and tracks without advancing." },
                    new { command = "combat control <actor-id> auto|manual", description = "Change the controller for one stable Core actor ID." },
                    new { command = "combat action <actor-id> <action-id> [target-id...] [--target <id>]... [--targets <id>,...] [--path <x,y;x,y>] [--power <n>] [--else <action-id> [target-id...]]", description = "Submit one legal Core action and explicit targets/path. In simultaneous turns it is an order, and --else gives what the fighter does instead if it has become impossible at its moment; everything after --else belongs to that second action." },
                    new { command = "combat move <actor-id> <action-id> <target-id> <x,y;x,y>", description = "Submit an authored movement action and path exactly as written." },
                    new { command = "combat end-turn <actor-id>", description = "End the active actor's turn; in simultaneous turns, that fighter has given all its orders." },
                    new { command = "combat take-back <actor-id>", description = "In simultaneous turns, take back every order the fighter has given this round, and give others. It works until everyone is ready." },
                    new { command = "combat ready", description = "In simultaneous turns, no player's fighter has more orders to give, and the round plays out." },
                    new { command = "combat decide <decision-id> [option-id]", description = "Accept or decline a pending interrupt/post-roll option." },
                    new { command = "combat auto-step", description = "Advance the active manual actor through one automatic Core turn, then restore manual control." },
                    new { command = "combat continue", description = "Go on with a fight that stopped partway through a turn's time, because something due then failed. The turn itself isn't taken again." },
                },
                simultaneous = "In a combat with \"turns\": \"simultaneous\" the clock holds while orders are given. combat.plan lists the orders given and who may still give one (waitingIds). Any of the players' fighters can be named in any order; the round plays out once each has spent its budget or said end-turn.",
                path = "A path is a semicolon-separated list of x,y cells. Each offered move lists targetIds; choose a path associated with the action's first selected target. A mismatched pair is refused before movement, spending or random price commitment. IDs and choices come from combat.pendingDecision; action IDs are stable machine IDs and do not include display names. CLI does not resolve rules.",
                spellCosts = "SpellCosts contains known or committed resource prices. A random price remains null until a legal spell is selected, then is retained across save/resume. An accepted selection can report an unaffordable price without casting or spending; inspect the updated choice before retrying.",
                example = System.Text.Json.JsonDocument.Parse(LiveCombatExample).RootElement,
                trace = "tales play ... --trace adds a side-effect-free decision projection; observation never rolls dice.",
            });
            return TalesCli.Ok;
        }

        output.Line("Live combat commands are script lines under `tales play`:");
        output.Line($"  {CombatScript.Usage}");
        output.Line();
        output.Line("Use `combat inspect` to discover stable actor/action/target IDs. Paths are semicolon-separated x,y cells; submit the copied machine IDs.");
        output.Line("Each offered move lists targetIds. Choose the target first and use its associated path; mismatched pairs are refused before movement, spending or random price commitment.");
        output.Line("`--combat-control manual` suspends the party at a decision; enemies remain automatic. The default is automatic.");
        output.Line("`combat auto-step` assists one manual turn and restores manual control; use `combat control <actor-id> auto` for a persistent takeover.");
        output.Line("With \"turns\": \"simultaneous\" these commands give orders while the clock holds: any of the players' fighters may be named, `combat action ... --else <action-id> [target-id...]` adds a fallback, `combat take-back <actor-id>` takes a fighter's orders back, and the round plays out once each has spent its budget or said end-turn, or at `combat ready`.");
        output.Line("Add `--trace` for a side-effect-free decision projection; inspection and trace do not roll dice.");
        output.Line("SpellCosts contains known or committed prices; a random price stays null until a legal spell is selected. An accepted unaffordable price leaves resources unchanged, and retries use the same saved quote.");
        output.Line();
        output.Line("Example JSON observation:");
        output.Line(LiveCombatExample.Trim());
        return TalesCli.Ok;
    }

    private static int ImportTopic(Output output)
    {
        var formats = new[]
        {
            new
            {
                format = "uaf",
                command = "tales import uaf <uaf-dir> --out <output-dir> [--id <id>] [--title <title>] [--base <ruleset>] [--modules <dir>]... [--overwrite] [--json]",
                inputs = new[] { "Data/design.txt", "races.txt", "baseclass.txt", "classes.txt", "items.txt", "monsters.txt", "spells.txt", "specialAbilities.txt", "npcs.txt", "Levels/*.txt", "events*.txt", "Resources/*.png|*.bmp|*.pcx" },
                outputs = new[] { "conversion-report.json", "modules/<id>-rules (or <id>-ext)", "modules/<id>-art", "modules/<id>" },
                todoKinds = new[] { "gpdl-special-ability", "gpdl-script", "gpdl-event-script", "unmapped-event-type", "branch-target-missing" },
            },
            new
            {
                format = "frua",
                command = "tales import frua <dsn-dir> --out <output-dir> [--id <id>] [--title <title>] [--base <ruleset>] [--modules <dir>]... [--overwrite] [--json]",
                inputs = new[] { "GAME001.DAT / GAME.DAT", "GEO###.DAT (HDR/MAP/ENCR/STRG)", "ITEMS.DAT (16-byte classes)", "ITEM.DAT (18-byte instances)", "VOCAB.TXT (optional)", "MONST*.DAT (398-byte)", "*.DAX", "*.TLB", "*.PCX|*.BMP|*.PNG", "DIFF.TBL / CKIT.EXE / *.PAT (flagged)" },
                outputs = new[] { "conversion-report.json", "modules/<id>-rules (or <id>-ext with extends/patch)", "modules/<id>-art", "modules/<id>" },
                todoKinds = new[] { "ckit-hack", "unmapped-frua-event", "branch-target-missing" },
            },
        };

        if (output.Json)
        {
            output.WriteJson(new
            {
                topic = "import",
                description = "Pure-.NET importers converting Dungeon Craft (UAF) flat-text designs and binary FRUA (.DSN) designs into validated Rusty Tales modules with conversion-report.json.",
                guide = "docs/importing-frua-uaf.md",
                formats,
                validation = "Both importers run ModuleLoader.Load and ModuleGraphBuilder.Build automatically and record all diagnostics and TODOs in conversion-report.json.",
            });
            return TalesCli.Ok;
        }

        output.Line("Importing Dungeon Craft (UAF) and FRUA (.DSN) designs (see docs/importing-frua-uaf.md):");
        output.Line();
        foreach (var f in formats)
        {
            output.Line($"  {f.command}");
            output.Line($"    Inputs:  {string.Join(", ", f.inputs)}");
            output.Line($"    Outputs: {string.Join(", ", f.outputs)}");
            output.Line($"    TODOs:   {string.Join(", ", f.todoKinds)}");
            output.Line();
        }

        output.Line("Pass --base classic --modules modules to emit an <id>-ext extension (with extends/patch overrides) layered onto modules/classic.");
        output.Line("Inspect <output-dir>/conversion-report.json after importing to resolve any GPDL script or CKIT.EXE hack TODOs.");
        return TalesCli.Ok;
    }
}
