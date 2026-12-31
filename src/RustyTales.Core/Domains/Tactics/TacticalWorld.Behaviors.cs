using RustyTales.Kernel.Definitions;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Bodies acting on their own: each body with a behavior thinks every think_ms of game
/// time. It looks for foes, takes the transition of its state whose guard holds with the
/// highest score (asking the behavior hooks), and does its state's thing: a step, a turn or
/// one of its actions. Bodies think in ID order; a body's random choices come from a stream
/// keyed by the area, the body and the millisecond it thinks, so they don't depend on how
/// time was stepped.
/// </summary>
internal sealed partial class TacticalWorld
{
    private static readonly Facing[] Ways = [Facing.North, Facing.East, Facing.South, Facing.West];

    /// <summary>The behavior <paramref name="body"/> runs, or null.</summary>
    internal TacticalBehavior? BehaviorOf(TacticalBody body) =>
        PlacementOf(body).Behavior is IDefinition behavior ? TacticalBehavior.Of(_context.Definitions, behavior) : null;

    /// <summary>Whether <paramref name="body"/> walks its route now: it has no behavior, or its behavior's state patrols.</summary>
    private bool Patrols(TacticalBody body) =>
        BehaviorOf(body) is not TacticalBehavior behavior
        || behavior.States[body.Mind?.State ?? behavior.Start].Do == "patrol";

    /// <summary>The <c>tactics.think</c> clock step: every body with a behavior whose time has come thinks.</summary>
    public void Think()
    {
        if (_state.Pacing.IsHolding)
        {
            return;
        }

        foreach (TacticalBody body in IsContinuous ? DueToThink() : _bodies.Values.ToList())
        {
            if (SimulationHalted)
            {
                break;
            }

            if (!_bodies.ContainsKey(body.Id))
            {
                continue;
            }

            if (IsBodyDown(body))
            {
                continue;
            }

            if (BehaviorOf(body) is not TacticalBehavior behavior)
            {
                if (IsContinuous && body.ScriptGoal is not null)
                {
                    ThinkScriptGoalOnly(body);
                }
                else if (IsContinuous && PlacementOf(body).CompanionId is not null)
                {
                    ThinkDefaultCompanion(body);
                }
                else if (IsContinuous && body.IsPerson)
                {
                    ThinkRound(body);
                }

                continue;
            }

            BehaviorMind mind = body.Mind ??= new BehaviorMind { State = behavior.Start, SinceMs = NowMs, NextMs = NowMs };
            if (NowMs < mind.NextMs)
            {
                continue;
            }

            mind.NextMs = NowMs + behavior.ThinkMs;
            List<BehaviorFoe> foes = Look(body, behavior);
            if (foes.Count > 0)
            {
                BehaviorFoe after = foes.FirstOrDefault(foe => foe.Body == mind.Target) ?? foes[0];
                (mind.Target, mind.Seen, mind.SeenMs, mind.Searched) = (after.Body, (after.X, after.Y), NowMs, false);
            }

            if (CheckLeash(body, behavior, mind))
            {
                foes = [];
            }
            else
            {
                Decide(body, behavior, mind, foes);
            }

            if (mind.ReturningHome && behavior.States[mind.State].Do != "return_home")
            {
                DoReturnHome(body, behavior, behavior.States[mind.State], mind);
            }
            else
            {
                Do(body, behavior, behavior.States[mind.State], mind, foes);
            }

            mind.Heard = false;
        }
    }

    /// <summary>
    /// The bodies of a continuous area that think in this clock step, the longest waiting first. Bodies that came to life
    /// together are all due together, and one step with a whole fight's thinking in it held up the picture; so a step
    /// takes only as many as keep everyone's rhythm, and the rest follow in the next steps and stay spread out.
    /// </summary>
    private List<TacticalBody> DueToThink()
    {
        double perStep = 0;
        List<TacticalBody> due = [];
        foreach (TacticalBody body in _bodies.Values)
        {
            int? every = BehaviorOf(body)?.ThinkMs
                ?? (body.ScriptGoal is not null || PlacementOf(body).CompanionId is not null
                    ? CompanionThinkMs
                    : body.IsPerson ? RoundThinkMs : null);
            if (every is not int ms)
            {
                continue;
            }

            perStep += 1 / Math.Max(1, Math.Ceiling(ms / (double)Campaign.Clock.StepMs));
            if (NowMs >= (body.Mind?.NextMs ?? NowMs) && !IsBodyDown(body))
            {
                due.Add(body);
            }
        }

        return [.. due.OrderBy(body => body.Mind?.NextMs ?? NowMs).Take((int)Math.Ceiling(perStep))];
    }

