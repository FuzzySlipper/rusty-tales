using System.Text.Json;
using RustyTales.Sdk;

namespace Volley.Native;

/// <summary>How far each firearm is through its drill, and the shots fired.</summary>
public sealed class DrillState
{
    public Dictionary<string, int> Steps { get; } = new(StringComparer.Ordinal);

    public int Shots { get; set; }

    public int StepsOf(string firearm) => Steps.GetValueOrDefault(firearm);
}

/// <summary>The <c>volley</c> save section, version 1: <c>{ "drill": { "module:id": steps }, "shots": n }</c>.</summary>
public sealed class DrillSection : StateSection<DrillState>
{
    public override string Id => "volley";

    public override int Version => 1;

    public override DrillState Create() => new();

    public override void Write(Utf8JsonWriter writer, DrillState state)
    {
        writer.WriteStartObject("drill");
        foreach ((string firearm, int steps) in state.Steps.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.WriteNumber(firearm, steps);
        }

        writer.WriteEndObject();
        writer.WriteNumber("shots", state.Shots);
    }

    public override DrillState Read(JsonElement json, StateReadContext context)
    {
        DrillState state = new();
        if (json.TryGetProperty("drill", out JsonElement drill) && drill.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in drill.EnumerateObject())
            {
                if (context.Definitions.Find("firearm", entry.Name) is null)
                {
                    context.Dropped($"$.drill.{entry.Name}", $"{entry.Name} is not a loaded firearm; its drill is dropped.");
                }
                else if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out int steps) || steps < 0)
                {
                    context.Error($"$.drill.{entry.Name}", "A drill entry is the number of steps done, 0 or more.");
                }
                else
                {
                    state.Steps[entry.Name] = steps;
                }
            }
        }
        else
        {
            context.Error("$.drill", "drill must be an object of firearm IDs to steps done.");
        }

        if (json.TryGetProperty("shots", out JsonElement shots) && shots.TryGetInt32(out int count) && count >= 0)
        {
            state.Shots = count;
        }
        else
        {
            context.Error("$.shots", "shots must be a whole number, 0 or more.");
        }

        return state;
    }
}
