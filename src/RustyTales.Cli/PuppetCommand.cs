using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Authoring;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales puppet</c>: agent-friendly CLI bridge to standalone <c>puppet-studio</c>
/// workspaces — inspects status/audits, surfaces spatial <c>review-flags.json</c> pins,
/// delegates build/bake/heal, and exports baked clips as tight-union uniform Rusty Tales
/// <c>media: "sheet"</c> assets.
/// </summary>
internal static class PuppetCommand
{
    public const string Usage =
        "Usage:\n"
        + "  tales puppet status [<workspace-or-char>] [--puppets <dir>] [--json]\n"
        + "  tales puppet flags [<workspace-or-char>] [--open-only] [--puppets <dir>] [--json]\n"
        + "  tales puppet build <char-dir> [--bake] [--animation <clip>] [--json]\n"
        + "  tales puppet bake <char-dir> [--animation <clip>] [--scale <n>] [--pot] [--json]\n"
        + "  tales puppet new <module-dir> <id> --template <id> --style <id> --subject \"...\" (--seeds 1,2,3 | --count N) [--note \"...\"]\n"
        + "      [--colour REGION=#RRGGBB]... [--weapon-kind sword|greatsword|staff|axe --weapon-subject \"...\" --weapon-seeds 4,5] --comfy HOST:PORT [--json]\n"
        + "      Paints a first round of drafts into <module-dir>/source/puppets/<id>/ and rigs each roughly for the review page\n"
        + "      (puppet-studio generate; `puppet-studio templates` lists templates).\n"
        + "  tales puppet generate <char-dir> --from chosen|<seed> [--strength 0.5] --count N [--subject \"...\"] [--note \"...\"] --comfy HOST:PORT [--json]\n"
        + "      Paints the next round over the draft Patch picked on the review page (or a given one): --strength 0.3 stays close,\n"
        + "      0.7 moves freely; --note says what the round tries. Without --from, a new round paints over the template mannequin.\n"
        + "  tales puppet generate <char-dir> --from-record --comfy HOST:PORT [--json]\n"
        + "      Repaints every draft a character's generation.json records, round by round.\n"
        + "  tales puppet drafts <char-dir> [--preview] [--json]\n"
        + "      Each round of drafts with Patch's marks (good/maybe/bad), notes and pick from the Workbench's Puppets tab > Drafts.\n"
        + "  tales puppet pick <char-dir> (--score [--weapon-seed N] | [--seed N] [--weapon-seed N] [--pivot JOINT=X,Y]... [--prune]) [--json]\n"
        + "      Ranks drafts by the rig audits, or builds one: --seed N, or without it the draft Patch picked (puppet-studio pick).\n"
        + "  tales puppet rebuild <char-dir | folder of char-dirs> [--json]\n"
        + "      Rebuilds each picked character from its generation.json and re-exports it with the settings\n"
        + "      its last export-sheet --puppet recorded (tales-export.json); its build output stays for the Workbench.\n"
        + "  tales puppet seethrough <char-dir> --comfy HOST:PORT [--seed N] [--json]\n"
        + "      Splits the painting into See-through layers on a ComfyUI host with the nodes (kept in <char-dir>/seethrough/),\n"
        + "      then backfills covered pixels from them and rebuilds; `tales puppet rebuild <char-dir>` re-exports it.\n"
        + "  tales puppet backfill <char-dir> smear|seethrough [--json]\n"
        + "      Chooses what fills behind each part (kept in generation.json fixes) and rebuilds.\n"
        + "  tales puppet init <char-dir> --source <painting.png> --pose <pose.json> [--measure]\n"
        + "      [--cutout key|alphaanything --describe \"the whole figure\" --comfy HOST:PORT [--cutout-model klein|qwen]] [--json]\n"
        + "      Starts a character from art not made from a template (hand-drawn, imported). key removes a flat background;\n"
        + "      alphaanything cuts the described figure out of a busy one on ComfyUI (den-m5 or the GPU lab), keeping the painting's pixels\n"
        + "      (kept in <char-dir>/cutout/; look at cutout/alphaanything.png beside source_rgba.png).\n"
        + "  tales puppet heal <char-dir> [--no-bake] [--json]\n"
        + "  tales puppet measure <char-dir> [--floor <score>] [--keep-labels] [--json]\n"
        + "      Replaces pose.json's template joints with joints and the weapon grip measured on the painting (RTMW);\n"
        + "      needs `puppet-studio setup-measure` once. Re-cuts part_labels.png unless --keep-labels.\n"
        + "  tales puppet export-sheet <char-dir> --module <module-dir> [--id <asset-id>] [--clips idle,attack,recoil:hit]\n"
        + "      [--height <px>] [--world-height <cells>] [--faces left|right] [--sampling linear|nearest]\n"
        + "      --faces defaults to the rig's facing (character.json, from its view template; a figure facing the viewer exports as left).\n"
        + "      [--file <rel.png>] [--defs <rel.json>] [--rebake] [--puppet] [--json]\n"
        + "      --puppet also copies build/puppet.clm to puppets/<id>.clm and names it as the sheet's \"puppet\",\n"
        + "      so the Game's combat view animates the figure with the Catchlight puppet (the sheet stays the fallback).\n"
        + "      Given a wardrobe folder it always ships the puppet (build/wardrobe.clm) and writes the sheet's \"wardrobe\";\n"
        + "      --wear outfit=<choice>,head=<choice> picks what the fallback frames show.\n"
        + "  tales puppet wardrobe new <wardrobe-dir> --base <char-dir> --body man|woman|...\n"
        + "  tales puppet wardrobe outfit <wardrobe-dir> [<wardrobe-dir>...] --id <id> --describe \"...\" [--seed N] --comfy HOST:PORT\n"
        + "      Paints an outfit on each base (several bases: one side-by-side edit, so they wear one design) and its skin matte.\n"
        + "  tales puppet wardrobe head <wardrobe-dir> --id <id> --describe \"...\" [--seed N] --comfy HOST:PORT\n"
        + "  tales puppet wardrobe build <wardrobe-dir>\n"
        + "      Cuts every layer from its paintings and compiles build/wardrobe.clm (no GPU; reproducible).\n"
        + "  tales puppet wardrobe bake <wardrobe-dir> --animation <clip> [--wear outfit=<choice>]... [--frames]\n"
        + "      All of these are puppet-studio `wardrobe` commands; see `tales schema puppets`.\n"
        + "  tales puppet orbit guide <char-dir> [--template <id>] [--source <png>] [--pitch 25] [--lighting even] [--hands fists|open] [--spread <deg>]\n"
        + "      Renders a native 3D capsule orbit guide (shaded.mp4, depth.mp4, cameras.json; zero Blender).\n"
        + "  tales puppet orbit run <char-dir> --comfy HOST:PORT [--guide-from <base-dir>] [--source <png>] [--seed N]\n"
        + "      Generates a 73-frame style-preserving H3 REF2VA orbit clip from the guide and reference painting(s).\n"
        + "  tales puppet orbit bank <char-dir> [--guide-from <base-dir>] [--step 3]\n"
        + "      Segments orbit frames into a 24-angle 3D-depth-aware per-part view bank with analytical occlusion filtering.\n"
        + "  tales puppet orbit interp <char-dir> [--step 6] [--grid 6] [--flow-res 256]\n"
        + "      Computes 5-deg H3 orbit optical flow & fold-free 2.5D part warp grids (`orbit/interp/warp_bank.json`).\n"
        + "  tales puppet orbit build <char-dir> [--interp] [--turn-frames N] [--outfit name=dir] [--head name=dir] [--weapon <png>] [--mocap ...]\n"
        + "      Compiles one multi-facing Catchlight .clm (with `--interp`: 2.5D optical-flow `Deform` mesh warping & cross-fade).\n"
        + "  tales puppet orbit bake <char-dir> [--clip walk|idle|attack|recoil|turn360] [--facing all8|s|...] [--height 160] [--interp]\n"
        + "      [--outfit-bank <dir>] [--head-bank <dir>] [--weapon <png>] [--weapon-hand l|r] [--mocap <file.glb>] [--preview-mp4 <mp4>]\n"
        + "  tales puppet orbit vdtm-proxy <char-dir> --comfy HOST:PORT [--seed 42] [--tris 20000] [--two-view]\n"
        + "      Generates a fast 4-view Hunyuan3D-2mv voxel-remeshed 3D proxy from the orbit's cardinal cutouts (no splat baking).\n"
        + "  tales puppet orbit vdtm-export <char-dir> [--out <file.rvdtm>] [--clips idle,walk,attack,recoil] [--mocap name=file.glb[:clip[:l|r]]] [--max-vram-mb 4.65]\n"
        + "      Exports a compact portable binary `.rvdtm` runtime asset (<5 MB VRAM) with 14-bone mesh, tight-cropped views, sockets & clips.\n"
        + "  tales puppet orbit vdtm-bake <char-dir> [--gpu] [--rvdtm <file.rvdtm>] [--head-rvdtm <file.rvdtm>] [--proxy <glb>] [--outfit-dir <dir>] [--head-dir <dir>]\n"
        + "      [--clip ...] [--facing all8|s|...] [--height 160] [--pitch <deg>] [--weapon <png>] [--weapon-hand l|r] [--mocap <file.glb>] [--mocap-clip <name>] [--out-dir <dir>]\n"
        + "      Bakes seamless 14-bone DQS Bone-Local VDTM sprite sheets on CPU or GPU (`--gpu` / `--rvdtm`, modular swaps, arbitrary pitch).\n"
        + "  tales puppet orbit wardrobe <wardrobe-dir> --kind outfit|head --id <id> --comfy HOST:PORT [--seed N]\n"
        + "      Runs a wardrobe outfit or head through the base body's identical orbit guide and cuts its view bank.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0)
        {
            output.Line(Usage);
            return TalesCli.Usage;
        }

