using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Combat;

/// <summary>
/// An item a fighter can use or lose: the one its owner wears or carries, where it is. What a fight does
/// to it (a charge spent, a blade broken, a purse taken) is done to that item.
/// </summary>
public sealed class CombatItem
{
    private readonly ItemList? _worn;
    private readonly Pack? _pack;

    private CombatItem(string kind, int index, ItemCopy copy, ItemList? worn, Pack? pack)
    {
        Key = $"{kind}:{index}";
        SlotIndex = index;
        Copy = copy;
        _worn = worn;
        _pack = pack;
    }

    /// <summary>Its place, as commands and hooks name it: <c>equip:N</c>, <c>pack:N</c> or <c>shared:N</c>.</summary>
    public string Key { get; }

    public int SlotIndex { get; }

    public ItemCopy Copy { get; private set; }

    /// <summary>Whether it was used up or taken since it was looked up.</summary>
    public bool Gone { get; private set; }

    public bool IsEquipped => _worn is not null;

    public bool IsSharedPack { get; private init; }

    public Definition Item => Copy.Item;

    public bool Identified => Copy.Identified;

    public int? Charges => Copy.Charges;

    public string DisplayName => Copy.DisplayName;

    internal static IEnumerable<CombatItem> Worn(ItemList equipment) =>
        equipment.Copies.Select((copy, index) => new CombatItem("equip", index, copy, equipment, null));

    internal static IEnumerable<CombatItem> Carried(Pack pack, bool shared = false)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy copy)
            {
                yield return new CombatItem(shared ? "shared" : "pack", cell, copy, null, pack) { IsSharedPack = shared };
            }
        }
    }

    /// <summary>Puts <paramref name="updated"/> in its place: the same item with other state, or what it became.</summary>
    internal void Replace(ItemCopy updated)
    {
        if (_worn is not null)
        {
            _worn.SetCopy(WornAt(), updated);
        }
        else
        {
            _pack!.Put(SlotIndex, updated);
        }

        Copy = updated;
    }

    /// <summary>Takes it from its owner.</summary>
    internal void Remove()
    {
        if (_worn is not null)
        {
            _worn.RemoveAt(WornAt());
        }
        else
        {
            _pack!.RemoveAt(SlotIndex);
        }

        Gone = true;
    }

    // Taking a worn item off closes the gap, so one looked up before that has moved up since.
    private int WornAt()
    {
        for (int index = 0; index < _worn!.Count; index++)
        {
            if (ReferenceEquals(_worn.CopyAt(index).Identity, Copy.Identity))
            {
                return index;
            }
        }

        throw new InvalidOperationException($"{Copy.DisplayName} is no longer worn.");
    }
}
