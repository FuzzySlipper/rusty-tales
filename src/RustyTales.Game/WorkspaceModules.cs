using System.Text;
using Rusty.Engine;
using RustyTales.Core.Authoring;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;

namespace RustyTales.Game;

/// <summary>
/// Authoring workspaces the Game plays straight from source while you edit
/// them: the directories named by <c>$TALES_WORKSPACES</c> (separated like
/// <c>PATH</c>). Each title-screen listing repacks a module whose source
/// files changed into the workspace's <c>.tales/game/</c>
/// (<see cref="WorkspacePacking"/>); every module open then uses those
/// containers in place of installed copies of the same modules. Unset, the
/// Game sees only its own and installed modules.
/// </summary>
internal sealed class WorkspaceModules
{
    public const string Variable = "TALES_WORKSPACES";

    private List<string> _roots;

    public WorkspaceModules(IEnumerable<string> roots)
    {
        _roots = NormalizeRoots(roots);
    }

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>Replaces the active workspace root list at runtime (used by <c>tales.workspace</c> to hot-mount another repo without restarting the host).</summary>
    public void SetRoots(IEnumerable<string> roots)
    {
        _roots = NormalizeRoots(roots);
    }

    private static List<string> NormalizeRoots(IEnumerable<string> roots)
    {
        List<string> normalized = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string raw in roots)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim()));
            if (seen.Add(full))
            {
                normalized.Add(full);
            }
        }

        return normalized;
    }

    public static WorkspaceModules FromEnvironment()
    {
        string listed = Environment.GetEnvironmentVariable(Variable) ?? "";
        return new WorkspaceModules(listed.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>
    /// Repacks each workspace's changed modules into its <c>.tales/game/</c>
    /// (<see cref="WorkspacePacking"/>, as <c>tales workspace pack</c> does for
    /// a browser page). Problems become title notes naming the workspace; a
    /// module that doesn't build keeps its last packed container.
    /// </summary>
    public void Prepare(IContentService content, List<string> problems)
    {
        HashSet<string> prepared = new(StringComparer.Ordinal);
        foreach (string root in _roots)
        {
            List<ModuleDiagnostic> found = [];
            Workspace? workspace = Workspace.Find(root, found)?.WithInferredAuthoring();
            if (workspace?.Authoring is null || found.Count > 0)
            {
                problems.Add($"{Variable} names {root}, which isn't an authoring workspace: {Describe(found)}");
                continue;
            }

            if (prepared.Add(workspace.RootDirectory))
            {
                WorkspacePacking.Prepare(
                    workspace,
                    new EngineContainerOpener(content),
                    GameComposition.Domains,
                    (staged, target) => ProductContentBundle.PackContainer(content, staged, target, false),
                    TalesBuild,
                    problems);
            }
        }
    }

    /// <summary>
    /// Adds each workspace's modules to <paramref name="modules"/>, disposing
    /// any other bundle that holds a module with the same ID, so the
    /// workspace's copy is the one played: the containers directly in its
    /// <c>tales.json</c> module folders (packed modules it requires, such as
    /// a released extension in <c>deps/</c>, as <c>tales play</c> finds them),
    /// beside other installed versions of those modules and in place of the
    /// same version, then its own packed modules over every copy of theirs.
    /// </summary>
    public void Open(IContentService content, List<ProductContentBundle> modules, List<string> problems)
    {
        if (_roots.Count == 0)
        {
            return;
        }

        List<ProductContentBundle> required = [];
        List<ProductContentBundle> authored = [];
        HashSet<string> opened = new(StringComparer.Ordinal);
        foreach (string root in _roots)
        {
            Workspace? workspace = Workspace.Find(root, []);
            foreach (string directory in workspace?.ModuleDirectories ?? [])
            {
                if (opened.Add(directory))
                {
                    EngineContainerOpener.OpenAll(content, directory, required, problems);
                }
            }

            string packed = PackedDirectory(workspace?.RootDirectory ?? root);
            if (opened.Add(packed))
            {
                EngineContainerOpener.OpenAll(content, packed, authored, problems);
            }
        }

        AddVersions(modules, required);
        Replace(modules, authored);
    }

    /// <summary>
    /// In a browser page, which has no folders: the containers the newest
    /// list the page installed names (packed by <c>tales workspace pack</c>,
    /// installed by <c>talesWorkspace.reload()</c>, or listed by a site
    /// <c>tales workspace export --web</c> wrote), in place of other copies
    /// of the same modules; the list's dependencies beside the page's own
    /// versions, replacing only the same version; and the notes packed with
    /// them, which are the ones the desktop Game shows for the same workspace.
    /// </summary>
    public static void OpenInstalledByPage(IContentService content, string installed, List<ProductContentBundle> modules, List<string> problems)
    {
        if (installed.Length == 0 || !Directory.Exists(installed))
        {
            return;
        }

        // Only what the newest list names: the page keeps every container it was
        // ever handed, so an older version or a module the workspace dropped is
        // still there.
        if (PageWorkspace.Read(installed) is not PageWorkspaceList list)
        {
            return;
        }

        // A web export's dependencies go beside the page's own versions, as the desktop Game adds the
        // workspace's required containers, so a campaign that needs a built-in version still finds it.
        List<ProductContentBundle> required = [];
        EngineContainerOpener.Open(content, list.Required.Select(file => Path.Combine(installed, Path.GetFileName(file))), required, problems);
        AddVersions(modules, required);

        List<ProductContentBundle> authored = [];
        EngineContainerOpener.Open(content, list.Containers.Select(file => Path.Combine(installed, Path.GetFileName(file))), authored, problems);
        problems.AddRange(list.Notes);
        Replace(modules, authored);
    }

    /// <summary>Adds <paramref name="authored"/>, disposing any other bundle that holds a module with the same ID.</summary>
    private static void Replace(List<ProductContentBundle> modules, List<ProductContentBundle> authored)
    {
        HashSet<string> ids = authored.Select(ModuleId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (ProductContentBundle replaced in modules.Where(bundle => ModuleId(bundle) is string id && ids.Contains(id)).ToList())
        {
            modules.Remove(replaced);
            replaced.Dispose();
        }

        modules.AddRange(authored);
    }

    /// <summary>
    /// Adds <paramref name="required"/>, disposing only bundles that hold the same module at the same
    /// version: the resolver picks among versions, so a campaign or save that needs another installed
    /// version still finds it.
    /// </summary>
    private static void AddVersions(List<ProductContentBundle> modules, List<ProductContentBundle> required)
    {
        HashSet<string> versions = required.Select(ModuleVersionKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (ProductContentBundle replaced in modules.Where(bundle => ModuleVersionKey(bundle) is string key && versions.Contains(key)).ToList())
        {
            modules.Remove(replaced);
            replaced.Dispose();
        }

        modules.AddRange(required);
    }

    private static string? ModuleVersionKey(ProductContentBundle bundle) =>
        ManifestReader.Read(new BundleModuleSource(bundle), []) is ModuleManifest manifest ? $"{manifest.Id}@{manifest.Version}" : null;

    private static string PackedDirectory(string root) => WorkspacePacking.GameDirectory(root);

    /// <summary>The Game build packing: its own and Core's module version IDs, which change with every build.</summary>
    private static readonly string TalesBuild =
        $"{typeof(WorkspaceModules).Assembly.ManifestModule.ModuleVersionId:N}{typeof(WorkspaceBuilder).Assembly.ManifestModule.ModuleVersionId:N}";

    private static string? ModuleId(ProductContentBundle bundle) => ManifestReader.Read(new BundleModuleSource(bundle), [])?.Id;

    private static string Describe(IEnumerable<ModuleDiagnostic> diagnostics)
    {
        ModuleDiagnostic[] all = diagnostics.ToArray();
        return all.Length == 0
            ? "no tales.json with an authoring section was found."
            : $"{all[0].Message}{(all.Length > 1 ? $" (and {all.Length - 1} more)" : "")}";
    }
}
