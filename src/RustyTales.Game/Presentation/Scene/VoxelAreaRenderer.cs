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
    private Dictionary<(int X, int Y, int Z), VoxelBlock> _built = [];
    private readonly Dictionary<string, LiveDoor> _doors = new(StringComparer.Ordinal);
    private readonly List<PendingDoorTween> _pendingTweens = [];
    private string? _areaKey;
    private string? _key;
    private bool _sky;
    private AreaVoxels? _voxels;
    private VoxelSurfaceMaterials? _materials;
    private Material? _doorMaterial;
    private MeshResource? _doorSlabMesh;
    private Appearance? _doorSlabAppearance;
    private SpatialSession? _session;
    private VoxelScenePresentation? _scene;
    private ulong _nextDoorOffset;

    private sealed class LiveDoor(ulong objectId, Transform transform, bool isOpen, ulong transformSeq)
    {
        public ulong ObjectId { get; } = objectId;

        public Transform Transform { get; set; } = transform;

        public bool IsOpen { get; set; } = isOpen;

        public ulong TransformSeq { get; set; } = transformSeq;
    }

    private readonly record struct PendingDoorTween(ulong ObjectId, Transform From, Transform To, double Duration, string Easing);

    public VoxelAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
        _doorIds = services.Ids.Objects.Reserve(4096);
    }

    public string Kind => VoxelDomain.Kind;

    /// <summary>Number of static voxel rebuilds performed for the current area (diagnostics &amp; tests).</summary>
    public int StaticVoxelBuildCount { get; private set; }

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
        _doorSlabAppearance?.Dispose();
        _doorSlabAppearance = null;
        _doorSlabMesh?.Dispose();
        _doorSlabMesh = null;
        _doorMaterial?.Dispose();
        _doorMaterial = null;
        _scene?.Dispose();
        _scene = null;
        _session?.Dispose();
        _session = null;
        _materials?.Dispose();
        _materials = null;
        _voxels = null;
        _built = [];
        _slots.Clear();
        _areaKey = null;
        _key = null;
        StaticVoxelBuildCount = 0;
    }

    public void ReleaseRetired()
    {
    }

    public void Dispose() => Leave();

    private void Open(GameAreaContext ctx)
    {
        Definition area = ctx.Area;
        Definition surfaceSet = ctx.Rules.Reference(area, "$.voxels.surfaces");
        AreaMap map = ctx.Runner.Grid.PlayerMap(area);
        _voxels = AreaVoxels.Read(area, surfaceSet.QualifiedId, map.Width, map.Height);
        double voxelMetres = _voxels.CellSize / _voxels.Resolution;
        _materials = VoxelSurfaceMaterials.Create(_engine, _art, ctx.Rules, ctx.Set, surfaceSet, voxelMetres);
        _doorMaterial = VoxelSurfaceMaterials.CreateDoorMaterial(_engine, _art, ctx.Rules, ctx.Set, surfaceSet, _voxels.DoorSurface);
        if (_doorMaterial is not null)
        {
            _doorSlabMesh = BoxMesh.CreateHingedDoorSlab(_engine.Graphics, _doorMaterial);
            _doorSlabAppearance = _engine.Graphics.CreateMeshAppearance(_doorSlabMesh);
        }

        _session = _engine.Spatial.CreateSession(new SpatialSessionConfig(1.0 / _voxels.Resolution, ChunkVoxels, VoxelSurfaceMode.GreedyCubes));
    }

    /// <summary>Builds the area's static voxels as the party now knows it and edits in only those that changed.</summary>
    private void Build(GameAreaContext ctx)
    {
        if (_materials is null)
        {
            return;
        }

        StaticVoxelBuildCount++;
        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(
            _voxels!, ctx.Runner.Grid.PlayerMap(ctx.Area), ctx.Runner.Grid.Map(ctx.Area), _sky);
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

        // Bind only the slots some voxel still uses.
        HashSet<VoxelBlock> used = built.Values.ToHashSet();
        VoxelSceneMaterialBinding[] materials = used
            .Select(block => new VoxelSceneMaterialBinding(_slots[block], _materials[block.Sides]))
            .ToArray();
        VoxelSceneFaceMaterialBinding[] faces = used
            .SelectMany(block => FaceBindings(block))
            .ToArray();
        if (_scene is null)
        {
            _scene = _engine.VoxelScenePresentation.ProjectSceneDirectional(new ProjectVoxelSceneDirectionalRequest(_session!, materials, faces));
        }
        else
        {
            _engine.VoxelScenePresentation.UpdateSceneDirectional(new UpdateVoxelScenePresentationDirectionalRequest(_scene, materials, faces));
        }
    }

    private void ShowDoors(GameAreaContext ctx, SceneFacts facts)
    {
        if (_voxels is null || _doorSlabAppearance is not Appearance slabAppearance)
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
                facts.Appearances.Add(new AppearanceFact(live.ObjectId, false, 0, target, slabAppearance, true, RenderLayer.Scene));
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
