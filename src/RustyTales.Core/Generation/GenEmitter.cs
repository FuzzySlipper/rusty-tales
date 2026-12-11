using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Generation;

/// <summary>
/// Turns a finished canvas into an ordinary area definition, as its
/// generator's <c>emit</c> says: an edge-wall map for first_person or a
/// tilemap for overhead, with entries and cells from features. The result is
/// read and checked like any authored area.
/// </summary>
public static class GenEmitter
{
    private static readonly (string Name, int Dx, int Dy)[] Facings = [("north", 0, -1), ("east", 1, 0), ("south", 0, 1), ("west", -1, 0)];

    /// <exception cref="RuleFailure">Two features give the same cell different values for a field.</exception>
    public static JsonObject Area(Definition generator, GenCanvas canvas, string? areaId = null)
    {
        JsonElement emit = generator.Json.GetProperty("emit");
        string view = emit.GetProperty("view").GetString()!;
        JsonObject area = new()
        {
            ["type"] = "area",
            ["id"] = areaId ?? (emit.TryGetProperty("id", out JsonElement id) ? id.GetString() : generator.Id),
        };

        JsonObject? extra = emit.TryGetProperty("area", out JsonElement given) ? JsonNode.Parse(given.GetRawText())!.AsObject() : null;
        string name = extra?["name"]?.GetValue<string>()
            ?? (generator.Json.TryGetProperty("name", out JsonElement generatorName) ? generatorName.GetString()! : generator.Id);
        area["name"] = name;
        area["view"] = view;
        if (extra is not null)
        {
            foreach ((string field, JsonNode? value) in extra.ToList())
            {
                if (field != "name")
                {
                    extra.Remove(field);
                    area[field] = value;
                }
            }
        }

        if (view == "overhead")
        {
            area["tilemap"] = Tilemap(emit, canvas);
        }
        else
        {
            area["map"] = new JsonArray(MapRows(canvas).Select(row => (JsonNode)row).ToArray());
        }

        JsonArray cells = Cells(generator, emit, canvas);
        if (cells.Count > 0)
        {
            area["cells"] = cells;
        }

        area["entries"] = Entries(generator, emit, canvas, view);
        return area;
    }

    /// <summary>An emitted area as file text: indented, with coordinate pairs kept on one line.</summary>
    public static string FileText(JsonObject area)
    {
        string text = area.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return Regex.Replace(text, @"\[\s+(-?\d+),\s+(-?\d+)\s+\]", "[$1, $2]") + "\n";
    }

    /// <summary>The canvas as an area map: walls between solid and passable cells and between regions, except where layers left a door or opening.</summary>
    public static List<string> MapRows(GenCanvas canvas)
    {
        List<string> rows = [];
        for (int y = 0; y <= canvas.Height; y++)
        {
            StringBuilder edges = new("+");
            for (int x = 0; x < canvas.Width; x++)
            {
                edges.Append(EdgeText(Edge(canvas, (x, y - 1), (x, y)), horizontal: true)).Append('+');
            }

            rows.Add(edges.ToString());
            if (y == canvas.Height)
            {
                break;
            }

            StringBuilder cellRow = new();
            for (int x = 0; x <= canvas.Width; x++)
            {
                cellRow.Append(EdgeText(Edge(canvas, (x - 1, y), (x, y)), horizontal: false));
                if (x < canvas.Width)
                {
                    cellRow.Append("  ");
                }
            }

            rows.Add(cellRow.ToString());
        }

        return rows;
    }

    private enum Side
    {
        Wall,
        Open,
        Door,
    }

    private static Side Edge(GenCanvas canvas, (int X, int Y) a, (int X, int Y) b)
    {
        bool inA = canvas.InBounds(a.X, a.Y);
        bool inB = canvas.InBounds(b.X, b.Y);
        if (!inA || !inB)
        {
            return Side.Wall;
        }

        bool solidA = canvas.TerrainAt(a.X, a.Y).Solid;
        bool solidB = canvas.TerrainAt(b.X, b.Y).Solid;
        if (solidA && solidB)
        {
            return Side.Open;
        }

        if (solidA || solidB)
        {
            return Side.Wall;
        }

        return canvas.EdgeBetween(a.X, a.Y, b.X, b.Y) switch
        {
            GenEdge.Door => Side.Door,
            GenEdge.Open => Side.Open,
            GenEdge.Wall => Side.Wall,
            _ => canvas.RegionAt(a.X, a.Y) == canvas.RegionAt(b.X, b.Y) ? Side.Open : Side.Wall,
        };
    }

    private static string EdgeText(Side side, bool horizontal) => (side, horizontal) switch
    {
        (Side.Wall, true) => "--",
        (Side.Door, true) => "DD",
        (Side.Open, true) => "  ",
        (Side.Wall, false) => "|",
        (Side.Door, false) => "D",
        _ => " ",
    };

    private static JsonObject Tilemap(JsonElement emit, GenCanvas canvas)
    {
        Dictionary<string, char> tiles = emit.TryGetProperty("tiles", out JsonElement mapped)
            ? mapped.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()![0], StringComparer.Ordinal)
            : [];
        char[][] grid = new char[canvas.Height][];
        for (int y = 0; y < canvas.Height; y++)
        {
            grid[y] = new char[canvas.Width];
            for (int x = 0; x < canvas.Width; x++)
            {
                GenTerrain terrain = canvas.TerrainAt(x, y);
                grid[y][x] = tiles.TryGetValue(terrain.Name, out char glyph) ? glyph : terrain.Glyph;
            }
        }

