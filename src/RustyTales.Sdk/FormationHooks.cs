using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The decisions the tactics domain's formation boards leave to hooks. A
/// module's script answers first, then C# hooks (the last registered first);
/// the domain's data rule, registered first, answers last.
/// </summary>
public static class FormationHooks
{
    /// <summary>A point on a board or in the world, as a script reads it.</summary>
    public static ScriptRecord Point { get; } = new(
        "BoardPoint",
        "A point: on a formation board, in its local coordinates (x to the group's right, y toward its rear, one per position; 0, 0 is the body's cell centre), or in the world, in cells (x east, y south; a cell's centre is at its own coordinates).",
        [
            new("x", ExprType.Number, "Across: to the right on a board, east in the world."),
            new("y", ExprType.Number, "Along: toward the rear on a board, south in the world."),
        ]);

    /// <summary>One position a blow's cast reaches, as a script reads it.</summary>
    public static ScriptRecord Step { get; } = new(
        "FormationStep",
        "One position a blow's cast reaches in a formation board, in the order the cast reaches them.",
        [
            ScriptField.RecordOf("at", Point, "Where it stands on the board, in local coordinates."),
            ScriptField.RecordOf("world", Point, "Where that is in the world: the body's cell centre plus the local coordinate turned by the body's facing, times the board's pitch."),
            new("label", ExprType.Text, "The position's label, or \"\" when it has none. No rule reads it."),
            new("member", ExprType.Text, "Holder ID (a party character ID or a body member ID), or \"\" when nobody holds it."),
            new("strikeable", ExprType.Boolean, "Whether its holder can be struck: never for an empty position or a member out of the fight, else the formation's strikeable."),
            new("on_line", ExprType.Boolean, "Whether the blow's line crosses it. Positions off the line follow those on it, nearest the line first."),
            new("roles", ExprType.Text, "The position's roles (such as commander).", List: true),
        ]);

    /// <summary>Who a blow at a formation strikes, or nobody.</summary>
    /// <remarks>Read-only: a formation's coverage, and a draft's, are worked out by asking it for every approach.</remarks>
    public static HookPoint<ScreenQuery, ScreenAnswer> Screen { get; } = new(
        "tactics.screen",
        "Who a blow at a group standing in a formation strikes. The blow is a line from where it comes from (from) to the group's centre and on through the board, in the board's local coordinates; it passes positions that are empty or whose holder can't be struck. path lists the positions the line crosses, in order, then the rest, nearest the line first. The data rule takes the first holder on the path who can be struck. An answer that isn't a strikeable holder on the path is ignored; null: the blow strikes nobody.",
        [
            new("formation", ExprType.Text, "The formation (module:id).", "formation"),
            new("body", ExprType.Text, "The body standing in it, or \"\" for a board outside a tactical area."),
            ScriptField.RecordOf("from", Point, "Where the blow comes from, in the board's local coordinates (one per position)."),
            ScriptField.RecordOf("from_world", Point, "Where the blow comes from in the world, in cells."),
            ScriptField.RecordOf("path", Step, "The positions the cast reaches, in order.", list: true),
        ],
        query =>
        [
            ("formation", ScriptArg.Of(query.Formation)),
            ("body", ScriptArg.Of(query.Body ?? "")),
            ("from", Arg(query.From)),
            ("from_world", Arg(query.FromWorld)),
            ("path", ScriptArg.Records(query.Path.Select(step => (IReadOnlyList<(string, ScriptArg)>)
            [
                ("at", Arg(step.At)),
                ("world", Arg(step.World)),
                ("label", ScriptArg.Of(step.Label ?? "")),
                ("member", ScriptArg.Of(step.Member ?? "")),
                ("strikeable", ScriptArg.Of(step.Strikeable)),
                ("on_line", ScriptArg.Of(step.OnLine)),
                ("roles", ScriptArg.List(step.Roles)),
            ]))),
        ],
        ExprType.Text,
        answer => new ScreenAnswer(answer?.Text),
        answerMayBeNull: true,
        readOnly: true);

    /// <summary>A point as the <see cref="Point"/> record.</summary>
    public static ScriptArg Arg(BoardPoint point) => ScriptArg.Record(("x", ScriptArg.Of(point.X)), ("y", ScriptArg.Of(point.Y)));
}

/// <summary>A point on a formation board (local coordinates) or in the world (cells).</summary>
public sealed record BoardPoint(decimal X, decimal Y)
{
    public override string ToString() => $"{X.ToString(System.Globalization.CultureInfo.InvariantCulture)},{Y.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

/// <summary>
/// One position a blow's cast reaches: where it stands on the board (<paramref name="At"/>) and
/// in the world, who holds it and whether they can be struck, and whether the blow's line crosses it.
/// </summary>
public sealed record ScreenStep(BoardPoint At, BoardPoint World, string? Label, string? Member, bool Strikeable, bool OnLine, IReadOnlyList<string> Roles);

/// <summary>
/// A blow from <paramref name="From"/> (local; <paramref name="FromWorld"/> in the world) at the group
/// standing in <paramref name="Formation"/> as <paramref name="Body"/>, and the positions its cast reaches, in order.
/// </summary>
public sealed record ScreenQuery(string Formation, string? Body, BoardPoint From, BoardPoint FromWorld, IReadOnlyList<ScreenStep> Path)
{
    /// <summary>The cast's own answer: the first holder on the path who can be struck, or null.</summary>
    public string? First => Path.FirstOrDefault(step => step.Strikeable)?.Member;
}

/// <summary>The member the blow strikes (a strikeable holder on the path), or null: it strikes nobody.</summary>
public sealed record ScreenAnswer(string? Member);
