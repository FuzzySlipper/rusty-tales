using System.Text.Json;

namespace RustyTales.Core.Campaigns;

/// <summary>One distinct cell appearance inside a packed <c>.cubeobject</c> file.</summary>
/// <param name="Surface">0-based index into <see cref="CubeObjectData.Surfaces"/>.</param>
/// <param name="State">Quarter turns (clockwise from above) and variant, as a voxel's cell state has them.</param>
/// <param name="Part">Glued part index (from 1 into <see cref="CubeObjectData.Glues"/>), or 0 for the main glued piece.</param>
/// <param name="Held">Whether this cell holds the object to what it stands on (wall, ceiling, or floor).</param>
/// <param name="Plain">Fallback variant for cells carrying a picture variant.</param>
public readonly record struct CubeObjectLook(ushort Surface, ushort State, ushort Part, bool Held, ushort Plain);

/// <summary>One body part inside a packed <c>.cubeobject</c> file.</summary>
public sealed record CubeObjectBodyData(
    string Part,
    uint SizeX,
    uint SizeY,
    uint SizeZ,
    int CornerX,
    int CornerY,
    int CornerZ,
    IReadOnlyList<(uint Count, uint Look)> Runs)
{
    /// <summary>Total cells in this body's bounding box (<c>SizeX * SizeY * SizeZ</c>).</summary>
    public long CellCount => (long)SizeX * SizeY * SizeZ;
}

/// <summary>One authored lamp on a body part inside a packed <c>.cubeobject</c> file.</summary>
public sealed record CubeObjectLampData(
    string Name,
    uint BodyIndex,
    (float X, float Y, float Z) At,
    (float R, float G, float B) Color,
    float Candela,
    float Reach,
    (float X, float Y, float Z)? Aim,
    float AngleDegrees,
    IReadOnlyList<uint> Looks);

/// <summary>A side of a cube object as it is drawn: north is away from whoever looks at its front (south).</summary>
public enum CubeObjectSide
{
    North,
    East,
    South,
    West,
    Top,
    Under,
}

/// <summary>One picture laid over a side of some of the cubes inside a packed <c>.cubeobject</c> file.</summary>
/// <param name="Name">The place it has on the model, such as <c>label</c>.</param>
/// <param name="Shows">The name the asset's <c>pictures</c> gives an image to, such as <c>wine</c>.</param>
/// <param name="From">The first cube of the box it covers (x east, y up, z south), from the object's origin.</param>
/// <param name="To">The cube past the last of that box.</param>
/// <param name="Turn">On the top or under it: the quarter turns of a cube that shows it the right way round.</param>
/// <param name="Looks">The looks of its cubes, from 1. No other cube has one of them.</param>
public sealed record CubeObjectPicture(
    string Name,
    string Shows,
    CubeObjectSide Side,
    (int X, int Y, int Z) From,
    (int X, int Y, int Z) To,
    int? Turn,
    IReadOnlyList<uint> Looks);

/// <summary>
/// How the cubes of one surface and variant show a picture: a material on <paramref name="Side"/> of them whose texture
/// is scaled and then moved by these, so that one repeat of it covers the picture's whole box.
/// </summary>
/// <param name="Picture">0-based index into <see cref="CubeObjectData.Pictures"/>.</param>
/// <param name="Surface">0-based index into <see cref="CubeObjectData.Surfaces"/>.</param>
/// <param name="Variant">The variant those cubes have for this picture alone.</param>
/// <param name="Side">The side of an unturned cube, which a cell's quarter turns carry round.</param>
public readonly record struct CubeObjectPictureFit(
    int Picture,
    ushort Surface,
    uint Variant,
    CubeObjectSide Side,
    float ScaleX,
    float ScaleY,
    float OffsetX,
    float OffsetY);

