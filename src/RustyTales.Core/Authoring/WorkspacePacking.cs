using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Authoring;

/// <summary>
/// Repacks an authoring workspace's changed modules into content containers,
/// for a Game that plays the workspace from source: the desktop Game into the
/// workspace's <c>.tales/game/</c> (<c>TALES_WORKSPACES</c>), and
/// <c>tales workspace pack</c> into a folder a browser page's site serves.
/// Whether anything changed is decided from a stamp beside the containers:
/// each authored module's kept files with their sizes and modified times, its
/// exclusions, and the build packing. An unchanged workspace is neither staged
/// nor packed, and no file body is read. A module with errors keeps its last
/// packed container; the problem becomes a note. The stamp also names the
/// workspace, and only containers it recorded are ever removed.
/// </summary>
public static class WorkspacePacking
{
    /// <summary>The stamp file beside a workspace's packed containers.</summary>
    public const string StampFile = "workspace.stamp";

    /// <summary>Where the desktop Game keeps a workspace's packed modules.</summary>
    public static string GameDirectory(string root) => Path.Combine(root, ".tales", "game");

    /// <summary>
    /// Builds <paramref name="workspace"/> when its stamp changed and packs
    /// each authored module whose own files changed into
    /// <paramref name="packedDirectory"/> (default: <see cref="GameDirectory"/>)
    /// with <paramref name="pack"/> (staged directory, target container), then
    /// records the new stamp. <paramref name="build"/> names the build packing,
    /// so a new build repacks everything.
    /// </summary>
    public static void Prepare(
        Workspace workspace,
        IModuleContainerOpener containers,
        DomainRegistry domains,
        Action<string, string> pack,
        string build,
        List<string> problems,
        string? packedDirectory = null)
    {
        Workspace? authored = workspace.WithInferredAuthoring();
        if (authored?.Authoring is not AuthoringWorkspace authoring)
        {
            problems.Add($"{workspace.RootDirectory} isn't an authoring workspace: no tales.json with an authoring section was found.");
            return;
        }

        workspace = authored;
        string packed = packedDirectory ?? GameDirectory(workspace.RootDirectory);
        string stampPath = Path.Combine(packed, StampFile);
        Dictionary<string, string> stamps = new(StringComparer.Ordinal);
        bool hasDuplicateModule = false;
        foreach (string directory in authoring.ModuleDirectories)
        {
            string fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!stamps.TryAdd(fullDir, Stamp(fullDir, build)))
            {
                hasDuplicateModule = true;
            }
        }

        // The Game's own .tales/game sits inside the workspace, so its stamp is the workspace's even
        // when written before stamps named their workspace; a folder the caller names must say so.
        Dictionary<string, (string Container, string Stamp)> recorded = ReadStamp(
            stampPath,
            packedDirectory is null ? null : workspace.RootDirectory);
        bool allUnchanged = !hasDuplicateModule
            && stamps.Count == recorded.Count
            && stamps.All(entry => recorded.TryGetValue(entry.Key, out (string Container, string Stamp) was)
                && was.Stamp == entry.Value
                && File.Exists(Path.Combine(packed, was.Container)));
        if (allUnchanged)
        {
            return;
        }

        HashSet<string> unchangedModuleDirs = hasDuplicateModule
            ? []
            : UnchangedModuleDirs(authoring, stamps, recorded, packed);

        Dictionary<string, ModuleManifest?> manifestsByDir = new(StringComparer.Ordinal);
        Dictionary<string, string> moduleIdsByDir = new(StringComparer.Ordinal);
        foreach (string dir in stamps.Keys)
        {
            ModuleManifest? manifest = ManifestReader.Read(dir, []);
            manifestsByDir[dir] = manifest;
            moduleIdsByDir[dir] = manifest?.Id ?? Path.GetFileName(dir);
        }