    /// <summary>Runs one single turn for <paramref name="body"/> during turn-based pacing.</summary>
    internal void ThinkSingleBody(TacticalBody body, long nowMs)
    {
        _state.NowMs = nowMs;
        if (!_bodies.ContainsKey(body.Id))
        {
            return;
        }

        if (BehaviorOf(body) is not TacticalBehavior behavior)
        {
            if (IsContinuous && body.ScriptGoal is not null)
            {
                ThinkScriptGoalOnly(body);
            }
            else if (IsContinuous && PlacementOf(body).CompanionId is not null)
            {
                ThinkDefaultCompanion(body);
            }

            return;
        }

        BehaviorMind mind = body.Mind ??= new BehaviorMind { State = behavior.Start, SinceMs = nowMs, NextMs = nowMs };
        mind.NextMs = nowMs + behavior.ThinkMs;
        List<BehaviorFoe> foes = Look(body, behavior);
        if (foes.Count > 0)
        {
            BehaviorFoe after = foes.FirstOrDefault(foe => foe.Body == mind.Target) ?? foes[0];
            (mind.Target, mind.Seen, mind.SeenMs, mind.Searched) = (after.Body, (after.X, after.Y), nowMs, false);
        }

        if (CheckLeash(body, behavior, mind))
        {
            foes = [];
        }
        else
        {
            Decide(body, behavior, mind, foes);
        }

        if (mind.ReturningHome && behavior.States[mind.State].Do != "return_home")
        {
            DoReturnHome(body, behavior, behavior.States[mind.State], mind);
        }
        else
        {
            Do(body, behavior, behavior.States[mind.State], mind, foes);
        }

        mind.Heard = false;
    }

    /// <summary>Propagates a loud action's noise from <paramref name="source"/> to non-allied bodies with a behavior within <paramref name="radius"/> (or their passive hearing).</summary>
    internal void EmitNoise(TacticalBody source, int radius)
    {
        if (radius <= 0)
        {
            return;
        }

        BodyPlacement sourcePlacement = PlacementOf(source);
        if (sourcePlacement.Faction == "neutral")
        {
            return;
        }

        foreach (TacticalBody listener in _bodies.Values)
        {
            if (listener == source || IsBodyDown(listener) || PlacementOf(listener).Faction == sourcePlacement.Faction || BehaviorOf(listener) is not TacticalBehavior behavior)
            {
                continue;
            }

            int reach = Math.Max(radius, behavior.Hearing);
            if (Steps(listener, (source.X, source.Y)) > reach)
            {
                continue;
            }

            BehaviorMind mind = listener.Mind ??= new BehaviorMind { State = behavior.Start, SinceMs = NowMs, NextMs = NowMs };
            mind.Heard = true;
            mind.HeardMs = NowMs;
            if (!SeesAnyFoe(listener, behavior))
            {
                (mind.Target, mind.Seen, mind.SeenMs, mind.Searched) = (source.Id, (source.X, source.Y), NowMs, false);
            }
        }
    }

    /// <summary>Short-circuiting check matching <see cref="Look"/> without allocating or sorting a full foe list.</summary>
    private bool SeesAnyFoe(TacticalBody body, TacticalBehavior behavior)
    {
        if (body.Mind is BehaviorMind mind
            && (mind.ReturningHome || (behavior.States.TryGetValue(mind.State, out BehaviorState? curState) && curState.Do == "return_home")))
        {
            return false;
        }

        if (IsAwayFighting(body) || IsBodyDown(body))
        {
            return false;
        }

        BodyPlacement self = PlacementOf(body);
        bool own = HasOwnFeelings(body, self);
        List<Character?>? standing = null;
        TacticalBody? currentTarget = body.Mind?.Target is string tid ? Body(tid) : null;

        if (IsContinuous)
        {
            SpatialVec3 selfPos = WorldPosOf(body);
            double yawRad = YawOf(body) * (Math.PI / 180.0);
            double fwdX = Math.Sin(yawRad);
            double fwdY = -Math.Cos(yawRad);

            bool MatchesContinuous(TacticalBody other)
            {
                if (other == body)
                {
                    return false;
                }

                SpatialVec3 otherPos = WorldPosOf(other);
                double dx = otherPos.X - selfPos.X;
                double dy = otherPos.Y - selfPos.Y;
                double dz = otherPos.Z - selfPos.Z;
                double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                double ahead = (dx * fwdX) + (dy * fwdY);
                bool heard = Hears(body, behavior, dist);
                bool inView = dist <= behavior.Sight && (behavior.Around || ahead >= 0);
                return (heard || inView) && IsOpposing(other) && (heard || SeesContinuous(body, other).Seen);
            }

            if (currentTarget is not null && MatchesContinuous(currentTarget))
            {
                return true;
            }

            foreach (TacticalBody other in _bodies.Values)
            {
                if (other != currentTarget && MatchesContinuous(other))
                {
                    return true;
                }
            }

            return false;
        }

        (int aheadX, int aheadY) = Facings.Step(body.Facing);
        bool MatchesGrid(TacticalBody other)
        {
            if (other == body)
            {
                return false;
            }

            int distance = Steps(body, (other.X, other.Y));
            bool heard = Hears(body, behavior, distance);
            bool inView = distance <= behavior.Sight
                && (behavior.Around || (other.X - body.X) * aheadX + (other.Y - body.Y) * aheadY >= 0);
            return (heard || inView) && IsOpposing(other) && (heard || Sees(body, other).Seen);
        }

        if (currentTarget is not null && MatchesGrid(currentTarget))
        {
            return true;
        }

        foreach (TacticalBody other in _bodies.Values)
        {
            if (other != currentTarget && MatchesGrid(other))
            {
                return true;
            }
        }

        return false;

        bool IsOpposing(TacticalBody other)
        {
            BodyPlacement placement = PlacementOf(other);
            (bool foe, bool threat) = own || HasOwnFeelings(other, placement)
                ? OpposeOfTheirOwn(body, self, standing ??= [.. Within(body, self).Where(member => !DownAmongOthers(member, body, self))], other, placement)
                : placement.Faction == self.Faction ? (false, false)
                : (Setup.FactionAttitude(self.Faction, placement.Faction) == Attitude.Hostile, Setup.FactionAttitude(placement.Faction, self.Faction) == Attitude.Hostile);
            return (foe || threat) && !IsAwayFighting(other) && !IsBodyDown(other);
        }
    }

