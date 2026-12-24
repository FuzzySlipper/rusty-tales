using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Built-in continuous 3D <see cref="ISpatialWorld"/> backed by Engine <see cref="ISpatialBackend"/>
/// (<c>ISpatialService</c> in Game and <c>EngineTestHost</c> in CLI) for areas declaring
/// <c>area.continuous</c>, while delegating traditional grid/tilemap areas to <see cref="GridWorld"/>.
/// </summary>
public sealed class ContinuousWorld(CampaignRunner runner, GridWorld gridFallback) : ISpatialWorld, IDisposable
{
    private readonly Dictionary<Definition, ContinuousAreaConfig> _configs = [];
    private readonly Dictionary<Definition, CompiledPlaceMesh> _placeMeshes = [];
    private Definition? _sessionArea;
    private ISpatialSession? _session;
    private long _syncedPlaceRevision;
    private string? _syncedMapStaticKey;
    private HashSet<string> _syncedOpenedDoors = new(StringComparer.Ordinal);
    private EdgeKnowledge? _syncedEdges;
    private (int X, int Y)? _terrainPatchCenter;
    private int _terrainPatchHalfExtent;
    private bool _navBuilt;
    private bool _navAvailable;

    /// <summary>Diagnostics counter: number of full-area <c>ReplaceCollision</c> uploads for the current session.</summary>
    public int FullCollisionRebuildCount { get; private set; }

    /// <summary>Diagnostics counter: number of incremental per-door <c>ApplyCollisionResidency</c> updates for the current session.</summary>
    public int DoorResidencyUpdateCount { get; private set; }

    /// <summary>Changes whenever what blocks a sight line in the current session does.</summary>
    internal (ISpatialSession? Session, int Rebuilds, int Doors, long Place) CollisionVersion =>
        (_session, FullCollisionRebuildCount, DoorResidencyUpdateCount, _syncedPlaceRevision);

    /// <summary>What the automap's last sweep looked from and through: the same look again finds nothing new.</summary>
    internal AutomapDomain.Look? LastSweep { get; set; }

    public ContinuousAreaConfig ConfigOf(Definition area)
    {
        if (!_configs.TryGetValue(area, out ContinuousAreaConfig? config))
        {
            config = ContinuousAreaConfig.Read(area);
            _configs[area] = config;
        }

        return config;
    }

    public CompiledPlaceMesh PlaceMeshOf(Definition area)
    {
        if (!_placeMeshes.TryGetValue(area, out CompiledPlaceMesh? mesh))
        {
            mesh = CompiledPlaceMesh.Build(area, runner.Rules, runner);
            _placeMeshes[area] = mesh;
        }

        return mesh;
    }

    /// <summary>Opens (or reuses) the live Engine <see cref="ISpatialSession"/> for <paramref name="area"/>.</summary>
    public ISpatialSession SessionFor(Definition area)
    {
        if (_session is not null && _sessionArea == area)
        {
            return _session;
        }

        _session?.Dispose();
        _session = null;
        _sessionArea = null;
        _syncedPlaceRevision = 0;
        _syncedMapStaticKey = MapStaticEdgeKey(area);
        _syncedOpenedDoors = AreaOpenedDoors(area);
        _syncedEdges = null;
        _terrainPatchCenter = null;
        _terrainPatchHalfExtent = 0;
        FullCollisionRebuildCount = 0;
        DoorResidencyUpdateCount = 0;
        _navBuilt = false;
        _navAvailable = false;

        ISpatialBackend backend = runner.SpatialBackend
            ?? throw new InvalidOperationException(
                $"Continuous 3D area '{area.QualifiedId}' requires an Engine ISpatialBackend (attach EngineSpatialBackend in GameSession or EngineTestHost in CLI).");

        ContinuousAreaConfig config = ConfigOf(area);
        ISpatialSession session = backend.OpenSession(config.ToSessionOptions());
        (int X, int Y)? patchCenter = ResolveTerrainPatchCenter(area);
        if (patchCenter is not null)
        {
            _terrainPatchCenter = patchCenter;
            _terrainPatchHalfExtent = ContinuousAreaConfig.DefaultTerrainPatchHalfExtent;
        }

        SpatialCollisionMesh mesh = config.BuildCollisionMesh(area, runner.Rules, runner, _terrainPatchCenter, _terrainPatchHalfExtent);
        session.ReplaceCollision(mesh);
        FullCollisionRebuildCount++;
        if (PlaceMeshDomain.Find(runner.State.Domains)?.FindArea(area.QualifiedId) is PlaceMeshAreaState areaState)
        {
            areaState.DirtyCollisionDoors.Clear();
            areaState.DirtyCollisionSwitches.Clear();
            _syncedPlaceRevision = areaState.CollisionRevision;
        }

        _session = session;
        _sessionArea = area;
        return session;
    }

