using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Campaigns;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The bodies of the party's tactical area in <c>look</c> (each one the party can see, with how
/// many members still stand, which way and how far) and <c>inspect</c> (a cell's bodies, with
/// each member's tracks and whether it is down). Reads the tactics section only.
/// </summary>
internal static class TacticsSights
{
    public static void Register(DomainRegistration domain)
    {
        domain.Sight(Sight.Grid(
            "tactics",
            (context, visible) => Look(CampaignContext.Of(context), visible),
            (context, x, y) => Inspect(CampaignContext.Of(context), x, y)));
    }

    private static string? Look(CampaignContext context, Func<int, int, bool> visible)
    {
        CampaignState campaign = context.Campaign;
        List<(Seen Body, int Distance)> seen = Others(context)
            .Where(body => visible(body.X, body.Y))
            .Select(body => (Body: body, Distance: Math.Abs(body.X - campaign.X) + Math.Abs(body.Y - campaign.Y)))
            .OrderBy(entry => entry.Distance)
            .ThenBy(entry => entry.Body.Id, StringComparer.Ordinal)
            .ToList();
        if (seen.Count == 0)
        {
            return null;
        }

        IEnumerable<string> listed = seen.Select(entry =>
        {
            Seen body = entry.Body;
            int standing = body.Members?.Values.Count(member => !DefeatedRule.Holds(context.Rules, member)) ?? body.Placement.Members.Count;
            string count = standing > 1 ? $" x{standing}" : "";
            string faction = string.IsNullOrEmpty(body.Placement.Faction) ? "" : $"{body.Placement.Faction}, ";
            string where = entry.Distance == 0 ? "here" : $"{Facings.Name(Bearing(campaign, body.X, body.Y))}, {entry.Distance}";
            return $"{body.Placement.Name} [{body.Id}]{count} ({faction}{where})";
        });
        return $"Bodies: {string.Join(", ", listed)} (use act <action> [actor] at <body>)";
    }

    private static IReadOnlyList<string> Inspect(CampaignContext context, int x, int y)
    {
        List<string> lines = [];
        foreach (Seen body in Others(context).Where(body => (body.X, body.Y) == (x, y)))
        {
            BodyPlacement placement = body.Placement;
            string faction = string.IsNullOrEmpty(placement.Faction) ? "tactical body" : $"tactical body, {placement.Faction}";
            bool alone = placement.Members.Count == 1 && placement.Members[0].Name == placement.Name;
            List<string> members = placement.Members
                .Select(member =>
                {
                    if (body.Members?.GetValueOrDefault(member.Id) is not Character state)
                    {
                        return alone ? "" : member.Name;
                    }

                    string tracks = string.Join(", ", state.Tracks
                        .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                        .Select(entry => $"{entry.Key} {entry.Value.Current?.ToString() ?? "-"}{(entry.Value.Max is decimal max ? $"/{max}" : "")}"));
                    string down = DefeatedRule.Holds(context.Rules, state) ? ", down" : "";
                    return alone ? $"{tracks}{down}" : $"{member.Name} {tracks}{down}";
                })
                .Where(line => line.Length > 0)
                .ToList();
            lines.Add(members.Count == 0
                ? $"{placement.Name} [{body.Id}] ({faction})"
                : $"{placement.Name} [{body.Id}] ({faction}; {string.Join("; ", members)})");
        }

        return lines;
    }

    /// <summary>A body other than the party's, where it stands, and its members by their IDs in it (null until the clock or a command places it).</summary>
    private sealed record Seen(string Id, int X, int Y, BodyPlacement Placement, IReadOnlyDictionary<string, Character>? Members);

    /// <summary>
    /// The bodies of the party's area other than the party's own, in ID order: those placed,
    /// and those not placed yet where their placement starts them. A defeated body is gone.
    /// </summary>
    private static IEnumerable<Seen> Others(CampaignContext context)
    {
        string areaId = context.Campaign.Area.QualifiedId;
        if (TacticsArea.Find(context.Definitions, areaId) is not TacticsArea setup)
        {
            yield break;
        }

        TacticsState state = TacticsDomain.StateOf(context.State);
        SortedDictionary<string, TacticalBody>? bodies = state.Areas.GetValueOrDefault(areaId);
        SortedSet<string>? defeated = state.Defeated.GetValueOrDefault(areaId);
        foreach (BodyPlacement placement in setup.Placements.Where(placement => !placement.Party).OrderBy(placement => placement.Id, StringComparer.Ordinal))
        {
            if (bodies?.GetValueOrDefault(placement.Id) is TacticalBody body)
            {
                Dictionary<string, Character> members = body.Members
                    .Select(member => (member.Key, Character: context.Campaign.Characters.AllCharacters.Find(member.Value)))
                    .Where(member => member.Character is not null)
                    .ToDictionary(member => member.Key, member => member.Character!, StringComparer.Ordinal);
                yield return new Seen(body.Id, body.X, body.Y, placement, members);
            }
            else if (defeated?.Contains(placement.Id) != true && placement.At is (int X, int Y))
            {
                yield return new Seen(placement.Id, X, Y, placement, null);
            }
        }

        foreach (TacticalBody body in bodies?.Values.Where(body => body.IsPerson).ToList() ?? [])
        {
            Dictionary<string, Character> members = body.Members.Values
                .Select(context.Campaign.Characters.AllCharacters.Find)
                .OfType<Character>()
                .ToDictionary(member => member.Id, StringComparer.Ordinal);
            if (members.Count > 0 && setup.ResolvePlacement(body.Id, state, context.Campaign) is BodyPlacement placement)
            {
                yield return new Seen(body.Id, body.X, body.Y, placement, members);
            }
        }
    }

    /// <summary>Which way the cell [<paramref name="x"/>, <paramref name="y"/>] lies from the party, along the axis it is farther on.</summary>
    private static Facing Bearing(CampaignState campaign, int x, int y)
    {
        int dx = x - campaign.X;
        int dy = y - campaign.Y;
        if (Math.Abs(dy) >= Math.Abs(dx))
        {
            return dy <= 0 ? Facing.North : Facing.South;
        }

        return dx >= 0 ? Facing.East : Facing.West;
    }
}
