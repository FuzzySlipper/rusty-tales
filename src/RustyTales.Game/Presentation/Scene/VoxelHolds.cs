using RustyTales.Core.Campaigns;

namespace RustyTales.Presentation.Scene;

/// <summary>What never breaks in a breakable area: its floor, what is at or over its ceiling, and its outermost cells.</summary>
internal sealed class VoxelHolds
{
    private readonly int _resolution;
    private readonly int[,] _floor;
    private readonly int[,] _ceiling;

    public VoxelHolds(AreaVoxels voxels)
    {
        _resolution = voxels.Resolution;
        _floor = new int[voxels.Width, voxels.Height];
        _ceiling = new int[voxels.Width, voxels.Height];
        for (int y = 0; y < voxels.Height; y++)
        {
            for (int x = 0; x < voxels.Width; x++)
            {
                VoxelProfile cell = voxels.At(x, y);
                bool outer = x == 0 || y == 0 || x == voxels.Width - 1 || y == voxels.Height - 1;
                if (outer)
                {
                    _floor[x, y] = int.MaxValue;
                    _ceiling[x, y] = int.MaxValue;
                    continue;
                }

                _floor[x, y] = cell.Floor;
                int lowest = cell.Shape == VoxelShape.Solid ? int.MaxValue : cell.Ceiling;
                if (cell.Shape == VoxelShape.Solid)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            VoxelProfile beside = voxels.At(x + dx, y + dy);
                            if (beside.Shape != VoxelShape.Solid)
                            {
                                lowest = Math.Min(lowest, beside.Ceiling);
                            }
                        }
                    }
                }

                _ceiling[x, y] = lowest == int.MaxValue ? cell.Ceiling : lowest;
            }
        }
    }

    /// <summary>The layer up to which the floor holds in the column at (x, z).</summary>
    public int FloorAt(int x, int z) => _floor[x / _resolution, z / _resolution];

    /// <summary>The layer from which the ceiling holds in the column at (x, z).</summary>
    public int CeilingAt(int x, int z) => _ceiling[x / _resolution, z / _resolution];

    /// <summary>Whether a voxel never breaks.</summary>
    public bool Stays(int x, int y, int z) => y < FloorAt(x, z) || y >= CeilingAt(x, z);
}
