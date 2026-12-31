using System.Numerics;
using Rusty.Engine;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Spatial;

/// <summary>
/// Engine-backed <see cref="ISpatialBackend"/> over <see cref="ISpatialService"/>
/// (<c>CreateSession</c>, <c>ReplaceCollision</c>, <c>ProposeCharacterStep</c>, <c>CastSegment</c>).
/// Shared by both <c>RustyTales.Game</c> and headless <c>tales play</c> (<c>EngineTestHost</c>)
/// so desktop play and CLI transcripts resolve identical 3D slopes, walls, gravity, and flight.
/// </summary>
public sealed class EngineSpatialBackend(ISpatialService spatial, ICrowdService? crowd = null) : ISpatialBackend
{
    public EngineSpatialBackend(IEngineContext engine)
        : this(engine.Spatial, engine.Crowd)
    {
    }

    public ISpatialSession OpenSession(SpatialSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        SpatialSessionConfig config = new(
            CollisionVoxelSize: options.VoxelSize,
            CollisionChunkSize: Math.Max(4u, (uint)Math.Round(options.ChunkSize)),
            VoxelSurfaceMode: VoxelSurfaceMode.GreedyCubes);
        return new EngineSpatialSession(spatial, crowd, spatial.CreateSession(config), options.WalkedApart ? spatial.CreateSession(config) : null);
    }

    /// <summary>Returns the underlying Engine <see cref="SpatialSession"/> if <paramref name="session"/> was opened by this backend.</summary>
    public static SpatialSession? NativeSessionOf(ISpatialSession? session) =>
        session is EngineSpatialSession engineSession ? engineSession.NativeSession : null;

    /// <summary>The Engine session bodies walk in, where it is one of its own (<see cref="SpatialSessionOptions.WalkedApart"/>); else null.</summary>
    public static SpatialSession? NativeWalkedOf(ISpatialSession? session) =>
        session is EngineSpatialSession engineSession ? engineSession.NativeWalked : null;

    /// <summary>Binds live voxel smoke/water (<paramref name="place"/>) and <paramref name="fire"/> glare dangers to the session's Engine crowd.</summary>
    public static void SetCrowdDangers(ISpatialSession? session, VoxelPlace? place, Fire? fire)
    {
        if (session is EngineSpatialSession engineSession)
        {
            engineSession.SetDangers(place, fire);
        }
    }

    /// <summary>Clears any bound voxel/fire danger handles from the session's Engine crowd before those handles are disposed.</summary>
    public static void ClearCrowdDangers(ISpatialSession? session)
    {
        if (session is EngineSpatialSession engineSession)
        {
            engineSession.SetDangers(null, null);
        }
    }

    /// <param name="session">What is shown, and what lines of sight and shots meet.</param>
    /// <param name="walked">What bodies and their routes meet, or null for <paramref name="session"/> itself.</param>
    private sealed class EngineSpatialSession(ISpatialService spatial, ICrowdService? crowdService, SpatialSession session, SpatialSession? walked) : ISpatialSession
    {
        private readonly Dictionary<ulong, string> _partSurfaces = [];
        private readonly SpatialSession _walked = walked ?? session;
        private readonly SpatialSession[] _all = walked is null ? [session] : [session, walked];
        private Crowd? _crowd;
        private VoxelPlace? _dangerPlace;
        private Fire? _dangerFire;
        private CrowdWalker[] _walkerBuffer = new CrowdWalker[64];
        private ulong _navGridId;
        private bool _navDeferredPending;
        private bool _navInstalled;
        private bool _disposed;

        internal SpatialSession? NativeSession => _disposed ? null : session;

        internal SpatialSession? NativeWalked => _disposed ? null : walked;

        public void ReplaceCollision(SpatialCollisionMesh mesh)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(mesh);
            _partSurfaces.Clear();

            if (mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0)
            {
                foreach (SpatialSession each in _all)
                {
                    spatial.ReplaceCollision(new CollisionReplaceRequest(
                        each,
                        ReadOnlyMemory<StaticMeshAsset>.Empty,
                        ReadOnlyMemory<Vector3>.Empty,
                        ReadOnlyMemory<Triangle>.Empty,
                        ReadOnlyMemory<StaticMeshInstance>.Empty));
                }

                return;
            }

            Vector3[] positions = new Vector3[mesh.Vertices.Count];
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                SpatialVec3 v = mesh.Vertices[i];
                positions[i] = new Vector3((float)v.X, (float)v.Y, (float)v.Z);
            }

