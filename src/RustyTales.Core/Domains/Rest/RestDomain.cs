using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Resting: the rest event kind, the ruleset's resting policies, and their
/// checks. A rest restores tracks at once, or over timed periods that a
/// wandering encounter or a camp ambush may interrupt.
/// </summary>
public sealed class RestDomain : ITalesDomain
{
    /// <summary>The rest event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "rest",
        "The party rests: immediate restoration, or timed periods under a resting policy. Named tracks and prepared spells restore only after all periods complete.",
        [
            new("text", new TextKind(), true, "What the party sees."),
            new("tracks", new ListKind(new ReferenceKind("track")), true, "The tracks restored."),
            new("resting", new ReferenceKind("resting"), false, "A ruleset policy for timed recovery. Without it, named tracks restore immediately as before."),
            new("periods", new IntegerKind(), false, "With resting, how many whole periods to attempt; required and positive."),
            new("check_every", new IntegerKind(), false, "Optional cadence (positive integer, default 1 or policy.check_every) controlling which rest ticks run wandering/ambush checks and set is_check_tick=true on rest.tick."),
            new("advance_roaming", new BooleanKind(), false, "Whether parties with a route take their turns while this rest's time passes (default true or policy.advance_roaming; set false when rest.tick drives advance_roaming explicitly)."),
            new("wandering", new ObjectKind(
            [
                new("when", EventTypes.Guard, true, "Checked once per attempted period; may roll dice. If true, that period grants no recovery, rest stops and the event runs."),
                new("event", new ReferenceKind("event"), true, "The combat event for the wandering encounter, including its outcome chains."),
            ]), false, "A wandering encounter check during timed rest. The attempted period still advances time."),
            new("ambush", new ObjectKind(
            [
                new("chance", new NumberKind(), true, "Probability (0 to 1) of a camp ambush interrupting rest (checked once on immediate rest, or once per period during timed rest)."),
                new("encounter", new ReferenceKind("encounter"), true, "The ambushing encounter."),
                new("combat", new ReferenceKind("combat"), false, "Combat ruleset to use; omit when the ruleset declares a single combat."),
                new("text", new TextKind(), false, "Optional narration printed when the ambush interrupts rest."),
                new("on_win", new ReferenceKind("event"), false, "Optional event chained after winning the ambush."),
                new("on_lose", new ReferenceKind("event"), false, "Optional event chained after losing the ambush."),
                new("on_flee", new ReferenceKind("event"), false, "Optional event chained after fleeing the ambush."),
            ]), false, "Optional camp ambush encounter (works on both immediate and timed rest). When triggered, rest stops without recovery and combat begins."),
            new("prepare", new BooleanKind(), false, "If true, characters also prepare their memorised spells again (for classes with prepares_spells). Without it, prepared spells already cast stay spent."),
            new("require_safe", new BooleanKind(), false, "If true (or when safe_radius is given), refuses rest when any hostile tactical body in the area is actively pursuing the party or within safe_radius world units / grid steps."),
            new("safe_radius", new NumberKind(), false, "Hostile tactical proximity threshold (> 0) for safe-rest refusal (default 24 in continuous areas, 8 steps on grids). Giving safe_radius enables safe-rest checking."),
            new("unsafe_text", new TextKind(), false, "Optional refusal message when enemies are nearby (default \"You cannot rest while enemies are nearby!\")."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "camp", "kind": "rest", "text": "You rest and pray.", "tracks": ["classic:spells_1"], "resting": "classic:natural", "periods": 1 }""");

    /// <summary>The ruleset's resting policy: one period's length and what it restores.</summary>
    public static DefinitionType Policy { get; } = new(
        "resting",
        "Rules for one period of rest: its duration and track recovery. Campaign rest events choose this policy and how many periods.",
        [
            new("unit", new EnumKind(["rounds", "minutes", "hours", "days"]), true, "The duration of one period."),
            new("unit_minutes", new IntegerKind(), false, "With unit \"minutes\", how many game minutes one period lasts (positive integer, default 1; for example 10 for 10-minute rest ticks)."),
            new("check_every", new IntegerKind(), false, "Optional default periodic check cadence in periods (positive integer, default 1; for example 6 to check every 6th tick)."),
            new("advance_roaming", new BooleanKind(), false, "Optional default for whether parties with a route take their turns while a rest's time passes (default true; set false when rest.tick calls advance_roaming on its own cadence)."),
            new("combat", new ReferenceKind("combat"), false, "With rounds, the combat definition that owns round_seconds; required. Otherwise omit it."),
            new("restore", new ListKind(new ObjectKind(
            [
                new("track", new ReferenceKind("track"), true, "The track to heal."),
                new("amount", new ExpressionKind(ExprType.Number, Roots.Self), true, "Recovery each uninterrupted period, up to the track's restore cap; self is the resting character."),
            ])), true, "Recovery per period, in order. An empty list advances time without gradual recovery."),
        ],
        """{ "type": "resting", "id": "natural", "unit": "days", "restore": [{ "track": "hit_points", "amount": "1" }] }""");

    public string Id => "rest";

    public string Description => "Resting: the rest event kind, the ruleset's resting policies, and recovery over timed periods that wandering encounters and camp ambushes interrupt.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Policy);
        domain.Kind(new DefinitionKind("event", Kind, Run));
        domain.HookPoint(RpgHooks.RestTick);
        domain.SetCheck("event.rest", Check);
    }

    private static IDefinition? Run(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Resting.Rest((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition resting in rules.OfType(Policy))
        {
            string unit = resting.Json.GetProperty("unit").GetString()!;
            bool rounds = unit == "rounds";
            bool minutes = unit == "minutes";
            bool combat = resting.Json.TryGetProperty("combat", out _);
            if (rounds && !combat)
            {
                Error(resting, "resting.duration", "$.combat", "A rounds policy needs a combat reference for the ruleset's round_seconds.");
            }
            else if (!rounds && combat)
            {
                Error(resting, "resting.duration", "$.combat", "combat only applies to a rounds policy; omit it for minutes, hours or days.");
            }

            if (resting.Json.TryGetProperty("unit_minutes", out JsonElement unitMinutesEl))
            {
                if (!minutes)
                {
                    Error(resting, "resting.duration", "$.unit_minutes", "unit_minutes only applies when unit is \"minutes\".");
                }
                else if (unitMinutesEl.GetInt32() < 1)
                {
                    Error(resting, "resting.duration", "$.unit_minutes", "unit_minutes must be at least 1.");
                }
            }

            if (resting.Json.TryGetProperty("check_every", out JsonElement policyCheckEvery) && policyCheckEvery.GetInt32() < 1)
            {
                Error(resting, "resting.duration", "$.check_every", "check_every must be at least 1.");
            }
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == "rest"))
        {
            bool timed = definition.Json.TryGetProperty("resting", out _);
            if (timed && (!definition.Json.TryGetProperty("periods", out JsonElement count) || count.GetInt32() <= 0))
            {
                Error(definition, "event.rest", "$.periods", "Timed rest requires a positive whole number of periods.");
            }
            else if (!timed && (definition.Json.TryGetProperty("periods", out _) || definition.Json.TryGetProperty("wandering", out _) || definition.Json.TryGetProperty("check_every", out _)))
            {
                Error(definition, "event.rest", "$", "periods, check_every, and wandering require a resting policy; omit them for immediate rest.");
            }

            if (definition.Json.TryGetProperty("check_every", out JsonElement evtCheckEvery) && evtCheckEvery.GetInt32() < 1)
            {
                Error(definition, "event.rest", "$.check_every", "check_every must be at least 1.");
            }

            if (rules.References.TryGetValue((definition, "$.wandering.event"), out Definition? roaming) && roaming.Json.GetProperty("kind").GetString() != "combat")
            {
                Error(definition, "event.rest", "$.wandering.event", "The wandering event must have kind combat, with an encounter and its outcome chains.");
            }

            if (definition.Json.TryGetProperty("prepare", out JsonElement prepare) && prepare.GetBoolean() && !rules.Domains.Domains.Any(registered => registered is SpellsDomain))
            {
                Error(definition, "event.rest", "$.prepare", "Preparing spells is the spells domain's, and this module set leaves it out; leave prepare out.");
            }

            if (definition.Json.TryGetProperty("safe_radius", out JsonElement safeRadiusEl) && safeRadiusEl.GetDouble() <= 0)
            {
                Error(definition, "event.rest", "$.safe_radius", "safe_radius must be greater than 0.");
            }

            if (definition.Json.TryGetProperty("ambush", out JsonElement ambush))
            {
                if (!CombatDomain.IsIn(rules.Domains) || !PartyDomain.IsIn(rules.Domains))
                {
                    Error(definition, "event.rest", "$.ambush", "A camp ambush puts the party in a turn fight, and this module set leaves out the combat or party domain.");
                }

                decimal chance = ambush.GetProperty("chance").GetDecimal();
                if (chance < 0 || chance > 1)
                {
                    Error(definition, "event.rest", "$.ambush.chance", "Camp ambush chance must be between 0 and 1.");
                }

                if (!ambush.TryGetProperty("combat", out _) && rules.OfType(DefinitionTypes.Combat).Count() != 1)
                {
                    Error(definition, "event.rest", "$.ambush.combat", "Specify ambush.combat when the ruleset declares more than one combat definition.");
                }
            }
        }
    }
}
