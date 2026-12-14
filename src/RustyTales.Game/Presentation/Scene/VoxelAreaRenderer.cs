using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws an area from voxels (the <c>voxels</c> kind): its map's edges as
/// thick walls, doors and arches, and each cell's floor and ceiling at the
/// heights its voxel profile gives, held in an Engine spatial session and
/// shown through a retained directional voxel scene presentation (walls on
/// the sides, floors on top, ceilings beneath). When a door opens or a secret
/// is found only the voxels that changed are edited. The voxels are
/// presentation only: the map still says where the party may go.
/// Ported from Rusty Rifles' dungeon scene onto the area renderer contract.
/// </summary>
public sealed class VoxelAreaRenderer : IAreaRenderer
{
    private const uint ChunkVoxels = 32;

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly Dictionary<VoxelBlock, uint> _slots = [];
    private Dictionary<(int X, int Y, int Z), VoxelBlock> _built = [];
    private string? _areaKey;
    private string? _key;
    private bool _sky;
    private AreaVoxels? _voxels;
    private VoxelSurfaceMaterials? _materials;
    private SpatialSession? _session;
    private VoxelScenePresentation? _scene;

    public VoxelAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
    }

    public string Kind => VoxelDomain.Kind;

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

        string key = AreaBuildKey.Of(ctx.Set, ctx.Runner, area);
        if (key != _key)
        {
            _key = key;
            Build(ctx);
        }

        AreaVoxels voxels = _voxels!;
        return new AreaLayout(1f, voxels.EyeHeightInCells, voxels.Width, voxels.Height, null);
    }

    public bool Tick(PlaybackFrames frames) => false;

    public void Leave()
    {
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
        _session = _engine.Spatial.CreateSession(new SpatialSessionConfig(1.0 / _voxels.Resolution, ChunkVoxels, VoxelSurfaceMode.GreedyCubes));
    }

    /// <summary>Builds the area's voxels as the party now knows it and edits in only those that changed.</summary>
    private void Build(GameAreaContext ctx)
    {
        if (_materials is null)
        {
            return;
        }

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
