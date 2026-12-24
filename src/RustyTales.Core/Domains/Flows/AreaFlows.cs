using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Domains.Flows;

/// <summary>A box in world units: its middle and its size, X east, Y south, Z up.</summary>
public readonly record struct FlowBox(double X, double Y, double Z, double Width, double Depth, double Height)
{
    /// <summary>How wide, deep and high a source is that gives no size.</summary>
    public const double SmallSize = 0.4;

    public static FlowBox Between(JsonElement min, JsonElement max)
    {
        (double x0, double y0, double z0) = Point(min);
        (double x1, double y1, double z1) = Point(max);
        return new FlowBox((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2, x1 - x0, y1 - y0, z1 - z0);
    }

    public static (double X, double Y, double Z) Point(JsonElement json) => (json[0].GetDouble(), json[1].GetDouble(), json[2].GetDouble());
}

/// <summary>Something in an area that gives smoke or water while it is on.</summary>
/// <param name="Fx">The fx drawn at its middle while it is on, or null.</param>
/// <param name="UntilMs">The simulation time it stops at by itself, or null.</param>
public abstract record FlowSource(string Id, FlowBox Box, bool On, string? Fx, long? UntilMs)
{
    public bool RunsAt(long nowMs) => On && (UntilMs is not long until || nowMs < until);
}

/// <summary>Something that gives heat and smoke: a fire, a burst steam pipe.</summary>
/// <param name="Heat">Kilowatts.</param>
/// <param name="Smoke">Grams a second.</param>
public sealed record SmokeEmitter(string Id, FlowBox Box, double Heat, double Smoke, bool On, string? Fx = null, long? UntilMs = null)
    : FlowSource(Id, Box, On, Fx, UntilMs);

/// <summary>Something that gives water, or with a rate below 0 takes it: a burst main, a drain.</summary>
/// <param name="Rate">Litres a second.</param>
public sealed record WaterEmitter(string Id, FlowBox Box, double Rate, bool On, string? Fx = null, long? UntilMs = null)
    : FlowSource(Id, Box, On, Fx, UntilMs);

/// <summary>What an area's smoke looks like and hides.</summary>
/// <param name="Hides">Square metres a gram of it hides.</param>
/// <param name="Threshold">The share of light below which it blocks sight; 0 when it never does.</param>
/// <param name="Settles">Seconds in which half of it is gone from the air by itself.</param>
public sealed record SmokeRules(string Color, double Hides, double Threshold, double Settles);

/// <summary>What an area's water looks like.</summary>
/// <param name="Clear">Metres in which half of the light through it is gone.</param>
public sealed record WaterRules(string Color, double Clear);

/// <summary>How water slows whoever walks in it: not at all up to <see cref="From"/> deep, and to <see cref="Speed"/> of their speed from <see cref="To"/> deep.</summary>
public sealed record WadingRules(double From, double To, double Speed)
{
    public static WadingRules Default { get; } = new(0.12, 1.1, 0.4);

    public double At(double depth) => 1 - ((1 - Speed) * Math.Clamp((depth - From) / Math.Max(1e-6, To - From), 0, 1));
}

/// <summary>An area's <c>flows</c> block, read: what smokes and what is wet there before anyone comes, and what both do.</summary>
public sealed class AreaFlows
{
    public const double DefaultThreshold = 0.2;
    private const string DefaultSmokeColor = "#55555c";
    private const double DefaultHides = 8.7;

    /// <summary>Seconds in which half of the smoke in still air settles.</summary>
    public const double DefaultSettles = 1200;
    private const string DefaultWaterColor = "#2f6f72";
    private const double DefaultClear = 1.6;

    private static readonly ConditionalWeakTable<Definition, AreaFlows> Readings = [];

    private AreaFlows(JsonElement json)
    {
        if (json.TryGetProperty("smoke", out JsonElement smoke))
        {
            Smoke = new SmokeRules(
                smoke.OptionalText("color") ?? DefaultSmokeColor,
                smoke.OptionalDouble("hides") ?? DefaultHides,
                smoke.OptionalDouble("sight_threshold") ?? DefaultThreshold,
                smoke.OptionalDouble("settles") ?? DefaultSettles);
            SmokeSources = [.. Each(smoke, "sources").Select(source => SmokeOf(source, null, 0))];
        }

        if (json.TryGetProperty("water", out JsonElement water))
        {
            Water = new WaterRules(water.OptionalText("color") ?? DefaultWaterColor, water.OptionalDouble("clear") ?? DefaultClear);
            WaterSources = [.. Each(water, "sources").Select(source => WaterOf(source, null, 0))];
            Fills = [.. Each(water, "fills").Select(fill => FlowBox.Between(fill.GetProperty("min"), fill.GetProperty("max")))];
        }

        if (json.TryGetProperty("wading", out JsonElement wading))
        {
            Wading = new WadingRules(
                wading.OptionalDouble("from") ?? WadingRules.Default.From,
                wading.OptionalDouble("to") ?? WadingRules.Default.To,
                wading.OptionalDouble("speed") ?? WadingRules.Default.Speed);
        }
    }

    /// <summary>Null when nothing smokes there.</summary>
    public SmokeRules? Smoke { get; }

    /// <summary>Null when no water comes there.</summary>
    public WaterRules? Water { get; }

    public WadingRules Wading { get; } = WadingRules.Default;

    public IReadOnlyList<SmokeEmitter> SmokeSources { get; } = [];

    public IReadOnlyList<WaterEmitter> WaterSources { get; } = [];

    /// <summary>Water that stands there when the party first comes.</summary>
    public IReadOnlyList<FlowBox> Fills { get; } = [];

    /// <summary>The flows of <paramref name="area"/>, or null when it has none.</summary>
    public static AreaFlows? Of(Definition area) =>
        area.Json.TryGetProperty(FlowsDomain.FieldName, out JsonElement json)
            ? Readings.GetValue(area, _ => new AreaFlows(json))
            : null;

    /// <summary>A smoke source as <paramref name="json"/> gives it, over <paramref name="was"/> where it leaves a field out.</summary>
    public static SmokeEmitter SmokeOf(JsonElement json, SmokeEmitter? was, long nowMs) =>
        new(
            json.GetProperty("id").GetString()!,
            BoxOf(json, was?.Box),
            json.OptionalDouble("heat") ?? was?.Heat ?? 0,
            json.OptionalDouble("smoke") ?? was?.Smoke ?? 0,
            json.OptionalBoolean("on") ?? true,
            json.OptionalText("fx") ?? was?.Fx,
            Until(json, nowMs));

    /// <summary>A water source as <paramref name="json"/> gives it, over <paramref name="was"/> where it leaves a field out.</summary>
    public static WaterEmitter WaterOf(JsonElement json, WaterEmitter? was, long nowMs) =>
        new(
            json.GetProperty("id").GetString()!,
            BoxOf(json, was?.Box),
            json.OptionalDouble("rate") ?? was?.Rate ?? 0,
            json.OptionalBoolean("on") ?? true,
            json.OptionalText("fx") ?? was?.Fx,
            Until(json, nowMs));

    public static FlowBox BoxOf(JsonElement json, FlowBox? was)
    {
        FlowBox box = was ?? new FlowBox(0, 0, 0, FlowBox.SmallSize, FlowBox.SmallSize, FlowBox.SmallSize);
        if (json.TryGetProperty("pos", out JsonElement pos))
        {
            (double x, double y, double z) = FlowBox.Point(pos);
            box = box with { X = x, Y = y, Z = z };
        }

        if (json.TryGetProperty("size", out JsonElement size))
        {
            (double width, double depth, double height) = FlowBox.Point(size);
            box = box with { Width = width, Depth = depth, Height = height };
        }

        return box;
    }

    private static long? Until(JsonElement json, long nowMs) =>
        json.OptionalDouble("seconds") is double seconds ? nowMs + (long)(seconds * 1000) : null;

    private static IEnumerable<JsonElement> Each(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement list) ? list.EnumerateArray() : [];
}