        WorkspaceBuildResult result = WorkspaceBuilder.Build(
            workspace,
            containers,
            domains,
            unchangedModuleDirs: unchangedModuleDirs,
            isolateFailures: true);
        if (!result.IsValid)
        {
            string scopeNote = result.Modules.Count > 0 ? " (valid modules were still updated)" : "";
            problems.Add($"Workspace {workspace.RootDirectory} has module errors{scopeNote}: {Describe(result.Diagnostics)} Run `tales workspace build {workspace.RootDirectory}` for every error.");
        }

        HashSet<string> current = [];
        Dictionary<string, (string Container, string Stamp)> written = new(StringComparer.Ordinal);
        if (result.Modules.Count > 0)
        {
            Directory.CreateDirectory(packed);
        }

        foreach (WorkspaceBuiltModule module in result.Modules)
        {
            string file = InstalledModules.FileName(module.Manifest.Id, module.Manifest.Version);
            string target = Path.Combine(packed, file);
            string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(module.SourceDirectory));
            string stamp = stamps.TryGetValue(source, out string? known) ? known : Stamp(source, build);
            if (!File.Exists(target)
                || !recorded.TryGetValue(source, out (string Container, string Stamp) was)
                || was.Container != file
                || was.Stamp != stamp)
            {
                string tempTarget = target + ".tmp";
                try
                {
                    if (File.Exists(tempTarget))
                    {
                        File.Delete(tempTarget);
                    }

                    pack(module.StagedDirectory, tempTarget);
                    File.Move(tempTarget, target, overwrite: true);
                }
                catch (Exception ex)
                {
                    try
                    {
                        if (File.Exists(tempTarget))
                        {
                            File.Delete(tempTarget);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup of temp container.
                    }

                    if (TryFindFallbackContainer(packed, source, module.Manifest, module.Manifest.Id, recorded, packedDirectory is null, moduleIdsByDir.Values, out (string Container, string Stamp) prev))
                    {
                        string prevPath = Path.Combine(packed, prev.Container);
                        current.Add(prevPath);
                        written[source] = prev;
                        problems.Add($"Module '{module.Manifest.Id}' failed to pack ({ex.Message}); keeping older container '{prev.Container}' (stale content will be played).");
                    }
                    else
                    {
                        problems.Add($"Module '{module.Manifest.Id}' failed to pack ({ex.Message}); no previous container is available.");
                    }

                    continue;
                }
            }

            current.Add(target);
            written[source] = (file, stamp);
        }

        // Report every authored module that failed validation/build and preserve its last-known-good
        // container (explicitly noting when an older container is kept so stale content is never silent).
        foreach (string sourceDir in stamps.Keys)
        {
            if (written.ContainsKey(sourceDir))
            {
                continue;
            }

            ModuleManifest? manifest = manifestsByDir.GetValueOrDefault(sourceDir);
            string modId = moduleIdsByDir.GetValueOrDefault(sourceDir) ?? Path.GetFileName(sourceDir);
            List<ModuleDiagnostic> modDiags = result.Diagnostics
                .Where(d => string.Equals(d.Module, modId, StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrEmpty(d.Module)
                        && !string.IsNullOrEmpty(d.File)
                        && IsPathWithinDirectory(Path.GetFullPath(Path.Combine(workspace.RootDirectory, d.File)), sourceDir)))
                .ToList();
            string reason = modDiags.Count > 0
                ? Describe(modDiags)
                : result.Diagnostics.Count > 0
                    ? Describe(result.Diagnostics)
                    : "validation or build failed";

            if (TryFindFallbackContainer(packed, sourceDir, manifest, modId, recorded, packedDirectory is null, moduleIdsByDir.Values, out (string Container, string Stamp) prev))
            {
                string prevPath = Path.Combine(packed, prev.Container);
                current.Add(prevPath);
                written[sourceDir] = prev;
                problems.Add($"Module '{modId}' failed to pack ({reason}); keeping older container '{prev.Container}' (stale content will be played).");
            }
            else
            {
                problems.Add($"Module '{modId}' failed to pack ({reason}); no previous container is available.");
            }
        }

