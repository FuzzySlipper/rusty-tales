using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// What one place of a piece is made of through part of its depth, in the kit's voxels out from the face it is laid on:
/// 0 is the first voxel in the open and -1 the first inside. Without a material those voxels are cut away.
/// </summary>
public readonly record struct VoxelPieceLayer(int From, int To, string? Material);

/// <summary>Neighbouring columns or rows of a piece that repeat to fill its place; none for a piece of one size.</summary>
public readonly record struct VoxelPieceRepeat(int First, int Count);

/// <summary>
/// The light a piece gives: from which column and row of it, null for its middle; how far out of the face, in the
/// kit's voxels, null for right in front of what stands there; how it shines, its aim right, up and out of the face; and
/// what the piece's materials turn into once it is out.
/// </summary>
public sealed record VoxelPieceLight(
    (int Column, int Row)? At,
    double? Out,
    string Color,
    float Intensity,
    float Range,
    string? WhenPath,
    string Mode,
    float Speed,
    float MinIntensity,
    LightBeam Beam,
    IReadOnlyDictionary<string, string> Spent);

/// <summary>
/// A small drawing in depth that a style lays on walls, floors and ceilings: columns from the left, rows from the
/// bottom, and at each place its layers. What it leaves blank stays as it was.
/// </summary>
public sealed class VoxelPiece
{
    private readonly VoxelPieceLayer[][] _places;

