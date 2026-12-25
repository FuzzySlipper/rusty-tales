using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// How a stationary light shines, as its data gives it: to every side or one way in a cone, how it falls off with
/// distance, and whether it casts shadows. An area's lights, a generator's, a mesh kit piece's and <c>set_light</c>
/// share these fields. A field left out is null here, so that one beam can be laid over another; the properties below
/// say what the light then does.
/// </summary>
/// <param name="Aim">The way a spot shines, in the axes its data is written in; null for straight down.</param>
public sealed record LightBeam(
    string? Kind = null,
    SpatialVec3? Aim = null,
    float? Angle = null,
    float? Softness = null,
    float? Decay = null,
    bool? Shadows = null,
    int? ShadowSize = null)
{
    private const string Point = "point";
    private const string Spot = "spot";
    private const float DefaultAngle = 90f;
    private const float WidestAngle = 180f;
    private const float DefaultSoftness = 0.5f;
    private const float PhysicalDecay = 2f;

    private static readonly int[] ShadowSizes = [256, 512, 1024, 2048];

    /// <summary>A light that says nothing of its beam: it shines to every side, evenly up to its range, and casts no shadows.</summary>
    public static LightBeam Plain { get; } = new();

    public bool IsSpot => Kind == Spot;

    public string KindName => IsSpot ? Spot : Point;

    /// <summary>The way a spot shines, for a beam written in Tales axes.</summary>
    public SpatialVec3 TalesAim => Aim ?? new SpatialVec3(0, 0, -1);

    /// <summary>A spot's whole cone, in degrees.</summary>
    public float ConeAngle => Angle ?? DefaultAngle;

    /// <summary>The part of a spot's cone that fades out, from its edge inward: 0 to 1.</summary>
    public float ConeSoftness => Softness ?? DefaultSoftness;

    public float Falloff => Decay ?? (IsSpot ? PhysicalDecay : 0f);

    public bool CastsShadows => Shadows == true;

    /// <summary>The fields, for a definition or an operation to list among its own.</summary>
    /// <param name="aim">What the numbers of <c>aim</c> are, and which of them are straight down.</param>
    public static IReadOnlyList<Field> Fields(string aim = "[x, y, z] in Tales axes (x east, y south, z up), [0, 0, -1] (straight down)") =>
    [
        new("kind", new EnumKind([Point, Spot]), false, "\"point\" (the default) shines to every side; \"spot\" shines one way, in a cone, such as a ceiling lamp."),
        new("aim", new ListKind(new NumberKind(), 3), false, $"With kind \"spot\": the way it shines, {aim} by default."),
        new("angle", new NumberKind(), false, "With kind \"spot\": degrees across the whole cone (above 0, to 180; default 90). A shadow map is stretched over the cone, so past about 160 its shadows turn coarse."),
        new("softness", new NumberKind(), false, "With kind \"spot\": the part of the cone that fades out, from its edge inward (0 is a hard edge, 1 fades from the middle on; default 0.5)."),
        new("decay", new NumberKind(), false, "How the light weakens with distance (0 or more): 0 keeps it even until close to its range, 2 is physical, a quarter as bright at twice the distance. Defaults to 0 for a point light and 2 for a spot, which therefore needs a higher intensity: about 10 for a ceiling lamp 3 units above the floor."),
        new("shadows", new BooleanKind(), false, "If true, the light casts shadows while the campaign's rendering asks for shadows (a spot takes 1 shadow layer, a point light 6; default false)."),
        new("shadow_size", new IntegerKind(), false, "With shadows: texels a side of the light's shadow map, 256, 512, 1024 or 2048 (default 512). More are sharper and cost more."),
    ];

    /// <summary>Reads the fields <paramref name="light"/> has, wherever they stand among its others.</summary>
    public static LightBeam Read(JsonElement light) => new(
        light.OptionalText("kind"),
        light.TryGetProperty("aim", out JsonElement aim) ? new SpatialVec3(aim[0].GetDouble(), aim[1].GetDouble(), aim[2].GetDouble()) : null,
        (float?)light.OptionalDouble("angle"),
        (float?)light.OptionalDouble("softness"),
        (float?)light.OptionalDouble("decay"),
        light.OptionalBoolean("shadows"),
        light.OptionalInt32("shadow_size"));

    /// <summary>Writes the fields this beam has among those of an object being written.</summary>
    public void Write(Utf8JsonWriter writer)
    {
        if (Kind is not null)
        {
            writer.WriteString("kind", Kind);
        }

        if (Aim is SpatialVec3 aim)
        {
            writer.WriteStartArray("aim");
            writer.WriteNumberValue(aim.X);
            writer.WriteNumberValue(aim.Y);
            writer.WriteNumberValue(aim.Z);
            writer.WriteEndArray();
        }

        if (Angle is float angle)
        {
            writer.WriteNumber("angle", angle);
        }

        if (Softness is float softness)
        {
            writer.WriteNumber("softness", softness);
        }

        if (Decay is float decay)
        {
            writer.WriteNumber("decay", decay);
        }

        if (Shadows is bool shadows)
        {
            writer.WriteBoolean("shadows", shadows);
        }

        if (ShadowSize is int shadowSize)
        {
            writer.WriteNumber("shadow_size", shadowSize);
        }
    }

    /// <summary>This beam's fields, and <paramref name="under"/>'s where it has none.</summary>
    public LightBeam Over(LightBeam under) => new(
        Kind ?? under.Kind,
        Aim ?? under.Aim,
        Angle ?? under.Angle,
        Softness ?? under.Softness,
        Decay ?? under.Decay,
        Shadows ?? under.Shadows,
        ShadowSize ?? under.ShadowSize);

    /// <summary>
    /// Reports what is wrong with the fields <paramref name="light"/> has, by field name, for a light that is a spot or
    /// not once they apply.
    /// </summary>
    public static void Check(JsonElement light, bool spot, Action<string, string> problem)
    {
        foreach (string field in new[] { "aim", "angle", "softness" })
        {
            if (!spot && light.TryGetProperty(field, out _))
            {
                problem(field, $"Only a spot takes {field}, and this is a point light, which shines to every side. Add \"kind\": \"spot\", or leave {field} out.");
            }
        }

        if (light.TryGetProperty("aim", out JsonElement aim) && aim.EnumerateArray().All(component => component.GetDouble() == 0))
        {
            problem("aim", "aim is the way the light shines, so it can't be [0, 0, 0]. Leave it out for straight down.");
        }

        if (light.OptionalDouble("angle") is <= 0 or > WidestAngle)
        {
            problem("angle", $"angle is the degrees across the whole cone, above 0 and up to {WidestAngle}.");
        }

        if (light.OptionalDouble("softness") is < 0 or > 1)
        {
            problem("softness", "softness is from 0 (a hard edge) to 1 (fading out from the middle of the cone).");
        }

        if (light.OptionalDouble("decay") is < 0)
        {
            problem("decay", "decay is 0 (none) or more; 2 is physical.");
        }

        if (light.OptionalInt32("shadow_size") is int size && !ShadowSizes.Contains(size))
        {
            problem("shadow_size", $"shadow_size is one of {string.Join(", ", ShadowSizes)} texels a side.");
        }
    }

    /// <summary>
    /// How much of the light goes the way from it to a point <paramref name="x"/>, <paramref name="y"/>,
    /// <paramref name="z"/> away (Tales axes): all of it from a point light; from a spot, all inside its cone, none
    /// outside and less toward the edge, as the Engine draws it.
    /// </summary>
    public double ShareToward(double x, double y, double z)
    {
        double distance = Math.Sqrt((x * x) + (y * y) + (z * z));
        if (!IsSpot || distance == 0)
        {
            return 1;
        }

        SpatialVec3 aim = TalesAim;
        double aimLength = Math.Sqrt((aim.X * aim.X) + (aim.Y * aim.Y) + (aim.Z * aim.Z));
        double cosine = ((x * aim.X) + (y * aim.Y) + (z * aim.Z)) / (distance * aimLength);
        double half = double.DegreesToRadians(ConeAngle / 2);
        double edge = Math.Cos(half);
        double full = Math.Cos(half * (1 - ConeSoftness));
        double share = full > edge ? Math.Clamp((cosine - edge) / (full - edge), 0, 1) : cosine >= edge ? 1 : 0;
        return share * share * (3 - (2 * share));
    }
}
