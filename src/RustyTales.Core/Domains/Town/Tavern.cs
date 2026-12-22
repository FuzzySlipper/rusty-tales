using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A tavern: forming the party from the roster, pooling and dividing coin, and recovering stranded members.</summary>
public sealed class Tavern(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>The open tavern event, saved in the <see cref="TavernDomain"/> section.</summary>
    private OpenEvent Opened => TavernDomain.StateOf(State.Domains);

    public TavernFact? Snapshot()
    {
        if (Opened.Open is not Definition tavern)
        {
            return null;
        }

        List<string> party = State.Party.Select(FormatRosterEntry).ToList();
        List<string> roster = State.Roster.Select(FormatRosterEntry).ToList();
        List<string> stranded = State.Stranded
            .Select(character => character.Position is CharacterPosition at ? $"{character.Name} ({at.Area.Name} [{at.X}, {at.Y}])" : character.Name)
            .ToList();
        return new TavernFact(tavern.Json.GetProperty("text").GetString()!, party, roster, stranded);
    }

    private static string FormatRosterEntry(Character character)
    {
        string cls = string.IsNullOrWhiteSpace(character.ClassText) ? $"Level {character.Level}" : character.ClassText;
        string conditions = character.Conditions.Count == 0
            ? ""
            : $" [{string.Join(", ", character.Conditions.Select(c => c.Name))}]";
        return $"{character.Name} ({cls}){conditions}";
    }

    internal void TavernAdd(int rosterIndex, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("add can only be used while inside a tavern."));
            return;
        }

        if (rosterIndex < 1 || rosterIndex > State.Roster.Count)
        {
            facts.Add(new RefusedFact(State.Roster.Count == 0
                ? "there is no one waiting in the tavern roster."
                : $"choose a waiting roster member from 1 to {State.Roster.Count}: add <roster>."));
            return;
        }

        int max = PartyDomain.SizeOf(State.Campaign).Max;
        if (State.Party.Count >= max)
        {
            facts.Add(new RefusedFact($"the party is full ({max} members). Remove or swap someone first."));
            return;
        }

        Character incoming = State.Roster[rosterIndex - 1];
        State.Roster.RemoveAt(rosterIndex - 1);
        State.Party.Add(incoming);
        runner.Packs.Settle(State);
        facts.Add(new RosterFact("added", incoming.Name));
        facts.Add(Snapshot()!);
    }

    internal void TavernRemove(int memberIndex, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("remove can only be used while inside a tavern."));
            return;
        }

        if (memberIndex < 1 || memberIndex > State.Party.Count)
        {
            facts.Add(new RefusedFact(State.Party.Count == 0
                ? "the active party is already empty."
                : $"choose an active party member from 1 to {State.Party.Count}: remove <member>."));
            return;
        }

        Character outgoing = State.Party[memberIndex - 1];
        State.Party.RemoveAt(memberIndex - 1);
        Systemic.SystemicDomain.MarkClockIndexDirty(State);
        State.Roster.Add(outgoing);
        facts.Add(new RosterFact("removed", outgoing.Name));
        facts.Add(Snapshot()!);
    }

    internal void TavernSwap(int memberIndex, int rosterIndex, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("swap can only be used while inside a tavern."));
            return;
        }

        if (memberIndex < 1 || memberIndex > State.Party.Count)
        {
            facts.Add(new RefusedFact($"choose an active party member from 1 to {State.Party.Count}: swap <member> <roster>."));
            return;
        }

        if (rosterIndex < 1 || rosterIndex > State.Roster.Count)
        {
            facts.Add(new RefusedFact($"choose a waiting roster member from 1 to {State.Roster.Count}: swap <member> <roster>."));
            return;
        }

        Character outgoing = State.Party[memberIndex - 1];
        Character incoming = State.Roster[rosterIndex - 1];
        State.Party[memberIndex - 1] = incoming;
        State.Roster[rosterIndex - 1] = outgoing;
        runner.Packs.Settle(State);
        facts.Add(new RosterFact("swapped", $"{outgoing.Name} <-> {incoming.Name}"));
        facts.Add(Snapshot()!);
    }

    internal void TavernPool(int? recipientIndex, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition tavern)
        {
            facts.Add(new RefusedFact("pool can only be used while inside a tavern."));
            return;
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("the active party is empty; add at least one member before pooling currency."));
            return;
        }

        int member = recipientIndex ?? 1;
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"choose an active party member from 1 to {State.Party.Count}: pool [member]."));
            return;
        }

        List<Definition> currencies = TavernCurrencies(tavern);
        if (currencies.Count == 0)
        {
            facts.Add(new RefusedFact("this ruleset declares no currency to pool."));
            return;
        }

        Character recipient = State.Party[member - 1];
        foreach (Definition currency in currencies)
        {
            decimal total = CurrencyLedger.Total(State.Party, currency.Id);
            foreach (Character character in State.Party)
            {
                character.Balances[currency.Id] = 0;
            }

            recipient.Balances[currency.Id] = total;
            facts.Add(new CurrencyTransferFact("pool", currency.Name, total, recipient.Name));
        }

        facts.Add(Snapshot()!);
    }

    internal void TavernDivvy(List<PlayFact> facts)
    {
        if (Opened.Open is not Definition tavern)
        {
            facts.Add(new RefusedFact("divvy can only be used while inside a tavern."));
            return;
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("the active party is empty; add at least one member before dividing currency."));
            return;
        }

        List<Definition> currencies = TavernCurrencies(tavern);
        if (currencies.Count == 0)
        {
            facts.Add(new RefusedFact("this ruleset declares no currency to divide."));
            return;
        }

        int count = State.Party.Count;
        foreach (Definition currency in currencies)
        {
            decimal total = CurrencyLedger.Total(State.Party, currency.Id);
            decimal share = decimal.Truncate(total / count);
            decimal remainder = total - share * count;
            for (int index = 0; index < count; index++)
            {
                State.Party[index].Balances[currency.Id] = index == 0 ? share + remainder : share;
            }

            facts.Add(new CurrencyTransferFact("divvy", currency.Name, total));
        }

        facts.Add(Snapshot()!);
    }

    internal void LeaveTavern(DiceRoller dice, List<PlayFact> facts)
    {
        Definition tavern = Opened.Open!;
        int min = PartyDomain.SizeOf(State.Campaign).Min;
        if (State.Party.Count < min)
        {
            facts.Add(new RefusedFact($"you need at least {min} active party member{(min == 1 ? "" : "s")} before leaving the tavern (currently {State.Party.Count}). Use add <roster>."));
            return;
        }

        Opened.Open = null;
        facts.Add(new TextFact("The party leaves the tavern."));
        if (runner.Chain.Next(tavern, "$.next") is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }
    }

    private List<Definition> TavernCurrencies(Definition tavern)
    {
        if (tavern.Json.TryGetProperty("currency", out _))
        {
            return [Rules.Reference(tavern, "$.currency")];
        }

        return Rules.Currencies.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Stranded characters currently at the party's area and cell.</summary>
    public IReadOnlyList<Character> StrandedHere()
    {
        return State.Stranded
            .Where(character => character.Position is CharacterPosition at && at.Area == State.Area && at.X == State.X && at.Y == State.Y)
            .ToList();
    }

    internal void Recover(int? selectedIndex, List<PlayFact> facts)
    {
        List<Character> here = StrandedHere().ToList();
        if (here.Count == 0)
        {
            facts.Add(new RefusedFact("there are no stranded adventurers at this location to recover."));
            return;
        }

        int max = PartyDomain.SizeOf(State.Campaign).Max;
        int room = max - State.Party.Count;
        if (room <= 0)
        {
            facts.Add(new RefusedFact($"the party is already full ({max} members); leave room to carry fallen companions back."));
            return;
        }

        List<Character> targets;
        if (selectedIndex is int chosen)
        {
            if (chosen < 1 || chosen > here.Count)
            {
                facts.Add(new RefusedFact($"choose a stranded adventurer from 1 to {here.Count}: recover [n]."));
                return;
            }

            targets = [here[chosen - 1]];
        }
        else
        {
            targets = here.Take(room).ToList();
        }

        foreach (Character character in targets)
        {
            State.Stranded.Remove(character);
            State.Party.Add(character);
            facts.Add(new RecoveredFact(character.Name, State.Area.Name, State.X, State.Y));
        }

        runner.Packs.Settle(State);
        int leftBehind = here.Count - targets.Count;
        if (leftBehind > 0)
        {
            facts.Add(new TextFact($"{leftBehind} stranded companion{(leftBehind == 1 ? " remains" : "s remain")} here; return with more room to recover them."));
        }
    }
}
