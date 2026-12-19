using System.Security.Cryptography;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// For a browser export: every module the <paramref name="authored"/>
    /// modules load with that the site must carry, with the container it came
    /// from. A module the page's <paramref name="productContainer"/> carries
    /// built in is left out only when the copy they load is the page's file for
    /// file, so the browser draws and plays what the workspace was checked
    /// with. A module loaded from a directory can't go into the site; unless
    /// the page carries that very copy, the export says how to pack it.
    /// </summary>
    public static List<(ModuleManifest Manifest, string Container)> WebDependencies(
        string productContainer,
        IReadOnlyList<string> authored,
        IReadOnlyList<string> searchDirectories,
        DomainRegistry domains,
        List<ModuleDiagnostic> diagnostics)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine =>
        {
            using ProductContentBundle product = ProductContentBundle.OpenContainer(engine.Content, productContainer);
            CliBundleModuleSource page = new(product);
            Dictionary<string, string> builtIn = new(StringComparer.Ordinal);
            foreach (string file in page.ListFiles(null, diagnostics))
            {
                string[] parts = file.Split('/');
                if (parts is ["content", string folder, "module.json"])
                {
                    // The page's own modules, which Tales' build checked: their ID and version say which copy each is.
                    JsonNode? manifest = JsonNode.Parse(page.Read(file));
                    if (manifest?["id"]?.GetValue<string>() is string id
                        && manifest["version"]?.GetValue<string>() is string text
                        && ModuleVersion.TryParse(text, out ModuleVersion version))
                    {
                        builtIn[$"{id}@{version}"] = $"content/{folder}/";
                    }
                }
            }

            Dictionary<string, (string Path, Dictionary<string, string> Digests)> containers = new(StringComparer.Ordinal);
            RecordingOpener opener = new(new CliContainerOpener(engine.Content), containers);
            List<(ModuleManifest Manifest, string Container)> carry = [];
            HashSet<string> authoredPaths = authored.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToHashSet(StringComparer.Ordinal);
            HashSet<string> compared = new(StringComparer.Ordinal);
            foreach (string module in authored)
            {
                ModuleSet set = ModuleLoader.Load(module, searchDirectories, opener, domains: domains);
                foreach (LoadedModule loaded in set.LoadOrder)
                {
                    ModuleManifest manifest = loaded.Manifest;
                    string key = $"{manifest.Id}@{manifest.Version}";
                    bool isAuthored = manifest.Source.Identity is null
                        && authoredPaths.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(manifest.Source.Location)));
                    string where = manifest.Source.Identity ?? manifest.Source.Location;
                    if (isAuthored || !compared.Add($"{key}:{where}"))
                    {
                        continue;
                    }

                    (string Path, Dictionary<string, string> Digests)? packed =
                        manifest.Source.Identity is string identity && containers.TryGetValue(identity, out var opened) ? opened : null;
                    bool asBuilt = builtIn.TryGetValue(key, out string? pageCopy)
                        && SameFiles(page.Digests(pageCopy), packed?.Digests ?? Digests(manifest.Source));
                    if (packed is not null)
                    {
                        if (!asBuilt)
                        {
                            carry.Add((manifest, packed.Value.Path));
                        }
                    }
                    else if (!asBuilt)
                    {
                        string reason = pageCopy is null
                            ? "and the page doesn't carry it built in"
                            : "and its files differ from the copy of that version the page carries built in, which the browser would load instead";
                        diagnostics.Add(new ModuleDiagnostic(
                            "workspace.export.web",
                            $"{manifest.Id} {manifest.Version} is required from the module directory {manifest.Source.Location}, which a browser page can't read, {reason}. Pack it (`tales module pack {manifest.Source.Location}`) into a folder tales.json's \"modules\" lists, or add it to authoring.modules.",
                            manifest.Id,
                            manifest.ManifestPath));
                    }
                }
            }

            return carry;
        });
    }

    /// <summary>Each kept file of a module directory with its SHA-256.</summary>
    private static Dictionary<string, string> Digests(ModuleSource source)
    {
        Dictionary<string, string> digests = new(StringComparer.Ordinal);
        foreach (string file in source.ListFiles(null, []))
        {
            digests[file] = Convert.ToHexStringLower(SHA256.HashData(source.Read(file)));
        }

        return digests;
    }

    private static bool SameFiles(Dictionary<string, string> left, Dictionary<string, string> right) =>
        left.Count == right.Count && left.All(entry => right.TryGetValue(entry.Key, out string? digest) && digest == entry.Value);

    /// <summary>
    /// Opens containers as the CLI does, noting which file each identity came
    /// from and its files' digests (the load closes the container after).
    /// </summary>
    private sealed class RecordingOpener(IModuleContainerOpener inner, Dictionary<string, (string Path, Dictionary<string, string> Digests)> opened) : IModuleContainerOpener
    {
        public OpenedModuleContainer Open(string path)
        {
            OpenedModuleContainer container = inner.Open(path);
            if (container.Source is CliBundleModuleSource source)
            {
                opened[source.Identity] = (path, source.Digests());
            }

            return container;
        }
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
