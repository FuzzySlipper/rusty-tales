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
            || OpenGate() is not null)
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
    private void View(int member, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return;
        }

        Character character = _state.Party[member - 1];
        if (_state.ViewEvent is null)
        {
            facts.Add(new TextFact(DescribeMemberSheet(character, member)));
            return;
        }

        if (character.Perception is null)
        {
            facts.Add(new RefusedFact($"{character.Name} has no perception result for this view."));
            return;
        }

        ViewPresentation? view = ViewFor(character);
        if (view is null)
        {
            facts.Add(new RefusedFact($"the current event has no view for {character.Perception.Mode}."));
            return;
        }

        _state.ViewedCharacter = character;
        _state.Picture = view.Picture;
        facts.Add(new ViewFact(member, character.Name, view.Mode, view.Text, view.Picture));
    }

    private string DescribeMemberSheet(Character character, int member)
    {
        string classes = character.Levels.Count == 0
            ? "Adventurer"
            : string.Join("/", character.Levels.GroupBy(l => l.Class?.Name ?? "Adventurer").Select(g => $"{g.Key} {g.Count()}"));
        List<string> tracks = CharacterSheet.Tracks(_rules, character)
            .Where(t => t.Max is not null || (t.Current is decimal c && c > 0))
            .Select(t => t.Max is decimal max ? $"{t.Track.Name} {t.Current ?? 0}/{max}" : $"{t.Track.Name} {t.Current ?? 0}")
            .ToList();
        string attrs = string.Join(", ", character.Attributes.Select(kv => $"{kv.Key.ToUpperInvariant()} {kv.Value}"));
        string worn = character.Equipment.Count == 0
            ? "none"
            : string.Join(", ", Enumerable.Range(0, character.Equipment.Count).Select(i => character.Equipment.CopyAt(i).DisplayName));
        string conditions = character.Conditions.Count == 0
            ? "none"
            : string.Join(", ", character.Conditions.Select(c => c.Name));
        string balances = character.Balances.Count == 0
            ? "none"
            : string.Join(", ", character.Balances.Select(kv => $"{kv.Value} {kv.Key}"));
        List<string> parts =
        [
            $"#{member} {character.Name} ({classes}, XP {character.Experience})",
            tracks.Count > 0 ? $"Vitals: {string.Join(", ", tracks)}" : null!,
            attrs.Length > 0 ? $"Stats: {attrs}" : null!,
            $"Worn: {worn}",
            conditions != "none" ? $"Conditions: {conditions}" : null!,
            character.Spells.Count > 0 ? $"Spells: {string.Join(", ", character.Spells.Select(s => s.Name))}" : null!,
            balances != "none" ? $"Balances: {balances}" : null!,
        ];
        return string.Join(" | ", parts.Where(p => !string.IsNullOrEmpty(p)));
    }
}
