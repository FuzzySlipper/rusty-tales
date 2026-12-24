using RustyTales.Core.Domains;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws an area from its edge-wall <c>map</c> as one generated mesh: walls
/// and doors textured from the area's <c>wall_set</c>, floor, and a ceiling
/// unless the area has a sky. It rebuilds when the area or anything that
/// changes its walls (found secrets, opened doors, pits) changes.
/// </summary>
public sealed class EdgeWallAreaRenderer : IAreaRenderer
{
    private static readonly Transform Placed = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly ulong _areaObject;
    private readonly Material _plain;
    private readonly Material _plainDoubleSided;
    private readonly Material _pit;
    private readonly List<IDisposable> _retired = [];
    private string? _key;
    private MeshResource? _mesh;
    private Appearance? _appearance;

    public EdgeWallAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
        _areaObject = services.Ids.Objects.Take();
        _plain = AreaMaterials.Plain(_engine.Graphics);
        _plainDoubleSided = AreaMaterials.PlainDoubleSided(_engine.Graphics);
        _pit = AreaMaterials.Pit(_engine.Graphics);
    }

    public string Kind => RendererKinds.EdgeWalls;

    internal bool LastWallDoubleSided { get; private set; }

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        AreaMap map = ctx.Runner.Grid.PlayerMap(ctx.Area);
        string key = $"{scene.View}|{AreaBuildKey.Of(ctx.Set, ctx.Runner, ctx.Area)}";
        if (key != _key)
        {
            Leave();
            _key = key;
            Build(scene, ctx, map);
        }

        if (_appearance is not null)
        {
            facts.Appearances.Add(new AppearanceFact(_areaObject, false, 0, Placed, _appearance, true, RenderLayer.Scene));
        }

        return AreaLayout.Grid(map.Width, map.Height);
    }

    public bool Tick(PlaybackFrames frames) => false;

    public void Leave()
    {
        if (_appearance is not null)
        {
            _retired.Add(_appearance);
            _retired.Add(_mesh!);
        }

        _appearance = null;
        _mesh = null;
        _key = null;
    }

    public void ReleaseRetired() => AreaMaterials.Release(_retired);

    public void Dispose()
    {
        Leave();
        ReleaseRetired();
        _pit.Dispose();
        _plainDoubleSided.Dispose();
        _plain.Dispose();
    }

    private void Build(AreaScene scene, GameAreaContext ctx, AreaMap map)
    {
        RuleSet rules = ctx.Rules;
        Definition area = ctx.Area;
        Definition? wallSet = AreaPresentation.EffectiveWallSet(rules, ctx.Runner.State, area);
        SceneArt.Art? art = wallSet is null ? null : _art.ArtFor(ctx.Set, wallSet);
        Dictionary<string, UvRect> frames = art is null ? AreaMaterials.PlainFrames() : SceneArt.Regions(wallSet!, rules.ImageSizes[wallSet!]);
        ApplyWallSlotFrames(frames, AreaPresentation.EffectiveWallSlots(ctx.Runner.State, area));
        LastWallFrames = frames;
        bool hasSky = area.Json.TryGetProperty("sky", out _);
        bool includeCeiling = !hasSky && scene.View == AreaViewMode.FirstPerson;
        AreaWallStyle wallStyle = AreaMaterials.ResolveWallStyle(area, wallSet, AreaPresentation.EffectiveWallStyleName(ctx.Runner.State, area));
        bool spriteQuads = wallStyle == AreaWallStyle.SpriteQuads;
        bool separateFlats = spriteQuads || (art is not null && art.AlphaMode != MaterialAlphaMode.Opaque);
        AreaGeometry geometry = AreaMesh.Build(
            map,
            frames,
            includeFloor: true,
            includeCeiling: includeCeiling,
            pitCells: AreaMaterials.PitCells(ctx.Runner, area),
            wallStyle: wallStyle,
            separateOpaqueFlats: separateFlats);
        Material wallMat = art is not null ? art.GetWallMaterial(_engine.Graphics, doubleSided: spriteQuads) : (spriteQuads ? _plainDoubleSided : _plain);
        LastWallDoubleSided = spriteQuads;
        Material flatMat = art is not null ? art.GetOpaqueMaterial(_engine.Graphics) : _plain;
        _mesh = AreaMaterials.Mesh(_engine.Graphics, geometry, slot => slot switch
        {
            AreaMesh.TexturedSlot => wallMat,
            AreaMesh.FloorCeilingSlot => flatMat,
            AreaMesh.PitSlot => _pit,
            _ => _plain,
        });
        _appearance = _engine.Graphics.CreateMeshAppearance(_mesh);
    }

    internal IReadOnlyDictionary<string, UvRect>? LastWallFrames { get; private set; }

    internal static void ApplyWallSlotFrames(Dictionary<string, UvRect> frames, IReadOnlyDictionary<string, string>? slots)
    {
        if (slots is null || slots.Count == 0)
        {
            return;
        }

        Dictionary<string, UvRect> original = new(frames, StringComparer.Ordinal);
        foreach ((string slot, string target) in slots)
        {
            if (original.TryGetValue(target, out UvRect replacement))
            {
                frames[slot] = replacement;
            }
        }
    }
}

