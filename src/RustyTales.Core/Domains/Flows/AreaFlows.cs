using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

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

/// <summary>Something in an area that gives smoke, water or flames while it is on.</summary>
/// <param name="Fx">The fx drawn at its middle while it is on, or null.</param>
/// <param name="UntilMs">The simulation time it stops at by itself, or null.</param>
/// <param name="Sound">What is heard at its middle while it is on, or null.</param>
public abstract record FlowSource(string Id, FlowBox Box, bool On, string? Fx, long? UntilMs, FlowSound? Sound)
{
    public bool RunsAt(long nowMs) => On && (UntilMs is not long until || nowMs < until);
}

/// <summary>Something that gives heat and smoke: a fire, a burst steam pipe.</summary>
/// <param name="Heat">Kilowatts.</param>
/// <param name="Smoke">Grams a second.</param>
public sealed record SmokeEmitter(string Id, FlowBox Box, double Heat, double Smoke, bool On, string? Fx = null, long? UntilMs = null, FlowSound? Sound = null)
    : FlowSource(Id, Box, On, Fx, UntilMs, Sound);

/// <summary>Something that gives water, or with a rate below 0 takes it: a burst main, a drain.</summary>
/// <param name="Rate">Litres a second.</param>
public sealed record WaterEmitter(string Id, FlowBox Box, double Rate, bool On, string? Fx = null, long? UntilMs = null, FlowSound? Sound = null)
    : FlowSource(Id, Box, On, Fx, UntilMs, Sound);

/// <summary>Something that keeps burning and lights what it touches: a torch, a brazier, a gas jet.</summary>
/// <param name="Heat">Kilowatts.</param>
public sealed record FireEmitter(string Id, FlowBox Box, double Heat, bool On, string? Fx = null, long? UntilMs = null, FlowSound? Sound = null)
    : FlowSource(Id, Box, On, Fx, UntilMs, Sound)
{
    /// <summary>What a torch in a hand gives.</summary>
    public const double TorchHeat = 3;
}

/// <summary>What an area's smoke looks like and hides.</summary>
/// <param name="Hides">Square metres a gram of it hides.</param>
/// <param name="Threshold">The share of light below which it blocks sight; 0 when it never does.</param>
/// <param name="Settles">Seconds in which half of it is gone from the air by itself.</param>
public sealed record SmokeRules(string Color, double Hides, double Threshold, double Settles);

/// <summary>What an area's water looks like.</summary>
/// <param name="Clear">Metres in which half of the light through it is gone.</param>
/// <param name="Falls">What is heard where it falls on something, or null.</param>
/// <param name="Wade">The sound of a step in it, or null.</param>
public sealed record WaterRules(string Color, double Clear, FlowSound? Falls, string? Wade);

/// <summary>
/// What water does to whoever stands in it: nothing up to <see cref="From"/> deep, and from <see cref="To"/> deep it leaves
/// them <see cref="Speed"/> of their speed and takes them along with <see cref="Carries"/> of its own.
/// </summary>
/// <param name="Drowns">What it does to whoever is under it for too long, or null where nobody drowns.</param>
public sealed record WadingRules(double From, double To, double Speed, double Carries, DrowningRules? Drowns = null)
{
    /// <summary>World units a second below which water moves nobody, so that no one creeps in a pool that is still settling.</summary>
    public const double Still = 0.2;

    public static WadingRules Default { get; } = new(0.12, 1.1, 0.4, 0);

    public Footing At(WaterAt water)
    {
        double deep = Math.Clamp((water.Depth - From) / Math.Max(1e-6, To - From), 0, 1);
        double along = Math.Sqrt((water.FlowX * water.FlowX) + (water.FlowY * water.FlowY)) < Still ? 0 : Carries * deep;
        return new Footing(1 - ((1 - Speed) * deep), along * water.FlowX, along * water.FlowY);
    }
}

