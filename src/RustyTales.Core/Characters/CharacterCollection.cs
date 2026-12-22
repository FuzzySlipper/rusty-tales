using System.Collections;
using RustyTales.Core.Campaigns;

namespace RustyTales.Core.Characters;

/// <summary>The campaign's characters, stored once by permanent ID.</summary>
public sealed class CharacterCollection
{
    private readonly SortedDictionary<string, Character> _characters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Character> _byId = new(StringComparer.Ordinal);

    /// <summary>Who stands in each area by themselves, by qualified area ID: worked out from their positions, never saved.</summary>
    private readonly Dictionary<string, SortedSet<string>> _byArea = new(StringComparer.Ordinal);

    private readonly SortedDictionary<string, CharacterParty> _parties = new(StringComparer.Ordinal);

    /// <summary>The parties that travel together in each area, as <see cref="_byArea"/> has characters.</summary>
    private readonly Dictionary<string, SortedSet<string>> _partiesByArea = new(StringComparer.Ordinal);

    public CharacterIds Ids { get; } = new();

    /// <summary>Goes up whenever someone is added or removed, for whatever is worked out from who there is.</summary>
    internal long Arrivals { get; private set; }

    /// <summary>Goes up whenever anyone is placed somewhere or taken off the map, alone or with a party.</summary>
    internal long Moves { get; private set; }

    /// <summary>Goes up whenever a condition on anyone begins or ends, one of its timers is set, or someone is added or removed.</summary>
    internal long TimerChanges { get; private set; }

    /// <summary>When the next of everyone's own condition timers runs out, worked out for one value of <see cref="TimerChanges"/>.</summary>
    internal (long Of, long? SimulationMs, long? CalendarMs)? NextTimers { get; set; }

    /// <summary>Told of a character about to be removed.</summary>
    internal Action<Character>? Removing { get; set; }

    internal void TimersChanged() => TimerChanges++;

    /// <summary>Characters in deterministic ID order, including those outside the party.</summary>
    public IEnumerable<Character> All => _characters.Values;

    public Character? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>The characters who stand in <paramref name="area"/> by themselves, in ID order.</summary>
    internal IReadOnlyList<Character> PlacedIn(string area) => _byArea.TryGetValue(area, out SortedSet<string>? ids) ? [.. ids.Select(id => _byId[id])] : [];

    /// <summary>Stands a stored character somewhere by itself, or nowhere for null.</summary>
    public void Place(Character character, CharacterPosition? position)
    {
        Moved(_byArea, character.Id, character.Position, position);
        character.Position = position;
    }

    /// <summary>The parties in ID order, the player's among them.</summary>
    public IEnumerable<CharacterParty> Parties => _parties.Values;

    public CharacterParty? FindParty(string id) => _parties.GetValueOrDefault(id);

    /// <summary>The parties that travel together in <paramref name="area"/>, in ID order, without the player's.</summary>
    internal IReadOnlyList<CharacterParty> PartiesIn(string area) =>
        _partiesByArea.TryGetValue(area, out SortedSet<string>? ids) ? [.. ids.Select(id => _parties[id])] : [];

    /// <summary>Puts a party that travels together somewhere, or on no map for null.</summary>
    internal void Place(CharacterParty party, CharacterPosition? position)
    {
        Moved(_partiesByArea, party.Id, party.Position, position);
        party.Position = position;
    }

    private void Moved(Dictionary<string, SortedSet<string>> byArea, string id, CharacterPosition? from, CharacterPosition? to)
    {
        Moves++;
        if (from is not null && byArea.TryGetValue(from.Area.QualifiedId, out SortedSet<string>? before))
        {
            before.Remove(id);
        }

        if (to is not null)
        {
            if (!byArea.TryGetValue(to.Area.QualifiedId, out SortedSet<string>? here))
            {
                here = new SortedSet<string>(StringComparer.Ordinal);
                byArea[to.Area.QualifiedId] = here;
            }

            here.Add(id);
        }
    }

    /// <summary>Makes a party with no members under an ID already taken from <see cref="Ids"/>.</summary>
    internal CharacterParty AddParty(string id, string name)
    {
        CharacterParty party = new(id, name, this);
        _parties.Add(id, party);
        return party;
    }

    /// <summary>Ends a party. Whoever is still in it is on their own, and on no map if they travelled together.</summary>
    internal void Remove(CharacterParty party)
    {
        party.Members.Clear();
        Place(party, null);
        _parties.Remove(party.Id);
    }

    internal bool AddLoaded(Character character) => !string.IsNullOrWhiteSpace(character.Id) && Store(character);

    internal void Add(Character character)
    {
        if (_byId.TryGetValue(character.Id, out Character? existing) && ReferenceEquals(existing, character))
        {
            return;
        }

        if (!AddNew(character, out string problem))
        {
            // Adding a removed resident again would attach references to a different person.
            throw new InvalidOperationException(problem);
        }
    }

