using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What one voxel is made of: the surface its sides wear, and the surfaces
/// on its top and bottom when they differ (a floor's top, a ceiling's
/// underside). Each distinct block is one voxel material slot.
/// </summary>
public readonly record struct VoxelBlock(string Sides, string? Top = null, string? Bottom = null);

/// <summary>One logical <c>area.map</c> doorway in a voxel area, rendered as a dedicated 3D slab mesh (#11874).</summary>
public readonly record struct VoxelDoorSpec(
    AreaEdge Edge,
    string EdgeKey,
    string? DoorId,
    float HingeX,
    float HingeY,
    float HingeZ,
    float Width,
    float Height,
    float Thickness,
    bool RunsAlongX,
    bool IsOpen);

/// <summary>
/// Builds an area's voxels from its map and its voxel profiles. Voxel
/// (x, y, z) is the cube [x, x + 1] / resolution cells east, [y, y + 1] up
/// and [z, z + 1] south; cell (cx, cy) spans x in [cx, cx + 1] * resolution
/// and z likewise. It is plain C#, so it is checked without the Engine.
/// </summary>
public static class VoxelArchitecture
{
    /// <summary>
    /// The voxels of <paramref name="voxels"/> over <paramref name="map"/>,
    /// the map as the party knows it (found secrets are doors, opened doors
    /// and found illusions are open). <paramref name="authored"/> is the map
    /// as written, so an opened door stands as an arch. Under a sky there is
    /// no ceiling and walls stop at the ceiling height.
    /// </summary>
    public static Dictionary<(int X, int Y, int Z), VoxelBlock> Build(AreaVoxels voxels, AreaMap map, AreaMap authored, bool sky)
    {
        Dictionary<(int X, int Y, int Z), VoxelBlock> built = [];
        int r = voxels.Resolution;
        int t = voxels.WallThickness;
        int top = 0;
        for (int cy = 0; cy < map.Height; cy++)
        {
            for (int cx = 0; cx < map.Width; cx++)
            {
                top = Math.Max(top, voxels.At(cx, cy).Ceiling);
            }
        }

        bool[,] posts = Posts(map, authored);
        for (int cy = 0; cy < map.Height; cy++)
        {
            for (int cx = 0; cx < map.Width; cx++)
            {
                VoxelProfile cell = voxels.At(cx, cy);
                VoxelBlock wall = new(cell.WallSurface);
                VoxelBlock floor = new(cell.WallSurface, Top: cell.FloorSurface);
                VoxelBlock ceiling = new(cell.WallSurface, Bottom: cell.CeilingSurface);
                int wallTop = sky ? cell.Ceiling : top + 1;
                for (int i = 0; i < r; i++)
                {
                    for (int j = 0; j < r; j++)
                    {
                        int x = (cx * r) + i;
                        int z = (cy * r) + j;
                        double u = (i + 0.5) / r;
                        double v = (j + 0.5) / r;
                        if (cell.SolidAt(u, v) || InPost(posts, cx, cy, i, j, r, t))
                        {
                            Column(built, x, z, -1, wallTop, wall);
                            continue;
                        }

                        int ground = (int)Math.Round(cell.FloorAt(u, v));
                        Column(built, x, z, -1, ground, floor);
                        if (!sky)
                        {
                            Column(built, x, z, cell.Ceiling, top + 1, ceiling);
                        }

                        Facing? side = EdgeSide(i, j, r, t);
                        if (side is not Facing facing)
                        {
                            continue;
                        }

                        Edge edge = map.EdgeOf(cx, cy, facing);
                        Edge written = authored.EdgeOf(cx, cy, facing);
                        if (edge == Edge.Door || (written == Edge.Door && edge == Edge.Open))
                        {
                            // A door opening is a static arch (lintel + flanking posts); the door slab itself
                            // is rendered as a separate animated 3D mesh in VoxelAreaRenderer (#11874).
                            int lintel = Math.Min(ground + voxels.DoorHeight, cell.Ceiling);
                            Column(built, x, z, lintel, wallTop, wall);
                        }
                        else if (edge != Edge.Open)
                        {
                            Column(built, x, z, ground, wallTop, wall);
                        }
                    }
                }
            }
        }

        return built;
    }

