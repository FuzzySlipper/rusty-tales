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
    /// writes on an edge (a found secret, an opened passage), the wall stays plain.
    /// </summary>
    public static void Lay(VoxelField field, AreaVoxels voxels, VoxelDressing dressing, AreaMap map, AreaMap authored, Func<VoxelBlock, uint> slot)
    {
        Dictionary<VoxelWall, bool[]> changed = [];
        foreach (VoxelWall wall in dressing.Walls)
        {
            changed[wall] = Changed(wall, map, authored);
            if (wall.Style is not null)
            {
                FillOverWays(field, wall, dressing.Scale, slot(new VoxelBlock(wall.Own)));
            }
        }

        foreach (VoxelLaid laid in dressing.Laid)
        {
            if (laid.Wall is VoxelWall wall)
            {
                LayOnWall(field, voxels, laid, wall, dressing.Scale, changed[wall], slot);
            }
            else
            {
                LayTile(field, laid, dressing.Scale, slot);
            }
        }
    }

    /// <summary>For each cell of a wall, whether its edge is no longer what the area's data wrote.</summary>
    private static bool[] Changed(VoxelWall wall, AreaMap map, AreaMap authored)
    {
        bool[] changed = new bool[wall.Cells];
        for (int i = 0; i < changed.Length; i++)
        {
            (int x, int y) = wall.CellOf(i);
            Edge now = map.EdgeOf(x, y, wall.Side);
            Edge written = authored.EdgeOf(x, y, wall.Side);
            changed[i] = now != written && !(written == Edge.Door && now == Edge.Open);
        }

        return changed;
    }

    /// <summary>Brings the wall over its ways forward to the face of the wall beside them, so that both are one.</summary>
    private static void FillOverWays(VoxelField field, VoxelWall wall, int scale, uint slot)
    {
        foreach (VoxelWay way in wall.Ways)
        {
            for (int column = way.From * scale; column < Math.Min(way.To, wall.Length) * scale; column++)
            {
                for (int n = -1; ; n--)
                {
                    (int x, int y, int z) = wall.Face.At(column, way.Head * scale, n);
                    if (field[x, y, z] != 0 || !field.Contains(x, y, z) || n < -scale * 8)
                    {
                        break;
                    }

                    field.Fill(x, z, y, y + ((wall.Height - way.Head) * scale), slot);
                }
            }
        }
    }

    private static void LayOnWall(VoxelField field, AreaVoxels voxels, VoxelLaid laid, VoxelWall wall, int scale, bool[] changed, Func<VoxelBlock, uint> slot)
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
                if (laid.StopsAtWays && WayAt(wall, column) is VoxelWay way && low < way.Head)
                {
                    // Over the way it goes on. Beside it, it ends round the way's corners.
                    int split = Math.Min(high, way.Head);
                    if (split < high)
                    {
                        LayRows(split, high, source, past);
                    }

                    int left = way.From > 0 ? column - way.From + 1 : int.MaxValue;
                    int right = way.To < wall.Length ? way.To - column : int.MaxValue;
                    if (Math.Min(left, right) <= piece.Proud)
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
                for (int up = low; up < high; up++)
                {
                    foreach (VoxelPieceLayer layer in piece.At(across, up - laid.Low, laid.Width, laid.Height))
                    {
                        if (past > 0 && layer.To < past)
                        {
                            continue;
                        }

                        uint fill = layer.Material is string material ? slot(new VoxelBlock(laid.Surface(material))) : 0;
                        int deepest = past > 0 ? 0 : -(wall.Backing[cell] / scale) - (fill == 0 ? 0 : 1);
                        for (int n = Math.Max(layer.From, deepest); n < layer.To; n++)
                        {
                            Set(field, laid.Face, column, up, n, scale, fill);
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
    private static void LayTile(VoxelField field, VoxelLaid laid, int scale, Func<VoxelBlock, uint> slot)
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
                    uint fill = layer.Material is string material ? slot(new VoxelBlock(laid.Surface(material))) : 0;
                    for (int n = layer.From; n < layer.To; n++)
                    {
                        Set(field, laid.Face, column, row, n, scale, fill);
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

    /// <summary>Sets one voxel of the kit, which is <paramref name="scale"/> of the area's a side.</summary>
    private static void Set(VoxelField field, VoxelFace face, int right, int up, int outward, int scale, uint slot)
    {
        for (int n = outward * scale; n < (outward + 1) * scale; n++)
        {
            for (int v = up * scale; v < (up + 1) * scale; v++)
            {
                for (int u = right * scale; u < (right + 1) * scale; u++)
                {
                    (int x, int y, int z) = face.At(u, v, n);
                    field[x, y, z] = slot;
                }
            }
        }
    }

    /// <summary>
    /// Wears the edges that stand out, here and there: a voxel open on two sides that meet takes the slot its own wears to.
    /// </summary>
    public static void Wear(VoxelField field, IReadOnlyDictionary<ushort, ushort> worn)
    {
        const float Swell = 0.13f;
        ushort[] to = new ushort[ushort.MaxValue + 1];
        foreach ((ushort from, ushort into) in worn)
        {
            to[from] = into;
        }

        // What a worn voxel becomes never wears again, so the order of the columns doesn't matter.
        Parallel.For(1, field.Depth - 1, z =>
        {
            for (int x = 1; x < field.Width - 1; x++)
            {
                Span<ushort> here = field.Write(x, z);
                ReadOnlySpan<ushort> west = field.Column(x - 1, z);
                ReadOnlySpan<ushort> east = field.Column(x + 1, z);
                ReadOnlySpan<ushort> north = field.Column(x, z - 1);
                ReadOnlySpan<ushort> south = field.Column(x, z + 1);
                for (int y = 1; y < here.Length - 1; y++)
                {
                    if (to[here[y]] == 0)
                    {
                        continue;
                    }

                    int ways = (west[y] == 0 || east[y] == 0 ? 1 : 0) + (here[y - 1] == 0 || here[y + 1] == 0 ? 1 : 0) + (north[y] == 0 || south[y] == 0 ? 1 : 0);
                    if (ways >= 2 && Chance(x, y, z) < (Swells(x * Swell, y * Swell, z * Swell) - 0.45f) * 2.2f)
                    {
                        here[y] = to[here[y]];
                    }
                }
            }
        });
    }

    /// <summary>A number from 0 to 1 that belongs to a place.</summary>
    private static float Chance(int x, int y, int z)
    {
        uint h = unchecked(((uint)x * 0x9E3779B1u) ^ ((uint)y * 0x85EBCA77u) ^ ((uint)z * 0xC2B2AE3Du));
        h = unchecked((h ^ (h >> 15)) * 0x2C1B3C6Du);
        h = unchecked((h ^ (h >> 12)) * 0x297A2D39u);
        return ((h ^ (h >> 15)) >> 8) / 16777216f;
    }

    /// <summary>The same, changing smoothly from one place to the next.</summary>
    private static float Swells(float x, float y, float z)
    {
        (int x0, int y0, int z0) = ((int)MathF.Floor(x), (int)MathF.Floor(y), (int)MathF.Floor(z));
        (float u, float v, float w) = (Ease(x - x0), Ease(y - y0), Ease(z - z0));
        return float.Lerp(
            float.Lerp(float.Lerp(Chance(x0, y0, z0), Chance(x0 + 1, y0, z0), u), float.Lerp(Chance(x0, y0 + 1, z0), Chance(x0 + 1, y0 + 1, z0), u), v),
            float.Lerp(float.Lerp(Chance(x0, y0, z0 + 1), Chance(x0 + 1, y0, z0 + 1), u), float.Lerp(Chance(x0, y0 + 1, z0 + 1), Chance(x0 + 1, y0 + 1, z0 + 1), u), v),
            w);

        static float Ease(float t) => t * t * (3 - (2 * t));
    }
}
