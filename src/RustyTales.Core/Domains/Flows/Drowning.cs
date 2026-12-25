using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;
using static RustyTales.Core.Domains.Flows.FlowsDomain;

namespace RustyTales.Core.Domains.Flows;

/// <summary>What happens to whoever has no air left.</summary>
/// <param name="AfterMs">How long someone holds their breath, in milliseconds.</param>
/// <param name="EveryMs">Milliseconds from one time it hurts them to the next.</param>
public sealed record DrowningRules(long AfterMs, long EveryMs)
{
    /// <summary>The operations it runs on them, in the area's definition.</summary>
    public const string OperationsPath = "$.flows.wading.drowns.operations";

    /// <summary>Seconds most people hold their breath while they move about.</summary>
    public const double DefaultAfter = 25;
    public const double DefaultEvery = 1;

    /// <summary>Whether it hurts someone in the step in which they come from <paramref name="wasMs"/> under water to <paramref name="nowMs"/>.</summary>
    public bool FallsDueBetween(long wasMs, long nowMs) =>
        nowMs >= AfterMs && (wasMs < AfterMs || (nowMs - AfterMs) / EveryMs != (wasMs - AfterMs) / EveryMs);

    /// <summary>The seconds of air left to someone who was under for so long.</summary>
    public decimal Left(long underMs) => Math.Max(0, AfterMs - underMs) / 1000m;
}

/// <summary>Whose head is under water, for how long, and what that does to them once their air is gone.</summary>
public static class Drowning
{
    /// <summary>The <c>drowns</c> field of an area's <c>flows.wading</c>.</summary>
    internal static Field Block { get; } = new(
        "drowns",
        new ObjectKind(
        [
            new("after", new NumberKind(), false, $"Seconds someone holds their breath (default {DrowningRules.DefaultAfter.ToString(CultureInfo.InvariantCulture)}). It all comes back as soon as their head is out."),
            new("every", new NumberKind(), false, $"Seconds from one time it hurts them to the next (default {DrowningRules.DefaultEvery.ToString(CultureInfo.InvariantCulture)})."),
            new("operations", new ListKind(new OperationKind(TacticsTargeting.Reads, TacticsTargeting.Operations)), true, "Operations run on everyone who has no air left, each time. With a \"damage_type\", a modifier that takes all of it makes a character, or the wearer of an item, one who needs no air; \"silent\" keeps each time out of the log."),
        ]),
        false,
        "What happens to whoever is under water for too long, the party and its foes alike: the party's head is as high as the area's \"eye_height\", another's at nine tenths of their body's height. The clock runs for them while turns are taken as well. Without it nobody drowns.");

    internal static void Register(DomainRegistration domain)
    {
        domain.EventPoint(FlowHooks.WentUnder);
        domain.EventPoint(FlowHooks.CameUp);
        domain.ClockStep(new ClockStep(ClockPhase.Events, "flows.breath", (context, tick) => Breathe(CampaignContext.Of(context), tick)));
    }

    /// <summary>Reports what is wrong with the <c>drowns</c> of an area's <paramref name="wading"/>.</summary>
    internal static void Check(JsonElement wading, Action<string, string> problem)
    {
        if (!wading.TryGetProperty("drowns", out JsonElement drowns))
        {
            return;
        }

        foreach (string field in (string[])["after", "every"])
        {
            if (drowns.OptionalDouble(field) is <= 0)
            {
                problem($"$.flows.wading.drowns.{field}", $"{field} is a time in seconds, above 0.");
            }
        }
    }

    /// <summary>Whether the party's eyes are under water, in an area where anyone drowns or not.</summary>
    public static bool PartyIsUnder(CampaignRunner runner)
    {
        Definition area = runner.State.Area;
        return In(runner, area) is IAreaFlows flows
            && AreaFlows.Of(area)?.Water is not null
            && Everyone(runner, area).Where(one => one.Id == GridWorld.Party).Any(party => IsUnder(null, flows, area, party.Id, party.Feet));
    }