/// <summary>A parsed, validated packed <c>.cubeobject</c> model produced by <c>rusty asset cube-objects</c>.</summary>
public sealed record CubeObjectData(
    string Id,
    double CellSize,
    string Stands,
    IReadOnlyList<string> Surfaces,
    IReadOnlyList<CubeObjectLook> Looks,
    IReadOnlyList<float> Glues,
    IReadOnlyList<CubeObjectBodyData> Bodies,
    IReadOnlyList<CubeObjectLampData> Lamps,
    IReadOnlyList<CubeObjectPicture> Pictures)
{
    /// <summary>
    /// How each picture lies on its cubes. A cell counts its texture in cubes from the object's origin, along the axes its
    /// side has once its own quarter turns are taken off, so a body must have its corner as its texture origin.
    /// </summary>
    public IReadOnlyList<CubeObjectPictureFit> PictureFits()
    {
        List<CubeObjectPictureFit> fits = [];
        for (int number = 0; number < Pictures.Count; number++)
        {
            CubeObjectPicture picture = Pictures[number];
            foreach (uint lookNumber in picture.Looks)
            {
                CubeObjectLook look = Looks[(int)lookNumber - 1];
                int turns = look.State & 3;
                (int firstU, int firstV) = TexturePoint(picture.Side, picture.From, turns);
                (int lastU, int lastV) = TexturePoint(picture.Side, picture.To, turns);

                // A cube with a picture on its top and one under it stands for the first; it shows the other from its far corner.
                bool backwards = picture.Turn is int turn && turn != turns;
                (float scaleX, float offsetX) = Laid(firstU, lastU, backwards);
                (float scaleY, float offsetY) = Laid(firstV, lastV, backwards);
                CubeObjectPictureFit fit = new(
                    number, look.Surface, (uint)(look.State >> 2), Unturned(picture.Side, turns), scaleX, scaleY, offsetX, offsetY);
                if (!fits.Contains(fit))
                {
                    fits.Add(fit);
                }
            }
        }

        return fits;
    }

    /// <summary>The side of an unturned cube that shows toward <paramref name="side"/> once it is turned so many quarters, clockwise from above.</summary>
    private static CubeObjectSide Unturned(CubeObjectSide side, int turns)
    {
        for (int turn = 0; turn < turns; turn++)
        {
            side = side switch
            {
                CubeObjectSide.East => CubeObjectSide.South,
                CubeObjectSide.South => CubeObjectSide.West,
                CubeObjectSide.West => CubeObjectSide.North,
                CubeObjectSide.North => CubeObjectSide.East,
                _ => side,
            };
        }

        return side;
    }

    /// <summary>Where on its texture, in cubes, a cell turned so many quarters has a corner of the grid.</summary>
    internal static (int U, int V) TexturePoint(CubeObjectSide side, (int X, int Y, int Z) at, int turns)
    {
        for (int turn = 0; turn < turns; turn++)
        {
            at = (-at.Z, at.Y, at.X);
        }

        return Unturned(side, turns) switch
        {
            CubeObjectSide.East => (-at.Z, -at.Y),
            CubeObjectSide.West => (at.Z, -at.Y),
            CubeObjectSide.South => (at.X, -at.Y),
            CubeObjectSide.North => (-at.X, -at.Y),
            CubeObjectSide.Top => (-at.Z, at.X),
            _ => (-at.Z, -at.X),
        };
    }

    private static (float Scale, float Offset) Laid(int first, int last, bool backwards)
    {
        float low = Math.Min(first, last);
        float length = Math.Abs(last - first);
        return backwards
            ? (-1f / length, (low + length) / length)
            : (1f / length, -low / length);
    }

    /// <summary>
    /// Expands <paramref name="body"/>'s run-length encoded cells into parallel <c>slots</c> and <c>states</c> arrays
    /// in Engine voxel body order (X fastest, then Y, then Z), mapping each model surface through <paramref name="surfaceSlots"/>.
    /// </summary>
    public (uint[] Slots, uint[] States, int SolidCount) ExpandCells(CubeObjectBodyData body, ReadOnlySpan<uint> surfaceSlots)
    {
        int total = checked((int)body.CellCount);
        uint[] slots = new uint[total];
        uint[] states = new uint[total];
        int solid = 0;
        int cursor = 0;
        foreach ((uint count, uint look) in body.Runs)
        {
            if (look == 0)
            {
                cursor += (int)count;
                continue;
            }

            CubeObjectLook cell = Looks[(int)look - 1];
            uint slot = cell.Surface < surfaceSlots.Length ? surfaceSlots[cell.Surface] : 0;
            uint state = cell.State;
            if (slot != 0)
            {
                slots.AsSpan(cursor, (int)count).Fill(slot);
                if (state != 0)
                {
                    states.AsSpan(cursor, (int)count).Fill(state);
                }

                solid += (int)count;
            }

            cursor += (int)count;
        }

        return (slots, states, solid);
    }
}

/// <summary>
/// Pure-C# reader and validator for packed Engine <c>.cubeobject</c> JSON files produced by
/// <c>rusty asset cube-objects</c>. Used at module validation time and when opening cube objects
/// from module bundles and <c>.rpak</c> containers.
/// </summary>
public static class CubeObjectFile
{
    public const string Extension = ".cubeobject";

    private const uint MaxSide = 256;

