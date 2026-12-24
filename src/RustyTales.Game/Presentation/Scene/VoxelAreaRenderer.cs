using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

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
public sealed class VoxelAreaRenderer : IAreaRenderer
{
    private const uint ChunkVoxels = 32;
    private const double DefaultDoorTweenSeconds = 0.30;

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly IdBlock _doorIds;
    private readonly Dictionary<VoxelBlock, uint> _slots = [];
    private readonly HashSet<uint> _boundSlots = [];
    private readonly HashSet<VoxelBlock> _densityUsedBlocks = [];
    private readonly Dictionary<string, SurfaceSurfaceConfig> _surfaceConfigs = new(StringComparer.Ordinal);
    private string? _configuredMaterialSurfacesKey;
    private Dictionary<(int X, int Y, int Z), VoxelBlock> _built = [];
    private Dictionary<(int X, int Y, int Z), VoxelBlock> _baseBuilt = [];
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
    private AreaVoxels? _voxels;
    private Definition? _surfaceSet;
    private VoxelSurfaceMaterials? _materials;
    private readonly Dictionary<string, DoorAppearanceEntry> _doorAppearances = new(StringComparer.Ordinal);
    private SpatialSession? _session;
    private VoxelScenePresentation? _scene;
    private ulong _nextDoorOffset;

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
    }

    public string Kind => VoxelDomain.Kind;

    public SpatialSession? CollisionSession => _session;

    /// <summary>Number of static voxel rebuilds performed for the current area (diagnostics &amp; tests).</summary>
    public int StaticVoxelBuildCount { get; private set; }

    /// <summary>Number of incremental sub-voxel edit batches applied without a full static rebuild (#11964).</summary>
    public int IncrementalVoxelEditCount { get; private set; }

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

    /// <summary>Active rendered door slab count in the current area (diagnostics &amp; tests).</summary>
    public int ActiveDoorCount => _doors.Count;

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        Definition area = ctx.Area;
        bool openTop = area.Json.TryGetProperty("sky", out _) || scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric;
        string areaKey = $"{AreaBuildKey.AreaIdentity(ctx.Set, ctx.Runner, area)}@{openTop}";
        if (areaKey != _areaKey)
        {
            Leave();
            _areaKey = areaKey;
            _sky = openTop;
            Open(ctx);
        }

        // Static voxel key intentionally omits OpenedDoors so opening/closing a door triggers ZERO voxel edits (#11874).
        string key = AreaBuildKey.OfStaticVoxels(ctx.Set, ctx.Runner, area);
        if (key != _key)
        {
            _key = key;
            Build(ctx);
        }
        else
        {
            if (ctx.Runner.State.Features.VoxelEditRevision != _voxelEditRevision)
            {
                ApplyIncrementalVoxelEdits(ctx);
            }

            if (ctx.Runner.State.Features.VoxelDensityRevision != _voxelDensityRevision)
            {
                ApplyIncrementalDensityBrushes(ctx);
            }
        }

        ShowDoors(ctx, facts);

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
        _scene?.Dispose();
        _scene = null;
        _session?.Dispose();
        _session = null;
        _materials?.Dispose();
        _materials = null;
        _surfaceSet = null;
        _voxels = null;
        _built = [];
        _baseBuilt = [];
        _appliedVoxelEdits = [];
        _voxelEditRevision = 0;
        _voxelDensityRevision = 0;
        _appliedDensityBrushes.Clear();
        _hasAppliedDensityEdits = false;
        _slots.Clear();
        _boundSlots.Clear();
        _densityUsedBlocks.Clear();
        _surfaceConfigs.Clear();
        _configuredMaterialSurfacesKey = null;
        _areaKey = null;
        _key = null;
        StaticVoxelBuildCount = 0;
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
        Definition surfaceSet = ctx.Rules.Reference(area, "$.voxels.surfaces");
        _surfaceSet = surfaceSet;
        AreaMap map = ctx.Runner.Grid.PlayerMap(area);
        _voxels = AreaVoxels.Read(area, surfaceSet.QualifiedId, map.Width, map.Height);
        double voxelMetres = _voxels.CellSize / _voxels.Resolution;
        _materials = VoxelSurfaceMaterials.Create(_engine, _art, ctx.Rules, ctx.Set, surfaceSet, voxelMetres);
        ReadSurfaceConfigs(surfaceSet);
        EnsureDoorAppearance(ctx, _voxels.DoorSurface);

        CreateSpatialSession();
    }

    private void CreateSpatialSession()
    {
        if (_voxels is null)
        {
            return;
        }

        VoxelSurfaceMode defaultMode = ParseSurfaceMode(_voxels.SurfaceMode);
        _session = _engine.Spatial.CreateSession(new SpatialSessionConfig(1.0 / _voxels.Resolution, ChunkVoxels, defaultMode));
        if (_voxels.VertexOcclusion > 0f)
        {
            _engine.Voxel.ConfigureVertexOcclusion(new VoxelVertexOcclusionRequest(_session, _voxels.VertexOcclusion));
        }

        _configuredMaterialSurfacesKey = null;
    }

    private void ReadSurfaceConfigs(Definition surfaceSet)
    {
        _surfaceConfigs.Clear();
        if (!surfaceSet.Json.TryGetProperty("surfaces", out System.Text.Json.JsonElement surfacesEl))
        {
            return;
        }

        foreach (System.Text.Json.JsonProperty entry in surfacesEl.EnumerateObject())
        {
            System.Text.Json.JsonElement json = entry.Value;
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

    /// <summary>Builds the area's static voxels as the party now knows it and edits in only those that changed.</summary>
    private void Build(GameAreaContext ctx)
    {
        if (_materials is null || _voxels is null)
        {
            return;
        }

        // If density brushes were previously applied to this session, recreate it cleanly so reverted/reset
        // density fields never leave stale SDF values behind.
        if (_hasAppliedDensityEdits)
        {
            _scene?.Dispose();
            _scene = null;
            _session?.Dispose();
            _session = null;
            _built = [];
            _slots.Clear();
            _densityUsedBlocks.Clear();
            _appliedDensityBrushes.Clear();
            _hasAppliedDensityEdits = false;
            CreateSpatialSession();
        }

        StaticVoxelBuildCount++;
        AreaMap playerMap = ctx.Runner.Grid.PlayerMap(ctx.Area);
        AreaMap authoredMap = ctx.Runner.Grid.Map(ctx.Area);
        Dictionary<AreaEdge, string> jambSurfaces = FilterValidJambSurfaces(
            VoxelArchitecture.DoorJambSurfacesOf(playerMap, authoredMap, ctx.Area, ctx.Runner.State));
        Dictionary<(int X, int Y, int Z), VoxelBlock> baseBuilt = VoxelArchitecture.Build(
            _voxels!, playerMap, authoredMap, _sky, jambSurfaces);
        _baseBuilt = baseBuilt;

        Dictionary<(int X, int Y, int Z), VoxelBlock> built = new(baseBuilt);
        _appliedVoxelEdits = [];
        if (ctx.Runner.State.Features.VoxelEdits.TryGetValue(ctx.Area.QualifiedId, out Dictionary<(int X, int Y, int Z), string?>? savedEdits))
        {
            foreach (((int x, int y, int z) coord, string? surface) in savedEdits)
            {
                _appliedVoxelEdits[coord] = surface;
                if (surface is null)
                {
                    built.Remove(coord);
                }
                else if (built.ContainsKey(coord))
                {
                    built[coord] = new VoxelBlock(surface);
                }
            }
        }

        _voxelEditRevision = ctx.Runner.State.Features.VoxelEditRevision;

        List<VoxelEdit> edits = [];
        foreach (((int x, int y, int z), VoxelBlock block) in built)
        {
            if (!_built.TryGetValue((x, y, z), out VoxelBlock was) || was != block)
            {
                edits.Add(new VoxelEdit(VoxelEditKind.Set, new VoxelAddress(x, y, z), Slot(block)));
            }
        }

        foreach ((int x, int y, int z) in _built.Keys)
        {
            if (!built.ContainsKey((x, y, z)))
            {
                edits.Add(new VoxelEdit(VoxelEditKind.Clear, new VoxelAddress(x, y, z), 0));
            }
        }

        _built = built;
        if (edits.Count > 0)
        {
            _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session!, edits.ToArray()));
        }

        List<VoxelDensityBrush>? runtimeBrushes = ctx.Runner.State.Features.VoxelDensityBrushes.GetValueOrDefault(ctx.Area.QualifiedId);
        List<VoxelDensityEdit> densityEdits = [];
        foreach (VoxelDensityBrush brush in _voxels.Brushes)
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
            _engine.Voxel.ApplyDensityEdits(new VoxelDensityTransaction(_session!, densityEdits.ToArray()));
            _hasAppliedDensityEdits = true;
        }

        _appliedDensityBrushes.Clear();
        if (runtimeBrushes is not null)
        {
            _appliedDensityBrushes.AddRange(runtimeBrushes);
        }

        _voxelDensityRevision = ctx.Runner.State.Features.VoxelDensityRevision;

        SyncSceneMaterials();
    }

    /// <summary>Applies only newly carved or scorched sub-voxels incrementally onto the existing spatial session (#11964).</summary>
    private void ApplyIncrementalVoxelEdits(GameAreaContext ctx)
    {
        if (_materials is null || _session is null)
        {
            return;
        }

        _voxelEditRevision = ctx.Runner.State.Features.VoxelEditRevision;
        Dictionary<(int X, int Y, int Z), string?>? targetEdits =
            ctx.Runner.State.Features.VoxelEdits.GetValueOrDefault(ctx.Area.QualifiedId);

        int slotsBefore = _slots.Count;
        List<VoxelEdit> delta = [];
        List<VoxelBlock> touched = [];

        // 1. Reverted edits (e.g. set_voxels reset: true) restore the base voxel architecture at those coordinates.
        foreach ((int x, int y, int z) coord in _appliedVoxelEdits.Keys.ToList())
        {
            if (targetEdits is not null && targetEdits.ContainsKey(coord))
            {
                continue;
            }

            _appliedVoxelEdits.Remove(coord);
            if (_baseBuilt.TryGetValue(coord, out VoxelBlock baseBlock))
            {
                if (!_built.TryGetValue(coord, out VoxelBlock cur) || cur != baseBlock)
                {
                    _built[coord] = baseBlock;
                    touched.Add(baseBlock);
                    delta.Add(new VoxelEdit(VoxelEditKind.Set, new VoxelAddress(coord.x, coord.y, coord.z), Slot(baseBlock)));
                }
            }
            else if (_built.Remove(coord))
            {
                delta.Add(new VoxelEdit(VoxelEditKind.Clear, new VoxelAddress(coord.x, coord.y, coord.z), 0));
            }
        }

        // 2. Added or changed edits apply directly to _built and the Engine session.
        if (targetEdits is not null)
        {
            foreach (((int x, int y, int z) coord, string? surface) in targetEdits)
            {
                if (_appliedVoxelEdits.TryGetValue(coord, out string? prevSurface) && string.Equals(prevSurface, surface, StringComparison.Ordinal))
                {
                    continue;
                }

                _appliedVoxelEdits[coord] = surface;
                if (surface is null)
                {
                    if (_built.Remove(coord))
                    {
                        delta.Add(new VoxelEdit(VoxelEditKind.Clear, new VoxelAddress(coord.x, coord.y, coord.z), 0));
                    }
                }
                else
                {
                    // Paint existing solid voxels (carve_voxels scorch rim) or place explicit surface voxels (set_voxels).
                    VoxelBlock block = new(surface);
                    if (_baseBuilt.ContainsKey(coord) || _built.ContainsKey(coord))
                    {
                        if (!_built.TryGetValue(coord, out VoxelBlock cur) || cur != block)
                        {
                            _built[coord] = block;
                            touched.Add(block);
                            delta.Add(new VoxelEdit(VoxelEditKind.Set, new VoxelAddress(coord.x, coord.y, coord.z), Slot(block)));
                        }
                    }
                }
            }
        }

        if (delta.Count > 0)
        {
            _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session, delta.ToArray()));
            IncrementalVoxelEditCount++;
            RefreshOrSyncScene(slotsBefore, touched);
        }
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

        int slotsBefore = _slots.Count;
        List<VoxelDensityEdit> delta = new(targetCount - _appliedDensityBrushes.Count);
        List<VoxelBlock> touched = new(targetCount - _appliedDensityBrushes.Count);
        for (int i = _appliedDensityBrushes.Count; i < targetCount; i++)
        {
            VoxelDensityBrush brush = runtimeBrushes[i];
            touched.Add(new VoxelBlock(brush.Surface ?? _voxels!.At(0, 0).WallSurface));
            delta.Add(ToDensityEdit(brush));
            _appliedDensityBrushes.Add(brush);
        }

        _engine.Voxel.ApplyDensityEdits(new VoxelDensityTransaction(_session, delta.ToArray()));
        _hasAppliedDensityEdits = true;
        IncrementalDensityEditCount++;
        RefreshOrSyncScene(slotsBefore, touched);
    }

    /// <summary>
    /// Rebinds scene materials when an incremental edit introduced an unbound material slot,
    /// or calls <c>RefreshScene</c> so remeshed chunks reach the rendered scene when all slots are already bound (#12284).
    /// </summary>
    private void RefreshOrSyncScene(int slotsBefore, List<VoxelBlock> touched)
    {
        bool needsMaterialSync = _scene is null || _slots.Count != slotsBefore;
        if (!needsMaterialSync)
        {
            foreach (VoxelBlock block in touched)
            {
                if (!_slots.TryGetValue(block, out uint slot) || !_boundSlots.Contains(slot))
                {
                    needsMaterialSync = true;
                    break;
                }
            }
        }

        if (needsMaterialSync)
        {
            SyncSceneMaterials();
        }
        else
        {
            LastPresentationReadout = _engine.VoxelScenePresentation.RefreshScene(_scene!);
            PresentationRefreshCount++;
        }
    }

    private VoxelDensityEdit ToDensityEdit(VoxelDensityBrush brush)
    {
        string surfaceName = brush.Surface ?? _voxels!.At(0, 0).WallSurface;
        VoxelBlock block = new(surfaceName);
        if (brush.Surface is not null || string.Equals(brush.Operation, "smooth", StringComparison.Ordinal))
        {
            _densityUsedBlocks.Add(block);
        }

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

        // Bind only the slots some discrete voxel or density brush uses.
        HashSet<VoxelBlock> used = _built.Values.ToHashSet();
        foreach (VoxelBlock block in _densityUsedBlocks)
        {
            used.Add(block);
        }

        SyncMaterialSurfaces();

        _boundSlots.Clear();
        foreach (VoxelBlock block in used)
        {
            _boundSlots.Add(_slots[block]);
        }

        VoxelSceneMaterialBinding[] materials = used
            .Select(block => new VoxelSceneMaterialBinding(_slots[block], _materials[block.Sides]))
            .ToArray();
        VoxelSceneFaceMaterialBinding[] faces = used
            .SelectMany(block => FaceBindings(block))
            .ToArray();
        if (_scene is null)
        {
            _scene = _engine.VoxelScenePresentation.ProjectSceneDirectional(new ProjectVoxelSceneDirectionalRequest(_session, materials, faces));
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
        string motion = _voxels.DoorMotion;
        Dictionary<string, WorldTransformOverride> overrides = state.Features.ObjectTransforms;

        foreach (VoxelDoorSpec spec in specs)
        {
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
            if (!_doors.TryGetValue(spec.EdgeKey, out LiveDoor? live))
            {
                ulong objectId = _doorIds[_nextDoorOffset++ % 4096];
                live = new LiveDoor(objectId, target, spec.IsOpen, overrideSeq);
                _doors[spec.EdgeKey] = live;
            }
            else
            {
                bool scriptChanged = overrideSeq != live.TransformSeq;
                bool openChanged = spec.IsOpen != live.IsOpen;
                if (scriptChanged && scriptOverride is not null)
                {
                    if (scriptOverride.Duration > 1e-4)
                    {
                        _pendingTweens.Add(new PendingDoorTween(live.ObjectId, live.Transform, target, scriptOverride.Duration, scriptOverride.Easing));
                    }

                    live.Transform = target;
                    live.TransformSeq = overrideSeq;
                    live.IsOpen = spec.IsOpen;
                }
                else if (openChanged && scriptOverride is null)
                {
                    if (!string.Equals(motion, "none", StringComparison.OrdinalIgnoreCase))
                    {
                        _pendingTweens.Add(new PendingDoorTween(live.ObjectId, live.Transform, target, DefaultDoorTweenSeconds, "quad_out"));
                    }

                    live.Transform = target;
                    live.IsOpen = spec.IsOpen;
                }
                else
                {
                    live.Transform = target;
                }
            }

            if (visible)
            {
                string surfaceName = spec.Surface ?? _voxels.DoorSurface;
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

        // Default "swing": rotate 90 degrees around the hinge jamb into the adjacent cell.
        Quaternion swingRot = spec.RunsAlongX
            ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f)
            : Quaternion.Identity;
        return new Transform(
            new Vector3(spec.HingeX, spec.HingeY, spec.HingeZ),
            swingRot,
            new Vector3(spec.Width, spec.Height, spec.Thickness));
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
