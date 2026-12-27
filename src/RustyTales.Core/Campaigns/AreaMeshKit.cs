using System.Globalization;
using System.Numerics;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// One placed kit mesh instance produced by <see cref="AreaMeshKit.Plan"/>:
/// its piece ID, module-relative <c>.glb</c> path, optional kit material override,
/// cell-space position, clockwise yaw in degrees (0 = north, 90 = east, 180 = south,
/// 270 = west), and local scale in cell units.
/// </summary>
public sealed record MeshKitPlacement(
    string PieceId,
    string MeshPath,
    string? MaterialOverride,
    Vector3 Position,
    float YawDegrees,
    Vector3 Scale);

/// <summary>One material declared on a <c>mesh_kit</c>.</summary>
public sealed record MeshKitMaterial(
    string Name,
    string? TextureId,
    string? NormalId,
    float NormalScale,
    string Color,
    float Roughness,
    float Metalness,
    string Glow,
    string AlphaMode,
    float AlphaCutoff,
    bool DoubleSided = false,
    bool FoliageLighting = false,
    float AmbientLift = 0f,
    float WindBend = 0f,
    float WindFlutter = 0f,
    float GrazingFadeLow = 0f,
    float GrazingFadeHigh = 0f,
    float GrazingTexels = MeshKitDomain.DefaultGrazingTexels);

/// <summary>One light attached in piece-local kit metres to a <see cref="MeshKitPiece"/>.</summary>
public sealed record MeshKitPieceLight(
    Vector3 Offset,
    string Color,
    float Intensity,
    float Range,
    string? WhenPath,
    string Mode,
    float Speed,
    float MinIntensity,
    LightBeam Beam);

/// <summary>One mesh piece declared on a <c>mesh_kit</c>.</summary>
public sealed record MeshKitPiece(
    string Id,
    string MeshPath,
    IReadOnlyList<string> Variants,
    string? Material,
    Vector3 Offset,
    float YawDegrees,
    Vector3 Scale,
    IReadOnlyList<MeshKitPieceLight>? Lights = null)
{
    public IReadOnlyList<MeshKitPieceLight> AttachedLights => Lights ?? [];
}

/// <summary>
/// Reads an area's <c>mesh_kit</c> block together with its referenced
/// <c>mesh_kit</c> definition, computes per-cell floor elevations, and resolves
/// deterministic 3D kit placements for edge-wall maps, 2D auto-tiled glyph
/// layers, and per-cell overrides. Plain C# with no Engine dependency.
/// </summary>
public sealed class AreaMeshKit
{
    public const string EdgePlacementShared = "shared";
    public const string EdgePlacementPerCell = "per_cell";

    public static readonly string[] EdgePlacementModes = [EdgePlacementShared, EdgePlacementPerCell];
    public static readonly string[] AutoTileModes = ["4bit_rotated", "4bit"];
    public static readonly string[] AlphaModes = ["opaque", "mask", "blend"];

    public static readonly string[] RoleNames =
    [
        "floor",
        "ceiling",
        "wall",
        "door",
        "arch",
        "secret",
        "post",
        "inner_corner",
        "outer_corner",
        "pit",
    ];

    public string KitId { get; }
    public string KitModule { get; }
    public float CellSize { get; }
    public float EyeHeight { get; }
    public float EyeHeightInCells => EyeHeight / CellSize;
    public string EdgePlacement { get; }
    public int Width { get; }
    public int Height { get; }
    public string? DefaultMaterial { get; }
    public IReadOnlyDictionary<string, MeshKitMaterial> Materials { get; }
    public IReadOnlyDictionary<string, MeshKitPiece> Pieces { get; }
    public bool HasPieceLights { get; }
    public IReadOnlyDictionary<string, string> Roles { get; }
    public IReadOnlyList<string[]> Layers { get; }

    private readonly IReadOnlyDictionary<char, TileRule> _tiles;
    private readonly Dictionary<(int X, int Y), CellOverride> _cellOverrides;
    private readonly float[,] _elevations;

    private AreaMeshKit(
        string kitId,
        string kitModule,
        float cellSize,
        float eyeHeight,
        string edgePlacement,
        int width,
        int height,
        string? defaultMaterial,
        Dictionary<string, MeshKitMaterial> materials,
        Dictionary<string, MeshKitPiece> pieces,
        Dictionary<string, string> roles,
        List<string[]> layers,
        Dictionary<char, TileRule> tiles,
        Dictionary<(int X, int Y), CellOverride> cellOverrides,
        float[,] elevations)
    {
        KitId = kitId;
        KitModule = kitModule;
        CellSize = cellSize;
        EyeHeight = eyeHeight;
        EdgePlacement = edgePlacement;
        Width = width;
        Height = height;
        DefaultMaterial = defaultMaterial;
        Materials = materials;
        Pieces = pieces;
        HasPieceLights = pieces.Values.Any(p => p.AttachedLights.Count > 0);
        Roles = roles;
        Layers = layers;
        _tiles = tiles;
        _cellOverrides = cellOverrides;
        _elevations = elevations;
    }

