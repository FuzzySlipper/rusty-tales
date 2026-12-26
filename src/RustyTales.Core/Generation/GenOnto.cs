using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Generation;

namespace RustyTales.Core.Generation;

/// <summary>
/// Runs a generator onto hand-made content: reads an authored area into a
/// canvas with its hand-made cells locked, and writes the finished canvas back
/// over the area.
/// </summary>
/// <remarks>
/// A cell is hand-made unless it reads as the generator's starting terrain
/// (its first). In a first_person area that is a cell no entry can reach
/// through the map's openings; every other cell reads as the first passable
/// terrain, its edges keep their walls, openings and doors, and each connected
/// part is one region. In an overhead area a cell reads as the terrain whose
/// glyph (emit.tiles, else terrain glyph) is topmost in its tilemap layers,
/// and emit.door reads as the first passable terrain. Entries become the
/// features emit.entries names, and cells with fields become "authored"
/// features, so placing skips them.
/// </remarks>
public static class GenOnto
{
    /// <summary>The feature an authored cell with fields stands as, so later layers don't place on it.</summary>
    public const string AuthoredFeature = "authored";

    /// <exception cref="ArgumentException">The area doesn't fit the generator; the message says where and why.</exception>
    public static GenCanvas Read(Definition generator, JsonElement area)
    {
        JsonElement emit = generator.Json.GetProperty("emit");
        string view = emit.GetProperty("view").GetString()!;
        string areaView = area.TryGetProperty("view", out JsonElement given) ? given.GetString()! : "first_person";
        if (areaView != view)
        {
            throw new ArgumentException($"The area is {areaView}, but {generator.QualifiedId} emits {view} areas.");
        }

        List<GenTerrain> terrains = GeneratorRunner.Terrains(generator);
        GenTerrain blank = terrains[0];
        GenTerrain floor = terrains.FirstOrDefault(terrain => !terrain.Solid)
            ?? throw new ArgumentException($"{generator.QualifiedId} declares no passable terrain to read hand-made cells as.");
        GenCanvas canvas = view == "overhead" ? ReadTilemap(generator, emit, area, terrains, floor) : ReadMap(area, terrains, blank, floor);
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                if (canvas.TerrainAt(x, y) != blank)
                {
                    canvas.Lock(x, y);
                }
            }
        }

        Dictionary<string, string> kinds = emit.TryGetProperty("entries", out JsonElement named)
            ? named.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal)
            : [];
        if (area.TryGetProperty("entries", out JsonElement entries))
        {
            foreach (JsonProperty entry in entries.EnumerateObject())
            {
                (int x, int y) = At(entry.Value, $"$.entries.{entry.Name}", canvas);
                canvas.AddFeature(kinds.TryGetValue(entry.Name, out string? kind) ? kind : AuthoredFeature, x, y);
            }
        }

        if (area.TryGetProperty("cells", out JsonElement cells))
        {
            int index = 0;
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                (int x, int y) = At(cell, $"$.cells[{index}]", canvas);
                if (canvas.FeatureAt(x, y) is null)
                {
                    canvas.AddFeature(AuthoredFeature, x, y);
                }

                index++;
            }
        }

        return canvas;
    }

    /// <summary>
    /// The area the generator made onto <paramref name="authored"/>: its map
    /// or tilemap from the canvas, with the authored area's other fields
    /// written over the emitted ones (entries by name, cells by position).
    /// An overhead area keeps its own tilemap layers on locked cells.
    /// </summary>
    public static JsonObject Emit(Definition generator, GenCanvas canvas, JsonObject authored, RuleSet? rules = null)
    {
        JsonObject area = GenEmitter.Area(generator, canvas, authored["id"]!.GetValue<string>(), rules);
        if (area["tilemap"] is JsonObject made && authored["tilemap"] is JsonObject own)
        {
            area["tilemap"] = Overlay(own, made, canvas);
        }

        if (area["map"] is JsonArray madeMap && authored["map"] is JsonArray ownMap)
        {
            area["map"] = new JsonArray(MapOverlay(Rows(ownMap), Rows(madeMap), canvas).Select(row => (JsonNode)row).ToArray());
        }

        LoadExpansion.Merge(area, authored, ["map", "tilemap", "generate"]);
        return area;
    }

    private static GenCanvas ReadMap(JsonElement area, List<GenTerrain> terrains, GenTerrain blank, GenTerrain floor)
    {
        if (!area.TryGetProperty("map", out JsonElement mapRows))
        {
            throw new ArgumentException("A first_person area needs \"map\" to run a generator onto.");
        }

        List<(int Row, int Column, string Message)> problems = [];
        AreaMap? map = AreaMap.Parse(mapRows.EnumerateArray().Select(row => row.GetString()!).ToList(), problems);
        if (map is null)
        {
            (int row, int column, string message) = problems[0];
            throw new ArgumentException($"$.map[{row}], column {column}: {message}");
        }

        GenCanvas canvas = new(map.Width, map.Height, terrains);
        int[] region = new int[map.Width * map.Height];
        int next = 1;
        if (area.TryGetProperty("entries", out JsonElement entries))
        {
            foreach (JsonProperty entry in entries.EnumerateObject())
            {
                (int x, int y) = At(entry.Value, $"$.entries.{entry.Name}", canvas);
                if (region[(y * map.Width) + x] == 0)
                {
                    Flood(map, region, x, y, next++);
                }
            }
        }

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                int part = region[(y * map.Width) + x];
                canvas.SetCell(x, y, part == 0 ? blank : floor, part);
            }
        }

        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                if (region[(y * map.Width) + x] == 0)
                {
                    continue;
                }

                foreach ((int nx, int ny, Facing side) in new[] { (x + 1, y, Facing.East), (x, y + 1, Facing.South) })
                {
                    if (!map.Contains(nx, ny) || region[(ny * map.Width) + nx] == 0)
                    {
                        continue;
                    }

                    // Secret doors, illusory walls and one-way passages count as doors while
                    // layers run; the emitted map keeps the authored edge itself.
                    canvas.SetEdge(x, y, nx, ny, map.EdgeOf(x, y, side) switch
                    {
                        Edge.Open => GenEdge.Open,
                        Edge.Wall => GenEdge.Wall,
                        Edge.Secret => GenEdge.Secret,
                        Edge.OneWayNorth => GenEdge.OneWayNorth,
                        Edge.OneWaySouth => GenEdge.OneWaySouth,
                        Edge.OneWayEast => GenEdge.OneWayEast,
                        Edge.OneWayWest => GenEdge.OneWayWest,
                        _ => GenEdge.Door,
                    });
                }
            }
        }

        return canvas;
    }

    private static void Flood(AreaMap map, int[] region, int x, int y, int part)
    {
        Queue<(int X, int Y)> frontier = new();
        region[(y * map.Width) + x] = part;
        frontier.Enqueue((x, y));
        while (frontier.Count > 0)
        {
            (int cx, int cy) = frontier.Dequeue();
            foreach ((int dx, int dy, Facing side) in new[] { (1, 0, Facing.East), (-1, 0, Facing.West), (0, 1, Facing.South), (0, -1, Facing.North) })
            {
                int nx = cx + dx;
                int ny = cy + dy;
                if (map.Contains(nx, ny) && region[(ny * map.Width) + nx] == 0 && map.EdgeOf(cx, cy, side) != Edge.Wall)
                {
                    region[(ny * map.Width) + nx] = part;
                    frontier.Enqueue((nx, ny));
                }
            }
        }
    }

    private static GenCanvas ReadTilemap(Definition generator, JsonElement emit, JsonElement area, List<GenTerrain> terrains, GenTerrain floor)
    {
        if (!area.TryGetProperty("tilemap", out JsonElement tilemap) || !tilemap.TryGetProperty("layers", out JsonElement layers) || layers.GetArrayLength() == 0)
        {
            throw new ArgumentException("An overhead area needs \"tilemap\" with layers to run a generator onto.");
        }

        Dictionary<char, GenTerrain> byGlyph = [];
        Dictionary<string, char> tiles = emit.TryGetProperty("tiles", out JsonElement mapped)
            ? mapped.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()![0], StringComparer.Ordinal)
            : [];
        foreach (GenTerrain terrain in terrains)
        {
            byGlyph.TryAdd(tiles.TryGetValue(terrain.Name, out char glyph) ? glyph : terrain.Glyph, terrain);
        }

        if (emit.TryGetProperty("door", out JsonElement door))
        {
            byGlyph.TryAdd(door.GetString()![0], floor);
        }

        char? ground = emit.TryGetProperty("ground", out JsonElement groundGlyph) ? groundGlyph.GetString()![0] : null;
        List<List<string>> rows = layers.EnumerateArray().Select(layer => layer.EnumerateArray().Select(row => row.GetString()!).ToList()).ToList();
        int height = rows[0].Count;
        int width = rows[0].Count == 0 ? 0 : rows[0][0].Length;
        GenCanvas canvas = new(width, height, terrains);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                GenTerrain? terrain = null;
                for (int layer = rows.Count - 1; layer >= 0 && terrain is null; layer--)
                {
                    char glyph = y < rows[layer].Count && x < rows[layer][y].Length ? rows[layer][y][x] : ' ';
                    if (glyph == ' ')
                    {
                        continue;
                    }

                    if (glyph == ground && byGlyph.TryGetValue(glyph, out GenTerrain? groundTerrain))
                    {
                        terrain = groundTerrain;
                    }
                    else if (!byGlyph.TryGetValue(glyph, out terrain))
                    {
                        string known = string.Join(", ", byGlyph.Select(entry => $"'{entry.Key}' {entry.Value.Name}"));
                        throw new ArgumentException($"$.tilemap.layers[{layer}][{y}], column {x}: '{glyph}' is no terrain of {generator.QualifiedId}. It reads: {known}.");
                    }
                }

                if (terrain is null)
                {
                    throw new ArgumentException($"$.tilemap.layers, cell [{x}, {y}]: every layer is blank there.");
                }

                canvas.SetCell(x, y, terrain, terrain.Solid ? 0 : 1);
            }
        }

        return canvas;
    }

    /// <summary>The authored tilemap with each unlocked cell's glyphs replaced by the emitted ones, layer by layer.</summary>
    private static JsonObject Overlay(JsonObject own, JsonObject made, GenCanvas canvas)
    {
        List<char[][]> layers = Layers(own);
        List<char[][]> emitted = Layers(made);
        while (layers.Count < emitted.Count)
        {
            layers.Add(Enumerable.Range(0, canvas.Height).Select(_ => new string(' ', canvas.Width).ToCharArray()).ToArray());
        }

        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                if (canvas.IsLocked(x, y))
                {
                    continue;
                }

                for (int layer = 0; layer < layers.Count; layer++)
                {
                    layers[layer][y][x] = layer < emitted.Count ? emitted[layer][y][x] : ' ';
                }
            }
        }

        JsonObject tilemap = (JsonObject)own.DeepClone();
        tilemap["layers"] = new JsonArray(layers.Select(layer => (JsonNode)new JsonArray(layer.Select(row => (JsonNode)new string(row)).ToArray())).ToArray());
        return tilemap;
    }

    /// <summary>
    /// The emitted map with the authored text kept wherever it is only about
    /// locked cells: their interiors, the edges between two of them and their
    /// outer edges. Edges a layer may have opened toward the hand-made part
    /// come from the canvas.
    /// </summary>
    private static List<string> MapOverlay(List<string> own, List<string> made, GenCanvas canvas)
    {
        bool Locked(int x, int y) => !canvas.InBounds(x, y) || canvas.IsLocked(x, y);
        bool Any(int x, int y) => canvas.InBounds(x, y);
        List<string> rows = [];
        for (int r = 0; r < made.Count; r++)
        {
            char[] row = made[r].ToCharArray();
            string authored = r < own.Count ? own[r] : "";
            void Keep(int from, int count)
            {
                for (int i = from; i < from + count && i < authored.Length && i < row.Length; i++)
                {
                    row[i] = authored[i];
                }
            }

            if (r % 2 == 0)
            {
                int y = r / 2;
                for (int x = 0; x < canvas.Width; x++)
                {
                    if ((Any(x, y - 1) || Any(x, y)) && Locked(x, y - 1) && Locked(x, y))
                    {
                        Keep(1 + (3 * x), 2);
                    }
                }
            }
            else
            {
                int y = (r - 1) / 2;
                for (int x = 0; x <= canvas.Width; x++)
                {
                    if ((Any(x - 1, y) || Any(x, y)) && Locked(x - 1, y) && Locked(x, y))
                    {
                        Keep(3 * x, 1);
                    }

                    if (x < canvas.Width && canvas.IsLocked(x, y))
                    {
                        Keep((3 * x) + 1, 2);
                    }
                }
            }

            rows.Add(new string(row));
        }

        return rows;
    }

    private static List<string> Rows(JsonArray rows) => rows.Select(row => row!.GetValue<string>()).ToList();

    private static List<char[][]> Layers(JsonObject tilemap) =>
        tilemap["layers"]!.AsArray().Select(layer => layer!.AsArray().Select(row => row!.GetValue<string>().ToCharArray()).ToArray()).ToList();

    private static (int X, int Y) At(JsonElement holder, string path, GenCanvas canvas)
    {
        if (!holder.TryGetProperty("at", out JsonElement at) || at.GetArrayLength() != 2)
        {
            throw new ArgumentException($"{path}.at is [x, y].");
        }

        int x = at[0].GetInt32();
        int y = at[1].GetInt32();
        if (!canvas.InBounds(x, y))
        {
            throw new ArgumentException($"{path}.at [{x}, {y}] is outside the area, which is {canvas.Width} wide and {canvas.Height} high.");
        }

        return (x, y);
    }
}
