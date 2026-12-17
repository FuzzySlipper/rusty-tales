using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Domains;

/// <summary>
/// Terrain areas: the <c>terrain</c> area renderer kind and the checks that
/// an area's <c>terrain</c> block fits its map and its surface set. The
/// terrain is the ground the area is drawn on and stood on; its map still
/// says where the party may go.
/// </summary>
public sealed class TerrainDomain : ITalesDomain
{
    /// <summary>The area renderer kind.</summary>
    public const string Kind = "terrain";

    /// <summary>How many grounds a terrain blends at most: the Engine's terrain layer material holds a base and 31 more.</summary>
    public const int MaxGrounds = 32;

    public string Id => "terrain";

    public string Description => "Terrain areas: the terrain area renderer kind, a heightfield ground with blended grounds and vegetation.";

    public void Register(DomainRegistration domain)
    {
        domain.SetCheck("area.terrain", CheckAreas);
        domain.RendererKind(new RendererKind(
            Kind,
            RendererSubject.Area,
            "The area as open country from its \"terrain\" block: a heightfield ground from a height map, its grounds blended from a ground map "
            + "with the surfaces of a \"surface_set\", and vegetation (trees, bushes, grass) scattered over the grounds it grows on and placed by hand, "
            + "lit and shadowed by the area's lights under its sky and fog. The map's walls are not drawn; it still says where the party may go. "
            + "The camera and figures stand on the ground."));
    }

    private static void CheckAreas(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition area in definitions.OfType("area").Cast<Definition>())
        {
            string? rendererName = area.Json.TryGetProperty("renderer", out JsonElement renderer) ? renderer.GetString() : null;
            bool terrainArea = rendererName == Kind;
            bool placeMeshWithTerrain = rendererName == PlaceMeshDomain.Kind;
            bool hasTerrain = area.Json.TryGetProperty("terrain", out JsonElement terrain);
            if (!terrainArea && !hasTerrain)
            {
                continue;
            }

            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
                report(new ModuleDiagnostic("area.terrain", message, module, file, jsonPath));
            }

            if (!hasTerrain)
            {
                Problem("$.renderer", "The terrain renderer draws the area from its \"terrain\" block, and this area has none. Add one (`tales schema area` shows it), or use \"edge_walls\".");
                continue;
            }

            if (!terrainArea && !placeMeshWithTerrain)
            {
                Problem("$.terrain", "Only the terrain or place_mesh renderer reads \"terrain\". Add \"renderer\": \"terrain\", or remove the block.");
                continue;
            }

            if (area.Json.TryGetProperty("generate", out _))
            {
                continue;
            }

            (int Width, int Height) extent;
            if (terrain.TryGetProperty("size", out JsonElement size))
            {
                extent = (size[0].GetInt32(), size[1].GetInt32());
                if (extent.Width <= 0 || extent.Height <= 0)
                {
                    Problem("$.terrain.size", "size is [width, depth] in cells, both above 0.");
                    continue;
                }
            }
            else if (!area.Json.TryGetProperty("map", out JsonElement mapJson))
            {
                Problem("$.terrain", "The terrain lies over the area's \"map\", and this area has none; give the terrain a \"size\".");
                continue;
            }
            else if (AreaMap.Parse(mapJson.EnumerateArray().Select(row => row.GetString()!).ToList(), []) is AreaMap map)
            {
                extent = (map.Width, map.Height);
            }
            else
            {
                continue;
            }

