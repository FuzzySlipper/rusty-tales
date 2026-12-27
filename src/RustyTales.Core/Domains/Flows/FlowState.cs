using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Flows;

/// <summary>Smoke and heat let into the air of a box at once.</summary>
/// <param name="Smoke">Grams.</param>
/// <param name="Heat">Kilojoules.</param>
public sealed record SmokeBurst(FlowBox Box, double Smoke, double Heat);

/// <summary>Water put into a box at once, or with less than 0 taken out of it.</summary>
public sealed record WaterPour(FlowBox Box, double Litres)
{
    public static WaterPour Of(JsonElement json) => new(AreaFlows.BoxOf(json, null), json.GetProperty("litres").GetDouble());
}

/// <summary>Flames that fill a box at once.</summary>
/// <param name="Heat">Kilojoules.</param>
/// <param name="Seconds">How long what they leave on the ground burns on, about.</param>
/// <param name="Seed">What the host lays it out by.</param>
public sealed record FireBurst(FlowBox Box, double Heat, double Seconds, ulong Seed)
{
    /// <summary>Kilojoules in a cubic unit of flames: a third of what the best mix of gas and air has.</summary>
    public const double DefaultHeat = 1000;

    /// <summary>Seconds of burning that light boards.</summary>
    public const double DefaultSeconds = 5;
}

/// <summary>Unlit flammable fuel (oil/accelerant) spilled over solid voxels in a box.</summary>
public sealed record FuelCover(FlowBox Box, double Seconds)
{
    /// <summary>Default seconds spilled oil burns once ignited.</summary>
    public const double DefaultSeconds = 10;

    public static FuelCover Of(JsonElement json) => new(AreaFlows.BoxOf(json, null), json.OptionalDouble("seconds") ?? DefaultSeconds);
}

/// <summary>A charge that goes off.</summary>
/// <param name="Event">The <c>blast</c> event it belongs to, which says what it does to whom.</param>
/// <param name="By">The body it was, or null.</param>
/// <param name="Kilograms">Of TNT.</param>
/// <param name="Smoke">Grams of smoke it leaves.</param>
/// <param name="Lights">How far it throws burning fuel, in world units.</param>
/// <param name="Seed">What the host throws it about by.</param>
public sealed record BlastCharge(Definition Event, WorldPoint At, string? By, double Kilograms, double Smoke, double Lights, ulong Seed)
{
    /// <summary>The occupant ID spared when <c>hits_self</c> is false, traded across squad leader swaps so immunity stays with the originating person.</summary>
    internal string? SelfOccupant { get; set; } = By;

    /// <summary>Whom it came to, by the ID the world knows them by, whether it hurt them, and the highest damage share applied so a growing front pays only the rest.</summary>
    internal Dictionary<string, (bool Hurt, double Share)> Struck { get; } = new(StringComparer.Ordinal);

    /// <summary>The full unscaled blast damage roll per permanent character ID, retained across growing-front tellings and squad swaps so a front never rerolls dice.</summary>
    internal Dictionary<string, decimal> RolledWhole { get; } = new(StringComparer.Ordinal);

    /// <summary>The <c>charge</c> field of the event.</summary>
    internal static Field Field { get; } = new(
        "charge",
        new ObjectKind(
        [
            new("kilograms", new NumberKind(), true, "What it weighs, in TNT: a firecracker 0.001, a hand grenade 0.1, a propane bottle 1, a satchel charge 9."),
            new("smoke", new NumberKind(), false, "Grams of smoke it leaves, which show with flows.smoke: one hazes a small room, ten fill it (default 0)."),
            new("lights", new NumberKind(), false, "How far it throws burning fuel, in world units, which lights what burns there (default 0: it lights nothing)."),
        ]),
        false,
        "What goes off, in an area with flows.blasts. Its front runs through rooms, doors and holes, turns round corners and breaks what its surface's \"stands\" does not hold. "
        + "Whoever it comes to is hurt by its pressure and not by their distance: radius, falloff and sight count only where it cannot run, such as in tales play.");
}

/// <summary>A front of a charge that came to someone, as the host that runs it saw: every one, its echoes and those too weak to feel too.</summary>
/// <param name="Occupant">Who, by the ID the world knows them by.</param>
/// <param name="Pressure">The most over the air outside, in kilopascals.</param>
/// <param name="Wind">The fastest the air went by, in world units a second.</param>
/// <param name="Before">When a front grew after an earlier telling, the peak in kilopascals that was told before; 0 for a new front.</param>
public sealed record BlastFront(string Occupant, BlastCharge Charge, double Pressure, double Wind, double Before = 0);