    /// <summary>Floor elevation at cell-space point (<paramref name="x"/>, <paramref name="y"/>), in cells.</summary>
    public double GroundAt(double x, double y)
    {
        if (Width <= 0 || Height <= 0)
        {
            return 0;
        }

        int cx = Math.Clamp((int)Math.Floor(x), 0, Width - 1);
        int cy = Math.Clamp((int)Math.Floor(y), 0, Height - 1);
        return _elevations[cx, cy];
    }

    /// <summary>Floor elevation at cell (<paramref name="x"/>, <paramref name="y"/>), in cells.</summary>
    public float ElevationAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
        {
            return 0f;
        }

        return _elevations[x, y];
    }

    /// <summary>Reads an area's <c>mesh_kit</c> block against its resolved <paramref name="kit"/> definition.</summary>
    public static AreaMeshKit Read(Definition area, Definition kit, int mapWidth, int mapHeight)
    {
        JsonElement kitJson = kit.Json;
        JsonElement areaKit = area.Json.GetProperty("mesh_kit");

        float kitCellSize = Float(kitJson, "cell_size", 1f);
        float cellSize = Float(areaKit, "cell_size", kitCellSize);
        float defaultEye = kitJson.TryGetProperty("eye_height", out JsonElement kitEye)
            ? kitEye.GetSingle()
            : cellSize * 0.5f;
        float eyeHeight = Float(areaKit, "eye_height", defaultEye);

        string kitEdgePlacement = Text(kitJson, "edge_placement") ?? EdgePlacementShared;
        string edgePlacement = Text(areaKit, "edge_placement") ?? kitEdgePlacement;
        string? defaultMaterial = Text(kitJson, "default_material");

        Dictionary<string, MeshKitMaterial> materials = new(StringComparer.Ordinal);
        if (kitJson.TryGetProperty("materials", out JsonElement materialsJson))
        {
            foreach (JsonProperty entry in materialsJson.EnumerateObject())
            {
                JsonElement m = entry.Value;
                bool foliage = m.TryGetProperty("foliage_lighting", out JsonElement flEl) && flEl.GetBoolean();
                bool doubleSided = m.TryGetProperty("double_sided", out JsonElement dsEl) ? dsEl.GetBoolean() : foliage;
                float ambientLift = m.TryGetProperty("ambient_lift", out JsonElement alEl) ? Math.Clamp(alEl.GetSingle(), 0f, 1f) : (foliage ? 0.28f : 0f);
                (float grazingLo, float grazingHi, float grazingTexels) = MeshKitDomain.ReadGrazingDissolve(m, foliage);
                materials[entry.Name] = new MeshKitMaterial(
                    entry.Name,
                    Text(m, "texture"),
                    Text(m, "normal"),
                    Float(m, "normal_scale", 1f),
                    Text(m, "color") ?? "#ffffff",
                    Float(m, "roughness", 0.9f),
                    Float(m, "metalness", 0f),
                    Text(m, "glow") ?? "#000000",
                    Text(m, "alpha_mode") ?? "opaque",
                    Float(m, "alpha_cutoff", 0.5f),
                    doubleSided,
                    foliage,
                    ambientLift,
                    Math.Max(0f, Float(m, "wind_bend", 0f)),
                    Math.Max(0f, Float(m, "wind_flutter", 0f)),
                    grazingLo,
                    grazingHi,
                    grazingTexels);
            }
        }

        Dictionary<string, MeshKitPiece> pieces = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in kitJson.GetProperty("pieces").EnumerateObject())
        {
            JsonElement p = entry.Value;
            string meshPath = p.GetProperty("mesh").GetString()!;
            List<string> variants = [];
            if (p.TryGetProperty("variants", out JsonElement variantsJson))
            {
                foreach (JsonElement variant in variantsJson.EnumerateArray())
                {
                    variants.Add(variant.GetString()!);
                }
            }

            Vector3 offset = Vector3Of(p, "offset", Vector3.Zero);
            float yaw = Float(p, "yaw", 0f);
            Vector3 scale = ScaleOf(p, "scale");
            List<MeshKitPieceLight> pieceLights = [];
            string piecePath = $"$.pieces.{entry.Name}";
            if (p.TryGetProperty("light", out JsonElement singleLight))
            {
                pieceLights.Add(ReadPieceLight(singleLight, $"{piecePath}.light"));
            }

            if (p.TryGetProperty("lights", out JsonElement lightList))
            {
                int li = 0;
                foreach (JsonElement lightEl in lightList.EnumerateArray())
                {
                    pieceLights.Add(ReadPieceLight(lightEl, $"{piecePath}.lights[{li}]"));
                    li++;
                }
            }

            pieces[entry.Name] = new MeshKitPiece(
                entry.Name,
                meshPath,
                variants,
                Text(p, "material"),
                offset,
                yaw,
                scale,
                pieceLights);
        }

        Dictionary<string, string> roles = new(StringComparer.Ordinal);
        ReadRoles(kitJson, roles);
        ReadRoles(areaKit, roles);

        Dictionary<char, TileRule> tiles = [];
        if (kitJson.TryGetProperty("tiles", out JsonElement tilesJson))
        {
            foreach (JsonProperty entry in tilesJson.EnumerateObject())
            {
                if (entry.Name.Length == 1)
                {
                    tiles[entry.Name[0]] = ReadTileRule(entry.Value);
                }
            }
        }

        List<string[]> layers = [];
        int width = mapWidth;
        int height = mapHeight;
        if (areaKit.TryGetProperty("layers", out JsonElement layersJson))
        {
            foreach (JsonElement layerEl in layersJson.EnumerateArray())
            {
                string[] rows = layerEl.EnumerateArray().Select(row => row.GetString()!).ToArray();
                layers.Add(rows);
                if (width == 0 && rows.Length > 0)
                {
                    height = rows.Length;
                    width = rows[0].Length;
                }
            }
        }

        Dictionary<(int X, int Y), CellOverride> cellOverrides = [];
        if (areaKit.TryGetProperty("cells", out JsonElement cellsJson))
        {
            foreach (JsonElement cellEl in cellsJson.EnumerateArray())
            {
                JsonElement at = cellEl.GetProperty("at");
                int cx = at[0].GetInt32();
                int cy = at[1].GetInt32();
                cellOverrides[(cx, cy)] = new CellOverride(
                    Text(cellEl, "floor"),
                    Text(cellEl, "ceiling"),
                    Text(cellEl, "overlay"),
                    cellEl.TryGetProperty("yaw", out JsonElement yawEl) ? yawEl.GetSingle() : null,
                    cellEl.TryGetProperty("elevation", out JsonElement elevEl) ? elevEl.GetSingle() : null);
            }
        }

        float[,] elevations = new float[Math.Max(width, 0), Math.Max(height, 0)];
        for (int layerIndex = 0; layerIndex < layers.Count; layerIndex++)
        {
            string[] rows = layers[layerIndex];
            for (int y = 0; y < rows.Length && y < height; y++)
            {
                string row = rows[y];
                for (int x = 0; x < row.Length && x < width; x++)
                {
                    char glyph = row[x];
                    if (glyph != ' ' && tiles.TryGetValue(glyph, out TileRule? rule) && rule.Elevation is float elev)
                    {
                        elevations[x, y] = elev;
                    }
                }
            }
        }

        foreach (((int x, int y), CellOverride cell) in cellOverrides)
        {
            if (x >= 0 && y >= 0 && x < width && y < height && cell.Elevation is float elev)
            {
                elevations[x, y] = elev;
            }
        }

        return new AreaMeshKit(
            kit.QualifiedId,
            kit.Module,
            cellSize,
            eyeHeight,
            edgePlacement,
            width,
            height,
            defaultMaterial,
            materials,
            pieces,
            roles,
            layers,
            tiles,
            cellOverrides,
            elevations);
    }

    /// <summary>
    /// Transforms piece-attached lights on <paramref name="placements"/> from piece-local kit metres
    /// into world <see cref="AreaLight"/> entries using each placement's position, yaw and scale.
    /// </summary>
    public IReadOnlyList<AreaLight> PlanLights(
        IReadOnlyList<MeshKitPlacement> placements,
        Func<string, bool>? isWhenTrue = null)
    {
        if (!HasPieceLights || placements.Count == 0)
        {
            return [];
        }

        List<AreaLight> lights = [];
        foreach (MeshKitPlacement placement in placements)
        {
            if (!Pieces.TryGetValue(placement.PieceId, out MeshKitPiece? piece) || piece.AttachedLights.Count == 0)
            {
                continue;
            }

            for (int lIndex = 0; lIndex < piece.AttachedLights.Count; lIndex++)
            {
                MeshKitPieceLight light = piece.AttachedLights[lIndex];
                if (light.WhenPath is string whenPath && isWhenTrue is not null && !isWhenTrue(whenPath))
                {
                    continue;
                }

                Vector3 scaledOffset = new(
                    light.Offset.X * placement.Scale.X,
                    light.Offset.Y * placement.Scale.Y,
                    light.Offset.Z * placement.Scale.Z);
                Vector3 worldPos = placement.Position + RotateClockwiseY(scaledOffset, placement.YawDegrees);

                // Named by where its piece stands, so a door that opens elsewhere leaves it the light it was.
                string id = string.Create(
                    CultureInfo.InvariantCulture,
                    $"mesh_kit:{placement.PieceId}:{placement.Position.X:0.###},{placement.Position.Y:0.###},{placement.Position.Z:0.###}:{placement.YawDegrees:0.#}:{lIndex}");
                lights.Add(new AreaLight(id, worldPos, light.Color, light.Intensity, light.Range, light.Mode, light.Speed, light.MinIntensity)
                {
                    Beam = light.Beam,
                    Aim = light.Beam.Aim is SpatialVec3 aim
                        ? RotateClockwiseY(new Vector3((float)aim.X, (float)aim.Y, (float)aim.Z), placement.YawDegrees)
                        : -Vector3.UnitY,
                });
            }
        }

        return lights;
    }

    /// <summary>Convenience overload: plans placements and emits all transformed piece-attached lights.</summary>
    public IReadOnlyList<AreaLight> PlanLights(
        AreaMap? playerMap,
        AreaMap? authoredMap,
        bool sky,
        IReadOnlySet<(int X, int Y)>? pitCells,
        ulong seed,
        Func<string, bool>? isWhenTrue = null)
    {
        if (!HasPieceLights)
        {
            return [];
        }

        return PlanLights(Plan(playerMap, authoredMap, sky, pitCells, seed), isWhenTrue);
    }

    /// <summary>
    /// Computes every 3D kit piece placement for this area given its current
    /// player-visible map, authored map (so opened doors become arches), sky
    /// flag, active pits, and deterministic seed.
    /// </summary>
    public IReadOnlyList<MeshKitPlacement> Plan(
        AreaMap? playerMap,
        AreaMap? authoredMap,
        bool sky,
        IReadOnlySet<(int X, int Y)>? pitCells,
        ulong seed)
    {
        List<MeshKitPlacement> placements = [];
        float unitScale = 1f / CellSize;

        // 1. Edge-wall grid roles (when the area has a map).
        if (playerMap is not null)
        {
            AreaMap authored = authoredMap ?? playerMap;
            bool hasLayerBase = Layers.Count > 0;
            for (int y = 0; y < playerMap.Height; y++)
            {
                for (int x = 0; x < playerMap.Width; x++)
                {
                    float floorY = ElevationAt(x, y);
                    bool isPit = pitCells is not null && pitCells.Contains((x, y));
                    _cellOverrides.TryGetValue((x, y), out CellOverride? cellOverride);

                    // Floor: skipped when layers provide the floor unless overridden on the cell.
                    if (isPit)
                    {
                        if (Roles.TryGetValue("pit", out string? pitPiece))
                        {
                            AddPiece(placements, pitPiece, new Vector3(x + 0.5f, floorY, y + 0.5f), 0f, unitScale, seed, 1, x, y);
                        }
                    }
                    else if (cellOverride?.Floor is string floorOverride)
                    {
                        AddPiece(placements, floorOverride, new Vector3(x + 0.5f, floorY, y + 0.5f), cellOverride.Yaw ?? 0f, unitScale, seed, 1, x, y);
                    }
                    else if (!hasLayerBase && Roles.TryGetValue("floor", out string? floorPiece))
                    {
                        AddPiece(placements, floorPiece, new Vector3(x + 0.5f, floorY, y + 0.5f), 0f, unitScale, seed, 1, x, y);
                    }

                    // Ceiling: omitted under sky, skipped when layers already place ceilings unless overridden.
                    if (!sky)
                    {
                        if (cellOverride?.Ceiling is string ceilOverride)
                        {
                            AddPiece(placements, ceilOverride, new Vector3(x + 0.5f, floorY, y + 0.5f), 0f, unitScale, seed, 2, x, y);
                        }
                        else if (!hasLayerBase && Roles.TryGetValue("ceiling", out string? ceilPiece))
                        {
                            AddPiece(placements, ceilPiece, new Vector3(x + 0.5f, floorY, y + 0.5f), 0f, unitScale, seed, 2, x, y);
                        }
                    }

                    // Cell overlay override.
                    if (cellOverride?.Overlay is string overlayOverride)
                    {
                        AddPiece(placements, overlayOverride, new Vector3(x + 0.5f, floorY, y + 0.5f), cellOverride.Yaw ?? 0f, unitScale, seed, 3, x, y);
                    }

                    // Cardinal edges.
                    PlaceEdge(placements, playerMap, authored, x, y, Facing.North, floorY, unitScale, seed);
                    PlaceEdge(placements, playerMap, authored, x, y, Facing.East, floorY, unitScale, seed);
                    PlaceEdge(placements, playerMap, authored, x, y, Facing.South, floorY, unitScale, seed);
                    PlaceEdge(placements, playerMap, authored, x, y, Facing.West, floorY, unitScale, seed);

                    // Optional inner and outer corner pieces.
                    PlaceCorners(placements, playerMap, x, y, floorY, unitScale, seed);
                }
            }

            // Optional grid-vertex posts where any edge meets a corner.
            if (Roles.TryGetValue("post", out string? postPiece))
            {
                for (int vy = 0; vy <= playerMap.Height; vy++)
                {
                    for (int vx = 0; vx <= playerMap.Width; vx++)
                    {
                        if (HasEdgeAtVertex(playerMap, authored, vx, vy))
                        {
                            float postY = VertexFloor(vx, vy);
                            AddPiece(placements, postPiece, new Vector3(vx, postY, vy), 0f, unitScale, seed, 9, vx, vy);
                        }
                    }
                }
            }
        }

        // 2. 2D character-grid layers (prefab tilemap).
        for (int layerIndex = 0; layerIndex < Layers.Count; layerIndex++)
        {
            string[] rows = Layers[layerIndex];
            for (int y = 0; y < rows.Length; y++)
            {
                string row = rows[y];
                for (int x = 0; x < row.Length; x++)
                {
                    char glyph = row[x];
                    if (glyph == ' ' || !_tiles.TryGetValue(glyph, out TileRule? rule))
                    {
                        continue;
                    }

                    bool isPit = pitCells is not null && pitCells.Contains((x, y));
                    float floorY = ElevationAt(x, y);
                    _cellOverrides.TryGetValue((x, y), out CellOverride? cellOverride);
                    Vector3 center = new(x + 0.5f, floorY, y + 0.5f);

                    if (layerIndex == 0 && isPit)
                    {
                        if (playerMap is null && Roles.TryGetValue("pit", out string? pitPiece))
                        {
                            AddPiece(placements, pitPiece, center, 0f, unitScale, seed, 10 + layerIndex, x, y);
                        }

                        continue;
                    }

                    if (layerIndex == 0 && cellOverride?.Floor is not null && playerMap is not null)
                    {
                        // Cell override already placed the base floor above.
                    }
                    else if (rule.AutoTile is AutoTileRule autoTile)
                    {
                        (string? pieceId, float yaw) = ResolveAutoTile(rows, x, y, glyph, autoTile);
                        if (pieceId is not null)
                        {
                            AddPiece(placements, pieceId, center, yaw, unitScale, seed, 20 + layerIndex, x, y);
                        }
                    }
                    else if (PickTilePiece(rule, seed, layerIndex, x, y) is string pieceId)
                    {
                        float yaw = rule.RandomYaw
                            ? (Hash(seed, 30 + layerIndex, x, y) % 4) * 90f
                            : rule.Yaw;
                        AddPiece(placements, pieceId, center, yaw, unitScale, seed, 20 + layerIndex, x, y);
                    }

                    if (rule.Overlay is string tileOverlay)
                    {
                        AddPiece(placements, tileOverlay, center, rule.Yaw, unitScale, seed, 40 + layerIndex, x, y);
                    }

                    if (!sky && rule.Ceiling is string tileCeiling && (playerMap is null || cellOverride?.Ceiling is null))
                    {
                        AddPiece(placements, tileCeiling, center, 0f, unitScale, seed, 50 + layerIndex, x, y);
                    }

                    if (playerMap is null && layerIndex == 0 && cellOverride is not null)
                    {
                        if (cellOverride.Floor is string overrideFloor)
                        {
                            AddPiece(placements, overrideFloor, center, cellOverride.Yaw ?? 0f, unitScale, seed, 60, x, y);
                        }

                        if (!sky && cellOverride.Ceiling is string overrideCeil)
                        {
                            AddPiece(placements, overrideCeil, center, 0f, unitScale, seed, 61, x, y);
                        }

                        if (cellOverride.Overlay is string overrideOverlay)
                        {
                            AddPiece(placements, overrideOverlay, center, cellOverride.Yaw ?? 0f, unitScale, seed, 62, x, y);
                        }
                    }
                }
            }
        }

        return placements;
    }

    private void PlaceEdge(
        List<MeshKitPlacement> placements,
        AreaMap playerMap,
        AreaMap authored,
        int x,
        int y,
        Facing facing,
        float floorY,
        float unitScale,
        ulong seed)
    {
        Edge rawPlayer = playerMap.EdgeOf(x, y, facing);
        Edge rawAuthored = authored.EdgeOf(x, y, facing);
        Edge effective = AreaMap.EffectiveEdge(rawPlayer, facing);
        Edge authoredEffective = AreaMap.EffectiveEdge(rawAuthored, facing);

        string? role = EdgeRole(effective, authoredEffective);
        if (role is null)
        {
            return;
        }

        // In shared mode, place each interior edge once (from its north or west owner) unless
        // the two sides have different effective appearances (one-way edges).
        bool shared = EdgePlacement == EdgePlacementShared;
        if (shared && !IsOneWay(rawPlayer) && !IsOneWay(rawAuthored))
        {
            if (facing == Facing.South && y + 1 < playerMap.Height)
            {
                return;
            }

            if (facing == Facing.East && x + 1 < playerMap.Width)
            {
                return;
            }
        }

        if (!ResolveRolePiece(role, out string? pieceId))
        {
            return;
        }

        (Vector3 pos, float yaw) = facing switch
        {
            Facing.North => (new Vector3(x + 0.5f, floorY, y), 0f),
            Facing.East => (new Vector3(x + 1f, floorY, y + 0.5f), 90f),
            Facing.South => (new Vector3(x + 0.5f, floorY, y + 1f), 180f),
            Facing.West => (new Vector3(x, floorY, y + 0.5f), 270f),
            _ => (new Vector3(x + 0.5f, floorY, y), 0f),
        };
        AddPiece(placements, pieceId!, pos, yaw, unitScale, seed, 100 + (int)facing, x, y);
    }

    private void PlaceCorners(
        List<MeshKitPlacement> placements,
        AreaMap playerMap,
        int x,
        int y,
        float floorY,
        float unitScale,
        ulong seed)
    {
        bool hasInner = Roles.TryGetValue("inner_corner", out string? innerPiece);
        bool hasOuter = Roles.TryGetValue("outer_corner", out string? outerPiece);
        if (!hasInner && !hasOuter)
        {
            return;
        }

        bool n = AreaMap.EffectiveEdge(playerMap.EdgeOf(x, y, Facing.North), Facing.North) != Edge.Open;
        bool e = AreaMap.EffectiveEdge(playerMap.EdgeOf(x, y, Facing.East), Facing.East) != Edge.Open;
        bool s = AreaMap.EffectiveEdge(playerMap.EdgeOf(x, y, Facing.South), Facing.South) != Edge.Open;
        bool w = AreaMap.EffectiveEdge(playerMap.EdgeOf(x, y, Facing.West), Facing.West) != Edge.Open;
        Vector3 center = new(x + 0.5f, floorY, y + 0.5f);

        if (hasInner)
        {
            if (n && e) AddPiece(placements, innerPiece!, center, 0f, unitScale, seed, 200, x, y);
            if (e && s) AddPiece(placements, innerPiece!, center, 90f, unitScale, seed, 201, x, y);
            if (s && w) AddPiece(placements, innerPiece!, center, 180f, unitScale, seed, 202, x, y);
            if (w && n) AddPiece(placements, innerPiece!, center, 270f, unitScale, seed, 203, x, y);
        }

        if (hasOuter)
        {
            if (!n && !w && HasEdgeAtVertex(playerMap, playerMap, x, y)) AddPiece(placements, outerPiece!, center, 0f, unitScale, seed, 210, x, y);
            if (!n && !e && HasEdgeAtVertex(playerMap, playerMap, x + 1, y)) AddPiece(placements, outerPiece!, center, 90f, unitScale, seed, 211, x, y);
            if (!s && !e && HasEdgeAtVertex(playerMap, playerMap, x + 1, y + 1)) AddPiece(placements, outerPiece!, center, 180f, unitScale, seed, 212, x, y);
            if (!s && !w && HasEdgeAtVertex(playerMap, playerMap, x, y + 1)) AddPiece(placements, outerPiece!, center, 270f, unitScale, seed, 213, x, y);
        }
    }

    private bool ResolveRolePiece(string role, out string? pieceId)
    {
        if (Roles.TryGetValue(role, out pieceId))
        {
            return true;
        }

        if (role == "secret" && Roles.TryGetValue("wall", out pieceId))
        {
            return true;
        }

        if (role == "door" && Roles.TryGetValue("wall", out pieceId))
        {
            return true;
        }

        pieceId = null;
        return false;
    }

    private static string? EdgeRole(Edge effective, Edge authoredEffective)
    {
        if (effective == Edge.Door)
        {
            return "door";
        }

        if (effective == Edge.Secret)
        {
            return "secret";
        }

        if (effective != Edge.Open)
        {
            return "wall";
        }

        if (authoredEffective == Edge.Door)
        {
            return "arch";
        }

        return null;
    }

    private static bool IsOneWay(Edge edge) =>
        edge is Edge.OneWayNorth or Edge.OneWaySouth or Edge.OneWayEast or Edge.OneWayWest;

    private static bool HasEdgeAtVertex(AreaMap playerMap, AreaMap authored, int vx, int vy)
    {
        bool ClosedOrArch(int cx, int cy, Facing facing)
        {
            if (cx < 0 || cy < 0 || cx >= playerMap.Width || cy >= playerMap.Height)
            {
                return false;
            }

            return playerMap.EdgeOf(cx, cy, facing) != Edge.Open || authored.EdgeOf(cx, cy, facing) == Edge.Door;
        }

        return ClosedOrArch(vx, vy, Facing.North)
            || ClosedOrArch(vx, vy, Facing.West)
            || ClosedOrArch(vx - 1, vy, Facing.North)
            || ClosedOrArch(vx - 1, vy, Facing.East)
            || ClosedOrArch(vx, vy - 1, Facing.South)
            || ClosedOrArch(vx, vy - 1, Facing.West)
            || ClosedOrArch(vx - 1, vy - 1, Facing.South)
            || ClosedOrArch(vx - 1, vy - 1, Facing.East);
    }

    private float VertexFloor(int vx, int vy)
    {
        int cx = Math.Clamp(vx < Width ? vx : vx - 1, 0, Math.Max(0, Width - 1));
        int cy = Math.Clamp(vy < Height ? vy : vy - 1, 0, Math.Max(0, Height - 1));
        return ElevationAt(cx, cy);
    }

    private void AddPiece(
        List<MeshKitPlacement> placements,
        string pieceId,
        Vector3 position,
        float yawDegrees,
        float unitScale,
        ulong seed,
        int salt,
        int x,
        int y)
    {
        if (!Pieces.TryGetValue(pieceId, out MeshKitPiece? piece))
        {
            return;
        }

        string meshPath = piece.MeshPath;
        if (piece.Variants.Count > 0)
        {
            int count = piece.Variants.Count + 1;
            int pick = (int)(Hash(seed, salt * 31 + pieceId.GetHashCode(StringComparison.Ordinal), x, y) % (ulong)count);
            if (pick > 0)
            {
                meshPath = piece.Variants[pick - 1];
            }
        }

        float totalYaw = NormalizeYaw(yawDegrees + piece.YawDegrees);
        Vector3 rotatedOffset = RotateClockwiseY(piece.Offset * unitScale, yawDegrees);
        placements.Add(new MeshKitPlacement(
            pieceId,
            meshPath,
            piece.Material,
            position + rotatedOffset,
            totalYaw,
            piece.Scale * unitScale));
    }

    private static (string? PieceId, float Yaw) ResolveAutoTile(string[] rows, int x, int y, char glyph, AutoTileRule rule)
    {
        int mask = 0;
        if (Connects(rows, x, y - 1, glyph, rule)) mask |= 1; // North
        if (Connects(rows, x + 1, y, glyph, rule)) mask |= 2; // East
        if (Connects(rows, x, y + 1, glyph, rule)) mask |= 4; // South
        if (Connects(rows, x - 1, y, glyph, rule)) mask |= 8; // West

        if (rule.Masks.TryGetValue(mask, out (string Piece, float Yaw) explicitMask))
        {
            return explicitMask;
        }

        if (rule.Mode == "4bit")
        {
            return (null, 0f);
        }

        // Canonical 4bit_rotated mapping: 6 shapes rotated clockwise around +Y.
        return mask switch
        {
            0 => (rule.Isolated, 0f),
            1 => (rule.End, 0f),
            2 => (rule.End, 90f),
            4 => (rule.End, 180f),
            8 => (rule.End, 270f),
            5 => (rule.Straight, 0f),
            10 => (rule.Straight, 90f),
            3 => (rule.Corner, 0f),
            6 => (rule.Corner, 90f),
            12 => (rule.Corner, 180f),
            9 => (rule.Corner, 270f),
            7 => (rule.Tee, 0f),
            14 => (rule.Tee, 90f),
            13 => (rule.Tee, 180f),
            11 => (rule.Tee, 270f),
            15 => (rule.Cross, 0f),
            _ => (rule.Isolated, 0f),
        };
    }

    private static bool Connects(string[] rows, int x, int y, char glyph, AutoTileRule rule)
    {
        if (y < 0 || y >= rows.Length || x < 0 || x >= rows[y].Length)
        {
            return rule.OutOfBoundsSame;
        }

        char other = rows[y][x];
        return other == glyph || rule.ConnectsTo.Contains(other);
    }

    private static string? PickTilePiece(TileRule rule, ulong seed, int layerIndex, int x, int y)
    {
        if (rule.Variants.Count > 0)
        {
            int pick = (int)(Hash(seed, 700 + layerIndex, x, y) % (ulong)rule.Variants.Count);
            return rule.Variants[pick];
        }

        return rule.Piece;
    }

    private static Vector3 RotateClockwiseY(Vector3 v, float degrees)
    {
        if (degrees == 0f)
        {
            return v;
        }

        float rad = -degrees * (MathF.PI / 180f);
        return Vector3.Transform(v, Matrix4x4.CreateRotationY(rad));
    }

    private static float NormalizeYaw(float degrees)
    {
        float m = degrees % 360f;
        return m < 0f ? m + 360f : m;
    }

    private static ulong Hash(ulong seed, int salt, int x, int y)
    {
        unchecked
        {
            ulong h = seed ^ ((ulong)(uint)salt * 0x9E3779B97F4A7C15UL);
            h ^= (ulong)(uint)x * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 30)) * 0x94D049BB133111EBUL;
            h ^= (ulong)(uint)y * 0xD6E8FEB86659FD93UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            return h ^ (h >> 31);
        }
    }

    private static MeshKitPieceLight ReadPieceLight(JsonElement light, string path)
    {
        Vector3 offset = Vector3Of(light, "offset", Vector3.Zero);
        string color = Text(light, "color") ?? "#ffbb77";
        float intensity = Float(light, "intensity", 1.5f);
        float range = Float(light, "range", 3.5f);
        string? whenPath = light.TryGetProperty("when", out _) ? $"{path}.when" : null;
        string mode = Text(light, "mode") ?? "steady";
        float speed = Float(light, "speed", 1.0f);
        float minIntensity = Float(light, "min_intensity", 0.35f);
        return new MeshKitPieceLight(offset, color, intensity, range, whenPath, mode, speed, minIntensity, LightBeam.Read(light));
    }

    private static void ReadRoles(JsonElement parent, Dictionary<string, string> roles)
    {
        if (!parent.TryGetProperty("roles", out JsonElement rolesJson))
        {
            return;
        }

        foreach (JsonProperty entry in rolesJson.EnumerateObject())
        {
            roles[entry.Name] = entry.Value.GetString()!;
        }
    }

    private static TileRule ReadTileRule(JsonElement tile)
    {
        string? piece = Text(tile, "piece");
        List<string> variants = [];
        if (tile.TryGetProperty("variants", out JsonElement variantsJson))
        {
            foreach (JsonElement v in variantsJson.EnumerateArray())
            {
                variants.Add(v.GetString()!);
            }
        }

        AutoTileRule? autoTile = null;
        if (tile.TryGetProperty("autotile", out JsonElement at))
        {
            string mode = at.GetProperty("mode").GetString()!;
            HashSet<char> connectsTo = [];
            if (at.TryGetProperty("connects_to", out JsonElement ct))
            {
                foreach (JsonElement entry in ct.EnumerateArray())
                {
                    string s = entry.GetString()!;
                    if (s.Length == 1)
                    {
                        connectsTo.Add(s[0]);
                    }
                }
            }

            Dictionary<int, (string Piece, float Yaw)> masks = [];
            if (at.TryGetProperty("masks", out JsonElement masksJson))
            {
                foreach (JsonProperty entry in masksJson.EnumerateObject())
                {
                    if (int.TryParse(entry.Name, out int mask) && mask is >= 0 and <= 15)
                    {
                        if (entry.Value.ValueKind == JsonValueKind.String)
                        {
                            masks[mask] = (entry.Value.GetString()!, 0f);
                        }
                        else if (entry.Value.ValueKind == JsonValueKind.Object)
                        {
                            masks[mask] = (entry.Value.GetProperty("piece").GetString()!, Float(entry.Value, "yaw", 0f));
                        }
                    }
                }
            }

            bool oobSame = Text(at, "out_of_bounds") != "empty";
            autoTile = new AutoTileRule(
                mode,
                Text(at, "isolated"),
                Text(at, "end"),
                Text(at, "straight"),
                Text(at, "corner"),
                Text(at, "tee"),
                Text(at, "cross"),
                masks,
                connectsTo,
                oobSame);
        }

        return new TileRule(
            piece,
            variants,
            Text(tile, "ceiling"),
            Text(tile, "overlay"),
            Float(tile, "yaw", 0f),
            tile.TryGetProperty("random_yaw", out JsonElement ry) && ry.GetBoolean(),
            tile.TryGetProperty("elevation", out JsonElement elev) ? elev.GetSingle() : null,
            autoTile);
    }

    private static float Float(JsonElement parent, string field, float fallback) =>
        parent.TryGetProperty(field, out JsonElement value) ? value.GetSingle() : fallback;

    private static string? Text(JsonElement parent, string field) =>
        parent.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Vector3 Vector3Of(JsonElement parent, string field, Vector3 fallback)
    {
        if (!parent.TryGetProperty(field, out JsonElement v))
        {
            return fallback;
        }

        return new Vector3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle());
    }

    private static Vector3 ScaleOf(JsonElement parent, string field)
    {
        if (!parent.TryGetProperty(field, out JsonElement v))
        {
            return Vector3.One;
        }

        if (v.ValueKind == JsonValueKind.Number)
        {
            float s = v.GetSingle();
            return new Vector3(s, s, s);
        }

        return new Vector3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle());
    }

    private sealed record TileRule(
        string? Piece,
        IReadOnlyList<string> Variants,
        string? Ceiling,
        string? Overlay,
        float Yaw,
        bool RandomYaw,
        float? Elevation,
        AutoTileRule? AutoTile);

    private sealed record AutoTileRule(
        string Mode,
        string? Isolated,
        string? End,
        string? Straight,
        string? Corner,
        string? Tee,
        string? Cross,
        Dictionary<int, (string Piece, float Yaw)> Masks,
        HashSet<char> ConnectsTo,
        bool OutOfBoundsSame);

    private sealed record CellOverride(
        string? Floor,
        string? Ceiling,
        string? Overlay,
        float? Yaw,
        float? Elevation);
}
