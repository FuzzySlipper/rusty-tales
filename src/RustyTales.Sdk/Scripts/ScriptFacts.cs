using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;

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
public sealed record ScriptStateFact(string Module, string Field, Value Value) : PlayFact
{
    public override string Kind => "script_state";

    public override string Describe() => $"{Module}: {Field} is now {Value}.";

    public override (string Key, object Value)? Details => ("script_state", new { module = Module, field = Field, value = Value.ToString() });
}

/// <summary>A module's script set a timer with <c>after(ms, name)</c>, due at <paramref name="AtMs"/> of game time.</summary>
public sealed record ScriptTimerSetFact(string Module, string Timer, long AtMs) : PlayFact
{
    public override string Kind => "script_timer_set";

    public override string Describe() => $"{Module}: timer {Timer} is due at {AtMs} ms.";

    public override (string Key, object Value)? Details => ("script_timer", new { module = Module, timer = Timer, at_ms = AtMs });
}

/// <summary>A module's timer came due and its handler runs.</summary>
public sealed record ScriptTimerFact(string Module, string Timer, long AtMs) : PlayFact
{
    public override string Kind => "script_timer";

    public override string Describe() => $"{Module}: timer {Timer} runs.";

    public override (string Key, object Value)? Details => ("script_timer", new { module = Module, timer = Timer, at_ms = AtMs });
}

/// <summary>A module's script asked for a domain operation with <c>op({ op, ... })</c>; the operation's own facts follow.</summary>
public sealed record ScriptOperationFact(string Module, string Operation, string Json) : PlayFact
{
    public override string Kind => "script_operation";

    public override string Describe() => $"{Module}: {Json}.";

    public override (string Key, object Value)? Details => ("script_operation", new { module = Module, operation = Operation, json = Json });
}
