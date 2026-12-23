using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Heightfields;
using Rusty.Engine.VegetationTiles;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws a terrain area (<see cref="TerrainDomain"/>) over the Engine's
/// heightfield and vegetation services: the heightfield's tiles are sampled
/// from the area's <see cref="AreaTerrain"/> on the Engine's workers, its
/// grounds blended by a terrain layer material of the surface set's voxel
/// surface materials, and each vegetation layer grown from an upright sprite
/// over the grounds it names, with its hand-placed copies as tile records.
/// One heightfield and one vegetation unit is a metre; the scene's unit is a
/// cell, so both are scaled by 1 / cell size, with the map's north-west
/// corner at the origin.
/// </summary>
public sealed class TerrainAreaRenderer : IAreaRenderer
{
    private const uint TileCells = 32;
    private const uint VegetationTileCells = 16;

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly SceneEye _eye;
    private readonly PlaceMeshOverlay? _placeMesh;
    private string? _areaKey;
    private AreaTerrain? _terrain;
    private VoxelSurfaceMaterials? _materials;
    private Material? _ground;
    private Heightfield? _heightfield;
    private HeightfieldStreamer? _heights;
    private VegetationField? _field;
    private VegetationStreamer? _vegetation;
    private readonly List<VegetationSprite> _sprites = [];
    private Vector2 _focus = new(float.NaN);

    public TerrainAreaRenderer(SceneServices services)
        : this(services, composePlaceMesh: true)
    {
    }

    internal TerrainAreaRenderer(SceneServices services, bool composePlaceMesh)
    {
        _engine = services.Engine;
        _art = services.Art;
        _eye = services.Eye;
        _placeMesh = composePlaceMesh ? new PlaceMeshOverlay(services) : null;
    }

    public PlaceMeshOverlay? PlaceMesh => _placeMesh;

    public AreaTerrain? Terrain => _terrain;

    public string Kind => TerrainDomain.Kind;

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        Definition area = ctx.Area;
        string areaKey = AreaBuildKey.AreaIdentity(ctx.Set, ctx.Runner, area);
        if (areaKey != _areaKey)
        {
            Leave();
            _areaKey = areaKey;
            Open(ctx);
        }

