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

    /// <summary>Raised after one stimulus delivery resolves through the unified DeliverStimulus pipeline.</summary>
    public static EventPoint<StimulusDeliveredRaised> StimulusDelivered { get; } = new(
        "stimulus.delivered",
        "Raised after a systemic stimulus resolves on a creature, object, item, actor, or tile.",
        [
            new("stimulus", ExprType.Text, "Declared stimulus qualified ID (module:id)."),
            new("raw_amount", ExprType.Number, "Raw stimulus amount before condition multipliers/reductions."),
            new("effective_amount", ExprType.Number, "Effective stimulus amount after AdjustStimulus."),
            new("target", ExprType.Text, "Canonical target place key or name."),
            new("target_kind", ExprType.Text, "Target entity kind: creature, item, object, actor, or tile."),
            new("now_ms", ExprType.Number, "Current unified game time in milliseconds."),
        ],
        raised =>
        [
            ("stimulus", ScriptArg.Of(raised.Stimulus)),
            ("raw_amount", ScriptArg.Of(raised.RawAmount)),
            ("effective_amount", ScriptArg.Of(raised.EffectiveAmount)),
            ("target", ScriptArg.Of(raised.Target)),
            ("target_kind", ScriptArg.Of(raised.TargetKind)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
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

public sealed record StimulusDeliveredRaised(
    string Stimulus,
    decimal RawAmount,
    decimal EffectiveAmount,
    string Target,
    string TargetKind,
    long NowMs);
