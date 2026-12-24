using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation;

/// <summary>
/// An <c>fx</c> definition as data, with the defaults <c>tales schema fx</c> documents. Every renderer
/// that shows fx (areas, prefabs, combat, attachments and the preview stage) reads it here and builds
/// it with <see cref="FxBuilder"/>, so an omitted field means the same thing wherever the fx plays.
/// </summary>
internal sealed record FxRecipe(
    string Id,
    float? DurationSeconds,
    IReadOnlyList<FxParticleLayer> Particles,
    IReadOnlyList<FxSpriteLayer> Sprites,
    IReadOnlyList<FxLightLayer> Lights,
    IReadOnlyList<FxDecalLayer> Decals)
{
    /// <summary>The recipe of a loaded definition.</summary>
    public static FxRecipe Of(RuleSet rules, Definition fx) => Parse(
        fx.Id,
        fx.Json,
        rules,
        (path, _) => rules.TryReference(fx, path) is Definition asset ? rules.PictureStill(asset) : null);

    /// <summary>
    /// The recipe in <paramref name="json"/>, with <paramref name="rules"/> for the pictures' sizes. <paramref name="pictureFor"/> gives the drawable picture a
    /// reference names (its JSON path, then its text), or null when there is none to draw.
    /// </summary>
    public static FxRecipe Parse(string id, JsonElement json, RuleSet? rules, Func<string, string, Definition?> pictureFor)
    {
        return new FxRecipe(
            id,
            json.TryGetProperty("duration", out JsonElement duration) ? (float)duration.GetDouble() : null,
            Layers(json, "particles", (layer, path) => Particle(layer, rules, Picture(layer, path, "sprite"))),
            Layers(json, "sprites", (layer, path) => Sprite(layer, Picture(layer, path, "asset"))),
            Layers(json, "lights", (layer, _) => Light(layer)),
            Layers(json, "decals", (layer, path) => Decal(layer, Picture(layer, path, "asset"))));

        Definition? Picture(JsonElement layer, string path, string field) =>
            layer.TryGetProperty(field, out JsonElement text) ? pictureFor($"{path}.{field}", text.GetString()!) : null;
    }

    private static List<T> Layers<T>(JsonElement json, string field, Func<JsonElement, string, T> parse)
    {
        List<T> layers = [];
        if (json.TryGetProperty(field, out JsonElement list))
        {
            foreach (JsonElement layer in list.EnumerateArray())
            {
                layers.Add(parse(layer, $"$.{field}[{layers.Count}]"));
            }
        }

        return layers;
    }

    private static FxParticleLayer Particle(JsonElement json, RuleSet? rules, Definition? sprite)
    {
        bool burst = Is(json, "mode", "burst");
        int frames = json.TryGetProperty("frame_count", out JsonElement declared) ? declared.GetInt32()
            : sprite is not null && rules is not null ? StripFrames(rules, sprite)
            : 1;
        (float lifeMin, float lifeMax) = json.TryGetProperty("lifetime", out JsonElement life)
            ? ((float)life[0].GetDouble(), (float)life[1].GetDouble())
            : (0.6f, 1.2f);
        bool additive = Is(json, "blend", "additive");
        return new FxParticleLayer
        {
            Burst = burst,
            Visual = Is(json, "visual", "cube") ? PresentationParticleVisual.Cube : PresentationParticleVisual.Billboard,
            Sprite = sprite,
            CrispDot = Is(json, "sampling", "nearest"),
            FrameCount = (ushort)Math.Clamp(frames, 1, ushort.MaxValue),
            FlipbookFps = EnvironmentalFx.OptionalFloat(json, "flipbook_fps", 0f),
            Rate = EnvironmentalFx.OptionalFloat(json, "rate", burst ? 0f : 10f),
            BurstCount = (uint)Math.Max(0, EnvironmentalFx.OptionalInt(json, "burst", burst ? 12 : 0)),
            MaxParticles = (uint)Math.Clamp(EnvironmentalFx.OptionalInt(json, "max_particles", 32), 1, 1024),
            LifetimeMin = lifeMin,
            LifetimeMax = lifeMax,
            VelocityMin = EnvironmentalFx.OptionalVec3(json, "velocity_min", new Vector3(-0.15f, 0.25f, -0.15f)),
            VelocityMax = EnvironmentalFx.OptionalVec3(json, "velocity_max", new Vector3(0.15f, 0.65f, 0.15f)),
            Acceleration = EnvironmentalFx.OptionalVec3(json, "acceleration", Vector3.Zero),
            Offset = EnvironmentalFx.OptionalVec3(json, "offset", Vector3.Zero),
            SizeMode = Is(json, "size_mode", "screen") ? PresentationParticleSizeMode.Screen : PresentationParticleSizeMode.World,
            Blend = additive ? PresentationParticleBlendMode.Additive : PresentationParticleBlendMode.Alpha,
            Softness = EnvironmentalFx.OptionalFloat(json, "softness", 0f),
            Backdrop = EnvironmentalFx.OptionalBool(json, "backdrop", false),
            Lit = EnvironmentalFx.OptionalBool(json, "lit", !additive),
            SizeCurve = SizeCurve(json),
            ColorCurve = ColorCurve(json),
        };
    }

    /// <summary>How many frames a particle's picture has across: the count its sheet gives, else as many as fit its image.</summary>
    private static int StripFrames(RuleSet rules, Definition picture)
    {
        if (picture.Json.TryGetProperty("frame_count", out JsonElement declared))
        {
            return declared.GetInt32();
        }

        return Media.MediaOf(picture) == "sheet" && rules.ImageSizes.TryGetValue(picture, out (int Width, int Height) size)
            ? size.Width / picture.Json.GetProperty("frame_size")[0].GetInt32()
            : 1;
    }

    private static FxSpriteLayer Sprite(JsonElement json, Definition? picture)
    {
        bool glows = json.TryGetProperty("emission_color", out JsonElement emission);
        return new FxSpriteLayer
        {
            Picture = picture,
            Animation = json.TryGetProperty("animation", out JsonElement animation) ? animation.GetString() : null,
            Height = EnvironmentalFx.OptionalFloat(json, "height", 0.75f),
            Offset = EnvironmentalFx.OptionalVec3(json, "offset", Vector3.Zero),
            Billboard = Is(json, "billboard", "spherical") ? BillboardMode.Spherical : BillboardMode.Cylindrical,
            Blend = Is(json, "blend", "additive") ? SpriteBlendMode.Additive : SpriteBlendMode.Alpha,
            Softness = EnvironmentalFx.OptionalFloat(json, "softness", 0f),
            Tint = EnvironmentalFx.ParseColor(json, "tint", new Color(1f, 1f, 1f, 1f)),
            EmissionColor = glows ? EnvironmentalFx.ParseRgb(emission.GetString()!) : Vector3.Zero,
            EmissionIntensity = EnvironmentalFx.OptionalFloat(json, "emission_intensity", glows ? 1f : 0f),
            WindBend = EnvironmentalFx.OptionalFloat(json, "wind_bend", 0f),
            WindWholeTexels = EnvironmentalFx.OptionalBool(json, "wind_whole_texels", false),
        };
    }

    private static FxLightLayer Light(JsonElement json) => new(
        EnvironmentalFx.ParseRgb(json.GetProperty("color").GetString()!),
        EnvironmentalFx.OptionalFloat(json, "intensity", 1.5f),
        EnvironmentalFx.OptionalFloat(json, "range", 4f),
        EnvironmentalFx.OptionalVec3(json, "offset", new Vector3(0f, 0.7f, 0f)),
        EnvironmentalFx.OptionalFloat(json, "flicker_speed", 0f),
        EnvironmentalFx.OptionalFloat(json, "flicker_amount", 0f),
        EnvironmentalFx.OptionalBool(json, "shadows", false));

    private static FxDecalLayer Decal(JsonElement json, Definition? picture) => new(
        picture,
        EnvironmentalFx.OptionalVec3(json, "size", new Vector3(0.9f, 0.5f, 0.9f)),
        EnvironmentalFx.OptionalVec3(json, "offset", Vector3.Zero),
        EnvironmentalFx.ParseColor(json, "color", new Color(1f, 1f, 1f, 1f)),
        json.TryGetProperty("emission", out JsonElement emission)
            ? EnvironmentalFx.ParseRgb(emission.GetString()!) * EnvironmentalFx.OptionalFloat(json, "emission_intensity", 1f)
            : Vector3.Zero,
        EnvironmentalFx.OptionalFloat(json, "rotation", 0f));

    private static PresentationParticleScalarKey[] SizeCurve(JsonElement json)
    {
        if (json.TryGetProperty("size_curve", out JsonElement curve) && curve.GetArrayLength() > 0)
        {
            return curve.EnumerateArray()
                .Select(key => new PresentationParticleScalarKey((float)key.GetProperty("age").GetDouble(), (float)key.GetProperty("value").GetDouble()))
                .ToArray();
        }

        return [new PresentationParticleScalarKey(0f, 0.08f), new PresentationParticleScalarKey(1f, 0.01f)];
    }

    private static PresentationParticleColorKey[] ColorCurve(JsonElement json)
    {
        if (json.TryGetProperty("color_curve", out JsonElement curve) && curve.GetArrayLength() > 0)
        {
            return curve.EnumerateArray()
                .Select(key => new PresentationParticleColorKey((float)key.GetProperty("age").GetDouble(), EnvironmentalFx.ParseHexColor(key.GetProperty("color").GetString()!)))
                .ToArray();
        }

        return [new PresentationParticleColorKey(0f, new Color(1f, 1f, 1f, 0.9f)), new PresentationParticleColorKey(1f, new Color(1f, 1f, 1f, 0f))];
    }

    private static bool Is(JsonElement json, string field, string value) =>
        json.TryGetProperty(field, out JsonElement el) && el.GetString() == value;
}