            Definition surfaceSet = (Definition)definitions.Reference(area, "$.terrain.surfaces");
            CheckTerrain(terrain, extent, surfaceSet, Problem);
        }
    }

    private static void CheckTerrain(JsonElement terrain, (int Width, int Height) extent, Definition surfaceSet, Action<string, string> problem)
    {
        foreach (string field in new[] { "cell_size", "eye_height" })
        {
            if (terrain.TryGetProperty(field, out JsonElement value) && value.GetDouble() <= 0)
            {
                problem($"$.terrain.{field}", $"{field} is in metres, above 0.");
            }
        }

        if (terrain.TryGetProperty("sharpness", out JsonElement sharpness) && sharpness.GetDouble() < 1)
        {
            problem("$.terrain.sharpness", "sharpness is 1 (grounds blend across a whole sample) or more (narrower edges).");
        }

        if (terrain.TryGetProperty("triplanar_slope", out JsonElement slope) && slope.GetDouble() is <= 0 or >= 1)
        {
            problem("$.terrain.triplanar_slope", "triplanar_slope must be between 0 and 1 (exclusive), for example 0.75.");
        }

        JsonElement heights = terrain.GetProperty("heights");
        bool hasHeightImage = heights.TryGetProperty("image", out _);
        bool hasHeightPages = heights.TryGetProperty("pages", out JsonElement heightPages);
        if (!hasHeightImage && !hasHeightPages)
        {
            problem("$.terrain.heights", "terrain.heights needs either \"image\" (single height map asset) or \"pages\" (paged tile grid).");
        }
        else if (hasHeightImage && hasHeightPages)
        {
            problem("$.terrain.heights.pages", "Give either terrain.heights.image or terrain.heights.pages, not both.");
        }
        else if (hasHeightPages)
        {
            CheckPageGrid(heightPages, "$.terrain.heights.pages", problem);
        }

        if (Number(heights, "low", 0) > heights.GetProperty("high").GetDouble())
        {
            problem("$.terrain.heights.high", "high is the height of a white pixel, and low a black one's; high can't be below low.");
        }

        HashSet<string> surfaces = surfaceSet.Json.GetProperty("surfaces").EnumerateObject().Select(surface => surface.Name).ToHashSet(StringComparer.Ordinal);
        bool hasGroundImage = terrain.TryGetProperty("ground_map", out _);
        bool hasGroundPages = terrain.TryGetProperty("ground_map_pages", out JsonElement groundPages);
        if (hasGroundImage && hasGroundPages)
        {
            problem("$.terrain.ground_map_pages", "Give either terrain.ground_map or terrain.ground_map_pages, not both.");
        }
        else if (hasGroundPages)
        {
            CheckPageGrid(groundPages, "$.terrain.ground_map_pages", problem);
        }

        bool groundMap = hasGroundImage || hasGroundPages;
        List<string> grounds = [];
        int index = 0;
        foreach (JsonElement ground in terrain.GetProperty("grounds").EnumerateArray())
        {
            string path = $"$.terrain.grounds[{index}]";
            string id = ground.GetProperty("id").GetString()!;
            if (grounds.Contains(id))
            {
                problem($"{path}.id", $"Another ground is already named '{id}'.");
            }

            grounds.Add(id);
            string surface = ground.GetProperty("surface").GetString()!;
            if (!surfaces.Contains(surface))
            {
                problem($"{path}.surface", $"'{surface}' is not a surface of {surfaceSet.QualifiedId}, which has {string.Join(", ", surfaces.Order(StringComparer.Ordinal))}.");
            }

            if (ground.TryGetProperty("triplanar_sharpness", out JsonElement gts) && gts.GetDouble() < 1)
            {
                problem($"{path}.triplanar_sharpness", "triplanar_sharpness must be 1 or more.");
            }

            if (ground.TryGetProperty("bump_strength", out JsonElement gbs) && gbs.GetDouble() < 0)
            {
                problem($"{path}.bump_strength", "bump_strength must be 0 or more.");
            }

            if (ground.TryGetProperty("key", out JsonElement key))
            {
                if (!AreaTerrain.TryParseColor(key.GetString(), out _, out _, out _))
                {
                    problem($"{path}.key", $"'{key.GetString()}' is not a colour; write #rgb or #rrggbb.");
                }
            }
            else if (groundMap)
            {
                problem(path, "With a ground_map or ground_map_pages, every ground needs the \"key\" colour that marks it there.");
            }

            index++;
        }

        if (grounds.Count is 0 or > MaxGrounds)
        {
            problem("$.terrain.grounds", $"A terrain has 1 to {MaxGrounds} grounds; this one has {grounds.Count}.");
        }

        if (!terrain.TryGetProperty("vegetation", out JsonElement vegetation))
        {
            return;
        }

        HashSet<string> layers = new(StringComparer.Ordinal);
        index = 0;
        foreach (JsonElement growth in vegetation.EnumerateArray())
        {
            CheckGrowth(growth, $"$.terrain.vegetation[{index}]", extent, grounds, layers, problem);
            index++;
        }
    }

    private static void CheckGrowth(JsonElement growth, string path, (int Width, int Height) extent, List<string> grounds, HashSet<string> layers, Action<string, string> problem)
    {
        string id = growth.GetProperty("id").GetString()!;
        if (!layers.Add(id))
        {
            problem($"{path}.id", $"Another vegetation layer is already named '{id}'.");
        }

        if (growth.GetProperty("height").GetDouble() <= 0)
        {
            problem($"{path}.height", "height is in metres, above 0.");
        }

        foreach (string field in new[] { "density", "reach" })
        {
            if (growth.TryGetProperty(field, out JsonElement value) && value.GetDouble() < 0)
            {
                problem($"{path}.{field}", $"{field} can't be below 0.");
            }
        }

        if (growth.TryGetProperty("slope_limit", out JsonElement slope) && slope.GetDouble() is < 0 or > 90)
        {
            problem($"{path}.slope_limit", "slope_limit is in degrees, from 0 (flat ground only) to 90.");
        }

        if (growth.TryGetProperty("grounds", out JsonElement on))
        {
            int position = 0;
            foreach (JsonElement ground in on.EnumerateArray())
            {
                if (!grounds.Contains(ground.GetString()!))
                {
                    problem($"{path}.grounds[{position}]", $"'{ground.GetString()}' is not one of the terrain's grounds ({string.Join(", ", grounds)}).");
                }

                position++;
            }
        }

        if (growth.TryGetProperty("exclude_grounds", out JsonElement excluded))
        {
            int position = 0;
            foreach (JsonElement ground in excluded.EnumerateArray())
            {
                if (!grounds.Contains(ground.GetString()!))
                {
                    problem($"{path}.exclude_grounds[{position}]", $"'{ground.GetString()}' is not one of the terrain's grounds ({string.Join(", ", grounds)}).");
                }

                position++;
            }
        }

        if (growth.TryGetProperty("scale", out JsonElement scale) && (scale[0].GetDouble() <= 0 || scale[1].GetDouble() < scale[0].GetDouble()))
        {
            problem($"{path}.scale", "scale is [smallest, largest], both above 0 and the smallest first.");
        }

        if (growth.TryGetProperty("tint", out JsonElement tint))
        {
            int position = 0;
            foreach (JsonElement color in tint.EnumerateArray())
            {
                if (!AreaTerrain.TryParseColor(color.GetString(), out _, out _, out _))
                {
                    problem($"{path}.tint[{position}]", $"'{color.GetString()}' is not a colour; write #rgb or #rrggbb.");
                }

                position++;
            }
        }

        if (!growth.TryGetProperty("placed", out JsonElement placed))
        {
            return;
        }

        int copy = 0;
        foreach (JsonElement at in placed.EnumerateArray().Select(entry => entry.GetProperty("at")))
        {
            double x = at[0].GetDouble();
            double y = at[1].GetDouble();
            if (x < 0 || y < 0 || x > extent.Width || y > extent.Height)
            {
                problem($"{path}.placed[{copy}].at", $"[{x}, {y}] is outside the terrain, which is {extent.Width} x {extent.Height} cells.");
            }

            copy++;
        }
    }

    private static void CheckPageGrid(JsonElement pages, string path, Action<string, string> problem)
    {
        if (pages.GetProperty("tile_size").GetInt32() <= 0)
        {
            problem($"{path}.tile_size", "tile_size must be a positive integer (for example 512).");
        }

        JsonElement grid = pages.GetProperty("grid");
        if (grid[0].GetInt32() <= 0 || grid[1].GetInt32() <= 0)
        {
            problem($"{path}.grid", "grid is [pages_x, pages_y], both above 0.");
        }

        if (pages.TryGetProperty("apron", out JsonElement apron) && apron.GetInt32() < 0)
        {
            problem($"{path}.apron", "apron must be 0 or more.");
        }

        if (pages.TryGetProperty("cache_pages", out JsonElement cache) && cache.GetInt32() <= 0)
        {
            problem($"{path}.cache_pages", "cache_pages must be above 0.");
        }

        string pattern = pages.GetProperty("pattern").GetString()!;
        if (!pattern.Contains("{x}", StringComparison.Ordinal) || !pattern.Contains("{y}", StringComparison.Ordinal))
        {
            problem($"{path}.pattern", $"'{pattern}' must contain both '{{x}}' and '{{y}}' placeholders.");
        }
    }

    private static double Number(JsonElement json, string field, double fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetDouble() : fallback;
}
