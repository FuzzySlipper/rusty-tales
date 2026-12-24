using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Flows;

/// <summary>Smoke and heat let into the air of a box at once.</summary>
/// <param name="Smoke">Grams.</param>
/// <param name="Heat">Kilojoules.</param>
public sealed record SmokeBurst(FlowBox Box, double Smoke, double Heat);

/// <summary>Water put into a box at once, or with less than 0 taken out of it.</summary>
public sealed record WaterPour(FlowBox Box, double Litres);

/// <summary>What play made of one area's smoke and water.</summary>
public sealed class AreaFlowState
{
    /// <summary>The smoke sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, SmokeEmitter> Smoke { get; } = new(StringComparer.Ordinal);

    /// <summary>The water sources play added or changed, by ID; the others are as the area says.</summary>
    public SortedDictionary<string, WaterEmitter> Water { get; } = new(StringComparer.Ordinal);

    /// <summary>The water that stood there when the host last looked, in the host's own words; null until it first ran.</summary>
    public byte[]? Standing { get; set; }

    /// <summary>Puffs the host has not let in yet. Not saved.</summary>
    public List<SmokeBurst> Puffs { get; } = [];

    /// <summary>Pours the host has not put in yet. Not saved.</summary>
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

/// <summary>Saves the sources play changed and the water that stands, beside the voxels they run through. Smoke in the air is not saved.</summary>
public static class FlowSaves
{
    /// <summary>Writes nothing where nothing flows.</summary>
    public static void Write(Utf8JsonWriter writer, FlowState state)
    {
        state.KeepStanding?.Invoke();
        List<KeyValuePair<string, AreaFlowState>> kept = [.. state.Areas.Where(area => area.Value.Smoke.Count > 0 || area.Value.Water.Count > 0 || area.Value.Standing is not null)];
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

        foreach (JsonProperty entry in areas.EnumerateObject())
        {
            if (context.Definitions.Find(DefinitionTypes.Area.Name, entry.Name) is not Definition area || AreaFlows.Of(area) is null)
            {
                context.Dropped($"$.{FlowsDomain.FieldName}['{entry.Name}']", $"'{entry.Name}' is not an area with \"flows\" in the loaded modules.");
                continue;
            }

            AreaFlowState flows = state.For(area);
            if (entry.Value.TryGetProperty("smoke", out JsonElement smoke))
            {
                foreach (JsonElement source in smoke.EnumerateArray())
                {
                    SmokeEmitter read = AreaFlows.SmokeOf(source, null, 0) with { UntilMs = UntilOf(source) };
                    flows.Smoke[read.Id] = read;
                }
            }

            if (entry.Value.TryGetProperty("water", out JsonElement water))
            {
                foreach (JsonElement source in water.EnumerateArray())
                {
                    WaterEmitter read = AreaFlows.WaterOf(source, null, 0) with { UntilMs = UntilOf(source) };
                    flows.Water[read.Id] = read;
                }
            }

            if (entry.Value.TryGetProperty("standing", out JsonElement standing))
            {
                flows.Standing = standing.GetBytesFromBase64();
            }
        }
    }

    private static long? UntilOf(JsonElement source) => source.TryGetProperty("until_ms", out JsonElement until) ? until.GetInt64() : null;

    private static void WriteSource(Utf8JsonWriter writer, FlowSource source)
    {
        FlowBox box = source.Box;
        writer.WriteString("id", source.Id);
        WritePoint(writer, "pos", box.X, box.Y, box.Z);
        WritePoint(writer, "size", box.Width, box.Depth, box.Height);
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

    private static void WritePoint(Utf8JsonWriter writer, string name, double x, double y, double z)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(x);
        writer.WriteNumberValue(y);
        writer.WriteNumberValue(z);
        writer.WriteEndArray();
    }
}
