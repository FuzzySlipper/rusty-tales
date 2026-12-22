using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using Rusty.Engine;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;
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
        return host.Call(engine => ModuleLoader.Load(path, searchDirectories, new EngineContainerOpener(engine.Content), extensions, saved, domains));
    }

    /// <summary>The given <c>--modules</c> directories and the one <paramref name="path"/> is in, for a command that always searches beside its module.</summary>
    public static List<string> WithSiblings(string path, IReadOnlyList<string> searchDirectories) =>
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) is string parent ? [.. searchDirectories, parent] : [.. searchDirectories];

    /// <summary>
    /// Loads a module set and gives it to <paramref name="use"/> with its
    /// containers still open, so <paramref name="use"/> can read the modules'
    /// files through <see cref="ModuleManifest.Source"/> wherever they are
    /// installed. <see cref="Load"/> closes them.
    /// </summary>
    public static T With<T>(string path, IReadOnlyList<string> searchDirectories, DomainRegistry domains, IReadOnlyList<string> extensions, Func<ModuleSet, T> use)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine =>
        {
            using KeptOpener opener = new(new EngineContainerOpener(engine.Content));
            return use(ModuleLoader.Load(path, searchDirectories, opener, extensions, domains: domains));
        });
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
        return host.Call(engine => WorkspaceBuilder.Build(workspace, new EngineContainerOpener(engine.Content), domains));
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
                new EngineContainerOpener(engine.Content),
                domains,
                (staged, target) => ProductContentBundle.PackContainer(engine.Content, staged, target, false),
                PackBuild,
                notes,
                packed);
            return 0;
        });
    }

    /// <summary>
    /// <see cref="WorkspacePacking.CarryRequired"/> with the Engine's container
    /// reader, for <c>tales workspace pack</c>.
    /// </summary>
    public static List<string> CarryRequired(Workspace workspace, string packed, List<string> notes)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine => WorkspacePacking.CarryRequired(workspace, packed, new EngineContainerOpener(engine.Content), notes));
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
            BundleModuleSource page = new(product);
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
            RecordingOpener opener = new(new EngineContainerOpener(engine.Content), containers);
            List<(ModuleManifest Manifest, string Container)> carry = [];
            HashSet<string> authoredPaths = authored.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToHashSet(StringComparer.Ordinal);
            HashSet<string> compared = new(StringComparer.Ordinal);
            int problems = diagnostics.Count;
            List<(string Path, ModuleSet Set)> checkedSets = [];
            foreach (string module in authored)
            {
                ModuleSet set = ModuleLoader.Load(module, searchDirectories, opener, domains: domains);
                checkedSets.Add((module, set));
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

            if (diagnostics.Count == problems)
            {
                Rehearse(engine.Content, page, builtIn, carry, checkedSets, containers, domains, diagnostics);
            }

            return carry;
        });
    }

    /// <summary>
    /// Loads each authored campaign as the browser will: from the page's own
    /// modules, the carried ones beside them (replacing only the same version)
    /// and the authored ones in place of any copy of theirs. A campaign that
    /// would load another version than the workspace checked it with (a newer
    /// one built into the page that its requirement also allows) is a problem
    /// the export names, rather than a page that won't open.
    /// </summary>
    private static void Rehearse(
        IContentService content,
        BundleModuleSource page,
        Dictionary<string, string> builtIn,
        List<(ModuleManifest Manifest, string Container)> carry,
        List<(string Path, ModuleSet Set)> checkedSets,
        Dictionary<string, (string Path, Dictionary<string, string> Digests)> checkedContainers,
        DomainRegistry domains,
        List<ModuleDiagnostic> diagnostics)
    {
        // Each copy's files, read once: a container's from its inventory, the page's from its own, a directory's hashed.
        Dictionary<string, Dictionary<string, string>> digests = new(StringComparer.Ordinal);
        Dictionary<string, string> FilesOf(ModuleSource source)
        {
            string key = source.Identity ?? source.Location;
            if (!digests.TryGetValue(key, out Dictionary<string, string>? files))
            {
                files = source switch
                {
                    _ when source.Identity is string identity && checkedContainers.TryGetValue(identity, out var recorded) => recorded.Digests,
                    BundleModuleSource bundle => bundle.Digests(),
                    FolderOfSource folder => folder.Digests(),
                    _ => Digests(source),
                };
                digests[key] = files;
            }

            return files;
        }

        EngineContainerOpener opener = new(content);
        List<OpenedModuleContainer> opened = carry.Select(entry => entry.Container).Distinct(StringComparer.Ordinal).Select(opener.Open).ToList();
        try
        {
            Dictionary<string, ModuleSource> catalog = builtIn.ToDictionary(entry => entry.Key, entry => (ModuleSource)new FolderOfSource(page, entry.Value), StringComparer.Ordinal);
            foreach (OpenedModuleContainer container in opened)
            {
                if (ManifestReader.Read(container.Source, []) is ModuleManifest manifest)
                {
                    catalog[$"{manifest.Id}@{manifest.Version}"] = container.Source;
                }
            }

            List<(ModuleSource Source, ModuleManifest Manifest)> authoredSources = checkedSets
                .Select(entry => new DirectoryModuleSource(entry.Path))
                .Select(source => (Source: (ModuleSource)source, Manifest: ManifestReader.Read(source, [])))
                .Where(entry => entry.Manifest is not null)
                .Select(entry => (entry.Source, entry.Manifest!))
                .ToList();
            HashSet<string> authoredIds = authoredSources.Select(entry => entry.Manifest.Id).ToHashSet(StringComparer.Ordinal);
            List<ModuleSource> available = catalog
                .Where(entry => !authoredIds.Contains(entry.Key[..entry.Key.IndexOf('@')]))
                .Select(entry => entry.Value)
                .Concat(authoredSources.Select(entry => entry.Source))
                .ToList();

            foreach ((ModuleSource root, ModuleManifest campaign) in authoredSources.Where(entry => entry.Manifest.Kind == ModuleKind.Campaign))
            {
                ModuleSet validated = checkedSets.Single(entry => Path.GetFullPath(entry.Path) == Path.GetFullPath(root.Location)).Set;
                ModuleSet browser = ModuleLoader.Load(root, available, available.Select(source => source.Location).ToList(), "", domains: domains);
                foreach (LoadedModule module in validated.LoadOrder)
                {
                    ModuleManifest wanted = module.Manifest;
                    ModuleManifest? loaded = browser.LoadOrder.FirstOrDefault(other => other.Manifest.Id == wanted.Id)?.Manifest;
                    ModuleVersion? got = loaded?.Version;
                    if (got == wanted.Version)
                    {
                        // The same version, but the page keeps one copy of each: another campaign's carried copy may have taken its place.
                        if (authoredIds.Contains(wanted.Id) || SameFiles(FilesOf(wanted.Source), FilesOf(loaded!.Source)))
                        {
                            continue;
                        }

                        diagnostics.Add(new ModuleDiagnostic(
                            "workspace.export.web",
                            $"{campaign.Id} was checked with {wanted.Id} {wanted.Version} from {checkedContainers.GetValueOrDefault(wanted.Source.Identity ?? "").Path ?? wanted.Source.Location}, but in the browser it would load another copy of that version, from {loaded.Source.Location}: a page holds one copy of each version, and the campaigns this workspace authors were checked with different ones. Give the workspace one copy of {wanted.Id} {wanted.Version}, or give the other copy a version of its own.",
                            campaign.Id,
                            campaign.ManifestPath));
                        continue;
                    }

                    string instead = got is null
                        ? "wouldn't find it"
                        : $"would load {wanted.Id} {got} (built into the page, which its requirement also allows) instead";
                    diagnostics.Add(new ModuleDiagnostic(
                        "workspace.export.web",
                        $"{campaign.Id} was checked with {wanted.Id} {wanted.Version}, but in the browser it {instead}, so the page might not open it. Require the version it was made with (\"version\": \"{wanted.Version}\" in {campaign.Id}'s requires, or in the module that requires {wanted.Id}){(got is null ? "" : $", or check it with {wanted.Id} {got}")}.",
                        campaign.Id,
                        campaign.ManifestPath));
                }
            }
        }
        finally
        {
            foreach (OpenedModuleContainer container in opened)
            {
                container.Dispose();
            }
        }
    }

    /// <summary>One folder of a bundle as a module source of its own: the page's copy of a built-in module, under <c>content/&lt;folder&gt;/</c>.</summary>
    private sealed class FolderOfSource(BundleModuleSource bundle, string prefix) : ModuleSource
    {
        public override string Location => bundle.PathOf(prefix);

        public override string? Identity => null;

        public override IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics) =>
            bundle.ListFiles(module, diagnostics)
                .Where(file => file.StartsWith(prefix, StringComparison.Ordinal))
                .Select(file => file[prefix.Length..])
                .ToList();

        public override bool Contains(string relativePath) => bundle.Contains(prefix + relativePath);

        public override byte[] Read(string relativePath) => bundle.Read(prefix + relativePath);

        public override string PathOf(string relativePath) => bundle.PathOf(prefix + relativePath);

        public Dictionary<string, string> Digests() => bundle.Digests(prefix);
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
            if (container.Source is BundleModuleSource source)
            {
                opened[source.Identity] = (path, source.Digests());
            }

            return container;
        }
    }

    /// <summary>Opens containers that stay open until this is disposed, not only while the set loads.</summary>
    private sealed class KeptOpener(IModuleContainerOpener inner) : IModuleContainerOpener, IDisposable
    {
        private readonly List<OpenedModuleContainer> _opened = [];

        public OpenedModuleContainer Open(string path)
        {
            OpenedModuleContainer container = inner.Open(path);
            _opened.Add(container);
            return new OpenedModuleContainer(container.Source, new Kept());
        }

        public void Dispose()
        {
            foreach (OpenedModuleContainer container in _opened)
            {
                container.Dispose();
            }
        }

        private sealed class Kept : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    /// <summary>The CLI build packing, which a new build repacks everything for.</summary>
    private static readonly string PackBuild =
        $"{typeof(ModuleSets).Assembly.ManifestModule.ModuleVersionId:N}{typeof(WorkspaceBuilder).Assembly.ManifestModule.ModuleVersionId:N}";

    /// <summary>The extension IDs given with <c>--extension</c>, which may repeat or list several: <c>--extension a,b</c>.</summary>
    public static IReadOnlyList<string> Extensions(Arguments parsed)
    {
        return parsed.All("--extension").SelectMany(Extensions).ToList();
    }

    /// <summary>The module IDs in one <c>--extension</c> value.</summary>
    public static string[] Extensions(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
