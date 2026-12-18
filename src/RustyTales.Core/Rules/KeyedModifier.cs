namespace RustyTales.Core.Rules;

/// <summary>
/// A runtime modifier a <c>set_modifier</c> operation put on one character, keyed by the
/// <paramref name="Source"/> tag that set it: <paramref name="Value"/> added to the stat
/// (<paramref name="Scope"/> "stat", <paramref name="Target"/> a stat ID) or to the check's
/// modifiers (<paramref name="Scope"/> "check", <paramref name="Target"/> a check's qualified ID).
/// One source keeps one value per scope and target; <c>clear_modifier</c> removes it.
/// </summary>
public sealed record KeyedModifier(string Source, string Scope, string Target, decimal Value)
{
    public const string StatScope = "stat";

    public const string CheckScope = "check";
}
