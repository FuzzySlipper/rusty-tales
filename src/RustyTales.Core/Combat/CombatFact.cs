using RustyTales.Core.Characters;
using System.Globalization;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>
/// Something that happened in a combat, recorded after it took effect. The
/// facts in order are the combat's transcript.
/// </summary>
public abstract record CombatFact
{
    /// <summary>Dice rolled to produce this fact.</summary>
    public IReadOnlyList<DiceRoll> Rolls { get; init; } = [];

    /// <summary>Stable combatant IDs represented as the fact's subjects.</summary>
    public IReadOnlyList<string> SubjectIds { get; init; } = [];

    /// <summary>Stable combatant IDs represented as the fact's targets.</summary>
    public IReadOnlyList<string> TargetIds { get; init; } = [];

    /// <summary>Internal script/diagnostic bookkeeping kept in traces and verbose logs, not player-facing narration.</summary>
    public virtual bool TraceOnly => false;

    public abstract string Kind { get; }

    public abstract string Describe();

    protected static string N(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}

public sealed record SurprisedFact(string Side, decimal Rounds) : CombatFact
{
    public override string Kind => "surprised";

    public override string Describe() => $"{Side} is surprised for {N(Rounds)} round{(Rounds == 1 ? "" : "s")}.";
}

public sealed record RoundFact(int Round) : CombatFact
{
    public override string Kind => "round";

    public override string Describe() => $"Round {Round}.";
}

public sealed record InitiativeFact(string Who, decimal Value) : CombatFact
{
    public override string Kind => "initiative";

    public override string Describe() => $"{Who} rolls {N(Value)} for initiative.";
}

public sealed record InitiativeChoiceFact(string Who, string Next, decimal Score) : CombatFact
{
    public override string Kind => "initiative_choice";

    public override string Describe() => $"{Who} chooses {Next} next (score {N(Score)}).";
}

/// <summary>A blow cast through the boards landed on someone standing on its line before the target it was aimed at.</summary>
public sealed record BlowLandsFact(string Who, string Action, string Aimed, string Struck) : CombatFact
{
    public override string Kind => "blow_lands";

    public override string Describe() => $"{Who}'s {Action}, aimed at {Aimed}, lands on {Struck}, who stands in the way.";
}

public sealed record TurnSkippedFact(string Who, string Reason) : CombatFact
{
    public override string Kind => "turn_skipped";

    public override string Describe() => $"{Who} doesn't act ({Reason}).";
}

/// <summary>An order of simultaneous turns had become impossible when its moment came.</summary>
/// <param name="Instead">The fallback it went over to, or null.</param>
public sealed record OrderLostFact(string Who, string Order, string Reason, string? Instead = null) : CombatFact
{
    public override string Kind => "order_lost";

    public override string Describe() => Instead is null
        ? $"{Who}'s {Order} is lost ({Reason})."
        : $"{Who} can't use {Order} ({Reason}) and turns to {Instead}.";
}

/// <summary>When an order of simultaneous turns lands, if that was rolled.</summary>
public sealed record OrderMomentFact(string Who, string Order, decimal Seconds) : CombatFact
{
    public override string Kind => "order_moment";

    public override string Describe() => FormattableString.Invariant($"{Who}'s {Order} lands {Seconds:0.##} s into the round.");
}

public sealed record ActionFact(
    string Who,
    string Action,
    string Target,
    Definition? ActionDefinition = null,
    Definition? SpellDefinition = null,
    Definition? ItemDefinition = null) : CombatFact
{
    public override string Kind => "action";

    public override string Describe() => $"{Who} uses {Action} on {Target}.";
}

/// <summary>One portion of an action divided among targets (a missile), and where it goes.</summary>
public sealed record PortionFact(string Action, int Portion, int Count, string Target) : CombatFact
{
    public override string Kind => "portion";

