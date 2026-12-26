using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using static RustyTales.Core.Domains.Flows.FlowFields;
using static RustyTales.Core.Domains.Flows.FlowsDomain;

namespace RustyTales.Core.Domains.Flows;

/// <summary>The front of the charge of a <c>blast</c> event came to someone.</summary>
/// <param name="Body">"party", the body's ID in the area's tactics or the character's ID.</param>
/// <param name="Pressure">Kilopascals over the air outside.</param>
/// <param name="Wind">World units a second.</param>
public sealed record BlastHitFact(string Area, string Event, string Body, double Pressure, double Wind, decimal Damage, long AtMs) : PlayFact
{
    public override string Kind => "blast_hit";

    public override (string Key, object Value)? Details => ("blast_hit", new
    {
        area = Area,
        @event = Event,
        body = Body,
        pressure = Math.Round(Pressure, 1),
        wind = Math.Round(Wind, 1),
        damage = Damage,
        at_ms = AtMs,
    });

    public override string Describe() => $"A front of {Pressure:0} kPa comes to {Body}{(Damage > 0 ? $" and does {Damage:0.##} damage" : string.Empty)}.";
}

/// <summary>A current ran through someone.</summary>
/// <param name="Body">"party", the body's ID in the area's tactics or the character's ID.</param>
/// <param name="Distance">How far it came to them, in world units.</param>
public sealed record ShockHitFact(string Area, string Body, double Distance, long AtMs) : PlayFact
{
    public override string Kind => "shock_hit";

    public override (string Key, object Value)? Details => ("shock_hit", new { area = Area, body = Body, distance = Math.Round(Distance, 1), at_ms = AtMs });

    public override string Describe() => $"The current runs through {Body}.";
}

/// <summary>Charges and currents: what goes off, whom it comes to and how far it throws them.</summary>
internal static class Blows
{
    /// <summary>World units a second at which someone is thrown at the most: about five units far.</summary>
    private const double FastestThrown = 8;

    /// <summary>World units a second from which someone is thrown, and under which they stand again.</summary>
    private const double SlowestThrown = 0.4;

    /// <summary>World units a second by which someone sliding over a floor slows in each second.</summary>
    private const double Drag = 6;

    private const double MillisecondsPerSecond = 1000;

    /// <summary>How long a struck charge stays tracked so a squad leader swap trades its <see cref="BlastCharge.Struck"/> entries.</summary>
    private const long ChargeMemoryMs = 30_000;

    /// <summary>The <c>blasts</c> block of an area's flows.</summary>
    internal static Field Block { get; } = new(
        "blasts",
        new ObjectKind(
        [
            new("throws", new NumberKind(), false, $"How many times as hard as it would one throws loose things and people (default {AreaFlows.DefaultThrows})."),
            new("volume", new NumberKind(), false, "How loud a charge bangs (default 1). It bangs by itself, deeper and longer the more it is, late over a distance and dull through walls. 0 is silent, for a module that plays a sound of its own on the blast event."),
            new("hurts", new ObjectKind(
            [
                new("from", new NumberKind(), false, $"The kilopascals over the air outside from which a front hurts (default {AreaFlows.DefaultBlastHurts}, which knocks down)."),
                new("full", new NumberKind(), false, $"Those from which it does all of the event's damage (default {AreaFlows.DefaultBlastFull}); between the two it does a share."),
            ]), false, "What a front does to whoever it comes to."),
        ]),
        false,
        "Charges. Present, even empty, when blast events with a \"charge\" run through the area's rooms. Voxels break when the area's voxels are breakable and their surface says what it \"stands\"; so do its shut doors, locked ones only with \"blasts\".");

    private static readonly Field ReachField = new("reach", new NumberKind(), true, "How far it runs, in world units.");

