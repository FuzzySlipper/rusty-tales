using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The RPG's hook and event points: the authored campaign events and the
/// combat behavior rules' guards and ranks. The RPG's own rules (the campaign
/// runner, the combat behavior controller) ask and raise them; a module's
/// script or a native module domain answers and handles them.
/// </summary>
public static class RpgHooks
{
    /// <summary>Raised as an authored event begins, before it does what its kind says.</summary>
    public static EventPoint<CampaignEventRaised> CampaignEvent { get; } = new(
        "campaign.event",
        "An authored campaign event begins to run, before it does what its kind says (a combat event's handlers run before the fight starts).",
        [
            new("event", ExprType.Text, "The event (module:id).", "event"),
            new("kind", ExprType.Text, "Its kind: text, menu, combat, set, branch, ..."),
        ],
        raised => [("event", ScriptArg.Of(raised.Event)), ("kind", ScriptArg.Of(raised.Kind))]);

    /// <summary>Raised when the whole party is defeated, in any kind of fight.</summary>
    public static EventPoint<PartyDefeatedRaised> PartyDefeated { get; } = new(
        "party.defeated",
        "The whole party is defeated, in a turn-based, on-map or tactical fight: raised once the campaign's wipe policy has stranded it, before it is sent on to the wipe area, or, without a wipe policy, once the game has ended.",
        [
            new("area", ExprType.Text, "The area the party fell in (module:id).", "area"),
            new("outcome", ExprType.Text, "stranded (the campaign's wipe policy) or ended (the game is over)."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised => [("area", ScriptArg.Of(raised.Area)), ("outcome", ScriptArg.Of(raised.Outcome)), ("now_ms", ScriptArg.Of(raised.NowMs))]);

    /// <summary>Whether an automatic combatant's behavior rule applies now.</summary>
    public static HookPoint<CombatGuardQuery, CombatGuardAnswer> CombatGuard { get; } = new(
        "combat.guard",
        "Whether an automatic combatant's behavior rule applies now; without an answer, the rule's own when guard decides (true without one).",
        RuleQuery(new ScriptField("guard", ExprType.Boolean, "The rule's own when guard (true without one).")),
        query => RuleQueryForScript(query.Rule, ("guard", Value.Of(query.Own))),
        ExprType.Boolean,
        answer => new CombatGuardAnswer(answer!.Value.Boolean),
        readOnly: true);

    /// <summary>The rank of an automatic combatant's behavior rule among those that apply.</summary>
    public static HookPoint<CombatRankQuery, CombatRankAnswer> CombatRank { get; } = new(
        "combat.rank",
        "The rank of an automatic combatant's applicable behavior rule (the highest-ranked acts); without an answer, the rule's priority, else its score, else 0.",
        RuleQuery(new ScriptField("rank", ExprType.Number, "The rule's own rank: its priority, else its score, else 0.")),
        query => RuleQueryForScript(query.Rule, ("rank", Value.Of(query.Own))),
        ExprType.Number,
        answer => new CombatRankAnswer(answer!.Value.Number),
        readOnly: true);

    private static IReadOnlyList<ScriptField> RuleQuery(ScriptField own) =>
    [
        new("behavior", ExprType.Text, "The combat behavior (module:id).", "combat-behavior"),
        new("rule", ExprType.Number, "The rule's index in the behavior's rules, from 0."),
        new("actor", ExprType.Text, "The acting combatant's name."),
        new("target", ExprType.Text, "The name of the combatant the rule's step would target (empty without one)."),
        new("round", ExprType.Number, "The combat round."),
        own,
    ];

    private static IReadOnlyList<(string Name, ScriptArg Value)> RuleQueryForScript(CombatRuleQuery query, (string Name, ScriptArg Value) own) =>
    [
        ("behavior", ScriptArg.Of(query.Behavior)),
        ("rule", ScriptArg.Of(query.Rule)),
        ("actor", ScriptArg.Of(query.Actor)),
        ("target", ScriptArg.Of(query.Target)),
        ("round", ScriptArg.Of(query.Round)),
        own,
    ];
}

/// <summary>An authored campaign event (module:id) of <paramref name="Kind"/> begins.</summary>
public sealed record CampaignEventRaised(string Event, string Kind);

/// <summary>The whole party fell in <paramref name="Area"/> (module:id) at <paramref name="NowMs"/>; <paramref name="Outcome"/> is stranded or ended.</summary>
public sealed record PartyDefeatedRaised(string Area, string Outcome, long NowMs);

/// <summary>
/// Rule <paramref name="Rule"/> (from 0) of <paramref name="Behavior"/>, for
/// <paramref name="Actor"/> against <paramref name="Target"/> (empty without one)
/// in <paramref name="Round"/>.
/// </summary>
public sealed record CombatRuleQuery(string Behavior, int Rule, string Actor, string Target, int Round);

/// <summary>Whether <paramref name="Rule"/> applies; <paramref name="Own"/> is its own when guard (true without one).</summary>
public sealed record CombatGuardQuery(CombatRuleQuery Rule, bool Own);

/// <summary>The rank of applicable <paramref name="Rule"/>; <paramref name="Own"/> is its priority, else its score, else 0.</summary>
public sealed record CombatRankQuery(CombatRuleQuery Rule, decimal Own);

public sealed record CombatGuardAnswer(bool Applies);

public sealed record CombatRankAnswer(decimal Rank);
