using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Modules;

/// <summary>One module a save was made under: its ID, version and content identity.</summary>
/// <summary>A module a save was made under; <paramref name="Identity"/> is the packed container's content identity, or null for a module read from a directory.</summary>
public sealed record SavedModule(string Id, string Version, string? Identity);

/// <summary>Loads a module and everything it requires, checking all of it.</summary>
public static class ModuleLoader
{
    /// <param name="modulePath">The module directory, or an installed module container (<c>.rpak</c>), to load.</param>
    /// <param name="searchDirectories">Explicit <c>--modules</c> directories; may be empty.</param>
    /// <param name="containers">
    /// Optional container opener for packaged <c>.rpak</c> modules. Without it only module directories are searched.
    /// </param>
    /// <param name="extensions">IDs of extension modules to add to the set, found where requirements are.</param>
    /// <param name="saved">The modules a save was made under; each is loaded at exactly that version and content, even beside newer ones.</param>
    /// <param name="domains">The registered domains whose definition types and checks apply; <see cref="TalesDomains.Default"/> without it.</param>
    /// <param name="talesVersion">Optional Rusty Tales version override for compatibility checks; defaults to <see cref="TalesVersion.Current"/>.</param>
    public static ModuleSet Load(string modulePath, IReadOnlyList<string> searchDirectories, IModuleContainerOpener? containers = null, IReadOnlyList<string>? extensions = null, IReadOnlyList<SavedModule>? saved = null, DomainRegistry? domains = null, ModuleVersion? talesVersion = null)
    {
        return Load(modulePath, searchDirectories, containers, extensions, saved, null, domains ?? TalesDomains.Default, talesVersion);
    }

    /// <summary>
    /// Loads a module directory as though <paramref name="files"/> (module-relative
    /// path to contents) were in it too, to check content before writing it.
    /// </summary>
    public static ModuleSet LoadWith(string modulePath, IReadOnlyList<string> searchDirectories, IReadOnlyDictionary<string, byte[]> files, IModuleContainerOpener? containers = null, DomainRegistry? domains = null)
    {
        return Load(modulePath, searchDirectories, containers, null, null, files, domains ?? TalesDomains.Default, null);
    }

