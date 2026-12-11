using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private Definition? ChangeParty(Definition evt, List<PlayFact> facts)
    {
        Definition npc = _rules.Reference(evt, "$.npc");
        Character? present = _state.Party.FirstOrDefault(character => character.Npc == npc);
        StrandedCharacter? stranded = _state.Stranded.FirstOrDefault(entry => entry.Character.Npc == npc);
        bool joining = evt.Json.GetProperty("kind").GetString() == "join";
        var size = _state.Campaign.Json.GetProperty("party");
        string? refused = joining
            ? present is not null ? $"{present.Name} is already in the party."
                : stranded is not null ? $"{stranded.Character.Name} is stranded in {stranded.Area.Name} and must be rescued before rejoining."
                : _state.Party.Count >= size.GetProperty("max").GetInt32() ? "The party is at its campaign maximum; dismiss a member before recruiting." : null
            : present is null ? $"{_rules.Npcs[npc].Name} is not in the party."
                : _state.Party.Count <= size.GetProperty("min").GetInt32() ? "Dismissal would take the party below its campaign minimum." : null;
        if (refused is not null)
        {
            facts.Add(new RefusedFact(refused));
            return Next(evt, "$.on_refused");
        }

        Character character;
        if (joining)
        {
            Character? inRoster = _state.Roster.FirstOrDefault(candidate => candidate.Npc == npc);
            Character? absent = inRoster is null ? _state.AbsentNpcs.FirstOrDefault(candidate => candidate.Npc == npc) : null;
            if (inRoster is not null)
            {
                character = inRoster;
                _state.Roster.Remove(character);
            }
            else if (absent is not null)
            {
                character = absent;
                _state.AbsentNpcs.Remove(character);
            }
            else
            {
                character = _rules.Npcs[npc].Copy();
                character.Perception = null;
            }

            _state.Party.Add(character);
            Packs.Settle(_state);
        }
        else
        {
            character = present!;
            _state.Party.Remove(character);
            _state.AbsentNpcs.Add(character);
            if (ReferenceEquals(_state.ViewedCharacter, character))
            {
                _state.ViewedCharacter = null;
                _state.Picture = null;
            }
        }

        facts.Add(new PartyFact(joining, npc, character.Name, _state.Party.Count));
        return Next(evt, "$.next");
    }

    private void Reorder(string[] args, List<PlayFact> facts)
    {
        if (_state.Ended
            || _state.PendingCombat is not null
            || _state.PendingMenu is not null
            || _state.PendingCheck is not null
            || _state.PendingPay is not null
            || _state.PendingShop is not null
            || _state.PendingTemple is not null
            || _state.PendingTraining is not null
            || _state.PendingTavern is not null
            || _state.PendingVault is not null)
        {
            facts.Add(new RefusedFact("You cannot reorder the party right now."));
            return;
        }

        if (_state.Party.Count < 2)
        {
            facts.Add(new RefusedFact("The party needs at least two members to reorder."));
            return;
        }

        List<int> indices = [];
        foreach (string raw in args)
        {
            if (!int.TryParse(raw, out int value))
            {
                facts.Add(new RefusedFact("Use `reorder <from> <to>` (1-based) to swap two members, or `reorder <1> <2> ...` to set the full party order."));
                return;
            }

            indices.Add(value);
        }

        if (indices.Count == 2)
        {
            int a = indices[0];
            int b = indices[1];
            if (a < 1 || a > _state.Party.Count || b < 1 || b > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"Party members are numbered 1 to {_state.Party.Count}."));
                return;
            }

            if (a == b)
            {
                facts.Add(new RefusedFact("Choose two different party positions to swap."));
                return;
            }

            (_state.Party[a - 1], _state.Party[b - 1]) = (_state.Party[b - 1], _state.Party[a - 1]);
            facts.Add(new PartyOrderFact(_state.Party.Select(character => character.Name).ToList()));
            return;
        }

        if (indices.Count != _state.Party.Count
            || indices.Any(index => index < 1 || index > _state.Party.Count)
            || indices.Distinct().Count() != _state.Party.Count)
        {
            facts.Add(new RefusedFact($"Provide two positions to swap or a complete permutation of 1..{_state.Party.Count}."));
            return;
        }

        List<Character> reordered = indices.Select(index => _state.Party[index - 1]).ToList();
        _state.Party.Clear();
        _state.Party.AddRange(reordered);
        facts.Add(new PartyOrderFact(_state.Party.Select(character => character.Name).ToList()));
    }
}
