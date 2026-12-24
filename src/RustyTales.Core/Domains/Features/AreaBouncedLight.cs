using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using static System.FormattableString;

namespace RustyTales.Core.Domains;

/// <summary>
/// An area's <c>lighting.bounced</c>: a box of probes, in Tales axes, that keep the light the area's surfaces throw
/// back; how far apart they stand, in world units (a cell is 1 wide); and how many times the light goes on from surface
/// to surface. The box is the area's own with one spacing more on every side, since the light fades out at its rim.
/// </summary>
public sealed record AreaBouncedLight(SpatialVec3 Min, SpatialVec3 Max, double Spacing, int Bounces)
{
    private const double NarrowestSpacing = 0.5;
    private const double WidestSpacing = 8;
    private const double DefaultSpacing = NarrowestSpacing;
    private const int DefaultBounces = 3;
    private const int MostBounces = 4;

    // What the Engine keeps in one box: in all, and along one side of it.
    private const long MostProbes = 262_144;
    private const long MostProbesASide = 512;

    // The steps in which an author is told a spacing that fits.
    private const double SpacingStep = 0.05;

    // Voxels across a cell where an area's voxels don't say.
    private const int DefaultResolution = 8;

    internal static ObjectKind FieldKind { get; } = new(
    [
        new("spacing", new NumberKind(), false, "Distance between the probes that keep the light, in world units, a cell being 1 wide (0.5 to 8; default 0.5). Half the spacing takes eight times the probes; a passage narrower than the spacing may get no bounced light. The light around figures that move, and around lamps whose brightness swings by more than a quarter, is worked out again all the time: an area full of either does better with 1 or more."),
        new("bounces", new IntegerKind(), false, "How many times light goes on from surface to surface (1 to 4; default 3)."),
    ]);

    private long Probes => ProbesASide.Aggregate((product, side) => product * side);

    private bool Fits => Probes <= MostProbes && ProbesASide.All(side => side <= MostProbesASide);

    // A probe stands at every spacing from a side of the box on; the hair more is what rounding to the Engine's floats may add.
    private long[] ProbesASide =>
        [.. new[] { Max.X - Min.X, Max.Y - Min.Y, Max.Z - Min.Z }.Select(length => (long)Math.Floor((length / Spacing) + 0.001) + 1)];

    /// <summary>What <paramref name="lighting"/>, the block of <paramref name="area"/>, asks for; null without it.</summary>
    internal static AreaBouncedLight? Of(CampaignRunner runner, Definition area, JsonElement lighting)
    {
        if (!lighting.TryGetProperty("bounced", out JsonElement bounced))
        {
            return null;
        }

        string renderer = RendererKinds.AreaKindOf(area);
        if (BoxOf(area.Json, renderer, () => SizeOf(runner.Grid.Map(area)), () => runner.Continuous.PlaceMeshOf(area)) is not (SpatialVec3, SpatialVec3) box)
        {
            return null;
        }

        // An area generated in a running campaign may have risen higher than its generator's data says, and the Engine
        // refuses a box with too many probes.
        AreaBouncedLight light = Read(bounced, box);
        return light.Fits ? light : FittingSpacing(box) is double fitting ? Around(box, fitting, light.Bounces) : null;
    }

    /// <summary>Reports what is wrong with the <paramref name="bounced"/> block of <paramref name="area"/>, by the path below it.</summary>
    internal static void Check(RuleSet rules, Definition area, JsonElement bounced, Action<string, string> problem)
    {
        string renderer = RendererKinds.AreaKindOf(area);
        Check(bounced, renderer, BoxOf(area.Json, renderer, () => SizeOf(AutoTiler.MapOf(rules, area)), () => CompiledPlaceMesh.Build(area, rules)), problem);
    }

    /// <summary>
    /// Reports what is wrong with the <paramref name="bounced"/> block of the area a generator emits from
    /// <paramref name="area"/> and a canvas of <paramref name="width"/> by <paramref name="height"/> cells.
    /// </summary>
    internal static void CheckEmitted(JsonElement area, string renderer, int width, int height, JsonElement bounced, Action<string, string> problem) =>
        Check(bounced, renderer, BoxOf(area, renderer, () => (width, height), null), problem);

