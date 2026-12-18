using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// Hook and event points for generalized UI drag-and-drop (<c>ui.drop</c>),
/// automatically projected into generated TypeScript <c>tales.d.ts</c> declarations.
/// </summary>
public static class UiHooks
{
    /// <summary>Asked when a UI drag-and-drop resolves via <c>ui-drop</c>.</summary>
    public static HookPoint<UiDropQuery, UiDropAnswer> UiDrop { get; } = new(
        "ui.drop",
        "Asked when a player drags an item, spell, action, skill, or panel item onto the world, a portrait, a hotbar slot, or a panel drop zone (also reachable via the `ui-drop` CLI command). Return a deterministic command string to run, \"handled\" if you performed ops directly, or null/undefined to fall back to default Core handling.",
        [
            new("source_kind", ExprType.Text, "Dragged payload kind: item, spell, action, skill, or panel_item."),
            new("source_id", ExprType.Text, "Dragged item, spell, action, skill, or panel item ID."),
            new("source_member", ExprType.Number, "1-based source party member index (0 when shared or unset)."),
            new("source_slot", ExprType.Text, "Optional origin slot identifier (for example \"hotbar:3\" or pack coord), or null.", Nullable: true),
            new("target_kind", ExprType.Text, "Drop target kind: world_ground, world_object, portrait, hotbar, or panel."),
            new("target_id", ExprType.Text, "Target identifier (object ID, member index, hotbar slot, panel drop zone ID, or coords)."),
            new("area", ExprType.Text, "Current area qualified ID (module:id)."),
            new("x", ExprType.Number, "Target grid/world X coordinate."),
            new("y", ExprType.Number, "Target grid/world Y coordinate."),
        ],
        query =>
        [
            ("source_kind", ScriptArg.Of(query.SourceKind)),
            ("source_id", ScriptArg.Of(query.SourceId)),
            ("source_member", ScriptArg.Of(query.SourceMember)),
            ("source_slot", query.SourceSlot is string s ? ScriptArg.Of(s) : ScriptArg.Null),
            ("target_kind", ScriptArg.Of(query.TargetKind)),
            ("target_id", ScriptArg.Of(query.TargetId)),
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
        ],
        ExprType.Text,
        answer => new UiDropAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised after a UI drag-and-drop action completes (via script or default Core handling).</summary>
    public static EventPoint<UiDropRaised> UiDropped { get; } = new(
        "ui.drop",
        "Raised after a UI drag-and-drop resolves across world ground, world objects, portraits, hotbar slots, or panel drop zones.",
        [
            new("source_kind", ExprType.Text, "Dragged payload kind."),
            new("source_id", ExprType.Text, "Dragged payload ID."),
            new("source_member", ExprType.Number, "1-based source party member index (0 when shared)."),
            new("target_kind", ExprType.Text, "Drop target kind."),
            new("target_id", ExprType.Text, "Drop target ID."),
            new("outcome", ExprType.Text, "Outcome summary (script, hotbar, portrait, world_object, world_ground, panel, refused)."),
            new("area", ExprType.Text, "Current area qualified ID (module:id)."),
            new("x", ExprType.Number, "Target X coordinate."),
            new("y", ExprType.Number, "Target Y coordinate."),
        ],
        raised =>
        [
            ("source_kind", ScriptArg.Of(raised.SourceKind)),
            ("source_id", ScriptArg.Of(raised.SourceId)),
            ("source_member", ScriptArg.Of(raised.SourceMember)),
            ("target_kind", ScriptArg.Of(raised.TargetKind)),
            ("target_id", ScriptArg.Of(raised.TargetId)),
            ("outcome", ScriptArg.Of(raised.Outcome)),
            ("area", ScriptArg.Of(raised.Area)),
            ("x", ScriptArg.Of(raised.X)),
            ("y", ScriptArg.Of(raised.Y)),
        ]);
}

public sealed record UiDropQuery(
    string SourceKind,
    string SourceId,
    int SourceMember,
    string? SourceSlot,
    string TargetKind,
    string TargetId,
    string Area,
    int X,
    int Y);

public sealed record UiDropAnswer(string? CommandOrHandled);

public sealed record UiDropRaised(
    string SourceKind,
    string SourceId,
    int SourceMember,
    string TargetKind,
    string TargetId,
    string Outcome,
    string Area,
    int X,
    int Y);
