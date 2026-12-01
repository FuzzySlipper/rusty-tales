using System.Collections;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>
/// Items carried in a grid: each cell holds one <see cref="ItemCopy"/> or nothing,
/// numbered from 0 here and from 1 in commands. Adding fills the first empty cell,
/// or a new one past the last; how many spaces a pack should have is the
/// campaign's rule (<see cref="Campaigns.PackRules"/>), which commands check
/// before they fill one. Enumerating it gives the item definitions, in cell order.
/// </summary>
public sealed class Pack : IEnumerable<Definition>
{
    private readonly List<ItemCopy?> _cells = [];

    /// <summary>Every cell up to the last filled one, as item definitions.</summary>
    public IReadOnlyList<Definition?> Cells => _cells.Select(copy => copy?.Item).ToList();

    /// <summary>Every cell up to the last filled one, with per-copy state.</summary>
    public IReadOnlyList<ItemCopy?> CopyCells => _cells;

    /// <summary>All filled copies in cell order.</summary>
    public IEnumerable<ItemCopy> Copies => _cells.OfType<ItemCopy>();

    /// <summary>How many items the pack holds.</summary>
    public int Count => _cells.Count(cell => cell is not null);

    /// <summary>The item in <paramref name="cell"/>, or null when it is empty.</summary>
    public Definition? this[int cell] => cell >= 0 && cell < _cells.Count ? _cells[cell]?.Item : null;

    /// <summary>The item copy in <paramref name="cell"/>, or null when it is empty.</summary>
    public ItemCopy? CopyAt(int cell) => cell >= 0 && cell < _cells.Count ? _cells[cell] : null;

    /// <summary>Puts <paramref name="item"/> in the first empty cell and returns the cell.</summary>
    public int Add(Definition item) => Add(ItemCopy.Default(item));

    /// <summary>Puts <paramref name="copy"/> in the first empty cell and returns the cell.</summary>
    public int Add(ItemCopy copy)
    {
        int free = _cells.IndexOf(null);
        if (free < 0)
        {
            _cells.Add(copy);
            return _cells.Count - 1;
        }

        _cells[free] = copy;
        return free;
    }

    public void AddRange(IEnumerable<Definition> items)
    {
        foreach (Definition item in items)
        {
            Add(item);
        }
    }

    public void AddCopies(IEnumerable<ItemCopy> copies)
    {
        foreach (ItemCopy copy in copies)
        {
            Add(copy);
        }
    }

    /// <summary>Sets one cell; null empties it.</summary>
    public void Put(int cell, Definition? item) => Put(cell, item is null ? null : ItemCopy.Default(item));

    /// <summary>Sets one cell with per-copy state; null empties it.</summary>
    public void Put(int cell, ItemCopy? copy)
    {
        while (_cells.Count <= cell)
        {
            _cells.Add(null);
        }

        _cells[cell] = copy;
        while (_cells.Count > 0 && _cells[^1] is null)
        {
            _cells.RemoveAt(_cells.Count - 1);
        }
    }

    /// <summary>The first cell holding <paramref name="item"/>, or -1.</summary>
    public int IndexOf(Definition item)
    {
        for (int index = 0; index < _cells.Count; index++)
        {
            if (_cells[index]?.Item == item)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>Takes the first copy of <paramref name="item"/> out, leaving its cell empty.</summary>
    public bool Remove(Definition item)
    {
        int cell = IndexOf(item);
        if (cell < 0)
        {
            return false;
        }

        Put(cell, (ItemCopy?)null);
        return true;
    }

    /// <summary>Empties <paramref name="cell"/>.</summary>
    public void RemoveAt(int cell) => Put(cell, (ItemCopy?)null);

    public void Clear() => _cells.Clear();

    /// <summary>The first empty cell among the first <paramref name="spaces"/>, or -1 when they are all full.</summary>
    public int FreeCell(int spaces)
    {
        for (int cell = 0; cell < spaces; cell++)
        {
            if (this[cell] is null)
            {
                return cell;
            }
        }

        return -1;
    }

    public IEnumerator<Definition> GetEnumerator() => _cells.OfType<ItemCopy>().Select(copy => copy.Item).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
