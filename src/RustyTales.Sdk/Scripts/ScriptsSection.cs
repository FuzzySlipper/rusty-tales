using System.Text.Json;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk.Scripts;

/// <summary>A timer a script set with <c>after(ms, name)</c>: the game time it fires at, and the timer handler it calls.</summary>
public sealed record ScriptTimer(long AtMs, string Name);

/// <summary>One module's script state: the fields its scripts have set (the rest are at their declared start) and its pending timers, in the order they were set.</summary>
public sealed class ModuleScriptState
{
    public SortedDictionary<string, Value> Fields { get; } = new(StringComparer.Ordinal);

    public List<ScriptTimer> Timers { get; } = [];
}

/// <summary>Every module's script state, by module ID.</summary>
public sealed class ScriptState
{
    public SortedDictionary<string, ModuleScriptState> Modules { get; } = new(StringComparer.Ordinal);

    public ModuleScriptState Of(string module)
    {
        if (!Modules.TryGetValue(module, out ModuleScriptState? state))
        {
            state = new ModuleScriptState();
            Modules[module] = state;
        }

        return state;
    }
}

/// <summary>
/// The <c>scripts</c> save section, version 1: what module scripts keep between
/// calls, <c>{ "module": { "state": { field: value }, "timers": [{ "at_ms", "timer" }] } }</c>.
/// A script has nowhere else to keep anything, since every call runs in a
/// fresh engine, so a save taken at any step reloads to the same play.
/// </summary>
public sealed class ScriptsSection : StateSection<ScriptState>
{
    public static ScriptsSection Instance { get; } = new();

    public override string Id => "scripts";

    public override int Version => 1;

    public override ScriptState Create() => new();

    public override void Write(Utf8JsonWriter writer, ScriptState state)
    {
        foreach ((string module, ModuleScriptState moduleState) in state.Modules)
        {
            if (moduleState.Fields.Count == 0 && moduleState.Timers.Count == 0)
            {
                continue;
            }

            writer.WriteStartObject(module);
            writer.WriteStartObject("state");
            foreach ((string field, Value value) in moduleState.Fields)
            {
                switch (value.Type)
                {
                    case ExprType.Number:
                        writer.WriteNumber(field, value.Number);
                        break;
                    case ExprType.Boolean:
                        writer.WriteBoolean(field, value.Boolean);
                        break;
                    default:
                        writer.WriteString(field, value.Text);
                        break;
                }
            }

            writer.WriteEndObject();
            writer.WriteStartArray("timers");
            foreach (ScriptTimer timer in moduleState.Timers)
            {
                writer.WriteStartObject();
                writer.WriteNumber("at_ms", timer.AtMs);
                writer.WriteString("timer", timer.Name);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    public override ScriptState Read(JsonElement json, StateReadContext context)
    {
        ScriptState state = new();
        foreach (JsonProperty module in json.EnumerateObject())
        {
            ModuleScriptState moduleState = state.Of(module.Name);
            if (module.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{module.Name}", "A module's script state is an object: { \"state\": { ... }, \"timers\": [ ... ] }.");
                continue;
            }

            if (module.Value.TryGetProperty("state", out JsonElement fields))
            {
                if (fields.ValueKind != JsonValueKind.Object)
                {
                    context.Error($"$.{module.Name}.state", "A module's script state fields must be an object.");
                }
                else
                {
                    foreach (JsonProperty field in fields.EnumerateObject())
                    {
                        Value? value = field.Value.ValueKind switch
                        {
                            JsonValueKind.Number when field.Value.TryGetDecimal(out decimal number) => Value.Of(number),
                            JsonValueKind.True => Value.Of(true),
                            JsonValueKind.False => Value.Of(false),
                            JsonValueKind.String => Value.Of(field.Value.GetString()!),
                            _ => null,
                        };
                        if (value is null)
                        {
                            context.Error($"$.{module.Name}.state.{field.Name}", "A script state field is a number, true or false, or a string.");
                        }
                        else
                        {
                            moduleState.Fields[field.Name] = value.Value;
                        }
                    }
                }
            }

            if (module.Value.TryGetProperty("timers", out JsonElement timers))
            {
                if (timers.ValueKind != JsonValueKind.Array)
                {
                    context.Error($"$.{module.Name}.timers", "A module's script timers must be an array.");
                }
                else
                {
                    int index = 0;
                    foreach (JsonElement timer in timers.EnumerateArray())
                    {
                        if (timer.ValueKind == JsonValueKind.Object
                            && timer.TryGetProperty("at_ms", out JsonElement at) && at.TryGetInt64(out long atMs)
                            && timer.TryGetProperty("timer", out JsonElement name) && name.ValueKind == JsonValueKind.String)
                        {
                            moduleState.Timers.Add(new ScriptTimer(atMs, name.GetString()!));
                        }
                        else
                        {
                            context.Error($"$.{module.Name}.timers[{index}]", "A script timer is { \"at_ms\": <game time>, \"timer\": \"<timer name>\" }.");
                        }

                        index++;
                    }
                }
            }
        }

        return state;
    }
}