/// <summary>What water leaves whoever stands in it.</summary>
/// <param name="Speed">The share of their speed.</param>
/// <param name="AlongX">World units a second it takes them east.</param>
/// <param name="AlongY">World units a second it takes them south.</param>
public readonly record struct Footing(double Speed, double AlongX, double AlongY)
{
    public static Footing Dry { get; } = new(1, 0, 0);

    public bool Carried => AlongX != 0 || AlongY != 0;

    /// <summary>Whether the water takes along whoever walks <paramref name="pace"/> on dry ground faster than they can wade against it.</summary>
    public bool Sweeps(double pace) => Carried && Math.Sqrt((AlongX * AlongX) + (AlongY * AlongY)) > pace * Speed;
}

/// <summary>When fire hurts whoever stands in its heat.</summary>
/// <param name="From">Kilowatts a square metre.</param>
/// <param name="EveryMs">Milliseconds from one time it hurts them to the next.</param>
/// <param name="Sound">What is heard where something burns, or null.</param>
/// <param name="SteamSound">What is heard where water or rain boils off hot surfaces into steam, or null.</param>
public sealed record FireRules(double From, long EveryMs, FlowSound? Sound, FlowSound? SteamSound = null)
{
    /// <summary>The operations it runs on them, in the area's definition.</summary>
    public const string OperationsPath = "$.flows.fire.hurts.operations";

    /// <summary>Whether it hurts in the step that ends at <paramref name="endMs"/>.</summary>
    public bool FallsDueIn(long endMs, long stepMs) => EveryMs > 0 && endMs / EveryMs != (endMs - stepMs) / EveryMs;
}

/// <summary>What charges do in an area.</summary>
/// <param name="Throws">How many times as hard as it would one throws loose things and people.</param>
/// <param name="From">The kilopascals of a front from which it hurts.</param>
/// <param name="Full">The kilopascals from which it does all of the event's damage.</param>
/// <param name="Volume">How loud the Engine's own bang is, 0 for none.</param>
public sealed record BlastRules(double Throws, double From, double Full, double Volume)
{
    /// <summary>World units a second from which a wind throws people, and counts as a hit though its front does not hurt.</summary>
    public const double ThrowingWind = 20;

    /// <summary>The share of a charge's damage that a front of so many kilopascals does.</summary>
    public double Share(double pressure) =>
        pressure < From ? 0 : Full <= From ? 1 : Math.Clamp((pressure - From) / (Full - From), 0, 1);
}

/// <summary>
/// The qualified ID of what a source names in a field. A bare one is of the module of whoever wrote it, be that the area, an
/// event or a script, and has to stay that once it stands in an area of another module.
/// </summary>
internal delegate string FlowNames(string field, string id);

/// <summary>An area's <c>flows</c> block, read: what smokes, burns and is wet there before anyone comes, and what that does.</summary>
public sealed class AreaFlows
{
    public const double DefaultThreshold = 0.2;
    private const string DefaultSmokeColor = "#55555c";
    private const double DefaultHides = 8.7;

    /// <summary>Seconds in which half of the smoke in still air settles.</summary>
    public const double DefaultSettles = 1200;
    private const string DefaultWaterColor = "#2f6f72";
    private const double DefaultClear = 1.6;

    /// <summary>Kilowatts a square metre that hurt within seconds.</summary>
    public const double DefaultFireHurts = 5;
    public const double DefaultFireEvery = 0.5;

    public const double DefaultThrows = 2.5;

    /// <summary>Kilopascals that knock people down, and those that few live through.</summary>
    public const double DefaultBlastHurts = 7;
    public const double DefaultBlastFull = 70;
    private const double MillisecondsPerSecond = 1000;

    private static readonly ConditionalWeakTable<Definition, AreaFlows> Readings = [];