    /// <summary>
    /// Whom <paramref name="body"/> sees or hears that it is hostile to, or that is hostile to it (a threat): within sight
    /// and view (unobstructed), or within hearing radius (ignoring walls and facing). Its foes come first, then the
    /// nearest, then by ID.
    /// </summary>
    private List<BehaviorFoe> Look(TacticalBody body, TacticalBehavior behavior)
    {
        if (body.Mind is BehaviorMind mind
            && (mind.ReturningHome || (behavior.States.TryGetValue(mind.State, out BehaviorState? curState) && curState.Do == "return_home")))
        {
            return [];
        }

        if (IsAwayFighting(body) || IsBodyDown(body))
        {
            return [];
        }

        BodyPlacement self = PlacementOf(body);
        bool own = HasOwnFeelings(body, self);
        List<Character?>? standing = null;
        if (IsContinuous)
        {
            SpatialVec3 selfPos = WorldPosOf(body);
            double yawRad = YawOf(body) * (Math.PI / 180.0);
            double fwdX = Math.Sin(yawRad);
            double fwdY = -Math.Cos(yawRad);
            List<(BehaviorFoe Foe, double Dist)> found = [];
            foreach (TacticalBody other in _bodies.Values)
            {
                SpatialVec3 otherPos = WorldPosOf(other);
                double dx = otherPos.X - selfPos.X;
                double dy = otherPos.Y - selfPos.Y;
                double dz = otherPos.Z - selfPos.Z;
                double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                double ahead = (dx * fwdX) + (dy * fwdY);

                bool heard = Hears(body, behavior, dist);
                bool inView = dist <= behavior.Sight && (behavior.Around || ahead >= 0);
                if ((heard || inView) && Opposes(other) is (bool foe, bool threat) && (heard || SeesContinuous(body, other).Seen))
                {
                    BodyPlacement placement = PlacementOf(other);
                    found.Add((new BehaviorFoe(other.Id, placement.Name, placement.Faction, other.X, other.Y, Math.Max(0, (int)Math.Round(dist)), foe, threat), dist));
                }
            }

            List<BehaviorFoe> ordered = found.OrderBy(f => !f.Foe.Foe).ThenBy(f => f.Dist).ThenBy(f => f.Foe.Body, StringComparer.Ordinal).Select(f => f.Foe).ToList();
            PrioritizeSquadFocus(body, ordered);
            return ordered;
        }

        (int aheadX, int aheadY) = Facings.Step(body.Facing);
        List<BehaviorFoe> foes = [];
        foreach (TacticalBody other in _bodies.Values)
        {
            int distance = Steps(body, (other.X, other.Y));
            bool heard = Hears(body, behavior, distance);
            bool inView = distance <= behavior.Sight
                && (behavior.Around || (other.X - body.X) * aheadX + (other.Y - body.Y) * aheadY >= 0);
            if ((heard || inView) && Opposes(other) is (bool foe, bool threat) && (heard || Sees(body, other).Seen))
            {
                BodyPlacement placement = PlacementOf(other);
                foes.Add(new BehaviorFoe(other.Id, placement.Name, placement.Faction, other.X, other.Y, distance, foe, threat));
            }
        }

        List<BehaviorFoe> gridOrdered = foes.OrderBy(foe => !foe.Foe).ThenBy(foe => foe.Distance).ThenBy(foe => foe.Body, StringComparer.Ordinal).ToList();
        PrioritizeSquadFocus(body, gridOrdered);
        return gridOrdered;

        // IsHostile both ways, without asking about the one looking each time.
        (bool Foe, bool Threat)? Opposes(TacticalBody other)
        {
            if (other == body)
            {
                return null;
            }

            // Asked of everyone in view each time one looks around, and most have only their faction's feelings.
            BodyPlacement placement = PlacementOf(other);
            (bool foe, bool threat) = own || HasOwnFeelings(other, placement)
                ? OpposeOfTheirOwn(body, self, standing ??= [.. Within(body, self).Where(member => !DownAmongOthers(member, body, self))], other, placement)
                : placement.Faction == self.Faction ? (false, false)
                : (Setup.FactionAttitude(self.Faction, placement.Faction) == Attitude.Hostile, Setup.FactionAttitude(placement.Faction, self.Faction) == Attitude.Hostile);
            return (foe || threat) && !IsAwayFighting(other) && !IsBodyDown(other) ? (foe, threat) : null;
        }
    }