    public override string Describe() => $"{Action} {Portion} of {Count} goes to {Target}.";
}

/// <summary>One swing of a multi-swing action against the same chosen target.</summary>
public sealed record SwingFact(string Who, string Action, int Swing, int Count, string Target) : CombatFact
{
    public override string Kind => "swing";

    public override string Describe() => $"{Who}'s {Action} swing {Swing} of {Count} targets {Target}.";
}

/// <summary>Remaining swings of a multi-swing sequence were halted (for example because the target fell mid-sequence).</summary>
public sealed record SwingStoppedFact(string Who, string Action, int Swing, int Count, string Target, string Reason) : CombatFact
{
    public override string Kind => "swing_stopped";

    public override string Describe() => $"{Who}'s {Action} stops at swing {Swing} of {Count} ({Target}: {Reason}).";
}

/// <summary>Weighted hit location selected after a strike landed, with the defender's armor/defense at that location.</summary>
public sealed record HitLocationFact(string Who, string Target, string LocationId, string LocationName, decimal Defense) : CombatFact
{
    public override string Kind => "hit_location";

    public override string Describe() => $"{Who} strikes {Target}'s {LocationName} (defense {N(Defense)}).";
}

public sealed record CheckFact(string Who, string Check, CheckResult Result) : CombatFact
{
    public override string Kind => "check";

    public override string Describe()
    {
        string bonus = Result.Bonus == 0 ? "" : $" {Sign(Result.Bonus)}";
        string modifier = Result.Modifier == 0 ? "" : $" {Sign(Result.Modifier)} modifiers";
        string total = bonus.Length == 0 && modifier.Length == 0 ? "" : $" = {N(Result.Total)}";
        return $"{Who} rolls {Check}: {N(Result.Roll)}{bonus}{modifier}{total} against {N(Result.Target)}: {Result.Tier}.";
    }

    private static string Sign(decimal value) => value < 0 ? $"- {N(-value)}" : $"+ {N(value)}";
}

/// <summary>An immediate practice-based skill improvement earned during combat.</summary>
public sealed record CombatSkillImprovedFact(string Who, string Skill, decimal Amount, decimal Total) : CombatFact
{
    public override string Kind => "skill_improved";

    public override string Describe() =>
        $"{Who}'s {Skill} improves by +{N(Amount)} (now {N(Total)})!";
}

/// <summary>A resource spent after a check's roll changed its result.</summary>
public sealed record PostRollFact(
    string Who,
    string Check,
    string Option,
    Definition Track,
    decimal Cost,
    string Effect,
    decimal Before,
    decimal After) : CombatFact
{
    public override string Kind => "post_roll";

    public override string Describe() =>
        $"{Who} spends {N(Cost)} {Track.Name.ToLowerInvariant()} after {Check}: {Option} ({Effect}, {N(Before)} to {N(After)}).";
}

public sealed record DamageFact(string Who, Definition Track, decimal Amount, decimal Left, string? DamageType = null) : CombatFact
{
    public override string Kind => "damage";

    public override string Describe() => DamageType is null
        ? $"{Who} loses {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Left)} left)."
        : $"{Who} loses {N(Amount)} {Track.Name.ToLowerInvariant()} ({DamageType}, {N(Left)} left).";
}

/// <summary>Provenance for an outgoing damage modifier (for example a dragon-slayer weapon multiplier) that adjusted damage before defender resistance.</summary>
public sealed record DamageModifierFact(
    string Attacker,
    string Target,
    string SourceName,
    string? DamageType,
    decimal BaseAmount,
    decimal AdjustedAmount,
    decimal FlatDelta,
    decimal? Multiplier,
    Definition? SourceDefinition = null) : CombatFact
{
    public override string Kind => "damage_modifier";

    public override string Describe()
    {
        List<string> parts = [];
        if (FlatDelta != 0m)
        {
            parts.Add(FlatDelta > 0m ? $"+{N(FlatDelta)}" : $"-{N(-FlatDelta)}");
        }

        if (Multiplier is decimal mult)
        {
            parts.Add($"x{N(mult)}");
        }

        string detail = parts.Count > 0 ? string.Join(", ", parts) : "modified";
        string typeLabel = string.IsNullOrEmpty(DamageType) ? "damage" : $"{DamageType} damage";
        return $"{Attacker}'s {SourceName} modifies {typeLabel} against {Target} ({detail}: {N(BaseAmount)} -> {N(AdjustedAmount)}).";
    }
}

public sealed record HealFact(string Who, Definition Track, decimal Amount, decimal Now) : CombatFact
{
    public override string Kind => "heal";

