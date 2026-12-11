using System.Collections;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>
/// One carried or equipped copy of an item, with optional per-copy state
/// (identified status, curse lock, and remaining charges). Plain string item IDs
/// load as <see cref="Default(Definition, bool)"/> so existing character files,
/// saves and module definitions stay backward-compatible.
/// </summary>
public sealed record ItemCopy(
    Definition Item,
    bool Identified = true,
    bool Cursed = false,
    int? Charges = null)
{
    public static ItemCopy Default(Definition item, bool identified = true)
    {
        return new ItemCopy(
            item,
            Identified: identified || !ItemProperties.HasUnknownName(item),
            Cursed: ItemProperties.IsCursed(item),
            Charges: ItemProperties.InitialCharges(item));
    }

    public string DisplayName => Identified ? Item.Name : ItemProperties.UnknownName(Item) ?? Item.Name;
}

/// <summary>Reads authored item properties for identification, curses, charges, decay and in-combat use.</summary>
public static class ItemProperties
{
    public static bool HasUnknownName(Definition item) =>
        item.Json.TryGetProperty("unknown_name", out JsonElement value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    public static string? UnknownName(Definition item) =>
        item.Json.TryGetProperty("unknown_name", out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool IsCursed(Definition item) =>
        item.Json.TryGetProperty("cursed", out JsonElement value) && value.ValueKind == JsonValueKind.True;

    public static int? InitialCharges(Definition item) =>
        item.Json.TryGetProperty("charges", out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    public static decimal? DecayChance(Definition item) =>
        item.Json.TryGetProperty("decay_chance", out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : null;

    public static Definition? DecayTo(RuleSet rules, Definition item) =>
        rules.TryReference(item, "$.decay_to");

    public static bool HasCombatUse(Definition item) =>
        item.Json.TryGetProperty("combat_use", out JsonElement value) && value.ValueKind == JsonValueKind.Object;

    /// <summary>
    /// Whether <paramref name="copy"/> matches the plain default state for its
    /// definition and can serialize as a bare item ID string.
    /// </summary>
    public static bool HasDefaultState(ItemCopy copy)
    {
        ItemCopy defaults = ItemCopy.Default(copy.Item);
        return copy.Identified == defaults.Identified
            && copy.Cursed == defaults.Cursed
            && copy.Charges == defaults.Charges;
    }

    /// <summary>
    /// Applies one use to <paramref name="copy"/>: decrements charges if tracked,
    /// checks <c>decay_chance</c>, and returns the resulting copy (same item with
    /// updated charges, <c>decay_to</c> replacement, or <c>null</c> when consumed).
    /// </summary>
    public static (ItemCopy? Remaining, Definition? DecayedTo) ConsumeOneUse(
        RuleSet rules,
        ItemCopy copy,
        DiceRoller dice)
    {
        int? charges = copy.Charges;
        bool depleted = false;
        if (charges is int current)
        {
            charges = current - 1;
            depleted = charges <= 0;
        }

        decimal? decayChance = DecayChance(copy.Item);
        if (!depleted)
        {
            if (decayChance is decimal chance)
            {
                depleted = dice.Chance(chance);
            }
            else if (charges is null)
            {
                // Plain single-use item with neither charges nor decay_chance.
                depleted = true;
            }
        }

        if (!depleted)
        {
            return (copy with { Charges = charges }, null);
        }

        if (DecayTo(rules, copy.Item) is Definition replacement)
        {
            return (ItemCopy.Default(replacement), replacement);
        }

        return (null, null);
    }
}

/// <summary>
/// A character's equipped items, storing one <see cref="ItemCopy"/> per worn item
/// while presenting <see cref="IList{Definition}"/> / <see cref="IReadOnlyList{Definition}"/>
/// for callers that inspect only item definitions.
/// </summary>
public sealed class ItemList : IList<Definition>, IReadOnlyList<Definition>
{
    private readonly List<ItemCopy> _copies = [];

    public IReadOnlyList<ItemCopy> Copies => _copies;

    public int Count => _copies.Count;

    public bool IsReadOnly => false;

    public Definition this[int index]
    {
        get => _copies[index].Item;
        set => _copies[index] = ItemCopy.Default(value);
    }

    public ItemCopy CopyAt(int index) => _copies[index];

    public void SetCopy(int index, ItemCopy copy) => _copies[index] = copy;

    public void Add(Definition item) => _copies.Add(ItemCopy.Default(item));

    public void Add(ItemCopy copy) => _copies.Add(copy);

    public void AddRange(IEnumerable<Definition> items)
    {
        foreach (Definition item in items)
        {
            Add(item);
        }
    }

    public void AddCopies(IEnumerable<ItemCopy> copies) => _copies.AddRange(copies);

    public void Clear() => _copies.Clear();

    public bool Contains(Definition item) => IndexOf(item) >= 0;

    public void CopyTo(Definition[] array, int arrayIndex)
    {
        for (int index = 0; index < _copies.Count; index++)
        {
            array[arrayIndex + index] = _copies[index].Item;
        }
    }

    public int IndexOf(Definition item)
    {
        for (int index = 0; index < _copies.Count; index++)
        {
            if (_copies[index].Item == item)
            {
                return index;
            }
        }

        return -1;
    }

    public void Insert(int index, Definition item) => _copies.Insert(index, ItemCopy.Default(item));

    public void Insert(int index, ItemCopy copy) => _copies.Insert(index, copy);

    public bool Remove(Definition item)
    {
        int index = IndexOf(item);
        if (index < 0)
        {
            return false;
        }

        _copies.RemoveAt(index);
        return true;
    }

    public void RemoveAt(int index) => _copies.RemoveAt(index);

    public IEnumerator<Definition> GetEnumerator() => _copies.Select(copy => copy.Item).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
