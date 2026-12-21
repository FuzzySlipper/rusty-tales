using System.Numerics;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Continuous 3D tactics over <see cref="ISpatialWorld"/> / <see cref="ISpatialSession"/>:
/// world-unit ranges, elevation-tolerant cone/ray/sphere targeting, <c>CastSegment</c> LOS,
/// continuous 3D projectiles (<c>units_per_sec</c>), ground Engine <c>EvaluateNavigationStep</c>
/// + 3D flying steering, faction hostility matrices &amp; proximity provocation, searchable
/// defeated-body corpses, and deterministic seeded encounter spawning + multi-day area respawn.
/// </summary>
internal sealed partial class TacticalWorld
{
    public bool IsContinuous => ContinuousAreaConfig.IsContinuous(Area);

    internal SpatialVec3 WorldPosOf(TacticalBody body)
    {
        if (PlacementOf(body).Party && ContinuousWorldDomain.ActivePose(Campaign) is WorldPose cp)
        {
            return new SpatialVec3(cp.Point.X, cp.Point.Y, cp.Point.Z);
        }

        return body.HasWorldPose
            ? new SpatialVec3(body.WorldX!.Value, body.WorldY!.Value, body.WorldZ!.Value)
            : new SpatialVec3(body.X + 0.5, body.Y + 0.5, 0.0);
    }

    internal double YawOf(TacticalBody body) =>
        PlacementOf(body).Party && ContinuousWorldDomain.ActivePose(Campaign) is WorldPose cp
            ? cp.Yaw
            : (body.Yaw ?? ((int)body.Facing * 90.0));

    internal double PitchOf(TacticalBody body) =>
        PlacementOf(body).Party
            ? ContinuousWorldDomain.Find(Campaign.Domains)?.Pitch ?? 0.0
            : 0.0;

