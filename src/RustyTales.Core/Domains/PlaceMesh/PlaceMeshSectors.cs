using System.Numerics;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Domains;

/// <summary>One compiled spatial sector entry inside <c>sectors/manifest.json</c>.</summary>
public sealed record SectorEntry(
    int Sx,
    int Sy,
    int MinX,
    int MinY,
    int MaxX,
    int MaxY,
    string? PrMesh,
    long PrMeshBytes,
    string? Cutaways,
    string? Cells,
    int Parts,
    int Props,
    int Roofs,
    int Actors);

/// <summary>One authored cell prefab placement stored in a sector's <c>s_&lt;sx&gt;_&lt;sy&gt;.cells.json</c>.</summary>
public sealed record SectorCellPrefab(
    int X,
    int Y,
    string PrefabId,
    string Facing,
    float Scale,
    float OffsetX,
    float OffsetY,
    float OffsetZ,
    string? StateId,
    string? Anchor);

/// <summary>
/// Parsed <c>sectors/manifest.json</c> describing spatial streaming sectors for an area's
/// <c>PlaceMeshOverlay</c>, <c>PrefabRenderer</c>, and proximity-ring GPU figure pooling.
/// </summary>
public sealed class SectorManifest
{
    private readonly Dictionary<(int Sx, int Sy), SectorEntry> _byCoord;

    public SectorManifest(
        string schema,
        string manifestPath,
        int sectorSize,
        int activeRadius,
        int hysteresisRadius,
        int worldWidth,
        int worldHeight,
        int gridX,
        int gridY,
        long totalPrMeshBytes,
        IReadOnlyList<SectorEntry> sectors)
    {
        Schema = schema;
        ManifestPath = manifestPath;
        SectorSize = Math.Max(1, sectorSize);
        ActiveRadius = Math.Max(0, activeRadius);
        HysteresisRadius = Math.Max(ActiveRadius + 1, hysteresisRadius);
        WorldWidth = Math.Max(0, worldWidth);
        WorldHeight = Math.Max(0, worldHeight);
        GridX = Math.Max(0, gridX);
        GridY = Math.Max(0, gridY);
        TotalPrMeshBytes = Math.Max(0, totalPrMeshBytes);
        Sectors = sectors;
        _byCoord = new Dictionary<(int Sx, int Sy), SectorEntry>(sectors.Count);
        foreach (SectorEntry entry in sectors)
        {
            _byCoord[(entry.Sx, entry.Sy)] = entry;
        }
    }

    public string Schema { get; }

    public string ManifestPath { get; }

    public int SectorSize { get; }

    public int ActiveRadius { get; }

    public int HysteresisRadius { get; }

    public int WorldWidth { get; }

    public int WorldHeight { get; }

    public int GridX { get; }

    public int GridY { get; }

    public long TotalPrMeshBytes { get; }

    public IReadOnlyList<SectorEntry> Sectors { get; }

    public SectorEntry? Find(int sx, int sy) => _byCoord.TryGetValue((sx, sy), out SectorEntry? entry) ? entry : null;

    /// <summary>Computes the sector coordinate containing world cell (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public (int Sx, int Sy) SectorOf(double x, double y) =>
        ((int)Math.Floor(x / SectorSize), (int)Math.Floor(y / SectorSize));

    /// <summary>Chebyshev ring distance between two sector coordinates.</summary>
    public static int RingDistance(int sx, int sy, int focusSx, int focusSy) =>
        Math.Max(Math.Abs(sx - focusSx), Math.Abs(sy - focusSy));

    /// <summary>Returns all manifest sectors within Chebyshev distance <see cref="ActiveRadius"/> of (<paramref name="focusSx"/>, <paramref name="focusSy"/>).</summary>
    public IEnumerable<SectorEntry> InActiveRing(int focusSx, int focusSy)
    {
        for (int dy = -ActiveRadius; dy <= ActiveRadius; dy++)
        {
            for (int dx = -ActiveRadius; dx <= ActiveRadius; dx++)
            {
                if (_byCoord.TryGetValue((focusSx + dx, focusSy + dy), out SectorEntry? entry))
                {
                    yield return entry;
                }
            }
        }
    }

