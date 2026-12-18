using System.Text.Json;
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

        return AreaMap.EffectiveEdge(runner.Grid.EdgeFor(_map, from.X, from.Y, facing), facing) != Edge.Open;
    }

    /// <summary>Whether anyone but the party may cross the side <paramref name="facing"/> of (<paramref name="x"/>, <paramref name="y"/>): it is open, or a door that is open or unlocked.</summary>
    public bool CanCross(int x, int y, Facing facing)
    {
        Edge effective = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(_map, x, y, facing), facing);
        if (effective == Edge.Open)
        {
            return true;
        }

        return effective == Edge.Door && !IsDoorLocked(x, y, facing);
    }

    internal bool IsDoorLocked(int x, int y, Facing facing)
    {
        if (!area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            return false;
        }

        AreaEdge canonical = new AreaEdge(x, y, facing).Canonical;
        if (runner.State.OpenedDoors.Contains(runner.State.EdgeKey(area, canonical)))
        {
            return false;
        }

        foreach (JsonElement door in doors.EnumerateArray())
        {
            JsonElement at = door.GetProperty("at");
            Facing doorFacing = Enum.Parse<Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
            if (new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), doorFacing).Canonical == canonical)
            {
                return !door.TryGetProperty("locked", out JsonElement locked) || locked.GetBoolean();
            }
        }

        return false;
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
