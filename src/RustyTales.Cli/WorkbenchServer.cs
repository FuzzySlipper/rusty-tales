using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RustyTales.Core.Authoring;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// Lightweight local HTTP server backing <c>tales workbench</c>: serves the
/// embedded Studio SPA for every module in its search directories, each at
/// <c>/m/&lt;id&gt;/</c> with its own API under <c>/m/&lt;id&gt;/api/</c>
/// (<see cref="WorkbenchModule"/>, opened on first use). <c>/api/modules</c>
/// lists them; <c>/</c> and <c>/api/...</c> stand for the default module,
/// the one given on the command line or else the first campaign.
/// </summary>
internal sealed class WorkbenchServer : IDisposable
{
    private const string ModulePrefix = "/m/";
    private static readonly object PortBindLock = new();

    private readonly string? _defaultPath;
    private readonly IReadOnlyList<string> _searchDirectories;
    private readonly IReadOnlyList<string> _extensions;
    private readonly DomainRegistry _domains;
    private readonly string? _reviewsPath;
    private readonly string? _gameProject;
    private readonly string? _puppetsDir;
    private readonly string? _childBindHost;
    private readonly bool _loopbackOnly;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _modulesLock = new();
    private readonly Dictionary<string, WorkbenchModule> _open = [];
    private readonly WorkbenchModule _default;
    private Task? _loop;

    /// <param name="modulePath">The default module, or null for the first campaign found in <paramref name="searchDirectories"/>.</param>
    /// <param name="searchDirectories">Where to find the modules the Studio lists and opens, and their requirements.</param>
    /// <param name="reviewsPath">The review store for the default module (others use their own default).</param>
    /// <param name="puppetsDir">The puppet-studio workspace for the default module (others look in their own <c>source/puppets</c>).</param>
    public WorkbenchServer(
        string? modulePath,
        IReadOnlyList<string> searchDirectories,
        IReadOnlyList<string> extensions,
        DomainRegistry domains,
        string host = "127.0.0.1",
        int port = 4173,
        string? reviewsPath = null,
        string? gameProject = null,
        string? puppetsDir = null)
    {
        _defaultPath = modulePath is null ? null : Path.GetFullPath(modulePath);
        _searchDirectories = searchDirectories.ToList();
        _extensions = extensions.ToList();
        _domains = domains;
        _reviewsPath = reviewsPath;
        _gameProject = gameProject;
        _puppetsDir = puppetsDir;

        string defaultPath = _defaultPath
            ?? FirstCampaign()
            ?? throw new InvalidOperationException($"No modules were found in {string.Join(", ", _searchDirectories)}. Give a module path or a --modules directory that holds module folders.");

        // Off loopback, the playtest game and puppet-studio listen on every interface so the browser can load them.
        _loopbackOnly = host is "127.0.0.1" or "localhost" or "::1";
        _childBindHost = _loopbackOnly ? null : "0.0.0.0";
        // Bind wildcard host prefix so reverse proxies (e.g. Caddy / Asset Studio Hub over HTTPS)
        // forwarding a public Host header are accepted instead of rejected with HttpListener's 404;
        // loopback-only requests are still enforced by RemoteEndPoint in HandleRequest.
        string prefixHost = "*";
        string displayHost = host is "0.0.0.0" or "*" or "+" ? "127.0.0.1" : host;
        (_listener, Port) = BindListener(prefixHost, port);
        Url = $"http://{displayHost}:{Port}/";

        _default = Open(defaultPath, isDefault: true);
        _open[_default.Id] = _default;
    }

    public int Port { get; }

    /// <summary>The server's root; the default module's Studio redirects from here.</summary>
    public string Url { get; }

    /// <summary>The default module's graph.</summary>
    public ModuleGraph CurrentGraph => _default.CurrentGraph;

    /// <summary>The Studio URL of module <paramref name="id"/>.</summary>
    public string ModuleUrl(string id) => $"{Url}m/{Uri.EscapeDataString(id)}/";