        IEnumerable<string> rest = args.Skip(1);
        return args[0] switch
        {
            "status" => Status(rest, output, workingDirectory),
            "flags" => Flags(rest, output, workingDirectory),
            "build" => Build(rest, output, workingDirectory),
            "bake" => Bake(rest, output, workingDirectory),
            "heal" => Heal(rest, output, workingDirectory),
            "measure" => Measure(rest, output, workingDirectory),
            "export-sheet" => ExportSheet(rest, output, workingDirectory),
            "new" => New(ToolArgs(rest), output, workingDirectory),
            "init" => Init(ToolArgs(rest), output, workingDirectory),
            "pick" => PassThrough("pick", ToolArgs(rest), output, workingDirectory, BuildTimeoutMs),
            "generate" => PassThrough("generate", ToolArgs(rest), output, workingDirectory, GenerateTimeoutMs),
            "drafts" => PassThrough("drafts", ToolArgs(rest), output, workingDirectory, BuildTimeoutMs),
            "rebuild" => Rebuild(rest, output, workingDirectory),
            "seethrough" => PassThrough("seethrough", ToolArgs(rest), output, workingDirectory, GenerateTimeoutMs),
            "backfill" => PassThrough("backfill", ToolArgs(rest), output, workingDirectory, BuildTimeoutMs),
            "wardrobe" => Wardrobe(ToolArgs(rest), output, workingDirectory),
            "orbit" => Orbit(ToolArgs(rest), output, workingDirectory),
            _ => output.UsageError($"Unknown puppet command '{args[0]}'. Puppet commands are new, generate, drafts, pick, init, rebuild, seethrough, backfill, status, flags, measure, build, bake, heal, export-sheet, wardrobe and orbit.\n{Usage}"),
        };
    }

    private static int Status(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--puppets"], []);
        if (error is null && parsed.Positionals.Count > 1)
        {
            error = "Usage: tales puppet status [<workspace-or-char>] [--puppets <dir>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string? explicitDir = parsed.Single("--puppets") is string p ? Path.GetFullPath(p, workingDirectory) : null;
        string target = parsed.Positionals.Count == 1
            ? Path.GetFullPath(parsed.Positionals[0], workingDirectory)
            : explicitDir ?? workingDirectory;
        List<string> workspaces = PuppetBridge.DiscoverWorkspaces(target, explicitDir ?? (parsed.Positionals.Count == 1 ? target : null));
        string? exe = PuppetBridge.FindExecutable(target);

        List<PuppetBridge.PuppetCharacterSummary> characters = [];
        foreach (string ws in workspaces)
        {
            foreach (string charDir in PuppetBridge.ListCharacterDirs(ws))
            {
                characters.Add(PuppetBridge.ReadCharacterSummary(charDir));
            }
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = true,
                available = exe is not null,
                executable = exe,
                workspaces,
                characterCount = characters.Count,
                openFlagCount = characters.Sum(c => c.OpenFlags),
                characters,
            }, JsonOptions));
            return TalesCli.Ok;
        }

        output.Line($"puppet-studio CLI: {(exe ?? "(not found: clone it beside this repository, or set PUPPET_STUDIO to its checkout)")}");
        output.Line($"Workspaces: {(workspaces.Count == 0 ? "(none discovered)" : string.Join(", ", workspaces))}");
        if (characters.Count == 0)
        {
            output.Line("No puppet character directories found.");
            return TalesCli.Ok;
        }

        foreach (PuppetBridge.PuppetCharacterSummary c in characters)
        {
            string baked = c.BakedClips.Count == 0 ? "none" : string.Join(",", c.BakedClips);
            output.Line($"  {c.Id} ({c.Name}, {c.Archetype}) — audit:{c.AuditStatus} flags:{c.OpenFlags}/{c.TotalFlags} clm:{(c.HasClm ? "yes" : "no")} baked:[{baked}]");
        }

        return TalesCli.Ok;
    }

    private static int Flags(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--puppets"], ["--open-only"]);
        if (error is null && parsed.Positionals.Count > 1)
        {
            error = "Usage: tales puppet flags [<workspace-or-char>] [--open-only] [--puppets <dir>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        bool openOnly = parsed.Has("--open-only");
        string? explicitDir = parsed.Single("--puppets") is string p ? Path.GetFullPath(p, workingDirectory) : null;
        string target = parsed.Positionals.Count == 1
            ? Path.GetFullPath(parsed.Positionals[0], workingDirectory)
            : explicitDir ?? workingDirectory;
        List<string> workspaces = PuppetBridge.DiscoverWorkspaces(target, explicitDir ?? (parsed.Positionals.Count == 1 ? target : null));

        List<PuppetBridge.PuppetFlag> flags = [];
        foreach (string ws in workspaces)
        {
            flags.AddRange(PuppetBridge.ReadFlags(ws, openOnly));
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = true,
                workspaces,
                openOnly,
                count = flags.Count,
                openCount = flags.Count(f => !f.Resolved),
                flags,
            }, JsonOptions));
            return TalesCli.Ok;
        }

        if (flags.Count == 0)
        {
            output.Line(openOnly ? "No open puppet review flags." : "No puppet review flags.");
            return TalesCli.Ok;
        }

        foreach (PuppetBridge.PuppetFlag f in flags)
        {
            string state = f.Resolved ? "resolved" : "open";
            string part = string.IsNullOrEmpty(f.Part) ? "" : $" part:{f.Part}";
            string bbox = f.BboxPx is { Length: 4 } ? $" bbox:[{string.Join(',', f.BboxPx)}]" : "";
            output.Line($"  [{state}] {f.CharacterId} {f.Id} ({f.Animation}@{f.Frame} {f.Tag}{part}{bbox})");
            if (!string.IsNullOrWhiteSpace(f.Note))
            {
                output.Line($"      note: {f.Note}");
            }

            if (!string.IsNullOrWhiteSpace(f.CropPath))
            {
                output.Line($"      crop: {f.CropPath}");
            }
        }

        return TalesCli.Ok;
    }

    private static int Build(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--animation"], ["--bake", "--frames"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales puppet build <char-dir> [--bake] [--frames] [--animation <clip>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string charDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        if (!TryRequireExecutable(charDir, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = ["build", charDir];
        if (parsed.Has("--bake"))
        {
            toolArgs.Add("--bake");
        }

        if (parsed.Has("--frames"))
        {
            toolArgs.Add("--frames");
        }

        if (parsed.Single("--animation") is string anim)
        {
            toolArgs.Add("--animation");
            toolArgs.Add(anim);
        }

        return EmitToolResult("build", charDir, PuppetBridge.RunTool(exe!, toolArgs, charDir), output);
    }

    private static int Bake(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--animation", "--scale"], ["--pot", "--frames"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales puppet bake <char-dir> [--animation <clip>] [--scale <n>] [--pot] [--frames] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string charDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        if (!TryRequireExecutable(charDir, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = ["bake", charDir];
        if (parsed.Single("--animation") is string anim)
        {
            toolArgs.Add("--animation");
            toolArgs.Add(anim);
        }

        if (parsed.Single("--scale") is string scale)
        {
            toolArgs.Add("--scale");
            toolArgs.Add(scale);
        }

        if (parsed.Has("--pot"))
        {
            toolArgs.Add("--pot");
        }

        if (parsed.Has("--frames"))
        {
            toolArgs.Add("--frames");
        }

        return EmitToolResult("bake", charDir, PuppetBridge.RunTool(exe!, toolArgs, charDir), output);
    }

    private static int Heal(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, [], ["--no-bake"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales puppet heal <char-dir> [--no-bake] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string charDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        if (!TryRequireExecutable(charDir, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = ["heal", charDir];
        if (parsed.Has("--no-bake"))
        {
            toolArgs.Add("--no-bake");
        }

        return EmitToolResult("heal", charDir, PuppetBridge.RunTool(exe!, toolArgs, charDir), output);
    }

    private static int Measure(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--floor"], ["--keep-labels"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales puppet measure <char-dir> [--floor <score>] [--keep-labels] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string charDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        if (!TryRequireExecutable(charDir, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = ["measure", charDir];
        if (parsed.Single("--floor") is string floor)
        {
            toolArgs.AddRange(["--floor", floor]);
        }

        if (parsed.Has("--keep-labels"))
        {
            toolArgs.Add("--keep-labels");
        }

        return EmitToolResult("measure", charDir, PuppetBridge.RunTool(exe!, toolArgs, charDir), output);
    }

    // Generation talks to a GPU host and builds rigs: allow it far longer than a single bake.
    private const int GenerateTimeoutMs = 3_600_000;
    private const int BuildTimeoutMs = 900_000;

    private static int New(List<string> args, Output output, string workingDirectory)
    {
        List<string> positionals = args.TakeWhile(arg => !arg.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (positionals.Count != 2 || !File.Exists(Path.Combine(Path.GetFullPath(positionals[0], workingDirectory), "module.json")))
        {
            return output.UsageError("Usage: tales puppet new <module-dir> <id> --template <id> --style <id> --subject \"...\" (--seeds 1,2,3 | --count N) [...] --comfy HOST:PORT (<module-dir> holds module.json)");
        }

        string moduleDir = Path.GetFullPath(positionals[0], workingDirectory);
        string charDir = Path.Combine(moduleDir, "source", "puppets", positionals[1]);
        if (!TryRequireExecutable(workingDirectory, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> extraArgs = args.Skip(2).ToList();
        if (!extraArgs.Contains("--style", StringComparer.Ordinal)
            && StyleProfileReader.TryLoad(moduleDir)?.Generation?.PuppetStyle is string defaultStyle)
        {
            extraArgs.AddRange(["--style", defaultStyle]);
        }

        List<string> toolArgs = ["generate", charDir, .. extraArgs];
        return EmitToolResult("new", charDir, PuppetBridge.RunTool(exe!, toolArgs, workingDirectory, GenerateTimeoutMs), output);
    }

    /// <summary>Starts a character from non-template art (puppet-studio init); --source and --pose are resolved here.</summary>
    private static int Init(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales puppet init <char-dir> --source <painting.png> --pose <pose.json> [puppet-studio init options]; see `tales puppet --help`.");
        }

        string charDir = Path.GetFullPath(args[0], workingDirectory);
        if (!TryRequireExecutable(workingDirectory, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = ["init", charDir];
        for (int index = 1; index < args.Count; index++)
        {
            bool path = args[index - 1] is "--source" or "--pose";
            toolArgs.Add(path ? Path.GetFullPath(args[index], workingDirectory) : args[index]);
        }

        return EmitToolResult("init", charDir, PuppetBridge.RunTool(exe!, toolArgs, workingDirectory, GenerateTimeoutMs), output);
    }

    /// <summary>Runs a puppet-studio command on one character folder, passing its options through.</summary>
    private static int PassThrough(string command, List<string> args, Output output, string workingDirectory, int timeoutMs)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError($"Usage: tales puppet {command} <char-dir> [puppet-studio {command} options]; see `tales puppet --help`.");
        }

        string charDir = Path.GetFullPath(args[0], workingDirectory);
        if (!TryRequireExecutable(charDir, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = [command, charDir, .. args.Skip(1)];
        return EmitToolResult(command, charDir, PuppetBridge.RunTool(exe!, toolArgs, charDir, timeoutMs), output);
    }

    /// <summary>Arguments for a puppet-studio command: tales' own --json chooses how the result is printed and isn't passed on.</summary>
    private static List<string> ToolArgs(IEnumerable<string> args) => args.Where(arg => arg != "--json").ToList();

    /// <summary>Runs a puppet-studio wardrobe command (new, outfit, head, build, bake), passing its options through.</summary>
    private static int Wardrobe(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count < 2 || args[0] is not ("new" or "outfit" or "head" or "build" or "bake") || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales puppet wardrobe new|outfit|head|build|bake <wardrobe-dir> [options]; see `tales puppet --help`.");
        }

        string wardrobeDir = Path.GetFullPath(args[1], workingDirectory);
        if (!TryRequireExecutable(workingDirectory, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        // Folder arguments (the wardrobe, paired wardrobes, --base) are resolved here, so the tool can run anywhere.
        List<string> toolArgs = ["wardrobe", args[0]];
        for (int index = 1; index < args.Count; index++)
        {
            bool folder = !args[index].StartsWith("--", StringComparison.Ordinal) && (index == 1 || args[index - 1] == "--base" || !args[index - 1].StartsWith("--", StringComparison.Ordinal));
            toolArgs.Add(folder ? Path.GetFullPath(args[index], workingDirectory) : args[index]);
        }

        int timeout = args[0] is "outfit" or "head" ? GenerateTimeoutMs : BuildTimeoutMs;
        return EmitToolResult($"wardrobe {args[0]}", wardrobeDir, PuppetBridge.RunTool(exe!, toolArgs, workingDirectory, timeout), output);
    }

    /// <summary>The puppet-studio orbit commands <c>tales puppet orbit</c> runs. Its <c>vdtm-view</c> is a viewer that serves until stopped, so run that with <c>puppet-studio</c> itself.</summary>
    internal static readonly string[] OrbitCommands = ["guide", "run", "bank", "interp", "build", "bake", "wardrobe", "vdtm-proxy", "vdtm-face", "vdtm-export", "vdtm-engine", "vdtm-bake"];

    /// <summary>Runs a puppet-studio orbit command, resolving path flags here.</summary>
    private static int Orbit(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count < 2 || !OrbitCommands.Contains(args[0]) || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError($"Usage: tales puppet orbit {string.Join('|', OrbitCommands)} <char-or-wardrobe-dir> [options]; see `tales puppet --help`.");
        }

        string targetDir = Path.GetFullPath(args[1], workingDirectory);
        if (!TryRequireExecutable(workingDirectory, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<string> toolArgs = ["orbit", args[0], targetDir];
        for (int index = 2; index < args.Count; index++)
        {
            string prev = args[index - 1];
            string raw = args[index];
            if (prev is "--source" or "--back" or "--guide-from" or "--outfit-bank" or "--head-bank" or "--outfit-dir" or "--head-dir" or "--weapon" or "--proxy" or "--out" or "--rvdtm" or "--head-rvdtm" or "--out-dir" or "--preview-mp4")
            {
                toolArgs.Add(Path.GetFullPath(raw, workingDirectory));
            }
            else if (prev is "--outfit" or "--head" && raw.IndexOf('=') is int eq && eq > 0)
            {
                toolArgs.Add($"{raw[..eq]}={Path.GetFullPath(raw[(eq + 1)..], workingDirectory)}");
            }
            else if (prev == "--mocap")
            {
                if (raw.IndexOf('=') is int meq && meq > 0)
                {
                    string name = raw[..meq];
                    string[] specParts = raw[(meq + 1)..].Split(':');
                    specParts[0] = Path.GetFullPath(specParts[0], workingDirectory);
                    toolArgs.Add($"{name}={string.Join(':', specParts)}");
                }
                else
                {
                    toolArgs.Add(Path.GetFullPath(raw, workingDirectory));
                }
            }
            else
            {
                toolArgs.Add(raw);
            }
        }

        int timeout = args[0] is "run" or "wardrobe" or "vdtm-proxy" or "vdtm-face" ? GenerateTimeoutMs : BuildTimeoutMs;
        return EmitToolResult($"orbit {args[0]}", targetDir, PuppetBridge.RunTool(exe!, toolArgs, workingDirectory, timeout), output);
    }

    private static int Rebuild(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, [], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales puppet rebuild <char-dir | folder of char-dirs> [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string target = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        bool Rebuildable(string dir) => File.Exists(Path.Combine(dir, "generation.json")) || PuppetBridge.IsWardrobeDir(dir);

        // Characters first: a wardrobe is cut from its base character's painting and labels.
        List<string> characters = Rebuildable(target)
            ? [target]
            : Directory.Exists(target)
                ? Directory.GetDirectories(target).Where(Rebuildable)
                    .OrderBy(dir => PuppetBridge.IsWardrobeDir(dir)).ThenBy(dir => dir, StringComparer.Ordinal).ToList()
                : [];
        if (characters.Count == 0)
        {
            return output.UsageError($"'{target}' is not a generated character (generation.json), a wardrobe (wardrobe.json) or a folder of them.");
        }

        if (!TryRequireExecutable(target, output, out string? exe))
        {
            return TalesCli.Invalid;
        }

        List<RebuildRow> results = [];
        foreach (string charDir in characters)
        {
            List<string> rebuild = PuppetBridge.IsWardrobeDir(charDir) ? ["wardrobe", "build", charDir] : ["rebuild", charDir];
            PuppetBridge.PuppetToolResult built = PuppetBridge.RunTool(exe!, rebuild, charDir, BuildTimeoutMs);
            string? status = built.Json?["status"]?.GetValue<string>();
            string[] warnings = built.Json?["assertions"]?["warnings"] is JsonArray found
                ? found.Select(w => w!.GetValue<string>().Split(':')[0]).ToArray()
                : [];
            string? exported = null;
            string? failure = built.Ok ? null : (built.Stderr.Trim() is { Length: > 0 } err ? err : "puppet-studio rebuild failed");
            if (built.Ok && PuppetBridge.LoadExportRecord(charDir) is PuppetBridge.ExportSheetOptions recorded)
            {
                try
                {
                    exported = PuppetBridge.ExportSheet(recorded with { Rebake = true }).AssetId;
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    failure = ex.Message;
                }
            }

            results.Add(new RebuildRow(Path.GetFileName(charDir), status, warnings, exported, failure));
        }

        bool ok = results.All(row => row.Error is null);
        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new { ok, characters = results }, JsonOptions));
        }
        else
        {
            foreach (RebuildRow row in results)
            {
                string line = $"{row.Character}: audit {row.Status ?? "?"}";
                if (row.Warnings.Length > 0)
                {
                    line += $" ({string.Join(", ", row.Warnings)})";
                }

                line += row.Exported is null ? ", not exported (no tales-export.json)" : $", exported {row.Exported}";
                output.Line(row.Error is null ? line : $"{line}; error: {row.Error}");
            }
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    /// <summary>
    /// Which way a rig's sheet faces when export-sheet is not told: from character.json "facing"
    /// (puppet-studio's view templates set it). A figure facing the viewer is exported as facing
    /// left, so first-person combat, which turns foes to face left, never mirrors it.
    /// </summary>
    private static string FacesOf(string charDir)
    {
        string path = Path.Combine(charDir, "character.json");
        if (!File.Exists(path))
        {
            return "right";
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        string? facing = doc.RootElement.TryGetProperty("facing", out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
        return facing is "left" or "viewer" ? "left" : "right";
    }

    private sealed record RebuildRow(string Character, string? Status, string[] Warnings, string? Exported, string? Error);

    private static int ExportSheet(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--module", "--id", "--clips", "--height", "--world-height", "--faces", "--sampling", "--file", "--defs", "--wear"],
            ["--rebake", "--puppet"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales puppet export-sheet <char-dir> --module <module-dir> [--id <asset-id>] [--clips idle,attack,recoil:hit] [--height <px>] [--world-height <cells>] [--faces left|right] [--sampling linear|nearest] [--file <rel.png>] [--defs <rel.json>] [--rebake] [--puppet] [--wear outfit=<choice>,head=<choice>] [--json]";
        }

        string? moduleArg = parsed.Single("--module");
        if (error is null && string.IsNullOrWhiteSpace(moduleArg))
        {
            error = "--module <module-dir> is required.";
        }

        StyleProfile? moduleStyle = error is null && !string.IsNullOrWhiteSpace(moduleArg)
            ? StyleProfileReader.TryLoad(Path.GetFullPath(moduleArg, workingDirectory))
            : null;

        int? targetHeight = moduleStyle?.TexelDensity?.FigurePx ?? 160;
        if (error is null && parsed.Single("--height") is string hText)
        {
            if (!int.TryParse(hText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hVal) || hVal < 0)
            {
                error = $"--height '{hText}' must be a nonnegative integer (0 keeps native tight-union pixels).";
            }
            else
            {
                targetHeight = hVal == 0 ? null : hVal;
            }
        }

        double worldHeight = 1.0;
        if (error is null && parsed.Single("--world-height") is string whText)
        {
            if (!double.TryParse(whText, NumberStyles.Float, CultureInfo.InvariantCulture, out double whVal) || whVal <= 0)
            {
                error = $"--world-height '{whText}' must be a positive number of world cells.";
            }
            else
            {
                worldHeight = whVal;
            }
        }

        string faces = parsed.Single("--faces")
            ?? (parsed.Positionals.Count == 1 ? FacesOf(Path.GetFullPath(parsed.Positionals[0], workingDirectory)) : "right");
        if (error is null && faces is not ("left" or "right"))
        {
            error = $"--faces '{faces}' must be 'left' or 'right'.";
        }

        string sampling = parsed.Single("--sampling") ?? moduleStyle?.Sampling ?? "linear";
        if (error is null && sampling is not ("linear" or "nearest"))
        {
            error = $"--sampling '{sampling}' must be 'linear' or 'nearest'.";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string charDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        string moduleDir = Path.GetFullPath(moduleArg!, workingDirectory);
        List<PuppetBridge.ClipSpec> clips = PuppetBridge.ParseClipSpecs(parsed.Single("--clips"));

        try
        {
            PuppetBridge.ExportSheetResult exported = PuppetBridge.ExportSheet(new PuppetBridge.ExportSheetOptions(
                CharacterDir: charDir,
                ModuleDir: moduleDir,
                AssetId: parsed.Single("--id"),
                Clips: clips,
                TargetHeight: targetHeight,
                WorldHeight: worldHeight,
                Faces: faces,
                Sampling: sampling,
                OutputPngRelative: parsed.Single("--file"),
                DefinitionsFileRelative: parsed.Single("--defs") ?? "puppets.json",
                Rebake: parsed.Has("--rebake"),
                Puppet: parsed.Has("--puppet"),
                Wear: Wear(parsed.Single("--wear"))));

            if (output.Json)
            {
                output.Line(JsonSerializer.Serialize(new
                {
                    ok = true,
                    exported,
                }, JsonOptions));
                return TalesCli.Ok;
            }

            output.Line($"Exported puppet '{exported.AssetId}' -> {exported.PngPath}");
            output.Line($"  Grid: {exported.Columns}x{exported.Rows} ({exported.FrameCount} frames @ {exported.FrameWidth}x{exported.FrameHeight}px, {exported.Sampling})");
            output.Line($"  Anchor: [{exported.AnchorX}, {exported.AnchorY}] · faces {exported.Faces} · height {exported.WorldHeight} cells");
            output.Line($"  Clips: {string.Join(", ", exported.Clips.Select(c => $"{c.AnimationName}({c.FrameCount}f @ {c.Fps}fps{(c.Loop ? ", loop" : "")})"))}");
            if (exported.RelativePuppetPath is string puppet)
            {
                output.Line($"  Puppet: {puppet}");
            }

            output.Line($"  Definition upserted in: {exported.DefinitionsPath}");
            return TalesCli.Ok;
        }
        catch (Exception ex)
        {
            if (output.Json)
            {
                output.Line(JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOptions));
            }
            else
            {
                output.Line($"error: {ex.Message}");
            }

            return TalesCli.Invalid;
        }
    }

    /// <summary>"outfit=plate,head=braided" as wardrobe choices, or null.</summary>
    private static Dictionary<string, string>? Wear(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        Dictionary<string, string> wear = [];
        foreach (string pair in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            wear[equals < 0 ? pair : pair[..equals]] = equals < 0 ? "" : pair[(equals + 1)..];
        }

        return wear;
    }

    private static bool TryRequireExecutable(string startDir, Output output, out string? exe)
    {
        exe = PuppetBridge.FindExecutable(startDir);
        if (exe is not null)
        {
            return true;
        }

        const string msg = "puppet-studio was not found. Clone it beside this repository (../puppet-studio), set PUPPET_STUDIO to its checkout (or PUPPET_STUDIO_BIN to bin/puppet-studio), or put it on PATH.";
        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new { ok = false, available = false, error = msg }, JsonOptions));
        }
        else
        {
            output.Line($"error: {msg}");
        }

        return false;
    }

    private static int EmitToolResult(string command, string charDir, PuppetBridge.PuppetToolResult result, Output output)
    {
        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = result.Ok,
                command,
                characterDir = charDir,
                exitCode = result.ExitCode,
                result = result.Json,
                stderr = string.IsNullOrWhiteSpace(result.Stderr) ? null : result.Stderr.Trim(),
            }, JsonOptions));
            return result.Ok ? TalesCli.Ok : TalesCli.Invalid;
        }

        if (!string.IsNullOrWhiteSpace(result.Stdout))
        {
            output.Line(result.Stdout.TrimEnd());
        }

        if (!result.Ok && !string.IsNullOrWhiteSpace(result.Stderr))
        {
            output.Line(result.Stderr.TrimEnd());
        }

        return result.Ok ? TalesCli.Ok : TalesCli.Invalid;
    }
}
