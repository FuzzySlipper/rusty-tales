using System.Text.Json;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Scripts;

/// <summary>
/// A timer a script set with <c>after(ms, name, options?)</c>: the game time it fires at,
/// the timer handler it calls, an optional replacement/cancellation tag, and an optional
/// deterministic JSON payload passed as argument 1 to the handler. Reference-identity class
/// so same-tick liveness checks distinguish live timers from replaced or newly scheduled ones.
/// </summary>
public sealed class ScriptTimer(long atMs, string name, string? tag = null, JsonElement? payload = null)
{
    public long AtMs { get; } = atMs;

    public string Name { get; } = name;

    public string? Tag { get; } = tag;

    public JsonElement? Payload { get; } = payload;
}

/// <summary>One module's script state: the fields its scripts have set (the rest are at their declared start) and its pending timers, in the order they were set.</summary>
public sealed class ModuleScriptState
{
    public SortedDictionary<string, JsonElement> Fields { get; } = new(StringComparer.Ordinal);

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
/// Fields may be scalars, records, lists, maps, or nullable values conforming
/// to the module's declared <c>scripts.state</c> schema; if a saved field no
/// longer matches its declared schema, it is reset to its declared default with
/// a warning rather than refusing the save.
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
            foreach ((string field, JsonElement value) in moduleState.Fields)
            {
                writer.WritePropertyName(field);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.WriteStartArray("timers");
            foreach (ScriptTimer timer in moduleState.Timers)
            {
                writer.WriteStartObject();
                writer.WriteNumber("at_ms", timer.AtMs);
                writer.WriteString("timer", timer.Name);
                if (timer.Tag is string tag)
                {
                    writer.WriteString("tag", tag);
                }

                if (timer.Payload is JsonElement payload)
                {
                    writer.WritePropertyName("payload");
                    payload.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    public override ScriptState Read(JsonElement json, StateReadContext context)
    {
        ScriptState state = new();
        ScriptSet? loadedScripts = context.Definitions.Scripts;
        foreach (JsonProperty module in json.EnumerateObject())
        {
            ModuleScriptState moduleState = state.Of(module.Name);
            if (module.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{module.Name}", "A module's script state is an object: { \"state\": { ... }, \"timers\": [ ... ] }.");
                continue;
            }

            ModuleScriptsLoaded? loadedModule = loadedScripts?.FindModule(module.Name);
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
                        string fieldPath = $"$.{module.Name}.state.{field.Name}";
                        if (loadedModule is not null)
                        {
                            ScriptStateField? declared = loadedModule.Declared.State.FirstOrDefault(entry => entry.Name == field.Name);
                            if (declared is null)
                            {
                                context.Dropped(fieldPath, $"Module '{module.Name}' no longer declares script state field '{field.Name}'.");
                                continue;
                            }

                            List<string> mismatches = [];
                            JsonElement? normalized = ScriptSchema.NormalizeJson(field.Value, declared.Type, fieldPath, (at, message) => mismatches.Add($"{at}: {message}"));
                            if (normalized is JsonElement ok && mismatches.Count == 0)
                            {
                                moduleState.Fields[field.Name] = ok;
                            }
                            else
                            {
                                string detail = mismatches.Count > 0 ? mismatches[0] : "shape mismatch";
                                context.Dropped(fieldPath, $"Script state field '{module.Name}.{field.Name}' no longer matches its declared type ({declared.Type.Describe()}): {detail} Resetting it to its declared default.");
                            }
                        }
                        else
                        {
                            List<string> problems = [];
                            JsonElement? normalized = ScriptSchema.NormalizeUntypedJson(field.Value, fieldPath, (at, message) => problems.Add($"{at}: {message}"));
                            if (normalized is JsonElement ok && problems.Count == 0)
                            {
                                moduleState.Fields[field.Name] = ok;
                            }
                            else
                            {
                                context.Error(fieldPath, problems.Count > 0 ? problems[0] : "A script state field must be a deterministic JSON value.");
                            }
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
                        string timerPath = $"$.{module.Name}.timers[{index}]";
                        if (timer.ValueKind == JsonValueKind.Object
                            && timer.TryGetProperty("at_ms", out JsonElement at) && at.TryGetInt64(out long atMs)
                            && timer.TryGetProperty("timer", out JsonElement name) && name.ValueKind == JsonValueKind.String)
                        {
                            bool validTimer = true;
                            string? tag = null;
                            JsonElement? payload = null;
                            foreach (JsonProperty prop in timer.EnumerateObject())
                            {
                                if (prop.Name is "at_ms" or "timer")
                                {
                                    continue;
                                }

                                if (prop.Name == "tag")
                                {
                                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                                    {
                                        tag = prop.Value.GetString()!;
                                    }
                                    else
                                    {
                                        context.Error($"{timerPath}.tag", "A script timer's \"tag\" must be a non-empty string.");
                                        validTimer = false;
                                    }
                                }
                                else if (prop.Name == "payload")
                                {
                                    List<string> payloadProblems = [];
                                    JsonElement? normalized = ScriptSchema.NormalizeUntypedJson(prop.Value, $"{timerPath}.payload", (p, msg) => payloadProblems.Add($"{p}: {msg}"));
                                    if (normalized is JsonElement okPayload && payloadProblems.Count == 0)
                                    {
                                        payload = okPayload;
                                    }
                                    else
                                    {
                                        context.Error($"{timerPath}.payload", payloadProblems.Count > 0 ? payloadProblems[0] : "A script timer's \"payload\" must be a deterministic JSON value.");
                                        validTimer = false;
                                    }
                                }
                                else
                                {
                                    context.Error($"{timerPath}.{prop.Name}", $"'{prop.Name}' is not a script timer field. Fields: at_ms, timer, tag, payload.");
                                    validTimer = false;
                                }
                            }

                            if (validTimer)
                            {
                                moduleState.Timers.Add(new ScriptTimer(atMs, name.GetString()!, tag, payload));
                            }
                        }
                        else
                        {
                            context.Error(timerPath, "A script timer is { \"at_ms\": <game time>, \"timer\": \"<timer name>\", \"tag\"?: \"<tag>\", \"payload\"?: <value> }.");
                        }

                        index++;
                    }
                }
            }
        }

        return state;
    }
}
