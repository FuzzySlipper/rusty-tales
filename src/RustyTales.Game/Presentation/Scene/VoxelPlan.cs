using RustyTales.Core.Campaigns;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What an area's voxels are built from: its data, and its map, its doors' jambs and the pieces on its walls as play has
/// them by now. Of two plans of one area it tells which cells must be built anew.
/// </summary>
public sealed class VoxelPlan
{
    private static readonly Facing[] Sides = Enum.GetValues<Facing>();

    private readonly AreaVoxels _voxels;
    private readonly AreaMap _map;
    private readonly AreaMap _authored;
    private readonly bool _sky;
    private readonly bool _forceOpenAll;
    private readonly IReadOnlyDictionary<AreaEdge, string> _jambs;
    private readonly IReadOnlyDictionary<string, string>? _worn;
    private readonly Edge[] _edges;

    /// <param name="voxels">The area's voxel profiles.</param>
    /// <param name="map">The map as the party knows it.</param>
    /// <param name="authored">The map as written.</param>
    /// <param name="sky">Whether there is no ceiling.</param>
    /// <param name="jambs">The surfaces of the jambs that wear one of their own.</param>
    /// <param name="dressing">The pieces on the walls, or null without a kit.</param>
    /// <param name="worn">The surfaces whose outer edges wear to another, with that one.</param>
    public VoxelPlan(
        AreaVoxels voxels,
        AreaMap map,
        AreaMap authored,
        bool sky,
        IReadOnlyDictionary<AreaEdge, string> jambs,
        VoxelDressing? dressing,
        IReadOnlyDictionary<string, string>? worn,
        bool forceOpenAll = false)
    {
        (_voxels, _map, _authored, _sky, _forceOpenAll, _jambs, Dressing, _worn) = (voxels, map, authored, sky, forceOpenAll, jambs, dressing, worn);
        Cells = new AreaBlock(0, 0, map.Width, map.Height);

        // A map can be a view of the game's state, so a plan keeps its edges as they are now.
        _edges = new Edge[Cells.Size * Sides.Length * 2];
        int at = 0;
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                foreach (Facing side in Sides)
                {
                    _edges[at++] = map.EdgeOf(x, y, side);
                    _edges[at++] = authored.EdgeOf(x, y, side);
                }
            }
        }
    }

    public VoxelDressing? Dressing { get; }

    /// <summary>All of the area's cells.</summary>
    public AreaBlock Cells { get; }

    /// <summary>
    /// How many cells round a part must be built with it, so that the part comes out as it does in the whole: a voxel's look
    /// asks its neighbours, and a cut goes through the plain wall behind a recess as deep as the kit cuts.
    /// </summary>
    public int Around => 1 + ((Dressing?.Deepest ?? 0) / _voxels.Resolution);

    /// <summary>The voxels that are shown, all or a part's, as <see cref="VoxelArchitecture.BuildField"/> makes them.</summary>
    public VoxelField Shown(Func<VoxelBlock, uint> slot, AreaBlock part, Dictionary<string, HashSet<(int X, int Y, int Z)>>? placed = null) =>
        VoxelArchitecture.BuildField(_voxels, _map, _authored, _sky, _jambs, slot, Dressing, _worn, placed, part, _forceOpenAll);

    /// <summary>The walls bodies meet, all or a part's: the same without the pieces on them.</summary>
    public VoxelField Walked(AreaBlock part) =>
        VoxelArchitecture.BuildField(_voxels, _map, _authored, _sky, null, _ => VoxelWalked.Slot, part: part, forceOpenAll: _forceOpenAll);

    /// <summary>
    /// The blocks of cells whose voxels may differ from what <paramref name="before"/> gave, or null when the area is laid out
    /// anew or most of it differs.
    /// </summary>
    public IReadOnlyList<AreaBlock>? ChangesSince(VoxelPlan before)
    {
        if (Cells != before.Cells
            || !ReferenceEquals(_voxels, before._voxels)
            || _sky != before._sky
            || _forceOpenAll != before._forceOpenAll
            || (Dressing is null) != (before.Dressing is null)
            || (Dressing is not null && VoxelRelief.Slabs(Dressing) != VoxelRelief.Slabs(before.Dressing!)))
        {
            return null;
        }

        IReadOnlyList<VoxelLaid>? pieces = Dressing is null ? [] : Dressing.ChangesSince(before.Dressing!);
        if (pieces is null)
        {
            return null;
        }

        List<AreaBlock> blocks = [];
        void Add(AreaBlock block)
        {
            // Two blocks that share cells are one, which then may share some with others.
            for (int i = blocks.FindIndex(block.Meets); i >= 0; i = blocks.FindIndex(block.Meets))
            {
                block = block.With(blocks[i]);
                blocks.RemoveAt(i);
            }

            blocks.Add(block);
        }

        // The posts at the ends of an edge stand in the cells about it.
        void AddAbout(int x, int y) => Add(new AreaBlock(x, y, x + 1, y + 1).Grown(1, Cells));

        int perCell = Sides.Length * 2;
        for (int cell = 0; cell < Cells.Size; cell++)
        {
            if (!_edges.AsSpan(cell * perCell, perCell).SequenceEqual(before._edges.AsSpan(cell * perCell, perCell)))
            {
                AddAbout(cell % Cells.East, cell / Cells.East);
            }
        }

        foreach (AreaEdge edge in _jambs.Keys.Union(before._jambs.Keys))
        {
            if (_jambs.GetValueOrDefault(edge) != before._jambs.GetValueOrDefault(edge))
            {
                AddAbout(edge.X, edge.Y);
            }
        }

        int resolution = _voxels.Resolution;
        foreach (VoxelLaid piece in pieces)
        {
            // The voxels beside a piece are open to it.
            AreaBlock columns = VoxelRelief.ColumnsOf(piece, Dressing!.Scale).Grown(1, Cells.Columns(resolution));
            Add(new AreaBlock(
                columns.West / resolution,
                columns.North / resolution,
                ((columns.East - 1) / resolution) + 1,
                ((columns.South - 1) / resolution) + 1));
        }

        return blocks.Sum(block => block.Grown(Around, Cells).Size) < Cells.Size ? blocks : null;
    }
}
