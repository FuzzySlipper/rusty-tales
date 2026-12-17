using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>Resolved tabletop or counter surface on a cell (height above ground + optional arranged slot offsets).</summary>
public sealed record TabletopSurface(float SurfaceY, IReadOnlyList<(float Dx, float Dz)> Slots);

/// <summary>Computed world-space placement for one floor/tabletop item stack.</summary>
public readonly record struct FloorItemWorldPlacement(
    float X,
    float Y,
    float Z,
    float Scale,
    Definition? WorldMeshAsset,
    bool OnTabletop);

/// <summary>
/// Pure-Core placement resolver for world floor and tabletop items (#11760): resolves per-item
/// static <c>world_mesh</c> (.glb) bindings (checking item <c>figure</c> first, then <c>item</c>),
/// cell furniture <c>surface_y</c>/<c>surface_slots</c> from active <c>area.objects[]</c> and
/// <c>prefab</c> props, gentle vertical stacking for multi-item piles, and roof-cutaway occlusion.
/// </summary>
public static class FloorItemPlacement
{
    private const float VerticalStackStep = 0.08f;

    /// <summary>Resolves an item's optional static <c>world_mesh</c> asset and uniform scale (item figure wins over item definition).</summary>
    public static (Definition? MeshAsset, float Scale) ResolveItemWorldMesh(RuleSet rules, Definition item)
    {
        if (rules.ItemWorldMeshes.TryGetValue(item, out (Definition MeshAsset, float Scale) fromFigure))
        {
            return fromFigure;
        }

        if (item.Json.TryGetProperty("world_mesh", out _)
            && rules.References.TryGetValue((item, "$.world_mesh"), out Definition? meshAsset))
        {
            float scale = item.Json.TryGetProperty("world_scale", out JsonElement scaleEl) && scaleEl.ValueKind == JsonValueKind.Number
                ? (float)scaleEl.GetDouble()
                : 1f;
            return (meshAsset, scale > 0f ? scale : 1f);
        }

        return (null, 1f);
    }

    /// <summary>Resolves an item's optional 2D <c>icon</c> asset (from its item <c>figure</c> binding) for 3D billboard fallback rendering when no <c>world_mesh</c> is authored (#11876).</summary>
    public static Definition? ResolveItemIconAsset(RuleSet rules, Definition item)
    {
        if (rules.ItemIcons.TryGetValue(item, out Definition? fromFigure))
        {
            return fromFigure;
        }

        if (rules.Icons.TryGetValue(item, out Definition? fromIcons))
        {
            return fromIcons;
        }

        return null;
    }

    /// <summary>
    /// Queries active <c>area.objects[]</c> and <c>cell.prefab</c> at (<paramref name="cellX"/>, <paramref name="cellY"/>)
    /// for a tabletop <c>surface_y</c> and optional <c>surface_slots</c>. Returns null when no tabletop surface sits on this cell.
    /// </summary>
    public static TabletopSurface? ResolveTabletopSurface(CampaignRunner runner, Definition area, int cellX, int cellY)
    {
        // 1. Check active area.objects[] at this cell.
        if (area.Json.TryGetProperty("objects", out JsonElement objects) && objects.ValueKind == JsonValueKind.Array)
        {
            string areaId = area.QualifiedId;
            int idx = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                if (obj.TryGetProperty("surface_y", out JsonElement syEl) && syEl.ValueKind == JsonValueKind.Number)
                {
                    string objId = obj.GetProperty("id").GetString()!;
                    string key = Domains.Systemic.StimulusEngine.ObjectKey(areaId, objId);
                    runner.State.Features.ObjectStates.TryGetValue(key, out WorldObjectState? state);
                    if (state?.Removed != true)
                    {
                        int ox = state?.X ?? obj.GetProperty("at")[0].GetInt32();
                        int oy = state?.Y ?? obj.GetProperty("at")[1].GetInt32();
                        if (ox == cellX && oy == cellY)
                        {
                            bool active = !obj.TryGetProperty("when", out _) || runner.IsTrue(area, $"$.objects[{idx}].when");
                            if (active)
                            {
                                return new TabletopSurface((float)syEl.GetDouble(), ReadSlots(obj));
                            }
                        }
                    }
                }

                idx++;
            }
        }