    /// <summary>The seconds of air left to <paramref name="who"/>, or null where nobody drowns and for someone who isn't there.</summary>
    internal static decimal? Left(CampaignContext campaign, string who)
    {
        Definition area = campaign.Campaign.Area;
        return AreaFlows.Of(area)?.Wading.Drowns is DrowningRules rules && Everyone(campaign.Runner, area).Any(one => one.Id == who)
            ? rules.Left(StateOf(campaign.State).Areas.GetValueOrDefault(area.QualifiedId)?.Under.GetValueOrDefault(who) ?? 0)
            : null;
    }

    /// <summary>The player goes on as the companion in the body <paramref name="taken"/>, and whom they were stays in the body <paramref name="left"/>: each keeps the breath they have.</summary>
    internal static void Trade(CampaignContext campaign, Definition area, string taken, string left)
    {
        if (StateOf(campaign.State).Areas.GetValueOrDefault(area.QualifiedId)?.Under is not { Count: > 0 } under)
        {
            return;
        }

        bool leaderWas = under.Remove(GridWorld.Party, out long leaders), companionWas = under.Remove(taken, out long companions);
        if (leaderWas)
        {
            under[left] = leaders;
        }

        if (companionWas)
        {
            under[GridWorld.Party] = companions;
        }
    }

    /// <summary>Counts how long everyone's head has been under water, and hurts whoever has no air left when it is time to.</summary>
    private static void Breathe(CampaignContext campaign, ClockTick tick)
    {
        Definition area = campaign.Campaign.Area;
        DrowningRules? rules = AreaFlows.Of(area)?.Wading.Drowns;
        FlowState all = StateOf(campaign.State);
        foreach ((string id, AreaFlowState held) in all.Areas)
        {
            // Nobody holds their breath in an area the party has left, or in one where nobody drowns any more.
            if (id != area.QualifiedId || rules is null)
            {
                held.Under.Clear();
            }
        }

        if (rules is null || In(campaign.Runner, area) is not { Pending: false } flows)
        {
            return;
        }

        TacticalWorld? world = campaign.World();
        SortedDictionary<string, long> under = all.For(area).Under;
        List<(string Id, WorldPoint Feet)> everyone = [.. Everyone(campaign.Runner, area)];
        foreach (string gone in under.Keys.Except(everyone.Select(one => one.Id)).ToList())
        {
            under.Remove(gone);
        }

        foreach ((string who, WorldPoint feet) in everyone)
        {
            if (campaign.Campaign.Ended || campaign.Campaign.Area != area)
            {
                return;
            }

            // One who drowns may change who the party's body is, so it is asked of each in their turn.
            if (!Stands(campaign, world, who))
            {
                under.Remove(who);
                continue;
            }

            if (!IsUnder(world, flows, area, who, feet))
            {
                if (under.Remove(who, out long ms))
                {
                    campaign.Raise(FlowHooks.CameUp, new CameUpRaised(area.QualifiedId, who, ms / 1000m, tick.EndMs));
                }

                continue;
            }

            bool goesUnder = !under.TryGetValue(who, out long was);
            long now = under[who] = was + tick.StepMs;
            if (goesUnder)
            {
                campaign.Raise(FlowHooks.WentUnder, new WentUnderRaised(area.QualifiedId, who, tick.EndMs));
            }

            if (rules.FallsDueBetween(was, now))
            {
                Fires.OperateOn(campaign, who, area, DrowningRules.OperationsPath);
            }
        }
    }

    private static bool Stands(CampaignContext campaign, TacticalWorld? world, string who) =>
        world?.Holds(who) == true ? world.Stands(who) : Fires.WithoutBody(campaign, who).Count > 0;

    private static bool IsUnder(TacticalWorld? world, IAreaFlows flows, Definition area, string who, WorldPoint feet) =>
        flows.Water(feet with { Z = feet.Z + HeadOver(world, area, who) }).Depth > 0;

    /// <summary>How high someone's head is over their feet.</summary>
    private static double HeadOver(TacticalWorld? world, Definition area, string who)
    {
        const double headOfHeight = 0.9;
        return !ContinuousAreaConfig.IsContinuous(area) ? EyesOver(area)
            : who != GridWorld.Party && world?.HeightOf(who) is double height ? height * headOfHeight
            : ContinuousAreaConfig.Read(area).EyeHeight;
    }
}
