using System.Net;
using System.Text.Json;
using RustyTales.Core.Authoring;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using static RustyTales.Cli.WorkbenchServer;

namespace RustyTales.Cli;

/// <summary>
/// One module open in the Workbench: its loaded set and graph, review pins,
/// live game state, and the playtest and puppet-studio sessions started for
/// it. <see cref="WorkbenchServer"/> opens one on first use and routes
/// <c>/m/&lt;id&gt;/api/...</c> to it.
/// </summary>
internal sealed partial class WorkbenchModule : IDisposable
{
    private readonly string _modulePath;
    private readonly IReadOnlyList<string> _searchDirectories;
    private readonly IReadOnlyList<string> _extensions;
    private readonly DomainRegistry _domains;
    private readonly object _stateLock = new();
    private readonly ReviewStore _reviews;
    private readonly PlaytestSession _playtest;
    private readonly PuppetStudioSession _puppets;

    private ModuleSet _set;
    private ModuleGraph _graph;
    private string? _liveStateJson;

    /// <param name="childBindHost">Where the playtest game and puppet-studio listen (0.0.0.0 when the Workbench serves the LAN), or null for loopback.</param>
    /// <param name="urlFor">A module's Studio URL by ID; a playtest posts this module's live state back to it.</param>
    public WorkbenchModule(
        string modulePath,
        IReadOnlyList<string> searchDirectories,
        IReadOnlyList<string> extensions,
        DomainRegistry domains,
        Func<string, string> urlFor,
        int port,
        string? reviewsPath,
        string? gameProject,
        string? puppetsDir,
        string? childBindHost)
    {
        _modulePath = Path.GetFullPath(modulePath);
        _searchDirectories = searchDirectories;
        _extensions = extensions;
        _domains = domains;
        (_set, _graph) = LoadNow();
        Id = _graph.Module.Id;
        Url = urlFor(Id);
        _reviews = new ReviewStore(reviewsPath ?? ReviewStore.DefaultPathFor(_modulePath, Id), Id);
        _playtest = new PlaytestSession(_modulePath, Id, _graph.Module.Kind, Url, port, gameProject, childBindHost);
        _puppets = new PuppetStudioSession(_modulePath, puppetsDir, childBindHost ?? "127.0.0.1");
    }

    public string Id { get; }

    public string Url { get; }

    public ModuleGraph CurrentGraph
    {
        get
        {
            lock (_stateLock)
            {
                return _graph;
            }
        }
    }

    public ModuleGraph Reload()
    {
        (ModuleSet set, ModuleGraph graph) = LoadNow();
        lock (_stateLock)
        {
            _set = set;
            _graph = graph;
        }

        return graph;
    }