    public void Start()
    {
        _loop ??= Task.Run(() => ServeLoopAsync(_cts.Token));
    }

    /// <summary>Reloads the default module from disk.</summary>
    public ModuleGraph Reload() => _default.Reload();

    /// <summary>
    /// Every module the Studio can open, by ID: the default module's own
    /// directory first, then each search directory's module folders in
    /// name order. Read fresh each time, so modules added since start show up.
    /// </summary>
    public List<(ModuleManifest Manifest, string Path)> Catalogue()
    {
        List<string> roots = [.. _searchDirectories];
        if (_defaultPath is not null && Path.GetDirectoryName(_defaultPath) is string parent && !roots.Contains(parent))
        {
            roots.Insert(0, parent);
        }

        List<(ModuleManifest, string)> found = [];
        HashSet<string> ids = [];
        if (_defaultPath is not null && Directory.Exists(_defaultPath) && ManifestReader.Read(_defaultPath, []) is ModuleManifest own && ids.Add(own.Id))
        {
            found.Add((own, _defaultPath));
        }

        foreach (string root in roots.Where(Directory.Exists))
        {
            foreach (string directory in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            {
                if (File.Exists(Path.Combine(directory, "module.json"))
                    && ManifestReader.Read(directory, []) is ModuleManifest manifest
                    && ids.Add(manifest.Id))
                {
                    found.Add((manifest, directory));
                }
            }
        }

        return found;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            if (_listener.IsListening)
            {
                _listener.Stop();
            }

            _listener.Close();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or HttpListenerException)
        {
        }

        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        lock (_modulesLock)
        {
            foreach (WorkbenchModule module in _open.Values)
            {
                module.Dispose();
            }

            _open.Clear();
        }

        _cts.Dispose();
    }

    private static (HttpListener Listener, int Port) BindListener(string prefixHost, int requestedPort)
    {
        if (requestedPort != 0)
        {
            HttpListener fixedListener = new();
            fixedListener.Prefixes.Add($"http://{prefixHost}:{requestedPort}/");
            fixedListener.Start();
            return (fixedListener, requestedPort);
        }

        lock (PortBindLock)
        {
            HttpListenerException? lastError = null;
            for (int attempt = 0; attempt < 16; attempt++)
            {
                int candidate = PickFreePort();
                HttpListener listener = new();
                listener.Prefixes.Add($"http://{prefixHost}:{candidate}/");
                try
                {
                    listener.Start();
                    return (listener, candidate);
                }
                catch (HttpListenerException exception)
                {
                    lastError = exception;
                    try
                    {
                        listener.Close();
                    }
                    catch
                    {
                    }
                }
            }

            throw (Exception?)lastError ?? new InvalidOperationException("Could not bind an ephemeral loopback port.");
        }
    }

    private string? FirstCampaign()
    {
        List<(ModuleManifest Manifest, string Path)> catalogue = Catalogue();
        return catalogue.FirstOrDefault(entry => entry.Manifest.Kind == ModuleKind.Campaign).Path
            ?? catalogue.FirstOrDefault().Path;
    }

    private WorkbenchModule Open(string path, bool isDefault)
    {
        return new WorkbenchModule(
            path,
            _searchDirectories,
            _extensions,
            _domains,
            ModuleUrl,
            Port,
            isDefault ? _reviewsPath : null,
            _gameProject,
            isDefault ? _puppetsDir : null,
            _childBindHost);
    }

    /// <summary>The open module <paramref name="id"/>, opening it from the catalogue on first use; null when no module has that ID.</summary>
    private WorkbenchModule? Module(string id)
    {
        lock (_modulesLock)
        {
            if (_open.TryGetValue(id, out WorkbenchModule? open))
            {
                return open;
            }

            if (Catalogue().FirstOrDefault(entry => entry.Manifest.Id == id).Path is not string path)
            {
                return null;
            }

            WorkbenchModule module = Open(path, isDefault: false);
            _open[module.Id] = module;
            return module;
        }
    }

