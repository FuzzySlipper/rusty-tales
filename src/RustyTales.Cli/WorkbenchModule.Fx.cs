using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using static RustyTales.Cli.WorkbenchServer;

namespace RustyTales.Cli;

internal sealed partial class WorkbenchModule
{
    private void HandleFx(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        string method = request.HttpMethod.ToUpperInvariant();

        if (path == "/api/fx/list" && method == "GET")
        {
            HandleFxList(response);
            return;
        }

        if (path == "/api/fx/show" && method == "GET")
        {
            HandleFxShow(request, response);
            return;
        }

        if (path == "/api/fx/file" && method == "GET")
        {
            HandleFxFile(request, response);
            return;
        }

        if (method != "POST")
        {
            WriteJson(response, 405, new { ok = false, error = $"Unsupported FX request {method} {path}." });
            return;
        }

        JsonObject? body = ReadJsonBody(request);
        if (body is null)
        {
            WriteJson(response, 400, new { ok = false, error = "Invalid JSON request body." });
            return;
        }

        switch (path)
        {
            case "/api/fx/new":
                HandleFxNew(body, response);
                return;
            case "/api/fx/save":
                HandleFxSave(body, response);
                return;
            case "/api/fx/preview":
                HandleFxPreview(body, response);
                return;
            case "/api/fx/stage":
                HandleFxSimpleCommand($"tales.fx.stage {Str(body, "stage") ?? "dungeon_cell"}", response);
                return;
            case "/api/fx/timescale":
                double scale = Num(body, "scale", 1.0);
                HandleFxSimpleCommand($"tales.fx.timescale {scale.ToString(CultureInfo.InvariantCulture)}", response);
                return;
            case "/api/fx/bloom":
                double bi = Num(body, "intensity", 0.45);
                double bt = Num(body, "threshold", 0.95);
                HandleFxSimpleCommand($"tales.fx.bloom {bi.ToString(CultureInfo.InvariantCulture)} {bt.ToString(CultureInfo.InvariantCulture)}", response);
                return;
            case "/api/fx/trigger":
                HandleFxSimpleCommand("tales.fx.trigger", response);
                return;
            case "/api/fx/step":
                int frames = Math.Clamp((int)Math.Round(Num(body, "frames", 1)), 1, 60);
                HandleFxSimpleCommand($"tales.fx.step {frames.ToString(CultureInfo.InvariantCulture)}", response);
                return;
            case "/api/fx/clear":
                HandleFxSimpleCommand("tales.fx.clear", response);
                return;
            case "/api/fx/export":
                HandleFxExport(body, response);
                return;
            case "/api/fx/flags":
                HandleFxFlags(body, response);
                return;
            case "/api/fx/draft-pick":
                HandleFxDraftPick(body, response);
                return;
            default:
                WriteJson(response, 404, new { ok = false, error = $"Unknown FX endpoint '{path}'." });
                return;
        }
    }

    private void HandleFxList(HttpListenerResponse response)
    {
        List<FxModuleTarget> modules = WritableFxModules();
        List<FxWorkspaceSummary> workspaces = [];
        foreach (FxModuleTarget mod in modules)
        {
            workspaces.AddRange(FxWorkspace.Discover(mod.Dir));
        }

        string? defaultModule = modules.FirstOrDefault(m => m.Kind == "assets")?.Id
            ?? modules.FirstOrDefault()?.Id;

        WriteJson(response, 200, new
        {
            ok = true,
            defaultModule,
            templates = FxWorkspace.Templates,
            flagTags = FxWorkspace.StandardFlagTags,
            modules = modules.Select(m => new
            {
                id = m.Id,
                kind = m.Kind,
                dir = m.Dir,
                style = m.Style,
            }),
            workspaces,
        });
    }

    private void HandleFxShow(HttpListenerRequest request, HttpListenerResponse response)
    {
        string? fxId = request.QueryString["id"];
        string? moduleId = request.QueryString["module"];
        if (string.IsNullOrWhiteSpace(fxId))
        {
            WriteJson(response, 400, new { ok = false, error = "Query parameter 'id' is required." });
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
        if (target is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Could not locate module for FX '{fxId}'." });
            return;
        }

        FxWorkspaceDetail? detail = FxWorkspace.Load(target.Dir, fxId);
        if (detail is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"FX workspace '{fxId}' was not found in module '{target.Id}'." });
            return;
        }

