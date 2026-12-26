using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Generation;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// Where a flat face lies among an area's voxels (x east, y up, z south): the voxel just in front of its lower left
/// corner, and the steps right, up and out of it.
/// </summary>
public readonly record struct VoxelFace((int X, int Y, int Z) Corner, (int X, int Y, int Z) Right, (int X, int Y, int Z) Up, (int X, int Y, int Z) Out)
{
    public (int X, int Y, int Z) At(int right, int up, int outward) => (
        Corner.X + (right * Right.X) + (up * Up.X) + (outward * Out.X),
        Corner.Y + (right * Right.Y) + (up * Up.Y) + (outward * Out.Y),
        Corner.Z + (right * Right.Z) + (up * Up.Z) + (outward * Out.Z));
}

/// <summary>A way through a wall: its columns from the wall's left end, and how high it is open.</summary>
public readonly record struct VoxelWay(int From, int To, int Head, bool IsDoor);

/// <summary>
/// A straight stretch of wall as a room sees it, from one corner to the next, with the ways through it. Lengths and
/// heights are in the kit's voxels, from its left end and the lowest floor along it.
/// </summary>
public sealed class VoxelWall
{
    /// <summary>The side of its cells it stands on, and its leftmost cell seen from the room.</summary>
    public required Facing Side { get; init; }

    public required int X { get; init; }

    public required int Y { get; init; }

    public required int Cells { get; init; }

    public required VoxelFace Face { get; init; }

    /// <summary>The area's voxels from its first cell's left side to its left end, negative where a post carries it on.</summary>
    public required int Start { get; init; }

    public required int Length { get; init; }

    public required int Height { get; init; }

    /// <summary>The rules that dress it, or null for a plain wall.</summary>
    public VoxelStyle? Style { get; init; }

    /// <summary>The surface it wears by itself.</summary>
    public required string Own { get; init; }

    public required IReadOnlyList<VoxelWay> Ways { get; init; }

    /// <summary>Whether the room goes on round its end, so that what stands out of it turns the corner.</summary>
    public bool TurnsLeft { get; init; }

    public bool TurnsRight { get; init; }

    /// <summary>Whether another wall meets it at its end.</summary>
    public bool MeetsLeft { get; init; }

    public bool MeetsRight { get; init; }

    /// <summary>
    /// Whether it is the end of a wall that stops in a room, as wide as that wall is thick: its cell and side are that
    /// wall's, and only the bands and edges of a style go on it.
    /// </summary>
    public bool IsEnd { get; init; }

    /// <summary>For each of its cells, how many of the area's voxels may be cut out of it there.</summary>
    public required IReadOnlyList<int> Backing { get; init; }

    /// <summary>For each of its cells, how many of the area's voxels its floor lies above the wall's lowest.</summary>
    public required IReadOnlyList<int> Footing { get; init; }

    /// <summary>The cell that a column of the wall lies in, counted from the left.</summary>
    public int CellAt(int column, int scale, int resolution) => Math.Clamp(((column * scale) + Start) / resolution, 0, Cells - 1);

    /// <summary>The map's cell at a place along the wall.</summary>
    public (int X, int Y) CellOf(int index)
    {
        (int dx, int dy) = Facings.Step(Facings.Turn(Side, 1));
        return (X + (index * dx), Y + (index * dy));
    }
}

/// <summary>One piece laid on a face: which columns and rows of the face it covers, in the kit's voxels.</summary>
public sealed record VoxelLaid(VoxelPiece Piece, VoxelStyle Style, string Own, VoxelFace Face, int Left, int Low, int Width, int Height)
{
    /// <summary>The wall it is on; null for a piece on a floor or a ceiling.</summary>
    public VoxelWall? Wall { get; init; }

    /// <summary>Whether its columns run from the right.</summary>
    public bool Mirrored { get; init; }

    /// <summary>Whether what stands out of the wall goes on round the wall's end.</summary>
    public bool TurnsLeft { get; init; }

    public bool TurnsRight { get; init; }

    /// <summary>Whether it stops at the ways through its wall.</summary>
    public bool StopsAtWays { get; init; }

    /// <summary>The placed piece's name, for one an area places by hand.</summary>
    public string? Id { get; init; }

    /// <summary>The surface a material of the piece shows here.</summary>
    public string Surface(string material) => Style.Surface(material, Own);
}

/// <summary>
/// A light that a laid piece gives, by a name of its own in its area: the point it shines from in the area's voxels, the
/// way it shines, the voxel it goes out with, for one on a wall the cell and side that wall stands on, and the columns of
/// the laid piece that are its own.
/// </summary>
public sealed record VoxelLamp(
    string Id,
    VoxelPieceLight Light,
    (double X, double Y, double Z) From,
    (double X, double Y, double Z) Aim,
    (int X, int Y, int Z) Voxel,
    (int X, int Y, Facing Side)? Wall,
    VoxelLaid Laid,
    int First,
    int Width);

/// <summary>
/// Which of a kit's pieces go where in an area: the rules of each cell's style, applied to every stretch of wall and to
/// each room's floor and ceiling. It depends only on the area's data and name, so a place looks the same each time.
/// </summary>
public sealed class VoxelDressing
{
    /// <summary>An area's dressing over the map of <paramref name="Map"/>, as written and as play last had it.</summary>
    private sealed record Kept(string KitKey, Definition Map, VoxelDressing Written, IReadOnlyDictionary<string, string?> Shown, VoxelDressing Now);

    private static readonly ConditionalWeakTable<Definition, Kept> Dressings = [];

    // Different questions about one place draw different numbers.
    private const int InsertCount = 1, InsertPlace = 2, InsertField = 3, PanelChoice = 4, FloorTile = 5, CeilingTile = 6;

    private readonly AreaVoxels _voxels;
    private readonly AreaMap _map;
    private readonly bool _sky;
    private readonly ulong _seed;
    private readonly VoxelKit _kit;
    private readonly IReadOnlySet<(int X, int Y, Facing Side)> _mounted;
    private readonly int _kitResolution;
    private readonly List<VoxelWall> _walls = [];
    private readonly List<VoxelLaid> _laid = [];
    private readonly Dictionary<VoxelWall, List<Place>> _kept = [];

    private VoxelDressing(AreaVoxels voxels, AreaMap map, VoxelKit kit, bool sky, ulong seed, IReadOnlySet<(int X, int Y, Facing Side)> mounted)
    {
        _kit = kit;
        _mounted = mounted;
        _voxels = voxels;
        _map = map;
        _sky = sky;
        _seed = seed;
        _kitResolution = kit.Resolution;
        Scale = voxels.Resolution / kit.Resolution;
    }

    /// <summary>The area's voxels across one of the kit's.</summary>
    public int Scale { get; }

    /// <summary>What it dresses.</summary>
    public AreaVoxels Voxels => _voxels;

