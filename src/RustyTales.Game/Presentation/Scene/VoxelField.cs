using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;

namespace RustyTales.Presentation.Scene;

/// <summary>A block of an area's cells, or of its columns of voxels: from West up to East and from North up to South.</summary>
public readonly record struct AreaBlock(int West, int North, int East, int South)
{
    public int Size => (East - West) * (South - North);

    /// <summary>Total number of cells/columns as a 64-bit integer so large fine-voxel footprints never overflow.</summary>
    public long ColumnCount => (long)Math.Max(0, East - West) * Math.Max(0, South - North);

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
/// An area's solid voxels stored as world-aligned 32×32×32 chunks (0 is air), matching the Engine's chunk grid
/// and Engine voxel order (<c>lx + 32*ly + 1024*lz</c>). Uniform, horizontal-layer, vertical-column, and
/// palette-packed chunks keep empty air and solid interior volumes tiny and remove the 2.1B flat-array ceiling
/// (#13186). Voxels are addressed by their place in the area, also in the field of a part.
/// </summary>
public sealed class VoxelField
{
    public const int ChunkShift = 5;
    public const int ChunkEdge = 1 << ChunkShift;
    public const int ChunkMask = ChunkEdge - 1;
    public const int ChunkLayer = ChunkEdge * ChunkEdge;
    public const int ChunkVolume = ChunkEdge * ChunkEdge * ChunkEdge;

    private enum ChunkKind : byte
    {
        /// <summary>Every voxel within the chunk's active field bounds equals <see cref="VoxelChunk.UniformSlot"/>.</summary>
        Uniform = 0,

        /// <summary>Horizontally uniform per local Y: <see cref="VoxelChunk.Slots"/>[ly] for active (lx, lz); 0 outside active Y.</summary>
        Layers = 1,

        /// <summary>Vertically uniform per local (lx, lz): <see cref="VoxelChunk.Slots"/>[lx + (lz &lt;&lt; 5)] for active Y; 0 outside active XY.</summary>
        Columns = 2,

        /// <summary>Unpacked dense 32×32×32 in Engine order (<c>lx + (ly &lt;&lt; 5) + (lz &lt;&lt; 10)</c>); 0 outside active bounds.</summary>
        Dense16 = 3,

        /// <summary>1-bit palette-packed (2 slots, 4 KB indices) in Engine order; 0 outside active bounds.</summary>
        Dense1 = 4,

        /// <summary>4-bit palette-packed (up to 16 slots, 16 KB indices) in Engine order; 0 outside active bounds.</summary>
        Dense4 = 5,

        /// <summary>8-bit palette-packed (up to 256 slots, 32 KB indices) in Engine order; 0 outside active bounds.</summary>
        Dense8 = 6,
    }

    private struct VoxelChunk
    {
        public ChunkKind Kind;
        public byte Y0;
        public byte Y1;
        public ushort UniformSlot;
        public ushort[]? Slots;
        public byte[]? Indices;
    }

    private readonly AreaBlock _columns;
    private readonly int _bottom;
    private readonly int _top;
    private readonly int _height;
    private readonly int _cx0;
    private readonly int _cx1;
    private readonly int _cxCount;
    private readonly int _cy0;
    private readonly int _cy1;
    private readonly int _cyCount;
    private readonly int _cz0;
    private readonly int _cz1;
    private readonly int _czCount;
    private readonly VoxelChunk[] _chunks;

    public VoxelField(AreaBlock columns, int bottom, int top)
    {
        _columns = columns;
        _bottom = bottom;
        _top = top;
        _height = Math.Max(0, top - bottom);
        if (columns.East > columns.West && columns.South > columns.North && top > bottom)
        {
            _cx0 = columns.West >> ChunkShift;
            _cx1 = ((columns.East - 1) >> ChunkShift) + 1;
            _cxCount = _cx1 - _cx0;
            _cy0 = bottom >> ChunkShift;
            _cy1 = ((top - 1) >> ChunkShift) + 1;
            _cyCount = _cy1 - _cy0;
            _cz0 = columns.North >> ChunkShift;
            _cz1 = ((columns.South - 1) >> ChunkShift) + 1;
            _czCount = _cz1 - _cz0;
            _chunks = new VoxelChunk[(long)_czCount * _cxCount * _cyCount];
        }
        else
        {
            _chunks = [];
        }
    }

    /// <summary>The columns it covers.</summary>
    public AreaBlock Columns => _columns;

    /// <summary>The lowest voxel layer.</summary>
    public int Bottom => _bottom;

    /// <summary>One above the highest layer.</summary>
    public int Top => _top;

    /// <summary>Total voxel places covered by this field (64-bit, never overflows at &gt;2.1B places).</summary>
    public long VoxelPlaces => _columns.ColumnCount * _height;

    public int ChunkWest => _cx0;

    public int ChunkEast => _cx1;

    public int ChunkBottom => _cy0;

    public int ChunkTop => _cy1;

    public int ChunkNorth => _cz0;

    public int ChunkSouth => _cz1;

    /// <summary>Approximate heap bytes currently retained by chunk metadata and backing arrays.</summary>
    public long EstimatedBytes
    {
        get
        {
            long bytes = (long)_chunks.Length * Unsafe.SizeOf<VoxelChunk>();
            for (int i = 0; i < _chunks.Length; i++)
            {
                if (_chunks[i].Slots is ushort[] s)
                {
                    bytes += 24L + ((long)s.Length * sizeof(ushort));
                }

                if (_chunks[i].Indices is byte[] b)
                {
                    bytes += 24L + b.Length;
                }
            }

            return bytes;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int x, int y, int z) => _columns.Contains(x, z) && y >= _bottom && y < _top;

    /// <summary>The slot at a voxel, 0 for air and for everything outside.</summary>
    public uint this[int x, int y, int z]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (!Contains(x, y, z))
            {
                return 0u;
            }

            ref readonly VoxelChunk chunk = ref _chunks[ChunkIndex(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift)];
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
            ushort val = (ushort)value;
            ref VoxelChunk chunk = ref _chunks[ChunkIndex(cx, cy, cz)];
            if (chunk.Kind == ChunkKind.Dense16)
            {
                chunk.Slots![(lz << 10) | (ly << 5) | lx] = val;
                return;
            }

            if (ReadLocal(in chunk, lx, ly, lz) == val)
            {
                return;
            }

            ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
            FillChunkBox(ref chunk, lx, lx + 1, ly, ly + 1, lz, lz + 1, ax0, ax1, ay0, ay1, az0, az1, val);
        }
    }

    /// <summary>Fills layers [from, to) of one column.</summary>
    public void Fill(int x, int z, int from, int to, uint slot) => FillBox(x, x + 1, from, to, z, z + 1, slot);

    /// <summary>
    /// Fills the axis-aligned voxel box <c>[x0, x1) × [y0, y1) × [z0, z1)</c> with <paramref name="slot"/>.
    /// Chunks fully covered by the box stay <see cref="ChunkKind.Uniform"/> (0 bytes); horizontal or vertical
    /// slabs stay <see cref="ChunkKind.Layers"/> (64 B) or <see cref="ChunkKind.Columns"/> (2 KB).
    /// </summary>
    public void FillBox(int x0, int x1, int y0, int y1, int z0, int z1, uint slot)
    {
        int fx0 = Math.Max(x0, _columns.West);
        int fx1 = Math.Min(x1, _columns.East);
        int fy0 = Math.Max(y0, _bottom);
        int fy1 = Math.Min(y1, _top);
        int fz0 = Math.Max(z0, _columns.North);
        int fz1 = Math.Min(z1, _columns.South);
        if (fx0 >= fx1 || fy0 >= fy1 || fz0 >= fz1)
        {
            return;
        }

        ushort val = (ushort)slot;
        int cxMin = fx0 >> ChunkShift;
        int cxMax = (fx1 - 1) >> ChunkShift;
        int cyMin = fy0 >> ChunkShift;
        int cyMax = (fy1 - 1) >> ChunkShift;
        int czMin = fz0 >> ChunkShift;
        int czMax = (fz1 - 1) >> ChunkShift;

        for (int cz = czMin; cz <= czMax; cz++)
        {
            int cwz = cz << ChunkShift;
            int bz0 = Math.Max(0, fz0 - cwz);
            int bz1 = Math.Min(ChunkEdge, fz1 - cwz);
            int az0 = Math.Max(0, _columns.North - cwz);
            int az1 = Math.Min(ChunkEdge, _columns.South - cwz);
            int zBase = (cz - _cz0) * _cxCount;
            for (int cx = cxMin; cx <= cxMax; cx++)
            {
                int cwx = cx << ChunkShift;
                int bx0 = Math.Max(0, fx0 - cwx);
                int bx1 = Math.Min(ChunkEdge, fx1 - cwx);
                int ax0 = Math.Max(0, _columns.West - cwx);
                int ax1 = Math.Min(ChunkEdge, _columns.East - cwx);
                int xzBase = (zBase + (cx - _cx0)) * _cyCount;
                for (int cy = cyMin; cy <= cyMax; cy++)
                {
                    int cwy = cy << ChunkShift;
                    int by0 = Math.Max(0, fy0 - cwy);
                    int by1 = Math.Min(ChunkEdge, fy1 - cwy);
                    int ay0 = Math.Max(0, _bottom - cwy);
                    int ay1 = Math.Min(ChunkEdge, _top - cwy);
                    FillChunkBox(ref _chunks[xzBase + (cy - _cy0)], bx0, bx1, by0, by1, bz0, bz1, ax0, ax1, ay0, ay1, az0, az1, val);
                }
            }
        }
    }

    /// <summary>Materializes one column's slots from <see cref="Bottom"/> to <see cref="Top"/> (for diagnostics/tests).</summary>
    public ReadOnlySpan<ushort> Column(int x, int z)
    {
        ushort[] col = new ushort[_height];
        CopyColumn(x, z, col);
        return col;
    }

    /// <summary>Copies one column's slots from <see cref="Bottom"/> to <see cref="Top"/> into <paramref name="into"/>.</summary>
    public void CopyColumn(int x, int z, Span<ushort> into)
    {
        if (!_columns.Contains(x, z) || _height == 0)
        {
            into[.._height].Clear();
            return;
        }

        int cx = x >> ChunkShift;
        int cz = z >> ChunkShift;
        int lx = x & ChunkMask;
        int lz = z & ChunkMask;
        int xzBase = (((cz - _cz0) * _cxCount) + (cx - _cx0)) * _cyCount;
        for (int cy = _cy0; cy < _cy1; cy++)
        {
            int cwy = cy << ChunkShift;
            int yFrom = Math.Max(cwy, _bottom);
            int yTo = Math.Min(cwy + ChunkEdge, _top);
            int ly0 = yFrom - cwy;
            int count = yTo - yFrom;
            Span<ushort> dst = into.Slice(yFrom - _bottom, count);
            ref readonly VoxelChunk chunk = ref _chunks[xzBase + (cy - _cy0)];
            switch (chunk.Kind)
            {
                case ChunkKind.Uniform:
                    dst.Fill(chunk.UniformSlot);
                    break;
                case ChunkKind.Layers:
                    chunk.Slots.AsSpan(ly0, count).CopyTo(dst);
                    break;
                case ChunkKind.Columns:
                    dst.Fill(chunk.Slots![(lz << ChunkShift) | lx]);
                    break;
                case ChunkKind.Dense16:
                {
                    ushort[] slots = chunk.Slots!;
                    int baseIdx = (lz << 10) | lx;
                    for (int i = 0; i < count; i++)
                    {
                        dst[i] = slots[baseIdx | ((ly0 + i) << 5)];
                    }

                    break;
                }
                default:
                    for (int i = 0; i < count; i++)
                    {
                        dst[i] = ReadLocal(in chunk, lx, ly0 + i, lz);
                    }

                    break;
            }
        }
    }

    /// <summary>True when chunk <c>(cx, cy, cz)</c> is known to be completely empty (all air or outside bounds).</summary>
    public bool IsChunkEmpty(int cx, int cy, int cz)
    {
        if (!TryGetChunkIndex(cx, cy, cz, out int idx))
        {
            return true;
        }

        ref readonly VoxelChunk chunk = ref _chunks[idx];
        return chunk.Kind == ChunkKind.Uniform && chunk.UniformSlot == 0;
    }

    /// <summary>
    /// Compacts every chunk in parallel into its smallest lossless form (<see cref="ChunkKind.Uniform"/>,
    /// <see cref="ChunkKind.Layers"/>, <see cref="ChunkKind.Columns"/>, or Y-banded 1/4/8-bit palette packing).
    /// Returns the approximate managed heap bytes released by compaction.
    /// </summary>
    public long Compact()
    {
        if (_chunks.Length == 0)
        {
            return 0;
        }

        long before = EstimatedBytes;
        Parallel.For(0, _chunks.Length, CompactChunkAt);
        return Math.Max(0, before - EstimatedBytes);
    }

    /// <summary>
    /// Copies chunk <c>(cx, cy, cz)</c> into <paramref name="into"/> in Engine order (<c>x</c> fastest, then <c>y</c>, then <c>z</c>).
    /// Returns <see langword="false"/> without writing when the chunk is all air.
    /// </summary>
    public bool CopyChunk(int cx, int cy, int cz, Span<uint> into)
    {
        if (!TryGetChunkIndex(cx, cy, cz, out int idx))
        {
            return false;
        }

        ref readonly VoxelChunk chunk = ref _chunks[idx];
        switch (chunk.Kind)
        {
            case ChunkKind.Uniform:
            {
                uint slot = chunk.UniformSlot;
                if (slot == 0)
                {
                    return false;
                }

                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                if (ax0 == 0 && ax1 == ChunkEdge && ay0 == 0 && ay1 == ChunkEdge && az0 == 0 && az1 == ChunkEdge)
                {
                    into.Fill(slot);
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
                            into.Slice(zOff | (ly << 5) | ax0, xLen).Fill(slot);
                        }
                    }
                }

                return true;
            }
            case ChunkKind.Layers:
            {
                ushort[] layers = chunk.Slots!;
                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                bool any = false;
                for (int ly = ay0; ly < ay1; ly++)
                {
                    if (layers[ly] != 0)
                    {
                        any = true;
                        break;
                    }
                }

                if (!any)
                {
                    return false;
                }

                if (ax0 == 0 && ax1 == ChunkEdge && az0 == 0 && az1 == ChunkEdge)
                {
                    for (int lz = 0; lz < ChunkEdge; lz++)
                    {
                        int zOff = lz << 10;
                        for (int ly = 0; ly < ChunkEdge; ly++)
                        {
                            into.Slice(zOff | (ly << 5), ChunkEdge).Fill(layers[ly]);
                        }
                    }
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
                            uint slot = layers[ly];
                            if (slot != 0)
                            {
                                into.Slice(zOff | (ly << 5) | ax0, xLen).Fill(slot);
                            }
                        }
                    }
                }

                return true;
            }
            case ChunkKind.Columns:
            {
                ushort[] cols = chunk.Slots!;
                bool any = false;
                for (int i = 0; i < cols.Length; i++)
                {
                    if (cols[i] != 0)
                    {
                        any = true;
                        break;
                    }
                }

                if (!any)
                {
                    return false;
                }

                ActiveBounds(cx, cy, cz, out _, out _, out int ay0, out int ay1, out int az0, out int az1);
                if (ay0 > 0 || ay1 < ChunkEdge || az0 > 0 || az1 < ChunkEdge)
                {
                    into.Clear();
                }

                Span<uint> row32 = stackalloc uint[ChunkEdge];
                for (int lz = az0; lz < az1; lz++)
                {
                    int colBase = lz << ChunkShift;
                    for (int lx = 0; lx < ChunkEdge; lx++)
                    {
                        row32[lx] = cols[colBase | lx];
                    }

                    int zOff = lz << 10;
                    for (int ly = ay0; ly < ay1; ly++)
                    {
                        row32.CopyTo(into.Slice(zOff | (ly << 5), ChunkEdge));
                    }
                }

                return true;
            }
            case ChunkKind.Dense1:
            {
                ushort[] pal = chunk.Slots!;
                uint s0 = pal[0];
                uint s1 = pal[1];
                if (s0 == 0 && s1 == 0)
                {
                    return false;
                }

                byte[] bits = chunk.Indices!;
                int y0 = chunk.Y0;
                int y1 = chunk.Y1;
                if (y0 > 0 || y1 < ChunkEdge)
                {
                    into.Clear();
                }

                uint anyBits = 0;
                int p = 0;
                for (int lz = 0; lz < ChunkEdge; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = y0; ly < y1; ly++)
                    {
                        int rowOff = zOff | (ly << 5);
                        for (int bx = 0; bx < 4; bx++)
                        {
                            byte b = bits[p++];
                            anyBits |= b;
                            int o = rowOff | (bx << 3);
                            into[o] = (b & 1) != 0 ? s1 : s0;
                            into[o + 1] = (b & 2) != 0 ? s1 : s0;
                            into[o + 2] = (b & 4) != 0 ? s1 : s0;
                            into[o + 3] = (b & 8) != 0 ? s1 : s0;
                            into[o + 4] = (b & 16) != 0 ? s1 : s0;
                            into[o + 5] = (b & 32) != 0 ? s1 : s0;
                            into[o + 6] = (b & 64) != 0 ? s1 : s0;
                            into[o + 7] = (b & 128) != 0 ? s1 : s0;
                        }
                    }
                }

                return s0 != 0 || anyBits != 0;
            }
            case ChunkKind.Dense4:
            {
                ushort[] pal = chunk.Slots!;
                byte[] nibbles = chunk.Indices!;
                int y0 = chunk.Y0;
                int y1 = chunk.Y1;
                if (y0 > 0 || y1 < ChunkEdge)
                {
                    into.Clear();
                }

                uint orAll = 0;
                int p = 0;
                for (int lz = 0; lz < ChunkEdge; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = y0; ly < y1; ly++)
                    {
                        int rowOff = zOff | (ly << 5);
                        for (int bx = 0; bx < 16; bx++)
                        {
                            byte b = nibbles[p++];
                            uint v0 = pal[b & 0xF];
                            uint v1 = pal[b >> 4];
                            int o = rowOff | (bx << 1);
                            into[o] = v0;
                            into[o + 1] = v1;
                            orAll |= v0 | v1;
                        }
                    }
                }

                return orAll != 0;
            }
            case ChunkKind.Dense8:
            {
                ushort[] pal = chunk.Slots!;
                byte[] indices = chunk.Indices!;
                int y0 = chunk.Y0;
                int y1 = chunk.Y1;
                if (y0 > 0 || y1 < ChunkEdge)
                {
                    into.Clear();
                }

                uint orAll = 0;
                int p = 0;
                for (int lz = 0; lz < ChunkEdge; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = y0; ly < y1; ly++)
                    {
                        int rowOff = zOff | (ly << 5);
                        for (int lx = 0; lx < ChunkEdge; lx++)
                        {
                            uint v = pal[indices[p++]];
                            into[rowOff | lx] = v;
                            orAll |= v;
                        }
                    }
                }

                return orAll != 0;
            }
            default:
            {
                ushort[] dense = chunk.Slots!;
                return WidenChunkToUint(dense, into);
            }
        }
    }

    /// <summary>
    /// Fills solid-mask bits (Engine order, 512 <see cref="ulong"/>s) for chunk <c>(cx, cy, cz)</c> into
    /// <paramref name="bits"/>. Returns <c>0</c> if all-air, <c>1</c> if all active voxels are solid, or <c>2</c>
    /// if mixed (in which case <paramref name="bits"/> is populated).
    /// </summary>
    internal int ReadChunkSolids(int cx, int cy, int cz, Span<ulong> bits)
    {
        if (!TryGetChunkIndex(cx, cy, cz, out int idx))
        {
            return 0;
        }

        ref readonly VoxelChunk chunk = ref _chunks[idx];
        switch (chunk.Kind)
        {
            case ChunkKind.Uniform:
                return chunk.UniformSlot == 0 ? 0 : 1;
            case ChunkKind.Layers:
            {
                ushort[] layers = chunk.Slots!;
                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                bool anySolid = false;
                bool anyAir = false;
                for (int ly = ay0; ly < ay1; ly++)
                {
                    if (layers[ly] != 0) anySolid = true;
                    else anyAir = true;
                }

                if (!anySolid) return 0;
                if (!anyAir) return 1;
                bits.Clear();
                ulong rowMask = RangeMask(ax0, ax1);
                for (int lz = az0; lz < az1; lz++)
                {
                    for (int ly = ay0; ly < ay1; ly++)
                    {
                        if (layers[ly] != 0)
                        {
                            int bitOffset = (lz << 10) | (ly << 5);
                            bits[bitOffset >> 6] |= (bitOffset & 32) == 0 ? rowMask : (rowMask << 32);
                        }
                    }
                }

                return 2;
            }
            case ChunkKind.Columns:
            {
                ushort[] cols = chunk.Slots!;
                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                bits.Clear();
                bool anySolid = false;
                bool anyAir = false;
                for (int lz = az0; lz < az1; lz++)
                {
                    ulong rowMask = 0;
                    int colBase = lz << ChunkShift;
                    for (int lx = ax0; lx < ax1; lx++)
                    {
                        if (cols[colBase | lx] != 0)
                        {
                            rowMask |= 1UL << lx;
                            anySolid = true;
                        }
                        else
                        {
                            anyAir = true;
                        }
                    }

                    if (rowMask != 0)
                    {
                        for (int ly = ay0; ly < ay1; ly++)
                        {
                            int bitOffset = (lz << 10) | (ly << 5);
                            bits[bitOffset >> 6] |= (bitOffset & 32) == 0 ? rowMask : (rowMask << 32);
                        }
                    }
                }

                if (!anySolid) return 0;
                if (!anyAir) return 1;
                return 2;
            }
            default:
            {
                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                bits.Clear();
                bool anySolid = false;
                bool anyAir = false;
                for (int lz = az0; lz < az1; lz++)
                {
                    for (int ly = ay0; ly < ay1; ly++)
                    {
                        ulong rowMask = 0;
                        for (int lx = ax0; lx < ax1; lx++)
                        {
                            if (ReadLocal(in chunk, lx, ly, lz) != 0)
                            {
                                rowMask |= 1UL << lx;
                                anySolid = true;
                            }
                            else
                            {
                                anyAir = true;
                            }
                        }

                        if (rowMask != 0)
                        {
                            int bitOffset = (lz << 10) | (ly << 5);
                            bits[bitOffset >> 6] |= (bitOffset & 32) == 0 ? rowMask : (rowMask << 32);
                        }
                    }
                }

                if (!anySolid) return 0;
                if (!anyAir) return 1;
                return 2;
            }
        }
    }

    /// <summary>
    /// Wears exposed edges across the interior of the field in parallel, skipping all-air, non-wearing,
    /// and buried uniform chunks while keeping bit-for-bit parity with <see cref="VoxelRelief.Wear"/>.
    /// </summary>
    internal void ApplyWear(ushort[] to, VoxelPatches patches)
    {
        if (_chunks.Length == 0 || _columns.East - _columns.West < 3 || _columns.South - _columns.North < 3 || _height < 3)
        {
            return;
        }

        VoxelChunk[]?[] promoted = new VoxelChunk[]?[_chunks.Length];
        Parallel.For(0, _chunks.Length, idx =>
        {
            ChunkCoords(idx, out int cx, out int cy, out int cz);
            ref readonly VoxelChunk chunk = ref _chunks[idx];
            if (chunk.Kind == ChunkKind.Uniform && (chunk.UniformSlot == 0 || to[chunk.UniformSlot] == 0))
            {
                return;
            }

            int x0 = cx << ChunkShift;
            int y0 = cy << ChunkShift;
            int z0 = cz << ChunkShift;
            int xStart = Math.Max(x0, _columns.West + 1);
            int xEnd = Math.Min(x0 + ChunkEdge, _columns.East - 1);
            int yStart = Math.Max(y0, _bottom + 1);
            int yEnd = Math.Min(y0 + ChunkEdge, _top - 1);
            int zStart = Math.Max(z0, _columns.North + 1);
            int zEnd = Math.Min(z0 + ChunkEdge, _columns.South - 1);
            if (xStart >= xEnd || yStart >= yEnd || zStart >= zEnd)
            {
                return;
            }

            if (chunk.Kind == ChunkKind.Layers)
            {
                ushort[] layers = chunk.Slots!;
                bool anyWearable = false;
                for (int y = yStart; y < yEnd; y++)
                {
                    if (to[layers[y - y0]] != 0)
                    {
                        anyWearable = true;
                        break;
                    }
                }

                if (!anyWearable)
                {
                    return;
                }
            }

            if (chunk.Kind == ChunkKind.Uniform && AllNeighborsUniformSolid(cx, cy, cz, xStart, xEnd, yStart, yEnd, zStart, zEnd))
            {
                return;
            }

            ushort[]? dense = chunk.Kind == ChunkKind.Dense16 ? chunk.Slots! : null;
            ushort[]? staged = null;
            for (int z = zStart; z < zEnd; z++)
            {
                int lz = z - z0;
                for (int y = yStart; y < yEnd; y++)
                {
                    int ly = y - y0;
                    int yRel = y - _bottom;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        int lx = x - x0;
                        int localIdx = (lz << 10) | (ly << 5) | lx;
                        ushort here = dense is not null ? dense[localIdx] : ReadLocal(in chunk, lx, ly, lz);
                        ushort into = to[here];
                        if (into == 0)
                        {
                            continue;
                        }

                        bool xOpen = (lx > 0 ? (dense is not null ? dense[localIdx - 1] : ReadLocal(in chunk, lx - 1, ly, lz)) : ReadUnchecked(x - 1, y, z)) == 0
                            || (lx < ChunkMask ? (dense is not null ? dense[localIdx + 1] : ReadLocal(in chunk, lx + 1, ly, lz)) : ReadUnchecked(x + 1, y, z)) == 0;
                        bool yOpen = (ly > 0 ? (dense is not null ? dense[localIdx - 32] : ReadLocal(in chunk, lx, ly - 1, lz)) : ReadUnchecked(x, y - 1, z)) == 0
                            || (ly < ChunkMask ? (dense is not null ? dense[localIdx + 32] : ReadLocal(in chunk, lx, ly + 1, lz)) : ReadUnchecked(x, y + 1, z)) == 0;
                        bool zOpen = (lz > 0 ? (dense is not null ? dense[localIdx - 1024] : ReadLocal(in chunk, lx, ly, lz - 1)) : ReadUnchecked(x, y, z - 1)) == 0
                            || (lz < ChunkMask ? (dense is not null ? dense[localIdx + 1024] : ReadLocal(in chunk, lx, ly, lz + 1)) : ReadUnchecked(x, y, z + 1)) == 0;
                        int ways = (xOpen ? 1 : 0) + (yOpen ? 1 : 0) + (zOpen ? 1 : 0);
                        if (ways >= 2 && patches.Takes(x, yRel, z))
                        {
                            if (dense is not null)
                            {
                                dense[localIdx] = into;
                            }
                            else
                            {
                                if (staged is null)
                                {
                                    ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                                    staged = MaterializeDense16(in chunk, ax0, ax1, ay0, ay1, az0, az1);
                                }

                                staged[localIdx] = into;
                            }
                        }
                    }
                }
            }

            if (staged is not null)
            {
                promoted[idx] = [new VoxelChunk { Kind = ChunkKind.Dense16, Slots = staged }];
            }
        });

        for (int idx = 0; idx < promoted.Length; idx++)
        {
            if (promoted[idx] is [VoxelChunk updated])
            {
                _chunks[idx] = updated;
            }
        }
    }

    /// <summary>
    /// Gives every solid voxel whose six neighbours are also solid <paramref name="slot"/>, in parallel,
    /// transforming buried uniform chunks in O(1) without allocating dense arrays.
    /// </summary>
    internal void FillInterior(ushort slot)
    {
        if (_chunks.Length == 0 || _columns.East - _columns.West < 3 || _columns.South - _columns.North < 3 || _height < 3)
        {
            return;
        }

        VoxelChunk[]?[] promoted = new VoxelChunk[]?[_chunks.Length];
        Parallel.For(0, _chunks.Length, idx =>
        {
            ChunkCoords(idx, out int cx, out int cy, out int cz);
            ref readonly VoxelChunk chunk = ref _chunks[idx];
            if (chunk.Kind == ChunkKind.Uniform && (chunk.UniformSlot == 0 || chunk.UniformSlot == slot))
            {
                return;
            }

            int x0 = cx << ChunkShift;
            int y0 = cy << ChunkShift;
            int z0 = cz << ChunkShift;
            int xStart = Math.Max(x0, _columns.West + 1);
            int xEnd = Math.Min(x0 + ChunkEdge, _columns.East - 1);
            int yStart = Math.Max(y0, _bottom + 1);
            int yEnd = Math.Min(y0 + ChunkEdge, _top - 1);
            int zStart = Math.Max(z0, _columns.North + 1);
            int zEnd = Math.Min(z0 + ChunkEdge, _columns.South - 1);
            if (xStart >= xEnd || yStart >= yEnd || zStart >= zEnd)
            {
                return;
            }

            if (chunk.Kind == ChunkKind.Uniform && AllNeighborsUniformSolid(cx, cy, cz, xStart, xEnd, yStart, yEnd, zStart, zEnd))
            {
                ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                if (xStart == x0 + ax0 && xEnd == x0 + ax1 && yStart == y0 + ay0 && yEnd == y0 + ay1 && zStart == z0 + az0 && zEnd == z0 + az1)
                {
                    promoted[idx] = [new VoxelChunk { Kind = ChunkKind.Uniform, UniformSlot = slot }];
                }
                else
                {
                    ushort[] buf = MaterializeDense16(in chunk, ax0, ax1, ay0, ay1, az0, az1);
                    int lx0 = xStart - x0;
                    int xLen = xEnd - xStart;
                    for (int z = zStart; z < zEnd; z++)
                    {
                        int zOff = (z - z0) << 10;
                        for (int y = yStart; y < yEnd; y++)
                        {
                            buf.AsSpan(zOff | ((y - y0) << 5) | lx0, xLen).Fill(slot);
                        }
                    }

                    promoted[idx] = [new VoxelChunk { Kind = ChunkKind.Dense16, Slots = buf }];
                }

                return;
            }

            ushort[]? dense = chunk.Kind == ChunkKind.Dense16 ? chunk.Slots! : null;
            ushort[]? staged = null;
            for (int z = zStart; z < zEnd; z++)
            {
                int lz = z - z0;
                for (int y = yStart; y < yEnd; y++)
                {
                    int ly = y - y0;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        int lx = x - x0;
                        int localIdx = (lz << 10) | (ly << 5) | lx;
                        ushort here = dense is not null ? dense[localIdx] : ReadLocal(in chunk, lx, ly, lz);
                        if (here == 0 || here == slot)
                        {
                            continue;
                        }

                        if ((lx > 0 ? (dense is not null ? dense[localIdx - 1] : ReadLocal(in chunk, lx - 1, ly, lz)) : ReadUnchecked(x - 1, y, z)) != 0
                            && (lx < ChunkMask ? (dense is not null ? dense[localIdx + 1] : ReadLocal(in chunk, lx + 1, ly, lz)) : ReadUnchecked(x + 1, y, z)) != 0
                            && (ly > 0 ? (dense is not null ? dense[localIdx - 32] : ReadLocal(in chunk, lx, ly - 1, lz)) : ReadUnchecked(x, y - 1, z)) != 0
                            && (ly < ChunkMask ? (dense is not null ? dense[localIdx + 32] : ReadLocal(in chunk, lx, ly + 1, lz)) : ReadUnchecked(x, y + 1, z)) != 0
                            && (lz > 0 ? (dense is not null ? dense[localIdx - 1024] : ReadLocal(in chunk, lx, ly, lz - 1)) : ReadUnchecked(x, y, z - 1)) != 0
                            && (lz < ChunkMask ? (dense is not null ? dense[localIdx + 1024] : ReadLocal(in chunk, lx, ly, lz + 1)) : ReadUnchecked(x, y, z + 1)) != 0)
                        {
                            if (dense is not null)
                            {
                                dense[localIdx] = slot;
                            }
                            else
                            {
                                if (staged is null)
                                {
                                    ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);
                                    staged = MaterializeDense16(in chunk, ax0, ax1, ay0, ay1, az0, az1);
                                }

                                staged[localIdx] = slot;
                            }
                        }
                    }
                }
            }

            if (staged is not null)
            {
                promoted[idx] = [new VoxelChunk { Kind = ChunkKind.Dense16, Slots = staged }];
            }
        });

        for (int idx = 0; idx < promoted.Length; idx++)
        {
            if (promoted[idx] is [VoxelChunk updated])
            {
                _chunks[idx] = updated;
            }
        }
    }

    /// <summary>The edits that turn <paramref name="was"/> into <paramref name="now"/> across <paramref name="columns"/>.</summary>
    internal static List<VoxelEdit> Differences(VoxelField was, VoxelField now, AreaBlock columns)
    {
        List<VoxelEdit> edits = [];
        int yMin = Math.Min(was._bottom, now._bottom);
        int yMax = Math.Max(was._top, now._top);
        if (columns.East <= columns.West || columns.South <= columns.North || yMax <= yMin)
        {
            return edits;
        }

        int cxMin = columns.West >> ChunkShift;
        int cxMax = (columns.East - 1) >> ChunkShift;
        int cyMin = yMin >> ChunkShift;
        int cyMax = (yMax - 1) >> ChunkShift;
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
                    int yStart = Math.Max(cy << ChunkShift, yMin);
                    int yEnd = Math.Min((cy + 1) << ChunkShift, yMax);
                    bool hasWas = was.TryGetChunkIndex(cx, cy, cz, out int wasIdx);
                    bool hasNow = now.TryGetChunkIndex(cx, cy, cz, out int nowIdx);
                    if (!hasWas && !hasNow)
                    {
                        continue;
                    }

                    if (hasWas && hasNow
                        && was._bottom == now._bottom
                        && was._top == now._top
                        && ChunksEqualInRange(was, in was._chunks[wasIdx], now, in now._chunks[nowIdx], cx, cy, cz, xStart, xEnd, yStart, yEnd, zStart, zEnd))
                    {
                        continue;
                    }

                    for (int z = zStart; z < zEnd; z++)
                    {
                        for (int x = xStart; x < xEnd; x++)
                        {
                            for (int y = yStart; y < yEnd; y++)
                            {
                                uint next = now[x, y, z];
                                if (was[x, y, z] != next)
                                {
                                    edits.Add(new VoxelEdit(next == 0 ? VoxelEditKind.Clear : VoxelEditKind.Set, new VoxelAddress(x, y, z), next));
                                }
                            }
                        }
                    }
                }
            }
        }

        return edits;
    }

    private static bool ChunksEqualInRange(
        VoxelField was,
        in VoxelChunk a,
        VoxelField now,
        in VoxelChunk b,
        int cx,
        int cy,
        int cz,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        int zStart,
        int zEnd)
    {
        // Only apply fast whole-chunk equality when both fields cover the inspected range identically.
        if (xStart < was._columns.West || xEnd > was._columns.East || zStart < was._columns.North || zEnd > was._columns.South
            || xStart < now._columns.West || xEnd > now._columns.East || zStart < now._columns.North || zEnd > now._columns.South)
        {
            return false;
        }

        if (a.Kind == ChunkKind.Uniform && b.Kind == ChunkKind.Uniform)
        {
            return a.UniformSlot == b.UniformSlot;
        }

        if (a.Kind == b.Kind)
        {
            switch (a.Kind)
            {
                case ChunkKind.Layers:
                {
                    int y0 = cy << ChunkShift;
                    int ly0 = yStart - y0;
                    int len = yEnd - yStart;
                    return a.Slots.AsSpan(ly0, len).SequenceEqual(b.Slots.AsSpan(ly0, len));
                }
                case ChunkKind.Columns:
                    if (xStart == (cx << ChunkShift) && xEnd == ((cx + 1) << ChunkShift) && zStart == (cz << ChunkShift) && zEnd == ((cz + 1) << ChunkShift))
                    {
                        return a.Slots.AsSpan().SequenceEqual(b.Slots.AsSpan());
                    }

                    break;
                case ChunkKind.Dense16:
                    if (xStart == (cx << ChunkShift) && xEnd == ((cx + 1) << ChunkShift)
                        && yStart == (cy << ChunkShift) && yEnd == ((cy + 1) << ChunkShift)
                        && zStart == (cz << ChunkShift) && zEnd == ((cz + 1) << ChunkShift))
                    {
                        return a.Slots.AsSpan().SequenceEqual(b.Slots.AsSpan());
                    }

                    break;
            }
        }

        return false;
    }

    private void CompactChunkAt(int idx)
    {
        ref VoxelChunk chunk = ref _chunks[idx];
        if (chunk.Kind is ChunkKind.Uniform or ChunkKind.Dense1 or ChunkKind.Dense4 or ChunkKind.Dense8)
        {
            return;
        }

        ChunkCoords(idx, out int cx, out int cy, out int cz);
        ActiveBounds(cx, cy, cz, out int ax0, out int ax1, out int ay0, out int ay1, out int az0, out int az1);

        if (chunk.Kind == ChunkKind.Layers)
        {
            ushort[] layers = chunk.Slots!;
            ushort first = layers[ay0];
            for (int ly = ay0 + 1; ly < ay1; ly++)
            {
                if (layers[ly] != first)
                {
                    return;
                }
            }

            chunk = new VoxelChunk { Kind = ChunkKind.Uniform, UniformSlot = first };
            return;
        }

        if (chunk.Kind == ChunkKind.Columns)
        {
            ushort[] cols = chunk.Slots!;
            ushort first = cols[(az0 << ChunkShift) | ax0];
            for (int lz = az0; lz < az1; lz++)
            {
                int zOff = lz << ChunkShift;
                for (int lx = ax0; lx < ax1; lx++)
                {
                    if (cols[zOff | lx] != first)
                    {
                        return;
                    }
                }
            }

            chunk = new VoxelChunk { Kind = ChunkKind.Uniform, UniformSlot = first };
            return;
        }

        // Dense16: check Uniform -> Layers -> Columns -> Dense1 -> Dense4 -> Dense8.
        ushort[] dense = chunk.Slots!;
        ushort firstSlot = dense[(az0 << 10) | (ay0 << 5) | ax0];
        bool allUniform = true;
        bool allLayers = true;
        Span<ushort> layerVals = stackalloc ushort[ChunkEdge];
        layerVals.Clear();

        for (int ly = ay0; ly < ay1 && allLayers; ly++)
        {
            ushort lv = dense[(az0 << 10) | (ly << 5) | ax0];
            layerVals[ly] = lv;
            if (lv != firstSlot)
            {
                allUniform = false;
            }

            for (int lz = az0; lz < az1 && allLayers; lz++)
            {
                int rowOff = (lz << 10) | (ly << 5);
                for (int lx = ax0; lx < ax1; lx++)
                {
                    if (dense[rowOff | lx] != lv)
                    {
                        allLayers = false;
                        allUniform = false;
                        break;
                    }
                }
            }
        }

        if (allUniform)
        {
            chunk = new VoxelChunk { Kind = ChunkKind.Uniform, UniformSlot = firstSlot };
            return;
        }

        if (allLayers)
        {
            ushort[] layers = new ushort[ChunkEdge];
            layerVals.CopyTo(layers);
            chunk = new VoxelChunk { Kind = ChunkKind.Layers, Slots = layers };
            return;
        }

        bool allColumns = true;
        if (ay1 - ay0 > 1)
        {
            for (int lz = az0; lz < az1 && allColumns; lz++)
            {
                int baseOff = (lz << 10) | (ay0 << 5);
                for (int ly = ay0 + 1; ly < ay1; ly++)
                {
                    int rowOff = (lz << 10) | (ly << 5);
                    if (!dense.AsSpan(rowOff | ax0, ax1 - ax0).SequenceEqual(dense.AsSpan(baseOff | ax0, ax1 - ax0)))
                    {
                        allColumns = false;
                        break;
                    }
                }
            }
        }

        if (allColumns)
        {
            ushort[] cols = new ushort[ChunkLayer];
            int xLen = ax1 - ax0;
            for (int lz = az0; lz < az1; lz++)
            {
                dense.AsSpan((lz << 10) | (ay0 << 5) | ax0, xLen).CopyTo(cols.AsSpan((lz << ChunkShift) | ax0, xLen));
            }

            chunk = new VoxelChunk { Kind = ChunkKind.Columns, Slots = cols };
            return;
        }

        // Count distinct slots across the full 32×32×32 buffer (out-of-bounds entries are already 0).
        // Trim leading and trailing all-air Y layers so floor/roof relief chunks pack only their active Y band.
        int yLo = ay1;
        int yHi = ay0;
        for (int ly = ay0; ly < ay1; ly++)
        {
            bool layerHasSolid = false;
            for (int lz = az0; lz < az1 && !layerHasSolid; lz++)
            {
                int rowOff = (lz << 10) | (ly << 5);
                for (int lx = ax0; lx < ax1; lx++)
                {
                    if (dense[rowOff | lx] != 0)
                    {
                        layerHasSolid = true;
                        break;
                    }
                }
            }

            if (layerHasSolid)
            {
                if (ly < yLo) yLo = ly;
                yHi = ly + 1;
            }
        }

        if (yLo >= yHi)
        {
            chunk = new VoxelChunk { Kind = ChunkKind.Uniform, UniformSlot = 0 };
            return;
        }

        // Count distinct slots across the packed Y band [yLo, yHi) (out-of-bounds XY entries are already 0).
        Span<ushort> palette = stackalloc ushort[256];
        int paletteCount = 1;
        ushort lastVal = dense[yLo << 5];
        palette[0] = lastVal;
        for (int lz = 0; lz < ChunkEdge; lz++)
        {
            int zOff = lz << 10;
            for (int ly = yLo; ly < yHi; ly++)
            {
                int rowOff = zOff | (ly << 5);
                for (int lx = 0; lx < ChunkEdge; lx++)
                {
                    ushort v = dense[rowOff | lx];
                    if (v == lastVal)
                    {
                        continue;
                    }

                    lastVal = v;
                    if (palette[..paletteCount].IndexOf(v) < 0)
                    {
                        if (paletteCount == 256)
                        {
                            return;
                        }

                        palette[paletteCount++] = v;
                    }
                }
            }
        }

        int yCount = yHi - yLo;
        int bandVolume = yCount * ChunkLayer;
        if (paletteCount <= 2)
        {
            ushort[] pal = [palette[0], paletteCount == 2 ? palette[1] : palette[0]];
            ushort s1 = pal[1];
            byte[] bits = new byte[bandVolume / 8];
            int p = 0;
            for (int lz = 0; lz < ChunkEdge; lz++)
            {
                int zOff = lz << 10;
                for (int ly = yLo; ly < yHi; ly++)
                {
                    int rowOff = zOff | (ly << 5);
                    for (int bx = 0; bx < 4; bx++)
                    {
                        int o = rowOff | (bx << 3);
                        byte b = 0;
                        if (dense[o] == s1) b |= 1;
                        if (dense[o + 1] == s1) b |= 2;
                        if (dense[o + 2] == s1) b |= 4;
                        if (dense[o + 3] == s1) b |= 8;
                        if (dense[o + 4] == s1) b |= 16;
                        if (dense[o + 5] == s1) b |= 32;
                        if (dense[o + 6] == s1) b |= 64;
                        if (dense[o + 7] == s1) b |= 128;
                        bits[p++] = b;
                    }
                }
            }

            chunk = new VoxelChunk { Kind = ChunkKind.Dense1, Y0 = (byte)yLo, Y1 = (byte)yHi, Slots = pal, Indices = bits };
            return;
        }

        if (paletteCount <= 16)
        {
            ushort[] pal = new ushort[16];
            palette[..paletteCount].CopyTo(pal);
            ReadOnlySpan<ushort> palSpan = pal.AsSpan(0, paletteCount);
            byte[] nibbles = new byte[bandVolume / 2];
            ushort cachedVal = pal[0];
            int cachedIdx = 0;
            int p = 0;
            for (int lz = 0; lz < ChunkEdge; lz++)
            {
                int zOff = lz << 10;
                for (int ly = yLo; ly < yHi; ly++)
                {
                    int rowOff = zOff | (ly << 5);
                    for (int bx = 0; bx < 16; bx++)
                    {
                        int o = rowOff | (bx << 1);
                        ushort v0 = dense[o];
                        int i0 = v0 == cachedVal ? cachedIdx : (cachedIdx = palSpan.IndexOf(cachedVal = v0));
                        ushort v1 = dense[o + 1];
                        int i1 = v1 == cachedVal ? cachedIdx : (cachedIdx = palSpan.IndexOf(cachedVal = v1));
                        nibbles[p++] = (byte)(i0 | (i1 << 4));
                    }
                }
            }

            chunk = new VoxelChunk { Kind = ChunkKind.Dense4, Y0 = (byte)yLo, Y1 = (byte)yHi, Slots = pal, Indices = nibbles };
            return;
        }

        ushort[] pal8 = new ushort[paletteCount];
        palette[..paletteCount].CopyTo(pal8);
        ReadOnlySpan<ushort> pal8Span = pal8;
        byte[] indices8 = new byte[bandVolume];
        ushort cVal = pal8[0];
        int cIdx = 0;
        int p8 = 0;
        for (int lz = 0; lz < ChunkEdge; lz++)
        {
            int zOff = lz << 10;
            for (int ly = yLo; ly < yHi; ly++)
            {
                int rowOff = zOff | (ly << 5);
                for (int lx = 0; lx < ChunkEdge; lx++)
                {
                    ushort v = dense[rowOff | lx];
                    int pi = v == cVal ? cIdx : (cIdx = pal8Span.IndexOf(cVal = v));
                    indices8[p8++] = (byte)pi;
                }
            }
        }

        chunk = new VoxelChunk { Kind = ChunkKind.Dense8, Y0 = (byte)yLo, Y1 = (byte)yHi, Slots = pal8, Indices = indices8 };
    }

    private static void FillChunkBox(
        ref VoxelChunk chunk,
        int bx0,
        int bx1,
        int by0,
        int by1,
        int bz0,
        int bz1,
        int ax0,
        int ax1,
        int ay0,
        int ay1,
        int az0,
        int az1,
        ushort slot)
    {
        bool fullXY = bx0 == ax0 && bx1 == ax1 && bz0 == az0 && bz1 == az1;
        bool fullY = by0 == ay0 && by1 == ay1;
        if (fullXY && fullY)
        {
            chunk = new VoxelChunk { Kind = ChunkKind.Uniform, UniformSlot = slot };
            return;
        }

        switch (chunk.Kind)
        {
            case ChunkKind.Uniform:
                if (chunk.UniformSlot == slot)
                {
                    return;
                }

                if (fullXY)
                {
                    ushort[] layers = new ushort[ChunkEdge];
                    layers.AsSpan(ay0, ay1 - ay0).Fill(chunk.UniformSlot);
                    layers.AsSpan(by0, by1 - by0).Fill(slot);
                    chunk = new VoxelChunk { Kind = ChunkKind.Layers, Slots = layers };
                    return;
                }

                if (fullY)
                {
                    ushort[] cols = new ushort[ChunkLayer];
                    if (chunk.UniformSlot != 0)
                    {
                        int aLen = ax1 - ax0;
                        for (int lz = az0; lz < az1; lz++)
                        {
                            cols.AsSpan((lz << ChunkShift) | ax0, aLen).Fill(chunk.UniformSlot);
                        }
                    }

                    int bLen = bx1 - bx0;
                    for (int lz = bz0; lz < bz1; lz++)
                    {
                        cols.AsSpan((lz << ChunkShift) | bx0, bLen).Fill(slot);
                    }

                    chunk = new VoxelChunk { Kind = ChunkKind.Columns, Slots = cols };
                    return;
                }

                break;

            case ChunkKind.Layers:
            {
                ushort[] layers = chunk.Slots!;
                if (fullXY)
                {
                    layers.AsSpan(by0, by1 - by0).Fill(slot);
                    return;
                }

                bool already = true;
                for (int ly = by0; ly < by1; ly++)
                {
                    if (layers[ly] != slot)
                    {
                        already = false;
                        break;
                    }
                }

                if (already)
                {
                    return;
                }

                break;
            }

            case ChunkKind.Columns:
            {
                ushort[] cols = chunk.Slots!;
                int bLen = bx1 - bx0;
                if (fullY)
                {
                    for (int lz = bz0; lz < bz1; lz++)
                    {
                        cols.AsSpan((lz << ChunkShift) | bx0, bLen).Fill(slot);
                    }

                    return;
                }

                bool already = true;
                for (int lz = bz0; lz < bz1 && already; lz++)
                {
                    int zOff = lz << ChunkShift;
                    for (int lx = bx0; lx < bx1; lx++)
                    {
                        if (cols[zOff | lx] != slot)
                        {
                            already = false;
                            break;
                        }
                    }
                }

                if (already)
                {
                    return;
                }

                break;
            }
        }

        if (chunk.Kind != ChunkKind.Dense16)
        {
            chunk = new VoxelChunk { Kind = ChunkKind.Dense16, Slots = MaterializeDense16(in chunk, ax0, ax1, ay0, ay1, az0, az1) };
        }

        ushort[] dense = chunk.Slots!;
        int xLen = bx1 - bx0;
        for (int lz = bz0; lz < bz1; lz++)
        {
            int zOff = lz << 10;
            for (int ly = by0; ly < by1; ly++)
            {
                dense.AsSpan(zOff | (ly << 5) | bx0, xLen).Fill(slot);
            }
        }
    }

    private static ushort[] MaterializeDense16(in VoxelChunk chunk, int ax0, int ax1, int ay0, int ay1, int az0, int az1)
    {
        ushort[] dense = new ushort[ChunkVolume];
        switch (chunk.Kind)
        {
            case ChunkKind.Uniform:
                if (chunk.UniformSlot != 0)
                {
                    if (ax0 == 0 && ax1 == ChunkEdge && ay0 == 0 && ay1 == ChunkEdge && az0 == 0 && az1 == ChunkEdge)
                    {
                        dense.AsSpan().Fill(chunk.UniformSlot);
                    }
                    else
                    {
                        int xLen = ax1 - ax0;
                        for (int lz = az0; lz < az1; lz++)
                        {
                            int zOff = lz << 10;
                            for (int ly = ay0; ly < ay1; ly++)
                            {
                                dense.AsSpan(zOff | (ly << 5) | ax0, xLen).Fill(chunk.UniformSlot);
                            }
                        }
                    }
                }

                break;
            case ChunkKind.Layers:
            {
                ushort[] layers = chunk.Slots!;
                int xLen = ax1 - ax0;
                for (int lz = az0; lz < az1; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = ay0; ly < ay1; ly++)
                    {
                        ushort v = layers[ly];
                        if (v != 0)
                        {
                            dense.AsSpan(zOff | (ly << 5) | ax0, xLen).Fill(v);
                        }
                    }
                }

                break;
            }
            case ChunkKind.Columns:
            {
                ushort[] cols = chunk.Slots!;
                int xLen = ax1 - ax0;
                for (int lz = az0; lz < az1; lz++)
                {
                    ReadOnlySpan<ushort> row = cols.AsSpan((lz << ChunkShift) | ax0, xLen);
                    int zOff = lz << 10;
                    for (int ly = ay0; ly < ay1; ly++)
                    {
                        row.CopyTo(dense.AsSpan(zOff | (ly << 5) | ax0, xLen));
                    }
                }

                break;
            }
            case ChunkKind.Dense1:
            {
                ushort s0 = chunk.Slots![0];
                ushort s1 = chunk.Slots![1];
                byte[] bits = chunk.Indices!;
                int y0 = chunk.Y0;
                int y1 = chunk.Y1;
                int p = 0;
                for (int lz = 0; lz < ChunkEdge; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = y0; ly < y1; ly++)
                    {
                        int rowOff = zOff | (ly << 5);
                        for (int bx = 0; bx < 4; bx++)
                        {
                            byte b = bits[p++];
                            int o = rowOff | (bx << 3);
                            dense[o] = (b & 1) != 0 ? s1 : s0;
                            dense[o + 1] = (b & 2) != 0 ? s1 : s0;
                            dense[o + 2] = (b & 4) != 0 ? s1 : s0;
                            dense[o + 3] = (b & 8) != 0 ? s1 : s0;
                            dense[o + 4] = (b & 16) != 0 ? s1 : s0;
                            dense[o + 5] = (b & 32) != 0 ? s1 : s0;
                            dense[o + 6] = (b & 64) != 0 ? s1 : s0;
                            dense[o + 7] = (b & 128) != 0 ? s1 : s0;
                        }
                    }
                }

                break;
            }
            case ChunkKind.Dense4:
            {
                ushort[] pal = chunk.Slots!;
                byte[] nibbles = chunk.Indices!;
                int y0 = chunk.Y0;
                int y1 = chunk.Y1;
                int p = 0;
                for (int lz = 0; lz < ChunkEdge; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = y0; ly < y1; ly++)
                    {
                        int rowOff = zOff | (ly << 5);
                        for (int bx = 0; bx < 16; bx++)
                        {
                            byte b = nibbles[p++];
                            int o = rowOff | (bx << 1);
                            dense[o] = pal[b & 0xF];
                            dense[o + 1] = pal[b >> 4];
                        }
                    }
                }

                break;
            }
            case ChunkKind.Dense8:
            {
                ushort[] pal = chunk.Slots!;
                byte[] indices = chunk.Indices!;
                int y0 = chunk.Y0;
                int y1 = chunk.Y1;
                int p = 0;
                for (int lz = 0; lz < ChunkEdge; lz++)
                {
                    int zOff = lz << 10;
                    for (int ly = y0; ly < y1; ly++)
                    {
                        int rowOff = zOff | (ly << 5);
                        for (int lx = 0; lx < ChunkEdge; lx++)
                        {
                            dense[rowOff | lx] = pal[indices[p++]];
                        }
                    }
                }

                break;
            }
            case ChunkKind.Dense16:
                chunk.Slots!.CopyTo(dense, 0);
                break;
        }

        return dense;
    }

    private static bool WidenChunkToUint(ushort[] dense, Span<uint> into)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ushort> acc = Vector256<ushort>.Zero;
            ref ushort srcRef = ref MemoryMarshal.GetArrayDataReference(dense);
            ref uint dstRef = ref MemoryMarshal.GetReference(into);
            for (; i <= ChunkVolume - Vector256<ushort>.Count; i += Vector256<ushort>.Count)
            {
                Vector256<ushort> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, i));
                acc |= v;
                (Vector256<uint> lo, Vector256<uint> hi) = Vector256.Widen(v);
                lo.StoreUnsafe(ref Unsafe.Add(ref dstRef, i));
                hi.StoreUnsafe(ref Unsafe.Add(ref dstRef, i + Vector256<uint>.Count));
            }

            if (i == ChunkVolume)
            {
                return acc != Vector256<ushort>.Zero;
            }
        }

        uint any = 0;
        for (; i < ChunkVolume; i++)
        {
            uint v = dense[i];
            into[i] = v;
            any |= v;
        }

        return any != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadLocal(in VoxelChunk chunk, int lx, int ly, int lz) => chunk.Kind switch
    {
        ChunkKind.Uniform => chunk.UniformSlot,
        ChunkKind.Layers => chunk.Slots![ly],
        ChunkKind.Columns => chunk.Slots![(lz << ChunkShift) | lx],
        ChunkKind.Dense16 => chunk.Slots![(lz << 10) | (ly << 5) | lx],
        ChunkKind.Dense1 => ReadDense1(in chunk, lx, ly, lz),
        ChunkKind.Dense4 => ReadDense4(in chunk, lx, ly, lz),
        _ => ReadDense8(in chunk, lx, ly, lz),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadDense1(in VoxelChunk chunk, int lx, int ly, int lz)
    {
        int ry = ly - chunk.Y0;
        int yCount = chunk.Y1 - chunk.Y0;
        if ((uint)ry >= (uint)yCount)
        {
            return 0;
        }

        int idx = (((lz * yCount) + ry) << 5) | lx;
        return chunk.Slots![(chunk.Indices![idx >> 3] >> (idx & 7)) & 1];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadDense4(in VoxelChunk chunk, int lx, int ly, int lz)
    {
        int ry = ly - chunk.Y0;
        int yCount = chunk.Y1 - chunk.Y0;
        if ((uint)ry >= (uint)yCount)
        {
            return 0;
        }

        int idx = (((lz * yCount) + ry) << 5) | lx;
        byte b = chunk.Indices![idx >> 1];
        return chunk.Slots![(idx & 1) == 0 ? (b & 0xF) : (b >> 4)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadDense8(in VoxelChunk chunk, int lx, int ly, int lz)
    {
        int ry = ly - chunk.Y0;
        int yCount = chunk.Y1 - chunk.Y0;
        if ((uint)ry >= (uint)yCount)
        {
            return 0;
        }

        int idx = (((lz * yCount) + ry) << 5) | lx;
        return chunk.Slots![chunk.Indices![idx]];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ReadUnchecked(int x, int y, int z)
    {
        ref readonly VoxelChunk chunk = ref _chunks[ChunkIndex(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift)];
        return ReadLocal(in chunk, x & ChunkMask, y & ChunkMask, z & ChunkMask);
    }

    private bool IsChunkUniformSolid(int cx, int cy, int cz)
    {
        if (!TryGetChunkIndex(cx, cy, cz, out int idx))
        {
            return false;
        }

        ref readonly VoxelChunk chunk = ref _chunks[idx];
        return chunk.Kind == ChunkKind.Uniform && chunk.UniformSlot != 0;
    }

    private bool AllNeighborsUniformSolid(int cx, int cy, int cz, int xStart, int xEnd, int yStart, int yEnd, int zStart, int zEnd)
    {
        int x0 = cx << ChunkShift;
        int y0 = cy << ChunkShift;
        int z0 = cz << ChunkShift;
        return (xStart > x0 || IsChunkUniformSolid(cx - 1, cy, cz))
            && (xEnd < x0 + ChunkEdge || IsChunkUniformSolid(cx + 1, cy, cz))
            && (yStart > y0 || IsChunkUniformSolid(cx, cy - 1, cz))
            && (yEnd < y0 + ChunkEdge || IsChunkUniformSolid(cx, cy + 1, cz))
            && (zStart > z0 || IsChunkUniformSolid(cx, cy, cz - 1))
            && (zEnd < z0 + ChunkEdge || IsChunkUniformSolid(cx, cy, cz + 1));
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong RangeMask(int from, int to)
    {
        int count = to - from;
        return count >= 32 ? 0xFFFF_FFFFUL : (((1UL << count) - 1UL) << from);
    }
}
