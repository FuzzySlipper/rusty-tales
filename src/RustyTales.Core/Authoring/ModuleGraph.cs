using System.Text.Json;
using System.Text.Json.Serialization;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring;

/// <summary>
/// A host-agnostic diagnostic graph of a loaded <see cref="ModuleSet"/>:
/// campaign entry, areas with full 2D wall/door/cell topology, area-to-area
/// teleports, key-to-door dependencies, event/scene flow graphs, asset usage,
/// and structural reachability/dead-end issues. Shared by <c>tales module graph</c>
/// and the <c>tales workbench</c> HTTP server.
/// </summary>
public sealed record ModuleGraph(
    GraphModuleInfo Module,
    IReadOnlyList<GraphDependencyInfo> Dependencies,
    IReadOnlyList<string> Extensions,
    GraphCampaignInfo? Campaign,
    GraphCounts Counts,
    IReadOnlyList<GraphArea> Areas,
    IReadOnlyList<GraphNavLink> NavigationLinks,
    IReadOnlyList<GraphEvent> Events,
    IReadOnlyList<GraphEventEdge> EventEdges,
    IReadOnlyList<GraphAsset> Assets,
    IReadOnlyList<GraphSkin> Skins,
    IReadOnlyList<GraphIssue> Issues,
    IReadOnlyList<GraphTileset>? Tilesets = null,
    IReadOnlyList<GraphEncounter>? Encounters = null,
    IReadOnlyList<GraphStyle>? Styles = null,
    IReadOnlyList<GraphSoundBank>? SoundBanks = null,
    IReadOnlyList<GraphAttachment>? Attachments = null,
    IReadOnlyList<GraphPrefab>? Prefabs = null,
    IReadOnlyList<GraphVignette>? Vignettes = null);

public sealed record GraphVignette(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    double Duration,
    bool Loop,
    double FadeIn,
    string? FallbackAsset,
    IReadOnlyList<string> LayerAssets,
    IReadOnlyList<string> Fx,
    string? SoundAsset,
    string? MusicAsset,
    IReadOnlyList<string> UsedBy);

public sealed record GraphPrefabState(
    string Id,
    string? When,
    string? SpriteAsset,
    string? MeshFile,
    IReadOnlyList<string> Fx,
    string? LightColor,
    string? SoundAsset,
    string? Label,
    bool Hidden);

public sealed record GraphPrefab(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    string Anchor,
    string? DefaultState,
    string? SpriteAsset,
    string? MeshFile,
    IReadOnlyList<string> Fx,
    string? LightColor,
    string? SoundAsset,
    string? DefaultEvent,
    bool Interact,
    string? Label,
    IReadOnlyList<GraphPrefabState> States,
    IReadOnlyList<string> PlacedIn);

public sealed record GraphAttachment(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    string Socket,
    string MediaKind,
    string? SpriteAsset,
    string? MeshFile,
    string? VdtmFile,
    double Height,
    double Scale,
    double[] Pivot,
    double[] Offset,
    double[] Rotation,
    string HandPose,
    string? Fx,
    double[] FxOffset,
    IReadOnlyList<string> UsedBy);

public sealed record GraphSoundBank(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    IReadOnlyList<string> Clips,
    double VolumeMin,
    double VolumeMax,
    double PitchMin,
    double PitchMax,
    string? Bus,
    int CooldownMs,
    IReadOnlyList<string> UsedBy);

public sealed record GraphStyle(
    string Module,
    string File,
    StyleProfile Profile);

public sealed record GraphModuleInfo(
    string Id,
    string Version,
    string Kind,
    string Title,
    string Location,
    string? Identity,
    bool IsValid);

public sealed record GraphDependencyInfo(
    string Id,
    string Version,
    string Kind,
    string Title,
    string Location);

public sealed record GraphCampaignInfo(
    string Id,
    string LocalId,
    string Name,
    string File,
    string StartArea,
    string StartEntry,
    string? IntroEvent,
    int PartyMin,
    int PartyMax,
    bool HasStartingParty,
    string? CombatPresentation,
    string? Skin);

public sealed record GraphCounts(
    int Areas,
    int Events,
    int Scenes,
    int Doors,
    int SecretDoors,
    int Encounters,
    int Monsters,
    int Items,
    int Npcs,
    int Variables,
    int Assets,
    int Skins,
    int Figures,
    int Issues);

public sealed record GraphArea(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    int Width,
    int Height,
    string? WallSet,
    bool IsStartArea,
    bool Reachable,
    bool HasEndEvent,
    int OutgoingAreaCount,
    IReadOnlyList<IReadOnlyList<string>> HorizontalEdges,
    IReadOnlyList<IReadOnlyList<string>> VerticalEdges,
    IReadOnlyList<GraphEntry> Entries,
    IReadOnlyList<GraphDoor> Doors,
    IReadOnlyList<GraphCell> Cells,
    string View = "first_person",
    GraphTilemap? Tilemap = null,
    bool Wrap = false);

public sealed record GraphTileGlyph(
    string Glyph,
    string Name,
    int? Tile,
    IReadOnlyList<int> Variants,
    string? AutotileMode,
    int? AutotileBase,
    IReadOnlyDictionary<string, int>? AutotileFrames,
    IReadOnlyList<string> ConnectsTo,
    string OutOfBounds,
    bool Passable,
    bool Door,
    string? Color,
    int MoveCost = 1,
    bool BlocksSight = false,
    string? PassableWhen = null,
    bool HasOnStep = false);

public sealed record GraphTileset(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    string SheetAsset,
    int ImageWidth,
    int ImageHeight,
    int FrameWidth,
    int FrameHeight,
    int Columns,
    int Rows,
    int FrameCount,
    IReadOnlyList<GraphTileGlyph> Tiles,
    IReadOnlyList<string> UsedBy);

public sealed record GraphTileLayer(
    IReadOnlyList<string> Rows,
    IReadOnlyList<int[]> Frames,
    IReadOnlyList<int[]> Bitmasks);

public sealed record GraphTilemap(
    string TilesetId,
    string SheetAsset,
    int Width,
    int Height,
    double? Zoom,
    IReadOnlyList<GraphTileLayer> Layers);

public sealed record GraphEncounter(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    GraphTilemap? Tilemap);

public sealed record GraphEntry(
    string Name,
    int X,
    int Y,
    string Facing,
    bool IsCampaignStart,
    bool Reachable,
    int IncomingTeleports);

public sealed record GraphDoor(
    string Id,
    int X,
    int Y,
    string Facing,
    bool Locked,
    string? KeyItem,
    string? PickCheck,
    string? ForceCheck,
    string? UnlockEvent,
    IReadOnlyList<string> OpenedByEvents,
    IReadOnlyList<string> KeySourceEvents,
    bool Reachable);

public sealed record GraphCell(
    int X,
    int Y,
    string? Zone,
    string? EventId,
    string? EventKind,
    string? EventSummary,
    string? Facing,
    bool Once,
    string? Backdrop,
    string? PropSprite,
    string? PropHidden,
    string Reachability,
    bool Darkness = false,
    bool Antimagic = false,
    bool Spinner = false,
    string? When = null,
    string? PropWhen = null,
    string? PrefabId = null,
    string? PrefabState = null,
    string? PrefabVar = null);

public sealed record GraphNavLink(
    string Kind,
    string FromArea,
    string ToArea,
    string? ToEntry,
    string? ViaEvent,
    string? DoorId,
    string? ItemId,
    string Label,
    IReadOnlyList<int[]> SourceCells);

public sealed record GraphEvent(
    string Id,
    string LocalId,
    string Module,
    string File,
    string JsonPath,
    string Kind,
    string Summary,
    string? SceneId,
    string? SceneNode,
    string? Picture,
    string? Sound,
    string? Music,
    string? Encounter,
    string? TeleportArea,
    string? TeleportEntry,
    string? OpenDoor,
    bool Reachable,
    IReadOnlyList<GraphEventTrigger> Triggers);

public sealed record GraphEventTrigger(
    string Kind,
    string? AreaId,
    int? X,
    int? Y,
    string? DoorId,
    string? Facing,
    bool Once);

public sealed record GraphEventEdge(
    string From,
    string To,
    string Kind,
    string Label,
    string? Guard);

public sealed record GraphAssetAnimation(
    IReadOnlyList<int> Frames,
    double Fps,
    bool Loop);

public sealed record GraphAsset(
    string Id,
    string LocalId,
    string Module,
    string File,
    string DefinitionFile,
    string Media,
    string Category,
    string Sampling,
    int? Width,
    int? Height,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, int[]>? Regions,
    int[]? FrameSize,
    int? FrameCount,
    IReadOnlyDictionary<string, GraphAssetAnimation>? Animations,
    string? Faces,
    int[]? Anchor,
    double? HeightCells,
    IReadOnlyList<string> UsedBy);

public sealed record GraphSkin(
    string Id,
    string LocalId,
    string Name,
    string Module,
    string File,
    bool IsCampaignSkin,
    IReadOnlyDictionary<string, string> Colors,
    string? PanelAsset,
    string? FrameAsset,
    int? FrameSlice,
    string? ButtonAsset,
    int? ButtonSlice,
    string? TitleAsset,
    IReadOnlyDictionary<string, double>? Layout,
    string? BodyFont = null,
    string? HeadingFont = null,
    string? MonoFont = null,
    string? ReticleAsset = null,
    string? CursorAsset = null,
    string? MarkerAsset = null);

public sealed record GraphIssue(
    string Severity,
    string Code,
    string Message,
    string? Module = null,
    string? File = null,
    string? JsonPath = null,
    string? AreaId = null,
    int[]? Cell = null,
    string? EventId = null,
    string? DoorId = null);