    private AreaFlows(Definition area, JsonElement json)
    {
        if (json.TryGetProperty("smoke", out JsonElement smoke))
        {
            Smoke = new SmokeRules(
                smoke.OptionalText("color") ?? DefaultSmokeColor,
                smoke.OptionalDouble("hides") ?? DefaultHides,
                smoke.OptionalDouble("sight_threshold") ?? DefaultThreshold,
                smoke.OptionalDouble("settles") ?? DefaultSettles);
            SmokeSources = [.. Each(smoke, "sources").Select((source, i) => SmokeOf(source, null, 0, Written(area, $"$.flows.smoke.sources[{i}]")))];
        }

        if (json.TryGetProperty("water", out JsonElement water))
        {
            Water = new WaterRules(water.OptionalText("color") ?? DefaultWaterColor, water.OptionalDouble("clear") ?? DefaultClear, FlowSound.Of(water, "fall_sound", Written(area, "$.flows.water")), water.OptionalText("wade"));
            WaterSources = [.. Each(water, "sources").Select((source, i) => WaterOf(source, null, 0, Written(area, $"$.flows.water.sources[{i}]")))];
            Fills = [.. Each(water, "fills").Select(fill => FlowBox.Between(fill.GetProperty("min"), fill.GetProperty("max")))];
        }

        if (json.TryGetProperty("fire", out JsonElement fire))
        {
            JsonElement? hurts = Part(fire, "hurts");
            Fire = new FireRules(
                hurts?.OptionalDouble("from") ?? DefaultFireHurts,
                hurts is null ? 0 : (long)((hurts?.OptionalDouble("every") ?? DefaultFireEvery) * MillisecondsPerSecond),
                FlowSound.Of(fire, "sound", Written(area, "$.flows.fire")),
                FlowSound.Of(fire, "steam_sound", Written(area, "$.flows.fire")));
            FireSources = [.. Each(fire, "sources").Select((source, i) => FireOf(source, null, 0, Written(area, $"$.flows.fire.sources[{i}]")))];
            FireCovers = [.. Each(fire, "covers").Select(FuelCover.Of)];
        }

        if (json.TryGetProperty("wind", out JsonElement wind) && wind.ValueKind == JsonValueKind.Array && wind.GetArrayLength() == 3)
        {
            Wind = FlowBox.Point(wind);
        }

        if (json.TryGetProperty("blasts", out JsonElement blasts))
        {
            JsonElement? hurts = Part(blasts, "hurts");
            Blasts = new BlastRules(
                blasts.OptionalDouble("throws") ?? DefaultThrows,
                hurts?.OptionalDouble("from") ?? DefaultBlastHurts,
                hurts?.OptionalDouble("full") ?? DefaultBlastFull,
                blasts.OptionalDouble("volume") ?? 1);
        }

        if (json.TryGetProperty("wading", out JsonElement wading))
        {
            Wading = new WadingRules(
                wading.OptionalDouble("from") ?? WadingRules.Default.From,
                wading.OptionalDouble("to") ?? WadingRules.Default.To,
                wading.OptionalDouble("speed") ?? WadingRules.Default.Speed,
                wading.OptionalDouble("carries") ?? WadingRules.Default.Carries,
                Part(wading, "drowns") is JsonElement drowns
                    ? new DrowningRules(Milliseconds(drowns, "after", DrowningRules.DefaultAfter), Milliseconds(drowns, "every", DrowningRules.DefaultEvery))
                    : null);
        }
    }

    /// <summary>Null when nothing smokes there.</summary>
    public SmokeRules? Smoke { get; }

    /// <summary>Null when no water comes there.</summary>
    public WaterRules? Water { get; }

    /// <summary>Null when nothing burns there.</summary>
    public FireRules? Fire { get; }

    /// <summary>Null when a charge there is only what its event's radius says.</summary>
    public BlastRules? Blasts { get; }

    public WadingRules Wading { get; } = WadingRules.Default;

    public IReadOnlyList<SmokeEmitter> SmokeSources { get; } = [];

    public IReadOnlyList<WaterEmitter> WaterSources { get; } = [];

