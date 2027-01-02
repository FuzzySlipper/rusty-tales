using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Caches <see cref="VoxelSurfaceMaterials"/> and <see cref="VoxelBodyPresentation"/> per
/// <c>(surface_set, cell_size)</c> so cube-object pickups (interactables) and cube-object
/// figures (such as explosive barrels) share one Engine presentation batch and inherit full
/// 3 cm cube relief, voxel tones, and scene lighting (#12802).
/// </summary>
public sealed class CubeObjectSurfaceCache(IEngineContext engine, SceneArt art) : IDisposable
{
    private sealed class Palette(
        Definition surfaceSet,
        VoxelSurfaceMaterials materials,
        VoxelBodyPresentationCreateRequest look,
        VoxelBodyPresentation presentation,
        IReadOnlyDictionary<string, uint> slots) : IDisposable
    {
        public Definition SurfaceSet { get; } = surfaceSet;

        public VoxelSurfaceMaterials Materials { get; } = materials;

        public VoxelBodyPresentationCreateRequest Look { get; } = look;

        public VoxelBodyPresentation Presentation { get; } = presentation;

        /// <summary>This palette with an asset's pictures laid on it, by asset and the slots of its surfaces.</summary>
        public Dictionary<string, VoxelBodyPresentation> Pictured { get; } = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, uint> Slots { get; } = slots;

        public uint FallbackSlot { get; } = slots.Count > 0 ? slots.Values.Min() : 0u;

        public void Dispose()
        {
            foreach (VoxelBodyPresentation pictured in Pictured.Values)
            {
                pictured.Dispose();
            }

            Presentation.Dispose();
            Materials.Dispose();
        }
    }

    private readonly Dictionary<string, Palette?> _palettes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CubeObjectData?> _models = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CubeObjectPictures?> _pictures = new(StringComparer.Ordinal);

    /// <summary>Creates an <see cref="IFigure"/> backed by <see cref="VoxelBody"/> parts from a <c>.cubeobject</c> asset.</summary>
    public CubeObjectFigure? CreateFigure(
        RuleSet rules,
        ModuleSet set,
        Definition area,
        Definition asset,
        Definition? overrideSurfaceSet,
        IReadOnlyDictionary<string, string>? materials,
        float scale,
        int extraSkirtRows = 0,
        string? skirtSurface = null)
    {
        Definition? surfaceSet = overrideSurfaceSet
            ?? Core.Domains.CubeObjectStructures.DefaultSurfaceSetOf(rules, area)
            ?? rules.OfType(Core.Domains.VoxelDomain.SurfaceSet).FirstOrDefault();
        if (surfaceSet is null)
        {
            return null;
        }

        CubeObjectData? model = rules.ModuleRules.CubeObjects.GetValueOrDefault(asset) ?? LoadModel(set, asset);
        if (model is null)
        {
            return null;
        }

        double areaCellSize = Core.Domains.CubeObjectStructures.AreaCellSizeOf(area);
        double voxelMetres = model.CellSize > 0 ? model.CellSize : areaCellSize / 16.0;
        Palette? palette = GetPalette(rules, set, surfaceSet, voxelMetres);
        if (palette is null)
        {
            return null;
        }

        uint[] surfaceSlots = new uint[model.Surfaces.Count];
        for (int i = 0; i < model.Surfaces.Count; i++)
        {
            string name = model.Surfaces[i];
            if (materials is not null && materials.TryGetValue(name, out string? mapped))
            {
                name = mapped;
            }

            surfaceSlots[i] = palette.Slots.TryGetValue(name, out uint resolvedSlot)
                ? resolvedSlot
                : palette.FallbackSlot;
        }

        uint? overrideSkirtSlot = null;
        if (!string.IsNullOrWhiteSpace(skirtSurface))
        {
            string skirtName = materials is not null && materials.TryGetValue(skirtSurface, out string? mappedSkirt)
                ? mappedSkirt
                : skirtSurface;
            if (palette.Slots.TryGetValue(skirtName, out uint resolvedSkirtSlot) && resolvedSkirtSlot != 0)
            {
                overrideSkirtSlot = resolvedSkirtSlot;
            }
        }

        VoxelBodyPresentation presentation = PresentationOf(palette, rules, set, asset, model, surfaceSlots);
        double cellSize = model.CellSize / Math.Max(0.001, areaCellSize) * Math.Max(0.01f, scale);
        List<(VoxelBody Body, Vector3 LocalCorner)> bodies = [];
        int skirtBodyCount = 0;
        float maxY = 0.05f;
        int modelMinCubeY = 0;
        bool wantSkirt = extraSkirtRows > 0 && Core.Domains.CubeObjectStructures.TryFindModelMinSolidCubeY(model, out modelMinCubeY);
        int skirtThresholdCubeY = wantSkirt ? modelMinCubeY + 1 : int.MinValue;

        try
        {
            foreach (CubeObjectBodyData bodyDef in model.Bodies)
            {
                (uint[] slots, uint[] states, int solid) = model.ExpandCells(bodyDef, surfaceSlots);
                if (solid == 0)
                {
                    continue;
                }

                Vector3 corner = new Vector3(bodyDef.CornerX, bodyDef.CornerY, bodyDef.CornerZ) * (float)cellSize;
                float topY = (bodyDef.CornerY + bodyDef.SizeY) * (float)cellSize;
                if (topY > maxY)
                {
                    maxY = topY;
                }

                VoxelBody body = engine.VoxelBodies.Create(new VoxelBodyCreateRequest(
                    new VoxelBodyCell(bodyDef.SizeX, bodyDef.SizeY, bodyDef.SizeZ),
                    cellSize,
                    Vector3.Zero,
                    slots) with
                {
                    Transform = new Transform(corner, Quaternion.Identity, Vector3.One),
                    States = states.Any(s => s != 0) ? states : default(ReadOnlyMemory<uint>),
                    TextureOrigin = new VoxelAddress(bodyDef.CornerX, bodyDef.CornerY, bodyDef.CornerZ),
                });
                engine.VoxelBodies.Show(new VoxelBodyShowRequest(presentation, body) with { Visible = false });
                bodies.Add((body, corner));

                if (wantSkirt
                    && Core.Domains.CubeObjectStructures.TryFindBodyMinSolidY(bodyDef, out int localMinY)
                    && (bodyDef.CornerY + localMinY) <= skirtThresholdCubeY)
                {
                    skirtBodyCount += AppendSkirtBodies(
                        presentation,
                        bodyDef,
                        slots,
                        states,
                        localMinY,
                        extraSkirtRows,
                        overrideSkirtSlot,
                        cellSize,
                        bodies);
                }
            }
        }
        catch
        {
            foreach ((VoxelBody body, _) in bodies)
            {
                body.Dispose();
            }

            throw;
        }

        if (bodies.Count == 0)
        {
            return null;
        }

        return new CubeObjectFigure(engine.VoxelBodies, presentation, bodies, maxY, cellSize, skirtBodyCount);
    }