            Triangle[] localTriangles = new Triangle[mesh.Triangles.Count];
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                SpatialTriangle t = mesh.Triangles[i];
                localTriangles[i] = new Triangle(t.A, t.B, t.C);
            }

            IReadOnlyList<SpatialCollisionPart> parts = mesh.Parts.Count > 0
                ? mesh.Parts
                : [new SpatialCollisionPart(0, (uint)mesh.Vertices.Count, 0, (uint)mesh.Triangles.Count)];

            StaticMeshAsset[] assets = new StaticMeshAsset[parts.Count];
            StaticMeshInstance[] instances = new StaticMeshInstance[parts.Count];
            Transform identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

            for (int i = 0; i < parts.Count; i++)
            {
                SpatialCollisionPart part = parts[i];
                ulong id = part.PartId != 0 ? part.PartId : (ulong)(i + 1);
                assets[i] = new StaticMeshAsset(id, part.VertexStart, part.VertexCount, part.TriangleStart, part.TriangleCount);
                instances[i] = new StaticMeshInstance(id, id, identity);
                if (!string.IsNullOrEmpty(part.SurfaceId))
                {
                    _partSurfaces[id] = part.SurfaceId;
                }

                uint end = part.TriangleStart + part.TriangleCount;
                for (uint ti = part.TriangleStart; ti < end; ti++)
                {
                    Triangle t = localTriangles[ti];
                    localTriangles[ti] = new Triangle(t.A - part.VertexStart, t.B - part.VertexStart, t.C - part.VertexStart);
                }
            }

            foreach (SpatialSession each in _all)
            {
                spatial.ReplaceCollision(new CollisionReplaceRequest(each, assets, positions, localTriangles, instances));
            }
        }

        public void ApplyCollisionResidency(SpatialCollisionResidency update)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(update);

            ulong[] removed = update.RemovePartIds.Count > 0 ? update.RemovePartIds.ToArray() : [];
            foreach (ulong removedId in removed)
            {
                _partSurfaces.Remove(removedId);
            }

            Vector3[] positions = new Vector3[update.Vertices.Count];
            for (int i = 0; i < update.Vertices.Count; i++)
            {
                SpatialVec3 v = update.Vertices[i];
                positions[i] = new Vector3((float)v.X, (float)v.Y, (float)v.Z);
            }

            Triangle[] localTriangles = new Triangle[update.Triangles.Count];
            for (int i = 0; i < update.Triangles.Count; i++)
            {
                SpatialTriangle t = update.Triangles[i];
                localTriangles[i] = new Triangle(t.A, t.B, t.C);
            }

            StaticMeshAsset[] assets = new StaticMeshAsset[update.UpsertParts.Count];
            StaticMeshInstance[] instances = new StaticMeshInstance[update.UpsertParts.Count];
            Transform identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

            for (int i = 0; i < update.UpsertParts.Count; i++)
            {
                SpatialCollisionPart part = update.UpsertParts[i];
                ulong id = part.PartId != 0
                    ? part.PartId
                    : throw new ArgumentException("ApplyCollisionResidency requires an explicit non-zero PartId on every upserted part.", nameof(update));
                assets[i] = new StaticMeshAsset(id, part.VertexStart, part.VertexCount, part.TriangleStart, part.TriangleCount);
                instances[i] = new StaticMeshInstance(id, id, identity);
                if (!string.IsNullOrEmpty(part.SurfaceId))
                {
                    _partSurfaces[id] = part.SurfaceId;
                }
                else
                {
                    _partSurfaces.Remove(id);
                }

                uint end = part.TriangleStart + part.TriangleCount;
                for (uint ti = part.TriangleStart; ti < end; ti++)
                {
                    Triangle t = localTriangles[ti];
                    localTriangles[ti] = new Triangle(t.A - part.VertexStart, t.B - part.VertexStart, t.C - part.VertexStart);
                }
            }

            foreach (SpatialSession each in _all)
            {
                spatial.ApplyCollisionResidency(new CollisionResidencyRequest(
                    each,
                    assets,
                    positions,
                    localTriangles,
                    instances,
                    removed,
                    removed));
            }
        }

        public SpatialStepResult ProposeCharacterStep(
            SpatialVec3 bodyCenter,
            SpatialContinuation continuation,
            SpatialStepCommand command,
            SpatialSessionOptions options)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            CharacterControllerConfig engine = spatial.DefaultCharacterControllerConfig();
            float scale = options.Height / Math.Max(0.1f, engine.Shape.StandingHeight);
            float L(float v) => v * scale;
            float walkBasis = Math.Max(options.WalkSpeed, options.StrafeSpeed);
            float speedRatio = walkBasis / Math.Max(0.1f, engine.Ground.ForwardSpeed);
            float groundAccel = options.GroundAcceleration ?? Math.Max(engine.Ground.Acceleration * speedRatio, walkBasis * 8f);
            float groundBraking = options.GroundBraking ?? Math.Max(engine.Ground.Braking * speedRatio, walkBasis * 10f);
            float groundFriction = options.GroundFriction ?? Math.Max(engine.Ground.Friction, 8f);
            float stopSpeed = Math.Max(engine.Ground.StopSpeed * speedRatio, walkBasis * 0.2f);

            CharacterControllerConfig controller = engine with
            {
                Shape = BuildCharacterShape(engine.Shape, options, scale),
                Ground = engine.Ground with
                {
                    ForwardSpeed = (float)(options.WalkSpeed * command.SpeedScale),
                    BackwardSpeed = (float)(options.WalkSpeed * command.SpeedScale),
                    StrafeSpeed = (float)(options.StrafeSpeed * command.SpeedScale),
                    Acceleration = groundAccel,
                    Braking = groundBraking,
                    Friction = groundFriction,
                    StopSpeed = stopSpeed,
                },
                Air = engine.Air with
                {
                    MaximumSpeed = (float)(options.MaxSpeed * Math.Max(0.25, command.SpeedScale)),
                    Acceleration = L(engine.Air.Acceleration) * Math.Max(0.1f, options.AirControl / 0.35f),
                    Braking = L(engine.Air.Braking),
                    WishSpeedCap = L(engine.Air.WishSpeedCap),
                },
                Vertical = engine.Vertical with
                {
                    Gravity = options.Gravity,
                    TerminalRiseSpeed = L(engine.Vertical.TerminalRiseSpeed),
                    TerminalFallSpeed = L(engine.Vertical.TerminalFallSpeed),
                    JumpSpeed = (float)(options.JumpSpeed * command.JumpScale),
                },
                Surface = engine.Surface with
                {
                    SteepSlideAcceleration = L(engine.Surface.SteepSlideAcceleration),
                    SteepSlideSpeed = L(engine.Surface.SteepSlideSpeed),
                    MaximumStepHeight = options.StepHeight,
                    MinimumStepWidth = L(engine.Surface.MinimumStepWidth),
                    FloorSnapDistance = L(engine.Surface.FloorSnapDistance),
                    FloorSnapSpeedLimit = L(engine.Surface.FloorSnapSpeedLimit),
                },
                Recovery = engine.Recovery with
                {
                    MaximumDistance = L(engine.Recovery.MaximumDistance),
                    MaximumSpeed = L(engine.Recovery.MaximumSpeed),
                    NormalNudge = L(engine.Recovery.NormalNudge),
                    UnresolvedTolerance = L(engine.Recovery.UnresolvedTolerance),
                },
                Platform = engine.Platform with
                {
                    CrushTolerance = L(engine.Platform.CrushTolerance),
                },
                Solver = engine.Solver with
                {
                    MaximumDisplacementPerStep = Math.Max(L(engine.Solver.MaximumDisplacementPerStep), options.MaxSpeed * (float)Math.Max(1.0, command.SpeedScale) * (float)command.StepSeconds * 2f),
                },
            };

            CharacterMotion motion = continuation.HostState is CharacterMotion hostMotion
                ? hostMotion with { PeakY = continuation.PeakY, FallOriginY = continuation.FallOriginY }
                : default;
            if (motion.Grounded)
            {
                // The Engine keeps what carried it last. On the ground that ends with what gave it.
                motion = motion with { ExternalVelocity = Vector3.Zero };
            }

            CharacterMovementRequest movement = default;
            if (command.Flying)
            {
                movement = new CharacterMovementRequest(
                    CharacterMovementMode.Flying,
                    (float)command.Vertical,
                    (float)command.FlightSpeed,
                    (float)command.FlightAcceleration,
                    (float)command.FlightDrag,
                    Vector3.Zero,
                    Vector3.Zero,
                    GravityScale: 0,
                    Buoyancy: 0,
                    ClimbReach: 0);
            }

            CharacterControllerCommand ctrlCmd = new(
                Movement: movement,
                PlanarIntent: new Vector2((float)command.Strafe, (float)command.Forward),
                HeadingYawRadians: (float)command.HeadingYawRadians,
                JumpPressed: command.JumpPressed,
                JumpHeld: command.JumpHeld,
                CrouchRequested: command.Crouch,
                ExternalVelocity: new Vector3((float)command.Along.X, (float)command.Along.Y, (float)command.Along.Z),
                ExternalImpulse: Vector3.Zero,
                StepSeconds: (float)command.StepSeconds,
                Sequence: command.Sequence);

            CharacterMeshInstance[] movingMeshes = command.MovingMeshes is { Count: > 0 } moving
                ? moving.Select(m => new CharacterMeshInstance(
                    m.InstanceId,
                    m.EntityId,
                    new Vector3((float)m.LinearVelocity.X, (float)m.LinearVelocity.Y, (float)m.LinearVelocity.Z),
                    new Vector3((float)m.AngularVelocity.X, (float)m.AngularVelocity.Y, (float)m.AngularVelocity.Z))).ToArray()
                : [];

            CharacterStepReceipt receipt;
            try
            {
                receipt = spatial.ProposeCharacterStep(new CharacterStepRequest(
                    _walked,
                    new Vector3((float)bodyCenter.X, (float)bodyCenter.Y, (float)bodyCenter.Z),
                    motion,
                    default,
                    ReadOnlyMemory<CharacterObstacle>.Empty,
                    movingMeshes,
                    controller,
                    ctrlCmd));
            }
            catch (EngineCallException error) when (StepRefusal(error) is not null)
            {
                return new SpatialStepResult(
                    PositionBefore: bodyCenter,
                    PositionAfter: bodyCenter,
                    Displacement: default,
                    Grounded: continuation.Grounded,
                    GroundContact: false,
                    StepUp: false,
                    BlockedHorizontal: true,
                    BlockedCeiling: false,
                    GroundPoint: null,
                    SurfaceId: null,
                    Continuation: continuation,
                    Refusal: StepRefusal(error));
            }

            string? surfaceId = null;
            SpatialVec3? groundPoint = null;
            Vector3? probePoint = receipt.Ground.Present
                ? receipt.Ground.Point
                : receipt.Motion.Grounded
                    ? receipt.Transform.Translation - new Vector3(0f, options.Height * 0.5f, 0f)
                    : null;
            if (probePoint is Vector3 gp)
            {
                groundPoint = new SpatialVec3(gp.X, gp.Y, gp.Z);
                if (_partSurfaces.Count > 0)
                {
                    SpatialHit groundHit = spatial.CastSegment(new SpatialSegmentCastRequest(
                        _walked,
                        gp + new Vector3(0f, 0.12f, 0f),
                        gp - new Vector3(0f, 0.12f, 0f),
                        new SpatialQueryFilter(0, 0),
                        ReadOnlyMemory<SpatialEntityCollider>.Empty,
                        ReadOnlyMemory<ulong>.Empty,
                        ReadOnlyMemory<SpatialEntityCollider>.Empty));
                    if (groundHit.Present && groundHit.Kind == SpatialHitKind.StaticMesh && _partSurfaces.TryGetValue(groundHit.Instance, out string? foundSurface))
                    {
                        surfaceId = foundSurface;
                    }
                }
            }

            CharacterMotion nextMotion = receipt.Motion;
            float invDt = 1f / (float)Math.Max(1e-5, command.StepSeconds);
            Vector3 stepVelocity = receipt.Displacement * invDt;
            SpatialContinuation nextCont = new(
                stepVelocity.X,
                stepVelocity.Y,
                stepVelocity.Z,
                nextMotion.Grounded,
                nextMotion.PeakY,
                nextMotion.FallOriginY,
                HasData: true,
                HostState: nextMotion);

            bool groundContact = receipt.Contact is { Present: true, Kind: CharacterContactKind.Ground };
            bool stepUp = receipt.Step is { Present: true, Attempted: true, Accepted: true, Rise: > 0 };
            bool blockedHoriz = (receipt.BlockFlags & CharacterBlockFlags.Wall) != 0;
            bool blockedCeil = (receipt.BlockFlags & CharacterBlockFlags.Ceiling) != 0;

            return new SpatialStepResult(
                PositionBefore: ToVec3(receipt.TransformBefore.Translation),
                PositionAfter: ToVec3(receipt.Transform.Translation),
                Displacement: ToVec3(receipt.Displacement),
                Grounded: nextMotion.Grounded,
                GroundContact: groundContact,
                StepUp: stepUp,
                BlockedHorizontal: blockedHoriz,
                BlockedCeiling: blockedCeil,
                GroundPoint: groundPoint,
                SurfaceId: surfaceId,
                Continuation: nextCont);
        }

        /// <summary>
        /// Why the Engine can't step a body from where it stands, or null for any other error. The Engine leaves what to
        /// do about a body its bounded recovery can't free to the product (its C# lifecycle guide).
        /// </summary>
        private static string? StepRefusal(EngineCallException error)
        {
            foreach (EngineDiagnostic diagnostic in error.Diagnostics.Span)
            {
                switch (diagnostic.Code)
                {
                    case "unresolved-character-controller-penetration":
                        return "stuck inside solid geometry";
                    case "character-controller-platform-crush":
                        return "caught between something moving and solid geometry";
                }
            }

            return null;
        }

        public IReadOnlyList<SpatialPartContact> SweepCapsule(SpatialVec3 from, SpatialVec3 to, double radius, double height)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Vector3 toCap = new(0f, (float)Math.Max(0.0, (height * 0.5) - radius), 0f);
            SpatialContactResult result = spatial.SweepContacts(SpatialContactQueryRequest.Sweep(
                _walked,
                SpatialShape.Capsule(-toCap, toCap, radius),
                SpatialPose.At(new Vector3((float)from.X, (float)from.Y, (float)from.Z)),
                SpatialPose.At(new Vector3((float)to.X, (float)to.Y, (float)to.Z))));
            List<SpatialPartContact> parts = [];
            foreach (SpatialContact contact in result.Contacts.Span)
            {
                if (contact.Kind == SpatialHitKind.StaticMesh)
                {
                    parts.Add(new SpatialPartContact(contact.Instance, contact.Fraction, contact.StartSolid));
                }
            }

            return parts;
        }

        public SpatialSegmentHit CastSegment(SpatialVec3 from, SpatialVec3 to)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Vector3 a = new((float)from.X, (float)from.Y, (float)from.Z);
            Vector3 b = new((float)to.X, (float)to.Y, (float)to.Z);
            if (Vector3.DistanceSquared(a, b) < 1e-10f)
            {
                return new SpatialSegmentHit(false, to, new SpatialVec3(0, 1, 0), 0);
            }

            SpatialHit hit = spatial.CastSegment(new SpatialSegmentCastRequest(
                session,
                a,
                b,
                new SpatialQueryFilter(0, 0),
                ReadOnlyMemory<SpatialEntityCollider>.Empty,
                ReadOnlyMemory<ulong>.Empty,
                ReadOnlyMemory<SpatialEntityCollider>.Empty));
            if (!hit.Present)
            {
                return new SpatialSegmentHit(false, to, new SpatialVec3(0, 1, 0), Vector3.Distance(a, b));
            }

            string? surfaceId = hit.Kind == SpatialHitKind.StaticMesh && _partSurfaces.TryGetValue(hit.Instance, out string? found)
                ? found
                : null;
            return new SpatialSegmentHit(
                true,
                ToVec3(hit.Point),
                ToVec3(hit.Normal),
                hit.Distance,
                surfaceId);
        }

        public bool BuildNavigation(SpatialNavConfig config, SpatialSessionOptions bodyOptions)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(bodyOptions);

            CollisionNavigationConfig defaults = spatial.DefaultCollisionNavigationConfig();
            CharacterControllerConfig engine = spatial.DefaultCharacterControllerConfig();
            float scale = bodyOptions.Height / Math.Max(0.1f, engine.Shape.StandingHeight);
            CharacterControllerConfig body = engine with
            {
                Shape = BuildCharacterShape(engine.Shape, bodyOptions, scale),
                Surface = engine.Surface with
                {
                    MaximumStepHeight = bodyOptions.StepHeight,
                },
            };

            double navScale = bodyOptions.Height / Math.Max(0.1, defaults.Character.Shape.StandingHeight);
            double cellSize = Math.Max(0.25, config.CellSize);
            CollisionNavigationConfig navConfig = defaults with
            {
                CellSize = cellSize,
                MaximumCells = Math.Max(1024u, config.MaxCells),
                Character = body,
                MaximumDrop = body.Surface.MaximumStepHeight,
                VerticalSearchCells = Math.Max(1u, (uint)Math.Ceiling(body.Surface.MaximumStepHeight / cellSize)),
                SnapAbove = defaults.SnapAbove * navScale,
                SnapBelow = defaults.SnapBelow * navScale,

                // A body pressed against something stands beside the nearest cell a route can start from.
                SnapAcross = bodyOptions.Radius,
            };

            Vector3 min = new((float)config.Min.X, (float)(config.Min.Y - cellSize), (float)config.Min.Z);
            Vector3 max = new((float)config.Max.X, (float)(config.Max.Y + bodyOptions.Height), (float)config.Max.Z);

            _navGridId = navConfig.GridId;
            try
            {
                CollisionNavigationReplaceReceipt receipt = spatial.ReplaceCollisionNavigation(
                    new CollisionNavigationReplaceRequest(_walked, min, max, navConfig, config.Deferred));
                if (receipt.Pending)
                {
                    _navDeferredPending = true;
                    return _navInstalled;
                }

                _navDeferredPending = false;
                _navInstalled = receipt.WalkableCellCount > 0;
                return _navInstalled;
            }
            catch (EngineCallException error) when (error.Diagnostics.Span.ToArray().Any(d => d.Code == "CSHARP_COLLISION_NAVIGATION_BUDGET"))
            {
                _navDeferredPending = false;
                return _navInstalled;
            }
        }

        public bool IsNavigationPending
        {
            get
            {
                if (_disposed || !_navDeferredPending)
                {
                    return false;
                }

                CollisionNavigationReadout readout = spatial.ReadCollisionNavigation(new CollisionNavigationReadRequest(_walked, _navGridId));
                if (readout.Pending)
                {
                    return true;
                }

                _navDeferredPending = false;
                if (!readout.Refused)
                {
                    _navInstalled = readout.Installed.WalkableCellCount > 0;
                }

                return false;
            }
        }

        public bool HasInstalledNavigation
        {
            get
            {
                _ = IsNavigationPending;
                return _navInstalled;
            }
        }

        public SpatialNavStep EvaluateNavigationStep(SpatialVec3 fromGround, SpatialVec3 toGround, double steeringStep = 1.0, uint steeringBudget = 256)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NavigationStepResult nav = spatial.EvaluateNavigationStep(new NavigationStepRequest(
                _walked,
                new Vector3((float)fromGround.X, (float)fromGround.Y, (float)fromGround.Z),
                new Vector3((float)toGround.X, (float)toGround.Y, (float)toGround.Z),
                (float)Math.Max(0.1, steeringStep),
                Math.Max(16u, steeringBudget)));
            return new SpatialNavStep(
                nav.Outcome == NavigationPathOutcome.Reached,
                ToVec3(nav.NextWaypoint),
                nav.Outcome.ToString());
        }

        public void SetNavigationAreas(IReadOnlyList<SpatialNavArea> areas, IReadOnlyList<ulong> removedIds, ulong gridId = 0)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (areas.Count == 0 && removedIds.Count == 0)
            {
                return;
            }

            NavigationArea[] converted = areas.Count == 0 ? [] : new NavigationArea[areas.Count];
            for (int i = 0; i < areas.Count; i++)
            {
                SpatialNavArea a = areas[i];
                Vector3 min = new((float)a.Min.X, (float)a.Min.Y, (float)a.Min.Z);
                Vector3 max = new((float)a.Max.X, (float)a.Max.Y, (float)a.Max.Z);
                converted[i] = a.Kind switch
                {
                    SpatialNavAreaKind.Closed => NavigationArea.Closed(a.Id, min, max),
                    SpatialNavAreaKind.Solid => NavigationArea.Solid(a.Id, min, max, (float)a.TurnRadians),
                    _ => NavigationArea.Dear(a.Id, min, max, Math.Max(1u, a.TraversalCost)),
                };
            }

            ulong[] removed = removedIds.Count == 0 ? [] : removedIds.ToArray();
            spatial.SetNavigationAreas(new NavigationAreasRequest(_walked, converted, removed, gridId != 0 ? gridId : _navGridId));
        }

        public bool HasCrowd => !_disposed && crowdService is not null;

        public bool EnsureCrowd()
        {
            if (_disposed || crowdService is null)
            {
                return false;
            }

            if (_crowd is not null)
            {
                return true;
            }

            _crowd = CrowdConvenience.Create(crowdService, _walked, CrowdStepping.Product);
            if (_dangerPlace is not null || _dangerFire is not null)
            {
                ApplyDangers();
            }

            return true;
        }

        internal void SetDangers(VoxelPlace? place, Fire? fire)
        {
            if (_disposed)
            {
                return;
            }

            _dangerPlace = place;
            _dangerFire = fire;
            if (_crowd is not null && crowdService is not null)
            {
                ApplyDangers();
            }
        }

        private void ApplyDangers()
        {
            if (_crowd is null || crowdService is null)
            {
                return;
            }

            VoxelPlace[] places = _dangerPlace is not null ? [_dangerPlace] : [];
            Fire[] fires = _dangerFire is not null ? [_dangerFire] : [];
            crowdService.SetDangers(new CrowdDangersRequest(_crowd, places, fires));
        }

        public void SetCrowdBodies(IReadOnlyList<SpatialCrowdBody> bodies, IReadOnlyList<ulong> removedIds)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null || (bodies.Count == 0 && removedIds.Count == 0))
            {
                return;
            }

            CrowdBody[] converted = bodies.Count == 0 ? [] : new CrowdBody[bodies.Count];
            for (int i = 0; i < bodies.Count; i++)
            {
                SpatialCrowdBody b = bodies[i];
                CrowdMover mover = b.Mover switch
                {
                    SpatialCrowdMover.Product => CrowdMover.Product,
                    SpatialCrowdMover.Steered => CrowdMover.Steered,
                    _ => CrowdMover.Crowd,
                };
                converted[i] = new CrowdBody(
                    b.Id,
                    new Vector3((float)b.Position.X, (float)b.Position.Y, (float)b.Position.Z),
                    (float)b.YawRadians,
                    Math.Max(0.05f, b.Radius),
                    Math.Max(0f, b.Length),
                    Math.Max(0.2f, b.Height),
                    Math.Max(0.05f, b.Speed),
                    Math.Max(0.1f, b.Weight),
                    Math.Max(0f, b.Room),
                    Math.Clamp(b.Narrows, 0f, 1f),
                    Math.Max(0.5f, b.Acceleration),
                    b.GridId != 0 ? b.GridId : _navGridId,
                    b.Leaps,
                    mover);
            }

            ulong[] removed = removedIds.Count == 0 ? [] : removedIds.ToArray();
            crowdService.SetBodies(new CrowdBodiesRequest(_crowd, converted, removed));
        }

        public void SetCrowdGoals(IReadOnlyList<SpatialCrowdGoal> goals)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null || goals.Count == 0)
            {
                return;
            }

            CrowdGoal[] converted = new CrowdGoal[goals.Count];
            for (int i = 0; i < goals.Count; i++)
            {
                SpatialCrowdGoal g = goals[i];
                Vector3 pt = new((float)g.Point.X, (float)g.Point.Y, (float)g.Point.Z);
                CrowdAim aim = g.Aim switch
                {
                    SpatialCrowdAim.Go => CrowdAim.Go,
                    SpatialCrowdAim.Follow => CrowdAim.Follow,
                    SpatialCrowdAim.Flee => CrowdAim.Flee,
                    SpatialCrowdAim.Nearest => CrowdAim.Nearest,
                    _ => CrowdAim.Stand,
                };
                converted[i] = new CrowdGoal(
                    g.Id,
                    aim,
                    pt,
                    g.Whom,
                    Math.Max(0f, g.Distance),
                    g.Right,
                    g.Faces,
                    (float)g.YawRadians,
                    g.AtFullSpeed);
            }

            CrowdConvenience.SetGoals(crowdService, _crowd, converted);
        }

        public void PlaceCrowdBodies(IReadOnlyList<SpatialCrowdPlace> places)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null || places.Count == 0)
            {
                return;
            }

            CrowdPlace[] converted = new CrowdPlace[places.Count];
            for (int i = 0; i < places.Count; i++)
            {
                SpatialCrowdPlace p = places[i];
                converted[i] = new CrowdPlace(
                    p.Id,
                    new Vector3((float)p.Position.X, (float)p.Position.Y, (float)p.Position.Z),
                    new Vector3((float)p.Velocity.X, (float)p.Velocity.Y, (float)p.Velocity.Z),
                    (float)p.YawRadians);
            }

            crowdService.Place(new CrowdPlacesRequest(_crowd, converted));
        }

        public void SetCrowdPoints(ulong pointSetId, IReadOnlyList<SpatialVec3> points)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null)
            {
                return;
            }

            Vector3[] converted = points.Count == 0 ? [] : new Vector3[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                converted[i] = new Vector3((float)points[i].X, (float)points[i].Y, (float)points[i].Z);
            }

            CrowdConvenience.SetPoints(crowdService, _crowd, pointSetId, converted);
        }

        public void SetCrowdIgnoredAreas(ulong bodyId, IReadOnlyList<ulong> areaIds)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null)
            {
                return;
            }

            ulong[] converted = areaIds.Count == 0 ? [] : areaIds.ToArray();
            CrowdConvenience.SetIgnoredAreas(crowdService, _crowd, bodyId, converted);
        }

        public void SetCrowdFocus(SpatialVec3 point, float near = 24f, float far = 48f)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null)
            {
                return;
            }

            CrowdConvenience.SetFocus(crowdService, _crowd, new Vector3((float)point.X, (float)point.Y, (float)point.Z), near, far);
        }

        public void StepCrowd(float seconds)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null || seconds <= 0f)
            {
                return;
            }

            CrowdConvenience.Step(crowdService, _crowd, seconds);
        }

        public IReadOnlyList<SpatialCrowdWalker> ReadCrowdWalkers()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (crowdService is null || _crowd is null)
            {
                return [];
            }

            ReadOnlyMemory<CrowdWalker> raw = crowdService.ReadWalkers(_crowd, _walkerBuffer);
            if (raw.Length > _walkerBuffer.Length)
            {
                _walkerBuffer = new CrowdWalker[Math.Max(raw.Length, _walkerBuffer.Length * 2)];
            }

            ReadOnlySpan<CrowdWalker> span = raw.Span;
            SpatialCrowdWalker[] output = new SpatialCrowdWalker[span.Length];
            for (int i = 0; i < span.Length; i++)
            {
                CrowdWalker w = span[i];
                SpatialCrowdState state = w.State switch
                {
                    CrowdState.Walks => SpatialCrowdState.Walks,
                    CrowdState.Waits => SpatialCrowdState.Waits,
                    CrowdState.NoWay => SpatialCrowdState.NoWay,
                    CrowdState.Leaps => SpatialCrowdState.Leaps,
                    CrowdState.Afloat => SpatialCrowdState.Afloat,
                    _ => SpatialCrowdState.Stands,
                };
                output[i] = new SpatialCrowdWalker(
                    w.Id,
                    ToVec3(w.Position),
                    ToVec3(w.Velocity),
                    w.YawRadians,
                    state,
                    w.HeldSeconds,
                    w.DistanceLeft,
                    w.Sideways,
                    w.Smoke,
                    w.Glare,
                    w.WaterDepth);
            }

            return output;
        }

        private static CharacterShapeConfig BuildCharacterShape(CharacterShapeConfig defaults, SpatialSessionOptions options, float scale)
        {
            float radius = Math.Max(0.05f, options.Radius);
            float standingHeight = Math.Max(options.Height, (radius * 2f) + 0.08f);
            float minCrouched = Math.Min(standingHeight * 0.95f, (radius * 2f) + 0.04f);
            float maxCrouched = Math.Max(minCrouched, standingHeight - 0.02f);
            float crouchedHeight = Math.Clamp(defaults.CrouchedHeight * scale, minCrouched, maxCrouched);
            return defaults with
            {
                StandingHeight = standingHeight,
                CrouchedHeight = crouchedHeight,
                Radius = radius,
                ContactSkin = Math.Clamp(defaults.ContactSkin * scale, 0.001f, Math.Max(0.002f, radius * 0.25f)),
                ClearancePadding = Math.Clamp(defaults.ClearancePadding * scale, 0.001f, Math.Max(0.002f, radius * 0.25f)),
            };
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dangerPlace = null;
            _dangerFire = null;
            _crowd?.Dispose();
            _crowd = null;
            foreach (SpatialSession each in _all)
            {
                each.Dispose();
            }
        }

        private static SpatialVec3 ToVec3(Vector3 v) => new(v.X, v.Y, v.Z);
    }
}
