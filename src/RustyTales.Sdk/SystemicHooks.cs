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
            HookField<InteractionHandleQuery>.Text("handler", "The handler identifier declared on the interaction rule (e.g. \"mod:special_mix\").", q => q.Handler),
            HookField<InteractionHandleQuery>.Text("rule", "The matched interaction rule ID (module:id).", q => q.Rule),
            HookField<InteractionHandleQuery>.Text("verb", "The normalized verb invoked by the player.", q => q.Verb),
            HookField<InteractionHandleQuery>.NullableText("subject", "Subject entity name or ID, or null for unary verbs.", q => q.Subject),
            HookField<InteractionHandleQuery>.Text("target", "Target entity name or ID (or tile:x,y).", q => q.Target),
            HookField<InteractionHandleQuery>.Text("target_kind", "Target entity kind: creature, item, object, actor, or tile.", q => q.TargetKind),
            HookField<InteractionHandleQuery>.Number("now_ms", "Current unified game time in milliseconds.", q => q.NowMs),
        ],
        ExprType.Text,
        answer => new InteractionHandleAnswer(answer?.Text),
        answerMayBeNull: true);

    /// <summary>Asked (read-only) before a systemic stimulus crosses a containment or worn-equipment boundary.</summary>
    public static HookPoint<SystemicTransmitQuery, SystemicTransmitAnswer> SystemicTransmit { get; } = new(
        "systemic.transmit",
        "Read-only decision hook asked when a systemic stimulus crosses a containment boundary (to: \"contents\", \"container\", \"holder\", or \"worn\" equipment exposure). Return true to allow, false to block, or null/undefined to keep default_allow.",
        [
            HookField<SystemicTransmitQuery>.Text("stimulus", "Declared stimulus qualified ID (module:id).", q => q.Stimulus),
            HookField<SystemicTransmitQuery>.Number("amount", "Incoming stimulus magnitude before recipient modifiers.", q => q.Amount),
            HookField<SystemicTransmitQuery>.Text("direction", "Boundary crossing direction: \"contents\", \"container\", \"holder\", or \"worn\".", q => q.Direction),
            HookField<SystemicTransmitQuery>.Text("boundary_place", "Canonical opaque EntityPlace of the container or wearer acting as the boundary.", q => q.BoundaryPlace),
            HookField<SystemicTransmitQuery>.Text("boundary_kind", "Kind of boundary holder: \"item\", \"object\", \"actor\", or \"party\".", q => q.BoundaryKind),
            HookField<SystemicTransmitQuery>.NullableText("source_place", "Canonical opaque EntityPlace of the stimulus source when known, or null.", q => q.SourcePlace),
            HookField<SystemicTransmitQuery>.Text("target_place", "Canonical opaque EntityPlace of the candidate recipient across the boundary.", q => q.TargetPlace),
            HookField<SystemicTransmitQuery>.Boolean("default_allow", "Data-derived default decision before this hook runs (accounting for sealed, transmits, blocks_stimuli, exposed, and exposed_contents).", q => q.DefaultAllow),
            HookField<SystemicTransmitQuery>.Number("now_ms", "Current unified game time in milliseconds.", q => q.NowMs),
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
