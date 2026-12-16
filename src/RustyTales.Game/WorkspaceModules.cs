using System.Text;
using Rusty.Engine;
using RustyTales.Core.Authoring;
using RustyTales.Kernel.Modules;

namespace RustyTales.Game;

/// <summary>
/// Authoring workspaces the Game plays straight from source while you edit
/// them: the directories named by <c>$TALES_WORKSPACES</c> (separated like
/// <c>PATH</c>). Each title-screen listing repacks a module whose source
/// files changed into the workspace's <c>.tales/game/</c>; every module open
/// then uses those containers in place of installed copies of the same
/// modules. Unset, the Game sees only its own and installed modules.
/// Whether anything changed is decided from a stamp beside the containers:
/// each authored module's kept files with their sizes and modified times,
/// its exclusions, and the Tales build. An unchanged workspace is neither
/// staged nor packed, and no file body is read.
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
    /// For each workspace whose stamp changed, builds it and packs each
    /// authored module whose own files changed, then records the new stamp.
    /// Problems become title notes naming the workspace; a workspace that
    /// doesn't build keeps its last packed modules.
    /// </summary>
    public void Prepare(IContentService content, List<string> problems)
    {
        HashSet<string> prepared = new(StringComparer.Ordinal);
        foreach (string root in _roots)
        {
            List<ModuleDiagnostic> found = [];
            Workspace? workspace = Workspace.Find(root, found)?.WithInferredAuthoring();
            if (workspace?.Authoring is not AuthoringWorkspace authoring || found.Count > 0)
            {
                problems.Add($"{Variable} names {root}, which isn't an authoring workspace: {Describe(found)}");
                continue;
            }

            if (!prepared.Add(workspace.RootDirectory))
            {
                continue;
            }

            string packed = PackedDirectory(workspace.RootDirectory);
            string stampPath = Path.Combine(packed, StampFile);
            Dictionary<string, string> stamps = new(StringComparer.Ordinal);
            bool hasDuplicateModule = false;
            foreach (string directory in authoring.ModuleDirectories)
            {
                string fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (!stamps.TryAdd(fullDir, Stamp(fullDir)))
                {
                    hasDuplicateModule = true;
                }
            }

            Dictionary<string, (string Container, string Stamp)> recorded = ReadStamp(stampPath);
            bool allUnchanged = !hasDuplicateModule
                && stamps.Count == recorded.Count
                && stamps.All(entry => recorded.TryGetValue(entry.Key, out (string Container, string Stamp) was)
                    && was.Stamp == entry.Value
                    && File.Exists(Path.Combine(packed, was.Container)));
            if (allUnchanged)
            {
                continue;
            }

            HashSet<string> unchangedModuleDirs = hasDuplicateModule
                ? []
                : UnchangedModuleDirs(authoring, stamps, recorded, packed);

            WorkspaceBuildResult result = WorkspaceBuilder.Build(
                workspace,
                new EngineContainerOpener(content),
                GameComposition.Domains,
                unchangedModuleDirs: unchangedModuleDirs,
                isolateFailures: true);
            if (!result.IsValid)
            {
                problems.Add($"Workspace {root} has module errors (valid modules were still updated): {Describe(result.Diagnostics)} Run `tales workspace build {root}` for every error.");
            }

            if (result.Modules.Count == 0)
            {
                continue;
            }

            Directory.CreateDirectory(packed);
            HashSet<string> current = [];
            Dictionary<string, (string Container, string Stamp)> written = new(StringComparer.Ordinal);
            foreach (WorkspaceBuiltModule module in result.Modules)
            {
                string file = InstalledModules.FileName(module.Manifest.Id, module.Manifest.Version);
                string target = Path.Combine(packed, file);
                string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(module.SourceDirectory));
                string stamp = stamps.TryGetValue(source, out string? known) ? known : Stamp(source);
                current.Add(target);
                if (!File.Exists(target)
                    || !recorded.TryGetValue(source, out (string Container, string Stamp) was)
                    || was.Container != file
                    || was.Stamp != stamp)
                {
                    File.Delete(target);
                    ProductContentBundle.PackContainer(content, module.StagedDirectory, target, false);
                }

                written[source] = (file, stamp);
            }

            // Preserve last-known-good containers for authored modules that failed validation this pass,
            // while removing containers for modules the workspace no longer authors.
            foreach ((string sourceDir, (string Container, string Stamp) prev) in recorded)
            {
                if (written.ContainsKey(sourceDir) || !stamps.ContainsKey(sourceDir))
                {
                    continue;
                }

                string prevPath = Path.Combine(packed, prev.Container);
                if (File.Exists(prevPath))
                {
                    current.Add(prevPath);
                    written[sourceDir] = prev;
                }
            }

            foreach (string stale in InstalledModules.In(packed, []).Where(path => !current.Contains(path)))
            {
                File.Delete(stale);
            }

            WriteStamp(stampPath, written);
        }
    }

    /// <summary>
    /// Adds each workspace's packed modules to <paramref name="modules"/>,
    /// disposing any other bundle that holds a module with the same ID, so
    /// the workspace copy is the one played.
    /// </summary>
    public void Open(IContentService content, List<ProductContentBundle> modules, List<string> problems)
    {
        if (_roots.Count == 0)
        {
            return;
        }

        List<ProductContentBundle> authored = [];
        HashSet<string> opened = new(StringComparer.Ordinal);
        foreach (string root in _roots)
        {
            string packed = PackedDirectory(WorkspaceRoot(root));
            if (opened.Add(packed))
            {
                EngineContainerOpener.OpenAll(content, packed, authored, problems);
            }
        }

        HashSet<string> ids = authored.Select(ModuleId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (ProductContentBundle replaced in modules.Where(bundle => ModuleId(bundle) is string id && ids.Contains(id)).ToList())
        {
            modules.Remove(replaced);
            replaced.Dispose();
        }

        modules.AddRange(authored);
    }

    private static HashSet<string> UnchangedModuleDirs(
        AuthoringWorkspace authoring,
        Dictionary<string, string> stamps,
        Dictionary<string, (string Container, string Stamp)> recorded,
        string packedDirectory)
    {
        Dictionary<string, ModuleManifest> manifestsByDir = new(StringComparer.Ordinal);
        Dictionary<string, string> dirById = new(StringComparer.Ordinal);
        foreach (string dir in stamps.Keys)
        {
            if (ManifestReader.Read(dir, []) is ModuleManifest manifest)
            {
                manifestsByDir[dir] = manifest;
                dirById.TryAdd(manifest.Id, dir);
            }
        }

        // First mark modules whose own files, packed container, and staged copy are all intact and unchanged.
        HashSet<string> selfUnchanged = new(StringComparer.Ordinal);
        foreach ((string dir, string stamp) in stamps)
        {
            if (manifestsByDir.TryGetValue(dir, out ModuleManifest? manifest)
                && recorded.TryGetValue(dir, out (string Container, string Stamp) prev)
                && prev.Stamp == stamp
                && File.Exists(Path.Combine(packedDirectory, prev.Container))
                && Directory.Exists(Path.Combine(authoring.StagingDirectory, manifest.Id)))
            {
                selfUnchanged.Add(dir);
            }
        }

        // Only keep modules whose transitive in-workspace dependencies are also unchanged.
        HashSet<string> clean = new(StringComparer.Ordinal);
        Dictionary<string, bool> memo = new(StringComparer.Ordinal);
        HashSet<string> visiting = new(StringComparer.Ordinal);
        bool IsClean(string dir)
        {
            if (memo.TryGetValue(dir, out bool cached))
            {
                return cached;
            }

            if (!selfUnchanged.Contains(dir) || !visiting.Add(dir))
            {
                memo[dir] = false;
                return false;
            }

            bool ok = true;
            if (manifestsByDir.TryGetValue(dir, out ModuleManifest? manifest))
            {
                foreach (ModuleRequirement req in manifest.Requires)
                {
                    if (dirById.TryGetValue(req.Id, out string? depDir) && !IsClean(depDir))
                    {
                        ok = false;
                        break;
                    }
                }
            }

            visiting.Remove(dir);
            memo[dir] = ok;
            return ok;
        }

        foreach (string dir in selfUnchanged)
        {
            if (IsClean(dir))
            {
                clean.Add(dir);
            }
        }

        return clean;
    }

    private static string WorkspaceRoot(string root) =>
        Workspace.Find(root, []) is Workspace workspace ? workspace.RootDirectory : root;

    private static string PackedDirectory(string root) => Path.Combine(root, ".tales", "game");

    private const string StampFile = "workspace.stamp";

    /// <summary>
    /// What a module's packed container was made from, without reading a file
    /// body: the Tales build, the module's exclusions, and each kept file's
    /// path, size and modified time.
    /// </summary>
    private static string Stamp(string moduleDirectory)
    {
        StringBuilder stamp = new();
        stamp.Append("tales ").Append(TalesBuild).Append('\n');
        string exclusions = Path.Combine(moduleDirectory, BundleExclusions.FileName);
        stamp.Append("exclude ").Append(File.Exists(exclusions) ? Describe(new FileInfo(exclusions)) : "none").Append('\n');
        foreach (string file in new DirectoryModuleSource(moduleDirectory).ListFiles(null, []))
        {
            stamp.Append(file).Append('\t').Append(Describe(new FileInfo(Path.Combine(moduleDirectory, file)))).Append('\n');
        }

        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
    }

    private static string Describe(FileInfo file) =>
        file.Exists ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : "missing";

    /// <summary>The Game build packing: its own and Core's module version IDs, which change with every build.</summary>
    private static readonly string TalesBuild =
        $"{typeof(WorkspaceModules).Assembly.ManifestModule.ModuleVersionId:N}{typeof(WorkspaceBuilder).Assembly.ManifestModule.ModuleVersionId:N}";

    /// <summary>The recorded stamp: per authored module directory, its container file and stamp. Empty when there is none or it doesn't read.</summary>
    private static Dictionary<string, (string Container, string Stamp)> ReadStamp(string path)
    {
        Dictionary<string, (string Container, string Stamp)> recorded = new(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return recorded;
        }

        foreach (string line in File.ReadAllLines(path))
        {
            string[] parts = line.Split('\t');
            if (parts.Length == 3)
            {
                recorded[parts[0]] = (parts[1], parts[2]);
            }
        }

        return recorded;
    }

    private static void WriteStamp(string path, Dictionary<string, (string Container, string Stamp)> written)
    {
        File.WriteAllLines(path, written
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}\t{entry.Value.Container}\t{entry.Value.Stamp}"));
    }

    private static string? ModuleId(ProductContentBundle bundle) => ManifestReader.Read(new BundleModuleSource(bundle), [])?.Id;

    private static string Describe(IEnumerable<ModuleDiagnostic> diagnostics)
    {
        ModuleDiagnostic[] all = diagnostics.ToArray();
        return all.Length == 0
            ? "no tales.json with an authoring section was found."
            : $"{all[0].Message}{(all.Length > 1 ? $" (and {all.Length - 1} more)" : "")}";
    }
}