    /// <summary>Syncs any dynamic door/switch collision changes into the active session and returns moving door descriptors.</summary>
    public ISpatialSession SyncPlaceCollision(Definition area, out IReadOnlyList<SpatialMovingMesh> movingMeshes)
    {
        ISpatialSession session = SessionFor(area);
        if (_terrainPatchCenter is (int pcx, int pcy)
            && ResolveTerrainPatchCenter(area) is (int curX, int curY)
            && Math.Max(Math.Abs(curX - pcx), Math.Abs(curY - pcy)) >= Math.Max(24, _terrainPatchHalfExtent / 2))
        {
            _terrainPatchCenter = (curX, curY);
            ContinuousAreaConfig config = ConfigOf(area);
            SpatialCollisionMesh mesh = config.BuildCollisionMesh(area, runner.Rules, runner, _terrainPatchCenter, _terrainPatchHalfExtent);
            session.ReplaceCollision(mesh);
            FullCollisionRebuildCount++;
            _navBuilt = false;
        }

        // Every sight line comes through here, so what play has changed is compared before anything is built from it.
        if (_syncedEdges?.Holds(runner.State) != true
            && area.Json.TryGetProperty("map", out _)
            && !area.Json.TryGetProperty("terrain", out _)
            && (area.Json.TryGetProperty("voxels", out _) || ConfigOf(area).Geometry is null))
        {
            string staticKey = MapStaticEdgeKey(area);
            ContinuousAreaConfig config = ConfigOf(area);
            if (!string.Equals(staticKey, _syncedMapStaticKey, StringComparison.Ordinal))
            {
                _syncedMapStaticKey = staticKey;
                _syncedOpenedDoors = AreaOpenedDoors(area);
                SpatialCollisionMesh mesh = config.BuildCollisionMesh(area, runner.Rules, runner);
                session.ReplaceCollision(mesh);
                FullCollisionRebuildCount++;
                _navBuilt = false;
            }
            else if (config.BuildMapDoorResidencyUpdate(area, runner.Rules, runner, _syncedOpenedDoors, out HashSet<string> nextOpened) is SpatialCollisionResidency doorUpdate)
            {
                // Toggle ONLY the opened/closed door's collision part via residency update (zero full-area rebuild hitch, #11874).
                _syncedOpenedDoors = nextOpened;
                session.ApplyCollisionResidency(doorUpdate);
                DoorResidencyUpdateCount++;
                _navBuilt = false;
            }

            _syncedEdges = new EdgeKnowledge(runner.State);
        }

        PlaceMeshDomain.SyncDynamicCollision(runner, area, session, ref _syncedPlaceRevision, out movingMeshes);
        return session;
    }

