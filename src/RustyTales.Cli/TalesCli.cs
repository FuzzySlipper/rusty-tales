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

        if (CommandHelp.Asked(args))
        {
            return CommandHelp.Print(args, printer);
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
}
