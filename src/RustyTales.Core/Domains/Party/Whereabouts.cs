using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Where a character is: the one answer sight, targets, reach, effects and scripts all use. It is that of the party
/// that travels together or the tactics body they travel in, else their own <see cref="Character.Position"/> as their schedule has it, else nowhere. Only one of these
/// is ever stored.
/// </summary>
/// <param name="Area">The area's qualified ID.</param>
/// <param name="X">The world point's x: on a grid, the cell's own number.</param>
public readonly record struct Whereabouts(string Area, int CellX, int CellY, double X, double Y, double Z, Facing? Facing)
{
    /// <summary>Where <paramref name="character"/> is, or null when they are on no map.</summary>
    public static Whereabouts? Of(CampaignContext context, Character character)
    {
        CampaignState state = context.Campaign;
        if (state.Party.IndexOf(character) is >= 0 and int member)
        {
            // On a journey the party is on no map.
            return context.Runner.PartyAway ? null : OfPartyMember(context, member);
        }

        if (TacticsDomain.Find(context.State) is TacticsState tactics)
        {
            if (tactics.FallenWith(character.Id) is FallenBody fallen)
            {
                SpatialVec3 at = fallen.Position;
                return new Whereabouts(fallen.Area, (int)Math.Floor(at.X), (int)Math.Floor(at.Y), at.X, at.Y, at.Z, fallen.Body.Facing);
            }

            if (tactics.WhereIs(character.Id) is (string area, { IsPerson: false } body, _))
            {
                return body.HasWorldPose
                    ? new Whereabouts(area, body.X, body.Y, body.WorldX!.Value, body.WorldY!.Value, body.WorldZ!.Value, body.Facing)
                    : new Whereabouts(area, body.X, body.Y, body.X, body.Y, 0.0, body.Facing);
            }
        }

        if (character.Party is { Together: true } party)
        {
            return party.Position is CharacterPosition shared ? Of(context.Runner, shared) : null;
        }

        return context.Runner.Actors.GoingOf(character) is Going going ? Of(context.Runner, going.At) : null;
    }

    /// <summary>Where the player's party's <paramref name="member"/> (from 0) is; its things are there too. -1 is the party itself.</summary>
    internal static Whereabouts OfPartyMember(CampaignContext context, int member)
    {
        CampaignState state = context.Campaign;
        (int cellX, int cellY, double x, double y, double z) = CoreTargetHelpers.PartyMemberWorldLocation(context, member);
        return new Whereabouts(state.Area.QualifiedId, cellX, cellY, x, y, z, state.Facing);
    }

    internal static Whereabouts Of(CampaignRunner runner, CharacterPosition own)
    {
        string area = own.Area.QualifiedId;
        if (!ContinuousAreaConfig.IsContinuous(own.Area))
        {
            return new Whereabouts(area, own.X, own.Y, own.X, own.Y, 0.0, own.Facing);
        }

        SpatialVec3 at = own.Point ?? Ground(runner, own);
        return new Whereabouts(area, own.X, own.Y, at.X, at.Y, at.Z, own.Facing);
    }

    private static SpatialVec3 Ground(CampaignRunner runner, CharacterPosition own)
    {
        double x = own.X + 0.5;
        double y = own.Y + 0.5;
        return new SpatialVec3(x, y, runner.World.Ground(new WorldPoint(own.Area.QualifiedId, x, y)));
    }

    /// <summary>
    /// Everyone standing in <paramref name="area"/> by themselves or with a party of their own: not the player's
    /// characters, nor anyone in an authored or spawned tactics body. Nobody elsewhere is looked at.
    /// </summary>
    internal static IEnumerable<Character> StandingIn(CampaignRunner runner, string area) =>
        runner.Actors.GoingAbout(area).SelectMany(going => going.Party?.Members.ToList() ?? [going.Character]);

    /// <summary>The IDs of everyone in <paramref name="area"/>, in ID order.</summary>
    internal static IEnumerable<string> IdsIn(CampaignContext context, string area)
    {
        CampaignState state = context.Campaign;
        SortedSet<string> ids = new(StandingIn(context.Runner, area).Select(character => character.Id), StringComparer.Ordinal);
        if (area == state.Area.QualifiedId && !context.Runner.PartyAway)
        {
            ids.UnionWith(state.Party.Select(member => member.Id));
        }

        if (TacticsDomain.Find(context.State) is TacticsState tactics)
        {
            IEnumerable<TacticalBody> bodies = tactics.Areas.TryGetValue(area, out SortedDictionary<string, TacticalBody>? here) ? here.Values : [];
            ids.UnionWith(bodies.Concat(tactics.Fallen.Where(fallen => fallen.Area == area).Select(fallen => fallen.Body))
                .Where(body => !body.IsPerson)
                .SelectMany(body => body.Members.Values)
                .Where(id => state.Characters.AllCharacters.Find(id) is Character member && !state.Party.Contains(member)));
        }

        return ids;
    }

    /// <summary>
    /// Stands <paramref name="character"/> somewhere by themselves, or takes them off the map for null. They leave the
    /// tactics body they were in, and stay there until their schedule moves on; nothing else about them changes.
    /// </summary>
    internal static void Set(CampaignRunner runner, Character character, CharacterPosition? position)
    {
        CampaignState state = runner.State;
        TacticsDomain.Find(state.Domains)?.TakeOut(character.Id);
        state.Characters.AllCharacters.Place(character, position);
        runner.Actors.Hold(character);
        SystemicDomain.MarkClockIndexDirty(state);
    }
}
