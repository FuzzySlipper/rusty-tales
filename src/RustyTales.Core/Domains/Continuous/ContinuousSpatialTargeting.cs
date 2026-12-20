using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Shared continuous 3D bounding, extent distance, and Engine-backed line-of-sight / propagation
/// helpers over <see cref="ContinuousWorld.SyncPlaceCollision"/> (single Engine spatial backend).
/// Never infers a target's Z from the querying player's height.
/// </summary>
internal static class ContinuousSpatialTargeting
{
    internal readonly record struct TargetBounds(SpatialVec3 Min, SpatialVec3 Max, SpatialVec3 Center, double Radius, double Height);

    public static TargetBounds BoundsOf(WorldTarget target)
    {
        WorldPoint pt = target.Position ?? default;
        if (target.Extents is (double hx, double hy, double h))
        {
            double halfX = Math.Max(0.0, hx);
            double halfY = Math.Max(0.0, hy);
            double height = Math.Max(0.0, h);
            double minZ = target.PositionIsCenter ? pt.Z - (height * 0.5) : pt.Z;
            double maxZ = target.PositionIsCenter ? pt.Z + (height * 0.5) : pt.Z + height;
            double centerZ = (minZ + maxZ) * 0.5;
            return new TargetBounds(
                new SpatialVec3(pt.X - halfX, pt.Y - halfY, minZ),
                new SpatialVec3(pt.X + halfX, pt.Y + halfY, maxZ),
                new SpatialVec3(pt.X, pt.Y, centerZ),
                Math.Max(halfX, halfY),
                height);
        }

        SpatialVec3 p = new(pt.X, pt.Y, pt.Z);
        return new TargetBounds(p, p, p, 0.0, 0.0);
    }

    /// <summary>Returns the exact 3D Euclidean distance from <paramref name="from"/> to <paramref name="target"/>'s 3D bounding box.</summary>
    public static double DistanceToTarget(SpatialVec3 from, WorldTarget target)
    {
        TargetBounds b = BoundsOf(target);
        double dx = from.X < b.Min.X ? b.Min.X - from.X : from.X > b.Max.X ? from.X - b.Max.X : 0.0;
        double dy = from.Y < b.Min.Y ? b.Min.Y - from.Y : from.Y > b.Max.Y ? from.Y - b.Max.Y : 0.0;
        double dz = from.Z < b.Min.Z ? b.Min.Z - from.Z : from.Z > b.Max.Z ? from.Z - b.Max.Z : 0.0;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    /// <summary>Returns the exact 3D center point of <paramref name="source"/> in continuous <paramref name="area"/> without using player Z.</summary>
    public static SpatialVec3 SourceOriginOf(CampaignRunner runner, Definition area, ResolvedEntity source, WorldTarget? resolvedTarget = null)
    {
        if (resolvedTarget?.Position is not null)
        {
            TargetBounds b = BoundsOf(resolvedTarget);
            double z = b.Height > 1e-4 ? b.Center.Z : b.Center.Z + (resolvedTarget.PositionIsCenter ? 0.0 : 0.35);
            return new SpatialVec3(b.Center.X, b.Center.Y, z);
        }

        double x = source.WorldX ?? ((source.X ?? 0) + 0.5);
        double y = source.WorldY ?? ((source.Y ?? 0) + 0.5);
        double zBase = source.WorldZ ?? runner.World.Ground(new WorldPoint(area.QualifiedId, x, y));
        return new SpatialVec3(x, y, zBase + 0.45);
    }

    /// <summary>
    /// Checks continuous 3D line-of-sight from <paramref name="from"/> to <paramref name="target"/>
    /// using the single Engine-backed <see cref="ContinuousWorld.SyncPlaceCollision"/> session.
    /// Honors <see cref="WorldTarget.SurfaceMargin"/> for doors and surface-mounted props, and samples
    /// vertical extents for volumetric targets so knee-high geometry does not falsely hide tall bodies.
    /// </summary>
    public static bool HasSight(CampaignRunner runner, Definition area, SpatialVec3 from, WorldTarget target, ISpatialSession? spatialSession = null)
    {
        if (target.Position is not WorldPoint pt)
        {
            return false;
        }

        ISpatialSession? session = spatialSession
            ?? (runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null);
        if (session is null)
        {
            return true;
        }

        TargetBounds b = BoundsOf(target);
        if (target.SurfaceMargin is double surfaceMargin)
        {
            return WorldInteraction.HasLineOfSight(session, from, new SpatialVec3(pt.X, pt.Y, pt.Z), Math.Max(0.12, b.Radius), surfaceMargin);
        }

        double radius = Math.Max(0.12, b.Radius);
        double margin = Math.Min(0.12, radius);
        if (WorldInteraction.HasLineOfSight(session, from, b.Center, radius, margin))
        {
            return true;
        }

        if (b.Height > 0.6)
        {
            SpatialVec3 upper = new(b.Center.X, b.Center.Y, b.Min.Z + (b.Height * 0.78));
            if (WorldInteraction.HasLineOfSight(session, from, upper, radius, margin))
            {
                return true;
            }

            SpatialVec3 lower = new(b.Center.X, b.Center.Y, b.Min.Z + (b.Height * 0.25));
            if (WorldInteraction.HasLineOfSight(session, from, lower, radius, margin))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates authored stimulus propagation <paramref name="respect"/> in continuous 3D space:
    /// omitted <paramref name="respect"/> allows unobstructed 3D radius propagation (e.g. sound/tremor);
    /// <c>line_of_sight</c>, <c>passability</c>, and <c>open_edges</c> enforce Engine-backed 3D geometry
    /// obstruction (stopped by solid floors, walls, and closed doors; allowed through open doorways and shafts).
    /// </summary>
    public static bool HasPropagationPath(CampaignRunner runner, Definition area, SpatialVec3 from, WorldTarget target, string? respect)
    {
        if (string.IsNullOrWhiteSpace(respect))
        {
            return true;
        }

        return respect switch
        {
            "line_of_sight" or "passability" or "open_edges" => HasSight(runner, area, from, target),
            _ => true,
        };
    }
}
