using System.Diagnostics;
using RustyTales.Core.Authoring;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

internal sealed record WorkspaceExport(ModuleManifest Module, string Container);

/// <summary><c>tales workspace</c>: create and discover an authoring workspace.</summary>
internal static class WorkspaceCommand
{
    public const string Usage = """
        Usage: tales workspace new <dir> [--kit <id>] [--id <campaign-id>] [--title <title>]
               tales workspace inspect [<path>]
               tales workspace build [<path>]
               tales workspace export [<path>] [--web <dir> [--page <page>] [--start <campaign>]]
               tales workspace install [<path>]
               tales workspace pack [<path>] [--out <dir>]
               tales workspace launch [<path>]
               tales workspace pair [<path>] [--commit <sha>] [--repository <url>]
        """;

    /// <summary>Its options, before or after the subcommand: the first operand is the subcommand, the second the path.</summary>
    public static readonly CommandOptions Options = new(["--kit", "--id", "--title", "--commit", "--repository", "--out", "--web", "--page", "--start"], []);

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, Options);
        if (error is null && parsed.Positionals.Count == 0)
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string command = parsed.Positionals[0];
        if (command != "new" && (parsed.Single("--kit") is not null || parsed.Single("--id") is not null || parsed.Single("--title") is not null))
        {
            return output.UsageError($"--kit, --id and --title only apply to `tales workspace new`.");
        }

        if (command != "pack" && parsed.Single("--out") is not null)
        {
            return output.UsageError("--out only applies to `tales workspace pack`.");
        }

        if (command != "pair" && (parsed.Single("--commit") is not null || parsed.Single("--repository") is not null))
        {
            return output.UsageError("--commit and --repository only apply to `tales workspace pair`.");
        }

        if (command != "export" && parsed.Single("--web") is not null)
        {
            return output.UsageError("--web only applies to `tales workspace export`.");
        }

        if (parsed.Single("--web") is null && (parsed.Single("--page") is not null || parsed.Single("--start") is not null))
        {
            return output.UsageError("--page and --start only apply to `tales workspace export --web <dir>`.");
        }

        return command switch
        {
            "new" => New(parsed, output, workingDirectory),
            "inspect" => Inspect(parsed.Positionals.Skip(1), output, workingDirectory),
            "build" => Build(parsed.Positionals.Skip(1), output, workingDirectory, domains),
            "export" => Export(parsed, output, workingDirectory, domains, install: false),
            "install" => Export(parsed, output, workingDirectory, domains, install: true),
            "launch" => Launch(parsed.Positionals.Skip(1), output, workingDirectory),
            "pack" => Pack(parsed, output, workingDirectory, domains),
            "pair" => Pair(parsed, output, workingDirectory),
            _ => output.UsageError($"Unknown workspace command '{command}'. Use new, inspect, build, export, install, pack, launch or pair."),
        };
    }

    private static int New(Arguments parsed, Output output, string workingDirectory)
    {
        string[] values = parsed.Positionals.Skip(1).ToArray();
        if (values.Length != 1)
        {
            return output.UsageError("Usage: tales workspace new <dir> [--kit <id>] [--id <campaign-id>] [--title <title>]");
        }

        string? kitId = parsed.Single("--kit");
        string? campaignId = parsed.Single("--id");
        string? title = parsed.Single("--title");
        if (kitId is null && (campaignId is not null || title is not null))
        {
            return output.UsageError("--id and --title require --kit <id>. Run `tales schema kits` to list available genre kits.");
        }

        List<ModuleDiagnostic> diagnostics = [];
        Workspace? workspace = WorkspaceScaffold.Create(Path.GetFullPath(values[0], workingDirectory), diagnostics, kitId, campaignId, title);
        return output.WorkspaceCreated(workspace, diagnostics, kitId is null ? null : GenreKits.Find(kitId));
    }

    /// <summary>
    /// Records in the workspace's <c>tales.json</c> the Tales commit it builds
    /// against (this CLI's own, unless <c>--commit</c> says), and writes the
    /// <c>tales.mjs</c> driver that builds and runs the workspace on it.
    /// </summary>
    private static int Pair(Arguments parsed, Output output, string workingDirectory)
    {
        string[] values = parsed.Positionals.Skip(1).ToArray();
        if (values.Length > 1)
        {
            return output.UsageError("Usage: tales workspace pair [<path>] [--commit <sha>] [--repository <url>]");
        }

        string? commit = parsed.Single("--commit") ?? TalesBuild.Commit;
        string? repository = parsed.Single("--repository") ?? TalesBuild.Repository;
        if (commit is null || repository is null)
        {
            return output.UsageError("This tales wasn't built from a git checkout, so it can't tell which Tales to record: pass --commit <sha> and --repository <url>.");
        }

        if (!TalesPairing.IsCommit(commit))
        {
            return output.UsageError($"'{commit}' is not a full 40-character lowercase commit ID.");
        }

        List<ModuleDiagnostic> diagnostics = [];
        string path = values.Length == 0 ? workingDirectory : Path.GetFullPath(values[0], workingDirectory);
        Workspace? workspace = Workspace.Find(path, diagnostics);
        if (workspace is null || diagnostics.Count > 0)
        {
            return output.WorkspacePaired(null, null, diagnostics);
        }

        TalesPairing pairing = new(repository, commit);
        WorkspacePairing.Write(workspace, pairing);
        return output.WorkspacePaired(workspace, pairing, diagnostics);
    }

    /// <summary>
    /// Repacks the workspace's changed modules for a browser page, with what
    /// the desktop Game does for <c>TALES_WORKSPACES</c>: into <c>--out</c>
    /// (default <c>.tales/page/</c>), a folder of the page's site, with
    /// <c>workspace.json</c> listing the containers and the notes, with the
    /// packed modules in its <c>tales.json</c> module folders (such as
    /// <c>deps/</c>) copied beside them as its dependencies. The page
    /// installs them and refreshes with <c>talesWorkspace.reload()</c>.
    /// Scripts are compiled first; a script or module with errors keeps its
    /// last packed copy.
    /// </summary>
    private static int Pack(Arguments parsed, Output output, string workingDirectory, DomainRegistry domains)
    {
        string[] values = parsed.Positionals.Skip(1).ToArray();
        if (values.Length > 1)
        {
            return output.UsageError("Usage: tales workspace pack [<path>] [--out <dir>]");
        }

        List<ModuleDiagnostic> diagnostics = [];
        string path = values.Length == 0 ? workingDirectory : Path.GetFullPath(values[0], workingDirectory);
        Workspace? workspace = Workspace.Find(path, diagnostics);
        if (workspace is null || diagnostics.Count > 0)
        {
            return output.Problems(diagnostics);
        }

        string packed = parsed.Single("--out") is string outDirectory
            ? Path.GetFullPath(outDirectory, workingDirectory)
            : Path.Combine(workspace.RootDirectory, ".tales", "page");
        Workspace authoring = workspace.WithInferredAuthoring() ?? workspace;
        List<string> foreign = Directory.Exists(packed) ? WorkspacePacking.Foreign(packed, authoring.RootDirectory) : [];
        if (foreign.Count > 0)
        {
            return output.Problems([new ModuleDiagnostic(
                "workspace.pack.foreign",
                $"{packed} holds containers this workspace didn't pack there ({string.Join(", ", foreign)}), which packing could replace. Give --out a folder of its own, such as <page>/workspace beside a page's product.rpak.",
                File: packed)]);
        }

        List<string> notes = [];
        List<ModuleDiagnostic> scriptProblems = ModuleSets.CompileWorkspaceScripts(workspace, domains);
        if (scriptProblems.Count > 0)
        {
            notes.Add($"Workspace {workspace.RootDirectory} has script errors (their modules keep their last compiled scripts): {scriptProblems[0].Message}{(scriptProblems.Count > 1 ? $" (and {scriptProblems.Count - 1} more)" : "")} Run `tales workspace build {workspace.RootDirectory}` for every error.");
        }

        Directory.CreateDirectory(packed);
        ModuleSets.PackWorkspace(workspace, domains, packed, notes);
        List<string> containers = WorkspacePacking.Packed(packed, authoring.RootDirectory);
        List<string> dependencies = ModuleSets.CarryRequired(workspace, packed, notes);
        PageWorkspace.Write(packed, new PageWorkspaceList(containers, notes, Dependencies: dependencies, Workspace: authoring.RootDirectory));
        return output.WorkspacePacked(workspace, packed, containers, dependencies, notes);
    }

    /// <summary>
    /// Starts the desktop player of the Tales release this <c>tales</c> comes
    /// from on the workspace (<c>TALES_WORKSPACES</c>): its title screen lists
    /// the workspace's campaigns, played from source, repacked when they change.
    /// </summary>
    private static int Launch(IEnumerable<string> positionals, Output output, string workingDirectory)
    {
        string[] values = positionals.ToArray();
        if (values.Length > 1)
        {
            return output.UsageError("Usage: tales workspace launch [<path>]");
        }

        string? launcher = TalesRelease.Launcher;
        if (launcher is null)
        {
            return output.UsageError("`tales workspace launch` starts the desktop player of the Tales release this tales runs from, and this tales is a source build. From the Tales checkout, run `TALES_WORKSPACES=<workspace> rusty dev` instead.");
        }

        List<ModuleDiagnostic> diagnostics = [];
        string path = values.Length == 0 ? workingDirectory : Path.GetFullPath(values[0], workingDirectory);
        Workspace? workspace = Workspace.Find(path, diagnostics);
        if (workspace is null || diagnostics.Count > 0)
        {
            return output.Problems(diagnostics);
        }

        ProcessStartInfo start = new(launcher) { UseShellExecute = false };
        start.Environment["TALES_WORKSPACES"] = workspace.RootDirectory;
        using Process player = Process.Start(start)!;
        player.WaitForExit();
        return player.ExitCode;
    }

    /// <summary>
    /// A Tales release refuses to build, pack or play a workspace that pins a
    /// different release: its compiler, packer and player would be the wrong
    /// ones, and it would stamp its own version into compiled scripts. The
    /// <c>tales</c> launcher picks the pinned release, so this only happens
    /// when a release's own <c>tales</c> is run directly. A source build
    /// (<c>TALES_SOURCE</c>, contributors) builds any workspace.
    /// </summary>
    private static int Inspect(IEnumerable<string> positionals, Output output, string workingDirectory)
    {
        string[] values = positionals.ToArray();
        if (values.Length > 1)
        {
            return output.UsageError("Usage: tales workspace inspect [<path>]");
        }

        List<ModuleDiagnostic> diagnostics = [];
        string path = values.Length == 0 ? workingDirectory : Path.GetFullPath(values[0], workingDirectory);
        WorkspaceInspection? inspection = WorkspaceInspector.Read(path, diagnostics);
        return output.WorkspaceInspected(inspection, diagnostics);
    }

    private static int Build(IEnumerable<string> positionals, Output output, string workingDirectory, DomainRegistry domains)
    {
        string[] values = positionals.ToArray();
        if (values.Length > 1)
        {
            return output.UsageError("Usage: tales workspace build [<path>]");
        }

        List<ModuleDiagnostic> diagnostics = [];
        string path = values.Length == 0 ? workingDirectory : Path.GetFullPath(values[0], workingDirectory);
        Workspace? workspace = Workspace.Find(path, diagnostics);
        if (workspace is null || diagnostics.Count > 0)
        {
            return output.WorkspaceBuilt(null, diagnostics);
        }

        diagnostics.AddRange(ModuleSets.CompileWorkspaceScripts(workspace, domains));
        if (diagnostics.Count > 0)
        {
            return output.WorkspaceBuilt(null, diagnostics);
        }

        WorkspaceBuildResult result = ModuleSets.BuildWorkspace(workspace, domains);
        return output.WorkspaceBuilt(result, diagnostics);
    }

    /// <summary>
    /// Builds the workspace and packs each staged module: into its exports
    /// directory, or with <paramref name="install"/> into the Game's module
    /// library, replacing the same versions installed before. With
    /// <c>--web &lt;dir&gt;</c>, also writes a browser page that plays them
    /// (<see cref="WebExport"/>).
    /// </summary>
    private static int Export(Arguments parsed, Output output, string workingDirectory, DomainRegistry domains, bool install)
    {
        string step = install ? "install" : "export";
        string[] values = parsed.Positionals.Skip(1).ToArray();
        if (values.Length > 1)
        {
            return output.UsageError(install ? "Usage: tales workspace install [<path>]" : "Usage: tales workspace export [<path>] [--web <dir> [--page <page>] [--start <campaign>]]");
        }

        List<ModuleDiagnostic> diagnostics = [];
        string path = values.Length == 0 ? workingDirectory : Path.GetFullPath(values[0], workingDirectory);
        Workspace? workspace = Workspace.Find(path, diagnostics);
        if (workspace is null || diagnostics.Count > 0)
        {
            return output.WorkspaceExported(null, [], diagnostics, step);
        }

        // Before anything is built or cleared: the build empties the staging and exports folders, so a site or page there would go with them.
        string? webTarget = parsed.Single("--web") is string web ? Path.GetFullPath(web, workingDirectory) : null;
        string? webPage = parsed.Single("--page") is string page ? Path.GetFullPath(page, workingDirectory) : null;
        if (webTarget is not null && !WebExport.CheckPlaces(webTarget, webPage, workspace, diagnostics))
        {
            return output.WorkspaceExported(null, [], diagnostics, step);
        }

        diagnostics.AddRange(ModuleSets.CompileWorkspaceScripts(workspace, domains));
        if (diagnostics.Count > 0)
        {
            return output.WorkspaceExported(null, [], diagnostics, step);
        }

        WorkspaceBuildResult result = ModuleSets.BuildWorkspace(workspace, domains);
        if (!result.IsValid)
        {
            return output.WorkspaceExported(result, [], diagnostics, step);
        }

        AuthoringWorkspace authoring = workspace.Authoring!;
        string directory = install ? InstalledModules.DefaultDirectory() : authoring.ExportsDirectory;
        bool ready = install
            ? PrepareLibrary(directory, workspace.ManifestPath, diagnostics)
            : PrepareExportRoot(directory, workspace.ManifestPath, diagnostics);
        if (!ready)
        {
            return output.WorkspaceExported(result, [], diagnostics, step);
        }

        List<WorkspaceExport> exports = [];
        foreach (WorkspaceBuiltModule module in result.Modules)
        {
            string target = Path.Combine(
                directory,
                InstalledModules.FileName(module.Manifest.Id, module.Manifest.Version));
            string? failure = ContentPacker.Pack(module.StagedDirectory, target);
            if (failure is not null)
            {
                diagnostics.Add(new ModuleDiagnostic(
                    $"workspace.{step}.pack",
                    failure,
                    module.Manifest.Id,
                    target,
                    "$.authoring.exports"));
                continue;
            }

            exports.Add(new WorkspaceExport(module.Manifest, target));
        }

        WebExported? webExported = null;
        if (diagnostics.Count == 0 && webTarget is not null)
        {
            webExported = WebExport.Write(
                workspace,
                result,
                exports,
                webPage,
                webTarget,
                parsed.Single("--start"),
                domains,
                diagnostics);
        }

        return output.WorkspaceExported(result, exports, diagnostics, step, webExported);
    }

    private static bool PrepareLibrary(string library, string manifestPath, List<ModuleDiagnostic> diagnostics)
    {
        try
        {
            Directory.CreateDirectory(library);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "workspace.install.output",
                $"Can't create the module library {library}: {exception.Message} Fix its permissions, or set TALES_MODULE_LIBRARY to another directory.",
                File: manifestPath));
            return false;
        }
    }

    private static bool PrepareExportRoot(string exports, string manifestPath, List<ModuleDiagnostic> diagnostics)
    {
        try
        {
            if (File.Exists(exports))
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "workspace.export.output",
                    $"The export output {exports} is a file. Move it or remove it so generated containers can be rebuilt.",
                    File: manifestPath,
                    JsonPath: "$.authoring.exports"));
                return false;
            }

            if (Directory.Exists(exports))
            {
                Directory.Delete(exports, recursive: true);
            }

            Directory.CreateDirectory(exports);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "workspace.export.output",
                $"Can't clean or create generated export directory {exports}: {exception.Message} Fix its permissions or choose another authoring.exports path.",
                File: manifestPath,
                JsonPath: "$.authoring.exports"));
            return false;
        }
    }
}
