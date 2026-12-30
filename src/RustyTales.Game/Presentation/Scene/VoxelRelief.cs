using RustyTales.Core.Campaigns;

namespace RustyTales.Presentation.Scene;

/// <summary>Cuts and stacks the pieces a <see cref="VoxelDressing"/> laid into an area's plain voxels.</summary>
public static class VoxelRelief
{
    /// <summary>How many voxels the floor slab must reach under the area's base, and the ceiling above its highest, for what is cut into them.</summary>
    public static (int Under, int Over) Slabs(VoxelDressing dressing)
    {
        int under = 0;
        int over = 0;
        foreach (VoxelLaid laid in dressing.Laid)
        {
            if (laid.Wall is null)
            {
                int deep = laid.Piece.Deep * dressing.Scale;
                (under, over) = laid.Face.Out.Y > 0 ? (Math.Max(under, deep), over) : (under, Math.Max(over, deep));
            }
        }

        return (under, over);
    }

    /// <summary>
    /// Lays the pieces into <paramref name="field"/>. Where the party's map no longer has what <paramref name="authored"/>
    /// writes on an edge (a found secret, an opened passage), the wall stays plain. <paramref name="placed"/> takes where the
    /// voxels of each piece placed by hand stand, by its id. Pieces that the field of a part has none of are passed over.
    /// </summary>
    public static void Lay(
        VoxelField field,
        AreaVoxels voxels,
        VoxelDressing dressing,
        AreaMap map,
        AreaMap authored,
        Func<VoxelBlock, uint> slot,
        Dictionary<string, HashSet<(int X, int Y, int Z)>>? placed = null)
    {
        Dictionary<VoxelWall, bool[]> changed = [];
        foreach (VoxelWall wall in dressing.Walls)
        {
            changed[wall] = Changed(wall, map, authored);
            if (wall.Style is not null)
            {
                FillOverWays(field, wall, dressing.Scale, voxels.WallThickness, slot(new VoxelBlock(wall.Own)));
            }
        }

        int scale = dressing.Scale;
        int cx0Base = field.ChunkWest;
        int cxCount = field.ChunkEast - cx0Base;
        int cz0Base = field.ChunkNorth;
        int czCount = field.ChunkSouth - cz0Base;
        if (cxCount <= 0 || czCount <= 0)
        {
            return;
        }

        // Schedule laid pieces into chunk-XZ-disjoint waves while preserving exact sequential order
        // whenever two pieces can touch a shared 32×32 chunk column (or share a placed piece id).
        int[] chunkWave = new int[cxCount * czCount];
        Dictionary<string, int>? idWave = placed is not null ? new(StringComparer.Ordinal) : null;
        List<List<(VoxelLaid Laid, Dictionary<string, uint> Fills, HashSet<(int X, int Y, int Z)>? Own)>> waves = [];
        foreach (VoxelLaid laid in dressing.Laid)
        {
            if (!ColumnsOf(laid, scale).Meets(field.Columns))
            {
                continue;
            }

            Dictionary<string, uint> fills = Fills(laid, slot);
            HashSet<(int X, int Y, int Z)>? own = null;
            if (laid.Wall is not null && laid.Id is string id && placed is not null)
            {
                placed[id] = own = [];
            }

            int clears = laid.Wall is not null && laid.Id is not null ? dressing.Proudest : 0;
            AreaBlock writeCols = WrittenColumnsOf(laid, scale, clears);
            int bx0 = Math.Max(writeCols.West, field.Columns.West);
            int bx1 = Math.Min(writeCols.East, field.Columns.East);
            int bz0 = Math.Max(writeCols.North, field.Columns.North);
            int bz1 = Math.Min(writeCols.South, field.Columns.South);
            if (bx0 >= bx1 || bz0 >= bz1)
            {
                continue;
            }

            int cxMin = bx0 >> VoxelField.ChunkShift;
            int cxMax = (bx1 - 1) >> VoxelField.ChunkShift;
            int czMin = bz0 >> VoxelField.ChunkShift;
            int czMax = (bz1 - 1) >> VoxelField.ChunkShift;
            int wave = 0;
            for (int cz = czMin; cz <= czMax; cz++)
            {
                int row = (cz - cz0Base) * cxCount;
                for (int cx = cxMin; cx <= cxMax; cx++)
                {
                    int w = chunkWave[row + (cx - cx0Base)];
                    if (w > wave)
                    {
                        wave = w;
                    }
                }
            }

            if (own is not null && idWave is not null && idWave.TryGetValue(laid.Id!, out int iw) && iw > wave)
            {
                wave = iw;
            }

            while (waves.Count <= wave)
            {
                waves.Add([]);
            }

            waves[wave].Add((laid, fills, own));
            int nextWave = wave + 1;
            for (int cz = czMin; cz <= czMax; cz++)
            {
                int row = (cz - cz0Base) * cxCount;
                for (int cx = cxMin; cx <= cxMax; cx++)
                {
                    chunkWave[row + (cx - cx0Base)] = nextWave;
                }
            }

            if (own is not null && idWave is not null)
            {
                idWave[laid.Id!] = nextWave;
            }
        }

        foreach (List<(VoxelLaid Laid, Dictionary<string, uint> Fills, HashSet<(int X, int Y, int Z)>? Own)> wave in waves)
        {
            if (wave.Count == 1)
            {
                ApplyLaid(wave[0]);
            }
            else
            {
                Parallel.For(0, wave.Count, i => ApplyLaid(wave[i]));
            }
        }

        void ApplyLaid((VoxelLaid Laid, Dictionary<string, uint> Fills, HashSet<(int X, int Y, int Z)>? Own) job)
        {
            if (job.Laid.Wall is VoxelWall wall)
            {
                LayOnWall(field, voxels, job.Laid, wall, scale, job.Laid.Id is null ? 0 : dressing.Proudest, changed[wall], job.Fills, job.Own);
            }
            else
            {
                LayTile(field, job.Laid, scale, job.Fills);
            }
        }
    }

