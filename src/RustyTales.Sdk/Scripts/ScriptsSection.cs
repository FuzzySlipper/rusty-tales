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

    /// <summary>The data attached to characters: by its declared name, then by character ID. A character without an entry has none.</summary>
    public SortedDictionary<string, SortedDictionary<string, JsonElement>> CharacterValues { get; } = new(StringComparer.Ordinal);

    /// <summary>The <paramref name="name"/> data attached to a character, or null.</summary>
    public JsonElement? CharacterData(string name, string character) =>
        CharacterValues.TryGetValue(name, out SortedDictionary<string, JsonElement>? values) && values.TryGetValue(character, out JsonElement value) ? value : null;

    /// <summary>The IDs of the characters with <paramref name="name"/> data, in ID order.</summary>
    public IEnumerable<string> WithCharacterData(string name) =>
        CharacterValues.TryGetValue(name, out SortedDictionary<string, JsonElement>? values) ? values.Keys : [];

    public void SetCharacterData(string name, string character, JsonElement value)
    {
        if (!CharacterValues.TryGetValue(name, out SortedDictionary<string, JsonElement>? values))
        {
            values = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            CharacterValues[name] = values;
        }

        values[character] = value;
    }

    public bool RemoveCharacterData(string name, string character) =>
        CharacterValues.TryGetValue(name, out SortedDictionary<string, JsonElement>? values) && values.Remove(character);
}

/// <summary>
/// One attached behavior's per-instance state on one owner: the fields its scripts have set
/// (the rest are at their declared start) and its pending timers, in the order they were set.
/// Timer tags are scoped to this instance, so two barrels can each hold a "fuse".
/// </summary>
public sealed class BehaviorInstanceState(string owner, string behavior)
{
    /// <summary>The owner key it belongs to now (<see cref="BehaviorOwner.KeyOf"/>); moves when the owner is re-keyed.</summary>
    public string Owner { get; internal set; } = owner;

    /// <summary>The behavior's qualified ID (<c>module:name</c>).</summary>
    public string Behavior { get; } = behavior;

    public SortedDictionary<string, JsonElement> Fields { get; } = new(StringComparer.Ordinal);

    public List<ScriptTimer> Timers { get; } = [];
}

/// <summary>Every module's script state, by module ID, and every attached behavior's instance state, by owner key and behavior.</summary>
public sealed class ScriptState
{
    /// <summary>The key in the saved section under which behavior instances are kept (module IDs never start with '@').</summary>
    public const string BehaviorsKey = "@behaviors";

    /// <summary>The key under which the behaviors attached at run time are kept, for owners that keep no attachments themselves.</summary>
    public const string AttachedKey = "@attached";

