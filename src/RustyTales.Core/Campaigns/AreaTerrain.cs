using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Campaigns;

/// <summary>One kind of ground a terrain is covered with: the surface it is drawn with, and the colour that marks it on the ground map.</summary>
/// <param name="Index">Its place in the terrain's grounds: its layer, and the ground class vegetation grows on.</param>
public sealed record TerrainGround(
    int Index,
    string Id,
    string Surface,
    byte Red,
    byte Green,
    byte Blue,
    string Projection = "planar",
    double TriplanarSharpness = 0.0,
    double BumpStrength = 1.0);

/// <summary>A copy of a vegetation layer placed by hand: a point in cells, turned <paramref name="Yaw"/> degrees clockwise from north.</summary>
public sealed record TerrainPlacement(double X, double Y, double Yaw, double Scale);

/// <summary>
/// One kind of thing that grows on a terrain: a picture standing upright,
/// <paramref name="Height"/> metres tall, scattered <paramref name="Density"/>
/// to the square metre over the grounds it names, and placed by hand where
/// <paramref name="Placed"/> says.
/// </summary>
public sealed record TerrainGrowth(
    int Index,
    string Id,
    string Path,
    double Height,
    double Density,
    ulong Grounds,
    double SlopeLimit,
    double ScaleMin,
    double ScaleMax,
    double Reach,
    string TintLow,
    string TintHigh,
    bool Shadows,
    IReadOnlyList<TerrainPlacement> Placed);

/// <summary>
/// An area's <c>terrain</c> block, read: a heightfield over the area's map,
/// the grounds covering it and what grows on them. The terrain renderer draws
/// it and the spatial world stands the party and figures on it; the map still
/// says where the party may go. Distances are metres, and a map cell spans
/// <see cref="CellSize"/> of them. Read on any thread: it never changes.
/// </summary>
public sealed class AreaTerrain
{
    private static readonly ConditionalWeakTable<RuleSet, ConcurrentDictionary<(Definition Area, int Width, int Height), AreaTerrain>> ReadCache = new();

    private readonly byte[]? _heightPixels;
    private readonly double _heightLow;
    private readonly double _heightSpan;
    private readonly PngRgba? _groundMap;
    private readonly Lock _groundLock = new();
    private byte[]? _grounds;
    private readonly PagedTerrainGrid<float>? _pagedHeights;
    private readonly PagedTerrainGrid<byte>? _pagedGrounds;

    private AreaTerrain(
        string surfaces,
        double cellSize,
        double eyeHeight,
        int width,
        int height,
        int samplesX,
        int samplesZ,
        byte[]? heightPixels,
        double heightLow,
        double heightSpan,
        PagedTerrainGrid<float>? pagedHeights,
        int groundsX,
        int groundsZ,
        PngRgba? groundMap,
        PagedTerrainGrid<byte>? pagedGrounds,
        double sharpness,
        bool bilinearGroundBlend,
        double triplanarSharpness,
        IReadOnlyList<TerrainGround> groundList,
        IReadOnlyList<TerrainGrowth> vegetation)
    {
        Surfaces = surfaces;
        CellSize = cellSize;
        EyeHeight = eyeHeight;
        Width = width;
        Height = height;
        SamplesX = samplesX;
        SamplesZ = samplesZ;
        _heightPixels = heightPixels;
        _heightLow = heightLow;
        _heightSpan = heightSpan;
        _pagedHeights = pagedHeights;
        GroundsX = groundsX;
        GroundsZ = groundsZ;
        _groundMap = groundMap;
        _pagedGrounds = pagedGrounds;
        Sharpness = sharpness;
        BilinearGroundBlend = bilinearGroundBlend;
        TriplanarSharpness = triplanarSharpness;
        Grounds = groundList;
        Vegetation = vegetation;
    }

    /// <summary>The surface set the grounds' surfaces come from.</summary>
    public string Surfaces { get; }

    /// <summary>Metres a map cell spans.</summary>
    public double CellSize { get; }

    /// <summary>The first-person eye above the ground, in metres.</summary>
    public double EyeHeight { get; }

    /// <summary>The size in cells the maps stretch over: the terrain's <c>size</c>, else its area's map.</summary>
    public int Width { get; }

    public int Height { get; }

