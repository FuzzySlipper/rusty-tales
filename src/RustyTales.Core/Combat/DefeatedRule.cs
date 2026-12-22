using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Combat;

/// <summary>
/// Whether a creature is out of the fight: the combat's <c>defeated</c> rule holds for it,
/// else (a ruleset with no combat) its first track is 0 or less. A character has no other
/// "down" state: on-map and tactical fights read this rule live, as a turn-based fight
/// re-evaluates it after every change, so a potion or a rest outside a fight stands one up.
/// The dead are out of it whatever the rule says: once the combat's <c>dead</c> rule has held,
/// or something killed them, only being revived ends it.
/// </summary>
public static class DefeatedRule
{
    /// <summary>The combat a fight outside an encounter reads the rule from: the ruleset's first.</summary>
    public static Definition? DefaultCombat(RuleSet rules) => rules.FirstCombat;

    /// <summary>The track that rule's combat is fought over, else (a ruleset with no combat) the first.</summary>
    public static Definition CombatTrack(RuleSet rules) =>
        DefaultCombat(rules) is Definition combat && rules.References.TryGetValue((combat, "$.track"), out Definition? track)
            ? track
            : rules.Tracks.Values.First();

    /// <summary>How long a round lasts outside a turn-based fight, in game milliseconds: that combat's <c>round_seconds</c>, or null in a ruleset with no combat.</summary>
    public static decimal? RoundMs(RuleSet rules) =>
        DefaultCombat(rules) is Definition combat ? combat.Json.GetProperty("round_seconds").GetDecimal() * 1000m : null;

    /// <summary>Whether that combat's fighters all act at once (<c>"turns": "simultaneous"</c>).</summary>
    public static bool SimultaneousTurns(RuleSet rules) =>
        DefaultCombat(rules) is Definition combat && combat.Json.TryGetProperty("turns", out System.Text.Json.JsonElement turns) && turns.ValueEquals("simultaneous");

    /// <summary>Whether the fallen still take the turns their conditions act on (that combat's <c>downed_conditions</c>).</summary>
    public static bool DownedConditions(RuleSet rules) =>
        DefaultCombat(rules)?.Json.TryGetProperty("downed_conditions", out System.Text.Json.JsonElement downed) == true && downed.GetBoolean();

    /// <summary>Marks <paramref name="creature"/> dead when the combat's <c>dead</c> rule holds for it now. Returns whether that is new.</summary>
    public static bool MarkDeath(RuleSet rules, Creature creature, Definition? combat, Evaluator evaluator)
    {
        if (creature.Durable.Dead || combat is null || combat.Json.GetProperty("dead").ValueEquals("never"))
        {
            return false;
        }

        creature.Durable.Dead = CampaignRunner.Located(combat, "$.dead", () => evaluator.Evaluate(rules.Expression(combat, "$.dead"), creature, null).Boolean);
        return creature.Durable.Dead;
    }

    public static bool Holds(RuleSet rules, Creature creature, Definition? combat, Evaluator evaluator)
    {
        if (creature.Durable.Dead)
        {
            return true;
        }

        if (combat is not null)
        {
            return CampaignRunner.Located(combat, "$.defeated", () => evaluator.Evaluate(rules.Expression(combat, "$.defeated"), creature, null).Boolean);
        }

        Definition track = rules.Tracks.Values.First();
        return evaluator.TrackCurrent(creature, track) <= 0;
    }

    /// <summary>Whether <paramref name="member"/> is out of the fight, by the ruleset's first combat; read without dice.</summary>
    public static bool Holds(RuleSet rules, Character member) =>
        member.Durable.Dead || member.HasVitals && Holds(rules, member.ToLiveCreature(member.Name), DefaultCombat(rules), new Evaluator(rules, null));
}
