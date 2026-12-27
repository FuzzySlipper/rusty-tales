using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The grid's world features: doors and secret doors, illusory walls, cells
/// opened or closed by floor triggers, weighted pressure plates, pits, items
/// resting on floors, the cells the party has explored, sight and lighting,
/// and cell prefabs. It is the grid's own domain: a world with other
/// features (real-time hazards, a 3D avatar's triggers) registers its own
/// domain beside or instead of it.
/// </summary>
public sealed class FeaturesDomain : ITalesDomain
{
    /// <summary>The world features' saved state.</summary>
    public static FeaturesSection Section { get; } = new();

    public string Id => "features";

    public string Description => "Grid world features: doors and secrets, illusory walls, trigger-opened and -closed cells, pressure plates, pits, floor items, explored cells, sight and prefabs.";

    /// <summary>The world features of a running campaign.</summary>
    public static FeatureState StateOf(DomainState state) => state.Get(Section);

    /// <summary>Shared object schema for rewriting one map edge (by named edge/door ID or cell + facing).</summary>
    public static ObjectKind EdgeRewriteFieldKind { get; } = new(
    [
        new("id", new TextKind(), false, "Optional named edge ID (from area.edges or area.doors). Mutually exclusive with at/facing."),
        new("at", new ListKind(new IntegerKind(), 2), false, "Cell [x, y] of the edge to rewrite (required with facing when id is omitted)."),
        new("facing", new EnumKind(Facings.Names), false, "Side of the cell (\"north\", \"east\", \"south\", or \"west\"; required with at when id is omitted)."),
        new("edge", new EnumKind(EdgeNames.Names), false, "Target edge state (\"open\", \"wall\", \"door\", \"secret\", \"illusory\", \"one_way_north\", \"one_way_south\", \"one_way_east\", \"one_way_west\"). Required unless toggle is true."),
        new("toggle", new BooleanKind(), false, "If true, toggles the edge between \"open\" and closed_edge (default \"wall\")."),
        new("closed_edge", new EnumKind(EdgeNames.Names), false, "Optional non-open edge state used when toggle closes an open edge (defaults to \"wall\")."),
    ]);