    private static void Check(JsonElement bounced, string renderer, (SpatialVec3 Min, SpatialVec3 Max)? box, Action<string, string> problem)
    {
        if (box is not (SpatialVec3 min, SpatialVec3 max) filled)
        {
            problem("", $"Bounced light fills the area's box with probes, and nothing says what box this \"{renderer}\" area fills. \"{VoxelDomain.Kind}\" and \"{RendererKinds.EdgeWalls}\" areas fill their map's, a place_mesh on a grid its geometry's, and a continuous area its \"continuous\": {{ \"bounds\": {{ \"min\": [x, y, z], \"max\": [x, y, z] }} }}. Give it those bounds, or leave bounced out.");
            return;
        }

        AreaBouncedLight light = Read(bounced, filled);
        if (light.Bounces is < 1 or > MostBounces)
        {
            problem(".bounces", $"bounces is from 1 to {MostBounces}.");
        }

        if (light.Spacing is < NarrowestSpacing or > WidestSpacing)
        {
            problem(".spacing", Invariant($"spacing is the distance between probes in world units, a cell being 1 wide: {NarrowestSpacing} to {WidestSpacing}."));
        }
        else if (!light.Fits)
        {
            problem(".spacing", Invariant($"Probes {light.Spacing} apart fill this area's {max.X - min.X:0.##} x {max.Y - min.Y:0.##} x {max.Z - min.Z:0.##} box with {light.Probes:#,0}, and the Engine keeps at most {MostProbes:#,0}, {MostProbesASide} along a side. ")
                + (FittingSpacing(filled) is double fitting ? Invariant($"Give a spacing of {fitting:0.##} or more.") : Invariant($"No spacing up to {WidestSpacing} fits an area this large; leave bounced out.")));
        }
    }

    /// <summary>The box an area fills, or null where neither its renderer nor its data says.</summary>
    private static (SpatialVec3 Min, SpatialVec3 Max)? BoxOf(JsonElement area, string renderer, Func<(int Width, int Height)> map, Func<CompiledPlaceMesh>? placeMesh)
    {
        if (renderer is VoxelDomain.Kind or RendererKinds.EdgeWalls)
        {
            (int width, int height) = map();
            return BoxOfCells(area, width, height);
        }

        if (area.TryGetProperty("continuous", out JsonElement continuous))
        {
            return continuous.TryGetProperty("bounds", out JsonElement bounds)
                ? (Corner(bounds.GetProperty("min")), Corner(bounds.GetProperty("max")))
                : null;
        }

        return renderer == PlaceMeshDomain.Kind && area.TryGetProperty("place_mesh", out _) && placeMesh?.Invoke() is CompiledPlaceMesh mesh
            ? (mesh.BoundsMin, mesh.BoundsMax)
            : null;
    }

    private static (int Width, int Height) SizeOf(AreaMap map) => (map.Width, map.Height);

    private static SpatialVec3 Corner(JsonElement corner) => new(corner[0].GetDouble(), corner[1].GetDouble(), corner[2].GetDouble());

    /// <summary>The box a map's cells fill: from the area's base to the highest ceiling its voxels give, else as high as its walls.</summary>
    private static (SpatialVec3 Min, SpatialVec3 Max) BoxOfCells(JsonElement area, int width, int height)
    {
        double highest = AreaMap.WallHeight;
        if (area.TryGetProperty("voxels", out JsonElement voxels))
        {
            double resolution = voxels.OptionalInt32("resolution") ?? DefaultResolution;
            highest = (voxels.OptionalInt32("ceiling") ?? resolution) / resolution;
            if (voxels.TryGetProperty("profiles", out JsonElement profiles))
            {
                foreach (JsonProperty profile in profiles.EnumerateObject())
                {
                    highest = Math.Max(highest, (profile.Value.OptionalInt32("ceiling") ?? 0) / resolution);
                }
            }
        }

        return (new SpatialVec3(0, 0, 0), new SpatialVec3(width, height, highest));
    }

    private static AreaBouncedLight Read(JsonElement bounced, (SpatialVec3 Min, SpatialVec3 Max) box) =>
        Around(box, bounced.OptionalDouble("spacing") ?? DefaultSpacing, bounced.OptionalInt32("bounces") ?? DefaultBounces);

    private static AreaBouncedLight Around((SpatialVec3 Min, SpatialVec3 Max) box, double spacing, int bounces) => new(
        new SpatialVec3(box.Min.X - spacing, box.Min.Y - spacing, box.Min.Z - spacing),
        new SpatialVec3(box.Max.X + spacing, box.Max.Y + spacing, box.Max.Z + spacing),
        spacing,
        bounces);

    private static double? FittingSpacing((SpatialVec3 Min, SpatialVec3 Max) box)
    {
        for (double spacing = NarrowestSpacing; spacing <= WidestSpacing; spacing += SpacingStep)
        {
            if (Around(box, spacing, DefaultBounces).Fits)
            {
                return spacing;
            }
        }

        return null;
    }
}
