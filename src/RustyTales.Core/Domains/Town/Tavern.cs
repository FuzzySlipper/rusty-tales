using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    public TavernFact? Tavern()
    {
        if (_state.PendingTavern is not Definition tavern)
        {
            return null;
        }

        List<string> party = _state.Party.Select(FormatRosterEntry).ToList();
        List<string> roster = _state.Roster.Select(FormatRosterEntry).ToList();
        List<string> stranded = _state.Stranded
            .Select(entry => $"{entry.Character.Name} ({entry.Area.Name} [{entry.X}, {entry.Y}])")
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

    private void TavernAdd(int rosterIndex, List<PlayFact> facts)
    {
        if (_state.PendingTavern is null)
        {
            facts.Add(new RefusedFact("add can only be used while inside a tavern."));
            return;
        }

        if (rosterIndex < 1 || rosterIndex > _state.Roster.Count)
        {
            facts.Add(new RefusedFact(_state.Roster.Count == 0
                ? "there is no one waiting in the tavern roster."
                : $"choose a waiting roster member from 1 to {_state.Roster.Count}: add <roster>."));
            return;
        }

        int max = _state.Campaign.Json.GetProperty("party").GetProperty("max").GetInt32();
        if (_state.Party.Count >= max)
        {
            facts.Add(new RefusedFact($"the party is full ({max} members). Remove or swap someone first."));
            return;
        }

        Character incoming = _state.Roster[rosterIndex - 1];
        _state.Roster.RemoveAt(rosterIndex - 1);
        _state.Party.Add(incoming);
        Packs.Settle(_state);
        facts.Add(new RosterFact("added", incoming.Name));
        facts.Add(Tavern()!);
    }

    private void TavernRemove(int memberIndex, List<PlayFact> facts)
    {
        if (_state.PendingTavern is null)
        {
            facts.Add(new RefusedFact("remove can only be used while inside a tavern."));
            return;
        }

        if (memberIndex < 1 || memberIndex > _state.Party.Count)
        {
            facts.Add(new RefusedFact(_state.Party.Count == 0
                ? "the active party is already empty."
                : $"choose an active party member from 1 to {_state.Party.Count}: remove <member>."));
            return;
        }

        Character outgoing = _state.Party[memberIndex - 1];
        _state.Party.RemoveAt(memberIndex - 1);
        _state.Roster.Add(outgoing);
        facts.Add(new RosterFact("removed", outgoing.Name));
        facts.Add(Tavern()!);
    }

    private void TavernSwap(int memberIndex, int rosterIndex, List<PlayFact> facts)
    {
        if (_state.PendingTavern is null)
        {
            facts.Add(new RefusedFact("swap can only be used while inside a tavern."));
            return;
        }

        if (memberIndex < 1 || memberIndex > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"choose an active party member from 1 to {_state.Party.Count}: swap <member> <roster>."));
            return;
        }

        if (rosterIndex < 1 || rosterIndex > _state.Roster.Count)
        {
            facts.Add(new RefusedFact($"choose a waiting roster member from 1 to {_state.Roster.Count}: swap <member> <roster>."));
            return;
        }

        Character outgoing = _state.Party[memberIndex - 1];
        Character incoming = _state.Roster[rosterIndex - 1];
        _state.Party[memberIndex - 1] = incoming;
        _state.Roster[rosterIndex - 1] = outgoing;
        Packs.Settle(_state);
        facts.Add(new RosterFact("swapped", $"{outgoing.Name} <-> {incoming.Name}"));
        facts.Add(Tavern()!);
    }

    private void TavernPool(int? recipientIndex, List<PlayFact> facts)
    {
        if (_state.PendingTavern is not Definition tavern)
        {
            facts.Add(new RefusedFact("pool can only be used while inside a tavern."));
            return;
        }

        if (_state.Party.Count == 0)
        {
            facts.Add(new RefusedFact("the active party is empty; add at least one member before pooling currency."));
            return;
        }

        int member = recipientIndex ?? 1;
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"choose an active party member from 1 to {_state.Party.Count}: pool [member]."));
            return;
        }

        List<Definition> currencies = TavernCurrencies(tavern);
        if (currencies.Count == 0)
        {
            facts.Add(new RefusedFact("this ruleset declares no currency to pool."));
            return;
        }

        Character recipient = _state.Party[member - 1];
        foreach (Definition currency in currencies)
        {
            decimal total = CurrencyLedger.Total(_state.Party, currency.Id);
            foreach (Character character in _state.Party)
            {
                character.Balances[currency.Id] = 0;
            }

            recipient.Balances[currency.Id] = total;
            facts.Add(new CurrencyTransferFact("pool", currency.Name, total, recipient.Name));
        }

        facts.Add(Tavern()!);
    }

    private void TavernDivvy(List<PlayFact> facts)
    {
        if (_state.PendingTavern is not Definition tavern)
        {
            facts.Add(new RefusedFact("divvy can only be used while inside a tavern."));
            return;
        }

        if (_state.Party.Count == 0)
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

        int count = _state.Party.Count;
        foreach (Definition currency in currencies)
        {
            decimal total = CurrencyLedger.Total(_state.Party, currency.Id);
            decimal share = decimal.Truncate(total / count);
            decimal remainder = total - share * count;
            for (int index = 0; index < count; index++)
            {
                _state.Party[index].Balances[currency.Id] = index == 0 ? share + remainder : share;
            }

            facts.Add(new CurrencyTransferFact("divvy", currency.Name, total));
        }

        facts.Add(Tavern()!);
    }

    private void LeaveTavern(DiceRoller dice, List<PlayFact> facts)
    {
        Definition tavern = _state.PendingTavern!;
        int min = _state.Campaign.Json.GetProperty("party").GetProperty("min").GetInt32();
        if (_state.Party.Count < min)
        {
            facts.Add(new RefusedFact($"you need at least {min} active party member{(min == 1 ? "" : "s")} before leaving the tavern (currently {_state.Party.Count}). Use add <roster>."));
            return;
        }

        _state.PendingTavern = null;
        facts.Add(new TextFact("The party leaves the tavern."));
        if (Next(tavern, "$.next") is Definition next)
        {
            RunChain(next, dice, facts);
        }
    }

    private List<Definition> TavernCurrencies(Definition tavern)
    {
        if (tavern.Json.TryGetProperty("currency", out _))
        {
            return [_rules.Reference(tavern, "$.currency")];
        }

        return _rules.Currencies.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Stranded characters currently at the party's area and cell.</summary>
    public IReadOnlyList<StrandedCharacter> StrandedHere()
    {
        return _state.Stranded
            .Where(entry => entry.Area == _state.Area && entry.X == _state.X && entry.Y == _state.Y)
            .ToList();
    }

    private void Recover(int? selectedIndex, List<PlayFact> facts)
    {
        List<StrandedCharacter> here = StrandedHere().ToList();
        if (here.Count == 0)
        {
            facts.Add(new RefusedFact("there are no stranded adventurers at this location to recover."));
            return;
        }

        int max = _state.Campaign.Json.GetProperty("party").GetProperty("max").GetInt32();
        int room = max - _state.Party.Count;
        if (room <= 0)
        {
            facts.Add(new RefusedFact($"the party is already full ({max} members); leave room to carry fallen companions back."));
            return;
        }

        List<StrandedCharacter> targets;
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

        foreach (StrandedCharacter entry in targets)
        {
            _state.Stranded.Remove(entry);
            _state.Party.Add(entry.Character);
            facts.Add(new RecoveredFact(entry.Character.Name, _state.Area.Name, _state.X, _state.Y));
        }

        Packs.Settle(_state);
        int leftBehind = here.Count - targets.Count;
        if (leftBehind > 0)
        {
            facts.Add(new TextFact($"{leftBehind} stranded companion{(leftBehind == 1 ? " remains" : "s remain")} here; return with more room to recover them."));
        }
    }
}
