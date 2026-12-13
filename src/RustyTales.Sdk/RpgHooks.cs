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

    /// <summary>Asked before the campaign's wipe policy runs when the whole party falls; returning "area/entry" restores and respawns the party there instead.</summary>
    public static HookPoint<PartyDefeatQuery, PartyDefeatAnswer> PartyDefeat { get; } = new(
        "party.defeat",
        "Asked when the whole party is defeated, before the campaign's wipe policy or game-over runs. Return \"<area>/<entry>\" (for example \"module:hub/bay\") to restore the party's tracks and respawn it there instead, or null/undefined to follow the campaign's normal wipe policy.",
        [
            new("area", ExprType.Text, "The area the party fell in (module:id).", "area"),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        query => [("area", ScriptArg.Of(query.Area)), ("now_ms", ScriptArg.Of(query.NowMs))],
        ExprType.Text,
        answer => new PartyDefeatAnswer(answer?.Text),
        answerMayBeNull: true);

    /// <summary>Raised when the whole party is defeated, in any kind of fight.</summary>
    public static EventPoint<PartyDefeatedRaised> PartyDefeated { get; } = new(
        "party.defeated",
        "The whole party is defeated, in a turn-based or tactical fight: raised once the party was respawned by party.defeat, stranded by the campaign's wipe policy, or once the game has ended.",
        [
            new("area", ExprType.Text, "The area the party fell in (module:id).", "area"),
            new("outcome", ExprType.Text, "respawned (a party.defeat hook restored the party), stranded (the campaign's wipe policy) or ended (the game is over)."),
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

    /// <summary>Raised whenever the unified game clock jumps discretely (rest, multi-hour wait, travel, training).</summary>
    public static EventPoint<ClockJumpedRaised> ClockJumped { get; } = new(
        "clock.jumped",
        "Raised after a discrete clock jump (rest, multi-hour wait, travel, training, or advance_time) updates game time and expires timers.",
        [
            new("reason", ExprType.Text, "Why time jumped (rest, wait, travel, train, advance_time, ...)."),
            new("delta_game_ms", ExprType.Number, "Elapsed game milliseconds jumped."),
            new("delta_days", ExprType.Number, "Elapsed fractional campaign days jumped."),
            new("game_ms", ExprType.Number, "New total elapsed game milliseconds."),
            new("date", ExprType.Text, "Formatted calendar date and time after the jump."),
        ],
        raised =>
        [
            ("reason", ScriptArg.Of(raised.Reason)),
            ("delta_game_ms", ScriptArg.Of(raised.DeltaGameMs)),
            ("delta_days", ScriptArg.Of(raised.DeltaDays)),
            ("game_ms", ScriptArg.Of(raised.GameMs)),
            ("date", ScriptArg.Of(raised.Date)),
        ]);

    /// <summary>Raised when one or more calendar periodic boundary ticks (e.g. every 5 game minutes) are crossed.</summary>
    public static EventPoint<ClockPeriodicRaised> ClockPeriodic { get; } = new(
        "clock.periodic",
        "Raised when the campaign calendar crosses one or more periodic_tick_minutes boundaries during live play or discrete jumps.",
        [
            new("period", ExprType.Number, "Current periodic boundary index (1-based)."),
            new("periods_crossed", ExprType.Number, "How many periodic boundaries were crossed in this step or jump."),
            new("game_ms", ExprType.Number, "Current total elapsed game milliseconds."),
            new("date", ExprType.Text, "Formatted calendar date and time."),
        ],
        raised =>
        [
            ("period", ScriptArg.Of(raised.PeriodIndex)),
            ("periods_crossed", ScriptArg.Of(raised.PeriodsCrossed)),
            ("game_ms", ScriptArg.Of(raised.GameMs)),
            ("date", ScriptArg.Of(raised.Date)),
        ]);

    /// <summary>Asked when a party member attempts to steal stock from an open shop.</summary>
    public static HookPoint<ShopTheftQuery, ShopTheftAnswer> ShopTheft { get; } = new(
        "shop.theft",
        "Asked when a party member attempts `steal <n> [member]` in a shop that enables theft. Return true if the theft succeeds, false if caught, or null/undefined to fall back to the shop's declared theft.check.",
        [
            new("shop", ExprType.Text, "The shop event (module:id).", "event"),
            new("member", ExprType.Text, "The acting party member's name."),
            new("item", ExprType.Text, "The target item (module:id).", "item"),
            new("cost", ExprType.Number, "The target item's listed cost."),
        ],
        query =>
        [
            ("shop", ScriptArg.Of(query.Shop)),
            ("member", ScriptArg.Of(query.Member)),
            ("item", ScriptArg.Of(query.Item)),
            ("cost", ScriptArg.Of(query.Cost)),
        ],
        ExprType.Boolean,
        answer => new ShopTheftAnswer(answer?.Boolean),
        answerMayBeNull: true);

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

/// <summary>The whole party fell in <paramref name="Area"/> (module:id) at <paramref name="NowMs"/>.</summary>
public sealed record PartyDefeatQuery(string Area, long NowMs);

/// <summary>Optional "<c>area/entry</c>" to restore and respawn the party there instead of wiping.</summary>
public sealed record PartyDefeatAnswer(string? Restore);

/// <summary>The whole party fell in <paramref name="Area"/> (module:id) at <paramref name="NowMs"/>; <paramref name="Outcome"/> is respawned, stranded or ended.</summary>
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

/// <summary>Raised after a discrete clock jump.</summary>
public sealed record ClockJumpedRaised(string Reason, long DeltaGameMs, decimal DeltaDays, long GameMs, string Date);

/// <summary>Raised when one or more calendar periodic boundaries are crossed.</summary>
public sealed record ClockPeriodicRaised(long PeriodIndex, long PeriodsCrossed, long GameMs, string Date);

/// <summary>A party member attempts to steal an item from an open shop.</summary>
public sealed record ShopTheftQuery(string Shop, string Member, string Item, decimal Cost);

/// <summary>Whether the theft succeeded (true), was caught (false), or fell back to the shop's check (null).</summary>
public sealed record ShopTheftAnswer(bool? Succeeded);
