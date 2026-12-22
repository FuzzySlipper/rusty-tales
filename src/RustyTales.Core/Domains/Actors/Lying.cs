using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Those who lie dead or down where they stood, with no tactics body lying in their place: someone alone, or a party
/// that travelled together of whom nobody stands. The party can search them for what they carried.
/// </summary>
public sealed partial class AreaActors
{
    private const double SearchReach = 1.75;

    private const double ContinuousSearchReach = 3.5;

    /// <summary>Everyone lying like that in the current area, with where they lie.</summary>
    internal IReadOnlyList<(Character Who, Whereabouts At)> Lying()
    {
        Tactics.TacticsState? tactics = Tactics.TacticsDomain.Find(State.Domains);
        return
        [
            .. GoingAbout(State.Area.QualifiedId)
                .Where(going => going.Members.All(who => who.HasVitals && DefeatedRule.Holds(runner.Rules, who)) && tactics?.HasBody(State.Area.QualifiedId, going.Id) != true)
                .SelectMany(going => going.Members.Select(who => (who, Whereabouts.Of(runner, going.At)))),
        ];
    }

    /// <summary>Those lying near enough to search who have anything on them, nearest first, or everyone near whom <paramref name="wanted"/> names.</summary>
    internal IReadOnlyList<Character> LyingInReach(string? wanted)
    {
        string? id = wanted?.StartsWith("character:", StringComparison.Ordinal) == true ? wanted["character:".Length..] : wanted;
        WorldPoint party = PartyPlace();
        double reach = ContinuousAreaConfig.IsContinuous(State.Area) ? ContinuousSearchReach : SearchReach;
        return
        [
            .. Lying()
                .Select(lying => (lying.Who, Away: Math.Sqrt(Math.Pow(lying.At.X - party.X, 2) + Math.Pow(lying.At.Y - party.Y, 2)), Place: new WorldPoint(lying.At.Area, lying.At.X, lying.At.Y, lying.At.Z)))
                .Where(lying => lying.Away <= reach && runner.World.InSight(party, lying.Place) && (id is null ? runner.Parties.HasBelongings(lying.Who) : IsCalled(lying.Who, id)))
                .OrderBy(lying => lying.Away)
                .Select(lying => lying.Who),
        ];
    }

    private static bool IsCalled(Character who, string word) =>
        word.Equals(who.Id, StringComparison.OrdinalIgnoreCase)
        || word.Equals(who.Name, StringComparison.OrdinalIgnoreCase)
        || word.Equals(who.Party?.Id, StringComparison.OrdinalIgnoreCase)
        || (who.Template is Definition template && word.Equals(ActiveActor.ShortNameOf(template), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Takes what <paramref name="lying"/> carry: everyone named, or the first and those of the same party. Returns why
    /// not, or null.
    /// </summary>
    internal string? Search(IReadOnlyList<Character> lying, string? wanted, List<PlayFact> facts)
    {
        if (lying.Count == 0)
        {
            return wanted is null ? "nobody near enough to search has anything on them." : $"nobody called '{wanted}' lies near enough to search.";
        }

        List<Character> laden = [.. lying.Where(who => (who == lying[0] || (who.Party is not null && who.Party == lying[0].Party)) && runner.Parties.HasBelongings(who))];
        if (laden.Count == 0)
        {
            return $"{lying[0].Name} has nothing left on them.";
        }

        foreach (Character who in laden)
        {
            (int items, decimal coins, string? refusal) = runner.TakeBelongings(who, facts);
            Systemic.SystemicDomain.MarkClockIndexDirty(State);
            if (items > 0 || coins > 0m)
            {
                facts.Add(new Tactics.CorpseLootedFact(State.Area.QualifiedId, who.Id, who.Name, items, coins));
            }

            if (refusal is not null)
            {
                return refusal;
            }
        }

        return null;
    }
}
