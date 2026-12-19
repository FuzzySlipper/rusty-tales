using Rusty.Engine.Testing;
using Rusty.Engine;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>Loads module sets for commands, with the Engine content service for installed containers.</summary>
internal static class ModuleSets
{
    /// <param name="path">A module directory or an installed <c>.rpak</c>.</param>
    /// <param name="domains">The registered domains the invocation runs with (<c>TalesCli.Run</c>'s), whose types, kinds and steps the modules may use.</param>
    /// <param name="extensions">Extension module IDs to add to the set (<c>--extension</c>).</param>
    public static ModuleSet Load(string path, IReadOnlyList<string> searchDirectories, DomainRegistry domains, IReadOnlyList<string>? extensions = null, IReadOnlyList<SavedModule>? saved = null)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine => ModuleLoader.Load(path, searchDirectories, new CliContainerOpener(engine.Content), extensions, saved, domains));
    }

    /// <summary>
    /// Loads a module set, first typechecking and compiling the scripts of its
    /// loose modules (see <see cref="Scripts.ScriptCompiler"/>), so what loads
    /// is the JavaScript of the TypeScript on disk. Compiler errors stand in
    /// for the "not compiled" ones they explain.
    /// </summary>
    public static ModuleSet LoadCompiled(string path, IReadOnlyList<string> searchDirectories, DomainRegistry domains, IReadOnlyList<string>? extensions = null)
    {
        ModuleSet set = Load(path, searchDirectories, domains, extensions);
        (bool ran, List<ModuleDiagnostic> problems) = Scripts.ScriptCompiler.Compile(set, domains);
        if (problems.Count > 0)
        {
            return set.WithDiagnostics([.. set.Diagnostics.Where(diagnostic => diagnostic.Rule is not ("script.not-compiled" or "script.stale")), .. problems]);
        }

        return ran ? Load(path, searchDirectories, domains, extensions) : set;
    }

    /// <summary>Compiles the scripts of the workspace's authoring modules before they are staged and packed; the problems found.</summary>
    public static List<ModuleDiagnostic> CompileWorkspaceScripts(Workspace workspace, DomainRegistry domains)
    {
        List<ModuleDiagnostic> problems = [];
        IReadOnlyList<string> authored = workspace.Authoring?.ModuleDirectories ?? [];
        List<string> searchDirectories = [.. workspace.ModuleDirectories, .. authored];
        foreach (string module in authored)
        {
            if (ManifestReader.Read(module, [])?.Scripts is not null)
            {
                ModuleSet set = LoadCompiled(module, searchDirectories, domains);
                problems.AddRange(set.Diagnostics.Where(diagnostic => diagnostic.Rule.StartsWith("script.", StringComparison.Ordinal)));
            }
        }

        return problems;
    }

    /// <summary>Builds an authoring workspace with the same Engine content service the CLI uses for module loads.</summary>
    public static WorkspaceBuildResult BuildWorkspace(Workspace workspace, DomainRegistry domains)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine => WorkspaceBuilder.Build(workspace, new CliContainerOpener(engine.Content), domains));
    }

    /// <summary>
    /// Repacks the workspace's changed modules into <paramref name="packed"/>
    /// with the code and packer the desktop Game uses for <c>TALES_WORKSPACES</c>
    /// (<see cref="WorkspacePacking"/>), so both give the same containers and notes.
    /// </summary>
    public static void PackWorkspace(Workspace workspace, DomainRegistry domains, string packed, List<string> notes)
    {
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            WorkspacePacking.Prepare(
                workspace,
                new CliContainerOpener(engine.Content),
                domains,
                (staged, target) => ProductContentBundle.PackContainer(engine.Content, staged, target, false),
                PackBuild,
                notes,
                packed);
            return 0;
        });
    }

    /// <summary>The CLI build packing, which a new build repacks everything for.</summary>
    private static readonly string PackBuild =
        $"{typeof(ModuleSets).Assembly.ManifestModule.ModuleVersionId:N}{typeof(WorkspaceBuilder).Assembly.ManifestModule.ModuleVersionId:N}";

    /// <summary>The extension IDs given with <c>--extension</c>, which may repeat or list several: <c>--extension a,b</c>.</summary>
    public static IReadOnlyList<string> Extensions(Arguments parsed)
    {
        return parsed.All("--extension")
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
    }
}