        AreaTerrain terrain = _terrain!;
        Update();
        _placeMesh?.Show(scene, facts);
        return new AreaLayout(1f, (float)terrain.EyeHeightInCells, terrain.Width, terrain.Height, null, SmoothGround: true);
    }

    /// <summary>Takes in the tiles the workers have sampled since the last step; the Engine draws them retained, so nothing republishes.</summary>
    public bool Tick(PlaybackFrames frames)
    {
        Update();
        return false;
    }

    public void Leave()
    {
        _vegetation?.Dispose();
        _vegetation = null;
        _field?.Dispose();
        _field = null;
        foreach (VegetationSprite sprite in _sprites)
        {
            sprite.Dispose();
        }

        _sprites.Clear();
        _heights?.Dispose();
        _heights = null;
        _heightfield?.Dispose();
        _heightfield = null;
        if (_materials is not null && _ground is not null && _terrain is { Grounds.Count: > 1 })
        {
            _ground.Dispose();
        }

        _ground = null;
        _materials?.Dispose();
        _materials = null;
        _terrain = null;
        _areaKey = null;
        _focus = new Vector2(float.NaN);
        _placeMesh?.Leave();
    }

    public void ReleaseRetired()
    {
        _placeMesh?.ReleaseRetired();
    }

    public void Dispose()
    {
        Leave();
        _placeMesh?.Dispose();
    }

    private void Open(GameAreaContext ctx)
    {
        Definition area = ctx.Area;
        RustyTales.Kernel.Modules.ModuleSource? loadTimeSource = ctx.Set.LoadOrder
            .FirstOrDefault(m => string.Equals(m.Manifest.Id, area.Module, StringComparison.Ordinal))
            ?.Manifest.Source;
        RustyTales.Kernel.Modules.ModuleSource? moduleSource = ReaderModuleSource.Wrap(_art.Library, loadTimeSource);
        AreaTerrain terrain = AreaTerrain.Of(ctx.Rules, ctx.Runner, area, moduleSource);
        _terrain = terrain;
        Definition surfaceSet = ctx.Rules.Reference(area, "$.terrain.surfaces");

        // TerrainLayerMaterial inherits triplanar sharpness from its Base material (Grounds[0]).
        // Compute effective triplanar sharpness across terrain.triplanar_slope, terrain.grounds[], and surface_set surfaces.
        Dictionary<string, float> triplanarOverrides = new(StringComparer.Ordinal);
        Dictionary<string, float> bumpOverrides = new(StringComparer.Ordinal);
        float effectiveTerrainTriplanar = (float)terrain.TriplanarSharpness;
        if (surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfMap))
        {
            foreach (TerrainGround g in terrain.Grounds)
            {
                if (g.BumpStrength != 1.0)
                {
                    bumpOverrides[g.Surface] = (float)g.BumpStrength;
                }

                float tp = (float)g.TriplanarSharpness;
                if (surfMap.TryGetProperty(g.Surface, out JsonElement surfJson))
                {
                    if (surfJson.TryGetProperty("triplanar_sharpness", out JsonElement tsEl))
                    {
                        tp = Math.Max(tp, Math.Max(1f, tsEl.GetSingle()));
                    }
                    else if (surfJson.TryGetProperty("projection", out JsonElement pEl)
                        && string.Equals(pEl.GetString(), "triplanar", StringComparison.OrdinalIgnoreCase))
                    {
                        tp = Math.Max(tp, 4f);
                    }
                }

                if (tp > 0f)
                {
                    triplanarOverrides[g.Surface] = tp;
                    effectiveTerrainTriplanar = Math.Max(effectiveTerrainTriplanar, tp);
                }
            }
        }

        if (effectiveTerrainTriplanar > 0f && terrain.Grounds.Count > 0)
        {
            triplanarOverrides[terrain.Grounds[0].Surface] = effectiveTerrainTriplanar;
        }

        // The heightfield's unit is a metre, so the surfaces repeat every "size" of them.
        _materials = VoxelSurfaceMaterials.Create(_engine, _art, ctx.Rules, ctx.Set, surfaceSet, 1, triplanarOverrides, bumpOverrides);
        if (_materials is null)
        {
            return;
        }

        _ground = terrain.Grounds.Count == 1
            ? _materials[terrain.Grounds[0].Surface]
            : _engine.Graphics.CreateTerrainLayerMaterial(new TerrainLayerMaterialRequest(
                _materials[terrain.Grounds[0].Surface],
                terrain.Grounds.Skip(1).Select(ground => _materials[ground.Surface]).ToArray(),
                (float)terrain.Sharpness));

        float scale = (float)(1 / terrain.CellSize);
        double finest = Math.Max(0.25, Math.Min(terrain.SpacingX, terrain.SpacingZ));
        double farClipMetres = WorldCameraDomain.ResolveFor(ctx.Runner).FarClip * terrain.CellSize;
        double outerDefault = finest * TileCells * 48;
        List<HeightfieldRing> ringList =
        [
            new(finest, finest * TileCells * 3),
            new(finest * 4, finest * TileCells * 12),
            new(finest * 16, outerDefault),
        ];
        if (farClipMetres * 1.25 > outerDefault)
        {
            ringList.Add(new(finest * 64, Math.Max(finest * TileCells * 192, farClipMetres * 1.25)));
        }

        HeightfieldRing[] rings = [.. ringList];
        _heightfield = _engine.Heightfield.Create(new HeightfieldCreateRequest(
            TileCells,
            rings,
            new[] { new HeightfieldMaterial(0, _ground) },
            RenderLayer.Scene,
            Vector3.Zero,
            scale,
            HeightfieldFocus.At(0, 0)));
        _heights = new HeightfieldStreamer(_engine.Heightfield, _heightfield, new GroundSampler(terrain), 8, 0);

        if (terrain.Vegetation.Count == 0)
        {
            return;
        }

        double tileSize = finest * VegetationTileCells;
        _field = _engine.Vegetation.Create(new VegetationFieldCreateRequest(
            default, tileSize, VegetationTileCells, 64, VegetationFocus.At(0, 0, 0), RenderLayer.Scene, Vector3.Zero, scale));
        foreach (TerrainGrowth growth in terrain.Vegetation)
        {
            Grow(ctx, area, growth);
        }

        _vegetation = new VegetationStreamer(_engine.Vegetation, _field, new GrowthSampler(terrain), _ => { }, 8, 0);
    }

    /// <summary>Sets one vegetation layer growing: its picture standing upright on its bottom edge, sized in metres.</summary>
    private void Grow(GameAreaContext ctx, Definition area, TerrainGrowth growth)
    {
        Definition asset = ctx.Rules.Reference(area, $"{growth.Path}.sprite");
        if (_art.TextureFor(ctx.Set, asset) is not RenderResource texture || !ctx.Rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) image))
        {
            return;
        }

        float height = (float)growth.Height;
        Vector2 size = new(height * image.Width / image.Height, height);
        SpriteMaterialDescriptor material = new(
            SpriteLightingMode.Unlit,
            default,
            default,
            0f,
            0f,
            SpriteAlphaMode.Mask,
            0.5f,
            growth.Shadows ? SpriteShadowPolicy.Cast : SpriteShadowPolicy.None);
        VegetationSprite sprite = new(_engine.Graphics, new RenderResourceReference(texture), Vector2.Zero, Vector2.One, size, new Vector2(0.5f, 0), material, BillboardMode.Cylindrical);
        _sprites.Add(sprite);
        float reach = (float)growth.Reach;
        _engine.Vegetation.SetLayer(new VegetationLayerRequest(
            _field!,
            (uint)growth.Index,
            sprite.Look,
            default,
            (float)growth.Density,
            growth.Grounds,
            (float)growth.SlopeLimit,
            0f,
            (float)growth.ScaleMin,
            (float)growth.ScaleMax,
            Linear(growth.TintLow),
            Linear(growth.TintHigh),
            (uint)(growth.Index + 1) * 7919u,
            reach,
            reach * 0.25f,
            0f,
            0f,
            65536,
            growth.Shadows,
            0f,
            0f,
            0f));
    }

    /// <summary>Centres the rings and the vegetation on the camera, and takes in the tiles the workers have sampled since.</summary>
    private void Update()
    {
        if (_terrain is AreaTerrain terrain)
        {
            Vector3 eye = _eye.Position * (float)terrain.CellSize;
            Focus(terrain, eye.X, eye.Z);
        }

        _heights?.Update();
        _vegetation?.Update();
    }

    /// <summary>Moves the rings and the vegetation to (x, z) in metres; only when it has moved, since each move chooses the tiles again.</summary>
    private void Focus(AreaTerrain terrain, float x, float z)
    {
        if (_focus == new Vector2(x, z))
        {
            return;
        }

        _focus = new Vector2(x, z);
        if (_heightfield is not null)
        {
            _engine.Heightfield.SetFocus(new HeightfieldFocusRequest(_heightfield, HeightfieldFocus.At(x, z)));
        }

        if (_field is not null)
        {
            _engine.Vegetation.SetFocus(new VegetationFocusRequest(_field, VegetationFocus.At(x, terrain.HeightAt(x, z), z)));
        }
    }

    private static Vector3 Linear(string color)
    {
        AreaTerrain.TryParseColor(color, out byte r, out byte g, out byte b);
        return new Vector3(ToLinear(r), ToLinear(g), ToLinear(b));
    }

    private static float ToLinear(byte channel)
    {
        float c = channel / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>A heightfield tile's heights and ground weights, read from the terrain on a worker.</summary>
    private sealed class GroundSampler(AreaTerrain terrain) : IHeightfieldSampler
    {
        public void Sample(HeightfieldTileRequest tile, HeightfieldTileSamples samples)
        {
            int cells = (int)tile.TileCells;
            for (int j = -1; j <= cells + 1; j++)
            {
                for (int i = -1; i <= cells + 1; i++)
                {
                    samples.SetHeight(i, j, (float)terrain.HeightAt(tile.SampleX(i), tile.SampleZ(j)));
                }
            }

            if (terrain.Grounds.Count == 1)
            {
                return;
            }

            if (!terrain.BilinearGroundBlend)
            {
                for (int j = 0; j <= cells; j++)
                {
                    for (int i = 0; i <= cells; i++)
                    {
                        samples.SetLayerWeight(i, j, terrain.GroundIndexAt(tile.SampleX(i), tile.SampleZ(j)), 1f);
                    }
                }

                return;
            }

            Span<(int Index, float Weight)> weights = stackalloc (int, float)[4];
            for (int j = 0; j <= cells; j++)
            {
                for (int i = 0; i <= cells; i++)
                {
                    terrain.SampleGroundWeights(tile.SampleX(i), tile.SampleZ(j), weights, out int count);
                    for (int k = 0; k < count; k++)
                    {
                        samples.SetLayerWeight(i, j, weights[k].Index, weights[k].Weight);
                    }
                }
            }
        }
    }

    /// <summary>A vegetation tile's heights and ground classes, and the hand-placed copies standing in it, read from the terrain on a worker.</summary>
    private sealed class GrowthSampler(AreaTerrain terrain) : IVegetationSampler
    {
        public void Sample(VegetationTileRequest tile, VegetationTileSamples samples)
        {
            int cells = (int)tile.TileCells;
            for (int j = -1; j <= cells + 1; j++)
            {
                for (int i = -1; i <= cells + 1; i++)
                {
                    samples.SetHeight(i, j, (float)terrain.HeightAt(tile.SampleX(i), tile.SampleZ(j)));
                }
            }

            for (int j = 0; j <= cells; j++)
            {
                for (int i = 0; i <= cells; i++)
                {
                    samples.SetGround(i, j, (uint)terrain.GroundIndexAt(tile.SampleX(i), tile.SampleZ(j)));
                }
            }

            double size = tile.CellSize * cells;
            foreach (TerrainGrowth growth in terrain.Vegetation)
            {
                foreach (TerrainPlacement copy in growth.Placed)
                {
                    double x = copy.X * terrain.CellSize;
                    double z = copy.Y * terrain.CellSize;
                    if (x < tile.OriginX || x >= tile.OriginX + size || z < tile.OriginZ || z >= tile.OriginZ + size)
                    {
                        continue;
                    }

                    samples.Records.Add(new VegetationRecord(
                        (uint)growth.Index,
                        new Vector3((float)(x - tile.OriginX), (float)terrain.HeightAt(x, z), (float)(z - tile.OriginZ)),
                        (float)(copy.Yaw * Math.PI / 180),
                        (float)copy.Scale));
                }
            }
        }
    }
}