    /// <summary>Behaviors attached at run time by owner key: characters'. Board objects keep their own.</summary>
    public SortedDictionary<string, List<BehaviorAttachment>> Attached { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<BehaviorAttachment> AttachedTo(string owner) => Attached.TryGetValue(owner, out List<BehaviorAttachment>? attachments) ? attachments : [];

    public void Attach(string owner, List<BehaviorAttachment> attachments) => Attached[owner] = attachments;

    public SortedDictionary<string, ModuleScriptState> Modules { get; } = new(StringComparer.Ordinal);

    /// <summary>Behavior instances by owner key, then by qualified behavior ID.</summary>
    public SortedDictionary<string, SortedDictionary<string, BehaviorInstanceState>> Behaviors { get; } = new(StringComparer.Ordinal);

    /// <summary>The instance of <paramref name="behavior"/> on <paramref name="owner"/>, or null when it has none yet.</summary>
    public BehaviorInstanceState? FindInstance(string owner, string behavior) =>
        Behaviors.TryGetValue(owner, out SortedDictionary<string, BehaviorInstanceState>? byBehavior)
        && byBehavior.TryGetValue(behavior, out BehaviorInstanceState? instance)
            ? instance
            : null;

    /// <summary>The instance of <paramref name="behavior"/> on <paramref name="owner"/>, made empty when it has none yet.</summary>
    public BehaviorInstanceState InstanceOf(string owner, string behavior)
    {
        if (!Behaviors.TryGetValue(owner, out SortedDictionary<string, BehaviorInstanceState>? byBehavior))
        {
            byBehavior = new SortedDictionary<string, BehaviorInstanceState>(StringComparer.Ordinal);
            Behaviors[owner] = byBehavior;
        }

        if (!byBehavior.TryGetValue(behavior, out BehaviorInstanceState? instance))
        {
            instance = new BehaviorInstanceState(owner, behavior);
            byBehavior[behavior] = instance;
        }

        return instance;
    }

    /// <summary>Whether <paramref name="instance"/> is still the one kept for its owner and behavior (not removed or replaced).</summary>
    public bool IsLive(BehaviorInstanceState instance) => FindInstance(instance.Owner, instance.Behavior) == instance;

    /// <summary>Drops one behavior instance, with its pending timers, when it is still kept.</summary>
    public void RemoveInstance(BehaviorInstanceState instance)
    {
        if (!IsLive(instance))
        {
            return;
        }

        SortedDictionary<string, BehaviorInstanceState> byBehavior = Behaviors[instance.Owner];
        byBehavior.Remove(instance.Behavior);
        if (byBehavior.Count == 0)
        {
            Behaviors.Remove(instance.Owner);
        }
    }

    /// <summary>
    /// Drops every behavior instance kept for <paramref name="owner"/>, with its pending timers;
    /// the owner was destroyed or removed. Returns the instances and timers dropped.
    /// </summary>
    public (int Instances, int Timers) RemoveOwner(string owner)
    {
        if (!Behaviors.Remove(owner, out SortedDictionary<string, BehaviorInstanceState>? byBehavior))
        {
            return (0, 0);
        }

        return (byBehavior.Count, byBehavior.Values.Sum(instance => instance.Timers.Count));
    }

    /// <summary>
    /// Moves every behavior instance kept for <paramref name="from"/> to <paramref name="to"/>, timers and all
    /// (a carried board object changing areas). The caller makes sure nothing is kept at <paramref name="to"/>.
    /// Returns the instances and timers moved.
    /// </summary>
    public (int Instances, int Timers) MoveOwner(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.Ordinal) || !Behaviors.Remove(from, out SortedDictionary<string, BehaviorInstanceState>? byBehavior))
        {
            return (0, 0);
        }

        foreach (BehaviorInstanceState instance in byBehavior.Values)
        {
            instance.Owner = to;
        }

