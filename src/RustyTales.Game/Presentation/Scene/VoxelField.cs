namespace RustyTales.Presentation.Scene;

/// <summary>A block of an area's cells, or of its columns of voxels: from West up to East and from North up to South.</summary>
public readonly record struct AreaBlock(int West, int North, int East, int South)
{
    public int Size => (East - West) * (South - North);

    public bool Contains(int x, int z) => x >= West && x < East && z >= North && z < South;

    public bool Meets(AreaBlock other) => West < other.East && other.West < East && North < other.South && other.North < South;

    /// <summary>The smallest block with both in it.</summary>
    public AreaBlock With(AreaBlock other) =>
        new(Math.Min(West, other.West), Math.Min(North, other.North), Math.Max(East, other.East), Math.Max(South, other.South));

    /// <summary>The block with <paramref name="by"/> more on every side, as far as <paramref name="within"/> goes.</summary>
    public AreaBlock Grown(int by, AreaBlock within) =>
        new(Math.Max(West - by, within.West), Math.Max(North - by, within.North), Math.Min(East + by, within.East), Math.Min(South + by, within.South));

    /// <summary>A block of cells as the columns of voxels in them.</summary>
    public AreaBlock Columns(int resolution) => new(West * resolution, North * resolution, East * resolution, South * resolution);
}

/// <summary>
/// An area's solid voxels as one flat array of material slots (0 is air),
/// each column's voxels side by side. It covers the area's whole footprint, or a part of it,
/// from <paramref name="bottom"/>, under its base, up to its highest ceiling, so its size is
/// known before it is filled and a voxel is one read. Voxels go by their place in the area,
/// also in the field of a part.
/// </summary>
public sealed class VoxelField(AreaBlock columns, int bottom, int top)
{
    private readonly ushort[] _slots = new ushort[(long)columns.Size * (top - bottom)];
    private readonly int _width = columns.East - columns.West;
    private readonly int _height = top - bottom;

    /// <summary>The columns it covers.</summary>
    public AreaBlock Columns => columns;

    /// <summary>The lowest voxel layer.</summary>
    public int Bottom => bottom;

    /// <summary>One above the highest layer.</summary>
    public int Top => top;

    public bool Contains(int x, int y, int z) => columns.Contains(x, z) && y >= bottom && y < top;

    /// <summary>The slot at a voxel, 0 for air and for everything outside.</summary>
    public uint this[int x, int y, int z]
    {
        get => Contains(x, y, z) ? _slots[Index(x, y, z)] : 0u;
        set
        {
            if (Contains(x, y, z))
            {
                _slots[Index(x, y, z)] = (ushort)value;
            }
        }
    }

    /// <summary>Fills layers [from, to) of one column.</summary>
    public void Fill(int x, int z, int from, int to, uint slot)
    {
        int low = Math.Max(from, bottom);
        int high = Math.Min(to, top);
        if (high > low && columns.Contains(x, z))
        {
            _slots.AsSpan(Index(x, low, z), high - low).Fill((ushort)slot);
        }
    }

    public Span<ushort> Write(int x, int z) => _slots.AsSpan(Index(x, bottom, z), _height);

    public ReadOnlySpan<ushort> Column(int x, int z) => _slots.AsSpan(Index(x, bottom, z), _height);

    private int Index(int x, int y, int z) => ((((z - columns.North) * _width) + (x - columns.West)) * _height) + (y - bottom);
}