    /// <summary>Whether <paramref name="body"/> knows of something that far off without seeing it: it hears that far, or is roused.</summary>
    private static bool Hears(TacticalBody body, TacticalBehavior behavior, double distance) =>
        (behavior.Hearing > 0 && distance <= behavior.Hearing) || body.Provoked;

    /// <summary>Whether <paramref name="body"/> hears or sees <paramref name="other"/> as its behavior says.</summary>
    private bool Notices(TacticalBody body, TacticalBehavior behavior, TacticalBody other)
    {
        double distance = IsContinuous ? Distance3D(body, other) : Steps(body, (other.X, other.Y));
        return Hears(body, behavior, distance) || Watches(body, behavior, other, distance);
    }

    /// <summary>Whether whoever holds keeps their range to <paramref name="other"/>: to one they see, and to whoever attacked them last while they stand, wherever that is. Anyone else they only hear they wait for.</summary>
    private bool KeepsRangeTo(TacticalBody body, TacticalBehavior behavior, TacticalBody other) =>
        (body.ProvokedBy is string attacker && (other.Id == attacker || ActorsOf(other).Any(actor => actor.Member?.Id == attacker && !Down(actor))))
        || Watches(body, behavior, other, IsContinuous ? Distance3D(body, other) : Steps(body, (other.X, other.Y)));

    /// <summary>Whether <paramref name="body"/> sees <paramref name="other"/>, that far off, within the sight and view of its behavior.</summary>
    private bool Watches(TacticalBody body, TacticalBehavior behavior, TacticalBody other, double distance)
    {
        (double x, double y) = (other.X - body.X, other.Y - body.Y);
        (double aheadX, double aheadY) = Facings.Step(body.Facing);
        if (IsContinuous)
        {
            (SpatialVec3 from, SpatialVec3 to) = (WorldPosOf(body), WorldPosOf(other));
            double yaw = YawOf(body) * (Math.PI / 180.0);
            (x, y, aheadX, aheadY) = (to.X - from.X, to.Y - from.Y, Math.Sin(yaw), -Math.Cos(yaw));
        }

        return distance <= behavior.Sight && (behavior.Around || (x * aheadX) + (y * aheadY) >= 0) && Sees(body, other).Seen;
    }

