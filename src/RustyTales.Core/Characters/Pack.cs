using System.Collections;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>
/// Items carried in a grid: each cell holds one <see cref="ItemCopy"/> or nothing,
/// numbered from 0 here and from 1 in commands. <see cref="Add(ItemCopy)"/> fills the first empty cell,
/// or a new one past the last, whatever the items' sizes; <see cref="AddRect"/> is for a pack someone plays with. How many spaces a pack should have is the
/// campaign's rule (<see cref="Campaigns.PackRules"/>), which commands check
/// before they fill one. Enumerating it gives the item definitions, in cell order.
/// </summary>
public sealed class Pack : IEnumerable<Definition>
{
    private readonly List<ItemCopy?> _cells = [];

    /// <summary>Told of a copy that is about to be taken out or changed, and what takes its place, if anything.</summary>
    internal Action<ItemCopy, ItemCopy?>? Losing { get; set; }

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

    /// <summary>Sets one cell; null empties it.</summary>
    public void Put(int cell, Definition? item) => Put(cell, item is null ? null : ItemCopy.Default(item));

    /// <summary>Sets one cell with per-copy state; null empties it.</summary>
    public void Put(int cell, ItemCopy? copy)
    {
        while (_cells.Count <= cell)
        {
            _cells.Add(null);
        }

        if (_cells[cell] is ItemCopy before)
        {
            Losing?.Invoke(before, copy);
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

    public void Clear()
    {
        if (Losing is not null)
        {
            foreach (ItemCopy copy in Copies)
            {
                Losing(copy, null);
            }
        }

        _cells.Clear();
    }

    /// <summary>Makes the pack hold what <paramref name="other"/> holds, cell for cell.</summary>
    internal void Replace(Pack other)
    {
        List<ItemCopy?> cells = [.. other._cells];
        if (Losing is not null)
        {
            foreach (ItemCopy copy in Copies)
            {
                Losing(copy, other.Copies.FirstOrDefault(kept => ReferenceEquals(kept.Identity, copy.Identity)));
            }
        }

        _cells.Clear();
        _cells.AddRange(cells);
    }

    /// <summary>
    /// Returns the top-left anchor cell index of the item whose 2D footprint covers
    /// <paramref name="cell"/> in a grid of <paramref name="columns"/> columns, or -1 if empty.
    /// </summary>
    public int AnchorOf(int cell, int columns)
    {
        if (cell < 0)
        {
            return -1;
        }

        if (CopyAt(cell) is not null)
        {
            return cell;
        }

        int cols = Math.Max(1, columns);
        int cx = cell % cols;
        int cy = cell / cols;
        for (int i = 0; i < _cells.Count; i++)
        {
            if (_cells[i] is not ItemCopy existing)
            {
                continue;
            }

            (int w, int h) = Campaigns.PackRules.ItemSize(existing.Item);
            if (w == 1 && h == 1)
            {
                continue;
            }

            int ex = i % cols;
            int ey = i / cols;
            if (cx >= ex && cx < ex + w && cy >= ey && cy < ey + h)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Checks whether a rectangle of <paramref name="width"/>×<paramref name="height"/> anchored at
    /// <paramref name="originCell"/> fits inside <paramref name="spaces"/> (across <paramref name="columns"/>)
    /// and collects the anchor indices of any existing items whose footprints overlap it.
    /// </summary>
    public bool CanPlaceRect(
        int originCell,
        int width,
        int height,
        int columns,
        int spaces,
        int? ignoreOrigin,
        out List<int> overlapping,
        out string? boundsReason)
    {
        overlapping = [];
        boundsReason = null;
        int cols = Math.Max(1, columns);
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (originCell < 0)
        {
            boundsReason = "cell is out of range";
            return false;
        }

        int ox = originCell % cols;
        int oy = originCell / cols;
        if (ox + w > cols)
        {
            boundsReason = $"extends past column {Campaigns.PackRules.ColumnLabel(cols - 1)}";
            return false;
        }

        int rows = Math.Max(1, (int)Math.Ceiling((double)Math.Max(spaces, _cells.Count) / cols));
        if (oy + h > rows)
        {
            boundsReason = $"extends past row {rows}";
            return false;
        }

        int maxCell = (oy + h - 1) * cols + (ox + w - 1);
        if (spaces < int.MaxValue && maxCell >= Math.Max(spaces, _cells.Count))
        {
            boundsReason = $"extends past the pack's {spaces} spaces";
            return false;
        }

        for (int i = 0; i < _cells.Count; i++)
        {
            if (ignoreOrigin.HasValue && i == ignoreOrigin.Value)
            {
                continue;
            }

            if (_cells[i] is not ItemCopy existing)
            {
                continue;
            }

            (int ew, int eh) = Campaigns.PackRules.ItemSize(existing.Item);
            int ex = i % cols;
            int ey = i / cols;
            bool intersects = ox < ex + ew && ox + w > ex && oy < ey + eh && oy + h > ey;
            if (intersects)
            {
                overlapping.Add(i);
            }
        }

        return true;
    }

    /// <summary>Finds the first row-major anchor cell within <paramref name="spaces"/> where a <paramref name="width"/>×<paramref name="height"/> item fits without overlap, or -1.</summary>
    public int FindFreeRect(int width, int height, int columns, int spaces)
    {
        int cols = Math.Max(1, columns);
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (w > cols || spaces <= 0)
        {
            return -1;
        }

        int rows = (spaces + cols - 1) / cols;
        for (int y = 0; y <= rows - h; y++)
        {
            for (int x = 0; x <= cols - w; x++)
            {
                int maxCell = ((y + h - 1) * cols) + (x + w - 1);
                if (maxCell >= spaces)
                {
                    continue;
                }

                int origin = (y * cols) + x;
                if (CanPlaceRect(origin, w, h, cols, spaces, ignoreOrigin: null, out List<int> overlapping, out _) && overlapping.Count == 0)
                {
                    return origin;
                }
            }
        }

        return -1;
    }

    /// <summary>Auto-packs <paramref name="copy"/> into the first fitting rectangle, overflowing cleanly onto new rows past <paramref name="spaces"/> when full.</summary>
    public int AddRect(ItemCopy copy, int columns, int spaces)
    {
        int cols = Math.Max(1, columns);
        (int w, int h) = Campaigns.PackRules.ItemSize(copy.Item);
        int free = FindFreeRect(w, h, cols, spaces);
        if (free >= 0)
        {
            Put(free, copy);
            return free;
        }

        // Event loot is never lost: scan past spaces onto overflow rows so multi-slot items never overlap.
        int maxRows = Math.Max(spaces / cols, (_cells.Count + cols - 1) / cols) + h + 2;
        int overflowSpaces = maxRows * cols;
        int overflow = FindFreeRect(Math.Min(w, cols), h, cols, overflowSpaces);
        if (overflow >= 0)
        {
            Put(overflow, copy);
            return overflow;
        }

        return Add(copy);
    }

    /// <summary>Moves whatever lies over an item before it, or past the last column, to where it fits.</summary>
    internal void Separate(int columns, int spaces)
    {
        int cols = Math.Max(1, columns);
        Pack settled = new();
        List<ItemCopy> moved = [];
        for (int cell = 0; cell < _cells.Count; cell++)
        {
            if (_cells[cell] is not ItemCopy copy)
            {
                continue;
            }

            (int w, int h) = Campaigns.PackRules.ItemSize(copy.Item);
            if (settled.CanPlaceRect(cell, Math.Min(w, cols), h, cols, int.MaxValue, ignoreOrigin: null, out List<int> under, out _) && under.Count == 0)
            {
                settled.Put(cell, copy);
            }
            else
            {
                moved.Add(copy);
            }
        }

        if (moved.Count == 0)
        {
            return;
        }

        foreach (ItemCopy copy in moved)
        {
            settled.AddRect(copy, cols, spaces);
        }

        Replace(settled);
    }

    /// <summary>Another pack with the same items in the same cells, to try something out in.</summary>
    internal Pack Duplicate()
    {
        Pack copy = new();
        for (int cell = 0; cell < _cells.Count; cell++)
        {
            if (_cells[cell] is ItemCopy held)
            {
                copy.Put(cell, held);
            }
        }

        return copy;
    }

    /// <summary>Total grid cells occupied by all items in this pack (counting each item's width × height footprint).</summary>
    public int OccupiedCellCount()
    {
        int total = 0;
        foreach (ItemCopy copy in Copies)
        {
            (int w, int h) = Campaigns.PackRules.ItemSize(copy.Item);
            total += w * h;
        }

        return total;
    }

    public IEnumerator<Definition> GetEnumerator() => _cells.OfType<ItemCopy>().Select(copy => copy.Item).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
