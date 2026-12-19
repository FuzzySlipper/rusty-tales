using System.Buffers.Binary;
using System.Text.Json;

namespace RustyTales.Core.Rules;

/// <summary>
/// Reads what module validation needs from a binary glTF (.glb): its
/// animations' names, its skins' joint names and its materials' names. The Engine opens a model as
/// trusted content when the Game draws it, so a wrong model is caught here.
/// </summary>
internal sealed record GlbModel(IReadOnlyList<string> Animations, IReadOnlyList<IReadOnlyList<string>> Skins, IReadOnlyList<string> Materials)
{
    /// <summary>The model in <paramref name="bytes"/>, or what is wrong with it in <paramref name="problem"/>.</summary>
    public static GlbModel? Read(ReadOnlySpan<byte> bytes, out string? problem)
    {
        // Header: magic "glTF", version 2, total length; then the JSON chunk: length, "JSON", the JSON.
        if (bytes.Length < 20 || !bytes[..4].SequenceEqual("glTF"u8))
        {
            problem = "is not a binary glTF (.glb) file (it doesn't start with 'glTF').";
            return null;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 2)
        {
            problem = "is not glTF 2.0; export it as glTF 2.0 binary (.glb).";
            return null;
        }

        uint jsonLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        if (!bytes[16..20].SequenceEqual("JSON"u8) || jsonLength > (uint)(bytes.Length - 20))
        {
            problem = "has no JSON chunk where glTF puts it; re-export it as glTF 2.0 binary (.glb).";
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes.Slice(20, (int)jsonLength).ToArray());
        }
        catch (JsonException exception)
        {
            problem = $"has a JSON chunk that doesn't parse: {exception.Message}";
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            List<string> nodes = Names(root, "nodes", "node");
            List<string> animations = Names(root, "animations", "animation");
            List<IReadOnlyList<string>> skins = [];
            if (root.TryGetProperty("skins", out JsonElement skinsEl) && skinsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement skin in skinsEl.EnumerateArray())
                {
                    List<string> joints = [];
                    if (skin.TryGetProperty("joints", out JsonElement jointsEl) && jointsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement joint in jointsEl.EnumerateArray())
                        {
                            int index = joint.GetInt32();
                            joints.Add(index >= 0 && index < nodes.Count ? nodes[index] : $"node{index}");
                        }
                    }

                    skins.Add(joints);
                }
            }

            problem = null;
            return new GlbModel(animations, skins, Names(root, "materials", "material"));
        }
    }

    /// <summary>The names of the array's entries, numbered (<c>node3</c>) where one has none.</summary>
    private static List<string> Names(JsonElement root, string array, string unnamed)
    {
        List<string> names = [];
        if (root.TryGetProperty(array, out JsonElement entries) && entries.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement entry in entries.EnumerateArray())
            {
                names.Add(entry.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : $"{unnamed}{index}");
                index++;
            }
        }

        return names;
    }
}
