using System.Globalization;

namespace RustyTales.Core.Characters;

/// <summary>Resolves a player-entered character ID, party number, or unambiguous name.</summary>
public static class CharacterSelector
{
    public static Character? Find(
        IReadOnlyList<Character> candidates,
        IReadOnlyList<Character> party,
        string token,
        bool partyAliases,
        out bool ambiguous)
    {
        ambiguous = false;
        string word = token.Trim();
        if (word.Length == 0)
        {
            return null;
        }

        Character? byId = candidates.FirstOrDefault(character => string.Equals(character.Id, word, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            return byId;
        }

        string number = word;
        if (partyAliases && word.StartsWith("party", StringComparison.OrdinalIgnoreCase))
        {
            number = word[5..];
        }
        else if (partyAliases && word.Length > 1 && (word[0] == 'p' || word[0] == 'P'))
        {
            number = word[1..];
        }

        if (int.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            return index >= 1 && index <= party.Count && candidates.Contains(party[index - 1]) ? party[index - 1] : null;
        }

        Character? found = null;
        foreach (Character character in candidates)
        {
            if (!string.Equals(character.Name, word, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (found is not null)
            {
                ambiguous = true;
                return null;
            }

            found = character;
        }

        return found;
    }

    public static bool TryPartyMember(IReadOnlyList<Character> party, string token, bool aliases, out int member, out bool ambiguous)
    {
        Character? found = Find(party, party, token, aliases, out ambiguous);
        for (int index = 0; index < party.Count; index++)
        {
            if (ReferenceEquals(party[index], found))
            {
                member = index + 1;
                return true;
            }
        }

        member = 0;
        return false;
    }
}
