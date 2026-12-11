using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The decisions the tactics domain's party formation leaves to hooks. A
/// module's script answers first, then C# hooks (the last registered first);
/// the domain's data rule, registered first, answers last.
/// </summary>
public static class FormationHooks
{
    /// <summary>One position a blow's cast reaches, as a script reads it.</summary>
    public static ScriptRecord Step { get; } = new(
        "FormationStep",
        "One position a blow's cast reaches in the party's formation board, in the order the cast reaches them.",
        [
            new("position", ExprType.Text, "The position's ID."),
            new("rank", ExprType.Number, "Its rank, from 0 (the front)."),
            new("file", ExprType.Number, "Its file, from 0 (the left, facing the way the party faces)."),
            new("line", ExprType.Number, "How many lines over from the blow's own line it is: 0 is the line the blow enters along; the cast goes on to the nearest other lines after it."),
            new("member", ExprType.Text, "Who holds it (a name), or \"\" when nobody does."),
            new("strikeable", ExprType.Boolean, "Whether its holder can be struck: never for an empty position or a member out of the fight, else the formation's strikeable."),
            new("roles", ExprType.Text, "The position's roles (such as commander).", List: true),
        ]);

    /// <summary>Who a blow at the party's formation strikes, or nobody.</summary>
    /// <remarks>Read-only: a formation's coverage, and a draft's, are worked out by asking it for every approach.</remarks>
    public static HookPoint<ScreenQuery, ScreenAnswer> Screen { get; } = new(
        "tactics.screen",
        "Who a blow at the party's formation strikes. The blow is cast from the side it comes from, relative to the party's facing, into the formation's board along one line (a file for a blow from the front or rear, a rank for one from a flank), passing positions that are empty or whose holder can't be struck; path lists the positions it reaches, its own line first, then the other lines, nearest first. The data rule takes the first holder who can be struck. An answer that isn't a strikeable holder on the path is ignored; null: the blow strikes nobody.",
        [
            new("formation", ExprType.Text, "The formation (module:id).", "formation"),
            new("sector", ExprType.Text, "The side the blow comes from, relative to the party's facing: front, right, rear or left."),
            new("line", ExprType.Number, "The line it enters along: the file (0 is the left) for a blow from the front or rear, the rank (0 is the front) for one from a flank."),
            ScriptField.RecordOf("path", Step, "The positions the cast reaches, in order.", list: true),
        ],
        query =>
        [
            ("formation", ScriptArg.Of(query.Formation)),
            ("sector", ScriptArg.Of(query.Sector)),
            ("line", ScriptArg.Of(query.Line)),
            ("path", ScriptArg.Records(query.Path.Select(step => (IReadOnlyList<(string, ScriptArg)>)
            [
                ("position", ScriptArg.Of(step.Position)),
                ("rank", ScriptArg.Of(step.Rank)),
                ("file", ScriptArg.Of(step.File)),
                ("line", ScriptArg.Of(step.Line)),
                ("member", ScriptArg.Of(step.Member ?? "")),
                ("strikeable", ScriptArg.Of(step.Strikeable)),
                ("roles", ScriptArg.List(step.Roles)),
            ]))),
        ],
        ExprType.Text,
        answer => new ScreenAnswer(answer?.Text),
        answerMayBeNull: true,
        readOnly: true);
}

/// <summary>
/// One position a blow's cast reaches: where it is, how many lines over from the blow's
/// own line (<paramref name="Line"/>, 0 is its own), who holds it and whether they can be struck.
/// </summary>
public sealed record ScreenStep(string Position, int Rank, int File, int Line, string? Member, bool Strikeable, IReadOnlyList<string> Roles);

/// <summary>
/// A blow from <paramref name="Sector"/> entering <paramref name="Formation"/>'s board along
/// <paramref name="Line"/>, and the positions its cast reaches, in order.
/// </summary>
public sealed record ScreenQuery(string Formation, string Sector, int Line, IReadOnlyList<ScreenStep> Path)
{
    /// <summary>The cast's own answer: the first holder on the path who can be struck, or null.</summary>
    public string? First => Path.FirstOrDefault(step => step.Strikeable)?.Member;
}

/// <summary>The member the blow strikes (a strikeable holder on the path), or null: it strikes nobody.</summary>
public sealed record ScreenAnswer(string? Member);
