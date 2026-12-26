using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>What reaches bodies through the air, the flames and the water of the area, and not from another body's hand.</summary>
internal sealed partial class TacticalWorld
{
    /// <summary>
    /// Where an event with no place of its own happens: at <paramref name="field"/> if it has it, else where a shot last
    /// struck the world, where a body fell or was struck, else where the party stands. With it, the body it was, if any.
    /// </summary>
    internal (SpatialVec3 Origin, string? Body) OriginOf(Definition evt, string field)
    {
        if (evt.Json.TryGetProperty(field, out JsonElement at))
        {
            return (new SpatialVec3(at[0].GetDouble(), at[1].GetDouble(), at[2].GetDouble()), null);
        }

        if (_state.LastWorldHitPos is SpatialVec3 struckWorld)
        {
            return (struckWorld, null);
        }

        if (_state.LastDefeatedPos is SpatialVec3 fell)
        {
            return (fell, _state.LastDefeatedBodyId);
        }

        TacticalBody? body = (_state.Struck is string struck ? Body(struck) : null) ?? Of(GridWorld.Party);
        if (body is null)
        {
            return (default, null);
        }

        WorldPoint centre = CenterPointOf(body);
        return (new SpatialVec3(centre.X, centre.Y, centre.Z), body.Id);
    }

    /// <summary>The body an occupant of the world is, by the ID the world knows it by.</summary>
    private TacticalBody? Of(string occupant) =>
        occupant == GridWorld.Party ? _bodies.Values.FirstOrDefault(body => PlacementOf(body).Party) : Body(occupant);

    /// <summary>Whether the body with that ID is the party's.</summary>
    internal bool IsParty(string body) => Of(GridWorld.Party)?.Id == body;

    /// <summary>Whether <paramref name="occupant"/> has a body in this fight.</summary>
    internal bool Holds(string occupant) => Of(occupant) is not null;

    /// <summary>Whether anyone in the body of <paramref name="occupant"/> still stands.</summary>
    internal bool Stands(string occupant) => Of(occupant) is TacticalBody body && !IsBodyDown(body);

    /// <summary>How tall the body of <paramref name="occupant"/> is, or null without one.</summary>
    internal double? HeightOf(string occupant) => Of(occupant) is TacticalBody body ? PlacementOf(body).Height : null;

    /// <summary>Runs operations on everyone in a body who still stands, and lets fall whom they leave down.</summary>
    internal void OperateOn(string occupant, Definition owner, string path)
    {
        if (Of(occupant) is not TacticalBody body)
        {
            return;
        }

        foreach (Actor actor in Standing(body))
        {
            if (actor.Member is Character member && _context.RunOperations(owner, path, member, null))
            {
                Fall(actor, null);
            }
        }
    }

    /// <summary>What a blast does to everyone in a body: that share of its damage, then its operations. Returns the damage done.</summary>
    internal decimal HurtByBlast(string occupant, Definition evt, double share, double beforeShare = 0, bool runOperations = true, IDictionary<string, decimal>? rolledWhole = null) =>
        Of(occupant) is TacticalBody body ? HurtByBlast(body, evt, share, beforeShare, runOperations, rolledWhole) : 0;

    private decimal HurtByBlast(TacticalBody body, Definition evt, double share, double beforeShare = 0, bool runOperations = true, IDictionary<string, decimal>? rolledWhole = null)
    {
        if (Over || !_bodies.ContainsKey(body.Id))
        {
            return 0;
        }

        BodyPlacement placement = PlacementOf(body);
        decimal all = 0;
        foreach (Actor actor in Standing(body))
        {
            if (actor.Member is not Character struck || SelfOf(actor) is not Creature creature)
            {
                continue;
            }

            (decimal dealt, bool fell) = BlastDamage(_context, evt, struck, creature, actor.Name, share, beforeShare, rolledWhole);
            all += dealt;
            if (!fell && runOperations && evt.Json.TryGetProperty("operations", out _))
            {
                fell = _context.RunOperations(evt, "$.operations", struck, null);
            }

            if (fell)
            {
                Fall(actor, null);
            }
            else if (dealt > 0 && !Over && _bodies.ContainsKey(body.Id))
            {
                HandleMemberDamaged(body, placement, actor, null, dealt);
            }
        }

        return all;
    }