    /// <summary>The height map's samples across and down: its first spans the map's west (north) edge and its last the east (south) edge.</summary>
    public int SamplesX { get; }

    public int SamplesZ { get; }

    /// <summary>Metres between height samples across, and down.</summary>
    public double SpacingX => Width * CellSize / Math.Max(1, SamplesX - 1);

    public double SpacingZ => Height * CellSize / Math.Max(1, SamplesZ - 1);

    public int GroundsX { get; }

    public int GroundsZ { get; }

    /// <summary>How sharply grounds meet: 1 blends them over a whole sample, higher narrows each edge.</summary>
    public double Sharpness { get; }

    /// <summary>When true (<c>terrain.blend: "bilinear"</c>), ground_map weights interpolate smoothly across the 4 nearest pixels instead of picking a single binary ground index.</summary>
    public bool BilinearGroundBlend { get; }

    /// <summary>Triplanar sharpness exponent (&gt;= 1 when enabled; 0 for planar UV mapping) applied across steep terrain slopes.</summary>
    public double TriplanarSharpness { get; }

    public IReadOnlyList<TerrainGround> Grounds { get; }

    public IReadOnlyList<TerrainGrowth> Vegetation { get; }

    /// <summary>The eye above the ground, in cells.</summary>
    public double EyeHeightInCells => EyeHeight / CellSize;

    /// <summary>Whether this terrain reads heights or ground classes from a paged tile grid.</summary>
    public bool IsPaged => _pagedHeights is not null || _pagedGrounds is not null;

    /// <summary>Number of height pages currently resident in the LRU cache (0 for single-image terrains).</summary>
    public int LoadedHeightPageCount => _pagedHeights?.LoadedPageCount ?? 0;

    /// <summary>Number of ground-map pages currently resident in the LRU cache (0 for single-image terrains).</summary>
    public int LoadedGroundPageCount => _pagedGrounds?.LoadedPageCount ?? 0;

    /// <summary>Total height pages decoded since this terrain opened (0 for single-image terrains).</summary>
    public int HeightPageLoads => _pagedHeights?.TotalLoads ?? 0;

    /// <summary>Total ground-map pages decoded since this terrain opened (0 for single-image terrains).</summary>
    public int GroundPageLoads => _pagedGrounds?.TotalLoads ?? 0;

    private bool HasGroundMap => (_groundMap is not null && GroundsX > 0 && GroundsZ > 0) || _pagedGrounds is not null;

    /// <summary>
    /// The ground's height in metres at (<paramref name="x"/>, <paramref name="z"/>)
    /// metres east and south of the map's north-west corner, between the
    /// samples around it. Beyond the map the edge samples carry on.
    /// </summary>
    public double HeightAt(double x, double z)
    {
        double fx = Math.Clamp(x / SpacingX, 0, SamplesX - 1);
        double fz = Math.Clamp(z / SpacingZ, 0, SamplesZ - 1);
        int x0 = Math.Min((int)fx, SamplesX - 1);
        int z0 = Math.Min((int)fz, SamplesZ - 1);
        int x1 = Math.Min(x0 + 1, SamplesX - 1);
        int z1 = Math.Min(z0 + 1, SamplesZ - 1);
        double u = fx - x0;
        double v = fz - z0;
        double north = Lerp(Sample(x0, z0), Sample(x1, z0), u);
        double south = Lerp(Sample(x0, z1), Sample(x1, z1), u);
        return Lerp(north, south, v);
    }

    /// <summary>The ground's height in cells under (<paramref name="x"/>, <paramref name="y"/>) in cells.</summary>
    public double GroundAt(double x, double y) => HeightAt(x * CellSize, y * CellSize) / CellSize;

    /// <summary>The ground (its index in <see cref="Grounds"/>) at (<paramref name="x"/>, <paramref name="z"/>) in metres: the nearest pixel of the ground map, or the first ground without one.</summary>
    public int GroundIndexAt(double x, double z)
    {
        if (!HasGroundMap)
        {
            return 0;
        }

        int gx = Math.Clamp((int)Math.Round(x / (Width * CellSize) * (GroundsX - 1)), 0, GroundsX - 1);
        int gz = Math.Clamp((int)Math.Round(z / (Height * CellSize) * (GroundsZ - 1)), 0, GroundsZ - 1);
        return SampleGround(gx, gz);
    }

