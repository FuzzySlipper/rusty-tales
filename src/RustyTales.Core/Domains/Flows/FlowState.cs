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

/// <summary>What play made of one area's smoke and water.</summary>
public sealed class AreaFlowState
{
    /// <summary>The smoke sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, SmokeEmitter> Smoke { get; } = new(StringComparer.Ordinal);

    /// <summary>The water sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, WaterEmitter> Water { get; } = new(StringComparer.Ordinal);

    /// <summary>Bytes a wet cell takes in <see cref="Standing"/>: its number, its voxel's and its cubic metres.</summary>
    public const int StandingCell = sizeof(uint) + sizeof(uint) + sizeof(double);

    /// <summary>The water that stood there when the host last looked, as the host writes it, cell by cell; null until it first ran.</summary>
    public byte[]? Standing { get; set; }

    /// <summary>Puffs the host has not let in yet. Not saved.</summary>
    public List<SmokeBurst> Puffs { get; } = [];

    /// <summary>Pours the host has not put in yet: those into an area the party is not in wait for them.</summary>
    public List<WaterPour> Pours { get; } = [];
}

public sealed class FlowState
{
    /// <summary>By the area's qualified ID.</summary>
    public SortedDictionary<string, AreaFlowState> Areas { get; } = new(StringComparer.Ordinal);

    /// <summary>Brings <see cref="AreaFlowState.Standing"/> up to date before a save. The host that runs the area sets it; not saved.</summary>
    public Action? KeepStanding { get; set; }

    public AreaFlowState For(Definition area)
    {
        if (!Areas.TryGetValue(area.QualifiedId, out AreaFlowState? state))
        {
            Areas[area.QualifiedId] = state = new AreaFlowState();
        }

        return state;
    }

    /// <summary>All of an area's smoke sources as they are now.</summary>
    public IEnumerable<SmokeEmitter> SmokeIn(Definition area)
    {
        SortedDictionary<string, SmokeEmitter>? changed = Areas.GetValueOrDefault(area.QualifiedId)?.Smoke;
        IEnumerable<SmokeEmitter> authored = AreaFlows.Of(area)?.SmokeSources ?? [];
        return changed is null ? authored : authored.Where(source => !changed.ContainsKey(source.Id)).Concat(changed.Values);
    }

    /// <summary>All of an area's water sources as they are now.</summary>
    public IEnumerable<WaterEmitter> WaterIn(Definition area)
    {
        SortedDictionary<string, WaterEmitter>? changed = Areas.GetValueOrDefault(area.QualifiedId)?.Water;
        IEnumerable<WaterEmitter> authored = AreaFlows.Of(area)?.WaterSources ?? [];
        return changed is null ? authored : authored.Where(source => !changed.ContainsKey(source.Id)).Concat(changed.Values);
    }
}

/// <summary>Saves the sources play changed, the water that stands and what is still to be poured in, beside the voxels they run through. Smoke in the air is not saved.</summary>
public static class FlowSaves
{
    /// <summary>Writes nothing where nothing flows.</summary>
    public static void Write(Utf8JsonWriter writer, FlowState state)
    {
        state.KeepStanding?.Invoke();
        List<KeyValuePair<string, AreaFlowState>> kept = [.. state.Areas.Where(area => area.Value.Smoke.Count > 0 || area.Value.Water.Count > 0 || area.Value.Pours.Count > 0 || area.Value.Standing is not null)];
        if (kept.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(FlowsDomain.FieldName);
        foreach ((string area, AreaFlowState flows) in kept)
        {
            writer.WriteStartObject(area);
            if (flows.Smoke.Count > 0)
            {
                writer.WriteStartArray("smoke");
                foreach (SmokeEmitter source in flows.Smoke.Values)
                {
                    writer.WriteStartObject();
                    WriteSource(writer, source);
                    writer.WriteNumber("heat", source.Heat);
                    writer.WriteNumber("smoke", source.Smoke);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (flows.Water.Count > 0)
            {
                writer.WriteStartArray("water");
                foreach (WaterEmitter source in flows.Water.Values)
                {
                    writer.WriteStartObject();
                    WriteSource(writer, source);
                    writer.WriteNumber("rate", source.Rate);
                    writer.WriteEndObject();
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

            if (flows.Standing is byte[] standing)
            {
                writer.WriteBase64String("standing", standing);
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
            context.Dropped(root, "The smoke and water of a save are an object of areas.");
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
                context.Dropped(path, "The smoke and water of an area are an object.");
                continue;
            }

            AreaFlowState flows = state.For(area);
            foreach (JsonElement source in Fitting(entry.Value, "smoke", FlowsDomain.SavedSmokeKind, path, context))
            {
                SmokeEmitter read = AreaFlows.SmokeOf(source, null, 0) with { UntilMs = UntilOf(source) };
                flows.Smoke[read.Id] = read;
            }

            foreach (JsonElement source in Fitting(entry.Value, "water", FlowsDomain.SavedWaterKind, path, context))
            {
                WaterEmitter read = AreaFlows.WaterOf(source, null, 0) with { UntilMs = UntilOf(source) };
                flows.Water[read.Id] = read;
            }

            flows.Pours.AddRange(Fitting(entry.Value, "pours", FlowsDomain.PourKind, path, context).Select(WaterPour.Of));
            if (entry.Value.TryGetProperty("standing", out JsonElement standing))
            {
                if (standing.ValueKind == JsonValueKind.String && standing.TryGetBytesFromBase64(out byte[]? cells) && cells.Length % AreaFlowState.StandingCell == 0)
                {
                    flows.Standing = cells;
                }
                else
                {
                    context.Dropped($"{path}.standing", "The water that stood here is damaged, so it stands as the area says.");
                }
            }
        }
    }

    /// <summary>The entries of a saved list that have the shape of <paramref name="kind"/>. The others are reported and left out.</summary>
    private static IEnumerable<JsonElement> Fitting(JsonElement json, string field, ObjectKind kind, string path, StateReadContext context)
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
            if (kind.ShapeError(entry, field) is string problem)
            {
                context.Dropped(at, $"{problem}.");
                continue;
            }

            yield return entry;
        }
    }

    private static long? UntilOf(JsonElement source) => source.OptionalDouble("until_ms") is double until ? (long)until : null;

    private static void WriteSource(Utf8JsonWriter writer, FlowSource source)
    {
        writer.WriteString("id", source.Id);
        WriteBox(writer, source.Box);
        writer.WriteBoolean("on", source.On);
        if (source.Fx is string fx)
        {
            writer.WriteString("fx", fx);
        }

        if (source.UntilMs is long until)
        {
            writer.WriteNumber("until_ms", until);
        }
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
