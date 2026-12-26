namespace RustyTales.Sdk;

/// <summary>Pure-.NET 3D vector used across the host spatial backend seam (X east, Y up, Z south in Engine world coordinates).</summary>
public readonly record struct SpatialVec3(double X, double Y, double Z);

/// <summary>One indexed collision triangle into a <see cref="SpatialCollisionMesh"/>'s vertex buffer.</summary>
public readonly record struct SpatialTriangle(uint A, uint B, uint C);

/// <summary>One sub-part of a <see cref="SpatialCollisionMesh"/> carrying an optional named surface tag and stable identity.</summary>
public readonly record struct SpatialCollisionPart(
    uint VertexStart,
    uint VertexCount,
    uint TriangleStart,
    uint TriangleCount,
    string? SurfaceId = null,
    ulong PartId = 0);

/// <summary>Atomic incremental update to resident static/door/switch collision parts in an <see cref="ISpatialSession"/>.</summary>
public sealed record SpatialCollisionResidency(
    IReadOnlyList<SpatialVec3> Vertices,
    IReadOnlyList<SpatialTriangle> Triangles,
    IReadOnlyList<SpatialCollisionPart> UpsertParts,
    IReadOnlyList<ulong> RemovePartIds);

/// <summary>One moving collision-resident mesh instance admitted into <see cref="ISpatialSession.ProposeCharacterStep"/> for support and carry.</summary>
public readonly record struct SpatialMovingMesh(
    ulong InstanceId,
    ulong EntityId,
    SpatialVec3 LinearVelocity,
    SpatialVec3 AngularVelocity = default);

/// <summary>Static 3D triangle mesh admitted into an <see cref="ISpatialSession"/> for collision and segment casts.</summary>
public sealed record SpatialCollisionMesh(
    IReadOnlyList<SpatialVec3> Vertices,
    IReadOnlyList<SpatialTriangle> Triangles,
    IReadOnlyList<SpatialCollisionPart> Parts)
{
    public static SpatialCollisionMesh Empty { get; } = new([], [], []);
}

/// <summary>Character controller and spatial session configuration for a continuous 3D area.</summary>
/// <param name="WalkedApart">
/// Whether bodies and their routes meet voxels of their own, which the host fills apart from those that shots and lines
/// of sight meet. Collision meshes are in both.
/// </param>
public sealed record SpatialSessionOptions(
    float ChunkSize = 32f,
    float VoxelSize = 0.25f,
    float Radius = 0.4f,
    float Height = 1.8f,
    float MaxSlopeDegrees = 45f,
    float StepHeight = 0.5f,
    float WalkSpeed = 5f,
    float StrafeSpeed = 4.5f,
    float JumpSpeed = 6.5f,
    float Gravity = 18f,
    float AirControl = 0.35f,
    float MaxSpeed = 6f,
    float? GroundAcceleration = null,
    float? GroundBraking = null,
    float? GroundFriction = null,
    bool WalkedApart = false);

/// <summary>One fixed-step character movement command solved by <see cref="ISpatialSession.ProposeCharacterStep"/>.</summary>
/// <param name="Along">World units a second that something else, such as a current, takes the character along on top of its own walking. Whoever leaves the ground keeps it until they land.</param>
public sealed record SpatialStepCommand(
    double Forward,
    double Strafe,
    double HeadingYawRadians,
    double Vertical,
    bool JumpPressed,
    bool JumpHeld,
    bool Crouch,
    bool Flying,
    double FlightSpeed,
    double FlightAcceleration,
    double FlightDrag,
    double StepSeconds,
    double SpeedScale = 1.0,
    double JumpScale = 1.0,
    ulong Sequence = 1,
    IReadOnlyList<SpatialMovingMesh>? MovingMeshes = null,
    SpatialVec3 Along = default);

/// <summary>
/// Transient solver continuation carried between continuous character steps (velocity, grounded state,
/// fall peak, and an optional opaque host continuation value). Not persisted in saves.
/// </summary>
public readonly record struct SpatialContinuation(
    float VelocityX,
    float VelocityY,
    float VelocityZ,
    bool Grounded,
    float PeakY,
    float FallOriginY,
    bool HasData = false,
    object? HostState = null);

