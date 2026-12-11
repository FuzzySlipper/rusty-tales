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