        if (emit.TryGetProperty("door", out JsonElement door))
        {
            char doorGlyph = door.GetString()![0];
            foreach (((int X, int Y) a, (int X, int Y) b, GenEdge edge) in canvas.MarkedEdges())
            {
                if (edge == GenEdge.Door && canvas.Passable(a.X, a.Y) && canvas.Passable(b.X, b.Y))
                {
                    // The door stands on the side outside the region it leads into.
                    (int X, int Y) at = canvas.RegionAt(a.X, a.Y) <= canvas.RegionAt(b.X, b.Y) ? a : b;
                    grid[at.Y][at.X] = doorGlyph;
                }
            }
        }

        JsonArray layers = new();
        if (emit.TryGetProperty("ground", out JsonElement groundGlyph))
        {
            char ground = groundGlyph.GetString()![0];
            layers.Add(new JsonArray(grid.Select(row => (JsonNode)new string(ground, row.Length)).ToArray()));
            layers.Add(new JsonArray(grid.Select(row => (JsonNode)new string(row.Select(glyph => glyph == ground ? ' ' : glyph).ToArray())).ToArray()));
        }
        else
        {
            layers.Add(new JsonArray(grid.Select(row => (JsonNode)new string(row)).ToArray()));
        }

        JsonObject tilemap = new()
        {
            ["tileset"] = emit.GetProperty("tileset").GetString(),
            ["layers"] = layers,
        };
        if (emit.TryGetProperty("zoom", out JsonElement zoom))
        {
            tilemap["zoom"] = zoom.GetDecimal();
        }

        return tilemap;
    }

    private static JsonArray Cells(Definition generator, JsonElement emit, GenCanvas canvas)
    {
        SortedDictionary<(int Y, int X), JsonObject> cells = [];
        if (!emit.TryGetProperty("cells", out JsonElement byFeature))
        {
            return new JsonArray();
        }

        Dictionary<string, JsonElement> fields = byFeature.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        Dictionary<(int Y, int X, string Field), string> givenBy = [];
        foreach (GenFeature feature in canvas.Features)
        {
            if (!fields.TryGetValue(feature.Kind, out JsonElement cellFields))
            {
                continue;
            }

            if (!cells.TryGetValue((feature.Y, feature.X), out JsonObject? cell))
            {
                cell = new JsonObject { ["at"] = new JsonArray(feature.X, feature.Y) };
                cells[(feature.Y, feature.X)] = cell;
            }

            foreach (JsonProperty field in cellFields.EnumerateObject())
            {
                JsonNode? value = JsonNode.Parse(field.Value.GetRawText());
                if (cell[field.Name] is JsonNode existing && !JsonNode.DeepEquals(existing, value))
                {
                    (string module, string file, string path) = generator.DiagnosticLocation($"$.emit.cells.{feature.Kind}.{field.Name}");
                    throw new RuleFailure(new ModuleDiagnostic(
                        "gen.emit",
                        $"Features '{givenBy[(feature.Y, feature.X, field.Name)]}' and '{feature.Kind}' both stand at [{feature.X}, {feature.Y}] and give it a different \"{field.Name}\". Keep them apart (place's spacing or where) or give them the same value.",
                        module,
                        file,
                        path));
                }

                cell[field.Name] = value;
                givenBy[(feature.Y, feature.X, field.Name)] = feature.Kind;
            }
        }

        return new JsonArray(cells.Values.Select(cell => (JsonNode)cell).ToArray());
    }

    private static JsonObject Entries(Definition generator, JsonElement emit, GenCanvas canvas, string view)
    {
        JsonObject entries = new();
        if (!emit.TryGetProperty("entries", out JsonElement named))
        {
            return entries;
        }

        foreach (JsonProperty entry in named.EnumerateObject())
        {
            string kind = entry.Value.GetString()!;
            GenFeature? feature = canvas.Features.FirstOrDefault(each => each.Kind == kind);
            if (feature is null)
            {
                (string module, string file, string path) = generator.DiagnosticLocation($"$.emit.entries.{entry.Name}");
                throw new RuleFailure(new ModuleDiagnostic(
                    "gen.emit",
                    $"Entry '{entry.Name}' stands on a '{kind}' feature, but no layer placed one. Add a place layer for it, or a require check such as {{ \"connected\": [\"{kind}\"] }} so attempts without one are retried.",
                    module,
                    file,
                    path));
            }

            string facing = Facings
                .Where(direction => Opens(canvas, view, (feature.X, feature.Y), (feature.X + direction.Dx, feature.Y + direction.Dy)))
                .Select(direction => direction.Name)
                .FirstOrDefault() ?? "north";
            entries[entry.Name] = new JsonObject
            {
                ["at"] = new JsonArray(feature.X, feature.Y),
                ["facing"] = facing,
            };
        }

        return entries;
    }

    private static bool Opens(GenCanvas canvas, string view, (int X, int Y) from, (int X, int Y) to)
    {
        if (!canvas.InBounds(to.X, to.Y) || !canvas.Passable(to.X, to.Y))
        {
            return false;
        }

        return view == "overhead" || Edge(canvas, from, to) != Side.Wall;
    }
}
