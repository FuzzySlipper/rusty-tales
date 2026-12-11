using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The decisions the tactics domain's party formation leaves to hooks. A
/// module's script answers first, then C# hooks (the last registered first);
/// the domain's data rule, registered first, answers last.
/// </summary>
public static class FormationHooks
{
    /// <summary>Who screens a blow from one approach to the formation, or nobody (exposed).</summary>
    /// <remarks>Read-only: a formation's coverage, and a draft's, are worked out by asking it for every approach.</remarks>
    public static HookPoint<ScreenQuery, ScreenAnswer> Screen { get; } = new(
        "tactics.screen",
        "Who screens a blow coming at the party's formation from one approach (a sector and a lane), or null when the approach is exposed. The candidates are the living members whose positions screen it, nearest that side first; the data rule takes the first.",
        [
            new("formation", ExprType.Text, "The formation (module:id).", "formation"),
            new("sector", ExprType.Text, "The side the blow comes from, relative to the party's facing: front, right, rear or left."),
            new("lane", ExprType.Text, "The lane of that side: left, center or right for front and rear; front, center or rear for the flanks."),
            new("candidates", ExprType.Text, "The members (names) whose positions screen the approach, nearest that side first.", List: true),
            new("positions", ExprType.Text, "Their positions, in the same order.", List: true),
        ],
        query =>
        [
            ("formation", ScriptArg.Of(query.Formation)),
            ("sector", ScriptArg.Of(query.Sector)),
            ("lane", ScriptArg.Of(query.Lane)),
            ("candidates", ScriptArg.List(query.Candidates)),
            ("positions", ScriptArg.List(query.Positions)),
        ],
        ExprType.Text,
        answer => new ScreenAnswer(answer?.Text),
        answerMayBeNull: true,
        readOnly: true);
}

/// <summary>
/// A blow from <paramref name="Sector"/>/<paramref name="Lane"/> at <paramref name="Formation"/>;
/// <paramref name="Candidates"/> may screen it, from <paramref name="Positions"/>, nearest that side first.
/// </summary>
public sealed record ScreenQuery(string Formation, string Sector, string Lane, IReadOnlyList<string> Candidates, IReadOnlyList<string> Positions);

/// <summary>The member who screens the blow (one of the candidates), or null: the approach is exposed.</summary>
public sealed record ScreenAnswer(string? Member);