        // 2. Check active cell.prefab at this cell.
        if (area.Json.TryGetProperty("cells", out JsonElement cells) && cells.ValueKind == JsonValueKind.Array)
        {
            int count = cells.GetArrayLength();
            for (int cellIndex = 0; cellIndex < count; cellIndex++)
            {
                ResolvedCellPrefab? resolved = runner.Prefabs.ResolveCellPrefab(area, cellIndex);
                if (resolved is null || !resolved.Visible || resolved.X != cellX || resolved.Y != cellY)
                {
                    continue;
                }

                if (resolved.Prefab.Json.TryGetProperty("surface_y", out JsonElement syEl) && syEl.ValueKind == JsonValueKind.Number)
                {
                    return new TabletopSurface((float)syEl.GetDouble(), ReadSlots(resolved.Prefab.Json));
                }
            }
        }

        return null;
    }

    /// <summary>Computes the final world position and scale for item stack <paramref name="slotIndex"/> on (<paramref name="cellX"/>, <paramref name="cellY"/>).</summary>
    public static FloorItemWorldPlacement ComputePlacement(
        RuleSet rules,
        CampaignRunner runner,
        Definition area,
        Definition item,
        int cellX,
        int cellY,
        int slotIndex,
        bool isClassicOverhead,
        Func<float, float, float> groundAt,
        double? explicitWorldX = null,
        double? explicitWorldY = null,
        double? explicitWorldZ = null)
    {
        (Definition? meshAsset, float worldScale) = ResolveItemWorldMesh(rules, item);
        if (explicitWorldX is double wx && explicitWorldY is double wy)
        {
            float px = (float)wx;
            float pz = (float)wy;
            float py = explicitWorldZ is double wz ? (float)wz : groundAt(px, pz);
            return new FloorItemWorldPlacement(px, py, pz, worldScale, meshAsset, OnTabletop: false);
        }

        TabletopSurface? tabletop = ResolveTabletopSurface(runner, area, cellX, cellY);

        float offsetX;
        float offsetZ;
        float stackLift = 0f;
        if (tabletop is not null && tabletop.Slots.Count > 0)
        {
            int posIdx = slotIndex % tabletop.Slots.Count;
            int layer = slotIndex / tabletop.Slots.Count;
            (offsetX, offsetZ) = tabletop.Slots[posIdx];
            stackLift = layer * VerticalStackStep;
        }
        else
        {
            offsetX = slotIndex switch
            {
                0 => 0f,
                1 => -0.18f,
                2 => 0.18f,
                _ => ((slotIndex % 3) - 1) * 0.16f,
            };
            offsetZ = slotIndex == 0 ? 0f : (slotIndex % 2 == 0 ? 0.14f : -0.14f);
            if (tabletop is not null && slotIndex >= 6)
            {
                stackLift = (slotIndex / 6) * VerticalStackStep;
            }
        }

        float worldX = cellX + 0.5f + offsetX;
        float worldZ = cellY + 0.5f + offsetZ;
        float groundY = groundAt(worldX, worldZ);
        float baseY = tabletop is not null
            ? tabletop.SurfaceY + stackLift
            : meshAsset is not null
                ? 0f
                : (isClassicOverhead ? 0.06f : 0.045f);

        return new FloorItemWorldPlacement(
            worldX,
            groundY + baseY,
            worldZ,
            worldScale,
            meshAsset,
            OnTabletop: tabletop is not null);
    }

    /// <summary>Returns <see langword="true"/> when an indoor floor/tabletop item should be hidden under an intact roof in overhead/isometric view.</summary>
    public static bool IsHiddenByRoof(CampaignRunner runner, Definition area, int cellX, int cellY, bool isTopDownView) =>
        isTopDownView && runner.Grid.IsRoofVisibleAt(area, cellX, cellY);

    private static IReadOnlyList<(float Dx, float Dz)> ReadSlots(JsonElement owner)
    {
        if (!owner.TryGetProperty("surface_slots", out JsonElement slotsEl) || slotsEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<(float Dx, float Dz)> list = [];
        foreach (JsonElement entry in slotsEl.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Array && entry.GetArrayLength() >= 2)
            {
                list.Add(((float)entry[0].GetDouble(), (float)entry[1].GetDouble()));
            }
        }

        return list;
    }
}