        WriteJson(response, 200, new
        {
            ok = true,
            detail = SerializeDetail(detail),
        });
    }

    private void HandleFxNew(JsonObject body, HttpListenerResponse response)
    {
        string? fxId = Str(body, "id");
        string? moduleId = Str(body, "module");
        string template = Str(body, "template") ?? "embers";
        string? targetFile = Str(body, "targetFile");
        string? name = Str(body, "name");
        bool overwrite = Bool(body, "overwrite", false);

        if (string.IsNullOrWhiteSpace(fxId))
        {
            WriteJson(response, 400, new { ok = false, error = "FX 'id' is required." });
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxIdForSearch: null);
        if (target is null)
        {
            WriteJson(response, 400, new { ok = false, error = "No writable directory-backed module is loaded." });
            return;
        }

        try
        {
            FxWorkspaceDetail detail = FxWorkspace.Create(target.Dir, fxId, template, targetFile, name, overwrite);
            WriteJson(response, 200, new
            {
                ok = true,
                detail = SerializeDetail(detail),
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            WriteJson(response, 400, new { ok = false, error = ex.Message });
        }
    }

    private void HandleFxSave(JsonObject body, HttpListenerResponse response)
    {
        string? fxId = Str(body, "id");
        string? moduleId = Str(body, "module");
        if (string.IsNullOrWhiteSpace(fxId))
        {
            WriteJson(response, 400, new { ok = false, error = "FX 'id' is required." });
            return;
        }

        string? fxJsonText = body["fx"] switch
        {
            JsonObject obj => obj.ToJsonString(),
            JsonValue val when val.TryGetValue(out string? s) => s,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(fxJsonText))
        {
            WriteJson(response, 400, new { ok = false, error = "Field 'fx' (JSON object or JSON string) is required." });
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
        if (target is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Could not locate module for FX '{fxId}'." });
            return;
        }

        try
        {
            FxWorkspaceDetail detail = FxWorkspace.SaveFx(target.Dir, fxId, fxJsonText);

            bool pushPreview = Bool(body, "pushPreview", true);
            bool previewPushed = false;
            string? previewOutput = null;
            if (pushPreview && _playtest.ActiveSession is not null)
            {
                string cmd = BuildPreviewCommand(
                    detail.Fx.ToJsonString(),
                    Str(body, "stage"),
                    OptNum(body, "bloomIntensity"),
                    OptNum(body, "bloomThreshold"),
                    target.Id);
                PlaytestSession.CommandResult cmdRes = _playtest.ExecuteCommand(cmd);
                previewPushed = cmdRes.Ok;
                previewOutput = cmdRes.Ok ? cmdRes.Output : cmdRes.Error;
            }

            WriteJson(response, 200, new
            {
                ok = true,
                detail = SerializeDetail(detail),
                previewPushed,
                previewOutput,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
        {
            WriteJson(response, 400, new { ok = false, error = ex.Message });
        }
    }

    private void HandleFxPreview(JsonObject body, HttpListenerResponse response)
    {
        string? fxId = Str(body, "id");
        string? moduleId = Str(body, "module");
        bool autoStart = Bool(body, "autoStart", true);
        string? bindHost = Str(body, "bindHost");

        string? fxJsonText = body["fx"] switch
        {
            JsonObject obj => obj.ToJsonString(),
            JsonValue val when val.TryGetValue(out string? s) => s,
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(fxJsonText) && !string.IsNullOrWhiteSpace(fxId))
        {
            FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
            FxWorkspaceDetail? detail = target is not null ? FxWorkspace.Load(target.Dir, fxId) : null;
            fxJsonText = detail?.Fx.ToJsonString();
        }

        if (string.IsNullOrWhiteSpace(fxJsonText))
        {
            WriteJson(response, 400, new { ok = false, error = "Provide 'fx' JSON or a valid FX workspace 'id'." });
            return;
        }

        object? startPayload = null;
        if (_playtest.ActiveSession is null)
        {
            if (!autoStart)
            {
                WriteJson(response, 409, new { ok = false, error = "Engine preview session is not running. Start Engine Preview first." });
                return;
            }

            (bool started, object payload, string? liveJson) = _playtest.Start(new PlaytestSession.StartOptions(
                BindHost: bindHost,
                Port: null,
                Instance: null,
                AutoStartCampaign: false,
                Seed: 1,
                AttachUrl: null));
            if (liveJson is not null)
            {
                lock (_stateLock)
                {
                    _liveStateJson = liveJson;
                }
            }

            if (!started)
            {
                WriteJson(response, 500, payload);
                return;
            }

            startPayload = payload;
        }

        string cmd = BuildPreviewCommand(
            fxJsonText,
            Str(body, "stage"),
            OptNum(body, "bloomIntensity"),
            OptNum(body, "bloomThreshold"),
            ResolveFxModule(moduleId, fxId)?.Id);
        PlaytestSession.CommandResult cmdRes = _playtest.ExecuteCommand(cmd);
        if (!cmdRes.Ok)
        {
            WriteJson(response, 500, new { ok = false, error = cmdRes.Error ?? "Failed to push FX preview to Engine.", session = _playtest.ActiveSession });
            return;
        }

        WriteJson(response, 200, new
        {
            ok = true,
            session = _playtest.ActiveSession,
            started = startPayload is not null,
            output = cmdRes.Output,
        });
    }

    private void HandleFxSimpleCommand(string commandLine, HttpListenerResponse response)
    {
        if (_playtest.ActiveSession is null)
        {
            WriteJson(response, 409, new { ok = false, error = "Engine preview session is not running." });
            return;
        }

        PlaytestSession.CommandResult cmdRes = _playtest.ExecuteCommand(commandLine);
        if (!cmdRes.Ok)
        {
            WriteJson(response, 500, new { ok = false, error = cmdRes.Error ?? "Live-debug command failed." });
            return;
        }

        WriteJson(response, 200, new { ok = true, output = cmdRes.Output });
    }

    private void HandleFxExport(JsonObject body, HttpListenerResponse response)
    {
        string? fxId = Str(body, "id");
        string? moduleId = Str(body, "module");
        string? targetFile = Str(body, "targetFile");
        if (string.IsNullOrWhiteSpace(fxId))
        {
            WriteJson(response, 400, new { ok = false, error = "FX 'id' is required." });
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
        if (target is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Could not locate module for FX '{fxId}'." });
            return;
        }

        try
        {
            FxExportResult exported = FxWorkspace.Export(target.Dir, fxId, targetFile);
            _ = Reload();
            FxWorkspaceDetail? detail = FxWorkspace.Load(target.Dir, fxId);
            WriteJson(response, 200, new
            {
                ok = true,
                exported,
                detail = detail is not null ? SerializeDetail(detail) : null,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidOperationException)
        {
            WriteJson(response, 400, new { ok = false, error = ex.Message });
        }
    }

    private void HandleFxFlags(JsonObject body, HttpListenerResponse response)
    {
        string? fxId = Str(body, "id");
        string? moduleId = Str(body, "module");
        string action = Str(body, "action") ?? "add";
        if (string.IsNullOrWhiteSpace(fxId))
        {
            WriteJson(response, 400, new { ok = false, error = "FX 'id' is required." });
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
        if (target is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Could not locate module for FX '{fxId}'." });
            return;
        }

        try
        {
            FxReviewFlag flag = action.Equals("resolve", StringComparison.OrdinalIgnoreCase)
                ? FxWorkspace.ResolveFlag(target.Dir, fxId, Str(body, "flagId") ?? "", Str(body, "resolution"))
                : FxWorkspace.AddFlag(target.Dir, fxId, Str(body, "tag") ?? "", Str(body, "note") ?? "", Str(body, "author"));

            FxWorkspaceDetail? detail = FxWorkspace.Load(target.Dir, fxId);
            WriteJson(response, 200, new
            {
                ok = true,
                flag,
                detail = detail is not null ? SerializeDetail(detail) : null,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException or KeyNotFoundException)
        {
            WriteJson(response, 400, new { ok = false, error = ex.Message });
        }
    }

    private void HandleFxDraftPick(JsonObject body, HttpListenerResponse response)
    {
        string? fxId = Str(body, "id");
        string? moduleId = Str(body, "module");
        string? draftId = Str(body, "draftId");
        string? note = Str(body, "note");
        if (string.IsNullOrWhiteSpace(fxId) || string.IsNullOrWhiteSpace(draftId))
        {
            WriteJson(response, 400, new { ok = false, error = "Fields 'id' and 'draftId' are required." });
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
        if (target is null)
        {
            WriteJson(response, 404, new { ok = false, error = $"Could not locate module for FX '{fxId}'." });
            return;
        }

        try
        {
            FxGenerationLog generation = FxWorkspace.PickDraft(target.Dir, fxId, draftId, note);
            FxWorkspaceDetail? detail = FxWorkspace.Load(target.Dir, fxId);
            WriteJson(response, 200, new
            {
                ok = true,
                generation,
                detail = detail is not null ? SerializeDetail(detail) : null,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or KeyNotFoundException)
        {
            WriteJson(response, 400, new { ok = false, error = ex.Message });
        }
    }

    private void HandleFxFile(HttpListenerRequest request, HttpListenerResponse response)
    {
        string? fxId = request.QueryString["id"];
        string? moduleId = request.QueryString["module"];
        string? relFile = request.QueryString["file"];
        if (string.IsNullOrWhiteSpace(fxId) || string.IsNullOrWhiteSpace(relFile))
        {
            response.StatusCode = 400;
            return;
        }

        FxModuleTarget? target = ResolveFxModule(moduleId, fxId);
        if (target is null)
        {
            response.StatusCode = 404;
            return;
        }

        string wsRoot = Path.GetFullPath(Path.Combine(target.Dir, "source", "fx", fxId));
        string candidate = Path.GetFullPath(Path.Combine(wsRoot, relFile.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(wsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(candidate))
        {
            response.StatusCode = 404;
            return;
        }

        byte[] bytes = File.ReadAllBytes(candidate);
        response.StatusCode = 200;
        response.ContentType = Path.GetExtension(candidate).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".json" => "application/json; charset=utf-8",
            _ => "application/octet-stream",
        };
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>The command that previews <paramref name="fxJson"/> with <paramref name="module"/>'s pictures.</summary>
    internal static string BuildPreviewCommand(string fxJson, string? stage, double? bloomIntensity, double? bloomThreshold, string? module)
    {
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(fxJson));
        string stageArg = string.IsNullOrWhiteSpace(stage) ? "dungeon_cell" : stage.Trim();
        string biArg = (bloomIntensity ?? 0.45).ToString(CultureInfo.InvariantCulture);
        string btArg = (bloomThreshold ?? 0.95).ToString(CultureInfo.InvariantCulture);
        return $"tales.fx.preview b64:{b64} {stageArg} {biArg} {btArg} {module ?? "-"}";
    }

    private List<FxModuleTarget> WritableFxModules()
    {
        (ModuleSet set, _) = Snapshot();
        List<FxModuleTarget> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (LoadedModule mod in set.LoadOrder)
        {
            if (mod.Manifest.Source is not DirectoryModuleSource dirSource)
            {
                continue;
            }

            if (mod.Manifest.Kind == ModuleKind.Ruleset)
            {
                continue;
            }

            string id = mod.Manifest.Id;
            if (!seen.Add(id))
            {
                continue;
            }

            StyleProfileResult style = StyleProfileReader.Load(dirSource.Directory);
            result.Add(new FxModuleTarget(id, mod.Manifest.Kind.ToString().ToLowerInvariant(), dirSource.Directory, style.Found ? style.Profile : null));
        }

        return result;
    }

    private FxModuleTarget? ResolveFxModule(string? moduleId, string? fxIdForSearch)
    {
        List<FxModuleTarget> modules = WritableFxModules();
        if (!string.IsNullOrWhiteSpace(moduleId))
        {
            return modules.FirstOrDefault(m => string.Equals(m.Id, moduleId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(fxIdForSearch))
        {
            foreach (FxModuleTarget mod in modules)
            {
                if (File.Exists(Path.Combine(mod.Dir, "source", "fx", fxIdForSearch, "fx.json")))
                {
                    return mod;
                }
            }
        }

        return modules.FirstOrDefault(m => m.Kind == "assets") ?? modules.FirstOrDefault();
    }

    private static object SerializeDetail(FxWorkspaceDetail detail) => new
    {
        summary = detail.Summary,
        fx = JsonSerializer.Deserialize<JsonElement>(detail.Fx.ToJsonString()),
        fxJson = detail.FxJson,
        generation = detail.Generation,
        flags = detail.Flags,
        exportRecord = detail.ExportRecord,
        style = detail.Style,
        validation = new
        {
            ok = detail.Validation.IsValid,
            diagnostics = detail.Validation.Diagnostics.Select(d => new
            {
                module = d.Module,
                file = d.File,
                path = d.JsonPath,
                rule = d.Rule,
                message = d.Message,
            }),
            advisories = detail.Validation.Advisories,
        },
    };

    private static JsonObject? ReadJsonBody(HttpListenerRequest request)
    {
        using StreamReader reader = new(request.InputStream, request.ContentEncoding);
        string text = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(text))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static bool Bool(JsonObject obj, string key, bool fallback) =>
        obj[key] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;

    private static double Num(JsonObject obj, string key, double fallback)
    {
        if (obj[key] is JsonValue v)
        {
            if (v.TryGetValue(out double d)) return d;
            if (v.TryGetValue(out int i)) return i;
        }

        return fallback;
    }

    private static double? OptNum(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue v)
        {
            if (v.TryGetValue(out double d)) return d;
            if (v.TryGetValue(out int i)) return i;
        }

        return null;
    }

    private sealed record FxModuleTarget(string Id, string Kind, string Dir, StyleProfile? Style);
}
