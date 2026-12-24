namespace RustyTales.Presentation.Scene;

/// <summary>
/// An area's solid voxels as one flat array of material slots (0 is air),
/// each column's voxels side by side. It covers the area's whole footprint
/// from one voxel below its base up to its highest ceiling, so its size is
/// known before it is filled and a voxel is one read.
/// </summary>
public sealed class VoxelField(int width, int depth, int top)
{
    /// <summary>The lowest voxel layer: the one under the area's base.</summary>
    public const int Bottom = -1;

    private readonly ushort[] _slots = new ushort[(long)width * depth * (top - Bottom)];
    private readonly int _height = top - Bottom;

    public int Width => width;

    public int Depth => depth;

    /// <summary>One above the highest layer.</summary>
    public int Top => top;

    public bool Contains(int x, int y, int z) =>
        (uint)x < (uint)width && (uint)z < (uint)depth && y >= Bottom && y < top;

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
        int low = Math.Max(from, Bottom);
        int high = Math.Min(to, top);
        if (high > low)
        {
            _slots.AsSpan(Index(x, low, z), high - low).Fill((ushort)slot);
        }
    }

    public Span<ushort> Write(int x, int z) => _slots.AsSpan(Index(x, Bottom, z), _height);

    public ReadOnlySpan<ushort> Column(int x, int z) => _slots.AsSpan(Index(x, Bottom, z), _height);

    private int Index(int x, int y, int z) => (((z * width) + x) * _height) + (y - Bottom);
}