    /// <summary>
    /// Whether an edge of the party's <paramref name="map"/> is no longer what the area's data wrote: a found secret, an
    /// opened passage. Such a wall stays plain. A door that merely stands open is as written.
    /// </summary>
    public static bool IsChanged(AreaMap map, AreaMap written, int x, int y, Facing side)
    {
        Edge now = map.EdgeOf(x, y, side);
        Edge was = written.EdgeOf(x, y, side);
        return now != was && !(was == Edge.Door && now == Edge.Open);
    }

    public IReadOnlyList<VoxelWall> Walls => _walls;

    /// <summary>Every piece in the order they are laid, later ones over earlier ones.</summary>
    public IReadOnlyList<VoxelLaid> Laid => _laid;

    /// <summary>The lights the laid pieces give.</summary>
    public IReadOnlyList<VoxelLamp> Lamps { get; private set; } = [];

    /// <summary>How many of its own voxels the kit's proudest piece stands out.</summary>
    public int Proudest => _kit.Pieces.Values.Select(piece => piece.Proud).DefaultIfEmpty().Max();

    /// <summary>How many of the area's voxels the kit's deepest cut goes in, whichever of its pieces a wall shows.</summary>
    public int Deepest => _kit.Pieces.Values.Select(piece => piece.Deep).DefaultIfEmpty().Max() * Scale;

    /// <summary>The dressing of an area by the kit its <c>voxels</c> block names, as the area is written; null when it names none.</summary>
    public static VoxelDressing? Read(RuleSet rules, Definition area) => Read(rules, area, area, AsWritten);

    /// <summary>The same as play has it by now: over the map the area is played on, its own pieces showing what scripts had them show.</summary>
    public static VoxelDressing? Read(RuleSet rules, CampaignState state, Definition area) =>
        Read(rules, area, AreaPresentation.EffectiveMapSource(rules, state, area), state.Features.VoxelPieces.GetValueOrDefault(area.QualifiedId) ?? AsWritten);

    private static VoxelDressing? Read(RuleSet rules, Definition area, Definition mapOf, Dictionary<string, string?> shown)
    {
        VoxelKit? kit = VoxelAreaResolver.EffectiveKitOf(rules, area);
        if (kit is null)
        {
            return null;
        }

        string kitKey = string.Join(
            '|',
            VoxelAreaResolver.KitDefinitionsOf(rules, area).Select(k => k.Kit.QualifiedId)
                .Concat(VoxelAreaResolver.TilesetsOf(rules, area).Select(t => t.Tileset.QualifiedId)));
        if (!Dressings.TryGetValue(area, out Kept? kept) || kept.KitKey != kitKey || kept.Map != mapOf)
        {
            AreaMap map = AutoTiler.MapOf(rules, mapOf);
            AreaVoxels voxels = AreaVoxels.Read(rules, area, map.Width, map.Height);
            VoxelDressing written = Of(voxels, map, kit, area.Json.TryGetProperty("sky", out _), area.QualifiedId, Mounted(area));
            kept = new Kept(kitKey, mapOf, written, AsWritten, written);
            Dressings.AddOrUpdate(area, kept);
        }

        if (kept.Shown.Count != shown.Count || kept.Shown.Any(piece => !shown.TryGetValue(piece.Key, out string? now) || now != piece.Value))
        {
            kept = kept with { Shown = new Dictionary<string, string?>(shown), Now = shown.Count == 0 ? kept.Written : kept.Written.With(shown) };
            Dressings.AddOrUpdate(area, kept);
        }

        return kept.Now;
    }

    private static readonly Dictionary<string, string?> AsWritten = [];

    /// <summary>The same dressing with the pieces placed by hand showing what <paramref name="shown"/> says.</summary>
    private VoxelDressing With(IReadOnlyDictionary<string, string?> shown)
    {
        VoxelDressing changed = new(_voxels, _map, _kit, _sky, _seed, _mounted);
        changed._walls.AddRange(_walls);
        changed._laid.AddRange(_laid.Where(laid => laid.Id is null));
        changed.LayPlaced(shown);
        return changed;
    }

    /// <summary>The pieces only one of two dressings has, or null when <paramref name="before"/> is of another layout.</summary>
    public IReadOnlyList<VoxelLaid>? ChangesSince(VoxelDressing before)
    {
        if (!ReferenceEquals(_kit, before._kit) || !ReferenceEquals(_map, before._map) || !ReferenceEquals(_voxels, before._voxels))
        {
            return null;
        }

        HashSet<VoxelLaid> placed = [.. _laid.Where(laid => laid.Id is not null)];
        placed.SymmetricExceptWith(before._laid.Where(laid => laid.Id is not null));
        return [.. placed];
    }

    /// <summary>The walls an area's lights and things to use hang on.</summary>
    private static HashSet<(int X, int Y, Facing Side)> Mounted(Definition area)
    {
        HashSet<(int X, int Y, Facing Side)> mounted = [];
        void Take(JsonElement list)
        {
            foreach (JsonElement entry in list.EnumerateArray())
            {
                if (entry.TryGetProperty("wall_mount", out JsonElement mount) && Facings.TryParse(mount.GetProperty("face").GetString()!, out Facing side))
                {
                    mounted.Add((mount.GetProperty("at")[0].GetInt32(), mount.GetProperty("at")[1].GetInt32(), side));
                }
            }
        }

        if (area.Json.TryGetProperty("interactables", out JsonElement things))
        {
            Take(things);
        }

        if (area.Json.TryGetProperty("lights", out JsonElement lights))
        {
            Take(lights);
        }

        if (area.Json.TryGetProperty("place_mesh", out JsonElement placed) && placed.TryGetProperty("lights", out JsonElement placedLights))
        {
            Take(placedLights);
        }

        return mounted;
    }

    /// <summary>
    /// Dresses <paramref name="voxels"/> over <paramref name="map"/>, the map as written: a secret door is dressed as the
    /// wall it passes for. <paramref name="area"/> names the area, which decides what chance decides. No insert goes where
    /// something is <paramref name="mounted"/> on a wall.
    /// </summary>
    public static VoxelDressing Of(AreaVoxels voxels, AreaMap map, VoxelKit kit, bool sky, string area, IReadOnlySet<(int X, int Y, Facing Side)>? mounted = null)
    {
        VoxelDressing dressing = new(voxels, map, kit, sky, SeedOf(area), mounted ?? new HashSet<(int X, int Y, Facing Side)>());
        dressing.DressRooms();
        foreach (Facing side in Enum.GetValues<Facing>())
        {
            dressing.FindWalls(side);
        }

        dressing.FindEnds();
        dressing.KeepPlaces();
        foreach (VoxelWall wall in dressing._walls)
        {
            if (wall.Style is not null)
            {
                dressing.Dress(wall, wall.Style);
            }
        }

        dressing.LayPlaced(AsWritten);
        return dressing;
    }

