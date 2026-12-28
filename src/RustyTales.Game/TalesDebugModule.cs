using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using RustyTales.Presentation.Spatial;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Game;

/// <summary>
/// Live-debug console shortcuts registered with the Engine's compiled debug
/// catalog (<c>rusty-live-debug</c>), for quickly jumping into campaigns,
/// areas, cells, events and fights while testing or polishing presentation.
/// </summary>
public sealed class TalesDebugModule : IDebugCommandModule
{
    private readonly GameSession _session;
    private readonly IEngineContext _engine;
    private readonly Action _publish;
    private readonly SceneView? _view;
    private readonly WorkspaceModules? _workspaces;

    internal TalesDebugModule(GameSession session, IEngineContext engine, Action publish, SceneView? view = null, WorkspaceModules? workspaces = null)
    {
        _session = session;
        _engine = engine;
        _publish = publish;
        _view = view;
        _workspaces = workspaces;
    }

    [DebugCommand("tales.help", Description = "List Rusty Tales dev console shortcuts.")]
    public DebugCommandResult Help()
    {
        return DebugCommandResult.Success(string.Join('\n',
        [
            "tales.state                            Show screen, position, party, areas and events as JSON",
            "tales.observe <sections>               Read SessionProjection JSON: 'summary' (compact), 'all' (full), or comma-separated keys (position,log,menu,fight,...)",
            "tales.private_state [module]           Dev/debug: inspect script state fields marked \"private\": true (excluded from tales.observe)",
            "tales.act <json>                       Dispatch a tales.command.v1 JSON payload through GameCommands and return screen/notes/log delta",
            "tales.campaigns                        List available campaigns",
            "tales.workspace [status|clear|paths]   Show, clear, or hot-mount authoring workspace root(s) and reload modules without restarting the host",
            "tales.reload                           Incrementally repack changed workspace modules and refresh the module library",
            "tales.start [campaign] [seed]          Open a campaign, auto-roll a valid party and enter play",
            "tales.play <command>                   Run an ordinary play command (forward, choose 1, leave, ...)",
            "tales.history <tail> <all|refusals>    Inspect the per-session recorded command history and JSONL log path (#11491)",
            "tales.goto <area> <x> <y> [facing]     Teleport to an area, cell and facing (north|east|south|west)",
            "tales.tp <x> <y> [facing]              Teleport within the current area",
            "tales.event <event>                    Trigger an authored event chain immediately",
            "tales.combat-view <mode>               Switch combat view: tactical, first_person, side_view or auto",
            "tales.camera [cmd|project|pick ...]    Inspect/set world camera (preset, yaw, pitch, zoom, pan, target, follow, reset) or query project/pick",
            "tales.look <member> <sprite> [k=v...]  Preview a figure sheet and wardrobe choices on a party member",
            "tales.workbench [url]                  Show or set the local CLI Workbench URL for the in-game debug surface",
            "tales.wake <url|off|status>            Configure or inspect the opt-in loopback turn wake hook (#11365)",
            "tales.seat-list                        List PartyTable seats, ownership and waiting status (#11366)",
            "tales.seat-join <name> <chars|none>    Attach/rejoin an external-agent seat and optionally claim party members",
            "tales.seat-claim <name> <chars|none>   Change which party members an external-agent seat owns",
            "tales.seat-lead <name|host>            Pass party leadership to an external-agent seat or back to host",
            "tales.seat-observe <name> <sections>   Player-scoped projection for an external seat (no workbench/dev leaks)",
            "tales.seat-leave <name>                Detach an external-agent seat (hands its characters to Core auto-control)",
            "tales.seat-remove <name>               Permanently remove an external-agent seat",
            "tales.seat-act <name> <json>           Run a tales.command.v1 payload as a seated external agent (via PartyTable)",
            "tales.seat-play <name> <command>       Run a console/play/combat command as a seated external agent",
            "tales.heal                             Restore every party member's tracks and clear conditions",
            "tales.deliver <stim> <amount> <target> Dev/debug: deliver a systemic stimulus directly to an entity or tile (`tile:x,y`)",
            "tales.fx.preview <b64|json> <stage> <bloom> <threshold> <module>  Preview a live FX recipe on the Engine FX Preview Stage, with <module>'s pictures (- for the open campaign's)",
            "tales.fx.stage <dungeon_cell|first_person|side_view|tactical>  Switch the FX Preview Stage backdrop and camera",
            "tales.fx.timescale <scale>             Set FX Preview timescale (1.0 normal, 0.25 slow-mo, 0 pause)",
            "tales.fx.bloom <intensity> [threshold] Set FX Preview post-process bloom",
            "tales.fx.trigger                       Replay burst / projectile flight on the FX Preview Stage",
            "tales.fx.step [frames]                 Step FX Preview forward by N frames (default 1)",
            "tales.fx.clear                         Exit FX Preview Stage back to normal game view",
            "tales.fx.status                        Read current FX Preview Stage status as JSON",
            "tales.quit                             Return to the title screen",
        ]));
    }

    [DebugCommand("tales.campaigns", Description = "List installed and bundled campaigns.")]
    public DebugCommandResult Campaigns()
    {
        _session.Refresh();
        JsonArray list = new(_session.Campaigns.Select(choice => (JsonNode)new JsonObject
        {
            ["id"] = choice.Id,
            ["bundle"] = choice.Bundle,
            ["title"] = choice.Title,
            ["version"] = choice.Version.ToString(),
        }).ToArray());
        return DebugCommandResult.Success(list.ToJsonString());
    }

    [DebugCommand("tales.workspace", Description = "Show, clear, or hot-mount authoring workspace root(s) and reload modules without restarting the host.")]
    public DebugCommandResult Workspace(string? spec = null)
    {
        if (_workspaces is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "This host does not expose mutable workspace mounting.");
        }

        string trimmed = spec?.Trim() ?? "";
        if (trimmed.Length == 0 || string.Equals(trimmed, "status", StringComparison.OrdinalIgnoreCase))
        {
            return DebugCommandResult.Success(WorkspaceSnapshot().ToJsonString());
        }