    public VoxelPiece(string id, int width, int height, VoxelPieceLayer[][] places, VoxelPieceRepeat columns = default, VoxelPieceRepeat rows = default, (int Width, int Height)? size = null, VoxelPieceLight? light = null)
    {
        Id = id;
        Size = size;
        Light = light;
        Width = width;
        Height = height;
        _places = places;
        Columns = columns;
        Rows = rows;
        Materials = places.SelectMany(layers => layers).Select(layer => layer.Material).OfType<string>().Concat(light?.Spent.Values ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (VoxelPieceLayer layer in places.SelectMany(layers => layers))
        {
            Proud = Math.Max(Proud, layer.To);
            Deep = Math.Max(Deep, -layer.From);
            Cut = layer.Material is null ? Math.Max(Cut, -layer.From) : Cut;
        }
    }

    public string Id { get; }

    /// <summary>Columns and rows as drawn.</summary>
    public int Width { get; }

    public int Height { get; }

    public VoxelPieceRepeat Columns { get; }

    public VoxelPieceRepeat Rows { get; }

    /// <summary>How large it grows where there is room, or null to fill its place.</summary>
    public (int Width, int Height)? Size { get; }

    /// <summary>The light it gives wherever it is laid, or null.</summary>
    public VoxelPieceLight? Light { get; }

    /// <summary>What its layers are made of, and what they turn into when its light goes out.</summary>
    public IReadOnlySet<string> Materials { get; }

    /// <summary>How far it stands out of its face.</summary>
    public int Proud { get; }

    /// <summary>How far into its face it reaches, cut or coloured.</summary>
    public int Deep { get; }

    /// <summary>How far into its face it cuts.</summary>
    public int Cut { get; }

    /// <summary>Whether it can be laid this wide and high.</summary>
    public bool Fits(int width, int height) => Fits(width, Width, Columns) && Fits(height, Height, Rows);

    /// <summary>Its width in a place this wide: as drawn, or stretched to its size or to the whole place.</summary>
    public int WidthIn(int width) => Columns.Count == 0 ? Width : Size is (int wide, _) ? Math.Min(wide, width) : width;

    public int HeightIn(int height) => Rows.Count == 0 ? Height : Size is (_, int high) ? Math.Min(high, height) : height;

    /// <summary>The layers at a column and a row of the piece laid <paramref name="width"/> wide and <paramref name="height"/> high.</summary>
    public ReadOnlySpan<VoxelPieceLayer> At(int column, int row, int width, int height) =>
        _places[(Drawn(row, height, Height, Rows) * Width) + Drawn(column, width, Width, Columns)];

    /// <summary>The layers as drawn, the row counted from the bottom.</summary>
    public ReadOnlySpan<VoxelPieceLayer> Drawn(int column, int row) => _places[(row * Width) + column];

    /// <summary>
    /// Where a column and a row as drawn come to lie in the piece laid <paramref name="width"/> wide and
    /// <paramref name="height"/> high: of those that repeat, their middle.
    /// </summary>
    public (double Column, double Row) Find(int column, int row, int width, int height) =>
        (Find(column, width, Width, Columns), Find(row, height, Height, Rows));

    /// <summary>How far out of the face what stands at a column and a row as drawn reaches; below 0 where it is cut into the face.</summary>
    public int Front(int column, int row)
    {
        ReadOnlySpan<VoxelPieceLayer> layers = Drawn(column, row);
        int front = Proud;
        while (front > -Deep && !(Of(layers, front - 1) ?? front <= 0))
        {
            front--;
        }

        return front;

        // Whether a layer fills this voxel, or null where none reaches: the last one laid decides.
        static bool? Of(ReadOnlySpan<VoxelPieceLayer> layers, int outward)
        {
            bool? filled = null;
            foreach (VoxelPieceLayer layer in layers)
            {
                filled = outward >= layer.From && outward < layer.To ? layer.Material is not null : filled;
            }

            return filled;
        }
    }

    private static double Find(int at, int size, int drawn, VoxelPieceRepeat repeat)
    {
        int after = drawn - repeat.First - repeat.Count;
        return repeat.Count == 0 || at < repeat.First ? at
            : at >= drawn - after ? size - drawn + at
            : (repeat.First + size - after - 1) / 2.0;
    }

    private static bool Fits(int size, int drawn, VoxelPieceRepeat repeat) => repeat.Count > 0 ? size >= drawn - repeat.Count : size == drawn;

    private static int Drawn(int at, int size, int drawn, VoxelPieceRepeat repeat)
    {
        if (repeat.Count == 0)
        {
            return at % drawn;
        }

        int after = drawn - repeat.First - repeat.Count;
        return at < repeat.First ? at
            : at >= size - after ? at - size + drawn
            : repeat.First + ((at - repeat.First) % repeat.Count);
    }
}

/// <summary>A piece that runs along a whole wall: <paramref name="At"/> rows above the floor, or below the ceiling when under 0.</summary>
public sealed record VoxelBand(string Id, VoxelPiece Piece, int At);

/// <summary>A piece that covers walls side by side, chosen by weight, over or under a band.</summary>
public sealed record VoxelPanel(VoxelPiece Piece, double Weight, string? Over, string? Under);

/// <summary>Where in the height of its place an insert goes.</summary>
public enum VoxelStand
{
    Middle,
    Bottom,
    Top,
}

/// <summary>A piece set into the walls once for every so many cells of them, over or under a band.</summary>
public sealed record VoxelInsert(VoxelPiece Piece, double Every, string? Over, string? Under, VoxelStand Stand);

/// <summary>One of the pieces a tile may be, chosen by weight.</summary>
public readonly record struct VoxelTile(VoxelPiece Piece, double Weight);

/// <summary>Cell-sized pieces in a pattern that repeats over a floor or a ceiling, its middle in the middle of each room.</summary>
public sealed record VoxelTiles(IReadOnlyList<string> Rows, IReadOnlyDictionary<char, IReadOnlyList<VoxelTile>> Pieces);

/// <summary>The rules that dress a room's walls, floor and ceiling with a kit's pieces.</summary>
public sealed class VoxelStyle
{
    public required string Id { get; init; }

    /// <summary>The surface each role of the pieces wears; the wall's own surface is "main" unless it is named here.</summary>
    public required IReadOnlyDictionary<string, string> Materials { get; init; }

    /// <summary>Cells from one rib to the next, 0 for a wall in one part.</summary>
    public double Bay { get; init; }

    public VoxelPiece? Rib { get; init; }

    /// <summary>What stands where two walls meet, half of it on either.</summary>
    public VoxelPiece? Post { get; init; }

    /// <summary>What covers a corner that stands into the room, on both its sides.</summary>
    public VoxelPiece? Edge { get; init; }

    public IReadOnlyList<VoxelBand> Bands { get; init; } = [];

    public IReadOnlyList<VoxelPanel> Panels { get; init; } = [];

    /// <summary>About how many voxels wide a panel is.</summary>
    public int PanelWidth { get; init; }

    public IReadOnlyList<VoxelInsert> Inserts { get; init; } = [];

    /// <summary>What stands about a way through a wall; its repeating columns and rows are the way itself.</summary>
    public VoxelPiece? DoorFrame { get; init; }

    /// <summary>What runs along the wall's lower edge over a way that has no frame.</summary>
    public VoxelPiece? DoorLip { get; init; }