    /// <summary>
    /// Reads and validates a packed <c>.cubeobject</c> payload. Returns null and sets
    /// <paramref name="problem"/> when the file is malformed.
    /// </summary>
    public static CubeObjectData? Read(ReadOnlySpan<byte> bytes, out string? problem)
    {
        if (bytes.IsEmpty)
        {
            problem = "is empty; pack it from a Voxel Lab voxel_model JSON with `rusty asset cube-objects`.";
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes.ToArray());
        }
        catch (JsonException ex)
        {
            problem = $"is not valid .cubeobject JSON: {ex.Message}";
            return null;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                problem = "must be a JSON object produced by `rusty asset cube-objects`.";
                return null;
            }

            if (!root.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString()))
            {
                problem = "is missing a non-empty \"id\" string.";
                return null;
            }

            string id = idEl.GetString()!;

            if (!root.TryGetProperty("cellSize", out JsonElement csEl) || csEl.ValueKind != JsonValueKind.Number || csEl.GetDouble() <= 0)
            {
                problem = "is missing a positive \"cellSize\" number (metres across one cube).";
                return null;
            }

            double cellSize = csEl.GetDouble();
            string stands = "floor";
            if (root.TryGetProperty("stands", out JsonElement standsEl))
            {
                if (standsEl.ValueKind != JsonValueKind.String || standsEl.GetString() is not ("floor" or "wall" or "ceiling"))
                {
                    problem = "has an invalid \"stands\" value (expected \"floor\", \"wall\", or \"ceiling\").";
                    return null;
                }

                stands = standsEl.GetString()!;
            }

            if (!root.TryGetProperty("surfaces", out JsonElement surfacesEl) || surfacesEl.ValueKind != JsonValueKind.Array || surfacesEl.GetArrayLength() == 0)
            {
                problem = "is missing a non-empty \"surfaces\" string array.";
                return null;
            }

            List<string> surfaces = [];
            foreach (JsonElement sEl in surfacesEl.EnumerateArray())
            {
                if (sEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sEl.GetString()))
                {
                    problem = "contains a blank or non-string entry in \"surfaces\".";
                    return null;
                }

                surfaces.Add(sEl.GetString()!);
            }

            if (!root.TryGetProperty("looks", out JsonElement looksEl) || looksEl.ValueKind != JsonValueKind.Array || looksEl.GetArrayLength() == 0)
            {
                problem = "is missing a non-empty \"looks\" array.";
                return null;
            }

            List<CubeObjectLook> looks = [];
            foreach (JsonElement lEl in looksEl.EnumerateArray())
            {
                if (lEl.ValueKind != JsonValueKind.Object || !lEl.TryGetProperty("surface", out JsonElement surfIdxEl) || !surfIdxEl.TryGetUInt16(out ushort surfaceIdx) || surfaceIdx >= surfaces.Count)
                {
                    problem = "contains a look entry whose \"surface\" index is out of range.";
                    return null;
                }

                ushort state = lEl.TryGetProperty("state", out JsonElement stEl) && stEl.TryGetUInt16(out ushort st) ? st : (ushort)0;
                ushort part = lEl.TryGetProperty("part", out JsonElement ptEl) && ptEl.TryGetUInt16(out ushort pt) ? pt : (ushort)0;
                bool held = lEl.TryGetProperty("held", out JsonElement heldEl) && heldEl.ValueKind == JsonValueKind.True;
                ushort plain = lEl.TryGetProperty("plain", out JsonElement plEl) && plEl.TryGetUInt16(out ushort pl) ? pl : (ushort)0;
                looks.Add(new CubeObjectLook(surfaceIdx, state, part, held, plain));
            }

            List<float> glues = [];
            if (root.TryGetProperty("glues", out JsonElement gluesEl))
            {
                if (gluesEl.ValueKind != JsonValueKind.Array)
                {
                    problem = "\"glues\" must be an array of numbers.";
                    return null;
                }

                foreach (JsonElement gEl in gluesEl.EnumerateArray())
                {
                    if (gEl.ValueKind != JsonValueKind.Number)
                    {
                        problem = "\"glues\" entries must be numbers.";
                        return null;
                    }

                    glues.Add(gEl.GetSingle());
                }
            }

            if (!root.TryGetProperty("bodies", out JsonElement bodiesEl) || bodiesEl.ValueKind != JsonValueKind.Array || bodiesEl.GetArrayLength() == 0)
            {
                problem = "is missing a non-empty \"bodies\" array.";
                return null;
            }

            List<CubeObjectBodyData> bodies = [];
            int totalSolid = 0;
            foreach (JsonElement bEl in bodiesEl.EnumerateArray())
            {
                if (bEl.ValueKind != JsonValueKind.Object)
                {
                    problem = "contains a non-object entry in \"bodies\".";
                    return null;
                }

                string partName = bEl.TryGetProperty("part", out JsonElement partEl) && partEl.ValueKind == JsonValueKind.String
                    ? partEl.GetString()!
                    : "";

                if (!bEl.TryGetProperty("size", out JsonElement sizeEl) || sizeEl.ValueKind != JsonValueKind.Array || sizeEl.GetArrayLength() != 3
                    || !sizeEl[0].TryGetUInt32(out uint sx) || !sizeEl[1].TryGetUInt32(out uint sy) || !sizeEl[2].TryGetUInt32(out uint sz)
                    || sx is 0 or > MaxSide || sy is 0 or > MaxSide || sz is 0 or > MaxSide)
                {
                    problem = $"body has invalid \"size\" (must be three integers in 1..{MaxSide}).";
                    return null;
                }

                if (!bEl.TryGetProperty("corner", out JsonElement cornerEl) || cornerEl.ValueKind != JsonValueKind.Array || cornerEl.GetArrayLength() != 3
                    || !cornerEl[0].TryGetInt32(out int cx) || !cornerEl[1].TryGetInt32(out int cy) || !cornerEl[2].TryGetInt32(out int cz))
                {
                    problem = "body has invalid \"corner\" (must be [x, y, z] integers).";
                    return null;
                }

                if (!bEl.TryGetProperty("runs", out JsonElement runsEl) || runsEl.ValueKind != JsonValueKind.Array)
                {
                    problem = "body is missing \"runs\" array.";
                    return null;
                }

                long expected = (long)sx * sy * sz;
                long counted = 0;
                List<(uint Count, uint Look)> runs = [];
                foreach (JsonElement rEl in runsEl.EnumerateArray())
                {
                    if (rEl.ValueKind != JsonValueKind.Array || rEl.GetArrayLength() != 2
                        || !rEl[0].TryGetUInt32(out uint count) || !rEl[1].TryGetUInt32(out uint look)
                        || count == 0 || look > (uint)looks.Count)
                    {
                        problem = "body contains an invalid cell run in \"runs\".";
                        return null;
                    }

                    counted += count;
                    if (look > 0)
                    {
                        totalSolid += (int)count;
                    }

                    runs.Add((count, look));
                }

                if (counted != expected)
                {
                    problem = $"body runs cover {counted} cells, expected {expected} ({sx}x{sy}x{sz}).";
                    return null;
                }

                bodies.Add(new CubeObjectBodyData(partName, sx, sy, sz, cx, cy, cz, runs));
            }

            if (totalSolid == 0)
            {
                problem = "contains no solid cubes.";
                return null;
            }

            List<CubeObjectLampData> lamps = [];
            if (root.TryGetProperty("lamps", out JsonElement lampsEl) && lampsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement lampEl in lampsEl.EnumerateArray())
                {
                    if (lampEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string lampName = lampEl.TryGetProperty("name", out JsonElement lnEl) && lnEl.ValueKind == JsonValueKind.String
                        ? lnEl.GetString()!
                        : $"lamp_{lamps.Count}";
                    uint bodyIdx = lampEl.TryGetProperty("body", out JsonElement lbEl) && lbEl.TryGetUInt32(out uint bi) ? bi : 0;
                    if (bodyIdx >= bodies.Count
                        || !lampEl.TryGetProperty("at", out JsonElement atEl) || atEl.ValueKind != JsonValueKind.Array || atEl.GetArrayLength() != 3
                        || !lampEl.TryGetProperty("color", out JsonElement colEl) || colEl.ValueKind != JsonValueKind.Array || colEl.GetArrayLength() != 3)
                    {
                        continue;
                    }

                    float candela = lampEl.TryGetProperty("candela", out JsonElement cdEl) && cdEl.ValueKind == JsonValueKind.Number ? cdEl.GetSingle() : 20f;
                    float reach = lampEl.TryGetProperty("reach", out JsonElement rchEl) && rchEl.ValueKind == JsonValueKind.Number ? rchEl.GetSingle() : 4f;
                    (float X, float Y, float Z)? aim = null;
                    if (lampEl.TryGetProperty("aim", out JsonElement aimEl) && aimEl.ValueKind == JsonValueKind.Array && aimEl.GetArrayLength() == 3)
                    {
                        aim = (aimEl[0].GetSingle(), aimEl[1].GetSingle(), aimEl[2].GetSingle());
                    }

                    float angle = lampEl.TryGetProperty("angle", out JsonElement angEl) && angEl.ValueKind == JsonValueKind.Number ? angEl.GetSingle() : 0f;
                    List<uint> lampLooks = [];
                    if (lampEl.TryGetProperty("looks", out JsonElement llEl) && llEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement lv in llEl.EnumerateArray())
                        {
                            if (lv.TryGetUInt32(out uint lk) && lk > 0 && lk <= (uint)looks.Count)
                            {
                                lampLooks.Add(lk);
                            }
                        }
                    }

                    lamps.Add(new CubeObjectLampData(
                        lampName,
                        bodyIdx,
                        (atEl[0].GetSingle(), atEl[1].GetSingle(), atEl[2].GetSingle()),
                        (colEl[0].GetSingle(), colEl[1].GetSingle(), colEl[2].GetSingle()),
                        candela,
                        reach,
                        aim,
                        angle,
                        lampLooks));
                }
            }

            List<CubeObjectPicture> pictures = [];
            if (root.TryGetProperty("pictures", out JsonElement picturesEl))
            {
                if (picturesEl.ValueKind != JsonValueKind.Array)
                {
                    problem = "\"pictures\" must be an array.";
                    return null;
                }

                foreach (JsonElement pictureEl in picturesEl.EnumerateArray())
                {
                    if (ReadPicture(pictureEl, looks.Count, out problem) is not CubeObjectPicture picture)
                    {
                        return null;
                    }

                    pictures.Add(picture);
                }
            }

            problem = null;
            return new CubeObjectData(id, cellSize, stands, surfaces, looks, glues, bodies, lamps, pictures);
        }
    }

    private static CubeObjectPicture? ReadPicture(JsonElement json, int lookCount, out string? problem)
    {
        if (json.ValueKind != JsonValueKind.Object
            || !json.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameEl.GetString())
            || !json.TryGetProperty("shows", out JsonElement showsEl) || showsEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(showsEl.GetString()))
        {
            problem = "contains a picture without a \"name\" and what it \"shows\".";
            return null;
        }

        string name = nameEl.GetString()!;
        CubeObjectSide? side = json.TryGetProperty("side", out JsonElement sideEl) && sideEl.ValueKind == JsonValueKind.String
            ? sideEl.GetString() switch
            {
                "north" => CubeObjectSide.North,
                "east" => CubeObjectSide.East,
                "south" => CubeObjectSide.South,
                "west" => CubeObjectSide.West,
                "top" => CubeObjectSide.Top,
                "under" => CubeObjectSide.Under,
                _ => null,
            }
            : null;
        if (side is null)
        {
            problem = $"picture '{name}' has an invalid \"side\" (expected \"north\", \"east\", \"south\", \"west\", \"top\" or \"under\").";
            return null;
        }

        if (Corner(json, "from") is not { } from || Corner(json, "to") is not { } to || to.X <= from.X || to.Y <= from.Y || to.Z <= from.Z)
        {
            problem = $"picture '{name}' has an invalid box (\"from\" and \"to\" are [x, y, z] integers, with \"to\" past \"from\" on each axis).";
            return null;
        }

        int? turn = null;
        if (json.TryGetProperty("turn", out JsonElement turnEl))
        {
            if (turnEl.ValueKind != JsonValueKind.Number || !turnEl.TryGetInt32(out int quarters) || quarters is < 0 or > 3)
            {
                problem = $"picture '{name}' has an invalid \"turn\" (quarter turns from 0 to 3).";
                return null;
            }

            turn = quarters;
        }

        List<uint> looks = [];
        if (json.TryGetProperty("looks", out JsonElement looksEl) && looksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement lookEl in looksEl.EnumerateArray())
            {
                if (lookEl.ValueKind != JsonValueKind.Number || !lookEl.TryGetUInt32(out uint look) || look == 0 || look > lookCount)
                {
                    problem = $"picture '{name}' names a look the file does not have.";
                    return null;
                }

                looks.Add(look);
            }
        }

        problem = null;
        return new CubeObjectPicture(name, showsEl.GetString()!, side.Value, from, to, turn, looks);
    }

    private static (int X, int Y, int Z)? Corner(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement at) && at.ValueKind == JsonValueKind.Array && at.GetArrayLength() == 3
            && at.EnumerateArray().All(number => number.ValueKind == JsonValueKind.Number)
            && at[0].TryGetInt32(out int x) && at[1].TryGetInt32(out int y) && at[2].TryGetInt32(out int z)
            ? (x, y, z)
            : null;
}
