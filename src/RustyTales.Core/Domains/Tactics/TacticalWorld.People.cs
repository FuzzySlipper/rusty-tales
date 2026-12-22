using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Random;
using RustyTales.Core.Campaigns;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The people who stand in the area by themselves. Each has a body here while the party is in the area
/// (<see cref="TacticsArea.PersonPlacement"/>), so they act, are struck and fall as any other body does. Where they are
/// stays the character's own position, which the body follows and writes back to as it moves; when their schedule or a
/// script moves them, the body goes along.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>How often someone in a continuous area who runs no tactical_behavior decides where to walk.</summary>
    private const int RoundThinkMs = 250;

    /// <summary>How near someone in a continuous area walks up to the middle of the cell they make for.</summary>
    private const double Arrived = 0.4;

    /// <summary>How near someone in a continuous area comes to the party to be beside it.</summary>
    private const double Beside = 1.75;

    private static readonly BehaviorState RoundState = new(
        Name: "round",
        Do: "wander",
        Act: null,
        Min: 0,
        Max: 0,
        Distance: 0,
        To: [],
        SpeedScale: 1.0,
        SlotOffset: null,
        FollowMin: 0,
        CatchupDist: 0,
        MaxLeash: 0,
        Separation: 0);

    /// <summary>Brings people's bodies in line with who stands here now: once a moment, and again after anyone was moved.</summary>
    private void SyncPeople()
    {
        (string, long, long) now = (Area.QualifiedId, _state.NowMs, Characters.Moves);
        if (!IsPartyArea || _state.PeopleSeen == now)
        {
            return;
        }

        _state.PeopleSeen = now;
        HashSet<string> here = new(StringComparer.Ordinal);
        foreach (Going going in _context.Runner.Actors.GoingAbout(Area.QualifiedId))
        {
            Character who = going.Character;
            TacticalBody? body = Body(who.Id);
            if (body is { IsPerson: false }
                || Campaign.Stranded.Contains(who)
                || Setup.PersonPlacement(who, going.Anchor ?? going.At, body?.Person) is not BodyPlacement placement
                || (body is null && (_state.FallenWith(who.Id) is not null || (who.HasVitals && DefeatedRule.Holds(_context.Rules, who)))))
            {
                continue;
            }

            if (body is null)
            {
                body = new TacticalBody(who.Id) { IsPerson = true, Person = placement, Facing = going.At.Facing ?? Facing.North };
                body.Members[who.Id] = who.Id;
                _bodies[body.Id] = body;
                if (!Stand(body, going.At))
                {
                    _bodies.Remove(body.Id);
                    continue;
                }

                _state.VisualVersion++;
            }
            else
            {
                body.Person = placement;
                Stand(body, going.At);
            }

            here.Add(who.Id);
        }

        foreach (TacticalBody gone in _bodies.Values.Where(body => body.IsPerson && !here.Contains(body.Id)).ToList())
        {
            _bodies.Remove(gone.Id);
            _state.VisualVersion++;
        }
    }

    /// <summary>Puts someone's body where they stand, unless it is there already. False when a cell has no room for it.</summary>
    private bool Stand(TacticalBody body, CharacterPosition at)
    {
        if (IsContinuous)
        {
            Whereabouts place = Whereabouts.Of(_context.Runner, at);
            if (!body.HasWorldPose || Math.Abs(body.WorldX!.Value - place.X) + Math.Abs(body.WorldY!.Value - place.Y) + Math.Abs(body.WorldZ!.Value - place.Z) > 1e-3)
            {
                body.SetWorldPose(place.X, place.Y, place.Z, at.Facing is Facing facing ? (int)facing * 90.0 : body.Yaw ?? 0.0);
                body.Slots = [_layout.Slots[0].Id];
                _state.VisualVersion++;
            }

            return true;
        }

        if (body.Slots.Count > 0 && (body.X, body.Y) == (at.X, at.Y))
        {
            return true;
        }

        if (body.Slots.Count == 0)
        {
            if (Fit(body, at.X, at.Y).Slots is not IReadOnlyList<string> slots)
            {
                return false;
            }

            (body.X, body.Y, body.Slots) = (at.X, at.Y, slots.ToList());
            return true;
        }

        Cancel(body, "moved");
        (body.X, body.Y) = (at.X, at.Y);
        body.Slots = Claim(body);
        return true;
    }

    /// <summary>Someone whose body has moved now stands where it is.</summary>
    private void KeepPlace(TacticalBody body)
    {
        if (!body.IsPerson || Characters.Find(body.Id) is not Character who)
        {
            return;
        }

        bool seen = _state.PeopleSeen == (Area.QualifiedId, _state.NowMs, Characters.Moves);
        _context.Runner.Actors.Stand(who, new CharacterPosition((Definition)Area, body.X, body.Y, body.Facing, IsContinuous ? WorldPosOf(body) : null));
        if (seen)
        {
            _state.PeopleSeen = (Area.QualifiedId, _state.NowMs, Characters.Moves);
        }
    }

    /// <summary>The body <paramref name="word"/> names: its ID, or for someone who stands here by themselves the short name or name only they have.</summary>
    public TacticalBody? BodyNamed(string word)
    {
        if (Body(word) is TacticalBody named)
        {
            return named;
        }

        List<TacticalBody> called = [.. _bodies.Values.Where(body => body.IsPerson && Characters.Find(body.Id) is Character who && IsCalled(who, word))];
        return called.Count == 1 ? called[0] : null;
    }

    private static bool IsCalled(Character who, string word) =>
        word.Equals(who.Name, StringComparison.OrdinalIgnoreCase)
        || (who.Template is Definition template && word.Equals(ActiveActor.ShortNameOf(template), StringComparison.OrdinalIgnoreCase));

    /// <summary>What <paramref name="body"/> is called where a mover is named.</summary>
    private static string MoverOf(TacticalBody body) => body.IsPerson ? $"character:{body.Id}" : $"body:{body.Id}";

    /// <summary>Whether someone goes about their day now: their behavior, if they run one, has them patrol, and nothing else keeps them.</summary>
    private bool OnTheirRound(TacticalBody body) =>
        body.IsPerson && body.Motion is null && NowMs >= body.RestsUntilMs && !Acting(body) && !IsBodyDown(body) && Patrols(body);

    /// <summary>People on a grid who aren't doing anything else take the next step of their day: their schedule, wandering, patrol or chase.</summary>
    private void WalkPeople()
    {
        List<TacticalBody> walkers = [.. _bodies.Values.Where(OnTheirRound).OrderBy(body => body.WaitOrder ?? long.MaxValue).ThenBy(body => body.Id, StringComparer.Ordinal)];
        if (IsContinuous || walkers.Count == 0)
        {
            return;
        }

        AreaActors.CellOccupancy taken = _context.Runner.Actors.Occupied(_bodies.Values.Where(body => !PlacementOf(body).Party).Select(body => (body.X, body.Y)));
        AreaMap map = _context.Runner.Grid.Map(Area);
        foreach (TacticalBody body in walkers)
        {
            BodyPlacement placement = PlacementOf(body);
            Character who = Characters.Find(body.Id)!;
            DiceRoller dice = _context.Dice.Keyed(Campaign.Seed, $"tactics.round:{Area.QualifiedId}:{body.Id}:{NowMs}");
            body.RestsUntilMs = NowMs + ((long)placement.StepMs * Math.Max(1, BehaviorCapability.Of(who).ActsEveryTurns));
            if (_context.Runner.Actors.NextStep(who, taken, dice) is not (int X, int Y) next)
            {
                continue;
            }

            Facing way = Ways.First(way => map.StepFrom(body.X, body.Y, way) == next);
            if (StartStep(body, way, "step", way) is string why && body.WaitOrder is null)
            {
                body.WaitOrder = _state.NextWait++;
                _context.Emit(new BodyBlockedFact(Area.QualifiedId, body.Id, placement.Name, next.X, next.Y, why.TrimEnd('.'), NowMs));
            }
        }
    }

    /// <summary>Someone in a continuous area who runs no tactical_behavior goes about their day.</summary>
    private void ThinkRound(TacticalBody body)
    {
        BehaviorMind mind = body.Mind ??= new BehaviorMind { State = RoundState.Name, SinceMs = NowMs, NextMs = NowMs };
        if (NowMs < mind.NextMs)
        {
            return;
        }

        mind.NextMs = NowMs + RoundThinkMs;
        if (!Acting(body))
        {
            WalkRound(body, mind, RoundThinkMs / 1000.0);
        }
    }

    /// <summary>Someone in a continuous area walks on toward wherever their day has them go, and may start talking when that brings them beside the party.</summary>
    private void WalkRound(TacticalBody body, BehaviorMind mind, double seconds)
    {
        Character who = Characters.Find(body.Id)!;
        BodyPlacement placement = PlacementOf(body);
        SpatialVec3 from = WorldPosOf(body);
        double pace = 1.0 / Math.Max(1, BehaviorCapability.Of(who).ActsEveryTurns);
        AreaActors.Errand errand = _context.Runner.Actors.ErrandOf(who, cell => Math.Sqrt(Math.Pow(cell.X + 0.5 - from.X, 2) + Math.Pow(cell.Y + 0.5 - from.Y, 2)) <= Arrived);
        if (errand.Wanders)
        {
            DoContinuousWander(body, placement, RoundState with { Radius = errand.Radius ?? 0, SpeedScale = pace, PauseMinMs = 1200, PauseMaxMs = 3500 }, mind, seconds);
        }
        else if (errand.Goal is (int X, int Y) goal)
        {
            WorldPoint to = errand.AfterParty && Setup.Party is BodyPlacement party && Body(party.Id) is TacticalBody after
                ? new WorldPoint(Area.QualifiedId, WorldPosOf(after).X, WorldPosOf(after).Y, WorldPosOf(after).Z)
                : new WorldPoint(Area.QualifiedId, goal.X + 0.5, goal.Y + 0.5, _context.Runner.Grid.GroundAt(Area, goal.X + 0.5, goal.Y + 0.5));
            if (!errand.AfterParty || DistanceToPartyFrom(from) > Beside * 0.8)
            {
                StepContinuousBody(body, to, toward: true, stepSeconds: seconds, speedScale: pace, avoidHazards: true);
            }
        }

        if (!Over && _bodies.ContainsKey(body.Id) && DistanceToPartyFrom(from) > Beside && DistanceToPartyFrom(WorldPosOf(body)) <= Beside)
        {
            _context.Runner.Actors.Meet(_context.Dice, _context.FactSink, body.Id, beside: true);
        }
    }

    private double DistanceToPartyFrom(SpatialVec3 at)
    {
        if (Setup.Party is not BodyPlacement party || Body(party.Id) is not TacticalBody body)
        {
            return double.MaxValue;
        }

        SpatialVec3 there = WorldPosOf(body);
        return Math.Sqrt(Math.Pow(there.X - at.X, 2) + Math.Pow(there.Y - at.Y, 2));
    }

    /// <summary>On a grid, someone now beside the party who starts talking by themselves does so: <paramref name="arrived"/>, or anyone when the party did the arriving.</summary>
    private void Meet(TacticalBody arrived)
    {
        if (!Over && !IsContinuous && _bodies.ContainsKey(arrived.Id) && (arrived.IsPerson || PlacementOf(arrived).Party))
        {
            _context.Runner.Actors.Meet(_context.Dice, _context.FactSink, arrived.IsPerson ? arrived.Id : null);
        }
    }

    /// <summary>Someone whose dead body can no longer be searched is on no map any more. Whoever is only down lies on where they fell.</summary>
    private void Depart(Character who)
    {
        if (who.Durable.Dead)
        {
            Characters.Place(who, null);
        }
    }
}
