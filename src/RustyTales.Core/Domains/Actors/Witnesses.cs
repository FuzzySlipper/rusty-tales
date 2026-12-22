using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Who can perceive a place: townsfolk, creatures and the party's own members alike.</summary>
internal static class Witnesses
{
    /// <summary>How far anyone notices things who doesn't say, in cells.</summary>
    public const int DefaultAwareness = 8;

    /// <summary>The point that cell (<paramref name="x"/>, <paramref name="y"/>) of <paramref name="area"/> is.</summary>
    public static WorldPoint PointOf(CampaignRunner runner, Definition area, int x, int y) => ContinuousAreaConfig.IsContinuous(area)
        ? new WorldPoint(area.QualifiedId, x + 0.5, y + 0.5, runner.World.Ground(new WorldPoint(area.QualifiedId, x + 0.5, y + 0.5)))
        : GridWorld.Point(area, x, y);

    /// <summary>
    /// Everyone in <paramref name="area"/> who is up, notices things at <paramref name="place"/>'s distance (their own
    /// awareness, within <paramref name="radius"/>) and, with <paramref name="sight"/>, sees it; in ID order. A grid
    /// counts steps, a continuous area a straight line.
    /// </summary>
    public static List<Character> Of(CampaignContext context, Definition area, WorldPoint place, double radius, bool sight)
    {
        List<Character> found = [];
        if (radius <= 0)
        {
            return found;
        }

        CampaignRunner runner = context.Runner;
        double eyes = ContinuousAreaConfig.IsContinuous(area) ? ContinuousAreaConfig.Read(area).EyeHeight : 0;
        foreach (string id in Whereabouts.IdsIn(context, area.QualifiedId))
        {
            Character who = context.Campaign.Characters.AllCharacters.Find(id)!;
            if (Whereabouts.Of(context, who) is not Whereabouts at || (who.HasVitals && DefeatedRule.Holds(context.Rules, who)))
            {
                continue;
            }

            WorldPoint eye = new(area.QualifiedId, at.X, at.Y, at.Z);
            if (runner.Actors.AwarenessOf(who) is > 0 and int notices
                && runner.World.Distance(eye, place) <= Math.Min(radius, notices)
                && (!sight || eye == place || runner.World.InSight(eye with { Z = eye.Z + eyes }, place with { Z = place.Z + eyes })))
            {
                found.Add(who);
            }
        }

        return found;
    }

    /// <summary>
    /// Those who see something <paramref name="by"/> does, or the party for null: everyone who perceives it but the one
    /// who does it and, when that is the party or one of it, their companions.
    /// </summary>
    public static List<Character> Seeing(CampaignContext context, string? by, Definition area, WorldPoint place, double radius, bool sight)
    {
        CampaignParty party = context.Campaign.Characters;
        bool ours = by is null || party.Members.Any(member => member.Id == by);
        List<Character> found = Of(context, area, place, radius, sight);
        found.RemoveAll(who => who.Id == by || (ours && party.Members.Contains(who)));
        return found;
    }
}
