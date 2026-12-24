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
}
