using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The context the RPG's campaign runner gives domains: the domain context
/// plus the running campaign, for domains written for the RPG (the vault, the
/// grid world). A domain with no RPG code uses only <see cref="DomainContext"/>.
/// </summary>
/// <param name="scripts">Whether modules' scripts take part; not when the game is only being looked at.</param>
public sealed class CampaignContext(CampaignRunner runner, DiceRoller? dice, List<PlayFact> facts, bool scripts = true)
    : DomainContext(runner.State.Domains, runner.Rules, runner.Rules.Domains, dice, facts, scripts ? runner.Rules.Scripts : null)
{
    public override long NowMs => runner.State.Clock.PresentMs;

    public override long CalendarMs => runner.State.Time.GameMs;

    public override string CalendarText(long calendarMs) => runner.Calendar.DateAt(calendarMs).Formatted;

    public override DomainContext WithoutDice() =>
        DiceOrNull is null ? this : new CampaignContext(runner, null, FactList);

    public override DomainContext DetachedReadOnly(List<PlayFact> scratchFacts) =>
        new CampaignContext(runner, null, scratchFacts);

    public override DomainContext ForScheduledWork(string identity) =>
        DiceOrNull is DiceRoller dice
            ? new CampaignContext(runner, dice.Keyed(runner.State.Seed, identity), FactList) { TryDeferScriptOperation = TryDeferScriptOperation }
            : this;

    public override bool IsPageWaitPaused => runner.AwaitingPageWait;

    public override void DeferAfterPageWait(Action<DomainContext> continuation) => runner.DeferAfterPageWait(continuation);

    public CampaignRunner Runner => runner;

    public CampaignState Campaign => runner.State;

    public RuleSet Rules => runner.Rules;

    /// <summary>The facts list, for the runner's methods that add to it.</summary>
    public List<PlayFact> FactSink => FactList;

    /// <summary>The campaign behind <paramref name="context"/>, which the campaign runner always made.</summary>
    /// <exception cref="InvalidOperationException">An RPG domain ran outside a campaign.</exception>
    public static CampaignContext Of(DomainContext context) =>
        context as CampaignContext ?? throw new InvalidOperationException("This domain runs only inside a campaign.");

    /// <summary>The rule set behind a definition lookup; module loading always gives domains a <see cref="RuleSet"/>.</summary>
    public static RuleSet RulesOf(IDefinitionLookup definitions) => (RuleSet)definitions;

    /// <summary>Runs the event chain from <paramref name="start"/>.</summary>
    public void RunChain(Definition start) => runner.Chain.Run(start, Dice, FactList);

    /// <summary>The event a reference field names, or null without it.</summary>
    public Definition? Next(Definition owner, string path) => runner.Chain.Next(owner, path);

    /// <summary>The party's own step toward <paramref name="direction"/> (doors, triggers, the map); whether it now stands on the next cell.</summary>
    public bool StepParty(Facing direction) => runner.StepParty(direction, Dice, FactList);

    /// <summary>
    /// Runs the operations at <paramref name="path"/> of <paramref name="owner"/> on a character,
    /// with item the copy in its equipment slot <paramref name="itemSlot"/>; returns whether that
    /// newly leaves it down, by the combat's defeated rule.
    /// </summary>
    public bool RunOperations(Definition owner, string path, Character member, int? itemSlot) => runner.TacticalOperations(owner, path, member, itemSlot, Dice, FactList);

    /// <summary>The whole party is down: the campaign's wipe policy strands it and sends it on, else the game ends.</summary>
    public void DefeatParty() => runner.PartyStatus.Defeat(Dice, FactList);

    /// <summary>Runs a full ruleset <c>action</c> for a tactical hit with attacker, weapon and defender.</summary>
    public (bool Down, decimal DamageDealt) RunCombatAction(Definition combatAction, Character attacker, ItemCopy? weapon, Character defender) =>
        runner.TacticalCombatAction(combatAction, attacker, weapon, defender, Dice, FactList);

    public Definition PrimaryTrack => runner.DefaultPrimaryTrack();

    /// <summary>Presses or releases <paramref name="area"/>'s weighted plates for what now stands on them.</summary>
    public void PressPlates(Definition area) => runner.Puzzles.SyncWeightedTriggers(area, Dice, FactList);

    public override IReadOnlyList<string> Creatures() => runner.State.Party.Select(member => member.Id).ToList();

    public override string? RunOperations(string operations, string creature)
    {
        if (Rules.Find(RpgScriptsDomain.Operations, operations, out string? problem) is not Definition owner)
        {
            return problem;
        }

        return RunOperations(owner, creature);
    }

    internal string? RunOperations(Definition owner, string creature)
    {
        Character? member = Campaign.Characters.AllCharacters.Find(creature);
        if (member is null || Campaign.Party.Contains(member))
        {
            if (World() is TacticalWorld here)
            {
                return here.Operate(creature, owner);
            }
        }
        else if (State.Find(TacticsDomain.Section) is TacticsState tactics
            && (tactics.WhereIs(creature)?.Area ?? tactics.FallenWith(creature)?.Area) is string area
            && TacticalWorld.OpenForArea(this, area, tactics.Now(Campaign.Clock)) is TacticalWorld there)
        {
            return there.Operate(creature, owner);
        }

        if (member is null)
        {
            return $"no character has the ID '{creature}'.";
        }

        bool down = runner.TacticalOperations(owner, "$.operations", member, null, Dice, FactList);
        if (!Campaign.Party.Contains(member))
        {
            return null;
        }

        bool vitalDown = down
            && State.Find(Tactics.TacticsFormations.Section) is not null
            && Tactics.PartyFormation.PositionOf(runner, member)?.Vital == true;
        if (down && !Campaign.Ended && (vitalDown || Campaign.Party.All(standing => DefeatedRule.Holds(Rules, standing))))
        {
            // The last member standing (or a vital formation holder) fell: the wipe policy, else the end.
            DefeatParty();
        }

        return null;
    }

    public override string? RunEvent(string evt)
    {
        if (Rules.Find(DefinitionTypes.Event, evt, out string? problem) is not Definition start)
        {
            return problem;
        }

        if (runner.IsWorldHeld())
        {
            Campaign.PendingEvents.Add(new PendingEvent(start));
        }
        else
        {
            RunChain(start);
        }

        return null;
    }

    public override Value Evaluate(string expression, string? creature = null)
    {
        Creature? self = null;
        if (creature is not null)
        {
            self = World()?.SelfOf(creature) ?? Campaign.Characters.AllCharacters.Find(creature)?.ToCreature();
            if (self is null)
            {
                throw new ExpressionException($"there is no creature called '{creature}' here for self", 0);
            }
        }

        CompiledExpression compiled = Rules.Compile(expression, Campaign.Campaign.Module, Roots.Campaign | Roots.Area | (self is null ? Roots.None : Roots.Self));
        return new Evaluator(Rules, DiceIfAny).Evaluate(compiled, runner.Operations.Scope(self));
    }

    public override string? StartAction(string actor, string action, string? at = null)
    {
        if (World() is not TacticalWorld world)
        {
            return "there is no tactical area here to act in.";
        }

        return TacticsCommands.RealTimeRefusal(this) ?? world.Start(actor, action, at);
    }

    /// <summary>The tactical world of the area the party is in, at this moment of the step, or null outside one or when the tactics domain isn't registered.</summary>
    internal TacticalWorld? World() => State.Find(TacticsDomain.Section) is TacticsState tactics ? TacticalWorld.Open(this, tactics.Now(Campaign.Clock)) : null;

    /// <summary>Sends a wiped party to the nearest tavern, as every command that can empty the party does.</summary>
    public void EnsureEmptyPartyWipeFallback() => runner.PartyStatus.EnsureEmptyPartyWipeFallback(runner.State.Area, Dice, FactList);
}
