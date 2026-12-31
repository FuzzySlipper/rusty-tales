using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Per-session transient cache tracking what bodies, goals, ignored areas, dynamic
/// navigation areas, and named point sets have been synchronized into the active
/// Engine <see cref="ISpatialSession"/> crowd. Cleared automatically whenever the
/// continuous spatial session closes or changes area.
/// </summary>
internal sealed class ContinuousCrowdCache
{
    public Dictionary<ulong, SpatialCrowdBody> Bodies { get; } = [];

    public Dictionary<ulong, SpatialCrowdGoal> Goals { get; } = [];

    public Dictionary<ulong, ulong[]> IgnoredAreas { get; } = [];

    public Dictionary<ulong, SpatialNavArea> NavAreas { get; } = [];

    public Dictionary<ulong, SpatialVec3[]> PointSets { get; } = [];

    public SpatialVec3? LastPartyPos { get; set; }

    public long LastPartyPosMs { get; set; } = -1;

    public long SyncedNavOverlaysRevision { get; set; } = -1;

    public void Clear()
    {
        Bodies.Clear();
        Goals.Clear();
        IgnoredAreas.Clear();
        NavAreas.Clear();
        PointSets.Clear();
        LastPartyPos = null;
        LastPartyPosMs = -1;
        SyncedNavOverlaysRevision = -1;
    }
}

internal sealed partial class TacticalWorld
{
    private const double CrowdMaxSubstepSeconds = 0.1;

