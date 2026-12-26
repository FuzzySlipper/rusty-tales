using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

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
    IReadOnlyDictionary<string, string> Spent)
{
    /// <summary>The <c>voxel_kit</c> definition that authored this piece light, for resolving its <c>when</c> guard.</summary>
    public Definition? Source { get; init; }
}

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

/// <summary>Optional default surface names carried by a named <see cref="VoxelTheme"/>.</summary>
public sealed record VoxelThemeSurfaces(string? Walls, string? Floors, string? Ceilings, string? Doors);

/// <summary>
/// A named room theme on a <see cref="VoxelKit"/>: maps standard architectural roles
/// (<c>hall</c>, <c>atrium</c>, <c>passage</c>, <c>duct</c>, <c>pillar</c>, <c>doorway</c>, <c>floor</c>, <c>ceiling</c>, ...)
/// to styles of the kit, carries room/prop matching <see cref="Tags"/> (always including <see cref="Id"/>),
/// and optionally supplies default surface names for cells wearing the theme.
/// </summary>
public sealed record VoxelTheme(
    string Id,
    string? Name,
    IReadOnlyList<string> Tags,
    VoxelThemeSurfaces Surfaces,
    IReadOnlyDictionary<string, string> Roles)
{
    /// <summary>Resolves a role name to its style ID, falling back to <c>hall</c> when <paramref name="role"/> is null.</summary>
    public string? StyleForRole(string? role, bool isSolid = false)
    {
        if (role is not null)
        {
            return Roles.GetValueOrDefault(role);
        }

        if (isSolid && Roles.TryGetValue("pillar", out string? pillar))
        {
            return pillar;
        }

        return Roles.GetValueOrDefault("hall") ?? Roles.Values.FirstOrDefault();
    }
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

    /// <summary>Named room themes mapping architectural roles to styles of this kit.</summary>
    public IReadOnlyDictionary<string, VoxelTheme> Themes { get; init; } = new Dictionary<string, VoxelTheme>(StringComparer.Ordinal);

    /// <summary>What an area's own pieces wear on a wall without a style: only what the kit names its materials.</summary>
    public required VoxelStyle Bare { get; init; }

    /// <summary>The kit of a checked definition.</summary>
    public static VoxelKit Read(Definition kit) => Kits.GetValue(kit, static definition => Parse(definition, definition.Json));

    /// <summary>Composes multiple kits of the same resolution in order; later kits override earlier entries by name.</summary>
    public static VoxelKit Compose(IReadOnlyList<VoxelKit> kits, IReadOnlyDictionary<string, VoxelStyle>? extraStyles = null)
    {
        if (kits.Count == 1 && (extraStyles is null || extraStyles.Count == 0))
        {
            return kits[0];
        }

        int resolution = kits.Count > 0 ? kits[0].Resolution : 16;
        Dictionary<string, string> bareMaterials = new(StringComparer.Ordinal);
        Dictionary<string, VoxelPiece> pieces = new(StringComparer.Ordinal);
        Dictionary<string, VoxelStyle> styles = new(StringComparer.Ordinal);
        Dictionary<string, VoxelTheme> themes = new(StringComparer.Ordinal);
        foreach (VoxelKit kit in kits)
        {
            foreach ((string role, string surface) in kit.Bare.Materials)
            {
                bareMaterials[role] = surface;
            }

            foreach ((string name, VoxelPiece piece) in kit.Pieces)
            {
                pieces[name] = piece;
            }

            foreach ((string name, VoxelStyle style) in kit.Styles)
            {
                styles[name] = style;
            }

            foreach ((string name, VoxelTheme theme) in kit.Themes)
            {
                themes[name] = theme;
            }
        }

        if (extraStyles is not null)
        {
            foreach ((string name, VoxelStyle style) in extraStyles)
            {
                styles[name] = style;
            }
        }

        return new VoxelKit
        {
            Resolution = resolution,
            Pieces = pieces,
            Styles = styles,
            Themes = themes,
            Bare = new VoxelStyle { Id = "", Materials = bareMaterials },
        };
    }

    private static VoxelKit Parse(Definition definition, JsonElement json)
    {
        int resolution = Integer(json, "resolution", 16);
        Dictionary<string, string> shared = Materials(json);
        Dictionary<string, VoxelPiece> pieces = json.GetProperty("pieces").EnumerateObject()
            .ToDictionary(piece => piece.Name, piece => ReadPiece(piece.Name, piece.Value, definition), StringComparer.Ordinal);
        Dictionary<string, VoxelStyle> styles = [];
        foreach (JsonProperty style in json.GetProperty("styles").EnumerateObject())
        {
            styles[style.Name] = ReadStyle(style.Name, style.Value, pieces, shared, resolution);
        }

        Dictionary<string, VoxelTheme> themes = new(StringComparer.Ordinal);
        if (json.TryGetProperty("themes", out JsonElement themesEl))
        {
            foreach (JsonProperty entry in themesEl.EnumerateObject())
            {
                themes[entry.Name] = ReadTheme(entry.Name, entry.Value);
            }
        }

        return new VoxelKit
        {
            Resolution = resolution,
            Pieces = pieces,
            Styles = styles,
            Themes = themes,
            Bare = new VoxelStyle { Id = "", Materials = shared },
        };
    }

    private static VoxelTheme ReadTheme(string id, JsonElement json)
    {
        List<string> tags = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        if (seen.Add(id))
        {
            tags.Add(id);
        }

        if (json.TryGetProperty("tags", out JsonElement tagsEl))
        {
            foreach (JsonElement tagEl in tagsEl.EnumerateArray())
            {
                string tag = tagEl.GetString()!;
                if (seen.Add(tag))
                {
                    tags.Add(tag);
                }
            }
        }

        VoxelThemeSurfaces surfaces = json.TryGetProperty("surfaces", out JsonElement surfEl)
            ? new VoxelThemeSurfaces(Text(surfEl, "walls"), Text(surfEl, "floors"), Text(surfEl, "ceilings"), Text(surfEl, "doors"))
            : new VoxelThemeSurfaces(null, null, null, null);
        Dictionary<string, string> roles = new(StringComparer.Ordinal);
        if (json.TryGetProperty("roles", out JsonElement rolesEl))
        {
            foreach (JsonProperty role in rolesEl.EnumerateObject())
            {
                roles[role.Name] = role.Value.GetString()!;
            }
        }

        return new VoxelTheme(id, Text(json, "name"), tags, surfaces, roles);
    }

    /// <summary>A piece from its checked rows and legend.</summary>
    public static VoxelPiece ReadPiece(string id, JsonElement json, Definition? source = null)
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
            Source = source,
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

/// <summary>
/// A checked <c>voxel_tileset</c> definition: compact grid-built 3D dungeon preset compiling into a <see cref="VoxelStyle"/>
/// (when backed by a <c>voxel_kit</c>) plus default wall/floor/ceiling/door surfaces, heights, and motion.
/// </summary>
public sealed class VoxelTileset
{
    public required Definition Definition { get; init; }

    /// <summary>Synthetic style key registered in an area's composed <see cref="VoxelKit"/> when this tileset has kit pieces.</summary>
    public string StyleId => $"__tileset:{Definition.QualifiedId}";

    public Definition? KitDefinition { get; init; }

    public required Definition SurfaceSet { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public int Resolution { get; init; }

    public double CellSize { get; init; }

    public bool HasExplicitHeight { get; init; }

    public double Height { get; init; }

    public int CeilingVoxels => Math.Max(1, (int)Math.Round(Height * Resolution / CellSize));

    public int WallThickness { get; init; }

    public double? DoorHeightMetres { get; init; }

    public int DoorHeightVoxels => DoorHeightVoxelsFor(Resolution, CellSize, CeilingVoxels);

    /// <summary>Computes door height in voxels at the effective <paramref name="resolution"/> and <paramref name="cellSize"/>.</summary>
    public int DoorHeightVoxelsFor(int resolution, double cellSize, int ceilingVoxels) =>
        DoorHeightMetres is double metres
            ? Math.Clamp((int)Math.Round(metres * resolution / Math.Max(0.001, cellSize)), 1, ceilingVoxels)
            : Math.Max(1, ceilingVoxels * 3 / 4);

    public string DoorMotion { get; init; } = "swing";

    public bool HasExplicitDoorMotion { get; init; }

    public string? WallSurface { get; init; }

    public string? FloorSurface { get; init; }

    public string? CeilingSurface { get; init; }

    public string? DoorSurface { get; init; }

    public string? JambSurface { get; init; }

    public string? InsideSurface { get; init; }

    public bool HasKitStyle { get; init; }

    /// <summary>Reads a checked <c>voxel_tileset</c> definition.</summary>
    public static VoxelTileset Read(IDefinitionLookup definitions, Definition tileset)
    {
        JsonElement json = tileset.Json;
        Definition? kitDef = definitions.TryReferenceValue(tileset, "$.kit") as Definition;
        VoxelKit? kit = kitDef is not null ? VoxelKit.Read(kitDef) : null;
        Definition surfaceSet = VoxelAreaResolver.TilesetSurfaceSetOf(definitions, tileset)!;

        int resolution = json.TryGetProperty("resolution", out JsonElement resEl) ? resEl.GetInt32() : kit?.Resolution ?? 16;
        double cellSize = json.TryGetProperty("cell_size", out JsonElement csEl) ? csEl.GetDouble() : 3.0;
        bool hasHeight = json.TryGetProperty("height", out JsonElement hEl);
        double height = hasHeight ? hEl.GetDouble() : cellSize;
        int ceilingVoxels = Math.Max(1, (int)Math.Round(height * resolution / cellSize));
        int wallThickness = json.TryGetProperty("wall_thickness", out JsonElement wtEl) ? wtEl.GetInt32() : Math.Max(1, resolution / 8);
        double? doorHeightMetres = json.TryGetProperty("door_height", out JsonElement dhEl) ? dhEl.GetDouble() : null;

        JsonElement? doorEl = json.TryGetProperty("door", out JsonElement doorJson) ? doorJson : null;
        string? explicitDoorMotion = OptionalText(json, "door_motion")
            ?? (doorEl is JsonElement d ? OptionalText(d, "motion") : null);
        string doorMotion = explicitDoorMotion ?? "swing";

        JsonElement? surfEl = json.TryGetProperty("surfaces", out JsonElement surfJson) ? surfJson : null;
        string? wallSurf = surfEl is JsonElement s1 ? OptionalText(s1, "wall") : null;
        string? floorSurf = surfEl is JsonElement s2 ? OptionalText(s2, "floor") : null;
        string? ceilSurf = surfEl is JsonElement s3 ? OptionalText(s3, "ceiling") : null;
        string? doorSurf = (doorEl is JsonElement d2 ? OptionalText(d2, "surface") : null)
            ?? (surfEl is JsonElement s4 ? OptionalText(s4, "door") : null);
        string? jambSurf = (doorEl is JsonElement d3 ? OptionalText(d3, "jamb_surface") : null)
            ?? (surfEl is JsonElement s5 ? OptionalText(s5, "jamb") : null);
        string? insideSurf = surfEl is JsonElement s6 ? OptionalText(s6, "inside") : null;

        List<string> tags = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        if (seen.Add(tileset.Id))
        {
            tags.Add(tileset.Id);
        }

        if (json.TryGetProperty("tags", out JsonElement tagsEl))
        {
            foreach (JsonElement t in tagsEl.EnumerateArray())
            {
                string tag = t.GetString()!;
                if (seen.Add(tag))
                {
                    tags.Add(tag);
                }
            }
        }

        bool hasKitStyle = kit is not null && HasAnyKitPieceField(json);

        return new VoxelTileset
        {
            Definition = tileset,
            KitDefinition = kitDef,
            SurfaceSet = surfaceSet,
            Tags = tags,
            Resolution = resolution,
            CellSize = cellSize,
            HasExplicitHeight = hasHeight,
            Height = height,
            WallThickness = wallThickness,
            DoorHeightMetres = doorHeightMetres,
            DoorMotion = doorMotion,
            HasExplicitDoorMotion = explicitDoorMotion is not null,
            WallSurface = wallSurf,
            FloorSurface = floorSurf,
            CeilingSurface = ceilSurf,
            DoorSurface = doorSurf,
            JambSurface = jambSurf,
            InsideSurface = insideSurf,
            HasKitStyle = hasKitStyle,
        };
    }

    /// <summary>Compiles this tileset's piece fields into a <see cref="VoxelStyle"/> over <paramref name="kit"/>, or null if it has no kit pieces.</summary>
    public VoxelStyle? CompileStyle(VoxelKit? kit)
    {
        if (kit is null || !HasKitStyle)
        {
            return null;
        }

        JsonElement json = Definition.Json;
        VoxelPiece? Piece(JsonElement from, string field) =>
            OptionalText(from, field) is string name && kit.Pieces.TryGetValue(name, out VoxelPiece? found) ? found : null;

        List<VoxelBand> bands = [];
        if (Piece(json, "base") is VoxelPiece basePiece)
        {
            bands.Add(new VoxelBand("base", basePiece, 0));
        }

        if (Piece(json, "top") is VoxelPiece topPiece)
        {
            bands.Add(new VoxelBand("top", topPiece, -topPiece.Height));
        }

        List<VoxelPanel> panels = [];
        foreach ((VoxelPiece piece, double weight) in ReadPieceChoices(json, "wall", kit))
        {
            panels.Add(new VoxelPanel(piece, weight, null, null));
        }

        List<VoxelTile> floorChoices = [.. ReadPieceChoices(json, "floor", kit).Select(choice => new VoxelTile(choice.Piece, choice.Weight))];
        VoxelTiles? floor = floorChoices.Count > 0
            ? new VoxelTiles(["."], new Dictionary<char, IReadOnlyList<VoxelTile>> { ['.'] = floorChoices })
            : null;

        List<VoxelTile> ceilingChoices = [.. ReadPieceChoices(json, "ceiling", kit).Select(choice => new VoxelTile(choice.Piece, choice.Weight))];
        VoxelTiles? ceiling = null;
        if (json.TryGetProperty("lamp", out JsonElement lampEl) && Piece(lampEl, "piece") is VoxelPiece lampPiece)
        {
            int every = Math.Max(1, lampEl.TryGetProperty("every", out JsonElement everyEl) ? everyEl.GetInt32() : 3);
            int mid = every / 2;
            char fill = ceilingChoices.Count > 0 ? '.' : ' ';
            List<string> rows = [];
            for (int r = 0; r < every; r++)
            {
                char[] line = new char[every];
                Array.Fill(line, fill);
                if (r == mid)
                {
                    line[mid] = 'L';
                }

                rows.Add(new string(line));
            }

            Dictionary<char, IReadOnlyList<VoxelTile>> tiles = new()
            {
                ['L'] = [new VoxelTile(lampPiece, 1)],
            };
            if (ceilingChoices.Count > 0)
            {
                tiles['.'] = ceilingChoices;
            }

            ceiling = new VoxelTiles(rows, tiles);
        }
        else if (ceilingChoices.Count > 0)
        {
            ceiling = new VoxelTiles(["."], new Dictionary<char, IReadOnlyList<VoxelTile>> { ['.'] = ceilingChoices });
        }

        VoxelPiece? doorFrame = null;
        VoxelPiece? doorLip = null;
        VoxelPiece? doorLeaf = null;
        if (json.TryGetProperty("door", out JsonElement doorEl))
        {
            doorFrame = Piece(doorEl, "frame");
            doorLip = Piece(doorEl, "lip");
            doorLeaf = Piece(doorEl, "leaf");
        }

        return new VoxelStyle
        {
            Id = StyleId,
            Materials = kit.Bare.Materials,
            Bay = json.TryGetProperty("bay", out JsonElement bayEl) ? bayEl.GetDouble() : 0,
            Rib = Piece(json, "pillar"),
            Post = Piece(json, "corner"),
            Edge = Piece(json, "edge"),
            Bands = bands,
            Panels = panels,
            PanelWidth = panels.Count > 0 ? panels[0].Piece.Width : kit.Resolution,
            DoorFrame = doorFrame,
            DoorLip = doorLip,
            DoorLeaf = doorLeaf,
            Floor = floor,
            Ceiling = ceiling,
        };
    }

    internal static bool HasAnyKitPieceField(JsonElement json) =>
        json.TryGetProperty("wall", out _)
        || json.TryGetProperty("floor", out _)
        || json.TryGetProperty("ceiling", out _)
        || json.TryGetProperty("corner", out _)
        || json.TryGetProperty("edge", out _)
        || json.TryGetProperty("pillar", out _)
        || json.TryGetProperty("base", out _)
        || json.TryGetProperty("top", out _)
        || json.TryGetProperty("lamp", out _)
        || (json.TryGetProperty("door", out JsonElement d) && (d.TryGetProperty("frame", out _) || d.TryGetProperty("leaf", out _) || d.TryGetProperty("lip", out _)));

    private static IEnumerable<(VoxelPiece Piece, double Weight)> ReadPieceChoices(JsonElement json, string field, VoxelKit kit)
    {
        if (!json.TryGetProperty(field, out JsonElement value))
        {
            yield break;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            if (kit.Pieces.TryGetValue(value.GetString()!, out VoxelPiece? single))
            {
                yield return (single, 1.0);
            }

            yield break;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                string name = item.GetProperty("piece").GetString()!;
                double weight = item.TryGetProperty("weight", out JsonElement wEl) ? wEl.GetDouble() : 1.0;
                if (kit.Pieces.TryGetValue(name, out VoxelPiece? piece))
                {
                    yield return (piece, weight);
                }
            }
        }
    }

    private static string? OptionalText(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// Resolves an area's effective <c>surface_set</c>, composed <see cref="VoxelKit"/> (across <c>kit</c>, <c>kits</c>,
/// <c>tileset</c>, <c>tilesets</c>, and per-profile <c>tileset</c>), and referenced <see cref="VoxelTileset"/> definitions.
/// </summary>
public static class VoxelAreaResolver
{
    /// <summary>The <c>surface_set</c> an area's <c>voxels</c> block draws from: explicit <c>voxels.surfaces</c>, or its <c>voxels.tileset</c>'s surface set.</summary>
    public static Definition? SurfaceSetOf(IDefinitionLookup definitions, Definition area)
    {
        if (definitions.TryReferenceValue(area, "$.voxels.surfaces") is Definition explicitSet)
        {
            return explicitSet;
        }

        if (definitions.TryReferenceValue(area, "$.voxels.tileset") is Definition tileset)
        {
            return TilesetSurfaceSetOf(definitions, tileset);
        }

        return null;
    }

    /// <summary>The <c>surface_set</c> a <c>voxel_tileset</c> draws from: explicit <c>surface_set</c>, else its <c>kit</c>'s <c>surfaces</c>.</summary>
    public static Definition? TilesetSurfaceSetOf(IDefinitionLookup definitions, Definition tileset)
    {
        if (definitions.TryReferenceValue(tileset, "$.surface_set") is Definition explicitSet)
        {
            return explicitSet;
        }

        if (definitions.TryReferenceValue(tileset, "$.kit") is Definition kit)
        {
            return definitions.TryReferenceValue(kit, "$.surfaces") as Definition;
        }

        return null;
    }

    /// <summary>All <c>voxel_tileset</c> definitions referenced anywhere in <paramref name="area"/>'s <c>voxels</c> block.</summary>
    public static List<(string Path, Definition Tileset)> TilesetsOf(IDefinitionLookup definitions, Definition area)
    {
        List<(string Path, Definition Tileset)> result = [];
        if (!area.Json.TryGetProperty("voxels", out JsonElement voxels))
        {
            return result;
        }

        if (definitions.TryReferenceValue(area, "$.voxels.tileset") is Definition defaultTs)
        {
            result.Add(("$.voxels.tileset", defaultTs));
        }

        if (voxels.TryGetProperty("tilesets", out JsonElement mapEl))
        {
            foreach (JsonProperty entry in mapEl.EnumerateObject())
            {
                string path = $"$.voxels.tilesets.{entry.Name}";
                if (definitions.TryReferenceValue(area, path) is Definition ts)
                {
                    result.Add((path, ts));
                }
            }
        }

        if (voxels.TryGetProperty("profiles", out JsonElement profilesEl))
        {
            foreach (JsonProperty profile in profilesEl.EnumerateObject())
            {
                string path = $"$.voxels.profiles.{profile.Name}.tileset";
                if (profile.Value.TryGetProperty("tileset", out _) && definitions.TryReferenceValue(area, path) is Definition ts)
                {
                    result.Add((path, ts));
                }
            }
        }

        return result;
    }

    /// <summary>All <c>voxel_kit</c> definitions contributing to <paramref name="area"/> (from <c>kit</c>, <c>kits</c>, and referenced <c>voxel_tileset</c>s).</summary>
    public static List<(string Path, Definition Kit)> KitDefinitionsOf(IDefinitionLookup definitions, Definition area, string prefix = "$.voxels")
    {
        List<(string Path, Definition Kit)> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        void Add(string path, Definition? kit)
        {
            if (kit is not null && seen.Add(kit.QualifiedId))
            {
                result.Add((path, kit));
            }
        }

        if (definitions.TryReferenceValue(area, $"{prefix}.kit") is Definition single)
        {
            Add($"{prefix}.kit", single);
        }

        if (TryNavigate(area.Json, prefix, out JsonElement voxels) && voxels.TryGetProperty("kits", out JsonElement kitsEl) && kitsEl.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < kitsEl.GetArrayLength(); i++)
            {
                string path = $"{prefix}.kits[{i}]";
                Add(path, definitions.TryReferenceValue(area, path) as Definition);
            }
        }

        if (prefix == "$.voxels")
        {
            foreach ((string tsPath, Definition ts) in TilesetsOf(definitions, area))
            {
                Add(tsPath, definitions.TryReferenceValue(ts, "$.kit") as Definition);
            }
        }
        else if (definitions.TryReferenceValue(area, $"{prefix}.tileset") is Definition genTs)
        {
            Add($"{prefix}.tileset", definitions.TryReferenceValue(genTs, "$.kit") as Definition);
        }

        return result;
    }

    /// <summary>The effective composed <see cref="VoxelKit"/> for <paramref name="area"/>, including compiled styles for any referenced <c>voxel_tileset</c>s, or null when plain.</summary>
    public static VoxelKit? EffectiveKitOf(IDefinitionLookup definitions, Definition area, string prefix = "$.voxels")
    {
        List<(string Path, Definition Kit)> kitDefs = KitDefinitionsOf(definitions, area, prefix);
        List<VoxelKit> kits = [.. kitDefs.Select(entry => VoxelKit.Read(entry.Kit))];

        Dictionary<string, VoxelStyle> tilesetStyles = new(StringComparer.Ordinal);
        if (prefix == "$.voxels")
        {
            VoxelKit? baseComposed = kits.Count > 0 ? VoxelKit.Compose(kits) : null;
            foreach ((string _, Definition tsDef) in TilesetsOf(definitions, area))
            {
                VoxelTileset ts = VoxelTileset.Read(definitions, tsDef);
                if (ts.HasKitStyle && !tilesetStyles.ContainsKey(ts.StyleId))
                {
                    VoxelKit? tsKit = ts.KitDefinition is not null ? VoxelKit.Read(ts.KitDefinition) : baseComposed;
                    if (ts.CompileStyle(tsKit) is VoxelStyle style)
                    {
                        tilesetStyles[ts.StyleId] = style;
                    }
                }
            }
        }

        if (kits.Count == 0 && tilesetStyles.Count == 0)
        {
            return null;
        }

        return VoxelKit.Compose(kits, tilesetStyles);
    }

    private static bool TryNavigate(JsonElement root, string path, out JsonElement target)
    {
        target = root;
        foreach (string part in path.Split('.').Skip(1))
        {
            if (target.ValueKind != JsonValueKind.Object || !target.TryGetProperty(part, out target))
            {
                return false;
            }
        }

        return true;
    }
}
