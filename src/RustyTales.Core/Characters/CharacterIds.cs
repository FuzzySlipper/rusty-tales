using System.Globalization;
using System.Text;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>Campaign-local character identities, including the names of removed residents.</summary>
public sealed class CharacterIds
{
    /// <summary>The next campaign-wide number, shared by player and spawned characters.</summary>
    public long NextNumber { get; set; } = 1;

    /// <summary>Written and keyed identities already issued, including removed characters.</summary>
    public HashSet<string> Named { get; } = new(StringComparer.Ordinal);

    /// <summary>Assigns a new player character or imported character its campaign identity.</summary>
    internal string Player(Character character)
    {
        character.Id = Numbered(PlayerName(character.Name));
        return character.Id;
    }

    /// <summary>Claims the unique identity of a written character, returning false if it was already used.</summary>
    internal bool Resident(Character character, Definition definition)
    {
        string id = $"{definition.Module}.{definition.Id}";
        if (!Named.Add(id))
        {
            return false;
        }

        character.Id = id;
        return true;
    }

    /// <summary>Claims a written or keyed identity before creating its character.</summary>
    public bool Claim(string id) => Named.Add(id);

    /// <summary>Allocates a numbered identity using the shared saved counter.</summary>
    public string Numbered(string prefix)
    {
        string id = $"{prefix}.{NextNumber.ToString(CultureInfo.InvariantCulture)}";
        NextNumber++;
        return id;
    }

    private static string PlayerName(string name)
    {
        StringBuilder result = new();
        bool separator = false;
        foreach (char raw in name.ToLowerInvariant())
        {
            if (raw is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (separator && result.Length > 0)
                {
                    result.Append('_');
                }

                result.Append(raw);
                separator = false;
            }
            else
            {
                separator = true;
            }
        }

        return result.ToString().Any(c => c is >= 'a' and <= 'z') ? result.ToString() : "hero";
    }
}