    private async Task ServeLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleRequest(context), token);
        }
    }

    private void HandleRequest(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;
        try
        {
            if (_loopbackOnly
                && request.RemoteEndPoint?.Address is IPAddress remote
                && !IPAddress.IsLoopback(remote))
            {
                WriteJson(response, 403, new { ok = false, error = "Workbench is bound to loopback only." });
                return;
            }

            string path = request.Url?.AbsolutePath ?? "/";
            WorkbenchModule module = _default;
            if (path.StartsWith(ModulePrefix, StringComparison.Ordinal))
            {
                string rest = path[ModulePrefix.Length..];
                int slash = rest.IndexOf('/');
                string id = Uri.UnescapeDataString(slash < 0 ? rest : rest[..slash]);
                if (slash < 0)
                {
                    Redirect(response, $"{ModulePrefix}{Uri.EscapeDataString(id)}/{request.Url?.Query}");
                    return;
                }

                if (Module(id) is not WorkbenchModule found)
                {
                    WriteJson(response, 404, new { ok = false, error = $"No module '{id}' in {string.Join(", ", _searchDirectories)}; /api/modules lists the modules this Workbench can open." });
                    return;
                }

                module = found;
                path = rest[slash..];
            }
            else if (path is "/" or "/index.html")
            {
                Redirect(response, $"{ModulePrefix}{Uri.EscapeDataString(_default.Id)}/{request.Url?.Query}");
                return;
            }

            if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                response.Headers["Access-Control-Allow-Origin"] = "*";
                response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
                response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
                if (request.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    response.StatusCode = 204;
                    return;
                }
            }

            switch (path)
            {
                case "/" or "/index.html":
                    WriteEmbedded(response, "index.html", "text/html; charset=utf-8");
                    return;
                case "/workbench.css":
                    WriteEmbedded(response, "workbench.css", "text/css; charset=utf-8");
                    return;
                case "/workbench.js":
                    WriteEmbedded(response, "workbench.js", "application/javascript; charset=utf-8");
                    return;
                case "/procgen.js":
                    WriteEmbedded(response, "procgen.js", "application/javascript; charset=utf-8");
                    return;
                case "/api/modules":
                    WriteModules(response);
                    return;
                case "/api/wall-sets":
                    WriteWallSets(response);
                    return;
            }

            const string vendorPrefix = "/vendor/asset-studio/";
            if (path.StartsWith(vendorPrefix, StringComparison.Ordinal))
            {
                string fileName = path[vendorPrefix.Length..];
                if (!string.IsNullOrEmpty(fileName) && !fileName.Contains('/') && !fileName.Contains(".."))
                {
                    string ct = Path.GetExtension(fileName).ToLowerInvariant() switch
                    {
                        ".mjs" or ".js" => "text/javascript; charset=utf-8",
                        ".css" => "text/css; charset=utf-8",
                        ".html" => "text/html; charset=utf-8",
                        ".json" => "application/json; charset=utf-8",
                        _ => "application/octet-stream",
                    };
                    WriteEmbedded(response, $"vendor.asset-studio.{fileName}", ct);
                    return;
                }
            }

            const string pluginPrefix = "/plugin/";
            if (path.StartsWith(pluginPrefix, StringComparison.Ordinal))
            {
                string fileName = path[pluginPrefix.Length..];
                if (!string.IsNullOrEmpty(fileName) && !fileName.Contains('/') && !fileName.Contains(".."))
                {
                    string ct = Path.GetExtension(fileName).ToLowerInvariant() switch
                    {
                        ".mjs" or ".js" => "text/javascript; charset=utf-8",
                        ".css" => "text/css; charset=utf-8",
                        ".html" => "text/html; charset=utf-8",
                        ".json" => "application/json; charset=utf-8",
                        _ => "application/octet-stream",
                    };
                    response.Headers["Access-Control-Allow-Origin"] = "*";
                    WriteEmbedded(response, $"plugin.{fileName}", ct);
                    return;
                }
            }

            if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                module.Handle(request, response, path);
                return;
            }

            WriteJson(response, 404, new { ok = false, error = $"Unknown endpoint '{path}'." });
        }
        catch (Exception exception)
        {
            try
            {
                WriteJson(response, 500, new { ok = false, error = exception.Message });
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch
            {
            }
        }
    }

    private void WriteModules(HttpListenerResponse response)
    {
        HashSet<string> open;
        lock (_modulesLock)
        {
            open = [.. _open.Keys];
        }

        WriteJson(response, 200, new
        {
            ok = true,
            defaultModule = _default.Id,
            modules = Catalogue().Select(entry => new
            {
                id = entry.Manifest.Id,
                kind = entry.Manifest.Kind.ToString().ToLowerInvariant(),
                title = entry.Manifest.Title,
                version = entry.Manifest.Version.ToString(),
                requires = entry.Manifest.Requires.Select(r => r.Id),
                path = entry.Path,
                url = ModuleUrl(entry.Manifest.Id),
                open = open.Contains(entry.Manifest.Id),
            }),
        });
    }

    private void WriteWallSets(HttpListenerResponse response)
    {
        List<WallSetCatalogEntry> wallSets = DiscoverWallSets(Catalogue());
        WriteJson(response, 200, new
        {
            ok = true,
            defaultModule = _default.Id,
            wallSets,
        });
    }

    internal sealed record WallSetCatalogEntry(
        string Id,
        string QualifiedId,
        string ModuleId,
        string Label,
        string File,
        string ImageUrl,
        int? Width,
        int? Height,
        Dictionary<string, int[]> Regions,
        string? Status,
        IReadOnlyList<string> Envs,
        string? Notes,
        string Source);

    internal static List<WallSetCatalogEntry> DiscoverWallSets(IReadOnlyList<(ModuleManifest Manifest, string Path)> catalogue)
    {
        List<WallSetCatalogEntry> results = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach ((ModuleManifest manifest, string moduleDir) in catalogue)
        {
            if (!Directory.Exists(moduleDir))
            {
                continue;
            }

            Dictionary<string, SourceWallSetMeta> sourceMeta = ReadSourceWallSets(moduleDir);

            // 1. Scan module runtime asset definitions (media: "image" with wall_set regions).
            foreach (string jsonFile in EnumerateModuleDefinitionFiles(moduleDir))
            {
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(File.ReadAllText(jsonFile));
                }
                catch (Exception)
                {
                    continue;
                }

                using (doc)
                {
                    foreach (JsonElement item in EnumerateDefinitionElements(doc.RootElement))
                    {
                        if (!item.TryGetProperty("type", out JsonElement typeEl)
                            || !string.Equals(typeEl.GetString(), "asset", StringComparison.Ordinal)
                            || !item.TryGetProperty("media", out JsonElement mediaEl)
                            || !string.Equals(mediaEl.GetString(), "image", StringComparison.Ordinal)
                            || !item.TryGetProperty("id", out JsonElement idEl)
                            || idEl.GetString() is not string id
                            || !item.TryGetProperty("file", out JsonElement fileEl)
                            || fileEl.GetString() is not string file
                            || !item.TryGetProperty("regions", out JsonElement regionsEl)
                            || regionsEl.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        Dictionary<string, int[]> regions = ParseRegions(regionsEl);
                        if (!IsWallSetRegions(regions))
                        {
                            continue;
                        }

                        string qualifiedId = $"{manifest.Id}:{id}";
                        if (!seen.Add(qualifiedId))
                        {
                            continue;
                        }

                        sourceMeta.TryGetValue(id, out SourceWallSetMeta? meta);
                        string normFile = file.Replace('\\', '/').TrimStart('/');
                        (int? w, int? h) = TryReadImageDimensions(Path.Combine(moduleDir, normFile));
                        results.Add(new WallSetCatalogEntry(
                            Id: id,
                            QualifiedId: qualifiedId,
                            ModuleId: manifest.Id,
                            Label: meta?.Label ?? HumanizeId(id),
                            File: normFile,
                            ImageUrl: ModuleFileUrl(manifest.Id, normFile),
                            Width: w,
                            Height: h,
                            Regions: regions,
                            Status: meta?.Status,
                            Envs: meta?.Envs ?? [],
                            Notes: meta?.Notes,
                            Source: "asset"));
                    }
                }
            }

            // 2. Include any entries from source/wall_sets.json whose atlas exists on disk
            // even if not yet registered as a runtime asset definition.
            foreach ((string id, SourceWallSetMeta meta) in sourceMeta)
            {
                string qualifiedId = $"{manifest.Id}:{id}";
                if (seen.Contains(qualifiedId) || string.IsNullOrWhiteSpace(meta.Atlas) || !IsWallSetRegions(meta.Regions))
                {
                    continue;
                }

                string normFile = meta.Atlas.Replace('\\', '/').TrimStart('/');
                string fullPath = Path.Combine(moduleDir, normFile);
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                seen.Add(qualifiedId);
                (int? w, int? h) = TryReadImageDimensions(fullPath);
                results.Add(new WallSetCatalogEntry(
                    Id: id,
                    QualifiedId: qualifiedId,
                    ModuleId: manifest.Id,
                    Label: meta.Label ?? HumanizeId(id),
                    File: normFile,
                    ImageUrl: ModuleFileUrl(manifest.Id, normFile),
                    Width: w,
                    Height: h,
                    Regions: meta.Regions,
                    Status: meta.Status,
                    Envs: meta.Envs,
                    Notes: meta.Notes,
                    Source: "source/wall_sets.json"));
            }
        }

        return results;
    }

    private sealed record SourceWallSetMeta(
        string? Label,
        string? Atlas,
        Dictionary<string, int[]> Regions,
        string? Status,
        IReadOnlyList<string> Envs,
        string? Notes);

    private static Dictionary<string, SourceWallSetMeta> ReadSourceWallSets(string moduleDir)
    {
        Dictionary<string, SourceWallSetMeta> map = new(StringComparer.Ordinal);
        string path = Path.Combine(moduleDir, "source", "wall_sets.json");
        if (!File.Exists(path))
        {
            return map;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("sets", out JsonElement setsEl) || setsEl.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (JsonElement item in setsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("id", out JsonElement idEl)
                    || idEl.GetString() is not string id)
                {
                    continue;
                }

                string? label = item.TryGetProperty("label", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
                string? atlas = item.TryGetProperty("atlas", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
                string? status = item.TryGetProperty("status", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
                string? notes = item.TryGetProperty("notes", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                List<string> envs = [];
                if (item.TryGetProperty("envs", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement env in eEl.EnumerateArray())
                    {
                        if (env.ValueKind == JsonValueKind.String && env.GetString() is string s)
                        {
                            envs.Add(s);
                        }
                    }
                }

                Dictionary<string, int[]> regions = item.TryGetProperty("regions", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Object
                    ? ParseRegions(rEl)
                    : [];
                map[id] = new SourceWallSetMeta(label, atlas, regions, status, envs, notes);
            }
        }
        catch (Exception)
        {
        }

        return map;
    }

    private static IEnumerable<string> EnumerateModuleDefinitionFiles(string moduleDir)
    {
        Stack<string> pending = new();
        pending.Push(moduleDir);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            foreach (string file in Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(file);
                if (dir == moduleDir && name is "module.json" or "asset-studio.json" or "tales.json" or "package.json" or "tsconfig.json")
                {
                    continue;
                }

                yield return file;
            }

            foreach (string sub in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
            {
                string folder = Path.GetFileName(sub);
                if (folder is "source" or "scripts" or "native" or "exports" or ".git" or ".tales" or "node_modules")
                {
                    continue;
                }

                pending.Push(sub);
            }
        }
    }

    private static IEnumerable<JsonElement> EnumerateDefinitionElements(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in root.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    yield return item;
                }
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            yield return root;
        }
    }

    private static Dictionary<string, int[]> ParseRegions(JsonElement regionsEl)
    {
        Dictionary<string, int[]> regions = new(StringComparer.Ordinal);
        foreach (JsonProperty prop in regionsEl.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() == 4)
            {
                int[] rect = new int[4];
                bool ok = true;
                for (int i = 0; i < 4; i++)
                {
                    if (!prop.Value[i].TryGetInt32(out rect[i]))
                    {
                        ok = false;
                        break;
                    }
                }

                if (ok && rect[2] > 0 && rect[3] > 0)
                {
                    regions[prop.Name] = rect;
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object
                && prop.Value.TryGetProperty("x", out JsonElement xEl) && xEl.TryGetInt32(out int x)
                && prop.Value.TryGetProperty("y", out JsonElement yEl) && yEl.TryGetInt32(out int y)
                && ((prop.Value.TryGetProperty("w", out JsonElement wEl) && wEl.TryGetInt32(out int w))
                    || (prop.Value.TryGetProperty("width", out wEl) && wEl.TryGetInt32(out w)))
                && ((prop.Value.TryGetProperty("h", out JsonElement hEl) && hEl.TryGetInt32(out int h))
                    || (prop.Value.TryGetProperty("height", out hEl) && hEl.TryGetInt32(out h)))
                && w > 0 && h > 0)
            {
                regions[prop.Name] = [x, y, w, h];
            }
        }

        return regions;
    }

    private static bool IsWallSetRegions(Dictionary<string, int[]> regions) =>
        regions.ContainsKey("wall")
        && (regions.ContainsKey("door") || regions.ContainsKey("floor") || regions.ContainsKey("ceiling"));

    private static string ModuleFileUrl(string moduleId, string relativeFile)
    {
        string encodedPath = string.Join("/", relativeFile.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return $"/m/{Uri.EscapeDataString(moduleId)}/api/module-file/{Uri.EscapeDataString(moduleId)}/{encodedPath}";
    }

    private static string HumanizeId(string id) =>
        string.Join(" ", id.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static (int? Width, int? Height) TryReadImageDimensions(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return (null, null);
        }

        try
        {
            using FileStream stream = File.OpenRead(fullPath);
            Span<byte> header = stackalloc byte[24];
            if (stream.Read(header) < 24)
            {
                return (null, null);
            }

            // PNG signature + IHDR chunk dimensions at bytes 16..23 (big-endian uint32).
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                && header[12] == (byte)'I' && header[13] == (byte)'H' && header[14] == (byte)'D' && header[15] == (byte)'R')
            {
                int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
                int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
                if (width > 0 && height > 0)
                {
                    return (width, height);
                }
            }
        }
        catch (IOException)
        {
        }

        return (null, null);
    }

    private static void Redirect(HttpListenerResponse response, string location)
    {
        response.StatusCode = 302;
        response.Headers["Location"] = location;
    }

    private static void WriteEmbedded(HttpListenerResponse response, string fileName, string contentType)
    {
        Assembly assembly = typeof(WorkbenchServer).Assembly;
        string resourceName = $"RustyTales.Cli.Workbench.{fileName}";
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            WriteJson(response, 500, new { ok = false, error = $"Missing embedded Workbench asset '{resourceName}'." });
            return;
        }

        using MemoryStream copy = new();
        stream.CopyTo(copy);
        byte[] bytes = copy.ToArray();
        response.StatusCode = 200;
        response.ContentType = contentType;
        response.Headers["Cache-Control"] = "no-cache";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    internal static void WriteJson(HttpListenerResponse response, int statusCode, object payload)
    {
        WriteRawJson(response, statusCode, JsonSerializer.Serialize(payload, ModuleGraphBuilder.JsonOptions));
    }

    internal static void WriteRawJson(HttpListenerResponse response, int statusCode, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers["Cache-Control"] = "no-cache";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static int PickFreePort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
