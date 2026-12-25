using System.Numerics;
using System.Text.Json;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// How a surface whose data has <c>tones</c> is drawn: a tone of its own for every voxel, for patches of a few and for
/// whole stretches, grime in the corners, and single odd voxels. The numbers are those of <c>voxel_tones.wgsl</c>.
/// </summary>
internal sealed record VoxelTones(
    Vector3 Tint,
    float Roughness,
    float Metalness,
    Vector3 Glow,
    float GlowStrength,
    bool GlowPicture,
    Vector4 Amounts,
    Vector3 Dark,
    Vector3 Light,
    Vector4 Grime,
    Vector4 Odd,
    Vector4 Sizes,
    Vector4 Rest)
{
    /// <summary>A light voxel is worn smoother and a dark one rougher, by this much of its tone.</summary>
    private const float RoughnessByTone = -0.6f;

    /// <summary>Reads a surface; <paramref name="index"/> tells it from the others of its set, so that no two share a pattern.</summary>
    public static VoxelTones Read(JsonElement surface, int index)
    {
        JsonElement tones = surface.GetProperty("tones");
        int[] patch = tones.TryGetProperty("patch_size", out JsonElement size) ? [.. size.EnumerateArray().Select(side => side.GetInt32())] : [3, 1];
        bool picture = surface.TryGetProperty("glow_picture", out JsonElement pictured) && pictured.GetBoolean();
        return new VoxelTones(
            Linear(surface, "color", "#ffffff"),
            Number(surface, "roughness", 0.9f),
            Number(surface, "metalness", 0),
            Linear(surface, "glow", picture ? "#ffffff" : "#000000"),
            picture || surface.TryGetProperty("glow", out _) ? Number(surface, "glow_strength", 1) : 0,
            picture,
            new Vector4(Number(tones, "cube", 0.12f), Number(tones, "patch", 0.1f), Number(tones, "stretch", 0.2f), (index + 1) * 97),
            Linear(tones, "dark", "#e6e8f4"),
            Linear(tones, "light", "#fff6e4"),
            new Vector4(Linear(tones, "grime", "#1c1712"), Number(tones, "grime_amount", 0.55f)),
            new Vector4(Linear(tones, "odd", "#000000"), Number(tones, "odd_share", 0)),
            new Vector4(patch[0], patch[1], Number(tones, "stretch_size", 40), Number(tones, "odd_clump", 1)),
            new Vector4(RoughnessByTone, Number(tones, "flicker", 0), Number(tones, "flicker_speed", 1), Number(tones, "grain", 0.1f)));
    }

    public MaterialRequest Material(RenderResource shader, RenderResource picture, Vector2 scale)
    {
        MaterialRequest request = new MaterialRequest(new Color(1, 1, 1, 1), picture, Roughness, new Color(Tint.X, Tint.Y, Tint.Z, 1), Glow, GlowStrength, false) with
        {
            Metalness = Metalness,
            TextureScale = scale,
            Shader = new MaterialShader(shader, Amounts, new Vector4(Dark, 0), new Vector4(Light, 0), Grime) with
            {
                Parameter4 = Odd,
                Parameter5 = Sizes,
                Parameter6 = Rest,
            },
        };
        return GlowPicture ? request with { EmissionMap = picture } : request;
    }

    private static float Number(JsonElement json, string field, float fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetSingle() : fallback;

    /// <summary>A colour as the screen shows it, in the light it stands for.</summary>
    private static Vector3 Linear(JsonElement json, string field, string fallback)
    {
        AreaMaterials.TryParseHexColor(json.TryGetProperty(field, out JsonElement value) ? value.GetString() : fallback, out Vector3 shown);
        return new Vector3(Decode(shown.X), Decode(shown.Y), Decode(shown.Z));
    }

    private static float Decode(float part) => part <= 0.04045f ? part / 12.92f : MathF.Pow((part + 0.055f) / 1.055f, 2.4f);
}