    /// <summary>Returns a copy with optional area-level overrides applied.</summary>
    public SectorManifest WithOverrides(int? sectorSize, int? activeRadius, int? hysteresisRadius)
    {
        int ss = sectorSize is int s && s > 0 ? s : SectorSize;
        int ar = activeRadius is int a && a >= 0 ? a : ActiveRadius;
        int hr = hysteresisRadius is int h && h >= ar + 1 ? h : Math.Max(ar + 1, HysteresisRadius);
        if (ss == SectorSize && ar == ActiveRadius && hr == HysteresisRadius)
        {
            return this;
        }

        return new SectorManifest(Schema, ManifestPath, ss, ar, hr, WorldWidth, WorldHeight, GridX, GridY, TotalPrMeshBytes, Sectors);
    }
}

/// <summary>Reader and on-demand loader for spatial sector manifests, <c>PRMESH02</c> sector slices, cutaways, and prefab cells.</summary>
public static class PlaceMeshSectors
{
    public const string CurrentSchema = "britannia-sectors/1";

    /// <summary>Returns the sector manifest path declared on <paramref name="area"/> (<c>place_mesh.sectors_manifest</c> or <c>area.sectors</c>), or null.</summary>
    public static string? ManifestPathOf(Definition area, out string jsonPath)
    {
        if (area.Json.TryGetProperty("place_mesh", out JsonElement pm)
            && pm.ValueKind == JsonValueKind.Object
            && pm.TryGetProperty("sectors_manifest", out JsonElement pmPath)
            && pmPath.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(pmPath.GetString()))
        {
            jsonPath = "$.place_mesh.sectors_manifest";
            return pmPath.GetString()!;
        }

        if (area.Json.TryGetProperty("sectors", out JsonElement areaPath)
            && areaPath.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(areaPath.GetString()))
        {
            jsonPath = "$.sectors";
            return areaPath.GetString()!;
        }

        jsonPath = "";
        return null;
    }

    /// <summary>Looks up the parsed <see cref="SectorManifest"/> registered on <paramref name="rules"/> for <paramref name="area"/>.</summary>
    public static SectorManifest? ManifestOf(RuleSet rules, Definition area) =>
        rules.ModuleRules.SectorManifests.TryGetValue(area, out SectorManifest? manifest) ? manifest : null;