        Behaviors[to] = byBehavior;
        return (byBehavior.Count, byBehavior.Values.Sum(instance => instance.Timers.Count));
    }

    /// <summary>
    /// Drops what every module keeps for a character that was removed: its data, and its behaviors with their timers.
    /// Returns the behavior instances and timers dropped.
    /// </summary>
    public (int Instances, int Timers) RemoveCharacter(string id)
    {
        foreach (SortedDictionary<string, JsonElement> values in Modules.Values.SelectMany(module => module.CharacterValues.Values))
        {
            values.Remove(id);
        }

        string owner = BehaviorOwner.KeyOf(ScriptBehavior.CharacterOwner, id);
        Attached.Remove(owner);
        return RemoveOwner(owner);
    }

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
/// calls, <c>{ "module": { "state": { field: value }, "timers": [{ "at_ms", "timer" }], "character_data": { name: { characterId: value } } } }</c>,
/// and under <c>"@behaviors"</c> each attached behavior's instance state and timers by owner key
/// and qualified behavior ID, <c>{ "board_object:area@id": { "module:behavior": { "state", "timers" } } }</c>
/// (an instance whose behavior is no longer declared is dropped with a warning). <c>"@attached"</c>
/// lists the behaviors attached to characters, by owner key.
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
            bool anyCharacterData = moduleState.CharacterValues.Values.Any(values => values.Count > 0);
            if (moduleState.Fields.Count == 0 && moduleState.Timers.Count == 0 && !anyCharacterData)
            {
                continue;
            }

            writer.WriteStartObject(module);
            WriteFieldsAndTimers(writer, moduleState.Fields, moduleState.Timers);
            if (anyCharacterData)
            {
                WriteCharacterData(writer, moduleState);
            }

            writer.WriteEndObject();
        }

        if (state.Attached.Count > 0)
        {
            writer.WriteStartObject(ScriptState.AttachedKey);
            foreach ((string owner, List<BehaviorAttachment> attachments) in state.Attached)
            {
                writer.WritePropertyName(owner);
                BehaviorAttachments.Write(writer, attachments);
            }

            writer.WriteEndObject();
        }

        bool anyBehaviors = state.Behaviors.Values.Any(byBehavior => byBehavior.Values.Any(instance => instance.Fields.Count > 0 || instance.Timers.Count > 0));
        if (!anyBehaviors)
        {
            return;
        }

        writer.WriteStartObject(ScriptState.BehaviorsKey);
        foreach ((string owner, SortedDictionary<string, BehaviorInstanceState> byBehavior) in state.Behaviors)
        {
            if (byBehavior.Values.All(instance => instance.Fields.Count == 0 && instance.Timers.Count == 0))
            {
                continue;
            }

            writer.WriteStartObject(owner);
            foreach ((string behavior, BehaviorInstanceState instance) in byBehavior)
            {
                if (instance.Fields.Count == 0 && instance.Timers.Count == 0)
                {
                    continue;
                }

                writer.WriteStartObject(behavior);
                WriteFieldsAndTimers(writer, instance.Fields, instance.Timers);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteCharacterData(Utf8JsonWriter writer, ModuleScriptState state)
    {
        writer.WriteStartObject("character_data");
        foreach ((string name, SortedDictionary<string, JsonElement> values) in state.CharacterValues.Where(entry => entry.Value.Count > 0))
        {
            writer.WriteStartObject(name);
            foreach ((string character, JsonElement value) in values)
            {
                writer.WritePropertyName(character);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void ReadCharacterData(JsonElement holder, string module, IReadOnlyList<ScriptStateField>? declaredData, ModuleScriptState into, StateReadContext context)
    {
        if (!holder.TryGetProperty("character_data", out JsonElement data))
        {
            return;
        }

        string path = $"$.{module}.character_data";
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(entry => entry.Value.ValueKind != JsonValueKind.Object))
        {
            context.Error(path, "Character data is an object of declared names to { \"<character ID>\": <value> }.");
            return;
        }

        foreach (JsonProperty entry in data.EnumerateObject())
        {
            string at = $"{path}.{entry.Name}";
            ScriptStateField? declared = declaredData?.FirstOrDefault(candidate => candidate.Name == entry.Name);
            if (declaredData is not null && declared is null)
            {
                context.Dropped(at, $"Module '{module}' no longer declares character data '{entry.Name}'.");
                continue;
            }

            foreach (JsonProperty character in entry.Value.EnumerateObject())
            {
                string valuePath = $"{at}.{character.Name}";
                List<string> problems = [];
                JsonElement? value = declared is null
                    ? ScriptSchema.NormalizeUntypedJson(character.Value, valuePath, (where, message) => problems.Add($"{where}: {message}"))
                    : ScriptSchema.NormalizeJson(character.Value, declared.Type, valuePath, (where, message) => problems.Add($"{where}: {message}"));
                if (value is JsonElement ok && problems.Count == 0)
                {
                    into.SetCharacterData(entry.Name, character.Name, ok);
                }
                else if (declared is not null)
                {
                    into.SetCharacterData(entry.Name, character.Name, declared.Default);
                    context.Dropped(valuePath, $"{character.Name}'s '{module}.{entry.Name}' data no longer matches its declared type ({declared.Type.Describe()}): {problems.FirstOrDefault() ?? "shape mismatch"} Resetting it to its declared default.");
                }
                else
                {
                    context.Error(valuePath, problems.FirstOrDefault() ?? "Character data must be a deterministic JSON value.");
                }
            }
        }
    }

    private static void WriteFieldsAndTimers(Utf8JsonWriter writer, SortedDictionary<string, JsonElement> fields, List<ScriptTimer> timers)
    {
        writer.WriteStartObject("state");
        foreach ((string field, JsonElement value) in fields)
        {
            writer.WritePropertyName(field);
            value.WriteTo(writer);
        }

        writer.WriteEndObject();
        writer.WriteStartArray("timers");
        foreach (ScriptTimer timer in timers)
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
    }

    public override ScriptState Read(JsonElement json, StateReadContext context)
    {
        ScriptState state = new();
        ScriptSet? loadedScripts = context.Definitions.Scripts;
        foreach (JsonProperty module in json.EnumerateObject())
        {
            if (module.Name == ScriptState.BehaviorsKey)
            {
                ReadBehaviors(module.Value, state, loadedScripts, context);
                continue;
            }

            if (module.Name == ScriptState.AttachedKey)
            {
                ReadAttached(module.Value, state, loadedScripts, context);
                continue;
            }

            ModuleScriptState moduleState = state.Of(module.Name);
            if (module.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{module.Name}", "A module's script state is an object: { \"state\": { ... }, \"timers\": [ ... ] }.");
                continue;
            }

            ModuleScriptsLoaded? loadedModule = loadedScripts?.FindModule(module.Name);
            ReadFields(module.Value, $"$.{module.Name}", $"Module '{module.Name}'", module.Name, loadedModule?.Declared.State, moduleState.Fields, context);
            ReadTimers(module.Value, $"$.{module.Name}", "A module's", moduleState.Timers, context);
            ReadCharacterData(module.Value, module.Name, loadedModule?.Declared.CharacterDataOrEmpty, moduleState, context);
        }

        return state;
    }

    private static void ReadAttached(JsonElement json, ScriptState state, ScriptSet? loadedScripts, StateReadContext context)
    {
        string root = $"$.{ScriptState.AttachedKey}";
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error(root, $"Attached behaviors are an object of owner keys to {BehaviorAttachments.FormatDescription}.");
            return;
        }

        foreach (JsonProperty owner in json.EnumerateObject())
        {
            List<BehaviorAttachment> attachments = BehaviorAttachments.Read(
                owner.Value,
                $"{root}.{owner.Name}",
                BehaviorOwner.Split(owner.Name).Kind,
                id => loadedScripts?.FindBehavior(id),
                null,
                (path, message) => context.Dropped(path, message));
            if (attachments.Count > 0)
            {
                state.Attach(owner.Name, attachments);
            }
        }
    }

    private static void ReadBehaviors(JsonElement json, ScriptState state, ScriptSet? loadedScripts, StateReadContext context)
    {
        string root = $"$.{ScriptState.BehaviorsKey}";
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error(root, "Behavior instances are an object of owner keys to { \"<module>:<behavior>\": { \"state\": { ... }, \"timers\": [ ... ] } }.");
            return;
        }

        foreach (JsonProperty owner in json.EnumerateObject())
        {
            string ownerPath = $"{root}.{owner.Name}";
            if (owner.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error(ownerPath, "An owner's behavior instances are an object of qualified behavior IDs to { \"state\": { ... }, \"timers\": [ ... ] }.");
                continue;
            }

            foreach (JsonProperty behavior in owner.Value.EnumerateObject())
            {
                string path = $"{ownerPath}.{behavior.Name}";
                if (behavior.Value.ValueKind != JsonValueKind.Object)
                {
                    context.Error(path, "A behavior instance is an object: { \"state\": { ... }, \"timers\": [ ... ] }.");
                    continue;
                }

                IReadOnlyList<ScriptStateField>? declared = null;
                if (loadedScripts is not null)
                {
                    if (loadedScripts.FindBehavior(behavior.Name) is not (_, ScriptBehavior declaredBehavior))
                    {
                        context.Dropped(path, $"No loaded module declares behavior '{behavior.Name}' any more; its state and timers on {owner.Name} are dropped.");
                        continue;
                    }

                    declared = declaredBehavior.State;
                }

                BehaviorInstanceState instance = state.InstanceOf(owner.Name, behavior.Name);
                ReadFields(behavior.Value, path, $"Behavior '{behavior.Name}'", behavior.Name, declared, instance.Fields, context);
                ReadTimers(behavior.Value, path, "A behavior instance's", instance.Timers, context);
            }
        }
    }

    private static void ReadFields(
        JsonElement holder,
        string path,
        string who,
        string label,
        IReadOnlyList<ScriptStateField>? declaredFields,
        SortedDictionary<string, JsonElement> into,
        StateReadContext context)
    {
        if (!holder.TryGetProperty("state", out JsonElement fields))
        {
            return;
        }

        if (fields.ValueKind != JsonValueKind.Object)
        {
            context.Error($"{path}.state", $"{who}'s script state fields must be an object.");
            return;
        }

        foreach (JsonProperty field in fields.EnumerateObject())
        {
            string fieldPath = $"{path}.state.{field.Name}";
            if (declaredFields is not null)
            {
                ScriptStateField? declared = declaredFields.FirstOrDefault(entry => entry.Name == field.Name);
                if (declared is null)
                {
                    context.Dropped(fieldPath, $"{who} no longer declares script state field '{field.Name}'.");
                    continue;
                }

                List<string> mismatches = [];
                JsonElement? normalized = ScriptSchema.NormalizeJson(field.Value, declared.Type, fieldPath, (at, message) => mismatches.Add($"{at}: {message}"));
                if (normalized is JsonElement ok && mismatches.Count == 0)
                {
                    into[field.Name] = ok;
                }
                else
                {
                    string detail = mismatches.Count > 0 ? mismatches[0] : "shape mismatch";
                    context.Dropped(fieldPath, $"Script state field '{label}.{field.Name}' no longer matches its declared type ({declared.Type.Describe()}): {detail} Resetting it to its declared default.");
                }
            }
            else
            {
                List<string> problems = [];
                JsonElement? normalized = ScriptSchema.NormalizeUntypedJson(field.Value, fieldPath, (at, message) => problems.Add($"{at}: {message}"));
                if (normalized is JsonElement ok && problems.Count == 0)
                {
                    into[field.Name] = ok;
                }
                else
                {
                    context.Error(fieldPath, problems.Count > 0 ? problems[0] : "A script state field must be a deterministic JSON value.");
                }
            }
        }
    }

    private static void ReadTimers(JsonElement holder, string path, string who, List<ScriptTimer> into, StateReadContext context)
    {
        if (!holder.TryGetProperty("timers", out JsonElement timers))
        {
            return;
        }

        if (timers.ValueKind != JsonValueKind.Array)
        {
            context.Error($"{path}.timers", $"{who} script timers must be an array.");
            return;
        }

        int index = 0;
        foreach (JsonElement timer in timers.EnumerateArray())
        {
            string timerPath = $"{path}.timers[{index++}]";
            if (timer.ValueKind != JsonValueKind.Object
                || !timer.TryGetProperty("at_ms", out JsonElement at) || !at.TryGetInt64(out long atMs)
                || !timer.TryGetProperty("timer", out JsonElement name) || name.ValueKind != JsonValueKind.String)
            {
                context.Error(timerPath, "A script timer is { \"at_ms\": <game time>, \"timer\": \"<timer name>\", \"tag\"?: \"<tag>\", \"payload\"?: <value> }.");
                continue;
            }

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
                into.Add(new ScriptTimer(atMs, name.GetString()!, tag, payload));
            }
        }
    }
}