        if (string.Equals(trimmed, "clear", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (_session.Screen != Screen.Title)
            {
                _session.Quit();
            }

            _workspaces.SetRoots([]);
            _session.Refresh();
            _publish();
            return DebugCommandResult.Success(WorkspaceSnapshot().ToJsonString());
        }

        if (OperatingSystem.IsBrowser())
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "A browser page has no folders, so it can't mount a workspace. Pack the workspace into a folder of the page's site with `tales workspace pack <workspace> --out <page>/workspace`, then run `talesWorkspace.reload('workspace/')` in the page.");
        }

        string[] parts = trimmed.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> resolved = [];
        foreach (string part in parts)
        {
            string full = Path.GetFullPath(part);
            if (!Directory.Exists(full))
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Workspace directory '{part}' does not exist ({full}).");
            }

            resolved.Add(full);
        }

        if (_session.Screen != Screen.Title)
        {
            _session.Quit();
        }

        _workspaces.SetRoots(resolved);
        _session.Refresh();
        _publish();
        return WorkspaceResult();
    }

    [DebugCommand("tales.reload", Description = "Incrementally repack changed workspace modules and refresh the module library (in a browser page: reopen the containers the page installed; talesWorkspace.reload() installs the newest and runs this).")]
    public DebugCommandResult Reload()
    {
        _session.Refresh();
        _publish();
        return WorkspaceResult();
    }

    private DebugCommandResult WorkspaceResult()
    {
        string json = WorkspaceSnapshot().ToJsonString();
        return _session.WorkspaceProblems.Count > 0
            ? DebugCommandResult.Failure(DebugCommandStatus.Failed, json)
            : DebugCommandResult.Success(json);
    }

    private JsonObject WorkspaceSnapshot() => new()
    {
        ["ok"] = _session.WorkspaceProblems.Count == 0,
        ["workspaces"] = new JsonArray((_workspaces?.Roots ?? []).Select(root => (JsonNode)root).ToArray()),
        ["screen"] = _session.Screen.ToString().ToLowerInvariant(),
        ["campaigns"] = new JsonArray(_session.Campaigns.Select(choice => (JsonNode)new JsonObject
        {
            ["id"] = choice.Id,
            ["bundle"] = choice.Bundle,
            ["title"] = choice.Title,
            ["version"] = choice.Version.ToString(),
        }).ToArray()),
        ["errors"] = new JsonArray(_session.WorkspaceProblems.Select(problem => (JsonNode)problem).ToArray()),
        ["notes"] = new JsonArray(_session.Notes.Select(note => (JsonNode)note).ToArray()),
    };

    [DebugCommand("tales.state", Description = "Inspect the current Rusty Tales session state as JSON.")]
    public DebugCommandResult State()
    {
        JsonObject readout = new()
        {
            ["screen"] = _session.Screen.ToString().ToLowerInvariant(),
            ["campaign"] = _session.Campaign?.QualifiedId,
            ["seed"] = _session.Seed.ToString(CultureInfo.InvariantCulture),
        };
        if (_session.Runner is CampaignRunner runner && _session.Rules is RuleSet rules)
        {
            CampaignState state = runner.State;
            readout["position"] = new JsonObject
            {
                ["area"] = state.Area.QualifiedId,
                ["x"] = state.X,
                ["y"] = state.Y,
                ["facing"] = Facings.Name(state.Facing),
            };
            readout["party"] = new JsonArray(state.Party.Select(member => (JsonNode)member.Name).ToArray());
            readout["pendingMenu"] = state.PendingMenu?.QualifiedId;
            readout["pendingAsk"] = state.PendingAsk?.QualifiedId;
            readout["pendingCheck"] = state.PendingCheck?.QualifiedId;
            readout["pendingPay"] = state.PendingPay?.QualifiedId;
            readout["pendingPrompt"] = state.PendingPrompt?.QualifiedId;
            foreach (CommandGate gate in rules.Domains.Gates)
            {
                readout[$"pending{gate.Title}"] = gate.Open(state.Domains)?.QualifiedId;
            }

            readout["pendingCombat"] = state.PendingCombat?.Event?.QualifiedId ?? state.PendingCombat?.Encounter.QualifiedId;
            readout["areas"] = new JsonArray(rules.OfType(DefinitionTypes.Area).Select(area => (JsonNode)area.Id).ToArray());
            readout["events"] = new JsonArray(rules.OfType(DefinitionTypes.Event).Select(evt => (JsonNode)evt.Id).ToArray());
        }

        if (_session.Combat is CombatObservation combat)
        {
            readout["combat"] = new JsonObject
            {
                ["phase"] = combat.Phase.ToString(),
                ["round"] = combat.Round,
                ["activeActor"] = combat.ActiveActorId,
            };
        }

        readout["pendingTurn"] = _session.Wake.Observe(_session).ToJson();
        return DebugCommandResult.Success(readout.ToJsonString());
    }

    [DebugCommand("tales.observe", Description = "Read live SessionProjection JSON ('summary', 'all', or comma-separated section names; a domain's slice by its key, or slices.<key>).")]
    public DebugCommandResult Observe(string sections = "summary")
    {
        JsonObject projection = SessionProjection.Build(_session, options: ProjectionOptions.ForObserveSections(sections));
        projection["hosting"] = _session.Hosting.Readout(_engine);

        return DebugCommandResult.Success(Sections(projection, sections).ToJsonString());
    }

    [DebugCommand("tales.private_state", Description = "Dev/debug: read script state fields marked private (strictly separate from tales.observe so blind playtests never see them). Optional argument: module ID.")]
    public DebugCommandResult PrivateState(string module = "")
    {
        if (_session.Runner is not CampaignRunner runner)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "No campaign is running.");
        }

        JsonObject result = [];
        if (runner.Rules.Scripts is RustyTales.Sdk.Scripts.ScriptSet scripts)
        {
            CampaignContext ctx = new(runner, null, []);
            string filter = module.Trim();
            foreach (RustyTales.Sdk.Scripts.ModuleScriptsLoaded loaded in scripts.Modules)
            {
                if (filter.Length > 0 && !string.Equals(loaded.Id, filter, StringComparison.Ordinal))
                {
                    continue;
                }

                JsonObject fields = [];
                foreach (RustyTales.Kernel.Modules.ScriptStateField field in loaded.Declared.State)
                {
                    if (!field.Private)
                    {
                        continue;
                    }

                    JsonElement value = RustyTales.Sdk.Scripts.ScriptSet.Field(ctx, loaded, field.Name);
                    fields[field.Name] = RustyTales.Kernel.Scripts.ScriptSchema.ToJsonNode(value);
                }

                if (fields.Count > 0 || filter.Length > 0)
                {
                    result[loaded.Id] = fields;
                }
            }
        }

        return DebugCommandResult.Success(result.ToJsonString());
    }

    /// <summary>
    /// The part of <paramref name="projection"/> that <paramref name="sections"/>
    /// asks for, in the projection's own shape: <c>all</c>, <c>summary</c>, or
    /// names of its fields and of the domain slices under <c>slices</c>. A name
    /// the projection doesn't have now (a shop's while none is open, or a
    /// misspelt one) comes back null and is listed in <c>absent</c>, with the
    /// names there are in <c>available</c>.
    /// </summary>
    private JsonObject Sections(JsonObject projection, string sections)
    {
        string[] names = sections.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Contains("all", StringComparer.OrdinalIgnoreCase))
        {
            return projection;
        }

        bool summary = names.Length == 0 || names.Contains("summary", StringComparer.OrdinalIgnoreCase);
        JsonObject picked = summary ? BuildSummaryProjection(projection) : new JsonObject { ["screen"] = projection["screen"]?.DeepClone() };
        JsonObject slices = projection["slices"] as JsonObject ?? [];
        JsonArray absent = [];
        foreach (string name in names.Where(name => !string.Equals(name, "summary", StringComparison.OrdinalIgnoreCase)))
        {
            string sliceName = name.StartsWith("slices.", StringComparison.OrdinalIgnoreCase) ? name["slices.".Length..] : name;
            if (Named(projection, name) is string field)
            {
                picked[field] = projection[field]?.DeepClone();
            }
            else if (Named(slices, sliceName) is string slice)
            {
                if (picked["slices"] is not JsonObject pickedSlices)
                {
                    picked["slices"] = pickedSlices = [];
                }

                pickedSlices[slice] = slices[slice]?.DeepClone();
            }
            else
            {
                picked[name] = null;
                absent.Add((JsonNode)name);
            }
        }

        if (absent.Count > 0)
        {
            picked["absent"] = absent;
            picked["available"] = new JsonArray(projection.Select(entry => entry.Key)
                .Concat(slices.Select(entry => $"slices.{entry.Key}"))
                .Select(name => (JsonNode)name)
                .ToArray());
        }

        return picked;

        static string? Named(JsonObject fields, string name) =>
            fields.Select(entry => entry.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Compact screen-appropriate summary of <paramref name="projection"/>:
    /// keeps narrative log tail, prompts, actors, party and compact combat
    /// choices without multi-kilobyte tactical pathfinding arrays.
    /// </summary>
    private JsonObject BuildSummaryProjection(JsonObject projection)
    {
        JsonObject summary = new()
        {
            ["screen"] = projection["screen"]?.DeepClone(),
            ["status"] = projection["status"]?.DeepClone(),
            ["notes"] = projection["notes"]?.DeepClone(),
            ["waiting"] = projection["waiting"]?.DeepClone(),
            ["pendingTurn"] = projection["pendingTurn"]?.DeepClone(),
        };

        void Copy(params string[] keys)
        {
            foreach (string key in keys)
            {
                if (projection.TryGetPropertyValue(key, out JsonNode? value))
                {
                    summary[key] = value?.DeepClone();
                }
            }
        }

        switch (_session.Screen)
        {
            case Screen.Title:
                Copy("campaigns", "hosting");
                break;
            case Screen.CampaignTitle:
                Copy("campaignName", "titleScreen", "hosting");
                break;
            case Screen.Party:
                Copy("campaignName", "rulesetTitle", "partySize", "party", "draftScores", "races", "classes", "hosting");
                break;
            case Screen.Play:
                Copy("position", "ended", "clock", "hud", "map", "terrainMap", "localNav", "busy", "openPlace", "menu", "ask", "actors", "objects", "campaignActions", "party");
                summary["slices"] = SummarySlices(projection, summary);
                if (projection["endedText"] is JsonNode endedTextNode)
                {
                    summary["endedText"] = endedTextNode.DeepClone();
                }

                if (projection["floorItems"] is JsonArray floorItems && floorItems.Count > 0)
                {
                    summary["floorItems"] = floorItems.DeepClone();
                }

                if (projection["journal"] is JsonObject journalObj)
                {
                    JsonArray quests = [];
                    if (journalObj["activeQuests"] is JsonArray activeQuests)
                    {
                        foreach (JsonNode? q in activeQuests)
                        {
                            quests.Add(q?.DeepClone());
                        }
                    }

                    if (journalObj["completedQuests"] is JsonArray completedQuests)
                    {
                        foreach (JsonNode? q in completedQuests)
                        {
                            quests.Add(q?.DeepClone());
                        }
                    }

                    if (quests.Count > 0)
                    {
                        summary["quests"] = quests;
                    }
                }

                if (projection["log"] is JsonArray fullLog)
                {
                    summary["log"] = new JsonArray(fullLog.TakeLast(12).Select(item => item?.DeepClone()).ToArray());
                }

                break;
            case Screen.Combat:
                if (projection["fight"] is JsonObject fullFight)
                {
                    summary["fight"] = CompactFight(fullFight);
                }

                break;
        }

        return summary;
    }

    /// <summary>The slices a turn is played from: the fight on the map, the open place, what is in reach and what burns or floods in sight.</summary>
    private JsonObject SummarySlices(JsonObject projection, JsonObject summary)
    {
        JsonObject all = projection["slices"] as JsonObject ?? [];
        JsonObject slices = [];
        foreach (string key in new[] { "tactics", "shop", "temple", "tavern", "vault", "training", "travel_service" })
        {
            if (all.TryGetPropertyValue(key, out JsonNode? value))
            {
                slices[key] = value?.DeepClone();
            }
        }

        if (slices["tactics"] is JsonObject tactics)
        {
            KeepVisibleTactics(tactics, summary);
        }

        if (all["world_interaction"] is JsonObject worldInteraction
            && (worldInteraction["focused"] is not null
                || (worldInteraction["candidates"] is JsonArray candidates && candidates.Count > 0)))
        {
            slices["world_interaction"] = worldInteraction.DeepClone();
        }

        if (all["systemic"] is JsonObject systemic && BuildVisibleSystemicSummary(systemic) is JsonObject visible)
        {
            slices["systemic"] = visible;
        }

        return slices;
    }

    /// <summary>Leaves only what the party sees in <paramref name="tactics"/> and in the summary's actors.</summary>
    private static void KeepVisibleTactics(JsonObject tactics, JsonObject summary)
    {

        HashSet<string> visibleIds = new(StringComparer.Ordinal);
        bool hasSightMetadata = false;
        if (tactics["bodies"] is JsonArray rawBodies)
        {
            JsonArray visibleBodies = [];
            foreach (JsonNode? node in rawBodies)
            {
                if (node is not JsonObject body)
                {
                    continue;
                }

                bool isParty = body["party"]?.GetValue<bool>() == true;
                bool? inSight = body["inSight"]?.GetValue<bool>();
                if (inSight.HasValue)
                {
                    hasSightMetadata = true;
                }

                if (isParty || inSight != false)
                {
                    visibleBodies.Add(body.DeepClone());
                    if (body["id"]?.GetValue<string>() is string id)
                    {
                        visibleIds.Add(id);
                    }
                }
            }

            tactics["bodies"] = visibleBodies;
        }

        if (tactics["projectiles"] is JsonArray rawProjectiles)
        {
            JsonArray visibleProjectiles = [];
            foreach (JsonNode? node in rawProjectiles)
            {
                if (node is not JsonObject proj)
                {
                    continue;
                }

                bool inSight = proj["inSight"]?.GetValue<bool>() != false;
                bool incoming = proj["incoming"]?.GetValue<bool>() == true;
                if (inSight || incoming)
                {
                    visibleProjectiles.Add(proj.DeepClone());
                }
            }

            if (visibleProjectiles.Count > 0)
            {
                tactics["projectiles"] = visibleProjectiles;
            }
            else
            {
                tactics.Remove("projectiles");
            }
        }

        if (hasSightMetadata && summary["actors"] is JsonArray rawActors)
        {
            JsonArray visibleActors = [];
            foreach (JsonNode? node in rawActors)
            {
                if (node is not JsonObject actor)
                {
                    continue;
                }

                bool isTactical = actor["tactical"]?.GetValue<bool>() == true;
                bool isRadar = actor["radar"]?.GetValue<bool>() == true;
                string? id = actor["id"]?.GetValue<string>();
                if (!isTactical || isRadar || (id is not null && visibleIds.Contains(id)))
                {
                    visibleActors.Add(actor.DeepClone());
                }
            }

            summary["actors"] = visibleActors;
        }
    }

    private JsonObject? BuildVisibleSystemicSummary(JsonObject raw)
    {
        if (_session.Runner is not CampaignRunner runner)
        {
            return null;
        }

        bool dark = runner.Grid.IsDarkAtParty();
        AreaLighting? lighting = dark ? null : runner.Lighting.EvaluateLighting();
        AreaMapVisibility? visibility = dark ? null : runner.Lighting.EvaluateMapVisibility(runner.State.Area, lighting);

        bool IsVisibleEntry(JsonObject entry)
        {
            if (dark || lighting is null || visibility is null)
            {
                return false;
            }

            int x = entry["x"]?.GetValue<int>() ?? 0;
            int y = entry["y"]?.GetValue<int>() ?? 0;
            return runner.Lighting.IsCellVisible(x, y, lighting) && visibility.IsVisible(x, y);
        }

        JsonArray tiles = [];
        if (raw["tiles"] is JsonArray rawTiles)
        {
            foreach (JsonNode? node in rawTiles)
            {
                if (node is JsonObject tileObj && IsVisibleEntry(tileObj))
                {
                    tiles.Add((JsonNode)tileObj.DeepClone());
                }
            }
        }

        JsonArray objects = [];
        if (raw["objects"] is JsonArray rawObjects)
        {
            foreach (JsonNode? node in rawObjects)
            {
                if (node is JsonObject objNode && IsVisibleEntry(objNode))
                {
                    objects.Add((JsonNode)objNode.DeepClone());
                }
            }
        }

        JsonArray party = [];
        if (raw["party"] is JsonArray rawParty)
        {
            foreach (JsonNode? node in rawParty)
            {
                if (node is JsonObject memberNode
                    && memberNode["conditions"] is JsonArray conds
                    && conds.Count > 0)
                {
                    party.Add((JsonNode)memberNode.DeepClone());
                }
            }
        }

        if (tiles.Count == 0 && objects.Count == 0 && party.Count == 0)
        {
            return null;
        }

        return new JsonObject
        {
            ["area"] = raw["area"]?.DeepClone(),
            ["tiles"] = tiles,
            ["objects"] = objects,
            ["party"] = party,
        };
    }

    private static JsonObject CompactFight(JsonObject fight)
    {
        JsonObject compact = (JsonObject)fight.DeepClone();
        if (compact["field"] is JsonObject field)
        {
            field.Remove("terrain");
        }

        compact.Remove("events");
        compact.Remove("camera");
        if (compact["members"] is JsonArray members)
        {
            foreach (JsonNode? memberNode in members)
            {
                if (memberNode is not JsonObject member)
                {
                    continue;
                }

                member.Remove("worldPos");
                member.Remove("figurePicture");
                member.Remove("portraitPicture");
                member.Remove("portraitState");
                member.Remove("figure");
                member.Remove("sprite");
                member.Remove("conditionIcons");
                member.Remove("attachments");
            }
        }

        if (compact["decision"] is JsonObject decision && decision["actions"] is JsonArray actions)
        {
            foreach (JsonNode? node in actions)
            {
                if (node is not JsonObject action)
                {
                    continue;
                }

                action.Remove("iconPicture");
                action.Remove("icon");

                if (action["freeMoves"] is JsonArray freeMoves && freeMoves.Count > 0)
                {
                    List<string> sample = [];
                    foreach (JsonNode? moveNode in freeMoves.Take(8))
                    {
                        if (moveNode is JsonObject moveObj && moveObj["destination"] is JsonObject dest)
                        {
                            sample.Add($"{dest["x"]},{dest["y"]}");
                        }
                    }

                    action["freeMoves"] = new JsonObject
                    {
                        ["count"] = freeMoves.Count,
                        ["sampleDestinations"] = new JsonArray(sample.Select(text => (JsonNode)text).ToArray()),
                        ["hint"] = "Use `move x,y` or `tales live observe --section fight` for every path.",
                    };
                }

                if (action["moves"] is JsonArray moves && moves.Count > 0)
                {
                    action["moves"] = new JsonObject
                    {
                        ["count"] = moves.Count,
                        ["hint"] = "Use `tales live observe --section fight` for full move-and-attack paths.",
                    };
                }
            }
        }

        return compact;
    }

    [DebugCommand("tales.act", Description = "Dispatch a validated tales.command.v1 JSON payload (e.g. {\"action\":\"play\",\"command\":\"forward\"}).")]
    public DebugCommandResult Act(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return DebugCommandResult.Failure(
                DebugCommandStatus.InvalidArguments,
                "Provide a tales.command.v1 JSON object, e.g. {\"action\":\"play\",\"command\":\"forward\"}.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payloadJson);
        }
        catch (JsonException exception)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid JSON payload: {exception.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "The tales.act payload must be a JSON object with an \"action\" field.");
            }

            List<string> logBefore = [.. _session.Log];
            List<string> combatBefore = _session.Combat is CombatObservation combatSnap
                ? combatSnap.Facts.Select(fact => fact.Describe()).ToList()
                : [];

            GameCommands.Run(_session, _engine, document.RootElement, "live-act");
            _session.FinishPassing(_engine);
            PublishAndSyncTurn();

            if (_session.Notes.Count > 0 && _session.Notes[0].StartsWith("Ignored a tales.command.v1 payload", StringComparison.Ordinal))
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, _session.Notes[0]);
            }

            List<string> logDelta = DiffSuffix(logBefore, _session.Log);
            List<string> combatAfter = _session.Combat is CombatObservation combatNow
                ? combatNow.Facts.Select(fact => fact.Describe()).ToList()
                : [];
            List<string> combatDelta = DiffSuffix(combatBefore, combatAfter);

            JsonObject result = new()
            {
                ["screen"] = _session.Screen.ToString().ToLowerInvariant(),
                ["notes"] = new JsonArray(_session.Notes.Select(note => (JsonNode)note).ToArray()),
                ["logDelta"] = new JsonArray(logDelta.Select(line => (JsonNode)line).ToArray()),
            };
            if (combatDelta.Count > 0 || _session.Screen == Screen.Combat)
            {
                result["combatLogDelta"] = new JsonArray(combatDelta.Select(line => (JsonNode)line).ToArray());
            }

            return DebugCommandResult.Success(result.ToJsonString());
        }
    }

    private static List<string> DiffSuffix(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        if (after.Count == 0)
        {
            return [];
        }

        if (before.Count == 0)
        {
            return [.. after];
        }

        int maxOverlap = Math.Min(before.Count, after.Count);
        for (int overlap = maxOverlap; overlap > 0; overlap--)
        {
            bool match = true;
            int beforeStart = before.Count - overlap;
            for (int index = 0; index < overlap; index++)
            {
                if (!string.Equals(before[beforeStart + index], after[index], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                List<string> added = [];
                for (int index = overlap; index < after.Count; index++)
                {
                    added.Add(after[index]);
                }

                return added;
            }
        }

        return [.. after];
    }

    [DebugCommand("tales.start", Description = "Quickstart a campaign by id/bundle (or default first) with an auto-rolled party.")]
    public DebugCommandResult Start(string campaign = "", string seed = "1")
    {
        if (!ulong.TryParse(seed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsedSeed))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"'{seed}' is not a valid seed.");
        }

        _session.Refresh();
        CampaignChoice? choice = string.IsNullOrWhiteSpace(campaign)
            ? _session.Campaigns.FirstOrDefault()
            : _session.Campaigns.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, campaign, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Bundle, campaign, StringComparison.OrdinalIgnoreCase));
        if (choice is null)
        {
            string offered = string.Join(", ", _session.Campaigns.Select(candidate => candidate.Id));
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"Campaign '{campaign}' not found. Available: {offered}");
        }

        _session.Open(choice.Bundle, parsedSeed, skipTitleScreen: true);
        if (_session.Screen != Screen.Party || _session.Rules is not RuleSet rules || _session.Campaign is not Definition openCampaign)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, string.Join(" ", _session.Notes));
        }

        if (!_session.HasFixedStartingParty)
        {
            (int partyMin, int partyMax) = RustyTales.Core.Domains.PartyDomain.SizeOf(openCampaign);
            bool canSkipRoll = partyMax == 0 || (partyMin == 0 && !rules.OfType(DefinitionTypes.CharacterCreation).Any());
            if (!canSkipRoll)
            {
                int min = Math.Max(1, partyMin);
                int max = Math.Max(min, partyMax);
                int needed = Math.Clamp(4, min, max);
                List<Definition> races = rules.OfType(DefinitionTypes.Race).ToList();
                List<Definition> classes = rules.OfType(DefinitionTypes.Class).ToList();
                List<Definition> portraits = rules.OfType(DefinitionTypes.Asset)
                    .Where(asset => asset.Json.TryGetProperty("tags", out JsonElement tags)
                        && tags.EnumerateArray().Any(tag => string.Equals(tag.GetString(), "portrait", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                string[] names = ["Ada", "Brom", "Cora", "Dain", "Elin", "Finn"];

                for (int member = 0; member < needed; member++)
                {
                    string name = member < names.Length ? names[member] : $"Hero {member + 1}";
                    Definition? pickedClass = classes.Count > 0 ? classes[member % classes.Count] : null;
                    Definition? pickedRace = PickCompatibleRace(races, pickedClass);
                    string? portrait = pickedClass is not null
                        ? portraits.FirstOrDefault(asset => string.Equals(asset.Id, $"{pickedClass.Id}_portrait", StringComparison.OrdinalIgnoreCase))?.QualifiedId
                            ?? (portraits.Count > 0 ? portraits[member % portraits.Count].QualifiedId : null)
                        : portraits.Count > 0 ? portraits[member % portraits.Count].QualifiedId : null;
                    int before = _session.Party.Count;
                    for (int attempt = 0; attempt < 64 && _session.Party.Count == before; attempt++)
                    {
                        _session.Roll(_engine, name, pickedRace?.QualifiedId, pickedClass?.QualifiedId, portrait);
                    }

                    if (_session.Party.Count == before)
                    {
                        return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"Could not auto-roll party member {name}: {string.Join(" ", _session.Notes)}");
                    }
                }
            }
        }

        _session.Begin(_engine);
        if (_session.Screen is not (Screen.Play or Screen.Combat))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, string.Join(" ", _session.Notes));
        }

        PublishAndSyncTurn();
        string started = $"Started {openCampaign.Name} (seed {parsedSeed}) at {_session.Runner!.State.Area.Id} [{_session.Runner.State.X}, {_session.Runner.State.Y}] facing {Facings.Name(_session.Runner.State.Facing)}.";
        if (_session.WorkspaceProblems.Count > 0)
        {
            started += $" WARNING (workspace errors): {string.Join(" | ", _session.WorkspaceProblems)}";
        }

        return DebugCommandResult.Success(started);
    }

    private static Definition? PickCompatibleRace(List<Definition> races, Definition? pickedClass)
    {
        if (races.Count == 0)
        {
            return null;
        }

        if (pickedClass is null)
        {
            return races[0];
        }

        // Prefer a race without a class allowlist, else one whose allowlist permits the picked class.
        return races.FirstOrDefault(race => !race.Json.TryGetProperty("classes", out JsonElement allowed) || allowed.ValueKind != JsonValueKind.Array)
            ?? races.FirstOrDefault(race => race.Json.TryGetProperty("classes", out JsonElement allowed)
                && allowed.ValueKind == JsonValueKind.Array
                && allowed.EnumerateArray().Any(entry =>
                    string.Equals(entry.GetString(), pickedClass.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.GetString(), pickedClass.QualifiedId, StringComparison.OrdinalIgnoreCase)))
            ?? races[0];
    }

    [DebugCommand("tales.play", Description = "Execute a play or console command (exploration, combat, inventory, save/load, ...).")]
    public DebugCommandResult Play(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Provide a command, e.g. `tales.play forward` or `tales.play \"equip party1 C5\"`.");
        }

        if (_session.Screen is not (Screen.Play or Screen.Combat))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"Not on the play or combat screen (currently {_session.Screen}).");
        }

        List<string> logBefore = [.. _session.Log];
        string? areaBeforeId = _session.Runner?.State.Area.QualifiedId;
        string? areaBeforeName = _session.Runner?.State.Area.Name;
        Dictionary<(string Member, string Track), decimal> tracksBefore = SnapshotPartyTracks(_session.Runner);
        List<string> combatBefore = _session.Combat is CombatObservation combatSnap
            ? combatSnap.Facts.Select(fact => fact.Describe()).ToList()
            : [];

        using (JsonDocument consolePayload = JsonDocument.Parse(new JsonObject { ["action"] = "console", ["command"] = command }.ToJsonString()))
        {
            GameCommands.Run(_session, _engine, consolePayload.RootElement, "live-play");
            _session.FinishPassing(_engine);
        }

        PublishAndSyncTurn();

        List<string> lines = [];
        if (_session.Screen == Screen.Combat && _session.Combat is CombatObservation combat)
        {
            string header = combat.Phase == CombatPhase.Ended
                ? $"{_session.Screen}: ended (round {combat.Round}; run `continue` to return to exploration)"
                : $"{_session.Screen}: round {combat.Round} actor={combat.ActiveActorId ?? "none"}";
            lines.Add(header);
            List<string> combatAfter = combat.Facts.Select(fact => fact.Describe()).ToList();
            lines.AddRange(DiffSuffix(combatBefore, combatAfter));
            if (combat.Phase != CombatPhase.Ended
                && combat.PendingDecision is CombatDecision decision
                && decision.Kind == CombatDecisionKind.Action
                && decision.CanEndTurn
                && decision.Actions.All(action => action.IsMoveAction))
            {
                bool budgetExhausted = decision.UnavailableActions is { Count: > 0 }
                    && decision.UnavailableActions.All(u => string.Equals(u.Reason, "Not enough actions remaining", StringComparison.Ordinal));
                string hint = decision.Actions.Count == 0
                    ? $"no actions remain for {decision.ActorId}; run `end` to finish the turn."
                    : budgetExhausted
                        ? $"only movement remains (action budget spent) for {decision.ActorId}; run `end` to finish the turn."
                        : $"only movement is currently legal for {decision.ActorId}; move to reposition or run `end` to finish the turn.";
                lines.Add($"Turn hint: {hint}");
            }
        }
        else if (_session.Runner is CampaignRunner runner)
        {
            CampaignState state = runner.State;
            string ended = state.Ended ? " [ended]" : "";
            lines.Add($"{_session.Screen}: {state.Area.Id} [{state.X}, {state.Y}] {Facings.Name(state.Facing)}{ended}");
            if (areaBeforeId is not null && !string.Equals(areaBeforeId, state.Area.QualifiedId, StringComparison.Ordinal))
            {
                lines.Add($"Area transition: left {areaBeforeName} and entered {state.Area.Name} at [{state.X}, {state.Y}].");
            }
            lines.AddRange(DiffSuffix(logBefore, _session.Log));
            if (FormatPartyDamageWarning(runner, tracksBefore) is string damageWarning)
            {
                lines.Add(damageWarning);
            }

            if (runner.Choices.CurrentMenu() is MenuFact menu && menu.Options.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(menu.Text) && !lines.Contains(menu.Text, StringComparer.Ordinal))
                {
                    lines.Add(menu.Text);
                }

                lines.Add($"Menu (choose <n>): {string.Join(" | ", menu.Options.Select(opt => $"{opt.Number}. {opt.Label}"))}");
            }

            if (runner.Asking.AskPrompt() is AskFact ask)
            {
                string who = string.IsNullOrWhiteSpace(ask.Speaker) ? "Character" : ask.Speaker;
                lines.Add($"Ask {who} (ask <topic> | bye): {string.Join(", ", ask.Topics)}");
            }
        }
        else
        {
            lines.Add(_session.Screen.ToString());
        }

        foreach (string note in _session.Notes)
        {
            if (!lines.Contains(note, StringComparer.Ordinal))
            {
                lines.Add(note);
            }
        }

        return DebugCommandResult.Success(string.Join('\n', lines));
    }

    private static Dictionary<(string Member, string Track), decimal> SnapshotPartyTracks(CampaignRunner? runner)
    {
        Dictionary<(string Member, string Track), decimal> snapshot = [];
        if (runner is null)
        {
            return snapshot;
        }

        foreach (Character member in runner.State.Party)
        {
            foreach ((string trackId, TrackValue track) in member.Tracks)
            {
                if (track.Current is decimal cur)
                {
                    snapshot[(member.Name, trackId)] = cur;
                }
            }
        }

        return snapshot;
    }

    private static string? FormatPartyDamageWarning(CampaignRunner runner, Dictionary<(string Member, string Track), decimal> before)
    {
        if (before.Count == 0)
        {
            return null;
        }

        static string Fmt(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);

        List<string> losses = [];
        foreach (Character member in runner.State.Party)
        {
            foreach ((string trackId, TrackValue track) in member.Tracks)
            {
                if (!IsHealthTrack(runner.Rules, trackId) || track.Current is not decimal cur)
                {
                    continue;
                }

                if (before.TryGetValue((member.Name, trackId), out decimal prev) && cur < prev)
                {
                    decimal delta = prev - cur;
                    string cap = track.Max is decimal max ? $"/{Fmt(max)}" : "";
                    losses.Add($"{member.Name} -{Fmt(delta)} {trackId.ToUpperInvariant()} ({Fmt(cur)}{cap})");
                }
            }
        }

        if (losses.Count == 0)
        {
            return null;
        }

        List<string> hostiles = [];
        if (TacticsArea.Find(runner.Rules, runner.State.Area.QualifiedId) is TacticsArea tacticsSetup
            && runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tacticsState
            && tacticsState.Areas.TryGetValue(runner.State.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            string partyFaction = tacticsSetup.Party?.Faction ?? "party";
            ContinuousPoseState? contPose = ContinuousWorldDomain.Find(runner.State.Domains) is { Active: true } cp && cp.Area == runner.State.Area ? cp : null;
            foreach (TacticalBody body in bodies.Values)
            {
                BodyPlacement? placement = tacticsSetup.ResolvePlacement(body.Id, tacticsState, runner.State);
                if (placement is null || placement.Party || string.Equals(placement.Faction, partyFaction, StringComparison.Ordinal) || string.Equals(placement.Faction, "neutral", StringComparison.Ordinal))
                {
                    continue;
                }

                if (contPose is not null && body.HasWorldPose)
                {
                    double dx = body.WorldX!.Value - contPose.X;
                    double dy = body.WorldY!.Value - contPose.Y;
                    double dist = Math.Sqrt((dx * dx) + (dy * dy));
                    if (dist <= 20.0)
                    {
                        hostiles.Add($"{placement.Name} ({Math.Round(dist)}u)");
                    }
                }
                else
                {
                    int dist = Math.Abs(body.X - runner.State.X) + Math.Abs(body.Y - runner.State.Y);
                    if (dist <= 4)
                    {
                        hostiles.Add($"{placement.Name} ({dist} tiles)");
                    }
                }
            }
        }

        string suffix = hostiles.Count > 0 ? $" [Hostiles nearby: {string.Join(", ", hostiles.Take(4))}]" : "";
        return $"Damage taken: {string.Join(", ", losses)}.{suffix}";
    }

    private static bool IsHealthTrack(RuleSet rules, string trackId)
    {
        if (string.Equals(trackId, "hp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trackId, "health", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (Definition combat in rules.OfType(DefinitionTypes.Combat))
        {
            if (combat.Json.TryGetProperty("track", out JsonElement trackEl)
                && string.Equals(trackEl.GetString(), trackId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [DebugCommand("tales.goto", Description = "Teleport to a named area, cell [x, y] and optional facing.")]
    public DebugCommandResult Goto(string area, int x, int y, string facing = "")
    {
        if (_session.Screen != Screen.Play || _session.Rules is not RuleSet rules || _session.Runner is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before using tales.goto.");
        }

        if (rules.Find(DefinitionTypes.Area, area, out string? problem) is not Definition targetArea)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, problem!);
        }

        Facing targetFacing = _session.Runner.State.Facing;
        if (!string.IsNullOrWhiteSpace(facing) && !Facings.TryParse(facing.Trim().ToLowerInvariant(), out targetFacing))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"'{facing}' is not a facing (north, east, south, west).");
        }

        if (!_session.Teleport(targetArea, x, y, targetFacing))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, string.Join(" ", _session.Notes));
        }

        _publish();
        return DebugCommandResult.Success($"Moved to {targetArea.Id} [{x}, {y}] facing {Facings.Name(targetFacing)}.");
    }

    [DebugCommand("tales.tp", Description = "Teleport within the current area to cell [x, y] and optional facing.")]
    public DebugCommandResult TeleportLocal(int x, int y, string facing = "")
    {
        if (_session.Screen != Screen.Play || _session.Runner is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before using tales.tp.");
        }

        return Goto(_session.Runner.State.Area.QualifiedId, x, y, facing);
    }

    [DebugCommand("tales.event", Description = "Trigger an authored event by local or qualified ID.")]
    public DebugCommandResult Event(string eventId)
    {
        if (_session.Screen != Screen.Play || _session.Rules is not RuleSet rules)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before triggering an event.");
        }

        if (rules.Find(DefinitionTypes.Event, eventId, out string? problem) is not Definition evt)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, problem!);
        }

        if (!_session.TriggerEvent(_engine, evt))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, string.Join(" ", _session.Notes));
        }

        PublishAndSyncTurn();
        return DebugCommandResult.Success($"Triggered {evt.QualifiedId} (screen: {_session.Screen}).");
    }

    [DebugCommand("tales.combat-view", Description = "Override combat presentation mode: tactical, first_person, side_view or auto.")]
    public DebugCommandResult CombatView(string mode)
    {
        string normalized = mode.Trim().ToLowerInvariant();
        if (normalized is "auto" or "default" or "")
        {
            _session.CombatPresentationOverride = null;
            _publish();
            return DebugCommandResult.Success("Combat presentation restored to authored default.");
        }

        if (normalized is not ("tactical" or "first_person" or "side_view"))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"'{mode}' is not a combat view. Use tactical, first_person, side_view or auto.");
        }

        _session.CombatPresentationOverride = normalized;
        _publish();
        return DebugCommandResult.Success($"Combat presentation set to {normalized}.");
    }

    [DebugCommand("tales.look", Description = "Set a party member's figure sheet and optional wardrobe choices (e.g. `tales.look 1 wizardry-art:bone_guard outfit=plate`).")]
    public DebugCommandResult Look(int member, string sprite, string choices = "")
    {
        if (_session.Runner is not CampaignRunner runner || _session.Rules is not RuleSet rules)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before using tales.look.");
        }

        if (member < 1 || member > runner.State.Party.Count)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Member {member} is out of range (1..{runner.State.Party.Count}).");
        }

        Dictionary<string, string> parsed = new(StringComparer.Ordinal);
        foreach (string token in choices.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0 || eq == token.Length - 1)
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Choice '{token}' must be param=value.");
            }

            parsed[token[..eq]] = token[(eq + 1)..];
        }

        Character target = runner.State.Party[member - 1];
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        if (!CharacterFigure.SetLook(rules, target, sprite, parsed, problems))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, string.Join(" ", problems.Select(problem => problem.Message)));
        }

        _publish();
        return DebugCommandResult.Success($"Set {target.Name}'s look to {sprite}" + (parsed.Count > 0 ? $" ({string.Join(", ", parsed.Select(kv => $"{kv.Key}={kv.Value}"))})" : "") + ".");
    }

    [DebugCommand("tales.palette", Description = "Paint a party member's model figure palette zones, as the set_palette operation does (e.g. `tales.palette 1 primary=#5f6e44,glow=#ffaa22`; `zone=` clears a zone, `clear` drops them all).")]
    public DebugCommandResult Palette(int member, string colors = "")
    {
        if (_session.Runner is not CampaignRunner runner)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before using tales.palette.");
        }

        if (member < 1 || member > runner.State.Party.Count)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Member {member} is out of range (1..{runner.State.Party.Count}).");
        }

        bool clear = false;
        Dictionary<string, string> parsed = new(StringComparer.Ordinal);
        foreach (string token in colors.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = token.IndexOf('=');
            if (token == "clear")
            {
                clear = true;
            }
            else if (eq <= 0)
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"'{token}' must be zone=#rrggbb, zone= to clear it, or clear.");
            }
            else
            {
                parsed[token[..eq]] = token[(eq + 1)..];
            }
        }

        Character target = runner.State.Party[member - 1];
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        if (!CharacterFigure.SetPalette(target, parsed, clear, problems))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, string.Join(" ", problems.Select(problem => problem.Message)));
        }

        _publish();
        IReadOnlyDictionary<string, string> painted = target.Look?.Colors ?? new Dictionary<string, string>();
        return DebugCommandResult.Success(painted.Count == 0
            ? $"{target.Name} wears the figure's own colours."
            : $"Painted {target.Name}: {string.Join(", ", painted.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))}.");
    }

    [DebugCommand("tales.workbench", Description = "Show or update the local CLI Workbench URL for the in-game debug surface.")]
    public DebugCommandResult Workbench(string url = "")
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return DebugCommandResult.Success(_session.WorkbenchUrl);
        }

        string trimmed = url.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) || parsed.Scheme is not ("http" or "https"))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"'{url}' is not a valid http:// or https:// URL.");
        }

        _session.WorkbenchUrl = trimmed;
        _publish();
        return DebugCommandResult.Success($"Workbench URL set to {trimmed}.");
    }

    [DebugCommand("tales.history", Description = "Inspect recorded commands and JSONL log path for the active session.")]
    public DebugCommandResult History(string tail = "20", string filter = "all")
    {
        int count = 20;
        string trimmedTail = (tail ?? "").Trim();
        if (trimmedTail.Length > 0
            && !string.Equals(trimmedTail, "all", StringComparison.OrdinalIgnoreCase)
            && (!int.TryParse(trimmedTail, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) || count < 0))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"tail must be a non-negative whole number or 'all', not '{tail}'.");
        }

        if (string.Equals(trimmedTail, "all", StringComparison.OrdinalIgnoreCase))
        {
            count = 0;
        }

        string normalizedFilter = (filter ?? "all").Trim().ToLowerInvariant();
        if (normalizedFilter is not ("" or "all" or "refusals"))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"filter must be 'all' or 'refusals', not '{filter}'.");
        }

        bool refusalsOnly = normalizedFilter == "refusals";
        return DebugCommandResult.Success(_session.Recorder.StatusJson(count, refusalsOnly).ToJsonString());
    }

    [DebugCommand("tales.wake", Description = "Configure a loopback wake URL (http://127.0.0.1:<port>/wake), 'off' to disable, or 'status' to inspect.")]
    public DebugCommandResult Wake(string target = "status")
    {
        string trimmed = target.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "status", StringComparison.OrdinalIgnoreCase))
        {
            _session.Wake.Observe(_session);
            return DebugCommandResult.Success(_session.Wake.StatusJson().ToJsonString());
        }

        if (_session.Wake.Configure(trimmed) is string error)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, error);
        }

        _session.Wake.Observe(_session);
        return DebugCommandResult.Success(_session.Wake.StatusJson().ToJsonString());
    }

    [DebugCommand("tales.seat-list", Description = "List PartyTable seats, ownership and waiting status.")]
    public DebugCommandResult SeatList()
    {
        return DebugCommandResult.Success(BuildSeatTableJson().ToJsonString());
    }

    [DebugCommand("tales.seat-join", Description = "Attach or rejoin an external-agent seat on PartyTable, optionally claiming comma-separated party members (or 'none').")]
    public DebugCommandResult SeatJoin(string name, string characters = "none")
    {
        IReadOnlyList<int>? claims = null;
        string trimmedChars = characters.Trim();
        if (trimmedChars.Length > 0 && !string.Equals(trimmedChars, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseClaimList(trimmedChars, out List<int> parsedClaims, out string? parseError))
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, parseError!);
            }

            claims = parsedClaims;
        }

        Seat? seat = _session.ExternalSeatJoin(_engine, name, claims, out string? error);
        if (seat is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, error ?? "Could not attach seat.");
        }

        PublishAndSyncTurn();
        return DebugCommandResult.Success(new JsonObject
        {
            ["seat"] = SeatJson(seat),
            ["table"] = BuildSeatTableJson(),
        }.ToJsonString());
    }

    [DebugCommand("tales.seat-claim", Description = "Assign comma-separated party members (or 'none') to an attached external-agent seat.")]
    public DebugCommandResult SeatClaim(string name, string characters)
    {
        List<int> parsedClaims;
        string trimmedChars = characters.Trim();
        if (trimmedChars.Length == 0 || string.Equals(trimmedChars, "none", StringComparison.OrdinalIgnoreCase))
        {
            parsedClaims = [];
        }
        else if (!TryParseClaimList(trimmedChars, out parsedClaims, out string? parseError))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, parseError!);
        }

        Seat? seat = _session.ExternalSeatClaim(_engine, name, parsedClaims, out string? error);
        if (seat is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, error ?? "Could not update seat claims.");
        }

        PublishAndSyncTurn();
        return DebugCommandResult.Success(new JsonObject
        {
            ["seat"] = SeatJson(seat),
            ["table"] = BuildSeatTableJson(),
        }.ToJsonString());
    }

    [DebugCommand("tales.seat-lead", Description = "Pass party leadership to a seated external agent by name, or back to 'host'.")]
    public DebugCommandResult SeatLead(string target)
    {
        if (_session.ExternalSeatPassLead(target, out Seat? leader) is string error)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, error);
        }

        PublishAndSyncTurn();
        return DebugCommandResult.Success(new JsonObject
        {
            ["leader"] = SeatJson(leader!),
            ["table"] = BuildSeatTableJson(),
        }.ToJsonString());
    }

    private static readonly HashSet<string> DevOnlyProjectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "workbench", "modules", "stable", "skin", "layout", "campaigns", "hosting", "seed",
    };

    [DebugCommand("tales.seat-observe", Description = "Read a player-scoped projection for an external seat ('summary', 'all', or comma-separated keys; excludes dev/workbench metadata).")]
    public DebugCommandResult SeatObserve(string name, string sections = "summary")
    {
        if (_session.FindExternalSeat(name) is not Seat seat || _session.Table is not PartyTable table)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"No external seat named '{name}' is registered.");
        }

        JsonObject projection = SessionProjection.Build(_session, options: ProjectionOptions.ForObserveSections(sections));
        foreach (string devKey in DevOnlyProjectionKeys)
        {
            projection.Remove(devKey);
        }

        IReadOnlyList<Character> party = _session.Screen == Screen.Party
            ? _session.Party
            : (IReadOnlyList<Character>?)_session.Runner?.State.Party ?? [];
        JsonArray ownedNames = new(seat.Characters
            .Where(idx => idx >= 0 && idx < party.Count)
            .Select(idx => (JsonNode)new JsonObject { ["index"] = idx + 1, ["name"] = party[idx].Name })
            .ToArray());
        JsonArray chat = new(_session.TableChat.TakeLast(25).Select(line => (JsonNode)new JsonObject
        {
            ["seq"] = line.Sequence,
            ["from"] = line.From,
            ["text"] = line.Text,
        }).ToArray());

        projection["seat"] = seat.Name;
        projection["you"] = seat.Member;
        projection["isLeader"] = table.Leader == seat.Member;
        projection["ownedCharacters"] = ownedNames.DeepClone();
        projection["chat"] = chat.DeepClone();
        projection.Remove("tableChat");

        JsonObject observed = Sections(projection, sections);
        foreach (string key in new[] { "seat", "you", "isLeader", "ownedCharacters", "table", "chat" })
        {
            observed[key] ??= projection[key]?.DeepClone();
        }

        return DebugCommandResult.Success(observed.ToJsonString());
    }

    [DebugCommand("tales.seat-leave", Description = "Detach an external-agent seat, handing its characters to Core automatic combat control.")]
    public DebugCommandResult SeatLeave(string name)
    {
        Seat? seat = _session.ExternalSeatLeave(_engine, name, out string? error);
        if (seat is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, error ?? "Could not detach seat.");
        }

        PublishAndSyncTurn();
        return DebugCommandResult.Success(new JsonObject
        {
            ["seat"] = SeatJson(seat),
            ["table"] = BuildSeatTableJson(),
        }.ToJsonString());
    }

    [DebugCommand("tales.seat-remove", Description = "Permanently remove an external-agent seat from PartyTable.")]
    public DebugCommandResult SeatRemove(string name)
    {
        if (!_session.ExternalSeatRemove(_engine, name, out string? error))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, error ?? "Could not remove seat.");
        }

        PublishAndSyncTurn();
        return DebugCommandResult.Success(new JsonObject
        {
            ["removed"] = name.Trim(),
            ["table"] = BuildSeatTableJson(),
        }.ToJsonString());
    }

    [DebugCommand("tales.seat-act", Description = "Dispatch a tales.command.v1 JSON payload as a seated external agent through PartyTable rules.")]
    public DebugCommandResult SeatAct(string name, string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Provide a tales.command.v1 JSON object.");
        }

        if (_session.FindExternalSeat(name) is not Seat seat)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"No external seat named '{name}' is registered. Join first with `tales.seat-join {name} <chars|none>`.");
        }

        if (!seat.Connected)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"External seat '{seat.Name}' is detached; rejoin first with `tales.seat-join {seat.Name} none`.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payloadJson);
        }
        catch (JsonException exception)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid JSON payload: {exception.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "The tales.seat-act payload must be a JSON object with an \"action\" field.");
            }

            ulong seen = ulong.MaxValue;
            if (document.RootElement.TryGetProperty("seenTurnId", out JsonElement seenEl)
                && seenEl.ValueKind == JsonValueKind.Number
                && seenEl.TryGetUInt64(out ulong parsedSeen))
            {
                seen = parsedSeen;
            }

            return RunSeatAction(seat, document.RootElement, seen, "seat-act");
        }
    }

    [DebugCommand("tales.seat-play", Description = "Run a play/combat/console command as a seated external agent through PartyTable rules.")]
    public DebugCommandResult SeatPlay(string name, string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Provide a command to run as the seat.");
        }

        if (_session.FindExternalSeat(name) is not Seat seat)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"No external seat named '{name}' is registered.");
        }

        if (!seat.Connected)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"External seat '{seat.Name}' is detached; rejoin first.");
        }

        using JsonDocument doc = JsonDocument.Parse(new JsonObject
        {
            ["action"] = "console",
            ["command"] = command,
        }.ToJsonString());
        return RunSeatAction(seat, doc.RootElement, ulong.MaxValue, "seat-play");
    }

    private DebugCommandResult RunSeatAction(Seat seat, JsonElement payload, ulong seen, string source)
    {
        List<string> logBefore = [.. _session.Log];
        ulong chatSeqBefore = _session.TableChat.Count > 0 ? _session.TableChat[^1].Sequence : 0;
        List<string> combatBefore = _session.Combat is CombatObservation combatSnap
            ? combatSnap.Facts.Select(fact => fact.Describe()).ToList()
            : [];

        ActionReply reply = GameCommands.RunFor(_session, _engine, seat.Member, payload, seen, source);
        _session.FinishPassing(_engine);
        PublishAndSyncTurn();

        List<string> logDelta = DiffSuffix(logBefore, _session.Log);
        List<TableChatMessage> chatDelta = _session.TableChat.Where(line => line.Sequence > chatSeqBefore).ToList();
        List<string> combatAfter = _session.Combat is CombatObservation combatNow
            ? combatNow.Facts.Select(fact => fact.Describe()).ToList()
            : [];
        List<string> combatDelta = DiffSuffix(combatBefore, combatAfter);

        JsonObject result = new()
        {
            ["accepted"] = reply.Accepted,
            ["seat"] = seat.Name,
            ["member"] = seat.Member,
            ["screen"] = _session.Screen.ToString().ToLowerInvariant(),
            ["message"] = reply.Message,
            ["logDelta"] = new JsonArray(logDelta.Select(line => (JsonNode)line).ToArray()),
            ["pendingTurn"] = _session.Wake.Current?.ToJson(),
        };
        if (chatDelta.Count > 0)
        {
            result["chatDelta"] = new JsonArray(chatDelta.Select(line => (JsonNode)$"{line.From}: {line.Text}").ToArray());
        }

        if (combatDelta.Count > 0 || _session.Screen == Screen.Combat)
        {
            result["combatLogDelta"] = new JsonArray(combatDelta.Select(line => (JsonNode)line).ToArray());
        }

        return DebugCommandResult.Success(result.ToJsonString());
    }

    private void PublishAndSyncTurn()
    {
        PendingTurn turn = _session.Wake.Observe(_session);
        if (_session.Table is PartyTable table && !_session.Hosting.Active)
        {
            table.ViewSent(_session, turn.TurnId);
        }

        _publish();
    }

    private bool TryParseClaimList(string text, out List<int> indices, out string? error)
    {
        indices = [];
        error = null;
        IReadOnlyList<Character> party = _session.Screen == Screen.Party
            ? _session.Party
            : (IReadOnlyList<Character>?)_session.Runner?.State.Party ?? [];
        foreach (string token in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!CampaignRunner.TryResolveMemberToken(party, token, out int member) || member < 1)
            {
                error = $"'{token}' is not a party member (use 1-based numbers, party1, or character names).";
                return false;
            }

            indices.Add(member - 1);
        }

        return true;
    }

    private JsonObject BuildSeatTableJson()
    {
        PartyTable? table = _session.Table;
        IReadOnlyList<Character> party = _session.Screen == Screen.Party
            ? _session.Party
            : (IReadOnlyList<Character>?)_session.Runner?.State.Party ?? [];
        return new JsonObject
        {
            ["active"] = table is not null,
            ["leader"] = table?.Leader,
            ["waiting"] = table?.Waiting(_session),
            ["seats"] = table is null
                ? new JsonArray()
                : new JsonArray(table.Seats.Select(seat => (JsonNode)SeatJson(seat, party)).ToArray()),
        };
    }

    private JsonObject SeatJson(Seat seat, IReadOnlyList<Character>? party = null)
    {
        party ??= _session.Screen == Screen.Party ? _session.Party : (IReadOnlyList<Character>?)_session.Runner?.State.Party ?? [];
        return new JsonObject
        {
            ["member"] = seat.Member,
            ["key"] = seat.Key,
            ["name"] = seat.Name,
            ["connected"] = seat.Connected,
            ["external"] = seat.External,
            ["characters"] = new JsonArray(seat.Characters.Select(idx => (JsonNode)idx).ToArray()),
            ["characterNames"] = new JsonArray(seat.Characters
                .Where(idx => idx >= 0 && idx < party.Count)
                .Select(idx => (JsonNode)party[idx].Name)
                .ToArray()),
        };
    }

    [DebugCommand("tales.heal", Description = "Restore all party tracks to maximum and clear conditions.")]
    public DebugCommandResult Heal()
    {
        if (!_session.HealParty())
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, string.Join(" ", _session.Notes));
        }

        _publish();
        return DebugCommandResult.Success("Healed party.");
    }

    [DebugCommand("tales.fx.preview", Description = "Preview an editable FX JSON recipe (raw JSON or b64:<base64>) on the live Engine FX Preview Stage.")]
    public DebugCommandResult FxPreview(string payload, string? stage = null, string? bloomIntensity = null, string? bloomThreshold = null, string? module = null)
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is unavailable in this session.");
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Provide an FX JSON object or b64:<base64> payload.");
        }

        string json;
        string trimmed = payload.Trim();
        if (trimmed.StartsWith("b64:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(trimmed[4..]);
                json = Encoding.UTF8.GetString(bytes);
            }
            catch (FormatException ex)
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid base64 FX payload: {ex.Message}");
            }
        }
        else
        {
            json = trimmed;
        }

        float? bloom = null;
        if (!string.IsNullOrWhiteSpace(bloomIntensity)
            && float.TryParse(bloomIntensity, NumberStyles.Float, CultureInfo.InvariantCulture, out float bi))
        {
            bloom = bi;
        }

        float? threshold = null;
        if (!string.IsNullOrWhiteSpace(bloomThreshold)
            && float.TryParse(bloomThreshold, NumberStyles.Float, CultureInfo.InvariantCulture, out float bt))
        {
            threshold = bt;
        }

        try
        {
            ModuleSet? pictures = _session.Set;
            string? from = string.IsNullOrWhiteSpace(module) || module == "-" ? null : module;
            if (from is not null && (pictures = _view.PreviewSetFor(from)) is null)
            {
                return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"There is no module '{from}' here to take the fx's pictures from.");
            }

            _view.FxPreview.SetPreview(
                json,
                stage,
                bloom,
                threshold,
                pictures,
                _view.PreviewTextureFor,
                from);
            _publish();
            return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
        }
        catch (Exception ex)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"FX preview failed: {ex.Message}");
        }
    }

    [DebugCommand("tales.fx.stage", Description = "Switch the FX Preview Stage mode (dungeon_cell, first_person, side_view, tactical).")]
    public DebugCommandResult FxStage(string stage)
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is unavailable.");
        }

        _view.FxPreview.SetStage(stage);
        _publish();
        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.fx.timescale", Description = "Set FX Preview Stage playback speed (1.0 normal, 0.25 slow-mo, 0 pause).")]
    public DebugCommandResult FxTimeScale(string scale)
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is unavailable.");
        }

        if (!float.TryParse(scale, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid timescale '{scale}'. Use a number like 1.0, 0.25, or 0.");
        }

        _view.FxPreview.SetTimeScale(parsed);
        _publish();
        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.fx.bloom", Description = "Set FX Preview Stage bloom intensity and optional threshold.")]
    public DebugCommandResult FxBloom(string intensity, string? threshold = null)
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is unavailable.");
        }

        if (!float.TryParse(intensity, NumberStyles.Float, CultureInfo.InvariantCulture, out float bi))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid bloom intensity '{intensity}'.");
        }

        float bt = _view.FxPreview.BloomThreshold;
        if (!string.IsNullOrWhiteSpace(threshold)
            && !float.TryParse(threshold, NumberStyles.Float, CultureInfo.InvariantCulture, out bt))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid bloom threshold '{threshold}'.");
        }

        _view.FxPreview.SetBloom(bi, bt);
        _publish();
        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.fx.trigger", Description = "Replay burst emitters / projectile flight on the FX Preview Stage.")]
    public DebugCommandResult FxTrigger()
    {
        if (_view is null || !_view.FxPreview.IsActive)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is not active.");
        }

        _view.FxPreview.Trigger();
        _publish();
        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.fx.step", Description = "Advance FX Preview Stage by N frames (default 1).")]
    public DebugCommandResult FxStep(string? frames = null)
    {
        if (_view is null || !_view.FxPreview.IsActive)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is not active.");
        }

        int count = 1;
        if (!string.IsNullOrWhiteSpace(frames)
            && (!int.TryParse(frames, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) || count < 1))
        {
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Invalid frame count '{frames}'.");
        }

        _view.FxPreview.Step(count);
        _publish();
        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.fx.clear", Description = "Exit FX Preview Stage back to normal game view.")]
    public DebugCommandResult FxClear()
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is unavailable.");
        }

        _view.FxPreview.Clear();
        _publish();
        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.fx.status", Description = "Inspect current FX Preview Stage status as JSON.")]
    public DebugCommandResult FxStatus()
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "FX Preview Stage is unavailable.");
        }

        return DebugCommandResult.Success(_view.FxPreview.Readout().ToJsonString());
    }

    [DebugCommand("tales.camera", Description = "Inspect world camera readout as JSON, or pass a camera subcommand (e.g. `tales.camera \"preset isometric\"`).")]
    public DebugCommandResult Camera(string command = "")
    {
        if (_session.Runner is not CampaignRunner runner)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "No active campaign session.");
        }

        string trimmed = command.Trim();
        if (trimmed.Length > 0 && !trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            Play("camera " + trimmed);
            _view?.Tick();
        }

        JsonObject readout = WorldCameraDomain.Project(runner);
        _view?.EnrichCameraProjection(readout);
        return DebugCommandResult.Success(readout.ToJsonString());
    }

    [DebugCommand("tales.route", Description = "The way ground navigation takes from cell point (x, y) to (x, y) in the current continuous area, searching at most this many cells a step.")]
    public DebugCommandResult Route(double fromX, double fromY, double toX, double toY, int budget)
    {
        if (_session.Runner is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before using tales.route.");
        }

        (List<WorldPoint> way, string outcome, double worst) = _session.Runner.Route(fromX, fromY, toX, toY, (uint)budget);
        return DebugCommandResult.Success(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{outcome} in {way.Count - 1} steps, slowest {worst:0.00} ms: ")
            + string.Join(" ", way.Select(at => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{at.X:0.0},{at.Y:0.0}"))));
    }

    [DebugCommand("tales.stand", Description = "Stand the party exactly at (x, y) in the current continuous area, looking along a yaw (0 north, 90 east) and pitch in degrees.")]
    public DebugCommandResult Stand(double x, double y, double yaw, double pitch)
    {
        if (_session.Runner is not { } runner)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "Start a campaign before using tales.stand.");
        }

        Definition area = runner.State.Area;
        WorldPoint at = new(area.QualifiedId, x, y, runner.Grid.GroundAt(area, x, y));
        RustyTales.Core.Domains.ContinuousWorldDomain.SyncOnPlace(runner.State, area, _ => new WorldPose(at, yaw, pitch));
        RustyTales.Core.Domains.ContinuousWorldDomain.RefreshInitialGrounded(runner);
        return DebugCommandResult.Success($"At {at.X}, {at.Y}, {at.Z}.");
    }

    [DebugCommand("tales.body", Description = "Exactly where a body of the current area stands, and what it is about.")]
    public DebugCommandResult Body(string id)
    {
        if (_session.Runner?.State is not { } state
            || RustyTales.Core.Domains.Tactics.TacticsDomain.StateOf(state.Domains).Areas.GetValueOrDefault(state.Area.QualifiedId)?.GetValueOrDefault(id) is not { } body)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, $"No body {id} in the current area.");
        }

        return DebugCommandResult.Success(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{id} at {body.WorldX:0.00},{body.WorldY:0.00},{body.WorldZ:0.00} yaw {body.Yaw:0} {body.Mind?.State} after {body.Mind?.Target}, which it saw at {body.Mind?.Seen}, {body.Mind?.SeenMs}"));
    }

    [DebugCommand("tales.route-why", Description = "Why ground navigation does or does not stand at (x, y) and pass from there to (x2, y2), a neighbouring navigation cell.")]
    public DebugCommandResult RouteWhy(double x, double y, double x2, double y2, double cell)
    {
        if (_session.Runner is not { } runner
            || runner.VoxelSession(runner.State.Area) is not { } voxels
            || (EngineSpatialBackend.NativeWalkedOf(voxels) ?? EngineSpatialBackend.NativeSessionOf(voxels)) is not { } session)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "The current area has no breakable voxels.");
        }

        List<string> lines = [];
        PlanarNavCell? Stand(double atX, double atY)
        {
            CollisionNavigationColumnResult column = _engine.Spatial.ExplainCollisionNavigationColumn(
                new CollisionNavigationColumnRequest(session, (long)Math.Floor(atX / cell), (long)Math.Floor(atY / cell)));
            PlanarNavCell? found = null;
            foreach (CollisionNavigationSample sample in column.Samples.ToArray())
            {
                lines.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{atX:0.00},{atY:0.00}: {sample.Outcome} surface {sample.SurfaceY:0.000} standing {sample.StandingY:0.000} overlap {sample.OverlapPoint}"));
                if (sample.Outcome == CollisionNavigationSampleOutcome.Support)
                {
                    found ??= sample.Cell;
                }
            }

            return found;
        }

        if (Stand(x, y) is { } from && Stand(x2, y2) is { } to)
        {
            CollisionNavigationEdgeReadout edge = _engine.Spatial.ExplainCollisionNavigationEdge(new CollisionNavigationEdgeRequest(session, from, to));
            lines.Add($"edge {edge.Outcome} admitted {edge.Admitted} from {edge.FromY:0.000} to {edge.ToY:0.000}");
        }

        return DebugCommandResult.Success(string.Join('\n', lines));
    }

    [DebugCommand("tales.voxel-sweep", Description = "Sweep falling voxel pieces along their path within a step (true or false); affects pieces that start to fall from now on.")]
    public DebugCommandResult VoxelSweep(bool on)
    {
        VoxelBreaks.Swept = on;
        return DebugCommandResult.Success($"Falling pieces are {(on ? "swept" : "not swept")}.");
    }

    [DebugCommand("tales.voxels", Description = "What the shown voxel area cost to load, and what its edits have cost since.")]
    public DebugCommandResult Voxels() => DebugCommandResult.Success(VoxelAreaRenderer.CostReport());

    [DebugCommand("tales.camera.project", Description = "Project world point (x, y, z) through the live camera via Engine CameraQueries.Project.")]
    public DebugCommandResult CameraProject(double x, double y, double z)
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "SceneView is unavailable.");
        }

        CameraProjectionResult? proj = _view.ProjectWorldPoint(new Vector3((float)x, (float)y, (float)z));
        if (proj is not CameraProjectionResult p)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "No published camera yet.");
        }

        return DebugCommandResult.Success(new JsonObject
        {
            ["u"] = Math.Round(p.NormalizedPoint.X, 5),
            ["v"] = Math.Round(p.NormalizedPoint.Y, 5),
            ["depth"] = Math.Round(p.Depth, 5),
            ["inFront"] = p.InFront,
            ["inClip"] = p.InClip,
        }.ToJsonString());
    }

    [DebugCommand("tales.camera.pick", Description = "Unproject normalized bottom-left viewport (u, v) onto the area ground/heightfield via Engine CameraQueries.Ray.")]
    public DebugCommandResult CameraPick(double u, double v)
    {
        if (_view is null)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "SceneView is unavailable.");
        }

        WorldPickResult pick = _view.PickViewport((float)u, (float)v);
        return DebugCommandResult.Success(new JsonObject
        {
            ["hit"] = pick.Hit,
            ["inBounds"] = pick.InBounds,
            ["world"] = new JsonArray(Math.Round(pick.WorldPoint.X, 4), Math.Round(pick.WorldPoint.Y, 4), Math.Round(pick.WorldPoint.Z, 4)),
            ["cell"] = new JsonArray(pick.CellX, pick.CellY),
            ["rayOrigin"] = new JsonArray(Math.Round(pick.Ray.Origin.X, 4), Math.Round(pick.Ray.Origin.Y, 4), Math.Round(pick.Ray.Origin.Z, 4)),
            ["rayDirection"] = new JsonArray(Math.Round(pick.Ray.Direction.X, 4), Math.Round(pick.Ray.Direction.Y, 4), Math.Round(pick.Ray.Direction.Z, 4)),
        }.ToJsonString());
    }

    [DebugCommand("tales.deliver", Description = "Dev/debug: deliver a systemic stimulus directly to an entity or tile (`tile:x,y`).")]
    public DebugCommandResult Deliver(string stimulus, double amount, string target)
    {
        if (_session.Runner is not CampaignRunner runner)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "No active campaign session.");
        }

        List<PlayFact> facts = RustyTales.Core.Domains.Systemic.SystemicDomain.DeliverStimulusDebug(
            runner,
            stimulus,
            (decimal)amount,
            target,
            RustyTales.Kernel.Random.DeterministicRandom.Shared);
        _publish();
        if (facts.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, refused.Reason);
        }

        return DebugCommandResult.Success($"Delivered {amount} {stimulus} to {target} ({facts.Count} fact(s)).");
    }

    [DebugCommand("tales.apply_ops", Description = "Dev/debug: apply validated closed-vocabulary systemic ops JSON to a 2D or 3D entity.")]
    public DebugCommandResult ApplyOps(string jsonPayload)
    {
        if (_session.Runner is not CampaignRunner runner)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, "No active campaign session.");
        }

        List<PlayFact> facts = RustyTales.Core.Domains.Systemic.OsirisSystemicBridge.ApplyOpsDebugJson(
            runner,
            jsonPayload,
            RustyTales.Kernel.Random.DeterministicRandom.Shared);
        _publish();
        if (facts.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            return DebugCommandResult.Failure(DebugCommandStatus.Failed, refused.Reason);
        }

        return DebugCommandResult.Success($"Applied systemic ops ({facts.Count} fact(s)).");
    }

    [DebugCommand("tales.quit", Description = "Return to the title screen.")]
    public DebugCommandResult Quit()
    {
        _session.Quit();
        _publish();
        return DebugCommandResult.Success("Returned to title screen.");
    }
}