    /// <summary>Those of a body who are still up as each one's turn comes: what befalls one may end the fight or take the body away.</summary>
    private IEnumerable<Actor> Standing(TacticalBody body)
    {
        foreach (Actor actor in ActorsOf(body).Where(actor => !Down(actor)).ToList())
        {
            if (Over || !_bodies.ContainsKey(body.Id))
            {
                yield break;
            }

            yield return actor;
        }
    }

    /// <summary>A share of a blast's damage to one character, through what they wear. Returns what they lost, and whether they fell.</summary>
    internal static (decimal Dealt, bool Fell) BlastDamage(CampaignContext context, Definition evt, Character struck, Creature creature, string name, double share, double beforeShare = 0, IDictionary<string, decimal>? rolledWhole = null)
    {
        if (!evt.Json.TryGetProperty("damage", out _))
        {
            return (0, false);
        }

        string? type = evt.Json.OptionalText("damage_type");
        Definition track = evt.Json.TryGetProperty("track", out _) ? (Definition)context.Definitions.Reference(evt, "$.track") : context.PrimaryTrack;
        Evaluator evaluator = new(context.Rules, context.Dice);
        decimal damage = CampaignRunner.Located(evt, "$.damage", () =>
        {
            decimal whole;
            if (rolledWhole is not null && rolledWhole.TryGetValue(struck.Id, out decimal retained))
            {
                whole = retained;
            }
            else
            {
                whole = Math.Max(0m, evaluator.Evaluate(context.Rules.Expression(evt, "$.damage"), context.Runner.Operations.Scope(creature)).Number);
                if (rolledWhole is not null)
                {
                    rolledWhole[struck.Id] = whole;
                }
            }

            decimal now = Scaled(whole, share);
            decimal before = Scaled(whole, beforeShare);
            if (type is not null)
            {
                if (now > 0)
                {
                    now = evaluator.AdjustDamage(creature, null, type, now);
                }

                if (before > 0)
                {
                    before = evaluator.AdjustDamage(creature, null, type, before);
                }
            }

            return Math.Max(0m, now - before);

            static decimal Scaled(decimal amount, double fraction) =>
                fraction <= 0 ? 0m : fraction < 1 ? decimal.Floor(amount * (decimal)fraction) : amount;
        });
        if (damage <= 0)
        {
            return (0, false);
        }

        TrackOperations.TrackDamageResult result = TrackOperations.DamageWithAbsorption(context.Rules, evaluator, creature, track, damage, type);
        int member = context.Campaign.Party.IndexOf(struck) + 1;
        foreach ((Definition shield, decimal absorbed, decimal left) in result.Absorbed)
        {
            context.Emit(new SceneDamageFact(member, name, shield, absorbed, left, type));
        }

        context.Emit(new SceneDamageFact(member, name, track, result.PrimaryApplied, result.PrimaryRemaining, type));
        context.Runner.NoteFalls([struck], context.Dice, context.FactSink);
        return (result.PrimaryApplied, Combat.DefeatedRule.Holds(context.Rules, struck));
    }

