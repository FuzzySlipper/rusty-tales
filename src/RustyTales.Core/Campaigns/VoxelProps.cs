using System.Runtime.InteropServices;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// The light of a voxel prop, by a name of its own in its area: the point it shines from in the area's voxels, the way it
/// shines (x east, y up, z south), all of the prop's voxels, and those that turn into something else once it is out, with
/// the surface each shows then.
/// </summary>
public sealed record VoxelPropLamp(
    string Id,
    VoxelPieceLight Light,
    (double X, double Y, double Z) From,
    (double X, double Y, double Z) Aim,
    IReadOnlyList<(int X, int Y, int Z)> Places,
    IReadOnlyList<((int X, int Y, int Z) At, string Surface)> Spent);

/// <summary>Where the voxels of an area's props stand, and the lamps among them. It depends only on the area's data.</summary>
public static class VoxelProps
{
    /// <summary>Hands over the columns (x, z, from, to) of a prop's box, each voxel by where its middle is.</summary>
    public static void Lay(AreaVoxels voxels, VoxelProp prop, VoxelPropBox box, Action<int, int, int, int> column)
    {
        int r = voxels.Resolution;
        VoxelProfile cell = voxels.At(prop.X, prop.Y);
        (double ax, double ay) = Turned(prop, box.MinX, box.MinY);
        (double bx, double by) = Turned(prop, box.MaxX, box.MaxY);
        int left = First(prop.X + 0.5 + Math.Min(ax, bx), r);
        int right = First(prop.X + 0.5 + Math.Max(ax, bx), r);
        int near = First(prop.Y + 0.5 + Math.Min(ay, by), r);
        int far = First(prop.Y + 0.5 + Math.Max(ay, by), r);
        (int low, int high) = prop.Hangs
            ? (cell.Ceiling - First(box.MaxZ, r), cell.Ceiling - First(box.MinZ, r))
            : (cell.Floor + First(box.MinZ, r), cell.Floor + First(box.MaxZ, r));
        for (int z = near; z < far; z++)
        {
            for (int x = left; x < right; x++)
            {
                column(x, z, low, high);
            }
        }

        static int First(double at, int resolution) => (int)Math.Ceiling((at * resolution) - 0.5);
    }

    /// <summary>A prop's own voxels once its boxes are laid, without the walls that share its cell, and the surface of each.</summary>
    public static Dictionary<(int X, int Y, int Z), string> PlacesOf(AreaVoxels voxels, VoxelProp prop)
    {
        Dictionary<(int X, int Y, int Z), string> places = [];
        foreach (VoxelPropBox box in prop.Boxes)
        {
            Lay(voxels, prop, box, (x, z, low, high) =>
            {
                for (int y = low; y < high; y++)
                {
                    if (box.Surface is null)
                    {
                        places.Remove((x, y, z));
                    }
                    else
                    {
                        places[(x, y, z)] = box.Surface;
                    }
                }
            });
        }

        return places;
    }

    /// <summary>The lamps of an area's props, in the props' order.</summary>
    internal static List<VoxelPropLamp> LampsOf(AreaVoxels voxels)
    {
        List<VoxelPropLamp> lamps = [];
        Dictionary<string, int> named = new(StringComparer.Ordinal);
        double r = voxels.Resolution;
        foreach (VoxelProp prop in voxels.Props)
        {
            if (prop.Light is not VoxelPropLight shines)
            {
                continue;
            }

            string name = $"{prop.Shape}:{prop.X},{prop.Y}";
            int nth = ++CollectionsMarshal.GetValueRefOrAddDefault(named, name, out _);
            VoxelProfile cell = voxels.At(prop.X, prop.Y);
            (double east, double south) = Turned(prop, shines.East, shines.South);
            double height = prop.Hangs ? cell.Ceiling - (shines.Up * r) : cell.Floor + (shines.Up * r);
            (double aimEast, double aimSouth, double aimUp) = shines.Light.Beam.Aim is { } aim ? (aim.X, aim.Y, aim.Z) : (0, 0, -1);
            (aimEast, aimSouth) = Turned(prop, aimEast, aimSouth);
            Dictionary<(int X, int Y, int Z), string> places = PlacesOf(voxels, prop);
            lamps.Add(new VoxelPropLamp(
                nth == 1 ? name : $"{name}:{nth}",
                shines.Light,
                ((prop.X + 0.5 + east) * r, height, (prop.Y + 0.5 + south) * r),
                (aimEast, aimUp, aimSouth),
                [.. places.Keys],
                [.. places.Where(place => shines.Light.Spent.ContainsKey(place.Value)).Select(place => (place.Key, shines.Light.Spent[place.Value]))]));
        }

        return lamps;
    }

    /// <summary>A place or a way of a prop's shape, turned as the prop is.</summary>
    private static (double East, double South) Turned(VoxelProp prop, double east, double south) => prop.Turn switch
    {
        1 => (-south, east),
        2 => (-east, -south),
        3 => (south, -east),
        _ => (east, south),
    };
}