    internal double Distance3D(TacticalBody a, TacticalBody b)
    {
        SpatialVec3 pa = WorldPosOf(a);
        SpatialVec3 pb = WorldPosOf(b);
        double dx = pb.X - pa.X;
        double dy = pb.Y - pa.Y;
        double dz = pb.Z - pa.Z;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    internal WorldPoint EyePointOf(TacticalBody body)
    {
        SpatialVec3 p = WorldPosOf(body);
        double h = PlacementOf(body).Height;
        return new WorldPoint(Area.QualifiedId, p.X, p.Y, p.Z + (h * 0.78));
    }

    internal WorldPoint CenterPointOf(TacticalBody body)
    {
        SpatialVec3 p = WorldPosOf(body);
        double h = PlacementOf(body).Height;
        return new WorldPoint(Area.QualifiedId, p.X, p.Y, p.Z + (h * 0.5));
    }

    /// <summary>
    /// Faction hostility check supporting data-driven <c>tactics.factions</c> matrices and runtime provocation.
    /// Falls back to classic <c>fA != fB &amp;&amp; fA != "neutral" &amp;&amp; fB != "neutral"</c> when no matrix is declared.
    /// </summary>
    internal bool IsHostile(TacticalBody from, TacticalBody to)
    {
        if (from == to || IsBodyDown(from) || IsBodyDown(to))
        {
            return false;
        }

        string fa = PlacementOf(from).Faction;
        string fb = PlacementOf(to).Faction;
        if (string.Equals(fa, fb, StringComparison.Ordinal))
        {
            return false;
        }

        // Provoked individual bodies or provoked faction pairs are hostile to the other side.
        if (from.Provoked || to.Provoked)
        {
            if (IsPartyAllied(from) || IsPartyAllied(to))
            {
                return true;
            }
        }

        if (_state.ProvokedFactions.TryGetValue(Area.QualifiedId, out SortedSet<string>? provoked)
            && (provoked.Contains($"{fa}->{fb}") || provoked.Contains($"{fb}->{fa}")))
        {
            return true;
        }

        if (Setup.Factions.Count > 0)
        {
            bool aHatesB = Setup.Factions.TryGetValue(fa, out FactionRule? ruleA) && ruleA.HostileTo.Contains(fb);
            bool bHatesA = Setup.Factions.TryGetValue(fb, out FactionRule? ruleB) && ruleB.HostileTo.Contains(fa);
            return aHatesB || bHatesA;
        }

        return !string.Equals(fa, "neutral", StringComparison.Ordinal)
            && !string.Equals(fb, "neutral", StringComparison.Ordinal);
    }

    /// <summary>
    /// Marks <paramref name="struck"/> provoked against <paramref name="attacker"/> and wakes nearby
    /// same-faction or allied bodies within <c>aggro_radius</c> / <c>provocation_radius</c>.
    /// </summary>
    internal void ProvokeAround(TacticalBody struck, Actor? attacker)
    {
        if (attacker is null || attacker.Body == struck)
        {
            return;
        }

        BodyPlacement struckPlacement = PlacementOf(struck);
        if (struckPlacement.Party || struckPlacement.CompanionPartyIndex.HasValue)
        {
            return;
        }

        TacticalBody attackerBody = attacker.Body;
        string struckFaction = struckPlacement.Faction;
        string attackerFaction = PlacementOf(attackerBody).Faction;
        if (string.Equals(struckFaction, attackerFaction, StringComparison.Ordinal))
        {
            return;
        }

        struck.Provoked = true;
        if (struck.Mind is BehaviorMind struckMind)
        {
            struckMind.ReturningHome = false;
        }

        WakeBodyToward(struck, attackerBody);

        if (!IsHostile(struck, attackerBody))
        {
            if (!_state.ProvokedFactions.TryGetValue(Area.QualifiedId, out SortedSet<string>? set))
            {
                set = new SortedSet<string>(StringComparer.Ordinal);
                _state.ProvokedFactions[Area.QualifiedId] = set;
            }

            set.Add($"{attackerFaction}->{struckFaction}");
        }

        double radius = Math.Max(struckPlacement.AggroRadius, Setup.ProvocationRadius);
        if (radius <= 0)
        {
            return;
        }

        FactionRule? factionRule = Setup.Factions.GetValueOrDefault(struckFaction);
        foreach (TacticalBody ally in _bodies.Values)
        {
            if (ally == struck || ally == attackerBody)
            {
                continue;
            }

            BodyPlacement allyPlacement = PlacementOf(ally);
            if (allyPlacement.Party || allyPlacement.CompanionPartyIndex.HasValue)
            {
                continue;
            }

            bool sameOrAllied = string.Equals(allyPlacement.Faction, struckFaction, StringComparison.Ordinal)
                || (factionRule is not null && factionRule.Allies.Contains(allyPlacement.Faction));
            if (!sameOrAllied)
            {
                continue;
            }

            if (Distance3D(struck, ally) > radius)
            {
                continue;
            }

            bool newlyProvoked = !ally.Provoked;
            ally.Provoked = true;
            WakeBodyToward(ally, attackerBody);
            if (newlyProvoked)
            {
                _context.Emit(new BodyProvokedFact(Area.QualifiedId, ally.Id, allyPlacement.Name, allyPlacement.Faction, attackerBody.Id, NowMs));
            }
        }
    }

    private void WakeBodyToward(TacticalBody body, TacticalBody target)
    {
        if (BehaviorOf(body) is not TacticalBehavior behavior)
        {
            return;
        }

        BehaviorMind mind = body.Mind ??= new BehaviorMind { State = behavior.Start, SinceMs = NowMs, NextMs = NowMs };
        mind.Target = target.Id;
        mind.Seen = (target.X, target.Y);
        mind.SeenMs = NowMs;
        mind.Searched = false;
        mind.Heard = true;
        mind.HeardMs = NowMs;
    }

    /// <summary>3D line-of-sight check using Engine <c>ISpatialSession.CastSegment</c> via <see cref="ISpatialWorld.InSight"/>.</summary>
    internal (bool Seen, string? BlockedBy) SeesContinuous(TacticalBody from, TacticalBody to)
    {
        if (from == to)
        {
            return (true, null);
        }

        WorldPoint eye = EyePointOf(from);
        WorldPoint center = CenterPointOf(to);
        if (!_context.Runner.World.InSight(eye, center))
        {
            return (false, "wall");
        }

        return (true, null);
    }

    /// <summary>World-unit 3D target shape evaluation with elevation tolerance, sphere AoE, and <c>CastSegment</c> LOS.</summary>
    internal List<Reach> ReachesContinuous(Actor actor, TargetShape shape)
    {
        TacticalBody self = actor.Body;
        SpatialVec3 origin = WorldPosOf(self);
        double yawRad = YawOf(self) * (Math.PI / 180.0);
        // Tales clockwise yaw: 0° = -Y north, 90° = +X east.
        double fwdX = Math.Sin(yawRad);
        double fwdY = -Math.Cos(yawRad);
        double rightX = Math.Cos(yawRad);
        double rightY = Math.Sin(yawRad);

        List<(Reach Reach, double Dist3D, double AbsAngle)> hits = [];
        foreach (TacticalBody body in _bodies.Values)
        {
            if (body == self)
            {
                continue;
            }

            BodyPlacement placement = PlacementOf(body);
            if (shape.Foes && !IsHostile(self, body))
            {
                continue;
            }

            SpatialVec3 other = WorldPosOf(body);
            double dx = other.X - origin.X;
            double dy = other.Y - origin.Y;
            double dz = (other.Z + (placement.Height * 0.5)) - (origin.Z + (PlacementOf(self).Height * 0.5));
            double horizSq = (dx * dx) + (dy * dy);
            double horiz = Math.Sqrt(horizSq);
            double dist3D = Math.Sqrt(horizSq + (dz * dz));

            double ahead = (dx * fwdX) + (dy * fwdY);
            double side = (dx * rightX) + (dy * rightY);

            double maxReach = (shape.IsSphere && shape.Radius > 0 ? shape.Radius : shape.Range) + placement.Radius;
            if (dist3D > maxReach)
            {
                continue;
            }

            double angleDeg = horiz > 1e-5
                ? Math.Abs(Math.Atan2(side, ahead) * (180.0 / Math.PI))
                : 0.0;
            double elevDeg = Math.Abs(Math.Atan2(dz, Math.Max(1e-4, horiz)) * (180.0 / Math.PI));

            if (!shape.IsSphere)
            {
                if (ahead < -placement.Radius)
                {
                    continue;
                }

                if (elevDeg > shape.ElevationTolerance)
                {
                    continue;
                }

                bool inShape = shape.Shape switch
                {
                    "line" => Math.Abs(side) <= placement.Radius + 0.65,
                    "lane" or "area" => Math.Abs(side) <= Math.Max(shape.Lanes, 1) + placement.Radius,
                    "cone" => angleDeg <= shape.ConeAngle || horiz <= placement.Radius + 0.25,
                    _ => true,
                };
                if (!inShape)
                {
                    continue;
                }
            }

            (bool seen, string? blockedBy) = SeesContinuous(self, body);
            TargetCandidate candidate = new(
                body.Id,
                placement.Name,
                placement.Faction,
                body.X,
                body.Y,
                Math.Max(1, (int)Math.Round(Math.Max(0, ahead))),
                (int)Math.Round(side),
                Math.Max(1, (int)Math.Round(dist3D)));
            hits.Add((new Reach(body, candidate, seen, blockedBy), dist3D, angleDeg));
        }

        return hits
            .OrderBy(h => h.Dist3D)
            .ThenBy(h => h.AbsAngle)
            .ThenBy(h => h.Reach.Body.Id, StringComparer.Ordinal)
            .Select(h => h.Reach)
            .ToList();
    }

    internal double? ResolveUnitsPerSec(Definition actionDef, Actor actor, RunningAction running, TargetShape shape)
    {
        if (!shape.HasUnitsPerSec)
        {
            return null;
        }

        if (shape.UnitsPerSec is double literal)
        {
            return Math.Max(0.1, literal);
        }

        if (_context.Rules.TryExpression(actionDef, "$.target.units_per_sec", out CompiledExpression? expr))
        {
            Evaluator evaluator = new(_context.Rules, _context.Dice);
            Character? ch = actor.Member;
            Scope scope = _context.Runner.Operations.Scope(ch?.ToCreature(), null) with
            {
                Item = running.Item?.CurrentCopy,
                ActionCharge = _state.ActiveActionCharge,
                ActionHeldMs = _state.ActiveActionHeldMs,
            };
            double evaluated = (double)evaluator.Evaluate(expr!, scope).Number;
            return Math.Max(0.1, evaluated);
        }

        return null;
    }

    /// <summary>Looses a continuous 3D projectile travelling at <paramref name="speedUnitsPerSec"/>.</summary>
    internal void LooseContinuous(Definition source, Actor? by, TacticalBody self, TacticalBody target, TargetShape shape, double speedUnitsPerSec)
    {
        WorldPoint start = CenterPointOf(self);
        WorldPoint dest = CenterPointOf(target);
        double dx = dest.X - start.X;
        double dy = dest.Y - start.Y;
        double dz = dest.Z - start.Z;
        double len = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        if (len < 1e-5)
        {
            double yawRad = YawOf(self) * (Math.PI / 180.0);
            dx = Math.Sin(yawRad);
            dy = -Math.Cos(yawRad);
            dz = 0;
            len = 1.0;
        }

        dx /= len;
        dy /= len;
        dz /= len;

        double maxDist = Math.Max(shape.Range, len + 0.5);
        long estDurationMs = (long)Math.Ceiling((maxDist / Math.Max(0.1, speedUnitsPerSec)) * 1000.0);
        int equivCellMs = Math.Max(1, (int)Math.Round(1000.0 / Math.Max(0.1, speedUnitsPerSec)));

        Projectile shot = new()
        {
            Id = _state.NextProjectile++,
            Area = Area.QualifiedId,
            Body = by?.Body.Id,
            Actor = by?.Id,
            Source = source.QualifiedId,
            FromEvent = by is null,
            Aimed = target.Id,
            FromX = self.X,
            FromY = self.Y,
            Path = [],
            Walled = false,
            CellMs = equivCellMs,
            StartMs = NowMs,
            Continuous = true,
            PosX = start.X,
            PosY = start.Y,
            PosZ = start.Z,
            DirX = dx,
            DirY = dy,
            DirZ = dz,
            SpeedUnitsPerSec = speedUnitsPerSec,
            Gravity = shape.Gravity,
            VelX = dx * speedUnitsPerSec,
            VelY = dy * speedUnitsPerSec,
            VelZ = dz * speedUnitsPerSec,
            MaxDistance = maxDist,
            TraveledDistance = 0,
            SplashRadius = shape.Radius,
            FoesOnly = shape.Foes,
            LastStepMs = NowMs,
            Charge = _state.ActiveActionCharge,
            HeldMs = _state.ActiveActionHeldMs,
        };

        int endX = (int)Math.Floor(start.X + (dx * maxDist));
        int endY = (int)Math.Floor(start.Y + (dy * maxDist));
        _context.Emit(new ProjectileMotionFact(Area.QualifiedId, shot.Id, shot.Body, shot.Actor, shot.Source, self.X, self.Y, endX, endY, equivCellMs, shot.StartMs, estDurationMs));
        _state.Projectiles.Add(shot);
    }

    /// <summary>
    /// Fires a continuous 3D crosshair / free-fire / multi-pellet shot from <paramref name="actor"/>'s
    /// eye along (yaw, pitch), with optional <c>vertical_assist_deg</c> and deterministic per-pellet
    /// spread via <see cref="DiceRoller"/>.
    /// </summary>
    internal void StrikeContinuousCrosshair(Actor actor, TimedAction action, RunningAction running, TargetShape shape)
    {
        TacticalBody self = actor.Body;
        WorldPoint eye = EyePointOf(self);
        double baseYaw = YawOf(self);
        double basePitch = PitchOf(self);

        // If an explicit target body was aimed and mode is "auto" (e.g., spread shotgun in auto mode), orient toward it.
        if (!shape.IsCrosshair && running.Target is string aimedId && Body(aimedId) is TacticalBody aimedBody)
        {
            WorldPoint dest = CenterPointOf(aimedBody);
            double dx = dest.X - eye.X;
            double dy = dest.Y - eye.Y;
            double dz = dest.Z - eye.Z;
            double horiz = Math.Sqrt((dx * dx) + (dy * dy));
            if (horiz > 1e-5)
            {
                baseYaw = Math.Atan2(dx, -dy) * (180.0 / Math.PI);
                basePitch = Math.Atan2(dz, horiz) * (180.0 / Math.PI);
            }
        }

        // Classic FPS vertical auto-aim assist: snap pitch onto a shootable body along the yaw ray within ±vertical_assist_deg.
        if (shape.VerticalAssistDeg > 0)
        {
            if (FindVerticalAssistPitch(self, eye, baseYaw, basePitch, shape) is double assistedPitch)
            {
                basePitch = assistedPitch;
            }
        }

        double? projectileSpeed = ResolveUnitsPerSec(action.Definition, actor, running, shape)
            ?? (shape.CellMs is int cMs ? 1000.0 / Math.Max(1, cMs) : null);

        int pellets = Math.Max(1, shape.Pellets);
        bool anyBodyHit = false;
        bool anyWallHit = false;
        WorldPoint lastImpact = eye;

        for (int p = 0; p < pellets; p++)
        {
            if (Over || !_bodies.ContainsKey(self.Id))
            {
                break;
            }

            double yawOffset = shape.SpreadDeg > 0
                ? (((_context.Dice.Roll(1, 20001) - 10001) / 10000.0) * shape.SpreadDeg)
                : 0.0;
            double pitchOffset = shape.SpreadPitchDeg > 0
                ? (((_context.Dice.Roll(1, 20001) - 10001) / 10000.0) * shape.SpreadPitchDeg)
                : 0.0;

            double yaw = baseYaw + yawOffset;
            double pitch = Math.Clamp(basePitch + pitchOffset, -89.0, 89.0);
            (double dx, double dy, double dz) = DirectionFromYawPitch(yaw, pitch);

            if (projectileSpeed is double speed)
            {
                LooseContinuousRay(action.Definition, actor, self, eye, dx, dy, dz, shape, speed, running.Target);
                anyBodyHit = true; // Projectile handles its own wall/body/range resolution in flight.
                continue;
            }

            WorldPoint far = new(Area.QualifiedId, eye.X + (dx * shape.Range), eye.Y + (dy * shape.Range), eye.Z + (dz * shape.Range));
            SightLine trace = _context.Runner.World.Trace(eye, far);
            bool hitWall = trace.Blocked && trace.Points.Count > 0;
            WorldPoint wallEnd = hitWall ? trace.Points[^1] : far;

            TacticalBody? bestBody = null;
            double bestT = double.PositiveInfinity;
            WorldPoint impactPoint = wallEnd;

            foreach (TacticalBody candidate in _bodies.Values.ToList())
            {
                if (candidate == self || !Stops(candidate, "shots"))
                {
                    continue;
                }

                if (shape.Foes && !IsHostile(self, candidate))
                {
                    continue;
                }

                BodyPlacement placement = PlacementOf(candidate);
                SpatialVec3 basePos = WorldPosOf(candidate);
                if (SegmentHitsCylinder(eye, wallEnd, basePos, Math.Max(0.35, placement.Radius), placement.Height, out double t)
                    && t < bestT)
                {
                    bestT = t;
                    bestBody = candidate;
                    impactPoint = new WorldPoint(
                        Area.QualifiedId,
                        eye.X + ((wallEnd.X - eye.X) * t),
                        eye.Y + ((wallEnd.Y - eye.Y) * t),
                        eye.Z + ((wallEnd.Z - eye.Z) * t));
                }
            }

            if (bestBody is not null)
            {
                anyBodyHit = true;
                if (shape.Radius > 0)
                {
                    ApplySplashHit(impactPoint, shape.Radius, self.Id, action.Definition, actor, 0, foesOnly: shape.Foes);
                }
                else
                {
                    Hit(bestBody, action.Definition, actor, null, BlowFrom(actor, (self.X, self.Y)));
                }
            }
            else
            {
                if (hitWall)
                {
                    anyWallHit = true;
                }

                lastImpact = wallEnd;
            }
        }

        if (!anyBodyHit)
        {
            _context.Emit(new ActionMissedFact(
                Area.QualifiedId,
                actor.Body.Id,
                actor.Id,
                actor.Name,
                action.Id,
                action.Name,
                anyWallHit ? "wall" : "range",
                NowMs,
                lastImpact.X,
                lastImpact.Y,
                lastImpact.Z));
            if (anyWallHit)
            {
                _context.Raise(TacticsHooks.WorldHit, new WorldHitRaised(
                    Area.QualifiedId,
                    actor.Body.Id,
                    actor.Id,
                    action.Id,
                    lastImpact.X,
                    lastImpact.Y,
                    lastImpact.Z,
                    (int)Math.Floor(lastImpact.X),
                    (int)Math.Floor(lastImpact.Y),
                    "wall",
                    NowMs));
            }
        }
    }

    private double? FindVerticalAssistPitch(TacticalBody self, WorldPoint eye, double yawDeg, double pitchDeg, TargetShape shape)
    {
        double yawRad = yawDeg * (Math.PI / 180.0);
        double fwdX = Math.Sin(yawRad);
        double fwdY = -Math.Cos(yawRad);
        double rightX = Math.Cos(yawRad);
        double rightY = Math.Sin(yawRad);

        double bestDist = double.PositiveInfinity;
        double? bestPitch = null;
        foreach (TacticalBody candidate in _bodies.Values)
        {
            if (candidate == self || !Stops(candidate, "shots"))
            {
                continue;
            }

            if (shape.Foes && !IsHostile(self, candidate))
            {
                continue;
            }

            BodyPlacement placement = PlacementOf(candidate);
            WorldPoint center = CenterPointOf(candidate);
            double dx = center.X - eye.X;
            double dy = center.Y - eye.Y;
            double dz = center.Z - eye.Z;
            double ahead = (dx * fwdX) + (dy * fwdY);
            double side = (dx * rightX) + (dy * rightY);
            double horiz = Math.Sqrt((dx * dx) + (dy * dy));
            double dist3D = Math.Sqrt((horiz * horiz) + (dz * dz));
            if (ahead <= 0 || dist3D > shape.Range || Math.Abs(side) > Math.Max(0.35, placement.Radius) + 0.35)
            {
                continue;
            }

            double targetPitch = Math.Atan2(dz, Math.Max(1e-4, horiz)) * (180.0 / Math.PI);
            if (Math.Abs(targetPitch - pitchDeg) > shape.VerticalAssistDeg)
            {
                continue;
            }

            if (shape.Sight && _context.Runner.World.Trace(eye, center).Blocked)
            {
                continue;
            }

            if (dist3D < bestDist)
            {
                bestDist = dist3D;
                bestPitch = targetPitch;
            }
        }

        return bestPitch;
    }

    private void LooseContinuousRay(Definition source, Actor? by, TacticalBody self, WorldPoint start, double dx, double dy, double dz, TargetShape shape, double speedUnitsPerSec, string? aimed)
    {
        double maxDist = Math.Max(1.0, shape.Range);
        long estDurationMs = (long)Math.Ceiling((maxDist / Math.Max(0.1, speedUnitsPerSec)) * 1000.0);
        int equivCellMs = Math.Max(1, (int)Math.Round(1000.0 / Math.Max(0.1, speedUnitsPerSec)));

        Projectile shot = new()
        {
            Id = _state.NextProjectile++,
            Area = Area.QualifiedId,
            Body = by?.Body.Id,
            Actor = by?.Id,
            Source = source.QualifiedId,
            FromEvent = by is null,
            Aimed = aimed,
            FromX = self.X,
            FromY = self.Y,
            Path = [],
            Walled = false,
            CellMs = equivCellMs,
            StartMs = NowMs,
            Continuous = true,
            PosX = start.X,
            PosY = start.Y,
            PosZ = start.Z,
            DirX = dx,
            DirY = dy,
            DirZ = dz,
            SpeedUnitsPerSec = speedUnitsPerSec,
            Gravity = shape.Gravity,
            VelX = dx * speedUnitsPerSec,
            VelY = dy * speedUnitsPerSec,
            VelZ = dz * speedUnitsPerSec,
            MaxDistance = maxDist,
            TraveledDistance = 0,
            SplashRadius = shape.Radius,
            FoesOnly = shape.Foes,
            LastStepMs = NowMs,
            Charge = _state.ActiveActionCharge,
            HeldMs = _state.ActiveActionHeldMs,
        };

        int endX = (int)Math.Floor(start.X + (dx * maxDist));
        int endY = (int)Math.Floor(start.Y + (dy * maxDist));
        _context.Emit(new ProjectileMotionFact(Area.QualifiedId, shot.Id, shot.Body, shot.Actor, shot.Source, self.X, self.Y, endX, endY, equivCellMs, shot.StartMs, estDurationMs));
        _state.Projectiles.Add(shot);
    }

    private static (double Dx, double Dy, double Dz) DirectionFromYawPitch(double yawDeg, double pitchDeg)
    {
        double yawRad = yawDeg * (Math.PI / 180.0);
        double pitchRad = pitchDeg * (Math.PI / 180.0);
        double cosPitch = Math.Cos(pitchRad);
        return (Math.Sin(yawRad) * cosPitch, -Math.Cos(yawRad) * cosPitch, Math.Sin(pitchRad));
    }

    /// <summary>
    /// Executes a <c>blast</c> event with 3D <c>CastSegment</c> LOS occlusion, linear/flat distance falloff,
    /// armor-track absorption, and bounded FIFO chain detonation so adjacent explosive barrels detonate cleanly
    /// at most once without stack overflow.
    /// </summary>
    internal void ExecuteBlast(Definition evt)
    {
        SpatialVec3 origin;
        string? sourceBodyId = null;
        if (evt.Json.TryGetProperty("origin", out System.Text.Json.JsonElement originEl))
        {
            origin = new SpatialVec3(originEl[0].GetDouble(), originEl[1].GetDouble(), originEl[2].GetDouble());
        }
        else if (_state.LastWorldHitPos is SpatialVec3 worldHitPos)
        {
            origin = worldHitPos;
        }
        else if (_state.LastDefeatedPos is SpatialVec3 defeatedPos)
        {
            origin = defeatedPos;
            sourceBodyId = _state.LastDefeatedBodyId;
        }
        else if (_state.Struck is string struckId && Body(struckId) is TacticalBody struckBody)
        {
            WorldPoint c = CenterPointOf(struckBody);
            origin = new SpatialVec3(c.X, c.Y, c.Z);
            sourceBodyId = struckId;
        }
        else if (_bodies.Values.FirstOrDefault(b => PlacementOf(b).Party) is TacticalBody partyBody)
        {
            WorldPoint c = CenterPointOf(partyBody);
            origin = new SpatialVec3(c.X, c.Y, c.Z);
            sourceBodyId = partyBody.Id;
        }
        else
        {
            origin = new SpatialVec3(0, 0, 0);
        }

        if (sourceBodyId is not null && !_state.DetonatedBlastBodies.Add(sourceBodyId))
        {
            return;
        }

        _state.PendingBlasts.Enqueue((evt, origin, sourceBodyId));
        if (_state.RunningBlastQueue)
        {
            return;
        }

        _state.RunningBlastQueue = true;
        try
        {
            while (_state.PendingBlasts.Count > 0 && !Over)
            {
                (Definition currentEvt, SpatialVec3 currentOrigin, string? currentSourceId) = _state.PendingBlasts.Dequeue();
                ProcessSingleBlast(currentEvt, currentOrigin, currentSourceId);
                if (IsContinuous)
                {
                    _context.Raise(TacticsHooks.WorldHit, new WorldHitRaised(
                        Area.QualifiedId,
                        currentSourceId ?? "",
                        "",
                        currentEvt.QualifiedId,
                        currentOrigin.X,
                        currentOrigin.Y,
                        currentOrigin.Z,
                        (int)Math.Floor(currentOrigin.X),
                        (int)Math.Floor(currentOrigin.Y),
                        "blast",
                        NowMs));
                }
            }
        }
        finally
        {
            _state.PendingBlasts.Clear();
            _state.DetonatedBlastBodies.Clear();
            _state.RunningBlastQueue = false;
        }
    }

    private void ProcessSingleBlast(Definition evt, SpatialVec3 originVec, string? sourceBodyId)
    {
        double radius = Math.Max(0.01, evt.Json.GetProperty("radius").GetDouble());
        bool requireSight = !evt.Json.TryGetProperty("sight", out System.Text.Json.JsonElement sightEl) || sightEl.GetBoolean();
        bool hitsSelf = !evt.Json.TryGetProperty("hits_self", out System.Text.Json.JsonElement selfEl) || selfEl.GetBoolean();
        bool linearFalloff = !evt.Json.TryGetProperty("falloff", out System.Text.Json.JsonElement fallEl) || string.Equals(fallEl.GetString(), "linear", StringComparison.Ordinal);
        string? damageType = evt.Json.TryGetProperty("damage_type", out System.Text.Json.JsonElement dtEl) ? dtEl.GetString() : null;
        Definition track = evt.Json.TryGetProperty("track", out _)
            ? (Definition)_context.Definitions.Reference(evt, "$.track")
            : _context.PrimaryTrack;

        WorldPoint originPoint = new(Area.QualifiedId, originVec.X, originVec.Y, originVec.Z);
        List<(TacticalBody Body, double Distance)> targets = [];
        foreach (TacticalBody candidate in _bodies.Values.OrderBy(b => b.Id, StringComparer.Ordinal).ToList())
        {
            if (!hitsSelf && string.Equals(candidate.Id, sourceBodyId, StringComparison.Ordinal))
            {
                continue;
            }

            WorldPoint center = CenterPointOf(candidate);
            double dx = center.X - originPoint.X;
            double dy = center.Y - originPoint.Y;
            double dz = center.Z - originPoint.Z;
            double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            if (dist > radius)
            {
                continue;
            }

            if (requireSight && dist > 0.05 && _context.Runner.World.Trace(originPoint, center).Blocked)
            {
                continue;
            }

            targets.Add((candidate, dist));
        }

        _context.Emit(new BlastFact(Area.QualifiedId, originVec.X, originVec.Y, originVec.Z, radius, targets.Select(t => t.Body.Id).ToList(), NowMs));

        bool hasDamage = evt.Json.TryGetProperty("damage", out _);
        bool hasOps = evt.Json.TryGetProperty("operations", out _);
        Rules.Evaluator evaluator = new(_context.Rules, _context.Dice);

        foreach ((TacticalBody body, double dist) in targets)
        {
            if (Over || !_bodies.ContainsKey(body.Id))
            {
                continue;
            }

            BodyPlacement placement = PlacementOf(body);
            double scale = linearFalloff ? Math.Clamp(1.0 - (dist / radius), 0.0, 1.0) : 1.0;

            foreach (Actor hitActor in ActorsOf(body).Where(a => (a.Member is not null || a.Fighter is not null) && !Down(a)).ToList())
            {
                if (Over || !_bodies.ContainsKey(body.Id))
                {
                    break;
                }

                bool fell = false;
                decimal dealt = 0m;
                if (hasDamage && SelfOf(hitActor) is Rules.Creature creature)
                {
                    decimal raw = CampaignRunner.Located(evt, "$.damage", () =>
                        Math.Max(0m, evaluator.Evaluate(_context.Rules.Expression(evt, "$.damage"), _context.Runner.Operations.Scope(creature)).Number));
                    decimal scaled = linearFalloff ? decimal.Floor(raw * (decimal)scale) : raw;
                    if (damageType is not null && scaled > 0)
                    {
                        scaled = CampaignRunner.Located(evt, "$.damage", () => evaluator.AdjustDamage(creature, null, damageType, scaled));
                    }

                    if (scaled > 0)
                    {
                        Rules.TrackOperations.TrackDamageResult dmg = Rules.TrackOperations.DamageWithAbsorption(_context.Rules, evaluator, creature, track, scaled, damageType);
                        int memberIdx = hitActor.Member is not null ? Campaign.Party.IndexOf(hitActor.Member) + 1 : 0;
                        foreach ((Definition shieldTrack, decimal absorbed, decimal shieldRem) in dmg.Absorbed)
                        {
                            _context.Emit(new SceneDamageFact(memberIdx, hitActor.Name, shieldTrack, absorbed, shieldRem, damageType));
                        }

                        _context.Emit(new SceneDamageFact(memberIdx, hitActor.Name, track, dmg.PrimaryApplied, dmg.PrimaryRemaining, damageType));
                        dealt = dmg.PrimaryApplied;

                        if (hitActor.Member is Characters.Character ch)
                        {
                            SceneOperations.Sync(ch, creature);
                            fell = Campaign.Party.Contains(ch) && Combat.DefeatedRule.Holds(_context.Rules, ch);
                        }
                        else if (hitActor.Fighter is BodyMember bm)
                        {
                            Definition? combat = Combat.DefeatedRule.DefaultCombat(_context.Rules);
                            fell = combat is not null
                                ? CampaignRunner.Located(combat, "$.defeated", () => evaluator.Evaluate(_context.Rules.Expression(combat, "$.defeated"), creature, null).Boolean)
                                : dmg.PrimaryRemaining <= 0;
                            bm.Defeated = fell;
                        }
                    }
                }

                if (!fell && hasOps)
                {
                    if (hitActor.Member is Characters.Character ch)
                    {
                        fell = _context.RunOperations(evt, "$.operations", ch, null);
                    }
                    else if (hitActor.Fighter is BodyMember bm)
                    {
                        MemberPlacement named = placement.Members.First(entry => entry.Id == hitActor.Id);
                        fell = _context.RunOperations(evt, "$.operations", (Definition)named.Monster, bm);
                    }
                }

                if (fell)
                {
                    Fall(hitActor, null);
                }
                else if (dealt > 0 && !Over && _bodies.ContainsKey(body.Id))
                {
                    HandleMemberDamaged(body, placement, hitActor, null, dealt);
                }
            }
        }
    }

    /// <summary>Exact 3D segment vs upright bounding cylinder (<c>z in [basePos.Z, basePos.Z + height]</c>, radius <c>radius</c>).</summary>
    private static bool SegmentHitsCylinder(WorldPoint a, WorldPoint b, SpatialVec3 basePos, double radius, double height, out double hitT)
    {
        hitT = double.PositiveInfinity;
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double dz = b.Z - a.Z;
        double ox = a.X - basePos.X;
        double oy = a.Y - basePos.Y;
        double zMin = basePos.Z;
        double zMax = basePos.Z + Math.Max(0.2, height);

        double qa = (dx * dx) + (dy * dy);
        double qb = 2.0 * ((ox * dx) + (oy * dy));
        double qc = (ox * ox) + (oy * oy) - (radius * radius);

        double tEnter = 0.0;
        double tExit = 1.0;

        if (qa < 1e-10)
        {
            if (qc > 0)
            {
                return false;
            }
        }
        else
        {
            double disc = (qb * qb) - (4.0 * qa * qc);
            if (disc < 0)
            {
                return false;
            }

            double sqrtDisc = Math.Sqrt(disc);
            double t0 = (-qb - sqrtDisc) / (2.0 * qa);
            double t1 = (-qb + sqrtDisc) / (2.0 * qa);
            tEnter = Math.Max(tEnter, t0);
            tExit = Math.Min(tExit, t1);
            if (tEnter > tExit)
            {
                return false;
            }
        }

        // Clip [tEnter, tExit] against [zMin, zMax].
        if (Math.Abs(dz) < 1e-10)
        {
            if (a.Z < zMin || a.Z > zMax)
            {
                return false;
            }
        }
        else
        {
            double tz0 = (zMin - a.Z) / dz;
            double tz1 = (zMax - a.Z) / dz;
            if (tz0 > tz1)
            {
                (tz0, tz1) = (tz1, tz0);
            }

            tEnter = Math.Max(tEnter, tz0);
            tExit = Math.Min(tExit, tz1);
            if (tEnter > tExit)
            {
                return false;
            }
        }

        if (tExit < 0.0 || tEnter > 1.0)
        {
            return false;
        }

        hitT = Math.Clamp(tEnter, 0.0, 1.0);
        return true;
    }

    /// <summary>Advances all continuous 3D projectiles in this area to <paramref name="endMs"/> using Engine <c>CastSegment</c> and 3D ray-body collision.</summary>
    internal void FlyContinuous(long endMs)
    {
        List<Projectile> shots = _state.Projectiles
            .Where(s => s.Continuous && s.Area == Area.QualifiedId)
            .OrderBy(s => s.Id)
            .ToList();

        foreach (Projectile shot in shots)
        {
            if (Over || !_state.Projectiles.Contains(shot))
            {
                break;
            }

            long dtMs = endMs - shot.LastStepMs;
            if (dtMs <= 0)
            {
                continue;
            }

            double dt = dtMs / 1000.0;
            WorldPoint prev = new(Area.QualifiedId, shot.PosX, shot.PosY, shot.PosZ);
            WorldPoint next;
            if (shot.Gravity > 0)
            {
                double halfG = 0.5 * shot.Gravity * dt * dt;
                double nx = shot.PosX + (shot.VelX * dt);
                double ny = shot.PosY + (shot.VelY * dt);
                double nz = shot.PosZ + (shot.VelZ * dt) - halfG;
                shot.VelZ -= shot.Gravity * dt;
                next = new(Area.QualifiedId, nx, ny, nz);
            }
            else
            {
                double stepDist = Math.Min(shot.SpeedUnitsPerSec * dt, Math.Max(0.0, shot.MaxDistance - shot.TraveledDistance));
                next = new(Area.QualifiedId, shot.PosX + (shot.DirX * stepDist), shot.PosY + (shot.DirY * stepDist), shot.PosZ + (shot.DirZ * stepDist));
            }

            // 1. Check wall/floor collision along [prev -> next] via Engine CastSegment.
            SightLine trace = _context.Runner.World.Trace(prev, next);
            bool hitWall = trace.Blocked && trace.Points.Count > 0;
            WorldPoint endPoint = hitWall ? trace.Points[^1] : next;
            double segLen = Math.Sqrt(
                ((endPoint.X - prev.X) * (endPoint.X - prev.X))
                + ((endPoint.Y - prev.Y) * (endPoint.Y - prev.Y))
                + ((endPoint.Z - prev.Z) * (endPoint.Z - prev.Z)));

            // 2. Check closest non-shooter body intersected along segment [prev -> endPoint].
            TacticalBody? shooterBody = shot.Body is string sbId ? Body(sbId) : null;
            TacticalBody? struck = null;
            double bestT = double.PositiveInfinity;
            WorldPoint impactPoint = endPoint;

            foreach (TacticalBody candidate in _bodies.Values)
            {
                if (candidate.Id == shot.Body || !Stops(candidate, "shots"))
                {
                    continue;
                }

                if (shot.FoesOnly && shooterBody is not null && !IsHostile(shooterBody, candidate))
                {
                    continue;
                }

                BodyPlacement placement = PlacementOf(candidate);
                WorldPoint center = CenterPointOf(candidate);
                double hitRadius = Math.Max(0.35, placement.Radius + 0.25);

                if (SegmentHitsSphere(prev, endPoint, center, hitRadius, out double t))
                {
                    if (t < bestT || (Math.Abs(t - bestT) < 1e-5 && candidate.Id == shot.Aimed))
                    {
                        bestT = t;
                        struck = candidate;
                        impactPoint = new WorldPoint(
                            Area.QualifiedId,
                            prev.X + ((endPoint.X - prev.X) * t),
                            prev.Y + ((endPoint.Y - prev.Y) * t),
                            prev.Z + ((endPoint.Z - prev.Z) * t));
                    }
                }
            }

            if (struck is not null)
            {
                _state.Projectiles.Remove(shot);
                _state.NowMs = endMs;
                Definition source = (Definition)_context.Definitions.Find(shot.FromEvent ? "event" : TacticsActionTypes.TimedAction.Name, shot.Source)!;
                Actor? by = shot.Body is string bId && Body(bId) is TacticalBody shooter
                    ? ActorsOf(shooter).FirstOrDefault(a => a.Id == shot.Actor)
                    : null;

                WithActionCharge(shot.Charge, shot.HeldMs, () =>
                {
                    if (shot.SplashRadius > 0)
                    {
                        ApplySplashHit(impactPoint, shot.SplashRadius, shot.Body, source, by, shot.Id, foesOnly: shot.FoesOnly);
                    }
                    else
                    {
                        Hit(struck, source, by, shot.Id, BlowFrom(by, (shot.FromX, shot.FromY)));
                    }
                });

                continue;
            }

            shot.PosX = endPoint.X;
            shot.PosY = endPoint.Y;
            shot.PosZ = endPoint.Z;
            shot.TraveledDistance += segLen;
            shot.LastStepMs = endMs;

            if (hitWall || shot.TraveledDistance >= shot.MaxDistance - 1e-4)
            {
                _state.Projectiles.Remove(shot);
                _state.NowMs = endMs;
                Definition? sourceDef = _context.Definitions.Find(shot.FromEvent ? "event" : TacticsActionTypes.TimedAction.Name, shot.Source) as Definition;
                if (hitWall && shot.SplashRadius > 0 && sourceDef is not null)
                {
                    Actor? by = shot.Body is string bId && Body(bId) is TacticalBody shooter
                        ? ActorsOf(shooter).FirstOrDefault(a => a.Id == shot.Actor)
                        : null;
                    int splashHits = 0;
                    WithActionCharge(shot.Charge, shot.HeldMs, () => splashHits = ApplySplashHit(endPoint, shot.SplashRadius, shot.Body, sourceDef, by, shot.Id, foesOnly: shot.FoesOnly));
                    if (splashHits == 0)
                    {
                        _context.Emit(new ProjectileStoppedFact(
                            Area.QualifiedId,
                            shot.Id,
                            (int)Math.Floor(endPoint.X),
                            (int)Math.Floor(endPoint.Y),
                            "wall",
                            endMs,
                            shot.Source,
                            endPoint.X,
                            endPoint.Y,
                            endPoint.Z));
                    }
                }
                else
                {
                    _context.Emit(new ProjectileStoppedFact(
                        Area.QualifiedId,
                        shot.Id,
                        (int)Math.Floor(endPoint.X),
                        (int)Math.Floor(endPoint.Y),
                        hitWall ? "wall" : "range",
                        endMs,
                        shot.Source,
                        endPoint.X,
                        endPoint.Y,
                        endPoint.Z));
                }

                if (hitWall)
                {
                    _context.Raise(TacticsHooks.WorldHit, new WorldHitRaised(
                        Area.QualifiedId,
                        shot.Body ?? "",
                        shot.Actor ?? "",
                        shot.Source,
                        endPoint.X,
                        endPoint.Y,
                        endPoint.Z,
                        (int)Math.Floor(endPoint.X),
                        (int)Math.Floor(endPoint.Y),
                        "wall",
                        endMs));
                }

                if (hitWall && sourceDef is not null && !shot.FromEvent)
                {
                    HandleContinuousWorldHit(sourceDef, shot, endPoint);
                }
            }
        }
    }

    private void HandleContinuousWorldHit(Definition sourceDef, Projectile shot, WorldPoint impactPoint)
    {
        if (TargetShape.Of(sourceDef) is not TargetShape shape)
        {
            return;
        }

        if (shape.HasDropItem && _context.Rules.References.TryGetValue((sourceDef, "$.target.drop_item"), out Definition? dropItemDef))
        {
            bool breaks = shape.DropBreakChance >= 1.0
                || (shape.DropBreakChance > 0.0 && _context.Dice.Roll(1, 10000) <= (int)Math.Round(shape.DropBreakChance * 10000.0));
            if (!breaks)
            {
                _context.Campaign.FloorItems.Add(new FloorItem
                {
                    Area = Area,
                    X = (int)Math.Floor(impactPoint.X),
                    Y = (int)Math.Floor(impactPoint.Y),
                    Copy = ItemCopy.Default(dropItemDef),
                    Count = 1,
                });
            }
        }

        if (shape.HasOnWorldHit && _context.Rules.References.TryGetValue((sourceDef, "$.target.on_world_hit"), out Definition? worldHitEvent))
        {
            SpatialVec3? prev = _state.LastWorldHitPos;
            _state.LastWorldHitPos = new SpatialVec3(impactPoint.X, impactPoint.Y, impactPoint.Z);
            try
            {
                WithActionCharge(shot.Charge, shot.HeldMs, () => _context.RunEvent(worldHitEvent.QualifiedId));
            }
            finally
            {
                _state.LastWorldHitPos = prev;
            }
        }
    }

    private int ApplySplashHit(WorldPoint center, double radius, string? shooterBodyId, Definition source, Actor? by, long projectileId, bool foesOnly = false)
    {
        TacticalBody? shooterBody = shooterBodyId is not null ? Body(shooterBodyId) : null;
        List<TacticalBody> victims = _bodies.Values
            .Where(b => b.Id != shooterBodyId)
            .Where(b => !foesOnly || shooterBody is null || IsHostile(shooterBody, b))
            .Where(b =>
            {
                WorldPoint bc = CenterPointOf(b);
                double dx = bc.X - center.X;
                double dy = bc.Y - center.Y;
                double dz = bc.Z - center.Z;
                double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                return dist <= radius + PlacementOf(b).Radius;
            })
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .ToList();

        int hits = 0;
        foreach (TacticalBody victim in victims)
        {
            if (Over || !_bodies.ContainsKey(victim.Id))
            {
                break;
            }

            HitArea(victim, source, by);
            hits++;
        }

        return hits;
    }

    private static bool SegmentHitsSphere(WorldPoint a, WorldPoint b, WorldPoint center, double radius, out double tHit)
    {
        tHit = 0;
        double vx = b.X - a.X, vy = b.Y - a.Y, vz = b.Z - a.Z;
        double wx = center.X - a.X, wy = center.Y - a.Y, wz = center.Z - a.Z;
        double vLenSq = (vx * vx) + (vy * vy) + (vz * vz);
        double t = vLenSq > 1e-10 ? Math.Clamp(((wx * vx) + (wy * vy) + (wz * vz)) / vLenSq, 0.0, 1.0) : 0.0;
        double cx = a.X + (vx * t) - center.X;
        double cy = a.Y + (vy * t) - center.Y;
        double cz = a.Z + (vz * t) - center.Z;
        if ((cx * cx) + (cy * cy) + (cz * cz) <= radius * radius)
        {
            tHit = t;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Steps a continuous 3D body using Engine <c>EvaluateNavigationStep</c> (ground) or
    /// 3D flying steering (<c>Flying = true</c>) over <c>ISpatialSession.ProposeCharacterStep</c>
    /// (with a deterministic ground-clamped fallback when running headless without a spatial backend).
    /// Returns true when the body actually advanced at least 0.02 world units.
    /// </summary>
    internal bool StepContinuousBody(
        TacticalBody body,
        WorldPoint targetPoint,
        bool toward,
        double stepSeconds,
        double speedScale = 1.0,
        bool avoidHazards = false)
    {
        if (stepSeconds <= 0)
        {
            return false;
        }

        BodyPlacement placement = PlacementOf(body);
        ContinuousAreaConfig areaCfg = _context.Runner.Continuous.ConfigOf(Area);
        SpatialVec3 fromPos = WorldPosOf(body);
        double speed = placement.EffectiveMoveSpeed * Math.Max(0.01, speedScale);
        if (toward)
        {
            double directDist = Math.Sqrt(
                ((targetPoint.X - fromPos.X) * (targetPoint.X - fromPos.X))
                + ((targetPoint.Y - fromPos.Y) * (targetPoint.Y - fromPos.Y)));
            if (directDist < 1e-4)
            {
                return false;
            }

            // Clamp speed to exact arrival distance so fast bodies never overshoot and oscillate past their goal (#11878).
            speed = Math.Min(speed, directDist / stepSeconds);
        }

        if (_context.Runner.SpatialBackend is null)
        {
            double fdx = targetPoint.X - fromPos.X;
            double fdy = targetPoint.Y - fromPos.Y;
            double fdist = Math.Sqrt((fdx * fdx) + (fdy * fdy));
            if (fdist < 1e-4)
            {
                return false;
            }

            double dirSign = toward ? 1.0 : -1.0;
            double travel = Math.Min(fdist, speed * stepSeconds);
            double nx = Math.Clamp(fromPos.X + (fdx / fdist * travel * dirSign), areaCfg.BoundsMin.X, areaCfg.BoundsMax.X);
            double ny = Math.Clamp(fromPos.Y + (fdy / fdist * travel * dirSign), areaCfg.BoundsMin.Y, areaCfg.BoundsMax.Y);
            double nz = placement.Flying
                ? Math.Clamp(fromPos.Z, areaCfg.BoundsMin.Z, areaCfg.BoundsMax.Z)
                : Math.Clamp(_context.Runner.Grid.GroundAt(Area, nx, ny), areaCfg.BoundsMin.Z, areaCfg.BoundsMax.Z);

            if (avoidHazards && IsHazardousOrFluidSurface(areaCfg, nx, ny, nz))
            {
                return false;
            }

            double fallbackYaw = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(fdx * dirSign, -(fdy * dirSign)) * (180.0 / Math.PI));
            SetBodyWorldPose(body, nx, ny, nz, fallbackYaw);
            CommitContinuousBodyMovement(body, fromPos, nx, ny, nz);
            double movedSq = ((nx - fromPos.X) * (nx - fromPos.X)) + ((ny - fromPos.Y) * (ny - fromPos.Y));
            return movedSq >= 0.0004;
        }

        ISpatialSession session = _context.Runner.Continuous.SyncPlaceCollision(Area, out IReadOnlyList<SpatialMovingMesh> movingMeshes);
        SpatialVec3 steerGoal = new(targetPoint.X, targetPoint.Y, targetPoint.Z);

        // Ground monsters query Engine collision-derived navigation for obstacle-avoiding waypoints.
        if (!placement.Flying && toward && _context.Runner.Continuous.EnsureNavigation(Area))
        {
            SpatialVec3 fromEngineGround = new(fromPos.X, fromPos.Z, fromPos.Y);
            SpatialVec3 goalEngineGround = new(targetPoint.X, targetPoint.Z, targetPoint.Y);
            SpatialNavStep nav = session.EvaluateNavigationStep(fromEngineGround, goalEngineGround, steeringStep: 1.0, steeringBudget: 256);
            if (nav.Reached)
            {
                // Engine (X, Y up, Z south) -> Tales (X, Y=Z, Z=Y)
                steerGoal = new SpatialVec3(nav.NextWaypoint.X, nav.NextWaypoint.Z, nav.NextWaypoint.Y);
            }
        }

        double dx = steerGoal.X - fromPos.X;
        double dy = steerGoal.Y - fromPos.Y;
        double horiz = Math.Sqrt((dx * dx) + (dy * dy));
        double yawDeg = horiz > 1e-4
            ? ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI))
            : YawOf(body);
        double headingRad = yawDeg * (Math.PI / 180.0);

        double vertical = 0.0;
        if (placement.Flying)
        {
            // Keep flying creatures hovering around target chest/hover elevation.
            double desiredZ = toward ? Math.Max(targetPoint.Z + 1.2, areaCfg.BoundsMin.Z + 0.5) : fromPos.Z + 1.0;
            vertical = Math.Clamp((desiredZ - fromPos.Z) / 1.5, -1.0, 1.0);
        }

        double bodyHalfHeight = placement.Height * 0.5;
        SpatialSessionOptions opts = areaCfg.ToSessionOptions() with
        {
            Radius = (float)placement.Radius,
            Height = (float)placement.Height,
            WalkSpeed = (float)speed,
            StrafeSpeed = (float)speed,
            MaxSpeed = (float)(speed * 1.25),
        };

        SpatialVec3 bodyCenter = new(fromPos.X, fromPos.Z + bodyHalfHeight, fromPos.Y);
        SpatialStepCommand cmd = new(
            Forward: toward ? 1.0 : -1.0,
            Strafe: 0.0,
            HeadingYawRadians: headingRad,
            Vertical: vertical,
            JumpPressed: false,
            JumpHeld: false,
            Crouch: false,
            Flying: placement.Flying,
            FlightSpeed: speed,
            FlightAcceleration: speed * 4.0,
            FlightDrag: 6.0,
            StepSeconds: stepSeconds,
            SpeedScale: 1.0,
            JumpScale: 1.0,
            Sequence: ++body.NavSequence,
            MovingMeshes: movingMeshes);

        SpatialStepResult result = session.ProposeCharacterStep(bodyCenter, body.NavContinuation, cmd, opts);
        WorldPoint after = ContinuousWorld.FromEngineBodyCenter(Area.QualifiedId, result.PositionAfter, bodyHalfHeight);
        double clampedX = Math.Clamp(after.X, areaCfg.BoundsMin.X, areaCfg.BoundsMax.X);
        double clampedY = Math.Clamp(after.Y, areaCfg.BoundsMin.Y, areaCfg.BoundsMax.Y);
        double clampedZ = Math.Clamp(after.Z, areaCfg.BoundsMin.Z, areaCfg.BoundsMax.Z);

        if (avoidHazards && IsHazardousOrFluidSurface(areaCfg, clampedX, clampedY, clampedZ, result.SurfaceId))
        {
            return false;
        }

        SetBodyWorldPose(body, clampedX, clampedY, clampedZ, yawDeg);
        body.NavContinuation = result.Continuation;
        CommitContinuousBodyMovement(body, fromPos, clampedX, clampedY, clampedZ);
        double stepMovedSq = ((clampedX - fromPos.X) * (clampedX - fromPos.X)) + ((clampedY - fromPos.Y) * (clampedY - fromPos.Y));
        return stepMovedSq >= 0.0004;
    }

