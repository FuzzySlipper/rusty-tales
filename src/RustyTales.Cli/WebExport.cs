using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>What <c>tales workspace export --web</c> wrote: the folder, the modules it lists for the page and the campaign it opens.</summary>
internal sealed record WebExported(string Directory, string Page, IReadOnlyList<string> Containers, string? Start);

/// <summary>
/// <c>tales workspace export --web &lt;dir&gt;</c>: a folder of static files
/// that plays the workspace's campaign in a browser. It copies a prebuilt Tales
/// page (the release's <c>web/</c>, or <c>--page</c>) and, into its
/// <c>modules/</c>, the exported containers and each module they require that
/// the page doesn't carry built in. <c>product-bootstrap.json</c> lists them,
/// so the page installs them before Tales starts (the Engine's site-listed
/// containers), and <c>modules/workspace.json</c> names the campaign the page
/// opens. The page runs no debug commands: it plays what the site lists.
/// </summary>
internal static class WebExport
{
    /// <summary>The files an export wrote, so the next export into the same folder replaces them and leaves the rest.</summary>
    public const string ListFile = "tales-web-export.json";

    private const string Rule = "workspace.export.web";

    public static WebExported? Write(
        Workspace workspace,
        WorkspaceBuildResult result,
        IReadOnlyList<WorkspaceExport> exports,
        string? pageOption,
        string target,
        string? start,
        DomainRegistry domains,
        List<ModuleDiagnostic> diagnostics)
    {
        string? page = pageOption ?? TalesRelease.Web;
        if (page is null)
        {
            diagnostics.Add(Problem(
                "This tales is a source build, which carries no prebuilt browser page. Build one from the Tales checkout with `rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --web <page>` (without --live-debug) and pass it with --page <page>.",
                workspace));
            return null;
        }

        if (!CheckPage(page, workspace, diagnostics))
        {
            return null;
        }

        HashSet<string> authored = result.Modules.Select(module => module.Manifest.Id).ToHashSet(StringComparer.Ordinal);
        List<ModuleManifest> campaigns = result.Modules.Select(module => module.Manifest).Where(manifest => manifest.Kind == ModuleKind.Campaign).ToList();
        if (start is not null && campaigns.All(campaign => campaign.Id != start))
        {
            string offered = campaigns.Count == 0 ? "none" : string.Join(", ", campaigns.Select(campaign => campaign.Id));
            diagnostics.Add(Problem($"--start {start} isn't a campaign this workspace authors (it authors {offered}).", workspace));
            return null;
        }

        start ??= campaigns.Count == 1 ? campaigns[0].Id : null;
        List<(ModuleManifest Manifest, string Container)> required = ModuleSets.WebDependencies(
            Path.Combine(page, "product.rpak"),
            result.Modules.Select(module => module.SourceDirectory).ToList(),
            workspace.Authoring!.ModuleDirectories,
            domains,
            diagnostics);
        if (diagnostics.Count > 0)
        {
            return null;
        }

        // Each container goes into the site as <id>-<version>.rpak, the name the exports have: two
        // dependency files named alike (deps-rules/module.rpak, deps-art/module.rpak) stay two files.
        // The page keeps one copy of each version, so two different containers of one version can't both go in.
        List<(string Name, string Container)> carried = [];
        foreach ((ModuleManifest manifest, string container) in required)
        {
            string name = InstalledModules.FileName(manifest.Id, manifest.Version);
            if (authored.Contains(manifest.Id) || carried.Contains((name, container)))
            {
                continue;
            }

            if (carried.FirstOrDefault(entry => entry.Name == name) is { Container: string other })
            {
                diagnostics.Add(Problem(
                    $"The campaigns load two different copies of {manifest.Id} {manifest.Version}, from {other} and {container}, and a page holds only one copy of a version. Keep one of them in the workspace's module folders, or give the other a version of its own.",
                    workspace));
                return null;
            }

            carried.Add((name, container));
        }

        // Only now, with everything to write known, is an earlier export's folder cleared.
        // Every file the export will write, so one the author added to the site is never written over;
        // the page's files are listed once, here, and copied from this list.
        List<string> pageFiles = Directory.EnumerateFiles(page, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(page, file).Replace('\\', '/'))
            .Where(relative => relative != ListFile)
            .ToList();
        List<string> planned = pageFiles
            .Concat(exports.Select(export => $"modules/{InstalledModules.FileName(export.Module.Id, export.Module.Version)}"))
            .Concat(carried.Select(entry => $"modules/{entry.Name}"))
            .Append($"modules/{PageWorkspace.FileName}")
            .ToList();
        if (!CheckTarget(page, target, planned, workspace, diagnostics))
        {
            return null;
        }

        try
        {
            List<string> written = [];
            foreach (string relative in pageFiles)
            {
                Copy(Path.Combine(page, relative), target, relative, written);
            }

            List<string> containers = [];
            foreach (WorkspaceExport export in exports)
            {
                containers.Add(CopyContainer(export.Container, InstalledModules.FileName(export.Module.Id, export.Module.Version), target, written));
            }

            // Dependencies go beside the page's own versions: a campaign that needs a built-in version still finds it.
            List<string> dependencies = [];
            foreach ((string name, string container) in carried)
            {
                dependencies.Add(CopyContainer(container, name, target, written));
            }

            PageWorkspace.Write(Path.Combine(target, "modules"), new PageWorkspaceList(containers, [], start, dependencies));
            written.Add(Path.Combine("modules", PageWorkspace.FileName));
            ListContainers(Path.Combine(target, "product-bootstrap.json"), [.. containers, .. dependencies]);
            WriteList(target, written.Select(file => file.Replace('\\', '/')));
            return new WebExported(target, page, [.. containers, .. dependencies], start);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Problem($"Can't write the browser export into {target}: {exception.Message}", workspace));
            return null;
        }
    }

    /// <summary>
    /// Whether the site <paramref name="target"/> and the <paramref name="page"/>
    /// it copies are safe from the build, checked before it runs: neither may
    /// be in the workspace's staging or exports folder, which a build empties,
    /// taking a site there (and files the author added to it), or the page,
    /// along.
    /// </summary>
    public static bool CheckPlaces(string target, string? page, Workspace workspace, List<ModuleDiagnostic> diagnostics)
    {
        // A workspace without an authoring section has no folders to clear: the build says what it lacks.
        if (workspace.Authoring is not AuthoringWorkspace authoring)
        {
            return true;
        }

        bool safe = true;
        foreach ((string? path, string option, string what) in new (string?, string, string)[] { (target, "--web", "the site and anything added to it"), (page, "--page", "the page") })
        {
            if (path is null)
            {
                continue;
            }

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            foreach ((string folder, string field) in new[] { (authoring.ExportsDirectory, "exports"), (authoring.StagingDirectory, "staging") })
            {
                string cleared = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (string.Equals(full, cleared, StringComparison.Ordinal) || full.StartsWith(cleared + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    diagnostics.Add(Problem(
                        $"{option} {path} is inside the workspace's {field} folder ({cleared}), which every build empties, so {what} would be deleted. Move it to a folder outside it, such as {Path.Combine(workspace.RootDirectory, option == "--web" ? "site" : "page")}.",
                        workspace));
                    safe = false;
                }
            }
        }

        return safe;
    }

    /// <summary>A page to copy: a Tales page built without live debug, which would let any script on the page run debug commands.</summary>
    private static bool CheckPage(string page, Workspace workspace, List<ModuleDiagnostic> diagnostics)
    {
        string bootstrap = Path.Combine(page, "product-bootstrap.json");
        if (!File.Exists(bootstrap) || !File.Exists(Path.Combine(page, "product.rpak")))
        {
            diagnostics.Add(Problem($"{page} isn't a browser page: it has no product-bootstrap.json and product.rpak. Pass the folder `rusty build --web <page>` wrote.", workspace));
            return false;
        }

        JsonNode? read;
        try
        {
            read = JsonNode.Parse(File.ReadAllText(bootstrap));
        }
        catch (JsonException exception)
        {
            diagnostics.Add(Problem($"{bootstrap} doesn't read: {exception.Message}", workspace));
            return false;
        }

        if (read?["product"]?["id"]?.GetValue<string>() != "rusty-tales")
        {
            diagnostics.Add(Problem($"{page} is a page of another product ({read?["product"]?["id"]}), not Rusty Tales.", workspace));
            return false;
        }

        if (read["liveDebug"] is JsonValue live && live.TryGetValue(out bool liveDebug) && liveDebug)
        {
            diagnostics.Add(Problem($"{page} was built with --live-debug, so any script on it could run debug commands. Build the page to publish without it: `rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --web <page>`.", workspace));
            return false;
        }

        // The page must be this Tales' own: an older one neither installs the containers its site lists
        // (an Engine before this pin) nor opens the campaign the export names, so it would show an empty title screen.
        string? pair = read["engine"]?["pair"] is JsonValue pairValue && pairValue.TryGetValue(out string? text) ? text : null;
        if (TalesVersion.EngineVersion.Length > 0 && pair != TalesVersion.EngineVersion)
        {
            diagnostics.Add(Problem(
                $"{page} was built on Rusty Engine {pair ?? "(unrecorded)"}, but this tales {TalesVersion.Text} is on {TalesVersion.EngineVersion}. A page from another Tales may not install the exported modules or open the campaign. Use this release's web/ page (omit --page), or rebuild the page from the same Tales checkout: `rusty build --project src/RustyTales.Game/RustyTales.Game.csproj --web <page>`.",
                workspace));
            return false;
        }

        return true;
    }

    /// <summary>
    /// A new or empty folder, or one an earlier export wrote: that export's
    /// files are removed (the page's file names change with each build), and
    /// anything else in the folder stays. A file the earlier export didn't
    /// write that this one would (a <c>CNAME</c> the author added, which the
    /// new page also has) is refused before anything is removed.
    /// </summary>
    private static bool CheckTarget(string page, string target, IReadOnlyList<string> planned, Workspace workspace, List<ModuleDiagnostic> diagnostics)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        string pageFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(page));
        // Nested either way, the export would copy what it writes, or clear and write over the page it copies.
        if (string.Equals(full, pageFull, StringComparison.Ordinal)
            || full.StartsWith(pageFull + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || pageFull.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            string where = string.Equals(full, pageFull, StringComparison.Ordinal) ? "is" : full.Length > pageFull.Length ? "is inside" : "holds";
            diagnostics.Add(Problem($"--web {target} {where} the page it copies ({page}). Give the export a folder of its own, beside the page rather than in it.", workspace));
            return false;
        }

        if (File.Exists(full))
        {
            diagnostics.Add(Problem($"--web {target} is a file. Give the export a folder.", workspace));
            return false;
        }

        try
        {
            if (!Directory.Exists(full) || !Directory.EnumerateFileSystemEntries(full).Any())
            {
                Directory.CreateDirectory(full);
                WriteList(full, planned);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Problem($"Can't write the browser export into {target}: {exception.Message}", workspace));
            return false;
        }

        string list = Path.Combine(full, ListFile);
        if (!File.Exists(list))
        {
            diagnostics.Add(Problem($"--web {target} holds files an export didn't write there. Give the export a new or empty folder, or the folder of an earlier export.", workspace));
            return false;
        }

        try
        {
            JsonNode? read = JsonNode.Parse(File.ReadAllText(list));
            List<string> files = read?["files"] is JsonArray array ? array.Select(item => item?.GetValue<string>()).OfType<string>().ToList() : [];
            HashSet<string> earlier = files.ToHashSet(StringComparer.Ordinal);
            List<string> theirs = planned.SelectMany(file => InTheWay(full, file, earlier)).Distinct(StringComparer.Ordinal).ToList();
            if (theirs.Count > 0)
            {
                diagnostics.Add(Problem(
                    $"--web {target} holds {string.Join(", ", theirs)}, which the earlier export didn't write but which stand where the page would write its files. Move {(theirs.Count == 1 ? "it" : "them")} out of the site, or remove the clashing files from the page, and export again.",
                    workspace));
                return false;
            }

            // The list names everything this export may leave in the folder before anything changes there, so an
            // export that fails part way (a full disk) still owns what it wrote, and the next one clears it.
            WriteList(full, files.Union(planned, StringComparer.Ordinal));
            foreach (string file in files)
            {
                string path = Path.GetFullPath(Path.Combine(full, file));
                if (path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            // A folder where the page now has a file held only the earlier export's files: what is left of it is empty folders.
            foreach (string file in planned)
            {
                string path = Path.Combine(full, file);
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Problem($"Can't clear the earlier export in {target}: {exception.Message}", workspace));
            return false;
        }
    }

    /// <summary>
    /// What in the site, other than the earlier export's own files, would stop
    /// <paramref name="file"/> being written: a file at its path, a folder
    /// there holding other files, or a file where one of its folders goes.
    /// </summary>
    private static IEnumerable<string> InTheWay(string site, string file, HashSet<string> earlier)
    {
        string path = Path.Combine(site, file);
        if (File.Exists(path) && !earlier.Contains(file))
        {
            yield return file;
        }

        if (Directory.Exists(path))
        {
            foreach (string inside in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(site, inside).Replace('\\', '/');
                if (!earlier.Contains(relative))
                {
                    yield return relative;
                }
            }
        }

        string[] parts = file.Split('/');
        for (int depth = 1; depth < parts.Length; depth++)
        {
            string folder = string.Join('/', parts[..depth]);
            if (File.Exists(Path.Combine(site, folder)) && !earlier.Contains(folder))
            {
                yield return folder;
            }
        }
    }

    /// <summary>
    /// Writes the list of the files an export owns in <paramref name="site"/>:
    /// into a file of its own made beside it (never one already there), then
    /// moved over it, so a write that fails (a full disk) leaves the last list
    /// whole for the next export.
    /// </summary>
    private static void WriteList(string site, IEnumerable<string> files)
    {
        string list = Path.Combine(site, ListFile);
        string next = Path.Combine(site, $"{ListFile}.{Guid.NewGuid():N}.next");
        bool made = false;
        try
        {
            using (FileStream stream = new(next, FileMode.CreateNew, FileAccess.Write))
            {
                made = true;
                using StreamWriter writer = new(stream);
                writer.Write(new JsonObject { ["files"] = new JsonArray(files.Select(file => (JsonNode)file).ToArray()) }
                    .ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }

            File.Move(next, list, overwrite: true);
            made = false;
        }
        finally
        {
            if (made)
            {
                File.Delete(next);
            }
        }
    }

    private static string CopyContainer(string container, string name, string target, List<string> written)
    {
        Copy(container, target, Path.Combine("modules", name), written);
        return name;
    }

    private static void Copy(string source, string target, string relative, List<string> written)
    {
        string destination = Path.Combine(target, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        written.Add(relative);
    }

    /// <summary>The page installs what its bootstrap's <c>containers</c> lists, before Tales starts, from its own site.</summary>
    private static void ListContainers(string bootstrap, IReadOnlyList<string> containers)
    {
        JsonObject read = JsonNode.Parse(File.ReadAllText(bootstrap))!.AsObject();
        read["containers"] = new JsonArray(containers
            .Append(PageWorkspace.FileName)
            .Select(name => (JsonNode)$"modules/{name}")
            .ToArray());
        File.WriteAllText(bootstrap, read.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static ModuleDiagnostic Problem(string message, Workspace workspace) =>
        new(Rule, message, File: workspace.ManifestPath);
}