    /// <summary>
    /// Samples blended ground layer weights at (<paramref name="x"/>, <paramref name="z"/>) in metres into
    /// <paramref name="weights"/> (capacity at least 4). Uses nearest pixel when <see cref="BilinearGroundBlend"/>
    /// is false, or bilinearly merges the 4 surrounding <c>ground_map</c> pixels (summing to 1.0) when true.
    /// </summary>
    public void SampleGroundWeights(double x, double z, Span<(int Index, float Weight)> weights, out int count)
    {
        if (!HasGroundMap)
        {
            weights[0] = (0, 1f);
            count = 1;
            return;
        }

        if (!BilinearGroundBlend || (GroundsX <= 1 && GroundsZ <= 1))
        {
            weights[0] = (GroundIndexAt(x, z), 1f);
            count = 1;
            return;
        }

        double fx = Math.Clamp(x / (Width * CellSize) * (GroundsX - 1), 0.0, GroundsX - 1);
        double fz = Math.Clamp(z / (Height * CellSize) * (GroundsZ - 1), 0.0, GroundsZ - 1);
        int x0 = Math.Min((int)fx, GroundsX - 1);
        int z0 = Math.Min((int)fz, GroundsZ - 1);
        int x1 = Math.Min(x0 + 1, GroundsX - 1);
        int z1 = Math.Min(z0 + 1, GroundsZ - 1);
        float u = (float)(fx - x0);
        float v = (float)(fz - z0);

        count = 0;
        AccumulateWeight(weights, ref count, SampleGround(x0, z0), (1f - u) * (1f - v));
        AccumulateWeight(weights, ref count, SampleGround(x1, z0), u * (1f - v));
        AccumulateWeight(weights, ref count, SampleGround(x0, z1), (1f - u) * v);
        AccumulateWeight(weights, ref count, SampleGround(x1, z1), u * v);
        if (count == 0)
        {
            weights[0] = (SampleGround(x0, z0), 1f);
            count = 1;
        }
    }

    private static void AccumulateWeight(Span<(int Index, float Weight)> weights, ref int count, int groundIndex, float weight)
    {
        if (weight <= 1e-5f)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (weights[i].Index == groundIndex)
            {
                weights[i] = (groundIndex, weights[i].Weight + weight);
                return;
            }
        }

