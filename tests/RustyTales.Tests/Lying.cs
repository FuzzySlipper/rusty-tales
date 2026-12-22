using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Grids;

namespace RustyTales.Tests;

/// <summary>Puts a defeated body in a campaign without a fight, for tests about what is found on one.</summary>
internal static class Lying
{
    /// <summary>
    /// Lays someone like the party's first member down in <paramref name="area"/> with only <paramref name="items"/> on them,
    /// as the one member of a spawned body, <paramref name="body"/>, made from <paramref name="definitions"/>'s body and character.
    /// </summary>
    public static Character Put(
        CampaignState state,
        string area,
        string body,
        string name,
        (double X, double Y, double Z) at,
        long expiresAtMs,
        (string Body, string Character) definitions,
        params ItemCopy[] items)
    {
        Character who = state.Party[0].Copy();
        who.Name = name;
        who.Template = null;
        who.Equipment.Clear();
        who.Pack.Clear();
        who.Balances.Clear();
        who.Tracks["hp"].Current = 0;
        foreach (ItemCopy item in items)
        {
            who.Pack.Add(item);
        }

        // Someone who joins and leaves stays in the campaign.
        state.Party.Add(who);
        state.Party.Remove(who);

        TacticsState tactics = TacticsDomain.StateOf(state.Domains);
        TacticalBody lying = new(body) { Slots = ["cell"] };
        lying.SetWorldPose(at.X, at.Y, at.Z, 0);
        lying.Members[$"{body}.1"] = who.Id;
        if (!tactics.DynamicBodies.TryGetValue(area, out SortedDictionary<string, DynamicBodyRecord>? spawned))
        {
            tactics.DynamicBodies[area] = spawned = new SortedDictionary<string, DynamicBodyRecord>(StringComparer.Ordinal);
        }

        spawned[body] = new DynamicBodyRecord(definitions.Body, name, "neutral", [definitions.Character], at.X, at.Y, at.Z, 0, Facing.North, true);
        if (!tactics.Defeated.TryGetValue(area, out SortedSet<string>? defeated))
        {
            tactics.Defeated[area] = defeated = new SortedSet<string>(StringComparer.Ordinal);
        }

        defeated.Add(body);
        tactics.Fallen.Add(new FallenBody(area, lying, name, expiresAtMs));
        state.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();
        return who;
    }

    /// <summary>The one member of the defeated body <paramref name="body"/>.</summary>
    public static Character In(CampaignState state, string body) =>
        state.Characters.AllCharacters.Find(TacticsDomain.StateOf(state.Domains).Fallen.Single(fallen => fallen.Body.Id == body).Body.Members.Values.Single())!;
}