/// <summary>
/// Draws an area's <c>tilemap</c> layers as tiles on the ground. From above
/// (an <c>overhead</c> view) the tiles are tinted by the area's authored
/// lighting and unlit cells are masked; in a first-person view the
/// blocks_sight tiles (or the area's edge-wall <c>map</c>, when it has one)
/// stand up as walls.
/// </summary>
public sealed class TilemapAreaRenderer : IAreaRenderer
{
    private static readonly Transform Placed = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    private const int ChunkSize = 32;
    private const int ChunkThreshold = 64;

    private sealed record TileChunk(
        ulong TilesObjectId,
        ulong WallsObjectId,
        string Key,
        MeshResource? TilesMesh,
        Appearance? Tiles,
        MeshResource? WallsMesh,
        Appearance? Walls);

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly SceneIds _ids;
    private readonly SceneEye _eye;
    private readonly PlaceMeshOverlay _placeMesh;
    private readonly ulong _tilesObject;
    private readonly ulong _wallsObject;
    private readonly ulong _fogObject;
    private readonly Material _plain;
    private readonly Material _plainDoubleSided;
    private readonly Material _pit;
    private readonly Material _fogMaterial;
    private readonly List<IDisposable> _retired = [];
    private readonly Dictionary<(int Cx, int Cy), TileChunk> _chunks = [];
    private string? _key;
    private string? _chunkAreaKey;
    private Material? _chunkTileMaterial;
    private Material? _chunkWallMaterial;
    private Dictionary<string, UvRect>? _chunkWallFrames;
    private MeshResource? _tilesMesh;
    private Appearance? _tiles;
    private MeshResource? _wallsMesh;
    private Appearance? _walls;
    private Material? _tintedTiles;
    private RenderResource? _tileTexture;
    private string? _tintKey;
    private string? _fogKey;
    private MeshResource? _fogMesh;
    private Appearance? _fog;
    private (int Cx, int Cy) _lastEyeChunk = (int.MinValue, int.MinValue);