    private void CommitContinuousBodyMovement(TacticalBody body, SpatialVec3 fromPos, double toX, double toY, double toZ)
    {
        double dx = toX - fromPos.X;
        double dy = toY - fromPos.Y;
        double dz = toZ - fromPos.Z;
        double distance = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        if (distance < 1e-4)
        {
            return;
        }

        List<(int X, int Y)> crossed = GridExploration.TraceCrossedCellsWithT(fromPos.X, fromPos.Y, toX, toY)
            .Select(cell => (cell.X, cell.Y))
            .ToList();
        GridExploration.CommitNpcMovement(
            _context.Runner,
            $"body:{body.Id}",
            Area,
            new WorldPoint(Area.QualifiedId, fromPos.X, fromPos.Y, fromPos.Z),
            new WorldPoint(Area.QualifiedId, toX, toY, toZ),
            crossed,
            distance,
            continuous: true,
            _context.Dice,
            _context.FactSink);
    }

    private void SetBodyWorldPose(TacticalBody body, double x, double y, double z, double yaw)
    {
        double normYaw = ContinuousAreaConfig.NormalizeYaw(yaw);
        bool changed = !body.HasWorldPose
            || Math.Abs(body.WorldX!.Value - x) > 1e-5
            || Math.Abs(body.WorldY!.Value - y) > 1e-5
            || Math.Abs(body.WorldZ!.Value - z) > 1e-5
            || Math.Abs(ContinuousAreaConfig.NormalizeYaw(normYaw - (body.Yaw ?? 0.0))) > 0.05;
        body.SetWorldPose(x, y, z, normYaw);
        if (changed)
        {
            _state.VisualVersion++;
        }
    }