    /// <summary>The door itself, the same on both sides; "main" is the door's own surface.</summary>
    public VoxelPiece? DoorLeaf { get; init; }

    public VoxelTiles? Floor { get; init; }

    public VoxelTiles? Ceiling { get; init; }

    /// <summary>The surface a layer's material names: a role of this style, the wall's own as "main", or a surface.</summary>
    public string Surface(string material, string own) =>
        Materials.TryGetValue(material, out string? surface) ? surface : material == VoxelKit.Main ? own : material;
}

/// <summary>
/// A <c>voxel_kit</c> definition, read: pieces drawn in voxels, and the styles whose rules lay them over an area's
/// walls, floors and ceilings.
/// </summary>
public sealed class VoxelKit
{
    /// <summary>The role that is the wall's own surface unless a style names another.</summary>
    public const string Main = "main";

    /// <summary>The names of <see cref="VoxelStand"/>, as data writes them.</summary>
    public static IReadOnlyList<string> StandNames { get; } = ["middle", "bottom", "top"];

    private static readonly ConditionalWeakTable<Definition, VoxelKit> Kits = [];

    /// <summary>Voxels to a cell the pieces are drawn at.</summary>
    public int Resolution { get; private init; }

    public required IReadOnlyDictionary<string, VoxelPiece> Pieces { get; init; }

    public required IReadOnlyDictionary<string, VoxelStyle> Styles { get; init; }

    /// <summary>What an area's own pieces wear on a wall without a style: only what the kit names its materials.</summary>
    public required VoxelStyle Bare { get; init; }

    /// <summary>The kit of a checked definition.</summary>
    public static VoxelKit Read(Definition kit) => Kits.GetValue(kit, static definition => Parse(definition.Json));

    private static VoxelKit Parse(JsonElement json)
    {
        int resolution = Integer(json, "resolution", 16);
        Dictionary<string, string> shared = Materials(json);
        Dictionary<string, VoxelPiece> pieces = json.GetProperty("pieces").EnumerateObject()
            .ToDictionary(piece => piece.Name, piece => ReadPiece(piece.Name, piece.Value), StringComparer.Ordinal);
        Dictionary<string, VoxelStyle> styles = [];
        foreach (JsonProperty style in json.GetProperty("styles").EnumerateObject())
        {
            styles[style.Name] = ReadStyle(style.Name, style.Value, pieces, shared, resolution);
        }

        return new VoxelKit { Resolution = resolution, Pieces = pieces, Styles = styles, Bare = new VoxelStyle { Id = "", Materials = shared } };
    }

    /// <summary>A piece from its checked rows and legend.</summary>
    public static VoxelPiece ReadPiece(string id, JsonElement json)
    {
        List<string> rows = [.. json.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!)];
        Dictionary<char, VoxelPieceLayer[]> legend = new() { [' '] = [] };
        foreach (JsonProperty mark in json.GetProperty("legend").EnumerateObject())
        {
            legend[mark.Name[0]] =
            [
                .. mark.Value.EnumerateArray().Select(layer => new VoxelPieceLayer(
                    layer.GetProperty("from").GetInt32(),
                    layer.GetProperty("to").GetInt32(),
                    Text(layer, "surface"))),
            ];
        }

