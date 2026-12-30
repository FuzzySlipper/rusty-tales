using System.Numerics;
using System.Runtime.CompilerServices;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Which voxels over a <see cref="VoxelField"/>'s places are solid, stored as world-aligned 32×32×32 bit-bricks
/// (all-air and all-solid chunks take 0 bytes; mixed chunks take 4 KB in Engine voxel order).
/// </summary>
public sealed class VoxelSolids
{
    private const int ChunkShift = VoxelField.ChunkShift;
    private const int ChunkEdge = VoxelField.ChunkEdge;
    private const int ChunkMask = VoxelField.ChunkMask;
    private const int ChunkWords = VoxelField.ChunkVolume / 64;

    private enum SolidKind : byte
    {
        Empty = 0,
        Full = 1,
        Bits = 2,
    }

    private struct SolidChunk
    {
        public SolidKind Kind;
        public ulong[]? Words;
    }

    private readonly AreaBlock _columns;
    private readonly int _bottom;
    private readonly int _top;
    private readonly int _cx0;
    private readonly int _cx1;
    private readonly int _cxCount;
    private readonly int _cy0;
    private readonly int _cy1;
    private readonly int _cyCount;
    private readonly int _cz0;
    private readonly int _cz1;
    private readonly int _czCount;
    private readonly SolidChunk[] _chunks;

    public VoxelSolids(VoxelField field)
    {
        _columns = field.Columns;
        _bottom = field.Bottom;
        _top = field.Top;
        if (_columns.East > _columns.West && _columns.South > _columns.North && _top > _bottom)
        {
            _cx0 = field.ChunkWest;
            _cx1 = field.ChunkEast;
            _cxCount = _cx1 - _cx0;
            _cy0 = field.ChunkBottom;
            _cy1 = field.ChunkTop;
            _cyCount = _cy1 - _cy0;
            _cz0 = field.ChunkNorth;
            _cz1 = field.ChunkSouth;
            _czCount = _cz1 - _cz0;
            _chunks = new SolidChunk[(long)_czCount * _cxCount * _cyCount];
            Parallel.For(0, _chunks.Length, () => new ulong[ChunkWords], (idx, _, scratch) =>
            {
                ChunkCoords(idx, out int cx, out int cy, out int cz);
                if (field.IsChunkEmpty(cx, cy, cz))
                {
                    return scratch;
                }

                int state = field.ReadChunkSolids(cx, cy, cz, scratch);
                if (state == 1)
                {
                    _chunks[idx] = new SolidChunk { Kind = SolidKind.Full };
                }
                else if (state == 2)
                {
                    _chunks[idx] = new SolidChunk { Kind = SolidKind.Bits, Words = scratch };
                    return new ulong[ChunkWords];
                }

                return scratch;
            }, _ => { });
        }
        else
        {
            _chunks = [];
        }
    }

    /// <summary>The columns they cover.</summary>
    public AreaBlock Columns => _columns;

    public int Bottom => _bottom;

    public int Top => _top;

    public int ChunkWest => _cx0;

    public int ChunkEast => _cx1;

    public int ChunkBottom => _cy0;

    public int ChunkTop => _cy1;

    public int ChunkNorth => _cz0;

    public int ChunkSouth => _cz1;

    /// <summary>Whether a voxel is solid; nothing is outside.</summary>
    public bool this[int x, int y, int z]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (!Contains(x, y, z))
            {
                return false;
            }

