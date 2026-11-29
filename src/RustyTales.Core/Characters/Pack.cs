using System.Collections;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>
/// Items carried in a grid: each cell holds one item or nothing, numbered
/// from 0 here and from 1 in commands. Adding fills the first empty cell, or
/// a new one past the last; how many spaces a pack should have is the
/// campaign's rule (<see cref="Campaigns.PackRules"/>), which commands check
/// before they fill one. Enumerating it gives the items, in cell order.
/// </summary>
public sealed class Pack : IEnumerable<Definition>
{
    private readonly List<Definition?> _cells = [];

    /// <summary>Every cell up to the last filled one.</summary>
    public IReadOnlyList<Definition?> Cells => _cells;

    /// <summary>How many items the pack holds.</summary>
    public int Count => _cells.Count(cell => cell is not null);

    /// <summary>The item in <paramref name="cell"/>, or null when it is empty.</summary>
    public Definition? this[int cell] => cell >= 0 && cell < _cells.Count ? _cells[cell] : null;

    /// <summary>Puts <paramref name="item"/> in the first empty cell and returns the cell.</summary>
    public int Add(Definition item)
    {
        int free = _cells.IndexOf(null);
        if (free < 0)
        {
            _cells.Add(item);
            return _cells.Count - 1;
        }

        _cells[free] = item;
        return free;
    }

    public void AddRange(IEnumerable<Definition> items)
    {
        foreach (Definition item in items)
        {
            Add(item);
        }
    }

    /// <summary>Sets one cell; null empties it.</summary>
    public void Put(int cell, Definition? item)
    {
        while (_cells.Count <= cell)
        {
            _cells.Add(null);
        }

        _cells[cell] = item;
        while (_cells.Count > 0 && _cells[^1] is null)
        {
            _cells.RemoveAt(_cells.Count - 1);
        }
    }

    /// <summary>The first cell holding <paramref name="item"/>, or -1.</summary>
    public int IndexOf(Definition item) => _cells.IndexOf(item);

    /// <summary>Takes the first copy of <paramref name="item"/> out, leaving its cell empty.</summary>
    public bool Remove(Definition item)
    {
        int cell = _cells.IndexOf(item);
        if (cell < 0)
        {
            return false;
        }

        Put(cell, null);
        return true;
    }

    /// <summary>Empties <paramref name="cell"/>.</summary>
    public void RemoveAt(int cell) => Put(cell, null);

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

    public IEnumerator<Definition> GetEnumerator() => _cells.OfType<Definition>().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