        if (result.Modules.Count == 0)
        {
            return;
        }

        // The Game's own .tales/game holds nothing else, so every other container there is stale.
        // In a directory the caller names, only containers this workspace packed there before are
        // ever removed: whatever else it holds isn't the workspace's.
        IEnumerable<string> removable = packedDirectory is null
            ? InstalledModules.In(packed, [])
            : recorded.Values.Select(prev => Path.Combine(packed, prev.Container));
        foreach (string stale in removable.Where(path => !current.Contains(path)).ToList())
        {
            File.Delete(stale);
        }

        WriteStamp(stampPath, workspace.RootDirectory, written);
    }

    private static bool IsPathWithinDirectory(string fullPath, string directory)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(fullPath);
        string normalizedDir = Path.TrimEndingDirectorySeparator(directory);
        return string.Equals(normalizedPath, normalizedDir, StringComparison.Ordinal)
            || normalizedPath.StartsWith(normalizedDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool TryFindFallbackContainer(
        string packed,
        string sourceDir,
        ModuleManifest? manifest,
        string modId,
        Dictionary<string, (string Container, string Stamp)> recorded,
        bool isDesktopGameDir,
        IEnumerable<string> allAuthoredIds,
        out (string Container, string Stamp) found)
    {
        if (recorded.TryGetValue(sourceDir, out (string Container, string Stamp) prev)
            && File.Exists(Path.Combine(packed, prev.Container)))
        {
            found = prev;
            return true;
        }

        if (Directory.Exists(packed))
        {
            if (manifest is not null)
            {
                string expected = InstalledModules.FileName(manifest.Id, manifest.Version);
                if (File.Exists(Path.Combine(packed, expected)))
                {
                    found = (expected, "");
                    return true;
                }
            }

            if (isDesktopGameDir)
            {
                string prefix = modId + "-";
                foreach (string path in InstalledModules.In(packed, []))
                {
                    string fileName = Path.GetFileName(path);
                    if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Ensure we don't steal a container belonging to another authored module with a longer prefix (e.g., foo vs foo-art).
                    bool belongsToOther = allAuthoredIds.Any(other =>
                        !string.Equals(other, modId, StringComparison.OrdinalIgnoreCase)
                        && other.Length > modId.Length
                        && fileName.StartsWith(other + "-", StringComparison.OrdinalIgnoreCase));
                    if (!belongsToOther)
                    {
                        found = (fileName, "");
                        return true;
                    }
                }
            }
        }

        found = default;
        return false;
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

    /// <summary>
    /// What a module's packed container was made from, without reading a file
    /// body: the Tales build, the module's exclusions, and each kept file's
    /// path, size and modified time.
    /// </summary>
    private static string Stamp(string moduleDirectory, string build)
    {
        StringBuilder stamp = new();
        stamp.Append("tales ").Append(build).Append('\n');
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

    /// <summary>
    /// The containers <paramref name="workspaceRoot"/> packed into
    /// <paramref name="directory"/> and still there, as file names, from the
    /// stamp: what <c>tales workspace pack</c> lists for a page.
    /// </summary>
    public static List<string> Packed(string directory, string workspaceRoot) =>
        ReadStamp(Path.Combine(directory, StampFile), workspaceRoot).Values
            .Select(entry => entry.Container)
            .Where(file => File.Exists(Path.Combine(directory, file)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The containers in <paramref name="directory"/> that
    /// <paramref name="workspaceRoot"/> didn't pack or carry there, such as a
    /// built page's <c>product.rpak</c> or another workspace's modules.
    /// Packing there could replace them, so <c>tales workspace pack</c>
    /// refuses such a directory.
    /// </summary>
    public static List<string> Foreign(string directory, string workspaceRoot)
    {
        HashSet<string> owned = Packed(directory, workspaceRoot).ToHashSet(StringComparer.Ordinal);
        owned.UnionWith(CarriedBy(directory, workspaceRoot));
        return InstalledModules.In(directory, [])
            .Select(path => Path.GetFileName(path))
            .Where(file => !owned.Contains(file))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The containers the last <c>tales workspace pack</c> of
    /// <paramref name="workspaceRoot"/> carried into <paramref name="directory"/>
    /// (its <c>workspace.json</c> dependencies, when that list names this
    /// workspace), or none.
    /// </summary>
    public static IReadOnlyList<string> CarriedBy(string directory, string workspaceRoot) =>
        PageWorkspace.Read(directory) is { Workspace: string root } list && root == workspaceRoot
            ? list.Required.Select(file => Path.GetFileName(file)).ToList()
            : [];

    /// <summary>
    /// Copies the containers directly in <paramref name="workspace"/>'s
    /// <c>tales.json</c> module folders (packed modules it requires, such as a
    /// released extension in <c>deps/</c>, which the desktop player opens in
    /// place) into <paramref name="directory"/> beside its packed modules, for
    /// a browser page, each named by its module ID and version, and removes the
    /// ones its last pack carried there that are gone. Returns their file
    /// names. A module version the workspace packs itself is left out, and
    /// when two folders hold the same module version, the first folder's copy
    /// is carried. A copy whose size and modified time match its source is
    /// left as it is. A container that doesn't open is named in
    /// <paramref name="notes"/>.
    /// </summary>
    public static List<string> CarryRequired(Workspace workspace, string directory, IModuleContainerOpener containers, List<string> notes)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        IReadOnlyList<string> earlier = CarriedBy(directory, workspace.RootDirectory);
        HashSet<string> packed = Packed(directory, workspace.RootDirectory).ToHashSet(StringComparer.Ordinal);
        List<string> carried = [];
        foreach (string folder in workspace.ModuleDirectories)
        {
            if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) == target)
            {
                continue;
            }

            foreach (string container in InstalledModules.In(folder, []))
            {
                string? name = ContainerName(container, containers, notes);
                if (name is null || packed.Contains(name) || carried.Contains(name))
                {
                    continue;
                }

                CopyChanged(container, Path.Combine(directory, name));
                carried.Add(name);
            }
        }

        foreach (string name in earlier)
        {
            if (!carried.Contains(name) && !packed.Contains(name))
            {
                File.Delete(Path.Combine(directory, name));
            }
        }

        return carried;
    }

    /// <summary>The file name a page gives <paramref name="container"/>'s module: its ID and version.</summary>
    private static string? ContainerName(string container, IModuleContainerOpener containers, List<string> notes)
    {
        List<ModuleDiagnostic> problems = [];
        try
        {
            using OpenedModuleContainer opened = containers.Open(container);
            if (ManifestReader.Read(opened.Source, problems) is ModuleManifest manifest)
            {
                return InstalledModules.FileName(manifest.Id, manifest.Version);
            }
        }
        catch (IOException exception)
        {
            problems.Add(new ModuleDiagnostic("module.container", exception.Message, File: container));
        }

        notes.Add($"{container} wasn't copied to the page: {(problems.Count > 0 ? problems[0].Message : "it holds no module.json")}");
        return null;
    }

    private static void CopyChanged(string source, string destination)
    {
        FileInfo from = new(source);
        FileInfo to = new(destination);
        if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc)
        {
            return;
        }

        File.Copy(source, destination, overwrite: true);
        File.SetLastWriteTimeUtc(destination, from.LastWriteTimeUtc);
    }

    /// <summary>
    /// The recorded stamp: per authored module directory, its container file
    /// and stamp. Empty when there is none, it doesn't read, or another
    /// workspace wrote it.
    /// </summary>
    /// <summary>
    /// Reads a stamp's module entries. With <paramref name="workspaceRoot"/>, a stamp whose first
    /// line doesn't name that workspace records nothing; without it, any stamp is read.
    /// </summary>
    private static Dictionary<string, (string Container, string Stamp)> ReadStamp(string path, string? workspaceRoot)
    {
        Dictionary<string, (string Container, string Stamp)> recorded = new(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return recorded;
        }

        string[] lines = File.ReadAllLines(path);
        if (workspaceRoot is not null && (lines.Length == 0 || lines[0] != $"workspace\t{workspaceRoot}"))
        {
            return recorded;
        }

        foreach (string line in lines.Where(line => !line.StartsWith("workspace\t", StringComparison.Ordinal)))
        {
            string[] parts = line.Split('\t');
            if (parts.Length == 3)
            {
                recorded[parts[0]] = (parts[1], parts[2]);
            }
        }

        return recorded;
    }

    private static void WriteStamp(string path, string workspaceRoot, Dictionary<string, (string Container, string Stamp)> written)
    {
        File.WriteAllLines(path, written
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}\t{entry.Value.Container}\t{entry.Value.Stamp}")
            .Prepend($"workspace\t{workspaceRoot}"));
    }

    private static string Describe(IEnumerable<ModuleDiagnostic> diagnostics)
    {
        ModuleDiagnostic[] all = diagnostics.ToArray();
        return all.Length == 0
            ? "no tales.json with an authoring section was found."
            : $"{all[0].Message}{(all.Length > 1 ? $" (and {all.Length - 1} more)" : "")}";
    }
}