    private string MapStaticEdgeKey(Definition area)
    {
        string prefix = $"{area.QualifiedId}|";
        IEnumerable<string> keys = runner.State.FoundSecrets.Select(k => "s:" + k)
            .Concat(runner.State.FoundIllusions.Select(k => "i:" + k))
            .Where(k => k.Contains(prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        return string.Join(',', keys);
    }

    private HashSet<string> AreaOpenedDoors(Definition area)
    {
        string prefix = $"{area.QualifiedId}|";
        return runner.State.OpenedDoors
            .Where(k => k.Contains(prefix, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Lazily builds Engine collision-derived ground navigation for <paramref name="area"/> once per session.</summary>
    public bool EnsureNavigation(Definition area)
    {
        ISpatialSession session = SyncPlaceCollision(area, out _);
        if (_navBuilt)
        {
            return _navAvailable;
        }

        _navBuilt = true;
        ContinuousAreaConfig cfg = ConfigOf(area);
        // Engine Y-up bounds from Tales bounds (X east, Y south, Z up -> Engine X, Y=Z, Z=Y).
        SpatialNavConfig navCfg = new(
            Min: new SpatialVec3(cfg.BoundsMin.X, cfg.BoundsMin.Z, cfg.BoundsMin.Y),
            Max: new SpatialVec3(cfg.BoundsMax.X, cfg.BoundsMax.Z, cfg.BoundsMax.Y),
            CellSize: 1.0,
            MaxCells: 65536);
        _navAvailable = session.BuildNavigation(navCfg, cfg.ToSessionOptions());
        return _navAvailable;
    }

    public bool Contains(WorldPoint point)
    {
        if (Area(point.Space) is not Definition area || !ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.Contains(point);
        }

        ContinuousAreaConfig c = ConfigOf(area);
        return point.X >= c.BoundsMin.X && point.X <= c.BoundsMax.X
            && point.Y >= c.BoundsMin.Y && point.Y <= c.BoundsMax.Y
            && point.Z >= c.BoundsMin.Z && point.Z <= c.BoundsMax.Z;
    }

    public double Distance(WorldPoint from, WorldPoint to)
    {
        if (Area(from.Space) is not Definition area || !ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.Distance(from, to);
        }

        double dx = to.X - from.X;
        double dy = to.Y - from.Y;
        double dz = to.Z - from.Z;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    public bool InSight(WorldPoint from, WorldPoint to)
    {
        if (from.Space != to.Space || Area(from.Space) is not Definition area)
        {
            return false;
        }

        if (!ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.InSight(from, to);
        }

        ISpatialSession session = SyncPlaceCollision(area, out _);
        SpatialSegmentHit hit = session.CastSegment(ToEnginePoint(from), ToEnginePoint(to));
        return !hit.Hit;
    }

    public SightLine Trace(WorldPoint from, WorldPoint to)
    {
        if (from.Space != to.Space || Area(from.Space) is not Definition area)
        {
            return new SightLine([], true);
        }

        if (!ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.Trace(from, to);
        }

        ISpatialSession session = SyncPlaceCollision(area, out _);
        SpatialSegmentHit hit = session.CastSegment(ToEnginePoint(from), ToEnginePoint(to));
        if (!hit.Hit)
        {
            return new SightLine([to], false);
        }

        return new SightLine([FromEnginePoint(area.QualifiedId, hit.Point)], true);
    }

    public MoveResult Propose(string mover, WorldPose from, WorldPose to)
    {
        if (from.Point.Space != to.Point.Space || Area(from.Point.Space) is not Definition area)
        {
            return new MoveResult(from, true, "another space");
        }

        if (!ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.Propose(mover, from, to);
        }

        ContinuousAreaConfig config = ConfigOf(area);
        ISpatialSession session = SyncPlaceCollision(area, out IReadOnlyList<SpatialMovingMesh> movingMeshes);
        double dx = to.Point.X - from.Point.X;
        double dy = to.Point.Y - from.Point.Y;
        double dist = Math.Sqrt((dx * dx) + (dy * dy));
        if (dist <= 1e-6)
        {
            return new MoveResult(to, false);
        }

        // Heading toward (dx, dy) in Tales axes (0 = -Y north, +90 = +X east).
        double headingRad = Math.Atan2(dx, -dy);
        double stepSeconds = Math.Max(0.016, dist / Math.Max(0.1, config.WalkSpeed));
        SpatialVec3 bodyCenter = ToEngineBodyCenter(from.Point, config.BodyCenterHeight);
        SpatialStepCommand cmd = new(
            Forward: 1.0,
            Strafe: 0.0,
            HeadingYawRadians: headingRad,
            Vertical: 0.0,
            JumpPressed: false,
            JumpHeld: false,
            Crouch: false,
            Flying: false,
            FlightSpeed: 0.0,
            FlightAcceleration: 0.0,
            FlightDrag: 0.0,
            StepSeconds: stepSeconds,
            MovingMeshes: movingMeshes);
        SpatialStepResult result = session.ProposeCharacterStep(bodyCenter, default, cmd, config.ToSessionOptions());
        WorldPoint reached = FromEngineBodyCenter(area.QualifiedId, result.PositionAfter, config.BodyCenterHeight);
        return new MoveResult(new WorldPose(reached, to.Yaw, to.Pitch), result.BlockedHorizontal, result.BlockedHorizontal ? "collision" : null);
    }

    public IReadOnlyList<WorldOccupant> Occupants(string space)
    {
        if (Area(space) is not Definition area || !ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.Occupants(space);
        }

        List<WorldOccupant> occupants = [];
        CampaignState state = runner.State;
        ContinuousPoseState? pose = ContinuousWorldDomain.Find(state.Domains);
        if (pose is { Active: true } && pose.Area == area && state.Party.Count > 0)
        {
            occupants.Add(new WorldOccupant(GridWorld.Party, pose.Pose));
        }

        foreach (ActiveActor actor in runner.Actors.InArea(area).Where(actor => !actor.HasBody))
        {
            (double ax, double ay, double az) = runner.Actors.PoseOf(actor);
            occupants.Add(new WorldOccupant(actor.Id, new WorldPose(new WorldPoint(area.QualifiedId, ax, ay, az), 0)));
        }

        if (Tactics.TacticsDomain.Find(state.Domains) is Tactics.TacticsState tactics
            && tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, Tactics.TacticalBody>? bodies)
            && Tactics.TacticsArea.Find(runner.Rules, area.QualifiedId) is Tactics.TacticsArea tacticsArea)
        {
            foreach (Tactics.TacticalBody body in bodies.Values)
            {
                Tactics.BodyPlacement? placement = tacticsArea.ResolvePlacement(body.Id, tactics, state);
                if (placement is null || placement.Party)
                {
                    continue;
                }

                double bx = body.WorldX ?? (body.X + 0.5);
                double by = body.WorldY ?? (body.Y + 0.5);
                double bz = body.WorldZ ?? Ground(new WorldPoint(area.QualifiedId, bx, by));
                double yaw = body.Yaw ?? ((int)body.Facing * 90.0);
                occupants.Add(new WorldOccupant(body.Id, new WorldPose(new WorldPoint(area.QualifiedId, bx, by, bz), yaw)));
            }
        }

        return occupants;
    }

    /// <summary>Who stands in <paramref name="area"/> and is moved by its collision: the party and the tactical bodies.</summary>
    internal List<BodyCapsule> BodyCapsules(Definition area)
    {
        List<BodyCapsule> capsules = [];
        CampaignState state = runner.State;
        if (ContinuousWorldDomain.Find(state.Domains) is { Active: true } pose && pose.Area == area && state.Party.Count > 0)
        {
            ContinuousAreaConfig config = ConfigOf(area);
            capsules.Add(new BodyCapsule(null, ToEngineBodyCenter(pose.Pose.Point, config.BodyCenterHeight), config.BodyRadius, config.BodyHeight));
        }

        if (Tactics.TacticsDomain.Find(state.Domains) is Tactics.TacticsState tactics
            && tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, Tactics.TacticalBody>? bodies)
            && Tactics.TacticsArea.Find(runner.Rules, area.QualifiedId) is Tactics.TacticsArea tacticsArea)
        {
            foreach (Tactics.TacticalBody body in bodies.Values.Where(body => body.HasWorldPose))
            {
                if (tacticsArea.ResolvePlacement(body.Id, tactics, state) is Tactics.BodyPlacement { Party: false } placement)
                {
                    WorldPoint feet = new(area.QualifiedId, body.WorldX!.Value, body.WorldY!.Value, body.WorldZ!.Value);
                    capsules.Add(new BodyCapsule(body, ToEngineBodyCenter(feet, placement.Height * 0.5), placement.Radius, placement.Height));
                }
            }
        }

        return capsules;
    }

    /// <summary>Moves someone standing in <paramref name="area"/> up or down with what they stand on.</summary>
    internal void Carry(Definition area, BodyCapsule rider, double rise)
    {
        if (rider.Body is not Tactics.TacticalBody body)
        {
            ContinuousWorldDomain.StateOf(runner.State.Domains).Z += rise;
            return;
        }

        SpatialVec3 at = new(body.WorldX!.Value, body.WorldY!.Value, body.WorldZ!.Value + rise);
        body.SetWorldPose(at.X, at.Y, at.Z, body.Yaw ?? 0.0);
        if (body.IsPerson)
        {
            runner.Actors.Stand(body.Id, new CharacterPosition(area, body.X, body.Y, body.Facing, at));
        }

        Tactics.TacticsDomain.StateOf(runner.State.Domains).VisualVersion++;
    }

    public double Ground(WorldPoint point)
    {
        if (Area(point.Space) is not Definition area || !ContinuousAreaConfig.IsContinuous(area))
        {
            return gridFallback.Ground(point);
        }

        if (area.Json.TryGetProperty("voxels", out _)
            && area.Json.TryGetProperty("map", out JsonElement mapEl)
            && mapEl.ValueKind == JsonValueKind.Array
            && runner.Rules.References.TryGetValue((area, "$.voxels.surfaces"), out Definition? surfDef))
        {
            AreaMap map = runner.Grid.Map(area);
            return AreaVoxels.Read(area, surfDef.QualifiedId, map.Width, map.Height).GroundAt((float)point.X, (float)point.Y);
        }

        ContinuousAreaConfig config = ConfigOf(area);
        bool hasTerrain = area.Json.TryGetProperty("terrain", out _);
        if (hasTerrain && (_terrainPatchCenter is (int pcx, int pcy)
            && (Math.Abs(point.X - pcx) > _terrainPatchHalfExtent - 2 || Math.Abs(point.Y - pcy) > _terrainPatchHalfExtent - 2)
            || runner.SpatialBackend is null))
        {
            return AreaTerrain.Of(runner.Rules, runner, area).GroundAt(point.X, point.Y);
        }

        if (runner.SpatialBackend is not null)
        {
            ISpatialSession session = SyncPlaceCollision(area, out _);
            double topY = Math.Max(point.Z + config.BodyHeight, config.BoundsMax.Z + 1.0);
            double bottomY = config.BoundsMin.Z - 2.0;
            SpatialSegmentHit hit = session.CastSegment(
                new SpatialVec3(point.X, topY, point.Y),
                new SpatialVec3(point.X, bottomY, point.Y));
            if (hit.Hit)
            {
                return hit.Point.Y;
            }
        }

        if (hasTerrain)
        {
            return AreaTerrain.Of(runner.Rules, runner, area).GroundAt(point.X, point.Y);
        }

        return config.Geometry?.FloorZ ?? 0.0;
    }

    private (int X, int Y)? ResolveTerrainPatchCenter(Definition area)
    {
        if (!area.Json.TryGetProperty("terrain", out _))
        {
            return null;
        }

        AreaTerrain terrain = AreaTerrain.Of(runner.Rules, runner, area);
        if ((long)terrain.Width * terrain.Height <= ContinuousAreaConfig.MaxFullTerrainCollisionCells)
        {
            return null;
        }

        ContinuousPoseState? pose = ContinuousWorldDomain.Find(runner.State.Domains);
        if (pose is { Active: true } && pose.Area == area)
        {
            return ((int)Math.Round(pose.Pose.Point.X), (int)Math.Round(pose.Pose.Point.Y));
        }

        if (runner.State.Area == area)
        {
            return (runner.State.X, runner.State.Y);
        }

        return (terrain.Width / 2, terrain.Height / 2);
    }

    /// <summary>Converts a Tales <see cref="WorldPoint"/> (X east, Y south, Z up) into Engine coordinates (X east, Y up, Z south).</summary>
    public static SpatialVec3 ToEnginePoint(WorldPoint point) => new(point.X, point.Z, point.Y);

    /// <summary>Converts an Engine point (X east, Y up, Z south) back into a Tales <see cref="WorldPoint"/> (X east, Y south, Z up).</summary>
    public static WorldPoint FromEnginePoint(string space, SpatialVec3 point) => new(space, point.X, point.Z, point.Y);

    /// <summary>Converts feet pose to Engine capsule center (lifted by half body height).</summary>
    public static SpatialVec3 ToEngineBodyCenter(WorldPoint feet, double bodyCenterHeight) =>
        new(feet.X, feet.Z + bodyCenterHeight, feet.Y);

    /// <summary>Converts Engine capsule center back to Tales feet pose.</summary>
    public static WorldPoint FromEngineBodyCenter(string space, SpatialVec3 center, double bodyCenterHeight) =>
        new(space, center.X, center.Z, center.Y - bodyCenterHeight);

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _sessionArea = null;
    }

    private Definition? Area(string space) => ((IDefinitionLookup)runner.Rules).Find(DefinitionTypes.Area.Name, space) as Definition;
}

/// <summary>The upright capsule (Engine axes, by its center) of a tactical body, or of the party when <paramref name="Body"/> is null.</summary>
internal sealed record BodyCapsule(Tactics.TacticalBody? Body, SpatialVec3 Center, double Radius, double Height);