    /// <summary>A <c>shock</c> event: a current through water and what conducts.</summary>
    internal static DefinitionType ShockEvent { get; } = new(
        "shock",
        "Lets a current run from a place through water and the surfaces with \"conducts\", and runs operations on everyone whose feet it comes to: a cable in a flooded cellar, a lightning bolt. Only where the party is, in an area with \"flows\".",
        [
            new("pos", PointKind, false, "Where it starts, [x, y, z] in world units. Without it, where a shot last struck the world, where a body fell or was struck, else where the party stands."),
            ReachField,
            new("operations", new ListKind(new OperationKind(TacticsTargeting.Reads, TacticsTargeting.Operations)), false, "Operations run on everyone it comes to."),
            new("text", new TextKind(), false, "Narration emitted with it."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "cable_falls", "kind": "shock", "pos": [4.5, 3.5, 0.1], "reach": 9, "operations": [{ "op": "damage", "amount": "2d6", "damage_type": "electric" }], "text": "The cable falls into the water." }""");

    internal static DefinitionType ShockOp { get; } = new(
        "shock",
        "Lets a current run from a place through water and the surfaces with \"conducts\", and runs inline operations on everyone whose feet it comes to. Only where the party is, in an area with \"flows\".",
        [
            new("pos", PointKind, true, "Where it starts, [x, y, z] in world units (east, south, up)."),
            ReachField,
            new("operations", new ListKind(new TypeNameKind("InlineOp", "inline campaign-safe operation")), false, "Inline operations run on everyone it comes to, in order."),
        ],
        """{ "op": "shock", "pos": [4.5, 3.5, 0.1], "reach": 9, "operations": [{ "op": "damage", "amount": "2d6" }] }""");

    internal static void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", ShockEvent, RunShock));
        domain.ScriptOperation(new ScriptOperation(ShockOp, ApplyShock));
        domain.EventPoint(FlowHooks.BlastHit);
        domain.Fact("blast_hit", "The front of a charge came to someone: how hard, and the damage it did.");
        domain.Fact("shock_hit", "A current that a shock let run came to someone, and how far it came.");
        domain.ClockStep(new ClockStep(ClockPhase.Movement, "flows.thrown", (context, tick) => Throw(CampaignContext.Of(context), tick)));
        domain.ClockStep(new ClockStep(ClockPhase.Events, "flows.fronts", (context, _) => Strike(CampaignContext.Of(context))));
    }

    /// <summary>Reports what is wrong with the blasts of an area's <paramref name="flows"/>.</summary>
    internal static void Check(JsonElement flows, Action<string, string> problem)
    {
        if (!flows.TryGetProperty("blasts", out JsonElement blasts))
        {
            return;
        }

        if (blasts.OptionalDouble("throws") is < 0)
        {
            problem("$.flows.blasts.throws", "throws is 0 (nothing is thrown) or more.");
        }

        if (blasts.OptionalDouble("volume") is < 0)
        {
            problem("$.flows.blasts.volume", "volume is 0 (silent) or more.");
        }

        if (blasts.TryGetProperty("hurts", out JsonElement hurts) && (hurts.OptionalDouble("full") ?? AreaFlows.DefaultBlastFull) <= (hurts.OptionalDouble("from") ?? AreaFlows.DefaultBlastHurts))
        {
            problem("$.flows.blasts.hurts", "A front does all of the damage at \"full\" kilopascals, which are more than those it hurts \"from\".");
        }
    }

    /// <summary>Reports what is wrong with the charge of a blast event.</summary>
    internal static void CheckCharge(IDefinition evt, Action<string, string> report)
    {
        if (evt.Json.TryGetProperty("charge", out JsonElement charge) && charge.GetProperty("kilograms").GetDouble() <= 0)
        {
            report("$.charge.kilograms", "A charge weighs more than 0 kilograms.");
        }
    }

    /// <summary>
    /// Gives the charge of a <c>blast</c> event to the host, whose fronts then come to whom they come to. False where the
    /// event has none or the host runs none here: the event does it all by its radius.
    /// </summary>
    internal static bool SetOff(CampaignContext context, Definition area, Definition evt, WorldPoint at, string? by)
    {
        if (!evt.Json.TryGetProperty("charge", out JsonElement charge) || AreaFlows.Of(area)?.Blasts is null || In(context.Runner, area) is null)
        {
            return false;
        }

        double kilograms = charge.GetProperty("kilograms").GetDouble();
        AreaFlowState state = StateOf(context.State).For(area);
        BlastCharge created = new(evt, at, by, kilograms, charge.OptionalDouble("smoke") ?? 0, charge.OptionalDouble("lights") ?? 0, SeedOf(context))
        {
            SelfOccupant = by is not null && context.World()?.IsParty(by) == true ? GridWorld.Party : by,
        };
        state.Charges.Add(created);
        RememberCharge(state, created, context.Campaign.Clock.ElapsedMs);
        context.Emit(new BlastFact(area.QualifiedId, at.X, at.Y, at.Z, evt.Json.GetProperty("radius").GetDouble(), [], context.Campaign.Clock.ElapsedMs, kilograms));
        return true;
    }

    /// <summary>A <c>blast</c> event in an area without a fight: its charge goes off, and without one nothing does.</summary>
    internal static void SetOffWithoutBodies(CampaignContext context, Definition evt)
    {
        Definition area = context.Campaign.Area;
        if (PlaceOf(context, area, evt, "origin") is WorldPoint at)
        {
            SetOff(context, area, evt, at, null);
        }
    }

    /// <summary>Where an event happens: at the place it names, else where the last shot struck or someone fell, else where the party stands.</summary>
    private static WorldPoint? PlaceOf(CampaignContext context, Definition area, Definition evt, string field)
    {
        if (evt.Json.TryGetProperty(field, out JsonElement named))
        {
            (double x, double y, double z) = FlowBox.Point(named);
            return new WorldPoint(area.QualifiedId, x, y, z);
        }

        if (context.World() is TacticalWorld world)
        {
            SpatialVec3 at = world.OriginOf(evt, field).Origin;
            return new WorldPoint(area.QualifiedId, at.X, at.Y, at.Z);
        }

        foreach ((string who, WorldPoint feet) in Everyone(context.Runner, area))
        {
            if (who == GridWorld.Party)
            {
                return feet with { Z = feet.Z + ChestHeight };
            }
        }

        return null;
    }

    /// <summary>
    /// The player goes on as the companion in the body <paramref name="taken"/>, and whom they were stays in the body
    /// <paramref name="left"/>: each keeps their own blast hit history, pending fronts, winds and active throw.
    /// </summary>
    internal static void Trade(CampaignContext campaign, Definition area, string taken, string left)
    {
        if (StateOf(campaign.State).Areas.GetValueOrDefault(area.QualifiedId) is not AreaFlowState state)
        {
            return;
        }

        static string Swap(string occupant, string taken, string left) =>
            occupant == GridWorld.Party ? left : occupant == taken ? GridWorld.Party : occupant;

        HashSet<BlastCharge> charges = new(ReferenceEqualityComparer.Instance);
        foreach (BlastCharge charge in state.Charges)
        {
            charges.Add(charge);
        }

        foreach ((BlastCharge charge, _) in state.StruckCharges)
        {
            charges.Add(charge);
        }

        for (int i = 0; i < state.Fronts.Count; i++)
        {
            BlastFront front = state.Fronts[i];
            charges.Add(front.Charge);
            string swapped = Swap(front.Occupant, taken, left);
            if (swapped != front.Occupant)
            {
                state.Fronts[i] = front with { Occupant = swapped };
            }
        }

        for (int i = 0; i < state.Pushes.Count; i++)
        {
            BlastPush push = state.Pushes[i];
            charges.Add(push.Charge);
            string swapped = Swap(push.Occupant, taken, left);
            if (swapped != push.Occupant)
            {
                state.Pushes[i] = push with { Occupant = swapped };
            }
        }

        TacticalWorld? world = campaign.World();
        foreach (BlastCharge charge in charges)
        {
            if (charge.SelfOccupant is string self)
            {
                if (self != GridWorld.Party && world?.IsParty(self) == true)
                {
                    self = GridWorld.Party;
                }

                charge.SelfOccupant = Swap(self, taken, left);
            }

            if (charge.Struck.Count == 0)
            {
                continue;
            }

            bool leaderWas = charge.Struck.Remove(GridWorld.Party, out (bool Hurt, double Share) leaders);
            bool companionWas = charge.Struck.Remove(taken, out (bool Hurt, double Share) companions);
            if (leaderWas)
            {
                charge.Struck[left] = leaders;
            }

            if (companionWas)
            {
                charge.Struck[GridWorld.Party] = companions;
            }
        }

        if (state.Thrown.Count > 0)
        {
            bool leaderWas = state.Thrown.Remove(GridWorld.Party, out (double X, double Y) leaders);
            bool companionWas = state.Thrown.Remove(taken, out (double X, double Y) companions);
            if (leaderWas)
            {
                state.Thrown[left] = leaders;
            }

            if (companionWas)
            {
                state.Thrown[GridWorld.Party] = companions;
            }
        }
    }

    private static void RememberCharge(AreaFlowState state, BlastCharge charge, long nowMs)
    {
        state.StruckCharges.RemoveAll(entry => nowMs - entry.SeenMs > ChargeMemoryMs);
        for (int i = 0; i < state.StruckCharges.Count; i++)
        {
            if (ReferenceEquals(state.StruckCharges[i].Charge, charge))
            {
                state.StruckCharges[i] = (charge, nowMs);
                return;
            }
        }

        state.StruckCharges.Add((charge, nowMs));
    }

    /// <summary>Does what the fronts do that came to someone since the last step.</summary>
    private static void Strike(CampaignContext context)
    {
        Definition area = context.Campaign.Area;
        if (AreaFlows.Of(area)?.Blasts is not BlastRules rules || !StateOf(context.State).Areas.TryGetValue(area.QualifiedId, out AreaFlowState? state) || state.Fronts.Count == 0)
        {
            return;
        }

        List<(string Occupant, BlastFront Front)> fronts = [.. state.Fronts.Select(front => (front.Occupant, front))];
        state.Fronts.Clear();
        foreach ((string who, BlastFront front) in InTurn(context, area, fronts))
        {
            Definition evt = front.Charge.Event;
            double share = rules.Share(front.Pressure);
            bool hurts = share > 0;
            bool came = front.Charge.Struck.TryGetValue(who, out (bool Hurt, double Share) prior);
            bool growing = front.Before > 0;
            double paidShare = growing ? Math.Max(prior.Share, rules.Share(front.Before)) : 0;
            if (Spares(context, front.Charge, who))
            {
                continue;
            }

            if (growing)
            {
                if (hurts ? share <= paidShare : came || front.Wind < BlastRules.ThrowingWind)
                {
                    continue;
                }
            }
            else if (hurts ? prior.Hurt : came || front.Wind < BlastRules.ThrowingWind)
            {
                continue;
            }

            long now = context.Campaign.Clock.ElapsedMs;
            bool alreadyHurt = prior.Hurt;
            front.Charge.Struck[who] = (hurts || alreadyHurt, Math.Max(prior.Share, share));
            RememberCharge(state, front.Charge, now);
            decimal damage = hurts ? HurtByBlast(context, who, evt, share, paidShare, runOperations: !alreadyHurt, front.Charge.RolledWhole) : 0;
            context.Emit(new BlastHitFact(area.QualifiedId, evt.QualifiedId, who, front.Pressure, front.Wind, damage, now));
            context.Raise(FlowHooks.BlastHit, new BlastHitRaised(area.QualifiedId, evt.QualifiedId, who, front.Charge.By ?? string.Empty, front.Pressure, front.Wind, damage, now));
        }
    }

    /// <summary>Whether a charge does nothing to who was its own body.</summary>
    private static bool Spares(CampaignContext context, BlastCharge charge, string occupant) =>
        charge.SelfOccupant is string self
        && charge.Event.Json.OptionalBoolean("hits_self") == false
        && (self == occupant || (occupant == GridWorld.Party && context.World()?.IsParty(self) == true));

    private static decimal HurtByBlast(CampaignContext context, string occupant, Definition evt, double share, double beforeShare, bool runOperations, Dictionary<string, decimal> rolledWhole)
    {
        if (context.World() is TacticalWorld world && world.Holds(occupant))
        {
            return world.HurtByBlast(occupant, evt, share, beforeShare, runOperations, rolledWhole);
        }

        decimal all = 0;
        bool anyFell = false;
        foreach (Characters.Character member in Fires.WithoutBody(context, occupant))
        {
            (decimal dealt, bool fell) = TacticalWorld.BlastDamage(context, evt, member, member.ToLiveCreature(), member.Name, share, beforeShare, rolledWhole);
            all += dealt;
            anyFell |= fell || (runOperations && evt.Json.TryGetProperty("operations", out _) && context.RunOperations(evt, "$.operations", member, null));
        }

        Fires.AfterFalls(context, anyFell);
        return all;
    }

    /// <summary>Moves on those whom the air of a charge drives, until they stand again or something stops them. On a grid nobody is moved.</summary>
    private static void Throw(CampaignContext context, ClockTick tick)
    {
        Definition area = context.Campaign.Area;
        if (!StateOf(context.State).Areas.TryGetValue(area.QualifiedId, out AreaFlowState? state) || (state.Thrown.Count == 0 && state.Pushes.Count == 0))
        {
            return;
        }

        foreach (BlastPush push in state.Pushes.Where(push => ContinuousAreaConfig.IsContinuous(area) && !Spares(context, push.Charge, push.Occupant)))
        {
            (double wasX, double wasY) = state.Thrown.GetValueOrDefault(push.Occupant);
            (double x, double y) = (wasX + push.X, wasY + push.Y);
            double slowed = FastestThrown / Math.Max(FastestThrown, Math.Sqrt((x * x) + (y * y)));
            state.Thrown[push.Occupant] = (x * slowed, y * slowed);
        }

        state.Pushes.Clear();

        double seconds = tick.StepMs / MillisecondsPerSecond;
        foreach ((string who, (double x, double y)) in state.Thrown.ToList())
        {
            state.Thrown.Remove(who);
            double speed = Math.Sqrt((x * x) + (y * y)), left = speed - (Drag * seconds);
            if (speed < SlowestThrown)
            {
                continue;
            }

            bool goesOn = who == GridWorld.Party
                ? ContinuousWorldDomain.Shove(context, (x, y), seconds)
                : context.World()?.Shove(who, (x, y), seconds) == true;
            if (goesOn && left >= SlowestThrown)
            {
                state.Thrown[who] = (x * left / speed, y * left / speed);
            }
        }
    }

    private static IDefinition? RunShock(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition shock = (Definition)evt;
        Definition area = campaign.Campaign.Area;
        if (shock.Json.OptionalText("text") is { Length: > 0 } text)
        {
            context.Emit(new TextFact(text));
        }

        if (PlaceOf(campaign, area, shock, "pos") is WorldPoint from)
        {
            Shock(campaign, area, from, shock.Json.GetProperty("reach").GetDouble(), shock.Json.TryGetProperty("operations", out _) ? shock : null);
        }

        return campaign.Next(shock, "$.next");
    }

    private static void ApplyShock(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = campaign.Campaign.Area;
        (double x, double y, double z) = FlowBox.Point(json.GetProperty("pos"));
        Shock(
            campaign,
            area,
            new WorldPoint(area.QualifiedId, x, y, z),
            json.GetProperty("reach").GetDouble(),
            json.TryGetProperty("operations", out JsonElement operations) ? RpgScriptsDomain.InlineOperations(campaign, operations.GetRawText()) : null);
    }

    private static void Shock(CampaignContext context, Definition area, WorldPoint from, double reach, Definition? operations)
    {
        if (In(context.Runner, area) is not IAreaFlows flows)
        {
            return;
        }

        List<(string Id, WorldPoint Feet)> all = [.. Everyone(context.Runner, area)];
        IReadOnlyList<double?> distances = flows.Shock(from, reach, [.. all.Select(one => one.Feet)]);
        List<(string Id, double Distance)> reached = [.. all.Zip(distances).Where(one => one.Second is not null).Select(one => (one.First.Id, one.Second!.Value))];
        foreach ((string who, double distance) in InTurn(context, area, reached))
        {
            context.Emit(new ShockHitFact(area.QualifiedId, who, distance, context.Campaign.Clock.ElapsedMs));
            if (operations is not null)
            {
                Fires.OperateOn(context, who, operations, "$.operations");
            }
        }
    }
}