    private bool IsHazardousOrFluidSurface(ContinuousAreaConfig areaCfg, double x, double y, double z, string? hitSurfaceId = null)
    {
        if (areaCfg.ClassifySurface(x, y, z, hitSurfaceId) is ContinuousSurfaceRule rule
            && (string.Equals(rule.Kind, "fluid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rule.Kind, "hazard", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    /// <summary>Faces a continuous 3D monster body toward <paramref name="targetPoint"/>.</summary>
    internal void FaceContinuous(TacticalBody body, WorldPoint targetPoint)
    {
        SpatialVec3 from = WorldPosOf(body);
        double dx = targetPoint.X - from.X;
        double dy = targetPoint.Y - from.Y;
        if ((dx * dx) + (dy * dy) > 1e-6)
        {
            double yaw = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
            SetBodyWorldPose(body, from.X, from.Y, from.Z, yaw);
        }
    }

    /// <summary>Executes one continuous 3D AI behavior state tick (ground Engine navigation or 3D flying steering + actions).</summary>
    internal void DoContinuous(TacticalBody body, TacticalBehavior behavior, BehaviorState state, BehaviorMind mind, TacticalBody? target, (int X, int Y)? goalCell)
    {
        WorldPoint? goalPoint = target is not null
            ? new WorldPoint(Area.QualifiedId, WorldPosOf(target).X, WorldPosOf(target).Y, WorldPosOf(target).Z)
            : goalCell is (int gx, int gy)
                ? new WorldPoint(Area.QualifiedId, gx + 0.5, gy + 0.5, WorldPosOf(body).Z)
                : null;

        if (Acting(body))
        {
            if (state.Do is "chase" or "retreat" or "hold_range" or "follow_party")
            {
                TryAct(body, state, target);
            }

            return;
        }

        double stepSeconds = Math.Max(0.05, behavior.ThinkMs / 1000.0);
        BodyPlacement placement = PlacementOf(body);
        double meleeStop = Math.Max(1.4, placement.Radius + (target is not null ? PlacementOf(target).Radius : 0.5) + 0.4);

        switch (state.Do)
        {
            case "wander":
                DoContinuousWander(body, placement, state, mind, stepSeconds);
                break;
            case "patrol":
                DoContinuousPatrol(body, placement, state, mind, stepSeconds);
                break;
            case "alert":
                if (goalPoint is WorldPoint ap) FaceContinuous(body, ap);
                break;
            case "chase":
                if (goalPoint is not WorldPoint cp) break;
                FaceContinuous(body, cp);
                if (TryAct(body, state, target)) break;
                double chaseDist = target is not null
                    ? Distance3D(body, target)
                    : Math.Sqrt(Math.Pow(cp.X - WorldPosOf(body).X, 2) + Math.Pow(cp.Y - WorldPosOf(body).Y, 2));
                if (chaseDist > meleeStop)
                {
                    StepContinuousBody(body, cp, toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale);
                }

                break;
            case "search":
                if (goalPoint is WorldPoint sp && !mind.Searched)
                {
                    double searchDist = Math.Sqrt(Math.Pow(sp.X - WorldPosOf(body).X, 2) + Math.Pow(sp.Y - WorldPosOf(body).Y, 2));
                    if (searchDist > 1.0)
                    {
                        StepContinuousBody(body, sp, toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale);
                    }
                    else
                    {
                        mind.Searched = true;
                    }
                }

                break;
            case "retreat":
                if (goalPoint is not WorldPoint rp) break;
                double retDist = target is not null ? Distance3D(body, target) : 0;
                if (retDist < state.Distance)
                {
                    StepContinuousBody(body, rp, toward: false, stepSeconds: stepSeconds, speedScale: state.SpeedScale);
                }
                else
                {
                    FaceContinuous(body, rp);
                    TryAct(body, state, target);
                }

                break;
            case "hold_range":
                if (goalPoint is not WorldPoint hp) break;
                double holdDist = target is not null ? Distance3D(body, target) : 0;
                FaceContinuous(body, hp);
                if (holdDist < state.Min)
                {
                    StepContinuousBody(body, hp, toward: false, stepSeconds: stepSeconds, speedScale: state.SpeedScale);
                }
                else if (holdDist > state.Max)
                {
                    StepContinuousBody(body, hp, toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale);
                }
                else
                {
                    TryAct(body, state, target);
                }

                break;
            case "return_home":
                DoContinuousReturnHome(body, placement, behavior, state, mind);
                break;
            case "follow_party":
                DoContinuousFollowParty(body, placement, state, target, stepSeconds);
                break;
        }
    }

    private static readonly BehaviorState DefaultCompanionState = new(
        Name: "follow",
        Do: "follow_party",
        Act: null,
        Min: 2,
        Max: 6,
        Distance: 3,
        To: [],
        SpeedScale: 1.0,
        SlotOffset: null,
        FollowMin: 0.6,
        CatchupDist: 3.5,
        MaxLeash: 14.0,
        Separation: 0.75);

    /// <summary>Built-in default fireteam AI for party-backed companions when no explicit <c>default_behavior</c> is authored.</summary>
    private void ThinkDefaultCompanion(TacticalBody body)
    {
        BehaviorMind mind = body.Mind ??= new BehaviorMind { State = "follow", SinceMs = NowMs, NextMs = NowMs };
        if (NowMs < mind.NextMs)
        {
            return;
        }

        mind.NextMs = NowMs + 200;
        SpatialVec3 selfPos = WorldPosOf(body);
        List<(BehaviorFoe Foe, double Dist)> found = [];
        foreach (TacticalBody other in _bodies.Values)
        {
            if (!IsHostile(body, other))
            {
                continue;
            }

            SpatialVec3 otherPos = WorldPosOf(other);
            double dist = Math.Sqrt(Math.Pow(otherPos.X - selfPos.X, 2) + Math.Pow(otherPos.Y - selfPos.Y, 2) + Math.Pow(otherPos.Z - selfPos.Z, 2));
            if (dist <= 14.0 && SeesContinuous(body, other).Seen)
            {
                BodyPlacement op = PlacementOf(other);
                found.Add((new BehaviorFoe(other.Id, op.Name, op.Faction, other.X, other.Y, Math.Max(0, (int)Math.Round(dist))), dist));
            }
        }

        List<BehaviorFoe> foes = found.OrderBy(f => f.Dist).ThenBy(f => f.Foe.Body, StringComparer.Ordinal).Select(f => f.Foe).ToList();
        PrioritizeSquadFocus(body, foes);
        TacticalBody? target = null;
        if (foes.Count > 0)
        {
            BehaviorFoe pick = foes[0];
            mind.Target = pick.Body;
            mind.Seen = (pick.X, pick.Y);
            mind.SeenMs = NowMs;
            target = Body(pick.Body);
        }

        DoContinuousFollowParty(body, PlacementOf(body), DefaultCompanionState, target, stepSeconds: 0.2);
    }

    private void UpdateFormationHeading(SpatialVec3 leaderPos, double leaderYaw)
    {
        if (!_state.FormationYaw.HasValue)
        {
            _state.FormationYaw = ContinuousAreaConfig.NormalizeYaw(leaderYaw);
            _state.FormationAnchor = (leaderPos.X, leaderPos.Y);
            return;
        }

        if (_state.FormationAnchor is not (double ax, double ay))
        {
            _state.FormationAnchor = (leaderPos.X, leaderPos.Y);
            return;
        }

        // Hysteresis deadzone: only rotate the fireteam's trailing formation heading once the leader
        // actually moves >= 0.45u, so spinning the mouse or turning around in place lets the player
        // look directly at their squad behind them instead of orbiting in lockstep.
        double dx = leaderPos.X - ax;
        double dy = leaderPos.Y - ay;
        double moved = Math.Sqrt((dx * dx) + (dy * dy));
        if (moved < 0.45)
        {
            return;
        }

        double currentYaw = _state.FormationYaw.Value;
        double delta = ((leaderYaw - currentYaw + 540.0) % 360.0) - 180.0;
        double blend = Math.Clamp(moved / 1.5, 0.35, 1.0);
        _state.FormationYaw = ContinuousAreaConfig.NormalizeYaw(currentYaw + (delta * blend));
        _state.FormationAnchor = (leaderPos.X, leaderPos.Y);
    }

    private void DoContinuousFollowParty(
        TacticalBody body,
        BodyPlacement placement,
        BehaviorState state,
        TacticalBody? target,
        double stepSeconds)
    {
        if (Setup.Party is not BodyPlacement partyPlacement || Body(partyPlacement.Id) is not TacticalBody leader)
        {
            return;
        }

        SpatialVec3 leaderPos = WorldPosOf(leader);
        double leaderYaw = YawOf(leader);
        UpdateFormationHeading(leaderPos, leaderYaw);
        double formYaw = _state.FormationYaw ?? leaderYaw;

        SpatialVec3 selfPos = WorldPosOf(body);
        double dxLeader = leaderPos.X - selfPos.X;
        double dyLeader = leaderPos.Y - selfPos.Y;
        double distToLeader = Math.Sqrt((dxLeader * dxLeader) + (dyLeader * dyLeader));

        string stance = _state.SquadStance;

        // 1. Opportunistic attack on visible hostile target.
        bool acted = false;
        if (target is not null && !IsBodyDown(target))
        {
            SpatialVec3 tPos = WorldPosOf(target);
            FaceContinuous(body, new WorldPoint(Area.QualifiedId, tPos.X, tPos.Y, tPos.Z));
            acted = TryAct(body, state, target);
        }

        // 2. Hold stance: stay put and cover sightlines (never relocate or leash-warp).
        if (string.Equals(stance, "hold", StringComparison.Ordinal))
        {
            if (target is null)
            {
                SetBodyWorldPose(body, selfPos.X, selfPos.Y, selfPos.Z, formYaw);
            }

            return;
        }

        // 3. Max-leash regrouping when stuck far behind a closed door or geometry.
        double rad = formYaw * (Math.PI / 180.0);
        double fwdX = Math.Sin(rad);
        double fwdY = -Math.Cos(rad);
        double rightX = Math.Cos(rad);
        double rightY = Math.Sin(rad);
        (double lateral, double back) = state.SlotOffset ?? placement.CompanionSlot ?? (0.0, 1.8);
        double slotX = leaderPos.X + (rightX * lateral) - (fwdX * back);
        double slotY = leaderPos.Y + (rightY * lateral) - (fwdY * back);

        if (state.MaxLeash > 0 && distToLeader > state.MaxLeash)
        {
            List<SpatialVec3> occupied = [leaderPos];
            foreach ((string otherId, TacticalBody otherBody) in _bodies)
            {
                if (otherBody != body && TacticsArea.TryParseCompanionBodyId(otherId, out _))
                {
                    occupied.Add(WorldPosOf(otherBody));
                }
            }

            SpatialVec3 regroup = FindPassableRegroupPoint(leaderPos, fwdX, fwdY, rightX, rightY, lateral, back, placement, occupied);
            SetBodyWorldPose(body, regroup.X, regroup.Y, regroup.Z, formYaw);
            body.NavContinuation = default;
            CommitContinuousBodyMovement(body, selfPos, regroup.X, regroup.Y, regroup.Z);
            return;
        }

        // 4. Aggressive engage / focus stance: close on visible hostile while staying inside leash.
        if (target is not null
            && !IsBodyDown(target)
            && !acted
            && stance is "engage" or "focus"
            && (state.MaxLeash <= 0 || distToLeader < state.MaxLeash * 0.85))
        {
            SpatialVec3 tPos = WorldPosOf(target);
            double distToTarget = Distance3D(body, target);
            double combatStop = Math.Max(2.2, placement.Radius + PlacementOf(target).Radius + 1.0);
            if (distToTarget > combatStop)
            {
                StepContinuousBody(body, new WorldPoint(Area.QualifiedId, tPos.X, tPos.Y, tPos.Z), toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale, avoidHazards: true);
                FaceContinuous(body, new WorldPoint(Area.QualifiedId, tPos.X, tPos.Y, tPos.Z));
                return;
            }
        }

        // 5. Personal-space separation from other allies and extra doorway clearance from the leader.
        double sepX = 0.0;
        double sepY = 0.0;
        double baseSep = Math.Max(0.2, state.Separation);
        double leaderClearance = Math.Max(baseSep, placement.Radius + partyPlacement.Radius + 0.3);
        foreach (TacticalBody other in _bodies.Values)
        {
            if (other == body || IsBodyDown(other) || !IsPartyAllied(other))
            {
                continue;
            }

            SpatialVec3 oPos = WorldPosOf(other);
            double ox = selfPos.X - oPos.X;
            double oy = selfPos.Y - oPos.Y;
            double d = Math.Sqrt((ox * ox) + (oy * oy));
            double minSep = other == leader ? leaderClearance : baseSep;
            if (d < minSep)
            {
                double push = (minSep - d) / Math.Max(0.1, minSep);
                if (d > 1e-4)
                {
                    sepX += (ox / d) * push * 1.35;
                    sepY += (oy / d) * push * 1.35;
                }
                else
                {
                    // Deterministic tie-breaker when overlapping exact coordinates.
                    double angle = (StringComparer.Ordinal.GetHashCode(body.Id) & 7) * (Math.PI / 4.0);
                    sepX += Math.Cos(angle) * 0.8;
                    sepY += Math.Sin(angle) * 0.8;
                }
            }
        }

        double toSlotX = slotX - selfPos.X;
        double toSlotY = slotY - selfPos.Y;
        double distToSlot = Math.Sqrt((toSlotX * toSlotX) + (toSlotY * toSlotY));
        double sepLen = Math.Sqrt((sepX * sepX) + (sepY * sepY));
        double followMin = Math.Max(0.15, state.FollowMin);
        double resumeDist = followMin + 0.45;
        const double resumeSep = 0.25;

        bool settledNow = body.FollowSettled
            ? (distToSlot <= resumeDist && sepLen <= resumeSep)
            : (distToSlot <= followMin && sepLen < 0.05);
        if (settledNow)
        {
            body.FollowSettled = true;
            body.NavContinuation = default;
            if (target is null)
            {
                SetBodyWorldPose(body, selfPos.X, selfPos.Y, selfPos.Z, formYaw);
            }

            return;
        }

        body.FollowSettled = false;

        double goalX = distToSlot > followMin ? slotX + sepX : selfPos.X + (sepX * 1.5);
        double goalY = distToSlot > followMin ? slotY + sepY : selfPos.Y + (sepY * 1.5);
        double goalZ = _context.Runner.Grid.GroundAt(Area, goalX, goalY);
        double distToGoal = Math.Sqrt(((goalX - selfPos.X) * (goalX - selfPos.X)) + ((goalY - selfPos.Y) * (goalY - selfPos.Y)));
        double speedScale = state.SpeedScale;
        if (state.CatchupDist > 0 && distToSlot >= state.CatchupDist)
        {
            speedScale = Math.Max(speedScale, 1.0) * 1.45;
        }

        double maxStep = Math.Max(0.05, placement.EffectiveMoveSpeed * stepSeconds);
        speedScale = Math.Min(speedScale, distToGoal / maxStep);

        StepContinuousBody(body, new WorldPoint(Area.QualifiedId, goalX, goalY, goalZ), toward: true, stepSeconds: stepSeconds, speedScale: speedScale, avoidHazards: true);
        if (target is not null && !IsBodyDown(target))
        {
            SpatialVec3 tPos = WorldPosOf(target);
            FaceContinuous(body, new WorldPoint(Area.QualifiedId, tPos.X, tPos.Y, tPos.Z));
        }
    }

    private SpatialVec3 FindPassableRegroupPoint(
        SpatialVec3 leaderPos,
        double fwdX,
        double fwdY,
        double rightX,
        double rightY,
        double lateral,
        double back,
        BodyPlacement placement,
        IReadOnlyList<SpatialVec3>? avoidPositions = null)
    {
        ContinuousAreaConfig areaCfg = _context.Runner.Continuous.ConfigOf(Area);
        double margin = Math.Max(0.35, placement.Radius);
        double minSeparation = Math.Max(0.8, placement.Radius * 2.2);
        double wallClearance = Math.Max(0.28, placement.Radius * 0.85);
        double sideSign = lateral < -0.05 ? -1.0 : 1.0;

        // Diamond-preserving primary & tightened probes first, then wider flanks & forward-flanks,
        // before ever considering close flanks or leaderPos as a last resort (#11955).
        (double Lat, double Back)[] probes =
        [
            (lateral, back),
            (lateral * 0.72, back * 0.72),
            (lateral * 0.5, Math.Max(0.85, back * 0.55)),
            (-lateral, back),
            (0.0, Math.Max(1.15, back * 0.85)),
            (sideSign * 1.25, 0.45),
            (-sideSign * 1.25, 0.45),
            (sideSign * 1.1, 0.0),
            (-sideSign * 1.1, 0.0),
            (sideSign * 1.0, -0.85),
            (-sideSign * 1.0, -0.85),
            (sideSign * 1.55, -0.45),
            (-sideSign * 1.55, -0.45),
            (0.0, -1.25),
            (sideSign * 1.75, 0.9),
            (-sideSign * 1.75, 0.9),
            (0.0, -2.0),
            (sideSign * 0.75, -0.35),
            (-sideSign * 0.75, -0.35),
            (0.0, 0.0),
        ];

        WorldPoint leaderEye = new(Area.QualifiedId, leaderPos.X, leaderPos.Y, leaderPos.Z + (placement.Height * 0.5));
        SpatialVec3? bestFallback = null;
        double bestFallbackDist = -1.0;

        foreach ((double lat, double bk) in probes)
        {
            double px = Math.Clamp(leaderPos.X + (rightX * lat) - (fwdX * bk), areaCfg.BoundsMin.X + margin, areaCfg.BoundsMax.X - margin);
            double py = Math.Clamp(leaderPos.Y + (rightY * lat) - (fwdY * bk), areaCfg.BoundsMin.Y + margin, areaCfg.BoundsMax.Y - margin);
            double pz = _context.Runner.Grid.GroundAt(Area, px, py);
            if (IsHazardousOrFluidSurface(areaCfg, px, py, pz))
            {
                continue;
            }

            WorldPoint probeEye = new(Area.QualifiedId, px, py, pz + (placement.Height * 0.5));
            if (_context.Runner.SpatialBackend is not null)
            {
                if (!_context.Runner.World.InSight(leaderEye, probeEye))
                {
                    continue;
                }

                // Verify capsule horizontal margin around probeEye is clear of solid wall geometry.
                bool wallClear = _context.Runner.World.InSight(probeEye, new WorldPoint(Area.QualifiedId, px + wallClearance, py, probeEye.Z))
                    && _context.Runner.World.InSight(probeEye, new WorldPoint(Area.QualifiedId, px - wallClearance, py, probeEye.Z))
                    && _context.Runner.World.InSight(probeEye, new WorldPoint(Area.QualifiedId, px, py + wallClearance, probeEye.Z))
                    && _context.Runner.World.InSight(probeEye, new WorldPoint(Area.QualifiedId, px, py - wallClearance, probeEye.Z));
                if (!wallClear)
                {
                    continue;
                }
            }

            double nearestDist = double.MaxValue;
            if (avoidPositions is not null && avoidPositions.Count > 0)
            {
                foreach (SpatialVec3 other in avoidPositions)
                {
                    double d = Math.Sqrt(((px - other.X) * (px - other.X)) + ((py - other.Y) * (py - other.Y)));
                    if (d < nearestDist)
                    {
                        nearestDist = d;
                    }
                }
            }

            if (nearestDist >= minSeparation)
            {
                return new SpatialVec3(px, py, pz);
            }

            if (nearestDist > bestFallbackDist)
            {
                bestFallbackDist = nearestDist;
                bestFallback = new SpatialVec3(px, py, pz);
            }
        }

        return bestFallback ?? leaderPos;
    }

    private void DoContinuousReturnHome(TacticalBody body, BodyPlacement placement, TacticalBehavior behavior, BehaviorState state, BehaviorMind mind)
    {
        double stepSeconds = Math.Max(0.05, behavior.ThinkMs / 1000.0);
        SpatialVec3 current = WorldPosOf(body);
        (int ax, int ay) = placement.At ?? (body.X, body.Y);
        double hx = placement.Pos?.X ?? (ax + 0.5);
        double hy = placement.Pos?.Y ?? (ay + 0.5);
        double hz = placement.Pos?.Z ?? current.Z;
        double dist = Math.Sqrt(Math.Pow(current.X - hx, 2) + Math.Pow(current.Y - hy, 2));
        double arrivalRadius = Math.Max(1.2, placement.Radius + 0.5);
        if (dist <= arrivalRadius)
        {
            body.Provoked = false;
            mind.Target = null;
            mind.Seen = null;
            mind.Searched = false;
            mind.ReturningHome = false;
            return;
        }

        WorldPoint homePoint = new(Area.QualifiedId, hx, hy, hz);
        StepContinuousBody(body, homePoint, toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale);
    }

    private void DoContinuousWander(TacticalBody body, BodyPlacement placement, BehaviorState state, BehaviorMind mind, double stepSeconds)
    {
        if (mind.WanderPaused)
        {
            if (NowMs < mind.WanderUntilMs)
            {
                return;
            }

            mind.WanderPaused = false;
            mind.WanderGoal = null;
        }

        ContinuousAreaConfig areaCfg = _context.Runner.Continuous.ConfigOf(Area);
        SpatialVec3 current = WorldPosOf(body);
        SpatialVec3 anchor = placement.Pos ?? (placement.At is (int ax, int ay)
            ? new SpatialVec3(ax + 0.5, ay + 0.5, current.Z)
            : current);
        double tether = state.Radius > 0 ? state.Radius : 8.0;
        double margin = Math.Max(0.5, placement.Radius + 0.25);

        if (mind.WanderGoal is null || (mind.WanderUntilMs > 0 && NowMs >= mind.WanderUntilMs))
        {
            DiceRoller dice = _context.Dice.Keyed(Campaign.Seed, $"tactics.wander:{Area.QualifiedId}:{body.Id}:{NowMs}");
            (double X, double Y)? picked = null;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                double angle = ((dice.Roll(1, 3600) - 1) / 3600.0) * (Math.PI * 2.0);
                double frac = Math.Sqrt((dice.Roll(1, 10000) - 1) / 10000.0);
                double dist = Math.Max(Math.Min(1.5, tether * 0.5), tether * frac);
                double gx = Math.Clamp(anchor.X + (Math.Cos(angle) * dist), areaCfg.BoundsMin.X + margin, areaCfg.BoundsMax.X - margin);
                double gy = Math.Clamp(anchor.Y + (Math.Sin(angle) * dist), areaCfg.BoundsMin.Y + margin, areaCfg.BoundsMax.Y - margin);
                double gz = _context.Runner.Grid.GroundAt(Area, gx, gy);
                if (!IsHazardousOrFluidSurface(areaCfg, gx, gy, gz))
                {
                    picked = (gx, gy);
                    break;
                }
            }

            if (picked is not (double tx, double ty))
            {
                EnterWanderPause(body, state, mind);
                return;
            }

            double d = Math.Sqrt(((tx - current.X) * (tx - current.X)) + ((ty - current.Y) * (ty - current.Y)));
            double speed = Math.Max(0.4, placement.EffectiveMoveSpeed * Math.Max(0.05, state.SpeedScale));
            mind.WanderGoal = (tx, ty);
            mind.WanderUntilMs = NowMs + Math.Clamp((long)((d / speed) * 1000.0) + 2000L, 1500L, 12000L);
        }

        (double goalX, double goalY) = mind.WanderGoal.Value;
        double rem = Math.Sqrt(((goalX - current.X) * (goalX - current.X)) + ((goalY - current.Y) * (goalY - current.Y)));
        double arrive = Math.Max(0.6, placement.Radius + 0.25);
        if (rem <= arrive)
        {
            EnterWanderPause(body, state, mind);
            return;
        }

        double goalZ = _context.Runner.Grid.GroundAt(Area, goalX, goalY);
        bool moved = StepContinuousBody(body, new WorldPoint(Area.QualifiedId, goalX, goalY, goalZ), toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale, avoidHazards: true);
        if (!moved)
        {
            // Blocked by geometry or a shoreline: pause briefly and pick a fresh target next cycle.
            mind.WanderGoal = null;
            mind.WanderPaused = true;
            mind.WanderUntilMs = NowMs + Math.Clamp(state.PauseMinMs > 0 ? state.PauseMinMs / 2 : 500, 300, 1200);
        }
    }

    private void DoContinuousPatrol(TacticalBody body, BodyPlacement placement, BehaviorState state, BehaviorMind mind, double stepSeconds)
    {
        IReadOnlyList<SpatialVec3> waypoints = placement.Waypoints;
        if (waypoints.Count < 2 && placement.Route.Count >= 2)
        {
            waypoints = placement.Route
                .Select(c => new SpatialVec3(c.X + 0.5, c.Y + 0.5, _context.Runner.Grid.GroundAt(Area, c.X + 0.5, c.Y + 0.5)))
                .ToList();
        }

        if (waypoints.Count < 2)
        {
            return;
        }

        if (mind.WanderPaused)
        {
            if (NowMs < mind.WanderUntilMs)
            {
                return;
            }

            mind.WanderPaused = false;
        }

        int idx = ((mind.WaypointIndex % waypoints.Count) + waypoints.Count) % waypoints.Count;
        SpatialVec3 wp = waypoints[idx];
        SpatialVec3 current = WorldPosOf(body);
        double rem = Math.Sqrt(((wp.X - current.X) * (wp.X - current.X)) + ((wp.Y - current.Y) * (wp.Y - current.Y)));
        double arrive = Math.Max(0.75, placement.Radius + 0.3);
        if (rem <= arrive)
        {
            mind.WaypointIndex = (idx + 1) % waypoints.Count;
            if (state.PauseMaxMs > 0)
            {
                EnterWanderPause(body, state, mind);
                return;
            }

            wp = waypoints[mind.WaypointIndex];
        }

        double wpZ = wp.Z != 0.0 ? wp.Z : _context.Runner.Grid.GroundAt(Area, wp.X, wp.Y);
        bool moved = StepContinuousBody(body, new WorldPoint(Area.QualifiedId, wp.X, wp.Y, wpZ), toward: true, stepSeconds: stepSeconds, speedScale: state.SpeedScale, avoidHazards: true);
        if (!moved)
        {
            mind.WaypointIndex = (idx + 1) % waypoints.Count;
        }
    }

    private void EnterWanderPause(TacticalBody body, BehaviorState state, BehaviorMind mind)
    {
        mind.WanderGoal = null;
        mind.WanderPaused = true;
        int minMs = Math.Max(0, state.PauseMinMs);
        int maxMs = Math.Max(minMs, state.PauseMaxMs);
        long pause = minMs;
        if (maxMs > minMs)
        {
            DiceRoller dice = _context.Dice.Keyed(Campaign.Seed, $"tactics.pause:{Area.QualifiedId}:{body.Id}:{NowMs}");
            pause = minMs + (dice.Roll(1, maxMs - minMs + 1) - 1);
        }

        mind.WanderUntilMs = NowMs + pause;
    }

    /// <summary>
    /// Checks multi-day area respawn rules and deterministically rolls/places seeded encounter spawners.
    /// </summary>
    internal void CheckAreaRespawnAndSpawns()
    {
        if (Setup.RespawnDays <= 0m && Setup.Spawners.Count == 0)
        {
            return;
        }

        string areaId = Area.QualifiedId;
        if (!_state.Respawn.TryGetValue(areaId, out AreaRespawnState? respawn))
        {
            respawn = new AreaRespawnState();
            _state.Respawn[areaId] = respawn;
        }

        bool needRoll = false;
        if (!respawn.Initialized)
        {
            respawn.Initialized = true;
            respawn.LastVisitedDay = Campaign.ElapsedDays;
            respawn.Generation = 0;
            needRoll = Setup.Spawners.Count > 0;
        }
        else if (Setup.RespawnDays > 0m && Campaign.ElapsedDays - respawn.LastVisitedDay >= Setup.RespawnDays)
        {
            respawn.Generation++;
            respawn.LastVisitedDay = Campaign.ElapsedDays;
            _state.Defeated.Remove(areaId);
            _state.ProvokedFactions.Remove(areaId);
            _state.Corpses.RemoveAll(c => c.Area == areaId);

            // Remove stale non-party bodies so authored and newly-rolled spawned bodies repopulate fresh.
            foreach (string id in _bodies.Keys.Where(id => Setup.Party?.Id != id).ToList())
            {
                _bodies.Remove(id);
            }

            respawn.Spawned.Clear();
            needRoll = true;
        }

        if (needRoll)
        {
            int spawnedCount = 0;
            foreach (EncounterSpawner spawner in Setup.Spawners)
            {
                DiceRoller spawnDice = _context.Dice.Keyed(
                    Campaign.Seed,
                    $"tactics.spawn:{areaId}:{spawner.Id}:{respawn.Generation}");
                int span = Math.Max(1, spawner.MaxCount - spawner.MinCount + 1);
                int count = spawner.MinCount + (span > 1 ? (int)spawnDice.Roll(1, span) - 1 : 0);
                for (int i = 0; i < count; i++)
                {
                    double angle = (spawnDice.Roll(1, 10000) / 10000.0) * Math.PI * 2.0;
                    double dist = spawner.Radius > 0 ? Math.Sqrt(spawnDice.Roll(1, 10000) / 10000.0) * spawner.Radius : 0.0;
                    double x = spawner.Center.X + (Math.Cos(angle) * dist);
                    double y = spawner.Center.Y + (Math.Sin(angle) * dist);
                    double z = spawner.Center.Z;
                    string id = $"{spawner.Id}_{i + 1}";
                    respawn.Spawned[id] = new SpawnedBodyRecord(spawner.Id, x, y, z, spawner.Yaw);
                    spawnedCount++;
                }
            }

            if (respawn.Generation > 0)
            {
                _context.Emit(new AreaRespawnedFact(areaId, respawn.Generation, spawnedCount, Campaign.ElapsedDays));
            }
        }

        // Place all non-defeated spawned bodies that aren't currently in _bodies.
        foreach ((string bodyId, SpawnedBodyRecord rec) in respawn.Spawned)
        {
            if (_bodies.ContainsKey(bodyId) || Defeated(bodyId))
            {
                continue;
            }

            BodyPlacement? placement = Setup.ResolvePlacement(bodyId, _state);
            if (placement is null)
            {
                continue;
            }

            TacticalBody spawned = new(bodyId)
            {
                SpawnerId = rec.SpawnerId,
                Slots = [_layout.Slots[0].Id],
            };
            spawned.SetWorldPose(rec.X, rec.Y, rec.Z, rec.Yaw);
            _bodies[bodyId] = spawned;
        }
    }

    /// <summary>Drops a searchable corpse with rolled loot when <c>corpse_ttl_ms &gt; 0</c>.</summary>
    internal bool TryDropCorpse(TacticalBody body, BodyPlacement placement)
    {
        int ttlMs = placement.CorpseTtlMs ?? Setup.CorpseTtlMs;
        if (ttlMs <= 0)
        {
            return false;
        }

        List<Definition> monsters = placement.Members.Select(m => (Definition)m.Monster).ToList();
        if (IsPartyArea)
        {
            _context.Runner.PayTacticalXp(monsters, _context.Dice, _context.FactSink);
        }

        (Dictionary<string, decimal> coins, List<string> items) = _context.Runner.RollTacticalCorpseLoot(monsters, _context.Dice);

        SpatialVec3 pos = WorldPosOf(body);
        TacticalCorpse corpse = new()
        {
            Id = $"corpse_{_state.NextCorpse++}",
            Area = Area.QualifiedId,
            SourceBodyId = body.Id,
            Name = placement.Name,
            X = pos.X,
            Y = pos.Y,
            Z = pos.Z,
            ExpiresAtMs = NowMs + ttlMs,
        };
        foreach ((string coin, decimal amt) in coins)
        {
            corpse.Currency[coin] = amt;
        }

        foreach (string itemId in items)
        {
            if (_context.Rules.Find(DefinitionTypes.Item, itemId, out _) is Definition itemDef)
            {
                corpse.Items.Add(ItemCopy.Default(itemDef));
            }
        }

        _state.Corpses.Add(corpse);
        Campaign.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        _context.Emit(new CorpseDroppedFact(Area.QualifiedId, corpse.Id, corpse.Name, corpse.X, corpse.Y, corpse.Z, corpse.ExpiresAtMs));
        return true;
    }

    /// <summary>Removes expired corpses on the game clock.</summary>
    internal void ExpireCorpses(long nowMs)
    {
        bool removedAny = false;
        for (int i = _state.Corpses.Count - 1; i >= 0; i--)
        {
            TacticalCorpse corpse = _state.Corpses[i];
            if (corpse.Area == Area.QualifiedId && nowMs >= corpse.ExpiresAtMs)
            {
                _state.Corpses.RemoveAt(i);
                Campaign.Features.ActorConditions.Remove(TacticsTargetProvider.CorpsePlace(corpse.Area, corpse.Id));
                removedAny = true;
                _context.Emit(new CorpseExpiredFact(Area.QualifiedId, corpse.Id, corpse.Name, nowMs));
            }
        }

        if (removedAny)
        {
            Campaign.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        }
    }

    /// <summary>Searches and loots a nearby defeated-body corpse (by ID, source body ID, canonical <c>corpse:</c> place, or nearest in reach).</summary>
    public string? LootCorpse(string? corpseId)
    {
        ExpireCorpses(NowMs);
        List<TacticalCorpse> inArea = _state.Corpses.Where(c => c.Area == Area.QualifiedId).ToList();
        if (inArea.Count == 0)
        {
            return "there are no searchable corpses here.";
        }

        SpatialVec3 partyPos = Setup.Party is BodyPlacement pp && Body(pp.Id) is TacticalBody pb
            ? WorldPosOf(pb)
            : new SpatialVec3(Campaign.X + 0.5, Campaign.Y + 0.5, 0.0);

        double DistToParty(TacticalCorpse c)
        {
            double dx = c.X - partyPos.X;
            double dy = c.Y - partyPos.Y;
            double dz = c.Z - partyPos.Z;
            return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        }

        string? lookupId = corpseId;
        if (lookupId is not null && lookupId.StartsWith("corpse:", StringComparison.Ordinal))
        {
            int at = lookupId.IndexOf('@', StringComparison.Ordinal);
            if (at > "corpse:".Length && at < lookupId.Length - 1)
            {
                string placeArea = lookupId["corpse:".Length..at];
                if (!string.Equals(placeArea, Area.QualifiedId, StringComparison.Ordinal))
                {
                    return $"there is no corpse '{corpseId}' here.";
                }

                lookupId = lookupId[(at + 1)..];
            }
        }

        TacticalCorpse? chosen = lookupId is not null
            ? inArea.FirstOrDefault(c => c.Id.Equals(lookupId, StringComparison.OrdinalIgnoreCase) || c.SourceBodyId.Equals(lookupId, StringComparison.OrdinalIgnoreCase))
            : inArea.OrderBy(DistToParty).ThenBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();

        if (chosen is null)
        {
            return $"there is no corpse '{corpseId}' here.";
        }

        double maxReach = IsContinuous ? 3.5 : 1.75;
        if (DistToParty(chosen) > maxReach)
        {
            return $"{chosen.Name}'s corpse is too far away to search.";
        }

        if (IsContinuous
            && _context.Rules.Domains.ResolveTarget(_context, $"corpse:{Area.QualifiedId}@{chosen.Id}") is WorldTarget corpseTarget)
        {
            ContinuousAreaConfig contCfg = ContinuousAreaConfig.Read(Area);
            SpatialVec3 eye = new(partyPos.X, partyPos.Y, partyPos.Z + contCfg.EyeHeight);
            if (!ContinuousSpatialTargeting.HasSight(_context.Runner, Area, eye, corpseTarget))
            {
                return $"{chosen.Name}'s corpse is blocked from view.";
            }
        }

        decimal totalCurrency = chosen.Currency.Values.Sum();
        (int lootedItems, string? refusal) = _context.Runner.DeliverCorpseLoot(chosen.Currency, chosen.Items, _context.FactSink);
        chosen.Currency.Clear();
        Campaign.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();

        if (chosen.Items.Count > 0)
        {
            if (lootedItems > 0 || totalCurrency > 0m)
            {
                _context.Emit(new CorpseLootedFact(Area.QualifiedId, chosen.Id, chosen.Name, lootedItems, totalCurrency));
            }

            return refusal ?? $"could not take remaining items from {chosen.Name}'s corpse (pack full).";
        }

        _state.Corpses.Remove(chosen);
        Campaign.Features.ActorConditions.Remove(TacticsTargetProvider.CorpsePlace(chosen.Area, chosen.Id));
        _context.Emit(new CorpseLootedFact(Area.QualifiedId, chosen.Id, chosen.Name, lootedItems, totalCurrency));
        return null;
    }
}