    public override string Describe() => $"{Who} regains {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Now)}).";
}

public sealed record ConditionFact(string Who, string Condition, bool Applied, decimal? Rounds, Definition? ConditionDefinition = null) : CombatFact
{
    public override string Kind => Applied ? "condition_applied" : "condition_ended";

    public override string Describe()
    {
        if (!Applied)
        {
            return $"{Who} is no longer {Condition}.";
        }

        return Rounds is decimal rounds ? $"{Who} is {Condition} for {N(rounds)} round{(rounds == 1 ? "" : "s")}." : $"{Who} is {Condition}.";
    }
}

/// <summary>A creature spent from a track to pay for what it did, such as a spell slot.</summary>
public sealed record SpentFact(string Who, Definition Track, decimal Amount, decimal Left) : CombatFact
{
    public override string Kind => "spent";

    public override string Describe() => $"{Who} spends {N(Amount)} {Track.Name.ToLowerInvariant()} ({N(Left)} left).";
}

/// <summary>An item used in combat was spent or decayed into another item.</summary>
public sealed record CombatItemDecayFact(string Who, string Item, string? DecayedTo) : CombatFact
{
    public override string Kind => "item_decay";

    public override string Describe() => DecayedTo is null
        ? $"{Who}'s {Item} is spent."
        : $"{Who}'s {Item} decays into {DecayedTo}.";
}

/// <summary>A variable-power combat spell fizzled or backfired after spending its cost.</summary>
public sealed record CombatSpellOutcomeFact(string Who, string Spell, int Power, bool Succeeded, bool Backfired) : CombatFact
{
    public override string Kind => "spell_outcome";

    public override string Describe() => Backfired
        ? $"{Who}'s {Spell} (power {Power}) backfires!"
        : Succeeded
            ? $"{Who} casts {Spell} at power {Power}."
            : $"{Who}'s {Spell} (power {Power}) fizzles.";
}

/// <summary>A play fact emitted by a script hook during combat.</summary>
public sealed record CombatHookFact(string HookKind, string Text, bool IsTraceOnly = false) : CombatFact
{
    public override string Kind => HookKind;

    public override bool TraceOnly => IsTraceOnly;

    public override string Describe() => Text;
}

/// <summary>A creature reacted out of turn to another.</summary>
public sealed record ReactionFact(string Who, string Reaction, string To) : CombatFact
{
    public override string Kind => "reaction";

    public override string Describe() => $"{Who} reacts to {To}: {Reaction}.";
}

/// <summary>A creature's time in the world was up, so it left the fight.</summary>
public sealed record DepartedFact(string Who) : CombatFact
{
    public override string Kind => "departed";

    public override string Describe() => $"{Who} is gone.";
}

/// <summary>A creature moved on the combat field.</summary>
public sealed record MoveFact(string Who, Cell From, Cell To, int Cells) : CombatFact
{
    public override string Kind => "move";

    public override string Describe() => $"{Who} moves {Cells} cell{(Cells == 1 ? "" : "s")} to ({To.X}, {To.Y}).";
}

public sealed record EscapedFact(string Who) : CombatFact
{
    public override string Kind => "escaped";

    public override string Describe() => $"{Who} flees the field.";
}

public sealed record DefeatedFact(string Who) : CombatFact
{
    public override string Kind => "defeated";