        weights[count++] = (groundIndex, weight);
    }

    private double Sample(int x, int z) =>
        _pagedHeights is not null
            ? _pagedHeights.Sample(x, z)
            : (float)(_heightLow + (_heightSpan * Level(_heightPixels!, (z * SamplesX) + x)));

    private int SampleGround(int gx, int gz) =>
        _pagedGrounds is not null ? _pagedGrounds.Sample(gx, gz) : EnsureGrounds()[(gz * GroundsX) + gx];

    private byte[] EnsureGrounds()
    {
        byte[]? cached = Volatile.Read(ref _grounds);
        if (cached is not null)
        {
            return cached;
        }

        lock (_groundLock)
        {
            if (_grounds is not null)
            {
                return _grounds;
            }

            PngRgba groundMap = _groundMap!;
            int total = GroundsX * GroundsZ;
            byte[] indices = new byte[total];
            byte[] rgba = groundMap.Pixels;
            Dictionary<int, byte> rgbCache = new(Math.Max(16, Grounds.Count * 2));
            foreach (TerrainGround g in Grounds)
            {
                rgbCache.TryAdd((g.Red << 16) | (g.Green << 8) | g.Blue, (byte)g.Index);
            }

            for (int index = 0; index < total; index++)
            {
                int offset = index * 4;
                int rgb = (rgba[offset] << 16) | (rgba[offset + 1] << 8) | rgba[offset + 2];
                if (!rgbCache.TryGetValue(rgb, out byte groundIndex))
                {
                    groundIndex = (byte)Nearest(Grounds, rgba, index);
                    if (rgbCache.Count < 4096)
                    {
                        rgbCache[rgb] = groundIndex;
                    }
                }

                indices[index] = groundIndex;
            }

            Volatile.Write(ref _grounds, indices);
            return indices;
        }
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    /// <summary>
    /// Reads <paramref name="area"/>'s checked <c>terrain</c> block over its
    /// <c>size</c>, or else over its map as <paramref name="runner"/> holds it.
    /// </summary>
    public static AreaTerrain Of(RuleSet rules, CampaignRunner runner, Definition area, ModuleSource? source = null)
    {
        if (area.Json.GetProperty("terrain").TryGetProperty("size", out _))
        {
            return Read(rules, area, 0, 0, source);
        }

        AreaMap map = runner.Grid.PlayerMap(area);
        return Read(rules, area, map.Width, map.Height, source);
    }

    /// <summary>
    /// Reads <paramref name="area"/>'s checked <c>terrain</c> block over its
    /// <c>size</c>, or else a <paramref name="width"/> by <paramref name="height"/>
    /// map, with its height and ground maps as they were decoded when its
    /// module loaded (or paged on demand from <paramref name="source"/>).
    /// </summary>
    public static AreaTerrain Read(RuleSet rules, Definition area, int width, int height, ModuleSource? source = null)
    {
        JsonElement terrain = area.Json.GetProperty("terrain");
        if (terrain.TryGetProperty("size", out JsonElement size))
        {
            width = size[0].GetInt32();
            height = size[1].GetInt32();
        }

        ModuleSource? defaultSource = rules.ModuleRules.ModuleSources.GetValueOrDefault(area.Module);
        bool hasPages = (terrain.TryGetProperty("heights", out JsonElement hEl) && hEl.TryGetProperty("pages", out _))
            || terrain.TryGetProperty("ground_map_pages", out _);
        bool useCache = !hasPages || source is null || ReferenceEquals(source, defaultSource);
        source ??= defaultSource;

        if (useCache)
        {
            ConcurrentDictionary<(Definition Area, int Width, int Height), AreaTerrain> byRuleSet = ReadCache.GetOrCreateValue(rules);
            if (byRuleSet.TryGetValue((area, width, height), out AreaTerrain? cached))
            {
                return cached;
            }

            AreaTerrain built = Build(rules, area, terrain, width, height, source);
            return byRuleSet.GetOrAdd((area, width, height), built);
        }

        return Build(rules, area, terrain, width, height, source);
    }

    private static AreaTerrain Build(RuleSet rules, Definition area, JsonElement terrain, int width, int height, ModuleSource? source)
    {
        double cellSize = Number(terrain, "cell_size", 4);
        JsonElement heights = terrain.GetProperty("heights");
        double low = Number(heights, "low", 0);
        double high = Number(heights, "high", 0);
        int samplesX;
        int samplesZ;
        byte[]? heightPixels = null;
        PagedTerrainGrid<float>? pagedHeights = null;
        if (heights.TryGetProperty("pages", out JsonElement heightPages))
        {
            if (source is null)
            {
                throw new InvalidOperationException($"Paged terrain heights on '{area.QualifiedId}' require a ModuleSource for module '{area.Module}'.");
            }

            pagedHeights = CreatePagedGrid(heightPages, source, png =>
            {
                float[] data = new float[png.Width * png.Height];
                for (int index = 0; index < data.Length; index++)
                {
                    data[index] = (float)(low + ((high - low) * Level(png.Pixels, index)));
                }

                return data;
            });
            samplesX = pagedHeights.TotalWidth;
            samplesZ = pagedHeights.TotalHeight;
        }
        else
        {
            PngRgba heightMap = Image(rules, rules.Reference(area, "$.terrain.heights.image"));
            samplesX = heightMap.Width;
            samplesZ = heightMap.Height;
            heightPixels = heightMap.Pixels;
        }

        List<TerrainGround> grounds = [];
        int position = 0;
        double maxGroundTriplanar = 0.0;
        foreach (JsonElement ground in terrain.GetProperty("grounds").EnumerateArray())
        {
            string id = ground.GetProperty("id").GetString()!;
            TryParseColor(ground.TryGetProperty("key", out JsonElement key) ? key.GetString() : null, out byte r, out byte g, out byte b);
            string projection = ground.TryGetProperty("projection", out JsonElement projEl) && projEl.GetString() is string p
                ? p
                : "planar";
            double groundTriplanar = ground.TryGetProperty("triplanar_sharpness", out JsonElement tsEl)
                ? Math.Max(1.0, tsEl.GetDouble())
                : string.Equals(projection, "triplanar", StringComparison.OrdinalIgnoreCase)
                    ? 4.0
                    : 0.0;
            if (groundTriplanar > maxGroundTriplanar)
            {
                maxGroundTriplanar = groundTriplanar;
            }

            double bumpStrength = ground.TryGetProperty("bump_strength", out JsonElement bsEl)
                ? Math.Max(0.0, bsEl.GetDouble())
                : 1.0;
            grounds.Add(new TerrainGround(position, id, ground.GetProperty("surface").GetString()!, r, g, b, projection, groundTriplanar, bumpStrength));
            position++;
        }

        int groundsX = 0;
        int groundsZ = 0;
        PngRgba? groundMap = null;
        PagedTerrainGrid<byte>? pagedGrounds = null;
        if (terrain.TryGetProperty("ground_map_pages", out JsonElement groundPages))
        {
            if (source is null)
            {
                throw new InvalidOperationException($"Paged terrain ground_map_pages on '{area.QualifiedId}' require a ModuleSource for module '{area.Module}'.");
            }

            pagedGrounds = CreatePagedGrid(groundPages, source, png =>
            {
                byte[] data = new byte[png.Width * png.Height];
                for (int index = 0; index < data.Length; index++)
                {
                    data[index] = (byte)Nearest(grounds, png.Pixels, index);
                }

                return data;
            });
            groundsX = pagedGrounds.TotalWidth;
            groundsZ = pagedGrounds.TotalHeight;
        }
        else if (terrain.TryGetProperty("ground_map", out _))
        {
            groundMap = Image(rules, rules.Reference(area, "$.terrain.ground_map"));
            groundsX = groundMap.Width;
            groundsZ = groundMap.Height;
        }

        List<TerrainGrowth> vegetation = [];
        if (terrain.TryGetProperty("vegetation", out JsonElement growths))
        {
            int index = 0;
            foreach (JsonElement growth in growths.EnumerateArray())
            {
                vegetation.Add(Growth(growth, index, $"$.terrain.vegetation[{index}]", grounds));
                index++;
            }
        }

        bool bilinearBlend = terrain.TryGetProperty("blend", out JsonElement blendEl)
            && blendEl.ValueKind == JsonValueKind.String
            && string.Equals(blendEl.GetString(), "bilinear", StringComparison.OrdinalIgnoreCase);

        double triplanarSharpness = maxGroundTriplanar;
        if (terrain.TryGetProperty("triplanar_slope", out JsonElement slopeEl) && slopeEl.ValueKind == JsonValueKind.Number)
        {
            double slope = Math.Clamp(slopeEl.GetDouble(), 0.05, 0.99);
            // Higher normal.y threshold maps to a crisper box-projection sharpness exponent.
            double derived = Math.Clamp(2.0 + (slope * 4.0), 2.0, 8.0);
            triplanarSharpness = Math.Max(triplanarSharpness, derived);
        }

        return new AreaTerrain(
            rules.Reference(area, "$.terrain.surfaces").QualifiedId,
            cellSize,
            Number(terrain, "eye_height", 1.6),
            width,
            height,
            samplesX,
            samplesZ,
            heightPixels,
            low,
            high - low,
            pagedHeights,
            groundsX,
            groundsZ,
            groundMap,
            pagedGrounds,
            Number(terrain, "sharpness", 4),
            bilinearBlend,
            triplanarSharpness,
            grounds,
            vegetation);
    }

    private static PagedTerrainGrid<T> CreatePagedGrid<T>(JsonElement pages, ModuleSource source, Func<PngRgba, T[]> decode)
    {
        int tileSize = pages.GetProperty("tile_size").GetInt32();
        JsonElement grid = pages.GetProperty("grid");
        int gridX = grid[0].GetInt32();
        int gridY = grid[1].GetInt32();
        int apron = pages.TryGetProperty("apron", out JsonElement apronEl) ? apronEl.GetInt32() : 0;
        int cachePages = pages.TryGetProperty("cache_pages", out JsonElement cacheEl) ? cacheEl.GetInt32() : 64;
        string pattern = pages.GetProperty("pattern").GetString()!;
        return new PagedTerrainGrid<T>(source, pattern, tileSize, gridX, gridY, apron, cachePages, decode);
    }

    /// <summary>A height map pixel's level from 0 to 1: its red channel, with green as finer steps of 1/256; a grey pixel's level is its value / 255.</summary>
    public static double Level(byte[] rgba, int pixel) => ((rgba[pixel * 4] * 256) + rgba[(pixel * 4) + 1]) / 65535.0;

    /// <summary>Parses #rgb or #rrggbb.</summary>
    public static bool TryParseColor(string? text, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (text is null || text.Length is not (4 or 7) || text[0] != '#')
        {
            return false;
        }

        string hex = text.Length == 4 ? $"{text[1]}{text[1]}{text[2]}{text[2]}{text[3]}{text[3]}" : text[1..];
        if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int value))
        {
            return false;
        }

        r = (byte)(value >> 16);
        g = (byte)(value >> 8);
        b = (byte)value;
        return true;
    }

    /// <summary>Whether the reference at <paramref name="path"/> in an area names an image its terrain reads as data.</summary>
    public static bool ReadsMap(string path) =>
        path.EndsWith(".terrain.heights.image", StringComparison.Ordinal) || path.EndsWith(".terrain.ground_map", StringComparison.Ordinal);

    /// <summary>A map image's pixels, decoded when its module loaded.</summary>
    private static PngRgba Image(RuleSet rules, Definition asset) => rules.ModuleRules.MapImages[asset];

    private static TerrainGrowth Growth(JsonElement json, int index, string path, List<TerrainGround> grounds)
    {
        ulong mask = 0;
        if (json.TryGetProperty("grounds", out JsonElement on))
        {
            foreach (JsonElement ground in on.EnumerateArray())
            {
                int found = grounds.FindIndex(candidate => candidate.Id == ground.GetString());
                if (found >= 0)
                {
                    mask |= 1UL << found;
                }
            }
        }
        else
        {
            mask = grounds.Count >= 64 ? ulong.MaxValue : (1UL << grounds.Count) - 1;
        }

        if (json.TryGetProperty("exclude_grounds", out JsonElement excluded))
        {
            foreach (JsonElement ground in excluded.EnumerateArray())
            {
                int found = grounds.FindIndex(candidate => candidate.Id == ground.GetString());
                if (found >= 0)
                {
                    mask &= ~(1UL << found);
                }
            }
        }

        double scaleMin = 1;
        double scaleMax = 1;
        if (json.TryGetProperty("scale", out JsonElement scale))
        {
            scaleMin = scale[0].GetDouble();
            scaleMax = scale[1].GetDouble();
        }

        string tintLow = "#ffffff";
        string tintHigh = "#ffffff";
        if (json.TryGetProperty("tint", out JsonElement tint))
        {
            tintLow = tint[0].GetString()!;
            tintHigh = tint[1].GetString()!;
        }

        List<TerrainPlacement> placed = [];
        if (json.TryGetProperty("placed", out JsonElement copies))
        {
            foreach (JsonElement copy in copies.EnumerateArray())
            {
                JsonElement at = copy.GetProperty("at");
                placed.Add(new TerrainPlacement(at[0].GetDouble(), at[1].GetDouble(), Number(copy, "yaw", 0), Number(copy, "scale", 1)));
            }
        }

        return new TerrainGrowth(
            index,
            json.GetProperty("id").GetString()!,
            path,
            json.GetProperty("height").GetDouble(),
            Number(json, "density", 0),
            mask,
            Number(json, "slope_limit", 35),
            scaleMin,
            scaleMax,
            Number(json, "reach", 120),
            tintLow,
            tintHigh,
            json.TryGetProperty("shadows", out JsonElement shadows) && shadows.GetBoolean(),
            placed);
    }

    private static int Nearest(IReadOnlyList<TerrainGround> grounds, byte[] rgba, int pixel)
    {
        int best = 0;
        int bestDistance = int.MaxValue;
        foreach (TerrainGround ground in grounds)
        {
            int dr = rgba[pixel * 4] - ground.Red;
            int dg = rgba[(pixel * 4) + 1] - ground.Green;
            int db = rgba[(pixel * 4) + 2] - ground.Blue;
            int distance = (dr * dr) + (dg * dg) + (db * db);
            if (distance < bestDistance)
            {
                best = ground.Index;
                bestDistance = distance;
            }
        }

        return best;
    }

    private static double Number(JsonElement json, string field, double fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetDouble() : fallback;

    /// <summary>
    /// Thread-safe LRU cache over a 2D grid of PNG terrain pages (<c>heights.pages</c> or <c>ground_map_pages</c>).
    /// Worker threads sample concurrently via lock-free dictionary lookups; only page misses take the load lock.
    /// </summary>
    private sealed class PagedTerrainGrid<T>
    {
        private readonly ModuleSource _source;
        private readonly string _pattern;
        private readonly int _tileSize;
        private readonly int _gridX;
        private readonly int _gridY;
        private readonly int _apron;
        private readonly int _maxPages;
        private readonly Func<PngRgba, T[]> _decode;
        private readonly ConcurrentDictionary<(int Px, int Py), PageEntry> _pages = new();
        private readonly Lock _loadLock = new();
        private long _clock;
        private int _totalLoads;

        public PagedTerrainGrid(
            ModuleSource source,
            string pattern,
            int tileSize,
            int gridX,
            int gridY,
            int apron,
            int maxPages,
            Func<PngRgba, T[]> decode)
        {
            _source = source;
            _pattern = pattern;
            _tileSize = tileSize;
            _gridX = gridX;
            _gridY = gridY;
            _apron = apron;
            _maxPages = Math.Max(1, maxPages);
            _decode = decode;
        }

        public int TotalWidth => _gridX * _tileSize;

        public int TotalHeight => _gridY * _tileSize;

        public int LoadedPageCount => _pages.Count;

        public int TotalLoads => Volatile.Read(ref _totalLoads);

        public T Sample(int x, int z)
        {
            int px = Math.Clamp(x / _tileSize, 0, _gridX - 1);
            int py = Math.Clamp(z / _tileSize, 0, _gridY - 1);
            PageEntry page = GetPage(px, py);
            int lx = Math.Clamp((x - (px * _tileSize)) + page.OffsetX, 0, page.Width - 1);
            int lz = Math.Clamp((z - (py * _tileSize)) + page.OffsetY, 0, page.Height - 1);
            return page.Data[(lz * page.Width) + lx];
        }

        private PageEntry GetPage(int px, int py)
        {
            (int Px, int Py) key = (px, py);
            if (_pages.TryGetValue(key, out PageEntry? existing))
            {
                long tick = Volatile.Read(ref _clock);
                if (Volatile.Read(ref existing.LastUse) != tick)
                {
                    Volatile.Write(ref existing.LastUse, Interlocked.Increment(ref _clock));
                }

                return existing;
            }

            lock (_loadLock)
            {
                if (_pages.TryGetValue(key, out existing))
                {
                    Volatile.Write(ref existing.LastUse, Interlocked.Increment(ref _clock));
                    return existing;
                }

                string rel = _pattern
                    .Replace("{x}", px.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("{y}", py.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                byte[] bytes = _source.Read(rel);
                PngRgba png = PngRgba.Decode(bytes);
                T[] data = _decode(png);
                int offsetX = _apron > 0 && png.Width >= _tileSize + (2 * _apron) ? _apron : 0;
                int offsetY = _apron > 0 && png.Height >= _tileSize + (2 * _apron) ? _apron : 0;
                PageEntry created = new(data, png.Width, png.Height, offsetX, offsetY, Interlocked.Increment(ref _clock));
                _pages[key] = created;
                Interlocked.Increment(ref _totalLoads);

                while (_pages.Count > _maxPages)
                {
                    (int Px, int Py) oldestKey = default;
                    long oldestUse = long.MaxValue;
                    bool found = false;
                    foreach (KeyValuePair<(int Px, int Py), PageEntry> pair in _pages)
                    {
                        if (pair.Key == key)
                        {
                            continue;
                        }

                        long use = Volatile.Read(ref pair.Value.LastUse);
                        if (!found || use < oldestUse)
                        {
                            oldestKey = pair.Key;
                            oldestUse = use;
                            found = true;
                        }
                    }

                    if (!found)
                    {
                        break;
                    }

                    _pages.TryRemove(oldestKey, out _);
                }

                return created;
            }
        }

        private sealed class PageEntry(T[] data, int width, int height, int offsetX, int offsetY, long lastUse)
        {
            public T[] Data { get; } = data;

            public int Width { get; } = width;

            public int Height { get; } = height;

            public int OffsetX { get; } = offsetX;

            public int OffsetY { get; } = offsetY;

            public long LastUse = lastUse;
        }
    }
}
