namespace RustyTales.Sdk;

/// <summary>
/// A point in the game world: the space it is in (an area, a place, a dungeon
/// level) and coordinates in that space's own units. A grid world uses whole
/// cells (X east, Y south); a continuous world uses its own metres.
/// </summary>
public readonly record struct WorldPoint(string Space, double X, double Y, double Z = 0);

/// <summary>A point and orientation: heading (<paramref name="Yaw"/>, degrees clockwise from north; grid facings are 0, 90, 180 and 270) and vertical look angle (<paramref name="Pitch"/>, degrees, positive looking up).</summary>
public readonly record struct WorldPose(WorldPoint Point, double Yaw, double Pitch = 0);

/// <summary>Something that occupies the world: the party, an avatar, an actor. The world doesn't assume a party.</summary>
public sealed record WorldOccupant(string Id, WorldPose Pose);

/// <summary>
/// What the world allows of a proposed move: where the mover ends up (the
/// target when nothing stops it) and, when something does, what.
/// </summary>
public sealed record MoveResult(WorldPose Reached, bool Blocked, string? BlockedBy = null);

/// <summary>
/// What a straight line from one point toward another passes, in order: the points
/// it crosses (a grid's cells, not the start, the end included when reached), and
/// whether something that blocks sight (a wall, a closed door) stopped it first. A
/// continuous world may answer with just the end or the point where it was stopped.
/// Who stands on those points is the asking domain's business, not the world's.
/// </summary>
public sealed record SightLine(IReadOnlyList<WorldPoint> Points, bool Blocked);

/// <summary>
/// The spatial model a game runs on: topology, occupancy, movement legality,
/// line of sight and the ground's height. The built-in one is the logical grid; a game that isn't
/// a grid registers its own, usually Engine-backed. Rules about what a move
/// means (doors, traps, triggers, falling) stay in the domain that owns them;
/// the world answers only the spatial questions.
/// </summary>
public interface ISpatialWorld
{
    /// <summary>Whether <paramref name="point"/> is inside its space.</summary>
    bool Contains(WorldPoint point);

    /// <summary>The distance between two points of one space, in the world's units (grid steps, metres).</summary>
    double Distance(WorldPoint from, WorldPoint to);

    /// <summary>Whether <paramref name="to"/> can be seen from <paramref name="from"/>: nothing that blocks sight lies between them.</summary>
    bool InSight(WorldPoint from, WorldPoint to);

    /// <summary>
    /// The straight line from <paramref name="from"/> toward <paramref name="to"/>: the points
    /// it passes in order, up to where something blocking sight stops it. Changes nothing.
    /// </summary>
    SightLine Trace(WorldPoint from, WorldPoint to);

    /// <summary>Whether <paramref name="mover"/> may go from <paramref name="from"/> to <paramref name="to"/>, and where it ends up. Changes nothing.</summary>
    MoveResult Propose(string mover, WorldPose from, WorldPose to);

    /// <summary>Who occupies <paramref name="space"/> now.</summary>
    IReadOnlyList<WorldOccupant> Occupants(string space);

    /// <summary>
    /// The height of the ground under <paramref name="point"/> (its X and Y;
    /// its Z is ignored), in the world's units: 0 where the ground is flat.
    /// Fractional points between a grid's cells are allowed. A renderer stands
    /// the camera and figures on it; nothing about movement changes.
    /// </summary>
    double Ground(WorldPoint point);
}

/// <summary>
/// A spatial world a domain provides: opened over the running game's context,
/// because answers read live state (which doors are open, where actors stand).
/// </summary>
public sealed record SpatialWorld(string Id, string Description, Func<DomainContext, ISpatialWorld> Open);
