using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Domains;

/// <summary>Play fact emitted when the party moves or turns in a continuous 3D area.</summary>
/// <param name="Walked">Whether it went there itself: false when water, a blast or a fall took it.</param>
public sealed record ContinuousMovedFact(
    string AreaId,
    double X,
    double Y,
    double Z,
    double Yaw,
    double Pitch,
    bool Grounded,
    bool Flying,
    string? SurfaceId,
    bool Walked = true) : PlayFact
{
    public override string Kind => "continuous_moved";

    public override string Describe()
    {
        string mode = Flying ? ", flying" : Grounded ? "" : ", airborne";
        string surface = string.IsNullOrEmpty(SurfaceId) ? "" : $", on {SurfaceId}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Pose [{X:F2}, {Y:F2}, {Z:F2}] yaw {Yaw:F1}° pitch {Pitch:F1}°{mode}{surface}.");
    }
}

/// <summary>
/// Built-in continuous 3D spatial world domain: Engine-backed <c>ISpatialService</c> movement,
/// slopes, step-up, wall-sliding, gravity, falling hooks, jump/leap multipliers, surface rules,
/// flight mode (ceiling + indoor restriction), free-look yaw/pitch pose, held inputs, and
/// deterministic CLI commands (<c>move</c>, <c>turn</c>, <c>pitch</c>, <c>jump</c>, <c>leap</c>,
/// <c>fly</c>, <c>goto</c>, <c>pose</c>).
/// </summary>
public sealed class ContinuousWorldDomain : ITalesDomain
{
    public const string Kind = "continuous";

    private static readonly ContinuousPositionSection Section = new();

    public string Id => "continuous";

    public string Description => "Continuous 3D spatial world over Engine ISpatialService: smooth pose movement, slopes, collision, gravity, falling, surfaces, flight, and free-look camera.";

    public static ContinuousPoseState? Find(DomainState state) => state.Find(Section);

    public static ContinuousPoseState StateOf(DomainState state) => state.Get(Section);

    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public static bool IsActive(CampaignState state) =>
        Find(state.Domains) is { Active: true } pose && pose.Area == state.Area && ContinuousAreaConfig.IsContinuous(state.Area);

    public static bool IsMoveDirection(string word) =>
        word.ToLowerInvariant().Replace('-', '_') is "forward" or "back" or "strafe_left" or "strafe_right" or "up" or "down" or "north" or "south" or "east" or "west";

    /// <summary>Returns the party's live continuous pose when in a continuous area, else null.</summary>
    public static WorldPose? ActivePose(CampaignState state) =>
        Find(state.Domains) is { Active: true } pose && pose.Area == state.Area ? pose.Pose : null;

    /// <summary>Initializes or updates continuous pose whenever the party starts in or teleports to an area.</summary>
    public static void SyncOnPlace(CampaignState state, Definition area, Func<ContinuousAreaConfig, WorldPose> arrival)
    {
        if (Find(state.Domains) is not ContinuousPoseState poseState)
        {
            return;
        }

        if (!ContinuousAreaConfig.IsContinuous(area))
        {
            poseState.Deactivate();
            return;
        }

        poseState.Place(area, arrival(ContinuousAreaConfig.Read(area)));
        SyncGridPosition(state, area, poseState);
    }

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.SetCheck("area.continuous", CheckAreas);
        domain.RendererKind(new RendererKind(
            Kind,
            RendererSubject.Area,
            "Draws a continuous 3D area's inline \"continuous.geometry\" (floor plane, solid boxes, sloped ramps) for fixtures and prototypes."));
        domain.ClockStep(new ClockStep(ClockPhase.Movement, "continuous.movement", RunClockStep));
        domain.ClockActivity(new ClockActivityCheck("continuous.motion", context =>
            Find(context.State) is { Active: true } cp
            && (cp.PendingLeapScale is not null || (cp.StepsAdmitted > 0 && !cp.Grounded))));

        domain.Command(new MoveCommand());
        domain.Command(new StepStrideCommand());
        domain.Command(new MovementModeCommand());
        domain.Command(new TurnCommand());
        domain.Command(new PitchCommand());
        domain.Command(new JumpCommand());
        domain.Command(new LeapCommand());
        domain.Command(new FlyCommand());
        domain.Command(new GotoCommand());
        domain.Command(new PoseCommand());
        domain.Command(new ContinuousLookCommand());
        const string continuousSliceType = "{ area: string; x: number; y: number; z: number; yaw: number; pitch: number; grounded: boolean; flying: boolean; surface: string | null; movement_mode: string } | null";
        domain.ProjectionSlice(new ProjectionSlice("continuous", ProjectContinuous, continuousSliceType));
        foreach (string verb in new[] { "forward", "back", "left", "right", "around", "north", "east", "south", "west" })
        {
            domain.Command(new ContinuousStepAliasCommand(verb));
        }