    public override string Describe() => $"{Who} is out of the fight.";
}

/// <summary>Someone died in the fight, or was brought back from the dead.</summary>
public sealed record DeathFact(string Who, bool Revived) : CombatFact
{
    public override string Kind => Revived ? "revived" : "died";

    public override string Describe() => Revived ? $"{Who} is alive again." : $"{Who} dies.";
}

/// <summary>A fighter's own attitude to someone was set, or forgotten when <paramref name="Attitude"/> is <c>none</c>.</summary>
public sealed record AttitudeFact(string Who, string Toward, string Attitude, string? Reason) : CombatFact
{
    public override string Kind => "attitude_set";

    public override string Describe() => Attitudes.Describe(Who, Toward, Attitude, Reason);
}

public sealed record ReturnedFact(string Who) : CombatFact
{
    public override string Kind => "returned";

    public override string Describe() => $"{Who} is back in the fight.";
}

/// <summary>A creature summoned reinforcements into the fight (or called and received no answer).</summary>
public sealed record SummonFact(string Who, string Template, int Count, IReadOnlyList<string> SpawnedNames) : CombatFact
{
    public override string Kind => "summon";

    public override string Describe() => Count <= 0
        ? $"{Who} calls for help, but none answer."
        : $"{Who} summons {string.Join(", ", SpawnedNames)}.";
}

/// <summary>A creature revealed the true identities of unidentified enemy groups.</summary>
public sealed record IdentifyEnemiesFact(string Who, IReadOnlyList<string> RevealedNames) : CombatFact
{
    public override string Kind => "identify_enemies";

    public override string Describe() => RevealedNames.Count == 0
        ? $"{Who} scans the enemy ranks, but every foe is already identified."
        : $"{Who} identifies the foes: {string.Join(", ", RevealedNames)}.";
}

/// <summary>A creature's stat, track maximum, or age was permanently altered during combat.</summary>
public sealed record StatAlteredFact(string Who, string Stat, decimal Delta, decimal After) : CombatFact
{
    public override string Kind => "stat_altered";

    public override string Describe() => $"{Who}'s {Stat} changes by {(Delta >= 0 ? "+" : "")}{N(Delta)} (now {N(After)}).";
}

/// <summary>A creature's level was permanently altered (for example drained) during combat.</summary>
public sealed record LevelAlteredFact(string Who, int Delta, int NewLevel) : CombatFact
{
    public override string Kind => "level_altered";