    private static AreaBlock WrittenColumnsOf(VoxelLaid laid, int scale, int clears)
    {
        int past = laid.Piece.Proud;
        int outMax = Math.Max(past, clears);
        (int ax, _, int az) = laid.Face.At((laid.Left - past) * scale, laid.Low * scale, -laid.Piece.Deep * scale);
        (int bx, _, int bz) = laid.Face.At((laid.Left + laid.Width + past) * scale, (laid.Low + laid.Height) * scale, outMax * scale);
        return new AreaBlock(Math.Min(ax, bx), Math.Min(az, bz), Math.Max(ax, bx) + 1, Math.Max(az, bz) + 1);
    }

    /// <summary>The columns of voxels a laid piece may change, with what goes on round the end of its wall.</summary>
    public static AreaBlock ColumnsOf(VoxelLaid laid, int scale)
    {
        int past = laid.Piece.Proud;
        (int ax, _, int az) = laid.Face.At((laid.Left - past) * scale, laid.Low * scale, -laid.Piece.Deep * scale);
        (int bx, _, int bz) = laid.Face.At((laid.Left + laid.Width + past) * scale, (laid.Low + laid.Height) * scale, past * scale);
        return new AreaBlock(Math.Min(ax, bx), Math.Min(az, bz), Math.Max(ax, bx) + 1, Math.Max(az, bz) + 1);
    }

    /// <summary>The slot of everything a piece is made of where it lies.</summary>
    private static Dictionary<string, uint> Fills(VoxelLaid laid, Func<VoxelBlock, uint> slot) =>
        laid.Piece.Materials.ToDictionary(material => material, material => slot(new VoxelBlock(laid.Surface(material))), StringComparer.Ordinal);

