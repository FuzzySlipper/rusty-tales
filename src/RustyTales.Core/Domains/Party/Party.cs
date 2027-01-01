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

    /// <summary>Runs a join or dismiss event, for the player's party or the one it names.</summary>
    internal Definition? Change(Definition evt, List<PlayFact> facts)
    {
        Definition definition = Rules.Reference(evt, "$.character");
        bool joining = evt.Json.GetProperty("kind").GetString() == "join";
        string? refused = evt.Json.OptionalText("party") is string id && id != State.Characters.Id
            ? ChangeOther(id, definition, joining, facts)
            : ChangePlayers(definition, joining, facts);
        if (refused is not null)
        {
            facts.Add(new RefusedFact(refused));
        }

        return runner.Chain.Next(evt, refused is null ? "$.next" : "$.on_refused");
    }

    private string? ChangeOther(string id, Definition definition, bool joining, List<PlayFact> facts)
    {
        if (runner.Parties.Find(id) is not CharacterParty party)
        {
            return $"no party has the ID '{id}'.";
        }

        if (joining)
        {
            return Recruit(definition, out string? problem) is Character recruit ? runner.Parties.Join(party, recruit, null, facts) : problem;
        }

        return party.Members.FirstOrDefault(member => member.Template == definition) is Character present
            ? runner.Parties.Leave(present, facts)
            : $"{Rules.Prototypes[definition].Name} is not in {party.Name}.";
    }

    private string? ChangePlayers(Definition definition, bool joining, List<PlayFact> facts)
    {
        if (State.Characters.PlayerParty is not CharacterParty party)
        {
            return "the player has one character here, and no party to join or leave.";
        }

        Character? present = State.Party.FirstOrDefault(character => character.Template == definition);
        (int Min, int Max) size = PartyDomain.SizeOf(State.Campaign);
        if (!joining)
        {
            if (present is null)
            {
                return $"{Rules.Prototypes[definition].Name} is not in the party.";
            }

            if (State.Party.Count <= size.Min)
            {
                return "Dismissal would take the party below its campaign minimum.";
            }

            string? kept = runner.Parties.Leave(present, facts);
            if (kept is null)
            {
                runner.Actors.SendHome(present);
            }

            return kept;
        }

        if (present is not null)
        {
            return $"{present.Name} is already in the party.";
        }

        if (State.Stranded.FirstOrDefault(character => character.Template == definition) is Character stranded)
        {
            return $"{stranded.Name} is stranded in {stranded.Position?.Area.Name ?? "parts unknown"} and must be rescued before rejoining.";
        }

        if (State.Party.Count >= size.Max)
        {
            return "The party is at its campaign maximum; dismiss a member before recruiting.";
        }

        return Recruit(definition, out string? problem) is Character recruit ? runner.Parties.Join(party, recruit, null, facts) : problem;
    }

    /// <summary>Who <paramref name="definition"/> means when they are asked to join: whoever waits at the tavern, else the one person it describes, made now if they never were.</summary>
    private Character? Recruit(Definition definition, out string? problem)
    {
        problem = null;
        if ((State.Roster.FirstOrDefault(candidate => candidate.Template == definition)
            ?? State.Characters.AllCharacters.Find(new CharacterSource(definition.QualifiedId).Id)) is Character known)
        {
            return known;
        }

        Character character = Rules.Prototypes[definition].Copy();
        if (!State.Characters.AllCharacters.AddNew(character, out string taken))
        {
            problem = taken;
            return null;
        }

        CharacterMaker.Finish(Rules, character, State);
        return character;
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

    /// <summary>
    /// Whom an event is for: the characters its <c>to</c> names and everyone in the parties it names, else its
    /// <c>member</c>, else the player's whole party. Null, with a refusal, when an ID names nobody.
    /// </summary>
    internal IReadOnlyList<Character>? Meant(Definition evt, List<PlayFact> facts)
    {
        if (!evt.Json.TryGetProperty("to", out JsonElement to))
        {
            return Members(evt, out List<int> members, facts) ? [.. members.Select(index => State.Party[index])] : null;
        }

        List<Character>? named = runner.Parties.Named(to.EnumerateArray().Select(id => id.GetString()!), out string? problem);
        if (named is null)
        {
            facts.Add(new RefusedFact(problem!));
        }

        return named;
    }

    internal bool Members(Definition evt, out List<int> members, List<PlayFact> facts)
    {
        members = [];
        if (evt.Json.TryGetProperty("member", out JsonElement member))
        {
            if (member.ValueKind == JsonValueKind.String
                && string.Equals(member.GetString(), "selected", StringComparison.OrdinalIgnoreCase))
            {
                if (State.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty."));
                    return false;
                }

                int selected = Math.Clamp(State.SelectedMember ?? 1, 1, State.Party.Count);
                members.Add(selected - 1);
                return true;
            }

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