    /// <summary>
    /// Returns every visible map doorway (authored <c>Edge.Door</c> or discovered <c>Edge.Secret</c>)
    /// in <paramref name="area"/> with its hinge pivot, slab dimensions (in cell units), orientation, and open state.
    /// Undiscovered secret doors are omitted so they continue to look like solid wall until found.
    /// </summary>
    public static List<VoxelDoorSpec> DoorsOf(AreaVoxels voxels, AreaMap playerMap, AreaMap authored, Definition area, CampaignState state)
    {
        List<VoxelDoorSpec> doors = [];
        HashSet<AreaEdge> seen = [];
        float wFrac = (float)voxels.WallThickness / voxels.Resolution;
        float clearW = Math.Max(0.15f, 1.0f - (2f * wFrac));
        float slabThick = Math.Max(0.06f, wFrac * 0.9f);

        // Optional lookup of authored area.doors[] IDs by canonical edge key.
        Dictionary<string, string> doorIdsByEdge = new(StringComparer.Ordinal);
        if (area.Json.TryGetProperty("doors", out System.Text.Json.JsonElement doorsEl) && doorsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (System.Text.Json.JsonElement d in doorsEl.EnumerateArray())
            {
                if (d.TryGetProperty("id", out System.Text.Json.JsonElement idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String
                    && d.TryGetProperty("at", out System.Text.Json.JsonElement atEl) && atEl.ValueKind == System.Text.Json.JsonValueKind.Array && atEl.GetArrayLength() == 2
                    && d.TryGetProperty("facing", out System.Text.Json.JsonElement sideEl) && sideEl.ValueKind == System.Text.Json.JsonValueKind.String
                    && Facings.TryParse(sideEl.GetString()!, out Facing side))
                {
                    AreaEdge authoredEdge = new AreaEdge(atEl[0].GetInt32(), atEl[1].GetInt32(), side).Canonical;
                    doorIdsByEdge[state.EdgeKey(area, authoredEdge)] = idEl.GetString()!;
                }
            }
        }

        void Consider(int cx, int cy, Facing side)
        {
            AreaEdge canonical = new AreaEdge(cx, cy, side).Canonical;
            if (!seen.Add(canonical))
            {
                return;
            }

            Edge written = authored.EdgeOf(cx, cy, side);
            Edge known = playerMap.EdgeOf(cx, cy, side);
            string edgeKey = state.EdgeKey(area, canonical);
            bool isKnownDoor = known == Edge.Door
                || (written == Edge.Door && known == Edge.Open)
                || (written == Edge.Secret && state.FoundSecrets.Contains(edgeKey));
            if (!isKnownDoor)
            {
                return;
            }

            bool isOpen = state.OpenedDoors.Contains(edgeKey) || known == Edge.Open;
            VoxelProfile cell = voxels.At(cx, cy);
            float floorH = (float)cell.Floor / voxels.Resolution;
            float ceilH = (float)cell.Ceiling / voxels.Resolution;
            float doorH = Math.Max(0.2f, Math.Min((float)voxels.DoorHeight / voxels.Resolution, ceilH - floorH));

            bool runsAlongX = side is Facing.North or Facing.South;
            float hingeX = side switch
            {
                Facing.North or Facing.South => cx + wFrac,
                Facing.West => cx,
                _ => cx + 1f,
            };
            float hingeZ = side switch
            {
                Facing.North => cy,
                Facing.South => cy + 1f,
                _ => cy + wFrac,
            };

            doorIdsByEdge.TryGetValue(edgeKey, out string? doorId);
            doors.Add(new VoxelDoorSpec(canonical, edgeKey, doorId, hingeX, floorH, hingeZ, clearW, doorH, slabThick, runsAlongX, isOpen));
        }

        for (int cy = 0; cy < playerMap.Height; cy++)
        {
            for (int cx = 0; cx < playerMap.Width; cx++)
            {
                if (cy == 0) Consider(cx, cy, Facing.North);
                if (cx == 0) Consider(cx, cy, Facing.West);
                Consider(cx, cy, Facing.South);
                Consider(cx, cy, Facing.East);
            }
        }

        return doors;
    }

    private static void Column(Dictionary<(int X, int Y, int Z), VoxelBlock> built, int x, int z, int from, int to, VoxelBlock block)
    {
        for (int y = from; y < to; y++)
        {
            built[(x, y, z)] = block;
        }
    }

    /// <summary>Which edge of its cell the voxel at (i, j) lies within <paramref name="t"/> of, away from the corners, or null.</summary>
    private static Facing? EdgeSide(int i, int j, int r, int t)
    {
        if (j < t)
        {
            return Facing.North;
        }

        if (j >= r - t)
        {
            return Facing.South;
        }

        if (i < t)
        {
            return Facing.West;
        }

        if (i >= r - t)
        {
            return Facing.East;
        }

        return null;
    }

    /// <summary>Whether the voxel at (i, j) of cell (cx, cy) lies in the corner square of a lattice point that a wall or door meets.</summary>
    private static bool InPost(bool[,] posts, int cx, int cy, int i, int j, int r, int t)
    {
        int px = i < t ? cx : i >= r - t ? cx + 1 : -1;
        int py = j < t ? cy : j >= r - t ? cy + 1 : -1;
        return px >= 0 && py >= 0 && posts[px, py];
    }

    /// <summary>For each lattice point, whether any edge meeting it is closed (a wall, door, arch or anything not open), so the walls meeting there join.</summary>
    private static bool[,] Posts(AreaMap map, AreaMap authored)
    {
        bool Closed(int cx, int cy, Facing facing) => map.EdgeOf(cx, cy, facing) != Edge.Open || authored.EdgeOf(cx, cy, facing) == Edge.Door;

        bool[,] posts = new bool[map.Width + 1, map.Height + 1];
        for (int cy = 0; cy < map.Height; cy++)
        {
            for (int cx = 0; cx < map.Width; cx++)
            {
                if (Closed(cx, cy, Facing.North))
                {
                    posts[cx, cy] = posts[cx + 1, cy] = true;
                }

                if (Closed(cx, cy, Facing.South))
                {
                    posts[cx, cy + 1] = posts[cx + 1, cy + 1] = true;
                }

                if (Closed(cx, cy, Facing.West))
                {
                    posts[cx, cy] = posts[cx, cy + 1] = true;
                }

                if (Closed(cx, cy, Facing.East))
                {
                    posts[cx + 1, cy] = posts[cx + 1, cy + 1] = true;
                }
            }
        }

        return posts;
    }
}