    public override string Describe() => Delta < 0
        ? $"{Who} loses {-Delta} level{(-Delta == 1 ? "" : "s")} (now level {NewLevel})."
        : $"{Who} gains {Delta} level{(Delta == 1 ? "" : "s")} (now level {NewLevel}).";
}

/// <summary>A campaign or area variable assignment produced by a battlefield floor trigger.</summary>
public sealed record CombatTriggerVariable(string VariableId, bool AreaScoped, Value Value);

/// <summary>A battlefield floor trigger activated when a combatant stepped onto its cell.</summary>
public sealed record FieldTriggerFact(
    string Who,
    Cell At,
    IReadOnlyList<Cell> OpenedCells,
    string? Text,
    string? TriggeredEventId = null) : CombatFact
{
    public override string Kind => "field_trigger";

    public override string Describe()
    {
        if (!string.IsNullOrWhiteSpace(Text))
        {
            return Text;
        }

        if (OpenedCells.Count > 0)
        {
            string cells = string.Join(", ", OpenedCells.Select(cell => $"({cell.X},{cell.Y})"));
            return $"{Who} triggers a floor switch at ({At.X},{At.Y}), opening {cells}.";
        }

        return $"{Who} triggers a floor switch at ({At.X},{At.Y}).";
    }
}

/// <summary>A persistent combat field was placed on one or more grid cells.</summary>
public sealed record CellFieldPlacedFact(
    string Actor,
    string FieldId,
    string FieldKind,
    string FieldName,
    int Rounds,
    IReadOnlyList<Cell> Cells) : CombatFact
{
    public override string Kind => "field_placed";

    public override string Describe()
    {
        string cells = string.Join(", ", Cells.Select(cell => $"({cell.X},{cell.Y})"));
        return $"{Actor} places {FieldName} at {cells} for {Rounds} round{(Rounds == 1 ? "" : "s")}.";
    }
}

/// <summary>A persistent combat field triggered its effect on a combatant.</summary>
public sealed record CellFieldTriggeredFact(
    string Who,
    string FieldId,
    string FieldKind,
    string FieldName,
    Cell At,
    string Trigger) : CombatFact
{
    public override string Kind => "field_triggered";

    public override string Describe() => $"{Who} is affected by {FieldName} at ({At.X},{At.Y}) ({Trigger}).";
}

/// <summary>A dispel_field operation cleared persistent combat fields (or found none to clear).</summary>
public sealed record CellFieldDispelledFact(
    string Actor,
    IReadOnlyList<string> FieldNames,
    IReadOnlyList<Cell> ClearedCells) : CombatFact
{
    public override string Kind => "field_dispelled";

    public override string Describe()
    {
        if (ClearedCells.Count == 0)
        {
            return $"{Actor} attempts to dispel fields, but none are present.";
        }

        string names = string.Join(", ", FieldNames.Distinct(StringComparer.Ordinal));
        return $"{Actor} dispels {names} across {ClearedCells.Count} cell{(ClearedCells.Count == 1 ? "" : "s")}.";
    }
}

/// <summary>A persistent combat field expired after its duration elapsed.</summary>
public sealed record CellFieldExpiredFact(string FieldId, string FieldKind, string FieldName) : CombatFact
{
    public override string Kind => "field_expired";

    public override string Describe() => $"{FieldName} fades away.";
}

/// <summary>A combatant switched allegiance (charm/mind control) or reverted to its original side.</summary>
public sealed record SideSwitchedFact(string Who, int NewSide, int? Rounds, bool Reverted) : CombatFact
{
    public override string Kind => "side_switched";

    public override string Describe() => Reverted
        ? $"{Who} shakes off mind control and returns to side {NewSide}."
        : Rounds is int duration
            ? $"{Who} switches to side {NewSide} for {duration} turn{(duration == 1 ? "" : "s")}."
            : $"{Who} switches to side {NewSide}.";
}

/// <summary>A combatant transformed into another character definition or reverted to its original form.</summary>
public sealed record TransformedFact(string Who, string FormName, int? Rounds, bool Reverted) : CombatFact
{
    public override string Kind => "transformed";

    public override string Describe() => Reverted
        ? $"{Who} reverts to its true form."
        : Rounds is int duration
            ? $"{Who} transforms into {FormName} for {duration} turn{(duration == 1 ? "" : "s")}."
            : $"{Who} transforms into {FormName}.";
}

/// <summary>Time was stopped or resumed during combat.</summary>
public sealed record TimeStopFact(string? Actor, int? Rounds, string? Affects, bool Active) : CombatFact
{
    public override string Kind => "time_stop";

    public override string Describe() => !Active
        ? "Time resumes its normal flow."
        : $"{Actor} stops time for {Rounds} round{(Rounds == 1 ? "" : "s")}.";
}

/// <summary>Global battlefield lighting changed or was restored.</summary>
public sealed record CombatLightingFact(string? Name, bool Active, int? Rounds) : CombatFact
{
    public override string Kind => "combat_lighting";