        (int width, int height) = (rows[0].Length, rows.Count);
        VoxelPieceLayer[][] places = new VoxelPieceLayer[width * height][];
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                places[(row * width) + column] = legend[rows[height - 1 - row][column]];
            }
        }

        (int Width, int Height)? size = json.TryGetProperty("size", out JsonElement grown) ? (grown[0].GetInt32(), grown[1].GetInt32()) : null;
        VoxelPieceLight? shines = json.TryGetProperty("light", out JsonElement light) ? ReadLight(light, $"$.pieces.{id}.light") with
        {
            At = light.TryGetProperty("at", out JsonElement at) ? (at[0].GetInt32(), height - 1 - at[1].GetInt32()) : null,
            Out = light.TryGetProperty("out", out JsonElement outward) ? outward.GetDouble() : null,
        } : null;
        return new VoxelPiece(id, width, height, places, Range(json, "columns"), FromTheBottom(Range(json, "rows"), height), size, shines);
    }

    /// <summary>How a light at <paramref name="path"/> of its definition shines and what it leaves, without where it shines from.</summary>
    internal static VoxelPieceLight ReadLight(JsonElement light, string path) => new(
        null,
        null,
        Text(light, "color") ?? "#ffbb77",
        (float)Number(light, "intensity", 1.5),
        (float)Number(light, "range", 3.5),
        light.TryGetProperty("when", out _) ? $"{path}.when" : null,
        Text(light, "mode") ?? "steady",
        (float)Number(light, "speed", 1),
        (float)Number(light, "min_intensity", 0.35),
        LightBeam.Read(light),
        light.TryGetProperty("spent", out JsonElement spent)
            ? spent.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal)
            : []);

    private static VoxelPieceRepeat Range(JsonElement piece, string side)
    {
        if (!piece.TryGetProperty("repeat", out JsonElement repeat) || !repeat.TryGetProperty(side, out JsonElement range))
        {
            return default;
        }

        int first = range[0].GetInt32();
        return new VoxelPieceRepeat(first, range[1].GetInt32() - first + 1);
    }

    private static VoxelPieceRepeat FromTheBottom(VoxelPieceRepeat fromTop, int height) =>
        fromTop.Count == 0 ? fromTop : new VoxelPieceRepeat(height - fromTop.First - fromTop.Count, fromTop.Count);

    private static VoxelStyle ReadStyle(string id, JsonElement json, Dictionary<string, VoxelPiece> pieces, Dictionary<string, string> shared, int resolution)
    {
        VoxelPiece? Piece(JsonElement from, string field) => Text(from, field) is string name ? pieces[name] : null;

        VoxelPiece? Doorway(string field) => json.TryGetProperty("doorway", out JsonElement doorway) ? Piece(doorway, field) : null;

        VoxelTiles? Tiles(string field)
        {
            if (!json.TryGetProperty(field, out JsonElement tiles))
            {
                return null;
            }

            return new VoxelTiles(
                [.. tiles.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!)],
                tiles.GetProperty("tiles").EnumerateObject().ToDictionary(
                    tile => tile.Name[0],
                    tile => (IReadOnlyList<VoxelTile>)[.. tile.Value.EnumerateArray().Select(one => new VoxelTile(Piece(one, "piece")!, Number(one, "weight", 1)))]));
        }

        Dictionary<string, string> materials = new(shared, StringComparer.Ordinal);
        foreach ((string role, string surface) in Materials(json))
        {
            materials[role] = surface;
        }

        List<VoxelPanel> panels = [];
        foreach (JsonElement panel in Each(json, "panels"))
        {
            panels.Add(new VoxelPanel(Piece(panel, "piece")!, Number(panel, "weight", 1), Text(panel, "over"), Text(panel, "under")));
        }

        return new VoxelStyle
        {
            Id = id,
            Materials = materials,
            Bay = Number(json, "bay", 0),
            Rib = Piece(json, "rib"),
            Post = Piece(json, "post"),
            Edge = Piece(json, "edge"),
            Bands = [.. Each(json, "bands").Select(band => new VoxelBand(Text(band, "id")!, Piece(band, "piece")!, Integer(band, "at", 0)))],
            Panels = panels,
            PanelWidth = Integer(json, "panel_width", panels.Count > 0 ? panels[0].Piece.Width : resolution),
            Inserts =
            [
                .. Each(json, "inserts").Select(insert => new VoxelInsert(
                    Piece(insert, "piece")!,
                    Number(insert, "every", 4),
                    Text(insert, "over"),
                    Text(insert, "under"),
                    (VoxelStand)Math.Max(0, StandNames.ToList().IndexOf(Text(insert, "stand") ?? "middle")))),
            ],
            DoorFrame = Doorway("frame"),
            DoorLip = Doorway("lip"),
            DoorLeaf = Doorway("leaf"),
            Floor = Tiles("floor"),
            Ceiling = Tiles("ceiling"),
        };
    }

    private static Dictionary<string, string> Materials(JsonElement json)
    {
        Dictionary<string, string> materials = new(StringComparer.Ordinal);
        if (json.TryGetProperty("materials", out JsonElement named))
        {
            foreach (JsonProperty role in named.EnumerateObject())
            {
                materials[role.Name] = role.Value.GetString()!;
            }
        }

        return materials;
    }

    private static IEnumerable<JsonElement> Each(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement list) ? list.EnumerateArray() : [];

    private static int Integer(JsonElement json, string field, int fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : fallback;

    private static double Number(JsonElement json, string field, double fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetDouble() : fallback;

    private static string? Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetString() : null;
}
