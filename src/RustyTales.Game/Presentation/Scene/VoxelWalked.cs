using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>Which voxels over a <see cref="VoxelField"/>'s places are solid, a bit each. They go by the same places.</summary>
public sealed class VoxelSolids
{
    private readonly AreaBlock _columns;
    private readonly int _width;
    private readonly int _bottom;
    private readonly int _height;
    private readonly int _words;
    private readonly ulong[] _bits;

    public VoxelSolids(VoxelField field)
    {
        _columns = field.Columns;
        (_width, _bottom, _height) = (_columns.East - _columns.West, field.Bottom, field.Top - field.Bottom);
        _words = (_height + 63) / 64;
        _bits = new ulong[(long)_columns.Size * _words];
        Parallel.For(_columns.North, _columns.South, z =>
        {
            for (int x = _columns.West; x < _columns.East; x++)
            {
                ReadOnlySpan<ushort> column = field.Column(x, z);
                Span<ulong> bits = Column(x, z);
                for (int y = 0; y < column.Length; y++)
                {
                    if (column[y] != 0)
                    {
                        bits[y >> 6] |= 1UL << (y & 63);
                    }
                }
            }
        });
    }

    /// <summary>The columns they cover.</summary>
    public AreaBlock Columns => _columns;

    public int Bottom => _bottom;

    public int Top => _bottom + _height;

    /// <summary>Whether a voxel is solid; nothing is outside.</summary>
    public bool this[int x, int y, int z]
    {
        get => Contains(x, y, z) && (Column(x, z)[(y - _bottom) >> 6] & (1UL << ((y - _bottom) & 63))) != 0;
        set
        {
            if (!Contains(x, y, z))
            {
                return;
            }

            ref ulong word = ref Column(x, z)[(y - _bottom) >> 6];
            ulong bit = 1UL << ((y - _bottom) & 63);
            word = value ? word | bit : word & ~bit;
        }
    }

    /// <summary>One column's bits, from the lowest layer up.</summary>
    public Span<ulong> Column(int x, int z) => _bits.AsSpan((((z - _columns.North) * _width) + (x - _columns.West)) * _words, _words);

    private bool Contains(int x, int y, int z) => _columns.Contains(x, z) && (uint)(y - _bottom) < (uint)_height;
}

/// <summary>
/// The walls bodies meet in a dressed area: its voxels without the relief, so that nobody catches on a rivet or steps into
/// a vent. They follow what is shown: what a cut or a fall takes there goes here as well, with the recess in front of it,
/// and what comes to rest there stands here. How a voxel looks is no matter to them.
/// </summary>
/// <param name="solids">The area's plain voxels.</param>
/// <param name="deepest">How many voxels the kit's deepest cut goes into a wall.</param>
public sealed class VoxelWalked(VoxelSolids solids, int deepest)
{
    /// <summary>Bodies only ask whether something stands, so all of it is one material.</summary>
    public const uint Slot = 1;

    private static readonly (int X, int Z)[] Sides = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    private readonly List<VoxelEdit> _changes = [];

    public VoxelSolids Solids => solids;

    /// <summary>What changed since the last call, for the session that holds these walls.</summary>
    public VoxelEdit[] TakeChanges()
    {
        VoxelEdit[] changes = [.. _changes];
        _changes.Clear();
        return changes;
    }

    /// <summary>Takes up that a voxel of <paramref name="shown"/>, which already holds it, went or came to rest.</summary>
    public void Follow(VoxelField shown, int x, int y, int z)
    {
        if (shown[x, y, z] != 0)
        {
            if (!solids[x, y, z])
            {
                solids[x, y, z] = true;
                _changes.Add(new VoxelEdit(VoxelEditKind.Set, new VoxelAddress(x, y, z), Slot));
            }

            return;
        }

        Clear(x, y, z);

        // A recess is solid here and open there. Nothing holds it once the wall around it goes.
        foreach ((int dx, int dz) in Sides)
        {
            for (int step = 1; step <= deepest && shown[x + (dx * step), y, z + (dz * step)] == 0; step++)
            {
                Clear(x + (dx * step), y, z + (dz * step));
            }
        }
    }

    /// <summary>Becomes <paramref name="now"/> in <paramref name="columns"/>, which both cover.</summary>
    public void Become(VoxelSolids now, AreaBlock columns)
    {
        for (int z = columns.North; z < columns.South; z++)
        {
            for (int x = columns.West; x < columns.East; x++)
            {
                Span<ulong> here = solids.Column(x, z);
                ReadOnlySpan<ulong> there = now.Column(x, z);
                for (int word = 0; word < here.Length; word++)
                {
                    for (ulong left = here[word] ^ there[word]; left != 0; left &= left - 1)
                    {
                        int bit = System.Numerics.BitOperations.TrailingZeroCount(left);
                        bool stands = (there[word] & (1UL << bit)) != 0;
                        _changes.Add(new VoxelEdit(
                            stands ? VoxelEditKind.Set : VoxelEditKind.Clear,
                            new VoxelAddress(x, now.Bottom + (word * 64) + bit, z),
                            stands ? Slot : 0));
                    }
                }

                there.CopyTo(here);
            }
        }
    }

    private void Clear(int x, int y, int z)
    {
        if (solids[x, y, z])
        {
            solids[x, y, z] = false;
            _changes.Add(new VoxelEdit(VoxelEditKind.Clear, new VoxelAddress(x, y, z), 0));
        }
    }
}