    /// <summary>Answers one of this module's <c>/api/...</c> requests; <paramref name="path"/> starts at <c>/api/</c>.</summary>
    public void Handle(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        if (path == "/api/health")
        {
            (ModuleSet set, ModuleGraph graph) = Snapshot();
            ReviewCounts reviewCounts = ReviewResolver.Summarize(ReviewResolver.ResolveAll(_reviews.List(), set, graph));
            WriteJson(response, 200, new
            {
                ok = true,
                module = graph.Module.Id,
                version = graph.Module.Version,
                kind = graph.Module.Kind,
                title = graph.Module.Title,
                isValid = graph.Module.IsValid,
                areas = graph.Counts.Areas,
                events = graph.Counts.Events,
                scenes = graph.Counts.Scenes,
                issues = graph.Counts.Issues,
                reviews = reviewCounts,
            });
            return;
        }

        if (path == "/api/reviews" || path.StartsWith("/api/reviews/", StringComparison.Ordinal))
        {
            HandleReviews(request, response, path);
            return;
        }

        if (path == "/api/live-state")
        {
            HandleLiveState(request, response);
            return;
        }

        if (path.StartsWith("/api/playtest/", StringComparison.Ordinal))
        {
            HandlePlaytest(request, response, path);
            return;
        }

        if (path.StartsWith("/api/puppets/", StringComparison.Ordinal))
        {
            HandlePuppets(request, response, path);
            return;
        }

        if (path == "/api/fx" || path.StartsWith("/api/fx/", StringComparison.Ordinal))
        {
            HandleFx(request, response, path);
            return;
        }

        if (path == "/api/procgen" || path.StartsWith("/api/procgen/", StringComparison.Ordinal))
        {
            HandleProcgen(request, response, path);
            return;
        }

        if (path == "/api/attachments/nudge" && request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            HandleAttachmentNudge(request, response);
            return;
        }

        if (path == "/api/graph")
        {
            bool reload = string.Equals(request.QueryString["reload"], "1", StringComparison.Ordinal)
                || string.Equals(request.QueryString["reload"], "true", StringComparison.OrdinalIgnoreCase);
            ModuleGraph graph = reload ? Reload() : CurrentGraph;
            WriteRawJson(response, 200, JsonSerializer.Serialize(graph, ModuleGraphBuilder.JsonOptions));
            return;
        }

        if (path == "/api/reload" && request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            ModuleGraph graph = Reload();
            WriteRawJson(response, 200, JsonSerializer.Serialize(graph, ModuleGraphBuilder.JsonOptions));
            return;
        }

        if (path == "/api/definition")
        {
            HandleDefinition(request, response);
            return;
        }

        if (path.StartsWith("/api/asset/", StringComparison.Ordinal))
        {
            HandleAsset(path["/api/asset/".Length..], response);
            return;
        }

        if (path.StartsWith("/api/module-file/", StringComparison.Ordinal))
        {
            HandleModuleFile(path["/api/module-file/".Length..], response);
            return;
        }

        WriteJson(response, 404, new { ok = false, error = $"Unknown endpoint '{path}'." });
    }

    public void Dispose()
    {
        _playtest.Dispose();
        _puppets.Dispose();
    }

    private (ModuleSet Set, ModuleGraph Graph) LoadNow()
    {
        ModuleSet set = ModuleSets.Load(_modulePath, _searchDirectories, _domains, _extensions);
        return (set, ModuleGraphBuilder.Build(set));
    }

    private (ModuleSet Set, ModuleGraph Graph) Snapshot()
    {
        lock (_stateLock)
        {
            return (_set, _graph);
        }
    }

