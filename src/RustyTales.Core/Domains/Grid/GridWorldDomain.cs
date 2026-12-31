using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Domains;

/// <summary>
/// The built-in spatial world: the logical grid of an area's cells and edges,
/// registered through the spatial seam like any other world, with grid
/// exploration (<see cref="GridExploration"/>: the movement verbs, look and
/// inspect) and the party's position, saved in the <c>position</c> section. Doors, secrets,
/// illusions, tile passability and triggers stay the campaign runner's rules;
/// the world answers the spatial questions over them.
/// </summary>
public sealed class GridWorldDomain : ITalesDomain
{
    public const string WorldId = "grid";

    private static readonly PositionSection Section = new();

    /// <summary>The <c>transport</c> event kind: boards a declared transport definition or dismounts onto walkable land.</summary>
    public static DefinitionType TransportEventKind { get; } = new(
        "transport",
        "Boards a declared overhead transport (horse, ship, magic carpet, balloon) or dismounts to foot when transport is omitted. Refuses boarding outdoor-only transports inside indoor areas, and refuses dismounting over non-walkable terrain.",
        [
            new("transport", new ReferenceKind("transport"), false, "The transport definition to board; omit to dismount onto walkable land."),
            new("text", new TextKind(), false, "Optional narration emitted when boarding or dismounting succeeds."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "board_horse", "kind": "transport", "transport": "horse", "text": "You mount the horse." }""");

    /// <summary>The party's position in <paramref name="state"/>, or null when the module set leaves this domain out.</summary>
    public static GridPosition? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public string Id => "grid";

    public string Description => "The logical grid: areas of cells with edges, four facings, one cell per step, line of sight across cells.";

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.TargetProvider(new Systemic.TileTargetProvider());
        domain.SpatialWorld(new SpatialWorld(
            WorldId,
            "Spaces are areas (\"module:id\"); points are whole cells, X east and Y south; yaw is 0, 90, 180 or 270; distance is steps.",
            context => new GridWorld(CampaignContext.Of(context).Runner)));
        foreach (string verb in new[] { "forward", "back" })
        {
            domain.Command(new GoCommand(verb, $"Steps one cell {verb}, keeping the party's facing."));
        }

        foreach (string verb in new[] { "north", "east", "south", "west" })
        {
            domain.Command(new GoCommand(verb, $"Faces {verb} and steps one cell."));
        }

        foreach (string verb in new[] { "left", "right", "around" })
        {
            domain.Command(new GoCommand(verb, $"Turns the party {verb} on the spot."));
        }

        domain.Command(new LookCommand());
        domain.Command(new InspectCommand());
        domain.Command(new DismountCommand());
        domain.Kind(new DefinitionKind("event", TransportEventKind, RunTransportEvent));
        domain.SetCheck("transport", CheckTransports);
        domain.Fact("moved", "The party stepped to a cell: where it stands and which way it faces.");
        domain.Fact("turned", "The party turned on the spot to a new facing.");
        domain.Fact("look", "What the party sees where it stands: the area, its cell and facing, the four sides and the zone, or darkness.");
        domain.EventPoint(MovementHooks.Committed);
        domain.MovementStep(new MovementStep(MovementPhase.Visibility, "grid.explored_cells", static (context, move) =>
        {
            if (move.Continuous || !move.IsParty)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext.Of(context).Runner.Lighting.RecordExploredCells();
            return MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Tile, "grid.tile_step_effects", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (campaign.Runner.Grid.TriggerTileStepEffects(context.Dice, campaign.FactSink))
            {
                move.SuppressEncounters = true;
            }

            return MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Cell, "grid.cell_triggers", static (context, move) =>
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

            if (campaign.Runner.Grid.Trigger(context.Dice, campaign.FactSink))
            {
                move.SuppressEncounters = true;
            }

            return MovementOutcome.Continue;
        }));
    }

    /// <summary>A one-word move or turn of the party.</summary>
    private sealed class GoCommand(string verb, string description) : Command<string>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [verb];

        public override string Description => description;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = verb;
            return words.Count == 1 && !ContinuousAreaConfig.IsContinuous(CampaignContext.Of(context).Campaign.Area);
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Grid.Go(payload, context.Dice, campaign.FactSink);
        }
    }

    /// <summary><c>look</c>: the party's cell, facing and surroundings.</summary>
    private sealed class LookCommand : Command<bool>
    {
        public override string Verb => "look";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["look"];

        public override string Description => "Describes where the party stands: the area, its cell and facing, and what lies on each side.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.FactSink.Add(campaign.Runner.Grid.Look());
        }
    }

    /// <summary><c>inspect</c>: a cell, continuous 3D point, or object/interactable by ID or alias.</summary>
    private sealed class InspectCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "inspect";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["inspect", "inspect <direction>", "inspect here", "inspect <x> <y>", "inspect <x> <y> <z>", "inspect <id>"];

        public override string Description => "Inspects the focused target or cell ahead, a direction, here, grid or continuous 3D coordinates (x y [z]), or an object/interactable by ID or alias.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return true;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Grid.Inspect(payload, campaign.FactSink);
        }
    }

    /// <summary><c>dismount</c>: leaves the current overhead mount/vehicle onto walkable ground.</summary>
    private sealed class DismountCommand : Command<bool>
    {
        public override string Verb => "dismount";

        public override IReadOnlyList<string> Syntax => ["dismount"];

        public override string Description => "Dismounts the active overhead transport onto walkable land.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Grid.Dismount(context.Dice, campaign.FactSink);
        }
    }

    private static IDefinition? RunTransportEvent(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition def = (Definition)evt;
        Definition? transport = campaign.Rules.References.GetValueOrDefault((def, "$.transport"));
        string? customText = def.Json.TryGetProperty("text", out System.Text.Json.JsonElement textEl) && textEl.ValueKind == System.Text.Json.JsonValueKind.String
            ? textEl.GetString()
            : null;
        bool ok = campaign.Runner.Grid.SetTransport(transport, customText, context.Dice, campaign.FactSink, out Definition? hookEvent);
        if (!ok)
        {
            return null;
        }

        if (hookEvent is not null)
        {
            campaign.Runner.Chain.Run(hookEvent, context.Dice, campaign.FactSink);
        }

        return campaign.Runner.Chain.Next(def, "$.next");
    }

    private static void CheckTransports(IDefinitionLookup definitions, Action<Kernel.Modules.ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition transport in rules.OfType(DefinitionTypes.Transport))
        {
            if (transport.Json.TryGetProperty("speed", out System.Text.Json.JsonElement speedEl) && speedEl.GetInt32() < 1)
            {
                (string module, string file, string jsonPath) = transport.DiagnosticLocation("$.speed");
                report(new Kernel.Modules.ModuleDiagnostic("transport.speed", "Transport speed must be at least 1 cell per step.", module, file, jsonPath));
            }

            if (transport.Json.TryGetProperty("continuous_speed_scale", out System.Text.Json.JsonElement contScaleEl))
            {
                double val = contScaleEl.GetDouble();
                if (!double.IsFinite(val) || val <= 0.0)
                {
                    (string module, string file, string jsonPath) = transport.DiagnosticLocation("$.continuous_speed_scale");
                    report(new Kernel.Modules.ModuleDiagnostic("transport.continuous-speed-scale", "Transport continuous_speed_scale must be greater than 0.", module, file, jsonPath));
                }
            }
        }
    }
}

/// <summary>The grid world over a running campaign: which edges and cells block, live, as doors open and actors move.</summary>
public sealed class GridWorld(CampaignRunner runner) : ISpatialWorld
{
    /// <summary>The party's occupant ID. A grid campaign moves one party; the world itself assumes none.</summary>
    public const string Party = "party";

    /// <summary>The world point of cell (x, y) in <paramref name="area"/>.</summary>
    public static WorldPoint Point(Definition area, int x, int y) => new(area.QualifiedId, x, y);

    public bool Contains(WorldPoint point) =>
        Area(point.Space) is Definition area && Cell(point) is GridCell cell && runner.Grid.PlayerMap(area).Contains(cell);

    public double Distance(WorldPoint from, WorldPoint to) =>
        GridSearch.Distance(Cell(from) ?? default, Cell(to) ?? default, diagonal: false);

    public bool InSight(WorldPoint from, WorldPoint to)
    {
        if (from.Space != to.Space || Area(from.Space) is not Definition area || Cell(from) is not GridCell start || Cell(to) is not GridCell end)
        {
            return false;
        }

        return GridSearch.CanSee(new AreaGrid(runner, area), start, end)
            && !Flows.FlowsDomain.HiddenOnGrid(runner, area, (start.X, start.Y), (end.X, end.Y));
    }

    /// <summary>The cells a line from one cell's centre to another's crosses, up to the first one it can't see.</summary>
    public SightLine Trace(WorldPoint from, WorldPoint to)
    {
        if (from.Space != to.Space || Area(from.Space) is not Definition area || Cell(from) is not GridCell start || Cell(to) is not GridCell end)
        {
            return new SightLine([], true);
        }

        IGridTopology grid = new AreaGrid(runner, area);
        List<WorldPoint> points = [];
        foreach (GridCell cell in GridSearch.LineCells(start, end))
        {
            if (!grid.Contains(cell) || !GridSearch.CanSee(grid, start, cell))
            {
                return new SightLine(points, true);
            }

            points.Add(Point(area, cell.X, cell.Y));
        }

        return new SightLine(points, false);
    }

    public MoveResult Propose(string mover, WorldPose from, WorldPose to)
    {
        if (from.Point.Space != to.Point.Space || Area(from.Point.Space) is not Definition area)
        {
            return new MoveResult(from, true, "another space");
        }

        if (Cell(from.Point) is not GridCell start || Cell(to.Point) is not GridCell end || GridSearch.Distance(start, end, diagonal: false) != 1)
        {
            return new MoveResult(from, true, "not one step");
        }

        if (!new AreaGrid(runner, area).CanStep(start, end))
        {
            return new MoveResult(from, true, "wall");
        }

        if (runner.Actors.At(area, end.X, end.Y).FirstOrDefault(actor => actor.Id != mover && !actor.Passable) is ActiveActor blocker)
        {
            return new MoveResult(from, true, blocker.Id);
        }

        return new MoveResult(to, false);
    }

    public IReadOnlyList<WorldOccupant> Occupants(string space)
    {
        List<WorldOccupant> occupants = [];
        if (Area(space) is not Definition area)
        {
            return occupants;
        }

        CampaignState state = runner.State;
        if (state.Area == area && state.Party.Count > 0)
        {
            occupants.Add(new WorldOccupant(Party, state.Position.Pose));
        }

        foreach (ActiveActor actor in runner.Actors.InArea(area))
        {
            occupants.Add(new WorldOccupant(actor.Id, new WorldPose(Point(area, actor.X, actor.Y), 0)));
        }

        return occupants;
    }

    /// <summary>
    /// The ground under a point, in cells: a voxel area's floors or a terrain
    /// area's heightfield, read once per area; 0 for any other area. A whole
    /// point is a cell's centre.
    /// </summary>
    public double Ground(WorldPoint point)
    {
        if (Area(point.Space) is not Definition area)
        {
            return 0;
        }

        if (!_grounds.TryGetValue(area, out Func<double, double, double>? ground))
        {
            ground = GroundOf(area);
            _grounds[area] = ground;
        }

        return ground?.Invoke(point.X + 0.5, point.Y + 0.5) ?? 0;
    }

    private readonly Dictionary<Definition, Func<double, double, double>?> _grounds = [];

    private Func<double, double, double>? GroundOf(Definition area)
    {
        string kind = RendererKinds.AreaKindOf(area);
        if (kind == VoxelDomain.Kind && area.Json.TryGetProperty("voxels", out _))
        {
            AreaMap map = runner.Grid.PlayerMap(area);
            AreaVoxels voxels = AreaVoxels.Read(runner.Rules, area, map.Width, map.Height);
            return (x, y) => voxels.GroundAt((float)x, (float)y);
        }

        if (kind == TerrainDomain.Kind && area.Json.TryGetProperty("terrain", out _))
        {
            return AreaTerrain.Of(runner.Rules, runner, area).GroundAt;
        }

        if (kind == MeshKitDomain.Kind && area.Json.TryGetProperty("mesh_kit", out _))
        {
            Definition kit = runner.Rules.Reference(area, "$.mesh_kit.kit");
            (int width, int height) = area.Json.TryGetProperty("map", out _)
                ? (runner.Grid.PlayerMap(area).Width, runner.Grid.PlayerMap(area).Height)
                : (0, 0);
            AreaMeshKit meshKit = AreaMeshKit.Read(area, kit, width, height);
            return meshKit.GroundAt;
        }

        return null;
    }

    private Definition? Area(string space) => ((IDefinitionLookup)runner.Rules).Find(DefinitionTypes.Area.Name, space) as Definition;

    private static GridCell? Cell(WorldPoint point)
    {
        if (point.X != Math.Floor(point.X) || point.Y != Math.Floor(point.Y) || point.X > int.MaxValue || point.Y > int.MaxValue || point.X < int.MinValue || point.Y < int.MinValue)
        {
            return null;
        }

        return new GridCell((int)point.X, (int)point.Y);
    }
}
