using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What one voxel is made of: the surface its sides wear, and the surfaces
/// on its top and bottom when they differ (a floor's top, a ceiling's
/// underside). Each distinct block is one voxel material slot.
/// </summary>
public readonly record struct VoxelBlock(string Sides, string? Top = null, string? Bottom = null)
{
    /// <summary>The block as a save names it: its sides' surface, then its top's and bottom's when it has them.</summary>
    public string Name => Top is null && Bottom is null ? Sides : $"{Sides}|{Top}|{Bottom}";

    public static VoxelBlock Named(string name) =>
        name.Split('|') is [string sides, string top, string bottom]
            ? new VoxelBlock(sides, top.Length > 0 ? top : null, bottom.Length > 0 ? bottom : null)
            : new VoxelBlock(name);
}

/// <summary>One logical <c>area.map</c> doorway in a voxel area, rendered as a dedicated 3D slab mesh (#11874, #11895).</summary>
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
    bool IsOpen,
    string? Surface = null,
    string? JambSurface = null);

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
    public static Dictionary<(int X, int Y, int Z), VoxelBlock> Build(
        AreaVoxels voxels,
        AreaMap map,
        AreaMap authored,
        bool sky,
        IReadOnlyDictionary<AreaEdge, string>? doorJambSurfaces = null)
    {
        Dictionary<(int X, int Y, int Z), VoxelBlock> built = [];
        Action<int> row = Row(voxels, map, authored, sky, doorJambSurfaces, Whole(map), block => block, (x, z, from, to, block) =>
        {
            for (int y = from; y < to; y++)
            {
                built[(x, y, z)] = block;
            }
        });
        for (int cy = 0; cy < map.Height; cy++)
        {
            row(cy);
        }

        return built;
    }

    /// <summary>
    /// The same voxels as <see cref="Build"/> in one flat field, each block as the slot <paramref name="slot"/> gives it,
    /// with the pieces of <paramref name="dressing"/> cut into them and set on them, and the outer edges of the surfaces in
    /// <paramref name="worn"/> worn to those named there. <paramref name="placed"/> takes where the voxels of each piece an
    /// area places by hand stand, by its id. With a <paramref name="part"/> it is only the voxels of those cells, the same as
    /// in the whole except in the columns along the part's own border.
    /// </summary>
    public static VoxelField BuildField(
        AreaVoxels voxels,
        AreaMap map,
        AreaMap authored,
        bool sky,
        IReadOnlyDictionary<AreaEdge, string>? doorJambSurfaces,
        Func<VoxelBlock, uint> slot,
        VoxelDressing? dressing = null,
        IReadOnlyDictionary<string, string>? worn = null,
        Dictionary<string, HashSet<(int X, int Y, int Z)>>? placed = null,
        AreaBlock? part = null)
    {
        (int under, int over) = dressing is null ? (0, 0) : VoxelRelief.Slabs(dressing);
        int top = TopOf(voxels, map) + 1;
        AreaBlock cells = part ?? Whole(map);
        VoxelField field = new(cells.Columns(voxels.Resolution), -1 - under, top + over);
        Parallel.For(cells.North, cells.South, Row(voxels, map, authored, sky, doorJambSurfaces, cells, slot, (x, z, from, to, block) =>
        {
            if (to > from)
            {
                // The slabs are as thick as what is cut into them needs.
                field.Fill(x, z, from == -1 ? field.Bottom : from, to == top ? field.Top : to, block);
            }
        }));
        if (dressing is not null)
        {
            VoxelRelief.Lay(field, voxels, dressing, map, authored, slot, placed);
        }

        if (worn is { Count: > 0 })
        {
            VoxelRelief.Wear(field, worn.ToDictionary(pair => (ushort)slot(new VoxelBlock(pair.Key)), pair => (ushort)slot(new VoxelBlock(pair.Value))));
        }

        if (voxels.InsideSurface is string inside)
        {
            FillInside(field, (ushort)slot(new VoxelBlock(inside)));
        }

        foreach (VoxelProp prop in voxels.Props)
        {
            Stand(field, voxels, prop, slot);
        }

        return field;
    }

    /// <summary>Gives every voxel with none of its six sides open the slot of what the parts are made of.</summary>
    private static void FillInside(VoxelField field, ushort slot)
    {
        // What is solid stays solid, which is all that a neighbour asks, so the order of the columns doesn't matter.
        AreaBlock columns = field.Columns;
        Parallel.For(columns.North + 1, columns.South - 1, z =>
        {
            for (int x = columns.West + 1; x < columns.East - 1; x++)
            {
                Span<ushort> here = field.Write(x, z);
                ReadOnlySpan<ushort> west = field.Column(x - 1, z);
                ReadOnlySpan<ushort> east = field.Column(x + 1, z);
                ReadOnlySpan<ushort> north = field.Column(x, z - 1);
                ReadOnlySpan<ushort> south = field.Column(x, z + 1);
                for (int y = 1; y < here.Length - 1; y++)
                {
                    if (here[y] != 0 && here[y - 1] != 0 && here[y + 1] != 0 && west[y] != 0 && east[y] != 0 && north[y] != 0 && south[y] != 0)
                    {
                        here[y] = slot;
                    }
                }
            }
        });
    }

    /// <summary>Where a prop's own voxels stand once its boxes are laid, without the walls that share its cell.</summary>
    public static List<(int X, int Y, int Z)> PlacesOf(AreaVoxels voxels, VoxelProp prop)
    {
        HashSet<(int X, int Y, int Z)> places = [];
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
                        places.Add((x, y, z));
                    }
                }
            });
        }

        return [.. places];
    }

    /// <summary>Lays a prop's boxes over each other in its cell.</summary>
    private static void Stand(VoxelField field, AreaVoxels voxels, VoxelProp prop, Func<VoxelBlock, uint> slot)
    {
        foreach (VoxelPropBox box in prop.Boxes)
        {
            uint fill = box.Surface is null ? 0 : slot(new VoxelBlock(box.Surface));
            Lay(voxels, prop, box, (x, z, low, high) => field.Fill(x, z, low, high, fill));
        }
    }

    /// <summary>Hands over the columns (x, z, from, to) of a prop's box, each voxel by where its middle is.</summary>
    private static void Lay(AreaVoxels voxels, VoxelProp prop, VoxelPropBox box, Action<int, int, int, int> column)
    {
        int r = voxels.Resolution;
        VoxelProfile cell = voxels.At(prop.X, prop.Y);
        (double x0, double x1, double y0, double y1) = prop.Turn switch
        {
            1 => (-box.MaxY, -box.MinY, box.MinX, box.MaxX),
            2 => (-box.MaxX, -box.MinX, -box.MaxY, -box.MinY),
            3 => (box.MinY, box.MaxY, -box.MaxX, -box.MinX),
            _ => (box.MinX, box.MaxX, box.MinY, box.MaxY),
        };
        int left = First(prop.X + 0.5 + x0, r);
        int right = First(prop.X + 0.5 + x1, r);
        int near = First(prop.Y + 0.5 + y0, r);
        int far = First(prop.Y + 0.5 + y1, r);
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

    private static AreaBlock Whole(AreaMap map) => new(0, 0, map.Width, map.Height);

    private static int TopOf(AreaVoxels voxels, AreaMap map)
    {
        int top = 0;
        for (int cy = 0; cy < map.Height; cy++)
        {
            for (int cx = 0; cx < map.Width; cx++)
            {
                top = Math.Max(top, voxels.At(cx, cy).Ceiling);
            }
        }

        return top;
    }

    /// <summary>
    /// What fills the columns of a row of <paramref name="cells"/>, told to <paramref name="column"/>. The rows may be asked for
    /// side by side: each has its own columns, and what <paramref name="of"/> makes of the blocks is asked for here, before any
    /// of them.
    /// </summary>
    private static Action<int> Row<T>(
        AreaVoxels voxels,
        AreaMap map,
        AreaMap authored,
        bool sky,
        IReadOnlyDictionary<AreaEdge, string>? doorJambSurfaces,
        AreaBlock cells,
        Func<VoxelBlock, T> of,
        Action<int, int, int, int, T> column)
    {
        int r = voxels.Resolution;
        int t = voxels.WallThickness;
        int top = TopOf(voxels, map);
        bool[,] posts = Posts(map, authored);
        Dictionary<(int Px, int Py), string>? jambPosts = BuildJambPosts(doorJambSurfaces);
        Dictionary<string, T> jambs = (doorJambSurfaces?.Values ?? []).Distinct(StringComparer.Ordinal).ToDictionary(surface => surface, surface => of(new VoxelBlock(surface)), StringComparer.Ordinal);
        (T Wall, T? Floor, T? Ceiling)[,] blocks = new (T, T?, T?)[map.Width, map.Height];
        for (int cy = cells.North; cy < cells.South; cy++)
        {
            for (int cx = cells.West; cx < cells.East; cx++)
            {
                VoxelProfile cell = voxels.At(cx, cy);
                bool open = cell.Shape != VoxelShape.Solid;
                blocks[cx, cy] = (
                    of(new VoxelBlock(cell.WallSurface)),
                    open ? of(new VoxelBlock(cell.WallSurface, Top: cell.FloorSurface)) : default,
                    open && !sky ? of(new VoxelBlock(cell.WallSurface, Bottom: cell.CeilingSurface)) : default);
            }
        }

        return cy =>
        {
            for (int cx = cells.West; cx < cells.East; cx++)
            {
                VoxelProfile cell = voxels.At(cx, cy);
                (T wall, T? floor, T? ceiling) = blocks[cx, cy];
                int wallTop = sky ? cell.Ceiling : top + 1;
                for (int i = 0; i < r; i++)
                {
                    for (int j = 0; j < r; j++)
                    {
                        int x = (cx * r) + i;
                        int z = (cy * r) + j;
                        double u = (i + 0.5) / r;
                        double v = (j + 0.5) / r;
                        if (cell.SolidAt(u, v))
                        {
                            column(x, z, -1, wallTop, wall);
                            continue;
                        }

                        if (InPost(posts, cx, cy, i, j, r, t, out int px, out int py))
                        {
                            column(x, z, -1, wallTop, jambPosts is not null && jambPosts.TryGetValue((px, py), out string? jamb) ? jambs[jamb] : wall);
                            continue;
                        }

                        int ground = (int)Math.Round(cell.FloorAt(u, v));
                        column(x, z, -1, ground, floor!);
                        if (!sky)
                        {
                            column(x, z, cell.Ceiling, top + 1, ceiling!);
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
                            column(x, z, lintel, wallTop, doorJambSurfaces is not null && doorJambSurfaces.TryGetValue(new AreaEdge(cx, cy, facing).Canonical, out string? jamb) ? jambs[jamb] : wall);
                        }
                        else if (edge != Edge.Open)
                        {
                            column(x, z, ground, wallTop, wall);
                        }
                    }
                }
            }
        };
    }

    private sealed record AuthoredDoorMeta(string Id, string? Surface, string? JambSurface);

    /// <summary>
    /// Resolves per-doorway jamb surface overrides (from <c>area.doors[].jamb_surface</c> plus runtime
    /// <see cref="FeatureState.DoorSurfaceOverrides"/>) for visible doorways in <paramref name="area"/>.
    /// </summary>
    public static Dictionary<AreaEdge, string> DoorJambSurfacesOf(AreaMap playerMap, AreaMap authored, Definition area, CampaignState state)
    {
        Dictionary<string, AuthoredDoorMeta> metaByEdge = ReadAuthoredDoorMeta(area, state);
        Dictionary<string, DoorSurfaceOverride> runtimeOverrides = state.Features.DoorSurfaceOverrides;
        Dictionary<AreaEdge, string> result = [];
        HashSet<AreaEdge> seen = [];

        void Consider(int cx, int cy, Facing side)
        {
            Edge written = authored.EdgeOf(cx, cy, side);
            Edge known = playerMap.EdgeOf(cx, cy, side);
            if (known != Edge.Door && written is not (Edge.Door or Edge.Secret))
            {
                return;
            }

            AreaEdge canonical = new AreaEdge(cx, cy, side).Canonical;
            if (!seen.Add(canonical))
            {
                return;
            }

            string edgeKey = state.EdgeKey(area, canonical);
            bool isKnownDoor = known == Edge.Door
                || (written == Edge.Door && known == Edge.Open)
                || (written == Edge.Secret && state.FoundSecrets.Contains(edgeKey));
            if (!isKnownDoor)
            {
                return;
            }

            metaByEdge.TryGetValue(edgeKey, out AuthoredDoorMeta? meta);
            string? jamb = ResolveDoorSurface(runtimeOverrides, area.QualifiedId, meta?.Id, edgeKey, meta?.JambSurface, isJamb: true);
            if (!string.IsNullOrWhiteSpace(jamb))
            {
                result[canonical] = jamb;
            }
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

        return result;
    }

    private static Dictionary<string, AuthoredDoorMeta> ReadAuthoredDoorMeta(Definition area, CampaignState state)
    {
        Dictionary<string, AuthoredDoorMeta> metaByEdge = new(StringComparer.Ordinal);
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
                    string? surface = d.TryGetProperty("surface", out System.Text.Json.JsonElement surfEl) && surfEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? surfEl.GetString()
                        : null;
                    string? jambSurface = d.TryGetProperty("jamb_surface", out System.Text.Json.JsonElement jambEl) && jambEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? jambEl.GetString()
                        : null;
                    metaByEdge[state.EdgeKey(area, authoredEdge)] = new AuthoredDoorMeta(idEl.GetString()!, surface, jambSurface);
                }
            }
        }

        return metaByEdge;
    }

    private static string? ResolveDoorSurface(
        Dictionary<string, DoorSurfaceOverride> overrides,
        string areaId,
        string? doorId,
        string edgeKey,
        string? authored,
        bool isJamb)
    {
        if (overrides.Count > 0)
        {
            DoorSurfaceOverride? ov = null;
            if (doorId is not null && overrides.TryGetValue(BoardObjects.KeyOf(areaId, doorId), out DoorSurfaceOverride? byId))
            {
                ov = byId;
            }
            else if (overrides.TryGetValue(edgeKey, out DoorSurfaceOverride? byEdge))
            {
                ov = byEdge;
            }
            else if (overrides.TryGetValue(BoardObjects.KeyOf(areaId, edgeKey), out DoorSurfaceOverride? byAreaEdge))
            {
                ov = byAreaEdge;
            }

            if (ov is not null)
            {
                string? val = isJamb ? ov.JambSurface : ov.Surface;
                if (val is not null)
                {
                    return val.Length == 0 ? null : val;
                }
            }
        }

        return authored;
    }

    private static Dictionary<(int Px, int Py), string>? BuildJambPosts(IReadOnlyDictionary<AreaEdge, string>? doorJambSurfaces)
    {
        if (doorJambSurfaces is null || doorJambSurfaces.Count == 0)
        {
            return null;
        }

        Dictionary<(int Px, int Py), string> posts = [];
        foreach ((AreaEdge edge, string surface) in doorJambSurfaces)
        {
            switch (edge.Facing)
            {
                case Facing.North:
                    posts[(edge.X, edge.Y)] = surface;
                    posts[(edge.X + 1, edge.Y)] = surface;
                    break;
                case Facing.South:
                    posts[(edge.X, edge.Y + 1)] = surface;
                    posts[(edge.X + 1, edge.Y + 1)] = surface;
                    break;
                case Facing.West:
                    posts[(edge.X, edge.Y)] = surface;
                    posts[(edge.X, edge.Y + 1)] = surface;
                    break;
                case Facing.East:
                    posts[(edge.X + 1, edge.Y)] = surface;
                    posts[(edge.X + 1, edge.Y + 1)] = surface;
                    break;
            }
        }

        return posts;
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

        // Optional lookup of authored area.doors[] metadata (ID, surface, jamb_surface) by canonical edge key.
        Dictionary<string, AuthoredDoorMeta> metaByEdge = ReadAuthoredDoorMeta(area, state);
        Dictionary<string, DoorSurfaceOverride> runtimeOverrides = state.Features.DoorSurfaceOverrides;

        void Consider(int cx, int cy, Facing side)
        {
            Edge written = authored.EdgeOf(cx, cy, side);
            Edge known = playerMap.EdgeOf(cx, cy, side);
            if (known != Edge.Door && written is not (Edge.Door or Edge.Secret))
            {
                return;
            }

            AreaEdge canonical = new AreaEdge(cx, cy, side).Canonical;
            if (!seen.Add(canonical))
            {
                return;
            }

            string edgeKey = state.EdgeKey(area, canonical);
            bool isKnownDoor = known == Edge.Door
                || (written == Edge.Door && known == Edge.Open)
                || (written == Edge.Secret && state.FoundSecrets.Contains(edgeKey));
            if (!isKnownDoor)
            {
                return;
            }

            bool isOpen = state.OpenedDoors.Contains(edgeKey)
                || state.Features.BrokenDoors.Contains(edgeKey)
                || known == Edge.Open;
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

            metaByEdge.TryGetValue(edgeKey, out AuthoredDoorMeta? meta);
            string? doorId = meta?.Id;
            string? surface = ResolveDoorSurface(runtimeOverrides, area.QualifiedId, doorId, edgeKey, meta?.Surface, isJamb: false);
            string? jambSurface = ResolveDoorSurface(runtimeOverrides, area.QualifiedId, doorId, edgeKey, meta?.JambSurface, isJamb: true);
            doors.Add(new VoxelDoorSpec(canonical, edgeKey, doorId, hingeX, floorH, hingeZ, clearW, doorH, slabThick, runsAlongX, isOpen, surface, jambSurface));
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
    private static bool InPost(bool[,] posts, int cx, int cy, int i, int j, int r, int t, out int px, out int py)
    {
        px = i < t ? cx : i >= r - t ? cx + 1 : -1;
        py = j < t ? cy : j >= r - t ? cy + 1 : -1;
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
