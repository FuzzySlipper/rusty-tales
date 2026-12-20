using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// Hook and event points for <c>SystemicDomain</c> (<c>interaction.handle</c> and <c>stimulus.delivered</c>),
/// automatically projected into generated TypeScript <c>tales.d.ts</c> declarations.
/// </summary>
public static class SystemicHooks
{
    /// <summary>Asked when an authored <c>interaction</c> rule declaring <c>"handler"</c> executes.</summary>
    public static HookPoint<InteractionHandleQuery, InteractionHandleAnswer> InteractionHandle { get; } = new(
        "interaction.handle",
        "Asked when an authored `interaction` rule with a \"handler\" ID executes. Check `handler` to dispatch to your module's handler logic, perform bounded `op(...)` effects, and optionally return narration text (or null/undefined).",
        [
            new("handler", ExprType.Text, "The handler identifier declared on the interaction rule (e.g. \"mod:special_mix\")."),
            new("rule", ExprType.Text, "The matched interaction rule ID (module:id)."),
            new("verb", ExprType.Text, "The normalized verb invoked by the player."),
            new("subject", ExprType.Text, "Subject entity name or ID, or null for unary verbs.", Nullable: true),
            new("target", ExprType.Text, "Target entity name or ID (or tile:x,y)."),
            new("target_kind", ExprType.Text, "Target entity kind: creature, item, object, actor, or tile."),
            new("now_ms", ExprType.Number, "Current unified game time in milliseconds."),
        ],
        query =>
        [
            ("handler", ScriptArg.Of(query.Handler)),
            ("rule", ScriptArg.Of(query.Rule)),
            ("verb", ScriptArg.Of(query.Verb)),
            ("subject", query.Subject is string s ? ScriptArg.Of(s) : ScriptArg.Null),
            ("target", ScriptArg.Of(query.Target)),
            ("target_kind", ScriptArg.Of(query.TargetKind)),
            ("now_ms", ScriptArg.Of(query.NowMs)),
        ],
        ExprType.Text,
        answer => new InteractionHandleAnswer(answer?.Text),
        answerMayBeNull: true);

    /// <summary>Asked (read-only) before a systemic stimulus crosses a containment or worn-equipment boundary.</summary>
    public static HookPoint<SystemicTransmitQuery, SystemicTransmitAnswer> SystemicTransmit { get; } = new(
        "systemic.transmit",
        "Read-only decision hook asked when a systemic stimulus crosses a containment boundary (to: \"contents\", \"container\", \"holder\", or \"worn\" equipment exposure). Return true to allow, false to block, or null/undefined to keep default_allow.",
        [
            new("stimulus", ExprType.Text, "Declared stimulus qualified ID (module:id)."),
            new("amount", ExprType.Number, "Incoming stimulus magnitude before recipient modifiers."),
            new("direction", ExprType.Text, "Boundary crossing direction: \"contents\", \"container\", \"holder\", or \"worn\"."),
            new("boundary_place", ExprType.Text, "Canonical opaque EntityPlace of the container or wearer acting as the boundary."),
            new("boundary_kind", ExprType.Text, "Kind of boundary holder: \"item\", \"object\", \"actor\", or \"party\"."),
            new("source_place", ExprType.Text, "Canonical opaque EntityPlace of the stimulus source when known, or null.", Nullable: true),
            new("target_place", ExprType.Text, "Canonical opaque EntityPlace of the candidate recipient across the boundary."),
            new("default_allow", ExprType.Boolean, "Data-derived default decision before this hook runs (accounting for sealed, transmits, blocks_stimuli, exposed, and exposed_contents)."),
            new("now_ms", ExprType.Number, "Current unified game time in milliseconds."),
        ],
        query =>
        [
            ("stimulus", ScriptArg.Of(query.Stimulus)),
            ("amount", ScriptArg.Of(query.Amount)),
            ("direction", ScriptArg.Of(query.Direction)),
            ("boundary_place", ScriptArg.Of(query.BoundaryPlace)),
            ("boundary_kind", ScriptArg.Of(query.BoundaryKind)),
            ("source_place", query.SourcePlace is string sp ? ScriptArg.Of(sp) : ScriptArg.Null),
            ("target_place", ScriptArg.Of(query.TargetPlace)),
            ("default_allow", ScriptArg.Of(query.DefaultAllow)),
            ("now_ms", ScriptArg.Of(query.NowMs)),
        ],
        ExprType.Boolean,
        answer => answer is Value v ? new SystemicTransmitAnswer(v.Boolean) : new SystemicTransmitAnswer(null),
        answerMayBeNull: true,
        readOnly: true,
        nullPasses: true);