    /// <summary>Creates a campaign identity for a new character and stores it once, or says why it can't.</summary>
    internal bool AddNew(Character character, out string problem)
    {
        problem = "";
        if (_byId.TryGetValue(character.Id, out Character? existing) && ReferenceEquals(existing, character))
        {
            problem = $"{character.Name} is already in this campaign as '{character.Id}'.";
            return false;
        }

        if (character.Template is { } template)
        {
            CharacterSource source = new(template.QualifiedId);
            if (!Ids.TryClaim(source, out problem))
            {
                return false;
            }

            character.Id = source.Id;
        }
        else
        {
            // Input and removed characters can carry an old ID. A new campaign
            // record always receives a new number, even when that ID was issued.
            Ids.Player(character);
        }

        Store(character);
        return true;
    }

    /// <summary>Stores a new character under the ID its <paramref name="source"/> gives it, or says why it can't.</summary>
    internal bool AddNamed(Character character, CharacterSource source, out string problem)
    {
        if (!Ids.TryClaim(source, out problem))
        {
            return false;
        }

        character.Id = source.Id;
        Store(character);
        return true;
    }

    /// <summary>
    /// Stores a character written inside a definition under the ID its <paramref name="source"/> gives it, or says why it can't.
    /// The place keeps its ID, so someone made for it again (a save whose modules had lost their definition) has the same one.
    /// </summary>
    internal bool AddWritten(Character character, CharacterSource source, out string problem)
    {
        if (!Ids.TryClaim(source, out problem) && (source.Problem is not null || Ids.Conflict(source) is not null))
        {
            return false;
        }

        character.Id = source.Id;
        return Store(character);
    }

    /// <summary>Stores a new character, one of any number made from its definition, under the next number.</summary>
    internal void AddNumbered(Character character)
    {
        character.Id = Ids.Numbered(character.Template!);
        Store(character);
    }

    /// <summary>Removes the character but keeps its issued identity reserved.</summary>
    public bool Remove(Character character)
    {
        Removing?.Invoke(character);
        character.Party?.Members.Remove(character);
        Place(character, null);
        character.ActiveConditions.Changed = null;
        TimersChanged();
        Arrivals++;
        return _characters.Remove(character.Id) && _byId.Remove(character.Id);
    }

    private bool Store(Character character)
    {
        character.ActiveConditions.Changed = TimersChanged;
        TimersChanged();
        Arrivals++;
        return _characters.TryAdd(character.Id, character) && _byId.TryAdd(character.Id, character);
    }
}

/// <summary>
/// An ordered list of character IDs, presented to runtime callers as their current characters: a party's members, or
/// the one character the player has instead of a party. Whoever is added leaves the party they were in, and stands
/// nowhere by themselves unless the party's members do.
/// </summary>
public sealed class CharacterList(CharacterCollection characters, CharacterParty? party = null) : IList<Character>, IReadOnlyList<Character>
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
            Character replaced = this[index];
            Take(value);
            _ids[index] = value.Id;
            if (!_ids.Contains(replaced.Id))
            {
                Release(replaced);
            }
        }
    }

    public void Add(Character character)
    {
        Take(character);
        _ids.Add(character.Id);
    }

    private void Take(Character character)
    {
        characters.Add(character);
        if (character.Party is CharacterParty before && before != party)
        {
            before.Members.Remove(character);
        }

        character.Party = party;
        character.Waits = Waiting.No;
        if (party is not { Together: false })
        {
            characters.Place(character, null);
        }
    }

    private void Release(Character character)
    {
        if (character.Party == party)
        {
            character.Party = null;
        }
    }

    /// <summary>Puts the members in the order of <paramref name="ids"/>, which has each of them once.</summary>
    internal void Arrange(IEnumerable<string> ids)
    {
        List<string> order = [.. ids];
        _ids.Clear();
        _ids.AddRange(order);
    }

    public void AddRange(IEnumerable<Character> members)
    {
        foreach (Character member in members)
        {
            Add(member);
        }
    }

    public void Clear()
    {
        foreach (string id in _ids)
        {
            if (characters.Find(id) is Character character)
            {
                Release(character);
            }
        }

        _ids.Clear();
    }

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
        Take(character);
        _ids.Insert(index, character.Id);
    }

    public bool Remove(Character character)
    {
        if (!_ids.Remove(character.Id))
        {
            return false;
        }

        Release(character);
        return true;
    }

    public int RemoveAll(Predicate<Character> match)
    {
        int removed = 0;
        for (int i = Count - 1; i >= 0; i--)
        {
            if (match(this[i]))
            {
                RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    public void RemoveAt(int index) => Remove(this[index]);

    public IEnumerator<Character> GetEnumerator() => _ids.Select(id => characters.Find(id)!).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