/// <summary>
/// What a browser page's <c>workspace.json</c> lists: the authored module
/// containers, which take the place of any other copy of their modules; the
/// notes the desktop Game would show for the same workspace; the campaign the
/// page opens when it starts (a web export's), or null for its title screen;
/// and the containers of the modules they require that the page doesn't carry
/// as they are, which go beside the page's own versions.
/// </summary>
public sealed record PageWorkspaceList(List<string> Containers, List<string> Notes, string? Start = null, List<string>? Dependencies = null, string? Workspace = null)
{
    public IReadOnlyList<string> Required => Dependencies ?? [];
}

/// <summary>
/// <c>workspace.json</c>, which <c>tales workspace pack</c> writes beside the
/// containers it packs for a browser page (<c>talesWorkspace.reload()</c>
/// installs them), and <c>tales workspace export --web</c> into the site it
/// writes: a <see cref="PageWorkspaceList"/>.
/// </summary>
public static class PageWorkspace
{
    public const string FileName = "workspace.json";

    public static void Write(string directory, PageWorkspaceList list)
    {
        JsonObject written = new()
        {
            ["modules"] = new JsonArray(list.Containers.Select(file => (JsonNode)file).ToArray()),
            ["notes"] = new JsonArray(list.Notes.Select(note => (JsonNode)note).ToArray()),
        };
        if (list.Required.Count > 0)
        {
            written["dependencies"] = new JsonArray(list.Required.Select(file => (JsonNode)file).ToArray());
        }

        if (list.Start is not null)
        {
            written["start"] = list.Start;
        }

        if (list.Workspace is not null)
        {
            written["workspace"] = list.Workspace;
        }

        File.WriteAllText(Path.Combine(directory, FileName), written.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>
    /// The list in <paramref name="directory"/>, or null when there is none;
    /// a list that doesn't read names no containers and says why in its notes.
    /// </summary>
    public static PageWorkspaceList? Read(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            JsonNode? list = JsonNode.Parse(File.ReadAllText(path));
            string? start = list?["start"] is JsonValue value && value.TryGetValue(out string? campaign) ? campaign : null;
            string? workspace = list?["workspace"] is JsonValue root && root.TryGetValue(out string? owner) ? owner : null;
            return new PageWorkspaceList(Strings(list?["modules"]), Strings(list?["notes"]), start, Strings(list?["dependencies"]), workspace);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException)
        {
            return new PageWorkspaceList([], [$"{path} doesn't read: {exception.Message}"]);
        }
    }

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(item => item?.GetValue<string>()).OfType<string>().ToList() : [];
}
