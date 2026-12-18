using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Kernel.Grids;

namespace RustyTales.Core.Domains;

/// <summary>
/// The grid actors, bodies and sight move over in <paramref name="area"/>, as
/// it is now: its map edges with found secrets and opened doors, a locked
/// door closed to anyone but the party, and the cells that block sight.
/// </summary>
internal sealed class AreaGrid(CampaignRunner runner, Definition area) : IGridTopology
{
    private readonly AreaMap _map = runner.Grid.Map(area);

    private readonly ResolvedTilemap? _tilemap = runner.Rules.AreaTilemaps.GetValueOrDefault(area);

    // A hybrid area (ASCII map over a tilemap) keeps the tilemap's one-way and passable_from cells apart from
    // its edges, as party movement does; a tilemap-only area's synthesized edges already carry them.
    private readonly bool _hybrid = area.Json.TryGetProperty("map", out _) && runner.Rules.AreaTilemaps.ContainsKey(area);

    public Definition Area => area;

    public int Width => _map.Width;

    public int Height => _map.Height;

    public bool AllowsDiagonal => false;

    public bool Contains(GridCell cell) => _map.Contains(cell);

    public CellTraits TraitsAt(GridCell cell)
    {
        if (!_map.Contains(cell))
        {
            return new CellTraits(Passable: false, MoveCost: 1, BlocksSight: true, IsDoor: false);
        }

        bool blocksSight = runner.Lighting.DoesCellBlockSight(area, _tilemap, cell.X, cell.Y);
        return new CellTraits(Passable: true, MoveCost: 1, BlocksSight: blocksSight, IsDoor: false);
    }

    public bool CanStep(GridCell from, GridCell to) =>
        _map.Contains(from) && _map.Contains(to) && FacingOf(from, to) is Facing facing && CanCross(from.X, from.Y, facing);

    public bool BlocksSightBetween(GridCell from, GridCell to)
    {
        if (!_map.Contains(from) || !_map.Contains(to) || FacingOf(from, to) is not Facing facing)
        {
            return true;
        }

        return AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, _map, from.X, from.Y, facing), facing) != Edge.Open;
    }

    /// <summary>
    /// Whether anyone but the party may cross the side <paramref name="facing"/> of (<paramref name="x"/>, <paramref name="y"/>)
    /// out of that cell: it is open, or a door that is open or unlocked, and in a hybrid area the step leaves and
    /// enters its cells the way their one-way rules allow.
    /// </summary>
    public bool CanCross(int x, int y, Facing facing)
    {
        if (_hybrid && !AllowsDirectionalStep(x, y, facing))
        {
            return false;
        }

        Edge effective = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, _map, x, y, facing), facing);
        if (effective == Edge.Open)
        {
            return true;
        }

        return effective == Edge.Door && !IsDoorLocked(x, y, facing);
    }

    private bool AllowsDirectionalStep(int x, int y, Facing facing)
    {
        if (!_tilemap!.AllowsExit(x, y, facing))
        {
            return false;
        }

        (int nx, int ny) = _map.StepFrom(x, y, facing);
        return !_map.Contains(nx, ny) || _tilemap.AllowsEntry(nx, ny, facing);
    }

    /// <summary>Whether the door on that side is locked now, as the door owner has it (an opened door never is; set_lock changes count).</summary>
    internal bool IsDoorLocked(int x, int y, Facing facing)
    {
        AreaEdge canonical = new AreaEdge(x, y, facing).Canonical;
        if (runner.State.OpenedDoors.Contains(runner.State.EdgeKey(area, canonical)))
        {
            return false;
        }

        return runner.Doors.DescribeEdge(area, canonical).Locked;
    }

    private static Facing? FacingOf(GridCell from, GridCell to) => (to.X - from.X, to.Y - from.Y) switch
    {
        (0, -1) => Facing.North,
        (1, 0) => Facing.East,
        (0, 1) => Facing.South,
        (-1, 0) => Facing.West,
        _ => null,
    };
}