    public IReadOnlyList<FireEmitter> FireSources { get; } = [];

    /// <summary>Unlit fuel covers (oil/accelerant spills) lying there when the party first comes.</summary>
    public IReadOnlyList<FuelCover> FireCovers { get; } = [];

    /// <summary>Optional outside wind vector [east, south, up] in m/s for this area's flows.</summary>
    public (double East, double South, double Up)? Wind { get; }

    /// <summary>Water that stands there when the party first comes.</summary>
    public IReadOnlyList<FlowBox> Fills { get; } = [];

    /// <summary>The flows of <paramref name="area"/>, or null when it has none.</summary>
    public static AreaFlows? Of(Definition area) =>
        area.Json.TryGetProperty(FlowsDomain.FieldName, out JsonElement json)
            ? Readings.GetValue(area, _ => new AreaFlows(area, json))
            : null;

    /// <summary>What the names mean that stand at a path of the area: a module that extends it may have written them.</summary>
    private static FlowNames Written(Definition area, string at) => (field, id) =>
        id.Contains(':', StringComparison.Ordinal) ? id : $"{area.References.FirstOrDefault(site => site.JsonPath == $"{at}.{field}")?.SourceModule ?? area.Module}:{id}";

    /// <summary>A smoke source as <paramref name="json"/> gives it, over <paramref name="was"/> where it leaves a field out.</summary>
    internal static SmokeEmitter SmokeOf(JsonElement json, SmokeEmitter? was, long nowMs, FlowNames names) =>
        new(
            json.GetProperty("id").GetString()!,
            BoxOf(json, was?.Box),
            json.OptionalDouble("heat") ?? was?.Heat ?? 0,
            json.OptionalDouble("smoke") ?? was?.Smoke ?? 0,
            json.OptionalBoolean("on") ?? true,
            json.OptionalText("fx") is string fx ? names("fx", fx) : was?.Fx,
            Until(json, nowMs),
            FlowSound.Of(json, "sound", names) ?? was?.Sound);

    /// <summary>A water source as <paramref name="json"/> gives it, over <paramref name="was"/> where it leaves a field out.</summary>
    internal static WaterEmitter WaterOf(JsonElement json, WaterEmitter? was, long nowMs, FlowNames names) =>
        new(
            json.GetProperty("id").GetString()!,
            BoxOf(json, was?.Box),
            json.OptionalDouble("rate") ?? was?.Rate ?? 0,
            json.OptionalBoolean("on") ?? true,
            json.OptionalText("fx") is string fx ? names("fx", fx) : was?.Fx,
            Until(json, nowMs),
            FlowSound.Of(json, "sound", names) ?? was?.Sound);

    /// <summary>A fire source as <paramref name="json"/> gives it, over <paramref name="was"/> where it leaves a field out.</summary>
    internal static FireEmitter FireOf(JsonElement json, FireEmitter? was, long nowMs, FlowNames names) =>
        new(
            json.GetProperty("id").GetString()!,
            BoxOf(json, was?.Box),
            json.OptionalDouble("heat") ?? was?.Heat ?? FireEmitter.TorchHeat,
            json.OptionalBoolean("on") ?? true,
            json.OptionalText("fx") is string fx ? names("fx", fx) : was?.Fx,
            Until(json, nowMs),
            FlowSound.Of(json, "sound", names) ?? was?.Sound);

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
        json.OptionalDouble("seconds") is double seconds ? nowMs + (long)(seconds * MillisecondsPerSecond) : null;

    private static long Milliseconds(JsonElement json, string field, double otherwise) =>
        Math.Max(1, (long)((json.OptionalDouble(field) ?? otherwise) * MillisecondsPerSecond));

    private static JsonElement? Part(JsonElement json, string field) => json.TryGetProperty(field, out JsonElement part) ? part : null;

    private static IEnumerable<JsonElement> Each(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement list) ? list.EnumerateArray() : [];
}
