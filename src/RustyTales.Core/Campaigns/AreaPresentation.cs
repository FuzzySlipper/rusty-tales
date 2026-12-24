using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// Resolves an area's effective runtime presentation (wall set, wall style,
/// wall-set slots, 2D view sheet/fallback, and presentation map block),
/// applying any saved <see cref="AreaPresentationOverride"/> set via
/// <c>set_area_presentation</c> (#12268) on top of the authored definition.
/// </summary>
public static class AreaPresentation
{
    /// <summary>Returns the saved presentation override for <paramref name="area"/>, or null when using authored presentation.</summary>
    public static AreaPresentationOverride? OverrideOf(CampaignState state, Definition area) =>
        state.Features.AreaPresentationOverrides.GetValueOrDefault(area.QualifiedId);

    /// <summary>
    /// Returns the effective map-source area definition for <paramref name="area"/>
    /// (<c>map_area</c> override when it resolves to an area with a map, else <paramref name="area"/>).
    /// </summary>
    public static Definition EffectiveMapSource(RuleSet rules, CampaignState state, Definition area)
    {
        if (OverrideOf(state, area)?.MapAreaId is string mapAreaId
            && rules.Find(DefinitionTypes.Area, mapAreaId, out _) is Definition mapArea
            && (mapArea.Json.TryGetProperty("map", out _) || rules.AreaTilemaps.ContainsKey(mapArea)))
        {
            return mapArea;
        }

        return area;
    }

    /// <summary>
    /// Returns the effective tilemap for <paramref name="area"/>, following any <c>map_area</c>
    /// swap to another tilemap area before falling back to <paramref name="area"/>'s own tilemap.
    /// </summary>
    public static ResolvedTilemap? EffectiveTilemap(RuleSet rules, CampaignState state, Definition area)
    {
        Definition mapSource = EffectiveMapSource(rules, state, area);
        if (rules.AreaTilemaps.TryGetValue(mapSource, out ResolvedTilemap? swapped))
        {
            return swapped;
        }

        return rules.AreaTilemaps.GetValueOrDefault(area);
    }

    /// <summary>Returns any saved <c>wall_slots</c> region overrides for <paramref name="area"/>, or null when none.</summary>
    public static IReadOnlyDictionary<string, string>? EffectiveWallSlots(CampaignState state, Definition area) =>
        OverrideOf(state, area)?.WallSlots is { Count: > 0 } slots ? slots : null;

    /// <summary>Returns the effective <c>wall_set</c> asset for <paramref name="area"/>, or null when none.</summary>
    public static Definition? EffectiveWallSet(RuleSet rules, CampaignState state, Definition area)
    {
        AreaPresentationOverride? ov = OverrideOf(state, area);
        if (ov?.WallSetId is string wallSetId
            && rules.Find(DefinitionTypes.Asset, wallSetId, out _) is Definition overrideWallSet)
        {
            return overrideWallSet;
        }

        if (ov?.MapAreaId is string mapAreaId
            && rules.Find(DefinitionTypes.Area, mapAreaId, out _) is Definition mapArea
            && mapArea.Json.TryGetProperty("wall_set", out _))
        {
            return rules.Reference(mapArea, "$.wall_set");
        }

        return area.Json.TryGetProperty("wall_set", out _) ? rules.Reference(area, "$.wall_set") : null;
    }

    /// <summary>Returns the effective wall style override string (<c>"slab"</c> / <c>"sprite_quads"</c>), or null to fall back to authored area/wall_set style.</summary>
    public static string? EffectiveWallStyleName(CampaignState state, Definition area)
    {
        AreaPresentationOverride? ov = OverrideOf(state, area);
        if (!string.IsNullOrWhiteSpace(ov?.WallStyle))
        {
            return ov.WallStyle;
        }

        return null;
    }

    /// <summary>Deterministic build-key suffix reflecting any runtime presentation override on <paramref name="area"/>.</summary>
    public static string CacheKey(CampaignState state, Definition area)
    {
        if (OverrideOf(state, area) is not AreaPresentationOverride ov)
        {
            return "";
        }

        string slots = ov.WallSlots is { Count: > 0 }
            ? string.Join(',', ov.WallSlots.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))
            : "";
        return $"pres:{ov.WallSetId ?? ""}|{ov.WallStyle ?? ""}|{ov.View2dSheetId ?? ""}|{ov.View2dFallbackId ?? ""}|{ov.View2dFallbackFrame?.ToString() ?? ""}|{ov.MapAreaId ?? ""}|{slots}";
    }
}