            ref readonly SolidChunk chunk = ref _chunks[ChunkIndex(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift)];
            return ReadLocal(in chunk, x & ChunkMask, y & ChunkMask, z & ChunkMask);
        }
        set
        {
            if (!Contains(x, y, z))
            {
                return;
            }

            int cx = x >> ChunkShift;
            int cy = y >> ChunkShift;
            int cz = z >> ChunkShift;
            int lx = x & ChunkMask;
            int ly = y & ChunkMask;
            int lz = z & ChunkMask;
            ref SolidChunk chunk = ref _chunks[ChunkIndex(cx, cy, cz)];
            if (chunk.Kind == SolidKind.Empty && !value)
            {
                return;
            }

            if (chunk.Kind == SolidKind.Full && value)
            {
                return;
            }

            if (chunk.Kind != SolidKind.Bits)
            {
                ulong[] words = new ulong[ChunkWords];
                if (chunk.Kind == SolidKind.Full)
                {
                    FillActiveBits(cx, cy, cz, words);
                }

                chunk = new SolidChunk { Kind = SolidKind.Bits, Words = words };
            }

            int bitIdx = (lz << 10) | (ly << 5) | lx;
            ulong mask = 1UL << (bitIdx & 63);
            ref ulong word = ref chunk.Words![bitIdx >> 6];
            word = value ? (word | mask) : (word & ~mask);
        }
    }

    public bool IsChunkEmpty(int cx, int cy, int cz) =>
        !TryGetChunkIndex(cx, cy, cz, out int idx) || _chunks[idx].Kind == SolidKind.Empty;

    /// <summary>Copies chunk <c>(cx, cy, cz)</c> into <paramref name="into"/> in Engine order; returns false when all air.</summary>
    public bool CopyChunk(int cx, int cy, int cz, Span<uint> into)
    {
        if (!TryGetChunkIndex(cx, cy, cz, out int idx))
        {
            return false;
        }

        ref readonly SolidChunk chunk = ref _chunks[idx];
        switch (chunk.Kind)
        {
            case SolidKind.Empty:
                return false;
            case SolidKind.Full:
            {
                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                if (ax0 == 0 && ax1 == ChunkEdge && ay0 == 0 && ay1 == ChunkEdge && az0 == 0 && az1 == ChunkEdge)
                {
                    into.Fill(VoxelWalked.Slot);
                }
                else
                {
                    into.Clear();
                    int xLen = ax1 - ax0;
                    for (int lz = az0; lz < az1; lz++)
                    {
                        int zOff = lz << 10;
                        for (int ly = ay0; ly < ay1; ly++)
                        {
                            into.Slice(zOff | (ly << 5) | ax0, xLen).Fill(VoxelWalked.Slot);
                        }
                    }
                }

                return true;
            }
            default:
            {
                ulong[] words = chunk.Words!;
                into.Clear();
                bool any = false;
                for (int w = 0; w < ChunkWords; w++)
                {
                    ulong bits = words[w];
                    if (bits == 0)
                    {
                        continue;
                    }

                    any = true;
                    int baseIdx = w << 6;
                    while (bits != 0)
                    {
                        int bit = BitOperations.TrailingZeroCount(bits);
                        into[baseIdx + bit] = VoxelWalked.Slot;
                        bits &= bits - 1;
                    }
                }

                return any;
            }
        }
    }

    /// <summary>Updates this mask to match <paramref name="now"/> across <paramref name="columns"/> and records every changed voxel.</summary>
    internal void Become(VoxelSolids now, AreaBlock columns, List<VoxelEdit> changes)
    {
        if (columns.East <= columns.West || columns.South <= columns.North || _top <= _bottom)
        {
            return;
        }

        int cxMin = columns.West >> ChunkShift;
        int cxMax = (columns.East - 1) >> ChunkShift;
        int cyMin = _bottom >> ChunkShift;
        int cyMax = (_top - 1) >> ChunkShift;
        int czMin = columns.North >> ChunkShift;
        int czMax = (columns.South - 1) >> ChunkShift;

        for (int cz = czMin; cz <= czMax; cz++)
        {
            int zStart = Math.Max(cz << ChunkShift, columns.North);
            int zEnd = Math.Min((cz + 1) << ChunkShift, columns.South);
            for (int cx = cxMin; cx <= cxMax; cx++)
            {
                int xStart = Math.Max(cx << ChunkShift, columns.West);
                int xEnd = Math.Min((cx + 1) << ChunkShift, columns.East);
                for (int cy = cyMin; cy <= cyMax; cy++)
                {
                    int yStart = Math.Max(cy << ChunkShift, _bottom);
                    int yEnd = Math.Min((cy + 1) << ChunkShift, _top);
                    if (!TryGetChunkIndex(cx, cy, cz, out int hereIdx) || !now.TryGetChunkIndex(cx, cy, cz, out int thereIdx))
                    {
                        continue;
                    }

                    ref SolidChunk here = ref _chunks[hereIdx];
                    ref readonly SolidChunk there = ref now._chunks[thereIdx];
                    if (here.Kind == there.Kind && (here.Kind is SolidKind.Empty or SolidKind.Full))
                    {
                        continue;
                    }

                    int x0 = cx << ChunkShift;
                    int y0 = cy << ChunkShift;
                    int z0 = cz << ChunkShift;
                    bool fullActive = xStart == Math.Max(x0, _columns.West) && xEnd == Math.Min(x0 + ChunkEdge, _columns.East)
                        && yStart == Math.Max(y0, _bottom) && yEnd == Math.Min(y0 + ChunkEdge, _top)
                        && zStart == Math.Max(z0, _columns.North) && zEnd == Math.Min(z0 + ChunkEdge, _columns.South)
                        && now._columns.West <= xStart && now._columns.East >= xEnd
                        && now._columns.North <= zStart && now._columns.South >= zEnd
                        && now._bottom == _bottom && now._top == _top;

                    if (fullActive && here.Kind == SolidKind.Bits && there.Kind == SolidKind.Bits)
                    {
                        ulong[] hWords = here.Words!;
                        ulong[] tWords = there.Words!;
                        for (int w = 0; w < ChunkWords; w++)
                        {
                            ulong diff = hWords[w] ^ tWords[w];
                            if (diff == 0)
                            {
                                continue;
                            }

                            int baseIdx = w << 6;
                            ulong target = tWords[w];
                            while (diff != 0)
                            {
                                int bit = BitOperations.TrailingZeroCount(diff);
                                int local = baseIdx + bit;
                                int lx = local & ChunkMask;
                                int ly = (local >> 5) & ChunkMask;
                                int lz = local >> 10;
                                bool stands = (target & (1UL << bit)) != 0;
                                changes.Add(new VoxelEdit(
                                    stands ? VoxelEditKind.Set : VoxelEditKind.Clear,
                                    new VoxelAddress(x0 + lx, y0 + ly, z0 + lz),
                                    stands ? VoxelWalked.Slot : 0));
                                diff &= diff - 1;
                            }

                            hWords[w] = target;
                        }

                        continue;
                    }

                    for (int z = zStart; z < zEnd; z++)
                    {
                        int lz = z - z0;
                        for (int x = xStart; x < xEnd; x++)
                        {
                            int lx = x - x0;
                            for (int y = yStart; y < yEnd; y++)
                            {
                                int ly = y - y0;
                                bool stands = ReadLocal(in there, lx, ly, lz);
                                if (ReadLocal(in here, lx, ly, lz) != stands)
                                {
                                    this[x, y, z] = stands;
                                    changes.Add(new VoxelEdit(
                                        stands ? VoxelEditKind.Set : VoxelEditKind.Clear,
                                        new VoxelAddress(x, y, z),
                                        stands ? VoxelWalked.Slot : 0));
                                }
                            }
                        }
                    }

                    if (fullActive && there.Kind is SolidKind.Empty or SolidKind.Full)
                    {
                        _chunks[hereIdx] = new SolidChunk { Kind = there.Kind };
                    }
                }
            }
        }
    }

    private bool Contains(int x, int y, int z) => _columns.Contains(x, z) && y >= _bottom && y < _top;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ReadLocal(in SolidChunk chunk, int lx, int ly, int lz) => chunk.Kind switch
    {
        SolidKind.Empty => false,
        SolidKind.Full => true,
        _ => ReadBit(chunk.Words!, (lz << 10) | (ly << 5) | lx),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ReadBit(ulong[] words, int bitIdx) =>
        (words[bitIdx >> 6] & (1UL << (bitIdx & 63))) != 0;

    private void FillActiveBits(int cx, int cy, int cz, ulong[] words)
    {
        ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
        if (ax0 == 0 && ax1 == ChunkEdge && ay0 == 0 && ay1 == ChunkEdge && az0 == 0 && az1 == ChunkEdge)
        {
            words.AsSpan().Fill(ulong.MaxValue);
            return;
        }

        int count = ax1 - ax0;
        ulong rowMask = count >= 32 ? 0xFFFF_FFFFUL : (((1UL << count) - 1UL) << ax0);
        for (int lz = az0; lz < az1; lz++)
        {
            for (int ly = ay0; ly < ay1; ly++)
            {
                int bitOffset = (lz << 10) | (ly << 5);
                words[bitOffset >> 6] |= (bitOffset & 32) == 0 ? rowMask : (rowMask << 32);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ChunkIndex(int cx, int cy, int cz) =>
        (((cz - _cz0) * _cxCount) + (cx - _cx0)) * _cyCount + (cy - _cy0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetChunkIndex(int cx, int cy, int cz, out int index)
    {
        int rx = cx - _cx0;
        int ry = cy - _cy0;
        int rz = cz - _cz0;
        if ((uint)rx >= (uint)_cxCount || (uint)ry >= (uint)_cyCount || (uint)rz >= (uint)_czCount)
        {
            index = -1;
            return false;
        }

        index = (((rz * _cxCount) + rx) * _cyCount) + ry;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ChunkCoords(int index, out int cx, out int cy, out int cz)
    {
        cy = _cy0 + (index % _cyCount);
        int xz = index / _cyCount;
        cx = _cx0 + (xz % _cxCount);
        cz = _cz0 + (xz / _cxCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ActiveBounds(int cx, int cy, int cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1)
    {
        int x0 = cx << ChunkShift;
        int y0 = cy << ChunkShift;
        int z0 = cz << ChunkShift;
        ax0 = Math.Max(0, _columns.West - x0);
        ax1 = Math.Min(ChunkEdge, _columns.East - x0);
        ay0 = Math.Max(0, _bottom - y0);
        ay1 = Math.Min(ChunkEdge, _top - y0);
        az0 = Math.Max(0, _columns.North - z0);
        az1 = Math.Min(ChunkEdge, _columns.South - z0);
    }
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
    public void Become(VoxelSolids now, AreaBlock columns) => solids.Become(now, columns, _changes);

    private void Clear(int x, int y, int z)
    {
        if (solids[x, y, z])
        {
            solids[x, y, z] = false;
            _changes.Add(new VoxelEdit(VoxelEditKind.Clear, new VoxelAddress(x, y, z), 0));
        }
    }
}
