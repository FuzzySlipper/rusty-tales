using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains;

/// <summary>Who is in the party and in what order: characters joining and leaving, reordering, and a member's sheet or view.</summary>
public sealed class PartyMembers(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal Definition? Change(Definition evt, List<PlayFact> facts)
    {
        Definition definition = Rules.Reference(evt, "$.character");
        Character? present = State.Party.FirstOrDefault(character => character.Template == definition);
        Character? stranded = State.Stranded.FirstOrDefault(character => character.Template == definition);
        bool joining = evt.Json.GetProperty("kind").GetString() == "join";
        (int Min, int Max) size = PartyDomain.SizeOf(State.Campaign);
        string? refused = joining
            ? present is not null ? $"{present.Name} is already in the party."
                : stranded is not null ? $"{stranded.Name} is stranded in {stranded.Position?.Area.Name ?? "parts unknown"} and must be rescued before rejoining."
                : State.Party.Count >= size.Max ? "The party is at its campaign maximum; dismiss a member before recruiting." : null
            : present is null ? $"{Rules.Prototypes[definition].Name} is not in the party."
                : State.Party.Count <= size.Min ? "Dismissal would take the party below its campaign minimum." : null;
        if (refused is not null)
        {
            facts.Add(new RefusedFact(refused));
            return runner.Chain.Next(evt, "$.on_refused");
        }

        Character character;
        if (joining)
        {
            Character? inRoster = State.Roster.FirstOrDefault(candidate => candidate.Template == definition);
            Character? absent = inRoster is null ? State.Dismissed.FirstOrDefault(candidate => candidate.Template == definition) : null;
            if (inRoster is not null)
            {
                character = inRoster;
                State.Roster.Remove(character);
            }
            else if (absent is not null)
            {
                character = absent;
                State.Dismissed.Remove(character);
            }
            else if (State.Characters.AllCharacters.Find(new CharacterSource(definition.QualifiedId).Id) is Character resident)
            {
                character = resident;
                Whereabouts.Set(runner, character, null);
            }
            else
            {
                character = Rules.Prototypes[definition].Copy();
                if (!State.Characters.AllCharacters.AddNew(character, out string problem))
                {
                    facts.Add(new RefusedFact(problem));
                    return runner.Chain.Next(evt, "$.on_refused");
                }

                CharacterMaker.Finish(Rules, character, State.Seed);
            }

            State.Party.Add(character);
            runner.Packs.Settle(State);
        }
        else
        {
            character = present!;
            State.Party.Remove(character);
            Systemic.SystemicDomain.MarkClockIndexDirty(State);
            State.Dismissed.Add(character);
            runner.Actors.SendHome(character);
            if (ReferenceEquals(State.ViewedCharacter, character))
            {
                State.ViewedCharacter = null;
                State.Picture = null;
            }
        }

        facts.Add(new PartyFact(joining, definition, character.Name, State.Party.Count));
        return runner.Chain.Next(evt, "$.next");
    }

    internal void Reorder(string[] args, List<PlayFact> facts)
    {
        if (State.Ended
            || State.PendingCombat is not null
            || State.PendingMenu is not null
            || State.PendingCheck is not null
            || State.PendingPay is not null
            || State.PendingPrompt is not null
            || runner.OpenGate() is not null)
        {
            facts.Add(new RefusedFact("You cannot reorder the party right now."));
            return;
        }

        if (State.Party.Count < 2)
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
            if (a < 1 || a > State.Party.Count || b < 1 || b > State.Party.Count)
            {
                facts.Add(new RefusedFact($"Party members are numbered 1 to {State.Party.Count}."));
                return;
            }

            if (a == b)
            {
                facts.Add(new RefusedFact("Choose two different party positions to swap."));
                return;
            }

            (State.Party[a - 1], State.Party[b - 1]) = (State.Party[b - 1], State.Party[a - 1]);
            Systemic.SystemicDomain.MarkClockIndexDirty(State);
            facts.Add(new PartyOrderFact(State.Party.Select(character => character.Name).ToList()));
            return;
        }

        if (indices.Count != State.Party.Count
            || indices.Any(index => index < 1 || index > State.Party.Count)
            || indices.Distinct().Count() != State.Party.Count)
        {
            facts.Add(new RefusedFact($"Provide two positions to swap or a complete permutation of 1..{State.Party.Count}."));
            return;
        }

        List<Character> reordered = indices.Select(index => State.Party[index - 1]).ToList();
        State.Party.Clear();
        State.Party.AddRange(reordered);
        Systemic.SystemicDomain.MarkClockIndexDirty(State);
        facts.Add(new PartyOrderFact(State.Party.Select(character => character.Name).ToList()));
    }
    internal void View(int member, List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {State.Party.Count}."));
            return;
        }

        Character character = State.Party[member - 1];
        if (State.ViewEvent is null)
        {
            facts.Add(new TextFact(DescribeMemberSheet(character, member)));
            return;
        }

        if (character.Perception is null)
        {
            facts.Add(new RefusedFact($"{character.Name} has no perception result for this view."));
            return;
        }

        ViewPresentation? view = runner.ViewFor(character);
        if (view is null)
        {
            facts.Add(new RefusedFact($"the current event has no view for {character.Perception.Mode}."));
            return;
        }

        State.ViewedCharacter = character;
        State.Picture = view.Picture;
        facts.Add(new ViewFact(member, character.Name, view.Mode, view.Text, view.Picture));
    }

    internal string DescribeMemberSheet(Character character, int member)
    {
        string classes = character.Levels.Count == 0
            ? "Adventurer"
            : string.Join("/", character.Levels.GroupBy(l => l.Class?.Name ?? "Adventurer").Select(g => $"{g.Key} {g.Count()}"));
        List<string> tracks = CharacterSheet.Tracks(Rules, character)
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
    internal bool Members(Definition evt, out List<int> members, List<PlayFact> facts)
    {
        members = [];
        if (evt.Json.TryGetProperty("member", out JsonElement member))
        {
            int index = member.GetInt32() - 1;
            if (index < 0 || index >= State.Party.Count)
            {
                facts.Add(new RefusedFact($"{member.GetInt32()} is not a party member; members are 1 to {State.Party.Count}."));
                return false;
            }

            members.Add(index);
            return true;
        }

        members.AddRange(Enumerable.Range(0, State.Party.Count));
        return true;
    }
}
