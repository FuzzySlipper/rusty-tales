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
        (HashSet<string> builtIn, List<(ModuleManifest Manifest, string Container)> required) = ModuleSets.WebDependencies(
            Path.Combine(page, "product.rpak"),
            result.Modules.Select(module => module.SourceDirectory).ToList(),
            workspace.Authoring!.ModuleDirectories,
            domains,
            diagnostics);
        if (diagnostics.Count > 0)
        {
            return null;
        }

        List<(string Id, string Container)> carried = [];
        foreach ((ModuleManifest manifest, string container) in required)
        {
            string key = $"{manifest.Id}@{manifest.Version}";
            if (authored.Contains(manifest.Id) || builtIn.Contains(key) || carried.Any(entry => entry.Container == container))
            {
                continue;
            }

            carried.Add((manifest.Id, container));
        }

        // Only now, with everything to write known, is an earlier export's folder cleared.
        if (!CheckTarget(page, target, workspace, diagnostics))
        {
            return null;
        }

        try
        {
            List<string> written = [];
            foreach (string file in Directory.EnumerateFiles(page, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(page, file);
                if (relative == ListFile)
                {
                    continue;
                }

                Copy(file, target, relative, written);
            }

            List<string> containers = [];
            foreach (string container in exports.Select(export => export.Container).Concat(carried.Select(entry => entry.Container)))
            {
                string name = Path.GetFileName(container);
                Copy(container, target, Path.Combine("modules", name), written);
                containers.Add(name);
            }

            PageWorkspace.Write(Path.Combine(target, "modules"), containers, [], start);
            written.Add(Path.Combine("modules", PageWorkspace.FileName));
            ListContainers(Path.Combine(target, "product-bootstrap.json"), containers);
            File.WriteAllText(
                Path.Combine(target, ListFile),
                new JsonObject { ["files"] = new JsonArray(written.Select(file => (JsonNode)file.Replace('\\', '/')).ToArray()) }
                    .ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            return new WebExported(target, page, containers, start);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Problem($"Can't write the browser export into {target}: {exception.Message}", workspace));
            return null;
        }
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

        return true;
    }

    /// <summary>
    /// A new or empty folder, or one an earlier export wrote: that export's
    /// files are removed (the page's file names change with each build), and
    /// anything else in the folder stays.
    /// </summary>
    private static bool CheckTarget(string page, string target, Workspace workspace, List<ModuleDiagnostic> diagnostics)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        string pageFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(page));
        if (string.Equals(full, pageFull, StringComparison.Ordinal))
        {
            diagnostics.Add(Problem($"--web {target} is the page it copies. Give the export a folder of its own.", workspace));
            return false;
        }

        if (File.Exists(full))
        {
            diagnostics.Add(Problem($"--web {target} is a file. Give the export a folder.", workspace));
            return false;
        }

        if (!Directory.Exists(full) || !Directory.EnumerateFileSystemEntries(full).Any())
        {
            Directory.CreateDirectory(full);
            return true;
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
            foreach (string file in files)
            {
                string path = Path.GetFullPath(Path.Combine(full, file));
                if (path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            File.Delete(list);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Problem($"Can't clear the earlier export in {target}: {exception.Message}", workspace));
            return false;
        }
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