    private void PrioritizeSquadFocus(TacticalBody body, List<BehaviorFoe> foes)
    {
        if (foes.Count <= 1
            || !string.Equals(_state.SquadStance, "focus", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(_state.SquadFocusTarget)
            || !IsPartyAllied(body))
        {
            return;
        }

        int focusIdx = foes.FindIndex(f => string.Equals(f.Body, _state.SquadFocusTarget, StringComparison.Ordinal));
        if (focusIdx > 0)
        {
            BehaviorFoe focused = foes[focusIdx];
            foes.RemoveAt(focusIdx);
            foes.Insert(0, focused);
        }
    }

    internal bool IsPartyAllied(TacticalBody body)
    {
        BodyPlacement p = PlacementOf(body);
        if (p.Party || p.CompanionId is not null)
        {
            return true;
        }

        string partyFaction = Setup.Party?.Faction ?? "party";
        return string.Equals(p.Faction, partyFaction, StringComparison.Ordinal);
    }

    private void Decide(TacticalBody body, TacticalBehavior behavior, BehaviorMind mind, List<BehaviorFoe> foes)
    {
        BehaviorState state = behavior.States[mind.State];
        Dictionary<string, Value> values = Knows(body, behavior, mind, foes);
        BehaviorTransition? best = null;
        decimal bestScore = 0;
        foreach (BehaviorTransition transition in state.To)
        {
            string path = $"$.states.{state.Name}.to[{transition.Index}]";
            BehaviorMoment at = new(
                Area.QualifiedId,
                body.Id,
                behavior.Definition.QualifiedId,
                state.Name,
                transition.State,
                transition.Index,
                NowMs,
                (long)values["state_ms"].Number,
                (long)values["since_seen_ms"].Number,
                (int)values["distance"].Number,
                mind.Target,
                foes.Where(foe => foe.Foe).ToList(),
                mind.Heard,
                (long)values["since_heard_ms"].Number);
            bool byWhen = !transition.HasWhen || _context.Runner.BehaviorValue(behavior.Definition, $"{path}.when", values, _context.Dice).Boolean;
            bool holds = _context.Rules.Domains.Ask(TacticsHooks.BehaviorGuard, _context, new BehaviorGuardQuery(at, byWhen))?.Holds ?? byWhen;
            if (!holds)
            {
                continue;
            }

            decimal byScore = transition.HasScore ? _context.Runner.BehaviorValue(behavior.Definition, $"{path}.score", values, _context.Dice).Number : 0;
            decimal score = _context.Rules.Domains.Ask(TacticsHooks.BehaviorScore, _context, new BehaviorScoreQuery(at, byScore))?.Score ?? byScore;
            if (best is null || score > bestScore)
            {
                (best, bestScore) = (transition, score);
            }
        }

        if (best is null || best.State == mind.State)
        {
            return;
        }

        string from = mind.State;
        (mind.State, mind.SinceMs) = (best.State, NowMs);
        string? targetName = mind.Target is string target && Body(target) is TacticalBody after ? PlacementOf(after).Name : null;
        EmitBehaviorStateOnce(body.Id, PlacementOf(body).Name, behavior.Definition.QualifiedId, from, best.State, mind.Target, targetName);
    }

    private void EmitBehaviorStateOnce(string bodyId, string name, string behaviorId, string from, string to, string? target, string? targetName)
    {
        if (string.Equals(from, to, StringComparison.Ordinal))
        {
            return;
        }

        for (int i = _context.FactSink.Count - 1; i >= 0; i--)
        {
            if (_context.FactSink[i] is BehaviorStateFact prev
                && prev.AtMs == NowMs
                && string.Equals(prev.Area, Area.QualifiedId, StringComparison.Ordinal)
                && string.Equals(prev.Body, bodyId, StringComparison.Ordinal)
                && string.Equals(prev.From, from, StringComparison.Ordinal)
                && string.Equals(prev.To, to, StringComparison.Ordinal))
            {
                return;
            }
        }

        _context.Emit(new BehaviorStateFact(Area.QualifiedId, bodyId, name, behaviorId, from, to, target, targetName, NowMs));
        SpatialVec3 bodyPos = Body(bodyId) is TacticalBody movedBody
            ? WorldPosOf(movedBody)
            : new SpatialVec3(0, 0, 0);
        _context.Rules.Domains.Raise(
            TacticsHooks.BehaviorStateChanged,
            _context,
            new BehaviorStateChangedRaised(Area.QualifiedId, bodyId, behaviorId, from, to, target, bodyPos.X, bodyPos.Y, bodyPos.Z, NowMs));
    }

    /// <summary>What <paramref name="body"/> knows as it thinks: the values its guards and scores read as behavior.&lt;name&gt;.</summary>
    private Dictionary<string, Value> Knows(TacticalBody body, TacticalBehavior behavior, BehaviorMind mind, List<BehaviorFoe> foes)
    {
        (int X, int Y)? goal = Goal(mind, foes);
        int distValue;
        if (IsContinuous)
        {
            TacticalBody? targetBody = foes.Any(foe => foe.Body == mind.Target) ? Body(mind.Target!) : null;
            if (targetBody is not null)
            {
                distValue = (int)Math.Round(Distance3D(body, targetBody));
            }
            else if (goal is (int gx, int gy))
            {
                SpatialVec3 bp = WorldPosOf(body);
                double dx = (gx + 0.5) - bp.X;
                double dy = (gy + 0.5) - bp.Y;
                distValue = (int)Math.Round(Math.Sqrt((dx * dx) + (dy * dy)));
            }
            else
            {
                distValue = -1;
            }
        }
        else
        {
            distValue = goal is (int, int) cell ? Steps(body, cell) : -1;
        }

        Dictionary<string, Value> values = new(StringComparer.Ordinal)
        {
            ["foes_seen"] = Value.Of(foes.Count(foe => foe.Foe)),
            ["threats_seen"] = Value.Of(foes.Count(foe => foe.Threat)),
            ["distance"] = Value.Of(distValue),
            ["home_distance"] = Value.Of((decimal)Math.Round(HomeDistance(body), 3)),
            ["dist_to_leader"] = Value.Of((decimal)Math.Round(LeaderDistance(body), 3)),
            ["squad_stance"] = Value.Of(_state.SquadStance),
            ["state_ms"] = Value.Of(NowMs - mind.SinceMs),
            ["since_seen_ms"] = Value.Of(mind.SeenMs is long seen ? NowMs - seen : -1),
            ["at_last_seen"] = Value.Of(mind.Seen == (body.X, body.Y) ? 1 : 0),
            ["heard"] = Value.Of(mind.Heard ? 1 : 0),
            ["since_heard_ms"] = Value.Of(mind.HeardMs is long heard ? NowMs - heard : -1),
        };
        foreach ((string name, decimal value) in behavior.Parameters)
        {
            values[name] = Value.Of(value);
        }

        return values;
    }

    /// <summary>Distance in world units (continuous) or grid steps from <paramref name="body"/> to the active party leader body, or -1 if none.</summary>
    internal double LeaderDistance(TacticalBody body)
    {
        if (Setup.Party is not BodyPlacement partyPlacement || Body(partyPlacement.Id) is not TacticalBody leader)
        {
            return -1;
        }

        if (IsContinuous)
        {
            SpatialVec3 a = WorldPosOf(body);
            SpatialVec3 b = WorldPosOf(leader);
            return Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
        }

        return Steps(body, (leader.X, leader.Y));
    }

    /// <summary>Horizontal distance in world units (continuous) or grid steps from <paramref name="body"/> to its spawn position.</summary>
    internal double HomeDistance(TacticalBody body)
    {
        BodyPlacement placement = PlacementOf(body);
        (int ax, int ay) = placement.At ?? (body.X, body.Y);
        if (IsContinuous)
        {
            SpatialVec3 current = WorldPosOf(body);
            double hx = placement.Pos?.X ?? (ax + 0.5);
            double hy = placement.Pos?.Y ?? (ay + 0.5);
            return Math.Sqrt(Math.Pow(current.X - hx, 2) + Math.Pow(current.Y - hy, 2));
        }

        return Steps(body, (ax, ay));
    }

    /// <summary>
    /// Enforces an authored <c>leash</c> on <paramref name="behavior"/> or the current state:
    /// when a pursuing body exceeds its leash, clears provocation/target and sends it back home.
    /// </summary>
    private bool CheckLeash(TacticalBody body, TacticalBehavior behavior, BehaviorMind mind)
    {
        BehaviorState current = behavior.States[mind.State];
        if (current.Do is not ("chase" or "hold_range" or "search"))
        {
            return false;
        }

        double? leash = current.Leash ?? behavior.Leash;
        if (leash is not double limit || HomeDistance(body) <= limit)
        {
            return false;
        }

        Calm(body);
        mind.Target = null;
        mind.Seen = null;
        mind.Searched = false;
        mind.ReturningHome = true;

        BehaviorState? returnState = behavior.States.Values.FirstOrDefault(s => s.Do == "return_home");
        string nextState = returnState?.Name ?? behavior.Start;
        if (nextState != mind.State)
        {
            string from = mind.State;
            (mind.State, mind.SinceMs) = (nextState, NowMs);
            EmitBehaviorStateOnce(body.Id, PlacementOf(body).Name, behavior.Definition.QualifiedId, from, nextState, null, null);
        }

        return true;
    }

    private void DoReturnHome(TacticalBody body, TacticalBehavior behavior, BehaviorState state, BehaviorMind mind)
    {
        if (IsContinuous)
        {
            DoContinuousReturnHome(body, PlacementOf(body), behavior, state, mind);
            return;
        }

        if (body.Motion is not null || Acting(body))
        {
            return;
        }

        BodyPlacement placement = PlacementOf(body);
        (int X, int Y) home = placement.At ?? (body.X, body.Y);
        if ((body.X, body.Y) == home)
        {
            Calm(body);
            mind.Target = null;
            mind.Seen = null;
            mind.Searched = false;
            mind.ReturningHome = false;
            return;
        }

        StepToward(body, home);
    }

    /// <summary>Where the body's target is: its cell while it sees it, else where it last saw a foe.</summary>
    private (int X, int Y)? Goal(BehaviorMind mind, List<BehaviorFoe> foes) =>
        foes.FirstOrDefault(foe => foe.Body == mind.Target) is BehaviorFoe seen ? (seen.X, seen.Y) : mind.Seen;

    private void Do(TacticalBody body, TacticalBehavior behavior, BehaviorState state, BehaviorMind mind, List<BehaviorFoe> foes)
    {
        (int X, int Y)? goal = Goal(mind, foes);
        BehaviorFoe? after = foes.FirstOrDefault(foe => foe.Body == mind.Target);
        TacticalBody? target = after is null ? null : Body(after.Body);
        if (after is { Foe: false } && state.Do is not ("retreat" or "alert"))
        {
            // It watches or backs away from what only threatens it, but doesn't go after it.
            (target, goal) = (null, null);
        }

        if (IsContinuous)
        {
            DoContinuous(body, behavior, state, mind, target, goal);
            return;
        }

        if (body.Motion is not null)
        {
            return;
        }

        if (Acting(body))
        {
            // While one member acts the body holds still, but another may join in.
            if (state.Do is "chase" or "retreat" or "hold_range" or "follow_party")
            {
                TryAct(body, state, target);
            }

            return;
        }

        switch (state.Do)
        {
            case "wander":
                Wander(body);
                break;
            case "alert":
                Face(body, goal);
                break;
            case "chase":
                // It closes in, next to a target it sees, onto the cell where it last saw one.
                if (goal is not (int, int) chased || TryAct(body, state, target))
                {
                    break;
                }

                if (Steps(body, chased) > (target is null ? 0 : 1))
                {
                    StepToward(body, chased);
                }
                else
                {
                    Face(body, goal);
                }

                break;
            case "search":
                // It goes to where it last saw a foe, then wanders until it sees one again.
                if (mind.Seen is (int, int) last && (body.X, body.Y) != last && !mind.Searched)
                {
                    StepToward(body, last);
                }
                else
                {
                    mind.Searched = true;
                    Wander(body);
                }

                break;
            case "retreat":
                if (goal is (int, int) threat && Steps(body, threat) < state.Distance)
                {
                    StepAway(body, threat);
                }
                else if (!TryAct(body, state, target))
                {
                    Face(body, goal);
                }

                break;
            case "hold_range":
                if (goal is not (int, int) held)
                {
                    break;
                }

                // It keeps its range to a foe it sees. With none in sight it stays, and watches where it last saw or heard one.
                int off = Steps(body, held);
                if (off < state.Min && target is not null && KeepsRangeTo(body, behavior, target))
                {
                    StepAway(body, held);
                }
                else if (off > state.Max && target is not null && KeepsRangeTo(body, behavior, target))
                {
                    StepToward(body, held);
                }
                else if (off < state.Min || off > state.Max || !TryAct(body, state, target))
                {
                    Face(body, goal);
                }

                break;
            case "return_home":
                DoReturnHome(body, behavior, state, mind);
                break;
            case "follow_party":
                if (Setup.Party is BodyPlacement pPlace && Body(pPlace.Id) is TacticalBody pLeader)
                {
                    if (target is not null)
                    {
                        TryAct(body, state, target);
                    }

                    if (!string.Equals(_state.SquadStance, "hold", StringComparison.Ordinal))
                    {
                        int minSteps = Math.Max(1, (int)Math.Round(state.FollowMin));
                        if (Steps(body, (pLeader.X, pLeader.Y)) > minSteps)
                        {
                            StepToward(body, (pLeader.X, pLeader.Y));
                        }
                    }
                    else if (goal is not null)
                    {
                        Face(body, goal);
                    }
                }

                break;
        }
    }

    /// <summary>Whether the body's actor is in the middle of an action.</summary>
    private bool Acting(TacticalBody body) => body.Actors.Values.Any(actor => actor.Action is not null);

    /// <summary>Whether every member of <paramref name="body"/> is down (used for downed companion bodies lingering in play).</summary>
    internal bool IsBodyDown(TacticalBody body)
    {
        if (PlacementOf(body) is { Party: false, CompanionId: null, Members.Count: > 0 } placement)
        {
            // Asked of every body in view each time one looks around, so it stops at the first member standing.
            bool anyone = false;
            foreach (MemberPlacement place in placement.Members)
            {
                if (MemberOf(body, place) is Character member)
                {
                    anyone = true;
                    if (!DownNow(member))
                    {
                        return false;
                    }
                }
            }

            return anyone;
        }

        IReadOnlyList<Actor> actors = ActorsOf(body);
        return actors.Count > 0 && actors.All(Down);
    }

    /// <summary>Starts the state's act (or for party-backed companions, their equipped weapon's matching action) on <paramref name="target"/>; whether one started.</summary>
    private bool TryAct(TacticalBody body, BehaviorState state, TacticalBody? target)
    {
        if (target is null)
        {
            return false;
        }

        IReadOnlyList<TimedAction> available = ActionsOf(body);
        TimedAction? explicitAction = state.Act is string act
            ? available.FirstOrDefault(action => action.Id == act)
            : null;

        // Its standing members hostile to the target and not already acting, in the order its placement lists them, each
        // try in turn until one starts (one cooling down lets the next act); with formations as boards, only
        // those the reach cast allows.
        foreach (Actor actor in ActorsOf(body).Where(actor => !Down(actor) && body.Actors.GetValueOrDefault(actor.Id)?.Action is null && IsHostile(actor, target)))
        {
            if (explicitAction is not null && StartAction(actor, explicitAction, at: target.Id) is null)
            {
                return true;
            }

            // Party-backed companions without an explicit ready state.act automatically fire the timed_action
            // matching their real equipped weapon (so each squadmate fights with their own loadout).
            if (actor.Member is Character companion && InParty(actor) && available.Count > 0)
            {
                foreach (TimedAction weaponAct in ResolveCompanionActions(companion, available))
                {
                    if (explicitAction is not null && weaponAct.Id == explicitAction.Id)
                    {
                        continue;
                    }

                    if (StartAction(actor, weaponAct, at: target.Id) is null)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private IEnumerable<TimedAction> ResolveCompanionActions(Characters.Character companion, IReadOnlyList<TimedAction> available)
    {
        // Prefer actions matching an equipped weapon's tag, then any other equipped item's tag, then tagless actions.
        HashSet<string> yielded = new(StringComparer.Ordinal);
        foreach (Characters.ItemCopy copy in companion.Equipment.Copies)
        {
            bool isWeapon = copy.Item.Json.TryGetProperty("kind", out System.Text.Json.JsonElement kEl)
                && string.Equals(kEl.GetString(), "weapon", StringComparison.Ordinal);
            if (!isWeapon)
            {
                continue;
            }

            foreach (TimedAction act in available)
            {
                if (act.Uses is string tag && _context.Rules.HasTag(copy.Item, tag) && yielded.Add(act.Id))
                {
                    yield return act;
                }
            }
        }

        foreach (Characters.ItemCopy copy in companion.Equipment.Copies)
        {
            foreach (TimedAction act in available)
            {
                if (act.Uses is string tag && _context.Rules.HasTag(copy.Item, tag) && yielded.Add(act.Id))
                {
                    yield return act;
                }
            }
        }

        foreach (TimedAction act in available)
        {
            if (act.Uses is null && yielded.Add(act.Id))
            {
                yield return act;
            }
        }
    }

    /// <summary>Turns <paramref name="body"/> toward <paramref name="goal"/> along the axis it is farther along.</summary>
    private void Face(TacticalBody body, (int X, int Y)? goal)
    {
        if (goal is not (int x, int y) || (x, y) == (body.X, body.Y))
        {
            return;
        }

        (int dx, int dy) = (x - body.X, y - body.Y);
        Facing toward = Math.Abs(dx) >= Math.Abs(dy) ? (dx > 0 ? Facing.East : Facing.West) : (dy > 0 ? Facing.South : Facing.North);
        foreach (int quarterTurns in new[] { 1, -1, 2 })
        {
            if (Facings.Turn(body.Facing, quarterTurns) == toward)
            {
                StartTurn(body, quarterTurns);
                return;
            }
        }
    }

    /// <summary>
    /// A step along the shortest way to <paramref name="goal"/> through cells the body has
    /// room in now (north, east, south, west breaking ties); the goal itself may be taken,
    /// as a target's cell is. None when there is no way.
    /// </summary>
    private void StepToward(TacticalBody body, (int X, int Y) goal)
    {
        if (goal == (body.X, body.Y))
        {
            return;
        }

        AreaMap map = _context.Runner.Grid.Map(Area);
        Dictionary<(int X, int Y), Facing> first = new() { [(body.X, body.Y)] = Facing.North };
        Queue<(int X, int Y)> open = new([(body.X, body.Y)]);
        while (open.Count > 0)
        {
            (int x, int y) = open.Dequeue();
            if ((x, y) == goal)
            {
                Facing way = first[(x, y)];
                StartStep(body, way, "step", way);
                return;
            }

            foreach (Facing way in Ways)
            {
                (int nx, int ny) = map.StepFrom(x, y, way);
                bool enters = (nx, ny) == goal
                    ? _context.Runner.TacticalEdgeOpen(Area, x, y, way, false)
                    : CanEnter(body, (x, y), way, (nx, ny));
                if (!first.ContainsKey((nx, ny)) && enters)
                {
                    first[(nx, ny)] = (x, y) == (body.X, body.Y) ? way : first[(x, y)];
                    open.Enqueue((nx, ny));
                }
            }
        }
    }

    /// <summary>
    /// A step to the neighbouring cell it has room in that is farthest from <paramref name="threat"/>, if one
    /// is farther than here (among equals, one still in line with it, so a straight shot
    /// reaches it; then north, east, south, west), backing off without turning; otherwise it
    /// turns to face it.
    /// </summary>
    private void StepAway(TacticalBody body, (int X, int Y) threat)
    {
        AreaMap map = _context.Runner.Grid.Map(Area);
        Facing? best = null;
        int bestRank = Steps(body, threat) * 2 + 1;
        foreach (Facing way in Ways)
        {
            (int nx, int ny) = map.StepFrom(body.X, body.Y, way);
            int distance = Math.Abs(nx - threat.X) + Math.Abs(ny - threat.Y);
            int rank = distance * 2 + (nx == threat.X || ny == threat.Y ? 1 : 0);
            if (rank > bestRank && CanEnter(body, (body.X, body.Y), way, (nx, ny)))
            {
                (best, bestRank) = (way, rank);
            }
        }

        if (best is Facing away)
        {
            // It backs off still facing the way it faced.
            StartStep(body, away, "step", body.Facing);
        }
        else
        {
            Face(body, threat);
        }
    }

    /// <summary>A step to a neighbouring cell it has room in, picked at random from the body's keyed stream for this millisecond.</summary>
    private void Wander(TacticalBody body)
    {
        AreaMap map = _context.Runner.Grid.Map(Area);
        List<Facing> ways = Ways.Where(way => CanEnter(body, (body.X, body.Y), way, map.StepFrom(body.X, body.Y, way))).ToList();
        if (ways.Count == 0)
        {
            return;
        }

        DiceRoller dice = _context.Dice.Keyed(Campaign.Seed, $"tactics.behavior:{Area.QualifiedId}:{body.Id}:{NowMs}");
        Facing pick = ways[(int)dice.Roll(1, ways.Count) - 1];
        StartStep(body, pick, "step", pick);
    }

    /// <summary>
    /// Whether <paramref name="body"/> could step from <paramref name="from"/> toward
    /// <paramref name="way"/> into <paramref name="to"/> as things stand: the edge is open,
    /// the cell has room for it (StartStep's own rules), and, for its first step, nobody is
    /// coming through the other way.
    /// </summary>
    private bool CanEnter(TacticalBody body, (int X, int Y) from, Facing way, (int X, int Y) to)
    {
        if (!_context.Runner.TacticalEdgeOpen(Area, from.X, from.Y, way, false))
        {
            return false;
        }

        if (from == (body.X, body.Y) && Crossing(body, to.X, to.Y) is not null)
        {
            return false;
        }

        return Fit(body, to.X, to.Y).Slots is not null;
    }

    private static int Steps(TacticalBody body, (int X, int Y) cell) => Math.Abs(cell.X - body.X) + Math.Abs(cell.Y - body.Y);

    /// <summary>The <c>behaviors</c> command: what each body with a behavior is doing and remembers.</summary>
    public BehaviorsFact Behaviors()
    {
        List<BehaviorsFact.Entry> entries = [];
        foreach (TacticalBody body in _bodies.Values)
        {
            if (BehaviorOf(body) is not TacticalBehavior behavior)
            {
                continue;
            }

            BehaviorMind mind = body.Mind ?? new BehaviorMind { State = behavior.Start, SinceMs = NowMs, NextMs = NowMs };
            string? targetName = mind.Target is string target && Body(target) is TacticalBody after ? PlacementOf(after).Name : null;
            entries.Add(new BehaviorsFact.Entry(body.Id, PlacementOf(body).Name, behavior.Definition.QualifiedId, mind.State, mind.SinceMs, mind.Target, targetName, mind.Seen?.X, mind.Seen?.Y, mind.SeenMs, mind.Searched, mind.HeardMs));
        }

        return new BehaviorsFact(Area.QualifiedId, NowMs, entries);
    }
}
