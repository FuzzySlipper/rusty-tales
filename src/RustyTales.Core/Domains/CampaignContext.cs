using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The context the RPG's campaign runner gives domains: the domain context
/// plus the running campaign, for domains written for the RPG (the vault, the
/// grid world). A domain with no RPG code uses only <see cref="DomainContext"/>.
/// </summary>
public sealed class CampaignContext(CampaignRunner runner, DiceRoller? dice, List<PlayFact> facts)
    : DomainContext(runner.State.Domains, runner.Rules, runner.Rules.Domains, dice, facts, runner.Rules.Scripts)
{
    public override long NowMs => runner.State.Clock.ElapsedMs;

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
    public void RunChain(Definition start) => runner.RunChain(start, Dice, FactList);

    /// <summary>The event a reference field names, or null without it.</summary>
    public Definition? Next(Definition owner, string path) => runner.Next(owner, path);

    /// <summary>The party's own step toward <paramref name="direction"/> (doors, triggers, the map); whether it now stands on the next cell.</summary>
    public bool StepParty(Facing direction) => runner.StepParty(direction, Dice, FactList);

    /// <summary>
    /// Runs the operations at <paramref name="path"/> of <paramref name="owner"/> on a party member,
    /// with item the copy in its equipment slot <paramref name="itemSlot"/>; returns whether that
    /// newly leaves it down, by the combat's defeated rule (marking it so).
    /// </summary>
    public bool RunOperations(Definition owner, string path, Character member, int? itemSlot) => runner.TacticalOperations(owner, path, member, itemSlot, Dice, FactList);

    /// <summary>Pays a defeated body's spoils for its members' <paramref name="monsters"/>: their xp to the party members standing, then their loot tables.</summary>
    public void PaySpoils(IReadOnlyList<Definition> monsters) => runner.PayTacticalSpoils(monsters, Dice, FactList);

    /// <summary>The whole party is down: the campaign's wipe policy strands it and sends it on, else the game ends.</summary>
    public void DefeatParty() => runner.HandleOnMapPartyDefeat(Dice, FactList);

    /// <summary>
    /// Runs <paramref name="owner"/>'s operations at <paramref name="path"/> on a monster member
    /// (<paramref name="monster"/>, with <paramref name="member"/>'s lasting state); returns
    /// whether that leaves it down, by the combat's defeated rule (marking it so).
    /// </summary>
    public bool RunOperations(Definition owner, string path, Definition monster, ActorCombatantMember member) =>
        runner.TacticalMemberOperations(owner, path, monster, member, Dice, FactList);

    /// <summary>Presses or releases <paramref name="area"/>'s weighted plates for what now stands on them.</summary>
    public void PressPlates(Definition area) => runner.Puzzles.SyncWeightedTriggers(area, Dice, FactList);

    /// <summary>Sends a wiped party to the nearest tavern, as every command that can empty the party does.</summary>
    public void EnsureEmptyPartyWipeFallback() => runner.EnsureEmptyPartyWipeFallback(runner.State.Area, Dice, FactList);
}