        domain.Fact("continuous_moved", "The party's continuous 3D pose after a movement, turn, pitch, jump, or flight step.");
        domain.MovementStep(new MovementStep(MovementPhase.Visibility, "continuous.visibility", static (context, move) =>
        {
            if (!move.Continuous || !move.IsParty)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            AutomapDomain.SweepExplored(runner);
            WorldInteraction.ScanPassiveSecrets(runner, context.Dice, campaign.FactSink);
            WorldInteraction.ScanAutoPickups(runner, context.Dice, campaign.FactSink);
            return MovementOutcome.Continue;
        }));
    }

    internal static void SyncGridPosition(CampaignState state, Definition area, ContinuousPoseState pose)
    {
        state.Area = area;
        state.X = (int)Math.Floor(pose.X);
        state.Y = (int)Math.Floor(pose.Y);
        state.Facing = ContinuousAreaConfig.NearestFacing(pose.Yaw);
    }

    /// <summary>
    /// Moves the party, whom a blast threw, as fast as <paramref name="speed"/> for <paramref name="seconds"/>, through
    /// all that a step of its own runs into. False when something stopped it.
    /// </summary>
    internal static bool Shove(CampaignContext context, (double X, double Y) speed, double seconds)
    {
        const double stoppedShort = 0.5;
        CampaignRunner runner = context.Runner;
        ContinuousPoseState pose = StateOf(runner.State.Domains);
        if (!pose.Active || runner.SpatialBackend is null)
        {
            return false;
        }

        double pace = Math.Sqrt((speed.X * speed.X) + (speed.Y * speed.Y)), yaw = pose.Yaw * Math.PI / 180;
        (double east, double south) = (speed.X / pace, speed.Y / pace);
        (double x, double y) = (pose.X, pose.Y);
        return StepOnce(
                runner,
                forward: (east * Math.Sin(yaw)) - (south * Math.Cos(yaw)),
                strafe: (east * Math.Cos(yaw)) + (south * Math.Sin(yaw)),
                0,
                0,
                0,
                jumpPressed: false,
                jumpHeld: false,
                seconds,
                context.Dice,
                context.FactSink,
                emitMovedFact: true,
                speedMultiplier: pace / runner.Continuous.ConfigOf(runner.State.Area).WalkSpeed,
                thrown: true)
            && Math.Sqrt(Math.Pow(pose.X - x, 2) + Math.Pow(pose.Y - y, 2)) > pace * seconds * stoppedShort;
    }

    /// <summary>Runs one fixed-step Engine spatial step from held/explicit intent. Returns <c>true</c> when uninterrupted, or <c>false</c> if relocation (cross-area or same-area), pit, blocking choice/combat, or campaign end halted movement.</summary>
    internal static bool StepOnce(
        CampaignRunner runner,
        double forward,
        double strafe,
        double turnDeltaDegrees,
        double pitchDeltaDegrees,
        double vertical,
        bool jumpPressed,
        bool jumpHeld,
        double stepSeconds,
        DiceRoller dice,
        List<PlayFact> facts,
        bool emitMovedFact = true,
        double speedMultiplier = 1.0,
        bool thrown = false)
    {
        CampaignState state = runner.State;
        Definition area = state.Area;
        if (!ContinuousAreaConfig.IsContinuous(area))
        {
            return false;
        }

        ContinuousPoseState pose = StateOf(state.Domains);
        if (!pose.Active || pose.Area != area)
        {
            ContinuousAreaConfig initCfg = runner.Continuous.ConfigOf(area);
            pose.Place(area, new WorldPose(new WorldPoint(area.QualifiedId, state.X + 0.5, state.Y + 0.5, initCfg.Geometry?.FloorZ ?? 0.0), (int)state.Facing * 90.0));
        }

        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        ISpatialSession session = runner.Continuous.SyncPlaceCollision(area, out IReadOnlyList<SpatialMovingMesh> movingMeshes);

        // Apply turning and pitch before solving horizontal movement so the solver receives the new heading.
        if (turnDeltaDegrees != 0)
        {
            pose.Yaw = ContinuousAreaConfig.NormalizeYaw(pose.Yaw + turnDeltaDegrees);
        }

        if (pitchDeltaDegrees != 0)
        {
            pose.Pitch = Math.Clamp(pose.Pitch + pitchDeltaDegrees, config.PitchMin, config.PitchMax);
        }

        // In turn-based pacing: turning/pitching is always free, while horizontal/vertical movement is gated by phase & budget.
        bool wantsSpatialMove = Math.Abs(forward) > 1e-6 || Math.Abs(strafe) > 1e-6 || Math.Abs(vertical) > 1e-6 || jumpPressed;
        if (wantsSpatialMove && Tactics.TacticsPacing.MoveRefusal(runner) is string moveRefused)
        {
            SyncGridPosition(state, area, pose);
            if (emitMovedFact)
            {
                facts.Add(new RefusedFact(moveRefused));
            }

            return false;
        }

        // Check flight eligibility every step (mirrors PartyMotion: indoor areas forbid flight, guard may expire mid-air).
        bool mayFly = CanFlyNow(runner, area, config);
        if (!mayFly)
        {
            pose.Flying = false;
        }
        else if (!pose.Flying && (vertical > 0 || (vertical < 0 && !pose.Grounded)))
        {
            pose.Flying = true;
        }

        double commandedVertical = 0;
        bool commandedFlight = pose.Flying && config.Flight is not null;
        if (commandedFlight)
        {
            commandedVertical = vertical > 0 && pose.Z >= config.Flight!.Ceiling ? 0 : vertical;
        }

        // Surface multipliers from current surface + active transport + optional held-windup speed scale.
        Func<ContinuousSurfaceRule, bool> surfaceMatches = rule => SurfaceMatches(runner, area, rule);
        ContinuousSurfaceRule? currentSurface = config.ClassifySurface(pose.X, pose.Y, pose.Z, pose.SurfaceId, surfaceMatches);
        bool startedGrounded = pose.Grounded;
        bool startedPassable = IsSurfacePassable(runner, area, currentSurface);
        double surfaceSpeedScale = ResolveSurfaceSpeedScale(runner, area, currentSurface);
        double transportScale = thrown || commandedFlight ? 1.0 : runner.Grid.ActiveContinuousTransportSpeedScale();
        double holdScale = Tactics.TacticsDomain.ActiveHoldMoveSpeedScale(runner);
        Flows.Footing footing = pose.Flying ? Flows.Footing.Dry : Flows.FlowsDomain.Wading(runner, area, pose.Pose.Point);
        if (footing.Carried && Tactics.TacticalWorld.OpenReadOnly(new CampaignContext(runner, dice, facts), state.Clock.PresentMs) is Tactics.TacticalWorld world)
        {
            footing = world.PartyHeldUp(footing, stepSeconds);
        }

        double speedScale = surfaceSpeedScale * transportScale * Math.Max(0.1, speedMultiplier) * holdScale * footing.Speed;
        double surfaceJumpScale = currentSurface?.JumpScale ?? 1.0;
        double jumpScale = surfaceJumpScale * (pose.PendingLeapScale ?? 1.0);
        bool wantJump = !commandedFlight && (jumpPressed || pose.PendingLeapScale is not null);

        SpatialVec3 bodyCenter = ContinuousWorld.ToEngineBodyCenter(pose.Pose.Point, config.BodyCenterHeight);
        double headingRad = pose.Yaw * Math.PI / 180.0;
        SpatialStepCommand command = new(
            Forward: forward,
            Strafe: strafe,
            HeadingYawRadians: headingRad,
            Vertical: commandedVertical,
            JumpPressed: wantJump,
            JumpHeld: jumpHeld,
            Crouch: false,
            Flying: commandedFlight,
            FlightSpeed: config.Flight?.Speed ?? 0.0,
            FlightAcceleration: config.Flight?.Acceleration ?? 0.0,
            FlightDrag: config.Flight?.Drag ?? 0.0,
            StepSeconds: stepSeconds,
            SpeedScale: speedScale,
            JumpScale: jumpScale,
            Sequence: ++pose.Sequence,
            MovingMeshes: movingMeshes,
            // Whom a blast throws takes that step besides their own of this moment, in which the current has already had them.
            Along: pose.Grounded && !thrown ? new SpatialVec3(footing.AlongX, 0, footing.AlongY) : default);

        SpatialContinuation priorContinuation = pose.Continuation;
        int priorSteps = pose.StepsAdmitted;
        SpatialStepResult result = session.ProposeCharacterStep(bodyCenter, priorContinuation, command, config.ToSessionOptions());

        // Compute displacement from resolved Engine transform.
        WorldPoint before = ContinuousWorld.FromEngineBodyCenter(area.QualifiedId, result.PositionBefore, config.BodyCenterHeight);
        WorldPoint after = ContinuousWorld.FromEngineBodyCenter(area.QualifiedId, result.PositionAfter, config.BodyCenterHeight);
        double nextX = Math.Clamp(after.X, config.BoundsMin.X, config.BoundsMax.X);
        double nextY = Math.Clamp(after.Y, config.BoundsMin.Y, config.BoundsMax.Y);
        double nextZ = Math.Clamp(after.Z, config.BoundsMin.Z, config.BoundsMax.Z);

        // Clamp flying ceiling cleanly if overshoot occurred.
        if (commandedFlight && config.Flight is not null && nextZ > config.Flight.Ceiling)
        {
            nextZ = config.Flight.Ceiling;
        }

        // Classify resolved surface (keep previous surface while airborne).
        string? previousSurface = pose.SurfaceId;
        ContinuousSurfaceRule? resolvedSurface = null;
        if (result.GroundPoint is SpatialVec3 gp)
        {
            WorldPoint groundTales = ContinuousWorld.FromEnginePoint(area.QualifiedId, gp);
            resolvedSurface = config.ClassifySurface(groundTales.X, groundTales.Y, groundTales.Z, result.SurfaceId, surfaceMatches);
        }

        // Block grounded entry onto conditionally impassable surfaces when starting on a grounded passable surface.
        // Never revert airborne/falling steps so ending flight or descending from a jump over water lands cleanly instead of freezing in midair (R13294-3).
        if (!commandedFlight && startedPassable && startedGrounded)
        {
            ContinuousSurfaceRule? blockedSurface = null;
            ContinuousSurfaceRule? endpointCheckSurface = resolvedSurface
                ?? config.ClassifySurface(nextX, nextY, nextZ, result.SurfaceId, surfaceMatches);
            if (endpointCheckSurface is not null && !IsSurfacePassable(runner, area, endpointCheckSurface))
            {
                blockedSurface = endpointCheckSurface;
            }
            else if (Math.Abs(nextX - before.X) > 1e-6 || Math.Abs(nextY - before.Y) > 1e-6)
            {
                WorldPoint proposedEnd = new(area.QualifiedId, nextX, nextY, nextZ);
                blockedSurface = FindBlockedSurfaceAlongSegment(runner, area, config, before, proposedEnd, surfaceMatches);
            }

            if (blockedSurface is not null)
            {
                pose.X = before.X;
                pose.Y = before.Y;
                pose.Z = before.Z;
                pose.Continuation = priorContinuation with { VelocityX = 0f, VelocityZ = 0f, HostState = null };
                SyncGridPosition(state, area, pose);
                if (emitMovedFact && (Math.Abs(turnDeltaDegrees) > 1e-5 || Math.Abs(pitchDeltaDegrees) > 1e-5))
                {
                    facts.Add(new ContinuousMovedFact(area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId, Walked: false));
                }

                if (!thrown && !string.IsNullOrWhiteSpace(blockedSurface.Refusal))
                {
                    facts.Add(new RefusedFact(blockedSurface.Refusal));
                }

                return false;
            }
        }

        pose.X = nextX;
        pose.Y = nextY;
        pose.Z = nextZ;

        // Check fall landing before overwriting continuation.
        double landedFallHeight = 0;
        if (priorSteps > 0 && !priorContinuation.Grounded && result.Grounded)
        {
            if (pose.Leaping)
            {
                pose.Leaping = false;
            }
            else
            {
                double drop = priorContinuation.PeakY - result.PositionAfter.Y;
                if (drop > 0)
                {
                    landedFallHeight = drop;
                }
            }
        }

        SpatialContinuation nextContinuation = result.Continuation;
        if (commandedFlight)
        {
            float currentY = (float)(pose.Z + config.BodyCenterHeight);
            nextContinuation = nextContinuation with { PeakY = currentY, FallOriginY = currentY };
            if (commandedVertical <= 0 && result.GroundContact)
            {
                pose.Flying = false;
            }
        }

        if (pose.PendingLeapScale is not null)
        {
            pose.PendingLeapScale = null;
            pose.Leaping = !result.Grounded;
        }

        pose.Continuation = nextContinuation;
        pose.StepsAdmitted++;

        string? endpointSurfaceId = result.GroundPoint is not null
            ? (resolvedSurface?.Id ?? result.SurfaceId)
            : previousSurface;

        int prevCellX = state.X;
        int prevCellY = state.Y;
        SyncGridPosition(state, area, pose);

        bool changed = Math.Abs(after.X - before.X) > 1e-5
            || Math.Abs(after.Y - before.Y) > 1e-5
            || Math.Abs(after.Z - before.Z) > 1e-5
            || Math.Abs(turnDeltaDegrees) > 1e-5
            || Math.Abs(pitchDeltaDegrees) > 1e-5;
        if (emitMovedFact && changed)
        {
            facts.Add(new ContinuousMovedFact(area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, endpointSurfaceId, Walked: !thrown && (forward != 0 || strafe != 0)));
        }

        // Capture clamped solved endpoint before fall/surface/pipeline events so relocation detection compares against clamped pose.
        WorldPoint solvedEnd = new(area.QualifiedId, pose.X, pose.Y, pose.Z);

        // Trigger fall event if drop exceeded safe_height.
        if (landedFallHeight > 0 && config.Fall is ContinuousFallConfig fall && landedFallHeight > fall.SafeHeight)
        {
            pose.LastFallHeight = landedFallHeight;
            if (!string.IsNullOrEmpty(fall.HeightVar))
            {
                state.Variables[fall.HeightVar] = Value.Of((decimal)Math.Round(landedFallHeight, 3));
            }

            if (fall.EventPath is not null && runner.Rules.References.TryGetValue((area, fall.EventPath), out Definition? fallEvent))
            {
                runner.Chain.Run(fallEvent, dice, facts);
            }
        }

        long stepMsLong = Math.Max(1, (long)Math.Round(stepSeconds * 1000.0));
        double horizDx = solvedEnd.X - before.X;
        double horizDy = solvedEnd.Y - before.Y;
        double horizDist = Math.Sqrt((horizDx * horizDx) + (horizDy * horizDy));
        bool movedHorizontally = horizDist > 1e-6;
        bool interrupted = RelocatedFrom(runner, area, pose, solvedEnd.X, solvedEnd.Y, solvedEnd.Z)
            || runner.State.Ended
            || runner.IsAwaitingInput();

        if (!movedHorizontally)
        {
            if (result.GroundPoint is not null)
            {
                pose.SurfaceId = endpointSurfaceId;
            }

            if (!interrupted)
            {
                interrupted = ApplySurfaceEvents(runner, area, pose, previousSurface, resolvedSurface, stepMsLong, solvedEnd.X, solvedEnd.Y, solvedEnd.Z, dice, facts);
            }

            if (!interrupted)
            {
                PlaceMeshDomain.EvaluateTriggers(runner, area, pose.Pose, dice, facts, stepMsLong);
                interrupted = RelocatedFrom(runner, area, pose, solvedEnd.X, solvedEnd.Y, solvedEnd.Z)
                    || runner.State.Ended
                    || runner.IsAwaitingInput();
            }

            if (!interrupted)
            {
                AutomapDomain.SweepExplored(runner);
                WorldInteraction.ScanPassiveSecrets(runner, dice, facts);
                WorldInteraction.ScanAutoPickups(runner, dice, facts);
                interrupted = RelocatedFrom(runner, area, pose, solvedEnd.X, solvedEnd.Y, solvedEnd.Z)
                    || runner.State.Ended
                    || runner.IsAwaitingInput();
            }
        }
        else
        {
            double x0 = before.X;
            double y0 = before.Y;
            double z0 = before.Z;
            double x1 = solvedEnd.X;
            double y1 = solvedEnd.Y;
            double z1 = solvedEnd.Z;
            double dx = x1 - x0;
            double dy = y1 - y0;
            double dz = z1 - z0;
            double initialProgress = pose.StepDistanceProgress;
            double stepDist = config.StepDistance > 0 && double.IsFinite(config.StepDistance) ? config.StepDistance : 1.0;
            bool distanceMode = string.Equals(config.StepMode, "distance", StringComparison.Ordinal);
            bool cellMode = string.Equals(config.StepMode, "cell", StringComparison.Ordinal);
            int endCellX = state.X;
            int endCellY = state.Y;

            List<(int X, int Y)> visitedCells = [];
            int executedSteps = 0;
            double reachedT = 0.0;
            WorldPoint reachedPoint = before;

            if (!interrupted)
            {
                List<SegmentEvent> events = [];
                if (result.GroundPoint is not null)
                {
                    foreach (double surfT in FindSurfaceEntryParameters(config, before, solvedEnd, surfaceMatches))
                    {
                        events.Add(new SegmentEvent(surfT, SegmentEventKind.SurfaceEntry, 0, 0));
                    }
                }

                foreach ((double cellT, int cx, int cy) in GridExploration.TraceCrossedCellsWithT(x0, y0, x1, y1))
                {
                    events.Add(new SegmentEvent(cellT, SegmentEventKind.CellCross, cx, cy));
                }

                if (distanceMode)
                {
                    double totalProgress = initialProgress + horizDist;
                    int totalThresholds = (int)Math.Floor((totalProgress + 1e-9) / stepDist);
                    for (int k = 1; k <= totalThresholds; k++)
                    {
                        double thresholdT = Math.Clamp(((k * stepDist) - initialProgress) / horizDist, 0.0, 1.0);
                        events.Add(new SegmentEvent(thresholdT, SegmentEventKind.DistanceStep, 0, 0));
                    }
                }

                foreach (double trigT in PlaceMeshDomain.FindTriggerEntryParameters(runner, area, before, solvedEnd, config.BodyHeight, config.BoundsMin, config.BoundsMax))
                {
                    events.Add(new SegmentEvent(trigT, SegmentEventKind.TriggerEntry, 0, 0));
                }

                events.Add(new SegmentEvent(1.0, SegmentEventKind.SegmentEnd, endCellX, endCellY));
                events.Sort(static (a, b) =>
                {
                    int cmp = a.T.CompareTo(b.T);
                    return cmp != 0 ? cmp : ((int)a.Kind).CompareTo((int)b.Kind);
                });

                int currentCellX = (int)Math.Floor(x0);
                int currentCellY = (int)Math.Floor(y0);
                string? activeSurfaceId = previousSurface;
                double prevT = 0.0;
                WorldPoint prevPoint = before;
                int idx = 0;
                while (idx < events.Count)
                {
                    double stopT = events[idx].T;
                    bool hasSurfaceEntry = false;
                    bool hasCellCross = false;
                    int crossX = currentCellX;
                    int crossY = currentCellY;
                    bool hasDistanceStep = false;
                    bool isSegmentEnd = false;

                    // Merge co-located events at the same parametric T (within 1e-9), keeping distinct CellCross and DistanceStep passes separate.
                    while (idx < events.Count && Math.Abs(events[idx].T - stopT) <= 1e-9)
                    {
                        SegmentEvent ev = events[idx];
                        if (ev.Kind == SegmentEventKind.SurfaceEntry)
                        {
                            hasSurfaceEntry = true;
                        }
                        else if (ev.Kind == SegmentEventKind.CellCross)
                        {
                            if (hasCellCross)
                            {
                                break;
                            }

                            hasCellCross = true;
                            crossX = ev.CellX;
                            crossY = ev.CellY;
                        }
                        else if (ev.Kind == SegmentEventKind.DistanceStep)
                        {
                            if (hasDistanceStep)
                            {
                                break;
                            }

                            hasDistanceStep = true;
                        }
                        else if (ev.Kind == SegmentEventKind.SegmentEnd)
                        {
                            isSegmentEnd = true;
                        }

                        idx++;
                    }

                    double segX = isSegmentEnd ? x1 : x0 + (stopT * dx);
                    double segY = isSegmentEnd ? y1 : y0 + (stopT * dy);
                    double segZ = isSegmentEnd ? z1 : z0 + (stopT * dz);

                    IReadOnlyList<(int X, int Y)> passCrossed;
                    if (hasCellCross)
                    {
                        // Keep the continuous pose inside the entered cell on both double and 32-bit float grid floors
                        // so interrupting on a negative-direction boundary never replays the same cell entry on resume.
                        segX = ClampCoordinateIntoCell(segX, x1, dx, crossX);
                        segY = ClampCoordinateIntoCell(segY, y1, dy, crossY);
                        currentCellX = crossX;
                        currentCellY = crossY;
                        visitedCells.Add((crossX, crossY));
                        passCrossed = [(crossX, crossY)];
                    }
                    else
                    {
                        passCrossed = [];
                    }

                    pose.X = segX;
                    pose.Y = segY;
                    pose.Z = segZ;
                    state.X = currentCellX;
                    state.Y = currentCellY;

                    WorldPoint stopPoint = new(area.QualifiedId, segX, segY, segZ);

                    // Apply surface entry transitions when the surface is reached, before later movement phases
                    // (including wandering/periodic steps) so surface hazards execute in travel order and can interrupt.
                    if (result.GroundPoint is not null)
                    {
                        ContinuousSurfaceRule? stopSurface;
                        string? nextSurfaceId;
                        if (isSegmentEnd)
                        {
                            stopSurface = resolvedSurface;
                            nextSurfaceId = resolvedSurface?.Id ?? result.SurfaceId;
                        }
                        else
                        {
                            string? geomSurf = FindGeometrySurfaceId(config, segX, segY, segZ);
                            stopSurface = config.ClassifySurface(segX, segY, segZ, geomSurf, surfaceMatches);
                            if (hasSurfaceEntry && (stopSurface is null || string.Equals(stopSurface.Id, activeSurfaceId, StringComparison.Ordinal)))
                            {
                                double probeT = Math.Min(1.0, stopT + 1e-6);
                                double px = x0 + (probeT * dx);
                                double py = y0 + (probeT * dy);
                                double pz = z0 + (probeT * dz);
                                string? probeGeom = FindGeometrySurfaceId(config, px, py, pz);
                                ContinuousSurfaceRule? probed = config.ClassifySurface(px, py, pz, probeGeom, surfaceMatches);
                                if (probed is not null)
                                {
                                    stopSurface = probed;
                                    geomSurf = probeGeom;
                                }
                            }

                            string? fallbackSurf = !IsBoundedSurface(config, activeSurfaceId)
                                && string.Equals(activeSurfaceId, result.SurfaceId, StringComparison.Ordinal)
                                ? activeSurfaceId
                                : null;
                            nextSurfaceId = stopSurface?.Id ?? geomSurf ?? fallbackSurf;
                        }

                        if (!string.Equals(activeSurfaceId, nextSurfaceId, StringComparison.Ordinal))
                        {
                            if (activeSurfaceId is not null)
                            {
                                pose.SurfaceStayElapsedMs.Remove(activeSurfaceId);
                            }

                            pose.SurfaceId = nextSurfaceId;
                            activeSurfaceId = nextSurfaceId;

                            if (stopSurface?.OnEnterEventPath is not null
                                && runner.Rules.References.TryGetValue((area, stopSurface.OnEnterEventPath), out Definition? enterEvent))
                            {
                                runner.Chain.Run(enterEvent, dice, facts);
                                bool relocated = RelocatedFrom(runner, area, pose, segX, segY, segZ);
                                if (relocated || runner.State.Ended || runner.IsAwaitingInput())
                                {
                                    if (distanceMode && !relocated)
                                    {
                                        double prefixProgress = (initialProgress + (stopT * horizDist)) - (executedSteps * stepDist);
                                        pose.StepDistanceProgress = prefixProgress < 1e-12 ? 0.0 : prefixProgress;
                                    }

                                    reachedT = stopT;
                                    reachedPoint = stopPoint;
                                    interrupted = true;
                                    break;
                                }
                            }
                        }
                    }

                    bool hasTravelStep = hasDistanceStep || (cellMode && hasCellCross);
                    if (hasTravelStep)
                    {
                        state.ElapsedSteps++;
                        executedSteps++;
                    }

                    if (distanceMode)
                    {
                        double prefixProgress = (initialProgress + (stopT * horizDist)) - (executedSteps * stepDist);
                        pose.StepDistanceProgress = prefixProgress < 1e-12 ? 0.0 : prefixProgress;
                    }

                    double deltaDist = Math.Max(0.0, (stopT - prevT) * horizDist);
                    CommittedMovement stopMove = new()
                    {
                        Mover = "party",
                        Cause = "continuous",
                        AreaId = area.QualifiedId,
                        Start = prevPoint,
                        End = stopPoint,
                        CrossedCells = passCrossed,
                        Distance = deltaDist,
                        Continuous = true,
                        HasTravelStep = hasTravelStep,
                        EnteredNewCell = hasCellCross,
                        StepMs = isSegmentEnd ? stepMsLong : 0,
                    };

                    reachedT = stopT;
                    reachedPoint = stopPoint;
                    bool ok = GridExploration.RunMovementPipeline(runner, stopMove, dice, facts);
                    if (!ok)
                    {
                        interrupted = true;
                        break;
                    }

                    prevT = stopT;
                    prevPoint = stopPoint;
                }

                if (!interrupted && runner.State.Area == area)
                {
                    pose.X = x1;
                    pose.Y = y1;
                    pose.Z = z1;
                    SyncGridPosition(state, area, pose);
                    if (result.GroundPoint is not null)
                    {
                        pose.SurfaceId = endpointSurfaceId;
                    }

                    interrupted = ApplySurfaceEvents(runner, area, pose, activeSurfaceId, resolvedSurface, stepMsLong, x1, y1, z1, dice, facts);
                }
            }

            CommittedMovement summaryMove = new()
            {
                Mover = "party",
                Cause = "continuous",
                AreaId = area.QualifiedId,
                Start = before,
                End = reachedPoint,
                CrossedCells = visitedCells,
                Distance = reachedT * horizDist,
                Continuous = true,
                HasTravelStep = executedSteps > 0,
                EnteredNewCell = visitedCells.Count > 0,
                StepMs = stepMsLong,
                Interrupted = interrupted,
            };
            GridExploration.RaiseMovementCommitted(runner, summaryMove, executedSteps, dice, facts);
            if (!interrupted
                && (RelocatedFrom(runner, area, pose, reachedPoint.X, reachedPoint.Y, reachedPoint.Z)
                    || runner.State.Ended
                    || runner.IsAwaitingInput()))
            {
                interrupted = true;
            }
        }

        if (wantsSpatialMove && runner.State.Area == area && !interrupted)
        {
            Tactics.TacticsPacing.SpendMovement(runner, (long)Math.Round(stepSeconds * 1000.0), dice, facts);
        }

        return !interrupted;
    }

    private enum SegmentEventKind
    {
        SurfaceEntry = 0,
        CellCross = 1,
        TriggerEntry = 2,
        DistanceStep = 3,
        SegmentEnd = 4,
    }

    private readonly record struct SegmentEvent(double T, SegmentEventKind Kind, int CellX, int CellY);

    private static double ClampCoordinateIntoCell(double coord, double endCoord, double delta, int cell)
    {
        if (delta < 0.0 && ((int)Math.Floor(coord) > cell || (int)Math.Floor((float)coord) > cell))
        {
            return Math.Max(endCoord, (double)MathF.BitDecrement((float)(cell + 1.0)));
        }

        if (delta > 0.0 && ((int)Math.Floor(coord) < cell || (int)Math.Floor((float)coord) < cell))
        {
            return Math.Min(endCoord, (double)cell);
        }

        return coord;
    }

    private static List<double> FindSurfaceEntryParameters(
        ContinuousAreaConfig config,
        WorldPoint start,
        WorldPoint end,
        Func<ContinuousSurfaceRule, bool>? matches = null)
    {
        List<double> entries = [];
        foreach (ContinuousSurfaceRule rule in config.Surfaces)
        {
            if (matches is not null && !matches(rule))
            {
                continue;
            }

            if (rule.Min is SpatialVec3 min && rule.Max is SpatialVec3 max
                && TrySegmentAabbEntryT(start, end, min.X, min.Y, min.Z, max.X, max.Y, max.Z, out double tEnter)
                && tEnter > 1e-9 && tEnter < 1.0 - 1e-9)
            {
                entries.Add(tEnter);
            }
        }

        if (config.Geometry is ContinuousGeometry geo)
        {
            double zTol = Math.Max(0.25, config.StepHeight + 0.15);
            foreach (ContinuousBox box in geo.Boxes)
            {
                if (!string.IsNullOrEmpty(box.SurfaceId)
                    && TrySegmentAabbEntryT(start, end, box.Min.X, box.Min.Y, box.Max.Z - zTol, box.Max.X, box.Max.Y, box.Max.Z + zTol, out double tEnter)
                    && tEnter > 1e-9 && tEnter < 1.0 - 1e-9)
                {
                    entries.Add(tEnter);
                }
            }

            foreach (ContinuousRamp ramp in geo.Ramps)
            {
                if (!string.IsNullOrEmpty(ramp.SurfaceId)
                    && TrySegmentAabbEntryT(start, end, ramp.Min.X, ramp.Min.Y, ramp.Min.Z - zTol, ramp.Max.X, ramp.Max.Y, ramp.Max.Z + zTol, out double tEnter)
                    && tEnter > 1e-9 && tEnter < 1.0 - 1e-9)
                {
                    entries.Add(tEnter);
                }
            }
        }

        return entries;
    }

    private static bool IsBoundedSurface(ContinuousAreaConfig config, string? surfaceId)
    {
        if (string.IsNullOrEmpty(surfaceId))
        {
            return false;
        }

        for (int i = 0; i < config.Surfaces.Count; i++)
        {
            ContinuousSurfaceRule rule = config.Surfaces[i];
            if (string.Equals(rule.Id, surfaceId, StringComparison.Ordinal)
                && rule.Min is not null
                && rule.Max is not null)
            {
                return true;
            }
        }

        if (config.Geometry is ContinuousGeometry geo)
        {
            for (int i = 0; i < geo.Boxes.Count; i++)
            {
                if (string.Equals(geo.Boxes[i].SurfaceId, surfaceId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            for (int i = 0; i < geo.Ramps.Count; i++)
            {
                if (string.Equals(geo.Ramps[i].SurfaceId, surfaceId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static string? FindGeometrySurfaceId(ContinuousAreaConfig config, double x, double y, double z)
    {
        if (config.Geometry is not ContinuousGeometry geo)
        {
            return null;
        }

        double zTol = Math.Max(0.25, config.StepHeight + 0.15);
        for (int i = 0; i < geo.Boxes.Count; i++)
        {
            ContinuousBox box = geo.Boxes[i];
            if (!string.IsNullOrEmpty(box.SurfaceId)
                && x >= box.Min.X && x <= box.Max.X
                && y >= box.Min.Y && y <= box.Max.Y
                && Math.Abs(z - box.Max.Z) <= zTol)
            {
                return box.SurfaceId;
            }
        }

        for (int i = 0; i < geo.Ramps.Count; i++)
        {
            ContinuousRamp ramp = geo.Ramps[i];
            if (!string.IsNullOrEmpty(ramp.SurfaceId)
                && x >= ramp.Min.X && x <= ramp.Max.X
                && y >= ramp.Min.Y && y <= ramp.Max.Y
                && z >= ramp.Min.Z - zTol && z <= ramp.Max.Z + zTol)
            {
                return ramp.SurfaceId;
            }
        }

        if (geo.FloorZ is double fz && !string.IsNullOrEmpty(geo.FloorSurfaceId) && Math.Abs(z - fz) <= zTol)
        {
            return geo.FloorSurfaceId;
        }

        return null;
    }

    /// <summary>
    /// Evaluates ordered surface classification at the midpoint of every surface-AABB boundary interval
    /// along <paramref name="start"/>..<paramref name="end"/> so higher-priority passable surfaces (like
    /// a bridge over water) win over lower-priority impassable ones while uncovered thin strips still block (R13294-2).
    /// </summary>
    private static ContinuousSurfaceRule? FindBlockedSurfaceAlongSegment(
        CampaignRunner runner,
        Definition area,
        ContinuousAreaConfig config,
        WorldPoint start,
        WorldPoint end,
        Func<ContinuousSurfaceRule, bool> surfaceMatches)
    {
        List<double> cuts = [0.0, 1.0];
        for (int i = 0; i < config.Surfaces.Count; i++)
        {
            ContinuousSurfaceRule rule = config.Surfaces[i];
            if (rule.Min is SpatialVec3 sMin && rule.Max is SpatialVec3 sMax
                && surfaceMatches(rule)
                && TrySegmentAabbInterval(start, end, sMin.X, sMin.Y, sMin.Z, sMax.X, sMax.Y, sMax.Z, out double tEnter, out double tExit))
            {
                if (tEnter > 1e-9 && tEnter < 1.0 - 1e-9)
                {
                    cuts.Add(tEnter);
                }

                if (tExit > 1e-9 && tExit < 1.0 - 1e-9)
                {
                    cuts.Add(tExit);
                }
            }
        }

        cuts.Sort();
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double dz = end.Z - start.Z;
        for (int i = 0; i < cuts.Count - 1; i++)
        {
            double a = cuts[i];
            double b = cuts[i + 1];
            if (b - a <= 1e-9)
            {
                continue;
            }

            double mid = (a + b) * 0.5;
            double mx = start.X + (mid * dx);
            double my = start.Y + (mid * dy);
            double mz = start.Z + (mid * dz);
            string? geomSurf = FindGeometrySurfaceId(config, mx, my, mz);
            ContinuousSurfaceRule? winner = config.ClassifySurface(mx, my, mz, geomSurf, surfaceMatches);
            if (winner is not null && !IsSurfacePassable(runner, area, winner))
            {
                return winner;
            }
        }

        return null;
    }

    private static bool TrySegmentAabbEntryT(
        WorldPoint start,
        WorldPoint end,
        double minX,
        double minY,
        double minZ,
        double maxX,
        double maxY,
        double maxZ,
        out double tEnter) =>
        TrySegmentAabbInterval(start, end, minX, minY, minZ, maxX, maxY, maxZ, out tEnter, out _);

    private static bool TrySegmentAabbInterval(
        WorldPoint start,
        WorldPoint end,
        double minX,
        double minY,
        double minZ,
        double maxX,
        double maxY,
        double maxZ,
        out double tEnter,
        out double tExit)
    {
        double tMin = 0.0;
        double tMax = 1.0;
        if (!ClipSlab(start.X, end.X - start.X, minX, maxX, ref tMin, ref tMax)
            || !ClipSlab(start.Y, end.Y - start.Y, minY, maxY, ref tMin, ref tMax)
            || !ClipSlab(start.Z, end.Z - start.Z, minZ, maxZ, ref tMin, ref tMax))
        {
            tEnter = 0.0;
            tExit = 0.0;
            return false;
        }

        tEnter = tMin;
        tExit = tMax;
        return tMin <= tMax;
    }

    private static bool ClipSlab(double p0, double dp, double min, double max, ref double tMin, ref double tMax)
    {
        if (Math.Abs(dp) < 1e-12)
        {
            return p0 >= min && p0 <= max;
        }

        double inv = 1.0 / dp;
        double t0 = (min - p0) * inv;
        double t1 = (max - p0) * inv;
        if (t0 > t1)
        {
            (t0, t1) = (t1, t0);
        }

        tMin = Math.Max(tMin, t0);
        tMax = Math.Min(tMax, t1);
        return tMin <= tMax;
    }

    private static bool RelocatedFrom(CampaignRunner runner, Definition area, ContinuousPoseState pose, double x, double y, double z)
    {
        return runner.State.Area != area
            || runner.SettingOut
            || !pose.Active
            || pose.Area != area
            || Math.Abs(pose.X - x) > 1e-4
            || Math.Abs(pose.Y - y) > 1e-4
            || Math.Abs(pose.Z - z) > 1e-4;
    }

    private static bool ApplySurfaceEvents(
        CampaignRunner runner,
        Definition area,
        ContinuousPoseState pose,
        string? previousSurface,
        ContinuousSurfaceRule? resolvedSurface,
        long stepMsLong,
        double expectedX,
        double expectedY,
        double expectedZ,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (!string.Equals(previousSurface, resolvedSurface?.Id, StringComparison.Ordinal) && previousSurface is not null)
        {
            pose.SurfaceStayElapsedMs.Remove(previousSurface);
        }

        if (resolvedSurface is not null
            && !string.Equals(previousSurface, resolvedSurface.Id, StringComparison.Ordinal)
            && resolvedSurface.OnEnterEventPath is not null
            && runner.Rules.References.TryGetValue((area, resolvedSurface.OnEnterEventPath), out Definition? surfaceEvent))
        {
            runner.Chain.Run(surfaceEvent, dice, facts);
            if (RelocatedFrom(runner, area, pose, expectedX, expectedY, expectedZ) || runner.State.Ended || runner.IsAwaitingInput())
            {
                return true;
            }
        }

        if (runner.State.Area == area
            && !runner.State.Ended
            && !runner.IsAwaitingInput()
            && resolvedSurface is not null
            && resolvedSurface.OnStayEventPath is not null
            && resolvedSurface.StayIntervalMs > 0
            && runner.Rules.References.TryGetValue((area, resolvedSurface.OnStayEventPath), out Definition? stayEvent))
        {
            long elapsed = pose.SurfaceStayElapsedMs.GetValueOrDefault(resolvedSurface.Id) + stepMsLong;
            while (elapsed >= resolvedSurface.StayIntervalMs && runner.State.Area == area && !runner.State.Ended && !runner.IsAwaitingInput())
            {
                elapsed -= resolvedSurface.StayIntervalMs;
                runner.Chain.Run(stayEvent, dice, facts);
                if (RelocatedFrom(runner, area, pose, expectedX, expectedY, expectedZ) || runner.State.Ended || runner.IsAwaitingInput())
                {
                    pose.SurfaceStayElapsedMs.Remove(resolvedSurface.Id);
                    return true;
                }
            }

            pose.SurfaceStayElapsedMs[resolvedSurface.Id] = elapsed;
        }

        return false;
    }

    private static void TickIdleHazardsAndPickups(
        CampaignRunner runner,
        Definition area,
        ContinuousAreaConfig config,
        ContinuousPoseState pose,
        long stepMs,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (stepMs <= 0 || runner.State.Ended || runner.State.Area != area)
        {
            return;
        }

        ContinuousSurfaceRule? activeSurface = config.ClassifySurface(
            pose.X,
            pose.Y,
            pose.Z,
            pose.SurfaceId,
            rule => SurfaceMatches(runner, area, rule));
        if (activeSurface is not null
            && activeSurface.OnStayEventPath is not null
            && activeSurface.StayIntervalMs > 0
            && runner.Rules.References.TryGetValue((area, activeSurface.OnStayEventPath), out Definition? stayEvent))
        {
            long elapsed = pose.SurfaceStayElapsedMs.GetValueOrDefault(activeSurface.Id) + stepMs;
            while (elapsed >= activeSurface.StayIntervalMs && runner.State.Area == area && !runner.State.Ended && !runner.SettingOut)
            {
                elapsed -= activeSurface.StayIntervalMs;
                runner.Chain.Run(stayEvent, dice, facts);
            }

            pose.SurfaceStayElapsedMs[activeSurface.Id] = elapsed;
        }

        if (runner.State.Area == area && !runner.State.Ended && !runner.SettingOut)
        {
            PlaceMeshDomain.EvaluateTriggers(runner, area, pose.Pose, dice, facts, stepMs);
        }

        if (runner.State.Area == area && !runner.State.Ended && !runner.SettingOut)
        {
            WorldInteraction.ScanAutoPickups(runner, dice, facts);
        }
    }

    internal static bool SurfaceMatches(CampaignRunner runner, Definition area, ContinuousSurfaceRule rule) =>
        rule.WhenPath is null || runner.IsTrue(area, rule.WhenPath);

    internal static bool IsSurfacePassable(CampaignRunner runner, Definition area, ContinuousSurfaceRule? rule) =>
        rule?.PassableWhenPath is null || runner.IsTrue(area, rule.PassableWhenPath);

    internal static double ResolveSurfaceSpeedScale(CampaignRunner runner, Definition area, ContinuousSurfaceRule? rule)
    {
        if (rule is null)
        {
            return 1.0;
        }

        if (rule.SpeedScaleWhen is { Count: > 0 } overrides)
        {
            for (int i = 0; i < overrides.Count; i++)
            {
                if (runner.IsTrue(area, overrides[i].WhenPath))
                {
                    return overrides[i].Scale;
                }
            }
        }

        return rule.SpeedScale;
    }

    internal static string? DismountRefusal(CampaignRunner runner)
    {
        CampaignState state = runner.State;
        if (!IsActive(state))
        {
            return null;
        }

        ContinuousPoseState pose = StateOf(state.Domains);
        if (pose.Flying)
        {
            return null;
        }

        Definition area = state.Area;
        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        Definition? priorTransport = state.Transport;
        try
        {
            state.Transport = null;
            ContinuousSurfaceRule? footSurface = config.ClassifySurface(
                pose.X,
                pose.Y,
                pose.Z,
                pose.SurfaceId,
                rule => SurfaceMatches(runner, area, rule));
            if (footSurface is not null && !IsSurfacePassable(runner, area, footSurface))
            {
                return !string.IsNullOrWhiteSpace(footSurface.Refusal)
                    ? footSurface.Refusal
                    : $"Cannot dismount over {footSurface.Id}; move to walkable ground first.";
            }
        }
        finally
        {
            state.Transport = priorTransport;
        }

        return null;
    }

    internal static bool CanFlyNow(CampaignRunner runner, Definition area, ContinuousAreaConfig config)
    {
        if (config.Indoor || config.Flight is null)
        {
            return false;
        }

        return config.Flight.WhenPath is null || runner.IsTrue(area, config.Flight.WhenPath);
    }

    private static void RunClockStep(DomainContext context, ClockTick tick)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        if (!ContinuousAreaConfig.IsContinuous(runner.State.Area))
        {
            return;
        }

        ContinuousAreaConfig config = runner.Continuous.ConfigOf(runner.State.Area);
        IReadOnlySet<string> held = tick.Held;
        double sprintMult = held.Contains("sprint") ? config.EffectiveSprintScale : 1.0;
        double forward = (held.Contains("forward") ? 1.0 : 0.0) - (held.Contains("back") ? 1.0 : 0.0);
        double strafe = ((held.Contains("strafe_right") || held.Contains("strafe-right")) ? 1.0 : 0.0)
            - ((held.Contains("strafe_left") || held.Contains("strafe-left")) ? 1.0 : 0.0);
        double turnDir = (held.Contains("turn_right") ? 1.0 : 0.0) - (held.Contains("turn_left") ? 1.0 : 0.0);
        double pitchDir = (held.Contains("look_up") ? 1.0 : 0.0) - (held.Contains("look_down") ? 1.0 : 0.0);
        double vertical = (held.Contains("fly_up") ? 1.0 : 0.0) - (held.Contains("fly_down") ? 1.0 : 0.0);
        bool jump = held.Contains("jump");

        ContinuousPoseState pose = StateOf(runner.State.Domains);
        bool idle = forward == 0 && strafe == 0 && turnDir == 0 && pitchDir == 0 && vertical == 0 && !jump
            && pose.PendingLeapScale is null && !pose.Flying && pose.Grounded
            && !Flows.FlowsDomain.Wading(runner, runner.State.Area, pose.Pose.Point).Carried;
        if (idle)
        {
            double stepSecondsIdle = tick.StepMs / 1000.0;
            bool hasResidualHorizontalVelocity = pose.Continuation.HasData
                && (Math.Abs(pose.Continuation.VelocityX) > 0.02f || Math.Abs(pose.Continuation.VelocityZ) > 0.02f);
            if (hasResidualHorizontalVelocity)
            {
                // Run a zero-intent braking step so grounded friction/braking settles momentum cleanly (#11873).
                StepOnce(
                    runner,
                    forward: 0.0,
                    strafe: 0.0,
                    turnDeltaDegrees: 0.0,
                    pitchDeltaDegrees: 0.0,
                    vertical: 0.0,
                    jumpPressed: false,
                    jumpHeld: false,
                    stepSeconds: stepSecondsIdle,
                    dice: context.Dice,
                    facts: campaign.FactSink,
                    emitMovedFact: true,
                    speedMultiplier: 1.0);
                if (Math.Abs(pose.Continuation.VelocityX) <= 0.08f && Math.Abs(pose.Continuation.VelocityZ) <= 0.08f)
                {
                    pose.Continuation = pose.Continuation with { VelocityX = 0f, VelocityZ = 0f, HostState = null };
                }

                return;
            }

            if (pose.Continuation.HasData && pose.Continuation.HostState is not null)
            {
                pose.Continuation = pose.Continuation with { VelocityX = 0f, VelocityZ = 0f, HostState = null };
            }

            TickIdleHazardsAndPickups(runner, runner.State.Area, config, pose, tick.StepMs, context.Dice, campaign.FactSink);
            return;
        }

        double stepSeconds = tick.StepMs / 1000.0;
        if (jump)
        {
            EnsureGroundedEngineMotion(runner, pose, stepSeconds);
        }

        StepOnce(
            runner,
            forward,
            strafe,
            turnDir * config.TurnSpeed * stepSeconds,
            pitchDir * config.PitchSpeed * stepSeconds,
            vertical,
            jumpPressed: jump,
            jumpHeld: jump,
            stepSeconds: stepSeconds,
            dice: context.Dice,
            facts: campaign.FactSink,
            emitMovedFact: true,
            speedMultiplier: sprintMult);
    }

    private static void CheckAreas(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition area in definitions.OfType("area").Cast<Definition>())
        {
            if (!area.Json.TryGetProperty("continuous", out JsonElement cont))
            {
                continue;
            }

            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
                report(new ModuleDiagnostic("area.continuous", message, module, file, jsonPath));
            }

            if (cont.TryGetProperty("bounds", out JsonElement bounds))
            {
                JsonElement min = bounds.GetProperty("min");
                JsonElement max = bounds.GetProperty("max");
                if (min[0].GetDouble() >= max[0].GetDouble()
                    || min[1].GetDouble() >= max[1].GetDouble()
                    || min[2].GetDouble() >= max[2].GetDouble())
                {
                    Problem("$.continuous.bounds", "continuous.bounds min must be strictly less than max on all three axes [x, y, z].");
                }
            }

            if (cont.TryGetProperty("body_radius", out JsonElement br) && br.GetDouble() <= 0)
            {
                Problem("$.continuous.body_radius", "body_radius must be positive.");
            }

            if (cont.TryGetProperty("body_height", out JsonElement bh) && bh.GetDouble() <= 0)
            {
                Problem("$.continuous.body_height", "body_height must be positive.");
            }

            double pMin = cont.TryGetProperty("pitch_min", out JsonElement pMinEl) ? pMinEl.GetDouble() : -70.0;
            double pMax = cont.TryGetProperty("pitch_max", out JsonElement pMaxEl) ? pMaxEl.GetDouble() : 70.0;
            if (pMin >= pMax)
            {
                Problem("$.continuous.pitch_min", "pitch_min must be strictly less than pitch_max.");
            }

            if (cont.TryGetProperty("geometry", out JsonElement geo))
            {
                if (geo.TryGetProperty("boxes", out JsonElement boxes))
                {
                    int idx = 0;
                    foreach (JsonElement box in boxes.EnumerateArray())
                    {
                        JsonElement bMin = box.GetProperty("min");
                        JsonElement bMax = box.GetProperty("max");
                        if (bMin[0].GetDouble() >= bMax[0].GetDouble()
                            || bMin[1].GetDouble() >= bMax[1].GetDouble()
                            || bMin[2].GetDouble() >= bMax[2].GetDouble())
                        {
                            Problem($"$.continuous.geometry.boxes[{idx}]", "Box min must be strictly less than max on all three axes.");
                        }

                        idx++;
                    }
                }

                if (geo.TryGetProperty("ramps", out JsonElement ramps))
                {
                    int idx = 0;
                    foreach (JsonElement ramp in ramps.EnumerateArray())
                    {
                        JsonElement rMin = ramp.GetProperty("min");
                        JsonElement rMax = ramp.GetProperty("max");
                        if (rMin[0].GetDouble() >= rMax[0].GetDouble()
                            || rMin[1].GetDouble() >= rMax[1].GetDouble()
                            || rMin[2].GetDouble() >= rMax[2].GetDouble())
                        {
                            Problem($"$.continuous.geometry.ramps[{idx}]", "Ramp min must be strictly less than max on all three axes.");
                        }

                        idx++;
                    }
                }
            }

            if (cont.TryGetProperty("fall", out JsonElement fallEl)
                && fallEl.TryGetProperty("height_var", out JsonElement hvEl))
            {
                string varId = hvEl.GetString()!;
                if (definitions.Find("variable", varId) is null
                    && definitions.Find("variable", $"{area.Module}:{varId}") is null)
                {
                    Problem("$.continuous.fall.height_var", $"Variable '{varId}' is not declared.");
                }
            }

            if (cont.TryGetProperty("step_distance", out JsonElement stepDistEl) && stepDistEl.GetDouble() <= 0)
            {
                Problem("$.continuous.step_distance", "continuous.step_distance must be > 0.");
            }

            if (cont.TryGetProperty("surfaces", out JsonElement surfacesEl) && surfacesEl.ValueKind == JsonValueKind.Array)
            {
                int surfIdx = 0;
                foreach (JsonElement surf in surfacesEl.EnumerateArray())
                {
                    if (surf.TryGetProperty("speed_scale", out JsonElement ssEl))
                    {
                        double ss = ssEl.GetDouble();
                        if (!double.IsFinite(ss) || ss < 0.0)
                        {
                            Problem($"$.continuous.surfaces[{surfIdx}].speed_scale", "surface speed_scale must be >= 0.");
                        }
                    }

                    if (surf.TryGetProperty("speed_scale_when", out JsonElement sswEl) && sswEl.ValueKind == JsonValueKind.Array)
                    {
                        int ovIdx = 0;
                        foreach (JsonElement ov in sswEl.EnumerateArray())
                        {
                            double scale = ov.GetProperty("scale").GetDouble();
                            if (!double.IsFinite(scale) || scale < 0.0)
                            {
                                Problem($"$.continuous.surfaces[{surfIdx}].speed_scale_when[{ovIdx}].scale", "surface speed_scale_when scale must be >= 0.");
                            }

                            ovIdx++;
                        }
                    }

                    surfIdx++;
                }
            }
        }
    }

    private static bool TryParseDurationArg(string text, out int ms)
    {
        if (CampaignRunner.ParseDuration(text) is int parsed && parsed > 0)
        {
            ms = parsed;
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0)
        {
            ms = Math.Max(1, (int)Math.Round(seconds * 1000.0));
            return true;
        }

        ms = 0;
        return false;
    }

    private sealed class MoveCommand : Command<(string Direction, int DurationMs, double? StrideCount)>
    {
        public override string Verb => "move";

        public override IReadOnlyList<string> Syntax => ["move <forward|back|strafe_left|strafe_right|up|down> [duration]", "move <north|south|east|west> [steps|duration]"];

        public override string Description => "Moves continuously in a 3D area for the given duration (default 200ms) or compass strides using fixed-step Engine collision.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Direction, int DurationMs, double? StrideCount) payload)
        {
            payload = default;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count is < 2 or > 3)
            {
                return false;
            }

            string dir = words[1].ToLowerInvariant().Replace('-', '_');
            bool compass = dir is "north" or "south" or "east" or "west";
            if (!compass && dir is not ("forward" or "back" or "strafe_left" or "strafe_right" or "up" or "down"))
            {
                return false;
            }

            if (compass)
            {
                if (words.Count == 2)
                {
                    payload = (dir, 0, 1.0);
                    return true;
                }

                string arg = words[2].Trim();
                if (!arg.EndsWith("ms", StringComparison.OrdinalIgnoreCase)
                    && !arg.EndsWith('s')
                    && !arg.EndsWith('S')
                    && double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out double count)
                    && count > 0
                    && count <= 20)
                {
                    payload = (dir, 0, count);
                    return true;
                }

                if (!TryParseDurationArg(arg, out int compassMs))
                {
                    return false;
                }

                payload = (dir, compassMs, null);
                return true;
            }

            int ms = 200;
            if (words.Count == 3 && !TryParseDurationArg(words[2], out ms))
            {
                return false;
            }

            payload = (dir, ms, null);
            return true;
        }

        public override void Run(DomainContext context, (string Direction, int DurationMs, double? StrideCount) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            string dir = payload.Direction;
            if (dir is "north" or "south" or "east" or "west")
            {
                ContinuousPoseState pose = StateOf(runner.State.Domains);
                pose.Yaw = dir switch
                {
                    "north" => 0.0,
                    "east" => 90.0,
                    "south" => 180.0,
                    _ => 270.0,
                };
                SyncGridPosition(runner.State, runner.State.Area, pose);
                if (payload.StrideCount is double count)
                {
                    double stride = ContinuousAreaConfig.ResolveStepStride(runner.State.Area, runner.State.Campaign);
                    RunContinuousStride(runner, 1.0, 0.0, stride * count, context.Dice, campaign.FactSink, refuseIfBlocked: true);
                    return;
                }

                dir = "forward";
            }

            int stepMs = runner.State.Clock.StepMs;
            int steps = Math.Max(1, (int)Math.Ceiling((double)payload.DurationMs / Math.Max(1, stepMs)));
            double stepSeconds = stepMs / 1000.0;

            double forward = dir == "forward" ? 1 : dir == "back" ? -1 : 0;
            double strafe = dir == "strafe_right" ? 1 : dir == "strafe_left" ? -1 : 0;
            double vertical = dir == "up" ? 1 : dir == "down" ? -1 : 0;

            Definition startArea = runner.State.Area;
            if (Tactics.TacticsPacing.MoveRefusal(runner) is string moveRefused)
            {
                campaign.FactSink.Add(new RefusedFact(moveRefused));
                return;
            }

            for (int i = 0; i < steps; i++)
            {
                if (Tactics.TacticsPacing.MoveRefusal(runner) is not null)
                {
                    break;
                }

                if (!StepOnce(runner, forward, strafe, 0, 0, vertical, false, false, stepSeconds, context.Dice, campaign.FactSink, emitMovedFact: i == steps - 1)
                    || runner.State.Area != startArea
                    || runner.State.Ended
                    || runner.IsAwaitingInput())
                {
                    break;
                }
            }

            if (runner.State.Area == startArea)
            {
                SettleDiscreteGroundMotion(StateOf(runner.State.Domains));
            }
        }
    }

    private sealed class TurnCommand : Command<(bool Absolute, double Degrees)>
    {
        public override string Verb => "turn";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["turn <degrees>", "turn <left|right> [degrees]", "turn <north|south|east|west|around>"];

        public override string Description => "Rotates continuous yaw in place by degrees, left/right, around, or to a compass facing.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (bool Absolute, double Degrees) payload)
        {
            payload = default;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count is < 2 or > 3)
            {
                return false;
            }

            string second = words[1].ToLowerInvariant();
            if (words.Count == 2 && second is "north" or "east" or "south" or "west")
            {
                double absYaw = second switch
                {
                    "north" => 0.0,
                    "east" => 90.0,
                    "south" => 180.0,
                    _ => 270.0,
                };
                payload = (true, absYaw);
                return true;
            }

            if (words.Count == 2 && second == "around")
            {
                payload = (false, 180.0);
                return true;
            }

            if (second is "left" or "right")
            {
                double amount = 45.0;
                if (words.Count == 3 && !double.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out amount))
                {
                    return false;
                }

                payload = (false, second == "left" ? -amount : amount);
                return true;
            }

            if (words.Count == 2 && double.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double deg))
            {
                payload = (false, deg);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (bool Absolute, double Degrees) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            pose.Yaw = ContinuousAreaConfig.NormalizeYaw(payload.Absolute ? payload.Degrees : pose.Yaw + payload.Degrees);
            SyncGridPosition(runner.State, runner.State.Area, pose);
            campaign.FactSink.Add(new ContinuousMovedFact(runner.State.Area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
        }
    }

    private sealed class PitchCommand : Command<(bool Reset, double Delta)>
    {
        public override string Verb => "pitch";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["pitch <degrees|level>", "pitch <up|down> [degrees]"];

        public override string Description => "Adjusts vertical look pitch in degrees (positive up) or resets to level.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (bool Reset, double Delta) payload)
        {
            payload = default;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count is < 2 or > 3)
            {
                return false;
            }

            string second = words[1].ToLowerInvariant();
            if (second == "level" && words.Count == 2)
            {
                payload = (true, 0);
                return true;
            }

            if (second is "up" or "down")
            {
                double amount = 15.0;
                if (words.Count == 3 && !double.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out amount))
                {
                    return false;
                }

                payload = (false, second == "up" ? amount : -amount);
                return true;
            }

            if (words.Count == 2 && double.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double deg))
            {
                payload = (false, deg);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (bool Reset, double Delta) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousAreaConfig config = runner.Continuous.ConfigOf(runner.State.Area);
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            pose.Pitch = payload.Reset ? 0.0 : Math.Clamp(pose.Pitch + payload.Delta, config.PitchMin, config.PitchMax);
            campaign.FactSink.Add(new ContinuousMovedFact(runner.State.Area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
        }
    }

    private sealed class JumpCommand : Command<double?>
    {
        public override string Verb => "jump";

        public override IReadOnlyList<string> Syntax => ["jump", "jump <scale>"];

        public override string Description => "Jumps (or leaps at a scale multiplier) in a continuous 3D area.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out double? payload)
        {
            payload = null;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count > 2)
            {
                return false;
            }

            if (words.Count == 2)
            {
                if (!double.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double scale) || scale <= 0)
                {
                    return false;
                }

                payload = scale;
            }

            return true;
        }

        public override void Run(DomainContext context, double? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            double stepSeconds = runner.State.Clock.StepMs / 1000.0;
            EnsureGroundedEngineMotion(runner, pose, stepSeconds);
            if (payload is double scale)
            {
                pose.PendingLeapScale = scale;
            }

            StepOnce(runner, 0, 0, 0, 0, 0, jumpPressed: true, jumpHeld: true, stepSeconds, context.Dice, campaign.FactSink, emitMovedFact: true);
        }
    }

    private sealed class LeapCommand : Command<double>
    {
        public override string Verb => "leap";

        public override IReadOnlyList<string> Syntax => ["leap <multiple>"];

        public override string Description => "Performs a scaled leap exempt from fall damage on landing (requires being grounded).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out double payload)
        {
            payload = 0;
            return IsActive(CampaignContext.Of(context).Campaign)
                && words.Count == 2
                && double.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out payload)
                && payload > 0;
        }

        public override void Run(DomainContext context, double payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            double stepSeconds = runner.State.Clock.StepMs / 1000.0;
            EnsureGroundedEngineMotion(runner, pose, stepSeconds);

            if (!pose.Grounded)
            {
                campaign.FactSink.Add(new RefusedFact("You can only leap while standing on the ground."));
                return;
            }

            pose.PendingLeapScale = payload;
            StepOnce(runner, 0, 0, 0, 0, 0, jumpPressed: true, jumpHeld: true, stepSeconds, context.Dice, campaign.FactSink, emitMovedFact: true);
        }
    }

    private sealed class FlyCommand : Command<(string Mode, int DurationMs)>
    {
        public override string Verb => "fly";

        public override IReadOnlyList<string> Syntax => ["fly <up|down|off> [duration]"];

        public override string Description => "Rises, sinks, or cancels flight in a continuous 3D area (respecting indoor restrictions and ceiling).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Mode, int DurationMs) payload)
        {
            payload = default;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count is < 2 or > 3)
            {
                return false;
            }

            string mode = words[1].ToLowerInvariant();
            if (mode is not ("up" or "down" or "off"))
            {
                return false;
            }

            int ms = 250;
            if (words.Count == 3 && !TryParseDurationArg(words[2], out ms))
            {
                return false;
            }

            payload = (mode, ms);
            return true;
        }

        public override void Run(DomainContext context, (string Mode, int DurationMs) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            Definition area = runner.State.Area;
            ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
            ContinuousPoseState pose = StateOf(runner.State.Domains);

            if (payload.Mode == "off")
            {
                pose.Flying = false;
                campaign.FactSink.Add(new ContinuousMovedFact(area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
                return;
            }

            if (config.Indoor)
            {
                campaign.FactSink.Add(new RefusedFact("You cannot fly indoors."));
                return;
            }

            if (!CanFlyNow(runner, area, config))
            {
                campaign.FactSink.Add(new RefusedFact("Flight is not active right now."));
                return;
            }

            int stepMs = runner.State.Clock.StepMs;
            int steps = Math.Max(1, (int)Math.Ceiling((double)payload.DurationMs / Math.Max(1, stepMs)));
            double stepSeconds = stepMs / 1000.0;
            double vertical = payload.Mode == "up" ? 1.0 : -1.0;

            Definition startArea = runner.State.Area;
            for (int i = 0; i < steps; i++)
            {
                if (!StepOnce(runner, 0, 0, 0, 0, vertical, false, false, stepSeconds, context.Dice, campaign.FactSink, emitMovedFact: i == steps - 1)
                    || runner.State.Area != startArea
                    || runner.State.Ended
                    || runner.IsAwaitingInput())
                {
                    break;
                }
            }
        }
    }

    private sealed class GotoCommand : Command<(double X, double Y, double? Z)>
    {
        public override string Verb => "goto";

        public override IReadOnlyList<string> Syntax => ["goto <x> <y> [z]"];

        public override string Description => "Walks continuously toward world point (x, y) using fixed-step Engine collision until reaching it or hitting an obstacle.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (double X, double Y, double? Z) payload)
        {
            payload = default;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count is < 3 or > 4)
            {
                return false;
            }

            if (!double.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                || !double.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                return false;
            }

            double? z = null;
            if (words.Count == 4)
            {
                if (!double.TryParse(words[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedZ))
                {
                    return false;
                }

                z = parsedZ;
            }

            payload = (x, y, z);
            return true;
        }

        public override void Run(DomainContext context, (double X, double Y, double? Z) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            Definition area = runner.State.Area;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            int stepMs = runner.State.Clock.StepMs;
            double stepSeconds = stepMs / 1000.0;
            const int maxSteps = 400;
            int stalledSteps = 0;
            bool blocked = false;
            double startX = pose.X;
            double startY = pose.Y;
            Queue<(double X, double Y)> funnelWaypoints = [];
            bool triedFunnel = false;

            if (Tactics.TacticsPacing.MoveRefusal(runner) is string gotoRefused)
            {
                campaign.FactSink.Add(new RefusedFact(gotoRefused));
                return;
            }

            for (int i = 0; i < maxSteps; i++)
            {
                if (Tactics.TacticsPacing.MoveRefusal(runner) is not null)
                {
                    break;
                }

                double finalDx = payload.X - pose.X;
                double finalDy = payload.Y - pose.Y;
                double finalDist = Math.Sqrt((finalDx * finalDx) + (finalDy * finalDy));
                if (finalDist <= 0.15)
                {
                    break;
                }

                double goalX = payload.X;
                double goalY = payload.Y;
                while (funnelWaypoints.Count > 0)
                {
                    (double wx, double wy) = funnelWaypoints.Peek();
                    double wdx = wx - pose.X;
                    double wdy = wy - pose.Y;
                    if (Math.Sqrt((wdx * wdx) + (wdy * wdy)) <= 0.15)
                    {
                        funnelWaypoints.Dequeue();
                        continue;
                    }

                    goalX = wx;
                    goalY = wy;
                    break;
                }

                double dx = goalX - pose.X;
                double dy = goalY - pose.Y;
                double targetYaw = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * 180.0 / Math.PI);
                double prevX = pose.X;
                double prevY = pose.Y;
                double prevZ = pose.Z;
                double vertical = payload.Z is double tz && pose.Flying ? Math.Sign(tz - pose.Z) : 0.0;

                pose.Yaw = targetYaw;
                if (!StepOnce(runner, 1.0, 0.0, 0, 0, vertical, false, false, stepSeconds, context.Dice, campaign.FactSink, emitMovedFact: false)
                    || runner.State.Area != area
                    || runner.State.Ended
                    || runner.IsAwaitingInput())
                {
                    if (runner.State.Area == area)
                    {
                        SettleDiscreteGroundMotion(pose);
                    }

                    return;
                }

                double moved = Math.Sqrt(((pose.X - prevX) * (pose.X - prevX)) + ((pose.Y - prevY) * (pose.Y - prevY)) + ((pose.Z - prevZ) * (pose.Z - prevZ)));
                if (moved < 1e-4)
                {
                    stalledSteps++;
                    if (stalledSteps == 2 && !triedFunnel && funnelWaypoints.Count == 0
                        && FindNearbyOpenDoorway(runner, area, pose.X, pose.Y, payload.X, payload.Y) is (double doorX, double doorY, double nx, double ny))
                    {
                        triedFunnel = true;
                        stalledSteps = 0;
                        // Align laterally with the doorway centerline on our side of the jamb, then step cleanly through it.
                        double approachX = doorX - (nx * 0.35);
                        double approachY = doorY - (ny * 0.35);
                        double adx = approachX - pose.X;
                        double ady = approachY - pose.Y;
                        if (Math.Sqrt((adx * adx) + (ady * ady)) > 0.12)
                        {
                            funnelWaypoints.Enqueue((approachX, approachY));
                        }

                        funnelWaypoints.Enqueue((doorX + (nx * 0.45), doorY + (ny * 0.45)));
                        continue;
                    }

                    if (funnelWaypoints.Count > 0 && stalledSteps >= 3)
                    {
                        funnelWaypoints.Clear();
                        stalledSteps = 0;
                        continue;
                    }

                    if (stalledSteps >= 4)
                    {
                        blocked = true;
                        break;
                    }
                }
                else
                {
                    stalledSteps = 0;
                }
            }

            SettleDiscreteGroundMotion(pose);
            double totalMoved = Math.Sqrt(((pose.X - startX) * (pose.X - startX)) + ((pose.Y - startY) * (pose.Y - startY)));
            double remDx = payload.X - pose.X;
            double remDy = payload.Y - pose.Y;
            double remaining = Math.Sqrt((remDx * remDx) + (remDy * remDy));
            string doorwayHint = blocked && remaining > 0.15
                && FindNearbyOpenDoorway(runner, area, pose.X, pose.Y, payload.X, payload.Y) is (double hintDoorX, double hintDoorY, _, _)
                ? $" Nearby open doorway center is at [{hintDoorX:F1}, {hintDoorY:F1}]."
                : "";
            if (blocked && remaining > 0.15 && totalMoved < 0.1)
            {
                campaign.FactSink.Add(new RefusedFact(
                    $"Blocked by terrain or obstacle at [{pose.X:F1}, {pose.Y:F1}] ({remaining:F1}u from [{payload.X:F1}, {payload.Y:F1}]).{doorwayHint} Try turning and steering around with 'turn' + 'move forward' or stepping sideways."));
                return;
            }

            campaign.FactSink.Add(new ContinuousMovedFact(area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
            if (blocked && remaining > 0.15)
            {
                campaign.FactSink.Add(new TextFact(
                    $"Stopped at [{pose.X:F1}, {pose.Y:F1}]: blocked by terrain or obstacle ({remaining:F1}u short of [{payload.X:F1}, {payload.Y:F1}]).{doorwayHint}"));
            }
        }
    }

    /// <summary>
    /// Locates the closest open <c>area.map</c> doorway near (<paramref name="px"/>, <paramref name="py"/>)
    /// aligned toward (<paramref name="tx"/>, <paramref name="ty"/>), returning its centerline coordinates
    /// and unit outward normal along the travel direction.
    /// </summary>
    private static (double DoorX, double DoorY, double NormalX, double NormalY)? FindNearbyOpenDoorway(
        CampaignRunner runner,
        Definition area,
        double px,
        double py,
        double tx,
        double ty)
    {
        if (!area.Json.TryGetProperty("map", out JsonElement mapEl) || mapEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        AreaMap map = runner.Grid.Map(area);
        int baseX = Math.Clamp((int)Math.Floor(px), 0, Math.Max(0, map.Width - 1));
        int baseY = Math.Clamp((int)Math.Floor(py), 0, Math.Max(0, map.Height - 1));
        double wantDx = tx - px;
        double wantDy = ty - py;

        (double DoorX, double DoorY, double NormalX, double NormalY)? best = null;
        double bestDistSq = double.MaxValue;
        HashSet<AreaEdge> seen = [];

        for (int cy = Math.Max(0, baseY - 1); cy <= Math.Min(map.Height - 1, baseY + 1); cy++)
        {
            for (int cx = Math.Max(0, baseX - 1); cx <= Math.Min(map.Width - 1, baseX + 1); cx++)
            {
                foreach (Facing dir in (Facing[])[Facing.North, Facing.East, Facing.South, Facing.West])
                {
                    if (!map.ContainsEdge(cx, cy, dir))
                    {
                        continue;
                    }

                    AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
                    if (!seen.Add(canonical))
                    {
                        continue;
                    }

                    Edge raw = runner.Grid.BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
                    string edgeKey = runner.State.EdgeKey(area, canonical);
                    bool isDoor = raw == Edge.Door || (raw == Edge.Secret && runner.State.FoundSecrets.Contains(edgeKey));
                    if (!isDoor || !runner.State.OpenedDoors.Contains(edgeKey))
                    {
                        continue;
                    }

                    // Canonical edges use North/West/East/South; compute the edge midpoint in world coordinates.
                    (double doorX, double doorY, bool verticalEdge) = canonical.Facing switch
                    {
                        Facing.East => (canonical.X + 1.0, canonical.Y + 0.5, true),
                        Facing.West => ((double)canonical.X, canonical.Y + 0.5, true),
                        Facing.South => (canonical.X + 0.5, canonical.Y + 1.0, false),
                        _ => (canonical.X + 0.5, (double)canonical.Y, false),
                    };

                    double ddx = doorX - px;
                    double ddy = doorY - py;
                    double distSq = (ddx * ddx) + (ddy * ddy);
                    if (distSq > 1.25 * 1.25)
                    {
                        continue;
                    }

                    double nx;
                    double ny;
                    if (verticalEdge)
                    {
                        if (Math.Abs(wantDx) < 0.05)
                        {
                            continue;
                        }

                        nx = Math.Sign(wantDx);
                        ny = 0.0;
                        if (ddx * nx < -0.45)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        if (Math.Abs(wantDy) < 0.05)
                        {
                            continue;
                        }

                        nx = 0.0;
                        ny = Math.Sign(wantDy);
                        if (ddy * ny < -0.45)
                        {
                            continue;
                        }
                    }

                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        best = (doorX, doorY, nx, ny);
                    }
                }
            }
        }

        return best;
    }

    /// <summary>
    /// Resolves frame-zero ground contact against <see cref="CampaignRunner.World"/> before gameplay
    /// commands, clock steps, or read-only projections read <see cref="ContinuousPoseState.Grounded"/>.
    /// </summary>
    public static void RefreshInitialGrounded(CampaignRunner runner)
    {
        if (Find(runner.State.Domains) is not { Active: true, StepsAdmitted: 0 } pose
            || pose.Area != runner.State.Area
            || !ContinuousAreaConfig.IsContinuous(runner.State.Area))
        {
            return;
        }

        if (pose.Flying)
        {
            pose.InitialGrounded = false;
            return;
        }

        double ground = runner.World.Ground(pose.Pose.Point);
        pose.InitialGrounded = pose.Z <= ground + 0.08;
    }

    private static System.Text.Json.Nodes.JsonNode? ProjectContinuous(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!IsActive(campaign.Campaign))
        {
            return null;
        }

        ContinuousPoseState pose = StateOf(campaign.Campaign.Domains);
        bool grounded = pose.Grounded;
        string mode = pose.MovementMode ?? ContinuousAreaConfig.ResolveMovementMode(campaign.Campaign.Area, campaign.Campaign.Campaign);
        return new System.Text.Json.Nodes.JsonObject
        {
            ["area"] = campaign.Campaign.Area.QualifiedId,
            ["x"] = Math.Round(pose.X, 4),
            ["y"] = Math.Round(pose.Y, 4),
            ["z"] = Math.Round(pose.Z, 4),
            ["yaw"] = Math.Round(pose.Yaw, 2),
            ["pitch"] = Math.Round(pose.Pitch, 2),
            ["grounded"] = grounded,
            ["flying"] = pose.Flying,
            ["surface"] = pose.SurfaceId,
            ["movement_mode"] = mode,
        };
    }

    private sealed class PoseCommand : Command<bool>
    {
        public override string Verb => "pose";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["pose"];

        public override string Description => "Reports the party's current continuous 3D position, yaw, pitch, grounded/flying state, and surface.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return IsActive(CampaignContext.Of(context).Campaign) && words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            campaign.FactSink.Add(new ContinuousMovedFact(runner.State.Area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
        }
    }

    private sealed class ContinuousLookCommand : Command<bool>
    {
        public override string Verb => "look";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["look"];

        public override string Description => "Describes the party's continuous 3D pose, surface, flight state, and visible sights.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return IsActive(CampaignContext.Of(context).Campaign) && words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            bool grounded = pose.Grounded;
            ContinuousAreaConfig config = runner.Continuous.ConfigOf(runner.State.Area);
            WorldPoint eye = new(runner.State.Area.QualifiedId, pose.X, pose.Y, pose.Z + config.EyeHeight);

            List<string> parts =
            [
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{runner.State.Area.Name} [{pose.X:F2}, {pose.Y:F2}, {pose.Z:F2}], yaw {pose.Yaw:F1}°, pitch {pose.Pitch:F1}° ({(pose.Flying ? "flying" : grounded ? "grounded" : "airborne")}{(string.IsNullOrEmpty(pose.SurfaceId) ? "" : $", {pose.SurfaceId}")})."),
            ];

            CampaignContext domains = new(runner, null, []);
            bool Visible(WorldPoint target) => runner.World.InSight(eye, target);
            foreach (Sight sight in runner.Rules.Domains.Sights)
            {
                if (sight.Look(domains, Visible) is string line && line.Length > 0)
                {
                    parts.Add(line);
                }
            }

            campaign.FactSink.Add(new TextFact(string.Join(" ", parts)));
        }
    }

    private sealed class ContinuousStepAliasCommand(string verb) : Command<bool>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [verb];

        public override string Description => $"Takes a continuous 3D {verb} step or turn when standing in a continuous area.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return IsActive(CampaignContext.Of(context).Campaign) && words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            int stepMs = runner.State.Clock.StepMs;
            double stepSeconds = stepMs / 1000.0;
            if (verb is "left" or "right" or "around")
            {
                ContinuousPoseState pose = StateOf(runner.State.Domains);
                double turnDeg = verb == "around"
                    ? 180.0
                    : ContinuousAreaConfig.ResolveTurnStepDegrees(runner.State.Area, runner.State.Campaign);
                pose.Yaw = ContinuousAreaConfig.NormalizeYaw(pose.Yaw + (verb == "left" ? -turnDeg : turnDeg));
                SyncGridPosition(runner.State, runner.State.Area, pose);
                campaign.FactSink.Add(new ContinuousMovedFact(runner.State.Area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
                return;
            }

            if (verb is "north" or "east" or "south" or "west")
            {
                ContinuousPoseState pose = StateOf(runner.State.Domains);
                pose.Yaw = verb switch
                {
                    "north" => 0.0,
                    "east" => 90.0,
                    "south" => 180.0,
                    _ => 270.0,
                };
                SyncGridPosition(runner.State, runner.State.Area, pose);
            }

            double stride = ContinuousAreaConfig.ResolveStepStride(runner.State.Area, runner.State.Campaign);
            RunContinuousStride(runner, verb == "back" ? -1.0 : 1.0, 0.0, stride, context.Dice, campaign.FactSink, refuseIfBlocked: true);
        }
    }

    internal static void RunContinuousStride(
        CampaignRunner runner,
        double forward,
        double strafe,
        double stride,
        DiceRoller dice,
        List<PlayFact> facts,
        bool refuseIfBlocked = false)
    {
        if (Tactics.TacticsPacing.MoveRefusal(runner) is string moveRefused)
        {
            facts.Add(new RefusedFact(moveRefused));
            return;
        }

        ContinuousAreaConfig config = runner.Continuous.ConfigOf(runner.State.Area);
        ContinuousPoseState pose = StateOf(runner.State.Domains);
        double holdScale = Tactics.TacticsDomain.ActiveHoldMoveSpeedScale(runner);
        double speed = Math.Max(0.25, (forward != 0 ? config.WalkSpeed : config.StrafeSpeed) * holdScale);
        double totalSeconds = Math.Clamp(stride / speed, 0.05, 4.0);
        int stepMs = Math.Max(10, runner.State.Clock.StepMs);
        double stepSeconds = stepMs / 1000.0;
        int steps = Math.Max(1, (int)Math.Ceiling(totalSeconds / stepSeconds));
        Definition startArea = runner.State.Area;
        double startX = pose.X;
        double startY = pose.Y;

        bool triedBlockingDoor = false;
        bool triedSidestep = false;
        bool doorRefused = false;
        for (int i = 0; i < steps; i++)
        {
            if (Tactics.TacticsPacing.MoveRefusal(runner) is not null)
            {
                break;
            }

            double beforeX = pose.X;
            double beforeY = pose.Y;
            double dt = i == steps - 1
                ? Math.Max(0.01, totalSeconds - (i * stepSeconds))
                : stepSeconds;
            if (!StepOnce(runner, forward, strafe, 0, 0, 0, false, false, dt, dice, facts, emitMovedFact: false)
                || runner.State.Area != startArea
                || runner.State.Ended
                || runner.IsAwaitingInput())
            {
                if (runner.State.Area == startArea)
                {
                    SettleDiscreteGroundMotion(pose);
                }

                return;
            }

            double moved = Math.Sqrt(((pose.X - startX) * (pose.X - startX)) + ((pose.Y - startY) * (pose.Y - startY)));
            double stepMoved = Math.Sqrt(((pose.X - beforeX) * (pose.X - beforeX)) + ((pose.Y - beforeY) * (pose.Y - beforeY)));
            if (stepMoved < 1e-4 && !triedBlockingDoor)
            {
                triedBlockingDoor = true;
                int doorResult = TryHandleBlockingDoorAhead(runner, pose, forward, strafe, dice, facts);
                if (doorResult > 0)
                {
                    // Opened a closed unlocked/keyed door immediately ahead: retry this stride step through the doorway.
                    i--;
                    continue;
                }

                if (doorResult < 0)
                {
                    doorRefused = true;
                    break;
                }
            }

            if (stepMoved < 1e-4 && !doorRefused && !triedSidestep)
            {
                triedSidestep = true;
                if (TrySidestepAroundObstacle(runner, pose, config, startX, startY, forward, strafe, stride, stepSeconds, dice, facts))
                {
                    if (runner.State.Area != startArea || runner.State.Ended || runner.IsAwaitingInput())
                    {
                        if (runner.State.Area == startArea)
                        {
                            SettleDiscreteGroundMotion(pose);
                        }

                        return;
                    }

                    break;
                }
            }

            if (moved >= stride - 0.02 || stepMoved < 1e-4)
            {
                break;
            }
        }

        SettleDiscreteGroundMotion(pose);
        double totalMoved = Math.Sqrt(((pose.X - startX) * (pose.X - startX)) + ((pose.Y - startY) * (pose.Y - startY)));
        if (refuseIfBlocked && totalMoved < 0.05)
        {
            if (!doorRefused)
            {
                string refusal = DescribeBlockingEntityAhead(runner, pose, config, forward, strafe)
                    ?? $"Blocked by terrain or obstacle at [{pose.X:F1}, {pose.Y:F1}].";
                facts.Add(new RefusedFact(refusal));
            }

            return;
        }

        facts.Add(new ContinuousMovedFact(runner.State.Area.QualifiedId, pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch, pose.Grounded, pose.Flying, pose.SurfaceId));
    }

    /// <summary>
    /// When a directional stride stalls against a small localized obstacle (e.g. a barrel, crate, pillar,
    /// or companion body) in an otherwise open passage (not a solid map wall edge), attempts a bounded
    /// lateral yield and forward advance via <see cref="StepOnce"/> (#13067).
    /// </summary>
    private static bool TrySidestepAroundObstacle(
        CampaignRunner runner,
        ContinuousPoseState pose,
        ContinuousAreaConfig config,
        double commandStartX,
        double commandStartY,
        double forward,
        double strafe,
        double totalStride,
        double stepSeconds,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (runner.SpatialBackend is null)
        {
            return false;
        }

        double yawRad = pose.Yaw * Math.PI / 180.0;
        double rawMoveX = (forward * Math.Sin(yawRad)) + (strafe * Math.Cos(yawRad));
        double rawMoveY = (forward * (-Math.Cos(yawRad))) + (strafe * Math.Sin(yawRad));
        double mag = Math.Sqrt((rawMoveX * rawMoveX) + (rawMoveY * rawMoveY));
        if (mag < 1e-6)
        {
            return false;
        }

        double moveX = rawMoveX / mag;
        double moveY = rawMoveY / mag;
        double rightX = -moveY;
        double rightY = moveX;

        // Budget only the remaining forward displacement from the original command start (R13067-2).
        double forwardAlready = ((pose.X - commandStartX) * moveX) + ((pose.Y - commandStartY) * moveY);
        double remainingStride = totalStride - Math.Max(0.0, forwardAlready);
        if (remainingStride < 0.15)
        {
            return false;
        }

        Definition area = runner.State.Area;
        if (area.Json.TryGetProperty("map", out JsonElement mapEl) && mapEl.ValueKind == JsonValueKind.Array)
        {
            Facing dir = Math.Abs(moveX) >= Math.Abs(moveY)
                ? (moveX >= 0 ? Facing.East : Facing.West)
                : (moveY >= 0 ? Facing.South : Facing.North);
            AreaMap map = runner.Grid.Map(area);
            int cx = Math.Clamp((int)Math.Floor(pose.X), 0, Math.Max(0, map.Width - 1));
            int cy = Math.Clamp((int)Math.Floor(pose.Y), 0, Math.Max(0, map.Height - 1));
            double distToEdge = dir switch
            {
                Facing.East => (cx + 1.0) - pose.X,
                Facing.West => pose.X - cx,
                Facing.South => (cy + 1.0) - pose.Y,
                _ => pose.Y - cy,
            };
            if (distToEdge <= config.BodyRadius + 0.35 && map.ContainsEdge(cx, cy, dir))
            {
                AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
                Edge raw = runner.Grid.BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
                string edgeKey = runner.State.EdgeKey(area, canonical);
                bool edgeBlocked = raw == Edge.Wall
                    || (raw == Edge.Secret && !runner.State.FoundSecrets.Contains(edgeKey))
                    || ((raw == Edge.Door || raw == Edge.Secret) && !runner.State.OpenedDoors.Contains(edgeKey));
                if (edgeBlocked)
                {
                    // A solid wall or closed map edge stands directly ahead: never slide around wall corners.
                    return false;
                }
            }
        }

        ISpatialSession session = runner.Continuous.SyncPlaceCollision(area, out _);
        double waistZ = pose.Z + config.BodyCenterHeight;
        double shinZ = pose.Z + Math.Min(0.25, config.BodyCenterHeight * 0.5);
        double lat = Math.Clamp((config.BodyRadius * 2.0) + 0.20, 0.55, 0.85);
        double clearForward = Math.Clamp(remainingStride * 0.75, 0.55, 1.10);

        bool SegmentClear(double ax, double ay, double bx, double by)
        {
            SpatialSegmentHit waistHit = session.CastSegment(
                new SpatialVec3(ax, waistZ, ay),
                new SpatialVec3(bx, waistZ, by));
            if (waistHit.Hit)
            {
                return false;
            }

            SpatialSegmentHit shinHit = session.CastSegment(
                new SpatialVec3(ax, shinZ, ay),
                new SpatialVec3(bx, shinZ, by));
            return !shinHit.Hit;
        }

        int chosenSide = 0;
        foreach (int side in new[] { 1, -1 })
        {
            double sideX = pose.X + (rightX * side * lat);
            double sideY = pose.Y + (rightY * side * lat);
            double fwdX = sideX + (moveX * clearForward);
            double fwdY = sideY + (moveY * clearForward);
            double centerAheadX = pose.X + (moveX * clearForward);
            double centerAheadY = pose.Y + (moveY * clearForward);

            // Require clear lateral escape, clear forward lane past the obstacle, and clear centerline
            // beyond the obstacle (proving it is a localized obstacle rather than a continuous wall).
            if (SegmentClear(pose.X, pose.Y, sideX, sideY)
                && SegmentClear(sideX, sideY, fwdX, fwdY)
                && SegmentClear(fwdX, fwdY, centerAheadX, centerAheadY))
            {
                chosenSide = side;
                break;
            }
        }

        if (chosenSide == 0)
        {
            return false;
        }

        double stallX = pose.X;
        double stallY = pose.Y;
        double latForward = (-moveY * chosenSide * Math.Sin(yawRad)) + (moveX * chosenSide * (-Math.Cos(yawRad)));
        double latStrafe = (-moveY * chosenSide * Math.Cos(yawRad)) + (moveX * chosenSide * Math.Sin(yawRad));
        double latSpeed = Math.Max(0.25, config.StrafeSpeed);
        int latSteps = Math.Clamp((int)Math.Ceiling((lat / latSpeed) / stepSeconds), 1, 16);
        for (int s = 0; s < latSteps; s++)
        {
            if (!StepOnce(runner, latForward, latStrafe, 0, 0, 0, false, false, stepSeconds, dice, facts, emitMovedFact: false)
                || runner.State.Area != area
                || runner.State.Ended
                || runner.IsAwaitingInput())
            {
                return true;
            }

            double latMoved = ((pose.X - stallX) * (rightX * chosenSide)) + ((pose.Y - stallY) * (rightY * chosenSide));
            if (latMoved >= lat - 0.05)
            {
                break;
            }
        }

        double fwdSpeed = Math.Max(0.25, config.WalkSpeed);
        double fwdTotalSeconds = Math.Clamp(remainingStride / fwdSpeed, 0.02, 4.0);
        int fwdSteps = Math.Max(1, (int)Math.Ceiling(fwdTotalSeconds / stepSeconds));
        for (int s = 0; s < fwdSteps; s++)
        {
            double preX = pose.X;
            double preY = pose.Y;
            double dt = s == fwdSteps - 1
                ? Math.Max(0.01, fwdTotalSeconds - (s * stepSeconds))
                : stepSeconds;
            if (!StepOnce(runner, forward, strafe, 0, 0, 0, false, false, dt, dice, facts, emitMovedFact: false)
                || runner.State.Area != area
                || runner.State.Ended
                || runner.IsAwaitingInput())
            {
                return true;
            }

            double totalFwdFromCommandStart = ((pose.X - commandStartX) * moveX) + ((pose.Y - commandStartY) * moveY);
            double deltaStep = Math.Sqrt(((pose.X - preX) * (pose.X - preX)) + ((pose.Y - preY) * (pose.Y - preY)));
            if (totalFwdFromCommandStart >= totalStride - 0.02 || deltaStep < 1e-4)
            {
                break;
            }
        }

        double forwardGained = ((pose.X - stallX) * moveX) + ((pose.Y - stallY) * moveY);
        return forwardGained >= Math.Min(0.15, remainingStride * 0.25);
    }

    /// <summary>
    /// Identifies an unobstructed nearby tactical body (companion, NPC, or foe) or world prop immediately
    /// ahead along the commanded direction so directional refusals name the blocker and suggest
    /// <c>goto</c>/sidestep without leaking bystanders behind intervening solid walls (#13067, R13067-1).
    /// </summary>
    private static string? DescribeBlockingEntityAhead(
        CampaignRunner runner,
        ContinuousPoseState pose,
        ContinuousAreaConfig config,
        double forward,
        double strafe)
    {
        double yawRad = pose.Yaw * Math.PI / 180.0;
        double rawMoveX = (forward * Math.Sin(yawRad)) + (strafe * Math.Cos(yawRad));
        double rawMoveY = (forward * (-Math.Cos(yawRad))) + (strafe * Math.Sin(yawRad));
        double mag = Math.Sqrt((rawMoveX * rawMoveX) + (rawMoveY * rawMoveY));
        if (mag < 1e-6)
        {
            return null;
        }

        double moveX = rawMoveX / mag;
        double moveY = rawMoveY / mag;
        Definition area = runner.State.Area;
        ISpatialSession? session = runner.SpatialBackend is not null
            ? runner.Continuous.SyncPlaceCollision(area, out _)
            : null;
        double waistZ = pose.Z + config.BodyCenterHeight;

        // If a solid map wall edge stands immediately ahead of the party, the move was stopped by that wall,
        // not by a body or prop beyond it.
        if (area.Json.TryGetProperty("map", out JsonElement mapEl) && mapEl.ValueKind == JsonValueKind.Array)
        {
            Facing dir = Math.Abs(moveX) >= Math.Abs(moveY)
                ? (moveX >= 0 ? Facing.East : Facing.West)
                : (moveY >= 0 ? Facing.South : Facing.North);
            AreaMap map = runner.Grid.Map(area);
            int cx = Math.Clamp((int)Math.Floor(pose.X), 0, Math.Max(0, map.Width - 1));
            int cy = Math.Clamp((int)Math.Floor(pose.Y), 0, Math.Max(0, map.Height - 1));
            double distToEdge = dir switch
            {
                Facing.East => (cx + 1.0) - pose.X,
                Facing.West => pose.X - cx,
                Facing.South => (cy + 1.0) - pose.Y,
                _ => pose.Y - cy,
            };
            if (distToEdge <= config.BodyRadius + 0.35 && map.ContainsEdge(cx, cy, dir))
            {
                AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
                Edge raw = runner.Grid.BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
                string edgeKey = runner.State.EdgeKey(area, canonical);
                bool edgeBlocked = raw == Edge.Wall
                    || (raw == Edge.Secret && !runner.State.FoundSecrets.Contains(edgeKey))
                    || ((raw == Edge.Door || raw == Edge.Secret) && !runner.State.OpenedDoors.Contains(edgeKey));
                if (edgeBlocked)
                {
                    return null;
                }
            }
        }

        // Measure distance to the solid obstacle immediately ahead along the movement ray so we never
        // blame a bystander standing behind an intervening wall.
        double? solidHitDist = null;
        if (session is not null)
        {
            SpatialSegmentHit forwardHit = session.CastSegment(
                new SpatialVec3(pose.X, waistZ, pose.Y),
                new SpatialVec3(pose.X + (moveX * 2.0), waistZ, pose.Y + (moveY * 2.0)));
            if (forwardHit.Hit)
            {
                solidHitDist = forwardHit.Distance;
            }
        }

        // 1. Check active unobstructed tactical bodies (companions, NPCs, enemies) directly ahead.
        if (Tactics.TacticsDomain.StateOf(runner.State.Domains).Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, Tactics.TacticalBody>? bodies)
            && Tactics.TacticsArea.Find(runner.Rules, area.QualifiedId) is Tactics.TacticsArea setup)
        {
            string? bestBody = null;
            double bestDist = double.MaxValue;
            Tactics.TacticsState tacticsState = Tactics.TacticsDomain.StateOf(runner.State.Domains);
            foreach (Tactics.TacticalBody body in bodies.Values)
            {
                Tactics.BodyPlacement? placement = setup.ResolvePlacement(body.Id, tacticsState, runner.State);
                if (placement is null || placement.Party)
                {
                    continue;
                }

                double bx = body.HasWorldPose ? body.WorldX!.Value : body.X + 0.5;
                double by = body.HasWorldPose ? body.WorldY!.Value : body.Y + 0.5;
                double dx = bx - pose.X;
                double dy = by - pose.Y;
                double along = (dx * moveX) + (dy * moveY);
                double lateral = Math.Abs((-dx * moveY) + (dy * moveX));
                double bodyRadius = Math.Max(0.3, placement.Radius);
                double maxAlong = config.BodyRadius + bodyRadius + 0.35;
                double maxLateral = config.BodyRadius + bodyRadius + 0.05;
                if (along <= 0.05 || along > maxAlong || lateral > maxLateral || along >= bestDist)
                {
                    continue;
                }

                // Never blame a bystander behind or on the far side of an intervening solid wall (R13067-1).
                if (solidHitDist is double wallDist && wallDist < along)
                {
                    continue;
                }

                if (session is not null)
                {
                    SpatialSegmentHit toBodyHit = session.CastSegment(
                        new SpatialVec3(pose.X, waistZ, pose.Y),
                        new SpatialVec3(bx, waistZ, by));
                    if (toBodyHit.Hit)
                    {
                        continue;
                    }
                }

                bestDist = along;
                bestBody = $"Blocked by {placement.Name} ({body.Id}) at [{bx:F1}, {by:F1}]. Try 'goto <x> <y>' or stepping sideways around them.";
            }

            if (bestBody is not null)
            {
                return bestBody;
            }
        }

        // 2. Check nearby in-sight non-door world interactables / props directly ahead (not occluded by a closer wall).
        WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(runner);
        string? bestProp = null;
        double bestPropDist = double.MaxValue;
        foreach (WorldTargetSummary candidate in eval.Candidates)
        {
            if (candidate.Kind == "door" || !candidate.InSight || candidate.Distance > 1.8)
            {
                continue;
            }

            double dx = candidate.X - pose.X;
            double dy = candidate.Y - pose.Y;
            double along = (dx * moveX) + (dy * moveY);
            double lateral = Math.Abs((-dx * moveY) + (dy * moveX));
            double maxPropLateral = Math.Max(0.45, config.BodyRadius + 0.30);
            if (along <= 0.05 || along > 1.6 || lateral > maxPropLateral || along >= bestPropDist)
            {
                continue;
            }

            if (solidHitDist is double hitDist && hitDist + 0.45 < along)
            {
                continue;
            }

            bestPropDist = along;
            bestProp = $"Blocked by {candidate.Name} ({candidate.Id}) at [{candidate.X:F1}, {candidate.Y:F1}]. Try 'goto <x> <y>' or stepping sideways around it.";
        }

        return bestProp;
    }

    /// <summary>
    /// Establishes a clean stationary ground boundary at the end of a completed discrete continuous
    /// movement command (<c>move</c>, stride, <c>goto</c>) so subsequent commands match identically
    /// across an ordinary save/reload without persisting opaque Engine solver internals (#12013).
    /// Airborne and flying arcs keep their vertical continuation intact.
    /// </summary>
    private static void SettleDiscreteGroundMotion(ContinuousPoseState pose)
    {
        if (pose.Grounded && !pose.Flying)
        {
            pose.Continuation = pose.Continuation with { VelocityX = 0f, VelocityZ = 0f, HostState = null };
        }
    }

    /// <summary>
    /// Initializes live grounded Engine <c>CharacterMotion</c> before a ground-dependent launch
    /// (<c>jump</c> / <c>leap</c>) when the mover has no active solver <c>HostState</c> (fresh reload,
    /// idle braking settle, or completed discrete ground move — #12013), via a pure spatial probe
    /// without committing an extra gameplay step or advancing trigger/hazard timers.
    /// </summary>
    private static void EnsureGroundedEngineMotion(
        CampaignRunner runner,
        ContinuousPoseState pose,
        double stepSeconds)
    {
        CampaignState state = runner.State;
        Definition area = state.Area;
        if (!ContinuousAreaConfig.IsContinuous(area))
        {
            return;
        }

        if (!pose.Active || pose.Area != area)
        {
            ContinuousAreaConfig initCfg = runner.Continuous.ConfigOf(area);
            pose.Place(area, new WorldPose(new WorldPoint(area.QualifiedId, state.X + 0.5, state.Y + 0.5, initCfg.Geometry?.FloorZ ?? 0.0), (int)state.Facing * 90.0));
        }

        if (pose.Flying || (pose.StepsAdmitted > 0 && (!pose.Grounded || pose.Continuation.HostState is not null)))
        {
            return;
        }

        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        ISpatialSession session = runner.Continuous.SyncPlaceCollision(area, out IReadOnlyList<SpatialMovingMesh> movingMeshes);
        SpatialVec3 bodyCenter = ContinuousWorld.ToEngineBodyCenter(pose.Pose.Point, config.BodyCenterHeight);
        SpatialStepCommand probeCommand = new(
            Forward: 0,
            Strafe: 0,
            HeadingYawRadians: pose.Yaw * Math.PI / 180.0,
            Vertical: 0,
            JumpPressed: false,
            JumpHeld: false,
            Crouch: false,
            Flying: false,
            FlightSpeed: 0,
            FlightAcceleration: 0,
            FlightDrag: 0,
            StepSeconds: stepSeconds,
            SpeedScale: 1.0,
            JumpScale: 1.0,
            Sequence: ++pose.Sequence,
            MovingMeshes: movingMeshes);

        SpatialStepResult probe = session.ProposeCharacterStep(bodyCenter, pose.Continuation, probeCommand, config.ToSessionOptions());
        if (probe.Grounded)
        {
            pose.Continuation = probe.Continuation;
            if (pose.StepsAdmitted == 0)
            {
                pose.StepsAdmitted = 1;
            }
        }
        else if (pose.StepsAdmitted > 0)
        {
            pose.Continuation = pose.Continuation with { Grounded = false, HostState = null };
        }
    }

    /// <summary>
    /// Checks for a closed <c>area.map</c> door immediately ahead along the commanded continuous movement vector.
    /// Returns <c>1</c> if the door opened (collision synced), <c>-1</c> if a locked/closed door refused entry
    /// (with its specific refusal already emitted), or <c>0</c> if no closed door blocks the path.
    /// </summary>
    private static int TryHandleBlockingDoorAhead(
        CampaignRunner runner,
        ContinuousPoseState pose,
        double forward,
        double strafe,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Definition area = runner.State.Area;
        if (!area.Json.TryGetProperty("map", out JsonElement mapEl) || mapEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        double yawRad = pose.Yaw * Math.PI / 180.0;
        double moveX = (forward * Math.Sin(yawRad)) + (strafe * Math.Cos(yawRad));
        double moveY = (forward * (-Math.Cos(yawRad))) + (strafe * Math.Sin(yawRad));
        if ((moveX * moveX) + (moveY * moveY) < 1e-6)
        {
            return 0;
        }

        Facing dir = Math.Abs(moveX) >= Math.Abs(moveY)
            ? (moveX >= 0 ? Facing.East : Facing.West)
            : (moveY >= 0 ? Facing.South : Facing.North);

        AreaMap map = runner.Grid.Map(area);
        int cx = Math.Clamp((int)Math.Floor(pose.X), 0, Math.Max(0, map.Width - 1));
        int cy = Math.Clamp((int)Math.Floor(pose.Y), 0, Math.Max(0, map.Height - 1));
        double distToEdge = dir switch
        {
            Facing.East => (cx + 1.0) - pose.X,
            Facing.West => pose.X - cx,
            Facing.South => (cy + 1.0) - pose.Y,
            _ => pose.Y - cy,
        };
        if (distToEdge > 0.75 || !map.ContainsEdge(cx, cy, dir))
        {
            return 0;
        }

        AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
        Edge raw = runner.Grid.BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
        string edgeKey = runner.State.EdgeKey(area, canonical);
        bool isClosedDoor = (raw == Edge.Door || (raw == Edge.Secret && runner.State.FoundSecrets.Contains(edgeKey)))
            && !runner.State.OpenedDoors.Contains(edgeKey);
        if (!isClosedDoor)
        {
            return 0;
        }

        bool opened = runner.Doors.OpenEdge(canonical, "open", dice, facts);
        if (opened)
        {
            runner.Continuous.SyncPlaceCollision(area, out _);
            return 1;
        }

        return -1;
    }

    private sealed class StepStrideCommand : Command<(string Direction, double? Stride)>
    {
        public override string Verb => "step";

        public override IReadOnlyList<string> Syntax => ["step <forward|back|strafe_left|strafe_right> [stride]"];

        public override string Description => "Takes one discrete collision-checked stride in a continuous 3D area (default stride from area/campaign config, usually 2.0m).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Direction, double? Stride) payload)
        {
            payload = default;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count is < 2 or > 3)
            {
                return false;
            }

            string dir = words[1].ToLowerInvariant().Replace('-', '_');
            if (dir is not ("forward" or "back" or "strafe_left" or "strafe_right"))
            {
                return false;
            }

            double? stride = null;
            if (words.Count == 3)
            {
                if (!double.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) || parsed <= 0)
                {
                    return false;
                }

                stride = Math.Clamp(parsed, 0.25, 16.0);
            }

            payload = (dir, stride);
            return true;
        }

        public override void Run(DomainContext context, (string Direction, double? Stride) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            double stride = payload.Stride ?? ContinuousAreaConfig.ResolveStepStride(runner.State.Area, runner.State.Campaign);
            double forward = payload.Direction == "forward" ? 1 : payload.Direction == "back" ? -1 : 0;
            double strafe = payload.Direction == "strafe_right" ? 1 : payload.Direction == "strafe_left" ? -1 : 0;
            RunContinuousStride(runner, forward, strafe, stride, context.Dice, campaign.FactSink);
        }
    }

    private sealed class MovementModeCommand : Command<string?>
    {
        public override string Verb => "movement";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["movement", "movement <free|step|toggle>"];

        public override string Description => "Inspects or switches continuous 3D movement between free (smooth velocity) and step-based movement.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = null;
            if (!IsActive(CampaignContext.Of(context).Campaign) || words.Count > 2)
            {
                return false;
            }

            if (words.Count == 1)
            {
                return true;
            }

            string arg = words[1].ToLowerInvariant();
            if (arg is "free" or "step" or "toggle")
            {
                payload = arg;
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            ContinuousPoseState pose = StateOf(runner.State.Domains);
            string current = pose.MovementMode ?? ContinuousAreaConfig.ResolveMovementMode(runner.State.Area, runner.State.Campaign);
            if (payload is null)
            {
                campaign.FactSink.Add(new TextFact($"Movement mode: {current}."));
                return;
            }

            string next = payload == "toggle"
                ? (string.Equals(current, "step", StringComparison.OrdinalIgnoreCase) ? "free" : "step")
                : payload;
            pose.MovementMode = next;
            campaign.FactSink.Add(new TextFact($"Movement mode set to {next}."));
        }
    }
}
