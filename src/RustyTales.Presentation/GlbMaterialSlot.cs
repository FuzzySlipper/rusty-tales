using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>
/// One glTF material of a model, as a palette paints it: its slot (its index
/// in the glTF's materials, the slot the Engine's material factors name),
/// its name, the base colour alpha a painted colour keeps, and how it glows,
/// if it does (its emissive strength).
/// </summary>
public sealed record GlbMaterialSlot(uint Slot, string Name, float Alpha, float? Glow)
{
    /// <summary>
    /// The factors that paint this slot with the colour <paramref name="palette"/>
    /// gives its zone, or null when the palette has no colour for it.
    /// </summary>
    public MeshMaterialFactors? Paint(IReadOnlyDictionary<string, string> palette)
    {
        if (!palette.TryGetValue(FigurePalette.ZoneOf(Name), out string? color) || !FigurePalette.TryParse(color, out Vector3 linear))
        {
            return null;
        }

        // The colour stands in for the slot's base colour factor; the texture tint goes to white so a
        // tint the slot was made with (a static mesh's factor or an attachment's "tint") doesn't stay on top.
        Color white = new(1f, 1f, 1f, 1f);
        Color painted = new(linear.X, linear.Y, linear.Z, Alpha);
        return Glow is float strength
            ? new MeshMaterialFactors(Slot, true, painted, true, linear, strength, true, white)
            : new MeshMaterialFactors(Slot, true, painted, false, Vector3.Zero, 0f, true, white);
    }

    /// <summary>The factors that paint every slot <paramref name="palette"/> has a colour for; empty when it paints none.</summary>
    public static MeshMaterialFactors[] PaintAll(IReadOnlyList<GlbMaterialSlot> slots, IReadOnlyDictionary<string, string> palette)
    {
        if (palette.Count == 0)
        {
            return [];
        }

        List<MeshMaterialFactors> factors = [];
        foreach (GlbMaterialSlot slot in slots)
        {
            if (slot.Paint(palette) is MeshMaterialFactors painted)
            {
                factors.Add(painted);
            }
        }

        return [.. factors];
    }

    /// <summary>The materials of the binary glTF in <paramref name="bytes"/>; empty when it has none or isn't one.</summary>
    public static IReadOnlyList<GlbMaterialSlot> Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 20 || !bytes[..4].SequenceEqual("glTF"u8) || !bytes[16..20].SequenceEqual("JSON"u8))
        {
            return [];
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        if (length > (uint)(bytes.Length - 20))
        {
            return [];
        }

        using JsonDocument document = JsonDocument.Parse(bytes.Slice(20, (int)length).ToArray());
        if (!document.RootElement.TryGetProperty("materials", out JsonElement materials) || materials.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<GlbMaterialSlot> slots = [];
        uint index = 0;
        foreach (JsonElement material in materials.EnumerateArray())
        {
            string name = material.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString()! : $"material{index}";
            float alpha = material.TryGetProperty("pbrMetallicRoughness", out JsonElement pbr)
                && pbr.TryGetProperty("baseColorFactor", out JsonElement baseColor)
                && baseColor.GetArrayLength() == 4
                    ? baseColor[3].GetSingle()
                    : 1f;
            slots.Add(new GlbMaterialSlot(index, name, alpha, GlowOf(material)));
            index++;
        }

        return slots;
    }

    /// <summary>A material's emissive strength when it glows (a non-black emissive factor or an emissive texture), else null.</summary>
    private static float? GlowOf(JsonElement material)
    {
        bool glows = material.TryGetProperty("emissiveTexture", out _);
        if (material.TryGetProperty("emissiveFactor", out JsonElement factor) && factor.GetArrayLength() == 3)
        {
            glows |= factor[0].GetSingle() > 0f || factor[1].GetSingle() > 0f || factor[2].GetSingle() > 0f;
        }

        if (!glows)
        {
            return null;
        }

        return material.TryGetProperty("extensions", out JsonElement extensions)
            && extensions.TryGetProperty("KHR_materials_emissive_strength", out JsonElement strength)
            && strength.TryGetProperty("emissiveStrength", out JsonElement value)
                ? value.GetSingle()
                : 1f;
    }
}
