using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Distinguishes terrain voxels from <c>.cubeobject</c> furniture voxels so per-object <c>breakable</c>
/// controls blast/fire destructibility independently of <c>area.voxels.breakable</c> (#12802).
/// </summary>
public enum VoxelBlockKind
{
    Terrain = 0,
    BreakableBody = 1,
    IntactBody = 2,
}

/// <summary>
/// What one voxel is made of: the surface its sides wear, and the surfaces
/// on its top and bottom when they differ (a floor's top, a ceiling's
/// underside). Each distinct block is one voxel material slot.
/// </summary>
public readonly record struct VoxelBlock(string Sides, string? Top = null, string? Bottom = null, VoxelBlockKind Kind = VoxelBlockKind.Terrain)
{
    /// <summary>The block as a save names it: its sides' surface, then its top's and bottom's when it has them.</summary>
    public string Name => Top is null && Bottom is null ? Sides : $"{Sides}|{Top}|{Bottom}";

    public static VoxelBlock Named(string name) =>
        name.Split('|') is [string sides, string top, string bottom]
            ? new VoxelBlock(sides, top.Length > 0 ? top : null, bottom.Length > 0 ? bottom : null)
            : new VoxelBlock(name);

    public static VoxelBlock ForBody(string surface, bool breakable) =>
        new(surface, Kind: breakable ? VoxelBlockKind.BreakableBody : VoxelBlockKind.IntactBody);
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
    string? JambSurface = null,
    string? Motion = null);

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
        IReadOnlyDictionary<AreaEdge, string>? doorJambSurfaces = null,
        bool forceOpenAll = false)
    {
        Dictionary<(int X, int Y, int Z), VoxelBlock> built = [];
        Action<int> row = Row(voxels, map, authored, sky, doorJambSurfaces, Whole(map), block => block, (x, z, from, to, block) =>
        {
            for (int y = from; y < to; y++)
            {
                built[(x, y, z)] = block;
            }
        }, forceOpenAll);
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
        AreaBlock? part = null,
        bool forceOpenAll = false)
    {
        (int under, int over) = dressing is null ? (0, 0) : VoxelRelief.Slabs(dressing);
        int top = TopOf(voxels, map) + 1;
        AreaBlock cells = part ?? Whole(map);
        VoxelField field = new(cells.Columns(voxels.Resolution), -1 - under, top + over);
        Action<int> row = RowField(voxels, map, authored, sky, doorJambSurfaces, cells, slot, field, top, forceOpenAll);

        // Partition cell rows into disjoint 32-voxel chunk-row bands so parallel fills never race on shared chunks.
        int r = voxels.Resolution;
        List<(int Start, int End)> bands = [];
        int bandStart = cells.North;
        for (int cy = cells.North + 1; cy < cells.South; cy++)
        {
            if (((cy * r) & VoxelField.ChunkMask) == 0)
            {
                bands.Add((bandStart, cy));
                bandStart = cy;
            }
        }

        if (bandStart < cells.South)
        {
            bands.Add((bandStart, cells.South));
        }

        Parallel.For(0, bands.Count, i =>
        {
            (int start, int end) = bands[i];
            for (int cy = start; cy < end; cy++)
            {
                row(cy);
            }
        });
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
    private static void FillInside(VoxelField field, ushort slot) => field.FillInterior(slot);

    /// <summary>
    /// Chunk-friendly counterpart to <see cref="Row{T}"/> that emits axis-aligned <see cref="VoxelField.FillBox"/>
    /// calls for <see cref="VoxelShape.Solid"/> and rectangular <see cref="VoxelShape.Open"/> cells (keeping
    /// uniform interior and flat floor/ceiling chunks compact at ~0 bytes) while falling back to per-column fills
    /// for slopes, diagonals, and thin degenerate cells.
    /// </summary>
    private static Action<int> RowField(
        AreaVoxels voxels,
        AreaMap map,
        AreaMap authored,
        bool sky,
        IReadOnlyDictionary<AreaEdge, string>? doorJambSurfaces,
        AreaBlock cells,
        Func<VoxelBlock, uint> of,
        VoxelField field,
        int topPlusOne,
        bool forceOpenAll)
    {
        int r = voxels.Resolution;
        int t = voxels.WallThickness;
        int top = topPlusOne - 1;
        bool[,] posts = Posts(map, authored);
        Dictionary<(int Px, int Py), string>? jambPosts = BuildJambPosts(doorJambSurfaces);
        Dictionary<string, uint> jambs = (doorJambSurfaces?.Values ?? []).Distinct(StringComparer.Ordinal).ToDictionary(surface => surface, surface => of(new VoxelBlock(surface)), StringComparer.Ordinal);
        (uint Wall, uint Floor, uint Ceiling)[,] blocks = new (uint, uint, uint)[map.Width, map.Height];
        for (int cy = cells.North; cy < cells.South; cy++)
        {
            for (int cx = cells.West; cx < cells.East; cx++)
            {
                VoxelProfile cell = voxels.At(cx, cy);
                bool open = cell.Shape != VoxelShape.Solid;
                bool cellSky = voxels.IsSkyAt(cx, cy, sky, forceOpenAll);
                blocks[cx, cy] = (
                    of(new VoxelBlock(cell.WallSurface)),
                    open ? of(new VoxelBlock(cell.WallSurface, Top: cell.FloorSurface)) : 0u,
                    open && !cellSky ? of(new VoxelBlock(cell.WallSurface, Bottom: cell.CeilingSurface)) : 0u);
            }
        }

        void FillExpanded(int x0, int x1, int from, int to, int z0, int z1, uint block)
        {
            if (to > from)
            {
                field.FillBox(x0, x1, from == -1 ? field.Bottom : from, to == topPlusOne ? field.Top : to, z0, z1, block);
            }
        }

        void FillColumnExpanded(int x, int z, int from, int to, uint block)
        {
            if (to > from)
            {
                field.Fill(x, z, from == -1 ? field.Bottom : from, to == topPlusOne ? field.Top : to, block);
            }
        }

        return cy =>
        {
            int z0 = cy * r;
            int z1 = z0 + r;
            for (int cx = cells.West; cx < cells.East; cx++)
            {
                VoxelProfile cell = voxels.At(cx, cy);
                bool cellSky = voxels.IsSkyAt(cx, cy, sky, forceOpenAll);
                (uint wall, uint floor, uint ceiling) = blocks[cx, cy];
                int wallTop = cellSky ? cell.Ceiling : topPlusOne;
                int x0 = cx * r;
                int x1 = x0 + r;

                if (cell.Shape == VoxelShape.Solid)
                {
                    FillExpanded(x0, x1, -1, wallTop, z0, z1, wall);
                    continue;
                }

                if (cell.Shape == VoxelShape.Open && t >= 0 && (2 * t) < r && cell.Floor <= wallTop)
                {
                    int ground = cell.Floor;
                    FillExpanded(x0, x1, -1, ground, z0, z1, floor);
                    if (!cellSky)
                    {
                        FillExpanded(x0, x1, cell.Ceiling, topPlusOne, z0, z1, ceiling);
                    }

                    if (t > 0)
                    {
                        void FillEdge(Facing facing, int ex0, int ex1, int ez0, int ez1)
                        {
                            Edge edge = map.EdgeOf(cx, cy, facing);
                            Edge written = authored.EdgeOf(cx, cy, facing);
                            if (edge == Edge.Door || (written == Edge.Door && edge == Edge.Open))
                            {
                                int lintel = Math.Min(ground + voxels.DoorHeight, cell.Ceiling);
                                uint slot = doorJambSurfaces is not null && doorJambSurfaces.TryGetValue(new AreaEdge(cx, cy, facing).Canonical, out string? jamb) ? jambs[jamb] : wall;
                                FillExpanded(ex0, ex1, lintel, wallTop, ez0, ez1, slot);
                            }
                            else if (edge != Edge.Open)
                            {
                                FillExpanded(ex0, ex1, ground, wallTop, ez0, ez1, wall);
                            }
                        }

                        FillEdge(Facing.North, x0 + t, x1 - t, z0, z0 + t);
                        FillEdge(Facing.South, x0 + t, x1 - t, z1 - t, z1);
                        FillEdge(Facing.West, x0, x0 + t, z0 + t, z1 - t);
                        FillEdge(Facing.East, x1 - t, x1, z0 + t, z1 - t);

                        void FillPost(int px, int py, int bx0, int bx1, int bz0, int bz1)
                        {
                            if (posts[px, py])
                            {
                                uint slot = jambPosts is not null && jambPosts.TryGetValue((px, py), out string? jamb) ? jambs[jamb] : wall;
                                FillExpanded(bx0, bx1, -1, wallTop, bz0, bz1, slot);
                            }
                        }

                        FillPost(cx, cy, x0, x0 + t, z0, z0 + t);
                        FillPost(cx + 1, cy, x1 - t, x1, z0, z0 + t);
                        FillPost(cx, cy + 1, x0, x0 + t, z1 - t, z1);
                        FillPost(cx + 1, cy + 1, x1 - t, x1, z1 - t, z1);
                    }

                    continue;
                }

                for (int i = 0; i < r; i++)
                {
                    for (int j = 0; j < r; j++)
                    {
                        int x = x0 + i;
                        int z = z0 + j;
                        double u = (i + 0.5) / r;
                        double v = (j + 0.5) / r;
                        if (cell.SolidAt(u, v))
                        {
                            FillColumnExpanded(x, z, -1, wallTop, wall);
                            continue;
                        }

                        if (InPost(posts, cx, cy, i, j, r, t, out int px, out int py))
                        {
                            FillColumnExpanded(x, z, -1, wallTop, jambPosts is not null && jambPosts.TryGetValue((px, py), out string? jamb) ? jambs[jamb] : wall);
                            continue;
                        }

                        int ground = (int)Math.Round(cell.FloorAt(u, v));
                        FillColumnExpanded(x, z, -1, ground, floor);
                        if (!cellSky)
                        {
                            FillColumnExpanded(x, z, cell.Ceiling, topPlusOne, ceiling);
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
                            int lintel = Math.Min(ground + voxels.DoorHeight, cell.Ceiling);
                            FillColumnExpanded(x, z, lintel, wallTop, doorJambSurfaces is not null && doorJambSurfaces.TryGetValue(new AreaEdge(cx, cy, facing).Canonical, out string? jamb) ? jambs[jamb] : wall);
                        }
                        else if (edge != Edge.Open)
                        {
                            FillColumnExpanded(x, z, ground, wallTop, wall);
                        }
                    }
                }
            }
        };
    }

    /// <summary>Lays a prop's boxes over each other in its cell.</summary>
    private static void Stand(VoxelField field, AreaVoxels voxels, VoxelProp prop, Func<VoxelBlock, uint> slot)
    {
        foreach (VoxelPropBox box in prop.Boxes)
        {
            uint fill = box.Surface is null ? 0 : slot(new VoxelBlock(box.Surface));
            VoxelProps.Lay(voxels, prop, box, (x, z, low, high) => field.Fill(x, z, low, high, fill));
        }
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
        Action<int, int, int, int, T> column,
        bool forceOpenAll = false)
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
                bool cellSky = voxels.IsSkyAt(cx, cy, sky, forceOpenAll);
                blocks[cx, cy] = (
                    of(new VoxelBlock(cell.WallSurface)),
                    open ? of(new VoxelBlock(cell.WallSurface, Top: cell.FloorSurface)) : default,
                    open && !cellSky ? of(new VoxelBlock(cell.WallSurface, Bottom: cell.CeilingSurface)) : default);
            }
        }

        return cy =>
        {
            for (int cx = cells.West; cx < cells.East; cx++)
            {
                VoxelProfile cell = voxels.At(cx, cy);
                bool cellSky = voxels.IsSkyAt(cx, cy, sky, forceOpenAll);
                (T wall, T? floor, T? ceiling) = blocks[cx, cy];
                int wallTop = cellSky ? cell.Ceiling : top + 1;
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
                        if (!cellSky)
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
    public static Dictionary<AreaEdge, string> DoorJambSurfacesOf(AreaMap playerMap, AreaMap authored, Definition area, CampaignState state, AreaVoxels? voxels = null)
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
            string? fallbackJamb = voxels?.DoorJambSurfaceAt(authored, canonical);
            string? jamb = ResolveDoorSurface(runtimeOverrides, area.QualifiedId, meta?.Id, edgeKey, meta?.JambSurface ?? fallbackJamb, isJamb: true);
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
            string? surface = ResolveDoorSurface(runtimeOverrides, area.QualifiedId, doorId, edgeKey, meta?.Surface ?? voxels.ZoneDoorSurfaceAt(authored, canonical), isJamb: false);
            string? jambSurface = ResolveDoorSurface(runtimeOverrides, area.QualifiedId, doorId, edgeKey, meta?.JambSurface ?? voxels.DoorJambSurfaceAt(authored, canonical), isJamb: true);
            string motion = voxels.DoorMotionAt(authored, canonical);
            doors.Add(new VoxelDoorSpec(canonical, edgeKey, doorId, hingeX, floorH, hingeZ, clearW, doorH, slabThick, runsAlongX, isOpen, surface, jambSurface, motion));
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