    private int AppendSkirtBodies(
        VoxelBodyPresentation presentation,
        CubeObjectBodyData bodyDef,
        uint[] bodySlots,
        uint[] bodyStates,
        int localMinY,
        int extraSkirtRows,
        uint? overrideSkirtSlot,
        double cellSize,
        List<(VoxelBody Body, Vector3 LocalCorner)> bodies)
    {
        int sx = (int)bodyDef.SizeX;
        int sy = (int)bodyDef.SizeY;
        int sz = (int)bodyDef.SizeZ;
        int strideY = sx;
        int strideZ = sx * sy;
        int yUpper = Math.Min(sy - 1, localMinY + 1);

        uint[] columnSlots = new uint[sx * sz];
        uint[] columnStates = new uint[sx * sz];
        bool anySolid = false;
        for (int z = 0; z < sz; z++)
        {
            for (int x = 0; x < sx; x++)
            {
                int i0 = x + (localMinY * strideY) + (z * strideZ);
                uint slot = bodySlots[i0];
                uint state = bodyStates[i0];
                if (slot == 0 && yUpper != localMinY)
                {
                    int i1 = x + (yUpper * strideY) + (z * strideZ);
                    slot = bodySlots[i1];
                    state = bodyStates[i1];
                }

                if (slot != 0)
                {
                    columnSlots[(z * sx) + x] = overrideSkirtSlot ?? slot;
                    columnStates[(z * sx) + x] = overrideSkirtSlot is not null
                        ? 0u
                        : VoxelCellState.HasSlope(state)
                            ? VoxelCellState.Encode(VoxelCellState.QuarterTurns(state), VoxelCellState.Variant(state))
                            : state;
                    anySolid = true;
                }
            }
        }

        if (!anySolid)
        {
            return 0;
        }

        int created = 0;
        int topCubeY = bodyDef.CornerY + localMinY;
        int remaining = extraSkirtRows;
        int currentTop = topCubeY;
        while (remaining > 0)
        {
            int bandRows = Math.Min(remaining, 256);
            int bandBottom = currentTop - bandRows;
            uint[] skirtSlots = new uint[sx * bandRows * sz];
            uint[] skirtStates = new uint[sx * bandRows * sz];
            bool hasAnyState = false;
            int bandStrideZ = sx * bandRows;
            for (int z = 0; z < sz; z++)
            {
                int colRow = z * sx;
                int destZ = z * bandStrideZ;
                for (int y = 0; y < bandRows; y++)
                {
                    int destRow = destZ + (y * sx);
                    for (int x = 0; x < sx; x++)
                    {
                        uint sl = columnSlots[colRow + x];
                        if (sl != 0)
                        {
                            skirtSlots[destRow + x] = sl;
                            uint st = columnStates[colRow + x];
                            if (st != 0)
                            {
                                skirtStates[destRow + x] = st;
                                hasAnyState = true;
                            }
                        }
                    }
                }
            }

            Vector3 skirtCorner = new Vector3(bodyDef.CornerX, bandBottom, bodyDef.CornerZ) * (float)cellSize;
            VoxelBody skirtBody = engine.VoxelBodies.Create(new VoxelBodyCreateRequest(
                new VoxelBodyCell((uint)sx, (uint)bandRows, (uint)sz),
                cellSize,
                Vector3.Zero,
                skirtSlots) with
            {
                Transform = new Transform(skirtCorner, Quaternion.Identity, Vector3.One),
                States = hasAnyState ? skirtStates : default(ReadOnlyMemory<uint>),
                TextureOrigin = new VoxelAddress(bodyDef.CornerX, bandBottom, bodyDef.CornerZ),
            });
            engine.VoxelBodies.Show(new VoxelBodyShowRequest(presentation, skirtBody) with { Visible = false });
            bodies.Add((skirtBody, skirtCorner));
            created++;
            currentTop = bandBottom;
            remaining -= bandRows;
        }

        return created;
    }