    public override string Describe() => !Active
        ? $"{(string.IsNullOrWhiteSpace(Name) ? "Magical lighting" : Name)} fades and normal light returns."
        : Rounds is int duration
            ? $"{(string.IsNullOrWhiteSpace(Name) ? "Lighting override" : Name)} takes effect for {duration} round{(duration == 1 ? "" : "s")}."
            : $"{(string.IsNullOrWhiteSpace(Name) ? "Lighting override" : Name)} takes effect.";
}

/// <summary>An item was transferred from one combatant to another (for example pickpocket).</summary>
public sealed record ItemTransferredFact(string Actor, string From, string ItemName) : CombatFact
{
    public override string Kind => "item_transferred";

    public override string Describe() => $"{Actor} lifts {ItemName} from {From}.";
}

public sealed record EndFact(string? Winner, int Rounds) : CombatFact
{
    public override string Kind => "end";

    public override string Describe() => Winner is null
        ? $"No side won after {Rounds} round{(Rounds == 1 ? "" : "s")}."
        : $"{Winner} wins after {Rounds} round{(Rounds == 1 ? "" : "s")}.";
}

/// <summary>A module script failed while answering a combat behavior hook.</summary>
public sealed record CombatScriptFailedFact(string Module, string Call, string Reason) : CombatFact
{
    public override string Kind => "script_failed";

    public override string Describe() => $"Script error in {Module} ({Call}): {Reason}.";
}

/// <summary>A combat resistance/save check resolved with full, partial, or resisted outcome.</summary>
public sealed record CombatResistSaveFact(
    string Who,
    string Effect,
    string Outcome,
    decimal Roll,
    decimal Threshold,
    decimal Magnitude) : CombatFact
{
    public override string Kind => "resist_save";

    public override string Describe() => Outcome switch
    {
        "resist" => $"{Who} resists {Effect} (rolled {N(Roll)} vs {N(Threshold)}).",
        "partial" => $"{Who} partially resists {Effect} (rolled {N(Roll)} vs {N(Threshold)}, reduced to {N(Magnitude)}).",
        _ => $"{Who} fails to resist {Effect} (rolled {N(Roll)} vs {N(Threshold)}, full {N(Magnitude)}).",
    };
}

/// <summary>A timed combat effect (ward, cloud, barrier, aura, countdown) was applied, ticked, removed, or expired.</summary>
public sealed record CombatEffectFact(
    string Action,
    string Name,
    string KindTag,
    string Scope,
    decimal Power,
    int RemainingRounds) : CombatFact
{
    public override string Kind => "combat_effect";

    public override string Describe() => Action switch
    {
        "applied" => $"{Name} ({KindTag}, power {N(Power)}) takes hold on {Scope} for {RemainingRounds} round{(RemainingRounds == 1 ? "" : "s")}.",
        "ticked" => $"{Name} ({KindTag}, power {N(Power)}) pulses on {Scope}.",
        "removed" => $"{Name} ({KindTag}) is dispelled from {Scope}.",
        _ => $"{Name} ({KindTag}) fades from {Scope}.",
    };
}

/// <summary>A creature began a delayed spell or action that will resolve later in the round.</summary>
public sealed record CastStartedFact(string Who, string ActionName, decimal Delay) : CombatFact
{
    public override string Kind => "cast_started";

    public override string Describe() => $"{Who} begins {ActionName} (delay {N(Delay)}).";
}

/// <summary>A delayed spell or action was disrupted before it could finish resolving.</summary>
public sealed record CastInterruptedFact(string Who, string ActionName, string Reason) : CombatFact
{
    public override string Kind => "cast_interrupted";

    public override string Describe() => $"{Who}'s {ActionName} is disrupted ({Reason}).";
}

/// <summary>A side or creature failed a morale check.</summary>
public sealed record MoraleBrokenFact(string Subject, string Outcome) : CombatFact
{
    public override string Kind => "morale_broken";

    public override string Describe() => $"{Subject}'s morale breaks ({Outcome}).";
}

/// <summary>A side surrendered, ending the fight.</summary>
public sealed record SurrenderedFact(string SideName, int Side) : CombatFact
{
    public override string Kind => "surrendered";

    public override string Describe() => $"{SideName} surrenders.";
}