    private void HandleReviews(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        (ModuleSet set, ModuleGraph graph) = Snapshot();
        string method = request.HttpMethod.ToUpperInvariant();

        if (path == "/api/reviews" && method == "GET")
        {
            List<ResolvedReviewPin> all = ReviewResolver.ResolveAll(_reviews.List(), set, graph);
            List<ResolvedReviewPin> filtered = ReviewCommand.FilterPins(all, request.QueryString["status"], request.QueryString["kind"]);
            ReviewCounts counts = ReviewResolver.Summarize(all);
            WriteRawJson(response, 200, JsonSerializer.Serialize(new
            {
                ok = true,
                module = graph.Module.Id,
                storePath = _reviews.FilePath,
                counts,
                pins = filtered,
            }, ReviewStore.JsonOptions));
            return;
        }

        if (path == "/api/reviews" && method == "POST")
        {
            using StreamReader reader = new(request.InputStream, request.ContentEncoding);
            string body = reader.ReadToEnd();
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException exception)
            {
                WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                return;
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                string? kind = root.TryGetProperty("targetKind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : null;
                string? target = root.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                string? status = root.TryGetProperty("status", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
                string note = root.TryGetProperty("note", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                string author = root.TryGetProperty("author", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "human" : "human";

                if (!ReviewTargetKinds.IsValid(kind) || string.IsNullOrWhiteSpace(target) || !ReviewStatuses.IsValid(status))
                {
                    WriteJson(response, 400, new { ok = false, error = "targetKind, target, and valid status (needs-fix, approved, question, resolved) are required." });
                    return;
                }

                ReviewResolver.TargetMeta meta = ReviewResolver.DescribeTarget(kind!, target!, set, graph);
                ReviewPin saved = _reviews.Upsert(kind!, target!, status!, note, author, meta.Revision, meta.AreaId, meta.Cell, meta.DoorId, meta.EventId);
                ResolvedReviewPin resolved = ReviewResolver.Resolve(saved, set, graph);
                ReviewCounts counts = ReviewResolver.Summarize(ReviewResolver.ResolveAll(_reviews.List(), set, graph));
                WriteRawJson(response, 200, JsonSerializer.Serialize(new { ok = true, pin = resolved, counts }, ReviewStore.JsonOptions));
                return;
            }
        }

        if (path == "/api/reviews/clear" && method == "POST")
        {
            string statusFilter = ReviewStatuses.Resolved;
            using (StreamReader reader = new(request.InputStream, request.ContentEncoding))
            {
                string body = reader.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("status", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String)
                        {
                            statusFilter = stEl.GetString()!;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }

            int cleared = _reviews.Clear(statusFilter);
            ReviewCounts counts = ReviewResolver.Summarize(ReviewResolver.ResolveAll(_reviews.List(), set, graph));
            WriteRawJson(response, 200, JsonSerializer.Serialize(new { ok = true, cleared, counts }, ReviewStore.JsonOptions));
            return;
        }

        string tail = path["/api/reviews/".Length..];
        if (tail.EndsWith("/resolve", StringComparison.Ordinal) && method == "POST")
        {
            string id = Uri.UnescapeDataString(tail[..^"/resolve".Length]);
            string? resolution = null;
            using (StreamReader reader = new(request.InputStream, request.ContentEncoding))
            {
                string body = reader.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("resolution", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String)
                        {
                            resolution = rEl.GetString();
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }

            ReviewPin? existing = _reviews.Find(id);
            if (existing is null)
            {
                WriteJson(response, 404, new { ok = false, error = $"Review pin '{id}' was not found." });
                return;
            }

            ReviewResolver.TargetMeta meta = ReviewResolver.DescribeTarget(existing.TargetKind, existing.Target, set, graph);
            ReviewPin resolvedRaw = _reviews.Resolve(id, resolution, meta.Revision)!;
            ResolvedReviewPin pin = ReviewResolver.Resolve(resolvedRaw, set, graph);
            ReviewCounts counts = ReviewResolver.Summarize(ReviewResolver.ResolveAll(_reviews.List(), set, graph));
            WriteRawJson(response, 200, JsonSerializer.Serialize(new { ok = true, pin, counts }, ReviewStore.JsonOptions));
            return;
        }

        if (method == "DELETE" && !tail.Contains('/'))
        {
            string id = Uri.UnescapeDataString(tail);
            bool deleted = _reviews.Delete(id);
            if (!deleted)
            {
                WriteJson(response, 404, new { ok = false, error = $"Review pin '{id}' was not found." });
                return;
            }

            ReviewCounts counts = ReviewResolver.Summarize(ReviewResolver.ResolveAll(_reviews.List(), set, graph));
            WriteRawJson(response, 200, JsonSerializer.Serialize(new { ok = true, deleted = true, counts }, ReviewStore.JsonOptions));
            return;
        }

        WriteJson(response, 405, new { ok = false, error = $"Unsupported review request {method} {path}." });
    }

    private void HandleLiveState(HttpListenerRequest request, HttpListenerResponse response)
    {
        string method = request.HttpMethod.ToUpperInvariant();
        if (method == "GET")
        {
            string? snapshot;
            lock (_stateLock)
            {
                snapshot = _liveStateJson;
            }

            if (snapshot is null)
            {
                WriteJson(response, 200, new { ok = true, connected = false });
                return;
            }

            WriteRawJson(response, 200, snapshot);
            return;
        }

        if (method == "POST")
        {
            using StreamReader reader = new(request.InputStream, request.ContentEncoding);
            string body = reader.ReadToEnd();
            try
            {
                using JsonDocument parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                {
                    WriteJson(response, 400, new { ok = false, error = "Live state payload must be a JSON object." });
                    return;
                }
            }
            catch (JsonException exception)
            {
                WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                return;
            }

            lock (_stateLock)
            {
                _liveStateJson = body;
            }

            WriteJson(response, 200, new { ok = true });
            return;
        }

        WriteJson(response, 405, new { ok = false, error = $"Unsupported method {method} for /api/live-state." });
    }

    private void HandlePuppets(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        string method = request.HttpMethod.ToUpperInvariant();
        if (path == "/api/puppets/status" && method == "GET")
        {
            WriteJson(response, 200, _puppets.GetStatus());
            return;
        }

        if (path == "/api/puppets/start" && method == "POST")
        {
            string? workspace = null;
            using (StreamReader reader = new(request.InputStream, request.ContentEncoding))
            {
                string body = reader.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using JsonDocument parsed = JsonDocument.Parse(body);
                        if (parsed.RootElement.ValueKind == JsonValueKind.Object
                            && parsed.RootElement.TryGetProperty("workspace", out JsonElement wsEl)
                            && wsEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(wsEl.GetString()))
                        {
                            workspace = wsEl.GetString();
                        }
                    }
                    catch (JsonException exception)
                    {
                        WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                        return;
                    }
                }
            }

            (bool ok, string? error, object status) = _puppets.Start(workspace);
            if (!ok)
            {
                WriteJson(response, 400, new { ok = false, error, status });
                return;
            }

            WriteJson(response, 200, status);
            return;
        }

        if (path == "/api/puppets/bake" && method == "POST")
        {
            bool missingOnly = false;
            string? workspace = null;
            using (StreamReader reader = new(request.InputStream, request.ContentEncoding))
            {
                string body = reader.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using JsonDocument parsed = JsonDocument.Parse(body);
                        JsonElement root = parsed.RootElement;
                        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("missing", out JsonElement missing) && missing.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            missingOnly = missing.GetBoolean();
                        }

                        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("workspace", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(wsEl.GetString()))
                        {
                            workspace = wsEl.GetString();
                        }
                    }
                    catch (JsonException exception)
                    {
                        WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                        return;
                    }
                }
            }

            (bool ok, string? error, object status) = _puppets.BakePreviews(missingOnly, workspace);
            WriteJson(response, ok ? 202 : 400, ok ? status : new { ok = false, error, status });
            return;
        }

        if (path == "/api/puppets/stop" && method == "POST")
        {
            object status = _puppets.Stop();
            WriteJson(response, 200, status);
            return;
        }

        if (path == "/api/puppets/export" && method == "POST")
        {
            string? characterId = null;
            string? workspace = null;
            string? clips = null;
            int? height = 160;
            double worldHeight = 1.0;
            string faces = "right";
            string sampling = "linear";
            bool rebake = false;

            using (StreamReader reader = new(request.InputStream, request.ContentEncoding))
            {
                string body = reader.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using JsonDocument parsed = JsonDocument.Parse(body);
                        JsonElement root = parsed.RootElement;
                        if (root.TryGetProperty("characterId", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                        {
                            characterId = idEl.GetString();
                        }

                        if (root.TryGetProperty("workspace", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(wsEl.GetString()))
                        {
                            workspace = wsEl.GetString();
                        }

                        if (root.TryGetProperty("clips", out JsonElement clipsEl) && clipsEl.ValueKind == JsonValueKind.String)
                        {
                            clips = clipsEl.GetString();
                        }

                        if (root.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int hVal))
                        {
                            height = hVal <= 0 ? null : hVal;
                        }

                        if (root.TryGetProperty("worldHeight", out JsonElement whEl) && whEl.TryGetDouble(out double whVal) && whVal > 0)
                        {
                            worldHeight = whVal;
                        }

                        if (root.TryGetProperty("faces", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String && fEl.GetString() is "left" or "right")
                        {
                            faces = fEl.GetString()!;
                        }

                        if (root.TryGetProperty("sampling", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String && sEl.GetString() is "linear" or "nearest")
                        {
                            sampling = sEl.GetString()!;
                        }

                        if (root.TryGetProperty("rebake", out JsonElement rbEl) && rbEl.ValueKind == JsonValueKind.True)
                        {
                            rebake = true;
                        }
                    }
                    catch (JsonException exception)
                    {
                        WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                        return;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(characterId))
            {
                WriteJson(response, 400, new { ok = false, error = "characterId is required." });
                return;
            }

            try
            {
                PuppetBridge.ExportSheetResult exported = _puppets.ExportCharacter(characterId, workspace, clips, height, worldHeight, faces, sampling, rebake);
                ModuleGraph reloaded = Reload();
                WriteJson(response, 200, new
                {
                    ok = true,
                    exported,
                    moduleValid = reloaded.Module.IsValid,
                    issues = reloaded.Counts.Issues,
                });
            }
            catch (Exception ex)
            {
                WriteJson(response, 400, new { ok = false, error = ex.Message });
            }

            return;
        }

        WriteJson(response, 404, new { ok = false, error = $"Unknown puppets endpoint '{path}'." });
    }

    private void HandlePlaytest(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        string method = request.HttpMethod.ToUpperInvariant();
        if (path == "/api/playtest/status" && method == "GET")
        {
            bool probe = string.Equals(request.QueryString["probe"], "1", StringComparison.Ordinal)
                || string.Equals(request.QueryString["probe"], "true", StringComparison.OrdinalIgnoreCase);
            object status = _playtest.GetStatus(probe, out string? liveJson);
            if (liveJson is not null)
            {
                lock (_stateLock)
                {
                    _liveStateJson = liveJson;
                }
            }

            WriteJson(response, 200, status);
            return;
        }

        if (path == "/api/playtest/start" && method == "POST")
        {
            string? bindHost = null;
            int? port = null;
            string? instance = null;
            bool autoStart = string.Equals(CurrentGraph.Module.Kind, "campaign", StringComparison.OrdinalIgnoreCase);
            ulong seed = 1;
            string? attachUrl = null;

            using (StreamReader reader = new(request.InputStream, request.ContentEncoding))
            {
                string body = reader.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    JsonDocument doc;
                    try
                    {
                        doc = JsonDocument.Parse(body);
                    }
                    catch (JsonException exception)
                    {
                        WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                        return;
                    }

                    using (doc)
                    {
                        JsonElement root = doc.RootElement;
                        if (root.ValueKind == JsonValueKind.Object)
                        {
                            if (root.TryGetProperty("bindHost", out JsonElement bh) && bh.ValueKind == JsonValueKind.String)
                            {
                                bindHost = bh.GetString();
                            }

                            if (root.TryGetProperty("port", out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int parsedPort))
                            {
                                port = parsedPort;
                            }

                            if (root.TryGetProperty("instance", out JsonElement inst) && inst.ValueKind == JsonValueKind.String)
                            {
                                instance = inst.GetString();
                            }

                            if (root.TryGetProperty("autoStartCampaign", out JsonElement auto) && auto.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            {
                                autoStart = auto.GetBoolean();
                            }

                            if (root.TryGetProperty("seed", out JsonElement sEl))
                            {
                                if (sEl.ValueKind == JsonValueKind.Number && sEl.TryGetUInt64(out ulong numericSeed))
                                {
                                    seed = numericSeed;
                                }
                                else if (sEl.ValueKind == JsonValueKind.String && ulong.TryParse(sEl.GetString(), out ulong parsedSeed))
                                {
                                    seed = parsedSeed;
                                }
                            }

                            if (root.TryGetProperty("attachUrl", out JsonElement att) && att.ValueKind == JsonValueKind.String)
                            {
                                attachUrl = att.GetString();
                            }
                        }
                    }
                }
            }

            (bool ok, object payload, string? liveJson) = _playtest.Start(
                new PlaytestSession.StartOptions(bindHost, port, instance, autoStart, seed, attachUrl));
            if (liveJson is not null)
            {
                lock (_stateLock)
                {
                    _liveStateJson = liveJson;
                }
            }

            WriteJson(response, ok ? 200 : 500, payload);
            return;
        }

        if (path == "/api/playtest/stop" && method == "POST")
        {
            object stopped = _playtest.Stop();
            lock (_stateLock)
            {
                _liveStateJson = null;
            }

            WriteJson(response, 200, stopped);
            return;
        }

        if (path == "/api/playtest/command" && method == "POST")
        {
            using StreamReader reader = new(request.InputStream, request.ContentEncoding);
            string body = reader.ReadToEnd();
            string? commandLine = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("command", out JsonElement cmdEl)
                    && cmdEl.ValueKind == JsonValueKind.String)
                {
                    commandLine = cmdEl.GetString();
                }
            }
            catch (JsonException exception)
            {
                WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
                return;
            }

            if (string.IsNullOrWhiteSpace(commandLine))
            {
                WriteJson(response, 400, new { ok = false, error = "JSON body with string 'command' is required." });
                return;
            }

            PlaytestSession.CommandResult result = _playtest.ExecuteCommand(commandLine);
            if (result.LiveStateJson is not null)
            {
                lock (_stateLock)
                {
                    _liveStateJson = result.LiveStateJson;
                }
            }

            WriteJson(response, result.Ok ? 200 : 400, new
            {
                ok = result.Ok,
                output = result.Output,
                error = result.Error,
                state = result.State,
            });
            return;
        }

        WriteJson(response, 404, new { ok = false, error = $"Unknown playtest endpoint {method} {path}." });
    }

    private void HandleAttachmentNudge(HttpListenerRequest request, HttpListenerResponse response)
    {
        using StreamReader reader = new(request.InputStream, request.ContentEncoding);
        string body = reader.ReadToEnd();
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            WriteJson(response, 400, new { ok = false, error = $"Invalid JSON: {exception.Message}" });
            return;
        }

        using (parsed)
        {
            JsonElement root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out JsonElement idEl) || idEl.GetString() is not string id)
            {
                WriteJson(response, 400, new { ok = false, error = "Expected JSON object with string 'id'." });
                return;
            }

            GraphAttachment? att = (CurrentGraph.Attachments ?? [])
                .FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal) || string.Equals(a.LocalId, id, StringComparison.Ordinal));
            if (att is null)
            {
                WriteJson(response, 404, new { ok = false, error = $"Attachment '{id}' not found." });
                return;
            }

            static double[]? ReadVec(JsonElement obj, string prop, int len)
            {
                if (!obj.TryGetProperty(prop, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != len)
                {
                    return null;
                }

                double[] res = new double[len];
                for (int i = 0; i < len; i++)
                {
                    res[i] = arr[i].GetDouble();
                }

                return res;
            }

            string? socket = root.TryGetProperty("socket", out JsonElement sockEl) && sockEl.ValueKind == JsonValueKind.String ? sockEl.GetString() : null;
            double[]? offset = ReadVec(root, "offset", 3);
            double[]? rotation = ReadVec(root, "rotation", 3);
            double? scale = root.TryGetProperty("scale", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.Number ? scEl.GetDouble() : null;
            double[]? pivot = ReadVec(root, "pivot", 2);
            double? height = root.TryGetProperty("height", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number ? hEl.GetDouble() : null;
            string? handPose = root.TryGetProperty("handPose", out JsonElement hpEl) && hpEl.ValueKind == JsonValueKind.String ? hpEl.GetString() : null;
            double[]? fxOffset = ReadVec(root, "fxOffset", 3);

            string? problem = AttachmentEditor.Nudge(att.File, att.LocalId, new AttachmentNudge(socket, offset, rotation, scale, pivot, height, handPose, null, false, fxOffset));
            if (problem is not null)
            {
                WriteJson(response, 400, new { ok = false, error = problem });
                return;
            }

            ModuleGraph fresh = Reload();
            GraphAttachment? updated = (fresh.Attachments ?? []).FirstOrDefault(a => a.Id == att.Id);
            WriteJson(response, 200, new { ok = true, attachment = updated });
        }
    }

    private void HandleDefinition(HttpListenerRequest request, HttpListenerResponse response)
    {
        string? id = request.QueryString["id"];
        string? type = request.QueryString["type"];
        if (string.IsNullOrWhiteSpace(id))
        {
            WriteJson(response, 400, new { ok = false, error = "Query parameter 'id' is required." });
            return;
        }

        ModuleSet set;
        lock (_stateLock)
        {
            set = _set;
        }

        if (set.Rules is not RuleSet rules)
        {
            WriteJson(response, 404, new { ok = false, error = "Module set has no loaded rules due to validation errors." });
            return;
        }

        Definition? found = rules.Definitions.FirstOrDefault(def =>
            (def.QualifiedId == id || def.Id == id)
            && (string.IsNullOrWhiteSpace(type) || def.Type.Name == type));
        if (found is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Definition '{id}' was not found." });
            return;
        }

        (string module, string file, string jsonPath) = found.DiagnosticLocation("$");
        var expressions = InspectCommand.Expressions(rules, found)
            .Select(entry => new { path = entry.Path, text = entry.Text, type = entry.Type })
            .ToList();
        var references = found.References
            .Select(site => new { path = site.JsonPath, text = site.Text })
            .ToList();

        WriteJson(response, 200, new
        {
            ok = true,
            id = found.QualifiedId,
            localId = found.Id,
            type = found.Type.Name,
            name = found.Name,
            module,
            file,
            jsonPath,
            json = found.Json,
            expressions,
            references,
        });
    }

    private void HandleAsset(string tail, HttpListenerResponse response)
    {
        string[] parts = tail.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            WriteJson(response, 400, new { ok = false, error = "Expected /api/asset/<module>/<asset-id>." });
            return;
        }

        string moduleId = Uri.UnescapeDataString(parts[0]);
        string assetId = Uri.UnescapeDataString(parts[1]);

        ModuleSet set;
        lock (_stateLock)
        {
            set = _set;
        }

        if (set.Rules is not RuleSet rules)
        {
            WriteJson(response, 404, new { ok = false, error = "Module set has no loaded rules." });
            return;
        }

        Definition? asset = rules.Find(DefinitionTypes.Asset, $"{moduleId}:{assetId}", out _);
        if (asset is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Asset '{moduleId}:{assetId}' was not found." });
            return;
        }

        ModuleManifest? manifest = set.LoadOrder.Select(m => m.Manifest).FirstOrDefault(m => m.Id == asset.Module);
        if (manifest is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Module '{asset.Module}' was not found." });
            return;
        }

        string relativeFile = asset.Json.GetProperty("file").GetString()!;
        byte[] bytes;
        try
        {
            bytes = manifest.Source.Read(relativeFile);
        }
        catch (Exception exception) when (exception is IOException or FileNotFoundException)
        {
            WriteJson(response, 404, new { ok = false, error = exception.Message });
            return;
        }

        response.StatusCode = 200;
        response.ContentType = ContentTypeFor(relativeFile);
        response.Headers["Cache-Control"] = "no-cache";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private void HandleModuleFile(string tail, HttpListenerResponse response)
    {
        string[] parts = tail.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            WriteJson(response, 400, new { ok = false, error = "Expected /api/module-file/<module>/<relative-path>." });
            return;
        }

        string moduleId = Uri.UnescapeDataString(parts[0]);
        string relativeFile = Uri.UnescapeDataString(parts[1]).Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(relativeFile) || relativeFile.Contains("..", StringComparison.Ordinal))
        {
            WriteJson(response, 400, new { ok = false, error = "Invalid relative file path." });
            return;
        }

        ModuleSet set;
        lock (_stateLock)
        {
            set = _set;
        }

        ModuleManifest? manifest = set.LoadOrder.Select(m => m.Manifest).FirstOrDefault(m => m.Id == moduleId);
        if (manifest is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Module '{moduleId}' was not found." });
            return;
        }

        byte[] bytes;
        try
        {
            bytes = manifest.Source.Read(relativeFile);
        }
        catch (Exception exception) when (exception is IOException or FileNotFoundException)
        {
            WriteJson(response, 404, new { ok = false, error = exception.Message });
            return;
        }

        response.StatusCode = 200;
        response.ContentType = ContentTypeFor(relativeFile);
        response.Headers["Cache-Control"] = "no-cache";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webm" => "video/webm",
        ".ogg" or ".oga" or ".opus" => "audio/ogg",
        ".wav" => "audio/wav",
        ".flac" => "audio/flac",
        ".glb" => "model/gltf-binary",
        ".gltf" => "model/gltf+json",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".json" => "application/json; charset=utf-8",
        _ => "application/octet-stream",
    };
}