    /// <summary>
    /// Moves a body that a blast threw, as fast as <paramref name="speed"/> for <paramref name="seconds"/>, as far as the
    /// area lets it. False when something stopped it.
    /// </summary>
    internal bool Shove(string occupant, (double X, double Y) speed, double seconds)
    {
        if (Of(occupant) is not TacticalBody body || _context.Runner.SpatialBackend is null)
        {
            return false;
        }

        double pace = Math.Sqrt((speed.X * speed.X) + (speed.Y * speed.Y));
        SpatialStepCommand command = new(
            Forward: 1,
            Strafe: 0,
            HeadingYawRadians: Math.Atan2(speed.X, -speed.Y),
            Vertical: 0,
            JumpPressed: false,
            JumpHeld: false,
            Crouch: false,
            Flying: PlacementOf(body).Flying,
            FlightSpeed: pace,
            FlightAcceleration: pace / seconds,
            FlightDrag: 0,
            StepSeconds: seconds);
        if (Moved(body, command, body.NavContinuation, pace) is not { Refusal: null } result)
        {
            return false;
        }

        body.NavContinuation = result.Continuation;
        return !result.BlockedHorizontal;
    }

    /// <summary>Takes along whoever stands in a current, for <paramref name="seconds"/>, and lets fall whom it took over an edge.</summary>
    internal void Carry(double seconds)
    {
        // Asking the Engine for a way out for someone stuck can take 70 ms, too long to do on every step of the clock.
        const long stuckRetryMs = 500;
        // Whoever a wall or the others hold need not be asked for on every one either.
        const long heldRetryMs = 200;
        const double held = 1e-4;
        if (_context.Runner.SpatialBackend is null)
        {
            return;
        }

        foreach (TacticalBody body in _bodies.Values.ToList())
        {
            BodyPlacement placement = PlacementOf(body);
            if (placement.Party || placement.Flying || NowMs < body.CarriedAgainMs)
            {
                continue;
            }

            bool falls = body.CarriedContinuation is { HasData: true, Grounded: false };
            SpatialVec3 from = WorldPosOf(body);
            Flows.Footing footing = HeldUp(body, FootingAt(from), seconds);
            if ((!footing.Carried && !falls) || !ActorsOf(body).Any(actor => !Down(actor)))
            {
                body.CarriedContinuation = default;
                continue;
            }

            SpatialStepCommand command = new(
                Forward: 0,
                Strafe: 0,
                HeadingYawRadians: 0,
                Vertical: 0,
                JumpPressed: false,
                JumpHeld: false,
                Crouch: false,
                Flying: false,
                FlightSpeed: 0,
                FlightAcceleration: 0,
                FlightDrag: 0,
                StepSeconds: seconds,
                Along: falls ? default : new SpatialVec3(footing.AlongX, 0, footing.AlongY));
            SpatialStepResult result = Moved(body, command, body.CarriedContinuation, placement.EffectiveMoveSpeed, intoOthers: falls);
            body.CarriedContinuation = result.Refusal is null ? result.Continuation : default;
            SpatialVec3 to = WorldPosOf(body);
            bool stays = Math.Abs(to.X - from.X) < held && Math.Abs(to.Y - from.Y) < held && Math.Abs(to.Z - from.Z) < held;
            body.CarriedAgainMs = result.Refusal is not null ? NowMs + stuckRetryMs : stays ? NowMs + heldRetryMs : 0;
        }
    }

    /// <summary>
    /// What a current does with a body among others in the next <paramref name="seconds"/>: whoever stands in its way holds it
    /// up, so it slides past one of them and stops between two.
    /// </summary>
    internal Flows.Footing HeldUp(TacticalBody body, Flows.Footing footing, double seconds)
    {
        const double samePlace = 1e-3, slack = 1e-6;
        if (!footing.Carried)
        {
            return footing;
        }

        SpatialVec3 at = WorldPosOf(body);
        (double alongX, double alongY) = (footing.AlongX, footing.AlongY);
        List<(double X, double Y, double Room)> near = [];
        foreach ((SpatialVec3 there, double radii) in OthersNear(body, at, Math.Sqrt((alongX * alongX) + (alongY * alongY)) * seconds))
        {
            (double dx, double dy) = (there.X - at.X, there.Y - at.Y);
            double far = Math.Sqrt((dx * dx) + (dy * dy));
            if (far > samePlace)
            {
                near.Add((dx / far, dy / far, Math.Max(0, far - radii) / seconds));
            }
        }

        foreach ((double x, double y, double room) in near)
        {
            double tooFast = Math.Max(0, (alongX * x) + (alongY * y) - room);
            (alongX, alongY) = (alongX - (tooFast * x), alongY - (tooFast * y));
        }

        return near.Any(other => (alongX * other.X) + (alongY * other.Y) > other.Room + slack)
            ? footing with { AlongX = 0, AlongY = 0 }
            : footing with { AlongX = alongX, AlongY = alongY };
    }

