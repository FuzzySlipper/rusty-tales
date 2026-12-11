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
        _childBindHost = host is "127.0.0.1" or "localhost" or "::1" ? null : "0.0.0.0";
        string prefixHost = host is "0.0.0.0" or "*" ? "+" : host;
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