    /// <summary>For each cell of a wall, whether its edge is no longer what the area's data wrote.</summary>
    private static bool[] Changed(VoxelWall wall, AreaMap map, AreaMap authored)
    {
        bool[] changed = new bool[wall.Cells];
        for (int i = 0; i < changed.Length; i++)
        {
            (int x, int y) = wall.CellOf(i);
            changed[i] = VoxelDressing.IsChanged(map, authored, x, y, wall.Side);
        }

        return changed;
    }

    /// <summary>Brings the wall over its ways forward to the face of the wall beside them, so that both are one.</summary>
    private static void FillOverWays(VoxelField field, VoxelWall wall, int scale, int thickness, uint slot)
    {
        foreach (VoxelWay way in wall.Ways)
        {
            for (int column = way.From * scale; column < Math.Min(way.To, wall.Length) * scale; column++)
            {
                for (int n = -1; n >= -thickness; n--)
                {
                    (int x, int y, int z) = wall.Face.At(column, way.Head * scale, n);
                    if (field[x, y, z] != 0 || !field.Contains(x, y, z))
                    {
                        break;
                    }

                    field.Fill(x, z, y, y + ((wall.Height - way.Head) * scale), slot);
                }
            }
        }
    }

    /// <summary>Lays a piece on its wall, and takes away whatever stands within <paramref name="clears"/> of the wall where it goes.</summary>
    private static void LayOnWall(
        VoxelField field,
        AreaVoxels voxels,
        VoxelLaid laid,
        VoxelWall wall,
        int scale,
        int clears,
        bool[] changed,
        Dictionary<string, uint> fills,
        HashSet<(int X, int Y, int Z)>? own)
    {
        VoxelPiece piece = laid.Piece;
        int from = laid.Left - (laid.TurnsLeft ? piece.Proud : 0);
        int to = laid.Left + laid.Width + (laid.TurnsRight ? piece.Proud : 0);
        for (int column = from; column < to; column++)
        {
            int cell = wall.CellAt(Math.Clamp(column, 0, wall.Length - 1), scale, voxels.Resolution);
            if (changed[cell])
            {
                continue;
            }

            int inside = Math.Clamp(column, laid.Left, laid.Left + laid.Width - 1);
            LayColumn(laid.Low, laid.Low + laid.Height, inside, Math.Abs(column - inside));

            void LayColumn(int low, int high, int source, int past)
            {
                if (laid.StopsAtWays && WayAt(wall, past > 0 ? source : column) is VoxelWay way && low < way.Head)
                {
                    // Over the way it goes on. Beside a door it ends; beside an open way it goes round the corner.
                    int split = Math.Min(high, way.Head);
                    if (split < high)
                    {
                        LayRows(split, high, source, past);
                    }

                    int left = way.From > 0 ? column - way.From + 1 : int.MaxValue;
                    int right = way.To < wall.Length ? way.To - column : int.MaxValue;
                    if (!way.IsDoor && past == 0 && Math.Min(left, right) <= piece.Proud)
                    {
                        LayRows(low, split, left <= right ? way.From - 1 : way.To, Math.Min(left, right));
                    }

                    return;
                }

                LayRows(low, high, source, past);
            }

            // Lays the rows of the source column. Past an end, only what stands out far enough to reach there: it goes round the corner.
            void LayRows(int low, int high, int source, int past)
            {
                int across = laid.Mirrored ? laid.Width - 1 - (source - laid.Left) : source - laid.Left;
                for (int up = Math.Max(low, wall.Footing[cell] / scale); up < high; up++)
                {
                    ReadOnlySpan<VoxelPieceLayer> layers = piece.At(across, up - laid.Low, laid.Width, laid.Height);
                    if (clears > 0 && layers.Length > 0)
                    {
                        SetRun(field, laid.Face, column, up, 0, clears, scale, 0);
                    }

                    foreach (VoxelPieceLayer layer in layers)
                    {
                        if (past > 0 && layer.To < past)
                        {
                            continue;
                        }

                        uint fill = layer.Material is string material ? fills[material] : 0;
                        int deepest = past > 0 ? 0 : -(wall.Backing[cell] / scale) - (fill == 0 ? 0 : 1);
                        int nFrom = Math.Max(layer.From, deepest);
                        if (nFrom < layer.To)
                        {
                            SetRun(field, laid.Face, column, up, nFrom, layer.To, scale, fill, own);
                        }
                    }
                }
            }
        }
    }