/// <summary>What the air a charge drives does to someone while it goes by, which is longer than its front takes.</summary>
/// <param name="X">How much faster it makes them go east, in world units a second.</param>
/// <param name="Y">The same south.</param>
public sealed record BlastPush(string Occupant, BlastCharge Charge, double X, double Y);

/// <summary>A box of an area's voxels, by its lowest and the size: X east, Y up, Z south.</summary>
public readonly record struct VoxelBox(int X, int Y, int Z, int Width, int Height, int Depth);

/// <summary>What play made of one area's smoke, water and fire.</summary>
public sealed class AreaFlowState
{
    /// <summary>The smoke sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, SmokeEmitter> Smoke { get; } = new(StringComparer.Ordinal);

    /// <summary>The water sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, WaterEmitter> Water { get; } = new(StringComparer.Ordinal);

    /// <summary>The fire sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, FireEmitter> Fire { get; } = new(StringComparer.Ordinal);

    /// <summary>The voxels that burned when the host last looked, for it to light again when the area is next shown.</summary>
    public IReadOnlyList<VoxelBox> Burning { get; set; } = [];

    /// <summary>Bytes a wet cell takes in <see cref="Standing"/>: its number, its voxel's and its cubic metres.</summary>
    public const int StandingCell = sizeof(uint) + sizeof(uint) + sizeof(double);

    /// <summary>The water that stood there when the host last looked, as the host writes it, cell by cell; null until it first ran.</summary>
    public byte[]? Standing { get; set; }

    /// <summary>Bytes a cell with smoke or warmth takes in <see cref="Air"/>: its number, its grams and its joules.</summary>
    public const int AirCell = sizeof(uint) + sizeof(float) + sizeof(float);

    /// <summary>The smoke and the warmth in the air when the host last looked, as the host writes them, cell by cell; null where it was clear.</summary>
    public byte[]? Air { get; set; }

    /// <summary>The clock when it looked. Smoke nobody is with thins out from then on.</summary>
    public long AirAtMs { get; set; }

    /// <summary>Puffs the host has not let in yet. Not saved.</summary>
    public List<SmokeBurst> Puffs { get; } = [];

    /// <summary>Pours the host has not put in yet: those into an area the party is not in wait for them.</summary>
    public List<WaterPour> Pours { get; } = [];

    /// <summary>Flames the host has not let loose yet. Not saved, as those under it are not.</summary>
    public List<FireBurst> Flares { get; } = [];

    /// <summary>Unlit fuel covers queued for the host to apply (including cross-area spills). Saved.</summary>
    public List<FuelCover> Covers { get; } = [];

    /// <summary>Unlit fuel covers currently lying on voxels (not yet burned off), restored on reload. Saved.</summary>
    public List<FuelCover> UnlitCovers { get; } = [];

    /// <summary>Whether authored <c>area.flows.fire.covers</c> have been seeded into the area already. Saved.</summary>
    public bool CoversSeeded { get; set; }

    /// <summary>Runtime outside wind override [east, south, up] in m/s set by <c>set_wind</c>/<c>set_flows</c>, or null for authored. Saved.</summary>
    public (double East, double South, double Up)? Wind { get; set; }

    /// <summary>Water the host has not put fires out with yet.</summary>
    public List<WaterPour> Douses { get; } = [];

    /// <summary>Charges the host has not set off yet.</summary>
    public List<BlastCharge> Charges { get; } = [];

    /// <summary>Charges whose fronts have already struck someone here, kept briefly so leader swaps trade their <see cref="BlastCharge.Struck"/> entries. Not saved.</summary>
    internal List<(BlastCharge Charge, long SeenMs)> StruckCharges { get; } = [];

    /// <summary>The fronts that came to someone since the last step, which does what they do.</summary>
    public List<BlastFront> Fronts { get; } = [];

    /// <summary>What the air of charges did to someone since the last step.</summary>
    public List<BlastPush> Pushes { get; } = [];

    /// <summary>Those whom a blast threw and who still slide, by the ID the world knows them by: how fast east and south.</summary>
    public SortedDictionary<string, (double X, double Y)> Thrown { get; } = new(StringComparer.Ordinal);