    /// <summary>Parses a <c>sectors/manifest.json</c> payload.</summary>
    public static SectorManifest? ReadManifest(ReadOnlySpan<byte> bytes, string manifestPath, out string? error)
    {
        error = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bytes.ToArray());
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"Sector manifest '{manifestPath}' must be a JSON object.";
                return null;
            }

            string schema = root.TryGetProperty("schema", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String
                ? scEl.GetString()!
                : CurrentSchema;
            int sectorSize = root.TryGetProperty("sector_size", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.Number
                ? ssEl.GetInt32()
                : 64;
            if (sectorSize <= 0)
            {
                error = $"Sector manifest '{manifestPath}' has invalid sector_size {sectorSize}; expected > 0.";
                return null;
            }

            int activeRadius = root.TryGetProperty("active_radius", out JsonElement arEl) && arEl.ValueKind == JsonValueKind.Number
                ? Math.Max(0, arEl.GetInt32())
                : 2;
            int hysteresisRadius = root.TryGetProperty("hysteresis_radius", out JsonElement hrEl) && hrEl.ValueKind == JsonValueKind.Number
                ? Math.Max(activeRadius + 1, hrEl.GetInt32())
                : activeRadius + 1;

            int worldW = 0, worldH = 0;
            if (root.TryGetProperty("world_size", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.Array && wsEl.GetArrayLength() >= 2)
            {
                worldW = wsEl[0].GetInt32();
                worldH = wsEl[1].GetInt32();
            }

            int gridX = 0, gridY = 0;
            if (root.TryGetProperty("grid", out JsonElement grEl) && grEl.ValueKind == JsonValueKind.Array && grEl.GetArrayLength() >= 2)
            {
                gridX = grEl[0].GetInt32();
                gridY = grEl[1].GetInt32();
            }

            long totalBytes = root.TryGetProperty("total_prmesh_bytes", out JsonElement tbEl) && tbEl.ValueKind == JsonValueKind.Number
                ? tbEl.GetInt64()
                : 0;

            List<SectorEntry> sectors = [];
            if (root.TryGetProperty("sectors", out JsonElement secArr) && secArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in secArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    int sx = item.GetProperty("sx").GetInt32();
                    int sy = item.GetProperty("sy").GetInt32();
                    int minX = sx * sectorSize, minY = sy * sectorSize, maxX = (sx + 1) * sectorSize, maxY = (sy + 1) * sectorSize;
                    if (item.TryGetProperty("bounds", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Array && bEl.GetArrayLength() >= 4)
                    {
                        minX = bEl[0].GetInt32();
                        minY = bEl[1].GetInt32();
                        maxX = bEl[2].GetInt32();
                        maxY = bEl[3].GetInt32();
                    }

                    string? prmesh = item.TryGetProperty("prmesh", out JsonElement pmEl) && pmEl.ValueKind == JsonValueKind.String ? pmEl.GetString() : null;
                    long prmeshBytes = item.TryGetProperty("prmesh_bytes", out JsonElement pmbEl) && pmbEl.ValueKind == JsonValueKind.Number ? pmbEl.GetInt64() : 0;
                    string? cutaways = item.TryGetProperty("cutaways", out JsonElement cutEl) && cutEl.ValueKind == JsonValueKind.String ? cutEl.GetString() : null;
                    string? cells = item.TryGetProperty("cells", out JsonElement celEl) && celEl.ValueKind == JsonValueKind.String ? celEl.GetString() : null;
                    int parts = item.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Number ? partsEl.GetInt32() : 0;
                    int props = item.TryGetProperty("props", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Number ? propsEl.GetInt32() : 0;
                    int roofs = item.TryGetProperty("roofs", out JsonElement roofsEl) && roofsEl.ValueKind == JsonValueKind.Number ? roofsEl.GetInt32() : 0;
                    int actors = item.TryGetProperty("actors", out JsonElement actorsEl) && actorsEl.ValueKind == JsonValueKind.Number ? actorsEl.GetInt32() : 0;

                    sectors.Add(new SectorEntry(sx, sy, minX, minY, maxX, maxY, prmesh, prmeshBytes, cutaways, cells, parts, props, roofs, actors));
                }
            }

            return new SectorManifest(schema, manifestPath, sectorSize, activeRadius, hysteresisRadius, worldW, worldH, gridX, gridY, totalBytes, sectors);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            error = $"Invalid sector manifest '{manifestPath}': {ex.Message}";
            return null;
        }
    }

    /// <summary>Reads a sector's optional <c>.cutaways.json</c> into a dictionary keyed by local <c>part_index</c>.</summary>
    public static Dictionary<int, PlaceBinaryCutawayDef> ReadSectorCutaways(ModuleSource source, string? cutawaysPath)
    {
        Dictionary<int, PlaceBinaryCutawayDef> result = [];
        if (string.IsNullOrWhiteSpace(cutawaysPath) || !source.Contains(cutawaysPath))
        {
            return result;
        }

        using JsonDocument doc = JsonDocument.Parse(source.Read(cutawaysPath));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("part_index", out JsonElement piEl)
                || piEl.ValueKind != JsonValueKind.Number
                || !item.TryGetProperty("roof", out JsonElement roofEl)
                || roofEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            int partIndex = piEl.GetInt32();
            string roofId = roofEl.GetString()!;
            string role = item.TryGetProperty("role", out JsonElement roleEl) && roleEl.ValueKind == JsonValueKind.String
                ? roleEl.GetString()!
                : "roof";
            int? story = item.TryGetProperty("story", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number ? stEl.GetInt32() : null;
            Facing? facing = item.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String && Facings.TryParse(fEl.GetString()!, out Facing parsedFacing)
                ? parsedFacing
                : null;
            bool? solid = item.TryGetProperty("solid", out JsonElement solEl) && solEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? solEl.GetBoolean()
                : null;
            result[partIndex] = new PlaceBinaryCutawayDef(partIndex, roofId, role, story, facing, solid);
        }

        return result;
    }

    /// <summary>Loads one sector's <c>PRMESH02</c> binary and cutaway bindings on demand into drawable/collidable <see cref="CompiledPlaceMeshPart"/>s.</summary>
    public static IReadOnlyList<CompiledPlaceMeshPart> LoadSectorParts(
        CompiledPlaceMesh baseMesh,
        ModuleSource source,
        Definition area,
        SectorEntry sector)
    {
        if (string.IsNullOrWhiteSpace(sector.PrMesh) || !source.Contains(sector.PrMesh))
        {
            return [];
        }

        byte[] bytes = source.Read(sector.PrMesh);
        PlaceMeshBinary bin = PlaceMeshBinary.Read(bytes, sector.PrMesh);
        Dictionary<int, PlaceBinaryCutawayDef> cutaways = ReadSectorCutaways(source, sector.Cutaways);

        bool talesAxes = area.Json.TryGetProperty("place_mesh", out JsonElement pm)
            && pm.TryGetProperty("axes", out JsonElement axesEl)
            && axesEl.ValueKind == JsonValueKind.String
            && string.Equals(axesEl.GetString(), "tales", StringComparison.OrdinalIgnoreCase);

        // Deterministic collision part ID band per sector so loaded/evicted sectors never collide.
        ulong nextPartId = CompiledPlaceMesh.FirstCollisionPartId + 1_000_000UL
            + ((ulong)(uint)sector.Sy * 4096UL + (ulong)(uint)sector.Sx) * 256UL;

        return baseMesh.BuildBinaryParts(bin, $"s_{sector.Sx}_{sector.Sy}", Matrix4x4.Identity, talesAxes, cutaways, ref nextPartId);
    }

    /// <summary>Reads one sector's <c>s_&lt;sx&gt;_&lt;sy&gt;.cells.json</c> prefab placements on demand.</summary>
    public static IReadOnlyList<SectorCellPrefab> ReadSectorCells(ModuleSource source, SectorEntry sector)
    {
        if (string.IsNullOrWhiteSpace(sector.Cells) || !source.Contains(sector.Cells))
        {
            return [];
        }

        using JsonDocument doc = JsonDocument.Parse(source.Read(sector.Cells));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<SectorCellPrefab> list = [];
        foreach (JsonElement cell in doc.RootElement.EnumerateArray())
        {
            if (cell.ValueKind != JsonValueKind.Object
                || !cell.TryGetProperty("at", out JsonElement atEl)
                || atEl.ValueKind != JsonValueKind.Array
                || atEl.GetArrayLength() < 2
                || !cell.TryGetProperty("prefab", out JsonElement prefabEl)
                || prefabEl.ValueKind != JsonValueKind.Object
                || !prefabEl.TryGetProperty("prefab", out JsonElement idEl)
                || idEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            int x = atEl[0].GetInt32();
            int y = atEl[1].GetInt32();
            string prefabId = idEl.GetString()!;
            string facing = prefabEl.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String
                ? fEl.GetString()!
                : "south";
            float scale = prefabEl.TryGetProperty("scale", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.Number
                ? (float)scEl.GetDouble()
                : 1f;
            float ox = 0f, oy = 0f, oz = 0f;
            if (prefabEl.TryGetProperty("offset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Array && offEl.GetArrayLength() >= 3)
            {
                ox = (float)offEl[0].GetDouble();
                oy = (float)offEl[1].GetDouble();
                oz = (float)offEl[2].GetDouble();
            }

            string? stateId = prefabEl.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
                ? stEl.GetString()
                : null;
            string? anchor = prefabEl.TryGetProperty("anchor", out JsonElement anEl) && anEl.ValueKind == JsonValueKind.String
                ? anEl.GetString()
                : null;

            list.Add(new SectorCellPrefab(x, y, prefabId, facing, scale, ox, oy, oz, stateId, anchor));
        }

        return list;
    }
}