    public TilemapAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
        _ids = services.Ids;
        _eye = services.Eye;
        _placeMesh = new PlaceMeshOverlay(services);
        _tilesObject = services.Ids.Objects.Take();
        _wallsObject = services.Ids.Objects.Take();
        _fogObject = services.Ids.Objects.Take();
        _plain = AreaMaterials.Plain(_engine.Graphics);
        _plainDoubleSided = AreaMaterials.PlainDoubleSided(_engine.Graphics);
        _pit = AreaMaterials.Pit(_engine.Graphics);
        _fogMaterial = _engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.004f, 0.004f, 0.008f, 1), default, 1.0f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false) with { Unlit = true });
    }

    public string Kind => RendererKinds.Tilemap;

    internal bool LastWallDoubleSided { get; private set; }

    internal IReadOnlyDictionary<string, UvRect>? LastWallFrames { get; private set; }

    internal ResolvedTilemap? LastRenderedTilemap { get; private set; }

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        ResolvedTilemap tilemap = AreaPresentation.EffectiveTilemap(ctx.Rules, ctx.Runner.State, ctx.Area)
            ?? ctx.Rules.AreaTilemaps[ctx.Area];
        LastRenderedTilemap = tilemap;
        bool chunked = tilemap.Width > ChunkThreshold || tilemap.Height > ChunkThreshold;
        if (chunked)
        {
            ShowChunked(scene, ctx, tilemap, facts);
        }
        else
        {
            string key = $"{scene.View}|{AreaBuildKey.Of(ctx.Set, ctx.Runner, ctx.Area)}";
            if (key != _key)
            {
                Leave();
                _key = key;
                Build(scene, ctx, tilemap);
            }

            UpdateTint(ctx.Lighting);
            if (_tiles is not null)
            {
                facts.Appearances.Add(new AppearanceFact(_tilesObject, false, 0, Placed, _tiles, true, RenderLayer.Scene));
            }

            if (_walls is not null)
            {
                facts.Appearances.Add(new AppearanceFact(_wallsObject, false, 0, Placed, _walls, true, RenderLayer.Scene));
            }
        }

        if (scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric)
        {
            ShowFog(ctx, tilemap, facts);
        }
        else
        {
            RetireFog();
        }

        _placeMesh.Show(scene, facts);
        return AreaLayout.Grid(tilemap.Width, tilemap.Height, tilemap.Zoom);
    }

    public bool Tick(PlaybackFrames frames)
    {
        if (_chunkAreaKey is null)
        {
            return false;
        }

        Vector3 pos = _eye.Position;
        if (float.IsNaN(pos.X) || float.IsNaN(pos.Z))
        {
            return false;
        }

        (int cx, int cy) = ((int)MathF.Floor(pos.X / ChunkSize), (int)MathF.Floor(pos.Z / ChunkSize));
        if ((cx, cy) != _lastEyeChunk)
        {
            _lastEyeChunk = (cx, cy);
            return true;
        }

        return false;
    }

    public void Leave()
    {
        RetireFog();
        RetireChunks();
        _placeMesh.Leave();
        if (_tiles is not null)
        {
            _retired.Add(_tiles);
            _retired.Add(_tilesMesh!);
        }

        if (_walls is not null)
        {
            _retired.Add(_walls);
            _retired.Add(_wallsMesh!);
        }

        if (_tintedTiles is not null)
        {
            _retired.Add(_tintedTiles);
        }

        _tiles = null;
        _tilesMesh = null;
        _walls = null;
        _wallsMesh = null;
        _tintedTiles = null;
        _tileTexture = null;
        _tintKey = null;
        _key = null;
        _chunkAreaKey = null;
        _chunkTileMaterial = null;
        _chunkWallMaterial = null;
        _chunkWallFrames = null;
        _lastEyeChunk = (int.MinValue, int.MinValue);
    }

    private void RetireChunks()
    {
        foreach (TileChunk chunk in _chunks.Values)
        {
            RetireChunkResources(chunk);
        }

        _chunks.Clear();
    }

    private void RetireChunkResources(TileChunk chunk)
    {
        if (chunk.Tiles is not null)
        {
            _retired.Add(chunk.Tiles);
            _retired.Add(chunk.TilesMesh!);
        }

        if (chunk.Walls is not null)
        {
            _retired.Add(chunk.Walls);
            _retired.Add(chunk.WallsMesh!);
        }
    }

    private void ShowChunked(AreaScene scene, GameAreaContext ctx, ResolvedTilemap tilemap, SceneFacts facts)
    {
        RuleSet rules = ctx.Rules;
        ModuleSet set = ctx.Set;
        CampaignRunner runner = ctx.Runner;
        Definition area = ctx.Area;
        string areaKey = $"{scene.View}|{AreaBuildKey.AreaIdentity(set, runner, area)}|{AreaPresentation.CacheKey(runner.State, area)}";
        if (areaKey != _chunkAreaKey)
        {
            Leave();
            _chunkAreaKey = areaKey;
            Definition sheet = tilemap.Tileset.Sheet;
            SceneArt.Art? tileArt = _art.ArtFor(set, sheet);
            if (tileArt is not null && area.Json.TryGetProperty("lighting", out _))
            {
                _tileTexture = tileArt.Texture;
                _tintKey = null;
                _tintedTiles = _engine.Graphics.CreateMaterial(TileMaterial(new Color(1, 1, 1, 1), tileArt.Texture));
                _chunkTileMaterial = _tintedTiles;
            }
            else
            {
                _chunkTileMaterial = tileArt is not null ? tileArt.GetAlphaMaskMaterial(_engine.Graphics) : _plain;
            }

            if (scene.View == AreaViewMode.FirstPerson)
            {
                Definition? wallSet = AreaPresentation.EffectiveWallSet(rules, runner.State, area);
                SceneArt.Art? wallArt = wallSet is null ? null : _art.ArtFor(set, wallSet);
                _chunkWallFrames = wallArt is null ? null : SceneArt.Regions(wallSet!, rules.ImageSizes[wallSet!]);
                if (_chunkWallFrames is not null)
                {
                    EdgeWallAreaRenderer.ApplyWallSlotFrames(_chunkWallFrames, AreaPresentation.EffectiveWallSlots(runner.State, area));
                }

                LastWallFrames = _chunkWallFrames;
                _chunkWallMaterial = wallArt?.Material ?? _chunkTileMaterial;
            }
        }

        UpdateTint(ctx.Lighting);

        IReadOnlyDictionary<char, int>? frameOverrides = runner.Lighting.ResolveDynamicTileFrames(area);
        IReadOnlyDictionary<char, bool>? passabilityOverrides = runner.Lighting.ResolveDynamicTilePassability(area);
        HashSet<(int X, int Y)>? opened = AreaMaterials.CellsIn(runner.State.OpenedCells, area);
        HashSet<(int X, int Y)>? closed = AreaMaterials.CellsIn(runner.State.ClosedCells, area);
        Dictionary<(int X, int Y), char>? tileOverrides = runner.State.TileOverridesIn(area);
        HashSet<(int X, int Y)>? pits = AreaMaterials.PitCells(runner, area);
        HashSet<(int X, int Y)>? hiddenRoofs = scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric ? runner.Grid.CutawayRoofCells(area) : null;

        string globalOverridesKey = BuildGlobalOverridesKey(frameOverrides, passabilityOverrides);
        int focusX = runner.State.X;
        int focusY = runner.State.Y;
        double zoomSpan = Math.Max(tilemap.Zoom ?? 16.0, 16.0);
        int halfRadiusTiles = (int)Math.Ceiling(zoomSpan * 1.6) + ChunkSize;
        int maxCx = (tilemap.Width - 1) / ChunkSize;
        int maxCy = (tilemap.Height - 1) / ChunkSize;
        int minChunkX = Math.Clamp((focusX - halfRadiusTiles) / ChunkSize, 0, maxCx);
        int maxChunkX = Math.Clamp((focusX + halfRadiusTiles) / ChunkSize, 0, maxCx);
        int minChunkY = Math.Clamp((focusY - halfRadiusTiles) / ChunkSize, 0, maxCy);
        int maxChunkY = Math.Clamp((focusY + halfRadiusTiles) / ChunkSize, 0, maxCy);
        _lastEyeChunk = (focusX / ChunkSize, focusY / ChunkSize);

        // Evict distant chunks so GPU memory stays bounded regardless of world size.
        int keepMargin = 2;
        List<(int Cx, int Cy)> evict = [];
        foreach ((int cx, int cy) in _chunks.Keys)
        {
            if (cx < minChunkX - keepMargin || cx > maxChunkX + keepMargin
                || cy < minChunkY - keepMargin || cy > maxChunkY + keepMargin)
            {
                evict.Add((cx, cy));
            }
        }

        foreach ((int cx, int cy) in evict)
        {
            RetireChunkResources(_chunks[(cx, cy)]);
            _chunks.Remove((cx, cy));
        }

        Definition sheetAsset = tilemap.Tileset.Sheet;
        (int Width, int Height) sheetSize = rules.ImageSizes[sheetAsset];
        Material tileMat = _chunkTileMaterial ?? _plain;

        for (int cy = minChunkY; cy <= maxChunkY; cy++)
        {
            int y0 = cy * ChunkSize;
            int y1 = Math.Min(tilemap.Height, y0 + ChunkSize);
            for (int cx = minChunkX; cx <= maxChunkX; cx++)
            {
                int x0 = cx * ChunkSize;
                int x1 = Math.Min(tilemap.Width, x0 + ChunkSize);
                string chunkKey = BuildChunkDynamicKey(globalOverridesKey, x0, y0, x1, y1, opened, closed, tileOverrides, pits, hiddenRoofs);
                if (!_chunks.TryGetValue((cx, cy), out TileChunk? chunk) || chunk.Key != chunkKey)
                {
                    ulong tilesObj = chunk?.TilesObjectId ?? _ids.Objects.Take();
                    ulong wallsObj = chunk?.WallsObjectId ?? _ids.Objects.Take();
                    if (chunk is not null)
                    {
                        RetireChunkResources(chunk);
                    }

                    AreaGeometry tileGeo = AreaMesh.TilemapRegion(tilemap, sheetAsset, sheetSize, x0, y0, x1, y1, opened, closed, frameOverrides, pits, hiddenRoofs, tileOverrides);
                    MeshResource? tilesMesh = null;
                    Appearance? tilesApp = null;
                    if (tileGeo.Indices.Length > 0)
                    {
                        tilesMesh = AreaMaterials.Mesh(_engine.Graphics, tileGeo, slot => slot switch
                        {
                            AreaMesh.TexturedSlot => tileMat,
                            AreaMesh.PitSlot => _pit,
                            _ => _plain,
                        });
                        tilesApp = _engine.Graphics.CreateMeshAppearance(tilesMesh);
                    }

                    MeshResource? wallsMesh = null;
                    Appearance? wallsApp = null;
                    if (scene.View == AreaViewMode.FirstPerson)
                    {
                        AreaGeometry wallGeo = AreaMesh.TilemapWallsRegion(tilemap, sheetAsset, sheetSize, x0, y0, x1, y1, _chunkWallFrames, opened, closed, frameOverrides, passabilityOverrides);
                        if (wallGeo.Indices.Length > 0)
                        {
                            Material wallMat = _chunkWallMaterial ?? tileMat;
                            wallsMesh = AreaMaterials.Mesh(_engine.Graphics, wallGeo, slot => slot == AreaMesh.TexturedSlot ? wallMat : _plain);
                            wallsApp = _engine.Graphics.CreateMeshAppearance(wallsMesh);
                        }
                    }

                    chunk = new TileChunk(tilesObj, wallsObj, chunkKey, tilesMesh, tilesApp, wallsMesh, wallsApp);
                    _chunks[(cx, cy)] = chunk;
                }

                if (chunk.Tiles is not null)
                {
                    facts.Appearances.Add(new AppearanceFact(chunk.TilesObjectId, false, 0, Placed, chunk.Tiles, true, RenderLayer.Scene));
                }

                if (chunk.Walls is not null)
                {
                    facts.Appearances.Add(new AppearanceFact(chunk.WallsObjectId, false, 0, Placed, chunk.Walls, true, RenderLayer.Scene));
                }
            }
        }
    }

    private static string BuildGlobalOverridesKey(
        IReadOnlyDictionary<char, int>? frameOverrides,
        IReadOnlyDictionary<char, bool>? passabilityOverrides)
    {
        string f = frameOverrides is { Count: > 0 }
            ? string.Join(',', frameOverrides.OrderBy(e => e.Key).Select(e => $"{e.Key}:{e.Value}"))
            : "";
        string p = passabilityOverrides is { Count: > 0 }
            ? string.Join(',', passabilityOverrides.OrderBy(e => e.Key).Select(e => $"{e.Key}:{(e.Value ? '1' : '0')}"))
            : "";
        return $"{f}|{p}";
    }

    private static string BuildChunkDynamicKey(
        string globalKey,
        int x0,
        int y0,
        int x1,
        int y1,
        HashSet<(int X, int Y)>? opened,
        HashSet<(int X, int Y)>? closed,
        Dictionary<(int X, int Y), char>? tileOverrides,
        HashSet<(int X, int Y)>? pits,
        HashSet<(int X, int Y)>? hiddenRoofs)
    {
        string Filter(HashSet<(int X, int Y)>? set)
        {
            if (set is null || set.Count == 0)
            {
                return "";
            }

            List<(int X, int Y)> local = [];
            foreach ((int x, int y) in set)
            {
                if (x >= x0 && x < x1 && y >= y0 && y < y1)
                {
                    local.Add((x, y));
                }
            }

            if (local.Count == 0)
            {
                return "";
            }

            local.Sort();
            return string.Join(',', local.Select(c => $"{c.X}:{c.Y}"));
        }

        string tileOvKey = "";
        if (tileOverrides is { Count: > 0 })
        {
            List<((int X, int Y) Pos, char Glyph)> localOv = [];
            foreach (((int x, int y), char glyph) in tileOverrides)
            {
                if (x >= x0 && x < x1 && y >= y0 && y < y1)
                {
                    localOv.Add(((x, y), glyph));
                }
            }

            if (localOv.Count > 0)
            {
                localOv.Sort((a, b) => a.Pos.CompareTo(b.Pos));
                tileOvKey = string.Join(',', localOv.Select(e => $"{e.Pos.X}:{e.Pos.Y}={e.Glyph}"));
            }
        }

        return $"{globalKey}@{Filter(opened)}@{Filter(closed)}@{tileOvKey}@{Filter(pits)}@{Filter(hiddenRoofs)}";
    }

    public void ReleaseRetired()
    {
        AreaMaterials.Release(_retired);
        _placeMesh.ReleaseRetired();
    }

    public void Dispose()
    {
        Leave();
        ReleaseRetired();
        _placeMesh.Dispose();
        _fogMaterial.Dispose();
        _pit.Dispose();
        _plainDoubleSided.Dispose();
        _plain.Dispose();
    }

    private void Build(AreaScene scene, GameAreaContext ctx, ResolvedTilemap tilemap)
    {
        RuleSet rules = ctx.Rules;
        ModuleSet set = ctx.Set;
        CampaignRunner runner = ctx.Runner;
        Definition area = ctx.Area;
        IReadOnlyDictionary<char, int>? frameOverrides = runner.Lighting.ResolveDynamicTileFrames(area);
        IReadOnlyDictionary<char, bool>? passabilityOverrides = runner.Lighting.ResolveDynamicTilePassability(area);
        HashSet<(int X, int Y)>? opened = AreaMaterials.CellsIn(runner.State.OpenedCells, area);
        HashSet<(int X, int Y)>? closed = AreaMaterials.CellsIn(runner.State.ClosedCells, area);
        Dictionary<(int X, int Y), char>? tileOverrides = runner.State.TileOverridesIn(area);
        HashSet<(int X, int Y)>? pits = AreaMaterials.PitCells(runner, area);
        HashSet<(int X, int Y)>? hiddenRoofs = scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric ? runner.Grid.CutawayRoofCells(area) : null;

        Definition sheet = tilemap.Tileset.Sheet;
        SceneArt.Art? tileArt = _art.ArtFor(set, sheet);
        AreaGeometry tileGeo = AreaMesh.Tilemap(tilemap, sheet, rules.ImageSizes[sheet], opened, closed, frameOverrides, pits, hiddenRoofs, tileOverrides);
        Material tileMat;
        if (tileArt is not null && area.Json.TryGetProperty("lighting", out _))
        {
            // Lit areas tint their tiles toward the authored light colour, so they get a material of their own.
            _tileTexture = tileArt.Texture;
            _tintKey = null;
            _tintedTiles = _engine.Graphics.CreateMaterial(TileMaterial(new Color(1, 1, 1, 1), tileArt.Texture));
            tileMat = _tintedTiles;
        }
        else
        {
            tileMat = tileArt is not null ? tileArt.GetAlphaMaskMaterial(_engine.Graphics) : _plain;
        }

        _tilesMesh = AreaMaterials.Mesh(_engine.Graphics, tileGeo, slot => slot switch
        {
            AreaMesh.TexturedSlot => tileMat,
            AreaMesh.PitSlot => _pit,
            _ => _plain,
        });
        _tiles = _engine.Graphics.CreateMeshAppearance(_tilesMesh);

        if (scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric)
        {
            return;
        }

        Definition? wallSet = AreaPresentation.EffectiveWallSet(rules, runner.State, area);
        SceneArt.Art? wallArt = wallSet is null ? null : _art.ArtFor(set, wallSet);
        Dictionary<string, UvRect>? wallFrames = wallArt is null ? null : SceneArt.Regions(wallSet!, rules.ImageSizes[wallSet!]);
        if (wallFrames is not null)
        {
            EdgeWallAreaRenderer.ApplyWallSlotFrames(wallFrames, AreaPresentation.EffectiveWallSlots(runner.State, area));
        }

        LastWallFrames = wallFrames;
        Definition mapSource = AreaPresentation.EffectiveMapSource(rules, runner.State, area);
        bool hasMap = mapSource.Json.TryGetProperty("map", out _);
        bool hasSky = area.Json.TryGetProperty("sky", out _);
        AreaWallStyle wallStyle = AreaMaterials.ResolveWallStyle(area, wallSet, AreaPresentation.EffectiveWallStyleName(runner.State, area));
        bool spriteQuads = hasMap && wallStyle == AreaWallStyle.SpriteQuads;
        bool separateFlats = hasMap && (spriteQuads || (wallArt is not null && wallArt.AlphaMode != MaterialAlphaMode.Opaque));
        AreaGeometry wallGeo = hasMap
            ? AreaMesh.Build(runner.Grid.PlayerMap(area), wallFrames ?? AreaMaterials.PlainFrames(), includeFloor: false, includeCeiling: !hasSky, wallStyle: wallStyle, separateOpaqueFlats: separateFlats)
            : AreaMesh.TilemapWalls(tilemap, sheet, rules.ImageSizes[sheet], wallFrames, opened, closed, frameOverrides, passabilityOverrides);
        if (wallGeo.Indices.Length > 0)
        {
            Material wallMat = wallArt is not null ? wallArt.GetWallMaterial(_engine.Graphics, doubleSided: spriteQuads) : (hasMap ? (spriteQuads ? _plainDoubleSided : _plain) : tileMat);
            LastWallDoubleSided = spriteQuads;
            Material flatMat = wallArt is not null ? wallArt.GetOpaqueMaterial(_engine.Graphics) : _plain;
            _wallsMesh = AreaMaterials.Mesh(_engine.Graphics, wallGeo, slot => slot switch
            {
                AreaMesh.TexturedSlot => wallMat,
                AreaMesh.FloorCeilingSlot => flatMat,
                _ => _plain,
            });
            _walls = _engine.Graphics.CreateMeshAppearance(_wallsMesh);
        }
    }

    private void UpdateTint(AreaLighting lighting)
    {
        if (_tintedTiles is null || _tileTexture is null)
        {
            return;
        }

        Color tint = new(1, 1, 1, 1);
        if (lighting.HasLighting && AreaMaterials.TryParseHexColor(lighting.Tint, out Vector3 authored))
        {
            // Blend gently toward the authored tint in linear space so dusk amber / moonlight blue / crimson
            // read unmistakably on pixel-art tiles without crushing texture detail.
            tint = new Color(0.25f + (0.75f * authored.X), 0.25f + (0.75f * authored.Y), 0.25f + (0.75f * authored.Z), 1f);
        }

        string key = $"{tint.R:F3},{tint.G:F3},{tint.B:F3}";
        if (key == _tintKey)
        {
            return;
        }

        _tintKey = key;
        _engine.Graphics.UpdateMaterial(new MaterialUpdateRequest(_tintedTiles, TileMaterial(tint, _tileTexture)));
    }

    private static MaterialRequest TileMaterial(Color tint, RenderResource texture) =>
        new(tint, texture, 0.95f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false, MaterialAlphaMode.Mask, 0.5f);

    /// <summary>Masks the cells the party can't see from above.</summary>
    private void ShowFog(GameAreaContext ctx, ResolvedTilemap tilemap, SceneFacts facts)
    {
        AreaLighting lighting = ctx.Lighting;
        if (lighting.VisibleCells is null)
        {
            RetireFog();
            return;
        }

        CampaignState state = ctx.Runner.State;
        string edgeKey = state.EdgeOverrides.Count > 0
            ? string.Join(',', state.EdgeOverrides.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={EdgeNames.Name(e.Value)}"))
            : "";
        string tileOvKey = state.TileOverrides.Count > 0
            ? string.Join(',', state.TileOverrides.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"))
            : "";
        string key = $"{ctx.Area.QualifiedId}@{state.X},{state.Y}@{lighting.EffectiveRadius}@{lighting.LineOfSight}@{edgeKey}@{tileOvKey}@{string.Join(',', state.OpenedCells.Order(StringComparer.Ordinal))}@{string.Join(',', state.ClosedCells.Order(StringComparer.Ordinal))}";
        if (key != _fogKey)
        {
            RetireFog();
            _fogKey = key;
            float fogY = Math.Max(0.03f, (tilemap.Layers.Count * 0.01f) + 0.01f);
            AreaGeometry fogGeo;
            if (tilemap.Width > ChunkThreshold || tilemap.Height > ChunkThreshold)
            {
                int fogHalf = Math.Max(lighting.EffectiveRadius + 8, (int)Math.Ceiling(Math.Max(tilemap.Zoom ?? 16.0, 16.0) * 1.6) + ChunkSize);
                fogGeo = AreaMesh.ShadowMaskRegion(
                    tilemap.Width,
                    tilemap.Height,
                    fogY,
                    lighting.VisibleCells,
                    state.X - fogHalf,
                    state.Y - fogHalf,
                    state.X + fogHalf + 1,
                    state.Y + fogHalf + 1);
            }
            else
            {
                fogGeo = AreaMesh.ShadowMask(tilemap.Width, tilemap.Height, fogY, lighting.VisibleCells);
            }

            if (fogGeo.Indices.Length > 0)
            {
                _fogMesh = AreaMaterials.Mesh(_engine.Graphics, fogGeo, _ => _fogMaterial);
                _fog = _engine.Graphics.CreateMeshAppearance(_fogMesh);
            }
        }

        if (_fog is not null)
        {
            facts.Appearances.Add(new AppearanceFact(_fogObject, false, 0, Placed, _fog, true, RenderLayer.Scene));
        }
    }

    private void RetireFog()
    {
        if (_fog is not null)
        {
            _retired.Add(_fog);
            _retired.Add(_fogMesh!);
        }

        _fog = null;
        _fogMesh = null;
        _fogKey = null;
    }
}

/// <summary>What the built-in area renderers share: their plain materials, build keys and mesh creation.</summary>
internal static class AreaMaterials
{
    /// <summary>Resolves the effective edge-wall style (<c>area.wall_style</c>, else <c>wall_set.wall_style</c>, else <see cref="AreaWallStyle.Slab"/>).</summary>
    public static AreaWallStyle ResolveWallStyle(Definition area, Definition? wallSet, string? styleOverride = null)
    {
        string? raw = !string.IsNullOrWhiteSpace(styleOverride) ? styleOverride : null;
        if (raw is null && area.Json.TryGetProperty("wall_style", out JsonElement areaStyle) && areaStyle.ValueKind == JsonValueKind.String)
        {
            raw = areaStyle.GetString();
        }
        else if (raw is null && wallSet is not null && wallSet.Json.TryGetProperty("wall_style", out JsonElement wsStyle) && wsStyle.ValueKind == JsonValueKind.String)
        {
            raw = wsStyle.GetString();
        }

        return string.Equals(raw, "sprite_quads", StringComparison.Ordinal)
            ? AreaWallStyle.SpriteQuads
            : AreaWallStyle.Slab;
    }

    public static Material Plain(IGraphicsService graphics) =>
        graphics.CreateMaterial(new MaterialRequest(new Color(0.25f, 0.24f, 0.22f, 1), default, 0.95f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));

    public static Material PlainDoubleSided(IGraphicsService graphics) =>
        graphics.CreateMaterial(new MaterialRequest(new Color(0.25f, 0.24f, 0.22f, 1), default, 0.95f, new Color(1, 1, 1, 1), Vector3.Zero, 0, true));

    public static Material Pit(IGraphicsService graphics) =>
        graphics.CreateMaterial(new MaterialRequest(new Color(0.03f, 0.03f, 0.05f, 1), default, 1.0f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));

    /// <summary>Without a wall set, walls and doors draw in the plain material.</summary>
    public static Dictionary<string, UvRect> PlainFrames()
    {
        UvRect whole = new(0, 0, 1, 1);
        return new Dictionary<string, UvRect> { ["wall"] = whole, ["door"] = whole };
    }

    public static HashSet<(int X, int Y)>? PitCells(CampaignRunner runner, Definition area)
    {
        IReadOnlyList<ActivePitInfo> pits = runner.Puzzles.ActivePitsInArea(area);
        return pits.Count > 0 ? pits.Select(p => (p.X, p.Y)).ToHashSet() : null;
    }

    /// <summary>The cells of <paramref name="area"/> among state keys of the form <c>area@x,y</c>.</summary>
    public static HashSet<(int X, int Y)>? CellsIn(IReadOnlyCollection<string> cellKeys, Definition area)
    {
        if (cellKeys.Count == 0)
        {
            return null;
        }

        string prefix = $"{area.QualifiedId}@";
        HashSet<(int X, int Y)>? coords = null;
        foreach (string key in cellKeys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            string rest = key[prefix.Length..];
            int comma = rest.IndexOf(',', StringComparison.Ordinal);
            if (comma > 0
                && int.TryParse(rest[..comma], out int x)
                && int.TryParse(rest[(comma + 1)..], out int y))
            {
                coords ??= [];
                coords.Add((x, y));
            }
        }

        return coords;
    }

    /// <summary>A mesh of <paramref name="geometry"/>, binding each slot its groups use (and no other) to a material.</summary>
    public static MeshResource Mesh(IGraphicsService graphics, AreaGeometry geometry, Func<uint, Material> materialFor)
    {
        return graphics.CreateMeshResource(new MeshResourceCreateRequest(
            geometry.Positions,
            geometry.Normals,
            geometry.Uvs,
            geometry.Indices,
            geometry.Groups.Select(group => new MeshGroup(group.Slot, group.Start, group.Count)).ToArray(),
            geometry.Groups.Select(group => new MeshMaterialBinding(group.Slot, materialFor(group.Slot))).ToArray()));
    }

    public static void Release(List<IDisposable> retired)
    {
        foreach (IDisposable handle in retired)
        {
            handle.Dispose();
        }

        retired.Clear();
    }

    public static bool TryParseHexColor(string? hex, out Vector3 rgb)
    {
        rgb = Vector3.One;
        if (string.IsNullOrWhiteSpace(hex) || hex[0] != '#')
        {
            return false;
        }

        string body = hex[1..];
        if (body.Length == 3
            && int.TryParse(body[0..1], System.Globalization.NumberStyles.HexNumber, null, out int r3)
            && int.TryParse(body[1..2], System.Globalization.NumberStyles.HexNumber, null, out int g3)
            && int.TryParse(body[2..3], System.Globalization.NumberStyles.HexNumber, null, out int b3))
        {
            rgb = new Vector3((r3 * 17) / 255f, (g3 * 17) / 255f, (b3 * 17) / 255f);
            return true;
        }

        if ((body.Length == 6 || body.Length == 8)
            && int.TryParse(body[0..2], System.Globalization.NumberStyles.HexNumber, null, out int r6)
            && int.TryParse(body[2..4], System.Globalization.NumberStyles.HexNumber, null, out int g6)
            && int.TryParse(body[4..6], System.Globalization.NumberStyles.HexNumber, null, out int b6))
        {
            rgb = new Vector3(r6 / 255f, g6 / 255f, b6 / 255f);
            return true;
        }

        return false;
    }
}
