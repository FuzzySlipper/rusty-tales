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
    internal decimal HurtByBlast(string occupant, Definition evt, double share) =>
        Of(occupant) is TacticalBody body ? HurtByBlast(body, evt, share) : 0;

    private decimal HurtByBlast(TacticalBody body, Definition evt, double share)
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

            (decimal dealt, bool fell) = BlastDamage(_context, evt, struck, creature, actor.Name, share);
            all += dealt;
            if (!fell && evt.Json.TryGetProperty("operations", out _))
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
    internal static (decimal Dealt, bool Fell) BlastDamage(CampaignContext context, Definition evt, Character struck, Creature creature, string name, double share)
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
            decimal whole = Math.Max(0m, evaluator.Evaluate(context.Rules.Expression(evt, "$.damage"), context.Runner.Operations.Scope(creature)).Number);
            decimal scaled = share < 1 ? decimal.Floor(whole * (decimal)share) : whole;
            return type is not null && scaled > 0 ? evaluator.AdjustDamage(creature, null, type, scaled) : scaled;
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
        if (_context.Runner.SpatialBackend is null)
        {
            return;
        }

        foreach (TacticalBody body in _bodies.Values.ToList())
        {
            BodyPlacement placement = PlacementOf(body);
            if (placement.Party || placement.Flying || NowMs < body.CarriedAgainMs || !ActorsOf(body).Any(actor => !Down(actor)))
            {
                continue;
            }

            bool falls = body.CarriedContinuation is { HasData: true, Grounded: false };
            Flows.Footing footing = FootingAt(WorldPosOf(body));
            if (!footing.Carried && !falls)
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
            SpatialStepResult result = Moved(body, command, body.CarriedContinuation, placement.EffectiveMoveSpeed);
            body.CarriedContinuation = result.Refusal is null ? result.Continuation : default;
            body.CarriedAgainMs = result.Refusal is null ? 0 : NowMs + stuckRetryMs;
        }
    }

    /// <summary>Steps a body as <paramref name="command"/> says, facing as it did, and moves it there unless the Engine refuses.</summary>
    private SpatialStepResult Moved(TacticalBody body, SpatialStepCommand command, SpatialContinuation before, double pace)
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
        SetBodyWorldPose(body, x, y, z, YawOf(body));
        body.Taken = new(body.Taken.X + x - from.X, body.Taken.Y + y - from.Y, body.Taken.Z + z - from.Z);
        CommitContinuousBodyMovement(body, from, x, y, z);
        return result;
    }
}