    /// <summary>Deterministic non-zero 64-bit FNV-1a ID for crowd bodies, nav areas, and point sets.</summary>
    internal static ulong StableCrowdId(string prefix, string id)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in prefix)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }

        hash ^= ':';
        hash *= 1099511628211UL;
        foreach (char c in id)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }

        return hash == 0UL ? 1UL : hash;
    }

    internal static ulong CrowdBodyId(string bodyId) => StableCrowdId("body", bodyId);

    internal static ulong NavAreaId(string areaName) => StableCrowdId("nav", areaName);

    internal static ulong HazardNavAreaId(string surfaceId) => StableCrowdId("haz", surfaceId);

    internal static ulong NavPointSetId(string setName) => StableCrowdId("pts", setName);

    /// <summary>Whether Engine local-avoidance crowd stepping is active for ground body <paramref name="body"/> right now.</summary>
    internal bool IsCrowdReadyFor(TacticalBody body)
    {
        if (!IsContinuous || _context.Runner.SpatialBackend is null || _state.Pacing.IsHolding)
        {
            return false;
        }

        BodyPlacement placement = PlacementOf(body);
        if (placement.Party || placement.Flying)
        {
            return false;
        }

        ISpatialSession session = _context.Runner.Continuous.SyncPlaceCollision(Area, out _);
        return session.HasCrowd
            && _context.Runner.Continuous.EnsureNavigation(Area)
            && session.EnsureCrowd();
    }

    /// <summary>Translates a Tales 3D position into Engine Y-up coordinates.</summary>
    private static SpatialVec3 ToEngineVec(double x, double y, double z) => new(x, z, y);

    private static SpatialVec3 ToEngineVec(SpatialVec3 tales) => new(tales.X, tales.Z, tales.Y);

    private static SpatialVec3 FromEngineVec(SpatialVec3 engine) => new(engine.X, engine.Z, engine.Y);

    /// <summary>Assigns a crowd locomotion goal to <paramref name="body"/> for the next movement step.</summary>
    internal void SetDesiredCrowdGoal(
        TacticalBody body,
        SpatialCrowdGoal goal,
        double speedScale = 1.0,
        bool avoidHazards = false,
        string? faceTargetId = null)
    {
        body.DesiredCrowdGoal = goal;
        body.DesiredSpeedScale = Math.Max(0.05, speedScale);
        body.LastAvoidHazards = avoidHazards;
        body.CrowdFaceTargetId = faceTargetId;
    }

    /// <summary>Immediately translates <paramref name="body"/>'s active <see cref="TacticalBody.ScriptGoal"/> into its crowd goal.</summary>
    internal void RefreshCrowdGoalFor(TacticalBody body)
    {
        if (body.ScriptGoal is not ScriptBodyGoal sg)
        {
            body.DesiredCrowdGoal = null;
            body.DesiredSpeedScale = 1.0;
            body.CrowdFaceTargetId = null;
            return;
        }

        body.DesiredCrowdGoal = BuildCrowdGoalFromScript(body, sg);
        body.DesiredSpeedScale = Math.Max(0.05, sg.SpeedScale);
        body.LastAvoidHazards = true;
    }

    private SpatialCrowdGoal BuildCrowdGoalFromScript(TacticalBody body, ScriptBodyGoal sg)
    {
        ulong cid = CrowdBodyId(body.Id);
        ulong targetCid = !string.IsNullOrWhiteSpace(sg.TargetBody) && Body(sg.TargetBody) is TacticalBody tb && !IsBodyDown(tb)
            ? CrowdBodyId(tb.Id)
            : 0UL;

        switch (sg.Kind)
        {
            case "stand":
                return new SpatialCrowdGoal(cid, SpatialCrowdAim.Stand);

            case "go":
            {
                SpatialVec3 pt = sg.Pos ?? WorldPosOf(body);
                return new SpatialCrowdGoal(
                    cid,
                    SpatialCrowdAim.Go,
                    Point: ToEngineVec(pt),
                    Whom: targetCid,
                    Distance: (float)Math.Max(0.1, sg.Distance),
                    AtFullSpeed: sg.AtFullSpeed);
            }

            case "go_and_face":
            {
                SpatialVec3 pt = sg.Pos ?? WorldPosOf(body);
                double yawRad = (sg.Yaw ?? YawOf(body)) * (Math.PI / 180.0);
                return new SpatialCrowdGoal(
                    cid,
                    SpatialCrowdAim.Go,
                    Point: ToEngineVec(pt),
                    Whom: targetCid,
                    Distance: (float)Math.Max(0.1, sg.Distance),
                    Faces: true,
                    YawRadians: yawRad,
                    AtFullSpeed: sg.AtFullSpeed);
            }

            case "follow":
            {
                ulong leaderCid = targetCid != 0UL
                    ? targetCid
                    : Setup.Party is BodyPlacement party ? CrowdBodyId(party.Id) : 0UL;
                return leaderCid != 0UL
                    ? new SpatialCrowdGoal(
                        cid,
                        SpatialCrowdAim.Follow,
                        Whom: leaderCid,
                        Distance: (float)Math.Max(0.4, sg.Distance),
                        Right: (float)sg.Right)
                    : new SpatialCrowdGoal(cid, SpatialCrowdAim.Stand);
            }

            case "flee":
            {
                if (targetCid != 0UL)
                {
                    return new SpatialCrowdGoal(cid, SpatialCrowdAim.Flee, Whom: targetCid, Distance: (float)Math.Max(0.5, sg.Distance));
                }

                SpatialVec3 fromPt = sg.Pos ?? WorldPosOf(body);
                return new SpatialCrowdGoal(cid, SpatialCrowdAim.Flee, Point: ToEngineVec(fromPt), Distance: (float)Math.Max(0.5, sg.Distance));
            }

            case "nearest":
            {
                ulong setId = !string.IsNullOrWhiteSpace(sg.PointSet) ? NavPointSetId(sg.PointSet) : 0UL;
                return setId != 0UL
                    ? new SpatialCrowdGoal(cid, SpatialCrowdAim.Nearest, Whom: setId, Distance: (float)Math.Max(0.1, sg.Distance))
                    : new SpatialCrowdGoal(cid, SpatialCrowdAim.Stand);
            }

            default:
                return new SpatialCrowdGoal(cid, SpatialCrowdAim.Stand);
        }
    }

    /// <summary>Executes one Think tick for a body carrying an explicit <see cref="TacticalBody.ScriptGoal"/>.</summary>
    internal void DoScriptGoal(TacticalBody body, BodyPlacement placement, TacticalBody? visibleTarget, double stepSeconds)
    {
        if (body.ScriptGoal is not ScriptBodyGoal sg)
        {
            return;
        }

        // Opportunistic firing when engage is enabled and a visible hostile target exists.
        string? faceTargetId = null;
        if (sg.Engage && visibleTarget is not null && !IsBodyDown(visibleTarget))
        {
            SpatialVec3 tPos = WorldPosOf(visibleTarget);
            FaceContinuous(body, new WorldPoint(Area.QualifiedId, tPos.X, tPos.Y, tPos.Z));
            BehaviorState dummyState = DefaultCompanionState;
            TryAct(body, dummyState, visibleTarget);
            faceTargetId = visibleTarget.Id;
        }

        if (IsCrowdReadyFor(body))
        {
            SetDesiredCrowdGoal(body, BuildCrowdGoalFromScript(body, sg), sg.SpeedScale, avoidHazards: true, faceTargetId: faceTargetId);
            return;
        }

        // Non-crowd / flying fallback so set_body_goal still works identically in headless runs.
        StepScriptGoalFallback(body, placement, sg, stepSeconds);
    }

    /// <summary>Runs a periodic Think tick for a body with <see cref="TacticalBody.ScriptGoal"/> that has no <c>tactical_behavior</c>.</summary>
    internal void ThinkScriptGoalOnly(TacticalBody body)
    {
        BehaviorMind mind = body.Mind ??= new BehaviorMind { State = "script_goal", SinceMs = NowMs, NextMs = NowMs };
        if (NowMs < mind.NextMs)
        {
            return;
        }

        mind.NextMs = NowMs + CompanionThinkMs;
        TacticalBody? target = null;
        if (body.ScriptGoal?.Engage == true)
        {
            SpatialVec3 selfPos = WorldPosOf(body);
            double bestDist = double.MaxValue;
            foreach (TacticalBody other in _bodies.Values)
            {
                if (!IsHostile(body, other))
                {
                    continue;
                }

                SpatialVec3 otherPos = WorldPosOf(other);
                double dist = Math.Sqrt(Math.Pow(otherPos.X - selfPos.X, 2) + Math.Pow(otherPos.Y - selfPos.Y, 2) + Math.Pow(otherPos.Z - selfPos.Z, 2));
                if (dist <= 16.0 && dist < bestDist && SeesContinuous(body, other).Seen)
                {
                    bestDist = dist;
                    target = other;
                }
            }

            if (target is not null)
            {
                mind.Target = target.Id;
                mind.Seen = (target.X, target.Y);
                mind.SeenMs = NowMs;
            }
        }

        DoScriptGoal(body, PlacementOf(body), target, stepSeconds: CompanionThinkMs / 1000.0);
    }

    private void StepScriptGoalFallback(TacticalBody body, BodyPlacement placement, ScriptBodyGoal sg, double stepSeconds)
    {
        SpatialVec3 selfPos = WorldPosOf(body);
        switch (sg.Kind)
        {
            case "stand":
                return;

            case "go":
            case "go_and_face":
            {
                if (sg.Pos is not SpatialVec3 dest) return;
                double dist = HorizontalDist(selfPos, dest);
                if (dist <= Math.Max(0.2, sg.Distance))
                {
                    if (sg.Kind == "go_and_face" && sg.Yaw is double gy)
                    {
                        SetBodyWorldPose(body, selfPos.X, selfPos.Y, selfPos.Z, gy);
                    }

                    NotifyScriptGoalArrived(body, sg, selfPos);
                    return;
                }

                StepContinuousBody(body, new WorldPoint(Area.QualifiedId, dest.X, dest.Y, dest.Z), toward: true, stepSeconds: stepSeconds, speedScale: sg.SpeedScale, avoidHazards: true);
                SpatialVec3 after = WorldPosOf(body);
                if (HorizontalDist(after, dest) <= Math.Max(0.2, sg.Distance))
                {
                    if (sg.Kind == "go_and_face" && sg.Yaw is double gy)
                    {
                        SetBodyWorldPose(body, after.X, after.Y, after.Z, gy);
                    }

                    NotifyScriptGoalArrived(body, sg, after);
                }

                return;
            }

            case "nearest":
            {
                IReadOnlyList<SpatialVec3> pts = ResolveNavPointsForArea(sg.PointSet);
                if (pts.Count == 0) return;
                SpatialVec3 best = pts[0];
                double bestD = HorizontalDist(selfPos, best);
                for (int i = 1; i < pts.Count; i++)
                {
                    double d = HorizontalDist(selfPos, pts[i]);
                    if (d < bestD)
                    {
                        bestD = d;
                        best = pts[i];
                    }
                }

                if (bestD <= Math.Max(0.2, sg.Distance))
                {
                    NotifyScriptGoalArrived(body, sg, selfPos);
                    return;
                }

                StepContinuousBody(body, new WorldPoint(Area.QualifiedId, best.X, best.Y, best.Z), toward: true, stepSeconds: stepSeconds, speedScale: sg.SpeedScale, avoidHazards: true);
                SpatialVec3 after = WorldPosOf(body);
                if (HorizontalDist(after, best) <= Math.Max(0.2, sg.Distance))
                {
                    NotifyScriptGoalArrived(body, sg, after);
                }

                return;
            }

            case "follow":
            {
                TacticalBody? leader = !string.IsNullOrWhiteSpace(sg.TargetBody) ? Body(sg.TargetBody) : (Setup.Party is BodyPlacement p ? Body(p.Id) : null);
                if (leader is null) return;
                SpatialVec3 lp = WorldPosOf(leader);
                double rad = YawOf(leader) * (Math.PI / 180.0);
                double gx = lp.X + (Math.Cos(rad) * sg.Right) - (Math.Sin(rad) * sg.Distance);
                double gy = lp.Y + (Math.Sin(rad) * sg.Right) + (Math.Cos(rad) * sg.Distance);
                double gz = _context.Runner.Grid.GroundAt(Area, gx, gy);
                if (HorizontalDist(selfPos, new SpatialVec3(gx, gy, gz)) > 0.45)
                {
                    StepContinuousBody(body, new WorldPoint(Area.QualifiedId, gx, gy, gz), toward: true, stepSeconds: stepSeconds, speedScale: sg.SpeedScale, avoidHazards: true);
                }

                return;
            }

            case "flee":
            {
                SpatialVec3 fromPt = !string.IsNullOrWhiteSpace(sg.TargetBody) && Body(sg.TargetBody) is TacticalBody tb
                    ? WorldPosOf(tb)
                    : sg.Pos ?? selfPos;
                if (HorizontalDist(selfPos, fromPt) >= sg.Distance)
                {
                    NotifyScriptGoalArrived(body, sg, selfPos);
                    return;
                }

                StepContinuousBody(body, new WorldPoint(Area.QualifiedId, fromPt.X, fromPt.Y, fromPt.Z), toward: false, stepSeconds: stepSeconds, speedScale: sg.SpeedScale, avoidHazards: true);
                SpatialVec3 after = WorldPosOf(body);
                if (HorizontalDist(after, fromPt) >= sg.Distance)
                {
                    NotifyScriptGoalArrived(body, sg, after);
                }

                return;
            }
        }
    }

    /// <summary>Synchronizes bodies, nav areas, point sets, goals, and steps the Engine crowd during <c>ClockPhase.Movement</c>.</summary>
    internal void StepContinuousCrowd(long startMs, long endMs)
    {
        if (!IsContinuous || _context.Runner.SpatialBackend is null || _state.Pacing.IsHolding)
        {
            return;
        }

        long dtMs = endMs - startMs;
        if (dtMs <= 0)
        {
            return;
        }

        ContinuousWorld continuous = _context.Runner.Continuous;
        ISpatialSession session = continuous.SyncPlaceCollision(Area, out _);
        if (!session.HasCrowd || !continuous.EnsureNavigation(Area) || !session.EnsureCrowd())
        {
            return;
        }

        ContinuousCrowdCache cache = continuous.CrowdCache;
        ContinuousAreaConfig areaCfg = continuous.ConfigOf(Area);

        // 1. Sync dynamic script nav areas + active hazard/fluid continuous surfaces onto the grid.
        List<ulong> activeHazardIds = SyncCrowdNavAreas(session, cache, areaCfg);

        // 2. Sync authored/generated tactics.nav_points + runtime set_nav_points sets.
        SyncCrowdPointSets(session, cache);

        // 3. Sync crowd bodies (party as Product mover, static obstacles as Product, active ground bodies as Crowd).
        Dictionary<ulong, TacticalBody> crowdControlled = [];
        List<SpatialCrowdBody> upserts = [];
        List<SpatialCrowdPlace> places = [];
        HashSet<ulong> aliveIds = [];

        foreach (TacticalBody body in _bodies.Values)
        {
            if (IsBodyDown(body))
            {
                continue;
            }

            BodyPlacement placement = PlacementOf(body);
            if (placement.Flying)
            {
                continue;
            }

            ulong cid = CrowdBodyId(body.Id);
            aliveIds.Add(cid);

            SpatialVec3 pos = WorldPosOf(body);
            double yawRad = YawOf(body) * (Math.PI / 180.0);
            bool isStaticObstacle = !placement.Party
                && body.ScriptGoal is null
                && BehaviorOf(body) is null
                && placement.CompanionId is null
                && placement.Route.Count == 0
                && placement.Waypoints.Count == 0
                && !body.IsPerson;
            bool isProductMoved = placement.Party || isStaticObstacle;
            SpatialCrowdMover mover = isProductMoved ? SpatialCrowdMover.Product : SpatialCrowdMover.Crowd;

            float speed = (float)Math.Clamp(
                Math.Round(placement.EffectiveMoveSpeed * Math.Max(0.05, body.DesiredSpeedScale) * FootingAt(pos).Speed, 2),
                0.1,
                30.0);
            float weight = placement.Party
                ? Math.Max(placement.Crowd.Weight, 2.5f)
                : isStaticObstacle
                    ? Math.Max(placement.Crowd.Weight, 10.0f)
                    : placement.Crowd.Weight;
            float room = placement.Crowd.Room;
            if (!isProductMoved && BehaviorOf(body) is TacticalBehavior beh
                && body.Mind is BehaviorMind mind
                && beh.States.TryGetValue(mind.State, out BehaviorState? curSt)
                && curSt.Do == "follow_party"
                && curSt.Separation > 0)
            {
                room = Math.Max(room, (float)Math.Max(0.05, curSt.Separation - (placement.Radius * 2.0)));
            }

            SpatialCrowdBody descriptor = new(
                cid,
                ToEngineVec(pos),
                yawRad,
                Radius: (float)Math.Clamp(placement.Radius, 0.15, 2.0),
                Length: (float)Math.Clamp(placement.Radius * 2.0, 0.3, 4.0),
                Height: (float)Math.Clamp(placement.Height, 0.4, 4.0),
                Speed: speed,
                Weight: weight,
                Room: room,
                Narrows: placement.Crowd.Narrows,
                Acceleration: placement.Crowd.Acceleration,
                GridId: 0,
                Leaps: placement.Crowd.Leaps,
                Mover: mover);

            bool newlyAdded = !cache.Bodies.TryGetValue(cid, out SpatialCrowdBody existing);
            if (newlyAdded || !CrowdBodyConfigMatches(existing, descriptor))
            {
                upserts.Add(descriptor);
                cache.Bodies[cid] = descriptor;
            }

            if (placement.Party)
            {
                SpatialVec3 velocity = default;
                if (cache.LastPartyPos is SpatialVec3 prev && cache.LastPartyPosMs >= 0 && endMs > cache.LastPartyPosMs)
                {
                    double dt = (endMs - cache.LastPartyPosMs) / 1000.0;
                    velocity = ToEngineVec((pos.X - prev.X) / dt, (pos.Y - prev.Y) / dt, (pos.Z - prev.Z) / dt);
                }

                cache.LastPartyPos = pos;
                cache.LastPartyPosMs = endMs;
                places.Add(new SpatialCrowdPlace(cid, ToEngineVec(pos), velocity, yawRad));
                session.SetCrowdFocus(ToEngineVec(pos), near: 24f, far: 48f);
                body.CrowdNeedsPlace = false;
            }
            else if (isStaticObstacle || body.CrowdNeedsPlace)
            {
                places.Add(new SpatialCrowdPlace(cid, ToEngineVec(pos), default, yawRad));
                body.CrowdNeedsPlace = false;
            }

            if (!isProductMoved)
            {
                crowdControlled[cid] = body;
            }
        }

        List<ulong> removedBodies = [];
        foreach (ulong oldId in cache.Bodies.Keys.ToList())
        {
            if (!aliveIds.Contains(oldId))
            {
                removedBodies.Add(oldId);
                cache.Bodies.Remove(oldId);
                cache.Goals.Remove(oldId);
                cache.IgnoredAreas.Remove(oldId);
            }
        }

        if (upserts.Count > 0 || removedBodies.Count > 0)
        {
            session.SetCrowdBodies(upserts, removedBodies);
        }

        if (places.Count > 0)
        {
            session.PlaceCrowdBodies(places);
        }

        if (crowdControlled.Count == 0)
        {
            return;
        }

        // 4. Sync goals & per-body ignored navigation areas.
        List<SpatialCrowdGoal> changedGoals = [];
        foreach ((ulong cid, TacticalBody body) in crowdControlled)
        {
            if (body.ScriptGoal is not null && body.DesiredCrowdGoal is null)
            {
                RefreshCrowdGoalFor(body);
            }

            SpatialCrowdGoal goal = body.DesiredCrowdGoal ?? new SpatialCrowdGoal(cid, SpatialCrowdAim.Stand);
            if (!cache.Goals.TryGetValue(cid, out SpatialCrowdGoal prevGoal) || !CrowdGoalMatches(prevGoal, goal))
            {
                changedGoals.Add(goal);
                cache.Goals[cid] = goal;
            }

            ulong[] desiredIgnored = ComputeIgnoredNavAreas(body, activeHazardIds);
            if (!cache.IgnoredAreas.TryGetValue(cid, out ulong[]? prevIgnored) || !prevIgnored.AsSpan().SequenceEqual(desiredIgnored))
            {
                session.SetCrowdIgnoredAreas(cid, desiredIgnored);
                cache.IgnoredAreas[cid] = desiredIgnored;
            }
        }

        if (changedGoals.Count > 0)
        {
            session.SetCrowdGoals(changedGoals);
        }

        // 5. Step the deterministic Engine crowd in bounded substeps so long waits never tunnel.
        double remaining = dtMs / 1000.0;
        while (remaining > 1e-4)
        {
            float slice = (float)Math.Min(remaining, CrowdMaxSubstepSeconds);
            session.StepCrowd(slice);
            remaining -= slice;
        }

        // 6. Read back updated walker positions, apply safety/hazard checks, commit movement, and emit arrivals.
        IReadOnlyList<SpatialCrowdWalker> walkers = session.ReadCrowdWalkers();
        List<SpatialCrowdPlace> hazardReverts = [];
        foreach (SpatialCrowdWalker walker in walkers)
        {
            if (!crowdControlled.TryGetValue(walker.Id, out TacticalBody? body) || !_bodies.ContainsKey(body.Id))
            {
                continue;
            }

            body.LastCrowdState = walker.State;
            body.LastCrowdHeldSeconds = walker.HeldSeconds;
            body.LastCrowdDistanceLeft = walker.DistanceLeft;
            body.LastCrowdSideways = walker.Sideways;

            SpatialVec3 before = WorldPosOf(body);
            SpatialVec3 rawAfter = FromEngineVec(walker.Position);
            double clampedX = Math.Clamp(rawAfter.X, areaCfg.BoundsMin.X, areaCfg.BoundsMax.X);
            double clampedY = Math.Clamp(rawAfter.Y, areaCfg.BoundsMin.Y, areaCfg.BoundsMax.Y);
            double clampedZ = Math.Clamp(rawAfter.Z, areaCfg.BoundsMin.Z, areaCfg.BoundsMax.Z);

            // Safety belt: revert if a hazard-avoiding body was nudged into an active hazardous/fluid surface.
            BodyPlacement placement = PlacementOf(body);
            if (body.LastAvoidHazards
                && (IsHazardousOrFluidSurface(areaCfg, clampedX, clampedY, clampedZ)
                    || LetsItselfBeSwept(placement, before, clampedX, clampedY, clampedZ)))
            {
                hazardReverts.Add(new SpatialCrowdPlace(walker.Id, ToEngineVec(before), default, YawOf(body) * (Math.PI / 180.0)));
                continue;
            }

            double yawDeg = ResolveCrowdReadbackYaw(body, walker, clampedX, clampedY);
            SetBodyWorldPose(body, clampedX, clampedY, clampedZ, yawDeg, fromCrowd: true);
            CommitContinuousBodyMovement(body, before, clampedX, clampedY, clampedZ);

            if (body.ScriptGoal is ScriptBodyGoal sg && !body.CrowdArrivedEmitted)
            {
                CheckScriptGoalArrival(body, sg, walker, new SpatialVec3(clampedX, clampedY, clampedZ), endMs);
            }
        }

        if (hazardReverts.Count > 0)
        {
            session.PlaceCrowdBodies(hazardReverts);
        }
    }

    private double ResolveCrowdReadbackYaw(TacticalBody body, SpatialCrowdWalker walker, double x, double y)
    {
        // Keep aiming at an active hostile target while shooting/engaging.
        if (body.CrowdFaceTargetId is string targetId
            && Body(targetId) is TacticalBody target
            && !IsBodyDown(target))
        {
            SpatialVec3 tPos = WorldPosOf(target);
            double dx = tPos.X - x;
            double dy = tPos.Y - y;
            if ((dx * dx) + (dy * dy) > 1e-4)
            {
                return ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
            }
        }

        return ContinuousAreaConfig.NormalizeYaw(walker.YawRadians * (180.0 / Math.PI));
    }

    private void CheckScriptGoalArrival(TacticalBody body, ScriptBodyGoal sg, SpatialCrowdWalker walker, SpatialVec3 pos, long atMs)
    {
        bool arrived = false;
        switch (sg.Kind)
        {
            case "go":
            case "go_and_face":
                if (sg.Pos is SpatialVec3 dest)
                {
                    double dist = HorizontalDist(pos, dest);
                    arrived = dist <= Math.Max(sg.Distance + 0.25, 0.55)
                        || (walker.State == SpatialCrowdState.Stands
                            && walker.DistanceLeft <= sg.Distance + 0.35
                            && dist <= Math.Max(sg.Distance + 1.0, 1.25));
                }

                break;

            case "nearest":
            {
                IReadOnlyList<SpatialVec3> pts = ResolveNavPointsForArea(sg.PointSet);
                if (pts.Count > 0)
                {
                    double nearestDist = double.MaxValue;
                    foreach (SpatialVec3 pt in pts)
                    {
                        nearestDist = Math.Min(nearestDist, HorizontalDist(pos, pt));
                    }

                    arrived = nearestDist <= Math.Max(sg.Distance + 0.25, 0.55)
                        || (walker.State == SpatialCrowdState.Stands
                            && walker.DistanceLeft <= sg.Distance + 0.35
                            && nearestDist <= Math.Max(sg.Distance + 1.0, 1.25));
                }

                break;
            }

            case "flee":
            {
                SpatialVec3 origin = !string.IsNullOrWhiteSpace(sg.TargetBody) && Body(sg.TargetBody) is TacticalBody tb
                    ? WorldPosOf(tb)
                    : sg.Pos ?? pos;
                arrived = HorizontalDist(pos, origin) >= Math.Max(0.5, sg.Distance - 0.35);
                break;
            }
        }

        if (!arrived)
        {
            return;
        }

        if (sg.Kind == "go_and_face" && sg.Yaw is double gy)
        {
            // Mark CrowdNeedsPlace so the Engine crowd adopts the arrival yaw instead of overwriting it on the next readback.
            SetBodyWorldPose(body, pos.X, pos.Y, pos.Z, gy, fromCrowd: false);
        }

        NotifyScriptGoalArrived(body, sg, pos, atMs);
    }

    private void NotifyScriptGoalArrived(TacticalBody body, ScriptBodyGoal sg, SpatialVec3 pos, long? atMsOverride = null)
    {
        if (body.CrowdArrivedEmitted)
        {
            return;
        }

        body.CrowdArrivedEmitted = true;
        _context.Rules.Domains.Raise(
            TacticsHooks.BodyGoalArrived,
            _context,
            new BodyGoalArrivedRaised(Area.QualifiedId, body.Id, sg.Kind, sg.PointSet, pos.X, pos.Y, pos.Z, atMsOverride ?? NowMs));

        // Clear only if the event handler did not chain a brand-new goal onto this body.
        if (sg.ClearOnArrive && ReferenceEquals(body.ScriptGoal, sg))
        {
            body.ScriptGoal = null;
            body.DesiredCrowdGoal = null;
            body.DesiredSpeedScale = 1.0;
            body.CrowdFaceTargetId = null;
        }
    }

    private List<ulong> SyncCrowdNavAreas(ISpatialSession session, ContinuousCrowdCache cache, ContinuousAreaConfig areaCfg)
    {
        Dictionary<ulong, SpatialNavArea> desired = [];
        List<ulong> activeHazardIds = [];

        // 1. Dynamic script-authored navigation areas (set_nav_area).
        if (_state.NavAreas.TryGetValue(Area.QualifiedId, out SortedDictionary<string, SavedNavArea>? areaNavs))
        {
            foreach ((string name, SavedNavArea nav) in areaNavs)
            {
                ulong id = NavAreaId(name);
                SpatialNavAreaKind kind = nav.Kind switch
                {
                    "closed" => SpatialNavAreaKind.Closed,
                    "solid" => SpatialNavAreaKind.Solid,
                    _ => SpatialNavAreaKind.Dear,
                };
                // Tales clockwise yaw -> Engine CCW turn around +Y.
                double turnRad = -nav.Yaw * (Math.PI / 180.0);
                desired[id] = new SpatialNavArea(
                    id,
                    ToEngineVec(nav.Min),
                    ToEngineVec(nav.Max),
                    kind,
                    Math.Max(1u, nav.Cost),
                    turnRad);
            }
        }

        // 2. Active continuous hazard/fluid/blocked surfaces so hazard-avoiding walkers route around them.
        foreach (ContinuousSurfaceRule rule in areaCfg.Surfaces)
        {
            if (rule.Min is not SpatialVec3 sMin || rule.Max is not SpatialVec3 sMax)
            {
                continue;
            }

            if (!ContinuousWorldDomain.SurfaceMatches(_context.Runner, Area, rule))
            {
                continue;
            }

            bool isHazardOrBlocked = rule.Kind is "hazard" or "fluid"
                || !ContinuousWorldDomain.IsSurfacePassable(_context.Runner, Area, rule);
            if (!isHazardOrBlocked)
            {
                continue;
            }

            ulong hazId = HazardNavAreaId(rule.Id);
            activeHazardIds.Add(hazId);
            desired[hazId] = new SpatialNavArea(
                hazId,
                ToEngineVec(sMin),
                ToEngineVec(sMax),
                SpatialNavAreaKind.Closed);
        }

        List<SpatialNavArea> upserts = [];
        foreach ((ulong id, SpatialNavArea area) in desired)
        {
            if (!cache.NavAreas.TryGetValue(id, out SpatialNavArea prev) || prev != area)
            {
                upserts.Add(area);
                cache.NavAreas[id] = area;
            }
        }

        List<ulong> removed = [];
        foreach (ulong oldId in cache.NavAreas.Keys.ToList())
        {
            if (!desired.ContainsKey(oldId))
            {
                removed.Add(oldId);
                cache.NavAreas.Remove(oldId);
            }
        }

        if (upserts.Count > 0 || removed.Count > 0)
        {
            session.SetNavigationAreas(upserts, removed);
        }

        return activeHazardIds;
    }

    private void SyncCrowdPointSets(ISpatialSession session, ContinuousCrowdCache cache)
    {
        if (cache.SyncedNavOverlaysRevision == _state.NavOverlaysRevision && cache.PointSets.Count > 0)
        {
            return;
        }

        Dictionary<ulong, SpatialVec3[]> desired = [];

        foreach ((string setName, IReadOnlyList<SpatialVec3> pts) in Setup.NavPoints)
        {
            ulong setId = NavPointSetId(setName);
            desired[setId] = pts.Select(ToEngineVec).ToArray();
        }

        if (_state.NavPoints.TryGetValue(Area.QualifiedId, out SortedDictionary<string, List<SpatialVec3>>? runtimeSets))
        {
            foreach ((string setName, List<SpatialVec3> pts) in runtimeSets)
            {
                ulong setId = NavPointSetId(setName);
                if (pts.Count == 0)
                {
                    desired.Remove(setId);
                }
                else
                {
                    desired[setId] = pts.Select(ToEngineVec).ToArray();
                }
            }
        }

        foreach ((ulong setId, SpatialVec3[] pts) in desired)
        {
            if (!cache.PointSets.TryGetValue(setId, out SpatialVec3[]? prev) || !prev.AsSpan().SequenceEqual(pts))
            {
                session.SetCrowdPoints(setId, pts);
                cache.PointSets[setId] = pts;
            }
        }

        foreach (ulong oldId in cache.PointSets.Keys.ToList())
        {
            if (!desired.ContainsKey(oldId))
            {
                session.SetCrowdPoints(oldId, []);
                cache.PointSets.Remove(oldId);
            }
        }

        cache.SyncedNavOverlaysRevision = _state.NavOverlaysRevision;
    }

    private IReadOnlyList<SpatialVec3> ResolveNavPointsForArea(string? setName)
    {
        if (string.IsNullOrWhiteSpace(setName))
        {
            return [];
        }

        if (_state.NavPoints.TryGetValue(Area.QualifiedId, out SortedDictionary<string, List<SpatialVec3>>? runtimeSets)
            && runtimeSets.TryGetValue(setName, out List<SpatialVec3>? runtimePts))
        {
            return runtimePts;
        }

        return Setup.NavPoints.TryGetValue(setName, out IReadOnlyList<SpatialVec3>? authored)
            ? authored
            : [];
    }

    private static ulong[] ComputeIgnoredNavAreas(TacticalBody body, List<ulong> activeHazardIds)
    {
        List<ulong>? ids = null;
        if (!body.LastAvoidHazards && activeHazardIds.Count > 0)
        {
            ids = [.. activeHazardIds];
        }

        if (body.ScriptGoal?.IgnoreNavAreas is { Count: > 0 } ignored)
        {
            ids ??= [];
            foreach (string name in ignored)
            {
                ulong id = NavAreaId(name);
                if (!ids.Contains(id))
                {
                    ids.Add(id);
                }
            }
        }

        if (ids is null || ids.Count == 0)
        {
            return [];
        }

        ids.Sort();
        return [.. ids];
    }

    private static bool CrowdBodyConfigMatches(SpatialCrowdBody a, SpatialCrowdBody b) =>
        a.Mover == b.Mover
        && a.Leaps == b.Leaps
        && a.GridId == b.GridId
        && Math.Abs(a.Radius - b.Radius) < 1e-3f
        && Math.Abs(a.Length - b.Length) < 1e-3f
        && Math.Abs(a.Height - b.Height) < 1e-3f
        && Math.Abs(a.Speed - b.Speed) < 0.05f
        && Math.Abs(a.Weight - b.Weight) < 1e-3f
        && Math.Abs(a.Room - b.Room) < 1e-3f
        && Math.Abs(a.Narrows - b.Narrows) < 1e-3f
        && Math.Abs(a.Acceleration - b.Acceleration) < 0.1f;

    private static bool CrowdGoalMatches(SpatialCrowdGoal a, SpatialCrowdGoal b) =>
        a.Aim == b.Aim
        && a.Whom == b.Whom
        && a.Faces == b.Faces
        && a.AtFullSpeed == b.AtFullSpeed
        && Math.Abs(a.Distance - b.Distance) < 0.02f
        && Math.Abs(a.Right - b.Right) < 0.02f
        && Math.Abs(a.YawRadians - b.YawRadians) < 0.01
        && Math.Abs(a.Point.X - b.Point.X) < 0.03
        && Math.Abs(a.Point.Y - b.Point.Y) < 0.03
        && Math.Abs(a.Point.Z - b.Point.Z) < 0.03;

    private static double HorizontalDist(SpatialVec3 a, SpatialVec3 b) =>
        Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));
}
