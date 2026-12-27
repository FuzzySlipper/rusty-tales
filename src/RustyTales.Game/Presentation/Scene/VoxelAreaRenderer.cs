using System.Collections.Concurrent;
using System.Numerics;
using Rusty.Engine;
using System.Diagnostics;
using System.Globalization;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws an area from voxels (the <c>voxels</c> kind): its map's edges as
/// thick walls and arches, and each cell's floor and ceiling at the heights its
/// voxel profile gives, held in an Engine spatial session and shown through a
/// retained directional voxel scene presentation.
/// Map doors are rendered as dedicated 0..1 UV-mapped 3D slab meshes animated
/// smoothly via Engine <see cref="ITweenService"/> (<c>voxels.door_motion</c> or
/// TS <c>tween_object</c> overrides) so opening/closing a door causes zero
/// static voxel mesh rebuild stall (#11874).
/// </summary>
public sealed partial class VoxelAreaRenderer : IAreaRenderer
{
    private const uint ChunkVoxels = 32;
    private const double DefaultDoorTweenSeconds = 0.30;

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly IdBlock _doorIds;
    private readonly IdBlock _meshPropIds;
    private readonly IdBlock _cubeLampIds;
    private readonly Dictionary<string, Appearance?> _meshPropAppearances = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _meshPropHandles = [];
    private readonly Dictionary<VoxelBlock, uint> _slots = [];
    private VoxelMatters? _matters;
    private readonly Dictionary<string, SurfaceSurfaceConfig> _surfaceConfigs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _clearSurfaces = new(StringComparer.Ordinal);
    private string? _configuredMaterialSurfacesKey;
    private string? _configuredMaterialOcclusionKey;
    private readonly Dictionary<string, string> _charredDoors = new(StringComparer.Ordinal);
    private ulong _voxelImpulseRevision;
    private Vector3? _lastWalkerPos;
    private VoxelField? _field;
    private readonly Dictionary<(int X, int Y, int Z), uint> _beforeEdits = [];
    private Dictionary<(int X, int Y, int Z), string?> _appliedVoxelEdits = [];
    private ulong _voxelEditRevision;
    private ulong _voxelDensityRevision;
    private readonly List<VoxelDensityBrush> _appliedDensityBrushes = [];
    private bool _hasAppliedDensityEdits;
    private readonly Dictionary<string, LiveDoor> _doors = new(StringComparer.Ordinal);
    private readonly List<PendingDoorTween> _pendingTweens = [];
    private string? _areaKey;
    private string? _key;
    private bool _sky;
    private bool _forceOpenTop;
    private AreaVoxels? _voxels;
    private Definition? _surfaceSet;
    private VoxelSurfaceMaterials? _materials;
    private Dictionary<string, string>? _worn;

    /// <summary>What the area's voxels were last built from.</summary>
    private VoxelPlan? _plan;
    private readonly Dictionary<string, DoorAppearanceEntry> _doorAppearances = new(StringComparer.Ordinal);
    private SpatialSession? _session;

    /// <summary>In a dressed area that breaks: the session bodies walk in, and the plain walls in it.</summary>
    private SpatialSession? _walkedSession;
    private VoxelWalked? _walked;
    private VoxelScenePresentation? _scene;
    private ulong _nextDoorOffset;
    private VoxelBreaks? _breaks;
    private VoxelCubeObjects? _cubeObjects;
    private ulong _voxelObjectRevision;

    /// <summary>How many slots the scene's materials were last given for.</summary>
    private int _boundSlots;

    /// <summary>The doors the kit draws, each leaf as it is made, and what they and the loose pieces are drawn in.</summary>
    private VoxelLeaves? _leaves;
    private readonly Dictionary<(VoxelPiece Piece, VoxelStyle Style, string Own, int Width, int Height, string? MainOverride), VoxelLeaf> _leafCuts = [];
    private VoxelBodyPresentation? _bodies;
    private VoxelBodyPresentationCreateRequest _bodyLook;

    /// <summary>The state's record of what fell, which this area was built with; another one (a load, a reset) builds it anew.</summary>
    private Dictionary<(int X, int Y, int Z), string?>? _falls;
    private FeatureState? _features;

    /// <summary>The state's edits of this area as last looked at. Where it has others (a load, a reset), all of them are looked at again.</summary>
    private Dictionary<(int X, int Y, int Z), string?>? _edits;

    /// <summary>
    /// The props and wall pieces whose breaking is told and hasn't been yet: their list in the area's data, their place in it, where their
    /// voxels stood, and the columns those are in.
    /// </summary>
    private readonly List<(string List, int Index, IReadOnlyCollection<(int X, int Y, int Z)> Places, AreaBlock Columns)> _whole = [];

    /// <summary>The columns where voxels changed since the last look at what broke.</summary>
    private AreaBlock? _touched;
    private string? _areaId;
    private bool _ownsSession;
    private CampaignRunner? _runner;

    internal static readonly Lock CostsLock = new();

    /// <summary>What the last area's load and its latest edits cost, one <c>name=value</c> each (the <c>tales.voxels</c> command).</summary>
    internal static readonly ConcurrentDictionary<string, double> Costs = new(StringComparer.Ordinal);

    private static readonly List<double> EditMilliseconds = [];

    internal static string CostReport()
    {
        List<string> lines = Costs.OrderBy(cost => cost.Key, StringComparer.Ordinal)
            .Select(cost => $"{cost.Key}={cost.Value.ToString("0.###", CultureInfo.InvariantCulture)}")
            .ToList();
        lock (CostsLock)
        {
            if (EditMilliseconds.Count > 0)
            {
                double[] sorted = [.. EditMilliseconds.Order()];
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"edits={sorted.Length} edit.median_ms={sorted[sorted.Length / 2]:0.###} edit.p95_ms={sorted[(int)((sorted.Length - 1) * 0.95)]:0.###} edit.worst_ms={sorted[^1]:0.###}"));
            }

            lines.AddRange(VoxelBreaks.SlowSolves.Select(slow => string.Create(CultureInfo.InvariantCulture, $"solve {slow.Milliseconds:0.0} ms {slow.What}")));
        }

