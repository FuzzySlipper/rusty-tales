using System.Text.Json;

namespace RustyTales.Core.Domains;

/// <summary>
/// A piece of a breakable area that lies at an angle or is still falling. Its voxels are a box of
/// <see cref="Width"/> by <see cref="Height"/> by <see cref="Depth"/> in the scene's axes (east, up, south), x fastest, then y, then z:
/// 0 is air and n is <see cref="Surfaces"/>[n - 1]. The box's corner is at the position, turned by the rotation (x, y, z, w).
/// <see cref="Texture"/> is the area's voxel its first one takes its place in the texture from.
/// </summary>
public sealed record FallenPiece(
    int Width,
    int Height,
    int Depth,
    IReadOnlyList<string> Surfaces,
    ushort[] Voxels,
    (float X, float Y, float Z) Position,
    (float X, float Y, float Z, float W) Rotation,
    (long X, long Y, long Z) Texture,
    bool Falling,
    int Breaks);

/// <summary>
/// Voxels in a save, as runs: for each surface, four numbers a run (x, z, lowest y, how many upwards), with cleared voxels under "".
/// </summary>
public static class VoxelRuns
{
    private const int NumbersPerRun = 4;
    private const string Cleared = "";

    public static void Write(Utf8JsonWriter writer, string name, Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> areas)
    {
        if (areas.Values.All(voxels => voxels.Count == 0))
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((string area, Dictionary<(int X, int Y, int Z), string?> voxels) in areas.Where(a => a.Value.Count > 0).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(area);
            foreach (IGrouping<string, (int X, int Y, int Z)> surface in voxels.GroupBy(v => v.Value ?? Cleared, v => v.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                writer.WriteStartArray(surface.Key);
                (int X, int Y, int Z) first = default;
                int length = 0;
                foreach ((int X, int Y, int Z) at in surface.OrderBy(v => v.X).ThenBy(v => v.Z).ThenBy(v => v.Y))
                {
                    if (length > 0 && at == (first.X, first.Y + length, first.Z))
                    {
                        length++;
                        continue;
                    }

                    Run(first, length);
                    (first, length) = (at, 1);
                }

                Run(first, length);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();

        void Run((int X, int Y, int Z) at, int length)
        {
            if (length > 0)
            {
                writer.WriteNumberValue(at.X);
                writer.WriteNumberValue(at.Z);
                writer.WriteNumberValue(at.Y);
                writer.WriteNumberValue(length);
            }
        }
    }

    public static void Read(JsonElement json, string name, Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> areas)
    {
        if (!json.TryGetProperty(name, out JsonElement root))
        {
            return;
        }

        foreach (JsonProperty area in root.EnumerateObject())
        {
            Dictionary<(int X, int Y, int Z), string?> voxels = [];
            foreach (JsonProperty surface in area.Value.EnumerateObject())
            {
                string? wears = surface.Name == Cleared ? null : surface.Name;
                int[] numbers = [.. surface.Value.EnumerateArray().Select(n => n.GetInt32())];
                for (int i = 0; i + NumbersPerRun <= numbers.Length; i += NumbersPerRun)
                {
                    for (int up = 0; up < numbers[i + 3]; up++)
                    {
                        voxels[(numbers[i], numbers[i + 2] + up, numbers[i + 1])] = wears;
                    }
                }
            }

            areas[area.Name] = voxels;
        }
    }

    public static void WritePieces(Utf8JsonWriter writer, string name, Dictionary<string, List<FallenPiece>> areas)
    {
        if (areas.Values.All(pieces => pieces.Count == 0))
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((string area, List<FallenPiece> pieces) in areas.Where(a => a.Value.Count > 0).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            writer.WriteStartArray(area);
            foreach (FallenPiece piece in pieces)
            {
                writer.WriteStartObject();
                Numbers("size", piece.Width, piece.Height, piece.Depth);
                Numbers("at", piece.Position.X, piece.Position.Y, piece.Position.Z);
                Numbers("turned", piece.Rotation.X, piece.Rotation.Y, piece.Rotation.Z, piece.Rotation.W);
                writer.WriteStartArray("texture");
                writer.WriteNumberValue(piece.Texture.X);
                writer.WriteNumberValue(piece.Texture.Y);
                writer.WriteNumberValue(piece.Texture.Z);
                writer.WriteEndArray();
                writer.WriteStartArray("surfaces");
                foreach (string surface in piece.Surfaces)
                {
                    writer.WriteStringValue(surface);
                }

                writer.WriteEndArray();

                // Value and length in turn, in the order the voxels are kept.
                writer.WriteStartArray("voxels");
                for (int i = 0; i < piece.Voxels.Length;)
                {
                    int end = i + 1;
                    while (end < piece.Voxels.Length && piece.Voxels[end] == piece.Voxels[i])
                    {
                        end++;
                    }

                    writer.WriteNumberValue(piece.Voxels[i]);
                    writer.WriteNumberValue(end - i);
                    i = end;
                }

                writer.WriteEndArray();
                writer.WriteBoolean("falling", piece.Falling);
                writer.WriteNumber("breaks", piece.Breaks);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();

        void Numbers(string property, params ReadOnlySpan<float> values)
        {
            writer.WriteStartArray(property);
            foreach (float value in values)
            {
                writer.WriteNumberValue(value);
            }

            writer.WriteEndArray();
        }
    }

    public static void ReadPieces(JsonElement json, string name, Dictionary<string, List<FallenPiece>> areas)
    {
        if (!json.TryGetProperty(name, out JsonElement root))
        {
            return;
        }

        foreach (JsonProperty area in root.EnumerateObject())
        {
            areas[area.Name] = [.. area.Value.EnumerateArray().Select(Piece)];
        }

        static FallenPiece Piece(JsonElement json)
        {
            float[] size = Floats(json, "size");
            float[] at = Floats(json, "at");
            float[] turned = Floats(json, "turned");
            long[] texture = [.. json.GetProperty("texture").EnumerateArray().Select(n => n.GetInt64())];
            List<ushort> voxels = [];
            int[] runs = [.. json.GetProperty("voxels").EnumerateArray().Select(n => n.GetInt32())];
            for (int i = 0; i + 1 < runs.Length; i += 2)
            {
                voxels.AddRange(Enumerable.Repeat((ushort)runs[i], runs[i + 1]));
            }

            return new FallenPiece(
                (int)size[0],
                (int)size[1],
                (int)size[2],
                [.. json.GetProperty("surfaces").EnumerateArray().Select(s => s.GetString()!)],
                [.. voxels],
                (at[0], at[1], at[2]),
                (turned[0], turned[1], turned[2], turned[3]),
                (texture[0], texture[1], texture[2]),
                json.GetProperty("falling").GetBoolean(),
                json.GetProperty("breaks").GetInt32());
        }

        static float[] Floats(JsonElement json, string property) => [.. json.GetProperty(property).EnumerateArray().Select(n => n.GetSingle())];
    }

    public static void WriteDynamicObjects(Utf8JsonWriter writer, string name, Dictionary<string, List<DynamicVoxelObject>> areas)
    {
        if (areas.Values.All(list => list.Count == 0))
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((string area, List<DynamicVoxelObject> objects) in areas.Where(a => a.Value.Count > 0).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            writer.WriteStartArray(area);
            foreach (DynamicVoxelObject obj in objects)
            {
                writer.WriteStartObject();
                writer.WriteString("id", obj.Id);
                writer.WriteString("object", obj.AssetId);
                writer.WriteStartArray("pos");
                writer.WriteNumberValue(obj.Pos.X);
                writer.WriteNumberValue(obj.Pos.Y);
                writer.WriteNumberValue(obj.Pos.Z);
                writer.WriteEndArray();
                if (obj.YawDegrees != 0)
                {
                    writer.WriteNumber("yaw", obj.YawDegrees);
                }

                if (obj.Scale != 1)
                {
                    writer.WriteNumber("scale", obj.Scale);
                }

                if (obj.Loose)
                {
                    writer.WriteBoolean("loose", true);
                }

                if (!obj.Breakable)
                {
                    writer.WriteBoolean("breakable", false);
                }

                if (obj.Materials is { Count: > 0 })
                {
                    writer.WriteStartObject("materials");
                    foreach ((string k, string v) in obj.Materials.OrderBy(e => e.Key, StringComparer.Ordinal))
                    {
                        writer.WriteString(k, v);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    public static void ReadDynamicObjects(JsonElement json, string name, Dictionary<string, List<DynamicVoxelObject>> areas)
    {
        if (!json.TryGetProperty(name, out JsonElement root) || root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty area in root.EnumerateObject())
        {
            List<DynamicVoxelObject> list = [];
            foreach (JsonElement item in area.Value.EnumerateArray())
            {
                JsonElement posEl = item.GetProperty("pos");
                Dictionary<string, string>? materials = null;
                if (item.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Object)
                {
                    materials = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (JsonProperty prop in matsEl.EnumerateObject())
                    {
                        materials[prop.Name] = prop.Value.GetString()!;
                    }
                }

                list.Add(new DynamicVoxelObject(
                    item.GetProperty("id").GetString()!,
                    item.GetProperty("object").GetString()!,
                    (posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble()),
                    item.TryGetProperty("yaw", out JsonElement yEl) ? yEl.GetDouble() : 0,
                    item.TryGetProperty("scale", out JsonElement scEl) ? scEl.GetDouble() : 1,
                    item.TryGetProperty("loose", out JsonElement lEl) && lEl.GetBoolean(),
                    !item.TryGetProperty("breakable", out JsonElement bEl) || bEl.GetBoolean(),
                    materials));
            }

            areas[area.Name] = list;
        }
    }

    public static void WriteRemovedObjects(Utf8JsonWriter writer, string name, Dictionary<string, HashSet<string>> areas)
    {
        if (areas.Values.All(set => set.Count == 0))
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((string area, HashSet<string> ids) in areas.Where(a => a.Value.Count > 0).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            writer.WriteStartArray(area);
            foreach (string id in ids.Order(StringComparer.Ordinal))
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    public static void ReadRemovedObjects(JsonElement json, string name, Dictionary<string, HashSet<string>> areas)
    {
        if (!json.TryGetProperty(name, out JsonElement root) || root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty area in root.EnumerateObject())
        {
            areas[area.Name] = [.. area.Value.EnumerateArray().Select(e => e.GetString()!)];
        }
    }

    public static void WriteSavedObjects(Utf8JsonWriter writer, string name, Dictionary<string, List<SavedVoxelObject>> areas)
    {
        if (areas.Values.All(list => list.Count == 0))
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach ((string area, List<SavedVoxelObject> objects) in areas.Where(a => a.Value.Count > 0).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            writer.WriteStartArray(area);
            foreach (SavedVoxelObject obj in objects)
            {
                writer.WriteStartObject();
                writer.WriteString("id", obj.Id);
                if (obj.Broken)
                {
                    writer.WriteBoolean("broken", true);
                }

                writer.WriteStartArray("parts");
                foreach (SavedVoxelObjectPart part in obj.Parts)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("part", part.PartIndex);
                    WriteFloats(writer, "at", part.Position.X, part.Position.Y, part.Position.Z);
                    WriteFloats(writer, "turned", part.Rotation.X, part.Rotation.Y, part.Rotation.Z, part.Rotation.W);
                    writer.WriteBoolean("asleep", part.Asleep);
                    if (part.Velocity != default)
                    {
                        WriteFloats(writer, "velocity", part.Velocity.X, part.Velocity.Y, part.Velocity.Z);
                    }

                    if (part.Spin != default)
                    {
                        WriteFloats(writer, "spin", part.Spin.X, part.Spin.Y, part.Spin.Z);
                    }

                    if (part.Voxels is ushort[] voxels)
                    {
                        writer.WriteStartArray("size");
                        writer.WriteNumberValue(part.Width);
                        writer.WriteNumberValue(part.Height);
                        writer.WriteNumberValue(part.Depth);
                        writer.WriteEndArray();
                        if (part.Origin != default)
                        {
                            writer.WriteStartArray("origin");
                            writer.WriteNumberValue(part.Origin.X);
                            writer.WriteNumberValue(part.Origin.Y);
                            writer.WriteNumberValue(part.Origin.Z);
                            writer.WriteEndArray();
                        }

                        writer.WriteStartArray("surfaces");
                        foreach (string s in part.Surfaces)
                        {
                            writer.WriteStringValue(s);
                        }

                        writer.WriteEndArray();
                        WriteRuns(writer, "voxels", voxels);
                        if (part.States is ushort[] states && states.Any(st => st != 0))
                        {
                            WriteRuns(writer, "states", states);
                        }
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    public static void ReadSavedObjects(JsonElement json, string name, Dictionary<string, List<SavedVoxelObject>> areas)
    {
        if (!json.TryGetProperty(name, out JsonElement root) || root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty area in root.EnumerateObject())
        {
            List<SavedVoxelObject> list = [];
            foreach (JsonElement objEl in area.Value.EnumerateArray())
            {
                List<SavedVoxelObjectPart> parts = [];
                if (objEl.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement pEl in partsEl.EnumerateArray())
                    {
                        float[] at = [.. pEl.GetProperty("at").EnumerateArray().Select(n => n.GetSingle())];
                        float[] turned = [.. pEl.GetProperty("turned").EnumerateArray().Select(n => n.GetSingle())];
                        float[] vel = pEl.TryGetProperty("velocity", out JsonElement vEl) ? [.. vEl.EnumerateArray().Select(n => n.GetSingle())] : [0, 0, 0];
                        float[] spin = pEl.TryGetProperty("spin", out JsonElement spEl) ? [.. spEl.EnumerateArray().Select(n => n.GetSingle())] : [0, 0, 0];
                        int w = 0, h = 0, d = 0;
                        int[] origin = pEl.TryGetProperty("origin", out JsonElement orEl) ? [.. orEl.EnumerateArray().Select(n => n.GetInt32())] : [0, 0, 0];
                        IReadOnlyList<string> surfaces = [];
                        ushort[]? voxels = null;
                        ushort[]? states = null;
                        if (pEl.TryGetProperty("voxels", out JsonElement voxEl))
                        {
                            int[] sz = [.. pEl.GetProperty("size").EnumerateArray().Select(n => n.GetInt32())];
                            (w, h, d) = (sz[0], sz[1], sz[2]);
                            surfaces = [.. pEl.GetProperty("surfaces").EnumerateArray().Select(s => s.GetString()!)];
                            voxels = ReadRuns(voxEl);
                            if (pEl.TryGetProperty("states", out JsonElement stEl))
                            {
                                states = ReadRuns(stEl);
                            }
                        }

                        parts.Add(new SavedVoxelObjectPart(
                            pEl.GetProperty("part").GetUInt32(),
                            (at[0], at[1], at[2]),
                            (turned[0], turned[1], turned[2], turned[3]),
                            pEl.TryGetProperty("asleep", out JsonElement aEl) && aEl.GetBoolean(),
                            (vel[0], vel[1], vel[2]),
                            (spin[0], spin[1], spin[2]),
                            w,
                            h,
                            d,
                            surfaces,
                            voxels,
                            states)
                        {
                            Origin = (origin[0], origin[1], origin[2]),
                        });
                    }
                }

                list.Add(new SavedVoxelObject(
                    objEl.GetProperty("id").GetString()!,
                    objEl.TryGetProperty("broken", out JsonElement brEl) && brEl.GetBoolean(),
                    parts));
            }

            areas[area.Name] = list;
        }
    }

    private static void WriteFloats(Utf8JsonWriter writer, string property, params ReadOnlySpan<float> values)
    {
        writer.WriteStartArray(property);
        foreach (float value in values)
        {
            writer.WriteNumberValue(value);
        }

        writer.WriteEndArray();
    }

    private static void WriteRuns(Utf8JsonWriter writer, string property, ushort[] data)
    {
        writer.WriteStartArray(property);
        for (int i = 0; i < data.Length;)
        {
            int end = i + 1;
            while (end < data.Length && data[end] == data[i])
            {
                end++;
            }

            writer.WriteNumberValue(data[i]);
            writer.WriteNumberValue(end - i);
            i = end;
        }

        writer.WriteEndArray();
    }

    private static ushort[] ReadRuns(JsonElement arr)
    {
        List<ushort> result = [];
        int[] runs = [.. arr.EnumerateArray().Select(n => n.GetInt32())];
        for (int i = 0; i + 1 < runs.Length; i += 2)
        {
            result.AddRange(Enumerable.Repeat((ushort)runs[i], runs[i + 1]));
        }

        return [.. result];
    }
}

/// <summary>A cube object spawned dynamically at runtime via <c>spawn_voxel_object</c>.</summary>
public sealed record DynamicVoxelObject(
    string Id,
    string AssetId,
    (double X, double Y, double Z) Pos,
    double YawDegrees,
    double Scale,
    bool Loose,
    bool Breakable,
    IReadOnlyDictionary<string, string>? Materials);

/// <summary>One body part of a saved cube object in an area (when moved, woken, or partially broken).</summary>
public sealed record SavedVoxelObjectPart(
    uint PartIndex,
    (float X, float Y, float Z) Position,
    (float X, float Y, float Z, float W) Rotation,
    bool Asleep,
    (float X, float Y, float Z) Velocity,
    (float X, float Y, float Z) Spin,
    int Width,
    int Height,
    int Depth,
    IReadOnlyList<string> Surfaces,
    ushort[]? Voxels,
    ushort[]? States)
{
    /// <summary>With <see cref="Voxels"/>: the cube of the model that this part's first cell is, which its textures and pictures count from.</summary>
    public (int X, int Y, int Z) Origin { get; init; }
}

/// <summary>Saved physical/broken state of a placed or dynamically spawned cube object in an area.</summary>
public sealed record SavedVoxelObject(string Id, bool Broken, IReadOnlyList<SavedVoxelObjectPart> Parts);