    /// <summary>Raised after one stimulus delivery resolves through the unified DeliverStimulus pipeline.</summary>
    public static EventPoint<StimulusDeliveredRaised> StimulusDelivered { get; } = new(
        "stimulus.delivered",
        "Raised after a systemic stimulus resolves on a creature, object, item, actor, or tile. Always carries the recipient's own target_area and canonical opaque target_place (even when another area is active).",
        [
            new("stimulus", ExprType.Text, "Declared stimulus qualified ID (module:id)."),
            new("raw_amount", ExprType.Number, "Raw stimulus amount before condition multipliers/reductions."),
            new("effective_amount", ExprType.Number, "Effective stimulus amount after AdjustStimulus."),
            new("target", ExprType.Text, "Display target token or ID (for example `tile:4,3`, object ID, or creature name)."),
            new("target_kind", ExprType.Text, "Target entity kind: party, item, object, actor, tile, or body."),
            new("now_ms", ExprType.Number, "Current unified game time in milliseconds."),
            new("target_area", ExprType.Text, "Qualified area ID where the recipient is located (even when another area is active), or null for non-area holders such as the town vault.", Nullable: true),
            new("target_place", ExprType.Text, "Canonical opaque EntityPlace key naming this exact recipient's current location (pass unchanged to systemic/item operations; re-read after moving an item)."),
            new("source_place", ExprType.Text, "Canonical opaque EntityPlace key of the emitting source when known, or null for direct deliveries.", Nullable: true),
            ScriptField.RecordOf("pos", TacticsHooks.Point3D, "Spatial position { x, y, z } of the recipient in target_area when available, or null.", nullable: true),
        ],
        raised =>
        [
            ("stimulus", ScriptArg.Of(raised.Stimulus)),
            ("raw_amount", ScriptArg.Of(raised.RawAmount)),
            ("effective_amount", ScriptArg.Of(raised.EffectiveAmount)),
            ("target", ScriptArg.Of(raised.Target)),
            ("target_kind", ScriptArg.Of(raised.TargetKind)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
            ("target_area", raised.TargetArea is string targetArea ? ScriptArg.Of(targetArea) : ScriptArg.Null),
            ("target_place", ScriptArg.Of(raised.TargetPlace)),
            ("source_place", raised.SourcePlace is string sourcePlace ? ScriptArg.Of(sourcePlace) : ScriptArg.Null),
            ("pos", raised.PosX is double px && raised.PosY is double py
                ? TacticsHooks.Point3DArg(px, py, raised.PosZ ?? 0.0)
                : ScriptArg.Null),
        ]);
}

public sealed record InteractionHandleQuery(
    string Handler,
    string Rule,
    string Verb,
    string? Subject,
    string Target,
    string TargetKind,
    long NowMs);

public sealed record InteractionHandleAnswer(string? Text);

public sealed record SystemicTransmitQuery(
    string Stimulus,
    decimal Amount,
    string Direction,
    string BoundaryPlace,
    string BoundaryKind,
    string? SourcePlace,
    string TargetPlace,
    bool DefaultAllow,
    long NowMs);

public sealed record SystemicTransmitAnswer(bool? Allow);

public sealed record StimulusDeliveredRaised(
    string Stimulus,
    decimal RawAmount,
    decimal EffectiveAmount,
    string Target,
    string TargetKind,
    long NowMs,
    string? TargetArea = null,
    string TargetPlace = "",
    string? SourcePlace = null,
    double? PosX = null,
    double? PosY = null,
    double? PosZ = null);
