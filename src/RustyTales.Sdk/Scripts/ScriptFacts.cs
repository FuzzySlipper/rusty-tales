using System.Text.Encodings.Web;
using System.Text.Json;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Scripts;

/// <summary>A line a module's script said with <c>say(text)</c>.</summary>
public sealed record ScriptSaidFact(string Module, string Text) : PlayFact
{
    public override string Kind => "script_said";

    public override string Describe() => Text;
}

/// <summary>
/// A module's script failed in a call: it threw, ran past its budget or gave
/// a value of the wrong type. Nothing the call did applies, and a hook's
/// domain falls back to its own rule.
/// </summary>
public sealed record ScriptFailedFact(string Module, string Call, string Reason) : PlayFact
{
    public override string Kind => "script_failed";

    public override string Describe() => $"Script error in {Module} ({Call}): {Reason}.";
}

/// <summary>A module's script set one of its state fields with <c>set(field, value)</c>.</summary>
public sealed record ScriptStateFact(string Module, string Field, JsonElement Value) : PlayFact
{
    public override string Kind => "script_state";

    public override bool TraceOnly => true;

    public override string Describe() => $"{Module}: {Field} is now {ScriptSchema.FormatValue(Value)}.";

    public override (string Key, object Value)? Details => ("script_state", new { module = Module, field = Field, value = ScriptSchema.FormatValue(Value) });
}

/// <summary>A module's script set or removed the data it keeps on a character; a null <paramref name="Value"/> means removed.</summary>
public sealed record ScriptCharacterDataFact(string Module, string Character, string Name, JsonElement? Value) : PlayFact
{
    public override string Kind => "script_character_data";

    public override bool TraceOnly => true;

    public override string Describe() => Value is JsonElement value
        ? $"{Module}: {Name} of {Character} is now {ScriptSchema.FormatValue(value)}."
        : $"{Module}: {Name} of {Character} is removed.";

    public override (string Key, object Value)? Details => ("script_character_data", new { module = Module, character = Character, name = Name, value = Value is JsonElement value ? ScriptSchema.FormatValue(value) : null });
}

/// <summary>A module's script set a timer with <c>after(ms, name, options?)</c>, due at <paramref name="AtMs"/> of game time.</summary>
public sealed record ScriptTimerSetFact(string Module, string Timer, long AtMs, string? Tag = null) : PlayFact
{
    public override string Kind => "script_timer_set";

    public override bool TraceOnly => true;

    public override string Describe() => Tag is null
        ? $"{Module}: timer {Timer} is due at {AtMs} ms."
        : $"{Module}: timer {Timer} (tag {Tag}) is due at {AtMs} ms.";

    public override (string Key, object Value)? Details => ("script_timer", new { module = Module, timer = Timer, at_ms = AtMs, tag = Tag });
}

/// <summary>A module's timer came due and its handler runs.</summary>
public sealed record ScriptTimerFact(string Module, string Timer, long AtMs, string? Tag = null) : PlayFact
{
    public override string Kind => "script_timer";

    public override bool TraceOnly => true;

    public override string Describe() => Tag is null
        ? $"{Module}: timer {Timer} runs."
        : $"{Module}: timer {Timer} (tag {Tag}) runs.";

    public override (string Key, object Value)? Details => ("script_timer", new { module = Module, timer = Timer, at_ms = AtMs, tag = Tag });
}

/// <summary>A module's script cancelled pending timer(s) matching <paramref name="Tag"/> via <c>cancel_timer(tag)</c>.</summary>
public sealed record ScriptTimerCancelledFact(string Module, string Tag, int Count) : PlayFact
{
    public override string Kind => "script_timer_cancelled";

    public override bool TraceOnly => true;

    public override string Describe() => $"{Module}: cancelled {Count} timer(s) tagged {Tag}.";

    public override (string Key, object Value)? Details => ("script_timer_cancelled", new { module = Module, tag = Tag, count = Count });
}

/// <summary>A module's script asked for a domain operation with <c>op({ op, ... })</c>; the operation's own facts follow.</summary>
public sealed record ScriptOperationFact(string Module, string Operation, string Json) : PlayFact
{
    public override string Kind => "script_operation";

    public override bool TraceOnly => true;

    public override string Describe() => $"{Module}: {Json}.";

    public override (string Key, object Value)? Details => ("script_operation", new { module = Module, operation = Operation, json = Json });
}

/// <summary>A module's script queued an exported cross-module action with <c>action("module:name", args)</c>; the action's own facts follow.</summary>
public sealed record ScriptActionFact(string Module, string Target, string Json) : PlayFact
{
    public override string Kind => "script_action";

    public override bool TraceOnly => true;

    public override string Describe() => $"{Module}: action {Target}({Json}).";

    public override (string Key, object Value)? Details => ("script_action", new { module = Module, target = Target, json = Json });
}

/// <summary>
/// The game refused an operation a module's script asked for (an actor busy or down, an event
/// that can't run): the script's other changes stand, and nothing of this one applies.
/// </summary>
public sealed record ScriptRefusedFact(string Module, string Call, string Reason) : PlayFact
{
    public override string Kind => "script_refused";

    public override string Describe() => $"{Module}'s {Call} was refused: {Reason}";
}

/// <summary>Raw projected JSON returned by a module's pure <c>project()</c> view when inspected via <c>view &lt;name&gt;</c>.</summary>
public sealed record ScriptViewFact(string Module, string View, JsonElement Data) : PlayFact
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public override string Kind => "script_view";

    public override string Describe() => $"{Module}:{View}\n{JsonSerializer.Serialize(Data, PrettyJson)}";

    public override (string Key, object Value)? Details => ("script_view", new { module = Module, view = View, data = Data });
}

/// <summary>
/// Thrown by a script operation the game refuses (see <see cref="ScriptRefusedFact"/>), where
/// a <c>ScriptValueException</c> is a script's mistake.
/// </summary>
public sealed class ScriptRefusedException(string reason) : Exception(reason);