        return string.Join('\n', lines);
    }

    private static T Timed<T>(string name, Func<T> work)
    {
        long start = Stopwatch.GetTimestamp();
        T result = work();
        Costs[name] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return result;
    }

    private sealed class DoorAppearanceEntry(Material material, MeshResource mesh, Appearance appearance) : IDisposable
    {
        public Material Material { get; } = material;

        public MeshResource Mesh { get; } = mesh;

        public Appearance Appearance { get; } = appearance;

        public void Dispose()
        {
            Appearance.Dispose();
            Mesh.Dispose();
            Material.Dispose();
        }
    }

    private sealed class LiveDoor(ulong objectId, Transform transform, bool isOpen, ulong transformSeq)
    {
        public ulong ObjectId { get; } = objectId;

        public Transform Transform { get; set; } = transform;

        public bool IsOpen { get; set; } = isOpen;

        public ulong TransformSeq { get; set; } = transformSeq;
    }

    private readonly record struct PendingDoorTween(ulong ObjectId, Transform From, Transform To, double Duration, string Easing);

    private readonly record struct SurfaceSurfaceConfig(VoxelSurfaceMode? Mode, SurfaceCharacter Character, bool HasCustomCharacter);

    public VoxelAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
        _doorIds = services.Ids.Objects.Reserve(4096);
        _meshPropIds = services.Ids.Objects.Reserve(2048);
        _cubeLampIds = services.Ids.Lights.Reserve(1024);
        _sounds = services.Sounds;
        _eye = services.Eye;
    }

    public string Kind => VoxelDomain.Kind;

    public SpatialSession? CollisionSession => _session;

    public ulong CollisionRevision { get; private set; }

    /// <summary>Total <c>BindWorldCollision</c> calls issued by <see cref="VoxelBreaks"/> (diagnostics &amp; tests, #12877).</summary>
    internal int BreaksCollisionBindCount => _breaks?.CollisionBindCount ?? 0;

    internal int LyingRubbleCountForTests => _breaks?.LyingCount ?? 0;

    internal void WakeLyingRubbleForTests(Vector3 at, float reach) => _breaks?.Wake(at, reach);

    /// <summary>Number of static voxel rebuilds performed for the current area (diagnostics &amp; tests).</summary>
    public int StaticVoxelBuildCount { get; private set; }

    /// <summary>Number of rebuilds of only the cells about what changed: a found secret, a changed wall piece (#12346).</summary>
    public int PartialVoxelBuildCount { get; private set; }

    /// <summary>Number of incremental sub-voxel edit batches applied without a full static rebuild (#11964).</summary>
    public int IncrementalVoxelEditCount { get; private set; }

    /// <summary>How many places the latest edits had to be compared at with what is shown.</summary>
    public int PlacesLastEdited { get; private set; }

    /// <summary>Number of incremental signed-density brush batches applied without a full static rebuild.</summary>
    public int IncrementalDensityEditCount { get; private set; }

    /// <summary>Number of incremental <c>RefreshScene</c> calls performed when edits reused already-bound material slots (#12284).</summary>
    public int PresentationRefreshCount { get; private set; }

    /// <summary>How often the Engine was told the surfaces' shapes, each time meshing the whole area again.</summary>
    public int MaterialSurfaceConfigureCount { get; private set; }

    /// <summary>Readout from the most recent <c>RefreshScene</c> call, if any (#12284).</summary>
    internal VoxelScenePresentationReadout? LastPresentationReadout { get; private set; }

    /// <summary>Number of runtime signed-density brushes currently applied to the spatial session.</summary>
    internal int AppliedDensityBrushCount => _appliedDensityBrushes.Count;

    /// <summary>Reads the live Engine density sample at (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) from the active spatial session.</summary>
    internal VoxelDensitySample? ReadDensityAt(int x, int y, int z)
    {
        if (_session is null)
        {
            return null;
        }

        ReadOnlyMemory<VoxelDensitySample> samples = _engine.Voxel.ReadDensities(new VoxelDensityReadRequest(_session, new VoxelAddress(x, y, z), 1, 1, 1));
        return samples.Length > 0 ? samples.Span[0] : null;
    }

    /// <summary>Reads the live voxel material slot at (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) in the active field (0 = empty).</summary>
    internal uint MaterialAt(int x, int y, int z) => _field is null ? 0 : _field[x, y, z];

    /// <summary>Active rendered door slab count in the current area (diagnostics &amp; tests).</summary>
    public int ActiveDoorCount => _doors.Count;

    /// <summary>Active placed/spawned cube objects in the current voxel area (diagnostics &amp; tests, #12802).</summary>
    public int ActiveCubeObjectCount => _cubeObjects?.Count ?? 0;

    /// <summary>Total active Engine voxel bodies owned by placed/spawned cube objects (diagnostics &amp; tests, #12802).</summary>
    public int ActiveCubeObjectBodyCount => _cubeObjects?.BodyCount ?? 0;

    /// <summary>Looks with pictures laid on them that placed/spawned cube objects are drawn in (diagnostics &amp; tests).</summary>
    public int ActiveCubeObjectPicturedLookCount => _cubeObjects?.PicturedLookCount ?? 0;

    /// <summary>Active lit lamps belonging to placed/spawned cube objects (diagnostics &amp; tests, #12802).</summary>
    public int ActiveCubeObjectLitLampCount => _cubeObjects?.LitLampCount ?? 0;

    /// <summary>Active static unbreakable <c>.glb</c> mesh props emitted in the current voxel area (diagnostics &amp; tests, #12816).</summary>
    public int ActiveMeshPropCount { get; private set; }

    internal (Vector3 Position, Vector3 LinearVelocity, bool Sleeping, int SolidCount)? InspectCubeObjectForTests(string objectId) =>
        _cubeObjects?.InspectForTests(objectId);

    internal VoxelBodyReference[] CubeObjectBodiesForTests(string objectId) =>
        _cubeObjects?.BodiesForTests(objectId) ?? [];

    internal VoxelBodyReference[] RegisteredFireBodiesForTests() =>
        _flows?.RegisteredFireBodiesForTests() ?? [];

    internal Matter? SlotMatterForTests(VoxelBlock block) =>
        _slots.TryGetValue(block, out uint slot) ? SlotMatters[slot] : null;

    internal int ConfiguredClearSlotCountForTests => ClearSlots().Length;

    internal bool IsDoorCharredForTests(string edgeKey) => _charredDoors.ContainsKey(edgeKey);

    internal Vector3 CurrentWindForTests => _flows?.CurrentWindForTests ?? Vector3.Zero;

    internal void ApplyFlowDamageForTests(ReadOnlyMemory<FireChange> burnt, ReadOnlyMemory<BlastBreak> broken)
    {
        if (_shown is not null)
        {
            ApplyFlowDamage(_shown, burnt, broken);
        }
    }

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        Definition area = ctx.Area;
        bool areaHasSky = area.Json.TryGetProperty("sky", out _);
        bool forceOpenTop = scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric;
        string areaKey = $"{AreaBuildKey.AreaIdentity(ctx.Set, ctx.Runner, area)}@{areaHasSky}@{forceOpenTop}";
        bool replaced = _session is not null && !_ownsSession && SharedSession(ctx) != _session;
        if (areaKey != _areaKey || replaced)
        {
            Leave();
            _areaKey = areaKey;
            _sky = areaHasSky;
            _forceOpenTop = forceOpenTop;
            Open(ctx);
        }

        _shown = ctx;

        // Static voxel key intentionally omits OpenedDoors so opening/closing a door triggers ZERO voxel edits (#11874).
        string key = AreaBuildKey.OfStaticVoxels(ctx.Set, ctx.Runner, area);
        if (key != _key || (_falls is not null && !ReferenceEquals(_falls, ctx.Runner.State.Features.VoxelFalls.GetValueOrDefault(area.QualifiedId))))
        {
            _key = key;
            Build(ctx);
        }

        // Building all of it took these up already.
        if (ctx.Runner.State.Features.VoxelEditRevision != _voxelEditRevision)
        {
            ApplyIncrementalVoxelEdits(ctx);
        }

        if (ctx.Runner.State.Features.VoxelDensityRevision != _voxelDensityRevision)
        {
            ApplyIncrementalDensityBrushes(ctx);
        }

        if (ctx.Runner.State.Features.VoxelObjectRevision != _voxelObjectRevision)
        {
            SyncCubeObjects(ctx, initialLoad: false);
        }

        if (ctx.Runner.State.Features.VoxelImpulseRevision != _voxelImpulseRevision)
        {
            ApplyVoxelImpulses(ctx);
        }

        RunFlows(ctx);
        ShowDoors(ctx, facts);
        ShowMeshes(ctx, facts);

        AreaVoxels voxels = _voxels!;
        return new AreaLayout(1f, voxels.EyeHeightInCells, voxels.Width, voxels.Height, null);
    }

    public void StartTweens()
    {
        if (_pendingTweens.Count == 0)
        {
            return;
        }

        foreach (PendingDoorTween pending in _pendingTweens)
        {
            SceneTweens.StartTransformTween(_engine, pending.ObjectId, pending.From, pending.To, pending.Duration, pending.Easing);
        }

        _pendingTweens.Clear();
    }

    public bool Tick(PlaybackFrames frames) => false;

    public void Step(float seconds)
    {
        _leaves?.Step(seconds);
        if (_shown is not null)
        {
            if (_shown.Runner.State.Features.VoxelImpulseRevision != _voxelImpulseRevision)
            {
                ApplyVoxelImpulses(_shown);
            }

            PushLooseByWalker(_shown);
        }

        StepFlows(seconds);
        IReadOnlyList<DynamicsAction>? sharedActions = _breaks is not null ? _cubeObjects?.TakePendingActions() : null;
        if (_breaks?.Step(seconds, hasExternalBodies: _cubeObjects is { BodyCount: > 0 }, extraActions: sharedActions) == true)
        {
            CollisionRevision++;
            _runner!.VoxelsChanged();
            _engine.VoxelScenePresentation.RefreshScene(_scene!);
        }

        if (_cubeObjects is not null && _runner is not null && _shown is not null)
        {
            _cubeObjects.Step(seconds, _runner, _shown.Area);
        }

        if (_runner is not null)
        {
            Costs["navigation_ms"] = _runner.NavigationBuildMilliseconds;
            Costs["navigation_builds"] = _runner.NavigationBuilds.Count;
            Costs["navigation_first_ms"] = _runner.NavigationBuilds.FirstOrDefault();
            Costs["navigation_worst_after_ms"] = _runner.NavigationBuilds.Skip(1).DefaultIfEmpty().Max();
            Costs["falling"] = _breaks?.FallingCount ?? 0;
            Costs["lying"] = _breaks?.LyingCount ?? 0;
            Costs["sounds"] = _sounds.Materials;
        }
    }

    public void Leave()
    {
        _pendingTweens.Clear();
        _doors.Clear();
        _nextDoorOffset = 0;
        foreach (DoorAppearanceEntry entry in _doorAppearances.Values)
        {
            entry.Dispose();
        }

        _doorAppearances.Clear();
        foreach (IDisposable handle in _meshPropHandles)
        {
            handle.Dispose();
        }

        _meshPropHandles.Clear();
        _meshPropAppearances.Clear();
        ActiveMeshPropCount = 0;
        KeepPieces();
        if (_features is not null)
        {
            _features.KeepFallenPieces = null;
        }

        _features = null;
        _falls = null;
        _flows?.Dispose();
        _flows = null;
        _shown = null;
        _cubeObjects?.Dispose();
        _cubeObjects = null;
        _voxelObjectRevision = 0;
        _breaks?.Dispose();
        _breaks = null;
        _leaves?.Dispose();
        _leaves = null;
        _leafCuts.Clear();
        _bodies?.Dispose();
        _bodies = null;
        _sounding.Clear();
        _sounds.Clear();
        _scene?.Dispose();
        _scene = null;
        if (_ownsSession)
        {
            _session?.Dispose();
        }

        _session = null;
        _walkedSession = null;
        _walked = null;
        _runner = null;
        _materials?.Dispose();
        _materials = null;
        _surfaceSet = null;
        _voxels = null;
        _field = null;
        _plan = null;
        _worn = null;
        _beforeEdits.Clear();
        _appliedVoxelEdits = [];
        _voxelEditRevision = 0;
        _voxelDensityRevision = 0;
        _appliedDensityBrushes.Clear();
        _hasAppliedDensityEdits = false;
        _slots.Clear();
        _boundSlots = 0;
        _matters = null;
        _surfaceConfigs.Clear();
        _clearSurfaces.Clear();
        _configuredMaterialSurfacesKey = null;
        _configuredMaterialOcclusionKey = null;
        _charredDoors.Clear();
        _voxelImpulseRevision = 0;
        _lastWalkerPos = null;
        _areaKey = null;
        _key = null;
        StaticVoxelBuildCount = 0;
        PartialVoxelBuildCount = 0;
        IncrementalVoxelEditCount = 0;
        IncrementalDensityEditCount = 0;
        PresentationRefreshCount = 0;
        MaterialSurfaceConfigureCount = 0;
        LastPresentationReadout = null;
    }

    public void ReleaseRetired()
    {
    }

    public void Dispose() => Leave();

    private void Open(GameAreaContext ctx)
    {
        Definition area = ctx.Area;
        Definition surfaceSet = VoxelAreaResolver.SurfaceSetOf(ctx.Rules, area)!;
        _surfaceSet = surfaceSet;
        AreaMap map = ctx.Runner.Grid.PlayerMap(area);
        _voxels = AreaVoxels.Read(ctx.Rules, area, map.Width, map.Height);
        double voxelMetres = _voxels.CellSize / _voxels.Resolution;
        _materials = VoxelSurfaceMaterials.Create(_engine, _art, ctx.Rules, ctx.Set, surfaceSet, voxelMetres, withTones: true);
        ReadSurfaceConfigs(surfaceSet);
        _worn = WornOf(surfaceSet);
        EnsureDoorAppearance(ctx, _voxels.DoorSurface);

        _runner = ctx.Runner;
        CreateSpatialSession(ctx);
    }

    /// <summary>The collision session a breakable area's voxels stand in, or null when this renderer keeps a session of its own.</summary>
    private static SpatialSession? SharedSession(GameAreaContext ctx) =>
        RustyTales.Presentation.Spatial.EngineSpatialBackend.NativeSessionOf(ctx.Runner.VoxelSession(ctx.Area));

    private void CreateSpatialSession(GameAreaContext ctx)
    {
        if (_voxels is null)
        {
            return;
        }

        VoxelSurfaceMode defaultMode = ParseSurfaceMode(_voxels.SurfaceMode);
        SpatialSession? shared = SharedSession(ctx);
        _walkedSession = RustyTales.Presentation.Spatial.EngineSpatialBackend.NativeWalkedOf(ctx.Runner.VoxelSession(ctx.Area));
        _ownsSession = shared is null;
        _session = shared ?? _engine.Spatial.CreateSession(new SpatialSessionConfig(1.0 / _voxels.Resolution, ChunkVoxels, defaultMode));
        if (_voxels.VertexOcclusion > 0f)
        {
            _engine.Voxel.ConfigureVertexOcclusion(new VoxelVertexOcclusionRequest(_session, _voxels.VertexOcclusion));
        }

        _configuredMaterialSurfacesKey = null;
        _configuredMaterialOcclusionKey = null;
    }

    private void ReadSurfaceConfigs(Definition surfaceSet)
    {
        _surfaceConfigs.Clear();
        _clearSurfaces.Clear();
        if (!surfaceSet.Json.TryGetProperty("surfaces", out System.Text.Json.JsonElement surfacesEl))
        {
            return;
        }

        foreach (System.Text.Json.JsonProperty entry in surfacesEl.EnumerateObject())
        {
            System.Text.Json.JsonElement json = entry.Value;
            bool isClear = (json.TryGetProperty("clear", out System.Text.Json.JsonElement clearEl) && clearEl.GetBoolean())
                || (json.TryGetProperty("alpha", out System.Text.Json.JsonElement alphaEl) && alphaEl.GetDouble() < 0.999);
            if (isClear)
            {
                _clearSurfaces.Add(entry.Name);
            }

            VoxelSurfaceMode? mode = json.TryGetProperty("surface_mode", out System.Text.Json.JsonElement modeEl)
                ? ParseSurfaceMode(modeEl.GetString()!)
                : null;
            bool hasPlacement = json.TryGetProperty("placement", out System.Text.Json.JsonElement placeEl);
            bool hasCrease = json.TryGetProperty("crease_angle", out System.Text.Json.JsonElement creaseEl);
            bool hasRoughness = json.TryGetProperty("vertex_roughness", out System.Text.Json.JsonElement roughEl);
            bool hasCustomChar = hasPlacement || hasCrease || hasRoughness;
            SurfaceCharacter character = hasCustomChar
                ? new SurfaceCharacter(
                    hasPlacement ? ParseVertexPlacement(placeEl.GetString()!) : VertexPlacement.Sharp,
                    hasCrease ? (float)Math.Clamp(creaseEl.GetDouble(), 0.0, 180.0) : 180f,
                    hasRoughness ? (float)Math.Clamp(roughEl.GetDouble(), 0.0, 0.5) : 0f)
                : SurfaceCharacter.Default;
            if (mode is not null || hasCustomChar)
            {
                _surfaceConfigs[entry.Name] = new SurfaceSurfaceConfig(mode, character, hasCustomChar);
            }
        }
    }

    private Appearance? EnsureDoorAppearance(GameAreaContext ctx, string surfaceName)
    {
        if (_surfaceSet is null)
        {
            return null;
        }

        if (_doorAppearances.TryGetValue(surfaceName, out DoorAppearanceEntry? existing))
        {
            return existing.Appearance;
        }

        if (!_surfaceSet.Json.TryGetProperty("surfaces", out System.Text.Json.JsonElement surfacesEl)
            || !surfacesEl.TryGetProperty(surfaceName, out _))
        {
            return _voxels is not null && !string.Equals(surfaceName, _voxels.DoorSurface, StringComparison.Ordinal)
                ? EnsureDoorAppearance(ctx, _voxels.DoorSurface)
                : null;
        }

        Material? mat = VoxelSurfaceMaterials.CreateDoorMaterial(_engine, _art, ctx.Rules, ctx.Set, _surfaceSet, surfaceName);
        if (mat is null)
        {
            return null;
        }

        MeshResource mesh = BoxMesh.CreateHingedDoorSlab(_engine.Graphics, mat);
        Appearance appearance = _engine.Graphics.CreateMeshAppearance(mesh);
        _doorAppearances[surfaceName] = new DoorAppearanceEntry(mat, mesh, appearance);
        return appearance;
    }

    /// <summary>Writes down the pieces that lie at an angle or still fall, while the state's record is the one they belong to.</summary>
    private void KeepPieces()
    {
        if (_features is null || _areaId is null)
        {
            return;
        }

        if (_breaks is not null && ReferenceEquals(_features.VoxelFalls.GetValueOrDefault(_areaId), _falls))
        {
            _features.FallenPieces[_areaId] = _breaks.Kept();
        }

        if (_cubeObjects is not null)
        {
            List<SavedVoxelObject> keptObjects = _cubeObjects.Save();
            if (keptObjects.Count > 0)
            {
                _features.SavedVoxelObjects[_areaId] = keptObjects;
            }
            else
            {
                _features.SavedVoxelObjects.Remove(_areaId);
            }
        }
    }

    /// <summary>Builds the area's static voxels as the party now knows it, only those about what changed when that is little.</summary>
    private void Build(GameAreaContext ctx)
    {
        if (_materials is null || _voxels is null)
        {
            return;
        }

        AreaMap map = ctx.Runner.Grid.PlayerMap(ctx.Area);
        AreaMap authored = ctx.Runner.Grid.Map(ctx.Area);
        VoxelPlan plan = new(
            _voxels,
            map,
            authored,
            _sky,
            FilterValidJambSurfaces(VoxelArchitecture.DoorJambSurfacesOf(map, authored, ctx.Area, ctx.Runner.State, _voxels)),
            VoxelDressing.Read(ctx.Rules, ctx.Runner.State, ctx.Area),
            _worn,
            forceOpenAll: _forceOpenTop);
        IReadOnlyList<AreaBlock>? parts = _field is null || _hasAppliedDensityEdits || !ReferenceEquals(_falls, FallsOf(ctx)) ? null : plan.ChangesSince(_plan!);
        _plan = plan;
        if (parts is null)
        {
            BuildAll(ctx);
        }
        else
        {
            BuildParts(ctx, parts);
        }
    }

    /// <summary>The state's record of what fell in the area, null in one that never breaks.</summary>
    private Dictionary<(int X, int Y, int Z), string?>? FallsOf(GameAreaContext ctx) =>
        !_ownsSession && _voxels!.Breakable ? ctx.Runner.State.Features.VoxelFalls.GetValueOrDefault(ctx.Area.QualifiedId) : null;

    private void BuildAll(GameAreaContext ctx)
    {
        // If density brushes were previously applied to this session, recreate it cleanly so reverted/reset
        // density fields never leave stale SDF values behind.
        if (_hasAppliedDensityEdits)
        {
            _scene?.Dispose();
            _scene = null;
            _flows?.Dispose();
            _flows = null;
            _session?.Dispose();
            _session = null;
            _field = null;
            _walked = null;
            _slots.Clear();
            _boundSlots = 0;
            _matters = null;
            _appliedDensityBrushes.Clear();
            _hasAppliedDensityEdits = false;
            CreateSpatialSession(ctx);
        }

        StaticVoxelBuildCount++;
        KeepPieces();
        FeatureState features = ctx.Runner.State.Features;
        string areaId = ctx.Area.QualifiedId;
        bool breaks = !_ownsSession && _voxels!.Breakable;
        bool fellBefore = features.VoxelFalls.ContainsKey(areaId);
        if (breaks && !fellBefore)
        {
            features.VoxelFalls[areaId] = [];
        }

        (_features, _areaId, _falls) = (features, areaId, FallsOf(ctx));
        bool hasCubeObjects = _voxels!.Objects.Count > 0
            || (features.DynamicVoxelObjects.TryGetValue(areaId, out List<DynamicVoxelObject>? dynObjs) && dynObjs.Count > 0);
        List<VoxelCarve> cuts = (breaks || hasCubeObjects) ? TakeCuts(features, areaId) : [];
        if (breaks)
        {
            foreach (VoxelDoorSpec door in cuts.Count > 0 ? DoorsNow(ctx).Where(door => IsReached(door, cuts)).ToList() : [])
            {
                ctx.Runner.Doors.Break(ctx.Area, door.Edge);
            }

            foreach (VoxelCarve cut in cuts)
            {
                ClearFallen(cut, at => _falls![at] = null);
            }
        }

        lock (CostsLock)
        {
            EditMilliseconds.Clear();
        }

        _beforeEdits.Clear();
        _appliedVoxelEdits = (features.VoxelEdits.GetValueOrDefault(areaId) ?? [])
            .Where(edit => edit.Value is not null || !Stays(edit.Key.X, edit.Key.Y, edit.Key.Z))
            .ToDictionary(edit => edit.Key, edit => edit.Value);
        _voxelEditRevision = features.VoxelEditRevision;
        _edits = features.VoxelEdits.GetValueOrDefault(areaId);
        features.VoxelsWritten.Remove(areaId);
        VoxelPlan plan = _plan!;
        Dictionary<string, HashSet<(int X, int Y, int Z)>> placed = new(StringComparer.Ordinal);
        Task<VoxelField>? plain = _walkedSession is null ? null : Task.Run(() => plan.Walked(plan.Cells));
        (VoxelField built, List<(int X, int Y, int Z)> changed) = Timed("load.generate_ms", () => Fresh(ctx, plan.Cells, plan.Cells, placed));
        Costs["voxel_places"] = (double)built.Columns.Size * (built.Top - built.Bottom);
        if (_field is null)
        {
            Costs["load.engine_ms"] = 0;
            Costs["load.mesh_cpu_ms"] = 0;
            Timed("load.admit_ms", () =>
            {
                AdmitChunks(_session!, built.Columns, built.Top, (x, y, z, into) => CopyChunk(built, x, y, z, into), receipt =>
                {
                    Costs["load.mesh_cpu_ms"] += receipt.MeshMicroseconds / 1000.0;
                    Costs["chunks"] = receipt.ResidentChunkCount;
                    Costs["solid_voxels"] = receipt.ResidentSolidVoxelCount;
                });
                return 0;
            });
        }
        else
        {
            ApplyEdits(_session!, Differences(_field, built, built.Columns));
        }

        _field = built;
        if (plain is not null)
        {
            Timed("load.walked_ms", () =>
            {
                FillWalked(WalkedOf(built, plain.Result, changed));
                return 0;
            });
        }

        _whole.Clear();
        for (int i = 0; breaks && i < _voxels!.Props.Count; i++)
        {
            VoxelProp prop = _voxels.Props[i];
            if (prop.TellsBreak && !features.BrokenProps.Contains(AreaVoxels.PropBreakKey(ctx.Area.QualifiedId, prop.ExplicitId, prop.X, prop.Y, prop.Hangs)))
            {
                AddWhole("props", prop.SourceIndex >= 0 ? prop.SourceIndex : i, VoxelProps.PlacesOf(_voxels, prop).Keys);
            }
        }

        AddWholePieces(placed);
        _breaks?.LeaveCollision();
        _breaks?.Dispose();
        features.KeepFallenPieces = KeepPieces;
        _breaks = !breaks ? null : new VoxelBreaks(_engine, _session!, ctx.Runner.VoxelSession(ctx.Area)!, built, _voxels!)
        {
            Falls = _falls!,
            NameOf = NameOf,
            SlotOf = name => Slot(VoxelBlock.Named(name)),
            Changed = Follow,
            CollisionChanged = () => CollisionRevision++,
            Matters = SlotMatters,
            Standing = () => ctx.Runner.World.Occupants(ctx.Area.QualifiedId).Select(who => new Vector3((float)who.Pose.Point.X, (float)who.Pose.Point.Z, (float)who.Pose.Point.Y)),
        };
        if (_breaks is not null)
        {
            _breaks.Restore(features.FallenPieces.GetValueOrDefault(areaId) ?? []);
            if (cuts.Count > 0)
            {
                _breaks.Hit(cuts);
            }

            if (!fellBefore || cuts.Count > 0)
            {
                // Cut where nothing fell yet (headless run or cross-area carve while away): what the cuts left loose falls now.
                VoxelAddress[] cleared = [.. _appliedVoxelEdits.Where(edit => edit.Value is null).Select(edit => new VoxelAddress(edit.Key.X, edit.Key.Y, edit.Key.Z))];
                if (cleared.Length > 0)
                {
                    _breaks.Cut(cleared);
                    VoxelKitDomain.PutOut(ctx.Runner, ctx.Area);
                }
            }

            TellBrokenProps(ctx);
            ctx.Runner.VoxelsChanged();
        }

        List<VoxelDensityBrush>? runtimeBrushes = features.VoxelDensityBrushes.GetValueOrDefault(areaId);
        List<VoxelDensityEdit> densityEdits = [];
        foreach (VoxelDensityBrush brush in _voxels!.Brushes)
        {
            densityEdits.Add(ToDensityEdit(brush));
        }

        if (runtimeBrushes is not null)
        {
            foreach (VoxelDensityBrush brush in runtimeBrushes)
            {
                densityEdits.Add(ToDensityEdit(brush));
            }
        }

        if (densityEdits.Count > 0)
        {
            Sculpt(densityEdits.ToArray());
        }

        _appliedDensityBrushes.Clear();
        if (runtimeBrushes is not null)
        {
            _appliedDensityBrushes.AddRange(runtimeBrushes);
        }

        _voxelDensityRevision = features.VoxelDensityRevision;
        _breaks?.WarmCollision();
        _cubeObjects?.Dispose();
        _cubeObjects = null;
        SyncCubeObjects(ctx, initialLoad: true);
        if (cuts.Count > 0 && _cubeObjects?.Hit(cuts, ctx.Runner, ctx.Area) == true)
        {
            _flows?.SetFireBodies(_cubeObjects.BurnableBodies());
        }

        BindLeaves(ctx);
        SyncSceneMaterials();
        CollisionRevision++;
    }

    private void SyncCubeObjects(GameAreaContext ctx, bool initialLoad)
    {
        if (_voxels is null || _surfaceSet is null || _session is null)
        {
            return;
        }

        FeatureState features = ctx.Runner.State.Features;
        _voxelObjectRevision = features.VoxelObjectRevision;
        bool hasAny = _voxels.Objects.Count > 0
            || (features.DynamicVoxelObjects.TryGetValue(ctx.Area.QualifiedId, out List<DynamicVoxelObject>? dyn) && dyn.Count > 0);
        if (!hasAny && _cubeObjects is null)
        {
            return;
        }

        if (_cubeObjects is null)
        {
            _cubeObjects = new VoxelCubeObjects(
                _engine,
                _session,
                _breaks?.World,
                _art,
                _cubeLampIds,
                _voxels,
                _surfaceSet,
                Slot,
                NameOf,
                SlotMatters);
            _cubeObjects.WarmCollision();
        }
        features.KeepFallenPieces = KeepPieces;
        _cubeObjects.Sync(ctx.Rules, ctx.Set, ctx.Runner, ctx.Area, initialLoad);
        if (_slots.Count != _boundSlots || (_cubeObjects.Count > 0 && _bodies is null))
        {
            SyncSceneMaterials();
        }
        else if (_bodies is not null)
        {
            _cubeObjects.Show(_bodies, _bodyLook);
        }

        if (_flows is not null)
        {
            _cubeObjects.Water = _flows.WaterPlace;
            _flows.Follow(_breaks, _cubeObjects.World);
            _flows.SetFireBodies(_cubeObjects.BurnableBodies());
        }
    }

    private void ApplyVoxelImpulses(GameAreaContext ctx)
    {
        FeatureState features = ctx.Runner.State.Features;
        _voxelImpulseRevision = features.VoxelImpulseRevision;
        string areaId = ctx.Area.QualifiedId;
        List<VoxelImpulse> pending = [.. features.VoxelImpulses.Where(imp => string.Equals(imp.Area, areaId, StringComparison.Ordinal))];
        if (pending.Count == 0)
        {
            return;
        }

        features.VoxelImpulses.RemoveAll(pending.Contains);
        foreach (VoxelImpulse imp in pending)
        {
            Vector3 engineAt = new((float)imp.X, (float)imp.Z, (float)imp.Y);
            Vector3 engineImpulse = new((float)imp.ImpulseX, (float)imp.ImpulseZ, (float)imp.ImpulseY);
            _cubeObjects?.Push(engineAt, (float)imp.Radius, engineImpulse);
            _breaks?.Push(engineAt, (float)imp.Radius, engineImpulse);
        }
    }

    private void PushLooseByWalker(GameAreaContext ctx)
    {
        if (_cubeObjects is null || _cubeObjects.Count == 0 || !ContinuousAreaConfig.IsContinuous(ctx.Area))
        {
            _lastWalkerPos = null;
            return;
        }

        ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(ctx.Area);
        if (!cfg.PushLooseObjects || ContinuousWorldDomain.Find(ctx.Runner.State.Domains) is not ContinuousPoseState pose)
        {
            _lastWalkerPos = null;
            return;
        }

        Vector3 feet = new((float)pose.X, (float)pose.Z, (float)pose.Y);
        if (_lastWalkerPos is Vector3 prev)
        {
            Vector3 delta = feet - prev;
            if (delta.LengthSquared() is > 1e-6f and < 9f)
            {
                _cubeObjects.PushByWalker(feet, delta, (float)cfg.BodyRadius, (float)cfg.BodyHeight);
            }
        }

        _lastWalkerPos = feet;
    }

    /// <summary>Builds the voxels of some blocks of cells anew, as <see cref="BuildAll"/> makes them, and leaves the rest.</summary>
    private void BuildParts(GameAreaContext ctx, IReadOnlyList<AreaBlock> parts)
    {
        long started = Stopwatch.GetTimestamp();
        VoxelPlan plan = _plan!;
        PartialVoxelBuildCount++;
        Dictionary<string, HashSet<(int X, int Y, int Z)>> placed = new(StringComparer.Ordinal);
        List<VoxelEdit> edits = [];
        foreach (AreaBlock part in parts)
        {
            AreaBlock cells = part.Grown(plan.Around, plan.Cells);
            AreaBlock columns = part.Columns(_voxels!.Resolution);
            (VoxelField built, List<(int X, int Y, int Z)> changed) = Fresh(ctx, part, cells, placed);
            edits.AddRange(Differences(_field!, built, columns));
            _walked?.Become(WalkedOf(built, plan.Walked(cells), changed).Solids, columns);
        }

        foreach (VoxelEdit edit in edits)
        {
            _field![(int)edit.Address.X, (int)edit.Address.Y, (int)edit.Address.Z] = edit.MaterialSlot;
        }

        ApplyEdits(_session!, edits);
        bool wallsMoved = _walked is null ? edits.Count > 0 : PublishWalked();

        // A piece laid anew stands elsewhere now, and one that is gone stands nowhere.
        HashSet<string> laid = [.. (plan.Dressing?.Laid ?? []).Select(piece => piece.Id).OfType<string>()];
        _whole.RemoveAll(whole => whole.List == "pieces" && _voxels!.Pieces[whole.Index].Id is string id && (placed.ContainsKey(id) || !laid.Contains(id)));
        AddWholePieces(placed);
        if (_breaks is not null)
        {
            _breaks.SceneChanged();
            TellBrokenProps(ctx);
            if (wallsMoved)
            {
                ctx.Runner.VoxelsChanged();
            }
        }

        BindLeaves(ctx);
        ShowEdits();
        Costs["part.ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Costs["part.cells"] = parts.Sum(part => part.Size);
        Costs["part.voxels"] = edits.Count;
    }

    /// <summary>
    /// The voxels of <paramref name="cells"/> with all that play did to them: the doors that broke, the cuts and what fell.
    /// Also lists where a voxel went or came to stand by that, and notes what each cut in <paramref name="part"/> went through.
    /// </summary>
    private (VoxelField Field, List<(int X, int Y, int Z)> Changed) Fresh(
        GameAreaContext ctx,
        AreaBlock part,
        AreaBlock cells,
        Dictionary<string, HashSet<(int X, int Y, int Z)>> placed)
    {
        VoxelField built = _plan!.Shown(Slot, cells, placed);
        List<(int X, int Y, int Z)> changed = [];
        foreach (VoxelDoorSpec door in DoorsNow(ctx).Where(door => ctx.Runner.State.Features.BrokenDoors.Contains(door.EdgeKey)))
        {
            StandDoor(built, door, (x, y, z, _) => changed.Add((x, y, z)));
        }

        AreaBlock columns = part.Columns(_voxels!.Resolution);
        foreach (((int x, int y, int z), string? surface) in _appliedVoxelEdits.Where(edit => built.Contains(edit.Key.X, edit.Key.Y, edit.Key.Z)))
        {
            uint before = built[x, y, z];
            if (columns.Contains(x, z))
            {
                _beforeEdits[(x, y, z)] = before;
            }

            if (before != 0)
            {
                built[x, y, z] = surface is null ? 0 : Slot(VoxelBlock.Named(surface));
                if (surface is null)
                {
                    changed.Add((x, y, z));
                }
            }
        }

        foreach (((int x, int y, int z), string? name) in (_falls ?? []).Where(fall => built.Contains(fall.Key.X, fall.Key.Y, fall.Key.Z)))
        {
            built[x, y, z] = name is null ? 0 : Slot(VoxelBlock.Named(name));
            changed.Add((x, y, z));
        }

        return (built, changed);
    }

    /// <summary>Notes of the wall pieces that stand at <paramref name="placed"/> those whose breaking is still to be told.</summary>
    private void AddWholePieces(Dictionary<string, HashSet<(int X, int Y, int Z)>> placed)
    {
        for (int i = 0; _falls is not null && i < _voxels!.Pieces.Count; i++)
        {
            VoxelPlacedPiece piece = _voxels.Pieces[i];
            if (piece.TellsBreak
                && placed.TryGetValue(piece.Id, out HashSet<(int X, int Y, int Z)>? places)
                && !_features!.BrokenProps.Contains(BoardObjects.KeyOf(_areaId!, piece.Id)))
            {
                AddWhole("pieces", i, places);
            }
        }
    }

    private void AddWhole(string list, int index, IReadOnlyCollection<(int X, int Y, int Z)> places)
    {
        if (places.Count > 0)
        {
            _whole.Add((list, index, places, places.Select(at => new AreaBlock(at.X, at.Z, at.X + 1, at.Z + 1)).Aggregate((all, one) => all.With(one))));
        }
    }

    /// <summary>Gives the doors' voxels their slots, so that they are bound with the walls' before a door is hung.</summary>
    private void BindLeaves(GameAreaContext ctx)
    {
        foreach (VoxelLeaf leaf in DoorsNow(ctx).Select(door => LeafOf(door)).OfType<VoxelLeaf>().Distinct())
        {
            _leaves ??= new VoxelLeaves(_engine, _voxels!.Resolution, Slot);
            leaf.Slots(Slot);
        }
    }

    /// <summary>The surfaces whose outer edges wear to another, with that one.</summary>
    private static Dictionary<string, string> WornOf(Definition surfaceSet) =>
        surfaceSet.Json.GetProperty("surfaces").EnumerateObject()
            .Where(surface => surface.Value.TryGetProperty("worn", out _))
            .ToDictionary(surface => surface.Name, surface => surface.Value.GetProperty("worn").GetString()!, StringComparer.Ordinal);

    private void Sculpt(VoxelDensityEdit[] edits)
    {
        _engine.Voxel.ApplyDensityEdits(new VoxelDensityTransaction(_session!, edits));
        if (_walkedSession is not null)
        {
            _engine.Voxel.ApplyDensityEdits(new VoxelDensityTransaction(_walkedSession, edits));
        }

        _hasAppliedDensityEdits = true;
        CollisionRevision++;
    }

    /// <summary>The walls bodies meet: the <paramref name="plain"/> ones, with what play has <paramref name="changed"/> of those <paramref name="shown"/>.</summary>
    private VoxelWalked WalkedOf(VoxelField shown, VoxelField plain, List<(int X, int Y, int Z)> changed)
    {
        VoxelWalked walked = new(new VoxelSolids(plain), _plan!.Dressing!.Deepest);
        foreach ((int x, int y, int z) in changed)
        {
            walked.Follow(shown, x, y, z);
        }

        walked.TakeChanges();
        return walked;
    }

    /// <summary>Puts all the walls bodies meet into their session.</summary>
    private void FillWalked(VoxelWalked now)
    {
        if (_walked is not null)
        {
            _walked.Become(now.Solids, now.Solids.Columns);
            PublishWalked();
            return;
        }

        _walked = now;
        AdmitChunks(_walkedSession!, now.Solids.Columns, now.Solids.Top, (x, y, z, into) => CopyChunk(now.Solids, x, y, z, into), _ => { });
    }

    /// <summary>Changes the walls bodies meet as the voxels shown just did, and notes where that was.</summary>
    private void Follow(IEnumerable<VoxelAddress> changed)
    {
        foreach (VoxelAddress at in changed)
        {
            (int x, int y, int z) = ((int)at.X, (int)at.Y, (int)at.Z);
            AreaBlock column = new(x, z, x + 1, z + 1);
            _touched = _touched?.With(column) ?? column;
            _walked?.Follow(_field!, x, y, z);
        }

        if (_walked is not null)
        {
            PublishWalked();
        }
    }

    /// <summary>Tells the Engine what changed of the walls bodies meet. True when anything did.</summary>
    private bool PublishWalked()
    {
        VoxelEdit[] edits = _walked!.TakeChanges();
        ApplyEdits(_walkedSession!, edits);
        return edits.Length > 0;
    }

    private void ApplyEdits(SpatialSession session, IReadOnlyCollection<VoxelEdit> edits)
    {
        if (edits.Count > 0)
        {
            _engine.Voxel.ApplyEdits(new VoxelEditTransaction(session, edits.ToArray()));
            if (ReferenceEquals(session, _session))
            {
                CollisionRevision++;
            }
        }
    }

    /// <summary>Copies a chunk's voxels, given its lowest one, in the Engine's order (x fastest, then y, then z); false when it is all air.</summary>
    private delegate bool ChunkCopy(int x, int y, int z, Span<uint> into);

    /// <summary>Loads a fresh session with whole chunks, leaving out those with nothing in them.</summary>
    private void AdmitChunks(SpatialSession session, AreaBlock columns, int top, ChunkCopy copy, Action<VoxelResidencyReceipt> sent)
    {
        const int Edge = (int)ChunkVoxels;
        const int PerChunk = Edge * Edge * Edge;
        const int PerCall = 128;
        uint[] slots = new uint[PerChunk * PerCall];
        List<VoxelResidencyOperation> chunks = [];

        void Send()
        {
            if (chunks.Count > 0)
            {
                long start = Stopwatch.GetTimestamp();
                VoxelResidencyReceipt receipt = _engine.Voxel.ApplyResidency(new VoxelResidencyTransaction(session, chunks.ToArray(), slots.AsMemory(0, chunks.Count * PerChunk)));
                Costs["load.engine_ms"] += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                sent(receipt);
                chunks.Clear();
            }
        }

        int layers = ((top - 1) / Edge) + 1;
        for (int cz = 0; cz * Edge < columns.South; cz++)
        {
            for (int cx = 0; cx * Edge < columns.East; cx++)
            {
                for (int cy = -1; cy < layers; cy++)
                {
                    int start = chunks.Count * PerChunk;
                    Span<uint> into = slots.AsSpan(start, PerChunk);
                    if (copy(cx * Edge, cy * Edge, cz * Edge, into))
                    {
                        chunks.Add(new VoxelResidencyOperation(VoxelResidencyOperationKind.Admit, new VoxelChunkIdentity(cx, cy, cz), (uint)start, PerChunk));
                        if (chunks.Count == PerCall)
                        {
                            Send();
                        }
                    }
                }
            }
        }

        Send();
    }

    private static bool CopyChunk(VoxelSolids solids, int x0, int y0, int z0, Span<uint> into)
    {
        const int Edge = (int)ChunkVoxels;
        into.Clear();
        bool any = false;
        int low = Math.Max(y0, solids.Bottom);
        int high = Math.Min(y0 + Edge, solids.Top);
        for (int z = z0; z < Math.Min(z0 + Edge, solids.Columns.South); z++)
        {
            for (int x = x0; x < Math.Min(x0 + Edge, solids.Columns.East); x++)
            {
                ReadOnlySpan<ulong> column = solids.Column(x, z);
                int at = (x - x0) + (Edge * Edge * (z - z0));
                for (int y = low; y < high; y++)
                {
                    int bit = y - solids.Bottom;
                    if ((column[bit >> 6] & (1UL << (bit & 63))) != 0)
                    {
                        into[at + (Edge * (y - y0))] = VoxelWalked.Slot;
                        any = true;
                    }
                }
            }
        }

        return any;
    }

    private static bool CopyChunk(VoxelField field, int x0, int y0, int z0, Span<uint> into)
    {
        const int Edge = (int)ChunkVoxels;
        into.Clear();
        bool any = false;
        int low = Math.Max(y0, field.Bottom);
        int high = Math.Min(y0 + Edge, field.Top);
        for (int z = z0; z < Math.Min(z0 + Edge, field.Columns.South); z++)
        {
            for (int x = x0; x < Math.Min(x0 + Edge, field.Columns.East); x++)
            {
                ReadOnlySpan<ushort> column = field.Column(x, z);
                int at = (x - x0) + (Edge * Edge * (z - z0));
                for (int y = low; y < high; y++)
                {
                    ushort slot = column[y - field.Bottom];
                    into[at + (Edge * (y - y0))] = slot;
                    any |= slot != 0;
                }
            }
        }

        return any;
    }

    /// <summary>The edits that turn the voxels of <paramref name="was"/> into those of <paramref name="now"/> in some columns.</summary>
    private static List<VoxelEdit> Differences(VoxelField was, VoxelField now, AreaBlock columns)
    {
        bool sameHeight = was.Bottom == now.Bottom && was.Top == now.Top;
        List<VoxelEdit> edits = [];
        for (int z = columns.North; z < columns.South; z++)
        {
            for (int x = columns.West; x < columns.East; x++)
            {
                if (sameHeight && was.Column(x, z).SequenceEqual(now.Column(x, z)))
                {
                    continue;
                }

                for (int y = Math.Min(was.Bottom, now.Bottom); y < Math.Max(was.Top, now.Top); y++)
                {
                    uint slot = now[x, y, z];
                    if (was[x, y, z] != slot)
                    {
                        edits.Add(new VoxelEdit(slot == 0 ? VoxelEditKind.Clear : VoxelEditKind.Set, new VoxelAddress(x, y, z), slot));
                    }
                }
            }
        }

        return edits;
    }

    /// <summary>Applies only newly carved or scorched sub-voxels incrementally onto the existing spatial session (#11964).</summary>
    private void ApplyIncrementalVoxelEdits(GameAreaContext ctx)
    {
        if (_materials is null || _session is null || _field is null)
        {
            return;
        }

        _voxelEditRevision = ctx.Runner.State.Features.VoxelEditRevision;
        string areaId = ctx.Area.QualifiedId;
        Dictionary<(int X, int Y, int Z), string?>? targetEdits =
            ctx.Runner.State.Features.VoxelEdits.GetValueOrDefault(areaId);

        List<VoxelCarve> cuts = TakeCuts(ctx.Runner.State.Features, areaId);
        if (_breaks?.Hit(cuts) == true)
        {
            ctx.Runner.VoxelsChanged();
        }

        if (_cubeObjects?.Hit(cuts, ctx.Runner, ctx.Area) == true)
        {
            _flows?.SetFireBodies(_cubeObjects.BurnableBodies());
        }

        long started = Stopwatch.GetTimestamp();
        List<VoxelEdit> delta = [];
        List<(VoxelAddress At, uint Slot)> gone = [];
        BreakDoors(ctx, cuts, delta);

        // Where a voxel went or a broken door's stands. One that only changes its look is no matter to bodies: relief stays out of
        // their way whatever is painted on it.
        List<VoxelAddress> moved = [.. delta.Select(edit => edit.Address)];
        AreaBlock? standAgain = null;

        void Write((int x, int y, int z) at, uint slot)
        {
            uint before = _field![at.x, at.y, at.z];
            if (before != slot && !(slot == 0 && Stays(at.x, at.y, at.z)))
            {
                _field[at.x, at.y, at.z] = slot;
                if (slot == 0 && cuts.Count > 0)
                {
                    gone.Add((new VoxelAddress(at.x, at.y, at.z), before));
                }

                if (_falls?.ContainsKey(at) == true)
                {
                    _falls[at] = slot == 0 ? null : _breaks!.NameOf(slot);
                }

                VoxelAddress address = new(at.x, at.y, at.z);
                delta.Add(new VoxelEdit(slot == 0 ? VoxelEditKind.Clear : VoxelEditKind.Set, address, slot));
                if (slot == 0)
                {
                    moved.Add(address);
                }
                else if (before == 0)
                {
                    AreaBlock cell = new(at.x / _voxels!.Resolution, at.z / _voxels.Resolution, (at.x / _voxels.Resolution) + 1, (at.z / _voxels.Resolution) + 1);
                    standAgain = standAgain?.With(cell) ?? cell;
                }
            }
        }

        // What came to rest where an earlier cut went is no new edit, so the cuts themselves take it away.
        foreach (VoxelCarve cut in _falls is null ? [] : cuts)
        {
            ClearFallen(cut, at => Write(at, 0));
        }

        foreach ((int x, int y, int z) coord in TakeWritten(ctx.Runner.State.Features, areaId, targetEdits))
        {
            bool applied = _appliedVoxelEdits.TryGetValue(coord, out string? shown);
            if (targetEdits is null || !targetEdits.TryGetValue(coord, out string? surface))
            {
                // Taken back (set_voxels with reset): what stood there before stands again.
                if (applied)
                {
                    _appliedVoxelEdits.Remove(coord);
                    Write(coord, _beforeEdits.GetValueOrDefault(coord));
                    _beforeEdits.Remove(coord);
                }

                continue;
            }

            if (applied && string.Equals(shown, surface, StringComparison.Ordinal))
            {
                continue;
            }

            uint before = _beforeEdits.TryGetValue(coord, out uint known) ? known : _field![coord.x, coord.y, coord.z];
            if (_falls is not null && (before == 0 || (surface is null && Stays(coord.x, coord.y, coord.z))))
            {
                // A cut covers mostly air, and some of what never breaks, where it changes nothing: that is not worth keeping in
                // the save.
                targetEdits.Remove(coord);
                continue;
            }

            _appliedVoxelEdits[coord] = surface;
            _beforeEdits[coord] = before;
            if (surface is null)
            {
                Write(coord, 0);
            }
            else if (before != 0)
            {
                Write(coord, Slot(VoxelBlock.Named(surface)));
            }
        }

        if (delta.Count > 0)
        {
            VoxelEditTransaction tx = new(_session, delta.ToArray());
            if (cuts.Count > 0)
            {
                tx = tx with
                {
                    Debris = new VoxelDebris(VoxelBreaks.MostDebris),
                    DebrisMatters = SlotMatters.Table.Debris,
                };
            }

            _engine.Voxel.ApplyEdits(tx);
            CollisionRevision++;
            _cubeObjects?.SceneChanged();
            Follow(moved);
            IncrementalVoxelEditCount++;
            SoundCut(gone);
            LetGo([.. delta.Where(edit => edit.Kind == VoxelEditKind.Clear).Select(edit => edit.Address)], apart: true);
            ShowEdits();
            lock (CostsLock)
            {
                EditMilliseconds.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            Costs["edit.voxels"] = delta.Count;
        }

        if (_walked is not null && standAgain is AreaBlock cells)
        {
            // A script set voxels where some had been cut. What bodies meet there follows from the walls as they were drawn.
            BuildParts(ctx, [cells]);
        }
    }

    /// <summary>
    /// Takes the places whose edit may be another than what is shown: those written since the last look, or all where the state now has
    /// other edits.
    /// </summary>
    private IReadOnlyCollection<(int X, int Y, int Z)> TakeWritten(FeatureState features, string areaId, Dictionary<(int X, int Y, int Z), string?>? edits)
    {
        features.VoxelsWritten.Remove(areaId, out List<(int X, int Y, int Z)>? written);
        IReadOnlyCollection<(int X, int Y, int Z)> places = ReferenceEquals(edits, _edits)
            ? written ?? []
            : [.. _appliedVoxelEdits.Keys.Union(edits?.Keys.AsEnumerable() ?? [])];
        _edits = edits;
        PlacesLastEdited = places.Count;
        return places;
    }

    /// <summary>
    /// Hands the game each prop and wall piece of which less than half still stands in its place. With <paramref name="touched"/>, only
    /// those that have a part in these columns are counted.
    /// </summary>
    private void TellBrokenProps(GameAreaContext ctx, AreaBlock? touched = null)
    {
        _whole.RemoveAll(whole =>
        {
            if (touched is AreaBlock columns && !whole.Columns.Meets(columns))
            {
                return false;
            }

            bool broken = whole.Places.Count(at => _field![at.X, at.Y, at.Z] != 0) * 2 < whole.Places.Count;
            if (broken)
            {
                ctx.Runner.State.Features.PropsToBreak.Add((ctx.Area, whole.List, whole.Index));
            }

            return broken;
        });
        _touched = null;
    }

    /// <summary>Whether a voxel stays whatever hits it: in a breakable area the floor, the ceiling and the outer cells.</summary>
    private bool Stays(int x, int y, int z) => _falls is not null && _voxels!.IsBreakableProtected(x, y, z);

    /// <summary>Takes the cuts that wait for an area.</summary>
    private static List<VoxelCarve> TakeCuts(FeatureState features, string areaId)
    {
        List<VoxelCarve> cuts = [.. features.VoxelCarves.Where(cut => string.Equals(cut.Area, areaId, StringComparison.Ordinal))];
        features.VoxelCarves.RemoveAll(cuts.Contains);
        return cuts;
    }

    /// <summary>Hands over the places in a cut where something fallen came to rest and may be taken away.</summary>
    private void ClearFallen(VoxelCarve cut, Action<(int X, int Y, int Z)> clear)
    {
        double r = _voxels!.Resolution;
        (double cx, double cy, double cz, double reach) = (cut.X * r, cut.Z * r, cut.Y * r, cut.Radius * r);
        for (int z = (int)Math.Floor(cz - reach); z <= cz + reach; z++)
        {
            for (int x = (int)Math.Floor(cx - reach); x <= cx + reach; x++)
            {
                for (int y = (int)Math.Floor(cy - reach); y <= cy + reach; y++)
                {
                    (double dx, double dy, double dz) = (x + 0.5 - cx, y + 0.5 - cy, z + 0.5 - cz);
                    if ((dx * dx) + (dy * dy) + (dz * dz) <= reach * reach && _falls!.GetValueOrDefault((x, y, z)) is not null && !Stays(x, y, z))
                    {
                        clear((x, y, z));
                    }
                }
            }
        }
    }

    /// <summary>Stands voxels in place of each shut door the cuts reach, for the cuts to go through.</summary>
    private void BreakDoors(GameAreaContext ctx, List<VoxelCarve> cuts, List<VoxelEdit> delta)
    {
        if (_breaks is null || cuts.Count == 0)
        {
            return;
        }

        foreach (VoxelDoorSpec door in DoorsNow(ctx))
        {
            if (!IsReached(door, cuts) || !ctx.Runner.Doors.Break(ctx.Area, door.Edge))
            {
                continue;
            }

            StandDoor(_field!, door, (x, y, z, slot) =>
            {
                if (!_appliedVoxelEdits.ContainsKey((x, y, z)))
                {
                    delta.Add(new VoxelEdit(VoxelEditKind.Set, new VoxelAddress(x, y, z), slot));
                }
            });
        }
    }

    /// <summary>What the slots in use are of.</summary>
    private VoxelMatters SlotMatters => _matters ??= new VoxelMatters(_surfaceSet!, _slots, Slot, _voxels!.Breakable && !_ownsSession, AreaFlows.Of(_shown!.Area)?.Fire is not null);

    private List<VoxelDoorSpec> DoorsNow(GameAreaContext ctx) => VoxelArchitecture.DoorsOf(
        _voxels!,
        ctx.Runner.Grid.PlayerMap(ctx.Area),
        ctx.Runner.Grid.Map(ctx.Area),
        ctx.Area,
        ctx.Runner.State);

    private static bool IsReached(VoxelDoorSpec door, List<VoxelCarve> cuts)
    {
        (Vector3 min, Vector3 max) = SlabOf(door);
        return cuts.Any(cut =>
        {
            Vector3 at = new((float)cut.X, (float)cut.Z, (float)cut.Y);
            return Vector3.Distance(at, Vector3.Clamp(at, min, max)) < cut.Radius;
        });
    }

    private static (Vector3 Min, Vector3 Max) SlabOf(VoxelDoorSpec door)
    {
        float half = door.Thickness * 0.5f;
        Vector3 hinge = new(door.HingeX, door.HingeY, door.HingeZ);
        return door.RunsAlongX
            ? (hinge - new Vector3(0, 0, half), hinge + new Vector3(door.Width, door.Height, half))
            : (hinge - new Vector3(half, 0, 0), hinge + new Vector3(half, door.Height, door.Width));
    }

    /// <summary>Fills a door's slab where nothing stands. It keeps a voxel's gap to its frame, so only the floor holds it.</summary>
    private void StandDoor(VoxelField field, VoxelDoorSpec door, Action<int, int, int, uint>? stood = null)
    {
        int r = _voxels!.Resolution;
        if (LeafOf(door) is VoxelLeaf leaf)
        {
            foreach ((int x, int y, int z, VoxelBlock block) in leaf.Standing(door, r))
            {
                Fill(x, y, z, Slot(block));
            }

            return;
        }

        uint slot = SlotOf(door);
        (Vector3 min, Vector3 max) = SlabOf(door);
        (int x0, int x1) = (Round(min.X), Round(max.X));
        (int z0, int z1) = (Round(min.Z), Round(max.Z));
        if (door.RunsAlongX)
        {
            (x0, x1) = (x0 + 1, x1 - 1);
        }
        else
        {
            (z0, z1) = (z0 + 1, z1 - 1);
        }

        for (int z = z0; z < z1; z++)
        {
            for (int x = x0; x < x1; x++)
            {
                for (int y = Round(min.Y); y < Round(max.Y) - 1; y++)
                {
                    Fill(x, y, z, slot);
                }
            }
        }

        int Round(float at) => (int)MathF.Round(at * r);

        void Fill(int x, int y, int z, uint slot)
        {
            if (field.Contains(x, y, z) && field[x, y, z] == 0)
            {
                field[x, y, z] = slot;
                stood?.Invoke(x, y, z, slot);
            }
        }
    }

    /// <summary>The leaf the kit draws for a door, or null for a flat one.</summary>
    private VoxelLeaf? LeafOf(VoxelDoorSpec door, bool includeChar = true)
    {
        if (_plan?.Dressing is not VoxelDressing dressing || dressing.LeafAt(door.Edge) is not (VoxelPiece piece, VoxelStyle style))
        {
            return null;
        }

        double across = (double)_voxels!.Resolution / dressing.Scale;
        (int width, int height) = ((int)Math.Round(door.Width * across), (int)Math.Round(door.Height * across));
        if (!piece.Fits(width, height))
        {
            return null;
        }

        string ownSurface = door.Surface ?? _voxels.DoorSurface;
        string? mainOverride = includeChar ? _charredDoors.GetValueOrDefault(door.EdgeKey) : null;
        var key = (piece, style, ownSurface, width, height, mainOverride);
        return _leafCuts.TryGetValue(key, out VoxelLeaf? cut)
            ? cut
            : _leafCuts[key] = new VoxelLeaf(piece, style, ownSurface, width, height, dressing.Scale, mainOverride);
    }

    /// <summary>Applies newly appended signed-density brushes incrementally, or rebuilds cleanly after a reset.</summary>
    private void ApplyIncrementalDensityBrushes(GameAreaContext ctx)
    {
        if (_materials is null || _session is null)
        {
            return;
        }

        List<VoxelDensityBrush>? runtimeBrushes =
            ctx.Runner.State.Features.VoxelDensityBrushes.GetValueOrDefault(ctx.Area.QualifiedId);
        int targetCount = runtimeBrushes?.Count ?? 0;
        bool isPrefix = targetCount >= _appliedDensityBrushes.Count;
        if (isPrefix && runtimeBrushes is not null)
        {
            for (int i = 0; i < _appliedDensityBrushes.Count; i++)
            {
                if (runtimeBrushes[i] != _appliedDensityBrushes[i])
                {
                    isPrefix = false;
                    break;
                }
            }
        }

        if (!isPrefix)
        {
            Build(ctx);
            return;
        }

        _voxelDensityRevision = ctx.Runner.State.Features.VoxelDensityRevision;
        if (targetCount == _appliedDensityBrushes.Count || runtimeBrushes is null)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        List<VoxelDensityEdit> delta = new(targetCount - _appliedDensityBrushes.Count);
        for (int i = _appliedDensityBrushes.Count; i < targetCount; i++)
        {
            VoxelDensityBrush brush = runtimeBrushes[i];
            delta.Add(ToDensityEdit(brush));
            _appliedDensityBrushes.Add(brush);
        }

        Sculpt(delta.ToArray());
        IncrementalDensityEditCount++;
        ShowEdits();
        lock (CostsLock)
        {
            EditMilliseconds.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>Shows edited chunks, binding materials first when an edit used a new one.</summary>
    private void ShowEdits()
    {
        if (_slots.Count != _boundSlots)
        {
            SyncSceneMaterials();
        }
        else if (_scene is not null)
        {
            LastPresentationReadout = _engine.VoxelScenePresentation.RefreshScene(_scene);
            PresentationRefreshCount++;
        }
    }

    private VoxelDensityEdit ToDensityEdit(VoxelDensityBrush brush)
    {
        string surfaceName = brush.Surface ?? _voxels!.At(0, 0).WallSurface;
        VoxelBlock block = new(surfaceName);
        uint slot = Slot(block);

        VoxelDensityOperation op = ParseDensityOperation(brush.Operation);
        float strength = (float)Math.Clamp(brush.Strength, 0.001, 1.0);
        if (string.Equals(brush.Shape, "box", StringComparison.Ordinal))
        {
            // Tales (X east, Y south, Z up) -> Engine (X east, Y up, Z south).
            Vector3 min = new(
                (float)Math.Min(brush.MinX, brush.MaxX),
                (float)Math.Min(brush.MinZ, brush.MaxZ),
                (float)Math.Min(brush.MinY, brush.MaxY));
            Vector3 max = new(
                (float)Math.Max(brush.MinX, brush.MaxX),
                (float)Math.Max(brush.MinZ, brush.MaxZ),
                (float)Math.Max(brush.MinY, brush.MaxY));
            return VoxelDensityEdit.Box(min, max, op, slot, strength);
        }

        Vector3 center = new((float)brush.CenterX, (float)brush.CenterZ, (float)brush.CenterY);
        return VoxelDensityEdit.Sphere(center, (float)brush.Radius, op, slot, strength);
    }

    private void SyncSceneMaterials()
    {
        if (_materials is null || _session is null || _voxels is null)
        {
            return;
        }

        // A slot is given out to a block some voxel or density brush uses, and to each surface with a shape of its own.
        SyncMaterialSurfaces();
        SyncMaterialOcclusion();
        SlotMatters.Follow();
        VoxelBlock[] used = [.. _slots.Keys];
        _boundSlots = used.Length;

        VoxelSceneMaterialBinding[] materials = used
            .Select(block => new VoxelSceneMaterialBinding(_slots[block], _materials[block.Sides]))
            .ToArray();
        VoxelSceneFaceMaterialBinding[] faces = used
            .SelectMany(block => FaceBindings(block))
            .ToArray();
        if (_breaks is not null || _leaves is not null || _cubeObjects is not null)
        {
            _bodyLook = new VoxelBodyPresentationCreateRequest(materials) with
            {
                FaceMaterials = faces,
                Drawing = VoxelBodyDrawing.Automatic,
                CornerOcclusion = _voxels.VertexOcclusion,
            };
            if (_bodies is null)
            {
                _bodies = _engine.VoxelBodies.CreatePresentation(_bodyLook);
            }
            else
            {
                _engine.VoxelBodies.UpdatePresentation(new VoxelBodyPresentationUpdateRequest(_bodies, _bodyLook));
            }

            _breaks?.Show(_bodies);
            _leaves?.Show(_bodies);
            _cubeObjects?.Show(_bodies, _bodyLook);
        }

        SyncSounds();
        if (_scene is null)
        {
            _scene = Timed("load.present_ms", () => _engine.VoxelScenePresentation.ProjectSceneDirectional(new ProjectVoxelSceneDirectionalRequest(_session, materials, faces)));
        }
        else
        {
            _engine.VoxelScenePresentation.UpdateSceneDirectional(new UpdateVoxelScenePresentationDirectionalRequest(_scene, materials, faces));
        }
    }

    /// <summary>
    /// Tells the Engine how each surface of the set is shaped. Surfaces nothing wears yet are named too: a new list makes the
    /// Engine mesh the whole area again, which must not wait for the first shot that scorches a wall (#12317).
    /// </summary>
    private void SyncMaterialSurfaces()
    {
        if (_session is null || _voxels is null || _surfaceConfigs.Count == 0)
        {
            return;
        }

        VoxelSurfaceMode defaultMode = ParseSurfaceMode(_voxels.SurfaceMode);
        List<VoxelMaterialSurface> overrides = [];
        List<string> keyParts = [];
        foreach (string surface in _surfaceConfigs.Keys)
        {
            Slot(new VoxelBlock(surface));
        }

        foreach (VoxelBlock block in _slots.Keys.OrderBy(b => _slots[b]))
        {
            string primarySurface = block.Top ?? block.Bottom ?? block.Sides;
            if (!_surfaceConfigs.TryGetValue(primarySurface, out SurfaceSurfaceConfig cfg))
            {
                continue;
            }

            VoxelSurfaceMode effectiveMode = cfg.Mode ?? defaultMode;
            if (effectiveMode != defaultMode || cfg.HasCustomCharacter)
            {
                uint slot = _slots[block];
                overrides.Add(new VoxelMaterialSurface(slot, effectiveMode, cfg.Character));
                keyParts.Add($"{slot}:{(int)effectiveMode}:{(int)cfg.Character.Placement}:{cfg.Character.CreaseAngleDegrees:F2}:{cfg.Character.Roughness:F3}");
            }
        }

        if (overrides.Count == 0)
        {
            return;
        }

        string configKey = string.Join(";", keyParts);
        if (string.Equals(configKey, _configuredMaterialSurfacesKey, StringComparison.Ordinal))
        {
            return;
        }

        _configuredMaterialSurfacesKey = configKey;
        MaterialSurfaceConfigureCount++;
        _engine.Voxel.ConfigureMaterialSurfaces(new VoxelMaterialSurfaceRequest(_session, defaultMode, overrides.ToArray()));
    }

    /// <summary>Marks transparent/clear surfaces (such as glass windows) non-occluding in the voxel mesh and exposes water behind them (#12992).</summary>
    private void SyncMaterialOcclusion()
    {
        if (_session is null || _clearSurfaces.Count == 0)
        {
            return;
        }

        foreach (string surface in _clearSurfaces)
        {
            Slot(new VoxelBlock(surface));
        }

        uint[] clearSlots = ClearSlots();
        string occlusionKey = string.Join(',', clearSlots);
        if (!string.Equals(occlusionKey, _configuredMaterialOcclusionKey, StringComparison.Ordinal))
        {
            _configuredMaterialOcclusionKey = occlusionKey;
            VoxelMaterialOcclusion[] entries = Array.ConvertAll(clearSlots, slot => new VoxelMaterialOcclusion(slot, false));
            _engine.Voxel.ConfigureMaterialOcclusion(new VoxelMaterialOcclusionRequest(_session, entries));
        }

        _flows?.SetClearSlots(clearSlots);
    }

    private uint[] ClearSlots()
    {
        if (_clearSurfaces.Count == 0)
        {
            return [];
        }

        return
        [
            .. _slots
                .Where(entry => _clearSurfaces.Contains(VoxelMatters.SurfaceOf(entry.Key)))
                .Select(entry => entry.Value)
                .Order(),
        ];
    }

    private static VoxelSurfaceMode ParseSurfaceMode(string mode) => mode switch
    {
        "dual_contouring" => VoxelSurfaceMode.DualContouring,
        "marching_cubes" => VoxelSurfaceMode.MarchingCubes,
        _ => VoxelSurfaceMode.GreedyCubes,
    };

    private static VertexPlacement ParseVertexPlacement(string placement) => placement switch
    {
        "smooth" => VertexPlacement.Smooth,
        "blocky" => VertexPlacement.Blocky,
        _ => VertexPlacement.Sharp,
    };

    private static VoxelDensityOperation ParseDensityOperation(string op) => op switch
    {
        "add" => VoxelDensityOperation.Add,
        "subtract" => VoxelDensityOperation.Subtract,
        "smooth" => VoxelDensityOperation.Smooth,
        "paint" => VoxelDensityOperation.Paint,
        _ => VoxelDensityOperation.Subtract,
    };

    private Dictionary<AreaEdge, string> FilterValidJambSurfaces(Dictionary<AreaEdge, string> raw)
    {
        if (raw.Count == 0 || _surfaceSet is null
            || !_surfaceSet.Json.TryGetProperty("surfaces", out System.Text.Json.JsonElement surfacesEl))
        {
            return [];
        }

        Dictionary<AreaEdge, string> valid = [];
        foreach ((AreaEdge edge, string name) in raw)
        {
            if (surfacesEl.TryGetProperty(name, out _))
            {
                valid[edge] = name;
            }
        }

        return valid;
    }

    private void ShowDoors(GameAreaContext ctx, SceneFacts facts)
    {
        if (_voxels is null || _surfaceSet is null)
        {
            return;
        }

        Definition area = ctx.Area;
        CampaignState state = ctx.Runner.State;
        List<VoxelDoorSpec> specs = VoxelArchitecture.DoorsOf(
            _voxels,
            ctx.Runner.Grid.PlayerMap(area),
            ctx.Runner.Grid.Map(area),
            area,
            state);
        HashSet<string> activeKeys = new(StringComparer.Ordinal);
        Dictionary<string, WorldTransformOverride> overrides = state.Features.ObjectTransforms;

        foreach (VoxelDoorSpec spec in specs)
        {
            if (state.Features.BrokenDoors.Contains(spec.EdgeKey))
            {
                continue;
            }

            string motion = spec.Motion ?? _voxels.DoorMotion;

            activeKeys.Add(spec.EdgeKey);
            Transform restClosed = ClosedTransformOf(spec);
            WorldTransformOverride? scriptOverride = FindTransformOverride(overrides, area.QualifiedId, spec);

            Transform target;
            bool visible = true;
            if (scriptOverride is not null)
            {
                target = SceneTweens.ComposeOverride(
                    restClosed,
                    scriptOverride.PosX is double px && scriptOverride.PosY is double py && scriptOverride.PosZ is double pz ? (px, py, pz) : null,
                    scriptOverride.RotPitch is double rp && scriptOverride.RotYaw is double ry && scriptOverride.RotRoll is double rr ? (rp, ry, rr) : null,
                    scriptOverride.ScaleX is double sx && scriptOverride.ScaleY is double sy && scriptOverride.ScaleZ is double sz ? (sx, sy, sz) : null,
                    scriptOverride.Relative);
            }
            else if (spec.IsOpen)
            {
                if (string.Equals(motion, "none", StringComparison.OrdinalIgnoreCase))
                {
                    target = restClosed;
                    visible = false;
                }
                else
                {
                    target = OpenTransformOf(spec, motion);
                }
            }
            else
            {
                target = restClosed;
            }

            ulong overrideSeq = scriptOverride?.Sequence ?? 0;
            (double Seconds, string Easing)? moving = null;
            Transform before = target;
            if (!_doors.TryGetValue(spec.EdgeKey, out LiveDoor? live))
            {
                ulong objectId = _doorIds[_nextDoorOffset++ % 4096];
                live = new LiveDoor(objectId, target, spec.IsOpen, overrideSeq);
                _doors[spec.EdgeKey] = live;
            }
            else
            {
                before = live.Transform;
                bool scriptChanged = overrideSeq != live.TransformSeq;
                bool openChanged = spec.IsOpen != live.IsOpen;
                if (scriptChanged && scriptOverride is not null)
                {
                    if (scriptOverride.Duration > 1e-4)
                    {
                        moving = (scriptOverride.Duration, scriptOverride.Easing);
                    }

                    live.Transform = target;
                    live.TransformSeq = overrideSeq;
                    live.IsOpen = spec.IsOpen;
                }
                else if (openChanged && scriptOverride is null)
                {
                    if (!string.Equals(motion, "none", StringComparison.OrdinalIgnoreCase))
                    {
                        moving = (DefaultDoorTweenSeconds, "quad_out");
                    }

                    live.Transform = target;
                    live.IsOpen = spec.IsOpen;
                }
                else
                {
                    live.Transform = target;
                }
            }

            if (LeafOf(spec) is VoxelLeaf leaf)
            {
                _leaves ??= new VoxelLeaves(_engine, _voxels.Resolution, Slot);
                _leaves.Hang(spec.EdgeKey, leaf, before);
                _leaves.SetVisible(spec.EdgeKey, visible);
                _leaves.Move(spec.EdgeKey, target, moving?.Seconds ?? 0, moving?.Easing);
                continue;
            }

            if (moving is (double seconds, string easing))
            {
                _pendingTweens.Add(new PendingDoorTween(live.ObjectId, before, target, seconds, easing));
            }

            if (visible)
            {
                string surfaceName = _charredDoors.GetValueOrDefault(spec.EdgeKey) ?? spec.Surface ?? _voxels.DoorSurface;
                if (EnsureDoorAppearance(ctx, surfaceName) is Appearance doorAppearance)
                {
                    facts.Appearances.Add(new AppearanceFact(live.ObjectId, false, 0, target, doorAppearance, true, RenderLayer.Scene));
                }
            }
        }

        foreach (string stale in _doors.Keys.Where(k => !activeKeys.Contains(k)).ToList())
        {
            _doors.Remove(stale);
        }

        _leaves?.Keep(activeKeys);
        if (_slots.Count != _boundSlots)
        {
            SyncSceneMaterials();
        }
    }

    private static WorldTransformOverride? FindTransformOverride(
        Dictionary<string, WorldTransformOverride> overrides,
        string areaId,
        VoxelDoorSpec spec)
    {
        if (overrides.Count == 0)
        {
            return null;
        }

        if (spec.DoorId is string doorId && overrides.TryGetValue(BoardObjects.KeyOf(areaId, doorId), out WorldTransformOverride? byId))
        {
            return byId;
        }

        if (overrides.TryGetValue(BoardObjects.KeyOf(areaId, spec.EdgeKey), out WorldTransformOverride? byKey))
        {
            return byKey;
        }

        return null;
    }

    private static Transform ClosedTransformOf(VoxelDoorSpec spec)
    {
        Quaternion rot = spec.RunsAlongX
            ? Quaternion.Identity
            : Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI * 0.5f);
        return new Transform(
            new Vector3(spec.HingeX, spec.HingeY, spec.HingeZ),
            rot,
            new Vector3(spec.Width, spec.Height, spec.Thickness));
    }

    private static Transform OpenTransformOf(VoxelDoorSpec spec, string motion)
    {
        if (string.Equals(motion, "slide", StringComparison.OrdinalIgnoreCase))
        {
            float slide = spec.Width * 0.92f;
            Vector3 pos = spec.RunsAlongX
                ? new Vector3(spec.HingeX - slide, spec.HingeY, spec.HingeZ)
                : new Vector3(spec.HingeX, spec.HingeY, spec.HingeZ - slide);
            Quaternion rot = spec.RunsAlongX
                ? Quaternion.Identity
                : Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI * 0.5f);
            return new Transform(pos, rot, new Vector3(spec.Width, spec.Height, spec.Thickness));
        }

        if (string.Equals(motion, "lift", StringComparison.OrdinalIgnoreCase))
        {
            Transform shut = ClosedTransformOf(spec);
            return shut with { Translation = shut.Translation + new Vector3(0, spec.Height * 0.92f, 0) };
        }

        // Default "swing": rotate 90 degrees around the hinge jamb into the adjacent cell.
        Quaternion swingRot = spec.RunsAlongX
            ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f)
            : Quaternion.Identity;
        return new Transform(
            new Vector3(spec.HingeX, spec.HingeY, spec.HingeZ),
            swingRot,
            new Vector3(spec.Width, spec.Height, spec.Thickness));
    }

    private void ShowMeshes(GameAreaContext ctx, SceneFacts facts)
    {
        AreaVoxels? voxels = _voxels;
        if (voxels is null || voxels.Meshes.Count == 0)
        {
            ActiveMeshPropCount = 0;
            return;
        }

        int emitted = 0;
        ulong offset = 0;
        foreach (VoxelPlacedMesh placed in voxels.Meshes)
        {
            if (offset >= 2048)
            {
                break;
            }

            if (ctx.Rules.Find(DefinitionTypes.Asset, placed.AssetId, out _) is not Definition asset)
            {
                continue;
            }

            Appearance? appearance = ResolveMeshPropAppearance(ctx.Set, asset);
            if (appearance is null)
            {
                continue;
            }

            float x;
            float y;
            float z;
            if (placed.Pos is { } p)
            {
                x = (float)(p.X + placed.Offset.X);
                y = (float)(p.Y + placed.Offset.Y);
                z = (float)(p.Z + placed.Offset.Z);
            }
            else
            {
                int cx = placed.CellX!.Value;
                int cy = placed.CellY!.Value;
                x = (float)(cx + 0.5 + placed.Offset.X);
                y = (float)(cy + 0.5 + placed.Offset.Y);
                float baseZ = placed.Hangs
                    ? (float)voxels.At(cx, cy).Ceiling / Math.Max(1, voxels.Resolution)
                    : voxels.GroundAt(x, y);
                z = baseZ + (float)placed.Offset.Z;
            }

            Quaternion rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)(-placed.YawDegrees * Math.PI / 180.0));
            float scale = (float)Math.Max(0.01, placed.Scale);
            Transform transform = new(new Vector3(x, z, y), rot, new Vector3(scale, scale, scale));
            facts.Appearances.Add(new AppearanceFact(_meshPropIds[offset++], false, 0, transform, appearance, true, RenderLayer.Scene));
            emitted++;
        }

        ActiveMeshPropCount = emitted;
    }

    private Appearance? ResolveMeshPropAppearance(ModuleSet set, Definition meshAsset)
    {
        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == meshAsset.Module).Manifest.Source;
        string cacheKey = $"{meshAsset.QualifiedId}@{source.CacheKey}";
        if (_meshPropAppearances.TryGetValue(cacheKey, out Appearance? cached))
        {
            return cached;
        }

        string file = meshAsset.Json.GetProperty("file").GetString()!;
        byte[]? bytes = _art.Library.ReadModule(source.Location, bundle => bundle.ReadBytes(file).ToArray());
        Appearance? loaded = bytes is not null
            ? SocketAttachments.LoadGlbStaticMesh(_engine, bytes, new Color(1f, 1f, 1f, 1f), _meshPropHandles)
            : null;
        _meshPropAppearances[cacheKey] = loaded;
        return loaded;
    }

    private IEnumerable<VoxelSceneFaceMaterialBinding> FaceBindings(VoxelBlock block)
    {
        if (block.Top is string top)
        {
            yield return new VoxelSceneFaceMaterialBinding(_slots[block], SpatialFace.PosY, _materials![top]);
        }

        if (block.Bottom is string bottom)
        {
            yield return new VoxelSceneFaceMaterialBinding(_slots[block], SpatialFace.NegY, _materials![bottom]);
        }
    }

    /// <summary>What a door is mostly made of (base uncharred surface so VoxelPlace fire state is not reset on char).</summary>
    private uint SlotOf(VoxelDoorSpec door) => Slot(LeafOf(door, includeChar: false)?.Main ?? new VoxelBlock(door.Surface ?? _voxels!.DoorSurface));

    private string NameOf(uint slot) => _slots.First(entry => entry.Value == slot).Key.Name;

    private uint Slot(VoxelBlock block)
    {
        if (!_slots.TryGetValue(block, out uint slot))
        {
            slot = (uint)_slots.Count + 1;
            _slots[block] = slot;
        }

        return slot;
    }
}