    /// <summary>The palette's own look, or that with the asset's pictures laid on it.</summary>
    private VoxelBodyPresentation PresentationOf(Palette palette, RuleSet rules, ModuleSet set, Definition asset, CubeObjectData model, uint[] surfaceSlots)
    {
        string assetKey = $"{asset.QualifiedId}@{SceneArtExtensions.SourceOf(set, asset).CacheKey}";
        if (!_pictures.TryGetValue(assetKey, out CubeObjectPictures? pictures))
        {
            _pictures[assetKey] = pictures = CubeObjectPictures.Create(engine, art, rules, set, asset, model);
        }

        if (pictures is null)
        {
            return palette.Presentation;
        }

        string key = $"{assetKey}@{string.Join(',', surfaceSlots)}";
        if (!palette.Pictured.TryGetValue(key, out VoxelBodyPresentation? presentation))
        {
            palette.Pictured[key] = presentation = engine.VoxelBodies.CreatePresentation(pictures.On(palette.Look, surfaceSlots));
        }

        return presentation;
    }

    public void Dispose()
    {
        foreach (Palette? palette in _palettes.Values)
        {
            palette?.Dispose();
        }

        _palettes.Clear();
        foreach (CubeObjectPictures? pictures in _pictures.Values)
        {
            pictures?.Dispose();
        }

        _pictures.Clear();
        _models.Clear();
    }

    private Palette? GetPalette(RuleSet rules, ModuleSet set, Definition surfaceSet, double voxelMetres)
    {
        ModuleSource source = SceneArtExtensions.SourceOf(set, surfaceSet);
        string key = $"{surfaceSet.QualifiedId}@{source.CacheKey}@{voxelMetres:G6}";
        if (_palettes.TryGetValue(key, out Palette? cached))
        {
            return cached;
        }

        VoxelSurfaceMaterials? mats = VoxelSurfaceMaterials.Create(engine, art, rules, set, surfaceSet, voxelMetres, withTones: true);
        if (mats is null)
        {
            _palettes[key] = null;
            return null;
        }

        Dictionary<string, uint> slots = new(StringComparer.Ordinal);
        List<VoxelSceneMaterialBinding> bindings = [];
        List<uint> seeThroughSlots = [];
        uint next = 1;
        foreach (JsonProperty entry in surfaceSet.Json.GetProperty("surfaces").EnumerateObject())
        {
            uint slot = next++;
            slots[entry.Name] = slot;
            bindings.Add(new VoxelSceneMaterialBinding(slot, mats[entry.Name]));
            if ((entry.Value.TryGetProperty("clear", out JsonElement clEl) && clEl.GetBoolean())
                || (entry.Value.TryGetProperty("alpha", out JsonElement alEl) && alEl.GetDouble() < 0.999))
            {
                seeThroughSlots.Add(slot);
            }
        }

        VoxelBodyPresentationCreateRequest look = new VoxelBodyPresentationCreateRequest(bindings.ToArray()) with
        {
            Drawing = VoxelBodyDrawing.Automatic,
            SeeThroughSlots = seeThroughSlots.Count > 0 ? seeThroughSlots.ToArray() : default(ReadOnlyMemory<uint>),
        };
        Palette palette = new(surfaceSet, mats, look, engine.VoxelBodies.CreatePresentation(look), slots);
        _palettes[key] = palette;
        return palette;
    }