/// <summary>One particle emitter of an fx.</summary>
internal sealed record FxParticleLayer
{
    /// <summary>Whether the layer is a one-shot burst (<c>mode</c>), not a continuous emitter.</summary>
    public required bool Burst { get; init; }
    public required PresentationParticleVisual Visual { get; init; }

    /// <summary>The picture each billboard draws; null for the built-in dot.</summary>
    public required Definition? Sprite { get; init; }

    /// <summary>Whether the built-in dot is the crisp pixel square, not the soft glow.</summary>
    public required bool CrispDot { get; init; }
    public required ushort FrameCount { get; init; }
    public required float FlipbookFps { get; init; }
    public required float Rate { get; init; }
    public required uint BurstCount { get; init; }
    public required uint MaxParticles { get; init; }
    public required float LifetimeMin { get; init; }
    public required float LifetimeMax { get; init; }
    public required Vector3 VelocityMin { get; init; }
    public required Vector3 VelocityMax { get; init; }
    public required Vector3 Acceleration { get; init; }
    public required Vector3 Offset { get; init; }
    public required PresentationParticleSizeMode SizeMode { get; init; }
    public required PresentationParticleBlendMode Blend { get; init; }
    public required float Softness { get; init; }
    public required bool Backdrop { get; init; }
    public required bool Lit { get; init; }
    public required PresentationParticleScalarKey[] SizeCurve { get; init; }
    public required PresentationParticleColorKey[] ColorCurve { get; init; }
}