    private static ulong SeedOf(string text)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in text)
        {
            hash = unchecked((hash ^ c) * 1099511628211UL);
        }

        return hash;
    }

    /// <summary>A number from 0 up to 1 that belongs to one question about one place of a wall.</summary>
    private double Chance(VoxelWall wall, int question, int a = 0, int b = 0)
    {
        ulong place = GenRandom.Hash(_seed, wall.X, wall.Y, (int)wall.Side);
        return GenRandom.Hash(place, a, b, question) / (double)ulong.MaxValue;
    }

    // ---- walls ----

    /// <summary>One cell's side of a wall: a wall, or a way through it <paramref name="Head"/> voxels above the area's base.</summary>
    private readonly record struct Side(int X, int Y, int? Head, int Floor, int Ceiling, VoxelStyle? Style, string Own, int Backing)
    {
        public bool IsWay => Head is not null;

        /// <summary>Whether the way is a door, with a jamb on either side in its own cell.</summary>
        public bool IsDoor { get; init; }

        /// <summary>Whether a wall stands here, its face the wall's thickness into the cell. Over an open way it ends at the cell's edge.</summary>
        public bool Stands => Head is null || IsDoor;
    }

    private bool InMap(int x, int y) => x >= 0 && y >= 0 && x < _map.Width && y < _map.Height;

    private bool Closed(int x, int y, Facing facing) => _map.EdgeOf(x, y, facing) != Edge.Open;

    private static bool Dressable(VoxelProfile cell) => cell.Shape is VoxelShape.Open or VoxelShape.Slope;

    private VoxelStyle? StyleOf(VoxelProfile cell) => cell.Style is string style ? _kit.Styles[style] : null;

    /// <summary>What a room's cell has on one of its sides, or null where the room goes on.</summary>
    private Side? SideAt(int x, int y, Facing facing)
    {
        if (!InMap(x, y) || !Dressable(_voxels.At(x, y)))
        {
            return null;
        }

        VoxelProfile cell = _voxels.At(x, y);
        int resolution = _voxels.Resolution;
        int thickness = _voxels.WallThickness;
        (int nx, int ny) = _map.StepFrom(x, y, facing);
        VoxelProfile? beyond = InMap(nx, ny) ? _voxels.At(nx, ny) : null;
        // Half the rock behind a wall may go, so that one cut from its other side doesn't meet it.
        int rock = thickness + (resolution / 2) - 1;
        int thin = Math.Max(0, thickness - 1);
        Edge edge = _map.EdgeOf(x, y, facing);
        VoxelStyle? style = StyleOf(cell);
        if (edge == Edge.Door)
        {
            return new Side(x, y, Math.Min(cell.Floor + _voxels.DoorHeight, cell.Ceiling), cell.Floor, cell.Ceiling, style, cell.WallSurface, thin) { IsDoor = true };
        }

        if (edge != Edge.Open)
        {
            // Past the map's border there is no rock to cut into.
            return beyond is not { Shape: VoxelShape.Solid } ? new Side(x, y, null, cell.Floor, cell.Ceiling, style, cell.WallSurface, thin)
                : beyond.Style is not null ? new Side(x, y, null, cell.Floor, cell.Ceiling, StyleOf(beyond), beyond.WallSurface, rock)
                : new Side(x, y, null, cell.Floor, cell.Ceiling, style, cell.WallSurface, rock);
        }

        return beyond is not null && !_voxels.IsSkyAt(nx, ny, _sky) && Dressable(beyond) && beyond.Ceiling < cell.Ceiling
            ? new Side(x, y, beyond.Ceiling, cell.Floor, cell.Ceiling, style, cell.WallSurface, rock)
            : null;
    }

    /// <summary>Every stretch of wall on one side of its cells, each from the left as the room sees it.</summary>
    private void FindWalls(Facing facing)
    {
        (int dx, int dy) = Facings.Step(Facings.Turn(facing, 1));
        bool alongX = dx != 0;
        int lines = alongX ? _map.Height : _map.Width;
        int places = alongX ? _map.Width : _map.Height;
        List<Side> run = [];
        for (int line = 0; line < lines; line++)
        {
            for (int i = 0; i <= places; i++)
            {
                int place = dx + dy > 0 ? i : places - 1 - i;
                Side? side = i == places ? null : SideAt(alongX ? place : line, alongX ? line : place, facing);
                if (run.Count > 0 && (side is not Side next || !GoesOn(run, next, facing)))
                {
                    AddRun(run, facing);
                    run.Clear();
                }

                if (side is Side found)
                {
                    run.Add(found);
                }
            }
        }
    }

    private bool GoesOn(List<Side> run, Side next, Facing facing)
    {
        Side last = run[^1];
        if (Closed(last.X, last.Y, Facings.Turn(facing, 1)) || next.Ceiling != last.Ceiling)
        {
            return false;
        }

        int low = Math.Min(next.Floor, run.Min(side => side.Floor));
        int high = Math.Max(next.Floor, run.Max(side => side.Floor));
        if (high - low > _voxels.Resolution / 4)
        {
            return false;
        }

        // A way through wears what the wall beside it does.
        return next.IsWay || run.TrueForAll(side => side.IsWay || (side.Style == next.Style && side.Own == next.Own));
    }

    /// <summary>Adds a run of wall. Open ways at an end of it where no other wall meets it are a wall of their own, above them alone.</summary>
    private void AddRun(List<Side> run, Facing facing)
    {
        int first = run.FindIndex(side => side.Stands);
        if (first < 0)
        {
            AddWall(run, facing, afterWall: false, beforeWall: false);
            return;
        }

        int last = run.FindLastIndex(side => side.Stands);
        bool meetsLeft = Closed(run[0].X, run[0].Y, Facings.Turn(facing, -1));
        bool meetsRight = Closed(run[^1].X, run[^1].Y, Facings.Turn(facing, 1));
        int from = meetsLeft ? 0 : first;
        int to = meetsRight ? run.Count : last + 1;
        if (from > 0)
        {
            AddWall(run[..from], facing, afterWall: false, beforeWall: true);
        }

        AddWall(run[from..to], facing, afterWall: false, beforeWall: false);
        if (to < run.Count)
        {
            AddWall(run[to..], facing, afterWall: true, beforeWall: false);
        }
    }

    private void AddWall(List<Side> run, Facing facing, bool afterWall, bool beforeWall)
    {
        int resolution = _voxels.Resolution;
        int thickness = _voxels.WallThickness;
        bool standing = run.Exists(side => side.Stands);
        int plane = standing ? thickness : 0;
        (Side left, Side right) = (run[0], run[^1]);
        (Facing toLeft, Facing toRight) = (Facings.Turn(facing, -1), Facings.Turn(facing, 1));
        bool meetsLeft = Closed(left.X, left.Y, toLeft);
        bool meetsRight = Closed(right.X, right.Y, toRight);
        bool turnsLeft = !meetsLeft && !afterWall && !GoesOnBeside(left, toLeft, facing, standing);
        bool turnsRight = !meetsRight && !beforeWall && !GoesOnBeside(right, toRight, facing, standing);
        // Another wall's face stands its thickness in; a wall that ends in the room carries on by its post.
        int start = meetsLeft || afterWall ? thickness : turnsLeft ? -plane : 0;
        int end = (run.Count * resolution) + (meetsRight || beforeWall ? -thickness : turnsRight ? plane : 0);
        int floor = run.Min(side => side.Floor);
        Side model = run.Find(side => !side.IsWay) is { Own: not null } wall ? wall : left;
        _walls.Add(new VoxelWall
        {
            Side = facing,
            X = left.X,
            Y = left.Y,
            Cells = run.Count,
            Face = FaceOf(left.X, left.Y, facing, start, floor, plane),
            Start = start,
            Length = (end - start) / Scale,
            Height = (left.Ceiling - floor) / Scale,
            Style = model.Style,
            Own = model.Own,
            Ways = WaysOf(run, start, end, floor),
            TurnsLeft = turnsLeft,
            TurnsRight = turnsRight,
            MeetsLeft = meetsLeft,
            MeetsRight = meetsRight,
            Backing = [.. run.Select(side => side.Backing)],
            Footing = [.. run.Select(side => side.Floor - floor)],
        });
    }

    /// <summary>The ends of the walls that stop in a room.</summary>
    private void FindEnds()
    {
        for (int y = 1; y < _map.Height; y++)
        {
            for (int x = 1; x < _map.Width; x++)
            {
                // The edges that meet at the cell's first corner, each from a cell it is a side of.
                (int X, int Y, Facing Side, Facing Goes)[] edges = [(x, y - 1, Facing.West, Facing.North), (x, y, Facing.West, Facing.South), (x - 1, y, Facing.North, Facing.West), (x, y, Facing.North, Facing.East)];
                (int X, int Y, Facing Side, Facing Goes)[] closed = [.. edges.Where(edge => Closed(edge.X, edge.Y, edge.Side))];
                if (closed.Length == 1 && _map.EdgeOf(closed[0].X, closed[0].Y, closed[0].Side) != Edge.Door)
                {
                    AddEnd(x, y, closed[0].X, closed[0].Y, closed[0].Side, closed[0].Goes);
                }
            }
        }
    }

    /// <summary>Adds the end that a wall going <paramref name="goes"/> from the first corner of cell (x, y) has there.</summary>
    private void AddEnd(int x, int y, int wallX, int wallY, Facing side, Facing goes)
    {
        // The two cells the end is seen from, the right one first.
        ((int X, int Y) right, (int X, int Y) left) = goes switch
        {
            Facing.North => ((x, y), (x - 1, y)),
            Facing.South => ((x - 1, y - 1), (x, y - 1)),
            Facing.West => ((x, y - 1), (x, y)),
            _ => ((x - 1, y), (x - 1, y - 1)),
        };
        (VoxelProfile near, VoxelProfile other) = (_voxels.At(right.X, right.Y), _voxels.At(left.X, left.Y));
        if (!Dressable(near) || !Dressable(other))
        {
            return;
        }

        int thickness = _voxels.WallThickness;
        int floor = Math.Min(near.Floor, other.Floor);
        _walls.Add(new VoxelWall
        {
            Side = side,
            X = wallX,
            Y = wallY,
            Cells = 1,
            Face = FaceOf(right.X, right.Y, goes, -thickness, floor, thickness),
            Start = -thickness,
            Length = 2 * thickness / Scale,
            Height = (Math.Min(near.Ceiling, other.Ceiling) - floor) / Scale,
            Style = StyleOf(near),
            Own = near.WallSurface,
            Ways = [],
            TurnsLeft = true,
            TurnsRight = true,
            IsEnd = true,
            Backing = [Math.Max(0, thickness - 1)],
            Footing = [0],
        });
    }

    /// <summary>Whether the next cell along carries the wall on, though with another height or style.</summary>
    private bool GoesOnBeside(Side end, Facing toward, Facing facing, bool standing)
    {
        (int x, int y) = _map.StepFrom(end.X, end.Y, toward);
        return SideAt(x, y, facing) is Side beside && (!standing || beside.Stands);
    }

    private VoxelFace FaceOf(int x, int y, Facing facing, int start, int floor, int plane)
    {
        int r = _voxels.Resolution;
        (int X, int Y, int Z) up = (0, 1, 0);
        return facing switch
        {
            Facing.North => new VoxelFace(((x * r) + start, floor, (y * r) + plane), (1, 0, 0), up, (0, 0, 1)),
            Facing.South => new VoxelFace((((x + 1) * r) - 1 - start, floor, ((y + 1) * r) - 1 - plane), (-1, 0, 0), up, (0, 0, -1)),
            Facing.West => new VoxelFace(((x * r) + plane, floor, ((y + 1) * r) - 1 - start), (0, 0, -1), up, (1, 0, 0)),
            _ => new VoxelFace((((x + 1) * r) - 1 - plane, floor, (y * r) + start), (0, 0, 1), up, (-1, 0, 0)),
        };
    }

    /// <summary>The ways through a wall between the posts beside them, neighbouring open cells of one height as one.</summary>
    private List<VoxelWay> WaysOf(List<Side> run, int start, int end, int floor)
    {
        List<VoxelWay> ways = [];
        int resolution = _voxels.Resolution;
        int thickness = _voxels.WallThickness;
        for (int i = 0; i < run.Count; i++)
        {
            if (run[i].Head is not int head)
            {
                continue;
            }

            int first = i;
            while (!run[first].IsDoor && i + 1 < run.Count && run[i + 1].Head == head && !run[i + 1].IsDoor)
            {
                i++;
            }

            bool postBefore = run[first].IsDoor || (first > 0 && run[first - 1].Stands);
            bool postAfter = run[first].IsDoor || (i + 1 < run.Count && run[i + 1].Stands);
            int from = Math.Max(start, (first * resolution) + (postBefore ? thickness : 0));
            int to = Math.Min(end, ((i + 1) * resolution) - (postAfter ? thickness : 0));
            ways.Add(new VoxelWay((from - start) / Scale, (to - start + Scale - 1) / Scale, (head - floor) / Scale, run[first].IsDoor));
        }

        return ways;
    }

    /// <summary>The space between two bands, or between one and the floor or ceiling.</summary>
    private readonly record struct Field(int Low, int High, string? Over, string? Under)
    {
        public int Height => High - Low;
    }

    /// <summary>One bay's part of a field, where panels go and at most one insert.</summary>
    private readonly record struct Place(int From, int To, Field Field)
    {
        public int Width => To - From;

        public bool Meets(Place other) =>
            From < other.To && other.From < To && Field.Low < other.Field.High && other.Field.Low < Field.High;
    }

    private void Dress(VoxelWall wall, VoxelStyle style)
    {
        List<(VoxelBand Band, int Low)> bands = [];
        foreach (VoxelBand band in style.Bands)
        {
            int low = band.At < 0 ? wall.Height + band.At : band.At;
            int high = low + band.Piece.Height;
            if (low >= 0 && high <= wall.Height && !bands.Exists(other => low < other.Low + other.Band.Piece.Height && high > other.Low))
            {
                bands.Add((band, low));
            }
        }

        bands.Sort((a, b) => a.Low.CompareTo(b.Low));
        List<Field> fields = [];
        int from = 0;
        string? below = null;
        foreach ((VoxelBand band, int low) in bands)
        {
            if (low > from)
            {
                fields.Add(new Field(from, low, below, band.Id));
            }

            from = low + band.Piece.Height;
            below = band.Id;
        }

        if (from < wall.Height)
        {
            fields.Add(new Field(from, wall.Height, below, null));
        }

        // A band that didn't fit here bounds nothing: what belongs over or under it goes wherever there is room.
        HashSet<string> missing = [.. style.Bands.Select(band => band.Id).Except(bands.Select(band => band.Band.Id))];
        bool Belongs(Field field, string? over, string? under) =>
            (over is null || over == field.Over || missing.Contains(over)) && (under is null || under == field.Under || missing.Contains(under));

        List<VoxelLaid> frames = Frames(wall, style);
        // A way without a frame has a lip along its head, and what hangs over the way begins above that.
        int LipOver(VoxelWay way) => style.DoorLip is not VoxelPiece lip || frames.Exists(frame => frame.Left <= way.From && frame.Left + frame.Width >= way.To)
            ? 0
            : Math.Min(lip.Height, wall.Height - way.Head);
        List<(int From, int To, int Head)> gone = [.. wall.Ways.Select(way => (way.From, way.To, way.Head + LipOver(way)))];
        gone.AddRange(frames.Select(frame => (frame.Left, frame.Left + frame.Width, frame.Height)));
        (List<Place> places, List<int> ribs, int solid) = wall.IsEnd ? ([], [], 0) : PlacesOn(wall, style, fields, gone);
        foreach (Place place in places)
        {
            LayPanels(wall, style, place, Belongs);
        }

        LayInserts(wall, style, places, solid, Belongs);
        foreach ((VoxelBand band, int low) in bands)
        {
            _laid.Add(On(wall, band.Piece, 0, low, wall.Length, band.Piece.Height) with
            {
                TurnsLeft = wall.TurnsLeft,
                TurnsRight = wall.TurnsRight,
                StopsAtWays = true,
            });
        }

        if (style.Rib is VoxelPiece rib && rib.Fits(rib.Width, wall.Height))
        {
            List<Place> kept = _kept.GetValueOrDefault(wall) ?? [];
            foreach (int left in ribs.Select(middle => middle - (rib.Width / 2)))
            {
                if (!kept.Exists(place => place.From < left + rib.Width && left < place.To))
                {
                    _laid.Add(On(wall, rib, left, 0, rib.Width, wall.Height));
                }
            }
        }

        bool OpenAt(int column) => wall.Ways.Any(way => column >= way.From && column < way.To);
        void AtEnds(VoxelPiece? piece, bool left, bool right, bool turns)
        {
            if (piece is null || !piece.Fits(piece.Width, wall.Height) || piece.Width > wall.Length)
            {
                return;
            }

            if (left && !OpenAt(0))
            {
                _laid.Add(On(wall, piece, 0, 0, piece.Width, wall.Height) with { TurnsLeft = turns });
            }

            if (right && !OpenAt(wall.Length - 1))
            {
                _laid.Add(On(wall, piece, wall.Length - piece.Width, 0, piece.Width, wall.Height) with { Mirrored = true, TurnsRight = turns });
            }
        }

        AtEnds(style.Post, wall.MeetsLeft, wall.MeetsRight, turns: false);
        AtEnds(style.Edge, wall.TurnsLeft, wall.TurnsRight, turns: true);
        foreach (VoxelWay way in wall.Ways)
        {
            if (LipOver(way) is int high and > 0)
            {
                _laid.Add(On(wall, style.DoorLip!, way.From, way.Head, way.To - way.From, high) with
                {
                    TurnsLeft = wall.TurnsLeft && way.From == 0,
                    TurnsRight = wall.TurnsRight && way.To == wall.Length,
                });
            }
        }

        _laid.AddRange(frames);
    }

    /// <summary>The leaf that the door on an edge has, by the style of the cell on either side of it; null for a flat door.</summary>
    public (VoxelPiece Piece, VoxelStyle Style)? LeafAt(AreaEdge edge)
    {
        (int X, int Y)[] sides = [(edge.X, edge.Y), _map.StepFrom(edge.X, edge.Y, edge.Facing)];
        foreach ((int x, int y) in sides)
        {
            if (InMap(x, y) && StyleOf(_voxels.At(x, y)) is { DoorLeaf: VoxelPiece leaf } style)
            {
                return (leaf, style);
            }
        }

        return null;
    }

    private VoxelLaid On(VoxelWall wall, VoxelPiece piece, int left, int low, int width, int height) =>
        new(piece, wall.Style ?? _kit.Bare, wall.Own, wall.Face, left, low, width, height) { Wall = wall };

    /// <summary>The frames about the ways that have wall on both sides for them.</summary>
    private List<VoxelLaid> Frames(VoxelWall wall, VoxelStyle style)
    {
        List<VoxelLaid> frames = [];
        if (style.DoorFrame is not VoxelPiece frame)
        {
            return frames;
        }

        int taken = 0;
        for (int i = 0; i < wall.Ways.Count; i++)
        {
            VoxelWay way = wall.Ways[i];
            int left = way.From - frame.Columns.First;
            int width = way.To - way.From + frame.Width - frame.Columns.Count;
            int height = way.Head + frame.Height - frame.Rows.First - frame.Rows.Count;
            int free = i + 1 < wall.Ways.Count ? wall.Ways[i + 1].From : wall.Length;
            if (left >= taken && left + width <= free && height <= wall.Height)
            {
                frames.Add(On(wall, frame, left, 0, width, height));
                taken = left + width;
            }
            else
            {
                taken = way.To;
            }
        }

        return frames;
    }

    /// <summary>
    /// Cuts the wall between its ways into bays, and each bay's fields into places. What of a field is left over a way or
    /// its frame is a place too. Also the columns the ribs stand on, and how many columns of the wall are solid.
    /// </summary>
    private (List<Place> Places, List<int> Ribs, int Solid) PlacesOn(VoxelWall wall, VoxelStyle style, List<Field> fields, List<(int From, int To, int Head)> gone)
    {
        List<Place> places = [];
        List<int> ribs = [];
        int solid = 0;
        List<(int From, int To, int Head)> spans = [];
        foreach ((int from, int to, int head) in gone.OrderBy(span => span.From).ThenByDescending(span => span.To))
        {
            if (spans.Count > 0 && from < spans[^1].To)
            {
                // A way lies inside its own frame.
                spans[^1] = (spans[^1].From, Math.Max(spans[^1].To, to), Math.Max(spans[^1].Head, head));
            }
            else
            {
                spans.Add((from, to, head));
            }
        }

        int ribWide = style.Rib?.Width ?? 0;
        void Part(int from, int to)
        {
            int wide = to - from;
            if (wide <= 0)
            {
                return;
            }

            solid += wide;
            int bays = style.Bay > 0 ? Math.Max(1, (int)Math.Round(wide / (style.Bay * _kitResolution))) : 1;
            for (int bay = 0; bay < bays; bay++)
            {
                int left = from + (wide * bay / bays);
                int right = from + (wide * (bay + 1) / bays);
                if (bay > 0)
                {
                    ribs.Add(left);
                    left += ribWide - (ribWide / 2);
                }

                right -= bay < bays - 1 ? ribWide / 2 : 0;
                foreach (Field field in fields)
                {
                    places.Add(new Place(left, right, field));
                }
            }
        }

        int at = 0;
        foreach ((int from, int to, int head) in spans)
        {
            Part(at, from);
            foreach (Field field in fields.Where(field => field.High > head))
            {
                places.Add(new Place(from, to, field with { Low = Math.Max(field.Low, head) }));
            }

            at = to;
        }

        Part(at, wall.Length);
        return (places, ribs, solid);
    }

    /// <summary>Whether something hangs on the wall over these columns.</summary>
    private bool IsMounted(VoxelWall wall, int left, int width)
    {
        if (_mounted.Count == 0)
        {
            return false;
        }

        int last = wall.CellAt(left + width - 1, Scale, _voxels.Resolution);
        for (int cell = wall.CellAt(left, Scale, _voxels.Resolution); cell <= last; cell++)
        {
            (int x, int y) = wall.CellOf(cell);
            if (_mounted.Contains((x, y, wall.Side)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a wall is thick enough behind these columns for a piece to be cut into it.</summary>
    private bool Holds(VoxelWall wall, VoxelPiece piece, int left, int width)
    {
        int first = wall.CellAt(left, Scale, _voxels.Resolution);
        int last = wall.CellAt(left + width - 1, Scale, _voxels.Resolution);
        for (int cell = first; cell <= last; cell++)
        {
            if (piece.Cut * Scale > wall.Backing[cell])
            {
                return false;
            }
        }

        return true;
    }

    private void LayPanels(VoxelWall wall, VoxelStyle style, Place place, Func<Field, string?, string?, bool> belongs)
    {
        if (style.Panels.Count == 0 || place.Width <= 0)
        {
            return;
        }

        int count = Math.Max(1, (int)Math.Round(place.Width / (double)style.PanelWidth));
        for (int i = 0; i < count; i++)
        {
            int left = place.From + (place.Width * i / count);
            int width = place.From + (place.Width * (i + 1) / count) - left;
            List<VoxelPanel> fitting =
            [
                .. style.Panels.Where(panel => belongs(place.Field, panel.Over, panel.Under)
                    && panel.Piece.Fits(width, place.Field.Height)
                    && Holds(wall, panel.Piece, left, width)),
            ];
            double pick = Chance(wall, PanelChoice, left, place.Field.Low) * fitting.Sum(panel => panel.Weight);
            foreach (VoxelPanel panel in fitting)
            {
                pick -= panel.Weight;
                if (pick < 0)
                {
                    _laid.Add(On(wall, panel.Piece, left, place.Field.Low, width, place.Field.Height));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Sets each rule's inserts along the wall, as evenly as its free places allow: its bays, or without bays every cell's width of it.
    /// </summary>
    private void LayInserts(VoxelWall wall, VoxelStyle style, List<Place> bays, int solid, Func<Field, string?, string?, bool> belongs)
    {
        double cells = solid / (double)_kitResolution;
        List<Place> taken = [.. _kept.GetValueOrDefault(wall) ?? []];
        for (int rule = 0; rule < style.Inserts.Count; rule++)
        {
            VoxelInsert insert = style.Inserts[rule];
            VoxelPiece piece = insert.Piece;
            List<Place> places = style.Bay > 0 ? bays : [.. bays.SelectMany(bay => Split(bay, Math.Max(_kitResolution, piece.Width)))];
            double share = cells / insert.Every;
            int count = (int)share + (Chance(wall, InsertCount, rule) < share - Math.Floor(share) ? 1 : 0);
            for (int i = 0; i < count; i++)
            {
                // Somewhere in the middle half of its own part of the wall.
                double want = (i + 0.25 + (0.5 * Chance(wall, InsertPlace, rule, i))) * wall.Length / count;
                List<Place> free =
                [
                    .. places.Where(place => !taken.Exists(place.Meets)
                        && belongs(place.Field, insert.Over, insert.Under)
                        && piece.Fits(piece.WidthIn(place.Width), piece.HeightIn(place.Field.Height))
                        && piece.WidthIn(place.Width) <= place.Width
                        && piece.HeightIn(place.Field.Height) <= place.Field.Height
                        && Holds(wall, piece, place.From, place.Width)
                        && !IsMounted(wall, place.From, place.Width)),
                ];
                if (free.Count == 0)
                {
                    break;
                }

                Place place = free
                    .OrderBy(place => Math.Abs(((place.From + place.To) / 2) - want))
                    .ThenBy(place => Chance(wall, InsertField, rule, (place.Field.Low * 1000) + i))
                    .First();
                taken.Add(place);
                int width = piece.WidthIn(place.Width);
                int height = piece.HeightIn(place.Field.Height);
                int above = place.Field.Height - height;
                int low = place.Field.Low + insert.Stand switch
                {
                    VoxelStand.Bottom => 0,
                    VoxelStand.Top => above,
                    _ => above / 2,
                };
                _laid.Add(On(wall, piece, place.From + ((place.Width - width) / 2), low, width, height));
            }
        }
    }

    private static IEnumerable<Place> Split(Place place, int width)
    {
        int count = Math.Max(1, place.Width / width);
        for (int i = 0; i < count; i++)
        {
            yield return place with { From = place.From + (place.Width * i / count), To = place.From + (place.Width * (i + 1) / count) };
        }
    }

    /// <summary>Lays the pieces the area places by hand, showing what <paramref name="shown"/> says, and finds the lights.</summary>
    private void LayPlaced(IReadOnlyDictionary<string, string?> shown)
    {
        foreach (VoxelPlacedPiece placed in _voxels.Pieces)
        {
            LayPlaced(placed, shown.TryGetValue(placed.Id, out string? piece) ? piece : placed.Piece);
        }

        Lamps = FindLamps();
    }

    /// <summary>Lays a piece an area places by hand on its wall. <paramref name="piece"/> is the kit's piece it shows, or null for none.</summary>
    private void LayPlaced(VoxelPlacedPiece placed, string? piece)
    {
        if (piece is not null && PlaceFor(placed, _kit.Pieces[piece]) is (VoxelWall wall, int left))
        {
            VoxelPiece shown = _kit.Pieces[piece];
            _laid.Add(On(wall, shown, left, placed.Height, shown.Width, shown.Height) with { Id = placed.Id });
        }
    }

    /// <summary>Where on which wall a piece placed by hand goes: its middle at the middle of its cell where the wall has room. Null when there is none.</summary>
    private (VoxelWall Wall, int Left)? PlaceFor(VoxelPlacedPiece placed, VoxelPiece piece)
    {
        if (NoRoomFor(placed, piece) is not null || WallAt(placed.X, placed.Y, placed.Side) is not (VoxelWall wall, int cell))
        {
            return null;
        }

        int middle = ((cell * _voxels.Resolution) + (_voxels.Resolution / 2) - wall.Start) / Scale;
        return (wall, Math.Clamp(middle - (piece.Width / 2), 0, wall.Length - piece.Width));
    }

    /// <summary>Keeps the places of the pieces the area puts on its walls by hand, so that no insert and no rib goes there.</summary>
    private void KeepPlaces()
    {
        foreach (VoxelPlacedPiece placed in _voxels.Pieces)
        {
            VoxelPiece piece = _kit.Pieces[placed.Piece];
            if (PlaceFor(placed, piece) is (VoxelWall wall, int left))
            {
                List<Place> kept = _kept.TryGetValue(wall, out List<Place>? already) ? already : _kept[wall] = [];
                kept.Add(new Place(left, left + piece.Width, new Field(placed.Height, placed.Height + piece.Height, null, null)));
            }
        }
    }

    /// <summary>Why there is no room for <paramref name="piece"/> where an area places one, and which of its fields says so; null when there is.</summary>
    public (string Field, string Why)? NoRoomFor(VoxelPlacedPiece placed, VoxelPiece piece)
    {
        if (WallAt(placed.X, placed.Y, placed.Side) is not (VoxelWall wall, _))
        {
            return ("at", $"The cell [{placed.X}, {placed.Y}] is no room with straight walls, so no piece goes on its {Facings.Name(placed.Side)} side.");
        }

        if (piece.Width > wall.Length)
        {
            return ("piece", $"The piece '{piece.Id}' is {piece.Width} voxels wide, and the wall on the {Facings.Name(placed.Side)} side of [{placed.X}, {placed.Y}] {wall.Length}.");
        }

        int most = wall.Height - piece.Height;
        return placed.Height < 0 || placed.Height > most
            ? ("height", $"The piece '{piece.Id}' is {piece.Height} voxels high, and this wall {wall.Height}{(most < 0 ? "" : $": \"height\" is from 0 to {most}")}.")
            : null;
    }

    /// <summary>The wall on one side of a cell and which of its cells that is, or null where there is none.</summary>
    public (VoxelWall Wall, int Cell)? WallAt(int x, int y, Facing side)
    {
        foreach (VoxelWall wall in _walls)
        {
            for (int cell = 0; wall.Side == side && !wall.IsEnd && cell < wall.Cells; cell++)
            {
                if (wall.CellOf(cell) == (x, y))
                {
                    return (wall, cell);
                }
            }
        }

        return null;
    }

    // ---- lamps ----

    /// <summary>Each light the laid pieces give; one that runs along a wall gives it once for every time it is drawn there.</summary>
    private List<VoxelLamp> FindLamps()
    {
        List<VoxelLamp> lamps = [];
        Dictionary<string, int> named = new(StringComparer.Ordinal);
        foreach (VoxelLaid laid in _laid)
        {
            if (laid.Piece.Light is not VoxelPieceLight light)
            {
                continue;
            }

            VoxelPiece piece = laid.Piece;
            (int column, int row) = light.At ?? (piece.Width / 2, piece.Height / 2);
            bool runsAlong = piece.Columns.Count == 0 && laid.Width > piece.Width;
            int times = runsAlong ? laid.Width / piece.Width : 1;
            (double right, double up) = light.At is null
                ? (((runsAlong ? piece.Width : laid.Width) - 1) / 2.0, (laid.Height - 1) / 2.0)
                : piece.Find(column, row, laid.Width, laid.Height);
            int front = piece.Front(column, row);
            for (int time = 0; time < times; time++)
            {
                double along = laid.Left + (laid.Mirrored ? laid.Width - 1 - right : right + (time * piece.Width));
                if (laid.Wall is VoxelWall wall && laid.StopsAtWays && wall.Ways.Any(way => along >= way.From && along < way.To && laid.Low + up < way.Head))
                {
                    continue;
                }

                string name = laid.Id ?? NameOf(laid, (int)along);
                int nth = named[name] = named.GetValueOrDefault(name) + 1;
                lamps.Add(LampOf(laid, light, nth == 1 ? name : $"{name}:{nth}", along, laid.Low + up, front, time * piece.Width, runsAlong ? piece.Width : laid.Width));
            }
        }

        return lamps;
    }

    /// <summary>The voxels of a lamp's piece that turn into something else once its light is out, and the surface each shows then.</summary>
    public IEnumerable<((int X, int Y, int Z) At, string Surface)> SpentBy(VoxelLamp lamp)
    {
        VoxelLaid laid = lamp.Laid;
        VoxelPiece piece = laid.Piece;
        Dictionary<string, string> spent = lamp.Light.Spent.ToDictionary(entry => entry.Key, entry => laid.Surface(entry.Value), StringComparer.Ordinal);
        string?[] made = new string?[piece.Deep + piece.Proud];
        for (int row = 0; row < laid.Height; row++)
        {
            for (int column = lamp.First; column < lamp.First + lamp.Width; column++)
            {
                // Of layers that overlap, the last one laid is what stands there.
                Array.Clear(made);
                foreach (VoxelPieceLayer layer in piece.At(laid.Mirrored ? laid.Width - 1 - column : column, row, laid.Width, laid.Height))
                {
                    made.AsSpan(layer.From + piece.Deep, layer.To - layer.From).Fill(layer.Material);
                }

                for (int n = 0; n < made.Length; n++)
                {
                    if (made[n] is not string material || !spent.TryGetValue(material, out string? surface))
                    {
                        continue;
                    }

                    for (int part = 0; part < Scale * Scale * Scale; part++)
                    {
                        (int right, int up, int outward) = (part % Scale, part / Scale % Scale, part / (Scale * Scale));
                        yield return (laid.Face.At(((laid.Left + column) * Scale) + right, ((laid.Low + row) * Scale) + up, ((n - piece.Deep) * Scale) + outward), surface);
                    }
                }
            }
        }
    }

    private string NameOf(VoxelLaid laid, int column)
    {
        if (laid.Wall is VoxelWall wall)
        {
            (int x, int y) = wall.CellOf(wall.CellAt(Math.Clamp(column, 0, wall.Length - 1), Scale, _voxels.Resolution));
            return $"{laid.Piece.Id}:{x},{y}:{Facings.Name(wall.Side)}";
        }

        (int X, int Y, int Z) corner = laid.Face.Corner;
        return $"{laid.Piece.Id}:{corner.X / _voxels.Resolution},{corner.Z / _voxels.Resolution}:{(laid.Face.Out.Y > 0 ? "floor" : "ceiling")}";
    }

    private VoxelLamp LampOf(VoxelLaid laid, VoxelPieceLight light, string id, double right, double up, int front, int first, int width)
    {
        // The middle of the kit's voxel at this column and row, so many of them out of the face; the corner's own middle lies half a voxel out.
        (double u, double v, double n) = (((right + 0.5) * Scale) - 0.5, ((up + 0.5) * Scale) - 0.5, ((light.Out ?? front + 0.5) * Scale) - 0.5);
        VoxelFace face = laid.Face;
        double On(double corner, int alongRight, int alongUp, int outward) => corner + 0.5 + (u * alongRight) + (v * alongUp) + (n * outward);
        (double aimRight, double aimUp, double aimOut) = light.Beam.Aim is { } aim ? (aim.X, aim.Y, aim.Z) : (0, 0, 1);
        double Toward(int alongRight, int alongUp, int outward) => (aimRight * alongRight) + (aimUp * alongUp) + (aimOut * outward);
        (int X, int Y)? cell = laid.Wall?.CellOf(laid.Wall.CellAt(Math.Clamp((int)right, 0, laid.Wall.Length - 1), Scale, _voxels.Resolution));
        return new VoxelLamp(
            id,
            light,
            (On(face.Corner.X, face.Right.X, face.Up.X, face.Out.X), On(face.Corner.Y, face.Right.Y, face.Up.Y, face.Out.Y), On(face.Corner.Z, face.Right.Z, face.Up.Z, face.Out.Z)),
            (Toward(face.Right.X, face.Up.X, face.Out.X), Toward(face.Right.Y, face.Up.Y, face.Out.Y), Toward(face.Right.Z, face.Up.Z, face.Out.Z)),
            face.At((int)(right * Scale), (int)(up * Scale), (front * Scale) - 1),
            cell is (int x, int y) ? (x, y, laid.Wall!.Side) : null,
            laid,
            first,
            width);
    }

    // ---- floors and ceilings ----

    /// <summary>Lays each room's floor and ceiling pattern, its middle on the middle of the room: neighbouring cells of one style and height.</summary>
    private void DressRooms()
    {
        bool[,] seen = new bool[_map.Width, _map.Height];
        for (int y = 0; y < _map.Height; y++)
        {
            for (int x = 0; x < _map.Width; x++)
            {
                if (seen[x, y] || !Dressable(_voxels.At(x, y)) || StyleOf(_voxels.At(x, y)) is not VoxelStyle style || (style.Floor is null && style.Ceiling is null))
                {
                    continue;
                }

                List<(int X, int Y)> room = RoomFrom(x, y, seen);
                int middleX = (room.Min(at => at.X) + room.Max(at => at.X)) / 2;
                int middleY = (room.Min(at => at.Y) + room.Max(at => at.Y)) / 2;
                foreach ((int cx, int cy) in room)
                {
                    VoxelProfile here = _voxels.At(cx, cy);
                    if (here.Shape == VoxelShape.Open)
                    {
                        LayTile(style, style.Floor, cx, cy, middleX, middleY, here.Floor, 1, here.FloorSurface);
                    }

                    if (!_voxels.IsSkyAt(cx, cy, _sky))
                    {
                        LayTile(style, style.Ceiling, cx, cy, middleX, middleY, here.Ceiling - 1, -1, here.CeilingSurface);
                    }
                }
            }
        }
    }

    private List<(int X, int Y)> RoomFrom(int x, int y, bool[,] seen)
    {
        VoxelProfile first = _voxels.At(x, y);
        List<(int X, int Y)> room = [(x, y)];
        seen[x, y] = true;
        for (int i = 0; i < room.Count; i++)
        {
            foreach (Facing facing in Enum.GetValues<Facing>())
            {
                (int nx, int ny) = _map.StepFrom(room[i].X, room[i].Y, facing);
                if (InMap(nx, ny) && !seen[nx, ny] && !Closed(room[i].X, room[i].Y, facing)
                    && Dressable(_voxels.At(nx, ny)) && _voxels.At(nx, ny).Style == first.Style && _voxels.At(nx, ny).Ceiling == first.Ceiling)
                {
                    seen[nx, ny] = true;
                    room.Add((nx, ny));
                }
            }
        }

        return room;
    }

    private void LayTile(VoxelStyle style, VoxelTiles? tiles, int x, int y, int middleX, int middleY, int layer, int outward, string own)
    {
        if (tiles is null)
        {
            return;
        }

        static int Wrap(int at, int size) => ((at % size) + size) % size;
        string row = tiles.Rows[Wrap(y - middleY + (tiles.Rows.Count / 2), tiles.Rows.Count)];
        char mark = row[Wrap(x - middleX + (row.Length / 2), row.Length)];
        if (!tiles.Pieces.TryGetValue(mark, out IReadOnlyList<VoxelTile>? choices))
        {
            return;
        }

        double pick = GenRandom.Hash(_seed, x, y, outward > 0 ? FloorTile : CeilingTile) / (double)ulong.MaxValue * choices.Sum(tile => tile.Weight);
        VoxelPiece piece = choices[^1].Piece;
        foreach (VoxelTile tile in choices)
        {
            pick -= tile.Weight;
            if (pick < 0)
            {
                piece = tile.Piece;
                break;
            }
        }

        int r = _voxels.Resolution;
        VoxelFace face = new((x * r, layer, ((y + 1) * r) - 1), (1, 0, 0), (0, 0, -1), (0, outward, 0));
        _laid.Add(new VoxelLaid(piece, style, own, face, 0, 0, _kitResolution, _kitResolution));
    }
}
