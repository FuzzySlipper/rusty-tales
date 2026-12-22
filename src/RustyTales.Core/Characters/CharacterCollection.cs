using System.Collections;
using System.Globalization;
using RustyTales.Core.Campaigns;

namespace RustyTales.Core.Characters;

/// <summary>The campaign's characters, stored once by permanent ID.</summary>
public sealed class CharacterCollection
{
    private readonly SortedDictionary<string, Character> _characters = new(StringComparer.Ordinal);

    public CharacterIds Ids { get; } = new();

    /// <summary>Characters in deterministic ID order, including those outside the party.</summary>
    public IEnumerable<Character> All => _characters.Values;

    public Character? Find(string id) => _characters.GetValueOrDefault(id);

    internal bool AddLoaded(Character character) => !string.IsNullOrWhiteSpace(character.Id) && _characters.TryAdd(character.Id, character);

    internal void Add(Character character)
    {
        if (_characters.TryGetValue(character.Id, out Character? existing) && ReferenceEquals(existing, character))
        {
            return;
        }

        // Direct callers may add a fresh character without first allocating an ID.
        // Campaign entry and the roster operations allocate explicitly.
        if (!Issued(character.Id))
        {
            if (character.Npc is { } npc)
            {
                if (!Ids.Resident(character, npc))
                {
                    throw new InvalidOperationException($"The resident {npc.QualifiedId} already has a campaign identity.");
                }
            }
            else
            {
                Ids.Player(character);
            }
        }

        _characters.Add(character.Id, character);
    }

    /// <summary>Removes the character but keeps its issued identity reserved.</summary>
    public bool Remove(Character character) => _characters.Remove(character.Id);

    private bool Issued(string id)
    {
        if (Ids.Named.Contains(id))
        {
            return true;
        }

        int dot = id.LastIndexOf('.');
        return dot >= 0 && long.TryParse(id.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long number)
            && number > 0 && number < Ids.NextNumber;
    }
}

/// <summary>An ordered list of character IDs, presented to runtime callers as their current characters.</summary>
public sealed class CharacterList(CharacterCollection characters) : IList<Character>, IReadOnlyList<Character>
{
    private readonly List<string> _ids = [];

    public IReadOnlyList<string> Ids => _ids;

    public int Count => _ids.Count;

    public bool IsReadOnly => false;

    public Character this[int index]
    {
        get => characters.Find(_ids[index])!;
        set
        {
            characters.Add(value);
            _ids[index] = value.Id;
        }
    }

    public void Add(Character character)
    {
        characters.Add(character);
        _ids.Add(character.Id);
    }

    public void AddRange(IEnumerable<Character> members)
    {
        foreach (Character member in members)
        {
            Add(member);
        }
    }

    public void Clear() => _ids.Clear();

    public bool Contains(Character character) => _ids.Contains(character.Id);

    public void CopyTo(Character[] array, int arrayIndex)
    {
        foreach (Character character in this)
        {
            array[arrayIndex++] = character;
        }
    }

    public int IndexOf(Character character) => _ids.IndexOf(character.Id);

    public int FindIndex(Predicate<Character> match)
    {
        for (int i = 0; i < Count; i++)
        {
            if (match(this[i]))
            {
                return i;
            }
        }

        return -1;
    }

    public void Insert(int index, Character character)
    {
        characters.Add(character);
        _ids.Insert(index, character.Id);
    }

    public bool Remove(Character character) => _ids.Remove(character.Id);

    public int RemoveAll(Predicate<Character> match)
    {
        int removed = 0;
        for (int i = Count - 1; i >= 0; i--)
        {
            if (match(this[i]))
            {
                _ids.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    public void RemoveAt(int index) => _ids.RemoveAt(index);

    public IEnumerator<Character> GetEnumerator() => _ids.Select(id => characters.Find(id)!).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Locations of stranded characters, stored by character ID.</summary>
public sealed class StrandedCharacters(CharacterCollection characters) : IReadOnlyList<StrandedCharacter>
{
    private readonly List<(string Id, Definitions.Definition Area, int X, int Y)> _entries = [];

    public int Count => _entries.Count;

    public StrandedCharacter this[int index]
    {
        get
        {
            var entry = _entries[index];
            return new StrandedCharacter(characters.Find(entry.Id)!, entry.Area, entry.X, entry.Y);
        }
    }

    public void Add(StrandedCharacter entry)
    {
        characters.Add(entry.Character);
        _entries.Add((entry.Character.Id, entry.Area, entry.X, entry.Y));
    }

    public bool Remove(StrandedCharacter entry) => _entries.Remove((entry.Character.Id, entry.Area, entry.X, entry.Y));

    public IEnumerator<StrandedCharacter> GetEnumerator()
    {
        for (int index = 0; index < Count; index++)
        {
            yield return this[index];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