/// <summary>One billboard sprite of an fx.</summary>
internal sealed record FxSpriteLayer
{
    public required Definition? Picture { get; init; }
    public required string? Animation { get; init; }
    public required float Height { get; init; }
    public required Vector3 Offset { get; init; }
    public required BillboardMode Billboard { get; init; }
    public required SpriteBlendMode Blend { get; init; }
    public required float Softness { get; init; }
    public required Color Tint { get; init; }
    public required Vector3 EmissionColor { get; init; }
    public required float EmissionIntensity { get; init; }
    public required float WindBend { get; init; }
    public required bool WindWholeTexels { get; init; }
}

/// <summary>One point light of an fx.</summary>
internal sealed record FxLightLayer(
    Vector3 Color,
    float Intensity,
    float Range,
    Vector3 Offset,
    float FlickerSpeed = 0f,
    float FlickerAmount = 0f,
    bool Shadows = false)
{
    /// <summary>
    /// The light's strength at <paramref name="elapsedSeconds"/>. Two waves whose periods never line up make a
    /// torch look alive without randomness; <paramref name="phase"/> keeps neighbouring lights out of step.
    /// </summary>
    public float IntensityAt(double elapsedSeconds, double phase)
    {
        if (FlickerSpeed <= 0f || FlickerAmount <= 0f)
        {
            return Intensity;
        }

        double t = (elapsedSeconds * FlickerSpeed * Math.Tau) + phase;
        float wave = (float)((0.65 * Math.Sin(t)) + (0.35 * Math.Sin((t * 1.73) + 1.1)));
        return MathF.Max(0f, Intensity * (1f + (wave * FlickerAmount)));
    }
}

/// <summary>One projected decal of an fx; <paramref name="Rotation"/> is its yaw in degrees.</summary>
internal sealed record FxDecalLayer(
    Definition? Picture,
    Vector3 Size,
    Vector3 Offset,
    Color Color,
    Vector3 Emission,
    float Rotation);