/// <summary>
/// Resolved result of one <see cref="ISpatialSession.ProposeCharacterStep"/> call. When <paramref name="Refusal"/> is
/// set the body can't step from where it is (it is stuck inside solid geometry): it hasn't moved, and this says why.
/// </summary>
public sealed record SpatialStepResult(
    SpatialVec3 PositionBefore,
    SpatialVec3 PositionAfter,
    SpatialVec3 Displacement,
    bool Grounded,
    bool GroundContact,
    bool StepUp,
    bool BlockedHorizontal,
    bool BlockedCeiling,
    SpatialVec3? GroundPoint,
    string? SurfaceId,
    SpatialContinuation Continuation,
    string? Refusal = null);

/// <summary>One collision part a capsule meets in <see cref="ISpatialSession.SweepCapsule"/>.</summary>
/// <param name="PartId">The <see cref="SpatialCollisionPart.PartId"/> it meets.</param>
/// <param name="Fraction">How far along the way it meets it, from 0 to 1.</param>
/// <param name="StartsInside">Whether the capsule was already inside the part before it moved.</param>
public readonly record struct SpatialPartContact(ulong PartId, double Fraction, bool StartsInside);

/// <summary>Result of a 3D line-segment collision cast through <see cref="ISpatialSession.CastSegment"/>.</summary>
public readonly record struct SpatialSegmentHit(
    bool Hit,
    SpatialVec3 Point,
    SpatialVec3 Normal,
    double Distance,
    string? SurfaceId = null);

/// <summary>Region and sampling settings for Engine collision-derived ground navigation.</summary>
public sealed record SpatialNavConfig(
    SpatialVec3 Min,
    SpatialVec3 Max,
    double CellSize = 1.0,
    uint MaxCells = 65536,
    bool Deferred = false);

/// <summary>One evaluated ground navigation steering waypoint returned by <see cref="ISpatialSession.EvaluateNavigationStep"/>.</summary>
public readonly record struct SpatialNavStep(
    bool Reached,
    SpatialVec3 NextWaypoint,
    string Outcome);

/// <summary>One live collision scene opened for a continuous 3D area (backed by Engine <c>ISpatialService</c> in Game and CLI).</summary>
public interface ISpatialSession : IDisposable
{
    /// <summary>Replaces all static collision geometry in this session.</summary>
    void ReplaceCollision(SpatialCollisionMesh mesh);

    /// <summary>Atomically upserts and/or removes selected collision parts (e.g., sliding doors or toggleable switch geometry).</summary>
    void ApplyCollisionResidency(SpatialCollisionResidency update);

    /// <summary>Resolves one character movement step from <paramref name="bodyCenter"/> with <paramref name="continuation"/>.</summary>
    SpatialStepResult ProposeCharacterStep(
        SpatialVec3 bodyCenter,
        SpatialContinuation continuation,
        SpatialStepCommand command,
        SpatialSessionOptions options);

    /// <summary>Casts a segment from <paramref name="from"/> to <paramref name="to"/> against static collision geometry.</summary>
    SpatialSegmentHit CastSegment(SpatialVec3 from, SpatialVec3 to);

    /// <summary>
    /// Lists the collision parts an upright capsule meets as its center moves from <paramref name="from"/> to
    /// <paramref name="to"/>, in order of impact.
    /// </summary>
    IReadOnlyList<SpatialPartContact> SweepCapsule(SpatialVec3 from, SpatialVec3 to, double radius, double height);

    /// <summary>Derives walkable ground navigation from this session's admitted collision mesh. Returns true if walkable cells were built or already installed.</summary>
    bool BuildNavigation(SpatialNavConfig config, SpatialSessionOptions bodyOptions);

    /// <summary>Whether a deferred navigation derivation is currently running on a worker.</summary>
    bool IsNavigationPending => false;

    /// <summary>Refreshes any finished deferred derivation and reports whether an installed walkable grid is available.</summary>
    bool HasInstalledNavigation => false;

    /// <summary>Evaluates one ground navigation steering waypoint from <paramref name="fromGround"/> toward <paramref name="toGround"/>.</summary>
    SpatialNavStep EvaluateNavigationStep(SpatialVec3 fromGround, SpatialVec3 toGround, double steeringStep = 1.0, uint steeringBudget = 256);
}

/// <summary>Host adapter opening Engine-backed <see cref="ISpatialSession"/> instances for continuous 3D areas.</summary>
public interface ISpatialBackend
{
    /// <summary>Opens a new spatial collision session configured with <paramref name="options"/>.</summary>
    ISpatialSession OpenSession(SpatialSessionOptions options);
}