    /// <summary>How long the head of everyone who is under water has been there, in milliseconds, by the ID the world knows them by. Only where someone may drown.</summary>
    public SortedDictionary<string, long> Under { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether a save has anything to keep of it.</summary>
    public bool Changed => Smoke.Count > 0 || Water.Count > 0 || Fire.Count > 0 || Burning.Count > 0 || Pours.Count > 0 || Covers.Count > 0 || UnlitCovers.Count > 0 || CoversSeeded || Wind is not null || Standing is not null || Air is not null || Under.Count > 0;
}

public sealed class FlowState
{
    /// <summary>By the area's qualified ID.</summary>
    public SortedDictionary<string, AreaFlowState> Areas { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Brings <see cref="AreaFlowState.Standing"/>, <see cref="AreaFlowState.Air"/> and <see cref="AreaFlowState.Burning"/> up to date before a save. The host
    /// that runs the area sets it; not saved.
    /// </summary>
    public Action? Keep { get; set; }

    /// <summary>Has the host bring them up to date for the last time: the rooms that all of it runs through are about to go.</summary>
    public void LetGo()
    {
        Keep?.Invoke();
        Keep = null;
    }

    public AreaFlowState For(Definition area)
    {
        if (!Areas.TryGetValue(area.QualifiedId, out AreaFlowState? state))
        {
            Areas[area.QualifiedId] = state = new AreaFlowState();
        }

        return state;
    }

    /// <summary>All of an area's smoke sources as they are now.</summary>
    public IEnumerable<SmokeEmitter> SmokeIn(Definition area) => Now(AreaFlows.Of(area)?.SmokeSources, Areas.GetValueOrDefault(area.QualifiedId)?.Smoke);

    /// <summary>All of an area's water sources as they are now.</summary>
    public IEnumerable<WaterEmitter> WaterIn(Definition area) => Now(AreaFlows.Of(area)?.WaterSources, Areas.GetValueOrDefault(area.QualifiedId)?.Water);

    /// <summary>All of an area's fire sources as they are now.</summary>
    public IEnumerable<FireEmitter> FireIn(Definition area) => Now(AreaFlows.Of(area)?.FireSources, Areas.GetValueOrDefault(area.QualifiedId)?.Fire);

    /// <summary>All that gives smoke, water or fire in an area as it is now.</summary>
    public IEnumerable<FlowSource> SourcesIn(Definition area) => [.. SmokeIn(area), .. WaterIn(area), .. FireIn(area)];

    private static IEnumerable<T> Now<T>(IReadOnlyList<T>? authored, SortedDictionary<string, T>? changed)
        where T : FlowSource =>
        changed is null ? authored ?? [] : (authored ?? []).Where(source => !changed.ContainsKey(source.Id)).Concat(changed.Values);
}

/// <summary>
/// Saves the sources play changed, the water that stands, the smoke in the air, what burns and what is still to be poured
/// in, beside the voxels they run through. A blast is not saved: it is over in two seconds.
/// </summary>
public static class FlowSaves
{
    /// <summary>Writes nothing where nothing flows.</summary>
    public static void Write(Utf8JsonWriter writer, FlowState state)
    {
        state.Keep?.Invoke();
        List<KeyValuePair<string, AreaFlowState>> kept = [.. state.Areas.Where(area => area.Value.Changed)];
        if (kept.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(FlowsDomain.FieldName);
        foreach ((string area, AreaFlowState flows) in kept)
        {
            writer.WriteStartObject(area);
            WriteSources(writer, "smoke", flows.Smoke.Values, source =>
            {
                writer.WriteNumber("heat", source.Heat);
                writer.WriteNumber("smoke", source.Smoke);
            });
            WriteSources(writer, "water", flows.Water.Values, source => writer.WriteNumber("rate", source.Rate));
            WriteSources(writer, "fire", flows.Fire.Values, source => writer.WriteNumber("heat", source.Heat));
            if (flows.Burning.Count > 0)
            {
                writer.WriteStartArray("burning");
                foreach (VoxelBox box in flows.Burning)
                {
                    writer.WriteStartArray();
                    foreach (int number in (int[])[box.X, box.Y, box.Z, box.Width, box.Height, box.Depth])
                    {
                        writer.WriteNumberValue(number);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndArray();
            }

            if (flows.Pours.Count > 0)
            {
                writer.WriteStartArray("pours");
                foreach (WaterPour pour in flows.Pours)
                {
                    writer.WriteStartObject();
                    WriteBox(writer, pour.Box);
                    writer.WriteNumber("litres", pour.Litres);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            WriteCovers(writer, "covers", flows.Covers);
            WriteCovers(writer, "unlit_covers", flows.UnlitCovers);
            if (flows.CoversSeeded)
            {
                writer.WriteBoolean("covers_seeded", true);
            }

            if (flows.Wind is (double wx, double wy, double wz))
            {
                WritePoint(writer, "wind", wx, wy, wz);
            }

            if (flows.Standing is byte[] standing)
            {
                writer.WriteBase64String("standing", standing);
            }

            if (flows.Air is byte[] air)
            {
                writer.WriteBase64String("air", air);
                writer.WriteNumber("air_at", flows.AirAtMs);
            }

            if (flows.Under.Count > 0)
            {
                writer.WriteStartObject("under");
                foreach ((string who, long ms) in flows.Under)
                {
                    writer.WriteNumber(who, ms);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads what <see cref="Write"/> wrote among the fields of <paramref name="json"/>.</summary>
    public static void Read(JsonElement json, FlowState state, StateReadContext context)
    {
        if (!json.TryGetProperty(FlowsDomain.FieldName, out JsonElement areas))
        {
            return;
        }

        const string root = $"$.{FlowsDomain.FieldName}";
        if (areas.ValueKind != JsonValueKind.Object)
        {
            context.Dropped(root, "The smoke, water and fire of a save are an object of areas.");
            return;
        }

        foreach (JsonProperty entry in areas.EnumerateObject())
        {
            string path = $"{root}['{entry.Name}']";
            if (context.Definitions.Find(DefinitionTypes.Area.Name, entry.Name) is not Definition area || AreaFlows.Of(area) is null)
            {
                context.Dropped(path, $"'{entry.Name}' is not an area with \"flows\" in the loaded modules.");
                continue;
            }

            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                context.Dropped(path, "The smoke, water and fire of an area are an object.");
                continue;
            }

            AreaFlowState flows = state.For(area);
            foreach (JsonElement source in Fitting(entry.Value, "smoke", FlowsDomain.SavedSmokeKind, path, context))
            {
                SmokeEmitter read = AreaFlows.SmokeOf(source, null, 0, (_, id) => id) with { UntilMs = UntilOf(source) };
                flows.Smoke[read.Id] = read;
            }

            foreach (JsonElement source in Fitting(entry.Value, "water", FlowsDomain.SavedWaterKind, path, context))
            {
                WaterEmitter read = AreaFlows.WaterOf(source, null, 0, (_, id) => id) with { UntilMs = UntilOf(source) };
                flows.Water[read.Id] = read;
            }

            foreach (JsonElement source in Fitting(entry.Value, "fire", Fires.SavedKind, path, context))
            {
                FireEmitter read = AreaFlows.FireOf(source, null, 0, (_, id) => id) with { UntilMs = UntilOf(source) };
                flows.Fire[read.Id] = read;
            }

            flows.Burning = [.. Fitting(entry.Value, "burning", Fires.SavedBurningKind, path, context, SizeError).Select(BoxOf)];
            flows.Pours.AddRange(Fitting(entry.Value, "pours", FlowsDomain.PourKind, path, context).Select(WaterPour.Of));
            flows.Covers.AddRange(Fitting(entry.Value, "covers", Fires.CoverKind, path, context).Select(FuelCover.Of));
            flows.UnlitCovers.AddRange(Fitting(entry.Value, "unlit_covers", Fires.CoverKind, path, context).Select(FuelCover.Of));
            if (entry.Value.TryGetProperty("covers_seeded", out JsonElement seededEl) && seededEl.ValueKind == JsonValueKind.True)
            {
                flows.CoversSeeded = true;
            }

            if (entry.Value.TryGetProperty("wind", out JsonElement windEl))
            {
                if (FlowFields.PointKind.ShapeError(windEl, "wind") is string windErr)
                {
                    context.Dropped($"{path}.wind", $"{windErr}.");
                }
                else
                {
                    flows.Wind = FlowBox.Point(windEl);
                }
            }
            flows.Standing = Cells(entry.Value, "standing", AreaFlowState.StandingCell, path, "The water that stood here is damaged, so it stands as the area says.", context);
            const string clear = "The smoke that hung here is damaged, so the air is clear.";
            if (Cells(entry.Value, "air", AreaFlowState.AirCell, path, clear, context) is byte[] air)
            {
                if (entry.Value.TryGetProperty("air_at", out JsonElement at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out long looked))
                {
                    (flows.Air, flows.AirAtMs) = (air, looked);
                }
                else
                {
                    context.Dropped($"{path}.air_at", clear);
                }
            }

            ReadUnder(entry.Value, flows, path, context);
        }
    }

    /// <summary>Reads who was under water, and for how long. Whoever's time is damaged has all their air again.</summary>
    private static void ReadUnder(JsonElement json, AreaFlowState flows, string path, StateReadContext context)
    {
        if (!json.TryGetProperty("under", out JsonElement under))
        {
            return;
        }

        if (under.ValueKind != JsonValueKind.Object)
        {
            context.Dropped($"{path}.under", "How long everyone has been under water is damaged, so they have all their air.");
            return;
        }

        foreach (JsonProperty one in under.EnumerateObject())
        {
            if (one.Value.ValueKind == JsonValueKind.Number && one.Value.TryGetInt64(out long ms) && ms > 0)
            {
                flows.Under[one.Name] = ms;
            }
            else
            {
                context.Dropped($"{path}.under['{one.Name}']", "How long they have been under water is damaged, so they have all their air.");
            }
        }
    }

    /// <summary>What a host wrote cell by cell, <paramref name="size"/> bytes each, or null where nothing is saved or it is damaged, which is reported.</summary>
    private static byte[]? Cells(JsonElement json, string field, int size, string path, string damaged, StateReadContext context)
    {
        if (!json.TryGetProperty(field, out JsonElement packed))
        {
            return null;
        }

        if (packed.ValueKind == JsonValueKind.String && packed.TryGetBytesFromBase64(out byte[]? cells) && cells.Length % size == 0)
        {
            return cells;
        }

        context.Dropped($"{path}.{field}", damaged);
        return null;
    }

    /// <summary>The entries of a saved list that have the shape of <paramref name="kind"/>. The others are reported and left out.</summary>
    /// <param name="error">What else is wrong with an entry of that shape, or null.</param>
    private static IEnumerable<JsonElement> Fitting(
        JsonElement json,
        string field,
        FieldKind kind,
        string path,
        StateReadContext context,
        Func<JsonElement, string?>? error = null)
    {
        if (!json.TryGetProperty(field, out JsonElement list))
        {
            yield break;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            context.Dropped($"{path}.{field}", $"'{field}' is a list.");
            yield break;
        }

        int index = 0;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            string at = $"{path}.{field}[{index++}]";
            if ((kind.ShapeError(entry, field) ?? error?.Invoke(entry)) is string problem)
            {
                context.Dropped(at, $"{problem}.");
                continue;
            }

            yield return entry;
        }
    }

    private static string? SizeError(JsonElement numbers) =>
        numbers.EnumerateArray().Skip(3).All(size => size.GetInt32() > 0) ? null : "A box that burned is at least a voxel wide, high and deep";

    private static VoxelBox BoxOf(JsonElement numbers) =>
        new(numbers[0].GetInt32(), numbers[1].GetInt32(), numbers[2].GetInt32(), numbers[3].GetInt32(), numbers[4].GetInt32(), numbers[5].GetInt32());

    private static long? UntilOf(JsonElement source) => source.OptionalDouble("until_ms") is double until ? (long)until : null;

    private static void WriteSources<T>(Utf8JsonWriter writer, string field, IReadOnlyCollection<T> sources, Action<T> rest)
        where T : FlowSource
    {
        if (sources.Count == 0)
        {
            return;
        }

        writer.WriteStartArray(field);
        foreach (T source in sources)
        {
            writer.WriteStartObject();
            WriteSource(writer, source);
            rest(source);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteSource(Utf8JsonWriter writer, FlowSource source)
    {
        writer.WriteString("id", source.Id);
        WriteBox(writer, source.Box);
        writer.WriteBoolean("on", source.On);
        if (source.Fx is string fx)
        {
            writer.WriteString("fx", fx);
        }

        source.Sound?.Write(writer, "sound");

        if (source.UntilMs is long until)
        {
            writer.WriteNumber("until_ms", until);
        }
    }

    private static void WriteCovers(Utf8JsonWriter writer, string field, IReadOnlyCollection<FuelCover> covers)
    {
        if (covers.Count == 0)
        {
            return;
        }

        writer.WriteStartArray(field);
        foreach (FuelCover cover in covers)
        {
            writer.WriteStartObject();
            WriteBox(writer, cover.Box);
            writer.WriteNumber("seconds", cover.Seconds);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteBox(Utf8JsonWriter writer, FlowBox box)
    {
        WritePoint(writer, "pos", box.X, box.Y, box.Z);
        WritePoint(writer, "size", box.Width, box.Depth, box.Height);
    }

    private static void WritePoint(Utf8JsonWriter writer, string name, double x, double y, double z)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(x);
        writer.WriteNumberValue(y);
        writer.WriteNumberValue(z);
        writer.WriteEndArray();
    }
}