    /// <summary>Shared object schema for mutating one tilemap cell at runtime (by [x, y] or party-relative direction).</summary>
    public static ObjectKind TileRewriteFieldKind { get; } = new(
    [
        new("at", new ListKind(new IntegerKind(), 2), false, "Explicit target cell [x, y]. Mutually exclusive with direction."),
        new("direction", new EnumKind(["north", "east", "south", "west", "facing", "back", "left", "right", "here"]), false, "Optional direction relative to the party's current cell (for example \"north\", \"facing\", or \"here\")."),
        new("distance", new IntegerKind(), false, "Optional step distance along direction (whole number >= 0; defaults to 1, or 0 for \"here\")."),
        new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area or enclosing set_tiles event area)."),
        new("tile", new TextKind(), false, "Target tileset glyph (1-character string) or tile name (case-insensitive). Required unless clear is true."),
        new("clear", new BooleanKind(), false, "If true, clears any runtime tile override on this cell and restores its original authored tilemap cell."),
    ]);

    /// <summary>The open event kind: unlocks and opens a named door in the current area.</summary>
    public static DefinitionType OpenEvent { get; } = new(
        "open",
        "Unlocks and opens a named door in the current area.",
        [
            new("door", new TextKind(), true, "The area door ID to open."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "open_gate", "kind": "open", "door": "gate", "next": "through" }""");

    /// <summary>The set_walls event kind: rewrites map edges or cells in an edge-wall or tilemap area at runtime.</summary>
    public static DefinitionType SetWallsEvent { get; } = new(
        "set_walls",
        "Directly rewrites one or more edges (by named edge/door ID or [x, y] + facing) and/or opens/closes cells in an edge-wall or tilemap area, persisting the change across saves and automatically updating collision, sight, automap and 3D/2D rendering.",
        [
            new("area", new ReferenceKind("area"), false, "Target area (defaults to the party's current area)."),
            new("edges", new ListKind(EdgeRewriteFieldKind), false, "List of map edges to open, close, toggle, or set to a specific edge kind."),
            new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] to open (in edge-wall areas, opens interior edges of the cell; in tilemap areas, makes the cell passable)."),
            new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] to close (in edge-wall areas, seals the cell with walls; in tilemap areas, makes the cell impassable)."),
            new("toggle_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Optional cells [x, y] to toggle between open and closed."),
            new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables (switch state) to set alongside the wall rewrite."),
            new("text", new TextKind(), false, "Optional narration emitted when the rewrite runs."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "clear_rubble", "kind": "set_walls", "edges": [{ "id": "rubble_wall", "edge": "open" }], "text": "The rubble collapses into a clear passage." }""");

    /// <summary>The set_tiles event kind: mutates tilemap cells at runtime (glyph, passability, sight blocking, on_step, rendering, and saves).</summary>
    public static DefinitionType SetTilesEvent { get; } = new(
        "set_tiles",
        "Mutates one or more tilemap cells at runtime (by explicit [x, y] or direction relative to the party), updating passability, sight blocking, on_step effects, terrainMap, combat projection, and rendering, and persisting across saves.",
        [
            new("area", new ReferenceKind("area"), false, "Target area (defaults to the party's current area)."),
            new("tiles", new ListKind(TileRewriteFieldKind), true, "List of tilemap cells to replace or restore."),
            new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables to set alongside the tile mutation."),
            new("text", new TextKind(), false, "Optional narration emitted when the mutation runs."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "room_trigger", "kind": "set_tiles", "tiles": [{ "at": [4, 2], "tile": "." }, { "at": [4, 3], "tile": "L" }], "text": "The floor shifts beneath your feet." }""");

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", OpenEvent, OpenByEvent));
        domain.Kind(new DefinitionKind("event", SetWallsEvent, RunSetWalls));
        domain.Kind(new DefinitionKind("event", SetTilesEvent, RunSetTiles));
        domain.StateSection(Section);
        domain.TargetProvider(new Systemic.AreaObjectTargetProvider());
        domain.TargetProvider(new Systemic.FloorItemTargetProvider());
        domain.SetCheck("area.features", FeatureChecks.Check);
        domain.SetCheck("event.set_walls", CheckSetWalls);
        foreach (ICommand command in FeatureCommands.All)
        {
            domain.Command(command);
        }

        domain.Fact("search", "A search of one wall for a secret door, and whether it was found.");
        domain.Fact("door", "A door opened, or an attempt to open, pick or force one that failed.");
        domain.Fact("walls_changed", "Map edges or cells rewritten at runtime by set_walls.");
        domain.Fact("tiles_changed", "Tilemap cells mutated at runtime by set_tiles.");
        domain.Fact("board_object", "A grid board object was spawned, destroyed, moved, slid, attached, or detached.");
        const string boardObjectType = "{ id: string; kind: string; name: string; x: number; y: number; width: number; height: number; blocking: boolean; movable: boolean; dynamic: boolean; attached: boolean; dx: number | null; dy: number | null; sprite: string | null; tags: string[]; state: Record<string, string> }";
        const string boardGroupType = "{ key: string; count: number; ids: string[]; cells: Array<[number, number]>; tags: string[] }";
        const string boardActorType = "{ id: string; name: string; x: number; y: number; state: string; movement: string; sprite: string; acts_every_turns: number; turns_until_act: number; passable: boolean; tags: string[] }";
        const string boardSliceType = "{ area: string; width: number; height: number; turns: number; steps: number; party: { x: number; y: number; facing: string }; objects: Array<" + boardObjectType + ">; attached: Array<" + boardObjectType + ">; groups: Array<" + boardGroupType + ">; actors: Array<" + boardActorType + "> }";
        domain.ProjectionSlice(new ProjectionSlice("board", context =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            return campaign.Runner.Board.ProjectBoardSlice(campaign.Campaign.Area);
        }, boardSliceType));
        domain.MovementStep(new MovementStep(MovementPhase.Plates, "features.weighted_triggers", static (context, move) =>
        {
            if (move.IsParty && move.Continuous && !move.EnteredNewCell && !move.HasTravelStep)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            Definition plateArea = move.IsParty
                ? campaign.Campaign.Area
                : campaign.Rules.Find(DefinitionTypes.Area, move.AreaId, out _) ?? campaign.Campaign.Area;
            campaign.Runner.Puzzles.SyncWeightedTriggers(plateArea, context.Dice, campaign.FactSink);
            return MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Hazards, "features.pits", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (campaign.Campaign.Ended || campaign.Runner.IsAwaitingInput())
            {
                return MovementOutcome.Stop;
            }

            return campaign.Runner.Puzzles.TryTriggerCellPit(context.Dice, campaign.FactSink)
                ? MovementOutcome.Stop
                : MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Periodic, "features.step_events", static (context, move) =>
        {
            if (!move.IsParty || !move.HasTravelStep)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.StepEvents.RunPeriodicStepEvents(context.Dice, campaign.FactSink);
            return MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Triggers, "features.floor_triggers", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (campaign.Runner.StepEvents.TriggerAreaFloorTriggers(context.Dice, campaign.FactSink))
            {
                move.SuppressEncounters = true;
            }

            return MovementOutcome.Continue;
        }));
    }

    private static IDefinition? RunSetTiles(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition rewrite = (Definition)evt;
        Definition area = rewrite.Json.TryGetProperty("area", out _)
            ? campaign.Rules.Reference(rewrite, "$.area")
            : campaign.Campaign.Area;

        int tilesChanged = campaign.Runner.Puzzles.ApplyTileRewrites(area, rewrite.Json.GetProperty("tiles"), rewrite, "$.tiles");
        if (rewrite.Json.TryGetProperty("set", out JsonElement setMap))
        {
            foreach (JsonProperty entry in setMap.EnumerateObject())
            {
                Definition variable = campaign.Rules.Reference(rewrite, $"$.set.{entry.Name}");
                Value value = campaign.Runner.Evaluate(rewrite, $"$.set.{entry.Name}", context.Dice, area);
                campaign.Runner.SetVariable(variable, value, campaign.FactSink);
            }
        }

        if (rewrite.Json.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            campaign.FactSink.Add(new TextFact(textEl.GetString()!));
        }

        campaign.FactSink.Add(new TilesChangedFact(area.QualifiedId, tilesChanged));
        return campaign.Next(rewrite, "$.next");
    }

    private static IDefinition? OpenByEvent(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition open = (Definition)evt;
        campaign.Runner.Doors.OpenByEvent(open, open.Json.GetProperty("door").GetString()!, campaign.FactSink);
        return campaign.Next(open, "$.next");
    }

    private static IDefinition? RunSetWalls(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition rewrite = (Definition)evt;
        Definition area = rewrite.Json.TryGetProperty("area", out _)
            ? campaign.Rules.Reference(rewrite, "$.area")
            : campaign.Campaign.Area;

        int edgesChanged = 0;
        if (rewrite.Json.TryGetProperty("edges", out JsonElement edges))
        {
            edgesChanged = campaign.Runner.Puzzles.ApplyEdgeRewrites(area, edges, rewrite, "$.edges", context.Dice, campaign.FactSink);
        }

        int cellsChanged = campaign.Runner.Puzzles.ApplyTriggerCellChanges(area, rewrite.Json, context.Dice, campaign.FactSink);

        if (rewrite.Json.TryGetProperty("set", out JsonElement setMap))
        {
            foreach (JsonProperty prop in setMap.EnumerateObject())
            {
                string valuePath = $"$.set.{prop.Name}";
                Definition variable = campaign.Rules.Reference(rewrite, valuePath);
                Kernel.Expressions.Value value = campaign.Runner.Evaluate(rewrite, valuePath, context.Dice);
                campaign.Runner.SetVariable(variable, value, campaign.FactSink, area);
            }
        }

        if (rewrite.Json.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrEmpty(textEl.GetString()))
        {
            campaign.FactSink.Add(new TextFact(textEl.GetString()!));
        }

        if (edgesChanged > 0 || cellsChanged > 0)
        {
            campaign.FactSink.Add(new WallsChangedFact(area.QualifiedId, edgesChanged, cellsChanged));
        }

        return campaign.Next(rewrite, "$.next");
    }

    private static void CheckSetWalls(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == SetWallsEvent.Name))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic("event.set_walls", message, module, file, jsonPath));
            }

            JsonElement json = definition.Json;
            bool hasEdges = json.TryGetProperty("edges", out JsonElement edges) && edges.GetArrayLength() > 0;
            bool hasOpen = json.TryGetProperty("open_cells", out JsonElement openCells) && openCells.GetArrayLength() > 0;
            bool hasClose = json.TryGetProperty("close_cells", out JsonElement closeCells) && closeCells.GetArrayLength() > 0;
            bool hasToggle = json.TryGetProperty("toggle_cells", out JsonElement toggleCells) && toggleCells.GetArrayLength() > 0;
            if (!hasEdges && !hasOpen && !hasClose && !hasToggle)
            {
                Error("$", "A set_walls event needs at least one entry in \"edges\", \"open_cells\", \"close_cells\", or \"toggle_cells\".");
                continue;
            }

            Definition? targetArea = json.TryGetProperty("area", out _) ? rules.TryReference(definition, "$.area") : null;
            AreaMap? areaMap = targetArea is not null ? AutoTiler.MapOf(rules, targetArea) : null;

            if (json.TryGetProperty("edges", out JsonElement edgesEl))
            {
                ValidateEdgeRewriteList(edgesEl, "$.edges", targetArea, areaMap, Error);
            }

            if (areaMap is not null)
            {
                CheckCellList(json, "open_cells", areaMap, Error);
                CheckCellList(json, "close_cells", areaMap, Error);
                CheckCellList(json, "toggle_cells", areaMap, Error);
            }
        }
    }

    internal static void ValidateEdgeRewriteList(
        JsonElement list,
        string basePath,
        Definition? area,
        AreaMap? map,
        Action<string, string> error)
    {
        int index = 0;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            string entryPath = $"{basePath}[{index}]";
            bool hasId = entry.TryGetProperty("id", out JsonElement idEl) && !string.IsNullOrWhiteSpace(idEl.GetString());
            bool hasAt = entry.TryGetProperty("at", out JsonElement atEl);
            bool hasFacing = entry.TryGetProperty("facing", out JsonElement facingEl);
            if (hasId && (hasAt || hasFacing))
            {
                error(entryPath, "Specify either \"id\" or \"at\" + \"facing\", not both.");
            }
            else if (!hasId && (!hasAt || !hasFacing))
            {
                error(entryPath, "An edge rewrite needs either \"id\" (a named edge or door) or both \"at\" and \"facing\".");
            }

            bool hasEdge = entry.TryGetProperty("edge", out _);
            bool toggle = entry.TryGetProperty("toggle", out JsonElement toggleEl) && toggleEl.GetBoolean();
            if (!hasEdge && !toggle)
            {
                error(entryPath, "An edge rewrite needs \"edge\" or \"toggle\": true.");
            }

            if (area is not null && map is not null)
            {
                if (hasId)
                {
                    string edgeId = idEl.GetString()!;
                    if (GridExploration.FindNamedEdge(area, edgeId) is null)
                    {
                        error($"{entryPath}.id", $"Area '{area.Id}' has no named edge or door '{edgeId}'. Declare it in \"edges\" or \"doors\".");
                    }
                }
                else if (hasAt && hasFacing)
                {
                    int x = atEl[0].GetInt32();
                    int y = atEl[1].GetInt32();
                    if (!map.Contains(x, y))
                    {
                        error($"{entryPath}.at", $"Cell [{x}, {y}] is outside area '{area.Id}' ({map.Width}×{map.Height}).");
                    }
                    else if (Facings.TryParse(facingEl.GetString()!, out Facing facing) && !map.ContainsEdge(x, y, facing))
                    {
                        error($"{entryPath}.facing", $"Edge [{x}, {y}] {facingEl.GetString()} is outside area '{area.Id}'.");
                    }
                }
            }

            index++;
        }
    }

    private static void CheckCellList(JsonElement json, string field, AreaMap map, Action<string, string> error)
    {
        if (!json.TryGetProperty(field, out JsonElement cells))
        {
            return;
        }

        int i = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            int x = cell[0].GetInt32();
            int y = cell[1].GetInt32();
            if (!map.Contains(x, y))
            {
                error($"$.{field}[{i}]", $"Cell [{x}, {y}] is outside the target area ({map.Width}×{map.Height}).");
            }

            i++;
        }
    }
}

/// <summary>Persisted runtime state of a trap on a door or map object.</summary>
public sealed record WorldTrapState(
    bool Armed,
    bool Detected,
    string? Damage = null,
    string? Track = null,
    string? Text = null,
    int? DisarmDc = null);

/// <summary>Persisted runtime overrides for one <c>area.objects</c> entry.</summary>
public sealed class WorldObjectState
{
    public bool? Locked { get; set; }

    public bool? Lit { get; set; }

    public bool? Hidden { get; set; }

    public bool Removed { get; set; }

    public int? X { get; set; }

    public int? Y { get; set; }

    public WorldTrapState? Trap { get; set; }

    public string? Owner { get; set; }

    public List<Characters.ItemCopy>? Contents { get; set; }

    /// <summary>What it held when it was first looked into, until <see cref="ItemMoves"/> has counted that as there all along. Not saved.</summary>
    internal IReadOnlyList<Characters.ItemCopy>? FirstContents { get; set; }

    /// <summary>Gives it what it holds before anyone has looked into it.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(Contents))]
    internal void LookInto(List<Characters.ItemCopy> initial)
    {
        Contents = initial;
        FirstContents = [.. initial];
    }

    /// <summary>The money it holds, by currency ID, or null while that is what its area says.</summary>
    public Dictionary<string, decimal>? Balances { get; set; }

    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Sets one of its values, or clears it with null. The keys the game itself reads (<c>owner</c>, <c>lit</c> or
    /// <c>burning</c>, and <c>locked</c>) change what they name too.
    /// </summary>
    public void SetValue(string key, string? value)
    {
        if (value is null)
        {
            Values.Remove(key);
        }
        else
        {
            Values[key] = value;
        }

        bool? yes = value is null
            ? null
            : bool.TryParse(value, out bool flag)
                ? flag
                : decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) && number != 0;
        switch (key.ToLowerInvariant())
        {
            case "owner":
                Owner = value;
                break;
            case "lit" or "burning":
                Lit = yes;
                break;
            case "locked":
                Locked = yes;
                break;
        }
    }

    /// <summary>Active systemic conditions on this world object.</summary>
    public Conditions.ConditionSet ActiveConditions { get; } = new();

    /// <summary>Optional runtime transformed item/definition ID when a systemic transform swapped this object.</summary>
    public string? TransformedTo { get; set; }

    /// <summary>Optional runtime blocking override for static area objects.</summary>
    public bool? Blocking { get; set; }

    /// <summary>Optional runtime movable override for static area objects.</summary>
    public bool? Movable { get; set; }

    /// <summary>Optional runtime kind override for static area objects.</summary>
    public string? Kind { get; set; }

    /// <summary>Optional runtime display name override for static area objects.</summary>
    public string? Name { get; set; }

    /// <summary>Optional runtime sprite override (asset qualified ID) for static area objects.</summary>
    public string? Sprite { get; set; }

    /// <summary>Optional runtime extra tags added to a static area object.</summary>
    public List<string> AddedTags { get; } = [];

    /// <summary>Optional runtime tags removed from a static area object.</summary>
    public List<string> RemovedTags { get; } = [];
}

/// <summary>A runtime-spawned grid board object persisted across saves.</summary>
public sealed class DynamicWorldObject
{
    public required string AreaId { get; set; }

    public required string Id { get; init; }

    public required string Kind { get; set; }

    public required string Name { get; set; }

    public int X { get; set; }

    public int Y { get; set; }

    public int Width { get; set; } = 1;

    public int Height { get; set; } = 1;

    public bool Blocking { get; set; } = true;

    public bool Movable { get; set; } = true;

    public string? Sprite { get; set; }

    public List<string> Tags { get; } = [];

    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>Module behaviors attached to this object, in dispatch order (from <c>spawn_object</c>, or carried over from a promoted area object).</summary>
    public List<BehaviorAttachment> Behaviors { get; } = [];

    /// <summary>The area whose authored object of the same ID this one was promoted from when carried out of it, or null.</summary>
    public string? PromotedFrom { get; set; }
}

/// <summary>Generic persisted transform &amp; tween target for any rendered world entity (door, prop, object, prefab), driven by <c>tween_object</c>.</summary>
public sealed class WorldTransformOverride
{
    public double? PosX { get; set; }

    public double? PosY { get; set; }

    public double? PosZ { get; set; }

    public double? RotPitch { get; set; }

    public double? RotYaw { get; set; }

    public double? RotRoll { get; set; }

    public double? ScaleX { get; set; }

    public double? ScaleY { get; set; }

    public double? ScaleZ { get; set; }

    public bool Relative { get; set; } = true;

    public double Duration { get; set; } = 0.3;

    public string Easing { get; set; } = "quad_out";

    /// <summary>Monotonic sequence incremented on every <c>tween_object</c> call so presentation triggers a fresh Engine tween.</summary>
    public ulong Sequence { get; set; }
}

/// <summary>Runtime voxel door surface override (door leaf and/or doorway jamb trim), driven by <c>set_door_surface</c>.</summary>
public sealed class DoorSurfaceOverride
{
    public string? Surface { get; set; }

    public string? JambSurface { get; set; }
}

/// <summary>
/// Runtime override of a stationary light, or a light spawned at runtime, driven by <c>set_light</c>.
/// Works in any area kind (voxel, place_mesh, mesh_kit, continuous, classic) and persists across saves.
/// </summary>
public sealed class DynamicLightOverride
{
    public bool? Enabled { get; set; }

    public bool Dynamic { get; set; }

    public double? PosX { get; set; }

    public double? PosY { get; set; }

    public double? PosZ { get; set; }

    public string? Color { get; set; }

    public float? Intensity { get; set; }

    public float? Range { get; set; }

    public string? Mode { get; set; }

    public float? Speed { get; set; }

    public float? MinIntensity { get; set; }

    /// <summary>The fields of the light's beam that <c>set_light</c> gave.</summary>
    public LightBeam Beam { get; set; } = LightBeam.Plain;
}

/// <summary>
/// An area's runtime atmosphere override from <c>set_atmosphere</c>: each sub-block present replaces the
/// authored one (same fields as <c>area.atmosphere</c>), and the sky colours replace <c>area.sky</c>'s.
/// </summary>
public sealed class AtmosphereOverride
{
    public JsonElement? Fog { get; set; }

    public JsonElement? Bloom { get; set; }

    public JsonElement? Wind { get; set; }

    public JsonElement? Precipitation { get; set; }

    public string? SkyColor { get; set; }

    public string? SkyHorizon { get; set; }

    /// <summary>Optional per-area atmospheric lighting tint (#rgb or #rrggbb), kept separate from spell <c>set_lighting</c>.</summary>
    public string? Tint { get; set; }

    /// <summary>Optional per-area atmospheric ambient brightness (0..1), kept separate from spell <c>set_lighting</c>.</summary>
    public float? Ambient { get; set; }

    /// <summary>Seconds presentation takes to ease from the previous atmosphere to this one (0: at once).</summary>
    public double Transition { get; set; }

    public AtmosphereOverride Copy() => (AtmosphereOverride)MemberwiseClone();
}

/// <summary>Saved runtime presentation override for an area set by <c>set_area_presentation</c> (#12268).</summary>
public sealed class AreaPresentationOverride
{
    public string? WallSetId { get; set; }

    public string? WallStyle { get; set; }

    public Dictionary<string, string>? WallSlots { get; set; }

    public string? View2dSheetId { get; set; }

    public string? View2dFallbackId { get; set; }

    public int? View2dFallbackFrame { get; set; }

    public string? MapAreaId { get; set; }

    public bool IsEmpty =>
        WallSetId is null
        && WallStyle is null
        && (WallSlots is null || WallSlots.Count == 0)
        && View2dSheetId is null
        && View2dFallbackId is null
        && View2dFallbackFrame is null
        && MapAreaId is null;

    public AreaPresentationOverride Copy() => new()
    {
        WallSetId = WallSetId,
        WallStyle = WallStyle,
        WallSlots = WallSlots is null ? null : new Dictionary<string, string>(WallSlots, StringComparer.Ordinal),
        View2dSheetId = View2dSheetId,
        View2dFallbackId = View2dFallbackId,
        View2dFallbackFrame = View2dFallbackFrame,
        MapAreaId = MapAreaId,
    };
}

/// <summary>A saved stamp of an fx definition's decals (and its lights and emitters) at a cell, from <c>set_decal</c>.</summary>
public sealed record ScriptDecal(string Fx, int X, int Y, double Rotation);

/// <summary>A board object currently attached/carried by the party at a fixed grid offset from the party's cell.</summary>
public sealed class AttachedBoardObject
{
    public required string AreaId { get; set; }

    public required string Id { get; init; }

    public int Dx { get; set; }

    public int Dy { get; set; }
}

/// <summary>An active temporary exploration vision mode (infravision, xray, reveal_hidden).</summary>
public sealed record ActiveVisionEffect(
    string Kind,
    int? Radius,
    long? ExpiresAtStep,
    long? ExpiresAtMs);

/// <summary>An active remote scrying/Wizard Eye viewpoint that inspects another cell or area without moving the party.</summary>
public sealed record RemoteViewState(
    string AreaId,
    int X,
    int Y,
    Facing Facing,
    int? MaxRange,
    long? ExpiresAtStep,
    long? ExpiresAtMs,
    int? MovesLeft);

/// <summary>An active global lighting override (for example Eclipse or magical darkness) in exploration.</summary>
public sealed record GlobalLightingOverride(
    string? Name,
    float? Ambient,
    string? Tint,
    bool Darkness,
    int? LightRadius,
    float? Sun,
    long? ExpiresAtStep,
    long? ExpiresAtMs);

/// <summary>What the party has changed or found in the grid world, across areas.</summary>
/// <summary>One world-space impulse applied to a figure's physics ragdoll (Tales coordinates: X east, Y south, Z up).</summary>
public sealed record FigureRagdollImpulse(
    ulong Sequence,
    string? Bone,
    double? PosX,
    double? PosY,
    double? PosZ,
    double DirX,
    double DirY,
    double DirZ);

/// <summary>Saved runtime ragdoll configuration for a rigged 3D figure set by <c>ragdoll_figure</c>.</summary>
public sealed record FigureRagdollState(
    string Mode,
    float Blend,
    float? Stiffness,
    float? Damping,
    float? MaxTorque,
    string RootMode,
    string? Preset,
    double? WindX,
    double? WindY,
    double? WindZ,
    float? WindDrag,
    ulong Sequence,
    FigureRagdollImpulse? LastImpulse = null);

/// <summary>Saved severed physics piece detached from a rigged 3D figure by <c>sever_figure_part</c>.</summary>
public sealed record SeveredFigurePart(
    ulong Sequence,
    string Bone,
    double VelX,
    double VelY,
    double VelZ,
    double AngX,
    double AngY,
    double AngZ,
    float Length,
    float Radius,
    float Mass);

/// <summary>One world-space impulse applied to overlapping dynamic voxel bodies (.cubeobject furniture and rubble) via <c>push_voxels</c>.</summary>
public readonly record struct VoxelImpulse(
    string Area,
    double X,
    double Y,
    double Z,
    double Radius,
    double ImpulseX,
    double ImpulseY,
    double ImpulseZ);

public sealed class FeatureState
{
    /// <summary>Active campaign-wide lighting override (for example Eclipse), persisted in saves.</summary>
    public GlobalLightingOverride? LightingOverride { get; set; }

    /// <summary>Active temporary exploration vision effects (infravision, xray, reveal_hidden), persisted in saves.</summary>
    public List<ActiveVisionEffect> VisionEffects { get; } = [];

    /// <summary>Active remote-view (Wizard Eye) anchor, persisted in saves.</summary>
    public RemoteViewState? RemoteView { get; set; }

    /// <summary>Returns whether a vision effect of <paramref name="kind"/> is active, outputting the largest active radius (or null if unbounded).</summary>
    public bool HasVision(string kind, out int? radius)
    {
        bool found = false;
        int? best = null;
        foreach (ActiveVisionEffect effect in VisionEffects)
        {
            if (!string.Equals(effect.Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!found)
            {
                found = true;
                best = effect.Radius;
            }
            else if (best is null || effect.Radius is null)
            {
                best = null;
            }
            else
            {
                best = Math.Max(best.Value, effect.Radius.Value);
            }
        }

        radius = best;
        return found;
    }
    /// <summary>Secret doors found by searching, as "module:area|x,y,facing" canonical edge keys.</summary>
    public HashSet<string> FoundSecrets { get; } = new(StringComparer.Ordinal);

    /// <summary>Illusory walls found by walking or throwing through them, as canonical edge keys.</summary>
    public HashSet<string> FoundIllusions { get; } = new(StringComparer.Ordinal);

    /// <summary>Doors opened by a key, a check or an event, as canonical edge keys.</summary>
    public HashSet<string> OpenedDoors { get; } = new(StringComparer.Ordinal);

    /// <summary>Doors explicitly locked by spells/operations, as canonical edge keys.</summary>
    public HashSet<string> LockedDoors { get; } = new(StringComparer.Ordinal);

    /// <summary>Doors shot to pieces in a breakable voxel area: their slabs are voxels like the walls, and count as opened.</summary>
    public HashSet<string> BrokenDoors { get; } = new(StringComparer.Ordinal);

    /// <summary>Doors explicitly unlocked by spells/operations without opening, as canonical edge keys.</summary>
    public HashSet<string> UnlockedDoors { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime edge-wall rewrites applied by <c>set_walls</c> events or triggers, keyed by canonical edge key "module:area|x,y,facing".</summary>
    public Dictionary<string, Edge> EdgeOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime trap state on doors, keyed by canonical edge key.</summary>
    public Dictionary<string, WorldTrapState> DoorTraps { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime overrides for area objects, keyed by "module:area@objectId".</summary>
    public Dictionary<string, WorldObjectState> ObjectStates { get; } = new(StringComparer.Ordinal);

    /// <summary>Generic TS-controlled scene transform &amp; tween overrides, keyed by "module:area@targetId".</summary>
    public Dictionary<string, WorldTransformOverride> ObjectTransforms { get; } = new(StringComparer.Ordinal);

    /// <summary>Monotonic counter for <see cref="WorldTransformOverride.Sequence"/>.</summary>
    public ulong NextTransformSeq { get; set; }

    /// <summary>Runtime voxel door leaf/jamb surface overrides, keyed by "module:area@doorId" or canonical edge key.</summary>
    public Dictionary<string, DoorSurfaceOverride> DoorSurfaceOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime area point-light overrides and dynamically spawned lights, keyed by "module:area@lightId".</summary>
    public Dictionary<string, DynamicLightOverride> LightOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime-spawned grid board objects, keyed by "module:area@objectId".</summary>
    public Dictionary<string, DynamicWorldObject> DynamicObjects { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime atmosphere overrides set by <c>set_atmosphere</c>, keyed by the area's qualified ID.</summary>
    public Dictionary<string, AtmosphereOverride> AtmosphereOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime area presentation overrides (wall set, wall style, wall slots, view_2d sheet/fallback, presentation map area) set by <c>set_area_presentation</c>, keyed by area qualified ID (#12268).</summary>
    public Dictionary<string, AreaPresentationOverride> AreaPresentationOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved fx decal stamps placed by <c>set_decal</c>, keyed by "module:area@decalId".</summary>
    public Dictionary<string, ScriptDecal> ScriptDecals { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved runtime hidden figure part/joint sets set by <c>set_figure_parts</c>, keyed by target key ("character:kara.1" or "body:areaId@bodyId").</summary>
    public Dictionary<string, SortedSet<string>> FigureHiddenParts { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved runtime figure clip overrides set by <c>set_figure_clips</c>, keyed by target key ("character:kara.1" or "body:areaId@bodyId").</summary>
    public Dictionary<string, Dictionary<string, string>> FigureClipOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved world prop sheet animation elapsed times in milliseconds, keyed by "module:area|cell:x,y" or "module:area|obj:id".</summary>
    public Dictionary<string, double> PropAnimationElapsedMs { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved runtime physics ragdoll states set by <c>ragdoll_figure</c>, keyed by target key ("character:kara.1" or "body:areaId@bodyId").</summary>
    public Dictionary<string, FigureRagdollState> FigureRagdolls { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved severed physics parts detached by <c>sever_figure_part</c>, keyed by target key.</summary>
    public Dictionary<string, List<SeveredFigurePart>> FigureSeveredParts { get; } = new(StringComparer.Ordinal);

    /// <summary>Monotonic deterministic counter for figure ragdoll impulses and severed part events.</summary>
    public ulong NextFigurePhysicsSeq { get; set; }

    /// <summary>Saved sub-voxel overrides per area qualified ID (<c>null</c> = carved/cleared, non-null = replacement surface name) from <c>carve_voxels</c> / <c>set_voxels</c> (#11964).</summary>
    public Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> VoxelEdits { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Saved: what falling changed in a breakable area, per area qualified ID. It goes over <see cref="VoxelEdits"/>: null is a voxel that
    /// fell away, a surface name is one that came to rest there, in what was air as well.
    /// </summary>
    public Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> VoxelFalls { get; } = new(StringComparer.Ordinal);

    /// <summary>The smoke and water that run through them.</summary>
    public FlowState Flows { get; } = new();

    /// <summary>Saved: the pieces of a breakable area that lie at an angle or are still falling, per area qualified ID.</summary>
    public Dictionary<string, List<FallenPiece>> FallenPieces { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved: cube objects dynamically spawned via <c>spawn_voxel_object</c>, per area qualified ID.</summary>
    public Dictionary<string, List<DynamicVoxelObject>> DynamicVoxelObjects { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved: IDs of authored cube objects removed via <c>remove_voxel_object</c>, per area qualified ID.</summary>
    public Dictionary<string, HashSet<string>> RemovedVoxelObjects { get; } = new(StringComparer.Ordinal);

    /// <summary>Saved: runtime physical/broken state of placed and dynamic cube objects, per area qualified ID.</summary>
    public Dictionary<string, List<SavedVoxelObject>> SavedVoxelObjects { get; } = new(StringComparer.Ordinal);

    /// <summary>Counts runtime cube-object spawns/removals so <c>VoxelAreaRenderer</c> syncs them without rebuilding the area.</summary>
    public ulong VoxelObjectRevision { get; set; }

    /// <summary>Saved: the voxel props and placed wall pieces that have broken, so that their events ran: a prop by its cell, a piece by its id.</summary>
    public HashSet<string> BrokenProps { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Props and placed wall pieces the host saw break, by their list in the area's "voxels" and their place in it, for the
    /// next step to run their events. Not saved: the host sees again what is broken and not in <see cref="BrokenProps"/>.
    /// </summary>
    public List<(Definition Area, string List, int Index)> PropsToBreak { get; } = [];

    /// <summary>
    /// Saved: what <c>set_voxel_piece</c> made wall pieces show, per area qualified ID and the piece's id: another piece of the
    /// area's kit, or null for none.
    /// </summary>
    public Dictionary<string, Dictionary<string, string?>> VoxelPieces { get; } = new(StringComparer.Ordinal);

    /// <summary>Brings <see cref="FallenPieces"/> up to date before a save. The host that shows the area sets it; not saved.</summary>
    public Action? KeepFallenPieces { get; set; }

    /// <summary>Counts sub-voxel edits so <c>VoxelAreaRenderer</c> applies incremental diffs without rebuilding the whole area (#11964).</summary>
    public ulong VoxelEditRevision { get; set; }

    /// <summary>
    /// The places written in <see cref="VoxelEdits"/> since the host that shows the area last took them, per area qualified ID. Not saved:
    /// a host looks at all edits when they are not the ones it last saw.
    /// </summary>
    public Dictionary<string, List<(int X, int Y, int Z)>> VoxelsWritten { get; } = new(StringComparer.Ordinal);

    /// <summary>Which of an area's prop lamps are out, and the changes that says it for. Not saved: it follows from what was cut and fell.</summary>
    internal (string Area, ulong Edits, int Changes, IReadOnlySet<string> Out)? PropLampsOut { get; set; }

    /// <summary>Where to note the places written in an area's <see cref="VoxelEdits"/>.</summary>
    public List<(int X, int Y, int Z)> WrittenIn(string areaId) =>
        VoxelsWritten.TryGetValue(areaId, out List<(int X, int Y, int Z)>? written) ? written : VoxelsWritten[areaId] = [];

    /// <summary>The cuts since the host last took them, for doors and what lies loose in the targeted area. Saved when non-empty.</summary>
    public List<VoxelCarve> VoxelCarves { get; } = [];

    /// <summary>Transient world-space impulses queued by <c>push_voxels</c> for overlapping cube objects and falling voxel rubble. Not saved.</summary>
    public List<VoxelImpulse> VoxelImpulses { get; } = [];

    /// <summary>Counts <c>push_voxels</c> impulses so <c>VoxelAreaRenderer</c> dispatches them on the next step.</summary>
    public ulong VoxelImpulseRevision { get; set; }

    /// <summary>Saved ordered signed-density sculpting brushes per area qualified ID from <c>sculpt_voxels</c> and smooth <c>carve_voxels</c>.</summary>
    public Dictionary<string, List<VoxelDensityBrush>> VoxelDensityBrushes { get; } = new(StringComparer.Ordinal);

    /// <summary>Counts signed-density brush changes so <c>VoxelAreaRenderer</c> applies newly appended brushes incrementally.</summary>
    public ulong VoxelDensityRevision { get; set; }

    /// <summary>Counts <c>set_atmosphere</c>, <c>set_decal</c>, <c>set_figure_parts</c>, and <c>set_figure_clips</c> changes, so presentation knows to look again.</summary>
    public ulong PresentationRevision { get; set; }

    /// <summary>Board objects currently carried/attached to the party at fixed offsets [Dx, Dy].</summary>
    public List<AttachedBoardObject> AttachedObjects { get; } = [];

    /// <summary>Monotonic deterministic counter for auto-generated runtime board object IDs.</summary>
    public int NextDynamicObjectSeq { get; set; }

    /// <summary>Sparse active systemic conditions on map tiles, keyed by "module:area@x,y".</summary>
    public Dictionary<string, Conditions.ConditionSet> TileConditions { get; } = new(StringComparer.Ordinal);

    /// <summary>Sparse active systemic conditions on tactics bodies with no members of their own, keyed by "module:area@body".</summary>
    public Dictionary<string, Conditions.ConditionSet> BodyConditions { get; } = new(StringComparer.Ordinal);

    /// <summary>Weighted pressure-plate triggers held down, as "module:area@trigger:index".</summary>
    public HashSet<string> PressedTriggers { get; } = new(StringComparer.Ordinal);

    /// <summary>Item stacks resting on floor cells.</summary>
    public List<FloorItem> FloorItems { get; } = [];

    /// <summary>Wall or barrier cells opened by floor triggers, as "module:area@x,y".</summary>
    public HashSet<string> OpenedCells { get; } = new(StringComparer.Ordinal);

    /// <summary>Passable cells closed by reversible floor triggers, as "module:area@x,y".</summary>
    public HashSet<string> ClosedCells { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime tilemap cell glyph overrides applied by <c>set_tile</c>/<c>set_tiles</c>, as "module:area@x,y" -> glyph.</summary>
    public Dictionary<string, char> TileOverrides { get; } = new(StringComparer.Ordinal);

    /// <summary>Cells the party has seen, for fog of war, as "module:area@x,y".</summary>
    public HashSet<string> ExploredCells { get; } = new(StringComparer.Ordinal);

    private static readonly HashSet<(int X, int Y)> EmptyCoords = [];
    private Dictionary<string, HashSet<(int X, int Y)>>? _exploredByArea;
    private int _exploredIndexedCount = -1;

    /// <summary>Records one explored cell in both <see cref="ExploredCells"/> and the per-area coordinate cache.</summary>
    internal void AddExploredCell(string areaId, int x, int y)
    {
        if (ExploredCells.Add($"{areaId}@{x},{y}") && _exploredByArea is not null)
        {
            if (!_exploredByArea.TryGetValue(areaId, out HashSet<(int X, int Y)>? coords))
            {
                coords = [];
                _exploredByArea[areaId] = coords;
            }

            coords.Add((x, y));
            _exploredIndexedCount = ExploredCells.Count;
        }
    }

    /// <summary>Returns the cached explored coordinate set for <paramref name="areaId"/>, rebuilding only if <see cref="ExploredCells"/> was modified externally.</summary>
    internal IReadOnlySet<(int X, int Y)> ExploredCoordsFor(string areaId)
    {
        if (ExploredCells.Count == 0)
        {
            return EmptyCoords;
        }

        if (_exploredByArea is null || _exploredIndexedCount != ExploredCells.Count)
        {
            Dictionary<string, HashSet<(int X, int Y)>> byArea = new(StringComparer.Ordinal);
            foreach (string key in ExploredCells)
            {
                int at = key.IndexOf('@');
                if (at <= 0)
                {
                    continue;
                }

                string id = key[..at];
                ReadOnlySpan<char> rest = key.AsSpan(at + 1);
                int comma = rest.IndexOf(',');
                if (comma > 0
                    && int.TryParse(rest[..comma], out int x)
                    && int.TryParse(rest[(comma + 1)..], out int y))
                {
                    if (!byArea.TryGetValue(id, out HashSet<(int X, int Y)>? set))
                    {
                        set = [];
                        byArea[id] = set;
                    }

                    set.Add((x, y));
                }
            }

            _exploredByArea = byArea;
            _exploredIndexedCount = ExploredCells.Count;
        }

        return _exploredByArea.TryGetValue(areaId, out HashSet<(int X, int Y)>? found) ? found : EmptyCoords;
    }
}

/// <summary>
/// <c>{ "found_secrets"?, "found_illusions"?, "opened_doors"?: ["module:area|x,y,facing"],
/// "pressed_triggers"?: ["module:area@trigger:index"], "opened_cells"?, "closed_cells"?,
/// "explored_cells"?: ["module:area@x,y"], "floor_items"?: [{ "area", "x", "y", "item", "count" }] }</c>,
/// each left out when empty. An entry the modules no longer have (its area,
/// map edge or item) or that isn't in this shape is dropped with a warning,
/// and the rest of the save loads.
/// </summary>
public sealed class FeaturesSection : StateSection<FeatureState>
{
    private static readonly string[] Fields =
        ["found_secrets", "found_illusions", "opened_doors", "broken_doors", "locked_doors", "unlocked_doors", "edge_overrides", "door_traps", "door_surfaces", "voxel_pieces", "object_states", "object_transforms", "light_overrides", "atmosphere_overrides", "area_presentation_overrides", "script_decals", "figure_hidden_parts", "figure_clip_overrides", "prop_animation_elapsed_ms", "figure_ragdolls", "figure_severed_parts", "next_figure_physics_seq", "voxel_cuts", "voxel_falls", "flows", "fallen_pieces", "dynamic_voxel_objects", "removed_voxel_objects", "saved_voxel_objects", "voxel_object_revision", "broken_props", "voxel_edit_revision", "voxel_density_brushes", "voxel_density_revision", "presentation_revision", "dynamic_objects", "attached_objects", "next_object_seq", "tile_conditions", "body_conditions", "pressed_triggers", "opened_cells", "closed_cells", "tile_overrides", "explored_cells", "floor_items", "lighting_override", "vision_effects", "remote_view"];

    public override string Id => "features";

    public override int Version => 2;

    public override FeatureState Create() => new();

    public override void Write(Utf8JsonWriter writer, FeatureState state)
    {
        WriteKeys(writer, "found_secrets", state.FoundSecrets);
        WriteKeys(writer, "found_illusions", state.FoundIllusions);
        WriteKeys(writer, "opened_doors", state.OpenedDoors);
        WriteKeys(writer, "locked_doors", state.LockedDoors);
        WriteKeys(writer, "broken_doors", state.BrokenDoors);
        WriteKeys(writer, "broken_props", state.BrokenProps);
        WriteKeys(writer, "unlocked_doors", state.UnlockedDoors);
        WriteEdgeOverrides(writer, state.EdgeOverrides);
        WriteDoorTraps(writer, state.DoorTraps);
        WriteDoorSurfaces(writer, state.DoorSurfaceOverrides);
        WriteVoxelPieces(writer, state.VoxelPieces);
        WriteObjectStates(writer, state.ObjectStates);
        WriteObjectTransforms(writer, state.ObjectTransforms);
        WriteLightOverrides(writer, state.LightOverrides);
        WriteAtmosphereOverrides(writer, state.AtmosphereOverrides);
        WriteAreaPresentationOverrides(writer, state.AreaPresentationOverrides);
        WriteScriptDecals(writer, state.ScriptDecals);
        WriteFigureHiddenParts(writer, state.FigureHiddenParts);
        WriteFigureClipOverrides(writer, state.FigureClipOverrides);
        WritePropAnimationElapsedMs(writer, state.PropAnimationElapsedMs);
        WriteFigureRagdolls(writer, state.FigureRagdolls);
        WriteFigureSeveredParts(writer, state.FigureSeveredParts);
        if (state.NextFigurePhysicsSeq > 0)
        {
            writer.WriteNumber("next_figure_physics_seq", state.NextFigurePhysicsSeq);
        }
        VoxelRuns.Write(writer, "voxel_cuts", state.VoxelEdits);
        VoxelRuns.Write(writer, "voxel_falls", state.VoxelFalls);
        FlowSaves.Write(writer, state.Flows);
        state.KeepFallenPieces?.Invoke();
        VoxelRuns.WritePieces(writer, "fallen_pieces", state.FallenPieces);
        VoxelRuns.WriteDynamicObjects(writer, "dynamic_voxel_objects", state.DynamicVoxelObjects);
        VoxelRuns.WriteRemovedObjects(writer, "removed_voxel_objects", state.RemovedVoxelObjects);
        VoxelRuns.WriteSavedObjects(writer, "saved_voxel_objects", state.SavedVoxelObjects);
        if (state.VoxelObjectRevision > 0)
        {
            writer.WriteNumber("voxel_object_revision", state.VoxelObjectRevision);
        }
        WriteVoxelCarves(writer, state.VoxelCarves);
        if (state.VoxelEditRevision > 0)
        {
            writer.WriteNumber("voxel_edit_revision", state.VoxelEditRevision);
        }

        WriteVoxelDensityBrushes(writer, state.VoxelDensityBrushes);
        if (state.VoxelDensityRevision > 0)
        {
            writer.WriteNumber("voxel_density_revision", state.VoxelDensityRevision);
        }
        if (state.PresentationRevision > 0)
        {
            writer.WriteNumber("presentation_revision", state.PresentationRevision);
        }

        WriteDynamicObjects(writer, state.DynamicObjects);
        WriteAttachedObjects(writer, state.AttachedObjects);
        if (state.NextDynamicObjectSeq > 0)
        {
            writer.WriteNumber("next_object_seq", state.NextDynamicObjectSeq);
        }
        WriteConditionMap(writer, "tile_conditions", state.TileConditions);
        WriteConditionMap(writer, "body_conditions", state.BodyConditions);
        WriteKeys(writer, "pressed_triggers", state.PressedTriggers);
        WriteKeys(writer, "opened_cells", state.OpenedCells);
        WriteKeys(writer, "closed_cells", state.ClosedCells);
        WriteTileOverrides(writer, state.TileOverrides);
        WriteKeys(writer, "explored_cells", state.ExploredCells);
        if (state.FloorItems.Count > 0)
        {
            writer.WriteStartArray("floor_items");
            foreach (FloorItem stack in state.FloorItems)
            {
                writer.WriteStartObject();
                writer.WriteString("area", stack.Area.QualifiedId);
                writer.WriteNumber("x", stack.X);
                writer.WriteNumber("y", stack.Y);
                if (stack.WorldX is double wx && stack.WorldY is double wy && stack.WorldZ is double wz)
                {
                    writer.WriteStartArray("world_pos");
                    writer.WriteNumberValue(wx);
                    writer.WriteNumberValue(wy);
                    writer.WriteNumberValue(wz);
                    writer.WriteEndArray();
                }

                writer.WritePropertyName("item");
                CharacterFile.WriteItemCopy(writer, stack.Copy);
                writer.WriteNumber("count", stack.Count);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.LightingOverride is GlobalLightingOverride lighting)
        {
            writer.WriteStartObject("lighting_override");
            if (lighting.Name is not null)
            {
                writer.WriteString("name", lighting.Name);
            }

            if (lighting.Ambient is float ambient)
            {
                writer.WriteNumber("ambient", ambient);
            }

            if (lighting.Tint is not null)
            {
                writer.WriteString("tint", lighting.Tint);
            }

            if (lighting.Darkness)
            {
                writer.WriteBoolean("darkness", true);
            }

            if (lighting.LightRadius is int radius)
            {
                writer.WriteNumber("light_radius", radius);
            }

            if (lighting.Sun is float sun)
            {
                writer.WriteNumber("sun", sun);
            }

            if (lighting.ExpiresAtStep is long expiresStep)
            {
                writer.WriteNumber("expires_at_step", expiresStep);
            }

            if (lighting.ExpiresAtMs is long expiresMs)
            {
                writer.WriteNumber("expires_at_ms", expiresMs);
            }

            writer.WriteEndObject();
        }

        WriteVisionEffects(writer, state.VisionEffects);
        WriteRemoteView(writer, state.RemoteView);
    }

    public override FeatureState Read(JsonElement json, StateReadContext context)
    {
        FeatureState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The features state must be an object.");
            return state;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Dropped($"$.{property.Name}", $"'{property.Name}' is not a features field. Fields: {string.Join(", ", Fields)}.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        ReadEdges(json, "found_secrets", Edge.Secret, state.FoundSecrets, rules, context);
        ReadEdges(json, "found_illusions", Edge.Illusory, state.FoundIllusions, rules, context);
        ReadEdges(json, "opened_doors", Edge.Door, state.OpenedDoors, rules, context, discoveredSecrets: state.FoundSecrets);
        ReadEdges(json, "locked_doors", Edge.Door, state.LockedDoors, rules, context, discoveredSecrets: state.FoundSecrets);
        ReadEdges(json, "broken_doors", Edge.Door, state.BrokenDoors, rules, context, discoveredSecrets: state.FoundSecrets);
        ReadEdges(json, "unlocked_doors", Edge.Door, state.UnlockedDoors, rules, context, discoveredSecrets: state.FoundSecrets);
        ReadEdgeOverrides(json, state.EdgeOverrides, rules, context);
        ReadDoorTraps(json, state.DoorTraps, context);
        ReadDoorSurfaces(json, state.DoorSurfaceOverrides);
        ReadVoxelPieces(json, state.VoxelPieces, rules, context);
        ReadObjectStates(json, state.ObjectStates, rules, context);
        ReadObjectTransforms(json, state.ObjectTransforms, context);
        ReadLightOverrides(json, state.LightOverrides);
        ReadAtmosphereOverrides(json, state.AtmosphereOverrides);
        ReadAreaPresentationOverrides(json, state.AreaPresentationOverrides, rules, context);
        ReadScriptDecals(json, state.ScriptDecals);
        ReadFigureHiddenParts(json, state.FigureHiddenParts);
        ReadFigureClipOverrides(json, state.FigureClipOverrides);
        ReadPropAnimationElapsedMs(json, state.PropAnimationElapsedMs);
        ReadFigureRagdolls(json, state.FigureRagdolls);
        ReadFigureSeveredParts(json, state.FigureSeveredParts);
        if (json.TryGetProperty("next_figure_physics_seq", out JsonElement pSeqEl) && pSeqEl.ValueKind == JsonValueKind.Number && pSeqEl.TryGetUInt64(out ulong pSeq))
        {
            state.NextFigurePhysicsSeq = pSeq;
        }
        VoxelRuns.Read(json, "voxel_cuts", state.VoxelEdits);
        VoxelRuns.Read(json, "voxel_falls", state.VoxelFalls);
        FlowSaves.Read(json, state.Flows, context);
        VoxelRuns.ReadPieces(json, "fallen_pieces", state.FallenPieces);
        VoxelRuns.ReadDynamicObjects(json, "dynamic_voxel_objects", state.DynamicVoxelObjects);
        VoxelRuns.ReadRemovedObjects(json, "removed_voxel_objects", state.RemovedVoxelObjects);
        VoxelRuns.ReadSavedObjects(json, "saved_voxel_objects", state.SavedVoxelObjects);
        if (json.TryGetProperty("voxel_object_revision", out JsonElement voRevEl) && voRevEl.ValueKind == JsonValueKind.Number && voRevEl.TryGetUInt64(out ulong voRev))
        {
            state.VoxelObjectRevision = voRev;
        }
        ReadVoxelCarves(json, state.VoxelCarves, rules);
        if (json.TryGetProperty("voxel_edit_revision", out JsonElement vRevEl) && vRevEl.ValueKind == JsonValueKind.Number && vRevEl.TryGetUInt64(out ulong vRev))
        {
            state.VoxelEditRevision = vRev;
        }

        ReadVoxelDensityBrushes(json, state.VoxelDensityBrushes);
        if (json.TryGetProperty("voxel_density_revision", out JsonElement dRevEl) && dRevEl.ValueKind == JsonValueKind.Number && dRevEl.TryGetUInt64(out ulong dRev))
        {
            state.VoxelDensityRevision = dRev;
        }
        if (json.TryGetProperty("presentation_revision", out JsonElement revEl) && revEl.ValueKind == JsonValueKind.Number && revEl.TryGetUInt64(out ulong rev))
        {
            state.PresentationRevision = rev;
        }

        ReadDynamicObjects(json, state.DynamicObjects, context);
        ReadAttachedObjects(json, state.AttachedObjects, context);
        if (json.TryGetProperty("next_object_seq", out JsonElement seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt32(out int seq) && seq >= 0)
        {
            state.NextDynamicObjectSeq = seq;
        }
        ReadConditionMap(json, "tile_conditions", state.TileConditions, rules, context);
        ReadConditionMap(json, "body_conditions", state.BodyConditions, rules, context);
        ReadKeys(json, "pressed_triggers", rules, state.PressedTriggers, context);
        ReadKeys(json, "opened_cells", rules, state.OpenedCells, context);
        ReadKeys(json, "closed_cells", rules, state.ClosedCells, context);
        ReadKeys(json, "broken_props", rules, state.BrokenProps, context);
        ReadTileOverrides(json, state.TileOverrides, rules, context);
        ReadKeys(json, "explored_cells", rules, state.ExploredCells, context);
        ReadFloorItems(json, state.FloorItems, rules, context);
        ReadLightingOverride(json, state, context);
        ReadVisionEffects(json, state, context);
        ReadRemoteView(json, state, rules, context);
        return state;
    }

    private static void WriteTileOverrides(Utf8JsonWriter writer, Dictionary<string, char> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("tile_overrides");
        foreach ((string key, char glyph) in overrides.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WriteString(key, glyph.ToString());
        }

        writer.WriteEndObject();
    }

    private static void ReadTileOverrides(JsonElement json, Dictionary<string, char> overrides, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("tile_overrides", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.tile_overrides", "tile_overrides must be an object.");
            return;
        }

        foreach (JsonProperty entry in element.EnumerateObject())
        {
            string? val = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() : null;
            if (string.IsNullOrEmpty(val) || val.Length != 1)
            {
                context.Dropped($"$.tile_overrides.{entry.Name}", "Tile override must be a single-character glyph.");
                continue;
            }

            int at = entry.Name.IndexOf('@');
            if (at <= 0 || rules.Find(DefinitionTypes.Area, entry.Name[..at], out _) is not Definition area
                || !rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
                || !tilemap.Tileset.Tiles.ContainsKey(val[0]))
            {
                context.Dropped($"$.tile_overrides.{entry.Name}", $"Tile override '{entry.Name}' -> '{val}' does not match a loaded area tileset glyph.");
                continue;
            }

            overrides[entry.Name] = val[0];
        }
    }

    private static void ReadLightingOverride(JsonElement json, FeatureState state, StateReadContext context)
    {
        if (!json.TryGetProperty("lighting_override", out JsonElement ov) || ov.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (ov.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.lighting_override", "lighting_override must be an object.");
            return;
        }

        string? name = ov.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        float? ambient = ov.TryGetProperty("ambient", out JsonElement a) && a.ValueKind == JsonValueKind.Number ? Math.Clamp((float)a.GetDouble(), 0f, 1f) : null;
        string? tint = ov.TryGetProperty("tint", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        bool darkness = ov.TryGetProperty("darkness", out JsonElement d) && d.ValueKind == JsonValueKind.True;
        int? radius = ov.TryGetProperty("light_radius", out JsonElement r) && r.ValueKind == JsonValueKind.Number ? Math.Max(0, r.GetInt32()) : null;
        float? sun = ov.TryGetProperty("sun", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? Math.Max(0f, (float)s.GetDouble()) : null;
        long? expiresStep = ov.TryGetProperty("expires_at_step", out JsonElement es) && es.ValueKind == JsonValueKind.Number ? es.GetInt64() : null;
        long? expiresMs = ov.TryGetProperty("expires_at_ms", out JsonElement em) && em.ValueKind == JsonValueKind.Number ? em.GetInt64() : null;
        state.LightingOverride = new GlobalLightingOverride(name, ambient, tint, darkness, radius, sun, expiresStep, expiresMs);
    }

    private static void WriteTrap(Utf8JsonWriter writer, WorldTrapState trap)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("armed", trap.Armed);
        writer.WriteBoolean("detected", trap.Detected);
        if (trap.Damage is not null)
        {
            writer.WriteString("damage", trap.Damage);
        }

        if (trap.Track is not null)
        {
            writer.WriteString("track", trap.Track);
        }

        if (trap.Text is not null)
        {
            writer.WriteString("text", trap.Text);
        }

        if (trap.DisarmDc is int dc)
        {
            writer.WriteNumber("disarm_dc", dc);
        }

        writer.WriteEndObject();
    }

    private static WorldTrapState? ReadTrap(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool armed = element.TryGetProperty("armed", out JsonElement a) && a.ValueKind == JsonValueKind.True;
        bool detected = element.TryGetProperty("detected", out JsonElement d) && d.ValueKind == JsonValueKind.True;
        string? damage = element.TryGetProperty("damage", out JsonElement dmg) && dmg.ValueKind == JsonValueKind.String ? dmg.GetString() : null;
        string? track = element.TryGetProperty("track", out JsonElement tr) && tr.ValueKind == JsonValueKind.String ? tr.GetString() : null;
        string? text = element.TryGetProperty("text", out JsonElement tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null;
        int? dc = element.TryGetProperty("disarm_dc", out JsonElement dcEl) && dcEl.ValueKind == JsonValueKind.Number ? dcEl.GetInt32() : null;
        return new WorldTrapState(armed, detected, damage, track, text, dc);
    }

    private static void WriteDoorTraps(Utf8JsonWriter writer, Dictionary<string, WorldTrapState> traps)
    {
        if (traps.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("door_traps");
        foreach ((string key, WorldTrapState trap) in traps.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(key);
            WriteTrap(writer, trap);
        }

        writer.WriteEndObject();
    }

    private static void ReadDoorTraps(JsonElement json, Dictionary<string, WorldTrapState> traps, StateReadContext context)
    {
        if (!json.TryGetProperty("door_traps", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.door_traps", "door_traps must be an object.");
            return;
        }

        foreach (JsonProperty entry in element.EnumerateObject())
        {
            if (ReadTrap(entry.Value) is WorldTrapState trap)
            {
                traps[entry.Name] = trap;
            }
        }
    }

    private static void WriteObjectStates(Utf8JsonWriter writer, Dictionary<string, WorldObjectState> states)
    {
        if (states.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("object_states");
        foreach ((string key, WorldObjectState obj) in states.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(key);
            writer.WriteStartObject();
            if (obj.Locked is bool locked)
            {
                writer.WriteBoolean("locked", locked);
            }

            if (obj.Lit is bool lit)
            {
                writer.WriteBoolean("lit", lit);
            }

            if (obj.Hidden is bool hidden)
            {
                writer.WriteBoolean("hidden", hidden);
            }

            if (obj.Removed)
            {
                writer.WriteBoolean("removed", true);
            }

            if (obj.X is int x)
            {
                writer.WriteNumber("x", x);
            }

            if (obj.Y is int y)
            {
                writer.WriteNumber("y", y);
            }

            if (obj.Trap is WorldTrapState trap)
            {
                writer.WritePropertyName("trap");
                WriteTrap(writer, trap);
            }

            if (obj.Owner is string objOwner)
            {
                writer.WriteString("owner", objOwner);
            }

            if (obj.Contents is List<Characters.ItemCopy> contents)
            {
                writer.WriteStartArray("contents");
                foreach (Characters.ItemCopy copy in contents)
                {
                    Characters.CharacterFile.WriteItemCopy(writer, copy);
                }

                writer.WriteEndArray();
            }

            if (obj.Balances is Dictionary<string, decimal> balances)
            {
                writer.WriteStartObject("balances");
                foreach ((string currency, decimal amount) in balances.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    writer.WriteNumber(currency, amount);
                }

                writer.WriteEndObject();
            }

            if (obj.Values.Count > 0)
            {
                writer.WriteStartObject("values");
                foreach ((string k, string v) in obj.Values.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(k, v);
                }

                writer.WriteEndObject();
            }

            if (obj.TransformedTo is string transformedTo)
            {
                writer.WriteString("transformed_to", transformedTo);
            }

            if (obj.Blocking is bool blocking)
            {
                writer.WriteBoolean("blocking", blocking);
            }

            if (obj.Movable is bool movable)
            {
                writer.WriteBoolean("movable", movable);
            }

            if (obj.Kind is string kind)
            {
                writer.WriteString("kind", kind);
            }

            if (obj.Name is string name)
            {
                writer.WriteString("name", name);
            }

            if (obj.Sprite is string sprite)
            {
                writer.WriteString("sprite", sprite);
            }

            if (obj.AddedTags.Count > 0)
            {
                writer.WriteStartArray("added_tags");
                foreach (string tag in obj.AddedTags)
                {
                    writer.WriteStringValue(tag);
                }

                writer.WriteEndArray();
            }

            if (obj.RemovedTags.Count > 0)
            {
                writer.WriteStartArray("removed_tags");
                foreach (string tag in obj.RemovedTags)
                {
                    writer.WriteStringValue(tag);
                }

                writer.WriteEndArray();
            }

            obj.ActiveConditions.WriteFields(writer, omitWhenEmpty: true);

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteDynamicObjects(Utf8JsonWriter writer, Dictionary<string, DynamicWorldObject> objects)
    {
        if (objects.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("dynamic_objects");
        foreach ((string key, DynamicWorldObject obj) in objects.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(key);
            writer.WriteStartObject();
            writer.WriteString("area", obj.AreaId);
            writer.WriteString("id", obj.Id);
            writer.WriteString("kind", obj.Kind);
            writer.WriteString("name", obj.Name);
            writer.WriteNumber("x", obj.X);
            writer.WriteNumber("y", obj.Y);
            if (obj.Width != 1)
            {
                writer.WriteNumber("width", obj.Width);
            }

            if (obj.Height != 1)
            {
                writer.WriteNumber("height", obj.Height);
            }

            writer.WriteBoolean("blocking", obj.Blocking);
            if (!obj.Movable)
            {
                writer.WriteBoolean("movable", false);
            }

            if (obj.Sprite is not null)
            {
                writer.WriteString("sprite", obj.Sprite);
            }

            if (obj.Tags.Count > 0)
            {
                writer.WriteStartArray("tags");
                foreach (string tag in obj.Tags)
                {
                    writer.WriteStringValue(tag);
                }

                writer.WriteEndArray();
            }

            if (obj.Values.Count > 0)
            {
                writer.WriteStartObject("values");
                foreach ((string k, string v) in obj.Values.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(k, v);
                }

                writer.WriteEndObject();
            }

            if (obj.Behaviors.Count > 0)
            {
                writer.WritePropertyName("behaviors");
                BehaviorAttachments.Write(writer, obj.Behaviors);
            }

            if (obj.PromotedFrom is not null)
            {
                writer.WriteString("promoted_from", obj.PromotedFrom);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadDynamicObjects(JsonElement json, Dictionary<string, DynamicWorldObject> objects, StateReadContext context)
    {
        if (!json.TryGetProperty("dynamic_objects", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty entry in element.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object
                || !entry.Value.TryGetProperty("area", out JsonElement areaEl) || areaEl.ValueKind != JsonValueKind.String
                || !entry.Value.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String
                || !entry.Value.TryGetProperty("x", out JsonElement xEl) || !xEl.TryGetInt32(out int x)
                || !entry.Value.TryGetProperty("y", out JsonElement yEl) || !yEl.TryGetInt32(out int y))
            {
                continue;
            }

            string id = idEl.GetString()!;
            string kind = entry.Value.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString()! : id;
            string name = entry.Value.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString()! : kind;
            DynamicWorldObject obj = new()
            {
                AreaId = areaEl.GetString()!,
                Id = id,
                Kind = kind,
                Name = name,
                X = x,
                Y = y,
                Width = entry.Value.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int w) && w >= 1 ? w : 1,
                Height = entry.Value.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int h) && h >= 1 ? h : 1,
                Blocking = !entry.Value.TryGetProperty("blocking", out JsonElement bEl) || bEl.ValueKind != JsonValueKind.False,
                Movable = !entry.Value.TryGetProperty("movable", out JsonElement mEl) || mEl.ValueKind != JsonValueKind.False,
                Sprite = entry.Value.TryGetProperty("sprite", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null,
                PromotedFrom = entry.Value.TryGetProperty("promoted_from", out JsonElement pfEl) && pfEl.ValueKind == JsonValueKind.String ? pfEl.GetString() : null,
            };
            if (entry.Value.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    {
                        obj.Tags.Add(t.GetString()!);
                    }
                }
            }

            if (entry.Value.TryGetProperty("values", out JsonElement valsEl) && valsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty kv in valsEl.EnumerateObject())
                {
                    if (kv.Value.ValueKind == JsonValueKind.String)
                    {
                        obj.Values[kv.Name] = kv.Value.GetString()!;
                    }
                }
            }

            if (entry.Value.TryGetProperty("behaviors", out JsonElement behaviorsEl))
            {
                ScriptSet? scripts = context.Definitions.Scripts;
                obj.Behaviors.AddRange(BehaviorAttachments.Read(
                    behaviorsEl,
                    $"$.dynamic_objects.{entry.Name}.behaviors",
                    ScriptBehavior.BoardObjectOwner,
                    id => scripts?.FindBehavior(id),
                    visible: null,
                    (at, message) => context.Dropped(at, $"{message} The attachment is dropped.")));
            }

            objects[entry.Name] = obj;
        }
    }

    private static void WriteAttachedObjects(Utf8JsonWriter writer, List<AttachedBoardObject> attached)
    {
        if (attached.Count == 0)
        {
            return;
        }

        writer.WriteStartArray("attached_objects");
        foreach (AttachedBoardObject item in attached)
        {
            writer.WriteStartObject();
            writer.WriteString("area", item.AreaId);
            writer.WriteString("id", item.Id);
            writer.WriteNumber("dx", item.Dx);
            writer.WriteNumber("dy", item.Dy);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void ReadAttachedObjects(JsonElement json, List<AttachedBoardObject> attached, StateReadContext context)
    {
        if (!json.TryGetProperty("attached_objects", out JsonElement element) || element.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("area", out JsonElement areaEl) || areaEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("dx", out JsonElement dxEl) || !dxEl.TryGetInt32(out int dx)
                || !item.TryGetProperty("dy", out JsonElement dyEl) || !dyEl.TryGetInt32(out int dy))
            {
                continue;
            }

            attached.Add(new AttachedBoardObject
            {
                AreaId = areaEl.GetString()!,
                Id = idEl.GetString()!,
                Dx = dx,
                Dy = dy,
            });
        }
    }

    private static void ReadObjectStates(JsonElement json, Dictionary<string, WorldObjectState> states, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("object_states", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.object_states", "object_states must be an object.");
            return;
        }

        foreach (JsonProperty entry in element.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            WorldObjectState obj = new();
            if (entry.Value.TryGetProperty("locked", out JsonElement l) && l.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                obj.Locked = l.GetBoolean();
            }

            if (entry.Value.TryGetProperty("lit", out JsonElement lit) && lit.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                obj.Lit = lit.GetBoolean();
            }

            if (entry.Value.TryGetProperty("hidden", out JsonElement h) && h.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                obj.Hidden = h.GetBoolean();
            }

            if (entry.Value.TryGetProperty("removed", out JsonElement rem) && rem.ValueKind == JsonValueKind.True)
            {
                obj.Removed = true;
            }

            if (entry.Value.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.Number)
            {
                obj.X = xEl.GetInt32();
            }

            if (entry.Value.TryGetProperty("y", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number)
            {
                obj.Y = yEl.GetInt32();
            }

            if (entry.Value.TryGetProperty("trap", out JsonElement tEl))
            {
                obj.Trap = ReadTrap(tEl);
            }

            if (entry.Value.TryGetProperty("owner", out JsonElement ownerEl) && ownerEl.ValueKind == JsonValueKind.String)
            {
                obj.Owner = ownerEl.GetString();
            }

            if (entry.Value.TryGetProperty("contents", out JsonElement contentsEl) && contentsEl.ValueKind == JsonValueKind.Array)
            {
                List<Characters.ItemCopy> contents = [];
                int idx = 0;
                foreach (JsonElement itemEl in contentsEl.EnumerateArray())
                {
                    Characters.ItemCopy? copy = Characters.CharacterFile.ReadItemCopy(
                        itemEl,
                        $"$.object_states.{entry.Name}.contents[{idx}]",
                        rules,
                        context.Dropped,
                        context.Dropped);
                    if (copy is not null)
                    {
                        contents.Add(copy);
                    }

                    idx++;
                }

                obj.Contents = contents;
            }

            if (entry.Value.TryGetProperty("balances", out JsonElement balances) && balances.ValueKind == JsonValueKind.Object)
            {
                obj.Balances = [];
                foreach (JsonProperty money in balances.EnumerateObject())
                {
                    string at = $"$.object_states.{entry.Name}.balances.{money.Name}";
                    if (!rules.Currencies.ContainsKey(money.Name))
                    {
                        context.Dropped(at, $"'{money.Name}' is no longer a currency.");
                    }
                    else if (money.Value.ValueKind != JsonValueKind.Number || !money.Value.TryGetDecimal(out decimal amount))
                    {
                        context.Dropped(at, "An amount of money must be a number.");
                    }
                    else
                    {
                        obj.Balances[money.Name] = amount;
                    }
                }
            }

            if (entry.Value.TryGetProperty("values", out JsonElement vals) && vals.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty kv in vals.EnumerateObject())
                {
                    if (kv.Value.ValueKind == JsonValueKind.String)
                    {
                        obj.Values[kv.Name] = kv.Value.GetString()!;
                    }
                }
            }

            if (entry.Value.TryGetProperty("transformed_to", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.String)
            {
                obj.TransformedTo = trEl.GetString();
            }

            if (entry.Value.TryGetProperty("blocking", out JsonElement blkEl) && blkEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                obj.Blocking = blkEl.GetBoolean();
            }

            if (entry.Value.TryGetProperty("movable", out JsonElement movEl) && movEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                obj.Movable = movEl.GetBoolean();
            }

            if (entry.Value.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String)
            {
                obj.Kind = kindEl.GetString();
            }

            if (entry.Value.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
            {
                obj.Name = nameEl.GetString();
            }

            if (entry.Value.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String)
            {
                obj.Sprite = sprEl.GetString();
            }

            if (entry.Value.TryGetProperty("added_tags", out JsonElement addTagsEl) && addTagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement tag in addTagsEl.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tag.GetString()))
                    {
                        obj.AddedTags.Add(tag.GetString()!);
                    }
                }
            }

            if (entry.Value.TryGetProperty("removed_tags", out JsonElement remTagsEl) && remTagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement tag in remTagsEl.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tag.GetString()))
                    {
                        obj.RemovedTags.Add(tag.GetString()!);
                    }
                }
            }

            if (entry.Value.TryGetProperty("conditions", out _))
            {
                obj.ActiveConditions.ReadFields(entry.Value, $"$.object_states.{entry.Name}", rules, context.Dropped, context.Dropped);
            }

            states[entry.Name] = obj;
        }
    }

    private static void WriteConditionMap(Utf8JsonWriter writer, string name, Dictionary<string, Conditions.ConditionSet> map)
    {
        List<KeyValuePair<string, Conditions.ConditionSet>> nonEmpty = map
            .Where(e => e.Value.Count > 0)
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        if (nonEmpty.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((string key, Conditions.ConditionSet set) in nonEmpty)
        {
            writer.WritePropertyName(key);
            writer.WriteStartObject();
            set.WriteFields(writer, omitWhenEmpty: false);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadConditionMap(JsonElement json, string name, Dictionary<string, Conditions.ConditionSet> map, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            context.Dropped($"$.{name}", $"{name} must be an object.");
            return;
        }

        foreach (JsonProperty entry in element.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            Conditions.ConditionSet set = new();
            set.ReadFields(entry.Value, $"$.{name}.{entry.Name}", rules, context.Dropped, context.Dropped);
            if (set.Count > 0)
            {
                map[entry.Name] = set;
            }
        }
    }

    private static void WriteVisionEffects(Utf8JsonWriter writer, List<ActiveVisionEffect> effects)
    {
        if (effects.Count == 0)
        {
            return;
        }

        writer.WriteStartArray("vision_effects");
        foreach (ActiveVisionEffect effect in effects)
        {
            writer.WriteStartObject();
            writer.WriteString("kind", effect.Kind);
            if (effect.Radius is int r)
            {
                writer.WriteNumber("radius", r);
            }

            if (effect.ExpiresAtStep is long s)
            {
                writer.WriteNumber("expires_at_step", s);
            }

            if (effect.ExpiresAtMs is long ms)
            {
                writer.WriteNumber("expires_at_ms", ms);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void ReadVisionEffects(JsonElement json, FeatureState state, StateReadContext context)
    {
        if (!json.TryGetProperty("vision_effects", out JsonElement arr) || arr.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (arr.ValueKind != JsonValueKind.Array)
        {
            context.Dropped("$.vision_effects", "vision_effects must be an array.");
            return;
        }

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("kind", out JsonElement k) || k.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            int? radius = item.TryGetProperty("radius", out JsonElement r) && r.ValueKind == JsonValueKind.Number ? Math.Max(0, r.GetInt32()) : null;
            long? expStep = item.TryGetProperty("expires_at_step", out JsonElement es) && es.ValueKind == JsonValueKind.Number ? es.GetInt64() : null;
            long? expMs = item.TryGetProperty("expires_at_ms", out JsonElement em) && em.ValueKind == JsonValueKind.Number ? em.GetInt64() : null;
            state.VisionEffects.Add(new ActiveVisionEffect(k.GetString()!, radius, expStep, expMs));
        }
    }

    private static void WriteRemoteView(Utf8JsonWriter writer, RemoteViewState? remote)
    {
        if (remote is null)
        {
            return;
        }

        writer.WriteStartObject("remote_view");
        writer.WriteString("area", remote.AreaId);
        writer.WriteNumber("x", remote.X);
        writer.WriteNumber("y", remote.Y);
        writer.WriteString("facing", Facings.Name(remote.Facing));
        if (remote.MaxRange is int range)
        {
            writer.WriteNumber("max_range", range);
        }

        if (remote.ExpiresAtStep is long es)
        {
            writer.WriteNumber("expires_at_step", es);
        }

        if (remote.ExpiresAtMs is long em)
        {
            writer.WriteNumber("expires_at_ms", em);
        }

        if (remote.MovesLeft is int ml)
        {
            writer.WriteNumber("moves_left", ml);
        }

        writer.WriteEndObject();
    }

    private static void ReadRemoteView(JsonElement json, FeatureState state, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("remote_view", out JsonElement rv) || rv.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (rv.ValueKind != JsonValueKind.Object
            || !rv.TryGetProperty("area", out JsonElement areaEl) || areaEl.ValueKind != JsonValueKind.String
            || !rv.TryGetProperty("x", out JsonElement xEl) || xEl.ValueKind != JsonValueKind.Number
            || !rv.TryGetProperty("y", out JsonElement yEl) || yEl.ValueKind != JsonValueKind.Number)
        {
            context.Dropped("$.remote_view", "remote_view must have area, x, and y.");
            return;
        }

        string areaId = areaEl.GetString()!;
        if (rules.Find(DefinitionTypes.Area, areaId, out _) is null)
        {
            context.Dropped("$.remote_view.area", $"Unknown area '{areaId}'.");
            return;
        }

        Facing facing = rv.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String && Facings.TryParse(fEl.GetString()!, out Facing parsed)
            ? parsed
            : Facing.North;
        int? maxRange = rv.TryGetProperty("max_range", out JsonElement mr) && mr.ValueKind == JsonValueKind.Number ? mr.GetInt32() : null;
        long? expStep = rv.TryGetProperty("expires_at_step", out JsonElement es) && es.ValueKind == JsonValueKind.Number ? es.GetInt64() : null;
        long? expMs = rv.TryGetProperty("expires_at_ms", out JsonElement em) && em.ValueKind == JsonValueKind.Number ? em.GetInt64() : null;
        int? movesLeft = rv.TryGetProperty("moves_left", out JsonElement ml) && ml.ValueKind == JsonValueKind.Number ? ml.GetInt32() : null;
        state.RemoteView = new RemoteViewState(areaId, xEl.GetInt32(), yEl.GetInt32(), facing, maxRange, expStep, expMs, movesLeft);
    }

    private static void WriteEdgeOverrides(Utf8JsonWriter writer, Dictionary<string, Edge> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("edge_overrides");
        foreach ((string key, Edge edge) in overrides.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WriteString(key, EdgeNames.Name(edge));
        }

        writer.WriteEndObject();
    }

    private static void ReadEdgeOverrides(JsonElement json, Dictionary<string, Edge> destination, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("edge_overrides", out JsonElement entries))
        {
            return;
        }

        if (entries.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.edge_overrides", "edge_overrides must be an object mapping canonical edge keys to edge names.");
            return;
        }

        foreach (JsonProperty entry in entries.EnumerateObject())
        {
            string at = $"$.edge_overrides.{entry.Name}";
            string key = entry.Name;
            int separator = key.IndexOf('|');
            if (separator <= 0 || separator == key.Length - 1 || key.IndexOf('|', separator + 1) >= 0
                || !AreaEdge.TryParse(key[(separator + 1)..], out AreaEdge parsed))
            {
                context.Dropped(at, "An edge_overrides key must be '<area qualified ID>|<x>,<y>,<facing>'; facing is north, east, south or west.");
                continue;
            }

            if (entry.Value.ValueKind != JsonValueKind.String || !EdgeNames.TryParse(entry.Value.GetString(), out Edge edgeValue))
            {
                context.Dropped(at, $"edge_overrides value must be one of: {string.Join(", ", EdgeNames.Names)}.");
                continue;
            }

            if (rules.Find(DefinitionTypes.Area, key[..separator], out string? problem) is not Definition area)
            {
                context.Dropped(at, problem!);
                continue;
            }

            AreaMap map = AutoTiler.MapOf(rules, area);
            AreaEdge canonical = parsed.Canonical;
            if (!map.ContainsEdge(canonical.X, canonical.Y, canonical.Facing))
            {
                context.Dropped(at, $"{canonical.Key} is outside {area.QualifiedId}.");
                continue;
            }

            destination[$"{area.QualifiedId}|{canonical.Key}"] = edgeValue;
        }
    }

    private static void WriteKeys(Utf8JsonWriter writer, string name, HashSet<string> keys)
    {
        if (keys.Count == 0)
        {
            return;
        }

        writer.WriteStartArray(name);
        foreach (string key in keys.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(key);
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// Reads keys of the form "module:area@...": a cell's "x,y" or a plate's
    /// "trigger:index". A key whose area the modules no longer have is
    /// dropped with a warning.
    /// </summary>
    private static void ReadKeys(JsonElement json, string field, RuleSet rules, HashSet<string> destination, StateReadContext context)
    {
        if (!json.TryGetProperty(field, out JsonElement entries))
        {
            return;
        }

        if (entries.ValueKind != JsonValueKind.Array)
        {
            context.Dropped($"$.{field}", $"{field} must be an array of keys.");
            return;
        }

        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string at = $"$.{field}[{index}]";
            index++;
            string? key = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
            int separator = key?.IndexOf('@') ?? -1;
            if (key is null || separator <= 0 || separator == key.Length - 1)
            {
                context.Dropped(at, $"A {field} key must be '<area qualified ID>@<place in the area>', such as \"tale:hall@1,2\".");
                continue;
            }

            if (rules.Find(DefinitionTypes.Area, key[..separator], out string? problem) is null)
            {
                context.Dropped(at, problem!);
                continue;
            }

            destination.Add(key);
        }
    }

    private static void ReadEdges(JsonElement json, string field, Edge expected, HashSet<string> destination, RuleSet rules, StateReadContext context, HashSet<string>? discoveredSecrets = null)
    {
        if (!json.TryGetProperty(field, out JsonElement entries))
        {
            return;
        }

        if (entries.ValueKind != JsonValueKind.Array)
        {
            context.Dropped($"$.{field}", $"{field} must be an array of area edge keys such as \"tale:hall|1,0,west\".");
            return;
        }

        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string at = $"$.{field}[{index}]";
            index++;
            string? key = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
            int separator = key?.IndexOf('|') ?? -1;
            if (key is null || separator <= 0 || separator == key.Length - 1 || key.IndexOf('|', separator + 1) >= 0
                || !AreaEdge.TryParse(key[(separator + 1)..], out AreaEdge parsed))
            {
                context.Dropped(at, $"A {field} key must be '<area qualified ID>|<x>,<y>,<facing>'; facing is north, east, south or west.");
                continue;
            }

            if (rules.Find(DefinitionTypes.Area, key[..separator], out string? problem) is not Definition area)
            {
                context.Dropped(at, problem!);
                continue;
            }

            AreaMap map = AutoTiler.MapOf(rules, area);
            AreaEdge edge = parsed.Canonical;
            string canonicalKey = $"{area.QualifiedId}|{edge.Key}";
            bool matches = map.ContainsEdge(edge.X, edge.Y, edge.Facing)
                && (map.EdgeOf(edge.X, edge.Y, edge.Facing) == expected
                    || (discoveredSecrets is not null
                        && map.EdgeOf(edge.X, edge.Y, edge.Facing) == Edge.Secret
                        && discoveredSecrets.Contains(canonicalKey)));
            if (!matches)
            {
                string kind = expected switch
                {
                    Edge.Secret => "a secret door",
                    Edge.Illusory => "an illusory wall",
                    _ => "a door",
                };
                context.Dropped(at, $"{edge.Key} is no longer {kind} in {area.QualifiedId}.");
                continue;
            }

            destination.Add(canonicalKey);
        }
    }

    private static void ReadFloorItems(JsonElement json, List<FloorItem> destination, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("floor_items", out JsonElement entries))
        {
            return;
        }

        if (entries.ValueKind != JsonValueKind.Array)
        {
            context.Dropped("$.floor_items", "floor_items must be an array of floor item stacks.");
            return;
        }

        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string at = $"$.floor_items[{index}]";
            index++;
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("area", out JsonElement areaJson) || areaJson.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("item", out JsonElement itemJson)
                || !entry.TryGetProperty("x", out JsonElement xJson) || xJson.ValueKind != JsonValueKind.Number || !xJson.TryGetInt32(out int x)
                || !entry.TryGetProperty("y", out JsonElement yJson) || yJson.ValueKind != JsonValueKind.Number || !yJson.TryGetInt32(out int y)
                || !entry.TryGetProperty("count", out JsonElement countJson) || countJson.ValueKind != JsonValueKind.Number || !countJson.TryGetInt32(out int count) || count < 1)
            {
                context.Dropped(at, "A floor item stack must be { \"area\", \"x\", \"y\", \"item\", \"count\" } with whole-number cells and a count of at least 1.");
                continue;
            }

            if (rules.Find(DefinitionTypes.Area, areaJson.GetString()!, out string? problem) is not Definition area)
            {
                context.Dropped($"{at}.area", problem!);
                continue;
            }

            bool dropped = false;
            void Drop(string path, string message)
            {
                dropped = true;
                context.Dropped(path, message);
            }

            if (CharacterFile.ReadItemCopy(itemJson, $"{at}.item", rules, Drop, Drop) is ItemCopy copy && !dropped)
            {
                FloorItem item = new() { Area = area, X = x, Y = y, Copy = copy, Count = count };
                if (entry.TryGetProperty("world_pos", out JsonElement wpEl) && wpEl.ValueKind == JsonValueKind.Array && wpEl.GetArrayLength() == 3)
                {
                    item.WorldX = wpEl[0].GetDouble();
                    item.WorldY = wpEl[1].GetDouble();
                    item.WorldZ = wpEl[2].GetDouble();
                }

                destination.Add(item);
            }
        }
    }

    private static void WriteObjectTransforms(Utf8JsonWriter writer, Dictionary<string, WorldTransformOverride> transforms)
    {
        if (transforms.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("object_transforms");
        foreach ((string key, WorldTransformOverride tr) in transforms.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(key);
            if (tr.PosX is double px && tr.PosY is double py && tr.PosZ is double pz)
            {
                writer.WriteStartArray("position");
                writer.WriteNumberValue(px);
                writer.WriteNumberValue(py);
                writer.WriteNumberValue(pz);
                writer.WriteEndArray();
            }

            if (tr.RotPitch is double rp && tr.RotYaw is double ry && tr.RotRoll is double rr)
            {
                writer.WriteStartArray("rotation");
                writer.WriteNumberValue(rp);
                writer.WriteNumberValue(ry);
                writer.WriteNumberValue(rr);
                writer.WriteEndArray();
            }

            if (tr.ScaleX is double sx && tr.ScaleY is double sy && tr.ScaleZ is double sz)
            {
                writer.WriteStartArray("scale");
                writer.WriteNumberValue(sx);
                writer.WriteNumberValue(sy);
                writer.WriteNumberValue(sz);
                writer.WriteEndArray();
            }

            writer.WriteBoolean("relative", tr.Relative);
            writer.WriteNumber("duration", tr.Duration);
            writer.WriteString("easing", tr.Easing);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadObjectTransforms(JsonElement json, Dictionary<string, WorldTransformOverride> transforms, StateReadContext context)
    {
        if (!json.TryGetProperty("object_transforms", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            WorldTransformOverride tr = new();
            if (prop.Value.TryGetProperty("position", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Array && pEl.GetArrayLength() == 3)
            {
                tr.PosX = pEl[0].GetDouble();
                tr.PosY = pEl[1].GetDouble();
                tr.PosZ = pEl[2].GetDouble();
            }

            if (prop.Value.TryGetProperty("rotation", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Array && rEl.GetArrayLength() == 3)
            {
                tr.RotPitch = rEl[0].GetDouble();
                tr.RotYaw = rEl[1].GetDouble();
                tr.RotRoll = rEl[2].GetDouble();
            }

            if (prop.Value.TryGetProperty("scale", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Array && sEl.GetArrayLength() == 3)
            {
                tr.ScaleX = sEl[0].GetDouble();
                tr.ScaleY = sEl[1].GetDouble();
                tr.ScaleZ = sEl[2].GetDouble();
            }

            if (prop.Value.TryGetProperty("relative", out JsonElement relEl) && relEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                tr.Relative = relEl.GetBoolean();
            }

            if (prop.Value.TryGetProperty("duration", out JsonElement durEl) && durEl.ValueKind == JsonValueKind.Number)
            {
                tr.Duration = Math.Max(0.0, durEl.GetDouble());
            }

            if (prop.Value.TryGetProperty("easing", out JsonElement easeEl) && easeEl.ValueKind == JsonValueKind.String)
            {
                tr.Easing = easeEl.GetString()!;
            }

            transforms[prop.Name] = tr;
        }
    }

    private static void WriteDoorSurfaces(Utf8JsonWriter writer, Dictionary<string, DoorSurfaceOverride> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("door_surfaces");
        foreach ((string key, DoorSurfaceOverride entry) in overrides.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(key);
            if (entry.Surface is not null)
            {
                writer.WriteString("surface", entry.Surface);
            }

            if (entry.JambSurface is not null)
            {
                writer.WriteString("jamb_surface", entry.JambSurface);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadDoorSurfaces(JsonElement json, Dictionary<string, DoorSurfaceOverride> overrides)
    {
        if (!json.TryGetProperty("door_surfaces", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            DoorSurfaceOverride entry = new();
            if (prop.Value.TryGetProperty("surface", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String)
            {
                entry.Surface = sEl.GetString();
            }

            if (prop.Value.TryGetProperty("jamb_surface", out JsonElement jEl) && jEl.ValueKind == JsonValueKind.String)
            {
                entry.JambSurface = jEl.GetString();
            }

            if (entry.Surface is not null || entry.JambSurface is not null)
            {
                overrides[prop.Name] = entry;
            }
        }
    }

    private static void WriteVoxelPieces(Utf8JsonWriter writer, Dictionary<string, Dictionary<string, string?>> areas)
    {
        if (areas.Values.All(pieces => pieces.Count == 0))
        {
            return;
        }

        writer.WriteStartObject("voxel_pieces");
        foreach ((string area, Dictionary<string, string?> pieces) in areas.Where(entry => entry.Value.Count > 0).OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(area);
            foreach ((string id, string? piece) in pieces.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteString(id, piece);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads what wall pieces show. One that its area or its kit no longer has is dropped with a warning.</summary>
    private static void ReadVoxelPieces(JsonElement json, Dictionary<string, Dictionary<string, string?>> areas, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("voxel_pieces", out JsonElement written))
        {
            return;
        }

        if (written.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$.voxel_pieces", "voxel_pieces must be an object of areas.");
            return;
        }

        foreach (JsonProperty entry in written.EnumerateObject())
        {
            string path = $"$.voxel_pieces['{entry.Name}']";
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                context.Dropped(path, "An area's voxel_pieces must be an object of the pieces its places show.");
                continue;
            }

            if (rules.Find(DefinitionTypes.Area, entry.Name, out string? problem) is not Definition area)
            {
                context.Dropped(path, problem!);
                continue;
            }

            foreach (JsonProperty shown in entry.Value.EnumerateObject())
            {
                if (shown.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    context.Dropped($"{path}['{shown.Name}']", "A place shows a piece of its kit, by name, or null for none.");
                    continue;
                }

                string? piece = shown.Value.GetString();
                if (VoxelKitDomain.ProblemWithPiece(rules, area, shown.Name, piece) is string wrong)
                {
                    context.Dropped($"{path}['{shown.Name}']", wrong);
                    continue;
                }

                if (!areas.TryGetValue(area.QualifiedId, out Dictionary<string, string?>? pieces))
                {
                    areas[area.QualifiedId] = pieces = new(StringComparer.Ordinal);
                }

                pieces[shown.Name] = piece;
            }
        }
    }

    private static readonly string[] AtmosphereBlocks = ["fog", "bloom", "wind", "precipitation"];

    private static void WriteVoxelCarves(Utf8JsonWriter writer, List<VoxelCarve> carves)
    {
        if (carves.Count == 0)
        {
            return;
        }

        writer.WritePropertyName("voxel_carves");
        writer.WriteStartArray();
        foreach (VoxelCarve carve in carves)
        {
            writer.WriteStartObject();
            writer.WriteString("area", carve.Area);
            writer.WriteNumber("x", carve.X);
            writer.WriteNumber("y", carve.Y);
            writer.WriteNumber("z", carve.Z);
            writer.WriteNumber("radius", carve.Radius);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void ReadVoxelCarves(JsonElement json, List<VoxelCarve> carves, RuleSet rules)
    {
        if (!json.TryGetProperty("voxel_carves", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("area", out JsonElement areaEl) || areaEl.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("x", out JsonElement xEl) || xEl.ValueKind != JsonValueKind.Number
                || !item.TryGetProperty("y", out JsonElement yEl) || yEl.ValueKind != JsonValueKind.Number
                || !item.TryGetProperty("z", out JsonElement zEl) || zEl.ValueKind != JsonValueKind.Number
                || !item.TryGetProperty("radius", out JsonElement rEl) || rEl.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            string areaId = areaEl.GetString()!;
            if (rules.Find(DefinitionTypes.Area, areaId, out _) is null)
            {
                continue;
            }

            double x = xEl.GetDouble();
            double y = yEl.GetDouble();
            double z = zEl.GetDouble();
            double radius = rEl.GetDouble();
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) || !double.IsFinite(radius) || radius <= 0)
            {
                continue;
            }

            carves.Add(new VoxelCarve(areaId, x, y, z, radius));
        }
    }

    private static void WriteVoxelDensityBrushes(Utf8JsonWriter writer, Dictionary<string, List<VoxelDensityBrush>> brushesByArea)
    {
        if (brushesByArea.Count == 0)
        {
            return;
        }

        writer.WritePropertyName("voxel_density_brushes");
        writer.WriteStartObject();
        foreach ((string areaId, List<VoxelDensityBrush> brushes) in brushesByArea.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (brushes.Count == 0)
            {
                continue;
            }

            writer.WritePropertyName(areaId);
            writer.WriteStartArray();
            foreach (VoxelDensityBrush brush in brushes)
            {
                writer.WriteStartObject();
                writer.WriteString("shape", brush.Shape);
                writer.WriteString("op", brush.Operation);
                if (string.Equals(brush.Shape, "box", StringComparison.Ordinal))
                {
                    writer.WriteStartArray("min");
                    writer.WriteNumberValue(brush.MinX);
                    writer.WriteNumberValue(brush.MinY);
                    writer.WriteNumberValue(brush.MinZ);
                    writer.WriteEndArray();
                    writer.WriteStartArray("max");
                    writer.WriteNumberValue(brush.MaxX);
                    writer.WriteNumberValue(brush.MaxY);
                    writer.WriteNumberValue(brush.MaxZ);
                    writer.WriteEndArray();
                }
                else
                {
                    writer.WriteStartArray("center");
                    writer.WriteNumberValue(brush.CenterX);
                    writer.WriteNumberValue(brush.CenterY);
                    writer.WriteNumberValue(brush.CenterZ);
                    writer.WriteEndArray();
                    writer.WriteNumber("radius", brush.Radius);
                }

                if (brush.Surface is not null)
                {
                    writer.WriteString("surface", brush.Surface);
                }

                if (Math.Abs(brush.Strength - 1.0) > 1e-6)
                {
                    writer.WriteNumber("strength", brush.Strength);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void ReadVoxelDensityBrushes(JsonElement json, Dictionary<string, List<VoxelDensityBrush>> brushesByArea)
    {
        if (!json.TryGetProperty("voxel_density_brushes", out JsonElement root) || root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty areaProp in root.EnumerateObject())
        {
            if (areaProp.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            List<VoxelDensityBrush> list = [];
            foreach (JsonElement item in areaProp.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("shape", out JsonElement shapeEl) || shapeEl.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("op", out JsonElement opEl) || opEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string shape = shapeEl.GetString()!;
                string op = opEl.GetString()!;
                string? surface = item.TryGetProperty("surface", out JsonElement surfEl) && surfEl.ValueKind == JsonValueKind.String
                    ? surfEl.GetString()
                    : null;
                double strength = item.TryGetProperty("strength", out JsonElement strEl) && strEl.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(strEl.GetDouble(), 0.001, 1.0)
                    : 1.0;

                if (string.Equals(shape, "box", StringComparison.Ordinal)
                    && item.TryGetProperty("min", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Array && minEl.GetArrayLength() == 3
                    && item.TryGetProperty("max", out JsonElement maxEl) && maxEl.ValueKind == JsonValueKind.Array && maxEl.GetArrayLength() == 3)
                {
                    list.Add(new VoxelDensityBrush(
                        "box",
                        op,
                        0,
                        0,
                        0,
                        0,
                        minEl[0].GetDouble(),
                        minEl[1].GetDouble(),
                        minEl[2].GetDouble(),
                        maxEl[0].GetDouble(),
                        maxEl[1].GetDouble(),
                        maxEl[2].GetDouble(),
                        surface,
                        strength));
                }
                else if (string.Equals(shape, "sphere", StringComparison.Ordinal)
                    && item.TryGetProperty("center", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array && cEl.GetArrayLength() == 3
                    && item.TryGetProperty("radius", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number && rEl.GetDouble() > 0)
                {
                    list.Add(new VoxelDensityBrush(
                        "sphere",
                        op,
                        cEl[0].GetDouble(),
                        cEl[1].GetDouble(),
                        cEl[2].GetDouble(),
                        rEl.GetDouble(),
                        0,
                        0,
                        0,
                        0,
                        0,
                        0,
                        surface,
                        strength));
                }
            }

            if (list.Count > 0)
            {
                brushesByArea[areaProp.Name] = list;
            }
        }
    }

    private static void WriteFigureHiddenParts(Utf8JsonWriter writer, Dictionary<string, SortedSet<string>> hiddenParts)
    {
        if (hiddenParts.Count == 0)
        {
            return;
        }

        writer.WritePropertyName("figure_hidden_parts");
        writer.WriteStartObject();
        foreach ((string key, SortedSet<string> parts) in hiddenParts.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (parts.Count == 0)
            {
                continue;
            }

            writer.WritePropertyName(key);
            writer.WriteStartArray();
            foreach (string part in parts)
            {
                writer.WriteStringValue(part);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void ReadFigureHiddenParts(JsonElement json, Dictionary<string, SortedSet<string>> hiddenParts)
    {
        if (!json.TryGetProperty("figure_hidden_parts", out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            SortedSet<string> set = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in prop.Value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    set.Add(item.GetString()!.Trim());
                }
            }

            if (set.Count > 0)
            {
                hiddenParts[prop.Name] = set;
            }
        }
    }

    private static void WriteFigureClipOverrides(Utf8JsonWriter writer, Dictionary<string, Dictionary<string, string>> clipOverrides)
    {
        if (clipOverrides.Count == 0)
        {
            return;
        }

        writer.WritePropertyName("figure_clip_overrides");
        writer.WriteStartObject();
        foreach ((string key, Dictionary<string, string> clips) in clipOverrides.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (clips.Count == 0)
            {
                continue;
            }

            writer.WritePropertyName(key);
            writer.WriteStartObject();
            foreach ((string clip, string replacement) in clips.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                writer.WriteString(clip, replacement);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WritePropAnimationElapsedMs(Utf8JsonWriter writer, Dictionary<string, double> propElapsedMs)
    {
        if (propElapsedMs.Count == 0)
        {
            return;
        }

        bool any = false;
        foreach ((string key, double ms) in propElapsedMs.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (double.IsFinite(ms) && ms > 0)
            {
                if (!any)
                {
                    writer.WritePropertyName("prop_animation_elapsed_ms");
                    writer.WriteStartObject();
                    any = true;
                }

                writer.WriteNumber(key, ms);
            }
        }

        if (any)
        {
            writer.WriteEndObject();
        }
    }

    private static void ReadPropAnimationElapsedMs(JsonElement json, Dictionary<string, double> propElapsedMs)
    {
        if (!json.TryGetProperty("prop_animation_elapsed_ms", out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number)
            {
                double ms = prop.Value.GetDouble();
                if (double.IsFinite(ms) && ms >= 0)
                {
                    propElapsedMs[prop.Name] = ms;
                }
            }
        }
    }

    private static void ReadFigureClipOverrides(JsonElement json, Dictionary<string, Dictionary<string, string>> clipOverrides)
    {
        if (!json.TryGetProperty("figure_clip_overrides", out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            Dictionary<string, string> map = new(StringComparer.Ordinal);
            foreach (JsonProperty clip in prop.Value.EnumerateObject())
            {
                if (clip.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(clip.Value.GetString()))
                {
                    map[clip.Name] = clip.Value.GetString()!.Trim();
                }
            }

            if (map.Count > 0)
            {
                clipOverrides[prop.Name] = map;
            }
        }
    }

    private static void WriteFigureRagdolls(Utf8JsonWriter writer, Dictionary<string, FigureRagdollState> ragdolls)
    {
        if (ragdolls.Count == 0)
        {
            return;
        }

        writer.WritePropertyName("figure_ragdolls");
        writer.WriteStartObject();
        foreach ((string key, FigureRagdollState r) in ragdolls.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(key);
            writer.WriteString("mode", r.Mode);
            writer.WriteNumber("blend", r.Blend);
            if (r.Stiffness is float st) writer.WriteNumber("stiffness", st);
            if (r.Damping is float dm) writer.WriteNumber("damping", dm);
            if (r.MaxTorque is float mt) writer.WriteNumber("max_torque", mt);
            if (!string.Equals(r.RootMode, "simulated", StringComparison.Ordinal)) writer.WriteString("root", r.RootMode);
            if (r.Preset is not null) writer.WriteString("preset", r.Preset);
            if (r.WindX is double wx && r.WindY is double wy && r.WindZ is double wz)
            {
                writer.WriteStartArray("wind");
                writer.WriteNumberValue(wx);
                writer.WriteNumberValue(wy);
                writer.WriteNumberValue(wz);
                writer.WriteEndArray();
                if (r.WindDrag is float wd) writer.WriteNumber("wind_drag", wd);
            }

            writer.WriteNumber("seq", r.Sequence);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadFigureRagdolls(JsonElement json, Dictionary<string, FigureRagdollState> ragdolls)
    {
        if (!json.TryGetProperty("figure_ragdolls", out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            JsonElement v = prop.Value;
            string mode = v.TryGetProperty("mode", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString()! : "limp";
            float blend = v.TryGetProperty("blend", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Number ? Math.Clamp(bEl.GetSingle(), 0f, 1f) : 1f;
            float? stiffness = v.TryGetProperty("stiffness", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetSingle() : null;
            float? damping = v.TryGetProperty("damping", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetSingle() : null;
            float? maxTorque = v.TryGetProperty("max_torque", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetSingle() : null;
            string rootMode = v.TryGetProperty("root", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString()! : "simulated";
            string? preset = v.TryGetProperty("preset", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
            double? wx = null, wy = null, wz = null;
            float? wDrag = null;
            if (v.TryGetProperty("wind", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.Array && wEl.GetArrayLength() == 3)
            {
                wx = wEl[0].GetDouble();
                wy = wEl[1].GetDouble();
                wz = wEl[2].GetDouble();
                if (v.TryGetProperty("wind_drag", out JsonElement wdEl) && wdEl.ValueKind == JsonValueKind.Number) wDrag = wdEl.GetSingle();
            }

            ulong seq = v.TryGetProperty("seq", out JsonElement sqEl) && sqEl.ValueKind == JsonValueKind.Number && sqEl.TryGetUInt64(out ulong parsedSeq) ? parsedSeq : 0;
            ragdolls[prop.Name] = new FigureRagdollState(mode, blend, stiffness, damping, maxTorque, rootMode, preset, wx, wy, wz, wDrag, seq);
        }
    }

    private static void WriteFigureSeveredParts(Utf8JsonWriter writer, Dictionary<string, List<SeveredFigurePart>> severed)
    {
        if (severed.Count == 0)
        {
            return;
        }

        writer.WritePropertyName("figure_severed_parts");
        writer.WriteStartObject();
        foreach ((string key, List<SeveredFigurePart> list) in severed.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (list.Count == 0) continue;
            writer.WritePropertyName(key);
            writer.WriteStartArray();
            foreach (SeveredFigurePart part in list)
            {
                writer.WriteStartObject();
                writer.WriteNumber("seq", part.Sequence);
                writer.WriteString("bone", part.Bone);
                writer.WriteStartArray("vel");
                writer.WriteNumberValue(part.VelX);
                writer.WriteNumberValue(part.VelY);
                writer.WriteNumberValue(part.VelZ);
                writer.WriteEndArray();
                writer.WriteStartArray("ang");
                writer.WriteNumberValue(part.AngX);
                writer.WriteNumberValue(part.AngY);
                writer.WriteNumberValue(part.AngZ);
                writer.WriteEndArray();
                writer.WriteNumber("length", part.Length);
                writer.WriteNumber("radius", part.Radius);
                writer.WriteNumber("mass", part.Mass);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void ReadFigureSeveredParts(JsonElement json, Dictionary<string, List<SeveredFigurePart>> severed)
    {
        if (!json.TryGetProperty("figure_severed_parts", out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
            List<SeveredFigurePart> list = [];
            foreach (JsonElement item in prop.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("bone", out JsonElement bEl) || bEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                ulong seq = item.TryGetProperty("seq", out JsonElement sEl) && sEl.TryGetUInt64(out ulong sv) ? sv : 0;
                double vx = 0, vy = 0, vz = 0, ax = 0, ay = 0, az = 0;
                if (item.TryGetProperty("vel", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Array && vEl.GetArrayLength() == 3)
                {
                    vx = vEl[0].GetDouble();
                    vy = vEl[1].GetDouble();
                    vz = vEl[2].GetDouble();
                }

                if (item.TryGetProperty("ang", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array && aEl.GetArrayLength() == 3)
                {
                    ax = aEl[0].GetDouble();
                    ay = aEl[1].GetDouble();
                    az = aEl[2].GetDouble();
                }

                float length = item.TryGetProperty("length", out JsonElement lEl) ? lEl.GetSingle() : 0.35f;
                float radius = item.TryGetProperty("radius", out JsonElement rEl) ? rEl.GetSingle() : 0.09f;
                float mass = item.TryGetProperty("mass", out JsonElement mEl) ? mEl.GetSingle() : 3.5f;
                list.Add(new SeveredFigurePart(seq, bEl.GetString()!, vx, vy, vz, ax, ay, az, length, radius, mass));
            }

            if (list.Count > 0)
            {
                severed[prop.Name] = list;
            }
        }
    }

    private static void WriteAtmosphereOverrides(Utf8JsonWriter writer, Dictionary<string, AtmosphereOverride> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("atmosphere_overrides");
        foreach ((string area, AtmosphereOverride entry) in overrides.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(area);
            foreach (string block in AtmosphereBlocks)
            {
                if (AtmosphereBlock(entry, block) is JsonElement value)
                {
                    writer.WritePropertyName(block);
                    value.WriteTo(writer);
                }
            }

            if (entry.SkyColor is not null || entry.SkyHorizon is not null)
            {
                writer.WriteStartObject("sky");
                if (entry.SkyColor is not null)
                {
                    writer.WriteString("color", entry.SkyColor);
                }

                if (entry.SkyHorizon is not null)
                {
                    writer.WriteString("horizon", entry.SkyHorizon);
                }

                writer.WriteEndObject();
            }

            if (entry.Tint is not null)
            {
                writer.WriteString("tint", entry.Tint);
            }

            if (entry.Ambient is float ambient)
            {
                writer.WriteNumber("ambient", ambient);
            }

            if (entry.Transition > 0)
            {
                writer.WriteNumber("transition", entry.Transition);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>The override's sub-block named <paramref name="block"/> (fog, bloom, wind or precipitation).</summary>
    public static JsonElement? AtmosphereBlock(AtmosphereOverride entry, string block) => block switch
    {
        "fog" => entry.Fog,
        "bloom" => entry.Bloom,
        "wind" => entry.Wind,
        "precipitation" => entry.Precipitation,
        _ => null,
    };

    /// <summary>Sets the override's sub-block named <paramref name="block"/>.</summary>
    public static void SetAtmosphereBlock(AtmosphereOverride entry, string block, JsonElement? value)
    {
        switch (block)
        {
            case "fog":
                entry.Fog = value;
                break;
            case "bloom":
                entry.Bloom = value;
                break;
            case "wind":
                entry.Wind = value;
                break;
            case "precipitation":
                entry.Precipitation = value;
                break;
        }
    }

    private static void ReadAtmosphereOverrides(JsonElement json, Dictionary<string, AtmosphereOverride> overrides)
    {
        if (!json.TryGetProperty("atmosphere_overrides", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty area in element.EnumerateObject())
        {
            if (area.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            AtmosphereOverride entry = new();
            foreach (string block in AtmosphereBlocks)
            {
                if (area.Value.TryGetProperty(block, out JsonElement value) && value.ValueKind == JsonValueKind.Object)
                {
                    SetAtmosphereBlock(entry, block, value.Clone());
                }
            }

            if (area.Value.TryGetProperty("sky", out JsonElement sky) && sky.ValueKind == JsonValueKind.Object)
            {
                entry.SkyColor = sky.TryGetProperty("color", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                entry.SkyHorizon = sky.TryGetProperty("horizon", out JsonElement h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            }

            if (area.Value.TryGetProperty("tint", out JsonElement tintEl) && tintEl.ValueKind == JsonValueKind.String)
            {
                entry.Tint = tintEl.GetString();
            }

            if (area.Value.TryGetProperty("ambient", out JsonElement ambientEl) && ambientEl.ValueKind == JsonValueKind.Number)
            {
                entry.Ambient = Math.Clamp((float)ambientEl.GetDouble(), 0f, 1f);
            }

            if (area.Value.TryGetProperty("transition", out JsonElement t) && t.ValueKind == JsonValueKind.Number)
            {
                entry.Transition = Math.Max(0, t.GetDouble());
            }

            overrides[area.Name] = entry;
        }
    }

    private static void WriteAreaPresentationOverrides(Utf8JsonWriter writer, Dictionary<string, AreaPresentationOverride> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("area_presentation_overrides");
        foreach ((string area, AreaPresentationOverride entry) in overrides.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.IsEmpty)
            {
                continue;
            }

            writer.WriteStartObject(area);
            if (entry.WallSetId is not null)
            {
                writer.WriteString("wall_set", entry.WallSetId);
            }

            if (entry.WallStyle is not null)
            {
                writer.WriteString("wall_style", entry.WallStyle);
            }

            if (entry.WallSlots is { Count: > 0 })
            {
                writer.WriteStartObject("wall_slots");
                foreach ((string slot, string value) in entry.WallSlots.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(slot, value);
                }

                writer.WriteEndObject();
            }

            if (entry.View2dSheetId is not null)
            {
                writer.WriteString("view_2d_sheet", entry.View2dSheetId);
            }

            if (entry.View2dFallbackId is not null)
            {
                writer.WriteString("view_2d_fallback", entry.View2dFallbackId);
            }

            if (entry.View2dFallbackFrame is int frame)
            {
                writer.WriteNumber("view_2d_fallback_frame", frame);
            }

            if (entry.MapAreaId is not null)
            {
                writer.WriteString("map_area", entry.MapAreaId);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadAreaPresentationOverrides(
        JsonElement json,
        Dictionary<string, AreaPresentationOverride> overrides,
        RuleSet rules,
        StateReadContext context)
    {
        if (!json.TryGetProperty("area_presentation_overrides", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty area in element.EnumerateObject())
        {
            if (area.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (rules.Find(DefinitionTypes.Area, area.Name, out string? areaProblem) is null)
            {
                context.Dropped($"$.area_presentation_overrides.{area.Name}", areaProblem!);
                continue;
            }

            AreaPresentationOverride entry = new();
            if (area.Value.TryGetProperty("wall_set", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.String)
            {
                string wsId = wsEl.GetString()!;
                if (rules.Find(DefinitionTypes.Asset, wsId, out string? p) is Definition wsDef)
                {
                    entry.WallSetId = wsDef.QualifiedId;
                }
                else
                {
                    context.Dropped($"$.area_presentation_overrides.{area.Name}.wall_set", p!);
                }
            }

            if (area.Value.TryGetProperty("wall_style", out JsonElement styleEl) && styleEl.ValueKind == JsonValueKind.String)
            {
                string style = styleEl.GetString()!;
                if (style is "slab" or "sprite_quads")
                {
                    entry.WallStyle = style;
                }
            }

            if (area.Value.TryGetProperty("wall_slots", out JsonElement slotsEl) && slotsEl.ValueKind == JsonValueKind.Object)
            {
                Dictionary<string, string> slots = new(StringComparer.Ordinal);
                foreach (JsonProperty sp in slotsEl.EnumerateObject())
                {
                    if (sp.Value.ValueKind == JsonValueKind.String)
                    {
                        slots[sp.Name] = sp.Value.GetString()!;
                    }
                }

                if (slots.Count > 0)
                {
                    entry.WallSlots = slots;
                }
            }

            if (area.Value.TryGetProperty("view_2d_sheet", out JsonElement sheetEl) && sheetEl.ValueKind == JsonValueKind.String)
            {
                string sheetId = sheetEl.GetString()!;
                if (rules.Find(DefinitionTypes.Asset, sheetId, out string? p) is Definition sheetDef)
                {
                    entry.View2dSheetId = sheetDef.QualifiedId;
                }
                else
                {
                    context.Dropped($"$.area_presentation_overrides.{area.Name}.view_2d_sheet", p!);
                }
            }

            if (area.Value.TryGetProperty("view_2d_fallback", out JsonElement fbEl) && fbEl.ValueKind == JsonValueKind.String)
            {
                string fbId = fbEl.GetString()!;
                if (rules.Find(DefinitionTypes.Asset, fbId, out string? p) is Definition fbDef)
                {
                    entry.View2dFallbackId = fbDef.QualifiedId;
                }
                else
                {
                    context.Dropped($"$.area_presentation_overrides.{area.Name}.view_2d_fallback", p!);
                }
            }

            if (area.Value.TryGetProperty("view_2d_fallback_frame", out JsonElement fbfEl) && fbfEl.ValueKind == JsonValueKind.Number && fbfEl.TryGetInt32(out int frame) && frame >= 0)
            {
                entry.View2dFallbackFrame = frame;
            }

            if (area.Value.TryGetProperty("map_area", out JsonElement mapEl) && mapEl.ValueKind == JsonValueKind.String)
            {
                string mapId = mapEl.GetString()!;
                if (rules.Find(DefinitionTypes.Area, mapId, out string? p) is Definition mapDef)
                {
                    entry.MapAreaId = mapDef.QualifiedId;
                }
                else
                {
                    context.Dropped($"$.area_presentation_overrides.{area.Name}.map_area", p!);
                }
            }

            if (!entry.IsEmpty)
            {
                overrides[area.Name] = entry;
            }
        }
    }

    private static void WriteScriptDecals(Utf8JsonWriter writer, Dictionary<string, ScriptDecal> decals)
    {
        if (decals.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("script_decals");
        foreach ((string key, ScriptDecal decal) in decals.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(key);
            writer.WriteString("fx", decal.Fx);
            writer.WriteStartArray("at");
            writer.WriteNumberValue(decal.X);
            writer.WriteNumberValue(decal.Y);
            writer.WriteEndArray();
            if (decal.Rotation != 0)
            {
                writer.WriteNumber("rotation", decal.Rotation);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadScriptDecals(JsonElement json, Dictionary<string, ScriptDecal> decals)
    {
        if (!json.TryGetProperty("script_decals", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty entry in element.EnumerateObject())
        {
            JsonElement value = entry.Value;
            if (value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("fx", out JsonElement fx) && fx.ValueKind == JsonValueKind.String
                && value.TryGetProperty("at", out JsonElement at) && at.ValueKind == JsonValueKind.Array && at.GetArrayLength() == 2
                && at[0].TryGetInt32(out int x) && at[1].TryGetInt32(out int y))
            {
                double rotation = value.TryGetProperty("rotation", out JsonElement r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0;
                decals[entry.Name] = new ScriptDecal(fx.GetString()!, x, y, rotation);
            }
        }
    }

    private static void WriteLightOverrides(Utf8JsonWriter writer, Dictionary<string, DynamicLightOverride> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("light_overrides");
        foreach ((string key, DynamicLightOverride entry) in overrides.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(key);
            if (entry.Enabled is bool enabled)
            {
                writer.WriteBoolean("enabled", enabled);
            }

            if (entry.Dynamic)
            {
                writer.WriteBoolean("dynamic", true);
            }

            if (entry.PosX is double px && entry.PosY is double py && entry.PosZ is double pz)
            {
                writer.WriteStartArray("pos");
                writer.WriteNumberValue(px);
                writer.WriteNumberValue(py);
                writer.WriteNumberValue(pz);
                writer.WriteEndArray();
            }

            if (entry.Color is not null)
            {
                writer.WriteString("color", entry.Color);
            }

            if (entry.Intensity is float intensity)
            {
                writer.WriteNumber("intensity", intensity);
            }

            if (entry.Range is float range)
            {
                writer.WriteNumber("range", range);
            }

            if (entry.Mode is not null)
            {
                writer.WriteString("mode", entry.Mode);
            }

            if (entry.Speed is float speed)
            {
                writer.WriteNumber("speed", speed);
            }

            if (entry.MinIntensity is float minIntensity)
            {
                writer.WriteNumber("min_intensity", minIntensity);
            }

            entry.Beam.Write(writer);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadLightOverrides(JsonElement json, Dictionary<string, DynamicLightOverride> overrides)
    {
        if (!json.TryGetProperty("light_overrides", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            DynamicLightOverride entry = new();
            if (prop.Value.TryGetProperty("enabled", out JsonElement enEl) && enEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                entry.Enabled = enEl.GetBoolean();
            }

            if (prop.Value.TryGetProperty("dynamic", out JsonElement dynEl) && dynEl.ValueKind == JsonValueKind.True)
            {
                entry.Dynamic = true;
            }

            if (prop.Value.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
            {
                entry.PosX = posEl[0].GetDouble();
                entry.PosY = posEl[1].GetDouble();
                entry.PosZ = posEl[2].GetDouble();
            }

            if (prop.Value.TryGetProperty("color", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
            {
                entry.Color = cEl.GetString();
            }

            if (prop.Value.TryGetProperty("intensity", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.Number)
            {
                entry.Intensity = (float)iEl.GetDouble();
            }

            if (prop.Value.TryGetProperty("range", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number)
            {
                entry.Range = (float)rEl.GetDouble();
            }

            if (prop.Value.TryGetProperty("mode", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String)
            {
                entry.Mode = mEl.GetString();
            }

            if (prop.Value.TryGetProperty("speed", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.Number)
            {
                entry.Speed = (float)spEl.GetDouble();
            }

            if (prop.Value.TryGetProperty("min_intensity", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number)
            {
                entry.MinIntensity = (float)minEl.GetDouble();
            }

            entry.Beam = LightBeam.Read(prop.Value);
            overrides[prop.Name] = entry;
        }
    }
}

public sealed record SearchFact(Facing Direction, bool Found) : PlayFact
{
    public override string Kind => "search";

    public override string Describe() => Found
        ? $"The party searches the wall {Facings.Name(Direction)} and finds a secret door."
        : $"The party searches the wall {Facings.Name(Direction)} and finds nothing.";
}

public sealed record DoorFact(Facing Direction, string Method, bool Opened) : PlayFact
{
    public override string Kind => "door";

    public override string Describe() => Opened
        ? $"The party opens the door {Facings.Name(Direction)} ({Method})."
        : $"The party fails to {Method} the door {Facings.Name(Direction)}.";
}

/// <summary>Map edges or cells rewritten at runtime by <c>set_walls</c>.</summary>
public sealed record WallsChangedFact(string AreaId, int EdgesChanged, int CellsChanged) : PlayFact
{
    public override string Kind => "walls_changed";

    public override string Describe()
    {
        List<string> parts = [];
        if (EdgesChanged > 0)
        {
            parts.Add(EdgesChanged == 1 ? "1 wall edge" : $"{EdgesChanged} wall edges");
        }

        if (CellsChanged > 0)
        {
            parts.Add(CellsChanged == 1 ? "1 cell" : $"{CellsChanged} cells");
        }

        return parts.Count == 0
            ? "The walls remain unchanged."
            : $"The stonework shifts ({string.Join(" and ", parts)} changed).";
    }
}

/// <summary>Tilemap cells mutated at runtime by <c>set_tiles</c>.</summary>
public sealed record TilesChangedFact(string AreaId, int CellsChanged) : PlayFact
{
    public override string Kind => "tiles_changed";

    public override string Describe() => CellsChanged == 0
        ? "The terrain remains unchanged."
        : CellsChanged == 1
            ? "The terrain shifts (1 tile changed)."
            : $"The terrain shifts ({CellsChanged} tiles changed).";
}

/// <summary>The media an event brings: a picture shown, a sound played once, music that loops from now on.</summary>
