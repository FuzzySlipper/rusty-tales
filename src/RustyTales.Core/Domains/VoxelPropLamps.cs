using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The lamps among an area's voxel props. One is out for good once more than half of its prop was shot away or fell, or
/// more than half of what its <c>spent</c> names, which is its own glass. That follows from the cuts and falls a save keeps.
/// </summary>
internal static class VoxelPropLamps
{
    public static IEnumerable<PlaceLightDef> LightsOf(CampaignRunner runner, Definition area)
    {
        if (VoxelsOf(runner, area) is not AreaVoxels voxels || voxels.PropLamps.Count == 0)
        {
            yield break;
        }

        IReadOnlySet<string> gone = OutIn(runner, area, voxels);
        double cell = voxels.Resolution;
        foreach (VoxelPropLamp lamp in voxels.PropLamps)
        {
            // An area's voxels are counted x east, y up and z south; Tales has x east, y south and z up.
            VoxelPieceLight light = lamp.Light;
            yield return new PlaceLightDef(
                lamp.Id,
                new SpatialVec3(lamp.From.X / cell, lamp.From.Z / cell, lamp.From.Y / cell),
                light.Color,
                light.Intensity,
                light.Range,
                StartsOn: true,
                light.WhenPath,
                light.Mode,
                light.Speed,
                light.MinIntensity,
                light.Beam with { Aim = new SpatialVec3(lamp.Aim.X, lamp.Aim.Z, lamp.Aim.Y) })
            {
                Gone = gone.Contains(lamp.Id),
            };
        }
    }

    /// <summary>What the lamps that are out leave dark, wherever it still stands, and the surface each voxel shows then.</summary>
    public static IEnumerable<((int X, int Y, int Z) At, string Surface)> SpentIn(CampaignRunner runner, Definition area)
    {
        if (VoxelsOf(runner, area) is not AreaVoxels voxels || voxels.PropLamps.Count == 0)
        {
            return [];
        }

        // Whoever asks has just cut, and tells of it only afterwards.
        HashSet<string> gone = Count(runner, area, voxels);
        return voxels.PropLamps.Where(lamp => gone.Contains(lamp.Id)).SelectMany(lamp => lamp.Spent);
    }

    private static AreaVoxels? VoxelsOf(CampaignRunner runner, Definition area) =>
        area.Json.TryGetProperty("voxels", out JsonElement voxels)
        && voxels.TryGetProperty("prop_lights", out _)
        && runner.Grid.Map(area) is AreaMap map
            ? AreaVoxels.Read(area, runner.Rules.Reference(area, "$.voxels.surfaces").QualifiedId, map.Width, map.Height)
            : null;

    /// <summary>The lamps that are out, counted again only when voxels changed: the lights are asked for every frame.</summary>
    private static IReadOnlySet<string> OutIn(CampaignRunner runner, Definition area, AreaVoxels voxels)
    {
        FeatureState features = runner.State.Features;
        int changes = runner.Continuous.VoxelChanges;
        if (features.PropLampsOut is not { } known || known.Area != area.QualifiedId || known.Edits != features.VoxelEditRevision || known.Changes != changes)
        {
            features.PropLampsOut = known = (area.QualifiedId, features.VoxelEditRevision, changes, Count(runner, area, voxels));
        }

        return known.Out;
    }

    private static HashSet<string> Count(CampaignRunner runner, Definition area, AreaVoxels voxels)
    {
        Dictionary<(int X, int Y, int Z), string?>? cuts = runner.State.Features.VoxelEdits.GetValueOrDefault(area.QualifiedId);
        Dictionary<(int X, int Y, int Z), string?>? falls = runner.State.Features.VoxelFalls.GetValueOrDefault(area.QualifiedId);
        bool MostGone<T>(IReadOnlyList<T> places, Func<T, (int X, int Y, int Z)> at) =>
            places.Count(place => VoxelKitDomain.IsGone(at(place), cuts, falls)) * 2 > places.Count;
        return (cuts?.Count ?? 0) + (falls?.Count ?? 0) == 0
            ? []
            : voxels.PropLamps
                .Where(lamp => MostGone(lamp.Places, at => at) || MostGone(lamp.Spent, spent => spent.At))
                .Select(lamp => lamp.Id)
                .ToHashSet(StringComparer.Ordinal);
    }
}