    private CubeObjectData? LoadModel(ModuleSet set, Definition asset)
    {
        ModuleSource source = SceneArtExtensions.SourceOf(set, asset);
        string key = $"{asset.QualifiedId}@{source.CacheKey}";
        if (_models.TryGetValue(key, out CubeObjectData? cached))
        {
            return cached;
        }

        string file = asset.Json.GetProperty("file").GetString()!;
        byte[]? bytes = art.Library.ReadModule(source.Location, bundle => bundle.ReadBytes(file).ToArray());
        CubeObjectData? parsed = bytes is not null ? CubeObjectFile.Read(bytes, out _) : null;
        _models[key] = parsed;
        return parsed;
    }
}

/// <summary>
/// A live <see cref="IFigure"/> drawn from one or more Engine <see cref="VoxelBody"/> parts of a packed
/// <c>.cubeobject</c> asset — used for cube-object pickups (interactables) and cube-object tactical bodies
/// such as explosive barrels (#12802).
/// </summary>
public sealed class CubeObjectFigure : IFigure, IDisposable
{
    private readonly IVoxelBodiesService _bodiesService;
    private readonly VoxelBodyPresentation _presentation;
    private readonly List<(VoxelBody Body, Vector3 LocalCorner)> _parts;
    private Transform _placement = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    private bool _visible;
    private bool _disposed;

    public CubeObjectFigure(
        IVoxelBodiesService bodiesService,
        VoxelBodyPresentation presentation,
        List<(VoxelBody Body, Vector3 LocalCorner)> parts,
        float height,
        double cellSize = 0.0,
        int skirtBodyCount = 0)
    {
        _bodiesService = bodiesService;
        _presentation = presentation;
        _parts = parts;
        Height = height;
        CellSize = cellSize;
        SkirtBodyCount = skirtBodyCount;
    }

    public string Kind => "cube_object";

    public float Height { get; }

    public double CellSize { get; }

    public int BodyCount => _parts.Count;

    public int SkirtBodyCount { get; }

    internal VoxelBodyReference[] BodiesForTests() => [.. _parts.Select(p => (VoxelBodyReference)p.Body)];

    public bool Visible => _visible;

    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement => _placement;

    public IReadOnlyList<ulong> Objects => [];

    public bool HasAnimation(string animation) => false;

    public void Play(string animation, bool? loop = null)
    {
    }

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
    }

    public Transform Place(FigurePose pose)
    {
        if (_disposed)
        {
            return _placement;
        }

        Quaternion rot = pose.Orientation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, pose.Yaw);
        _placement = new Transform(pose.Ground, rot, new Vector3(pose.Scale));
        foreach ((VoxelBody body, Vector3 localCorner) in _parts)
        {
            Vector3 worldPos = pose.Ground + Vector3.Transform(localCorner * pose.Scale, rot);
            _bodiesService.SetPose(new VoxelBodyPoseRequest(body, new Transform(worldPos, rot, Vector3.One)));
        }

        return _placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || visible == _visible)
        {
            return;
        }

        _visible = visible;
        foreach ((VoxelBody body, _) in _parts)
        {
            _bodiesService.Show(new VoxelBodyShowRequest(_presentation, body) with { Visible = visible });
        }
    }

    public void Emit(bool visible, SceneFacts facts) => SetVisible(visible);

    public bool Tick(PlaybackFrames frames) => false;

    public FigureSocket? Socket(string name) => null;

    public Vector3 Anchor(string? socket) => _placement.Translation + new Vector3(0f, Height * 0.5f, 0f);

    public void Retire(List<IDisposable> retired)
    {
        if (!_disposed && _visible)
        {
            _visible = false;
            foreach ((VoxelBody body, _) in _parts)
            {
                _bodiesService.Show(new VoxelBodyShowRequest(_presentation, body) with { Visible = false });
            }
        }

        retired.Add(this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach ((VoxelBody body, _) in _parts)
        {
            body.Dispose();
        }

        _parts.Clear();
    }
}
