using System.Text.Json;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Scripts;

/// <summary>One behavior attached to an owner: the behavior's qualified ID (<c>module:name</c>) and its config, normalized against the declared schema (omitted nullable fields are null).</summary>
public sealed record BehaviorAttachment(string Behavior, JsonElement Config);

/// <summary>A live owner's attachments, in attachment order, and what a behavior's script sees as <c>self.owner</c> (a JSON object).</summary>
public sealed record BehaviorOwnerView(IReadOnlyList<BehaviorAttachment> Attachments, JsonElement Info);

/// <summary>
/// An owner kind behaviors attach to, registered by the domain that owns those owners. Scripts
/// key each attachment's persisted state and timers by owner key, <c>&lt;kind&gt;:&lt;id&gt;</c>,
/// where the id is the owning domain's own persisted ID (for board objects <c>area@object</c>, so two
/// areas can both hold <c>barrel_1</c>). <see cref="Find"/> returns null once the owner is gone,
/// so a timer of a destroyed owner never fires.
/// </summary>
/// <param name="Kind">The owner kind, as behaviors name it in <c>owners</c> (<see cref="ScriptBehavior.OwnerKinds"/>).</param>
/// <param name="Description">What the owners are, for <c>tales schema scripts</c>.</param>
/// <param name="Find">The live owner with that id, or null.</param>
public sealed record BehaviorOwner(string Kind, string Description, Func<DomainContext, string, BehaviorOwnerView?> Find)
{
    /// <summary>The owner key of <paramref name="id"/> under <paramref name="kind"/>: <c>board_object:mod:area@barrel_1</c>.</summary>
    public static string KeyOf(string kind, string id) => $"{kind}:{id}";

    /// <summary>Splits an owner key into its kind and id.</summary>
    public static (string Kind, string Id) Split(string ownerKey)
    {
        int colon = ownerKey.IndexOf(':', StringComparison.Ordinal);
        return colon <= 0 ? (ownerKey, "") : (ownerKey[..colon], ownerKey[(colon + 1)..]);
    }
}

/// <summary>
/// Reads and checks a <c>"behaviors": [{ "id": "module:name", "config": { ... } }]</c> list,
/// wherever data, a generator or an operation attaches behaviors. Problems name the JSON path,
/// down to <c>behaviors[j].config.&lt;field&gt;</c>.
/// </summary>
public static class BehaviorAttachments
{
    public const string FormatDescription = "[{ \"id\": \"<module>:<behavior>\", \"config\"?: { \"<field>\": <value> } }, ...]";

    /// <summary>
    /// The attachments <paramref name="list"/> declares, or the problems with it (reported to <paramref name="error"/>
    /// as path and message). <paramref name="visible"/>, when given, are the modules the attaching data may name.
    /// </summary>
    public static List<BehaviorAttachment> Read(
        JsonElement list,
        string path,
        string ownerKind,
        Func<string, (string Module, ScriptBehavior Behavior)?> find,
        IReadOnlySet<string>? visible,
        Action<string, string> error)
    {
        List<BehaviorAttachment> result = [];
        if (list.ValueKind != JsonValueKind.Array)
        {
            error(path, $"\"behaviors\" is a list of attachments, {FormatDescription}.");
            return result;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            string at = $"{path}[{index++}]";
            if (entry.ValueKind != JsonValueKind.Object)
            {
                error(at, $"A behavior attachment is an object {{ \"id\": \"<module>:<behavior>\", \"config\"?: {{ ... }} }}.");
                continue;
            }

            bool shapeOk = true;
            foreach (JsonProperty property in entry.EnumerateObject())
            {
                if (property.Name is not ("id" or "config"))
                {
                    error($"{at}.{property.Name}", $"'{property.Name}' is not a behavior attachment field. Fields are: id, config.");
                    shapeOk = false;
                }
            }

            if (!entry.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String)
            {
                error($"{at}.id", "A behavior attachment needs \"id\": the behavior's qualified ID \"<module>:<behavior>\".");
                continue;
            }

            string id = idEl.GetString()!;
            int colon = id.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == id.Length - 1)
            {
                error($"{at}.id", $"\"{id}\" is not a qualified behavior ID; write \"<module>:<behavior>\", like \"pkg-explosives:timed_explosive\".");
                continue;
            }

            string module = id[..colon];
            if (visible is not null && !visible.Contains(module))
            {
                error($"{at}.id", $"Behavior \"{id}\" belongs to module '{module}', which this module does not require. Add '{module}' to requires in module.json.");
                continue;
            }

            if (find(id) is not (string declaringModule, ScriptBehavior behavior))
            {
                error($"{at}.id", $"No loaded module declares behavior \"{id}\" under scripts.behaviors in module.json (`tales module inspect <module path> behaviors` lists a module's behaviors).");
                continue;
            }

            if (!behavior.Owners.Contains(ownerKind))
            {
                error($"{at}.id", $"Behavior \"{id}\" attaches to {string.Join(", ", behavior.Owners)}, not {ownerKind}.");
                continue;
            }

            if (!seen.Add(id))
            {
                error($"{at}.id", $"Behavior \"{id}\" is attached twice to the same owner; attach it once.");
                continue;
            }

            JsonElement config = entry.TryGetProperty("config", out JsonElement configEl) ? configEl : ScriptSchema.EmptyObjectElement;
            if (config.ValueKind != JsonValueKind.Object)
            {
                error($"{at}.config", $"A behavior's \"config\" is an object of its declared fields: {behavior.Config.Describe()}.");
                continue;
            }

            bool configOk = true;
            foreach (ScriptRecordField field in behavior.Config.Fields)
            {
                if (!field.Type.Nullable && !config.TryGetProperty(field.Name, out _))
                {
                    configOk = false;
                    error($"{at}.config.{field.Name}", $"Behavior \"{declaringModule}:{behavior.Name}\" config needs \"{field.Name}\" ({field.Type.Describe()}); for example {behavior.AttachmentExample(declaringModule)}.");
                }
            }

            JsonElement? normalized = ScriptSchema.NormalizeJson(config, behavior.Config, $"{at}.config", (problemAt, message) =>
            {
                if (problemAt == $"{at}.config" && message.StartsWith("Missing required field", StringComparison.Ordinal))
                {
                    return; // reported above, at the field's own path
                }

                configOk = false;
                error(problemAt, $"Behavior \"{declaringModule}:{behavior.Name}\" config: {message} Its config is {behavior.Config.Describe()}; for example {behavior.AttachmentExample(declaringModule)}.");
            });
            if (shapeOk && configOk && normalized is JsonElement ok)
            {
                result.Add(new BehaviorAttachment(id, ok));
            }
        }