    private static VoxelWay? WayAt(VoxelWall wall, int column)
    {
        foreach (VoxelWay way in wall.Ways)
        {
            if (column >= way.From && column < way.To)
            {
                return way;
            }
        }

        return null;
    }

    /// <summary>Lays a tile where its cell's floor or ceiling is bare: not under a wall, a post or a pillar.</summary>
    private static void LayTile(VoxelField field, VoxelLaid laid, int scale, Dictionary<string, uint> fills)
    {
        for (int row = 0; row < laid.Height; row++)
        {
            for (int column = 0; column < laid.Width; column++)
            {
                ReadOnlySpan<VoxelPieceLayer> layers = laid.Piece.At(column, row, laid.Width, laid.Height);
                if (layers.Length == 0 || !IsBare(field, laid.Face, column, row, scale))
                {
                    continue;
                }

                foreach (VoxelPieceLayer layer in layers)
                {
                    uint fill = layer.Material is string material ? fills[material] : 0;
                    if (layer.From < layer.To)
                    {
                        SetRun(field, laid.Face, column, row, layer.From, layer.To, scale, fill);
                    }
                }
            }
        }
    }

    private static bool IsBare(VoxelField field, VoxelFace face, int column, int row, int scale)
    {
        (int x, int y, int z) = face.At(column * scale, row * scale, 0);
        (int bx, int by, int bz) = face.At(column * scale, row * scale, -1);
        return field[x, y, z] == 0 && field[bx, by, bz] != 0;
    }

    /// <summary>Sets an outward run <c>[from, to)</c> of kit voxels, taking the direct single-voxel fast path when <c>scale == 1</c>.</summary>
    private static void SetRun(VoxelField field, VoxelFace face, int right, int up, int from, int to, int scale, uint slot, HashSet<(int X, int Y, int Z)>? own = null)
    {
        if (own is null)
        {
            if (scale == 1 && to == from + 1)
            {
                (int x, int y, int z) = face.At(right, up, from);
                field[x, y, z] = slot;
                return;
            }

            (int ax, int ay, int az) = face.At(right * scale, up * scale, from * scale);
            (int bx, int by, int bz) = face.At(((right + 1) * scale) - 1, ((up + 1) * scale) - 1, (to * scale) - 1);
            field.FillBox(
                Math.Min(ax, bx),
                Math.Max(ax, bx) + 1,
                Math.Min(ay, by),
                Math.Max(ay, by) + 1,
                Math.Min(az, bz),
                Math.Max(az, bz) + 1,
                slot);
            return;
        }

        for (int n = from * scale; n < to * scale; n++)
        {
            for (int v = up * scale; v < (up + 1) * scale; v++)
            {
                for (int u = right * scale; u < (right + 1) * scale; u++)
                {
                    (int x, int y, int z) = face.At(u, v, n);
                    field[x, y, z] = slot;
                    if (slot == 0)
                    {
                        own.Remove((x, y, z));
                    }
                    else
                    {
                        own.Add((x, y, z));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Wears the edges that stand out, here and there: a voxel open on two sides that meet takes the slot its own wears to.
    /// </summary>
    public static void Wear(VoxelField field, IReadOnlyDictionary<ushort, ushort> worn)
    {
        const float Share = 0.23f;
        VoxelPatches patches = new(Share);
        ushort[] to = new ushort[ushort.MaxValue + 1];
        foreach ((ushort from, ushort into) in worn)
        {
            to[from] = into;
        }

        field.ApplyWear(to, patches);
    }
}