    private static ModuleSet Load(string modulePath, IReadOnlyList<string> searchDirectories, IModuleContainerOpener? containers, IReadOnlyList<string>? extensions, IReadOnlyList<SavedModule>? saved, IReadOnlyDictionary<string, byte[]>? overlay, DomainRegistry domains, ModuleVersion? talesVersion)
    {
        // "house/" and "house" are the same module; the parent lookup for
        // sibling search needs the form without the trailing separator.
        modulePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modulePath));
        List<ModuleDiagnostic> diagnostics = [];
        List<IDisposable> opened = [];
        try
        {
            ModuleManifest? root = InstalledModules.IsContainer(modulePath)
                ? ReadContainer(modulePath, containers, opened, diagnostics)
                : overlay is null
                    ? ManifestReader.Read(modulePath, diagnostics)
                    : ManifestReader.Read(new OverlayModuleSource(new DirectoryModuleSource(modulePath), overlay), diagnostics);
            List<string> directories = ModuleSearchPaths.Find(modulePath, searchDirectories, diagnostics);
            if (root is null)
            {
                return new ModuleSet(null, directories, [], null, diagnostics);
            }

            List<string> unreadable = [];
            List<ModuleSource> available = ModuleCatalog.Sources(directories, modulePath, containers, opened, unreadable, diagnostics);
            string howToAdd = "Add the directory that holds it (a module directory or an installed .rpak) with --modules <dir> or to the \"modules\" list in tales.json.";
            ModuleCatalog catalog = ModuleCatalog.Read(available, root, directories, howToAdd, unreadable);
            return Load(root, catalog, directories, extensions ?? [], diagnostics, domains, saved, talesVersion);
        }
        finally
        {
            // Loading copies what it reads; only identities outlive it, and those are copied too.
            foreach (IDisposable bundle in opened)
            {
                bundle.Dispose();
            }
        }
    }

    /// <summary>
    /// <paramref name="available"/> without the other versions or copies of
    /// any module <paramref name="saved"/> names, when the exact one it was
    /// made under is there, so resolving picks it rather than the newest
    /// installed version. When it isn't there, every copy stays, and reading
    /// the save names what differs.
    /// </summary>
    public static List<ModuleSource> AsSaved(IEnumerable<ModuleSource> available, IReadOnlyList<SavedModule>? saved)
    {
        List<(ModuleSource Source, ModuleManifest? Manifest)> sources = available.Select(source => (source, ManifestReader.Read(source, []))).ToList();
        if (saved is null || saved.Count == 0)
        {
            return sources.Select(entry => entry.Source).ToList();
        }

        bool Exact((ModuleSource Source, ModuleManifest? Manifest) entry, SavedModule module) =>
            entry.Manifest is ModuleManifest manifest && manifest.Id == module.Id && manifest.Version.ToString() == module.Version
            && (module.Identity is null || entry.Source.Identity == module.Identity);
        Dictionary<string, SavedModule> pinned = saved
            .Where(module => sources.Any(entry => Exact(entry, module)))
            .GroupBy(module => module.Id)
            .ToDictionary(group => group.Key, group => group.First());
        return sources
            .Where(entry => entry.Manifest is not ModuleManifest manifest || !pinned.TryGetValue(manifest.Id, out SavedModule? module) || Exact(entry, module))
            .Select(entry => entry.Source)
            .ToList();
    }

    /// <summary>
    /// How a loaded set differs from a recorded one, for a use that needs the
    /// same content, such as showing a host's view: each recorded module with
    /// no loaded copy at its version and (where recorded) identity, and each
    /// loaded module the record doesn't name. Loading a save only warns about
    /// these (<see cref="Campaigns.SaveFile"/>).
    /// </summary>
    public static (List<SavedModule> Unmatched, List<ModuleManifest> Extra) Differences(ModuleSet set, IReadOnlyList<SavedModule> saved)
    {
        List<ModuleManifest> loaded = set.LoadOrder.Select(module => module.Manifest).ToList();
        List<SavedModule> unmatched = saved
            .Where(module => !loaded.Any(manifest => manifest.Id == module.Id && manifest.Version.ToString() == module.Version
                && (module.Identity is null || manifest.Source.Identity == module.Identity)))
            .ToList();
        List<ModuleManifest> extra = loaded.Where(manifest => saved.All(module => module.Id != manifest.Id)).ToList();
        return (unmatched, extra);
    }

    private static ModuleManifest? ReadContainer(string path, IModuleContainerOpener? containers, List<IDisposable> opened, List<ModuleDiagnostic> diagnostics)
    {
        if (containers is null)
        {
            diagnostics.Add(new ModuleDiagnostic("container.open", "Opening a module container needs a container opener (.rpak support).", File: path));
            return null;
        }

        try
        {
            OpenedModuleContainer container = containers.Open(path);
            opened.Add(container);
            return ManifestReader.Read(container.Source, diagnostics);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            diagnostics.Add(new ModuleDiagnostic("container.open", $"Can't open the module container: {exception.Message} Pack it again with `tales module pack`.", File: path));
            return null;
        }
    }

    /// <summary>
    /// Loads <paramref name="root"/>, picking its requirements from
    /// <paramref name="available"/> (which may include the root itself).
    /// </summary>
    /// <param name="searched">Where the sources came from, named in messages about missing modules.</param>
    /// <param name="howToAdd">How to make a missing module available, for the same messages.</param>
    /// <param name="extensions">IDs of extension modules to add to the set from <paramref name="available"/>.</param>
    public static ModuleSet Load(ModuleSource root, IReadOnlyList<ModuleSource> available, IReadOnlyList<string> searched, string howToAdd, IReadOnlyList<string>? extensions = null, DomainRegistry? domains = null, IReadOnlyList<SavedModule>? saved = null, ModuleVersion? talesVersion = null)
    {
        List<ModuleDiagnostic> diagnostics = [];
        ModuleManifest? manifest = ManifestReader.Read(root, diagnostics);
        if (manifest is null)
        {
            return new ModuleSet(null, searched, [], null, diagnostics);
        }

        return Load(manifest, ModuleCatalog.Read(available, manifest, searched, howToAdd, []), searched, extensions ?? [], diagnostics, domains ?? TalesDomains.Default, saved, talesVersion);
    }

    private static ModuleSet Load(ModuleManifest root, ModuleCatalog catalog, IReadOnlyList<string> searched, IReadOnlyList<string> extensions, List<ModuleDiagnostic> diagnostics, DomainRegistry domains, IReadOnlyList<SavedModule>? saved = null, ModuleVersion? talesVersion = null)
    {
        ModuleResolver resolver = new(catalog, diagnostics);
        List<PreferredModule>? preferred = saved is { Count: > 0 }
            ? saved.Select(module => new PreferredModule(module.Id, module.Version, module.Identity)).ToList()
            : null;
        List<LoadedModule> order = resolver.Resolve(root, extensions, preferred);

        // Fail fast when any resolved module declares a minimum Rusty Tales
        // version newer than this binary, before reading newer definition shapes
        // or executing compiled scripts.
        List<ModuleDiagnostic> incompatible = TalesCompatibility.Check(root, order, talesVersion);
        if (incompatible.Count > 0)
        {
            diagnostics.AddRange(incompatible);
            return new ModuleSet(root, searched, order, null, diagnostics);
        }

        // A module's definitions read only under its native domain, so one
        // that isn't baked in stops here, rather than as every type it adds.
        List<ModuleDiagnostic> unbaked = NativeDomains.Check(order, domains);
        if (unbaked.Count > 0)
        {
            diagnostics.AddRange(unbaked);
            return new ModuleSet(root, searched, order, null, diagnostics);
        }

        List<RawDefinition> rawDefinitions = [];
        foreach (LoadedModule loaded in order)
        {
            rawDefinitions.AddRange(DefinitionFiles.ReadRaw(loaded.Manifest, diagnostics, domains));
        }

        (List<Definition> definitions, List<AppliedPatch> patches, List<PendingArea> generated) = DefinitionComposer.Compose(order, rawDefinitions, diagnostics, domains);
        if (generated.Count > 0 && diagnostics.Count == 0)
        {
            definitions.AddRange(Generation.LoadExpansion.Expand(order, definitions, generated, diagnostics, domains));
        }

        // Cross-definition checks run once every file reads cleanly; otherwise
        // one broken file would surface again as every reference to it.
        RuleSet? rules = null;
        if (diagnostics.Count == 0)
        {
            rules = RuleSetBuilder.Build(order, definitions, diagnostics, domains);
        }

        if (rules is not null)
        {
            rules.Scripts = ScriptSet.Load(order.Select(loaded => loaded.Manifest).ToList(), domains, diagnostics, Campaigns.CampaignRunner.HostVerbsFor(domains), talesVersion);
            BehaviorAttachmentChecks.Check(rules, rules.Definitions, diagnostics);
            if (diagnostics.Count == 0)
            {
                PanelsDomain.Check(rules, diagnostics);
            }
        }

        ModuleSet set = new(root, searched, order, rules, diagnostics)
        {
            Extensions = resolver.Added.Select(added => added.Id).ToList(),
            Patches = patches,
        };
        if (set.IsValid)
        {
            Characters.NpcFile.Check(set, diagnostics);
        }

        return set;
    }
}