    /// <summary>Whoever stands beside a body, level with it, with no more than <paramref name="room"/> between them, and how far apart touching puts the two.</summary>
    private IEnumerable<(SpatialVec3 At, double Radii)> OthersNear(TacticalBody body, SpatialVec3 at, double room)
    {
        BodyPlacement placement = PlacementOf(body);
        foreach (TacticalBody other in _bodies.Values)
        {
            BodyPlacement others = PlacementOf(other);
            SpatialVec3 there = WorldPosOf(other);
            double radii = placement.Radius + others.Radius;
            if (other != body && Apart(at, there) < radii + room
                && there.Z < at.Z + placement.Height && at.Z < there.Z + others.Height
                && !IsBodyDown(other))
            {
                yield return (there, radii);
            }
        }
    }

    private static double Apart(SpatialVec3 a, SpatialVec3 b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    /// <summary>The same of the party's own body, for the step its player takes.</summary>
    internal Flows.Footing PartyHeldUp(Flows.Footing footing, double seconds) =>
        Setup.Party is BodyPlacement placement && Body(placement.Id) is TacticalBody party ? HeldUp(party, footing, seconds) : footing;

    /// <summary>
    /// Steps a body as <paramref name="command"/> says, facing as it did, and moves it there unless the Engine refuses. Without
    /// <paramref name="intoOthers"/> it stays where it is too when that is further into someone, as a wall beside both can turn it.
    /// </summary>
    private SpatialStepResult Moved(TacticalBody body, SpatialStepCommand command, SpatialContinuation before, double pace, bool intoOthers = true)
    {
        BodyPlacement placement = PlacementOf(body);
        ContinuousAreaConfig config = _context.Runner.Continuous.ConfigOf(Area);
        ISpatialSession session = _context.Runner.Continuous.SyncPlaceCollision(Area, out IReadOnlyList<SpatialMovingMesh> movingMeshes);
        SpatialVec3 from = WorldPosOf(body);
        double halfHeight = placement.Height * 0.5;
        SpatialStepResult result = session.ProposeCharacterStep(
            new(from.X, from.Z + halfHeight, from.Y),
            before,
            command with { Sequence = ++body.NavSequence, MovingMeshes = movingMeshes },
            config.ToSessionOptions() with
            {
                Radius = (float)placement.Radius,
                Height = (float)placement.Height,
                WalkSpeed = (float)pace,
                StrafeSpeed = (float)pace,
                MaxSpeed = (float)pace,
            });
        if (result.Refusal is not null)
        {
            return result;
        }

        WorldPoint after = ContinuousWorld.FromEngineBodyCenter(Area.QualifiedId, result.PositionAfter, halfHeight);
        (double x, double y, double z) = (
            Math.Clamp(after.X, config.BoundsMin.X, config.BoundsMax.X),
            Math.Clamp(after.Y, config.BoundsMin.Y, config.BoundsMax.Y),
            Math.Clamp(after.Z, config.BoundsMin.Z, config.BoundsMax.Z));
        SpatialVec3 to = new(x, y, z);
        if (!intoOthers && OthersNear(body, to, room: 0).Any(other => Apart(to, other.At) < Apart(from, other.At)))
        {
            return result;
        }

        SetBodyWorldPose(body, x, y, z, YawOf(body));
        body.Taken = new(body.Taken.X + x - from.X, body.Taken.Y + y - from.Y, body.Taken.Z + z - from.Z);
        CommitContinuousBodyMovement(body, from, x, y, z);
        return result;
    }
}