        return result;
    }

    /// <summary>Writes <paramref name="attachments"/> as the data form <see cref="Read"/> takes.</summary>
    public static void Write(Utf8JsonWriter writer, IReadOnlyList<BehaviorAttachment> attachments)
    {
        writer.WriteStartArray();
        foreach (BehaviorAttachment attachment in attachments)
        {
            writer.WriteStartObject();
            writer.WriteString("id", attachment.Behavior);
            writer.WritePropertyName("config");
            attachment.Config.WriteTo(writer);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}

/// <summary>An attached behavior set one of its per-instance state fields with <c>self.set(field, value)</c>.</summary>
public sealed record BehaviorStateFact(string Behavior, string Owner, string Field, JsonElement Value) : PlayFact
{
    public override string Kind => "behavior_state";

    public override string Describe() => $"{Behavior} on {Owner}: {Field} is now {ScriptSchema.FormatValue(Value)}.";

    public override (string Key, object Value)? Details => ("behavior_state", new { behavior = Behavior, owner = Owner, field = Field, value = ScriptSchema.FormatValue(Value) });
}

/// <summary>An attached behavior set, fired or cancelled an instance timer (<c>self.after</c>, <c>self.cancel_timer</c>).</summary>
public sealed record BehaviorTimerFact(string Action, string Behavior, string Owner, string? Timer, long AtMs, string? Tag, int Count = 1) : PlayFact
{
    public override string Kind => "behavior_timer";

    public override string Describe() => Action switch
    {
        "set" => $"{Behavior} on {Owner}: timer {Timer}{(Tag is null ? "" : $" (tag {Tag})")} is due at {AtMs} ms.",
        "fire" => $"{Behavior} on {Owner}: timer {Timer}{(Tag is null ? "" : $" (tag {Tag})")} runs.",
        _ => $"{Behavior} on {Owner}: cancelled {Count} timer(s) tagged {Tag}.",
    };

    public override (string Key, object Value)? Details => ("behavior_timer", new { action = Action, behavior = Behavior, owner = Owner, timer = Timer, at_ms = AtMs, tag = Tag, count = Count });
}

/// <summary>An owner was removed, re-keyed or lost its behaviors, so Tales dropped or moved the per-instance state and pending timers it kept for them.</summary>
public sealed record BehaviorOwnerFact(string Action, string Owner, string? To, int Behaviors, int Timers) : PlayFact
{
    public override string Kind => "behavior_owner";

    public override string Describe() => Action == "move"
        ? $"Behaviors on {Owner} moved to {To} ({Behaviors} instance(s), {Timers} pending timer(s))."
        : $"Behaviors on {Owner} cleared ({Behaviors} instance(s), {Timers} pending timer(s) cancelled).";

    public override (string Key, object Value)? Details => ("behavior_owner", new { action = Action, owner = Owner, to = To, behaviors = Behaviors, timers = Timers });
}
