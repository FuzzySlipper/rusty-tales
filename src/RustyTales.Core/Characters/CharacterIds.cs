using System.Globalization;
using System.Text;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>
/// What gave a character a named ID: its own definition, a place inside another definition,
/// or a script's key. The ID follows from it, so it is known before the character exists.
/// </summary>
/// <param name="Definition">The qualified ID of the character's definition, or of the definition it is written inside.</param>
/// <param name="Inside">The character's ID inside <paramref name="Definition"/>, or null.</param>
/// <param name="KeyedBy">The module whose script made the character with <paramref name="Key"/>, or null.</param>
/// <param name="Key">The script's key, or null.</param>
public sealed record CharacterSource(string Definition, string? Inside = null, string? KeyedBy = null, string? Key = null)
{
    private string DefinitionModule => Definition[..Definition.IndexOf(':', StringComparison.Ordinal)];

    private string DefinitionId => Definition[(Definition.IndexOf(':', StringComparison.Ordinal) + 1)..];

    /// <summary>The character ID this gives.</summary>
    public string Id => Inside is not null ? $"{DefinitionModule}.{DefinitionId}.{Inside}"
        : Key is not null ? $"{KeyedBy}.{DefinitionId}.{Key}"
        : $"{DefinitionModule}.{DefinitionId}";

    /// <summary>What is wrong with the name it was given, or null. A name starts with a letter, so no numbered character has it.</summary>
    public string? Problem => (Inside ?? Key) is not string name || (name.Length > 0 && name[0] is >= 'a' and <= 'z'
        && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' || (c == '.' && Inside is not null)))
        ? null
        : $"'{name}' can't be part of a character ID: use lowercase letters, digits, underscores and hyphens, starting with a letter.";

    public override string ToString() => Inside is not null ? $"'{Inside}' written inside {Definition}"
        : Key is not null ? $"{Definition} created by {KeyedBy} with the key '{Key}'"
        : $"the character defined by {Definition}";
}

/// <summary>
/// The character IDs a campaign has given out. Each is given once: a removed character's ID
/// isn't used again, so nothing that kept it can reach someone else.
/// </summary>
public sealed class CharacterIds
{
    private readonly SortedDictionary<string, CharacterSource> _named = new(StringComparer.Ordinal);

    /// <summary>The next campaign-wide number, shared by player and spawned characters.</summary>
    public long NextNumber { get; set; } = 1;

    /// <summary>What each named ID was given to, in ID order, including characters since removed.</summary>
    public IReadOnlyDictionary<string, CharacterSource> Named => _named;

    /// <summary>Says who else has the ID <paramref name="source"/> gives, or null when it is free or this very character's.</summary>
    public string? Conflict(CharacterSource source) => _named.TryGetValue(source.Id, out CharacterSource? earlier) && earlier != source
        ? $"The character ID '{source.Id}' would name both {earlier} and {source}. Rename one of them."
        : null;

    /// <summary>Takes the ID <paramref name="source"/> gives, or says why it can't be taken.</summary>
    public bool TryClaim(CharacterSource source, out string problem)
    {
        problem = source.Problem ?? "";
        if (problem.Length > 0)
        {
            return false;
        }

        if (_named.TryAdd(source.Id, source))
        {
            return true;
        }

        problem = Conflict(source) ?? $"The character ID '{source.Id}' was already used in this campaign for {source}, and an ID is never used again.";
        return false;
    }

    /// <summary>Gives a player's or imported character a numbered ID from its name.</summary>
    public string Player(Character character)
    {
        character.Id = Numbered(PlayerName(character.Name));
        return character.Id;
    }

    /// <summary>Allocates a numbered identity for one of any number made from <paramref name="definition"/>.</summary>
    public string Numbered(Definition definition) => Numbered($"{definition.Module}.{definition.Id}");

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
            if (raw is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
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