/// <summary>Builds a <see cref="ModuleGraph"/> from a loaded <see cref="ModuleSet"/>.</summary>
public static class ModuleGraphBuilder
{
    /// <summary>Areas with more than this many cells (128×128) emit compact graph output (authored cells only; no full edge/frame matrices) while preserving full reachability analysis.</summary>
    private const int LargeGraphAreaCellLimit = 16384;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static ModuleGraph Build(ModuleSet set)
    {
        ArgumentNullException.ThrowIfNull(set);

        ModuleManifest? root = set.Root;
        GraphModuleInfo moduleInfo = root is null
            ? new GraphModuleInfo("unknown", "0.0.0", "unknown", "Unloaded module", "", "", false)
            : new GraphModuleInfo(
                root.Id,
                root.Version.ToString(),
                ModuleKinds.Name(root.Kind),
                root.Title,
                root.Source.Location,
                root.Source.Identity,
                set.IsValid);

        List<GraphDependencyInfo> deps = set.LoadOrder
            .Select(loaded => loaded.Manifest)
            .Where(manifest => root is null || manifest.Id != root.Id)
            .Select(manifest => new GraphDependencyInfo(
                manifest.Id,
                manifest.Version.ToString(),
                ModuleKinds.Name(manifest.Kind),
                manifest.Title,
                manifest.Source.Location))
            .ToList();

        List<GraphIssue> issues = [];
        foreach (ModuleDiagnostic diagnostic in set.Diagnostics)
        {
            issues.Add(new GraphIssue(
                "error",
                diagnostic.Rule,
                diagnostic.Message,
                diagnostic.Module,
                diagnostic.File,
                diagnostic.JsonPath));
        }

        if (set.Rules is not RuleSet rules)
        {
            return new ModuleGraph(
                moduleInfo,
                deps,
                set.Extensions,
                null,
                new GraphCounts(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, issues.Count),
                [],
                [],
                [],
                [],
                [],
                [],
                issues,
                [],
                []);
        }

        Definition? campaignDef = root is null
            ? rules.OfType(DefinitionTypes.Campaign).FirstOrDefault()
            : rules.OfType(DefinitionTypes.Campaign).FirstOrDefault(def => def.Module == root.Id)
              ?? rules.OfType(DefinitionTypes.Campaign).FirstOrDefault();

        GraphCampaignInfo? campaignInfo = null;
        string? startAreaId = null;
        string? startEntryName = null;
        string? introEventId = null;

        if (campaignDef is not null)
        {
            Definition startArea = rules.Reference(campaignDef, "$.start.area");
            startAreaId = startArea.QualifiedId;
            startEntryName = campaignDef.Json.GetProperty("start").GetProperty("entry").GetString()!;
            introEventId = TryRef(rules, campaignDef, "$.intro")?.QualifiedId;
            (int partyMin, int partyMax) = RustyTales.Core.Domains.PartyDomain.SizeOf(campaignDef);
            campaignInfo = new GraphCampaignInfo(
                campaignDef.QualifiedId,
                campaignDef.Id,
                campaignDef.Name,
                campaignDef.File,
                startAreaId,
                startEntryName,
                introEventId,
                partyMin,
                partyMax,
                campaignDef.Json.TryGetProperty("starting_party", out _),
                TryString(campaignDef.Json, "combat_presentation"),
                TryRef(rules, campaignDef, "$.skin")?.QualifiedId);
        }

        // Index all events and outgoing event edges.
        List<Definition> eventDefs = rules.OfType(DefinitionTypes.Event).ToList();
        Dictionary<string, Definition> eventsById = eventDefs.ToDictionary(def => def.QualifiedId, StringComparer.Ordinal);
        Dictionary<string, List<GraphEventEdge>> outEdges = eventDefs.ToDictionary(def => def.QualifiedId, _ => new List<GraphEventEdge>(), StringComparer.Ordinal);
        List<GraphEventEdge> allEventEdges = [];

        Dictionary<string, (string TargetAreaId, string TargetEntry)> teleports = new(StringComparer.Ordinal);
        Dictionary<string, string> generatorTeleports = new(StringComparer.Ordinal);
        Dictionary<string, List<string>> openEventsByDoorId = new(StringComparer.Ordinal);
        Dictionary<string, List<string>> itemSourcesByItemId = new(StringComparer.Ordinal);
        Dictionary<string, List<GraphEventTrigger>> triggersByEvent = eventDefs.ToDictionary(def => def.QualifiedId, _ => new List<GraphEventTrigger>(), StringComparer.Ordinal);

        if (introEventId is not null && triggersByEvent.TryGetValue(introEventId, out List<GraphEventTrigger>? introTriggers))
        {
            introTriggers.Add(new GraphEventTrigger("campaign_intro", startAreaId, null, null, null, null, true));
        }

        foreach (Definition evt in eventDefs)
        {
            string kind = evt.Json.GetProperty("kind").GetString()!;
            void AddEdge(string targetId, string edgeKind, string label, string? guard = null)
            {
                GraphEventEdge edge = new(evt.QualifiedId, targetId, edgeKind, label, guard);
                outEdges[evt.QualifiedId].Add(edge);
                allEventEdges.Add(edge);
            }

            if (TryRef(rules, evt, "$.next") is Definition nextDef)
            {
                AddEdge(nextDef.QualifiedId, "next", "next");
            }

            switch (kind)
            {
                case "menu" when evt.Json.TryGetProperty("options", out JsonElement options):
                {
                    int idx = 0;
                    foreach (JsonElement opt in options.EnumerateArray())
                    {
                        if (TryRef(rules, evt, $"$.options[{idx}].next") is Definition optNext)
                        {
                            string label = TryString(opt, "label") ?? $"Option {idx + 1}";
                            string? guard = TryString(opt, "when");
                            AddEdge(optNext.QualifiedId, "choice", label, guard);
                        }

                        idx++;
                    }

                    break;
                }
                case "ask":
                {
                    if (evt.Json.TryGetProperty("topics", out JsonElement topics))
                    {
                        int idx = 0;
                        foreach (JsonElement topic in topics.EnumerateArray())
                        {
                            if (TryRef(rules, evt, $"$.topics[{idx}].next") is Definition topicNext)
                            {
                                string label = topic.TryGetProperty("keywords", out JsonElement kws) && kws.GetArrayLength() > 0
                                    ? kws[0].GetString()!
                                    : $"topic {idx + 1}";
                                string? guard = TryString(topic, "when");
                                AddEdge(topicNext.QualifiedId, "ask", label, guard);
                            }

                            idx++;
                        }
                    }

                    if (TryRef(rules, evt, "$.default_next") is Definition defaultNext)
                    {
                        AddEdge(defaultNext.QualifiedId, "ask_default", "default");
                    }

                    if (TryRef(rules, evt, "$.bye_next") is Definition byeNext)
                    {
                        AddEdge(byeNext.QualifiedId, "ask_bye", "bye");
                    }

                    break;
                }
                case "prompt":
                {
                    if (TryRef(rules, evt, "$.on_success") is Definition successNext)
                    {
                        AddEdge(successNext.QualifiedId, "prompt_success", "success");
                    }

                    if (TryRef(rules, evt, "$.on_failure") is Definition failNext)
                    {
                        AddEdge(failNext.QualifiedId, "prompt_failure", "failure");
                    }

                    if (TryRef(rules, evt, "$.on_cancel") is Definition cancelNext)
                    {
                        AddEdge(cancelNext.QualifiedId, "prompt_cancel", "cancel");
                    }

                    break;
                }
                case "branch":
                {
                    if (evt.Json.TryGetProperty("branches", out JsonElement branches))
                    {
                        int idx = 0;
                        foreach (JsonElement br in branches.EnumerateArray())
                        {
                            if (TryRef(rules, evt, $"$.branches[{idx}].next") is Definition brNext)
                            {
                                string? guard = TryString(br, "when");
                                AddEdge(brNext.QualifiedId, "branch", guard ?? $"branch {idx + 1}", guard);
                            }

                            idx++;
                        }
                    }

                    if (TryRef(rules, evt, "$.otherwise") is Definition otherwiseDef)
                    {
                        AddEdge(otherwiseDef.QualifiedId, "otherwise", "otherwise");
                    }

                    break;
                }
                case "check" or "pay":
                {
                    if (TryRef(rules, evt, "$.on_success") is Definition succ)
                    {
                        AddEdge(succ.QualifiedId, "success", "on_success");
                    }

                    if (TryRef(rules, evt, "$.on_failure") is Definition fail)
                    {
                        AddEdge(fail.QualifiedId, "failure", "on_failure");
                    }

                    break;
                }
                case "observe":
                {
                    if (TryRef(rules, evt, "$.on_observed") is Definition observed)
                    {
                        AddEdge(observed.QualifiedId, "observed", "on_observed");
                    }

                    if (TryRef(rules, evt, "$.on_unseen") is Definition unseen)
                    {
                        AddEdge(unseen.QualifiedId, "unseen", "on_unseen");
                    }

                    break;
                }
                case "combat":
                {
                    if (TryRef(rules, evt, "$.on_win") is Definition win)
                    {
                        AddEdge(win.QualifiedId, "win", "on_win");
                    }

                    if (TryRef(rules, evt, "$.on_lose") is Definition lose)
                    {
                        AddEdge(lose.QualifiedId, "lose", "on_lose");
                    }

                    if (TryRef(rules, evt, "$.on_draw") is Definition draw)
                    {
                        AddEdge(draw.QualifiedId, "draw", "on_draw");
                    }

                    if (TryRef(rules, evt, "$.on_flee") is Definition flee)
                    {
                        AddEdge(flee.QualifiedId, "flee", "on_flee");
                    }

                    if (TryRef(rules, evt, "$.encounter") is Definition encDef
                        && encDef.Json.TryGetProperty("triggers", out JsonElement encTriggers))
                    {
                        int tIdx = 0;
                        foreach (JsonElement triggerEl in encTriggers.EnumerateArray())
                        {
                            if (TryRef(rules, encDef, $"$.triggers[{tIdx}].event") is Definition trigEvt)
                            {
                                string? guard = TryString(triggerEl, "when");
                                AddEdge(trigEvt.QualifiedId, "trigger", $"trigger {tIdx + 1}", guard);
                            }

                            tIdx++;
                        }
                    }

                    break;
                }
                case "take" or "join" or "dismiss":
                {
                    if (TryRef(rules, evt, "$.on_refused") is Definition refused)
                    {
                        AddEdge(refused.QualifiedId, "refused", "on_refused");
                    }

                    break;
                }
                case "rest":
                {
                    if (TryRef(rules, evt, "$.wandering.event") is Definition wandering)
                    {
                        AddEdge(wandering.QualifiedId, "wandering", "wandering", TryString(evt.Json.GetProperty("wandering"), "when"));
                    }

                    if (TryRef(rules, evt, "$.ambush.on_win") is Definition ambushWin)
                    {
                        AddEdge(ambushWin.QualifiedId, "ambush_win", "ambush.on_win");
                    }

                    if (TryRef(rules, evt, "$.ambush.on_lose") is Definition ambushLose)
                    {
                        AddEdge(ambushLose.QualifiedId, "ambush_lose", "ambush.on_lose");
                    }

                    if (TryRef(rules, evt, "$.ambush.on_flee") is Definition ambushFlee)
                    {
                        AddEdge(ambushFlee.QualifiedId, "ambush_flee", "ambush.on_flee");
                    }

                    break;
                }
                case "teleport":
                {
                    if (TryRef(rules, evt, "$.area") is Definition destArea && TryString(evt.Json, "entry") is string destEntry)
                    {
                        teleports[evt.QualifiedId] = (destArea.QualifiedId, destEntry);
                    }
                    else if (TryRef(rules, evt, "$.generator") is Definition destGen)
                    {
                        generatorTeleports[evt.QualifiedId] = destGen.QualifiedId;
                    }

                    break;
                }
                case "open":
                {
                    if (TryString(evt.Json, "door") is string doorId)
                    {
                        AddToMap(openEventsByDoorId, doorId, evt.QualifiedId);
                    }

                    break;
                }
                case "give":
                {
                    if (TryRef(rules, evt, "$.item") is Definition givenItem)
                    {
                        AddToMap(itemSourcesByItemId, givenItem.QualifiedId, evt.QualifiedId);
                    }

                    break;
                }
                case "treasure":
                {
                    if (evt.Json.TryGetProperty("items", out JsonElement itemsEl))
                    {
                        for (int i = 0; i < itemsEl.GetArrayLength(); i++)
                        {
                            if (TryRef(rules, evt, $"$.items[{i}]") is Definition treasureItem)
                            {
                                AddToMap(itemSourcesByItemId, treasureItem.QualifiedId, evt.QualifiedId);
                            }
                        }
                    }

                    break;
                }
                case "shop":
                {
                    if (evt.Json.TryGetProperty("items", out JsonElement shopItems))
                    {
                        for (int i = 0; i < shopItems.GetArrayLength(); i++)
                        {
                            if (TryRef(rules, evt, $"$.items[{i}].item") is Definition shopItem)
                            {
                                AddToMap(itemSourcesByItemId, shopItem.QualifiedId, evt.QualifiedId);
                            }
                        }
                    }

                    break;
                }
            }
        }

        // Parse areas into mutable builders so we can compute cross-area reachability cleanly.
        List<Definition> areaDefs = rules.OfType(DefinitionTypes.Area).ToList();
        Dictionary<string, AreaAnalysis> areaAnalyses = new(StringComparer.Ordinal);
        foreach (Definition areaDef in areaDefs)
        {
            AreaAnalysis analysis = ParseArea(rules, areaDef, startAreaId, startEntryName, eventsById, triggersByEvent);
            areaAnalyses[areaDef.QualifiedId] = analysis;
        }

        // Iterative fixed-point reachability across areas, entries, walkable cells, doors, and event chains.
        HashSet<string> reachableAreas = new(StringComparer.Ordinal);
        HashSet<(string AreaId, string EntryName)> reachableEntries = [];
        HashSet<(string AreaId, int X, int Y)> reachableBorderSeeds = [];
        HashSet<string> reachableEvents = new(StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> eventAreas = eventDefs.ToDictionary(def => def.QualifiedId, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);

        if (startAreaId is not null && areaAnalyses.ContainsKey(startAreaId))
        {
            reachableAreas.Add(startAreaId);
            if (startEntryName is not null)
            {
                reachableEntries.Add((startAreaId, startEntryName));
            }
        }

        if (introEventId is not null && eventsById.ContainsKey(introEventId))
        {
            reachableEvents.Add(introEventId);
            if (startAreaId is not null)
            {
                eventAreas[introEventId].Add(startAreaId);
            }
        }

        if (campaignDef is not null && campaignDef.Json.TryGetProperty("step_events", out JsonElement campStepEvents))
        {
            int idx = 0;
            foreach (JsonElement stepEntry in campStepEvents.EnumerateArray())
            {
                if (TryRef(rules, campaignDef, $"$.step_events[{idx}].event") is Definition stepEvt
                    && eventsById.ContainsKey(stepEvt.QualifiedId))
                {
                    reachableEvents.Add(stepEvt.QualifiedId);
                    if (startAreaId is not null)
                    {
                        eventAreas[stepEvt.QualifiedId].Add(startAreaId);
                    }

                    if (triggersByEvent.TryGetValue(stepEvt.QualifiedId, out List<GraphEventTrigger>? stepTriggers))
                    {
                        stepTriggers.Add(new GraphEventTrigger("step_event", null, null, null, null, null, false));
                    }
                }

                idx++;
            }
        }

        if (campaignDef is not null && campaignDef.Json.TryGetProperty("actions", out JsonElement campActions))
        {
            int idx = 0;
            foreach (JsonElement actionEntry in campActions.EnumerateArray())
            {
                if (TryRef(rules, campaignDef, $"$.actions[{idx}].event") is Definition actionEvt
                    && eventsById.ContainsKey(actionEvt.QualifiedId))
                {
                    reachableEvents.Add(actionEvt.QualifiedId);
                    if (startAreaId is not null)
                    {
                        eventAreas[actionEvt.QualifiedId].Add(startAreaId);
                    }

                    if (triggersByEvent.TryGetValue(actionEvt.QualifiedId, out List<GraphEventTrigger>? actionTriggers))
                    {
                        actionTriggers.Add(new GraphEventTrigger("action", null, null, null, TryString(actionEntry, "id"), TryString(actionEntry, "when"), false));
                    }
                }

                idx++;
            }
        }

        Dictionary<string, Definition> generatorsById = rules.OfType(DefinitionTypes.Generator)
            .ToDictionary(def => def.QualifiedId, StringComparer.Ordinal);
        HashSet<string> reachableGenerators = new(StringComparer.Ordinal);
        HashSet<string> expandedGenerators = new(StringComparer.Ordinal);

        if (campaignDef is not null && TryRef(rules, campaignDef, "$.start.generator") is Definition startGen)
        {
            reachableGenerators.Add(startGen.QualifiedId);
        }

        // Modules with bounded scripts can teleport into any generator via inline op({ op: "event", event: { kind: "teleport", generator } }).
        if (rules.Scripts.Modules.Count > 0)
        {
            foreach (string genId in generatorsById.Keys)
            {
                reachableGenerators.Add(genId);
            }
        }

        Dictionary<string, (int SeedCount, AreaWalkMask Walkable)> walkCache = new(StringComparer.Ordinal);
        bool changed = true;
        while (changed)
        {
            changed = false;

            // 1. Walk each reachable area from its reachable entries to mark cell/door events reachable.
            foreach (string areaId in reachableAreas.ToList())
            {
                AreaAnalysis area = areaAnalyses[areaId];
                List<(int X, int Y)> seeds = area.Entries
                    .Where(entry => reachableEntries.Contains((areaId, entry.Name)))
                    .Select(entry => (entry.X, entry.Y))
                    .Concat(reachableBorderSeeds.Where(seed => seed.AreaId == areaId).Select(seed => (seed.X, seed.Y)))
                    .Distinct()
                    .ToList();
                if (seeds.Count == 0)
                {
                    continue;
                }

                if (walkCache.TryGetValue(areaId, out (int SeedCount, AreaWalkMask Walkable) cachedWalk)
                    && cachedWalk.SeedCount == seeds.Count)
                {
                    continue;
                }

                AreaWalkMask allWalkable = WalkArea(area, seeds, allowLockedDoors: true, allowSecretDoors: true);
                walkCache[areaId] = (seeds.Count, allWalkable);
                foreach (AreaExitInfo exit in area.Exits)
                {
                    if (!areaAnalyses.TryGetValue(exit.TargetAreaId, out AreaAnalysis? targetAnalysis))
                    {
                        continue;
                    }

                    bool borderReachable = false;
                    int sideLen = exit.Side is Facing.North or Facing.South ? area.Map.Width : area.Map.Height;
                    for (int i = 0; i < sideLen; i++)
                    {
                        (int wx, int wy) = exit.Side switch
                        {
                            Facing.North => (i, 0),
                            Facing.South => (i, area.Map.Height - 1),
                            Facing.West => (0, i),
                            _ => (area.Map.Width - 1, i),
                        };
                        if (!allWalkable.Contains(wx, wy))
                        {
                            continue;
                        }

                        Edge borderEdge = AreaMap.EffectiveEdge(area.Map.EdgeOf(wx, wy, exit.Side), exit.Side);
                        if (borderEdge is Edge.Wall or Edge.Secret)
                        {
                            continue;
                        }

                        borderReachable = true;
                        if (exit.EntryName is null)
                        {
                            (int dx, int dy) = exit.Side switch
                            {
                                Facing.North => (Math.Clamp(wx, 0, targetAnalysis.Map.Width - 1), targetAnalysis.Map.Height - 1),
                                Facing.South => (Math.Clamp(wx, 0, targetAnalysis.Map.Width - 1), 0),
                                Facing.West => (targetAnalysis.Map.Width - 1, Math.Clamp(wy, 0, targetAnalysis.Map.Height - 1)),
                                _ => (0, Math.Clamp(wy, 0, targetAnalysis.Map.Height - 1)),
                            };
                            if (reachableBorderSeeds.Add((exit.TargetAreaId, dx, dy)))
                            {
                                changed = true;
                            }
                        }
                    }

                    if (borderReachable)
                    {
                        if (reachableAreas.Add(exit.TargetAreaId))
                        {
                            changed = true;
                        }

                        if (exit.EntryName is not null && reachableEntries.Add((exit.TargetAreaId, exit.EntryName)))
                        {
                            changed = true;
                        }
                    }
                }
                foreach (CellInfo cell in area.Cells.Values)
                {
                    if (cell.EventId is not null
                        && (allWalkable.Contains(cell.X, cell.Y)
                            || IsTilemapInteractableFromAdjacent(area, cell, allWalkable)))
                    {
                        if (reachableEvents.Add(cell.EventId))
                        {
                            changed = true;
                        }

                        if (eventAreas[cell.EventId].Add(areaId))
                        {
                            changed = true;
                        }
                    }
                }

                foreach (DoorInfo door in area.Doors)
                {
                    (int nx, int ny) = Step(door.X, door.Y, door.Facing);
                    bool doorTouched = allWalkable.Contains(door.X, door.Y) || allWalkable.Contains(nx, ny);
                    if (doorTouched && door.UnlockEvent is not null)
                    {
                        if (reachableEvents.Add(door.UnlockEvent))
                        {
                            changed = true;
                        }

                        if (eventAreas[door.UnlockEvent].Add(areaId))
                        {
                            changed = true;
                        }
                    }
                }

                if (area.ResolvedTilemap is { Tileset.HasStepEffects: true } stepTilemap)
                {
                    for (int wy = 0; wy < allWalkable.Height; wy++)
                    {
                        int rowOffset = wy * allWalkable.Width;
                        for (int wx = 0; wx < allWalkable.Width; wx++)
                        {
                            if (!allWalkable.Visited[rowOffset + wx])
                            {
                                continue;
                            }

                            for (int layerIdx = 0; layerIdx < stepTilemap.Layers.Count; layerIdx++)
                            {
                                ResolvedTile tile = stepTilemap.Layers[layerIdx].At(wx, wy);
                                if (tile.Frame < 0
                                    || !stepTilemap.Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph)
                                    || glyph.OnStepPath is not string onStepPath)
                                {
                                    continue;
                                }

                                if (TryRef(rules, stepTilemap.Tileset.Definition, $"{onStepPath}.event") is Definition stepEvt)
                                {
                                    if (reachableEvents.Add(stepEvt.QualifiedId))
                                    {
                                        changed = true;
                                    }

                                    if (eventAreas[stepEvt.QualifiedId].Add(areaId))
                                    {
                                        changed = true;
                                    }
                                }
                            }
                        }
                    }
                }

                foreach (string actorEventId in area.ActorEventIds)
                {
                    if (reachableEvents.Add(actorEventId))
                    {
                        changed = true;
                    }

                    if (eventAreas[actorEventId].Add(areaId))
                    {
                        changed = true;
                    }
                }
            }

            // 2. Propagate along event edges and teleports.
            foreach (string evtId in reachableEvents.ToList())
            {
                HashSet<string> sourceAreas = eventAreas[evtId];
                foreach (GraphEventEdge edge in outEdges[evtId])
                {
                    if (reachableEvents.Add(edge.To))
                    {
                        changed = true;
                    }

                    foreach (string a in sourceAreas)
                    {
                        if (eventAreas[edge.To].Add(a))
                        {
                            changed = true;
                        }
                    }
                }

                if (teleports.TryGetValue(evtId, out (string TargetArea, string TargetEntry) dest) && areaAnalyses.ContainsKey(dest.TargetArea))
                {
                    if (reachableAreas.Add(dest.TargetArea))
                    {
                        changed = true;
                    }

                    if (reachableEntries.Add((dest.TargetArea, dest.TargetEntry)))
                    {
                        changed = true;
                    }

                    // If a teleport chains to a `next` event, that next event runs in the destination area.
                    foreach (GraphEventEdge edge in outEdges[evtId])
                    {
                        if (eventAreas[edge.To].Add(dest.TargetArea))
                        {
                            changed = true;
                        }
                    }
                }

                if (generatorTeleports.TryGetValue(evtId, out string? destGenId) && generatorsById.ContainsKey(destGenId))
                {
                    if (reachableGenerators.Add(destGenId))
                    {
                        changed = true;
                    }
                }
            }

            // 3. Expand reachable procedural generators (and any fragments they stamp) to mark emitted events reachable.
            foreach (string genId in reachableGenerators.ToList())
            {
                if (!expandedGenerators.Add(genId) || !generatorsById.TryGetValue(genId, out Definition? genDef))
                {
                    continue;
                }

                void MarkGeneratorEvents(Definition sourceDef, string triggerKind)
                {
                    foreach (ReferenceSite site in sourceDef.References)
                    {
                        if (site.Kind is ReferenceKind { DefinitionType: "event" }
                            && TryRef(rules, sourceDef, site.JsonPath) is Definition genEvt
                            && eventsById.ContainsKey(genEvt.QualifiedId))
                        {
                            if (reachableEvents.Add(genEvt.QualifiedId))
                            {
                                changed = true;
                            }

                            if (triggersByEvent.TryGetValue(genEvt.QualifiedId, out List<GraphEventTrigger>? genTriggers)
                                && !genTriggers.Any(t => t.Kind == triggerKind && t.AreaId == sourceDef.QualifiedId))
                            {
                                genTriggers.Add(new GraphEventTrigger(triggerKind, sourceDef.QualifiedId, null, null, null, null, false));
                            }
                        }
                    }
                }

                MarkGeneratorEvents(genDef, "generator");
                foreach (ReferenceSite site in genDef.References)
                {
                    if (site.Kind is ReferenceKind { DefinitionType: "fragment" }
                        && TryRef(rules, genDef, site.JsonPath) is Definition fragDef)
                    {
                        MarkGeneratorEvents(fragDef, "fragment");
                    }
                }
            }
        }

        // If there is no campaign definition (e.g. standalone ruleset or partial module), treat all areas/events as unflagged for campaign reachability.
        bool hasCampaign = campaignDef is not null;

        // Build Navigation Links (area -> area teleports, open events -> doors, key sources -> locked doors).
        List<GraphNavLink> navLinks = [];
        Dictionary<(string AreaId, string EntryName), int> incomingTeleportsByEntry = [];
        Dictionary<string, HashSet<string>> outgoingAreasByArea = areaAnalyses.Keys.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        Dictionary<string, bool> areaHasEnd = areaAnalyses.Keys.ToDictionary(id => id, _ => false, StringComparer.Ordinal);

        foreach (Definition evt in eventDefs)
        {
            if (evt.Json.GetProperty("kind").GetString() == "end")
            {
                foreach (string a in eventAreas[evt.QualifiedId])
                {
                    areaHasEnd[a] = true;
                }
            }
        }

        // Map each event back to the area cells that can trigger it (transitively within the event graph).
        Dictionary<string, List<(string AreaId, int X, int Y)>> cellSourcesByEvent = FindEventSourceCells(areaAnalyses, outEdges, eventDefs);

        foreach ((string teleportEventId, (string destArea, string destEntry)) in teleports)
        {
            if (!areaAnalyses.ContainsKey(destArea))
            {
                continue;
            }

            List<(string AreaId, int X, int Y)> sources = cellSourcesByEvent.TryGetValue(teleportEventId, out List<(string AreaId, int X, int Y)>? found)
                ? found
                : [];
            IEnumerable<string> fromAreas = sources.Count > 0
                ? sources.Select(s => s.AreaId).Distinct(StringComparer.Ordinal)
                : eventAreas[teleportEventId].Count > 0
                    ? eventAreas[teleportEventId]
                    : startAreaId is not null ? [startAreaId] : [];

            foreach (string fromArea in fromAreas)
            {
                List<int[]> cells = sources.Where(s => s.AreaId == fromArea).Select(s => new[] { s.X, s.Y }).ToList();
                string destName = areaAnalyses[destArea].Name;
                navLinks.Add(new GraphNavLink(
                    "teleport",
                    fromArea,
                    destArea,
                    destEntry,
                    teleportEventId,
                    null,
                    null,
                    $"→ {destName} ({destEntry})",
                    cells));
                incomingTeleportsByEntry[(destArea, destEntry)] = incomingTeleportsByEntry.GetValueOrDefault((destArea, destEntry)) + 1;
                if (fromArea != destArea)
                {
                    outgoingAreasByArea[fromArea].Add(destArea);
                }
            }
        }

        foreach (AreaAnalysis area in areaAnalyses.Values)
        {
            foreach (AreaExitInfo exit in area.Exits)
            {
                if (!areaAnalyses.TryGetValue(exit.TargetAreaId, out AreaAnalysis? destAnalysis))
                {
                    continue;
                }

                string sideLabel = Facings.Name(exit.Side);
                navLinks.Add(new GraphNavLink(
                    "exit",
                    area.Id,
                    exit.TargetAreaId,
                    exit.EntryName,
                    null,
                    null,
                    null,
                    $"→ {destAnalysis.Name} ({sideLabel})",
                    []));
                if (exit.EntryName is not null)
                {
                    incomingTeleportsByEntry[(exit.TargetAreaId, exit.EntryName)] =
                        incomingTeleportsByEntry.GetValueOrDefault((exit.TargetAreaId, exit.EntryName)) + 1;
                }

                if (area.Id != exit.TargetAreaId)
                {
                    outgoingAreasByArea[area.Id].Add(exit.TargetAreaId);
                }
            }
        }

        // Build final GraphArea records and check area/door/cell issues.
        List<GraphArea> graphAreas = [];
        int totalDoors = 0;
        int totalSecrets = 0;

        foreach (AreaAnalysis area in areaAnalyses.Values.OrderBy(a => !a.IsStartArea).ThenBy(a => a.Id, StringComparer.Ordinal))
        {
            bool areaReachable = !hasCampaign || reachableAreas.Contains(area.Id);
            List<(int X, int Y)> seedPoints = area.Entries
                .Where(e => !hasCampaign || reachableEntries.Contains((area.Id, e.Name)))
                .Select(e => (e.X, e.Y))
                .ToList();
            if (seedPoints.Count == 0 && !hasCampaign && area.Entries.Count > 0)
            {
                seedPoints.Add((area.Entries[0].X, area.Entries[0].Y));
            }

            int secretCount = area.HasExplicitMap ? CountSecretEdges(area.Map) : 0;
            AreaWalkMask openCells;
            AreaWalkMask lockedCells;
            AreaWalkMask secretCells;
            if (seedPoints.Count == 0)
            {
                openCells = AreaWalkMask.Empty(area.Map.Width, area.Map.Height);
                lockedCells = openCells;
                secretCells = openCells;
            }
            else if (area.LockedEdgeKeys.Count == 0 && secretCount == 0)
            {
                openCells = walkCache.TryGetValue(area.Id, out (int SeedCount, AreaWalkMask Walkable) cached) && cached.SeedCount == seedPoints.Count
                    ? cached.Walkable
                    : WalkArea(area, seedPoints, allowLockedDoors: true, allowSecretDoors: true);
                lockedCells = openCells;
                secretCells = openCells;
            }
            else
            {
                openCells = WalkArea(area, seedPoints, allowLockedDoors: false, allowSecretDoors: false);
                lockedCells = area.LockedEdgeKeys.Count == 0
                    ? openCells
                    : WalkArea(area, seedPoints, allowLockedDoors: true, allowSecretDoors: false);
                secretCells = secretCount == 0
                    ? lockedCells
                    : WalkArea(area, seedPoints, allowLockedDoors: true, allowSecretDoors: true);
            }

            totalSecrets += secretCount;
            totalDoors += area.Doors.Count;

            List<GraphEntry> entries = area.Entries.Select(entry => new GraphEntry(
                entry.Name,
                entry.X,
                entry.Y,
                Facings.Name(entry.Facing),
                entry.IsCampaignStart,
                !hasCampaign || reachableEntries.Contains((area.Id, entry.Name)),
                incomingTeleportsByEntry.GetValueOrDefault((area.Id, entry.Name))))
                .ToList();

            List<GraphDoor> doors = [];
            foreach (DoorInfo door in area.Doors)
            {
                (int nx, int ny) = Step(door.X, door.Y, door.Facing);
                bool doorReachable = areaReachable && (secretCells.Contains(door.X, door.Y) || secretCells.Contains(nx, ny));
                List<string> openedBy = openEventsByDoorId.TryGetValue(door.Id, out List<string>? openers)
                    ? openers.Where(id => eventAreas[id].Contains(area.Id) || !hasCampaign).Distinct(StringComparer.Ordinal).ToList()
                    : [];
                List<string> keySources = door.KeyItem is not null && itemSourcesByItemId.TryGetValue(door.KeyItem, out List<string>? sources)
                    ? sources.Distinct(StringComparer.Ordinal).ToList()
                    : [];

                doors.Add(new GraphDoor(
                    door.Id,
                    door.X,
                    door.Y,
                    Facings.Name(door.Facing),
                    door.Locked,
                    door.KeyItem,
                    door.PickCheck,
                    door.ForceCheck,
                    door.UnlockEvent,
                    openedBy,
                    keySources,
                    doorReachable));

                if (door.KeyItem is not null)
                {
                    foreach (string srcEvent in keySources)
                    {
                        foreach (string srcArea in eventAreas[srcEvent].DefaultIfEmpty(area.Id))
                        {
                            navLinks.Add(new GraphNavLink(
                                "key_source",
                                srcArea,
                                area.Id,
                                null,
                                srcEvent,
                                door.Id,
                                door.KeyItem,
                                $"Key {ShortId(door.KeyItem)} → door {door.Id}",
                                []));
                        }
                    }

                    bool hasAnyReachableKey = keySources.Any(src => !hasCampaign || reachableEvents.Contains(src));
                    bool hasOtherUnlock = door.PickCheck is not null || door.ForceCheck is not null || openedBy.Any(op => !hasCampaign || reachableEvents.Contains(op));
                    if (hasCampaign && door.Locked && doorReachable && !hasAnyReachableKey && !hasOtherUnlock)
                    {
                        issues.Add(new GraphIssue(
                            "warning",
                            "locked_door_no_key_source",
                            $"Locked door '{door.Id}' in {area.Name} requires key '{door.KeyItem}', but no reachable give/treasure/shop event grants it (and no pick/force/open unlock exists).",
                            area.Module,
                            area.File,
                            "$.doors",
                            area.Id,
                            [door.X, door.Y],
                            DoorId: door.Id));
                    }
                }
            }

            bool compactLargeArea = (long)area.Map.Width * area.Map.Height > LargeGraphAreaCellLimit;
            List<GraphCell> cells = [];

            void AddGraphCell(int x, int y, CellInfo? info)
            {
                string reachability = !areaReachable
                    ? "unreachable"
                    : openCells.Contains(x, y)
                        ? "open"
                        : lockedCells.Contains(x, y)
                            ? "locked"
                            : secretCells.Contains(x, y)
                                ? "secret"
                                : "unreachable";

                cells.Add(new GraphCell(
                    x,
                    y,
                    info?.Zone,
                    info?.EventId,
                    info?.EventKind,
                    info?.EventSummary,
                    info?.Facing,
                    info?.Once ?? false,
                    info?.Backdrop,
                    info?.PropSprite,
                    info?.PropHidden,
                    reachability,
                    info?.Darkness ?? false,
                    info?.Antimagic ?? false,
                    info?.Spinner ?? false,
                    info?.When,
                    info?.PropWhen,
                    info?.PrefabId,
                    info?.PrefabState,
                    info?.PrefabVar));

                if (hasCampaign && areaReachable && info?.EventId is not null)
                {
                    if (reachability == "unreachable"
                        && !IsTilemapInteractableFromAdjacent(area, info, openCells)
                        && !IsTilemapInteractableFromAdjacent(area, info, lockedCells)
                        && !IsTilemapInteractableFromAdjacent(area, info, secretCells))
                    {
                        issues.Add(new GraphIssue(
                            "warning",
                            "unreachable_cell_event",
                            $"Cell [{x}, {y}] in {area.Name} triggers '{info.EventId}' but is walled off from every reachable entry in the area.",
                            area.Module,
                            area.File,
                            "$.cells",
                            area.Id,
                            [x, y],
                            info.EventId));
                    }
                    else if (reachability == "secret")
                    {
                        issues.Add(new GraphIssue(
                            "info",
                            "secret_only_event",
                            $"Cell [{x}, {y}] in {area.Name} ('{info.EventId}') is only reachable through a secret door.",
                            area.Module,
                            area.File,
                            "$.cells",
                            area.Id,
                            [x, y],
                            info.EventId));
                    }
                }
            }

            if (compactLargeArea)
            {
                foreach (CellInfo info in area.Cells.Values.OrderBy(c => c.Y).ThenBy(c => c.X))
                {
                    AddGraphCell(info.X, info.Y, info);
                }
            }
            else
            {
                for (int y = 0; y < area.Map.Height; y++)
                {
                    for (int x = 0; x < area.Map.Width; x++)
                    {
                        area.Cells.TryGetValue((x, y), out CellInfo? info);
                        AddGraphCell(x, y, info);
                    }
                }
            }

            if (hasCampaign && !areaReachable)
            {
                issues.Add(new GraphIssue(
                    "warning",
                    "unreachable_area",
                    $"Area '{area.Name}' ({area.Id}) cannot be reached from campaign start '{startAreaId}' via teleports.",
                    area.Module,
                    area.File,
                    "$",
                    area.Id));
            }
            else if (hasCampaign && areaReachable && areaAnalyses.Count > 1 && outgoingAreasByArea[area.Id].Count == 0 && !areaHasEnd[area.Id])
            {
                issues.Add(new GraphIssue(
                    "warning",
                    "dead_end_area",
                    $"Area '{area.Name}' ({area.Id}) has no outgoing teleport to another area and no reachable end event.",
                    area.Module,
                    area.File,
                    "$",
                    area.Id));
            }

            graphAreas.Add(new GraphArea(
                area.Id,
                area.LocalId,
                area.Name,
                area.Module,
                area.File,
                area.Map.Width,
                area.Map.Height,
                area.WallSet,
                area.IsStartArea,
                areaReachable,
                areaHasEnd[area.Id],
                outgoingAreasByArea[area.Id].Count,
                compactLargeArea ? [] : ExtractHorizontalEdges(area.Map),
                compactLargeArea ? [] : ExtractVerticalEdges(area.Map),
                entries,
                doors,
                cells,
                area.View,
                area.Tilemap,
                area.Map.Wrap));
        }

        // Build GraphEvent list and flag unreachable events.
        HashSet<string> sceneIds = new(StringComparer.Ordinal);
        List<GraphEvent> graphEvents = [];
        foreach (Definition evt in eventDefs.OrderBy(def => def.QualifiedId, StringComparer.Ordinal))
        {
            string kind = evt.Json.GetProperty("kind").GetString()!;
            (string? sceneId, string? sceneNode) = DetectSceneOrigin(evt);
            if (sceneId is not null)
            {
                sceneIds.Add($"{evt.Module}:{sceneId}");
            }

            bool isReachable = !hasCampaign || reachableEvents.Contains(evt.QualifiedId);
            if (hasCampaign && !isReachable && (root is null || evt.Module == root.Id))
            {
                issues.Add(new GraphIssue(
                    "warning",
                    "unreachable_event",
                    $"Event '{evt.QualifiedId}' ({kind}) is never reached from campaign intro, any reachable cell trigger, or any door event.",
                    evt.Module,
                    evt.File,
                    evt.DiagnosticLocation("$").JsonPath,
                    EventId: evt.QualifiedId));
            }

            teleports.TryGetValue(evt.QualifiedId, out (string TargetArea, string TargetEntry) tp);
            graphEvents.Add(new GraphEvent(
                evt.QualifiedId,
                evt.Id,
                evt.Module,
                evt.File,
                evt.DiagnosticLocation("$").JsonPath,
                kind,
                SummarizeEvent(rules, evt, kind),
                sceneId,
                sceneNode,
                TryRef(rules, evt, "$.picture")?.QualifiedId,
                TryRef(rules, evt, "$.sound")?.QualifiedId,
                TryRef(rules, evt, "$.music")?.QualifiedId,
                TryRef(rules, evt, "$.encounter")?.QualifiedId,
                tp.TargetArea,
                tp.TargetEntry,
                kind == "open" ? TryString(evt.Json, "door") : null,
                isReachable,
                triggersByEvent[evt.QualifiedId]));
        }

        // Build Asset usage index.
        Dictionary<string, HashSet<string>> assetUsage = rules.OfType(DefinitionTypes.Asset)
            .ToDictionary(def => def.QualifiedId, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);

        foreach (Definition def in rules.Definitions)
        {
            foreach (ReferenceSite site in def.References)
            {
                if (site.Kind is ReferenceKind { DefinitionType: "asset" })
                {
                    if (TryRef(rules, def, site.JsonPath) is Definition asset && assetUsage.TryGetValue(asset.QualifiedId, out HashSet<string>? users))
                    {
                        users.Add($"{def.Type.Name}:{def.QualifiedId}");
                    }
                }
            }
        }

        List<GraphAsset> graphAssets = rules.OfType(DefinitionTypes.Asset)
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(asset => BuildGraphAsset(rules, asset, assetUsage[asset.QualifiedId]))
            .ToList();

        string? campaignSkinId = campaignInfo?.Skin;
        List<GraphSkin> graphSkins = rules.OfType(DefinitionTypes.Skin)
            .OrderBy(def => def.QualifiedId != campaignSkinId)
            .ThenBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(skin => BuildGraphSkin(rules, skin, campaignSkinId))
            .ToList();

        Dictionary<string, HashSet<string>> tilesetUsage = rules.OfType(DefinitionTypes.Tileset)
            .ToDictionary(def => def.QualifiedId, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (Definition def in rules.Definitions)
        {
            foreach (ReferenceSite site in def.References)
            {
                if (site.Kind is ReferenceKind { DefinitionType: "tileset" }
                    && TryRef(rules, def, site.JsonPath) is Definition ts
                    && tilesetUsage.TryGetValue(ts.QualifiedId, out HashSet<string>? users))
                {
                    users.Add($"{def.Type.Name}:{def.QualifiedId}");
                }
            }
        }

        List<GraphTileset> graphTilesets = rules.OfType(DefinitionTypes.Tileset)
            .Where(def => rules.Tilesets.ContainsKey(def))
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(def => BuildGraphTileset(rules.Tilesets[def], tilesetUsage[def.QualifiedId]))
            .ToList();

        List<GraphEncounter> graphEncounters = rules.OfType(DefinitionTypes.Encounter)
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(enc => new GraphEncounter(
                enc.QualifiedId,
                enc.Id,
                enc.Name,
                enc.Module,
                enc.File,
                rules.EncounterTilemaps.TryGetValue(enc, out ResolvedTilemap? encTm) ? BuildGraphTilemap(encTm) : null))
            .ToList();

        List<GraphStyle> graphStyles = [];
        foreach (LoadedModule loaded in set.LoadOrder)
        {
            if (loaded.Manifest.Source is not DirectoryModuleSource)
            {
                continue;
            }

            StyleProfileResult styleResult = StyleProfileReader.Load(loaded.Manifest.Source.Location);
            if (styleResult.IsValid)
            {
                graphStyles.Add(new GraphStyle(loaded.Manifest.Id, StyleProfileReader.RelativePath, styleResult.Profile!));
            }
            else if (styleResult.Found)
            {
                foreach (ModuleDiagnostic diag in styleResult.Diagnostics)
                {
                    issues.Add(new GraphIssue("warning", diag.Rule, diag.Message, diag.Module, StyleProfileReader.RelativePath, diag.JsonPath));
                }
            }
        }

        Dictionary<string, HashSet<string>> soundBankUsage = rules.OfType(DefinitionTypes.SoundBank)
            .ToDictionary(def => def.QualifiedId, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (Definition def in rules.Definitions)
        {
            foreach (ReferenceSite site in def.References)
            {
                if (site.Kind is ReferenceKind { DefinitionType: "asset", Slot: "sound" }
                    && TryRef(rules, def, site.JsonPath) is Definition resolved
                    && resolved.Type == DefinitionTypes.SoundBank
                    && soundBankUsage.TryGetValue(resolved.QualifiedId, out HashSet<string>? users))
                {
                    users.Add($"{def.Type.Name}:{def.QualifiedId}");
                }
            }
        }

        List<GraphSoundBank> graphSoundBanks = rules.OfType(DefinitionTypes.SoundBank)
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(bank => BuildGraphSoundBank(rules, bank, soundBankUsage[bank.QualifiedId]))
            .ToList();

        Dictionary<string, HashSet<string>> attachmentUsage = rules.OfType(DefinitionTypes.Attachment)
            .ToDictionary(def => def.QualifiedId, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (Definition def in rules.Definitions)
        {
            foreach (ReferenceSite site in def.References)
            {
                if (site.Kind is ReferenceKind { DefinitionType: "attachment" }
                    && TryRef(rules, def, site.JsonPath) is Definition resolved
                    && attachmentUsage.TryGetValue(resolved.QualifiedId, out HashSet<string>? users))
                {
                    users.Add($"{def.Type.Name}:{def.QualifiedId}");
                }
            }
        }

        List<GraphAttachment> graphAttachments = rules.OfType(DefinitionTypes.Attachment)
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(att => BuildGraphAttachment(rules, att, attachmentUsage[att.QualifiedId]))
            .ToList();

        Dictionary<string, List<string>> prefabPlacements = [];
        foreach (Definition pref in rules.OfType(DefinitionTypes.Prefab))
        {
            prefabPlacements[pref.QualifiedId] = [];
        }

        foreach (GraphArea ga in graphAreas)
        {
            foreach (GraphCell gc in ga.Cells)
            {
                if (gc.PrefabId is not null && prefabPlacements.TryGetValue(gc.PrefabId, out List<string>? places))
                {
                    places.Add($"{ga.Id}[{gc.X},{gc.Y}]");
                }
            }
        }

        List<GraphPrefab> graphPrefabs = rules.OfType(DefinitionTypes.Prefab)
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(pref => BuildGraphPrefab(rules, pref, prefabPlacements[pref.QualifiedId]))
            .ToList();

        List<GraphVignette> graphVignettes = rules.OfType(DefinitionTypes.Vignette)
            .OrderBy(def => def.QualifiedId, StringComparer.Ordinal)
            .Select(v => BuildGraphVignette(rules, v))
            .ToList();

        GraphCounts counts = new(
            graphAreas.Count,
            graphEvents.Count,
            sceneIds.Count,
            totalDoors,
            totalSecrets,
            rules.OfType(DefinitionTypes.Encounter).Count(),
            rules.OfType(DefinitionTypes.Monster).Count(),
            rules.OfType(DefinitionTypes.Item).Count(),
            rules.OfType(DefinitionTypes.Npc).Count(),
            rules.OfType(DefinitionTypes.Variable).Count(),
            graphAssets.Count,
            graphSkins.Count,
            rules.OfType(DefinitionTypes.Figure).Count(),
            issues.Count);

        return new ModuleGraph(
            moduleInfo,
            deps,
            set.Extensions,
            campaignInfo,
            counts,
            graphAreas,
            navLinks,
            graphEvents,
            allEventEdges,
            graphAssets,
            graphSkins,
            issues,
            graphTilesets,
            graphEncounters,
            graphStyles,
            graphSoundBanks,
            graphAttachments,
            graphPrefabs,
            graphVignettes);
    }

    private static GraphVignette BuildGraphVignette(RuleSet rules, Definition v)
    {
        JsonElement j = v.Json;
        string name = TryString(j, "name") ?? v.Id;
        double duration = j.TryGetProperty("duration", out JsonElement dur) ? dur.GetDouble() : 6.0;
        bool loop = !j.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
        double fadeIn = j.TryGetProperty("fade_in", out JsonElement fi) ? fi.GetDouble() : 0.45;
        string? fallback = TryRef(rules, v, "$.fallback")?.QualifiedId;
        List<string> layers = [];
        if (j.TryGetProperty("layers", out JsonElement layersEl) && layersEl.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < layersEl.GetArrayLength(); i++)
            {
                if (TryRef(rules, v, $"$.layers[{i}].asset") is Definition la)
                {
                    layers.Add(la.QualifiedId);
                }
            }
        }

        List<string> fxList = [];
        if (j.TryGetProperty("fx", out JsonElement fxEl) && fxEl.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < fxEl.GetArrayLength(); i++)
            {
                if (TryRef(rules, v, $"$.fx[{i}]") is Definition f)
                {
                    fxList.Add(f.QualifiedId);
                }
            }
        }

        string? sound = TryRef(rules, v, "$.sound")?.QualifiedId;
        string? music = TryRef(rules, v, "$.music")?.QualifiedId;

        List<string> usedBy = [];
        foreach (Definition def in rules.Definitions)
        {
            if (def == v)
            {
                continue;
            }

            foreach (ReferenceSite site in def.References)
            {
                if (rules.TryReference(def, site.JsonPath) == v)
                {
                    string tag = $"{def.Type.Name}:{def.QualifiedId}";
                    if (!usedBy.Contains(tag, StringComparer.Ordinal))
                    {
                        usedBy.Add(tag);
                    }
                }
            }
        }

        return new GraphVignette(
            v.QualifiedId,
            v.Id,
            name,
            v.Module,
            v.File,
            duration,
            loop,
            fadeIn,
            fallback,
            layers,
            fxList,
            sound,
            music,
            usedBy);
    }

    private static GraphPrefab BuildGraphPrefab(RuleSet rules, Definition pref, List<string> placedIn)
    {
        JsonElement j = pref.Json;
        string anchor = TryString(j, "anchor") ?? "floor";
        string? defaultState = TryString(j, "default_state");
        string? sprite = TryRef(rules, pref, "$.sprite")?.QualifiedId;
        string? mesh = TryString(j, "mesh");
        List<string> baseFx = [];
        if (j.TryGetProperty("fx", out JsonElement fxEl))
        {
            for (int i = 0; i < fxEl.GetArrayLength(); i++)
            {
                if (TryRef(rules, pref, $"$.fx[{i}]") is Definition f)
                {
                    baseFx.Add(f.QualifiedId);
                }
            }
        }

        string? baseLight = j.TryGetProperty("light", out JsonElement lEl) ? TryString(lEl, "color") : null;
        string? baseSound = TryRef(rules, pref, "$.sound.sound")?.QualifiedId;
        string? defaultEvent = TryRef(rules, pref, "$.event")?.QualifiedId;
        bool interact = j.TryGetProperty("interact", out JsonElement iEl) && iEl.GetBoolean();
        string? label = TryString(j, "label");

        List<GraphPrefabState> states = [];
        if (j.TryGetProperty("states", out JsonElement statesEl))
        {
            int idx = 0;
            foreach (JsonElement st in statesEl.EnumerateArray())
            {
                string stPath = $"$.states[{idx++}]";
                List<string> stFx = [];
                if (st.TryGetProperty("fx", out JsonElement stFxEl))
                {
                    for (int k = 0; k < stFxEl.GetArrayLength(); k++)
                    {
                        if (TryRef(rules, pref, $"{stPath}.fx[{k}]") is Definition sf)
                        {
                            stFx.Add(sf.QualifiedId);
                        }
                    }
                }

                states.Add(new GraphPrefabState(
                    st.GetProperty("id").GetString()!,
                    TryString(st, "when"),
                    TryRef(rules, pref, $"{stPath}.sprite")?.QualifiedId,
                    TryString(st, "mesh"),
                    stFx,
                    st.TryGetProperty("light", out JsonElement slEl) ? TryString(slEl, "color") : null,
                    TryRef(rules, pref, $"{stPath}.sound.sound")?.QualifiedId,
                    TryString(st, "label"),
                    st.TryGetProperty("hidden", out JsonElement hEl) && hEl.GetBoolean()));
            }
        }

        return new GraphPrefab(
            pref.QualifiedId,
            pref.Id,
            TryString(j, "name") ?? pref.Id,
            pref.Module,
            pref.File,
            anchor,
            defaultState,
            sprite,
            mesh,
            baseFx,
            baseLight,
            baseSound,
            defaultEvent,
            interact,
            label,
            states,
            placedIn);
    }

    private static GraphAttachment BuildGraphAttachment(RuleSet rules, Definition att, HashSet<string> usedBy)
    {
        JsonElement j = att.Json;
        string mediaKind = j.TryGetProperty("sprite", out _) ? "sprite" : j.TryGetProperty("mesh", out _) ? "mesh" : "vdtm";
        string? spriteAsset = TryRef(rules, att, "$.sprite")?.QualifiedId;
        string? meshFile = TryString(j, "mesh");
        string? vdtmFile = TryString(j, "vdtm");
        double height = j.TryGetProperty("height", out JsonElement h) ? h.GetDouble() : 0.45;
        double scale = j.TryGetProperty("scale", out JsonElement s) ? s.GetDouble() : 1.0;
        double[] pivot = j.TryGetProperty("pivot", out JsonElement p) ? [p[0].GetDouble(), p[1].GetDouble()] : [0.5, 0.25];
        double[] offset = j.TryGetProperty("offset", out JsonElement o) ? [o[0].GetDouble(), o[1].GetDouble(), o[2].GetDouble()] : [0, 0, 0];
        double[] rotation = j.TryGetProperty("rotation", out JsonElement r) ? [r[0].GetDouble(), r[1].GetDouble(), r[2].GetDouble()] : [0, 0, 0];
        string handPose = TryString(j, "hand_pose") ?? "auto";
        string? fx = TryRef(rules, att, "$.fx")?.QualifiedId;
        double[] fxOffset = j.TryGetProperty("fx_offset", out JsonElement fo) ? [fo[0].GetDouble(), fo[1].GetDouble(), fo[2].GetDouble()] : [0, 0.18, 0];

        return new GraphAttachment(
            att.QualifiedId,
            att.Id,
            TryString(j, "name") ?? att.Id,
            att.Module,
            att.File,
            j.GetProperty("socket").GetString()!,
            mediaKind,
            spriteAsset,
            meshFile,
            vdtmFile,
            height,
            scale,
            pivot,
            offset,
            rotation,
            handPose,
            fx,
            fxOffset,
            usedBy.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    private static GraphSoundBank BuildGraphSoundBank(RuleSet rules, Definition bank, HashSet<string> usedBy)
    {
        JsonElement json = bank.Json;
        List<string> clips = [];
        if (json.TryGetProperty("clips", out JsonElement clipsEl))
        {
            for (int i = 0; i < clipsEl.GetArrayLength(); i++)
            {
                if (TryRef(rules, bank, $"$.clips[{i}]") is Definition clip)
                {
                    clips.Add(clip.QualifiedId);
                }
            }
        }

        double volMin = json.TryGetProperty("volume", out JsonElement volEl) ? volEl[0].GetDouble() : 1.0;
        double volMax = json.TryGetProperty("volume", out volEl) ? volEl[1].GetDouble() : 1.0;
        double pitchMin = json.TryGetProperty("pitch", out JsonElement pitchEl) ? pitchEl[0].GetDouble() : 1.0;
        double pitchMax = json.TryGetProperty("pitch", out pitchEl) ? pitchEl[1].GetDouble() : 1.0;
        string? bus = TryString(json, "bus");
        int cooldownMs = json.TryGetProperty("cooldown_ms", out JsonElement cdEl) ? cdEl.GetInt32() : 0;

        return new GraphSoundBank(
            bank.QualifiedId,
            bank.Id,
            TryString(json, "name") ?? bank.Id,
            bank.Module,
            bank.File,
            clips,
            volMin,
            volMax,
            pitchMin,
            pitchMax,
            bus,
            cooldownMs,
            usedBy.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    private static GraphAsset BuildGraphAsset(RuleSet rules, Definition asset, HashSet<string> usedBy)
    {
        string media = asset.Json.GetProperty("media").GetString()!;
        string sampling = TryString(asset.Json, "sampling") ?? "nearest";
        List<string> tags = asset.Json.TryGetProperty("tags", out JsonElement tagsEl)
            ? tagsEl.EnumerateArray().Select(t => t.GetString()!).ToList()
            : [];

        Dictionary<string, int[]>? regions = null;
        if (asset.Json.TryGetProperty("regions", out JsonElement regionsEl) && regionsEl.ValueKind == JsonValueKind.Object)
        {
            regions = new Dictionary<string, int[]>(StringComparer.Ordinal);
            foreach (JsonProperty prop in regionsEl.EnumerateObject())
            {
                regions[prop.Name] = prop.Value.EnumerateArray().Select(v => v.GetInt32()).ToArray();
            }
        }

        int[]? frameSize = asset.Json.TryGetProperty("frame_size", out JsonElement fs)
            ? [fs[0].GetInt32(), fs[1].GetInt32()]
            : null;
        int? frameCount = asset.Json.TryGetProperty("frame_count", out JsonElement fc) ? fc.GetInt32() : null;

        Dictionary<string, GraphAssetAnimation>? animations = null;
        if (asset.Json.TryGetProperty("animations", out JsonElement animsEl) && animsEl.ValueKind == JsonValueKind.Object)
        {
            animations = new Dictionary<string, GraphAssetAnimation>(StringComparer.Ordinal);
            foreach (JsonProperty prop in animsEl.EnumerateObject())
            {
                int[] frames = prop.Value.GetProperty("frames").EnumerateArray().Select(v => v.GetInt32()).ToArray();
                double fps = prop.Value.GetProperty("fps").GetDouble();
                bool loop = !prop.Value.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
                animations[prop.Name] = new GraphAssetAnimation(frames, fps, loop);
            }
        }

        string? faces = TryString(asset.Json, "faces");
        int[]? anchor = asset.Json.TryGetProperty("anchor", out JsonElement anc)
            ? [anc[0].GetInt32(), anc[1].GetInt32()]
            : null;
        double? heightCells = asset.Json.TryGetProperty("height", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number
            ? hEl.GetDouble()
            : null;

        int? width = null;
        int? height = null;
        if (rules.ImageSizes.TryGetValue(asset, out (int W, int H) dims))
        {
            width = dims.W;
            height = dims.H;
        }

        string category = ClassifyAsset(media, tags, regions, faces, heightCells, usedBy);
        return new GraphAsset(
            asset.QualifiedId,
            asset.Id,
            asset.Module,
            asset.Json.GetProperty("file").GetString()!,
            asset.File,
            media,
            category,
            sampling,
            width,
            height,
            tags,
            regions,
            frameSize,
            frameCount,
            animations,
            faces,
            anchor,
            heightCells,
            usedBy.OrderBy(u => u, StringComparer.Ordinal).ToList());
    }

    private static string ClassifyAsset(
        string media,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int[]>? regions,
        string? faces,
        double? heightCells,
        HashSet<string> usedBy)
    {
        if (media == "audio")
        {
            return "audio";
        }

        if (media == "video")
        {
            return "video";
        }

        if (media == "font")
        {
            return "font";
        }

        if (regions is not null && regions.ContainsKey("wall") && regions.ContainsKey("door"))
        {
            return "wall_set";
        }

        if (tags.Contains("portrait", StringComparer.OrdinalIgnoreCase))
        {
            return "portrait";
        }

        if (media == "sheet" && usedBy.Any(u => u.StartsWith("tileset:", StringComparison.Ordinal)))
        {
            return "tileset";
        }

        if (media == "sheet" && (faces is not null || heightCells is not null || usedBy.Any(u => u.StartsWith("figure:", StringComparison.Ordinal))))
        {
            return "sprite";
        }

        if (media == "sheet")
        {
            return "sprite";
        }

        return "picture";
    }

    private static GraphSkin BuildGraphSkin(RuleSet rules, Definition skin, string? campaignSkinId)
    {
        Dictionary<string, string> colors = new(StringComparer.Ordinal);
        if (skin.Json.TryGetProperty("colors", out JsonElement colorsEl) && colorsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in colorsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    colors[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        string? panelAsset = TryRef(rules, skin, "$.panel")?.QualifiedId;
        string? frameAsset = TryRef(rules, skin, "$.frame.picture")?.QualifiedId;
        int? frameSlice = skin.Json.TryGetProperty("frame", out JsonElement frameEl) && frameEl.TryGetProperty("slice", out JsonElement fSlice)
            ? fSlice.GetInt32()
            : null;
        string? buttonAsset = TryRef(rules, skin, "$.button.picture")?.QualifiedId;
        int? buttonSlice = skin.Json.TryGetProperty("button", out JsonElement btnEl) && btnEl.TryGetProperty("slice", out JsonElement bSlice)
            ? bSlice.GetInt32()
            : null;
        string? titleAsset = TryRef(rules, skin, "$.title")?.QualifiedId;
        string? bodyFont = TryRef(rules, skin, "$.body_font")?.QualifiedId;
        string? headingFont = TryRef(rules, skin, "$.heading_font")?.QualifiedId;
        string? monoFont = TryRef(rules, skin, "$.mono_font")?.QualifiedId;
        string? reticleAsset = TryRef(rules, skin, "$.reticle")?.QualifiedId;
        string? cursorAsset = TryRef(rules, skin, "$.cursor")?.QualifiedId;
        string? markerAsset = TryRef(rules, skin, "$.marker")?.QualifiedId;

        Dictionary<string, double>? layout = null;
        if (skin.Json.TryGetProperty("layout", out JsonElement layoutEl) && layoutEl.ValueKind == JsonValueKind.Object)
        {
            layout = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (JsonProperty prop in layoutEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    layout[prop.Name] = prop.Value.GetDouble();
                }
            }
        }

        return new GraphSkin(
            skin.QualifiedId,
            skin.Id,
            skin.Name,
            skin.Module,
            skin.File,
            skin.QualifiedId == campaignSkinId,
            colors,
            panelAsset,
            frameAsset,
            frameSlice,
            buttonAsset,
            buttonSlice,
            titleAsset,
            layout,
            bodyFont,
            headingFont,
            monoFont,
            reticleAsset,
            cursorAsset,
            markerAsset);
    }

    private static AreaAnalysis ParseArea(
        RuleSet rules,
        Definition areaDef,
        string? startAreaId,
        string? startEntryName,
        Dictionary<string, Definition> eventsById,
        Dictionary<string, List<GraphEventTrigger>> triggersByEvent)
    {
        AreaMap map = AutoTiler.MapOf(rules, areaDef);
        string view = AutoTiler.ViewOf(areaDef);
        GraphTilemap? tilemap = rules.AreaTilemaps.TryGetValue(areaDef, out ResolvedTilemap? resolvedTm)
            ? BuildGraphTilemap(resolvedTm)
            : null;
        if (!areaDef.Json.TryGetProperty("map", out _) && resolvedTm is not null)
        {
            HashSet<(int X, int Y)> triggerOpened = CollectTriggerOpenableTilemapCells(rules, areaDef, resolvedTm, eventsById);
            if (triggerOpened.Count > 0)
            {
                bool wrap = areaDef.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
                (bool openN, bool openE, bool openS, bool openW) = AutoTiler.ExitBordersOf(areaDef);
                map = AreaMap.FromPassabilityLive(
                    resolvedTm.Width,
                    resolvedTm.Height,
                    (x, y) => triggerOpened.Contains((x, y)) || resolvedTm.IsPassable(x, y),
                    resolvedTm.HasDoorTile,
                    wrap,
                    openN,
                    openE,
                    openS,
                    openW,
                    resolvedTm.HasDirectionalPassability ? resolvedTm.DirectionalEdge : null);
            }
        }
        string? wallSet = TryRef(rules, areaDef, "$.wall_set")?.QualifiedId;

        List<EntryInfo> entries = [];
        foreach (JsonProperty prop in areaDef.Json.GetProperty("entries").EnumerateObject())
        {
            JsonElement at = prop.Value.GetProperty("at");
            Facings.TryParse(prop.Value.GetProperty("facing").GetString()!, out Facing facing);
            bool isStart = areaDef.QualifiedId == startAreaId && prop.Name == startEntryName;
            entries.Add(new EntryInfo(prop.Name, at[0].GetInt32(), at[1].GetInt32(), facing, isStart));
        }

        List<DoorInfo> doors = [];
        HashSet<string> lockedEdgeKeys = new(StringComparer.Ordinal);
        if (areaDef.Json.TryGetProperty("doors", out JsonElement doorsEl))
        {
            int idx = 0;
            foreach (JsonElement doorEl in doorsEl.EnumerateArray())
            {
                string id = doorEl.GetProperty("id").GetString()!;
                JsonElement at = doorEl.GetProperty("at");
                int x = at[0].GetInt32();
                int y = at[1].GetInt32();
                Facings.TryParse(doorEl.GetProperty("facing").GetString()!, out Facing facing);
                bool locked = !doorEl.TryGetProperty("locked", out JsonElement lockedEl) || lockedEl.GetBoolean();
                string? keyItem = TryRef(rules, areaDef, $"$.doors[{idx}].key")?.QualifiedId;
                string? pickCheck = TryRef(rules, areaDef, $"$.doors[{idx}].pick")?.QualifiedId;
                string? forceCheck = TryRef(rules, areaDef, $"$.doors[{idx}].force")?.QualifiedId;
                string? unlockEvent = TryRef(rules, areaDef, $"$.doors[{idx}].event")?.QualifiedId;

                if (locked)
                {
                    lockedEdgeKeys.Add(new AreaEdge(x, y, facing).Key);
                }

                if (unlockEvent is not null && triggersByEvent.TryGetValue(unlockEvent, out List<GraphEventTrigger>? doorTriggers))
                {
                    doorTriggers.Add(new GraphEventTrigger("door", areaDef.QualifiedId, x, y, id, Facings.Name(facing), false));
                }

                doors.Add(new DoorInfo(id, x, y, facing, locked, keyItem, pickCheck, forceCheck, unlockEvent));
                idx++;
            }
        }

        Dictionary<(int X, int Y), CellInfo> cells = [];
        if (areaDef.Json.TryGetProperty("cells", out JsonElement cellsEl))
        {
            int idx = 0;
            foreach (JsonElement cellEl in cellsEl.EnumerateArray())
            {
                JsonElement at = cellEl.GetProperty("at");
                int x = at[0].GetInt32();
                int y = at[1].GetInt32();
                Definition? evtDef = TryRef(rules, areaDef, $"$.cells[{idx}].event");
                string? evtKind = evtDef is not null ? evtDef.Json.GetProperty("kind").GetString() : null;
                string? evtSummary = evtDef is not null && evtKind is not null ? SummarizeEvent(rules, evtDef, evtKind) : null;
                string? facing = TryString(cellEl, "facing");
                string? when = TryString(cellEl, "when");
                bool interact = cellEl.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean();
                bool once = cellEl.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
                string? backdrop = TryRef(rules, areaDef, $"$.cells[{idx}].backdrop")?.QualifiedId;
                string? propSprite = TryRef(rules, areaDef, $"$.cells[{idx}].prop.sprite")?.QualifiedId;
                string? propHidden = cellEl.TryGetProperty("prop", out JsonElement propEl) ? TryString(propEl, "hidden") : null;
                string? propWhen = cellEl.TryGetProperty("prop", out JsonElement propEl2) ? TryString(propEl2, "when") : null;
                string? prefabId = TryRef(rules, areaDef, $"$.cells[{idx}].prefab.prefab")?.QualifiedId;
                string? prefabState = cellEl.TryGetProperty("prefab", out JsonElement prefEl) ? TryString(prefEl, "state") : null;
                string? prefabVar = cellEl.TryGetProperty("prefab", out JsonElement prefEl2) ? TryString(prefEl2, "var") : null;
                bool darkness = cellEl.TryGetProperty("darkness", out JsonElement darkEl) && darkEl.GetBoolean();
                bool antimagic = cellEl.TryGetProperty("antimagic", out JsonElement antiEl) && antiEl.GetBoolean();
                bool spinner = cellEl.TryGetProperty("spinner", out JsonElement spinEl) && spinEl.GetBoolean();

                if (evtDef is not null && triggersByEvent.TryGetValue(evtDef.QualifiedId, out List<GraphEventTrigger>? cellTriggers))
                {
                    cellTriggers.Add(new GraphEventTrigger("cell", areaDef.QualifiedId, x, y, null, facing, once));
                }

                cells[(x, y)] = new CellInfo(x, y, TryString(cellEl, "zone"), evtDef?.QualifiedId, evtKind, evtSummary, facing, once, backdrop, propSprite, propHidden, darkness, antimagic, spinner, when, propWhen, prefabId, prefabState, prefabVar, interact);
                idx++;
            }
        }

        List<string> actorEventIds = [];
        if (areaDef.Json.TryGetProperty("actors", out JsonElement actorsEl))
        {
            int idx = 0;
            foreach (JsonElement actorEl in actorsEl.EnumerateArray())
            {
                string actorId = actorEl.GetProperty("id").GetString()!;
                JsonElement baseAt = actorEl.GetProperty("at");
                int baseAx = baseAt[0].GetInt32();
                int baseAy = baseAt[1].GetInt32();
                string? field = actorEl.TryGetProperty("event", out _) ? "event"
                    : actorEl.TryGetProperty("scene", out _) ? "scene"
                    : null;
                if (field is not null && TryRef(rules, areaDef, $"$.actors[{idx}].{field}") is Definition actorEvt)
                {
                    actorEventIds.Add(actorEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(actorEvt.QualifiedId, out List<GraphEventTrigger>? actorTriggers))
                    {
                        actorTriggers.Add(new GraphEventTrigger("actor", areaDef.QualifiedId, baseAx, baseAy, actorId, TryString(actorEl, "when"), false));
                    }
                }

                if (actorEl.TryGetProperty("on_witness", out _) && TryRef(rules, areaDef, $"$.actors[{idx}].on_witness") is Definition witnessEvt)
                {
                    actorEventIds.Add(witnessEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(witnessEvt.QualifiedId, out List<GraphEventTrigger>? witnessTriggers))
                    {
                        witnessTriggers.Add(new GraphEventTrigger("actor_witness", areaDef.QualifiedId, baseAx, baseAy, actorId, TryString(actorEl, "when"), false));
                    }
                }

                if (actorEl.TryGetProperty("on_defeat", out _) && TryRef(rules, areaDef, $"$.actors[{idx}].on_defeat") is Definition defeatEvt)
                {
                    actorEventIds.Add(defeatEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(defeatEvt.QualifiedId, out List<GraphEventTrigger>? defeatTriggers))
                    {
                        defeatTriggers.Add(new GraphEventTrigger("actor_defeat", areaDef.QualifiedId, baseAx, baseAy, actorId, TryString(actorEl, "when"), false));
                    }
                }

                if (actorEl.TryGetProperty("schedule", out JsonElement scheduleEl))
                {
                    int slotIdx = 0;
                    foreach (JsonElement slotEl in scheduleEl.EnumerateArray())
                    {
                        string? slotField = slotEl.TryGetProperty("event", out _) ? "event"
                            : slotEl.TryGetProperty("scene", out _) ? "scene"
                            : null;
                        if (slotField is not null && TryRef(rules, areaDef, $"$.actors[{idx}].schedule[{slotIdx}].{slotField}") is Definition slotEvt)
                        {
                            actorEventIds.Add(slotEvt.QualifiedId);
                            if (triggersByEvent.TryGetValue(slotEvt.QualifiedId, out List<GraphEventTrigger>? slotTriggers))
                            {
                                int sx = slotEl.TryGetProperty("at", out JsonElement slotAt) ? slotAt[0].GetInt32() : baseAx;
                                int sy = slotEl.TryGetProperty("at", out JsonElement slotAtY) ? slotAtY[1].GetInt32() : baseAy;
                                slotTriggers.Add(new GraphEventTrigger("actor_schedule", areaDef.QualifiedId, sx, sy, actorId, TryString(slotEl, "when"), false));
                            }
                        }

                        slotIdx++;
                    }
                }

                idx++;
            }
        }

        if (RustyTales.Core.Domains.Tactics.TacticsArea.Find(rules, areaDef.QualifiedId) is RustyTales.Core.Domains.Tactics.TacticsArea tacticsArea)
        {
            foreach (RustyTales.Core.Domains.Tactics.BodyPlacement placement in tacticsArea.Placements)
            {
                if (placement.OnDefeat is Definition defeatEvt)
                {
                    actorEventIds.Add(defeatEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(defeatEvt.QualifiedId, out List<GraphEventTrigger>? defeatTriggers))
                    {
                        defeatTriggers.Add(new GraphEventTrigger("tactics_defeat", areaDef.QualifiedId, placement.At?.X, placement.At?.Y, placement.Id, null, false));
                    }
                }
            }
        }

        if (areaDef.Json.TryGetProperty("step_events", out JsonElement areaStepEvents))
        {
            int idx = 0;
            foreach (JsonElement stepEntry in areaStepEvents.EnumerateArray())
            {
                if (TryRef(rules, areaDef, $"$.step_events[{idx}].event") is Definition stepEvt)
                {
                    actorEventIds.Add(stepEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(stepEvt.QualifiedId, out List<GraphEventTrigger>? stepTriggers))
                    {
                        stepTriggers.Add(new GraphEventTrigger("step_event", areaDef.QualifiedId, null, null, null, null, false));
                    }
                }

                idx++;
            }
        }

        if (areaDef.Json.TryGetProperty("triggers", out JsonElement areaTriggers))
        {
            int idx = 0;
            foreach (JsonElement triggerEl in areaTriggers.EnumerateArray())
            {
                if (TryRef(rules, areaDef, $"$.triggers[{idx}].event") is Definition trigEvt)
                {
                    actorEventIds.Add(trigEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(trigEvt.QualifiedId, out List<GraphEventTrigger>? floorTriggers))
                    {
                        JsonElement at = triggerEl.GetProperty("at");
                        bool once = !triggerEl.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
                        floorTriggers.Add(new GraphEventTrigger("trigger", areaDef.QualifiedId, at[0].GetInt32(), at[1].GetInt32(), TryString(triggerEl, "id"), null, once));
                    }
                }

                idx++;
            }
        }

        if (areaDef.Json.TryGetProperty("objects", out JsonElement areaObjects))
        {
            int objIdx = 0;
            foreach (JsonElement objEl in areaObjects.EnumerateArray())
            {
                JsonElement at = objEl.GetProperty("at");
                int ox = at[0].GetInt32();
                int oy = at[1].GetInt32();
                string? objId = TryString(objEl, "id");
                if (TryRef(rules, areaDef, $"$.objects[{objIdx}].on_theft") is Definition theftEvt)
                {
                    actorEventIds.Add(theftEvt.QualifiedId);
                    if (triggersByEvent.TryGetValue(theftEvt.QualifiedId, out List<GraphEventTrigger>? theftTriggers))
                    {
                        theftTriggers.Add(new GraphEventTrigger("object", areaDef.QualifiedId, ox, oy, objId, TryString(objEl, "when"), false));
                    }
                }

                if (objEl.TryGetProperty("verbs", out JsonElement verbsEl))
                {
                    int vIdx = 0;
                    foreach (JsonElement verbEl in verbsEl.EnumerateArray())
                    {
                        bool once = verbEl.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
                        string? when = TryString(verbEl, "when") ?? TryString(objEl, "when");
                        string verbBase = $"$.objects[{objIdx}].verbs[{vIdx}]";
                        foreach (string evtPath in new[] { $"{verbBase}.event", $"{verbBase}.on_success.event", $"{verbBase}.on_failure.event" })
                        {
                            if (TryRef(rules, areaDef, evtPath) is Definition objEvt)
                            {
                                actorEventIds.Add(objEvt.QualifiedId);
                                if (triggersByEvent.TryGetValue(objEvt.QualifiedId, out List<GraphEventTrigger>? objTriggers))
                                {
                                    objTriggers.Add(new GraphEventTrigger("object", areaDef.QualifiedId, ox, oy, objId, when, once));
                                }
                            }
                        }

                        vIdx++;
                    }
                }

                objIdx++;
            }
        }

        if (areaDef.Json.TryGetProperty("wandering", out JsonElement wanderingEl))
        {
            if (TryRef(rules, areaDef, "$.wandering.event") is Definition wanderEvt)
            {
                actorEventIds.Add(wanderEvt.QualifiedId);
                if (triggersByEvent.TryGetValue(wanderEvt.QualifiedId, out List<GraphEventTrigger>? wanderTriggers))
                {
                    wanderTriggers.Add(new GraphEventTrigger("wandering", areaDef.QualifiedId, null, null, null, TryString(wanderingEl, "when"), false));
                }
            }

            if (wanderingEl.TryGetProperty("zones", out JsonElement zonesEl))
            {
                foreach (JsonProperty zoneProp in zonesEl.EnumerateObject())
                {
                    if (TryRef(rules, areaDef, $"$.wandering.zones.{zoneProp.Name}.event") is Definition zoneWanderEvt)
                    {
                        actorEventIds.Add(zoneWanderEvt.QualifiedId);
                        if (triggersByEvent.TryGetValue(zoneWanderEvt.QualifiedId, out List<GraphEventTrigger>? zoneTriggers))
                        {
                            zoneTriggers.Add(new GraphEventTrigger("wandering", areaDef.QualifiedId, null, null, zoneProp.Name, TryString(zoneProp.Value, "when"), false));
                        }
                    }
                }
            }
        }

        List<AreaExitInfo> exits = [];
        if (areaDef.Json.TryGetProperty("exits", out JsonElement exitsEl))
        {
            foreach (JsonProperty sideProp in exitsEl.EnumerateObject())
            {
                if (Facings.TryParse(sideProp.Name, out Facing exitSide)
                    && TryRef(rules, areaDef, $"$.exits.{sideProp.Name}.area") is Definition targetArea)
                {
                    exits.Add(new AreaExitInfo(exitSide, targetArea.QualifiedId, TryString(sideProp.Value, "entry")));
                }
            }
        }

        return new AreaAnalysis(areaDef.QualifiedId, areaDef.Id, areaDef.Name, areaDef.Module, areaDef.File, wallSet, areaDef.QualifiedId == startAreaId, map, view, tilemap, resolvedTm, entries, doors, lockedEdgeKeys, cells, actorEventIds, exits, areaDef.Json.TryGetProperty("map", out _));
    }

    private static GraphTileset BuildGraphTileset(TilesetDefinition ts, HashSet<string> usedBy)
    {
        List<GraphTileGlyph> tiles = ts.Tiles.Values
            .OrderBy(t => t.Glyph)
            .Select(t => new GraphTileGlyph(
                t.Glyph.ToString(),
                t.Name,
                t.Tile,
                t.Variants,
                t.Autotile?.Mode,
                t.Autotile?.BaseFrame,
                t.Autotile is { Frames.Count: > 0 } ? t.Autotile.Frames : null,
                t.Autotile is not null ? t.Autotile.ConnectsTo.Order().Select(c => c.ToString()).ToList() : [],
                t.Autotile?.OutOfBoundsSame == false ? "empty" : "same",
                t.Passable,
                t.Door,
                t.Color,
                t.MoveCost,
                t.BlocksSight,
                t.PassableWhenPath is not null
                    ? TryString(ts.Definition.Json.GetProperty("tiles").GetProperty(t.Glyph.ToString()), "passable_when")
                    : null,
                t.OnStepPath is not null))
            .ToList();

        return new GraphTileset(
            ts.Definition.QualifiedId,
            ts.Definition.Id,
            ts.Definition.Name,
            ts.Definition.Module,
            ts.Definition.File,
            ts.Sheet.QualifiedId,
            ts.ImageWidth,
            ts.ImageHeight,
            ts.FrameWidth,
            ts.FrameHeight,
            ts.Columns,
            ts.Rows,
            ts.FrameCount,
            tiles,
            usedBy.OrderBy(u => u, StringComparer.Ordinal).ToList());
    }

    private static GraphTilemap BuildGraphTilemap(ResolvedTilemap tm)
    {
        if ((long)tm.Width * tm.Height > LargeGraphAreaCellLimit)
        {
            return new GraphTilemap(
                tm.Tileset.Definition.QualifiedId,
                tm.Tileset.Sheet.QualifiedId,
                tm.Width,
                tm.Height,
                tm.Zoom,
                []);
        }

        List<GraphTileLayer> layers = [];
        foreach (ResolvedTileLayer layer in tm.Layers)
        {
            List<int[]> frames = new(tm.Height);
            List<int[]> bitmasks = new(tm.Height);
            for (int y = 0; y < tm.Height; y++)
            {
                int[] fRow = new int[tm.Width];
                int[] bRow = new int[tm.Width];
                for (int x = 0; x < tm.Width; x++)
                {
                    ResolvedTile cell = layer.At(x, y);
                    fRow[x] = cell.Frame;
                    bRow[x] = cell.Bitmask;
                }

                frames.Add(fRow);
                bitmasks.Add(bRow);
            }

            layers.Add(new GraphTileLayer(layer.RawRows, frames, bitmasks));
        }

        return new GraphTilemap(
            tm.Tileset.Definition.QualifiedId,
            tm.Tileset.Sheet.QualifiedId,
            tm.Width,
            tm.Height,
            tm.Zoom,
            layers);
    }

    private sealed class AreaWalkMask(int width, int height, bool[] visited)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public bool[] Visited { get; } = visited;

        public static AreaWalkMask Empty(int width, int height) => new(width, height, []);

        public bool Contains(int x, int y) =>
            Visited.Length > 0 && x >= 0 && y >= 0 && x < Width && y < Height && Visited[(y * Width) + x];
    }

    private static AreaWalkMask WalkArea(AreaAnalysis area, IReadOnlyList<(int X, int Y)> seeds, bool allowLockedDoors, bool allowSecretDoors)
    {
        int width = area.Map.Width;
        int height = area.Map.Height;
        bool[] visited = new bool[width * height];
        Queue<(int X, int Y)> queue = new();
        foreach ((int x, int y) in seeds)
        {
            if (area.Map.Contains(x, y))
            {
                int idx = (y * width) + x;
                if (!visited[idx])
                {
                    visited[idx] = true;
                    queue.Enqueue((x, y));
                }
            }
        }

        bool checkLocks = !allowLockedDoors && area.LockedEdgeKeys.Count > 0;
        while (queue.Count > 0)
        {
            (int x, int y) = queue.Dequeue();
            for (int dirIndex = 0; dirIndex < 4; dirIndex++)
            {
                Facing facing = (Facing)dirIndex;
                Edge rawEdge = area.Map.EdgeOf(x, y, facing);
                Edge edge = AreaMap.EffectiveEdge(rawEdge, facing);
                bool passable = edge switch
                {
                    Edge.Open => true,
                    Edge.Illusory => true,
                    Edge.Door => AreaMap.IsOneWay(rawEdge) || !checkLocks || !area.LockedEdgeKeys.Contains(new AreaEdge(x, y, facing).Key),
                    Edge.Secret => allowSecretDoors,
                    _ => false,
                };
                if (!passable)
                {
                    continue;
                }

                (int nx, int ny) = area.Map.StepFrom(x, y, facing);
                if (area.Map.Contains(nx, ny))
                {
                    int nidx = (ny * width) + nx;
                    if (!visited[nidx])
                    {
                        visited[nidx] = true;
                        queue.Enqueue((nx, ny));
                    }
                }
            }
        }

        return new AreaWalkMask(width, height, visited);
    }

    private static Dictionary<string, List<(string AreaId, int X, int Y)>> FindEventSourceCells(
        Dictionary<string, AreaAnalysis> areas,
        Dictionary<string, List<GraphEventEdge>> outEdges,
        List<Definition> events)
    {
        Dictionary<string, List<(string AreaId, int X, int Y)>> result = [];
        foreach (AreaAnalysis area in areas.Values)
        {
            foreach (CellInfo cell in area.Cells.Values)
            {
                if (cell.EventId is null)
                {
                    continue;
                }

                HashSet<string> seen = [cell.EventId];
                Queue<string> queue = new();
                queue.Enqueue(cell.EventId);
                while (queue.Count > 0)
                {
                    string current = queue.Dequeue();
                    if (!result.TryGetValue(current, out List<(string AreaId, int X, int Y)>? list))
                    {
                        list = [];
                        result[current] = list;
                    }

                    list.Add((area.Id, cell.X, cell.Y));
                    if (outEdges.TryGetValue(current, out List<GraphEventEdge>? edges))
                    {
                        foreach (GraphEventEdge edge in edges)
                        {
                            if (seen.Add(edge.To))
                            {
                                queue.Enqueue(edge.To);
                            }
                        }
                    }
                }
            }
        }

        return result;
    }

    private static (string? SceneId, string? SceneNode) DetectSceneOrigin(Definition evt)
    {
        if (evt.FieldOrigins is null || !evt.FieldOrigins.TryGetValue("$", out FieldOrigin? rootOrigin))
        {
            return (null, null);
        }

        string? exact = rootOrigin.ExactPath;
        int nodesMarker = exact is null ? -1 : exact.IndexOf(".nodes.", StringComparison.Ordinal);
        if (exact is null || nodesMarker < 0)
        {
            return (null, null);
        }

        string remainder = exact[(nodesMarker + ".nodes.".Length)..];
        int dot = remainder.IndexOf('.');
        string nodeName = dot < 0 ? remainder : remainder[..dot];
        int sep = evt.Id.IndexOf("__", StringComparison.Ordinal);
        string sceneId = sep < 0 ? evt.Id : evt.Id[..sep];
        return (sceneId, nodeName);
    }

    private static HashSet<(int X, int Y)> CollectTriggerOpenableTilemapCells(
        RuleSet rules,
        Definition areaDef,
        ResolvedTilemap tilemap,
        Dictionary<string, Definition> eventsById)
    {
        HashSet<(int X, int Y)> opened = [];

        void CollectFromTileList(JsonElement tilesEl, Definition owner, string listPath, bool defaultMatchesArea)
        {
            int idx = 0;
            foreach (JsonElement entry in tilesEl.EnumerateArray())
            {
                string path = $"{listPath}[{idx}]";
                idx++;
                bool matchesArea = entry.TryGetProperty("area", out _)
                    ? TryRef(rules, owner, $"{path}.area") == areaDef
                    : defaultMatchesArea;
                if (!matchesArea)
                {
                    continue;
                }

                if (entry.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() >= 2
                    && entry.TryGetProperty("tile", out JsonElement tileEl) && tileEl.ValueKind == JsonValueKind.String
                    && tilemap.TryFindGlyph(tileEl.GetString()!, out TileGlyph? glyph) && glyph is { Passable: true })
                {
                    opened.Add((atEl[0].GetInt32(), atEl[1].GetInt32()));
                }
            }
        }

        void CollectFromContainer(JsonElement container, string containerPath)
        {
            if (container.TryGetProperty("open_cells", out JsonElement openCells))
            {
                foreach (JsonElement cell in openCells.EnumerateArray())
                {
                    opened.Add((cell[0].GetInt32(), cell[1].GetInt32()));
                }
            }

            if (container.TryGetProperty("toggle_cells", out JsonElement toggleCells))
            {
                foreach (JsonElement cell in toggleCells.EnumerateArray())
                {
                    opened.Add((cell[0].GetInt32(), cell[1].GetInt32()));
                }
            }

            if (container.TryGetProperty("set_tiles", out JsonElement setTiles))
            {
                CollectFromTileList(setTiles, areaDef, $"{containerPath}.set_tiles", defaultMatchesArea: true);
            }
        }

        if (areaDef.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            int ti = 0;
            foreach (JsonElement trig in triggers.EnumerateArray())
            {
                CollectFromContainer(trig, $"$.triggers[{ti}]");
                if (trig.TryGetProperty("on_release", out JsonElement rel))
                {
                    CollectFromContainer(rel, $"$.triggers[{ti}].on_release");
                }

                ti++;
            }
        }

        if (areaDef.Json.TryGetProperty("objects", out JsonElement objects))
        {
            int oi = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                if (obj.TryGetProperty("verbs", out JsonElement verbs))
                {
                    int vi = 0;
                    foreach (JsonElement verb in verbs.EnumerateArray())
                    {
                        CollectFromContainer(verb, $"$.objects[{oi}].verbs[{vi}]");
                        if (verb.TryGetProperty("on_success", out JsonElement succ))
                        {
                            CollectFromContainer(succ, $"$.objects[{oi}].verbs[{vi}].on_success");
                        }

                        if (verb.TryGetProperty("on_failure", out JsonElement fail))
                        {
                            CollectFromContainer(fail, $"$.objects[{oi}].verbs[{vi}].on_failure");
                        }

                        vi++;
                    }
                }

                oi++;
            }
        }

        foreach (Definition evt in eventsById.Values)
        {
            if (TryString(evt.Json, "kind") == "set_tiles" && evt.Json.TryGetProperty("tiles", out JsonElement evtTiles))
            {
                bool evtMatches = !evt.Json.TryGetProperty("area", out _) || TryRef(rules, evt, "$.area") == areaDef;
                CollectFromTileList(evtTiles, evt, "$.tiles", defaultMatchesArea: evtMatches);
            }
        }

        return opened;
    }

    private static string SummarizeEvent(RuleSet rules, Definition evt, string kind)
    {
        return kind switch
        {
            "text" => Truncate(TryString(evt.Json, "text") ?? "Text", 72),
            "menu" => $"Menu: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 60)}",
            "ask" => $"Ask: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 60)}",
            "prompt" => $"Prompt: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 60)}",
            "combat" => $"Combat: {TryRef(rules, evt, "$.encounter")?.Name ?? TryString(evt.Json, "encounter") ?? evt.Id}",
            "teleport" when TryString(evt.Json, "generator") is string generator => $"Teleport → generated {generator} instance {TryString(evt.Json, "instance") ?? "main"} ({TryString(evt.Json, "entry")})",
            "teleport" => $"Teleport → {TryRef(rules, evt, "$.area")?.Name ?? TryString(evt.Json, "area")} ({TryString(evt.Json, "entry")})",
            "branch" => $"Branch ({(evt.Json.TryGetProperty("branches", out JsonElement b) ? b.GetArrayLength() : 0)} rules)",
            "check" => $"Check: {TryRef(rules, evt, "$.check")?.Name ?? TryString(evt.Json, "check")}",
            "open" => $"Open door '{TryString(evt.Json, "door")}'",
            "set_walls" => $"Set walls ({(evt.Json.TryGetProperty("edges", out JsonElement e) ? e.GetArrayLength() : 0)} edges)",
            "set_tiles" => $"Set tiles ({(evt.Json.TryGetProperty("tiles", out JsonElement tl) ? tl.GetArrayLength() : 0)} tiles)",
            "set" => $"Set {TryString(evt.Json, "variable")} = {TryString(evt.Json, "value")}",
            "give" => $"Give {TryRef(rules, evt, "$.item")?.Name ?? TryString(evt.Json, "item")}",
            "take" => $"Take {TryRef(rules, evt, "$.item")?.Name ?? TryString(evt.Json, "item")}",
            "treasure" => $"Treasure: {TryString(evt.Json, "amount") ?? "items"} {ShortId(TryString(evt.Json, "currency"))}",
            "experience" => $"XP: {TryString(evt.Json, "amount")}",
            "shop" => $"Shop: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 56)}",
            "temple" => $"Temple: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 56)}",
            "training" => $"Trainer: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 56)}",
            "rest" => $"Rest: {Truncate(TryString(evt.Json, "text") ?? evt.Id, 56)}",
            "join" => $"Join NPC: {TryRef(rules, evt, "$.npc")?.Name ?? TryString(evt.Json, "npc")}",
            "dismiss" => $"Dismiss NPC: {TryRef(rules, evt, "$.npc")?.Name ?? TryString(evt.Json, "npc")}",
            "end" => $"END: {Truncate(TryString(evt.Json, "text") ?? "Adventure ends", 64)}",
            _ => $"{kind}: {evt.Id}",
        };
    }

    private static IReadOnlyList<IReadOnlyList<string>> ExtractHorizontalEdges(AreaMap map)
    {
        List<IReadOnlyList<string>> rows = [];
        for (int y = 0; y <= map.Height; y++)
        {
            List<string> row = [];
            for (int x = 0; x < map.Width; x++)
            {
                Edge edge = y < map.Height ? map.EdgeOf(x, y, Facing.North) : map.EdgeOf(x, map.Height - 1, Facing.South);
                row.Add(EdgeName(edge));
            }

            rows.Add(row);
        }

        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<string>> ExtractVerticalEdges(AreaMap map)
    {
        List<IReadOnlyList<string>> rows = [];
        for (int y = 0; y < map.Height; y++)
        {
            List<string> row = [];
            for (int x = 0; x <= map.Width; x++)
            {
                Edge edge = x < map.Width ? map.EdgeOf(x, y, Facing.West) : map.EdgeOf(map.Width - 1, y, Facing.East);
                row.Add(EdgeName(edge));
            }

            rows.Add(row);
        }

        return rows;
    }

    private static int CountSecretEdges(AreaMap map)
    {
        HashSet<string> secrets = new(StringComparer.Ordinal);
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                foreach (Facing facing in Enum.GetValues<Facing>())
                {
                    if (map.EdgeOf(x, y, facing) == Edge.Secret)
                    {
                        secrets.Add(new AreaEdge(x, y, facing).Key);
                    }
                }
            }
        }

        return secrets.Count;
    }

    private static string EdgeName(Edge edge) => edge switch
    {
        Edge.Wall => "wall",
        Edge.Door => "door",
        Edge.Secret => "secret",
        Edge.Illusory => "illusory",
        Edge.OneWayNorth => "one_way_north",
        Edge.OneWaySouth => "one_way_south",
        Edge.OneWayEast => "one_way_east",
        Edge.OneWayWest => "one_way_west",
        _ => "open",
    };

    private static (int X, int Y) Step(int x, int y, Facing facing)
    {
        (int dx, int dy) = Facings.Step(facing);
        return (x + dx, y + dy);
    }

    private static Definition? TryRef(RuleSet rules, Definition def, string jsonPath)
    {
        try
        {
            return rules.TryReference(def, jsonPath);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static string? TryString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement found) && found.ValueKind == JsonValueKind.String
            ? found.GetString()
            : null;

    private static string ShortId(string? id) =>
        id is null ? "" : id.Contains(':') ? id.Split(':')[^1] : id;

    private static string Truncate(string text, int maxLength)
    {
        string singleLine = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return singleLine.Length <= maxLength ? singleLine : singleLine[..(maxLength - 1)] + "…";
    }

    private static void AddToMap(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out List<string>? list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(value);
    }

    private sealed record EntryInfo(string Name, int X, int Y, Facing Facing, bool IsCampaignStart);

    private sealed record DoorInfo(string Id, int X, int Y, Facing Facing, bool Locked, string? KeyItem, string? PickCheck, string? ForceCheck, string? UnlockEvent);

    private static bool IsTilemapInteractableFromAdjacent(
        AreaAnalysis area,
        CellInfo cell,
        AreaWalkMask reachableCells)
    {
        if (area.ResolvedTilemap is null || !cell.Interact)
        {
            return false;
        }

        if (cell.Facing is not null && Facings.TryParse(cell.Facing, out Facing requiredFacing))
        {
            (int ax, int ay) = area.Map.StepFrom(cell.X, cell.Y, Facings.Turn(requiredFacing, 2));
            return area.Map.Contains(ax, ay) && reachableCells.Contains(ax, ay);
        }

        for (int dirIndex = 0; dirIndex < 4; dirIndex++)
        {
            (int ax, int ay) = area.Map.StepFrom(cell.X, cell.Y, (Facing)dirIndex);
            if (area.Map.Contains(ax, ay) && reachableCells.Contains(ax, ay))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record CellInfo(int X, int Y, string? Zone, string? EventId, string? EventKind, string? EventSummary, string? Facing, bool Once, string? Backdrop, string? PropSprite, string? PropHidden, bool Darkness, bool Antimagic, bool Spinner, string? When = null, string? PropWhen = null, string? PrefabId = null, string? PrefabState = null, string? PrefabVar = null, bool Interact = false);

    private sealed record AreaExitInfo(Facing Side, string TargetAreaId, string? EntryName);

    private sealed record AreaAnalysis(
        string Id,
        string LocalId,
        string Name,
        string Module,
        string File,
        string? WallSet,
        bool IsStartArea,
        AreaMap Map,
        string View,
        GraphTilemap? Tilemap,
        ResolvedTilemap? ResolvedTilemap,
        List<EntryInfo> Entries,
        List<DoorInfo> Doors,
        HashSet<string> LockedEdgeKeys,
        Dictionary<(int X, int Y), CellInfo> Cells,
        List<string> ActorEventIds,
        List<AreaExitInfo> Exits,
        bool HasExplicitMap = false);
}
